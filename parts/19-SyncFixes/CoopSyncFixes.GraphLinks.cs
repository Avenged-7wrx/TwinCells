using dc.level;
using DeadCellsMultiplayerMod;
using HarmonyLib;

public sealed partial class CoopSyncFixes
{
    private static void InitializeGraphLinks(Harmony harmony)
    {
        if(!Disabled("ZLINKS"))Patch(harmony,typeof(DeadCellsMultiplayerMod.GameDataSync),nameof(DeadCellsMultiplayerMod.GameDataSync.ApplyLevelGraph),null,nameof(RestoreGraphLinkIds));// M1 HELPER (D-M1-23 b)
    }

    private static void RestoreGraphLinkIds(LevelStruct target, GameDataSync.LevelGraphSync sync,
        ref RoomNode? rebuiltRoot, ref string reason, ref bool __result)
    {
        if (__result && !GameDataSync.GraphImport.TryRestoreDoors(target, sync, rebuiltRoot, out reason))
        {
            rebuiltRoot = null;
            __result = false;
        }
    }
}
