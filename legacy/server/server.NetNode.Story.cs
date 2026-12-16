using System.Globalization;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;
using TwinCells.Network;
using TwinCells.Pairs;
using TwinCells.Story;

public sealed partial class NetNode
{
    private readonly record struct StoryScope(long PairAdmission, long RoomAuthority);
    private sealed record StoryLink(StoryMachine Machine, object? Peer, long LocalWorld, StoryScope Scope, StoryMachine? Departing)
    {
        internal StoryRecordingVisit? Recording;
        internal StoryRecorder? Recorder;
        internal StoryMachine? For(StoryKind kind) => kind == StoryKind.SuccessorLive ? Departing : Machine;
        internal StoryReceipt Recovery;
        internal readonly Dictionary<(StoryMachine, long), StoryFrame> Queued = new();
        internal readonly HashSet<(bool Departing, bool Unavailable)> ReplayControls = new();
        internal readonly Dictionary<StoryMachine, long> Requested = new();
        internal readonly HashSet<StoryMachine> RepairQueued = new();
        internal readonly Dictionary<StoryMachine, long> RepairThrough = new();
    }
    private sealed record StoryDelivery(StoryLink Link, StoryFrame Frame);
    private sealed record StoryReplayDelivery(StoryLink Link, StoryReplay Replay, bool RequestPeer);
    private StoryLink? _story;
    private long _storyRoomAuthority;

    private StoryScope CaptureStoryScope() =>
        new(Volatile.Read(ref _pairAdmissionGeneration), Volatile.Read(ref _storyRoomAuthority));

    private bool StoryScopeCurrent(StoryLink link) => link.Scope == CaptureStoryScope() && PairWorldAllowed(link.Peer);

    private void CutStoryRoomAuthority()
    {
        if (StoryProtocol.Enabled) Interlocked.Increment(ref _storyRoomAuthority);
    }

    private void FenceStoryLaunch(RunLaunchDescriptor descriptor)
    {
        if (Volatile.Read(ref _story) is { } link && !StoryLaunchMatches(link.Machine.Binding.World, descriptor))
            CutStoryRoomAuthority();
    }

    private static bool StoryLaunchMatches(StoryWorld world, RunLaunchDescriptor? descriptor) =>
        descriptor != null && descriptor.SessionId == world.Session && descriptor.RunId == world.Run &&
        descriptor.Sequence == world.Launch && descriptor.RunSeed == world.Seed;

    internal StoryReceipt StoryRecovery
    {
        get { var link = Volatile.Read(ref _story); if (link == null) return default; lock (link) return link.Recovery; }
    }
    internal event Action<StoryFrame, StoryReceipt>? StoryReceived;

    internal StoryPlayer? PrepareOrdinaryStoryPlayer(string? provedLocalLan)
    {
        if (!StoryProtocol.Enabled || PairMode.Enabled || _pairLink != null) return null;
        var id = _useSteamTransport ? StoryPlayer.SteamId(_steamBridge?.LocalSteamId ?? 0) : provedLocalLan;
        if (id == null || (!_useSteamTransport && !id.StartsWith("lan:", StringComparison.Ordinal))) return null;
        return ManualStoryRuntime.Prepare(id, IsHost);
    }

    internal StoryStorage? PreparePairStoryStorage(string world,int partnerSeat) =>
        StoryProtocol.Enabled && PairMode.Bound is { } pair && pair.Host == IsHost &&
        _pairLink?.Worker?.Current?.OwnsStoryWorld(pair.Players.Key,world) == true
            ? pair.StoryStorage(world,partnerSeat) : null;

