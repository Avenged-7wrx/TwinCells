using System;
using TwinCells.Diagnostics;
using TwinCells.Platform;
using dc.en;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal static class CombatCounters
    {
        internal static readonly PerfCounters.Counter Held = new("held"), Expired = new("expired"),
            Dead = new("dead"), Session = new("session"), Unresolved = new("unresolved"),
            // Strikes of a mirrored avatar weapon. A leak bypassed the AttackUtils.hit handler.
            AvatarSkip = new("avatarSkip"), AvatarLeak = new("avatarLeak"), ForeignSkip = new("foreignSkip"),
            // The guest's strikes and what became of them. SeqGap and SeqDup are the host's count.
            Strikes = new("strikes"), Hits = new("hits"), None = new("none"), Gone = new("gone"), Lost = new("lost"),
            StrikeExpired = new("strikeExpired"), Mismatch = new("mismatch"), NumberSkipped = new("numberSkipped"),
            // Hits that the host reports, with a number on the guest's screen and without one because it had too many.
            PartnerShown = new("partnerShown"), PartnerSkipped = new("partnerSkipped"),
            SeqGap = new("seqGap"), SeqDup = new("seqDup"),
            // Pushes that the guest sent, that the host applied, and why the guest stopped following its own.
            Push = new("push"), PushApplied = new("pushApplied"), PushContained = new("pushContained"),
            PushRefused = new("pushRefused"), PushCut = new("pushCut"), PushFar = new("pushFar"),
            // Strikes with control, those that the host has applied, own effects on a boss that stay on this screen, cues of a
            // controlled enemy, and own effects that found neither a strike nor an own action.
            Cc = new("cc"), CcApplied = new("ccApplied"), CcExcluded = new("ccExcluded"), CcAttackDropped = new("ccAttackDropped"),
            CcUnmatchedStun = new("ccUnmatchedStun"), CcUnmatchedFreeze = new("ccUnmatchedFreeze"),
            CcUnmatchedRoot = new("ccUnmatchedRoot"), CcUnmatchedStone = new("ccUnmatchedStone"),
            // The guest's strikes that broke a wind-up on his screen, and cues that he got to see after all because the host refused the strike.
            Broke = new("broke"), BrokeLate = new("brokeLate");
        // How far a pushed replica was from its place at each fixed step.
        internal static readonly PerfCounters.Histogram VerdictMs = new("verdictMs"), PushErrPx = new("pushErrPx");
        private static readonly PerfCounters.Counter Sent = new("sentAfterHold"),
            Over1s = new("sentAfterHoldOver1s"), Over2s = new("sentAfterHoldOver2s"),
            Over4s = new("sentAfterHoldOver4s"), Over8s = new("sentAfterHoldOver8s");
        private static readonly PerfCounters.Histogram Age = new("holdAgeMs");

        static CombatCounters() => PerfCounters.Register("COMBAT", Held, Sent, Age, Expired, Dead, Session, Unresolved,
            Over1s, Over2s, Over4s, Over8s, AvatarSkip, AvatarLeak, ForeignSkip, Strikes, Hits, None, Gone, Lost,
            StrikeExpired, SeqGap, SeqDup, Mismatch, NumberSkipped, VerdictMs, Push, PushApplied, PushContained, PushRefused,
            PushCut, PushFar, PushErrPx, Cc, CcApplied, CcExcluded, CcAttackDropped, CcUnmatchedStun, CcUnmatchedFreeze,
            CcUnmatchedRoot, CcUnmatchedStone, PartnerShown, PartnerSkipped, Broke, BrokeLate);

        // Cumulative counts match the strict age comparison in HeldClientHit.Expired.
        internal static void RecordSent(long ageMs)
        {
            Sent.Add();
            Age.Observe(ageMs);
            if (ageMs > 1000) Over1s.Add();
            if (ageMs > 2000) Over2s.Add();
            if (ageMs > 4000) Over4s.Add();
            if (ageMs > 8000) Over8s.Add();
        }
    }

    public partial class MobsSynchronization
    {
        internal static bool MobSyncActive => MultiplayerSettingsStorage.EnableMobsSync && LobbySession.NetRef?.HostMobSyncDisabled != true;

        private readonly record struct HeldClientHit(NetNode Net, Mob Mob, int Id, StrikeTerms Terms,
            double X, double Y, long Deadline)
        {
            internal const int LifetimeMs = 15000;
            internal long Age(long now) => now - (Deadline - LifetimeMs);
            internal bool Expired(long now) => now >= Deadline ||
                (SwitchTable.Combat.HeldHitMaxMs > 0 && Age(now) > SwitchTable.Combat.HeldHitMaxMs);
        }

        private static readonly HeldClientHit[] s_heldClientHits = new HeldClientHit[256];
        private static readonly HeldClientHit[] s_readyClientHits = new HeldClientHit[s_heldClientHits.Length];
        private static bool s_sendingClientHits;
        private static int s_heldClientHitCount;
        private static bool s_retryClientHits;
        private static bool s_waitForHitWire;
        internal static Func<NetNode, bool>? ClientHitWireAdmission;
        private static int s_bindFailureId;
        private static string? s_bindFailure;
        private static string s_bindFailureType = "";
        private static int s_bindFailureCount;

        private static bool ClientHitWireReady(NetNode net) => ClientHitWireAdmission?.Invoke(net) != false;

        // The normal hit has already passed source/suppression checks. Store scalars only:
        // AttackData is recycled and running orig again would apply a second native hit.
        private static void HoldClientHit(NetNode net, Mob mob, int id, in StrikeTerms terms, double x, double y)
        {
            lock (Sync)
            {
                if (!IsLevelIdentityReadyLocked(mob._level) || !ReferenceEquals(net, LobbySession.NetRef))
                {
                    RecordBindFailure(id, "hit-outside-active-level");
                    return;
                }
                if (id > 0 && BirthIsDead(id)) return;
                if (s_heldClientHitCount == s_heldClientHits.Length)
                {
                    RecordBindFailure(id, "hit-buffer-full");
                    return;
                }
                s_heldClientHits[s_heldClientHitCount++] = new HeldClientHit(net, mob, id, terms,
                    x, y, Environment.TickCount64 + HeldClientHit.LifetimeMs);
                CombatCounters.Held.Add();
                if (id > 0) s_retryClientHits = true;
            }
        }

        private static void MoveHeldBirthHits(Mob old, Mob native, int id)
        {
            ForgetClientHitStateLocked(old);
            ForgetClientHitStateLocked(native);
            for (int i = 0; i < s_heldClientHitCount; i++)
            {
                var hit = s_heldClientHits[i];
                if (hit.Id == id || hit.Mob.HashlinkPointer == old.HashlinkPointer || hit.Mob.HashlinkPointer == native.HashlinkPointer)
                    s_heldClientHits[i] = hit with { Mob = native, Id = id };
            }
        }

        // The level token can repeat on Continue. Clear per-ID death evidence together
        // with the lifecycle ledger, independently of the run-scoped story award ledger.
        internal static void ResetClientDeathEvidenceLocked()
        {
            ResetClientHitStateLocked();
            s_acceptedDeaths.Clear();
            s_finishedRuntimeBirths.Clear();
            ResetBossDeathWatchdogStateLocked();
        }

        internal static void AcceptClientDeathLocked(int id)
        {
            if (id <= 0) return;
            s_acceptedDeaths.Add(id);
            if (IdToMob.TryGetValue(id, out var owner)) ForgetClientHitStateLocked(owner);
            DropHeldBirthHits(id, null);
        }

        private static void DropHeldBirthHits(int id, Mob? prior)
        {
            if (s_heldClientHitCount == 0) return;
            int kept = 0;
            for (int i = 0; i < s_heldClientHitCount; i++)
            {
                var hit = s_heldClientHits[i];
                if (hit.Id == id || prior != null && hit.Mob.HashlinkPointer == prior.HashlinkPointer ||
                    OwnsPublishedBirth(id, hit.Mob)) continue;
                s_heldClientHits[kept++] = hit;
            }
            // An ambiguous registration can also drop a binding without killing its actor.
            if (kept != s_heldClientHitCount && BirthIsDead(id))
                CombatCounters.Dead.Add(s_heldClientHitCount - kept);
            Array.Clear(s_heldClientHits, kept, s_heldClientHitCount - kept);
            s_heldClientHitCount = kept;
            if (kept == 0) s_waitForHitWire = false;
        }

        private static bool BirthIsDead(int id) => s_acceptedDeaths.Contains(id) || s_clientMobLifecycle.IsDead(s_levelIdentityToken, id);

        private static void RecordBindFailure(int id, string reason, string type = "")
        {
            s_bindFailure = reason;
            s_bindFailureId = id;
            s_bindFailureType = type;
            s_bindFailureCount++;
        }

        private static void FlushClientBirthWork(NetNode net)
        {
            if (s_sendingClientHits) return;
            SettleLoneBirths(net);
            NativeChildren.Settle();
            RetryServantRetreats(net);
            if (s_waitForHitWire && ClientHitWireReady(net)) s_retryClientHits = true;
            if (!s_runtimeCandidates && s_failedRetirements.Count == 0 && (s_bindFailure == null || Environment.TickCount64 < s_nextBindDiagnostic) &&
                (s_heldClientHitCount == 0 || (!s_retryClientHits && !s_heldClientHits[0].Expired(Environment.TickCount64))))
                return;
            int sendCount = 0, token, build;
            lock (Sync)
            {
                RetirePublishedReplicasLocked();
                if (s_bindFailure != null && Environment.TickCount64 >= s_nextBindDiagnostic)
                {
                    BindDecision(s_bindFailureId, s_bindFailureType, s_bindFailure + " count=" + s_bindFailureCount);
                    s_bindFailure = null;
                    s_bindFailureCount = 0;
                }
                long now = Environment.TickCount64;
                if (s_heldClientHitCount == 0 || (!s_retryClientHits && !s_heldClientHits[0].Expired(now))) return;
                bool ready = ClientHitWireReady(net);
                token = s_levelIdentityToken;
                build = s_levelIdentityGeneration;
                s_retryClientHits = false;
                s_waitForHitWire = !ready;
                int kept = 0;
                for (int i = 0; i < s_heldClientHitCount; i++)
                {
                    var hit = s_heldClientHits[i];
                    bool sessionChanged = !ReferenceEquals(hit.Net, net);
                    if (sessionChanged || hit.Expired(now))
                    {
                        if (sessionChanged) CombatCounters.Session.Add();
                        else CombatCounters.Expired.Add();
                        RecordBindFailure(hit.Id, "hit-expired", hit.Mob.GetType().Name);
                        continue;
                    }
                    int id = hit.Id;
                    if (id <= 0 && !MobToId.TryGetValue(hit.Mob, out id)) TryClientPointerOwner(hit.Mob, out id);
                    if (id > 0 && BirthIsDead(id))
                    {
                        CombatCounters.Dead.Add();
                        RecordBindFailure(id, "host-confirmed-dead");
                        continue;
                    }
                    if (ready && id > 0 && IdToMob.TryGetValue(id, out var owner))
                    {
                        // Consume before crossing the send boundary, including if the writer faults.
                        // Never resubmit an intent whose transmission may already have started.
                        s_readyClientHits[sendCount++] = hit with { Mob = owner, Id = id };
                        continue;
                    }
                    s_heldClientHits[kept++] = hit;
                }
                Array.Clear(s_heldClientHits, kept, s_heldClientHitCount - kept);
                s_heldClientHitCount = kept;
                if (kept == 0) s_waitForHitWire = false;
                s_sendingClientHits = sendCount > 0;
            }
            // The producer takes the transport lock. Do not nest it under the registry lock.
            try
            {
                for (int i = 0; i < sendCount; i++)
                {
                    var hit = s_readyClientHits[i];
                    if (build != s_levelIdentityGeneration || !ReferenceEquals(net, LobbySession.NetRef))
                    {
                        CombatCounters.Session.Add();
                        RecordBindFailure(hit.Id, "hit-session-changed");
                        continue;
                    }
                    if (BirthIsDead(hit.Id))
                    {
                        CombatCounters.Dead.Add();
                        continue;
                    }
                    try
                    {
                        // Submission to the ring, not a network acknowledgement. A held strike gave the native HP
                        // back, so it predicts nothing and never marks a kill. The next flush writes it.
                        if (!GuestStrikes.Ready(net)) { RecordBindFailure(hit.Id, "hit-send-failed"); continue; }
                        GuestStrikes.Record(hit.Mob, hit.Id, token, hit.X, hit.Y, ClientHitType(hit.Mob, hit.Id), hit.Terms, 0, null);
                        CombatCounters.RecordSent(hit.Age(Environment.TickCount64));
                    }
                    catch (Exception) { RecordBindFailure(hit.Id, "hit-send-failed"); }
                }
            }
            finally { Array.Clear(s_readyClientHits, 0, sendCount); s_sendingClientHits = false; }
        }

        private static string ClientHitType(Mob mob, int id)
        {
            // Use the host signature for its reciprocal owner. A class-changing phase publishes
            // a new signature; until then the normal native signature handles the replacement.
            if (s_birthById.TryGetValue(id, out var birth) && !birth.Ambiguous &&
                (ReferenceEquals(mob, birth.Replica) || ReferenceEquals(mob, birth.BoundNative)) &&
                birth.Type.AsSpan(birth.Type.LastIndexOf('|') + 1).SequenceEqual(mob.GetType().Name))
                return birth.Type;
            return BuildMobStateTypeSignature(mob);
        }

        // One verdict of the host. It joins the hit batch of this frame, which every later line flushes first.
        internal static void SendVerdict(NetNode net, Mob mob, int actor, uint seq, int damage, byte kind, int life, bool tick = false)
        {
            if (!IsSyncMob(mob) || !TryGetMobSyncId(mob, out int id) || id <= 0 ||
                !TryGetCurrentLevelIdentityToken(out int token)) return;
            if (seq != 0 && !tick) HostStrikes.Answered(actor, id, refused: false);
            SendVerdictRow(net, new NetNode.MobEventUpdate(id, GetWorldX(mob), GetWorldY(mob), NormalizeDir(mob.dir),
                NetNode.HitEvent.Verdict(actor, seq, HitOutcome.Hit, damage, kind, life, CombatRecord.Time(StepClock(mob))),
                HitState.Signature(mob, id), token));
        }

        // A strike that did not touch the enemy still gets its answer, in its place among the others.
        private static void SendRefusal(NetNode net, in NetNode.MobHit hit, HitOutcome outcome)
        {
            if (hit.Seq == 0) return; // an offline recording asks nothing
            if (!hit.Terms.Has(29)) HostStrikes.Answered(hit.UserId, hit.MobIndex, refused: true);
            SendVerdictRow(net, new NetNode.MobEventUpdate(hit.MobIndex, hit.X, hit.Y, 0,
                NetNode.HitEvent.Verdict(hit.UserId, hit.Seq, outcome, 0, 0, -1, CombatRecord.Time(GetCurrentFrame(null))),
                hit.Type, hit.Generation));
        }

        private static void SendVerdictRow(NetNode net, in NetNode.MobEventUpdate row)
        {
            if (MobSyncTrace.EntityDebug) MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), SingleUpdate(row));
            net.SendCombatRow(row);
        }

        private static void ResetClientBirthsLocked()
        {
            LobbySession.NetRef?.DiscardMobHits();
            ResetClientHitStateLocked();
            if (s_heldClientHitCount > 0)
            {
                CombatCounters.Session.Add(s_heldClientHitCount);
                RecordBindFailure(s_heldClientHits[0].Id, "level-reset");
                s_bindFailureCount += s_heldClientHitCount - 1;
                if (Environment.TickCount64 >= s_nextBindDiagnostic)
                {
                    BindDecision(s_bindFailureId, "", "level-reset held=" + s_bindFailureCount);
                    s_bindFailure = null;
                    s_bindFailureCount = 0;
                }
            }
            Array.Clear(s_heldClientHits, 0, s_heldClientHitCount);
            s_heldClientHitCount = 0;
            s_retryClientHits = false;
            s_waitForHitWire = false;
            s_runtimeCandidates = false;
            BeginBirthBatchLocked();
            s_failedRetirements.Clear();
            s_registryOrphans.Clear();
            s_readyBirths.Clear();
            s_plannedBirths.Clear();
            ResetLoneBirthsLocked();
            s_missedTells.Clear();
            ClearPublishedBirthsLocked();
            s_pointerOwners.Clear();
            s_acceptedDeaths.Clear();
        }

        private static class HitState
        {
            internal static string Signature(Mob mob, int id)
            {
                // Same immutable registration rule as the host observation pass.
                lock (Sync)
                    if (hostObservedMobStatesBySyncId.TryGetValue(id, out var seen) &&
                        ReferenceEquals(seen.MobRef, mob) && !string.IsNullOrEmpty(seen.MobType))
                        return seen.MobType;
                return BuildMobStateTypeSignature(mob);
            }

            // Affects: the guest waits for this enemy's effects, also when they have not changed.
            internal static void Queue(Mob mob, string type, bool affects = false)
            {
                if (!TryGetMobSyncId(mob, out var id) || id <= 0) return;
                lock (Sync)
                {
                    var flags = HostMobDirtyFlags.State;
                    // Reuse delta encoding only across a stable binding. A queued
                    // reconcile/initial force survives the OR in EnqueueHostMobDirtyLocked.
                    if (affects || !hostLastSentMobStatesBySyncId.TryGetValue(id, out var sent) || sent.Type != type ||
                        (hostObservedMobStatesBySyncId.TryGetValue(id, out var seen) &&
                         (!ReferenceEquals(seen.MobRef, mob) || seen.MobType != type)))
                    {
                        hostStatePayloadDirtySyncIds.Add(id);
                        flags |= HostMobDirtyFlags.ForceState;
                    }
                    EnqueueHostMobDirtyLocked(id, flags);
                }
            }
        }
    }
}
