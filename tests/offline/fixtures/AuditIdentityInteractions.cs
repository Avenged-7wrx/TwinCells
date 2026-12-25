using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using dc.en;
using dc.en.inter;
using dc.level;
using dc.pr;
using dc.hl.types;
using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;

public static partial class PairNativeFixture
{
    static string sentInteraction;
    static List<string> sentLines;
    static int sentInteractionCount;
    static int chestOpens, plateEdges, doorDeaths, teleportOpens;
    public static bool RecordDoorDeath() { doorDeaths++; return false; }
    public static bool RecordTeleportOpen() { teleportOpens++; return false; }
    public static bool RecordChest() { chestOpens++; return false; }
    public static bool RecordPlate() { plateEdges++; return false; }
    public static bool RecordLine(string __0) { sentInteractionCount++;sentInteraction=__0.TrimEnd();sentLines?.Add(sentInteraction);return false; }
    public static bool Connected(ref bool __result) { __result=true;return false; }

    static InteractionSync Interactions()
    {
        IsolateNodes();
        Stub(typeof(NetNode),"HasAnyConnection",nameof(Connected));
        Stub(typeof(NetNode),"SendRaw",nameof(RecordLine));
        Stub(typeof(TreasureChest),"open",nameof(RecordChest));
        Stub(typeof(PressurePlate),"trigger",nameof(RecordPlate));
        Properties(typeof(dc.Entity),"spr");
        Properties(typeof(dc.h2d.Object),"x y");
        Properties(typeof(Level),"isSubLevel isSecret __uid triggers game");
        Properties(typeof(LevelMap),"rooms seed wid hei initDone");
        Properties(typeof(Room),"isZChild zLinks");
        var sync=new InteractionSync(Blank<ModEntry>());
        typeof(InteractionSync).GetField("_log",All).SetValue(sync,Serilog.Log.Logger);
        return sync;
    }
    static Level FixtureLevel(bool sub)
    {
        var level=Blank<Level>();
        level.entities=VmList();level.map=Blank<LevelMap>();
        level.isSubLevel=sub;level.map.id=Text("Castle");level.map.rooms=VmList();
        Set(level.map,true,"initDone");
        return level;
    }

    static void RetainRooms(Level main, params Level[] others)
    {
        var game=Blank<Game>(); game.curLevel=main; game.subLevels=VmList(); main.game=game;
        foreach (var other in others) { other.game=game; game.subLevels.push(other); }
    }

    static T AtFixture<T>(Level level) where T:dc.Entity
    {
        var actor=Blank<T>(); actor._level=level;actor.spr=Blank<HSprite>();
        actor.spr.x=320;actor.spr.y=192;level.entities.push(actor);return actor;
    }