    // Game-thread entry point for the selected storage/profile coordinator. LAN IDs
    // must come from its proof exchange. A STORY1 line can never install a binding.
    // Both Steam bridge implementations expose their authenticated local/remote IDs.
    internal bool BindStory(StoryBinding binding, string? provedLocalLan, string? provedPeerLan)
    {
        if (!StoryProtocol.Enabled) return false;
        if (!PairMode.Enabled)
            return BindStoryProfile(binding,provedLocalLan,provedPeerLan,ManualStoryRuntime.Bound(binding.Store,IsHost));
        var pair = PairMode.Bound;
        if (pair == null || pair.Host != IsHost || _pairLink?.Worker?.Current?.OwnsStoryWorld(binding.Store.PairKey,binding.Store.CoopId) != true)
            return false;
        return BindStoryProfile(binding,pair.Players.Local.Value,pair.Players.Peer.Value,pair.BindStory(binding.Store));
    }

    internal bool BindStoryProfile(StoryBinding binding, string? provedLocalLan, string? provedPeerLan, StoryRecorder? recorder)
    {
        if (!StoryProtocol.Enabled || !IsCurrentNetworkSession() || !binding.Valid() || recorder == null ||
            recorder.PairKey != binding.Store.PairKey || recorder.Player != (IsHost ? binding.Store.Host : binding.Store.Partner)) return false;
        var scope = CaptureStoryScope();
        long cut = Volatile.Read(ref _positionWorld);
        var store = binding.Store;
        object? peer = null;
        if (IsHost)
        {
            lock (_clientsLock)
                peer = _useSteamTransport ? _steamClients.GetValueOrDefault(store.PartnerSeat) : _clients.GetValueOrDefault(store.PartnerSeat);
            if (peer is not (ClientConnection { HandshakeComplete: true, Refused: false } or
                SteamClientConnection { HandshakeComplete: true, Retired: false })) return false;
        }
        else if (ID != store.PartnerSeat || Volatile.Read(ref _clientBaselineReceived) == 0) return false;
        if (!PairWorldAllowed(peer)) return false;
        var pair = _pairLink;
        if (pair == null ? store.PairKey != null : pair.Worker?.Current?.OwnsStoryWorld(store.PairKey, store.CoopId) != true)
            return false;
        var local = IsHost ? store.Host : store.Partner;
        var remote = IsHost ? store.Partner : store.Host;
        if (_useSteamTransport)
        {
            var account = peer is SteamClientConnection steam ? steam.SteamId.m_SteamID : _steamHostId.m_SteamID;
            if (remote.Id != StoryPlayer.SteamId(account) || local.Id != StoryPlayer.SteamId(_steamBridge?.LocalSteamId ?? 0)) return false;
        }
        else if (!local.Id.StartsWith("lan:", StringComparison.Ordinal) || local.Id != provedLocalLan || remote.Id != provedPeerLan)
            return false;
        if (!StoryWorldMatches(binding, true) || scope != CaptureStoryScope() || cut != Volatile.Read(ref _positionWorld))
            return false;
        var old = Volatile.Read(ref _story);
        if (old != null)
        {
            if (old.Scope == scope && old.LocalWorld == cut && ReferenceEquals(old.Peer, peer) && old.Machine.Binding == binding)
                return true;
            var previous = old.Machine.Binding.World;
            if (binding.World.Session == previous.Session && binding.World.Run == previous.Run &&
                binding.World.Ticket.Connection == previous.Ticket.Connection && binding.World.Entry <= previous.Entry) return false;
        }
        StoryMachine? departing = null;
        if (old != null && old.Scope.PairAdmission == scope.PairAdmission && ReferenceEquals(old.Peer, peer) &&
            (store.PairKey == null || old.Scope.RoomAuthority == scope.RoomAuthority))
            lock (old) if (old.Machine.EnterSuccessor(binding)) departing = old.Machine;
        var link = new StoryLink(new StoryMachine(binding, IsHost), peer, cut, scope, departing)
        { Recording = new(binding, IsHost, recorder), Recorder = recorder };
        Volatile.Write(ref _story, link);
        RequestStoryReplay(link, link.Machine, bindingRequest: true);
        if (IsHost && departing != null) RequestStoryReplay(link, departing, bindingRequest: true);
        return true;
    }

