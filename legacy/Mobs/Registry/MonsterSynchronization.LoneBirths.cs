using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using dc.en;
using dc.en.inter;
using dc.en.mob;
using dc.pr;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;
using TwinCells.Diagnostics;
using LevelMob = dc.level.Mob;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // Enemies that the guest's own game bears while the host stands in the same room. The host's game bears them too, but not
    // always the same ones: a Spawner throws at another moment and to another place on each PC, and a replayed throw can end a cell
    // further. The host's row brings his enemy, and nobody would ever move or hurt the guest's copy. So it waits out of sight for a
    // row that names it, and goes if none does. What the level plan has for both, and what no row can show here, does not wait
    // (docs/design/combat-authority.md, "Enemies that only the guest's game bears").
    // This folder sorts behind RegistryCore, so the closure that OptClient binds keeps its name.
    public partial class MobsSynchronization
    {
        // The row needs one trip of the link. The copy is neither drawn nor simulated meanwhile, and it can carry loot that a
        // replica from the wire would not have, so it may wait longer than that.
        private const long LoneBirthWaitMs = 5000;

        private struct LoneBirth
        {
            internal Mob Mob;
            internal int Uid;
            internal long Until; // 0 while the host cannot name it: no ticket, or a scene of this player
            internal bool Lost;  // it had a row of the host, which is ambiguous now. The row brings a replica
            internal bool Called; // this player has called it, and nobody has done so on the host's PC
        }
        private static readonly List<LoneBirth> s_loneBirths = new();
        private static readonly List<Mob> s_loneGone = new();
        private static readonly Dictionary<Type, bool> s_buildable = new();
        // Enemies of the level plan that this player has set off himself, by actor: a statue of the castle, an elite shrine, an egg in a wall.
        // The host can set off his own one minutes later, and s_origins knows the room of the last birth only. So their entries stay as
        // long as the floor.
        private const int OwnPlanCapacity = 512;
        private static readonly Dictionary<(IntPtr, int), (IntPtr Level, LevelMob Entry, Mob Mob)> s_ownPlans = new(OwnPlanCapacity);

        private static class LoneCounters
        {
            internal static readonly PerfCounters.Counter Held = new("loneHeld"), Claimed = new("loneClaimed"), Retired = new("loneRetired");
            static LoneCounters() => PerfCounters.Register("BIRTH", Held, Claimed, Retired);
        }

        // Called while the constructor of the enemy still runs. What is there before the registry of the room stands was built by
        // both PCs, and the host's rows find it.
        private static void ObserveLoneBirthLocked(Level level, Mob mob)
        {
            if (mob._level != null || OwnsRoom || !s_levelIdentityReady || !IsClient(LobbySession.NetRef) ||
                level.HashlinkPointer != currentLevel?.HashlinkPointer || s_loneBirths.Count >= BirthCapacity) return;
            s_loneBirths.Add(new() { Mob = mob, Uid = mob.__uid, Called = t_calls });
        }

        // The altar of the Imps (#24215) and the switch of the training room (#24908). Each PC has its own, and the mod does not tell the other
        // one who has used them.
        [ThreadStatic] private static bool t_calls;
        private static void Hook_ImpAltar_onActivate(Hook_ImpAltar.orig_onActivate orig, ImpAltar self, Hero by, bool longPress)
        {
            t_calls = true;
            try { orig(self, by, longPress); }
            finally { t_calls = false; }
        }

        private static void Hook_TrainingMobSwitch_onActivate(Hook_TrainingMobSwitch.orig_onActivate orig, TrainingMobSwitch self, Hero by,
            bool longPress)
        {
            t_calls = true;
            try { orig(self, by, longPress); }
            finally { t_calls = false; }
        }

        // A second row of the host with the same place has taken the binding away. The next row for the id builds a replica.
        private static void ObserveLostBindingLocked(Mob mob)
        {
            if (IsClient(LobbySession.NetRef) && CombatRules.Shared(mob) && s_loneBirths.Count < BirthCapacity)
                s_loneBirths.Add(new() { Mob = mob, Uid = mob.__uid, Lost = true });
        }

        // The place belongs to an enemy of the host already. A later birth of the guest's own game must not make it ambiguous.
        private static bool TakenByHostLocked(NetNode.MobSpawn key, Mob newcomer) =>
            s_loneBirths.Count != 0 && s_nativeBySpawn.TryGetValue(key, out var prior) && prior != null &&
            prior.HashlinkPointer != newcomer.HashlinkPointer && !prior.destroyed && MobToId.ContainsKey(prior) && IsLoneLocked(newcomer);

        private static bool IsLoneLocked(Mob mob)
        {
            foreach (ref readonly var birth in CollectionsMarshal.AsSpan(s_loneBirths))
                if (birth.Uid == mob.__uid && birth.Mob.HashlinkPointer == mob.HashlinkPointer) return true;
            return false;
        }

        // Once per frame, behind all rows of the host.
        private static void SettleLoneBirths(NetNode net)
        {
            if (s_loneBirths.Count == 0) return;
            lock (Sync)
            {
                if (s_registeredNatives.Count != 0) FinalizeRegistrationsLocked();
                bool heard = StrikeTicket(net) != 0 && !InLocalScene();
                long now = Environment.TickCount64;
                int kept = 0;
                var births = CollectionsMarshal.AsSpan(s_loneBirths);
                for (int i = 0; i < births.Length; i++)
                {
                    bool stays;
                    try { stays = StaysLoneLocked(ref births[i], heard, now); }
                    catch (Exception) { stays = false; } // a released proxy
                    if (stays) births[kept++] = births[i];
                }
                s_loneBirths.RemoveRange(kept, births.Length - kept);
            }
            RetireLoneBirths();
        }

        private static void RetireLoneBirths()
        {
            foreach (var mob in s_loneGone) RetireLoneBirth(mob);
            s_loneGone.Clear();
        }

        private static bool StaysLoneLocked(ref LoneBirth birth, bool heard, long now)
        {
            var mob = birth.Mob;
            if (mob.destroyed || mob.__uid != birth.Uid) return false;
            bool hidden = s_dormantRuntime.ContainsKey(mob.HashlinkPointer);
            if (MobToId.ContainsKey(mob) || TryClientPointerOwner(mob, out _))
            {
                if (hidden) LoneCounters.Claimed.Add();
                RestoreDormantRuntime(mob);
                return false;
            }
            if (mob._level == null || !mob.initDone) return true; // its constructor or its init still runs
            if (!hidden)
            {
                // Pets and helpers of this player are on his side, a boss and its parts have a roster of their own, and an enemy from
                // his own fight without the host is his to the end.
                if (!IsSyncMob(mob) || !IsMobHostileToPlayers(mob) || !CombatRules.Shared(mob) || NativeDeathCompleted(mob) ||
                    GuestOwns(mob) || !birth.Lost && BornInGuestFight(mob)) return false;
                // The level plan has this one for both PCs: a statue of the castle, an elite shrine, an egg in a wall. Each player sets off
                // his own, so the host's row can come minutes later. It finds this enemy by its entry in the plan, and until then the
                // script of the room counts it (HiddenTrigger.castleEliteForceFieldCheck #6892).
                if (IsPlannedLocked(mob)) return false;
                // This player has called it. Or the mod cannot build its class from a row, so the host's one never shows here: a crow that
                // flies at the hero of its own PC (#18591), the mimic that his purchase has woken (#18867). It is his to the end, as offline.
                if (birth.Called || !IsBuildable(mob.GetType()))
                {
                    KeepGuestOnly(mob);
                    return false;
                }
                if (!heard) return true;
                HoldCompletedRuntime(mob);
                LoneCounters.Held.Add();
            }
            if (!heard)
            {
                birth.Until = 0;
                return true;
            }
            if (birth.Until == 0) birth.Until = now + (birth.Lost ? 0 : LoneBirthWaitMs);
            if (now < birth.Until) return true;
            s_loneGone.Add(mob);
            return false;
        }

        // The room becomes the guest's, and this enemy stands in it without an id: his game has built it while the host was here, and no
        // row has named it. An enemy that has come from the host can also be without an id, because the registry of the room is a new one
        // each time the guest walks in. That one is not meant: part 19 still knows its birth id.
        internal static bool OnlyBornHere(Mob mob)
        {
            lock (Sync)
            {
                if (MobToId.ContainsKey(mob)) return false;
                if (s_ownPlans.ContainsKey((mob.HashlinkPointer, mob.__uid))) return true;
                foreach (ref readonly var birth in CollectionsMarshal.AsSpan(s_loneBirths))
                    if (!birth.Lost && birth.Uid == mob.__uid && birth.Mob.HashlinkPointer == mob.HashlinkPointer) return true;
                return false;
            }
        }

        private static bool IsPlannedLocked(Mob mob) => s_origins.TryGetValue(mob.HashlinkPointer, out var origin) &&
            origin.Uid == mob.__uid && origin.Source != IntPtr.Zero;

        // What is there before the registry of the room stands was built by both PCs, and the host's rows find it.
        private static void RememberOwnPlanLocked(Level level, LevelMob entry, Mob mob)
        {
            if (s_levelIdentityReady && level.HashlinkPointer == currentLevel?.HashlinkPointer && IsClient(LobbySession.NetRef) &&
                s_ownPlans.Count < OwnPlanCapacity)
                s_ownPlans.TryAdd((mob.HashlinkPointer, mob.__uid), (level.HashlinkPointer, entry, mob));
        }

        // Null when the enemy does not come from the plan, or when another room has been built since.
        internal static (int X, int Y)? PlannedCell(Mob mob)
        {
            lock (Sync)
            {
                if (!IsPlannedLocked(mob)) return null;
                var entry = s_origins[mob.HashlinkPointer].Spawn;
                return (entry.X, entry.Y);
            }
        }

        // This player comes back into a room, and since he left it an enemy may have been born in another one. The host's row finds what
        // he has set off here by its entry again.
        internal static void RestoreOwnPlans(Level level)
        {
            lock (Sync)
                foreach (var ((_, uid), plan) in s_ownPlans)
                    try
                    {
                        if (plan.Level == level.HashlinkPointer && !plan.Mob.destroyed && plan.Mob.__uid == uid)
                            AttachPublishedNative(level, plan.Entry, plan.Mob);
                    }
                    catch (Exception) { /* a released proxy */ }
        }

        // Entries of the level plan whose enemy has ended on this guest's PC while it was his. The host can still set off his own one. It
        // is a replica here, and its death must not wait for a native enemy that never comes again. The guest can leave the room in
        // between, so this lasts as long as the floor.
        private static readonly HashSet<(IntPtr Level, NetNode.MobSpawn Entry)> s_usedPlans = new();

        private static void RememberUsedPlan(Mob mob, Level? level)
        {
            if (level == null || !IsClient(LobbySession.NetRef)) return;
            lock (Sync)
                if (IsPlannedLocked(mob)) s_usedPlans.Add((level.HashlinkPointer, s_origins[mob.HashlinkPointer].Spawn));
        }

        private static bool IsPlanUsedLocked(NetNode.MobSpawn entry) =>
            s_usedPlans.Count != 0 && currentLevel is { } level && s_usedPlans.Contains((level.HashlinkPointer, entry));

        private static bool IsBuildable(Type type)
        {
            if (!s_buildable.TryGetValue(type, out bool can)) s_buildable[type] = can = ResolveMobReplicaConstructor(type) != null;
            return can;
        }

        // The host's one of a class that no row can show here has died: a crow, the mimic of a shop. This PC has no enemy for that death, and
        // the next one that is born in the same cell is this player's own. So the publication goes, and a repeated one is not taken.
        private static bool ForgetUnshownDeathLocked(int id)
        {
            if (!s_birthById.TryGetValue(id, out var birth) || birth.Replica != null || birth.BoundNative != null ||
                !IsUnshown(birth.Type, birth.Spawn)) return false;
            if (s_plannedBirths.TryGetValue(birth.Spawn, out var indexed) && ReferenceEquals(indexed, birth)) s_plannedBirths.Remove(birth.Spawn);
            s_readyBirths.Remove(birth);
            return s_birthById.Remove(id);
        }

        internal static bool IsUnshown(string type, NetNode.MobSpawn spawn) => spawn.Known && (spawn.Flags & NetNode.MobSpawn.Planned) == 0 &&
            !BossSyncHelpers.IsBossTypeSignature(type) && ResolveMobRuntimeType(type[(type.LastIndexOf('|') + 1)..]) is { } kind && !IsBuildable(kind);

        // The room becomes the guest's, and no row will name his enemies any more. What still waits comes into view and is his. A second copy
        // of an enemy that has come from the host already goes, and so does one that is dead in the host's world. One that was born just
        // now has not been hidden yet, because nothing settles between the host's exit and this moment.
        private static void ReleaseLoneBirthsLocked()
        {
            bool scene = InLocalScene();
            foreach (var birth in s_loneBirths)
                try
                {
                    var mob = birth.Mob;
                    if (mob.destroyed || mob.__uid != birth.Uid) continue;
                    if (!birth.Lost && !s_dormantRuntime.ContainsKey(mob.HashlinkPointer) && (scene || birth.Called || !AwaitsRowLocked(mob))) continue;
                    if (HasTwinLocked(mob)) s_loneGone.Add(mob);
                    else
                    {
                        RestoreDormantRuntime(mob);
                        // Part 19 has taken it for gone, because it had no health while it waited.
                        if (!birth.Lost) KeepGuestOnly(mob);
                    }
                }
                catch (Exception) { /* a released proxy */ }
            s_loneBirths.Clear();
        }

        // The next settlement would hide this enemy until a row of the host names it.
        private static bool AwaitsRowLocked(Mob mob) => mob._level != null && mob.initDone && IsSyncMob(mob) && IsMobHostileToPlayers(mob) &&
            CombatRules.Shared(mob) && !NativeDeathCompleted(mob) && !GuestOwns(mob) && !MobToId.ContainsKey(mob) &&
            !TryClientPointerOwner(mob, out _) && !IsPlannedLocked(mob) && IsBuildable(mob.GetType());

        // The same throw can end three cells apart on the two PCs.
        private static bool HasTwinLocked(Mob mob)
        {
            const int Reach = 3;
            if (!s_origins.TryGetValue(mob.HashlinkPointer, out var origin) || origin.Uid != mob.__uid) return false;
            var place = origin.Spawn;
            if (s_finishedRuntimeBirths.ContainsKey(place)) return true;
            foreach (var birth in s_birthById.Values)
                if (birth.Spawn.Known && (birth.Spawn.Flags & NetNode.MobSpawn.Planned) == 0 && birth.Spawn.Room == place.Room &&
                    Math.Abs(birth.Spawn.X - place.X) <= Reach && Math.Abs(birth.Spawn.Y - place.Y) <= Reach &&
                    birth.Type.AsSpan(birth.Type.LastIndexOf('|') + 1).SequenceEqual(mob.GetType().Name)) return true;
            return false;
        }

        // A script of the guest's own game can wait for the enemy that it has just built.
        private static bool InLocalScene()
        {
            try { return currentLevel?.game?.curCine is { destroyed: false }; }
            catch (Exception) { return true; }
        }

        // No death: nothing has killed it, and the host's world does not know it. So there is no loot. Only doors that wait for the
        // last elite of the room open, because nobody else would open them here.
        private static void RetireLoneBirth(Mob mob)
        {
            try
            {
                LoneCounters.Retired.Add();
                BindDecision(-1, mob.GetType().Name, "lone-birth-retired");
                RestoreDormantRuntime(mob); // the list of the level cleans up behind it
                mob.visible = false;
                mob.spr?.set_visible(false);
                if (mob.elite && mob._level is { } level && !HasOtherElite(level, mob)) OpenEliteDoors(level, mob);
                TakeAway(mob, loot: false);
            }
            catch (Exception error) { Log.Warning(error, "[MobSync] An enemy that only this PC had is still there"); }
        }

        private static bool HasOtherElite(Level level, Mob elite)
        {
            if (level.entities is not { } entities || level.map?.getRoomAt(elite.cx, elite.cy) is not { } room) return false;
            lock (Sync)
                for (int i = 0; i < entities.length; i++)
                    if (entities.getDyn(i) is Mob { destroyed: false, life: > 0 } other && (other.elite || IsHostEliteLocked(other)) &&
                        !SameActor(other, elite) && level.map.getRoomAt(other.cx, other.cy)?.HashlinkPointer == room.HashlinkPointer) return true;
            return false;
        }

        // A replica that the mod has built from a row is a plain enemy on this PC. The row says what the host's one is.
        private static bool IsHostEliteLocked(Mob mob) => MobToId.TryGetValue(mob, out int id) &&
            s_birthById.TryGetValue(id, out var birth) && (birth.Spawn.Flags & NetNode.MobSpawn.Elite) != 0;

        // The registry of the room ends. An enemy that nobody has claimed must not come back into view.
        private static void ResetLoneBirthsLocked()
        {
            foreach (var birth in s_loneBirths)
                try
                {
                    if (birth.Mob.__uid != birth.Uid || !s_dormantRuntime.ContainsKey(birth.Mob.HashlinkPointer)) continue;
                    RestoreDormantRuntime(birth.Mob);
                    NativeChildren.Leaving(birth.Mob);
                    birth.Mob.life = 0;
                    if (!birth.Mob.destroyed) birth.Mob.destroy();
                }
                catch (Exception) { /* It goes with its level. */ }
            s_loneBirths.Clear();
            foreach (var held in s_heldSpawners)
                try { ReleaseSpawner(held.Spawner, held.Range); }
                catch (Exception) { /* It goes with its level. */ }
            s_heldSpawners.Clear();
        }

        // The Spawner is the only enemy that bears others outside a skill, so the lock of its brain does not stop it. The host's
        // Spawner bears for both players, and the replica only looks alive. Without a range Spawner.fixedUpdate (#21040, ops 106 to
        // 210) finds no place to throw at. It gets the range back when the guest plays the room alone, and when the registry ends: enemy
        // sync can go off in the middle of a room.
        private static readonly List<(Spawner Spawner, int Range)> s_heldSpawners = new();
        private static void HoldSpawner(Mob mob)
        {
            if (mob is not Spawner spawner) return;
            int range = spawner.range;
            if (!GuestOwns(mob))
            {
                if (range == 0) return;
                s_heldSpawners.Add((spawner, range));
                spawner.range = 0;
                spawner.dh = null!; // the game collects the places again
                return;
            }
            if (range != 0) return;
            for (int i = 0; i < s_heldSpawners.Count; i++)
            {
                if (!SameActor(s_heldSpawners[i].Spawner, spawner)) continue;
                ReleaseSpawner(spawner, s_heldSpawners[i].Range);
                s_heldSpawners.RemoveAt(i);
                return;
            }
        }

        private static void ReleaseSpawner(Spawner spawner, int range)
        {
            if (spawner.range != 0) return;
            spawner.range = range;
            spawner.dh = null!;
        }
    }
}
