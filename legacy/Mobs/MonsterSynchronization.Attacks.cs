using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using dc;
using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool.atk;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Hashlink.Virtuals;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // The part-21 queue prefix must still see every replay. Keep the extra protocol-112
    // coordinates only for the synchronous call, including nested callbacks.
    internal static class AttackPresentation
    {
        [ThreadStatic] internal static (Mob? Owner, NetNode.MobAttack Cue, bool Fired) Current;

        // Only skills with known projectile callbacks. In particular, "attack", jumps,
        // generic throws and boss patterns must keep their native motion.
        private static bool Ranged(ReadOnlySpan<char> name) =>
            name is "shoot" or "bowShoot" or "airShoot" or "axe" or "ThrowBone";

        private static ReadOnlySpan<char> Name(string skill) =>
            skill.AsSpan(skill.IndexOf(':') + 1).Trim();

        // A callback can wrap the same actor or skill again. Key by the rooted
        // object, never by a raw address that a later birth might reuse.
        private static object Identity(HaxeProxy.Runtime.HaxeProxyBase proxy) =>
            (object?)proxy.HashlinkObj ?? proxy;

        // The skill whose prepareOnOwnerTarget is running now. A callback in there can prepare another skill.
        [ThreadStatic] internal static OldMobSkill? Preparing;

        // The enemy whose blow runs now without the wind-up that belongs to it. The blow must not hurt the local hero.
        [ThreadStatic] internal static Mob? Silent;
        internal static bool IsSilent(Mob mob) => Silent != null && (ReferenceEquals(Silent, mob) || Silent.HashlinkPointer == mob.HashlinkPointer);

        internal static bool IsPreparing(OldMobSkill? skill) => Preparing != null && skill != null &&
            ReferenceEquals(Identity(Preparing), Identity(skill));

        // OldMobSkill.update can fire between the prepare and charge-complete packets.
        // Match that callback once by skill instance, owner, level and guest admission.
        private sealed class Prepared
        {
            internal NetNode? Session;
            internal NetNode.MobAdmission? Admission;
            internal NetNode.MobAttack Cue;
            internal double Frame;
        }
        private static readonly ConditionalWeakTable<object, Prepared> Shots = new();

        internal static void Remember(Mob mob, OldSkill skill)
        {
            var (owner, cue, fired) = Current;
            if (fired || !ReferenceEquals(owner, mob) || !Ranged(Name(cue.SkillId)) ||
                MobsSynchronization.BossPartRoster.IsPart(mob) || BossSyncHelpers.IsBossMob(mob))
                return;
            if (mob._level == null) return;
            var shot = Shots.GetOrCreateValue(Identity(skill));
            shot.Session = LobbySession.NetRef;
            shot.Admission = shot.Session?.GuestAdmission;
            shot.Frame = mob._level.ftime;
            shot.Cue = cue;
        }

        internal static Origin Begin(Mob? mob, object? skill, NetNode? net, int generation)
        {
            if (mob == null || net == null || net.IsHost) return default;
            var (owner, cue, _) = Current;
            if (skill is OldSkill old && Shots.TryGetValue(Identity(old), out var saved) && saved.Session != null)
            {
                var session = saved.Session;
                saved.Session = null;
                if (owner == null && ReferenceEquals(session, net) &&
                    ReferenceEquals(net.GuestAdmission, saved.Admission) && saved.Cue.Generation == generation &&
                    mob._level != null && mob._level.ftime - saved.Frame is >= 0 and <= 60 &&
                    MobsSynchronization.TryGetMobSyncId(mob, out int id) && saved.Cue.Index == id)
                {
                    owner = mob;
                    cue = saved.Cue;
                }
            }
            if (owner == null || !Ranged(Name(cue.SkillId)) ||
                (!ReferenceEquals(owner, mob) && !ReferenceEquals(Identity(owner), Identity(mob))) ||
                MobsSynchronization.BossPartRoster.IsPart(mob) || BossSyncHelpers.IsBossMob(mob) ||
                mob.destroyed || mob.life <= 0 || mob._level == null || !net.IsAlive)
                return default;
            string? idText = skill switch
            {
                OldSkill legacy => legacy.id?.ToString(),
                MobSkill modern => modern.id?.ToString(),
                _ => null
            };
            if (!Name(cue.SkillId).SequenceEqual(idText)) return default;
            if (Current.Owner != null) Current.Fired = true;
            return Origin.Align(mob, cue.X, cue.Y);
        }

        // Bullet.initOrigin reads shootX/Y from these four fields. setPosPixel would
        // also write lastSprPos and the visible sprite. Leave both and the pose queue
        // alone, and restore the exact native representation even when execute throws.
        internal readonly struct Origin(Mob? mob, int cx, int cy, double xr, double yr) : IDisposable
        {
            internal static Origin Align(Mob mob, double x, double y)
            {
                const double cell = MobsSynchronization.PixelsPerCase;
                int cx = mob.cx, cy = mob.cy;
                double xr = mob.xr, yr = mob.yr;
                double dx = x - (cx + xr) * cell, dy = y - (cy + yr) * cell;
                // Ignore subpixel noise and discontinuities larger than three cells.
                const double max = 3 * cell;
                double gapSquared = dx * dx + dy * dy;
                if (x < 0 || y < 0 || !(gapSquared > 9 && gapSquared <= max * max)) return default;
                var restore = new Origin(mob, cx, cy, xr, yr);
                try
                {
                    int tx = (int)(x / cell), ty = (int)(y / cell);
                    mob.cx = tx;
                    mob.cy = ty;
                    mob.xr = x / cell - tx;
                    mob.yr = y / cell - ty;
                    return restore;
                }
                catch
                {
                    restore.Dispose();
                    return default;
                }
            }

            public void Dispose()
            {
                if (mob == null) return;
                mob.cx = cx;
                mob.cy = cy;
                mob.xr = xr;
                mob.yr = yr;
            }
        }

        // A queue, prepare and completion are separate reliable events for one
        // wind-up. Ordinary actors have no attack sequence on protocol 112.
        private sealed class Warning
        {
            internal NetNode? Session;
            internal NetNode.MobAdmission? Admission;
            internal int Generation, Index, Phase;
            internal string Skill = "";
            internal double Frame;
        }
        private static readonly ConditionalWeakTable<object, Warning> Warnings = new();

        private static class Effect
        {
            // Same scalar-only particle effect as aggrTeleport. Never invoke
            // aggressiveTeleport or the delayed skill closure that follows btTarget.
            internal static readonly Action<dc.Fx, double, double, double, int>? Arrival = typeof(dc.Fx)
                .GetMethod("teleportArrival", new[] { typeof(double), typeof(double), typeof(double), typeof(int) })
                ?.CreateDelegate<Action<dc.Fx, double, double, double, int>>();
        }

        internal static bool FirstWarning(Mob mob, string skill, double frame)
        {
            var net = LobbySession.NetRef;
            var cue = Current.Cue;
            int phase = skill.StartsWith("@oldprep:", StringComparison.Ordinal) ? 1 :
                skill.StartsWith('@') ? 2 : 0;
            var last = Warnings.GetOrCreateValue(Identity(mob));
            double age = frame - last.Frame;
            bool same = ReferenceEquals(last.Session, net) && ReferenceEquals(last.Admission, net?.GuestAdmission) &&
                last.Generation == cue.Generation && last.Index == cue.Index &&
                Name(last.Skill).Equals(Name(skill), StringComparison.OrdinalIgnoreCase) && age >= 0;
            // A late completion is still part of the same wind-up. An equal
            // or earlier phase after the short duplicate window can start anew.
            if (same && (age < 12 || phase > last.Phase))
            {
                if (phase > last.Phase) { last.Phase = phase; last.Frame = frame; }
                return false;
            }
            last.Session = net;
            last.Admission = net?.GuestAdmission;
            last.Generation = cue.Generation;
            last.Index = cue.Index;
            last.Phase = phase;
            last.Skill = skill;
            last.Frame = frame;
            return true;
        }

        internal static void Warn(dc.Fx? fx, double x, double y)
        {
            if (fx == null || Effect.Arrival == null || !double.IsFinite(x) || !double.IsFinite(y)) return;
            Effect.Arrival(fx, x, y, .2, 0xE94116);
            MobSyncTrace.Attacks.Tells.Add();
        }
    }

    /// <summary>
    /// Pairs one host attack with one run of the skill on a replica. The host sends the cues of an attack in order: a
    /// queue cue if it was queued, @oldprep unless another skill started it directly, and @oldcc if it has a charge.
    /// The replica runs the same native wind-up and can finish it before any of them.
    /// </summary>
    internal struct OldSkillRun
    {
        internal enum Step { Queue, Prepare, Dequeue, Execute, Complete }

        // Waiting: a queue cue came, its @oldprep did not. Spent: @oldprep has started that attack, but the native
        // queue can still hold the entry for up to 1 s. Early: the replica took the entry and finished the attack
        // before its @oldprep.
        internal enum QueueCue { None, Waiting, Spent, Early }

        // How long a run can answer for the cues of the host. Without the limit, a run whose attack the host broke
        // off could hide a much later attack.
        private const double AnswerFrames = 60.0;

        internal int SyncId, Generation;
        internal double Frame; // the last run that no @oldcc has answered, or NaN
        internal bool Taken;   // the wind-up of this attack began out of the replica's queue, before @oldprep
        private QueueCue Queue;

        // Returns true when the attack of this step has already run or started.
        internal bool Advance(Step step, double now)
        {
            bool ran = now - Frame is >= 0 and <= AnswerFrames, covered = false;
            switch (step)
            {
                case Step.Queue:
                    // Keep the run. A skill can queue itself again from inside execute, and that cue arrives
                    // before the @oldcc of the run.
                    covered = ran && Queue == QueueCue.Early;
                    if (!covered) (Queue, Taken) = (QueueCue.Waiting, false);
                    break;
                case Step.Prepare:
                    // Any other run is older than this wind-up, so the host broke its attack off.
                    covered = ran && Queue == QueueCue.Early;
                    // A matched run still has to answer for its own @oldcc, however late @oldprep came.
                    Frame = covered ? now : double.NaN;
                    Taken &= Queue == QueueCue.Waiting;
                    Queue = Queue is QueueCue.Waiting or QueueCue.Spent ? QueueCue.Spent : QueueCue.None;
                    break;
                case Step.Dequeue:
                    covered = Queue == QueueCue.Spent;
                    if (covered) Queue = QueueCue.None;
                    Taken = Queue == QueueCue.Waiting;
                    break;
                case Step.Execute:
                    Frame = now;
                    if (Queue == QueueCue.Waiting) Queue = QueueCue.Early;
                    break;
                case Step.Complete:
                    covered = ran;
                    Frame = double.NaN;
                    // @oldprep always precedes @oldcc, so an unanswered queue cue is for the next attack.
                    if (Queue == QueueCue.Early) Queue = QueueCue.Waiting;
                    break;
            }
            return covered;
        }
    }

    public partial class MobsSynchronization :
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IEventReceiver
    {
        private static void TrySendHostMobAttack(Mob mob, string skillId, bool requiresTargetInArea, int? data, Entity? explicitTarget = null)
        {
            if (mob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            var net = LobbySession.NetRef;
            if (!IsHost(net))
                return;

            if (!IsSyncMob(mob))
                return;

            if (!TryGetMobSyncId(mob, out var mobSyncId))
                return;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            var targetEntity = ResolveMobAttackTargetEntity(mob, explicitTarget);

            var targetUserId = ResolveHostTargetUserId(targetEntity, net!.id);

            var x = GetWorldX(mob);
            var y = GetWorldY(mob);
            var dir = NormalizeDir(mob.dir);
            var encodedSkill = Uri.EscapeDataString(skillId);
            var reqTarget = requiresTargetInArea ? 1 : 0;
            var dataVal = mob is dc.en.mob.boss.Collector collector && skillId == CollectorRooms.Prepare
                ? CollectorRooms.Encode(collector) : data ?? 0;
            // Phase 3: per-boss monotonic attack sequence (0 for non-bosses) so the client can drop
            // replayed / out-of-order boss attacks deterministically via a high-water mark.
            var attackSeq = NextHostBossAttackSeq(mob);
            var attackEvent = $"attack|{encodedSkill}|0|0|{reqTarget}|{dataVal}|{targetUserId}|{dir}|{attackSeq}";
            if (mob is dc.en.mob.boss.giant.HandBase hand && IsGiantGridSkill(skillId) && hand.shootGrid is { } grid)
                attackEvent += "|" + EncodeGiantGrid(grid);
            var mobType = BuildMobStateTypeSignature(mob);
            var update = new NetNode.MobEventUpdate(mobSyncId, x, y, dir, SingleEvent(attackEvent), mobType, identityToken);
            if (MobSyncTrace.EntityDebug)
                MobSyncTrace.Cue("host", mobSyncId, identityToken, mobType, skillId, attackSeq, GetCurrentFrame(mob), x, y);
            MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), SingleUpdate(update));
            net.SendMobEvents(SingleUpdate(update));
            
            // For bosses, force a state sync immediately after attack to sync spawned entities
            if (BossSyncHelpers.IsBossMob(mob))
            {
                lock (Sync)
                {
                    EnqueueHostMobDirtyLocked(mobSyncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                }
            }
        }

        private void Hook_Mob_setAttackTarget(Hook_Mob.orig_setAttackTarget orig, Mob self, Entity e)
        {
            // Never substitute another target from inside vanilla's target setter. Elite skills and
            // normal AI deliberately clear/swap targets while changing state; replacing null or an
            // invalid target here can leave the behavior tree waiting forever on the old phase.
            orig(self, e);
        }

        private void Hook_Mob_setNemesisTarget(Hook_Mob.orig_setNemesisTarget orig, Mob self, Entity e)
        {
            // Keep vanilla target-container transitions intact. Co-op may repair only the immediate
            // attack target later, after the mob's own update has completed.
            orig(self, e);
        }

        private static bool TryResolveFallbackPlayerCombatTarget(Mob? mob, Entity? currentTarget, out Entity fallbackTarget)
        {
            fallbackTarget = null!;
            if (mob == null)
                return false;
            if (!IsMobHostileToPlayers(mob))
                return false;
            if (currentTarget == null)
            {
                if (TryGetCurrentHostAttackTarget(mob, out _))
                    return false;

                if (TryGetCurrentHostNemesisTarget(mob, out var livingNemesisTarget))
                {
                    fallbackTarget = livingNemesisTarget;
                    return true;
                }

                return false;
            }
            else if (!IsInvalidPlayerTargetEntity(currentTarget))
                return false;

            if (TryGetAlternateCurrentHostCombatTarget(mob, currentTarget, out var existingTarget))
            {
                fallbackTarget = existingTarget;
                return true;
            }

            if (TryResolveDetectedHostCombatTarget(mob, out var detectedTarget))
            {
                fallbackTarget = detectedTarget;
                return true;
            }

            return false;
        }

        private static bool TryResolveSafeBossNemesisTarget(Mob? mob, Entity? requestedTarget, out Entity safeTarget)
        {
            safeTarget = null!;

            if (mob == null || !BossSyncHelpers.IsBossMob(mob))
                return false;

            if (requestedTarget is Hero heroTarget)
            {
                safeTarget = heroTarget;
                return true;
            }

            try
            {
                var currentHeroTarget = mob.nemesisTarget as Hero;
                if (currentHeroTarget != null &&
                    !currentHeroTarget.destroyed &&
                    currentHeroTarget.life > 0 &&
                    !ModEntry.IsEntityDownedForCombat(currentHeroTarget))
                {
                    safeTarget = currentHeroTarget;
                    return true;
                }
            }
            catch
            {
            }

            var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null)
            {
                try
                {
                    if (!localHero.destroyed &&
                        localHero.life > 0 &&
                        !ModEntry.IsEntityDownedForCombat(localHero))
                    {
                        safeTarget = localHero;
                        return true;
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        private static bool TrySplitStateTypeSignature(string? rawValue, out string typeId, out string runtimeClass)
        {
            typeId = string.Empty;
            runtimeClass = string.Empty;

            if (string.IsNullOrWhiteSpace(rawValue))
                return false;

            var value = rawValue.Trim();
            var pipeIndex = value.IndexOf('|');
            if (pipeIndex < 0)
                return false;

            if (pipeIndex > 0)
                typeId = NormalizeMobTypeKey(value[..pipeIndex]);

            if (pipeIndex + 1 < value.Length)
                runtimeClass = NormalizeMobTypeKey(value[(pipeIndex + 1)..]);

            return !string.IsNullOrWhiteSpace(typeId) || !string.IsNullOrWhiteSpace(runtimeClass);
        }

        private static string GetMobTypeIdSafe(Mob? mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                return NormalizeMobTypeKey(mob.type?.ToString());
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string GetMobRuntimeClassKeySafe(Mob? mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                var runtimeType = mob.GetType();
                if (runtimeType == null)
                    return string.Empty;

                return NormalizeMobTypeKey(runtimeType.FullName ?? runtimeType.Name);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string NormalizeMobTypeKey(string? rawType)
        {
            if (string.IsNullOrWhiteSpace(rawType))
                return string.Empty;

            var value = rawType.Trim();

            var slash = value.LastIndexOf('/');
            var dot = value.LastIndexOf('.');
            var colon = value.LastIndexOf(':');
            var separator = System.Math.Max(System.Math.Max(slash, dot), colon);
            if (separator >= 0 && separator + 1 < value.Length)
                value = value[(separator + 1)..];

            return value.Trim();
        }

        private static bool IsClientNetworkAttackActive(Mob? mob)
        {
            if (mob == null)
                return false;

            lock (Sync)
            {
                return clientActiveNetworkAttackMobs.Contains(mob);
            }
        }

        private static void MarkClientNetworkAttackActive(Mob mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                clientActiveNetworkAttackMobs.Add(mob);
                clientNetworkAttackStartFrame[mob] = GetCurrentFrame(mob);
                // The attack plays animations of its own. Afterwards the host's one counts again, even if it is the one from before.
                // The animation of a boss follows its lease (BossCombatReplay).
                if (!BossSyncHelpers.IsBossMob(mob)) clientLastAppliedAnimPayloadByMob.Remove(mob);
            }

            TryUnlockClientMobAiAuthority(mob);
        }

        private static void MarkClientBossSkillCallbackLease(Mob mob)
        {
            if (mob == null || !BossSyncHelpers.IsBossMob(mob))
                return;

            BossCallbacks.Grant(mob, BossCallbacks.Attack);
        }

        private static bool IsClientBossSkillCallbackLeaseActive(Mob? mob)
        {
            if (mob == null)
                return false;

            lock (Sync)
            {
                return clientBossSkillCallbackLeaseMobs.Contains(mob);
            }
        }

        private static double GetCurrentFrame(Mob? mob)
        {
            try
            {
                var level = mob?._level ?? currentLevel;
                if (level != null)
                    return level.ftime;
            }
            catch
            {
            }

            return 0.0;
        }

        private static void RefreshClientNetworkAttackState(Mob mob)
        {
            if (mob == null || !IsClientNetworkAttackActive(mob))
                return;

            var queuedOrCharging = HasLocalQueuedOrChargingSkill(mob);
            var preserveMotion = ShouldPreserveClientAttackMotion(mob);
            var isBoss = BossSyncHelpers.IsBossMob(mob);
            var elapsed = 0.0;
            lock (Sync)
            {
                if (clientNetworkAttackStartFrame.TryGetValue(mob, out var startFrame))
                {
                    var now = GetCurrentFrame(mob);
                    elapsed = now - startFrame;
                    if (isBoss && !queuedOrCharging && BossCallbacks.MaintainLocked(mob, now, startFrame, preserveMotion))
                        return;
                }
            }

            if (queuedOrCharging && (!isBoss || elapsed < ClientBossVisualAttackMaxActiveFrames))
                return;
            if (preserveMotion && (!isBoss || elapsed < ClientBossVisualAttackMaxActiveFrames))
                return;

            lock (Sync)
            {
                if (clientNetworkAttackStartFrame.TryGetValue(mob, out var startFrame))
                {
                    var lockedElapsed = GetCurrentFrame(mob) - startFrame;
                    if (lockedElapsed < ClientNetworkAttackMinActiveFrames)
                        return;
                }

                clientActiveNetworkAttackMobs.Remove(mob);
                clientBossSkillCallbackLeaseMobs.Remove(mob);
                clientNetworkAttackStartFrame.Remove(mob);
            }

            if (isBoss)
            {
                // Expiring the lease re-locks the brain but does NOT stop an already-running
                // looping action — Conjunctivius kept firing poison orbs long after the host had
                // moved on. Best-effort interrupt of the stale skill/action.
                // ONLY while the boss is alive: the final attack's lease expires seconds after
                // the killing blow, and interrupting then breaks the native death sequence the
                // victory cinematic is waiting on (Concierge froze in letterbox + paused timer).
                bool aliveForInterrupt;
                try { aliveForInterrupt = !mob.destroyed && mob.life > 0; }
                catch { aliveForInterrupt = false; }
                // A guarded native outro can still be waiting at 1 HP.
                if (aliveForInterrupt && ShouldProcessClientVisualState(mob))
                    Bosses.BossReflection.TryInterruptMobSkills(mob);
            }
        }

        private static void UpdateClientMobAiAuthority(Mob mob)
        {
            // Let the cine script drive the boss during a locally active boss-intro cinematic;
            // locking resumes on the first update after the cine ends (BossEntrance has forgotten the old lock).
            if (ModEntry.IsLocalBossIntroCineActive() && BossSyncHelpers.IsBossMob(mob))
                return;

            if (mob == null)
                return;
            mob = KnownReplica(mob);
            if (GuestOwns(mob) || BornInGuestFight(mob))
            {
                FreeOwnedMob(mob);
                return;
            }

            RefreshClientNetworkAttackState(mob);
            var queuedOrCharging = HasLocalQueuedOrChargingSkill(mob);
            var networkAttackActive = IsClientNetworkAttackActive(mob);

            if (queuedOrCharging)
            {
                // A host-selected native skill may need the brain unlocked while it is being
                // queued/charged. Once the action is running, lock the decision-making brain again:
                // the native action/physics can finish, but the replica cannot independently pick a
                // second target/skill and diverge from the host during an online-latency window.
                TryUnlockClientMobAiAuthority(mob);
                TryRepairClientMobAttackTarget(mob);
                return;
            }

            TryLockClientMobAiAuthority(mob);
            if (networkAttackActive)
                TryRepairClientMobAttackTarget(mob);
        }

        /// <summary>
        /// Host HP thresholds can start transformations or scripted dialogue without a separate
        /// attack packet. Give the client boss a short bounded presentation lease so those native
        /// callbacks can run; host transform, HP, targeting and death remain authoritative.
        /// </summary>
        private static void MarkClientBossPresentationLease(Mob mob)
        {
            if (mob == null || !BossSyncHelpers.IsBossMob(mob))
                return;

            if (IsClientBossSkillCallbackLeaseActive(mob))
                BossCallbacks.Presentation.Add();
            MarkClientNetworkAttackActive(mob);
        }

        private static void TryRepairClientMobAttackTarget(Mob mob)
        {
            if (mob == null)
                return;
            if (!IsMobHostileToPlayers(mob))
                return;

            TryClearClientMobInvalidPlayerTargets(mob);
            if (TryGetCurrentClientAttackTarget(mob, out _))
                return;

            var detected = ResolveDetectedClientTargetEntity(mob);
            if (detected == null)
                return;

            try
            {
                if (!ReferenceEquals(mob.aTarget, detected))
                    mob.setAttackTarget(detected);
            }
            catch { }
        }

        private static bool TryClearClientMobInvalidPlayerTargets(Mob mob)
        {
            if (mob == null)
                return false;

            var cleared = false;

            try
            {
                var at = mob.aTarget;
                if (at != null && IsKnownPlayerEntity(at) && !IsPreservablePlayerCombatTargetForMob(mob, at))
                {
                    // Mob.fixedUpdate can put a downed nemesis back mid-charge. Leave the living
                    // object for native aim until TryRepair finds a replacement. It still fails
                    // every acquisition and damage check. OldMobSkill enemies keep their interrupt.
                    if (BossSyncHelpers.IsBossMob(mob) && !at.destroyed && at.life > 0 &&
                        HasLocalQueuedOrChargingSkill(mob))
                        return false;
                    mob.setAttackTarget(null);
                    cleared = true;
                }
            }
            catch { }

            try
            {
                var nt = mob.nemesisTarget;
                if (nt != null && IsKnownPlayerEntity(nt) && !IsPreservablePlayerCombatTargetForMob(mob, nt))
                {
                    mob.setNemesisTarget(null);
                    cleared = true;
                }
            }
            catch { }

            return cleared;
        }

        private static void TryLockClientMobAiAuthority(Mob mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                if (!clientAiLockedMobs.Add(mob))
                    return;
            }

            try
            {
                mob.lockAiS(ClientAiAuthorityLockDurationSeconds);
            }
            catch
            {
            }
        }

        private static void TryUnlockClientMobAiAuthority(Mob mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                if (!clientAiLockedMobs.Remove(mob))
                    return;
            }

            try
            {
                mob.unlockAi();
            }
            catch
            {
            }
        }

        private static void TryAssignHostAttackTarget(Mob mob)
        {
            if (mob == null || !IsMobHostileToPlayers(mob))
                return;

            bool hasTarget = TryGetCurrentHostAttackTarget(mob, out var existingTarget);
            var engagement = HostEngagement.Current;
            var contact = existingTarget;
            if (!hasTarget) TryGetCurrentHostNemesisTarget(mob, out contact);
            int currentUser = ResolveHostTargetUserId(contact, LobbySession.NetRef?.id ?? 0);
            RefreshHostContactAttackState(mob, currentUser);
            engagement.Observe(mob, existingTarget, currentUser);
            var challenge = engagement.Challenger(mob, contact);
            if (challenge == null && hasTarget)
            {
                // Retention is deliberately MUCH more permissive than acquisition. Testing the
                // current target against the acquire gate re-selected every single frame the target
                // sat outside the facing cone — which is most frames during a real fight — so mobs
                // flipped between players, turned around mid-approach and swung at nothing.
                // Vanilla does not drop aggro because an enemy turned its head; neither do we.
                if (existingTarget == null ||
                    IsPlayerCombatTargetStillRelevant(mob, existingTarget))
                {
                    return;
                }
            }

            // Both proximity and a damage challenge must wait for vanilla to finish
            // elite teleports, charges, stuns and scripted locks.
            if (HasLocalQueuedOrChargingSkill(mob))
                return;
            try
            {
                if (mob.aiLocked())
                    return;
            }
            catch
            {
                return;
            }

            Entity? selected = challenge;
            if (selected == null && (!TryResolveDetectedHostCombatTarget(mob, out selected) || selected == null))
                return;

            try
            {
                if (ReferenceEquals(mob.aTarget, selected))
                    return;

                // Hard backstop against oscillation. Even if some other path decides a mob should
                // reconsider, it cannot actually switch players more often than this. Without it a
                // single mis-scoped check flips every hostile mob every frame, which reads as
                // enemies running the wrong way and attacking empty air.
                if (!TryBeginHostTargetSwitch(mob))
                    return;

                if (challenge != null)
                    TrySetHostCombatTargetExact(mob, selected, allowUnlockStaleAi: false);
                else
                    mob.setAttackTarget(selected);
                if (ReferenceEquals(mob.aTarget, selected))
                    engagement.Observe(mob, selected, ResolveHostTargetUserId(selected, LobbySession.NetRef?.id ?? 0));
            }
            catch
            {
            }
        }

        /// <summary>Minimum frames a mob must keep a player target before it may switch again.</summary>
        private const double HostTargetSwitchCooldownFrames = 45.0;

        private static readonly ConditionalWeakTable<Mob, TargetWindow> s_hostLastTargetSwitchFrame = new();

        private static bool TryBeginHostTargetSwitch(Mob mob)
        {
            try
            {
                var now = GetCurrentFrame(mob);
                if (!double.IsFinite(now))
                    return true;

                var window = s_hostLastTargetSwitchFrame.GetOrCreateValue(mob);
                bool cooling = now >= window.Last && now - window.Last < HostTargetSwitchCooldownFrames;
                if (cooling)
                {
                    // The filtered helper has already discarded this reference. Null,
                    // range loss and a missed facing cone are not hard invalidations.
                    if (window.UsedBypass || !IsHardInvalidPlayerTargetEntity(mob.aTarget) ||
                        HostEngagement.Scripted(mob))
                        return false;
                }
                window.UsedBypass = cooling;
                window.Last = now;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool HasValidLivingPlayerCombatTarget(Mob mob)
        {
            if (mob == null)
                return false;

            if (TryGetCurrentHostAttackTarget(mob, out _))
                return true;
            if (TryGetCurrentHostNemesisTarget(mob, out _))
                return true;

            return false;
        }

        private static bool TryGetCurrentHostAttackTarget(Mob mob, out Entity target)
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

        private static bool TryGetCurrentHostNemesisTarget(Mob mob, out Entity target)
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

        private static bool TryGetAlternateCurrentHostCombatTarget(Mob mob, Entity? excludedTarget, out Entity target)
        {
            target = null!;
            if (mob == null)
                return false;

            if (TryGetCurrentHostAttackTarget(mob, out var attackTarget) &&
                !ReferenceEquals(attackTarget, excludedTarget))
            {
                target = attackTarget;
                return true;
            }

            if (TryGetCurrentHostNemesisTarget(mob, out var nemesisTarget) &&
                !ReferenceEquals(nemesisTarget, excludedTarget))
            {
                target = nemesisTarget;
                return true;
            }

            return false;
        }

        private static bool TryRepairHostAttackTargetFromCurrentState(Mob mob)
        {
            if (mob == null)
                return false;

            if (!TryGetCurrentHostNemesisTarget(mob, out var livingNemesisTarget))
                return false;

            try
            {
                if (!ReferenceEquals(mob.aTarget, livingNemesisTarget))
                    mob.setAttackTarget(livingNemesisTarget);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool ShouldSuppressHostRetarget(Mob mob)
        {
            if (mob == null)
                return false;

            if (HasLocalQueuedOrChargingSkill(mob))
                return true;

            try
            {
                return mob.aiLocked();
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryClearHostMobInvalidPlayerTargets(Mob mob)
        {
            if (mob == null)
                return false;

            var cleared = false;

            try
            {
                var at = mob.aTarget;
                if (at != null && IsKnownPlayerEntity(at) && !IsPreservablePlayerCombatTargetForMob(mob, at))
                {
                    mob.setAttackTarget(null);
                    cleared = true;
                }
            }
            catch
            {
            }

            try
            {
                var nt = mob.nemesisTarget;
                if (nt != null && IsKnownPlayerEntity(nt) && !IsPreservablePlayerCombatTargetForMob(mob, nt))
                {
                    mob.setNemesisTarget(null);
                    cleared = true;
                }
            }
            catch
            {
            }

            return cleared;
        }

        private static void TryCollectDetectedTarget(Mob mob, Entity? candidate)
        {
            if (candidate == null)
                return;
            if (ReferenceEquals(candidate, mob))
                return;
            if (!IsAcquirablePlayerCombatTargetForMob(mob, candidate, requireDetectArea: true))
                return;

            try
            {
                if (!DoesLevelMatchCurrentIdentityLocked(mob._level))
                    return;
                if (!DoesLevelMatchCurrentIdentityLocked(candidate._level))
                    return;
            }
            catch
            {
                return;
            }

            if (!hostDetectedTargets.Contains(candidate))
                hostDetectedTargets.Add(candidate);
        }

        private static void RefreshHostContactAttackState(Mob mob, int currentTargetUserId)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                if (currentTargetUserId <= 0)
                {
                    hostLastSentContactTargetUserIdByMob.Remove(mob);
                    return;
                }

                if (!hostLastSentContactTargetUserIdByMob.TryGetValue(mob, out var sentTargetUserId))
                    return;

                if (sentTargetUserId != currentTargetUserId)
                    hostLastSentContactTargetUserIdByMob.Remove(mob);
            }
        }

        private static Entity? ResolveCurrentHostPlayerCombatTarget(Mob mob)
        {
            if (mob == null)
                return null;

            if (TryGetCurrentHostAttackTarget(mob, out var attackTarget))
                return attackTarget;
            if (TryGetCurrentHostNemesisTarget(mob, out var nemesisTarget))
                return nemesisTarget;

            return null;
        }

        internal static bool IsMobHostileToPlayers(Mob? mob)
        {
            if (mob == null)
                return false;

            try
            {
                var level = mob._level;
                var mobTeam = mob._team;
                if (level == null || mobTeam == null)
                    return false;

                return ReferenceEquals(mobTeam, level.teamMob);
            }
            catch
            {
                return false;
            }
        }

        private static int ResolveHostTargetUserId(Entity? target, int localUserId)
        {
            if (target == null || localUserId <= 0)
                return 0;
            if (ModEntry.IsEntityDownedForCombat(target))
                return 0;

            var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null && ReferenceEquals(target, localHero))
                return localUserId;

            var gameHero = ModCore.Modules.Game.Instance?.HeroInstance;
            if (gameHero != null && ReferenceEquals(target, gameHero))
                return localUserId;

            for (int i = 0; i < ModEntry.clients.Length; i++)
            {
                var clientId = ModEntry.clientIds[i];
                var client = ModEntry.clients[i];
                if (clientId <= 0 || client == null)
                    continue;

                if (ReferenceEquals(target, client))
                    return clientId;
            }

            return 0;
        }

        private static Entity? ResolveHostPlayerCombatEntity(int userId)
        {
            var net = LobbySession.NetRef;
            if (!IsHost(net) || userId <= 0)
                return null;

            var localId = net!.id;
            if (userId == localId)
            {
                var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                return localHero != null && IsPreservablePlayerCombatTargetEntity(localHero) ? localHero : null;
            }

            if (!ModEntry.TryGetClientIndex(localId, userId, out var index))
                return null;

            var client = ModEntry.clients[index];
            return client != null && IsPreservablePlayerCombatTargetEntity(client) ? client : null;
        }

        private static void TryApplyHostMobHitCombatRefresh(Mob mob, int attackerUserId, int previousLife,
            int currentLife, bool replaySpecialHit, Entity? before)
        {
            if (mob == null || attackerUserId <= 0)
                return;
            if (currentLife <= 0)
            {
                HostEngagement.Current.Forget(mob);
                return;
            }

            var attacker = ResolveHostPlayerCombatEntity(attackerUserId);
            if (attacker == null || !IsPreservablePlayerCombatTargetForMob(mob, attacker))
                return;

            // A detached remote KingSkin is safe as an attack target but is not a safe key for all
            // vanilla threat/elite state containers. More importantly, no hit callback may rewrite
            // targets while either player is downed: that exact transition made mobs stop after the
            // survivor's first hit. The normal host update repairs a missing aTarget afterward.
            if (ModEntry.HasAnyPlayerDownedForCombat())
                return;

            var threatDelta = System.Math.Max(0, previousLife - currentLife);
            if (attacker is KingSkin)
            {
                // Only book the applied damage here. Selection runs after the entire
                // hit batch, outside damage callbacks and the registry lock.
                HostEngagement.Current.Hit(mob, attackerUserId, attacker, threatDelta, before);
                return;
            }
            if (HasLocalQueuedOrChargingSkill(mob))
                return;

            try
            {
                if (threatDelta > 0)
                    mob.addThreat(attacker, threatDelta, HaxeProxy.Runtime.Ref<double>.Null);
                else if (!replaySpecialHit)
                    return;

                mob.updateThreat();
            }
            catch
            {
                // Threat refresh is optional. Never fall back to force-setting attack/nemesis state
                // from inside damage application; vanilla will reacquire on its next update.
            }
        }

        private static bool TryResolveDetectedHostCombatTarget(Mob mob, out Entity selected)
        {
            selected = null!;
            if (mob == null)
                return false;

            lock (Sync)
            {
                hostDetectedTargets.Clear();
                try
                {
                    TryCollectDetectedTarget(mob, ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance);

                    for (int i = 0; i < ModEntry.clients.Length; i++)
                    {
                        if (ModEntry.clientIds[i] <= 0)
                            continue;

                        TryCollectDetectedTarget(mob, ModEntry.clients[i]);
                    }

                    if (hostDetectedTargets.Count == 0)
                        return false;

                    try
                    {
                        var currentNemesis = mob.nemesisTarget;
                        if (currentNemesis != null && hostDetectedTargets.Contains(currentNemesis))
                        {
                            selected = currentNemesis;
                            return true;
                        }
                    }
                    catch
                    {
                    }

                    try
                    {
                        var currentTarget = mob.aTarget;
                        if (currentTarget != null && hostDetectedTargets.Contains(currentTarget))
                        {
                            selected = currentTarget;
                            return true;
                        }
                    }
                    catch
                    {
                    }

                    var mx = GetWorldX(mob);
                    var my = GetWorldY(mob);
                    var bestDistSq = double.MaxValue;

                    for (int i = 0; i < hostDetectedTargets.Count; i++)
                    {
                        var candidate = hostDetectedTargets[i];
                        if (candidate == null)
                            continue;

                        var dx = GetWorldX(candidate) - mx;
                        var dy = GetWorldY(candidate) - my;
                        var distSq = dx * dx + dy * dy;
                        if (distSq < bestDistSq)
                        {
                            bestDistSq = distSq;
                            selected = candidate;
                        }
                    }

                    return selected != null;
                }
                finally
                {
                    hostDetectedTargets.Clear();
                }
            }
        }

        private static Entity? ResolveMobAttackTargetEntity(Mob mob, Entity? explicitTarget)
        {
            if (explicitTarget != null && IsPreservablePlayerCombatTargetForMob(mob, explicitTarget))
                return explicitTarget;

            try
            {
                if (mob.aTarget != null && IsPreservablePlayerCombatTargetForMob(mob, mob.aTarget))
                    return mob.aTarget;
            }
            catch
            {
            }

            try
            {
                if (mob.nemesisTarget != null && IsPreservablePlayerCombatTargetForMob(mob, mob.nemesisTarget))
                    return mob.nemesisTarget;
            }
            catch
            {
            }

            if (TryResolveDetectedHostCombatTarget(mob, out var detectedTarget))
                return detectedTarget;

            return null;
        }

        internal static bool IsEntityOnCurrentCombatIdentity(Entity? entity)
        {
            if (entity == null)
                return false;

            try
            {
                lock (Sync)
                {
                    return DoesLevelMatchCurrentIdentityLocked(entity._level);
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool IsPreservablePlayerCombatTargetEntity(Entity entity)
        {
            if (entity == null)
                return false;
            if (IsCorpseLikeCombatTargetEntity(entity))
                return false;
            if (!IsKnownPlayerEntity(entity))
                return false;
            if (IsHardInvalidPlayerTargetEntity(entity))
                return false;

            return true;
        }

        private static bool IsInvalidPlayerTargetEntity(Entity? entity)
        {
            return IsHardInvalidPlayerTargetEntity(entity);
        }

        private static bool IsPreservablePlayerCombatTargetForMob(Mob mob, Entity entity)
        {
            if (mob == null || entity == null)
                return false;
            if (!IsPreservablePlayerCombatTargetEntity(entity))
                return false;

            try
            {
                if (!mob.isOpponent(entity))
                    return false;
            }
            catch
            {
                return false;
            }

            // Preserve a living opponent even when it is temporarily unhittable (roll i-frames,
            // shield/parry windows, revive protection, etc.). canBeHitBy is an acquisition/attack
            // check, not a reason to erase the mob's long-lived target; clearing it here is what made
            // mobs lose the surviving player immediately after that player attacked while a teammate
            // was downed.
            return true;
        }

        private static void TraceTargetAcquireRejected(Mob mob, Entity entity, string reason)
        {
            if (!MobSyncTrace.Enabled)
                return;

            MobSyncTrace.LogTargetAcquire(
                GetMobRuntimeClassKeySafe(mob),
                IsRemotePlayerCombatShell(entity),
                reason);
        }

        /// <summary>
        /// True when this entity is a remote player's networked shell rather than the local Hero.
        /// </summary>
        private static bool IsRemotePlayerCombatShell(Entity? entity)
        {
            if (entity == null)
                return false;

            var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null && ReferenceEquals(entity, localHero))
                return false;

            for (int i = 0; i < ModEntry.clients.Length; i++)
            {
                var client = ModEntry.clients[i];
                if (client != null && ReferenceEquals(entity, client))
                    return true;
            }

            return false;
        }

        internal static bool IsAcquirablePlayerCombatTargetForMob(Mob mob, Entity entity, bool requireDetectArea = false)
        {
            if (!IsPreservablePlayerCombatTargetForMob(mob, entity))
                return false;

            // The remote player is a GhostKing (KingSkin), not a Hero. canBeDetected/canBeHitBy are
            // Hero-shaped vanilla checks — canBeHitBy is hooked for Hero only, and canBeDetected is
            // not hooked at all — so asking them about a KingSkin can reject a perfectly valid,
            // living target and leave the second player permanently un-aggroed. Use the mod's own
            // liveness rules for the shell instead; the detect-area test below still applies.
            var remoteShell = IsRemotePlayerCombatShell(entity);
            if (remoteShell)
            {
                if (IsHardInvalidPlayerTargetEntity(entity))
                {
                    TraceTargetAcquireRejected(mob, entity, "remote_shell_invalid");
                    return false;
                }
            }
            else
            {
                try
                {
                    if (!entity.canBeDetected())
                    {
                        TraceTargetAcquireRejected(mob, entity, "canBeDetected");
                        return false;
                    }
                    if (!entity.canBeHitBy(mob))
                    {
                        TraceTargetAcquireRejected(mob, entity, "canBeHitBy");
                        return false;
                    }
                }
                catch
                {
                    return false;
                }
            }

            if (!requireDetectArea)
                return true;

            try
            {
                if (mob.inDetectArea(entity))
                    return true;
            }
            catch
            {
                return false;
            }

            // inDetectArea is a facing-dependent cone, so it alone can never see a player standing
            // behind a mob. Vanilla still aggros the LOCAL hero from behind because the game has
            // other acquisition routes — noise, threat, ambient wake — that only ever consider
            // game.hero. The remote player has no such routes: this gate is its only way in, so a
            // cone-only test made the second player permanently sneak-proof.
            //
            // Close proximity stands in for those missing routes. Kept deliberately tight, and
            // tighter vertically than horizontally, so it approximates "same platform, right next
            // to me" rather than aggro through floors or across a room.
            if (remoteShell && IsRemotePlayerWithinProximityAggro(mob, entity))
                return true;

            TraceTargetAcquireRejected(mob, entity, "inDetectArea");
            return false;
        }

        /// <summary>Horizontal reach of the remote-player proximity fallback (~6 tiles).</summary>
        private const double RemotePlayerProximityAggroRangeXPx = 24.0 * 6.0;

        /// <summary>Vertical reach, kept short so mobs do not notice players through floors.</summary>
        private const double RemotePlayerProximityAggroRangeYPx = 24.0 * 2.5;

        /// <summary>
        /// Retention envelope. Wider than the acquire ranges on purpose: the gap between acquiring
        /// and losing a target is what stops a mob oscillating between two players standing at
        /// similar distances.
        /// </summary>
        private const double PlayerTargetRetentionRangeXPx = 24.0 * 14.0;

        private const double PlayerTargetRetentionRangeYPx = 24.0 * 6.0;

        private static bool IsWithinRangeBox(Mob mob, Entity entity, double rangeX, double rangeY)
        {
            try
            {
                var dx = GetWorldX(entity) - GetWorldX(mob);
                var dy = GetWorldY(entity) - GetWorldY(mob);
                if (!double.IsFinite(dx) || !double.IsFinite(dy))
                    return false;

                return System.Math.Abs(dx) <= rangeX && System.Math.Abs(dy) <= rangeY;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Whether a mob should keep fighting its current player target. Only a target that is
        /// genuinely gone — dead, downed, off-level, or well outside the retention box — releases
        /// the mob to re-select.
        /// </summary>
        private static bool IsPlayerCombatTargetStillRelevant(Mob mob, Entity entity)
        {
            if (IsHardInvalidPlayerTargetEntity(entity))
                return false;

            try
            {
                if (mob.inDetectArea(entity))
                    return true;
            }
            catch
            {
                // If the game cannot answer, keep the existing target rather than thrash.
                return true;
            }

            return IsWithinRangeBox(mob, entity, PlayerTargetRetentionRangeXPx, PlayerTargetRetentionRangeYPx);
        }

        private static bool IsRemotePlayerWithinProximityAggro(Mob mob, Entity entity)
        {
            return IsWithinRangeBox(mob, entity, RemotePlayerProximityAggroRangeXPx, RemotePlayerProximityAggroRangeYPx);
        }

        private static bool IsHardInvalidPlayerTargetEntity(Entity? entity)
        {
            var safeEntity = entity;
            if (safeEntity == null)
                return false;
            if (IsCorpseLikeCombatTargetEntity(safeEntity))
                return true;
            if (!IsKnownPlayerEntity(safeEntity))
                return false;
            if (ModEntry.IsEntityDownedForCombat(safeEntity))
                return true;
            if (!IsEntityOnCurrentCombatIdentity(safeEntity))
                return true;

            try
            {
                return safeEntity.destroyed || safeEntity.life <= 0 || !safeEntity._targetable;
            }
            catch
            {
                return true;
            }
        }

        private static bool IsCorpseLikeCombatTargetEntity(Entity? entity)
        {
            return entity is HeroDeadCorpse || entity is dc.en.deco.DeadCorpse;
        }


        private static bool IsKnownPlayerEntity(Entity? entity)
        {
            if (entity == null)
                return false;

            if (entity is Hero || entity is KingSkin)
                return true;

            var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null && ReferenceEquals(entity, localHero))
                return true;

            for (int i = 0; i < ModEntry.clients.Length; i++)
            {
                var client = ModEntry.clients[i];
                if (client != null && ReferenceEquals(entity, client))
                    return true;
            }

            return false;
        }

    }
}
