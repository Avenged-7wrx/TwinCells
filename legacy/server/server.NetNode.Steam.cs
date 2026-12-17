using System.Diagnostics;
using System.Globalization;
using System.Text;
using DeadCellsMultiplayerMod;
using Steamworks;

public sealed partial class NetNode
{
    private ulong _observedPairHost;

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
    private void StartSteamHost()
    {
        _cts = new CancellationTokenSource();
        ISteamP2PBridge? bridge = null;
        var error = string.Empty;
        var hostIp = SteamConnect.ResolveBestHostIp();

        // The game process already owns a working SteamAPI instance. Prefer that path instead of
        // spawning a second process that frequently cannot initialize Steam and returns an empty
        // startup event. Keep the isolated worker as a fallback for installations where in-process
        // lobby/P2P access is unavailable.
        if (SteamP2PInProcessBridge.TryStartHost(
                _steamHostPort,
                hostIp,
                _steamLobbyVisibility,
                out var inProcessBridge,
                out var inProcessError) &&
            inProcessBridge?.HostLobbyResult?.Success == true)
        {
            bridge = inProcessBridge;
        }
        else
        {
            error = string.IsNullOrWhiteSpace(inProcessError)
                ? "In-process Steam P2P host failed"
                : inProcessError;
            try { inProcessBridge?.Dispose(); } catch { }
            _log.Warning("[NetNode] In-process Steam P2P host start failed: {Error}", error);
        }

        if (bridge == null)
        {
            var inProcessFailure = error;
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                if (SteamP2PWorkerBridge.TryStart(
                        NetRole.Host,
                        new CSteamID(0),
                        _steamHostPort,
                        hostIp,
                        _steamLobbyVisibility,
                        out var workerBridge,
                        out var workerError))
                {
                    if (workerBridge?.HostLobbyResult?.Success == true)
                    {
                        bridge = workerBridge;
                        error = string.Empty;
                        break;
                    }

                    workerError = workerBridge?.HostLobbyResult?.Error ?? "Steam worker became ready without a lobby";
                    try { workerBridge?.Dispose(); } catch { }
                }

                error = string.IsNullOrWhiteSpace(workerError)
                    ? inProcessFailure
                    : $"in-process: {inProcessFailure}; worker: {workerError}";
                _log.Warning(
                    "[NetNode] Steam P2P host worker start attempt {Attempt}/2 failed: {Error}",
                    attempt,
                    workerError);
                if (attempt < 2)
                    Thread.Sleep(350);
            }
        }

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
        _log.Information(
            "[NetNode][Steam] Host started with Steam P2P transport ({Transport}), lobbyId={LobbyId}",
            bridge is SteamP2PInProcessBridge ? "in-process" : "worker fallback",
            bridge.HostLobbyResult?.LobbyId ?? 0UL);
        _steamTransportTask = Task.Run(() => SteamBridgeLoop(_cts.Token));
        _steamKeepAliveTask = Task.Run(() => SteamKeepAliveLoop(_cts.Token));
    }

    private void StartSteamClient()
    {
        _cts = new CancellationTokenSource();
        ISteamP2PBridge? bridge = null;
        var error = string.Empty;

        if (SteamP2PInProcessBridge.TryStartClient(_steamHostId, out var inProcessBridge, out var inProcessError))
        {
            bridge = inProcessBridge;
        }
        else
        {
            error = string.IsNullOrWhiteSpace(inProcessError)
                ? "In-process Steam P2P client failed"
                : inProcessError;
            try { inProcessBridge?.Dispose(); } catch { }
            _log.Warning("[NetNode] In-process Steam P2P client start failed: {Error}", error);
        }

        if (bridge == null)
        {
            var inProcessFailure = error;
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                if (SteamP2PWorkerBridge.TryStart(
                        NetRole.Client,
                        _steamHostId,
                        0,
                        null,
                        SteamConnect.SteamLobbyVisibility.FriendsOnly,
                        out var workerBridge,
                        out var workerError))
                {
                    bridge = workerBridge;
                    error = string.Empty;
                    break;
                }

                error = string.IsNullOrWhiteSpace(workerError)
                    ? inProcessFailure
                    : $"in-process: {inProcessFailure}; worker: {workerError}";
                _log.Warning(
                    "[NetNode] Steam P2P client worker start attempt {Attempt}/2 failed: {Error}",
                    attempt,
                    workerError);
                if (attempt < 2)
                    Thread.Sleep(350);
            }
        }

        if (bridge == null)
        {
            try { _cts.Cancel(); } catch { }
            _log.Warning("[NetNode] Steam P2P client failed to start: {Error}", error);
            MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-failed", () =>
            {
                if (IsCurrentNetworkSession())
                    LobbySession.NotifyClientConnectFailed();
            });
            return;
        }

        _steamBridge = bridge;
        bridge.SetReliableFailureHandler(OnReliableSteamWriteFailed);
        _log.Information(
            "[NetNode][Steam] Client started with Steam P2P transport ({Transport})",
            bridge is SteamP2PInProcessBridge ? "in-process" : "worker fallback");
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
                await Task.Delay(SteamKeepAlivePollMs, ct).ConfigureAwait(false);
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
                    LobbySession.NotifyClientConnectFailed();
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
                    LobbySession.NotifyClientConnectFailed();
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

            var helloBytes = Encoding.UTF8.GetBytes(BuildHelloLine());
            if (!bridge.TrySend(_steamHostId.m_SteamID, EP2PSend.k_EP2PSendReliable, SteamP2PChannelClientToHost, helloBytes, out var sendError))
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
                        LobbySession.NotifyClientConnectFailed();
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
        _lastSteamPacketReceivedTicks = Stopwatch.GetTimestamp();
        var expectedChannel = _role == NetRole.Host ? SteamP2PChannelClientToHost : SteamP2PChannelHostToClient;
        var worker = bridge as SteamP2PWorkerBridge;
        using var poll = bridge is SteamP2PInProcessBridge ? new SteamPollTimer() : null;

        while (!ct.IsCancellationRequested && !_disposed)
        {
            var hasPacket = false;

            // Admit on read; do not accumulate a second, unbounded payload list.
            for (int packetCount = 0; packetCount < 256 && bridge.TryReadPacket(out var packet); packetCount++)
            {
                hasPacket = true;
                _lastSteamPacketReceivedTicks = Stopwatch.GetTimestamp();
                if (packet.Channel != expectedChannel)
                    continue;

                if (_role == NetRole.Client)
                {
                    if (_steamHostId.m_SteamID != 0UL && packet.RemoteSteamId != _steamHostId.m_SteamID)
                        continue;
                    if (_observedPairHost == 0)
                        Volatile.Write(ref _observedPairHost, packet.RemoteSteamId);
                    await ProcessIncomingSteamPayloadAsync(packet.Payload, 1, null, ct).ConfigureAwait(false);
                }
                else
                {
                    var remoteSteamId = new CSteamID(packet.RemoteSteamId);
                    if (!TryGetOrRegisterSteamClient(remoteSteamId, out var connection) || connection == null)
                        continue;
                    connection.MarkPacketReceived();
                    await ProcessIncomingSteamPayloadAsync(packet.Payload, connection.AssignedId, connection, ct).ConfigureAwait(false);
                }
            }

            while (bridge.TryReadWarning(out var warning))
            {
                _log.Warning("[NetNode][Steam] P2P worker: {Warning}", warning);
            }

            while (bridge.TryReadSessionFail(out var failedSteamId))
            {
                hasPacket = true;
                var failureTicks = Stopwatch.GetTimestamp();
                _log.Warning(
                    "[NetNode][Steam] P2P session failure callback: remote={RemoteId}; granting recovery grace before disconnect",
                    failedSteamId);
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
                    MainThreadPump.EnqueueMainThreadCoalesced("net:cleanup-client", () =>
                    {
                        if (IsCurrentNetworkSession())
                            CleanupClient();
                    });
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

        List<SteamClientConnection> clients;
        lock (_clientsLock)
        {
            if (_steamClients.Count == 0)
                return;

            clients = new List<SteamClientConnection>(_steamClients.Values);
        }

        _lastSteamKeepAliveSentTicks = now;
        foreach (var client in clients)
        {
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
        var lines = payload.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
                continue;

            if (cancellationToken.IsCancellationRequested) return;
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
        List<SteamClientConnection> snapshot;
        lock (_clientsLock)
        {
            snapshot = new List<SteamClientConnection>(_steamClients.Count);
            foreach (var c in _steamClients.Values)
            {
                if (c.AssignedId != sender.AssignedId && (!tagged || c.BranchSupport))
                    snapshot.Add(c);
            }
        }

        foreach (var client in snapshot)
        {
            _ = SendLineToSteamClientSafe(client, line);
        }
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
        _ = ReleaseSteamAddress(sender, _steamBridge);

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
