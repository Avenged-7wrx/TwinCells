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
    internal static void Traversal(Sc sc)
    {
        sc.Install(18,27);
        TraversalRoute(sc,false,false);
        TraversalRoute(sc,true,false);
        TraversalRoute(sc,true,true);
    }

    private static void TraversalRoute(Sc sc,bool hd,bool clips)
    {
        using var r=new ReceiptRig(sc,hd,clips);
        var rig=r.Pad;var fields=r.Fields;var w=r.W;
        var hero=r.Hero;var other=r.Other;
        var dive=Proxy<DiveAttack>();var tile=Proxy<BreakableGround>();var vine=Proxy<VineLadder>();
        fields.Attach(dive);
        w.Value(dive,typeof(HeroMainSkill),"hero",hero);w.Value(dive,typeof(HeroMainSkill),"isActive",true,true);
        w.Value(hero,typeof(Hero),"isPlayingRunAnim",true,true);
        var yr=fields.DoubleField(hero,typeof(Entity),"yr",1);
        var cy=fields.IntegerField(hero,typeof(Entity),"cy",0);
        var startY=fields.DoubleField(hero,typeof(Entity),"fallStartY",0);
        var dy=fields.DoubleField(hero,typeof(Entity),"dy",0);fields.DoubleField(hero,typeof(Entity),"bdy",0);
        fields.Int(tile,typeof(Entity),"isOnScreen",1);
        fields.Int(vine,typeof(Entity),"cx",0);fields.DoubleField(vine,typeof(Entity),"xr",.5);
        var used=fields.IntegerField(vine,typeof(VineLadder),"used",0);
        var move=(MotionRing)AccessTools.Field(typeof(MotionSession),"_pcm").GetValue(r.Owner)!;
        var voices=(int[])AccessTools.Field(typeof(MotionSession),"_activeEpisodes").GetValue(r.Owner)!;
        var sample=rig.Handler<Hook_Hero.hook_postUpdate>();var land=rig.Handler<Hook_Hero.hook_onLand>();
        var fatal=rig.Handler<Hook_Hero.hook_onFatalFallStart>();var relocate=rig.Handler<Hook_Hero.hook_onTeleportation>();
        var step=rig.Handler<Hook_Hero.hook_playStepSound>();var climb=rig.Handler<Hook_Hero.hook_playClimbSfx>();
        var leave=rig.Handler<Hook_Hero.hook_stopClimbing>();
        var begin=rig.Handler<Hook_DiveAttack.hook_onStart>();var hit=rig.Handler<Hook_DiveAttack.hook_onOwnerLand>();
        var finish=rig.Handler<Hook_DiveAttack.hook_onEnd>();var cancel=rig.Handler<Hook_DiveAttack.hook_onCancel>();
        var floor=rig.Handler<Hook_Hero.hook_breakBreakableGround>();var die=rig.Handler<Hook_BreakableGround.hook_onDie>();
        var use=rig.Handler<Hook_VineLadder.hook_onActivate>();var grow=rig.Handler<Hook_VineLadder.hook_activate>();
        Hook_Hero.orig_postUpdate frame=static _=>{};
        Hook_Hero.orig_onLand landed=static (_,_)=>{};
        Hook_Hero.orig_onFatalFallStart abyss=static (_,_)=>{};
        Hook_Hero.orig_onTeleportation teleport=static _=>{};
        Hook_Hero.orig_playClimbSfx hand=static _=>{};
        Hook_Hero.orig_stopClimbing release=static _=>{};
        Hook_Hero.orig_playStepSound foot=static _=>{};
        Hook_DiveAttack.orig_onStart start=static _=>{};
        Hook_DiveAttack.orig_onOwnerLand impact=static (_,_)=>{};
        Hook_DiveAttack.orig_onCancel abort=static _=>{};
        Hook_DiveAttack.orig_onEnd end=static _=>{};
        Hook_BreakableGround.orig_onDie destroy=static _=>{};
        Hook_Hero.orig_breakBreakableGround smash=(_,_,_)=>die(destroy,tile);
        Hook_VineLadder.orig_activate raise=_=>used(1);
        Hook_VineLadder.orig_onActivate unlock=(_,_,_)=>grow(raise,vine);
        Hook_Hero.orig_onLand slam=(h,amount)=>{hit(impact,dive,amount);step(foot,h);};
        void Fresh(){r.Advance();used(0);yr(.5);dy(.2);cy(2);startY(0);}
        void Start(){begin(start,dive);}
        void Silent(string label)=>r.Expect(0,label);
        int Fall()=>Volatile.Read(ref voices[(int)CatalogueCue.Fall]);
        void LongFall()
        {
            Fresh();relocate(teleport,hero);sample(frame,hero);
            r.Advance(167);sample(frame,hero);r.Advance(33);sample(frame,hero);
        }
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);
            Fresh();Start();if(hd)r.Expect(CatalogueCue.DiveStart,role+" descent");
            r.Advance(120);yr(1);dy(0);land(slam,hero,2);
            r.Expect(CatalogueCue.Dive,role+" slam");sc.True(!move.Take(out _),"no nested footsteps or landing");
            Fresh();Start();if(hd)r.Expect(CatalogueCue.DiveStart,"descent before floor");
            r.Advance(120);land((h,a)=>{slam(h,a);floor(smash,h,1,1);floor(smash,h,2,1);},hero,2);
            r.Expect(CatalogueCue.BreakFloor,role+" accepted multi-tile break");sc.True(!move.Take(out _),"no landing on break");
            if(!hd)continue;
            Fresh();Start();r.Expect(CatalogueCue.DiveStart,"descent before refusal");
            r.Advance(120);floor(static (_,_,_)=>{},hero,1,1);land(slam,hero,2);r.Expect(CatalogueCue.Dive,"refused floor");
            Fresh();Start();r.Expect(CatalogueCue.DiveStart,"before cancel");cancel(abort,dive);hit(impact,dive,2);Silent("cancelled");
            Fresh();w.Value(dive,typeof(HeroMainSkill),"hero",other);Start();hit(impact,dive,2);
            w.Value(dive,typeof(HeroMainSkill),"hero",hero);floor(smash,other,1,1);use(unlock,vine,other,false);
            climb(hand,other);Silent("partner");
            Fresh();use(unlock,vine,hero,false);r.Expect(CatalogueCue.Vine,"learnt rune");
            r.Advance();use(unlock,vine,hero,false);used(0);grow(raise,vine);Silent("old vine or background restore");
            Fresh();climb(hand,hero);r.Expect(CatalogueCue.Climb,"left hand",pan:-1);
            r.Advance(135);climb(hand,hero);r.Expect(CatalogueCue.Climb,"right hand",pan:1);
            r.Advance(135);climb(hand,hero);r.Expect(CatalogueCue.Climb,"left again",pan:-1);
            leave(release,hero);r.Advance(135);climb(hand,hero);r.Expect(CatalogueCue.Climb,"new climb",pan:-1);
            r.Advance(40);climb(hand,hero);Silent("limited hand");r.Advance(65);climb(hand,hero);
            r.Expect(CatalogueCue.Climb,"phase advances on a limited hand",pan:-1);leave(release,hero);
            Fresh();relocate(teleport,hero);cy(1);yr(.6);sample(frame,hero);r.Advance(179);sample(frame,hero);
            Silent("short or low");cy(2);r.Advance(34);sample(frame,hero);r.Expect(CatalogueCue.Fall,"height and time");
            int first=Fall();r.Advance(50);sample(frame,hero);Silent("no repeat");sc.True(first!=0 && Fall()==first,"same fall");
            r.Advance(199);land(landed,hero,2);
            sc.True(Fall()==0 && move.Take(out var touch) && touch.Cue==MotionCue.Landing && !move.Take(out _),"one ordinary landing");
            LongFall();r.Expect(CatalogueCue.Fall,"second fall");relocate(teleport,hero);sc.Equal(0,Fall(),"teleported");
            LongFall();r.Expect(CatalogueCue.Fall,"fatal fall");fatal(abyss,hero,HaxeProxy.Runtime.Ref<double>.Null);
            sc.Equal(0,Fall(),"fatal stop");
            Fresh();InteractionSync.InRemoteHapticAction=true;
            try{Start();floor(smash,hero,1,1);use(unlock,vine,hero,false);climb(hand,hero);}
            finally{InteractionSync.InRemoteHapticAction=false;}
            Silent("remote replay");
            Fresh();r.Configure(r.Settings with {Movement=false,Combat=false,World=false});
            Start();floor(smash,hero,1,1);use(unlock,vine,hero,false);climb(hand,hero);Silent("categories disabled");r.Configure(r.Settings);
        }
        if(!clips)return;
        var (iron,ic)=r.Upload("hero","climb_chain2.wav",141);var (rock,rc)=r.Upload("hero","stomp_floorbreak.wav",142);
        var (leaf,lc)=r.Upload("inter","rune_grow.wav",143);var (boot,bc)=r.Upload("hero","stomp_char1.wav",144);
        var (water,wc)=r.Upload("hero","step_water2.wav",145);var (wet,mc)=r.Upload("hero","step_pipe_wet1.wav",146);
        var (wood,dcClip)=r.Upload("hero","step_wood2.wav",147);
        var request=rig.Handler<Hook_LevelAudio.hook_playEvent>();
        Hook_LevelAudio.orig_playEvent queue=(_,_,_,_,_)=>r.Ev;
        void Sfx(Sound sound)=>request(queue,r.Audio,sound,null,null,null!);
        Hook_Hero.orig_playClimbSfx soundHand=_=>Sfx(iron);
        Hook_Hero.orig_breakBreakableGround crack=(h,x,y)=>{smash(h,x,y);Sfx(rock);};
        Hook_VineLadder.orig_activate sprout=_=>{used(1);Sfx(leaf);};
        Hook_VineLadder.orig_onActivate vineSound=(_,_,_)=>grow(sprout,vine);
        Hook_DiveAttack.orig_onOwnerLand heavy=(_,_)=>Sfx(boot);
        Hook_Hero.orig_onLand collision=(_,h)=>hit(heavy,dive,h);
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);Fresh();leave(release,hero);climb(soundHand,hero);r.Batch(iron);
            r.Expect(CatalogueCue.Climb,"chain",ic,pan:-1);
            Fresh();floor(crack,hero,1,1);r.Batch(rock);r.Expect(CatalogueCue.BreakFloor,"floor",rc);
            Fresh();use(vineSound,vine,hero,false);r.Batch(leaf);r.Expect(CatalogueCue.Vine,"growth",lc);
            Fresh();Start();r.Expect(CatalogueCue.DiveStart,"start");r.Advance(120);
            land(collision,hero,2);r.Batch(boot);r.Expect(CatalogueCue.Dive,"heavy",bc);
            r.Owner.Reset();
            int footIndex=0;
            foreach(var (resource,clip) in new[]{(water,wc),(wet,mc),(wood,dcClip)})
            {
                r.Advance(130);step(_=>{Sfx(resource);Sfx(boot);},hero);r.Batch(resource);
                sc.True(move.Take(out var e) && e.Clip==clip && e.Cue==(footIndex++%2==0?MotionCue.LeftStep:MotionCue.RightStep)
                    && !move.Take(out _),"one C2 material in the original phase");
            }
        }
        void PrepareDive(){Start();r.Ring.Take(out _);}
        void ResetVine()=>used(0);
        void PrepareFall(){relocate(teleport,hero);sample(frame,hero);r.Advance(200);}
        r.Bench("Hero.postUpdate",()=>frame(hero),()=>sample(frame,hero),CatalogueCue.Fall,PrepareFall);
        r.Bench("Hero.postUpdate.partner",()=>frame(other),()=>sample(frame,other),0);
        r.Bench("Hero.onFatalFallStart",()=>abyss(hero,HaxeProxy.Runtime.Ref<double>.Null),()=>fatal(abyss,hero,HaxeProxy.Runtime.Ref<double>.Null),0);
        r.Bench("Hero.onTeleportation",()=>teleport(hero),()=>relocate(teleport,hero),0);
        r.Bench("DiveAttack.onStart",()=>start(dive),Start,CatalogueCue.DiveStart,after:()=>finish(end,dive));
        r.Bench("DiveAttack.onOwnerLand",()=>impact(dive,2),()=>hit(impact,dive,2),CatalogueCue.Dive,PrepareDive);
        r.Bench("DiveAttack.onCancel",()=>abort(dive),()=>cancel(abort,dive),0,PrepareDive);
        r.Bench("DiveAttack.onEnd",()=>end(dive),()=>finish(end,dive),0,PrepareDive);
        r.Bench("Hero.playClimbSfx",()=>hand(hero),()=>climb(hand,hero),CatalogueCue.Climb);
        r.Bench("Hero.stopClimbing",()=>release(hero),()=>leave(release,hero),0);
        r.Bench("Hero.playClimbSfx.sound",()=>soundHand(hero),()=>climb(soundHand,hero),0,pending:true);
        r.Bench("Hero.breakBreakableGround",()=>smash(hero,1,1),()=>floor(smash,hero,1,1),CatalogueCue.BreakFloor);
        r.Bench("BreakableGround.onDie",()=>destroy(tile),()=>die(destroy,tile),0);
        r.Bench("VineLadder.onActivate",()=>unlock(vine,hero,false),()=>use(unlock,vine,hero,false),CatalogueCue.Vine,ResetVine);
        r.Bench("VineLadder.activate",()=>raise(vine),()=>grow(raise,vine),0,ResetVine);
        r.Bench("Hero.onLand.dive",()=>landed(hero,2),()=>land(slam,hero,2),CatalogueCue.Dive,PrepareDive);
        Hook_Hero.orig_playStepSound splash=_=>Sfx(water);
        r.Bench("Hero.playStepSound.water",()=>splash(hero),()=>step(splash,hero),0,pending:true);
        r.Measure("traversal");
    }
}
