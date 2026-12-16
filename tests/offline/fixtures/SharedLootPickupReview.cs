// Pickup cases from the SL4 fix 5 engineering review. Keep their native order and transport entry points.
using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using dc;
using dc.en;
using dc.en.loot;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using System.IO;
using System.Security.Cryptography;
using HashlinkNET.Bytecode;
using dc.tool;
using dc.en.mob;
using File=System.IO.File;

public static partial class SharedLootFix1
{
    static void Evidence(string s) => Console.WriteLine("OBSERVED "+s);
    static string Tags(IEnumerable<string> lines) => string.Join(",",lines.Select(x=>x.Split('|')[0]));
    static Entity[] LootOnly() => Living().Where(x=>x is Gem or GoldOre or GenericCell or ItemDrop).ToArray();

    // Mirror both destroy sites in the pinned contact caller. Costs are measured separately.
    static (int Money,int Cells) Touch(Seat s, Entity actor)
    {
        return Contact(s,actor);
    }
    static void Produced(Seat seat,SliceKind kind,int amount,int x=4) {
        SeatOn(seat);
        OneMobRow(seat.Native,()=>{
            LootType type=kind switch {SliceKind.Cell=>Blank<LootType.GenericCell>(),SliceKind.Gem=>Blank<LootType.MoneyGem>(),_=>Blank<LootType.MoneyGold>()};
            Call(seat.Native,"Create",(Hook__Loot.orig_create)((_,_,_,_)=>{
                if(kind==SliceKind.Cell) {
                    var c=CellAt(x);PairNativeFixture.Set(c,1,"value");Init(seat.Native,c);
                    PairNativeFixture.Set(c,amount,"value");PairNativeFixture.Set(c,true,"disableStats");return c;
                }
                if(kind==SliceKind.Gem) {
                    var g=(Gem)HostDrop(kind);PairNativeFixture.Set(g,amount,"value");PairNativeFixture.Set(g,x,"cx");Init(seat.Native,g);return g;
                }
                var gold=GoldAt(x,amount);Init(seat.Native,gold);return gold;
            }),type,level,x,5);
        });
    }
    static LevelExitSync Door(Seat s) {
        SeatOn(s);
        Stub(typeof(LevelExitSync),"FindExitTargetByCoordinates",typeof(SharedLootFix1),nameof(FindNativeExit));
        Stub(typeof(LevelExitSync),"TriggerExitTransition",typeof(SharedLootFix1),nameof(Transition));
        var exit=Blank<LevelExitSync>();Set(exit,"_log",Serilog.Log.Logger);Set(exit,"_pairDoor",new PairDoorWindow());
        NativeFixtureExit();
        return exit;
    }
    static void ApplyExit(Seat s,LevelExitSync exit) =>
        AccessTools.Method(typeof(LevelExitSync),"ConsumeExitTransitionCommits").Invoke(exit,new object[]{s.Net,Blank<Hero>(),level});
    const string exitRecord="EXITCOMMIT|11|4|5|fixture|next";
    static (string Op,int[] A)[] rewardPrefix;
    static IEnumerable<HlObjField> NativeFields(HlTypeWithObj type) =>
        (type.Obj.Super?.Value is HlTypeWithObj p ? NativeFields(p) : Enumerable.Empty<HlObjField>()).Concat(type.Obj.Fields);

    public static void ReadCellPrefix(string file) {
        var bytes=File.ReadAllBytes(file);
        var hash=Convert.ToHexString(SHA256.HashData(bytes));
        Want(hash=="A37869A3C91443B50322B2CDF29595C9644AB8FC1280342F1F17C6F616A15534","wrong detached pin");
        var code=HlCode.FromBytes(bytes);
        var cellType=code.Types.OfType<HlTypeWithObj>().Single(t=>t.Name=="en.loot.GenericCell");
        var heroType=code.Types.OfType<HlTypeWithObj>().Single(t=>t.Name=="en.Hero");
        var fn=code.GetFunctionById(cellType.Obj.Protos.Single(p=>p.Name=="pickUp").FIndex);
        rewardPrefix=fn.Opcodes.Take(9).Select(op=>(op.Kind.ToString(),op.Parameters.ToArray())).ToArray();
        Want(string.Join(",",rewardPrefix.Select(p=>p.Op))=="Call2,NullCheck,GetThis,GetThis,Ref,CallMethod,GetThis,SafeCast,NullCheck","unexpected native prefix");
        var fields=NativeFields(cellType).ToArray();
        Want(fields[rewardPrefix[2].A[1]].Name=="value" && fields[rewardPrefix[3].A[1]].Name=="disableStats" && fields[rewardPrefix[6].A[1]].Name=="magnetedTo","unexpected native field");
        Want(heroType.Obj.Protos.Single(p=>p.PIndex==rewardPrefix[5].A[1]).Name=="addCells","unexpected native recipient");
        var baseFn=code.GetFunctionById(rewardPrefix[0].A[1]);
        Want(baseFn.Opcodes.Length==1 && baseFn.Opcodes[0].Kind.ToString()=="Ret","base Loot.pickUp has a side effect");
        Evidence($"pin {hash} GenericCell.pickUp function={fn.FunctionIndex} actual ops 0..8 -> hero.addCells then read magnetedTo, cast, null check");
    }

