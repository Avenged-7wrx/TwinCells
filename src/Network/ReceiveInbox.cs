using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Text;

namespace TwinCells.Network;

// One FIFO per physical connection. A slot is charged for the UTF-8 line and newline.
// None of the code under the gate calls back into the game or the transport.
internal sealed partial class ReceiveInbox(int maxItems = 16_384, int maxBytes = 16 * 1024 * 1024)
{
    internal long LastLine;
    internal readonly record struct PoseStamp(long Time, long Epoch, long Segment, long SlotBase, double X, double Y, long SenderClock)
    {
        // Replaced together with the coordinates, even when the new pose overwrites a queued one.
        internal PoseFields? Parsed { get; init; }
    }
    internal sealed record PoseFields(int Id, int Direction, bool HasDirection, string? Level, long Sequence, long? Generation);
    internal readonly record struct HistorySample(long Time, long Sequence, double X, double Y, long SenderClock, int Dir);

    internal class Item(string line, int actor, string? world, long barrier, int bytes)
    {
        internal string Line = line;
        internal long Arrival;
        internal readonly int Actor = actor;
        internal int Bytes = bytes;
        internal readonly string? World = world;
        internal long Barrier = barrier;
        internal int LootTagLength;
        internal PoseStamp Stamp;
        internal long Sequence;
        // A timed history has twelve endpoints, including the newest item itself.
        private const int EarlierCapacity = 11;
        private HistorySample[]? _earlier;
        private int _first;
        internal int EarlierCount { get; private set; }
        internal HistorySample EarlierAt(int index) => _earlier![(_first + index) % EarlierCapacity];

        // Earlier endpoints affect display only. One callback applies and relays the latest pose.
        internal void ReplacePose(string line, long sequence, PoseStamp stamp)
        {
            // A single socket read can carry distinct sender times with an identical arrival.
            if (stamp.Time > Stamp.Time || Stamp.SenderClock >= 0 || stamp.SenderClock >= 0)
            {
                _earlier ??= new HistorySample[EarlierCapacity];
                int index = (_first + EarlierCount) % EarlierCapacity;
                _earlier[index] = new(Stamp.Time, Sequence, Stamp.X, Stamp.Y, Stamp.SenderClock,
                    Stamp.Parsed?.Direction ?? 1);
                if (EarlierCount == EarlierCapacity) _first = (_first + 1) % EarlierCapacity;
                else EarlierCount++;
            }
            Line = line;
            Arrival = ReceiveLog.Arrival;
            Stamp = stamp;
            Sequence = sequence;
        }
        internal bool PublishedAuthority;
        internal bool RetiresOldWorld;
        internal bool OrderedMob;
    }

    internal enum Result { Accepted, Superseded, PoseEvicted, Closed, Exhausted, QueuedRestart }
    private readonly object _gate = new();
    private readonly Queue<Item> _mustKeep = new(), _handshakes = new();
    private Queue<Item>? _heldForBoss;
    // Game-thread only. One deadline for a continuous episode, including a burst of
    // drops from the same death. Taking a prerequisite does not restart the clock.
    private long? lootWaitSince;
    internal bool WaitForLootEffect(bool pending,long now)
    {
        if (!pending) { lootWaitSince = null; return false; }
        lootWaitSince ??= now;
        return now - lootWaitSince.Value < 100;
    }
    private int KeepCount => _mustKeep.Count + (_heldForBoss?.Count ?? 0);
    private Queue<Item> NextKeep => _heldForBoss is { Count: > 0 } ? _heldForBoss : _mustKeep;
    // Poses and reliable work are merged by barrier on dequeue. A reliable item
    // opens its barrier and precedes every pose stamped with that same barrier.
    private readonly Item?[] _poses = new Item?[64];
    private int _poseHead, _poseCount;
    private readonly Item?[] _latest = new Item?[5]; // actors 1..4
    // The local epoch fences queued display samples. The paired generation scopes the actor's ordering floor.
    private readonly (long Sequence, long Epoch, long Generation, long SlotBase, long Segment)[] _acceptedPose = new (long, long, long, long, long)[5];
    private Item? _terminal;
    private Stack<Item>? _lootSlots;
    private Item? _applyingLoot;
    private TaskCompletionSource? _finished, _idle;
    private bool _closed, _applying, _failureReported;
    private int _readers;
    private int _keepBytes, _handshakeBytes;
    // Writers hold _gate. Boot samples this under the decoded move lock, without
    // nesting the two locks. Parking a row in _heldForBoss is not a removal.
    private volatile int _orderedMobs;
    internal int OrderedMobCount => _orderedMobs;
    private bool HasDataLocked => KeepCount != 0 || _poseCount != 0;
    private long _barrier;
    private int Depth => KeepCount + _poseCount + _handshakes.Count + (_terminal == null ? 0 : 1);
    internal int Count { get { lock (_gate) return Depth; } }
    // The standalone queue tests compile without the diagnostics assembly.
    partial void SampleDepth();
    internal long GameplayBoundary => Volatile.Read(ref _barrier);

