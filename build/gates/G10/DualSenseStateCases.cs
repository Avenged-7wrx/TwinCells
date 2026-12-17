// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using dc;
using dc.cine;
using dc.en;
using Mob=dc.en.Mob;
using Hook_Mob=dc.en.Hook_Mob;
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
    internal static void States(Sc sc)
    {
        sc.Install(18,27);
        try { StateRoute(sc,false,false);StateRoute(sc,true,false);StateRoute(sc,true,true); }
        finally { s_cooling=false; }
    }

    private static void StateRoute(Sc sc,bool hd,bool clips)
    {
        using var r=new ReceiptRig(sc,hd,clips);
        var rig=r.Pad;var fields=r.Fields;var w=r.W;
        var hero=r.Hero;var other=r.Other;var f=rig.Feedback;
        var mob=Proxy<Mob>();var atk=Proxy<AttackData>();fields.Attach(atk);
        var curse=fields.IntegerField(hero,typeof(Hero),"curseCounter",0);
        fields.Int(other,typeof(Hero),"curseCounter",0);
        var poison=Proxy<DamageType.Poison>();var power=Proxy<DamageType.Electricity>();
        w.Value<DamageType>(atk,typeof(AttackData),"dmgType",poison);
        w.Value<Entity?>(atk,typeof(AttackData),"carrier",null);
        w.Value(atk,typeof(AttackData),"hasTag",true,true);
        void Stack(int n)=>w.Value(hero,typeof(Entity),"countAffect",n,true);
        Stack(0);
        var affect=rig.Handler<Hook_Hero.hook_onAffectChange>();
        var hurt=rig.Handler<Hook_Hero.hook_applyAttackResult>();
        var dot=rig.Handler<Hook__AttackUtils.hook_createFromDot>();
        Hook__AttackUtils.orig_createFromDot create=(_,_,_)=>atk;
        object raw=new();
        var hex=rig.Handler<Hook_Hero.hook_curse>();var reduce=rig.Handler<Hook_Hero.hook_reduceCurse>();
        var end=rig.Handler<Hook_Hero.hook_endCurse>();var death=rig.Handler<Hook_Mob.hook_onDie>();
        var ready=rig.Handler<dc.ui.hud.Hook_Skill.hook_onCooldownReady>();
        var icon=Proxy<dc.ui.hud.Skill>();var second=Proxy<dc.ui.hud.Skill>();
        Hook_Hero.orig_onAffectChange change=static (_,_,_)=>{};
        Hook_Hero.orig_applyAttackResult tick=static (_,_)=>s_life--;
        Hook_Hero.orig_curse add=(_,_,_,_,_)=>curse(3);
        Hook_Hero.orig_endCurse clear=_=>curse(0);
        Hook_Hero.orig_reduceCurse spend=(h,n)=>{int left=h.curseCounter-n;curse(left);if(left<=0)end(clear,h);};
        Hook_Mob.orig_onDie killed=_=>reduce(spend,hero,2);
        dc.ui.hud.Hook_Skill.orig_onCooldownReady flash=static _=>{};
        var active=(int[])AccessTools.Field(typeof(MotionSession),"_activeEpisodes").GetValue(r.Owner)!;
        var hits=(MotionRing)AccessTools.Field(typeof(MotionSession),"_combat").GetValue(r.Owner)!;
        void Status(int x,bool on)=>affect(change,hero,x,on);
        void Off()=>Status(88,false);
        void Begin()=>hex(add,hero,3,null!,HaxeProxy.Runtime.Ref<bool>.Null,HaxeProxy.Runtime.Ref<bool>.Null);
        void Poison(){s_life=98;dot(create,hero,raw,poison);hurt(tick,hero,atk);}
        void Empty(string text)=>r.Expect(0,text);
        void Mount(bool swap=false)
        {
            rig.World.Equip(f);
            var cache=(TriggerBindingCache)AccessTools.Field(typeof(DualSenseFeedback),"_bindings").GetValue(f)!;
            cache.Invalidate();cache.Refresh([new PadBinding(5,swap?7:6,-1,-1),new PadBinding(4,swap?6:7,-1,-1)]);
            foreach(var (name,slot,hud) in new[]{(swap?"_right":"_left",5,icon),(swap?"_left":"_right",4,second)})
            {
                var member=AccessTools.Field(typeof(DualSenseFeedback),name);
                var item=Proxy<InventItem>();fields.Attach(item);
                member.SetValue(f,Activator.CreateInstance(member.FieldType,slot,slot,Proxy<OldSkill>(),item,false,false));
                w.Value(hud,typeof(dc.ui.hud.Skill),"getItem",item,true);
            }
            s_cooling=false;rig.Poll();
        }
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);r.Advance();
            Status(90,true);
            if(!hd)
            {
                Status(88,true);Status(23,true);Status(23,false);Off();
                Poison();r.Expect(CatalogueCue.Poison,"tick");
                Begin();death(killed,mob);r.Expect(CatalogueCue.CurseKill,"kill");
                death(_=>reduce(spend,hero,1),mob);r.Expect(CatalogueCue.CurseEnd,"last");
                continue;
            }
            Status(88,true);r.Expect(CatalogueCue.Fire,"fire");
            int episode=active[(int)CatalogueCue.Fire];
            r.Advance(80);Status(88,true);Stack(1);r.Advance(70);Off();Empty("stack");
            sc.True(episode!=0 && active[(int)CatalogueCue.Fire]==episode,"partial removal");
            Stack(0);r.Advance(80);Off();sc.Equal(0,active[(int)CatalogueCue.Fire],"last stack");
            r.Advance(15);Status(23,true);Empty("frozen");r.Advance(355);Status(23,false);
            r.Expect(CatalogueCue.Thaw,"thaw");Status(23,false);Empty("duplicate");
            r.Advance(80);dot(create,hero,raw,poison);hurt((_,_)=>{},hero,atk);Empty("no loss");
            r.Advance(80);Poison();r.Expect(CatalogueCue.Poison,"tick one");
            r.Advance(10);Poison();Empty("same tick");
            r.Advance(155);Poison();r.Expect(CatalogueCue.Poison,"tick two");
            r.Advance(125);Status(90,false);
            w.Value<DamageType>(atk,typeof(AttackData),"dmgType",power);
            hurt((h,a)=>{Status(91,true);Status(93,true);tick(h,a);},hero,atk);
            r.Expect(CatalogueCue.Shock,"paired electric edge");
            r.Advance(250);dot(create,hero,raw,power);hurt(tick,hero,atk);Empty("no needle for dot");
            sc.True(!hits.Take(out _),"no second damage transient");
            Status(91,false);Status(93,false);
            w.Value<DamageType>(atk,typeof(AttackData),"dmgType",poison);
            r.Advance();Begin();r.Expect(CatalogueCue.Curse,"heartbeat armed");
            r.Advance(3100);death(killed,mob);r.Expect(CatalogueCue.CurseKill,"two credits in one death");
            r.Advance(300);death(_=>reduce(spend,hero,1),mob);r.Expect(CatalogueCue.CurseEnd,"one nested final");
            sc.Equal(0,active[(int)CatalogueCue.Curse],"heart stopped");
            r.Advance();curse(3);reduce(spend,hero,2);Empty("nonkill");end(clear,hero);
            affect(change,other,88,true);Empty("partner");
            InteractionSync.InRemoteHapticAction=true;
            try{Status(88,true);Status(23,true);}finally{InteractionSync.InRemoteHapticAction=false;}
            Status(23,false);Empty("replay");
            r.Configure(r.Settings with {States=false});Status(88,true);r.Configure(r.Settings);Empty("disabled");
            Status(23,true);r.Owner.Reset();Status(23,false);Empty("no stale thaw");
            var sample=AccessTools.Method(typeof(DualSenseFeedback),"ReadyEdge")
                .CreateDelegate<Action<TriggerBindings,SkillSlot,SkillSlot>>(f);
            foreach(bool swap in new[]{false,true})
            {
                r.Advance();Mount(swap);ready(flash,icon);rig.Poll();Empty("mount");
                s_cooling=true;rig.Poll();r.Advance(300);ready(flash,icon);Empty("HUD only");
                r.Advance(10);s_cooling=false;rig.Poll();
                r.Expect(CatalogueCue.Ready,"actual bind",pan:swap?1:-1);
                r.Advance(200);ready(flash,icon);rig.Poll();Empty("duplicate ready");
                s_cooling=true;rig.Poll();ready(flash,icon);ready(flash,second);s_cooling=false;rig.Poll();
                r.Expect(CatalogueCue.Ready,"both");
                var keys=swap ? new TriggerBindings(4,5):new TriggerBindings(5,4);
                SkillSlot a=new(keys.Left!.Value,true,true,false),b=new(keys.Right!.Value,true,true,false);
                r.Advance();sample(keys,a,b);ready(flash,icon);ready(flash,second);
                sample(keys,a with{Usable=false},b with{Usable=false});
                sample(keys,a with{Ready=true},b with{Ready=true});
                Empty("control lock or insufficient hearts cannot defer a click");
                r.Advance();sample(keys,a,b);ready(flash,icon);sample(new(5,5),a,b);
                Empty("ambiguous binding");
                r.Advance();sample(keys,a,b);ready(flash,icon);r.Owner.Reset();
                sample(keys,a with{Ready=true},b with{Ready=true});Empty("restored selection");
            }
        }
        if(!clips)return;
        void ResetCurse(){end(clear,hero);curse(0);}
        void Kill(){curse(3);f.DeathScope=true;}
        void ResetPoison(){s_life=98;Status(90,true);dot(create,hero,raw,poison);}
        r.Bench("Hero.onAffectChange",()=>change(hero,88,true),()=>Status(88,true),CatalogueCue.Fire,Off,Off);
        r.Bench("Hero.onAffectChange.stack",()=>change(hero,88,false),Off,0,()=>Stack(1),()=>Stack(0));
        r.Bench("Hero.onAffectChange.other",()=>change(other,23,true),()=>affect(change,other,23,true),0);
        r.Bench("AttackUtils.createFromDot",()=>create(hero,raw,poison),()=>dot(create,hero,raw,poison),0,()=>Status(90,true));
        r.Bench("AttackUtils.createFromDot.mob",()=>create(mob,raw,poison),()=>dot(create,mob,raw,poison),0);
        r.Bench("Hero.applyAttackResult.poison",()=>tick(hero,atk),()=>hurt(tick,hero,atk),CatalogueCue.Poison,ResetPoison);
        r.Bench("Hero.curse",()=>add(hero,3,null!,HaxeProxy.Runtime.Ref<bool>.Null,HaxeProxy.Runtime.Ref<bool>.Null),Begin,CatalogueCue.Curse,ResetCurse);
        r.Bench("Hero.reduceCurse",()=>spend(hero,2),()=>reduce(spend,hero,2),CatalogueCue.CurseKill,Kill);
        r.Bench("Hero.endCurse",()=>clear(hero),()=>end(clear,hero),0);
        r.Bench("Mob.onDie",()=>killed(mob),()=>death(killed,mob),CatalogueCue.CurseKill,()=>{curse(3);f.DeathScope=false;});
        r.Bench("Skill.onCooldownReady",()=>flash(icon),()=>ready(flash,icon),0);
        var edge=AccessTools.Method(typeof(DualSenseFeedback),"ReadyEdge")
            .CreateDelegate<Action<TriggerBindings,SkillSlot,SkillSlot>>(f);
        var bind=new TriggerBindings(4,5);
        SkillSlot cooled=new(5,true,true,true), cooling=cooled with{Ready=false};
        r.Bench("Skill.ready.edge",static ()=>{},()=>edge(bind,default,cooled),CatalogueCue.Ready,
            ()=>{edge(bind,default,cooling);ready(flash,icon);});
        r.Measure("states");
    }
}
