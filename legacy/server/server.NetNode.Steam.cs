using System.Diagnostics;
using System.Globalization;
using System.Text;
using DeadCellsMultiplayerMod;
using Steamworks;

public sealed partial class NetNode
{
    private ulong _observedPairHost;
    private long _nextSteamStateTicks;

    private string RecordSteamStart(ISteamP2PBridge bridge, string inProcessError)
    {
        var reason = SteamTelemetry.Started(bridge, _role, inProcessError);
        if (bridge is SteamP2PInProcessBridge)
            _nextSteamStateTicks = Stopwatch.GetTimestamp() + 5L * Stopwatch.Frequency;
        return reason;
    }

    // Same reader as TryReadPacket, including idle polls. Never hold the slot and SDK locks together.
    private void SampleSteamState(SteamP2PInProcessBridge bridge)
    {
        long now = Stopwatch.GetTimestamp();
        if (_nextSteamStateTicks == 0 || now < _nextSteamStateTicks) return;
        if (_role == NetRole.Client)
        {
            _nextSteamStateTicks = now + 5L * Stopwatch.Frequency;
            bridge.SampleSessionState(_steamHostId.m_SteamID);
            return;
        }

        Span<ulong> peers = stackalloc ulong[MaxClientSlots];
        int count = 0;
        if (!Monitor.TryEnter(_clientsLock)) return; // Retry on the next poll.
        try
        {
            foreach (var pair in _steamClients)
                if (count < peers.Length) peers[count++] = pair.Value.SteamId.m_SteamID;
        }
        finally { Monitor.Exit(_clientsLock); }

        _nextSteamStateTicks = now + 5L * Stopwatch.Frequency;
        foreach (ulong peer in peers[..count]) bridge.SampleSessionState(peer);
        bridge.SampleLobby();
    }

    internal TwinCells.Pairs.PairIdentity VerifiedSteamPair(ulong claimed, int peerSlot, ulong lobbyOwner, bool lobbyMember)
    {
        if (!_useSteamTransport || !IsCurrentNetworkSession() || _steamBridge == null || !lobbyMember)
            throw new InvalidOperationException("No verified Steam lobby peer");
        var local = TwinCells.Pairs.PlayerId.Steam(_steamBridge.LocalSteamId);
        ulong actual;
        if (_role == NetRole.Client && peerSlot == 1 && lobbyOwner == _steamHostId.m_SteamID)
            actual = Volatile.Read(ref _observedPairHost);
        else if (_role == NetRole.Host && lobbyOwner == _steamBridge.LocalSteamId)
        {
            lock (_clientsLock)
                actual = _steamClients.Count == 1 && _steamClients.TryGetValue(peerSlot,out var peer) ? peer.SteamId.m_SteamID : 0;
        }
        else throw new InvalidDataException("Steam lobby owner mismatch");
        return new(local, TwinCells.Pairs.PlayerId.FromPeer(claimed,actual));
    }

    internal bool PairCheckpointReady
    {
        get { lock (_hostCacheSync) return !RestartPending && (_hostRestart == null ||
            (_hostRestart.Live.Task.IsCompletedSuccessfully && _hostRestart.Live.Task.Result)); }
    }

    internal bool TrySetSteamHostRichPresence(ulong lobbyId)
    {
        if (!_useSteamTransport || _role != NetRole.Host || _steamBridge == null)
            return false;

        var connect = lobbyId == 0UL ? string.Empty : $"+connect_lobby {lobbyId}";
        if (!_steamBridge.TrySetRichPresence("connect", connect, out var error))
        {
            if (!string.IsNullOrWhiteSpace(error))
                _log.Warning("[NetNode] Steam worker set rich presence failed: {Error}", error);
            return false;
        }

        return true;
    }

    internal bool TryClearSteamRichPresence()
    {
        if (!_useSteamTransport || _role != NetRole.Host || _steamBridge == null)
            return false;

        if (!_steamBridge.TryClearRichPresence(out var error))
        {
            if (!string.IsNullOrWhiteSpace(error))
                _log.Warning("[NetNode] Steam worker clear rich presence failed: {Error}", error);
            return false;
        }

        return true;
    }
    // A prepared bridge belongs to a single menu request until the synchronous node
    // constructor claims it. Nothing is published by a worker or a Steam callback.
    [ThreadStatic] private static SteamStart? s_publishing;