    private bool StoryWorldMatches(StoryBinding binding, bool gameThread, bool atSuccessorFence = false)
    {
        var w = binding.World;
        if ((!atSuccessorFence && RestartPending) || PairedPositionGeneration != w.Restart ||
            (!IsHost && Volatile.Read(ref _framedRunSequence) > w.Launch)) return false;
        var d = IsHost ? RunLaunchCoordinator.GetCurrentHostDescriptor() : RunLaunchCoordinator.GetCurrentRemoteDescriptor();
        if (!StoryLaunchMatches(w, d) ||
            !CoopSyncFixes.TryStoryTicket(this, binding.Store.PartnerSeat, w.Session, w.Run, w.Launch, out var level, out var ticket) ||
            w.Ticket != ticket || level != w.Level) return false;
        if (!gameThread) return true;
        if (ModEntry.Instance is not { } mod) return false;
        mod.GetLocalDoorMarker(out var markerLevel, out var marker);
        return marker >= 0 && markerLevel == level && marker.ToString(CultureInfo.InvariantCulture) == w.Branch;
    }

    private bool StoryPeerCurrent(StoryLink link, object? peer, bool checkCut = true)
    {
        if (!ReferenceEquals(peer, link.Peer) || !ReferenceEquals(link, Volatile.Read(ref _story)) ||
            (checkCut && link.LocalWorld != Volatile.Read(ref _positionWorld)) || !StoryScopeCurrent(link) ||
            !IsCurrentNetworkSession()) return false;
        if (peer == null) return !IsHost && ID == link.Machine.Binding.Store.PartnerSeat;
        lock (_clientsLock)
            return IsCurrentPeerLocked(peer) && peer is (ClientConnection { HandshakeComplete: true, Refused: false } or
                SteamClientConnection { HandshakeComplete: true, Retired: false });
    }

    private void AdmitStory(ReceiveInbox inbox, string line, int? senderId, object? peer)
    {
        var link = Volatile.Read(ref _story);
        if (link == null || senderId is not int seat || !StoryPeerCurrent(link, peer) ||
            !StoryWorldMatches(link.Machine.Binding, false)) return;
        object delivery;
        if (line.StartsWith(StoryWire.ReplayPrefix, StringComparison.Ordinal))
        {
            if (!StoryWire.TryReplay(line, out var replay) || replay.Binding != link.Machine.Binding ||
                replay.Sender != seat || seat != (IsHost ? replay.Binding.Store.PartnerSeat : 1) ||
                (replay.Departing && link.Departing == null)) return;
            lock (link) if (!link.ReplayControls.Add((replay.Departing, replay.Unavailable))) return;
            delivery = new StoryReplayDelivery(link, replay, false);
        }
        else
        {
            if (!StoryWire.TryDecode(line, out var f)) return;
            lock (link)
            {
                if (link.For(f.Kind) is not { } machine) return;
                var r = machine.Inspect(f, seat, false);
                if (r.Status == StoryStatus.SnapshotRequired)
                {
                    link.Recovery = r;
                    link.RepairThrough[machine] = Math.Max(f.Sequence, link.RepairThrough.GetValueOrDefault(machine));
                    if (!link.RepairQueued.Add(machine)) return;
                    delivery = new StoryReplayDelivery(link, new(f.Binding, seat, r.MissingSequence, machine == link.Departing), true);
                }
                else
                {
                    if (r.Status is not (StoryStatus.Accepted or StoryStatus.Duplicate) ||
                        !link.Queued.TryAdd((machine, f.Sequence), f)) return;
                    delivery = new StoryDelivery(link, f);
                }
            }
        }
        var result = inbox.AdmitControl(line, delivery, out int count, out int bytes);
        if (result == ReceiveInbox.Result.Exhausted) FailReceive(peer, line, count, bytes, seat);
    }

