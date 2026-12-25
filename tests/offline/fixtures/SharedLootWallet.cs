using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using dc.en;
using dc.en.loot;
using dc.en.inter;
using dc.tool;
using dc.tool.weap;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using HarmonyLib;
using HaxeProxy.Runtime;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;

public static partial class SharedLootFix1
{
    static readonly Dictionary<Seat,int> hudMoney=new();
    public static bool ShowMoney(int __0) { hudMoney[activeSeat]=__0; return false; }
    static readonly Hook_Hero.orig_addMoney addNative = (hero,amount,_) => {
        game.data.money = Math.Max(0,game.data.money+amount);
        hero.hudSetMoney(game.data.money);
    };
    static void NativeAdd(Hero hero,int amount)
    {
        if (activeSeat.Hooks.TryGetValue("Hook_Hero.addMoney",out var handler))
            ((Hook_Hero.hook_addMoney)handler)(addNative,hero,amount,Ref<bool>.Null);
        else addNative(hero,amount,Ref<bool>.Null);
    }

    // One outer debit, including a nested negative addMoney from native code.
    static readonly Hook_Hero.orig_substractMoney debitNative = (hero,amount,_) => NativeAdd(hero,-amount);
    static void NativeSpend(Hero hero,int amount)
    {
        if (activeSeat.Hooks.TryGetValue("Hook_Hero.substractMoney",out var handler))
            ((Hook_Hero.hook_substractMoney)handler)(debitNative,hero,amount,Ref<bool>.Null);
        else debitNative(hero,amount,Ref<bool>.Null);
    }

    static void WalletCase(string row)
    {
        if (row=="TxWalletReconnect") { StartWalletReconnect(); return; }
        if (row=="TxWalletCosts") { MeasureWallet(); return; }
        if (row=="TxWalletDeathGold") { DeathGoldInASave(); return; }
        bool hostFirst = row=="TxWalletHost";
        var first = hostFirst ? server : peer;
        var second = hostFirst ? peer : server;
        var ledger = server.Channel.Ledger;
        int Wallet(Seat seat) { Me(seat); return Money; }
        void Both(int n) { Want(ledger.Balance==n && Wallet(server)==n && Wallet(peer)==n,
            $"expected {n}, bank={ledger.Balance}, host={Wallet(server)}, peer={Wallet(peer)}"); }

        Both(20);
        Want(hudMoney[peer]==20,"opening wallet did not refresh the remote HUD");
        Me(server); Init(server.Native,GoldAt(30,7)); SettleWallet();
        Me(first); TouchMoney(first,Living().OfType<GoldOre>().Single()); SettleWallet(); Both(27);
        NativeAdd(Me(first),2); NativeAdd(Me(first),3);
        var gain=Outbound(first);
        if(first==peer)
        {
            Want(gain.Length==1 && gain[0].EndsWith("|25"),"contiguous peer gains were not coalesced");
            Incoming(server,gain[0],gain[0],gain[0][..^2]+"23");
        }
        else Incoming(peer,gain);
        SettleWallet(); Both(32);
        NativeSpend(Me(first),24);
        NativeAdd(Me(second),-11);
        if(first==peer) { var spend=Outbound(peer).Single(); Incoming(server,spend,spend); }
        SettleWallet(); Both(0);
        Want(ledger.WalletRevision==(hostFirst?5:4),$"accepted changes and nested debit revision {ledger.WalletRevision}");
        long rev=ledger.WalletRevision;
        string scope=server.Channel.Scope;
        Incoming(server,$"LOOT_SPEND|{scope}|1|11");
        SettleWallet(); Both(0); Want(ledger.WalletRevision==rev,"duplicate clamped debit");
        // Positive native sources after a cut and the next debit must retain their order.
        CloseWire(); NativeAdd(Me(peer),9);NativeSpend(Me(peer),4);NativeAdd(Me(peer),2);
        OpenWire(); ReplayWallet(ledger,rev+3,7,hostFirst); Both(7);
        // Replay an absolute zero at its original revision after a newer bank.
        Incoming(peer,$"LOOT_WALLET|{scope}|1|0|20|20|0|0");
        Both(7);
        Me(server);
        var user=Blank<dc.User>();PairNativeFixture.Set(game,user,"user");user.deathMoney=37;
        PairNativeDrops.Ready(game,Me(server));
        var drop=Living().OfType<GoldOre>().Single(PairNativeDrops.OwnsActor);
        var hook=(Hook_GoldOre.hook_pickUp)pairHooks["Hook_GoldOre.pickUp"];
        hook((g,h)=>NativeAdd(h,g.value),drop,Me(server));
        Want(Money==44 && !PairNativeDrops.OwnsActor(drop),"PAIR reward/ticket");
        // DECISIONS O6: the gold of the last run goes into the one bank, once.
        SettleWallet();Both(44);
        NativeSpend(Me(server),36);SettleWallet();Both(8);
        CarryWalletToNextFloor(ledger);
        PersonalMoney(first);
        Both(12);
        PropMoneySources(first); // nuggets and gold piles are shared, see SharedLootMoney.cs
        Both(22);
        Want(hudMoney[server]==22 && hudMoney[peer]==22,"HUD disagrees with settled wallets");
        Console.WriteLine($"OBSERVED {row} New 20/73 -> 20/20, claimed 7, gain 5, nested/negative debit 24+11 -> 0, recut +9/-4/+2 -> 7, PAIR death 37 -> 44/44, spent 36 -> 8/8");
    }

