using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Threading;
using dc.en;
using dc.en.mob;
using dc.tool.atk;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using File=System.IO.File;
using Path=System.IO.Path;using TwinCells.Platform;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

// CoopDeathSoundFix (Alpha2 unit U7, PLAN-ALPHA2.md issue 1): the client hears the enemy death sound for deaths the host
// confirms over the network, and never twice for its own killing blow.
//
// Root cause (verified): the generic death sound enm_zmb_die is played only by Mob.playDamageSounds (f@1075) when it runs
// with life <= 0, and its only caller is the end of Mob.onDamage (f@1072 op1302). The client never runs a native lethal hit
// to completion: the base mod (0.5.1, release DLL 378BE6B0) applies every host-confirmed death as "mob.life=0; mob.onDie()"
// inside MobsSynchronization.RunWithAuthoritativeClientMobDie (six callers in the release IL), so onDamage - and the
// sound - never runs. Only the client's own lethal hit plays it (inside its local onDamage, before the base mod suppresses
// that onDie and later applies the host's confirmation).
//
// The part (client only in effect; installed on both roles, inert on the host):
// 1. An observe-only DCCM hook on Mob.playDamageSounds (f@1075) and on its single override AxeStatue.playDamageSounds
//    (f@19523): whenever it runs with life <= 0, remember (native pointer, base level identity token, time).
// 2. A Harmony prefix + finalizer on the base mod's private RunWithAuthoritativeClientMobDie(Mob, Action) that push and pop
//    the mob on a [ThreadStatic] scope stack.
// 3. A Harmony prefix (Priority.Last, with __runOriginal; never skips) on the base mod's private Hook_Mob_onDie(orig, self)
//    that calls the native self.playDamageSounds(null) - before the native onDie, exactly where vanilla plays it - only
//    when DeathSoundRules.Decide says Play: the original body will run (no earlier prefix skipped it), self is the mob of
//    the innermost authoritative death on this thread, the peer is a client, the base authoritative depth is > 0, the mob
//    is not destroyed, onDieDone is not set, life <= 0, it is not a boss, not culled, CoopSyncFixes' SnapshotApplyDepth is
//    0 (read by reflection), no die sound ran for it within 2 s, no CoopShrineDeathFix retirement receipt names it, and the
//    base death ledger does not already mark it dead (the base hook would then return before the native onDie).
//    A deferred death that completes once the mob is awake in the client's room is audible (the client sees it die).
// Every patch body runs in try/catch behind a fault gate (8 consecutive / 64 total faults switch the part off for the
// session); the kill switch COOP_DEATH_SOUND_DISABLE=1 installs nothing. Logs are rate-limited (DeathSoundRules.LogLimiter).
// Pins: the base mod DLL, hlboot, HarmonyX and HaxeProxy files; the IL (length + SHA-256) of every base-mod method patched
// or called; the GameProxy members symbolically (DeathSoundProxyPin).
public static class DeathSoundPatch
{
    public const string Owner="CoopDeathSoundFix.NetworkDeathSound.20261112";
    // M1 PIN (migration design 2.1 row 25): the base-release pin 378BE6B0 is deleted (TwinCells.dll is the base now).
    // M1 PIN: the hlboot pin A37869A3 is deleted (src/Startup/EnvironmentPins.cs checks hlboot once, at start-up).
    // M1 PIN (D-M1-08): the 0Harmony pin 70E76478 is EnvironmentPins.Harmony70E76478; Bind asks EnvironmentPins.FileMatches("0Harmony.dll").
    // M1 PIN: the HaxeProxy pin 0DF96973 is deleted (a generator file that src/Startup/EnvironmentPins.cs pins at start-up).
    // M1 NAME (D-M1-05): the type-name consts MobsType, BossType, SessionType and LedgerType are deleted; Bind names the four
    // legacy types with typeof (the old-name literals may not stay in a part, G6).
    //
    //
    // M1 PIN (migration design 2.1 row 25, port review 5.4): the IL pin table IlPins (8 bodies, each patched or called; IL length and
    // SHA-256 for GetILAsByteArray, which G6 forbids) is deleted with its check in Bind: they are TwinCells.dll's own legacy bodies (G-IL).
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
    const BindingFlags S=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.DeclaredOnly;
    const BindingFlags I=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.DeclaredOnly;

