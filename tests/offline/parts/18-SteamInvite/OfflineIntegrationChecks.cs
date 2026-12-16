using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Steamworks;
using CoopSteamPresenceProposal;

public static class SteamInviteOfflineIntegrationChecks
{
    const BindingFlags F=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
    const ulong Lobby=109212290963783681UL; // Synthetic public Chat/lobby ID, not a real lobby.
    static Assembly Base,Steam;static Type Connect,Worker,Bridge,Cmd,Ev,Fixture;static int Forwarded,SpawnIntercepts,OwnedChildId;static uint FakeChildAppId;static DateTime OwnedChildStarted;static string CapturedBootstrap,CapturedNonce,CapturedAppEnv,CapturedWorkingDirectory;static string[] CapturedAssemblies,Arguments;static bool PipeChildWanted;static Process OwnedChild;
    static readonly List<object> Rows=new List<object>();static int Failures;
    static void Check(string name,bool pass){Rows.Add(new{name,pass});if(!pass)Failures++;}
    static object Read(object o,string n)=>o.GetType().GetField(n,F)?.GetValue(o)??o.GetType().GetProperty(n,F)?.GetValue(o);
    static void Set(object o,string n,object v){var f=o.GetType().GetField(n,F);if(f!=null)f.SetValue(o,v);else o.GetType().GetProperty(n,F).SetValue(o,v);}
    static MethodInfo M(Type t,string n)=>t.GetMethods(F).Single(x=>x.Name==n&&!x.IsGenericMethod);
    static object Call(Type t,string n,params object[] args)=>M(t,n).Invoke(null,args);
    static void Fake(string name,int count=0){Fixture.GetField("FailName").SetValue(null,name);Fixture.GetField("FailuresRemaining").SetValue(null,count);}
    static int Counter(string n)=>(int)Fixture.GetField(n).GetValue(null);
    static void ClearCounter(string n)=>Fixture.GetField(n).SetValue(null,0);
    static bool WaitCreated(object[] __args,ref bool __result,MethodBase __originalMethod){if(!((MethodInfo)__originalMethod).GetGenericArguments().Any(x=>x==typeof(LobbyCreated_t)))return true;__args[1]=new LobbyCreated_t{m_eResult=EResult.k_EResultOK,m_ulSteamIDLobby=Lobby};__args[2]=false;__args[3]="";__result=true;return false;}
    static bool SteamAvailable(ref bool __result){__result=true;return false;}
    static bool NoSpawn(string typeFullName,string methodName,ProcessStartInfo startInfo,ref Process __result){
        SpawnIntercepts++;CapturedBootstrap=typeFullName;CapturedNonce=startInfo.Environment["COOP_STEAM_INVITE_NONCE"];CapturedAppEnv=startInfo.Environment["SteamAppId"];CapturedWorkingDirectory=startInfo.WorkingDirectory;__result=null;
        if(PipeChildWanted){
            var child=new ProcessStartInfo{FileName=Environment.ProcessPath,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            child.ArgumentList.Add("exec");child.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);foreach(string a in Arguments.Take(4))child.ArgumentList.Add(a);child.ArgumentList.Add("pipechild");
            foreach(var p in startInfo.Environment.Where(p=>p.Key.StartsWith("DCCM_STEAM_",StringComparison.Ordinal)||p.Key=="COOP_STEAM_INVITE_NONCE"))child.Environment[p.Key]=p.Value;
            if(FakeChildAppId!=0)child.Environment["COOP_OFFLINE_APPID"]=FakeChildAppId.ToString();
            OwnedChild=Process.Start(child);OwnedChildId=OwnedChild.Id;OwnedChildStarted=OwnedChild.StartTime;__result=OwnedChild;
        }return false;
    }
    static bool NoForward(){Forwarded++;return false;}
    static void CaptureAssemblies(string[] __result)=>CapturedAssemblies=__result;
    static void Hook(Harmony h,MethodBase m,string prefix=null,string postfix=null)=>h.Patch(m,prefix:prefix==null?null:new HarmonyMethod(typeof(SteamInviteOfflineIntegrationChecks).GetMethod(prefix,F)),postfix:postfix==null?null:new HarmonyMethod(typeof(SteamInviteOfflineIntegrationChecks).GetMethod(postfix,F)));
    public static int Main(string[] args)
    {
        // Bootstrap uses reflection only until the fake Steamworks assembly is loaded.
        string host=args[1],game=args[2],worker=args[3];
        AssemblyLoadContext.Default.Resolving+=(ctx,n)=>{foreach(var d in new[]{Path.GetDirectoryName(args[0]),host,Path.Combine(game,"coremod","cache"),Path.GetDirectoryName(worker)}){string p=Path.Combine(d,n.Name+".dll");if(File.Exists(p))return ctx.LoadFromAssemblyPath(Path.GetFullPath(p));}return null;};
        Steam=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[0]));AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(worker));
        return Run(args);
    }
    static int Run(string[] args)
    {
        try{
            Base=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[3])),"TwinCells.dll"));
            Connect=Base.GetType("DeadCellsMultiplayerMod.SteamConnect",true);Worker=Base.GetType("DeadCellsMultiplayerMod.SteamP2PWorker",true);Bridge=Base.GetType("DeadCellsMultiplayerMod.SteamP2PWorkerBridge",true);Cmd=Base.GetType("DeadCellsMultiplayerMod.WorkerCommand",true);Ev=Base.GetType("DeadCellsMultiplayerMod.WorkerEvent",true);Fixture=Steam.GetType("Steamworks.OfflineFixture",true);
            var h=new Harmony("offline.steaminvite.fixture");
            var wait=Connect.GetMethods(F).Single(x=>x.Name=="TryWaitForCallResult").MakeGenericMethod(typeof(LobbyCreated_t));Hook(h,wait,nameof(WaitCreated));
            Arguments=args;if(args[4]=="pipechild"){RunPipeChild(h);return 0;}if(args[4]=="worker")RunWorker(h);else if(args[4]=="retire")RunUnpublishedRetire();else RunParent(h);
        }catch(Exception e){Check("Unhandled fixture exception: "+e.GetBaseException().ToString(),false);}
        finally{if(OwnedChild!=null){try{if(!ChildExited()){using var p=Process.GetProcessById(OwnedChildId);if(p.StartTime==OwnedChildStarted){p.Kill(true);p.WaitForExit(3000);}}Check("owned fake worker exited",ChildExited());}finally{OwnedChild.Dispose();}}}
        Console.WriteLine(JsonConvert.SerializeObject(new{result=Failures==0?"PASS":"FAIL",checks=Rows.Count,failures=Failures,rows=Rows,steamApiInitialized=false,accountCalls=false,gameLaunched=false}));return Failures==0?0:2;
    }
    static object Result(){var t=Base.GetType("DeadCellsMultiplayerMod.SteamConnect+HostLobbyResult",true);var r=Activator.CreateInstance(t);Set(r,"Success",true);Set(r,"LobbyId",Lobby);return r;}
    static object Net(object bridge,CancellationTokenSource cts){var t=Base.GetType("NetNode",true);var n=RuntimeHelpers.GetUninitializedObject(t);Set(n,"_useSteamTransport",true);Set(n,"_role",Enum.ToObject(t.GetField("_role",F).FieldType,1));Set(n,"_cts",cts);Set(n,"_steamBridge",bridge);Base.GetType("DeadCellsMultiplayerMod.ModEntry").GetField("_net",F).SetValue(null,n);return n;}
    static bool Published(){var c=typeof(SteamInviteRuntime).GetField("Current",F).GetValue(null);return c!=null&&(bool)Read(Read(c,"Publisher"),"Published");}
    static void RunParent(Harmony h)
    {
        Hook(h,M(Base.GetType("DeadCellsMultiplayerMod.ModEntry"),"EnsureSteamApiForNetworking"),nameof(SteamAvailable));
        SteamInviteRuntime.InitializeParent(Base);Check("actual parent hooks installed",SteamInviteRuntime.ParentReady);
        Fixture.GetField("AppId").SetValue(null,480U);Check("wrong active SDK AppID fails before lobby creation",!Create()&&SteamInviteRuntime.ObservedParentAppId==480);Fixture.GetField("AppId").SetValue(null,588650U);
        Fake("SetLobbyJoinable",3);ClearCounter("LeaveCalls");Check("required joinable rejection fails setup and leaves once",!Create()&&Counter("LeaveCalls")==1&&Counter("FailuresRemaining")==0);
        Fake("data:dccm_protocol",3);ClearCounter("LeaveCalls");Check("mandatory metadata rejection fails setup and leaves once",!Create()&&Counter("LeaveCalls")==1);
        Fake("data:dccm_host_steam_id",3);ClearCounter("LeaveCalls");Check("optional owner metadata retains owner fallback",Create()&&Counter("LeaveCalls")==0);
        Fake("SetLobbyJoinable",2);Check("bounded setup retry recovers",Create()&&Counter("FailuresRemaining")==0&&Counter("Capacity")==4);
        var inType=Base.GetType("DeadCellsMultiplayerMod.SteamP2PInProcessBridge",true);var b=RuntimeHelpers.GetUninitializedObject(inType);Set(b,"<HostLobbyResult>k__BackingField",Result());Set(b,"_role",Enum.ToObject(inType.GetField("_role",F).FieldType,1));
        using var cts=new CancellationTokenSource();Net(b,cts);Fake("presence",2);ClearCounter("PresenceCalls");int thread=Environment.CurrentManagedThreadId;
        SteamInviteRuntime.Tick();Check("inprocess one API attempt on frame thread",Counter("PresenceCalls")==1&&Counter("LastThread")==thread&&!Published());
        SteamInviteRuntime.Tick();Check("inprocess retry has no immediate loop or sleep",Counter("PresenceCalls")==1);
        Thread.Sleep(120);SteamInviteRuntime.Tick();Thread.Sleep(220);SteamInviteRuntime.Tick();Check("inprocess retry reaches acknowledged publication on same thread",Counter("PresenceCalls")==3&&Published()&&Counter("LastThread")==thread);
        int affinityBefore=Counter("PresenceCalls"),appAffinityBefore=Counter("AppIdCalls");bool affinity=Task.Run(()=>{try{SteamInviteRuntime.Tick();return false;}catch(InvalidOperationException){return true;}}).GetAwaiter().GetResult();Check("off-frame caller cannot execute SDK work",affinity&&Counter("PresenceCalls")==affinityBefore&&Counter("AppIdCalls")==appAffinityBefore&&Counter("AppIdThread")==thread);
        var lobby=Base.GetType("DeadCellsMultiplayerMod.LobbySession");lobby.GetField("_steamLobbyId",F).SetValue(null,Lobby);ClearCounter("InviteCalls");object[] probeInvite={Lobby,null};bool probeOk=(bool)M(Connect,"TryOpenInviteOverlay").Invoke(null,probeInvite);Check("actual invite preflight: "+(string)probeInvite[1],probeOk);if(probeOk){ClearCounter("InviteCalls");Call(lobby,"OpenSteamHostInviteOverlay",new object[]{null});}Check("actual outer host invite passes owned lobby to overlay",Counter("InviteCalls")==1&&(ulong)Fixture.GetField("InvitedLobby").GetValue(null)==Lobby);
        object[] wrong={(0x0110000100000000UL + 42000100UL),null};bool ok=(bool)M(Connect,"TryOpenInviteOverlay").Invoke(null,wrong);Check("individual ID cannot reach invite dialog",!ok&&Counter("InviteCalls")==1);
        wrong=new object[]{Lobby+1,null};ok=(bool)M(Connect,"TryOpenInviteOverlay").Invoke(null,wrong);Check("stale other lobby cannot reach invite dialog",!ok&&Counter("InviteCalls")==1);
        Fixture.GetField("AppId").SetValue(null,480U);wrong=new object[]{Lobby,null};ok=(bool)M(Connect,"TryOpenInviteOverlay").Invoke(null,wrong);Check("wrong observed invitation AppID cannot reach overlay",!ok&&Counter("InviteCalls")==1&&SteamInviteRuntime.ObservedParentAppId==480);Fixture.GetField("AppId").SetValue(null,588650U);
        Fixture.GetField("MemberCount").SetValue(null,4);wrong=new object[]{Lobby,null};ok=(bool)M(Connect,"TryOpenInviteOverlay").Invoke(null,wrong);Check("full native lobby cannot reach invitation overlay",!ok&&Counter("InviteCalls")==1);Fixture.GetField("MemberCount").SetValue(null,1);
        Fixture.GetField("OwnerId").SetValue(null,(0x0110000100000000UL + 42000101UL));wrong=new object[]{Lobby,null};ok=(bool)M(Connect,"TryOpenInviteOverlay").Invoke(null,wrong);Check("transferred native lobby owner cannot reach invitation overlay",!ok&&Counter("InviteCalls")==1);Fixture.GetField("OwnerId").SetValue(null,0UL);
        cts.Cancel();int before=Counter("PresenceCalls");SteamInviteRuntime.Tick();Check("cancelled owner never republishes",Counter("PresenceCalls")==before&&!Published());
        var util=AppDomain.CurrentDomain.GetAssemblies().Single(a=>a.GetName().Name=="ModCore").GetType("ModCore.Utilities.WorkerProcessUtils",true);
        foreach(var m in util.GetMethods(F).Where(x=>x.Name=="StartWorkerProcess"))Hook(h,m,nameof(NoSpawn));Hook(h,M(Connect,"BuildWorkerLoadAssembliesForRuntime"),postfix:nameof(CaptureAssemblies));
        var start=M(Bridge,"TryStart");var ps=start.GetParameters();object[] a={Enum.ToObject(ps[0].ParameterType,1),new CSteamID(0),1234,"127.0.0.1",Enum.ToObject(ps[4].ParameterType,0),null,null};start.Invoke(null,a);
        Check("actual p2p bootstrap substituted without spawning: count="+SpawnIntercepts+" type="+CapturedBootstrap+" nonce="+Guid.TryParseExact(CapturedNonce,"N",out _)+" error="+(string)a[6],SpawnIntercepts==1&&CapturedBootstrap.StartsWith(typeof(SteamInviteWorkerBootstrap).FullName+",",StringComparison.Ordinal)&&Guid.TryParseExact(CapturedNonce,"N",out _));
        Check("actual extra assembly list includes small worker and Harmony: "+string.Join(";",CapturedAssemblies??Array.Empty<string>()),CapturedAssemblies.Contains(typeof(SteamInviteRuntime).Assembly.Location)&&CapturedAssemblies.Contains(typeof(Harmony).Assembly.Location));
        Check("actual worker start keeps official AppID environment and cwd",CapturedAppEnv=="588650"&&CapturedWorkingDirectory==Environment.CurrentDirectory);
        CheckActualPipeRoundtrip(start,ps);
        CheckWorkerReader();
    }
    static bool Create(){var m=M(Connect,"TryCreateLobbyForP2PHost");object[] a={1234,"127.0.0.1",Enum.ToObject(m.GetParameters()[2].ParameterType,0),null};return (bool)m.Invoke(null,a)&&(bool)Read(a[3],"Success");}
    static void CheckWorkerReader()
    {
        var b=RuntimeHelpers.GetUninitializedObject(Bridge);Set(b,"<HostLobbyResult>k__BackingField",Result());Set(b,"_disposed",false);Set(b,"_commandSync",new object());var output=new MemoryStream();Set(b,"_commandWriter",new StreamWriter(output,new UTF8Encoding(false),1024,true));Set(b,"_warnings",new ConcurrentQueue<string>());Set(b,"_process",Process.GetCurrentProcess());
        var packetType=Base.GetType("DeadCellsMultiplayerMod.SteamP2PWorkerPacket");var channel=typeof(Channel).GetMethods().Single(x=>x.Name=="CreateUnbounded"&&x.GetParameters().Length==0).MakeGenericMethod(packetType).Invoke(null,null);Set(b,"_packets",channel);
        using var cts=new CancellationTokenSource();Set(b,"_readerCts",cts);Net(b,cts);string nonce=Guid.NewGuid().ToString("N");typeof(SteamInviteRuntime).GetMethod("AttachBridge",F).Invoke(null,new object[]{b,nonce,588650U});SteamInviteRuntime.Tick();
        SpinWait.SpinUntil(()=>output.Length>0,1000);Thread.Sleep(20);string wire=Encoding.UTF8.GetString(output.ToArray()).Trim();var request=JObject.Parse(wire);var payload=JsonConvert.DeserializeObject<PresenceRequest>((string)request["Payload"]);
        Check("worker RPC uses versioned request and current nonce",(string)request["Type"]=="csfPresence1"&&payload.Nonce==nonce&&!Published());
        var ack=new{Type="csfPresenceAck1",Payload=JsonConvert.SerializeObject(new PresenceAck{Nonce=nonce,Sequence=payload.Sequence,Success=true,Attempts=1,ObservedAppId=588650})};
        long rejected=SteamInviteRuntime.RejectedAcks;
        var wrong=new{Type="csfPresenceAck1",Payload=JsonConvert.SerializeObject(new PresenceAck{Nonce=Guid.NewGuid().ToString("N"),Sequence=payload.Sequence,Success=true,Attempts=1,ObservedAppId=588650})};
        var wrongSeq=new{Type="csfPresenceAck1",Payload=JsonConvert.SerializeObject(new PresenceAck{Nonce=nonce,Sequence=payload.Sequence+1,Success=true,Attempts=1,ObservedAppId=588650})};
        var malformed=new{Type="csfPresenceAck1",Payload="{not-json"};
        string line=JsonConvert.SerializeObject(wrong)+"\n"+JsonConvert.SerializeObject(wrongSeq)+"\n"+JsonConvert.SerializeObject(malformed)+"\n"+JsonConvert.SerializeObject(ack)+"\n"+JsonConvert.SerializeObject(ack)+"\n"+JsonConvert.SerializeObject(new{Type="warn",Error="offline ordinary warning"})+"\n";
        var input=new HoldStream(Encoding.UTF8.GetBytes(line));var reader=new StreamReader(input);Set(b,"_eventReader",reader);var task=(Task)M(Bridge,"EventReaderLoop").Invoke(b,new object[]{cts.Token});Set(b,"_readerTask",task);
        SpinWait.SpinUntil(()=>SteamInviteRuntime.AcceptedAcks>0||((ConcurrentQueue<string>)Read(b,"_warnings")).Count>0,1000);SteamInviteRuntime.Tick();
        Check("actual parsed event ACK reaches publisher",Published()&&SteamInviteRuntime.AcceptedAcks>0);
        Check("actual reader rejects wrong nonce sequence malformed and replay ACK",SteamInviteRuntime.RejectedAcks>=rejected+4);
        Check("ordinary reader warnings are preserved",((ConcurrentQueue<string>)Read(b,"_warnings")).Contains("offline ordinary warning"));
        var current=typeof(SteamInviteRuntime).GetField("Current",F).GetValue(null);var inType=Base.GetType("DeadCellsMultiplayerMod.SteamP2PInProcessBridge",true);var replacement=RuntimeHelpers.GetUninitializedObject(inType);Set(replacement,"<HostLobbyResult>k__BackingField",Result());using var newCts=new CancellationTokenSource();Net(replacement,newCts);long beforeRaw=SteamInviteRuntime.RejectedAcks;int pending=(int)Read(Read(current,"Acks"),"Count");var stale=Activator.CreateInstance(Ev);Set(stale,"Type","csfPresenceAck1");Set(stale,"Payload",(string)JObject.FromObject(ack)["Payload"]);typeof(SteamInviteRuntime).GetMethod("ObserveEvent",F).Invoke(null,new[]{stale,b});Check("raw NetRef replacement rejects old ACK before frame tick",SteamInviteRuntime.RejectedAcks==beforeRaw+1&&(int)Read(Read(current,"Acks"),"Count")==pending);
        int before=Counter("PresenceCalls");cts.Cancel();SteamInviteRuntime.Tick();Check("reader owner cancellation stops lease",!Published());Check("live prior worker blocks replacement SDK publication",!Published()&&Counter("PresenceCalls")==before);
        Set(b,"_disposed",true);input.End();reader.Dispose();
    }
    static void RunWorker(Harmony h)
    {
        Environment.SetEnvironmentVariable("DCCM_STEAM_WORKER_MODE","p2p");string nonce=Guid.NewGuid().ToString("N");Environment.SetEnvironmentVariable("COOP_STEAM_INVITE_NONCE","invalid");Hook(h,M(Base.GetType("DeadCellsMultiplayerMod.SteamWorkerBootstrap"),"WorkerEntry"),nameof(NoForward));bool denied=false;try{SteamInviteWorkerBootstrap.WorkerEntry();}catch(InvalidOperationException){denied=true;}Check("worker without owner nonce never forwards or touches API",denied&&Forwarded==0&&Counter("PresenceCalls")==0&&Counter("AppIdCalls")==0);
        Environment.SetEnvironmentVariable("COOP_STEAM_INVITE_NONCE",nonce);Environment.SetEnvironmentVariable("DCCM_STEAM_P2P_ROLE","host");SteamInviteWorkerBootstrap.WorkerEntry();Check("small worker installs and forwards original entry once",SteamInviteRuntime.WorkerReady&&Forwarded==1);Create();using(var readyBytes=new MemoryStream()){using var readyWriter=new StreamWriter(readyBytes);var ready=Activator.CreateInstance(Ev);Set(ready,"Type","ready");Set(ready,"Success",true);Set(ready,"LobbyId",Lobby);Call(Worker,"WriteEvent",readyWriter,ready);}
        Fake("presence",2);ClearCounter("PresenceCalls");var request=new PresenceRequest{Nonce=nonce,Sequence=1,Key="connect",Value="+connect_lobby "+Lobby};var ack=Dispatch(request);
        Check("actual worker command ACK reflects API retry result and observed AppID",ack.Success&&ack.Attempts==3&&Counter("PresenceCalls")==3&&ack.ObservedAppId==588650);
        int before=Counter("PresenceCalls");Check("actual duplicate request replays ACK",Dispatch(request).Success&&Counter("PresenceCalls")==before);
        var alienLobby=new PresenceRequest{Nonce=nonce,Sequence=2,Key="connect",Value="+connect_lobby "+(Lobby+1)};Check("actual worker rejects another lobby with valid nonce",!Dispatch(alienLobby).Success&&Counter("PresenceCalls")==before);
        int appCalls=Counter("AppIdCalls");var offThread=Task.Run(()=>Dispatch(request)).GetAwaiter().GetResult();Check("off-worker thread cannot query SDK or write presence",!offThread.Success&&Counter("AppIdCalls")==appCalls&&Counter("PresenceCalls")==before);
        Fixture.GetField("AppId").SetValue(null,480U);var appMismatch=Dispatch(request);Check("actual worker rejects changed active SDK AppID without presence write",!appMismatch.Success&&appMismatch.ObservedAppId==480&&Counter("PresenceCalls")==before);Fixture.GetField("AppId").SetValue(null,588650U);
        request=new PresenceRequest{Nonce=Guid.NewGuid().ToString("N"),Sequence=2,Key="connect",Value="+connect_lobby "+Lobby};Check("actual wrong worker nonce never calls API",!Dispatch(request).Success&&Counter("PresenceCalls")==before);
        request=new PresenceRequest{Nonce=nonce,Sequence=2,Key="connect",Value="+connect_lobby "+Lobby};Fake("presence",3);ack=Dispatch(request);Check("actual false result returns failed ACK",!ack.Success&&ack.Attempts==3&&Counter("PresenceCalls")==before+3);
        var cmd=Activator.CreateInstance(Cmd);Set(cmd,"Type","stop");using var bytes=new MemoryStream();using var w=new StreamWriter(bytes);object[] stop={cmd,w,"host",0UL,0UL,true};M(Worker,"HandleCommand").Invoke(null,stop);before=Counter("PresenceCalls");request.Sequence=3;Check("actual stop rejects later publication",!Dispatch(request).Success&&Counter("PresenceCalls")==before);
    }
    static PresenceAck Dispatch(PresenceRequest req){var cmd=Activator.CreateInstance(Cmd);Set(cmd,"Type","csfPresence1");Set(cmd,"Payload",JsonConvert.SerializeObject(req));using var bytes=new MemoryStream();using var w=new StreamWriter(bytes,new UTF8Encoding(false),1024,true);object[] a={cmd,w,"host",0UL,0UL,true};M(Worker,"HandleCommand").Invoke(null,a);w.Flush();var evt=JObject.Parse(Encoding.UTF8.GetString(bytes.ToArray()).Trim());Check("worker reply remains versioned non-gameplay event",(string)evt["Type"]=="csfPresenceAck1");return JsonConvert.DeserializeObject<PresenceAck>((string)evt["Payload"]);}
    static void CheckActualPipeRoundtrip(MethodInfo start,ParameterInfo[] ps)
    {
        PipeChildWanted=true;object[] a={Enum.ToObject(ps[0].ParameterType,1),new CSteamID(0),1234,"127.0.0.1",Enum.ToObject(ps[4].ParameterType,0),null,null};
        bool ok=(bool)start.Invoke(null,a);var bridge=a[5];Check("actual bridge establishes two local fake-worker pipes: "+(string)a[6],ok&&bridge!=null);
        if(!ok||bridge==null)return;
        try{
            using var cts=new CancellationTokenSource();Net(bridge,cts);SteamInviteRuntime.Tick();
            for(int i=0;i<100&&!Published();i++){Thread.Sleep(10);SteamInviteRuntime.Tick();}
            Check("actual worker-pipe command and reader ACK roundtrip publishes",Published());
            cts.Cancel();SteamInviteRuntime.Tick();Check("actual pipe owner cancellation cannot retain publication",!Published());
        }finally{M(Bridge,"Dispose").Invoke(bridge,null);SteamInviteRuntime.Tick();}
        Check("actual bridge disposal closes only owned fake worker",Read(bridge,"_disposed") is true && SpinWait.SpinUntil(ChildExited, TimeSpan.FromSeconds(5)));
        FakeChildAppId=480;object[] bad={Enum.ToObject(ps[0].ParameterType,1),new CSteamID(0),1234,"127.0.0.1",Enum.ToObject(ps[4].ParameterType,0),null,null};bool rejected=!(bool)start.Invoke(null,bad);Check("actual worker READY rejects wrong observed AppID despite expected environment",rejected&&SteamInviteRuntime.ObservedWorkerAppId==480&&CapturedAppEnv=="588650");FakeChildAppId=0;
    }
    static bool ChildExited(){try{using var p=Process.GetProcessById(OwnedChildId);return p.StartTime!=OwnedChildStarted||p.HasExited;}catch(ArgumentException){return true;}}
    static void RunUnpublishedRetire()
    {
        SteamInviteRuntime.InitializeParent(Base);Create();var b=RuntimeHelpers.GetUninitializedObject(Bridge);Set(b,"_process",Process.GetCurrentProcess());typeof(SteamInviteRuntime).GetMethod("AttachBridge",F).Invoke(null,new object[]{b,Guid.NewGuid().ToString("N"),588650U});
        var queue=typeof(SteamInviteRuntime).GetField("RetiredWorkers",F).GetValue(null);Check("unpublished worker starts outside publisher",typeof(SteamInviteRuntime).GetField("Current",F).GetValue(null)==null);
        for(int i=0;i<2;i++){object[] a={b,null};typeof(SteamInviteRuntime).GetMethod("BridgeDisposePrefix",F).Invoke(null,a);typeof(SteamInviteRuntime).GetMethod("DisposeFinalizer",F).Invoke(null,new object[]{null,a[1]});}
        Check("disposal prefix retires unpublished verified worker exactly once",(int)Read(queue,"Count")==1);
        var t=Base.GetType("DeadCellsMultiplayerMod.SteamP2PInProcessBridge",true);var replacement=RuntimeHelpers.GetUninitializedObject(t);Set(replacement,"<HostLobbyResult>k__BackingField",Result());using var cts=new CancellationTokenSource();Net(replacement,cts);ClearCounter("PresenceCalls");SteamInviteRuntime.Tick();Check("unpublished live worker blocks replacement SDK calls",Counter("PresenceCalls")==0&&!Published());
    }
    static void RunPipeChild(Harmony h)
    {
        Hook(h,M(Base.GetType("DeadCellsMultiplayerMod.SteamWorkerBootstrap"),"WorkerEntry"),nameof(NoForward));SteamInviteWorkerBootstrap.WorkerEntry();if(uint.TryParse(Environment.GetEnvironmentVariable("COOP_OFFLINE_APPID"),out var app))Fixture.GetField("AppId").SetValue(null,app);
        using var commands=new NamedPipeClientStream(".",Environment.GetEnvironmentVariable("DCCM_STEAM_P2P_COMMAND_PIPE"),PipeDirection.In,PipeOptions.Asynchronous);
        using var events=new NamedPipeClientStream(".",Environment.GetEnvironmentVariable("DCCM_STEAM_P2P_EVENT_PIPE"),PipeDirection.Out,PipeOptions.Asynchronous);
        commands.Connect(5000);events.Connect(5000);using var reader=new StreamReader(commands);using var writer=new StreamWriter(events,new UTF8Encoding(false)){AutoFlush=true};bool created=Create();
        var ready=Activator.CreateInstance(Ev);Set(ready,"Type","ready");Set(ready,"Success",created);Set(ready,"LobbyId",Lobby);Set(ready,"SteamId",(0x0110000100000000UL + 42000100UL));Set(ready,"HostIp","127.0.0.1");Set(ready,"HostPort",1234);Set(ready,"PersonaName","offline-fixture");Call(Worker,"WriteEvent",writer,ready);
        string line;while((line=reader.ReadLine())!=null){var command=JsonConvert.DeserializeObject(line,Cmd);object[] a={command,writer,"host",0UL,0UL,true};M(Worker,"HandleCommand").Invoke(null,a);if(!(bool)a[5])break;}
    }
    sealed class HoldStream:Stream
    {
        readonly byte[] data;int at;readonly TaskCompletionSource<int> end=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);public HoldStream(byte[] b){data=b;}public void End()=>end.TrySetResult(0);
        public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;public override long Length=>data.Length;public override long Position{get=>at;set=>throw new NotSupportedException();}
        public override int Read(byte[] b,int o,int n)=>ReadAsync(b.AsMemory(o,n)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken ct=default){if(at<data.Length){int n=Math.Min(b.Length,data.Length-at);data.AsMemory(at,n).CopyTo(b);at+=n;return n;}return await end.Task;}
        public override void Flush(){}public override long Seek(long x,SeekOrigin o)=>throw new NotSupportedException();public override void SetLength(long x)=>throw new NotSupportedException();public override void Write(byte[]b,int o,int n)=>throw new NotSupportedException();protected override void Dispose(bool d){End();base.Dispose(d);}
    }
}
