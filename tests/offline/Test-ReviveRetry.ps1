# Built-DLL replay. A transportless node, a controlled frame clock and stubs
# at the native input, corpse, payment, teardown and send boundaries.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll=(Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "ReviveRetry SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
# The automatic resend is an additional part 29 dependency outside the original M1 patch map.
# Use the same token-independent G-PATCH hash and fail on a missing or duplicate pin.
$caller='DeadCellsMultiplayerMod.ModEntry::RetryReviveHold|Void(NetNode,Int64)'
$prefix="# G-PATCH -PinHash`t"
$pin=@(Get-Content -LiteralPath "$root/build/legacy-pins.tsv" | Where-Object {
    $_.StartsWith("$prefix$caller`t",[StringComparison]::Ordinal)
})
$actual=& "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File "$root/build/gates/G-PATCH.ps1" -Build $Build -RefDir $RefDir -PinHash $caller
if($LASTEXITCODE -ne 0 -or $pin.Count -ne 1 -or $pin[0] -cne "$prefix$actual"){
    throw "G-PATCH RetryReviveHold mismatch. Expected $pin, got $actual"
}
Write-Output "G-PATCH -PinHash PASS $actual"
$work=[IO.Directory]::CreateTempSubdirectory('tc-revive-').FullName
$env:DCCM_OverridePath_CORE_ROOT="$work/coremod"
$refs=foreach($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil'){
    $path=Join-Path $RefDir "$name.dll"
    $null=[Reflection.Assembly]::LoadFrom($path)
    if($name -ne 'GameProxy'){ $path }
}
$null=[Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$source="$work/ReviveChecks.cs"
@'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using DeadCellsMultiplayerMod;
using TwinCells.Diagnostics;
using HarmonyLib;
using dc.en;

public static class ReviveChecks
{
    static readonly Harmony Hooks = new("TwinCells.Offline.ReviveRetry");
    static readonly Type Entry = typeof(ModEntry);
    static readonly ModEntry Mod = Blank<ModEntry>();
    static readonly Dictionary<int,ModEntry.RemoteDownedState> Targets = new();
    static readonly DeadBase Body = Blank<DeadBase>();
    static readonly long Hz = Stopwatch.Frequency;
    static long now = Stopwatch.GetTimestamp()-30*Hz;
    static bool near, pressed, nativeFallback;
    static double corpseX;
    static int validations, levels, labelChanges;
    static Action<NetNode> consume = null!;
    static int nativeReads, recoveries;
    static bool Recover() { ++recoveries; return false; }
    static int checks, failures, accepts, sends, charges=3;
    static string level = "A";
    static NetNode Net = null!;
    static ModEntry.RemoteDownedState? nearest;

    static T Blank<T>() where T:class {
        var item=(T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(item);
        return item;
    }
    static void Check(bool ok,string name) {
        ++checks;
        if(!ok) ++failures;
        Console.WriteLine((ok?"PASS ":"FAIL ")+name);
    }
    static void Set(object o,string key,object value) => AccessTools.Field(o.GetType(),key).SetValue(o,value);
    static T Read<T>(object o,string key) => (T)AccessTools.Field(o.GetType(),key).GetValue(o)!;
    static void Patch(Type t,string name,string stub) =>
        Hooks.Patch(AccessTools.Method(t,name),prefix:new HarmonyMethod(typeof(ReviveChecks),stub));
    static long Now() => now;
    static IEnumerable<CodeInstruction> Clock(IEnumerable<CodeInstruction> code) {
        foreach(var op in code) {
            if(op.Calls(AccessTools.Method(typeof(Stopwatch),"GetTimestamp",Type.EmptyTypes)))
                op.operand=AccessTools.Method(typeof(ReviveChecks),nameof(Now));
            yield return op;
        }
    }
    static void Advance(int ms) => now+=Hz*ms/1000;
    static bool Near(ref bool __result) { __result=near; return false; }
    static bool Corpse(ref double x,ref double y,ref bool __result) {
        x=corpseX; y=0; __result=true; return false;
    }
    static void CountValidation() => ++validations;
    // Native map.id.ToString() returns a fresh string. Do not mask its cost with an interned literal.
    static bool Level(ref string __result) { ++levels; __result=new string(level.AsSpan()); return false; }
    static bool Accept(ModEntry __instance) { ++accepts; Set(__instance,"_localFakeDead",false); return false; }
    static bool Localize(string message,ref string __result) { __result=message; return false; }
    static bool Label() { ++labelChanges; return false; }
    static bool Held(ref bool __result) { __result=pressed; return false; }
    static bool Target(ref ModEntry.RemoteDownedState? __result) { __result=nearest; return false; }
    static bool Send() { ++sends; return false; }
    static bool Skip() => false;
    static bool ReadSkills() { ++nativeReads; return false; }
    static bool Pay(ref bool __result,bool __runOriginal) {
        if(!__runOriginal || nativeFallback) return true;
        __result=charges>0;
        if(__result) --charges;
        return false;
    }

    static object State(int id) => AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(Net,[id])!;
    static void Pose(double x) {
        var peer=State(2);
        Set(peer,"X",x); Set(peer,"LastPositionSequence",Read<long>(peer,"LastPositionSequence")+1);
    }
    static object Peer(int id,string map="A") {
        var peer=State(id);
        Set(peer,"HasRemote",true); Set(peer,"HasPosition",true);
        Set(peer,"LevelId",map); Set(peer,"AnnouncedLevelId",map);
        Set(peer,"MotionDown",true);
        if(id==3) Set(peer,"X",300d);
        return peer;
    }
    static void Connect() {
        Net=(NetNode)Activator.CreateInstance(typeof(NetNode),true)!;
        ModEntry._net=Net;
        Set(Net,"ID",1);
        Set(Net,"_role",NetRole.Client);
        Set(Net,"_hasRemote",true);
        Peer(2); Peer(3);
    }
    static void Frame(params int[] sources) {
        var queue=Read<NetNode.PendingQueue<NetNode.PlayerReviveRequest>>(Net,"_pendingPlayerReviveRequests");
        foreach(int id in sources) queue.AddBounded(new(id,1),32);
        Mod.levelId=level;
        consume(Net);
    }
    static void Down() {
        Set(Mod,"_localFakeDead",true);
        Set(Mod,"_localDownedLevelId","A");
        Set(Mod,"_localDeadCine",Body);
        Set(Mod,"_localFakeDeadStartedTicks",now-Hz);
        near=true; Pose(0);
    }
    static void Receiving() {
        Down(); Pose(200); Frame(2);
        Check(accepts==0,"failed position does not revive immediately");
        Advance(499); Pose(0); Frame();
        Check(accepts==1,"retest without a new packet at 499 ms");
        Frame(2);
        Check(accepts==1,"late resend after UP is drained");
        Down(); near=false; Frame(2); Advance(100); near=true; Frame();
        Check(accepts==2,"homunculus returning within window");
        Down(); Set(Peer(2),"HasPosition",false); Frame(2);
        Advance(250); Peer(2); Frame();
        Check(accepts==3,"first authoritative pose can arrive after the hold");
        Frame(2,2);
        Check(accepts==3,"duplicate deliveries cannot revive twice");
        int before=accepts;
        Down(); Pose(200); Frame(2); Advance(400); Frame(2); Advance(101); Pose(0); Frame();
        Check(accepts==before,"same reviver cannot slide firstSeen past 500 ms");
        near=false; Frame(2); Advance(501); near=true; Frame();
        Check(accepts==before,"expired homunculus check stays dropped");
        void Cancel(string why,Action change,Action? restore=null) {
            Down(); Pose(200); Frame(2); Advance(10);
            change(); Frame(); restore?.Invoke(); Pose(0); Frame();
            Check(accepts==before,"no stale acceptance after "+why);
        }
        Cancel("level change",()=>level="B",()=>level="A");
        Cancel("world cut with same level",()=>Set(Net,"_downedWorld",1L));
        Cancel("PAIR retirement",()=>Set(Net,"_pairAdmissionGeneration",1L));
        Cancel("connection replacement",Connect);
        Cancel("slot reuse",()=>{ AccessTools.Method(typeof(NetNode),"RemoveRemoteLocked").Invoke(Net,[2]); Peer(2); });
        Cancel("leaving fake death",()=>Set(Mod,"_localFakeDead",false),Down);
        Cancel("reviver goes down",()=>Targets[2]=new(){UserId=2,LevelId="A"},()=>Targets.Clear());
        Down(); Peer(2,"B"); Pose(200); Frame(2); Peer(2); Pose(0); Frame();
        Check(accepts==before,"cross-level request never waits for a new pose");
        Down(); Pose(200); Frame(2,3); Advance(20); Pose(0); Frame();
        Check(accepts==before+1,"another invalid reviver cannot evict the single pending slot");
    }
    static void Hold(int ms=0) {
        Advance(ms);
        AccessTools.Method(Entry,"PruneRemoteDownedStates").Invoke(Mod,[Net]);
        AccessTools.Method(Entry,"UpdateReviveHintsByProximity").Invoke(Mod,null);
        AccessTools.Method(Entry,"ProcessReviveHold").Invoke(Mod,[Net]);
    }
    static void Sending() {
        Set(Mod,"_localFakeDead",false);
        var cost=typeof(CoopReviveCostPatch);
        void Bind(string name,object value) => AccessTools.Field(cost,name).SetValue(null,value);
        // Keep the installed cost prefix and postfix in order, simulating only
        // the native one-charge debit. A FreeResend must skip Pay.
        foreach(var pair in new[]{("RemoteDowned","_remoteDowned"),("HoldTarget","_reviveHoldTargetId"),
                ("RemoteDownedCines","_remoteDownedCines")})
            Bind(pair.Item1,AccessTools.Field(Entry,pair.Item2));
        Bind("StateLevel",AccessTools.Field(typeof(ModEntry.RemoteDownedState),"LevelId"));
        Bind("CurrentLevel",(Func<ModEntry,string>)(_=>level));
        Bind("HasConnection",(Func<NetNode,bool>)(_=>true));
        Bind("ChargeReader",(Func<Hero,int>)(_=>charges));
        Bind("LangReader",(Func<string>)(()=>"en"));
        Bind("MessageSink",(Action<string>)(_=>{}));
        Bind("Published",true);
        var payment=AccessTools.Method(Entry,"TryConsumeOneFlask");
        Hooks.Patch(payment,new HarmonyMethod(cost,"BeforeConsumeFlask"){priority=Priority.First},
            new HarmonyMethod(cost,"AfterConsumeFlask"));
        Hooks.Patch(payment,new HarmonyMethod(typeof(ReviveChecks),nameof(Pay)){priority=Priority.Last});
        Hooks.Patch(AccessTools.Method(Entry,"ShowReviveHintFor"),prefix:new HarmonyMethod(cost,"BeforeShowHint"));
        Hooks.Patch(AccessTools.Method(Entry,"ConsumeRemoteDownedStates"),postfix:new HarmonyMethod(cost,"AfterConsumeDowned"));
        pressed=true; nearest=Targets[2]=new(){UserId=2,LevelId="A"};
        Hold(); Hold(699);
        Check(sends==0 && charges==3,"initial hold requires 700 ms");
        Hold(1);
        Check(sends==1 && charges==2,"first completed hold costs one flask");
        Hold(199);
        Check(sends==1,"no early resend at 199 ms");
        int shown=labelChanges;
        Hold(1); Hold(1); Hold(199); Hold(1);
        Check(shown>0 && labelChanges==shown,"two automatic retries preserve the same LightTip");
        Check(sends==3 && charges==2 && (long)AccessTools.Field(cost,"FreeResends").GetValue(null)! == 2L,
            "two 200 ms retries through the real FreeResend latch");
        pressed=false; Hold(5); pressed=true; Hold(); Hold(200);
        Check(sends==3 && Read<long>(Mod,"_reviveHoldStartedTicks")==now-Hz/5,"release starts a fresh hold");
        Hold(500);
        Check(sends==4 && charges==2,"new hold on same down is free");
        nearest=Targets[3]=new(){UserId=3,LevelId="A"};
        Hold(1); Hold(699);
        Check(sends==4 && charges==2,"changing target restarts the full hold");
        Hold(1);
        Check(sends==5 && charges==1,"second target pays once");
        // Force the actual fallback body after a successful send. A tripped
        // cost hook cannot make a repeat reach the native charge reader.
        Patch(typeof(Hero),"get_mainSkillsManager",nameof(ReadSkills));
        Bind("Published",false);
        nativeFallback=true;
        Hold(200); Hold(800);
        Check(sends==5 && nativeReads==0 && Read<int>(Mod,"_reviveHoldTargetId")==3,
            "disabled latch cannot debit another flask during an uninterrupted hold");
        nearest=null; Hold(20); Hold(500);
        Check(sends==5 && Read<int>(Mod,"_reviveHoldTargetId")==0,"leaving range stops retries");

        nativeFallback=false;
        Bind("Published",true);
        Bind("HasConnection",(Func<NetNode,bool>)(_=>false));
        nearest=Targets[2]=new(){UserId=2,LevelId="A"};
        Hold(); Hold(700);
        Bind("HasConnection",(Func<NetNode,bool>)(_=>true));
        Hold(199);
        Check(sends==5 && charges==1,"refusal consumes neither a charge nor a send");
        Hold(1);
        Check(sends==6 && charges==0,"a refused first payment keeps the hold and waits 200 ms");

        Set(Mod,"_downedAnnouncements",new HashSet<int>());
        Set(Mod,"_remoteReviveVisibilityGraceUntilTicks",new Dictionary<int,long>());
        Patch(Entry,"NotifyRemotePlayerDowned",nameof(Skip));
        Patch(Entry,"BeginRemoteReviveVisibilityRecovery",nameof(Recover));
        Patch(Entry,"DisposeRemoteDownedCine",nameof(Skip));
        Patch(typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization),"NotifyPlayerCombatStateChanged",nameof(Skip));
        var states=Read<NetNode.PendingQueue<NetNode.PlayerDownState>>(Net,"_pendingPlayerDownStates");
        for(int i=0;i<2;i++) states.AddBounded(new(2,false,0,0,"A",false,0,0,false,null),32);
        Mod.ConsumeRemoteDownedStates(Net);
        Check(recoveries==1 && Read<int>(Mod,"_reviveHoldTargetId")==0,"UP ends hold and duplicate UP cannot repeat recovery");
    }
    // Two views of the same exchange, with ids mirrored (local=1, partner=2).
    // Deliver individual sends explicitly so a free resend can straddle the next DOWN.
    static void Episodes() {
        var receiver=Blank<ModEntry>();
        receiver.levelId="A";
        Set(receiver,"_remoteDowned",new Dictionary<int,ModEntry.RemoteDownedState>());
        var receive=AccessTools.Method(Entry,"ConsumeReviveRequests").CreateDelegate<Action<NetNode>>(receiver);
        var requests=Read<NetNode.PendingQueue<NetNode.PlayerReviveRequest>>(Net,"_pendingPlayerReviveRequests");
        var states=Read<NetNode.PendingQueue<NetNode.PlayerDownState>>(Net,"_pendingPlayerDownStates");
        long Count(string key) => (long)AccessTools.Field(typeof(CoopReviveCostPatch),key).GetValue(null)!;
        void LocalDown() {
            Set(receiver,"_localFakeDead",true); Set(receiver,"_localFakeDeadStartedTicks",now);
            Set(receiver,"_localDownedLevelId","A"); Set(receiver,"_localDeadCine",null!);
        }
        void RemoteDown(bool up) {
            if(up) states.AddBounded(new(2,false,0,0,"A"),32);
            states.AddBounded(new(2,true,0,0,"A"),32);
            Mod.ConsumeRemoteDownedStates(Net);
            nearest=Targets[2];
        }
        void Deliver() { requests.AddBounded(new(2,1),32); receive(Net); }
        Targets.Clear(); charges=2; near=true;
        LocalDown(); RemoteDown(false);
        var paid=Count("Payments"); var closed=Count("EpisodesClosed");
        int sent=sends, accepted=accepts;
        Hold(); Hold(700);
        Set(receiver,"_localDeadCine",Body);
        Pose(200); Deliver(); Hold(200);
        Check(accepts==accepted && sends==sent+2 && charges==1,"one paid request pending and a free resend in flight");
        Pose(0); receive(Net);
        Check(accepts==accepted+1 && Count("Payments")==paid+1,"first DOWN accepts the pending retest once");

        LocalDown(); Advance(20); Deliver();
        Advance(120); Set(receiver,"_localDeadCine",Body); receive(Net);
        Check(accepts==accepted+1 && Read<bool>(receiver,"_localFakeDead"),"old resend before cine cannot revive a new DOWN");
        var drops=new List<string>();
        PerfCounters.TryFlush(drops.Add,"Host",Stopwatch.GetTimestamp()+30*Hz);
        Check(drops.Any(s=>s.Contains(" g=REVIVE_RETRY ") && s.Contains(" dropDuplicate=1")),
            "the stale packet counts once as dropDuplicate");
        RemoteDown(true);
        Check(Count("EpisodesClosed")==closed+1 && Read<int>(Mod,"_reviveHoldTargetId")==0,
            "UP and new DOWN in one drain close the paid episode and stop retries");
        Hold(); Hold(699);
        Check(sends==sent+2 && charges==1,"new DOWN needs its own full hold");
        Hold(1);
        Check(sends==sent+3 && charges==0 && Count("Payments")==paid+2,"new DOWN pays exactly one more charge");
        int before=accepts;
        Deliver(); Hold(200); Deliver();
        Check(accepts==before+1 && accepts==accepted+2 && sends==sent+4 && Count("Payments")==paid+2,
            "legitimate new request succeeds and its retry cannot pay or revive twice");
        Set(State(2),"DownedSinceTicks",nearest!.ReceivedAtTicks+1);
        Hold(200);
        Check(sends==sent+4,"new reader-side DOWN stops a due retry before game-thread drain");
        Set(State(2),"DownedSinceTicks",0L);
        pressed=false; Hold(); Targets.Clear();
    }

    static void PendingCost() {
        int accepted=accepts;
        Down(); Set(Mod,"_localFakeDeadStartedTicks",now); Advance(699); Frame(2);
        Check(accepts==accepted,"699 ms is too early even with a ready cine");
        Down(); Set(Mod,"_localFakeDeadStartedTicks",now); accepted=accepts;
        Advance(700); Frame(2);
        Check(accepts==accepted+1,"a current request at exactly 700 ms works");
        Down(); Set(Mod,"_localDeadCine",null!); Frame(2);
        Advance(120); Set(Mod,"_localDeadCine",Body); Frame();
        Check(accepts==accepted+2,"late cine creation still allows a legitimate pending request");

        int reads=levels; Frame();
        Check(levels==reads,"empty queue and empty slot skip the level read");
        Down(); Pose(300); Frame(2,3,2);
        Check(levels==reads+1,"one level conversion for a batch including both helpers and the prefix");
        int tested=validations;
        Frame(); Frame(2);
        Check(validations==tested,"unchanged failed pose is reused even with a duplicate");
        tested=validations; Pose(300); Frame();
        Check(validations==tested+1,"new pose sequence retests even at identical coordinates");
        tested=validations; corpseX=1; Frame();
        Check(validations==tested+1,"corpse motion retests without a new pose");
        const int frames=20000;
        // Freeze the synthetic clock within the 500 ms window. No reflection or packet setup in the loop.
        foreach(bool moving in new[]{false,true}) {
            for(int i=0;i<frames;i++) { if(moving) corpseX=1+(i&1); consume(Net); }
            int calls=validations;
            long start=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<frames;i++) { if(moving) corpseX=1+(i&1); consume(Net); }
            long bytes=GC.GetAllocatedBytesForCurrentThread()-start;
            Console.WriteLine($"pending moving={moving} frames={frames} bytes={bytes} validations={validations-calls}");
            Check(bytes==0 && validations-calls==(moving?frames:0) && accepts==accepted+2,
                $"zero bytes per failing pending frame (moving={moving})");
        }
        corpseX=300; Frame();
        Check(accepts==accepted+3,"corpse moving into range completes the pending revive");
        corpseX=0; Down(); Pose(300); Frame(2);
        Set(Mod,"_localFakeDeadStartedTicks",now); Pose(0); Frame();
        Check(accepts==accepted+3,"pending slot cannot cross a local DOWN edge");
        accepted=accepts; Down(); Pose(300); Frame(2);
        Set(State(2),"X",0d); Frame();
        Check(accepts==accepted+1,"unsequenced position changes also invalidate a failure");
    }

    static void DelayedDrain() {
        // Stamp in the real PREVIVE reader. Only Hero.update stalls, with a ready corpse and a valid helper.
        Hooks.Patch(AccessTools.Method(typeof(NetNode),"HandleLine"),
            transpiler:new HarmonyMethod(typeof(ReviveChecks),nameof(Clock)));
        void BeginDown() { Down(); Set(Mod,"_localFakeDeadStartedTicks",now); }
        var rows=new List<string>();
        PerfCounters.TryFlush(rows.Add,"Client",Stopwatch.GetTimestamp()+40*Hz);
        rows.Clear();
        int before=accepts;
        BeginDown(); Advance(699);
        Net.HandleLine("PREVIVE|2|1",null,out _);
        Advance(900); Frame();
        PerfCounters.TryFlush(rows.Add,"Client",Stopwatch.GetTimestamp()+50*Hz);
        Check(accepts==before && Read<bool>(Mod,"_localFakeDead") &&
              rows.Any(s=>s.Contains(" g=REVIVE_RETRY ") && s.Contains(" dropDuplicate=1")),
              "PREVIVE received at 699 ms is still a duplicate after a 900 ms stall");

        // Stall the whole game thread, including the receive pump. Drive both real
        // framers with managed inputs and leave the line in the inbox for 900 ms.
        LobbySession.NetRef=Net;
        Net.MotionClock=Now;
        const string line="PREVIVE|2|1";
        int flush=50;
        foreach(bool tcp in new[]{true,false})
        foreach(int ms in new[]{699,700}) {
            before=accepts;
            BeginDown(); Advance(ms);
            using var input=new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(line+"\n"));
            var reader=AccessTools.Method(typeof(NetNode),tcp ? "ReadIncomingLinesLoop" : "ProcessIncomingSteamPayloadAsync");
            var read=(System.Threading.Tasks.Task)reader.Invoke(Net,
                [tcp ? input : line+"\n",tcp ? null : 1,null,System.Threading.CancellationToken.None])!;
            read.GetAwaiter().GetResult();
            Advance(900);
            string? pumped=Net.RunOneReceive(false);
            Frame();
            rows.Clear();
            PerfCounters.TryFlush(rows.Add,"Client",Stopwatch.GetTimestamp()+(flush+=10)*Hz);
            bool early=ms<700;
            Check(pumped==line && accepts==before+(early ? 0 : 1) && Read<bool>(Mod,"_localFakeDead")==early &&
                  (!early || rows.Any(s=>s.Contains(" g=REVIVE_RETRY ") && s.Contains(" dropDuplicate=1"))),
                  $"{(tcp ? "TCP" : "Steam")} PREVIVE framed at {ms} ms, pumped 900 ms later, early={early}");
        }

        foreach(int ms in new[]{700,701}) {
            before=accepts;
            BeginDown(); Advance(ms);
            Net.HandleLine("PREVIVE|2|1",null,out _);
            Advance(900); Frame();
            Check(accepts==before+1 && !Read<bool>(Mod,"_localFakeDead"),
                  $"PREVIVE received at {ms} ms survives a 900 ms stall");
        }

        before=accepts;
        BeginDown(); Advance(900); Frame(2);
        Check(accepts==before+1,"zero receive stamp uses the drain clock");

        // A host rewrites the sender and formats the stamped request with the same builder as a local send.
        Set(Net,"_role",NetRole.Host);
        Net.HandleLine("PREVIVE|3|1",2,out var forward);
        Check(System.Text.Encoding.UTF8.GetBytes(forward ?? "").AsSpan().SequenceEqual("PREVIVE|2|1\n"u8),
              "protocol 112 PREVIVE relay is exactly two IDs and LF");
    }

    public static void Run() {
        ModEntry.me=Blank<Hero>();
        Patch(typeof(dc.Entity),"get__level",nameof(Skip));
        Set(Mod,"_remoteDowned",Targets);
        Set(Mod,"_scratchRemoteActiveIds",new HashSet<int>());
        Set(Mod,"_scratchStaleRemoteIds",new List<int>());
        Set(Mod,"_remoteDownedCines",new Dictionary<int,RemoteDownedCorpse>{{2,Blank<RemoteDownedCorpse>()}});
        Connect();
        Patch(typeof(DeadBase),"IsHomunculusNearCorpse",nameof(Near));
        Patch(typeof(DeadBase),"TryGetCorpsePixelPosition",nameof(Corpse));
        Hooks.Patch(AccessTools.Method(Entry,"IsReviverPositionValidForLocalCorpse"),
            prefix:new HarmonyMethod(typeof(CoopSyncFixes),"RequireLivingReviver"),
            postfix:new HarmonyMethod(typeof(ReviveChecks),nameof(CountValidation)));
        Patch(Entry,"GetCurrentLevelId",nameof(Level));
        Patch(Entry,"ReviveLocalPlayer",nameof(Accept));
        Patch(typeof(ReviveInput),"IsReviveHoldInputDown",nameof(Held));
        Patch(Entry,"FindNearestReviveTarget",nameof(Target));
        Patch(Entry,"Localize",nameof(Localize));
        Patch(typeof(RemoteDownedCorpse),"ApplyInteractionLabel",nameof(Label));
        Patch(typeof(NetNode),"SendPlayerReviveRequest",nameof(Send));
        foreach(string name in new[]{"ConsumeReviveRequests","ProcessReviveHold","ResetReviveHold","PruneRemoteDownedStates"})
            Hooks.Patch(AccessTools.Method(Entry,name),transpiler:new HarmonyMethod(typeof(ReviveChecks),nameof(Clock)));
        consume=AccessTools.Method(Entry,"ConsumeReviveRequests").CreateDelegate<Action<NetNode>>(Mod);
        Receiving();
        Sending();
        var rows=new List<string>();
        PerfCounters.TryFlush(rows.Add,"Host",Stopwatch.GetTimestamp()+10*Hz);
        string log=string.Join(" ",rows);
        Console.WriteLine(log);
        Check(rows.Count(s=>s.Contains(" g=REVIVE "))==1 && log.Contains(" sent=6 ") &&
            log.Contains(" resent=2 ") && log.Contains(" accept=4 "),"one window includes sends, automatic retries and accepts");
        foreach(string key in new[]{"dropPosition","dropHomunculus","dropLevel","dropConnection","dropNotDowned","dropReviverDown","dropDuplicate"})
            Check(System.Text.RegularExpressions.Regex.IsMatch(log," "+key+"=[1-9]"),key+" recorded");
        rows.Clear(); PerfCounters.TryFlush(rows.Add,"Host",Stopwatch.GetTimestamp()+20*Hz);
        Check(!rows.Any(s=>s.Contains(" g=REVIVE")),"counters drain to idle");
        Episodes();
        PendingCost();
        DelayedDrain();
        Console.WriteLine($"ReviveRetry checks={checks} failures={failures}");
        if(failures!=0) throw new Exception("Revive retry checks failed");
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
$fixture=& "$root/build/gates/Compile-InMemory.ps1" -Sources $source -References ($refs+$dll+"$work/GameProxy.dll") -AsPartsFixture
try { $fixture.GetType('ReviveChecks',$true)::Run() }
catch { Write-Output $_.Exception.GetBaseException().ToString(); throw }
