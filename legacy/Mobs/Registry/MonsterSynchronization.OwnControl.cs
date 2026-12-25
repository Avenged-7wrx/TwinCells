using System;
using System.Collections.Generic;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.death;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // What GuestStrikes.Control.cs asks of the replicas. This folder sorts behind RegistryCore, so the closure that OptClient binds
    // keeps its name.
    public partial class MobsSynchronization
    {
        private const int Stun = 8, Freeze = 23, Thaw = 133, Shield = 28;

        // The next keyframe with this enemy's effects is applied in full, even if it reads like the last one.
        internal static void ForgetAppliedAffects(int id)
        {
            lock (Sync) clientLastAppliedHostAffectPayloadBySyncId.Remove(id);
        }

        // The host has refused the guest's own effects, or will never answer. What his last keyframe names is his and stays.
        internal static void DropControl(Mob owner, int id, int ids)
        {
            string? payload;
            lock (Sync) payload = clientMobTargets.TryGetValue(owner, out var target) ? target.StatePayload : null;
            // No native call on an enemy that sleeps here. The full keyframe that wakes it settles this.
            if (IsMobCulledLocally(owner))
            {
                ForgetAppliedAffects(id);
                return;
            }
            var named = string.IsNullOrEmpty(payload) ? null : ParseAffectStatePayload(payload);
            suppressClientAffectDirtyDepth++;
            try
            {
                if (NativeDeathCompleted(owner)) return;
                for (int i = 0; i < CombatRecord.Controls.Length; i++)
                    if ((ids & 1 << i) != 0 && named?.Contains(CombatRecord.Controls[i]) != true) End(owner, CombatRecord.Controls[i]);
            }
            catch (Exception) { /* A retired proxy. The effect runs out by its own time. */ }
            finally { suppressClientAffectDirtyDepth--; }

            static void End(Mob owner, int affect)
            {
                if (!owner.hasAffect(affect)) return;
                // A thawed enemy stumbles and is slow (#1080). This one was never frozen.
                bool frozen = affect == Freeze, stunned = frozen && owner.hasAffect(Stun), slow = frozen && owner.hasAffect(Thaw);
                owner.removeAllAffects(affect);
                if (!frozen) return;
                if (!stunned) owner.removeAllAffects(Stun);
                if (!slow) owner.removeAllAffects(Thaw);
            }
        }

        // The control that a keyframe names. It lasts until one does not, and every one of them renews its time. So only a host who
        // has nothing to say any more lets it run out. The host's enemy has already resisted, and Mob.setAffectS (#1081) would
        // count each petrify as one more here. The Imp (#20340) counts every call of its own setAffectS and takes no third one within
        // 15 s, so only the first keyframe of an effect makes one, as the host's enemy has counted one. A short stun of the guest can
        // have run out here before that keyframe comes. Then his Imp counts two for it and may refuse his next one (accepted).
        private static void InstallControl(Mob mob, int affect)
        {
            try
            {
                if (!mob.hasAffect(affect))
                {
                    // The guest has just broken this ice. The host's ice breaks when the strike arrives.
                    if (affect == Freeze && GuestStrikes.BreaksIce(mob)) return;
                    mob.setAffectS(affect, CombatRecord.ReplicaControlSeconds, Ref<double>.Null, true);
                }
                HostAffectInstalled(mob, affect); // it ends when the room changes its owner
                // Entity.resetAllAffectToTime (#884) takes the resistance off again.
                double share = 1 - mob.getAffectResist(affect);
                if (share > 0) mob.resetAllAffectToTime(affect, CombatRecord.ReplicaControlSeconds / share);
            }
            catch (Exception) { /* A retired proxy. */ }
        }

        // The stunned replica does not play this cue. The pairing of cues and runs learns of it all the same: the replica must not
        // take the attack out of its own queue later, and an old run must not answer for the next attack.
        private static void DropControlledAttack(Mob mob, string? skillId)
        {
            CombatCounters.CcAttackDropped.Add();
            if (!string.IsNullOrWhiteSpace(skillId)) SkipCue(mob, skillId);
        }

        private static void SkipCue(Mob mob, string skillId)
        {
            MissTell(mob, skillId);
            if (skillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
                TrackClientOldSkill(mob, skillId[OldSkillPreparePacketPrefix.Length..], OldSkillRun.Step.Prepare);
            else if (skillId.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal))
                SettleClientOldSkill(mob, skillId[OldSkillChargeCompletePacketPrefix.Length..]);
            else if (!skillId.StartsWith('@'))
                TrackClientOldSkill(mob, skillId, OldSkillRun.Step.Queue);
        }

        // The attack that this enemy winds up now, or an empty text.
        internal static string WindUp(Mob mob) =>
            TryGetChargingOldSkillId(mob, out var skill) || TryGetChargingNewSkillId(mob, out skill) ? skill : "";

        // Fly.initSkills #13245. A broken bite can finish on the host *after* he accepts
        // the strike. Consume that completion once. A fresh prepare starts a new run.
        internal static void FinishBrokenBite(Mob mob) => TrackClientOldSkill(mob, "cc", OldSkillRun.Step.Execute);

        // Attacks of an enemy whose wind-up the guest has just broken on his screen. The host's enemy has struck before the strike reached it. If
        // the strike counts, it has broken the attack, as offline, and the blow is gone. If the host refuses it, the blow comes after all.
        private static readonly List<(Mob Mob, NetNode.MobAttack Cue, long Place, double Frame, bool? Refused)> s_waitingCues = new();
        // Longer than a round trip and shorter than the life of a strike without an answer. Later than that the blow would come out of nowhere.
        private const double WaitingCueFrames = 30;

        private static bool WaitForVerdict(Mob mob, in NetNode.MobAttack cue, long place)
        {
            if (!GuestStrikes.Undecided(mob, place)) return false;
            s_waitingCues.Add((mob, cue, place, GetCurrentFrame(mob), null));
            return true;
        }

        // A strike has its answer. The one behind which nothing is open any more has broken the attack.
        private static void AnswerWaitingCues(Mob owner, bool refused)
        {
            for (int i = 0; i < s_waitingCues.Count; i++)
            {
                var waiting = s_waitingCues[i];
                if (waiting.Refused == null && ReferenceEquals(RegisteredReplica(waiting.Mob), owner) && !GuestStrikes.Undecided(owner, waiting.Place))
                    s_waitingCues[i] = waiting with { Refused = refused };
            }
        }

        // In front of the attacks of this frame, and behind the verdicts.
        private static void ReplayWaitingCues()
        {
            for (int i = 0; i < s_waitingCues.Count; i++)
            {
                var (mob, cue, place, frame, refused) = s_waitingCues[i];
                bool lives;
                lock (Sync)
                    lives = cue.Generation == s_levelIdentityToken && !BirthIsDead(cue.Index) && !GuestOwns(mob) &&
                        IdToMob.TryGetValue(cue.Index, out var known) && ReferenceEquals(known, RegisteredReplica(mob));
                if (lives && GuestStrikes.Undecided(mob, place)) continue;
                s_waitingCues.RemoveAt(i--);
                if (!lives) continue;
                // He has not seen a wind-up whose blow is here already. Without it that blow hurts nobody.
                bool over = cue.SkillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal) &&
                    s_waitingCues.Exists(later => ReferenceEquals(later.Mob, mob) &&
                        later.Cue.SkillId == OldSkillChargeCompletePacketPrefix + cue.SkillId[OldSkillPreparePacketPrefix.Length..]);
                if (refused != true || over || GuestStrikes.Controls(mob, place) || !(GetCurrentFrame(mob) - frame <= WaitingCueFrames))
                {
                    DropControlledAttack(mob, cue.SkillId);
                    continue;
                }
                CombatCounters.BrokeLate.Add();
                ReplayReceivedAttack(mob, cue);
            }
        }

        // A keyframe with the same effects as the last one.
        private static void RenewControl(Mob mob, string payload)
        {
            var boss = mob as Boss;
            if (payload.Length == 0) return;
            var named = ParseAffectStatePayload(payload);
            if (named.Count == 0 && boss == null) return;
            suppressClientAffectDirtyDepth++;
            try
            {
                foreach (int affect in CombatRecord.Controls)
                    if (named.Contains(affect)) InstallControl(mob, affect);
                if (boss != null) MirrorShield(boss, named.Contains(Shield));
            }
            finally { suppressClientAffectDirtyDepth--; }
        }

        // Nothing hurts a boss with affect 28. The Concierge (#11634) and Death (#10718) have it for 2 s when they change their phase, the Collector
        // while he drinks or vanishes (#7671, #29184), the Queen after a fall and when she takes the middle of her room (#8757, #29952).
        // Only the host's strikes count, so the replica has the shield as long as a keyframe names it, whoever has given it here.
        private static void MirrorShield(Boss boss, bool named)
        {
            try
            {
                if (ModEntry.IsLocalBossIntroCineActive() || boss.life <= 0) return;
                bool has = boss.hasAffect(Shield), phase = boss is Behemoth or Death;
                if (!named)
                {
                    if (has) boss.removeAllAffects(Shield);
                }
                else if (!has) boss.setAffectS(Shield, phase ? 2 : CombatRecord.ReplicaControlSeconds, Ref<double>.Null, true);
                // The bubble blinks in its last second (#902). That of a phase ends with the host's. No keyframe tells when another shield
                // will end, so that one never blinks here.
                else if (!phase || boss.getHighestAffectDurationS(Shield) < 1)
                    boss.resetAllAffectToTime(Shield, phase ? 1 : CombatRecord.ReplicaControlSeconds);
            }
            catch (Exception) { /* A retired proxy. The shield runs out by its own time. */ }
        }

        // Five bosses roar when they change their phase. The Concierge and DookuBeast ask first whether their AI is free (#4446, #8935). The
        // replica's never is, so it stayed in its first phase for the whole fight: no roar, no shake and no shield, and none of the attacks
        // that a later phase brings (#11631: the fire, the shock wave and the leap of the Concierge). Death and the Giant do not ask for it, but
        // Death wants a target that lives (#4456), which a downed guest is not, and the Giant the health of his eye (#7891). So all four do here
        // what the host's boss has done, by the game's own call. One that has come to that by itself has nothing left to do.
        // Conjunctivius grows new tentacles in there, which come from the host, so she only roars. Her phases 2, 4 and 6 end with the last
        // tentacle, also on a replica that has got there (#7543). The others do not roar.
        internal static void FollowBossLevel(Mob mob, int level, bool changed)
        {
            if (mob is Beholder eye)
            {
                if (changed && eye.bossLevel < level && eye.bossLevel % 2 != 0) eye.onScream();
                return;
            }
            if (mob is not (Behemoth or DookuBeast or Death or Giant) || mob is not Boss boss || boss.bossLevel >= level) return;
            if (changed)
            {
                boss.bossLevel = level - 1;
                boss.bossLevelUp();
            }
            // The fight has begun without this replica. Death and the Giant catch up by themselves.
            else if (boss is Behemoth or DookuBeast)
            {
                boss.bossLevel = level;
                boss.initSkills();
            }
        }

        // The host's boss has withstood a control or not, and its keyframe says so. Of all effects a boss takes only these four from
        // it. They end when a keyframe no longer names them. What its own attack does to it on this screen, a crash into a wall for
        // example, ends by its own time.
        private static void ApplyBossControls(Mob boss, string payload)
        {
            try
            {
                if (ModEntry.IsLocalBossIntroCineActive() || boss.life <= 0) return;
                var named = ParseAffectStatePayload(payload);
                s_hostAffects.TryGetValue(boss, out var installed);
                foreach (int affect in CombatRecord.Controls)
                {
                    if (named.Contains(affect)) InstallControl(boss, affect);
                    else if (installed?.Remove(affect) == true && boss.hasAffect(affect)) boss.removeAllAffects(affect);
                }
            }
            catch (Exception) { /* A retired proxy. The effect runs out by its own time. */ }
        }
    }
}
