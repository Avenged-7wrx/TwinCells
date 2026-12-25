using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using AttackData=dc.tool.atk.AttackData;
using Mob=dc.en.Mob;
using R=ComboFixRules;
using TwinCells.Platform;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
// CoopComboFix (Alpha2 unit U8; PLAN-ALPHA2.md issue 11, owner decision Q2; rules and game facts in ComboFixRules.cs).
//
// Part A (both roles; in practice the host, the only role that replays):
//   - Harmony prefix + finalizer on the base mod's private static TryReplayIncomingSpecialHitReaction(Mob,double)
//     (the replay runs synchronously inside it) and TryApplyHostBossFinishingHit(Mob,int) (IL 125564) keep a
//     [ThreadStatic] depth;
//   - a DCCM hook on dc.en.Hook_Mob.onDirectHitFromHero (native Mob.onDirectHitFromHero f@1076; the GardenerBoss
//     override f@9425 keeps its own code and only loses the super call during a replay) returns without calling the
//     original while a replay depth is above 0 or the base mod's KingSkin weapon context is active
//     (KingWeaponSupport.IsInKingContext: a remote avatar's weapon must not feed the local hero's combo either).
// Part B (the client's own combo in its hit hint, and its CCMB1 capability exchange) is gone since protocol 113: a guest
// strike carries the damage of the guest's own hit, which already contains his combo (docs/protocol-113.md, B56).
// Every body: try/catch behind one fault gate (8 consecutive / 64 total -> pass-through for the session); the original
// game calls are never wrapped, so a game exception is not swallowed or changed. Logs: rate-limited ("[CoopComboFix] ").
// Pins: the base mod release DLL (378BE6B0, 0.5.1.0), hlboot.dat A37869A3, the IL of every base method this part patches
// or relies on (IlPins, release bytes), and GameProxy symbolically (ComboProxyFingerprint.cs).
public static class ComboFixPatch
{
    public const string Owner="CoopComboFix.20261112";
    // M1 PIN (migration design 2.1 row 24): the base-release pin 378BE6B0 is deleted (TwinCells.dll is the base now).
    // M1 PIN: the hlboot pin A37869A3 is deleted (src/Startup/EnvironmentPins.cs checks hlboot once, at start-up).
    const BindingFlags S=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.DeclaredOnly;
    const BindingFlags I=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.DeclaredOnly;
    // M1 NAME (D-M1-05): the type-name consts SyncName and KingName are deleted; Bind's lookups are typeof(MS) and
    // typeof(DeadCellsMultiplayerMod.Ghost.KingWeaponSupport) now

    // Patched: replay, boss finish and OnFrameUpdate. Relied on: the King context getter.
    // M1 PIN (migration design 2.1 row 24, port review 4.4): the IL pin table IlPins (12 bodies, GetILAsByteArray, which
    // G6 forbids) is deleted with PinIl and its calls in Bind; those bodies are TwinCells.dll's own legacy code now (G-IL
    // pins them against the release). These comment lines keep the SRC line numbers.
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //

    static readonly object Gate=new();
    static bool _bound,_installed;
    static string _error;
    public static string InitializationError=>_error;
    public static bool Installed=>_installed;

    public static string ProxyPath{get;private set;}="";
    static readonly FaultGate Breaker=new("ComboFixPatch.Breaker",FaultPolicies.Standard);// M1 GATE (migration design 2.2 row 24: the inline 8/64 rule -> FaultGate Standard; gap G2-P-7): the three breaker fields
    // _tripped (volatile), _consecutive and _faults with ComboFixRules.ShouldTrip(c, n) are this gate: Tripped, Ok() and
    // FailReport() (first, trippedNow); its Faults is the total.
    public static bool Tripped=>Breaker.Tripped;

    // ---- bound members (Bind: reflection, pins and IL checks only; no game state, no static constructor run) ----
    internal static MethodInfo ReplayMethod,BossMethod,KingGetter,FrameMethod;
    internal static Func<bool> InKingContext;

