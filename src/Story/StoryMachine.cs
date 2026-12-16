// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;

namespace TwinCells.Story;

internal enum StoryStatus { Rejected, Accepted, Duplicate, Gap, SnapshotRequired, Recover, Superseded, Declined, Stale }
internal readonly record struct StoryReceipt(StoryStatus Status, long Action = 0, long Revision = 0,
    int Step = 0, StoryResults? Results = null, long MissingSequence = 0, StoryReason Reason = 0)
{
    internal bool Success => Status is StoryStatus.Accepted or StoryStatus.Duplicate;
    internal bool Issued => Success || Status == StoryStatus.Gap || (Status == StoryStatus.Recover && Reason == StoryReason.Overflow);
}

// One instance per authenticated two-seat binding and visit. The caller serializes access.
// The host sees both evidence lanes. A replica sees host decisions and its own witnesses.
internal sealed class StoryMachine(StoryBinding binding, bool host)
{
    private sealed class Lane
    {
        internal long Last;
        internal readonly Dictionary<long, StoryFrame> Pending = new();
        internal readonly Dictionary<long, (StoryFrame Frame, StoryReceipt Receipt)> History = new();
    }

    private sealed class Occurrence(StorySource offer, long revision)
    {
        internal readonly StorySource Offer = offer;
        internal readonly long OfferedAt = revision;
        internal long Request;
        internal int Picker;
        internal Transaction? Transaction;
    }

    private sealed class Transaction(long id)
    {
        internal readonly long Id = id;
        internal long Revision;
        internal int Index, Ready, Applied, Durable, Saved, Presented, Finished, Votes, SuccessorReady, Live;
        internal StoryOutcome? Witness;
        internal StoryResults? Results;
        internal StorySuccessor? Successor;
        internal bool Complete, SkipAuthorized, SuccessorCommitted, DeclineSettled;
        internal StoryReason Aborted;
        internal long SeedSequence, GraphSequence;
        // A route has at most 16 steps. Each slot can contain one immutable body.
        internal readonly Dictionary<(StoryKind, int Seat, int Index), StoryBody> Evidence = new();
        internal readonly Dictionary<(StoryKind, int Seat, int Index), StoryFrame> Future = new();
        internal StoryReceipt Receipt(StoryStatus status) => new(status, Id, Revision, Index, Results, Reason: Aborted);
    }

    private readonly Lane[] _lanes = [new(), new(), new()]; // host decisions, host witnesses, partner witnesses
    private readonly Dictionary<long, Occurrence> _sources = new();
    private readonly long[] _requestFloor = new long[2];
    private StorySnapshot? _baseline;
    private long _baselineRevision, _lastAction;
    private int _baselineApplied;
    private Transaction? _active;
    private StoryBinding? _liveBinding;
    internal long Revision { get; private set; }
    internal StoryBinding Binding => binding;
    internal int LocalSeat => host ? 1 : binding.Store.PartnerSeat;
    internal bool WaitingForGap => _active?.Future.Count > 0 || _lanes[0].Pending.Count != 0 ||
        _lanes[1].Pending.Count != 0 || _lanes[2].Pending.Count != 0;
    private static StoryReceipt Reject => new(StoryStatus.Rejected);
    private static StoryReceipt Accept => new(StoryStatus.Accepted);
    private static int Bit(int seat) => seat == 1 ? 1 : 2;
    private Lane Stream(StoryKind kind, int seat) => _lanes[StoryWire.Authority(kind) ? 0 : seat == 1 ? 1 : 2];
    internal long Next(StoryKind kind, int seat) => Stream(kind, seat).Last + 1;

    internal IEnumerable<StoryFrame>? ReplayFrom(StoryReplay request)
    {
        var lane = Stream(host ? StoryKind.Baseline : StoryKind.Applied, LocalSeat);
        if (request.From <= lane.Last - StoryWire.Window) return null;
        var frames = new List<StoryFrame>();
        for (long n = request.From; n <= lane.Last; n++)
        {
            var f = lane.History[n].Frame;
            if (f.Binding == request.Binding && (f.Kind == StoryKind.SuccessorLive) == request.Departing)
                frames.Add(f);
        }
        return frames;
    }

