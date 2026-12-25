using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using dc.en;
using dc.en.inter.door;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using HaxeProxy.Runtime;
using Serilog;
using TwinCells.Difficulty;
using TwinCells.Modes.SharedLoot;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // The host owns the enemies of the room he stands in. While he is announced in another room of the floor, the guest owns the
    // ordinary enemies and elites of his own room and plays them as offline. Part 19 (CoopSyncFixes.Rooms.cs) decides when that
    // begins and ends, and tells the other PC what became of the enemies. Everything here runs on the game thread.
    // The members stay in this folder: it compiles after RegistryCore, whose closure names OptClient pins.
    public partial class MobsSynchronization
    {
        // The native map that this guest plays alone, or zero. The next map is not his before its registry stands.
        private static IntPtr s_ownedRoom;
        // Enemies that exist on the guest's PC only: his fight has built them, and they are still alive after his turn, or no row can
        // show the host's one here (LoneBirths). The host cannot take them over, so the guest fights them to the end. An id of the
        // host ends that.
        private static readonly HashSet<(IntPtr, int)> s_guestOnly = new();
        // Their brain has been looked at once since the room became the guest's.
        private static readonly HashSet<(IntPtr, int)> s_freed = new();

        private const int CountedMobMark = 190840832;
        // Which effects of an enemy a keyframe has installed. With the actor, as in ReplicaDots.
        private static readonly ConditionalWeakTable<Mob, HashSet<int>> s_hostAffects = new();
        // The last clip that the host's animation has started on an enemy.
        private sealed class HostClip { internal AnimInstance? Played; }
        private static readonly ConditionalWeakTable<Mob, HostClip> s_hostClips = new();

        internal static Action<Level>? RoomCreated;
        internal static Action<Mob>? OwnedDeath;
        // Set only in a room that this guest has played alone. True: this enemy comes from his own fight.
        internal static Func<Mob, bool>? LateBirth;
        // The first native update of an enemy that the guest owns. It is complete by then, also if his own fight has built it.
        internal static Action<Mob>? FirstOwnUpdate;

        internal static bool OwnsRoom => s_ownedRoom != IntPtr.Zero;

        // Bosses and encounter parts never change hands. Their arena keeps both players together.
        internal static bool GuestOwns(Mob? mob)
        {
            if (mob == null || s_ownedRoom == IntPtr.Zero && s_guestOnly.Count == 0 || !IsClient(LobbySession.NetRef)) return false;
            try
            {
                bool own = s_ownedRoom != IntPtr.Zero && mob._level?.HashlinkPointer == s_ownedRoom;
                return (own || IsGuestOnly(mob)) && CombatRules.Shared(mob);
            }
            catch (Exception) { return false; } // a released proxy
        }

        internal static bool IsGuestOnly(Mob mob)
        {
            if (s_guestOnly.Count == 0 || !s_guestOnly.Contains((mob.HashlinkPointer, mob.__uid))) return false;
            lock (Sync) return !MobToId.ContainsKey(mob);
        }

        internal static void KeepGuestOnly(Mob mob)
        {
            s_guestOnly.Add((mob.HashlinkPointer, mob.__uid));
            // OptClient skips the hook that would free a locked enemy, so one that becomes the guest's is unlocked here and in
            // BeginOwnedRoom.
            TryUnlockClientMobAiAuthority(mob);
        }
        internal static void ForgetGuestOnly()
        {
            s_guestOnly.Clear();
            s_usedPlans.Clear();
            s_ownPlans.Clear();
        }

        // The guest's fight can still build an enemy when his turn is over. Nobody else would ever move or hurt it.
        private static bool BornInGuestFight(Mob mob)
        {
            if (LateBirth is not { } late || OwnsRoom) return false;
            lock (Sync)
                if (MobToId.ContainsKey(mob)) return false;
            try
            {
                if (!CombatRules.Shared(mob) || !late(mob)) return false;
                KeepGuestOnly(mob);
                return true;
            }
            catch (Exception) { return false; } // a released proxy
        }

        // The guest takes the room over. What he sees at this moment stays: the damage of his unanswered strikes, and an enemy
        // that he has killed on his screen dies for good.
        internal static void BeginOwnedRoom(Level level)
        {
            var killed = new List<Mob>();
            lock (Sync)
            {
                // OptClient skips the hook that would free a locked enemy.
                foreach (var mob in new List<Mob>(clientAiLockedMobs))
                    if (CombatRules.Shared(mob)) TryUnlockClientMobAiAuthority(mob);
                foreach (var mob in trackedMobs)
                {
                    if (mob == null || mob.destroyed || !CombatRules.Shared(mob)) continue;
                    clientMobTargets.Remove(mob);
                    s_clientHitBeforeState.Remove(mob);
                    ClientMobDraw.Forget(mob);
                    clientCachedAttackTargetByMob.Remove(mob);
                    clientQueuedOldSkillMarkers.Remove(mob);
                    clientActiveNetworkAttackMobs.Remove(mob);
                    clientNetworkAttackStartFrame.Remove(mob);
                    // The clip of his turn is another one, so the first word of the returning host is never a repeat.
                    clientLastAppliedAnimPayloadByMob.Remove(mob);
                    clientLastAnimationApplyFrameByMob.Remove(mob);
                    ReleaseHostAffects(mob);
                    ForgetHostTarget(mob);
                }
                ReleaseLoneBirthsLocked();
                TakeHeldHits(level, killed);
                KillPending.HandOver(killed);
                GuestStrikes.Cut();
                s_freed.Clear();
                s_ownedRoom = level.HashlinkPointer;
            }
            RetireLoneBirths();
            foreach (var mob in killed)
                if (!NativeDeathCompleted(mob) && GuestOwns(mob)) DieNow(mob);
        }

        internal static void EndOwnedRoom()
        {
            s_ownedRoom = IntPtr.Zero;
            s_freed.Clear();
        }

        // Strikes that waited for the wire of a host who has left. Each gave the enemy its HP back.
        private static void TakeHeldHits(Level level, List<Mob> killed)
        {
            int kept = 0;
            for (int i = 0; i < s_heldClientHitCount; i++)
            {
                var hit = s_heldClientHits[i];
                bool here = false;
                try { here = !hit.Mob.destroyed && hit.Mob._level?.HashlinkPointer == level.HashlinkPointer; }
                catch (Exception) { /* a released proxy */ }
                if (here && !CombatRules.Shared(hit.Mob)) { s_heldClientHits[kept++] = hit; continue; }
                if (!here || hit.Mob.life <= 0) continue;
                if (hit.Mob.life > hit.Terms.Dmg) hit.Mob.life -= Math.Max(0, hit.Terms.Dmg);
                else if (!killed.Contains(hit.Mob)) killed.Add(hit.Mob);
            }
            Array.Clear(s_heldClientHits, kept, s_heldClientHitCount - kept);
            s_heldClientHitCount = kept;
            if (kept != 0) return;
            s_retryClientHits = false;
            s_waitForHitWire = false;
        }

        private static void HostAffectInstalled(Mob mob, int affect) => s_hostAffects.GetOrCreateValue(mob).Add(affect);
        private static void HostAffectRemoved(Mob mob, int affect)
        {
            if (s_hostAffects.TryGetValue(mob, out var installed)) installed.Remove(affect);
        }

        // A keyframe installs an effect without an end, because the next keyframe takes it away again. No keyframe comes now, and
        // an enemy that a Shielder protected could never be hurt again. What the guest's own copy has set was not installed: the
        // effects of an elite, his own burning, a shield that a neighbour still gives.
        private static void ReleaseHostAffects(Mob mob)
        {
            if (!s_hostAffects.TryGetValue(mob, out var installed)) return;
            suppressClientAffectDirtyDepth++;
            try
            {
                foreach (int affect in installed)
                {
                    if (ReplicaDots.IsOwn(mob, affect) || !mob.hasAffect(affect)) continue;
                    mob.removeAllAffects(affect);
                    ReplicaDots.Removed(mob, affect);
                }
            }
            catch (Exception) { /* It keeps the effect. */ }
            finally { suppressClientAffectDirtyDepth--; }
            s_hostAffects.Remove(mob);
        }

        private static void HostClipPlayed(Mob mob, AnimInstance? clip) => s_hostClips.GetOrCreateValue(mob).Played = clip;

        // The host's walk or idle loops without an end, and AnimManager.applyStateAnims (#1209) shows no pose of the enemy itself
        // before it is over. Marked as such a pose it stays while it fits, and gives way without a visible restart when it does not.
        // A clip that plays once ends on its own. One that the enemy's script loops is not the host's.
        private static void ReleaseHostClip(Mob mob)
        {
            if (!s_hostClips.TryGetValue(mob, out var host) || host.Played is not { } clip) return;
            host.Played = null;
            if (clip is { isStateAnim: false, plays: > 1 } && GetMobAnimManager(mob) is { } animations &&
                GetPlayedAnimInstance(animations)?.HashlinkPointer == clip.HashlinkPointer)
                clip.isStateAnim = true;
        }

        // The host's avatar can stay behind, hidden, at the door he took. Native target search finds the local hero.
        private static void ForgetHostTarget(Mob mob)
        {
            try
            {
                if (mob.aTarget is KingSkin) mob.setAttackTarget(null);
                if (mob.nemesisTarget is KingSkin) mob.setNemesisTarget(null);
            }
            catch (Exception) { /* It picks a new target after its next attack. */ }
        }

        // Called before the native update of an enemy that the guest owns. The lock and the clip of the host's replica outlive the
        // registry that knew about it, so an enemy of a room the guest has come back to can still carry them.
        private static void FreeOwnedMob(Mob mob)
        {
            TryUnlockClientMobAiAuthority(mob);
            if (!s_freed.Add((mob.HashlinkPointer, mob.__uid))) return;
            try
            {
                if (mob.getAiLockS() > ClientAiAuthorityLockDurationSeconds / 2) mob.unlockAi();
            }
            catch (Exception) { /* Its own script holds it. */ }
            try { ReleaseHostClip(mob); }
            catch (Exception) { /* Its next attack ends the clip. */ }
            try { FirstOwnUpdate?.Invoke(mob); }
            catch (Exception error) { Log.Warning(error, "[MobSync] An enemy of the guest's own fight keeps its unscaled health"); }
        }

        private static void DieNow(Mob mob)
        {
            try
            {
                mob.life = 0;
                mob.onDie();
            }
            catch (Exception error) { Log.Warning(error, "[MobSync] A death at the change of a room's owner failed"); }
        }

        // The partner has killed this enemy in a room where this player was not. The enemy is gone from here as well, and its loot
        // lies where it stood. In Shared Loot the partner's own drops were the shared ones, so only the personal loot is left here.
        // No native death: its effects belong to the player who fought, and it is not safe for an enemy that has never been awake.
        internal static void TakeAway(Mob mob, bool loot)
        {
            var level = mob._level;
            lock (Sync)
            {
                if (MobToId.TryGetValue(mob, out int id) && id > 0 && IsClient(LobbySession.NetRef)) AcceptClientDeathLocked(id);
            }
            if (loot)
            {
                try
                {
                    SharedLootRun.KeepPersonalDrops(mob);
                    if (mob.loots is { length: > 0 } drops) level.dropMobLoots(mob.cx, mob.cy, drops, null);
                }
                catch (Exception error) { Log.Warning(error, "[MobSync] The loot of an enemy that the partner killed is lost"); }
                try
                {
                    // Level.attachMob marks the enemies that this counter includes. Malaise reads it.
                    if (mob.cd?.fastCheck?.exists(CountedMobMark) == true) level.set_mobsLeftCount(level.get_mobsLeftCount() - 1);
                    if (mob.elite) OpenEliteDoors(level, mob);
                }
                catch (Exception error) { Log.Warning(error, "[MobSync] The room of an enemy that the partner killed is not up to date"); }
            }
            NativeChildren.Leaving(mob);
            mob.life = 0;
            try { mob.destroy(); }
            catch (Exception) { s_failedRetirements[mob.HashlinkPointer] = mob; }
            // A hidden room cleans up when a player comes back. A save before that must not bring the enemy back.
            level.savedEntities?.remove(mob);
            RememberUsedPlan(mob, level);
            lock (Sync) RemoveTrackedMobLocked(mob, "partner_killed");
        }

        // An elite can split. Its half (#21342) gets a share of the health that the elite has, and this mark.
        private const int SplitHalfMark = 104857600;
        internal static bool IsSplitHalf(Mob mob) => mob.cd?.fastCheck?.exists(SplitHalfMark) == true;

        // The co-op difficulty scales the health on the host's PC only. The share of it that the enemy has left stays.
        internal static void TakeHostMaximum(Mob mob, int maxLife)
        {
            int old = mob.maxLife;
            if (maxLife <= 0 || maxLife == old) return;
            mob.maxLife = maxLife;
            if (old > 0) mob.life = Math.Clamp((int)Math.Ceiling((double)mob.life * maxLife / old), 1, maxLife);
            CoopDifficultyHooks.RefreshClientLifeBar(mob, maxLife);
        }

        // The host has killed this enemy far from the guest, who was in the same room, and its death waited until he came near
        // (TryDeferCulledClientMobDeath). The list of waiting deaths ended when he left the room. No strike reaches an enemy with
        // 0 HP, and on a guest nothing else leaves one at 0 HP.
        internal static bool DeathForgotten(Mob mob, int uid)
        {
            try
            {
                if (mob.__uid != uid || mob.life > 0 || mob.destroyed || NativeDeathCompleted(mob)) return false;
            }
            catch (Exception) { return false; } // a released proxy
            lock (Sync) return !s_pendingCulledMobDeaths.Contains(mob);
        }

        // The end of Mob.onDie (#1061 ops 2615-2741): the death of an elite opens the doors of its room that wait for it.
        private static void OpenEliteDoors(Level level, Mob elite)
        {
            var room = level.map?.getRoomAt(elite.cx, elite.cy);
            if (room == null || level.entities is not { } entities) return;
            for (int i = 0; i < entities.length; i++)
            {
                if (entities.getDyn(i) is not TriggeredDoor { destroyed: false } door || door.markerCustomId?.ToString() != "elite" ||
                    level.map!.getRoomAt(door.cx, door.cy)?.HashlinkPointer != room.HashlinkPointer) continue;
                door.openFast(elite.cx + elite.xr <= door.cx + door.xr ? 1 : -1, null);
            }
        }

        // The host is in the room already when the guest's last kills arrive. He sees this death like that of any guest strike.
        internal static void DieForPartner(Mob mob)
        {
            if (NativeDeathCompleted(mob)) return;
            SharedLootRun.KeepPersonalDrops(mob);
            TryWakeMobForForcedSimulation(mob);
            DieNow(mob);
        }


        // ---- the guest's bindings when the host comes back ----

        // The host's registry gives every living enemy a new id each time he enters a room, and the guest may never have left it.
        // The publication under the old id is history. The enemy and its strikes that still wait keep their place under the new one.
        internal static void ReissueBirthLocked(int oldId, int newId)
        {
            if (!s_birthById.Remove(oldId, out var birth)) return;
            if (birth.Spawn.Known && s_plannedBirths.TryGetValue(birth.Spawn, out var planned) && ReferenceEquals(planned, birth))
                s_plannedBirths.Remove(birth.Spawn);
            s_readyBirths.Remove(birth);
            if (IdToMob.TryGetValue(oldId, out var owner) && owner != null) MoveHeldBirthHits(owner, owner, newId);
        }

        internal static bool BindKnownNativeLocked(Mob mob, int id)
        {
            TryRebindTrackedMobSyncIdLocked(mob, id);
            return OwnsPublishedBirth(id, mob);
        }

        // The guest has killed this one alone. The host's row, state or registry line must not build it again.
        internal static void MarkKilledByGuestLocked(int generation, int id)
        {
            s_clientMobLifecycle.MarkDead(generation, id);
            AcceptClientDeathLocked(id);
        }

        internal static int ReserveSyncIdLocked() => nextRuntimeSyncId < 1 ? nextRuntimeSyncId = 2 : nextRuntimeSyncId++;
        internal static string TypeSignature(Mob mob) => BuildMobStateTypeSignature(mob);
        internal static double WorldX(dc.Entity entity) => GetWorldX(entity);
        internal static double WorldY(dc.Entity entity) => GetWorldY(entity);
        internal static bool DeathCompleted(Mob mob) => NativeDeathCompleted(mob);
    }
}