    // The host takes the gold of the last run while a save is being settled. The save has it once, and so has the next Continue.
    static void DeathGoldInASave()
    {
        var user=SaveStandIns();
        user.deathMoney=37;
        PairNativeDrops.Ready(game,Me(server));
        var coin=Living().OfType<GoldOre>().Single(PairNativeDrops.OwnsActor);
        PairNativeIO.Save((_,_)=>throw new Exception("unsettled native save"),user,false);
        Me(server); SharedLootRun.Frame();
        Want(Get<bool>(Get<object>(server.Run,"candidate"),"closingSave") && retries==0,"the cut is not open yet");
        ((Hook_GoldOre.hook_pickUp)pairHooks["Hook_GoldOre.pickUp"])((g,h)=>NativeAdd(h,g.value),coin,Me(server));
        Want(Money==57 && user.deathMoney==0,"the coin did not pay the host");
        for(int n=0;n<64 && retries==0;n++) WireTurn();
        SettleWallet();
        int Wallet(Seat seat) { Me(seat); return Money; }
        int host=Wallet(server), guest=Wallet(peer);
        var pair=server.Pair; pair.Flush();
        var question=pair.Confirmation();
        pair.ConfirmPeer(pair.Players.Peer,pair.CoopId,9,123,question.Challenge,peer.Pair.FrozenHero(question).Encode());
        pair.Flush();
        var head=pair.Store.Head;
        Want(PairStore.Playable(head,out var saved),"the save cannot be continued");
        var taken=head.Manifest.Drops.Single(d=>d.Kind==DeathReward.Money);
        var next=new PairDrops(); next.Adopt(head,pair.Players);
        int laid=0;
        next.Deliver(pair.Players.Local,pair.Players.Peer,HeroRecord.Starter(pair.Players.Local) with { Profile=NativeProjection.Profile(user) },"fixture",_=>++laid);
        Console.WriteLine($"OBSERVED death gold 37 on 20: wallets={host}/{guest} saves={retries} saved bank={saved.Bank} taken={taken.Taken} laid down again={laid}");
        Want(host==57 && guest==57 && retries==1 && saved.Bank==57 && taken.Taken && laid==0,"the gold of the last run is gone or there twice");
    }

