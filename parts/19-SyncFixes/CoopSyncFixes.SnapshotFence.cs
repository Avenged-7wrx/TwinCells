using System;
using System.Collections;
using System.Collections.Generic;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using TwinCells.Platform;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
public sealed partial class CoopSyncFixes
{
    [ThreadStatic] internal static int SnapshotApplyDepth;// M1 (migration design 2.3 I8, D-M1-21): internal, part 25 reads it typed ([ThreadStatic] kept)
    private static void InitializeSnapshotFence(Harmony harmony)
    {
        if(Disabled("SNAPSHOTFENCE"))return;
        Patch(harmony,typeof(MS),nameof(MS.ApplyIncomingHostMobStates),nameof(FenceSnapshotStates));// M1 HELPER (D-M1-23 b)
        Patch(harmony,typeof(MS),nameof(MS.ApplyIncomingHostMobMoves),nameof(FenceSnapshotMoves));
        Patch(harmony,typeof(MS),nameof(MS.ApplyIncomingHostMobAttacks),nameof(FenceSnapshotAttacks));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(MS),nameof(MS.ApplyIncomingMobDies)),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(FenceSnapshotDeaths),HarmonyLib.Priority.First));// M1 TARGET + HOOK (migration design 1.4)
        Patch(harmony,typeof(MS),nameof(MS.ResolveMobFromHitLocked),nameof(FenceSnapshotHit));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),nameof(NetNode.TryConsumeMobRegistry)),postfix:HookHub.Postfix(typeof(CoopSyncFixes),nameof(FenceSnapshotRegistry)));
    }
    private static bool SnapshotAllows(int generation,int id,double? frame=null,bool death=false)
    {
        var net=ModEntry._net;
        if(SnapshotApplyDepth>0 || net==null || net.IsHost || !WorldJoins.TryGetValue(net,out var state) || !state.ManifestApplied ||
            state.Manifest==null || !LocalActivationCurrent(state))return true;
        var manifest=state.Manifest;
        if(generation!=manifest.Generation || id<=0)return false;
        foreach(var item in manifest.Entries)if(item.Id==id)
            return !item.Dead && (!frame.HasValue || double.IsFinite(frame.Value) && frame.Value>=manifest.Frame);
        // An allocator ID already issued before this snapshot but absent from it
        // belongs to another activation/dead object. Runtime births allocate above it.
        return id>manifest.HighWatermark && (!frame.HasValue || double.IsFinite(frame.Value) && frame.Value>=manifest.Frame);
    }
    private static IReadOnlyList<T> FilterSnapshot<T>(IReadOnlyList<T> input,Func<T,int> generation,Func<T,int> id,Func<T,double?> frame=null)
    {
        if(input==null || SnapshotApplyDepth>0)return input;
        List<T> filtered=null;
        for(int i=0;i<input.Count;i++)
        {
            var item=input[i];
            if(!SnapshotAllows(generation(item),id(item),frame?.Invoke(item)))
            {if(filtered==null){filtered=new List<T>();for(int j=0;j<i;j++)filtered.Add(input[j]);}}
            else filtered?.Add(item);
        }
        return filtered??input;
    }
    private static void FenceSnapshotStates(ref IReadOnlyList<NetNode.MobStateSnapshot> states)=>states=FilterSnapshot(states,s=>s.Generation,s=>s.Index,s=>s.Time);
    private static void FenceSnapshotMoves(ref IReadOnlyList<NetNode.MobMoveSnapshot> moves)=>moves=FilterSnapshot(moves,s=>s.Generation,s=>s.Index,s=>s.Time);
    private static void FenceSnapshotAttacks(ref IReadOnlyList<NetNode.MobAttack> attacks)=>attacks=FilterSnapshot(attacks,s=>s.Generation,s=>s.Index);
    private static void FenceSnapshotDeaths(ref IReadOnlyList<NetNode.MobDie> dies)
    {
        var net=ModEntry._net;
        if(dies!=null && SnapshotApplyDepth==0 && net!=null && !net.IsHost &&
            WorldJoins.TryGetValue(net,out var join) && join.ManifestApplied && join.Manifest!=null && LocalActivationCurrent(join))
        {
            foreach(var die in dies)
            {
                if(die.UserId!=1 || die.StoryReward is not ('T' or 'W' or 'C' or 'V') ||
                    die.Generation!=join.Manifest.Generation)continue;
                foreach(var item in join.Manifest.Entries)
                    if(item.Id==die.MobIndex && item.Dead && item.Type==die.Type &&
                        (item.StoryReward==0 || item.StoryReward==die.StoryReward))
                    {
                        MS.ReceiveStoryReward(item.Id,die.StoryReward);
                        break;
                    }
            }
        }
        dies=FilterSnapshot(dies,s=>s.Generation,s=>s.MobIndex);
    }
    private static void FenceSnapshotRegistry(List<NetNode.MobRegistryEntry> entries)
    {entries?.RemoveAll(s=>!SnapshotAllows(s.Generation,s.NetId));}
    private static bool FenceSnapshotHit(NetNode.MobHit hit,ref dc.en.Mob __result)
    {
        var net=ModEntry._net;
        if(net==null)return true;
        if(net.IsHost)
        {
            lock(Gate)if(Current(hit.Generation) && CsfMobs.IdToMob.ContainsKey(hit.MobIndex))return true;
        }
        else if(SnapshotAllows(hit.Generation,hit.MobIndex))return true;
        __result=null;return false;
    }
}
