using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.level;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using Hashlink.Virtuals;

public static partial class PairNativeFixture
{
    static Level LinkedSibling(int id)
    {
        var sub = FixtureLevel(true);
        for (int i = 0; i < 7; i++) sub.map.rooms.push(Blank<Room>());
        var child = Blank<Room>();
        child.isZChild = true;
        child.zLinks = new ArrayObj();
        var link = Blank<virtual_contentClue_doorId_id_map_>();
        link.id = id;
        child.zLinks.push(link);
        sub.map.rooms.push(child);
        return sub;
    }

    static void AuditRetainedCosts()
    {
        var sync = Interactions();
        Properties(typeof(virtual_contentClue_doorId_id_map_), "id");
        Properties(typeof(dc.Entity), "cx cy");
        Properties(typeof(Door), "broken locked");
        var main = FixtureLevel(false);
        for (int i = 0; i < 32; i++) main.map.rooms.push(Blank<Room>());
        var a = LinkedSibling(40);
        RetainRooms(main, a, LinkedSibling(41), LinkedSibling(42), LinkedSibling(43));
        var chest = AtFixture<TreasureChest>(main);
        var hero = ModEntry.me = Blank<Hero>();
        hero._level = main;
        var client = Node(false);
        Field(client, "ID", 2);
        client.HandleLine("ZROOM|1|Castle|0|b=0", 1, out _);
        var type = typeof(InteractionSync);
        var hook = type.GetMethod("Hook_TreasureChest_open", All).CreateDelegate<Hook_TreasureChest.hook_open>(sync);
        Hook_TreasureChest.orig_open orig = (_,__) => {};
        var apply = type.GetMethod("ApplyRemoteTreasureChestEvents", All).CreateDelegate<Action<List<InterTreasureChestEvent>>>(sync);
        hook(orig, chest, hero);
        var wire = sentInteraction;
        Check(wire == "INTERCHEST|320|192|Castle|b=0", "retained chest fixture uses the real tagged frame");
        long allocated = Measure("chest-send", () => hook(orig, chest, hero), 1500);
        int start = chestOpens;
        void ReceiveApply()
        {
            if (!client.HandleLine(wire, 1, out _) || !client.TryConsumeInterTreasureChestEvents(out var batch))
                throw new Exception("missing chest admission");
            try { apply(batch); } finally { NetNode.ReleaseConsumedList(batch); }
        }
        allocated += Measure("chest-receive-and-apply", ReceiveApply, 1500);
        Check(chestOpens == start + 3000 + 9 * 1500, "every measured apply called the native chest opener once");
        allocated += Measure("branch-address", () => client.AddressInteraction(main), 1500);
        allocated += Measure("branch-match", () => client.MatchesInteraction(main, "Castle", 0), 1500);
        var tagged = client.AddressInteraction(a).Wire;
        allocated += Measure("sibling-address", () => client.AddressInteraction(a), 1500);
        Check(tagged != null && tagged != wire && tagged != "Castle|b=0", "sibling has its own token");

        var host = Node(true);
        Field(host, "ID", 1);
        using var remote = new NetNode.SteamClientConnection(new Steamworks.CSteamID(42), 2);
        remote.TryCompleteHandshake();
        var clients = (System.Collections.IDictionary)typeof(NetNode).GetField("_steamClients", All).GetValue(host);
        clients[2] = remote;
        host.HandleLine("ZROOM|2|Castle|0|b=0", 2, out _);
        string expectedRelay = wire + "\n";
        int hostOpens = chestOpens;
        void HostReceiveApply()
        {
            if (!host.HandleLine(wire, 2, out var relay) || relay != expectedRelay || !host.TryConsumeInterTreasureChestEvents(out var batch))
                throw new Exception("missing authoritative chest relay or admission");
            try { apply(batch); } finally { NetNode.ReleaseConsumedList(batch); }
        }
        allocated += Measure("host-chest-relay-and-apply", HostReceiveApply, 1500);
        Check(chestOpens == hostOpens + 3000 + 9 * 1500, "every host receive produced the canonical relay and one native open");
        var opened = (HashSet<Door>)type.GetField("_openedDoors", All).GetValue(sync);
        for (int i = 0; i < 4; i++)
        {
            var door = AtFixture<Door>(main);
            door.cx = 20 + i;
            door.cy = 12;
            door.broken = i < 2;
            if (!door.broken) opened.Add(door);
        }
        var heartbeat = type.GetMethod("BroadcastAuthoritativeDoorStates", All).CreateDelegate<Action<NetNode>>(sync);
        var ticks = (Dictionary<Door,long>)type.GetField("_lastDoorStateSentTickMs", All).GetValue(sync);
        void DueDoors() { ticks.Clear(); heartbeat(host); }
        DueDoors();
        Check(ticks.Count == 4 && sentInteraction.StartsWith("INTERDOOR|") && sentInteraction.EndsWith("|Castle|b=0"), "four due doors emitted tagged frames");
        int framesBefore = sentInteractionCount;
        allocated += Measure("door-heartbeat-four-due", DueDoors, 1500);
        Check(sentInteractionCount - framesBefore == 4 * (3000 + 9 * 1500), "each measured heartbeat sent all four doors");
        foreach (int count in new[] {0, 1, 4})
        {
            var siblings = new Level[count];
            for (int i = 0; i < count; i++) siblings[i] = LinkedSibling(40 + i);
            RetainRooms(main, siblings);
            // Hold the four next-send deadlines outside the measurement on slow CI hosts.
            foreach (var door in new List<Door>(ticks.Keys)) ticks[door] = long.MaxValue;
            int sent = sentInteractionCount;
            allocated += Measure("steady-host-frame-siblings-" + count, () => heartbeat(host), 1500);
            Check(sentInteractionCount == sent, "four stable doors stay quiet with " + count + " retained siblings");
        }
        Check(allocated == 0, "warmed interaction paths allocate zero bytes");
    }