    internal bool ApplyingThrough(long boundary)
    {
        lock (_gate) return _applyingLoot != null && _applyingLoot.Barrier <= boundary;
    }

    internal bool PendingThrough(long boundary)
    {
        lock (_gate)
            return _applyingLoot != null && _applyingLoot.Barrier <= boundary ||
                NextKeep.TryPeek(out var head) && head.Barrier <= boundary;
    }

    internal void KeepDepth(out int count, out int bytes)
    {
        lock (_gate) { count = KeepCount; bytes = _keepBytes; }
    }

    // Pin an admitted host slot across managed fast-path parsing without holding the
    // peer table lock. Retirement waits asynchronously for both kinds of in-flight work.
    internal bool BeginRead()
    {
        lock (_gate)
        {
            if (_closed || _finished != null) return false;
            _readers++;
            return true;
        }
    }

    internal void EndRead()
    {
        lock (_gate)
        {
            _readers--;
            CompleteIdleLocked();
        }
    }

    internal bool ReportFailure()
    {
        lock (_gate)
        {
            if (_failureReported) return false;
            _failureReported = _closed = true;
            return true;
        }
    }

    // Managed authority is published on the reader to wake a synchronous load. If
    // gameplay is queued, retain its exact wire position without applying it twice.
    internal Result PublishFence(string line, out int count, out int bytes, bool retiresOldWorld = false)
    {
        int cost = Encoding.UTF8.GetByteCount(line) + 1;
        lock (_gate)
        {
            count = KeepCount;
            bytes = _keepBytes;
            if (_closed || _finished != null) return Result.Closed;
            _barrier++;
            if (!HasDataLocked && !_applying && (!retiresOldWorld || _handshakes.Count == 0)) return Result.Accepted;
            return KeepLocked(line, cost, true, retiresOldWorld);
        }
    }

    internal sealed class Control(string line, long barrier, int bytes, object payload)
        : Item(line, 0, null, barrier, bytes)
    {
        internal readonly object Payload = payload;
    }

    internal Result AdmitControl(string line, object payload, out int count, out int bytes)
    {
        int cost = Encoding.UTF8.GetByteCount(line) + 1;
        lock (_gate)
        {
            count = KeepCount;
            bytes = _keepBytes;
            if (_closed || _finished != null) return Result.Closed;
            _barrier++;
            return KeepLocked(line, cost, false, payload: payload);
        }
    }

    private Result KeepLocked(string line, int cost, bool published, bool retiresOldWorld = false, PoseStamp stamp = default, int lootTagLength = 0, object? payload = null)
    {
        if (KeepCount >= maxItems || cost > maxBytes - _keepBytes)
        {
            _closed = true;
            return Result.Exhausted;
        }
        Item item;
        if (payload != null) item = new Control(line, _barrier, cost, payload);
        else if (lootTagLength != 0 && _lootSlots != null && _lootSlots.TryPop(out var reused))
        {
            item = reused;
            item.Line = line;
            item.Barrier = _barrier;
            item.Bytes = cost;
        }
        else item = new Item(line, 0, null, _barrier, cost);
        item.Arrival = ReceiveLog.Arrival;
        item.PublishedAuthority = published;
        item.RetiresOldWorld = retiresOldWorld;
        item.Stamp = stamp;
        item.LootTagLength = lootTagLength;
        // The reader has already taken every raw or epoch-wrapped MOBMOVE.
        // Keep the entire remaining MOB family, including opaque MOBEPOCH rows.
        item.OrderedMob = line.StartsWith("MOB", StringComparison.OrdinalIgnoreCase);
        _mustKeep.Enqueue(item);
        if (item.OrderedMob) _orderedMobs++;
        SampleDepth();
        _keepBytes += cost;
        return retiresOldWorld ? Result.QueuedRestart : Result.Accepted;
    }

