using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Hashlink.Proxy;
using Hashlink.Proxy.Objects;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.hl.types;
using dc.tool;
using dc.tool.atk;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using HaxeProxy.Runtime;
using HSprite=dc.libs.heaps.slib.HSprite;
using Level=dc.pr.Level;
using Math=System.Math;

// NET13-GAMEFIXC. One bank and one floor for both players: the guest's own rolls, gem items, nuggets, gold piles, walls and cursed
// chests, and the purse of two players in different rooms. Same harness as SharedLootRooms.cs: two real runs, channels, ledgers,
// wires and CSF tickets. The rows only name what the base DLL has as well, so each of them can fail there.
public static partial class SharedLootFix1
{
    // ---------- native stand-ins ----------
    static readonly Dictionary<string,int> Prices=new() { ["SmallGem"]=250,["MediumGem"]=500,["BigGem"]=1000,["HugeGem"]=1500,["CursedGem"]=10000 };
    static readonly HashSet<dc.Entity> magnets=new(ReferenceEqualityComparer.Instance);
    static int thrownCoins;

    // data.cdb group PreciousLoot. Hero.pickItem #2008 pays it at once, destroys the drop and reports onAfterPickItem.
    public static bool GemItemOnActivate(ItemDrop __instance,Hero __0,bool __1)
    {
        if(__instance.item?.kind is not InventItemKind.PreciousLoot) return GrantedEquipment(__instance,__0,__1);
        PairNativeDrops.ActivateItem((d,h,lp)=>{
            if(lp!=PairNativeFixture.Get<bool>(d,"longPressPickup")) return;
            NativeAdd(h,Prices[Named(d)]); d.destroy(); AfterPick(activeSeat,h,d.item);
        },__instance,__0,__1);
        return false;
    }
    public static bool Magnet(Loot __instance,dc.Entity __0) { magnets.Add(__instance); __instance.magnetedTo=__0; return false; }

    static object Through(Seat seat,string name,Delegate original,params object[] args)
    {
        if(seat.Hooks.TryGetValue(name,out var hook)) return hook.DynamicInvoke(new object[]{original}.Concat(args).ToArray());
        return original.DynamicInvoke(args);
    }
    // Entity.kill #846: onDie, then life 0. Nothing at life 0.
    public static bool KillFixture(dc.Entity __instance)
    {
        if(__instance.life<=0 || __instance.destroyed) return false;
        Die(activeSeat,__instance); PairNativeFixture.Set(__instance,0,"life");
        return false;
    }
    static void Die(Seat seat,dc.Entity fixture)
    {
        switch(fixture)
        {
            // GoldNugget.onDie #24051: coins in the cell of the nugget, then Entity.onDie destroys it.
            case GoldNugget nugget:
                Through(seat,"Hook_GoldNugget.onDie",(Hook_GoldNugget.orig_onDie)(n=>{ Coins(seat,n,n.value,4); n.destroy(); }),nugget); break;
            // HiddenBlock.onDie #24084: BetterSecrets of the hero of this PC levels the item up (op139..220), op255..257 read its kind
            // without a look, then it falls out and the broken wall stays. HiddenGroundBlock.onDie #24102 is the same (op0..10, op115..117).
            case HiddenBlock wall:
                Through(seat,"Hook_HiddenBlock.onDie",(Hook_HiddenBlock.orig_onDie)(w=>{ if(secretive.Contains(Me(seat).inventory)) w.levelUpLoot();
                    Out(seat,w,w.item ?? throw new NullReferenceException("Null access .kind")); w.item=null; }),wall); break;
            case HiddenGroundBlock ground:
                Through(seat,"Hook_HiddenGroundBlock.onDie",(Hook_HiddenGroundBlock.orig_onDie)(w=>{ if(secretive.Contains(Me(seat).inventory)) w.levelUpLoot();
                    Out(seat,w,w.item ?? throw new NullReferenceException("Null access .kind")); w.item=null; }),ground); break;
            default: fixture.destroy(); break; // PileOfGold.onDie #21178 has no coins of its own
        }
    }
    // The inventories that wear BetterSecrets (the legendary Shovel). HiddenBlock.levelUpLoot #24085 is the same for both blocks.
    static readonly HashSet<Inventory> secretive=new(ReferenceEqualityComparer.Instance);
    public static bool WearsAffix(Inventory __instance,ref bool __result) { __result=secretive.Contains(__instance); return false; }
    static InventItem Bigger(InventItem item) => Item(PairNativeFixture.Get<string>(PairNativeFixture.Get<dc.String>(item,"kindText"),"text") switch
        { "SmallGem"=>"MediumGem","MediumGem"=>"BigGem","BigGem"=>"HugeGem",var same=>same });
    public static bool LevelUpWall(HiddenBlock __instance) { __instance.item=Bigger(__instance.item); return false; }
    public static bool LevelUpGround(HiddenGroundBlock __instance) { __instance.item=Bigger(__instance.item); return false; }
    static void Coins(Seat seat,dc.Entity from,int amount,int count)
    {
        for(int i=0,left=amount;i<count;i++)
        {
            int part=i==count-1 ? left : amount/count; left-=part; thrownCoins++;
            Call(seat.Native,"Create",(Hook__Loot.orig_create)((_,_,_,_)=>{
                var coin=Fresh(GoldAt(from.cx,part)); PairNativeFixture.Set(coin,from._level,"_level"); Init(seat.Native,coin); return coin; }),
                Blank<LootType.MoneyGold>(),from._level,from.cx,from.cy);
        }
    }
    static ItemDrop Out(Seat seat,dc.Entity from,InventItem item)
    {
        var drop=Blank<ItemDrop>(); ItemAtCtor(drop,from._level,from.cx,from.cy,item,true); Fresh(drop); ReadyItem(drop);
        Born(seat,drop); return drop;
    }
    // ItemDrop.init #10039 runs Entity.init inside.
    static void Born(Seat seat,ItemDrop drop) => Call(seat.Native,"InitDrop",(Hook_ItemDrop.orig_init)(d=>Init(seat.Native,d)),drop);

    // PileOfGold: every hit of a hero takes one life and throws 90 gold, the last one 230.
    public static bool PileLoot(PileOfGold __instance,int __0,int __1)
    {
        int count=__1/10;
        for(int i=0;i<count;i++)
            Through(activeSeat,"Hook_PileOfGold.drop",(Hook_PileOfGold.orig_drop)((p,n,_)=>Coins(activeSeat,p,n,1)),__instance,
                i==count-1 ? __0-(__0/count)*(count-1) : __0/count,0d);
        return false;
    }
    static void HitPile(Seat seat,PileOfGold pile)
    {
        SeatOn(seat);
        if(pile.destroyed) return;
        PairNativeFixture.Set(pile,pile.life-1,"life");
        PileLoot(pile,pile.life==0 ? 230 : 90,pile.life==0 ? 30 : 10);
        if(pile.life==0) Die(seat,pile);
    }

    static InventItem Item(string kind) => NewMockItem(PairNativeFixture.Text(kind),null); // a name on -Gem makes a gem
    static T Placed<T>(Seat seat,int x) where T:dc.Entity
    {
        SeatOn(seat);
        var e=Fresh(Blank<T>()); PairNativeFixture.Set(e,level,"_level"); PairNativeFixture.Set(e,x,"cx"); PairNativeFixture.Set(e,5,"cy");
        // The constructors: HiddenBlock #22032 op29 and ShovelCampFire #15397 op11 have three lives, HiddenGroundBlock #24097 op16 has one.
        PairNativeFixture.Set(e,typeof(T)==typeof(HiddenBlock) || typeof(T)==typeof(ShovelCampFire) ? 3 : 1,"life"); Append(floor,e);
        return e;
    }
    static GoldNugget Nugget(Seat seat,int x,int value) { var n=Placed<GoldNugget>(seat,x); PairNativeFixture.Set(n,value,"value"); return n; }
    static HiddenBlock Wall(Seat seat,int x,string kind) { var w=Placed<HiddenBlock>(seat,x); w.item=Item(kind); return w; }
    static HiddenGroundBlock Ground(Seat seat,int x,string kind) { var w=Placed<HiddenGroundBlock>(seat,x); w.item=Item(kind); return w; }
    static InventItem Inside(dc.Entity wall) => wall is HiddenBlock block ? block.item : ((HiddenGroundBlock)wall).item;
    static PileOfGold Pile(Seat seat,int x) { var p=Placed<PileOfGold>(seat,x); PairNativeFixture.Set(p,4,"life"); return p; }
    // Level.attachRoomLoots: it lies there before anybody listens.
    static ItemDrop Lying(Seat seat,string kind,int x)
    {
        SeatOn(seat);
        var drop=Blank<ItemDrop>(); ItemAtCtor(drop,level,x,5,Item(kind),true); Fresh(drop); ReadyItem(drop);
        return drop;
    }
    // The hero's own weapon, or the mirrored weapon of the partner (his body is a Hero as well).
    static void Swing(Seat seat,dc.Entity fixture,bool mirrored=false)
    {
        var hero=Me(seat);
        var hit=Blank<AttackData>(); PairNativeFixture.Set(hit,mirrored ? Blank<Hero>() : hero,"source"); PairNativeFixture.Set(fixture,hit,"lastAtkData");
        if(fixture is PileOfGold pile) { HitPile(seat,pile); return; }
        // Entity.applyAttackResult #852: nothing at life 0 (op0..3). A fixture loses one life with each hit, and dies at 0 (op220..225).
        for(int left=fixture.life;left>0 && !fixture.destroyed;left--) { PairNativeFixture.Set(fixture,left-1,"life"); if(left==1) Die(seat,fixture); }
    }
    // An error of the native code is the end of the game (MonsterSynchronization.cs, RunLaunchFlow.MultiplayerLaunch.cs).
    static string Crash(Action native)
    {
        try { native(); return null; }
        catch(Exception error) { return error.GetBaseException().Message; }
    }
    // ShovelCampFire.applyAttackResult #15386: only a Shovel. onDamage #15387 throws its gems out by the lives that are left, one after
    // the other. Entity.applyAttackResult #852 looks at the life once more behind it (op220).
    static readonly string[][] FireGems={new[]{"BigGem","MediumGem","MediumGem","SmallGem","SmallGem","SmallGem","SmallGem"},new[]{"MediumGem","MediumGem","SmallGem","SmallGem"},new[]{"SmallGem","SmallGem"}};
    static void Dig(Seat seat,ShovelCampFire fire,bool mirrored=false)
    {
        var hero=Me(seat);
        if(fire.life<=0 || fire.destroyed) return;
        var hit=Blank<AttackData>(); PairNativeFixture.Set(hit,mirrored ? Blank<Hero>() : hero,"source"); PairNativeFixture.Set(fire,hit,"lastAtkData");
        PairNativeFixture.Set(fire,fire.life-1,"life");
        foreach(var kind in FireGems[fire.life]) Out(seat,fire,Item(kind));
        if(fire.life<=0) fire.destroy();
    }
    // Hero.tryToApplyYoloPerk #2038 op1801..1876: his cells burst out of him in at most 75 pieces, and his counter goes to 0.
    static GenericCell[] Yolo(Seat seat)
    {
        var hero=Me(seat); var burst=new List<GenericCell>();
        PairNativeFixture.Set(hero,40,"life"); // op137, a part of the full life
        for(int i=0,left=hero.cells;i<3;i++)
        {
            int part=i==2 ? left : hero.cells/3; left-=part;
            var cell=Fresh(CellAt(hero.cx)); Init(seat.Native,cell);
            PairNativeFixture.Set(cell,true,"disableStats"); PairNativeFixture.Set(cell,part,"value"); burst.Add(cell); // after init, as native does
        }
        hero.cells=0;
        seat.Native.FinishCreates();
        return burst.ToArray();
    }

