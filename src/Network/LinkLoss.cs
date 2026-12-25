// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System.Diagnostics;
using System.Text;
using DeadCellsMultiplayerMod;
using Steamworks;
using TwinCells.Pairs;

// A connection that was lost, dropped or replaced: who may take a seat, when a failed session ends, and what the
// other side is told. "Reader" means the one loop that reads this node's Steam packets.
public sealed partial class NetNode
{
    // A HELLO that has arrived waits only for this host's game thread, for example inside a level load.
    private const double SlowHostJoinSeconds = 45.0;
    // Closing a Steam session at once can drop the packet that is still in flight.
    private const int FinalLingerMs = 250;
    private const int DismissRepeatMs = 1000, LateHelloMs = 3000;
    // Steam reports a session as failed after 20 s without an answer.
    private const double SteamFailureWindowSeconds = 25.0, SteamSilenceSeconds = 10.0;
    private static readonly byte[] KickBytes = Encoding.UTF8.GetBytes("KICK\n");

    private volatile bool _hostLeft;    // the host said that it ends this session, so it needs no goodbye
    private volatile bool _finalLinger; // a final record went to an open Steam session
    internal bool HostLeft => _hostLeft;
    internal bool RefusalShown => Volatile.Read(ref _peerRefusalShown) != 0;
    internal bool UsesSteam => _useSteamTransport;
    internal string DialedAddress => _destEp.ToString();

    private static bool IsHello(string line) => line.StartsWith("HELLO|", StringComparison.OrdinalIgnoreCase);

    // reserved: the account has no seat, but its previous session is still being closed.
    private SteamClientConnection? FindSteamSeat(ulong account, out bool reserved)
    {
        lock (_clientsLock)
        {
            reserved = _steamClientIdsBySteam.TryGetValue(account, out int id);
            return reserved && _steamClients.TryGetValue(id, out var seat) && seat.SteamId.m_SteamID == account ? seat : null;
        }
    }

    // Reader. Only a HELLO takes a seat. Any other packet of an account without one comes from a guest that this host
    // has dropped. The guest's own link still works, so nothing else would end its world.
    private ValueTask<SteamClientConnection?> SeatOf(ISteamP2PBridge bridge, in SteamP2PWorkerPacket packet, CancellationToken token)
    {
        var seat = FindSteamSeat(packet.RemoteSteamId, out bool reserved);
        if (IsHello(packet.Payload)) return AdmitSteamHello(seat, packet.RemoteSteamId, token);
        if (seat == null)
        {
            if (!reserved) DismissStranger(bridge, packet);
        }
        // A guest starts its keep-alive when it has its ID, and does not repeat HELLO after that.
        else if (seat.KeepAliveSince == 0 && packet.Payload.StartsWith("PING", StringComparison.Ordinal))
            seat.KeepAliveSince = Environment.TickCount64;
        return new(seat);
    }

    private async ValueTask<SteamClientConnection?> AdmitSteamHello(SteamClientConnection? seat, ulong account, CancellationToken token)
    {
        // A last repeated HELLO can still be on its way when the first keep-alive arrives. Give it a moment.
        bool returned = seat != null && seat.KeepAliveSince != 0 && Environment.TickCount64 - seat.KeepAliveSince >= LateHelloMs;
        if (returned && !await RetireReturnedGuest(seat!, token).ConfigureAwait(false)) return null;
        if (!TryGetOrRegisterSteamClient(new CSteamID(account), out seat) || seat == null) return null;
        if (returned) seat.TookOver = true;
        seat.HelloFramed = true;
        return seat;
    }

