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
using dc.level.disp;
using dc.en.gr;
using dc.en.inter.elevator;
using dc.hxd.fmt.pak;
using File = dc.hxd.fmt.pak.File;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Ev = dc.level._LevelAudio.Event;
using King = dc.en.mob.boss.KingsHand;
using KingHook = dc.en.mob.boss.Hook_KingsHand;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    internal static void Weather(Sc sc)
    {
        sc.Install(18,27);
        WeatherRoute(sc,true);
        WeatherRoute(sc,false);
        using var r=new ReceiptRig(sc,false,false);
        r.Role(NetRole.None);
        r.Pad.Handler<Hook_Cliff.hook_thunder>()((_,_,_)=>{},Proxy<Cliff>(),0,false);
        sc.True(!r.Pad.Feedback.PendingThunder,"weather HD only");
    }
    private static Sound ColdMarker(ReceiptRig r,string directory,string leaf,int id)
    {
        var w=r.W;
        var root=Proxy<PakEntry>();var dir=Proxy<PakEntry>();var file=Proxy<PakEntry>();
        var data=Proxy<File>();var sound=Proxy<Sound>();
        w.Value(file,typeof(PakEntry),"parent",dir);w.Value(dir,typeof(PakEntry),"parent",root);
        w.Value(root,typeof(PakEntry),"name",w.Name("sfx"));w.Value(dir,typeof(PakEntry),"name",w.Name(directory));
        w.Value(file,typeof(PakEntry),"name",w.Name(leaf));w.Value(file,typeof(PakEntry),"file",data);
        w.Value(data,typeof(File),"dataPosition",id);w.Value(data,typeof(File),"checksum",id);
        w.Value<dc.hxd.fs.FileEntry>(sound,typeof(Sound),"entry",file);
        return sound;
    }
    private static void WeatherRoute(Sc sc,bool clips)
    {
        using var r=new ReceiptRig(sc,true,clips);
        var rig=r.Pad;var w=r.W;var fields=r.Fields;var hero=r.Hero;
        var reset=AccessTools.Method(typeof(DualSenseFeedback),"ResetWeather").CreateDelegate<Action>(rig.Feedback);
        var cliff=Proxy<Cliff>();var arena=Proxy<DookuArena>();
        var spell=Proxy<HolyRain>();var secret=Proxy<BigBell>();
        var tower=Proxy<GotoClockTower>();var lift=Proxy<MultiFloorElevator>();
        w.Value(cliff,typeof(LevelDisp),"level",s_heroLevel!);
        w.Value(arena,typeof(LevelDisp),"level",s_heroLevel!);
        void Tower(){tower=Proxy<GotoClockTower>(); w.Value(tower,typeof(GotoClockTower),"hero",hero);rig.World.Cinematic(tower);}
        var forecast=rig.Handler<Hook_Cliff.hook_thunder>();
        var delay=rig.Handler<Hook_DookuArena.hook_thunderSoundDelay>();
        var cast=rig.Handler<Hook_HolyRain.hook_init>();var ring=rig.Handler<Hook_BigBell.hook_ring>();
        var watch=rig.Handler<Hook_GotoClockTower.hook_update>();
        var stop=rig.Handler<Hook_MultiFloorElevator.hook_onArrival>();
        var request=rig.Handler<Hook_LevelAudio.hook_playEvent>();var at=rig.Handler<Hook_LevelAudio.hook_playEventAt>();
        var arrival=rig.Handler<Hook_Elevator.hook_onArrival>();var tick=rig.Handler<Hook_Elevator.hook_fixedUpdate>();
        var start=rig.Handler<Hook_MultiFloorElevator.hook_onActivate>();
        fields.Attach(lift);
        fields.DoubleField(hero,typeof(Entity),"dy",0);fields.DoubleField(hero,typeof(Entity),"bdy",0);
        fields.Int(lift,typeof(Entity),"cx",0);fields.DoubleField(lift,typeof(Entity),"xr",.5);
        fields.Int(lift,typeof(Elevator),"cWid",4);fields.Int(lift,typeof(Entity),"cy",0);
        var foot=fields.DoubleField(lift,typeof(Entity),"yr",1);var y=fields.DoubleField(hero,typeof(Entity),"yr",1);
        var target=fields.DoubleField(lift,typeof(Elevator),"ty",24);
        Hook_MultiFloorElevator.orig_onActivate board=(_,_,_)=>target(48);
        Hook_Elevator.orig_fixedUpdate move=static _=>{};
        Hook_Elevator.orig_onArrival end=(_,_)=>{foot(2);y(2);};
        Hook_LevelAudio.orig_playEvent queued=(_,_,_,_,_)=>r.Ev;
        Hook_LevelAudio.orig_playEventAt point=(_,_,_,_,_,_,_)=>r.Ev;
        Hook_Cliff.orig_thunder before=static (_,_,_)=>{};
        Hook_DookuArena.orig_thunderSoundDelay later=static (_,_)=>{};
        (Sound,SoundClip?) Asset(string dir,string name,int id)=>clips?r.Upload(dir,name,id):(ColdMarker(r,dir,name,id),null);
        r.Role(NetRole.None);
        var (storm,thunder)=Asset("env","cliff_thunder1.wav",192);
        var (bell,clock)=Asset("inter","clock_bell2.wav",193);
        var (bank,door)=Asset("inter","bank_elevator_bell3.wav",194);
        void Play(Sound s)=>request(queued,r.Audio,s,null,null,null!);
        void Settle(Sound s){if(clips)r.Batch(s);}
        Hook_HolyRain.orig_init skill=_=>Play(storm);
        Hook_BigBell.orig_ring token=(_,_,_)=>Play(bell);
        Hook_GotoClockTower.orig_update chime=_=>Play(bell);
        Hook_GotoClockTower.orig_update key=_=>ring(token,secret,true,null);
        Hook_MultiFloorElevator.orig_onArrival arrive=(_,_)=>{
            arrival(end,lift,1);at(point,r.Audio,bank,12,48,null,null,null!);};
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            r.Role(role);r.Advance(3000);forecast(before,cliff,0,false);delay(later,arena,3);
            r.Advance(40);Play(storm);r.Expect(0,"too early");
            r.Advance(290);cast(skill,spell);Settle(storm);r.Expect(0,"HolyRain");
            Play(storm);Settle(storm);r.Expect(CatalogueCue.Thunderclap,"weather",thunder);
            r.Advance(2070);Play(storm);Settle(storm);r.Expect(CatalogueCue.Thunderclap,"arena",thunder);
            r.Advance();Tower();watch(key,tower);Settle(bell);r.Expect(0,"secret");
            watch(chime,tower);Settle(bell);r.Expect(CatalogueCue.ClockBell,"tower",clock);
            r.Advance();watch(chime,tower);Settle(bell);r.Expect(0,"repeat");
            rig.World.Cinematic(null);
            r.Advance();foot(1);y(1);target(24);start(board,lift,hero,false);tick(move,lift);
            r.Expect(CatalogueCue.LiftStart,"passenger");
            r.Advance();stop(arrive,lift,1);r.Expect(CatalogueCue.BankStop,"one stop",door);
            r.Advance();stop(arrive,lift,1);r.Expect(0,"no ride");
            r.Advance();delay(later,arena,2);reset();
            r.Advance(1800);Play(storm);Settle(storm);r.Expect(0,"discarded generation");
            r.Configure(r.Settings with {World=false});forecast(before,cliff,0,false);
            sc.True(!rig.Feedback.PendingThunder,"world off");
            r.Configure(r.Settings);
        }
        if(!clips)return;
        void Future(){rig.Feedback.EndSoundBatch();forecast(before,cliff,0,false);r.Advance(330);}
        var last=AccessTools.Field(typeof(DualSenseFeedback),"_lastClock");
        void Arm(){rig.Feedback.EndSoundBatch();last.SetValue(rig.Feedback,null);rig.World.Cinematic(tower);}
        r.Bench("Cliff.thunder",()=>before(cliff,0,false),()=>forecast(before,cliff,0,false),0,rig.Feedback.EndSoundBatch);
        r.Bench("DookuArena.thunderSoundDelay",()=>later(arena,0),()=>delay(later,arena,0),0,rig.Feedback.EndSoundBatch);
        r.Bench("HolyRain.init",()=>skill(spell),()=>cast(skill,spell),0,Future);
        r.Bench("BigBell.ring",()=>token(secret,true,null),()=>ring(token,secret,true,null),0,Arm);
        r.Bench("GotoClockTower.update",()=>chime(tower),()=>watch(chime,tower),0,Arm,pending:true);
        r.Bench("LevelAudio.playEvent.weather",()=>queued(r.Audio,storm,null,null,null!),()=>Play(storm),0,Future,pending:true);
        Hook_MultiFloorElevator.orig_onArrival mark=(_,_)=>at(point,r.Audio,bank,12,48,null,null,null!);
        void Ride()
        {
            foot(1);y(1);target(24);start(board,lift,hero,false);tick(move,lift);r.Ring.Take(out _);
            y(2);foot(2);
        }
        r.Bench("MultiFloorElevator.onArrival",()=>mark(lift,1),()=>stop(mark,lift,1),CatalogueCue.BankStop,Ride,clip:door);
        r.Measure("weather");
    }
}
