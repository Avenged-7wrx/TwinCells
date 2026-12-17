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
    internal static void Encounters(Sc sc)
    {
        sc.Install(18,27);
        EncounterRoute(sc,false,false);
        EncounterRoute(sc,true,false);
        EncounterRoute(sc,true,true);
    }
    private static void EncounterRoute(Sc sc,bool hd,bool clips)
    {
        using var r=new ReceiptRig(sc,hd,clips);
        var rig=r.Pad;var fields=r.Fields;var w=r.W;
        var hero=r.Hero;
        var boss=Proxy<King>();var tower=Proxy<AmazonManager>();var fighter=Proxy<dc.en.mob.AmazonSurvival>();
        var spikes=Proxy<dc.en.ltrap.Spikes>();var shooter=Proxy<dc.en.ltrap.Shooter>();
        var axes=Proxy<dc.en.ltrap.RotatingAxes>();var ball=Proxy<dc.en.ltrap.RotatingBall>();
        var sk=Proxy<OldSkill>();
        foreach(var e in new Entity[]{boss,tower,fighter,spikes,shooter,axes,ball})
        {
            fields.Attach(e);fields.Int(e,typeof(Entity),"cx",0);fields.Int(e,typeof(Entity),"cy",0);
            fields.DoubleField(e,typeof(Entity),"xr",.5);fields.DoubleField(e,typeof(Entity),"yr",1);
            fields.Int(e,typeof(Entity),"isOnScreen",1);
        }
        fields.DoubleField(hero,typeof(Entity),"dy",0);fields.DoubleField(hero,typeof(Entity),"bdy",0);
        fields.Int(axes,typeof(Entity),"cx",4);fields.Int(ball,typeof(Entity),"cx",4);
        fields.DoubleField(axes,typeof(Entity),"radius",96);fields.DoubleField(ball,typeof(Entity),"radius",96);
        fields.DoubleField(axes,typeof(Entity),"hei",0);fields.DoubleField(ball,typeof(Entity),"hei",0);
        var angle=fields.DoubleField(axes,typeof(dc.en.ltrap.RotatingAxes),"ang",0);
        fields.DoubleField(ball,typeof(dc.en.ltrap.RotatingBall),"ang",System.Math.PI);
        var x=fields.IntegerField(spikes,typeof(Entity),"cx",0);
        var active=fields.IntegerField(spikes,typeof(Entity),"isOnScreen",1);
        var buried=fields.IntegerField(spikes,typeof(dc.en.ltrap.Spikes),"inGround",1);
        var natural=fields.IntegerField(spikes,typeof(dc.en.ltrap.Spikes),"natural",0);
        var ready=fields.IntegerField(boss,typeof(dc.en.mob.Boss),"ready",0);
        var level=fields.IntegerField(boss,typeof(dc.en.mob.Boss),"bossLevel",0);
        fields.Int(tower,typeof(AmazonManager),"heroTriggeredBossRoom",1);
        var index=fields.IntegerField(tower,typeof(AmazonManager),"fightAmazonIndex",0);
        var fighting=fields.IntegerField(fighter,typeof(dc.en.mob.AmazonBase),"hasFight",0);
        w.Value(tower,typeof(AmazonManager),"amazonSurvival",fighter);
        w.Value<dc.en.mob.AmazonTactic?>(tower,typeof(AmazonManager),"amazonTactic",null);
        w.Value<dc.en.mob.AmazonBrutal?>(tower,typeof(AmazonManager),"amazonBrutal",null);
        void Final(bool last)=>w.Value(tower,typeof(AmazonManager),"get_allAmazonsDefeated",last,true);
        w.Value(shooter,typeof(dc.en.ltrap.Shooter),"sk",sk);
        var cd=fields.DoubleField(sk,typeof(OldSkill),"coolDownF",0);
        var begin=rig.Handler<dc.en.mob.Hook_Boss.hook_setReady>();var phase=rig.Handler<dc.en.mob.Hook_Boss.hook_bossLevelUp>();
        var finish=rig.Handler<dc.en.mob.Hook_Boss.hook_onDie>();
        var start=rig.Handler<Hook_AmazonManager.hook_onBossFightCinematicStarted>();
        var room=rig.Handler<Hook_AmazonManager.hook_activateDeactivateAmazonsBossRoom>();
        var lost=rig.Handler<Hook_AmazonManager.hook_onAmazonDeath>();
        var reset=rig.Handler<Hook_AmazonManager.hook_resetBossFightData>();
        var up=rig.Handler<dc.en.ltrap.Hook_Spikes.hook_goOut>();
        var fire=rig.Handler<dc.en.ltrap.Hook_Shooter.hook_trigger>();
        var spin=rig.Handler<dc.en.ltrap.Hook_RotatingAxes.hook_fixedUpdate>();
        var roll=rig.Handler<dc.en.ltrap.Hook_RotatingBall.hook_fixedUpdate>();
        var fixedTrap=rig.Handler<dc.en.ltrap.Hook_Spikes.hook_fixedUpdate>();
        var sample=rig.Handler<Hook_Hero.hook_postUpdate>();
        dc.en.mob.Hook_Boss.orig_setReady enter=_=>ready(1);
        dc.en.mob.Hook_Boss.orig_bossLevelUp grow=_=>level(1);
        dc.en.mob.Hook_Boss.orig_onDie killed=_=>ProxyWorld.MobLife=0;
        Hook_AmazonManager.orig_onBossFightCinematicStarted cine=static _=>{};
        Hook_AmazonManager.orig_activateDeactivateAmazonsBossRoom fight=_=>fighting(1);
        Hook_AmazonManager.orig_onAmazonDeath killedOne=_=>index(1);
        Hook_AmazonManager.orig_resetBossFightData restore=static _=>{};
        dc.en.ltrap.Hook_Spikes.orig_goOut rise=(_,_,_)=>buried(0);
        dc.en.ltrap.Hook_Shooter.orig_trigger shoot=_=>cd(60);
        dc.en.ltrap.Hook_RotatingAxes.orig_fixedUpdate turn=static _=>{};
        dc.en.ltrap.Hook_RotatingBall.orig_fixedUpdate move=static _=>{};
        dc.en.ltrap.Hook_Spikes.orig_fixedUpdate fixedSpike=static _=>{};
        Hook_Hero.orig_postUpdate frame=static _=>{};
        var clear=AccessTools.Method(typeof(DualSenseFeedback),"ClearContacts").CreateDelegate<Action>(rig.Feedback);
        void New(){ProxyWorld.MobLife=100;ready(0);level(0);rig.Feedback.ResetEncounter();clear();}
        void Quiet(string label)=>r.Expect(0,label);
        void Wake()=>begin(enter,boss);
        void Spike()=>up(rise,spikes,false,HaxeProxy.Runtime.Ref<bool>.Null);
        void Shoot()=>fire(shoot,shooter);
        void Sweep(){spin(turn,axes);sample(frame,hero);}
        void EmptyTraps(){rig.Feedback.ForgetTraps();buried(1);cd(0);}
        void Tower(){rig.Feedback.ResetEncounter();index(0);fighting(0);start(cine,tower);}
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);r.Advance();New();
            Wake();r.Expect(CatalogueCue.BossReady,"boss ready");
            if(hd){r.Advance(10);Wake();Quiet("repeat ready");}
            r.Advance(940);phase(grow,boss);r.Expect(CatalogueCue.BossPhase,"phase");
            if(hd){r.Advance(250);finish(_=>{},boss);Quiet("prevent death");}
            r.Advance(800);finish(killed,boss);r.Expect(CatalogueCue.BossDeath,"finish");
            if(!hd)continue;
            r.Advance();finish(killed,boss);Quiet("no second finish");
            r.Advance();Tower();room(_=>{},tower);Quiet("no hasFight");
            room(fight,tower);r.Expect(CatalogueCue.BossReady,"lighthouse");
            Final(false);r.Advance();lost(killedOne,tower);r.Expect(CatalogueCue.BossPhase,"one amazon");
            Final(true);r.Advance();lost(_=>index(2),tower);r.Expect(CatalogueCue.BossDeath,"last amazon");
            reset(restore,tower);r.Advance();room(fight,tower);Quiet("room reset");
            r.Advance();EmptyTraps();x(4);Spike();Quiet("far");x(0);buried(1);Spike();
            r.Expect(CatalogueCue.Trap,"spikes");r.Advance(100);buried(1);Spike();Quiet("debounce");
            r.Advance();cd(0);fire(_=>{},shooter);Quiet("no shot");Shoot();r.Expect(CatalogueCue.Trap,"shot");
            r.Advance();EmptyTraps();angle(System.Math.PI*.5);Sweep();Quiet("edge out");
            r.Advance(100);angle(0);Sweep();r.Expect(CatalogueCue.Trap,"second blade");
            r.Advance(100);Sweep();Quiet("inside");r.Advance(100);angle(System.Math.PI*.5);Sweep();Quiet("left");
            r.Advance(500);angle(0);Sweep();r.Expect(CatalogueCue.Trap,"reentry");
            r.Advance();EmptyTraps();roll(move,ball);sample(frame,hero);r.Expect(CatalogueCue.Trap,"ball");
            r.Advance();EmptyTraps();natural(1);buried(0);fixedTrap(fixedSpike,spikes);sample(frame,hero);
            r.Expect(CatalogueCue.Trap,"permanent spikes");natural(0);
            r.Advance();EmptyTraps();active(0);Spike();Quiet("invisible");active(1);
            r.Advance();New();EmptyTraps();InteractionSync.InRemoteHapticAction=true;
            try{Wake();Spike();Shoot();}finally{InteractionSync.InRemoteHapticAction=false;}
            Quiet("remote");
            r.Advance();New();r.Configure(r.Settings with { World=false,Environment=false });EmptyTraps();Wake();Spike();
            Quiet("disabled");r.Configure(r.Settings);
        }
        if(!clips)return;
        var (sound,clip)=r.Upload("env","trap_spike.wav",191);
        var at=rig.Handler<Hook_LevelAudio.hook_playEventAt>();
        Hook_LevelAudio.orig_playEventAt queue=(_,_,_,_,_,_,_)=>r.Ev;
        dc.en.ltrap.Hook_Spikes.orig_goOut sounded=(_,_,_)=>{buried(0);at(queue,r.Audio,sound,12,24,null,null,null!);};
        r.Advance();EmptyTraps();up(sounded,spikes,false,HaxeProxy.Runtime.Ref<bool>.Null);Quiet("channel pending");
        r.Batch(sound);r.Expect(CatalogueCue.Trap,"spike clip",clip);
        void Start(){New();Wake();r.Ring.Take(out _);}
        void InRoom(){Tower();room(fight,tower);r.Ring.Take(out _);}
        Final(false);
        r.Bench("Boss.setReady",()=>enter(boss),Wake,CatalogueCue.BossReady,New);
        r.Bench("Boss.bossLevelUp",()=>grow(boss),()=>phase(grow,boss),CatalogueCue.BossPhase,Start);
        r.Bench("Boss.onDie",()=>killed(boss),()=>finish(killed,boss),CatalogueCue.BossDeath,Start);
        r.Bench("AmazonManager.onBossFightCinematicStarted",()=>cine(tower),()=>start(cine,tower),0,rig.Feedback.ResetEncounter);
        r.Bench("AmazonManager.activateDeactivateAmazonsBossRoom",()=>fight(tower),()=>room(fight,tower),CatalogueCue.BossReady,Tower);
        r.Bench("AmazonManager.onAmazonDeath",()=>killedOne(tower),()=>lost(killedOne,tower),CatalogueCue.BossPhase,InRoom);
        r.Bench("AmazonManager.resetBossFightData",()=>restore(tower),()=>reset(restore,tower),0,Tower);
        r.Bench("Spikes.goOut",()=>rise(spikes,false,HaxeProxy.Runtime.Ref<bool>.Null),Spike,CatalogueCue.Trap,EmptyTraps);
        r.Bench("Shooter.trigger",()=>shoot(shooter),Shoot,CatalogueCue.Trap,EmptyTraps);
        r.Bench("RotatingAxes.fixedUpdate",()=>turn(axes),()=>spin(turn,axes),0,EmptyTraps);
        r.Bench("RotatingBall.fixedUpdate",()=>move(ball),()=>roll(move,ball),0,EmptyTraps);
        r.Bench("Spikes.fixedUpdate",()=>fixedSpike(spikes),()=>fixedTrap(fixedSpike,spikes),0,
            ()=>{EmptyTraps();natural(1);buried(0);});
        r.Bench("Hero.postUpdate.blade",()=>frame(hero),()=>sample(frame,hero),CatalogueCue.Trap,
            ()=>{EmptyTraps();spin(turn,axes);});
        r.Measure("encounter");
    }
}
