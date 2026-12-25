using System.Diagnostics;
using System.Globalization;
using dc;
using dc.en;
using dc.hl.types;
using dc.tool.atk;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.Mobs.Levelinit;
using Hashlink.Virtuals;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;
using TwinCells.Platform;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // One observer on the game thread. No per-mob history, no playout delay.
    // The current guest admission identifies the connection and same-seed world cuts.
    internal sealed partial class MobPredictionClock
    {
        internal static readonly MobPredictionClock Current = new();
        private NetNode.MobAdmission? admission;
        private int? generation;
        private long cut, anchorTick, lastTick, offsetTick;
        private double anchorFrame, lastFrame, offset;
        private const int Buckets = 20;
        private static readonly long BucketTicks = Stopwatch.Frequency / 10;
        private readonly (long Period, double Minimum)[] minima = new (long, double)[Buckets];
        private bool seeded;

        internal void Cut(long ticks)
        {
            cut = ticks;
            anchorTick = 0;
            seeded = false;
        }

        internal void ObserveWorld(NetNode net, long now)
        {
            var current = net.GuestAdmission;
            if (ReferenceEquals(admission, current)) return;
            admission = current;
            Cut(now);
        }

        internal double Age(long arrival, long tick, double frame, double host, int world, bool paused)
        {
            if (generation != world)
            {
                if (generation.HasValue) Cut(tick);
                generation = world;
            }
            if (paused || !double.IsFinite(frame) || frame <= 0)
            {
                Cut(tick);
                return 0;
            }
            if (arrival <= cut || arrival > tick) return 0;
            double queue = (tick - arrival) * FtimeUnitsPerSecond / Stopwatch.Frequency;
            if (!SwitchTable.MobPrediction.HostClock) return queue;

            // Multiple admissions can share a simulation frame. Compare progress
            // over several steps, not the sub-millisecond spacing of adjacent rows.
            if (anchorTick != 0)
            {
                double expected = (tick - anchorTick) * FtimeUnitsPerSecond / Stopwatch.Frequency;
                if (tick < lastTick || frame < lastFrame || expected > FtimeUnitsPerSecond ||
                    (expected >= 3 && System.Math.Abs(frame - anchorFrame - expected) > System.Math.Max(1, expected * 0.25)))
                {
                    Cut(tick); // hit-stop, slow motion, stalled or rewound level
                    return 0;
                }
                if (expected >= 3) anchorTick = 0;
            }
            if (anchorTick == 0) { anchorTick = tick; anchorFrame = frame; }
            lastTick = tick;
            lastFrame = frame;
            if (!double.IsFinite(host) || host <= 0 || tick - arrival >= 2 * Stopwatch.Frequency)
                return queue;

            // Minimum of local-at-arrival minus host Time. Time spent in the
            // local FIFO must appear exactly once, including on the seed sample.
            double sample = frame - queue - host;
            long period = 1 + arrival / BucketTicks; // zero denotes an empty bucket
            long oldest = 1 + tick / BucketTicks - Buckets + 1;
            if (period < oldest) return queue;
            if (!seeded)
            {
                Array.Clear(minima);
                offset = sample;
                offsetTick = tick;
                seeded = true;
            }
            ref var bucket = ref minima[period % Buckets];
            if (bucket.Period != period || sample < bucket.Minimum)
                bucket = (period, sample);
            double minimum = sample;
            foreach (var bin in minima)
                if (bin.Period >= oldest && bin.Period != 0 && bin.Minimum < minimum)
                    minimum = bin.Minimum;

            // Follow improvements immediately. After a floor expires, leak at
            // most half a simulation unit per second, independent of mob count.
            double seconds = (tick - offsetTick) / (double)Stopwatch.Frequency;
            offset = System.Math.Min(minimum, offset + 0.5 * seconds);
            offsetTick = tick;
            return System.Math.Max(0, frame - host - offset);
        }
    }

    public partial class MobsSynchronization :
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IEventReceiver
    {

        private static void ConsumeIncomingHostMobStates(NetNode net)
        {
            // Start a new guest consume pass even when this frame has only hit events.
            bool isClient = IsClient(net);
            if (isClient) KillPending.Install();
            if (isClient)
                lock (Sync)
                {
                    clientStateThisPass.Clear();
                    GuestOrder.Begin(net);
                }
            // States first and verdicts second: the host writes a strike's verdict before any state that contains it, so
            // no state of this frame can miss its verdict.
            bool any = net.TryConsumeMobStates(out var states);
            try
            {
                if (isClient) TakeClientHits(net);
                if (!any) return;
                MobSyncTrace.LogRecvStates("hostStatesFromHost", states);
                if (IsSyncQuiescedForTransition())
                    return;
                // Manifest application (SnapshotApplyDepth > 0) and deferred binds
                // call ApplyIncomingHostMobStates directly, outside the live drain.
                if (isClient)
                {
                    consumingLiveClientStates = true;
                    GuestOrder.LiveStates = states;
                }
                ApplyIncomingHostMobStates(states);
            }
            finally
            {
                if (isClient)
                {
                    consumingLiveClientStates = false;
                    GuestOrder.LiveStates = null;
                }
                if (any) NetNode.ReleaseConsumedList(states);
            }
        }

        private static void ConsumeIncomingHostMobMoves(NetNode net)
        {
            if (!net.TryConsumeMobMoves(out var moves))
                return;

            try
            {
                MobSyncTrace.LogRecvMoves("hostMovesFromHost", moves);
                if (IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingHostMobMoves(moves);
            }
            finally
            {
                NetNode.ReleaseConsumedList(moves);
            }
        }

        private static void ConsumeIncomingClientMobStates(NetNode net)
        {
            if (!net.TryConsumeMobStates(out var states))
                return;

            try
            {
                MobSyncTrace.LogRecvStates("clientAffectFromClient", states);
                if (IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingClientMobStatesOnHost(states);
            }
            finally
            {
                NetNode.ReleaseConsumedList(states);
            }
        }

        private static void ApplyIncomingClientMobStatesOnHost(IReadOnlyList<NetNode.MobStateSnapshot> states)
        {
            if (states == null || states.Count == 0)
                return;

            s_clientAffectAppliesScratch.Clear();
            s_latestPacketSyncIdsScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                // Queues append chunked packets. Process newest-to-oldest and accept one state
                // per sync id so a delayed older chunk cannot overwrite the latest affect state.
                for (int i = states.Count - 1; i >= 0; i--)
                {
                    var state = states[i];
                    if (!ShouldAcceptPacketGenerationLocked(state.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if (!s_latestPacketSyncIdsScratch.Add(state.Index))
                        continue;
                    var mob = ResolveMobBySyncIdLocked(state.Index);
                    if (mob == null)
                        continue;
                    if (string.IsNullOrEmpty(state.StatePayload))
                        continue;

                    s_clientAffectAppliesScratch.Add(new PendingClientAffectApply(state.Index, mob, state.StatePayload));
                }
            }

            LogRejectedPacketGeneration("clientStateOnHost", rejectedCount, rejectedGeneration);
            s_latestPacketSyncIdsScratch.Clear();

            for (int i = 0; i < s_clientAffectAppliesScratch.Count; i++)
            {
                var entry = s_clientAffectAppliesScratch[i];
                ApplyClientReportedAffectStateOnHost(entry.SyncId, entry.Mob, entry.StatePayload);
            }

            s_clientAffectAppliesScratch.Clear();
        }

        private static void ApplyClientReportedAffectStateOnHost(int mobSyncId, Mob mob, string? wirePayload)
        {
            if (mob == null || mob.destroyed)
                return;
            if (BossSyncHelpers.IsBossMob(mob))
                return;

            if (!TryDecodeStatePayloadFromWire(wirePayload, out var payload))
                return;

            lock (Sync)
            {
                if (hostLastAppliedClientAffectPayloadBySyncId.TryGetValue(mobSyncId, out var lastApplied) &&
                    string.Equals(lastApplied, payload, StringComparison.Ordinal))
                {
                    return;
                }

                hostLastAppliedClientAffectPayloadBySyncId[mobSyncId] = payload;
            }

            // Client status reports are not authoritative over the host's complete affect list.
            // Track only affects that this client path actually created, so an empty/different client
            // payload cannot prune native elite phase, invulnerability, stun or mutation state.
            ApplyClientOwnedAffectPayloadOnHost(mobSyncId, mob, payload);
        }

        private static void ApplyClientOwnedAffectPayloadOnHost(int mobSyncId, Mob mob, string payload)
        {
            if (mob == null || mob.destroyed || mobSyncId < 0)
                return;

            var desired = ParseAffectStatePayload(payload);
            HashSet<int>? previousOwned;
            lock (Sync)
            {
                hostClientOwnedAffectIdsByMob.TryGetValue(mob, out previousOwned);
            }

            // The common path is an unchanged or empty owned-affect set. Avoid copying two
            // HashSets for every client state packet; the dictionary value is replaced, never
            // mutated in place, so it is safe to inspect it outside the lock.
            if (previousOwned == null || previousOwned.Count == 0)
                return;

            HashSet<int>? nextOwned = null;
            foreach (var affectId in previousOwned)
            {
                if (desired.Contains(affectId))
                    continue;

                nextOwned ??= new HashSet<int>(previousOwned);
                try
                {
                    mob.removeAllAffects(affectId);
                    nextOwned.Remove(affectId);
                }
                catch
                {
                    // Keep ownership if removal failed so a later state can retry safely.
                }
            }

            // No differences means no dictionary write and no allocation.
            if (nextOwned == null)
                return;

            // Do not create new host affects from client presence reports. Client combat prediction
            // previously called setAffectS(..., 99999) here and permanently froze mobs after hits
            // during charge/attack (both peers). Host already applies damage via MOBHIT.

            lock (Sync)
            {
                if (nextOwned.Count > 0)
                    hostClientOwnedAffectIdsByMob[mob] = nextOwned;
                else
                    hostClientOwnedAffectIdsByMob.Remove(mob);
            }
        }

        private static bool ShouldAcceptHostPositionFrameLocked(int syncId, double incomingFrame, bool forceWhenUntimed)
        {
            if (syncId < 0)
                return false;

            if (!double.IsFinite(incomingFrame) || incomingFrame <= 0.0)
            {
                if (forceWhenUntimed || !clientLastAcceptedHostPositionFrameBySyncId.ContainsKey(syncId))
                    return true;
                MobCounters.StaleDrops.Add();
                return false;
            }

            if (clientLastAcceptedHostPositionFrameBySyncId.TryGetValue(syncId, out var lastFrame) &&
                incomingFrame + 0.001 < lastFrame)
            {
                MobCounters.StaleDrops.Add();
                return false;
            }

            if (!clientLastAcceptedHostPositionFrameBySyncId.TryGetValue(syncId, out lastFrame) || incomingFrame > lastFrame)
                clientLastAcceptedHostPositionFrameBySyncId[syncId] = incomingFrame;
            return true;
        }

        internal static void ApplyIncomingHostMobStates(IReadOnlyList<NetNode.MobStateSnapshot> states)
        {
            if (states == null || states.Count == 0)
                return;

            s_hostStateAppliesScratch.Clear();
            s_usedTrackedMobsScratch.Clear();
            s_latestPacketSyncIdsScratch.Clear();
            s_batchPayloadsScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            var isClient = IsClient(LobbySession.NetRef);
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                var ordinals = GuestOrder.StateRows(states);

                // A newest delta snapshot may omit the type while an older full snapshot in the
                // same accumulated batch contains it. Cache current-generation type metadata first
                // so newest-wins processing can still bind a previously-unmapped mob safely.
                for (int i = 0; i < states.Count; i++)
                {
                    var metadataState = states[i];
                    if (metadataState.Generation != s_levelIdentityToken)
                        continue;
                    if (!string.IsNullOrWhiteSpace(metadataState.Type))
                        hostMobTypeBySyncId[metadataState.Index] = metadataState.Type;

                    // Empty delta fields inherit independently. An explicit "~" must survive.
                    if (states.Count > 1 && (!string.IsNullOrEmpty(metadataState.AnimPayload) ||
                                             !string.IsNullOrEmpty(metadataState.StatePayload)))
                    {
                        s_batchPayloadsScratch.TryGetValue(metadataState.Index, out var fields);
                        if (!string.IsNullOrEmpty(metadataState.AnimPayload))
                            (fields.Anim, fields.AnimTime) = (metadataState.AnimPayload, metadataState.Time);
                        if (!string.IsNullOrEmpty(metadataState.StatePayload))
                        {
                            fields.State = metadataState.StatePayload;
                            if (ordinals != null) GuestOrder.ExplicitPayload[metadataState.Index] = ordinals[i];
                        }
                        s_batchPayloadsScratch[metadataState.Index] = fields;
                    }
                }

                // Incoming state packets are accumulated across wire chunks. Newest snapshot for
                // each sync id wins; this prevents stale HP/position data and 0-HP ghost regressions.
                for (int i = states.Count - 1; i >= 0; i--)
                {
                    var state = states[i];
                    if (!ShouldAcceptPacketGenerationLocked(state.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if (!s_latestPacketSyncIdsScratch.Add(state.Index))
                        continue;

                    if (isClient && ReadDepartureLocked(state)) continue;
                    if (BossPartRoster.HasPublication(state.Index) && BirthIsDead(state.Index)) continue;
                    // An animation inherited from an earlier row of the batch is only as new as that row.
                    var animTime = state.Time;
                    var (hpOrdinal, metaOrdinal) = ordinals != null
                        ? (ordinals[i], states.Count == 1 ? ordinals[i] : GuestOrder.ExplicitPayload.GetValueOrDefault(state.Index))
                        : GuestOrder.ReplayState(state.Index);
                    if ((string.IsNullOrEmpty(state.AnimPayload) || string.IsNullOrEmpty(state.StatePayload)) &&
                        s_batchPayloadsScratch.TryGetValue(state.Index, out var fields))
                    {
                        if (string.IsNullOrEmpty(state.AnimPayload)) animTime = fields.AnimTime;
                        state = new NetNode.MobStateSnapshot(state.Index, state.X, state.Y, state.Dir, state.Life, state.MaxLife,
                            fields.Anim ?? string.Empty, state.Type, fields.State ?? string.Empty, state.Generation,
                            state.Time, state.Dx, state.Dy) { ArrivalTicks = state.ArrivalTicks };
                    }
                    if (!string.IsNullOrWhiteSpace(state.Type))
                        hostMobTypeBySyncId[state.Index] = state.Type;

                    // The resolver can also read bid: from the explicit payload.
                    if (metaOrdinal != 0 && metaOrdinal <= GuestOrder.ById.GetValueOrDefault(state.Index).Meta)
                        state = new NetNode.MobStateSnapshot(state.Index, state.X, state.Y, state.Dir, state.Life, state.MaxLife,
                            state.AnimPayload, state.Type, string.Empty, state.Generation, state.Time, state.Dx, state.Dy)
                            { ArrivalTicks = state.ArrivalTicks };

                    var effectiveState = state;
                    if (string.IsNullOrWhiteSpace(effectiveState.Type) &&
                        hostMobTypeBySyncId.TryGetValue(state.Index, out var cachedType) &&
                        !string.IsNullOrWhiteSpace(cachedType))
                    {
                        effectiveState = new NetNode.MobStateSnapshot(
                            state.Index, state.X, state.Y, state.Dir, state.Life, state.MaxLife,
                            state.AnimPayload, cachedType, state.StatePayload, state.Generation,
                            state.Time, state.Dx, state.Dy) { ArrivalTicks = state.ArrivalTicks };
                    }

                    var mob = ResolveTrackedMobForIncomingStateLocked(effectiveState, s_usedTrackedMobsScratch)
                        ?? RecoverOwnedReplicaFromStateLocked(effectiveState);
                    if (s_deferredOwnedReplicas.Count != 0 && s_deferredOwnedReplicas.TryGetValue(state.Index, out var waiting))
                    {
                        // RecoverOwnedReplicaFromStateLocked remembers unresolved rows itself.
                        if (mob != null) waiting.RememberState(effectiveState);
                        GuestOrder.Remember(state.Index, hpOrdinal, metaOrdinal);
                        // B19 can reconstruct this snapshot to restore a held payload.
                        if (waiting.LatestState is { ArrivalTicks: 0 } held && held.Time == state.Time)
                            waiting.LatestState = held with { ArrivalTicks = state.ArrivalTicks };
                    }
                    if (mob == null)
                    {
                        s_diagMissingSyncPackets++;
                        LogFocusSyncLifecycleLocked(state.Index, "STATE_DROP", "resolve_null");
                        continue;
                    }
                    if (state.Index == ClientFocusDesyncSyncId)
                        MobSyncTrace.LogFocusStateApply(state.Index, state.Life);

                    s_usedTrackedMobsScratch.Add(mob);
                    var incomingDir = NormalizeDir(state.Dir);
                    clientAuthoritativeStateSeenSyncIds.Add(state.Index);

                    var hasPreviousTarget = clientMobTargets.TryGetValue(mob, out var previousTarget);
                    bool acceptHp = !isClient || GuestOrder.AcceptHealth(state.Index, hpOrdinal, state.Life);
                    if (acceptHp && isClient && SwitchTable.KillPending.Enabled)
                        acceptHp = KillPending.Accept(mob, state.Life, hpOrdinal);
                    int life = state.Life, maxLife = state.MaxLife;
                    if (acceptHp)
                    {
                        if (life > 0) s_clientMobLifecycle.MarkActive(state.Generation, state.Index);
                        if (isClient) clientStateThisPass.Add(mob);
                        clientLastReportedMobLife[mob] = life;
                        RememberBirthHealth(state.Index, life, maxLife);
                    }
                    else
                    {
                        GuestOrder.SkippedHealth.Add(state.Index);
                        life = hasPreviousTarget ? previousTarget.Life : s_clientHitBeforeState.GetValueOrDefault(mob,
                            SwitchTable.KillPending.Enabled ? KillPending.UnmaskedLife(mob) : mob.life);
                        maxLife = hasPreviousTarget ? previousTarget.MaxLife : mob.maxLife;
                    }
                    var positionFresh = ShouldAcceptHostPositionFrameLocked(
                        state.Index,
                        state.Time,
                        forceWhenUntimed: !hasPreviousTarget || state.Life <= 0);
                    var payload = positionFresh || metaOrdinal != 0 ? state.StatePayload : string.Empty;
                    var hasExplicitStatePayload = TryDecodeStatePayloadFromWire(payload, out var mergedStatePayload);
                    if (hasExplicitStatePayload && metaOrdinal != 0)
                    {
                        GuestOrder.ById[state.Index] = (GuestOrder.ById.GetValueOrDefault(state.Index).Hp, metaOrdinal);
                        if (!positionFresh) GuestOrder.StaleMetadata.Add(state.Index);
                    }
                    if (!hasExplicitStatePayload && hasPreviousTarget)
                        mergedStatePayload = previousTarget.StatePayload;
                    s_hostStateAppliesScratch.Add(new PendingHostStateApply(
                        state.Index,
                        mob,
                        life,
                        maxLife,
                        positionFresh ? incomingDir : 0,
                        payload ?? string.Empty));
                    // An unreliable MOVE can overtake this state. Its newer pose stays, but the animation has its own
                    // clock: the state can still be the only one that carries this change.
                    var mergedAnimPayload = AcceptClientAnimLocked(state.Index, state.AnimPayload, animTime, reliable: true)
                        ? state.AnimPayload
                        : hasPreviousTarget ? previousTarget.AnimPayload : clientAnimEdges.GetValueOrDefault(state.Index).Payload;
                    // A move can advance the frame before the first target exists.
                    // Seed that target from the state so subsequent moves can update it.
                    if (!positionFresh && hasPreviousTarget)
                    {
                        clientMobTargets[mob] = new ClientMobState(previousTarget.X, previousTarget.Y, previousTarget.Dir,
                            life, maxLife, mergedAnimPayload, mergedStatePayload, previousTarget.Time,
                            previousTarget.Dx, previousTarget.Dy, previousTarget.ReceivedFrame,
                            previousTarget.ForcePositionSnap, previousTarget.ForceVerticalPositionSnap);
                        continue;
                    }

                    // See ApplyIncomingHostMobMoves: the horizontal snap flag must not persist
                    // across packets or interpolation dies after the first teleport. Vertical
                    // snap stays latched only while no horizontal teleport is also in flight.
                    var warped = hasPreviousTarget && HostWarped(mob, in previousTarget, state.Time, state.X, state.Y, state.Dx, state.Dy);
                    var forcePositionSnap = warped ||
                        ShouldForceClientMobPositionSnap(
                            mob,
                            hasPreviousTarget,
                            previousTarget,
                            state.X,
                            state.Y,
                            state.Time,
                            state.AnimPayload);
                    var forceVerticalPositionSnap = warped ||
                        (hasPreviousTarget && previousTarget.ForceVerticalPositionSnap && !previousTarget.ForcePositionSnap) ||
                        ShouldForceClientMobVerticalPositionSnap(
                            mob,
                            hasPreviousTarget,
                            previousTarget,
                            state.X,
                            state.Y,
                            state.Time,
                            state.AnimPayload,
                            state.Dy);

                    clientMobTargets[mob] = new ClientMobState(
                        state.X,
                        state.Y,
                        incomingDir,
                        life,
                        maxLife,
                        mergedAnimPayload,
                        mergedStatePayload,
                        state.Time,
                        state.Dx,
                        state.Dy,
                        PredictionFrame(mob, state.Generation, state.ArrivalTicks, state.Time,
                            state.X, state.Y, state.Dy, life, forcePositionSnap || forceVerticalPositionSnap),
                        forcePositionSnap,
                        forceVerticalPositionSnap);
                    if (positionFresh)
                    {
                        MobCounters.SampleMotion(state.Index, state.X, state.Time, state.Dx);
                        ClientMobDraw.Accept(mob, state.Generation, state.Index, state.Time, life);
                    }
                    else
                        ClientMobDraw.Forget(mob);
                }
            }

            LogRejectedPacketGeneration("hostStateOnClient", rejectedCount, rejectedGeneration);

            s_batchPayloadsScratch.Clear();
            s_usedTrackedMobsScratch.Clear();
            s_latestPacketSyncIdsScratch.Clear();

            for (int i = 0; i < s_hostStateAppliesScratch.Count; i++)
            {
                var entry = s_hostStateAppliesScratch[i];
                if (entry.Dir != 0)
                {
                    try { entry.Mob.dir = entry.Dir; } catch { }
                }
                if (!GuestOrder.SkippedHealth.Contains(entry.SyncId))
                    ApplyAuthoritativeLifeState(entry.Mob, entry.Life, entry.MaxLife);
                ApplyAuthoritativeAffectState(entry.SyncId, entry.Mob, entry.StatePayload);
                if (isClient && entry.Life == 1 && entry.Mob is dc.en.mob.AmazonBase sister &&
                    !GuestOrder.SkippedHealth.Contains(entry.SyncId))
                    ReplayServantRetreat(sister, entry.StatePayload);
                MobCounters.StatesApplied.Add(); // Includes HP applied despite a stale pose.
            }

            s_hostStateAppliesScratch.Clear();
            if (s_departed.Count != 0) TakeDepartedAway();
        }

        internal static void ApplyIncomingHostMobMoves(IReadOnlyList<NetNode.MobMoveSnapshot> moves)
        {
            if (moves == null || moves.Count == 0)
                return;

            s_latestPacketSyncIdsScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();

                for (int i = moves.Count - 1; i >= 0; i--)
                {
                    var move = moves[i];
                    if (!ShouldAcceptPacketGenerationLocked(move.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if (!s_latestPacketSyncIdsScratch.Add(move.Index))
                        continue;

                    var mob = ResolveTrackedMobBySyncIdLocked(move.Index);
                    if (mob == null &&
                        TryRecoverTombstonedSyncIdLocked(move.Index, null, move.X, move.Y, out var moveRecovered) &&
                        moveRecovered != null)
                    {
                        mob = moveRecovered;
                    }
                    if (mob == null)
                    {
                        s_diagMissingSyncPackets++;
                        LogFocusSyncLifecycleLocked(move.Index, "MOVE_DROP", "resolve_null");
                        continue;
                    }
                    bool positionFresh = ShouldAcceptHostPositionFrameLocked(move.Index, move.Time, forceWhenUntimed: false);
                    if (clientMobTargets.TryGetValue(mob, out var previousTarget))
                    {
                        // The pose and the animation of a row have separate clocks, see AcceptClientAnimLocked.
                        var animPayload = AcceptClientAnimLocked(move.Index, move.AnimPayload, move.AnimTime, reliable: false,
                            move.AnimFlags, move.AnimFrame) ? move.AnimPayload : string.Empty;
                        if (!positionFresh)
                        {
                            if (animPayload.Length != 0) clientMobTargets[mob] = previousTarget.WithAnim(animPayload);
                            continue;
                        }
                        var mergedAnimPayload = animPayload.Length != 0 ? animPayload : previousTarget.AnimPayload;

                        // ForcePositionSnap must describe THIS packet's discontinuity only.
                        // Carrying the previous flag forward (|=) pinned the mob to hard-snap on
                        // every subsequent frame after one teleport — permanently killing
                        // interpolation and making high-BC blink enemies stutter for the rest of
                        // the fight. The vertical flag is still latched (a fall-through recovery
                        // must persist until the mob is grounded), but the horizontal snap is
                        // recomputed fresh each packet.
                        var warped = HostWarped(mob, in previousTarget, move.Time, move.X, move.Y, move.Dx, move.Dy);
                        var forcePositionSnap = warped ||
                            ShouldForceClientMobPositionSnap(
                                mob,
                                true,
                                previousTarget,
                                move.X,
                                move.Y,
                                move.Time,
                                animPayload);
                        var forceVerticalPositionSnap = warped ||
                            (previousTarget.ForceVerticalPositionSnap && !previousTarget.ForcePositionSnap) ||
                            ShouldForceClientMobVerticalPositionSnap(
                                mob,
                                true,
                                previousTarget,
                                move.X,
                                move.Y,
                                move.Time,
                                animPayload,
                                move.Dy);

                        clientMobTargets[mob] = new ClientMobState(
                            move.X,
                            move.Y,
                            NormalizeDir(move.Dir),
                            previousTarget.Life,
                            previousTarget.MaxLife,
                            mergedAnimPayload,
                            previousTarget.StatePayload,
                            move.Time,
                            move.Dx,
                            move.Dy,
                            PredictionFrame(mob, move.Generation, move.ArrivalTicks, move.Time,
                                move.X, move.Y, move.Dy, previousTarget.Life, forcePositionSnap || forceVerticalPositionSnap),
                            forcePositionSnap,
                            forceVerticalPositionSnap);
                        MobCounters.SampleMotion(move.Index, move.X, move.Time, move.Dx);
                        ClientMobDraw.Accept(mob, move.Generation, move.Index, move.Time, previousTarget.Life);
                    }
                }
            }

            LogRejectedPacketGeneration("hostMoveOnClient", rejectedCount, rejectedGeneration);
            s_latestPacketSyncIdsScratch.Clear();
        }

        private static bool ShouldForceClientMobPositionSnap(
            Mob mob,
            bool hasPreviousTarget,
            ClientMobState previousTarget,
            double targetX,
            double targetY,
            double hostTime,
            string? animPayload)
        {
            if (!TryGetClientMobSnapSource(
                    mob,
                    hasPreviousTarget,
                    previousTarget,
                    targetX,
                    targetY,
                    hostTime,
                    out var sourceX,
                    out var sourceY))
            {
                return false;
            }

            // Forced in X alone, a replica that falls to the same ground would go there at its own height, into whatever stands beside it.
            return ShouldTreatMobMoveAsTeleport(sourceX, sourceY, targetX, targetY, animPayload) &&
                   (IsTeleportLikeAnimPayload(animPayload) || !FallsTo(mob, targetX, targetY));
        }

        private static bool ShouldForceClientMobVerticalPositionSnap(
            Mob mob,
            bool hasPreviousTarget,
            ClientMobState previousTarget,
            double targetX,
            double targetY,
            double hostTime,
            string? animPayload,
            double hostDy)
        {
            // Never vertically relocate a mob on the same packet that created/repaired its mapping.
            // Wait for an established target first so a distant same-type fallback cannot be placed
            // below the wrong floor.
            if (!hasPreviousTarget || !IsTeleportLikeAnimPayload(animPayload))
                return false;

            var hostVelocityYPx = ToPredictionPixelsPerFrame(hostDy);
            if (!double.IsFinite(hostVelocityYPx) ||
                System.Math.Abs(hostVelocityYPx) > ClientTeleportVerticalSnapMaxHostVerticalSpeedPx * MobConvergence.SpeedScale)
            {
                return false;
            }

            if (!TryGetClientMobSnapSource(
                    mob,
                    hasPreviousTarget,
                    previousTarget,
                    targetX,
                    targetY,
                    hostTime,
                    out var sourceX,
                    out var sourceY))
            {
                return false;
            }

            // Every confirmed gravity-mob teleport receives the safe-above-floor landing path,
            // including mostly horizontal teleports. Keeping the client's old Y while moving to a
            // different floor profile is what allowed the entity to start inside solid tiles.
            var horizontalDelta = System.Math.Abs(targetX - sourceX);
            var verticalDelta = System.Math.Abs(targetY - sourceY);
            return verticalDelta >= ClientTeleportVerticalSnapMinimumDeltaPx ||
                   horizontalDelta >= ClientTeleportAnimSnapDistancePx;
        }

        private static bool TryGetClientMobSnapSource(
            Mob mob,
            bool hasPreviousTarget,
            ClientMobState previousTarget,
            double targetX,
            double targetY,
            double hostTime,
            out double sourceX,
            out double sourceY)
        {
            sourceX = 0.0;
            sourceY = 0.0;
            if (mob == null || !double.IsFinite(targetX) || !double.IsFinite(targetY))
                return false;

            if (hasPreviousTarget)
            {
                // Prefer the mob's ACTUAL rendered position as the teleport source. The last
                // target may not have been reached yet (grounded mobs converge over several
                // frames), so measuring from the target under-reports the real visual jump and
                // can miss a blink that happens mid-correction. Fall back to the previous target
                // only when the live position is unreadable.
                double liveX, liveY;
                try
                {
                    // Without the part of the guest's own pushes, and of his ice, that this pose does not contain yet.
                    var own = OwnPushLead(mob, hostTime);
                    liveX = GetWorldX(mob) - own.X;
                    liveY = GetWorldY(mob) - own.Y;
                }
                catch
                {
                    liveX = double.NaN;
                    liveY = double.NaN;
                }

                if (double.IsFinite(liveX) && double.IsFinite(liveY))
                {
                    // Use whichever source is FARTHER from the target, so neither a lagging
                    // render position nor a stale target can hide a genuine discontinuity.
                    var targetToPrevSq =
                        (previousTarget.X - targetX) * (previousTarget.X - targetX) +
                        (previousTarget.Y - targetY) * (previousTarget.Y - targetY);
                    var targetToLiveSq =
                        (liveX - targetX) * (liveX - targetX) +
                        (liveY - targetY) * (liveY - targetY);

                    if (targetToLiveSq >= targetToPrevSq)
                    {
                        sourceX = liveX;
                        sourceY = liveY;
                    }
                    else
                    {
                        sourceX = previousTarget.X;
                        sourceY = previousTarget.Y;
                    }
                }
                else
                {
                    sourceX = previousTarget.X;
                    sourceY = previousTarget.Y;
                }
            }
            else
            {
                try
                {
                    sourceX = GetWorldX(mob);
                    sourceY = GetWorldY(mob);
                }
                catch
                {
                    return false;
                }
            }

            return double.IsFinite(sourceX) && double.IsFinite(sourceY);
        }

        private static bool ShouldTreatMobMoveAsTeleport(
            double sourceX,
            double sourceY,
            double targetX,
            double targetY,
            string? animPayload)
        {
            if (!double.IsFinite(sourceX) || !double.IsFinite(sourceY) ||
                !double.IsFinite(targetX) || !double.IsFinite(targetY))
            {
                return false;
            }

            var dx = targetX - sourceX;
            var dy = targetY - sourceY;
            var absDx = System.Math.Abs(dx);
            var absDy = System.Math.Abs(dy);
            var distanceSq = dx * dx + dy * dy;

            if (IsTeleportLikeAnimPayload(animPayload))
            {
                return distanceSq >=
                       ClientTeleportAnimSnapDistancePx * ClientTeleportAnimSnapDistancePx;
            }

            // A large vertical delta by itself is usually a normal fall, drop attack, elevator
            // movement, or knock-back. Only classify an unlabelled discontinuity as a teleport when
            // it is strongly horizontal. This keeps gravity/collision vanilla and prevents the
            // client from being placed through a floor by a false teleport snap.
            if (absDx >= ClientTeleportHorizontalSnapDistancePx &&
                absDy <= ClientTeleportUnlabelledMaxVerticalDeltaPx &&
                absDx >= absDy * ClientTeleportHorizontalDominanceRatio)
            {
                return true;
            }

            // Magnitude backstop: an unlabelled jump this large in either axis cannot be ordinary
            // per-frame motion, so treat it as a teleport even without horizontal dominance. This
            // is what catches high-BC blink enemies that warp diagonally or straight up/down and
            // carry no teleport anim token. Flyers get the whole delta; gravity mobs keep their
            // safe-landing path (this only decides that a discontinuity occurred).
            return distanceSq >=
                   ClientTeleportUnlabelledMagnitudeSnapDistancePx * ClientTeleportUnlabelledMagnitudeSnapDistancePx;
        }

        private static bool IsTeleportLikeAnimPayload(string? animPayload)
        {
            if (string.IsNullOrWhiteSpace(animPayload))
                return false;

            return animPayload.IndexOf("teleport", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("warp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("blink", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsJumpLikeAnimPayload(string? animPayload)
        {
            if (string.IsNullOrWhiteSpace(animPayload))
                return false;

            return animPayload.IndexOf("jump", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("leap", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("pounce", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("hop", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void ApplyAuthoritativeAffectState(int mobSyncId, Mob mob, string? wirePayload)
        {
            if (mob == null || mob.destroyed)
                return;

            if (!TryDecodeStatePayloadFromWire(wirePayload, out var safePayload))
                return;

            // Affects run vanilla calls (setAffectS etc.) on the mob; never do that on a mob
            // culled locally on a client (same .cx hazard class as culled deaths/attacks).
            // Checked BEFORE the dedupe cache so the payload re-applies once the mob wakes.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob))
                return;

            if (mob is dc.en.mob.boss.giant.Eye eye && IsClient(LobbySession.NetRef))
                GiantHands.FollowEye(eye, safePayload);

            int kept;
            bool behind, same;
            lock (Sync)
            {
                // A keyframe from before the host's answer does not know of the guest's own stun or freeze.
                kept = GuestStrikes.KeptControls(mob, GuestOrder.ById.GetValueOrDefault(mobSyncId).Meta, out behind);
                var sameMob = clientLastAppliedHostAffectMobBySyncId.TryGetValue(mobSyncId, out var lastMob) &&
                              ReferenceEquals(lastMob, mob);
                same = sameMob &&
                    clientLastAppliedHostAffectPayloadBySyncId.TryGetValue(mobSyncId, out var lastApplied) &&
                    string.Equals(lastApplied, safePayload, StringComparison.Ordinal);
            }
            if (same)
            {
                RenewControl(mob, safePayload);
                return;
            }

            // A cinematic can defer the phase. Leave the identical next keyframe eligible.
            if (!TryApplyWithSuppressedClientAffectDirty(mob, safePayload, kept))
                return;

            lock (Sync)
            {
                if (behind) clientLastAppliedHostAffectPayloadBySyncId.Remove(mobSyncId);
                else clientLastAppliedHostAffectPayloadBySyncId[mobSyncId] = safePayload;
                clientLastAppliedHostAffectMobBySyncId[mobSyncId] = mob;
                if (GuestOrder.StaleMetadata.Remove(mobSyncId)) GuestOrder.MetaApplied.Add();
            }
        }

        private static bool TryApplyWithSuppressedClientAffectDirty(Mob mob, string safePayload, int keptControls)
        {
            suppressClientAffectDirtyDepth++;
            try
            {
                var boss = BossSyncHelpers.IsBossMob(mob);
                if (!boss)
                    ApplyExplicitAffectPayload(mob, safePayload, keptControls);
                else
                    ApplyBossControls(mob, safePayload);

                if (!BossStateSync.ApplyBossStateFromPayload(mob, safePayload))
                    return false;
                if (mob is dc.en.mob.Boss shielded)
                    MirrorShield(shielded, ParseAffectStatePayload(safePayload).Contains(Shield));
                if (boss)
                    MarkClientBossPresentationLease(mob);
                return true;
            }
            finally
            {
                suppressClientAffectDirtyDepth--;
            }
        }

        private static void ApplyExplicitAffectPayload(Mob mob, string payload, int keptControls)
        {
            if (mob == null || mob.destroyed)
                return;

            var desired = ParseAffectStatePayload(payload);
            PruneMissingSyncedAffects(mob, desired, keptControls);

            foreach (var affectId in desired)
                ApplySyncedAffectPresence(mob, affectId);
        }

        private static void PruneMissingSyncedAffects(Mob mob, HashSet<int> desired, int keptControls)
        {
            if (mob == null || mob.destroyed)
                return;

            List<int>? staleAffectIds = null;
            try
            {
                var affects = mob.getAllAffects();
                if (affects == null || affects.length <= 0)
                    return;

                for (int i = 0; i < affects.length; i++)
                {
                    if (desired.Contains(i))
                        continue;
                    if (TryGetDynLength(affects.getDyn(i)) <= 0)
                        continue;
                    // The host does not know this player's burning or poison. It ends by its own time. So does his throw.
                    if (ReplicaDots.IsOwn(mob, i) || i is CombatRecord.Wall or CombatRecord.Crowd ||
                        CombatRecord.Controls.IndexOf(i) is >= 0 and var control && (keptControls & 1 << control) != 0)
                        continue;

                    staleAffectIds ??= new List<int>();
                    staleAffectIds.Add(i);
                }
            }
            catch
            {
                return;
            }

            if (staleAffectIds == null)
                return;

            for (int i = 0; i < staleAffectIds.Count; i++)
            {
                try
                {
                    mob.removeAllAffects(staleAffectIds[i]);
                    ReplicaDots.Removed(mob, staleAffectIds[i]);
                    HostAffectRemoved(mob, staleAffectIds[i]);
                }
                catch
                {
                }
            }
        }

        private static void ApplySyncedAffectPresence(Mob mob, int affectId)
        {
            if (mob == null || mob.destroyed || affectId < 0)
                return;
            // Only the host's enemy pays for a throw, and its poses bring the bounce. Here the affect would bounce the
            // replica once more, also after the guest's own throw has already ended at the wall.
            if (affectId is CombatRecord.Wall or CombatRecord.Crowd)
                return;
            if (CombatRecord.Controls.Contains(affectId))
            {
                InstallControl(mob, affectId);
                return;
            }

            var hadAffect = false;

            try
            {
                hadAffect = mob.hasAffect(affectId);
            }
            catch
            {
            }

            if (!hadAffect)
            {
                try
                {
                    mob.setAffectS(affectId, AuthoritativeAffectPresenceSeconds, HaxeProxy.Runtime.Ref<double>.Null, null);
                    ReplicaDots.Installed(mob, affectId);
                    HostAffectInstalled(mob, affectId);
                }
                catch
                {
                }
            }
        }

        private static HashSet<int> ParseAffectStatePayload(string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return new HashSet<int>();

            // Do not retain unusually large/corrupt payloads. Normal affect signatures are short
            // and repeat frequently, making this cache much cheaper than Split + HashSet per packet.
            if (payload.Length <= 512)
            {
                lock (Sync)
                {
                    if (s_affectPayloadParseCache.TryGetValue(payload, out var cached))
                        return cached;
                }
            }

            var affects = new HashSet<int>();
            var decoded = payload;
            try { decoded = Uri.UnescapeDataString(decoded); } catch { }
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                var parts = decoded.Split('.', StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    var token = parts[i]?.Trim();
                    if (string.IsNullOrWhiteSpace(token))
                        continue;

                    var idPart = token;
                    var separator = token.IndexOf(':');
                    if (separator > 0)
                        idPart = token[..separator];

                    if (int.TryParse(idPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id >= 0)
                        affects.Add(id);
                }
            }

            if (payload.Length <= 512)
            {
                lock (Sync)
                {
                    if (!s_affectPayloadParseCache.ContainsKey(payload))
                    {
                        s_affectPayloadParseCache[payload] = affects;
                        s_affectPayloadParseCacheOrder.Enqueue(payload);
                        while (s_affectPayloadParseCacheOrder.Count > AffectPayloadParseCacheLimit)
                        {
                            var oldest = s_affectPayloadParseCacheOrder.Dequeue();
                            s_affectPayloadParseCache.Remove(oldest);
                        }
                    }
                }
            }

            return affects;
        }

        private static int TryGetDynLength(object? dynArray)
        {
            if (dynArray is not ArrayObj ao)
                return 0;

            try
            {
                return ao.length;
            }
            catch
            {
                return 0;
            }
        }

        private static void ConsumeIncomingHostMobAttacks(NetNode net)
        {
            if (!net.TryConsumeMobAttacks(out var attacks))
                return;

            try
            {
                MobSyncTrace.LogRecvAttacks("hostAttacksFromHost", attacks);
                if (IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingHostMobAttacks(attacks);
            }
            finally
            {
                NetNode.ReleaseConsumedList(attacks);
            }
        }

        internal static void ApplyIncomingHostMobAttacks(IReadOnlyList<NetNode.MobAttack> attacks)
        {
            if (attacks == null || attacks.Count == 0)
                return;

            var rejectedGeneration = 0;
            var rejectedCount = 0;
            var places = LobbySession.NetRef?.GuestAdmission?.Find(attacks);
            for (int i = 0; i < attacks.Count; i++)
            {
                var attack = attacks[i];
                Mob? mob = null;
                lock (Sync)
                {
                    if (!ShouldAcceptPacketGenerationLocked(attack.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    mob = ResolveTrackedMobForIncomingAttackLocked(attack);
                    if (mob is dc.en.mob.FlyZombie) NativeChildren.Cue(attack);
                    // Dormant client tombstone: the host is pushing an attack for a sync id whose
                    // local replica was removed without a confirmed death. Recreate it so the attack
                    // has a target to apply to instead of being buffered/dropped.
                    if (mob == null &&
                        TryRecoverTombstonedSyncIdLocked(attack.Index, attack.Type, attack.X, attack.Y, out var attackRecovered) &&
                        attackRecovered != null)
                    {
                        mob = attackRecovered;
                    }
                    // Phase 3: deterministically drop a replayed / out-of-order boss attack whose
                    // sequence was already applied for this stable identity. Pure check only — the
                    // high-water mark is advanced *after* the attack is actually queued below.
                    if (mob != null && SwitchTable.KillPending.Enabled && KillPending.Blocks(mob))
                    {
                        MissTell(mob, attack.SkillId);
                        continue;
                    }
                    long place = i < places?.Count ? places[i] : 0;
                    if (mob != null && GuestStrikes.Controls(mob, place))
                    {
                        if (!WaitForVerdict(mob, attack, place)) DropControlledAttack(mob, attack.SkillId);
                        continue;
                    }
                    if (mob != null && IsReplayedBossAttackLocked(mob, attack.AttackSeq))
                        continue;
                }

                if (mob == null)
                {
                    QueuePendingClientBossAttack(attack);
                    continue;
                }

                // Native boss attacks are not atomic: their projectiles, phase transitions, landing
                // motion, cleanup and dialogue often run for many later updates.  The client queue
                // guard still prevents the replica from choosing unrelated attacks, while the
                // presentation lease below lets the host-selected skill finish its vanilla lifecycle.
                ReplayReceivedAttack(mob, attack);
                // Phase 3 fix: only now that the attack was dispatched to the client attack
                // processor is the sequence considered applied. An attack that was buffered (mob
                // unresolved) never reaches here, so a legitimate retry is not blocked.
                lock (Sync)
                {
                    MarkBossAttackAppliedLocked(mob, attack.AttackSeq);
                }
            }

            LogRejectedPacketGeneration("hostAttackOnClient", rejectedCount, rejectedGeneration);
        }

        private static void QueuePendingClientBossAttack(NetNode.MobAttack attack)
        {
            lock (Sync)
            {
                var expectedType = attack.Type;
                if (string.IsNullOrWhiteSpace(expectedType))
                    hostMobTypeBySyncId.TryGetValue(attack.Index, out expectedType);
                var waitingForOwner = WaitingForPublishedOwner(attack.Index, expectedType);
                if (BirthIsDead(attack.Index) || (!waitingForOwner && !BossSyncHelpers.IsBossTypeSignature(expectedType)))
                    return;

                if (clientPendingBossAttacks.Count >= ClientPendingBossAttackLimit)
                    clientPendingBossAttacks.RemoveAt(0);

                // A late owner says nothing about which host stroke has already played.
                // Keep its ordered cues within the shared cap until binding, death or reset.
                var expires = waitingForOwner ? double.PositiveInfinity : GetCurrentFrame(null) + ClientPendingBossAttackRetryFrames;
                clientPendingBossAttacks.Add(new PendingClientBossAttack(attack, expires));
                if (MobSyncTrace.EntityDebug) MobSyncTrace.Queued(attack, GetCurrentFrame(null));
            }
        }

        internal static void RetryPendingClientBossAttacks()
        {
            s_resolvedClientBossAttacksScratch.Clear();
            var frame = GetCurrentFrame(null);

            lock (Sync)
            {
                for (var i = clientPendingBossAttacks.Count - 1; i >= 0; i--)
                {
                    var pending = clientPendingBossAttacks[i];
                    if (!ReferenceEquals(pending.Session, LobbySession.NetRef) ||
                        pending.Attack.Generation != s_levelIdentityToken || BirthIsDead(pending.Attack.Index) ||
                        frame > pending.ExpiresAtFrame)
                    {
                        clientPendingBossAttacks.RemoveAt(i);
                        continue;
                    }

                    if (!IdToMob.ContainsKey(pending.Attack.Index) &&
                        WaitingForPublishedOwner(pending.Attack.Index, pending.Attack.Type)) continue;
                    var mob = ResolveTrackedMobForIncomingAttackLocked(pending.Attack);
                    if (mob == null)
                        continue;

                    clientPendingBossAttacks.RemoveAt(i);
                    s_resolvedClientBossAttacksScratch.Add(new ResolvedClientBossAttack(mob, pending.Attack));
                }
            }

            // Reverse the scratch list because pending entries were removed newest-to-oldest.
            for (var i = s_resolvedClientBossAttacksScratch.Count - 1; i >= 0; i--)
            {
                var resolved = s_resolvedClientBossAttacksScratch[i];
                lock (Sync)
                    if (IsReplayedBossAttackLocked(resolved.Mob, resolved.Attack.AttackSeq)) continue;
                ReplayReceivedAttack(resolved.Mob, resolved.Attack);
                // Phase 3 fix: sequence is applied only after the buffered attack was dispatched.
                lock (Sync)
                {
                    MarkBossAttackAppliedLocked(resolved.Mob, resolved.Attack.AttackSeq);
                }
            }

            s_resolvedClientBossAttacksScratch.Clear();
        }

        private static void ConsumeIncomingMobDraws(NetNode net)
        {
            if (!net.TryConsumeMobDraws(out var draws))
                return;

            try
            {
                MobSyncTrace.LogRecvDraws("clientDrawsFromClient", draws);
                if (IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingMobDraws(draws);
            }
            finally
            {
                NetNode.ReleaseConsumedList(draws);
            }
        }

        private static void ApplyIncomingMobDraws(IReadOnlyList<NetNode.MobDraw> draws)
        {
            if (draws == null || draws.Count == 0)
                return;

            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                for (int i = 0; i < draws.Count; i++)
                {
                    var draw = draws[i];
                    if (!ShouldAcceptPacketGenerationLocked(draw.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;

                    var mob = ResolveTrackedMobBySyncIdLocked(draw.MobIndex);
                    if (mob == null)
                        continue;

                    if (!IsSyncMob(mob))
                        continue;

                    TryApplyHostDrawRequestLocked(mob, draw);
                }
            }

            LogRejectedPacketGeneration("clientDrawOnHost", rejectedCount, rejectedGeneration);
        }

        private static void TryApplyHostDrawRequestLocked(Mob mob, NetNode.MobDraw draw)
        {
            if (mob == null)
                return;

            if (TryGetMobSyncId(mob, out var drawSyncId) && drawSyncId >= 0)
            {
                if (!draw.IsOutOfGame && draw.UserId > 0 &&
                    (!hostClientInterestUsersBySyncId.TryGetValue(drawSyncId, out var users) || !users.Contains(draw.UserId)) &&
                    !HostEngagement.Scripted(mob))
                    HostEngagement.Current.PrioritizeLocked(drawSyncId, hit: false);

                SetHostClientInterestLocked(drawSyncId, draw.UserId, !draw.IsOutOfGame);
                if (!draw.IsOutOfGame)
                {
                    EnqueueHostMobDirtyLocked(drawSyncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState | HostMobDirtyFlags.Reinterest);
                    if (draw.IsOnScreen)
                        TryWakeMobForForcedSimulation(mob);
                }
            }
        }

        internal static void TryQueueClientMobAttack(Mob mob, string skillId, bool requiresTargetInArea, int? data, int targetUserId, int attackDir)
        {
            if (mob == null || string.IsNullOrWhiteSpace(skillId))
                return;
            if (SwitchTable.KillPending.Enabled && KillPending.Blocks(mob))
            {
                MissTell(mob, skillId);
                return;
            }
            if (GuestStrikes.Controls(mob))
            {
                DropControlledAttack(mob, skillId);
                return;
            }
            if (CueIsHollow(mob, skillId))
            {
                MobSyncTrace.Attacks.Refused.Add();
                SkipCue(mob, skillId);
                return;
            }

            var intent = new ClientMobAttackIntent(skillId, requiresTargetInArea, data, targetUserId, attackDir);
            if (BossSyncHelpers.IsBossMob(mob))
            {
                MarkClientBossSkillCallbackLease(mob);
                // Force boss entity sync when attack starts to ensure projectiles/tentacles are in sync
                if (TryGetMobSyncId(mob, out var mobSyncId))
                    EnqueueHostMobDirtyLocked(mobSyncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
            }
            WithClientNetworkAttackReplayContext(mob, () => ProcessClientMobAttackIntent(mob, intent));
        }

        private static void ProcessClientMobAttackIntent(Mob mob, ClientMobAttackIntent intent)
        {
            if (mob == null || string.IsNullOrWhiteSpace(intent.SkillId))
                return;

            var skillId = intent.SkillId;
            bool trace = MobSyncTrace.Enabled;
            int traceSyncId = 0;
            if (trace)
                _ = TryGetMobSyncId(mob, out traceSyncId);

            // Track the cue even if this replica is culled and skips it. Otherwise the run of an older
            // attack could answer for this one.
            if (skillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
            {
                ForgetMissedTell(mob);
                if (TrackClientOldSkill(mob, skillId[OldSkillPreparePacketPrefix.Length..], OldSkillRun.Step.Prepare))
                    return;
            }
            else if (!skillId.StartsWith('@') && TrackClientOldSkill(mob, skillId, OldSkillRun.Step.Queue))
                return;

            // Never replay remote mob attacks on mobs that are culled locally: contact/skill
            // replays run vanilla combat code on a never-initialized mob (same hazard class as
            // the culled-death .cx fatal). A locally-culled mob is far from the local hero, so
            // the replay is off-screen and its target is out of reach here anyway; position/life
            // still sync via state snapshots.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob))
            {
                MobSyncTrace.Attacks.Culled.Add();
                MissTell(mob, skillId);
                if (trace)
                    MobSyncTrace.LogClientAttackRoute("skipped_culled_" + ResolveClientAttackRouteForTrace(skillId), traceSyncId, skillId);
                return;
            }

            // Never replay teleport-class skills (e.g. Mage360 aggrTeleport). Their vanilla
            // implementation defers post-arrival logic that reads the target's grid coords
            // (.cx) frames after prepare() returns - outside any try/catch we can place - and
            // on replayed copies the target reference is not guaranteed across the wind-up.
            // Confirmed via trace: route=oldSkillPrepare skillId=@oldprep:aggrTeleport logged
            // immediately before the Null access .cx fatal. The teleport's position change
            // still arrives via move snapshots; only the local wind-up VFX is dropped.
            if (skillId.IndexOf("teleport", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                MobSyncTrace.Attacks.Teleport.Add();
                if (trace)
                    MobSyncTrace.LogClientAttackRoute("skipped_teleport_" + ResolveClientAttackRouteForTrace(skillId), traceSyncId, skillId);
                try
                {
                    if (!IsClient(LobbySession.NetRef) || BossPartRoster.IsPart(mob) || BossSyncHelpers.IsBossMob(mob) ||
                        NativeDeathCompleted(mob) || mob.life <= 0 || mob._level == null ||
                        (currentLevel != null && !ReferenceEquals(currentLevel, mob._level)) ||
                        !mob.isOnScreen || !mob.visible || mob.spr == null ||
                        // Another attack only blocks this cue. FirstWarning would record it
                        // and hide the later phases of the same wind-up too.
                        HasLocalQueuedOrChargingSkill(mob) ||
                        !AttackPresentation.FirstWarning(mob, skillId, GetCurrentFrame(mob)))
                        return;
                    var group = GetTopAnimInstance(GetMobAnimManager(mob))?.group ?? mob.spr.groupName;
                    if (!IsTeleportLikeAnimPayload(group?.ToString()))
                        AttackPresentation.Warn(mob._level.fx, GetWorldX(mob), GetWorldY(mob));
                }
                catch (Exception)
                {
                    // A missing FX binding or retired sprite must never fall back to the skill.
                    return;
                }
                return;
            }

            if (mob is dc.en.mob.boss.giant.HandBase hand && IsGiantGridSkill(skillId) && hand.shootGrid == null)
                hand.shootGrid = SelectLocalGrid(hand);
            if (trace)
                MobSyncTrace.LogClientAttackRoute(ResolveClientAttackRouteForTrace(skillId), traceSyncId, skillId);

            if (string.Equals(skillId, ContactAttackPacketSkillId, StringComparison.Ordinal))
            {
                ProcessClientContactAttack(mob, intent);
                return;
            }

            if (skillId.StartsWith(OldSkillExecutePacketPrefix, StringComparison.Ordinal))
            {
                ProcessClientOldSkillExecute(mob, skillId[OldSkillExecutePacketPrefix.Length..], intent);
                return;
            }

            if (skillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
            {
                ProcessClientOldSkillPrepare(mob, skillId[OldSkillPreparePacketPrefix.Length..], intent);
                return;
            }

            if (skillId.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal))
            {
                ProcessClientOldSkillExecute(mob, skillId[OldSkillChargeCompletePacketPrefix.Length..], intent);
                return;
            }

            if (skillId.StartsWith(NewSkillExecutePacketPrefix, StringComparison.Ordinal))
            {
                ProcessClientNewSkillExecute(mob, skillId[NewSkillExecutePacketPrefix.Length..], intent);
                return;
            }

            ProcessClientOldSkillQueue(mob, intent);
        }

        private static string ResolveClientAttackRouteForTrace(string skillId)
        {
            if (string.Equals(skillId, ContactAttackPacketSkillId, StringComparison.Ordinal))
                return "contact";

            if (skillId.StartsWith(OldSkillExecutePacketPrefix, StringComparison.Ordinal))
                return "oldSkillExecute";

            if (skillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
                return "oldSkillPrepare";

            if (skillId.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal))
                return "oldSkillChargeComplete";

            if (skillId.StartsWith(NewSkillExecutePacketPrefix, StringComparison.Ordinal))
                return "newSkillExecute";

            return "oldSkillQueue";
        }

        private static void ProcessClientContactAttack(Mob mob, ClientMobAttackIntent intent)
        {
            TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
            TryWakeMobForForcedSimulation(mob);

            var target = ResolveClientAttackTargetEntity(mob, intent.TargetUserId);
            if (target == null)
                return;

            RegisterClientNetworkAttackExecuted(mob);

            try
            {
                mob.contactAttack(target);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Client contactAttack failed for mob");
            }
        }

        private static void ProcessClientOldSkillExecute(Mob mob, string rawSkillId, ClientMobAttackIntent intent)
        {
            if (string.IsNullOrWhiteSpace(rawSkillId))
                return;

            var normalizedSkillId = rawSkillId.Trim();
            if (string.IsNullOrWhiteSpace(normalizedSkillId))
                return;

            // Context validation: skill bodies read level state directly, and executing one against a detached or mid-transition
            // mob hard-throws inside native code. A Hashlink exception unwinding out of a
            // half-executed skill leaves VM state inconsistent - prime suspect for the stackless
            // 0xCFFFFFFF exits. Never replay into that state.
            if (mob == null || mob.destroyed || mob._level == null ||
                (currentLevel != null && !ReferenceEquals(mob._level, currentLevel)))
                return;

            var replayKey = BuildMobStateTypeSignature(mob) + "|" + normalizedSkillId;
            lock (Sync)
            {
                // Self-healing blocklist: a (boss type, skill) pair that ever threw is never
                // replayed again this session. The anim payload still shows the attack visually;
                // only the crashing native re-execution stops.
                if (s_poisonedOldSkillReplays.Contains(replayKey))
                    return;
            }

            try
            {
                var skillId = normalizedSkillId.AsHaxeString();
                if (!mob.hasOldSkill(skillId))
                    return;

                // The host sends @oldexec for a plain OldSkill only. Its @oldprep has already played it here.
                var oldSkill = mob.getOldSkill(skillId) as OldMobSkill;
                if (oldSkill == null)
                    return;

                if (SettleClientOldSkill(mob, normalizedSkillId))
                {
                    // The attack is already running here. Extend its window as a replayed completion does.
                    RegisterClientNetworkAttackExecuted(mob);
                    return;
                }

                if (TryGetChargingOldSkillId(mob, out var chargingOldSkillId))
                {
                    if (!string.Equals(chargingOldSkillId, normalizedSkillId, StringComparison.Ordinal))
                        return;
                }

                RegisterClientNetworkAttackExecuted(mob);
                TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                TryWakeMobForForcedSimulation(mob);
                if (!TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out _))
                {
                    ReleaseCue(mob);
                    return;
                }

                var outer = AttackPresentation.Silent;
                try
                {
                    if (!TryGetChargingOldSkillId(mob, out _))
                    {
                        AttackPresentation.Silent = Unannounced(mob, normalizedSkillId, oldSkill) ?? outer;
                        ReadyForCue(mob, normalizedSkillId, oldSkill);
                        if (oldSkill is OldMobSkill oldMobSkill && TryExecuteClientOldSkillNativeLike(oldMobSkill, intent.Data))
                        { }
                        else
                        {
                            oldSkill.prepare(intent.Data);
                        }

                        // A zero-charge skill has executed inside prepare.
                        if (SettleClientOldSkill(mob, normalizedSkillId))
                            return;
                    }

                    TryInvokeOldSkillChargeComplete(oldSkill);
                    oldSkill.execute(null);
                    // This run belongs to the cue in hand. It must not answer for the next one.
                    SettleClientOldSkill(mob, normalizedSkillId);
                }
                finally { AttackPresentation.Silent = outer; }
            }
            catch (Exception ex)
            {
                lock (Sync)
                {
                    s_poisonedOldSkillReplays.Add(replayKey);
                }
                Log.Warning(ex, "[MobsSync] Client oldSkill execute failed (replay poisoned for this session): {SkillId}", normalizedSkillId);
            }
        }

        private static readonly HashSet<string> s_poisonedOldSkillReplays = new(StringComparer.Ordinal);

        private static void ProcessClientOldSkillPrepare(Mob mob, string rawSkillId, ClientMobAttackIntent intent)
        {
            if (string.IsNullOrWhiteSpace(rawSkillId))
                return;

            var normalizedSkillId = rawSkillId.Trim();
            if (string.IsNullOrWhiteSpace(normalizedSkillId))
                return;

            try
            {
                if (!TryGetMobOldSkill(mob, normalizedSkillId, out var oldSkill))
                    return;

                RegisterClientNetworkAttackExecuted(mob);
                TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                TryWakeMobForForcedSimulation(mob);
                if (!TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out _))
                {
                    RefuseCue(mob, normalizedSkillId, oldSkill);
                    return;
                }

                ReadyForCue(mob, normalizedSkillId, oldSkill);
                // A zero-charge prepare can execute synchronously under Current.
                // Only a successful preparation may arm a later native callback.
                if ((oldSkill is OldMobSkill oldMobSkill && TryExecuteClientOldSkillNativeLike(oldMobSkill, intent.Data)) ||
                    oldSkill.prepare(intent.Data))
                    AttackPresentation.Remember(mob, oldSkill);
                else
                    RefuseCue(mob, normalizedSkillId, oldSkill);
                // No @oldcc follows for a zero-charge skill, so its run is settled here.
                SettleClientOldSkill(mob, normalizedSkillId);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Client oldSkill prepare failed: {SkillId}", normalizedSkillId);
            }
        }

        private static void ProcessClientNewSkillExecute(Mob mob, string rawSkillId, ClientMobAttackIntent intent)
        {
            if (string.IsNullOrWhiteSpace(rawSkillId))
                return;

            var normalizedSkillId = rawSkillId.Trim();
            if (string.IsNullOrWhiteSpace(normalizedSkillId))
                return;

            try
            {
                if (TryGetChargingNewSkillId(mob, out var chargingNewSkillId))
                {
                    if (!string.Equals(chargingNewSkillId, normalizedSkillId, StringComparison.Ordinal))
                        return;

                    var chargingSkill = mob.getChargingNewSkill() as MobSkill;
                    if (chargingSkill == null)
                        return;

                    RegisterClientNetworkAttackExecuted(mob);
                    TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                    TryWakeMobForForcedSimulation(mob);
                    if (!TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out _))
                    {
                        ReleaseCue(mob);
                        return;
                    }
                    chargingSkill.execute(null);
                    return;
                }

                RegisterClientNetworkAttackExecuted(mob);
                TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                TryWakeMobForForcedSimulation(mob);

                if (!TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out _))
                {
                    ReleaseCue(mob);
                    return;
                }

                var skillId = normalizedSkillId.AsHaxeString();
                var skill = mob.getSkill(skillId) as MobSkill;
                if (skill == null)
                    return;

                skill.prepare(intent.Data);
                skill.execute(null);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Client newSkill execute failed: {SkillId}", normalizedSkillId);
            }
        }

        private static void ProcessClientOldSkillQueue(Mob mob, ClientMobAttackIntent intent)
        {
            try
            {
                if (IsQueuedOrChargingOldSkillId(mob, intent.SkillId))
                    return;

                RegisterClientNetworkAttackExecuted(mob);
                TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                TryWakeMobForForcedSimulation(mob);
                if (!TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out _))
                {
                    RefuseCue(mob, intent.SkillId, null);
                    return;
                }

                var haxeSkillId = intent.SkillId.AsHaxeString();
                if (!mob.hasOldSkill(haxeSkillId))
                    return;

                var oldSkill = mob.getOldSkill(haxeSkillId) as OldMobSkill;
                if (oldSkill == null)
                    return;

                WithClientNetworkQueuedAttackContext(mob, () =>
                {
                    mob.queueAttack(oldSkill, intent.RequiresTargetInArea, intent.Data);
                });
                AttackPresentation.Remember(mob, oldSkill);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Client oldSkill queue failed: {SkillId}", intent.SkillId);
            }
        }

        private static void TryInvokeOldSkillChargeComplete(OldSkill oldSkill)
        {
            if (oldSkill == null)
                return;

            try
            {
                var cb = oldSkill.dynOnChargeComplete;
                if (cb != null)
                {
                    cb.Invoke();
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] OldSkill dynOnChargeComplete invoke failed");
            }
        }

        private static bool TryExecuteClientOldSkillNativeLike(OldMobSkill oldSkill, int? data)
        {
            if (oldSkill == null)
                return false;

            if (TryPrepareClientOldSkillOnOwnerTarget(oldSkill, null, data))
                return true;

            if (!data.HasValue && TryPrepareClientOldSkillOnOwnerTarget(oldSkill, null, null))
                return true;

            if (TryPrepareClientOldSkillOnOwnerTarget(oldSkill, true, data))
                return true;

            return !data.HasValue && TryPrepareClientOldSkillOnOwnerTarget(oldSkill, true, null);
        }

        private static bool TryPrepareClientOldSkillOnOwnerTarget(OldMobSkill oldSkill, bool? useTargetData, int? data)
        {
            try
            {
                return oldSkill.prepareOnOwnerTarget(useTargetData, data);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryGetMobOldSkill(Mob mob, string normalizedSkillId, out OldSkill oldSkill)
        {
            oldSkill = null!;
            if (mob == null || string.IsNullOrWhiteSpace(normalizedSkillId))
                return false;

            try
            {
                var skillId = normalizedSkillId.AsHaxeString();
                if (!mob.hasOldSkill(skillId))
                    return false;

                oldSkill = mob.getOldSkill(skillId) as OldSkill;
                return oldSkill != null;
            }
            catch
            {
                oldSkill = null!;
                return false;
            }
        }

        private static bool IsQueuedOrChargingOldSkillId(Mob mob, string expectedSkillId)
        {
            if (mob == null || string.IsNullOrWhiteSpace(expectedSkillId))
                return false;

            if (IsQueuedOldSkillId(mob, expectedSkillId))
                return true;

            if (TryGetChargingOldSkillId(mob, out var chargingOldSkillId) &&
                string.Equals(chargingOldSkillId, expectedSkillId, StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }

        private static bool IsQueuedOldSkillId(Mob mob, string expectedSkillId)
        {
            if (mob == null || string.IsNullOrWhiteSpace(expectedSkillId))
                return false;

            if (!TryGetQueuedOldSkillId(mob, out var queuedOldSkillId))
                return false;

            return string.Equals(queuedOldSkillId, expectedSkillId, StringComparison.Ordinal);
        }

        private static bool TryGetQueuedOldSkillId(Mob mob, out string skillId)
        {
            skillId = string.Empty;
            if (mob == null)
                return false;

            try
            {
                var queued = mob.queuedOldSkill;
                var queuedSkill = queued?.a;
                skillId = queuedSkill?.id?.ToString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(skillId);
            }
            catch
            {
                skillId = string.Empty;
                return false;
            }
        }

        private static bool TryGetChargingOldSkillId(Mob mob, out string skillId)
        {
            skillId = string.Empty;
            if (mob == null)
                return false;

            try
            {
                var chargingOldSkill = mob.getChargingOldSkill() as OldSkill;
                skillId = chargingOldSkill?.id?.ToString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(skillId);
            }
            catch
            {
                skillId = string.Empty;
                return false;
            }
        }

        private static bool TryGetChargingNewSkillId(Mob mob, out string skillId)
        {
            skillId = string.Empty;
            if (mob == null)
                return false;

            try
            {
                var chargingNewSkill = mob.getChargingNewSkill();
                skillId = chargingNewSkill?.id?.ToString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(skillId);
            }
            catch
            {
                skillId = string.Empty;
                return false;
            }
        }

        // Returns true when the attack of this step has already run or started here. Do not start it again.
        private static bool TrackClientOldSkill(Mob mob, string skillId, OldSkillRun.Step step)
        {
            if (mob == null || string.IsNullOrWhiteSpace(skillId) || !TryGetMobSyncId(mob, out var syncId))
                return false;

            skillId = skillId.Trim();
            var now = GetCurrentFrame(mob);
            lock (Sync)
            {
                // The skill can name its owner through another proxy of the tracked mob.
                if (IdToMob.TryGetValue(syncId, out var tracked) && tracked != null)
                    mob = tracked;

                if (!clientQueuedOldSkillMarkers.TryGetValue(mob, out var skills))
                {
                    if (step is OldSkillRun.Step.Dequeue or OldSkillRun.Step.Complete)
                        return false;
                    clientQueuedOldSkillMarkers[mob] = skills = new(StringComparer.Ordinal);
                }

                if (!skills.TryGetValue(skillId, out var run) || run.SyncId != syncId || run.Generation != s_levelIdentityToken)
                    run = new OldSkillRun { SyncId = syncId, Generation = s_levelIdentityToken, Frame = double.NaN };

                var covered = run.Advance(step, now);
                skills[skillId] = run;
                return covered;
            }
        }

        // Closes the attack in hand. Returns true if the skill has already run for it.
        private static bool SettleClientOldSkill(Mob mob, string skillId) =>
            TrackClientOldSkill(mob, skillId, OldSkillRun.Step.Complete);

        private static bool TryGetCurrentClientAttackTarget(Mob mob, out Entity target)
        {
            target = null!;
            if (mob == null)
                return false;

            try
            {
                var attackTarget = mob.aTarget;
                if (attackTarget != null && IsPreservablePlayerCombatTargetForMob(mob, attackTarget))
                {
                    target = attackTarget;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryGetCurrentClientNemesisTarget(Mob mob, out Entity target)
        {
            target = null!;
            if (mob == null)
                return false;

            try
            {
                var nemesisTarget = mob.nemesisTarget;
                if (nemesisTarget != null && IsPreservablePlayerCombatTargetForMob(mob, nemesisTarget))
                {
                    target = nemesisTarget;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryResolveClientExecuteTargetEntity(Mob mob, int targetUserId, out Entity target)
        {
            target = null!;
            if (mob == null || !IsMobHostileToPlayers(mob))
                return false;

            // #29186 moves the local hero and never aims. Its named target can have
            // gone down in flight. Do not lose the room change to the attack guard.
            if (mob is dc.en.mob.boss.Collector && AttackPresentation.Current.Cue.SkillId == CollectorRooms.Prepare)
            {
                if (TryResolveClientDirectPlayerCombatTarget(mob, targetUserId, out target)) return true;
                target = ResolveClosestLivingHostCombatTarget(mob, double.PositiveInfinity)!;
                return target != null;
            }
            if (targetUserId > 0)
                return TryResolveClientDirectPlayerCombatTarget(mob, targetUserId, out target);
            if (TryGetCurrentClientAttackTarget(mob, out target))
                return true;
            if (TryGetCurrentClientNemesisTarget(mob, out target))
                return true;

            var detected = ResolveDetectedClientTargetEntity(mob);
            if (detected != null)
            {
                target = detected;
                return true;
            }

            return false;
        }

        private static void TrySetClientMobAttackTarget(Mob mob, int targetUserId, int attackDir, bool forceRetarget = false)
        {
            Entity? target = null;

            lock (Sync)
            {
                if (!forceRetarget &&
                    clientCachedAttackTargetByMob.TryGetValue(mob, out var cached) &&
                    cached != null &&
                    IsPreservablePlayerCombatTargetForMob(mob, cached))
                {
                    target = cached;
                }
            }

            if (target == null)
            {
                target = ResolveClientAttackTargetEntity(mob, targetUserId);

                // Only fall back to "whoever is nearby" when the host named NO target. If the host
                // did name one and we cannot resolve it locally, substituting the local player
                // re-aims an attack that was swung at someone else. That is why dodging behind a
                // boss still connected: the host's boss struck forward at the other player, the
                // replica retargeted the local hero standing behind it, and vanilla attack
                // resolution hit them.
                if (target == null && targetUserId <= 0 && IsMobHostileToPlayers(mob))
                    target = ResolveDetectedClientTargetEntity(mob);

                if (target == null)
                {
                    // Keep the authoritative facing so the swing still looks right, but leave the
                    // replica's attack target alone.
                    try
                    {
                        var hostDir = NormalizeDir(attackDir);
                        if (hostDir != 0)
                            mob.dir = hostDir;
                    }
                    catch
                    {
                    }

                    return;
                }

                lock (Sync)
                {
                    clientCachedAttackTargetByMob[mob] = target;
                }
            }

            var normalizedAttackDir = NormalizeDir(attackDir);
            if (!forceRetarget)
            {
                try
                {
                    if (targetUserId <= 0)
                    {
                        if (mob.aTarget != null && IsPreservablePlayerCombatTargetForMob(mob, mob.aTarget))
                        {
                            if (normalizedAttackDir != 0)
                                mob.dir = normalizedAttackDir;
                            return;
                        }

                        if (mob.nemesisTarget != null && IsPreservablePlayerCombatTargetForMob(mob, mob.nemesisTarget))
                        {
                            if (normalizedAttackDir != 0)
                                mob.dir = normalizedAttackDir;
                            return;
                        }
                    }
                    else
                    {
                        if (ReferenceEquals(mob.aTarget, target) || ReferenceEquals(mob.nemesisTarget, target))
                        {
                            if (normalizedAttackDir != 0)
                                mob.dir = normalizedAttackDir;
                            return;
                        }
                    }
                }
                catch
                {
                }
            }

            TrySetMobAttackTargetsExact(mob, target, attackDir, forceAttackDir: true);
        }

        private static Entity? ResolveClientAttackTargetEntity(Mob mob, int targetUserId)
            => TryResolveClientExecuteTargetEntity(mob, targetUserId, out var target) ? target : null;

        private static bool TryResolveClientDirectPlayerCombatTarget(Mob mob, int targetUserId, out Entity target)
        {
            target = null!;
            if (mob == null || targetUserId <= 0 || !IsMobHostileToPlayers(mob))
                return false;

            var net = LobbySession.NetRef;
            var localId = net?.id ?? 0;
            if (localId <= 0)
                return false;

            if (targetUserId == localId)
            {
                var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                if (localHero != null && IsPreservablePlayerCombatTargetForMob(mob, localHero))
                {
                    target = localHero;
                    return true;
                }

                return false;
            }

            if (!ModEntry.TryGetClientIndex(localId, targetUserId, out var index))
                return false;

            var client = ModEntry.clients[index];
            if (client == null || !IsPreservablePlayerCombatTargetForMob(mob, client))
                return false;

            target = client;
            return true;
        }

        private static Entity? ResolveDetectedClientTargetEntity(Mob mob)
        {
            if (mob == null)
                return null;
            if (!IsMobHostileToPlayers(mob))
                return null;

            s_clientDetectedTargetsScratch.Clear();
            var hero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (hero != null)
                s_clientDetectedTargetsScratch.Add(hero);

            for (int i = 0; i < ModEntry.clients.Length; i++)
            {
                var client = ModEntry.clients[i];
                if (client != null)
                    s_clientDetectedTargetsScratch.Add(client);
            }

            Entity? best = null;
            var bestDistSq = double.MaxValue;
            var mx = GetWorldX(mob);
            var my = GetWorldY(mob);

            for (int i = 0; i < s_clientDetectedTargetsScratch.Count; i++)
            {
                var candidate = s_clientDetectedTargetsScratch[i];
                if (candidate == null || ReferenceEquals(candidate, mob))
                    continue;
                if (!IsAcquirablePlayerCombatTargetForMob(mob, candidate, requireDetectArea: true))
                    continue;

                var dx = GetWorldX(candidate) - mx;
                var dy = GetWorldY(candidate) - my;
                var distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    best = candidate;
                }
            }

            s_clientDetectedTargetsScratch.Clear();
            return best;
        }

        private static bool HasLocalQueuedOrChargingSkill(Mob mob)
        {
            if (mob == null)
                return false;

            try
            {
                if (mob.queuedSkill != null)
                    return true;
            }
            catch
            {
            }

            try
            {
                if (mob.queuedOldSkill?.a != null)
                    return true;
            }
            catch
            {
            }

            return TryGetChargingOldSkillId(mob, out _) || TryGetChargingNewSkillId(mob, out _);
        }

        private static void RegisterClientNetworkAttackExecuted(Mob mob)
        {
            MarkClientNetworkAttackActive(mob);
        }

        // The Giant's Eye owns the lethal hit. Breaking a hand is a repeatable native phase.
        // Rune carriers are native elites, including the late shrine actor awaiting its host ID.
        private static bool OwnsStoryDeath(Mob mob) => mob is dc.en.mob.AmazonBase servant ? servant.inBossRoom() :
            mob is dc.en.mob.boss.giant.Eye ||
            (mob is not dc.en.mob.boss.giant.HandBase && (mob.elite || BossSyncHelpers.IsBossMob(mob)));

        private static bool ShouldReplayIncomingHitWithoutLifeDelta(Mob mob)
        {
            if (mob == null)
                return false;

            var typeId = GetMobTypeIdSafe(mob);
            if (string.Equals(typeId, "mushroom", StringComparison.OrdinalIgnoreCase))
                return true;

            var runtimeClass = GetMobRuntimeClassKeySafe(mob);
            return string.Equals(runtimeClass, "Mushroom", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when this mob is culled on THIS machine (far from the local hero, vanilla is not
        /// simulating it). Client-side, such mobs must not be pushed into vanilla simulation:
        /// their behavior state was never proximity-initialized, and forcing them awake makes vanilla
        /// update null-deref a few frames later (Null access .cx while fighting far from the
        /// host). Returns false on any read failure so callers fall back to existing behavior.
        /// </summary>
        private static bool IsMobCulledLocally(Mob mob)
        {
            if (mob == null)
                return false;

            try
            {
                return mob.isOutOfGame && !mob.isOnScreen;
            }
            catch
            {
                return false;
            }
        }

        // The host's native replay of one guest strike. s_peerHit holds its sender and its terms. Part 24 patches this
        // method by its name and signature.
        internal static void TryReplayIncomingSpecialHitReaction(Mob mob, double damageHint = 1.0)
        {
            if (mob == null || !IsHost(LobbySession.NetRef))
                return;

            suppressMobHitSendDepth++;
            try
            {
                if (HostStrikes.Prepare(PeerSourceFor(mob), damageHint, s_peerHit.Terms) is { } attack)
                    AttackUtils.Class.hit(attack, mob);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Special incoming mob hit replay failed");
            }
            finally
            {
                suppressMobHitSendDepth--;
            }
        }

        private static void TryWakeMobForForcedSimulation(Mob mob)
        {
            if (mob == null)
                return;

            // The wake is required on the authoritative HOST (it must simulate mobs that remote
            // players are fighting). On clients it only served cosmetic hit/death replays; waking
            // a locally culled mob there runs vanilla behavior logic on uninitialized state and crashes.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob))
                return;

            PromoteMobToSyncVisibleState(mob);
        }

        private static bool ShouldSendHostContactPacket(Mob mob, Entity? target)
        {
            if (mob == null)
                return false;

            var userId = ResolveHostTargetUserId(target ?? ResolveCurrentHostPlayerCombatTarget(mob), LobbySession.NetRef?.id ?? 0);
            if (userId <= 0)
                return false;

            lock (Sync)
            {
                if (hostLastSentContactTargetUserIdByMob.TryGetValue(mob, out var lastTargetUserId) &&
                    lastTargetUserId == userId)
                    return false;

                hostLastSentContactTargetUserIdByMob[mob] = userId;
                return true;
            }
        }

        internal static Mob? ResolveMobFromHitLocked(NetNode.MobHit hit)
        {
            var registryMob = ResolveMobBySyncIdLocked(hit.MobIndex);
            var typeMatchesRegistry = MobHitRegistryTypeMatchesLocked(registryMob, hit);

            if (registryMob != null && typeMatchesRegistry)
            {
                if (!MobHitRegistryStillTrustworthyLocked(registryMob, hit))
                {
                    MobSyncTrace.LogIncomingMappingMismatch(
                        "hit",
                        hit.MobIndex,
                        hit.Type ?? string.Empty,
                        BuildMobStateTypeSignature(registryMob),
                        "position_mismatch");
                    // The host DOES own this identity, so the client is not hitting a ghost - the
                    // two simulations have drifted apart far enough that the position no longer
                    // corroborates. Dropping and saying nothing left the client hitting a mob that
                    // could never take damage. Force an authoritative keyframe so the client snaps
                    // back onto the host's position and the NEXT hit corroborates.
                    RequestAuthoritativeHitReconcileLocked(registryMob, hit.MobIndex, "position_mismatch");
                    return null;
                }

                return registryMob;
            }

            // A type-signature disagreement on a sync id the host still owns is NOT proof that the
            // client is hitting the wrong thing. The sync id is the authoritative identity; the type
            // string is only a bind hint, and it legitimately changes under the host's feet when an
            // elite transforms, a boss swaps in a phase proxy, or a mob is replaced in place. Vetoing
            // the damage there produced exactly the reported symptom: an enemy the client can hit
            // forever and never kill, with the host seeing full HP.
            //
            // Position is what actually disambiguates, so require that instead and let the host's
            // native damage path decide the rest.
            if (registryMob != null && MobHitRegistryStillTrustworthyLocked(registryMob, hit))
            {
                MobSyncTrace.LogFallbackMatchResolved(
                    "hit_type_mismatch_accepted_by_position",
                    hit.MobIndex,
                    hit.Type ?? string.Empty,
                    hit.X,
                    hit.Y,
                    candidateCount: 1,
                    rebound: false);
                // The client's bind hint is stale; a fresh authoritative state carries the new
                // signature so later packets stop mismatching.
                RequestAuthoritativeHitReconcileLocked(registryMob, hit.MobIndex, "type_mismatch_accepted");
                return registryMob;
            }

            var missReason = registryMob == null ? "missing_sync_id" : "type_mismatch";
            s_diagHitResolveFails++;
            MobSyncTrace.LogHitResolveFail(hit.MobIndex, missReason);
            MobSyncTrace.LogIncomingMappingMismatch(
                "hit",
                hit.MobIndex,
                hit.Type ?? string.Empty,
                registryMob != null ? BuildMobStateTypeSignature(registryMob) : string.Empty,
                missReason);

            // Host-side recovery: if the sync-id dictionary was pruned but the actual mob is
            // still alive in the current level, rebind by type + nearby position. This keeps
            // client kills authoritative without reviving a host-only ghost mob later.
            if (registryMob == null &&
                TryResolveHostMissingHitMobLocked(hit, out var fallbackMob, out var candidateCount) &&
                fallbackMob != null)
            {
                TryRebindTrackedMobSyncIdLocked(fallbackMob, hit.MobIndex);
                MobSyncTrace.LogFallbackMatchResolved(
                    "hit_missing_sync_id",
                    hit.MobIndex,
                    hit.Type ?? string.Empty,
                    hit.X,
                    hit.Y,
                    candidateCount,
                    rebound: true);
                return fallbackMob;
            }

            // Only unresolved missing_sync_id feeds the ghost despawn echo: the host tracks NO mob
            // and cannot find a live local candidate, so the client's same-generation mob at this
            // syncId can only be stale. (type_mismatch means the host DOES have a mob there —
            // echoing a death then could kill a legitimate mob.)
            if (registryMob == null)
            {
                // A dormant client tombstone means the host still owns this sync id and is pushing
                // hits for it. Recreate the replica from the hit's own identity instead of letting
                // missing_sync_id silently drop the damage forever.
                if (TryRecoverTombstonedSyncIdLocked(
                        hit.MobIndex,
                        hit.Type,
                        hit.X,
                        hit.Y,
                        out var tombstoneHitMob) &&
                    tombstoneHitMob != null)
                {
                    // The replica is bound to the sync id, so the incoming hit now resolves to it.
                    return tombstoneHitMob;
                }

                // The id is tombstoned (recovery still cooling down or creation pending). It is NOT
                // a ghost the host has abandoned — skip the death echo or the client would spook
                // itself into despawning the very mob the host is still fighting.
                if (HasClientMobTombstoneLocked(hit.MobIndex))
                    return null;

                RecordGhostHitMissLocked(hit);
            }
            else
                RequestAuthoritativeHitReconcileLocked(registryMob, hit.MobIndex, "type_and_position_mismatch");

            return null;
        }

        /// <summary>
        /// Host side: a client reported damage against a sync id we own but could not corroborate.
        /// Republish that mob's authoritative state so the client's mapping (position, type
        /// signature, HP) is repaired and its next hit resolves.
        /// </summary>
        /// <remarks>
        /// This is the missing half of the ghost-despawn echo. That echo covers "the host has
        /// nothing at this id, kill the client's ghost"; this covers "the host DOES have something,
        /// but the client's picture of it is stale". Without it, an unresolvable hit was a pure
        /// dead end and the mismatch persisted for the lifetime of the mob, which is what turns a
        /// transient desync into a permanently unkillable enemy. Rate-limited per sync id so a
        /// client spamming hits on a genuinely wrong id cannot amplify into a packet storm.
        /// </remarks>
        private static void RequestAuthoritativeHitReconcileLocked(Mob? mob, int syncId, string reason)
        {
            if (mob == null || syncId < 0)
                return;
            if (!IsHost(LobbySession.NetRef))
                return;

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var minTicks = (long)(System.Diagnostics.Stopwatch.Frequency * HitReconcileMinIntervalSeconds);
            if (s_lastHitReconcileTicksBySyncId.TryGetValue(syncId, out var last) &&
                last != 0 &&
                now - last < minTicks)
            {
                return;
            }

            s_lastHitReconcileTicksBySyncId[syncId] = now;
            EnqueueHostMobDirtyLocked(syncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
            Log.Information(
                "[MobSync] host hit reconcile syncId={SyncId} reason={Reason}: republishing authoritative state",
                syncId,
                reason);
        }

        private static bool TryResolveHostMissingHitMobLocked(NetNode.MobHit hit, out Mob? uniqueMob, out int candidateCount)
        {
            uniqueMob = null;
            candidateCount = 0;

            if (!IsHost(LobbySession.NetRef))
                return false;
            // Fence retired/sentinel ids. Rebinding onto 0 (or an id the host never issued) is what
            // reintroduced Spinner/Worm/Hurler ownership under syncId=0 on PrisonCourtyard.
            if (hit.MobIndex <= 0 || hit.MobIndex >= nextRuntimeSyncId)
                return false;
            if (string.IsNullOrWhiteSpace(hit.Type) || IsEncounterPart(hit.Type))
                return false;
            if (!double.IsFinite(hit.X) || !double.IsFinite(hit.Y))
                return false;

            var level = currentLevel;
            var entities = level?.entities;
            if (entities == null || entities.length <= 0)
                return false;

            var maxDistanceSq = MobHitMissingSyncIdRebindDistancePx * MobHitMissingSyncIdRebindDistancePx;
            var bestDistanceSq = double.MaxValue;
            var secondBestDistanceSq = double.MaxValue;
            var bestCellExact = false;
            var secondBestCellExact = false;
            Mob? bestMob = null;
            QuantizeWorldPositionToCells(hit.X, hit.Y, out var hitCx, out var hitCy);

            for (int i = 0; i < entities.length; i++)
            {
                if (entities.getDyn(i) is not Mob mob)
                    continue;
                if (!IsStateRebindCandidateLocked(mob))
                    continue;
                if (!DoesMobMatchStateType(mob, hit.Type))
                    continue;

                // Do not steal a HEALTHY sync id bound to another living mob: that is a host
                // wrapper duplicate of this enemy, still alive under its own id. This fallback
                // only reclaims mobs that are alive locally but lost/unbound in the host registry —
                // including a mob whose reverse mapping points at an id with no (or a stale)
                // forward entry, which is orphaned garbage and safe to rebind.
                if (MobToId.TryGetValue(mob, out var existingSyncId) && existingSyncId != hit.MobIndex)
                {
                    if (IdToMob.TryGetValue(existingSyncId, out var forwardMob) &&
                        ReferenceEquals(forwardMob, mob))
                        continue;
                }

                double dx;
                double dy;
                try
                {
                    dx = GetWorldX(mob) - hit.X;
                    dy = GetWorldY(mob) - hit.Y;
                }
                catch
                {
                    continue;
                }

                if (!double.IsFinite(dx) || !double.IsFinite(dy))
                    continue;

                var distanceSq = dx * dx + dy * dy;
                if (distanceSq > maxDistanceSq)
                    continue;

                GetMobWorldCells(mob, out var mobCx, out var mobCy);
                var cellExact = mobCx == hitCx && mobCy == hitCy;

                candidateCount++;
                var prefer = bestMob == null ||
                             (cellExact && !bestCellExact) ||
                             (cellExact == bestCellExact && distanceSq < bestDistanceSq);
                if (prefer)
                {
                    if (bestMob != null)
                    {
                        secondBestDistanceSq = bestDistanceSq;
                        secondBestCellExact = bestCellExact;
                    }
                    bestDistanceSq = distanceSq;
                    bestCellExact = cellExact;
                    bestMob = mob;
                }
                else if (cellExact == bestCellExact && distanceSq < secondBestDistanceSq)
                {
                    secondBestDistanceSq = distanceSq;
                    secondBestCellExact = cellExact;
                }
            }

            if (bestMob == null || candidateCount <= 0)
                return false;

            if (candidateCount > 1 &&
                secondBestDistanceSq < double.MaxValue &&
                secondBestCellExact == bestCellExact &&
                System.Math.Sqrt(secondBestDistanceSq) - System.Math.Sqrt(bestDistanceSq) < MobFallbackMinimumScoreGap)
            {
                lock (Sync)
                {
                    var currentFrame = (int)GetCurrentFrame(null);
                    if (currentFrame - s_lastAmbiguousFallbackLogFrame >= AmbiguousFallbackLogCooldownFrames)
                    {
                        MobSyncTrace.LogAmbiguousMatchRejected(
                            "hit_missing_sync_id",
                            hit.MobIndex,
                            hit.Type ?? string.Empty,
                            hit.X,
                            hit.Y,
                            candidateCount);
                        s_lastAmbiguousFallbackLogFrame = currentFrame;
                    }
                }
                return false;
            }

            uniqueMob = bestMob;
            return true;
        }

        /// <summary>
        /// Called under <c>Sync</c>. Counts missing_sync_id hits per syncId; once the same syncId
        /// has missed at least <see cref="GhostHitMissMinCount"/> times spanning at least
        /// <see cref="GhostHitMissMinSeconds"/>, queues a life=0 state echo (rate-limited per
        /// syncId). Late hits on freshly killed mobs produce only 1-2 misses and never trigger.
        /// </summary>
        internal static void RecordGhostHitMissLocked(NetNode.MobHit hit)
        {
            // Never ghost-echo NetId 0 / negative: 0 is reserved and re-echoing it is what
            // re-seeded the courtyard syncId=0 type thrash after the real owner was gone.
            if (hit.MobIndex <= 0)
                return;

            if (s_ghostHitMissGeneration != hit.Generation)
            {
                s_ghostHitMissBySyncId.Clear();
                s_ghostHitMissGeneration = hit.Generation;
            }

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!s_ghostHitMissBySyncId.TryGetValue(hit.MobIndex, out var record))
            {
                record = new GhostHitMissRecord { FirstMissTicks = now };
                s_ghostHitMissBySyncId[hit.MobIndex] = record;
            }

            record.Count++;
            if (record.Count < GhostHitMissMinCount)
                return;
            if (now - record.FirstMissTicks < (long)(System.Diagnostics.Stopwatch.Frequency * GhostHitMissMinSeconds))
                return;
            if (record.LastEchoTicks != 0 &&
                now - record.LastEchoTicks < (long)(System.Diagnostics.Stopwatch.Frequency * GhostHitEchoMinIntervalSeconds))
                return;

            record.LastEchoTicks = now;
            s_ghostDespawnEchoScratch.Add(new NetNode.MobStateSnapshot(
                hit.MobIndex,
                hit.X,
                hit.Y,
                0,
                0,
                0,
                string.Empty,
                hit.Type ?? string.Empty,
                string.Empty,
                hit.Generation));
        }

        /// <summary>
        /// Sends queued ghost despawn echoes. Host only; discards silently on client role.
        /// </summary>
        private static void FlushGhostDespawnEchoes(NetNode? net, bool isHost)
        {
            List<NetNode.MobStateSnapshot>? toSend = null;
            lock (Sync)
            {
                if (s_ghostDespawnEchoScratch.Count == 0)
                    return;

                if (!isHost || net == null || !net.IsAlive)
                {
                    s_ghostDespawnEchoScratch.Clear();
                    return;
                }

                toSend = new List<NetNode.MobStateSnapshot>(s_ghostDespawnEchoScratch);
                s_ghostDespawnEchoScratch.Clear();
            }

            for (int i = 0; i < toSend.Count; i++)
            {
                Log.Warning(
                    "[MobSync] ghost mob despawn echo syncId={SyncId} type={Type}",
                    toSend[i].Index,
                    toSend[i].Type);
            }

            try
            {
                using var source = new MobCounters.Tag(MobCounters.Source.Tombstone);
                var budget = new StateBatchBudget();
                var start = 0;
                for (int i = 0; i < toSend.Count; i++)
                {
                    if (!budget.StartNextBatch(toSend[i])) continue;
                    net!.SendMobStates(toSend.GetRange(start, i - start));
                    start = i;
                }
                net!.SendMobStates(start == 0 ? toSend : toSend.GetRange(start, toSend.Count - start));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Ghost despawn echo send failed");
            }
        }

        private static bool MobHitRegistryTypeMatchesLocked(Mob? registryMob, NetNode.MobHit hit)
        {
            if (registryMob == null)
                return false;
            if (string.IsNullOrWhiteSpace(hit.Type))
                return true;
            return DoesMobMatchStateType(registryMob, hit.Type);
        }

        private static bool MobHitQuantizedPositionCloseEnoughLocked(Mob mob, NetNode.MobHit hit)
        {
            QuantizeWorldPositionToCells(hit.X, hit.Y, out var hx, out var hy);
            GetMobWorldCells(mob, out var mx, out var my);
            return mx == hx && my == hy;
        }

        private static bool MobHitQuantizedFallbackPositionMatchesLocked(Mob mob, NetNode.MobHit hit)
        {
            if (mob == null)
                return false;

            QuantizeWorldPositionToCells(hit.X, hit.Y, out var hx, out var hy);
            GetMobWorldCells(mob, out var mx, out var my);

            var grounded = true;
            try
            {
                grounded = mob.hasGravity;
            }
            catch
            {
            }

            return grounded ? mx == hx : (mx == hx && my == hy);
        }

        private static bool MobHitRegistryStillTrustworthyLocked(Mob mob, NetNode.MobHit hit)
        {
            if (mob == null)
                return false;

            if (MobHitQuantizedPositionCloseEnoughLocked(mob, hit) ||
                MobHitQuantizedFallbackPositionMatchesLocked(mob, hit))
                return true;

            // Old code required exact quantized coordinates for client damage reports. That caused
            // valid hits to be rejected as position_mismatch once the same mob drifted even slightly
            // between host/client. If the sync id and type already match, accept the hit within a
            // generous same-room distance and let the normal host mob-state packets correct the drift.
            try
            {
                var dx = GetWorldX(mob) - hit.X;
                var dy = GetWorldY(mob) - hit.Y;
                if (double.IsFinite(dx) && double.IsFinite(dy))
                    return (dx * dx + dy * dy) <= (MobHitTrustedSyncIdDistancePx * MobHitTrustedSyncIdDistancePx);
            }
            catch
            {
            }

            return false;
        }

        private static Mob? ResolveMobFromDieLocked(NetNode.MobDie die)
        {
            lock (Sync)
            {
                var mapped = ResolveMobBySyncIdLocked(die.MobIndex);
                if (mapped != null)
                {
                    if (string.IsNullOrWhiteSpace(die.Type) ||
                        DoesMobMatchStateType(mapped, die.Type) ||
                        (BossSyncHelpers.IsBossMob(mapped) && DoesBossMatchAuthoritativeType(mapped, die.Type)))
                    {
                        return mapped;
                    }

                    // MOBDIE is keyed by the host-owned NetId. An elite may have changed its
                    // native wrapper/type signature before the death packet arrives, and an
                    // elite teleport makes position corroboration unreliable. The mapping has
                    // already passed generation/level validation in ResolveMobBySyncIdLocked;
                    // preserve it and finish vanilla onDie instead of stranding the replica at
                    // zero HP.
                    if (IsStateRebindCandidateLocked(mapped) &&
                        MappingOwnsSyncIdLocked(mapped, die.MobIndex))
                    {
                        MobSyncTrace.LogFallbackMatchResolved(
                            "death_type_mismatch_accepted_by_authoritative_id",
                            die.MobIndex,
                            die.Type,
                            die.X,
                            die.Y,
                            candidateCount: 1,
                            rebound: false);
                        return mapped;
                    }

                    InvalidateTrackedSyncCacheLocked(die.MobIndex, "death_type_mismatch");
                    MobSyncTrace.LogIncomingMappingMismatch(
                        "death",
                        die.MobIndex,
                        die.Type,
                        BuildMobStateTypeSignature(mapped),
                        "type_mismatch");
                }

                // An untyped legacy MOBDIE packet must never let an
                // unrelated missing normal-mob death fall through and select the only boss.
                if (string.IsNullOrWhiteSpace(die.Type) || IsEncounterPart(die.Type))
                    return null;

                // MOBEVENT deaths carry the host type signature.  This is the last-resort path for
                // a boss whose native phase rebuilt the local wrapper between its final HP state
                // and death packet.  Require one unique compatible boss; never guess among Boss
                // Rush encounters.
                Mob? uniqueBoss = null;
                var candidateCount = 0;
                for (var i = 0; i < trackedMobs.Count; i++)
                {
                    var candidate = trackedMobs[i];
                    if (candidate == null || !IsStateRebindCandidateLocked(candidate) ||
                        !BossSyncHelpers.IsBossMob(candidate) ||
                        !DoesBossMatchAuthoritativeType(candidate, die.Type) ||
                        UnresolvedBossDie.ClaimedLocked(candidate, die.MobIndex))
                    {
                        continue;
                    }

                    candidateCount++;
                    uniqueBoss = candidate;
                    if (candidateCount > 1)
                        return null;
                }

                if (uniqueBoss == null)
                    return null;

                return UnresolvedBossDie.BindLocked(uniqueBoss, die.MobIndex);
            }
        }

        private static Mob? ResolveMobBySyncIdLocked(int mobIndex)
        {
            var mob = ResolveTrackedMobBySyncIdLocked(mobIndex);
            if (mob == null || !IsSyncMob(mob))
            {
                if (mob == null)
                    LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "tracked_null");
                else
                    LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "not_sync_mob");
                return null;
            }

            try
            {
                if (mob.destroyed || mob._level == null)
                {
                    s_trackedMobValidationPending = true;
                    LogFocusSyncLifecycleLocked(
                        mobIndex,
                        "HIT_RESOLVE",
                        mob.destroyed ? "mapped_but_destroyed" : "mapped_but_level_null");
                    return null;
                }

                if (!DoesLevelMatchCurrentIdentityLocked(mob._level))
                {
                    s_trackedMobValidationPending = true;
                    LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "mapped_but_level_mismatch");
                    return null;
                }
            }
            catch
            {
                s_trackedMobValidationPending = true;
                LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "mapped_but_threw");
                return null;
            }

            return mob;
        }

        private static bool IsKnownRemoteHitSenderOnHost(NetNode? net, int senderId)
        {
            if (!IsHost(net))
                return true;

            var localId = net?.id ?? 0;
            if (senderId <= 0 || senderId == localId)
                return false;

            if (!ModEntry.TryGetClientIndex(localId, senderId, out var index))
                return false;

            if (index < 0 || index >= ModEntry.clientIds.Length)
                return false;

            return ModEntry.clientIds[index] == senderId;
        }

        private static bool TryGetMobLifeAndMaxSafe(Mob mob, out int life, out int maxLife)
        {
            life = 0;
            maxLife = 1;
            if (mob == null)
                return false;

            try
            {
                life = mob.life;
                maxLife = System.Math.Max(1, mob.maxLife);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static int GetMobLifeOrFallback(Mob mob, int fallback)
        {
            if (mob == null)
                return fallback;

            try
            {
                return mob.life < 0 ? 0 : mob.life;
            }
            catch
            {
                return fallback;
            }
        }

        /// <summary>Scale mob HP for multiplayer: +0.5 per player for regular mobs, +2 per player for bosses.</summary>
        private static void ScaleMobHpForMultiplayer(Mob mob)
        {
            BossHpScaling.ScaleForMultiplayer(mob);
        }
    }
}
