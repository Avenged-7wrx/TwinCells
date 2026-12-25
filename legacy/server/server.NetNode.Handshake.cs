using System.Globalization;
using DeadCellsMultiplayerMod;

public sealed partial class NetNode
{
    private const double HandshakeTimeoutSeconds = 8.0;
    private const int TcpHandshakeComplete = 1, TcpHandshakeExpired = 2;
    private int _tcpClientHandshake;

    private async Task EnforceClientHandshakeTimeout(CancellationTokenSource receiveCancellation, CancellationToken token)
    {
        if (await WaitForClientHandshake((long)(HandshakeTimeoutSeconds * 1000), token).ConfigureAwait(false) ||
            token.IsCancellationRequested || Interlocked.CompareExchange(ref _tcpClientHandshake, TcpHandshakeExpired, 0) != 0)
            return;
        _log.Warning("[NetNode] TCP join timed out waiting for compatible WELCOME and ID");
        receiveCancellation.Cancel();
    }

    // Each retry arms a new wake on its own NetNode. The same lock publishes the
    // accepted ID, so a response between HELLO and arming the wait is not lost.
    private TaskCompletionSource? _clientHandshakeWake;

    private async Task<bool> WaitForClientHandshake(long welcomeTimeoutMs, CancellationToken token)
    {
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = Environment.TickCount64 + welcomeTimeoutMs;
        bool sawWelcome = false, sawBaseline = false, sawId = false;
        lock (_sync) _clientHandshakeWake = wake;
        try
        {
            while (true)
            {
                lock (_sync)
                {
                    // WhenAny does not propagate cancellation of its delay.
                    token.ThrowIfCancellationRequested();
                    // Steam may start before NetRef is published. Only its current owner can finish.
                    bool ready = _hasRemote && ID > 0;
                    if (!ReferenceEquals(_clientHandshakeWake, wake) || Volatile.Read(ref _receiveClientClosed) != 0 ||
                        IsSupersededNetworkSession() || (ready && !IsCurrentNetworkSession()))
                        throw new OperationCanceledException();
                    if (ready) return true;
                }
                var now = Environment.TickCount64;
                if (!sawWelcome && Volatile.Read(ref _firstWelcomeLine) != null)
                {
                    // A replacement may join while the host is still building its PT3R world.
                    sawWelcome = true;
                    deadline = now + TwinCells.Restart.RestartMachine<GameDataSync.LevelGraphSync>.ClaimToLiveMs
                        + (long)(HandshakeTimeoutSeconds * 1000);
                }
                if (!sawBaseline && Volatile.Read(ref _clientBaselineReceived) != 0)
                {
                    // ACK delivery and the resulting ID get one window, even on repeated baselines. LAN has no second
                    // attempt, and a host that is loading a level reads the HELLO only after the load.
                    sawBaseline = true;
                    deadline = now + (long)((_useSteamTransport ? HandshakeTimeoutSeconds : SlowHostJoinSeconds) * 1000);
                }
                if (!sawId && Volatile.Read(ref _clientIdFramed) != 0)
                {
                    sawId = true;
                    deadline = now + (long)(HandshakeTimeoutSeconds * 1000);
                }
                var remaining = deadline - now;
                if (remaining <= 0) return false;
                await Task.WhenAny(wake.Task, Task.Delay((int)Math.Min(150, remaining), token)).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_sync)
                if (ReferenceEquals(_clientHandshakeWake, wake)) _clientHandshakeWake = null;
        }
    }

    internal static string BuildHelloLine() => string.Create(
        CultureInfo.InvariantCulture,
        $"HELLO|{BuildInfo.NetworkProtocolVersion}|{TwinCells.Story.StoryProtocol.Build}\n");

    internal static string BuildWelcomeLine() => string.Create(
        CultureInfo.InvariantCulture,
        $"WELCOME|{BuildInfo.NetworkProtocolVersion}|{TwinCells.Story.StoryProtocol.Build}\n");

