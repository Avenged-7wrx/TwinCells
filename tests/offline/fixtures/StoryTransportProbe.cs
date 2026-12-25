using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using HarmonyLib;
using Steamworks;

// Only the SDK I/O and worker IPC producer are substituted. The real packet
// readers, session/channel/peer filters, serializer, inbox and reducer run.
public static partial class StoryTransportProbe
{
    const BindingFlags I = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    const BindingFlags S = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    const ulong HostId = 0x0110000100000000UL + 1, PartnerId = HostId + 1;
    static readonly ConcurrentQueue<(ulong Id,int Channel,byte[] Bytes)> Packets = new();
    static readonly Dictionary<string,string> LobbyData = new();
    static int storyWrites;
    public class ProfileCodec : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? m,object?[]? args) => m!.Name switch
        {
            "Inspect" => JsonSerializer.Deserialize("{\"Profile\":{},\"RunProfile\":null}",m.ReturnType),
            "EmptyProfile" => new byte[]{1},
            _ => throw new InvalidOperationException(m.Name)
        };
    }
    static void Check(bool ok,string message) { if (!ok) throw new Exception(message); }
    static object Empty(Type t) => RuntimeHelpers.GetUninitializedObject(t);
    static object Get(object o,string name) => o.GetType().GetField(name,I)!.GetValue(o)!;
    static void Set(object o,string name,object value) => o.GetType().GetField(name,I)!.SetValue(o,value);
    static object Call(object o,string name,params object?[] args) => o.GetType().GetMethod(name,I)!.Invoke(o,args)!;
    static object Read(object o,string name) => o.GetType().GetProperty(name,I)!.GetValue(o)!;
    static object Data(Type t,object value) => JsonSerializer.Deserialize(JsonSerializer.Serialize(value),t)!;
    static Guid Id(int n) => new(n,0,0,new byte[8]);
    public static bool Available(ref uint __0,int __1,ref bool __result)
    { __result=Packets.TryPeek(out var p) && p.Channel==__1; __0=__result?(uint)p.Bytes.Length:0; return false; }
    public static bool ReadPacket(byte[] __0,ref uint __2,ref CSteamID __3,int __4,ref bool __result)
    {
        Check(Packets.TryDequeue(out var p) && p.Channel==__4,"SDK channel");
        p.Bytes.CopyTo(__0,0); __2=(uint)p.Bytes.Length; __3=new(p.Id); __result=true; return false;
    }
    public static bool SetData(string __1,string __2,ref bool __result)
    { LobbyData.Add(__1,__2); __result=true; return false; }
    public static bool GetId(ref CSteamID __result) { __result=new(HostId); return false; }
    public static bool SlotNumber(ref int __result) { __result=0; return false; }
    public static bool CoopId(ref string __result) { __result="story-fixture"; return false; }
    public static void Count(string line) { if(line.StartsWith("STORY1|",StringComparison.Ordinal)) Interlocked.Increment(ref storyWrites); }
    public static void Install(Assembly mod)
    {
        var harmony=new Harmony("TwinCells.Offline.Story");
        void Patch(Type t,string name,string stub,BindingFlags flags=S) => harmony.Patch(t.GetMethod(name,flags)!,
            prefix:new HarmonyMethod(typeof(StoryTransportProbe),stub));
        Patch(typeof(SteamNetworking),"IsP2PPacketAvailable",nameof(Available));
        Patch(typeof(SteamNetworking),"ReadP2PPacket",nameof(ReadPacket));
        Patch(typeof(SteamMatchmaking),"SetLobbyData",nameof(SetData));
        Patch(typeof(SteamUser),"GetSteamID",nameof(GetId));
        Patch(mod.GetType("NetNode")!,"SendLineSafe",nameof(Count),I);
        Patch(mod.GetType("NetNode")!,"QueuePeerWriteLocked",nameof(Count),I);
        Patch(mod.GetType("DeadCellsMultiplayerMod.LobbySession")!,"ResolveSaveSlotNumber",nameof(SlotNumber));
        Patch(mod.GetType("DeadCellsMultiplayerMod.MUser")!,"GetCoopIdForSlot",nameof(CoopId));
        InstallWriters(mod,harmony);
    }

    public static void Lobby(Assembly mod,string build,string other)
    {
        mod.GetType("DeadCellsMultiplayerMod.SteamConnect")!.GetMethod("SetCompatibilityLobbyData",S)!.Invoke(null,[new CSteamID(1)]);
        Check(LobbyData["dccm_protocol"]=="113" && LobbyData["tc_proto"]=="113" &&
            LobbyData["tc_build"]==build && LobbyData["dccm_build"]==build,"both advertised identity pairs");
        var decide=mod.GetType("TwinCells.Compat.PeerCompat")!.GetMethod("DecideLobby",S)!;
        // INT8 merge 5 (protocol 108) advertised TwinCells-0.4.0-alpha, plain or with the story preview capability.
        const string int8="TwinCells-0.4.0-alpha";
        foreach(var args in new[]{new[]{"113",build,"113",build},new[]{"113",build,"113",other},
            new[]{"113",other,"113",build},new[]{"112",build,"113",build},new[]{"113",build,"112",build},
            new[]{"111",build,"113",build},new[]{"113",build,"111",build},
            new[]{"111","TwinCells-0.5.1-beta.1","111","TwinCells-0.5.1-beta.1"},
            new[]{"111","TwinCells-0.5.1-beta.1+story1r5","111","TwinCells-0.5.1-beta.1+story1r5"},
            new[]{"110","TwinCells-0.5.0-beta.1","110","TwinCells-0.5.0-beta.1"},new[]{"101",build,"101",build},new[]{"103",build,"103",build},new[]{"107",build,"107",build},
            new[]{"108",build,"108",build},new[]{"108",int8,"108",int8},new[]{"108",int8+"+story1r5","108",int8+"+story1r5"},new[]{"19",build,"19",build}})
        {
            var verdict=decide.Invoke(null,["TwinCells",args[0],args[1],args[2],args[3],"1",null])!.ToString();
            Check((verdict=="Ok")==(args[0]=="113" && args[2]=="113" && args[1]==build && args[3]==build),"lobby compatibility "+verdict);
        }
    }

    static object Binding(object node,bool steam,bool host,Dictionary<object,object>? recorders=null,Dictionary<object,string>? folders=null)
    {
        var mod=node.GetType().Assembly;
        string Account(int n) => steam?"steam:"+(n==1?HostId:PartnerId):"lan:"+Id(n).ToString("N");
        var codec=DispatchProxy.Create(mod.GetType("TwinCells.Story.IStoryImageCodec",true)!,typeof(ProfileCodec));
        var folder=Directory.CreateTempSubdirectory("story-transport-").FullName;
        folders?.Add(node,folder);
        var slot=Activator.CreateInstance(mod.GetType("TwinCells.Story.ManualStorySlot",true)!,I,null,[folder,0,codec,null],null)!;
        object player;
        if(recorders==null)
            player=mod.GetType("TwinCells.Story.ManualStoryRuntime")!.GetMethod("Select",S)!
                .Invoke(null,[0,slot,Account(host?1:2),host])!;
        else
        {
            var store=Call(slot,"Select",Account(host?1:2),host);
            player=Read(store,"Player");
            recorders[node]=Activator.CreateInstance(mod.GetType("TwinCells.Story.StoryRecorder")!,I,null,[store],null)!;
        }
        object Player(int n) => new {Id=Account(n),Slot=n==(host?1:2)?(Guid)Read(player,"Slot"):Id(n+10)};
        var binding=new {Store=new {CoopId="story-fixture",BaseRevision=7,Host=Player(1),Partner=Player(2),PartnerSeat=2},
            World=new {Session=Id(3),Run=9,Launch=1,Seed=123,Restart=0,Level="Throne",Entry=1,Branch="0",
                Ticket=new {RunNonce=Id(4),Epoch=5,Generation=6,Floor=1,Connection=Id(7)}}};
        var coordinator=mod.GetType("DeadCellsMultiplayerMod.RunLaunchCoordinator")!;
        var desc=coordinator.GetField(host?"_hostDescriptor":"_remoteDescriptor",S)!;
        desc.SetValue(null,Data(desc.FieldType,new {SessionId=Id(3),RunId=9,Sequence=1,RunSeed=123}));
        var entry=mod.GetType("DeadCellsMultiplayerMod.ModEntry")!;
        var instance=Empty(entry);
        entry.GetProperty("Instance",S)!.SetValue(null,instance);
        Set(instance,"_localLastDoorMarkerLevelId","Throne"); Set(instance,"_localLastDoorMarkerToken",0);
        var csf=mod.GetType("CoopSyncFixes")!;
        var states=csf.GetField("WireStates",S)!.GetValue(null)!;
        var state=Call(states,"GetOrCreateValue",node);
        var authority=Empty(csf.GetNestedType("WireAuthority",BindingFlags.NonPublic)!);
        Set(authority,"RunNonce",Id(4).ToString("N")); Set(authority,"SessionId",Id(3)); Set(authority,"RunId",9L);
        Set(authority,"Sequence",1); Set(authority,"Epoch",5L); Set(authority,"Generation",6); Set(authority,"Floor",1);
        Set(authority,"Level","Throne"); Set(state,host?"Host":"Expected",authority);
        var ticket=Call(authority,"Ticket",Id(7).ToString("N"));
        Set(ticket,"Index",7UL); Set(ticket,"Transfer",1L);
        if(host)
        {
            var peer=Empty(csf.GetNestedType("WirePeer",BindingFlags.NonPublic)!);
            Set(peer,"Open",true); Set(peer,"Ticket",ticket); ((IDictionary)Get(state,"Peers")).Add(2,peer);
        }
        else { Set(state,"ClientTicket",ticket); Set(state,"ClientOpen",true); }
        return Data(mod.GetType("TwinCells.Story.StoryBinding")!,binding);
    }

    static object ConfigureBridge(object node,bool worker,bool host=false)
    {
        var mod=node.GetType().Assembly;
        var t=mod.GetType("DeadCellsMultiplayerMod.SteamP2P"+(worker?"WorkerBridge":"InProcessBridge"))!;
        var bridge=Empty(t);
        Set(bridge,"<LocalSteamId>k__BackingField",host?HostId:PartnerId);
        Set(bridge,"_warnings",new ConcurrentQueue<string>());
        Set(bridge,worker?"_sessionFailSteamIds":"_sessionFails",new ConcurrentQueue<ulong>());
        if(worker)
        {
            var channel=typeof(Channel).GetMethod("CreateUnbounded",Type.EmptyTypes)!
                .MakeGenericMethod(mod.GetType("DeadCellsMultiplayerMod.SteamP2PWorkerPacket")!).Invoke(null,null)!;
            Set(bridge,"_packets",channel);
        }
        else
        {
            Set(bridge,"_receiveBuffer",new byte[65536]); Set(bridge,"_role",Get(node,"_role")); Set(bridge,"_hostSteamId",HostId);
            Set(bridge,"_acceptedPeers",Activator.CreateInstance(t.GetField("_acceptedPeers",I)!.FieldType)!);
            t.GetField("s_sdkOwner",S)!.SetValue(null,bridge);
        }
        Set(node,"_steamBridge",bridge); Set(node,"_steamHostId",new CSteamID(HostId));
        return bridge;
    }

    static void Feed(object node,object? bridge,bool worker,string line,bool foreignOnly=false,object? peer=null)
    {
        if(bridge==null)
        {
            using var input=new MemoryStream(Encoding.UTF8.GetBytes(line+"\n"));
            ((Task)Call(node,"ReadIncomingLinesLoop",input,peer==null?1:2,peer,CancellationToken.None)).GetAwaiter().GetResult();
            return;
        }
        var addresses = new List<(ulong,int)>();
        if(peer==null) { addresses.Add((PartnerId,1)); addresses.Add((HostId,0)); }
        if (!foreignOnly) addresses.Add(peer==null?(HostId,1):(PartnerId,0));
        addresses.Add(peer==null?(HostId,0):(PartnerId,1)); // wrong-channel sentinel
        foreach(var (id,channel) in addresses)
        {
            if(worker)
            {
                var packet=Activator.CreateInstance(node.GetType().Assembly.GetType("DeadCellsMultiplayerMod.SteamP2PWorkerPacket")!,id,channel,line)!;
                var writer=Read(Get(bridge,"_packets"),"Writer");
                Check((bool)Call(writer,"TryWrite",packet),"worker IPC fixture");
            }
            else Packets.Enqueue((id,channel,Encoding.UTF8.GetBytes(line)));
        }
        using var stop=new CancellationTokenSource();
        var loop=(Task)Call(node,"SteamBridgeLoopCore",stop.Token);
        bool EmptyQueue() => worker ? (int)Read(Read(Get(bridge,"_packets"),"Reader"),"Count")==0 : Packets.IsEmpty;
        if (!SpinWait.SpinUntil(()=>EmptyQueue() || loop.IsCompleted,TimeSpan.FromSeconds(4)))
        { stop.Cancel(); throw new Exception("fixture packet drain timeout"); }
        if (loop.IsFaulted) loop.GetAwaiter().GetResult();
        stop.Cancel();
        try {loop.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();} catch(OperationCanceledException) { }
    }

    static bool Bind(object node,object binding,string? local,string? peer) =>
        (bool)Call(node,"BindStory",binding,local,peer);
    static string BaselineLine(Assembly mod,object binding)
    {
        var f=Data(mod.GetType("TwinCells.Story.StoryFrame")!,new {Kind=1,Binding=binding,Sender=1,Sequence=1,
            Body=new {Revision=7,Snapshot=new {Host=new object(),Partner=new object(),Floor=0,Used=0}}});
        return (string)mod.GetType("TwinCells.Story.StoryWire")!.GetMethod("Encode",S)!.Invoke(null,[f])!;
    }
    public static void Run(object node,string backend)
    {
        bool steam=backend!="tcp",worker=backend=="worker";
        var mod=node.GetType().Assembly;
        var bridge=steam?ConfigureBridge(node,worker):null;
        Set(node,"ID",2); Set(node,"_clientBaselineReceived",1);
        var binding=Binding(node,steam,false);
        var line=BaselineLine(mod,binding);
        var inbox=Read(node,"ClientReceive");
        int CountInbox() => (int)Read(inbox,"Count");
        Feed(node,bridge,worker,line); Check(CountInbox()==0,backend+" unbound ingress");
        var local=steam?null:"lan:"+Id(2).ToString("N");
        var peer=steam?null:"lan:"+Id(1).ToString("N");
        if(steam) Set(node,"_steamHostId",new CSteamID(PartnerId));
        Check(!Bind(node,binding,local,null),backend+" wrong peer");
        if(steam) Set(node,"_steamHostId",new CSteamID(HostId));
        Check(Bind(node,binding,local,peer),backend+" bind");
        int atBind=storyWrites;
        if (steam) { Feed(node,bridge,worker,line,true); Check(CountInbox()==0,"foreign Steam account/channel"); }
        for(int i=0;i<120;i++) Call(node,"RunOneReceive",false);
        Check(storyWrites==atBind && CountInbox()==0,"idle story traffic");
        Feed(node,bridge,worker,line.Replace("\"Sender\":1","\"Sender\":2",StringComparison.Ordinal));
        Check(CountInbox()==0,"wrong sender admitted");
        Feed(node,bridge,worker,line.Replace("\"Sequence\":1","\"Sequence\":100",StringComparison.Ordinal));
        Check(CountInbox()<=1 && Read(Read(node,"StoryRecovery"),"Status").ToString()=="SnapshotRequired","bounded far-sequence recovery");
        if(CountInbox()!=0) Call(node,"RunOneReceive",false);
        Feed(node,bridge,worker,line); Feed(node,bridge,worker,line);
        Check(CountInbox()==1 && Call(node,"RunOneReceive",true)==null,"world FIFO and coalesced exact retransmission");
        var machine=Read(Get(node,"_story"),"Machine");
        Set(node,"_positionWorld",2L);
        Call(node,"RunOneReceive",false); Check((long)Read(machine,"Revision")==0,"queued work survived world cut");
        // A genuine revisit selects a fresh host entry and rebinds the cut.
        var binding2=JsonSerializer.Deserialize(JsonSerializer.Serialize(binding).Replace("\"Entry\":1","\"Entry\":2"),binding.GetType())!;
        Check(Bind(node,binding2,local,peer),"revisit bind");
        Feed(node,bridge,worker,line); Check(CountInbox()==0,"late same-name level");
        var fresh=BaselineLine(mod,binding2);
        Feed(node,bridge,worker,fresh); Call(node,"RunOneReceive",false);
        Check((long)Read(Read(Get(node,"_story"),"Machine"),"Revision")==7,backend+" fresh baseline applied");
        Check(!(bool)mod.GetType("NetNode")!.GetMethod("IsDroppableTcpRealtimeLine",S)!.Invoke(null,[fresh])! &&
            mod.GetType("NetNode")!.GetMethod("ResolveSteamSendType",S)!.Invoke(null,[fresh])!.ToString()=="k_EP2PSendReliable","reliable classifiers");
        Console.WriteLine("PASS "+backend+" admitted once, stale cut/revisit rejected, revision=7, idle frames=120 writes=0");
    }

    public static void Host(object node)
    {
        Set(node,"_useSteamTransport",false);
        var mod=node.GetType().Assembly;
        var t=node.GetType().GetNestedType("ClientConnection",BindingFlags.NonPublic)!;
        var clients=(IDictionary)Get(node,"_clients");
        var peer=TcpPeer(node); clients.Add(2,peer);
        var b=Binding(node,false,true);
        var h="lan:"+Id(1).ToString("N"); var p="lan:"+Id(2).ToString("N");
        Check(!Bind(node,b,h,p),"incomplete host HELLO");
        Call(peer,"TryCompleteHandshake"); Check(Bind(node,b,h,p),"host bound actual peer");
        clients[2]=Empty(t);
        object?[] send=[Data(mod.GetType("TwinCells.Story.StoryFrame")!,new {Kind=1,Binding=b,Sender=1,Sequence=1}),null];
        var r=Call(node,"PublishStory",send);
        Check(Read(r,"Status").ToString()=="Rejected","slot reuse cannot publish to departing client");
    }
}
