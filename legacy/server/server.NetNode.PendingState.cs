using System;
using System.Collections.Generic;
using DeadCellsMultiplayerMod.AdvancedCoop;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public sealed partial class NetNode
{
    internal sealed class PendingQueue<T>
    {
        private readonly int _maxCount;
        private List<T> _items = new();
        internal long DroppedCount { get; private set; }
        internal int Count => _items.Count;

        internal PendingQueue(int maxCount)
        {
            _maxCount = Math.Max(1, maxCount);
        }

        internal void Clear() => _items.Clear();

        internal int RemoveAll(Predicate<T> match) => _items.RemoveAll(match);

        internal void AddBounded(T item, int maxCount)
        {
            if (_items.Count >= _maxCount)
            {
                DroppedCount++;
                throw new PendingReceiveFull(_items.Count);
            }
            _items.Add(item);
        }

        internal void UpsertLatest(T item, Func<T, T, bool> sameSource)
        {
            // Refresh the sender's position in arrival order so the oldest snapshot expires first.
            for (var i = _items.Count - 1; i >= 0; i--)
            {
                if (!sameSource(_items[i], item))
                    continue;

                _items.RemoveAt(i);
                break;
            }

            if (_items.Count >= _maxCount)
            {
                DroppedCount++;
                _items.RemoveAt(0);
            }
            _items.Add(item);
        }

        // Periodic state (PDOWN): its consumer may be parked for a whole cinematic while the sender
        // keeps resending. Replace the source's newest pending entry while its state is unchanged, so
        // the consumer still sees every transition in order and then the newest value. At the bound,
        // fold the source's older history into the entry this transition leaves; never fail the link.
        internal void CoalesceLatest(T item, Func<T, T, bool> sameSource, Func<T, T, bool> sameState)
        {
            var last = _items.Count - 1;
            while (last >= 0 && !sameSource(_items[last], item))
                last--;
            if (last >= 0 && sameState(_items[last], item))
            {
                _items[last] = item;
                return;
            }

            if (_items.Count >= _maxCount)
            {
                var kept = 0;
                for (var i = 0; i < _items.Count; i++)
                {
                    if (i == last || !sameSource(_items[i], item))
                        _items[kept++] = _items[i];
                }
                DroppedCount += _items.Count - kept;
                _items.RemoveRange(kept, _items.Count - kept);
                if (_items.Count >= _maxCount)
                {
                    // More distinct sources than the bound: only the oldest entry can go.
                    DroppedCount++;
                    _items.RemoveAt(0);
                }
            }
            _items.Add(item);
        }

        // Realtime presentation (ATK): keep the newest window when the consumer is parked instead of
        // failing the link. The append itself still goes through AddBounded and its patch.
        internal void EvictOldestAtBound()
        {
            if (_items.Count < _maxCount)
                return;
            DroppedCount++;
            _items.RemoveAt(0);
        }

        internal void AppendBounded(IReadOnlyList<T> items, int maxCount)
        {
            if (items == null || items.Count == 0)
                return;

            if (items.Count > _maxCount - _items.Count)
            {
                DroppedCount += items.Count;
                throw new PendingReceiveFull(_items.Count);
            }
            for (int i = 0; i < items.Count; i++)
                _items.Add(items[i]);
        }

        internal bool TryConsume(out List<T> snapshot)
        {
            if (_items.Count == 0)
            {
                snapshot = EmptyListCache<T>.Instance;
                return false;
            }

            snapshot = _items;
            _items = RentConsumedList<T>(snapshot.Count);
            return true;
        }
    }

    internal sealed class LatestValueQueue<TKey, TValue> where TKey : notnull
    {
        private readonly int _maxCount;
        private List<TValue> _items = new();
        private readonly Dictionary<TKey, int> _slots = new();
        internal long DroppedCount { get; private set; }

        internal LatestValueQueue(int maxCount)
        {
            _maxCount = Math.Max(1, maxCount);
        }

        internal void Clear()
        {
            _items.Clear();
            _slots.Clear();
        }

        internal void Upsert(TKey key, TValue value)
        {
            if (_slots.TryGetValue(key, out var slot))
            {
                _items[slot] = value;
                return;
            }

            if (_items.Count >= _maxCount)
            {
                DroppedCount += _items.Count;
                _items.Clear();
                _slots.Clear();
            }

            _slots[key] = _items.Count;
            _items.Add(value);
        }

        internal bool TryConsume(out List<TValue> snapshot)
        {
            if (_items.Count == 0)
            {
                snapshot = EmptyListCache<TValue>.Instance;
                return false;
            }

            snapshot = _items;
            _items = RentConsumedList<TValue>(snapshot.Count);
            _slots.Clear();
            return true;
        }
    }

    private readonly PendingQueue<RemoteAttack> _pendingAttacks = new(PendingAttackLimit);
    private readonly PendingQueue<MobStateSnapshot> _pendingMobStates = new(PendingMobStateLimit);
    private readonly LatestValueQueue<(int Generation, int SyncId), MobMoveSnapshot> _pendingMobMoves = new(PendingMobMoveLimit);
    private readonly PendingQueue<MobHit> _pendingMobHits = new(PendingMobHitLimit);
    private readonly PendingQueue<MobDie> _pendingMobDies = new(PendingMobDieLimit);
    private readonly PendingQueue<MobAttack> _pendingMobAttacks = new(PendingMobAttackLimit);
    private readonly PendingQueue<MobDraw> _pendingMobDraws = new(PendingMobDrawLimit);
    private readonly PendingQueue<MobRegistryEntry> _pendingMobRegistry = new(PendingMobStateLimit);
    private readonly PendingQueue<ExitReadyState> _pendingExitReadyStates = new(PendingControlStateLimit);
    private readonly PendingQueue<ExitTransitionCommit> _pendingExitTransitionCommits = new(PendingControlStateLimit);
    private HostSpawnAnchor? _latestHostSpawnAnchor;
    private readonly PendingQueue<PlayerDownState> _pendingPlayerDownStates = new(PendingControlStateLimit);
    private readonly PendingQueue<PlayerReviveRequest> _pendingPlayerReviveRequests = new(PendingControlStateLimit);
    private readonly PendingQueue<string> _pendingBossCineLevelIds = new(PendingBossCineLimit);
    private readonly PendingQueue<BossHeroTeleportEvent> _pendingBossHeroTeleports = new(PendingInteractionLimit);
    private readonly PendingQueue<InterDoorEvent> _pendingInterDoorEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterElevatorEvent> _pendingInterElevatorEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterElevatorStateEvent> _pendingInterElevatorStateEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterPressurePlateEvent> _pendingInterPressurePlateEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterTreasureChestEvent> _pendingInterTreasureChestEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterVineLadderEvent> _pendingInterVineLadderEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterTeleportEvent> _pendingInterTeleportEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterBreakableGroundEvent> _pendingInterBreakableGroundEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterBossRuneUpdateCellsEvent> _pendingBossRuneUpdateCells = new(PendingInteractionLimit);
    private readonly PendingQueue<InterPortalEvent> _pendingInterPortalEvents = new(PendingInteractionLimit);
    private int _primaryRemoteId;

    internal Func<bool>? LootEffectsPending;
    internal bool HasQueuedLootExit()
    {
        lock (_sync) return _pendingExitTransitionCommits.Count != 0;
    }
    internal bool WaitingForLootBossExit()
    {
        lock (_sync) if (_pendingExitTransitionCommits.Count == 0) return false;
        return MobsSynchronization.AwaitingLootBoss();
    }
    internal void DiscardDisabledLootMobs()
    {
        lock (_sync)
        {
            if (_pendingMobRegistry.Count != 0 || _pendingMobDies.Count != 0 || _pendingMobStates.Count != 0 ||
                _pendingMobHits.Count != 0 || _pendingMobAttacks.Count != 0 || _pendingMobDraws.Count != 0) ClearMobSyncQueues();
        }
    }
    internal bool HasEarlierLootEffects() => HasPendingLootEffects(false);

    private bool HasPendingLootEffects(bool pickup)
    {
        if (lootBatchesInUse?.Count > 0 || MobsSynchronization.HasUnappliedLootDeath) return true;
        lock (_sync)
            return _pendingMobDies.Count != 0 || _pendingExitTransitionCommits.Count != 0 ||
                _pendingAttacks.Count != 0 || _pendingMobStates.Count != 0 || _pendingMobHits.Count != 0 ||
                _pendingMobAttacks.Count != 0 || (!pickup && _pendingMobDraws.Count != 0) || _pendingMobRegistry.Count != 0 ||
                _pendingExitReadyStates.Count != 0 || _pendingPlayerDownStates.Count != 0 ||
                _pendingPlayerReviveRequests.Count != 0 || _pendingBossCineLevelIds.Count != 0 ||
                _pendingBossHeroTeleports.Count != 0 || _pendingInterDoorEvents.Count != 0 ||
                _pendingInterElevatorEvents.Count != 0 || _pendingInterElevatorStateEvents.Count != 0 ||
                _pendingInterPressurePlateEvents.Count != 0 || _pendingInterTreasureChestEvents.Count != 0 ||
                _pendingInterVineLadderEvents.Count != 0 || _pendingInterTeleportEvents.Count != 0 ||
                _pendingInterBreakableGroundEvents.Count != 0 || _pendingBossRuneUpdateCells.Count != 0 ||
                _pendingInterPortalEvents.Count != 0;
    }

    // Drop decoded ordered work at the FIFO marker. Moves start their new window
    // on the reader when it admits that marker. The caller holds _sync.
    private void ClearOrderedWorldReceiveLocked()
    {
        TrackedMobAliasCache.Reset(); // Retire any lookup warmed before this FIFO marker or disconnect.
        _pendingAttacks.Clear();
        _pendingMobStates.Clear();
        _pendingMobHits.Clear();
        _pendingMobDies.Clear();
        _pendingMobAttacks.Clear();
        _pendingMobDraws.Clear();
        _pendingMobRegistry.Clear();
        _pendingExitReadyStates.Clear();
        _pendingExitTransitionCommits.Clear();
        _latestHostSpawnAnchor = null;
        _pendingBossCineLevelIds.Clear();
        _pendingBossHeroTeleports.Clear();
        _pendingPlayerDownStates.Clear();
        _pendingPlayerReviveRequests.Clear();
        _pendingInterDoorEvents.Clear();
        _pendingInterElevatorEvents.Clear();
        _pendingInterElevatorStateEvents.Clear();
        _pendingInterPressurePlateEvents.Clear();
        _pendingInterTreasureChestEvents.Clear();
        _pendingInterVineLadderEvents.Clear();
        _pendingInterTeleportEvents.Clear();
        _pendingInterBreakableGroundEvents.Clear();
        _pendingBossRuneUpdateCells.Clear();
        _pendingInterPortalEvents.Clear();
    }
}