    // Swapped roles or Ordinary -> Shared Loot. The guest owns a reserve before the first CSF ticket.
    static void GuestGoldBeforeTicket(bool fault)
    {
        Props(typeof(GameData),"gameSeed curRunId");
        var hero=Me(peer);
        var user=Blank<dc.User>(); PairNativeFixture.Set(game,user,"user");
        peer.Pair.BindRewardOwner();
        user.deathMoney=37;
        PairNativeDrops.Ready(game,hero);
        var coin=Living().OfType<GoldOre>().Single(PairNativeDrops.OwnsActor);
        int calls=0;
        void Touch()
        {
            ((Hook_GoldOre.hook_pickUp)pairHooks["Hook_GoldOre.pickUp"])((g,h)=>{ calls++; NativeAdd(h,g.value); },coin,Me(peer));
            KillAt(peer,coin); // pickUpdate tries to destroy even a refused coin.
        }
        Want(!peer.Native.Enabled && !peer.Channel.Faulted && !peer.Link.LootOff,"expected unopened loot world");
        Touch();
        Console.WriteLine($"OBS guest before ticket calls={calls} wallet={Money} dead={coin.destroyed} owned={PairNativeDrops.OwnsActor(coin)}");
        Want(calls==0 && Money==73 && !coin.destroyed && PairNativeDrops.OwnsActor(coin),"guest spent reserve before opening");
        if(fault) peer.Channel.Fault("fixture-before-ticket");
        else { ClientCommitted(); SharedLootRun.Frame(); Want(peer.Native.Enabled,"first ticket did not open world"); }
        Touch();
        Want(calls==1 && coin.destroyed && !PairNativeDrops.OwnsActor(coin),"held coin did not release once");
        if(fault) Want(peer.Channel.Faulted && peer.Link.LootOff && Money==110,"fault did not release local pickup");
        else
        {
            SettleWallet();
            Me(server); Want(Money==57 && server.Channel.Ledger.Balance==57,"host missed guest reserve");
            Me(peer); Want(Money==57,"opening wallet overwrote guest reserve");
        }
        Console.WriteLine($"OBS guest reserve 37 fault={fault} calls={calls} wallet={Money}");
    }

    static void SettleWallet()
    {
        for(int i=0;i<4000;i++)
        {
            WireTurn();
            if(server.Channel.Settled && peer.Channel.Settled &&
                !server.Channel.NeedsFrame && !peer.Channel.NeedsFrame) return;
        }
        throw new Exception("wallet did not settle");
    }

    // Let snapshot preparation take as many slices as it needs. Delay the actual
    // report batch, not a particular turn number. Do not run another host Frame
    // between accepting the final report and inspecting its absolute reply.
    static void ReplayWallet(LootLedger ledger,long revision,int expected,bool delay)
    {
        for(int turn=1;turn<=4000;turn++)
        {
            Incoming(peer,Outbound(server));
            var reports=Outbound(peer);
            if(!reports.Any(l=>l.StartsWith("LOOT_GAIN|") || l.StartsWith("LOOT_SPEND|")))
            { Incoming(server,reports); continue; }
            if(delay)
            {
                Incoming(peer,Outbound(server));
                reports=reports.Concat(Outbound(peer)).ToArray();
            }
            // The lobby can leave critical work in the first reserved network turn.
            // A single such callback can spend the 1 ms frame before the last gain.
            // Quiesce setup before submitting ANY report, never after accepting one.
            Me(server);
            int setup=0;
            using(MainThreadPump.EnterFrame())
            {
                int n;
                while((n=MainThreadPump.ProcessNetworkFrame())!=0)
                    Want((setup+=n)<=64,"pre-replay control queue did not drain");
            }
            Incoming(server,reports[..^1]);
            Ingress(server,reports[^1]);
            int drained;
            using(MainThreadPump.EnterFrame()) drained=MainThreadPump.ProcessNetworkFrame();
            Want(drained==1,"expected one final wallet report in the receive frame");
            var reply=readWire(true).Where(x=>x.StartsWith("LOOT_")).ToArray();
            int Wallet(Seat seat) { Me(seat); return Money; }
            Console.WriteLine($"OBSERVED replay turn={turn} delay={(delay?1:0)} bank={ledger.Balance} host={Wallet(server)} peer={Wallet(peer)} HUD={hudMoney[server]}/{hudMoney[peer]} rev={ledger.WalletRevision} replies={reply.Length} setup={setup} drained={drained}");
            Want(ledger.Balance==expected && ledger.WalletRevision==revision && Wallet(server)==expected &&
                hudMoney[server]==expected,"host HUD lagged the accepted replay");
            Want(reply.Length==1 && reply[0].StartsWith("LOOT_WALLET|") &&
                reply[0].Split('|')[2]==revision.ToString(),"missing or stale replay wallet");
            Incoming(peer,reply);
            Want(Wallet(peer)==expected && hudMoney[peer]==expected,"replay wallet did not reach both HUDs");
            SettleWallet();
            return;
        }
        throw new Exception("no replay reports after opening wallet");
    }

