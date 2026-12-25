using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using dc.en;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using TwinCells.Platform;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
public sealed partial class CoopSyncFixes
{
    // Integrated after the root lifecycle fence. Managed patchpoints only.
    // The parent package owns GetAuthoritativeDoorState: native _closed is collision truth.
    static readonly MethodInfo EliteNativeOrigOnDie=typeof(dc.en.Hook_Mob)// M1 NAME (D-M1-05): the GameProxy hook type by typeof
        .GetNestedType("orig_onDie",BindingFlags.Public|BindingFlags.NonPublic).GetMethod("Invoke");
    static readonly Action<object,Mob> EliteCallNativeOriginal=EliteBuildNativeOriginalBridge();
    // Only accessed under Gate. Keep values, never the descriptor or native proxies.
    static CsfIntentRun? EliteRunIdentity;
    static string? EliteRunText;
    static long EliteHeldIncompleteClears,EliteHeldGhostHides,EliteWakeRefreshes,EliteIncompleteNativeCalls;
    internal static bool EliteDeathCompletionReady;
    static long EliteNativeDeathFaults,EliteBlockedFaultRetries,EliteNativeFaultRecordFailures;
    static string EliteLastNativeDeathFaultType;
    sealed class EliteNativeFaultScope
    {
        internal EliteNativeFaultScope Previous;
        internal NetNode Net;
        internal string Run;
        internal int Generation,Build,Id;
        internal IntPtr Level,Mob;
        internal bool Eligible,NativeBodyThrew;
    }
    [ThreadStatic] static EliteNativeFaultScope EliteActiveNativeFaultScope;
    static readonly ConditionalWeakTable<NetNode,Dictionary<IntPtr,EliteNativeFaultScope>> EliteNativeFaults=new();
    static void InitializeEliteDeathCompletion(Harmony harmony)
    {
        if(Disabled("ELITE_DEATH") || !PrepareMobBindings(typeof(CsfGate),typeof(CsfMobs),typeof(CsfMobLive),
            typeof(CsfMobExtras),typeof(CsfMobCalls),typeof(CsfRun),typeof(CsfDeathCalls)))return;
        // The root lifecycle prefix owns the retained-death loop and returns false.
        // Refresh pending native state before that prefix can skip later prefixes.
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(MS),nameof(MS.FlushPendingClientAuthoritativeDeaths)),// M1 TARGET + HOOK (migration design 1.4)
            prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(EliteRefreshPendingWake),HarmonyLib.Priority.First));
        Patch(harmony,typeof(MS),nameof(MS.ClearPendingClientAuthoritativeDeath),nameof(EliteKeepIncompletePending));// M1 HELPER (D-M1-23 b)
        Patch(harmony,typeof(MS),nameof(MS.HideClientDeadGhost),nameof(EliteDoNotAbandonNativeDeath));
        Patch(harmony,typeof(MS),nameof(MS.RunAuthoritativeClientDeathNow),nameof(EliteBeforeNativeDeath),nameof(EliteAfterNativeDeath));
        Patch(harmony,typeof(MS),nameof(MS.TryRunPendingCulledMobDeath),nameof(EliteRunPendingWithoutEarlyRemoval));
        Patch(harmony,typeof(MS),nameof(MS.TryDeferCulledClientMobDeath),null,nameof(EliteCacheDeferredZeroLife));
        Patch(harmony,typeof(MS),nameof(MS.ApplyIncomingHostMobStates),nameof(EliteFencePendingPositiveLife));
        Patch(harmony,typeof(MS),nameof(MS.ResetMobTrackingLocked),null,nameof(EliteResetNativeFaults));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(MS),nameof(MS.Hook_Mob_onDie)),// M1 TARGET + HOOK: the three patches on Hook_Mob_onDie keep their declaring types (EliteNativeFaultPatch's __state) and part 16's transpiler identity (EliteObserveOriginalDeathCallsite)
            prefix:HookHub.Prefix(typeof(EliteNativeFaultPatch),nameof(EliteNativeFaultPatch.Prefix)),
            transpiler:HookHub.Transpiler(typeof(CoopSyncFixes),nameof(EliteObserveOriginalDeathCallsite)),
            finalizer:HookHub.Finalizer(typeof(EliteNativeFaultPatch),nameof(EliteNativeFaultPatch.Finalizer)));
        EliteDeathCompletionReady=true;
    }
    // Harmony indexes __state by declaring patch type. The root lifecycle hook
    // on the same original owns DeathStamp, so this scope needs a distinct owner.
    private static class EliteNativeFaultPatch
    {
        internal static bool Prefix(Mob self,out EliteNativeFaultScope __state)
            =>EliteEnterNativeFaultScope(self,out __state);
        internal static Exception Finalizer(Mob self,EliteNativeFaultScope __state,Exception __exception)
            =>EliteFinishNativeFaultScope(self,__state,__exception);
    }
    static string EliteCurrentRunKey()
    {
        // Read one immutable descriptor reference; do not acquire coordinator Sync under mobs Sync.
        var descriptor=CsfDeathCalls.Remote();
        if(EliteRunText!=null && EliteRunIdentity!=null && EliteRunIdentity.Same(descriptor))return EliteRunText;
        EliteRunText=DeathRunText(descriptor);
        EliteRunIdentity=CsfIntentRun.Of(descriptor);
        return EliteRunText;
    }
    static EliteNativeFaultScope EliteCaptureFaultIdentity(Mob mob)
    {
        var scope=new EliteNativeFaultScope {Net=ModEntry._net,Run=EliteCurrentRunKey(),
            Generation=CsfMobLive.LevelIdentityToken(),Build=CsfMobLive.LevelIdentityGeneration(),
            Level=CsfMobLive.CurrentLevel()?.HashlinkPointer??IntPtr.Zero,Mob=mob.HashlinkPointer};
        CsfMobs.MobToId.TryGetValue(mob,out scope.Id);
        return scope;
    }
    static bool EliteFaultIdentityCurrent(EliteNativeFaultScope scope)
    {
        return EliteClient() && ReferenceEquals(scope.Net,ModEntry._net) && scope.Run==EliteCurrentRunKey() &&
            scope.Generation==CsfMobLive.LevelIdentityToken() && scope.Build==CsfMobLive.LevelIdentityGeneration() &&
            scope.Level!=IntPtr.Zero && scope.Level==(CsfMobLive.CurrentLevel()?.HashlinkPointer??IntPtr.Zero);
    }
    internal static bool EliteHasNativeFault(Mob mob)// M1 (migration design 2.3 R3, D-M1-21): internal, part 16 reads it typed
    {
        if(mob==null || !EliteClient())return false;
        lock(Gate)
        {
            if(!EliteNativeFaults.TryGetValue(ModEntry._net,out var faults) ||
                !faults.TryGetValue(mob.HashlinkPointer,out var scope))return false;
            if(!EliteFaultIdentityCurrent(scope)){faults.Remove(mob.HashlinkPointer);return false;}
            // A fresh native allocation reusing an address must not inherit a former mob's fault.
            return !CsfMobs.MobToId.TryGetValue(mob,out var id) || scope.Id<=0 || id==scope.Id;
        }
    }
    static void EliteResetNativeFaults()
    {
        // The original reset clears the native pending set and registry in the same call.
        lock(Gate)if(ModEntry._net!=null)EliteNativeFaults.Remove(ModEntry._net);
    }
    static bool EliteEnterNativeFaultScope(Mob self,out EliteNativeFaultScope __state)
    {
        __state=new EliteNativeFaultScope {Previous=EliteActiveNativeFaultScope};
        EliteActiveNativeFaultScope=__state;
        if(!EliteClient() || CsfMobLive.AuthoritativeClientMobDieDepth()<=0)return true;
        if(EliteHasNativeFault(self)){EliteBlockedFaultRetries++;return false;}
        if(!EliteScopedPending(self))return true;
        lock(Gate)
        {
            var captured=EliteCaptureFaultIdentity(self);captured.Previous=__state.Previous;
            captured.Eligible=true;__state=captured;EliteActiveNativeFaultScope=captured;
        }
        return true;
    }
    internal static IEnumerable<CodeInstruction> EliteObserveOriginalDeathCallsite(IEnumerable<CodeInstruction> instructions)// M1 (migration design 2.3 R3, D-M1-21): internal, part 16 reads it typed (its PatchMethod identity stays)
    {
        var invoke=EliteNativeOrigOnDie;
        var observer=typeof(CoopSyncFixes).GetMethod(nameof(EliteInvokeOriginalDeath),Flags);int replaced=0;
        foreach(var instruction in instructions)
        {
            if(instruction.Calls(invoke)){instruction.opcode=OpCodes.Call;instruction.operand=observer;replaced++;}
            yield return instruction;
        }
        HookHub.Matched(replaced);if(replaced!=1)throw new InvalidOperationException("Pinned native mob death delegate callsite changed");// M1 REPORT (D-M1-22): the native orig_onDie calls the matching replaced, build/transpilers.tsv slot 10
    }
    internal static void EliteInvokeOriginalDeath(object orig,Mob self)// M1 (migration design 2.3 R3, D-M1-21): internal, part 16 reads it typed
    {
        var scope=EliteActiveNativeFaultScope;
        try {EliteCallNativeOriginal(orig,self);}
        catch {if(scope?.Eligible==true)scope.NativeBodyThrew=true;throw;}
    }
    static Action<object,Mob> EliteBuildNativeOriginalBridge()
    {
        // Avoid a compile-time reference to the net10 generated delegate. Emit exactly its
        // original cast+Invoke call; no DynamicInvoke/TargetInvocationException is introduced.
        var bridge=new DynamicMethod("EliteInvokeOriginalNativeDeath",typeof(void),new[]{typeof(object),typeof(Mob)},typeof(CoopSyncFixes),true);
        var il=bridge.GetILGenerator();il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Castclass,EliteNativeOrigOnDie.DeclaringType);
        il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Callvirt,EliteNativeOrigOnDie);il.Emit(OpCodes.Ret);
        return (Action<object,Mob>)bridge.CreateDelegate(typeof(Action<object,Mob>));
    }
    static Exception EliteFinishNativeFaultScope(Mob self,EliteNativeFaultScope __state,Exception __exception)
    {
        try
        {
            if(__exception!=null && __state?.Eligible==true && __state.NativeBodyThrew &&
                CsfMobLive.AuthoritativeClientMobDieDepth()>0 && ElitePending(self))
            {
                lock(Gate)
                {
                    // Retain identity only: neither the exception nor native proxies are stored.
                    var fault=new EliteNativeFaultScope {Net=__state.Net,Run=__state.Run,Generation=__state.Generation,
                        Build=__state.Build,Id=__state.Id,Level=__state.Level,Mob=__state.Mob};
                    EliteNativeFaults.GetValue(__state.Net,_=>new Dictionary<IntPtr,EliteNativeFaultScope>())[__state.Mob]=fault;
                    EliteNativeDeathFaults++;EliteLastNativeDeathFaultType=__exception.GetType().FullName;
                }
            }
        }
        catch {EliteNativeFaultRecordFailures++;} // Diagnostics must never replace the native failure.
        finally {EliteActiveNativeFaultScope=__state?.Previous;}
        return __exception; // Preserve the exact exception and the original wrapper's catch.
    }
    static bool EliteClient()=>ModEntry._net!=null && ModEntry._net.IsAlive && !ModEntry._net.IsHost;
    static bool ElitePending(Mob mob)
    {
        if(!EliteClient() || mob==null)return false;
        lock(Gate)return CsfMobExtras.PendingCulledMobDeaths.Contains(mob);
    }
    static bool EliteScopedPending(Mob mob)
    {
        if(!ElitePending(mob))return false;
        try
        {
            // Completed/disposed entities are left to the original cleanup. Incomplete entities
            // are protected only within the active native level and outside the boss authority.
            return !mob.destroyed && !CsfMobCalls.IsBossMob(mob) &&
                CsfMobs.LevelMatches(mob._level);
        }
        catch {return false;}
    }
    static bool EliteNativeComplete(Mob mob)
    {
        try {return mob!=null && (mob.destroyed || mob.onDieDone);}
        catch {return false;}
    }
    static bool EliteAwakeAndInitialized(Mob mob)
    {
        if(CsfMobs.SyncQuiesced() || !mob.initDone)return false;
        if(!CsfMobCalls.MobCulledLocally(mob))return true;
        // life=0 can stop the vanilla update that maintains cached visibility. Refresh through
        // the native callback only when the engine considers the entity awake at its real XY.
        bool outOfGame=mob._isOutOfGame(),onScreen=mob._isOnScreen();
        if(outOfGame && !onScreen)return false;
        mob.isOnScreen=onScreen;mob.isOutOfGame=outOfGame;
        mob.onOutOfGameChange();mob.lastOutOfGame=outOfGame;
        EliteWakeRefreshes++;
        return true;
    }
    static bool EliteRefreshPendingWake()
    {
        if(!EliteClient())return true;
        if(CsfMobs.SyncQuiesced())return false;
        var pending=TakePendingDeaths();
        if(pending==null)return true;
        try
        {
            foreach(var mob in pending)
            {
                if(EliteHasNativeFault(mob))continue;
                if(!EliteScopedPending(mob))continue;
                if(EliteNativeComplete(mob)){CsfDeathCalls.Clear(mob);continue;}
                try {EliteSetCachedZeroLife(mob);EliteAwakeAndInitialized(mob);}
                catch { /* Keep intent; the original loop is prevented from hiding/clearing it. */ }
            }
        }
        finally {ReturnPendingDeaths(pending);}
        return true; // The original boss branch and its timing remain in control.
    }
    static bool EliteKeepIncompletePending(Mob mob)
    {
        if(EliteHasNativeFault(mob)){EliteHeldIncompleteClears++;return false;}
        if(!EliteScopedPending(mob) || EliteNativeComplete(mob))return true;
        EliteHeldIncompleteClears++;return false;
    }
    static bool EliteDoNotAbandonNativeDeath(Mob mob)
    {
        if(EliteHasNativeFault(mob)){EliteHeldGhostHides++;return false;}
        if(!EliteScopedPending(mob) || EliteNativeComplete(mob))return true;
        EliteHeldGhostHides++;return false;
    }
    static bool EliteBeforeNativeDeath(Mob mob,ref bool __result,out bool __state)
    {
        if(EliteHasNativeFault(mob)){__state=true;__result=false;EliteBlockedFaultRetries++;return false;}
        __state=EliteScopedPending(mob);
        if(!__state)return true;
        if(EliteNativeComplete(mob)){__result=true;return false;}
        try
        {
            if(EliteAwakeAndInitialized(mob))return true;
        }
        catch { }
        __result=false;return false;
    }
    static void EliteAfterNativeDeath(Mob mob,bool __state,ref bool __result)
    {
        if(!__state)return;
        // The pinned wrapper returns true even when its catch merely hides the ghost.
        __result=!EliteHasNativeFault(mob) && EliteNativeComplete(mob);
        if(!__result)EliteIncompleteNativeCalls++;
    }
    static bool EliteRunPendingWithoutEarlyRemoval(Mob mob,ref bool __result)
    {
        if(EliteHasNativeFault(mob)){__result=false;EliteBlockedFaultRetries++;return false;}
        if(!EliteScopedPending(mob))return true;
        __result=false;
        try
        {
            if(!EliteNativeComplete(mob) && !EliteAwakeAndInitialized(mob))return false;
            if(!EliteNativeComplete(mob))CsfDeathCalls.Run(mob);
            __result=!EliteHasNativeFault(mob) && EliteNativeComplete(mob);
            if(__result)CsfDeathCalls.Clear(mob);
        }
        catch { /* Do not remove intent before a failed native callback. */ }
        return false;
    }
    static void EliteCacheDeferredZeroLife(Mob mob,bool __result)
    {
        if(__result && EliteScopedPending(mob))EliteSetCachedZeroLife(mob);
    }
    static void EliteSetCachedZeroLife(Mob mob)
    {
        lock(Gate)SetDeathLifeLocked(mob);
    }
    static void EliteFencePendingPositiveLife(ref IReadOnlyList<NetNode.MobStateSnapshot> states)
    {
        if(states==null || !EliteClient())return;
        lock(Gate)
        {
            var forward=CsfMobs.IdToMob;DeathSelection<NetNode.MobStateSnapshot>? filtered=null;
            for(int i=0;i<states.Count;i++)
            {
                var state=states[i];bool reject=state.Life>0 && Current(state.Generation) && forward.TryGetValue(state.Index,out var mob) &&
                    mob!=null && (EliteHasNativeFault(mob) || EliteScopedPending(mob));
                if(reject)filtered??=DeathSelection<NetNode.MobStateSnapshot>.Begin(states,i);
                else filtered?.Keep(i);
            }
            if(filtered!=null)states=filtered;
        }
    }
}