    internal sealed class SteamStart(NetRole role, CSteamID hostId, int port,
        SteamConnect.SteamLobbyVisibility visibility, Serilog.ILogger? log) : IDisposable
    {
        private string _ip = string.Empty;
        private Task<string>? _address;
        private SteamConnect.MenuLobby? _lobby;
        private Task<ISteamP2PBridge?>? _worker;
        private readonly CancellationTokenSource _stop = new();
        private ISteamP2PBridge? _bridge;
        internal string InProcessError = string.Empty, Error = string.Empty;
        internal NetRole Role => role;
        internal bool Ready => _bridge != null;

        internal bool Poll()
        {
            if (_worker != null)
            {
                if (!_worker.IsCompleted) return false;
                _bridge = _worker.GetAwaiter().GetResult();
                _worker = null;
                if (_bridge is { IsRunning: false })
                {
                    Error = "Steam worker exited before publication";
                    _bridge.Dispose();
                    _bridge = null;
                }
                return true;
            }

            if (!SteamP2PInProcessBridge.PendingRetirement.IsCompleted) return false;
            if (role == NetRole.Host)
            {
                _address ??= Task.Run(SteamConnect.ResolveBestHostIp);
                if (!_address.IsCompleted) return false;
                _ip = _address.GetAwaiter().GetResult();
                if (_lobby == null)
                {
                    _lobby = new SteamConnect.MenuLobby();
                    if (_lobby.Begin(port, _ip, visibility, out InProcessError)) return false;
                }
                else
                {
                    if (_lobby.Waiting) return false;
                    if (_lobby.Finish(port, _ip, visibility, out _bridge, out InProcessError)) return true;
                }
                _lobby.Abandon();
                _lobby = null;
            }
            else if (SteamP2PInProcessBridge.TryStartClient(hostId, out _bridge, out InProcessError))
                return true;

            _worker = Task.Run(StartWorker);
            return false;
        }

        // Direct, non-menu factory callers retain the synchronous contract.
        internal ISteamP2PBridge? StartDirect()
        {
            ISteamP2PBridge? bridge;
            if (role == NetRole.Host)
            {
                _ip = SteamConnect.ResolveBestHostIp();
                if (SteamP2PInProcessBridge.TryStartHost(port, _ip, visibility, out bridge, out InProcessError) &&
                    bridge?.HostLobbyResult?.Success == true) return bridge;
            }
            else if (SteamP2PInProcessBridge.TryStartClient(hostId, out bridge, out InProcessError))
                return bridge;
            bridge?.Dispose();
            return StartWorker();
        }

        private ISteamP2PBridge? StartWorker()
        {
            var reason = string.IsNullOrWhiteSpace(InProcessError)
                ? $"In-process Steam P2P {role} failed" : InProcessError;
            if (role == NetRole.Host)
                log?.Warning("[NetNode] In-process Steam P2P host start failed: {Error}", reason);
            else
                log?.Warning("[NetNode] In-process Steam P2P client start failed: {Error}", reason);
            for (int attempt = 1; attempt <= 2 && !_stop.IsCancellationRequested; attempt++)
            {
                if (SteamP2PWorkerBridge.TryStart(role, hostId, port, role == NetRole.Host ? _ip : null,
                    visibility, out var worker, out var error))
                {
                    if (worker != null && (role == NetRole.Client || worker.HostLobbyResult?.Success == true))
                        return worker;
                    error = worker?.HostLobbyResult?.Error ?? "Steam worker became ready without a lobby";
                    worker?.Dispose();
                }
                Error = string.IsNullOrWhiteSpace(error) ? reason : $"in-process: {reason}; worker: {error}";
                if (role == NetRole.Host)
                    log?.Warning("[NetNode] Steam P2P host worker start attempt {Attempt}/2 failed: {Error}", attempt, error);
                else
                    log?.Warning("[NetNode] Steam P2P client worker start attempt {Attempt}/2 failed: {Error}", attempt, error);
                if (attempt < 2 && _stop.Token.WaitHandle.WaitOne(350)) break;
            }
            return null;
        }

        internal void Publish(Action create)
        {
            try
            {
                s_publishing = this;
                create();
            }
            finally { s_publishing = null; }
        }

        internal ISteamP2PBridge? Claim(NetRole expected, CSteamID host, out string reason, out string error)
        {
            if (role != expected || hostId != host) throw new InvalidOperationException("Steam start changed");
            s_publishing = null;
            reason = InProcessError;
            error = Error;
            var bridge = _bridge;
            _bridge = null;
            return bridge;
        }

        public void Dispose()
        {
            _lobby?.Abandon();
            _bridge?.Dispose();
            _stop.Cancel();
            // The pipe handshake itself has no cancellation token. If it wins the race,
            // stop its child even when no further frame or main-thread queue drain runs.
            if (_worker == null) _stop.Dispose();
            else _ = _worker.ContinueWith(done =>
            {
                _stop.Dispose();
                if (done.IsCompletedSuccessfully) done.Result?.Dispose();
                else if (done.Exception != null) log?.Debug(done.Exception, "Cancelled Steam worker start");
            }, TaskScheduler.Default);
        }
    }

    private ISteamP2PBridge? TakeSteamBridge(out string inProcessError, out string error)
    {
        if (s_publishing != null)
            return s_publishing.Claim(_role, _steamHostId, out inProcessError, out error);
        using var start = new SteamStart(_role, _steamHostId, _steamHostPort, _steamLobbyVisibility, _log);
        var bridge = start.StartDirect();
        inProcessError = start.InProcessError;
        error = start.Error;
        return bridge;
    }

    private void StartSteamHost()
    {
        _cts = new CancellationTokenSource();
        var bridge = TakeSteamBridge(out var inProcessError, out var error);

        if (bridge == null)
        {
            _steamHostStartupResult = new SteamConnect.HostLobbyResult
            {
                Success = false,
                Error = string.IsNullOrWhiteSpace(error)
                    ? "Steam P2P transport failed to start"
                    : error
            };
            try { _cts.Cancel(); } catch { }
            _log.Warning("[NetNode] Steam P2P host failed to start: {Error}", error);
            return;
        }

        _steamBridge = bridge;
        bridge.SetReliableFailureHandler(OnReliableSteamWriteFailed);
        _steamHostStartupResult = bridge.HostLobbyResult;
        var reason = RecordSteamStart(bridge, inProcessError);
        _log.Information(
            "[NetNode][Steam] Host started with Steam P2P transport ({Transport}), lobbyId={LobbyId} path={Path:l} reason={Reason:l}",
            bridge is SteamP2PInProcessBridge ? "in-process" : "worker fallback",
            bridge.HostLobbyResult?.LobbyId ?? 0UL, bridge is SteamP2PInProcessBridge ? "bridge" : "worker", reason);
        _steamTransportTask = Task.Run(() => SteamBridgeLoop(_cts.Token));
        _steamKeepAliveTask = Task.Run(() => SteamKeepAliveLoop(_cts.Token));
    }

