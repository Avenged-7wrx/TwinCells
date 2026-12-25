using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using dc.en.inter;
using dc.en.inter.elevator;
using dc.pr;
using TwinCells.Diagnostics;
using TwinCells.Network;
using TwinCells.Platform;using IS=DeadCellsMultiplayerMod.Interaction.InteractionSync;
public sealed partial class CoopSyncFixes
{
    // First supported variant: ordinary SimpleElevator. MultiFloor/Purple elevators have
    // additional native state and activation semantics and deliberately keep their base path.
    static readonly List<Delegate> ElevatorNativeHooks=new();
    static long ElevatorRiderCorrections,ElevatorAppliedStates,ElevatorRejectedStates;
    static long ElevatorCallbackFailures;
    static bool ElevatorModuleInitialized;
    static readonly ConditionalWeakTable<Level,ElevatorScan> ElevatorScans=new();
    static long ElevatorEntityScans,ElevatorEntityVisits,ElevatorEntityMutation;
    sealed class ElevatorScan
    {
        // All CurrentSimpleElevators callers only read the returned list.
        internal static readonly List<Elevator> Empty=new();
        public IntPtr Pointer,Entities;public int Build,Length;public long At,Mutation;
        public readonly List<Elevator> Values=new();public readonly List<int> Indices=new();public readonly List<string> Tracks=new();
    }
    // Alpha2 U11 (PLAN-ALPHA2.md issue 4, jerky elevator). (A) RIDE: the client tells the host which SimpleElevator it
    // stands on (optional token +csfelev2); while that report is fresh and the host's own lift moves, the host draws the
    // client's avatar with its feet on the host platform (X stays the client's POS). (B) Client STATE deadband plus a
    // per-STATE error histogram. (C) One log line per ride start/stop (any elevator type, so a playtest names the lift).
    // Switches: COOP_SYNC_DISABLE_ELEVATOR_RIDE=1 (A and C off, no +csfelev2), COOP_SYNC_DISABLE_ELEVATOR_DEADBAND=1 (B off,
    // the histogram stays); COOP_SYNC_DISABLE_ELEVATORS=1 still switches the whole module off. Every RIDE body runs in
    // try/catch behind its own fault gate (CoopSyncFixesElevatorRide.FaultLimit faults switch RIDE off, never STATE/ACT).
    static bool ElevatorDeadbandEnabled,ElevatorRideInitialized,ElevatorRideTripped;
    static int ElevatorRideFaults,ElevatorRideLogUsed;
    static long ElevatorDeadbandSkips,ElevatorRideSent,ElevatorRideAccepted,ElevatorRideRejected,ElevatorRidePinnedFrames,ElevatorRideHeldFrames;
    static long ElevatorRideLogWindow,ElevatorRideLogSuppressed;
    // Host diagnostics (silent counters, read by the QA probe): the age of the partner's last RIDE report at the latest
    // presentation frame (-1 while none is on) and the largest such age on a pinned frame.
    static long ElevatorRideReportAgeMs=-1,ElevatorRideMaxReportAgeMs;
    static double ElevatorStateErrorMax,ElevatorStateErrorRideMax;
    static readonly long[] ElevatorStateErrorBuckets=new long[CoopSyncFixesElevatorRide.ErrorBucketCount];
    private delegate bool CsfElevatorIndex(int localId,int remoteId,out int slot);
    static CsfElevatorIndex ElevatorRideClientIndex;
    static Action<int,bool> ElevatorRideHeadDirty;
    static Func<bool> ElevatorRideTransitionActive,ElevatorRideCreationBlocked;
    sealed class ElevatorRideScan {public IntPtr Pointer;public int Build;public long At;public readonly List<Elevator> Values=new();}
    static readonly ConditionalWeakTable<Level,ElevatorRideScan> ElevatorRideScans=new();
    // B59 (docs/protocol-113.md): the guest starts the lift it pressed at once, and the host answers the ACT with its request id in
    // the STATEs of that ride, or with a NACK. Negotiated by +liftreq1, off with COOP_SYNC_DISABLE_ELEVATOR_REQUEST=1. Without it
    // on both sides everything is B08. The rules are in src/Network/LiftPrediction.cs.
    static bool ElevatorRequestInitialized,ElevatorPredictTripped;
    static int ElevatorPredictFaults;
    static LiftPrediction ElevatorSteered;   // between the two halves of one native lift tick
    static void InitializeExperimentalElevators(Harmony harmony)
    {
        if(ElevatorModuleInitialized || Disabled("ELEVATORS"))return;
        if(ModEntry._net?.IsAlive==true)throw new InvalidOperationException("Initialize elevator capability before connecting peers");
        // Validate the frame readers before advertising or installing anything. A missing
        // binding leaves legacy lift handling active, without a failing initializer per tick.
        try
        {
            RuntimeHelpers.RunClassConstructor(typeof(CsfMobLive).TypeHandle);
            RuntimeHelpers.RunClassConstructor(typeof(CsfElevatorConnections).TypeHandle);
            RuntimeHelpers.RunClassConstructor(typeof(CsfElevatorRemote).TypeHandle);
            RuntimeHelpers.RunClassConstructor(typeof(CsfElevatorMod).TypeHandle);
        }
        catch(TypeInitializationException error){ElevatorCallbackError(error);return;}
        ElevatorDeadbandEnabled=!Disabled("ELEVATOR_DEADBAND");
        InitializeElevatorProtocol(harmony);InitializeElevatorSynchronization(harmony);
        InitializeElevatorRide(harmony);
        InitializeElevatorRequests();
    }
    // Every handler is part of the module's own hooks, so this only offers the token, after the last of them.
    static void InitializeElevatorRequests()
    {
        if(ElevatorRequestInitialized || !ElevatorModuleInitialized || Disabled("ELEVATOR_REQUEST"))return;
        ElevatorRequestInitialized=true;
        Extensions113.MarkReady(Extension113.LiftReq1);
    }
    static bool ElevatorPredictReady()=>ElevatorRequestInitialized && !System.Threading.Volatile.Read(ref ElevatorPredictTripped);
    // A guest that trips presses the B08 way from then on. The host keeps answering, and later sessions do not offer the token.
    static void ElevatorPredictFault(Exception error)
    {
        var count=System.Threading.Interlocked.Increment(ref ElevatorPredictFaults);
        try
        {
            if(count<=CoopSyncFixesElevatorRide.FaultLimit)Serilog.Log.Warning(error,"[CoopSyncFixes] Elevator start prediction fault {Count}",count);
            if(CoopSyncFixesElevatorRide.FaultTrips(count) && !ElevatorPredictTripped)
            {
                System.Threading.Volatile.Write(ref ElevatorPredictTripped,true);
                Extensions113.Withdraw(Extension113.LiftReq1);
                Serilog.Log.Error("[CoopSyncFixes] Elevator start prediction switched off after {Count} faults (lifts start on the host's answer)",count);
            }
        }
        catch{ /* Logging must never break the frame. */ }
    }
    private static class CsfLiftLog
    {
        internal static readonly PerfCounters.Counter Predicted=new("predicted"),Refused=new("refused"),TimedOut=new("timeout"),
            Cancelled=new("cancelled"),BackSnaps=new("backSnap"),Accepted=new("accepted"),Nacks=new("nack");
        internal static readonly PerfCounters.Histogram Echo=new("echoMs"),Correction=new("correctPx");
        static CsfLiftLog()=>PerfCounters.Register("LIFT",Predicted,Echo,Correction,Refused,TimedOut,Cancelled,BackSnaps,Accepted,Nacks);
    }
    static void InitializeElevatorSynchronization(Harmony harmony)
    {
        var sync=typeof(IS);// M1 NAME (D-M1-05)
        var tick=HookHub.Explicit(typeof(ModCore.Events.Interfaces.Game.Hero.IOnHeroUpdate),nameof(ModCore.Events.Interfaces.Game.Hero.IOnHeroUpdate.OnHeroUpdate),sync);// M1 TARGET (port review #130): InteractionSync's explicit IOnHeroUpdate.OnHeroUpdate through the interface map (SRC: the one method whose name ends so)
        HookHub.Patch(ModuleId.SyncFixes,harmony,tick,postfix:HookHub.Postfix(typeof(CoopSyncFixes),nameof(TryPumpElevators)));// M1 HOOK (migration design 1.4)
        foreach(var method in new[]{nameof(IS.TryApplyElevatorRemoteActivation),nameof(IS.TryApplyElevatorRemoteState)})// M1 TARGET (D-M1-23 c, accepted superset: an inline array of constants)
            HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(sync,method),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(SkipLegacySimpleElevator)));
        RegisterElevatorNativeHook(typeof(dc.en.inter.Hook_Elevator),nameof(dc.en.inter.Hook_Elevator.fixedUpdate),false);// M1 NAME (as part 30's Subscribe, gap G-B8-4): the hook type passed to the helper is typeof
        RegisterElevatorNativeHook(typeof(dc.en.inter.elevator.Hook_SimpleElevator),nameof(dc.en.inter.elevator.Hook_SimpleElevator.onActivate),true);
        // M1 NAME + TARGET + HOOK (D-M1-03, as parts 25 and 30): SRC's two-name loop over Hook_Level.registerEntity and unregisterEntity is written out, so each event names its own probe (ElevatorEntityRegistered, ElevatorEntityUnregistered: one counter per event)
        {var ev=HookHub.Event(typeof(dc.pr.Hook_Level),nameof(dc.pr.Hook_Level.registerEntity));
            var hook=CreateElevatorMembershipHook(ev.EventHandlerType,true);ElevatorNativeHooks.Add(hook);HookHub.AddEvent(ModuleId.SyncFixes,ev,hook,HookHub.Method(typeof(CoopSyncFixes),nameof(ElevatorEntityRegistered)));}
        {var ev=HookHub.Event(typeof(dc.pr.Hook_Level),nameof(dc.pr.Hook_Level.unregisterEntity));
            var hook=CreateElevatorMembershipHook(ev.EventHandlerType,false);ElevatorNativeHooks.Add(hook);HookHub.AddEvent(ModuleId.SyncFixes,ev,hook,HookHub.Method(typeof(CoopSyncFixes),nameof(ElevatorEntityUnregistered)));}
        ElevatorModuleInitialized=true;
    }
    // RIDE install. SRC pinned every base-mod method it patches or calls by IL length + SHA-256 (M1 B12a, gap G10-B12-3: those
    // pins are deleted, :94-96; G-IL -Scope legacy pins the bodies) and resolves its reflection targets before the first patch;
    // any failure leaves RIDE off (no +csfelev2 advertised, so the partner never sends RIDE) while the rest keeps running.
    static void InitializeElevatorRide(Harmony harmony)
    {
        if(ElevatorRideInitialized || !ElevatorModuleInitialized || Disabled("ELEVATOR_RIDE"))return;
        try
        {
            const BindingFlags any=BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
            var receive=typeof(ModEntry).GetMethod("ReceiveGhostCoords",any,null,Type.EmptyTypes,null);
            var index=typeof(ModEntry).GetMethod("TryGetClientIndex",any,null,new[]{typeof(int),typeof(int),typeof(int).MakeByRefType()},null);
            var dirty=typeof(ModEntry).GetMethod("MarkGhostHeadDirty",any,null,new[]{typeof(int),typeof(bool)},null);
            var reject=typeof(NetNode).GetMethod("RejectIncompatiblePeer",any,null,new[]{typeof(string),typeof(string)},null);
            var hello=typeof(NetNode).GetMethod("BuildHelloLine",any,null,Type.EmptyTypes,null);
            var welcome=typeof(NetNode).GetMethod("BuildWelcomeLine",any,null,Type.EmptyTypes,null);
            var transition=typeof(ModEntry).GetProperty("IsRemoteKingTransitionActive",any);
            var blocked=typeof(ModEntry).GetProperty("IsRemoteKingCreationBlocked",any);
            if(receive==null || receive.IsStatic || receive.ReturnType!=typeof(void) || index==null || !index.IsStatic || index.ReturnType!=typeof(bool) ||
                dirty==null || !dirty.IsStatic || reject==null || reject.IsStatic || reject.ReturnType!=typeof(bool) || hello==null || welcome==null ||
                hello.ReturnType!=typeof(string) || welcome.ReturnType!=typeof(string) || transition?.PropertyType!=typeof(bool) || blocked?.PropertyType!=typeof(bool) ||
                transition.GetMethod?.IsStatic!=true || blocked.GetMethod?.IsStatic!=true)
                throw new InvalidOperationException("pinned ghost/handshake members changed");
            // M1 PIN (port review 6 P2): the IL pin loop over the six RIDE members (CoopSyncFixesElevatorRide.PinMatches of
            // GetILAsByteArray, which G6 forbids) and its throw are deleted; the null and signature checks above stay (the six
            // bodies are TwinCells.dll's legacy code, pinned by G-IL -Scope legacy).
            BindElevatorRideCalls(index,dirty,transition,blocked);
            HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),nameof(NetNode.RejectIncompatiblePeer),typeof(string),typeof(string)),postfix:HookHub.Postfix(typeof(CoopSyncFixes),nameof(ObserveElevatorRideHandshake)));// M1 TARGET + HOOK: reject's member by designator (SRC's checked lookup above stays)
            HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(ModEntry),nameof(ModEntry.ReceiveGhostCoords),typeof(void)),postfix:HookHub.Postfix(typeof(CoopSyncFixes),nameof(AfterReceiveGhostCoords)));// M1 TARGET + HOOK: receive's member (typeof(void): the parameterless overload, SRC Type.EmptyTypes)
            // Advertised last: a peer only ever sends RIDE once this postfix ran, so every path above is already in place.
            foreach(var line in new[]{nameof(NetNode.BuildHelloLine),nameof(NetNode.BuildWelcomeLine)})// M1 TARGET (D-M1-23 c, accepted superset): hello's and welcome's members by name (a D-M1-23 array holds constants only)
                HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),line,typeof(void)),postfix:HookHub.Postfix(typeof(CoopSyncFixes),nameof(AdvertiseElevatorRide),HarmonyLib.Priority.Last));// M1 HOOK
            ElevatorRideInitialized=true;
            Serilog.Log.Information("[CoopSyncFixes] Elevator ride presentation ready: token {Token}, fresh {Fresh} ms, stop hold {Hold}-{HoldMax} ms, deadband {Deadband}",
                CoopSyncFixesElevatorRide.Token,CoopSyncFixesElevatorRide.FreshMs,CoopSyncFixesElevatorRide.StopHoldMs,CoopSyncFixesElevatorRide.StopHoldMaxMs,ElevatorDeadbandEnabled?"on":"off");
        }
        catch(Exception error)
        {
            ElevatorRideInitialized=false;
            try{Serilog.Log.Error("[CoopSyncFixes] Elevator ride presentation not installed: {Reason}",error.GetBaseException().Message);}catch{}
        }
    }
    static void BindElevatorRideCalls(MethodInfo index,MethodInfo dirty,PropertyInfo transition,PropertyInfo blocked)
    {
        // Keep both reflective guards live and preserve Invoke's exception boundary.
        ElevatorRideClientIndex=CsfStubs.Typed<CsfElevatorIndex>(index);
        ElevatorRideHeadDirty=CsfStubs.Typed<Action<int,bool>>(dirty);
        ElevatorRideTransitionActive=CsfStubs.Typed<Func<bool>>(transition.GetMethod);
        ElevatorRideCreationBlocked=CsfStubs.Typed<Func<bool>>(blocked.GetMethod);
    }
    static bool ElevatorRideReady() => ElevatorRideInitialized && ElevatorModuleInitialized && !System.Threading.Volatile.Read(ref ElevatorRideTripped);
    static void ElevatorRideFault(Exception error)
    {
        var count=System.Threading.Interlocked.Increment(ref ElevatorRideFaults);
        try
        {
            if(count<=CoopSyncFixesElevatorRide.FaultLimit)Serilog.Log.Warning(error,"[CoopSyncFixes] Elevator ride presentation fault {Count}",count);
            if(CoopSyncFixesElevatorRide.FaultTrips(count) && !ElevatorRideTripped)
            {
                System.Threading.Volatile.Write(ref ElevatorRideTripped,true);
                var net=ModEntry._net;
                if(net!=null && ElevatorSessions.TryGetValue(net,out var session))
                    foreach(var id in session.Peers.Keys)net.SetPositionLift(id,false);
                Serilog.Log.Error("[CoopSyncFixes] Elevator ride presentation switched off after {Count} faults (STATE/ACT elevator sync unchanged)",count);
            }
        }
        catch{ /* Logging must never break the frame. */ }
    }
    static void LogElevatorRide(string template,params object[] values)
    {
        try
        {
            if(!CoopSyncFixesElevatorRide.LogAllowed(Environment.TickCount64,ref ElevatorRideLogWindow,ref ElevatorRideLogUsed)){ElevatorRideLogSuppressed++;return;}
            var all=new object[values.Length+1];Array.Copy(values,all,values.Length);all[values.Length]=ElevatorRideLogSuppressed;ElevatorRideLogSuppressed=0;
            Serilog.Log.Information(template+" suppressed={Suppressed}",all);
        }
        catch{ /* Logging must never break the frame. */ }
    }
    static bool IsSupportedElevator(Elevator elevator) => elevator!=null && elevator.GetType()==typeof(SimpleElevator);
    static bool SkipLegacySimpleElevator(Elevator elevator) => !ElevatorModuleInitialized || !IsSupportedElevator(elevator) || ModEntry._net==null || !ModEntry._net.IsAlive;
    static void RegisterElevatorNativeHook(Type type,string eventName,bool activation)// M1 NAME (as part 30's Subscribe, gap G-B8-4): the hook type, not its name (both call sites pass typeof; D-M1-23 b)
    {
        var ev=HookHub.Event(type,eventName);// M1 TARGET (D-M1-23 b): the event designator; it throws for a missing event (SRC: GetType(name,true), then a null event failed at EventHandlerType)
        var hook=CreateElevatorNativeHook(ev.EventHandlerType,eventName,activation);
        ElevatorNativeHooks.Add(hook);HookHub.AddEvent(ModuleId.SyncFixes,ev,hook,HookHub.Method(typeof(CoopSyncFixes),activation==true?nameof(TryAllowElevatorActivation):nameof(TryBeforeElevatorPhysics)));// M1 HOOK (migration design 1.4 item 6): the probe is the part method the adapter calls first (activation: TryAllowElevatorActivation, else TryBeforeElevatorPhysics; build/partspass-rules.tsv addevent-probe; the comparison form is what the parts pass evaluates at each call site)
    }
    // Shared by runtime registration and isolated forwarding checks; creating this delegate installs no hook.
    static Delegate CreateElevatorNativeHook(Type handlerType,string eventName,bool activation)
    {
        var signature=handlerType.GetMethod("Invoke");var args=signature.GetParameters().Select(p=>p.ParameterType).ToArray();
        var expected=activation?new[]{typeof(SimpleElevator),typeof(dc.en.Hero),typeof(bool)}:new[]{typeof(Elevator)};
        if(signature.ReturnType!=typeof(void) || !args.Skip(1).SequenceEqual(expected) ||
            args[0].GetMethod("Invoke").ReturnType!=typeof(void) ||
            !args[0].GetMethod("Invoke").GetParameters().Select(p=>p.ParameterType).SequenceEqual(expected))
            throw new InvalidOperationException("Unexpected pinned native elevator delegate signature");
        var adapter=new DynamicMethod("CoopElevator_"+eventName,signature.ReturnType,args,typeof(CoopSyncFixes),true);var il=adapter.GetILGenerator();
        if(activation)
        {
            var run=il.DefineLabel();il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call,typeof(CoopSyncFixes).GetMethod(nameof(TryAllowElevatorActivation),Flags));il.Emit(OpCodes.Brtrue,run);il.Emit(OpCodes.Ret);il.MarkLabel(run);
        }
        else {il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Call,typeof(CoopSyncFixes).GetMethod(nameof(TryBeforeElevatorPhysics),Flags));}
        for(int i=0;i<args.Length;i++)il.Emit(OpCodes.Ldarg,(short)i);
        il.Emit(OpCodes.Callvirt,args[0].GetMethod("Invoke"));
        if(!activation){il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Call,typeof(CoopSyncFixes).GetMethod(nameof(TryAfterElevatorPhysics),Flags));}
        il.Emit(OpCodes.Ret);var hook=adapter.CreateDelegate(handlerType);RuntimeHelpers.PrepareDelegate(hook);return hook;
    }
    static void InvalidateElevatorScans()=>System.Threading.Interlocked.Increment(ref ElevatorEntityMutation);static void ElevatorEntityRegistered()=>InvalidateElevatorScans();static void ElevatorEntityUnregistered()=>InvalidateElevatorScans();// M1 (D-M1-03, as parts 25 and 30): one probe per Hook_Level event, each forwarding to InvalidateElevatorScans unchanged
    static Delegate CreateElevatorMembershipHook(Type handlerType,bool register)// M1 (D-M1-03): register picks the event's own probe for the adapter's first call
    {
        var invoke=handlerType.GetMethod("Invoke");var args=invoke.GetParameters().Select(p=>p.ParameterType).ToArray();
        var expected=new[]{typeof(Level),typeof(dc.Entity)};
        if(invoke.ReturnType!=typeof(void) || !args.Skip(1).SequenceEqual(expected) ||
            args[0].GetMethod("Invoke").ReturnType!=typeof(void) ||
            !args[0].GetMethod("Invoke").GetParameters().Select(p=>p.ParameterType).SequenceEqual(expected))
            throw new InvalidOperationException("Unexpected pinned level entity membership delegate signature");
        var dm=new DynamicMethod("CoopElevatorEntityMembership",typeof(void),args,typeof(CoopSyncFixes),true);var il=dm.GetILGenerator();
        var invalidate=typeof(CoopSyncFixes).GetMethod(nameof(InvalidateElevatorScans),Flags);
        il.Emit(OpCodes.Call,typeof(CoopSyncFixes).GetMethod(register?nameof(ElevatorEntityRegistered):nameof(ElevatorEntityUnregistered),Flags));il.BeginExceptionBlock();// M1 (D-M1-03): the event's own probe, which forwards to InvalidateElevatorScans unchanged (the finally call below stays)
        for(int i=0;i<args.Length;i++)il.Emit(OpCodes.Ldarg,(short)i);
        il.Emit(OpCodes.Callvirt,args[0].GetMethod("Invoke"));
        il.BeginFinallyBlock();il.Emit(OpCodes.Call,invalidate);il.EndExceptionBlock();il.Emit(OpCodes.Ret);
        var hook=dm.CreateDelegate(handlerType);RuntimeHelpers.PrepareDelegate(hook);return hook;
    }
    static void ElevatorCallbackError(Exception error)
    {
        try{if(System.Threading.Interlocked.Increment(ref ElevatorCallbackFailures)<=5)
            Serilog.Log.Warning(error,"[CoopSyncFixes] Experimental elevator callback failed");}catch{ /* Logging must never break native forwarding. */ }
    }
    static void TryBeforeElevatorPhysics(object value){if(!ElevatorModuleInitialized)return;try{BeforeElevatorPhysics(value);}catch(Exception e){ElevatorCallbackError(e);}}
    static void TryAfterElevatorPhysics(object value){if(!ElevatorModuleInitialized)return;try{AfterElevatorPhysics(value);}catch(Exception e){ElevatorCallbackError(e);}}
    static bool TryAllowElevatorActivation(object value,object actor)
    {if(!ElevatorModuleInitialized)return true;try{return AllowElevatorActivation(value,actor);}catch(Exception e){ElevatorCallbackError(e);return ModEntry._net?.IsHost!=false;}}
    static void TryPumpElevators(){if(!ElevatorModuleInitialized)return;try{PumpElevators();}catch(Exception e){ElevatorCallbackError(e);}}
    // gc-opt P04: the same reads as the old expression on every call, compared by value; the text is built (with the old
    // expression's formatting) only when one of them changed. Two differences, neither observable: level.map is read once
    // instead of three times (no game code runs between the old expression's three reads; every caller is on the game
    // thread), and formatting is deferred (the old code formatted SessionId, RunId and Sequence each before reading the next;
    // a RunLaunchDescriptor is sealed with read-only fields, and Guid / long / int ToString have no side effect). Otherwise
    // the relative order is the old one: ready flag, current level, the descriptor through its getter (CsfRun: the same
    // call, the same TargetInvocationException boundary), its three values, the map id and its text, the seed, the token last.
    static string ElevatorFloor(NetNode net,Level level)
    {
        var map=level?.map;
        if(map==null || !CsfMobLive.LevelIdentityReady() || CsfMobLive.CurrentLevel()?.HashlinkPointer!=level.HashlinkPointer)return null;
        var host=net.IsHost;
        var descriptor=(host?CsfRun.HostDescriptor:CsfRun.RemoteDescriptor)();
        if(descriptor==null)return null;
        var session=CsfRun.SessionId(descriptor);var run=CsfRun.RunId(descriptor);var sequence=CsfRun.Sequence(descriptor);
        var id=map.id?.ToString();var seed=map.seed;
        return CsfElevatorFloors.Text(host?0:1,session,run,sequence,id,seed,CsfMobLive.LevelIdentityToken());
    }
    static ElevatorSession RefreshElevatorSession(NetNode net,Level level)
    {
        var floor=ElevatorFloor(net,level);if(floor==null)return null;
        var session=ElevatorSessions.GetValue(net,_=>new ElevatorSession());var build=CsfMobLive.LevelIdentityGeneration();
        RefreshElevatorFloor(net,session,level.HashlinkPointer,build,floor);
        return session;
    }
    static void RefreshElevatorFloor(NetNode net,ElevatorSession session,IntPtr pointer,int build,string floor)
    {
        if(session.Pointer!=pointer || session.Build!=build || session.Floor!=floor)
        {
            if(net.IsHost && session.RideLogLift!=IntPtr.Zero)StopElevatorRideEpisode(session,Environment.TickCount64);
            foreach(var id in session.Peers.Keys)net.SetPositionLift(id,false);
            session.Pointer=pointer;session.Build=build;session.Floor=floor;session.Token=Guid.NewGuid().ToString("N");
            session.Epoch++;session.LocalBuildSerial++;session.RemoteEpoch=0;session.RemoteBoot=null;session.Latest.Clear();session.AcceptedSequences.Clear();session.Peers.Clear();session.LastSubscribe=0;
            session.Truth.Clear();session.Prediction=null;session.Starts.Clear();
            session.HostAway=session.Alone=false;session.Taken.Clear();
            session.UrgentSend=false;session.PendingTrack=null;session.PendingHero=IntPtr.Zero;session.PendingUntil=0;
            session.RideTrack=null;session.LastRideSend=0; // A new floor starts without a ride; the host's peers reset with its own floor.
        }
    }
    // gc-opt P04: the five values are read on every call (same order); the text is the kept one while they are the same.
    static string ElevatorTrack(Elevator elevator) => CsfElevatorTracks.Text(elevator.xLeft,elevator.xRight,elevator.yTop,elevator.yBottom,elevator.cWid);
    static List<Elevator> CurrentSimpleElevators(Level level)
    {
        if(level?.entities==null)return ElevatorScan.Empty;
        var entities=level.entities;var scan=ElevatorScans.GetValue(level,_=>new ElevatorScan());
        var pointer=level.HashlinkPointer;var build=CsfMobLive.LevelIdentityGeneration();
        var now=Environment.TickCount64;var length=entities.length;
        var mutation=System.Threading.Volatile.Read(ref ElevatorEntityMutation);
        bool reuse=SameElevatorScan(scan,pointer,entities.HashlinkPointer,build,now,length,mutation);
        if(reuse)for(int i=0;i<scan.Values.Count;i++)
        {
            var e=scan.Values[i];
            if(e.destroyed || e._level?.HashlinkPointer!=pointer || ElevatorTrack(e)!=scan.Tracks[i] ||
                entities.getDyn(scan.Indices[i]) is not Elevator slot || slot.HashlinkPointer!=e.HashlinkPointer){reuse=false;break;}
        }
        if(reuse)return scan.Values;
        scan.Values.Clear();scan.Indices.Clear();scan.Tracks.Clear();ElevatorEntityScans++;
        for(int i=0;i<length;i++)
        {
            ElevatorEntityVisits++;
            if(entities.getDyn(i) is Elevator e && IsSupportedElevator(e) && !e.destroyed && e._level?.HashlinkPointer==pointer)
            {scan.Values.Add(e);scan.Indices.Add(i);scan.Tracks.Add(ElevatorTrack(e));}
        }
        scan.Pointer=pointer;scan.Entities=entities.HashlinkPointer;scan.Build=build;scan.At=now;scan.Length=length;scan.Mutation=mutation;
        return scan.Values;
    }
    static bool SameElevatorScan(ElevatorScan scan,IntPtr pointer,IntPtr entities,int build,long now,int length,long mutation) =>
        scan.Pointer==pointer && scan.Entities==entities && scan.Build==build && scan.Length==length && scan.Mutation==mutation &&
        now>=scan.At && now-scan.At<CoopSyncFixesElevatorRide.RescanMs;
    static Elevator UniqueSimpleElevator(Level level,string track)
    {
        var lifts=CurrentSimpleElevators(level);if(lifts.Count==0 || !ElevatorScans.TryGetValue(level,out var scan))return null;
        int at=UniqueElevatorTrack(scan.Tracks,track);return at<0?null:lifts[at];
    }
    // The one place of this track, or -1. A level can hold two such lifts, and then neither is the one that was meant.
    static int UniqueElevatorTrack(List<string> tracks,string track)
    {
        int at=-1;
        for(int i=0;i<tracks.Count;i++)
        {
            if(tracks[i]!=track)continue;
            if(at>=0)return -1;
            at=i;
        }
        return at;
    }
    // Every Elevator of the level (any type), for the per-frame rider test and the ride log. Lifts are level geometry:
    // the list is rebuilt when the level or its identity build changes and at most every RescanMs; between rebuilds each
    // entry is re-validated (destroyed, still in this level) on every use, so the per-frame cost is a few field reads.
    static List<Elevator> ElevatorRideCandidates(Level level,long now)
    {
        var scan=ElevatorRideScans.GetValue(level,_=>new ElevatorRideScan());var build=CsfMobLive.LevelIdentityGeneration();
        if(scan.Pointer==level.HashlinkPointer && scan.Build==build && now>=scan.At && now-scan.At<CoopSyncFixesElevatorRide.RescanMs)
        {
            for(int i=scan.Values.Count-1;i>=0;i--){var e=scan.Values[i];if(e.destroyed || e._level?.HashlinkPointer!=level.HashlinkPointer)scan.Values.RemoveAt(i);}
            return scan.Values;
        }
        scan.Values.Clear();var entities=level.entities;
        if(entities!=null)for(int i=0,n=entities.length;i<n;i++)
            if(entities.getDyn(i) is Elevator e && !e.destroyed && e._level?.HashlinkPointer==level.HashlinkPointer)scan.Values.Add(e);
        scan.Pointer=level.HashlinkPointer;scan.Build=build;scan.At=now;return scan.Values;
    }
    // gc-opt P04: a typed call (entry point, so a Harmony patch on it still runs; TargetInvocationException as before).
    static bool LocalElevatorPlayerDowned() => CsfElevatorMod.LocalPlayerDowned();
    static object ElevatorDownedRecord(int id) =>
        ModEntry.Instance!=null && CsfElevatorMod.Downed(ModEntry.Instance).TryGetValue(id,out var record)?record:null;
    static bool RemoteElevatorPlayerDowned(int id,string level)
    {
        // A death before the first SUB is still authoritative. Neither a new connection
        // nor positive legacy HP proves a revive; keep this gate conservative until
        // native revival removes the downed record. Never clear shared life state here.
        var record=ElevatorDownedRecord(id);if(record==null)return false;
        var downedLevel=((ModEntry.RemoteDownedState)record).LevelId;
        return string.IsNullOrEmpty(downedLevel) || string.Equals(downedLevel,level,StringComparison.OrdinalIgnoreCase);
    }
    // Nobody answers an ACT while the host is in another room of the floor. The guest runs the lifts here itself then, as offline, and
    // each one stays its own until a STATE of the returned host fits. Only what he said about his room counts for that, never silence.
    static bool HostElsewhere(NetNode net,Level level)=>
        WorldJoins.TryGetValue(net,out var join) && join.LocalPointer==level.HashlinkPointer && HostInOtherRoom(net,join) || HostMarkedElsewhere(net);
    // His ZROOM marker comes with the switch of the map. The announcement waits for the end of the door's cinematic, 0.3-0.4 s later.
    static bool HostMarkedElsewhere(NetNode net)
    {
        if(ModEntry.Instance is not {} mod)return false;
        string room;int? token;
        lock(CsfElevatorRemote.Sync(net))
        {
            var remotes=CsfElevatorRemote.Remotes(net);var key=CsfElevatorBoxes.Int(1);
            if(!remotes.Contains(key))return false;
            var host=remotes[key];if(!CsfElevatorRemote.HasRoom(host))return false;
            room=CsfElevatorRemote.RoomLevelId(host);token=CsfElevatorRemote.RoomId(host);
        }
        mod.GetLocalDoorMarker(out var ownRoom,out var ownToken);
        return CoopBranchVisibilityRules.Relate(true,room,token,ownRoom,ownToken,ownRoom)==CoopBranchVisibilityRules.Relation.Different;
    }
    static bool OwnElevator(ElevatorSession session,string track)=>session.Alone && track!=null && !session.Taken.Contains(track);
    static void ObserveElevatorHost(ElevatorSession session,bool elsewhere)
    {
        if(elsewhere)
        {
            session.Alone=true;session.Taken.Clear();session.Latest.Clear();
            // The answer to an open press will not come, so its lift just goes on. One on its way back is there within a few ticks.
            if(session.Prediction is {Stage:not LiftPrediction.Phase.Returning})session.Prediction=null;
        }
        else if(session.HostAway)session.LastSubscribe=0;   // he is back: ask for his lifts now, not up to a second later
        session.HostAway=elsewhere;
    }
    // An ACK comes every second while the host is here, so the pump does not look for him on every frame then. An open start cannot wait.
    static bool ElevatorHostInDoubt(ElevatorSession session,long now)=>
        session.HostAway || session.Prediction!=null || session.RemoteEpoch<=0 || now-session.LastAck>1500;
    // True: this lift follows the host from now on. With somebody in its shaft that waits until both lifts rest on the same floor.
    // Two lifts that run side by side do not stay so, because one has started earlier and is faster: a later tuple would pull the
    // platform away under the player. The STATE of a resting lift stays for the next tick: it is repeated only every second, and this
    // lift can arrive in between.
    static bool TakeOverElevator(ElevatorSession session,ElevatorMessage state,bool occupied,in LiftMotion lift)
    {
        if(occupied)
        {
            var host=HostLiftMotion(state);
            if(host.Moving)return false;
            if(lift.Foot!=lift.Target || host.Foot!=lift.Foot){session.Latest[state.Track]=state;return false;}
        }
        session.Taken.Add(state.Track);return true;
    }
    // Both lifts rest, on different floors, and this player stands on his. So that the two players do not see one lift on two floors for
    // as long as he stays, he asks for the host's empty one from the other end (RemoteMayStart). His own does not move.
    static bool ElevatorCallDue(ElevatorSession session,ElevatorMessage state,bool riding,in LiftMotion lift,long now)
    {
        if(!riding || lift.Foot!=lift.Target || now-session.LastCall<1000)return false;
        var host=HostLiftMotion(state);
        return !host.Moving && host.Target!=lift.Target;
    }
    static void CallHostElevator(NetNode net,ElevatorSession session,Level level,Elevator lift,ElevatorMessage state)
    {
        var now=Environment.TickCount64;
        if(!ElevatorCallDue(session,state,LocalHeroRides(level,lift,ModEntry.me.HashlinkPointer),ReadLiftMotion(lift),now) ||
            !ElevatorPredictReady() || !net.PeerSupports(1,Extension113.LiftReq1))return;
        session.LastCall=now;SendElevatorRequest(net,session,state.Track);
    }
    static bool SendElevatorRequest(NetNode net,ElevatorSession session,string track)=>
        ElevatorSendHost(net,new ElevatorMessage{Kind="ACT",Token=session.Token,Floor=session.Floor,Boot=session.RemoteBoot,
            Epoch=session.RemoteEpoch,Track=track,Request=++session.Request});
    // In the shaft, riding or not, downed or not. The eight cells are for a jump above the upper floor.
    static bool OccupiesElevator(Level level,Elevator lift)
    {
        var hero=ModEntry.me;
        return hero!=null && !hero.destroyed && hero._level?.HashlinkPointer==level.HashlinkPointer &&
            CoopSyncFixesElevatorRide.RemoteOnLift((hero.cx+hero.xr)*24,(hero.cy+hero.yr)*24,lift.cx,lift.cWid,lift.yTop-8,lift.yBottom);
    }
    static bool FiniteElevator(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    static bool ValidElevatorState(ElevatorMessage value)
    {
        if(value==null || value.Kind!="STATE" || value.Epoch<=0 || value.Sequence<=0 || string.IsNullOrEmpty(value.Track) || value.Track.Length>200 ||
            !Guid.TryParseExact(value.Boot,"N",out _) || value.Left>value.Right || value.Top>value.Bottom || value.Width<=0 || value.Width>100 ||
            value.Cx<value.Left-2 || value.Cx>value.Right+2 || value.Cy<value.Top-1 || value.Cy>value.Bottom+1 ||
            !FiniteElevator(value.Xr) || !FiniteElevator(value.Yr) || !FiniteElevator(value.Ty) || !FiniteElevator(value.Dy) || !FiniteElevator(value.Bdy) || !FiniteElevator(value.Speed) ||
            value.Xr<0 || value.Xr>1 || value.Yr<0 || value.Yr>1 || value.Ty<(value.Top+1.0)*24 || value.Ty>(value.Bottom+1.0)*24 ||
            Math.Abs(value.Dy)>20 || Math.Abs(value.Bdy)>20 || value.Speed<=0 || value.Speed>20 ||
            value.MoveDir!=1 && value.MoveDir!=-1 && !(value.MoveDir==0 && value.Ty==(value.Cy+value.Yr)*24))return false;
        return value.Track==CsfElevatorTracks.Text(value.Left,value.Right,value.Top,value.Bottom,value.Width);   // the same text, kept
    }
    static void StampElevator(ElevatorMessage value,ElevatorSession session,string kind,string token)
    {value.Kind=kind;value.Token=token;value.Floor=session.Floor;value.Boot=session.Boot;value.Epoch=session.Epoch;}
    static ElevatorMessage RecordHostElevatorState(ElevatorSession session,string track,long sequence,
        (int Left,int Right,int Top,int Bottom,int Width) bounds,
        (int Cx,int Cy,double Xr,double Yr,double Ty,int MoveDir,double Dy,double Bdy,double Speed) motion)
    {
        // Latest holds the previous post-physics tuple for this track until the assignments below.
        // Never infer an edge from ACT. The old tuple is still current during the activation pump.
        bool moving=CoopSyncFixesElevatorRide.LiftMoving((motion.Cy+motion.Yr)*24,motion.Ty,motion.Dy,motion.Bdy);
        if(session.Latest.TryGetValue(track,out var state))
        {
            if(state.MoveDir!=motion.MoveDir || state.Ty!=motion.Ty ||
                moving!=CoopSyncFixesElevatorRide.LiftMoving((state.Cy+state.Yr)*24,state.Ty,state.Dy,state.Bdy))
                session.UrgentSend=true;
        }
        else
        {
            if(moving)session.UrgentSend=true;
            state=new ElevatorMessage{Track=track};
            StampElevator(state,session,"STATE",null);
            session.Latest.Add(track,state);
        }
        state.Sequence=sequence;
        (state.Left,state.Right,state.Top,state.Bottom,state.Width)=bounds;
        (state.Cx,state.Cy,state.Xr,state.Yr,state.Ty,state.MoveDir,state.Dy,state.Bdy,state.Speed)=motion;
        if(session.Starts.Count>0)AdvanceElevatorStart(session,track,moving);
        return state;
    }
    // B59. The request belongs to the STATEs from the first tuple that physics moved through the first stop. That first tuple is
    // urgent already, its target differs from the one before. The next ride is somebody else's, also when the stop was never sent.
    static void AdvanceElevatorStart(ElevatorSession session,string track,bool moving)
    {
        if(!session.Starts.TryGetValue(track,out var start))return;
        if(start.Stopped){if(moving)session.Starts.Remove(track);}
        else if(moving)start.Moved=true;
        else if(start.Moved)start.Stopped=true;
    }
    // The tuple is shared by every subscriber. Only the one whose ACT started this ride may read its own request in it.
    static void StampElevatorRequest(ElevatorSession session,ElevatorPeer peer,ElevatorMessage state)=>
        state.Request=session.Starts.TryGetValue(state.Track,out var start) && ReferenceEquals(start.Owner,peer) && start.Moved?start.Request:0;
    static void CompleteElevatorRequest(ElevatorSession session,ElevatorMessage state)
    {
        if(state.Request!=0 && session.Starts.TryGetValue(state.Track,out var start) && start.Stopped)session.Starts.Remove(state.Track);
    }
    // An ACT of the current subscription, once. A foreign, old or repeated one is dropped without an answer.
    static bool TakeElevatorRequest(ElevatorSession session,ElevatorPeer peer,ElevatorMessage act,object connection,long now)
    {
        if(!ReferenceEquals(connection,peer.Connection) || peer.Token!=act.Token || act.BuildSerial!=peer.BuildSerial || now-peer.LastSeen>3000 ||
            act.Boot!=session.Boot || act.Epoch!=session.Epoch || act.Request<=peer.LastRequest)return false;
        peer.LastRequest=act.Request;return true;
    }
    // Every ACT that passed the subscription checks gets exactly one answer: its id in the moving STATEs, or a NACK.
    static ElevatorMessage AnswerElevatorRequest(ElevatorSession session,ElevatorPeer peer,ElevatorMessage act,bool started)
    {
        if(started)
        {
            session.Starts[act.Track]=new ElevatorStart{Owner=peer,Request=act.Request};
            return null;
        }
        var nack=new ElevatorMessage{Track=act.Track,Request=act.Request};StampElevator(nack,session,"NACK",peer.Token);
        return nack;
    }
    static void CaptureElevator(Elevator elevator,ElevatorSession session)
    {
        var track=ElevatorTrack(elevator);
        // Keep the original sequence for each physics callback and publish only after all native reads succeed.
        RecordHostElevatorState(session,track,++session.Sequence,
            (elevator.xLeft,elevator.xRight,elevator.yTop,elevator.yBottom,elevator.cWid),
            (elevator.cx,elevator.cy,elevator.xr,elevator.yr,elevator.ty,elevator.moveDir,elevator.dy,elevator.bdy,elevator.speed));
    }
    static void AfterElevatorPhysics(object value)
    {
        if(ElevatorSteered!=null){SettleElevator(value as Elevator);return;}   // guest only
        var elevator=value as Elevator;var net=ModEntry._net;if(!IsSupportedElevator(elevator) || net==null || !net.IsHost || !net.IsAlive || elevator.destroyed)return;
        var level=ModEntry.me?._level;if(level?.HashlinkPointer!=elevator._level?.HashlinkPointer)return;
        var session=RefreshElevatorSession(net,level);if(session==null)return;
        CaptureElevator(elevator,session);
    }
    static void RecordElevatorStateError(double error)
    {
        var size=Math.Abs(error);ElevatorStateErrorBuckets[CoopSyncFixesElevatorRide.ErrorBucket(size)]++;
        if(size>ElevatorStateErrorMax)ElevatorStateErrorMax=size;
        if(size>ElevatorStateErrorRideMax)ElevatorStateErrorRideMax=size;
    }
    static void BeforeElevatorPhysics(object value)
    {
        var elevator=value as Elevator;var net=ModEntry._net;if(!IsSupportedElevator(elevator) || net==null || net.IsHost || !net.IsAlive || elevator.destroyed)return;
        var level=ModEntry.me?._level;if(level?.HashlinkPointer!=elevator._level?.HashlinkPointer)return;
        var session=RefreshElevatorSession(net,level);if(session==null || !session.Latest.Remove(ElevatorTrack(elevator),out var state) && session.Prediction==null)return;
        if(state!=null && (!CurrentElevatorNode(net) || !FreshElevatorMessage(state,Environment.TickCount64) || state.Token!=session.Token || state.BuildSerial!=session.LocalBuildSerial || state.Floor!=session.Floor || state.Epoch!=session.RemoteEpoch || state.Boot!=session.RemoteBoot || !ValidElevatorState(state)))state=null;
        if(state!=null && OwnElevator(session,state.Track) && !TakeOverElevator(session,state,OccupiesElevator(level,elevator),ReadLiftMotion(elevator)))
        {CallHostElevator(net,session,level,elevator,state);state=null;}
        // B59: while the guest rides on his own start, the prediction decides what a STATE means. The same for a ride of the host's
        // start once the two copies are too far apart to leave it.
        if(state!=null && session.Prediction==null)FollowHostElevator(session,level,elevator,state);
        bool exact=session.Prediction!=null && GuideElevator(session,level,elevator,ref state);
        if(state==null)return;
        // Track bounds alone are not sufficient if a native level contains duplicate tracks.
        int sameTrack=0;foreach(var e in CurrentSimpleElevators(level))if(ElevatorTrack(e)==state.Track)sameTrack++;   // Count(predicate), no closure
        if(sameTrack!=1){ElevatorRejectedStates++;return;}
        var hero=ModEntry.me;double oldFoot=(elevator.cy+elevator.yr)*24;
        // U11 (B): every accepted STATE is measured against the local lift before it would be applied. A STATE that
        // only repeats the running motion (same track, direction and target) within the deadband is skipped: the
        // native lift keeps moving the rider smoothly. Stops, starts, reversals and larger errors still hard-snap.
        double error=(state.Cy+state.Yr)*24-oldFoot;RecordElevatorStateError(error);
        if(!exact && ElevatorDeadbandEnabled && CoopSyncFixesElevatorRide.SkipState(state.Track,ElevatorTrack(elevator),state.MoveDir,elevator.moveDir,state.Ty,elevator.ty,error,elevator.dy+elevator.bdy))
        {ElevatorDeadbandSkips++;return;}
        bool riding=hero!=null && !hero.destroyed && hero.life>0 && !LocalElevatorPlayerDowned() && hero._level?.HashlinkPointer==level.HashlinkPointer &&
            CoopSyncFixesElevatorRide.RiderOn(hero.cx,(hero.cy+hero.yr)*24,hero.dy+hero.bdy,elevator.cx,elevator.cWid,oldFoot);
        if(riding && elevator.ty!=oldFoot && CoopSyncFixesElevatorRide.BackSnap(error,elevator.moveDir,state.MoveDir))CsfLiftLog.BackSnaps.Add();
        // Preserve the exact native tuple, including yr=1 at endpoints. Never normalize
        // to floor(Y/24), and never overwrite lastCy: orig updates collision/groundYr rows.
        elevator.cx=state.Cx;elevator.cy=state.Cy;elevator.xr=state.Xr;elevator.yr=state.Yr;
        elevator.ty=state.Ty;elevator.moveDir=state.MoveDir;elevator.dy=state.Dy;elevator.bdy=state.Bdy;elevator.speed=state.Speed;
        if(riding){hero.cy=state.Cy;hero.yr=state.Yr;ElevatorRiderCorrections++;}
        ElevatorAppliedStates++;
    }
    static bool AllowElevatorActivation(object value,object actor)
    {
        var elevator=value as Elevator;var net=ModEntry._net;if(!IsSupportedElevator(elevator) || net==null || !net.IsAlive || net.IsHost)return true;
        var hero=ModEntry.me;if(hero==null || actor is not dc.Entity entity || entity.HashlinkPointer!=hero.HashlinkPointer)return true;
        if(!CurrentElevatorNode(net) || hero.destroyed || hero.life<=0 || LocalElevatorPlayerDowned())return false;
        bool elsewhere=HostElsewhere(net,hero._level);
        var session=RefreshElevatorSession(net,hero._level);
        if(session==null)return elsewhere;   // with mob sync off a guest has no floor key behind a Z door
        if(elsewhere)ObserveElevatorHost(session,true);
        if(OwnElevator(session,ElevatorTrack(elevator)))return true;
        if(session.RemoteEpoch<=0)
        {
            if(session.WelcomeAccepted && !GuestElevatorKind(session,"RIDE"))return false;
            var now=Environment.TickCount64;
            QueueElevatorIntent(session,ElevatorTrack(elevator),hero.HashlinkPointer,now);
            SubscribeElevator(net,session,now);
        }
        else if(session.RemoteBoot!=null)return SendElevatorAct(net,session,elevator,hero,true);
        return false;
    }
    static void SubscribeElevator(NetNode net,ElevatorSession session,long now)
    {
        if(ElevatorSendHost(net,new ElevatorMessage{Kind="SUB",Token=session.Token,Floor=session.Floor}))
            session.LastSubscribe=now;
    }
    // True lets the native activation that asked go on (B59). It is the player's own press, so the game plays the start and the
    // pad feels it as offline, and nothing here calls onActivate again. A replayed press has no native call to continue.
    static bool SendElevatorAct(NetNode net,ElevatorSession session,Elevator lift,dc.en.Hero hero,bool press)
    {
        var track=ElevatorTrack(lift);
        if(ElevatorPredictionWaits(session,track))return false;
        bool predict=press && CanPredictElevator(net,session,lift,hero,track);
        if(!SendElevatorRequest(net,session,track))return false;
        if(!predict){IS.LocalLiftRequested?.Invoke(lift,hero);return false;}
        session.Prediction=new LiftPrediction(track,session.Request,lift.HashlinkPointer,hero.HashlinkPointer,Environment.TickCount64,net.GuestRttMilliseconds());
        CsfLiftLog.Predicted.Add();
        return true;
    }
    static void FollowHostElevator(ElevatorSession session,Level level,Elevator lift,ElevatorMessage state)
    {
        if(!ElevatorPredictReady() || !ShouldFollowElevator(ReadLiftMotion(lift),state) || ModEntry.me is not {} hero || !LocalHeroRides(level,lift,hero.HashlinkPointer))return;
        session.Prediction=LiftPrediction.Follow(state.Track,lift.HashlinkPointer,hero.HashlinkPointer,Environment.TickCount64);
    }
    static bool ShouldFollowElevator(in LiftMotion lift,ElevatorMessage state)=>
        LiftPrediction.ShouldFollow(lift,HostLiftMotion(state),ElevatorDeadbandEnabled?CoopSyncFixesElevatorRide.DeadbandPx(lift.Dy+lift.Bdy):0);
    // The first press decides. A second one on the same lift cannot replace the request that is under way.
    static bool ElevatorPredictionWaits(ElevatorSession session,string track)=>
        session.Prediction is {Stage:LiftPrediction.Phase.Waiting} open && open.Track==track;
    static bool CanPredictElevator(NetNode net,ElevatorSession session,Elevator lift,dc.en.Hero hero,string track)
    {
        // A ride that is only watched does not keep him from the next lift.
        if(!ElevatorPredictReady() || session.Prediction is {Stage:not LiftPrediction.Phase.Following} || !net.PeerSupports(1,Extension113.LiftReq1))return false;
        try
        {
            var now=Environment.TickCount64;var level=hero._level;
            return level!=null && now-session.LastAck<=3000 && session.Truth.TryGetValue(track,out var truth) && FreshElevatorMessage(truth,now) &&
                RestsLikeHost(truth,lift.cy,lift.yr,lift.ty) && UniqueSimpleElevator(level,track)?.HashlinkPointer==lift.HashlinkPointer &&
                LocalHeroRides(level,lift,hero.HashlinkPointer);
        }
        catch(Exception e){ElevatorPredictFault(e);return false;}
    }
    // The native start picks its target from cy, so the two lifts must rest in the very same tuple.
    static bool RestsLikeHost(ElevatorMessage truth,int cy,double yr,double ty)=>
        truth.Cy==cy && truth.Yr==yr && truth.Ty==ty && (cy+yr)*24==ty && !CoopSyncFixesElevatorRide.LiftMoving(ty,ty,truth.Dy,truth.Bdy);
    static bool LocalHeroRides(Level level,Elevator lift,IntPtr rider)
    {
        var hero=ModEntry.me;
        return hero!=null && hero.HashlinkPointer==rider && !hero.destroyed && hero.life>0 && !LocalElevatorPlayerDowned() && hero._level?.HashlinkPointer==level.HashlinkPointer &&
            CoopSyncFixesElevatorRide.RiderOn(hero.cx,(hero.cy+hero.yr)*24,hero.dy+hero.bdy,lift.cx,lift.cWid,(lift.cy+lift.yr)*24);
    }
    static LiftMotion ReadLiftMotion(Elevator lift)=>new(){Foot=(lift.cy+lift.yr)*24,Target=lift.ty,Dy=lift.dy,Bdy=lift.bdy,Push=lift.acceleration*lift.speed,Dir=lift.moveDir};
    static LiftMotion HostLiftMotion(ElevatorMessage state)
    {
        double foot=(state.Cy+state.Yr)*24;
        return new(){Foot=foot,Target=state.Ty,Dy=state.Dy,Bdy=state.Bdy,Dir=state.MoveDir,Moving=CoopSyncFixesElevatorRide.LiftMoving(foot,state.Ty,state.Dy,state.Bdy)};
    }
    // Before the native tick of the lift this guest started. What is left in `state` follows the ordinary rules. True means that
    // it is the tuple to restore, without the deadband.
    static bool GuideElevator(ElevatorSession session,Level level,Elevator lift,ref ElevatorMessage state)
    {
        var open=session.Prediction;if(open.Track!=ElevatorTrack(lift))return false;
        try
        {
            if(!session.Truth.ContainsKey(open.Track) || lift.HashlinkPointer!=open.Lift || UniqueSimpleElevator(level,open.Track)?.HashlinkPointer!=open.Lift)
            {session.Prediction=null;return false;}   // the lift was replaced
            var motion=ReadLiftMotion(lift);
            var verdict=StepElevatorPrediction(session,LocalHeroRides(level,lift,open.Rider),Environment.TickCount64,ref motion,ref state);
            if(verdict==LiftPrediction.Verdict.Native){lift.ty=motion.Target;lift.moveDir=motion.Dir;lift.dy=motion.Dy;lift.bdy=motion.Bdy;}
            if(ElevatorStartTakenBack(open,verdict,state))IS.LocalLiftCancelled?.Invoke(lift);
            return verdict==LiftPrediction.Verdict.Restore;
        }
        catch(Exception e){session.Prediction=null;ElevatorSteered=null;ElevatorPredictFault(e);return false;}
    }
    // The lift stands on the floor it left, or lands there with this tick. The pad would take that for an arrival.
    static bool ElevatorStartTakenBack(LiftPrediction open,LiftPrediction.Verdict verdict,ElevatorMessage state)=>
        verdict==LiftPrediction.Verdict.Native?open.Landing:verdict==LiftPrediction.Verdict.Restore && !HostLiftMotion(state).Moving;
    // The part of GuideElevator without native calls. The caller writes `motion` back on Native only.
    static LiftPrediction.Verdict StepElevatorPrediction(ElevatorSession session,bool riding,long now,ref LiftMotion motion,ref ElevatorMessage state)
    {
        var open=session.Prediction;var truth=session.Truth[open.Track];var before=open.Outcome;
        var verdict=open.Tick(now,riding,ref motion,state==null?null:HostLiftMotion(state),HostLiftMotion(truth),
            ElevatorDeadbandEnabled?CoopSyncFixesElevatorRide.DeadbandPx(motion.Dy+motion.Bdy):0);
        if(open.Stage==LiftPrediction.Phase.Over)session.Prediction=null;
        if(open.Outcome!=before)CountElevatorPrediction(open);
        if(verdict==LiftPrediction.Verdict.Restore)state=truth;
        else if(verdict==LiftPrediction.Verdict.Native)
        {
            if(state!=null)RecordElevatorStateError((state.Cy+state.Yr)*24-motion.Foot);
            state=null;ElevatorSteered=open.Steered?open:null;
        }
        return verdict;
    }
    static void SettleElevator(Elevator lift)
    {
        var open=ElevatorSteered;ElevatorSteered=null;
        if(lift==null || lift.HashlinkPointer!=open.Lift)return;
        var motion=ReadLiftMotion(lift);
        if(open.Settle(ref motion,lift.frict))lift.dy=motion.Dy;
    }
    static void CountElevatorPrediction(LiftPrediction open)
    {
        CsfLiftLog.Correction.Observe(open.CorrectionPx);
        if(open.Outcome==LiftPrediction.Result.Refused)CsfLiftLog.Refused.Add();
        else if(open.Outcome==LiftPrediction.Result.TimedOut)CsfLiftLog.TimedOut.Add();
        else if(open.Outcome==LiftPrediction.Result.Cancelled)CsfLiftLog.Cancelled.Add();
    }
    // Pump, per STATE: a later keepalive can replace this message before the next native tick, so the echo is noted here.
    static void ObserveElevatorEcho(ElevatorSession session,ElevatorMessage state)
    {
        if(state.Request==0 || !ElevatorPredictionWaits(session,state.Track))return;
        var open=session.Prediction;if(open.Echoed || state.Request!=open.Request)return;
        open.Echoed=true;CsfLiftLog.Echo.Observe(state.ReceivedAt-open.SentAt);
    }
    // After the messages of a frame. The native update of that frame ran before them, so a clock read there would call a stall of
    // this game a timeout although the answer already lies in the queue.
    static void ExpireElevatorPrediction(ElevatorSession session,long now)
    {
        if(session.Prediction is not {} open)return;
        if(now>=open.Deadline)open.Expired=true;
        if(now-Math.Max(open.Deadline,open.SeenAt)>3000)session.Prediction=null;   // its lift does not tick any more
    }
    // A NACK is no STATE: it never touches the accepted sequences.
    static bool AcceptElevatorNack(ElevatorSession session,ElevatorMessage nack,long now)
    {
        if(!FreshElevatorMessage(nack,now) || nack.Floor!=session.Floor || nack.Token!=session.Token || nack.BuildSerial!=session.LocalBuildSerial ||
            session.RemoteBoot==null || nack.Boot!=session.RemoteBoot || nack.Epoch!=session.RemoteEpoch || !ElevatorPredictionWaits(session,nack.Track))return false;
        var open=session.Prediction;if(open.Echoed || nack.Request!=open.Request)return false;
        return open.Refused=true;
    }
    static void QueueElevatorIntent(ElevatorSession session,string track,IntPtr hero,long now)
    {
        session.PendingTrack=track;session.PendingHero=hero;session.PendingUntil=now+500;
    }
    static string TakeElevatorIntent(ElevatorSession session,IntPtr hero,bool riding,long now)
    {
        if(session.RemoteEpoch<=0 || session.RemoteBoot==null)return null;
        var track=now<session.PendingUntil && hero!=IntPtr.Zero && hero==session.PendingHero && riding &&
            GuestElevatorKind(session,"RIDE")?session.PendingTrack:null;
        session.PendingTrack=null;session.PendingHero=IntPtr.Zero;session.PendingUntil=0;
        return track;
    }
    static void ReplayElevatorIntent(NetNode net,ElevatorSession session,Level level,long now)
    {
        if(session.PendingTrack==null)return;
        var hero=ModEntry.me;
        var lift=now<session.PendingUntil?UniqueSimpleElevator(level,session.PendingTrack):null;
        bool riding=lift!=null && hero!=null && !hero.destroyed && hero.life>0 && !LocalElevatorPlayerDowned() &&
            hero._level?.HashlinkPointer==level.HashlinkPointer &&
            CoopSyncFixesElevatorRide.RiderOn(hero.cx,(hero.cy+hero.yr)*24,hero.dy+hero.bdy,lift.cx,lift.cWid,(lift.cy+lift.yr)*24);
        if(TakeElevatorIntent(session,hero?.HashlinkPointer??IntPtr.Zero,riding,now)!=null)
            SendElevatorAct(net,session,lift,hero,false);
    }
    static bool ReadElevatorRemotePosition(NetNode net,int id,out object record,out long sequence,out double x,out double y,out string level,out int life)
    {
        record=null;sequence=0;x=y=0;level=null;life=0;
        var gate=CsfElevatorRemote.Sync(net);
        lock(gate)
        {
            // gc-opt P04: the same non-generic lookup with a shared key box; the record's fields through typed readers of
            // RemotePlayerState (the sealed value type of _remotes: what record.GetType() named), so nothing is boxed. A null
            // record still fails with NullReferenceException at its first field.
            var remotes=CsfElevatorRemote.Remotes(net);var key=CsfElevatorBoxes.Int(id);
            if(!remotes.Contains(key))return false;record=remotes[key];var localRecord=record;
            T Get<T>(Func<object,T> read)=>read(localRecord);
            // All accesses in this scope are managed records. No native API under this lock.
            if(!Get(CsfElevatorRemote.HasRemote) || !Get(CsfElevatorRemote.HasPosition))return false;
            sequence=Get(CsfElevatorRemote.LastPositionSequence);x=Get(CsfElevatorRemote.X);y=Get(CsfElevatorRemote.Y);level=Get(CsfElevatorRemote.LevelId);life=Get(CsfElevatorRemote.Life);return true;
        }
    }
    static bool RemoteCanActivateElevator(NetNode net,int id,ElevatorPeer peer,Elevator elevator,Level level)
    {
        if(!ReadElevatorRemotePosition(net,id,out var record,out var sequence,out var x,out var y,out var remoteLevel,out var life))return false;
        if(!ReferenceEquals(peer.PositionRecord,record) || sequence>peer.PositionSequence)
        {peer.PositionRecord=record;peer.PositionSequence=sequence;peer.PositionSeenAt=Environment.TickCount64;}
        if(peer.PositionSeenAt==0 || Environment.TickCount64-peer.PositionSeenAt>1500 || life<=0 || RemoteElevatorPlayerDowned(id,level.map.id?.ToString()) || !FiniteElevator(x) || !FiniteElevator(y) || remoteLevel!=level.map.id?.ToString())return false;
        return CoopSyncFixesElevatorRide.RemoteMayStart(peer.Requests,OccupiesElevator(level,elevator),x,y,elevator.cx,elevator.cWid,(elevator.cy+elevator.yr)*24,elevator.yTop,elevator.yBottom);
    }
    static void ObserveElevatorRemotePosition(NetNode net,int id,ElevatorPeer peer)
    {
        if(ReadElevatorRemotePosition(net,id,out var record,out var sequence,out _,out _,out _,out _) &&
            (!ReferenceEquals(peer.PositionRecord,record) || sequence>peer.PositionSequence))
        {peer.PositionRecord=record;peer.PositionSequence=sequence;peer.PositionSeenAt=Environment.TickCount64;}
    }
    // Pure managed acceptance boundary, shared by the live pump and isolated mutation probes.
    static bool AcceptElevatorClientMessage(ElevatorSession session,ElevatorMessage message)
    {
        if(message.Floor!=session.Floor || message.Token!=session.Token || message.BuildSerial!=session.LocalBuildSerial)return false;
        if(message.Kind=="ACK")
        {
            if(!Guid.TryParseExact(message.Boot,"N",out _) || message.Epoch<=0 ||
                session.RemoteBoot!=null && (session.RemoteBoot!=message.Boot || message.Epoch<session.RemoteEpoch))return false;
            if(session.RemoteEpoch!=message.Epoch)
            {
                session.Latest.Clear();session.AcceptedSequences.Clear();session.Truth.Clear();session.Prediction=null;
                if(session.Peers.Remove(1,out var host) && host.RidePresenting)ModEntry._net?.SetPositionLift(1,false);
            }
            session.RemoteBoot=message.Boot;session.RemoteEpoch=message.Epoch;session.LastAck=message.ReceivedAt;return true;
        }
        if(!ValidElevatorState(message) || message.Boot!=session.RemoteBoot || message.Epoch!=session.RemoteEpoch ||
            session.AcceptedSequences.TryGetValue(message.Track,out var accepted) && message.Sequence<=accepted)return false;
        session.AcceptedSequences[message.Track]=message.Sequence;session.Latest[message.Track]=message;session.Truth[message.Track]=message;
        ObserveElevatorEcho(session,message);return true;
    }
    static ElevatorPeer ElevatorSubscriber(ElevatorSession session,ElevatorMessage message,object connection,bool steam,out bool added)
    {
        session.Peers.TryGetValue(message.Sender,out var peer);
        added=false;
        if(peer!=null && ReferenceEquals(connection,peer.Connection) && (message.BuildSerial<peer.BuildSerial || message.BuildSerial==peer.BuildSerial && peer.Token!=message.Token))return null;
        if(peer==null || !ReferenceEquals(connection,peer.Connection) || peer.Token!=message.Token)
        {
            session.Peers[message.Sender]=peer=new ElevatorPeer{Connection=connection,Steam=steam,Token=message.Token,Floor=message.Floor,BuildSerial=message.BuildSerial};
            added=true;
        }
        return peer;
    }
    static bool ElevatorStateDue(ElevatorPeer peer,ElevatorMessage state,ElevatorMotion motion,long now) =>
        !peer.SentStates.TryGetValue(state.Track,out var sent) || now-sent.At>=ElevatorStateKeepaliveMs ||
        !motion.Matches(sent.Motion) || CoopSyncFixesElevatorRide.LiftMoving((state.Cy+state.Yr)*24,state.Ty,state.Dy,state.Bdy);

    static bool TakeElevatorSend(ElevatorSession session,long now)
    {
        if(now-session.LastSend<100 && !session.UrgentSend)return false;
        session.LastSend=now;session.UrgentSend=false;return true;
    }
    static bool TakeRegularElevatorSend(ElevatorSession session,long now)
    {
        if(now-session.LastRegularSend<100)return false;
        session.LastRegularSend=now;
        foreach(var peer in session.Peers.Values)if(now-peer.LastSeen<=3000 && !HostUrgentStates(peer))return true;
        return false;
    }
    // An echo is worth nothing on the 100 ms clock, so +liftreq1 gets the motion edges also without +csfelev2.
    static bool HostUrgentStates(ElevatorPeer peer)=>peer.Requests || HostRideNegotiated(peer);
    static bool HasLiveElevatorPeer(ElevatorSession session,long now)
    {
        foreach(var peer in session.Peers.Values)if(peer.LastSeen>0 && now>=peer.LastSeen && now-peer.LastSeen<=3000)return true;
        return false;
    }
    static void PumpElevators()
    {
        if(!ElevatorModuleInitialized)return;
        var net=ModEntry._net;var level=ModEntry.me?._level;if(!CurrentElevatorNode(net) || level==null)return;
        var session=RefreshElevatorSession(net,level);if(session==null)return;
        if(net.IsHost)foreach(var pair in session.Peers)ObserveElevatorRemotePosition(net,pair.Key,pair.Value);
        int budget=256;
        while(budget-->0 && session.Incoming.TryDequeue(out var message))
        {
            System.Threading.Interlocked.Decrement(ref session.Queued);
            if(!FreshElevatorMessage(message,Environment.TickCount64) || message.Floor!=session.Floor)continue;
            if(net.IsHost)
            {
                var connection=ElevatorConnection(net,message.Sender,out var steam);if(connection==null || !ReferenceEquals(connection,message.ReceivedConnection))continue;
                // Explicit dispatch by Kind (Alpha1 treated any non-SUB message as an activation request).
                var kind=CoopSyncFixesElevatorRide.HostKind(message.Kind,ElevatorRideReady());
                if(kind==CoopSyncFixesElevatorRide.HostSub)
                {
                    var peer=ElevatorSubscriber(session,message,connection,steam,out var added);
                    if(peer==null)continue;
                    if(added)
                    {
                        peer.Requests=net.PeerSupports(message.Sender,Extension113.LiftReq1);
                        net.SetPositionLift(message.Sender,false);
                        if(ReadElevatorRemotePosition(net,message.Sender,out var record,out var sequence,out _,out _,out _,out _))
                        {peer.PositionRecord=record;peer.PositionSequence=sequence;} // First ACT requires a post-subscription position update.
                    }
                    peer.LastSeen=Math.Max(peer.LastSeen,message.ReceivedAt);
                    var ack=new ElevatorMessage();StampElevator(ack,session,"ACK",message.Token);ElevatorSendPeer(net,message.Sender,peer,ack);
                }
                else if(kind==CoopSyncFixesElevatorRide.HostAct && session.Peers.TryGetValue(message.Sender,out var peer) && TakeElevatorRequest(session,peer,message,connection,Environment.TickCount64))
                {
                    var match=UniqueSimpleElevator(level,message.Track);bool started=false;
                    if(match!=null && RemoteCanActivateElevator(net,message.Sender,peer,match,level) && match.isReady())
                    {
                        // This ACT borrows the host hero for a request made by the client.
                        bool outer=IS.InRemoteHapticAction;
                        IS.InRemoteHapticAction=true;
                        try { ((SimpleElevator)match).onActivate(ModEntry.me,false); }
                        catch(Exception e) when(peer.Requests) { ElevatorCallbackError(e); }   // it still gets its answer
                        finally { IS.InRemoteHapticAction=outer; }
                        started=!match.isReady();
                    }
                    if(peer.Requests)
                    {
                        (started?CsfLiftLog.Accepted:CsfLiftLog.Nacks).Add();
                        var nack=AnswerElevatorRequest(session,peer,message,started);
                        if(nack!=null)ElevatorSendPeer(net,message.Sender,peer,nack);
                    }
                }
                else if(kind==CoopSyncFixesElevatorRide.HostRide)TryAcceptElevatorRide(session,message,connection,level);
            }
            else if(message.Kind=="RIDE")
                TryAcceptHostElevatorRide(session,message,net.IsHost,level,Environment.TickCount64);
            else if(message.Kind=="NACK")AcceptElevatorNack(session,message,Environment.TickCount64);
            else if(AcceptElevatorClientMessage(session,message) && message.Kind=="ACK")
                ReplayElevatorIntent(net,session,level,Environment.TickCount64);
        }
        var now=Environment.TickCount64;
        if(!net.IsHost)
        {
            if(ElevatorHostInDoubt(session,now))ObserveElevatorHost(session,HostElsewhere(net,level));
            TryPumpElevatorRide(net,session,level,now);
            ExpireElevatorPrediction(session,now);
            if(now-session.LastSubscribe>=1000)SubscribeElevator(net,session,now);
            return;
        }
        bool live=HasLiveElevatorPeer(session,now);
        TryObserveHostElevatorRide(net,session,level,now,live);
        if(!live)return;
        bool due=TakeElevatorSend(session,now);
        // Keep the original clock for subscribers without +csfelev2, even in a mixed lobby.
        bool regular=TakeRegularElevatorSend(session,now);
        if(!due && !regular)return;
        // gc-opt P04: GroupBy(ElevatorTrack).Where(one).Select(Single).ToArray() and Peers.ToArray() into lists the session keeps
        // (taken out while in use, put back cleared): one track read per lift in list order, the lifts whose track occurs
        // once in list order, then a snapshot of the peers in enumeration order.
        var elevators=CurrentSimpleElevators(level);
        var tracks=session.SendTracks??new List<string>();session.SendTracks=null;
        var unique=session.SendUnique??new List<Elevator>();session.SendUnique=null;
        var peers=session.SendPeers??new List<KeyValuePair<int,ElevatorPeer>>();session.SendPeers=null;
        try
        {
            // (through the cached method-group delegate GroupBy was given: it keeps the compiler's cached delegate fields as they were)
            Func<Elevator,string> track=ElevatorTrack;foreach(var e in elevators)tracks.Add(track(e));
            for(int i=0;i<tracks.Count;i++)
            {
                int same=0;for(int j=0;j<tracks.Count;j++)if(tracks[j]==tracks[i])same++;
                if(same==1)unique.Add(elevators[i]);
            }
            peers.AddRange(session.Peers);
            foreach(var pair in peers)
            {
                if(now-pair.Value.LastSeen>3000 || !(HostUrgentStates(pair.Value)?due:regular))continue;
                foreach(var elevator in unique)
                {
                    if(!session.Latest.TryGetValue(ElevatorTrack(elevator),out var state))continue;
                    var peer=pair.Value;var motion=new ElevatorMotion(state);
                    if(!ElevatorStateDue(peer,state,motion,now))continue;
                    state.Token=peer.Token;StampElevatorRequest(session,peer,state);
                    if(ElevatorSendPeer(net,pair.Key,peer,state)){peer.SentStates[state.Track]=(motion,now);CompleteElevatorRequest(session,state);}
                    state.Request=0;
                }
            }
        }
        finally
        {
            peers.Clear();session.SendPeers=peers;unique.Clear();session.SendUnique=unique;tracks.Clear();session.SendTracks=tracks;
        }
    }
    // ---- U11 (A) client side: RIDE sender and ride log (game thread, from the elevator pump) ----
    static void TryPumpElevatorRide(NetNode net,ElevatorSession session,Level level,long now)
    {if(!ElevatorRideReady())return;try{PumpElevatorRide(net,session,level,now);}catch(Exception e){ElevatorRideFault(e);}}
    // The lift the local hero stands on (a SimpleElevator first), with the number of SimpleElevators that pass the test.
    // The same test as BeforeElevatorPhysics (Alpha1 Elevators.cs:202-204), every frame, on every lift of the level.
    static Elevator FindRiddenElevator(Level level,long now,out int supported)
    {
        var hero=ModEntry.me;Elevator ridden=null;supported=0;
        if(hero==null || hero.destroyed || hero.life<=0 || hero._level?.HashlinkPointer!=level.HashlinkPointer || LocalElevatorPlayerDowned())return null;
        double foot=(hero.cy+hero.yr)*24,vy=hero.dy+hero.bdy;
        foreach(var lift in ElevatorRideCandidates(level,now))
        {
            if(!CoopSyncFixesElevatorRide.RiderOn(hero.cx,foot,vy,lift.cx,lift.cWid,(lift.cy+lift.yr)*24))continue;
            bool simple=IsSupportedElevator(lift);if(simple)supported++;
            if(ridden==null || simple && !IsSupportedElevator(ridden))ridden=lift;
        }
        return ridden;
    }
    static bool HostRideNegotiated(ElevatorPeer peer)=>ElevatorRideReady() && !ElevatorRideAdvertisementFailed &&
        peer.Connection!=null && ElevatorRideOffers.TryGetValue(peer.Connection,out _);
    static int HostRideAction(ElevatorPeer peer,string track,long now)
    {
        if(track==null && peer.SentRideTrack==null || now-peer.LastSeen>3000 || !HostRideNegotiated(peer))
            return CoopSyncFixesElevatorRide.SendNone;
        return CoopSyncFixesElevatorRide.SendAction(track,peer.SentRideTrack,now,peer.SentRideAt);
    }
    static void TryObserveHostElevatorRide(NetNode net,ElevatorSession session,Level level,long now,bool live)
    {
        if(!ElevatorRideReady())return;
        try
        {
            var ridden=FindRiddenElevator(level,now,out var supported);
            ObserveElevatorRideEpisode(session,ridden,level,now,ridden==null?null:IsSupportedElevator(ridden)?"host-authority":"unsupported-type");
            // Observation uses the rider cache even between subscriptions. Only a send needs the track index.
            if(!live)return;
            string track=supported==1?ElevatorTrack(ridden):null;
            if(track!=null && UniqueSimpleElevator(level,track)?.HashlinkPointer!=ridden.HashlinkPointer)track=null;
            foreach(var pair in session.Peers)
            {
                var peer=pair.Value;
                var action=HostRideAction(peer,track,now);
                if(action==CoopSyncFixesElevatorRide.SendNone)continue;
                var report=new ElevatorMessage{Track=track??peer.SentRideTrack,Sequence=++session.RideSequence};
                StampElevator(report,session,"RIDE",peer.Token);
                if(action==CoopSyncFixesElevatorRide.SendOn)
                {
                    var hero=ModEntry.me;
                    report.Ride=1;report.Offset=(hero.cx+hero.xr-ridden.cx-ridden.xr)*24;
                }
                if(ElevatorSendPeer(net,pair.Key,peer,report))
                {peer.SentRideTrack=track;peer.SentRideAt=now;}
            }
        }
        catch(Exception e){ElevatorRideFault(e);}
    }
    static void PumpElevatorRide(NetNode net,ElevatorSession session,Level level,long now)
    {
        var hero=ModEntry.me;var ridden=FindRiddenElevator(level,now,out var supported);
        bool negotiated=session.RemoteRide && session.WelcomeAccepted && session.RemoteEpoch>0 && session.RemoteBoot!=null;
        string track=ridden!=null && supported==1 && IsSupportedElevator(ridden)?ElevatorTrack(ridden):null;
        // The host's copy of an own lift can be anywhere. He must not draw this player on it.
        bool own=OwnElevator(session,track);if(own)negotiated=false;
        ObserveElevatorRideEpisode(session,ridden,level,now,ridden==null?null:!IsSupportedElevator(ridden)?"unsupported-type":supported!=1?"ambiguous":
            own?"own":!session.RemoteRide?"host-without-csfelev2":negotiated?"ride":"not-subscribed");
        var action=CoopSyncFixesElevatorRide.SendAction(negotiated?track:null,session.RideTrack,now,session.LastRideSend);
        if(action==CoopSyncFixesElevatorRide.SendOn)
        {
            ElevatorSendHost(net,new ElevatorMessage{Kind="RIDE",Token=session.Token,Floor=session.Floor,Boot=session.RemoteBoot,Epoch=session.RemoteEpoch,Track=track,
                Ride=1,Offset=(hero.cx+hero.xr-ridden.cx-ridden.xr)*24,Sequence=++session.RideSequence});
            session.RideTrack=track;session.LastRideSend=now;ElevatorRideSent++;
        }
        else if(action==CoopSyncFixesElevatorRide.SendOff)
        {
            ElevatorSendHost(net,new ElevatorMessage{Kind="RIDE",Token=session.Token,Floor=session.Floor,Boot=session.RemoteBoot,Epoch=session.RemoteEpoch,Track=session.RideTrack,
                Ride=0,Sequence=++session.RideSequence});
            session.RideTrack=null;session.LastRideSend=now;ElevatorRideSent++;
        }
    }
    static void ObserveElevatorRideEpisode(ElevatorSession session,Elevator ridden,Level level,long now,string sync)
    {
        var lift=ridden?.HashlinkPointer??IntPtr.Zero;
        if(lift!=IntPtr.Zero && lift==session.RideLogLift && level.HashlinkPointer==session.RideLogLevel)
        {
            if(CoopSyncFixesElevatorRide.LiftMoving((ridden.cy+ridden.yr)*24,ridden.ty,ridden.dy,ridden.bdy))session.RideLogMoved=true;
            return;
        }
        if(session.RideLogLift!=IntPtr.Zero)StopElevatorRideEpisode(session,now);
        if(ridden!=null)StartElevatorRideEpisode(session,lift,level.HashlinkPointer,now,ridden.GetType().FullName,level.map?.id?.ToString(),ElevatorTrack(ridden),sync);
    }
    static void StopElevatorRideEpisode(ElevatorSession session,long now)
    {
        session.RideLogLift=session.RideLogLevel=IntPtr.Zero;
        // (B) evidence without a probe (two-PC playtest): the client's STATEs of this ride, skipped ones, the largest error
        // and the error histogram delta (|px| <=1/3/6/12/24/48/more). All zero on the host (it never applies a STATE).
        var buckets=new long[ElevatorStateErrorBuckets.Length];
        for(int i=0;i<buckets.Length;i++)buckets[i]=ElevatorStateErrorBuckets[i]-(session.RideLogBuckets!=null && i<session.RideLogBuckets.Length?session.RideLogBuckets[i]:0);
        LogElevatorRide("[CoopSyncFixes] Elevator ride stop type={Type} level={Level} track={Track} seconds={Seconds} moved={Moved} rideMessages={Sent} states={States} skipped={Skipped} maxErrorPx={MaxError} errors={Buckets}",
            session.RideLogType,session.RideLogLevelId,session.RideLogTrack,Math.Round((now-session.RideLogStart)/1000.0,1),session.RideLogMoved,ElevatorRideSent-session.RideLogSent,
            ElevatorAppliedStates-session.RideLogApplied,ElevatorDeadbandSkips-session.RideLogSkipped,Math.Round(ElevatorStateErrorRideMax,1),string.Join("/",buckets));
    }
    static void StartElevatorRideEpisode(ElevatorSession session,IntPtr lift,IntPtr level,long now,string type,string levelId,string track,string sync)
    {
        session.RideLogLift=lift;session.RideLogLevel=level;
        session.RideLogType=type;session.RideLogLevelId=levelId;session.RideLogTrack=track;
        session.RideLogStart=now;session.RideLogMoved=false;session.RideLogSent=ElevatorRideSent;
        session.RideLogApplied=ElevatorAppliedStates;session.RideLogSkipped=ElevatorDeadbandSkips;session.RideLogBuckets=(long[])ElevatorStateErrorBuckets.Clone();ElevatorStateErrorRideMax=0;
        LogElevatorRide("[CoopSyncFixes] Elevator ride start type={Type} level={Level} track={Track} sync={Sync}",session.RideLogType,session.RideLogLevelId,session.RideLogTrack,sync);
    }
    // ---- RIDE acceptance (pump) and remote avatar presentation (ReceiveGhostCoords postfix) ----
    static void TryAcceptElevatorRide(ElevatorSession session,ElevatorMessage message,object connection,Level level)
    {
        try
        {
            if(!session.Peers.TryGetValue(message.Sender,out var peer) || !ReferenceEquals(connection,peer.Connection) || peer.Token!=message.Token ||
                message.BuildSerial!=peer.BuildSerial || Environment.TickCount64-peer.LastSeen>3000 || message.Boot!=session.Boot || message.Epoch!=session.Epoch ||
                !CoopSyncFixesElevatorRide.ValidRide(message.Track,message.Ride,message.Offset,message.Sequence) || message.Sequence<=peer.LastRide)
            {ElevatorRideRejected++;return;}
            ElevatorRideAccepted++;
            ApplyElevatorRide(peer,message,level);
        }
        catch(Exception e){ElevatorRideFault(e);}
    }
    static bool TryAcceptHostElevatorRide(ElevatorSession session,ElevatorMessage message,bool isHost,Level level,long now)
    {
        try
        {
            // ReadElevatorWire checked the active connection nonce and set Sender from the transport.
            // A guest has exactly one remote lift reporter. Its sequence is independent of STATE and local RIDE.
            if(isHost || message.Sender!=1 || message.Kind!="RIDE" || !GuestElevatorKind(session,message.Kind) ||
                !FreshElevatorMessage(message,now) || message.Token!=session.Token || message.Floor!=session.Floor ||
                message.BuildSerial!=session.LocalBuildSerial || session.RemoteEpoch<=0 || message.Epoch!=session.RemoteEpoch ||
                session.LastAck<=0 || now<session.LastAck || now-session.LastAck>3000 ||
                session.RemoteBoot==null || message.Boot!=session.RemoteBoot ||
                !CoopSyncFixesElevatorRide.ValidRide(message.Track,message.Ride,message.Offset,message.Sequence))return false;
            if(!session.Peers.TryGetValue(1,out var host))session.Peers[1]=host=new ElevatorPeer();
            if(message.Sequence<=host.LastRide)return false;
            ApplyElevatorRide(host,message,level);
            return true;
        }
        catch(Exception e){ElevatorRideFault(e);return false;}
    }
    static void ApplyElevatorRide(ElevatorPeer peer,ElevatorMessage message,Level level)
    {
        peer.LastRide=message.Sequence;
        if(message.Ride==1)
        {
            if(peer.RidePresenting && peer.RideTrack!=message.Track)EndElevatorRidePresentation(message.Sender,peer,level,"track");
            peer.RideTrack=message.Track;peer.RideOn=true;peer.RideOffset=message.Offset;peer.RideAt=message.ReceivedAt;
        }
        else
        {
            if(peer.RidePresenting)EndElevatorRidePresentation(message.Sender,peer,level,"off");
            peer.RideOn=false;
        }
    }
    static void AfterReceiveGhostCoords()
    {
        if(!ElevatorRideReady())return;
        try{PresentElevatorRiders();}catch(Exception e){ElevatorRideFault(e);}
    }
    static void PresentElevatorRiders()
    {
        var net=ModEntry._net;if(net==null || !ElevatorSessions.TryGetValue(net,out var session) || session.Peers.Count==0)return;
        var level=ModEntry.me?._level;
        if(!CurrentElevatorNode(net) || level?.map==null || session.Pointer!=level.HashlinkPointer ||
            !net.IsHost && (net.id<=1 || !GuestElevatorKind(session,"RIDE") || session.Build!=CsfMobLive.LevelIdentityGeneration()))
        {
            if(!net.IsHost && session.Peers.TryGetValue(1,out var host))
            {
                host.RideOn=false;
                if(host.RidePresenting)EndElevatorRidePresentation(1,host,null,"level");
            }
            return;
        }
        var now=Environment.TickCount64;
        foreach(var pair in session.Peers)
        {
            var peer=pair.Value;
            if(!net.IsHost && pair.Key!=1)continue;
            if(!peer.RideOn || !CoopSyncFixesElevatorRide.RideFresh(now,peer.RideAt) || !net.IsHost && OwnElevator(session,peer.RideTrack))
            {ElevatorRideReportAgeMs=-1;if(peer.RidePresenting)EndElevatorRidePresentation(pair.Key,peer,level,peer.RideOn?"stale":"off");continue;}
            if(!peer.RidePresenting)
            {
                net.SetPositionLift(pair.Key,true);
                peer.RidePresenting=true;peer.RidePinned=0;peer.RideMaxCorrection=0;peer.RideLastMoving=0;peer.RideStartedAt=now;peer.RideMaxAge=0;peer.RideMaxHold=0;
                LogElevatorRide("[CoopSyncFixes] Elevator ride presentation start peer={Peer} type={Type} level={Level} track={Track}",
                    pair.Key,typeof(SimpleElevator).FullName,level.map.id?.ToString(),peer.RideTrack);
            }
            var age=now-peer.RideAt;ElevatorRideReportAgeMs=age;
            if(PinElevatorRider(net,level,pair.Key,peer,now))
            {
                peer.RidePinned++;ElevatorRidePinnedFrames++;
                if(age>peer.RideMaxAge)peer.RideMaxAge=age;if(age>ElevatorRideMaxReportAgeMs)ElevatorRideMaxReportAgeMs=age;
            }
            else
            {
                peer.RideDrawHeight=default;
                net.ReleasePositionPin(pair.Key);
                if(!net.IsHost && !peer.RideOn)EndElevatorRidePresentation(pair.Key,peer,level,"track");
                ElevatorRideHeldFrames++;
            }
        }
    }
    static bool PinElevatorRider(NetNode net,Level level,int id,ElevatorPeer peer,long now)
    {
        Elevator lift=null;
        if(net.IsHost)
        {
            int count=0;
            foreach(var e in ElevatorRideCandidates(level,now))if(IsSupportedElevator(e) && ElevatorTrack(e)==peer.RideTrack){lift=e;count++;}
            if(count!=1)return false;
        }
        else
        {
            lift=UniqueSimpleElevator(level,peer.RideTrack);
            if(lift==null){peer.RideOn=false;return false;}
        }
        double liftFoot=(lift.cy+lift.yr)*24;
        if(!FiniteElevator(liftFoot))return false;
        bool moving=CoopSyncFixesElevatorRide.LiftMoving(liftFoot,lift.ty,lift.dy,lift.bdy);if(moving)peer.RideLastMoving=now;
        // The outer bound first (the longest, unsettled stop hold), before any reflection or lock.
        if(!CoopSyncFixesElevatorRide.PinWindow(moving,now,peer.RideLastMoving,false))return false;
        if(ElevatorRideTransitionActive() || ElevatorRideCreationBlocked())return false;
        if(!ReadElevatorRemotePosition(net,id,out _,out _,out var x,out var y,out var remoteLevel,out var life))return false;
        var levelId=level.map.id?.ToString();
        if(life<=0 || remoteLevel!=levelId || RemoteElevatorPlayerDowned(id,levelId))
        {
            if(!net.IsHost)peer.RideOn=false;
            return false;
        }
        if(!CoopSyncFixesElevatorRide.RemoteOnLift(x,y,lift.cx,lift.cWid,lift.yTop,lift.yBottom))return false;
        // After the host lift stopped: hold at least StopHoldMs, and on until the partner's own POS stands on the platform
        // (its lift arrives one or two hops later, more after a stall of its game), so the release never shows a drop.
        if(!CoopSyncFixesElevatorRide.PinWindow(moving,now,peer.RideLastMoving,CoopSyncFixesElevatorRide.Settled(y,liftFoot)))return false;
        if(!moving && now-peer.RideLastMoving>peer.RideMaxHold)peer.RideMaxHold=now-peer.RideLastMoving;
        if(!ElevatorRideClientIndex(net.id,id,out var slot) || slot<0 || slot>=ModEntry.clients.Length)return false;
        var ghost=ModEntry.clients[slot];
        if(ghost==null || ghost.destroyed || ghost.life<=0 || ghost._level?.HashlinkPointer!=level.HashlinkPointer)return false;
        // Keep the native body's pin and the raw POS X. Only the drawn Y is blended between local lift steps.
        var target=CoopSyncFixesElevatorRide.PinnedY(liftFoot);var before=(ghost.cy+ghost.yr)*24;
        var drawTime=ModEntry.FrameTicks??net.MotionNow();
        var drawFoot=peer.RideDrawHeight.Sample(drawTime,ModEntry.BootFrame,lift.HashlinkPointer,ghost.HashlinkPointer,liftFoot);
        ghost.setPosPixel(x,target);
        ModEntry.PlaceMotionSprite(net,id,ghost,drawTime,x,CoopSyncFixesElevatorRide.PinnedY(drawFoot),0,false,true);
        var correction=Math.Abs(target-(y-CoopSyncFixesElevatorRide.PinLiftPx));if(correction>peer.RideMaxCorrection)peer.RideMaxCorrection=correction;
        if(Math.Abs(before-target)>0.01)ElevatorRideHeadDirty(slot,true);
        return true;
    }
    static void EndElevatorRidePresentation(int id,ElevatorPeer peer,Level level,string reason)
    {
        ModEntry._net?.SetPositionLift(id,false);
        peer.RidePresenting=false;
        peer.RideDrawHeight=default;
        // maxReportAgeMs: the oldest RIDE report a pinned frame relied on (a partner stall shows here before it shows as
        // reason=stale); maxHoldMs: the longest pin after the host lift stopped (the partner's arrival lag).
        LogElevatorRide("[CoopSyncFixes] Elevator ride presentation stop peer={Peer} level={Level} track={Track} reason={Reason} seconds={Seconds} pinnedFrames={Pinned} maxCorrectionPx={Max} maxReportAgeMs={Age} maxHoldMs={Hold}",
            id,level?.map?.id?.ToString(),peer.RideTrack,reason,Math.Round((Environment.TickCount64-peer.RideStartedAt)/1000.0,1),peer.RidePinned,Math.Round(peer.RideMaxCorrection,1),peer.RideMaxAge,peer.RideMaxHold);
    }

    // ---- gc-opt P04: what the elevator code keeps between calls (PATTERN.md: nested Csf* holders, no outer member) ----
    // A kept text is handed out only while every value it was made from is the same, compared by value on every call;
    // int and long texts depend on nothing else but NumberFormatInfo.CurrentInfo.NegativeSign (Int32/Int64.ToString()),
    // which is part of the comparison. Entries are immutable and published whole, so racing threads only build twice.
    private sealed class CsfElevatorFloor
    {
        internal readonly Guid Session;internal readonly long Run;internal readonly int Sequence,Seed,Token;internal readonly string Map,Negative,Text;
        internal CsfElevatorFloor(Guid session,long run,int sequence,string map,int seed,int token,string negative,string text)
        {Session=session;Run=run;Sequence=sequence;Map=map;Seed=seed;Token=token;Negative=negative;Text=text;}
    }
    private static class CsfElevatorFloors
    {
        internal static readonly CsfElevatorFloor[] Last=new CsfElevatorFloor[2];   // [0] host, [1] client
        internal static string Text(int slot,Guid session,long run,int sequence,string map,int seed,int token)
        {
            var negative=System.Globalization.NumberFormatInfo.CurrentInfo.NegativeSign;
            var last=System.Threading.Volatile.Read(ref Last[slot]);
            if(last!=null && last.Session==session && last.Run==run && last.Sequence==sequence && last.Seed==seed && last.Token==token &&
                string.Equals(last.Map,map,StringComparison.Ordinal) && string.Equals(last.Negative,negative,StringComparison.Ordinal))return last.Text;
            // The text of the old expression: Guid "D", the numbers with ToString(), a null map id as nothing.
            var text=session.ToString()+":"+run.ToString()+":"+sequence.ToString()+":"+map+":"+BitConverter.DoubleToInt64Bits(seed).ToString()+":"+token.ToString();
            System.Threading.Volatile.Write(ref Last[slot],new CsfElevatorFloor(session,run,sequence,map,seed,token,negative,text));
            return text;
        }
    }
    private sealed class CsfElevatorTrack
    {
        internal readonly int Left,Right,Top,Bottom,Width;internal readonly string Negative,Text;
        internal CsfElevatorTrack(int left,int right,int top,int bottom,int width,string negative,string text)
        {Left=left;Right=right;Top=top;Bottom=bottom;Width=width;Negative=negative;Text=text;}
    }
    private static class CsfElevatorTracks
    {
        internal static readonly CsfElevatorTrack[] Slots=new CsfElevatorTrack[64];
        internal static string Text(int left,int right,int top,int bottom,int width)
        {
            var negative=System.Globalization.NumberFormatInfo.CurrentInfo.NegativeSign;
            var slot=(int)(((uint)left*2654435761u^(uint)right*2246822519u^(uint)top*3266489917u^(uint)bottom*668265263u^(uint)width*374761393u)>>26);
            var known=System.Threading.Volatile.Read(ref Slots[slot]);
            if(known!=null && known.Left==left && known.Right==right && known.Top==top && known.Bottom==bottom && known.Width==width &&
                string.Equals(known.Negative,negative,StringComparison.Ordinal))return known.Text;
            var text=left+":"+right+":"+top+":"+bottom+":"+width;   // the old ElevatorTrack expression
            System.Threading.Volatile.Write(ref Slots[slot],new CsfElevatorTrack(left,right,top,bottom,width,negative,text));
            return text;
        }
    }
    // Boxes of small ints for the non-generic dictionary lookups (IDictionary.Contains / [key] unbox the key and keep nothing).
    private static class CsfElevatorBoxes
    {
        internal static readonly object[] Small=Make();
        private static object[] Make(){var all=new object[256];for(int i=0;i<all.Length;i++)all[i]=i;return all;}
        internal static object Int(int value)=>(uint)value<(uint)Small.Length?Small[value]:value;
    }
    // The fields of NetNode.RemotePlayerState that ReadElevatorRemotePosition reads (sealed class: the value type of _remotes).
    private static class CsfElevatorRemote
    {
        internal static readonly Func<object,object> Sync=CsfStubs.Reader<object>(typeof(NetNode),"_sync");
        internal static readonly Func<object,System.Collections.IDictionary> Remotes=CsfStubs.Reader<System.Collections.IDictionary>(typeof(NetNode),"_remotes");
        private static readonly Type State=typeof(NetNode).GetNestedType("RemotePlayerState",BindingFlags.NonPublic)??throw new TypeLoadException("NetNode.RemotePlayerState");
        internal static readonly Func<object,bool> HasRemote=CsfStubs.Reader<bool>(State,"HasRemote"),HasPosition=CsfStubs.Reader<bool>(State,"HasPosition"),HasRoom=CsfStubs.Reader<bool>(State,"HasRoom");
        internal static readonly Func<object,long> LastPositionSequence=CsfStubs.Reader<long>(State,"LastPositionSequence");
        internal static readonly Func<object,double> X=CsfStubs.Reader<double>(State,"X"),Y=CsfStubs.Reader<double>(State,"Y");
        internal static readonly Func<object,string> LevelId=CsfStubs.Reader<string>(State,"LevelId"),RoomLevelId=CsfStubs.Reader<string>(State,"RoomLevelId");
        internal static readonly Func<object,int?> RoomId=CsfStubs.Reader<int?>(State,"RoomId");
        internal static readonly Func<object,int> Life=CsfStubs.Reader<int>(State,"Life");
    }
    // HandshakeComplete of the two connection classes of NetNode (sealed; property getters through their entry points, a
    // getter's exception inside TargetInvocationException as PropertyInfo.GetValue gave it).
    private static class CsfElevatorConnections
    {
        internal static readonly Func<object,bool> ClientReady=CsfStubs.Reader<bool>(Connection("ClientConnection"),"HandshakeComplete");
        internal static readonly Func<object,bool> SteamReady=CsfStubs.Reader<bool>(Connection("SteamClientConnection"),"HandshakeComplete");
        private static Type Connection(string name)=>typeof(NetNode).GetNestedType(name,BindingFlags.NonPublic)??throw new TypeLoadException("NetNode."+name);
    }
    private static class CsfElevatorMod
    {
        internal static readonly Func<object,Dictionary<int,ModEntry.RemoteDownedState>> Downed=
            CsfStubs.Reader<Dictionary<int,ModEntry.RemoteDownedState>>(typeof(ModEntry),"_remoteDowned");
        internal static readonly Func<bool> LocalPlayerDowned=CsfStubs.Typed<Func<bool>>(typeof(ModEntry),"IsLocalPlayerDowned");
    }
}