    static bool SplitHeartbeats(NetNode host,NetNode client,Hero hero)
    {
        var main=FixtureLevel(false);var sub=FixtureLevel(true);RetainRooms(main,sub);
        var sourceDoor=AtFixture<Door>(main);var targetDoor=AtFixture<Door>(sub);
        var sourceTeleport=AtFixture<Teleport>(main);AtFixture<Teleport>(sub);
        Properties(typeof(dc.Entity),"cx cy xr yr destroyed");
        Properties(typeof(Door),"broken");
        sourceDoor.cx=targetDoor.cx=20;sourceDoor.cy=targetDoor.cy=12;
        sourceDoor.broken=true;targetDoor.life=15;
        Stub(typeof(Door),"onDie",nameof(RecordDoorDeath));
        Stub(typeof(Teleport),"open",nameof(RecordTeleportOpen));
        var type=typeof(InteractionSync);
        var send=new InteractionSync(Blank<ModEntry>());var receive=new InteractionSync(Blank<ModEntry>());
        type.GetField("_log",All).SetValue(send,Serilog.Log.Logger);
        type.GetField("_log",All).SetValue(receive,Serilog.Log.Logger);
        var doors=type.GetMethod("BroadcastAuthoritativeDoorStates",All).CreateDelegate<Action<NetNode>>(send);
        var persistent=type.GetMethod("BroadcastAuthoritativePersistentInteractions",All).CreateDelegate<Action<NetNode>>(send);
        var open=type.GetMethod("Hook_Teleport_open",All).CreateDelegate<Hook_Teleport.hook_open>(send);
        var applyTeleport=type.GetMethod("ApplyRemoteTeleportEvents",All).CreateDelegate<Action<List<InterTeleportEvent>>>(receive);
        typeof(NetNode).GetField("ID",All).SetValue(host,1);
        LobbySession.NetRef=host;hero._level=main;
        open(_=>{},sourceTeleport);
        string Heartbeat(Action<NetNode> emit)
        {
            sentInteraction=null;emit(host);return sentInteraction;
        }
        var firstDoor=Heartbeat(doors);var firstTeleport=Heartbeat(persistent);
        if(firstDoor==null || firstTeleport==null || Heartbeat(doors)!=null || Heartbeat(persistent)!=null)
            throw new Exception("Heartbeat cadence did not suppress the immediate repeat");
        int period=(int)type.GetField("DoorStateHeartbeatMs",All).GetRawConstantValue();
        System.Threading.Thread.Sleep(period+30);
        var secondDoor=Heartbeat(doors);var secondTeleport=Heartbeat(persistent);
        if(firstDoor!=secondDoor || firstTeleport!=secondTeleport)throw new Exception("Missing periodic repeat");
        LobbySession.NetRef=client;hero._level=sub;
        client.HandleLine(secondDoor,1,out _);
        if(client.TryConsumeInterDoorEvents(out var db))
            try {receive.ApplyRemoteDoorEvents(db);}finally {NetNode.ReleaseConsumedList(db);}
        client.HandleLine(secondTeleport,1,out _);
        if(client.TryConsumeInterTeleportEvents(out var tb))
            try {applyTeleport(tb);}finally {NetNode.ReleaseConsumedList(tb);}
        Console.WriteLine($"OBS heartbeat period={period} immediate=0 repeated=[{secondDoor}][{secondTeleport}] wrong-door-die={doorDeaths} wrong-teleport-open={teleportOpens}");
        bool isolated=doorDeaths==0 && teleportOpens==0;
        var matching=FixtureLevel(false);
        var matchingDoor=AtFixture<Door>(matching);matchingDoor.cx=20;matchingDoor.cy=12;matchingDoor.life=15;
        AtFixture<Teleport>(matching);hero._level=matching;
        client.HandleLine(secondDoor,1,out _);
        if (client.TryConsumeInterDoorEvents(out db))
            try {receive.ApplyRemoteDoorEvents(db);} finally {NetNode.ReleaseConsumedList(db);}
        client.HandleLine(secondTeleport,1,out _);
        if (client.TryConsumeInterTeleportEvents(out tb))
            try {applyTeleport(tb);} finally {NetNode.ReleaseConsumedList(tb);}
        Check(doorDeaths==1 && teleportOpens==1,"both heartbeat reassertions act in their matching room");
        return isolated;
    }

    static readonly List<int> branchRecipients=new();
    public static bool RecordBranchRecipient(object __0,string __1,ref Task __result)
    {
        if (__1.StartsWith("INTERCHEST|")) branchRecipients.Add(((NetNode.SteamClientConnection)__0).AssignedId);
        __result=Task.CompletedTask;return false;
    }

    static void CheckMixedRecipients(NetNode host,NetNode.SteamClientConnection sender,string relay,TreasureChest plain,Hero hero)
    {
        Stub(typeof(NetNode),"SendLineToSteamClientSafe",nameof(RecordBranchRecipient));
        var forward=typeof(NetNode).GetMethod("ForwardLineToOtherSteamClients",All);
        branchRecipients.Clear();
        forward.Invoke(host,new object[]{sender,relay});
        Check(branchRecipients.SequenceEqual(new[]{3}),"mixed relay sends ambiguous main only to the advertised recipient");
        hero._level=plain._level;branchRecipients.Clear();
        host.HandleLine("INTERCHEST|320|192|Unsplit",sender.AssignedId,out var legacy);
        forward.Invoke(host,new object[]{sender,legacy});
        Check(branchRecipients.Order().SequenceEqual(new[]{3,4}),"mixed relay delivers legacy unique-map actions to both recipients");
    }

    public static bool RecordTcpRecipient(object __0,string __1,ref Task __result)
    {
        if (__1.StartsWith("INTERCHEST|")) branchRecipients.Add(((NetNode.ClientConnection)__0).AssignedId);
        __result=Task.CompletedTask;return false;
    }
    public static bool RecordSteamDatagram(ulong __1) { branchRecipients.Add((int)__1-40);return false; }

