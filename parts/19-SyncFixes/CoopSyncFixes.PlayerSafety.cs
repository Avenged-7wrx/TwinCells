using System;
using HarmonyLib;
using DeadCellsMultiplayerMod;
using TwinCells.Platform;
public sealed partial class CoopSyncFixes
{
    private static void InitializePlayerSafety(Harmony harmony)
    {
        if(!Disabled("RELOAD"))Patch(harmony,typeof(GameDataSync),nameof(GameDataSync.ShouldSuppressClientLevelReload),null,nameof(RequireLiveWorldForReload));// M1 HELPER (D-M1-23 b)
        if(!Disabled("REVIVE"))HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(ModEntry),nameof(ModEntry.IsReviverPositionValidForLocalCorpse)),// M1 TARGET + HOOK (migration design 1.4)
            prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(RequireLivingReviver)));
    }
    private static void RequireLiveWorldForReload(ref bool __result)
    {
        if(__result)return;
        var game=dc.pr.Game.Class.ME;var hero=ModEntry.me;
        bool live=false;
        if((bool)Lobby.GetMethod("IsInActualRun",Flags).Invoke(null,null) && game!=null && !game.destroyed && hero!=null && !hero.destroyed && hero._level!=null && !hero._level.destroyed)
        {
            var current=game.hero;
            live=current!=null && !current.destroyed && current.HashlinkPointer==hero.HashlinkPointer &&
                game.curLevel!=null && !game.curLevel.destroyed && game.curLevel.HashlinkPointer==hero._level.HashlinkPointer;
        }
        __result=!live;
    }
    private static bool RequireLivingReviver(ModEntry __instance,NetNode net,int reviverId,ref bool __result)
    {
        __result=false;
        if(net==null || !net.IsAlive || reviverId<=0 || reviverId==net.id)return false;
        if(ModEntry.IsRemotePlayerDowned(reviverId))return false;
        // TryGetRemotePosition already requires an active (HasRemote) entry for this id.
        if(!net.TryGetRemotePosition(reviverId,out var x,out var y,out var level) ||
            !double.IsFinite(x) || !double.IsFinite(y))return false;
        var local=__instance.ReviveValidationLevel;
        if(string.IsNullOrEmpty(local) || !string.Equals(local,level,StringComparison.Ordinal))return false;
        return true;
    }
}
