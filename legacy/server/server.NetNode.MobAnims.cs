// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using Stopwatch = System.Diagnostics.Stopwatch;

// The MOBANIM2 dictionary behind MOBMOVE2 (docs/protocol-113.md, B55).
public sealed partial class NetNode
{
    // Part 19 installs it with the epoch gate: the id floor of the host's published world, or zero when that world is
    // of another level generation. MOBMOVE2 says neither of them, so a batch of the wrong world must not get a ticket.
    internal static Func<NetNode, int, int>? WireMobFloor;
    internal int MobFloor(int generation) => WireMobFloor?.Invoke(this, generation) ?? 0;

    // Host. The names of one level generation, never recycled inside it. The game thread adds them. A peer that joins
    // reads the whole list on its own writer.
    private sealed class MobAnimNames
    {
        private readonly Dictionary<string, byte> _slots = new(StringComparer.Ordinal);
        private readonly List<string> _lines = new();
        private readonly bool[] _sent = new bool[byte.MaxValue + 1];
        private readonly WeakReference<TrackedMobAliasCache.World> _world = new(null!); // a retired world must stay collectable
        private int _generation;

        // Zero for an animation the wire cannot name and for every new one once the table is full.
        internal byte Name(string payload, int generation, out string? definition)
        {
            definition = null;
            lock (_slots)
            {
                if (generation != _generation)
                {
                    _slots.Clear();
                    _lines.Clear();
                    Array.Clear(_sent);
                    _generation = generation;
                }
                // Mob queues were cleared, possibly inside a ticket. Naming everything again is cheap and a repeat is a no-op.
                var world = TrackedMobAliasCache.CurrentWorld;
                if (!_world.TryGetTarget(out var seen) || !ReferenceEquals(seen, world))
                {
                    _world.SetTarget(world);
                    Array.Clear(_sent);
                }
                if (!_slots.TryGetValue(payload, out byte slot))
                {
                    if (_lines.Count == byte.MaxValue) return 0;
                    slot = (byte)(_lines.Count + 1);
                    if (!MobMoveBinary.TryBuildAnimLine(payload, slot, out var line)) return 0;
                    _slots.Add(payload, slot);
                    _lines.Add(line!);
                }
                if (!_sent[slot]) definition = _lines[slot - 1];
                _sent[slot] = true;
                return slot;
            }
        }

        // Send every name again with its next use. The guest takes a repeat as such.
        internal void Repeat()
        {
            lock (_slots) Array.Clear(_sent);
        }

        internal string[] Lines(int generation)
        {
            lock (_slots) return generation == _generation ? _lines.ToArray() : [];
        }
    }

    private MobAnimNames? _mobAnimNames;

    /// <summary>
    /// Host game thread, before the row joins a batch. Names its animation and sends the name reliably ahead of the first
    /// use, and again after a loss that the ticket survives. False when the row does not fit into MOBMOVE2: the caller
    /// sends the mob as a full reliable state.
    /// </summary>
    internal bool TryPrepareMobMove(ref MobMoveSnapshot move, int floor)
    {
        if (!MobMoveBinary.Fits(move, Math.Max(1, floor))) return false;
        if (string.IsNullOrEmpty(move.AnimPayload)) return true;
        var names = _mobAnimNames;
        if (names == null) Volatile.Write(ref _mobAnimNames, names = new());
        byte slot = names.Name(move.AnimPayload, move.Generation, out var definition);
        // Before the world is published there is no ticket to send it on. Every new ticket starts with the whole list.
        if (definition != null && floor > 0)
        {
            MobCounters.RecordAnim(definition);
            _ = SendMobWireLine(definition);
        }
        move = move with { AnimSlot = slot };
        return slot != 0;
    }

    /// <summary>Every name of this generation so far, for a ticket that has just opened.</summary>
    internal string[] MobAnimDefinitions(int generation) => Volatile.Read(ref _mobAnimNames)?.Lines(generation) ?? [];

    // Guest, under _sync. The names belong to one ticket index and an index never comes back, so another index retires
    // the whole table. ClearMobSyncQueues must not: it also runs in the middle of a ticket.
    private MobMoveBinary.Anim?[]? _mobAnims;
    private ulong _mobAnimWire;

    private MobMoveBinary.Anim?[] MobAnimsLocked(ulong wire)
    {
        var slots = _mobAnims ??= new MobMoveBinary.Anim?[byte.MaxValue + 1];
        if (wire != _mobAnimWire)
        {
            Array.Clear(slots);
            _pendingMobMoves.LateAnims.Clear();
            _mobAnimWire = wire;
        }
        return slots;
    }

    // The first definition of a slot stays. A repeat changes nothing, a different one is refused.
    private void InstallMobAnimLocked(MobMoveBinary.Anim anim, ulong wire) => MobAnimsLocked(wire)[anim.Slot] ??= anim;

    private const int LateMobAnimMs = 250;

    // Game thread, under _sync. An unreliable row can overtake its definition. The pose goes on without the animation,
    // and the latest one per mob waits here for its name.
    private void NameMobMovesLocked(List<MobMoveSnapshot> moves)
    {
        for (int i = 0; i < moves.Count; i++)
        {
            var move = moves[i];
            if (move.AnimSlot == 0) continue;
            var late = _pendingMobMoves.LateAnims;
            var key = (move.Generation, move.Index);
            if (_mobAnims?[move.AnimSlot] is { } anim)
            {
                moves[i] = move.WithAnim(move, anim.Payload);
                if (late.Count != 0 && late.TryGetValue(key, out var older) && older.AnimTime <= move.AnimTime) late.Remove(key);
                continue;
            }
            moves[i] = move.WithAnim(default);
            if (!late.TryGetValue(key, out var held) || held.AnimTime <= move.AnimTime)
                late[key] = move with { ArrivalTicks = MotionNow() };
        }
    }

    /// <summary>
    /// Guest game thread, after the ordered lines of the frame. Animations whose definition has arrived meanwhile. The
    /// caller still checks world, actor and freshness. Their poses have already been applied.
    /// </summary>
    internal bool TryConsumeLateMobAnims(List<MobMoveSnapshot> destination)
    {
        if (_pendingMobMoves.LateAnims.Count == 0) return false; // Only this thread adds. A racing cut is checked again below.
        lock (_sync)
        {
            if (_restartBarrierPending) return false;
            long oldest = MotionNow() - Stopwatch.Frequency * LateMobAnimMs / 1000;
            foreach (var (key, move) in _pendingMobMoves.LateAnims)
            {
                var anim = _mobAnims?[move.AnimSlot];
                bool expired = move.ArrivalTicks < oldest;
                if (anim == null && !expired) continue;
                _pendingMobMoves.LateAnims.Remove(key); // allowed while enumerating, unlike an insert
                if (anim != null && !expired) destination.Add(move.WithAnim(move, anim.Payload));
            }
        }
        return destination.Count != 0;
    }
}
