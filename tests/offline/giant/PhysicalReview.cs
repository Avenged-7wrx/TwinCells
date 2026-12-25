using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using dc.en;
using dc.pr;

public static partial class BossReplicaOwnerChecks
{
    sealed class WireLog:Serilog.Core.ILogEventSink { public void Emit(Serilog.Events.LogEvent entry){if(entry.Exception!=null)Console.WriteLine("WIRE-ERROR "+entry.RenderMessage()+" "+entry.Exception);} }
    static bool physicalInstalled;
    static NetNode? physicalConnection;
    static object? physicalDescriptor;
    static (object Descriptor, string Id, object Peer, object Context, object Header, string Graph)? capturedHost;
    static long physicalTransfer, physicalEpoch;
    static string? previousSnapshot;
    static string[] previousRecords=Array.Empty<string>();
    static readonly Type coordinator=Sync.Assembly.GetTypes().Single(t=>t.Name=="RunLaunchCoordinator");
    static readonly Type physicalLobby=Sync.Assembly.GetTypes().Single(t=>t.Name=="LobbySession");
    static object? CoordinatorCall(string name,params object?[] args)=>Method(coordinator,name).Invoke(null,args);
    static object HostDescriptor(int seed, int sequence) =>
        CoordinatorCall("CreateOrReuseHostDescriptor",seed,sequence,"new","offline-story",0d,0,0,(ulong)0,0,2,0,0,0,0,null,null,(ulong)0,null)!;
    static object RunField(string name)=>physicalDescriptor!.GetType().GetProperty(name,Any)!.GetValue(physicalDescriptor)!;
    static bool PhysicalSetting {
        get=>(bool)Sync.Assembly.GetType("DeadCellsMultiplayerMod.MultiplayerSettingsStorage",true)!.GetProperty("EnableMobsSync",Any)!.GetValue(null)!;
        set=>Sync.Assembly.GetType("DeadCellsMultiplayerMod.MultiplayerSettingsStorage",true)!.GetProperty("EnableMobsSync",Any)!.SetValue(null,value);
    }
    static void PhysicalHooks()
    {
        if(physicalInstalled)return;
        physicalInstalled=true;Serilog.Log.Logger=new Serilog.LoggerConfiguration().WriteTo.Sink(new WireLog()).CreateLogger();
        foreach(string name in new[]{"ActiveBranch","OnFrameUpdate","LocalActivationCurrent","ObserveCommittedSecretRoot","NativeMapFamily","ApplyStoryReceipts"})
            if (Fixes.GetMethod(name, Any) is { } method)
                Hooks.Patch(method,transpiler:new HarmonyMethod(typeof(BossReplicaOwnerChecks),nameof(ColdWorldFields)));
        Fields(typeof(dc.libs.Process),"destroyed");Fields(typeof(Game),"curCine");Fields(typeof(dc.level.LevelMap),"rooms","initDone");Fields(typeof(Level),"isSecret","game");
        InstallGameFrames();
        Patch(typeof(NetNode),"SendRaw",nameof(Skip));
        Hooks.Unpatch(Method(Sync,"IsSyncMob"),Method(typeof(BossReplicaOwnerChecks),nameof(SyncMob)));
    }
    static void PhysicalLevel()
    {
        level.map.id=ReviewMap;level.map.seed=0;Hero.life=100;Hero.destroyed=false;
        // A missing room list means unknown branch topology to the Beta interaction gate.
        level.map.rooms ??= NativeList();
        if(level.entities==null){Bucket(59051);level.entities=Buckets[59051];}
        Require((int)Call("ComputeLevelIdentityToken",level)! ==Generation,"fixture generation diverged from physical map");
    }
    // Called at the same connection boundary as the ID line. No WorldJoin, ticket or
    // mob registry is installed here. The first playing frame creates its own request.
    static void PhysicalHandshake()
    {
        if(ReferenceEquals(physicalConnection,net))return;
        PhysicalLevel();
        Call("ClearTrackingForLevelChange");
        Require(Lookup("ClientConnections")==null && Lookup("WorldJoins")==null,"receiver was prepared");
        if (capturedHost is { } recorded) physicalDescriptor = recorded.Descriptor;
        else {
            CoordinatorCall("OnRoleChanged",NetRole.Client,NetRole.Host);
            physicalDescriptor=HostDescriptor(4091,1);
        }
        CoordinatorCall("OnRoleChanged",NetRole.Host,NetRole.Client);
        object?[] accepted={physicalDescriptor,null,true,null,false,false}; // Established in-run guest, no pending PAIR offer.
        Require(CoordinatorCall("TryAcceptRemoteDescriptor",accepted) is true,"descriptor refused");
        Field(typeof(NetNode),"_hasRemote").SetValue(net,true);
        Method(physicalLobby,"MarkInRun").Invoke(null,null);
        var hello=new JObject{["v"]=1,["late"]=false,["nonce"]=Guid.NewGuid().ToString("N"),["session"]=(Guid)RunField("SessionId"),["run"]=(long)RunField("RunId"),["seq"]=(int)RunField("Sequence")};
        string idLine = capturedHost?.Id ?? ("ID|2|CSFJOIN1|"+Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(hello.ToString(Formatting.None))));
        object?[] args={net,idLine.TrimEnd('\r','\n'),false,null};
        Require(Fix("ReadConnectionId",args) is true && (string)args[1]! =="ID|2","invalid ID negotiation");
        physicalConnection=net;physicalEpoch=1;previousSnapshot=null;
    }
    public static void CheckNegotiatedHostOffFight()
    {
        SetUpValidatedReview();
        PhysicalSetting = true;
        BeginMode("existing client");
        // The game's private transportless constructor creates its real locks and caches.
        // Remove its built-in dummy peer before publishing through the ordinary APIs.
        net = (NetNode)Activator.CreateInstance(typeof(NetNode), nonPublic:true)!;
        ((System.Collections.IDictionary)Field(typeof(NetNode),"_steamClients").GetValue(net)!).Clear();
        ((System.Collections.IDictionary)Field(typeof(NetNode),"_steamClientIdsBySteam").GetValue(net)!).Clear();
        Field(Mod,"_net").SetValue(null,net);
        physicalLobby.GetProperty("NetRef",Any)!.SetValue(null,net);
        PhysicalLevel();
        Require(!MenuSwitch() && !PhysicalSetting, "host menu did not turn mob sync off");
        CoordinatorCall("OnRoleChanged", NetRole.Client, NetRole.Host);
        var descriptor=HostDescriptor(4091,1);
        var peer=new object();
        object?[] stamp={net,peer,"ID|2",2}; // Transport subslot 2 in build/patch-methods.tsv.
        Fix("StampConnectionId",stamp);
        var table=Field(Fixes,"HostConnections").GetValue(null)!;
        object?[] lookup={peer,null};
        Require(Method(table.GetType(),"TryGetValue").Invoke(table,lookup) is true,"host did not stamp its connection ID");
        object context=lookup[1]!;
        Hooks.Patch(Method(Sync,"RebuildMobArray"),prefix:new HarmonyMethod(Method(Fixes,"BeginWireRebuild")),finalizer:new HarmonyMethod(Method(Fixes,"EndWireRebuild")));
        Hooks.Patch(Method(Sync,"AssignHostNetIdsForRebuildLocked"),prefix:new HarmonyMethod(Method(Fixes,"CaptureWireFloor")));
        Hooks.Patch(Method(Sync,"QueueHostMobRegistryAfterRebuild"),prefix:new HarmonyMethod(Method(Fixes,"PublishHostWireEpoch")));
        var hostBoss = Actor<dc.en.mob.boss.Giant>();
        level.boss = hostBoss;
        level.entities.push(hostBoss);
        var hostParts = GiantShells(hostBoss, GiantTrio);
        Require(Call("RebuildMobArray", level) is true, "host did not rebuild the room");
        net.SendLevelSeed("offline-story",0d);
        net.SendLevelGraph("offline-story","{\"LevelId\":\"offline-story\",\"Seq\":1}");
        object?[] world={net,context,null,null,null};
        var hostHeader=Fix("CaptureWorld",world) ?? throw new Exception("host did not capture its physical world");
        string graph=(string)world[3]!, snapshot=(string)world[4]!;
        string hostRun=(string)Field(hostHeader.GetType(),"HostRunNonce").GetValue(hostHeader)!;
        capturedHost=(descriptor,(string)stamp[2]!,peer,context,hostHeader,graph);
        bool graphHash = Equals(Fix("HashText",graph),Field(hostHeader.GetType(),"GraphHash").GetValue(hostHeader));
        bool manifestHash = Equals(Fix("HashText",snapshot),Field(hostHeader.GetType(),"MobHash").GetValue(hostHeader));
        int generation = (int)Field(hostHeader.GetType(),"Generation").GetValue(hostHeader)!;
        Require(graphHash && manifestHash && generation==Generation,"host capture diverged from its native room");
        Console.WriteLine($"HOST-CAPTURE stampedID=True generation={generation} graphHash={graphHash} manifestHash={manifestHash} nativeParts={hostParts.Count(Active)}");
        var payload = JObject.Parse(snapshot);
        var hostRows = HostRegistry().Count(row => row.BossOwner > 0);
        Require(hostRows == 0 && hostParts.Count(Active) == 3, "disabled host fight changed");

        BeginMode("existing client");
        PhysicalLevel();
        if (!PhysicalSetting) Require(MenuSwitch(), "guest menu did not enable mob sync");
        PhysicalHandshake();
        var boss = Actor<dc.en.mob.boss.Giant>();
        level.boss = boss;
        level.entities.push(boss);
        var native = GiantShells(boss, GiantTrio);
        int before = native.Count(Active);
        PhysicalReceive(snapshot, hostRun);
        var wave = Method(RosterType,"CreateTentacles").CreateDelegate<dc.en.mob.boss.Hook_Beholder.hook_createTentacles>();
        int requested = 0;
        wave((_, count, _) => requested += count, Actor<dc.en.mob.boss.Beholder>(), 3, true);
        for (int i = 0; i < 180; i++) { frame++; GameFrame(); }
        int after = native.Count(Active);
        Console.WriteLine($"PHYSICAL-PEERS hostActive={hostParts.Count(Active)} rows={hostRows} hostFlag={payload["MobSyncDisabled"]} guestOption={PhysicalSetting} before={before} after={after} wave={requested} frames=180");
        Require(PhysicalSetting && before == 3 && after == 3 && requested == 3, "native parts or wave were suppressed");
    }
    static void DeliverTicket(object header, string nonce)
    {
        object Read(string name) => Field(header.GetType(),name).GetValue(header)!;
        long transfer = (long)Read("TransferId");
        var binding = $"CSFTICKET|{transfer:x16}|{Read("HostRunNonce")}|{Read("Epoch")}|{Read("Generation")}|{Read("Floor")}|{nonce}|{transfer}";
        Require(Fix("ReadWireTicket",net,binding) is true,"ticket control not consumed");
    }

    // A rebuilt guest room does not imply a new host authority. W01 scopes the
    // death journals to the connection and epoch, including replacement transfers.
    static void RebuildOnTicket()
    {
        RecreateClientRoom(false,true);
        PhysicalLevel();
        previousSnapshot=null;
    }

    static void PhysicalReceive(string json,string run,bool sameTicket=false)
    {
        PhysicalHandshake(); PhysicalLevel();Console.WriteLine($"PHYSICAL-START previous={previousSnapshot!=null} registry={Field(Sync,"s_levelIdentityReady").GetValue(null)}");
        void Ingest(string line){object?[] args={net,line,null,false,null};Fix("ReadWorldLine",args);}
        if(previousSnapshot==json){
            foreach(var record in previousRecords)Ingest(record);
            return;
        }
        var original=json;
        // The host may announce its authority before the first transfer. The cold
        // admission fixtures also exercise the other order, before the first notice.
        if(previousSnapshot!=null) {
            if(sameTicket) Fix("RepeatClientActivation",net,Lookup("WorldJoins")!);
            else physicalEpoch++;
        }
        int floor=800;
        if(capturedHost is { } frozen) {
            physicalEpoch=(long)Field(frozen.Header.GetType(),"Epoch").GetValue(frozen.Header)!;
            floor=(int)Field(frozen.Header.GetType(),"Floor").GetValue(frozen.Header)!;
        }
        {
            var authority=new JObject {["RunNonce"]=run,["SessionId"]=(Guid)RunField("SessionId"),["RunId"]=(long)RunField("RunId"),["Sequence"]=(int)RunField("Sequence"),["Epoch"]=physicalEpoch,["Generation"]=Generation,["Floor"]=floor,["Level"]="offline-story",["Seed"]=0d};
            var c=Lookup("ClientConnections")!;
            object?[] notice={net,"CSFEPOCH|"+Field(c.GetType(),"Nonce").GetValue(c)+"|"+authority.ToString(Formatting.None),false,null};
            Fix("ReadWireNotice",notice);
        }
        var revision=JObject.Parse(json);
        revision["Epoch"]=physicalEpoch;
        if(capturedHost==null)json=revision.ToString(Formatting.None);
        GameFrame();
        object state=Lookup("WorldJoins")??throw new InvalidOperationException("playing frame failed to request world");
        object request=Field(state.GetType(),"Request").GetValue(state)!;
        object ctx=Lookup("ClientConnections")!;
        var doc=JObject.Parse(json);
        var header=capturedHost?.Header ?? NewJoinType("WorldHeader");
        string graph=capturedHost?.Graph ?? "{\"LevelId\":\"offline-story\",\"Seq\":1}";
        string[] records;
        if (capturedHost is { } host) {
            Require(Fix("ActivationTargetMatches",request,header) is true,"guest request does not match the captured host world");
            WriteValue(header,"ActivationOnly",true);
            WriteValue(header,"RequestToken",Field(request.GetType(),"Token").GetValue(request)!);
            var slot=Fix("FreezeWorldTransfer",host.Peer,host.Context,header,graph,json)!;
            records=(string[])Field(slot.GetType(),"Lines").GetValue(slot)!;
            physicalTransfer=(long)Field(header.GetType(),"TransferId").GetValue(header)!;
        } else {
            foreach(var pair in new Dictionary<string,object>{["SessionId"]=RunField("SessionId"),["RunId"]=RunField("RunId"),["Sequence"]=RunField("Sequence"),
                ["Generation"]=Generation,["Epoch"]=(long)doc["Epoch"]!,["Level"]="offline-story",["Seed"]=0d,["Nonce"]=Field(ctx.GetType(),"Nonce").GetValue(ctx)!,
                ["GraphHash"]=Fix("HashText",graph)!,["MobHash"]=Fix("HashText",json)!,["GraphSequence"]=1L,["MobRevision"]=(long)doc["Revision"]!,
                ["TransferId"]=++physicalTransfer,["ActivationOnly"]=true,["RequestToken"]=Field(request.GetType(),"Token").GetValue(request)!,["Floor"]=800,["HostRunNonce"]=run})WriteValue(header,pair.Key,pair.Value);
            records=(string[])Fix("BuildWorldTransfer",ctx,header,graph,json)!;
        }
        foreach(string line in records){object?[] args={net,line,null,false,null};Fix("ReadWorldLine",args);}
        GameFrame();
        Require(ReferenceEquals(state,Lookup("WorldJoins")) && Admitted(state),"genuine wire transfer refused");
        // The host ACK opens the ticket on receipt. Use the same transfer identity.
        string nonce=(string)Field(ctx.GetType(),"Nonce").GetValue(ctx)!+"."+Field(request.GetType(),"Token").GetValue(request)!;
        var approval=new JObject{["generation"]=Generation,["revision"]=(long)doc["Revision"]!,["transfer"]=physicalTransfer,
            ["hash"]=(string)Fix("HashText",json)!,["x"]=4,["y"]=6,["level"]="offline-story"};
        string data="|"+nonce+"|"+physicalEpoch+"|"+approval.ToString(Formatting.None);
        Ingest("CSFJACCEPT"+data);GameFrame();
        DeliverTicket(header, (string)Field(ctx.GetType(),"Nonce").GetValue(ctx)!);
        Ingest("CSFJFINISH"+data);
        Require((bool)Field(state.GetType(),"Complete").GetValue(state)! && (bool)Fix("WireConsumeReady",net)!,"wire handshake incomplete");
        previousSnapshot=original;previousRecords=records;
        Console.WriteLine($"PHYSICAL-TRANSFER n={physicalTransfer} validated={records.Length} actualGeneration={Generation} applied={Admitted(state)} complete=True");
    }
}
