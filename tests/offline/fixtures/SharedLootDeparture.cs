using System;
using System.Linq;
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
        Stub(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI),"PushSystemMessage",
            typeof(PairNativeFixture),nameof(PairNativeFixture.Skip));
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
        if(row is not ("TxDepart" or "TxDepartAsk" or "TxDepartStale"))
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
        Want(guestExits==1,"did not release on saved + ASK");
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
