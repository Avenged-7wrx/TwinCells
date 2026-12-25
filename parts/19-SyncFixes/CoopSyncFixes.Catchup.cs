using System;
using System.Collections.Generic;
using dc.en;
using HarmonyLib;
using TwinCells.Platform;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
public sealed partial class CoopSyncFixes
{
    private sealed class CatchupWindow
    {
        internal static readonly CatchupWindow Shared = new();
        internal readonly List<Mob> Original = new();
        internal readonly List<Mob> Scratch = CsfStubs.Fixed<List<Mob>>(CsfStubs.Mobs(), "s_batchMobsScratch");
    }
    private static int CatchupNext,CatchupBuild=-1,CatchupRegistryPass;
    private static IntPtr CatchupLevel;
    private static void InitializeCatchup(Harmony harmony)
    {
        if(Disabled("CATCHUP") || !PrepareMobBindings(typeof(CsfGate),typeof(CsfMobLive),typeof(CatchupWindow)))return;
        // Pinned release has four parameters, unlike the newer upstream source.
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(MS),nameof(MS.FlushHostPriorityResyncPass)),// M1 TARGET + HOOK (migration design 1.4)
            prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(SelectCatchupWindow)),
            finalizer:HookHub.Finalizer(typeof(CoopSyncFixes),nameof(RestoreCatchupWindow)));
    }
    private static void SelectCatchupWindow(bool includeAll,out CatchupWindow __state)
    {
        __state=null;if(!includeAll)return;
        lock(Gate)
        {
            var window=CatchupWindow.Shared;
            var scratch=window.Scratch;
            if(scratch.Count==0 || window.Original.Count!=0)return;
            var build=CsfMobLive.LevelIdentityGeneration();var pointer=CsfMobLive.CurrentLevel()?.HashlinkPointer ?? IntPtr.Zero;
            if(build!=CatchupBuild || pointer!=CatchupLevel){CatchupNext=0;CatchupRegistryPass=0;CatchupBuild=build;CatchupLevel=pointer;}
            var original=window.Original;
            original.AddRange(scratch);
            __state=window;
            var start=CatchupNext%original.Count;var count=Math.Min(48,original.Count);
            scratch.Clear();for(int i=0;i<count;i++)scratch.Add(original[(start+i)%original.Count]);
            CatchupNext=(start+count)%original.Count;
            // Bootstrap, runtime births and a newly opened ticket arm the registry directly.
            // Keep a periodic repair even if the last advertisement was missed on re-entry.
            if(++CatchupRegistryPass==4)
            {
                CatchupRegistryPass=0;
                MS.MarkHostMobRegistryDirtyForRuntimeSpawn();
            }
            // At most 48 candidates also prevents the native builder caching a 49th
            // snapshot as sent before its late budget check discards that snapshot.
        }
    }
    private static Exception RestoreCatchupWindow(Exception __exception,CatchupWindow __state)
    {
        if(__state!=null)lock(Gate)
        {
            __state.Scratch.Clear();
            __state.Scratch.AddRange(__state.Original);
            __state.Original.Clear();
        }
        return __exception;
    }
}
