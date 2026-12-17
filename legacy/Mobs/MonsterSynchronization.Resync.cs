using System.Collections.Generic;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // Keep new members after RegistryCore in glob order. OptClient binds the
    // compiler-generated ordinal of IsSyncMobByType in that partial class.
    public partial class MobsSynchronization
    {
        // Game-thread scratch, like s_batchSnapshotsScratch. A partial STATE or droppable
        // MOVE cannot substitute for a complete keyframe in the rotating recovery window.
        private static readonly HashSet<int> s_hostFullStateIds = new();

        internal static void RetainHostDeathsLocked()
        {
            foreach (var t in s_hostDeathTombstonesBySyncId.Values)
                t.RetainUntilTtl = true;
        }
    }
}