    // The local native callback supplies its actual viewing. Only the host sees both
    // completions and can describe the shared result on the final credits ADVANCE.
    internal StoryFrame ForPublication(StoryFrame f)
    {
        var b = f.Body;
        if (!_sources.TryGetValue(b.Source, out var s) || s.Transaction is not { } t || t.Id != b.Action) return f;
        if (host && f.Kind == StoryKind.Advance && b.Phase == StoryPhase.Credits && b.Reason == 0 &&
            b.CreditsOutcome == 0 && t.Index == b.Index && t.Finished == 3 && Skipped(t, b.Index))
            return f with { Body = b with { CreditsOutcome = StoryReason.NativeSkip } };
        // Make an overrun explicit on the wire. The host may have moved on by the
        // time it reads this witness, so it cannot infer overflow from its own index.
        if (!host && f.Kind is StoryKind.Step or StoryKind.Finished && t.Aborted == 0 && t.Results != null &&
            !t.Complete && b.Revision == t.Revision && b.Index - t.Index > StoryWire.FutureSteps && PhaseMatches(s, b))
            return f with { Kind = StoryKind.Overflow, Body = new(Source: b.Source, Action: b.Action, Revision: b.Revision) };
        return f;
    }

    private bool Skipped(Transaction t, int index) =>
        t.Evidence.GetValueOrDefault((StoryKind.Finished, 1, index))?.Reason == StoryReason.NativeSkip ||
        t.Evidence.GetValueOrDefault((StoryKind.Finished, binding.Store.PartnerSeat, index))?.Reason == StoryReason.NativeSkip;

    internal bool EnterSuccessor(StoryBinding next)
    {
        if (_active is not { SuccessorCommitted: true, Successor: { } s } || !next.Valid() ||
            next.Store != (binding.Store with { CoopId = s.CoopId, BaseRevision = s.Checkpoint }) ||
            next.World.Session != binding.World.Session || next.World.Run != s.Run || next.World.Launch != s.Launch ||
            next.World.Seed != s.Seed || next.World.Restart != s.Generation || next.World.Ticket.Epoch != s.Epoch ||
            next.World.Ticket.Connection != binding.World.Ticket.Connection || next.World.Ticket.RunNonce == binding.World.Ticket.RunNonce ||
            next.World.Level != "PrisonStart" || next.World.Branch != "0" || (_liveBinding != null && _liveBinding != next)) return false;
        _liveBinding = next;
        return true;
    }

    internal (StorySuccessor? Successor, bool Committed) SuccessorBoundary =>
        (_active?.Successor, _active?.SuccessorCommitted == true);

    // Both passes use transport-derived seat. Local host input enters the same
    // witness lane used by a remote actor. No client can publish host decisions.
    internal bool Addressed(StoryFrame f, int seat, bool local) =>
        (f.Kind == StoryKind.SuccessorLive ? f.Binding == _liveBinding : _liveBinding == null && f.Binding == binding) &&
        f.Sender == seat && (seat == 1 || seat == binding.Store.PartnerSeat) &&
        (local ? seat == LocalSeat : seat != LocalSeat) &&
        (StoryWire.Authority(f.Kind) ? seat == 1 : host || local);

    internal StoryReceipt Inspect(StoryFrame f, int seat, bool local)
    {
        if (!Addressed(f, seat, local)) return Reject;
        var lane = Stream(f.Kind, seat);
        if (lane.History.TryGetValue(f.Sequence, out var old))
        {
            if (old.Frame != f) return Reject;
            if (!old.Receipt.Success) return old.Receipt;
            return old.Receipt with { Status = StoryStatus.Duplicate };
        }
        if (f.Sequence <= lane.Last) return Reject;
        if (f.Sequence - lane.Last > StoryWire.Window)
            return new(StoryStatus.SnapshotRequired, MissingSequence: lane.Last + 1, Reason: StoryReason.Gap);
        if (lane.Pending.TryGetValue(f.Sequence, out var pending))
            return pending == f ? new(StoryStatus.Gap, MissingSequence: lane.Last + 1) : Reject;
        return Accept;
    }