    // ---- replays under way (game thread) ----
    [ThreadStatic] static int _replayDepth;
    [ThreadStatic] static int _bossDepth;

    // ---- counters ----
    static long _replaySkips,_bossSkips,_kingSkips,_directPassed;
    static long _lastStatsAt=long.MinValue;
    static (long Replay,long Boss,long King,long Direct,long Faults,bool Off) _lastStatsState;

    // DCCM hooks. The generated hook/orig delegate types derive from System.Private.CoreLib's MulticastDelegate, which the
    // pack's reference set (PSHOME\ref) cannot name at compile time, so the handlers are DynamicMethods built from the
    // events' own reflected signatures (pattern of tests\SyncAudit.Gameplay.cs:30-36, natively proven). Each handler calls
    // the original itself, in its own IL, outside any managed try block of ours.
    sealed class NativeHook{public EventInfo Event;public Delegate Handler;public bool Added;}
    static NativeHook _hDirect;
    static Harmony _harmony;

    // M1 PIN: the Hash helper (CoopPackRuntime.PackPins.Sha256) is deleted with the pins it served.
    // M1 PIN: IlSha (SHA-256 of an IL body) is deleted with PinIl, its only caller.
    static MethodInfo Method(Type type,string name,bool isStatic,Type ret,params Type[] args)
    {
        var m=type.GetMethod(name,isStatic?S:I,null,args,null);
        if(m==null||m.IsStatic!=isStatic||(ret!=null&&m.ReturnType!=ret))throw new InvalidOperationException("Pinned method mismatch: "+type.Name+"."+name);
        return m;
    }
    // M1 PIN (migration design 2.1 row 24): PinIl, the IL body check (GetILAsByteArray, which G6 forbids; length and SHA-256
    // against IlPins, "Pinned IL changed: <key>", "No IL pin for <key>"; it filled PinnedMethods), is deleted with IlPins.
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //

