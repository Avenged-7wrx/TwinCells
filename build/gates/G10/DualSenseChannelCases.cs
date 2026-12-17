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
    internal static void Channels(Sc sc)
    {
        sc.Install(18,27);
        ChannelRoute(sc,false,false);
        ChannelRoute(sc,true,false);
        ChannelRoute(sc,true,true);
    }

    private static void ChannelRoute(Sc sc,bool hd,bool clips)
    {
        using var r=new ReceiptRig(sc,hd,clips);
        var rig=r.Pad;var fields=r.Fields;var w=r.W;
        var hero=r.Hero;var other=r.Other;
        var flame=Proxy<FlameThrower>();var lightning=Proxy<Lightning>();var whip=Proxy<LightningWhip>();
        var chain=Proxy<WiggleWhip>();var shield=Proxy<dc.tool.weap.sh.ThunderShield>();
        var club=Proxy<Club>();var katana=Proxy<Katana>();var hammer=Proxy<BehemothHammer>();var bow=Proxy<BaseBow>();
        fields.DoubleField(hero,typeof(Entity),"dy",0);fields.DoubleField(hero,typeof(Entity),"bdy",0);
        WeaponSkill Equip(Weapon weapon,int stage=0)
        {
            var skill=Proxy<WeaponSkill>();
            fields.Attach(weapon);fields.Attach(skill);
            fields.Int(weapon,typeof(Weapon),"destroyed",0);fields.Int(weapon,typeof(Weapon),"disableSounds",0);
            fields.Int(weapon,typeof(Weapon),"customSoundManagement",0);fields.Int(weapon,typeof(Weapon),"_cycle",stage);
            fields.Int(skill,typeof(OldSkill),"hasDynamicCharge",1);
            fields.DoubleField(skill,typeof(OldSkill),"chargeF",30);
            fields.DoubleField(skill,typeof(OldSkill),"chargeMaxF",30);
            fields.DoubleField(skill,typeof(OldSkill),"chargeMul",1);
            w.Value(weapon,typeof(Weapon),"get_curSkill",skill,true);
            w.Value(skill,typeof(WeaponSkill),"weapon",weapon);
            w.Value<Sound?>(skill,typeof(OldSkill),"sfxRelease",null);
            w.Value<Sound?>(skill,typeof(OldSkill),"sfxCharge",null);
            return skill;
        }
        var a=Equip(flame);var b=Equip(lightning);var c=Equip(whip);var d=Equip(club);
        var k=Equip(katana,3);var h=Equip(hammer);var arrow=Equip(bow);
        Equip(chain);Equip(shield);
        var stage=fields.IntegerField(katana,typeof(Weapon),"_cycle",3);
        var fire=fields.IntegerField(flame,typeof(FlameThrower),"firing",0);
        var electric=fields.IntegerField(lightning,typeof(Lightning),"active",0);
        var coil=fields.IntegerField(chain,typeof(WiggleWhip),"shouldUpdateChain",0);
        var spark=fields.IntegerField(shield,typeof(dc.tool.weap.sh.ThunderShield),"isHoldingAndLightning",0);
        var warm=rig.Handler<Hook_FlameThrower.hook_tick>();
        var arc=rig.Handler<Hook_Lightning.hook_tick>();
        var chainTick=rig.Handler<Hook_WiggleWhip.hook_tick>();
        var release=rig.Handler<Hook_Weapon.hook_playReleaseSfx>();
        var releaseSkill=rig.Handler<Hook_OldSkill.hook_playReleaseSfx>();
        var hold=rig.Handler<dc.tool.weap.sh.Hook_ThunderShield.hook_onShieldHolding>();
        var unhold=rig.Handler<dc.tool.weap.sh.Hook_ThunderShield.hook_onShieldReleased>();
        var swing=rig.Handler<Hook_LightningWhip.hook_onExecute>();
        var charge=rig.Handler<Hook_OldSkill.hook_prepare>();var execute=rig.Handler<Hook_OldSkill.hook_execute>();
        var reset=rig.Handler<Hook_OldSkill.hook_resetCharge>();var dispose=rig.Handler<Hook_OldSkill.hook_onDispose>();
        var interrupt=rig.Handler<Hook_OldSkill.hook_interrupt>();var stop=rig.Handler<Hook_Weapon.hook_interrupt>();
        var sample=rig.Handler<Hook_Hero.hook_postUpdate>();
        Hook_FlameThrower.orig_tick tick=static _=>{};
        Hook_Lightning.orig_tick zap=static _=>{};
        Hook_WiggleWhip.orig_tick wiggle=static (_,_)=>{};
        Hook_Weapon.orig_playReleaseSfx play=static (_,_,_,_,_,_)=>{};
        Hook_OldSkill.orig_playReleaseSfx skillPlay=static (_,_,_,_,_,_)=>{};
        dc.tool.weap.sh.Hook_ThunderShield.orig_onShieldHolding held=static (_,_)=>{};
        dc.tool.weap.sh.Hook_ThunderShield.orig_onShieldReleased released=static _=>{};
        Hook_LightningWhip.orig_onExecute crack=static _=>true;
        Hook_OldSkill.orig_prepare press=static (_,_)=>true;
        Hook_OldSkill.orig_execute run=static (_,_)=>{};
        Hook_OldSkill.orig_interrupt abort=static _=>{};
        Hook_OldSkill.orig_resetCharge clear=static _=>{};
        Hook_OldSkill.orig_onDispose remove=static _=>{};
        Hook_Weapon.orig_interrupt swap=static _=>{};
        Hook_Hero.orig_postUpdate frame=static _=>{};
        var active=(int[])AccessTools.Field(typeof(MotionSession),"_activeEpisodes").GetValue(r.Owner)!;
        bool On(CatalogueCue cue)=>active[(int)cue]!=0;
        void Ignite()=>release(play,flame,null,null!,HaxeProxy.Runtime.Ref<bool>.Null,null,null);
        void Strike()=>releaseSkill(skillPlay,b,null,null!,HaxeProxy.Runtime.Ref<bool>.Null,HaxeProxy.Runtime.Ref<double>.Null,null);
        void Release(){fire(1);warm(tick,flame);}
        void Bolt(){electric(1);arc(zap,lightning);}
        void Off()=>rig.Feedback.StopHeld();
        void Coil()=>chainTick(wiggle,chain,.55);
        void Begin()=>charge(press,d,null);
        void End()=>interrupt(abort,d);
        void Silent(string text)=>r.Expect(0,text);
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);r.Advance();s_weaponOwner=hero;
            if(!hd)
            {
                Release();Ignite();Bolt();Strike();Begin();swing(crack,whip);
                rig.Barrier();
                sc.True(!rig.Wire.Any(w=>!w.Pulse.IsSilent) && !r.Ring.Take(out _),"held HD only");
                continue;
            }
            fire(0);warm(tick,flame);Silent("pre-release");
            r.Advance(260);fire(1);Ignite();r.Expect(CatalogueCue.Flame,"release");
            r.Advance(100);warm(tick,flame);r.Advance(100);warm(tick,flame);Silent("ticks");
            r.Advance(40);stop(swap,flame);sc.True(!On(CatalogueCue.Flame),"flame stop");
            r.Advance();Bolt();Strike();r.Expect(CatalogueCue.Arc,"lightning");
            r.Advance(200);arc(zap,lightning);Silent("arc tick");
            electric(0);r.Advance(60);sample(frame,hero);sc.True(!On(CatalogueCue.Arc),"arc off");
            r.Advance();Release();sample(frame,hero);r.Expect(CatalogueCue.Flame,"silent release");
            fire(0);r.Advance(50);sample(frame,hero);sc.True(!On(CatalogueCue.Flame),"flag cleared");
            for(int i=0;i<2;i++){r.Advance(130);swing(crack,whip);r.Expect(CatalogueCue.Whip,"swing");}
            r.Advance(130);swing(_=>false,whip);Silent("failed swing");
            r.Advance();coil(1);Coil();Coil();r.Expect(CatalogueCue.Chain,"chain");
            coil(0);r.Advance(60);sample(frame,hero);sc.True(!On(CatalogueCue.Chain),"chain off");
            spark(0);hold(held,shield,.5);Silent("low");spark(1);hold(held,shield,.75);hold(held,shield,.8);
            r.Expect(CatalogueCue.Thunder,"threshold");unhold(released,shield);sc.True(!On(CatalogueCue.Thunder),"shield released");
            r.Advance();Begin();Begin();r.Expect(CatalogueCue.Charge,"charge once");
            execute(run,d,.5);sc.True(!On(CatalogueCue.Charge),"partial");
            stage(3);r.Advance();charge(press,k,null);r.Expect(CatalogueCue.Charge,"katana");
            stop(swap,katana);sc.True(!On(CatalogueCue.Charge),"swap");
            stage(0);r.Advance();charge(press,k,null);charge(press,arrow,null);charge((_,_)=>false,d,null);
            Silent("fast, bow, rejected");
            r.Advance();charge(press,h,null);r.Expect(CatalogueCue.Charge,"hammer");
            reset(clear,h);sc.True(!On(CatalogueCue.Charge),"reset");
            r.Advance();Begin();r.Expect(CatalogueCue.Charge,"prepare");Release();Ignite();
            r.Expect(CatalogueCue.Flame,"channel replaces charge");sc.True(!On(CatalogueCue.Charge),"superseded");Off();
            r.Advance();s_weaponOwner=other;Begin();Release();Ignite();Silent("partner");s_weaponOwner=hero;
            r.Reject(()=>{Begin();Release();Ignite();swing(crack,whip);},"held",true);
        }
        if(!clips)return;
        var (fl,fc)=r.Upload("weapon","fire_spell2_loop.wav",171);
        var (lt,lc)=r.Upload("weapon","spell_thunder.wav",172);
        var (wh,wc)=r.Upload("weapon","weapon_electricwhip_release1.wav",173);
        var (ch,cc)=r.Upload("weapon","weapon_club_charge1.wav",174);
        var (th,tc)=r.Upload("weapon","weapon_electricshield_loop.wav",175);
        var playEvent=rig.Handler<Hook_LevelAudio.hook_playEvent>();
        Hook_LevelAudio.orig_playEvent queue=(_,_,_,_,_)=>r.Ev;
        dc.tool.weap.sh.Hook_ThunderShield.orig_onShieldHolding loop=(_,_)=>playEvent(queue,r.Audio,th,1,null,null!);
        w.Value(a,typeof(OldSkill),"sfxRelease",fl);w.Value(b,typeof(OldSkill),"sfxRelease",lt);
        w.Value(c,typeof(OldSkill),"sfxRelease",wh);w.Value(d,typeof(OldSkill),"sfxCharge",ch);
        r.Advance();Release();Ignite();r.Expect(CatalogueCue.Flame,"flame clip",fc);Off();
        r.Advance();Bolt();Strike();r.Expect(CatalogueCue.Arc,"arc clip",lc);Off();
        r.Advance();swing(crack,whip);r.Expect(CatalogueCue.Whip,"whip clip",wc);
        r.Advance();Begin();r.Expect(CatalogueCue.Charge,"charge clip",cc);End();
        r.Advance();spark(1);hold(loop,shield,.75);r.Expect(CatalogueCue.Thunder,"shield clip",tc);Off();
        coil(1);
        r.Bench("FlameThrower.tick",()=>tick(flame),()=>warm(tick,flame),0,Off);
        r.Bench("Lightning.tick",()=>zap(lightning),()=>arc(zap,lightning),0,Off);
        r.Bench("WiggleWhip.tick",()=>wiggle(chain,.55),Coil,CatalogueCue.Chain,Off,Off);
        r.Bench("Weapon.playReleaseSfx",()=>play(flame,null,null!,HaxeProxy.Runtime.Ref<bool>.Null,null,null),
            Ignite,CatalogueCue.Flame,Release,Off,fc);
        r.Bench("OldSkill.playReleaseSfx",()=>skillPlay(b,null,null!,HaxeProxy.Runtime.Ref<bool>.Null,HaxeProxy.Runtime.Ref<double>.Null,null),
            Strike,CatalogueCue.Arc,Bolt,Off,lc);
        r.Bench("ThunderShield.onShieldHolding",()=>loop(shield,.7),()=>hold(loop,shield,.7),CatalogueCue.Thunder,Off,Off,tc);
        r.Bench("ThunderShield.onShieldReleased",()=>released(shield),()=>unhold(released,shield),0);
        r.Bench("LightningWhip.onExecute",()=>crack(whip),()=>swing(crack,whip),CatalogueCue.Whip,clip:wc);
        r.Bench("OldSkill.prepare",()=>press(d,null),Begin,CatalogueCue.Charge,Off,Off,cc);
        r.Bench("OldSkill.prepare.bow",()=>press(arrow,null),()=>charge(press,arrow,null),0);
        r.Bench("OldSkill.execute",()=>run(d,.5),()=>execute(run,d,.5),0);
        r.Bench("OldSkill.resetCharge",()=>clear(d),()=>reset(clear,d),0);
        r.Bench("OldSkill.onDispose",()=>remove(d),()=>dispose(remove,d),0);
        r.Bench("OldSkill.interrupt",()=>abort(d),End,0);
        r.Bench("Weapon.interrupt",()=>swap(flame),()=>stop(swap,flame),0,Release);
        r.Bench("Hero.postUpdate.held",()=>frame(hero),()=>sample(frame,hero),CatalogueCue.Flame,Release,Off);
        r.Measure("channels");
    }
}