// Pure rules of the U11 elevator fix (PLAN-ALPHA2.md issue 4): the RIDE presentation (A), the client STATE deadband and
// its error histogram (B) and the optional +csfelev2 handshake token (SRC also held the IL pins of the base-mod methods RIDE
// patches or calls; M1 deleted them, :818-822, gap G10-B12-3). Primitives only (no game, mod or Harmony type), so
// alpha2-elevator\Test-Managed.ps1 checks them, and its mutants, without a game. Internal and part-prefixed (gate G3).
internal static class CoopSyncFixesElevatorRide
{
    public const string Token="+csfelev2";
    // A RIDE "on" report stays valid this long after it arrived: the bound FreshElevatorMessage already puts on every
    // non-SUB elevator message (an older one is dropped from the queue anyway). The plan proposed 250 ms, the first U11
    // build 400 ms; the first native run (a2-U11-elevator-2) dropped the pin mid-ride ("reason=stale", up to 130 px for 1-5
    // frames) even without injected delay, because the partner's game stalls 300-500 ms at times: then neither its RIDE
    // nor its POS moves. That is exactly when the pin is needed: when it resumes, its own lift snaps to the host STATE and
    // its hero rides along, so the host platform is where it will be. Every pinned frame is still bounded by the per-frame
    // gates (host lift moving or in its stop hold, partner POS on that lift's columns and in its shaft, alive, not downed,
    // same level, no ghost transition), and the explicit RIDE off (same ordered stream as POS) still ends a ride at once.
    public const long FreshMs=1500;
    public const long SendIntervalMs=100;     // the client repeats RIDE about 10 times per second while it rides
    public const long StopHoldMs=600;         // the pin outlives the host lift's stop at least by two hops plus jitter ...
    public const long StopHoldMaxMs=1500;     // ... and until the partner's own POS stands on the platform, at most this long
    public const long RescanMs=2000;          // rider-test lift list rebuild period (lifts are level geometry)
    public const double FootTolerancePx=2;    // rider test: feet within 2 px of the platform top (Alpha1 Elevators.cs:204)
    public const double PinLiftPx=0.2;        // the base mod draws a partner 0.2 px above its POS (release IL 37509-37512)
    public const double DeadbandFloorPx=6;    // plan: skip STATEs with an error of 6 px or less ...
    public const double DeadbandStepMarginPx=2;  // ... widened to one native tick of the moving lift (+2 px)
    public const double DeadbandCapPx=24;     // never more than one cell
    public const int FaultLimit=3;
    public const int ErrorBucketCount=7;      // |error| <=1, <=3, <=6, <=12, <=24, <=48, more (or not finite) px
    public const int LogBurst=20;
    public const long LogWindowMs=60000;
    public const int SendNone=0,SendOn=1,SendOff=2;
    public const int HostDrop=0,HostSub=1,HostAct=2,HostRide=3;

