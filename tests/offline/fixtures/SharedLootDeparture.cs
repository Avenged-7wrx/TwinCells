using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using dc;
using dc.en.loot;
using dc.tool;
using DeadCellsMultiplayerMod;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;

public static partial class SharedLootFix1
{
    static int guestExits, hostExits, saves, freezes;
    static string[] delayed;
    static string captured;
    static readonly System.Collections.Generic.List<string> said=new();
    static bool Say(string message) { said.Add(message); return false; }
    static int ToldToWait() => said.Count(m=>m==PairSession.WaitingText(false));
    static bool InWorld(ref bool __result) { __result=true; return false; }
    static bool ReturnToMenu()
    {
        if(activeSeat==peer)guestExits++;else hostExits++;
        return false;
    }

    // The stand-in serializer records the projected cells, money and item count.
    // The lobby, channel, cut, PAIR files and confirmation run the built code.
    static HeroRecord DepartureHero(PlayerId id)
    {
        var hero=SavedHero(id);
        var fields=hero.Fields;
        return hero with { Fields=fields with {
            Cells=game.hero.cells, Money=Money,
            Inventory=fields.Inventory with { Hxbit=[(byte)game.hero.inventory.items.length] }
        }};
    }
    static bool FreezeDeparture(PlayerId __0,ref HeroRecord __result)
    {
        Want(activeSeat==peer,"wrong guest capture");
        freezes++;
        __result=DepartureHero(__0);
        return false;
    }
    static bool WriteDeparture(dc.User __0,bool __1)
    {
        var pair=server.Pair;
        Want(activeSeat==server && !__1 && __0==game.user,"not a full host retry");
        Want(SharedLootRun.RequestSave(pair,__1,out var bank,out var proof) &&
            SharedLootRun.CheckCapture(proof),"unconfirmed departure save");
        Want(!Living().Any(a=>a is GenericCell or dc.en.inter.ItemDrop),"granted loot also in world");
        pair.Save([1,2,3],new("fixture",123,9,0,false,DateTimeOffset.UnixEpoch.ToString("O"),2,1),
            DepartureHero(pair.Players.Local),loot:bank,proof:proof);
        saves++;
        return false;
    }

    static void DepartArm()
    {
        Me(peer);
        var entry=Blank<ModEntry>();
        Set(entry,"<Logger>k__BackingField",Serilog.Log.Logger);
        Hook__Save.orig_save refuse=(_,_)=>throw new Exception("client attempted native save");
        void Save(bool only) => AccessTools.Method(typeof(ModEntry),"SaveWorld").Invoke(entry,new object[]{refuse,game.user,only});
        int transitions=0;
        Hook_Main.orig_transition original=(_,_,_,_,_,_)=>transitions++;
        var transition=AccessTools.Method(typeof(LobbySession),"OnClientLaunchTransition").CreateDelegate<Hook_Main.hook_transition>();
        void Transition() => transition(original,null,null,null,HaxeProxy.Runtime.Ref<bool>.Null,null,default);
        var frame=AccessTools.Field(typeof(ModEntry),"_presenceFrameStamp");
        Save(true); Transition();
        Save(false); frame.SetValue(null,(long)frame.GetValue(null)+1); Transition();
        Want(transitions==2,"data-only or previous-frame save intercepted transition");
        Save(false); Transition(); Transition();
        Want(transitions==2 && guestExits==0,"guest title transition escaped before settlement");
    }

