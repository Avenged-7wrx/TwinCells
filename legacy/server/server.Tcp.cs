using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using Serilog;

public sealed partial class NetNode
{
    // ================= TCP HOST =================
    private void StartHost()
    {
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(_bindEp);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();

        var lep = (IPEndPoint)_listener.LocalEndpoint;
        _log.Information("[NetNode][Net] Host started OK. Bound to {0}:{1}", lep.Address, lep.Port);

        _acceptTask = Task.Run(() => AcceptLoop(_cts.Token));
        _steamKeepAliveTask = Task.Run(() => SteamKeepAliveLoop(_cts.Token));
    }

    // ================= TCP CLIENT =================
    private void StartClient()
    {
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => ConnectWithRetryAsync(_cts.Token));
        _steamKeepAliveTask = Task.Run(() => SteamKeepAliveLoop(_cts.Token));
    }

    /// <summary>
    /// Enables OS-level TCP keep-alive probes. Complements the application PING: this one also
    /// keeps the mapping alive inside routers/VPN adapters that only watch the transport layer, and
    /// makes a half-open connection fail fast instead of hanging in a read forever.
    /// </summary>
    private void ConfigureTcpSocketKeepAlive(TcpClient tcp)
    {
        try
        {
            var socket = tcp.Client;
            if (socket == null)
                return;

            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 5);
        }
        catch (Exception ex)
        {
            // Per-option support varies by OS/runtime; the application PING is the portable path.
            _log.Debug("[NetNode][Net] TCP keep-alive options unavailable: {Message}", ex.Message);
        }
    }

    private async Task ConnectWithRetryAsync(CancellationToken ct)
    {
        var maxAttempts = LobbySession.ClientConnectMaxAttempts;
        var attempt = 0;

        while (!ct.IsCancellationRequested && attempt < maxAttempts)
        {
            attempt++;
            var currentAttempt = attempt;
            MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-attempt", () =>
            {
                if (IsCurrentNetworkSession())
                    LobbySession.NotifyClientConnectAttempt(currentAttempt);
            });
            TcpClient? tcp = null;
            try
            {
                _log.Information("[NetNode] Client connecting to {dest}", _destEp);

                tcp = new TcpClient(AddressFamily.InterNetwork);
                tcp.NoDelay = true;

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

                await tcp.ConnectAsync(_destEp.Address, _destEp.Port, timeoutCts.Token).ConfigureAwait(false);
                ConfigureTcpSocketKeepAlive(tcp);
                _client = tcp;
                _tcpClientWrites = new();
                _stream = tcp.GetStream();

                _log.Information("[NetNode] Client connected to {dest}", _destEp);

                await SendLineSafe(HelloOffer()).ConfigureAwait(false);

                // Do not report a live room until WELCOME and ID pass the compatibility
                // handshake. The old path showed "connected" for arbitrary TCP listeners.
                _recvTask = Task.Run(() => RecvLoop(_stream!, ct, 1, null));
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                tcp?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                tcp?.Dispose();
                CloseClientConnection();
                _log.Warning("[NetNode] Client connect error: {msg}", ex.Message);
                if (attempt >= maxAttempts)
                {
                    MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-failed", () =>
                    {
                        if (IsCurrentNetworkSession())
                            LobbySession.NotifyClientConnectFailed(LobbySession.JoinFailure.Unreachable);
                    });
                    break;
                }
                await Task.Delay(3000, ct).ConfigureAwait(false);
            }
        }
    }

    // ================= TCP ACCEPT & RECV =================
    private async Task AcceptLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _listener is { } listener)
            {
                var tcp = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (_disposed || ct.IsCancellationRequested)
                {
                    try { tcp.Close(); } catch { }
                    break;
                }

                if (!TryTakeNextUnusedClientId(out var assignedId))
                {
                    _log.Warning("[NetNode] Max players reached, kicking client");
                    try { tcp.Close(); } catch { }
                    continue;
                }
                tcp.NoDelay = true;
                ConfigureTcpSocketKeepAlive(tcp);
                var connection = new ClientConnection(tcp, assignedId);
                lock (_clientsLock)
                {
                    if (_disposed)
                    {
                        connection.Dispose();
                        break;
                    }
                    _clients[assignedId] = connection;
                    _connectedClientCount = CountCompletedHostClientsLocked();
                }

                _log.Information("[NetNode] Host accepted {ep}", connection.RemoteEndPoint);

                if (!await SendJoinWelcome(connection, ct).ConfigureAwait(false)) continue;

                // Identity BEFORE state. Handling "ID|" is what makes the joining peer adopt the
                // Client role, and the launch coordinator refuses a RUNCOMMIT from a peer whose role
                // it has not yet observed. Sending the cached launch first therefore raced: the
                // client rejected a perfectly valid launch it would never be offered again, and sat
                // in the lobby. (The Steam path already sent WELCOME+ID before its cached state,
                // which is why this reproduced far more readily over direct IP.)
                // Publish before starting the reader, even for an immediate EOF. A dead
                // joiner must not occupy the serial accept loop until the host goes live.
                using (var joining = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    lock (_clientsLock)
                    {
                        if (!IsCurrentPeerLocked(connection)) continue;
                        connection.JoinWait = joining;
                    }
                    try
                    {
                        _ = Task.Run(() => RecvLoop(connection.Stream, ct, assignedId, connection));
                        if (_role == NetRole.Host && !await AwaitWorldReplay(connection, joining.Token).ConfigureAwait(false))
                            continue;
                    }
                    finally
                    {
                        lock (connection) connection.JoinWait = null;
                    }
                }

                if (_role == NetRole.Host)
                {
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
                        {
                            // The boundary moved after await. The old snapshot must never launch.
                            _ = Task.Run(() => CloseReplayPeer(connection));
                            continue;
                        }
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
                        // Replay EVERY generated level, not just the most recent: the joiner needs
                        // the one for the level it is about to load, which is rarely the last one
                        // the host generated.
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

                    if (baseline == null || !await AwaitBaselineReceipt(connection, replayGeneration, baseline, ct).ConfigureAwait(false))
                        continue;
                    try
                    {
                        await SendReplayLine(connection, replayGeneration, $"ID|{assignedId}\n").ConfigureAwait(false);
                        if (_ownRoomLine is { } ownRoom) await SendReplayLine(connection, replayGeneration, ownRoom).ConfigureAwait(false);
                        if (TwinCells.Pairs.PairMode.Enabled || _pairLink != null) continue;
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

                        // GEN carries the pending launch action the client's auto-start gate waits on.
                        // It must precede RUNCOMMIT so the client already knows which launch kind the
                        // committed run belongs to when the commit lands.
                        if (!string.IsNullOrWhiteSpace(cachedGeneratePayload))
                            await SendReplayLine(connection, replayGeneration, $"GEN|{cachedGeneratePayload}\n").ConfigureAwait(false);

                        if (!string.IsNullOrWhiteSpace(cachedRunCommitPayload))
                            await SendReplayLine(connection, replayGeneration, $"{RunLaunchWireCodec.CommitTag}|{cachedRunCommitPayload}\n").ConfigureAwait(false);

                        if (cachedSeed.HasValue && cachedRunSeedSequence.HasValue)
                            await SendReplayLine(
                                connection, replayGeneration,
                                $"SEED|{cachedRunSeedSequence.Value}|{cachedSeed.Value}|{cachedLaunchKind ?? string.Empty}\n").ConfigureAwait(false);

                        // A late joiner must receive the authoritative current level before RUNEXEC
                        // can auto-start it. Keeping execute ahead of LSEED/LGRAPH recreated the old
                        // race where a fast client entered LevelGen while the large graph packet was
                        // still behind the execute packet on a real network. Client launch state is
                        // order-independent, so prerequisites can safely be replayed first.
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

                        if (!string.IsNullOrWhiteSpace(cachedRunReadyPayload))
                            await SendReplayLine(connection, replayGeneration, $"{RunLaunchWireCodec.ReadyTag}|{cachedRunReadyPayload}\n").ConfigureAwait(false);
                    }
                    finally
                    {
                        await FinishReplay(connection).ConfigureAwait(false);
                    }
                }

                await SendKnownUsersToClientSafe(connection).ConfigureAwait(false);
                if (_role == NetRole.Host && TryBuildLocalHpLine(out var localHpLine))
                    await SendLineToClientSafe(connection, localHpLine).ConfigureAwait(false);

            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _log.Warning("[NetNode] AcceptLoop error: {msg}", ex.Message);
        }
    }

    private async Task RecvLoop(NetworkStream stream, CancellationToken ct, int? senderId, ClientConnection? sender)
    {
        using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var recvCt = recvCts.Token;
        if (sender != null) sender.ReceiveCancellation = recvCts;
        try
        {
            if (sender == null && !await AwaitClientPublication(recvCt).ConfigureAwait(false))
                return;
            var handshake = sender == null ? EnforceClientHandshakeTimeout(recvCts, recvCt)
                : EnforceTcpHandshakeTimeoutAsync(sender, recvCts, recvCt);
            try
            {
                await ReceiveTcpStreamAsync(stream, senderId, sender, recvCt).ConfigureAwait(false);
            }
            finally
            {
                recvCts.Cancel();
                try { await handshake.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        }
        catch (OperationCanceledException) when (recvCt.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _log.Warning("[NetNode] RecvLoop error: {msg}", ex.Message);
        }
        finally
        {
            try { recvCts.Cancel(); } catch { }
            if (_role == NetRole.Host && sender != null)
            {
                CleanupHostClient(sender);
            }
            else
            {
                CleanupClient();
            }
        }
    }

    private async Task ReceiveTcpStreamAsync(Stream stream, int? senderId, ClientConnection? sender, CancellationToken ct)
    {
        try
        {
            await ReadIncomingLinesLoop(stream, senderId, sender, ct).ConfigureAwait(false);
            await InboxFor(sender).FinishAtEof().WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _ = InboxFor(sender).Retire();
        }
    }

    private async Task ReadIncomingLinesLoop(Stream stream, int? senderId, ClientConnection? sender, CancellationToken ct)
    {
        var buf = new byte[4096];
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[buf.Length * 2];
        int head = 0, end = 0;
        while (!ct.IsCancellationRequested)
        {
            int n = await stream.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
            if (n <= 0) return;
            long arrival = MotionNow();
            DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics.RecordReceived(buf.AsSpan(0, n), datagram: false);
            // A read can end inside a UTF-8 scalar. Only the unfinished line survives
            // between reads, and its prefix has already been scanned for LF.
            int space = Encoding.UTF8.GetMaxCharCount(n);
            if (head != 0 && (head >= chars.Length / 2 || end + space > chars.Length))
            {
                Array.Copy(chars, head, chars, 0, end - head);
                end -= head;
                head = 0;
            }
            if (end + space > chars.Length)
                Array.Resize(ref chars, Math.Min(chars.Length * 2, MaxProtocolLineChars + Encoding.UTF8.GetMaxCharCount(buf.Length)));
            int scan = end;
            end += decoder.GetChars(buf, 0, n, chars, end, flush: false);
            while (TryReadBufferedLine(chars.AsSpan(0, end), ref head, scan, out var line))
            {
                if (line.Length == 0) continue;
                try
                {
                    await DispatchReceivedLine(line, arrival, senderId, sender).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    CloseFailedReader(sender, senderId, line, ex);
                    return;
                }
                if (IsTerminal(line)) return;
            }
            if (head == end) head = end = 0;
        }
    }

    private void ForwardLineToOtherClients(ClientConnection sender, string line)
    {
        if (!MayForwardInteraction(line)) return;
        bool tagged = NeedsBranchSupport(line);
        List<ClientConnection> snapshot;
        lock (_clientsLock)
        {
            snapshot = new List<ClientConnection>(_clients.Count);
            foreach (var c in _clients.Values)
            {
                if (c.AssignedId != sender.AssignedId && (!tagged || c.BranchSupport))
                    snapshot.Add(c);
            }
        }

        foreach (var client in snapshot)
        {
            _ = SendLineToClientSafe(client, line);
        }
    }

    internal void CleanupHostClient(ClientConnection sender)
    {
        var idle = sender.Receive.Retire();
        if (!idle.IsCompleted)
        {
            _ = idle.ContinueWith(_ => CleanupHostClient(sender), TaskScheduler.Default);
            return;
        }
        var wasConnected = sender.HandshakeComplete;
        bool hasClients;
        lock (_clientsLock)
        {
            if (!IsCurrentPeerLocked(sender))
                return;
            // The existing receive-queue guard also drops callbacks from this retired instance.
            sender.TryMarkRefused();
            _clients.Remove(sender.AssignedId);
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
        // The old instance owns the slot until its pending world/ghost state is gone.
        lock (_usedClientIds)
            _usedClientIds.Remove(sender.AssignedId);

        lock (sender) sender.JoinWait?.Cancel();

        if (wasConnected)
        {
            bool stillNoCompletedClients;
            lock (_clientsLock)
            {
                stillNoCompletedClients = CountCompletedHostClientsLocked() == 0;
            }
            if (stillNoCompletedClients)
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

    // Keep the queued generation through the synchronous Harmony sender call. The
    // TCP writer captures it before the scope ends and checks it after taking SendLock.
    [ThreadStatic] private static (NetNode? Node, ClientConnection? Peer, long Generation) s_queuedTcpAdmission;

    private Task SendQueuedTcpLine(ClientConnection client, string line, long admission)
    {
        var previous = s_queuedTcpAdmission;
        s_queuedTcpAdmission = (this, client, admission);
        try { return SendLineToClientSafe(client, line); }
        finally { s_queuedTcpAdmission = previous; }
    }

    internal Task SendLineToClientSafe(ClientConnection client, string line)
    {
        long? admission = ReferenceEquals(s_queuedTcpAdmission.Node, this) && ReferenceEquals(s_queuedTcpAdmission.Peer, client)
            ? s_queuedTcpAdmission.Generation
            : null;
        return SendLineToStreamSafe(client.Stream, client.SendLock, ExitForPeer(line, client.BranchSupport), client, admission);
    }

    private async Task SendKnownUsersToClientSafe(ClientConnection connection)
    {
        List<RemotePlayerState> snapshot;
        lock (_sync)
        {
            if (_remotes.Count == 0)
                return;
            snapshot = new List<RemotePlayerState>(_remotes.Values);
        }

        foreach (var state in snapshot)
        {
            var username = state.Username;
            if (string.IsNullOrWhiteSpace(username))
                continue;
            var line = BuildTaggedLine("USER", state.Id, username);
            await SendLineToClientSafe(connection, line).ConfigureAwait(false);
            await SendLineToClientSafe(connection, BuildReadyLine(state.Id, state.Ready)).ConfigureAwait(false);
            await SendLineToClientSafe(connection, BuildCoopStateLine(state.Id, state.CoopId, state.HasContinueSave)).ConfigureAwait(false);
        }
    }
}