    static readonly object Gate=new();        // install transaction
    static readonly object StateGate=new();   // fault gate and log limiter (game thread in practice)
    static volatile bool Published,Tripped,Patched;
    public static bool ReadyToRun=>Published;
    public static bool Disabled{get;private set;}
    public static bool SwitchedOffAfterFaults=>Tripped;
    public static string InitializationError{get;private set;}
    public static bool SnapshotFenceBound{get;private set;}
    public static bool ShrineReceiptsBound{get;private set;}
    public static string ProxyFingerprint{get;private set;}

    // ---- statistics (read by the unit probe; never by the part's own decision) ----
    static readonly long[] Verdicts=new long[DeathSoundRules.VerdictCount];
    static long observed,played,playSkippedNoAudio,faults;
    public static long ObservedDieSounds=>Interlocked.Read(ref observed);
    public static long PlayedSounds=>Interlocked.Read(ref played);
    public static long PlaySkippedNoAudio=>Interlocked.Read(ref playSkippedNoAudio);
    public static long Faults=>Interlocked.Read(ref faults);
    public static long VerdictTotal(int verdict)=>verdict>=0&&verdict<Verdicts.Length?Interlocked.Read(ref Verdicts[verdict]):0;
    public static string Stats()=>string.Join(" ",Enum.GetValues(typeof(DeathSoundRules.Verdict)).Cast<DeathSoundRules.Verdict>()
        .Where(DeathSoundRules.Counted).Select(v=>v+"="+VerdictTotal((int)v)))+" observed="+ObservedDieSounds+" noAudio="+PlaySkippedNoAudio+" faults="+Faults;

    // ---- bound members ----
    static MethodInfo RunWithAuthority,DeathHook;
    delegate bool SyncIdReader(Mob mob,out int syncId);
    delegate bool TokenReader(out int token);
    static SyncIdReader TryGetSyncId;
    static TokenReader TryGetToken;
    static Func<NetNode> NetRef;
    static Func<NetNode,bool> IsClientNet;
    static Func<Mob,bool> IsBoss;
    static Func<int> ReadAuthoritativeDepth;
    static Func<object> ReadSync;
    static Func<int,int,bool> LedgerIsDead;
    static Func<int> ReadSnapshotDepth;          // null: CoopSyncFixes absent (no snapshot path exists)
    static FieldInfo ShrineReceipts,ShrineReplicaPointer;   // null: CoopShrineDeathFix absent (no retirement path exists)
    static Harmony HarmonyInstance;

    static readonly DeathSoundRules.RecentSounds Recent=new DeathSoundRules.RecentSounds();
    static readonly object RecentGate=new();
    static readonly FaultGate FaultState=new("DeathSoundPatch.FaultState",FaultPolicies.Standard);// M1 GATE (migration design 1.5): DeathSoundRules.FaultGate -> TwinCells.Platform.FaultGate (Standard 8/64)
    static readonly DeathSoundRules.LogLimiter Logs=new DeathSoundRules.LogLimiter();
    [ThreadStatic] static DeathSoundRules.ScopeStack Scopes;

    // M1 PIN: the Hash helper (CoopPackRuntime.PackPins.Sha256) is deleted with the pins it served.
    static double Now()=>Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency;

    public static void Install()
    {
        lock(Gate)
        {
            if(Published)return;
            if(InitializationError!=null)throw new InvalidOperationException("Earlier death sound initialization failed: "+InitializationError);
            try
            {
                Disabled=DeathSoundRules.SwitchOn(Environment.GetEnvironmentVariable(DeathSoundRules.KillSwitch));
                if(!Disabled)
                {
                    Bind();
                    PatchManaged();
                    HookNative();
                }
                Published=true;
            }
            catch(Exception error)
            {
                Published=false;InitializationError=error.GetBaseException().Message;
                try{UnhookNative();}catch(Exception rollback){InitializationError+="; native rollback: "+rollback.Message;}
                try{UnpatchManaged();}catch(Exception rollback){InitializationError+="; rollback: "+rollback.Message;}
                throw;
            }
        }
    }

