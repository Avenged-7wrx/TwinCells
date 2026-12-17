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
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Ev = dc.level._LevelAudio.Event;
using King = dc.en.mob.boss.KingsHand;
using KingHook = dc.en.mob.boss.Hook_KingsHand;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    internal static void PickupCues(Sc sc)
    {
        sc.Install(18,27);
        PickupRoute(sc,false,false);
        PickupRoute(sc,true,false);
        PickupRoute(sc,true,true);
    }

    private static void PickupRoute(Sc sc,bool hd,bool clips)
    {
        Console.WriteLine($"pickup route hd={hd} clips={clips}");
        using var r=new ReceiptRig(sc,hd,clips);
        var rig=r.Pad;var fields=r.Fields;var w=r.W;
        var hero=r.Hero;var other=r.Other;
        var ore=Proxy<GoldOre>();var gem=Proxy<Gem>();var cell=Proxy<GenericCell>();
        var drop=Proxy<ItemDrop>();var item=Proxy<InventItem>();var foreign=Proxy<InventItem>();
        var shrine=Proxy<UpgradeShrine>();var movie=Proxy<TierItemFound>();
        var data=Proxy<GameData>();w.Value(Game.Class.ME,typeof(Game),"data",data);
        fields.Int(hero,typeof(Entity),"cx",0);fields.Int(hero,typeof(Entity),"cy",0);
        fields.DoubleField(hero,typeof(Entity),"xr",.5);fields.DoubleField(hero,typeof(Entity),"yr",1);
        int money=0,cells=0,uid=20;
        var cash=fields.IntegerField(data,typeof(GameData),"money",0);
        var combo=fields.IntegerField(hero,typeof(Hero),"goldCombo",0);
        var award=fields.IntegerField(hero,typeof(Hero),"cells",0);
        var serial=fields.IntegerField(shrine,typeof(Entity),"__uid",uid);
        fields.Int(item,typeof(InventItem),"__uid",21);fields.Int(foreign,typeof(InventItem),"__uid",22);
        foreach(var actor in new Entity[]{ore,gem,cell,drop})fields.Attach(actor);
        w.Value(shrine,typeof(UpgradeShrine),"item",item);
        var pick=rig.Handler<Hook_Gem.hook_pickUp>();
        var getGold=rig.Handler<Hook_GoldOre.hook_pickUp>();
        var getCell=rig.Handler<Hook_GenericCell.hook_pickUp>();
        var effect=rig.Handler<Hook_Hero.hook_applyItemPickEffect>();
        var finish=rig.Handler<Hook_Hero.hook_onAfterPickItem>();
        var activate=rig.Handler<Hook_UpgradeShrine.hook_onActivate>();
        var observer=LootGateway.Observer!;
        sc.True(ReferenceEquals(observer,rig.Feedback),"installed grant observer");
        Hook_GoldOre.orig_pickUp gold=(_,_)=>cash(++money);
        Hook_Gem.orig_pickUp add=(_,_)=>cash(++money);
        Hook_GenericCell.orig_pickUp earn=(_,_)=>award(++cells);
        Hook_Hero.orig_applyItemPickEffect apply=static (_,_,_)=>{};
        Hook_Hero.orig_onAfterPickItem end=static (_,_)=>{};
        Hook_UpgradeShrine.orig_onActivate watch=(_,_,_)=>rig.World.Cinematic(movie);
        void ResetScroll(){rig.World.Cinematic(null);serial(++uid);}
        void New(){ResetScroll();r.Advance();}
        void Item(Hero h){effect(apply,h,drop,item);finish(end,h,item);}
        void All(Hero h)
        {
            getGold(gold,ore,h);pick(add,gem,h);getCell(earn,cell,h);
            Item(h);ResetScroll();activate(watch,shrine,h,false);rig.World.Cinematic(null);
        }
        var grant=new LootRecord(LootOp.Grant,"id","request","lease");
        var done=new LootRecord(LootOp.Commit,"id","request","lease");
        var bundle=new LootRecord(LootOp.Commit,"id","request","lease",Cells:5);
        var mismatch=new LootRecord(LootOp.Commit,"id","request","other");
        void Grant(Entity actor)=>observer.Granted(actor,hero,in grant);
        void Commit(){observer.Confirmed(in done);observer.Released(grant.Id);}
        void Silent(string label)=>r.Expect(0,label);
        SoundClip? scrollClip=null;
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            Console.WriteLine($"pickup role={role}");
            rig.World.Cinematic(null);r.Role(role);
            New();getGold(gold,ore,hero);r.Expect(CatalogueCue.Gold,role+" money");
            New();pick(add,gem,hero);r.Expect(CatalogueCue.Gold,role+" gem");
            New();getCell(earn,cell,hero);r.Expect(CatalogueCue.Cell,role+" cell");
            New();Item(hero);r.Expect(CatalogueCue.Item,role+" item");
            New();activate(watch,shrine,hero,false);r.Expect(CatalogueCue.Scroll,role+" scroll",scrollClip);
            if(!hd)continue;
            r.Advance();activate(watch,shrine,hero,false);effect(apply,hero,shrine,item);finish(end,hero,item);
            rig.World.Cinematic(null);activate(watch,shrine,hero,false);Silent("choice screen and used shrine");
            New();activate(static (_,_,_)=>{},shrine,hero,false);Silent("no cinematic");
            New();All(other);Silent("partner");
            r.Reject(()=>All(hero),"pickup",false);
            New();getGold(static (_,_)=>{},ore,hero);getCell(static (_,_)=>{},cell,hero);
            finish(end,hero,item);Silent("no credit or cancelled item");
            New();pick((_,_)=>combo(2),gem,hero);r.Expect(CatalogueCue.Gold,"combo");combo(0);
            r.Advance(89);pick(add,gem,hero);Silent("gold group");
            r.Advance(1);pick(add,gem,hero);r.Expect(CatalogueCue.Gold,"next group");
            New();effect(apply,hero,drop,item);finish(end,hero,foreign);Silent("different item");
            finish(end,hero,item);finish(end,hero,item);r.Expect(CatalogueCue.Item,"confirmed exactly once");
            New();Grant(cell);getCell((_,_)=>award(cells+=5),cell,hero);
            observer.Confirmed(in mismatch);Silent("pending cells and mismatched lease");
            observer.Confirmed(in bundle);observer.Confirmed(in bundle);observer.Released(grant.Id);
            r.Expect(CatalogueCue.Cell,"bundle credited once",credits:5);
            New();Grant(cell);getCell(earn,cell,hero);observer.Confirmed(in bundle);observer.Released(grant.Id);
            award(++cells);Silent("witness mismatch and partner secondary");
            New();Grant(ore);getGold(gold,ore,hero);Silent("gold until commit");
            Commit();r.Expect(CatalogueCue.Gold,"committed gold");
            New();Grant(drop);Item(hero);Silent("item until commit");
            Commit();r.Expect(CatalogueCue.Item,"committed item");
            New();Grant(drop);effect(apply,hero,drop,item);finish((_,_)=>Commit(),hero,item);
            r.Expect(CatalogueCue.Item,"nested host commit");
            New();Grant(drop);effect(apply,hero,drop,item);observer.Released(grant.Id);finish(end,hero,item);
            Grant(ore);getGold(gold,ore,hero);observer.Released(grant.Id);
            Grant(cell);getCell(earn,cell,hero);observer.Released(grant.Id);
            observer.Confirmed(in done);observer.Confirmed(in bundle);Silent("denied and returned, late confirmation");
            New();Grant(drop);Item(hero);r.Owner.Reset();Commit();Silent("revoked while pending");
            New();int originals=0;
            try{pick((_,_)=>{originals++;cash(++money);throw new OperationCanceledException();},gem,hero);}
            catch(OperationCanceledException){}
            sc.Equal(1,originals,"throwing original exactly once");Silent("failed pickup");
        }
        if(!clips)return;
        New();
        var (coin,gc)=r.Upload("inter","gold_1.wav",111);
        var (orb,cc)=r.Upload("inter","absorb.wav",112);
        var (sword,ic)=r.Upload("inter","pick_weapon.wav",113);
        (_,scrollClip)=r.Upload("inter","pick_power.wav",114);
        var request=rig.Handler<Hook_LevelAudio.hook_playEvent>();var play=rig.Handler<Hook_Sound.hook_play>();
        Hook_LevelAudio.orig_playEvent queue=(_,_,_,_,_)=>r.Ev;
        Hook_Sound.orig_play start=(_,_,_,_,_)=>r.Channel;
        Hook_GenericCell.orig_pickUp absorb=(_,_)=>{play(start,orb,null,1,r.Group,null!);award(++cells);};
        Hook_Hero.orig_applyItemPickEffect take=(_,_,_)=>play(start,sword,null,1,r.Group,null!);
        Hook_Gem.orig_pickUp chime=(_,_)=>{request(queue,r.Audio,coin,null,null,null!);cash(++money);};
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            ResetScroll();r.Role(role);
            New();Grant(gem);pick(chime,gem,hero);r.Batch(coin);Silent("audio before commit");Commit();
            r.Expect(CatalogueCue.Gold,"settled coin",gc);
            New();Grant(gem);pick(chime,gem,hero);Commit();Silent("commit before audio");r.Batch(coin);
            r.Expect(CatalogueCue.Gold,"admitted coin",gc);
            New();Grant(gem);pick(chime,gem,hero);observer.Released(grant.Id);r.Batch(coin);Silent("returned with audio pending");
            New();pick(chime,gem,hero);r.Batch(coin,false);Silent("sound denied");
            var next=Proxy<Ev>();w.Value<dc.String?>(next,typeof(Ev),"group",null);
            w.Value(r.Ev,typeof(Ev),"next",next);
            New();pick(chime,gem,hero);pick(chime,gem,hero);r.Batch(coin);
            r.Expect(CatalogueCue.Gold,"one admitted group",gc);
            w.Value<Ev?>(r.Ev,typeof(Ev),"next",null);
            New();getCell(absorb,cell,hero);r.Expect(CatalogueCue.Cell,"UI cell",cc);
            New();effect(take,hero,drop,item);Silent("effect alone");finish(end,hero,item);r.Expect(CatalogueCue.Item,"UI item",ic);
            New();activate(watch,shrine,hero,false);r.Expect(CatalogueCue.Scroll,"cached scroll",scrollClip);
            New();pick(chime,gem,hero);r.Batch(coin);r.Render(CatalogueCue.Gold,gc);
            New();Grant(cell);
            getCell((_,_)=>{play(start,orb,null,1,r.Group,null!);award(cells+=5);},cell,hero);
            observer.Confirmed(in bundle);observer.Released(grant.Id);
            r.Render(CatalogueCue.Cell,cc,5);
            New();effect(take,hero,drop,item);finish(end,hero,item);r.Render(CatalogueCue.Item,ic);
            New();activate(watch,shrine,hero,false);r.Render(CatalogueCue.Scroll,scrollClip);
            ResetScroll();
        }
        Action noop=static ()=>{};
        r.Bench("GoldOre.pickUp",()=>gold(ore,hero),()=>getGold(gold,ore,hero),CatalogueCue.Gold);
        r.Bench("Gem.pickUp",()=>add(gem,hero),()=>pick(add,gem,hero),CatalogueCue.Gold);
        r.Bench("Gem.partner",()=>add(gem,other),()=>pick(add,gem,other),0);
        r.Bench("GenericCell.pickUp",()=>earn(cell,hero),()=>getCell(earn,cell,hero),CatalogueCue.Cell);
        r.Bench("GenericCell.partner",()=>earn(cell,other),()=>getCell(earn,cell,other),0);
        r.Bench("Hero.applyItemPickEffect",()=>apply(hero,drop,item),()=>effect(apply,hero,drop,item),CatalogueCue.Item,after:()=>finish(end,hero,item));
        r.Bench("Hero.onAfterPickItem",()=>end(hero,item),()=>finish(end,hero,item),CatalogueCue.Item,()=>effect(apply,hero,drop,item));
        r.Bench("UpgradeShrine.onActivate",()=>watch(shrine,hero,false),()=>activate(watch,shrine,hero,false),CatalogueCue.Scroll,ResetScroll,ResetScroll,scrollClip);
        r.Bench("SL5.grant",noop,()=>Grant(cell),0,after:()=>observer.Released(grant.Id));
        r.Bench("SL5.commit",noop,()=>observer.Confirmed(in done),CatalogueCue.Item,
            ()=>{observer.Released(grant.Id);Grant(drop);Item(hero);},()=>observer.Released(grant.Id));
        r.Bench("SL5.return",noop,()=>observer.Released(grant.Id),0,()=>{observer.Released(grant.Id);Grant(drop);Item(hero);});
        r.Bench("Gem.pickUp.audio",()=>chime(gem,hero),()=>pick(chime,gem,hero),0,
            ()=>rig.Feedback.EndSoundBatch(),pending:true);
        r.Bench("GenericCell.pickUp.UI",()=>absorb(cell,hero),()=>getCell(absorb,cell,hero),CatalogueCue.Cell,clip:cc);
        r.Bench("Hero.applyItemPickEffect.UI",()=>take(hero,drop,item),()=>effect(take,hero,drop,item),CatalogueCue.Item,
            after:()=>finish(end,hero,item),clip:ic);
        r.Measure("pickups");
    }
}