    private void StartSteamClient()
    {
        _cts = new CancellationTokenSource();
        var bridge = TakeSteamBridge(out var inProcessError, out var error);

        if (bridge == null)
        {
            try { _cts.Cancel(); } catch { }
            _log.Warning("[NetNode] Steam P2P client failed to start: {Error}", error);
            MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-failed", () =>
            {
                if (IsCurrentNetworkSession())
                    LobbySession.NotifyClientConnectFailed(LobbySession.JoinFailure.NoSteam);
            });
            return;
        }

        _steamBridge = bridge;
        bridge.SetReliableFailureHandler(OnReliableSteamWriteFailed);
        var reason = RecordSteamStart(bridge, inProcessError);
        _log.Information(
            "[NetNode][Steam] Client started with Steam P2P transport ({Transport}) path={Path:l} reason={Reason:l}",
            bridge is SteamP2PInProcessBridge ? "in-process" : "worker fallback",
            bridge is SteamP2PInProcessBridge ? "bridge" : "worker", reason);
        _steamTransportTask = Task.Run(() => SteamBridgeLoop(_cts.Token));
        _steamKeepAliveTask = Task.Run(() => SteamKeepAliveLoop(_cts.Token));
        _ = Task.Run(() => ConnectWithRetrySteamBridgeAsync(_cts.Token));
    }

    /// <summary>
    /// Sends the transport heartbeat independently of both the receive loop and the game main
    /// thread, so "my peer is loading a level" can never be mistaken for "my peer is gone".
    /// </summary>
    private async Task SteamKeepAliveLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                if (_useSteamTransport)
                    TrySendSteamKeepAlive();
                else
                    TrySendTcpKeepAlive();
                FlushStalledFrame();
                await Task.Delay(_batchSends ? StalledFramePollMs : SteamKeepAlivePollMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Warning("[NetNode] keep-alive loop stopped: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Application-level heartbeat for the direct IP / LAN / virtual-LAN transport.
    /// </summary>
    /// <remarks>
    /// A lobby that is merely sitting at the menu produces no protocol traffic at all, and neither
    /// does a peer that is loading. Home routers, CGNAT and virtual-LAN adapters (Radmin, Hamachi,
    /// ZeroTier and friends) all expire idle TCP mappings, so a port-forwarded session could be torn
    /// down between "both players ready" and "host presses Start" without either side doing anything
    /// wrong. A periodic PING keeps the path warm and, together with the socket-level keep-alive set
    /// on accept/connect, makes a genuinely dead peer surface as a read failure instead of a silent
    /// stall. PING is already an accepted no-op line on both roles, so this needs no protocol change.
    /// </remarks>
    private void TrySendTcpKeepAlive()
    {
        if (!HasAnyConnection())
            return;

        var now = Stopwatch.GetTimestamp();
        var minTicks = (long)(Stopwatch.Frequency * SteamKeepAliveSeconds);
        if (_lastSteamKeepAliveSentTicks != 0 && now - _lastSteamKeepAliveSentTicks < minTicks)
            return;

        _lastSteamKeepAliveSentTicks = now;
        try
        {
            _ = SendLineSafe("PING\n");
        }
        catch (Exception ex)
        {
            _log.Debug("[NetNode] keep-alive send failed: {Message}", ex.Message);
        }
    }

    private async Task ConnectWithRetrySteamBridgeAsync(CancellationToken ct)
    {
        var maxAttempts = LobbySession.ClientConnectMaxAttempts;
        var attempt = 0;
        var bridge = _steamBridge;

        if (_steamHostId.m_SteamID == 0UL || bridge == null)
        {
            _log.Warning("[NetNode] Steam client host id or bridge is missing");
            MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-failed", () =>
            {
                if (IsCurrentNetworkSession())
                    LobbySession.NotifyClientConnectFailed(LobbySession.JoinFailure.NoSteam);
            });
            return;
        }

        if (bridge.LocalSteamId != 0UL && bridge.LocalSteamId == _steamHostId.m_SteamID)
        {
            _log.Warning(
                "[NetNode] Steam P2P requires two different Steam accounts. Host and client both use SteamId={SteamId}. " +
                "Use a second Steam account (e.g. family sharing or another PC) to test multiplayer.",
                _steamHostId.m_SteamID);
            MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-failed", () =>
            {
                if (IsCurrentNetworkSession())
                    LobbySession.NotifyClientConnectFailed(LobbySession.JoinFailure.SameAccount);
            });
            return;
        }

        while (!ct.IsCancellationRequested && attempt < maxAttempts)
        {
            attempt++;
            MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-attempt", () =>
            {
                if (IsCurrentNetworkSession())
                    LobbySession.NotifyClientConnectAttempt(attempt);
            });
            _log.Information("[NetNode] Steam client connecting to hostSteamId={HostSteamId}", _steamHostId.m_SteamID);

            // The ID can arrive during the pause between two attempts. A HELLO after it means a new process to the host.
            bool joined;
            lock (_sync) joined = _hasRemote && ID > 0;
            var helloBytes = Encoding.UTF8.GetBytes(HelloOffer());
            if (!joined && !bridge.TrySend(_steamHostId.m_SteamID, EP2PSend.k_EP2PSendReliable, SteamP2PChannelClientToHost, helloBytes, out var sendError))
            {
                _log.Warning("[NetNode] Steam HELLO send failed: {Error}", sendError);
            }

            if (await WaitForClientHandshake(6000, ct).ConfigureAwait(false))
            {
                MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-connected", () =>
                {
                    if (!IsCurrentNetworkSession())
                        return;
                    LobbySession.SetRole(_role);
                    LobbySession.NotifyRemoteConnected(_role);
                });
                return;
            }

            _log.Warning(
                "[NetNode] Steam client attempt {Attempt}/{Max}: join handshake timed out",
                attempt,
                maxAttempts);

            if (attempt >= maxAttempts)
            {
                _log.Warning(
                    "[NetNode] Steam client connection failed: join handshake timed out after HELLO (attempt {Attempt}/{Max})",
                    attempt,
                    maxAttempts);
                MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-failed", () =>
                {
                    if (IsCurrentNetworkSession())
                        LobbySession.NotifyClientConnectFailed(Volatile.Read(ref _firstWelcomeLine) == null
                            ? LobbySession.JoinFailure.NoAnswer : LobbySession.JoinFailure.Handshake);
                });
                break;
            }

            await Task.Delay(1500, ct).ConfigureAwait(false);
        }
    }

    private async Task SteamBridgeLoop(CancellationToken ct)
    {
        // Session publication and the polling delay can be cancelled during shutdown.
        // Observe transport errors here so the background loop cannot fault silently.
        try
        {
            await SteamBridgeLoopCore(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Warning("[NetNode][Steam] transport loop stopped: {Message}", ex.Message);
        }
    }

    private async Task SteamBridgeLoopCore(CancellationToken ct)
    {
        var bridge = _steamBridge;
        if (bridge == null)
            return;

        if (_role == NetRole.Client && !await AwaitClientPublication(ct).ConfigureAwait(false))
            return;
        // Only the SDK reader needs a dedicated sleeping thread. In worker mode the
        // event pipe already has a reader and the channel can wake this task directly.
        if (bridge is SteamP2PInProcessBridge)
            await Task.Factory.StartNew(() => ReadSteamPackets(bridge, ct), ct,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap().ConfigureAwait(false);
        else
            await ReadSteamPackets(bridge, ct).ConfigureAwait(false);
    }

    private async Task ReadSteamPackets(ISteamP2PBridge bridge, CancellationToken ct)
    {
        long opened = _lastSteamPacketReceivedTicks = Stopwatch.GetTimestamp(), longestSilence = 0;
        var expectedChannel = _role == NetRole.Host ? SteamP2PChannelClientToHost : SteamP2PChannelHostToClient;
        var worker = bridge as SteamP2PWorkerBridge;
        using var poll = bridge is SteamP2PInProcessBridge ? new SteamPollTimer() : null;

        while (!ct.IsCancellationRequested && !_disposed)
        {
            var hasPacket = false;
            if (bridge is SteamP2PInProcessBridge native) SampleSteamState(native);

            // Admit on read; do not accumulate a second, unbounded payload list.
            for (int packetCount = 0; packetCount < 256 && bridge.TryReadPacket(out var packet); packetCount++)
            {
                hasPacket = true;
                long received = Stopwatch.GetTimestamp();
                longestSilence = Math.Max(longestSilence, received - _lastSteamPacketReceivedTicks);
                _lastSteamPacketReceivedTicks = received;
                if (packet.Channel != expectedChannel)
                    continue;

                if (_role == NetRole.Client)
                {
                    if (_steamHostId.m_SteamID != 0UL && packet.RemoteSteamId != _steamHostId.m_SteamID)
                        continue;
                    // The host answers with WELCOME first. A KICK before it belongs to the session this guest just left.
                    if (Volatile.Read(ref _firstWelcomeLine) == null && IsTerminal(packet.Payload.TrimEnd()))
                        continue;
                    if (_observedPairHost == 0)
                        Volatile.Write(ref _observedPairHost, packet.RemoteSteamId);
                    await ProcessIncomingSteamPayloadAsync(packet.Payload, 1, null, ct).ConfigureAwait(false);
                }
                else
                {
                    var connection = await SeatOf(bridge, packet, ct).ConfigureAwait(false);
                    if (connection == null)
                        continue;
                    connection.MarkPacketReceived();
                    await ProcessIncomingSteamPayloadAsync(packet.Payload, connection.AssignedId, connection, ct).ConfigureAwait(false);
                }
            }

            while (bridge.TryReadWarning(out var warning))
            {
                if (worker != null) SteamTelemetry.WorkerFailure(warning, reliable: false);
                _log.Warning("[NetNode][Steam] P2P worker: {Warning}", warning);
            }
            if (worker is { LobbyLost: true })
            {
                worker.LobbyLost = false;
                NotifyHostLobbyLost();
            }

            while (bridge.TryReadSessionFail(out var failedSteamId))
            {
                hasPacket = true;
                var failureTicks = Stopwatch.GetTimestamp();
                var failedSeat = _role == NetRole.Host ? FindSteamSeat(failedSteamId, out _) : null;
                bool ends = _role == NetRole.Client
                    ? failedSteamId == _steamHostId.m_SteamID && Volatile.Read(ref ID) > 0 &&
                        OwnsSteamFailure(opened, _lastSteamPacketReceivedTicks, longestSilence)
                    : failedSeat is { HandshakeComplete: true } && (failedSeat.TookOver ||
                        OwnsSteamFailure(failedSeat.Opened, failedSeat.LastPacketReceivedTicks, failedSeat.LongestSilence));
                _log.Warning(
                    "[NetNode][Steam] P2P session failure callback: remote={RemoteId}; {Outcome:l}",
                    failedSteamId, ends ? "queued lines are lost, ending the session" : "granting recovery grace before disconnect");
                if (ends)
                {
                    if (failedSeat != null) EndLostGuestLink(failedSeat);
                    else EndLostHostLink();
                    continue;
                }
                if (_role == NetRole.Client && failedSteamId == _steamHostId.m_SteamID)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                            if (ct.IsCancellationRequested || !IsCurrentNetworkSession())
                                return;

                            // Steam can emit a transient connect-fail callback while its P2P path
                            // is renegotiating. If any host packet arrived after the callback, the
                            // session recovered and must not be torn down.
                            if (Interlocked.Read(ref _lastSteamPacketReceivedTicks) > failureTicks)
                            {
                                RequestDrawResync();
                                _log.Information("[NetNode][Steam] P2P session recovered during grace: remote={RemoteId}", failedSteamId);
                                return;
                            }

                            MainThreadPump.EnqueueMainThreadCoalesced("net:cleanup-client", () =>
                            {
                                if (IsCurrentNetworkSession())
                                    CleanupClient();
                            });
                        }
                        catch (OperationCanceledException) { }
                    }, ct);
                    continue;
                }
                if (_role == NetRole.Host)
                {
                    SteamClientConnection? connection = null;
                    lock (_clientsLock)
                    {
                        if (_steamClientIdsBySteam.TryGetValue(failedSteamId, out var assignedId) &&
                            _steamClients.TryGetValue(assignedId, out var conn))
                        {
                            connection = conn;
                        }
                    }
                    if (connection != null)
                    {
                        var connToCleanup = connection;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                                if (ct.IsCancellationRequested || !IsCurrentNetworkSession())
                                    return;

                                if (connToCleanup.LastPacketReceivedTicks > failureTicks)
                                {
                                    RequestDrawResync();
                                    _log.Information(
                                        "[NetNode][Steam] Client P2P session recovered during grace: remote={RemoteId} assignedId={AssignedId}",
                                        failedSteamId,
                                        connToCleanup.AssignedId);
                                    return;
                                }

                                MainThreadPump.EnqueueMainThreadCoalesced(
                                    string.Create(System.Globalization.CultureInfo.InvariantCulture, $"net:cleanup-host-client:{connToCleanup.AssignedId}"),
                                    () =>
                                    {
                                        if (IsCurrentNetworkSession())
                                            CleanupHostSteamClient(connToCleanup);
                                    });
                            }
                            catch (OperationCanceledException) { }
                        }, ct);
                    }
                }
            }

            // Keep-alive is owned by SteamKeepAliveLoop; sending it from here as well would make
            // heartbeat delivery depend on this loop's main-thread hand-off again.

            if (_role == NetRole.Client && !hasPacket && _hasRemote)
            {
                var now = Stopwatch.GetTimestamp();
                var elapsed = (double)(now - _lastSteamPacketReceivedTicks) / Stopwatch.Frequency;
                // A non-empty dispatch backlog means the host IS talking to us and only our own
                // game thread is behind. Dropping the session there turned a slow local load into
                // a false disconnect.
                var localBacklog = ClientReceive.Count;
                // Hard ceiling so a leaked backlog entry (queue drained by a session reset without
                // running the action) can never suppress disconnect detection indefinitely.
                var backlogGraceExpired = elapsed >= SteamReceiveTimeoutSeconds * 3.0;
                if (elapsed >= SteamReceiveTimeoutSeconds && (localBacklog == 0 || backlogGraceExpired))
                {
                    _log.Warning(
                        "[NetNode][Steam] client receive timeout after {Elapsed:F1}s (limit {Limit:F1}s) - closing session",
                        elapsed,
                        SteamReceiveTimeoutSeconds);
                    EndLostHostLink();
                    return;
                }
            }

            if (hasPacket)
                poll?.Received();
            else if (worker != null)
            {
                if (!await worker.WaitForPacketAsync(ct).ConfigureAwait(false))
                    return; // closed and drained
            }
            else
            {
                // Ingress currently completes inline. If a future asynchronous dispatch
                // resumes on the pool, leave that thread free while waiting as well.
                if (poll != null && !Thread.CurrentThread.IsThreadPoolThread)
                    poll.WaitForPoll(6);
                else
                    await Task.Delay(6, ct).ConfigureAwait(false);
            }
        }
    }

    private void TrySendSteamKeepAlive()
    {
        var bridge = _steamBridge;
        if (bridge == null)
            return;

        var now = Stopwatch.GetTimestamp();
        var minTicks = (long)(Stopwatch.Frequency * SteamKeepAliveSeconds);
        if (_lastSteamKeepAliveSentTicks != 0 && now - _lastSteamKeepAliveSentTicks < minTicks)
            return;

        if (_role == NetRole.Client)
        {
            bool connected;
            lock (_sync)
                connected = _hasRemote && ID > 0;

            if (!connected || _steamHostId.m_SteamID == 0UL)
                return;

            _lastSteamKeepAliveSentTicks = now;
            TrySendSteamPayload(bridge,
                _steamHostId.m_SteamID,
                EP2PSend.k_EP2PSendUnreliable,
                SteamP2PChannelClientToHost,
                SteamKeepAliveBytes,
                null);
            return;
        }

        BroadcastSlots<SteamClientConnection> clients = default;
        int count = SnapshotPeers(_steamClients, ref clients);
        if (count == 0) return;

        _lastSteamKeepAliveSentTicks = now;
        for (int i = 0; i < count; i++)
        {
            var client = clients[i];
            TrySendSteamPayload(bridge,
                client.SteamId.m_SteamID,
                EP2PSend.k_EP2PSendUnreliable,
                SteamP2PChannelHostToClient,
                SteamKeepAliveBytes,
                client);
        }
    }

    internal bool TryGetOrRegisterSteamClient(CSteamID remoteSteamId, out SteamClientConnection? connection)
    {
        connection = null;
        if (!IsCurrentNetworkSession() || Volatile.Read(ref _steamEventPipeLost) != 0)
            return false;
        var steamKey = remoteSteamId.m_SteamID;

        int assignedId;
        lock (_clientsLock)
        {
            if (!IsCurrentNetworkSession() || Volatile.Read(ref _steamEventPipeLost) != 0) return false;
            if (_steamClientIdsBySteam.TryGetValue(steamKey, out int existingId))
                return _steamClients.TryGetValue(existingId, out connection) && connection.SteamId == remoteSteamId;
            if (TryTakeNextUnusedClientId(out assignedId))
            {
                connection = new SteamClientConnection(remoteSteamId, assignedId);
                _steamClients.Add(assignedId, connection);
                _steamClientIdsBySteam.Add(steamKey, assignedId);
                _connectedClientCount = CountCompletedHostClientsLocked();
            }
        }
        if (connection == null)
        {
            _log.Warning("[NetNode] Max players reached, ignoring Steam client {SteamId}", steamKey);
            return false;
        }
        if (steamKey != 0 && _steamBridge?.LocalSteamId == steamKey)
            _log.Warning("[NetNode] Steam P2P requires different Steam accounts; client SteamId={SteamId} matches host", steamKey);
        var newConnection = connection;
        _log.Information("[NetNode] Steam client registered: SteamId={SteamId} assignedId={AssignedId}", steamKey, assignedId);
        _ = Task.Run(() => SendInitialStateToSteamClient(newConnection));
        return true;
    }

    private bool IsCurrentSteamClientConnection(SteamClientConnection connection)
    {
        if (!IsCurrentNetworkSession())
            return false;
        lock (_clientsLock)
        {
            return _steamClients.TryGetValue(connection.AssignedId, out var current) &&
                   ReferenceEquals(current, connection);
        }
    }

    private async Task SendInitialStateToSteamClient(SteamClientConnection connection, bool forceSend = false)
    {
        if (!IsCurrentSteamClientConnection(connection) ||
            !connection.TryReserveInitialStateSend(TimeSpan.FromMilliseconds(750), forceSend))
            return;

        var token = _cts?.Token ?? CancellationToken.None;
        if (!await SendJoinWelcome(connection, token).ConfigureAwait(false))
            return;

        // A HELLO retry can mean the earlier ID or its initial state never reached the
        // client. Repeat the acknowledged snapshot even if the first send already drained.
        // StartReplayLocked admits at most one snapshot on this transport at a time.
        if (!await AwaitWorldReplay(connection, token).ConfigureAwait(false))
            return;
        long replayGeneration;
        string? baseline;
        int? cachedBossRune;
        int? cachedSeed;
        int? cachedRunSeedSequence;
        string? cachedLaunchKind;
        string? cachedRunCommitPayload;
        string? cachedRunExecutePayload;
        string? cachedRunReadyPayload;
        int? cachedSerializerSeq;
        int? cachedSerializerUid;
        string? cachedLevelDescPayload;
        List<string> cachedLevelSeedPayloads;
        List<string> cachedLevelGraphPayloads;
        string? cachedGeneratePayload;
        string? cachedCustomGameDataPayload;
        string? cachedRuneProgressPayload;
        string? cachedHeroSkin;
        string? cachedHeroHeadSkin;
        string? cachedCoopId;
        bool cachedHasContinueSave;
        string? cachedDifficultyMobSync;
        lock (_clientsLock)
        lock (_hostCacheSync)
        {
            if (!StartReplayLocked(connection, out replayGeneration, out baseline))
                return;
            cachedBossRune = _cachedHostBossRune;
            cachedSeed = _cachedHostSeed;
            cachedRunSeedSequence = _cachedHostRunSeedSequence;
            cachedLaunchKind = _cachedHostLaunchKind;
            cachedRunCommitPayload = _cachedHostRunCommitPayload;
            cachedRunExecutePayload = _cachedHostRunExecutePayload;
            cachedRunReadyPayload = _cachedHostRunReadyPayload;
            cachedSerializerSeq = _cachedHostSerializerSeq;
            cachedSerializerUid = _cachedHostSerializerUid;
            cachedLevelDescPayload = _cachedHostLevelDescPayload;
            // See the TCP replay: every generated level, not just the newest.
            cachedLevelSeedPayloads = new List<string>(_cachedHostLevelSeedsByLevelId.Values);
            cachedLevelGraphPayloads = new List<string>(_cachedHostLevelGraphsByLevelId.Values);
            cachedGeneratePayload = _cachedHostGeneratePayload;
            cachedCustomGameDataPayload = _cachedHostCustomGameDataPayload;
            cachedRuneProgressPayload = _cachedHostRuneProgressPayload;
            cachedHeroSkin = _cachedHostHeroSkin;
            cachedHeroHeadSkin = _cachedHostHeroHeadSkin;
            cachedCoopId = _cachedHostCoopId;
            cachedHasContinueSave = _cachedHostHasContinueSave;
            cachedDifficultyMobSync = _cachedDifficultyMobSync;
        }

        if (baseline == null || !await AwaitBaselineReceipt(connection, replayGeneration, baseline,
                _cts?.Token ?? CancellationToken.None).ConfigureAwait(false))
            return;
        try
        {
            await SendReplayLine(connection, replayGeneration, $"ID|{connection.AssignedId}\n").ConfigureAwait(false);
            if (_ownRoomLine is { } ownRoom) await SendReplayLine(connection, replayGeneration, ownRoom).ConfigureAwait(false);
            if (TwinCells.Pairs.PairMode.Enabled || _pairLink != null) return;
            if (cachedSerializerSeq.HasValue && cachedSerializerUid.HasValue)
                await SendReplayLine(connection, replayGeneration, $"HXSYNC|{cachedSerializerSeq.Value}|{cachedSerializerUid.Value}\n").ConfigureAwait(false);
            if (cachedBossRune.HasValue)
                await SendReplayLine(connection, replayGeneration, $"BOSSRUNE|{cachedBossRune.Value}\n").ConfigureAwait(false);
            if (cachedCoopId != null)
                await SendReplayLine(connection, replayGeneration, BuildCoopStateLine(1, cachedCoopId, cachedHasContinueSave)).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(cachedCustomGameDataPayload))
                await SendReplayLine(connection, replayGeneration, $"CGDATA|{cachedCustomGameDataPayload}\n").ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(cachedRuneProgressPayload))
                await SendReplayLine(connection, replayGeneration, $"RUNEPROG|{cachedRuneProgressPayload}\n").ConfigureAwait(false);
            // See the TCP replay: GEN is a launch prerequisite and must arrive before RUNCOMMIT.
            if (!string.IsNullOrWhiteSpace(cachedGeneratePayload))
                await SendReplayLine(connection, replayGeneration, $"GEN|{cachedGeneratePayload}\n").ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(cachedRunCommitPayload))
                await SendReplayLine(connection, replayGeneration, $"{RunLaunchWireCodec.CommitTag}|{cachedRunCommitPayload}\n").ConfigureAwait(false);
            if (cachedSeed.HasValue && cachedRunSeedSequence.HasValue)
                await SendReplayLine(
                    connection, replayGeneration,
                    $"SEED|{cachedRunSeedSequence.Value}|{cachedSeed.Value}|{cachedLaunchKind ?? string.Empty}\n").ConfigureAwait(false);
            // For late join, replay current-level authority before RUNEXEC. Steam reliable packets are
            // ordered on this channel, so this guarantees LSEED/LGRAPH are already on the wire ahead
            // of the auto-start trigger instead of racing a faster client into local generation.
            if (cachedLevelDescPayload != null)
                await SendReplayLine(connection, replayGeneration, $"LDESC|{cachedLevelDescPayload}\n").ConfigureAwait(false);
            for (var i = 0; i < cachedLevelSeedPayloads.Count; i++)
                await SendReplayLine(connection, replayGeneration, $"LSEED|{cachedLevelSeedPayloads[i]}\n").ConfigureAwait(false);
            for (var i = 0; i < cachedLevelGraphPayloads.Count; i++)
                await SendReplayLine(connection, replayGeneration, $"LGRAPH|{cachedLevelGraphPayloads[i]}\n").ConfigureAwait(false);
            if (cachedDifficultyMobSync != null)
                await SendReplayLine(connection, replayGeneration, cachedDifficultyMobSync).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(cachedRunExecutePayload))
                await SendReplayLine(connection, replayGeneration, $"{RunLaunchWireCodec.ExecuteTag}|{cachedRunExecutePayload}\n").ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(cachedHeroSkin))
                await SendReplayLine(connection, replayGeneration, BuildTaggedLine("SKIN", 1, cachedHeroSkin)).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(cachedHeroHeadSkin))
                await SendReplayLine(connection, replayGeneration, BuildTaggedLine("HEAD", 1, cachedHeroHeadSkin)).ConfigureAwait(false);
            await SendKnownUsersToSteamClientSafe(connection, replayGeneration).ConfigureAwait(false);
            if (_role == NetRole.Host && TryBuildLocalHpLine(out var localHpLine))
                await SendReplayLine(connection, replayGeneration, localHpLine).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(cachedRunReadyPayload))
                await SendReplayLine(connection, replayGeneration, $"{RunLaunchWireCodec.ReadyTag}|{cachedRunReadyPayload}\n").ConfigureAwait(false);
        }
        finally
        {
            await FinishReplay(connection).ConfigureAwait(false);
        }
    }

    private async Task ProcessIncomingSteamPayloadAsync(
        string payload,
        int senderId,
        SteamClientConnection? senderConnection,
        CancellationToken cancellationToken)
    {
        if (IsSupersededNetworkSession() || string.IsNullOrEmpty(payload))
            return;
        if (payload.Length > MaxProtocolLineChars)
        {
            _log.Warning("[NetNode] Ignored oversized Steam protocol payload ({Length} chars)", payload.Length);
            return;
        }

        long arrival = MotionNow();
        int offset = 0;
        while (offset < payload.Length)
        {
            int length = payload.AsSpan(offset).IndexOf('\n');
            if (length < 0) length = payload.Length - offset;
            var body = payload.AsSpan(offset, length).Trim();
            offset += length + 1;
            if (body.IsEmpty) continue;
            if (cancellationToken.IsCancellationRequested) return;
            var line = body.Length == payload.Length ? payload : body.ToString();
            try
            {
                await DispatchReceivedLine(line, arrival, senderId, senderConnection).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                CloseFailedReader(senderConnection, senderId, line, ex);
                return;
            }
        }
    }

    private void ForwardLineToOtherSteamClients(SteamClientConnection sender, string line)
    {
        if (!MayForwardInteraction(line)) return;
        bool tagged = NeedsBranchSupport(line);
        BroadcastSlots<SteamClientConnection> snapshot = default;
        int count = 0;
        lock (_clientsLock)
        {
            foreach (var c in _steamClients.Values)
            {
                if (c.AssignedId != sender.AssignedId && (!tagged || c.BranchSupport))
                    snapshot[count++] = c;
            }
        }

        for (int i = 0; i < count; i++)
            _ = SendLineToSteamClientSafe(snapshot[i], line);
    }

    internal void CleanupHostSteamClient(SteamClientConnection sender)
    {
        if (!IsCurrentNetworkSession())
            return;

        var idle = sender.Receive.Retire();
        if (!idle.IsCompleted)
        {
            _ = idle.ContinueWith(_ => CleanupHostSteamClient(sender), TaskScheduler.Default);
            return;
        }
        var wasConnected = sender.HandshakeComplete;
        bool hasClients;
        lock (_clientsLock)
        {
            if (!IsCurrentPeerLocked(sender))
                return;
            sender.Retire();
            _steamClients.Remove(sender.AssignedId);
            RemoveRestartPeer(sender);
            _connectedClientCount = CountCompletedHostClientsLocked();
            hasClients = _connectedClientCount > 0;
        }

        RetirePair(sender);
        sender.Dispose();

        lock (_sync)
        {
            RemovePendingPeerStateLocked(sender.AssignedId);
            _hasRemote = hasClients;
        }
        // Retire() fenced all further admission. The one FIFO places close after every
        // already admitted packet, even if a world-write continuation is still parked.
        // A returned guest already talks on this Steam session. Only its seat is old.
        _ = ReleaseSteamAddress(sender, sender.Returned ? null : _steamBridge);

        if (wasConnected)
        {
            if (!hasClients)
            {
                MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-disconnected", () =>
                {
                    if (IsDepartedSlotVacant(sender.AssignedId, last: true))
                        LobbySession.NotifyRemoteDisconnected(_role);
                });
            }
            else
            {
                // A connected client left but others remain. Reconcile the departed client's ghost
                // slot and purge its mob interest (Phase 17) without the full lobby reset, which is
                // only correct when the last client leaves the session.
                MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-left", () =>
                {
                    if (IsDepartedSlotVacant(sender.AssignedId, last: false))
                        ModEntry.Instance?.HandleNetworkDisconnectGhostCleanup(_role);
                });
            }
        }
    }

    private async Task ReleaseSteamAddress(SteamClientConnection sender, ISteamP2PBridge? bridge)
    {
        if (bridge != null)
        {
            var token = _cts?.Token ?? default;
            int retryMs = 1000;
            while (ReferenceEquals(bridge, _steamBridge) && !token.IsCancellationRequested &&
                   Volatile.Read(ref _steamEventPipeLost) == 0)
            {
                try
                {
                    // A late worker receipt still owns this reservation. Keep only one close in flight.
                    if (await bridge.ClosePeerAsync(sender.SteamId.m_SteamID).WaitAsync(token).ConfigureAwait(false))
                        break;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception ex) { _log.Warning("[NetNode] Steam close for {Peer}: {Error}", sender.SteamId, ex.Message); }
                if (retryMs == 1000)
                    _log.Warning("[NetNode] Steam close unconfirmed for {Peer}; reserving its address until confirmed", sender.SteamId);
                try { await Task.Delay(retryMs, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                retryMs = Math.Min(8000, retryMs * 2);
            }
            if (token.IsCancellationRequested || !ReferenceEquals(bridge, _steamBridge)) return;
        }
        lock (_clientsLock)
        {
            if (_steamClientIdsBySteam.TryGetValue(sender.SteamId.m_SteamID, out var id) && id == sender.AssignedId)
            {
                _steamClientIdsBySteam.Remove(sender.SteamId.m_SteamID);
                lock (_usedClientIds) _usedClientIds.Remove(id);
            }
        }
    }
}