    internal Result AdmitLoot(string line, int cost, int tagLength, long generation, out int count, out int bytes)
    {
        lock (_gate)
        {
            count = KeepCount;
            bytes = _keepBytes;
            if (_closed || _finished != null) return Result.Closed;
            _barrier++;
            return KeepLocked(line, cost, false, stamp: new(0, generation, 0, 0, 0, 0, 0), lootTagLength: tagLength);
        }
    }

    internal Result Admit(string line, int actor, string? world, long sequence, bool handshake, bool terminal,
        out int count, out int bytes, PoseStamp stamp = default, long pairedGeneration = 0)
    {
        int cost = Encoding.UTF8.GetByteCount(line) + 1;
        lock (_gate)
        {
            count = KeepCount;
            bytes = _keepBytes;
            if (_closed || _finished != null) return Result.Closed;
            if (terminal)
            {
                _terminal = new(line, 0, null, _barrier, cost) { Arrival = ReceiveLog.Arrival };
                SampleDepth();
                _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return Result.Accepted;
            }
            if (actor != 0)
            {
                ref var accepted = ref _acceptedPose[actor];
                if (stamp.Epoch < accepted.Epoch || (pairedGeneration == accepted.Generation &&
                    (stamp.SlotBase < accepted.SlotBase || (stamp.SlotBase == accepted.SlotBase &&
                     (sequence <= accepted.Sequence || stamp.Segment < accepted.Segment)))))
                    return Result.Superseded;
                accepted = (sequence, stamp.Epoch, pairedGeneration, stamp.SlotBase, stamp.Segment);
            }
            if (actor != 0 && world != null)
            {
                var previous = _latest[actor];
                if (previous != null && previous.Barrier == _barrier && previous.World == world &&
                    previous.Stamp.Epoch == stamp.Epoch && previous.Stamp.SlotBase == stamp.SlotBase &&
                    previous.Stamp.Segment == stamp.Segment)
                {
                    previous.ReplacePose(line, sequence, stamp);
                    return Result.Superseded;
                }
                // A -> B -> A is two cuts even when the name or seed repeats.
                _latest[actor] = null;
                var pose = new Item(line, actor, world, _barrier, cost) { Arrival = ReceiveLog.Arrival, Stamp = stamp, Sequence = sequence };
                bool evicted = _poseCount == _poses.Length;
                if (evicted)
                {
                    // Keep the current slot for every active actor. At most four slots
                    // precede the oldest sealed pose, regardless of the FIFO depth.
                    int offset = 0;
                    var oldest = PoseAt(offset);
                    while (ReferenceEquals(_latest[oldest.Actor], oldest))
                        oldest = PoseAt(++offset);
                    RemovePoseAt(offset);
                }
                _poses[(_poseHead + _poseCount) % _poses.Length] = pose;
                _poseCount++;
                SampleDepth();
                _latest[actor] = pose;
                return evicted ? Result.PoseEvicted : Result.Accepted;
            }
            _barrier++; // seal every actor's current slot, but keep its newest pose protected
            if (handshake)
            {
                count = _handshakes.Count;
                bytes = _handshakeBytes;
                if (count < 8 && cost <= 8192 - bytes)
                {
                    _handshakes.Enqueue(new(line, 0, null, _barrier, cost) { Arrival = ReceiveLog.Arrival });
                    SampleDepth();
                    _handshakeBytes += cost;
                    return Result.Accepted;
                }
            }
            else return KeepLocked(line, cost, false, stamp: stamp);
            _closed = true;
            return Result.Exhausted;
        }
    }

    private Item PoseAt(int offset) => _poses[(_poseHead + offset) % _poses.Length]!;

