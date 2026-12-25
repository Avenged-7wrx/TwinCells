using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.hl.types;
using dc.pr;
using dc.tool;
using dc.tool.weap;
using HaxeProxy.Runtime;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using Level=dc.pr.Level;
using Math=System.Math;
using Serializable=Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_;

// SL5 batch 1 regressions R1-R6 and R8. Both simulated PCs start from the PAIR menu (Test-SharedLootGateway.ps1).
// Every native stand-in below follows the pinned bytecode order cited in the project plan section 1 and calls the
// delegates the production code registered. The gateway types are looked up by reflection, so this file compiles and
// runs against the unchanged parent DLL and reports what it observes there.
public static partial class SharedLootFix1
{
    static readonly List<string> effects=new();
    static readonly Dictionary<Seat,Hero> heroes=new();
    static int forcedPointer, forcedUid, mintedUid=7000;

    public static void GatewayBoot()
    {
        foreach(var (type,names) in new[]{(typeof(Hook_ItemDrop),"recycle"),(typeof(Hook_Hero),"dropAndUpdateItem onAfterPickItem")})
            foreach(var name in names.Split(' '))
                foreach(var op in new[]{"add_","remove_"})
                    Hooks.Patch(type.GetMethod(op+name),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(RecordPlayHook)));
        Props(typeof(Hero),"cells goldCombo inventory focused");Props(typeof(dc.tool.Inventory),"items");Props(typeof(GameData),"money");
        Props(typeof(ItemDrop),"longPressPickup allowSale");Props(typeof(ShopBooth),"item");Props(typeof(UpgradeShrine),"item");
        Props(typeof(Game),"user");Props(typeof(dc.User),"userId deathMoney deathCells deathItem heroSkin heroHeadSkin");
        foreach(var ctor in new[]{typeof(ItemDrop).GetConstructors().Single(c=>c.GetParameters().Length==6),
            typeof(GoldOre).GetConstructors().Single(c=>c.GetParameters().Length==5),
            typeof(GenericCell).GetConstructors().Single(c=>c.GetParameters().Length==6)})
            Hooks.Patch(ctor,prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(ForceIdentity)){priority=Priority.First});
        Hooks.Patch(AccessTools.Method(typeof(InventItem),"hasAffix"),postfix:new HarmonyMethod(typeof(SharedLootFix1),nameof(StartAffix)));
    }

    // The VM gives every constructed actor its own UID; a forced pointer models HashLink address reuse.
    public static bool ForceIdentity(Entity __instance)
    {
        if(forcedPointer!=0){PairNativeFixture.Set(__instance,forcedPointer,"pointer");PairNativeFixture.Set(__instance,forcedUid,"__uid");forcedPointer=0;}
        else PairNativeFixture.Set(__instance,++mintedUid,"__uid");
        return true;
    }
    public static void StartAffix(InventItem __instance,ref bool __result){if(PairNativeFixture.Get<bool>(__instance,"startItem"))__result=true;}

    // ---------- receipts (absent on the parent: no gateway) ----------
    static object[] Receipts()
    {
        var m=typeof(SharedLootRun).GetMethod("GateHistory",BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public);
        return m==null?Array.Empty<object>():((Array)m.Invoke(null,null)).Cast<object>().ToArray();
    }
    static object P(object o,string name)=>o?.GetType().GetProperty(name)?.GetValue(o);
    static string S(object o,string name)=>P(o,name)?.ToString();
    static int I(object o,string name)=>Convert.ToInt32(P(o,name)??0);
    static bool B(object o,string name)=>P(o,name) is bool b && b;
    static object W(object r)=>P(r,"Witness");
    static string Show(object r)=>r==null?"none":$"#{S(r,"Order")} {S(r,"Entry")}/{S(r,"Action")}/{S(r,"Route")} intent={S(r,"Intent")} link={S(r,"Link")} w={W(r)}";
    static string ShowAll(IEnumerable<object> rs)=>rs.Any()?string.Join(" | ",rs.Select(Show)):"receipts=0";
    static object[] Since(int before)=>Receipts().Where(r=>I(r,"Order")>before).ToArray();
    static int LastOrder()=>Receipts().Select(r=>I(r,"Order")).DefaultIfEmpty(0).Max();
    static object Hooks14(Seat s)=>s.Native.Hooks.Count;

    // ---------- the local hero and its native counters ----------
    static Hero Me(Seat side)
    {
        SeatOn(side);
        if(!heroes.TryGetValue(side,out var h)){
            h=Blank<Hero>();PairNativeFixture.Set(h,level,"_level");PairNativeFixture.Set(h,4,"cx");PairNativeFixture.Set(h,5,"cy");
            var inv=Blank<dc.tool.Inventory>();PairNativeFixture.Set(inv,Blank<ArrayObj>(),"items");PairNativeFixture.Set(h,inv,"inventory");
            heroes[side]=h;
        }
        side.Player=h;PairNativeFixture.Set(game,h,"hero");
        return h;
    }
    static int Money=>game.data.money;
    static bool Holds(Hero h,InventItem item)=>Enumerable.Range(0,h.inventory.items.length).Any(i=>ReferenceEquals(h.inventory.items.getDyn(i),item));
    static void Remove(Hero h,InventItem item)
    {
        var keep=Enumerable.Range(0,h.inventory.items.length).Select(i=>h.inventory.items.getDyn(i)).Where(x=>!ReferenceEquals(x,item)).ToArray();
        var list=Blank<ArrayObj>();foreach(var x in keep)Append(list,x);PairNativeFixture.Set(h.inventory,list,"items");
    }

    // ---------- native stand-ins in pinned order ----------
    // Receipts already recorded (after the case's mark) when the first native stand-in effect runs.
    static int atFirstEffect, effectBase;
    static int Mark(){effects.Clear();atFirstEffect=-1;return effectBase=LastOrder();}
    static void Effect(string name){if(atFirstEffect<0)atFirstEffect=Since(effectBase).Length;effects.Add(name);}
    // Loot.pickUpdate: virtual pickUp, then destroy unconditionally (op1278, also after a veto).
    static void TouchMoney(Seat side,Entity actor)
    {
        var hero=Me(side);
        if(actor is Gem gem){
            Hook_Gem.orig_pickUp orig=(g,h)=>{Effect("pickUp");if(g.fromCombo)h.goldCombo+=g.value;else game.data.money+=g.value;};
            if(side.Hooks.TryGetValue("Hook_Gem.pickUp",out var handler))handler.DynamicInvoke(orig,gem,hero);else orig(gem,hero);
        }else{
            Hook_GoldOre.orig_pickUp orig=(g,h)=>{Effect("pickUp");if(g.fromCombo)h.goldCombo+=g.value;else game.data.money+=g.value;};
            pairHooks["Hook_GoldOre.pickUp"].DynamicInvoke(orig,(GoldOre)actor,hero);
        }
        KillAt(side,actor);
    }
    static void TouchCell(Seat side,GenericCell cell)
    {
        var hero=Me(side);
        Hook_GenericCell.orig_pickUp orig=(c,h)=>{Effect("pickUp");h.cells+=c.value;KillAt(side,c);};
        pairHooks["Hook_GenericCell.pickUp"].DynamicInvoke(orig,cell,hero);
        KillAt(side,cell);
    }
    static void AfterPick(Seat side,Hero hero,InventItem item)
    {
        Hook_Hero.orig_onAfterPickItem orig=(_,_)=>effects.Add("onAfterPickItem");
        if(side.Hooks.TryGetValue("Hook_Hero.onAfterPickItem",out var h))h.DynamicInvoke(orig,hero,item);else orig(hero,item);
    }
    // Closure #18933: applyItemPickEffect, from.destroy() (Hero.hx:1597), onAfterPickItem (Hero.hx:1610).
    static void CompletePick(Seat side,ItemDrop from,Hero hero,InventItem item)
    {
        effects.Add("applyItemPickEffect");Append(hero.inventory.items,item);
        effects.Add("destroy");KillAt(side,from);
        AfterPick(side,hero,item);
    }
    // dropAndUpdateItem(old) [recursing once for its pair] then new ItemDrop(level,hero.cx,hero.cy,old) and init.
    static ItemDrop Eject(Seat side,Hero hero,InventItem old,InventItem paired=null,Action between=null)
    {
        side.Hooks.TryGetValue("Hook_Hero.dropAndUpdateItem",out var hook);
        Hook_Hero.orig_dropAndUpdateItem orig=null;
        orig=(h,it)=>{
            effects.Add("dropAndUpdateItem");Remove(h,it);
            if(it==old&&paired!=null){if(hook!=null)hook.DynamicInvoke(orig,h,paired);else orig(h,paired);}
            return it;
        };
        var dropped=hook!=null?(InventItem)hook.DynamicInvoke(orig,hero,old):orig(hero,old);
        between?.Invoke();
        var ejected=Blank<ItemDrop>();ItemAtCtor(ejected,level,hero.cx,hero.cy,dropped,false);
        PairNativeFixture.Set(ejected,++mintedUid,"__uid");
        effects.Add("ejectInit");Call(side.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),ejected);
        return ejected;
    }
    static void CreateCoin(Seat side,int x,int value)=>Call(side.Native,"Create",(Hook__Loot.orig_create)((_,_,_,_)=>{
        var g=GoldAt(x,value);Init(side.Native,g);return g;}),Blank<LootType.MoneyGold>(),level,x,5);
    // ItemDrop.recycle (ItemDrop.hx:357-382): longPressPickup, allowSale, canBeSold, ... ; getSellValue; chunk loop of
    // _Loot.create + allocateTo; onItemRecycling; destroy. Otherwise popError. Chunks of 10 stand in for the constants.
    static void RecycleNative(Seat side,ItemDrop d,Hero by)
    {
        Hook_ItemDrop.orig_recycle orig=(drop,hero)=>{
            Effect("recycle");
            if(PairNativeFixture.Get<bool>(drop,"longPressPickup")||!PairNativeFixture.Get<bool>(drop,"allowSale")||
               PairNativeFixture.Get<bool>(drop.item,"unsellable")){effects.Add("popError");return;}
            int value=PairNativeFixture.Get<int>(drop.item,"sellValue");
            int slice=10;
            if(side.Hooks.ContainsKey("Hook_Hero.onItemRecycling") && value>0)
                slice=Math.Max(1,(int)Math.Round((double)value/Math.Min(value,6),MidpointRounding.AwayFromZero));
            for(int left=value;left>0;){int chunk=Math.Min(left,slice);left-=chunk;CreateCoin(side,drop.cx+left%3,chunk);effects.Add("allocateTo");}
            effects.Add("onItemRecycling");
            if(side.Hooks.TryGetValue("Hook_Hero.onItemRecycling",out var sale))
                ((Hook_Hero.hook_onItemRecycling)sale)((_,_)=>{},hero,drop.item);
            KillAt(side,drop);
        };
        if(side.Hooks.TryGetValue("Hook_ItemDrop.recycle",out var h))h.DynamicInvoke(orig,d,by);else orig(d,by);
    }
    // ItemDrop.onActivate (ItemDrop.hx:334-351) through the actual PAIR activation wrapper.
    static void Activate(Seat side,ItemDrop drop,bool lp,Action<ItemDrop,Hero> pickItem)
    {
        var hero=Me(side);
        Hook_ItemDrop.orig_onActivate orig=(d,by,l)=>{
            Effect("onActivate");
            bool hold=PairNativeFixture.Get<bool>(d,"longPressPickup");
            if(l&&!hold){RecycleNative(side,d,by);return;}
            if(l==hold){effects.Add("pickItem");pickItem?.Invoke(d,by);}
        };
        PairNativeDrops.ActivateItem(orig,drop,hero,lp);
    }
    static void PickNow(Seat side,ItemDrop d,Hero h)=>CompletePick(side,d,h,d.item);

    static ItemDrop[] PublishWeapons(int count)
    {
        SeatOn(server);var made=new List<ItemDrop>();
        for(int i=0;i<count;i++){
            var chest=Blank<TreasureChest>();PairNativeFixture.Set(chest,4,"cx");PairNativeFixture.Set(chest,5,"cy");PairNativeFixture.Set(chest,50+i,"popIdx");
            var d=(ItemDrop)HostDrop(SliceKind.Equipment);PairNativeFixture.Set(d,++mintedUid,"__uid");PairNativeFixture.Set(d,true,"allowSale");
            Call(server.Native,"ChestCooldown",(Hook_TreasureChest.orig_onCooldownEnd)((_,_,_)=>Call(server.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),d)),chest,null,0);
            made.Add(d);
        }
        PumpGame();return made.ToArray();
    }
    static ItemDrop[] Replicas(){SeatOn(peer);return Living().OfType<ItemDrop>().Where(d=>peer.Native.TryOccurrence(d,out _)).ToArray();}
    static void Sell(ItemDrop d,int value){PairNativeFixture.Set(d,true,"allowSale");PairNativeFixture.Set(d.item,value,"sellValue");}

    public static void GatewayCase(string row)
    {
        effects.Clear();
        PumpGame();
        if(row.StartsWith("Gate",StringComparison.Ordinal) || row=="Costs") ObserveNativeGateway();
        switch(row){
            case "GateOrder":GateOrder();break;
            case "GateDeny":GateDeny();break;
            case "GateExclusions":GateExclusions();break;
            case "GateRecycle":GateRecycle();break;
            case "GateEquipment":GateEquipment();break;
            case "GatePointer":GatePointer();break;
            case "Costs":GatewayCosts();break;
            default:ImageStrict(row);break;
        }
    }

    // These are unit checks of the local VM witness (including stale pointers and
    // nested callbacks) at an admitted native call. The TxPicker matrix exercises
    // the outer admission and both physical role gateways together.
    static void ObserveNativeGateway()
    {
        var target=AccessTools.Method(typeof(SharedLootRun),"NativeContact");
        if(target!=null)Hooks.Patch(AccessTools.Method(typeof(SharedLootRun),"GateEnter"),
            prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(AtNativeGateway)));
    }
    static bool AtNativeGateway(SharedLootRun __instance,GateEntry __0,Entity __1,Hero __2,bool __3,ref GateTicket __result)
    {
        __result=nativeContact(__instance,__0,__1,__2,__3);return false;
    }
    // Resolve once to keep reflection outside the measured pickup boundary. B8
    // has only GateEnter and therefore uses its original native entry directly.
    static Func<SharedLootRun,GateEntry,Entity,Hero,bool,GateTicket> nativeContact=typeof(SharedLootRun)
        .GetMethod("NativeContact",BindingFlags.NonPublic|BindingFlags.Instance)?
        .CreateDelegate<Func<SharedLootRun,GateEntry,Entity,Hero,bool,GateTicket>>();

    // R1: one receipt per invocation before the first native effect; witnesses equal the native counters.
    static void GateOrder()
    {
        var notes=new List<string>();bool ok=true;
        void Expect(bool c,string what){notes.Add((c?"ok ":"MISS ")+what);ok&=c;}
        // Host-local: a settled published 11-gold mob coin, then a combo gold.
        Roll(server,SliceKind.Gold);PumpGame();SeatOn(server);var hostGold=(GoldOre)Living().OfType<GoldOre>().Single();
        var h=Me(server);int m0=Money,c0=h.goldCombo,before=Mark();
        TouchMoney(server,hostGold);
        var r=Since(before);int pre=atFirstEffect;
        Expect(r.Length==1&&pre>=1&&S(r[0],"Route")=="Eligible"&&S(r[0],"Entry")=="Gold"&&I(W(r[0]),"Money")==11&&Money-m0==11,
            $"host gold paid={Money-m0} receiptsAtFirstEffect={pre} [{ShowAll(r)}]");
        var combo=GoldAt(6,11);PairNativeFixture.Set(combo,true,"fromCombo");Init(server.Native,combo);PumpGame();
        h=Me(server);m0=Money;c0=h.goldCombo;before=Mark();
        TouchMoney(server,combo);r=Since(before);
        Expect(r.Length==1&&I(W(r[0]),"Money")==0&&I(W(r[0]),"Combo")==11&&B(W(r[0]),"Flag")&&h.goldCombo-c0==11&&Money==m0,
            $"host combo dMoney={Money-m0} dCombo={h.goldCombo-c0} [{ShowAll(r)}]");
        // A hero that is not the local one (a partner replica or a test caller) is never a witness and never faults the run.
        var other=GoldAt(8,11);Init(server.Native,other);PumpGame();SeatOn(server);var stranger=Blank<Hero>();int paid=0;
        before=Mark();
        Hook_GoldOre.orig_pickUp strangerNative=(g,_)=>{Effect("pickUp");paid+=g.value;};
        pairHooks["Hook_GoldOre.pickUp"].DynamicInvoke(strangerNative,other,stranger);
        r=Since(before);
        Expect(paid==11&&effects.Count==1&&!server.Channel.Faulted&&r.Length==1&&S(r[0],"Route")=="Eligible"&&S(W(r[0]),"Kind")=="None",
            $"non-local hero gold paid={paid} faulted={server.Channel.Faulted} [{ShowAll(r)}]");
        // Client: a published 13-gem replica, a finalized 17-cell chest bundle and an eligible chest weapon.
        SeatOn(server);var gem=(Gem)HostDrop(SliceKind.Gem);PairNativeFixture.Set(gem,13,"value");PairNativeFixture.Set(gem,++mintedUid,"__uid");Init(server.Native,gem);
        SeatOn(server);var cell=CellAt(9);PairNativeFixture.Set(cell,++mintedUid,"__uid");
        var chest=Blank<TreasureChest>();PairNativeFixture.Set(chest,9,"cx");PairNativeFixture.Set(chest,5,"cy");
        Call(server.Native,"ChestCooldown",(Hook_TreasureChest.orig_onCooldownEnd)((_,_,_)=>Init(server.Native,cell)),chest,null,0);
        PairNativeFixture.Set(cell,true,"disableStats");server.Native.FinishCreates();
        PumpGame();
        var weapon=PublishWeapons(1);
        SeatOn(peer);var cGem=Living().OfType<Gem>().Single();var cCell=Living().OfType<GenericCell>().Single();var cItem=Replicas().Single();
        h=Me(peer);m0=Money;before=Mark();
        TouchMoney(peer,cGem);r=Since(before);pre=atFirstEffect;
        Expect(r.Length==1&&pre>=1&&S(r[0],"Route")=="Eligible"&&S(r[0],"Entry")=="Gem"&&I(W(r[0]),"Money")==13&&Money-m0==13,
            $"client gem paid={Money-m0} receiptsAtFirstEffect={pre} [{ShowAll(r)}]");
        int k0=h.cells;before=Mark();
        TouchCell(peer,cCell);r=Since(before);pre=atFirstEffect;
        Expect(r.Length==1&&pre>=1&&S(r[0],"Entry")=="Cell"&&I(W(r[0]),"Cells")==17&&B(W(r[0]),"Flag")==cCell.disableStats&&h.cells-k0==17,
            $"client cell paid={h.cells-k0} flag={cCell.disableStats} receiptsAtFirstEffect={pre} [{ShowAll(r)}]");
        before=Mark();int calls=0;
        Activate(peer,cItem,false,(d,hero)=>{calls++;PickNow(peer,d,hero);});
        r=Since(before);pre=atFirstEffect;
        bool held=Holds(h,cItem.item);
        Expect(calls==1&&held&&cItem.destroyed&&r.Length==2&&pre>=1&&S(r[0],"Route")=="Eligible"&&I(r[0],"Intent")==I(r[0],"Order")&&
            S(r[1],"Entry")=="Pick"&&I(r[1],"Intent")==I(r[0],"Order")&&B(W(r[1]),"Completed")&&B(W(r[0]),"Completed")&&B(W(r[0]),"SourceGone"),
            $"client weapon pick native={calls} inInventory={held} sourceDestroyed={cItem.destroyed} order={string.Join(">",effects)} receiptsAtFirstEffect={pre} [{ShowAll(r)}]");
        foreach(var n in notes)Console.WriteLine("OBSERVED "+n);
        Result(ok,"GateOrder "+notes.Count(n=>n.StartsWith("ok"))+"/"+notes.Count);
    }

    // R2: denied contacts: zero native effect, zero PAIR tracking, the actor survives the outer destroy.
    static void GateDeny()
    {
        var notes=new List<string>();bool ok=true;
        void Expect(bool c,string what){notes.Add((c?"ok ":"MISS ")+what);ok&=c;}
        void Touch(Entity actor){
            var h=Me(peer);int m0=Money,k0=h.cells,before=Mark();
            if(actor is ItemDrop d)Activate(peer,d,false,(x,y)=>PickNow(peer,x,y));
            else if(actor is GenericCell c)TouchCell(peer,c);else TouchMoney(peer,actor);
            var r=Since(before);
            Expect(effects.Count==0&&Money==m0&&h.cells==k0&&!actor.destroyed&&r.Length==1&&S(r[0],"Route")=="Denied",
                $"{actor.GetType().Name} native={effects.Count} paid={Money-m0}/{h.cells-k0} alive={!actor.destroyed} [{ShowAll(r)}]");
        }
        // Open settled client world: a pending unbound cell and a client-only chest weapon (unpaired, quarantined).
        SeatOn(peer);
        var cell=CellAt(6);PairNativeFixture.Set(cell,++mintedUid,"__uid");Init(peer.Native,cell);
        var item=(ItemDrop)HostDrop(SliceKind.Equipment);PairNativeFixture.Set(item,++mintedUid,"__uid");
        var chest=Blank<TreasureChest>();PairNativeFixture.Set(chest,4,"cx");PairNativeFixture.Set(chest,5,"cy");
        Call(peer.Native,"ChestCooldown",(Hook_TreasureChest.orig_onCooldownEnd)((_,_,_)=>Call(peer.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),item)),chest,null,0);
        Touch(cell);Touch(item);
        // Closed CSF window: client floor gold and a gem created while closed.
        CloseWire();SeatOn(peer);
        var gold=GoldAt(4,11);PairNativeFixture.Set(gold,++mintedUid,"__uid");Init(peer.Native,gold);
        var gem=Blank<Gem>();GemAtCtor(gem,level,5,5,13);PairNativeFixture.Set(gem,++mintedUid,"__uid");Init(peer.Native,gem);
        Touch(gold);Touch(gem);
        foreach(var n in notes)Console.WriteLine("OBSERVED "+n);
        Result(ok,"GateDeny "+notes.Count(n=>n.StartsWith("ok"))+"/"+notes.Count);
    }
    // R3: PAIR-owned, personal and excluded sources run native once and never enter the economy.
    static void GateExclusions()
    {
        var notes=new List<string>();bool ok=true;
        void Expect(bool c,string what){notes.Add((c?"ok ":"MISS ")+what);ok&=c;}
        SeatOn(server);var h=Me(server);
        // PAIR death gold and cells through the actual host PAIR delivery (PairNativeDrops.Ready).
        var user=Blank<dc.User>();PairNativeFixture.Set(game,user,"user");user.deathMoney=37;user.deathCells=12;
        int before=Living().Length;
        PairNativeDrops.Ready(game,h);
        var deaths=Living().Skip(before).ToArray();
        var deathGold=deaths.OfType<GoldOre>().SingleOrDefault();var deathCell=deaths.OfType<GenericCell>().SingleOrDefault();
        Expect(deathGold!=null&&deathCell!=null&&PairNativeDrops.OwnsActor(deathGold)&&PairNativeDrops.OwnsActor(deathCell),
            $"PAIR Ready materialized gold={deathGold?.value} cells={deathCell?.value}");
        if(deathGold!=null){
            int m0=Money,b=Mark();TouchMoney(server,deathGold);var r=Since(b);
            Expect(effects.Count==1&&Money-m0==37&&!PairNativeDrops.OwnsActor(deathGold)&&r.Length==1&&S(r[0],"Route")=="PairOwned"&&!B(W(r[0]),"Economy"),
                $"PAIR death gold native={effects.Count} paid={Money-m0} tookTicket={!PairNativeDrops.OwnsActor(deathGold)} [{ShowAll(r)}]");
        }
        if(deathCell!=null){
            int k0=h.cells,b=Mark();TouchCell(server,deathCell);var r=Since(b);
            Expect(effects.Count==1&&h.cells-k0==12&&!PairNativeDrops.OwnsActor(deathCell)&&r.Length==1&&S(r[0],"Route")=="PairOwned",
                $"PAIR death cells native={effects.Count} paid={h.cells-k0} tookTicket={!PairNativeDrops.OwnsActor(deathCell)} [{ShowAll(r)}]");
        }
        // Personal proc coins (Cupidity, Gold Digger) on the host.
        GoldOre cup=null,dig=null;
        Call(server.Native,"Cupidity",(Hook_CupidityDagger.orig_dropAdditionalGold)((_,_)=>{cup=GoldAt(7,3);Init(server.Native,cup);}),Blank<CupidityDagger>(),Blank<Mob>());
        Call(server.Native,"Digger",(Hook_GoldDigger.orig_dropGold)((_,_,_,_)=>{dig=GoldAt(8,4);Init(server.Native,dig);}),Blank<GoldDigger>(),4,1,Blank<Mob>());
        foreach(var coin in new[]{cup,dig}){
            int m0=Money,b=Mark();TouchMoney(server,coin);var r=Since(b);
            Expect(effects.Count==1&&r.Length==1&&S(r[0],"Route")=="Personal",$"personal coin {coin.value} native={effects.Count} paid={Money-m0} [{ShowAll(r)}]");
        }
        // Stock and non-shareable equipment, decided again at activation.
        InventItem Item(string kind,Action<InventItem> edit=null){
            var it=NewMockItem(PairNativeFixture.Text("TwinDaggers"),null);
            PairNativeFixture.Set(it,4,"_itemLevel");PairNativeFixture.Set(it,-1,"ammo");PairNativeFixture.Set(it,-1,"posID");
            PairNativeFixture.Set(it,Blank<ArrayObj>(),"affixes");PairNativeFixture.Set(it,Blank<ArrayObj>(),"inactiveAffixes");
            if(kind=="Consumable")PairNativeFixture.Set(it,Blank<InventItemKind.Consumable>(),"kind");
            if(kind=="BagItem")PairNativeFixture.Set(it,Blank<InventItemKind.BagItem>(),"kind");
            edit?.Invoke(it);return it;
        }
        ItemDrop DropOf(InventItem it,bool armory=false){
            var d=Blank<ItemDrop>();ItemAtCtor(d,level,4,5,it,true);PairNativeFixture.Set(d,++mintedUid,"__uid");PairNativeFixture.Set(d,armory,"inArmory");
            Call(server.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),d);return d;
        }
        var booth=Blank<ShopBooth>();PairNativeFixture.Set(booth,level,"_level");var boothItem=Item("Weapon");PairNativeFixture.Set(booth,boothItem,"item");Init(server.Native,booth);
        var shrine=Blank<UpgradeShrine>();PairNativeFixture.Set(shrine,level,"_level");var shrineItem=Item("Weapon");PairNativeFixture.Set(shrine,shrineItem,"item");Init(server.Native,shrine);
        var held=Item("Weapon");Append(h.inventory.items,held);
        var lateAlias=PublishWeapons(1).Single();SeatOn(server);h=Me(server);
        bool lateWasShared=server.Native.TryOccurrence(lateAlias,out _);
        Append(h.inventory.items,lateAlias.item);
        var rows=new (string Name,ItemDrop Drop)[]{
            ("booth alias",DropOf(boothItem)),("shrine alias",DropOf(shrineItem)),("price 25",DropOf(Item("Weapon",i=>PairNativeFixture.Set<int?>(i,25,"overridedMoneyValue")))),
            ("price 0",DropOf(Item("Weapon",i=>PairNativeFixture.Set<int?>(i,0,"overridedMoneyValue")))),("forge alias",DropOf(held)),
            ("armory",DropOf(Item("Weapon"),true)),("StartItem",DropOf(Item("Weapon",i=>PairNativeFixture.Set(i,true,"startItem")))),
            ("food",DropOf(Item("Consumable"))),("scroll",DropOf(Item("BagItem"))),("late stock alias",lateAlias)};
        var lines=FrameLines(server);
        Expect(lateWasShared&&lines.Count(l=>l.StartsWith("LOOT_SPAWN|"))==0,$"stock publication lines={lines.Length} lateAliasWasShared={lateWasShared}");
        foreach(var (name,drop) in rows){
            int b=Mark();int calls=0;
            Activate(server,drop,false,(_,_)=>calls++);
            var r=Since(b);
            Expect(calls==1&&r.Length==1&&S(r[0],"Route")=="Excluded"&&I(r[0],"Intent")==0,$"{name} native={calls} [{ShowAll(r)}]");
        }
        // NET13 SAVEFIX. The room's record hands its own item to the drop, the hero then holds that same item, and the pair save has to take it.
        {
            var entry=Blank<dc.level.RoomLoot.FreeItem>();PairNativeFixture.Set(entry,Item("Weapon",i=>PairNativeFixture.Set(i,true,"startItem")),"Param2");
            var room=Blank<dc.level.Room>();var loots=Blank<ArrayObj>();Append(loots,entry);PairNativeFixture.Set(room,loots,"loots");
            var bow=PairNativeFixture.Get<InventItem>(entry,"Param2");var drop=DropOf(bow);
            Activate(server,drop,false,(d,by)=>PickNow(server,d,by));
            var answer=SaveAnswer(room,h);
            Expect(Holds(h,bow)&&drop.destroyed&&answer=="written",$"StartItem taken by the host, the save says: {answer}");
            Remove(h,bow);
        }
        // ShopBooth.onActivate: new ItemDrop (ShopBooth.hx:152), init, then pickItem (161): no activation intent.
        {
            var seller=Blank<ShopBooth>();PairNativeFixture.Set(seller,level,"_level");var bought=Item("Weapon");PairNativeFixture.Set(seller,bought,"item");Init(server.Native,seller);
            int b=Mark();
            var shop=Blank<ItemDrop>();ItemAtCtor(shop,level,4,5,bought,true);PairNativeFixture.Set(shop,++mintedUid,"__uid");
            Call(server.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),shop);
            CompletePick(server,shop,h,bought);var r=Since(b);var sent=FrameLines(server);
            Expect(r.Length==1&&S(r[0],"Entry")=="Pick"&&S(r[0],"Route")=="Native"&&!B(W(r[0]),"Economy")&&sent.Length==0,
                $"ShopBooth purchase lines={string.Join(",",sent.Select(l=>l.Split('|')[0]))} [{ShowAll(r)}]");
        }
        foreach(var n in notes)Console.WriteLine("OBSERVED "+n);
        Result(ok,"GateExclusions "+notes.Count(n=>n.StartsWith("ok"))+"/"+notes.Count);
    }

    // Game -> Room -> the item of its record, as the native writer visits them, while the hero's body owns what he carries.
    static string SaveAnswer(dc.level.Room room,Hero hero)
    {
        var named=PairNativeFixture.Get<InventItem>(PairNativeFixture.Get<ArrayObj>(room,"loots").getDyn(0),"Param2");
        Props(typeof(Serializable),"__uid");
        var unwrap=typeof(HaxeVirtual).GetMethods().Single(m=>m.DeclaringType==typeof(HaxeVirtual)&&m.Name=="AsObject").MakeGenericMethod(typeof(HaxeObject));
        Hooks.Patch(unwrap,prefix:new HarmonyMethod(typeof(PairNativeFixture),nameof(PairNativeFixture.Unwrap)));
        Serializable View(HaxeObject o){Serializable view=null;PairNativeFixture.Wrap(o,ref view);return view;}
        NativeProjection.Writing=true;NativeProjection.Source=game;
        NativeHeroBody.SharedGuard=Enumerable.Range(0,hero.inventory.items.length).Select(i=>((InventItem)hero.inventory.items.getDyn(i)).HashlinkPointer).ToHashSet();
        NativeHeroBody.ContextRefs=new();
        try
        {
            NativeHeroBody.Known((s,_)=>NativeHeroBody.Known((s2,_)=>NativeHeroBody.Known(
                (s3,v)=>NativeHeroBody.Reference((_,_)=>{},s3,v),s2,View(named)),s,View(room)),null,View(game));
            return NativeHeroBody.ContextRefs.ContainsKey(named.HashlinkPointer)?"written":"written twice";
        }
        catch(System.IO.InvalidDataException e){return e.Message;}
        finally{NativeProjection.Writing=false;NativeProjection.Source=null;NativeHeroBody.SharedGuard=null;NativeHeroBody.ContextRefs=null;}
    }

    // R4: recycle is a nested witness of the activation intent; coins are its ordered children.
    static void GateRecycle()
    {
        var notes=new List<string>();bool ok=true;
        void Expect(bool c,string what){notes.Add((c?"ok ":"MISS ")+what);ok&=c;}
        PublishWeapons(5);var items=Replicas();
        Expect(items.Length==5,$"bound weapons={items.Length}");
        var h=Me(peer);
        (string Name,Action<ItemDrop> Setup,bool Lp,int Children)[] variants={
            ("sold 30",d=>Sell(d,30),true,3),("allowSale=false",d=>{Sell(d,30);PairNativeFixture.Set(d,false,"allowSale");},true,0),
            ("canBeSold=false",d=>{Sell(d,30);PairNativeFixture.Set(d.item,true,"unsellable");},true,0),
            ("longPressPickup=true lp=true",d=>{Sell(d,30);PairNativeFixture.Set(d,true,"longPressPickup");},true,-1),
            ("longPressPickup=true lp=false",d=>{Sell(d,30);PairNativeFixture.Set(d,true,"longPressPickup");},false,-2)};
        for(int i=0;i<variants.Length&&i<items.Length;i++){
            var (name,setup,lp,children)=variants[i];var d=items[i];setup(d);
            h=Me(peer);int m0=Money,coins=Living().OfType<GoldOre>().Count(),b=Mark();int picks=0;
            Activate(peer,d,lp,(_,_)=>picks++);
            var r=Since(b);var made=Living().OfType<GoldOre>().Count()-coins;
            var act=r.FirstOrDefault(x=>S(x,"Entry")=="Item");var rec=r.FirstOrDefault(x=>S(x,"Entry")=="Recycle");
            bool pass=children switch{
                3=>made==3&&d.destroyed&&Money==m0&&act!=null&&S(act,"Action")=="Recycle"&&I(act,"Intent")==I(act,"Order")&&rec!=null&&
                    I(rec,"Link")==I(act,"Order")&&I(W(rec),"Children")==3&&I(W(rec),"ChildTotal")==30&&I(W(rec),"Money")==0&&B(W(rec),"SourceGone"),
                0=>made==0&&!d.destroyed&&act!=null&&S(act,"Action")=="Recycle"&&rec!=null&&I(W(rec),"Children")==0&&!B(W(rec),"SourceGone"),
                -1=>picks==1&&rec==null&&act!=null&&S(act,"Action")=="PickUp",
                _=>picks==0&&rec==null&&act!=null&&S(act,"Action")=="None"&&I(act,"Intent")==0};
            Expect(pass,$"{name} coins={made} sold={d.destroyed} dMoney={Money-m0} picks={picks} order={string.Join(">",effects)} [{ShowAll(r)}]");
        }
        Expect((int)Hooks14(peer)==14,$"active client run hooks={Hooks14(peer)}");
        DrainEnd();
        Expect(peer.Native.Hooks.Count==0,$"after end hooks={peer.Native.Hooks.Count}");
        foreach(var n in notes)Console.WriteLine("OBSERVED "+n);
        Result(ok,"GateRecycle "+notes.Count(n=>n.StartsWith("ok"))+"/"+notes.Count);
    }

    // R5: swap ejection matched by item pointer, completion witness, decoy, backpack swap, cancelled choice.
    static void GateEquipment()
    {
        var notes=new List<string>();bool ok=true;
        void Expect(bool c,string what){notes.Add((c?"ok ":"MISS ")+what);ok&=c;}
        PublishWeapons(2);var items=Replicas();var h=Me(peer);
        var old=NewMockItem(PairNativeFixture.Text("BroadSword"),null);
        var pair=NewMockItem(PairNativeFixture.Text("Shield"),null);PairNativeFixture.Set(old,pair,"pairedItem");
        Append(h.inventory.items,old);Append(h.inventory.items,pair);
        // (a)+(b): the choice UI opens (pickItem returns), the next frame validates through ReplaceSingleItem.onValidate.
        var swap=items[0];int b=Mark();
        Activate(peer,swap,false,(_,_)=>effects.Add("openChoice"));
        var opened=Since(b);
        SharedLootRun.Frame();
        ItemDrop decoy=null;
        int b2=LastOrder();
        var ejected=Eject(peer,h,old,pair,()=>{
            decoy=Blank<ItemDrop>();ItemAtCtor(decoy,level,h.cx,h.cy,NewMockItem(PairNativeFixture.Text("BroadSword"),null),false);
            PairNativeFixture.Set(decoy,++mintedUid,"__uid");Call(peer.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),decoy);});
        CompletePick(peer,swap,h,swap.item);
        var r=Since(b2);
        var ej=r.Where(x=>S(x,"Entry")=="Eject").ToArray();var pick=r.FirstOrDefault(x=>S(x,"Entry")=="Pick");
        Expect(opened.Length==1&&!B(W(opened[0]),"Completed")&&ej.Length==1&&(IntPtr)P(W(ej[0]),"Ejected")==ejected.HashlinkPointer&&
            (IntPtr)P(W(ej[0]),"Outgoing")==old.HashlinkPointer&&pick!=null&&I(pick,"Intent")==I(opened[0],"Order")&&I(pick,"Link")==I(ej[0],"Order")&&
            (IntPtr)P(W(pick),"Ejected")==ejected.HashlinkPointer&&B(W(pick),"Completed")&&Holds(h,swap.item)&&!Holds(h,old),
            $"swap ejections={ej.Length} decoyMatched={ej.Any(x=>(IntPtr)P(W(x),"Ejected")==decoy.HashlinkPointer)} order={string.Join(">",effects)} [{ShowAll(opened.Concat(r))}]");
        Expect(!ejected.destroyed&&!peer.Native.TryOccurrence(ejected,out _)&&FrameLines(peer).Count(l=>l.StartsWith("LOOT_SPAWN"))==0,
            $"SL4 keeps the ejected item local alive={!ejected.destroyed} shared={peer.Native.TryOccurrence(ejected,out _)}");
        // (c) DefaultPause.startSwapBackpack: dropAndUpdateItem then ItemDrop, no parent pickup.
        var spare=NewMockItem(PairNativeFixture.Text("Bow"),null);Append(h.inventory.items,spare);
        b=Mark();var pack=Eject(peer,h,spare);r=Since(b);
        Expect(r.Length==1&&S(r[0],"Entry")=="Eject"&&I(r[0],"Intent")==0&&(IntPtr)P(W(r[0]),"Ejected")==pack.HashlinkPointer,$"backpack swap [{ShowAll(r)}]");
        // (d) a choice opened and closed without validation.
        var cancelled=items[1];b=Mark();
        Activate(peer,cancelled,false,(_,_)=>effects.Add("openChoice"));SharedLootRun.Frame();
        r=Since(b);
        Expect(r.Length==1&&!B(W(r[0]),"Completed")&&I(r[0],"Intent")==I(r[0],"Order")&&!cancelled.destroyed&&!Holds(h,cancelled.item),
            $"cancelled choice pending source alive={!cancelled.destroyed} [{ShowAll(r)}]");
        foreach(var n in notes)Console.WriteLine("OBSERVED "+n);
        Result(ok,"GateEquipment "+notes.Count(n=>n.StartsWith("ok"))+"/"+notes.Count);
    }

    // R8: a pending choice on (P,uid1) is retired; (P,uid2) reuses the pointer; a late uid1 completion stays unmatched.
    static void GatePointer()
    {
        var notes=new List<string>();bool ok=true;
        void Expect(bool c,string what){notes.Add((c?"ok ":"MISS ")+what);ok&=c;}
        const int P=900001;
        forcedPointer=P;forcedUid=501;var hostFirst=PublishWeapons(1).Single();
        var first=Replicas().Single();var item1=first.item;var h=Me(peer);
        int b=LastOrder();Activate(peer,first,false,(_,_)=>effects.Add("openChoice"));var opened=Since(b);
        SeatOn(server);KillAt(server,hostFirst);PumpGame();
        bool retired=first.destroyed;
        forcedPointer=P;forcedUid=502;PublishWeapons(1);
        var second=Replicas().Single();
        b=LastOrder();Activate(peer,second,false,(d,hero)=>PickNow(peer,d,hero));var picked=Since(b);
        b=LastOrder();AfterPick(peer,Me(peer),item1);var late=Since(b);
        Expect(first.HashlinkPointer==second.HashlinkPointer&&first.__uid!=second.__uid&&retired,
            $"pointer reuse P={second.HashlinkPointer} uid {first.__uid}->{second.__uid} firstRetired={retired}");
        Expect(opened.Length==1&&I(opened[0],"Intent")!=0&&picked.Length==2&&I(picked[1],"Intent")==I(picked[0],"Order")&&I(picked[0],"Intent")!=I(opened[0],"Intent"),
            $"second pick completes its own intent [{ShowAll(opened.Concat(picked))}]");
        Expect(late.Length==1&&S(late[0],"Route")=="Native"&&I(late[0],"Intent")==0,$"late uid1 completion unmatched [{ShowAll(late)}]");
        foreach(var n in notes)Console.WriteLine("OBSERVED "+n);
        Result(ok,"GatePointer "+notes.Count(n=>n.StartsWith("ok"))+"/"+notes.Count);
    }

    // R6: malformed equipment images from a host SPAWN through the actual client ingress.
    static void ImageStrict(string row)
    {
        string json=row switch{
            "ImageUnknown"=>"[{\"Kind\":\"TwinDaggers\",\"Level\":4,\"Ammo\":-1,\"Slot\":-1,\"Active\":[],\"Inactive\":[],\"Pair\":-1,\"Alt\":-1,\"Extra\":1}]",
            "ImageDuplicate"=>"[{\"Kind\":\"TwinDaggers\",\"Level\":4,\"Ammo\":-1,\"Slot\":-1,\"Active\":[],\"Inactive\":[],\"Pair\":-1,\"Alt\":-1,\"Level\":9}]",
            "ImageMissing"=>"[{\"Kind\":\"TwinDaggers\",\"Level\":4,\"Ammo\":-1,\"Slot\":-1,\"Active\":[],\"Inactive\":[],\"Pair\":-1}]",
            _=>throw new ArgumentException("unknown gateway case "+row)};
        string image=Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json));
        var spawn=new LootSpawn(SliceKind.Equipment,4,5,0,true,1,null,image);
        string line="LOOT_SPAWN|"+peer.Channel.Occurrence(41)+"|"+spawn.Encode();
        SeatOn(peer);int before=Living().OfType<ItemDrop>().Count();
        Ingress(peer,line);Want(peer.Net.RunOneReceive(false)==line,"framed SPAWN");
        var after=Living().OfType<ItemDrop>().ToArray();
        var off=FrameLines(peer).Count(l=>l=="LOOT_OFF|"+peer.Pair.CoopId);
        Result(after.Length-before==0&&peer.Channel.Faulted&&off==1,
            $"{row} itemActors={after.Length-before} level={after.Select(d=>d.item?._itemLevel.ToString()).FirstOrDefault()??"-"} faulted={peer.Channel.Faulted} LOOT_OFF={off}");
    }
}