    static NetNode.PairLink retiredHost, retiredClient;
    static object retiredSocket;
    static LootLedger originalLedger;
    static string retainedScope;
    static void StartWalletReconnect()
    {
        retiredHost=server.Link; retiredClient=peer.Link; retiredSocket=socketPeer;
        originalLedger=server.Channel.Ledger; retainedScope=server.Channel.Scope;
        NativeAdd(Me(peer),6); Incoming(server,Outbound(peer));
        var lostWallet=Outbound(server).Single();
        Want(lostWallet.StartsWith("LOOT_WALLET|") && originalLedger.Balance==26,"host accepted peer gain before broken link");
        NativeSpend(Me(peer),4);
        var debit=Outbound(peer).Single(l=>l.StartsWith("LOOT_SPEND|"));
        Ingress(server,debit); // Retire while this debit is waiting on the main thread.
    }
    public static void WalletDisconnected()
    {
        foreach(var side in new[]{server,peer})
        {
            SeatOn(side); SharedLootRun.Frame();
            Want(side.Net.LootLink==null && !side.Native.Enabled,"retired transport still admitted");
        }
    }
    public static void FinishWalletReconnect(object hostPair,object peerPair,object physical)
    {
        server.Pair=(PairSession)hostPair; peer.Pair=(PairSession)peerPair;
        Want(server.Pair.CoopId==peer.Pair.CoopId && retainedScope.Contains(":"+server.Pair.CoopId+"."),"replacement PAIR did not authenticate the retained world");
        socketPeer=physical;
        Want(server.Link!=null && peer.Link!=null && server.Link!=retiredHost && peer.Link!=retiredClient &&
            !ReferenceEquals(physical,retiredSocket),"replacement kept physical reader");
        SeatOn(server);
        var dispatch=AccessTools.Method(typeof(NetNode),"DispatchTransportLine")
            .CreateDelegate<Func<string,int?,object,ValueTask>>(server.Net);
        dispatch($"LOOT_GAIN|{retainedScope}|1000",2,retiredSocket).GetAwaiter().GetResult();
        int drains=0;
        while(server.Net.RunOneReceive(false)!=null) Want(++drains<=32,"replacement inbox did not drain");
        Want(originalLedger.Balance==26 && originalLedger.WalletRevision==1,
            "old reader settled a debit or an injected gain after physical retirement");
        SeatOn(peer);
        SharedLootRun.Receive(peer.Net,retiredClient,1,$"LOOT_WALLET|{retainedScope}|50|999|20|26|0|1");
        Want(Money==22,"retired client wallet applied to the new reader");
        ReplayWallet(originalLedger,2,22,true);
        Want(ReferenceEquals(originalLedger,server.Channel.Ledger) && server.Channel.Scope==retainedScope &&
            originalLedger.Balance==22 && originalLedger.WalletRevision==2 && originalLedger.CreditCursor(2)==26,
            $"reconnected ledger bank={originalLedger.Balance} rev={originalLedger.WalletRevision} gain={originalLedger.CreditCursor(2)}");
        Want(Me(server)!=null && Money==22 && Me(peer)!=null && Money==22 && hudMoney[server]==22 && hudMoney[peer]==22,
            "replacement wallet projection did not reach both native HUDs");
        Console.WriteLine("OBSERVED new authenticated physical readers, old ingress discarded, accepted +6 and lost WALLET, replayed -4 once, same ledger revision 2 bank 22 both HUDs");
    }

    static void PersonalMoney(Seat owner)
    {
        Me(owner);
        GoldOre cup=null,dig=null;
        Call(owner.Native,"Cupidity",(Hook_CupidityDagger.orig_dropAdditionalGold)((_,_)=>{
            cup=GoldAt(34,3);Init(owner.Native,cup);
        }),Blank<CupidityDagger>(),Blank<Mob>());
        Call(owner.Native,"Digger",(Hook_GoldDigger.orig_dropGold)((_,_,_,_)=>{
            dig=GoldAt(35,4);Init(owner.Native,dig);
        }),Blank<GoldDigger>(),4,1,Blank<Mob>());
        var pick=(Hook_GoldOre.hook_pickUp)pairHooks["Hook_GoldOre.pickUp"];
        foreach(var coin in new[]{cup,dig})
        {
            Want(!owner.Native.TryOccurrence(coin,out _),"personal proc acquired shared identity");
            pick((g,h)=>NativeAdd(h,g.value),coin,Me(owner));KillAt(owner,coin);
        }
        var records=Outbound(owner);
        string tag=owner==server?"LOOT_WALLET|":"LOOT_GAIN|";
        Want(records.Length==1 && records[0].StartsWith(tag),"personal rewards must coalesce into one native money observation");
        Incoming(owner==server?peer:server,records); for(int i=0;i<4;i++)WireTurn();
        Console.WriteLine("OBSERVED Cupidity 3 and Gold Digger 4, local actors, one "+tag+" record, bank 5 -> 12");
    }

