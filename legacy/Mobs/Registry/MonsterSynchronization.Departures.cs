using System;
using System.Collections.Generic;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // An enemy that leaves the world without a death: it falls out of the map (Entity.fixedUpdate #950 calls onLeaveMap #941), an Imp goes when its
    // time is over (#20354), a Skull bursts (#21010). The game calls Mob.destroy (#1139) then and never onDie, so no MOBDIE tells the guest. His copy
    // stood there for good, and the host answered every strike on it with "gone". The state row of a ghost despawn tells him now: no life out of none
    // (docs/protocol-113.md, "State codec"). His copy goes without a death, so there is no loot and no kill.
    // This folder sorts behind RegistryCore, so the closure that OptClient binds keeps its name.
    public partial class MobsSynchronization
    {
        private static readonly List<Mob> s_departed = new();
        // Part 19 has this enemy in the snapshots of the room. Called under Sync.
        internal static Action? Departed;

        // Host, while the enemy still has its id. The records of the dead repeat the row for a guest who is on his way here. Every dead enemy has a
        // maximum there, so none stands for a departure.
        private static void RememberDepartureLocked(Mob? mob)
        {
            if (mob == null || !s_levelIdentityReady || !IsHost(LobbySession.NetRef) || !MobToId.TryGetValue(mob, out int id) || id <= 0 ||
                s_hostDeathTombstonesBySyncId.ContainsKey(id)) return;
            try
            {
                if (!mob.destroyed || mob.onDieDone || !CombatRules.Shared(mob)) return;
                s_hostDeathTombstonesBySyncId.Add(id, new HostDeathTombstone
                {
                    SyncId = id, Generation = s_levelIdentityToken, Type = BuildMobStateTypeSignature(mob), CreatedFrame = GetCurrentFrame(mob),
                    SendsRemaining = HostAuthoritativeDeathTombstoneResendCount
                });
            }
            catch (Exception) { return; } // a released proxy
            Departed?.Invoke();
        }

        // Guest. True: the host has no such enemy any more. Only the id names it. Its place could mean another one of its kind that lives.
        private static bool ReadDepartureLocked(in NetNode.MobStateSnapshot row)
        {
            if (row.MaxLife != 0 || IsEncounterPart(row.Type) || BossSyncHelpers.IsBossTypeSignature(row.Type)) return false;
            if (IdToMob.TryGetValue(row.Index, out var mob) && mob != null)
            {
                if (!CombatRules.Shared(mob)) return false;
                if (!NativeDeathCompleted(mob)) s_departed.Add(mob);
            }
            RemoveClientMobTombstoneLocked(row.Index, "host_departed");
            AcceptClientDeathLocked(row.Index); // no later row builds it again
            if (mob == null) ForgetUnshownDeathLocked(row.Index);
            return true;
        }

        private static void TakeDepartedAway()
        {
            foreach (var mob in s_departed)
                try { TakeAway(mob, loot: false); }
                catch (Exception error) { Log.Warning(error, "[MobSync] An enemy that has left the host's world is still here"); }
            s_departed.Clear();
        }
    }
}