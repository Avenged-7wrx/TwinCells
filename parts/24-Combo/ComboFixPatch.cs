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
using ComboCount=dc.ui.hud.ComboCount;
using Entity=dc.Entity;
using Hero=dc.en.Hero;
using HeroAttackSource=dc.tool.atk.atkSources.HeroAttackSource;
using Mob=dc.en.Mob;
using R=ComboFixRules;
using TwinCells.Platform;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
// CoopComboFix (Alpha2 unit U8; PLAN-ALPHA2.md issue 11, owner decision Q2; rules and game facts in ComboFixRules.cs).
//
// Part A (both roles; in practice the host, the only role that replays):
//   - Harmony prefix + finalizer on the base mod's private static TryReplayIncomingSpecialHitReaction(Mob,double)
//     (release IL 129657; the replay runs synchronously inside it: RunWithSuppressedMobHitSend -> closure b__0,
//     IL 181279) and TryApplyHostBossFinishingHit(Mob,int) (IL 125564) keep a [ThreadStatic] depth;
//   - a DCCM hook on dc.en.Hook_Mob.onDirectHitFromHero (native Mob.onDirectHitFromHero f@1076; the GardenerBoss
//     override f@9425 keeps its own code and only loses the super call during a replay) returns without calling the
//     original while a replay depth is above 0 or the base mod's KingSkin weapon context is active
//     (KingWeaponSupport.IsInKingContext: a remote avatar's weapon must not feed the local hero's combo either).
// Part B (switch COOP_COMBO_PARTB_DISABLE=1 turns it off on its own):
//   - a DCCM hook on dc.ui.hud.Hook_ComboCount.setValue reads k from the game's own call setValue(n, 1 + k*n);
//   - client: a Harmony postfix on the private static ReadAttackIntentDamage(AttackData) (IL 133616; its only caller is
//     Hook_Mob_onDamage IL 134124, before orig, so the stack count is the one the client's own damage used) multiplies
//     the hint of an attack whose source is the local hero and that has no tag 27 by 1 + k*countAffect(132), while
//     the host answered "on" (ComboFixWire);
//   - host: a DCCM hook on dc.tool.atk.atkSources.Hook_HeroAttackSource.computePerksBonusMul (native f@18793) removes
//     the local hero's combo term k*countAffect(132) from the first perks computation of a replay frame for the
//     replay's own target by the local hero.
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
    // typeof(DeadCellsMultiplayerMod.Ghost.KingWeaponSupport) now (these comment lines keep the SRC line numbers)
    const string ReplayClosure="<>c__DisplayClass200_0";

    // IL pins of the release DLL 378BE6B0 (length, SHA-256 of the IL bytes; GetILAsByteArray returns the original IL even
    // after another module patched the method). Patched: replay, boss finish, intent, HandleLine, RejectIncompatiblePeer,
    // OnFrameUpdate. Relied on: the replay closure (synchronous createFromHeroAndHit with the local hero), Hook_Mob_onDamage
    // (reads the intent before orig and sends it as the hint), EstimateClientAttackDamageHint (passes the intent through),
    // RunWithSuppressedMobHitSend (runs the replay synchronously), the King context getter and SendLineSafe.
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
    public static bool PartBOn{get;private set;}
    public static string ProxyPath{get;private set;}="";
    static readonly FaultGate Breaker=new("ComboFixPatch.Breaker",FaultPolicies.Standard);// M1 GATE (migration design 2.2 row 24: the inline 8/64 rule -> FaultGate Standard; gap G2-P-7): the three breaker fields
    // _tripped (volatile), _consecutive and _faults with ComboFixRules.ShouldTrip(c, n) are this gate: Tripped, Ok() and
    // FailReport() (first, trippedNow); its Faults is the total.
    public static bool Tripped=>Breaker.Tripped;

    // ---- bound members (Bind: reflection, pins and IL checks only; no game state, no static constructor run) ----
    internal static MethodInfo ReplayMethod,BossMethod,IntentMethod,KingGetter,HandleLineMethod,RejectMethod,SendLineMethod,FrameMethod;
    internal static Func<bool> InKingContext;
    static readonly Dictionary<string,MethodBase> PinnedMethods=new(StringComparer.Ordinal);

    // ---- replay frames (game thread) ----
    sealed class ReplayFrame{public IntPtr Mob;public bool Done;}
    [ThreadStatic] static int _replayDepth;
    [ThreadStatic] static int _bossDepth;
    [ThreadStatic] static List<ReplayFrame> _frames;

    // ---- k (game thread writes, game thread reads) ----
    static double _perStack;static bool _perStackKnown;
    public static double PerStack=>_perStack;
    public static bool PerStackKnown=>_perStackKnown;

    // ---- counters ----
    static long _replaySkips,_bossSkips,_kingSkips,_directPassed,_kSeen,_hintsScaled,_hintsNoStacks,_hintsUnsupported,_hintsKUnknown,
        _hostRemoved,_hostNoStacks,_hostKUnknown;
    static string _lastStats="";static long _lastStatsAt=long.MinValue;
    static (long Replay,long Boss,long King,long Direct,long Seen,double? K,long Scaled,long NoStacks,
        long Unsupported,long Removed,long HostNoStacks,long Unknown,long Faults,bool Off) _lastStatsState;
    static bool _warnedHostK,_warnedClientK;

    // DCCM hooks. The generated hook/orig delegate types derive from System.Private.CoreLib's MulticastDelegate, which the
    // pack's reference set (PSHOME\ref) cannot name at compile time, so the handlers are DynamicMethods built from the
    // events' own reflected signatures (pattern of tests\SyncAudit.Gameplay.cs:30-36, natively proven). Each handler calls
    // the original itself, in its own IL, outside any managed try block of ours.
    sealed class NativeHook{public EventInfo Event;public Delegate Handler;public bool Added;}
    static NativeHook _hDirect,_hPerks,_hCombo;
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
            Method(sync,"ReadAttackIntentDamage",true,typeof(double),typeof(AttackData));IntentMethod=(MethodInfo)HookHub.Method(sync,nameof(MS.ReadAttackIntentDamage),typeof(AttackData));
            var origOnDamage=typeof(dc.en.Hook_Mob).GetNestedType("orig_onDamage",BindingFlags.Public)??throw new InvalidOperationException("Hook_Mob.orig_onDamage missing");
            var onDamage=Method(sync,"Hook_Mob_onDamage",false,typeof(void),origOnDamage,typeof(Mob),typeof(AttackData));
            var estimate=Method(sync,"EstimateClientAttackDamageHint",true,typeof(double),typeof(double),typeof(int),typeof(int),typeof(bool));
            var suppressed=Method(sync,"RunWithSuppressedMobHitSend",true,typeof(void),typeof(Action));
            var closureType=sync.GetNestedType(ReplayClosure,BindingFlags.NonPublic)??throw new InvalidOperationException("Pinned replay closure missing");
            var closure=Method(closureType,"<TryReplayIncomingSpecialHitReaction>b__0",false,typeof(void));
            // M1 PIN: an IL pin check (PinIl) is deleted.
            // M1 PIN: an IL pin check (PinIl) is deleted.
            // M1 PIN: an IL pin check (PinIl) is deleted.
            // M1 PIN: an IL pin check (PinIl) is deleted.
            // M1 PIN: an IL pin check (PinIl) is deleted.
            // M1 PIN: an IL pin check (PinIl) is deleted.
            // M1 PIN: an IL pin check (PinIl) is deleted.
            var king=typeof(DeadCellsMultiplayerMod.Ghost.KingWeaponSupport);// M1 NAME (D-M1-05): the type-name string becomes typeof
            KingGetter=Method(king,"get_IsInKingContext",true,typeof(bool));
            // M1 PIN: an IL pin check (PinIl) is deleted.
            var depth=king.GetField("_contextDepth",S);
            if(depth==null||depth.FieldType!=typeof(int)||depth.GetCustomAttribute<ThreadStaticAttribute>()==null)
                throw new InvalidOperationException("Pinned King context depth changed (int, [ThreadStatic])");
            InKingContext=(Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>),KingGetter);
            var net=typeof(NetNode);
            Method(net,"HandleLine",false,typeof(bool),typeof(string),typeof(int?),typeof(string).MakeByRefType());HandleLineMethod=(MethodInfo)HookHub.Method(net,nameof(NetNode.HandleLine),typeof(string),typeof(int?),typeof(string).MakeByRefType());
            Method(net,"RejectIncompatiblePeer",false,typeof(bool),typeof(string),typeof(string));RejectMethod=(MethodInfo)HookHub.Method(net,nameof(NetNode.RejectIncompatiblePeer),typeof(string),typeof(string));
            SendLineMethod=Method(net,"SendLineSafe",false,typeof(System.Threading.Tasks.Task),typeof(string));
            Method(typeof(ModEntry),"OnFrameUpdate",false,typeof(void),typeof(double));FrameMethod=(MethodInfo)HookHub.Method(typeof(ModEntry),nameof(ModEntry.OnFrameUpdate),typeof(double));
            // M1 PIN: an IL pin check (PinIl) is deleted.
            // M1 PIN: an IL pin check (PinIl) is deleted.
            // M1 PIN: an IL pin check (PinIl) is deleted.
            // M1 PIN: an IL pin check (PinIl) is deleted.
            // Members read at run time (exact types).
            var me=typeof(ModEntry).GetField("me",S);var netField=typeof(ModEntry).GetField("_net",S);
            if(me==null||me.FieldType!=typeof(Hero)||!me.IsPublic||netField==null||netField.FieldType!=typeof(NetNode)||!netField.IsPublic)
                throw new InvalidOperationException("Pinned ModEntry fields changed");
            foreach(var (name,type) in new[]{("IsHost",typeof(bool)),("IsAlive",typeof(bool)),("id",typeof(int))})
            {var p=net.GetProperty(name,I);if(p==null||p.PropertyType!=type||p.GetMethod==null||!p.GetMethod.IsPublic)throw new InvalidOperationException("Pinned NetNode."+name+" changed");}
            // M1 PIN: the check that every IL pin was checked (PinnedMethods.Count against IlPins.Length) is deleted with them.
            // The three native hook events and the exact handler shapes the DynamicMethods are built for.
            _hDirect=BindHook(typeof(dc.en.Hook_Mob),"onDirectHitFromHero",typeof(void),typeof(Mob),typeof(AttackData));
            _hPerks=BindHook(typeof(dc.tool.atk.atkSources.Hook_HeroAttackSource),"computePerksBonusMul",typeof(double),typeof(HeroAttackSource),typeof(AttackData),typeof(Entity));
            _hCombo=BindHook(typeof(dc.ui.hud.Hook_ComboCount),"setValue",typeof(int),typeof(ComboCount),typeof(int),typeof(double));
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
                PartBOn=!R.SwitchSet(Environment.GetEnvironmentVariable(R.PartBSwitch));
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
                if(PartBOn)
                {
                    Patch(IntentMethod,null,nameof(AfterIntent),null,Priority.Last);   // after any other postfix: scale the final intent
                    ComboFixWire.Install(_harmony,patched);
                }
                BuildDirectHook(_hDirect);AddHook(_hDirect,HookHub.Event(typeof(dc.en.Hook_Mob),nameof(dc.en.Hook_Mob.onDirectHitFromHero)),HookHub.Method(typeof(ComboFixPatch),nameof(SkipDirectHit)));
                if(PartBOn)
                {
                    BuildComboHook(_hCombo);AddHook(_hCombo,HookHub.Event(typeof(dc.ui.hud.Hook_ComboCount),nameof(dc.ui.hud.Hook_ComboCount.setValue)),HookHub.Method(typeof(ComboFixPatch),nameof(ObserveComboSetValue)));
                    BuildPerksHook(_hPerks);AddHook(_hPerks,HookHub.Event(typeof(dc.tool.atk.atkSources.Hook_HeroAttackSource),nameof(dc.tool.atk.atkSources.Hook_HeroAttackSource.computePerksBonusMul)),HookHub.Method(typeof(ComboFixPatch),nameof(AdjustPerks)));
                }
                _installed=true;
            }
            catch(Exception e)
            {
                _error=e.GetBaseException().Message;
                foreach(var h in new[]{_hDirect,_hCombo,_hPerks})
                    try{if(h!=null&&h.Added){HookHub.Remove(ModuleId.Combo,h.Event,h.Handler);h.Added=false;}}catch(Exception r){_error+="; rollback: "+r.Message;}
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
    // computePerksBonusMul: return AdjustPerks(orig(self, atk, target), self, target);
    static void BuildPerksHook(NativeHook h)
    {
        var il=NewHandler(h,"computePerksBonusMul",out var dm,out _,out var origInvoke);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);il.Emit(System.Reflection.Emit.OpCodes.Ldarg_3);
        il.Emit(System.Reflection.Emit.OpCodes.Callvirt,origInvoke);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);il.Emit(System.Reflection.Emit.OpCodes.Ldarg_3);
        il.Emit(System.Reflection.Emit.OpCodes.Call,Own(nameof(AdjustPerks)));
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        Finish(h,dm);
    }
    // ComboCount.setValue: ObserveComboSetValue(v, mult); return orig(self, v, mult);
    static void BuildComboHook(NativeHook h)
    {
        var il=NewHandler(h,"setValue",out var dm,out _,out var origInvoke);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);il.Emit(System.Reflection.Emit.OpCodes.Ldarg_3);
        il.Emit(System.Reflection.Emit.OpCodes.Call,Own(nameof(ObserveComboSetValue)));
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);il.Emit(System.Reflection.Emit.OpCodes.Ldarg_3);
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
    public static string Describe()=>"partA=on (replays, boss finishing hits, King context) partB="+(PartBOn?"on":"disabled by "+R.PartBSwitch+"=1")+" proxy="+ProxyPath;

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

    internal static Hero LocalHero()
    {
        var game=dc.pr.Game.Class.ME;
        if(game==null||game.HashlinkPointer==IntPtr.Zero)return null;
        var hero=game.hero;
        if(hero==null||hero.HashlinkPointer==IntPtr.Zero||hero.destroyed)return null;
        return hero;
    }

    // ================= Harmony bodies (never throw) =================
    static void BeforeReplay(Mob mob,out bool __state)
    {
        __state=false;
        try
        {
            (_frames??=new List<ReplayFrame>(4)).Add(new ReplayFrame{Mob=mob==null?IntPtr.Zero:mob.HashlinkPointer});
            _replayDepth++;__state=true;
        }
        catch(Exception e){Fault(e);}
    }
    static Exception AfterReplay(Exception __exception,bool __state)
    {
        if(__state)
        {
            _replayDepth--;
            var frames=_frames;if(frames!=null&&frames.Count>0)frames.RemoveAt(frames.Count-1);
        }
        return __exception;
    }
    static void BeforeBoss(out bool __state){_bossDepth++;__state=true;}
    static Exception AfterBoss(Exception __exception,bool __state){if(__state)_bossDepth--;return __exception;}

    // Client, Part B: the intent of the local hero's own attack, scaled by his own combo. Runs inside Hook_Mob_onDamage
    // before orig (release IL 134124), so countAffect(132) is the stack count the client's own damage used.
    static void AfterIntent(AttackData attack,ref double __result)
    {
        if(Breaker.Tripped||!PartBOn)return;
        try
        {
            var net=ModEntry._net;
            if(net==null||net.IsHost||!net.IsAlive)return;
            long now=Environment.TickCount64;
            bool supports=ComboFixWire.ClientSupported(net,now);
            bool own=false,noBonus=false;int stacks=0;
            if(supports&&attack!=null)
            {
                var hero=LocalHero();var source=attack.source;
                own=hero!=null&&source!=null&&source.HashlinkPointer==hero.HashlinkPointer;
                if(own){noBonus=attack.hasTag(R.NoPerkBonusTag);stacks=hero.countAffect(R.ComboAffect);}
            }
            var v=R.ClientHint(true,true,supports,__result,own,noBonus,stacks,_perStackKnown,_perStack,out var factor);
            switch(v)
            {
                case R.HintVerdict.Scaled:
                {
                    long n=++_hintsScaled;double before=__result;__result*=factor;
                    if(R.LogOccurrence(n))Info("Own combo sent with a hit (#"+n+"): stacks="+stacks+" factor="+R.Num(factor)+" intent "+R.Num(before)+" -> "+R.Num(__result));
                    break;
                }
                case R.HintVerdict.NoStacks:_hintsNoStacks++;break;
                case R.HintVerdict.Unsupported:_hintsUnsupported++;break;
                case R.HintVerdict.PerStackUnknown:
                    _hintsKUnknown++;
                    if(!_warnedClientK){_warnedClientK=true;Warn("own combo stacks present but the per-stack value was never shown by the game; hint left unscaled");}
                    break;
            }
            Ok();
        }
        catch(Exception e){Fault(e);}
    }

    // Frame tick (game thread, after ModEntry.OnFrameUpdate): the wire and the stats line.
    static void AfterFrame()
    {
        if(!_installed)return;
        try
        {
            long now=Environment.TickCount64;
            if(PartBOn&&!Breaker.Tripped)ComboFixWire.Tick(now);
            Stats(now);
        }
        catch(Exception e){Fault(e);}
    }
    static void Stats(long now)
    {
        if(!R.StatsDue(now,_lastStatsAt,true))return;
        if(_lastStatsAt==long.MinValue&&_replaySkips+_bossSkips+_kingSkips+_directPassed+_kSeen+_hintsScaled+_hostRemoved==0)return;
        WriteChangedStats(now);
    }
    static void WriteChangedStats(long now)
    {
        // A quiet minute leaves the timer due. Do not format again until a value changes.
        long faults=Breaker.Faults;
        bool off=Breaker.Tripped;
        var state=(_replaySkips,_bossSkips,_kingSkips,_directPassed,_kSeen,_perStackKnown?_perStack:(double?)null,
            _hintsScaled,_hintsNoStacks,_hintsUnsupported,_hostRemoved,_hostNoStacks,_hostKUnknown+_hintsKUnknown,faults,off);
        if(state==_lastStatsState)return;
        _lastStatsState=state;
        string line="replaySkipped="+_replaySkips+" bossSkipped="+_bossSkips+" kingSkipped="+_kingSkips+" ownDirectHits="+_directPassed+
            " perStackSeen="+_kSeen+(_perStackKnown?"(k="+R.Num(_perStack)+")":"")+" hintsScaled="+_hintsScaled+" hintsNoStacks="+_hintsNoStacks+
            " hintsUnsupported="+_hintsUnsupported+" hostTermRemoved="+_hostRemoved+" hostNoStacks="+_hostNoStacks+
            " unknownK="+(_hostKUnknown+_hintsKUnknown)+" faults="+faults+(off?" OFF":"");
        if(string.Equals(line,_lastStats,StringComparison.Ordinal))return;
        _lastStats=line;_lastStatsAt=now;
        Info("stats "+line);
    }

    // ================= DCCM hook bodies (called from the DynamicMethod handlers; never throw) =================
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

    // Part B, host: the replayed partner hit is computed without the local hero's own combo term.
    static double AdjustPerks(double result,HeroAttackSource self,Entity target)
    {
        if(_replayDepth<=0||Breaker.Tripped||!PartBOn)return result;
        try
        {
            var frames=_frames;
            if(frames==null||frames.Count==0)return result;
            var frame=frames[frames.Count-1];
            bool same=target!=null&&frame.Mob!=IntPtr.Zero&&target.HashlinkPointer==frame.Mob;
            Hero hero=null;bool local=false;int stacks=0;
            if(!frame.Done&&same)
            {
                hero=LocalHero();var parent=self?.parent;
                local=hero!=null&&parent!=null&&parent.HashlinkPointer==hero.HashlinkPointer;
                if(local)stacks=hero.countAffect(R.ComboAffect);
            }
            var v=R.HostPerks(true,true,frame.Done,same,local,result,stacks,_perStackKnown,_perStack,out var adjusted);
            if(R.ConsumesFrame(v))frame.Done=true;
            switch(v)
            {
                case R.HostVerdict.Removed:
                {
                    long n=++_hostRemoved;
                    if(R.LogOccurrence(n))Info("Own combo kept out of a replayed partner hit (#"+n+"): stacks="+stacks+" perks "+R.Num(result)+" -> "+R.Num(adjusted));
                    break;
                }
                case R.HostVerdict.NoStacks:_hostNoStacks++;break;
                case R.HostVerdict.PerStackUnknown:
                    _hostKUnknown++;
                    if(!_warnedHostK){_warnedHostK=true;Warn("own combo stacks present during a replayed partner hit but the per-stack value was never shown by the game; left as is");}
                    break;
            }
            Ok();
            return adjusted;
        }
        catch(Exception e){Fault(e);return result;}
    }

    // Part B: k from the game's own HUD call ComboCount.setValue(n, 1 + k*n) (Mob.hx:2687-2688).
    static void ObserveComboSetValue(int v,double mult)
    {
        if(Breaker.Tripped)return;
        try
        {
            if(R.TryPerStack(v,mult,out var k))
            {
                bool first=!_perStackKnown||Math.Abs(k-_perStack)>1e-12;
                _perStack=k;_perStackKnown=true;long n=++_kSeen;
                if(first&&n<=64)Info("Combo per-stack value from the game: k="+R.Num(k)+" (stacks="+v+", multiplier="+R.Num(mult)+")");
            }
            Ok();
        }
        catch(Exception e){Fault(e);}
    }

    // Read by the unit probe (part-state) and the logs; no game object.
    public static string Status()=>"installed="+(_installed?1:0)+";partB="+(PartBOn?1:0)+";tripped="+(Breaker.Tripped?1:0)+";proxy="+ProxyPath+
        ";k="+(_perStackKnown?R.Num(_perStack):"")+";replaySkipped="+_replaySkips+";bossSkipped="+_bossSkips+";kingSkipped="+_kingSkips+
        ";ownDirectHits="+_directPassed+";hintsScaled="+_hintsScaled+";hintsNoStacks="+_hintsNoStacks+";hintsUnsupported="+_hintsUnsupported+
        ";hostTermRemoved="+_hostRemoved+";hostNoStacks="+_hostNoStacks+";faults="+Breaker.Faults+";"+ComboFixWire.Status(Environment.TickCount64);
}