    // Reflection and pins only (no patch, no hook, no game state): also run offline by Test-Offline.ps1.
    public static void Bind()
    {
        // M1 PIN (migration design 2.1 row 25, port review 5.4): the base-release check (version 0.5.1.0 and SHA-256 378BE6B0 of
        // typeof(ModEntry).Assembly, which is TwinCells.dll now) and the hlboot.dat check (A37869A3, checked once at start-up by
        // src/Startup/EnvironmentPins.cs) and their throws are deleted; the local baseAssembly went with them (its lookups are typeof).
        //
        //
        if(!TwinCells.Startup.EnvironmentPins.FileMatches("0Harmony.dll"))throw new InvalidOperationException("Pinned HarmonyX 2.16.1 file changed");// M1 PIN (D-M1-08): the same file, polarity and throw
        // M1 PIN: the HaxeProxy file check (0DF96973, a generator file that the start-up gate pins) and its throw are deleted.
        // M1 PIN (migration design 2.1 row 25): the IL pin loop over IlPins ("Pinned base method not unique", "Pinned release IL changed";
        // GetILAsByteArray, which G6 forbids) is deleted with the table.
        //
        //
        //
        //
        //
        //
        //
        var mobs=typeof(MS);// M1 NAME (D-M1-05): the type-name lookup becomes typeof
        RunWithAuthority=Method(mobs,"RunWithAuthoritativeClientMobDie",typeof(void),typeof(Mob),typeof(Action));
        Parameters(RunWithAuthority,"mob","action");
        DeathHook=mobs.GetMethod("Hook_Mob_onDie",S);
        if(DeathHook==null||DeathHook.ReturnType!=typeof(void))throw new InvalidOperationException("Pinned death hook signature changed");
        var hookParams=DeathHook.GetParameters();
        if(hookParams.Length!=2||hookParams[0].ParameterType.FullName!="dc.en.Hook_Mob+orig_onDie"||hookParams[1].ParameterType!=typeof(Mob))
            throw new InvalidOperationException("Pinned death hook signature changed");
        Parameters(DeathHook,"orig","self");
        TryGetSyncId=(SyncIdReader)Delegate.CreateDelegate(typeof(SyncIdReader),Method(mobs,"TryGetMobSyncId",typeof(bool),typeof(Mob),typeof(int).MakeByRefType()));
        TryGetToken=(TokenReader)Delegate.CreateDelegate(typeof(TokenReader),Method(mobs,"TryGetCurrentLevelIdentityToken",typeof(bool),typeof(int).MakeByRefType()));
        IsClientNet=(Func<NetNode,bool>)Delegate.CreateDelegate(typeof(Func<NetNode,bool>),Method(mobs,"IsClient",typeof(bool),typeof(NetNode)));
        IsBoss=(Func<Mob,bool>)Delegate.CreateDelegate(typeof(Func<Mob,bool>),Method(typeof(DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers),"IsBossMob",typeof(bool),typeof(Mob)));// M1 NAME
        NetRef=(Func<NetNode>)Delegate.CreateDelegate(typeof(Func<NetNode>),Method(typeof(LobbySession),"get_NetRef",typeof(NetNode)));// M1 NAME
        ReadAuthoritativeDepth=StaticReader<int>(StaticField(mobs,"authoritativeClientMobDieDepth",typeof(int),false));
        ReadSync=StaticReader<object>(StaticField(mobs,"Sync",typeof(object),true));
        var ledgerField=StaticField(mobs,"s_clientMobLifecycle",typeof(DeadCellsMultiplayerMod.PortableCore.MobLifecycleLedger),true);// M1 NAME
        var isDead=ledgerField.FieldType.GetMethod("IsDead",I,null,new[]{typeof(int),typeof(int)},null);
        if(isDead?.ReturnType!=typeof(bool))throw new InvalidOperationException("Pinned death ledger ABI changed");
        LedgerIsDead=LedgerReader(ledgerField,isDead);
        // Companions in the same installation: parts 19 and 16 of this assembly, each only while its module is present (migration design 2.3 X1).
        var csf=ModuleHost.Present(ModuleId.SyncFixes)?typeof(global::CoopSyncFixes):null;// M1 FIND (migration design 2.3 X1, B10b): Companion's PackParts.FindType(part, type), typed + Present
        ReadSnapshotDepth=null;SnapshotFenceBound=false;
        if(csf!=null)
        {
            var depth=csf.GetField("SnapshotApplyDepth",S);
            if(depth==null||depth.FieldType!=typeof(int)||!depth.IsDefined(typeof(ThreadStaticAttribute),false))
                throw new InvalidOperationException("CoopSyncFixes snapshot fence field changed (SnapshotApplyDepth)");
            ReadSnapshotDepth=()=>global::CoopSyncFixes.SnapshotApplyDepth;SnapshotFenceBound=true;// M1 REFL (migration design 2.3 I8, B10b): the [ThreadStatic] depth read typed (the reading thread's value, as StaticReader's emitted ldsfld); SRC's checked lookup above stays
        }
        var shrine=ModuleHost.Present(ModuleId.ShrineDeath)?typeof(ShrineLateDeathPatch):null;// M1 FIND (migration design 2.3 X1): Companion's PackParts.FindType(part, type), typed + Present
        ShrineReceipts=ShrineReplicaPointer=null;ShrineReceiptsBound=false;
        if(shrine!=null)
        {
            var receipt=shrine.GetNestedType("Receipt",BindingFlags.NonPublic|BindingFlags.Public)??throw new InvalidOperationException("CoopShrineDeathFix receipt type changed");
            var list=shrine.GetField("Receipts",S);
            if(list==null||!list.IsInitOnly||list.FieldType!=typeof(List<>).MakeGenericType(receipt))throw new InvalidOperationException("CoopShrineDeathFix receipt list changed");
            var replica=receipt.GetField("ReplicaPointer",I);
            if(replica==null||replica.FieldType!=typeof(IntPtr))throw new InvalidOperationException("CoopShrineDeathFix receipt replica pointer changed");
            ShrineReceipts=list;ShrineReplicaPointer=replica;ShrineReceiptsBound=true;
        }
        // M1 PROXYV (migration design 1.7) + D-M1-12: the per-part GameProxy verifier DeathSoundProxyPin (its symbolic pin, the throw
        // "Unsupported GameProxy members") is deleted with DeathSoundProxyPin.cs: one GameProxy verifier for TwinCells (G8); the ready
        // line's proxy= prints the constant core.
        ProxyFingerprint="core";// M1 PROXYV + D-M1-12
    }

