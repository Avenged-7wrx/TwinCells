using System;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using Entity=dc.Entity;
using dc.en;
using dc.tool.atk;
using DeadCellsMultiplayerMod;
using ModCore.Mods;
using Serilog;
using TwinCells.Diagnostics;using TwinCells.Platform;
// Optional standalone candidate. The original multiplayer assembly is never modified.
public sealed class CoopReviveFix
{
    // M1 PIN (migration design 2.1 row 14): the base-release pin 378BE6B0 is deleted (TwinCells.dll is the base now).
    // M1 PIN: the raw GameProxy pin 2A1803BA is deleted (one GameProxy verifier, migration design 1.7; G8).
    // M1 PIN: the hlboot pin A37869A3 is deleted (src/Startup/EnvironmentPins.cs checks hlboot once, at start-up).
    const BindingFlags F=BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
    static readonly object InitGate=new object();
    static readonly FieldInfo FakeDead=typeof(ModEntry).GetField("_localFakeDead",F);
    static readonly FieldInfo Role=typeof(ModEntry).GetField("_netRole",F);
    static Delegate Handler;
    static EventInfo Hook;
    static bool InstallAttempted;
    public static bool Ready {get;private set;}
    public static bool Disabled {get;private set;}
    public static string InitializationError {get;private set;}
    public static long Suppressed,Forwarded,PredicateErrors,ObserverErrors;
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 14 creates it and ModuleHost calls Initialize.