    static void RunPinnedPrefix(GenericCell cell,Hero hero) {
        object[] reg=new object[16];
        reg[0]=cell;reg[1]=hero;
        for(int i=0;i<rewardPrefix.Length;i++){
            var (op,a)=rewardPrefix[i];
            switch(op) {
                case "Call2": break; // pinned base function has only Ret
                case "NullCheck":
                    if(reg[a[0]]==null) {
                        if(i==8)missingMagnet++;
                        throw new NullReferenceException($"GenericCell.pickUp pinned NullCheck at op {i}");
                    }
                    break;
                case "GetThis":
                    reg[a[0]]=i switch {2=>(object)cell.value,3=>cell.disableStats,6=>cell.magnetedTo,_=>throw new InvalidDataException()};
                    break;
                case "Ref": reg[a[0]]=reg[a[1]];break;
                case "CallMethod":
                    Want(ReferenceEquals(reg[a[3]],hero),"native recipient register");
                    hero.cells+=(int)reg[a[4]];sixCells+=(int)reg[a[4]];deliveries++;break;
                case "SafeCast": reg[a[0]]=reg[a[1]] as Hero;break;
                default:throw new InvalidDataException(op);
            }
        }
        // The remainder includes FX and sound; native Entity.destroy is op 43.
        KillAt(peer,cell);
    }
    static int sixCells, deliveries, missingMagnet;
    static bool PinnedReward(GenericCell __instance,Hero __0)
    {
        Hook_GenericCell.orig_pickUp reward=RunPinnedPrefix;
        pairHooks["Hook_GenericCell.pickUp"].DynamicInvoke(reward,__instance,__0);
        return false;
    }

    static void Cell6(string name)
    {
        Props(typeof(Loot),"magnetedTo");
        Hooks.Patch(AccessTools.Method(typeof(GenericCell),"pickUp"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(PinnedReward)){priority=Priority.First+100});
        bool closed=name=="R6CellBornClosed";
        if(closed)CloseWire();
        Produced(peer,SliceKind.Cell,name.StartsWith("R6CellDivergent")?1:17);
        Produced(server,SliceKind.Cell,17);
        SeatOn(peer);
        var hero=RoleHero(peer);
        var local=LootOnly().OfType<GenericCell>().Single();
        PairNativeFixture.Set(local,hero,"magnetedTo"); PairNativeFixture.Set(hero,local.cx,"cx");PairNativeFixture.Set(hero,local.cy,"cy");
        local.pickUp(hero);KillAt(peer,local);
        bool survived=!local.destroyed;
        int first=sixCells;
        if(closed) {
            OpenWire();
            PumpGame();SeatOn(peer);
            for(int i=0;i<60;i++)SharedLootRun.Frame();
        } else {
            var sent=FrameLines(server);
            Want(sent.Length==1 && sent[0].StartsWith("LOOT_SPAWN|"),"host bundle missing");
            Deliver(peer,sent);
        }
        SeatOn(peer);
        var published=LootOnly().OfType<GenericCell>().SingleOrDefault();
        bool bound=published!=null && peer.Native.TryOccurrence(published,out _);
        if(name=="R6CellDivergentMagnet"){Want(published!=null && published!=local,"replacement required");PairNativeFixture.Set(published,hero,"magnetedTo");}
        Evidence($"{name} kept={survived} firstCredit={first} localAmount={local.value} beforeDoorBound={bound} sameActor={ReferenceEquals(local,published)} replacementMagnetMissing={published!=null&&published.magnetedTo==null} settled={peer.Channel.Settled} credits={sixCells}");
        var door=Door(peer);Ingress(peer,exitRecord);Want(peer.Net.RunOneReceive(false)==exitRecord,"exit intake");
        ApplyExit(peer,door);int atIntake=exitEffects;
        SharedLootRun.Frame();ApplyExit(peer,door);
        DeliverPickup(peer);ApplyExit(peer,door);
        string[] lines=FrameLines(peer);
        Evidence($"{name} contactCount=1 exitsAtIntake={atIntake} exitsAfterFrame={exitEffects} nativeAwards={deliveries} totalCells={sixCells} nullMagnetAtNativeCredit={missingMagnet} faulted={peer.Channel.Faulted} sent={Tags(lines)} living={LootOnly().Length}");
    }

