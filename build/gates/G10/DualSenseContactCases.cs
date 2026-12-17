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
    internal static void Contacts(Sc sc)
    {
        sc.Install(18,27);
        try { ContactRoute(sc,false,false);ContactRoute(sc,true,false);ContactRoute(sc,true,true); }
        finally { ProxyWorld.Result(null,1); }
    }

    private static void ContactRoute(Sc sc,bool hd,bool clips)
    {
        using var r=new ReceiptRig(sc,hd,clips);
        var rig=r.Pad;var fields=r.Fields;var w=r.W;
        var hero=r.Hero;var other=r.Other;
        var shield=Proxy<BaseShield>();var skill=Proxy<WeaponSkill>();
        var attack=Proxy<AttackData>();var king=Proxy<King>();
        var back=Proxy<dc.en.mob.BackShield>();var earth=Proxy<dc.en.mob.Earthquaker>();
        var elite=Proxy<dc.en.Mob>();var normal=Proxy<dc.en.Mob>();
        var blocked=Proxy<HitResult.Block>();var partial=Proxy<HitResult.Partial>();
        var miss=Proxy<HitResult.Miss>();var ordinary=Proxy<HitResult.Normal>();
        var init=rig.Handler<Hook_AttackData.hook_init>();var parry=rig.Handler<Hook_Hero.hook_onPerfectParry>();
        var receive=rig.Handler<Hook_BaseShield.hook_onOwnerAttackResultReceived>();
        var absorb=rig.Handler<Hook_BaseShield.hook_onShieldBlock>();
        var rear=rig.Handler<dc.en.mob.Hook_BackShield.hook_applyAttackResult>();
        var front=rig.Handler<dc.en.mob.Hook_Earthquaker.hook_applyAttackResult>();
        var strike=rig.Handler<dc.en.Hook_Mob.hook_applyAttackResult>();
        var die=rig.Handler<dc.en.Hook_Mob.hook_onDie>();
        var notice=rig.Handler<Hook_Hero.hook_onMobDeath>();
        fields.Attach(attack);fields.Attach(shield);fields.Attach(s_weapon!);
        foreach(var m in new dc.en.Mob[]{back,earth,elite,king,normal})
        {
            fields.Attach(m);
            fields.Int(m,typeof(Entity),"cx",0);fields.DoubleField(m,typeof(Entity),"xr",.5);
            fields.Int(m,typeof(dc.en.Mob),"elite",m==elite?1:0);
            w.Value(m,typeof(Entity),"isOpponent",true,true);
            w.Value(m,typeof(Entity),"lastAtkData",attack);
        }
        var cycle=fields.IntegerField(shield,typeof(Weapon),"_cycle",0);
        var mute=fields.IntegerField(shield,typeof(Weapon),"disableSounds",0);
        fields.Int(shield,typeof(Weapon),"customSoundManagement",0);
        w.Value(hero,typeof(Hero),"lastParryShield",shield);
        w.Value(shield,typeof(Weapon),"get_curSkill",skill,true);
        w.Value<Sound?>(skill,typeof(OldSkill),"sfxHit",null);
        w.Value<Entity?>(attack,typeof(AttackData),"carrier",null);
        object damage=new();
        Hook_AttackData.orig_init recycle=static (a,_,_)=>a;
        Hook_Hero.orig_onPerfectParry perfect=static (_,_)=>{};
        Hook_BaseShield.orig_onShieldBlock blow=static (_,_,_)=>{};
        Hook_BaseShield.orig_onOwnerAttackResultReceived crack=(s,a)=>absorb(blow,s,a,false);
        dc.en.mob.Hook_BackShield.orig_applyAttackResult bounce=static (_,_)=>{};
        dc.en.mob.Hook_Earthquaker.orig_applyAttackResult solid=static (_,_)=>{};
        Hook_Hero.orig_onMobDeath confirm=static (_,_)=>{};
        dc.en.Hook_Mob.orig_onDie dead=m=>notice(confirm,hero,m);
        dc.en.Hook_Mob.orig_applyAttackResult lethal=(m,_)=>die(dead,m);
        dc.en.Hook_Mob.orig_applyAttackResult saved=static (_,_)=>{};
        void Reset()
        {
            init(recycle,attack,hero,damage);s_weaponOwner=hero;
            ProxyWorld.Result(blocked,0);ProxyWorld.MobLife=0;
        }
        void Next(){r.Advance();Reset();}
        void Guard(){Reset();ProxyWorld.Result(partial,0);}
        void Death(){Reset();ProxyWorld.Result(ordinary,3);}
        void Back()=>rear(bounce,back,attack);
        void Front()=>front(solid,earth,attack);
        void Own()=>receive(crack,shield,attack);
        void Silent(string text)=>r.Expect(0,text);
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);Next();Back();r.Expect(CatalogueCue.EnemyBlock,role+" rear");
            r.Advance(125);Reset();Front();r.Expect(CatalogueCue.EnemyBlock,role+" front");
            r.Advance(115);Guard();Own();r.Expect(CatalogueCue.Shield,role+" partial");
            if(!hd)continue;
            r.Advance(135);Reset();parry(perfect,hero,attack);Own();r.Expect(CatalogueCue.Parry,"perfect");
            Next();ProxyWorld.Result(miss,0);Back();Front();Silent("miss");
            Next();s_weaponOwner=other;Back();Front();Silent("partner");
            Next();Guard();absorb(blow,shield,attack,false);Silent("no receiver");
            Next();Guard();ProxyWorld.Result(partial,2);Own();Silent("residual damage keeps 24");
            Next();Front();r.Expect(CatalogueCue.EnemyBlock,"first");
            r.Advance();Front();Silent("repeat");
            Next();Death();strike(lethal,normal,attack);Silent("ordinary");
            Next();Death();s_weaponOwner=other;strike(lethal,elite,attack);Silent("other killer");
            Next();Death();strike(saved,elite,attack);die(dead,elite);Silent("prevented");
            Next();Death();strike(lethal,elite,attack);r.Expect(CatalogueCue.Elite,"elite finish");
            r.Advance();die(dead,elite);Silent("repeat death");
            king=Proxy<King>();fields.Attach(king);
            fields.Int(king,typeof(Entity),"cx",0);fields.DoubleField(king,typeof(Entity),"xr",.5);
            w.Value(king,typeof(Entity),"lastAtkData",attack);
            Next();Death();strike(lethal,king,attack);r.Expect(CatalogueCue.BossFinish,"boss finish");
            Next();Death();strike(lethal,king,attack);Silent("duplicate boss");
            Next();r.Reject(()=>{Reset();Back();Guard();Own();Death();strike(lethal,elite,attack);},"guard and death",true);
        }
        if(!clips)return;
        var at=rig.Handler<Hook_LevelAudio.hook_playEventAt>();
        var (sound,clip)=r.Upload("weapon","weapon_shield_block.wav",151);
        w.Value(skill,typeof(OldSkill),"sfxHit",sound);
        Hook_LevelAudio.orig_playEventAt queue=(_,_,_,_,_,_,_)=>r.Ev;
        dc.en.mob.Hook_BackShield.orig_applyAttackResult metallic=(_,_)=>at(queue,r.Audio,sound,12,24,null,null,null!);
        Next();rear(metallic,back,attack);Silent("wait for sound");r.Batch(sound);
        r.Expect(CatalogueCue.EnemyBlock,"enemy material",clip);
        Next();rear(metallic,back,attack);r.Batch(sound,false);Silent("channel refused");
        Next();Guard();Own();r.Expect(CatalogueCue.Shield,"shield hit",clip);
        var (sound2,clip2)=r.Upload("weapon","weapon_shield_block3.wav",152);
        w.Value(skill,typeof(OldSkill),"sfxHit",sound2);cycle(1);
        Next();Guard();Own();r.Expect(CatalogueCue.Shield,"new phase changes the material",clip2);
        w.Value(skill,typeof(OldSkill),"sfxHit",sound);
        var empty=HaxeProxy.Runtime.Ref<bool>.Null;
        rig.Handler<Hook_Hero.hook_onEquipedItemsChange>()(static (_,_,_,_)=>{},hero,empty,empty,empty);
        Next();Guard();Own();r.Expect(CatalogueCue.Shield,"equipment invalidates same-phase material",clip);
        mute(1);
        Next();Guard();Own();r.Expect(CatalogueCue.Shield,"muted shield does not use a cached sound");
        mute(0);
        r.Bench("BackShield.applyAttackResult",()=>bounce(back,attack),Back,CatalogueCue.EnemyBlock,Reset);
        r.Bench("Earthquaker.applyAttackResult",()=>solid(earth,attack),Front,CatalogueCue.EnemyBlock,Reset);
        r.Bench("BackShield.applyAttackResult.sound",()=>metallic(back,attack),()=>rear(metallic,back,attack),0,Reset,pending:true);
        r.Bench("BaseShield.onOwnerAttackResultReceived",()=>crack(shield,attack),Own,CatalogueCue.Shield,Guard,clip:clip);
        r.Bench("BaseShield.onShieldBlock",()=>blow(shield,attack,false),()=>absorb(blow,shield,attack,false),0,Guard);
        r.Bench("Mob.applyAttackResult",()=>saved(elite,attack),()=>strike(saved,elite,attack),0,Death);
        r.Bench("Mob.applyAttackResult.ordinary",()=>saved(normal,attack),()=>strike(saved,normal,attack),0,Death);
        r.Bench("Hero.onMobDeath",()=>confirm(hero,elite),()=>notice(confirm,hero,elite),0);
        r.Measure("contacts");
    }
}