    static void PropMoneySources(Seat owner)
    {
        Me(owner);
        void Produce(int value) => CreateCoin(owner,40+value,value);
        void Run(string name,Delegate original,params object[] args)
        {
            if (owner.Hooks.TryGetValue(name,out var hook)) hook.DynamicInvoke(new object[]{original}.Concat(args).ToArray());
            else original.DynamicInvoke(args);
        }
        Run("Hook_BreakableProp.onDie",(Hook_BreakableProp.orig_onDie)(_=>Produce(1)),Blank<BreakableProp>());
        Run("Hook_PiggyBank.drop",(Hook_PiggyBank.orig_drop)((_,n,_)=>Produce(n)),Blank<PiggyBank>(),4,0d);
        Run("Hook_VaniaTorch.onDamage",(Hook_VaniaTorch.orig_onDamage)((_,_)=>Produce(5)),Blank<VaniaTorch>(),Blank<dc.tool.atk.AttackData>());
        var coins=Living().OfType<GoldOre>().OrderBy(c=>c.value).ToArray();
        Want(coins.Select(c=>c.value).SequenceEqual(new[]{1,4,5}),"prop factory did not return three live coins");
        Want(Outbound(owner).Length==0 && coins.All(c=>owner.Native.IsPersonal((c.HashlinkPointer,c.__uid))),"prop currency entered the shared actor/claim path");
        var pick=(Hook_GoldOre.hook_pickUp)pairHooks["Hook_GoldOre.pickUp"];
        foreach(var coin in coins) { pick((g,h)=>NativeAdd(h,g.value),coin,Me(owner));KillAt(owner,coin); }
        var records=Outbound(owner);string tag=owner==server?"LOOT_WALLET|":"LOOT_GAIN|";
        Want(records.Length==1 && records[0].StartsWith(tag),"prop observations did not coalesce");
        Incoming(owner==server?peer:server,records); for(int i=0;i<4;i++)WireTurn();
        Console.WriteLine("OBSERVED BreakableProp, PiggyBank, VaniaTorch factory/init/GC: three local coins, +10, one "+tag+" record");
    }

    static void CarryWalletToNextFloor(LootLedger old)
    {
        string prior=server.Channel.Scope;
        long revision=old.WalletRevision, hostGain=old.CreditCursor(1), peerGain=old.CreditCursor(2);
        // Keep a client debit unacknowledged on the departing wire.
        NativeSpend(Me(peer),3);
        var stale=Outbound(peer).Single();
        CloseWire();
        foreach(var seat in new[]{server,peer})
        {
            seat.Level=Blank<dc.pr.Level>();
            seat.Floor=Blank<dc.hl.types.ArrayObj>();
            SeatOn(seat);
            PairNativeFixture.Set(heroes[seat],seat.Level,"_level");
            PairNativeFixture.Set(seat.Level.map,PairNativeFixture.Text("next"),"id");
            game.data.money=seat==server?93:84;
        }
        // The replacement hero can run before CSF publishes this floor. Preserve both
        // earlier reports around the cut even though these two deltas net to zero.
        NativeAdd(Me(peer),2);NativeSpend(Me(peer),2);
        SeatOn(server);
        var field=AccessTools.Field(typeof(DeadCellsMultiplayerMod.RunLaunchCoordinator),"_hostDescriptor");
        var priorDescriptor=field.GetValue(null);
        try {
            field.SetValue(null,hostDescriptor);
            CsfCall("PublishHostWireEpoch");
            Want(CoopSyncFixes.TryReadLootEpoch(server.Net,out ticket),"new CSF ticket");
            Set(header,"Epoch",ticket.Epoch);Set(header,"Level",ticket.Level);
            Want((bool)CsfCall("FillWireWorldHeader",server.Net,header),"new host floor manifest");
        } finally {field.SetValue(null,priorDescriptor);}
        SeatOn(peer); OpenWire();
        SettleWallet();
        var next=server.Channel.Ledger;
        Incoming(server,stale);
        Want(next!=old && server.Channel.Scope!=prior && next.Balance==5 && old.Balance==5 &&
            next.WalletRevision==revision+3 && next.CreditCursor(1)==hostGain && next.CreditCursor(2)==peerGain+2,
            "floor reseeded/copied bank or lost/repeated departing debit");
        Want(Money==5 && Outbound(server).Length==0 && Outbound(peer).Length==0,"floor wallet did not settle");
        Console.WriteLine("OBSERVED new CSF Level, native 93/84, same authority carried 8, missing debit 3 and early new-hero +2/-2 re-enveloped -> 5/5, retired scope replay silent");
    }

