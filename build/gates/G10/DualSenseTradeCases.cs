// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using dc;
using dc.cine;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.hxd.res;
using dc.hxd.snd;
using dc.level;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using dc.tool.skill;
using dc.tool.weap;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Interaction;
using HarmonyLib;
using TwinCells.Modes.SharedLoot;
using dc.ui;
using dc.en.inter.npc;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Ev = dc.level._LevelAudio.Event;
using King = dc.en.mob.boss.KingsHand;
using KingHook = dc.en.mob.boss.Hook_KingsHand;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    internal static void Trade(Sc sc)
    {
        sc.Install(18,27);
        TradeFlow(sc,false,false);
        TradeFlow(sc,true,false);
        TradeFlow(sc,true,true);
    }
    private static void TradeFlow(Sc sc,bool hd,bool clips)
    {
        using var r=new ReceiptRig(sc,hd,clips);
        var rig=r.Pad;var fields=r.Fields;var w=r.W;var hero=r.Hero;
        var npc=Proxy<CollectorPanelNpc>();var smith=Proxy<Blacksmith>();var small=Proxy<SmallBlacksmith>();
        var desk=Proxy<CollectorPanel>();var forge=Proxy<ForgeLegendary>();var bench=Proxy<ForgeUnderground>();
        var shop=Proxy<ShopBooth>();var item=Proxy<InventItem>();var data=Proxy<GameData>();
        foreach(var e in new Entity[]{npc,smith,small,shop})
        {
            fields.Attach(e);fields.Int(e,typeof(Entity),"cx",0);fields.DoubleField(e,typeof(Entity),"xr",.5);
        }
        fields.Identity(desk);fields.Identity(forge);fields.Identity(bench);
        var affixes=Proxy<dc.hl.types.ArrayObj>();w.Value(item,typeof(InventItem),"affixes",affixes);
        w.Value(Game.Class.ME,typeof(Game),"data",data);
        var stock=w.Writer<InventItem?>(shop,typeof(ShopBooth),"item",item);
        var price=fields.IntegerField(shop,typeof(ShopBooth),"price",1);
        var wallet=fields.IntegerField(data,typeof(GameData),"money",20);
        var pay=fields.IntegerField(hero,typeof(Hero),"cells",10);
        var visit=rig.Handler<Hook_CollectorPanelNpc.hook_onActivate>();
        var merchant=rig.Handler<Hook_Blacksmith.hook_onActivate>();var mini=rig.Handler<Hook_SmallBlacksmith.hook_onActivate>();
        var open=rig.Handler<Hook_Blacksmith.hook_openUI>();var openM=rig.Handler<Hook_SmallBlacksmith.hook_openUI>();
        var show=rig.Handler<Hook__CollectorPanel.hook___constructor__>();
        var make=rig.Handler<Hook__ForgeLegendary.hook___constructor__>();
        var makeM=rig.Handler<Hook__ForgeUnderground.hook___constructor__>();
        var close=rig.Handler<Hook_CollectorPanel.hook_onDispose>();var leave=rig.Handler<Hook_ForgeLegendary.hook_onDispose>();
        var leaveM=rig.Handler<Hook_ForgeUnderground.hook_onDispose>();
        var give=rig.Handler<Hook_CollectorPanel.hook_tryInvest>();
        var build=rig.Handler<Hook_ForgeLegendary.hook_onTryToInvest>();
        var measure=rig.Handler<Hook_ItemMetaManager.hook_f_getIngameLootRatio>();
        var refine=rig.Handler<Hook_ForgeUnderground.hook_reforge>();
        var add=rig.Handler<Hook_InventItem.hook_addAffix>();
        var equip=rig.Handler<Hook_Hero.hook_onEquipedItemsChange>();
        var buy=rig.Handler<Hook_ShopBooth.hook_buy>();
        Hook__CollectorPanel.orig___constructor__ cd=static (_,_)=>{};
        Hook__ForgeLegendary.orig___constructor__ cf=static _=>{};
        Hook__ForgeUnderground.orig___constructor__ cm=static _=>{};
        Hook_CollectorPanelNpc.orig_onActivate select=(_,_,_)=>show(cd,desk,npc);
        Hook_Blacksmith.orig_onActivate black=static (_,_,_)=>{};
        Hook_SmallBlacksmith.orig_onActivate little=static (_,_,_)=>{};
        Hook_Blacksmith.orig_openUI fen=_=>make(cf,forge);
        Hook_SmallBlacksmith.orig_openUI tool=(_,_)=>makeM(cm,bench);
        Hook_CollectorPanel.orig_onDispose dismiss=static _=>{};
        Hook_ForgeLegendary.orig_onDispose depart=static _=>{};
        Hook_ForgeUnderground.orig_onDispose done=static _=>{};
        Hook_CollectorPanel.orig_tryInvest one=_=>{pay(9);return 1;};
        var book=Proxy<ItemMetaManager>();double to=.2;
        Hook_ItemMetaManager.orig_f_getIngameLootRatio read=static (_,_)=>.1;
        Hook_ItemMetaManager.orig_f_getIngameLootRatio final=(_,_)=>to;
        Hook_ForgeLegendary.orig_onTryToInvest paid=(_,level)=>{
            measure(read,book,level);pay(9);measure(final,book,level);return true;};
        Hook_InventItem.orig_addAffix append=(it,_,_)=>{rig.World.InventoryCount(affixes,3);return it;};
        Hook_Hero.orig_onEquipedItemsChange changed=static (_,_,_,_)=>{};
        Hook_ForgeUnderground.orig_reforge raise=(_,it,_)=>{
            add(append,it,null!,HaxeProxy.Runtime.Ref<bool>.Null);equip(changed,hero,HaxeProxy.Runtime.Ref<bool>.Null,HaxeProxy.Runtime.Ref<bool>.Null,HaxeProxy.Runtime.Ref<bool>.Null);};
        Hook_ShopBooth.orig_buy sell=(_,_,_)=>{wallet(19);stock(null);};
        void Collector(){pay(10);visit(select,npc,hero,false);}
        void Smith(){pay(10);merchant(black,smith,hero,false);open(fen,smith);}
        void Smithy(){rig.World.InventoryCount(affixes,2);mini(little,small,hero,false);openM(tool,small,HaxeProxy.Runtime.Ref<bool>.Null);}
        void Shop(){stock(item);price(1);wallet(20);}
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);r.Advance();
            visit(select,npc,r.Other,false);pay(10);give(one,desk);r.Expect(0,"partner deposit");
            Collector();s_paused=true;
            try
            {
                rig.Poll();sc.True(rig.Output.SceneOnly && rig.Output.ActionSession(CatalogueCue.Gold)==null &&
                    rig.Output.FeedbackSession()==null,"private counter only");
                sc.Equal(1,give(one,desk),"return 1");
                r.Expect(hd?CatalogueCue.Invest:0,"one debit");
                r.Advance(200);give(_=>{pay(4);return 2;},desk);
                r.Expect(hd?CatalogueCue.Invest:0,"five debit",credits:3);
                r.Advance();give(_=>1,desk);r.Expect(0,"no actual debit");
                give(_=>{pay(3);return 0;},desk);r.Expect(0,"failed investment");
                rig.World.Options(true);rig.Poll();pay(10);give(one,desk);r.Expect(0,"options");
            }
            finally {rig.World.Options(false);s_paused=false;close(dismiss,desk);}
            rig.Poll();rig.Settle();rig.Poll();r.Advance();
            pay(10);give(one,desk);r.Expect(0,"closed");
            Smith();to=.1;build(paid,forge,1);r.Expect(0,"no threshold");
            r.Advance();pay(10);to=.2;build(paid,forge,1);r.Expect(CatalogueCue.Forge,"threshold");leave(depart,forge);
            r.Advance();Smithy();refine(raise,bench,item,0);r.Expect(0,"reroll");
            r.Advance();refine(raise,bench,item,1);r.Expect(0,"no additional affix");
            r.Advance();rig.World.InventoryCount(affixes,2);refine(raise,bench,item,1);
            r.Expect(CatalogueCue.Forge,"actual quality up");leaveM(done,bench);
            r.Advance();Shop();buy(sell,shop,r.Other,HaxeProxy.Runtime.Ref<bool>.Null);r.Expect(0,"remote");
            Shop();price(0);buy(sell,shop,hero,HaxeProxy.Runtime.Ref<bool>.Null);r.Expect(0,"gift");
            Shop();buy((_,_,_)=>stock(null),shop,hero,HaxeProxy.Runtime.Ref<bool>.Null);r.Expect(0,"no charge");
            Shop();buy((_,_,_)=>wallet(19),shop,hero,HaxeProxy.Runtime.Ref<bool>.Null);r.Expect(0,"no transfer");
            Shop();buy(sell,shop,hero,HaxeProxy.Runtime.Ref<bool>.Null);r.Expect(hd?CatalogueCue.Purchase:0,"sale");
            r.Advance();r.Configure(r.Settings with { World=false });Smith();build(paid,forge,1);Shop();buy(sell,shop,hero,HaxeProxy.Runtime.Ref<bool>.Null);
            r.Expect(0,"world off");r.Configure(r.Settings);leave(depart,forge);
        }
        if(!clips)return;
        void Bind(){rig.Feedback.ClosePanel(null);}
        void QueueSmith(){merchant(black,smith,hero,false);}
        void QueueSmall(){mini(little,small,hero,false);}
        r.Bench("CollectorPanelNpc.onActivate",()=>select(npc,hero,false),Collector,0,Bind);
        r.Bench("Blacksmith.onActivate",()=>black(smith,hero,false),QueueSmith,0,Bind);
        r.Bench("SmallBlacksmith.onActivate",()=>little(small,hero,false),QueueSmall,0,Bind);
        r.Bench("Blacksmith.openUI",()=>fen(smith),()=>open(fen,smith),0,QueueSmith);
        r.Bench("SmallBlacksmith.openUI",()=>tool(small,HaxeProxy.Runtime.Ref<bool>.Null),()=>openM(tool,small,HaxeProxy.Runtime.Ref<bool>.Null),0,QueueSmall);
        r.Bench("CollectorPanel.ctor",()=>cd(desk,npc),()=>show(cd,desk,npc),0);
        r.Bench("ForgeLegendary.ctor",()=>cf(forge),()=>make(cf,forge),0);
        r.Bench("ForgeUnderground.ctor",()=>cm(bench),()=>makeM(cm,bench),0);
        r.Bench("CollectorPanel.onDispose",()=>dismiss(desk),()=>close(dismiss,desk),0,Collector);
        r.Bench("ForgeLegendary.onDispose",()=>depart(forge),()=>leave(depart,forge),0,Smith);
        r.Bench("ForgeUnderground.onDispose",()=>done(bench),()=>leaveM(done,bench),0,Smithy);
        r.Bench("CollectorPanel.tryInvest",()=>one(desk),()=>give(one,desk),CatalogueCue.Invest,Collector);
        r.Bench("ForgeLegendary.onTryToInvest",()=>paid(forge,1),()=>build(paid,forge,1),CatalogueCue.Forge,Smith);
        r.Bench("ItemMetaManager.f_getIngameLootRatio",()=>read(book,1),()=>measure(read,book,1),0);
        r.Bench("ForgeUnderground.reforge",()=>raise(bench,item,1),()=>refine(raise,bench,item,1),CatalogueCue.Forge,Smithy);
        r.Bench("InventItem.addAffix",()=>append(item,null!,HaxeProxy.Runtime.Ref<bool>.Null),()=>add(append,item,null!,HaxeProxy.Runtime.Ref<bool>.Null),0);
        r.Bench("Hero.onEquipedItemsChange",()=>changed(hero,HaxeProxy.Runtime.Ref<bool>.Null,HaxeProxy.Runtime.Ref<bool>.Null,HaxeProxy.Runtime.Ref<bool>.Null),
            ()=>equip(changed,hero,HaxeProxy.Runtime.Ref<bool>.Null,HaxeProxy.Runtime.Ref<bool>.Null,HaxeProxy.Runtime.Ref<bool>.Null),0);
        r.Bench("ShopBooth.buy",()=>sell(shop,hero,HaxeProxy.Runtime.Ref<bool>.Null),()=>buy(sell,shop,hero,HaxeProxy.Runtime.Ref<bool>.Null),CatalogueCue.Purchase,Shop);
        r.Measure("trade");
    }
}