    public static void FirstScopeMoney(){
        SeatOn(peer);
        for(int i=0;i<65;i++)SharedLootRun.Frame();
        Want(!CoopSyncFixes.TryReadLootEpoch(peer.Net,out _) && peer.Native.CaptureLevel==null,"pre-epoch client");
        void ChestGold(Seat side,int money){
            SeatOn(side);
            var chest=Blank<TreasureChest>();PairNativeFixture.Set(chest,7,"cx");PairNativeFixture.Set(chest,5,"cy");
            Call(side.Native,"ChestCooldown",(Hook_TreasureChest.orig_onCooldownEnd)((_,_,_)=>Init(side.Native,GoldAt(7,money))),chest,null,0);
        }
        ChestGold(peer,23);
        var local=LootOnly().OfType<GoldOre>().Single();
        var first=Touch(peer,local);
        SeatOn(server);SharedLootRun.Frame();ChestGold(server,29);
        SeatOn(peer);ClientCommitted();PumpGame();SeatOn(peer);
        var bound=LootOnly().OfType<GoldOre>().Single();
        Want(peer.Native.TryOccurrence(bound,out var id),"expected host replica");
        var last=Touch(peer,bound);
        Evidence($"first CSF gap 65 active-mod frames; native chest paid={first.Money} destroyed={local.destroyed} authoritative={bound.value} secondPaid={last.Money} total={last.Money+first.Money} expected={bound.value} oneHostId={id!=null}");
    }
    public static void HoldClientEpoch() {
        peer.Run=(SharedLootRun)live.GetValue(null);
        Want(peer.Run!=null && peer.Run!=server.Run,"missing independent client run");
    }
    static Entity ChestReward(Seat side, SliceKind kind, int amount,int slot) {
        SeatOn(side);
        var chest=Blank<TreasureChest>();
        PairNativeFixture.Set(chest,11,"cx");PairNativeFixture.Set(chest,6,"cy");PairNativeFixture.Set(chest,slot,"popIdx");
        Entity result=null;
        Call(side.Native,"ChestCooldown",(Hook_TreasureChest.orig_onCooldownEnd)((_,_,_)=>{
            if(kind==SliceKind.Gold)result=GoldAt(11+slot,amount);
            else if(kind==SliceKind.Gem){result=HostDrop(kind);PairNativeFixture.Set(result,amount,"value");}
            else {result=CellAt(11+slot);PairNativeFixture.Set(result,1,"value");}
            Init(side.Native,result);
            if(result is GenericCell){PairNativeFixture.Set(result,amount,"value");PairNativeFixture.Set(result,true,"disableStats");}
        }),chest,null,0);
        return result;
    }

    static int gorgerReceipt;
    public static bool PinnedEnemyCredit(Gem __instance,Entity __0){
        var gorger=(U28_VacuumCleaner)__0;
        gorger.moneyValue+=__instance.value;
        gorgerReceipt++;
        return false;
    }
    static void Gorger6(string reason){
        Props(typeof(U28_VacuumCleaner),"moneyValue");
        Hooks.Patch(AccessTools.Method(typeof(Gem),"pickUpByEntity"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(PinnedEnemyCredit)){priority=Priority.First+100});
        ChestReward(server,SliceKind.Gem,47,0);ChestReward(server,SliceKind.Gem,47,1);
        PumpGame();SeatOn(peer);var gs=LootOnly().OfType<Gem>().ToArray();Want(gs.Length==2,"two published gems");
        Want(peer.Native.TryOccurrence(gs[0],out var firstOccurrence),"bound enemy gem");
        if(reason=="reset"){
            CsfCall("CloseClientWireForReset");SharedLootRun.Frame();
            SeatOn(server);foreach(var g in LootOnly().OfType<Gem>())KillAt(server,g);
        }else if(reason=="exit"){
            var door=Door(peer);Ingress(peer,exitRecord);Want(peer.Net.RunOneReceive(false)==exitRecord,"door commit");ApplyExit(peer,door);
        }else if(reason=="off"){
            SeatOn(server);for(int i=0;i<257;i++)Init(server.Native,GoldAt(5,1));
            Deliver(peer,FrameLines(server).Where(l=>l.StartsWith("LOOT_OFF|")));
        }
        SeatOn(peer);var gorger=Blank<U28_VacuumCleaner>();PairNativeFixture.Set(gorger,level,"_level");
        gorger.moneyValue=10;gs[0].pickUpByEntity(gorger);KillAt(peer,gs[0]);
        var control=Touch(peer,gs[1]);
        Evidence($"collector={reason} cacheBefore=10 after={gorger.moneyValue} gem={gs[0].value} enemyNativeCalls={gorgerReceipt} enemyActorGone={gs[0].destroyed} matchedHero={control.Money} hostIdLive={server.Channel.Ledger.TryGet(firstOccurrence,out _)} modeEnabled={peer.Native.Enabled} settled={peer.Channel.Settled} exit={exitEffects}");
    }
    public static bool DisconnectUiText(string __0, ref string __result) { __result=__0; return false; }
    public static bool DisconnectNoUi() => false;