    static void WalletRestart()
    {
        Me(server); Init(server.Native,GoldAt(31,3)); Init(server.Native,GoldAt(32,7));
        for(int i=0;i<6;i++)WireTurn();
        Me(peer); var coins=Living().OfType<GoldOre>().OrderBy(c=>c.value).ToArray();
        TouchMoney(peer,coins[0]);
        for(int i=0;i<6;i++)WireTurn();
        Want(server.Channel.Ledger.Balance==23,"pre-restart opening plus first claim");
        TouchMoney(peer,coins[1]); var claim=Outbound(peer).Single(); Incoming(server,claim);
        var grant=Outbound(server).Single(); Incoming(peer,grant); var done=Outbound(peer).Single();
        string old=server.Channel.Scope;
        NativeAdd(Me(peer),5); var gain=Outbound(peer).Single();
        restartNativeHero = seat => {
            heroes.Remove(seat); var h=Me(seat);
            game.data.money=seat==server ? 41 : 99;
            Want(h._level==seat.Level,"replacement hero level");
        };
        RestartFloor();
        for(int i=0;i<5;i++)WireTurn();
        Want(server.Channel.Scope!=old && server.Channel.Ledger.Balance==41 && server.Channel.Ledger.WalletRevision==0 &&
            server.Channel.Ledger.CreditCursor(2)==41,"fresh attempt kept old money");
        Incoming(server,claim,done,gain,$"LOOT_SPEND|{old}|1|9");
        Incoming(peer,grant,$"LOOT_WALLET|{old}|30|59|50|49|0|0",
            $"LOOT_SPAWN|{old}:3|1|-|2|5|5|3|0|1|-|-");
        Want(!Living().OfType<GoldOre>().Any(),"retired publication created an actor");
        Want(Outbound(server).Length==0 && Outbound(peer).Length==0,"retired attempt answered replay");
        NativeAdd(Me(peer),2); for(int i=0;i<4;i++)WireTurn();
        Want(server.Channel.Ledger.Balance==43 && Money==43,"fresh cursor");
        Console.WriteLine("OBSERVED PT3R old granted pickup, DONE, gain and wallet replay silent, new host 41 peer 99 -> 41/41, first gain -> 43");
    }