    private Task SendStoryLine(StoryLink link, string line)
    {
        if (!StoryPeerCurrent(link, link.Peer)) return Task.CompletedTask;
        if (!IsHost) return SendLineSafe(line + "\n");
        lock (_hostCacheSync)
            return StoryScopeCurrent(link) ? QueuePeerWriteLocked(link.Peer!, line + "\n") : Task.CompletedTask;
    }

    private void RequestStoryReplay(StoryLink link, StoryMachine machine, bool bindingRequest = false)
    {
        int remote = IsHost ? link.Machine.Binding.Store.PartnerSeat : 1;
        StoryReplay request;
        lock (link)
        {
            long from = machine.Next(IsHost ? StoryKind.Applied : StoryKind.Baseline, remote);
            if (!bindingRequest)
            {
                if (link.Requested.GetValueOrDefault(machine) == from) return;
                link.Requested[machine] = from;
            }
            request = new(link.Machine.Binding, machine.LocalSeat, from, machine == link.Departing);
        }
        _ = SendStoryLine(link, StoryWire.EncodeReplay(request));
    }

    private void ApplyStoryReplay(StoryReplayDelivery delivery, object? peer)
    {
        var (link, replay, requestPeer) = delivery;
        bool current = StoryPeerCurrent(link, peer) && StoryWorldMatches(link.Machine.Binding, true);
        var machine = replay.Departing ? link.Departing! : link.Machine;
        IEnumerable<StoryFrame>? frames;
        lock (link)
        {
            if (requestPeer) link.RepairQueued.Remove(machine);
            else link.ReplayControls.Remove((replay.Departing, replay.Unavailable));
            if (!current || !StoryScopeCurrent(link)) return;
            if (replay.Unavailable)
            {
                if (machine.Next(IsHost ? StoryKind.Applied : StoryKind.Baseline, replay.Sender) == replay.From)
                {
                    link.RepairThrough.TryAdd(machine, replay.From);
                    link.Recovery = new(StoryStatus.SnapshotRequired, MissingSequence: replay.From, Reason: StoryReason.Gap);
                }
                return;
            }
            frames = requestPeer ? null : machine.ReplayFrom(replay);
        }
        if (requestPeer) RequestStoryReplay(link, machine);
        else if (frames == null)
            _ = SendStoryLine(link, StoryWire.EncodeReplay(replay with { Sender = machine.LocalSeat, Unavailable = true }));
        else foreach (var f in frames) _ = SendStoryLine(link, StoryWire.Encode(f));
    }

    private bool BeforeSuccessorFence(StoryDelivery delivery, object? peer)
    {
        // The PT3R reader cuts positions immediately. Its FIFO fence still follows this
        // already-admitted commit. Only the matching departing transaction can consume it.
        if (IsHost || delivery.Frame is not { Kind: StoryKind.SuccessorCommit, Body.Successor: { } s } ||
            !StoryPeerCurrent(delivery.Link, peer, checkCut: false) ||
            !StoryWorldMatches(delivery.Link.Machine.Binding, true, atSuccessorFence: true)) return false;
        lock (RestartSync)
            return RestartBarrierPending &&
                Volatile.Read(ref _positionWorld) == delivery.Link.LocalWorld + 1 &&
                MatchesClientStoryBoundary(s);
    }

    private bool MatchesClientStoryBoundary(StorySuccessor successor) =>
        Restart.HasBegin && Restart.Phase != TwinCells.Restart.RestartPhase.Failed &&
        Restart.Generation == successor.Generation && _receiveRestartGeneration == successor.Generation &&
        Restart.RunSeed == successor.Seed && Restart.SeedFloor == successor.SeedFloor && Restart.GraphFloor == successor.GraphFloor;