    public void Initialize()
    {
        lock(InitGate)
        {
            if(Ready || Disabled)return;
            if(InstallAttempted)throw new InvalidOperationException("CoopReviveFix initialization previously failed");
            InstallAttempted=true;
            if(Environment.GetEnvironmentVariable("COOP_REVIVE_BOUNDARY_DISABLE")=="1")
            {Disabled=true;Log.Information("[CoopReviveFix] Disabled by COOP_REVIVE_BOUNDARY_DISABLE");return;}
            bool addAttempted=false;
            try
            {
                // M1 PIN/PROXYV: the VerifyPinnedFiles() call is deleted with the method (base, proxy and hlboot pins).
                if(FakeDead==null || FakeDead.IsStatic || FakeDead.FieldType!=typeof(bool) ||
                   Role==null || Role.IsStatic || Role.FieldType!=typeof(NetRole))throw new InvalidOperationException("Pinned fake-death fields changed");
                Hook=HookHub.Event(typeof(dc.Hook_Entity),nameof(dc.Hook_Entity.applyAttackResult));
                var abi=ReviveNativeAbi.Validate(Hook);
                var boundary=new ReviveDamageBoundary(IsCurrentLocalFakeDead,ReviveNativeAbi.MakeForwarder(abi.Original),Observe,ObservePredicateError);
                Handler=ReviveNativeAbi.MakeHandler(abi.Handler,boundary);
                addAttempted=true;HookHub.AddEvent(ModuleId.Revive,Hook,Handler,HookHub.Method(typeof(ReviveDamageBoundary),nameof(ReviveDamageBoundary.Invoke)));
                Ready=true;
                Log.Information("[CoopReviveFix] Ready: source-less damage to the current local downed hero is fenced before health subtraction");
            }
            catch(Exception ex)
            {
                Ready=false;InitializationError=ex.ToString();
                if(addAttempted && Hook!=null && Handler!=null)
                {try{HookHub.Remove(ModuleId.Revive,Hook,Handler);}catch(Exception rollback){InitializationError+="\nRollback: "+rollback;}}
                Handler=null;throw;
            }
        }
    }
    // M1 PIN (migration design 2.1 row 14, port review 6.3): VerifyPinnedFiles is deleted. It checked the base release
    // (version 0.5.1.0 and SHA-256 378BE6B0 of typeof(ModEntry).Assembly, which is TwinCells.dll now) and hlboot.dat
    // (A37869A3, checked once at start-up by src/Startup/EnvironmentPins.cs), and threw
    // "CoopReviveFix requires the pinned original 0.5.1 multiplayer and 35.13.5 native runtime";
    // M1 PROXYV: its ReviveProxyCompatibility.ValidateLoaded(proxy) call goes with the per-part GameProxy verifier (1.7).
    // (these comment lines replace the method's eight lines and the Hash helper's line, so the lines keep SRC numbers)
    //
    //
    // M1 PIN: the Hash helper (CoopPackRuntime.PackPins.Sha256) is deleted with the pins it served.
    static long Ptr(object value)=>value is Entity entity?entity.HashlinkPointer.ToInt64():0;
    // Both checks must read the same captured owner. Validate the field shapes once in Initialize.
    [UnsafeAccessor(UnsafeAccessorKind.Field,Name="_localFakeDead")]
    static extern ref readonly bool LocalFakeDeadField(ModEntry owner);
    [UnsafeAccessor(UnsafeAccessorKind.Field,Name="_netRole")]
    static extern ref readonly NetRole NetRoleField(ModEntry owner);
    static bool IsDownedInSession(ModEntry owner)=>LocalFakeDeadField(owner) && NetRoleField(owner)!=NetRole.None;
    static bool IsCurrentLocalFakeDead(Entity target)
    {
        if(!Ready || Disabled || target==null)return false;
        var hero=ModEntry.me;if(hero==null)return false;
        long targetPointer=Ptr(target),heroPointer=Ptr(hero);
        if(targetPointer==0 || targetPointer!=heroPointer)return false;
        var owner=ModEntry.Instance;if(owner==null || !IsDownedInSession(owner))return false;
        var net=ModEntry._net;
        if(net==null || !net.IsAlive || hero.destroyed)return false;
        var game=dc.pr.Game.Class.ME;var level=hero._level;var targetLevel=target._level;var current=game?.curLevel;
        var snapshot=new ReviveIdentity {
            Downed=true,ActiveNet=true,ActiveRole=true,HeroValid=!hero.destroyed,
            Target=targetPointer,Hero=heroPointer,GameHero=Ptr(game?.hero),
            TargetLevel=targetLevel?.HashlinkPointer.ToInt64()??0,HeroLevel=level?.HashlinkPointer.ToInt64()??0,CurrentLevel=current?.HashlinkPointer.ToInt64()??0,
            HeroGame=level?.game?.HashlinkPointer.ToInt64()??0,CurrentGame=game?.HashlinkPointer.ToInt64()??0,
            StableOwner=ReferenceEquals(ModEntry.Instance,owner) && ReferenceEquals(ModEntry._net,net) && net.IsAlive && IsDownedInSession(owner)
        };
        return ReviveIdentity.ShouldSuppress(snapshot);
    }
    static void Observe(bool suppressed){if(suppressed)Interlocked.Increment(ref Suppressed);else Interlocked.Increment(ref Forwarded);}
    static void ObservePredicateError(Exception ex)
    {Interlocked.Increment(ref PredicateErrors);try{Log.Warning("[CoopReviveFix] Classification failed; native damage is forwarded: {Error}",ex.Message);}catch{Interlocked.Increment(ref ObserverErrors);}}
}

