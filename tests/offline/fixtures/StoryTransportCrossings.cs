using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Steamworks;

public static partial class StoryTransportProbe
{
    // Only the socket/SDK/worker boundary is substituted. Capture the bytes after the
    // real writer and compatibility prefixes, then give those bytes to the other reader.
    sealed class StoryStream : NetworkStream
    {
        private StoryStream() : base(null!) {}
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken ct=default)
        { Output(this).Enqueue(Encoding.UTF8.GetString(buffer.Span).TrimEnd()); return ValueTask.CompletedTask; }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        protected override void Dispose(bool disposing) {}
    }
    static readonly ConcurrentDictionary<object,ConcurrentQueue<string>> Writes = new();
    static ConcurrentQueue<string> Output(object key) => Writes.GetOrAdd(key,_=>new());
    public static bool FixtureConnected(object __instance,ref bool __result)
    {
        if(Get(__instance,"_stream") is not StoryStream) return true;
        __result=true; return false;
    }
    static void Capture(object bridge,ulong destination,EP2PSend mode,int channel,byte[] bytes)
    {
        bool fromHost=(ulong)Read(bridge,"LocalSteamId")==HostId;
        Check(destination==(fromHost?PartnerId:HostId) && channel==(fromHost?1:0) &&
            mode==EP2PSend.k_EP2PSendReliable,"authenticated reliable Steam egress");
        Output(bridge).Enqueue(Encoding.UTF8.GetString(bytes).TrimEnd());
    }
    public static bool SendSteam(object __instance,ulong __0,EP2PSend __1,int __2,byte[] __3,ref string __4,ref bool __result)
    { Capture(__instance,__0,__1,__2,__3); __4=""; __result=true; return false; }
    public static bool SendTracked(object __instance,ulong __0,EP2PSend __1,int __2,byte[] __3,ref Task<bool> __result)
    { Capture(__instance,__0,__1,__2,__3); __result=Task.FromResult(true); return false; }
    static void InstallWriters(Assembly mod,Harmony h)
    {
        var node=mod.GetType("NetNode")!;
        void Prefix(Type t,string name,Type impl,string prefix) =>
            h.Patch(t.GetMethod(name,I)!,prefix:new HarmonyMethod(impl.GetMethod(prefix,S)!));
        Prefix(node,"HasAnyConnection",typeof(StoryTransportProbe),nameof(FixtureConnected));
        foreach(string name in new[]{"SteamP2PInProcessBridge","SteamP2PWorkerBridge"})
        {
            var t=mod.GetType("DeadCellsMultiplayerMod."+name)!;
            Prefix(t,"TrySend",typeof(StoryTransportProbe),nameof(SendSteam));
            Prefix(t,"SendTrackedAsync",typeof(StoryTransportProbe),nameof(SendTracked));
        }
        foreach(string writer in new[]{"SendLineToClientSafe","SendLineToSteamClientSafe"})
        {
            string sub=writer=="SendLineToClientSafe"?"_1":"_2"; // build/patch-methods.tsv target slots
            Prefix(node,writer,mod.GetType("CoopSyncFixes")!,"__tcCounter_AddressWireToPeer"+sub);
            Prefix(node,writer,mod.GetType("CoopSyncFixes")!,"__tcCounter_StampConnectionId"+sub);
        }
        Prefix(node,"SendLineToClientSafe",mod.GetType("LobbyCap")!,"BeforeSendToClient");
    }
    static object TcpPeer(object node)
    {
        var t=node.GetType().GetNestedType("ClientConnection",BindingFlags.NonPublic)!;
        var peer=Empty(t);
        foreach (var name in new[]{"WorldWrites","TcpWrites"})
            Set(peer,name,Activator.CreateInstance(t.GetField(name,I)!.FieldType,true)!);
        Set(peer,"Receive",Activator.CreateInstance(t.GetField("Receive",I)!.FieldType,I,null,[16384,16777216],null)!);
        Set(peer,"<AssignedId>k__BackingField",2);
        Set(peer,"<Stream>k__BackingField",Empty(typeof(StoryStream)));
        Set(peer,"<SendLock>k__BackingField",new SemaphoreSlim(1,1));
        return peer;
    }

    public class PairStoryStore : DispatchProxy
    {
        internal object Player = null!;
        internal string Key = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_Player" => Player,
            "get_PairKey" => Key,
            "Read" => Data(method.ReturnType, new { Durable = new { Number = 0, Digest = "" }, Facts = Array.Empty<object>() }),
            _ => throw new InvalidOperationException(method.Name)
        };
    }

    sealed class Pair
    {
        internal readonly object H,R,Peer;
        internal object B;
        readonly Assembly mod;
        readonly string backend;
        readonly bool steam,worker;
        readonly object hostOutput,replicaOutput;
        readonly Dictionary<object,object> recorders=new();
        readonly Dictionary<object,string> folders=new();
        internal readonly List<string> HostReplies=new();
        object? HostBridge => steam?hostOutput:null;
        object? ReplicaBridge => steam?replicaOutput:null;
        internal Pair(object host,object replica,string transport)
        {
            H=host; R=replica; backend=transport; steam=backend!="tcp"; worker=backend=="worker"; mod=H.GetType().Assembly;
            Set(H,"_useSteamTransport",steam); Set(R,"_useSteamTransport",steam); Set(R,"ID",2); Set(R,"_clientBaselineReceived",1);
            if(steam)
            {
                hostOutput=ConfigureBridge(H,worker,true); replicaOutput=ConfigureBridge(R,worker);
                Set(R,"_hasRemote",true);
                var t=H.GetType().GetNestedType("SteamClientConnection",BindingFlags.NonPublic)!;
                Peer=Activator.CreateInstance(t,[new CSteamID(PartnerId),2])!;
                ((IDictionary)Get(H,"_steamClients")).Add(2,Peer);
                ((IDictionary)Get(H,"_steamClientIdsBySteam")).Add(PartnerId,2);
            }
            else
            {
                Peer=TcpPeer(H); ((IDictionary)Get(H,"_clients")).Add(2,Peer);
                hostOutput=Read(Peer,"Stream");
                replicaOutput=Empty(typeof(StoryStream));
                Set(R,"_stream",replicaOutput); Set(R,"_sendLock",new SemaphoreSlim(1,1));
            }
            Call(Peer,"TryCompleteHandshake");
            var hb=Binding(H,steam,true,recorders,folders); var rb=Binding(R,steam,false,recorders,folders);
            var b=JsonSerializer.SerializeToNode(hb)!;
            b["Store"]!["Partner"]=JsonSerializer.SerializeToNode(Read(Read(rb,"Store"),"Partner"));
            B=b.Deserialize(hb.GetType())!;
        }
        internal void Select(object node)
        {
            // These are two PCs sharing one test process. Selecting their process-local
            // singleton must not run the real session-replacement/reader-retirement setter.
            mod.GetType("DeadCellsMultiplayerMod.LobbySession")!.GetField("<NetRef>k__BackingField",S)!.SetValue(null,node);
            if(steam && !worker)
            {
                var bridge=node==H?HostBridge:ReplicaBridge;
                bridge!.GetType().GetField("s_sdkOwner",S)!.SetValue(null,bridge);
            }
        }
        internal bool BindPeer(object node)
        {
            Select(node);
            string Lan(int n) => "lan:"+Id(n).ToString("N");
            return (bool)Call(node,"BindStoryProfile",B,steam?null:Lan(node==H?1:2),steam?null:Lan(node==H?2:1),recorders[node]);
        }
        internal object Machine(object node,bool departing=false) => Read(Get(node,"_story"),departing?"Departing":"Machine");
        internal long Next(object node,string kind,int seat,bool departing=false) =>
            (long)Call(Machine(node,departing),"Next",Enum.Parse(mod.GetType("TwinCells.Story.StoryKind")!,kind),seat);
        internal void FeedTo(object node,string line)
        {
            Select(node);
            Feed(node,node==H?HostBridge:ReplicaBridge,worker,line,peer:node==H?Peer:null);
        }
        internal object Inbox(object node) => node==H?Get(Peer,"Receive"):Read(node,"ClientReceive");
        internal string? Apply(object node) { Select(node); return (string?)Call(node,"RunOneReceive",false); }
        internal void Drain(object node) { while((int)Read(Inbox(node),"Count")!=0) Apply(node); }
        internal void WaitWrites(object node)
        {
            var q=node==H?Get(Peer,"WorldWrites"):!steam?Get(R,"_tcpClientWrites"):null;
            if(q!=null) ((Task)Get(q,"Tail")).WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
        }
        internal void Pump()
        {
            for(int i=0;i<8;i++)
            {
                bool any=false;
                foreach(var n in new[]{H,R})
                {
                    WaitWrites(n);
                    while(Output(n==H?hostOutput:replicaOutput).TryDequeue(out var line))
                    {
                        if(n==H) HostReplies.Add(line);
                        var dest=n==H?R:H;
                        FeedTo(dest,line); Drain(dest); any=true;
                    }
                }
                if(!any) return;
            }
            throw new Exception("unbounded replay exchange");
        }
        internal void BindBoth()
        {
            Check(BindPeer(H) && BindPeer(R),"both profile bindings"); Pump();
        }
        internal string Publish(object node,string kind,object body,bool send=true,string expected="Accepted")
        {
            Select(node);
            int seat=node==H?1:2;
            var k=Enum.Parse(mod.GetType("TwinCells.Story.StoryKind")!,kind);
            var frame=Data(mod.GetType("TwinCells.Story.StoryFrame")!,new {Kind=k,Binding=B,Sender=seat,
                Sequence=Next(node,kind,seat,kind=="SuccessorLive"),Body=body});
            object?[] args=[frame,null];
            var receipt=Call(node,"PublishStory",args);
            Check(Read(receipt,"Status").ToString()==expected,$"{backend} publish {kind} s{seat}: {receipt}");
            ((Task)args[1]!).WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
            if (expected == "Rejected") return "";
            if(node==H && !(bool)mod.GetType("TwinCells.Story.StoryWire")!.GetMethod("Authority",S)!.Invoke(null,[k])!) return "";
            Check(Output(node==H?hostOutput:replicaOutput).TryDequeue(out var line),"writer produced bytes "+kind);
            Check(line!.StartsWith("STORY1|{",StringComparison.Ordinal),"story data bytes for "+kind);
            var wire=JsonNode.Parse(line[7..])!;
            Check(wire["Sequence"]!.GetValue<long>()==(long)Read(frame,"Sequence") &&
                wire["Sender"]!.GetValue<int>()==seat,"encoded sender and sequence "+kind);
            if(send){var dest=node==H?R:H; FeedTo(dest,line); Drain(dest);}
            return line;
        }
        internal void Baseline()
        {
            Publish(H,"Baseline",BaselineBody);
            Publish(H,"Applied",new {Revision=7}); Publish(R,"Applied",new {Revision=7});
        }
        internal static object BaselineBody => new {Revision=7,Snapshot=new {Host=new object(),Partner=new object()}};
        internal string Replay(int sender)
        {
            var replay = Data(mod.GetType("TwinCells.Story.StoryReplay",true)!, new { Binding = B, Sender = sender, From = 1 });
            return (string)mod.GetType("TwinCells.Story.StoryWire",true)!.GetMethod("EncodeReplay",S)!.Invoke(null,[replay])!;
        }

        internal (object Link, object Exchange) OpenPairWorld(object node, string world)
        {
            bool host = node == H;
            var playerType = mod.GetType("TwinCells.Pairs.PlayerId",true)!;
            object PlayerId(int n) => steam
                ? playerType.GetMethod("Steam",S)!.Invoke(null,[n == 1 ? HostId : PartnerId])!
                : playerType.GetMethod("Lan",S)!.Invoke(null,[Id(n)])!;
            var identity = Activator.CreateInstance(mod.GetType("TwinCells.Pairs.PairIdentity",true)!,I,null,
                [PlayerId(host ? 1 : 2), PlayerId(host ? 2 : 1)],null)!;
            var proof = Empty(mod.GetType("TwinCells.Pairs.PairProof",true)!);
            Set(proof,"<Players>k__BackingField",identity);
            var exchange = Empty(mod.GetType("TwinCells.Pairs.PairExchange",true)!);
            Set(exchange,"proof",proof);
            Set(exchange,"acceptedWorld",world);
            Set(exchange,"worldAdmitted",true);
            Set(exchange,"playing",true);
            var worker = Empty(mod.GetType("TwinCells.Pairs.PairWorker",true)!);
            Set(worker,"current",exchange);
            var link = Activator.CreateInstance(node.GetType().GetNestedType("PairLink",I)!,I,null,[host ? Peer : null],null)!;
            Set(link,"Worker",worker);
            Set(node,"_pairLink",link);
            var profile = DispatchProxy.Create(mod.GetType("TwinCells.Story.IStoryProgressStore",true)!,typeof(PairStoryStore));
            var store = (PairStoryStore)profile;
            store.Key = (string)Read(identity,"Key");
            store.Player = Read(Read(B,"Store"),host ? "Host" : "Partner");
            recorders[node] = Activator.CreateInstance(mod.GetType("TwinCells.Story.StoryRecorder",true)!,I,null,[profile],null)!;
            var binding = JsonSerializer.SerializeToNode(B)!;
            binding["Store"]!["CoopId"] = world;
            binding["Store"]!["PairKey"] = store.Key;
            B = binding.Deserialize(B.GetType())!;
            return (link, exchange);
        }

        internal string TakeHostWrite()
        {
            WaitWrites(H);
            Check(Output(hostOutput).TryDequeue(out var line),"missing host write");
            return line!;
        }

        internal bool HasWrites(object node)
        {
            WaitWrites(node);
            return !Output(node == H ? hostOutput : replicaOutput).IsEmpty;
        }
        internal void Reserve(string route,bool award=false)
        {
            int id=(int)Enum.Parse(mod.GetType("TwinCells.Story.StoryRoute")!,route);
            Publish(H,"SourceOpen",new {Source=1,Revision=7,Offer=new {Route=id,Item=award?1:0,Marker="story",Ordinal=0}});
            Publish(R,"Intent",new {Source=1,Revision=7,Request=1});
            Publish(H,award?"Permit":"EpisodePrepare",new {Source=1,Revision=7,Action=1,Picker=2,Request=1});
        }
        internal void FreshWorld()
        {
            var json=JsonSerializer.SerializeToNode(B)!;
            json["Store"]!["CoopId"]="fresh"; json["Store"]!["BaseRevision"]=8;
            var w=json["World"]!; w["Run"]=10; w["Launch"]=2; w["Seed"]=456; w["Restart"]=1; w["Level"]="PrisonStart";
            w["Ticket"]!["RunNonce"]=Id(111); w["Ticket"]!["Epoch"]=6;
            B=json.Deserialize(B.GetType())!;
            var csf=mod.GetType("CoopSyncFixes")!;
            foreach(var node in new[]{H,R})
            {
                bool host=node==H;
                var state=Call(csf.GetField("WireStates",S)!.GetValue(null)!,"GetOrCreateValue",node);
                var authority=Get(state,host?"Host":"Expected");
                Set(authority,"RunNonce",Id(111).ToString("N")); Set(authority,"Epoch",6L); Set(authority,"RunId",10L);
                Set(authority,"Sequence",2); Set(authority,"Level","PrisonStart");
                var ticket=Call(authority,"Ticket",Id(7).ToString("N"));
                Set(ticket,"Index",8UL); Set(ticket,"Transfer",2L); Set(ticket,"Restart",1L);
                if(host) Set(((IDictionary)Get(state,"Peers"))[2]!,"Ticket",ticket);
                else Set(state,"ClientTicket",ticket);
                var d=mod.GetType("DeadCellsMultiplayerMod.RunLaunchCoordinator")!.GetField(host?"_hostDescriptor":"_remoteDescriptor",S)!;
                d.SetValue(null,Data(d.FieldType,new {SessionId=Id(3),RunId=10,Sequence=2,RunSeed=456}));
                Set(node,"_pairedPositionGeneration",1L); Set(node,"_restartPending",0);
            }
            Set(mod.GetType("DeadCellsMultiplayerMod.ModEntry")!.GetProperty("Instance",S)!.GetValue(null)!,"_localLastDoorMarkerLevelId","PrisonStart");
            BindBoth();
        }
        internal int Phase(string name) => (int)Enum.Parse(mod.GetType("TwinCells.Story.StoryPhase")!,name);
        internal void Viewing(object node,string expected)
        {
            Call(recorders[node],"Checkpoint");
            var codec=DispatchProxy.Create(mod.GetType("TwinCells.Story.IStoryImageCodec")!,typeof(ProfileCodec));
            var reopened=Activator.CreateInstance(mod.GetType("TwinCells.Story.ManualStorySlot")!,I,null,[folders[node],0,codec,null],null)!;
            var facts=(IEnumerable)Read(Call(reopened,"RecoverExisting",null,null),"Facts");
            var personal=facts.Cast<object>().Single(f=>Read(Read(f,"Id"),"Kind").ToString()=="Finished" &&
                Read(f,"Phase").ToString()=="Credits");
            Check(Read(personal,"Viewing").ToString()==expected,"durable personal credits viewing "+expected);
        }
    }

    public static void DefaultBuild(object host,object client,string backend)
    {
        var pair=new Pair(host,client,backend);
        Check(!pair.BindPeer(host) && !pair.BindPeer(client),"default binding refused");
        var line=BaselineLine(host.GetType().Assembly,pair.B);
        pair.FeedTo(host,line); pair.FeedTo(client,line);
        Check((int)Read(pair.Inbox(host),"Count")==0 && (int)Read(pair.Inbox(client),"Count")==0 &&
            Get(host,"_story")==null && Get(client,"_story")==null,"default drops story on both readers");
    }
    public static void PreBind(object host,object client)
    {
        var pair=new Pair(host,client,"tcp");
        Check(pair.BindPeer(host),"host bind"); pair.Pump();
        pair.Publish(host,"Baseline",Pair.BaselineBody);
        Check((int)Read(pair.Inbox(client),"Count")==0,"unbound frame held outside reducer");
        Check(pair.BindPeer(client),"late client bind"); pair.Pump();
        Check((long)Read(pair.Machine(client),"Revision")==7,"pre-bind BASELINE recovered without host republish");
        pair.Publish(client,"Applied",new {Revision=7});
        Check(pair.Next(host,"Applied",2)==pair.Next(client,"Applied",2),"baseline witness delivered");
        var old=BaselineLine(host.GetType().Assembly,pair.B);
        var visit=JsonSerializer.SerializeToNode(pair.B)!;
        visit["World"]!["Entry"]=2; pair.B=visit.Deserialize(pair.B.GetType())!;
        Check(pair.BindPeer(host),"host revisits first"); pair.Pump();
        pair.Publish(host,"Baseline",new {Revision=8,Snapshot=new {Host=new object(),Partner=new object()}});
        Check((long)Read(pair.Machine(client),"Revision")==7,"next baseline cannot rebind the old visit");
        Check(pair.BindPeer(client),"client revisits"); pair.Pump();
        pair.FeedTo(client,old); pair.Drain(client);
        Check((long)Read(pair.Machine(client),"Revision")==8,"replay selected the exact new visit");
        pair.Publish(host,"Applied",new {Revision=8}); pair.Publish(client,"Applied",new {Revision=8});
        pair.Publish(host,"SourceOpen",new {Source=1,Revision=8,Offer=new {Route=1,Item=1,Marker="a"}},false);
        pair.Publish(host,"SourceOpen",new {Source=2,Revision=8,Offer=new {Route=1,Item=1,Marker="b"}});
        pair.Pump();
        Check(pair.Next(client,"SourceOpen",1)==pair.Next(host,"SourceOpen",1),"ordinary gap replays the missing prefix");
    }
    public static void ReplayWindow(object host,object client,bool evicted)
    {
        var pair=new Pair(host,client,"tcp"); pair.BindBoth(); pair.Baseline();
        for(int i=1;i<=35;i++)
        {
            string line=pair.Publish(host,"SourceOpen",new {Source=i,Revision=7,Offer=new {Route=1,Item=1,Marker="vine",Ordinal=i}},false);
            if(!evicted || i==35) pair.FeedTo(client,line);
        }
        Check((int)Read(pair.Inbox(client),"Count")<=(evicted?1:33),"bounded admission during a stalled game thread");
        pair.Drain(client); pair.Pump();
        if(evicted)
        {
            var recovery=Read(client,"StoryRecovery");
            const string prefix="STORY1|REPLAY|";
            Check(pair.HostReplies.Count(l=>l.StartsWith(prefix,StringComparison.Ordinal) &&
                JsonNode.Parse(l[prefix.Length..])!["Unavailable"]?.GetValue<bool>()==true)==1 &&
                Read(recovery,"Status").ToString()=="SnapshotRequired" && (long)Read(recovery,"MissingSequence")==2 &&
                pair.Next(client,"SourceOpen",1)==2,"evicted prefix reported without fabricating source state");
        }
        else Check(pair.Next(host,"SourceOpen",1)==pair.Next(client,"SourceOpen",1) &&
            Read(Read(client,"StoryRecovery"),"Status").ToString()!="SnapshotRequired","replayed the stalled reader tail");
    }
    public static void SendAndHostIngress(object host,object client,string backend)
    {
        var pair=new Pair(host,client,backend); pair.BindBoth(); pair.Baseline(); pair.Reserve("ThroneKing");
        var ready=pair.Publish(client,"Ready",new {Source=1,Action=1,Revision=7},false);
        var abort=pair.Publish(host,"Abort",new {Source=1,Action=1,Revision=7,Reason=3},false);
        pair.FeedTo(host,abort);
        Check((int)Read(pair.Inbox(host),"Count")==0,"host rejected authority spoof from the real partner");
        pair.FeedTo(client,abort); pair.Drain(client); pair.FeedTo(host,ready); pair.Drain(host);
        pair.Publish(client,"Intent",new {Source=1,Revision=7,Request=2});
        Check(pair.Next(host,"Ready",2)==pair.Next(client,"Ready",2),"P1 real host reader stranded the next partner sequence");
        pair.Publish(host,"EpisodePrepare",new {Source=1,Revision=7,Action=2,Picker=2,Request=2});
    }
    public static void CreditsOutcome(object host,object client,bool hostSkipped)
    {
        var pair=new Pair(host,client,"tcp"); pair.BindBoth(); pair.Baseline(); pair.Reserve("FountainCredits");
        void Both(string k,object b){pair.Publish(host,k,b); pair.Publish(client,k,b);}
        Both("Ready",new {Source=1,Action=1,Revision=7});
        var scene=new {Disposition=3,Effects=new object()};
        pair.Publish(host,"Commit",new {Source=1,Action=1,Revision=8,Results=new {Host=scene,Partner=scene}});
        var first=new {Source=1,Action=1,Revision=8,Phase=pair.Phase("HomunculusFountainExit")};
        Both("Step",first);
        Both("Finished",new {first.Source,first.Action,first.Revision,first.Phase,Reason=1});
        pair.Publish(host,"Advance",first);
        var credits=new {first.Source,first.Action,first.Revision,Phase=pair.Phase("Credits"),Index=1};
        Both("Step",credits); Both("SkipVote",credits);
        var finish=new {credits.Source,credits.Action,credits.Revision,credits.Phase,credits.Index,Reason=1};
        string natural=pair.Publish(client,"Finished",finish,false);
        pair.Publish(host,"Advance",new {credits.Source,credits.Action,credits.Revision,credits.Phase,credits.Index,Reason=2});
        pair.FeedTo(host,natural); pair.Drain(host);
        pair.Publish(host,"Finished",new {credits.Source,credits.Action,credits.Revision,credits.Phase,credits.Index,Reason=hostSkipped?2:1});
        var close=pair.Publish(host,"Advance",credits);
        int decision=JsonNode.Parse(close[7..])!["Body"]!["CreditsOutcome"]?.GetValue<int>()??0;
        Check(decision==(hostSkipped?2:0) && pair.Next(host,"Advance",1)==pair.Next(client,"Advance",1),"one final host credits decision");
        pair.Viewing(host,hostSkipped?"NativeSkip":"Watched"); pair.Viewing(client,"Watched");
    }

    public static void OverflowAndSettlement(object host,object client,bool award)
    {
        var pair=new Pair(host,client,"tcp"); pair.BindBoth(); pair.Baseline(); pair.Reserve(award?"Vine":"ThroneKing",award);
        var key=new {Source=1,Action=1,Revision=7};
        pair.Publish(host,"Ready",key); pair.Publish(client,"Ready",key);
        if(award)
        {
            var earned=new {Disposition=1,Effects=new {Items=1}};
            string observed=pair.Publish(client,"Observed",new {key.Source,key.Action,key.Revision,Witness=earned},false);
            pair.Publish(host,"Abort",new {key.Source,key.Action,key.Revision,Reason=3});
            pair.FeedTo(host,observed); pair.Drain(host); pair.Pump();
            // Both reducers know this already-consumed permit requires disk reconciliation.
            foreach(var n in new[]{host,client})
            {
                var m=pair.Machine(n); var k=Enum.Parse(m.GetType().Assembly.GetType("TwinCells.Story.StoryKind")!,"Intent");
                int seat=n==host?1:2;
                var f=Data(m.GetType().Assembly.GetType("TwinCells.Story.StoryFrame")!,new {Kind=k,Binding=pair.B,Sender=seat,
                    Sequence=pair.Next(n,"Intent",seat),Body=new {Source=1,Revision=7,Request=2}});
                Check(Read(Call(m,"Receive",f,seat,true,null),"Status").ToString()=="Declined","consumed award cannot be re-permitted on either peer");
            }
        }
        else
        {
            var scene=new {Disposition=3,Effects=new object()};
            pair.Publish(host,"Commit",new {Source=1,Action=1,Revision=8,Results=new {Host=scene,Partner=scene}});
            pair.Publish(client,"Step",new {Source=1,Action=1,Revision=8,Index=3,Phase=pair.Phase("AfterCredits")},expected:"Recover");
            pair.Pump();
            int abort=(int)Enum.Parse(host.GetType().Assembly.GetType("TwinCells.Story.StoryKind")!,"Abort");
            Check(pair.HostReplies.Count(l=>l.StartsWith("STORY1|{",StringComparison.Ordinal) &&
                JsonNode.Parse(l[7..])!["Kind"]!.GetValue<int>()==abort)==1,"one host ABORT on wire");
            foreach(var n in new[]{host,client})
                Check(Read(Read(n,"StoryRecovery"),"Reason").ToString()=="Overflow","authoritative overflow reached both peers");
        }
        int revision=award?7:8;
        pair.Publish(host,"SourceOpen",new {Source=2,Revision=revision,Offer=new {Route=1,Item=1,Marker="second"}});
        pair.Publish(client,"Intent",new {Source=2,Revision=revision,Request=3});
        pair.Publish(host,"Permit",new {Source=2,Revision=revision,Action=2,Picker=2,Request=3});
    }
    public static void RunScope(object host, object client)
    {
        var pair = new Pair(host,client,"tcp");
        pair.BindBoth();
        pair.FeedTo(client,pair.Publish(host,"Baseline",Pair.BaselineBody,false));
        pair.FeedTo(client,pair.Replay(1));
        var mod = host.GetType().Assembly;
        // Since the co-op difficulty merge (M2 BETA1 B1) RunLaunchDescriptor.TryValidate requires CoopDifficulty Easy..Hard
        // and a valid CoopMode: Normal (2) and Ordinary (0), as a host's New run sends them.
        var descriptor = Data(mod.GetType("DeadCellsMultiplayerMod.PortableCore.RunLaunchDescriptor",true)!,
            new { SessionId=Id(3), RunId=10, Sequence=2, ProtocolVersion=113, RunSeed=456, LaunchKind="dc.LaunchMode+NewGame",
                InitialLevelId="PrisonStart", Route="", BossSequence="", TargetArena="PrisonStart", CoopDifficulty=2, CoopMode=0 });
        var commit = (string)mod.GetType("DeadCellsMultiplayerMod.RunLaunchWireCodec",true)!
            .GetMethod("BuildCommitLine",S)!.Invoke(null,[descriptor])!;
        Check((int)Read(pair.Inbox(client),"Count") == 2,"story frame and replay queued in departing run");
        pair.FeedTo(client,commit);
        Check((int)Read(pair.Inbox(client),"Count") == 3 && !pair.BindPeer(client),"framed run cut before apply");
        pair.Apply(client);
        pair.Apply(client);
        Check((long)Read(pair.Machine(client),"Revision") == 0 && !pair.HasWrites(client),"old run published from inbox");
    }

    public static void PairScope(object host, object client, string transport)
    {
        var pair = new Pair(host,client,transport);
        var requested = host.GetType().Assembly.GetType("TwinCells.Pairs.PairMode",true)!.GetField("requested",S)!;
        requested.SetValue(null,true);
        try
        {
            string world = Id(50).ToString("N"), next = Id(51).ToString("N");
            var h = pair.OpenPairWorld(host,world);
            var c = pair.OpenPairWorld(client,world);
            Set(c.Link,"TitlePending",true);
            Check(!pair.BindPeer(client),"PAIR title fence allowed a story bind");
            Set(c.Link,"TitlePending",false);
            pair.BindBoth();
            var baseline = pair.Publish(host,"Baseline",Pair.BaselineBody,false);
            var replay = pair.Replay(2);
            pair.FeedTo(client,baseline);
            pair.FeedTo(host,replay);
            Check((int)Read(pair.Inbox(client),"Count") == 1 && (int)Read(pair.Inbox(host),"Count") == 1,
                "admitted PAIR world did not queue story and replay");
            foreach (var (node, state) in new[] { (host,h), (client,c) })
            {
                pair.Select(node);
                Call(node,"OnPairWorldChanged",state.Link);
                Set(state.Exchange,"acceptedWorld",next);
            }
            pair.Drain(client);
            pair.Drain(host);
            Check((long)Read(pair.Machine(client),"Revision") == 0 && !pair.HasWrites(host),"old PAIR world applied or replayed");
            Check(!pair.BindPeer(host) && !pair.BindPeer(client),"old PAIR world rebound");
            var binding = JsonSerializer.SerializeToNode(pair.B)!;
            binding["Store"]!["CoopId"] = next;
            binding["World"]!["Entry"] = 2;
            pair.B = binding.Deserialize(pair.B.GetType())!;
            pair.BindBoth();
            pair.FeedTo(client,baseline);
            pair.FeedTo(host,replay);
            Check((int)Read(pair.Inbox(client),"Count") == 0 && (int)Read(pair.Inbox(host),"Count") == 0,
                "retired PAIR frame reached new world inbox");
            pair.Baseline();
            Check((long)Read(pair.Machine(client),"Revision") == 7,"current PAIR baseline failed");
        }
        finally { requested.SetValue(null,false); }
    }

    public static void RestartFence(object host,object client,bool wrongBegin=false)
    {
        var pair=new Pair(host,client,"tcp");
        pair.FeedTo(client,"RESTART|baseline|0|0|0"); pair.Pump();
        long cut=(long)Get(client,"_positionWorld");
        pair.BindBoth(); pair.Baseline(); pair.Reserve("FountainCredits");
        var key=new {Source=1,Action=1,Revision=7};
        var committed=new {Source=1,Action=1,Revision=8};
        void Both(string name,object body){pair.Publish(host,name,body); pair.Publish(client,name,body);}
        Both("Ready",key);
        var scene=new {Disposition=3,Effects=new object()};
        pair.Publish(host,"Commit",new {Source=1,Action=1,Revision=8,Results=new {Host=scene,Partner=scene}});
        Both("Applied",committed);
        int index=0;
        foreach(string phase in new[]{"HomunculusFountainExit","Credits","TerminalBoundary"})
        {
            var step=new {Source=1,Action=1,Revision=8,Index=index,Phase=pair.Phase(phase)};
            Both("Step",step);
            Both("Finished",new {step.Source,step.Action,step.Revision,step.Phase,step.Index,Reason=1});
            pair.Publish(host,"Advance",step); index++;
        }
        Both("Durable",committed); Both("Saved",committed);
        var graphSequence = host.GetType().Assembly.GetType("DeadCellsMultiplayerMod.GameDataSync",true)!
            .GetField("_nextLevelGraphSequence",S)!;
        Set(host,"_nextHostLevelSeedSequence",21L);
        graphSequence.SetValue(null,31L);
        Set(host,"_cachedHostRunLaunchSequence",1);
        Set(pair.Peer,"ReadyGeneration",0L);
        Set(pair.Peer,"ReadyRunSequence",1);
        ((HashSet<object>)Get(host,"_worldReplayed")).Add(pair.Peer);
        long Begin(int seed) { pair.Select(host); return (long)Call(host,"BeginHostRestart",seed); }
        var s=new {CoopId="fresh",Run=10,Launch=2,Seed=456,Epoch=6,Generation=1,SeedFloor=21,GraphFloor=31,Checkpoint=8};
        var ending=new {Source=1,Action=1,Revision=8,Successor=s};
        pair.Publish(host,"SuccessorPrepare",ending); Both("SuccessorReady",ending);
        Check(Begin(456) == 0,"BEGIN passed before SUCCESSOR_COMMIT was queued");
        graphSequence.SetValue(null,32L);
        pair.Publish(host,"SuccessorCommit",ending,expected:"Rejected");
        graphSequence.SetValue(null,31L);
        string commit=pair.Publish(host,"SuccessorCommit",ending,false);
        Set(host,"_nextHostLevelSeedSequence",22L);
        Check(Begin(456) == 0,"BEGIN passed with a seed issued after PREPARE");
        Set(host,"_nextHostLevelSeedSequence",21L);
        Check(Begin(457) == 0 && Begin(456) == 1,"BEGIN did not use the committed successor boundary");
        var begin = pair.TakeHostWrite();
        Check(begin == "RESTART|begin|1|456|21|31","BEGIN was not queued after STORY on the same writer");
        pair.FeedTo(client,commit+"\n"+(wrongBegin ? begin[..^2]+"32" : begin));
        Check((bool)Read(client,"RestartBarrierPending") && (long)Get(client,"_positionWorld")==cut+1,"PT3R reader cut ahead of FIFO");
        if (wrongBegin)
        {
            pair.Drain(client);
            Check(!(bool)Call(client,"StoryAllowsClientRestart") && pair.Next(client,"SuccessorCommit",1) < pair.Next(host,"SuccessorCommit",1),
                "unmatched PT3R floors accepted the commit or released the client");
            return;
        }
        Check(pair.Apply(client)==commit && pair.Next(client,"SuccessorCommit",1)==pair.Next(host,"SuccessorCommit",1),
            "SUCCESSOR_COMMIT immediately before RESTART lost its FIFO position");
        pair.Drain(client);
        Check((bool)Call(client,"StoryAllowsClientRestart"),"matching BEGIN did not release the client boundary");
        pair.FreshWorld();
        var live=new {ending.Source,ending.Action,ending.Revision,ending.Successor,SeedSequence=22,GraphSequence=32};
        Both("SuccessorLive",live);
        Check(pair.Next(client,"SuccessorLive",2,true)==pair.Next(host,"SuccessorLive",2,true),"partner live receipt in fresh PrisonStart");
    }
}
