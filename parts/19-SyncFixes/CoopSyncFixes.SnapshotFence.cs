using System;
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
    // Never cache activation across callbacks. Retries, nested calls and single hits
    // each consult the current join, even if they arrive in the same frame.
    private static MobManifest ActiveSnapshot()
    {
        var net=ModEntry._net;
        if(SnapshotApplyDepth>0 || net==null || net.IsHost || !WorldJoins.TryGetValue(net,out var state) || !state.ManifestApplied ||
            state.Manifest==null || !LocalActivationCurrent(state))return null;
        return state.Manifest;
    }
    private static bool SnapshotAllows(MobManifest manifest,int generation,int id,double? frame=null)
    {
        if(generation!=manifest.Generation || id<=0)return false;
        if(frame.HasValue && !(double.IsFinite(frame.Value) && frame.Value>=manifest.Frame))return false;
        // An allocator ID already issued before this snapshot but absent from it
        // belongs to another activation/dead object. Runtime births allocate above it.
        var item=manifest.FindSnapshotBirth(id);
        return item!=null ? !item.Dead : id>manifest.HighWatermark;
    }
    private static IReadOnlyList<T> FilterSnapshot<T>(IReadOnlyList<T> input,Func<T,int> generation,Func<T,int> id,Func<T,double?> frame=null,MobManifest manifest=null)
    {
        if(input==null || input.Count==0)return input;
        manifest??=ActiveSnapshot();
        if(manifest==null)return input;
        List<T> filtered=null;
        for(int i=0;i<input.Count;i++)
        {
            var item=input[i];
            if(!SnapshotAllows(manifest,generation(item),id(item),frame?.Invoke(item)))
            {if(filtered==null){filtered=new List<T>();for(int j=0;j<i;j++)filtered.Add(input[j]);}}
            else filtered?.Add(item);
        }
        return filtered??input;
    }
    // The row of an enemy that has left the host's world has no time. Until MOBFIX it was taken for an old one here, and the copy could never be removed.
    private static void FenceSnapshotStates(ref IReadOnlyList<NetNode.MobStateSnapshot> states)=>states=FilterSnapshot(states,s=>s.Generation,s=>s.Index,s=>s.MaxLife==0?null:s.Time);
    private static void FenceSnapshotMoves(ref IReadOnlyList<NetNode.MobMoveSnapshot> moves)=>moves=FilterSnapshot(moves,s=>s.Generation,s=>s.Index,s=>s.Time);
    private static void FenceSnapshotAttacks(ref IReadOnlyList<NetNode.MobAttack> attacks)=>attacks=FilterSnapshot(attacks,s=>s.Generation,s=>s.Index);
    private static void FenceSnapshotDeaths(ref IReadOnlyList<NetNode.MobDie> dies)
    {
        if(dies==null || dies.Count==0 || ActiveSnapshot() is not {} manifest)return;
        // Deliver receipts for already dead actors before removing them from the batch.
        foreach(var die in dies)
        {
            if(die.UserId!=1 || die.StoryReward is not ('T' or 'W' or 'C' or 'V') ||
                die.Generation!=manifest.Generation)continue;
            if(manifest.FindSnapshotBirth(die.MobIndex) is { Dead:true } item && item.Type==die.Type &&
                (item.StoryReward==0 || item.StoryReward==die.StoryReward))
                MS.ReceiveStoryReward(item.Id,die.StoryReward);
        }
        dies=FilterSnapshot(dies,s=>s.Generation,s=>s.MobIndex,manifest:manifest);
    }
    private static void FenceSnapshotRegistry(List<NetNode.MobRegistryEntry> entries)
    {
        if(entries==null || entries.Count==0 || ActiveSnapshot() is not {} manifest)return;
        // Stable in-place filtering without a capturing RemoveAll predicate.
        int kept=0;
        for(int i=0;i<entries.Count;i++)
        {
            var entry=entries[i];
            if(!SnapshotAllows(manifest,entry.Generation,entry.NetId))continue;
            if(kept!=i)entries[kept]=entry;
            kept++;
        }
        if(kept<entries.Count)entries.RemoveRange(kept,entries.Count-kept);
    }
    private static bool FenceSnapshotHit(NetNode.MobHit hit,ref dc.en.Mob __result)
    {
        var net=ModEntry._net;
        if(net==null)return true;
        if(net.IsHost)
        {
            lock(Gate)
                if(Current(hit.Generation))
                {
                    if(CsfMobs.IdToMob.ContainsKey(hit.MobIndex))return true;
                    // The body would look for another enemy near that place and count the strike only behind that.
                    if(HasLeftWorld(net,hit.MobIndex))MS.RecordGhostHitMissLocked(hit);
                }
        }
        else if(ActiveSnapshot() is not {} manifest || SnapshotAllows(manifest,hit.Generation,hit.MobIndex))return true;
        __result=null;return false;
    }
}