    static MethodInfo Method(Type type,string name,Type result,params Type[] args)
    {
        var m=type.GetMethod(name,S,null,args,null);
        if(m==null||m.ReturnType!=result)throw new InvalidOperationException("Pinned method signature changed: "+type.Name+"."+name);
        return m;
    }
    static void Parameters(MethodInfo m,params string[] names)
    {
        var p=m.GetParameters();
        if(p.Length!=names.Length||!p.Select(x=>x.Name).SequenceEqual(names))throw new InvalidOperationException("Pinned parameter names changed: "+m.Name);
    }
    static FieldInfo StaticField(Type type,string name,Type fieldType,bool readOnly)
    {
        var f=type.GetField(name,S);
        if(f==null||f.FieldType!=fieldType||f.IsInitOnly!=readOnly)throw new InvalidOperationException("Pinned field changed: "+type.Name+"."+name);
        return f;
    }
    // A static field read compiled once (works for [ThreadStatic] fields: the reading thread's value).
    static Func<T> StaticReader<T>(FieldInfo f)
    {
        if(!f.IsStatic||f.FieldType!=typeof(T))throw new InvalidOperationException("Static field type changed: "+f.Name);
        var dm=new DynamicMethod("DeathSound_Read_"+f.Name,typeof(T),Type.EmptyTypes,typeof(DeathSoundPatch).Module,true);
        var il=dm.GetILGenerator();il.Emit(OpCodes.Ldsfld,f);il.Emit(OpCodes.Ret);
        return (Func<T>)dm.CreateDelegate(typeof(Func<T>));
    }
    // (generation, id) => s_clientMobLifecycle.IsDead(generation, id); the caller holds the base Sync lock as the base does.
    static Func<int,int,bool> LedgerReader(FieldInfo ledger,MethodInfo isDead)
    {
        var dm=new DynamicMethod("DeathSound_LedgerIsDead",typeof(bool),new[]{typeof(int),typeof(int)},typeof(DeathSoundPatch).Module,true);
        var il=dm.GetILGenerator();il.Emit(OpCodes.Ldsfld,ledger);il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Callvirt,isDead);il.Emit(OpCodes.Ret);
        return (Func<int,int,bool>)dm.CreateDelegate(typeof(Func<int,int,bool>));
    }
    // M1 FIND (migration design 2.3 X1; port review 5.5, R25-1): Companion, the AppDomain scan for CoopPackRuntime.PackParts
    // (then its FindType(part, type)) with a fallback scan by type name, is deleted: inside TwinCells.dll the fallback would bind parts 19 and
    // 16 whatever their state. Bind's two call sites take Present(id) ? typeof(T) : null (CoopSyncFixes typed in B10b, part 16 in B9b).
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
    //

    public static void PatchManaged()
    {
        if(Patched)return;
        HarmonyInstance=new Harmony(Owner);
        HookHub.Patch(ModuleId.DeathSound,HarmonyInstance,HookHub.Method(typeof(MS),nameof(MS.RunWithAuthoritativeClientMobDie),typeof(Mob),typeof(Action)),// M1 TARGET + HOOK (migration design 1.4): the designator of RunWithAuthority (Bind's checked lookup stays)
            prefix:HookHub.Prefix(typeof(DeathSoundPatch),nameof(EnterAuthoritativeDeath)),
            finalizer:HookHub.Finalizer(typeof(DeathSoundPatch),nameof(LeaveAuthoritativeDeath)));
        Patched=true;
        HookHub.Patch(ModuleId.DeathSound,HarmonyInstance,HookHub.Method(typeof(MS),nameof(MS.Hook_Mob_onDie)),// M1 TARGET + HOOK: the designator of DeathHook (Bind's checked lookup stays)
            prefix:HookHub.Prefix(typeof(DeathSoundPatch),nameof(BeforeDeathHook),Priority.Last));
        int Ours(IEnumerable<Patch> ps)=>ps.Count(p=>p.owner==Owner);
        var a=Harmony.GetPatchInfo(RunWithAuthority);var b=Harmony.GetPatchInfo(DeathHook);
        if(a==null||Ours(a.Prefixes)!=1||Ours(a.Finalizers)!=1||Ours(a.Postfixes)!=0||Ours(a.Transpilers)!=0||
           b==null||Ours(b.Prefixes)!=1||Ours(b.Finalizers)!=0||Ours(b.Postfixes)!=0||Ours(b.Transpilers)!=0)
            throw new InvalidOperationException("Death sound patches were not installed exactly once");
    }
    public static void UnpatchManaged()
    {
        if(HarmonyInstance==null)return;
        if(RunWithAuthority!=null)HookHub.Unpatch(ModuleId.DeathSound,HarmonyInstance,RunWithAuthority,HarmonyPatchType.All,Owner);// M1 HOOK
        if(DeathHook!=null)HookHub.Unpatch(ModuleId.DeathSound,HarmonyInstance,DeathHook,HarmonyPatchType.All,Owner);
        Patched=false;
    }
    // DCCM hooks on f@1075 (Mob.playDamageSounds) and f@19523 (AxeStatue.playDamageSounds). The generated hook delegates
    // live in GameProxy, which is compiled against System.Private.CoreLib; the pack's reference set (PSHOME ref facades)
    // cannot name them at compile time, so each handler is emitted against the event's own delegate type, as
    // CoopShrineDeathFix and the QA probes do: ObserveDieSound(self); orig.Invoke(self, a). No other instruction.
    static readonly List<(EventInfo Event,Delegate Handler)> NativeHooks=new List<(EventInfo,Delegate)>();
    static void HookNative()
    {
        HookEvent(typeof(dc.en.Hook_Mob));HookEvent(typeof(dc.en.mob.Hook_AxeStatue));// M1 NAME (gap G-B9-2): SRC's loop over the two hook type NAMES, in its order, as two calls with typeof (a hook type may not stand in an array)
    }
    static void HookEvent(Type owner)// M1 (D-M1-23 b): SRC's loop body for one hook type, a part method helper whose two call sites pass typeof
    {
        var ev=HookHub.Event(owner,"playDamageSounds");var handler=ObserverAdapter(ev.EventHandlerType);// M1 TARGET: the event designator; it throws itself for a missing event (SRC's ?? throw goes)
        HookHub.AddEvent(ModuleId.DeathSound,ev,handler,HookHub.Method(typeof(DeathSoundPatch),owner==typeof(dc.en.Hook_Mob)?nameof(ObserveMobDieSound):nameof(ObserveAxeStatueDieSound)));// M1 HOOK (migration design 1.4 item 6): the adapter calls its event's own probe first (addevent-probe rows)
        NativeHooks.Add((ev,handler));
    }
    static void UnhookNative()
    {
        Exception failure=null;
        for(int i=NativeHooks.Count-1;i>=0;i--){try{HookHub.Remove(ModuleId.DeathSound,NativeHooks[i].Event,NativeHooks[i].Handler);}catch(Exception e){failure??=e;}}// M1 HOOK
        NativeHooks.Clear();
        if(failure!=null)throw failure;
    }
    internal static Delegate ObserverAdapter(Type handlerType)
    {
        var invoke=handlerType.GetMethod("Invoke");
        var types=invoke?.GetParameters().Select(p=>p.ParameterType).ToArray();
        if(invoke?.ReturnType!=typeof(void)||types==null||types.Length!=3||!typeof(Mob).IsAssignableFrom(types[1])||types[2]!=typeof(AttackData))
            throw new InvalidOperationException("Native hook delegate shape changed: "+handlerType.FullName);
        var orig=types[0].GetMethod("Invoke");
        if(orig?.ReturnType!=typeof(void)||!orig.GetParameters().Select(p=>p.ParameterType).SequenceEqual(new[]{types[1],types[2]}))
            throw new InvalidOperationException("Native original delegate shape changed: "+types[0].FullName);
        var dm=new DynamicMethod("DeathSound_Observe_"+types[1].Name,typeof(void),types,typeof(DeathSoundPatch).Module,true);
        var il=dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Call,typeof(DeathSoundPatch).GetMethod(types[1]==typeof(AxeStatue)?nameof(ObserveAxeStatueDieSound):nameof(ObserveMobDieSound),BindingFlags.NonPublic|BindingFlags.Static));// M1 (D-M1-03): the event's own probe
        il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Ldarg_2);il.Emit(OpCodes.Callvirt,orig);il.Emit(OpCodes.Ret);
        return dm.CreateDelegate(handlerType);
    }
    static void ObserveMobDieSound(Mob self)=>ObserveDieSound(self);static void ObserveAxeStatueDieSound(Mob self)=>ObserveDieSound(self);// M1 (D-M1-03): one counted probe per native event (a probe serves one event), each forwarding to ObserveDieSound unchanged
    // ---- 1. observe every die sound (life <= 0); never throws, so orig always runs exactly once ----
    static void ObserveDieSound(Mob self)
    {
        if(!Published||Tripped||self==null)return;
        try
        {
            if(!IsClientNet(NetRef()))return;
            if(self.life>0)return;
            int token=TryGetToken(out var t)?t:0;
            lock(RecentGate)Recent.Remember(self.HashlinkPointer,token,Now());
            Interlocked.Increment(ref observed);
            lock(StateGate)FaultState.Ok();
        }
        catch(Exception error){Fault("observe",error);}
    }

    // ---- 2. the authoritative death scope ----
    static void EnterAuthoritativeDeath(Mob mob,out bool __state)
    {
        __state=false;
        if(!Published||Tripped||mob==null)return;
        try
        {
            (Scopes??=new DeathSoundRules.ScopeStack()).Push(mob.HashlinkPointer);
            __state=true;
        }
        catch(Exception error){Fault("scope",error);}
    }
    static Exception LeaveAuthoritativeDeath(bool __state,Exception __exception)
    {
        if(__state)try{Scopes?.Pop();}catch{}
        return __exception;   // never replaces or swallows the original's exception
    }

    // ---- 3. the death hook: play once, before the native onDie ----
    struct LiveFacts:DeathSoundRules.IFacts
    {
        public Mob Self;public IntPtr Pointer;public int SyncId;
        public bool IsClient()=>IsClientNet(NetRef());
        public int AuthoritativeDepth()=>ReadAuthoritativeDepth();   // same thread that raised it (the game thread)
        public bool Destroyed()=>Self.destroyed;
        public bool OnDieDone()=>Self.onDieDone;
        public int Life()=>Self.life;
        public bool IsBoss()=>DeathSoundPatch.IsBoss(Self);
        public bool OutOfGame()=>Self.isOutOfGame;
        public bool OnScreen()=>Self.isOnScreen;
        public int SnapshotDepth()=>ReadSnapshotDepth==null?0:ReadSnapshotDepth();
        public bool RecentSound(){int token=TryGetToken(out var t)?t:0;lock(RecentGate)return Recent.Recent(Pointer,token,Now());}
        public bool ShrineReceipt()=>ShrineNames(Pointer);
        public bool LedgerDead()
        {
            // The base hook's own test (DeathHooks.cs:37-46, IL:134435-134458): sync id and identity token, then the ledger under Sync.
            if(!TryGetSyncId(Self,out var id))return false;
            SyncId=id;
            if(!TryGetToken(out var generation))return false;
            lock(ReadSync())return LedgerIsDead(generation,id);
        }
    }
    static void BeforeDeathHook(Mob self,bool __runOriginal)
    {
        if(!Published||Tripped||self==null)return;
        try
        {
            // Routine deaths (host deaths, suppressed local client deaths, a skipped original) never touch the mob here.
            var scopes=Scopes;bool top=false;IntPtr pointer=IntPtr.Zero;
            if(__runOriginal&&scopes!=null&&scopes.Depth>0){pointer=self.HashlinkPointer;top=scopes.IsTop(pointer);}
            var facts=new LiveFacts{Self=self,Pointer=pointer,SyncId=-1};
            var verdict=DeathSoundRules.Decide(ref facts,__runOriginal,top);
            if(DeathSoundRules.Counted(verdict))Interlocked.Increment(ref Verdicts[(int)verdict]);
            if(verdict==DeathSoundRules.Verdict.Play)Play(self,pointer,facts.SyncId);
            lock(StateGate)FaultState.Ok();
            if(DeathSoundRules.Counted(verdict))Summarize();
        }
        catch(Exception error){Fault("death",error);}
    }
    static void Play(Mob self,IntPtr pointer,int syncId)
    {
        // playDamageSounds' die branch (f@1075 ops 0-33) reads _level.lAudio without a fallback: never call it without both.
        var level=self._level;
        if(level==null||level.lAudio==null){Interlocked.Increment(ref playSkippedNoAudio);return;}
        self.playDamageSounds(null);   // virtual: AxeStatue's override plays its own die sound; AttackData is not read when life <= 0
        int token=TryGetToken(out var t)?t:0;
        lock(RecentGate)Recent.Remember(pointer,token,Now());
        Interlocked.Increment(ref played);
        bool detail;lock(StateGate)detail=Logs.Detail();
        if(detail)try{Serilog.Log.Information("[CoopDeathSoundFix] Played network death sound syncId={SyncId} type={Type}",syncId,self.GetType().Name);}catch{}
    }
    static bool ShrineNames(IntPtr pointer)
    {
        if(ShrineReceipts==null)return false;
        lock(ReadSync())   // CoopShrineDeathFix reads and writes its receipts only under the base Sync lock
        {
            if(ShrineLateDeathPatch.Receipts is not IList list)return false;// M1 REFL (migration design 2.3 X1; gap G-B9-1): part 16's receipt list read typed (parity-sigmap.tsv REFL binding of ShrineReceipts)
            foreach(var receipt in list)if(receipt!=null&&((ShrineLateDeathPatch.Receipt)receipt).ReplicaPointer==pointer)return true;// M1 REFL (binding of ShrineReplicaPointer)
        }
        return false;
    }
    static void Summarize()
    {
        long signature=0;for(int i=0;i<Verdicts.Length;i++)signature+=Interlocked.Read(ref Verdicts[i]);
        bool write;lock(StateGate)write=Logs.Summary(Now(),signature);
        if(write)try{Serilog.Log.Information("[CoopDeathSoundFix] Network death sounds: {Stats}",Stats());}catch{}
    }
    static void Fault(string where,Exception error)
    {
        long n=Interlocked.Increment(ref faults);bool tripped;
        lock(StateGate)tripped=FaultState.Fail();
        if(tripped&&!Tripped)
        {
            Tripped=true;
            try{Serilog.Log.Warning("[CoopDeathSoundFix] Death sound switched off for this session after {Faults} faults; last at {Where}: {Error}",n,where,error.GetBaseException().Message);}catch{}
        }
        else if(n==1)try{Serilog.Log.Warning("[CoopDeathSoundFix] Death sound skipped at {Where}: {Error}",where,error.GetBaseException().Message);}catch{}
    }
}
