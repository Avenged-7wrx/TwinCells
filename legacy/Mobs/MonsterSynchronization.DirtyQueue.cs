using System;
using System.Collections.Generic;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using dc;
using dc.en;
using dc.hl.types;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using Serilog;
using TwinCells.Diagnostics;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // Producer decisions before fan-out. B04 counts physical queue and SDK refusals in STEAM.
    internal static class MobBudgetCounters
    {
        internal static readonly PerfCounters.Counter MoveSplits = new("moveSplits"), DrawSplits = new("drawSplits"),
            Oversize = new("oversize"), Rejected = new("rejected");

        static MobBudgetCounters() => PerfCounters.Register("MOBBUDGET", MoveSplits, DrawSplits, Oversize, Rejected);
    }

    public partial class MobsSynchronization
    {
        [Flags]
        private enum HostMobDirtyFlags
        {
            None = 0,
            Move = 1 << 0,
            State = 1 << 1,
            ForceState = 1 << 2,
            // Attribution only. Travel with the existing coalesced entry and expire with it.
            Initial = 1 << 3,
            Reinterest = 1 << 4,
            Activation = 1 << 5
        }

        [Flags]
        private enum ClientMobDirtyFlags
        {
            None = 0,
            Draw = 1 << 0,
            Affect = 1 << 1,
            ForceDraw = 1 << 2,
            ForceAffect = 1 << 3
        }

        private readonly struct HostMobObservedState
        {
            public readonly double X;
            public readonly double Y;
            public readonly int Dir;
            public readonly int Life;
            public readonly int MaxLife;
            public readonly string AnimPayload;
            public readonly AnimPayloadKey AnimKey;
            public readonly string MobType;
            public readonly string StatePayload;
            public readonly bool VisibleForSync;
            public readonly bool CollectorSafe;
            public readonly double StatePayloadFrame;
            // Reuse MobType for this registration between authoritative repairs.
            public readonly Mob MobRef;

            public HostMobObservedState(
                double x,
                double y,
                int dir,
                int life,
                int maxLife,
                string animPayload,
                AnimPayloadKey animKey,
                string mobType,
                string statePayload,
                bool visibleForSync,
                double statePayloadFrame,
                Mob mobRef)
            {
                X = x;
                Y = y;
                Dir = dir;
                Life = life;
                MaxLife = maxLife;
                AnimPayload = animPayload ?? string.Empty;
                AnimKey = animKey;
                MobType = mobType ?? string.Empty;
                StatePayload = statePayload ?? string.Empty;
                VisibleForSync = visibleForSync;
                CollectorSafe = mobRef is dc.en.mob.boss.Collector collector && collector.isSafe;
                StatePayloadFrame = statePayloadFrame;
                MobRef = mobRef;
            }
        }

        private readonly struct ClientDrawObservedState
        {
            public readonly bool IsOutOfGame;
            public readonly bool IsOnScreen;

            public ClientDrawObservedState(bool isOutOfGame, bool isOnScreen)
            {
                IsOutOfGame = isOutOfGame;
                IsOnScreen = isOnScreen;
            }
        }

        private static readonly Dictionary<int, HostMobObservedState> hostObservedMobStatesBySyncId = new();
        private static readonly HashSet<int> hostStatePayloadDirtySyncIds = new();
        private static readonly Dictionary<int, HostMobDirtyFlags> hostDirtyFlagsBySyncId = new();
        private static readonly Queue<int> hostDirtyMobQueue = new();
        private static readonly HashSet<int> hostDirtyQueuedSyncIds = new();
        private static readonly Dictionary<int, double> hostLastSendFrameBySyncId = new();
        private static readonly Dictionary<int, ClientDrawObservedState> clientObservedDrawStateBySyncId = new();
        private static readonly Dictionary<int, ClientMobDirtyFlags> clientDirtyFlagsBySyncId = new();
        private static readonly Queue<int> clientDirtyMobQueue = new();
        private static readonly HashSet<int> clientDirtyQueuedSyncIds = new();

        private static void ObserveHostMobForDirtyQueue(Mob mob)
        {
            if (mob == null || !IsSyncMob(mob))
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                return;

            // Phase 16 relevance-before-observation gate. When no connected client has registered
            // interest in this mob (MOBDRAW IsOutOfGame=false), skip the snapshot build and dirty
            // detection entirely: O(1) lock + TryGetValue + Count, no allocations, no per-client
            // enumeration. Interest is re-established by TryApplyHostDrawRequestLocked, which
            // re-opens the set AND enqueues State|ForceState on the same frame, so the client still
            // receives a current authoritative state (the existing re-interest mechanism - no second
            // resync added). SetHostClientInterestLocked invalidates the observed/last-sent caches
            // when the last interested client leaves, so that ForceState rebuild is guaranteed fresh.
            //
            // Lifecycle and repair traffic deliberately bypasses this gate: MOBREG/MOBUNREG go
            // through the registry flush, MOBDIE goes through Hook_Mob_onDie/SendMobDie, and every
            // forced repair (boss phase, stall recovery, remote activation, rebind) enqueues dirty
            // directly via QueueHostMobDirty/EnqueueHostMobDirtyLocked. Bootstrap and rotating
            // catch-up cover the roster even before the first MOBDRAW.
            if (!IsMobClientVisibleForSync(syncId))
                return;

            double x;
            double y;
            int dir;
            int life;
            int maxLife;
            try
            {
                x = GetWorldX(mob);
                y = GetWorldY(mob);
                dir = NormalizeDir(mob.dir);
                life = mob.life;
                maxLife = mob.maxLife;
            }
            catch
            {
                return;
            }

            var visibleForSync = IsMobOnScreenForSync(mob);
            var observationFrame = GetCurrentFrame(mob);
            MobCounters.SampleHost(syncId, x, observationFrame, mob);

            // Sample the animation on every visible frame, including stationary attacks.
            // Only a changed animation needs conversion, escaping and formatting.
            HostMobObservedState previous;
            var hasPrevious = false;
            var payloadDirty = false;
            lock (Sync)
            {
                hasPrevious = hostObservedMobStatesBySyncId.TryGetValue(syncId, out previous);
                payloadDirty = hostStatePayloadDirtySyncIds.Contains(syncId);
            }

            if (hasPrevious && mob is dc.en.mob.boss.Collector collector && previous.CollectorSafe != collector.isSafe)
                payloadDirty = true;

            var needsAnim = visibleForSync;
            var needsStatePayload = true;
            var lifeChanged = false;
            var visibilityChanged = false;
            var moveChanged = false;
            if (hasPrevious)
            {
                lifeChanged = life != previous.Life || maxLife != previous.MaxLife;
                visibilityChanged = visibleForSync != previous.VisibleForSync;
                moveChanged = visibleForSync && (
                    !previous.VisibleForSync ||
                    !IsApproximatelyEqual(previous.X, x, MobStatePositionEpsilon) ||
                    !IsApproximatelyEqual(previous.Y, y, MobStatePositionEpsilon) ||
                    previous.Dir != dir);

                var refreshDue = observationFrame - previous.StatePayloadFrame >= HostStatePayloadRefreshIntervalFrames;
                // Affect hooks mark the payload immediately. Otherwise visible metadata is rebuilt
                // on a short cadence instead of once per mob per frame. Off-screen unchanged mobs
                // continue to reuse the cached payload until the reliable resync path covers them.
                needsStatePayload = payloadDirty || lifeChanged || visibilityChanged ||
                                    (visibleForSync && refreshDue);

                if (!visibleForSync && !lifeChanged && !visibilityChanged && !moveChanged && !payloadDirty)
                    needsStatePayload = false;
            }

            AnimPayloadKey animKey = default;
            bool builtAnim = false;
            var animPayload = needsAnim
                ? AnimPayloadKey.Read(mob, in previous, out animKey, out builtAnim)
                : string.Empty;
            // Reuse the signature between repairs. Keyframes also check for in-place
            // transformations, without rebuilding a string on every observed frame.
            var mobType = hasPrevious &&
                          !string.IsNullOrEmpty(previous.MobType) &&
                          ReferenceEquals(previous.MobRef, mob)
                ? previous.MobType
                : BuildMobStateTypeSignature(mob);
            var statePayload = needsStatePayload
                ? BuildHostMobStatePayload(mob)
                : (hasPrevious ? previous.StatePayload : string.Empty);
            MobSyncTrace.RecordHostObservation(visibleForSync, builtAnim, needsStatePayload);

            lock (Sync)
            {
                var flags = HostMobDirtyFlags.None;
                if (!hostObservedMobStatesBySyncId.TryGetValue(syncId, out previous))
                {
                    // A disconnect can purge the slot while we sample outside Sync.
                    if (!IsMobClientVisibleForSync(syncId))
                        return;
                    if (!needsStatePayload)
                        statePayload = BuildHostMobStatePayload(mob);
                    flags = HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState;
                }
                else
                {
                    if (life != previous.Life || maxLife != previous.MaxLife)
                        flags |= HostMobDirtyFlags.State;

                    if (!string.Equals(previous.MobType, mobType, StringComparison.Ordinal) ||
                        (needsStatePayload &&
                         !string.Equals(previous.StatePayload, statePayload, StringComparison.Ordinal)))
                        flags |= HostMobDirtyFlags.State;

                    if (visibleForSync)
                    {
                        var snapshotMoveChanged =
                            !previous.VisibleForSync ||
                            !IsApproximatelyEqual(previous.X, x, MobStatePositionEpsilon) ||
                            !IsApproximatelyEqual(previous.Y, y, MobStatePositionEpsilon) ||
                            previous.Dir != dir ||
                            !string.Equals(previous.AnimPayload, animPayload, StringComparison.Ordinal);

                        if (snapshotMoveChanged)
                            flags |= previous.VisibleForSync ? HostMobDirtyFlags.Move : HostMobDirtyFlags.ForceState;
                    }
                    else if (previous.VisibleForSync)
                    {
                        flags |= HostMobDirtyFlags.State;
                    }
                }

                hostObservedMobStatesBySyncId[syncId] = new HostMobObservedState(
                    x,
                    y,
                    dir,
                    life,
                    maxLife,
                    animPayload,
                    animKey,
                    mobType,
                    statePayload,
                    visibleForSync,
                    needsStatePayload ? observationFrame : previous.StatePayloadFrame,
                    mob);

                if (needsStatePayload)
                    hostStatePayloadDirtySyncIds.Remove(syncId);

                if (flags != HostMobDirtyFlags.None)
                    EnqueueHostMobDirtyLocked(syncId, flags);
            }
        }

        private static void ObserveClientMobForDirtyQueue(Mob mob)
        {
            if (mob == null || !IsSyncMob(mob))
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                return;

            bool isOutOfGame;
            bool isOnScreen;
            try
            {
                isOutOfGame = mob.isOutOfGame;
                isOnScreen = mob.isOnScreen;
            }
            catch
            {
                return;
            }

            lock (Sync)
            {
                var current = new ClientDrawObservedState(isOutOfGame, isOnScreen);
                if (!clientObservedDrawStateBySyncId.TryGetValue(syncId, out var previous))
                {
                    clientObservedDrawStateBySyncId[syncId] = current;
                    EnqueueClientMobDirtyLocked(syncId, ClientMobDirtyFlags.Draw | ClientMobDirtyFlags.ForceDraw);
                    return;
                }

                clientObservedDrawStateBySyncId[syncId] = current;
                if (previous.IsOutOfGame != current.IsOutOfGame || previous.IsOnScreen != current.IsOnScreen)
                    EnqueueClientMobDirtyLocked(syncId, ClientMobDirtyFlags.Draw);
            }
        }

        private static void QueueInitialMobSync(Mob mob)
        {
            if (mob == null || !IsSyncMob(mob))
                return;

            var net = LobbySession.NetRef;
            if (IsHost(net))
            {
                QueueHostMobDirty(mob, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState | HostMobDirtyFlags.Initial);

                lock (Sync)
                {
                    // A newly minted ID already has a targeted publication in this frame.
                    if (MobToId.TryGetValue(mob, out int id) && s_hostBirths.Contains(id)) return;
                    MarkHostMobRegistryDirtyForRuntimeSpawn();
                    // The guest drops the first state and attack cue of an id it does not know yet.
                    // Use the short bootstrap interval. Only repeats of a known roster can wait 15F.
                    RegistryBatch.Rearmed = false;
                }
                return;
            }

            if (IsClient(net))
                QueueClientMobDirty(mob, ClientMobDirtyFlags.Draw | ClientMobDirtyFlags.ForceDraw);
        }

        private static void QueueHostMobDirty(Mob mob, HostMobDirtyFlags flags)
        {
            if (mob == null || flags == HostMobDirtyFlags.None)
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                return;

            lock (Sync)
            {
                EnqueueHostMobDirtyLocked(syncId, flags);
            }
        }

        private static void QueueClientMobDirty(Mob mob, ClientMobDirtyFlags flags)
        {
            if (mob == null || flags == ClientMobDirtyFlags.None)
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                return;

            lock (Sync)
            {
                EnqueueClientMobDirtyLocked(syncId, flags);
            }
        }

        private static void EnqueueHostMobDirtyLocked(int syncId, HostMobDirtyFlags flags)
        {
            if (syncId < 0 || flags == HostMobDirtyFlags.None)
                return;

            if (hostDirtyFlagsBySyncId.TryGetValue(syncId, out var existing))
                hostDirtyFlagsBySyncId[syncId] = existing | flags;
            else
                hostDirtyFlagsBySyncId[syncId] = flags;

            if (hostDirtyQueuedSyncIds.Add(syncId))
                hostDirtyMobQueue.Enqueue(syncId);
        }

        private static void EnqueueClientMobDirtyLocked(int syncId, ClientMobDirtyFlags flags)
        {
            if (syncId < 0 || flags == ClientMobDirtyFlags.None)
                return;

            if (clientDirtyFlagsBySyncId.TryGetValue(syncId, out var existing))
                clientDirtyFlagsBySyncId[syncId] = existing | flags;
            else
                clientDirtyFlagsBySyncId[syncId] = flags;

            if (clientDirtyQueuedSyncIds.Add(syncId))
                clientDirtyMobQueue.Enqueue(syncId);
        }

        private static bool TryDequeuePendingHostDirtyMob(out Mob? mob, out int syncId, out HostMobDirtyFlags flags)
        {
            while (true)
            {
                syncId = -1;
                flags = HostMobDirtyFlags.None;
                mob = null;

                lock (Sync)
                {
                    if (hostDirtyMobQueue.Count <= 0)
                        return false;

                    syncId = hostDirtyMobQueue.Dequeue();
                    hostDirtyQueuedSyncIds.Remove(syncId);
                    if (!hostDirtyFlagsBySyncId.TryGetValue(syncId, out flags))
                        continue;

                    hostDirtyFlagsBySyncId.Remove(syncId);
                }

                lock (Sync)
                {
                    mob = ResolveMobBySyncIdLocked(syncId);
                }

                if (mob != null)
                    return true;
            }
        }

        private static bool TryDequeuePendingClientDirtyMob(bool drawDue, ref int remaining,
            out Mob? mob, out int syncId, out ClientMobDirtyFlags flags)
        {
            while (true)
            {
                syncId = -1;
                flags = ClientMobDirtyFlags.None;
                mob = null;

                lock (Sync)
                {
                    if (remaining-- <= 0 || clientDirtyMobQueue.Count <= 0)
                        return false;

                    syncId = clientDirtyMobQueue.Dequeue();
                    if (!clientDirtyFlagsBySyncId.TryGetValue(syncId, out flags))
                    {
                        clientDirtyQueuedSyncIds.Remove(syncId);
                        continue;
                    }

                    var draw = flags & (ClientMobDirtyFlags.Draw | ClientMobDirtyFlags.ForceDraw);
                    if (!drawDue && draw != 0)
                    {
                        // Keep just Draw in the queue, even when Affect shares its ID.
                        clientDirtyMobQueue.Enqueue(syncId);
                        clientDirtyFlagsBySyncId[syncId] = draw;
                        flags &= ~draw;
                        if (flags == ClientMobDirtyFlags.None)
                            continue;
                    }
                    else
                    {
                        clientDirtyQueuedSyncIds.Remove(syncId);
                        clientDirtyFlagsBySyncId.Remove(syncId);
                    }
                    mob = ResolveMobBySyncIdLocked(syncId);
                }

                if (mob != null)
                    return true;
            }
        }


        internal static void FlushHostDirtyMobQueue(NetNode net)
        {
            net.FlushMobHits();
            s_hostFullStateIds.Clear();
            if (IsSyncQuiescedForTransition())
                return;

            if (!IsHost(net))
                return;

            s_batchSnapshotsScratch.Clear();
            s_moveSnapshotsScratch.Clear();
            using var batch = new StateBatchBudget.HostScope(net, active: false);
            var budget = new StateBatchBudget();
            var sources = new MobCounters.DirtySources();
            var moves = new MobMoveBinary.Batch();
            int moveLimit = 0, moveFloor = 0;

            // Process only the entries that existed when this frame's flush began. A move that is
            // not due yet is intentionally re-queued for a later frame. The old unbounded while
            // loop immediately dequeued that same re-queued id again, which could spin on the game
            // thread for mid-range/dormant mobs and make vanilla AI look frozen under real play.
            int entriesToProcess;
            lock (Sync)
            {
                int waiting = 0;
                for (int i = 0; i < s_hostRegistrations.Count; i++)
                {
                    var actor = s_hostRegistrations[i];
                    if (MobToId.ContainsKey(actor) || NativeDeathCompleted(actor) ||
                        !IsLevelIdentityReadyLocked(actor._level)) continue;
                    if (!actor.initDone) s_hostRegistrations[waiting++] = actor;
                    else TryGetMobSyncId(actor, out _);
                }
                if (s_hostRegistrations.Count > waiting)
                    s_hostRegistrations.RemoveRange(waiting, s_hostRegistrations.Count - waiting);
                entriesToProcess = hostDirtyMobQueue.Count;
            }

            for (var processed = 0; processed < entriesToProcess; processed++)
            {
                if (!TryDequeuePendingHostDirtyMob(out var mob, out var syncId, out var flags))
                    break;
                if (mob == null)
                    continue;
                if ((flags & HostMobDirtyFlags.Initial) != 0)
                    lock (Sync)
                        if (s_hostBirths.Contains(syncId) && !mob.initDone)
                        {
                            EnqueueHostMobDirtyLocked(syncId, flags);
                            continue;
                        }
                if (!TryBuildHostDirtySnapshotForQueue(mob, syncId, flags, out var sendState, out var stateSnapshot, out var moveSnapshot))
                {
                    if (!sendState) // Rate-limited MOVE. A stationary mob may never be marked dirty again.
                    {
                        lock (Sync)
                            EnqueueHostMobDirtyLocked(syncId, flags);
                    }
                    continue;
                }

                if (sendState)
                {
                    if (budget.StartNextBatch(stateSnapshot))
                        FlushHostBatches(net, ref moves, ref sources);

                    sources.Add((flags & HostMobDirtyFlags.Initial) != 0, (flags & HostMobDirtyFlags.Reinterest) != 0,
                        (flags & HostMobDirtyFlags.Activation) != 0);
                    s_batchSnapshotsScratch.Add(stateSnapshot);
                    continue;
                }

                // Use only the transport kind on the first MOVE to choose the byte limit.
                if (moveLimit == 0)
                {
                    moveLimit = MobMoveBinary.Limit(net.ReadTransportSnapshot().Kind == Network.NetTransportKind.Steam);
                    moveFloor = net.MobFloor(moveSnapshot.Generation);
                }
                ReadHostMoveCue(mob, ref moveSnapshot);
                if (!net.TryPrepareMobMove(ref moveSnapshot, moveFloor))
                {
                    MobBudgetCounters.Oversize.Add();
                    // The row does not fit MOBMOVE2 or its animation has no name. HostSend already
                    // advanced its baseline. Promote in place to reliable full state.
                    MobBudgetCounters.Rejected.Add();
                    FlushHostBatches(net, ref moves, ref sources);
                    budget = default;
                    if (!TryBuildHostDirtySnapshotForQueue(mob, syncId, HostMobDirtyFlags.ForceState,
                        out sendState, out stateSnapshot, out _) || !sendState)
                        continue;
                    sources.Add(initial: false, draw: false);
                    s_batchSnapshotsScratch.Add(stateSnapshot);
                    FlushHostBatches(net, ref moves, ref sources);
                    continue;
                }

                if (!moves.TryAdd(moveSnapshot, moveLimit))
                {
                    FlushHostMoves(net, ref moves);
                    moves.TryAdd(moveSnapshot, moveLimit);
                    if (moveLimit == MobPacketLimits.SteamMoveDraw)
                        MobBudgetCounters.MoveSplits.Add();
                }

                RecordHostMobSendFrame(syncId);
                s_moveSnapshotsScratch.Add(moveSnapshot);
            }

            FlushHostBatches(net, ref moves, ref sources);

            static void FlushHostMoves(NetNode net, ref MobMoveBinary.Batch moves)
            {
                if (s_moveSnapshotsScratch.Count == 0) return;
                TrySendHostMovesBatchAsync(net, s_moveSnapshotsScratch);
                s_moveSnapshotsScratch.Clear();
                moves = default;
            }

            static void FlushHostBatches(NetNode net, ref MobMoveBinary.Batch moves, ref MobCounters.DirtySources sources)
            {
                FlushHostMoves(net, ref moves);
                if (s_batchSnapshotsScratch.Count == 0) return;
                using (sources.Take())
                    TrySendHostStatesBatchAsync(net, s_batchSnapshotsScratch);
                s_batchSnapshotsScratch.Clear();
            }
        }

        private static void TrySendHostStatesBatchAsync(NetNode net, List<NetNode.MobStateSnapshot> batch)
        {
            MobSyncTrace.LogSendStatesBatch("host", batch);
            // Tombstones use a separate buffer and have no live baseline.
            bool staged = ReferenceEquals(batch, s_batchSnapshotsScratch) && StateBatchBudget.HostScope.Pending.Count != 0;
            bool submitted = false;
            try
            {
                // SendMobStates returns void and silently skips a disconnected host.
                if (staged && net.ReadTransportSnapshot() is not { HasConnection: true, IsDisposed: false })
                    return;
                net.SendMobStates(batch);
                submitted = true;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobSync] host state batch send failed");
            }
            finally
            {
                if (staged) lock (Sync)
                {
                    foreach (var row in batch)
                    {
                        var baseline = StateBatchBudget.HostScope.Pending.Dequeue();
                        if (!submitted)
                        {
                            s_hostFullStateIds.Remove(row.Index);
                            StateBatchBudget.HostScope.LastFull = double.NegativeInfinity;
                            continue;
                        }
                        hostLastSentMobStatesBySyncId[row.Index] = baseline;
                        hostLastSendFrameBySyncId[row.Index] = row.Time;
                        hostAnimRepeatsBySyncId.Remove(row.Index);
                    }
                }
            }
        }

        private static void TrySendHostMovesBatchAsync(NetNode net, List<NetNode.MobMoveSnapshot> batch)
        {
            MobSyncTrace.LogSendMovesBatch("host", batch);
            try
            {
                net.SendMobMoves(batch);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobSync] host move batch send failed");
            }
        }

        private static bool IsHostMobMoveDue(Mob mob, int syncId)
        {
            var interval = GetHostMobMoveInterval(mob);
            if (interval <= 0)
                return true;

            lock (Sync)
            {
                if (hostLastSendFrameBySyncId.TryGetValue(syncId, out var lastFrame))
                {
                    var frame = GetCurrentFrame(mob);
                    return frame - lastFrame >= interval;
                }

                return true;
            }
        }

        private static void RecordHostMobSendFrame(int syncId)
        {
            lock (Sync)
            {
                hostLastSendFrameBySyncId[syncId] = GetCurrentFrame(null);
            }
        }

        private static double GetHostMobMoveInterval(Mob mob)
        {
            if (mob == null)
                return 1.0;

            var priority = GetHostMobSyncPriority(mob);
            return priority switch
            {
                HostMobSyncPriority.Active => 1.0,
                HostMobSyncPriority.MidRange => 3.0,
                HostMobSyncPriority.Dormant => 10.0,
                _ => 1.0
            };
        }

        private static bool TryBuildHostDirtySnapshotForQueue(
            Mob mob,
            int syncId,
            HostMobDirtyFlags flags,
            out bool sendStateSnapshot,
            out NetNode.MobStateSnapshot stateSnapshot,
            out NetNode.MobMoveSnapshot moveSnapshot)
        {
            sendStateSnapshot = true;
            stateSnapshot = default;
            moveSnapshot = default;
            if (mob == null || syncId < 0 || flags == HostMobDirtyFlags.None)
                return false;

            var forceState = (flags & HostMobDirtyFlags.ForceState) != 0;
            var wantsState = forceState || (flags & HostMobDirtyFlags.State) != 0;
            var wantsMove = (flags & HostMobDirtyFlags.Move) != 0;
            if (!wantsState && !wantsMove)
                return false;

            if (!wantsState && !IsMobOnScreenForSync(mob))
                return false;

            return TryBuildHostMobDeltaSnapshot(
                mob,
                syncId,
                forceFullState: forceState,
                out sendStateSnapshot,
                out stateSnapshot,
                out moveSnapshot);
        }


        /// <summary>
        /// Single priority resync scheduler: bosses first, then active/visible mobs, then budgeted
        /// catch-up for the rest. Replaces the old boss-2f / active-6f / full-30f triple flush.
        /// </summary>
        internal static void FlushHostPriorityResync(NetNode net)
        {
            if (!IsHost(net) || IsSyncQuiescedForTransition())
                return;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            var frame = GetCurrentFrame(null);
            var sendBoss = false;
            var sendActive = false;
            var sendCatchUp = false;
            bool bootstrap;
            lock (Sync)
            {
                if (s_lastHostBossReliableKeyframeToken != identityToken)
                {
                    s_lastHostBossReliableKeyframeToken = identityToken;
                    s_lastHostBossReliableKeyframeFrame = -99999.0;
                }

                if (s_lastHostActiveReliableKeyframeToken != identityToken)
                {
                    StateBatchBudget.HostScope.LastFull = double.NegativeInfinity;
                    s_lastHostActiveReliableKeyframeToken = identityToken;
                    s_lastHostActiveReliableKeyframeFrame = -99999.0;
                }

                if (s_lastHostAuthoritativeFullResyncToken != identityToken)
                {
                    s_lastHostAuthoritativeFullResyncToken = identityToken;
                    s_lastHostAuthoritativeFullResyncFrame = -99999.0;
                    s_hostAuthoritativeBootstrapResyncsRemaining = trackedMobs.Count > 0
                        ? HostAuthoritativeBootstrapResyncCount
                        : 0;
                }

                if (frame - s_lastHostBossReliableKeyframeFrame >= HostBossReliableKeyframeIntervalFrames)
                {
                    s_lastHostBossReliableKeyframeFrame = frame;
                    sendBoss = true;
                }

                if (frame - s_lastHostActiveReliableKeyframeFrame >= HostActiveReliableKeyframeIntervalFrames)
                {
                    s_lastHostActiveReliableKeyframeFrame = frame;
                    sendActive = true;
                }

                bootstrap = s_hostAuthoritativeBootstrapResyncsRemaining > 0;
                var catchUpInterval = bootstrap
                    ? HostAuthoritativeBootstrapResyncIntervalFrames
                    : HostAuthoritativeFullResyncIntervalFrames;
                if (frame - s_lastHostAuthoritativeFullResyncFrame >= catchUpInterval)
                {
                    s_lastHostAuthoritativeFullResyncFrame = frame;
                    if (s_hostAuthoritativeBootstrapResyncsRemaining > 0)
                        s_hostAuthoritativeBootstrapResyncsRemaining--;
                    sendCatchUp = true;
                }

                if (!sendBoss && !sendActive && !sendCatchUp)
                    return;

                s_batchMobsScratch.Clear();
                for (var i = 0; i < trackedMobs.Count; i++)
                {
                    var mob = trackedMobs[i];
                    if (mob != null)
                        s_batchMobsScratch.Add(mob);
                }
            }

            if (s_batchMobsScratch.Count == 0)
                return;

            try
            {
                if (sendBoss)
                    using (new MobCounters.Tag(MobCounters.Source.Boss))
                        FlushHostPriorityResyncPass(net, preferBoss: true, preferActive: false, includeAll: false);
                if (sendActive)
                    using (new MobCounters.Tag(MobCounters.Source.Active))
                        FlushHostPriorityResyncPass(net, preferBoss: false, preferActive: true, includeAll: false);
                if (sendCatchUp)
                    using (new MobCounters.Tag(bootstrap ? MobCounters.Source.Bootstrap : MobCounters.Source.CatchUp))
                        FlushHostPriorityResyncPass(net, preferBoss: false, preferActive: false, includeAll: true);
            }
            finally
            {
                s_hostFullStateIds.Clear();
                s_batchMobsScratch.Clear();
            }
        }

        internal static void FlushHostPriorityResyncPass(
            NetNode net,
            bool preferBoss,
            bool preferActive,
            bool includeAll)
        {
            s_batchSnapshotsScratch.Clear();
            using var batch = new StateBatchBudget.HostScope(net, preferActive);
            var budget = new StateBatchBudget();
            var sent = 0;

            for (var i = 0; i < s_batchMobsScratch.Count; i++)
            {
                var mob = s_batchMobsScratch[i];
                if (mob == null)
                    continue;

                var isBoss = BossSyncHelpers.IsBossMob(mob);
                if (preferBoss && !isBoss)
                    continue;
                if (preferActive)
                {
                    if (isBoss)
                        continue;
                    if (GetHostMobSyncPriority(mob) != HostMobSyncPriority.Active)
                        continue;
                }
                else if (!preferBoss && !includeAll)
                {
                    continue;
                }

                if (!TryGetMobSyncId(mob, out var syncId) || syncId < 0 || s_hostFullStateIds.Contains(syncId))
                    continue;
                if (includeAll && sent >= HostPriorityResyncCatchUpBudgetPerFlush)
                    break;
                // Host visibility or a local target alone needs only catch-up.
                // A remote nemesis can coexist with a local aTarget.
                if (preferActive && !IsMobClientVisibleForSync(syncId) &&
                    !(TryGetCurrentHostAttackTarget(mob, out var attack) && IsRemotePlayerCombatShell(attack)) &&
                    !(TryGetCurrentHostNemesisTarget(mob, out var nemesis) && IsRemotePlayerCombatShell(nemesis)))
                    continue;
                if (!TryBuildHostMobDeltaSnapshot(
                        mob,
                        syncId,
                        forceFullState: true,
                        out var sendState,
                        out var stateSnapshot,
                        out _,
                        priorityHint: preferActive ? HostMobSyncPriority.Active : GetHostMobSyncPriority(mob)) || !sendState)
                {
                    continue;
                }

                if (budget.StartNextBatch(stateSnapshot))
                {
                    TrySendHostStatesBatchAsync(net, s_batchSnapshotsScratch);
                    s_batchSnapshotsScratch.Clear();
                }

                if (!StateBatchBudget.HostScope.Compact || !string.IsNullOrEmpty(stateSnapshot.Type))
                    s_hostFullStateIds.Add(syncId);
                s_batchSnapshotsScratch.Add(stateSnapshot);
                sent++;
            }

            if (s_batchSnapshotsScratch.Count > 0)
            {
                TrySendHostStatesBatchAsync(net, s_batchSnapshotsScratch);
                s_batchSnapshotsScratch.Clear();
            }
        }

        private static void FlushClientDirtyMobQueue(NetNode net)
        {
            net.FlushMobHits();
            // Binding can precede FINISH. Building a draw already advances its sent cache,
            // so leave the coalesced flags queued until the wire can stamp the batch.
            var quiesced = IsSyncQuiescedForTransition();
            if (!IsClient(net)) return;
            if (!ClientHitWireReady(net))
            {
                net.LastDrawEpoch = default;
                return;
            }
            if (quiesced)
                return;

            // Steam recovery keeps the ticket but may have discarded queued packets.
            if (net.TakeDrawResync())
                net.LastDrawEpoch = default;

            // An epoch can change between frames without changing the level token.
            // Never poll visibility on a steady ticket. Every draw arms the loot fence.
            int drawFloor = 1;
            if (ClientHitWireAdmission != null)
            {
                if (!net.TryReadDrawEpoch(out var epoch)) return;
                if (epoch == default)
                {
                    // A standalone admission gate can operate without an epoch source.
                    // A real ticket may also have closed after the first admission check.
                    net.LastDrawEpoch = default;
                    if (!ClientHitWireReady(net)) return;
                }
                else if (epoch != net.LastDrawEpoch)
                {
                    if (net.id <= 0) return;
                    lock (Sync)
                    {
                        if (!TryGetCurrentLevelIdentityTokenLocked(out var generation) || generation != epoch.Generation)
                            return;

                        clientLastSentDrawStateBySyncId.Clear();
                        // Canonical bindings only. IdToMob may retain old forward aliases for hits.
                        foreach (var id in MobToId.Values)
                            if (id >= epoch.Floor)
                                EnqueueClientMobDirtyLocked(id, ClientMobDirtyFlags.Draw | ClientMobDirtyFlags.ForceDraw);
                        net.LastDrawEpoch = epoch;
                        net.NextDrawFlushTicks = 0;
                    }
                }
                // The host rejects a whole batch containing a single retired id.
                drawFloor = System.Math.Max(1, epoch.Floor);
            }

            // Keep the legacy encoder for explicit flags. No gameplay producer queues guest affects.
            using var source = new MobCounters.Tag(MobCounters.Source.Dirty);
            s_drawsScratch.Clear();
            s_batchSnapshotsScratch.Clear();
            var drawBytes = GetWireLineBaseBytes("MOBDRAW|");
            int drawLimit = 0;
            var budget = new StateBatchBudget();
            // Rate-limit reliable visibility batches to one flush per 50 ms. Bound
            // the pass to the initial queue so deferred IDs cannot spin this frame.
            long now = net.MotionNow();
            bool drawDue = now >= net.NextDrawFlushTicks;
            int remaining;
            lock (Sync)
                remaining = clientDirtyMobQueue.Count;
            while (TryDequeuePendingClientDirtyMob(drawDue, ref remaining, out var mob, out var syncId, out var flags))
            {
                if (mob == null)
                    continue;

                if (syncId >= drawFloor &&
                    (flags & (ClientMobDirtyFlags.Draw | ClientMobDirtyFlags.ForceDraw)) != 0 &&
                    TryBuildClientDrawUpdate(net, mob, syncId, flags, out var draw))
                {
                    // Use only the transport kind on the first DRAW to choose the byte limit.
                    if (drawLimit == 0)
                        drawLimit = net.ReadTransportSnapshot().Kind == Network.NetTransportKind.Steam
                            ? MobPacketLimits.SteamMoveDraw : MobWirePacketByteBudget;
                    var drawEntryBytes = EstimateMobDrawWireBytes(draw, s_drawsScratch.Count);
                    // A single DRAW has only three integers and two one-byte flags.
                    if (s_drawsScratch.Count > 0 && drawEntryBytes > drawLimit - drawBytes)
                    {
                        MobSyncTrace.LogSendDrawBatch("client", s_drawsScratch);
                        net.SendMobDrawBatch(s_drawsScratch);
                        s_drawsScratch.Clear();
                        drawBytes = GetWireLineBaseBytes("MOBDRAW|");
                        drawEntryBytes--; // first row has no separator
                        if (drawLimit == MobPacketLimits.SteamMoveDraw)
                            MobBudgetCounters.DrawSplits.Add();
                    }

                    s_drawsScratch.Add(draw);
                    drawBytes += drawEntryBytes;
                }

                if ((flags & (ClientMobDirtyFlags.Affect | ClientMobDirtyFlags.ForceAffect)) != 0 &&
                    TryBuildClientAffectStateUpdate(mob, syncId, flags, out var affectSnapshot))
                {
                    if (budget.StartNextBatch(affectSnapshot))
                    {
                        MobSyncTrace.LogSendStatesBatch("client", s_batchSnapshotsScratch);
                        net.SendMobStates(s_batchSnapshotsScratch);
                        s_batchSnapshotsScratch.Clear();
                    }

                    s_batchSnapshotsScratch.Add(affectSnapshot);
                }
            }

            if (s_drawsScratch.Count > 0)
            {
                MobSyncTrace.LogSendDrawBatch("client", s_drawsScratch);
                net.SendMobDrawBatch(s_drawsScratch);
                net.NextDrawFlushTicks = now + System.Diagnostics.Stopwatch.Frequency / 20;
                s_drawsScratch.Clear();
            }

            if (s_batchSnapshotsScratch.Count > 0)
            {
                MobSyncTrace.LogSendStatesBatch("client", s_batchSnapshotsScratch);
                net.SendMobStates(s_batchSnapshotsScratch);
                s_batchSnapshotsScratch.Clear();
            }
        }

        private static bool TryBuildClientDrawUpdate(
            NetNode net,
            Mob mob,
            int syncId,
            ClientMobDirtyFlags flags,
            out NetNode.MobDraw draw)
        {
            draw = default;
            if (mob == null || syncId < 0 || net == null || net.id <= 0)
                return false;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return false;

            bool isOutOfGame;
            bool isOnScreen;
            try
            {
                isOutOfGame = mob.isOutOfGame;
                isOnScreen = mob.isOnScreen;
            }
            catch
            {
                return false;
            }

            var forceDraw = (flags & ClientMobDirtyFlags.ForceDraw) != 0;
            lock (Sync)
            {
                // Deferred or forced draws can see a silent cull after postUpdate.
                // Refresh even on dedup so the next observed return is not lost.
                clientObservedDrawStateBySyncId[syncId] = new ClientDrawObservedState(isOutOfGame, isOnScreen);
                if (!forceDraw &&
                    clientLastSentDrawStateBySyncId.TryGetValue(syncId, out var lastDraw) &&
                    lastDraw.IsOutOfGame == isOutOfGame &&
                    lastDraw.IsOnScreen == isOnScreen)
                {
                    return false;
                }

                clientLastSentDrawStateBySyncId[syncId] = new ClientDrawSentState(isOutOfGame, isOnScreen);
            }

            draw = new NetNode.MobDraw(net.id, syncId, isOutOfGame, isOnScreen, identityToken);
            return true;
        }

        private static bool TryBuildClientAffectStateUpdate(
            Mob mob,
            int syncId,
            ClientMobDirtyFlags flags,
            out NetNode.MobStateSnapshot snapshot)
        {
            snapshot = default;
            if (mob == null || syncId < 0)
                return false;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return false;

            var payload = BuildMobAffectPresencePayload(mob);
            var forceAffect = (flags & ClientMobDirtyFlags.ForceAffect) != 0;
            lock (Sync)
            {
                if (!forceAffect &&
                    clientLastSentAffectPayloadBySyncId.TryGetValue(syncId, out var lastPayload) &&
                    string.Equals(lastPayload, payload, StringComparison.Ordinal))
                {
                    return false;
                }

                clientLastSentAffectPayloadBySyncId[syncId] = payload;
            }

            snapshot = new NetNode.MobStateSnapshot(
                syncId,
                0.0,
                0.0,
                0,
                0,
                0,
                string.Empty,
                string.Empty,
                EncodeStatePayloadForWire(payload),
                identityToken);
            return true;
        }

        private void Hook_Entity_setAffectS_MobSync(
            Hook_Entity.orig_setAffectS orig,
            Entity self,
            int id,
            double sec,
            Ref<double> ignoreResist,
            bool? allowResist)
        {
            orig(self, id, sec, ignoreResist, allowResist);
            TryMarkMobAffectDirty(self);
        }

        private void Hook_Entity_addTimeToAffect_MobSync(
            Hook_Entity.orig_addTimeToAffect orig,
            Entity self,
            virtual_a_t_uniqId_val_ affect,
            double frames)
        {
            orig(self, affect, frames);
            TryMarkMobAffectDirty(self);
        }

        private void Hook_Entity_removeAffects_MobSync(
            Hook_Entity.orig_removeAffects orig,
            Entity self,
            virtual_a_t_uniqId_val_ list)
        {
            orig(self, list);
            TryMarkMobAffectDirty(self);
        }

        private void Hook_Entity_removeAllAffects_MobSync(
            Hook_Entity.orig_removeAllAffects orig,
            Entity self,
            int list)
        {
            orig(self, list);
            TryMarkMobAffectDirty(self);
        }

        private static void TryMarkMobAffectDirty(Entity? entity)
        {
            if (entity is not Mob mob || !IsSyncMob(mob))
                return;

            var net = LobbySession.NetRef;
            if (IsHost(net))
            {
                if (TryGetMobSyncId(mob, out var syncId) && syncId > 0)
                {
                    lock (Sync)
                        hostStatePayloadDirtySyncIds.Add(syncId);
                }

                QueueHostMobDirty(mob, HostMobDirtyFlags.State);
            }
            // Protocol 112 hosts never acquire client-owned affects. Only host state changes are published.
        }

        private static void ClearQueuedDirtyStateLocked()
        {
            StateBatchBudget.HostScope.LastFull = double.NegativeInfinity;
            hostObservedMobStatesBySyncId.Clear();
            hostStatePayloadDirtySyncIds.Clear();
            s_hostBossPartWatch.Clear();
            hostDirtyFlagsBySyncId.Clear();
            hostDirtyQueuedSyncIds.Clear();
            hostLastSendFrameBySyncId.Clear();
            while (hostDirtyMobQueue.Count > 0)
                hostDirtyMobQueue.Dequeue();

            clientObservedDrawStateBySyncId.Clear();
            clientDirtyFlagsBySyncId.Clear();
            clientDirtyQueuedSyncIds.Clear();
            while (clientDirtyMobQueue.Count > 0)
                clientDirtyMobQueue.Dequeue();
        }

        private static int GetWireLineBaseBytes(string prefix, int envelopeBytes = MobWireBinary.EnvelopeBytes)
        {
            return envelopeBytes + prefix.Length + 1; // ASCII tag and one LF
        }

        private struct StateBatchBudget
        {
            // Keep the scope nested here. OptClient binds the IsSyncMobByType lambda by ordinal.
            // Same game-thread lifetime as s_batchSnapshotsScratch. The builder is a pinned
            // Harmony target. Stage the complete baseline independently of the fields omitted
            // on the wire. On a byte split the next row is already built, so drain by count.
            internal readonly ref struct HostScope
            {
                internal static readonly Queue<HostMobSentState> Pending = new(48);
                internal static bool Collecting, Compact;
                internal static double LastFull = double.NegativeInfinity;
                private static int lastPeers;
                private static readonly WeakReference<NetNode> lastHost = new(null!);

                internal HostScope(NetNode net, bool active)
                {
                    Compact = false;
                    if (active)
                    {
                        var frame = GetCurrentFrame(null);
                        var peers = NetNode.ConnectedClientCount;
                        var recovered = net.TakeDrawResync();
                        lock (Sync)
                        {
                            // A slim Active row must never displace a full row from B24's
                            // rotating window. Co-timed passes share a complete row.
                            Compact = !recovered && lastPeers == peers &&
                                lastHost.TryGetTarget(out var host) && ReferenceEquals(host, net) &&
                                s_hostAuthoritativeBootstrapResyncsRemaining == 0 &&
                                frame != s_lastHostAuthoritativeFullResyncFrame &&
                                frame >= LastFull && frame - LastFull < MobRepair.ActiveMetadataFrames;
                            if (!Compact)
                            {
                                LastFull = frame;
                                lastPeers = peers;
                                lastHost.SetTarget(net);
                            }
                        }
                    }
                    Collecting = true;
                }

                public void Dispose()
                {
                    Collecting = Compact = false;
                    Pending.Clear();
                }
            }

            private int used;

            // Include this row on a split. The encoder checks the separate hard limit
            // for a singleton before renting scratch or committing a host baseline.
            internal bool StartNextBatch(in NetNode.MobStateSnapshot row)
            {
                var bytes = MobWireBinary.RowOverhead + GetUtf8WireLength(row.AnimPayload) +
                    GetUtf8WireLength(row.Type) + GetUtf8WireLength(row.StatePayload);
                var next = used + bytes;
                var split = used > 0 && MobWireCodec.FramedStateBytes(true, next, MobWireBinary.EnvelopeBytes) > MobWirePacketByteBudget;
                used = split ? bytes : next;
                return split;
            }
        }

        // How the clip of an explicit animation plays right now. An empty stack still shows the last frame of a
        // finished one-shot. An unreadable one loops on the guest, as every clip did before MOBMOVE2.
        private static void ReadHostMoveCue(Mob mob, ref NetNode.MobMoveSnapshot move)
        {
            if (string.IsNullOrEmpty(move.AnimPayload)) return;
            try
            {
                var top = GetTopAnimInstance(GetMobAnimManager(mob));
                if (top == null) return;
                byte flags = top.plays > 1 ? MobMoveBinary.Loop : (byte)0;
                int frame = top.animCursor;
                if (frame is > 0 and <= ushort.MaxValue) flags |= MobMoveBinary.Frame; // play() starts at zero anyway
                move = move with { AnimFlags = flags, AnimFrame = (flags & MobMoveBinary.Frame) != 0 ? (ushort)frame : (ushort)0 };
            }
            catch { move = move with { AnimFlags = MobMoveBinary.Loop }; }
        }

        private static int EstimateMobDrawWireBytes(NetNode.MobDraw draw, int currentCount)
        {
            return (currentCount > 0 ? 1 : 0) +
                   GetInvariantWireLength(draw.UserId) + 1 +
                   GetInvariantWireLength(draw.MobIndex) + 1 +
                   1 + 1 +
                   1 + 1 +
                   GetInvariantWireLength(draw.Generation);
        }

        private static int GetUtf8WireLength(string? value)
        {
            return string.IsNullOrEmpty(value) ? 0 : Encoding.UTF8.GetByteCount(value);
        }

        private static int GetInvariantWireLength(int value)
        {
            Span<byte> buffer = stackalloc byte[16];
            return Utf8Formatter.TryFormat(value, buffer, out var written) ? written : value.ToString(CultureInfo.InvariantCulture).Length;
        }
    }
}