    // Called with RestartSync held, after the framed BEGIN fence has drained.
    internal bool StoryAllowsClientRestart()
    {
        var link = Volatile.Read(ref _story);
        if (link == null || !StoryScopeCurrent(link) || Volatile.Read(ref _positionWorld) != link.LocalWorld + 1)
            return true;
        lock (link)
        {
            var (successor, committed) = link.Machine.SuccessorBoundary;
            return successor == null || (committed && MatchesClientStoryBoundary(successor));
        }
    }

    // Called inside the host authority lock. COMMIT is enqueued under this same lock.
    private bool StoryAllowsHostRestart(int seed, long generation, long seedFloor, long graphFloor, HashSet<object> peers)
    {
        var link = Volatile.Read(ref _story);
        if (link == null || !StoryScopeCurrent(link) || link.LocalWorld != Volatile.Read(ref _positionWorld))
            return true;
        lock (link)
        {
            var (successor, committed) = link.Machine.SuccessorBoundary;
            if (successor == null) return true;
            var writes = link.Peer is ClientConnection tcp ? tcp.WorldWrites : ((SteamClientConnection)link.Peer!).WorldWrites;
            return committed && !writes.Closed && peers.Contains(link.Peer!) && successor.Seed == seed &&
                successor.Generation == generation && successor.SeedFloor == seedFloor && successor.GraphFloor == graphFloor;
        }
    }

    private void ApplyStory(StoryDelivery delivery, int seat, object? peer)
    {
        var link = delivery.Link;
        bool current = StoryPeerCurrent(link, peer) && StoryWorldMatches(link.Machine.Binding, true);
        bool retiring = !current && BeforeSuccessorFence(delivery, peer);
        StoryReceipt r;
        StoryMachine machine;
        var released = new List<(StoryFrame Frame, StoryReceipt Receipt)>();
        lock (link)
        {
            machine = link.For(delivery.Frame.Kind)!;
            link.Queued.Remove((machine, delivery.Frame.Sequence));
            if ((!current && !retiring) || !StoryScopeCurrent(link)) return;
            r = retiring ? machine.ReceiveSuccessorAtFence(delivery.Frame, seat) : machine.Receive(delivery.Frame, seat, released: released);
            long next = machine.Next(delivery.Frame.Kind, seat);
            if (link.Requested.TryGetValue(machine, out long from) && next > from)
                link.Requested.Remove(machine);
            if (link.RepairThrough.TryGetValue(machine, out long through) && next > through)
            {
                link.RepairThrough.Remove(machine);
                if (link.Recovery.Status == StoryStatus.SnapshotRequired) link.Recovery = default;
            }
            NoteStoryRecovery(link, delivery.Frame, r, released);
        }
        if (StoryScopeCurrent(link)) NotifyStory(link, delivery.Frame, r, released);
        if (r.MissingSequence > 0) RequestStoryReplay(link, machine);
    }

    private static void NoteStoryRecovery(StoryLink link, StoryFrame frame, StoryReceipt current, List<(StoryFrame Frame, StoryReceipt Receipt)> released)
    {
        void Record(StoryFrame f, StoryReceipt r)
        {
            if (r.Status == StoryStatus.SnapshotRequired) link.Recovery = r;
            else if (link.Recovery.Status != StoryStatus.SnapshotRequired)
            {
                if (r.Status is StoryStatus.Gap or StoryStatus.Recover) link.Recovery = r;
                else if (r.Success && f.Kind == StoryKind.Abort && link.Recovery.Action == r.Action)
                    link.Recovery = r with { Status = StoryStatus.Recover };
                else if (r.Status == StoryStatus.Accepted && f.Kind is StoryKind.Permit or StoryKind.EpisodePrepare)
                    link.Recovery = default;
            }
        }
        Record(frame, current);
        foreach (var e in released) Record(e.Frame, e.Receipt);
        if (link.Recovery.Status == StoryStatus.Gap && !link.Machine.WaitingForGap && link.Departing?.WaitingForGap != true)
            link.Recovery = default;
    }