// Scalar classification is independently testable without native objects or game initialization.
public struct ReviveIdentity
{
    public bool Downed,ActiveNet,ActiveRole,HeroValid,StableOwner;
    public long Target,Hero,GameHero,TargetLevel,HeroLevel,CurrentLevel,HeroGame,CurrentGame;
    public static bool ShouldSuppress(ReviveIdentity s)=>s.Downed && s.ActiveNet && s.ActiveRole && s.HeroValid && s.StableOwner && s.Target!=0 && s.Target==s.Hero && s.Hero==s.GameHero &&
        s.HeroLevel!=0 && s.TargetLevel==s.HeroLevel && s.HeroLevel==s.CurrentLevel && s.HeroGame!=0 && s.HeroGame==s.CurrentGame;
}
public sealed class ReviveDamageBoundary
{
    readonly Func<Entity,bool> Predicate;
    readonly Action<object,Entity,AttackData> Forward;
    readonly Action<bool> Observer;
    readonly Action<Exception> PredicateError;
    public ReviveDamageBoundary(Func<Entity,bool> predicate,Action<object,Entity,AttackData> forward,Action<bool> observer,Action<Exception> predicateError)
    {Predicate=predicate??throw new ArgumentNullException(nameof(predicate));Forward=forward??throw new ArgumentNullException(nameof(forward));Observer=observer;PredicateError=predicateError;}
    public void Invoke(object original,Entity target,AttackData attack)
    {
        LastStep.Enter("p14.hit.enter");try{bool suppress=false;
        try{suppress=Predicate(target);}catch(Exception ex){try{PredicateError?.Invoke(ex);}catch{}}
        try{Observer?.Invoke(suppress);}catch{}
        if(suppress)return;
        // Keep original outside every observer/predicate catch: preserve its exact exception object.
        LastStep.Enter("p14.hit.forward");Forward(original,target,attack);
        }finally{LastStep.Exit("p14.hit.exit");}}
}
public static class ReviveNativeAbi
{
    public sealed class Shape {public Type Handler,Original;}
    public static Shape Validate(EventInfo hook)
    {
        if(hook==null || hook.AddMethod==null || hook.RemoveMethod==null || !hook.AddMethod.IsStatic || !hook.RemoveMethod.IsStatic)throw new InvalidOperationException("Pinned Entity.applyAttackResult hook is absent");
        var handler=hook.EventHandlerType;var invoke=handler?.GetMethod("Invoke");var p=invoke?.GetParameters();
        if(invoke==null || invoke.ReturnType!=typeof(void) || p.Length!=3 || p[1].ParameterType!=typeof(Entity) || p[2].ParameterType!=typeof(AttackData) || !typeof(Delegate).IsAssignableFrom(p[0].ParameterType))
            throw new InvalidOperationException("Pinned native applyAttackResult handler ABI changed");
        var original=p[0].ParameterType;var call=original.GetMethod("Invoke");var args=call?.GetParameters();
        if(call==null || call.ReturnType!=typeof(void) || args.Length!=2 || args[0].ParameterType!=typeof(Entity) || args[1].ParameterType!=typeof(AttackData))
            throw new InvalidOperationException("Pinned native applyAttackResult original ABI changed");
        return new Shape{Handler=handler,Original=original};
    }
    public static Action<object,Entity,AttackData> MakeForwarder(Type original)
    {
        var dm=new DynamicMethod("CoopReviveFix_Original",typeof(void),new[]{typeof(object),typeof(Entity),typeof(AttackData)},typeof(ReviveNativeAbi),true);var il=dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Castclass,original);il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Ldarg_2);il.Emit(OpCodes.Callvirt,original.GetMethod("Invoke"));il.Emit(OpCodes.Ret);
        return (Action<object,Entity,AttackData>)dm.CreateDelegate(typeof(Action<object,Entity,AttackData>));
    }
    public static Delegate MakeHandler(Type handler,ReviveDamageBoundary boundary)
    {
        var p=handler.GetMethod("Invoke").GetParameters();var dm=new DynamicMethod("CoopReviveFix_Boundary",typeof(void),new[]{typeof(ReviveDamageBoundary),p[0].ParameterType,p[1].ParameterType,p[2].ParameterType},typeof(ReviveNativeAbi),true);var il=dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Ldarg_2);il.Emit(OpCodes.Ldarg_3);il.Emit(OpCodes.Callvirt,typeof(ReviveDamageBoundary).GetMethod("Invoke"));il.Emit(OpCodes.Ret);
        return dm.CreateDelegate(handler,boundary);
    }
}
