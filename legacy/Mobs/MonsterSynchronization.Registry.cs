using System;
using System.Collections.Generic;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // Game-thread snapshot. The registration maps and observed signatures
    // live under Sync. Position reads and row construction need no long lock.
    internal static class RegistryBatch
    {
        internal static readonly List<(Mob Actor, int Id, string? Type)> Snapshot = new();
        internal static bool Rearmed, PartChanged;
    }

    /// <summary>
    /// Host-owned NetId registry. Native game entity ids and client entity-list indexes are never
    /// identities. The host assigns monotonic NetIds per level generation; clients only bind local
    /// <see cref="Mob"/> references to those NetIds via MOBREG or a one-shot type+spawn state bind.
    /// </summary>
    public partial class MobsSynchronization
    {
        /// <summary>One-shot bind radius for unbound locals matching a host registry/state entry.</summary>
        private const double ClientRegistryBindMaxDistancePx = 24.0 * 8.0;

        private static readonly List<NetNode.MobRegistryEntry> s_mobRegistryScratch = new();
        private static int s_lastHostMobRegistryToken;
        private static double s_lastHostMobRegistrySendFrame = -99999.0;
        private static int s_hostMobRegistryResendsRemaining;

        private static bool IsHostAuthorityForNetIds() =>
            LobbySession.NetRef?.IsHost == true;

        /// <summary>
        /// Host assigns NetIds in walk order (assignment order only). Clients track unbound mobs
        /// and wait for MOBREG / state packets вЂ” they never invent NetIds from list index.
        /// </summary>
        internal static void AssignHostNetIdsForRebuildLocked(IReadOnlyList<Mob> candidateTrackedMobs)
        {
            // Continue the session-monotonic allocator instead of restarting at 0. See the note in
            // ResetMobTrackingStateLocked: an id must never be reused for a different enemy, because
            // a same-level rebuild produces an identical wire generation and cannot fence the reuse.
            for (var i = 0; i < candidateTrackedMobs.Count; i++)
            {
                var mob = candidateTrackedMobs[i];
                if (mob == null)
                    continue;

                trackedMobs.Add(mob);
                trackedMobIndices[mob] = trackedMobs.Count - 1;

                if (!IsHostAuthorityForNetIds())
                    continue;

                if (nextRuntimeSyncId < 1)
                    nextRuntimeSyncId = 1;
                var netId = nextRuntimeSyncId++;
                MobToId[mob] = netId;
                IdToMob[netId] = mob;
                StampHostBossNetIdLocked(mob, netId);
            }
        }

        private static void StampHostBossNetIdLocked(Mob mob, int netId)
        {
            if (mob == null || netId < 0)
                return;

            try
            {
                if (BossPartRoster.IsPart(mob)) RegistryBatch.PartChanged = true;
                if (!BossSyncHelpers.IsBossMob(mob))
                {
                    WatchHostPartLocked(mob, netId);
                    return;
                }
            }
            catch
            {
                return;
            }

            // Fold boss bid into the same NetId space for this level generation.
            // EntityId is 1-based on the wire (0 = none). NetId remains 0-based in maps.
            var entityId = netId + 1;
            s_hostBossIdentities.Remove(mob);
            s_hostBossIdentities.Add(mob, new HostBossIdentity { EntityId = entityId });
            TrackHostPrimaryBossLocked(mob, entityId);
        }

        internal static void QueueHostMobRegistryAfterRebuild()
        {
            if (!IsHostAuthorityForNetIds())
                return;

            lock (Sync)
            {
                s_hostMobRegistryResendsRemaining = HostAuthoritativeBootstrapResyncCount;
                RegistryBatch.Rearmed = RegistryBatch.PartChanged = false;
                s_lastHostMobRegistryToken = s_levelIdentityToken;
                s_lastHostMobRegistrySendFrame = -99999.0;
            }
        }

        /// <summary>
        /// Re-arms the MOBREG broadcast after a runtime mob registration, without disturbing a
        /// bootstrap burst that is still in flight.
        /// </summary>
        internal static void MarkHostMobRegistryDirtyForRuntimeSpawn()
        {
            if (!IsHostAuthorityForNetIds())
                return;

            lock (Sync)
            {
                if (s_hostMobRegistryResendsRemaining < 1)
                {
                    RegistryBatch.Rearmed = true;
                    s_hostMobRegistryResendsRemaining = 1;
                }
            }
        }

        internal static void FlushHostMobRegistry(NetNode net)
        {
            if (!IsHost(net) || IsSyncQuiescedForTransition())
                return;

            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;
            var frame = GetCurrentFrame(null);
            int generation;
            bool full;
            lock (Sync)
            {
                if (s_lastHostMobRegistryToken != identityToken)
                {
                    s_lastHostMobRegistryToken = identityToken;
                    s_hostMobRegistryResendsRemaining = HostAuthoritativeBootstrapResyncCount;
                    s_lastHostMobRegistrySendFrame = -99999.0;
                    RegistryBatch.Rearmed = RegistryBatch.PartChanged = false;
                }

                double interval = RegistryBatch.Rearmed ? MobRepair.RearmFrames : HostAuthoritativeBootstrapResyncIntervalFrames;
                full = s_hostMobRegistryResendsRemaining > 0 &&
                    (RegistryBatch.PartChanged || frame - s_lastHostMobRegistrySendFrame >= interval);
                if (!full && s_hostBirths.Count == 0) return;
                generation = s_levelIdentityGeneration;
                if (full)
                {
                    RegistryBatch.Rearmed = RegistryBatch.PartChanged = false;
                    s_lastHostMobRegistrySendFrame = frame;
                    s_hostMobRegistryResendsRemaining--;
                }
            }

            try
            {
                BuildHostRegistry(identityToken, s_mobRegistryScratch, full);
                if (s_mobRegistryScratch.Count == 0 || IsSyncQuiescedForTransition())
                    return;
                lock (Sync)
                    if (generation != s_levelIdentityGeneration || !IsPacketGenerationCurrentLocked(identityToken))
                        return;
                net.SendMobRegistry(identityToken, s_mobRegistryScratch);
                lock (Sync)
                    if (generation == s_levelIdentityGeneration && s_hostBirths.Count != 0)
                        foreach (var row in s_mobRegistryScratch) s_hostBirths.Remove(row.NetId);
            }
            finally
            {
                s_mobRegistryScratch.Clear();
            }
        }

        private static void BuildHostRegistry(int generation, List<NetNode.MobRegistryEntry> dst, bool full)
        {
            dst.Clear();
            var snapshot = RegistryBatch.Snapshot;
            try
            {
                lock (Sync)
                {
                    // Death and unregister can win the race with the first flush. A due
                    // repair already covers every live birth, without a second packet.
                    s_hostBirths.RemoveWhere(id => !IdToMob.TryGetValue(id, out var actor) ||
                        !MobToId.TryGetValue(actor, out int owner) || id != owner ||
                        s_hostDeathTombstonesBySyncId.ContainsKey(id) || NativeDeathCompleted(actor));
                    if (!full)
                    {
                        foreach (var id in s_hostBirths)
                            if (IdToMob[id].initDone) snapshot.Add((IdToMob[id], id, null));
                    }
                    else
                    {
                        for (int i = 0; i < trackedMobs.Count; i++)
                        {
                            var mob = trackedMobs[i];
                            if (mob == null || !MobToId.TryGetValue(mob, out var netId) || netId < 0 ||
                                s_hostDeathTombstonesBySyncId.ContainsKey(netId) ||
                                s_hostBirths.Contains(netId) && !mob.initDone) continue;
                            string? cached = hostObservedMobStatesBySyncId.TryGetValue(netId, out var observation) &&
                                ReferenceEquals(observation.MobRef, mob) ? observation.MobType : null;
                            snapshot.Add((mob, netId, cached));
                        }
                    }
                }

                bool complete = true;
                foreach (var (mob, netId, cached) in snapshot)
                {
                    bool part = BossPartRoster.IsPart(mob);
                    if (NativeDeathCompleted(mob)) continue;

                    double x;
                    double y;
                    try
                    {
                        x = GetWorldX(mob);
                        y = GetWorldY(mob);
                    }
                    catch
                    {
                        if (part) complete = false;
                        continue;
                    }

                    var type = string.IsNullOrEmpty(cached) ? BuildMobStateTypeSignature(mob) : cached;
                    var row = new NetNode.MobRegistryEntry(netId, generation, type, x, y, part ? default : PublishedSpawn(mob));
                    if (part)
                    {
                        // Describe resolves the owner using MobToId.
                        lock (Sync) row = BossPartRoster.Describe(row, mob);
                        if (row.BossOwner == 0) { complete = false; continue; }
                    }
                    dst.Add(row);
                }
                if (!complete && full)
                {
                    // Retry an unresolved owner at bootstrap cadence, without
                    // rebuilding the whole registry every frame.
                    lock (Sync)
                    {
                        MarkHostMobRegistryDirtyForRuntimeSpawn();
                        RegistryBatch.Rearmed = false;
                    }
                }
            }
            finally
            {
                snapshot.Clear();
            }
        }

        internal static void ConsumeIncomingMobRegistry(NetNode net)
        {
            // A successful binding can now run onDie. Hold the whole rental
            // until the transition ends, just like the part 19 death fence.
            if (IsSyncQuiescedForTransition()) return;

            // Snapshot/death postfixes may filter a rented batch down to zero.
            // Every non-null successful rental still belongs to this finally.
            if (!net.TryConsumeMobRegistry(out var entries) || entries == null)
                return;

            try
            {
                var rejectedCount = 0;
                var rejectedGeneration = 0;
                lock (Sync)
                {
                    IndexRegistryPublicationsLocked(entries);
                    for (var i = 0; i < entries.Count; i++)
                    {
                        var entry = entries[i];
                        if (entry.NetId <= 0 || string.IsNullOrEmpty(entry.Type))
                            continue;
                        if (!ShouldAcceptPacketGenerationLocked(entry.Generation, ref rejectedCount, ref rejectedGeneration))
                            continue;

                        if (!net.LegacyMobRegistry && BossPartRoster.Receive(net, entry)) continue;
                        if (TryGetRegistryOwnerLocked(entry.NetId, out var already) &&
                            already != null &&
                            DoesMobMatchStateType(already, entry.Type))
                        {
                            continue;
                        }

                        if (TryBindUnboundMobByTypeAndSpawnLocked(
                                entry.NetId,
                                entry.Type,
                                entry.X,
                                entry.Y,
                                reservedMobs: null,
                                out var bound,
                                out var duplicateTwin) &&
                            bound != null)
                        {
                            // A host death can precede publication. A completed
                            // lifecycle must not run native loot callbacks twice.
                            if (BirthIsDead(entry.NetId) && !NativeDeathCompleted(bound) &&
                                !TombstoneSchedule.Encounter(bound) && !BossSyncHelpers.IsBossMob(bound))
                            {
                                if (s_clientMobLifecycle.IsDead(entry.Generation, entry.NetId))
                                    RetireCompletedNative(entry.NetId, bound);
                                else if (!TryDeferCulledClientMobDeath(bound))
                                    RunAuthoritativeClientDeathNow(bound);
                            }
                            MobSyncTrace.LogBindSyncId(
                                "mobreg_bind",
                                entry.NetId,
                                entry.Type ?? string.Empty,
                                entry.X,
                                entry.Y);
                            continue;
                        }

                        if (duplicateTwin)
                        {
                            // A same-cell same-type mob already holds a different NetId for this
                            // enemy (host wrapper/proxy duplication). Never build a duplicate
                            // replica вЂ” the enemy is already present locally under the other id.
                            MobSyncTrace.LogIncomingMappingMismatch(
                                "registry_duplicate_twin",
                                entry.NetId,
                                entry.Type ?? string.Empty,
                                string.Empty,
                                "same_enemy_already_bound");
                            continue;
                        }

                        // No local mob to bind. For level-bootstrap mobs this means the packet was
                        // early and a later resync repairs it, but for a host runtime spawn (malaise
                        // wave, summon, elite replacement) the mob simply does not exist here and
                        // never will. Build the replica so the second player can see and fight it.
                        if ((net.LegacyMobRegistry && IsEncounterPart(entry.Type)) || s_deferredOwnedReplicas.ContainsKey(entry.NetId) ||
                            (BirthIsDead(entry.NetId) && !UnresolvedBossDie.AwaitingRegistryLocked(entry)))
                            continue;
                        if (!CanBuildReplica(entry.NetId)) continue;
                        var spawned = TryCreateClientMobReplica(entry.Type, entry.X, entry.Y);
                        if (spawned != null)
                            BindSpawnedRegistryMobLocked(entry, spawned);
                        else if (!TryDeferOwnedReplicaLocked(net, entry))
                        {
                            ReplicaFailed(entry.NetId);
                            BindDecision(entry.NetId, entry.Type, "no-native-or-replica");
                        }
                    }
                    BossPartRoster.OwnerBindingsReady();
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(entries);
            }
        }

        /// <summary>
        /// One-shot bind for an unbound local mob: matching type + nearest spawn within distance.
        /// Never steals a healthy NetId mapping from another living mob.
        /// </summary>
        private static bool TryBindUnboundMobByTypeAndSpawnLocked(
            int netId,
            string? type,
            double x,
            double y,
            HashSet<Mob>? reservedMobs,
            out Mob? bound)
        {
            return TryBindUnboundMobByTypeAndSpawnLocked(netId, type, x, y, reservedMobs, out bound, out _);
        }

        /// <summary>
        /// One-shot bind for an unbound local mob: matching type + nearest spawn within distance.
        /// Never steals a healthy NetId mapping from another living mob.
        /// </summary>
        /// <param name="duplicateTwin">
        /// True when no unbound candidate exists but a same-cell same-type mob that is ALREADY
        /// bound to a different NetId was found. That means the host handed one native enemy two
        /// NetIds (wrapper/proxy duplication); the enemy already exists locally, so the caller must
        /// NOT build a replica for this entry.
        /// </param>
        internal static bool TryBindUnboundMobByTypeAndSpawnLocked(
            int netId,
            string? type,
            double x,
            double y,
            HashSet<Mob>? reservedMobs,
            out Mob? bound,
            out bool duplicateTwin)
        {
            bound = null;
            duplicateTwin = false;
            if (netId <= 0 || string.IsNullOrWhiteSpace(type))
                return false;
            if (!double.IsFinite(x) || !double.IsFinite(y))
                return false;
            if (IsClient(LobbySession.NetRef) && LobbySession.NetRef?.LegacyMobRegistry != true)
                return TryBindClientPublicationLocked(netId, type, reservedMobs, out bound);

            return BindNearestUnboundLocked(netId, type, x, y, reservedMobs, false, out bound, out duplicateTwin);
        }
    }
}
