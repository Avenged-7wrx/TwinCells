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
using TwinCells.Pairs;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Ev = dc.level._LevelAudio.Event;
using King = dc.en.mob.boss.KingsHand;
using KingHook = dc.en.mob.boss.Hook_KingsHand;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    internal static void CounterCues(Sc sc)
    {
        sc.Install(18,27);
        CounterRoute(sc,false,false);
        CounterRoute(sc,true,false);
        CounterRoute(sc,true,true);
    }

    private static void CounterRoute(Sc sc,bool hd,bool clips)
    {
        using var r=new ReceiptRig(sc,hd,clips);
        var rig=r.Pad;var fields=r.Fields;var w=r.W;
        var hero=r.Hero;var other=r.Other;
        var shield=Proxy<BaseShield>();var attack=Proxy<AttackData>();var king=Proxy<King>();var skill=Proxy<WeaponSkill>();
        var init=rig.Handler<Hook_AttackData.hook_init>();var parry=rig.Handler<Hook_Hero.hook_onPerfectParry>();
        var counter=rig.Handler<Hook_BaseShield.hook_onShieldCounterSuccessful>();
        var stomp=rig.Handler<KingHook.hook_stompHit>();
        fields.Attach(attack);fields.Attach(shield);
        fields.Int(hero,typeof(Entity),"cx",8);fields.Int(hero,typeof(Entity),"cy",10);
        fields.DoubleField(hero,typeof(Entity),"xr",.5);var feet=fields.DoubleField(hero,typeof(Entity),"yr",1);
        var falling=fields.DoubleField(hero,typeof(Entity),"dy",0);fields.DoubleField(hero,typeof(Entity),"bdy",0);
        var visible=fields.IntegerField(king,typeof(Entity),"isOnScreen",1);
        fields.Int(shield,typeof(Weapon),"disableSounds",0);fields.Int(shield,typeof(Weapon),"customSoundManagement",0);
        w.Value(hero,typeof(Hero),"lastParryShield",shield);
        w.Value(shield,typeof(Weapon),"get_curSkill",skill,true);
        w.Value<Sound?>(skill,typeof(OldSkill),"sfxHit",null);
        object damage=new();
        Hook_AttackData.orig_init recycle=static (a,_,_)=>a;
        Hook_Hero.orig_onPerfectParry perfect=static (_,_)=>{};
        Hook_BaseShield.orig_onShieldCounterSuccessful block=static (_,_,_)=>{};
        KingHook.orig_stompHit contact=static (_,_,_,_)=>{};
        void Reset(){init(recycle,attack,king,damage);s_weaponOwner=hero;}
        void New(){Reset();r.Advance();}
        void Strike()=>stomp(contact,king,null!,8.5,10);
        void Silent(string label)=>r.Expect(0,label);
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);
            New();parry(perfect,hero,attack);r.Expect(CatalogueCue.Parry,role+" parry");
            New();counter(block,shield,attack,true);r.Expect(CatalogueCue.Parry,role+" full block");
            New();Strike();r.Expect(CatalogueCue.Stomp,role+" ground");
            if(!hd)continue;
            New();parry((h,a)=>counter(block,shield,a,true),hero,attack);r.Expect(CatalogueCue.Parry,"paired contact");
            r.Advance();counter(block,shield,attack,true);Silent("same attack");
            New();counter(block,shield,attack,false);Silent("partial block");
            New();s_weaponOwner=other;counter(block,shield,attack,true);parry(perfect,other,attack);Silent("partner");
            New();parry(perfect,hero,attack);r.Expect(CatalogueCue.Parry,"fresh pooled attack");
            Reset();r.Advance(74);parry(perfect,hero,attack);Silent("parry cooldown");
            Reset();r.Advance(1);parry(perfect,hero,attack);r.Expect(CatalogueCue.Parry,"75 ms");
            New();stomp(contact,king,null!,-1,10);stomp(contact,king,null!,10.5,10);stomp(contact,king,null!,8.5,11);
            feet(.6);Strike();feet(1);falling(.1);Strike();falling(0);visible(0);Strike();visible(1);
            Silent("sentinel, distance, ledge, airborne or offscreen");
            New();stomp(contact,king,null!,7.5,10);stomp(contact,king,null!,9.5,10);
            r.Expect(CatalogueCue.Stomp,"paired fronts",gain:.5f,pan:-.1f);
            r.Advance(179);Strike();Silent("paired cooldown");r.Advance(1);Strike();r.Expect(CatalogueCue.Stomp,"180 ms");
            r.Reject(()=>{Reset();parry(perfect,hero,attack);Strike();},"combat",true);
        }
        if(!clips)return;
        var (clang,pc)=r.Upload("weapon","weapon_shield_block.wav",121);
        var (quake,qc)=r.Upload("enm","stomp_char2.wav",122);
        w.Value(skill,typeof(OldSkill),"sfxHit",clang);
        var at=rig.Handler<Hook_LevelAudio.hook_playEventAt>();
        Hook_LevelAudio.orig_playEventAt queue=(_,_,_,_,_,_,_)=>r.Ev;
        KingHook.orig_stompHit sound=(_,_,x,y)=>at(queue,r.Audio,quake,x*24,y*24,null,null,null!);
        void Shock()=>stomp(sound,king,null!,8.5,10);
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);
            New();parry(perfect,hero,attack);r.Expect(CatalogueCue.Parry,role+" shield",pc);
            New();Shock();Silent("stomp waits for channel");r.Batch(quake);r.Expect(CatalogueCue.Stomp,role+" shock",qc);
            New();Shock();r.Batch(quake,false);Silent("no channel");
            New();Shock();r.Owner.Reset();r.Batch(quake);Silent("revoked");
            New();parry(perfect,hero,attack);r.Render(CatalogueCue.Parry,pc);
            New();Shock();r.Batch(quake);r.Render(CatalogueCue.Stomp,qc);
        }
        r.Bench("AttackData.init",()=>recycle(attack,king,damage),()=>init(recycle,attack,king,damage),0);
        r.Bench("Hero.onPerfectParry",()=>perfect(hero,attack),()=>parry(perfect,hero,attack),CatalogueCue.Parry,Reset,clip:pc);
        r.Bench("Hero.onPerfectParry.partner",()=>perfect(other,attack),()=>parry(perfect,other,attack),0,Reset);
        r.Bench("BaseShield.onShieldCounterSuccessful",()=>block(shield,attack,true),()=>counter(block,shield,attack,true),CatalogueCue.Parry,Reset,clip:pc);
        r.Bench("KingsHand.stompHit",()=>contact(king,null!,8.5,10),Strike,CatalogueCue.Stomp);
        r.Bench("KingsHand.stompHit.far",()=>contact(king,null!,20,10),()=>stomp(contact,king,null!,20,10),0);
        r.Bench("KingsHand.stompHit.audio",()=>sound(king,null!,8.5,10),Shock,0,()=>rig.Feedback.EndSoundBatch(),pending:true);
        r.Measure("counter");
    }
}