    static void DepartureCase(string row)
    {
        Props(typeof(dc.User),"mainGame mainGameData");
        Props(typeof(GameData),"gameSeed curRunId");
        var user=Blank<dc.User>();
        PairNativeFixture.Set(game,user,"user");
        PairNativeFixture.Set(user,game,"mainGame");
        foreach(var seat in new[]{server,peer})
        {
            Me(seat);
            PairNativeFixture.Set(game.data,123,"gameSeed");
            PairNativeFixture.Set(game.data,9,"curRunId");
        }
        Stub(typeof(LobbySession),"ForceExitToMainMenu",typeof(SharedLootFix1),nameof(ReturnToMenu));
        Stub(typeof(LobbySession),"IsInActualRun",typeof(SharedLootFix1),nameof(InWorld));
        Stub(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI),"PushSystemMessage",typeof(SharedLootFix1),nameof(Say));
        Stub(typeof(SharedLootRun),"RetrySave",typeof(SharedLootFix1),nameof(WriteDeparture));
        Stub(typeof(NativeHero),"Capture",typeof(SharedLootFix1),nameof(FreezeDeparture));
        if(row=="TxDepartLegacy")
        {
            Incoming(peer,"LOOT_SAVED|"+peer.Channel.Scope+"|1");
            Incoming(server,"LOOT_DEPART|"+server.Channel.Scope+"|1");
            for(int n=0;n<8;n++)WireTurn();
            Want(saves==0 && freezes==0 && !server.Channel.Faulted && !peer.Channel.Faulted,"old peer changed state");
            RefusedExit();
            return;
        }
        if(row=="TxDepartOld")
        {
            // An unextended guest sends only EXIT. Wrong role and scope cannot arm the host.
            Incoming(server,"LOOT_SAVED|"+server.Channel.Scope+"|1","LOOT_DEPART|wrong|1",
                "LOOT_DEPART|"+server.Channel.Scope+"|0");
            RefusedExit();
            return;
        }
        if(row is not ("TxDepart" or "TxDepartAsk" or "TxDepartStale" or "TxDepartLost" or "TxDepartLostDisk" or "TxDepartLostAsk"))
        {
            DepartArm();
            var request=Outbound(peer).Single(l=>l.StartsWith("LOOT_DEPART|"));
            if(row=="TxDepartOvertake")
            {
                Incoming(server,request);
                Want(Get<bool>(server.Run,"fullSave"),"missing departure request");
                RefusedExit();
                Incoming(server,request);
                for(int n=0;n<8;n++)WireTurn();
                Want(saves==0 && freezes==0 && !Get<bool>(server.Run,"saveRequested"),"capture survived EXIT");
                return;
            }
            Incoming(peer,request,request.Replace("DEPART","SAVED")+"1");
            // An old host ignores the request. Exercise the exact deadline without sleeping.
            clockMs=4999;
            SharedLootRun.Frame();
            Want(guestExits==0,"premature release");
            switch(row)
            {
                case "TxDepartDeadline": clockMs=5000; break;
                case "TxDepartCross": LobbySession.PairReturnToTitle(); break;
                case "TxDepartEnd": SharedLootRun.End("test end"); break;
                case "TxDepartLink": Set(peer.Net,"_pairLink",null); break;
                case "TxDepartFault": peer.Channel.Fault("test"); break;
                default: throw new Exception(row);
            }
            SharedLootRun.Frame();
            clockMs=6000;
            SharedLootRun.Frame();
            Want(guestExits==1 && saves==0,"guest release count "+guestExits);
            Console.WriteLine($"PASS {row} releases={guestExits} writes={saves}");
            if(row=="TxDepartDeadline")RefusedExit();
            return;
        }
        SetupEquipment();
        synchronousChoice=true;
        var original=PublishWeapons(1).Single();
        var copy=Replicas().Single();
        ReadyItem(original); ReadyItem(copy);
        ContactItem(copy,Me(peer),false);
        for(int i=0;i<8;i++)WireTurn();
        Want(equipmentNative==1 && Holds(Me(peer),copy.item),"guest weapon not granted");
        Me(server);
        var cell=CellAt(9);
        Init(server.Native,cell);
        PairNativeFixture.Set(cell,5,"value");
        PumpGame();
        Me(peer);
        TouchCell(peer,Living().OfType<GenericCell>().Single());
        Incoming(server,Outbound(peer));
        var grant=Outbound(server).Single(l=>l.StartsWith("LOOT_GRANT|"));
        NativeAdd(Me(peer),7);
        DepartArm();
        var depart=Outbound(peer);
        string requestLine=depart.Single(l=>l.StartsWith("LOOT_DEPART|"));
        Want(Array.FindIndex(depart,l=>l.StartsWith("LOOT_GAIN|")) is >=0 and var gain &&
            gain<Array.IndexOf(depart,requestLine),"unflushed money report");
        Incoming(server,depart);
        Incoming(server,requestLine);
        var waiting=Outbound(server);
        Want(!waiting.Any(l=>l.Contains("|save|")) && saves==0,"save passed an unresolved grant");
        Incoming(peer,grant,grant);
        Incoming(peer,waiting);
        Incoming(server,Outbound(peer));
        for(int n=0;n<128;n++)
        {
            var lines=Outbound(server);
            if(lines.Any(l=>l.StartsWith("LOOT_SAVED|")))
            {
                delayed=lines;
                break;
            }
            Incoming(peer,lines);
            Incoming(server,Outbound(peer));
        }
        Want(delayed!=null && delayed.Single(l=>l.StartsWith("LOOT_SAVED|"))==requestLine.Replace("DEPART","SAVED") &&
            Array.FindIndex(delayed,l=>l.StartsWith("LOOT_SAVED|"))<Array.FindIndex(delayed,l=>l.Contains("|resume|")),
            "saved receipt missing or after resume");
        var q=server.Pair.Confirmation();
        captured=q.Draft;
        Want(saves==1 && freezes==1 && server.Pair.Captures==1 && clientCalls==1 && partners==1 &&
            equipmentNative==1 && server.Channel.Ledger.Balance==7,"wrong cut or duplicate pay");
        if(row=="TxDepartStale")
        {
            var pair=server.Pair;
            Me(server);
            pair.Save([1,2,4],q.Summary,DepartureHero(pair.Players.Local),loot:new(1,pair.LootRevision,7),
                proof:new(Guid.NewGuid(),new string('a',64)));
            RefusedExit();
            return;
        }
        if(row.StartsWith("TxDepartLost")){LostBeforeAsk(q,row["TxDepartLost".Length..]);return;}
        if(row=="TxDepart")
        {
            Incoming(peer,delayed);
            delayed=null;
            SharedLootRun.Frame();
            Want(guestExits==0 && ((ILootEffects)peer.Run).FreezeHero(Guid.NewGuid())==null && freezes==1,
                "late fence overwrote hero or released before ASK");
        }
        Console.WriteLine($"PASS {row} full=1 frozen=1 gain=7 cells=5 weapon=1 duplicateGrant=2 savedBeforeResume=True");
    }

    // NET13 SAVES2. The guest has read SAVED, then the connection ends before the host's question for his hero (ASK) is there.
    // His game is closed at the title. The next one has only the disk to answer from, or he was told that nothing was saved.
    // Ask: the connection holds, but no question comes. The host sends SAVED before his own half is on his disk, and that
    // write can fail. The guest must not leave in the belief that the pair has this save.
    static void LostBeforeAsk(PairConfirmation q,string way)
    {
        bool disk=way=="Disk";
        Incoming(peer,delayed); delayed=null;
        SharedLootRun.Frame();
        Want(guestExits==0,"released before ASK");
        LobbySession.ClearStorageNotice();
        var pair=peer.Pair; var store=pair.Store;
        // Nobody else may touch this name: the record cannot be put in place.
        using var full=disk ? new FileStream(System.IO.Path.Combine(store.Root,"local-departure.json"),FileMode.Create,FileAccess.ReadWrite,FileShare.None) : null;
        if(way=="Ask")clockMs=5000; else Set(peer.Net,"_pairLink",null);
        SharedLootRun.Frame();
        Want(guestExits==1,"guest release count "+guestExits);
        Want(ToldToWait()==1,"the guest was not told that the host has yet to confirm the save, told "+said.Count);
        ((Task)AccessTools.Field(typeof(PairNativeIO),"departureWrite").GetValue(null)).Wait();
        using(MainThreadPump.EnterFrame()) MainThreadPump.ProcessNetworkFrame();
        var notice=TitleNotice();
        if(disk)
        {
            Want(notice!=null,"the guest believes that his part is saved, and it is on no disk");
            Console.WriteLine("PASS a hero that could not be stored is reported");
            return;
        }
        var root=new DirectoryInfo(store.Root).Parent.Parent.Parent.Parent.FullName;
        var players=pair.Players; var pin=Get<string>(store,"game");
        pair.Dispose();
        using var cold=new PairStore(root,players,pin);
        var hero=cold.Departure(q);
        Console.WriteLine($"OBSERVED {(way=="Ask" ? "no question" : "link lost")} after SAVED: warned={notice!=null} hero on disk={hero!=null}");
        Want(hero!=null && notice==null,"the guest was not told, and his part of the save is lost");
        Me(server);
        server.Pair.ConfirmPeer(server.Pair.Players.Peer,server.Pair.CoopId,9,123,q.Challenge,hero.Encode());
        server.Pair.Flush();
        var head=server.Pair.Store.Head;
        var fields=HeroRecord.Read(head.Files[players.Local.HeroFile],players.Local).Fields;
        Want(head.Manifest.ConfirmedDraft==captured && fields.Cells==5 && fields.Money==7 && fields.Inventory.Hxbit[0]==1,"the save has another hero");
        Want(cold.Departure(q with { LootCut=Guid.NewGuid() })==null && cold.Departure(q with { LootCut=null })==null,"the hero of one cut answers for another");
        Console.WriteLine("PASS the next game answers from the disk, HEAD has the hero of this cut");
    }

    static void RefusedExit()
    {
        Me(server);
        long before=server.Pair.Captures;
        LobbySession.ClearStorageNotice();
        LobbySession.PairReturnToTitle();
        Want(before==server.Pair.Captures && hostExits==0 &&
            AccessTools.Field(typeof(LobbySession),"_storageNotice").GetValue(null)!=null,"unsafe host EXIT accepted");
        Console.WriteLine($"PASS host refused without current departure capture count={before}");
    }

    public static void DepartAtTitle()
    {
        Me(peer);
        if(delayed!=null)Incoming(peer,delayed);
        SharedLootRun.Frame();
        Want(guestExits==1 && ToldToWait()==0,"did not release on saved + ASK");
        LobbySession.PairReturnToTitle();
        clockMs=6000;
        SharedLootRun.Frame();
        Want(guestExits==1,"double release");
        Me(server);
        LobbySession.PairReturnToTitle();
        Want(hostExits==1 && server.Pair.Captures==1,"host refused or wrote twice");
    }

    public static void DepartContinue()
    {
        server.Pair.Flush();
        var head=server.Pair.Store.Head;
        Want(head!=null && head.Manifest.ConfirmedDraft==captured && head.Hash==peer.Pair.Store.Head?.Hash &&
            PairStore.Playable(head,out var component) && component.Bank==7,"PAIR failed to publish exact cut");
        foreach(var seat in new[]{server,peer})
        {
            Me(seat);
            var pair=seat.Pair;
            pair.Reconcile(head.Hash);
            pair.AcceptPlay(head.Hash,pair.CoopId,true);
            pair.BeginContinue();
            game.data.money=-1;
            pair.RestoreLocal(123,9,(id,record)=>{
                var f=record.Fields;
                Want(f.Cells==5 && f.Money==7 && f.Inventory.Hxbit[0]==(seat==peer?1:0),"lost personal progress");
                game.data.money=0;
            },bank=>SharedLootRun.RestoreBank(pair,game,bank));
            Want(Money==7 && !pair.NeedsRestore,"restored bank != wallet");
            Console.WriteLine($"PASS Continue host={pair.Host} bank=wallet={Money} cells=5 equipment={(seat==peer?1:0)}");
        }
    }
}