    static void CheckHostBroadcastRecipients(NetNode host,string frame)
    {
        var bridgeField=typeof(NetNode).GetField("_steamBridge",All);
        var bridge=DispatchProxy.Create<ISteamP2PBridge,PairSteamFixture>();
        bridgeField.SetValue(host,bridge);
        Stub(typeof(NetNode),"TrySendSteamPayload",nameof(RecordSteamDatagram));
        branchRecipients.Clear();
        host.BroadcastLineSafe(frame).GetAwaiter().GetResult();
        Check(branchRecipients.Order().SequenceEqual(new[]{2,3}),"host Steam broadcast omits the old endpoint");
        bridgeField.SetValue(host,null);
        var tcp=Node(true);typeof(NetNode).GetField("_useSteamTransport",All).SetValue(tcp,false);
        var links=(System.Collections.IDictionary)typeof(NetNode).GetField("_clients",All).GetValue(tcp);
        for (int id=2;id<=4;id++)
        {
            var c=Blank<NetNode.ClientConnection>();
            typeof(NetNode.ClientConnection).GetField("<AssignedId>k__BackingField",All).SetValue(c,id);
            links[id]=c;
            tcp.HandleLine("ZROOM|"+id+"|Castle|0"+(id==4?"":"|b=0"),id,out _);
        }
        Stub(typeof(NetNode),"SendLineToClientSafe",nameof(RecordTcpRecipient));
        branchRecipients.Clear();tcp.BroadcastLineSafe(frame).GetAwaiter().GetResult();
        Check(branchRecipients.Order().SequenceEqual(new[]{2,3}),"host TCP broadcast omits the old endpoint");
        var forward=typeof(NetNode).GetMethod("ForwardLineToOtherClients",All);
        branchRecipients.Clear();forward.Invoke(tcp,new[]{links[2],frame});
        Check(branchRecipients.SequenceEqual(new[]{3}),"TCP relay preserves the same per-peer filter");
        links[3]=Blank<NetNode.ClientConnection>();
        branchRecipients.Clear();tcp.BroadcastLineSafe(frame).GetAwaiter().GetResult();
        Check(branchRecipients.SequenceEqual(new[]{2}),"a reused TCP slot must announce its own capability");
    }

    static void CheckBranchWire(NetNode host,NetNode observer)
    {
        (string line,string queue)[] frames={
            ("INTERDOOR|2|320|192|open|0","InterDoorEvents"), ("INTERELEV|2|320|192|8","InterElevatorEvents"),
            ("INTERELEVSTATE|2|320|192|9|321|193|1","InterElevatorStateEvents"),
            ("INTERPLATE|2|320|192|11","InterPressurePlateEvents"), ("INTERCHEST|320|192","InterTreasureChestEvents"),
            ("INTERVINELADDER|320|192","InterVineLadderEvents"), ("INTERTELEPORT|320|192","InterTeleportEvents"),
            ("INTERBREAK|320|192","InterBreakableGroundEvents"), ("INTERPORTAL|show|320|192","InterPortalEvents"),
            ("BOSSRUNE_UPDATE_CELLS|320|192|1","BossRuneUpdateCells")
        };
        foreach (var (prefix,queue) in frames)
        {
            var request=prefix+"|Castle|b=0";
            host.HandleLine(request,2,out var forward);
            Check(forward==request+"\n","exact tagged relay "+queue);
            observer.HandleLine(forward.TrimEnd(),1,out _);
            object[] args={null};
            Check((bool)typeof(NetNode).GetMethod("TryConsume"+queue,All).Invoke(observer,args),"observer queued "+queue);
            var events=(System.Collections.IList)args[0];
            try {
                object ev=events[events.Count-1];var type=ev.GetType();
                Check((int?)type.GetProperty("Branch").GetValue(ev)==0 && (string)type.GetField("LevelId").GetValue(ev)=="Castle",
                    "queued level and branch "+queue);
            } finally {typeof(NetNode).GetMethod("ReleaseConsumedList",All).MakeGenericMethod(events.GetType().GetGenericArguments()).Invoke(null,args);}
        }
    }