    internal StoryReceipt Receive(StoryFrame f, int seat, bool local = false,
        List<(StoryFrame Frame, StoryReceipt Receipt)>? released = null)
    {
        if (!StoryWire.Valid(f)) return Reject;
        var admission = Inspect(f, seat, local);
        if (admission.Status != StoryStatus.Accepted) return admission;
        var lane = Stream(f.Kind, seat);
        if (f.Sequence != lane.Last + 1)
        {
            if (local) return Reject; // a proposal has no wire sequence until issued
            lane.Pending.Add(f.Sequence, f);
            return new(StoryStatus.Gap, MissingSequence: lane.Last + 1);
        }
        var first = ApplyOrdered(lane, f, local, released);
        while (lane.Pending.Remove(lane.Last + 1, out var queued))
        {
            int position = released?.Count ?? 0;
            var later = ApplyOrdered(lane, queued, false, released);
            released?.Insert(position, (queued, later));
        }
        return first;
    }

    // At the retiring FIFO fence only the prepared successor decision may cross.
    // Never drain other buffered old-world work into the new run.
    internal StoryReceipt ReceiveSuccessorAtFence(StoryFrame f, int seat)
    {
        if (f.Kind != StoryKind.SuccessorCommit || !StoryWire.Valid(f) || f.Sequence != Next(f.Kind, seat) ||
            Inspect(f, seat, false).Status != StoryStatus.Accepted) return Reject;
        return ApplyOrdered(Stream(f.Kind, seat), f, false, null);
    }

    private StoryReceipt ApplyOrdered(Lane lane, StoryFrame f, bool local, List<(StoryFrame, StoryReceipt)>? released)
    {
        var result = Reduce(f, released);
        // Authentication, codec and sequence conflicts were checked at admission.
        // Every issued frame settles its sequence, including a refused state change.
        if (!local || result.Issued)
        {
            lane.Last = f.Sequence;
            lane.History.Remove(lane.Last - StoryWire.Window);
            lane.History.Add(lane.Last, (f, result));
        }
        return result;
    }

