[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
# Run once per DLL in a fresh pwsh. Only managed proxies and recording sends, no game or network.
$ErrorActionPreference = 'Stop'
$work = [IO.Directory]::CreateTempSubdirectory('tc-activation-')
try {
    $env:DCCM_OverridePath_CORE_ROOT = "$($work.FullName)/dccm/coremod"
    . "$PSScriptRoot/fixtures/RestartFixture.ps1"
    $proxy = "$($work.FullName)/GameProxy.dll"
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
    $refs = '0Harmony','Serilog','ModCore','ModCore.Common','HaxeProxy','HashlinkSharp','Steamworks.NET','Newtonsoft.Json' |
        ForEach-Object { Join-Path $RefDir "$_.dll" }
    $source = "$($work.FullName)/ActivationReuse.cs"
    @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using dc.pr;
using dc.level;
using dc.en;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;
using HarmonyLib;
using HaxeProxy.Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Proxies = EagerChallengeJoin;

public static class ActivationReuse
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    const string Id = "PrisonStart", Graph = "{\"LevelId\":\"PrisonStart\",\"Seq\":4}", Seed = "PrisonStart|4|23";
    const string Nonce = "11223344556677889900112233445566";
    const int Count = 200;
    static readonly Type Fix = typeof(CoopSyncFixes);
    static readonly Harmony Hooks = new("TwinCells.Offline.ActivationReuse");
    static readonly CoopSyncFixes Module = Blank<CoopSyncFixes>();
    static readonly Game Game = Blank<Game>();
    static readonly Hero Hero = Blank<Hero>();
    static readonly Level Level = Blank<Level>();
    static readonly List<string> Sent = new(), Requests = new();
    static NetNode Host, Guest;
    static object Peer, Context, Epoch, Manifest, Wire;
    static int Generation, Captures, Cleanups;
    static bool MobSync=true;
    static long CaptureTicks, LastCapture;
    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static void Check(bool ok,string detail) { if (!ok) throw new Exception(detail); }
    static FieldInfo Field(object target,string key) => (target as Type ?? target.GetType()).GetField(key,Any)
        ?? throw new MissingFieldException(key);
    static void Set(object target,string key,object value) => Field(target,key).SetValue(target is Type ? null : target,value);
    static object Get(object target,string key) => Field(target,key).GetValue(target is Type ? null : target);
    static object New(string name) => Activator.CreateInstance(Fix.GetNestedType(name,Any),true);
    static object Table(string name,string method,params object[] args)
    {
        var table = Get(Fix,name);
        return table.GetType().GetMethods().Single(m=>m.Name==method && m.GetParameters().Length==args.Length).Invoke(table,args);
    }
    static void Put(string name,object key,object value)
    {
        Table(name,"Remove",key);
        Table(name,"Add",key,value);
    }
    static object Lookup(string name,object key)
    {
        object[] args = {key,null};
        Check((bool)Table(name,"TryGetValue",args),name+" missing");
        return args[1];
    }
    static void Fields(Type type,params string[] names)
    {
        foreach (var name in names)
            foreach (var method in type.GetProperty(name,Any).GetAccessors(true))
                Hooks.Patch(AccessTools.GetDeclaredMember(method),transpiler:new HarmonyMethod(typeof(Proxies),nameof(Proxies.PropertyBody)));
    }
    static void Stub(Type type,string name,string prefix,Type handler=null) =>
        Hooks.Patch(AccessTools.GetDeclaredMember(type.GetMethod(name,Any)),new HarmonyMethod(handler??typeof(ActivationReuse),prefix));
    static bool Skip() => false;
    static bool Cleanup() { Cleanups++; return false; }
    static bool Enabled(ref bool __result) { __result=MobSync; return false; }
    static bool ReadGame(ref Game __result) { __result=Game; return false; }
    static bool Record(string __1,ref Task __result) { Sent.Add(__1.TrimEnd()); __result=Task.CompletedTask; return false; }
    static bool Request(string __0) { Requests.Add(__0); return false; }
    static void StartCapture(out long __state) => __state=Stopwatch.GetTimestamp();
    static void StopCapture(long __state) { LastCapture=Stopwatch.GetTimestamp(); CaptureTicks+=LastCapture-__state; Captures++; }
    static void Install()
    {
        Stub(typeof(HaxeProxyBase),"get_HashlinkPointer",nameof(Proxies.Pointer),typeof(Proxies));
        foreach (var type in new[]{typeof(HaxeProxyBase),typeof(dc.String)})
        {
            var text=type.GetMethod("ToString",Type.EmptyTypes);
            if (text.DeclaringType==type) Hooks.Patch(text,new HarmonyMethod(typeof(Proxies),nameof(Proxies.ShowText)));
        }
        Stub(typeof(Game),"get_Class",nameof(Proxies.GameClass),typeof(Proxies));
        Stub(typeof(_Game),"get_ME",nameof(ReadGame));
        Fields(typeof(Game),"hero","curCine","curLevel");
        Fields(typeof(dc.libs.Process),"destroyed","ftime");
        Fields(typeof(Level),"game","map","isSubLevel","isSecret");
        Fields(typeof(LevelMap),"id","seed","rooms");
        Fields(typeof(dc.Entity),"_level","destroyed","life","cx","cy");
        Hooks.Patch(typeof(NetNode).GetMethod("SendLineToSteamClientSafe",Any),
            new HarmonyMethod(Fix,"__tcCounter_AddressWireToPeer_2"){priority=Priority.First});
        Stub(typeof(NetNode),"SendLineToSteamClientSafe",nameof(Record));
        Stub(typeof(NetNode),"CleanupHostSteamClient",nameof(Cleanup));
        Stub(typeof(NetNode),"CleanupHostClient",nameof(Cleanup));
        Stub(typeof(NetNode),"SendRaw",nameof(Request));
        Stub(typeof(MultiplayerSettingsStorage),"get_EnableMobsSync",nameof(Enabled));
        foreach (var name in new[]{"RefreshPlayerColors","ObserveCommittedSecretRoot","TickWireNotices",
            "EnsureClientActivation","TickNativeTransitionGates","TickClientRoute"})
            Stub(Fix,name,nameof(Skip));
        Hooks.Patch(Fix.GetMethod("CaptureWorld",Any),new HarmonyMethod(typeof(ActivationReuse),nameof(StartCapture)),
            new HarmonyMethod(typeof(ActivationReuse),nameof(StopCapture)));
    }
    static void SetRun(Guid session)
    {
        var run = new RunLaunchDescriptor(session,33,1,113,17,RunLaunchDescriptor.NewGameKind,Id,23.0,
            0,0,false,0,0,0,0,0,"","",0,"",2,0);
        Set(typeof(RunLaunchCoordinator),"_hostDescriptor",run);
        Set(typeof(RunLaunchCoordinator),"_remoteDescriptor",run);
        foreach (var obj in new[]{Context,Wire})
        {
            Set(obj,"SessionId",session); Set(obj,"RunId",run.RunId); Set(obj,"Sequence",run.Sequence);
        }
        Set(Lookup("HostManifests",Host),"RunKey",session+":33:1");
    }
    static IDictionary Cache(string field) => (IDictionary)Get(Host,field);
    static void Init()
    {
        foreach (var node in new[]{Host,Guest}) Set(node,"_cts",new CancellationTokenSource());
        Cache("_steamClients")[2]=Peer;
        Cache("_cachedHostLevelGraphsByLevelId")[Id]=Graph;
        Cache("_cachedHostLevelSeedsByLevelId")[Id]=Seed;
        Set(Guest,"_hasRemote",true);
        Game.hero=Hero; Game.curLevel=Level;
        Hero._level=Level; Hero.life=1;
        Level.game=Game; Level.map=Blank<LevelMap>();
        Level.map.id=Blank<dc.String>(); Proxies.Set(Level.map.id,Id,"text"); Level.map.seed=23;
        Generation=MS.ComputeLevelIdentityToken(Level);
        Set(typeof(MS),"currentLevel",Level);
        Set(typeof(MS),"s_levelIdentityReady",true);
        Set(typeof(MS),"s_levelIdentityToken",Generation);
        Set(typeof(MS),"nextRuntimeSyncId",Count+1);
        Context=New("JoinContext"); Set(Context,"Nonce",Nonce); Set(Context,"LateJoin",true);
        Put("HostConnections",Peer,Context);
        Put("ClientConnections",Guest,Context);
        Epoch=New("HostEpoch"); Set(Epoch,"Epoch",1L); Set(Epoch,"Pointer",Level.HashlinkPointer);
        Put("HostEpochs",Host,Epoch);
        Manifest=New("MobManifest"); Set(Manifest,"Revision",(long)Count);
        Wire=New("WireAuthority"); Set(Wire,"RunNonce",Guid.NewGuid().ToString("N")); Set(Wire,"Floor",1);
        foreach (var obj in new[]{Manifest,Wire})
        {
            Set(obj,"Epoch",1L); Set(obj,"Generation",Generation); Set(obj,"Level",Id); Set(obj,"Seed",23d);
        }
        var state=New("WireState"); Set(state,"Host",Wire); Put("WireStates",Host,state);
        var store=New("HostManifestStore"); Set(store,"Active",Manifest); Put("HostManifests",Host,store);
        SetRun(Guid.NewGuid());
        for (int id=1;id<=Count;id++)
        {
            var entry=New("MobBirth");
            Set(entry,"Id",id); Set(entry,"BirthId",id); Set(entry,"Type","Zombie"); Set(entry,"Dead",true);
            ((IList)Get(Manifest,"Entries")).Add(entry);
        }
    }
    static void Frame(NetNode node) { ModEntry._net=node; Module.OnFrameUpdate(.016); }
    static void Receive(string line)
    {
        ModEntry._net=Host;
        object[] args={Host,line,2,false,""};
        bool pass=(bool)Fix.GetMethod("ReadWorldLine",Any).Invoke(null,args);
        Check(!pass && (bool)args[3] && args[4]==null,"control rejected "+line);
    }
    static void Reset()
    {
        foreach (var name in new[]{"WorldControlGates","WorldTransfers","ActivationRequests","IssuedFinishes"})
            Table(name,"Remove",Peer);
        Table("HostJoinLeases","Remove",Host);
        Peers.Clear();
        Sent.Clear(); Captures=0; CaptureTicks=0;
        Hero.cx=1; Hero.cy=2;
    }
    static string Act(int number,string token,string level=Id) => $"CSFJACT|{Nonce}|0|"+JsonConvert.SerializeObject(new {
        Token=token, Number=number, Level=level, Seed=23, Generation, SessionId=Get(Context,"SessionId"), RunId=33, Sequence=1 });
    static string Begin(bool activation)
    {
        Reset();
        Receive(activation ? Act(1,Guid.NewGuid().ToString("N")) : "CSFJGET|"+Nonce);
        return SnapshotSuffix();
    }
    static string SnapshotSuffix()
    {
        Check(Sent.Count>=3 && Sent[0].StartsWith("CSFJLEVEL|"),"missing snapshot");
        var parts=Sent[0].Split('|',4);
        var header=JObject.Parse(parts[3]);
        Check(header["Source"]==null && (int)header["RouteVersion"]==(Level.isSubLevel?1:0),"header schema or route");
        return $"|{parts[1]}|{parts[2]}|{header["Generation"]},{header["MobRevision"]},{header["TransferId"]}";
    }
    static int Cycle(bool activation)
    {
        var suffix=Begin(activation);
        Hero.cx=7; Hero.cy=8;
        Receive("CSFJREADY"+suffix);
        Check(Sent[^1].StartsWith("CSFJACCEPT|") && Peers.Count==0,"missing ACCEPT or premature ticket");
        var reply=JObject.Parse(Sent[^1].Split('|',4)[3]);
        Check((int)reply["x"]==7 && (int)reply["y"]==8,"stale spawn anchor");
        Receive("CSFJDONE"+suffix);
        Check(Sent[^2].StartsWith("CSFTICKET|") && Sent[^1].StartsWith("CSFJFINISH|") && (bool)Get(Peers[2],"Open"),"missing FINISH or closed ticket");
        Receive("CSFJFINISHACK"+suffix);
        Check((bool)Get(Lookup("WorldTransfers",Peer),"FinishAcknowledged"),"missing FINISHACK");
        return Captures;
    }
    static object EnterSublevel()
    {
        // Commit a portal edge through the production route callbacks. The graph and map
        // caches are real, only the native portal click and level change are supplied here.
        var target=Level.map;
        var root=Blank<LevelMap>();
        root.id=Blank<dc.String>(); Proxies.Set(root.id,"Root","text"); root.seed=17;
        Cache("_cachedHostLevelGraphsByLevelId")["Root"]="{\"LevelId\":\"Root\",\"Seq\":3}";
        Cache("_cachedHostLevelSeedsByLevelId")["Root"]="Root|3|17";
        var world=New("NativeRouteWorld"); Put("NativeRoutes",Host,world);
        var portal=New("PortalRouteIntent");
        Set(portal,"Source",root); Set(portal,"Destination",target); Set(portal,"Type",typeof(dc.en.inter.Portal).FullName);
        Set(portal,"Expires",long.MaxValue); Set(world,"Portal",portal);
        Level.map=root;
        Fix.GetMethod("BeforeRouteSub",Any).Invoke(null,new object[]{target,null});
        Level.map=target; Level.isSubLevel=true;
        Frame(Host);
        return Get(((IList)Get(world,"Edges"))[0],"Step");
    }
    static bool Measure(bool activation)
    {
        const int n=32;
        for (int i=0;i<8;i++) Cycle(activation);
        int failures=0;
        for (int round=0;round<5;round++)
        {
            long ticks=0;
            int captures=0;
            for(int i=0;i<n;i++)
            {
                var count=Cycle(activation);
                captures+=count; ticks+=CaptureTicks;
                if (count!=1) failures++;
            }
            Console.WriteLine(FormattableString.Invariant(
                $"CAPTURE {(activation?"ACT":"GET")} sub={Level.isSubLevel} deaths={Count} n={n} captures/activation={(double)captures/n:F2} us/activation={ticks*1e6/Stopwatch.Frequency/n:F2}"));
        }
        return failures==0;
    }
    static bool Retry()
    {
        Reset();
        Requests.Clear();
        long start=Environment.TickCount64;
        Frame(Guest);
        Check(Requests.SequenceEqual(new[]{"CSFJGET|"+Nonce}),"missing guest GET");
        long due=(long)Get(Lookup("WorldJoins",Guest),"NextRequest");
        Check(due>=start+1000 && due<=Environment.TickCount64+1000,"guest deadline");
        Set(typeof(MS),"s_syncQuiescedUntilTicks",long.MaxValue);
        Receive(Requests[0]);
        long declined=Stopwatch.GetTimestamp();
        Frame(Host); Frame(Guest);
        Check(Sent.Count==0 && Requests.Count==1,"unsafe capture or early guest retry");
        Thread.Sleep(16);
        Set(typeof(MS),"s_syncQuiescedUntilTicks",0L);
        Frame(Host);
        bool woke=Sent.Count!=0;
        long captured=LastCapture;
        Frame(Host);
        Check(Sent.Count(x=>x.StartsWith("CSFJLEVEL|"))==(woke?1:0),"duplicate retry");
        // Drop the header. The real guest scheduler must still send one retry at its deadline.
        while (Environment.TickCount64<due) Thread.Sleep(1);
        Frame(Guest); Frame(Guest);
        Check(Requests.Count==2 && Requests[1]==Requests[0],"missing or repeated guest retry");
        Sent.Clear();
        Receive(Requests[1]);
        Check(Sent.Count>0 && Sent[0].StartsWith("CSFJLEVEL|"),"missing guest fallback capture");
        double ms=Stopwatch.GetElapsedTime(declined,woke?captured:LastCapture).TotalMilliseconds;
        Console.WriteLine(FormattableString.Invariant(
            $"RETRY event={woke} declineToCaptureMs={ms:F2} guestDeadlineMs={due-start}"));
        return woke;
    }
    static object Slot => Lookup("WorldTransfers",Peer);
    static IDictionary Peers => (IDictionary)Get(Lookup("WireStates",Host),"Peers");
    static JObject Replace(string key,Action change,bool activation=false,bool done=false)
    {
        var suffix=Begin(activation);
        if (done) Receive("CSFJREADY"+suffix);
        object old=Slot;
        long deadline=(long)Get(old,"LeaseUntil");
        Sent.Clear();
        change();
        Receive((done?"CSFJDONE":"CSFJREADY")+suffix);
        Check(Captures==2 && Sent.Count>=3 && Sent[0].StartsWith("CSFJLEVEL|") &&
            !Sent.Any(s=>s.StartsWith("CSFJACCEPT|") || s.StartsWith("CSFJFINISH|")) &&
            old!=Slot && (bool)Get(old,"Cancelled"),"stale approval after "+key);
        if (done)
            Check(deadline>0 && (long)Get(Slot,"LeaseUntil")==deadline,"lost or extended join lease after "+key);
        return JObject.Parse(Sent[0].Split('|',4)[3]);
    }
    static void BossOwnerLoss()
    {
        // Only detach native fields and the unrelated affect/state payload. The GET
        // must discover the live part itself via both ID maps and BossPartRoster.
        Fields(typeof(dc.Entity),"initDone","maxLife","dir","xr","yr","visible","brutalityTier","tacticTier","survivalTier");
        Fields(typeof(dc.en.Mob),"trueLifeTier");
        Fields(typeof(dc.en.mob.AmazonBase),"manager");
        Stub(typeof(MS),"BuildHostMobStatePayload",nameof(Skip));
        var manager=Blank<AmazonManager>();
        manager._level=Level; manager.cx=3; manager.cy=5;
        var part=Blank<dc.en.mob.AmazonBrutal>();
        part._level=Level; part.manager=manager; part.life=part.maxLife=100; part.initDone=part.visible=true;
        var forward=(IDictionary)Get(typeof(MS),"IdToMob");
        var reverse=(IDictionary)Get(typeof(MS),"MobToId");
        forward.Add(Count,part); reverse.Add(part,Count);
        var birth=((IList)Get(Manifest,"Entries"))[Count-1];
        Set(birth,"Dead",false); Set(birth,"Type","AmazonBrutal");
        string suffix=Begin(false);
        var tracked=(HashSet<int>)Get(Lookup("HostManifests",Host),"BossParts");
        Check(tracked.Contains(Count) && (long)Get(birth,"BossOwner")<0,"GET skipped live bound boss part");
        var frozen=Slot;
        foreach (var (request,response) in new[]{("CSFJREADY","CSFJACCEPT"),("CSFJDONE","CSFJFINISH")})
        {
            Sent.Clear();
            part.manager=null; // Describe now returns owner 0 without a manifest revision change.
            Receive(request+suffix);
            int attempts=Captures;
            Frame(Host); Frame(Host);
            var pending=(IList)Lookup("WorldRetries",Host);
            Check(Sent.Count==0 && Peers.Count==0 && pending.Count==1 && Captures==attempts,
                request+" approved, lost or retried while the live part had no owner");
            part.manager=manager;
            Frame(Host); Frame(Host);
            Check((request=="CSFJDONE" ? Sent.Count==2 && Sent[0].StartsWith("CSFTICKET|") : Sent.Count==1) &&
                Sent[^1].StartsWith(response+"|") && pending.Count==0 && Slot==frozen &&
                Captures==attempts,request+" did not wake once on owner recovery with the original capture");
        }
        Receive("CSFJFINISHACK"+suffix);
        forward.Remove(Count); reverse.Remove(part); tracked.Remove(Count);
        Set(birth,"Dead",true); Set(birth,"Type","Zombie"); Set(birth,"BossOwner",0L); Set(birth,"Activation",null);
        Console.WriteLine("PASS GET live bound boss part, READY and DONE wait for owner and wake once");
    }
    static void Changes(object step)
    {
        Level.isSubLevel=true;
        Replace("route step",()=>Set(step,"X",9),activation:true);
        Level.isSubLevel=false;
        Replace("graph, same sequence",()=>Cache("_cachedHostLevelGraphsByLevelId")[Id]=Graph+" ");
        Replace("seed payload",()=>Cache("_cachedHostLevelSeedsByLevelId")[Id]="PrisonStart|4|123");
        Replace("floor",()=>Set(Wire,"Floor",2));
        Replace("run nonce",()=>Set(Wire,"RunNonce",Guid.NewGuid().ToString("N")));
        Replace("mob sync setting",()=>MobSync=false);
        MobSync=true;
        Replace("allocator watermark",()=>Set(typeof(MS),"nextRuntimeSyncId",Count+2));
        Replace("revision before DONE",()=>Set(Manifest,"Revision",Count+1L),activation:true,done:true);
        Replace("manifest object with identical revision",()=>{
            Manifest=JsonConvert.DeserializeObject(JsonConvert.SerializeObject(Manifest),Manifest.GetType());
            Set(Lookup("HostManifests",Host),"Active",Manifest);
        });
        Replace("epoch",()=>{ foreach(var o in new[]{Epoch,Wire,Manifest}) Set(o,"Epoch",2L); });
        // Simulate the published replacement between the old and new native level.
        // EnsureHostEpoch observes the pointer/build change when it captures.
        var level=Replace("level pointer",()=>{
            Proxies.Set(Level,700,"pointer");
            Set(Wire,"Epoch",3L); Set(Manifest,"Epoch",3L);
        });
        Check((long)level["Epoch"]==3,"old level on new pointer");
        Replace("build generation",()=>{
            Set(typeof(MS),"s_levelIdentityGeneration",1);
            Set(Wire,"Epoch",4L); Set(Manifest,"Epoch",4L);
        });
        Replace("generation",()=>{
            Level.map.seed=25;
            Generation=MS.ComputeLevelIdentityToken(Level);
            Set(typeof(MS),"s_levelIdentityToken",Generation);
            foreach(var o in new[]{Wire,Manifest}) { Set(o,"Generation",Generation); Set(o,"Seed",25d); }
        });
        var oldReady="CSFJREADY"+Begin(false);
        var store=Lookup("HostManifests",Host);
        string oldKey=(string)Get(store,"RunKey");
        SetRun(Guid.NewGuid());
        Set(store,"RunKey",oldKey); // Descriptor and authority published ahead of the registry.
        Sent.Clear(); Receive(oldReady);
        Check(Sent.Count==0,"accepted a manifest from the previous session");
        SetRun((Guid)Get(Context,"SessionId"));
        var newRun=Guid.NewGuid();
        var session=Replace("new session on the same connection",()=>SetRun(newRun));
        Check((Guid)session["SessionId"]==newRun,"old session on new join");
        Console.WriteLine("PASS layout, route, floor, run, allocator, manifest, epoch, pointer, generation, session");
    }
    static void FinishAck()
    {
        // A retransmit may publish a newer revision after FINISH was already sent.
        // Only a replacement owned by the same run may inherit that acknowledgement.
        foreach (bool newSession in new[]{false,true})
        {
            string old=Begin(false);
            Receive("CSFJREADY"+old);
            Receive("CSFJDONE"+old);
            if (newSession) SetRun(Guid.NewGuid());
            else Set(Manifest,"Revision",(long)Get(Manifest,"Revision")+1);
            Sent.Clear(); Receive("CSFJGET|"+Nonce);
            var next=SnapshotSuffix();
            Check(next!=old,"replacement reused transfer ID");
            Receive("CSFJREADY"+next);
            Check((long)Get(Slot,"LeaseUntil")>0 && !(bool)Get(Slot,"FinishAcknowledged"),"replacement not leased");
            Receive("CSFJFINISHACK"+old);
            Check((bool)Get(Slot,"FinishAcknowledged")==!newSession,"issued FINISHACK ownership newSession="+newSession);
        }
        Console.WriteLine("PASS FINISHACK ownership across revision and session changes");
    }
    static void Controls()
    {
        // A wrong tuple can be answered with the exact frozen bytes but cannot open the wire.
        foreach (var bad in new[]{$"2|{Generation},{Count},1",$"1|{Generation+1},{Count},1",
            $"1|{Generation},{Count+1},1",$"1|{Generation},{Count},2"})
        {
            Begin(false);
            var before=Sent.ToArray(); Sent.Clear();
            Receive($"CSFJREADY|{Nonce}|{bad}");
            Check(Captures==2 && Sent.SequenceEqual(before),"mismatched tuple "+bad);
        }
        var suffix=Begin(true); Sent.Clear();
        string token=Guid.NewGuid().ToString("N");
        Receive(Act(2,token));
        Check(Captures==2 && Sent[0].StartsWith($"CSFJLEVEL|{Nonce}.{token}|"),"replacement ACT token");
        Sent.Clear(); Receive("CSFJREADY"+suffix);
        Check(Sent.Count==0,"accepted obsolete token");
        suffix=Begin(false);
        Receive("CSFJREADY"+suffix);
        Set(Slot,"LeaseUntil",Environment.TickCount64+10000);
        Receive("CSFJDONE"+suffix);
        Check(Captures==2,"lease change reused capture");
        Receive("CSFJFINISHACK"+suffix);
        Receive("CSFJDONE"+suffix);
        Check(Captures==3,"acknowledged lease reused capture");
        suffix=Begin(false);
        Receive("CSFJREADY"+suffix);
        Set(Slot,"LeaseUntil",Environment.TickCount64-1);
        Sent.Clear(); Receive("CSFJDONE"+suffix);
        Check(Sent.Count==0,"expired lease reopened");
        Console.WriteLine("PASS mismatched controls, replaced ACT token, changed, acknowledged and expired leases");
    }
    static int Leases()
    {
        object[] args={Host,null};
        return (bool)Table("HostJoinLeases","TryGetValue",args) ? ((IList)Get(args[1],"Entries")).Count : 0;
    }
    static void Abandoned()
    {
        var failures=new List<string>();
        int cases=0;
        void Result(bool ok,string name)
        {
            cases++;
            if (!ok) failures.Add(name);
            Console.WriteLine((ok?"PASS ":"FAIL ")+name);
        }
        string Next() => Act(2,Guid.NewGuid().ToString("N"),"Root");
        IList PendingControls() => (IList)Lookup("WorldRetries",Host);
        Level.isSubLevel=true;
        var suffix=Begin(true); Sent.Clear();
        Hero.life=0;
        Receive("CSFJREADY"+suffix);
        Check(PendingControls().Count==1 && Sent.Count==0,"READY not deferred");
        Receive(Next());
        Hero.life=1;
        Frame(Host); Frame(Host);
        Result(Sent.Count==0 && Leases()==0 && Cleanups==0,"new ACT before safe frame suppresses old READY");

        // Move the deadline back one guest interval, preserving production's
        // choice of duration. No new control arrives during the guest's exit.
        foreach (var kind in new[]{"READY","ACT","GET"})
        {
            Reset();
            var line=kind=="READY" ? "CSFJREADY"+Begin(true) :
                kind=="ACT" ? Act(1,Guid.NewGuid().ToString("N")) : "CSFJGET|"+Nonce;
            Sent.Clear(); Hero.life=0;
            long start=Environment.TickCount64;
            Receive(line);
            long end=Environment.TickCount64;
            var pending=PendingControls();
            Check(pending.Count==1 && Sent.Count==0,"missing deferred "+kind);
            var deadline=(long)Get(pending[0],"Expires");
            Set(pending[0],"Expires",deadline-1000);
            Hero.life=1;
            Frame(Host);
            Result(deadline>=start+1000 && deadline<=end+1000 && pending.Count==0 && Sent.Count==0 && Leases()==0 && Cleanups==0,
                kind+" expires at the guest resend boundary");
        }
        // A busy send gate must not accumulate an old world behind another send.
        foreach (var kind in new[]{"ACT","GET"})
        {
            Reset();
            Hero.life=0;
            Receive(kind=="ACT" ? Act(1,Guid.NewGuid().ToString("N")) : "CSFJGET|"+Nonce);
            Hero.life=1;
            var gate=(SemaphoreSlim)Lookup("WorldSendGates",Peer);
            Check(gate.Wait(0),"send gate busy at start");
            int before=Captures;
            bool held;
            try { Frame(Host); held=Captures==before && PendingControls().Count==1; Receive(Next()); }
            finally { gate.Release(); }
            Check(gate.Wait(2000),"send gate did not drain");
            gate.Release();
            Frame(Host);
            Result(held && Sent.Count==0,kind+" superseded while send gate busy");
        }

        // The host recovers just BEFORE the new ACT. The old ACCEPT is ignored
        // by the guest and the new target cannot yet replace the transfer.
        suffix=Begin(true); Sent.Clear();
        Hero.life=0; Receive("CSFJREADY"+suffix); Hero.life=1; Frame(Host);
        Check(Sent.Count==1 && Sent[0].StartsWith("CSFJACCEPT|") && Leases()==1,"missing live retry lease");
        object old=Slot;
        var token=(string)Get(Get(old,"Header"),"RequestToken");
        Sent.Clear(); Hero.life=0;
        Receive(Act(1,token)); Receive(Act(1,Guid.NewGuid().ToString("N")));
        Check(Leases()==1 && (long)Get(old,"LeaseUntil")>0,"same number released the lease");
        Receive(Next());
        bool released=Slot==old && Leases()==0 && (long)Get(old,"LeaseUntil")==0 && !(bool)Get(old,"Cancelled");
        if ((long)Get(old,"LeaseUntil")!=0) Set(old,"LeaseUntil",Environment.TickCount64-1);
        Hero.life=1; Frame(Host);
        Result(released && Cleanups==0 && Sent.Count==0 && !(bool)Get(old,"Cancelled"),
            "higher ACT releases unanswered ACCEPT without cleanup");
        Receive(Act(3,Guid.NewGuid().ToString("N")));
        Result(Slot!=old && Sent.Count>=3 && Sent[0].StartsWith("CSFJLEVEL|"),"next valid ACT can replace the old slot");
        Level.isSubLevel=false;
        Console.WriteLine($"Abandonment {cases-failures.Count}/{cases}");
        Check(failures.Count==0,string.Join(", ",failures));
    }
    static void Pending()
    {
        static IList Queue() => (IList)Lookup("WorldRetries",Host);
        Reset();
        Game.curCine=Blank<dc.cine.LevelTransition>();
        Receive(Act(1,Guid.NewGuid().ToString("N")));
        string token=Guid.NewGuid().ToString("N");
        Receive(Act(2,token));
        Frame(Host);
        Check(Queue().Count==1 && Sent.Count==0,"retry during cinematic or duplicate pending");
        Game.curCine=null;
        Frame(Host);
        Check(Sent.Count>=3 && Sent[0].StartsWith($"CSFJLEVEL|{Nonce}.{token}|"),"stale deferred ACT");
        var suffix=Begin(true); Sent.Clear();
        Set(typeof(MS),"s_syncQuiescedUntilTicks",long.MaxValue);
        Receive("CSFJREADY"+suffix); Frame(Host);
        Check(Sent.Count==0,"unsafe frozen approval");
        Set(typeof(MS),"s_syncQuiescedUntilTicks",0L);
        Frame(Host); Frame(Host);
        Check(Sent.Count==1 && Sent[0].StartsWith("CSFJACCEPT|"),"deferred READY did not wake once");
        Sent.Clear();
        Set(typeof(MS),"s_syncQuiescedUntilTicks",long.MaxValue);
        Receive("CSFJDONE"+suffix); Frame(Host);
        Check(Sent.Count==0,"unsafe FINISH");
        Set(typeof(MS),"s_syncQuiescedUntilTicks",0L);
        Frame(Host); Frame(Host);
        Check(Sent.Count==2 && Sent[0].StartsWith("CSFTICKET|") && Sent[1].StartsWith("CSFJFINISH|"),"deferred DONE did not wake once");
        Reset();
        Cache("_cachedHostLevelGraphsByLevelId").Remove(Id);
        Receive("CSFJGET|"+Nonce);
        int attempts=Captures;
        Frame(Host); Frame(Host);
        Check(Sent.Count==0 && Captures==attempts,"recapture before graph exists");
        Cache("_cachedHostLevelGraphsByLevelId")[Id]=Graph;
        Frame(Host);
        Check(Sent.Count>=3 && Sent[0].StartsWith("CSFJLEVEL|"),"no retry after graph arrived");
        Reset();
        Hero.life=0; Receive("CSFJGET|"+Nonce); Hero.life=1;
        var gate=Lookup("WorldControlGates",Peer);
        Set(gate,"Tokens",0); Set(gate,"RefillTick",Environment.TickCount64);
        attempts=Captures;
        Frame(Host);
        Check(Sent.Count==0 && Captures==attempts,"deferred GET bypassed HOST-07");
        foreach(var reason in new[]{"expired","disconnected","new session"})
        {
            Reset();
            Hero.life=0;
            Receive("CSFJGET|"+Nonce);
            Check(Queue().Count==1,"missing pending request");
            if (reason=="expired") Set(Queue()[0],"Expires",Environment.TickCount64-1);
            if (reason=="disconnected") Cache("_steamClients").Remove(2);
            if (reason=="new session") Set(typeof(RunLaunchCoordinator),"_hostDescriptor",null);
            Hero.life=1;
            Frame(Host);
            Cache("_steamClients")[2]=Peer;
            Set(typeof(RunLaunchCoordinator),"_hostDescriptor",Get(typeof(RunLaunchCoordinator),"_remoteDescriptor"));
            Frame(Host);
            Check(Sent.Count==0,"revived deferred control after "+reason);
        }
        Console.WriteLine("PASS deferred ACT/READY/DONE, graph arrival, budget, expiry, disconnect and run loss");
    }
    public static void Run(NetNode host,NetNode guest,object peer)
    {
        Host=host; Guest=guest; Peer=peer;
        Install(); Init();
        bool join=Measure(false), activation=Measure(true);
        var step=EnterSublevel();
        bool sub=Measure(true);
        Level.isSubLevel=false;
        bool retry=Retry();
        Check(join && activation && sub && retry,$"expected one capture per cycle and safe retry: GET={join} ACT={activation} sub={sub} event={retry}");
        Controls();
        BossOwnerLoss();
        Pending();
        Abandoned();
        Changes(step);
        FinishAck();
        Console.WriteLine("PASS activation reuse and guest fallback");
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
    $fixture = & "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -References ($refs + $assembly.Location + $proxy) -Sources @(
        "$PSScriptRoot/fixtures/EagerChallengeJoin.cs", $source)
    "DLL $((Get-FileHash -LiteralPath $assembly.Location).Hash)"
    $fixture.GetType('ActivationReuse',$true)::Run((New-TestServer),(New-Client $true),(New-TestPeer 22 2))
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    throw
} finally {
    if ($work.Parent.FullName -eq [IO.Path]::GetTempPath().TrimEnd('\','/') -and
        $work.Name -like 'tc-activation-*' -and !($work.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $work.FullName -Recurse -Force
    }
}
