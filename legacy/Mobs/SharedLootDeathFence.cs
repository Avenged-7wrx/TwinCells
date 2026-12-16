namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

// Keep this partial after the original mob methods in compile order. OptClient and
// ComboFix bind compiler-generated methods from that pinned source order.
public partial class MobsSynchronization
{
    internal static bool AwaitingLootBoss()
    {
        lock (Sync) return s_unresolvedBossDies.Count != 0;
    }

    internal static bool HasUnappliedLootDeath
    {
        // An unresolved lookup already attempted its death callback. Its retry needs
        // later registry traffic on this FIFO. Only queued native effects own the fence.
        get
        {
            lock (Sync)
            {
                foreach (var mob in s_pendingCulledMobDeaths)
                {
                    if (mob.destroyed || mob._level == null || currentLevel == null ||
                        mob._level.HashlinkPointer != currentLevel.HashlinkPointer || IsMobCulledLocally(mob)) continue;
                    return true;
                }
                return false;
            }
        }
    }
}