    static void AuditFollowCost()
    {
        InstallExitFixture();
        var host = new ExitPeer(true, true, false, "Castle");
        var peer = new ExitPeer(false, false, false, "Castle");
        using var wire = new ExitWire(host, peer, true, true);
        host.Refresh(); peer.Refresh(); host.Down = true;
        peer.Press(); host.ReadReady(wire.Read(false,"EXITREADY")); host.Follow(); host.Focus();
        var follow = Coordinator.GetMethod("TryDelayedDownedExitFollow", All).CreateDelegate<Action<Hero,Level,NetNode>>(host.Sync);
        long bytes = Measure("downed-host-wait-frame", () => follow(host.Game.hero, host.Game.curLevel, host.Net), 1500);
        Check(bytes == 0 && host.Crossings + host.Switches + host.Penalties == 0, "waiting host stays down at zero bytes per frame");
    }

    static void AuditRoomChanges()
    {
        Interactions();
        Properties(typeof(virtual_contentClue_doorId_id_map_), "id");
        var host = Node(true);
        var main = FixtureLevel(false);
        var a = LinkedSibling(40);
        var b = LinkedSibling(41);
        RetainRooms(main, a, b);
        int token = CoopBranchVisibilityPatch.TokenFor(a, out _);
        bool Admitted() => host.MatchesInteraction(a, "Castle", token);
        Check(Admitted(), "warm sibling is unique");
        var members = main.game.subLevels;
        members.remove(b);
        var twin = LinkedSibling(40); twin.game = main.game; members.push(twin);
        Check(!Admitted(), "same array and length with a colliding replacement rejects the old match");
        members.remove(twin); members.push(b);
        Check(Admitted(), "removing a collision restores the match");
        b.game.curLevel = twin;
        Check(!Admitted(), "current room outside the retained array also participates");
        b.game.curLevel = main;
        b.map = twin.map;
        Check(!Admitted(), "replacing a retained room's map invalidates its token");
        b.map.seed++;
        Check(Admitted(), "regeneration with a new seed invalidates the collision");
        b.map.seed--;
        b.map.rooms = LinkedSibling(47).map.rooms;
        Check(Admitted(), "replacing a completed room array of equal length refreshes its key");
        Set(b.map, false, "initDone");
        var child = (Room)b.map.rooms.getDyn(7);
        var link = (virtual_contentClue_doorId_id_map_)child.zLinks.getDyn(0);
        link.id = 40;
        Check(!Admitted(), "incomplete map exposes an in-place link change immediately");
        link.id = 47;
        Check(Admitted(), "incomplete key is never memoized");
        Set(b.map, true, "initDone");
        b.map.id = Text("Foreign");
        b.isSubLevel = false;
        Check(host.MatchesInteraction(main, "Castle", 0), "foreign main does not collide");
        b.map.id = Text("Castle");
        Check(!host.MatchesInteraction(main, "Castle", 0), "changing biome or branch kind invalidates admission");
        int previous = CoopBranchVisibilityPatch.TokenFor(a, out _);
        a.map = LinkedSibling(55).map;
        Check(CoopBranchVisibilityPatch.TokenFor(a, out _) != previous, "a reused level with the same uid observes its new map immediately");
    }

