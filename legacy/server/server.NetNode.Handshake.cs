using System.Globalization;
using DeadCellsMultiplayerMod;

public sealed partial class NetNode
{
    private const double HandshakeTimeoutSeconds = 8.0;

    internal static string BuildHelloLine() => string.Create(
        CultureInfo.InvariantCulture,
        $"HELLO|{BuildInfo.NetworkProtocolVersion}|{BuildInfo.Version}\n");

    internal static string BuildWelcomeLine() => string.Create(
        CultureInfo.InvariantCulture,
        $"WELCOME|{BuildInfo.NetworkProtocolVersion}|{BuildInfo.Version}\n");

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

        if (!string.Equals(remoteBuild, BuildInfo.Version, StringComparison.OrdinalIgnoreCase))
        {
            failure = string.Create(
                CultureInfo.InvariantCulture,
                $"build {remoteBuild} does not match {BuildInfo.Version}");
            return false;
        }

        return true;
    }

    internal bool RejectIncompatiblePeer(string line, string expectedTag)
    {
        if (TryValidateHandshakeLine(line, expectedTag, out var remoteProtocol, out var remoteBuild, out var failure))
            return false;

        Interlocked.Exchange(ref _peerRefusalShown, 1);
        _log.Warning(
            "[NetNode] Rejected incompatible co-op peer: {Failure}; remoteBuild={RemoteBuild} remoteProtocol={RemoteProtocol} localBuild={LocalBuild} localProtocol={LocalProtocol}",
            failure,
            remoteBuild,
            remoteProtocol,
            BuildInfo.Version,
            BuildInfo.NetworkProtocolVersion);
        LobbySession.NotifyProtocolMismatch(remoteBuild, remoteProtocol, BuildInfo.Version, BuildInfo.NetworkProtocolVersion, _role);
        return true;
    }

    // Twin Cells (review R2-1). The client keeps the first WELCOME line it receives, on the network thread, before the
    // line is queued for the main thread. If the host closes the connection before the queued WELCOME action runs, the
    // critical disconnect action drains first and the queued action then sees a stale session and returns, so the
    // refusal popup was lost. The disconnect path calls ShowUnhandledWelcomeRefusal first: an incompatible kept WELCOME
    // that was not handled yet goes through the same RejectIncompatiblePeer path (log, popup) once.
    private string? _firstWelcomeLine;
    private int _peerRefusalShown;

    private void NoteIncomingHandshakeLine(string line)
    {
        if (_role != NetRole.Client || Volatile.Read(ref _firstWelcomeLine) != null || !TwinCells.Compat.PeerCompat.IsRecordableWelcome(line))
            return;
        Interlocked.CompareExchange(ref _firstWelcomeLine, line, null);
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
            }

            _connectedClientCount = CountCompletedHostClientsLocked();
        }

        if (!newlyCompleted)
            return;

        lock (_sync)
        {
            _hasRemote = true;
            if (_primaryRemoteId == 0)
                _primaryRemoteId = senderId;
        }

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
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds >= HandshakeTimeoutSeconds)
            {
                _log.Warning(
                    "[NetNode] Closing TCP peer {RemoteEndPoint}: compatible HELLO not received within {TimeoutSeconds:F0}s",
                    connection.RemoteEndPoint,
                    HandshakeTimeoutSeconds);
                try { receiveCancellation.Cancel(); } catch { }
                return;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }
}
