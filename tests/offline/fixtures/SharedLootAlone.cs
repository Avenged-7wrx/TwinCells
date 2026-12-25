using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using dc.en;
using dc.en.loot;
using dc.hl.types;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;

// NET13-HOT1 item 2 (audit A14). The guest's connection drops in a Shared Loot run and the host plays on alone. The exit, the
// channel, the bank and the PAIR link are the product's. Only the native door and the next floor are supplied here.
public static partial class SharedLootFix1
{
    static LevelExitSync aloneExits;
    static int aloneFailed, aloneMoney;
    static bool aloneNextFloor;

    static void Alone(bool ok,string what)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ")+what);
        if(!ok) aloneFailed++;
    }
    static bool AloneDoor()
    {
        var hero=Me(server);
        PairNativeFixture.Set(nativeExit,level,"_level");
        return aloneExits.TryBeginCoordinatedTransition(server.Net,nativeExit,hero);
    }
    // The Shared Loot half of the same question, without going through.
    static bool AloneOpen() { Me(server); return SharedLootRun.DoorCanCommit(server.Net,"fixture-door"); }
    static DoorHold AloneStatus(bool ready) { Me(server); return SharedLootRun.DoorStatus(server.Net,ready,false); }
    static IDictionary HostClients => Get<IDictionary>(server.Net,"_clients");
    static int HostBank()
    {
        var economy=Get<object>(server.Channel,"economy");
        return ((LootBank)AccessTools.Property(economy.GetType(),"Bank").GetValue(economy)).Balance;
    }
    static int WalletOf(Seat seat) { Me(seat); return Money; }

    // CleanupHostClient's order: the connection leaves the table before its PAIR link retires. The door stays closed between
    // the two, also for a link that is paused at that moment.
    static void LoseGuest()
    {
        Me(server);
        HostClients.Remove(2);
        Set(server.Net,"_connectedClientCount",0);
        var link=server.Net.CurrentPairLink;
        link.TitlePending=true;
        Alone(!server.Net.HasRemote && server.Net.LootLink==null && !AloneDoor() && AloneStatus(false)==DoorHold.Partner,
            "a PAIR link that has not retired yet keeps the door closed");
        link.TitlePending=false;
        server.Net.RetirePair(socketPeer);
        SharedLootRun.Frame();
        Want(server.Net.LootLink==null && server.Net.CurrentPairLink==null && !server.Native.Enabled,"link still up");
    }

    static void NextFloor(Seat seat)
    {
        seat.Level=Blank<dc.pr.Level>(); seat.Floor=Blank<ArrayObj>();
        SeatOn(seat);
        PairNativeFixture.Set(Me(seat),seat.Level,"_level");
        PairNativeFixture.Set(seat.Level.map,PairNativeFixture.Text("next"),"id");
    }
    static void PublishNextFloor()
    {
        NextFloor(server);
        PublishFloor();
    }
    // Another room of the floor, or the same Level again. Each branch change publishes a new CSF epoch.
    static void HostEnters(dc.pr.Level room,ArrayObj entities)
    {
        server.Level=room; server.Floor=entities;
        SeatOn(server);
        PairNativeFixture.Set(Me(server),room,"_level");
        PublishFloor();
    }
    static void PublishFloor()
    {
        var field=AccessTools.Field(typeof(RunLaunchCoordinator),"_hostDescriptor");
        var prior=field.GetValue(null);
        try
        {
            field.SetValue(null,hostDescriptor);
            CsfCall("PublishHostWireEpoch");
            Want(CoopSyncFixes.TryReadLootEpoch(server.Net,out ticket),"next floor epoch");
            Set(header,"Epoch",ticket.Epoch); Set(header,"Level",ticket.Level);
            Want((bool)CsfCall("FillWireWorldHeader",server.Net,header),"next floor manifest");
        }
        finally { field.SetValue(null,prior); }
        SharedLootRun.Frame();
    }

    // The gold a lone host picks up runs the native reward and enters the pair's bank.
    static void PickAlone(int value)
    {
        Me(server);
        var coin=GoldAt(30,value); Init(server.Native,coin);
        int before=Money, bank=HostBank();
        var pick=(dc.en.loot.Hook_GoldOre.hook_pickUp)pairHooks["Hook_GoldOre.pickUp"];
        pick((g,h)=>NativeAdd(h,g.value),coin,Me(server)); KillAt(server,coin);
        Alone(Money==before+value && HostBank()==bank+value,$"alone: picked up {Money-before} of {value} gold, bank {bank} -> {HostBank()}");
    }

    // One drop of each kind on the host's present floor.
    static dc.Entity[] DropAll()
    {
        Me(server);
        var gold=GoldAt(30,11); Init(server.Native,gold);
        var gem=(Gem)HostDrop(SliceKind.Gem); Init(server.Native,gem);
        var cell=CellAt(31); Init(server.Native,cell);
        return new dc.Entity[]{gold,gem,cell};
    }
    static void TakeAll(dc.Entity[] drops,string what)
    {
        var hero=Me(server);
        int money=Money, cells=hero.cells, bank=HostBank();
        foreach(var drop in drops) Contact(server,drop);
        Alone(Money==money+22 && HostBank()==bank+22 && hero.cells==cells+17,
            $"{what}: credited {Money-money} of 22 gold (bank {HostBank()-bank}) and {hero.cells-cells} of 17 cells");
    }
    static int AloneNotices(bool ru)
    {
        string text=(string)AccessTools.Method(typeof(SharedLootLobby),"AloneNotice")?.Invoke(null,new object[]{ru});
        var queue=(IEnumerable)AccessTools.Field(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI),"PendingSystemMessages").GetValue(null);
        return text==null ? -1 : queue.Cast<object>().Count(m=>Get<string>(m,"Text")==text);
    }

    static void AloneCase(string row)
    {
        aloneFailed=0;
        aloneNextFloor=row=="TxAloneRejoinNext";
        Stub(typeof(LobbySession),"IsInActualRun",typeof(SharedLootFix1),nameof(InWorld));
        aloneExits=Blank<LevelExitSync>();
        Set(aloneExits,"_log",Serilog.Log.Logger);
        Set(aloneExits,"_localDoorKey","fixture-door"); Set(aloneExits,"_localPressed",true);
        Me(server); NativeFixtureExit();
        Alone(!AloneDoor() && AloneStatus(false)==DoorHold.Partner && AloneStatus(true)==DoorHold.Partner,
            "live link: the door waits for the partner's receipt");
        if(row=="TxAloneCut") AloneCut();
        else if(row=="TxAloneRestart") AloneRestart();
        else if(row=="TxAloneDoor") AloneAtDoor();
        else if(row=="TxAlonePortal") AloneAndBack(true);
        else if(row=="TxAloneRoom") AloneAndBack(false);
        else return; // the relink script drops the physical connection next
        Want(aloneFailed==0,$"{row} failures={aloneFailed}");
    }

    static void AloneAtDoor()
    {
        var link=server.Net.CurrentPairLink;
        link.TitlePending=true;
        SharedLootRun.Frame();
        Alone(server.Net.LootLink==null && !AloneDoor() && AloneStatus(false)==DoorHold.Partner && AloneStatus(true)!=DoorHold.None,
            "a link that only pauses keeps the door closed");
        link.TitlePending=false;
        PumpGame();
        Alone(!AloneDoor() && AloneStatus(true)==DoorHold.Partner,"the resumed link still needs a receipt");
        LoseGuest();
        PickAlone(5);
        // Nobody can join a running pair world. A partner who connects again waits in the lobby until the host is back there.
        HostClients.Add(2,Blank<NetNode.ClientConnection>());
        Alone(AloneOpen() && AloneStatus(false)==DoorHold.None,"a partner who connects again leaves the door open");
        HostClients.Remove(2);
        Alone(AloneStatus(false)==DoorHold.None && AloneStatus(true)==DoorHold.None,
            $"link lost: no partner or claim hint ({AloneStatus(false)}/{AloneStatus(true)})");
        Alone(SharedLootRun.DoorStatus(server.Net,true,true)==DoorHold.Launch,"link lost: a Boss Rush door still shows its own launch");
        Alone(AloneNotices(false)==0,"no notice before the host leaves");
        Alone(AloneDoor() && server.Net.NextExitTransitionSequence==1 && Get<bool>(server.Run,"exitCommitted"),"link lost: the host leaves the floor");
        PublishNextFloor();
        PickAlone(3);
        Alone(SharedLootRun.DoorStatus(server.Net,true,true)==DoorHold.Launch,"a second floor alone: a Boss Rush door still shows its own launch");
        Alone(AloneStatus(false)==DoorHold.None && AloneStatus(true)==DoorHold.None && AloneDoor() && server.Net.NextExitTransitionSequence==2,
            "a second floor alone: the host leaves it too");
        Alone(AloneNotices(false)==1 && AloneNotices(true)==0,$"one notice that progress is not saved over two exits ({AloneNotices(false)})");
        Alone(!server.Channel.Faulted && HostBank()==WalletOf(server) && HostBank()==28,$"bank {HostBank()} equals the host's {WalletOf(server)} gold");
    }

    // The Challenge rift behind a portal (a committed exit) or a Z-door room (no exit at all). The way back leads to the same
    // native Level, with the drops from before the link was lost and new ones.
    static void AloneAndBack(bool portal)
    {
        Me(server); SharedLootRun.WithdrawDoor(server.Net);
        var early=DropAll();
        SettleWallet();
        var main=server.Level; var mainItems=server.Floor;
        var room=Blank<dc.pr.Level>(); var roomItems=Blank<ArrayObj>();
        SeatOn(server);
        Alone(early.All(d=>server.Native.TryOccurrence(d,out _)),"the drops are shared before the link is lost");
        LoseGuest();
        for(int trip=1;trip<=2;trip++)
        {
            if(portal) Alone(AloneDoor() && server.Net.NextExitTransitionSequence==trip,"the portal opens, trip "+trip);
            HostEnters(room,roomItems);
            TakeAll(DropAll(),"the other room");
            HostEnters(main,mainItems);
            if(trip==1) TakeAll(early,"back on the main map, drops from before");
            TakeAll(DropAll(),"back on the main map, new drops");
        }
        HostClients.Add(2,Blank<NetNode.ClientConnection>());
        Alone(AloneOpen() && AloneStatus(false)==DoorHold.None && AloneStatus(true)==DoorHold.None,
            $"a guest who joins the lobby: the door stays open ({AloneStatus(false)}/{AloneStatus(true)})");
        TakeAll(DropAll(),"a guest in the lobby");
        HostClients.Remove(2);
        Alone(AloneStatus(false)==DoorHold.None && AloneDoor() && !server.Channel.Faulted && HostBank()==WalletOf(server),
            "the host leaves the floor afterwards, bank "+HostBank());
    }

    static void AloneCut()
    {
        Me(server); SharedLootRun.WithdrawDoor(server.Net);
        for(int i=0;i<4;i++) WireTurn();
        Me(server); Init(server.Native,GoldAt(30,7));
        for(int i=0;i<4;i++) WireTurn();
        Me(peer); TouchMoney(peer,Living().OfType<GoldOre>().Single());
        Incoming(server,Outbound(peer));
        var ledger=server.Channel.Ledger; string id=server.Channel.Occurrence(1);
        Want(ledger.TryGet(id,out var held) && held.State==LootState.Reserved,"no open grant");
        Alone(!AloneDoor() && AloneStatus(true)==DoorHold.Claim,"open cut: the door resolves the partner's claim");
        LoseGuest();
        Alone(ledger.TryGet(id,out var entry) && entry.State==LootState.Quarantined && WalletOf(server)==20 && HostBank()==20,
            "the unanswered grant is quarantined and paid to nobody");
        var tx=Get<LootChannel.Transactions>(server.Run,"candidate");
        Alone(!Get<bool>(tx,"intakeClosed") && Get<string>(tx,"doorKey")==null && Get<long>(tx,"cut")==0,"the lost link cancels the cut");
        Alone(AloneStatus(false)==DoorHold.None && AloneStatus(true)==DoorHold.None,
            $"link lost with an open cut: no hint ({AloneStatus(false)}/{AloneStatus(true)})");
        Alone(AloneDoor() && server.Net.NextExitTransitionSequence==1,"link lost with an open cut: the host leaves the floor");
    }

    static void AloneRestart()
    {
        LoseGuest();
        Set(server.Net,"_restartPending",1);
        Alone(!AloneDoor() && AloneStatus(false)==DoorHold.Partner && server.Net.NextExitTransitionSequence==0,"a pending restart keeps the door closed");
        Set(server.Net,"_restartPending",0);
        Set(server.Net,"_pairedPositionGeneration",server.Net.LootRestartGeneration+1);
        Alone(AloneStatus(false)==DoorHold.None && AloneDoor(),"after the restart the host leaves alone");
    }

    // ---- the guest comes back: steps of fixtures/SharedLootRelink.ps1 ----
    // Transport level only: the host keeps its live run. In the product LaunchPair needs the title screen, which ends that
    // run, so both players meet again in new runs from the last common save.
    public static void AloneDropped()
    {
        foreach(var side in new[]{server,peer})
        {
            SeatOn(side); SharedLootRun.Frame();
            Want(side.Net.LootLink==null && !side.Native.Enabled,"retired transport still admitted");
        }
        PickAlone(5);
        if(aloneNextFloor)
        {
            Alone(AloneDoor(),"link lost: the host leaves the floor");
            PublishNextFloor();
            PickAlone(3);
        }
        aloneMoney=WalletOf(server);
    }
    public static void AloneHeld(string stage)
    {
        long sequence=server.Net.NextExitTransitionSequence;
        Alone(AloneOpen() && server.Net.NextExitTransitionSequence==sequence && AloneStatus(false)==DoorHold.None,
            $"{stage} leaves the door open ({AloneStatus(false)})");
    }
    public static void AloneBack(object hostPair,object peerPair,object physical)
    {
        server.Pair=(PairSession)hostPair; peer.Pair=(PairSession)peerPair; socketPeer=physical;
        // A restarted game: another run object, hero, floor and purse on the guest's side.
        SeatOn(peer); peer.Hooks.Clear(); heroes.Remove(peer); peer.Player=null;
        if(aloneNextFloor) NextFloor(peer);
        Me(peer); live.SetValue(null,null); game.data.money=99;
        SharedLootRun.Begin(peer.Net);
        peer.Run=(SharedLootRun)live.GetValue(null);
        Want(peer.Run!=null,"the returning guest did not start its run");
        peer.Pair.ResumeLiveHero(peer.Pair.CoopId); // its native load has a hero again
        SetClock(peer);
        OpenWire();
        SettleWallet();
        Alone(aloneMoney==(aloneNextFloor ? 28 : 25) && WalletOf(server)==aloneMoney && WalletOf(peer)==aloneMoney && HostBank()==aloneMoney,
            $"both purses and the bank agree: {WalletOf(server)}/{WalletOf(peer)}/{HostBank()} of {aloneMoney}");
        NativeAdd(Me(peer),4); SettleWallet();
        Alone(WalletOf(server)==aloneMoney+4 && WalletOf(peer)==aloneMoney+4,"the guest's next gold reaches both");
        long sequence=server.Net.NextExitTransitionSequence;
        Me(peer); Want(SharedLootRun.DoorCanPublishReady(peer.Net,true),"guest ready");
        Alone(!AloneDoor() && AloneStatus(true)==DoorHold.Partner && server.Net.NextExitTransitionSequence==sequence,"the returned guest must acknowledge the door again");
        bool left=false;
        for(int i=0;i<8 && !left;i++) { WireTurn(); left=AloneDoor(); }
        Alone(left && server.Net.NextExitTransitionSequence==sequence+1 &&
            readWire(true).Count(l=>l.StartsWith("EXITCOMMIT|",StringComparison.Ordinal))==1,"one shared exit after the receipt");
        Want(aloneFailed==0,$"rejoin failures={aloneFailed}");
    }
}
