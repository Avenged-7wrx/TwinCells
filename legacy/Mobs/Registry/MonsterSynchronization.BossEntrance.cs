using dc.en.mob;
using dc.en.mob.boss;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // A guest's boss thinks only while a host attack runs. TryLockClientMobAiAuthority locks its brain once and remembers that. An entrance
    // scene ends with Mob.unlockAi (#1101) and Boss.setReady (#4442), and Giant.setReady (#7807:16) unlocks both hands as well. The memory
    // still said "locked", so nobody locked them again, and OptClient skipped the hook of the hands. 1.5 s later (HandBase.getIdleMinTime
    // #7745) the guest's Giant began attacks of its own, until the host's first attack on each hand put its lock back.
    // Here the memory goes with the lock. The next Mob.preUpdate, which comes before any thought, locks what is free. Every boss gets ready
    // once in a fight, with a scene, without one (ModEntry.ReadyBossWithoutIntro) or through one that the mod has cut short.
    // This folder sorts behind RegistryCore, so the closure that OptClient binds keeps its name.
    public partial class MobsSynchronization
    {
        internal static class BossEntrance
        {
            internal static void Install()
            {
                Hook_Boss.setReady += Ready;
                Hook_Collector.setReady += CollectorReady;
                Hook_Collector.onCooldownEnd += CollectorCooldown;
            }

            private static void Ready(Hook_Boss.orig_setReady orig, Boss boss)
            {
                orig(boss);
                // Only the memory: a brain that an attack of the host or a recovery has freed is not in it and stays free. The set is empty on
                // the host and offline. The order inside the scene does not matter: the Gardener's (#12236:90/93) unlocks after this call.
                lock (Sync) clientAiLockedMobs.RemoveWhere(static mob => !CombatRules.Shared(mob));
            }

            private static void CollectorReady(Hook_Collector.orig_setReady orig, Collector boss)
            {
                // #7647 calls the base hook at 0, then counts room 2 again at
                // 690-692 and reinstates protection at 821-823. Keep the visit
                // from #29186 even if the first state is still in flight.
                bool wave = IsClient(LobbySession.NetRef) && boss.phase == 2;
                int visit = wave ? boss.stepPhase2 : 0;
                orig(boss);
                if (!wave || boss.destroyed) return;
                if (visit > 0) boss.stepPhase2 = visit;
                CollectorRooms.Reconcile(boss);
            }

            private static void CollectorCooldown(Hook_Collector.orig_onCooldownEnd orig, Collector boss, dc.String name, int index)
            {
                // Both entries schedule these at +1/+2 seconds. A buffered release
                // can precede both. Let #1899 retire them without relocking the
                // camera or opening the doors of an already finished wave (#7648).
                if (IsClient(LobbySession.NetRef) && !boss.isSafe &&
                    name?.ToString() is "disableCameraTracking" or "spawnMob") return;
                orig(boss, name, index);
            }
        }
    }
}
