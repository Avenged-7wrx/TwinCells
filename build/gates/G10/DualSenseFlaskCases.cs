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
using dc.tool.mainSkills;
using dc.tool.mainSkills.blackboards;
using Cure = dc.pow.Heal;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Ev = dc.level._LevelAudio.Event;
using King = dc.en.mob.boss.KingsHand;
using KingHook = dc.en.mob.boss.Hook_KingsHand;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    internal static void FlaskCues(Sc sc)
    {
        sc.Install(18,27);
        TestFlasks(sc,false,false);
        TestFlasks(sc,true,false);
        TestFlasks(sc,true,true);
    }

    private static void TestFlasks(Sc sc,bool hd,bool clips)
    {
        using var r=new ReceiptRig(sc,hd,clips);
        var rig=r.Pad;var fields=r.Fields;var w=r.W;
        var hero=r.Hero;var other=r.Other;
        var flask=Proxy<HealFlask>();var special=Proxy<CollectorFlask>();var partner=Proxy<HealFlask>();
        var board=Proxy<HealBlackBoard>();var inv=Proxy<Inventory>();var items=Proxy<dc.hl.types.ArrayObj>();
        var heal=Proxy<Cure>();var unrelated=Proxy<Cure>();
        fields.Attach(flask);fields.Attach(special);fields.Attach(partner);fields.Attach(heal);fields.Attach(unrelated);
        w.Value(flask,typeof(HeroMainSkill),"hero",hero);w.Value(special,typeof(HeroMainSkill),"hero",hero);
        w.Value(partner,typeof(HeroMainSkill),"hero",other);w.Value(flask,typeof(Heal),"blackboard",board);
        w.Value(hero,typeof(Hero),"inventory",inv);w.Value(inv,typeof(Inventory),"items",items);
        var left=fields.IntegerField(board,typeof(HealBlackBoard),"healings",3);
        void count(int n)=>rig.World.InventoryCount(items,n);
        count(5);sc.Equal(5,hero.inventory.items.length,"isolated inventory count");
        var begin=rig.Handler<Hook_HealFlask.hook_onStart>();var finish=rig.Handler<Hook_HealFlask.hook_onEnd>();
        var abort=rig.Handler<Hook_HealFlask.hook_onCancel>();var otherBegin=rig.Handler<Hook_CollectorFlask.hook_onStart>();
        var otherEnd=rig.Handler<Hook_CollectorFlask.hook_onEnd>();var otherAbort=rig.Handler<Hook_CollectorFlask.hook_onCancel>();
        var create=rig.Handler<dc.pow.Hook__Heal.hook___constructor__>();var stop=rig.Handler<dc.pow.Hook_Heal.hook_onEnd>();
        Hook_HealFlask.orig_onStart start=static _=>{};Hook_HealFlask.orig_onCancel cancel=static _=>{};
        Hook_HealFlask.orig_onEnd spend=_=>left(2);
        Hook_CollectorFlask.orig_onStart open=static _=>{};Hook_CollectorFlask.orig_onCancel leave=static _=>{};
        Hook_CollectorFlask.orig_onEnd consume=_=>count(4);
        dc.pow.Hook__Heal.orig___constructor__ build=static (_,_,_,_,_)=>{};
        dc.pow.Hook_Heal.orig_onEnd close=static _=>{};
        void Reset(){left(3);count(5);s_life=75;}
        void New(){r.Advance();Reset();}
        void Drink()=>begin(start,flask);
        void Collector()=>otherBegin(open,special);
        void CureLocal()=>create(build,heal,hero,25,.75,.1);
        void Silent(string label)=>r.Expect(0,label);
        Hook_HealFlask.orig_onEnd use=_=>{CureLocal();left(2);};
        var active=(int[])AccessTools.Field(typeof(MotionSession),"_activeEpisodes").GetValue(r.Owner)!;
        int Current()=>Volatile.Read(ref active[(int)CatalogueCue.HealRise]);
        var model=new MotionMixer();
        void Render(bool early)
        {
            model.Generation(r.Owner.Epoch);
            model.Start(new(default,1,r.Now,r.Owner.Epoch,Kind:HdCue.Catalogue,Action:CatalogueCue.Flask),100);
            int episode=Current();
            sc.True(episode!=0,"deficit + matching heal");
            model.Start(new(default,1,r.Now,r.Owner.Epoch,Kind:HdCue.Catalogue,Action:CatalogueCue.HealRise,
                Delay:5280,Episode:episode),100);
            for(int i=0;i<42;i++)
            {
                if(i==2){stop(close,unrelated);sc.True(Current()==episode,"unrelated cure ignored");}
                if(i==(early?7:27)){stop(close,heal);sc.True(Current()==0,"exact cure ended");}
                model.ReleaseEnded(active);r.Sink.Expect(sc,model,"flask "+i);
                r.Advance(10);
            }
        }
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);
            New();Drink();r.Advance(280);finish(spend,flask);r.Expect(CatalogueCue.Flask,role+" debit");
            New();Collector();otherEnd(consume,special);r.Expect(CatalogueCue.Flask,role+" special");
            if(!hd)continue;
            New();Drink();Silent("start alone");r.Advance(200);abort(cancel,flask);finish(use,flask);Silent("cancelled");
            New();Collector();otherAbort(leave,special);otherEnd(consume,special);Silent("cancelled special");
            New();Drink();finish(static _=>{},flask);Silent("no charge used");
            New();Collector();otherEnd(static _=>{},special);Silent("special not removed");
            New();begin(start,partner);finish(use,partner);Silent("partner");
            New();CureLocal();stop(close,heal);Silent("different healing source");
            New();Drink();s_life=100;finish(use,flask);r.Expect(CatalogueCue.Flask,"full life, no rise");
            New();Drink();finish(_=>{create(build,heal,other,25,.75,.1);left(2);},flask);r.Expect(CatalogueCue.Flask,"foreign patient");
            New();Drink();finish(_=>{create(build,heal,hero,0,.75,.1);left(2);},flask);r.Expect(CatalogueCue.Flask,"zero cure");
            New();Drink();r.Owner.Reset();finish(use,flask);Silent("epoch");
            New();r.Configure(r.Settings with {States=false});Drink();finish(use,flask);r.Configure(r.Settings);Silent("states off");
            New();InteractionSync.InRemoteHapticAction=true;
            try{Drink();finish(use,flask);}finally{InteractionSync.InRemoteHapticAction=false;}
            Silent("remote replay");
            New();Drink();r.Advance(280);finish(use,flask);Render(false);
            New();Drink();r.Advance(280);finish(use,flask);Render(true);
        }
        if(!clips)return;
        var (potion,pc)=r.Upload("hero","use_potion.wav",131);
        var request=rig.Handler<Hook_LevelAudio.hook_playEvent>();
        Hook_LevelAudio.orig_playEvent queue=(_,_,_,_,_)=>r.Ev;
        Hook_HealFlask.orig_onEnd sip=_=>{request(queue,r.Audio,potion,null,null,null!);left(2);};
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);
            New();Drink();finish(sip,flask);Silent("pending");r.Batch(potion);r.Expect(CatalogueCue.Flask,"potion clip",pc);
            New();Drink();finish(sip,flask);r.Batch(potion,false);Silent("refused");
        }
        r.Bench("HealFlask.onStart",()=>start(flask),Drink,0,Reset,()=>abort(cancel,flask));
        r.Bench("HealFlask.onCancel",()=>cancel(flask),()=>abort(cancel,flask),0,Drink);
        r.Bench("HealFlask.onEnd",()=>spend(flask),()=>finish(spend,flask),CatalogueCue.Flask,()=>{Reset();Drink();});
        r.Bench("CollectorFlask.onStart",()=>open(special),Collector,0,Reset,()=>otherAbort(leave,special));
        r.Bench("CollectorFlask.onCancel",()=>leave(special),()=>otherAbort(leave,special),0,Collector);
        r.Bench("CollectorFlask.onEnd",()=>consume(special),()=>otherEnd(consume,special),CatalogueCue.Flask,()=>{Reset();Collector();});
        r.Bench("Heal.constructor",()=>build(heal,hero,25,.75,.1),CureLocal,0);
        r.Bench("Heal.onEnd",()=>close(heal),()=>stop(close,heal),0);
        r.Bench("HealFlask.onEnd.sound",()=>sip(flask),()=>finish(sip,flask),0,
            ()=>{rig.Feedback.EndSoundBatch();Reset();Drink();},pending:true);
        r.Measure("flask");
    }
}
