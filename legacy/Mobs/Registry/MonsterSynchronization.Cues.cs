using System;
using System.Collections.Generic;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.death;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // The wind-ups of the host's enemies on this screen. A blow must never come before its wind-up, and a wind-up that the game
    // refuses here must at least be seen. This folder sorts behind RegistryCore, so the closure that OptClient binds keeps its name.
    public partial class MobsSynchronization
    {
        // How long the blow of a wind-up that this screen has skipped can take to come. The longest wind-up is 2 s.
        private const double MissedTellFrames = 300;
        // A wind-up that is older than this belongs to an attack that the host has broken off.
        private const double StaleChargeFrames = 12;

        // By the id of the enemy: the attack whose wind-up this screen has skipped, because the enemy slept here or stood in the player's
        // ice. An attack without a cue for its wind-up is none of these. An enemy that starts a skill by itself (ShopMimic #18885, Mimic
        // #20641) sends only the blow, and the host's animation shows the wind-up.
        private static readonly Dictionary<int, (string Skill, double Until)> s_missedTells = new();

        private static void MissTell(Mob mob, string cue)
        {
            if (cue.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal) && TryGetMobSyncId(mob, out int id))
                s_missedTells[id] = (cue[OldSkillPreparePacketPrefix.Length..].Trim(), GetCurrentFrame(mob) + MissedTellFrames);
        }

        // The brain of a replica is locked. So nothing here writes what the host's brain writes while it chooses an attack, or what an
        // attack of its own leaves for the next one. The skill would read an empty field, and the game ends on that, or it would take the
        // life of a player whom this enemy does not hold here. Such a cue is refused before it takes a lease, a charge or a lock, so it
        // leaves nothing behind. The host's poses show the attack. What this screen knows as well is filled in instead.
        private static bool CueIsHollow(Mob mob, string cue)
        {
            var skill = CuedSkill(cue);
            try
            {
                switch (mob)
                {
                    // Where he comes out of the smoke. #7490 looks for the place, #28918 goes there.
                    case TimeKeeperBot automaton when skill == "smokeBomb": return automaton.smokebombDest == null;
                    // The mushroom in his hand (#28476). The host sends only the blow of the throw (#28486).
                    case Pitcher yeeter when skill == "throwHardy": return yeeter.tHardy == null;
                    // The player in her hand (#29907). While she revives this one, that scene owns her.
                    case Queen queen: return QueenRevival.Runs() || skill == "throwHero" && queen.grabbedHero == null;
                    // It takes 90 % of the life of the player he chokes, and #30208 does not ask whether he does. His souls are gone all the same.
                    case Death death when skill == "soulUltimate" && !death.isChokingHero:
                        if (cue.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal)) death.resetSoulLevel();
                        return true;
                    // Only her second level starts the timer that ends the ring of swords (#30052). The third one ends in a scene of the host.
                    case TimeKeeper keeper when skill == "levelUpRadius" && keeper.bossLevel < 2:
                        keeper.bossLevel = 2;
                        return false;
                    default: return false;
                }
            }
            catch (Exception) { return true; } // a retired proxy
        }

        private static string CuedSkill(string cue)
        {
            int prefix = cue.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal) ? OldSkillPreparePacketPrefix.Length :
                cue.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal) ? OldSkillChargeCompletePacketPrefix.Length :
                cue.StartsWith(OldSkillExecutePacketPrefix, StringComparison.Ordinal) ? OldSkillExecutePacketPrefix.Length : 0;
            return cue[prefix..].Trim();
        }

        // A block frees the Automaton inside movement, before #1130:238 asks its brain for another attack.
        // Reveal (#7499) can choose a dash even with the lock. Only guard preparation so a cued skill can finish.
        private static bool ShouldBlockClientPreparation(NetNode? net, Mob? owner, OldSkill? skill)
        {
            if (owner is not TimeKeeperBot bot) return ShouldBlockAutonomousClientBossSkill(net, owner);
            if (!IsClient(net) || !IsSyncMob(bot) || GuestOwns(bot) ||
                IsClientNetworkAttackReplayAllowed(bot) || IsClientNetworkQueuedAttackAllowed(bot)) return false;

            // #7490 has already written the destination. Never lend it to a later cue, or take it from
            // a bomb already charging (#28918). #7493 can overwrite the count during this very step.
            if (skill?.id?.ToString() == "smokeBomb")
            {
                if (skill.chargeF <= 0) bot.smokebombDest = null;
            }
            else
            {
                bot.dashCount = 1;
                // #7499 played slashStart before asking. Let even an unchanged host pose replace it.
                lock (Sync) clientLastAppliedAnimPayloadByMob.Remove(KnownReplica(bot));
            }
            return true;
        }

        // What only the host's brain counts or ends. Without it the replica would go on for good.
        private static (dc.tool.CPoint? Point, int X, int Y) EndForTheHost(Mob self)
        {
            try
            {
                switch (self)
                {
                    // Every dash has a cue of its own, so the one that runs here is the last. #7452 counts down to 0 and has missed it at -1.
                    case TimeKeeper keeper:
                        keeper.curDashAttk = 1;
                        KeepLocked(keeper);
                        break;
                    // #7494 turns around and plays slashStart even if the next preparation fails.
                    case TimeKeeperBot bot when !GuestOwns(bot):
                        bot.dashCount = 1;
                        KeepLocked(bot);
                        // A host smoke cue can arrive while a dash is still moving here. On a block
                        // #7490:465-471 edits the very point #28918 will use, before we can refuse.
                        if (bot.smokebombDest is { } place && bot.smokebomb?.chargeF > 0)
                            return (place, place.cx, place.cy);
                        break;
                    case Queen queen: KeepLocked(queen); break;
                    // She has landed on the host's screen. Here she has not, if her flight has found no wall, and she hurts whom she touches.
                    case AmazonBrutal { spinning: true } kleio when !GuestOwns(kleio) && !SpinsAtHost(kleio):
                        kleio.spinning = false;
                        break;
                }
            }
            catch (Exception) { /* a retired proxy */ }
            return default;
        }

        // The game itself frees the brain: at the end of a dash (#7452, #7494), of a level (#7455) and of the revival (#13061). In that scene a
        // change of her life does it too. The memory of the lock knows nothing of it.
        private static void KeepLocked(Mob mob)
        {
            if (mob.aiLocked()) return;
            bool held = mob is Queen && QueenRevival.Runs();
            if (!held)
            {
                if (mob is Boss && ModEntry.IsLocalBossIntroCineActive()) return;
                lock (Sync) held = clientAiLockedMobs.Contains(mob);
            }
            if (held) mob.lockAiS(ClientAiAuthorityLockDurationSeconds);
        }

        // The wind-up has a clip of its own, and it can come later than the blow.
        private static bool SpinsAtHost(Mob mob)
        {
            string? clip;
            lock (Sync) clip = clientMobTargets.TryGetValue(mob, out var target) ? target.AnimPayload : null;
            return string.IsNullOrEmpty(clip) || !TryGetParsedAnimPayloadCached(clip, out var pose) || pose.Group is "spinAtk" or "wallJump";
        }

        // The wind-up of the next attack has come.
        private static void ForgetMissedTell(Mob mob)
        {
            if (s_missedTells.Count != 0 && TryGetMobSyncId(mob, out int id)) s_missedTells.Remove(id);
        }

        // The host's enemy begins this attack now. The skill of the replica can still be busy with the last one: its cooldown began when
        // that cue came, and no two cues are equally late. An enemy strikes again as soon as it can, so one frame decided whether the
        // game took the wind-up (OldSkill.isReady #1515). The end of a cooldown tells its owner, as it would a moment later.
        private static void ReadyForCue(Mob mob, string skillId, OldSkill skill)
        {
            try
            {
                double full = skill.chargeMaxF * skill.chargeMul;
                if (skill.chargeF > 0 && !BossSyncHelpers.IsBossMob(mob) && full - skill.chargeF >= StaleChargeFrames)
                {
                    // The replica has taken this attack out of its own queue, before the pause of the host's enemy was over. The wind-up
                    // runs already, and only its end has to wait for the host's. Behind the hit frame it is too late for that.
                    if (TookFromQueue(mob, skillId))
                    {
                        if (!skill.attackAnimDone) skill.chargeF = full;
                    }
                    else skill.resetCharge();
                }
                if (skill.coolDownF > 0) skill.resetCoolDown();
            }
            catch (Exception) { return; } // the game decides as before
        }

        private static bool TookFromQueue(Mob mob, string skillId)
        {
            lock (Sync)
                return clientQueuedOldSkillMarkers.TryGetValue(RegisteredReplica(mob), out var runs) && runs.TryGetValue(skillId, out var run) && run.Taken;
        }

        // The game has not taken the wind-up. Without this the player saw nothing, or saw it late.
        private static void RefuseCue(Mob mob, string skill, OldSkill? native)
        {
            // It runs already, out of the queue of the replica.
            if (native != null && TryGetChargingOldSkillId(mob, out var charging) && string.Equals(charging, skill, StringComparison.Ordinal)) return;
            MobSyncTrace.Attacks.Refused.Add();
            ReleaseCue(mob);
        }

        // An attack that is marked as running keeps the host's animation away for a third of a second. This one does not run here.
        private static void ReleaseCue(Mob mob)
        {
            if (BossSyncHelpers.IsBossMob(mob) || HasLocalQueuedOrChargingSkill(mob)) return;
            lock (Sync)
            {
                clientActiveNetworkAttackMobs.Remove(mob);
                clientNetworkAttackStartFrame.Remove(mob);
            }
            TryLockClientMobAiAuthority(mob);
        }

        // A blow whose wind-up this screen has skipped: the enemy was asleep here when it began, or stood in the player's ice. It can be
        // seen, but it hurts nobody on this screen. A boss runs its attacks by patterns of its own.
        private static Mob? Unannounced(Mob mob, string skill, OldSkill native)
        {
            if (s_missedTells.Count == 0 || !TryGetMobSyncId(mob, out int id) || !s_missedTells.TryGetValue(id, out var missed)) return null;
            bool late = GetCurrentFrame(mob) > missed.Until;
            if (late || string.Equals(missed.Skill, skill, StringComparison.Ordinal)) s_missedTells.Remove(id);
            else return null;
            try
            {
                if (late || BossSyncHelpers.IsBossMob(mob) || BossPartRoster.IsPart(mob) || !(native.chargeMaxF > 0)) return null;
            }
            catch (Exception) { return null; }
            MobSyncTrace.Attacks.Silent.Add();
            return mob;
        }
    }
}
