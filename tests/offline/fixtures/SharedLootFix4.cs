using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.hl.types;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using Level=dc.pr.Level;
using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

public static partial class SharedLootFix1
{
    // Two physical PCs have separate game statics. Each instance below holds
    // only objects created by the menu, RUNCOMMIT and native level callbacks.
    sealed class Seat(NetNode net,PairSession pair)
    {
        internal readonly NetNode Net=net;
        internal PairSession Pair=pair;
        internal Level Level=Blank<Level>();
        internal ArrayObj Floor=Blank<ArrayObj>();
        internal ArrayObj Rooms; // Game.subLevels: every room of the current floor
        internal readonly Dictionary<string,Delegate> Hooks=new();
        internal SharedLootRun Run;
        internal Hero Player;
        internal NativeLoot Native => Get<NativeLoot>(Run,"native");
        internal LootChannel Channel => Get<LootChannel>(Run,"channel");
        internal NetNode.PairLink Link => Net.LootLink;
    }

    static readonly FieldInfo live=AccessTools.Field(typeof(SharedLootRun),"current");
    static readonly Dictionary<string,Delegate> pairHooks=new();
    static Seat server, peer, activeSeat;
    static object socketPeer, join, header;
    static DeadCellsMultiplayerMod.PortableCore.RunLaunchDescriptor hostDescriptor;
    static CsfLootEpoch ticket;
    static Func<bool,string[]> readWire;
    static MethodInfo CsfMethod(string name)=>AccessTools.Method(typeof(CoopSyncFixes),name);
    static object CsfCall(string name,params object[] args)=>CsfMethod(name).Invoke(null,args);

    static Action<Seat> switchNativeSeat;
    static void SeatOn(Seat seat)
    {
        if (separateWallets != null && activeSeat != null && activeSeat != seat)
        {
            separateWallets[activeSeat] = game.data.money;
            game.data.money = separateWallets[seat];
        }
        if (activeSeat != seat) switchNativeSeat?.Invoke(seat);
        activeSeat=seat;
        if(seat.Player!=null)PairNativeFixture.Set(game,seat.Player,"hero");
        live.SetValue(null,seat.Run);
        AccessTools.Field(typeof(PairMode),"current").SetValue(null,seat.Pair);
        AccessTools.Field(typeof(LobbySession),"<NetRef>k__BackingField").SetValue(null,seat.Net);
        ModEntry._net=seat.Net;
        level=seat.Level;floor=seat.Floor;
        PairNativeFixture.Set(level,floor,"entities");
        if(level.map==null)SetRestoredMap(level);
        else PairNativeFixture.Set(game,level,"curLevel");
        AccessTools.Field(typeof(MS),"currentLevel").SetValue(null,level);
    }
    static Dictionary<Seat,int> separateWallets;
    static Hero RoleHero(Seat seat)
    {
        SeatOn(seat);
        if(seat.Player==null){seat.Player=Blank<Hero>();PairNativeFixture.Set(seat.Player,seat.Level,"_level");}
        PairNativeFixture.Set(game,seat.Player,"hero");
        return seat.Player;
    }

    static void SetPickerVm()
    {
        Props(typeof(Hero),"cells goldCombo");Props(typeof(GameData),"money");
        Stub(typeof(GenericCell),"pickUp",typeof(SharedLootFix1),nameof(RoleCell));
        Stub(typeof(GoldOre),"pickUp",typeof(SharedLootFix1),nameof(RoleGold));
        Stub(typeof(Gem),"pickUp",typeof(SharedLootFix1),nameof(RoleGem));
    }
    public static bool RoleCell(GenericCell __instance,Hero __0)
    {
        PairNativeDrops.PickUpCell((c,h)=>{h.cells+=c.value;KillAt(activeSeat,c);},__instance,__0);return false;
    }
    public static bool RoleGold(GoldOre __instance,Hero __0)
    {
        Hook_GoldOre.orig_pickUp reward=(g,h)=>{if(g.fromCombo)h.goldCombo+=g.value;else game.data.money+=g.value;};
        pairHooks["Hook_GoldOre.pickUp"].DynamicInvoke(reward,__instance,__0);return false;
    }
    public static bool RoleGem(Gem __instance,Hero __0)
    {
        Hook_Gem.orig_pickUp reward=(g,h)=>{if(g.fromCombo)h.goldCombo+=g.value;else game.data.money+=g.value;};
        if(activeSeat.Hooks.TryGetValue("Hook_Gem.pickUp",out var handler))handler.DynamicInvoke(reward,__instance,__0);
        else reward(__instance,__0);
        return false;
    }
    static void DeliverPickup(Seat side)
    {
        for(int i=0;i<8;i++){Deliver(peer,FrameLines(server));Deliver(server,FrameLines(peer));}
        SeatOn(side);
    }