    static int chestDescriptions;
    public static void CountChestDescription() { chestDescriptions++; }
    static void AuditChestRouting()
    {
        var sync = Interactions();
        Properties(typeof(virtual_contentClue_doorId_id_map_), "id");
        Stub(typeof(InteractionRoom), "TryDescribe", nameof(CountChestDescription));
        var main = FixtureLevel(false);
        var source = LinkedSibling(40);
        var sibling = LinkedSibling(41);
        RetainRooms(main, source, sibling, LinkedSibling(42), LinkedSibling(43));
        var client = Node(false);
        Field(client, "ID", 2);
        client.HandleLine("ZROOM|1|Castle|0|b=0", 1, out _);
        var hero = ModEntry.me = Blank<Hero>(); hero._level = source;
        var open = typeof(InteractionSync).GetMethod("Hook_TreasureChest_open",All)
            .CreateDelegate<Hook_TreasureChest.hook_open>(sync);
        var first = AtFixture<TreasureChest>(source);
        var second = AtFixture<TreasureChest>(source);
        first.spr.x = 100; second.spr.x = 200;
        string suffix = "|Castle|b=" + CoopBranchVisibilityPatch.TokenFor(source,out _);
        typeof(InteractionSync).GetMethod("EnsureInteractionRuntimeLevel",All).Invoke(sync,new object[]{source});
        int before = chestDescriptions, frames = sentInteractionCount;
        open((_,__)=>{},first,hero);
        Check(sentInteraction == "INTERCHEST|100|192" + suffix, "first chest sends its exact Z address");
        open((_,__)=>{},second,hero);
        Check(sentInteraction == "INTERCHEST|200|192" + suffix, "second chest sends its own frame in the same room");
        Console.WriteLine($"CHEST-ROUTE distinctFrames={sentInteractionCount-frames} additionalDescriptions={chestDescriptions-before}");
        Check(sentInteractionCount == frames+2 && chestDescriptions == before, "two distinct chests use the room prepared on entry");
        var members = main.game.subLevels;
        var twin = LinkedSibling(40); twin.game = main.game;
        members.remove(sibling); members.push(twin);
        open((_,__)=>{},first,hero);
        Check(sentInteractionCount == frames+2, "same-length replacement with a colliding sibling suppresses a warm send");
        members.remove(twin); members.push(sibling);
        open((_,__)=>{},first,hero);
        Check(sentInteractionCount == frames+3, "the route opens again after the collision is removed");
        var originalMap = sibling.map;
        sibling.map = twin.map;
        open((_,__)=>{},second,hero);
        Check(sentInteractionCount == frames+3, "a retained level rebound to a colliding map suppresses the send");
        sibling.map = originalMap;
        open((_,__)=>{},second,hero);
        Check(sentInteractionCount == frames+4, "restoring the retained map restores its route");
        var restoreRoom = typeof(InteractionSync).GetMethod("ChestRoomUnserialize",All)
            .CreateDelegate<Hook_Room.hook_unserialize>();
        var child = (Room)originalMap.rooms.getDyn(7);
        var link = (virtual_contentClue_doorId_id_map_)child.zLinks.getDyn(0);
        restoreRoom((_,__) => link.id = 40, child, null);
        open((_,__)=>{},second,hero);
        Check(sentInteractionCount == frames+4, "native deserialization that changes only a Z link invalidates the warm route");

        hero._level = main;
        var mainChest = AtFixture<TreasureChest>(main);
        typeof(InteractionSync).GetMethod("EnsureInteractionRuntimeLevel",All).Invoke(sync,new object[]{main});
        before = chestDescriptions; frames = sentInteractionCount;
        open((_,__)=>{},mainChest,hero);
        open((_,__)=>{},mainChest,hero);
        Console.WriteLine($"MAIN-CHEST distinctSends={sentInteractionCount-frames} additionalDescriptions={chestDescriptions-before} wire={sentInteraction}");
        Check(sentInteractionCount == frames+2 && chestDescriptions == before && sentInteraction.EndsWith("|Castle|b=0"),
            "main chest uses its prepared address on every send");
        var duplicate = FixtureLevel(false);
        duplicate.game = main.game;
        members.remove(sibling); members.push(duplicate);
        open((_,__)=>{},mainChest,hero);
        Check(sentInteractionCount == frames+2, "same-length replacement with another main suppresses the send");
        members.remove(duplicate); members.push(sibling);
        open((_,__)=>{},mainChest,hero);
        sibling.isSubLevel = false;
        open((_,__)=>{},mainChest,hero);
        Check(sentInteractionCount == frames+3, "a retained level changing to main invalidates the warm address");
        sibling.isSubLevel = true;
        open((_,__)=>{},mainChest,hero);
        main.map.id = Text("SecondBiome");
        open((_,__)=>{},mainChest,hero);
        Check(sentInteractionCount == frames+5 && sentInteraction.EndsWith("|SecondBiome"),
            "a main-room biome rename sends the fresh untagged address");
        var newRoom = Blank<Room>();
        restoreRoom((room, _) => { room.isZChild = true; main.map.rooms.push(room); }, newRoom, null);
        open((_,__)=>{},mainChest,hero);
        Check(sentInteractionCount == frames+6 && sentInteraction.EndsWith("|SecondBiome|b=0"),
            "a newly deserialized branch upgrades a prepared plain main address");
        client.HandleLine("ZROOM|1|SecondBiome|0", 1, out _);
        open((_,__)=>{},mainChest,hero);
        Check(sentInteractionCount == frames+6, "a warm tagged main never sends to a peer without branch support");
        RetainedDoorAndLatches(sync, hero);
    }