    // The account came back as a new process. Its counters start again, so it needs a new seat, and the lobby has to see
    // the old player leave first. The Steam session already belongs to the new process and stays open.
    private async ValueTask<bool> RetireReturnedGuest(SteamClientConnection old, CancellationToken token)
    {
        _log.Information("[NetNode][Steam] Guest returned as a new process: SteamId={SteamId} assignedId={AssignedId}",
            old.SteamId.m_SteamID, old.AssignedId);
        old.Returned = true;
        var left = RetireAndNotify(old);
        var limit = TimeSpan.FromSeconds(SlowHostJoinSeconds);
        // The in-process reader owns a dedicated thread for its short polls. Do not move it to the pool.
        if (!Thread.CurrentThread.IsThreadPoolThread) return left.Wait((int)limit.TotalMilliseconds, token);
        try
        {
            await left.WaitAsync(limit, token).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { return false; } // The guest repeats its HELLO.
    }

    private async Task RetireAndNotify(SteamClientConnection old)
    {
        await old.Receive.Retire().ConfigureAwait(false);
        CleanupHostSteamClient(old);
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Behind the departure callback in the same queue. A new peer in the slot would cancel that callback.
        MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:steam-guest-returned", () => seen.TrySetResult());
        await seen.Task.ConfigureAwait(false);
    }

    private Dictionary<ulong, long>? _dismissed; // reader only

    private void DismissStranger(ISteamP2PBridge bridge, in SteamP2PWorkerPacket packet)
    {
        ulong account = packet.RemoteSteamId;
        if (account == 0 || !IsCurrentNetworkSession() || IsTerminal(packet.Payload.TrimEnd())) return;
        long now = Environment.TickCount64;
        _dismissed ??= new();
        if (_dismissed.TryGetValue(account, out long last) && now - last < DismissRepeatMs) return;
        if (!bridge.TrySend(account, EP2PSend.k_EP2PSendReliable, SteamP2PChannelHostToClient, KickBytes, out _)) return;
        if (_dismissed.Count >= 32) _dismissed.Clear();
        _dismissed[account] = now;
        _log.Information("[NetNode][Steam] Told a dropped guest to leave: SteamId={SteamId}", account);
    }

    // Steam discards every queued packet with this callback, and no line of a live session is sent twice. Such a gap
    // cannot be repaired, so the session ends even if packets arrive again. A callback for an earlier session of the
    // same account can still arrive after a quick rejoin. The new session is then young and was never silent.
    // A seat that took over an open session has no earlier one: the lost queue is always its own.
    private static bool OwnsSteamFailure(long opened, long lastPacket, long longestSilence)
    {
        long now = Stopwatch.GetTimestamp();
        return now - opened >= SteamFailureWindowSeconds * Stopwatch.Frequency ||
            Math.Max(longestSilence, now - lastPacket) >= SteamSilenceSeconds * Stopwatch.Frequency;
    }

    private void EndLostHostLink() => MainThreadPump.EnqueueMainThreadCoalesced("net:cleanup-client", () =>
    {
        if (IsCurrentNetworkSession())
            CleanupClient();
    });

    private void EndLostGuestLink(SteamClientConnection seat) =>
        MainThreadPump.EnqueueMainThreadCoalesced(
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"net:cleanup-host-client:{seat.AssignedId}"),
            () =>
            {
                if (IsCurrentNetworkSession())
                    CleanupHostSteamClient(seat);
            });

    // The replay of a new peer waits for the host's game thread to read the HELLO, not for the network.
    private static bool HelloWaits(object peer) => peer switch
    {
        ClientConnection tcp => tcp.HelloFramed && !tcp.HandshakeComplete,
        SteamClientConnection steam => steam.HelloFramed && !steam.HandshakeComplete,
        _ => false
    };

    // Pair worker thread. Steam publishes a lobby membership some time after the join, so look for a few seconds.
    private PairIdentity ProvePairMember(object? peer, ulong claimed, ulong lobby, ulong owner, int slot)
    {
        bool member = false;
        for (int i = 0; ; i++)
        {
            var bridge = _steamBridge;
            if (bridge == null || !IsCurrentNetworkSession() || peer is SteamClientConnection { Retired: true }) break;
            if (bridge is SteamP2PWorkerBridge worker)
                member = worker.VerifyPairMember(claimed, lobby, owner).GetAwaiter().GetResult();
            else // The game process has one SDK for the reader, the writer and this worker. A quit unloads it.
                ModEntry.RunSteamNetworkingSerialized(() => { member = SteamP2PWorkerBridge.IsPairMember(claimed, lobby, owner); });
            if (member || i == 20) break;
            Thread.Sleep(250);
        }
        return VerifiedSteamPair(claimed, slot, owner, member);
    }

    // The fallback process owned the Steam lobby. That process has ended, or Steam has closed the lobby.
    private void NotifyHostLobbyLost() => MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:steam-host-lost", () =>
    {
        if (IsCurrentNetworkSession()) LobbySession.NotifySteamHostLost();
    });

    // Game thread. LobbySession.NotifySteamHostLost has taken the lobby away from this session. Whoever is in it can play on,
    // but nobody can join any more.
    internal bool LobbyClosed;

    // The fallback process of a guest answers its pair check, so that process has to be in the lobby as well.
    internal void JoinWorkerLobby(ulong lobby) => (_steamBridge as SteamP2PWorkerBridge)?.JoinLobby(lobby);

    // Game thread. Steam closes the lobby of a host whose Steam client was offline for a while. Only the game process
    // makes a new one. The fallback process reports the loss, and the player hosts again.
    internal bool SteamLobbyLost => _role == NetRole.Host && _steamBridge is SteamP2PInProcessBridge { LobbyLost: true };
    internal void ReplaceSteamLobby(SteamConnect.HostLobbyResult lobby) =>
        (_steamBridge as SteamP2PInProcessBridge)?.ReplaceLobby(lobby);
}
