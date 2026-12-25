// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.elevator;
using dc.hxd.res;
using dc.hxd.snd;
using dc.level;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Interaction;
using HarmonyLib;
using TwinCells.Network;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Ev = dc.level._LevelAudio.Event;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    internal static void Lifts(Sc sc)
    {
        sc.Install(18,27);
        LiftRoute(sc, MotionRoute.Hd, true);
        LiftRoute(sc, MotionRoute.Hd, false);
        LiftRoute(sc, MotionRoute.Motors, false);
    }

    private static void LiftRoute(Sc sc, MotionRoute route, bool capture)
    {
        bool hd = route == MotionRoute.Hd;
        using var conn = new CancellationTokenSource();
        var sink = new ClockedRender();
        var config = new MotionSettings(hd ? HapticMode.Hd : HapticMode.Motors,true,true,100);
        config = config with { Sound=config.Sound with { Enabled=capture } };
        using var rig = new InstalledPad(false, config, hd ? _ => sink : null);
        rig.CompleteInstall();
        rig.FrameUntil(()=>{rig.Poll();return rig.Output.ActionSession(CatalogueCue.LiftStart)?.Route==route;},"lift owner");
        using var w = new SoundWorld();
        var owner=rig.Output.ActionSession(CatalogueCue.LiftStart)!;
        var ring=(MotionRing)AccessTools.Field(typeof(MotionSession),"_catalogue").GetValue(owner)!;
        var settings=AccessTools.Field(typeof(DualSenseOutput),"_motionSettings");
        var ghost=AccessTools.Field(typeof(KingWeaponSupport),"_contextDepth");
        var hero=rig.World.Hero;
        var remote=Proxy<Hero>();
        var simple=Proxy<SimpleElevator>();var multi=Proxy<MultiFloorElevator>();var purple=Proxy<PurpleElevator>();
        var activate=rig.Handler<Hook_SimpleElevator.hook_onActivate>();
        var floors=rig.Handler<Hook_MultiFloorElevator.hook_onActivate>();
        var violet=rig.Handler<Hook_PurpleElevator.hook_onActivate>();
        var tick=rig.Handler<Hook_Elevator.hook_fixedUpdate>();
        var arrive=rig.Handler<Hook_Elevator.hook_onArrival>();
        var land=rig.Handler<Hook_Hero.hook_onLand>();
        var audio=Proxy<LevelAudio>();var group=Proxy<ChannelGroup>();var channel=Proxy<Channel>();
        var view=Proxy<Viewport>();s_soundViewport=view;
        w.Value(s_heroLevel!,typeof(Level),"lAudio",audio);
        w.Value(view,typeof(Viewport),"wid",480); w.Value(view,typeof(Viewport),"hei",240);
        // Use the real primitive GameProxy getters. Only test-side writes change these
        // fields, including direct hero writes and the native oldFootY at tick entry.
        using var fields=new ColdUploadGraph(rig.World);
        fields.Int(group,typeof(ChannelGroup),"mute",0);
        fields.DoubleField(group,typeof(ChannelGroup),"volume",1);
        sc.True(!group.mute && group.volume==1,"pinned group mute and volume");
        var x=fields.IntegerField(hero,typeof(Entity),"cx",0);
        var y=fields.DoubleField(hero,typeof(Entity),"yr",0);
        var cy=fields.IntegerField(hero,typeof(Entity),"cy",0);
        var vy=fields.DoubleField(hero,typeof(Entity),"dy",0);
        fields.DoubleField(hero,typeof(Entity),"bdy",0);fields.DoubleField(hero,typeof(Entity),"xr",0);
        fields.Int(remote,typeof(Entity),"cx",0);
        var position=fields.DoubleField(simple,typeof(Entity),"yr",0);
        var cell=fields.IntegerField(simple,typeof(Entity),"cy",0);
        var old=fields.DoubleField(simple,typeof(Elevator),"oldFootY",0);
        var goal=fields.DoubleField(simple,typeof(Elevator),"ty",0);
        var goalM=fields.DoubleField(multi,typeof(Elevator),"ty",0);
        var goalP=fields.DoubleField(purple,typeof(Elevator),"ty",0);
        foreach (var lift in new Elevator[]{simple,multi,purple})
        {
            fields.Int(lift,typeof(Entity),"cx",0); fields.DoubleField(lift,typeof(Entity),"xr",0);
            fields.Int(lift,typeof(Elevator),"cWid",4);
        }
        goal(67);old(3);cell(1);position(.125);x(-1);y(.25);cy(2);vy(-.25);
        sc.True(simple.ty==67 && simple.oldFootY==3 && simple.cy==1 && simple.yr==.125 && simple.cWid==4 &&
            hero.cx==-1 && hero.yr==.25 && hero.cy==2 && hero.dy==-.25 && hero.bdy==0,"pinned coordinate reads");
        goal(0);old(0);cell(0);position(0);x(0);y(0);cy(0);vy(0);
        var foreign=Proxy<Level>();
        fields.Identity(s_heroLevel!);fields.Identity(foreign);
        var startEv=Proxy<Ev>();var loopEv=Proxy<Ev>();var stopEv=Proxy<Ev>();
        foreach(var ev in new[]{startEv,loopEv,stopEv})
        {
            fields.DoubleField(ev,typeof(Ev),"volume",1);
            sc.True(ev.volume==1,"pinned event volume");
            w.Value<Ev?>(ev,typeof(Ev),"next",null);
            w.Value<Entity?>(ev,typeof(Ev),"target",ev==loopEv?simple:null);
            w.Value<dc.String?>(ev,typeof(Ev),"group",null);
            w.Value<HaxeProxy.Runtime.HlFunc<bool>?>(ev,typeof(Ev),"holdCond",null);
        }
        var (startSound,startClip)=capture ? w.Upload(rig,"inter","elevator.wav",92) : (null,null);
        var (chainSound,chainClip)=capture ? w.Upload(rig,"inter","elevator_loop.wav",93) : (null,null);
        var (stopSound,stopClip)=capture ? w.Upload(rig,"inter","elevator_stop.wav",94) : (null,null);
        var cold=Proxy<Sound>();
        w.Value<dc.hxd.fs.FileEntry?>(cold,typeof(Sound),"entry",null);
        var source=w.Setter(simple,typeof(Elevator),"sfxElevatorStart",startSound);
        w.Value(simple,typeof(Elevator),"sfxElevatorLoop",chainSound);
        w.Value(simple,typeof(Elevator),"sfxElevatorStop",stopSound);
        sc.Equal(capture,rig.Subscribed<Hook_LevelAudio.hook_playEventOn>(),"loop observer matches backend");
        var at=capture?rig.Handler<Hook_LevelAudio.hook_playEventAt>():null;
        var on=capture?rig.Handler<Hook_LevelAudio.hook_playEventOn>():null;
        var batch=capture?rig.Handler<Hook_LevelAudio.hook_postUpdate>():null;
        var nominate=capture?rig.Handler<Hook_LevelAudio.hook_getSfxChannelGroup>():null;
        var admit=capture?rig.Handler<Hook_LevelAudio.hook_canPlaySfxOn>():null;
        var play=capture?rig.Handler<Hook_Sound.hook_play>():null;
        Hook_LevelAudio.orig_playEventAt issue=(_,sound,_,_,_,_,_)=>sound==stopSound?stopEv:startEv;
        Hook_LevelAudio.orig_playEventOn follow=(_,_,_,_,_,_)=>loopEv;
        Hook_Sound.orig_play startChannel=(_,_,_,_,_)=>channel;
        void Channel(Ev ev, Sound sound, bool accepted=true)
        {
            nominate!((_,_)=>group,audio,ev);
            if(admit!((_,_)=>accepted,audio,group))
                play!(startChannel,sound,ev==loopEv,1,group,null!);
        }
        long now=rig.Quiet();
        void Advance(long ms=500){rig.At(now+=ms);}
        void Reset()
        {
            Advance();x(0);cy(0);y(0);vy(0);cell(0);position(0);old(0);goal(0);
        }
        Hook_SimpleElevator.orig_onActivate start=(_,_,_)=>goal(48);
        Hook_MultiFloorElevator.orig_onActivate startM=(_,_,_)=>goalM(48);
        Hook_PurpleElevator.orig_onActivate startP=(_,_,_)=>goalP(48);
        Hook_Elevator.orig_fixedUpdate idle=static _=>{};
        Hook_Elevator.orig_fixedUpdate travel=_=>{position(.375);y(.375);};
        Hook_Elevator.orig_onArrival stop=(_,_)=>{position(0);cell(2);cy(2);y(0);};
        void Begin(){activate(start,simple,hero,false);tick(idle,simple);}
        void End(){arrive(stop,simple,1);}
        void Move(double from,double to)
        {
            old(from);tick(_=>{position(to/24);y(to/24);},simple);
        }
        void Expect(CatalogueCue cue,string label,SoundClip? clip=null,float pan=0)
        {
            if(hd)
            {
                if(cue!=CatalogueCue.None)
                {
                    bool got=ring.Take(out var item);
                    sc.True(got && item.Action==cue && item.Epoch==owner.Epoch && item.Stamp==now &&
                        System.Math.Abs(item.Pan-pan)<.00001f && ReferenceEquals(item.Clip,clip),
                        label+" expected "+cue+" got "+item.Action+" pan="+item.Pan);
                }
                sc.True(!ring.Take(out _),label+" no extra onset");
            }
            else
            {
                bool got=SpinWait.SpinUntil(()=>rig.Wire.Any(w=>!w.Pulse.IsSilent),3000);
                var starts=rig.Wire.Where(w=>!w.Pulse.IsSilent).ToArray();
                sc.True(got && starts.Length==1 && starts[0].At==now && starts[0].Pulse==CatalogueHaptics.Motor(cue,1),label+" motor "+cue);
                now=rig.Quiet();
            }
        }
        void Silent(string label)=>Expect(CatalogueCue.None,label);
        // The real sink survives role changes, including the previous generation's PCM tail.
        var model=new MotionMixer();
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            rig.Role(role,conn);rig.Settle();rig.Poll();rig.Feedback.LocalMovement(hero);rig.Feedback.UpdateSoundView();
            now=rig.Quiet(); Reset(); Begin(); Expect(CatalogueCue.LiftStart,role+" boarded");
            Advance(); tick(travel,simple); Expect(CatalogueCue.LiftChain,role+" first link",null,-.35f);
            Advance(); End(); Expect(CatalogueCue.LiftStop,role+" stopped");
            if(!hd)continue;
            tick(idle,simple);End();Silent(role+" duplicate stop");
            Reset();goalM(0);floors(startM,multi,hero,false);tick(idle,multi);Expect(CatalogueCue.LiftStart,"multi");
            Reset();goalP(0);violet(startP,purple,hero,false);tick(idle,purple);Expect(CatalogueCue.LiftStart,"purple");
            rig.Feedback.CancelLift(rig.Feedback.LiftId(purple));
            Reset();activate(start,simple,remote,false);tick(idle,simple);Silent("partner");
            Reset();ghost.SetValue(null,1);try{Begin();}finally{ghost.SetValue(null,0);}Silent("ghost");
            Reset();InteractionSync.InRemoteHapticAction=true;
            try{activate(start,simple,hero,false);}finally{InteractionSync.InRemoteHapticAction=false;}
            tick(idle,simple);Silent("ACT borrowing local hero");
            Reset();activate(static (_,_,_)=>{},simple,hero,false);goal(48);tick(idle,simple);Silent("no native transition");
            Reset();goal(48);Begin();Silent("already moving");
            Reset();x(2);Begin();Silent("outside half-open platform");
            Reset();vy(-.1);Begin();Silent("jumping");
            Reset();y(.25);Begin();Silent("feet too far");
            Reset();activate(start,simple,hero,false);x(3);tick(idle,simple);Silent("left before first update");
            Reset();activate(start,simple,hero,false);owner.Reset();tick(idle,simple);Silent("stale epoch");
            Reset();Begin();Expect(CatalogueCue.LiftStart,"rider");
            Advance();x(-3);End();Silent("no longer a passenger");
            Reset();Begin();Expect(CatalogueCue.LiftStart,"correction");
            Advance();Move(0,7);Silent("partial");
            Advance();Move(9,12);Silent("tiny correction");
            Advance();Move(12,18);Silent("distance reset");
            Advance();Move(18,20);Expect(CatalogueCue.LiftChain,"eight fresh pixels",null,-.35f);
            Advance(40);Move(20,29);Silent("rate cap");
            Advance(85);Move(29,30);Silent("no catch-up");
            Advance();Move(30,37);Expect(CatalogueCue.LiftChain,"right",null,.35f);
            Advance();Move(37,80);Silent("position jump");
            Advance();Move(80,87);Silent("jump left no residue");
            Advance();Move(87,95);Expect(CatalogueCue.LiftChain,"resumed",null,-.35f);
            Advance();goal(96);Move(95,96);Expect(CatalogueCue.LiftStop,"motion edge");
            End();Silent("arrival after edge");
            Reset();Begin();Expect(CatalogueCue.LiftStart,"direct write");
            Advance();old(0);tick(_=>{cell(-1);position(.625);cy(-1);y(.625);},simple);
            Expect(CatalogueCue.LiftChain,"native writes cy and yr without passenger call",null,-.35f);
            Advance();land(static (_,_)=>{},hero,1);
            var feet=(MotionRing)AccessTools.Field(typeof(MotionSession),"_pcm").GetValue(owner)!;
            sc.True(!feet.Take(out _),"no second landing on active lift");
            Advance();tick(_=>{arrive(static (_,_)=>{},simple,1);stop(simple,1);},simple);
            Expect(CatalogueCue.LiftStop,"stop decided after passenger write");End();Silent("idempotent");
            Reset();Begin();Expect(CatalogueCue.LiftStart,"before nested tick");
            Advance();tick(_=>{tick(travel,simple);x(3);},simple);
            Silent("only the outer tick may judge final contact");
            Reset();Begin();Expect(CatalogueCue.LiftStart,"before reactivation");
            Advance();tick(_=>{goal(0);activate(start,simple,hero,false);},simple);
            Silent("old physics cannot publish for its replacement");
            tick(idle,simple);Expect(CatalogueCue.LiftStart,"new ride waits for own physics");
            Advance();End();Expect(CatalogueCue.LiftStop,"reactivated once");
            Reset();Begin();Expect(CatalogueCue.LiftStart,"leave");
            Advance();x(-3);Move(0,8);x(0);Move(8,16);End();Silent("no starts after exit");
            Reset();settings.SetValue(rig.Output,config with { Environment=false });Begin();Silent("environment disabled");
            settings.SetValue(rig.Output,config);
            Reset();s_option=false;try{Begin();}finally{s_option=true;}Silent("game setting");
            Reset();s_option=false;try{activate(start,simple,hero,false);}finally{s_option=true;}
            tick(idle,simple);Silent("no deferred start after Vibrations re-enabled");
            Reset();Begin();Expect(CatalogueCue.LiftStart,"focus test");
            Advance();rig.Pad.Focus=0;Move(0,8);rig.Pad.Focus=1;rig.Settle();rig.Poll();End();Silent("focus loss");
            if(role==NetRole.Client)
            {
                Reset();InteractionSync.LocalLiftRequested!(simple,hero);tick(idle,simple);Silent("ACT waits");
                Advance(50);goal(48);Move(3,5);Expect(CatalogueCue.LiftStart,"ACT confirmed by local physics");
                Advance();End();Expect(CatalogueCue.LiftStop,"client stop");
                Reset();InteractionSync.LocalLiftRequested!(simple,hero);
                Advance(501);goal(48);tick(idle,simple);Silent("expired ACT");
                // NET13 B59, LIFTA. A refused start glides back, and its last tick stands exactly on the floor it left. The product's
                // own way back moves the lift here. Part 19 tells the pad inside the lift's tick, before the native part of it.
                foreach(var told in new bool?[]{true,false,null})
                {
                    const int row=20;const double push=.022;
                    Reset();cell(row);cy(row);goal(row*24);
                    activate((_,_,_)=>goal(row*24+240),simple,hero,false);tick(idle,simple);Expect(CatalogueCue.LiftStart,"own start");
                    var back=new LiftPrediction("",1,default,default,0,null){Refused=true};
                    double frac=5/24.0,dy=.1;old(row*24);tick(_=>{position(frac);y(frac);},simple);
                    bool landed=false;
                    for(int n=1;!landed;n++)
                    {
                        var motion=new LiftMotion{Foot=(row+frac)*24,Target=simple.ty,Dy=dy,Push=push,Dir=n==1?1:0};
                        var verdict=back.Tick(0,true,ref motion,null,new LiftMotion{Foot=row*24,Target=row*24},6);
                        sc.True(n<=5 && verdict==LiftPrediction.Verdict.Native,"way back step "+n);
                        landed=back.Landing;
                        // null is the order before LIFTA: the pad hears of it with the exact tuple, one tick after the lift is back.
                        old((row+frac)*24);
                        tick(_=>
                        {
                            if(landed && told==true)InteractionSync.LocalLiftCancelled!(simple);
                            goal(motion.Target);dy=motion.Dy+(motion.Foot<motion.Target?push:-push);
                            frac+=dy;dy*=.98;position(frac);y(frac);
                        },simple);
                    }
                    sc.True((simple.cy+simple.yr)*24==simple.ty,"the last tick of the way back arrives exactly on the floor");
                    if(told==null)tick(_=>InteractionSync.LocalLiftCancelled!(simple),simple);
                    Expect(told==true?CatalogueCue.None:CatalogueCue.LiftStop,told==true?"start taken back":told==false?"the same way back untold":"told one tick late");
                }
                Reset();InteractionSync.LocalLiftCancelled!(simple);Begin();InteractionSync.LocalLiftCancelled!(multi);
                Expect(CatalogueCue.LiftStart,"nothing to cancel, or another lift");Advance();End();Expect(CatalogueCue.LiftStop,"its ride goes on");
            }
            if(!capture) continue;
            rig.Feedback.UpdateSoundView();
            void Request(Sound res)
            {
                activate((_,_,_)=>{goal(48);at!(issue,audio,res,0,0,1,null,null!);
                    on!(follow,audio,chainSound!,simple,1,null,null!);},simple,hero,false);
            }
            // The old target alone cannot prove a stationary platform.
            Reset();position(.25);
            activate((_,_,_)=>{goal(48);at!(issue,audio,startSound!,0,6,1,null,null!);
                on!(follow,audio,chainSound!,simple,1,null,null!);},simple,hero,false);
            position(0);tick(idle,simple);
            batch!(_=>{Channel(startEv,startSound!);Channel(loopEv,chainSound!);},audio);
            Silent("platform already moving at the two native requests");
            Reset();position(.25);activate(start,simple,hero,false);position(0);
            tick(idle,simple);Silent("platform already moving without a sound pair");
            Reset();var previousLevel=s_heroLevel;
            try{s_heroLevel=foreign;activate(start,simple,hero,false);}
            finally{s_heroLevel=previousLevel;}
            tick(idle,simple);Silent("activation from another level");
            sc.True(!rig.Feedback.Faulted,"live proxy identity across levels");
            Reset();Request(startSound!);tick(idle,simple);Silent("waits for start channel");
            batch!(_=>{Channel(startEv,startSound!);Channel(loopEv,chainSound!);},audio);
            Expect(CatalogueCue.LiftStart,"captured start",startClip);
            Advance();tick(travel,simple);Expect(CatalogueCue.LiftChain,"anchored loop",chainClip,-.35f);
            Advance();tick(_=>arrive((l,d)=>{stop(l,d);at!(issue,audio,stopSound!,0,48,1,null,null!);},simple,1),simple);
            Silent("waits for arrival channel");batch(_=>Channel(stopEv,stopSound!),audio);
            Expect(CatalogueCue.LiftStop,"captured stop",stopClip);End();Silent("late arrival");
            Reset();Request(startSound!);batch(_=>{Channel(startEv,startSound!,false);Channel(loopEv,chainSound!,false);},audio);
            tick(idle,simple);Advance();tick(travel,simple);Silent("both channels denied");
            Reset();source(cold);Request(cold);batch(_=>Channel(startEv,cold),audio);
            Silent("audio alone");tick(idle,simple);Expect(CatalogueCue.LiftStart,"cold waveform");
            source(startSound);
            Reset();Request(startSound!);owner.Reset();batch(_=>Channel(startEv,startSound!),audio);
            tick(idle,simple);Silent("revoked while pending");
            Reset();Request(startSound!);Advance();goal(0);Begin();Expect(CatalogueCue.LiftStart,"new ride");
            batch(_=>{Channel(startEv,startSound!);Channel(loopEv,chainSound!);},audio);Silent("old sound after restart");
            Advance();tick(travel,simple);Expect(CatalogueCue.LiftChain,"old loop cannot attach",null,-.35f);
            Reset();Request(startSound!);batch(_=>{Channel(startEv,startSound!);Channel(loopEv,chainSound!);},audio);
            tick(idle,simple);Expect(CatalogueCue.LiftStart,"sound before movement",startClip);
            Advance();x(1);rig.Feedback.UpdateSoundView();Move(0,8);
            Expect(CatalogueCue.LiftChain,"smoothed -0.10 pan",chainClip,-.35f-.018f);
            Advance();x(-1);rig.Feedback.UpdateSoundView();Move(8,16);
            Expect(CatalogueCue.LiftChain,"reverse without hard pan",chainClip,.35f-.018f+.18f*.118f);
            Advance();tick(_=>arrive((l,d)=>{stop(l,d);at!(issue,audio,stopSound!,0,48,1,null,null!);},simple,1),simple);
            x(2);batch(_=>Channel(stopEv,stopSound!),audio);x(0);End();Silent("left between stop and playback");
            rig.Feedback.UpdateSoundView();
            Reset();Begin();Expect(CatalogueCue.LiftStart,"stop denied");
            Advance();tick(_=>arrive((l,d)=>{stop(l,d);at!(issue,audio,stopSound!,0,48,1,null,null!);},simple,1),simple);
            batch(_=>Channel(stopEv,stopSound!,false),audio);End();Silent("no retry on denied channel");
            Reset();
            try{activate((_,_,_)=>{goal(48);throw new ApplicationException("native");},simple,hero,false);}
            catch(ApplicationException ex)when(ex.Message=="native"){}
            tick(idle,simple);Silent("failed native activation");
            Reset();Begin();Expect(CatalogueCue.LiftStart,"interrupted ride");
            try{tick(_=>throw new ApplicationException("physics"),simple);}
            catch(ApplicationException ex)when(ex.Message=="physics"){}
            Move(0,8);End();Silent("failed tick cancels ride");
            Reset();Request(startSound!);batch(_=>{Channel(startEv,startSound!);Channel(loopEv,chainSound!);},audio);
            void ComparePcm(CatalogueCue cue,SoundClip clip,float pan=0)
            {
                model.Generation(owner.Epoch);
                model.Start(new(default,1,now,owner.Epoch,clip,HdCue.Catalogue,pan,Delay:clip.Trim,Action:cue),100);
                for(int n=0;n<12;n++)sink.Expect(sc,model,role+" "+cue+" PCM "+n);
            }
            tick(idle,simple);ComparePcm(CatalogueCue.LiftStart,startClip!);
            Advance();tick(travel,simple);ComparePcm(CatalogueCue.LiftChain,chainClip!,-.35f);
            Advance();tick(_=>arrive((l,d)=>{stop(l,d);at!(issue,audio,stopSound!,0,48,1,null,null!);},simple,1),simple);
            batch(_=>Channel(stopEv,stopSound!),audio);ComparePcm(CatalogueCue.LiftStop,stopClip!);
            sc.True(!rig.Wire.Any(w=>!w.Pulse.IsSilent) && !rig.Feedback.Faulted,"HD owns output");
        }
        if(!capture)return;
        var samples=new List<BodyMeasurement>();
        var totals=new List<(string Name,int[] Count)>();
        void Bench(string name, Action prep, Action original, Action call, CatalogueCue expected, Action? check=null)
        {
            var n=new int[1];
            void Drain()
            {
                bool got=ring.Take(out var item);
                if ((got ? item.Action : CatalogueCue.None)==expected && !ring.Take(out _))n[0]++;
                check?.Invoke();
            }
            samples.Add(new(name,call,original,prep,Drain,checkFull:true));
            totals.Add((name,n));
        }
        void Pending(){Reset();activate(start,simple,hero,false);}
        void Boarded(){Reset();Begin();ring.Take(out _);Advance();}
        Bench("SimpleElevator.onActivate",Reset,()=>start(simple,hero,false),()=>activate(start,simple,hero,false),0);
        Bench("MultiFloorElevator.onActivate",()=>{Reset();goalM(0);},()=>startM(multi,hero,false),()=>floors(startM,multi,hero,false),0);
        Bench("PurpleElevator.onActivate",()=>{Reset();goalP(0);},()=>startP(purple,hero,false),()=>violet(startP,purple,hero,false),0);
        Bench("Elevator.client.ACT",Reset,static ()=>{},()=>InteractionSync.LocalLiftRequested!(simple,hero),0);
        Bench("Elevator.partner",Reset,()=>start(simple,remote,false),()=>activate(start,simple,remote,false),0);
        Bench("Elevator.fixedUpdate.start",Pending,()=>idle(simple),()=>tick(idle,simple),CatalogueCue.LiftStart);
        Bench("Elevator.fixedUpdate.link",Boarded,()=>travel(simple),()=>tick(travel,simple),CatalogueCue.LiftChain);
        Bench("Elevator.fixedUpdate.other",Boarded,()=>idle(multi),()=>tick(idle,multi),0);
        Bench("Elevator.fixedUpdate.correction",()=>{Boarded();old(3);},()=>travel(simple),()=>tick(travel,simple),0);
        Bench("Elevator.onArrival",Boarded,()=>stop(simple,1),End,CatalogueCue.LiftStop);
        Hook_Elevator.orig_fixedUpdate nested=_=>End();
        Bench("Elevator.fixedUpdate.stop",Boarded,()=>stop(simple,1),()=>tick(nested,simple),CatalogueCue.LiftStop);
        Hook_SimpleElevator.orig_onActivate requested=(_,_,_)=>{
            goal(48);at!(issue,audio,startSound!,0,0,1,null,null!);
            on!(follow,audio,chainSound!,simple,1,null,null!);};
        int queued=0;
        Bench("SimpleElevator.onActivate.sounds",Reset,()=>requested(simple,hero,false),()=>activate(requested,simple,hero,false),0,
            ()=>{if(rig.Feedback.HasPending(audio))queued++;rig.Feedback.EndSoundBatch();});
        int cpu=BenchmarkProcessor();
        nint thread=GetCurrentThread();nuint mask=SetThreadAffinityMask(thread,(nuint)1<<(cpu%(8*IntPtr.Size)));
        try
        {
            long until=Stopwatch.GetTimestamp()+Stopwatch.Frequency*2;
            do{foreach(var m in samples)m.Sample(-1);}while(Stopwatch.GetTimestamp()<until);
            foreach(var t in totals)t.Count[0]=0;
            queued=0;
            var window=new HookWindow("lift",cpu);
            for(int i=0;i<100000;i++)
            {
                foreach(var m in samples)m.Sample(i);
                window.Check(i+1);
            }
            foreach(var m in samples)m.Report(sc);
            foreach(var t in totals)sc.Equal(100000,t.Count[0],t.Name+" measured results");
            sc.Equal(100000,queued,"sound paths queue the observed requests");
            int index=0,channels=0;
            var anchor=new BodyMeasurement("LevelAudio.playEventOn.lift",
                ()=>on!(follow,audio,chainSound!,simple,1,null,null!),()=>follow(audio,chainSound!,simple,1,null,null!),
                ()=>{},()=>{},true);
            var point=new BodyMeasurement("LevelAudio.playEventAt.lift",
                ()=>at!(issue,audio,startSound!,0,0,1,null,null!),()=>issue(audio,startSound!,0,0,1,null,null!),
                ()=>{},()=>{},true);
            Hook_SimpleElevator.orig_onActivate observe=(_,_,_)=>{goal(48);point.Sample(index);anchor.Sample(index);};
            Hook_LevelAudio.orig_postUpdate consume=_=>{
                nominate!((_,_)=>group,audio,loopEv);
                if(admit!((_,_)=>true,audio,group))
                    play!(startChannel,chainSound!,true,1,group,null!);
            };
            var admitted=new BodyMeasurement("LevelAudio.postUpdate.lift-loop",
                ()=>batch!(consume,audio),()=>{},()=>{},()=>{},true);
            var inner=new HookWindow("lift-sound",window.Cpu);
            for(index=-5000;index<100000;index++)
            {
                Reset();activate(observe,simple,hero,false);admitted.Sample(index);
                tick(idle,simple);Advance();tick(travel,simple);
                if(ring.Take(out var item) && item.Clip==chainClip && index>=0)channels++;
                inner.Check(index+1);
            }

            point.Report(sc);anchor.Report(sc);admitted.Report(sc);
            sc.Equal(100000,channels,"every admitted loop used only for one link");
        }
        finally{if(mask!=0)SetThreadAffinityMask(thread,mask);}
        sc.True(!rig.Feedback.Faulted,"no lift faults");
    }
}