    private void RemovePoseAt(int offset)
    {
        // Shift only the protected prefix. Ordinary dequeue removes the head directly.
        for (int i = offset; i > 0; i--)
            _poses[(_poseHead + i) % _poses.Length] = PoseAt(i - 1);
        _poses[_poseHead] = null;
        _poseHead = (_poseHead + 1) % _poses.Length;
        _poseCount--;
    }

    internal Task FinishAtEof()
    {
        lock (_gate)
        {
            if (_finished != null) return _finished.Task;
            _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_closed || (!_applying && !HasDataLocked && _handshakes.Count == 0))
                _finished.TrySetResult();
            return _finished.Task;
        }
    }

    internal bool TryTake(bool controlOnly, out Item? item) => TakeBeforeFence(controlOnly, false, out item);

    private Item TakeKeepLocked(Queue<Item> queue)
    {
        var item = queue.Dequeue();
        _keepBytes -= item.Bytes;
        if (item.OrderedMob) _orderedMobs--;
        return item;
    }

    // Keep intervening gameplay in wire order and charged to this inbox. A boss
    // registry or the reply to an earlier cell contact still undergoes normal
    // link and world validation when dispatched. Stop at authority fences.
    internal bool TryTakeBossRegistry(out Item? item) => TryTakePrerequisite(null,out item);

    internal bool TryTakeDuringExit(Predicate<string>? earnedReply,out Item? item)
    {
        lock (_gate)
        {
            item=null;
            if (_closed || _applying) return false;
            for(int i=0;i<32 && _mustKeep.TryPeek(out var head);i++)
            {
                if(head.PublishedAuthority) break;
                var line=head.Line;
                if(line.StartsWith("LOOT_",StringComparison.Ordinal) || line.StartsWith("EXITCOMMIT|",StringComparison.OrdinalIgnoreCase))
                {
                    if (earnedReply?.Invoke(line)!=true) { (_heldForBoss??=new()).Enqueue(_mustKeep.Dequeue()); continue; }
                }
                else if (head is Control || head.RetiresOldWorld) break;
                item = TakeKeepLocked(_mustKeep);
                if (item.LootTagLength != 0) _applyingLoot = item;
                _applying=true; return true;
            }
            if (_poseCount==0 || _mustKeep.TryPeek(out var next) && PoseAt(0).Barrier>=next.Barrier) return false;
            item=PoseAt(0); RemovePoseAt(0);
            if(ReferenceEquals(_latest[item.Actor],item)) _latest[item.Actor]=null;
            _applying=true; return true;
        }
    }

    internal bool TryTakePrerequisite(Predicate<string>? earnedReply,out Item? item)
    {
        lock (_gate)
        {
            item = null;
            if (_closed || _applying) return false;
            if (earnedReply != null && _heldForBoss != null && _heldForBoss.TryPeek(out var held) && earnedReply(held.Line))
            {
                item = TakeKeepLocked(_heldForBoss);
                if (item.LootTagLength != 0) _applyingLoot = item;
                _applying = true;
                return true;
            }
            for (int i = 0; i < 8 && _mustKeep.TryPeek(out var head); i++)
            {
                if (head.PublishedAuthority) break;
                var line = head.Line.AsSpan();
                bool needed = earnedReply?.Invoke(head.Line) == true;
                if (line.StartsWith("MOBEPOCH|", StringComparison.Ordinal))
                {
                    int inner = line[9..].IndexOf('|');
                    if (inner < 0) break;
                    line = line[(10 + inner)..];
                    needed = earnedReply == null && line.StartsWith("MOBREG|", StringComparison.Ordinal);
                    if (!line.StartsWith("MOB", StringComparison.Ordinal)) break;
                }
                // ANIM is ordinary ordered player state. Park it with the loot;
                // replay the held prefix in FIFO order after the boss retry and exit.
                else if (!line.StartsWith("ANIM|", StringComparison.Ordinal) &&
                         !line.StartsWith("INTER", StringComparison.Ordinal) &&
                         !line.StartsWith("LOOT_", StringComparison.Ordinal)) break;
                if (needed)
                {
                    item = TakeKeepLocked(_mustKeep);
                    if (item.LootTagLength != 0) _applyingLoot = item;
                    _applying = true;
                    return true;
                }
                (_heldForBoss ??= new()).Enqueue(_mustKeep.Dequeue());
            }
            return false;
        }
    }

    internal bool TakeBeforeFence(bool controlOnly, bool checkEffects, out Item? item)
    {
        lock (_gate)
        {
            item = null;
            if (_closed || _applying) return false;
            if (_handshakes.TryDequeue(out item))
                _handshakeBytes -= item.Bytes;
            else if (!controlOnly && HasDataLocked)
            {
                var pose = _poseCount == 0 ? null : PoseAt(0);
                var fifo = NextKeep;
                if (pose != null && (!fifo.TryPeek(out var keep) || pose.Barrier < keep.Barrier))
                {
                    item = pose;
                    RemovePoseAt(0);
                    if (ReferenceEquals(_latest[item.Actor], item)) _latest[item.Actor] = null;
                }
                else
                {
                    if (checkEffects)
                    {
                        var head = fifo.Peek();
                        if (head.Line.StartsWith("LOOT_", StringComparison.Ordinal) ||
                            head.Line.StartsWith("EXITCOMMIT|", StringComparison.OrdinalIgnoreCase))
                        {
                            item = head; // Still charged and still first. Check gameplay outside the inbox lock.
                            return false;
                        }
                    }
                    item = TakeKeepLocked(fifo);
                }
            }
            else if (_terminal != null && !HasDataLocked)
            {
                item = _terminal;
                _terminal = null;
            }
            if (item == null) return false;
            if (item.LootTagLength != 0) _applyingLoot = item;
            _applying = true;
            return true;
        }
    }

    internal void Applied()
    {
        lock (_gate)
        {
            if (_applyingLoot is { } loot)
            {
                _applyingLoot = null;
                loot.Line = string.Empty;
                if (!_closed && (_lootSlots ??= new(8)).Count < 8) _lootSlots.Push(loot);
            }
            _applying = false;
            SampleDepth();
            CompleteIdleLocked();
        }
    }

    private void CompleteIdleLocked()
    {
        if (_readers != 0 || _applying) return;
        _idle?.TrySetResult();
        if (_terminal == null && !HasDataLocked && _handshakes.Count == 0)
            _finished?.TrySetResult();
    }

    internal Task Retire()
    {
        lock (_gate)
        {
            _closed = true;
            _mustKeep.Clear();
            _heldForBoss = null;
            _orderedMobs = 0;
            Array.Clear(_poses);
            _poseHead = _poseCount = 0;
            _handshakes.Clear();
            Array.Clear(_latest);
            _terminal = null;
            _keepBytes = _handshakeBytes = 0;
            if (!_applying && _readers == 0) { _finished?.TrySetResult(); return Task.CompletedTask; }
            return (_idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }
}

internal sealed class ReceiveDrain(Func<long> clock, long frequency)
{
    internal bool HitCap { get; private set; }
    internal long Now => clock();
    internal bool CanEnterFrame => !_running && _frameDepth == 0;
    internal bool CanRun => !_running && _frameDepth <= 1;
    private bool _running;
    private int _frameDepth;
    private int _nextTurn;
    internal readonly struct Frame(ReceiveDrain drain) : IDisposable
    {
        public void Dispose() => drain._frameDepth--;
    }
    internal Frame EnterFrame()
    {
        _frameDepth++;
        return new(this);
    }

    internal int Run(Func<bool, string?> runOne, Action<string, double> overrun)
    {
        if (!CanRun) return 0;
        _running = true;
        try
        {
            int count = 0;
            long start = clock(), before = start;
            while (count < 64 && (count == 0 || (before - start) * 1000 < frequency))
            {
                string? kind = runOne(_nextTurn == 0);
                if (kind == null) break;
                _nextTurn = (_nextTurn + 1) % 8;
                count++;
                long after = clock();
                if ((after - before) * 1000 > frequency)
                {
                    overrun(kind, (after - before) * 1000.0 / frequency);
                    after = clock();
                }
                before = after;
            }
            HitCap = count == 64 || (before - start) * 1000 >= frequency;
            return count;
        }
        finally { _running = false; }
    }
}
