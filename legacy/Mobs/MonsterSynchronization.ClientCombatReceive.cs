using System.Globalization;
using Stopwatch = System.Diagnostics.Stopwatch;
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
    public partial class MobsSynchronization
    {
        // The verdicts that this guest frame has taken. The list stays rented until their HP is applied, so the Shared
        // Loot fence still counts them.
        private static (bool Taken, List<NetNode.MobHit>? Rows) s_clientHits;

        // One swap per frame, right after the states. Rows that arrive later wait for the next frame.
        private static void TakeClientHits(NetNode net)
        {
            ReleaseClientHits();
            s_clientHits.Taken = true;
            s_mobHitMergeScratch.Clear();
            GuestOrder.Hits.Clear();
            if (!net.TryConsumeMobHits(out var incoming)) return;
            s_clientHits.Rows = incoming;
            s_mobHitMergeScratch.AddRange(incoming);
            lock (Sync) GuestOrder.Begin(net);
            if (net.GuestAdmission?.Find(incoming) is { } rows)
                GuestOrder.Hits.AddRange(rows);
            MobSyncTrace.LogRecvHits("hitsOnClient", s_mobHitMergeScratch);
            GuestStrikes.Settle(net, s_mobHitMergeScratch);
        }

        private static void ReleaseClientHits()
        {
            var rows = s_clientHits.Rows;
            s_clientHits = default;
            if (rows != null) NetNode.ReleaseConsumedList(rows);
        }

        private static void ConsumeIncomingMobHits(NetNode net)
        {
            if (net.IsHost)
            {
                ConsumeIncomingStrikes(net);
                return;
            }
            try
            {
                if (!s_clientHits.Taken) TakeClientHits(net);
                if (s_mobHitMergeScratch.Count != 0 && !IsSyncQuiescedForTransition())
                    ApplyIncomingMobHits(s_mobHitMergeScratch, 0, s_mobHitMergeScratch.Count, false);
            }
            finally
            {
                s_mobHitMergeScratch.Clear();
                ReleaseClientHits();
            }
            SweepClientStrikes(Stopwatch.GetTimestamp());
        }

        // The predictions first: a mask that ends now shows the HP without them.
        private static void SweepClientStrikes(long now)
        {
            GuestStrikes.Sweep(now);
            if (SwitchTable.KillPending.Enabled) KillPending.Sweep(now);
        }

        private static void ConsumeIncomingStrikes(NetNode net)
        {
            s_mobHitMergeScratch.Clear();
            if (!net.TryConsumeMobHits(out var incoming)) return;
            try { s_mobHitMergeScratch.AddRange(incoming); }
            finally { NetNode.ReleaseConsumedList(incoming); }
            MobSyncTrace.LogRecvHits("hitsOnHost", s_mobHitMergeScratch);
            if (IsSyncQuiescedForTransition())
                foreach (var hit in s_mobHitMergeScratch) SendRefusal(net, hit, HitOutcome.None);
            else
                ApplyIncomingMobHits(s_mobHitMergeScratch, 0, s_mobHitMergeScratch.Count, false);
            s_mobHitMergeScratch.Clear();
        }

        internal static void ConsumeIncomingMobDies(NetNode net)
        {
            if (!net.TryConsumeMobDies(out var dies))
                return;

            try
            {
                MobSyncTrace.LogRecvDies(net.IsHost ? "diesOnHost" : "diesOnClient", dies);

                // Host is authoritative for mob death. Ignore remote client die packets.
                if (net.IsHost)
                    return;

                bool quiesced = IsSyncQuiescedForTransition();
                lock (Sync) DeathReceipts.FilterLocked(dies, Stopwatch.GetTimestamp(), quiesced);
                if (!quiesced && dies.Count != 0)
                    ApplyIncomingMobDies(dies);
            }
            finally
            {
                NetNode.ReleaseConsumedList(dies);
            }
        }

        internal static void ApplyIncomingMobDies(IReadOnlyList<NetNode.MobDie> dies)
        {
            if (dies == null || dies.Count == 0)
                return;

            s_dieVictimsScratch.Clear();
            s_dieVictimDedupScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                for (int i = 0; i < dies.Count; i++)
                {
                    var die = dies[i];
                    if (!ShouldAcceptPacketGenerationLocked(die.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;

                    // A host-confirmed death always wins over a dormant client tombstone: the
                    // identity is dead, never resurrected. Clear the tombstone so no later state/hit
                    // can recreate a replica for a mob the host has confirmed dead.
                    if (IsClient(LobbySession.NetRef) && HasClientMobTombstoneLocked(die.MobIndex))
                        RemoveClientMobTombstoneLocked(die.MobIndex, "authoritative_mobdie");

                    if (IsClient(LobbySession.NetRef) && die.UserId == 1)
                    {
                        ReceiveStoryReward(die.MobIndex, die.StoryReward);
                        AcceptClientDeathLocked(die.MobIndex);
                        if (WaitForPlannedNativeDeathLocked(die.MobIndex)) continue;
                    }
                    var mob = ResolveMobFromDieLocked(die);
                    if (mob == null)
                    {
                        if (IsClient(LobbySession.NetRef) && die.UserId == 1 && IsEncounterPart(die.Type))
                        {
                            if (!BossPartRoster.HoldUnboundTerminal(die.MobIndex, die.Type)) BossPartRoster.Withdraw(die.MobIndex);
                            continue;
                        }
                        ForgetUnshownDeathLocked(die.MobIndex);
                        // A dropped boss death is what strands the client boss at 0/1 HP with a
                        // locked camera and no rewards. Buffer boss-typed packets for retry and
                        // bounded escalation instead of losing them.
                        RememberUnresolvedBossDieLocked(die);
                        continue;
                    }

                    var isBoss = BossSyncHelpers.IsBossMob(mob);
                    if (isBoss && clientCompletedAuthoritativeBossDeaths.Contains(mob))
                        continue;
                    try
                    {
                        if (mob.destroyed || mob.onDieDone)
                            continue;
                    }
                    catch
                    {
                        continue;
                    }

                    if (s_dieVictimDedupScratch.Add(mob))
                        s_dieVictimsScratch.Add(mob);
                }
            }

            LogRejectedPacketGeneration("mobDie", rejectedCount, rejectedGeneration);

            s_dieVictimDedupScratch.Clear();

            for (int i = 0; i < s_dieVictimsScratch.Count; i++)
                ApplyBoundMobDeath(s_dieVictimsScratch[i]);

            s_dieVictimsScratch.Clear();
        }

        private static bool NativeDeathCompleted(Mob mob)
        {
            if (mob == null)
                return false;

            try
            {
                return mob.destroyed || mob.onDieDone;
            }
            catch
            {
                return true;
            }
        }

        private static void ApplyIncomingMobHits(IReadOnlyList<NetNode.MobHit> hits, bool reResolveMobBySyncIdOnApply)
        {
            if (hits == null || hits.Count == 0)
                return;
            ApplyIncomingMobHits(hits, 0, hits.Count, reResolveMobBySyncIdOnApply);
        }

        private static void ApplyIncomingMobHits(IReadOnlyList<NetNode.MobHit> hits, int start, int count, bool reResolveMobBySyncIdOnApply)
        {
            if (hits == null || count <= 0)
                return;

            var end = start + count;
            if (start < 0 || end > hits.Count)
                return;

            var net = LobbySession.NetRef;
            var isHost = IsHost(net);
            var isClient = !isHost && IsClient(net);
            s_pendingMobHitAppliesScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;

            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                for (int i = start; i < end; i++)
                {
                    var hit = hits[i];
                    if (!ShouldAcceptPacketGenerationLocked(hit.Generation, ref rejectedCount, ref rejectedGeneration) ||
                        isHost && !IsKnownRemoteHitSenderOnHost(net, hit.UserId))
                    {
                        Refuse(hit, HitOutcome.None);
                        continue;
                    }
                    // Zero HP and an answer without HP announce nothing. Only MOBDIE ends an enemy on the guest.
                    if (!isHost && hit.Outcome != HitOutcome.Legacy && (hit.Outcome != HitOutcome.Hit || hit.Hp <= 0)) continue;
                    if (!isHost && BossPartRoster.HasPublication(hit.MobIndex) && BirthIsDead(hit.MobIndex)) continue;
                    long ordinal = isClient ? GuestOrder.Hit(hits, i, hit.MobIndex) : 0;
                    if (ordinal != 0 && hit.Hp > 0 && BirthIsDead(hit.MobIndex)) continue;
                    // Before any lookup by type and place, which could find another live enemy.
                    if (isHost && hit.Seq != 0 && s_hostDeathTombstonesBySyncId.ContainsKey(hit.MobIndex))
                    {
                        Refuse(hit, HitOutcome.Gone);
                        continue;
                    }

                    var mob = ResolveMobFromHitLocked(hit);
                    if (mob == null)
                    {
                        // The host can still own the id and doubt the place. The enemy lives then.
                        if (isHost) Refuse(hit, ResolveMobBySyncIdLocked(hit.MobIndex) == null ? HitOutcome.Gone : HitOutcome.None);
                        if (!isHost && HoldUnboundPartHitLocked(net, hit))
                        {
                            GuestOrder.Hold(hit.MobIndex, ordinal);
                            continue;
                        }
                        // Count only a known guest's unresolved input, at the same
                        // boundary as the existing diagnostic. Generation rejects stay separate.
                        if (isHost) CombatCounters.Unresolved.Add();
                        MobSyncTrace.LogDamageDropped(isHost, hit.MobIndex, hit.UserId, hit.DamageHint);
                        continue;
                    }

                    if (!TryGetMobLifeAndMaxSafe(mob, out var prevLife, out var maxLife))
                    {
                        Refuse(hit, HitOutcome.Gone);
                        continue;
                    }
                    // A strike that only pushes or controls. A boss has its own resistance to both, but its scenes refuse every strike,
                    // and nothing here asks the game.
                    if (isHost && hit.Seq != 0 && hit.Terms.Dmg == 0)
                    {
                        if (!CombatRules.Shared(mob) && HostStrikes.InScene(mob)) Refuse(hit, HitOutcome.None);
                        else s_pendingMobHitAppliesScratch.Add(new PendingMobHitApply(mob, hit.UserId, prevLife, prevLife, maxLife, forceDie: false,
                            hit.MobIndex, isBoss: false, replaySpecialHit: false, 0) { Row = hit });
                        continue;
                    }

                    var targetLife = System.Math.Clamp(hit.Hp, 0, maxLife);
                    var isBoss = BossSyncHelpers.IsBossMob(mob);
                    // A remote player's hit is an INPUT/intent, never authoritative HP. Replaying the
                    // reported damage through the host's native hit path preserves elite invulnerability,
                    // phase transitions, onDamage hooks and final death logic. The absolute HP field is
                    // retained only as a compatibility fallback for packets that carry no damage hint.
                    var replaySpecialHit = isHost && hit.DamageHint > 0.0;
                    if (replaySpecialHit)
                        targetLife = prevLife;

                    // An old/no-hint client packet can never heal a host mob.
                    if (isHost && !replaySpecialHit && targetLife >= prevLife)
                    {
                        replaySpecialHit = hit.DamageHint > 0.0 || ShouldReplayIncomingHitWithoutLifeDelta(mob);
                        if (!replaySpecialHit)
                            continue;

                        targetLife = prevLife;
                    }

                    if (!isHost)
                    {
                        if (s_deferredOwnedReplicas.Count != 0 && s_deferredOwnedReplicas.TryGetValue(hit.MobIndex, out var waiting))
                        {
                            waiting.Hold(hit);
                            GuestOrder.Hold(hit.MobIndex, ordinal);
                            s_nextOwnedReplicaRetry = 0;
                            continue;
                        }
                        // The owner binder has already restored the latest pending HP.
                        if (targetLife > 0 && ReferenceEquals(hits, s_ownedHitsBeforeState) &&
                            GuestOrder.SupersededBeforeBind(hit.MobIndex, ordinal))
                        {
                            GuestOrder.HpSkips.Add();
                            continue;
                        }
                        if (!GuestOrder.AcceptHealth(hit.MobIndex, ordinal, targetLife)) continue;
                        // Keep B17's conservative fallback for direct, unstamped calls.
                        if (ordinal == 0 && isClient && clientStateThisPass.Contains(mob) &&
                            clientMobTargets.TryGetValue(mob, out var current) && targetLife > current.Life)
                            continue;
                        if (isClient && SwitchTable.KillPending.Enabled && !KillPending.Accept(mob, targetLife, ordinal))
                            continue;
                        RememberBirthHealth(hit.MobIndex, targetLife, maxLife);
                        if (clientMobTargets.TryGetValue(mob, out var state))
                        {
                            clientMobTargets[mob] = state.WithHealth(targetLife, maxLife);
                            if (isClient) ClientMobDraw.Find(mob)?.ObserveHealth(targetLife);
                        }
                        else s_clientHitBeforeState[mob] = targetLife;
                    }
                    var forceDie = targetLife <= 0 && prevLife > 0;
                    var syncId = -1;
                    TryGetMobSyncId(mob, out syncId);
                    MobSyncTrace.LogIncomingHitApply(syncId, hit.Hp, hit.UserId, replaySpecialHit, forceDie);
                    MobSyncTrace.LogDamageApplied(isHost, syncId, prevLife, targetLife, hit.DamageHint, replaySpecialHit);
                    s_pendingMobHitAppliesScratch.Add(new PendingMobHitApply(
                        mob,
                        hit.UserId,
                        prevLife,
                        targetLife,
                        maxLife,
                        forceDie,
                        syncId,
                        isBoss,
                        replaySpecialHit,
                        hit.DamageHint)
                    {
                        Source = hit.Source,
                        Row = hit,
                        // Distinguish an existing attack from a new phase started by an earlier hit in this batch.
                        IdleAtBatchStart = isHost && isBoss && count > 1 && !HasLocalQueuedOrChargingSkill(mob)
                    });
                }
            }

            LogRejectedPacketGeneration(isHost ? "mobHitOnHost" : "mobHitOnClient", rejectedCount, rejectedGeneration);

            FlushGhostDespawnEchoes(net, isHost);

            for (int i = 0; i < s_pendingMobHitAppliesScratch.Count; i++)
            {
                var update = s_pendingMobHitAppliesScratch[i];
                if (update.Refusal != HitOutcome.Legacy)
                {
                    SendRefusal(net!, update.Row, update.Refusal);
                    continue;
                }
                Mob? mob;
                if (reResolveMobBySyncIdOnApply && update.SyncId >= 0)
                {
                    lock (Sync)
                    {
                        mob = ResolveMobBySyncIdLocked(update.SyncId);
                    }
                }
                else
                {
                    mob = update.Mob;
                }

                if (mob == null)
                    continue;

                var lifeBeforeHit = update.PreviousLife;
                if (isHost)
                {
                    // This batch resolved its targets before applying any hits. Another
                    // hit (or the owner's native part cleanup) may already have finished it.
                    // PreviousLife was captured for the entire batch before any replay.
                    // Only charge this hit for HP that it actually removed.
                    lifeBeforeHit = GetMobLifeOrFallback(mob, -1);
                    if (NativeDeathCompleted(mob) || lifeBeforeHit <= 0)
                    {
                        SendRefusal(net!, update.Row, HitOutcome.Gone);
                        continue;
                    }
                    TryWakeMobForForcedSimulation(mob);
                    if (update.Row.Seq != 0 && update.Row.Terms.Dmg == 0)
                    {
                        if (HostStrikes.RefusesWithLast(update.Row))
                        {
                            SendRefusal(net!, update.Row, HitOutcome.None);
                            continue;
                        }
                        HostStrikes.Push(mob, update.Row.Terms);
                        HostStrikes.Control(mob, update.Row.Terms);
                        SendVerdict(net!, mob, update.SourceUserId, update.Row.Seq, 0, 0, System.Math.Max(0, mob.life));
                        HitState.Queue(mob, HitState.Signature(mob, update.SyncId), update.Row.Terms.HasControl);
                        continue;
                    }
                }

                // Vanilla may acquire the attacker inside the replay itself. Preserve
                // the pre-hit aTarget so the probe can distinguish this from a repeat.
                dc.Entity? before = null;
                if (isHost && !update.IsBoss)
                    TryGetCurrentHostAttackTarget(mob, out before);
                var appliedLife = update.TargetLife;
                if (update.ReplaySpecialHit)
                {
                    var result = ApplyIncomingDamageIntent(mob, update);
                    appliedLife = GetMobLifeOrFallback(mob, -1);
                    // The verdict has left with the native callback. The threat is what this strike took, and the HP that
                    // is left tells whether the game has let the enemy die.
                    if (result.Answered)
                    {
                        lifeBeforeHit = System.Math.Max(0, appliedLife) + result.Removed;
                        // Most weapons bump after the hit. A phase can have replaced the enemy under its id.
                        if (appliedLife > 0 && !NativeDeathCompleted(mob) && TryGetMobSyncId(mob, out int struck) && struck == update.SyncId)
                        {
                            HostStrikes.Push(mob, update.Row.Terms);
                            HostStrikes.Control(mob, update.Row.Terms);
                        }
                    }
                    else
                    {
                        // The game or a guard refused the strike, or something that it set off has killed the enemy first.
                        SendRefusal(net!, update.Row, NativeDeathCompleted(mob) || appliedLife <= 0 ? HitOutcome.Gone : HitOutcome.None);
                        if (appliedLife < 0) continue;
                    }
                }
                else if (update.ForceDie)
                {
                    if (isHost)
                    {
                        // A legacy finish must still pass through #7764, including secondary hands.
                        if (update.IsBoss || mob is dc.en.mob.boss.giant.HandBase || OwnsStoryDeath(mob))
                        {
                            ReplayPeerHit(mob, update, legacyFinish: true);
                        }
                        else
                        {
                            try
                            {
                                if (!mob.destroyed)
                                {
                                    mob.life = 0;
                                    mob.onDie();
                                }
                                else
                                {
                                    mob.life = 0;
                                }
                            }
                            catch
                            {
                            }
                        }

                        appliedLife = GetMobLifeOrFallback(mob, 0);
                    }
                    else
                    {
                        TryWakeMobForForcedSimulation(mob);
                        ApplyAuthoritativeLifeState(mob, 0, update.TargetMaxLife);
                        appliedLife = 0;
                    }
                }
                else
                {
                    var targetLife = isHost ? System.Math.Min(mob.life, update.TargetLife) : update.TargetLife;
                    ApplyAuthoritativeLifeState(mob, targetLife, update.TargetMaxLife);
                    appliedLife = GetMobLifeOrFallback(mob, update.TargetLife);
                }

                if (isHost)
                    TryApplyHostMobHitCombatRefresh(mob, update.SourceUserId, lifeBeforeHit, appliedLife, update.ReplaySpecialHit, before);

                if (isHost && net != null)
                {
                    bool present;
                    try { present = !mob.destroyed && !mob.onDieDone; } catch { present = false; }
                    // Native lethal replay already published the death. Do not touch a disposed proxy.
                    if (present) HitState.Queue(mob, HitState.Signature(mob, update.SyncId), update.Row.Terms.HasControl);
                }
            }

            s_pendingMobHitAppliesScratch.Clear();

            // A guest never refuses, and an offline recording expects no answer.
            void Refuse(in NetNode.MobHit hit, HitOutcome outcome)
            {
                if (isHost && hit.Seq != 0) s_pendingMobHitAppliesScratch.Add(new PendingMobHitApply { Row = hit, Refusal = outcome });
            }
        }

        internal static void TryApplyHostBossFinishingHit(Mob mob, int targetMaxLife)
        {
            if (mob == null)
                return;

            s_hapticBossFinishDepth++;
            try
            {
                var damage = System.Math.Max(1.0, targetMaxLife * 8.0);
                var sourceHero = PeerSourceFor(mob);
                var attackUtils = AttackUtils.Class;
                var createFromHeroAndHit = attackUtils?.createFromHeroAndHit;
                if (createFromHeroAndHit != null)
                {
                    _ = createFromHeroAndHit(sourceHero, damage, null, mob);
                    return;
                }

                var createFromHero = attackUtils?.createFromHero;
                var hit = attackUtils?.hit;
                if (createFromHero != null && hit != null)
                {
                    var attack = createFromHero(sourceHero, damage, null);
                    if (attack != null)
                        hit(attack, mob);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Host boss finishing hit replay failed");
            }
            finally
            {
                s_hapticBossFinishDepth--;
            }
        }

    }
}