    // Reflection binding, file pins and IL pins. Touches no game state and installs nothing; Test-Glue.ps1 calls it offline
    // against the real release DLL, GameProxy and hlboot. Throws on any mismatch.
    public static void Bind()
    {
        lock(Gate)
        {
            if(_bound)return;
            // M1 PIN (migration design 2.1 row 24, port review 4.4): the base-release check (version 0.5.1.0 and SHA-256 378BE6B0
            // of typeof(ModEntry).Assembly, which is TwinCells.dll now) and the hlboot.dat check (A37869A3, checked once at start-up
            // by src/Startup/EnvironmentPins.cs) and their throws are deleted; the local mod went with them (its other uses, the
            // type-name lookups below, are typeof). These comment lines keep the SRC line numbers.
            //
            ProxyPath="core";// M1 PROXYV (migration design 1.7) + D-M1-12: the per-part GameProxy verifier ComboProxyCompatibility is deleted; ProxyPath prints core
            var sync=typeof(MS);// M1 NAME (D-M1-05): the type-name string becomes typeof
            if(sync.BaseType!=typeof(object))throw new InvalidOperationException("MobsSynchronization is not a plain managed class");
            Method(sync,"TryReplayIncomingSpecialHitReaction",true,typeof(void),typeof(Mob),typeof(double));ReplayMethod=(MethodInfo)HookHub.Method(sync,nameof(MS.TryReplayIncomingSpecialHitReaction),typeof(Mob),typeof(double));// M1 TARGET: the field holds the designator; SRC's checked lookup stays
            Method(sync,"TryApplyHostBossFinishingHit",true,typeof(void),typeof(Mob),typeof(int));BossMethod=(MethodInfo)HookHub.Method(sync,nameof(MS.TryApplyHostBossFinishingHit),typeof(Mob),typeof(int));

            var king=typeof(DeadCellsMultiplayerMod.Ghost.KingWeaponSupport);// M1 NAME (D-M1-05): the type-name string becomes typeof
            KingGetter=Method(king,"get_IsInKingContext",true,typeof(bool));
            // M1 PIN: an IL pin check (PinIl) is deleted.
            var depth=king.GetField("_contextDepth",S);
            if(depth==null||depth.FieldType!=typeof(int)||depth.GetCustomAttribute<ThreadStaticAttribute>()==null)
                throw new InvalidOperationException("Pinned King context depth changed (int, [ThreadStatic])");
            InKingContext=(Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>),KingGetter);

            Method(typeof(ModEntry),"OnFrameUpdate",false,typeof(void),typeof(double));FrameMethod=(MethodInfo)HookHub.Method(typeof(ModEntry),nameof(ModEntry.OnFrameUpdate),typeof(double));
            // The native hook event and the exact handler shape the DynamicMethod is built for.
            _hDirect=BindHook(typeof(dc.en.Hook_Mob),"onDirectHitFromHero",typeof(void),typeof(Mob),typeof(AttackData));
            _bound=true;
        }
    }

    public static void Install()
    {
        lock(Gate)
        {
            if(_installed)return;
            if(_error!=null)throw new InvalidOperationException("Earlier CoopComboFix initialization failed: "+_error);
            var patched=new List<MethodBase>();
            try
            {
                Bind();
                _harmony=new Harmony(Owner);
                void Patch(MethodBase target,string prefix,string postfix,string finalizer,int priority)
                {
                    patched.Add(target);
                    // M1 HOOK (migration design 1.4): the local H(n) (new HarmonyMethod(GetMethod(n,Static|NonPublic)){priority}) is HookHub.Prefix/Postfix/Finalizer(typeof(ComboFixPatch),n,priority)
                    HookHub.Patch(ModuleId.Combo,_harmony,target,prefix:prefix==null?null:HookHub.Prefix(typeof(ComboFixPatch),prefix,priority),postfix:postfix==null?null:HookHub.Postfix(typeof(ComboFixPatch),postfix,priority),finalizer:finalizer==null?null:HookHub.Finalizer(typeof(ComboFixPatch),finalizer,priority));
                    ExactlyOnce(target,prefix!=null,postfix!=null,finalizer!=null);
                }
                Patch(ReplayMethod,nameof(BeforeReplay),null,nameof(AfterReplay),Priority.First);
                Patch(BossMethod,nameof(BeforeBoss),null,nameof(AfterBoss),Priority.First);
                Patch(FrameMethod,null,nameof(AfterFrame),null,Priority.Normal);

                BuildDirectHook(_hDirect);AddHook(_hDirect,HookHub.Event(typeof(dc.en.Hook_Mob),nameof(dc.en.Hook_Mob.onDirectHitFromHero)),HookHub.Method(typeof(ComboFixPatch),nameof(SkipDirectHit)));

                _installed=true;
            }
            catch(Exception e)
            {
                _error=e.GetBaseException().Message;
                try{if(_hDirect is {Added:true} h){HookHub.Remove(ModuleId.Combo,h.Event,h.Handler);h.Added=false;}}catch(Exception r){_error+="; rollback: "+r.Message;}
                if(_harmony!=null)foreach(var t in patched.Distinct())try{HookHub.Unpatch(ModuleId.Combo,_harmony,t,HarmonyPatchType.All,Owner);}catch(Exception r){_error+="; rollback: "+r.Message;}
                throw;
            }
        }
    }

    // ---- DCCM hook construction ----
    // An event of a generated Hook_* class: static, handler = (orig, self, args...) -> ret, orig = (self, args...) -> ret.
    static NativeHook BindHook(Type hookClass,string name,Type ret,params Type[] args)
    {
        var ev=HookHub.Event(hookClass,name);// M1 TARGET (D-M1-23 b: each call site in Bind passes typeof and a constant name): HookHub.Event throws itself; the ?? throw goes
        if(ev.AddMethod==null||!ev.AddMethod.IsStatic||ev.RemoveMethod==null)throw new InvalidOperationException("Native hook event is not static: "+name);
        var invoke=ev.EventHandlerType.GetMethod("Invoke")??throw new InvalidOperationException("Native hook handler without Invoke: "+name);
        var p=invoke.GetParameters().Select(x=>x.ParameterType).ToArray();
        var origInvoke=p.Length>0?p[0].GetMethod("Invoke"):null;
        if(invoke.ReturnType!=ret||p.Length!=args.Length+1||!typeof(Delegate).IsAssignableFrom(p[0])||origInvoke==null||origInvoke.ReturnType!=ret||
           !p.Skip(1).SequenceEqual(args)||!origInvoke.GetParameters().Select(x=>x.ParameterType).SequenceEqual(args))
            throw new InvalidOperationException("Native hook signature changed: "+hookClass.Name+"."+name);
        return new NativeHook{Event=ev};
    }
    static void AddHook(NativeHook h,EventInfo ev,MethodBase probe){HookHub.AddEvent(ModuleId.Combo,ev,h.Handler,probe);h.Added=true;}// M1 HOOK (migration design 1.4 item 6): the event (the designator of h.Event's event) and the counted probe come from each call site (D-M1-23 b)
    static System.Reflection.Emit.ILGenerator NewHandler(NativeHook h,string name,out System.Reflection.Emit.DynamicMethod dm,out Type[] p,out MethodInfo origInvoke)
    {
        var invoke=h.Event.EventHandlerType.GetMethod("Invoke");
        p=invoke.GetParameters().Select(x=>x.ParameterType).ToArray();origInvoke=p[0].GetMethod("Invoke");
        dm=new System.Reflection.Emit.DynamicMethod("CoopComboFix_"+name,invoke.ReturnType,p,typeof(ComboFixPatch).Module,true);
        return dm.GetILGenerator();
    }
    static void Finish(NativeHook h,System.Reflection.Emit.DynamicMethod dm)
    {
        h.Handler=dm.CreateDelegate(h.Event.EventHandlerType);
        System.Runtime.CompilerServices.RuntimeHelpers.PrepareDelegate(h.Handler);
    }
    static MethodInfo Own(string name)=>typeof(ComboFixPatch).GetMethod(name,BindingFlags.Static|BindingFlags.NonPublic)??throw new MissingMethodException("ComboFixPatch",name);
    // onDirectHitFromHero: if(SkipDirectHit(self)) return; orig(self, a);
    static void BuildDirectHook(NativeHook h)
    {
        var il=NewHandler(h,"onDirectHitFromHero",out var dm,out _,out var origInvoke);
        var call=il.DefineLabel();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Call,Own(nameof(SkipDirectHit)));
        il.Emit(System.Reflection.Emit.OpCodes.Brfalse_S,call);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        il.MarkLabel(call);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Callvirt,origInvoke);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        Finish(h,dm);
    }
    static void ExactlyOnce(MethodBase target,bool prefix,bool postfix,bool finalizer)
    {
        var info=Harmony.GetPatchInfo(target)??throw new InvalidOperationException("Patch missing on "+target.Name);
        int Ours(IEnumerable<Patch> ps)=>ps.Count(p=>p.owner==Owner);
        if(Ours(info.Prefixes)!=(prefix?1:0)||Ours(info.Postfixes)!=(postfix?1:0)||Ours(info.Finalizers)!=(finalizer?1:0)||Ours(info.Transpilers)!=0)
            throw new InvalidOperationException("Patch on "+target.Name+" was not installed exactly once");
    }
    public static string Describe()=>"partA=on (replays, boss finishing hits, King context) proxy="+ProxyPath;

    // ---- fault gate ----
    internal static void Fault(Exception e)
    {
        var (first,trip)=Breaker.FailReport();// M1 GATE (migration design 2.2 row 24): counts the fault; first = the session's first fault (SRC n==1),
        // trip = this fault tripped the gate (SRC !_tripped && ComboFixRules.ShouldTrip(++consecutive, total), 8 consecutive or
        // 64 in total: FaultPolicies.Standard); the gate stays tripped as SRC's _tripped did.
        //
        if(first||trip)Warn("fault"+(trip?"; switched off for this session, the game's own combo rules apply again":"")+": "+e.GetBaseException().GetType().Name+": "+e.GetBaseException().Message);
    }
    internal static void Ok(){Breaker.Ok();}// M1 GATE: resets the consecutive count (SRC: _consecutive=0)
    internal static void Info(string text){try{Serilog.Log.Information("[CoopComboFix] {Text:l}",text);}catch{}}
    internal static void Warn(string text){try{Serilog.Log.Warning("[CoopComboFix] {Text:l}",text);}catch{}}

    // ================= Harmony bodies (never throw) =================
    static void BeforeReplay(out bool __state){_replayDepth++;__state=true;}
    static Exception AfterReplay(Exception __exception,bool __state){if(__state)_replayDepth--;return __exception;}
    static void BeforeBoss(out bool __state){_bossDepth++;__state=true;}
    static Exception AfterBoss(Exception __exception,bool __state){if(__state)_bossDepth--;return __exception;}

    // Frame tick (game thread, after ModEntry.OnFrameUpdate): the stats line.
    static void AfterFrame()
    {
        if(!_installed)return;
        try
        {
            Stats(Environment.TickCount64);
        }
        catch(Exception e){Fault(e);}
    }
    static void Stats(long now)
    {
        if(!R.StatsDue(now,_lastStatsAt,true))return;
        if(_lastStatsAt==long.MinValue&&_replaySkips+_bossSkips+_kingSkips+_directPassed==0)return;
        WriteChangedStats(now);
    }
    static void WriteChangedStats(long now)
    {
        // A quiet minute leaves the timer due. Do not format again until a value changes.
        long faults=Breaker.Faults;
        bool off=Breaker.Tripped;
        var state=(_replaySkips,_bossSkips,_kingSkips,_directPassed,faults,off);
        if(state==_lastStatsState)return;
        _lastStatsState=state;_lastStatsAt=now;
        Info("stats replaySkipped="+_replaySkips+" bossSkipped="+_bossSkips+" kingSkipped="+_kingSkips+" ownDirectHits="+_directPassed+
            " faults="+faults+(off?" OFF":""));
    }

    // ================= DCCM hook body (called from the DynamicMethod handler; never throws) =================
    // Part A: true = the handler returns without calling the original Mob.onDirectHitFromHero.
    static bool SkipDirectHit(Mob self)
    {
        if(Breaker.Tripped)return false;
        try
        {
            var verdict=R.DirectHitVerdict(_replayDepth,_bossDepth,InKingContext());
            if(verdict!=R.Skip.None)Count(verdict,self);
            else _directPassed++;
            Ok();
            return verdict!=R.Skip.None;
        }
        catch(Exception e){Fault(e);return false;}
    }
    static void Count(R.Skip verdict,Mob self)
    {
        long n=verdict==R.Skip.Replay?++_replaySkips:verdict==R.Skip.BossFinish?++_bossSkips:++_kingSkips;
        if(!R.LogOccurrence(n))return;
        string what=verdict==R.Skip.Replay?"replayed partner hit":verdict==R.Skip.BossFinish?"partner's boss finishing hit":"partner avatar weapon hit (King context)";
        Info("Kept a "+what+" out of the local combo and on-hit effects (#"+n+", "+(self?.GetType().Name??"?")+")");
    }

    // Read by the unit probe (part-state) and the logs; no game object.
    public static string Status()=>"installed="+(_installed?1:0)+";tripped="+(Breaker.Tripped?1:0)+";proxy="+ProxyPath+
        ";replaySkipped="+_replaySkips+";bossSkipped="+_bossSkips+";kingSkipped="+_kingSkips+";ownDirectHits="+_directPassed+
        ";faults="+Breaker.Faults;
}
