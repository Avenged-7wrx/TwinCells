using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using dc.level;
using dc.pr;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Hashlink.Virtuals;
using TwinCells.Platform;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
public sealed partial class CoopSyncFixes
{
    private sealed class BranchSalt {public string Key;}
    private static readonly ConditionalWeakTable<LevelMap,BranchSalt> BranchSalts=new();
    private static void InitializeBranches(Harmony harmony)
    {
        if(Disabled("BRANCHES"))return;
        Patch(harmony,typeof(MS),nameof(MS.ComputeLevelIdentityToken),null,nameof(SaltBranchIdentity));// M1 HELPER (D-M1-23 b)
        Patch(harmony,typeof(MS),nameof(MS.DoesLevelMatchCurrentIdentityLocked),nameof(MatchTrackedNativeLevel));
        Patch(harmony,typeof(MS),nameof(MS.RebuildMobArray),nameof(RejectInactiveRebuild));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(MS),nameof(MS.OnFrameUpdateCore)),// M1 TARGET + HOOK (migration design 1.4)
            prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(ReconcileActiveBranch)));
    }
    internal static void SaltBranchIdentity(Level level,ref int __result)// M1 (migration design 2.3, D-M1-21): internal, Opt reads it typed (R11-R13)
    {
        if(__result<=0 || level?.map?.rooms==null || level.map.rooms.length==0)return;
        var map=level.map;
        if(!BranchSalts.TryGetValue(map,out var salt))
        {
            var ids=new SortedSet<int>();bool root=false;
            for(int i=0;i<map.rooms.length;i++)
                if(map.rooms.getDyn(i) is Room room && room.isZChild)
                {
                    root=true;
                    if(room.zLinks!=null)for(int j=0;j<room.zLinks.length;j++)
                        if(room.zLinks.getDyn(j) is virtual_contentClue_doorId_id_map_ link)ids.Add(link.id);
                }
            // Do not cache an incompletely constructed branch. Its root boundary
            // exists before entitiesPostCreate, unlike runtime door entities.
            if(root && ids.Count==0)return;
            salt=new BranchSalt {Key=root?"SUB:"+string.Join(",",ids):"MAIN"};
            BranchSalts.Add(map,salt);
        }
        if(salt.Key=="MAIN")return;
        uint hash=(uint)__result;
        foreach(char c in salt.Key){hash^=c;hash*=16777619;}
        __result=(int)(hash & 0x7fffffff);if(__result==0)__result=1;
    }
    internal static bool MatchTrackedNativeLevel(Level level,ref bool __result)// M1 (migration design 2.3, D-M1-21): internal, Opt reads it typed (R11-R13)
    {
        var current=Field("currentLevel") as Level;
        if(level==null || current==null || !(bool)Field("s_levelIdentityReady"))return true;
        __result=level.HashlinkPointer==current.HashlinkPointer;return false;
    }
    private static Level ActiveBranch()
    {
        var net=ModEntry._net;var game=Game.Class.ME;var hero=game?.hero;
        if(net==null || !net.IsAlive || game==null || game.curCine!=null || hero==null || hero.destroyed || hero.life<=0 ||
            !CsfRun.InActualRun())return null;
        return hero._level;
    }
    private static bool RejectInactiveRebuild(Level level,ref bool __result)
    {
        var active=ActiveBranch();
        if(active==null || level!=null && level.HashlinkPointer==active.HashlinkPointer)return true;
        __result=false;return false;
    }
    private static void ReconcileActiveBranch()
    {
        if(!MS.MobSyncActive && ModEntry._net?.IsHost!=true)return;
        var active=ActiveBranch();if(active?.entities==null || active.map==null)return;
        lock(Gate)
        {
            var tracked=Field("currentLevel") as Level;
            if(tracked?.HashlinkPointer==active.HashlinkPointer && (bool)Field("s_levelIdentityReady"))return;
        }
        // The registry of the room the guest has just left still knows the enemies he owned there.
        LeaveRoom();
        // A hit can arrive after the route hook. Keep ordinary frames batched,
        // and recheck the registry after crossing the transport boundary.
        FlushGuestBranchHits();
        lock(Gate)
        {
            var tracked=Field("currentLevel") as Level;
            if(tracked?.HashlinkPointer==active.HashlinkPointer && (bool)Field("s_levelIdentityReady"))return;
            // A cached native level does not run entitiesPostCreate on return.
            // Clear only after the actual hero has entered and the cine has ended;
            // otherwise vanilla's replace_empty guard keeps the parent registry.
            KeepRoomNames(tracked);
            Invoke("ClearTrackingForLevelChange");
            if(!(bool)Invoke("RebuildMobArray",active))
                throw new InvalidOperationException("Cannot rebuild authoritative active branch");
        }
    }
}
