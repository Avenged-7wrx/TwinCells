using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using HarmonyLib;
using ModCore.Mods;
using Serilog;
using TwinCells.Platform;
// The pinned mod already has a visual-only path for Flint. Its alias list misses
// the actual v35 item ID. Reuse that path before any detached runtime is created;
// local vanilla preparation and authoritative MobSync damage are untouched.
public sealed class CoopFlintFix
{
    const string Owner="CoopFlintFix.BehemothHammer.20261108";
    // M1 PIN (migration design 2.1 row 6): the base-release pin 378BE6B0 is deleted (TwinCells.dll is the base now).
    const BindingFlags Static=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static;
    static readonly object Gate=new();
    static long Decisions;
    public static bool Ready {get;private set;}
    public static bool Disabled {get;private set;}
    public static string InitializationError {get;private set;}
    public static long GuardedDecisions=>Interlocked.Read(ref Decisions);
    public const string GuardReason="kind-behemoth-hammer-v35";
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 6 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        Install();
        Log.Information("[CoopFlintFix] Exact BehemothHammer visual replay guard ready; disabled={Disabled}",Disabled);
    }
    public static void Install()
    {
        lock(Gate)
        {
            if(Ready)return;
            if(InitializationError!=null)throw new InvalidOperationException(InitializationError);
            Harmony harmony=null;MethodInfo target=null;
            try
            {
                // M1 PIN (migration design 2.1 row 6, port review 4.3): the base check (assembly version 0.5.1.0 and SHA-256
                // 378BE6B0 of typeof(NetNode).Assembly, TwinCells.dll now) and its throw are deleted; the local assembly went with
                // them (its other use, the type lookup below, is typeof now). These comment lines keep the SRC line numbers.
                var type=typeof(DeadCellsMultiplayerMod.Ghost.KingWeaponSupport);// M1 NAME (D-M1-05): the type-name string becomes typeof
                target=(MethodInfo)HookHub.Method(type,nameof(DeadCellsMultiplayerMod.Ghost.KingWeaponSupport.RequiresVisualOnlyRemoteReplay),typeof(string),typeof(dc.tool.Weapon),typeof(string).MakeByRefType());// M1 TARGET: the 3-parameter overload by its types
                var args=target.GetParameters();
                if(target.ReturnType!=typeof(bool) || args[0].ParameterType!=typeof(string) || args[1].ParameterType.FullName!="dc.tool.Weapon" ||
                    args[2].ParameterType!=typeof(string).MakeByRefType() || !args[2].IsOut)
                    throw new InvalidOperationException("Pinned remote weapon policy signature changed");
                Disabled=Environment.GetEnvironmentVariable("COOP_FLINT_GUARD_DISABLE")=="1";
                harmony=new Harmony(Owner);
                HookHub.Patch(ModuleId.Flint,harmony,target,prefix:HookHub.Prefix(typeof(CoopFlintFix),nameof(RecognizeNativeKind)));
                if(!Harmony.GetPatchInfo(target).Owners.Contains(Owner))throw new InvalidOperationException("Flint policy hook not registered");
                Ready=true;
            }
            catch(Exception error)
            {
                Ready=false;InitializationError=error.Message;
                if(harmony!=null && target!=null)try{HookHub.Unpatch(ModuleId.Flint,harmony,target,HarmonyPatchType.All,Owner);}catch(Exception rollback){InitializationError+="; rollback: "+rollback.Message;}
                throw;
            }
        }
    }
    static bool RecognizeNativeKind(string __0,ref string __2,ref bool __result)
    {
        if(!Ready || Disabled || !string.Equals(__0?.Trim(),"BehemothHammer",StringComparison.OrdinalIgnoreCase))return true;
        __2=GuardReason;__result=true;Interlocked.Increment(ref Decisions);return false;
    }
}