    static void RetainedDoorAndLatches(InteractionSync sync, Hero hero)
    {
        Properties(typeof(dc.Entity),"xr yr destroyed");
        Properties(typeof(Door),"autoClose broken");
        var host=Node(true);
        Field(host,"ID",1);
        host.HandleLine("ZROOM|2|Castle|0|b=0",2,out _);
        var a=FixtureLevel(false);
        var b=LinkedSibling(77);
        RetainRooms(a,b);
        var type=typeof(InteractionSync);
        T Bind<T>(string name) where T:Delegate => type.GetMethod(name,All).CreateDelegate<T>(sync);
        var enter=Bind<Action<Level>>("EnsureInteractionRuntimeLevel");
        var init=Bind<Hook_Door.hook_init>("Hook_Door_init");
        var open=Bind<Hook_Door.hook_open>("Hook_Door_open");
        bool Tracked(Door d) => ((HashSet<Door>)type.GetField("_openedDoors",All).GetValue(sync)).Contains(d);
        var beat=Bind<Action<NetNode>>("BroadcastAuthoritativePersistentInteractions");
        Door MakeDoor(Level level,bool timed)
        {
            var d=AtFixture<Door>(level);
            d.autoClose=timed; d.cx=13;
            init(_=>{},d);
            Check(!d.autoClose,"coop took ownership of door");
            open((_,_,_,_)=>{},d,0,null,null);
            return d;
        }
        // Door.init can precede the very first hero update of either room.
        var first=MakeDoor(a,true);
        var manual=MakeDoor(a,false);
        hero._level=a; enter(a);
        Bind<Action<VineLadder>>("RememberHostLatchedVineLadder")(AtFixture<VineLadder>(a));
        Bind<Action<Teleport>>("RememberHostLatchedTeleport")(AtFixture<Teleport>(a));
        int before=sentInteractionCount;
        beat(host);
        Check(sentInteractionCount==before+2,"both initial latches");
        var second=MakeDoor(b,true);
        hero._level=b; enter(b);
        before=sentInteractionCount;
        beat(host);
        Check(!Tracked(first) && Tracked(second) && sentInteractionCount==before,"no cross-room close or latch");
        hero._level=a; enter(a);
        first.cx=90;
        var anchor=Bind<Func<Door,(double X,double Y)>>("GetDoorStableAnchor")(first);
        beat(host); beat(host);
        Console.WriteLine($"P08 A-B-A open={Tracked(first)} anchor={anchor.X} latches={sentInteractionCount-before}");
        Check(Tracked(first) && !Tracked(second) && anchor.X==312 && sentInteractionCount==before+2,"retained door, anchor and both latches");
        Bind<Action<Level>>("DisposeInteractionLevel")(b);
        var states=(System.Collections.IDictionary)type.GetField("_latches",All).GetValue(sync);
        Check(!states.Contains(b) && states.Contains(a) && !first.autoClose,"only B released");
        LobbySession.NetRef=null;
        ((ModCore.Events.Interfaces.Game.Hero.IOnHeroUpdate)sync).OnHeroUpdate(0);
        Check(first.autoClose && !manual.autoClose && !second.autoClose,"solo restoration");
        LobbySession.NetRef=host;
        enter(a);
        before=sentInteractionCount;
        beat(host);
        Check(sentInteractionCount==before,"new connection starts without latches");
        Console.WriteLine("PASS P08 inactive disposal, solo autoClose restoration and clean session");
    }
}