    public static bool RecordPlayHook(MethodBase __originalMethod,Delegate __0)
    {
        var target=activeSeat?.Hooks??pairHooks;
        string key=__originalMethod.DeclaringType.Name+"."+__originalMethod.Name.Substring(__originalMethod.Name.IndexOf('_')+1);
        if (__originalMethod.Name.StartsWith("add_")) target[key]=__0; else target.Remove(key);
        return false;
    }

    public static void GameBoot()
    {
        Fixtures(false);
        Stub(typeof(LobbySession),"GetTitleScreen",typeof(SharedLootFix1),nameof(TitleScreen));
        // M2 BETA1 B1: m2-int8's PairNativeDrops.Took also removes a taken PAIR actor from the native Level.savedEntities;
        // the managed property stays null here (no checkpoint image), as these cases had before that change.
        Props(typeof(Level),"newLoots map boss savedEntities");
        Props(typeof(dc.level.LevelMap),"id seed rooms wid hei initDone");
        Props(typeof(TreasureChest),"popIdx");
        Hooks.Patch(typeof(GenericCell).GetConstructors().Single(c=>c.GetParameters().Length==6),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(ReplicaCell)));
        Hooks.Patch(typeof(GoldOre).GetConstructors().Single(c=>c.GetParameters().Length==5),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(GoldOnFloor)){priority=Priority.First});
        Hooks.Patch(typeof(Loot).GetConstructors().Single(c=>c.GetParameters().Length==3),prefix:new HarmonyMethod(typeof(PairNativeFixture),nameof(PairNativeFixture.Skip)));
        Stub(typeof(Loot),"destroy",typeof(SharedLootFix1),nameof(Destroy));
        Stub(typeof(MS),"IsSyncMob",typeof(SharedLootFix1),nameof(IsFixtureMob));
        Stub(typeof(MS),"TryGetMobSyncId",typeof(SharedLootFix1),nameof(IdentifyMob));
        ConfigureDropActors();
        foreach(var type in new[]{typeof(Hook_GoldOre),typeof(Hook_Gem),typeof(Hook_GenericCell),typeof(Hook_Entity),typeof(Hook_ItemDrop)})
            foreach(var method in type.GetMethods().Where(m=>m.Name is "add_pickUp" or "remove_pickUp" or "add_destroy" or "remove_destroy" or "add_init" or "remove_init"))
                Hooks.Patch(method,prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(RecordPlayHook)));
        PairNativeDrops.Install();
        var diff=typeof(TwinCells.Difficulty.CoopDifficultyHooks);
        Hooks.Unpatch(AccessTools.Method(diff,"BeginHostRun"),HarmonyPatchType.Prefix,"twincells.offline.difficulty-launch");
        Hooks.Unpatch(AccessTools.Method(diff,"BeginClientRun"),HarmonyPatchType.Prefix,"twincells.offline.difficulty-launch");
    }

    public static bool TitleScreen(ref dc.pr.TitleScreen __result){__result=Blank<dc.pr.TitleScreen>();return false;}
    public static void QueuePairLaunch(string id,bool resume)
    {
        Want(server.Pair.CoopId==id,"launch callback pair world");
        AccessTools.Method(typeof(NetNode),"OnPairMain").Invoke(server.Net,
            new object[]{server.Net.CurrentPairLink,(Action)(()=>Want(LobbySession.LaunchPair(resume),"PAIR menu launch refused"))});
    }

    public static void ArmHost(NetNode net,object pair) { server=new(net,(PairSession)pair); SeatOn(server); }
    public static void WireIdentity(NetNode host,NetNode client,object physical)
    {
        socketPeer=physical;
        object[] stamped={host,physical,"ID|2\n",-1};CsfCall("StampConnectionId",stamped);
        peerId=(string)stamped[2];
        object[] received={client,peerId.TrimEnd(),false,null};CsfCall("ReadConnectionId",received);
    }
    public static void HostCommitted(NetNode net,object physical,bool registryBeforeContinue=false)
    {
        hostDescriptor=RunLaunchCoordinator.GetCurrentHostDescriptor();
        server.Run=(SharedLootRun)live.GetValue(null);
        Want(server.Run!=null,"real host run did not start");
        AccessTools.Field(typeof(MS),"s_levelIdentityToken").SetValue(null,23);
        AccessTools.Field(typeof(MS),"nextRuntimeSyncId").SetValue(null,42);
        if(registryBeforeContinue)
        {
            var descriptor=AccessTools.Field(typeof(RunLaunchCoordinator),"_hostDescriptor");
            descriptor.SetValue(null,null);
            try{CsfCall("PublishHostWireEpoch");}
            finally{descriptor.SetValue(null,hostDescriptor);}
            Want(!CoopSyncFixes.TryReadLootEpoch(net,out _),"pre-descriptor registry opened the cut");
            AccessTools.Field(typeof(MS),"nextRuntimeSyncId").SetValue(null,84);
            var identity=AccessTools.Field(typeof(MS),"s_levelIdentityToken");
            identity.SetValue(null,24);
            CsfCall("ContinueWireWorld",net);
            Want(!CoopSyncFixes.TryReadLootEpoch(net,out _),"deferred registry crossed floor identity");
            identity.SetValue(null,23);
            CsfCall("ContinueWireWorld",net);
            Want(CoopSyncFixes.TryReadLootEpoch(net,out var continued) && continued.Floor==42,"cold Continue lost the registry allocation floor");
            CsfCall("ContinueWireWorld",net);
            Want(CoopSyncFixes.TryReadLootEpoch(net,out var replay) && replay==continued,"second ready replaced the committed epoch");
            Console.WriteLine("B11 cold registry before descriptor: stale generation rejected, floor=42 after allocator=84, duplicate ready preserved the epoch");
        }
        else CsfCall("PublishHostWireEpoch");
        Want(CoopSyncFixes.TryReadLootEpoch(net,out ticket),"no host epoch after rebuild");
        var kind=AccessTools.Inner(typeof(CoopSyncFixes),"WorldHeader");
        header=Activator.CreateInstance(kind,true);
        Set(header,"Epoch",ticket.Epoch);Set(header,"Generation",ticket.Generation);Set(header,"Level",ticket.Level);Set(header,"Seed",ticket.Seed);
        Want((bool)CsfCall("FillWireWorldHeader",net,header),"host manifest header");
        live.SetValue(null,null);
    }
    static string peerId;
    public static void ArmClient(NetNode net,object pair) {
        // New-Client uses a constructor-free socket stand-in. Supply the constructor's lock.
        Set(net,"_hostCacheSync",new object());
        peer=new(net,(PairSession)pair); SeatOn(peer);
    }
    public static void ClientCommitted()
    {
        peer.Run=(SharedLootRun)live.GetValue(null);
        Want(peer.Run!=null&&peer.Run!=server.Run,"real client run did not start");
        join=Activator.CreateInstance(AccessTools.Inner(typeof(CoopSyncFixes),"WorldJoin"),true);
        Set(join,"Header",header);
        OpenWire();
    }

    // This two-seat harness starts after the frozen transfer. Pair and loot
    // state remain real. Stand in only for the already received ticket index.
    static long wireTransfer;
    static string IndexedPrefix => $"MOBEPOCH|{wireTransfer:x16}|";
    static void OpenWire()
    {
        Set(header,"TransferId",++wireTransfer);
        CsfCall("AdoptWireManifest",peer.Net,join);
        Want(CoopSyncFixes.TryGetClientTicket(peer.Net,out var adopted,out _),"missing adopted ticket");
        Set(adopted,"Index",(ulong)wireTransfer);Set(adopted,"Transfer",wireTransfer);Set(adopted,"Restart",peer.Net.LootRestartGeneration);
        Set(adopted,"Admission",peer.Net.WireAdmission);
        Want((bool)CsfCall("OpenClientWire",peer.Net,join)&&CoopSyncFixes.TryReadLootEpoch(peer.Net,out var epoch)&&epoch==ticket,"client epoch");
    }
    static void CloseWire() {SeatOn(peer);CsfCall("CloseClientWireForReset");SharedLootRun.Frame();Want(!peer.Native.Enabled,"client CSF still open");}
    static void Ingress(Seat to,string record)
    {
        SeatOn(to);
        var dispatch=AccessTools.Method(typeof(NetNode),"DispatchTransportLine").CreateDelegate<Func<string,int?,object,ValueTask>>(to.Net);
        dispatch(record,to==server?2:1,to==server?socketPeer:null).GetAwaiter().GetResult();
    }
    static string[] FrameLines(Seat from)
    {
        SeatOn(from);SharedLootRun.Frame();
        return readWire(from==server).Where(l=>l.StartsWith("LOOT_",StringComparison.Ordinal)).ToArray();
    }
    static void Deliver(Seat to,IEnumerable<string> lines)
    {
        foreach(var line in lines){Ingress(to,line);Want(to.Net.RunOneReceive(false)==line,"framed FIFO "+line.Split('|')[0]);}
    }
    static void PumpGame()
    {
        for(int i=0;i<4000;i++)
        {
            Deliver(peer,FrameLines(server));Deliver(server,FrameLines(peer));
            if(server.Channel.Settled&&peer.Channel.Settled&&server.Channel.IdleSender&&peer.Channel.IdleSender)return;
        }
        string Status(Seat s) => $"end={Get<string>(s.Run,"ending")} fault={s.Channel.Faulted} enabled={s.Native.Enabled} settled={s.Channel.Settled} ack={Get<bool>(s.Channel,"awaitingWallet")} scope={s.Channel.Scope}";
        throw new Exception($"two actual channels did not settle host {Status(server)} client {Status(peer)}");
    }
    // Historical PowerShell drivers enumerate their output. An empty socket poll arrives as null.
    public static void WireReader(Func<bool,string[]> reader) => readWire = hostSide => reader(hostSide) ?? Array.Empty<string>();

    static void KillAt(Seat side,Entity actor)
    {
        Hook_Entity.orig_destroy original=e=>e.destroy();
        if(side.Hooks.TryGetValue("Hook_Entity.destroy",out var handler))handler.DynamicInvoke(original,actor);else original(actor);
    }
    static (int Money,int Cells) Contact(Seat side,Entity actor)
    {
        var hero=RoleHero(side);
        int money=game.data.money,cells=hero.cells;
        if(actor is GenericCell cell){cell.magnetedTo=hero;cell.pickUp(hero);}
        else if(actor is Gem gem)gem.pickUp(hero);
        else ((GoldOre)actor).pickUp(hero);
        KillAt(side,actor); // Loot.pickUpdate op1278, including after a veto.
        if(side.Native.TryOccurrence(actor,out _) && side.Channel.Settled && side.Net.LootLink!=null) DeliverPickup(side);
        return(game.data.money-money,hero.cells-cells);
    }
    static void Roll(Seat side,SliceKind kind)
    {
        SeatOn(side);OneMobRow(side.Native,()=>{
            if(kind==SliceKind.Cell){Init(side.Native,CellAt(4));return;}
            LootType type=kind==SliceKind.Gem?Blank<LootType.MoneyGem>():Blank<LootType.MoneyGold>();
            Call(side.Native,"Create",(Hook__Loot.orig_create)((_,_,_,_)=>{
                if(kind==SliceKind.Gem){var gem=(Gem)HostDrop(kind);PairNativeFixture.Set(gem,11,"value");Init(side.Native,gem);return gem;}
                var gold=GoldAt(4,11);Init(side.Native,gold);return gold;
            }),type,level,4,5);
        });
    }
    static void Result(bool ok,string detail){Console.WriteLine("OBSERVED "+detail);Want(ok,detail);}
    public static void PlayCase(string row,int generation,string path)
    {
        if(row=="Cold"){ColdGame(generation,path);return;}
        SetPickerVm();
        PumpGame();
        if(row=="Publication"){PublicationBudget();return;}
        if(row is "EarlyCell" or "ClosedCell" or "Divergent" or "Money"){
            var kind=row=="Money"?SliceKind.Gold:SliceKind.Cell;
            if(row=="Money")CloseWire();
            if(row!="ClosedCell")Roll(peer,row=="Divergent"?SliceKind.Gem:kind);
            Roll(server,kind);
            if(row=="ClosedCell"){PumpGame();CloseWire();}
            var picker=RoleHero(peer);int initialMoney=game.data.money,initialCells=picker.cells;
            var before=Contact(peer,Living().Single());
            if(row is "Money" or "ClosedCell")OpenWire();
            PumpGame();SeatOn(peer);
            foreach(var e in Living())Contact(peer,e);
            DeliverPickup(peer);
            int money=game.data.money-initialMoney,cells=picker.cells-initialCells;
            Result(money==(row=="Money"?11:0)&&cells==(row=="Money"?0:17)&&before==(0,0),$"{row} initial={before} totalMoney={money} totalCells={cells}");
        }else if(row=="Retired"){
            SeatOn(server);
            for(int i=1;i<=7;i++)Init(server.Native,GoldAt(i,i));
            var last=GoldAt(10,33);Init(server.Native,last);KillAt(server,last);
            var first=FrameLines(server);Deliver(peer,first);SeatOn(peer);
            int money=Living().OfType<GoldOre>().Where(g=>g.value==33).Sum(g=>Contact(peer,g).Money);
            var next=FrameLines(server);Deliver(peer,next);SeatOn(peer);
            Result(money==0&&Living().Length==7,$"first={string.Join(",",first.Select(s=>s.Split('|')[0]))} second={string.Join(",",next.Select(s=>s.Split('|')[0]))} money33={money} survivors={Living().Length}");
        }else if(row=="Drift"){
            Roll(server,SliceKind.Gold);PumpGame();CloseWire();var g=Living().Single();
            PairNativeFixture.Set(g,12,"cx");PairNativeFixture.Set(g,7,"cy");OpenWire();PumpGame();SeatOn(peer);
            Result(g.cx==4&&g.cy==5&&peer.Native.TryOccurrence(g,out _),$"stationary host=(4,5) client=({g.cx},{g.cy})");
        }else if(row=="Late"){
            CloseWire();Roll(server,SliceKind.Gold);KillAt(server,Living().Single());SeatOn(peer);OpenWire();PumpGame();
            Roll(peer,SliceKind.Gold);
            for(int i=0;i<180;i++)SharedLootRun.Frame();
            Result(Living().Length==0,$"late delayed callback after agreed empty END actorsAt180={Living().Length}");
        }else if(row is "HostPending" or "HostFinal"){
            SeatOn(server);var cell=CellAt(4);Init(server.Native,cell);
            if(row=="HostFinal")PumpGame();
            SeatOn(server);for(int i=0;i<257;i++)Init(server.Native,GoldAt(4,1));
            for(int i=0;i<60;i++)SharedLootRun.Frame();
            bool alive=!cell.destroyed;var a=alive?Contact(server,cell).Cells:0;var b=Contact(server,CellAt(9)).Cells;
            Result(a==17&&b==17&&server.Native.Hooks.Count==0,$"{row} alive={alive} oldCells={a} newCells={b} hooks={server.Native.Hooks.Count}");
        }else OtherGame(row);
    }
}