    // One row of Level.newLoots. dropMobLoots pushes a fresh virtual without a value. updatedDelayedLoots casts every row to
    // another virtual type, and hl_to_virtual then creates the dynamic object behind both (libhl, hl_virtual_make_value).
    static readonly Dictionary<HashlinkVirtual,(HashlinkObj Backing,bool[] Cast)> vmRows=new(ReferenceEqualityComparer.Instance);
    static long vmPointer=0x500000;
    public static bool RowValue(HashlinkVirtual __instance,ref HashlinkObj __result)
    {
        __result=vmRows.TryGetValue(__instance,out var row) && row.Cast[0] ? row.Backing : null;
        return false;
    }
    static T VmObject<T>() where T:HashlinkObj
    {
        var o=Blank<T>(); AccessTools.Field(typeof(HashlinkObj),"<HashlinkPointer>k__BackingField").SetValue(o,(IntPtr)(vmPointer+=16));
        return o;
    }
    // The death of a synchronized enemy, as MOBDIE runs it on both PCs. Its rewards fall from the queue a few frames later.
    static List<dc.Entity> Kill(Seat seat,int net,params Func<dc.Entity>[] rewards) => Kill(seat,net,false,rewards);
    static List<dc.Entity> Kill(Seat seat,int net,bool lost,params Func<dc.Entity>[] rewards)
    {
        SeatOn(seat);
        var mob=Blank<dc.en.mob.Zombie>(); PairNativeFixture.Set(mob,level,"_level"); PairNativeFixture.Set(mob,net,"net");
        var rows=new List<(HashlinkVirtual Read,bool[] Cast)>(); var queue=Queue(seat);
        Call(seat.Native,"DropMobLoot",(Hook_Mob.orig_dropLoot)(_=>Push(queue,rows,rewards.Length)),mob);
        // What the removal hands over leads to another object than the row of the push.
        if(lost) for(int i=0;i<rows.Count;i++) { var read=VmObject<HashlinkVirtual>(); vmRows[read]=(VmObject<HashlinkObject>(),rows[i].Cast); rows[i]=(read,rows[i].Cast); }
        return Fall(seat,queue,rows,rewards);
    }
    // Level.newLoots is there as soon as the level is.
    static ArrayObj Queue(Seat seat)
    {
        SeatOn(seat);
        var queue=PairNativeFixture.Get<ArrayObj>(level,"newLoots");
        if(queue==null) PairNativeFixture.Set(level,queue=Blank<ArrayObj>(),"newLoots");
        return queue;
    }
    static void Push(ArrayObj queue,List<(HashlinkVirtual Read,bool[] Cast)> rows,int count)
    {
        for(int i=0;i<count;i++)
        {
            var backing=VmObject<HashlinkObject>(); var cast=new bool[1];
            var pushed=VmObject<HashlinkVirtual>(); var read=VmObject<HashlinkVirtual>();
            vmRows[pushed]=vmRows[read]=(backing,cast);
            rows.Add((read,cast)); Append(queue,pushed);
        }
    }
    static List<dc.Entity> Fall(Seat seat,ArrayObj queue,List<(HashlinkVirtual Read,bool[] Cast)> rows,Func<dc.Entity>[] rewards)
    {
        SeatOn(seat);
        var made=new List<dc.Entity>();
        Call(seat.Native,"DrainMobLoot",(dc.pr.Hook_Level.orig_updatedDelayedLoots)(_=>{
            foreach(var row in rows) row.Cast[0]=true;
            for(int i=0;i<rows.Count;i++)
            {
                int at=i;
                Call(seat.Native,"RemoveQueueEntry",(Hook_ArrayObj.orig_remove)((_,_)=>true),queue,rows[at].Read);
                made.Add(Reward(seat,rewards[at]));
            }
            while(queue.length>0) { bool removed=false; PairNativeFixture.RemoveElement(queue,queue.getDyn(0),ref removed); }
        }),level);
        return made;
    }
    // Currency and cells come from Loot.create, equipment and gem items from their constructor. Both run init inside.
    static dc.Entity Reward(Seat seat,Func<dc.Entity> make)
    {
        var prize=(Prize)make.Target; dc.Entity made=null;
        if(prize.Type==null) { made=make(); Born(seat,(ItemDrop)made); return made; }
        Call(seat.Native,"Create",(Hook__Loot.orig_create)((_,_,_,_)=>{ made=make(); Init(seat.Native,made); return (Loot)made; }),prize.Type,level,4,5);
        return made;
    }
    sealed class Prize(LootType type,Func<dc.Entity> make) { internal readonly LootType Type=type; internal dc.Entity Make() => make(); }
    static Func<dc.Entity> GemReward(int x,int value) => new Prize(Blank<LootType.MoneyGem>(),() => { var g=Fresh((Gem)HostDrop(SliceKind.Gem)); PairNativeFixture.Set(g,x,"cx"); PairNativeFixture.Set(g,value,"value"); return g; }).Make;
    static Func<dc.Entity> CoinReward(int x,int value) => new Prize(Blank<LootType.MoneyGold>(),() => Fresh(GoldAt(x,value))).Make;
    static Func<dc.Entity> CellReward(int x) => new Prize(Blank<LootType.GenericCell>(),() => { var c=Fresh(CellAt(x)); PairNativeFixture.Set(c,1,"value"); return c; }).Make;
    static Func<dc.Entity> ItemReward(string kind,int x) => new Prize(null,() => { var d=Blank<ItemDrop>(); ItemAtCtor(d,level,x,5,Dressed(Item(kind)),true); Fresh(d); ReadyItem(d); return d; }).Make;
    static InventItem Dressed(InventItem item)
    {
        PairNativeFixture.Set(item,4,"_itemLevel"); PairNativeFixture.Set(item,-1,"ammo"); PairNativeFixture.Set(item,-1,"posID");
        PairNativeFixture.Set(item,Blank<ArrayObj>(),"affixes"); PairNativeFixture.Set(item,Blank<ArrayObj>(),"inactiveAffixes");
        return item;
    }

    static Entity[] Drops(Seat seat) { SeatOn(seat); return Living().Where(e=>e is dc.en.Loot or ItemDrop).ToArray(); }
    static Entity[] Stray(Seat seat) => Drops(seat).Where(e=>!seat.Native.TryOccurrence(e,out _)).ToArray();
    static ItemDrop[] Gems(Seat seat) => Drops(seat).OfType<ItemDrop>().Where(d=>d.item.kind is InventItemKind.PreciousLoot).ToArray();
    static void Collect(Seat seat,params dc.Entity[] loot)
    {
        foreach(var e in loot) if(e is { destroyed:false }) { if(e is ItemDrop drop) ReadyItem(drop); Touch(seat,e); }
        SettleApart();
    }
    // SettleWallet waits for both loot worlds. Apart, only the lines have to run dry.
    static void SettleApart() { for(int i=0;i<12;i++) WireTurn(); }
    static bool OnePurse(int expected) => Bank==expected && WalletOf(server)==expected && WalletOf(peer)==expected;