    // The rider test of Alpha1 Elevators.cs:202-204: the hero's cell column lies on the platform, its feet are within
    // 2 px of the platform top, and it is not moving up (no jump).
    public static bool RiderOn(int heroCx,double heroFoot,double heroVy,int liftCx,int liftWidth,double liftFoot)=>
        heroCx>=liftCx-liftWidth*.5 && heroCx<liftCx+liftWidth*.5 && Math.Abs(heroFoot-liftFoot)<=FootTolerancePx && heroVy>=0;
    public static bool RideFresh(long now,long receivedAt)=>receivedAt>0 && now>=receivedAt && now-receivedAt<=FreshMs;
    public static bool LiftMoving(double foot,double ty,double dy,double bdy)=>Math.Abs(foot-ty)>0.5 || Math.Abs(dy+bdy)>0.05;
    // While the host lift moves; after its stop StopHoldMs, or up to StopHoldMaxMs while the partner's POS has not yet
    // settled on the platform (its arrival lag; also hides a late STATE's one-tick arrival bounce of its lift).
    public static bool PinWindow(bool moving,long now,long lastMoving,bool settled)=>
        moving || lastMoving>0 && now>=lastMoving && now-lastMoving<=(settled?StopHoldMs:StopHoldMaxMs);
    // The partner's reported feet stand on the platform top (the rider test's 2 px).
    public static bool Settled(double remoteFoot,double liftFoot)=>Finite(remoteFoot) && Finite(liftFoot) && Math.Abs(remoteFoot-liftFoot)<=FootTolerancePx;
    // The partner's POS lies on the platform's columns (same margin as the ACT check) and inside the shaft (+-2 cells).
    public static bool RemoteOnLift(double x,double y,int liftCx,int liftWidth,int yTop,int yBottom)=>
        Finite(x) && Finite(y) && x>=(liftCx-liftWidth*.5-.35)*24 && x<(liftCx+liftWidth*.5+.35)*24 && y>=(yTop+1.0)*24-48 && y<=(yBottom+1.0)*24+48;
    // Where the partner must be for the host to start its resting lift for it: within 48 px of the platform (Alpha1). With
    // +liftreq1 (B59) its own lift may have carried it on while the ACT was under way, but never into the half of the other end.
    public static bool RemoteAtLift(bool requests,double x,double y,int liftCx,int liftWidth,double liftFoot,int yTop,int yBottom)
    {
        if(!(x>=(liftCx-liftWidth*.5-.35)*24 && x<(liftCx+liftWidth*.5+.35)*24))return false;
        double middle=(yTop+yBottom+2)*12.0;
        return Math.Abs(y-liftFoot)<=48 || requests && RemoteOnLift(x,y,liftCx,liftWidth,yTop,yBottom) && (y-middle)*(liftFoot-middle)>0;
    }
    // A guest who rode here while the host was away stands at the other end (LIFTA). The host's empty lift may come to him, but not
    // while the host is in the shaft.
    public static bool RemoteMayStart(bool requests,bool occupied,double x,double y,int liftCx,int liftWidth,double liftFoot,int yTop,int yBottom)=>
        RemoteAtLift(requests,x,y,liftCx,liftWidth,liftFoot,yTop,yBottom) ||
        requests && !occupied && RemoteAtLift(false,x,y,liftCx,liftWidth,(yTop+yBottom+2)*24-liftFoot,yTop,yBottom);
    // B59: a STATE takes the rider more than the rider test's 2 px against the trip. A lift on its way back has no direction of
    // its own, so there the host's counts.
    public static bool BackSnap(double error,int liftDir,int stateDir)=>error*(liftDir!=0?liftDir:stateDir)<-FootTolerancePx;
    public static double PinnedY(double liftFoot)=>liftFoot-PinLiftPx;