    private void NotifyStory(StoryLink link, StoryFrame frame, StoryReceipt receipt, List<(StoryFrame Frame, StoryReceipt Receipt)> released)
    {
        void Notify(StoryFrame f, StoryReceipt r)
        {
            try { link.Recording?.Accept(f, r); }
            catch (Exception ex) { ManualStoryRuntime.Pending(ex); return; }
            if (r.Success && f.Kind == StoryKind.Advance) LobbySession.InvalidateLocalContinueSaveStateCache();
            if (IsHost && r is { Status: StoryStatus.Recover, Reason: StoryReason.Overflow } &&
                f.Kind is StoryKind.Overflow or StoryKind.Step or StoryKind.Finished)
                PublishStory(new(StoryKind.Abort, f.Binding, 1, link.Machine.Next(StoryKind.Abort, 1),
                    new(Source: f.Body.Source, Action: r.Action, Revision: r.Revision, Reason: StoryReason.Overflow)), out _);
            if (r.Success && link.Machine.SettleDecline(f) is { } settled) PublishStory(settled, out _);
            StoryReceived?.Invoke(f, r);
        }
        Notify(frame, receipt);
        foreach (var e in released) Notify(e.Frame, e.Receipt);
    }

    // Host actor witnesses stay on the host. Authority and recovery traffic
    // is targeted to this binding's admitted partner.
    internal StoryReceipt PublishStory(StoryFrame frame, out Task sent)
    {
        sent = Task.CompletedTask;
        var link = Volatile.Read(ref _story);
        if (link == null || !StoryPeerCurrent(link, link.Peer) || !StoryWorldMatches(link.Machine.Binding, true))
            return new(StoryStatus.Rejected);
        var machine = link.For(frame.Kind);
        if (machine == null || !StoryWire.Valid(frame) || !machine.Addressed(frame, machine.LocalSeat, true))
            return new(StoryStatus.Rejected);
        try
        {
            if (frame.Binding == link.Machine.Binding && link.Recorder?.Witness(frame) == false)
                return new(StoryStatus.Recover, Reason: StoryReason.DiskFailure);
        }
        catch (Exception ex)
        {
            ManualStoryRuntime.Pending(ex);
            return new(StoryStatus.Recover, Reason: StoryReason.DiskFailure);
        }
        var released = new List<(StoryFrame Frame, StoryReceipt Receipt)>();
        StoryReceipt receipt;
        if (IsHost && frame.Kind is StoryKind.SuccessorPrepare or StoryKind.SuccessorCommit)
        {
            lock (_hostCacheSync)
            {
                var (generation, seedFloor, graphFloor) = NextHostRestartBoundary();
                var successor = frame.Body.Successor!;
                if (!StoryScopeCurrent(link) || RestartPending || successor.Generation != generation ||
                    successor.SeedFloor != seedFloor || successor.GraphFloor != graphFloor)
                    return new(StoryStatus.Rejected);
                receipt = ReduceStoryPublication(link, machine, ref frame, released);
                if (receipt.Issued) sent = QueuePeerWriteLocked(link.Peer!, StoryWire.Encode(frame) + "\n");
            }
        }
        else
        {
            receipt = ReduceStoryPublication(link, machine, ref frame, released);
            if (receipt.Issued && (!IsHost || StoryWire.Authority(frame.Kind))) sent = SendStoryLine(link, StoryWire.Encode(frame));
        }
        if (StoryScopeCurrent(link)) NotifyStory(link, frame, receipt, released);
        return receipt;
    }

    private static StoryReceipt ReduceStoryPublication(StoryLink link, StoryMachine machine, ref StoryFrame frame,
        List<(StoryFrame Frame, StoryReceipt Receipt)> released)
    {
        lock (link)
        {
            frame = machine.ForPublication(frame);
            var receipt = machine.Receive(frame, machine.LocalSeat, local: true, released: released);
            NoteStoryRecovery(link, frame, receipt, released);
            return receipt;
        }
    }
}