    static void SetupMoney()
    {
        foreach(var type in new[]{typeof(GoldNugget)}) Props(type,"value");
        Props(typeof(HiddenBlock),"item"); Props(typeof(HiddenGroundBlock),"item"); Props(typeof(CursedChest),"contents");
        Props(typeof(dc.Entity),"lastAtkData"); Props(typeof(AttackData),"source");
        var activate=AccessTools.Method(typeof(ItemDrop),"onActivate");
        Hooks.Unpatch(activate,AccessTools.Method(typeof(SharedLootFix1),nameof(GrantedEquipment)));
        Hooks.Patch(activate,prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(GemItemOnActivate)));
        Hooks.Patch(AccessTools.Method(typeof(dc.Entity),"kill"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(KillFixture)));
        Hooks.Patch(AccessTools.Method(typeof(PileOfGold),"dropLoot",new[]{typeof(int),typeof(int),typeof(double).MakeByRefType()}),
            prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(PileLoot)));
        Stub(typeof(dc.en.Loot),"allocateTo",typeof(SharedLootFix1),nameof(Magnet));
        Stub(typeof(dc.en.Loot),"lockFor",typeof(PairNativeFixture),nameof(PairNativeFixture.Skip));
        Hooks.Patch(AccessTools.Method(typeof(HashlinkVirtual),"GetValue"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(RowValue)));
        Stub(typeof(ArrayObj),"remove",typeof(PairNativeFixture),nameof(PairNativeFixture.RemoveElement));
        Stub(typeof(Inventory),"hasEquipedAffix",typeof(SharedLootFix1),nameof(WearsAffix));
        Stub(typeof(HiddenBlock),"levelUpLoot",typeof(SharedLootFix1),nameof(LevelUpWall));
        Stub(typeof(HiddenGroundBlock),"levelUpLoot",typeof(SharedLootFix1),nameof(LevelUpGround));
    }

    static void MoneyRow(string row)
    {
        SetupMoney();
        switch(row)
        {
            case "TxRoomFight": FightsTogether(); break;
            case "TxRoomBoss": BossReward(); break;
            case "TxRoomGem": GemItems(); break;
            case "TxRoomGemSave": GemsAndTheSave(); break;
            case "TxRoomGemTicket": GemBeforeTheTicket(); break;
            case "TxRoomGemApart": GemsApart(); break;
            case "TxRoomNugget": Nuggets(); break;
            case "TxRoomNuggetApart": NuggetsApart(); break;
            case "TxRoomPile": GoldPiles(); break;
            case "TxRoomNuggetTicket": NuggetBeforeTheTicket(); break;
            case "TxRoomWall": WallsAndCursedChests(); break;
            case "TxRoomWallApart": WallsApart(); break;
            case "TxRoomWallSeen": GemsOfAWallAreSeen(); break;
            case "TxRoomSecrets": BetterSecretsOfTheBreaker(); break;
            case "TxRoomFire": CampFire(); break;
            case "TxRoomYolo": CellsOfTheSavedHero(); break;
            case "TxRoomGift": GiftsOfAScene(); break;
            case "TxRoomDoorSpent": SpentInTheDoor(); break;
            case "TxRoomDoorBreak": BrokenBehindTheHost(); break;
            case "TxRoomDoorGift": GiftsInTheDoor(); break;
            case "TxRoomPurse": OnePurseInTwoRooms(); break;
            case "TxRoomPurseLate": PurseOfALateGuest(); break;
            case "TxRoomMoneyOff": MoneyAfterOff(); break;
            case "TxRoomMoneyWire": BadMoneyLines(); break;
            case "TxRoomMoneyLink": LinkLostWithTheLine(); break;
            default: throw new ArgumentException(row);
        }
    }

    // Report B, defect 2. Both PCs run the death and roll the same rewards into slightly different cells.
    static void FightsTogether()
    {
        int gems=0, cells=0, hung=0, flash=0, gold=0;
        void Fight(int n,bool guestFirst)
        {
            int spread=100+n; // dropMobLoots draws the cells on each PC
            Func<dc.Entity>[] Rewards(int shift) => Enumerable.Range(0,6).Select(i=>GemReward(20+n+i+(i%2==0 ? shift : 0),i==5 ? 3 : 5))
                .Concat(n%3==0 ? new[]{CellReward(20+n+shift)} : Array.Empty<Func<dc.Entity>>()).ToArray();
            void Guest()
            {
                Kill(peer,1000+n,Rewards(spread));
                // Before anything can draw a frame.
                flash+=Stray(peer).Length;
            }
            if(guestFirst) Guest();
            SeatOn(server); Kill(server,1000+n,Rewards(0)); server.Native.FinishCreates();
            if(!guestFirst) Guest();
            gems+=6; cells+=n%3==0 ? 1 : 0; gold+=28;
            for(int i=0;i<4;i++) WireTurn();
        }
        int bank=Bank, hostCells=Me(server).cells, guestCells=Me(peer).cells;
        for(int n=0;n<12;n++) Fight(n,n%2==0);
        SettleWallet();
        int published=Drops(server).Length;
        hung=Stray(peer).Length;
        Room(published==gems+cells,$"the host published {published} rewards of {gems} gems and {cells} cells");
        Room(flash==0,$"no roll of the guest is on the screen for a moment: {flash}");
        Room(hung==0 && Drops(peer).Length==published,$"the guest sees each reward once: {Drops(peer).Length} of {published}, {hung} that nobody can take");
        Room(Drops(peer).All(e=>e.dy<0),"they jump out of the enemy as they do offline");
        // Each of them takes half. Every touch runs until the reward has gone.
        for(int i=0;Drops(server).Length!=0 && i<400;i++) Collect(i%2==0 ? peer : server,Drops(i%2==0 ? peer : server).Take(1).ToArray());
        SettleWallet();
        Room(Drops(peer).Length==0 && Drops(server).Length==0,$"after the fight nothing hangs on the guest: {Drops(peer).Length} left there, {Drops(server).Length} on the host's floor");
        Room(OnePurse(bank+gold) && Me(server).cells==hostCells+cells && Me(peer).cells==guestCells+cells,$"every gem paid once, every cell went to both: {Purses}, +{Bank-bank} of {gold}");

        // His loot world is closed for a moment during a fight. The rolls of that time make way as well.
        CloseWire(); Kill(peer,2000,GemReward(30,5),GemReward(31,5),CellReward(32)); SeatOn(server); Kill(server,2000,GemReward(33,5),GemReward(34,5),CellReward(35)); server.Native.FinishCreates();
        SeatOn(peer); OpenWire(); SettleWallet();
        Room(Stray(peer).Length==0 && Drops(peer).Length==3,$"the same without a ticket: {Drops(peer).Length} of 3, {Stray(peer).Length} of his own");
        Collect(peer,Drops(peer)); SettleWallet();
        // A room later nothing of the fight is back.
        HostGoes(true); GuestGoes(true); Meet(); HostGoes(false); GuestGoes(false); Meet();
        Room(Drops(peer).Length==0 && Drops(server).Length==0 && OnePurse(bank+gold+10),$"and nothing comes back after a room change: {Purses}");
    }

    // Report B, defect 4: the boss's weapon and skill lay on the guest's floor twice.
    static void BossReward()
    {
        foreach(bool known in new[]{true,false})
        {
            string what=known ? "the boss's queue" : "waiting rewards that nobody can name";
            int nameless=0; var count=AccessTools.Field(typeof(NativeLoot),"MadeWay"); var counted=count?.GetValue(peer.Native) as Action<bool>;
            count?.SetValue(peer.Native,(Action<bool>)(named=>{ if(!named) nameless++; counted?.Invoke(named); }));
            void Rolls(Seat seat,int shift)
            {
                if(known) { Kill(seat,77,ItemReward("DualDaggers",67-shift),ItemReward("IceBomb",55-shift),ItemReward("HugeGem",60-shift)); return; }
                // The mark of the enemy is lost on the way. The host publishes his, so the guest's must not count as his own.
                Kill(seat,78,lost:true,ItemReward("DualDaggers",67-shift),ItemReward("IceBomb",55-shift),CoinReward(40-shift,9));
            }
            Rolls(peer,14); Rolls(server,0); count?.SetValue(peer.Native,counted);
            Room(count!=null && nameless==(known ? 0 : 3),$"{what}: the log counts {nameless} of them");
            for(int i=0;i<6;i++) WireTurn();
            var seen=Drops(peer);
            Room(seen.Length==3 && Stray(peer).Length==0,$"{what}: the guest sees {seen.Length} of 3, {Stray(peer).Length} of them do nothing");
            int held=Me(peer).inventory.items.length, bank=Bank;
            Collect(peer,seen); SettleWallet();
            Room(Me(peer).inventory.items.length==held+2 && Drops(server).Length==0 && Drops(peer).Length==0,$"{what}: he takes both items, they are gone on both PCs");
            Room(OnePurse(bank+(known ? 1500 : 9)),$"{what}: the money is paid once, +{Bank-bank}: {Purses}");
        }
        // LoreManager.onDropGold puts coins into the same queue without an enemy. Only the player who reads the scene sees it.
        {
            var rows=new List<(HashlinkVirtual Read,bool[] Cast)>(); var queue=Queue(peer); var gold=new[]{CoinReward(30,250),CoinReward(31,250)};
            // His loot world closes and opens while the coins still wait for their timer.
            Push(queue,rows,2); CloseWire(); OpenWire(); SettleWallet();
            var fallen=Fall(peer,queue,rows,gold); int bank=Bank;
            Room(fallen.All(c=>!c.destroyed),"the gold of a lore scene on the guest's PC falls for him");
            Collect(peer,fallen.ToArray()); SettleWallet();
            Room(OnePurse(bank+500) && Drops(peer).Length==0,$"and goes into the bank: {Purses}, +{Bank-bank} of 500");
        }
        // Rewards that wait in the queue of a loaded floor are the same on both PCs.
        {
            var rows=new Dictionary<Seat,List<(HashlinkVirtual Read,bool[] Cast)>>();
            NextRoom(seat=>{ rows[seat]=new(); Push(Queue(seat),rows[seat],2); }); Meet(); int bank=Bank;
            foreach(var seat in new[]{peer,server}) Fall(seat,Queue(seat),rows[seat],new[]{CoinReward(seat==peer ? 60 : 30,70),CoinReward(seat==peer ? 61 : 31,70)});
            for(int i=0;i<6;i++) WireTurn();
            Room(Drops(peer).Length==2 && Stray(peer).Length==0,$"rewards out of a loaded queue lie there once: {Drops(peer).Length} of 2, {Stray(peer).Length} of the guest's own");
            Collect(peer,Drops(peer)); SettleWallet();
            Room(OnePurse(bank+140),$"and are paid once: {Purses}, +{Bank-bank} of 140");
        }
    }

    // Both walk to a new floor. What lies there from the start is on both PCs.
    static void NextRoom(Action<Seat> fill)
    {
        foreach(var seat in new[]{server,peer}) { Me(seat); SharedLootRun.CommitExit(seat.Net,5); }
        CloseWireIfOpen();
        foreach(var seat in new[]{server,peer}) { NextFloor(seat); AddRoom(seat,"next"); fill(seat); }
        HostEnters(server.Level,server.Floor);
    }
    static void CloseWireIfOpen() { if(HasTicket) CloseWire(); }

    // Report B, defect 3. A gem item lies on both floors, falls out of a chest or an enemy, and is one gem.
    static void GemItems()
    {
        NextRoom(seat=>{ Lying(seat,"SmallGem",10); Lying(seat,"MediumGem",14); Lying(seat,"BigGem",18); });
        Meet();
        int bank=Bank;
        Room(Gems(server).Length==3 && Gems(peer).Length==3 && Gems(peer).All(g=>peer.Native.TryOccurrence(g,out _)),
            $"three gems from the start are shared: host {Gems(server).Length}, guest {Gems(peer).Count(g=>peer.Native.TryOccurrence(g,out _))} of {Gems(peer).Length}");
        ItemDrop At(Seat seat,string kind) => Gems(seat).FirstOrDefault(g=>Named(g)==kind);
        // Native locks it while the grant is on its way. Nobody is paid, and it is still there for both.
        var locked=At(peer,"SmallGem"); Reach(peer,locked); PairNativeFixture.Set(locked,true,"pickLocked"); for(int i=0;i<4;i++) WireTurn();
        PairNativeFixture.Set(locked,false,"pickLocked");
        Room(!locked.destroyed && At(server,"SmallGem")!=null && OnePurse(bank),$"a gem that cannot be picked up at the moment is not lost: {Purses}");
        Collect(peer,locked);
        Room(At(server,"SmallGem")==null && At(peer,"SmallGem")==null && OnePurse(bank+250),$"the guest takes one, it is gone on both PCs and paid once: {Purses}, +{Bank-bank} of 250");
        var hostGem=At(server,"MediumGem"); var guestGem=At(peer,"MediumGem");
        // Both stand on it in the same moment. ItemDrop.fixedUpdate asks again on every frame.
        for(int frame=0;frame<6;frame++) { foreach(var (seat,gem) in new[]{(peer,guestGem),(server,hostGem)}) if(gem!=null && !gem.destroyed) { var hero=Me(seat); gem.onActivate(hero,false); } WireTurn(); }
        SettleWallet();
        Room(Gems(server).Length==1 && Gems(peer).Length==1 && OnePurse(bank+750),$"both stand on one gem, it is paid once: {Purses}, +{Bank-bank} of 750");
        if(At(server,"BigGem") is {} big) Collect(server,big);
        Room(Gems(peer).Length==0 && OnePurse(bank+1750),$"the host takes the last one: {Purses}, +{Bank-bank} of 1750");
        // Out of a chest, on both PCs one after the other.
        foreach(var seat in new[]{peer,server}) { SeatOn(seat); var d=(ItemDrop)ItemReward("HugeGem",26)(); var chest=Blank<TreasureChest>(); PairNativeFixture.Set(chest,26,"cx"); PairNativeFixture.Set(chest,5,"cy"); PairNativeFixture.Set(chest,1,"popIdx");
            Call(seat.Native,"ChestCooldown",(Hook_TreasureChest.orig_onCooldownEnd)((_,_,_)=>Born(seat,d)),chest,null,0); }
        for(int i=0;i<5;i++) WireTurn();
        Room(Gems(server).Length==1 && Gems(peer).Length==1 && Stray(peer).Length==0,"a chest gem is one gem");
        Collect(peer,Gems(peer)); SettleWallet();
        Room(Gems(server).Length==0 && Gems(peer).Length==0 && OnePurse(bank+3250),$"and is paid once: {Purses}, +{Bank-bank} of 3250");
        Room(Bank==WalletOf(server) && Me(peer).inventory.items.length==0 && Me(server).inventory.items.length==0,"no gem ends up in an inventory");
    }

    // The gem that only the guest has taken came back after every Save and Quit and Continue, and paid while he stood on it.
    static void GemsAndTheSave()
    {
        Props(typeof(dc.User),"mainGame mainGameData"); Props(typeof(GameData),"gameSeed curRunId");
        var user=Blank<dc.User>(); PairNativeFixture.Set(game,user,"user"); PairNativeFixture.Set(user,game,"mainGame");
        Stub(typeof(SharedLootRun),"RetrySave",typeof(SharedLootFix1),nameof(SaveNames));
        Stub(typeof(NativeHero),"Capture",typeof(SharedLootFix1),nameof(CaptureStandIn));
        NextRoom(seat=>{ Lying(seat,"MediumGem",14); Lying(seat,"SmallGem",20); Nugget(seat,30,205); });
        Meet();
        int bank=Bank;
        Collect(peer,Gems(peer).Where(g=>Named(g)=="MediumGem").ToArray());
        var nugget=Standing<GoldNugget>(peer).Single(); Swing(peer,nugget); for(int i=0;i<6;i++) WireTurn(); Collect(peer,Drops(peer).OfType<GoldOre>().ToArray());
        SettleWallet();
        for(int round=1;round<=3;round++)
        {
            // A real checkpoint: the host's world and the bank, confirmed by the partner. Both load it. Only the world's codec is a stand-in.
            var (kept,saved)=Checkpoint(user); int nuggets=Standing<GoldNugget>(server).Length;
            Room(saved==Bank && kept.SequenceEqual(new[]{"SmallGem"}) && nuggets==0,$"save {round}: bank {saved}, the world keeps [{string.Join(",",kept)}] and {nuggets} nuggets");
            NextRoom(seat=>{ foreach(var kind in kept) Lying(seat,kind,kind=="SmallGem" ? 20 : 14); for(int i=0;i<nuggets;i++) Nugget(seat,30,205); });
            // He stands where the gem was: native would pick it up without a key.
            var hero=Me(peer); foreach(var gem in Gems(peer).Where(g=>g.cx==14)) { ReadyItem(gem); gem.onActivate(hero,false); }
            Meet();
            Room(OnePurse(saved) && Gems(peer).Length==1,$"Continue {round}: nothing is paid by itself: {Purses}, was {saved}");
        }
        Room(Bank==bank+705,$"the gem and the nugget were paid once in all: +{Bank-bank} of 705");
    }
    // Native writes the world with its own codec. The kinds of what lies there are enough to see what comes back.
    static bool SaveNames(dc.User __0,bool __1)
    {
        var pair=server.Pair;
        Want(SharedLootRun.RequestSave(pair,__1,out var bank,out var proof) && SharedLootRun.CheckCapture(proof),"unsettled cut");
        var map=level.map.id.ToString();
        pair.Save(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Living().OfType<ItemDrop>().Select(Named).ToArray()),
            new(map,123,9,0,false,DateTimeOffset.UnixEpoch.ToString("O"),2,1){LootOrigins=SharedLootRun.SaveOrigins(map)},SavedHero(pair.Players.Local),loot:bank,proof:proof);
        retries++;
        return false;
    }
    static (string[] Items,int Bank) Checkpoint(dc.User user)
    {
        retries=0;
        Me(peer); PairNativeFixture.Set(game.data,123,"gameSeed"); PairNativeFixture.Set(game.data,9,"curRunId");
        Me(server); PairNativeIO.Save((_,_)=>throw new Exception("synchronous save"),user,false);
        for(int i=0;i<400 && retries==0;i++) WireTurn();
        for(int i=0;i<5;i++) WireTurn();
        Want(retries==1,$"{retries} checkpoints");
        var pair=server.Pair; pair.Flush();
        var question=pair.Confirmation(); var partner=question==null ? null : peer.Pair.FrozenHero(question);
        Want(partner!=null,"the guest did not freeze his hero");
        pair.ConfirmPeer(pair.Players.Peer,pair.CoopId,9,123,question.Challenge,partner.Encode()); pair.Flush();
        Want(PairStore.Playable(pair.Store.Head,out var loot),"the checkpoint is not playable");
        return (System.Text.Json.JsonSerializer.Deserialize<string[]>(pair.Store.Head.Files[PairStore.World]),(int)loot.Bank);
    }
    static T[] Standing<T>(Seat seat) where T:dc.Entity { SeatOn(seat); return Living().OfType<T>().ToArray(); }

    // The guest arrives on the gem before his ticket does. A coin waits for it, and so does the gem.
    static void GemBeforeTheTicket()
    {
        NextRoom(seat=>Lying(seat,"MediumGem",14));
        int bank=Bank;
        var gem=Gems(peer).Single(); int purse=WalletOf(peer);
        for(int frame=0;frame<30;frame++) { var hero=Me(peer); if(!gem.destroyed) gem.onActivate(hero,false); WireTurn(); }
        Room(!gem.destroyed && WalletOf(peer)==purse,$"without a ticket nothing is paid: +{WalletOf(peer)-purse}");
        Meet();
        for(int frame=0;frame<6 && !gem.destroyed;frame++) { var hero=Me(peer); gem.onActivate(hero,false); WireTurn(); }
        SettleWallet();
        Room(gem.destroyed && Gems(server).Length==0 && OnePurse(bank+500),$"with it he gets it at once, and once: {Purses}, +{Bank-bank} of 500");
        // The host is faster: he takes his gem before the guest has asked for the room at all.
        NextRoom(seat=>Lying(seat,"BigGem",14));
        bank=Bank;
        var mine=Gems(server).Single(); { var hero=Me(server); mine.onActivate(hero,false); WireTurn(); }
        Meet();
        Room(mine.destroyed && Gems(peer).Length==0 && OnePurse(bank+1000),$"the host was first, the guest's copy goes with the snapshot: {Purses}, +{Bank-bank} of 1000, {Gems(peer).Length} left");
    }

    // One player alone behind a door. The other one finds nothing there later, whoever comes first and however late.
    static void GemsApart()
    {
        foreach(bool guestFirst in new[]{true,false})
        {
            string who=guestFirst ? "guest first" : "host first"; int x=guestFirst ? 10 : 40;
            foreach(var seat in new[]{server,peer}) { var (main,mainFloor)=(seat.Level,seat.Floor); (seat.Level,seat.Floor)=(roomsOf[seat].Side,roomsOf[seat].SideFloor); Lying(seat,"HugeGem",x); Lying(seat,"SmallGem",x+9); (seat.Level,seat.Floor)=(main,mainFloor); SeatOn(seat); }
            int bank=Bank;
            var first=guestFirst ? peer : server; var second=guestFirst ? server : peer;
            void Goes(Seat seat,bool side) { if(seat==server) HostGoes(side); else GuestGoes(side); Later(); }
            Goes(first,true);
            Collect(first,Gems(first).Where(g=>Named(g)=="HugeGem").ToArray());
            Room(WalletOf(first)==bank+1500,$"{who}: the player who is alone there gets the gem: +{WalletOf(first)-bank} of 1500");
            Goes(first,false); Goes(second,true);
            var seen=Gems(second).Select(Named).ToArray();
            Room(seen.SequenceEqual(new[]{"SmallGem"}),$"{who}: the other one finds what is left: [{string.Join(",",seen)}]");
            Collect(second,Gems(second));
            Goes(second,false); Meet();
            Room(OnePurse(bank+1750),$"{who}: each gem was paid once: {Purses}, +{Bank-bank} of 1750");
            Goes(first,true); Room(Gems(first).Length==0,$"{who}: and the first one does not find the other gem again"); Goes(first,false); Meet();
        }
        // The guest kills alone, and leaves the gem. The host's copy of the enemy must not have one as well.
        SeatOn(server); HostGoes(true); Later();
        int before=Bank;
        KillAlone(ItemReward("BigGem",25),()=>Fresh(GoldAt(30,7))); DropsFall();
        HostGoes(false); Meet(); Later(); SettleWallet();
        Room(Gems(server).Length==1 && Gems(peer).Length==1 && Stray(peer).OfType<ItemDrop>().Count()==0,$"a gem from an enemy the guest killed alone is shared at the reunion: host {Gems(server).Length}, guest {Gems(peer).Length}");
        Collect(server,Gems(server)); Collect(peer,Drops(peer)); SettleWallet();
        Room(OnePurse(before+1007) && Drops(peer).Length==0,$"and paid once: {Purses}, +{Bank-before} of 1007");
    }

    // A nugget breaks on one PC, on the other one, or on both because the partner's weapon is mirrored. It pays once.
    static void Nuggets()
    {
        int x=10;
        foreach(string how in new[]{"the guest breaks it","the guest breaks it and his mirrored weapon does the same on the host's PC","the host breaks it","the host breaks it and his mirrored weapon is faster on the guest's PC","both at once"})
        {
            x+=6; var host=Nugget(server,x,205); var guest=Nugget(peer,x,205); SettleWallet();
            int bank=Bank; magnets.Clear();
            switch(how)
            {
                case "the guest breaks it": Swing(peer,guest); break;
                case "the guest breaks it and his mirrored weapon does the same on the host's PC": Swing(peer,guest); Swing(server,host,true); break;
                case "the host breaks it": Swing(server,host); break;
                case "the host breaks it and his mirrored weapon is faster on the guest's PC": Swing(peer,guest,true); Swing(server,host); break;
                default: Swing(server,host); Swing(peer,guest); break;
            }
            Room(Stray(peer).Length==0,$"{how}: no coin of the guest's own: {Stray(peer).Length}");
            for(int i=0;i<6;i++) WireTurn();
            Room(host.destroyed && guest.destroyed,$"{how}: it is gone on both PCs: host {host.destroyed}, guest {guest.destroyed}");
            Room(Drops(server).Length==4 && Drops(peer).Length==4 && Stray(peer).Length==0,$"{how}: the same four coins lie on both floors: {Drops(server).Length}/{Drops(peer).Length}");
            if(how.StartsWith("the guest")) Room(Drops(peer).All(magnets.Contains),"and fly to the guest who broke it");
            Collect(peer,Drops(peer).Take(2).ToArray()); Collect(server,Drops(server)); SettleWallet();
            Room(OnePurse(bank+205) && Drops(server).Length==0 && Drops(peer).Length==0,$"{how}: paid once: {Purses}, +{Bank-bank} of 205");
        }
        // Another nugget in the next column is not touched.
        var other=Nugget(server,70,50); var broken=Nugget(peer,71,60); var pair=Nugget(server,71,60);
        Swing(peer,broken); for(int i=0;i<6;i++) WireTurn();
        Room(!other.destroyed && pair.destroyed,"only the copy in the same place breaks");
    }

    // Alone in a room the own copy pays at once. The other one is gone when its player comes, also when he arrives on the floor late.
    static void NuggetsApart()
    {
        foreach(bool guest in new[]{true,false})
        {
            string who=guest ? "guest alone" : "host alone"; int x=guest ? 12 : 50;
            var own=new Dictionary<Seat,GoldNugget>();
            foreach(var seat in new[]{server,peer}) { var (main,mainFloor)=(seat.Level,seat.Floor); (seat.Level,seat.Floor)=(roomsOf[seat].Side,roomsOf[seat].SideFloor); own[seat]=Nugget(seat,x,205); (seat.Level,seat.Floor)=(main,mainFloor); SeatOn(seat); }
            var alone=guest ? peer : server; var other=guest ? server : peer; int bank=Bank;
            if(guest) GuestGoes(true); else HostGoes(true); Later();
            Swing(alone,own[alone]); Room(Drops(alone).Length==4,$"{who}: his own coins fall at once: {Drops(alone).Length} of 4");
            Collect(alone,Drops(alone));
            Room(WalletOf(alone)==bank+205,$"{who}: and pay: +{WalletOf(alone)-bank} of 205");
            Room(own[other].destroyed,$"{who}: the partner's copy is gone in the room he is not in");
            if(guest) GuestGoes(false); else HostGoes(false); Meet();
            Room(OnePurse(bank+205) && Drops(other).Length==0,$"{who}: paid once: {Purses}, +{Bank-bank} of 205");
        }
        // The host has broken it before the guest is on the floor. The guest walks past alone.
        foreach(var seat in new[]{server,peer}) { Me(seat); SharedLootRun.CommitExit(seat.Net,5); }
        CloseWireIfOpen();
        NextFloor(server); AddRoom(server,"next"); var first=Nugget(server,20,90); HostEnters(server.Level,server.Floor);
        int start=Bank; Swing(server,first); for(int i=0;i<4;i++) SharedLootRun.Frame();
        HostGoes(true);
        NextFloor(peer); AddRoom(peer,"next"); var late=Nugget(peer,20,90); Later();
        Room(late.destroyed,"a guest who arrives late finds no second nugget");
        if(!late.destroyed) { Swing(peer,late); Collect(peer,Drops(peer)); }
        HostGoes(false); Meet(); Collect(peer,Drops(peer)); SettleWallet();
        Room(OnePurse(start+90) && Drops(server).Length==0,$"and it was paid once: {Purses}, +{Bank-start} of 90");

        // The host has just walked through the door when the guest breaks one. His copy breaks when he is back: a hidden room has no
        // screen, no sound and no minimap of its own.
        {
            var hosts=Nugget(server,34,70); var guests=Nugget(peer,34,70); var gone=Pile(server,38); var guestPile=Pile(peer,38); SettleWallet(); int before=Bank;
            Swing(peer,guests); Swing(peer,guestPile); HostEnters(roomsOf[server].Side,roomsOf[server].SideFloor);
            Incoming(server,Outbound(peer)); if(HasTicket) CloseWire(); for(int i=0;i<4;i++) WireTurn(); Later();
            Room(!hosts.destroyed && gone.life==4,$"nothing breaks in the room that the host has left: {hosts.destroyed}, {gone.life} hits left");
            foreach(var coin in Drops(peer)) Reach(peer,coin);
            HostGoes(false); Meet();
            Room(hosts.destroyed && gone.life==3,$"both follow when he is back: {hosts.destroyed}, {gone.life} hits left");
            Collect(peer,Drops(peer)); SettleWallet();
            Room(OnePurse(before+160) && Drops(server).Length==0 && Drops(peer).Length==0,$"and pay once: {Purses}, +{Bank-before} of 160");
            HostGoes(true); HostGoes(false); Meet();
            Room(gone.life==3 && Drops(server).Length==0,$"another walk through the door pays nothing: {gone.life} hits left");
        }
    }

    // A new floor. The guest breaks a nugget and hits a pile before he has a ticket there, with and without the host on the floor.
    static void NuggetBeforeTheTicket()
    {
        foreach(bool hostThere in new[]{false,true})
        {
            string who=hostThere ? "the host is there" : "the host still loads";
            foreach(var seat in new[]{server,peer}) { Me(seat); SharedLootRun.CommitExit(seat.Net,5); }
            CloseWireIfOpen();
            GoldNugget hosts=null; PileOfGold hostPile=null; HiddenBlock hostWall=null;
            void HostArrives()
            { NextFloor(server); AddRoom(server,"next"); hosts=Nugget(server,20,90); hostPile=Pile(server,30); hostWall=Wall(server,40,"MediumGem"); HostEnters(server.Level,server.Floor); }
            if(hostThere) HostArrives();
            NextFloor(peer); AddRoom(peer,"next"); var guests=Nugget(peer,20,90); var guestPile=Pile(peer,30); var guestWall=Wall(peer,40,"MediumGem");
            for(int i=0;i<3;i++) WireTurn();
            int bank=Bank, purse=WalletOf(peer);
            Swing(peer,guests); Swing(peer,guestPile); Swing(peer,guestPile); Swing(peer,guestWall);
            foreach(var e in Drops(peer)) { if(e is ItemDrop gem) ReadyItem(gem); Reach(peer,e); }
            for(int i=0;i<3;i++) WireTurn();
            Room(WalletOf(peer)==purse && Drops(peer).Length==0,$"{who}: without a ticket his own coins are not there: +{WalletOf(peer)-purse}, {Drops(peer).Length} on the floor");
            if(!hostThere) HostArrives();
            for(int i=0;i<4;i++) WireTurn();
            Room(hosts.destroyed && hostPile.life==2 && hostWall.item==null,$"{who}: the host's copies follow: nugget {hosts.destroyed}, pile {hostPile.life} hits left, wall open {hostWall.item==null}");
            Meet(); Collect(peer,Drops(peer)); Collect(server,Drops(server)); SettleWallet();
            Room(OnePurse(bank+90+180+500) && Drops(peer).Length==0 && Drops(server).Length==0,$"{who}: and all of it was paid once: {Purses}, +{Bank-bank} of 770");
        }
    }

    // A pile pays with every hit: 90, 90, 90 and 230.
    static void GoldPiles()
    {
        int x=10;
        foreach(string how in new[]{"guest","guest, mirrored on the host's PC","host","one after the other"})
        {
            x+=6; var host=Pile(server,x); var guest=Pile(peer,x); SettleWallet(); int bank=Bank;
            for(int hit=1;hit<=4;hit++)
            {
                bool byGuest=how.StartsWith("guest") || how.StartsWith("one") && hit%2==0;
                if(byGuest) { Swing(peer,guest); if(how.Contains("mirrored")) Swing(server,host,true); } else Swing(server,host);
                for(int i=0;i<8;i++) WireTurn();
                Room(Math.Max(0,host.life)==4-hit && (hit==4 ? guest.destroyed && host.destroyed : guest.life==4-hit) && Stray(peer).Length==0,$"{how}, hit {hit}: both piles have {host.life}/{guest.life} hits left");
                // PileOfGold.drop #21179 only throws them. A nugget alone sends its coins to the hero.
                Room(!Drops(peer).Any(magnets.Contains),$"{how}, hit {hit}: the coins scatter around the pile");
                Collect(peer,Drops(peer)); SettleWallet();
            }
            Room(OnePurse(bank+500) && Drops(server).Length==0 && Drops(peer).Length==0,$"{how}: the pile paid once: {Purses}, +{Bank-bank} of 500");
        }
    }

    // Level.digHiddenBlocks #2367 marks the cell of a secret wall with 128, and the cell is still solid (1) when the wall has broken. The constructor
    // of an item (#10072 op780 to 945) hides what is born in such a cell, and canBeActivated #10049 refuses it. The wall lifts that for its own
    // item (HiddenBlock.onDie #24084 op443), and lays it down at its open side (op434 to 442). Nobody does so for a copy.
    static readonly List<ItemDrop> built=new();
    public static void BornInACell(ItemDrop __instance,Level __0,int __1,int __2)
    {
        bool hidden=(Cell(__0,__1,__2) & 129)==129;
        PairNativeFixture.Set(__instance,!hidden,"visible"); PairNativeFixture.Set(__instance,hidden,"wasHidden");
        PairNativeFixture.Set(__instance,0.5,"xr"); PairNativeFixture.Set(__instance,0.5,"yr");
        built.Add(__instance);
    }
    static int Cell(Level room,int x,int y) => room.map.collisions is {} cells ? System.Runtime.InteropServices.Marshal.ReadInt32(cells.bytes,(y*room.map.wid+x)*4) : 0;
    static void SecretCells(Level room,params int[] columns)
    {
        const int Wide=80, High=20;
        var bytes=System.Runtime.InteropServices.Marshal.AllocHGlobal(Wide*High*4);
        for(int i=0;i<Wide*High;i++) System.Runtime.InteropServices.Marshal.WriteInt32(bytes,i*4,i/Wide==5 && columns.Contains(i%Wide) ? 129 : i/Wide>5 ? 1 : 0);
        var cells=Blank<ArrayBytes_Int>(); PairNativeFixture.Set<nint>(cells,bytes,"bytes"); PairNativeFixture.Set(cells,Wide*High,"length");
        PairNativeFixture.Set(room.map,cells,"collisions"); PairNativeFixture.Set(room.map,Wide,"wid"); PairNativeFixture.Set(room.map,High,"hei");
    }
    static void GemsOfAWallAreSeen()
    {
        Props(typeof(dc.level.LevelMap),"collisions"); Props(typeof(ArrayBytes_Int),"bytes"); Props(typeof(dc.Entity),"visible xr yr dir"); Props(typeof(ItemDrop),"wasHidden");
        Stub(typeof(dc.Entity),"cancelVelocities",typeof(PairNativeFixture),nameof(PairNativeFixture.Skip));
        Hooks.Patch(typeof(ItemDrop).GetConstructors().Single(c=>c.GetParameters().Length==6),postfix:new HarmonyMethod(typeof(SharedLootFix1),nameof(BornInACell)));
        int[] columns={12,18,24,30,36,42};
        foreach(var seat in new[]{server,peer}) SecretCells(roomsOf[seat].Main,columns);
        int next=0;
        foreach(string when in new[]{"together","apart"})
            foreach(bool byGuest in new[]{true,false})
            {
                string who=$"{when}, {(byGuest ? "guest" : "host")} breaks it"; int x=columns[next++], dir=byGuest ? 1 : -1;
                var copies=new Dictionary<Seat,HiddenBlock>();
                foreach(var seat in new[]{server,peer}) { copies[seat]=Wall(seat,x,"MediumGem"); PairNativeFixture.Set(copies[seat],dir,"dir"); }
                SettleWallet(); int bank=Bank; built.Clear();
                var breaker=byGuest ? peer : server;
                if(when=="apart") { if(byGuest) HostGoes(true); else GuestGoes(true); Later(); }
                Swing(breaker,copies[breaker]); for(int i=0;i<6;i++) WireTurn();
                if(when=="apart") { if(byGuest) HostGoes(false); else GuestGoes(false); Meet(); for(int i=0;i<4;i++) WireTurn(); }
                // The copy of the PC whose own wall has not thrown the gem out.
                var copy=built.SingleOrDefault(d=>!d.destroyed);
                Room(copy!=null && Gems(server).Length==1 && Gems(peer).Length==1,$"{who}: one gem for both, one of the two built by the mod: {built.Count}, {Gems(server).Length}/{Gems(peer).Length}");
                Room(copy is { visible:true, wasHidden:false } && copy.xr==(dir==1 ? .6 : .4) && copy.yr==1,$"{who}: it can be seen and taken where the wall lays its own one: visible={copy?.visible}, hidden={copy?.wasHidden}, {copy?.xr:0.##},{copy?.yr:0.##}");
                Room(new[]{server,peer}.All(seat=>Cell(roomsOf[seat].Main,x,5)==129),$"{who}: the cell stays as the game has it: {Cell(roomsOf[server].Main,x,5)}/{Cell(roomsOf[peer].Main,x,5)}");
                Collect(peer,Gems(peer)); SettleWallet();
                Room(OnePurse(bank+500),$"{who}: paid once: {Purses}, +{Bank-bank} of 500");
            }
        // Beside a wall nothing changes.
        built.Clear(); SeatOn(server); var chest=(ItemDrop)ItemReward("TwinDaggers",50)(); Born(server,chest); for(int i=0;i<6;i++) WireTurn();
        Room(built.Count==1 && built[0].visible && built[0].xr==.5,$"an item anywhere else is built as before: {built.Count}, {(built.Count>0 ? built[0].xr : 0):0.##}");
    }

    // One player opens a wall and a floor with a gem alone. The other one comes later and hits the place, also after a Continue.
    static void WallsApart()
    {
        Props(typeof(HSprite),"lib groupName destroyed"); Props(typeof(dc.libs.heaps.slib.SpriteLib),"groups"); Props(typeof(Level),"scroller"); Props(typeof(dc.Entity),"outlineShader");
        Stub(typeof(dc.haxe.ds.StringMap),"exists",typeof(SharedLootFix1),nameof(KnownGroup));
        Hooks.Patch(typeof(HSprite).GetMethods().Single(m=>m.Name=="set" && m.GetParameters()[2].ParameterType==typeof(int).MakeByRefType()),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(ShowGroup)));
        foreach(bool byGuest in new[]{true,false})
        {
            string who=byGuest ? "guest alone" : "host alone"; int x=byGuest ? 12 : 60;
            var alone=byGuest ? peer : server; var other=byGuest ? server : peer;
            var walls=new Dictionary<Seat,dc.Entity[]>();
            foreach(var seat in new[]{server,peer})
            {
                walls[seat]=new dc.Entity[]{Wall(seat,x,"MediumGem"),Ground(seat,x+9,"SmallGem")};
                foreach(var wall in walls[seat])
                {
                    var spr=Blank<HSprite>(); var lib=Blank<dc.libs.heaps.slib.SpriteLib>(); PairNativeFixture.Set(lib,Blank<dc.haxe.ds.StringMap>(),"groups");
                    PairNativeFixture.Set(spr,lib,"lib"); PairNativeFixture.Set(spr,PairNativeFixture.Text("wallSecret"),"groupName"); PairNativeFixture.Set(wall,spr,"spr");
                }
            }
            SettleWallet(); int bank=Bank; groups.Clear();
            if(byGuest) HostGoes(true); else GuestGoes(true); Later();
            foreach(var wall in walls[alone]) Swing(alone,wall);
            Room(Drops(alone).Length==2,$"{who}: both gems fall at once: {Drops(alone).Length} of 2");
            Collect(alone,Drops(alone));
            Room(WalletOf(alone)==bank+750,$"{who}: and pay: +{WalletOf(alone)-bank} of 750");
            if(byGuest) HostGoes(false); else GuestGoes(false); Meet();
            Room(walls[other].All(w=>groups.Contains(PairNativeFixture.Get<HSprite>(w,"spr"))),$"{who}: the partner sees the wall and the floor broken");
            // As a save keeps them: the item and the lives are fields of the entity.
            var kept=walls[server].Select(w=>(Item:Inside(w),w.life)).ToArray();
            string crash=Crash(()=>{ foreach(var wall in walls[other]) { Swing(other,wall); Swing(other,wall); } });
            Room(crash==null && Drops(other).Length==0,$"{who}: the partner hits the empty places, and nothing happens: {crash ?? "no error"}, {Drops(other).Length} drops");
            crash=Crash(()=>{ foreach(var wall in walls[other]) KillFixture(wall); });
            Room(crash==null,$"{who}: nor when something else kills them: {crash ?? "no error"}");
            Room(OnePurse(bank+750),$"{who}: paid once: {Purses}, +{Bank-bank} of 750");
            var loaded=new Dictionary<Seat,dc.Entity[]>();
            NextRoom(seat=>loaded[seat]=new dc.Entity[]{Wall(seat,x,"MediumGem"),Ground(seat,x+9,"SmallGem")}.Select((w,i)=>{
                if(w is HiddenBlock block) block.item=kept[i].Item; else ((HiddenGroundBlock)w).item=kept[i].Item;
                PairNativeFixture.Set(w,kept[i].life,"life"); return w; }).ToArray());
            Meet(); bank=Bank;
            crash=Crash(()=>{ foreach(var seat in new[]{server,peer}) foreach(var wall in loaded[seat]) Swing(seat,wall); });
            SettleWallet();
            Room(crash==null && OnePurse(bank) && Drops(server).Length==0,$"{who}: after a Continue both can hit them: {crash ?? "no error"}, +{Bank-bank}");
        }

        // A cursed chest belongs to the player who opens it, apart as well. Only its money is shared.
        foreach(string when in new[]{"guest alone","his loot world is closed for a moment"})
        {
            bool apart=when=="guest alone"; int x=apart ? 24 : 34;
            CursedChest Make(Seat seat) { var c=Placed<CursedChest>(seat,x); var contents=Blank<ArrayObj>(); Append(contents,Dressed(Item("CursedAxe"))); Append(contents,Item("HugeGem")); PairNativeFixture.Set(c,contents,"contents"); return c; }
            var hosts=Make(server); var guests=Make(peer); SettleWallet(); int bank=Bank;
            if(apart) { HostGoes(true); Later(); } else CloseWire();
            ItemDrop Next() { SeatOn(peer); ItemDrop made=null; var item=(InventItem)guests.contents.getDyn(0); guests.contents.remove(item);
                Through(peer,"Hook_CursedChest.onCooldownEnd",(Hook_CursedChest.orig_onCooldownEnd)((c,_,_)=>made=Out(peer,c,item)),guests,null,0); return made; }
            var axe=Next(); var gem=Next(); for(int i=0;i<3;i++) WireTurn();
            if(apart) HostGoes(false); Meet();
            Room(!axe.destroyed && peer.Native.IsPersonal((axe.HashlinkPointer,axe.__uid)) && !Weapons(server).Any(d=>Named(d)=="CursedAxe"),$"{when}: the weapon of his cursed chest is his, the host has his own: there {!axe.destroyed}, host [{Shared(server)}]");
            Room(hosts.contents.length==1 && Gems(server).Length==1 && Gems(peer).Length==1,$"{when}: its gem is one gem: {Gems(server).Length}/{Gems(peer).Length}, the host's chest keeps {hosts.contents.length} of 1");
            Collect(peer,axe); Collect(server,Gems(server)); SettleWallet();
            Room(Holds(Me(peer),axe.item) && OnePurse(bank+1500),$"{when}: he takes the weapon, and the gem is paid once: {Purses}, +{Bank-bank} of 1500");
        }
    }
    static readonly HashSet<HSprite> groups=new(ReferenceEqualityComparer.Instance);
    public static bool KnownGroup(dc.String __0,ref bool __result) { __result=PairNativeFixture.Get<string>(__0,"text")=="wallSecretBroken"; return false; }
    public static bool ShowGroup(HSprite __instance,dc.String __1) { if(PairNativeFixture.Get<string>(__1,"text")=="wallSecretBroken") groups.Add(__instance); return false; }

    // BetterSecrets makes the gem of a wall bigger. The gear of the player who breaks it counts. The host's PC throws the gem out, and native
    // looks at the host there, so his gear helps the guest as well.
    static void BetterSecretsOfTheBreaker()
    {
        int x=10;
        foreach(var (guestWears,hostWears) in new[]{(true,false),(false,true),(true,true),(false,false)})
            foreach(bool byGuest in new[]{true,false})
                foreach(bool floorBlock in new[]{false,true})
                {
                    x+=3; secretive.Clear(); if(guestWears) secretive.Add(Me(peer).inventory); if(hostWears) secretive.Add(Me(server).inventory);
                    dc.Entity Make(Seat seat) => floorBlock ? Ground(seat,x,"MediumGem") : Wall(seat,x,"MediumGem");
                    var host=Make(server); var guest=Make(peer); SettleWallet(); int bank=Bank, want=hostWears || byGuest && guestWears ? 1000 : 500;
                    Swing(byGuest ? peer : server,byGuest ? guest : host); for(int i=0;i<6;i++) WireTurn();
                    Collect(peer,Gems(peer)); SettleWallet();
                    Room(OnePurse(bank+want) && Gems(server).Length==0,$"{(floorBlock ? "floor" : "wall")}, {(byGuest ? "guest" : "host")} breaks it, worn by{(guestWears ? " guest" : "")}{(hostWears ? " host" : "")}{(guestWears || hostWears ? "" : " nobody")}: +{Bank-bank} of {want}");
                }
        secretive.Clear();
    }

    // The camp fire of the Shovel Knight pays 5000 in three hits, once for both.
    static void CampFire()
    {
        int x=10;
        foreach(string how in new[]{"guest","guest, mirrored on the host's PC","host","host, mirrored on the guest's PC","one after the other","guest alone"})
        {
            x+=9; var host=Placed<ShovelCampFire>(server,x); var guest=Placed<ShovelCampFire>(peer,x); SettleWallet(); int bank=Bank;
            bool apart=how=="guest alone"; if(apart) { HostGoes(true); Later(); }
            for(int hit=1;hit<=3;hit++)
            {
                bool byGuest=how.StartsWith("guest") || how.StartsWith("one") && hit%2==0; var (own,copy)=byGuest ? (guest,host) : (host,guest);
                Dig(byGuest ? peer : server,own); if(how.Contains("mirrored")) Dig(byGuest ? server : peer,copy,true);
                for(int i=0;i<10;i++) WireTurn();
                Room(own.life==3-hit && (hit==3 ? own.destroyed && copy.destroyed : copy.life==3-hit),$"{how}, hit {hit}: both fires have {host.life}/{guest.life} hits left");
            }
            if(apart) { Room(Gems(server).Length==0,$"{how}: the host has no gem of it yet"); HostGoes(false); Meet(); Later(); }
            // The stroke has missed on the partner's own PC. Then it has not happened.
            { var spare=Placed<ShovelCampFire>(server,x+4); for(int i=0;i<4;i++) Dig(server,spare,true); Room(spare.life==3 && !spare.destroyed,$"{how}: a mirrored Shovel alone digs nothing: {spare.life} hits left"); spare.destroy(); }
            SettleWallet();
            Room(Gems(server).Length==13 && Gems(peer).Length==13 && Stray(peer).Length==0,$"{how}: 13 gems lie there for both: {Gems(server).Length}/{Gems(peer).Length}");
            for(int i=0;Gems(server).Length!=0 && i<40;i++) { var seat=i%2==0 ? peer : server; Collect(seat,Gems(seat).Take(1).ToArray()); }
            SettleWallet();
            Room(OnePurse(bank+5000) && Gems(peer).Length==0,$"{how}: paid once: {Purses}, +{Bank-bank} of 5000");
        }
    }

    // The mutation Ygdar Orus Li Ox saves a hero and throws his cells around him. They are his, and only he picks them up.
    static void CellsOfTheSavedHero()
    {
        foreach(string how in new[]{"guest","host","guest alone","host alone"})
        {
            var saved=how.StartsWith("guest") ? peer : server; var other=saved==peer ? server : peer; bool apart=how.EndsWith("alone");
            if(apart) { if(saved==peer) HostGoes(true); else GuestGoes(true); Later(); }
            Me(saved).cells=120; int cells=Me(other).cells;
            var burst=Yolo(saved);
            Room(burst.Length==3 && burst.All(c=>!c.destroyed) && Me(saved).cells==0,$"{how}: his cells lie around him: {burst.Count(c=>!c.destroyed)} of 3");
            for(int i=0;i<4;i++) WireTurn();
            Room(burst.All(c=>!c.destroyed) && Drops(other).Length==0,$"{how}: nobody else sees them: {Drops(other).Length}");
            foreach(var cell in burst) if(!cell.destroyed) Touch(saved,cell);
            SettleApart();
            Room(Me(saved).cells==120 && Me(other).cells==cells,$"{how}: he has them again, the partner gets none: {Me(saved).cells} of 120, partner +{Me(other).cells-cells}");
            if(apart) { if(saved==peer) HostGoes(false); else GuestGoes(false); }
            Meet(); Room(Me(saved).cells==120 && Me(other).cells==cells && Drops(saved).Length==0,$"{how}: and nothing changes later: partner +{Me(other).cells-cells}");
        }
    }

    // LoreManager.onDropLoot #4360, SlayTheSpireNeow.dropItem #26317, GuacameleeChicken.dropItem #18757: a new item without an enemy or a
    // chest. Each player plays his own scene, so nobody else throws it out for him.
    static void GiftsOfAScene()
    {
        foreach(bool toGuest in new[]{true,false})
        {
            string who=toGuest ? "guest" : "host"; var owner=toGuest ? peer : server; var other=toGuest ? server : peer;
            SeatOn(owner); var gift=(ItemDrop)ItemReward("TwinDaggers",30)(); Born(owner,gift); for(int i=0;i<6;i++) WireTurn(); SettleWallet();
            Room(!gift.destroyed && Shared(server)=="TwinDaggers" && Shared(peer)=="TwinDaggers" && SameIds(),$"{who}: the weapon lies there for both: host [{Shared(server)}], guest [{Shared(peer)}]");
            Collect(owner,gift); SettleWallet();
            Room(Holds(Me(owner),gift.item) && Weapons(server).Length==0 && Weapons(peer).Length==0,$"{who}: he takes it, once");
            SeatOn(owner); var second=(ItemDrop)ItemReward("OldBow",32)(); Born(owner,second); int held=Me(owner).inventory.items.length;
            Collect(owner,second); SettleWallet();
            Room(Me(owner).inventory.items.length==held+1 && Weapons(server).Length==0 && Weapons(peer).Length==0,$"{who}: he takes the next one in the same moment");
            // He is alone in the room and leaves it lying there. The other one comes later.
            if(toGuest) HostGoes(true); else GuestGoes(true); Later();
            SeatOn(owner); var left=(ItemDrop)ItemReward("LeftSword",34)(); Born(owner,left); var key=Weapon("ShopKey",false); Born(owner,key); for(int i=0;i<3;i++) WireTurn();
            if(toGuest) HostGoes(false); else GuestGoes(false); Meet(); Later(); SettleWallet();
            Room(!left.destroyed && Weapons(other).Select(Named).SequenceEqual(new[]{"LeftSword"}) && Weapons(owner).Count(d=>owner.Native.TryOccurrence(d,out _))==1,
                $"{who} alone: the partner finds the weapon that he has left, and nothing else: [{Shared(other)}]");
            foreach(var d in Weapons(owner)) { ReadyItem(d); if(Named(d)=="LeftSword") Collect(owner,d); else d.destroy(); } SettleWallet();
        }
    }

    // The scene of a Z-door (cine.AfterZDoor, 30 to 60 frames in the logs). The hero stands in the next room already, but its epoch
    // comes only when the scene has ended (CoopSyncFixes.ActiveBranch). HostGoes does both in one step.
    static void HostInTheDoor(bool side)
    {
        var rooms=roomsOf[server];
        server.Level=side ? rooms.Side : rooms.Main; server.Floor=side ? rooms.SideFloor : rooms.MainFloor;
        SeatOn(server); PairNativeFixture.Set(Me(server),server.Level,"_level");
        for(int i=0;i<30;i++) SharedLootRun.Frame();
    }

    // The partner has broken his copies, and his lines reach a player who comes through the door into that room at the moment.
    static void SpentInTheDoor()
    {
        foreach(bool hostComes in new[]{true,false})
        {
            string who=hostComes ? "the host comes in" : "the guest comes in"; int x=hostComes ? 12 : 50;
            var alone=hostComes ? peer : server; var other=hostComes ? server : peer;
            var copies=new Dictionary<Seat,dc.Entity[]>();
            foreach(var seat in new[]{server,peer}) copies[seat]=new dc.Entity[]{Nugget(seat,x,205),Wall(seat,x+4,"MediumGem"),Ground(seat,x+8,"SmallGem")};
            SettleWallet(); int bank=Bank;
            if(hostComes) HostGoes(true); else GuestGoes(true); Later();
            if(hostComes) HostInTheDoor(false); else GuestStands(false);
            foreach(var fixture in copies[alone]) Swing(alone,fixture);
            Room(Drops(alone).Length==6,$"{who}: the other player is paid by his own copies: {Drops(alone).Length} of 6");
            Incoming(other,Outbound(alone));
            Room(copies[other][0].destroyed && copies[other].Skip(1).All(w=>Inside(w)==null) && Drops(other).Length==0,$"{who}: his copies break and nothing falls out of them: {Drops(other).Length}");
            foreach(var e in Drops(alone)) { if(e is ItemDrop gem) ReadyItem(gem); Touch(alone,e); }
            if(hostComes) HostGoes(false); else GuestGoes(false); Meet();
            Collect(other,Drops(other)); SettleWallet();
            Room(OnePurse(bank+955) && Drops(server).Length==0 && Drops(peer).Length==0,$"{who}: paid once: {Purses}, +{Bank-bank} of 955");
        }
    }

    // The host has walked out, and the guest knows it. His loot world stays open until the door scene of the host has ended.
    static void BrokenBehindTheHost()
    {
        var copies=new Dictionary<Seat,dc.Entity[]>();
        foreach(var seat in new[]{server,peer}) copies[seat]=new dc.Entity[]{Nugget(seat,12,205),Wall(seat,16,"MediumGem"),Pile(seat,20)};
        SettleWallet(); int bank=Bank;
        HostInTheDoor(true); Incoming(peer,Outbound(server)); Incoming(server,Outbound(peer));
        Me(peer); Want(peer.Native.Enabled,"the guest's loot world is still open");
        foreach(var fixture in copies[peer]) Swing(peer,fixture);
        Room(Drops(peer).OfType<GoldOre>().Sum(c=>c.value)==295 && Gems(peer).Length==1,$"his own copies pay: {Drops(peer).OfType<GoldOre>().Sum(c=>c.value)} of 295 gold, {Gems(peer).Length} of 1 gem");
        foreach(var coin in Drops(peer).OfType<GoldOre>()) Touch(peer,coin);
        Room(WalletOf(peer)==bank+295,$"and he gets the gold at once: +{WalletOf(peer)-bank} of 295");
        HostGoes(true); Later();
        Room(copies[server][0].destroyed && Inside(copies[server][1])==null && copies[server][2].life==3 && Drops(server).Length==0,"the host's copies follow without a coin");
        HostGoes(false); Meet();
        Room(Gems(server).Length==1 && Gems(peer).Length==1 && Stray(peer).Length==0,$"the gem that he has left is there for both: {Gems(server).Length}/{Gems(peer).Length}");
        // The next hit of the pile pays out of the host's copy again.
        Swing(peer,copies[peer][2]); for(int i=0;i<6;i++) WireTurn();
        Room(copies[server][2].life==2 && copies[peer][2].life==2 && Stray(peer).Length==0,$"together again: {copies[server][2].life}/{copies[peer][2].life} hits left, {Stray(peer).Length} coins of his own");
        Collect(server,Gems(server)); Collect(peer,Drops(peer)); SettleWallet();
        Room(OnePurse(bank+885) && Drops(server).Length==0 && Drops(peer).Length==0,$"paid once: {Purses}, +{Bank-bank} of 885");
    }

    // The gift of a scene falls on the guest's PC while his loot world is closed, or before its first snapshot has ended.
    static void GiftsInTheDoor()
    {
        foreach(string when in new[]{"the host comes back","the snapshot still runs","a new floor"})
        {
            if(when=="a new floor") { NextRoom(_=>{}); for(int i=0;i<3;i++) WireTurn(); }
            else { HostGoes(true); Later(); HostGoes(false); }
            if(when=="the snapshot still runs") { SeatOn(peer); OpenWire(); SharedLootRun.Frame(); }
            Want(peer.Native.Enabled==(when=="the snapshot still runs") && !peer.Channel.Settled,when);
            int bank=Bank;
            SeatOn(peer); var bow=(ItemDrop)ItemReward("TwinDaggers",30)(); Born(peer,bow);
            var gem=(ItemDrop)ItemReward("BigGem",33)(); Born(peer,gem);
            var quick=(ItemDrop)ItemReward("SmallGem",36)(); Born(peer,quick); Reach(peer,quick);
            Room(quick.destroyed && WalletOf(peer)==bank+250,$"{when}: he can take one at once: +{WalletOf(peer)-bank} of 250");
            if(HasTicket) SettleWallet(); else Meet();
            for(int i=0;i<4;i++) WireTurn(); SettleWallet();
            Room(!bow.destroyed && !gem.destroyed && Shared(server)=="BigGem,TwinDaggers" && Shared(peer)=="BigGem,TwinDaggers" && SameIds(),$"{when}: the gifts lie there for both: host [{Shared(server)}], guest [{Shared(peer)}]");
            Collect(peer,gem); Collect(server,Weapons(server)); SettleWallet();
            Room(OnePurse(bank+1250) && Weapons(server).Length==0 && Weapons(peer).Length==0,$"{when}: and are there once: {Purses}, +{Bank-bank} of 1250");
            foreach(var seat in new[]{server,peer}) PairNativeFixture.Set(Me(seat).inventory,Blank<ArrayObj>(),"items");
        }
        // What comes with a floor or out of a save lies on both PCs. ItemDrop.init runs for it before the player has a frame there
        // (Level.finalizeCreation #2321, Level.onReload #2352). The weapon of an enemy that falls before the ticket is no gift either.
        var rows=new Dictionary<Seat,List<(HashlinkVirtual Read,bool[] Cast)>>();
        NextRoom(seat=>{ Born(seat,(ItemDrop)ItemReward("OldBow",20)()); Born(seat,(ItemDrop)ItemReward("SmallGem",23)()); rows[seat]=new(); Push(Queue(seat),rows[seat],1); });
        for(int i=0;i<3;i++) WireTurn();
        foreach(var seat in new[]{peer,server}) Fall(seat,Queue(seat),rows[seat],new[]{ItemReward("LeftSword",26)});
        Meet(); for(int i=0;i<4;i++) WireTurn(); SettleWallet();
        Room(Shared(server)=="LeftSword,OldBow,SmallGem" && Shared(peer)=="LeftSword,OldBow,SmallGem" && SameIds(),$"what both PCs have from the start is no gift: host [{Shared(server)}], guest [{Shared(peer)}]");
    }

    static void WallsAndCursedChests()
    {
        // A gem in a wall breaks the wall for both.
        foreach(bool byGuest in new[]{true,false})
        {
            string who=byGuest ? "guest" : "host"; int x=byGuest ? 12 : 24;
            var host=Wall(server,x,"MediumGem"); var guest=Wall(peer,x,"MediumGem"); int bank=Bank;
            Swing(byGuest ? peer : server,byGuest ? guest : host); for(int i=0;i<6;i++) WireTurn();
            Room(host.item==null && guest.item==null && Gems(server).Length==1 && Gems(peer).Length==1 && Stray(peer).Length==0,$"{who}: the wall is open for both, one gem fell out: {Gems(server).Length}/{Gems(peer).Length}");
            Collect(peer,Gems(peer)); SettleWallet();
            Room(OnePurse(bank+500) && Gems(server).Length==0,$"{who}: paid once: {Purses}, +{Bank-bank} of 500");
        }
        // Food stays what it is: each player finds his own.
        var hostFood=Wall(server,30,"TwinDaggers"); var guestFood=Wall(peer,30,"TwinDaggers");
        Swing(peer,guestFood); for(int i=0;i<4;i++) WireTurn();
        Room(guestFood.item==null && hostFood.item!=null,"a wall without money breaks only for the player who hits it");
        foreach(var d in Drops(peer)) d.destroy();

        // Each player has his own cursed chest and his own curse. The money in it is there once.
        foreach(bool byGuest in new[]{true,false})
        {
            string who=byGuest ? "guest" : "host"; int x=byGuest ? 40 : 60;
            CursedChest Make(Seat seat) { var c=Placed<CursedChest>(seat,x); var contents=Blank<ArrayObj>(); Append(contents,Item("HugeGem")); Append(contents,Dressed(Item("CursedAxe"))); PairNativeFixture.Set(c,contents,"contents"); return c; }
            var copies=new Dictionary<Seat,CursedChest>{[server]=Make(server),[peer]=Make(peer)};
            var opener=byGuest ? peer : server; var other=byGuest ? server : peer; int bank=Bank;
            // CursedChest.onCooldownEnd #9550: contents.shift, then a new ItemDrop.
            ItemDrop Next(Seat seat) { SeatOn(seat); var chest=copies[seat]; ItemDrop made=null; if(chest.contents.length==0) return null; var item=(InventItem)chest.contents.getDyn(0); chest.contents.remove(item);
                Through(seat,"Hook_CursedChest.onCooldownEnd",(Hook_CursedChest.orig_onCooldownEnd)((c,_,_)=>made=Out(seat,c,item)),chest,null,0); return made; }
            Next(opener); for(int i=0;i<8;i++) WireTurn();
            Room(Gems(server).Length==1 && Gems(peer).Length==1 && Stray(peer).Length==0,$"{who} opens a cursed chest: both see its gem: {Gems(server).Length}/{Gems(peer).Length}");
            Room(copies[other].contents.length==1,$"{who}: the partner's chest keeps the rest: {copies[other].contents.length} of 1");
            var axe=Next(opener); var mine=Next(other); for(int i=0;i<6;i++) WireTurn();
            Room(axe!=null && mine!=null && Named(axe)=="CursedAxe" && Named(mine)=="CursedAxe" && !axe.destroyed && !mine.destroyed,$"{who}: the weapon is there for each of them");
            Collect(server,Gems(server)); SettleWallet();
            Room(OnePurse(bank+1500) && Gems(peer).Length==0,$"{who}: the gem was paid once: {Purses}, +{Bank-bank} of 1500");
            axe?.destroy(); mine?.destroy();
        }
    }

    // Report B, defect 10. The shown amount is the bank, whoever stands where.
    static void OnePurseInTwoRooms()
    {
        foreach(bool hostAway in new[]{false,true})
        {
            string who=hostAway ? "host behind the door" : "guest behind the door";
            if(hostAway) HostGoes(true); else GuestGoes(true); Later();
            int bank=Bank;
            var coin=Fresh(HostCoin(30,20)); Init(server.Native,coin); Touch(server,coin); SettleApart();
            Room(OnePurse(bank+20),$"{who}: the host collects 20, both see it: {Purses}");
            NativeAdd(Me(peer),35); SettleApart();
            Room(OnePurse(bank+55),$"{who}: the guest collects 35, both see it: {Purses}");
            NativeSpend(Me(peer),40); NativeAdd(Me(peer),3); SettleApart();
            Room(OnePurse(bank+18),$"{who}: the guest buys for 40 and finds 3: {Purses}");
            NativeSpend(Me(server),10); SettleApart();
            Room(OnePurse(bank+8),$"{who}: the host buys for 10: {Purses}");
            // Both spend at the same moment. The one bank decides as it does in one room.
            NativeAdd(Me(server),30); NativeSpend(Me(peer),5); SettleApart();
            Room(OnePurse(bank+33),$"{who}: at the same moment: {Purses}");
            // A line that is late or comes twice changes nothing.
            NativeAdd(Me(peer),7); var purse=Outbound(peer); Incoming(server,purse.Concat(purse).ToArray()); var reply=Outbound(server); Incoming(peer,reply.Concat(reply).ToArray()); SettleApart();
            Room(OnePurse(bank+40),$"{who}: repeated lines: {Purses}");
            if(hostAway) HostGoes(false); else GuestGoes(false); Meet();
            Room(OnePurse(bank+40) && Healthy,$"{who}: and after the reunion: {Purses}");
            NativeAdd(Me(peer),2); NativeAdd(Me(server),3); SettleWallet();
            Room(OnePurse(bank+45),$"{who}: the journal goes on as before: {Purses}");
        }
        // The guest has just been paid for a coin when one of them walks through the door. The host's answer is still on its way.
        foreach(string who in new[]{"the guest leaves","the host leaves","the host leaves, and the answer needs longer than the door scene"})
        {
            bool hostLeaves=who!="the guest leaves";
            SeatOn(server); Init(server.Native,Fresh(GoldAt(30,20))); SettleWallet(); int bank=Bank;
            SeatOn(peer); var coin=Living().OfType<GoldOre>().Single(); Reach(peer,coin); Incoming(server,Outbound(peer)); Incoming(peer,Outbound(server));
            Want(WalletOf(peer)==bank+20,"the grant pays the guest at once");
            int low=int.MaxValue; void Look() => low=Math.Min(low,WalletOf(peer));
            if(who.EndsWith("scene")) HostInTheDoor(true);
            if(hostLeaves) { HostEnters(roomsOf[server].Side,roomsOf[server].SideFloor); if(HasTicket) CloseWire(); Marker(server); } else { GuestStands(true); Marker(peer); }
            for(int i=0;i<8;i++) { var up=Outbound(peer); Look(); var down=Outbound(server); Incoming(peer,down); Look(); Incoming(server,up); Look(); }
            Room(low==bank+20,$"{who}: the shown amount does not fall for a moment: {low-bank} of 20");
            if(hostLeaves) HostGoes(false); else GuestGoes(false); Meet();
            Room(OnePurse(bank+20),$"{who}: {Purses}");
        }
        // The link is gone for the guest while he is alone. Nothing is paid twice when the lines run again.
        GuestGoes(true); Later(); int before=Bank;
        NativeAdd(Me(peer),11); var lost=Outbound(peer); NativeAdd(Me(peer),4); SettleApart(); Incoming(server,lost); SettleApart();
        Room(OnePurse(before+15),$"an old total after a newer one: {Purses}, +{Bank-before} of 15");
    }
    static GoldOre HostCoin(int x,int value) { SeatOn(server); return GoldAt(x,value); }

    // The host is behind a door on the new floor before the guest has a ticket there. He sees the bank all the same.
    static void PurseOfALateGuest()
    {
        foreach(var seat in new[]{server,peer}) { Me(seat); SharedLootRun.CommitExit(seat.Net,5); }
        CloseWireIfOpen();
        NextFloor(server); AddRoom(server,"next"); HostEnters(server.Level,server.Floor); HostGoes(true);
        NativeAdd(Me(server),25); SharedLootRun.Frame();
        NextFloor(peer); AddRoom(peer,"next"); Later(); SettleApart();
        Room(WalletOf(peer)==Bank && WalletOf(server)==Bank,$"on a new floor: {Purses}");
        NativeAdd(Me(peer),6); SettleApart();
        Room(OnePurse(Bank) && Bank==WalletOf(server),$"and his own find: {Purses}");
        int bank=Bank;
        // A restart starts over, and an old line of the last attempt means nothing.
        string old=server.Pair.CoopId+"."+server.Net.LootRestartGeneration;
        foreach(var seat in new[]{server,peer})
        {
            Me(seat); Set(seat.Net,"_restartPending",1); SharedLootRun.Frame(); Set(seat.Net,"_restartPending",0);
            Set(seat.Net,"_pairedPositionGeneration",seat.Net.LootRestartGeneration+1);
        }
        NextFloor(server); AddRoom(server,"next"); game.data.money=40; HostEnters(server.Level,server.Floor); HostGoes(true);
        NextFloor(peer); AddRoom(peer,"next"); game.data.money=99; Later(); SettleApart();
        Room(OnePurse(40),$"after a restart both have the opening bank: {Purses}");
        Incoming(server,$"LOOT_PURSE|{old}|9999|0"); Incoming(peer,$"LOOT_BANK|{old}|99|777|0|0|0|0"); SettleApart();
        Room(OnePurse(40) && Healthy,$"an old attempt pays nothing: {Purses}");
        Room(AccessTools.Field(typeof(SharedLootRun),"heldPurse")?.GetValue(peer.Run)==null,"and nobody reads its line on every frame");
        NativeAdd(Me(peer),5); SettleApart(); HostGoes(false); Meet();
        Room(OnePurse(45),$"the first ticket of the attempt finds the same bank: {Purses}");
    }

    // Shared Loot went off after an error. The rest of the run is Ordinary: each PC pays its own copies and tells nobody.
    static void MoneyAfterOff()
    {
        var host=Nugget(server,12,80); var guest=Nugget(peer,12,80); SettleWallet();
        Me(server); server.Channel.Fault("test"); for(int i=0;i<6;i++) WireTurn();
        Room(server.Channel.Faulted && peer.Channel.Faulted,"both PCs are Ordinary");
        foreach(var (seat,nugget) in new[]{(server,host),(peer,guest)})
        {
            int money=WalletOf(seat); Swing(seat,nugget);
            Room(Drops(seat).Length==4,$"{(seat==server ? "host" : "guest")}: his own coins: {Drops(seat).Length}");
            foreach(var coin in Drops(seat)) Reach(seat,coin);
            Room(WalletOf(seat)==money+80,$"{(seat==server ? "host" : "guest")}: +{WalletOf(seat)-money} of 80");
            Room(!Outbound(seat).Any(l=>l.StartsWith("LOOT_SPENT|") || l.StartsWith("LOOT_BREAK|") || l.StartsWith("LOOT_PURSE|") || l.StartsWith("LOOT_BANK|")),"and no line about it");
        }
    }

    // The guest's connection goes with his last line. The host never hears of the broken nugget and still has his own.
    static void LinkLostWithTheLine()
    {
        var host=Nugget(server,12,80); var guest=Nugget(peer,12,80); Init(server.Native,Fresh(HostCoin(30,9))); SettleWallet();
        int bank=Bank;
        Swing(peer,guest); Room(Drops(peer).Length==1 && Stray(peer).Length==0,"the guest gets no coin of his own");
        Me(server); HostClients.Remove(2); Set(server.Net,"_connectedClientCount",0); server.Net.RetirePair(socketPeer); SharedLootRun.Frame();
        Room(!host.destroyed,"the host's nugget is still there");
        Swing(server,host); foreach(var coin in Drops(server)) { Reach(server,coin); SharedLootRun.Frame(); }
        Room(WalletOf(server)==bank+89 && Drops(server).Length==0,$"he breaks it and takes everything alone, once: +{WalletOf(server)-bank} of 89");
    }

    static void BadMoneyLines()
    {
        var host=Nugget(server,12,80); var guest=Nugget(peer,12,80); SettleWallet();
        string attempt=server.Pair.CoopId+"."+server.Net.LootRestartGeneration, old=server.Pair.CoopId+"."+(server.Net.LootRestartGeneration-1);
        int bank=Bank;
        foreach(var to in new[]{server,peer})
        {
            Incoming(to,"LOOT_BREAK|","LOOT_BREAK|"+attempt,"LOOT_BREAK|"+attempt+"|fixture|0|N12","LOOT_BREAK|"+attempt+"|fixture|0|N12.5Q3","LOOT_BREAK|"+attempt+"|fixture|0|G12.5",
                "LOOT_BREAK|"+attempt+"|fixture|0|G12.5Q999","LOOT_BREAK|"+attempt+"|fixture|0|J12.5","LOOT_BREAK|"+attempt+"|fixture|0|J12.5Qa b","LOOT_BREAK|"+attempt+"|fixture|0|N99999.5",
                "LOOT_BREAK|"+attempt+"|elsewhere|0|N12.5","LOOT_BREAK|"+old+"|fixture|0|N12.5","LOOT_BREAK|"+attempt+"|fixture|0|C12.5","LOOT_SPENT|"+old+"|fixture|0|N12.5","LOOT_SPENT|"+attempt+"|fixture|0|X12.5",
                "LOOT_PURSE|","LOOT_PURSE|"+attempt,"LOOT_PURSE|"+attempt+"|","LOOT_PURSE|"+attempt+"|5","LOOT_PURSE|"+attempt+"|-5|0","LOOT_PURSE|"+attempt+"|5|x","LOOT_PURSE|"+attempt+"|0|5","LOOT_PURSE|"+old+"|5000|0",
                "LOOT_BANK|","LOOT_BANK|"+attempt+"|1","LOOT_BANK|"+attempt+"|1|2|3","LOOT_BANK|"+attempt+"|x|1|0|0|0|0","LOOT_BANK|"+old+"|90|9000|0|0|0|0");
            for(int i=0;i<3;i++) WireTurn();
            Room(!host.destroyed && !guest.destroyed && OnePurse(bank) && Healthy,$"{(to==server ? "host" : "guest")}: bad lines change nothing: {Purses}");
        }
        // Only the guest asks the host to break something.
        Incoming(peer,"LOOT_BREAK|"+attempt+"|fixture|0|N12.5"); WireTurn();
        Room(!guest.destroyed && !host.destroyed,"the host cannot send the guest's request");
    }
}
