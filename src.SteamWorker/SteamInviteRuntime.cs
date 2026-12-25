// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The Steam invite worker of Alpha2 part 18 (CoopSteamInviteWorker 3D574B49; this file is its SteamInviteRuntime.cs
// 4C6632FE), compiled into TwinCells.SteamWorker.dll (migration design D-M1-06, 1.8 item 1, batch B4). Changes against the
// original, each a reviewed MANUAL row of build/gates/parity-worker.txt: the hash pin of the base release and its check in
// Bind are removed (the parent passes TwinCells.dll itself); the worker process finds the main assembly by its simple name
// TwinCells (Product.Name); SetupTranspiler asserts the exact site count of its target (D-M1-24). Its 17 Harmony targets
// stay string lookups, resolved at build time by gate G-PATCH against build/worker-targets.tsv.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Newtonsoft.Json;
using Steamworks;

namespace CoopSteamPresenceProposal
{
    // Standalone worker-safe runtime. This assembly has no GameProxy/ModCore reference.
    public static class SteamInviteRuntime
    {
        const string RequestType="csfPresence1",AckType="csfPresenceAck1",NonceEnv="COOP_STEAM_INVITE_NONCE";
        const string GenericInviteError="Could not open the Steam invite list. Check console logs.";
        const BindingFlags F=BindingFlags.Static|BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        static readonly object Gate=new object();
        static readonly ConditionalWeakTable<object,BridgeOwner> Bridges=new ConditionalWeakTable<object,BridgeOwner>();
        static readonly ConcurrentQueue<BridgeOwner> RetiredWorkers=new ConcurrentQueue<BridgeOwner>();
        static readonly HashSet<ulong> ConfiguredLobbies=new HashSet<ulong>();
        static Assembly Original;static Type NetType,LobbyType,BridgeType,InProcessType,CommandType,EventType,WorkerType;
        static Harmony ParentHarmony,WorkerHarmony;static Context Current;static int Retiring,FrameThread,WorkerThread;
        static PresenceWorker WorkerPresence;static string WorkerNonce;static ulong WorkerOwnedLobby;
        [ThreadStatic] static StartScope Starting;
        [ThreadStatic] static SetupScope SettingUp;
        public static bool ParentReady {get;private set;}
        public static bool WorkerReady {get;private set;}
        // Local same-binary regression control; the player launcher clears this flag.
        public static bool ConnectStringInviteDisabled {get;}=Environment.GetEnvironmentVariable("COOP_SYNC_DISABLE_STEAM_INVITE_CONNECT_STRING")=="1";
        public static long AcceptedAcks,RejectedAcks,SetupFailures;
        sealed class StartScope {public string Nonce;public StartScope Prior;public uint ObservedAppId;public bool ReadyVerified;}
        sealed class SetupScope {public ulong Lobby;public bool Left;public SetupScope Prior;}
        sealed class SetupFailure:InvalidOperationException {public SetupFailure(string message):base(message){}}
        sealed class BridgeOwner {public string Nonce;public bool Verified;public int Pid,Retired;public long StartedTicks;public double NextCheck;public uint ObservedAppId;}
        public static uint ObservedParentAppId {get;private set;}
        public static uint ObservedWorkerAppId {get;private set;}
        sealed class Context {
            public object Net,Bridge;public CancellationTokenSource Cts;public ulong Lobby;public string Nonce;
            public PresencePublisher Publisher;public readonly ConcurrentQueue<TimedAck> Acks=new ConcurrentQueue<TimedAck>();
            public int Sending;public volatile bool Stopped;public PresenceRequest InProcess;public int Attempts;public double NextAttempt;
        }
        sealed class TimedAck {public PresenceAck Ack;public double At;}
        static double Now=>Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency;
        static object Read(object o,string n)=>o==null?null:o.GetType().GetField(n,F)?.GetValue(o)??o.GetType().GetProperty(n,F)?.GetValue(o);
        static Type T(string name)=>Original.GetType(name,true);
        static MethodInfo M(Type t,string name)=>t.GetMethods(F).Single(x=>x.Name==name&&!x.IsGenericMethod);
        static MethodInfo Own(string name)=>typeof(SteamInviteRuntime).GetMethod(name,F);
        static void Patch(Harmony h,MethodBase m,string pre=null,string post=null,string trans=null,string final=null)=>h.Patch(m,
            prefix:pre==null?null:new HarmonyMethod(Own(pre)),postfix:post==null?null:new HarmonyMethod(Own(post)),transpiler:trans==null?null:new HarmonyMethod(Own(trans)),finalizer:final==null?null:new HarmonyMethod(Own(final)),ilmanipulator:null);
        static void Bind(Assembly original)
        {
            Original=original;NetType=T("NetNode");LobbyType=T("DeadCellsMultiplayerMod.LobbySession");
            BridgeType=T("DeadCellsMultiplayerMod.SteamP2PWorkerBridge");CommandType=T("DeadCellsMultiplayerMod.WorkerCommand");
            InProcessType=T("DeadCellsMultiplayerMod.SteamP2PInProcessBridge");
            EventType=T("DeadCellsMultiplayerMod.WorkerEvent");WorkerType=T("DeadCellsMultiplayerMod.SteamP2PWorker");
        }
        public static void InitializeParent(Assembly original)
        {
            if(ParentReady)throw new InvalidOperationException("Already initialized");
            Bind(original);FrameThread=Environment.CurrentManagedThreadId;
            if(Read(NetType.Assembly.GetType("DeadCellsMultiplayerMod.ModEntry").GetField("_net",F).GetValue(null),"IsAlive") is true)
                throw new InvalidOperationException("Initialize before opening a network session");
            var h=new Harmony("local.deadcells.steaminvite.parent.1");
            try{
                InstallSetup(h);
                var steam=T("DeadCellsMultiplayerMod.SteamConnect");
                Patch(h,M(steam,"BuildWorkerStartInfoForRuntime"),post:nameof(StartInfoPostfix));
                Patch(h,M(steam,"BuildWorkerLoadAssembliesForRuntime"),post:nameof(AssembliesPostfix));
                // Patch tiny callees before Harmony compiles the caller; otherwise JIT
                // inlining can bypass the nonce/extra-assembly hooks in the worker path.
                Patch(h,M(BridgeType,"ReadReadyEvent"),post:nameof(ReadyReadPostfix));
                Patch(h,M(BridgeType,"TryStart"),nameof(StartPrefix),nameof(StartPostfix),nameof(StartTranspiler),nameof(StartFinalizer));
                var reader=BridgeType.GetNestedTypes(F).Single(x=>x.Name.StartsWith("<EventReaderLoop>",StringComparison.Ordinal));
                Patch(h,M(reader,"MoveNext"),trans:nameof(ReaderTranspiler));
                Patch(h,M(NetType,"TrySetSteamHostRichPresence"),pre:nameof(PublishPrefix));
                Patch(h,M(NetType,"Dispose"),pre:nameof(DisposePrefix),final:nameof(DisposeFinalizer));
                Patch(h,M(BridgeType,"Dispose"),pre:nameof(BridgeDisposePrefix),final:nameof(DisposeFinalizer));
                Patch(h,M(steam,"TryOpenInviteOverlay"),pre:nameof(InvitePrefix));
                var invite=steam.GetNestedTypes(F).SelectMany(x=>x.GetMethods(F)).Single(x=>x.Name.StartsWith("<TryOpenInviteOverlay>",StringComparison.Ordinal));
                Patch(h,invite,trans:nameof(InviteTranspiler));
                Patch(h,M(LobbyType,"OpenSteamHostInviteOverlay"),trans:nameof(InviteErrorTranspiler));
                ParentHarmony=h;ParentReady=true;
            }catch{h.UnpatchSelf();throw;}
        }
        public static void InitializeWorker(Assembly original,string nonce)
        {
            if(WorkerReady)throw new InvalidOperationException("Already initialized");Bind(original);
            if(!Guid.TryParseExact(nonce,"N",out _))throw new InvalidOperationException("Missing private worker owner");
            WorkerThread=Environment.CurrentManagedThreadId;var h=new Harmony("local.deadcells.steaminvite.worker.1");
            try{InstallSetup(h);WorkerNonce=nonce;WorkerPresence=new PresenceWorker(nonce);Patch(h,M(WorkerType,"HandleCommand"),pre:nameof(WorkerCommandPrefix));Patch(h,M(WorkerType,"WriteEvent"),pre:nameof(ReadyWritePrefix));WorkerHarmony=h;WorkerReady=true;}
            catch{h.UnpatchSelf();throw;}
        }
        static void InstallSetup(Harmony h)
        {
            var steam=T("DeadCellsMultiplayerMod.SteamConnect");
            Patch(h,M(steam,"TryCreateLobbyForP2PHost"),pre:nameof(SetupPrefix),post:nameof(SetupPostfix),trans:nameof(SetupTranspiler),final:nameof(SetupFinalizer));
            Patch(h,M(steam,"SetCompatibilityLobbyData"),trans:nameof(SetupTranspiler));
        }
        static void StartPrefix(out StartScope __state){__state=Starting;Starting=new StartScope{Prior=Starting,Nonce=Guid.NewGuid().ToString("N")};}
        static void StartPostfix(ref bool __result,object bridge,ref string error)
        {
            if(!__result||bridge==null)return;
            if(Starting==null||!Starting.ReadyVerified){try{M(BridgeType,"Dispose").Invoke(bridge,null);}catch{}__result=false;error="Steam worker capability or application context mismatch";return;}
            AttachBridge(bridge,Starting.Nonce,Starting.ObservedAppId);
        }
        static Exception StartFinalizer(Exception __exception,StartScope __state){Starting=__state;return __exception;}
        static void AttachBridge(object bridge,string nonce,uint observedAppId)
        {
            var owner=new BridgeOwner{Nonce=nonce,ObservedAppId=observedAppId};try{var p=(Process)Read(bridge,"_process");owner.Pid=p.Id;owner.StartedTicks=p.StartTime.ToUniversalTime().Ticks;owner.Verified=observedAppId==588650;}catch{}
            Bridges.Remove(bridge);Bridges.Add(bridge,owner);
        }
        // The game unloads its Steam client before the process exits (s_steamGone). Every SDK use in the game starts here.
        static uint ActiveAppId(){if((WorkerReady&&Environment.CurrentManagedThreadId!=WorkerThread)||(ParentReady&&!WorkerReady&&(Environment.CurrentManagedThreadId!=FrameThread||T("DeadCellsMultiplayerMod.ModEntry").GetField("s_steamGone",F).GetValue(null) is true)))return 0;try{return SteamUtils.GetAppID().m_AppId;}catch{return 0;}}
        static void ReadyWritePrefix(object evt)
        {
            if((string)Read(evt,"Type")!="ready")return;uint app=ActiveAppId();ObservedWorkerAppId=app;
            if(Environment.GetEnvironmentVariable("DCCM_STEAM_P2P_ROLE")=="host"&&Read(evt,"Success") is true){
                ulong id=Convert.ToUInt64(Read(evt,"LobbyId"));var lobby=new CSteamID(id);bool configured;lock(Gate)configured=ConfiguredLobbies.Contains(id);
                if(lobby.IsValid()&&lobby.IsLobby()&&configured)WorkerOwnedLobby=id;
                else{EventType.GetProperty("Success").SetValue(evt,false);EventType.GetProperty("Error").SetValue(evt,"Steam worker has no verified owned lobby");}
            }
            EventType.GetProperty("Payload").SetValue(evt,JsonConvert.SerializeObject(new{version=1,nonce=WorkerNonce,observedAppId=app}));
            if(app!=588650){EventType.GetProperty("Success").SetValue(evt,false);EventType.GetProperty("Error").SetValue(evt,"Steam worker application context mismatch");}
        }
        static void ReadyReadPostfix(object __result)
        {
            if(Starting==null||__result==null)return;try{string p=(string)Read(__result,"Payload");if(p==null||p.Length>256)return;var o=Newtonsoft.Json.Linq.JObject.Parse(p);uint app=(uint?)o["observedAppId"]??0;ObservedWorkerAppId=app;Starting.ObservedAppId=app;Starting.ReadyVerified=(int?)o["version"]==1&&(string)o["nonce"]==Starting.Nonce&&app==588650;}catch{}
        }
        static void StartInfoPostfix(ProcessStartInfo __result)
        {
            if(Starting!=null)__result.Environment[NonceEnv]=Starting.Nonce;
        }
        static void AssembliesPostfix(ref string[] __result)
        {
            if(Starting==null)return;
            string host=Path.GetDirectoryName(typeof(Harmony).Assembly.Location);
            var dependencies=Directory.EnumerateFiles(host,"*.dll").Where(p=>Path.GetFileName(p).StartsWith("MonoMod.",StringComparison.Ordinal)||Path.GetFileName(p).StartsWith("Mono.Cecil",StringComparison.Ordinal));
            __result=__result.Concat(dependencies).Concat(new[]{typeof(Harmony).Assembly.Location,typeof(JsonConvert).Assembly.Location,typeof(CSteamID).Assembly.Location,typeof(SteamInviteRuntime).Assembly.Location}).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        static IEnumerable<CodeInstruction> StartTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            int count=0;foreach(var i in instructions){if(i.opcode==OpCodes.Ldtoken&&i.operand is Type t&&t.FullName=="DeadCellsMultiplayerMod.SteamWorkerBootstrap"){i.operand=typeof(SteamInviteWorkerBootstrap);count++;}yield return i;}
            if(count!=1)throw new InvalidOperationException("Pinned worker bootstrap site changed");
        }
        static IEnumerable<CodeInstruction> ReaderTranspiler(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod)
        {
            var body=__originalMethod.GetMethodBody();int bridgeLocal=body.LocalVariables.Single(x=>x.LocalType.FullName=="DeadCellsMultiplayerMod.SteamP2PWorkerBridge").LocalIndex;
            int count=0;foreach(var i in instructions){yield return i;if(i.opcode==OpCodes.Call&&i.operand is MethodInfo m&&m.DeclaringType==typeof(JsonConvert)&&m.Name=="DeserializeObject"&&m.IsGenericMethod&&m.GetGenericArguments().SingleOrDefault()==EventType){
                yield return new CodeInstruction(OpCodes.Dup);yield return new CodeInstruction(OpCodes.Ldloc,bridgeLocal);yield return new CodeInstruction(OpCodes.Call,Own(nameof(ObserveEvent)));count++;
            }}if(count!=1)throw new InvalidOperationException("Pinned event parse site changed");
        }
        static void ObserveEvent(object evt,object bridge)
        {
            if((string)Read(evt,"Type")!=AckType)return;
            var c=Volatile.Read(ref Current);string payload=(string)Read(evt,"Payload");
            if(c==null||!ReferenceEquals(c.Bridge,bridge)||!ManagedCurrent(c)||payload==null||payload.Length>512){Interlocked.Increment(ref RejectedAcks);return;}
            try{var ack=JsonConvert.DeserializeObject<PresenceAck>(payload);if(ack!=null&&ack.Nonce==c.Nonce)ObservedWorkerAppId=ack.ObservedAppId;if(ack==null||ack.Nonce!=c.Nonce||ack.Sequence<=0||ack.ObservedAppId!=588650||ack.Attempts<0||ack.Attempts>3||(ack.Success&&ack.Attempts==0)||c.Acks.Count>=16){Interlocked.Increment(ref RejectedAcks);return;}c.Acks.Enqueue(new TimedAck{Ack=ack,At=Now});}
            catch{Interlocked.Increment(ref RejectedAcks);}
        }
        static bool WorkerCommandPrefix(object[] __args,ref bool __result)
        {
            object command=__args[0];string type=(string)Read(command,"Type");if(type=="stop"){WorkerPresence.Stop();return true;}if(type!=RequestType)return true;
            __result=true;PresenceRequest request=null;PresenceAck ack;
            try{
                string payload=(string)Read(command,"Payload");if(payload==null||payload.Length>512)throw new InvalidOperationException();
                request=JsonConvert.DeserializeObject<PresenceRequest>(payload);
                if((string)__args[2]!="host")ack=new PresenceAck{Nonce=request?.Nonce,Sequence=request?.Sequence??0,Error="Not a host worker"};
                else{uint app=ActiveAppId();ObservedWorkerAppId=app;bool owned=request!=null&&WorkerOwnedLobby!=0&&request.Value=="+connect_lobby "+WorkerOwnedLobby.ToString(System.Globalization.CultureInfo.InvariantCulture);ack=app==588650&&owned?WorkerPresence.Apply(request,SteamFriends.SetRichPresence):new PresenceAck{Nonce=request?.Nonce,Sequence=request?.Sequence??0,Error=app!=588650?"Steam worker application context mismatch":"Steam worker lobby ownership mismatch"};ack.ObservedAppId=app;}
            }catch{ack=new PresenceAck{Nonce=request?.Nonce,Sequence=request?.Sequence??0,Error="Invalid presence request"};}
            var evt=Activator.CreateInstance(EventType);EventType.GetProperty("Type").SetValue(evt,AckType);EventType.GetProperty("Payload").SetValue(evt,JsonConvert.SerializeObject(ack));
            M(WorkerType,"WriteEvent").Invoke(null,new[]{__args[1],evt});return false;
        }
        static bool SetupPrefix(object[] __args,ref bool __result,out SetupScope __state)
        {
            __state=SettingUp;SettingUp=new SetupScope{Prior=SettingUp};uint app=ActiveAppId();if(WorkerReady)ObservedWorkerAppId=app;else ObservedParentAppId=app;if(app==588650)return true;
            var result=Activator.CreateInstance(T("DeadCellsMultiplayerMod.SteamConnect+HostLobbyResult"));result.GetType().GetProperty("Error").SetValue(result,"Steam host application context mismatch; observed AppID="+app);__args[3]=result;__result=false;return false;
        }
        static void SetupPostfix(bool __result){if(__result&&SettingUp?.Lobby>0)lock(Gate){if(ConfiguredLobbies.Count>=32)ConfiguredLobbies.Clear();ConfiguredLobbies.Add(SettingUp.Lobby);}}
        static Exception SetupFinalizer(Exception __exception,SetupScope __state,object result,ref bool __result)
        {
            if(__exception!=null)LeaveFailedLobby();SettingUp=__state;
            if(__exception is SetupFailure&&result!=null){result.GetType().GetProperty("Error").SetValue(result,__exception.Message);__result=false;return null;}return __exception;
        }
        // Twin Cells M1 B4 (D-M1-24): the exact site count of each target (S1/W1 TryCreateLobbyForP2PHost 7: SetLobbyJoinable,
        // SetLobbyType, 5 SetLobbyData; S2/W2 SetCompatibilityLobbyData 6 SetLobbyData, tc_proto and tc_build included), as
        // build/transpilers.tsv slots 15, 16, 21 and 22 pin them; Alpha2 asserted only "> 0". Any other target expects -1,
        // which no count matches. The expected count is written into the final test (no new local), so the iterator keeps
        // the hoisted locals of the original.
        static IEnumerable<CodeInstruction> SetupTranspiler(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod)
        {
            int count=0;foreach(var i in instructions){if(i.opcode==OpCodes.Call&&i.operand is MethodInfo m&&m.DeclaringType==typeof(SteamMatchmaking)){
                string replacement=m.Name=="SetLobbyJoinable"?nameof(CheckedJoinable):m.Name=="SetLobbyType"?nameof(CheckedType):m.Name=="SetLobbyData"?nameof(CheckedData):null;
                if(replacement!=null){i.operand=Own(replacement);count++;}
            }yield return i;}if(count!=(__originalMethod?.Name=="TryCreateLobbyForP2PHost"?7:__originalMethod?.Name=="SetCompatibilityLobbyData"?6:-1))throw new InvalidOperationException("Pinned lobby setup sites changed");
        }
        static void RecordLobby(CSteamID lobby)
        {
            if(SettingUp==null)throw new SetupFailure("Missing lobby setup scope");
            if(!lobby.IsValid()||!lobby.IsLobby())throw new SetupFailure("Steam returned an invalid lobby identity");
            if(SettingUp.Lobby!=0&&SettingUp.Lobby!=lobby.m_SteamID)throw new SetupFailure("Lobby setup identity changed");SettingUp.Lobby=lobby.m_SteamID;
        }
        static bool Required(CSteamID lobby,Func<bool> action,bool optional=false)
        {
            RecordLobby(lobby);for(int i=0;i<3;i++){try{if(action())return true;}catch{if(i==2&&!optional){LeaveFailedLobby();throw new SetupFailure("Steam lobby configuration API failed");}}if(i<2&&WorkerReady)Thread.Sleep((i+1)*100);}
            if(optional)return false;Interlocked.Increment(ref SetupFailures);LeaveFailedLobby();throw new SetupFailure("Steam rejected required lobby configuration");
        }
        static bool CheckedJoinable(CSteamID lobby,bool value)=>Required(lobby,()=>SteamMatchmaking.SetLobbyJoinable(lobby,value));
        static bool CheckedType(CSteamID lobby,ELobbyType value)=>Required(lobby,()=>SteamMatchmaking.SetLobbyType(lobby,value));
        static bool CheckedData(CSteamID lobby,string key,string value)=>Required(lobby,()=>SteamMatchmaking.SetLobbyData(lobby,key,value),key=="dccm_host_steam_id");
        static void LeaveFailedLobby()
        {
            var s=SettingUp;if(s==null||s.Lobby==0||s.Left)return;s.Left=true;lock(Gate)ConfiguredLobbies.Remove(s.Lobby);try{SteamMatchmaking.LeaveLobby(new CSteamID(s.Lobby));}catch{}
        }
        static object CurrentNet()=>T("DeadCellsMultiplayerMod.ModEntry").GetField("_net",F).GetValue(null);
        static bool Snapshot(out object net,out object bridge,out CancellationTokenSource cts,out ulong lobby,out string nonce)
        {
            net=CurrentNet();bridge=null;cts=null;lobby=0;nonce=null;
            if(net==null||!(Read(net,"IsAlive") is true)||!(Read(net,"IsHost") is true)||!(Read(net,"_useSteamTransport") is true))return false;
            bridge=Read(net,"_steamBridge");cts=Read(net,"_cts") as CancellationTokenSource;
            if(bridge==null||cts==null||cts.IsCancellationRequested||Read(bridge,"_disposed") is true)return false;
            var result=Read(bridge,"HostLobbyResult");if(!(Read(result,"Success") is true))return false;
            lobby=Convert.ToUInt64(Read(result,"LobbyId"));var id=new CSteamID(lobby);if(!id.IsValid()||!id.IsLobby())return false;
            if(bridge.GetType()==BridgeType){if(!Bridges.TryGetValue(bridge,out var owner)||!owner.Verified)return false;nonce=owner.Nonce;}
            else{if(bridge.GetType()!=InProcessType)return false;lock(Gate)if(!ConfiguredLobbies.Contains(lobby))return false;nonce=null;}
            return true;
        }
        static bool ManagedCurrent(Context c)
        {
            if(c.Stopped||!ReferenceEquals(Volatile.Read(ref Current),c)||!ReferenceEquals(CurrentNet(),c.Net)||!ReferenceEquals(Read(c.Net,"_cts"),c.Cts)||!ReferenceEquals(Read(c.Net,"_steamBridge"),c.Bridge)||c.Cts.IsCancellationRequested||!(Read(c.Net,"IsHost") is true)||!(Read(c.Net,"_useSteamTransport") is true)||Read(c.Bridge,"_disposed") is true||(Read(c.Bridge,"_readerTask") is Task t&&t.IsCompleted)||Volatile.Read(ref Retiring)!=0)return false;
            var result=Read(c.Bridge,"HostLobbyResult");return Read(result,"Success") is true&&Read(result,"LobbyId") is ulong id&&id==c.Lobby;
        }
        public static void Tick()
        {
            if(!ParentReady)return;if(Environment.CurrentManagedThreadId!=FrameThread)throw new InvalidOperationException("Steam invite frame affinity changed");
            if(!Snapshot(out var net,out var bridge,out var cts,out var lobby,out var nonce)||Volatile.Read(ref Retiring)!=0){StopCurrent();return;}
            var c=Volatile.Read(ref Current);
            if(c==null||!ReferenceEquals(c.Net,net)||!ReferenceEquals(c.Bridge,bridge)||!ReferenceEquals(c.Cts,cts)||c.Lobby!=lobby){
                StopCurrent();if(WorkersStillRetiring())return;nonce=nonce??Guid.NewGuid().ToString("N");c=new Context{Net=net,Bridge=bridge,Cts=cts,Lobby=lobby,Nonce=nonce,Publisher=new PresencePublisher(nonce,"+connect_lobby "+lobby.ToString(System.Globalization.CultureInfo.InvariantCulture))};Volatile.Write(ref Current,c);
            }
            while(c.Acks.TryDequeue(out var incoming)){if(c.Publisher.Accept(incoming.Ack,incoming.At,ManagedCurrent(c)))Interlocked.Increment(ref AcceptedAcks);else Interlocked.Increment(ref RejectedAcks);}
            if(!ManagedCurrent(c)){StopCurrent();return;}
            if(c.Bridge.GetType()==BridgeType){
                if(Volatile.Read(ref c.Sending)!=0)return;var request=c.Publisher.Tick(Now,true);if(request!=null)SendWorker(c,request);
            }else{
                if(c.InProcess==null){c.InProcess=c.Publisher.Tick(Now,true);c.Attempts=0;c.NextAttempt=0;}
                if(c.InProcess!=null&&Now>=c.NextAttempt&&ManagedCurrent(c)){
                    var request=c.InProcess;c.Attempts++;bool accepted=false;
                    ObservedParentAppId=ActiveAppId();try{if(ObservedParentAppId==588650)accepted=(bool)M(c.Bridge.GetType(),"TrySetRichPresence").Invoke(c.Bridge,new object[]{"connect",request.Value,null});}catch{}
                    if(!ManagedCurrent(c)){StopCurrent();return;}
                    if(accepted||c.Attempts==3){c.InProcess=null;c.Publisher.Accept(new PresenceAck{Nonce=c.Nonce,Sequence=request.Sequence,Success=accepted,Attempts=c.Attempts,Error=accepted?null:"Presence API rejected"},Now,true);}
                    else c.NextAttempt=Now+(c.Attempts*.1);
                }
            }
        }
        static void SendWorker(Context c,PresenceRequest request)
        {
            Interlocked.Exchange(ref c.Sending,1);Task.Run(()=>{
                try{if(!ManagedCurrent(c))return;var command=Activator.CreateInstance(CommandType);CommandType.GetProperty("Type").SetValue(command,RequestType);CommandType.GetProperty("Payload").SetValue(command,JsonConvert.SerializeObject(request));
                    if(!ManagedCurrent(c))return;bool written=(bool)M(BridgeType,"TryWriteCommand").Invoke(c.Bridge,new object[]{command,null});
                    if(!written&&ManagedCurrent(c))c.Acks.Enqueue(new TimedAck{Ack=new PresenceAck{Nonce=c.Nonce,Sequence=request.Sequence,Error="Worker pipe rejected write"},At=Now});
                }catch{if(ManagedCurrent(c))c.Acks.Enqueue(new TimedAck{Ack=new PresenceAck{Nonce=c.Nonce,Sequence=request.Sequence,Error="Worker pipe failure"},At=Now});}
                finally{Interlocked.Exchange(ref c.Sending,0);}
            });
        }
        static void StopCurrent(){var prior=Interlocked.Exchange(ref Current,null);if(prior!=null){prior.Stopped=true;prior.Publisher.Stop();RetireBridge(prior.Bridge);}}
        static void RetireBridge(object bridge){if(bridge!=null&&bridge.GetType()==BridgeType&&Bridges.TryGetValue(bridge,out var owner)&&owner.Verified&&Interlocked.Exchange(ref owner.Retired,1)==0)RetiredWorkers.Enqueue(owner);}
        static bool WorkersStillRetiring()
        {
            bool pending=false;int count=RetiredWorkers.Count;for(int i=0;i<count;i++)if(RetiredWorkers.TryDequeue(out var owner)){
                bool exited=false;if(Now>=owner.NextCheck){try{using var p=Process.GetProcessById(owner.Pid);exited=p.StartTime.ToUniversalTime().Ticks!=owner.StartedTicks||p.HasExited;}catch(ArgumentException){exited=true;}catch{}owner.NextCheck=Now+.25;}
                if(!exited){pending=true;RetiredWorkers.Enqueue(owner);}
            }return pending;
        }
        static bool PublishPrefix(object __instance,ulong lobbyId,ref bool __result)
        {
            if(!(Read(__instance,"_useSteamTransport") is true))return true;
            __result=false;if(!ReferenceEquals(CurrentNet(),__instance))return false;Tick();var c=Volatile.Read(ref Current);__result=c!=null&&c.Lobby==lobbyId&&ManagedCurrent(c)&&c.Publisher.Published;return false;
        }
        static void DisposePrefix(object __instance,out bool __state)
        {
            __state=Read(__instance,"_useSteamTransport") is true;if(!__state)return;Interlocked.Increment(ref Retiring);var bridge=Read(__instance,"_steamBridge");var result=Read(bridge,"HostLobbyResult");if(Read(result,"LobbyId") is ulong id)lock(Gate)ConfiguredLobbies.Remove(id);var c=Volatile.Read(ref Current);if(c!=null&&ReferenceEquals(c.Net,__instance))StopCurrent();
        }
        static Exception DisposeFinalizer(Exception __exception,bool __state){if(__state)Interlocked.Decrement(ref Retiring);return __exception;}
        static void BridgeDisposePrefix(object __instance,out bool __state)
        {
            __state=true;Interlocked.Increment(ref Retiring);RetireBridge(__instance);var c=Volatile.Read(ref Current);if(c!=null&&ReferenceEquals(c.Bridge,__instance))StopCurrent();
        }
        static bool InvitePrefix(ulong lobbyId,ref string error,ref bool __result)
        {
            if(Snapshot(out _,out _,out _,out var owned,out _)&&owned==lobbyId)return true;
            error="No verified current Steam host lobby is available";__result=false;return false;
        }
        static IEnumerable<CodeInstruction> InviteTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            int count=0;foreach(var i in instructions){if(i.opcode==OpCodes.Call&&i.operand is MethodInfo m&&m.DeclaringType==typeof(SteamFriends)&&m.Name=="ActivateGameOverlayInviteDialog"){i.operand=Own(nameof(CheckedInviteDialog));count++;}yield return i;}if(count!=1)throw new InvalidOperationException("Pinned invite dialog site changed");
        }
        static string InviteErrorMessage(string error)=>string.IsNullOrWhiteSpace(error)?GenericInviteError:error;
        static IEnumerable<CodeInstruction> InviteErrorTranspiler(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod)
        {
            var p=__originalMethod.GetParameters();var locals=__originalMethod.GetMethodBody()?.LocalVariables;
            if(__originalMethod.DeclaringType!=LobbyType||__originalMethod.Name!="OpenSteamHostInviteOverlay"||!__originalMethod.IsStatic||__originalMethod is not MethodInfo method||method.ReturnType!=typeof(void)||p.Length!=1||p[0].ParameterType.FullName!="dc.pr.TitleScreen"||locals==null||locals.Count<2||locals[1].LocalType!=typeof(string))throw new InvalidOperationException("Pinned invite error signature changed");
            var items=instructions.ToArray();int count=0;
            for(int n=0;n<items.Length;n++){
                var i=items[n];if(i.opcode==OpCodes.Ldstr&&i.operand is string text&&text==GenericInviteError){
                    if(n+1>=items.Length||items[n+1].opcode!=OpCodes.Call||items[n+1].operand is not MethodInfo localize||localize.DeclaringType!=LobbyType||localize.Name!="Localize")throw new InvalidOperationException("Pinned invite error localization changed");
                    count++;if(!ConnectStringInviteDisabled){i.opcode=OpCodes.Ldloc_1;i.operand=null;yield return i;yield return new CodeInstruction(OpCodes.Call,Own(nameof(InviteErrorMessage)));continue;}
                }yield return i;
            }if(count!=1)throw new InvalidOperationException("Pinned invite error site changed");
        }
        static void CheckedInviteDialog(CSteamID lobby)
        {
            if(Environment.CurrentManagedThreadId!=FrameThread)throw new InvalidOperationException("Steam invitation frame affinity changed");
            ObservedParentAppId=ActiveAppId();if(ObservedParentAppId!=588650)throw new InvalidOperationException("Steam invitation application context mismatch");
            if(!Snapshot(out var net,out var bridge,out var cts,out var owned,out _)||owned!=lobby.m_SteamID)throw new InvalidOperationException("Steam invitation owner changed");
            var local=SteamUser.GetSteamID();var owner=SteamMatchmaking.GetLobbyOwner(lobby);int limit=SteamMatchmaking.GetLobbyMemberLimit(lobby),members=SteamMatchmaking.GetNumLobbyMembers(lobby);
            if(local.m_SteamID==0||owner!=local||limit<2||members<1||members>=limit)throw new InvalidOperationException("Steam lobby owner or free capacity is unavailable");
            // Overlay availability can be false while Steam is still loading it. Test
            // each click and leave the original caught-error path available for retry.
            if(!ConnectStringInviteDisabled&&!SteamUtils.IsOverlayEnabled())throw new InvalidOperationException("Steam Overlay is not ready. Open Steam Overlay with Shift+Tab, then try inviting again.");
            if(!Snapshot(out var latestNet,out var latestBridge,out var latestCts,out var latestLobby,out _)||!ReferenceEquals(net,latestNet)||!ReferenceEquals(bridge,latestBridge)||!ReferenceEquals(cts,latestCts)||latestLobby!=owned)throw new InvalidOperationException("Steam invitation owner changed");
            if(ConnectStringInviteDisabled)SteamFriends.ActivateGameOverlayInviteDialog(lobby);
            else SteamFriends.ActivateGameOverlayInviteDialogConnectString("+connect_lobby "+owned.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    public static class SteamInviteWorkerBootstrap
    {
        public static void WorkerEntry()
        {
            if(Environment.GetEnvironmentVariable("DCCM_STEAM_WORKER_MODE")!="p2p")throw new InvalidOperationException("Not a P2P worker");
            var original=AppDomain.CurrentDomain.GetAssemblies().Single(a=>a.GetName().Name=="TwinCells");
            SteamInviteRuntime.InitializeWorker(original,Environment.GetEnvironmentVariable("COOP_STEAM_INVITE_NONCE"));
            original.GetType("DeadCellsMultiplayerMod.SteamWorkerBootstrap",true).GetMethod("WorkerEntry",BindingFlags.Public|BindingFlags.Static).Invoke(null,null);
        }
    }
}