    // The local lift remains authoritative. Draw each observed step over one physics tick, with no
    // extrapolation off the platform. Replay, collision and stop-hold all keep using its exact native Y.
    internal struct DrawHeight
    {
        private static readonly double Tick = System.Diagnostics.Stopwatch.Frequency / 30.0;
        private const double MaxStep = 24, MaxLag = 12;
        private IntPtr _lift, _rider;
        private long _frame, _time, _stepAt;
        private double _from, _foot;

        internal double Sample(long now, long frame, IntPtr lift, IntPtr rider, double foot)
        {
            if (lift == IntPtr.Zero || lift != _lift || rider != _rider || frame < _frame || frame - _frame > 1 ||
                now < _time || now - _time > 3 * Tick || Math.Abs(foot - _foot) > MaxStep)
            {
                _lift = lift;
                _rider = rider;
                _from = _foot = foot;
                _stepAt = now;
            }
            else if (foot != _foot)
            {
                // Begin at the current draw, limiting any residual after a short frame or multi-step update.
                _from = Math.Clamp(At(now), foot - MaxLag, foot + MaxLag);
                _foot = foot;
                _stepAt = now;
            }
            _frame = frame;
            _time = now;
            return At(now);
        }

        private readonly double At(long now) => _foot + (_from - _foot) * (1 - Math.Min(1, (now - _stepAt) / Tick));
    }