    private StoryReceipt Reduce(StoryFrame f, List<(StoryFrame, StoryReceipt)>? released)
    {
        var b = f.Body;
        if (f.Kind == StoryKind.Baseline)
        {
            if (_baseline != null) return _baseline == b.Snapshot && _baselineRevision == b.Revision ?
                new(StoryStatus.Duplicate, Revision: _baselineRevision) : Reject;
            if (b.Revision < binding.Store.BaseRevision) return Reject;
            _baseline = b.Snapshot;
            Revision = _baselineRevision = b.Revision;
            return Accept;
        }
        if (_baseline == null) return Reject;
        if (f.Kind == StoryKind.Applied && b.Action == 0)
        {
            if (b.Revision != _baselineRevision) return Reject;
            var bit = Bit(f.Sender);
            bool duplicate = (_baselineApplied & bit) != 0;
            _baselineApplied |= bit;
            return new(duplicate ? StoryStatus.Duplicate : StoryStatus.Accepted, Revision: b.Revision);
        }
        if (f.Kind == StoryKind.SourceOpen)
        {
            if (_sources.TryGetValue(b.Source, out var known))
                return known.Offer == b.Offer && known.OfferedAt == b.Revision ? new(StoryStatus.Duplicate) : Reject;
            long offset = b.Source - _baseline.Floor;
            if (offset <= 0 || b.Revision != Revision || !Acknowledged(_baselineApplied)) return Reject;
            if (offset > 64) return new(StoryStatus.SnapshotRequired, Reason: StoryReason.Overflow);
            if ((_baseline.Used & (1UL << ((int)offset - 1))) != 0) return Reject;
            foreach (var registered in _sources.Values)
                if (registered.Offer.Route == b.Offer!.Route && registered.Offer.Marker == b.Offer.Marker &&
                    registered.Offer.Ordinal == b.Offer.Ordinal) return Reject;
            _sources.Add(b.Source, new(b.Offer!, b.Revision));
            return Accept;
        }
        if (!_sources.TryGetValue(b.Source, out var source)) return Reject;
        if (f.Kind == StoryKind.Intent) return Intent(source, f);
        if (f.Kind is StoryKind.Permit or StoryKind.EpisodePrepare) return Reserve(source, f);
        var t = source.Transaction;
        if (t == null || b.Action != t.Id)
            return b.Action <= _lastAction ? new(StoryStatus.Stale, b.Action, b.Revision) : Reject;
        var key = (f.Kind, f.Sender, EvidenceIndex(f));
        if (t.Aborted != 0 && f.Kind is not (StoryKind.Abort or StoryKind.DeclineSettled))
        {
            // A picker may already have consumed an award. Keep that proof for
            // settlement even though the cancelled action cannot earn a commit.
            if (t.Aborted == StoryReason.Declined && f.Kind == StoryKind.Observed && f.Sender == source.Picker &&
                b.Revision == t.Revision && t.Results == null && StoryRoutes.Award(source.Offer.Route) &&
                StoryRoutes.Allows(source.Offer, b.Witness!)) t.Witness ??= b.Witness;
            return t.Receipt(t.Aborted == StoryReason.Declined ? StoryStatus.Declined : StoryStatus.Stale);
        }
        if (t.Evidence.TryGetValue(key, out var previous))
        {
            if (previous != b) return Reject;
            if (f.Kind == StoryKind.Advance && b.Reason == StoryReason.NativeSkip &&
                t.Evidence.ContainsKey((StoryKind.Finished, LocalSeat, b.Index))) return t.Receipt(StoryStatus.Superseded);
            return t.Receipt(StoryStatus.Duplicate);
        }
        if (t.Future.TryGetValue(key, out var held) && held.Body != b) return Reject;
        if (f.Kind == StoryKind.Overflow)
            return t.Results != null && !t.SuccessorCommitted && b.Revision == t.Revision ? Overflow(t) : Reject;
        if (f.Kind is StoryKind.Step or StoryKind.Finished && (b.Index > t.Index ||
            (b.Index == t.Index && f.Kind == StoryKind.Finished && (t.Presented & Bit(f.Sender)) == 0)))
            return HoldStep(source, t, f);
        var receipt = Transition(source, t, f, released);
        if (receipt.Success || (f.Kind == StoryKind.Advance && receipt.Status == StoryStatus.Superseded))
            t.Evidence.Add(key, b);
        return receipt;
    }

    private bool Acknowledged(int bits) => host ? bits == 3 : (bits & Bit(LocalSeat)) != 0;

    // Permission to invoke a mutual native skip and advancement after its two
    // actual completion witnesses are different host decisions at the same step.
    private static int EvidenceIndex(StoryFrame f) => f.Kind == StoryKind.Advance && f.Body.Reason == StoryReason.NativeSkip ?
        ~f.Body.Index : f.Body.Index;

    private StoryReceipt Intent(Occurrence s, StoryFrame f)
    {
        var b = f.Body;
        if (b.Revision != s.OfferedAt) return Reject;
        if (s.Transaction is { } existing)
        {
            if (existing.Aborted == 0) return existing.Receipt(StoryStatus.Duplicate);
            if (existing.Aborted != StoryReason.Declined) return existing.Receipt(StoryStatus.Stale);
            if (b.Request <= _requestFloor[f.Sender == 1 ? 0 : 1]) return existing.Receipt(StoryStatus.Duplicate);
            if (existing.Results != null || existing.Witness != null || (NeedsDeclineSettlement(s) && !existing.DeclineSettled))
                return existing.Receipt(StoryStatus.Declined);
            s.Transaction = null;
            s.Request = 0;
            s.Picker = 0;
        }
        int index = f.Sender == 1 ? 0 : 1;
        if (s.Picker != 0)
        {
            if (s.Picker == f.Sender) return s.Request == b.Request ? new(StoryStatus.Duplicate) : Reject;
            _requestFloor[index] = Math.Max(_requestFloor[index], b.Request);
            return new(StoryStatus.Superseded);
        }
        if (b.Request <= _requestFloor[index]) return Reject;
        _requestFloor[index] = s.Request = b.Request;
        s.Picker = f.Sender;
        return Accept;
    }

