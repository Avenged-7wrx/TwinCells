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
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using dc.en.mob;
using Mob = dc.en.Mob;
using Hook_Mob = dc.en.Hook_Mob;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Ev = dc.level._LevelAudio.Event;
using King = dc.en.mob.boss.KingsHand;
using KingHook = dc.en.mob.boss.Hook_KingsHand;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    internal static void Warnings(Sc sc)
    {
        sc.Install(18,27);
        using(var off=new ReceiptRig(sc,true,false))
            sc.True(!OwnerHandlers.ContainsKey(typeof(Hook_OldMobSkill.hook_prepare)) &&
                !OwnerHandlers.ContainsKey(typeof(Hook_OldMobSkill.hook_prepareOnOwnerTarget)) &&
                !OwnerHandlers.ContainsKey(typeof(Hook_Mob.hook_queueAttack)),"OFF no callbacks");
        using(var motors=new ReceiptRig(sc,false,false,true))
            sc.True(!OwnerHandlers.ContainsKey(typeof(Hook_OldMobSkill.hook_prepare)),"warning HD only");
        using var r=new ReceiptRig(sc,true,false,true);
        var rig=r.Pad;var fields=r.Fields;var w=r.W;var hero=r.Hero;
        var a=Proxy<Archer>();var b=Proxy<Runner>();var z=Proxy<Zombie>();
        var shot=Proxy<OldMobSkill>();var slash=Proxy<OldMobSkill>();var aoe=Proxy<OldMobSkill>();
        var prepare=rig.Handler<Hook_OldMobSkill.hook_prepare>();
        var aim=rig.Handler<Hook_OldMobSkill.hook_prepareOnOwnerTarget>();
        var queue=rig.Handler<Hook_Mob.hook_queueAttack>();
        var replay=AccessTools.Field(typeof(MobsSynchronization),"clientNetworkAttackReplayDepth");
        var queued=AccessTools.Field(typeof(MobsSynchronization),"clientNetworkQueuedAttackDepth");
        foreach(var (mob,skill,id,x) in new (Mob,OldMobSkill,string,int)[]{(a,shot,"shoot",-5),(b,slash,"cc",5),(z,aoe,"cc",3)})
        {
            fields.Attach(mob);fields.Attach(skill);
            fields.Int(mob,typeof(Entity),"cx",x);fields.Int(mob,typeof(Entity),"cy",0);
            fields.DoubleField(mob,typeof(Entity),"xr",.5);fields.DoubleField(mob,typeof(Entity),"yr",1);
            fields.Int(mob,typeof(Entity),"isOnScreen",1);
            fields.DoubleField(skill,typeof(OldSkill),"chargeF",6);fields.DoubleField(skill,typeof(OldSkill),"chargeMaxF",6);
            w.Value<Entity>(mob,typeof(Mob),"aTarget",hero);w.Value<Entity>(skill,typeof(OldSkill),"owner",mob);
            w.Value(skill,typeof(OldSkill),"id",fields.Name(id));
        }
        var shotId=shot.id;
        var setId=w.Writer(shot,typeof(OldSkill),"id",shotId);
        var unknown=fields.Name("other");
        var target=w.Writer<Entity>(a,typeof(Mob),"aTarget",hero);
        var charge=fields.DoubleField(shot,typeof(OldSkill),"chargeF",6);
        var cap=fields.DoubleField(shot,typeof(OldSkill),"chargeMaxF",6);
        void Gone(bool yes)=>ProxyWorld.s_gone=yes?a:null;
        Hook_OldMobSkill.orig_prepare begin=static (_,_)=>true;
        Hook_OldMobSkill.orig_prepareOnOwnerTarget directed=(sk,_,_)=>prepare(begin,sk,null);
        Hook_Mob.orig_queueAttack enqueued=static (_,_,_,_)=>{};
        void Fire()=>prepare(begin,shot,null);
        void Swing()=>aim(directed,slash,true,null);
        void Silent(string text)=>r.Expect(0,text);
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);rig.Feedback.ResetWarnings();r.Advance();
            Fire();r.Expect(CatalogueCue.Warning,"archer left",gain:.25f,pan:-.5f);
            r.Advance(35);Fire();Silent("duplicate");
            r.Advance(315);target(r.Other);Fire();Silent("partner");target(hero);
            r.Advance(350);Swing();r.Expect(CatalogueCue.Warning,"directed melee right",gain:.25f,pan:.5f);
            r.Advance();prepare(begin,slash,null);aim(directed,aoe,true,null);Silent("no proof of aim");
            prepare((_,_)=>{target(r.Other);return true;},shot,null);target(hero);Silent("retarget");
            prepare((_,_)=>false,shot,null);Silent("rejected");
            setId(unknown);Fire();Silent("changed id on an existing binding");setId(shotId);
            prepare(begin,slash,null);Silent("cached melee still requires directed prepare");
            charge(0);Fire();charge(6);cap(0);Fire();cap(6);Silent("zero delay");
            prepare((_,_)=>{Gone(true);return true;},shot,null);sc.True(a.destroyed,"source destroyed");Gone(false);Silent("disposed");
            replay.SetValue(null,1);try{Fire();Swing();}finally{replay.SetValue(null,0);}Silent("immediate replay");
            queued.SetValue(null,1);try{queue(enqueued,a,shot,true,null);}finally{queued.SetValue(null,0);}
            r.Advance();Fire();Silent("delayed replay");
            r.Reject(Fire,"windup",true,warning:true);
            // Motor selection can still be acknowledged while the HD window is out of focus.
            // Start the three-per-second check only once the same session is ready again.
            rig.FrameUntil(()=>rig.Output.ActionSession(CatalogueCue.Warning)==r.Owner &&
                r.Owner.Route==MotionRoute.Hd,role+" restore HD warning focus");
            r.Advance();Fire();r.Expect(CatalogueCue.Warning,"first warning",gain:.25f,pan:-.5f);
            r.Advance(100);Swing();r.Expect(CatalogueCue.Warning,"second warning",gain:.25f,pan:.5f);
            r.Advance(300);Fire();r.Expect(CatalogueCue.Warning,"third warning",gain:.25f,pan:-.5f);
            r.Advance(100);Swing();Silent("fourth suppressed");
        }
        var mixer=new MotionMixer();mixer.Generation(1);
        var ping=new MotionEvent(default,1,1,1,null,HdCue.Catalogue,Action:CatalogueCue.Warning);
        var hit=new MotionEvent(default,1,1,1,null,HdCue.Hit,Pulse:new(40000,40000,75));
        sc.True(mixer.Start(hit,100) && !mixer.Start(ping,100),"hit precedence");
        var other=new MotionMixer();other.Generation(1);
        sc.True(other.Start(ping,100) && other.Start(hit,100),"hit replaces warning");
        var baseline=new float[1920];var actual=new float[1920];
        mixer.Fill(baseline,false);other.Fill(actual,false);
        sc.True(actual.AsSpan().SequenceEqual(baseline),"same samples in either order");
        r.Bench("Mob.queueAttack.warning",()=>enqueued(a,shot,true,null),()=>queue(enqueued,a,shot,true,null),0);
        r.Bench("OldMobSkill.prepare",()=>begin(shot,null),Fire,CatalogueCue.Warning);
        r.Bench("OldMobSkill.prepareOnOwnerTarget",()=>directed(slash,true,null),Swing,CatalogueCue.Warning,
            ()=>{});
        // Also measure the empty-cache path. Restore the Runner binding
        // afterwards so both hot and cold paths are sampled independently.
        void RestoreMelee()
        {
            if (rig.Feedback.Aim(slash,true) != b) throw new InvalidOperationException("melee setup");
        }
        r.Bench("OldMobSkill.prepare.first",()=>begin(shot,null),Fire,CatalogueCue.Warning,
            rig.Feedback.ResetWarnings,RestoreMelee);
        r.Measure("windup");
    }
}
