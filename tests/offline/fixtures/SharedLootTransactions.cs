using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using HarmonyLib;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using dc;
using dc.en;
using dc.en.loot;
using dc.en.inter;
using dc.hl.types;
using dc.tool;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using HaxeProxy.Runtime;
using Serializable = Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public static partial class SharedLootFix1
{
    // A recorder on the real grant/COMMIT boundary. Both seats run in this
    // process so a stray partner or duplicate confirmation is directly visible.
    sealed class CreditTrace : ILocalPickupObserver
    {
        internal int Grants, Awards, Credits;
        internal Seat GrantedTo, PaidTo;
        internal LootRecord Grant;
        public void Granted(Entity actor,Hero hero,in LootRecord grant)
        {
            Grants++;GrantedTo=activeSeat;Grant=grant;
        }
        public void Confirmed(in LootRecord commit)
        {
            Want(commit.Op==LootOp.Commit && commit.Id==Grant.Id && commit.Request==Grant.Request &&
                commit.Lease==Grant.Lease && hostCalls+clientCalls==1,"confirmation must match the completed native pickup");
            PaidTo=activeSeat;Awards++;Credits+=commit.Cells;
        }
        public void Released(string id) { }
    }

    static int hostCalls,clientCalls,partners;
    static bool receivedFlag;
    static long clockMs;

    static string[] Outbound(Seat seat) { Me(seat); return FrameLines(seat); }
    static void Incoming(Seat seat,params string[] lines) { Me(seat); Deliver(seat,lines); }
    static void WireTurn()
    {
        Incoming(peer,Outbound(server)); Incoming(server,Outbound(peer));
    }

    public static bool GrantedCell(GenericCell __instance,Hero __0)
    {
        Hook_GenericCell.orig_pickUp orig=(cell,hero)=>{
            Want(cell.magnetedTo==hero,"pinned cell magnet");
            if(activeSeat==server)hostCalls++;else clientCalls++;
            hero.cells+=cell.value;
            KillAt(activeSeat,cell);
        };
        ((Hook_GenericCell.hook_pickUp)pairHooks["Hook_GenericCell.pickUp"])(orig,__instance,__0);
        return false;
    }
    public static bool PartnerAward(Hero __instance,int __0,ref bool __1)
    {
        partners++;
        receivedFlag=__1;
        __instance.cells+=__0;
        return false;
    }
    public static bool GrantedCoin(GoldOre __instance,Hero __0)
    {
        Hook_GoldOre.orig_pickUp orig=(g,h)=>{
            if(activeSeat==server)hostCalls++;else clientCalls++;
            if(g.fromCombo) h.goldCombo+=g.value; else NativeAdd(h,g.value);
        };
        ((Hook_GoldOre.hook_pickUp)pairHooks["Hook_GoldOre.pickUp"])(orig,__instance,__0);
        return false;
    }
    public static bool GrantedGem(Gem __instance,Hero __0)
    {
        Hook_Gem.orig_pickUp orig=(g,h)=>{
            if(activeSeat==server)hostCalls++;else clientCalls++;
            if(g.fromCombo)h.goldCombo+=g.value;else NativeAdd(h,g.value);
        };
        activeSeat.Hooks["Hook_Gem.pickUp"].DynamicInvoke(orig,__instance,__0);
        return false;
    }
    public static void TransactionBoot()
    {
        fullProtocol = true;
        foreach(var type in new[]{typeof(dc.ui.Hook_ReplaceItem),typeof(dc.ui.Hook_ReplaceSingleItem),typeof(dc.ui.Hook_ReplaceItemWithDual),typeof(Hook_Hero)}){
            var name=type==typeof(Hook_Hero)?"onItemRecycling":"onValidate";
            foreach(var op in new[]{"add_","remove_"})
                Hooks.Patch(type.GetMethod(op+name),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(RecordPlayHook)));
        }
        foreach(var (type,name) in new[]{(typeof(Hook_BreakableProp),"onDie"),(typeof(Hook_GoldNugget),"onDie"),
            (typeof(Hook_PileOfGold),"drop"),(typeof(Hook_PiggyBank),"drop"),(typeof(Hook_VaniaTorch),"onDamage"),
            (typeof(Hook_ItemAltar),"onActivate"),(typeof(Hook_LegendaryAltar),"onActivate"),(typeof(Hook_TimedItem),"onActivate"),
            (typeof(Hook_CursedChest),"onCooldownEnd"),(typeof(Hook_BossRushChest),"onCooldownEnd"),(typeof(Hook_HiddenBlock),"onDie"),
            (typeof(Hook_HiddenGroundBlock),"onDie"),(typeof(Hook_CellShrine),"fixedUpdate")})
            foreach(var op in new[]{"add_","remove_"})
                Hooks.Patch(type.GetMethod(op+name),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(RecordPlayHook)));
        foreach (var name in new[]{"addMoney","substractMoney"})
            foreach (var op in new[]{"add_","remove_"})
                Hooks.Patch(typeof(Hook_Hero).GetMethod(op+name),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(RecordPlayHook)));
    }

    // Only time is synthetic. Both seats use the mode installed by the lobby.
    static void SetClock(Seat seat)
    {
        SeatOn(seat);
        var tx=Get<object>(seat.Run,"candidate");
        Want(tx!=null && seat.Channel.RequireWalletAck,"production gateway not installed");
        Set(tx,"<milliseconds>P",(Func<long>)(()=>clockMs));
    }

    // The title translator is a VM service, absent from the offline loader.
    public static bool CancellationText(string __0,ref string __result) { __result=__0; return false; }
    public static void BeforeCancel(bool host)
    {
        if (!host) Stub(typeof(LobbySession),"Localize",typeof(SharedLootFix1),nameof(CancellationText));
        BeforeAbort(host,false);
    }

    public static void BeforeAbort(bool host,bool titleFirst)
    {
        var seat=host?server:peer;
        SeatOn(seat);
        Want(!LobbySession.IsInActualRun() && SharedLootRun.Gate==seat.Run && seat.Native.Hooks.Count==14,
            "armed before hero");
        if(titleFirst) LobbySession.PairReturnToTitle();
    }

    public static void AfterAbort(bool host,bool titleFirst)
    {
        var seat=host?server:peer;
        Want(SharedLootRun.Gate==null && seat.Native.Hooks.Count==14 && !seat.Native.Enabled,"reader retirement");
        if(!titleFirst) LobbySession.PairReturnToTitle();
        SharedLootRun.End("title");
        SharedLootRun.End("title");
        var extra=Get<LootSubscriptions>(seat.Run,"ChoiceHooks");
        Want(extra.Count==19,"nested choice removal");
        SharedLootRun.Frame();
        Want(seat.Native.Hooks.Count==0 && extra.Count==0 && live.GetValue(null)==null,"deferred unsubscribe");
        for(int i=1;i<60;i++) SharedLootRun.Frame();
        Want(seat.Hooks.Count==0 && SharedLootRun.Gate==null,"post-run subscription");
        Console.WriteLine($"PASS pre-hero host={host} titleFirst={titleFirst} RetirePair + PairReturnToTitle 33 -> 0 frame1 and frame60");
    }

    public static void AfterCancel(bool host)
    {
        var seat=host?server:peer;
        Want(Get<string>(seat.Run,"ending")=="cancelled-launch" && SharedLootRun.Gate==null &&
            seat.Native.Hooks.Count==14 && !seat.Native.Enabled,"accepted cancel");
        SharedLootRun.Frame();
        Want(seat.Hooks.Count==0 && live.GetValue(null)==null,"cancel leaked hooks");
        Console.WriteLine($"PASS pre-hero RUNCANCEL host={host}, closed before frame, released on first frame");
    }

    sealed record SavedFloorDrop(int Uid,int Perma,bool Fresh,int X,int Y,string Item);
    static int retries;
    static bool RetrySaveEdge(dc.User __0,bool __1)
    {
        var pair=server.Pair;
        Want(!__1,"lost full save");
        Want(SharedLootRun.RequestSave(pair,__1,out var bank,out var proof),"full data recapture");
        Want(SharedLootRun.CheckCapture(proof),"unsettled cut");
        var map=level.map.id.ToString();
        var world=Living().OfType<ItemDrop>().Select(d=>new SavedFloorDrop(
            d.__uid,d.item.permanentId,d.isNew,d.cx,d.cy,LootEquipment.Pack(d.item))).ToArray();
        pair.Save(JsonSerializer.SerializeToUtf8Bytes(world),new(map,123,9,0,false,DateTimeOffset.UnixEpoch.ToString("O"),2,1)
            {LootOrigins=SharedLootRun.SaveOrigins(map)},
            SavedHero(pair.Players.Local),loot:bank,proof:proof);
        retries++;
        return false;
    }

    static bool CaptureStandIn(PlayerId __0,ref HeroRecord __result)
    {
        __result=SavedHero(__0);
        return false;
    }

    static dc.User SaveStandIns()
    {
        Props(typeof(dc.User),"mainGame mainGameData");
        Props(typeof(GameData),"gameSeed curRunId");
        var user=Blank<dc.User>();
        PairNativeFixture.Set(game,user,"user");
        PairNativeFixture.Set(user,game,"mainGame");
        Me(peer);
        PairNativeFixture.Set(game.data,123,"gameSeed");
        PairNativeFixture.Set(game.data,9,"curRunId");
        Me(server);
        Stub(typeof(SharedLootRun),"RetrySave",typeof(SharedLootFix1),nameof(RetrySaveEdge));
        Stub(typeof(NativeHero),"Capture",typeof(SharedLootFix1),nameof(CaptureStandIn));
        return user;
    }

    static void SaveCut()
    {
        var user=SaveStandIns();
        var pair=server.Pair;
        Set(server.Net,"_restartPending",1);
        PairNativeIO.Save((u,d)=>throw new Exception("synchronous data save"),user,true);
        PairNativeIO.Save((u,d)=>throw new Exception("synchronous full save"),user,false);
        Want(Get<bool>(server.Run,"fullSave") && retries==0,"busy host did not coalesce");
        Set(server.Net,"_restartPending",0);
        server.Channel.ObserveMoney(70);
        for(int n=0;n<64 && retries==0;n++) WireTurn();
        for(int n=0;n<5;n++) WireTurn();
        Want(retries==1 && !Get<bool>(server.Run,"saveRequested"),"one fresh save after drain");
        ConfirmCut(pair);
    }

    static void ConfirmCut(PairSession pair)
    {
        pair.Flush();
        var question=pair.Confirmation();
        var partner=peer.Pair.FrozenHero(question);
        Want(partner!=null && peer.Pair.FrozenHero(question with { LootCut=Guid.NewGuid() })==null,"bound frozen hero");
        peer.Pair.AnsweredLootCut=question.LootCut; // PairExchange.RecordAnswer: the answer is on the disk
        Want(peer.Pair.FrozenHero(question)==null,"answered twice");
        pair.ConfirmPeer(pair.Players.Peer,pair.CoopId,9,123,question.Challenge,partner.Encode());
        pair.Flush();
        Want(PairStore.Playable(pair.Store.Head,out var saved) && saved.Bank==70 && saved.Rev==pair.LootRevision,
            "saved bank and revision");
        Console.WriteLine("PASS busy data + full request, game-thread retry=1, frozen partner consumed once, HEAD bank=70");
    }

    public static void TransactionCase(string row)
    {
        if(row=="TxGemCut"){ MeasureGemCut(); return; }
        if(row=="TxChoices") { ObserveNativeGateway();DualChoiceIdentity(); return; }
        Hooks.Patch(AccessTools.Method(typeof(Hero),"hudSetMoney"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(ShowMoney)));
        // Each physical PC has its own live hero and GameData, even in a single-process relay.
        Me(server);
        Me(peer);
        var hostData = Blank<GameData>();
        var peerData = Blank<GameData>();
        if (row.StartsWith("TxWallet") || row.StartsWith("TxAlone") || row.StartsWith("TxRoom") || row=="TxRestart") { hostData.money=20; peerData.money=73; }
        switchNativeSeat = seat => {
            PairNativeFixture.Set(game,seat==server ? hostData : peerData,"data");
            PairNativeFixture.Set(game,heroes[seat],"hero");
            PairNativeFixture.Set(game,seat.Rooms,"subLevels");
        };
        switchNativeSeat(peer);
        SetClock(server); SetClock(peer);
        Hooks.Patch(AccessTools.Method(typeof(GenericCell),"pickUp"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(GrantedCell)){priority=Priority.First+100});
        Hooks.Patch(AccessTools.Method(typeof(GoldOre),"pickUp"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(GrantedCoin)){priority=Priority.First+100});
        Hooks.Patch(AccessTools.Method(typeof(Gem),"pickUp"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(GrantedGem)){priority=Priority.First+100});
        Hooks.Patch(typeof(Hero).GetMethod("addCells",new[]{typeof(int),typeof(bool).MakeByRefType()}),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(PartnerAward)));
        if(row is "TxPickerDoorLinkLoss" or "TxPickerDoorReturn"){DoorClaimRecovery(row.EndsWith("LinkLoss"));return;}
        if(row=="TxPickerGemBacklog"){GemBacklog();return;}
        if(row is "TxPickerDoorOrder" or "TxPickerDoorLateDone"){CrossDoor(row.EndsWith("LateDone"));return;}
        if(row=="TxPickerCellDoor"){DoorReceipts();return;}
        if(row.StartsWith("TxPicker",StringComparison.Ordinal)){PickerRace(row);return;}
        if(row is "TxWalletGuestGold" or "TxWalletGuestFault") { GuestGoldBeforeTicket(row=="TxWalletGuestFault"); return; }
        if(row!="TxRoomFirstFloor") PumpGame(); // there the guest has no ticket yet
        if(row=="TxAfter")
        {
            foreach(var seat in new[]{peer,server})
            {
                SeatOn(seat);
                Want(seat.Native.Enabled && seat.Channel.RequireWalletAck && seat.Channel.Settled,"production run");
                DrainEnd();
                Want(seat.Hooks.Count==0 && SharedLootRun.Gate==null && seat.Net.LootEffectsPending==null,
                    "Ordinary inherited a subscription");
            }
            GatewayOrdinaryCosts("after-run");
            Want(!readWire(true).Concat(readWire(false)).Any(s=>s.StartsWith("LOOT_")),"post-run loot traffic");
            return;
        }
        if(row=="TxSave"){SaveCut();return;}
        if(row.StartsWith("TxDepart")){DepartureCase(row);return;}
        if(row.StartsWith("TxWallet")){WalletCase(row);return;}
        if(row.StartsWith("TxAlone")){AloneCase(row);return;}
        if(row.StartsWith("TxRoom")){RoomCase(row);return;}
        if(row.StartsWith("TxQuit")){QuitCase(row);return;}
        if(row=="TxRestart"){WalletRestart();return;}
        if(row=="TxDoor"){WalletDoor();return;}
        if(row is "TxBounds" or "TxRecut" or "TxTimeout"){BoundedTransactions(row);return;}
        if(row.StartsWith("TxLocalSale")){LocalSale(row=="TxLocalSaleHost"?server:peer);return;}
        if(row=="TxCut"){LostPickupReceipt();return;}
        if(row=="TxDeferred"){DeferredPartner();return;}
        if(row=="TxNoEffect"){ActivationRefusals();return;}
        if(row.StartsWith("TxEquipment") || row is "TxCosts" or "TxProfile") SetupEquipment();
        if(row.StartsWith("TxEquipment")){EquipmentTransactions(row=="TxEquipmentHost");return;}
        if(row is "TxCosts" or "TxProfile"){MeasureClaims(row=="TxProfile");return;}
        bool hostFirst=row=="TxHost";
        var hostHero=Me(server);var bundle=CellAt(9);Init(server.Native,bundle);
        PairNativeFixture.Set(bundle,5,"value"); PairNativeFixture.Set(bundle,true,"disableStats");
        var peerHero=Me(peer);
        PumpGame();
        SeatOn(peer);var replica=Living().OfType<GenericCell>().Single();
        Want(server.Native.TryOccurrence(bundle,out var id)&&peer.Native.TryOccurrence(replica,out var right)&&id==right,"canonical binding");
        var trace=new CreditTrace();
        LootGateway.Observer=trace;
        TouchCell(peer,replica);
        var claim=Outbound(peer).Single(l=>l.StartsWith("LOOT_CLAIM|"));
        // Change only physical admission order. The host frame can run before a queued
        // remote intent, and a later remote intent can drain before the next host frame.
        if(!hostFirst){Ingress(server,claim);Ingress(server,claim);}
        TouchCell(server,bundle);
        Want(!bundle.destroyed&&!replica.destroyed&&hostCalls+clientCalls==0&&hostHero.cells+peerHero.cells==0,"both gateway contacts must defer");
        if(!hostFirst){
            Want(Outbound(server).Length==0 && hostCalls==0,"host frame passed earlier admitted CLAIM");
            Me(server);
            Want(server.Net.RunOneReceive(false)==claim && server.Net.RunOneReceive(false)==claim,"queued remote contacts");
        }else Incoming(server,claim,claim);
        var first=Outbound(server);
        Incoming(peer,first);
        var done=Outbound(peer);
        Incoming(server,done);
        if(!hostFirst){
            var grants=first.Where(l=>l.StartsWith("LOOT_GRANT|")).ToArray();
            Want(grants.Length==2&&grants[0]==grants[1]&&done.Length==2&&done[0]==done[1],"frozen grant and DONE");
        }
        var hostOutput=first.Concat(Outbound(server)).ToArray();
        Console.WriteLine("WIRE "+string.Join(" ",hostOutput.Concat(done)));
        var terminal=hostOutput.Where(l=>l.StartsWith("LOOT_COMMIT|")).Distinct().Single();
        Incoming(peer,terminal,terminal);
        for(int i=0;i<4;i++)WireTurn();
        Want(hostHero.cells==5&&peerHero.cells==5&&partners==1&&receivedFlag,"both recipients and pinned stats flag");
        Want(hostCalls==(hostFirst?1:0)&&clientCalls==(hostFirst?0:1),"one native picker");
        Want(server.Channel.Ledger.TryGet(id,out var entry)&&entry.State==LootState.Claimed,"sealed occurrence");
        LootGateway.Observer=null;
        Want(trace.Grants==1 && trace.Awards==1 && trace.Credits==5 &&
            trace.GrantedTo==(hostFirst?server:peer) && trace.PaidTo==trace.GrantedTo,"only picker after settlement");
        Console.WriteLine($"PICKUP-OBSERVER seat={(hostFirst?"host":"client")} native={hostCalls+clientCalls} commits={trace.Awards} cells={trace.Credits}");
        MoneyTransactions(hostFirst);
        peerHero.cells-=3;
        Me(server); SharedLootRun.CommitExit(server.Net);
        Incoming(server,claim);
        var replayFrame=Outbound(server);
        Want(replayFrame.Length==1,"closed replay count "+replayFrame.Length);
        var replay=replayFrame[0];
        Want(hostFirst?replay.StartsWith("LOOT_DENY|"):replay==terminal,"closed scope returns original receipt");
        Incoming(peer,terminal);
        Want(hostHero.cells==5&&peerHero.cells==2&&partners==1,"replay restored spent cells");
        Console.WriteLine($"OBSERVED picker={(hostFirst?"host":"client")} calls={hostCalls}/{clientCalls} partnerAwards={partners} stats={receivedFlag} cells=5/5 spend=5/2 cutReplay={replay.Split('|')[0]}");
    }

    static void GemBacklog()
    {
        PumpGame();
        Me(server);
        for(int i=0;i<2;i++)
        {
            var g=(Gem)HostDrop(SliceKind.Gem);
            PairNativeFixture.Set(g,1,"value");
            Init(server.Native,g);
        }
        for(int i=0;i<6;i++) WireTurn();
        var hero=Me(peer);
        var before=game.data.money;
        foreach(var g in Living().OfType<Gem>().ToArray()){g.pickUp(hero);KillAt(peer,g);}
        var draw=Get<NetNode.PendingQueue<NetNode.MobDraw>>(peer.Net,"_pendingMobDraws");
        Incoming(server,Outbound(peer));
        var grants=Outbound(server);
        Want(grants.Length==2 && grants.All(l=>l.StartsWith("LOOT_GRANT|")),"two gem grants");
        foreach(var g in grants) Ingress(peer,g);
        var death=Get<NetNode.PendingQueue<NetNode.MobDie>>(peer.Net,"_pendingMobDies");
        // B56: the host answers the killing strike before it sends the death. Neither the queued answer nor the frame
        // that has settled it lets the reward pass; only the death does.
        var verdicts=Get<NetNode.PendingQueue<NetNode.MobHit>>(peer.Net,"_pendingMobHits");
        var kill=new NetNode.MobHit(peer.Net.id,43,0,96,120,"fixture",23,15) { Outcome=HitOutcome.Hit,Seq=1,Time=10240 };
        verdicts.AddBounded(kill,64);
        Want(peer.Net.RunOneReceive(false)==null && clientCalls==0,"pickup overtook the verdict of a kill");
        MobCall("TakeClientHits",peer.Net);
        Want(verdicts.Count==0 && peer.Net.RunOneReceive(false)==null && clientCalls==0,"a settled verdict released the pickup before the frame applied it");
        death.AddBounded(new NetNode.MobDie(1,43,4,5,23,"fixture"),64);
        MobCall("ReleaseClientHits");
        Want(peer.Net.RunOneReceive(false)==null && clientCalls==0,"pickup overtook a queued death");
        Want(peer.Net.TryConsumeMobDies(out var dies),"queued death disappeared");
        NetNode.ReleaseConsumedList(dies);
        draw.AddBounded(new NetNode.MobDraw(1,42,false,true,23),64);
        bool pending=peer.Net.HasEarlierLootEffects();
        var clock=Stopwatch.StartNew();
        bool first=peer.Net.RunOneReceive(false)==grants[0];
        while(clientCalls<2 && clock.ElapsedMilliseconds<250) peer.Net.RunOneReceive(false);
        Console.WriteLine($"OBSERVED pendingDraw={draw.Count} earlier={pending} firstDrain={first} rewardMs={clock.Elapsed.TotalMilliseconds:F2} gems={clientCalls} delta={game.data.money-before}");
        Want(pending && draw.Count==1 && first && clientCalls==2 && game.data.money-before==2,"gem grant waited behind mob presentation");
    }

    // Keep the host publication, guest wire intake and guest application as separate events.
    // The timer is the native game's order; these fixtures need no scheduling sleeps.
    static void CrossDoor(bool lateDone)
    {
        Stub(typeof(LevelExitSync),"FindExitTargetByCoordinates",typeof(SharedLootFix1),nameof(FindNativeExit));
        Stub(typeof(LevelExitSync),"TriggerExitTransition",typeof(SharedLootFix1),nameof(Transition));
        var exits=Blank<LevelExitSync>();
        Set(exits,"_log",Serilog.Log.Logger);
        Set(exits,"_localDoorKey","fixture-door");
        NativeFixtureExit();
        PumpGame();
        var host=Me(server);
        foreach(int x in new[]{4,5})
        {
            var original=CellAt(x);
            PairNativeFixture.Set(original,1,"value");
            Init(server.Native,original);
        }
        for(int i=0;i<6;i++) WireTurn();
        var ledger=server.Channel.Ledger;
        var guest=Me(peer);
        var cells=Living().OfType<GenericCell>().OrderBy(c=>c.cx).ToArray();
        string ClaimCell(GenericCell cell)
        {
            Me(peer);
            cell.magnetedTo=guest;
            cell.pickUp(guest);
            KillAt(peer,cell);
            return Outbound(peer).Single(l=>l.StartsWith("LOOT_CLAIM|"));
        }
        Want(cells.Length==2,"two contactable cells");
        var firstId=server.Channel.Occurrence(1);
        var secondId=server.Channel.Occurrence(2);
        var first=ClaimCell(cells[0]);
        Incoming(server,first);
        var grant=Outbound(server).Single(l=>l.StartsWith("LOOT_GRANT|"));
        string done=null;
        if(!lateDone)
        {
            Incoming(peer,grant);
            done=Outbound(peer).Single(l=>l.StartsWith("LOOT_DONE|"));
            Incoming(server,done);
            Incoming(peer,Outbound(server));
        }
        // The second contact is already on the wire when ready is allowed.
        // Deliver it after the host closes admission and before the matching ACK.
        var second=ClaimCell(cells[1]);
        Me(peer);
        Want(SharedLootRun.DoorCanPublishReady(peer.Net,true),"ordered ready");
        Me(server);
        PairNativeFixture.Set(nativeExit,level,"_level");
        bool Door() => exits.TryBeginCoordinatedTransition(server.Net,nativeExit,Me(server));
        Want(!Door() && server.Net.LastAppliedExitTransitionSequence==0,"door overtook outstanding work");
        Incoming(server,second,second);
        var reply=Outbound(server);
        var denial=reply.Where(l=>l.StartsWith("LOOT_DENY|")).ToArray();
        Want(denial.Length==2 && denial[0]==denial[1] && denial[0].EndsWith("|closed|A"),"second occurrence must remain available");
        if(lateDone)
        {
            Incoming(peer,grant,grant);
            var paidTwice=Outbound(peer);
            done=paidTwice.First(l=>l.StartsWith("LOOT_DONE|"));
            Want(paidTwice.Count(l=>l==done)==2 && !Door(),"late DONE must hold the host door");
            Incoming(server,done,done);
        }
        Incoming(peer,reply);
        bool crossed=false;
        for(int i=0;i<16 && !crossed;i++) { WireTurn(); crossed=Door(); }
        Want(crossed,"fence never released");
        var exit=readWire(true).Single(l=>l.StartsWith("EXITCOMMIT|"));
        Me(peer);
        PairNativeFixture.Set(nativeExit,level,"_level");
        Ingress(peer,exit);
        Want(peer.Net.RunOneReceive(false)==exit && peer.Net.HasQueuedLootExit(),"guest exit intake");
        Want(!SharedLootRun.HasEarnedCell(peer.Net) && Get<int>(peer.Run,"pendingCells")==0,"fence did not drain pending cells");
        AccessTools.Method(typeof(LevelExitSync),"ConsumeExitTransitionCommits").Invoke(exits,new object[]{peer.Net,guest,level});
        Incoming(server,second,done);
        var replay=Outbound(server);
        Want(replay.Contains(denial[0]) && replay.Any(l=>l.StartsWith("LOOT_COMMIT|")),"departed ledger replay");
        Want(ledger.TryGet(firstId,out var paid) && paid.State==LootState.Claimed && paid.Owner==2 &&
            ledger.TryGet(secondId,out var returned) && returned.State==LootState.Available && returned.Owner==0,"departed ledger");
        Want(exitEffects==1 && host.cells==1 && guest.cells==1 && clientCalls==1 && hostCalls==0 && partners==1 &&
            !server.Channel.Faulted && !peer.Channel.Faulted,"wrong transition or payment");
        Console.WriteLine($"PASS lateDone={lateDone} firstApply=1 native=0/1 cells=1/1 paid=1 returned=1 duplicateCredit=0");
    }

    static void DoorClaimRecovery(bool linkLoss)
    {
        PumpGame();
        Me(server);
        var cell=CellAt(4); PairNativeFixture.Set(cell,1,"value"); Init(server.Native,cell);
        for(int i=0;i<6;i++) WireTurn();
        var guest=Me(peer); var replica=Living().OfType<GenericCell>().Single();
        replica.magnetedTo=guest; replica.pickUp(guest); KillAt(peer,replica);
        var claim=Outbound(peer).Single(l=>l.StartsWith("LOOT_CLAIM|"));
        Incoming(server,claim);
        var grant=Outbound(server).Single(l=>l.StartsWith("LOOT_GRANT|"));
        string id=server.Channel.Occurrence(1);
        var ledger=server.Channel.Ledger;
        Me(peer);Want(SharedLootRun.DoorCanPublishReady(peer.Net,true),"ready blocked after claim");
        Me(server);Want(!SharedLootRun.DoorCanCommit(server.Net,"door"),"grant escaped fence");
        if(linkLoss)
        {
            server.Net.RetirePair(socketPeer); SharedLootRun.Frame();
            Want(ledger.TryGet(id,out var entry),"issuing ledger");
            Console.WriteLine($"OBSERVED physical link retired before witness: ledger={entry.State} native={clientCalls}");
            Want(entry.State==LootState.Quarantined && clientCalls==0,"issued grant lost its disconnect quarantine");
            return;
        }
        // A proved no-effect witness retires the lease while the host
        // is still on the issuing floor. Never invent a post-exit native call.
        Incoming(server,claim);
        Want(Outbound(server).Single()==grant,"changed grant");
        Want(LootWire.TryRecord("LOOT_GRANT",grant.AsSpan("LOOT_GRANT|".Length),server.Channel.Scope,out var issued),"grant decode");
        var witness=LootChannel.Transactions.Witness(issued,"none").Encode();
        var none=new[]{witness,witness};
        Incoming(server,none);
        var denies=Outbound(server);
        Want(denies.Length==2 && denies[0]==denies[1] && denies[0].EndsWith("|cancel|A"),"return receipt changed");
        Incoming(peer,denies);
        Want(ledger.TryGet(id,out var returned) && returned.State==LootState.Available && returned.Owner==0 &&
            Get<int>(peer.Run,"pendingCells")==0 && guest.cells==0 && clientCalls==0,"return did not settle once");
        Console.WriteLine("PASS unexecuted grant returned once on issuing ledger; duplicate grant/DONE/DENY; native=0/0 wallet=0/0");
    }

    static void DoorReceipts()
    {
        PumpGame();
        var host=Me(server);
        foreach (int x in new[]{4,5})
        {
            var cell=CellAt(x);
            PairNativeFixture.Set(cell,1,"value");
            Init(server.Native,cell);
        }
        for(int i=0;i<6;i++) WireTurn();
        var guest=Me(peer);
        var cells=Living().OfType<GenericCell>().ToArray();
        Want(cells.Length==2,"two published cells");
        foreach(var cell in cells)
        {
            cell.magnetedTo=guest;
            cell.pickUp(guest);
            KillAt(peer,cell);
        }
        var claims=Outbound(peer);
        Incoming(server,claims);
        var grants=Outbound(server);
        Want(grants.Length==2 && grants.All(l=>l.StartsWith("LOOT_GRANT|")),"two guest grants");
        var ledger=server.Channel.Ledger;
        string[] ids={server.Channel.Occurrence(1),server.Channel.Occurrence(2)};
        Me(peer);Want(SharedLootRun.DoorCanPublishReady(peer.Net,true),"ready after two claims");
        bool Door(){Me(server);return SharedLootRun.DoorCanCommit(server.Net,"door");}
        Want(!Door(),"door overtook grants");
        Incoming(peer,grants);
        var done=Outbound(peer);
        Want(done.Length==2 && done.All(l=>l.EndsWith("|applied|0|1|0")) && guest.cells==2,"two witnessed pre-exit payments");
        var wrong=done[0].Split('|');
        wrong[3]=done[1].Split('|')[3];
        Incoming(server,string.Join("|",wrong),done[0]+"|extra");
        Want(host.cells==0 && !Door(),"unrelated witness released door");
        Incoming(server,done);
        var records=Outbound(server);
        var commits=records.Where(l=>l.StartsWith("LOOT_COMMIT|")).ToArray();
        Want(commits.Length==2,"missing terminal receipts");
        Incoming(peer,records.Concat(records).ToArray());
        bool crossed=false;
        for(int i=0;i<16 && !crossed;i++) { WireTurn(); crossed=Door(); }
        Want(crossed && Get<int>(peer.Run,"pendingCells")==0,"door did not drain");
        Me(server); SharedLootRun.CommitExit(server.Net);
        Me(peer); SharedLootRun.CommitExit(peer.Net);
        var oldWorld=Get<LootWorld>(server.Run,"world");
        var next=oldWorld with { Ticket=oldWorld.Ticket with { Epoch=oldWorld.Ticket.Epoch+1 } };
        // Last network drain on the departed floor. Enter will precede the next frame's flush.
        var late=new LootRecord(LootOp.Claim,ids[0],"p:3",Revision:1).Encode();
        Incoming(server,late,done[0]);
        server.Channel.Enter(next,server.Link); peer.Channel.Enter(next,peer.Link);
        var between=Outbound(server);
        Want(between.Length>=3 && between[0].StartsWith("LOOT_DENY|") && between[0].EndsWith("|closed|C") &&
            commits.Contains(between[1]) && between[2].StartsWith("LOOT_READY|"+next.Scope),
            "Enter lost or reordered closed DENY/replay: "+string.Join(",",between.Select(l=>l.Split('|')[0])));
        Incoming(server,late);
        Want(Outbound(server).Single()==between[0],"closed DENY was not immutable");
        Console.WriteLine("PASS closed DENY and DONE replay before next READY, identical DENY after Enter");
        Incoming(server,done.Concat(done).ToArray());
        var repeated=Outbound(server).Where(l=>l.StartsWith("LOOT_COMMIT|")).ToArray();
        Want(repeated.Length==4 && repeated.All(commits.Contains),"duplicate receipt changed");
        Incoming(peer,repeated);
        foreach(var id in ids)
            Want(ledger.TryGet(id,out var entry) && entry.Owner==2 && entry.State==LootState.Claimed &&
                !server.Channel.Ledger.TryGet(id,out _),"old occurrence assigned to the guest only");
        Want(host.cells==2 && guest.cells==2 && hostCalls==0 && clientCalls==2 && partners==2,"duplicate or late payment");
        Console.WriteLine("PASS 2 delayed DONEs held exit, 4 unchanged post-exit receipts, 2/2 cells, two native calls");
    }

    static dc.ui._Process pickerMenuClass;
    static dc.ui.ReplaceItem pickerMenu;
    public static bool FloorTemplate(dc.level.RoomLoot.FreeItem __instance,ref InventItem __result)
    {__result=PairNativeFixture.Get<InventItem>(__instance,"item");return false;}
    public static bool MenuProcess(ref dc.ui._Process __result){__result=pickerMenuClass;return false;}
    public static bool GrantedEquipment(ItemDrop __instance,Hero __0,bool __1)
    {
        TwinCells.Pairs.PairNativeDrops.ActivateItem((d,h,lp)=>{
            if(pickerMenu==null) CompletePick(activeSeat,d,h,d.item);
            else {
                PairNativeFixture.Set(pickerMenu,d,"source");
                PairNativeFixture.Set(pickerMenu,d.item,"item");
            }
        },__instance,__0,__1);
        return false;
    }

    // NET13 SAVES2. No hero is saved while he chooses what to replace, because the new weapon is on nobody then. The save waits
    // for the end of the choice, however long that takes, and does not keep both players from their loot for as long.
    // falls: his old weapon falls to the floor and is offered to both, as the game does it. Without that the host only looks in from time to time.
    static void SaveUnderMenu(ItemDrop drop,Hero hero,InventItem replaced,bool falls)
    {
        for(int i=0;i<12;i++)WireTurn();
        var user=SaveStandIns();
        // Without the old weapon it is the save of the way into this floor. That one has no floor in it: Continue builds it anew, with
        // everything that the two have taken since. So late it must be a full save (RetrySaveEdge).
        PairNativeIO.Save((_,_)=>throw new Exception("unsettled native save"),user,!falls);
        var cut=Get<object>(server.Run,"candidate");
        void Pass(int ms) { for(int t=0;t<ms;t+=100) { clockMs+=100; WireTurn(); } }
        Pass(30500);
        int shut=0; const int later=70000;
        for(int t=0;t<later;t+=100) { Pass(100); if(Get<bool>(cut,"closingSave")) shut+=100; }
        bool asked=Get<bool>(server.Run,"saveRequested") && Get<bool>(server.Run,"fullSave");
        Console.WriteLine($"OBSERVED menu open 100.5 s: saves={retries} still asked for={asked} pickups held {shut} of the last {later} ms");
        Want(retries==0,"a hero was saved in the middle of his choice");
        Me(peer);
        Remove(hero,replaced);
        if(falls)
        {
            var old=Weapon("Shield",false); old.destroy(); // the slot has held a real weapon
            Append(hero.inventory.items,old.item); ReadyItem(Eject(peer,hero,old.item));
        }
        CompletePick(peer,drop,hero,drop.item);

        int waited=0; for(;waited<70000 && retries==0;waited+=100) Pass(100);
        Console.WriteLine($"OBSERVED chosen, old weapon falls={falls}: saves={retries} after {waited} ms");
        Want(!Holds(hero,replaced) && drop.destroyed && retries==1,"the save that the game asked for never followed");
        Want(falls ? waited<=2000 : waited is >2000 and <=63000,"the save came at the wrong time");
        Pass(70000);
        Want(retries==1 && !Get<bool>(server.Run,"saveRequested") && !Get<bool>(cut,"closingSave") && !server.Channel.Faulted && !peer.Channel.Faulted,"one request, one save");
        Want(shut*10<=later,"an open window kept both players from their loot");
    }

    // Both seats enter through the shipped PAIR menu. Use the real gate on the
    // initial contact and on the deferred VM call. Never inject the preview channel.
    static void PickerRace(string row)
    {
        bool guestFirst=!row.EndsWith("Host",StringComparison.Ordinal);
        var picker=guestFirst?peer:server;
        bool hold=row.Contains("Menu");
        if(hold)
        {
            Stub(typeof(dc.ui.Process),"get_Class",typeof(SharedLootFix1),nameof(MenuProcess));
            Props(typeof(dc.ui._Process),"ALL");Props(typeof(dc.ui.ReplaceItem),"source item");Props(typeof(dc.libs.Process),"destroyed");
            pickerMenuClass=Blank<dc.ui._Process>();pickerMenu=Blank<dc.ui.ReplaceItem>();
            var menus=Blank<ArrayObj>();Append(menus,pickerMenu);PairNativeFixture.Set(pickerMenuClass,menus,"ALL");
        }
        var kind=row.Contains("Gold")?SliceKind.Gold:row.Contains("Gem")?SliceKind.Gem:
            row.Contains("Cell")?SliceKind.Cell:SliceKind.Equipment;
        Hooks.Patch(AccessTools.Method(typeof(ItemDrop),"onActivate"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(GrantedEquipment)));
        Props(typeof(Entity),"life cd");Props(typeof(ItemDrop),"pickLocked");Props(typeof(Cooldown),"fastCheck");
        Stub(typeof(dc.haxe.ds.IntMap),"exists",typeof(SharedLootFix1),nameof(CooldownValue));
        Stub(typeof(InventItem),"isUsefulFor",typeof(SharedLootFix1),nameof(UsefulValue));
        PumpGame();
        Entity original;
        if(kind==SliceKind.Equipment)original=PublishWeapons(1).Single();
        else {
            Me(server);
            original=kind==SliceKind.Cell?CellAt(4):kind==SliceKind.Gold?GoldAt(4,1):HostDrop(kind);
            PairNativeFixture.Set(original,1,"value");Init(server.Native,original);
            for(int i=0;i<6;i++)WireTurn();
        }
        var hostHero=Me(server);var guestHero=Me(peer);
        var replica=Living().Single(e=>e.GetType()==original.GetType());
        dc.level.RoomLoot.FreeItem template=null;
        if (kind==SliceKind.Equipment)
        {
            Props(typeof(dc.level.Room),"children loots");
            Hooks.Patch(typeof(dc.level.RoomLoot.FreeItem).GetProperty("Param2").GetMethod,
                prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(FloorTemplate)));
            var source=(ItemDrop)(guestFirst?replica:original);
            ArrayObj One(object value){var list=Blank<ArrayObj>();Append(list,value);return list;}
            var root=Blank<dc.level.Room>();var branch=Blank<dc.level.Room>();var leaf=Blank<dc.level.Room>();
            source._level.map.rooms=One(root);
            root.children=One(branch);branch.children=One(Blank<dc.level.Room>());Append(branch.children,leaf);
            template=Blank<dc.level.RoomLoot.FreeItem>();PairNativeFixture.Set(template,source.item,"item");leaf.loots=One(template);
            if(row.Contains("Chest"))
            {
                // Level.attachRoomLoots #2368 op 740..924: a chest hands out the items of its record.
                var chest=Blank<dc.level.RoomLoot.Chest>();PairNativeFixture.Set(chest,One(source.item),"Param0");
                leaf.loots=One(chest);template=null;
            }
        }
        if(kind==SliceKind.Equipment)
            foreach(var e in new[]{original,replica}) {
                var cd=Blank<Cooldown>();PairNativeFixture.Set(cd,Blank<dc.haxe.ds.IntMap>(),"fastCheck");
                PairNativeFixture.Set(e,cd,"cd");PairNativeFixture.Set(e,1,"life");
            }
        var id=server.Native.TryOccurrence(original,out var occurrence)?occurrence:throw new Exception("unbound original");
        void Contact(Seat side,Entity e){
            var h=Me(side);
            if(e is ItemDrop gear)gear.onActivate(h,false);
            else if(e is GenericCell c){c.magnetedTo=h;c.pickUp(h);KillAt(side,e);}
            else {if(e is Gem gem)gem.pickUp(h);else ((GoldOre)e).pickUp(h);KillAt(side,e);}
        }
        int before=Money;
        InventItem replaced=null;
        if(hold)
        {
            var inventory=(guestFirst?guestHero:hostHero).inventory;
            var first=Blank<InventItem>();first.posID=0;replaced=Blank<InventItem>();replaced.posID=1;
            Append(inventory.items,first);Append(inventory.items,replaced);
        }
        var sprite=Blank<dc.libs.heaps.slib.HSprite>();
        PairNativeFixture.Set(sprite,1d,"alpha");PairNativeFixture.Set(replica,sprite,"spr");
        Contact(picker,guestFirst?replica:original);
        // The loser touches while the winning claim/grant is still in flight.
        if(guestFirst){
            Want(guestHero.cells==0 && Money==before && guestHero.inventory.items.length==(hold?2:0),
                "guest paid before host grant");
            bool visible=sprite.alpha==0.65;int outboundFrames=0;
            var offered=readWire(false).Where(x=>x.StartsWith("LOOT_CLAIM|")).ToArray();
            if(offered.Length==0){offered=Outbound(peer).Where(x=>x.StartsWith("LOOT_CLAIM|")).ToArray();outboundFrames++;}
            Want(offered.Length==1,"expected one client claim");
            Incoming(server,offered.Concat(offered).ToArray());
            var grant=readWire(true).Where(x=>x.StartsWith("LOOT_GRANT|")).ToArray();
            if(grant.Length==0){grant=Outbound(server).Where(x=>x.StartsWith("LOOT_GRANT|")).ToArray();outboundFrames++;}
            Want(grant.Length>=1,"expected a host grant");Incoming(peer,grant);
            Console.WriteLine($"PICKUP SCHEDULING outboundFramePumps={outboundFrames} receiveDispatches=2 pendingVisual={visible}");
            Want(outboundFrames==0 && visible,"contact/grant batching or missing pending visual");
        }
        var hostOutput=guestFirst?Array.Empty<string>():Outbound(server);
        if(row=="TxPickerMenuQuitHost")
        {
            Incoming(peer,hostOutput);
            Want(ReferenceEquals(pickerMenu.source,original) && !pickerMenu.destroyed,"host holds the published weapon");
            QuitCase(row);
            return;
        }
        if(row=="TxPickerMenuCancel")
        {
            for(int i=0;i<8;i++)WireTurn();
            SaveStandIns();
            quitEntry=Blank<ModEntry>();
            Set(quitEntry,"<Logger>k__BackingField",Serilog.Log.Logger);
            AccessTools.Field(typeof(ModEntry),"<Instance>k__BackingField").SetValue(null,quitEntry);
            Stub(typeof(LobbySession),"ForceExitToMainMenu",typeof(SharedLootFix1),nameof(ReturnToMenu));
            Stand(server,"fixture",0); Stand(peer,"fixture",0);
            QuietQuit();
            server.Channel.ObserveMoney(70);
            Stub(typeof(dc.pr.Game),"resume",typeof(SharedLootFix1),nameof(ResumeGame));
            game.wasModalPause=true;
            bool left=Quit(server);
            Want(!game.wasModalPause,"F2 held host quit left the game blurred");
            for(int i=0;i<8;i++) WireTurn();
            clockMs+=2100;
            for(int i=0;i<4;i++) WireTurn();
            Console.WriteLine($"REST3 with swap open left={left} exits={hostExits} told={Told("CutNotice")} captures={server.Pair.Captures}");
            Want(!left && hostExits==0 && Told("CutNotice")==1 && retries==0 && !pickerMenu.destroyed,"host quit lost floor under open guest swap");
            clockMs+=31000;
            var drop=(ItemDrop)replica;
            var image=LootEquipment.Pack(drop.item);
            Want(original.destroyed && !drop.destroyed && ReferenceEquals(pickerMenu.source,drop),"menu ownership");
            // The mock destroy() only marks the actor dead. Deliver its Entity hook too.
            Me(server);KillAt(server,original);
            Me(peer);
            PairNativeFixture.Set(pickerMenu,true,"destroyed");
            AfterPick(peer,guestHero,drop.item); // false branch of the native choice
            AfterPick(peer,guestHero,drop.item);
            var offers=Outbound(peer);
            Want(offers.Count(l=>l.StartsWith("LOOT_OFFER|"))==1,"declined guest item has no single return to host");
            Incoming(server,offers);Incoming(server,offers);
            for(int i=0;i<10;i++)WireTurn();
            Me(server);
            var restored=Living().OfType<ItemDrop>().Single();
            Want(server.Native.TryOccurrence(restored,out var next) && next!=id &&
                peer.Native.TryOccurrence(drop,out var same) && same==next && !peer.Native.IsPersonal((drop.HashlinkPointer,drop.__uid)) &&
                LootEquipment.Pack(restored.item)==image && !Holds(guestHero,drop.item),"returned item must have one shared identity");
            // The held host save must settle only after the actual choice. No delayed exit.
            if (retries==0) clockMs+=61000; // the original cut can expire while the menu is up
            for(int n=0;n<64 && retries==0;n++) WireTurn();
            Console.WriteLine($"REST3 after return retries={retries} exits={hostExits} fault={server.Channel.Faulted}/{peer.Channel.Faulted}");
            Want(retries==1 && hostExits==0 && !Get<bool>(server.Run,"saveRequested"),"save after return");
            ConfirmCut(server.Pair);
            Me(server);
            var store=server.Pair.Store;
            var head=store.Read(store.Head.Hash);
            var origins=head.Manifest.Summary.LootOrigins;
            var saved=JsonSerializer.Deserialize<SavedFloorDrop[]>(head.Files[PairStore.World]).Single();
            Console.WriteLine($"OBSERVED saved drop fresh={saved.Fresh} match={saved.Item==image} origins={origins?.Count} uid={saved.Uid} perma={saved.Perma}");
            Want(!saved.Fresh && saved.Item==image && origins?.Count==1,"missing drop or provenance in HEAD");
            restored.destroy();
            var copy=Blank<ItemDrop>();
            ItemAtCtor(copy,level,saved.X,saved.Y,LootEquipment.Unpack(saved.Item,game),saved.Fresh);
            PairNativeFixture.Set(copy,saved.Uid,"__uid");
            PairNativeFixture.Set(copy.item,saved.Perma,"permanentId");
            for(int n=0;n<2;n++)
            {
                var published=new List<LootSpawn>();
                var cold=new NativeLoot(true,s=>{published.Add(s);return published.Count;},_=>{},e=>throw e,_=>{})
                    {Enabled=true,Restoring=origins,PublishedId=i=>"cold:"+i};
                cold.Enter(level);
                for(int frame=0;!cold.AdvanceScan(long.MaxValue);frame++)
                    Want(frame<4,"cold scan failed to settle");
                Want(published.Single().Item==image,"Continue missed the declined item");
                origins=cold.FloorOrigins;
            }
            Console.WriteLine("OBSERVED guest cancel after 31s, duplicate callback and OFFER, one shared drop from confirmed HEAD on two cold scans");
            return;
        }
        if(row=="TxPickerMenuEarly")
        {
            Want(server.Channel.Ledger.TryGet(id,out var pending) && pending.State==LootState.Reserved &&
                ReferenceEquals(pickerMenu.source,replica),"validate window must precede COMMIT");
            int calls=0;
            ((dc.ui.Hook_ReplaceItem.hook_onValidate)picker.Hooks["Hook_ReplaceItem.onValidate"])(m=>{
                calls++;
                Remove(guestHero,replaced);
                CompletePick(picker,(ItemDrop)m.source,guestHero,m.item);
            },pickerMenu);
            Want(calls==1 && Holds(guestHero,pickerMenu.item) && !Holds(guestHero,replaced) && replica.destroyed,
                "personal menu swallowed validate before COMMIT");
            for(int i=0;i<12;i++)WireTurn();
            Want(guestHero.inventory.items.length==2 && original.destroyed && hostHero.inventory.items.length==0 &&
                server.Channel.Ledger.TryGet(id,out var paid) && paid.State==LootState.Claimed && paid.Owner==2 &&
                !server.Channel.Faulted && !peer.Channel.Faulted,"late COMMIT changed the personal swap");
            Console.WriteLine("PASS personal menu validate before COMMIT, native=1, one guest item");
            return;
        }
        if(row.StartsWith("TxPickerMenuSave")) { SaveUnderMenu((ItemDrop)replica,guestHero,replaced,falls:row=="TxPickerMenuSave"); return; }
        Contact(guestFirst?server:peer,guestFirst?original:replica);
        if(!guestFirst)Incoming(peer,hostOutput);
        for(int i=0;i<12;i++)WireTurn();
        bool keeps=row.Contains("Continue"); // these rows meet the guard in a whole save
        if (template!=null && !keeps)
        {
            var winner=(ItemDrop)(guestFirst?replica:original);
            var equipped=hold ? winner.item : (InventItem)(guestFirst?guestHero:hostHero).inventory.items.getDyn(0);
            var leaf=(dc.level.Room)((dc.level.Room)((dc.level.Room)winner._level.map.rooms.getDyn(0)).children.getDyn(0)).children.getDyn(1);
            var generated=((dc.level.RoomLoot.FreeItem)leaf.loots.getDyn(0)).Param2;
            // Replay the real addObjRef private guard on the exact endpoint of
            // the room writer, after the two real network seats settled the claim.
            Props(typeof(Serializable),"__uid");
            var unwrap=typeof(HaxeVirtual).GetMethods().Single(m=>m.DeclaringType==typeof(HaxeVirtual)&&m.Name=="AsObject").MakeGenericMethod(typeof(HaxeObject));
            Hooks.Patch(unwrap,prefix:new HarmonyMethod(typeof(PairNativeFixture),nameof(PairNativeFixture.Unwrap)));
            Serializable serial=null;PairNativeFixture.Wrap(generated,ref serial);
            NativeHeroBody.SharedGuard=new(){equipped.HashlinkPointer};
            try { NativeHeroBody.Reference((_,__)=>{},null,serial); }
            finally { NativeHeroBody.SharedGuard=null; }
            Want(generated.HashlinkPointer!=equipped.HashlinkPointer && LootEquipment.Pack(generated)==LootEquipment.Pack(equipped),
                "room template shared its native item with the picker or changed its equipment data");
            Console.WriteLine("B12 rooms[0].children[0].children[1].loots[0].FreeItem[2] private guard PASS; winner has independent equipment");
        }
        if(keeps)
        {
            // NET13 SAVEFIX: what the claim, the grant and the commit have left in the hand and in the record, through the save and a Continue.
            bool chest=template==null;
            Me(server);
            var hand=(InventItem)hostHero.inventory.items.getDyn(0);
            var leaf=(dc.level.Room)((dc.level.Room)((dc.level.Room)original._level.map.rooms.getDyn(0)).children.getDyn(0)).children.getDyn(1);
            var record=chest ? (InventItem)PairNativeFixture.Get<ArrayObj>(leaf.loots.getDyn(0),"Param0").getDyn(0) : ((dc.level.RoomLoot.FreeItem)leaf.loots.getDyn(0)).Param2;
            Want(original.destroyed && replica.destroyed && hostHero.inventory.items.length==1 && guestHero.inventory.items.length==0 &&
                server.Channel.Ledger.TryGet(id,out var taken) && taken.State==LootState.Claimed && ReferenceEquals(hand,record)==chest,
                "the host was not granted the shared item");
            Hooks.UnpatchSelf(); // the pair world brings its own stand-ins
            PairNativeFixture.ContinueGranted(System.IO.Path.Combine(System.IO.Path.GetTempPath(),"granted"),row,hand,record,chest);
            return;
        }
        if(hold)
        {
            var winner=(ItemDrop)(guestFirst?replica:original);var loser=guestFirst?original:replica;
            clockMs+=31000;for(int i=0;i<3;i++)WireTurn();
            Want(server.Channel.Settled && peer.Channel.Settled && !winner.destroyed && loser.destroyed &&
                ReferenceEquals(pickerMenu.source,winner) && !winner.isNew &&
                !picker.Native.TryOccurrence(winner,out _) && server.Channel.Ledger.TryGet(id,out var claimed) && claimed.State==LootState.Claimed,
                "open replacement menu expired or left a public second copy");
            var hero=Me(picker);
            if(guestFirst)
            {
                bool removed=false;PairNativeFixture.RemoveElement(hero.inventory.items,replaced,ref removed);
                Want(removed,"selected occupied slot missing");CompletePick(picker,winner,hero,winner.item);
            }
            else
            {
                // The host declines too: his item is shared again, once, and with an origin for the next save or room change.
                PairNativeFixture.Set(pickerMenu,true,"destroyed");
                var image=LootEquipment.Pack(winner.item);
                for(int i=0;i<12;i++)WireTurn();
                Me(server);
                bool offered=server.Native.TryOccurrence(winner,out var next);
                Want(!winner.destroyed && offered && next!=id,"the declined host item is not shared again");
                Me(peer);
                var copy=Living().OfType<ItemDrop>().Single();
                Want(peer.Native.TryOccurrence(copy,out var same) && same==next && LootEquipment.Pack(copy.item)==image,
                    "the guest has no copy of the declined host item");
                Me(server);
                Want(SharedLootRun.SaveOrigins(level.map.id.ToString())?.Count==1,"no origin for the declined host item");
                hero=Me(picker);
            }
            Want(hero.inventory.items.length==2 && (guestFirst ? winner.destroyed : !winner.destroyed),
                "late selection or cancelled personal item");
            Console.WriteLine("B11 menu hold=31000ms settled=true publicCopies="+(guestFirst?0:1)+" choice="+(guestFirst?"replace":"cancel"));
            return;
        }
        Me(server);int hostMoney=Money-before;
        Me(peer);int guestMoney=Money-before;
        int host=kind==SliceKind.Equipment?hostHero.inventory.items.length:kind==SliceKind.Cell?hostHero.cells:hostMoney;
        int guest=kind==SliceKind.Equipment?guestHero.inventory.items.length:kind==SliceKind.Cell?guestHero.cells:guestMoney;
        Console.WriteLine($"PICKER kind={kind} first={(guestFirst?"client":"host")} host={host} guest={guest} moneyDelta={hostMoney+guestMoney} floor={original.destroyed}/{replica.destroyed}");
        bool personal = kind==SliceKind.Equipment;
        Want(host==(personal && guestFirst?0:1)&&guest==(personal && !guestFirst?0:1)&&original.destroyed&&replica.destroyed&&
            server.Channel.Ledger.TryGet(id,out var entry)&&entry.State==LootState.Claimed &&
            (kind is not (SliceKind.Gold or SliceKind.Gem) || hostCalls+clientCalls==1),"one occurrence must pay one picker and retire both copies");
    }

    static void MoneyTransactions(bool hostPicks)
    {
        Me(server);var gold=GoldAt(30,11);Init(server.Native,gold);
        var gem=(Gem)HostDrop(SliceKind.Gem);PairNativeFixture.Set(gem,13,"value");Init(server.Native,gem);
        var combo=GoldAt(33,7);PairNativeFixture.Set(combo,true,"fromCombo");Init(server.Native,combo);
        var picker=hostPicks?server:peer;
        for(int i=0;i<5;i++)WireTurn();
        var hero=Me(picker);int money=Money,initialCombo=hero.goldCombo;
        foreach(var actor in Living().Where(e=>e is GoldOre or Gem).ToArray())TouchMoney(picker,actor);
        for(int i=0;i<8;i++)WireTurn();
        Want(Money==money+24 && hero.goldCombo==initialCombo+7 && server.Channel.Ledger.Balance==24,
            $"numeric totals native={Money-money} combo={hero.goldCombo-initialCombo} ledger={server.Channel.Ledger.Balance}");
        Want(hostCalls==(hostPicks?4:0)&&clientCalls==(hostPicks?0:4),"duplicated money pickup");
        // The later Hero.fixedUpdate payout is outside the completed combo pickup.
        NativeAdd(Me(picker),7);
        for(int i=0;i<4;i++)WireTurn();
        Want(server.Channel.Ledger.Balance==31 && Money==31,"deferred combo payout credited twice or lost");
        Console.WriteLine("OBSERVED gold=11 gem=13 combo=7 ledger=24, later native payout=7 ledger=31 paidOnce=True");
    }

    static void BoundedTransactions(string row)
    {
        var coins=new List<GoldOre>();
        Me(server);for(int i=0;i<17;i++){var coin=GoldAt(4+i,1); Init(server.Native,coin);coins.Add(coin);}
        PumpGame();Me(peer);
        var copies=Living().OfType<GoldOre>().ToArray();
        Want(copies.Length==17,"17 real replicas");
        foreach(var coin in copies)TouchMoney(peer,coin);
        var requests=new List<string>();
        for(int i=0;i<3;i++){var frame=Outbound(peer);Want(frame.Length<=8,"frame send limit");requests.AddRange(frame);}
        Want(requests.Count==16&&copies.All(c=>!c.destroyed),"seventeenth contact survives");
        Incoming(server,requests.ToArray());
        var id=server.Channel.Occurrence(17);
        Incoming(server,$"LOOT_CLAIM|{id}|p:100|1|P");
        var replies=new List<string>();
        for(int i=0;i<3;i++){var frame=Outbound(server);Want(frame.Length<=8,"grant frame limit");replies.AddRange(frame);}
        Want(replies.Count(l=>l.StartsWith("LOOT_GRANT|"))==16&&replies.Count(l=>l.StartsWith("LOOT_DENY|"))==1,"independent host cap");
        if(row=="TxRecut")
        {
            CloseWire();OpenWire();PumpGame();
            Incoming(server,requests[0]);
            Want(Outbound(server).Single().EndsWith("|pickup|cut"),"old grant not sealed at RECUT");
            NextClaim();
            return;
        }
        clockMs=29999;Want(Outbound(server).Length==0,"early timeout");
        clockMs=30000;
        var expired=new List<string>();
        for(int i=0;i<4;i++){var frame=Outbound(server);Want(frame.Length<=8,"quarantine frame limit");expired.AddRange(frame);}
        Want(expired.Count==16&&expired.All(l=>l.StartsWith("LOOT_QUARANTINE|")),"30s quarantine");
        Incoming(peer,expired.ToArray());Incoming(peer,replies.Where(l=>l.StartsWith("LOOT_GRANT|")).ToArray());
        Want(hostCalls+clientCalls==0,"expired permission executed");
        if(row=="TxTimeout"){NextClaim();return;}
        Me(server); for(int i=0;i<257;i++)Init(server.Native,GoldAt(8,1));
        var off=Outbound(server);
        Want(off.Length==1&&off[0].StartsWith("LOOT_OFF|"),"overflow emits a single OFF");
        Incoming(peer,off);for(int i=0;i<80;i++)WireTurn();
        Want(SharedLootRun.Gate==null&&peer.Native.Hooks.Count==0&&peer.Net.CurrentPairLink!=null,"sticky off releases gateway");
        Console.WriteLine("OBSERVED 16/17 sender and host cap, 29999/30000 ms, eight writes/frame, 16 quarantines, late native=0, 257 => one OFF");

        void NextClaim()
        {
            Me(peer);TouchMoney(peer,Living().OfType<GoldOre>().Single());
            var next=Outbound(peer);
            Want(next.Length==1 && next[0].StartsWith("LOOT_CLAIM|"),"guest slots lost after 16 quarantines");
            Incoming(server,next);
            var issued=Outbound(server);
            Want(issued.Length==1 && issued[0].StartsWith("LOOT_GRANT|"),"host slots lost after 16 quarantines");
            Incoming(peer,issued);
            for(int i=0;i<6;i++)WireTurn();
            Want(clientCalls==1 && server.Channel.Ledger.Balance==1,"next pickup must settle once");
            Console.WriteLine("OBSERVED 16 quarantines, next guest pickup granted and paid once");
        }
    }

    static void LocalSale(Seat owner)
    {
        Me(owner);
        var drop=(ItemDrop)HostDrop(SliceKind.Equipment);
        PairNativeFixture.Set(drop,false,"isNew");Sell(drop,30);
        Call(owner.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),drop);
        Want(!owner.Native.TryOccurrence(drop,out _),"expected a personal source");
        Activate(owner,drop,true,null);
        var coins=Living().OfType<GoldOre>().ToArray();
        Want(drop.destroyed && coins.Length==6 && Money==0,"local recycle witness");
        var pick=(Hook_GoldOre.hook_pickUp)pairHooks["Hook_GoldOre.pickUp"];
        foreach(var coin in coins){pick((g,h)=>NativeAdd(h,g.value),coin,Me(owner));KillAt(owner,coin);}
        Want(Money==30 && coins.All(c=>c.destroyed),"unpaired recycle coins could not be collected locally");
        for(int i=0;i<8;i++)WireTurn();
        Want(server.Channel.Ledger.Balance==30 && Me(peer)!=null && Money==30,"local sale did not settle once");
        Me(server);var later=GoldAt(30,2);Init(server.Native,later);
        Want(server.Native.TryOccurrence(later,out _),"sale bracket leaked into ordinary gold");
        Console.WriteLine("OBSERVED unbound sale, six local coins, bank +30 once, next world coin still shared");
    }

    static void LostPickupReceipt()
    {
        Me(server);var coin=GoldAt(30,11);Init(server.Native,coin);
        PumpGame();Me(peer);
        TouchMoney(peer,Living().OfType<GoldOre>().Single());
        var claim=Outbound(peer).Single();Incoming(server,claim);
        var grant=Outbound(server).Single();var g=grant.Split('|');
        Want(g[0]=="LOOT_GRANT","expected host reservation");
        Incoming(server,claim.Substring(0,claim.Length-1)+"R",claim.Replace("|p:","|h:"));
        var wrongLease=g[3].Substring(0,g[3].LastIndexOf(':'))+":L99";
        Incoming(server,$"LOOT_DONE|{g[1]}|{g[2]}|{wrongLease}|applied|11|0|0");
        Want(Outbound(server).Length==0&&hostCalls+clientCalls==0,"changed terms/role/lease accepted");
        int before=Money;
        Incoming(peer,grant);var done=Outbound(peer).Single();
        Want(done.EndsWith("|applied|11|0|0")&&Money==before+11,"native picker did not pay");
        Me(server);SharedLootRun.CommitExit(server.Net); // DONE is still in flight
        Incoming(server,claim,done);
        var terminal=Outbound(server);
        Want(terminal.Length==2&&terminal[0]==terminal[1]&&terminal[0].StartsWith("LOOT_QUARANTINE|")&&
            terminal[0].EndsWith("|pickup|cut"),"closed requests did not replay the same quarantine");
        Incoming(peer,terminal);Incoming(peer,grant);
        var duplicate=Outbound(peer).Single();Want(duplicate==done,"grant replay changed the original native witness");
        Incoming(server,duplicate);
        Want(Outbound(server).Single()==terminal[0]&&server.Channel.Ledger.Balance==0&&hostCalls==0&&clientCalls==1,
            "uncertain pickup was executed/credited twice");
        Console.WriteLine("OBSERVED changed request/role/lease ignored; DONE lost after native=11; cut CLAIM/DONE replay one quarantine, bank=0 calls=0/1");
    }

    static void DeferredPartner()
    {
        foreach(bool expires in new[]{false,true}){
            var h=Me(server);var cell=CellAt(9);PairNativeFixture.Set(cell,5,"value");Init(server.Native,cell);
            PumpGame();var p=Me(peer);int before=p.cells,awards=partners,hostBefore=h.cells;
            TouchCell(server,cell);var commit=Outbound(server).Single(l=>l.StartsWith("LOOT_COMMIT|"));
            SeatOn(peer);peer.Player=null;PairNativeFixture.Set<Hero>(game,null,"hero");
            Deliver(peer,new[]{commit,commit});
            Want(FrameLines(peer).Length==0&&p.cells==before&&h.cells==hostBefore+5,"missing partner ran native");
            if(expires)clockMs+=30000;
            string terminal;
            if(expires){
                // The delivery is closed for good. The total that follows it pays the late partner, once.
                var rows=Outbound(server);
                Want(rows.Length==2&&rows[0].EndsWith("|cells|timeout")&&rows[1].StartsWith("LOOT_SHARE|"),"expired partner not quarantined");
                Deliver(peer,new[]{rows[0],commit});
                Me(peer);
                Want(FrameLines(peer).Length==0&&partners==awards&&p.cells==before,"quarantined delivery retried");
                Deliver(peer,new[]{rows[1],rows[1]});
                Want(FrameLines(peer).Length==0&&FrameLines(peer).Length==0&&partners==awards+1&&p.cells==before+5,"late partner not paid once");
                Deliver(peer,new[]{commit,rows[1]});FrameLines(peer);
                Want(partners==awards+1&&p.cells==before+5,"late partner paid again");
                terminal=rows[0].Split('|')[0]+"+"+rows[1].Split('|')[0];
            }else{
                Me(peer);var ack=FrameLines(peer).Single();Incoming(server,ack,ack);
                Incoming(peer,commit);var replay=Outbound(peer).Single();
                Want(ack==replay&&ack.EndsWith("|cells|applied")&&partners==awards+1&&p.cells==before+5,"deferred delivery duplicated");
                terminal=ack.Split('|')[0];
            }
            Console.WriteLine($"OBSERVED partner absent expires={expires} delta={p.cells-before} native={partners-awards} terminal={terminal}");
        }
    }

    static void DualChoiceIdentity()
    {
        PumpGame(); PublishWeapons(1);var source=Replicas().Single();var hero=Me(peer);
        var one=NewMockItem(PairNativeFixture.Text("BroadSword"),null);
        var two=NewMockItem(PairNativeFixture.Text("Shield"),null);
        Append(hero.inventory.items,one);Append(hero.inventory.items,two);
        PairNativeFixture.Set(source.item,410,"__uid");
        int mark=Mark();Activate(peer,source,false,(_,_)=>{});
        var stale=NewMockItem(PairNativeFixture.Text("Shield"),null);
        PairNativeFixture.Set(stale,source.item.HashlinkPointer.ToInt32(),"pointer");PairNativeFixture.Set(stale,409,"__uid");
        AfterPick(peer,hero,stale);
        Want(I(Since(mark).Last(),"Intent")==0,"different item UID consumed the live intent");
        SharedLootRun.Frame();var e1=Eject(peer,hero,one);var e2=Eject(peer,hero,two);
        CompletePick(peer,source,hero,source.item);
        var records=Since(mark);var pick=records.Single(x=>S(x,"Entry")=="Pick"&&I(x,"Intent")!=0);
        var ejections=records.Where(x=>S(x,"Entry")=="Eject").ToArray();
        Want(ejections.Length==2&&I(pick,"Intent")>0,"two ejections");
        for(int i=0;i<2;i++)Want(I(ejections[i],"Intent")==I(pick,"Intent")&&I(ejections[i],"Link")==I(pick,"Order")&&
            I(ejections[i],"Ordinal")==i&&(IntPtr)P(W(ejections[i]),"Ejected")==(i==0?e1:e2).HashlinkPointer,"missing choice ordinal "+i);
        Console.WriteLine("OBSERVED dual ejections=2 ordinals=0,1 exactActors=True oneParent=True");
    }

    static bool cooldown,scoring,training,sellable=true,useful=true;
    public static bool CooldownValue(int __0,ref bool __result){Want(__0==425721856,"wrong pinned cooldown");__result=cooldown;return false;}
    public static bool UsefulValue(ref bool __result){__result=useful;return false;}
    public static bool SaleValue(ref bool __result){__result=sellable;return false;}
    public static bool ScoreValue(ref bool __result){__result=scoring;return false;}
    public static bool TrainingValue(ref bool __result){__result=training;return false;}
    static void ActivationPredicates()
    {
        Props(typeof(Entity),"life cd");Props(typeof(ItemDrop),"pickLocked");Props(typeof(Cooldown),"fastCheck");
        Stub(typeof(dc.haxe.ds.IntMap),"exists",typeof(SharedLootFix1),nameof(CooldownValue));
        Stub(typeof(InventItem),"isUsefulFor",typeof(SharedLootFix1),nameof(UsefulValue));
        Stub(typeof(InventItem),"canBeSold",typeof(SharedLootFix1),nameof(SaleValue));
        Stub(typeof(dc.pr.Game),"isScoring",typeof(SharedLootFix1),nameof(ScoreValue));
        Stub(typeof(dc.pr.Game),"isTraining",typeof(SharedLootFix1),nameof(TrainingValue));
    }
    static void ActivationRefusals()
    {
        ActivationPredicates();
        var hostItem=PublishWeapons(1).Single();var drop=Replicas().Single();
        var cd=Blank<Cooldown>();PairNativeFixture.Set(cd,Blank<dc.haxe.ds.IntMap>(),"fastCheck");
        PairNativeFixture.Set(drop,cd,"cd");PairNativeFixture.Set(drop,1,"life");
        SeatOn(peer);var map=level.map;var original=map.id;
        var cases=new (string Name,bool Long,Action Set,Action Unset)[]{
            ("destroyed",false,()=>Dead.Add(drop),()=>Dead.Remove(drop)),
            ("dead",false,()=>PairNativeFixture.Set(drop,0,"life"),()=>PairNativeFixture.Set(drop,1,"life")),
            ("locked",false,()=>PairNativeFixture.Set(drop,true,"pickLocked"),()=>PairNativeFixture.Set(drop,false,"pickLocked")),
            ("cooldown",false,()=>cooldown=true,()=>cooldown=false),
            ("not useful",false,()=>useful=false,()=>useful=true),
            ("sale denied",true,()=>PairNativeFixture.Set(drop,false,"allowSale"),()=>PairNativeFixture.Set(drop,true,"allowSale")),
            ("unsaleable",true,()=>sellable=false,()=>sellable=true),
            ("scoring",true,()=>scoring=true,()=>scoring=false),
            ("training",true,()=>training=true,()=>training=false),
            ("RichterCastle",true,()=>PairNativeFixture.Set(map,PairNativeFixture.Text("RichterCastle"),"id"),()=>PairNativeFixture.Set(map,original,"id"))};
        foreach(var c in cases){
            var hero=Me(peer);int before=Mark();int feedback=0;
            c.Set();
            TwinCells.Pairs.PairNativeDrops.ActivateItem((_,_,_)=>feedback++,drop,hero,c.Long);
            c.Unset();
            var receipt=Since(before).Single();
            Want(feedback==1 && S(W(receipt),"Kind")=="NoEffect" && I(receipt,"Intent")==0 && Outbound(peer).Length==0,
                "reservation before native early return "+c.Name+" "+Show(receipt));
        }
        Want(server.Native.TryOccurrence(hostItem,out var id)&&server.Channel.Ledger.TryGet(id,out var entry)&&
            entry.State==LootState.Available&&entry.Revision==1&&server.Channel.Ledger.RequestCount==0,"early return touched host ledger");
        Console.WriteLine($"OBSERVED native activation early returns={cases.Length} receipts=NoEffect intents=0 claims=0 revision=1");
    }

    static readonly dc._Main menuClass=Blank<dc._Main>();
    static readonly dc.Main menuOwner=Blank<dc.Main>();
    static dc.ui.ReplaceSingleItem openMenu;
    static bool synchronousChoice;
    static int equipmentNative;
    public static bool MainClass(ref dc._Main __result){__result=menuClass;return false;}
    public static bool MainObject(ref dc.Main __result){__result=menuOwner;return false;}
    public static bool DestroyMenu(dc.libs.Process __instance){PairNativeFixture.Set(__instance,true,"destroyed");return false;}

    public static bool SaleAmount(InventItem __instance,ref int __result){__result=PairNativeFixture.Get<int>(__instance,"sellValue");return false;}

    public static bool ResumeGame(dc.pr.Game __instance) { __instance.wasModalPause=false; return false; }

    static void SetupEquipment()
    {
        ActivationPredicates();
        Stub(typeof(InventItem),"getSellValue",typeof(SharedLootFix1),nameof(SaleAmount));
        Props(typeof(dc.libs.Process),"children");
        Props(typeof(dc.ui.ReplaceSingleItem),"source item endCb");
        Stub(typeof(dc.ui.Process),"get_Class",typeof(SharedLootFix1),nameof(MenuProcess));
        Props(typeof(dc.ui._Process),"ALL");
        pickerMenuClass=Blank<dc.ui._Process>();
        PairNativeFixture.Set(pickerMenuClass,Blank<ArrayObj>(),"ALL");
        Stub(typeof(dc.Main),"get_Class",typeof(SharedLootFix1),nameof(MainClass));
        Stub(typeof(dc._Main),"get_ME",typeof(SharedLootFix1),nameof(MainObject));
        Stub(typeof(dc.libs.Process),"destroy",typeof(SharedLootFix1),nameof(DestroyMenu));
        Stub(typeof(dc.pr.Game),"resume",typeof(PairNativeFixture),nameof(PairNativeFixture.Skip));
        Hooks.Patch(AccessTools.Method(typeof(ItemDrop),"onActivate"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(GrantedItem)));
        PairNativeFixture.Set(menuOwner,Blank<dc.hl.types.ArrayObj>(),"children");
    }

    static void ReadyItem(ItemDrop drop)
    {
        var cd=Blank<Cooldown>();PairNativeFixture.Set(cd,Blank<dc.haxe.ds.IntMap>(),"fastCheck");
        PairNativeFixture.Set(drop,cd,"cd");PairNativeFixture.Set(drop,1,"life");Sell(drop,30);
    }

    public static bool GrantedItem(ItemDrop __instance,Hero __0,bool __1)
    {
        TwinCells.Pairs.PairNativeDrops.ActivateItem((d,h,lp)=>{
            equipmentNative++;
            if(lp){RecycleNative(activeSeat,d,h);return;}
            if(synchronousChoice){
                Append(h.inventory.items,d.item);KillAt(activeSeat,d);
                ((Hook_Hero.hook_onAfterPickItem)activeSeat.Hooks["Hook_Hero.onAfterPickItem"])((_,_)=>{},h,d.item);
                return;
            }
            openMenu=Blank<dc.ui.ReplaceSingleItem>();PairNativeFixture.Set(openMenu,d,"source");
            PairNativeFixture.Set(openMenu,d.item,"item");Append(menuOwner.children,openMenu);
        },__instance,__0,__1);
        return false;
    }

    static void ContactItem(ItemDrop drop,Hero hero,bool recycle) =>
        TwinCells.Pairs.PairNativeDrops.ActivateItem((_,_,_)=>throw new Exception("equipment ran before host grant"),drop,hero,recycle);

    static void EquipmentTransactions(bool hostPicks)
    {
        var picker=hostPicks?server:peer;
        var other=hostPicks?peer:server;
        if (!hostPicks)
        {
            var guest=Me(peer);
            var early=(ItemDrop)HostDrop(SliceKind.Equipment);
            PairNativeFixture.Set(early,++mintedUid,"__uid");
            PairNativeFixture.Set(early,true,"initDone");
            ReadyItem(early);
            peer.Native.StartScan(level);
            Want(early.initDone && early.isNew && peer.Native.Enabled && !peer.Native.StockAtActivation(early)
                && !peer.Native.TryOccurrence(early,out _),"fresh guest floor weapon awaiting scan");
            int calls=0;
            void Activate() => PairNativeDrops.ActivateItem((_,_,_)=>calls++,early,guest,false);
            Activate();
            Console.WriteLine($"L09 guest before scan native={calls}");
            Want(calls==0,"unbound fresh equipment may not bypass the host during scan");
            PairNativeFixture.Set(early,false,"isNew");
            Activate();
            Want(calls==1,"ordinary equipment ejection remains personal");
            early.destroy();
            for(int frame=0;!peer.Native.AdvanceScan(long.MaxValue);frame++)
                Want(frame<8,"equipment scan did not finish");
        }
        var sources=PublishWeapons(3);
        var replicas=Replicas();
        foreach(var d in sources.Concat(replicas))ReadyItem(d);
        var picks=hostPicks?sources:replicas;
        var others=hostPicks?replicas:sources;
        var hero=Me(picker);
        string Id(Seat s,Entity a){Want(s.Native.TryOccurrence(a,out var id),"missing occurrence");return id;}
        string id=Id(picker,picks[0]);
        var transcript=new List<string>();
        void Pump(){
            for(int i=0;i<6;i++){
                var fromHost=Outbound(server);transcript.AddRange(fromHost);Incoming(peer,fromHost);
                var fromPeer=Outbound(peer);transcript.AddRange(fromPeer);Incoming(server,fromPeer);
            }
        }
        // Both intents reach the authority while the first choice is still open.
        ContactItem(picks[0],Me(picker),false);
        if(!hostPicks)Incoming(server,Outbound(peer));
        ContactItem(others[0],Me(other),true);
        Pump();
        Want(openMenu!=null && equipmentNative==1 && server.Channel.Ledger.TryGet(id,out var reserved) &&
            reserved.State==LootState.Reserved,"contended async choice");
        Me(picker);AfterPick(picker,hero,picks[0].item); // pinned false branch calls onAfterPickItem
        Pump();Want(server.Channel.Ledger.TryGet(id,out var ready) && ready.State==LootState.Available && ready.Revision==3 &&
            !picks[0].destroyed && !Holds(hero,picks[0].item),"proved cancellation and revision");
        InventItem Shield(){
            var item=NewMockItem(PairNativeFixture.Text("Shield"),null);
            PairNativeFixture.Set(item,Blank<dc.hl.types.ArrayObj>(),"affixes");
            PairNativeFixture.Set(item,Blank<dc.hl.types.ArrayObj>(),"inactiveAffixes");
            return item;
        }
        var old1=Shield();var old2=Shield();
        Append(hero.inventory.items,old1);Append(hero.inventory.items,old2);
        Me(picker);ContactItem(picks[0],hero,false);Pump();Me(picker);
        ItemDrop one=null,two=null;
        ((dc.ui.Hook_ReplaceSingleItem.hook_onValidate)picker.Hooks["Hook_ReplaceSingleItem.onValidate"])(m=>{
            one=Eject(picker,hero,old1);two=Eject(picker,hero,old2);
            CompletePick(picker,picks[0],hero,picks[0].item);
        },openMenu);
        Want(one!=two && !Holds(hero,old1) && !Holds(hero,old2) && Holds(hero,picks[0].item),"native swap");
        var findSlot=AccessTools.Method(typeof(SharedLootRun),"FindItem").CreateDelegate<Func<IntPtr,int,int>>(picker.Run);
        int IntentSlot()=>findSlot(picks[0].item.HashlinkPointer,picks[0].item.__uid);
        if(!hostPicks){
            Want(IntentSlot()>=0,"native completion released the equipment intent before COMMIT");
            var issued=Outbound(peer);transcript.AddRange(issued);
            Want(issued.Length==3 && issued[0].StartsWith("LOOT_OFFER|") && issued[1].StartsWith("LOOT_OFFER|") &&
                issued[2].EndsWith("|applied|0|0|2"),"ordered children and DONE");
            var foreignLease=issued[0].Split('|');
            foreignLease[3]=foreignLease[3][..foreignLease[3].LastIndexOf(':')]+":L9999";
            var cashOnPickup=issued[0].Split('|');
            cashOnPickup[5]=((int)SliceKind.Gold).ToString();cashOnPickup[8]="5.0";
            Incoming(server,issued[1],string.Join("|",foreignLease),string.Join("|",cashOnPickup),
                issued[0].Replace("|p:","|h:"),issued[0],issued[0],issued[1]);
            Want(Outbound(server).Length==0,"child was published before parent commit");
            Incoming(server,issued[2]);
        }
        var firstPublication=Outbound(server);transcript.AddRange(firstPublication);
        Want(firstPublication.Count(l=>l.StartsWith("LOOT_COMMIT|"))==1 &&
            firstPublication.Count(l=>l.StartsWith("LOOT_SPAWN|"))==2,"committed parent and both child echoes");
        // Apply just the parent. Its two echoes are still in flight when the client cuts.
        Incoming(peer,firstPublication[0]);Me(picker);
        Want(IntentSlot()<0,"COMMIT retained the completed equipment intent");
        CloseWire();OpenWire();PumpGame();
        Incoming(peer,firstPublication);Pump();
        Want(server.Channel.Ledger.TryGet(id,out var paid)&&paid.State==LootState.Claimed &&
            equipmentNative==2 && !Holds(Me(other),picks[0].item),"one picker owns the item");
        string first=Id(picker,one), second=Id(picker,two);
        Want(first!=second,"coincident ejections shared an ID");
        Me(picker);Want(ReferenceEquals(one,picker.Native.ActorFor(first)) && ReferenceEquals(two,picker.Native.ActorFor(second)),"staged actor identity");

        var childLines=transcript.Where(l=>l.StartsWith("LOOT_SPAWN|")).ToArray();
        Want(childLines.Length==2,"two child publications");
        var original=transcript.Where(l=>l.StartsWith("LOOT_OFFER|")).ToArray();
        if(original.Length>0)Incoming(server,original);
        Incoming(peer,childLines);Pump();
        Want(ReferenceEquals(one,picker.Native.ActorFor(first)) && ReferenceEquals(two,picker.Native.ActorFor(second)) &&
            !one.destroyed&&!two.destroyed && equipmentNative==2,"replay duplicated native swap");

        Me(picker);var spare=Shield();Append(hero.inventory.items,spare);
        var backpack=Eject(picker,hero,spare);
        if(!hostPicks){
            var offer=Outbound(peer).Single();Incoming(server,offer);
            var lost=Outbound(server).Single();Want(lost.StartsWith("LOOT_SPAWN|"),"missing independent echo");
            CloseWire();OpenWire();PumpGame();Incoming(peer,lost);
        }
        Pump();
        string independent=Id(picker,backpack);
        Want(independent!=first && independent!=second && ReferenceEquals(backpack,picker.Native.ActorFor(independent)),"unparented native swap");

        Me(picker);int before=Money;ContactItem(picks[1],hero,true);
        GoldOre[] coins;
        if(!hostPicks){
            Incoming(server,Outbound(peer));Incoming(peer,Outbound(server));Me(peer);
            coins=Living().OfType<GoldOre>().ToArray();
            Want(coins.Length==6 && picks[1].destroyed && Money==before,"unpaid physical coins");
            foreach(var coin in coins)TouchMoney(peer,coin);
            Want(coins.All(c=>!c.destroyed && !peer.Native.TryOccurrence(c,out _)) && Money==before,"early contacts escaped staging");
            var offered=Outbound(peer);transcript.AddRange(offered);
            var high=offered[0].Split('|');high[8]="31.0";
            var combo=offered[0].Split('|');combo[8]="5.1";
            Incoming(server,offered[1],string.Join("|",high),string.Join("|",combo));
            Incoming(server,offered);
            var published=Outbound(server);transcript.AddRange(published);Incoming(peer,published);Me(peer);
        }else{
            Pump();Me(picker);coins=Living().OfType<GoldOre>().ToArray();
        }
        Want(picks[1].destroyed && Money==before && equipmentNative==3,"recycle witness");
        Want(coins.Length==6 && coins.All(c=>ReferenceEquals(c,picker.Native.ActorFor(Id(picker,c)))),"exact recycle actors");
        if(hostPicks)foreach(var c in coins)TouchMoney(picker,c);
        Pump();Want(Money==before+30 && server.Channel.Ledger.Balance==30,"coins settled once");
        var allOffers=transcript.Where(l=>l.StartsWith("LOOT_OFFER|")).Distinct().ToArray();
        if(allOffers.Length>0)Incoming(server,allOffers);
        Pump();Want(server.Channel.Ledger.Balance==30,"offer replay credited recycled coins");

        CloseWire();OpenWire();PumpGame();
        Want(ReferenceEquals(one,picker.Native.ActorFor(first)) && ReferenceEquals(two,picker.Native.ActorFor(second)) &&
            ReferenceEquals(backpack,picker.Native.ActorFor(independent)) && equipmentNative==3,"recut replaced exact child actor");
        Me(picker);ContactItem(picks[2],hero,false);Pump();
        var expiring=openMenu;
        Want(ReferenceEquals(expiring.source,picks[2]) && !expiring.destroyed && equipmentNative==4,
            $"timeout setup native={equipmentNative} currentMenu={ReferenceEquals(expiring.source,picks[2])} sourceDestroyed={picks[2].destroyed} recent={string.Join(",",transcript.TakeLast(5))}");
        clockMs=30000;Pump();Me(picker);
        int late=0;
        ((dc.ui.Hook_ReplaceSingleItem.hook_onValidate)picker.Hooks["Hook_ReplaceSingleItem.onValidate"])(_=>late++,expiring);
        Want(expiring.destroyed && late==0 && !Holds(hero,picks[2].item), $"expired menu destroyed={expiring.destroyed} validation={late} inventory={Holds(hero,picks[2].item)} recent={string.Join(",",transcript.TakeLast(3))}");
        if(original.Length>0){
            Me(server);SharedLootRun.CommitExit(server.Net);Incoming(server,original[0]);
            var echo=Outbound(server);
            Want(echo.Length==1 && echo[0].Contains(first),"closed-scope child receipt");
        }
        Console.WriteLine($"OBSERVED picker={(hostPicks?"host":"client")} race=one cancelRev=3 swaps=2 exactActors=2 independent=1 recycleCoins=6 bank=30 replay=once recut=stable lateValidation=0");
    }

    static void MeasureGemCut()
    {
        PumpGame();
        var native=peer.Native;
        Me(peer);
        foreach(var op in new[]{"add_","remove_"})
            Hooks.Patch(typeof(Hook_Gem).GetMethod(op+"pickUpByEntity"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(RecordPlayHook)));
        var guard=(Action<Entity,bool>)AccessTools.Method(typeof(NativeLoot),"GuardGem").CreateDelegate(typeof(Action<Entity,bool>),native);
        foreach(int count in new[]{2,32,128,4096}){
            var gems=new List<Gem>(count);
            for(int i=0;i<count;i++){
                var gem=Blank<Gem>();
                PairNativeFixture.Set(gem,++mintedUid,"__uid");
                PairNativeFixture.Set(gem,47,"value");
                gems.Add(gem);
            }
            var times=new List<double>();
            for(int run=-2;run<21;run++){
                native.Enabled=true;native.LiveLevel=level;
                foreach(var gem in gems)guard(gem,true);
                long t=Stopwatch.GetTimestamp();
                native.Close();
                double us=(Stopwatch.GetTimestamp()-t)*1e6/Stopwatch.Frequency;
                if(count>32){
                    var collector=(Hook_Gem.hook_pickUpByEntity)peer.Hooks["Hook_Gem.pickUpByEntity"];
                    int observed=-1;
                    collector((g,_)=>observed=g.value,gems[count-1],null);
                    Want(observed==0,"retired generation paid an enemy");
                    if(run==-1){
                        native.Enabled=true;native.LiveLevel=level;
                        guard(gems[count-2],true);
                        while(!native.DisposalComplete)native.AdvanceDisposal(long.MaxValue);
                        collector((g,_)=>observed=g.value,gems[count-2],null);
                        Want(observed==47,"recut cleared a newly admitted gem");
                        native.Close();
                    }
                }
                while(!native.DisposalComplete)native.AdvanceDisposal(long.MaxValue);
                Want(gems.All(g=>g.value==0),"retired gem field after disposal");
                if(run>=0)times.Add(us);
            }
            times.Sort();
            Console.WriteLine(FormattableString.Invariant($"GEMCUT count={count} medianUs={times[10]:F3} p95Us={times[19]:F3} maxUs={times[20]:F3} samples=21"));
            foreach(var gem in gems)KillAt(peer,gem);
        }
    }

    static void MeasureClaims(bool profile)
    {
        const int count=24;
        foreach(var (role,seat) in new[]{("host",server),("client",peer)}){
            Me(seat);
            long start=Stopwatch.GetTimestamp();
            do {for(int i=0;i<10000;i++)SharedLootRun.Frame();}
            while(Stopwatch.GetElapsedTime(start).TotalSeconds<15);
            Want(seat.Channel.Settled && !seat.Channel.Faulted && Outbound(seat).Length==0,"traffic on idle "+role);
            Console.WriteLine($"IDLE candidate {role} seconds=15 lootLines=0");
        }
        void Frames(string floor)
        {
            foreach(var (role,seat) in new[]{("host",server),("client",peer)}){
                Me(seat);
                long start=Stopwatch.GetTimestamp();
                do {for(int i=0;i<25000;i++)SharedLootRun.Frame();}
                while(Stopwatch.GetElapsedTime(start).TotalSeconds<2);
                Cost($"candidate frame {role} {floor}",SharedLootRun.Frame,100000);
            }
        }
        Frames("empty");
        var dispatch=AccessTools.Method(typeof(NetNode),"DispatchTransportLine");
        var readers=new[]{dispatch.CreateDelegate<Func<string,int?,object,ValueTask>>(server.Net),
            dispatch.CreateDelegate<Func<string,int?,object,ValueTask>>(peer.Net)};
        var goldWrapper=(Hook_GoldOre.hook_pickUp)pairHooks["Hook_GoldOre.pickUp"];
        var cellWrapper=(Hook_GenericCell.hook_pickUp)pairHooks["Hook_GenericCell.pickUp"];
        Hook_GoldOre.orig_pickUp outsideGold=(_,_)=>throw new Exception("gold native ran before grant");
        Hook_GenericCell.orig_pickUp outsideCell=(_,_)=>throw new Exception("cell native ran before grant");
        synchronousChoice=true;
        foreach(string kind in new[]{"gold","cell","equipment"})
        foreach(bool hostPicks in new[]{true,false}){
            bool cells=kind=="cell", equipment=kind=="equipment";
            var hTimes=new List<double>();var pTimes=new List<double>();var hBytes=new List<double>();var pBytes=new List<double>();
            var picker=hostPicks?server:peer;
            for(int batch=-1;batch<7;batch++){
                Me(server);
                for(int i=0;i<count;i++){
                    if(equipment){
                        var drop=(ItemDrop)HostDrop(SliceKind.Equipment);
                        PairNativeFixture.Set(drop,++mintedUid,"__uid");ReadyItem(drop);
                        Call(server.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),drop);
                    }else Init(server.Native,cells?(Entity)CellAt(30+i):GoldAt(30+i,11));
                }
                int spawns=0,spawnBytes=0;
                for(int frame=0;frame<512&&spawns<count;frame++){
                    var records=Outbound(server);
                    foreach(var line in records.Where(s=>s.StartsWith("LOOT_SPAWN|"))){spawns++;spawnBytes+=line.Length+1;}
                    Incoming(peer,records);Incoming(server,Outbound(peer));
                }
                Want(spawns==count,"missing published "+kind);
                if(equipment){
                    Me(peer);foreach(var drop in Living().OfType<ItemDrop>())ReadyItem(drop);
                }
                Me(picker);
                var actors=Living().Where(e=>equipment?e is ItemDrop:cells?e is GenericCell:e is GoldOre).ToArray();
                Want(actors.Length==count,"benchmark floor "+kind);
                var ticks=new long[2];var bytes=new long[2];int traffic=0,lines=0;
                var phaseTicks=new long[2,4];var phaseBytes=new long[2,4];
                long t0=0,b0=0;
                void StartPhase(){t0=Stopwatch.GetTimestamp();b0=GC.GetAllocatedBytesForCurrentThread();}
                void EndPhase(int seat,int phase){
                    long t=Stopwatch.GetTimestamp(), b=GC.GetAllocatedBytesForCurrentThread();
                    phaseTicks[seat,phase]+=t-t0;phaseBytes[seat,phase]+=b-b0;t0=t;b0=b;
                }
                void Charge(int seat,Action op){
                    long b=GC.GetAllocatedBytesForCurrentThread(),t=Stopwatch.GetTimestamp();
                    op();ticks[seat]+=Stopwatch.GetTimestamp()-t;bytes[seat]+=GC.GetAllocatedBytesForCurrentThread()-b;
                }
                void Relay(Seat from,Seat to,bool flush){
                    var records=readWire(from==server).Where(l=>l.StartsWith("LOOT_")).ToArray();
                    Want(records.Length==1 || records.Length==2 && records[0].StartsWith("LOOT_COMMIT|") &&
                        records[1].StartsWith("LOOT_WALLET|"),"transaction or ordered COMMIT/WALLET");
                    foreach(var line in records){lines++;traffic+=line.Length+1;}
                    int n=to==server?0:1;Me(to);
                    Charge(n,()=>{
                        if(profile)StartPhase();
                        foreach(var line in records)
                        {
                            readers[n](line,to==server?2:1,to==server?socketPeer:null).GetAwaiter().GetResult();
                            if(profile)EndPhase(n,1);
                            Want(to.Net.RunOneReceive(false)==line,"transaction drain");
                            if(profile)EndPhase(n,2);
                        }
                        if(flush){SharedLootRun.Frame();if(profile)EndPhase(n,3);}
                    });
                }
                foreach(var actor in actors){
                    var hero=Me(picker);
                    var destroy=(Hook_Entity.hook_destroy)picker.Hooks["Hook_Entity.destroy"];
                    Charge(hostPicks?0:1,()=>{
                        if(profile)StartPhase();
                        if(actor is ItemDrop item)ContactItem(item,hero,false);
                        else{
                            if(actor is GoldOre coin)goldWrapper(outsideGold,coin,hero);
                            else cellWrapper(outsideCell,(GenericCell)actor,hero);
                            destroy(e=>e.destroy(),actor);
                        }
                        if(profile)EndPhase(hostPicks?0:1,0);
                        SharedLootRun.Frame();
                        if(profile)EndPhase(hostPicks?0:1,3);
                    });
                    if(!hostPicks){Relay(peer,server,true);Relay(server,peer,true);Relay(peer,server,true);}
                    Relay(server,peer,cells&&hostPicks);
                    if(cells&&hostPicks)Relay(peer,server,false);
                    if(equipment){Want(Holds(hero,((ItemDrop)actor).item),"measured equip missing");Remove(hero,((ItemDrop)actor).item);}
                }
                if(batch<0)continue;
                if(profile)for(int s=0;s<2;s++)for(int k=0;k<4;k++)Console.WriteLine(FormattableString.Invariant($"PHASE {kind} hp={hostPicks} peer={s} phase={k} batch={batch} us={phaseTicks[s,k]*1e6/Stopwatch.Frequency/count:F3} B={(double)phaseBytes[s,k]/count:F1}"));
                hTimes.Add(ticks[0]*1e6/Stopwatch.Frequency/count);pTimes.Add(ticks[1]*1e6/Stopwatch.Frequency/count);
                hBytes.Add((double)bytes[0]/count);pBytes.Add((double)bytes[1]/count);
                if(batch==6)Console.WriteLine(FormattableString.Invariant($"TRAFFIC {kind} hostPicker={hostPicks} records={lines/count} claimBytes={(double)traffic/count:F1} spawnBytes={(double)spawnBytes/count:F1} totalBytesIncludingLF={(double)(traffic+spawnBytes)/count:F1}"));
            }
            double Median(List<double> series){series.Sort();return series[3];}
            Console.WriteLine(FormattableString.Invariant($"CLAIM {kind} hostPicker={hostPicks} hostUs={Median(hTimes):F3} clientUs={Median(pTimes):F3} hostB={Median(hBytes):F1} clientB={Median(pBytes):F1} batches=7x{count}"));
            // Nearest-rank p95 of the same seven batch means. Reporting is outside Charge.
            Console.WriteLine(FormattableString.Invariant($"P95 {kind} hostPicker={hostPicks} hostUs={hTimes[^1]:F3} clientUs={pTimes[^1]:F3} hostB={hBytes[^1]:F1} clientB={pBytes[^1]:F1} batches=7x{count}"));
        }
        Me(server);
        for(int i=0;i<128;i++)Init(server.Native,GoldAt(30+i,1));
        PumpGame();
        Frames("128 actors");
    }
}