    private StoryReceipt Reserve(Occurrence s, StoryFrame f)
    {
        var b = f.Body;
        if (b.Revision != s.OfferedAt || (f.Kind == StoryKind.Permit) != StoryRoutes.Award(s.Offer.Route)) return Reject;
        if (s.Transaction is { } previous)
        {
            if (previous.Id == b.Action && s.Picker == b.Picker && s.Request == b.Request)
                return previous.Receipt(StoryStatus.Duplicate);
            if (host || previous.Aborted != StoryReason.Declined || previous.Results != null || previous.Witness != null) return Reject;
        }
        if (_active != null || b.Action <= _lastAction ||
            (host && (s.Picker != b.Picker || s.Request != b.Request))) return Reject;
        // The replica may have asked concurrently. Only the authenticated host
        // designates the winning actor and request.
        s.Picker = b.Picker;
        s.Request = b.Request;
        _lastAction = b.Action;
        _active = s.Transaction = new(b.Action) { Revision = s.OfferedAt };
        return _active.Receipt(StoryStatus.Accepted);
    }

    private StoryReceipt Transition(Occurrence s, Transaction t, StoryFrame f, List<(StoryFrame, StoryReceipt)>? released)
    {
        var b = f.Body;
        int bit = Bit(f.Sender);
        if (f.Kind == StoryKind.Commit)
        {
            if (t.Results != null || b.Revision != Revision + 1 || !Acknowledged(t.Ready) ||
                !StoryRoutes.Allows(s.Offer, b.Results!.Host) || !StoryRoutes.Allows(s.Offer, b.Results.Partner)) return Reject;
            if (StoryRoutes.Award(s.Offer.Route) && (host || s.Picker == LocalSeat) &&
                t.Witness != (s.Picker == 1 ? b.Results.Host : b.Results.Partner)) return Reject;
            t.Results = b.Results;
            t.Revision = Revision = b.Revision;
            t.Complete = StoryRoutes.Award(s.Offer.Route);
            return t.Receipt(StoryStatus.Accepted);
        }
        if (b.Revision != t.Revision) return Reject;
        switch (f.Kind)
        {
            case StoryKind.Ready:
                if (t.Results != null) return Reject;
                t.Ready |= bit;
                break;
            case StoryKind.Observed:
                if (t.Results != null || !StoryRoutes.Award(s.Offer.Route) || s.Picker != f.Sender ||
                    (t.Ready & bit) == 0 || !StoryRoutes.Allows(s.Offer, b.Witness!)) return Reject;
                t.Witness = b.Witness;
                break;
            case StoryKind.Abort:
                if (t.SuccessorCommitted || t.Live != 0 ||
                    (host && b.Reason == StoryReason.Declined && t.Results == null && t.Witness != null)) return Reject;
                EndTransaction(t, b.Reason);
                break;
            case StoryKind.DeclineSettled:
                if (t.Aborted != StoryReason.Declined || t.Results != null || !NeedsDeclineSettlement(s) ||
                    f.Sender != s.Picker || (t.Witness != null && t.Witness != b.Witness) ||
                    (b.Witness != null && !StoryRoutes.Allows(s.Offer, b.Witness))) return Reject;
                t.DeclineSettled = true;
                t.Witness = b.Witness;
                break;
            default:
                if (t.Results == null) return Reject;
                return AfterCommit(s, t, f, bit, released);
        }
        return t.Receipt(StoryStatus.Accepted);
    }

