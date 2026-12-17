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
    internal static void Intro(Sc sc)
    {
        sc.Install(18,27);
        IntroRoute(sc,false,false);
        IntroRoute(sc,true,false);
        IntroRoute(sc,true,true);
    }
    private static void IntroRoute(Sc sc,bool hd,bool clips)
    {
        using var r=new ReceiptRig(sc,hd,clips);
        var rig=r.Pad;var fields=r.Fields;var w=r.W;var hero=r.Hero;
        var body=Proxy<UsableBody>();var head=Proxy<Homunculus>();var scene=Proxy<HomunculusAnal>();
        var level=s_heroLevel!;rig.World.LoadLevel();
        fields.Attach(body);fields.Attach(head);fields.Attach(scene);
        var spawned=fields.IntegerField(scene,typeof(HomunculusAnal),"hasSpawn",0);
        w.Value(scene,typeof(HomunculusAnal),"hero",hero);
        var setup=rig.Handler<Hook_Level.hook_attachSpecialEquipments>();
        var use=rig.Handler<Hook_UsableBody.hook_onActivateHomunculus>();
        var create=rig.Handler<Hook__HomunculusAnal.hook___constructor__>();
        var tick=rig.Handler<Hook_HomunculusAnal.hook_update>();
        var spawn=rig.Handler<Hook_HomunculusAnal.hook_spawnHero>();
        var leave=rig.Handler<Hook_HomunculusAnal.hook_onDispose>();
        var queue=rig.Handler<Hook_LevelAudio.hook_playEvent>();
        Hook__HomunculusAnal.orig___constructor__ movie=(_,_,_,_,_)=>rig.World.Cinematic(scene);
        Hook_Level.orig_attachSpecialEquipments begin=(_,_,_,_)=>create(movie,scene,head,body,false,null!);
        Hook_UsableBody.orig_onActivateHomunculus enter=(_,_)=>create(movie,scene,head,body,true,null!);
        Hook_HomunculusAnal.orig_spawnHero take=_=>{spawned(1);rig.World.SetHero(hero);};
        Hook_HomunculusAnal.orig_onDispose dispose=_=>rig.World.Cinematic(null);
        Hook_LevelAudio.orig_playEvent audio=(_,_,_,_,_)=>r.Ev;
        r.Role(NetRole.None);
        (Sound,SoundClip?) Marker(string leaf,int id)=>clips?r.Upload("cine",leaf,id):(ColdMarker(r,"cine",leaf,id),null);
        var (goo,splat)=Marker("intro_slime_penetration.wav",195);
        var (life,alive)=Marker("intro_alive.wav",196);
        Hook_HomunculusAnal.orig_update drop=_=>queue(audio,r.Audio,goo,null,null,null!);
        Hook_HomunculusAnal.orig_update live=_=>queue(audio,r.Audio,life,null,null,null!);
        void Play(Sound s,Hook_HomunculusAnal.orig_update frame)
        {
            tick(frame,scene);if(clips)r.Batch(s);
        }
        void Clear(){rig.World.SetHero(null);spawned(0);rig.Feedback.EndSoundBatch();rig.Feedback.EndIntro(scene);}
        void Start(){Clear();setup(begin,level,null!,null!,null!);}
        void Close(){leave(dispose,scene);rig.World.SetHero(hero);rig.Poll();rig.Settle();rig.Poll();}
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            rig.World.SetHero(hero);rig.World.Cinematic(null);r.Role(role);r.Advance();
            setup(begin,level,null!,null!,null!);rig.Poll();Play(goo,drop);
            r.Expect(0,"loaded with live hero");rig.World.Cinematic(null);
            Start();rig.Poll();
            sc.True(rig.Output.SceneOnly && rig.Output.ActionSession(CatalogueCue.Splat)==r.Owner &&
                rig.Output.ActionSession(CatalogueCue.Parry)==null && rig.Output.Movement()==null,"startup alone");
            r.Advance(400);drop(scene);if(clips)r.Batch(goo);r.Expect(0,"same resource outside intro");
            Play(goo,drop);r.Expect(CatalogueCue.Splat,"splat",splat);
            Play(goo,drop);Play(life,live);r.Expect(0,"repeat and early alive");
            r.Advance(130);spawn(take,scene);rig.Poll();r.Advance(100);Play(life,live);
            r.Expect(CatalogueCue.Alive,"alive",alive);
            r.Advance();Play(goo,drop);Play(life,live);r.Expect(0,"one episode");Close();
            Clear();use(enter,body,head);rig.Poll();r.Advance(400);Play(goo,drop);r.Expect(CatalogueCue.Splat,"body",splat);
            spawn(take,scene);leave(dispose,scene);r.Advance(230);Play(life,live);r.Expect(0,"skip");Close();
            Start();rig.Poll();r.Advance(400);r.Configure(r.Settings with {World=false});
            Play(goo,drop);r.Expect(0,"world off");r.Configure(r.Settings);Close();
            Start();rig.Poll();r.Advance(400);InteractionSync.InRemoteHapticAction=true;
            try{Play(goo,drop);}finally{InteractionSync.InRemoteHapticAction=false;}
            r.Expect(0,"remote");Close();
        }
        if(!clips)return;
        Start();rig.Poll();
        void First(){Start();tick(drop,scene);rig.Feedback.EndSoundBatch();}
        void Born(){First();spawn(take,scene);}
        r.Bench("Level.attachSpecialEquipments",()=>begin(level,null!,null!,null!),()=>setup(begin,level,null!,null!,null!),0,Clear);
        r.Bench("UsableBody.onActivateHomunculus",()=>enter(body,head),()=>use(enter,body,head),0,Clear);
        r.Bench("HomunculusAnal.ctor",()=>movie(scene,head,body,false,null!),
            ()=>create(movie,scene,head,body,false,null!),0,Clear);
        r.Bench("HomunculusAnal.update.splat",()=>drop(scene),()=>tick(drop,scene),0,Start,pending:true);
        r.Bench("HomunculusAnal.spawnHero",()=>take(scene),()=>spawn(take,scene),0,First);
        r.Bench("HomunculusAnal.update.alive",()=>live(scene),()=>tick(live,scene),0,Born,pending:true);
        r.Bench("HomunculusAnal.onDispose",()=>dispose(scene),()=>leave(dispose,scene),0,Start);
        r.Measure("intro");
        Close();
    }
}
