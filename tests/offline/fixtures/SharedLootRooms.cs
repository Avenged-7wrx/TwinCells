using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Hashlink.Virtuals;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.hl.types;
using dc.level;
using dc.tool;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using Level=dc.pr.Level;
using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

// NET13-LOOTA (audit 2: C4, C16, C17, C19, C20, C21, C24). The two players of a live Shared Loot run stand in different rooms
// of one floor. Both runs, both channels, the ledger, the wire, the room lines and the CSF tickets are the product's.
// Only the native rooms, actors and callbacks are supplied here. Every row runs on the base DLL as well.
public static partial class SharedLootFix1
{
    static readonly Dictionary<Seat,(Level Main,ArrayObj MainFloor,Level Side,ArrayObj SideFloor)> roomsOf=new();
    static int roomFailed;

    static void Room(bool ok,string what)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ")+what);
        if(!ok) roomFailed++;
    }
    static LootChannel.Transactions Tx(Seat seat) => Get<LootChannel.Transactions>(seat.Run,"candidate");
    static int Bank => HostBank();
    static string Purses => $"host {WalletOf(server)}, guest {WalletOf(peer)}, bank {Bank}";

    // The main map and one Z-door room, as the native game keeps them in Game.subLevels from the start of the floor.
    static void AddRoom(Seat seat,string id="fixture")
    {
        var map=Blank<LevelMap>();
        PairNativeFixture.Set(map,PairNativeFixture.Text(id),"id"); PairNativeFixture.Set(map,123,"seed");
        PairNativeFixture.Set(map,40,"wid"); PairNativeFixture.Set(map,20,"hei"); PairNativeFixture.Set(map,true,"initDone");
        var link=Blank<virtual_contentClue_doorId_id_map_>(); PairNativeFixture.Set(link,42,"id"); PairNativeFixture.Set(link,seat.Level.map,"map");
        var links=Blank<ArrayObj>(); Append(links,link);
        var entry=Blank<dc.level.Room>(); PairNativeFixture.Set(entry,true,"isZChild"); PairNativeFixture.Set(entry,links,"zLinks");
        var list=Blank<ArrayObj>(); Append(list,entry); PairNativeFixture.Set(map,list,"rooms");
        var side=Blank<Level>();
        PairNativeFixture.Set(side,map,"map"); PairNativeFixture.Set(side,game,"game"); PairNativeFixture.Set(side,true,"isSubLevel");
        var sideFloor=Blank<ArrayObj>(); PairNativeFixture.Set(side,sideFloor,"entities");
        roomsOf[seat]=(seat.Level,seat.Floor,side,sideFloor);
        seat.Rooms=Blank<ArrayObj>(); Append(seat.Rooms,seat.Level); Append(seat.Rooms,side);
        Me(seat);
        PairNativeFixture.Set(game,seat.Rooms,"subLevels");
    }
    // The VM runs the Entity.destroy hooks inside the call. The other fixtures deliver them afterwards.
    static bool destroying;
    public static bool HookedDestroy(dc.Entity __instance)
    {
        if(destroying || activeSeat==null || Dead.Contains(__instance) || !activeSeat.Hooks.TryGetValue("Hook_Entity.destroy",out var hook)) return true;
        destroying=true;
        try { hook.DynamicInvoke((Hook_Entity.orig_destroy)(e=>e.destroy()),__instance); }
        finally { destroying=false; }
        return false;
    }
    static void SetupRooms(bool admitted)
    {
        Props(typeof(Level),"__uid"); Props(typeof(dc.level.Room),"isZChild zLinks children loots");
        Props(typeof(virtual_contentClue_doorId_id_map_),"id map");
        foreach(var type in new[]{typeof(dc.Entity),typeof(Loot)}.Select(t=>AccessTools.Method(t,"destroy").DeclaringType).Distinct())
            Hooks.Patch(AccessTools.DeclaredMethod(type,"destroy"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(HookedDestroy)){priority=Priority.First+100});
        AddRoom(server); AddRoom(peer);
        ActivationPredicates();
        Stub(typeof(InventItem),"getSellValue",typeof(SharedLootFix1),nameof(SaleAmount));
        Stub(typeof(dc.ui.Process),"get_Class",typeof(SharedLootFix1),nameof(MenuProcess));
        Props(typeof(dc.ui._Process),"ALL"); Props(typeof(dc.ui.ReplaceItem),"source item"); Props(typeof(dc.libs.Process),"destroyed");
        pickerMenuClass=Blank<dc.ui._Process>(); PairNativeFixture.Set(pickerMenuClass,Blank<ArrayObj>(),"ALL");
        Hooks.Patch(AccessTools.Method(typeof(ItemDrop),"onActivate"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(GrantedEquipment)));
        Marker(server); Marker(peer);
        for(int i=0;i<4;i++) WireTurn();
        Want(!admitted || server.Channel.Settled && peer.Channel.Settled,"rooms before the players part");
    }

    static void Marker(Seat from)
    {
        Me(from);
        int token=CoopBranchVisibilityPatch.TokenFor(from.Level,out _);
        Incoming(from==server ? peer : server,$"ZROOM|{(from==server ? 1 : 2)}|fixture|{token}|b={token}");
    }
    static bool HasTicket => CoopSyncFixes.TryGetClientTicket(peer.Net,out var open,out _) && open!=null;
    // Every host room change publishes a new CSF epoch. Its announcement closes the guest's ticket, wherever he is.
    static void HostGoes(bool side)
    {
        var rooms=roomsOf[server];
        HostEnters(side ? rooms.Side : rooms.Main,side ? rooms.SideFloor : rooms.MainFloor);
        if(HasTicket) CloseWire();
        Marker(server);
        for(int i=0;i<3;i++) WireTurn();
    }
    static void GuestStands(bool side)
    {
        var rooms=roomsOf[peer];
        peer.Level=side ? rooms.Side : rooms.Main; peer.Floor=side ? rooms.SideFloor : rooms.MainFloor;
        SeatOn(peer); PairNativeFixture.Set(Me(peer),peer.Level,"_level");
        if(HasTicket) CloseWire();
    }
    static void GuestGoes(bool side)
    {
        GuestStands(side);
        Marker(peer);
        for(int i=0;i<3;i++) WireTurn();
    }
    // Both stand in the host's room again: the guest gets the ticket of the present epoch.
    static void Meet() { SeatOn(peer); OpenWire(); SettleWallet(); }
    // The host's room line needs one trip. A guest waits that long before he takes a shared item natively.
    static void Later(int ms=1500) { clockMs+=ms; for(int i=0;i<3;i++) WireTurn(); }

    static void Reach(Seat side,dc.Entity actor)
    {
        var hero=Me(side);
        if(actor is ItemDrop gear) { gear.onActivate(hero,false); return; }
        if(actor is GenericCell cell) { cell.magnetedTo=hero; cell.pickUp(hero); }
        else if(actor is Gem gem) gem.pickUp(hero);
        else ((GoldOre)actor).pickUp(hero);
        KillAt(side,actor);
    }
    // All of it in one frame, before any line can travel.
    static void Grab(Seat side,params dc.Entity[] actors)
    {
        foreach(var actor in actors) { if(actor is ItemDrop drop) ReadyItem(drop); Reach(side,actor); }
        for(int i=0;i<4;i++) WireTurn();
        Me(side);
    }
    static void Touch(Seat side,dc.Entity actor)
    {
        Reach(side,actor);
        for(int i=0;i<4;i++) WireTurn();
        Me(side);
    }
    static T Fresh<T>(T actor) where T:dc.Entity { PairNativeFixture.Set(actor,++mintedUid,"__uid"); return actor; }
    static ItemDrop Weapon(string name,bool fresh)
    {
        var drop=Fresh((ItemDrop)HostDrop(SliceKind.Equipment));
        PairNativeFixture.Set(drop.item,PairNativeFixture.Text(name),"kindText"); PairNativeFixture.Set(drop,fresh,"isNew");
        ReadyItem(drop);
        return drop;
    }
    static string Named(ItemDrop drop) => PairNativeFixture.Get<string>(PairNativeFixture.Get<dc.String>(drop.item,"kindText"),"text");
    // TreasureChest.onCooldownEnd: only the first item that pops out is new. The rows count from 0 or from 1.
    static void Pop(Seat seat,int cx,int pop,dc.Entity actor)
    {
        SeatOn(seat);
        var chest=Blank<TreasureChest>(); PairNativeFixture.Set(chest,cx,"cx"); PairNativeFixture.Set(chest,5,"cy"); PairNativeFixture.Set(chest,pop,"popIdx");
        Call(seat.Native,"ChestCooldown",(Hook_TreasureChest.orig_onCooldownEnd)((_,_,_)=>{
            if(actor is ItemDrop drop) Call(seat.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),drop); else Init(seat.Native,actor);
        }),chest,null,0);
        seat.Native.FinishCreates();
    }
    static ItemDrop PopWeapon(Seat seat,int cx,int pop,string name)
    { SeatOn(seat); var drop=Weapon(name,pop<2); Pop(seat,cx,pop,drop); return drop; }
    static ItemDrop Swap(Seat seat,string name)
    {
        var hero=Me(seat);
        var old=Weapon(name,false); old.destroy();
        Append(hero.inventory.items,old.item);
        var drop=Eject(seat,hero,old.item); ReadyItem(drop);
        for(int i=0;i<4;i++) WireTurn();
        Me(seat);
        return drop;
    }
    static ItemDrop[] Weapons(Seat seat) { SeatOn(seat); return Living().OfType<ItemDrop>().OrderBy(Named,StringComparer.Ordinal).ToArray(); }
    static string Shared(Seat seat) => string.Join(",",Weapons(seat).Select(d=>Named(d)+(seat.Native.TryOccurrence(d,out _) ? "" : "(local)")));
    static bool SameIds()
    {
        string[] Ids(Seat s)=>Weapons(s).Select(d=>s.Native.TryOccurrence(d,out var id) ? id : "local").ToArray();
        return Ids(server).SequenceEqual(Ids(peer));
    }
    static bool Healthy => !server.Channel.Faulted && !peer.Channel.Faulted;
    static int ChestNotices(bool ru)
    {
        string text=(string)AccessTools.Method(typeof(SharedLootLobby),"EmptyChestNotice")?.Invoke(null,new object[]{ru});
        var queue=(IEnumerable)AccessTools.Field(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI),"PendingSystemMessages").GetValue(null);
        return text==null ? -1 : queue.Cast<object>().Count(m=>Get<string>(m,"Text")==text);
    }

    // TxRoomFirstFloor: the guest's run has begun, but no ticket has ever reached him.
    public static void HoldGuest()
    {
        peer.Run=(SharedLootRun)live.GetValue(null);
        Want(peer.Run!=null && peer.Run!=server.Run,"missing independent client run");
    }

    static void RoomCase(string row)
    {
        roomFailed=0;
        SetupRooms(row!="TxRoomFirstFloor");
        switch(row)
        {
            case "TxRoomHostAlone": HostAloneInRoom(); break;
            case "TxRoomGuestAlone": GuestAloneInRoom(); break;
            case "TxRoomSameTime": BothEnterAtOnce(); break;
            case "TxRoomStale": CopiesLeftBehind(); break;
            case "TxRoomCells": CellsForAbsentGuest(); break;
            case "TxRoomLostCells": CellsLostAtTheDoor(); break;
            case "TxRoomReturn": HostReturns(); break;
            case "TxRoomFixtures": UnsyncedFixtures(); break;
            case "TxRoomWallet": CrossingWallet(); break;
            case "TxRoomDoor": DoorsApart(); break;
            case "TxRoomSave": SaveApart(); break;
            case "TxRoomWire": BadRoomLines(); break;
            case "TxRoomIdle": IdleApart(); break;
            case "TxRoomCrossing": HostTakesAtTheDoor(); break;
            case "TxRoomLateGrant": GrantsForAGuestWhoLeft(); break;
            case "TxRoomChest": ChestsOfOnePlayer(); break;
            case "TxRoomBoth": BothVisitedTheRoom(); break;
            case "TxRoomNextFloor": GuestLateOnTheFloor(false,false); break;
            case "TxRoomFirstFloor": GuestLateOnTheFloor(true,false); break;
            case "TxRoomRestart": GuestLateOnTheFloor(false,true); break;
            case "TxRoomRift": ContinueInTheRift(); break;
            case "TxRoomMenu": MenuOpenAtTheMeeting(); break;
            case "TxRoomKill": KillsOfTheGuest(); break;
            default: MoneyRow(row); break; // SharedLootMoney.cs
        }
        if(row!="TxRoomMoneyOff") Room(Healthy,"Shared Loot is still on");
        Want(roomFailed==0,$"{row} failures={roomFailed}");
    }

    // C17. The host is alone behind the Z-door and takes everything there. Then the guest walks in.
    static void HostAloneInRoom()
    {
        HostGoes(true);
        int cells=Me(server).cells, money=Money, bank=Bank, guestCells=Me(peer).cells;
        SeatOn(server);
        var gold=Fresh(GoldAt(30,11)); Init(server.Native,gold);
        var gem=Fresh((Gem)HostDrop(SliceKind.Gem)); Init(server.Native,gem);
        var cell=Fresh(CellAt(31)); Init(server.Native,cell); server.Native.FinishCreates();
        var weapon=PopWeapon(server,6,1,"HostBow");
        SeatOn(server); var lying=Fresh(GoldAt(12,3)); // it lay there before the host came: no init, no scan yet
        var rest=Fresh(GoldAt(33,5)); Init(server.Native,rest);
        foreach(var actor in new dc.Entity[]{gold,gem,cell,weapon,lying}) Touch(server,actor);
        var hero=Me(server);
        Room(Money==money+25 && Bank==bank+25,$"the host alone gets gold and gem: +{Money-money} of 25, bank +{Bank-bank}");
        Room(hero.cells==cells+17,$"the host alone gets his cells: +{hero.cells-cells} of 17");
        Room(Holds(hero,weapon.item) && weapon.destroyed,"the host alone picks up the chest weapon");
        Room(Me(peer).cells==guestCells+17,$"the guest on the main map gets his share of those cells: +{Me(peer).cells-guestCells}");
        GuestGoes(true); Later();
        Meet();
        SeatOn(peer); var seen=Living();
        Room(seen.Length==1 && seen[0] is GoldOre { value:5 },$"the guest sees only what is left: {seen.Length} item(s)");
        if(seen.Length==1) Touch(peer,seen[0]);
        SettleWallet();
        Room(WalletOf(server)==WalletOf(peer) && WalletOf(peer)==Bank && Bank==bank+30,"one bank after the guest took the rest: "+Purses);
        // The guest's copy of the chest that the host opened alone.
        int notices=ChestNotices(false);
        var second=PopWeapon(peer,6,1,"HostBow"); for(int i=0;i<3;i++) WireTurn();
        Room(second.destroyed && ChestNotices(false)==notices+1,"the guest's copy of that chest pays nothing and says why");
        Room(Me(server).cells==cells+17 && Me(peer).cells==guestCells+17 && Weapons(server).Length==0 && Weapons(peer).Length==0,"nothing was paid twice");
    }

    // C21. The host is behind the Z-door. The guest takes shared loot and opens a chest on the main map.
    static void GuestAloneInRoom()
    {
        SeatOn(server);
        var gold=Fresh(GoldAt(30,11)); Init(server.Native,gold);
        var gem=Fresh((Gem)HostDrop(SliceKind.Gem)); Init(server.Native,gem);
        var cell=Fresh(CellAt(31)); Init(server.Native,cell); server.Native.FinishCreates();
        var weapon=PopWeapon(server,4,1,"SharedBow");
        SettleWallet();
        int start=Bank, hostCells=Me(server).cells;
        HostGoes(true);
        var hero=Me(peer); int money=Money, cells=hero.cells;
        var replicas=Living(); foreach(var drop in replicas.OfType<ItemDrop>()) ReadyItem(drop);
        Room(replicas.Length==4,"the shared loot still lies on the guest's floor");
        Touch(peer,replicas.OfType<GoldOre>().Single());
        Room(Money==money && !replicas.OfType<GoldOre>().Single().destroyed,"nothing is taken before the host's room line had time to arrive");
        Later(); Me(peer);
        foreach(var actor in replicas) if(!actor.destroyed) Touch(peer,actor);
        Room(Money==money+22,$"the guest alone gets gold and gem: +{Money-money} of 22");
        Room(hero.cells==cells+17,$"the guest alone gets his cells: +{hero.cells-cells} of 17");
        Room(replicas.OfType<ItemDrop>().All(d=>d.destroyed && Holds(hero,d.item)),"the guest alone picks up the shared weapon");
        Room(Me(server).cells==hostCells+17,$"the host gets his share of those cells: +{Me(server).cells-hostCells}");
        Room(new dc.Entity[]{gold,gem,cell,weapon}.All(e=>e.destroyed),"the host's copies of the taken loot are gone");
        // A chest that only the guest opens: one weapon taken, one left there, one swapped out of the hands.
        var first=PopWeapon(peer,20,1,"ChestSword"); PopWeapon(peer,20,2,"ChestShield");
        var chestCell=Fresh(CellAt(21)); Pop(peer,20,3,chestCell);
        Touch(peer,chestCell);
        Room(hero.cells==cells+34 && Me(server).cells==hostCells+34,$"chest cells go to both: guest +{hero.cells-cells}, host +{Me(server).cells-hostCells} of 34");
        Me(peer); if(!first.destroyed) Touch(peer,first);
        Room(Holds(hero,first.item),"the guest takes the chest weapon at once");
        Swap(peer,"OldBow");
        HostGoes(false); Meet();
        Room(Shared(server)=="ChestShield,OldBow" && Shared(peer)=="ChestShield,OldBow" && SameIds(),
            $"what the guest left is shared after the meeting: host [{Shared(server)}], guest [{Shared(peer)}]");
        Room(Bank==start+22 && WalletOf(server)==Bank && WalletOf(peer)==Bank,"the gold is in the bank once: "+Purses);
        // The chest throws out its last item when the host is already back.
        PopWeapon(peer,20,4,"LateAxe"); SettleWallet();
        Room(Shared(server)=="ChestShield,LateAxe,OldBow" && Shared(peer)=="ChestShield,LateAxe,OldBow" && SameIds(),
            $"its last item is shared too: host [{Shared(server)}], guest [{Shared(peer)}]");
        int notices=ChestNotices(false);
        var repeat=PopWeapon(server,20,1,"ChestSword"); var repeatCell=Fresh(CellAt(22)); Pop(server,20,2,repeatCell);
        for(int i=0;i<4;i++) WireTurn();
        Room(repeat.destroyed && repeatCell.destroyed && ChestNotices(false)==notices+1,"the host's copy of that chest pays nothing and says so once");
        var copy=Weapons(server).FirstOrDefault(d=>Named(d)=="ChestShield");
        if(copy!=null) { ReadyItem(copy); Touch(server,copy); }
        Room(copy!=null && Holds(Me(server),copy.item) && Weapons(peer).Length==2,"the host can take the item the guest left");
    }

    // Both walk into the main map within one trip of the room line. Only one of them may get the coin.
    static void BothEnterAtOnce()
    {
        SeatOn(server); var gold=Fresh(GoldAt(30,9)); Init(server.Native,gold); SettleWallet();
        int bank=Bank;
        GuestGoes(true); HostGoes(true); GuestGoes(false); Later(); GuestGoes(true); Later();
        // His room line is still on its way: the guest believes that the host is behind the door.
        HostEnters(roomsOf[server].Main,roomsOf[server].MainFloor);
        if(HasTicket) CloseWire();
        GuestStands(false);
        SharedLootRun.Frame();
        SeatOn(peer); var copy=Living().OfType<GoldOre>().SingleOrDefault();
        int before=WalletOf(peer);
        Room(copy!=null,"the guest still has his copy of the coin");
        if(copy!=null) { Me(peer); copy.pickUp(Me(peer)); KillAt(peer,copy); }
        Room(WalletOf(peer)==before,"the guest does not take the shared coin in his first second in the room");
        Touch(server,gold);
        Meet();
        Room(Bank==bank+9 && WalletOf(server)==Bank && WalletOf(peer)==Bank,"one coin was paid once: "+Purses);
        SeatOn(peer); Room(!Living().OfType<GoldOre>().Any(),"no copy is left for the guest");
    }

    // The guest left copies of shared loot behind. The host takes the originals, then the guest comes back alone.
    static void CopiesLeftBehind()
    {
        foreach(bool newEpoch in new[]{false,true})
        {
            SeatOn(server);
            var gold=Fresh(GoldAt(30,9)); Init(server.Native,gold); var weapon=PopWeapon(server,newEpoch ? 5 : 4,1,"Bow"+newEpoch);
            var rest=Fresh(GoldAt(31,4)); Init(server.Native,rest);
            SettleWallet();
            int bank=Bank;
            GuestGoes(true);
            // The host may have been away in between: the main map then has a new epoch, and new ids for the same loot.
            if(newEpoch) { HostGoes(true); HostGoes(false); }
            foreach(var actor in new dc.Entity[]{gold,weapon}) Touch(server,actor);
            Room(Bank==bank+9 && Holds(Me(server),weapon.item),$"new epoch={newEpoch}: the host takes gold and weapon while the guest is away");
            HostGoes(true); GuestGoes(false); Later();
            SeatOn(peer); var seen=Living();
            Room(seen.Length==1 && seen[0] is GoldOre { value:4 },$"new epoch={newEpoch}: the guest finds only what the host left: {seen.Length} item(s)");
            var hero=Me(peer); int held=hero.inventory.items.length;
            foreach(var actor in seen) { if(actor is ItemDrop drop) ReadyItem(drop); Touch(peer,actor); }
            HostGoes(false); Meet();
            Room(Bank==bank+13 && WalletOf(server)==Bank && WalletOf(peer)==Bank,$"new epoch={newEpoch}: every coin was paid once: "+Purses);
            Room(Me(peer).inventory.items.length==held && Loose(server)==0 && Loose(peer)==0,$"new epoch={newEpoch}: one weapon for one player, nothing is left");
        }
        // The guest replaces a weapon while the host is in the doorway: his loot world is closed, the next epoch is not out yet.
        var side=roomsOf[server];
        server.Level=side.Side; server.Floor=side.SideFloor; SeatOn(server); PairNativeFixture.Set(Me(server),server.Level,"_level");
        SharedLootRun.Frame();
        var old=Swap(peer,"DoorBow");
        HostGoes(true); HostGoes(false); Meet();
        Room(!old.destroyed && Shared(server)=="DoorBow" && Shared(peer)=="DoorBow" && SameIds(),
            $"a weapon replaced in that second is shared later: host [{Shared(server)}], guest [{Shared(peer)}]");
    }

    // C19. The guest is behind the Z-door while the host clears the main map.
    static void CellsForAbsentGuest()
    {
        int hostCells=Me(server).cells, guestCells=Me(peer).cells;
        GuestGoes(true);
        var tx=Tx(server);
        void Take(int count)
        {
            SeatOn(server);
            var batch=Enumerable.Range(0,count).Select(i=>{
                // Not in the cell of the hero: there only his own cells start (NativeLoot.OutOfHero).
                var c=Fresh(CellAt(5+i%30)); PairNativeFixture.Set(c,1,"value"); Init(server.Native,c); return c; }).ToArray();
            server.Native.FinishCreates();
            // Loot.pickUpdate: an uncollected cell touches the hero again on every frame.
            for(int frame=0;frame<40;frame++)
            {
                var hero=Me(server);
                foreach(var c in batch) if(!c.destroyed) { c.magnetedTo=hero; c.pickUp(hero); KillAt(server,c); }
                WireTurn();
            }
        }
        Take(5);
        Room(Me(server).cells==hostCells+5,$"host +{Me(server).cells-hostCells} of 5");
        Take(40);
        int asked=Get<int>(tx,"worldRequests");
        Room(Me(server).cells==hostCells+45,$"the host collects without a limit: +{Me(server).cells-hostCells} of 45");
        Room(asked<=45,$"waiting does not use up the floor's request limit: {asked} requests for 45 cells");
        Room(Me(peer).cells==guestCells+45,$"the guest got all of them in the other room: +{Me(peer).cells-guestCells} of 45");
        clockMs+=31000; for(int i=0;i<4;i++) WireTurn();
        GuestGoes(false); Meet();
        Room(Me(peer).cells==guestCells+45,$"after his return: +{Me(peer).cells-guestCells} of 45, paid once");
        SeatOn(server); var next=Fresh(CellAt(9)); Init(server.Native,next); server.Native.FinishCreates(); SettleWallet();
        Touch(server,next); SettleWallet();
        Room(Me(peer).cells==guestCells+62 && Me(server).cells==hostCells+62,"together again a cell goes to both as before");
    }

    // C19. The host's COMMIT, or the guest's receipt for it, is lost because the guest walks through the door at that moment.
    static void CellsLostAtTheDoor()
    {
        foreach(bool received in new[]{false,true})
        {
            int hostCells=Me(server).cells, guestCells=Me(peer).cells;
            SeatOn(server); var cell=Fresh(CellAt(9)); Init(server.Native,cell); server.Native.FinishCreates(); SettleWallet();
            var hero=Me(server); cell.magnetedTo=hero; cell.pickUp(hero); KillAt(server,cell);
            var commit=Outbound(server).Where(l=>l.StartsWith("LOOT_COMMIT|")).ToArray();
            Want(commit.Length==1,"no COMMIT for the partner");
            if(received) { Incoming(peer,commit); Want(Outbound(peer).Any(l=>l.StartsWith("LOOT_APPLIED|")),"no receipt"); }
            GuestStands(true);
            if(!received) Incoming(peer,commit);
            Marker(peer);
            clockMs+=31000; for(int i=0;i<4;i++) WireTurn();
            GuestGoes(false); Meet();
            Room(Me(server).cells==hostCells+17 && Me(peer).cells==guestCells+17,
                $"receipt lost={received}: host +{Me(server).cells-hostCells}, guest +{Me(peer).cells-guestCells} of 17");
        }
        // The host walks through the door while the guest's answer to two grants is on its way.
        foreach(bool doorway in new[]{false,true})
        {
            int hostCells=Me(server).cells, guestCells=Me(peer).cells, bank=Bank;
            SeatOn(server); Init(server.Native,Fresh(CellAt(9))); Init(server.Native,Fresh(GoldAt(30,7))); server.Native.FinishCreates(); SettleWallet();
            var guest=Me(peer);
            foreach(var actor in Living())
            {
                if(actor is GenericCell cell) { cell.magnetedTo=guest; cell.pickUp(guest); } else ((GoldOre)actor).pickUp(guest);
                KillAt(peer,actor);
            }
            Incoming(server,Outbound(peer)); Incoming(peer,Outbound(server));
            var done=Outbound(peer).Where(l=>l.StartsWith("LOOT_DONE|")).ToArray();
            Want(done.Length==2,"two answers on their way, got "+done.Length);
            if(doorway)
            {
                // The answers arrive while the native hero is already in the next room and its epoch is not out yet.
                PairNativeFixture.Set(Me(server),roomsOf[server].Side,"_level");
                Incoming(server,done);
                HostGoes(true);
            }
            else { HostGoes(true); Incoming(server,done); Incoming(server,done); }
            for(int i=0;i<4;i++) WireTurn();
            Room(Me(server).cells==hostCells+17,$"host in the doorway={doorway}: his share of the cells is +{Me(server).cells-hostCells} of 17");
            HostGoes(false); Meet();
            Room(Me(server).cells==hostCells+17 && Me(peer).cells==guestCells+17 && Bank==bank+7 && WalletOf(server)==Bank && WalletOf(peer)==Bank,
                $"after his return host +{Me(server).cells-hostCells}, guest +{Me(peer).cells-guestCells} of 17, gold +{Bank-bank} of 7 ({Purses})");
            Room(Loose(server)==0 && Loose(peer)==0,"neither of them lies on a floor again");
        }
    }
    static int Loose(Seat seat) { SeatOn(seat); return Living().Length; }

    // C20. Replaced weapons and later chest items lie on the main map while the host visits a side room.
    static void HostReturns()
    {
        PopWeapon(server,4,1,"ChestA"); PopWeapon(server,4,2,"ChestB");
        SettleWallet();
        Swap(peer,"GuestOld"); Swap(server,"HostOld");
        SettleWallet();
        const string all="ChestA,ChestB,GuestOld,HostOld";
        Want(Shared(server)==all && Shared(peer)==all && SameIds(),$"before the trip host [{Shared(server)}] guest [{Shared(peer)}]");
        foreach(bool guestCame in new[]{false,true})
        {
            HostGoes(true);
            if(guestCame) { GuestGoes(true); Meet(); GuestGoes(false); }
            HostGoes(false); Meet();
            Room(Shared(server)==all && Shared(peer)==all && SameIds(),
                $"after the trip (guest came along={guestCame}) host [{Shared(server)}], guest [{Shared(peer)}]");
        }
        SeatOn(server);
        var origins=SharedLootRun.SaveOrigins("fixture");
        Room(origins?.Count==4,$"a save remembers {origins?.Count ?? 0} of 4 items");
        // A save made behind the door names the same floor.
        HostGoes(true); SeatOn(server);
        var behind=SharedLootRun.SaveOrigins("fixture");
        Room(behind?.Count==4,$"a save made in the side room remembers {behind?.Count ?? 0} of 4 items");
        SeatOn(server); level=roomsOf[server].Main; floor=roomsOf[server].MainFloor;
        PairNativeFixture.Set(game,level,"curLevel");
        var published=new List<LootSpawn>();
        var cold=new NativeLoot(true,s=>{published.Add(s);return published.Count;},_=>{},e=>throw e,_=>{})
            {Enabled=true,Restoring=behind,PublishedId=i=>"cold:"+i};
        cold.Enter(level);
        for(int frame=0;!cold.AdvanceScan(long.MaxValue);frame++) Want(frame<16,"cold scan failed to settle");
        Room(published.Count==4,$"Continue shares {published.Count} of 4 items");
        // XFIX4. On the guest's PC the same saved items make way for the host's. The save names their origin.
        var named=new List<bool>();
        var coldGuest=new NativeLoot(false,_=>0,_=>{},e=>throw e,_=>{})
            {Enabled=true,Restoring=behind,PublisherOmitsProducer=true,MadeWay=named.Add,PublishedId=i=>"cold:"+i};
        coldGuest.Enter(level);
        for(int frame=0;!coldGuest.AdvanceScan(long.MaxValue);frame++) Want(frame<16,"cold guest scan failed to settle");
        Room(named.Count==4 && named.All(known=>known),$"{named.Count} of 4 copies of the guest make way, {named.Count(known=>!known)} of them without a known origin");
        SeatOn(server);
    }

    // C4. Fixtures that the mod does not synchronize pay the player who used them, on either seat, and stay his after a trip.
    static void UnsyncedFixtures()
    {
        Props(typeof(HiddenBlock),"item"); Props(typeof(HiddenGroundBlock),"item"); // a wall with a gem is shared, SharedLootMoney.cs
        void Run(Seat owner,string name,Delegate original,params object[] args)
        {
            if(owner.Hooks.TryGetValue(name,out var hook)) hook.DynamicInvoke(new object[]{original}.Concat(args).ToArray());
            else original.DynamicInvoke(args);
        }
        foreach(var owner in new[]{peer,server})
        {
            string who=owner==peer ? "guest" : "host"; var other=owner==peer ? server : peer;
            int otherCells=Me(other).cells, bank=Bank;
            var hero=Me(owner); int cells=hero.cells;
            var made=new List<dc.Entity>();
            void Cell(int x){ var c=Fresh(CellAt(x)); PairNativeFixture.Set(c,2,"value"); Init(owner.Native,c); made.Add(c); }
            void Item(string name){ var d=Weapon(name,true); Call(owner.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),d); made.Add(d); }
            Run(owner,"Hook_CursedChest.onCooldownEnd",(Hook_CursedChest.orig_onCooldownEnd)((_,_,_)=>{Cell(10);Item("CursedAxe");}),Blank<CursedChest>(),null,0);
            Run(owner,"Hook_BossRushChest.onCooldownEnd",(Hook_BossRushChest.orig_onCooldownEnd)((_,_,_)=>Cell(11)),Blank<BossRushChest>(),null,0);
            Run(owner,"Hook_HiddenBlock.onDie",(Hook_HiddenBlock.orig_onDie)(_=>Item("WallBow")),Blank<HiddenBlock>());
            Run(owner,"Hook_HiddenGroundBlock.onDie",(Hook_HiddenGroundBlock.orig_onDie)(_=>Item("GroundBow")),Blank<HiddenGroundBlock>());
            Run(owner,"Hook_CellShrine.fixedUpdate",(Hook_CellShrine.orig_fixedUpdate)(_=>Cell(12)),Blank<CellShrine>());
            owner.Native.FinishCreates();
            string[] lines=Outbound(owner);
            Room(!lines.Any(l=>l.StartsWith("LOOT_SPAWN|")) && made.All(e=>!owner.Native.TryOccurrence(e,out _)),$"{who}: the partner is told nothing about them");
            Touch(owner,made[0]); Touch(owner,made[1]);
            Room(hero.cells==cells+2 && Holds(hero,((ItemDrop)made[1]).item),$"{who}: the cursed chest pays at once: +{hero.cells-cells} cells");
            HostGoes(true); HostGoes(false); Meet();
            Me(owner);
            foreach(var rest in made.Skip(2)) if(!rest.destroyed) Touch(owner,rest);
            Room(hero.cells==cells+6 && made.Skip(2).OfType<ItemDrop>().All(d=>Holds(hero,d.item)),
                $"{who}: the rest survives the host's trip: +{hero.cells-cells} of 6 cells");
            Room(Me(other).cells==otherCells && Bank==bank && Weapons(other).Length==0,$"{who}: the partner's floor and purse are unchanged");

            int before=WalletOf(owner);
            var sales=new (string Name,Delegate Native,object Fixture)[]{
                ("Hook_ItemAltar.onActivate",(Hook_ItemAltar.orig_onActivate)((_,_,_)=>CreateCoin(owner,40,3)),Blank<ItemAltar>()),
                ("Hook_LegendaryAltar.onActivate",(Hook_LegendaryAltar.orig_onActivate)((_,_,_)=>CreateCoin(owner,41,4)),Blank<LegendaryAltar>()),
                ("Hook_TimedItem.onActivate",(Hook_TimedItem.orig_onActivate)((_,_,_)=>CreateCoin(owner,42,5)),Blank<TimedItem>())};
            Me(owner); foreach(var sale in sales) Run(owner,sale.Name,sale.Native,sale.Fixture,Me(owner),true);
            var coins=Living().OfType<GoldOre>().ToArray();
            Room(coins.Length==3 && !Outbound(owner).Any(l=>l.StartsWith("LOOT_SPAWN|")),$"{who}: three altar sales make {coins.Length} local coins");
            foreach(var coin in coins) Touch(owner,coin);
            SettleWallet();
            Room(WalletOf(owner)==before+12 && Bank==bank+12 && WalletOf(other)==Bank,$"{who}: the sales credit the bank once: {Purses}");
            // The altar call can also swap a weapon. That one still belongs to both.
            Me(owner);
            Run(owner,"Hook_ItemAltar.onActivate",(Hook_ItemAltar.orig_onActivate)((_,_,_)=>Swap(owner,who+"Old")),Blank<ItemAltar>(),Me(owner),false);
            SettleWallet();
            Room(Shared(other)==who+"Old" && SameIds(),$"{who}: the weapon replaced at an altar is shared");
            foreach(var copy in Weapons(owner)) { ReadyItem(copy); Touch(owner,copy); }
            SettleWallet();
        }
    }

    // C24. A host wallet crosses reports that the guest has already seen on his own counter.
    static void CrossingWallet()
    {
        SeatOn(server); Init(server.Native,Fresh(GoldAt(30,7))); SettleWallet();
        int bank=Bank; Want(bank==20,"opening bank "+bank);
        NativeSpend(Me(peer),15);
        var spend=Outbound(peer);
        NativeAdd(Me(server),10);
        Incoming(peer,Outbound(server));
        Room(WalletOf(peer)==15,$"a purchase on its way: the guest sees {WalletOf(peer)}, not the spent gold again (15)");
        NativeAdd(Me(peer),4);
        var gain=Outbound(peer);
        NativeAdd(Me(server),1);
        Incoming(peer,Outbound(server));
        Room(WalletOf(peer)==20,$"a purchase and a gain on their way: the guest sees {WalletOf(peer)} of 20");
        Incoming(server,spend); Incoming(server,gain); SettleWallet();
        Room(Bank==20 && WalletOf(server)==20 && WalletOf(peer)==20,"both agree afterwards: "+Purses);
        // A granted coin whose DONE is still on its way.
        Me(peer); TouchMoney(peer,Living().OfType<GoldOre>().Single());
        Incoming(server,Outbound(peer)); Incoming(peer,Outbound(server));
        var done=Outbound(peer);
        Want(done.Any(l=>l.StartsWith("LOOT_DONE|")) && WalletOf(peer)==27,"granted coin "+WalletOf(peer));
        NativeAdd(Me(server),2);
        Incoming(peer,Outbound(server));
        Room(WalletOf(peer)==29,$"a granted coin on its way: the guest sees {WalletOf(peer)} of 29");
        Incoming(server,done); SettleWallet();
        Room(Bank==29 && WalletOf(server)==29 && WalletOf(peer)==29,"both agree afterwards: "+Purses);
        // Spending more than the bank holds still clamps at zero on both sides.
        NativeSpend(Me(peer),25); var big=Outbound(peer);
        NativeSpend(Me(server),20); Incoming(peer,Outbound(server));
        Room(WalletOf(peer)==0,$"both spent the same gold: the guest sees {WalletOf(peer)}");
        Incoming(server,big); SettleWallet();
        Room(Bank==0 && WalletOf(server)==0 && WalletOf(peer)==0,"both agree on an empty bank: "+Purses);
    }

    // C16, on the loot side: no fence for a partner whose loot world is closed. The K3 rows run the whole exit coordinator.
    static void DoorsApart()
    {
        Stub(typeof(LobbySession),"IsInActualRun",typeof(SharedLootFix1),nameof(InWorld));
        aloneExits=Blank<LevelExitSync>();
        Set(aloneExits,"_log",Serilog.Log.Logger);
        Set(aloneExits,"_localDoorKey","fixture-door"); Set(aloneExits,"_localPressed",true);
        Me(server); NativeFixtureExit();
        Room(!AloneDoor() && AloneStatus(true)==DoorHold.Partner,"together the door waits for the partner's receipt");
        Me(server); SharedLootRun.WithdrawDoor(server.Net); SettleWallet();
        // Both are behind the door, then the guest goes back alone and the host is downed there.
        HostGoes(true); GuestGoes(true); Meet();
        SeatOn(server); var coin=Fresh(GoldAt(30,8)); Init(server.Native,coin); SettleWallet();
        GuestGoes(false); Later();
        Me(peer); Room(SharedLootRun.DoorCanPublishReady(peer.Net,true),"the guest's ready is sent although his loot world is closed");
        Me(server); long sequence=server.Net.NextExitTransitionSequence;
        Room(SharedLootRun.DoorCanCommit(server.Net,"rescue"),"the downed host can commit the rescue door at once");
        // The guest accepts the commit and enters the host's room under the epoch he already knows.
        Me(peer); SharedLootRun.CommitExit(peer.Net,5);
        GuestGoes(true); Meet();
        SeatOn(peer); var copy=Living().OfType<GoldOre>().SingleOrDefault(g=>g.value==8);
        Room(copy!=null,"after the rescue the guest sees the shared loot of that room");
        int bank=Bank; if(copy!=null) Touch(peer,copy); SettleWallet();
        Room(Bank==bank+8 && WalletOf(peer)==Bank,"and can take it: "+Purses);
        // The guest is downed behind the door, the host leaves by the main exit.
        HostGoes(false); Later();
        SeatOn(server);
        bool opened=AloneDoor();
        Room(opened && server.Net.NextExitTransitionSequence==sequence+1,"the host leaves a partner behind who is downed in another room");
        Room(!readWire(true).Any(l=>l.StartsWith("LOOT_FENCE|")),"no fence was sent to him");
    }

    // The room lines cross two rooms, so they carry the attempt and not a loot scope. Nothing malformed, foreign or repeated counts.
    static void BadRoomLines()
    {
        SeatOn(server); var gold=Fresh(GoldAt(30,9)); Init(server.Native,gold); var weapon=PopWeapon(server,4,1,"Bow"); SettleWallet();
        string attempt=server.Pair.CoopId+"."+server.Net.LootRestartGeneration, old=server.Pair.CoopId+"."+(server.Net.LootRestartGeneration-1);
        Want(server.Native.TryOccurrence(gold,out var id),"no shared coin");
        int bank=Bank;
        foreach(bool apart in new[]{false,true})
        {
            if(apart) { GuestGoes(true); Later(); }
            foreach(var to in new[]{server,peer})
            {
                int cells=Me(to).cells, floor=Loose(to);
                Incoming(to,"LOOT_SHARE|","LOOT_SHARE|x","LOOT_SHARE|"+attempt,"LOOT_SHARE|"+attempt+"|5","LOOT_SHARE|"+attempt+"|-5|0","LOOT_SHARE|"+attempt+"|5|0|0",
                    "LOOT_SHARE|"+attempt+"|99999999999999999999|0","LOOT_SHARE|"+old+"|5|0","LOOT_SHARE|x|5|0",
                    "LOOT_GONE|","LOOT_GONE|junk","LOOT_GONE|"+id+"9","LOOT_SPENT|","LOOT_SPENT|"+attempt+"|fixture|0","LOOT_SPENT|"+attempt+"|fixture|0|M5Q0",
                    "LOOT_SPENT|"+attempt+"|fixture|x|C4.5","LOOT_SPENT|"+attempt+"|elsewhere|0|C4.5","LOOT_SPENT|"+old+"|fixture|0|C4.5",
                    "LOOT_ROOM|","LOOT_ROOM|"+attempt+"|fixture|0","LOOT_ROOM|"+attempt+"|fixture|x|1","LOOT_ROOM|"+attempt+"|fixture|0|2","LOOT_ROOM|"+attempt+"||0|1",
                    "LOOT_ROOM|"+old+"|elsewhere|0|1","LOOT_BACK|","LOOT_BACK|"+attempt+"|p:9:0","LOOT_BACK|"+attempt+"|h:1:0|x");
                for(int i=0;i<3;i++) WireTurn();
                Room(Me(to).cells==cells && Loose(to)==floor && Bank==bank && Healthy,$"apart={apart} {(to==server ? "host" : "guest")}: bad lines change nothing");
            }
        }
        // The current scope is still the host's own business: only a copy he has left behind can be reported.
        Incoming(server,"LOOT_GONE|"+id); WireTurn();
        Room(!gold.destroyed && !weapon.destroyed,"a report about loot of the host's own room is ignored");
        int before=Me(peer).cells;
        Incoming(peer,"LOOT_SHARE|"+attempt+"|5|2","LOOT_SHARE|"+attempt+"|5|2","LOOT_SHARE|"+attempt+"|3|0"); for(int i=0;i<3;i++) WireTurn();
        Room(Me(peer).cells==before+7,$"a total is paid once however often it comes: +{Me(peer).cells-before} of 7");
    }

    // Two minutes in different rooms cost no traffic and no memory.
    static void IdleApart()
    {
        void Frames(string when)
        {
            foreach(var seat in new[]{server,peer})
            {
                Me(seat);
                for(int i=0;i<20000;i++) SharedLootRun.Frame();
                var clock=System.Diagnostics.Stopwatch.StartNew();
                long bytes=GC.GetAllocatedBytesForCurrentThread();
                for(int i=0;i<20000;i++) SharedLootRun.Frame();
                double us=clock.Elapsed.TotalMicroseconds/20000;
                bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
                int lines=readWire(seat==server).Count(l=>l.StartsWith("LOOT_"));
                Room(bytes==0 && lines==0,FormattableString.Invariant($"{when} {(seat==server ? "host" : "guest")}: {bytes} B, {lines} lines in 20000 frames, {us:F3} us each"));
            }
        }
        Frames("together,");
        GuestGoes(true); Later(); Frames("guest away,");
        GuestGoes(false); Meet(); HostGoes(true); Later(); Frames("host away,");
    }

    // The native game saves at every Z-door. A checkpoint request while the players are apart must not close the host's own
    // pickups, and it is written as soon as they meet.
    static void SaveApart()
    {
        Props(typeof(dc.User),"mainGame mainGameData"); Props(typeof(GameData),"gameSeed curRunId");
        var user=Blank<dc.User>(); PairNativeFixture.Set(game,user,"user"); PairNativeFixture.Set(user,game,"mainGame");
        Me(peer); PairNativeFixture.Set(game.data,123,"gameSeed"); PairNativeFixture.Set(game.data,9,"curRunId");
        Stub(typeof(SharedLootRun),"RetrySave",typeof(SharedLootFix1),nameof(RetrySaveEdge));
        Stub(typeof(NativeHero),"Capture",typeof(SharedLootFix1),nameof(CaptureStandIn));
        var pair=server.Pair;
        foreach(bool hostAway in new[]{false,true})
        {
            string who=hostAway ? "host away" : "guest away";
            void Collect(int value,string when)
            {
                int money=WalletOf(server);
                SeatOn(server); var gold=Fresh(GoldAt(30,value)); Init(server.Native,gold); Grab(server,gold);
                Room(WalletOf(server)==money+value && gold.destroyed,$"{who}, {when}: the host collects +{WalletOf(server)-money} of {value}");
            }
            retries=0;
            PopWeapon(server,hostAway ? 7 : 6,1,"Saved"+hostAway); SettleWallet();
            if(hostAway) HostGoes(true); else GuestGoes(true);
            Later();
            Me(server); PairNativeIO.Save((_,_)=>throw new Exception("synchronous save"),user,false);
            for(int i=0;i<4;i++) WireTurn();
            Collect(6,"a checkpoint is pending");
            Room(retries==0 && Get<bool>(server.Run,"saveRequested") && !Tx(server).Saving,$"{who}: the checkpoint waits for the partner");
            if(hostAway) HostGoes(false); else { GuestStands(false); Incoming(server,Outbound(peer)); }
            for(int i=0;i<4;i++) WireTurn();
            Collect(5,"the guest is back and waits for his ticket");
            SeatOn(peer); OpenWire();
            for(int i=0;i<400 && retries==0;i++) WireTurn();
            for(int i=0;i<5;i++) WireTurn();
            Room(retries==1 && !Get<bool>(server.Run,"saveRequested"),$"{who}: one checkpoint after they met ({retries})");
            pair.Flush();
            var question=pair.Confirmation();
            var partner=question==null ? null : peer.Pair.FrozenHero(question);
            Room(partner!=null,$"{who}: the guest froze his hero for this cut");
            if(partner==null) return;
            pair.ConfirmPeer(pair.Players.Peer,pair.CoopId,9,123,question.Challenge,partner.Encode());
            pair.Flush();
            bool playable=PairStore.Playable(pair.Store.Head,out var saved);
            var origins=pair.Store.Head.Manifest.Summary.LootOrigins;
            int items=hostAway ? 2 : 1;
            Room(playable && saved.Bank==Bank && origins?.Count==items,$"{who}: saved bank {saved?.Bank} of {Bank}, origins {origins?.Count ?? 0} of {items}");
        }
    }

    // The host takes loot in the two trips in which he cannot know that the guest's loot world is closed: the guest has just
    // left, or he is back and still waits for his ticket.
    static void HostTakesAtTheDoor()
    {
        foreach(bool back in new[]{false,true})
        {
            string when=back ? "guest back without a ticket" : "guest just gone";
            SeatOn(server);
            var gold=Fresh(GoldAt(30,9)); Init(server.Native,gold); var weapon=PopWeapon(server,back ? 5 : 4,1,"Bow"+back);
            var cell=Fresh(CellAt(33)); Init(server.Native,cell); server.Native.FinishCreates();
            var rest=Fresh(GoldAt(31,4)); Init(server.Native,rest); SettleWallet();
            int bank=Bank, guestCells=Me(peer).cells;
            if(back) { GuestGoes(true); Later(); }
            GuestStands(!back);
            if(back) Incoming(server,Outbound(peer)); // only his room line has arrived
            Grab(server,gold,weapon,cell);
            Room(Bank==bank+9 && Holds(Me(server),weapon.item) && cell.destroyed,$"{when}: the host takes gold, weapon and cell");
            HostGoes(true); if(!back) GuestGoes(false);
            Later();
            SeatOn(peer); var seen=Living();
            Room(seen.Length==1 && seen[0] is GoldOre { value:4 },$"{when}: the guest finds only what the host left: {seen.Length} item(s)");
            int held=Me(peer).inventory.items.length;
            Grab(peer,seen);
            HostGoes(false); Meet();
            Room(Bank==bank+13 && WalletOf(server)==Bank && WalletOf(peer)==Bank,$"{when}: every coin was paid once: "+Purses);
            Room(Me(peer).inventory.items.length==held && Me(peer).cells==guestCells+17,$"{when}: one weapon for one player, the cell once for each: +{Me(peer).cells-guestCells} of 17");
        }
    }

    // The guest touches loot and walks through the door before the grants reach him.
    static void GrantsForAGuestWhoLeft()
    {
        SeatOn(server);
        var gold=Fresh(GoldAt(30,9)); Init(server.Native,gold); var weapon=PopWeapon(server,4,1,"Bow");
        var cell=Fresh(CellAt(33)); Init(server.Native,cell); server.Native.FinishCreates(); SettleWallet();
        var loot=new dc.Entity[]{gold,weapon,cell};
        int bank=Bank, hostCells=Me(server).cells, guestCells=Me(peer).cells;
        SeatOn(peer); var copies=Living(); Want(copies.Length==3,"three copies");
        foreach(var copy in copies) { if(copy is ItemDrop drop) ReadyItem(drop); Reach(peer,copy); }
        var claims=Outbound(peer).Where(l=>l.StartsWith("LOOT_CLAIM|")).ToArray();
        Want(claims.Length==3,"three claims, got "+claims.Length);
        GuestStands(true);
        Incoming(server,claims);
        var grants=Outbound(server).Where(l=>l.StartsWith("LOOT_GRANT|")).ToArray();
        Want(grants.Length==3,"three grants, got "+grants.Length);
        Incoming(peer,grants);
        // The answer needs one more trip. The host already stands on the loot.
        var tx=Tx(server); int asked=Get<int>(tx,"worldRequests");
        foreach(var actor in loot) if(actor is ItemDrop drop) { SeatOn(server); ReadyItem(drop); }
        for(int frame=0;frame<40;frame++) { foreach(var actor in loot) Reach(server,actor); SharedLootRun.Frame(); }
        asked=Get<int>(tx,"worldRequests")-asked;
        Room(asked==0,$"loot that is still promised to the guest does not use up the floor's request limit: {asked} requests in 40 frames");
        Incoming(server,Outbound(peer));
        Grab(server,loot);
        Room(Bank==bank+9 && Me(server).cells==hostCells+17 && Holds(Me(server),weapon.item),
            $"the host takes all of it at once: gold +{Bank-bank} of 9, cells +{Me(server).cells-hostCells} of 17, weapon {Holds(Me(server),weapon.item)}");
        clockMs+=31000; for(int i=0;i<4;i++) WireTurn();
        Room(Me(peer).cells==guestCells+17,$"the guest gets his share of the cell: +{Me(peer).cells-guestCells} of 17");
        GuestGoes(false); Meet();
        Room(Loose(server)==0 && Loose(peer)==0 && Bank==bank+9 && WalletOf(peer)==Bank && Me(peer).inventory.items.length==0,"nothing is lost or paid twice: "+Purses);
        // The grants arrive in his last frame here. He has picked both up, and the door closes before the answers are sent.
        SeatOn(server); Init(server.Native,Fresh(GoldAt(30,7))); Init(server.Native,Fresh(CellAt(33))); server.Native.FinishCreates(); SettleWallet();
        bank=Bank; hostCells=Me(server).cells;
        SeatOn(peer); foreach(var copy in Living()) Reach(peer,copy);
        Incoming(server,Outbound(peer)); Incoming(peer,Outbound(server));
        GuestStands(true); for(int i=0;i<4;i++) WireTurn();
        Room(Bank==bank+7 && Me(server).cells==hostCells+17,$"what he picked up in the last frame still counts: gold +{Bank-bank} of 7, host cells +{Me(server).cells-hostCells} of 17");
        GuestGoes(false); Meet();
        Room(Loose(server)==0 && Loose(peer)==0 && WalletOf(peer)==Bank && WalletOf(server)==Bank,"and the purses agree: "+Purses);
        bank=Bank-9;
        // The host is elsewhere as well: the unused copy is still the guest's to take.
        SeatOn(server); var coin=Fresh(GoldAt(30,6)); Init(server.Native,coin); SettleWallet();
        SeatOn(peer); var last=Living().OfType<GoldOre>().Single(); Reach(peer,last);
        claims=Outbound(peer); GuestStands(true); Incoming(server,claims); Incoming(peer,Outbound(server)); Incoming(server,Outbound(peer));
        HostGoes(true); GuestGoes(false); Later(); Grab(peer,last); HostGoes(false); Meet();
        Room(Bank==bank+15 && WalletOf(peer)==Bank && Loose(server)==0 && Loose(peer)==0,"the guest takes it on his return, once: "+Purses);
        // He has been paid and has answered. The COMMIT that removes the hidden coin finds his loot world closed, or is lost.
        foreach(bool lost in new[]{false,true})
        {
            bank=Bank;
            SeatOn(server); Init(server.Native,Fresh(GoldAt(30,50))); SettleWallet();
            SeatOn(peer); var paid=Living().OfType<GoldOre>().Single(); Reach(peer,paid);
            Incoming(server,Outbound(peer)); Incoming(peer,Outbound(server));
            var done=Outbound(peer); GuestStands(true);
            Incoming(server,done.Concat(Outbound(peer)).ToArray());
            Incoming(peer,Outbound(server).Where(l=>!lost || !l.StartsWith("LOOT_COMMIT|")).ToArray());
            HostGoes(true); GuestGoes(false); Later();
            SeatOn(peer); var ghosts=Living(); Grab(peer,ghosts);
            HostGoes(false); Meet();
            Room(ghosts.Length==0 && Bank==bank+50 && WalletOf(peer)==Bank && WalletOf(server)==Bank,
                $"COMMIT lost={lost}: a coin that has paid is gone from the guest's floor: {ghosts.Length} left, bank +{Bank-bank} of 50");
        }
    }

    // The guest declines a shared weapon while the host is away, and stands in a new menu for it when they meet.
    static void MenuOpenAtTheMeeting()
    {
        dc.ui.ReplaceItem NewMenu()
        {
            pickerMenu=Blank<dc.ui.ReplaceItem>();
            var menus=Blank<ArrayObj>(); Append(menus,pickerMenu); PairNativeFixture.Set(pickerMenuClass,menus,"ALL");
            return pickerMenu;
        }
        Props(typeof(dc.ui.ReplaceItem),"source item"); Props(typeof(dc.libs.Process),"destroyed");
        PopWeapon(server,4,1,"Bow"); SettleWallet();
        SeatOn(peer); var copy=Living().OfType<ItemDrop>().Single(); ReadyItem(copy);
        var first=NewMenu(); Touch(peer,copy);
        Want(ReferenceEquals(first.source,copy) && Loose(server)==0,"the guest holds the shared weapon in his menu");
        HostGoes(true); Later();
        PairNativeFixture.Set(first,true,"destroyed"); for(int i=0;i<3;i++) WireTurn();
        var second=NewMenu(); SeatOn(peer); copy.onActivate(Me(peer),false);
        Want(ReferenceEquals(second.source,copy),"the guest opens the menu again");
        HostGoes(false); Meet();
        Room(!copy.destroyed && !peer.Native.TryOccurrence(copy,out _) && Loose(server)==0,
            $"an item in an open menu is not offered to the host: host [{Shared(server)}]");
        PairNativeFixture.Set(second,true,"destroyed"); for(int i=0;i<4;i++) WireTurn();
        Room(Shared(server)=="Bow" && Shared(peer)=="Bow" && SameIds(),$"declined again, it is shared once: host [{Shared(server)}], guest [{Shared(peer)}]");
        pickerMenu=null;
    }

    // TreasureChest.open sets isOpen and starts the timer that throws out contents one by one. InteractionSync wraps it.
    public static bool OpenChest(TreasureChest __instance)
    {
        using(SharedLootRun.Chest(__instance)) PairNativeFixture.Set(__instance,true,"isOpen");
        return false;
    }
    public static bool PopElement(ArrayObj __instance,ref object __result)
    {
        bool removed=false; __result=__instance.getDyn(__instance.length-1);
        PairNativeFixture.RemoveElement(__instance,__result,ref removed);
        return false;
    }
    static TreasureChest Chest(Seat seat,int cx)
    {
        SeatOn(seat);
        var chest=Fresh(Blank<TreasureChest>()); PairNativeFixture.Set(chest,level,"_level"); PairNativeFixture.Set(chest,cx,"cx"); PairNativeFixture.Set(chest,5,"cy");
        var contents=Blank<ArrayObj>(); for(int i=0;i<3;i++) Append(contents,Blank<InventItem>());
        PairNativeFixture.Set(chest,contents,"contents"); Append(floor,chest);
        return chest;
    }

    // A chest belongs to the player who saw its first item, whatever happens at the door in between.
    static void ChestsOfOnePlayer()
    {
        Props(typeof(TreasureChest),"isOpen contents");
        Stub(typeof(TreasureChest),"open",typeof(SharedLootFix1),nameof(OpenChest));
        Stub(typeof(ArrayObj),"pop",typeof(SharedLootFix1),nameof(PopElement));
        void Open(Seat seat,TreasureChest chest) { chest.open(Me(seat)); for(int i=0;i<3;i++) WireTurn(); }

        // The guest opens one alone. The host's world must not keep its contents: it is saved as soon as they meet.
        var own=Chest(peer,20); var copy=Chest(server,20); var other=Chest(server,60);
        HostGoes(true); Later();
        int notices=ChestNotices(false);
        Open(peer,own);
        Room(copy.contents.length==0 && !copy.isOpen,$"the host's copy is empty before its first item could appear: {copy.contents.length} of 3 left");
        PopWeapon(peer,20,0,"Mine");
        HostGoes(false); Meet();
        Room(copy.isOpen && copy.contents.length==0,"after the meeting the host sees it open, and a save keeps it so");
        Room(!other.isOpen && other.contents.length==3 && ChestNotices(false)==notices,"no other chest is touched, no message for a chest that opens by itself");
        Room(Shared(server)=="Mine" && Shared(peer)=="Mine" && SameIds(),$"its weapon is shared: host [{Shared(server)}], guest [{Shared(peer)}]");
        // The host comes back alone and tries it himself.
        var second=Chest(peer,24); var secondCopy=Chest(server,24);
        HostGoes(true); Later(); Open(peer,second); PopWeapon(peer,24,0,"Second"); GuestGoes(true); HostGoes(false); Later();
        Open(server,secondCopy);
        Room(secondCopy.contents.length==0 && ChestNotices(false)==notices+1,"the host opens an empty chest himself and is told why");
        GuestGoes(false); Meet();
        Room(Shared(server)=="Mine,Second" && Shared(peer)=="Mine,Second" && SameIds(),$"the guest's second weapon is shared: host [{Shared(server)}], guest [{Shared(peer)}]");

        // The host is back in the room while the chest still throws out items, and the guest's ticket is not there yet.
        HostGoes(true); Later();
        PopWeapon(peer,21,0,"Early"); HostGoes(false);
        PopWeapon(peer,21,1,"Late"); var lateCell=Fresh(CellAt(21)); Pop(peer,21,2,lateCell); Swap(peer,"Swapped");
        Meet();
        const string gap="Early,Late,Mine,Second,Swapped";
        Room(Shared(server)==gap && Shared(peer)==gap && SameIds(),$"its last items and a weapon replaced in that time are shared: host [{Shared(server)}], guest [{Shared(peer)}]");
        int cells=Me(peer).cells, hostCells=Me(server).cells; Touch(peer,lateCell); SettleWallet();
        Room(Me(peer).cells==cells+17 && Me(server).cells==hostCells+17,"its last cell goes to both");

        // Together the host's copy pays. He leaves between two items: his copy still has all of them.
        notices=ChestNotices(false);
        var lost=PopWeapon(peer,22,0,"HostFirst"); Room(lost.destroyed,"together the guest waits for the host's copy");
        HostGoes(true); Later();
        var paused=PopWeapon(peer,22,1,"HostSecond");
        Room(paused.destroyed && ChestNotices(false)==notices,"the rest of that chest stays the host's");
        HostGoes(false); Meet();
        PopWeapon(server,22,0,"HostFirst"); PopWeapon(server,22,1,"HostSecond"); SettleWallet();
        const string both="Early,HostFirst,HostSecond,Late,Mine,Second,Swapped";
        Room(Shared(server)==both && Shared(peer)==both && SameIds(),$"the host's copy pays every item: host [{Shared(server)}], guest [{Shared(peer)}]");

        // The guest has not seen the host open this one: he was still loading, or stood in another room.
        var taken=PopWeapon(server,23,0,"Taken"); SettleWallet(); Grab(server,taken);
        HostGoes(true); Later();
        var again=PopWeapon(peer,23,0,"Taken");
        Room(again.destroyed && ChestNotices(false)==notices+1,"a chest the host has emptied before does not pay the guest a second time");

        // The host has walked through the door and has said so, but the guest's loot world is still open.
        HostGoes(false); Meet();
        var doorway=Chest(peer,25); var doorwayCopy=Chest(server,25);
        HostEnters(roomsOf[server].Side,roomsOf[server].SideFloor); Marker(server); for(int i=0;i<3;i++) WireTurn();
        Want(HasTicket && peer.Native.Enabled,"the guest's loot world must still be open");
        Open(peer,doorway);
        var atDoor=PopWeapon(peer,25,0,"Door"); CloseWire(); PopWeapon(peer,25,1,"DoorLate");
        Room(!atDoor.destroyed && doorwayCopy.contents.length==0,$"a chest the guest opens in that moment is his: the host's copy keeps {doorwayCopy.contents.length} of 3");
        HostGoes(false); Meet();
        const string all="Door,DoorLate,"+both;
        Room(Shared(server)==all && Shared(peer)==all && SameIds(),$"and both of its items are shared: host [{Shared(server)}], guest [{Shared(peer)}]");
    }

    // Both have been in the side room. Then one of them walks back alone.
    static void BothVisitedTheRoom()
    {
        foreach(int trip in new[]{0,1,2})
        {
            bool hostFirst=trip==1;
            string who=trip==0 ? "guest first" : trip==1 ? "host first" : "through a shared door";
            SeatOn(server);
            var gold=Fresh(GoldAt(30,11)); Init(server.Native,gold); var gem=Fresh((Gem)HostDrop(SliceKind.Gem)); Init(server.Native,gem);
            var cell=Fresh(CellAt(33)); Init(server.Native,cell); server.Native.FinishCreates();
            var weapon=PopWeapon(server,4+trip,1,"Bow"); var rest=Fresh(GoldAt(31,4)); Init(server.Native,rest); SettleWallet();
            // A portal, or a Z-door while somebody is down, commits an exit although the floor stays the same.
            if(trip==2) foreach(var seat in new[]{server,peer}) { Me(seat); SharedLootRun.CommitExit(seat.Net,5); }
            HostGoes(true); GuestGoes(true); Meet();
            SeatOn(server); var side=Fresh(GoldAt(12,3)); Init(server.Native,side); SettleWallet();
            int bank=Bank, hostCells=Me(server).cells, guestCells=Me(peer).cells, held=Me(peer).inventory.items.length;
            if(hostFirst)
            {
                HostGoes(false); Later(); Grab(server,gold,weapon);
                Room(Bank==bank+11 && Holds(Me(server),weapon.item),$"{who}: the host takes gold and weapon on the main map");
                HostGoes(true); GuestGoes(false); Later();
            }
            else GuestGoes(false);
            SeatOn(peer); var seen=Living();
            var want=hostFirst ? 3 : 5;
            Room(seen.Length==want,$"{who}: the guest finds the shared loot of the main map: {seen.Length} of {want}");
            if(!hostFirst)
            {
                var early=seen.OfType<GoldOre>().FirstOrDefault(g=>g.value==11);
                if(early!=null) { int before=WalletOf(peer); Grab(peer,early); Room(!early.destroyed && WalletOf(peer)==before,$"{who}: in his first second he neither takes nor destroys it"); }
                Later();
            }
            Grab(peer,seen.Where(e=>e is not GoldOre { value:4 }).ToArray());
            Room(Bank==bank+22 && WalletOf(peer)==Bank && Me(peer).cells==guestCells+17 && Me(server).cells==hostCells+17,
                $"{who}: gold and gem are in the bank at once (+{Bank-bank} of 22) and the cell goes to both: guest +{Me(peer).cells-guestCells}, host +{Me(server).cells-hostCells} of 17");
            Room(Me(peer).inventory.items.length==held+(hostFirst ? 0 : 1) && gem.destroyed && gold.destroyed && weapon.destroyed && !rest.destroyed,
                $"{who}: the host's originals of what is taken are gone, the rest stays");
            // The copy he left in the side room follows the host as well.
            Grab(server,side); HostGoes(false); GuestGoes(true); Later();
            Room(Loose(peer)==0,$"{who}: the coin the host took in the side room is gone there");
            GuestGoes(false); Meet();
            Room(Bank==bank+25 && WalletOf(server)==Bank && WalletOf(peer)==Bank,$"{who}: every coin was paid once, +{Bank-bank} of 25: {Purses}");
            Room(Loose(server)==1 && Loose(peer)==1 && Me(peer).cells==guestCells+17,$"{who}: one coin is left on both floors: {Loose(server)}/{Loose(peer)}");
            SeatOn(peer); Grab(peer,Living()); SettleWallet();
            Room(Bank==bank+29 && Loose(server)==0 && Loose(peer)==0,$"{who}: and it is shared as before: {Purses}");
        }
    }

    // NET13-XFIXB. The guest is alone and owns the enemies of his room (MobsSynchronization.OwnsRoom) until the host is announced
    // there. LOOT_ROOM tells his loot world 0.35 s earlier that the host is back, and the drops of a kill fall some time after it.
    // The host's copy of the enemy pays nothing for these kills, so nothing of them may vanish.
    static readonly List<(object Row,Func<dc.Entity> Make)> falling=new();
    static void KillAlone(params Func<dc.Entity>[] drops)
    {
        SeatOn(peer);
        var room=peer.Level; var queue=Blank<ArrayObj>(); PairNativeFixture.Set(room,queue,"newLoots");
        var mob=Blank<dc.en.mob.Zombie>(); PairNativeFixture.Set(mob,room,"_level"); PairNativeFixture.Set(mob,4711,"net");
        var owned=AccessTools.Field(typeof(MS),"s_ownedRoom");
        owned.SetValue(null,room.HashlinkPointer);
        try
        {
            Want(MS.GuestOwns(mob),"the guest owns this enemy");
            MS.Hook_Mob_onDie(_=>Call(peer.Native,"DropMobLoot",(dc.en.Hook_Mob.orig_dropLoot)(_=>{
                foreach(var make in drops) { var row=Blank<virtual_cx_cy_k_t_<double>>(); falling.Add((row,make)); Append(queue,row); }
            }),mob),mob);
        }
        finally { owned.SetValue(null,IntPtr.Zero); }
    }
    static dc.Entity[] DropsFall()
    {
        SeatOn(peer);
        var room=peer.Level; var queue=PairNativeFixture.Get<ArrayObj>(room,"newLoots"); var made=new List<dc.Entity>();
        Call(peer.Native,"DrainMobLoot",(dc.pr.Hook_Level.orig_updatedDelayedLoots)(_=>{
            foreach(var (row,make) in falling)
            {
                Call(peer.Native,"RemoveQueueEntry",(Hook_ArrayObj.orig_remove)((_,_)=>true),queue,row);
                var actor=make(); made.Add(actor);
                if(actor is ItemDrop drop) Call(peer.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),drop); else Init(peer.Native,actor);
            }
        }),room);
        falling.Clear(); peer.Native.FinishCreates();
        return made.ToArray();
    }
    static void KillsOfTheGuest()
    {
        int n=0;
        foreach(bool side in new[]{true,false})
            foreach(string when in new[]{"the host is elsewhere","the host has said that he comes, but his announcement is not there","killed just then, and the drops fall when both are here"})
            {
                string what=(side ? "side room, " : "main map, ")+when, name="Drop"+ ++n;
                if(side) GuestGoes(true); else HostGoes(true);
                Later();
                if(!when.StartsWith("the host is elsewhere")) HostGoes(side);
                KillAlone(()=>Weapon(name,true),()=>Fresh(GoldAt(30,7)),()=>Fresh(CellAt(31)));
                dc.Entity[] made=null;
                if(!when.StartsWith("killed")) made=DropsFall();
                if(when.StartsWith("the host is elsewhere")) HostGoes(side);
                Meet();
                made??=DropsFall();
                Later(); SettleWallet();
                Room(made.All(e=>!e.destroyed),$"{what}: all {made.Length} drops are still there ({made.Count(e=>!e.destroyed)})");
                Room(Shared(server)==name && Shared(peer)==name && SameIds(),$"{what}: the weapon is shared: host [{Shared(server)}], guest [{Shared(peer)}]");
                int bank=Bank, hostCells=Me(server).cells, cells=Me(peer).cells;
                foreach(var actor in made) if(actor is not ItemDrop && !actor.destroyed) Touch(peer,actor);
                SettleWallet();
                Room(Bank==bank+7 && WalletOf(peer)==Bank && Me(peer).cells==cells+17 && Me(server).cells==hostCells+17,
                    $"{what}: gold +{Bank-bank} of 7, cells +{Me(peer).cells-cells} for the guest and +{Me(server).cells-hostCells} of 17 for the host");
                foreach(var copy in Weapons(server)) { ReadyItem(copy); Touch(server,copy); }
                SettleWallet();
                if(side) { HostGoes(false); GuestGoes(false); Meet(); }
            }
    }

    // The host is already behind a door when the guest arrives on the floor: there has never been a ticket for him here.
    static void GuestLateOnTheFloor(bool first,bool restart)
    {
        if(!first)
        {
            foreach(var seat in new[]{server,peer})
            {
                Me(seat);
                if(!restart) { SharedLootRun.CommitExit(seat.Net,5); continue; }
                Set(seat.Net,"_restartPending",1); SharedLootRun.Frame(); Set(seat.Net,"_restartPending",0);
                Set(seat.Net,"_pairedPositionGeneration",seat.Net.LootRestartGeneration+1);
            }
            NextFloor(server); AddRoom(server,"next");
            HostEnters(server.Level,server.Floor);
        }
        HostGoes(true);
        if(!first) { NextFloor(peer); AddRoom(peer,"next"); }
        Later();
        int bank=Bank, purse=WalletOf(peer), hostCells=Me(server).cells;
        var weapon=PopWeapon(peer,20,0,"ChestSword"); PopWeapon(peer,20,1,"ChestShield");
        var gold=Fresh(GoldAt(21,11)); Pop(peer,20,2,gold); var cell=Fresh(CellAt(22)); Pop(peer,20,2,cell);
        var hero=Me(peer); int cells=hero.cells;
        Grab(peer,weapon,gold,cell);
        Room(Holds(hero,weapon.item) && WalletOf(peer)==purse+11 && hero.cells==cells+17,
            $"the guest takes what lies in front of him: weapon {Holds(hero,weapon.item)}, gold +{WalletOf(peer)-purse} of 11, cells +{hero.cells-cells} of 17");
        Room(Me(server).cells==hostCells+17,$"the host gets his share of the cells: +{Me(server).cells-hostCells} of 17");
        Swap(peer,"OldBow");
        HostGoes(false);
        if(first) { Me(peer); ClientCommitted(); SettleWallet(); } else Meet();
        Room(Bank==bank+11 && WalletOf(server)==Bank && WalletOf(peer)==Bank,$"the gold reaches the bank, once: {Purses}");
        Room(Shared(server)=="ChestShield,OldBow" && Shared(peer)=="ChestShield,OldBow" && SameIds(),
            $"what he left is shared: host [{Shared(server)}], guest [{Shared(peer)}]");
        int notices=ChestNotices(false); var repeat=PopWeapon(server,20,0,"ChestSword"); SettleWallet();
        Room(repeat.destroyed && ChestNotices(false)==notices+1 && Me(server).cells==hostCells+17,"the host's copy of the chest pays nothing");
    }

    // The game saves and quits inside the Challenge rift. The loot lies on the main map, which has another id.
    static void ContinueInTheRift()
    {
        PopWeapon(server,4,1,"ChestA"); PopWeapon(server,4,2,"ChestB"); SettleWallet(); Swap(peer,"GuestOld"); SettleWallet();
        const string all="ChestA,ChestB,GuestOld";
        Want(Shared(server)==all && Shared(peer)==all,"before the save");
        SeatOn(server);
        var origins=SharedLootRun.SaveOrigins("fixture"); Want(origins?.Count==3,"three origins");
        var saved=Weapons(server).Select(d=>(Name:Named(d),d.isNew,d.__uid,d.item.permanentId)).ToArray();
        // Continue: the same floor as new native objects, both heroes in the rift.
        foreach(var seat in new[]{server,peer})
        {
            NextFloor(seat); PairNativeFixture.Set(seat.Level.map,PairNativeFixture.Text("fixture"),"id"); AddRoom(seat,"Rift");
        }
        // Both PCs load the same saved world.
        foreach(var seat in new[]{peer,server})
            foreach(var row in saved)
            {
                SeatOn(seat);
                var drop=Weapon(row.Name,row.isNew); PairNativeFixture.Set(drop,row.__uid,"__uid"); PairNativeFixture.Set(drop.item,row.permanentId,"permanentId");
            }
        foreach(var seat in new[]{server,peer})
            Set(seat.Pair,"loadedLootFloor",new PairSummary("fixture",123,9,0,false,DateTimeOffset.UnixEpoch.ToString("O"),2,1){LootOrigins=origins});
        HostGoes(true); GuestGoes(true); Meet();
        SeatOn(server); var inside=SharedLootRun.SaveOrigins("fixture");
        Room(inside?.Count==3,$"a save made in the rift after Continue still remembers {inside?.Count ?? 0} of 3 items");
        HostGoes(false); GuestGoes(false); Meet();
        Room(Shared(server)==all && Shared(peer)==all && SameIds(),$"back on the main map all of it is shared: host [{Shared(server)}], guest [{Shared(peer)}]");
    }
}