    private StoryReceipt AfterCommit(Occurrence s, Transaction t, StoryFrame f, int bit, List<(StoryFrame, StoryReceipt)>? released)
    {
        var b = f.Body;
        switch (f.Kind)
        {
            case StoryKind.Applied:
                t.Applied |= bit;
                break;
            case StoryKind.Durable:
                if ((t.Applied & bit) == 0) return Reject;
                t.Durable |= bit;
                break;
            case StoryKind.Saved:
                if (!t.Complete || (t.Durable & bit) == 0) return Reject;
                t.Saved |= bit;
                if (Acknowledged(t.Saved) && !StoryRoutes.Terminal(s.Offer.Route) && _active == t) _active = null;
                break;
            case StoryKind.Step:
            case StoryKind.Finished:
            case StoryKind.SkipVote:
            case StoryKind.Advance:
                if (t.Complete || !PhaseMatches(s, b) || t.Index != b.Index) return Reject;
                return Presentation(s, t, f, bit, released);
            case StoryKind.SuccessorPrepare:
                if (!StoryRoutes.Terminal(s.Offer.Route) || !t.Complete || !Acknowledged(t.Saved) ||
                    t.Successor != null || b.Successor!.Checkpoint != t.Revision) return Reject;
                t.Successor = b.Successor;
                break;
            case StoryKind.SuccessorReady:
                if (t.Successor != b.Successor || t.SuccessorCommitted) return Reject;
                t.SuccessorReady |= bit;
                break;
            case StoryKind.SuccessorCommit:
                if (t.Successor != b.Successor || !Acknowledged(t.SuccessorReady) || t.SuccessorCommitted) return Reject;
                t.SuccessorCommitted = true;
                break;
            case StoryKind.SuccessorLive:
                if (!t.SuccessorCommitted || t.Successor != b.Successor ||
                    (t.Live != 0 && (b.SeedSequence != t.SeedSequence || b.GraphSequence != t.GraphSequence))) return Reject;
                t.SeedSequence = b.SeedSequence;
                t.GraphSequence = b.GraphSequence;
                t.Live |= bit;
                break;
            default: return Reject;
        }
        return t.Receipt(StoryStatus.Accepted);
    }

    private static bool PhaseMatches(Occurrence s, StoryBody b)
    {
        var steps = StoryRoutes.Steps(s.Offer.Route);
        return b.Index < steps.Length && steps[b.Index] == b.Phase;
    }

    private bool NeedsDeclineSettlement(Occurrence s) => StoryRoutes.Award(s.Offer.Route) && s.Picker == binding.Store.PartnerSeat;

    internal StoryFrame? SettleDecline(StoryFrame abort)
    {
        if (host || abort.Kind != StoryKind.Abort || abort.Body.Reason != StoryReason.Declined ||
            !_sources.TryGetValue(abort.Body.Source, out var s) || !NeedsDeclineSettlement(s) ||
            s.Transaction is not { Results: null, DeclineSettled: false } t || t.Id != abort.Body.Action) return null;
        return new(StoryKind.DeclineSettled, binding, LocalSeat, Next(StoryKind.DeclineSettled, LocalSeat),
            new(Source: abort.Body.Source, Action: t.Id, Revision: t.Revision, Witness: t.Witness));
    }

    private void EndTransaction(Transaction t, StoryReason reason)
    {
        t.Aborted = reason;
        foreach (var f in t.Future.Values)
            SetHeldReceipt(f, t.Receipt(reason == StoryReason.Declined ? StoryStatus.Declined : StoryStatus.Stale));
        t.Future.Clear();
        if (_active == t) _active = null;
    }

    private StoryReceipt Overflow(Transaction t)
    {
        // A replica reports its overrun but still follows all intervening host decisions.
        if (host) EndTransaction(t, StoryReason.Overflow);
        return t.Receipt(StoryStatus.Recover) with { Reason = StoryReason.Overflow };
    }

    private StoryReceipt HoldStep(Occurrence s, Transaction t, StoryFrame f)
    {
        var b = f.Body;
        if (t.Results == null || t.Complete || b.Revision != t.Revision || !PhaseMatches(s, b)) return Reject;
        if (b.Index - t.Index > StoryWire.FutureSteps)
            return Overflow(t);
        var key = (f.Kind, f.Sender, b.Index);
        if (t.Future.TryGetValue(key, out var previous) && previous.Body != b) return Reject;
        t.Future.TryAdd(key, f);
        return t.Receipt(StoryStatus.Gap) with { Reason = StoryReason.Gap };
    }

