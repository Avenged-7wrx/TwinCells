using System;
using System.Collections.Generic;
using dc.en;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const int OwnedReplicaWaitMs = 2000;
    private const int OwnedReplicaRetryMs = 100;
    private const int MaxDeferredOwnedReplicas = 32;
    private sealed record DeferredOwnedReplica(NetNode Session, NetNode.MobRegistryEntry Entry, long Deadline)
    {
        public NetNode.MobStateSnapshot? LatestState;
        public List<NetNode.MobHit>? Hits;
        public int HitsBeforeState;
        public void Hold(NetNode.MobHit hit)
        {
            (Hits ??= new()).Add(hit);
            Durable = true;
        }

        public void RememberState(NetNode.MobStateSnapshot state)
        {
            LatestState = state;
            HitsBeforeState = Hits?.Count ?? 0;
        }
        public bool Durable;
    }

    private static readonly Dictionary<int, DeferredOwnedReplica> s_deferredOwnedReplicas = new();
    private static readonly List<NetNode.MobStateSnapshot> s_boundOwnedStates = new(MaxDeferredOwnedReplicas);
    private static readonly List<NetNode.MobHit> s_ownedHitsBeforeState = new(MaxDeferredOwnedReplicas);
    private static readonly List<NetNode.MobHit> s_boundOwnedHits = new(MaxDeferredOwnedReplicas);
    private static long s_nextOwnedReplicaRetry;

    private static bool IsNativeGiantPart(string runtimeClass) =>
        runtimeClass is "HandBase" or "Hand" or "SecondaryHand" or "Eye";

    private static bool WaitingForPublishedOwner(int id, string? type) =>
        s_birthById.TryGetValue(id, out var birth) && birth.OwnerWaitSession != null &&
        ReferenceEquals(birth.OwnerWaitSession, LobbySession.NetRef) &&
        (string.IsNullOrEmpty(type) || string.Equals(birth.Type, type, StringComparison.Ordinal) ||
         TypesReferToSameMobClass(birth.Type, type));

    internal static bool TryCreateOrDeferPublishedReplicaLocked(NetNode net, NetNode.MobRegistryEntry entry,
        double x, double y, out Mob? mob)
    {
        mob = null;
        if (s_deferredOwnedReplicas.TryGetValue(entry.NetId, out var pending))
        {
            if (ReferenceEquals(net, pending.Session) && entry.Generation == pending.Entry.Generation &&
                TypesReferToSameMobClass(entry.Type, pending.Entry.Type))
            {
                pending.Durable = true;
                return true;
            }
            s_deferredOwnedReplicas.Remove(entry.NetId);
        }

        if (IsEncounterPart(entry.Type))
        {
            BossPartRoster.Receive(net, entry);
            mob = BossPartRoster.Find(entry.NetId);
            return BossPartRoster.HasPublication(entry.NetId);
        }
        if (!CanBuildReplica(entry.NetId)) return false;
        mob = CreateClientMobReplica(entry.Type, x, y, out var waitingForOwner);
        if (mob != null)
        {
            BindSpawnedRegistryMobLocked(entry, mob);
            return true;
        }
        // Giant hands and Eye can only be supplied by the native Giant factory.
        if (!waitingForOwner && !IsNativeGiantPart(ExtractRuntimeClassKey(entry.Type)))
        {
            ReplicaFailed(entry.NetId);
            return false;
        }

        return TryDeferOwnedReplicaLocked(net, entry, durable: true);
    }

    private static bool TryDeferOwnedReplicaLocked(NetNode net, NetNode.MobRegistryEntry entry, bool durable = false)
    {
        if (s_replicaFailures.TryGetValue(entry.NetId, out var failure) && failure.Failures >= ClientMobTombstoneMaxRecreateFails)
            return false;
        var kind = ExtractRuntimeClassKey(entry.Type);
        if (ReplicaOwnerKind(kind) == ClientReplicaOwner.None && !IsNativeGiantPart(kind)) return false;
        hostMobTypeBySyncId[entry.NetId] = entry.Type;
        if (!s_birthById.TryGetValue(entry.NetId, out var birth)) birth = RentBirth(entry.NetId, entry.Type);
        if (birth != null) birth.OwnerWaitSession = net;
        if (durable || s_deferredOwnedReplicas.Count < MaxDeferredOwnedReplicas)
        {
            var now = Environment.TickCount64;
            if (s_deferredOwnedReplicas.Count == 0) s_nextOwnedReplicaRetry = now + OwnedReplicaRetryMs;
            s_deferredOwnedReplicas[entry.NetId] = new(net, entry, now + OwnedReplicaWaitMs) { Durable = durable };
        }
        return true;
    }

    // Called only on a state resolve miss. Expiry bounds speculative frame work. A live
    // authoritative snapshot is fresh evidence even after the timer or its 32 slots ran out.
    private static Mob? RecoverOwnedReplicaFromStateLocked(NetNode.MobStateSnapshot state)
    {
        var net = LobbySession.NetRef;
        if (state.Index <= 0 || !IsClient(net) || BirthIsDead(state.Index)) return null;
        if (s_deferredOwnedReplicas.TryGetValue(state.Index, out var pending))
        {
            if (ReferenceEquals(net, pending.Session) && pending.Entry.Generation == state.Generation &&
                TypesReferToSameMobClass(pending.Entry.Type, state.Type) && (pending.Durable || Environment.TickCount64 < pending.Deadline))
            {
                pending.RememberState(state);
                return null;
            }
            s_deferredOwnedReplicas.Remove(state.Index);
        }
        if (state.Life <= 0 || !WaitingForPublishedOwner(state.Index, state.Type) ||
            HasClientMobTombstoneLocked(state.Index)) return null;
        var entry = new NetNode.MobRegistryEntry(state.Index, state.Generation, state.Type, state.X, state.Y);
        BossPartRoster.TryMaterialize(state.Index, out var mob);
        if (mob == null && s_deferredOwnedReplicas.TryGetValue(state.Index, out pending))
            pending.RememberState(state);
        return mob;
    }

    private static void RestorePendingPartHealth(int id, Mob actor)
    {
        if (s_deferredOwnedReplicas.Count == 0 || !s_deferredOwnedReplicas.TryGetValue(id, out var pending)) return;
        if (pending.LatestState is { } state) actor.maxLife = Math.Max(1, state.MaxLife);
        int? current = pending.Hits is { Count: > 0 } hits && hits.Count > pending.HitsBeforeState
            ? hits[^1].Hp : pending.LatestState?.Life;
        if (current is { } life)
        {
            actor.life = Math.Clamp(life, 0, Math.Max(1, actor.maxLife));
            RememberBirthHealth(id, actor.life, actor.maxLife);
        }
    }

    private static bool HoldUnboundPartHitLocked(NetNode? net, NetNode.MobHit hit)
    {
        // The caller has dropped every row without positive HP. Any player's strike can be the newest value.
        if (net == null || BirthIsDead(hit.MobIndex) ||
            !WaitingForPublishedOwner(hit.MobIndex, hit.Type)) return false;
        if (!s_deferredOwnedReplicas.TryGetValue(hit.MobIndex, out var pending))
        {
            var entry = new NetNode.MobRegistryEntry(hit.MobIndex, hit.Generation, s_birthById[hit.MobIndex].Type, hit.X, hit.Y);
            if (!TryDeferOwnedReplicaLocked(net, entry, durable: true)) return false;
            pending = s_deferredOwnedReplicas[hit.MobIndex];
        }
        pending.Hold(hit);
        return true;
    }

    private static void RetryDeferredOwnedReplicas(NetNode net)
    {
        if (s_deferredOwnedReplicas.Count == 0) return;
        var now = Environment.TickCount64;
        if (now < s_nextOwnedReplicaRetry) return;
        lock (Sync) RetryDeferredOwnedReplicasLocked(net, now);
        if (s_ownedHitsBeforeState.Count != 0)
        {
            try { ApplyIncomingMobHits(s_ownedHitsBeforeState, false); }
            finally { s_ownedHitsBeforeState.Clear(); }
        }
        if (s_boundOwnedStates.Count != 0)
        {
            try { ApplyIncomingHostMobStates(s_boundOwnedStates); }
            finally { s_boundOwnedStates.Clear(); }
        }
        if (s_boundOwnedHits.Count != 0)
        {
            try { ApplyIncomingMobHits(s_boundOwnedHits, false); }
            finally { s_boundOwnedHits.Clear(); }
        }
    }

    private static void RetryDeferredOwnedReplicasLocked(NetNode net, long now)
    {
        s_nextOwnedReplicaRetry = now + OwnedReplicaRetryMs;
        foreach (var (id, pending) in s_deferredOwnedReplicas)
        {
            var entry = pending.Entry;
            // MOBREG repairs reverse-only mappings once when the entry arrives. The timed
            // retry only checks the forward map and published candidates for this ID.
            if ((!pending.Durable && now >= pending.Deadline) || !ReferenceEquals(net, pending.Session) ||
                entry.Generation != s_levelIdentityToken)
            {
                s_deferredOwnedReplicas.Remove(id);
                continue;
            }

            if (BirthIsDead(id))
            {
                if (!BossPartRoster.StillWaitingForTerminal(id)) s_deferredOwnedReplicas.Remove(id);
                continue;
            }
            var state = pending.LatestState;
            if (!BossPartRoster.TryMaterialize(id, out var mapped)) continue;
            if (mapped != null)
            {
                if (state.HasValue && (pending.HitsBeforeState != 0 || !clientMobTargets.ContainsKey(mapped)))
                    s_boundOwnedStates.Add(state.Value);
                if (pending.Hits is { } hits)
                    for (int i = 0; i < hits.Count; i++)
                        (i < pending.HitsBeforeState ? s_ownedHitsBeforeState : s_boundOwnedHits).Add(hits[i]);
            }
            s_deferredOwnedReplicas.Remove(id);
        }
    }

    private static void BindSpawnedRegistryMobLocked(NetNode.MobRegistryEntry entry, Mob spawned)
    {
        MobToId[spawned] = entry.NetId;
        IdToMob[entry.NetId] = spawned;
        if (spawned is dc.en.mob.boss.Beholder or dc.en.mob.boss.Giant) BossPartRoster.OwnerChanged();
        RememberPublishedBirthLocked(spawned, entry);
        RestorePendingPartHealth(entry.NetId, spawned);
        if (!trackedMobIndices.ContainsKey(spawned))
        {
            trackedMobs.Add(spawned);
            trackedMobIndices[spawned] = trackedMobs.Count - 1;
        }

        MobSyncTrace.LogBindSyncId("mobreg_spawn", entry.NetId, entry.Type ?? string.Empty, entry.X, entry.Y);
    }
}
