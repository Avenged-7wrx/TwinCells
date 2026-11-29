using System;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using dc.en.inter;
using DeadCellsMultiplayerMod;
using TwinCells.Platform;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;using IS=DeadCellsMultiplayerMod.Interaction.InteractionSync;
public sealed partial class CoopSyncFixes
{
    static readonly Type DoorSync=typeof(IS);// M1 NAME (D-M1-05)
    static readonly MethodInfo IsTransitionQuiesced=Mobs.GetMethod("IsSyncQuiescedForTransition",Flags);
    static readonly MethodInfo NativeDoorOpen=typeof(Door).GetMethods(InstanceFlags|BindingFlags.DeclaredOnly).Single(m=>m.Name=="open" && m.GetParameters().Length==3);
    static long CorrectedDoorOpenArguments,NativeDoorStateReads,HeldDeathConsumes;
    static void InitializeDoorAndDeathBoundaries(Harmony harmony)
    {
        if(!Disabled("DOORS")){
            HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(IS),nameof(IS.ApplyRemoteDoorEvents)),// M1 TARGET + HOOK (migration design 1.4): DoorSync's method by designator
                transpiler:HookHub.Transpiler(typeof(CoopSyncFixes),nameof(RewriteRemoteDoorCalls)));
            HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(IS),nameof(IS.GetAuthoritativeDoorState)),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(ReadNativeDoorState)));
        }
        if(!Disabled("DIE_BOUNDARY"))Patch(harmony,typeof(MS),nameof(MS.ConsumeIncomingMobDies),nameof(HoldDeathsBeforeConsume));// M1 HELPER (D-M1-23 b)
    }
    static IEnumerable<CodeInstruction> RewriteRemoteDoorCalls(IEnumerable<CodeInstruction> instructions)
    {
        int replaced=0;var shim=typeof(CoopSyncFixes).GetMethod(nameof(ReplayRemoteDoorOpen),Flags);
        foreach(var instruction in instructions){if(instruction.Calls(NativeDoorOpen)){instruction.opcode=OpCodes.Call;instruction.operand=shim;replaced++;}yield return instruction;}
        HookHub.Matched(replaced);if(replaced!=2)throw new InvalidOperationException("Pinned remote door callsites changed");// M1 REPORT (D-M1-22): the door open calls the matching replaced, build/transpilers.tsv slot 9
    }
    static void ReplayRemoteDoorOpen(Door door,int direction,int? duration,double? ratio)
    {
        // Patch the managed receiver callsites, not a generated native wrapper (which DCCM hooks).
        if(!duration.HasValue && (direction==180||direction==300)){duration=direction;direction=1;CorrectedDoorOpenArguments++;}
        NativeDoorOpen.Invoke(door,new object[]{direction,duration,ratio});
    }
    static bool ReadNativeDoorState(Door door,ref string __result)
    {
        if(door==null || door.destroyed)return true;
        // _closed updates native collision immediately; openFactor is only the animated pose.
        // TriggeredDoor remains locked after an elite script opens it. locked controls
        // activation, while native applyCollisions depends on _closed (including its override).
        __result=door.broken?"state_broken":!door._closed?"state_open":"state_closed";
        NativeDoorStateReads++;
        return false;
    }
    static bool HoldDeathsBeforeConsume()
    {
        if(!CsfMobs.SyncQuiesced())return true;   // IsSyncQuiescedForTransition, entered on every call as before
        HeldDeathConsumes++;
        return false;
    }
}