    internal static bool TryValidateHandshakeLine(
        string line,
        string expectedTag,
        out int remoteProtocol,
        out string remoteBuild,
        out string failure)
    {
        remoteProtocol = 0;
        remoteBuild = "unknown";
        failure = string.Empty;

        if (string.IsNullOrWhiteSpace(line))
        {
            failure = "empty handshake";
            return false;
        }

        var parts = line.Split('|');
        if (parts.Length != 3 || !string.Equals(parts[0], expectedTag, StringComparison.OrdinalIgnoreCase))
        {
            failure = "legacy or malformed handshake";
            return false;
        }

        remoteBuild = string.IsNullOrWhiteSpace(parts[2]) ? "unknown" : parts[2].Trim();
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out remoteProtocol))
        {
            failure = "invalid protocol number";
            return false;
        }

        if (remoteProtocol != BuildInfo.NetworkProtocolVersion)
        {
            failure = string.Create(
                CultureInfo.InvariantCulture,
                $"protocol {remoteProtocol} is incompatible with {BuildInfo.NetworkProtocolVersion}");
            return false;
        }

        if (!string.Equals(remoteBuild, TwinCells.Story.StoryProtocol.Build, StringComparison.OrdinalIgnoreCase))
        {
            failure = string.Create(
                CultureInfo.InvariantCulture,
                $"build {remoteBuild} does not match {TwinCells.Story.StoryProtocol.Build}");
            return false;
        }

        return true;
    }

    // The transport belongs to this connection, even if an invite has changed the menu selection.
    internal string RefusalStage => !_useSteamTransport ? "tcp" :
        _role == NetRole.Host ? "steam-hello-host" : "steam-welcome-guest";

    internal bool RejectIncompatiblePeer(string line, string expectedTag)
    {
        if (TryAcceptHandshake(line, expectedTag, out var remoteProtocol, out var remoteBuild, out var failure))
            return false;

        // A missing capability can reject an older build before the protocol parser runs.
        // Recover its advertised number for the refusal only. CAP's protocol 0 stays 0.
        if (remoteProtocol == 0 && line?.Split('|') is [var tag, var number, _] &&
            string.Equals(tag, expectedTag, StringComparison.OrdinalIgnoreCase))
            int.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out remoteProtocol);

        Interlocked.Exchange(ref _peerRefusalShown, 1);
        _log.Warning(
            "[NetNode] Rejected incompatible co-op peer: {Failure}; remoteBuild={RemoteBuild} remoteProtocol={RemoteProtocol} localBuild={LocalBuild} localProtocol={LocalProtocol}",
            failure,
            remoteBuild,
            remoteProtocol,
            TwinCells.Story.StoryProtocol.Build,
            BuildInfo.NetworkProtocolVersion);
        LobbySession.NotifyProtocolMismatch(remoteBuild, remoteProtocol, TwinCells.Story.StoryProtocol.Build, BuildInfo.NetworkProtocolVersion, _role);
        return true;
    }

    // Twin Cells (review R2-1). The client keeps the first WELCOME line it receives, on the network thread, before the
    // line is queued for the main thread. If the host closes the connection before the queued WELCOME action runs, the
    // critical disconnect action drains first and the queued action then sees a stale session and returns, so the
    // refusal popup was lost. The disconnect path calls ShowUnhandledWelcomeRefusal first: an incompatible kept WELCOME
    // that was not handled yet goes through the same RejectIncompatiblePeer path (log, popup) once.
    private string? _firstWelcomeLine;
    private int _peerRefusalShown;
    private int _clientIdFramed;

    private void NoteIncomingHandshakeLine(string line)
    {
        if (_role != NetRole.Client)
            return;
        if (Volatile.Read(ref _firstWelcomeLine) == null)
        {
            if (TwinCells.Compat.PeerCompat.IsRecordableWelcome(line))
                Interlocked.CompareExchange(ref _firstWelcomeLine, line, null);
            return;
        }
        // LAN admission counts network receipt. A guest ID framed after the baseline completes the
        // handshake here, so a stalled game thread cannot let the watchdog discard it. Part 19 strips
        // its stamp from this line on the game thread or rejects it and closes the connection.
        if (_useSteamTransport || Volatile.Read(ref _tcpClientHandshake) != 0 ||
            !line.StartsWith("ID|", StringComparison.Ordinal) || Volatile.Read(ref _clientBaselineReceived) == 0)
            return;
        Volatile.Write(ref _clientIdFramed, 1);
        var assigned = line.AsSpan(3);
        int end = assigned.IndexOf('|');
        if (end >= 0) assigned = assigned[..end];
        if (int.TryParse(assigned, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id >= 2 && id <= MaxClientSlots + 1)
            Interlocked.CompareExchange(ref _tcpClientHandshake, TcpHandshakeComplete, 0);
    }

    // Main thread, before NotifyRemoteDisconnected.
    private void ShowUnhandledWelcomeRefusal()
    {
        if (_role != NetRole.Client || Volatile.Read(ref _peerRefusalShown) != 0)
            return;
        var line = Volatile.Read(ref _firstWelcomeLine);
        if (line != null)
            RejectIncompatiblePeer(line, "WELCOME");
    }

    // Host, TCP (review R2-1): a refused peer's socket stays open for this long before it is closed, so an Alpha2 or 0.5.1
    // client handles our WELCOME (sent on accept) before it sees the connection close. Its further lines are dropped.
    private const int RefusedTcpPeerLingerMs = 1500;

    private static void ScheduleRefusedTcpPeerClose(CancellationTokenSource receiveCancellation, CancellationToken cancellationToken)
    {
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(RefusedTcpPeerLingerMs, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            try { receiveCancellation.Cancel(); } catch (ObjectDisposedException) { }
        });
    }

    internal void CompleteHostHandshake(int senderId)
    {
        if (_role != NetRole.Host || senderId <= 0)
            return;

        var newlyCompleted = false;
        lock (_clientsLock)
        {
            if (_useSteamTransport)
            {
                if (_steamClients.TryGetValue(senderId, out var steamClient))
                    newlyCompleted = steamClient.TryCompleteHandshake();
            }
            else if (_clients.TryGetValue(senderId, out var client))
            {
                newlyCompleted = client.TryCompleteHandshake();
                // HELLO has now passed both compatibility and the lobby cap. Match the
                // reader's lock order and never promote an ACK across a restart or rejoin.
                if (newlyCompleted && !client.Refused)
                {
                    lock (_hostCacheSync)
                        if (_replayingWorld.TryGetValue(client, out var replay) && replay.EarlyTcpAck &&
                            replay.Generation == (_hostRestart?.Generation ?? 0))
                            replay.AcceptBaseline();
                }
            }

            _connectedClientCount = CountCompletedHostClientsLocked();
        }

        if (!newlyCompleted)
            return;
        _nextIdleExit = 0;
        ForceNextPosition();

        lock (_sync)
        {
            _hasRemote = true;
            if (_primaryRemoteId == 0)
                _primaryRemoteId = senderId;
        }

        // HELLO runs on the main thread. Retire only earlier refusals here, before
        // another peer can be refused while the connected callback is queued.
        if (IsCurrentNetworkSession()) LobbySession.RetireHostRefusal();
        MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-connected", () =>
        {
            if (!IsCurrentNetworkSession())
                return;
            LobbySession.SetRole(_role);
            LobbySession.NotifyRemoteConnected(_role);
        });
    }

    private int CountCompletedHostClientsLocked()
    {
        var count = 0;
        if (_useSteamTransport)
        {
            foreach (var connection in _steamClients.Values)
            {
                if (connection.HandshakeComplete)
                    count++;
            }
        }
        else
        {
            foreach (var connection in _clients.Values)
            {
                if (connection.HandshakeComplete)
                    count++;
            }
        }

        return count;
    }

    private async Task EnforceTcpHandshakeTimeoutAsync(
        ClientConnection connection,
        CancellationTokenSource receiveCancellation,
        CancellationToken cancellationToken)
    {
        if (connection == null || _role != NetRole.Host)
            return;

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!cancellationToken.IsCancellationRequested && !connection.HandshakeComplete)
        {
            double limit = connection.HelloFramed ? SlowHostJoinSeconds : HandshakeTimeoutSeconds;
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds >= limit)
            {
                _log.Warning(
                    "[NetNode] Closing TCP peer {RemoteEndPoint}: compatible HELLO not received within {TimeoutSeconds:F0}s",
                    connection.RemoteEndPoint,
                    limit);
                try { receiveCancellation.Cancel(); } catch { }
                return;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }
}