    private StoryReceipt Presentation(Occurrence s, Transaction t, StoryFrame f, int bit, List<(StoryFrame, StoryReceipt)>? released)
    {
        var b = f.Body;
        switch (f.Kind)
        {
            case StoryKind.Step:
                t.Presented |= bit;
                var finishedKey = (StoryKind.Finished, f.Sender, t.Index);
                if (t.Future.TryGetValue(finishedKey, out var finished))
                    ReleaseWitness(s, t, finished, bit, released);
                break;
            case StoryKind.SkipVote:
                if (b.Phase != StoryPhase.Credits || (t.Presented & bit) == 0 || (t.Finished & bit) != 0) return Reject;
                t.Votes |= bit;
                break;
            case StoryKind.Finished:
                if ((t.Presented & bit) == 0 || (b.Reason == StoryReason.NativeSkip &&
                    (b.Phase != StoryPhase.Credits || !t.SkipAuthorized))) return Reject;
                t.Finished |= bit;
                t.Future.Remove((f.Kind, f.Sender, b.Index));
                break;
            case StoryKind.Advance:
                if (b.Reason == StoryReason.NativeSkip)
                {
                    if (b.Phase != StoryPhase.Credits || !Acknowledged(t.Votes) || (host && t.Finished != 0)) return Reject;
                    t.SkipAuthorized = true;
                    if (t.Finished != 0) return t.Receipt(StoryStatus.Superseded);
                    break;
                }
                if (!Acknowledged(t.Finished) || !StoryRoutes.PhaseResults(b.Phase, b.Results)) return Reject;
                if (b.Phase == StoryPhase.Credits &&
                    (host ? Skipped(t, t.Index) != (b.CreditsOutcome == StoryReason.NativeSkip) :
                    (Skipped(t, t.Index) && b.CreditsOutcome == 0) || (b.CreditsOutcome != 0 && !t.SkipAuthorized))) return Reject;
                t.Index++;
                t.Presented = t.Finished = t.Votes = 0;
                t.SkipAuthorized = false;
                t.Complete = t.Index == StoryRoutes.Steps(s.Offer.Route).Length;
                // Only apply real queued witnesses. An absent step is never synthesized.
                foreach (int seat in new[] { 1, binding.Store.PartnerSeat })
                {
                    var key = (StoryKind.Step, seat, t.Index);
                    if (!t.Future.Remove(key, out var future)) continue;
                    ReleaseWitness(s, t, future, Bit(seat), released);
                }
                if (b.Phase == StoryPhase.Credits)
                    return t.Receipt(StoryStatus.Accepted) with { Reason = b.CreditsOutcome == 0 ? StoryReason.Watched : b.CreditsOutcome };
                break;
        }
        return t.Receipt(StoryStatus.Accepted);
    }

    private void ReleaseWitness(Occurrence s, Transaction t, StoryFrame f, int bit, List<(StoryFrame, StoryReceipt)>? released)
    {
        int position = released?.Count ?? 0;
        var result = Presentation(s, t, f, bit, released);
        var key = (f.Kind, f.Sender, f.Body.Index);
        t.Future.Remove(key);
        if (result.Success) t.Evidence.Add(key, f.Body);
        SetHeldReceipt(f, result);
        released?.Insert(position, (f, result));
    }

    private void SetHeldReceipt(StoryFrame f, StoryReceipt result)
    {
        var lane = Stream(f.Kind, f.Sender);
        // A sender may have reissued the same held witness with a fresh sequence.
        // Settle all retained copies with the one native outcome.
        for (long n = Math.Max(1, lane.Last - StoryWire.Window + 1); n <= lane.Last; n++)
        {
            var old = lane.History[n];
            if (old.Receipt.Status == StoryStatus.Gap && old.Frame.Kind == f.Kind && old.Frame.Body == f.Body)
                lane.History[n] = (old.Frame, result);
        }
    }

    // The storage stage reads participant-addressed receipts for its journal. This class
    // never upgrades APPLIED to DURABLE or SAVED on behalf of either endpoint.
    internal StoryBody? Evidence(long source, long action, StoryKind kind, int seat, int index = 0) =>
        _sources.TryGetValue(source, out var s) && s.Transaction is { } t && t.Id == action
            ? t.Evidence.GetValueOrDefault((kind, seat, index)) : null;
}