    static void HostLinkLoss6(bool completeNotification=false) {
        var pickedGold=ChestReward(server,SliceKind.Gold,37,0);
        var pickedGem=ChestReward(server,SliceKind.Gem,43,1);
        var left=ChestReward(server,SliceKind.Gold,19,2);
        var cell=(GenericCell)ChestReward(server,SliceKind.Cell,23,3);
        PumpGame();SeatOn(server);
        Want(server.Native.TryOccurrence(pickedGold,out var a) && a!=null,"missing gold");
        Want(server.Native.TryOccurrence(pickedGem,out var b) && b!=null,"missing gem");
        Want(server.Native.TryOccurrence(left,out var k) && k!=null,"missing control");
        Want(server.Native.TryOccurrence(cell,out var cellId) && cellId!=null,"missing shared cell");
        server.Net.RetirePair(socketPeer);
        Want(server.Net.LootLink==null,"physical PAIR still admitted");
        if(completeNotification) {
            // The host's production notification still performs its PAIR, ready-state and lobby work.
            // Only localization and visible UI are replaced on this offline process.
            Stub(typeof(LobbySession),"FormatLocalized",typeof(SharedLootFix1),nameof(DisconnectUiText));
            Stub(typeof(LobbySession),"Localize",typeof(SharedLootFix1),nameof(DisconnectUiText));
            Stub(typeof(LobbySession),"GetTitleScreen",typeof(SharedLootFix1),nameof(DisconnectNoUi));
            Stub(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI),"PushSystemMessage",typeof(SharedLootFix1),nameof(DisconnectNoUi));
            LobbySession.NotifyRemoteDisconnected(NetRole.Host);
        }
        SharedLootRun.Frame();
        bool csf=CoopSyncFixes.TryReadLootEpoch(server.Net,out _);
        var cellPickup=Touch(server,cell);
        var coin=Touch(server,pickedGold);var gem=Touch(server,pickedGem);
        for(int i=0;i<60;i++)SharedLootRun.Frame();
        bool cellInLedger=server.Channel.Ledger.TryGet(cellId,out _);
        Evidence($"SL-K6 hostNotificationCompleted={completeNotification} credited={cellPickup.Cells}/23 destroyed={cell.destroyed} ledgerAfter={cellInLedger}");
        Want(cellPickup.Cells==23 && cell.destroyed && !cellInLedger,"disconnected host must keep the 23 cells it touches");
        Evidence($"host sameFloor={server.Level==level} csfStillValid={csf} netLost={server.Net.CurrentPairLink==null} acceptedExit={exitEffects} stickyFault={server.Channel.Faulted} pickedGold={coin.Money} pickedGem={gem.Money} destroyed={pickedGold.destroyed},{pickedGem.destroyed} ledgerAfter={server.Channel.Ledger.TryGet(a,out _)},{server.Channel.Ledger.TryGet(b,out _)} untouched19Live={!left.destroyed && server.Channel.Ledger.TryGet(k,out _)} hostNotificationCompleted={completeNotification}");
    }

    public static void RunPickupReview(string name)
    {
        SetPickerVm();
        if(name=="R6FirstScope"){FirstScopeMoney();return;}
        PumpGame();
        if(name=="R6CellDivergent")Cell6(name);
        else if(name=="R6HostLinkLoss" || name=="R6HostNotification")HostLinkLoss6(name=="R6HostNotification");
        else if(name.StartsWith("R6Gorger",StringComparison.Ordinal))Gorger6(name.Substring(8).ToLowerInvariant());
        else throw new ArgumentOutOfRangeException(nameof(name));
    }
}