    static void AuditC4()
    {
        var sync=Interactions();
        var type=typeof(InteractionSync);
        var open=type.GetMethod("Hook_TreasureChest_open",All).CreateDelegate<Hook_TreasureChest.hook_open>(sync);
        var apply=type.GetMethod("ApplyRemoteTreasureChestEvents",All).CreateDelegate<Action<List<InterTreasureChestEvent>>>(sync);
        var hero=ModEntry.me=Blank<Hero>();
        var main=FixtureLevel(false);var sub=FixtureLevel(true);RetainRooms(main,sub);
        var a=AtFixture<TreasureChest>(main);var b=AtFixture<TreasureChest>(sub);
        var host=Node(true);
        var client=Node(false);typeof(NetNode).GetField("ID",All).SetValue(client,2);
        typeof(NetNode).GetField("ID",All).SetValue(host,1);
        var peers=(System.Collections.IDictionary)typeof(NetNode).GetField("_steamClients",All).GetValue(host);
        NetNode.SteamClientConnection Peer(int id)
        {
            var peer=new NetNode.SteamClientConnection(new Steamworks.CSteamID((ulong)(40+id)),id);
            peer.TryCompleteHandshake();peers[id]=peer;return peer;
        }
        var peer2=Peer(2);var peer3=Peer(3);var oldPeer=Peer(4);
        string Send(NetNode node,TreasureChest chest,bool required=true)
        {
            LobbySession.NetRef=node;hero._level=chest._level;
            sentInteraction=null;open((_,__)=>{},chest,hero);
            return sentInteraction ?? (required ? throw new Exception("missing chest frame") : null);
        }
        void Apply(NetNode node,string line,Level current)
        {
            LobbySession.NetRef=node;hero._level=current;
            node.HandleLine(line,node.IsHost?3:1,out _);
            if(node.TryConsumeInterTreasureChestEvents(out var batch))
                try {apply(batch);}finally {NetNode.ReleaseConsumedList(batch);}
        }
        var plain=FixtureLevel(false);plain.map.id=Text("Unsplit");
        var plainChest=AtFixture<TreasureChest>(plain);
        Check(Send(client,plainChest)=="INTERCHEST|320|192|Unsplit","legacy encoding on a unique map");
        Apply(client,"INTERCHEST|320|192|Unsplit",plain);
        Check(chestOpens==1,"untagged unique-map chest still opens");
        var changing=FixtureLevel(false);changing.map.id=Text("Loading");
        Set(changing.map,false,"initDone");
        var room=Blank<Room>();changing.map.rooms.push(room);
        var ch=AtFixture<TreasureChest>(changing);
        Check(Send(client,ch)=="INTERCHEST|320|192|Loading","incomplete unique layout remains a legacy route");
        Set(room,true,"isZChild");
        Check(Send(client,ch,false)==null,"incomplete graph is rescanned when its existing room acquires a branch");
        var complete=FixtureLevel(false);complete.map.id=Text("Stable");
        var stableChest=AtFixture<TreasureChest>(complete);
        complete.map.rooms.push(Blank<Room>());
        Check(Send(client,stableChest)=="INTERCHEST|320|192|Stable","completed ordinary layout accepts legacy");
        var reread=VmList();reread.push(room);complete.map.rooms=reread;
        Check(Send(client,stableChest,false)==null,"replaced room array invalidates the completed map even with the same room count");
        var added=FixtureLevel(false);added.map.id=Text("NewSibling");
        var beforeSplit=AtFixture<TreasureChest>(added);
        Check(Send(client,beforeSplit)=="INTERCHEST|320|192|NewSibling","main is unique before retaining a sibling");
        var sibling=FixtureLevel(true);sibling.map.id=Text("NewSibling");RetainRooms(added,sibling);
        Check(Send(client,beforeSplit,false)==null,"newly retained native sibling is checked on a cached main");
        client.HandleLine("ZROOM|3|Castle|0|b=0",1,out _);
        client.HandleLine("ZROOM|1|Castle|0",1,out _);
        Check(Send(client,a,false)==null && Send(client,b,false)==null,
            "a relayed marker or an old host cannot authorize ambiguous sends on main or sub");
        LobbySession.NetRef=host;host.SendRoomTarget("Castle",0);
        string hostRoom=sentInteraction;
        Check(hostRoom=="ZROOM|1|Castle|0|b=0","host advertises support on its own room");
        client.HandleLine(hostRoom,1,out _);
        client.SendRoomTarget("Castle",0);
        host.HandleLine(sentInteraction,2,out var room2);
        int branchToken=CoopBranchVisibilityPatch.TokenFor(sub,out _);
        host.HandleLine($"ZROOM|3|Castle|{branchToken}|b={branchToken}",3,out var room3);
        host.HandleLine("ZROOM|4|Castle|0",4,out _);
        string parent=Send(host,a), branch=Send(client,b);
        Check(parent.EndsWith("|Castle|b=0") && branch.EndsWith("|Castle|b="+branchToken) && branchToken>0,
            "positional wire takes explicit main or stable sublevel from the entity");
        // Source and local hero can occupy different rooms when hooks fire.
        LobbySession.NetRef=host;hero._level=sub;sentInteraction=null;open((_,__)=>{},a,hero);
        Check(sentInteraction==parent,"the emitting chest supplies its own room");
        host.HandleLine(parent,2,out var fromMain);
        host.HandleLine(branch,3,out var fromSub);
        Check(fromMain?.TrimEnd()==parent && fromSub?.TrimEnd()==branch &&
            room2?.TrimEnd()=="ZROOM|2|Castle|0|b=0" && room3?.TrimEnd().EndsWith("|b="+branchToken)==true,
            "relay preserves original branches and own advertisements");
        Console.WriteLine($"OBS relay history=[{room2?.TrimEnd()}][{room3?.TrimEnd()}] from-slot-2=[{fromMain?.TrimEnd()}] from-slot-3=[{fromSub?.TrimEnd()}]");
        host.HandleLine(parent,4,out var unconfirmed);
        Check(unconfirmed==null,"peer without its own advertised capability cannot originate tagged actions");
        host.HandleLine("INTERCHEST|320|192|Castle",4,out var oldMain);
        host.HandleLine("INTERCHEST|320|192|Castle",2,out var lostTag);
        Check(oldMain==null && lostTag==null,"ambiguous untagged traffic never relays");
        int mixedStart=chestOpens;
        Apply(client,"INTERCHEST|320|192|Castle",main);
        Apply(client,"INTERCHEST|320|192|Castle",sub);
        Check(chestOpens==mixedStart,"ambiguous incoming legacy traffic is suppressed on both branches");
        CheckMixedRecipients(host,peer2,fromMain,plainChest,hero);
        CheckHostBroadcastRecipients(host,fromMain);
        if(host.TryConsumeInterTreasureChestEvents(out var forwarded)) NetNode.ReleaseConsumedList(forwarded);
        // Even a host selecting destinations by their last ZROOM can have a main-map
        // packet in transit when the receiving player enters a sublevel. Deliver it
        // only after that change, as the real receive and game loops may do.
        hero._level=main;
        string inTransit=Send(host,a);
        LobbySession.NetRef=client;hero._level=main;
        client.HandleLine(inTransit,1,out _);
        Check(client.TryConsumeInterTreasureChestEvents(out var pending),"main-room action entered the receiver queue");
        hero._level=sub;
        int queuedBeforeMove=chestOpens;
        try {apply(pending);} finally {NetNode.ReleaseConsumedList(pending);}
        Check(chestOpens==queuedBeforeMove,"moving rooms after admission suppresses the delayed native call");
        int previous=chestOpens;
        Apply(client,inTransit,sub);
        int delayed=chestOpens-previous;
        Console.WriteLine($"OBS main-targeted in-flight frame=[{inTransit}] receiver-now-sub wrong-chest-opens={delayed}");
        previous=chestOpens;
        Apply(client,parent,main); int sameMain=chestOpens-previous;
        Apply(client,parent,sub); Apply(host,branch,main);int wrong=chestOpens-previous-sameMain;
        Apply(client,branch,sub);int sameSub=chestOpens-previous-sameMain-wrong;
        Console.WriteLine($"OBS parent={parent} sub={branch} same-main={sameMain} wrong-branch={wrong} same-sub={sameSub}");
        var twin=FixtureLevel(true);RetainRooms(main,sub,twin);
        previous=chestOpens;Apply(client,branch,sub);
        Check(chestOpens==previous && Send(host,AtFixture<TreasureChest>(twin),false)==null,
            "two retained rooms with the same stable key cannot select a target");
        RetainRooms(main,sub);hero._level=main;CheckBranchWire(host,client);
        bool heartbeats=SplitHeartbeats(host,client,hero);
        Check(heartbeats && sameMain==1 && wrong==0 && sameSub==1 && delayed==0,"overlapping chests activate only in the originating branch");
    }
}