    static void WalletDoor()
    {
        var ready=AccessTools.Method(typeof(SharedLootRun),"DoorCanPublishReady");
        Me(server);
        var exits=Blank<LevelExitSync>();Set(exits,"_log",Serilog.Log.Logger);
        Set(exits,"_localDoorKey","fixture-door");Set(exits,"_localPressed",true);
        NativeFixtureExit(); var target=nativeExit;
        Want(server.Net.IsAlive,"host socket must be live for coordinated transition");
        bool Ready(bool pressed) { Me(peer); return (bool)ready.Invoke(null,new object[]{peer.Net,pressed}); }
        bool Door() => exits.TryBeginCoordinatedTransition(server.Net,target,Me(server));
        Want(Ready(true) && !Door(),"first press needs an ACK");
        Incoming(peer,Outbound(server));
        var stale=Outbound(peer).Single(l=>l.StartsWith("LOOT_FENCE_ACK|"));
        Want(Ready(false),"living guest can withdraw");
        Me(server);SharedLootRun.WithdrawDoor(server.Net);
        Want(Ready(true) && !Door(),"same door needs a fresh fence");
        var delayed=Outbound(server).Single(l=>l.StartsWith("LOOT_FENCE|"));
        Incoming(server,stale);
        Want(!Door() && server.Net.NextExitTransitionSequence==0,"old ACK released a new press");
        Want(Ready(false),"withdraw with fence in flight");
        Incoming(peer,delayed);
        Want(Outbound(peer).Length==0,"unpressed living guest acknowledged a delayed fence");
        Me(server);SharedLootRun.WithdrawDoor(server.Net);
        Console.WriteLine("PASS living withdrawal rejects stale ACK and delayed fence, intake reopened");
        Me(server);Init(server.Native,GoldAt(30,7)); for(int i=0;i<4;i++)WireTurn();
        Me(peer);TouchMoney(peer,Living().OfType<GoldOre>().Single());
        Want(!Ready(true),"ready overtook queued claim");
        Incoming(server,Outbound(peer));Want(Ready(true)&&!Door(),"door overtook grant");
        var grant=Outbound(server).Single(); Incoming(peer,grant);
        Want(!Door(),"door waited on the wrong side of outstanding DONE");
        Incoming(server,Outbound(peer));
        var terminal=Outbound(server);
        Want(terminal.Length==1 && terminal[0].StartsWith("LOOT_COMMIT|") && terminal[0].EndsWith("!1:7:0"),
            "expected one terminal with the absolute bank and all four cursors");
        Me(peer); game.data.money=91;
        Incoming(peer,terminal[0]+"|extra");
        Want(Money==91 && !peer.Channel.Faulted,"malformed compound wallet applied");
        Incoming(peer,terminal);
        Want(Money==7 && hudMoney[peer]==7,"terminal did not repair the active hero and HUD");
        Want(!Door(),"missing remote fence acknowledgement");var fence=Outbound(server).Single();
        NativeAdd(Me(peer),3);Incoming(peer,fence);
        var gain=Outbound(peer);Incoming(server,gain);var ack=Outbound(peer);
        Incoming(server,ack);
        for(int i=0;i<3;i++)WireTurn();
        Want(server.Channel.Ledger.Balance==10 && Door(),"settled door never released");
        Want(readWire(true).Count(line=>line.StartsWith("EXITCOMMIT|",StringComparison.Ordinal))==1,"one real EXITCOMMIT");
        Want(Ready(false),"withdraw");
        Console.WriteLine("OBSERVED claim before ready, delayed DONE, one COMMIT repaired wallet and HUD 91 -> 7, gain before fence ACK, door released at 10");
    }

    static void MeasureWallet()
    {
        var dispatch=AccessTools.Method(typeof(NetNode),"DispatchTransportLine");
        var readers=new[]{dispatch.CreateDelegate<Func<string,int?,object,ValueTask>>(server.Net),
            dispatch.CreateDelegate<Func<string,int?,object,ValueTask>>(peer.Net)};
        foreach(bool host in new[]{true,false})
        {
            var owner=host?server:peer;
            var hist=new List<double>[4]{new(),new(),new(),new()};
            for(int batch=-1;batch<7;batch++)
            {
                long[] ticks={0,0},bytes={0,0};
                void Charge(int seat,Action op) {
                    long start=Stopwatch.GetTimestamp(), b=GC.GetAllocatedBytesForCurrentThread();
                    op();bytes[seat]+=GC.GetAllocatedBytesForCurrentThread()-b;ticks[seat]+=Stopwatch.GetTimestamp()-start;
                }
                for(int i=0;i<24;i++)
                {
                    var hero=Me(owner);
                    Charge(host?0:1,()=>{ if(i%2==0)NativeAdd(hero,1);else NativeSpend(hero,1); SharedLootRun.Frame(); });
                    void Relay(bool fromHost) {
                        var records=readWire(fromHost).Where(line=>line.StartsWith("LOOT_",StringComparison.Ordinal)).ToArray();
                        int idx=fromHost?1:0; var seat=fromHost?peer:server;Me(seat);
                        Want(records.Length==1,$"wallet observer host={host} receive fromHost={fromHost} batch={batch} i={i} records={string.Join(",",records.Select(r=>r.Split('|')[0]))}");
                        Charge(idx,()=>{
                            readers[idx](records[0],fromHost?1:2,fromHost?null:socketPeer).GetAwaiter().GetResult();
                            Want(seat.Net.RunOneReceive(false)==records[0],"wallet FIFO");
                            if(!fromHost)SharedLootRun.Frame();
                        });
                    }
                    if(!host) Relay(false);
                    Relay(true);
                }
                if(batch<0)continue;
                for(int j=0;j<2;j++){hist[j].Add(ticks[j]*1e6/Stopwatch.Frequency/24);hist[j+2].Add(bytes[j]/24d);}
            }
            foreach(var series in hist)series.Sort();
            Console.WriteLine(FormattableString.Invariant($"WALLET hostObserver={host} hostUs={hist[0][3]:F3} clientUs={hist[1][3]:F3} hostB={hist[2][3]:F1} clientB={hist[3][3]:F1} batches=7x24"));
        }
    }
}