    // Client: RIDE on every SendIntervalMs while riding (and at once on a new track), one RIDE off when the ride ends.
    public static int SendAction(string track,string lastTrack,long now,long lastSend)
    {
        if(track!=null)return track!=lastTrack || now<lastSend || now-lastSend>=SendIntervalMs?SendOn:SendNone;
        return lastTrack!=null?SendOff:SendNone;
    }
    public static int HostKind(string kind,bool rideReady)=>kind=="SUB"?HostSub:kind=="ACT"?HostAct:kind=="RIDE" && rideReady?HostRide:HostDrop;
    public static bool ValidRide(string track,int ride,double offset,long sequence)=>
        sequence>0 && (ride==0 || ride==1) && Finite(offset) && Math.Abs(offset)<=24*64 && ValidTrack(track);
    // xLeft:xRight:yTop:yBottom:cWid exactly as ElevatorTrack prints it.
    public static bool ValidTrack(string track)
    {
        if(string.IsNullOrEmpty(track) || track.Length>200)return false;
        var parts=track.Split(':');if(parts.Length!=5)return false;
        var v=new int[5];
        for(int i=0;i<5;i++)if(!int.TryParse(parts[i],System.Globalization.NumberStyles.AllowLeadingSign,System.Globalization.CultureInfo.InvariantCulture,out v[i]))return false;
        return v[0]<=v[1] && v[2]<=v[3] && v[4]>0 && v[4]<=100 && track==v[0]+":"+v[1]+":"+v[2]+":"+v[3]+":"+v[4];
    }
    // (B) Skip a STATE that repeats the running motion (same track, direction and target) and is off by at most the
    // deadband: 6 px, or one native tick of the lift plus 2 px when that is larger (tick-phase jitter), at most one cell.
    public static double DeadbandPx(double liftVelocity)=>Math.Min(DeadbandCapPx,Math.Max(DeadbandFloorPx,Math.Abs(liftVelocity)*24+DeadbandStepMarginPx));
    public static bool SkipState(string stateTrack,string liftTrack,int stateMoveDir,int liftMoveDir,double stateTy,double liftTy,double errorPx,double liftVelocity)=>
        stateTrack!=null && stateTrack==liftTrack && stateMoveDir==liftMoveDir && stateTy==liftTy && Finite(errorPx) && Finite(liftVelocity) &&
        Math.Abs(errorPx)<=DeadbandPx(liftVelocity);
    public static int ErrorBucket(double absPx)=>!(absPx<=48)?6:absPx<=1?0:absPx<=3?1:absPx<=6?2:absPx<=12?3:absPx<=24?4:5;
    public static bool FaultTrips(int faults)=>faults>=FaultLimit;
    public static bool LogAllowed(long now,ref long windowStart,ref int used)
    {
        if(windowStart==0 || now<windowStart || now-windowStart>=LogWindowMs){windowStart=now;used=0;}
        if(used>=LogBurst)return false;
        used++;return true;
    }
    // ---- optional capability token (third '|' field of HELLO/WELCOME) ----
    // Index of the one complete "+csfelev2" in a build field, or -1: absent, repeated, or only a longer token such as
    // "+csfelev20". A token that is not exactly one complete occurrence is left in place for the strict validators.
    public static int TokenIndex(string build)
    {
        if(build==null)return -1;
        int at=build.IndexOf(Token,StringComparison.Ordinal);
        if(at<0 || at+Token.Length<build.Length && build[at+Token.Length]!='+')return -1;
        return build.IndexOf(Token,at+Token.Length,StringComparison.Ordinal)>=0?-1:at;
    }
    public static bool HasToken(string line)
    {
        var parts=(line??"").TrimEnd('\r','\n').Split('|');
        return parts.Length==3 && TokenIndex(parts[2])>=0;
    }
    public static bool TryStripToken(ref string line)
    {
        var parts=(line??"").TrimEnd('\r','\n').Split('|');if(parts.Length!=3)return false;
        int at=TokenIndex(parts[2]);if(at<0)return false;
        parts[2]=parts[2].Remove(at,Token.Length);line=string.Join("|",parts);return true;
    }
    public static string AppendToken(string line)=>(line??"").TrimEnd('\r','\n')+Token+"\n";
    // M1 PIN (migration design 2.1 row 19; port review 6 P2): the IL pin table Pins (7 release bodies, IL length and SHA-256)
    // and PinMatches, which read GetILAsByteArray results (G6 forbids both the 64-hex literals and GetILAsByteArray), are
    // deleted with their two call sites (InitializeElevatorProtocol, InitializeElevatorRide). The 7 bodies are TwinCells.dll's
    // own legacy code now: G-IL -Scope legacy pins them against the release (M0b changed 4 of them on purpose). These comment
    // lines keep the SRC line numbers.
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
    static bool Finite(double value)=>!double.IsNaN(value) && !double.IsInfinity(value);
}
