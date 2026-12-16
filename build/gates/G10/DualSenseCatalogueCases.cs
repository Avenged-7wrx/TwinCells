// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using dc;
using dc.en;
using dc.hxd.res;
using dc.hxd.snd;
using dc.level;
using dc.pr;
using dc.tool;
using dc.tool.mainSkills;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Interaction;
using HarmonyLib;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Ev = dc.level._LevelAudio.Event;
using Hero = dc.en.Hero;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    private static Hero s_bodyActor = null!;
    private static int s_airCount;
    private static bool s_rolling;
    private static double s_velocity;
    private static bool BodyActor(ref Hero __result) { __result = s_bodyActor; return false; }
    private static bool AirCount(ref int __result) { __result = s_airCount; return false; }
    private static bool Rolling(ref bool __result) { __result = s_rolling; return false; }
    private static bool Velocity(ref double __result) { __result = s_velocity; return false; }

    private static int s_gripX=1, s_gripY=2, s_face=-1;
    private static bool BodyX(ref int __result) { __result=s_gripX; return false; }
    private static bool BodyY(ref int __result) { __result=s_gripY; return false; }
    private static bool BodyFacing(ref int __result) { __result=s_face; return false; }

    [System.Runtime.InteropServices.DllImport("kernel32")]
    private static extern nint GetCurrentThread();
    [System.Runtime.InteropServices.DllImport("kernel32")]
    private static extern nuint SetThreadAffinityMask(nint thread, nuint mask);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CpuSet { internal nuint Mask; internal uint Relationship; private ulong _first, _second; }
    [System.Runtime.InteropServices.DllImport("kernel32")]
    private static extern bool GetLogicalProcessorInformation([System.Runtime.InteropServices.Out] CpuSet[]? rows,ref uint bytes);
    // SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION in winternl.h. Kernel time includes idle time.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CpuTimes { internal long Idle, Kernel, User; private long _reserved1, _reserved2; private uint _reserved3; }
    [System.Runtime.InteropServices.DllImport("ntdll")]
    private static extern int NtQuerySystemInformation(int info, [System.Runtime.InteropServices.Out] CpuTimes[] rows, int bytes, out int returned);

    // Check competing work on both siblings before warming. Never discard a measurement or boost priority.
    private static int BenchmarkProcessor()
    {
        int fallback=Thread.GetCurrentProcessorId(), count=Environment.ProcessorCount;
        if(!OperatingSystem.IsWindows() || IntPtr.Size!=8 || count>64)return fallback;
        uint length=0;
        GetLogicalProcessorInformation(null, ref length);
        if(length==0)return fallback;
        var cores=new CpuSet[length/System.Runtime.InteropServices.Marshal.SizeOf<CpuSet>()];
        if(!GetLogicalProcessorInformation(cores,ref length))return fallback;
        using var process=Process.GetCurrentProcess();
        ulong available=(ulong)process.ProcessorAffinity;
        var previous=new CpuTimes[count]; var current=new CpuTimes[count];
        int bytes=count*System.Runtime.InteropServices.Marshal.SizeOf<CpuTimes>();
        bool Read(CpuTimes[] data) => NtQuerySystemInformation(8,data,bytes,out int returned)==0 && returned==bytes;
        if(!Read(previous))return fallback;
        // A single idle interval can coincide with a periodic job on the sibling.
        // Prefer a physical core which stayed quiet across the entire preflight.
        // This runs before warmup. No measured sample is removed or retried.
        var busy=new double[count];
        for(int window=0;window<4;window++)
        {
            Thread.Sleep(250);
            if(!Read(current))return fallback;
            for(int i=0;i<count;i++)
            {
                long total=current[i].Kernel-previous[i].Kernel+current[i].User-previous[i].User;
                double used=total<=0 ? 1 : System.Math.Clamp(1-(double)(current[i].Idle-previous[i].Idle)/total,0,1);
                busy[i]=System.Math.Max(busy[i],used);
            }
            (previous,current)=(current,previous);
        }
        int selected=fallback;
        double worst=double.PositiveInfinity,bestMean=double.PositiveInfinity;
        foreach(var core in cores)
        {
            if(core.Relationship!=0 || ((ulong)core.Mask & available)==0)continue;
            double peak=0,sum=0,local=double.PositiveInfinity; int candidate=-1,siblings=0;
            for(int i=0;i<count;i++)
            {
                ulong bit=1UL<<i;
                if(((ulong)core.Mask & bit)==0)continue;
                peak=System.Math.Max(peak,busy[i]); sum+=busy[i]; siblings++;
                if((available&bit)!=0 && busy[i]<local){candidate=i;local=busy[i];}
            }
            if(candidate<0)continue;
            double mean=sum/siblings;
            if(peak<worst || (peak==worst && mean<bestMean)){worst=peak;bestMean=mean;selected=candidate;}
        }
        Console.WriteLine(FormattableString.Invariant($"C3 timing preflight cpu={selected} busiest_sibling_fraction={worst:F3}"));
        return selected;
    }

    private sealed class BodyMeasurement(string name, Action fire, Action original, Action prepare, Action drain, bool checkFull = false)
    {
        internal readonly string Name=name;
        private readonly long[] _full=new long[100000], _bare=new long[100000], _added=new long[100000];
        private long _bytes;
        internal void Sample(int index)
        {
            prepare();
            long t=Stopwatch.GetTimestamp();original();long dt=Stopwatch.GetTimestamp()-t;
            prepare();
            long before=GC.GetAllocatedBytesForCurrentThread();
            t=Stopwatch.GetTimestamp();fire();long elapsed=Stopwatch.GetTimestamp()-t;
            long bytes=GC.GetAllocatedBytesForCurrentThread()-before;
            drain();
            if(index<0)return;
            _full[index]=elapsed;_bare[index]=dt;_added[index]=System.Math.Max(0,elapsed-dt);_bytes+=bytes;
        }
        internal void Report(Sc sc)
        {
            Array.Sort(_full);Array.Sort(_bare);Array.Sort(_added);
            double us=1e6/Stopwatch.Frequency;
            Console.WriteLine($"C3-0 hook={Name} n={_full.Length} p50_us={_full[50000]*us:F3} p95_us={_full[95000]*us:F3} p99_us={_full[99000]*us:F3} original95_us={_bare[95000]*us:F3} added95_us={_added[95000]*us:F3} bytes={_bytes}");
            sc.True(_bytes==0 && _added[95000]*us<=.500001 && (!checkFull || _full[95000]*us<=.500001),
                "producer p95 and allocation budget "+Name);
        }
    }

    internal static void Catalogue(Sc sc)
    {
        sc.Install(18,27);
        using var conn = new CancellationTokenSource();
        var sink = new ClockedRender();
        using var rig = new InstalledPad(false, new MotionSettings(HapticMode.Hd,true,true,100), _=>sink);
        rig.CompleteInstall();
        rig.FrameUntil(()=>{rig.Poll();return rig.Output.AudioOwner!=null;}, "body HD owner");
        using var w = new SoundWorld();
        var hero = rig.World.Hero;
        var remote = Proxy<Hero>();
        var j = Proxy<JumpBeheaded>(); var rj = Proxy<JumpCastlevania>();
        var a = Proxy<AirJumpBeheaded>(); var u = Proxy<AirJumpUppercut>(); var b = Proxy<AirJumpBackflip>();
        var roll = Proxy<DodgeRoll>();
        var audio=Proxy<LevelAudio>(); var ev=Proxy<Ev>(); var group=Proxy<ChannelGroup>(); var channel=Proxy<Channel>();
        var view=Proxy<dc.Viewport>(); s_soundViewport=view;
        w.Value(s_heroLevel!,typeof(Level),"lAudio",audio);
        w.Value(view,typeof(dc.Viewport),"wid",480); w.Value(view,typeof(dc.Viewport),"hei",240);
        w.Value(hero,typeof(Entity),"xr",0d); w.Value(hero,typeof(Entity),"yr",0d);
        w.Value(ev,typeof(Ev),"volume",1d); w.Value<Ev?>(ev,typeof(Ev),"next",null); w.Value<Entity?>(ev,typeof(Ev),"target",null);
        w.Value<dc.String?>(ev,typeof(Ev),"group",null);
        w.Value<HaxeProxy.Runtime.HlFunc<bool>?>(ev,typeof(Ev),"holdCond",null);
        w.Value(group,typeof(ChannelGroup),"mute",false); w.Value(group,typeof(ChannelGroup),"volume",1d);
        var shims = new Harmony("TwinCells.Tests.G10.Body");
        void Stub(MethodInfo method,string name) => shims.Patch(method, prefix:new HarmonyMethod(typeof(DualSenseLiveCases),name));
        Stub(AccessTools.PropertyGetter(typeof(HeroMainSkill),"hero"),nameof(BodyActor));
        Stub(AccessTools.Method(typeof(AirJump),"get_airJumps"),nameof(AirCount));
        Stub(AccessTools.Method(typeof(HeroMainSkill),"isActive"),nameof(Rolling));
        Stub(AccessTools.PropertyGetter(typeof(Entity),"dy"),nameof(Velocity));
        Stub(AccessTools.PropertyGetter(typeof(Entity),"cx"),nameof(BodyX));
        Stub(AccessTools.PropertyGetter(typeof(Entity),"cy"),nameof(BodyY));
        Stub(AccessTools.PropertyGetter(typeof(Entity),"dir"),nameof(BodyFacing));
        try
        {
            var jump=rig.Handler<Hook_JumpBeheaded.hook_normalJump>(); var richter=rig.Handler<Hook_JumpCastlevania.hook_normalJump>();
            var air=rig.Handler<Hook_AirJumpBeheaded.hook_onStart>(); var upper=rig.Handler<Hook_AirJumpUppercut.hook_onStart>();
            var flip=rig.Handler<Hook_AirJumpBackflip.hook_onStart>(); var dodge=rig.Handler<Hook_DodgeRoll.hook_onStart>();
            var grip=rig.Handler<Hook_Hero.hook_commonCliffGrabEffect>(); var request=rig.Handler<Hook_LevelAudio.hook_playEvent>();
            var batch=rig.Handler<Hook_LevelAudio.hook_postUpdate>(); var nominate=rig.Handler<Hook_LevelAudio.hook_getSfxChannelGroup>();
            var admit=rig.Handler<Hook_LevelAudio.hook_canPlaySfxOn>(); var play=rig.Handler<Hook_Sound.hook_play>();
            // Exercise the whole allowlist, including variants in the same family.
            // Load the timed jump last to cover the longest bounded search.
            var (xj,xjc)=w.Upload(rig,"hero","xmas_jump.wav",74);
            var (xj2,xjc2)=w.Upload(rig,"hero","xmas_jump2.wav",75);
            var (xr,xrc)=w.Upload(rig,"hero","xmas_roll.wav",76);
            var (dash,dashClip)=w.Upload(rig,"active","active_feather_dash.wav",77);
            var (ls2,lc2)=w.Upload(rig,"hero","climb2.wav",78);
            var (rs,rc)=w.Upload(rig,"hero","roll.wav",72);
            var (ls,lc)=w.Upload(rig,"hero","climb1.wav",73);
            var (js,jc)=w.Upload(rig,"hero","jump.wav",71);
            var tags=(WeakReference<Sound>[])AccessTools.Field(typeof(DualSenseFeedback),"_sounds").GetValue(rig.Feedback)!;
            WeakReference<Sound> FastTag(Sound sound) => tags[System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(sound)&127];
            var uncaptured=Proxy<Sound>(); // No game file, no upload or entry metadata.
            var owner=rig.Output.AudioOwner!;
            var ring=(MotionRing)AccessTools.Field(typeof(MotionSession),"_catalogue").GetValue(owner)!;
            var settings=AccessTools.Field(typeof(DualSenseOutput),"_motionSettings");
            var ghost=AccessTools.Field(typeof(KingWeaponSupport),"_contextDepth");
            var reference=new MotionMixer();
            long now=rig.Quiet();
            void Time() { rig.At(now+=1000); }
            void Expect(CatalogueCue cue,string label,SoundClip? clip=null)
            {
                if(cue!=CatalogueCue.None)
                {
                    bool got=ring.Take(out var item);
                    sc.True(got && item.Action==cue && item.Epoch==owner.Epoch && item.Stamp==now &&
                        ReferenceEquals(clip,item.Clip) && item.Pan==(cue==CatalogueCue.Roll?-.35f:0),label+" onset/epoch/clip/pan");
                }
                sc.True(!ring.Take(out _),label+" no extra onset");
            }
            Hook_LevelAudio.orig_playEvent requested=(_,_,_,_,_)=>ev;
            Hook_LevelAudio.orig_getSfxChannelGroup lookup=(_,_)=>group;
            Hook_LevelAudio.orig_canPlaySfxOn admitted=static (_,_)=>true, refused=static (_,_)=>false;
            Hook_Sound.orig_play start=(_,_,_,_,_)=>channel;
            Sound playing=js; bool audible=true;
            void Request(Sound res) => request(requested,audio,res,1,null,null!);
            Hook_LevelAudio.orig_postUpdate dispatch=_=>{
                nominate(lookup,audio,ev);
                if(admit(audible?admitted:refused,audio,group)) play(start,playing,false,1,group,null!);
            };
            void Commit(Sound res,bool ok=true) {playing=res;audible=ok;batch(dispatch,audio);}
            var paths=new (string Name,CatalogueCue Cue,Action Fire)[]
            {
                ("JumpBeheaded.normalJump",CatalogueCue.Jump,()=>jump(static _=>{},j)),
                ("JumpCastlevania.normalJump",CatalogueCue.Jump,()=>richter(static _=>{},rj)),
                ("AirJumpBeheaded.onStart",CatalogueCue.AirJump,()=>air(static _=>s_airCount++,a)),
                ("AirJumpUppercut.onStart",CatalogueCue.AirJump,()=>upper(static _=>s_airCount++,u)),
                ("AirJumpBackflip.onStart",CatalogueCue.AirJump,()=>flip(static _=>s_airCount++,b)),
                ("DodgeRoll.onStart",CatalogueCue.Roll,()=>dodge(static _=>{},roll)),
                ("Hero.commonCliffGrabEffect",CatalogueCue.Ledge,()=>grip(static _=>{},s_bodyActor))
            };
            s_velocity=-1; s_rolling=true;
            foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
            {
                rig.Role(role,conn);rig.Poll();rig.Feedback.LocalMovement(hero);rig.Feedback.UpdateSoundView();
                foreach(string mode in new[]{"local","partner","replay","ghost","movement-off"})
                {
                    s_bodyActor=mode=="partner"?remote:hero;
                    InteractionSync.InRemoteHapticAction=mode=="replay";ghost.SetValue(null,mode=="ghost"?1:0);
                    settings.SetValue(rig.Output,new MotionSettings(HapticMode.Hd,mode!="movement-off",true,100));
                    foreach(var p in paths)
                    {
                        Time();p.Fire();
                        Expect(mode=="local"?p.Cue:CatalogueCue.None,$"{role} {mode} {p.Name}");
                    }
                }
                settings.SetValue(rig.Output,new MotionSettings(HapticMode.Hd,true,true,100));
                s_bodyActor=hero;ghost.SetValue(null,0);InteractionSync.InRemoteHapticAction=false;
                foreach(var test in new (CatalogueCue Cue,Sound Sound,SoundClip Clip,Action Fire)[]{
                    (CatalogueCue.Jump,js,jc,()=>jump(_=>Request(js),j)),
                    (CatalogueCue.AirJump,js,jc,()=>air(_=>{s_airCount++;Request(js);},a)),
                    (CatalogueCue.Roll,rs,rc,()=>dodge(_=>Request(rs),roll)),
                    (CatalogueCue.Ledge,ls,lc,()=>grip(_=>Request(ls),hero)),
                    (CatalogueCue.Jump,xj,xjc,()=>jump(_=>Request(xj),j)),
                    (CatalogueCue.AirJump,xj2,xjc2,()=>air(_=>{s_airCount++;Request(xj2);},a)),
                    (CatalogueCue.Roll,xr,xrc,()=>dodge(_=>Request(xr),roll)),
                    (CatalogueCue.Roll,dash,dashClip,()=>dodge(_=>Request(dash),roll)),
                    (CatalogueCue.Ledge,ls2,lc2,()=>grip(_=>Request(ls2),hero))})
                {
                    Time();test.Fire();Expect(CatalogueCue.None,role+" before playback");
                    Commit(test.Sound);Expect(test.Cue,role+" played "+test.Cue,test.Clip);
                    Time();test.Fire();
                    var tag=FastTag(test.Sound);
                    tag.TryGetTarget(out var before);
                    tag.SetTarget(null!);
                    try { Commit(test.Sound);Expect(test.Cue,role+" evicted "+test.Cue,test.Clip); }
                    finally { tag.SetTarget(before!); }
                    Time();test.Fire();Commit(test.Sound,false);Expect(CatalogueCue.None,role+" refused sound");
                }
                Time();jump(_=>Request(uncaptured),j);Expect(CatalogueCue.None,"cold waits for real playback");
                Commit(uncaptured);Expect(CatalogueCue.Jump,"uncaptured sound uses the action waveform once");
                Time();jump(_=>Request(rs),j);Commit(rs);Expect(CatalogueCue.Jump,"wrong family uses synthesis");
                Time();jump(_=>Request(js),j);owner.Reset();Commit(js);Expect(CatalogueCue.None,"old queued sound after reset");
                Time();jump(_=>Request(js),j);
                settings.SetValue(rig.Output,new MotionSettings(HapticMode.Hd,false,true,100));
                Commit(js);Expect(CatalogueCue.None,"movement disabled between request and playback");
                settings.SetValue(rig.Output,new MotionSettings(HapticMode.Hd,true,true,100));
                Time();s_velocity=0;paths[0].Fire();Expect(CatalogueCue.None,"no takeoff");s_velocity=-1;
                Time();air(static _=>{},a);Expect(CatalogueCue.None,"no air jump consumed");
                Time();s_rolling=false;paths[5].Fire();Expect(CatalogueCue.None,"inactive roll");s_rolling=true;
                Time();paths[6].Fire();Expect(CatalogueCue.Ledge,"first confirmed grab");
                paths[6].Fire();Expect(CatalogueCue.None,"duplicate contact inside the 130 ms rate limit");
                Time();Expect(CatalogueCue.None,"holding the same ledge issues no game contact");
                // The pinned producer is called again when a new native grab succeeds. A silent fall between
                // catches has no step, landing, jump or roll to notify the mod that the previous hold ended.
                Time();paths[6].Fire();Expect(CatalogueCue.Ledge,"regrabbing the same cell after a silent fall");
                Time();s_gripX++;paths[6].Fire();Expect(CatalogueCue.Ledge,"another confirmed ledge");
                Time();paths[0].Fire();Expect(CatalogueCue.Jump,"released ledge");paths[6].Fire();Expect(CatalogueCue.Ledge,"grabbed again");
                Time();jump(_=>{s_bodyActor=remote;richter(_=>Request(js),rj);s_bodyActor=hero;},j);
                Expect(CatalogueCue.Jump,"outer local fallback");Commit(js);Expect(CatalogueCue.None,"nested partner sound");
                Time();jump(_=>owner.Reset(),j);Expect(CatalogueCue.None,"generation changed inside action");
                // Real 4-channel writer to memory. Compare every sample to an independently scheduled reference block.
                Time();dodge(_=>Request(rs),roll);Commit(rs);
                reference.Generation(owner.Epoch);
                reference.Start(new(default,1,now,owner.Epoch,rc,HdCue.Catalogue,-.35f,Delay:rc.Trim,Action:CatalogueCue.Roll),100);
                for (int n=0;n<12;n++)sink.Expect(sc,reference,role+" captured roll PCM "+n);
            }
            // Option, death, focus and a full private queue must all cancel without replaying on the new epoch.
            void ResumeWorld()
            {
                rig.FrameUntil(()=>{rig.Poll();return rig.Feedback.LocalMovement(hero)==owner;}, "local body route resumed");
                rig.Barrier();
            }
            Time();s_option=false;paths[0].Fire();Expect(CatalogueCue.None,"Vibrations off");
            s_option=true;ResumeWorld();Time();s_life=0;paths[0].Fire();Expect(CatalogueCue.None,"dead hero");
            s_life=100;ResumeWorld();Time();rig.Pad.Focus=0;paths[0].Fire();Expect(CatalogueCue.None,"unfocused game");
            rig.Pad.Focus=1;ResumeWorld();
            for(int i=0;i<256;i++){Time();paths[0].Fire();}
            Time();paths[0].Fire();
            int queued=0;while(ring.Take(out _))queued++;
            sc.True(queued==256,$"256 admitted jumps in a full independent queue, actual {queued}");
            owner.Reset();Time();paths[0].Fire();Expect(CatalogueCue.Jump,"next epoch still admits a new action");
            // Saturating movement requests cannot occupy any of the 32 C2 candidate slots.
            for(int i=0;i<32;i++)rig.Feedback.QueueSound(ev,js,owner,jc,0,0,1,SoundFamily.Jump,CatalogueCue.Jump);
            rig.Feedback.QueueSound(ev,ls,owner,null,0,0,1,SoundFamily.Step);
            sc.True((int)AccessTools.Field(typeof(DualSenseFeedback),"_pendingCount").GetValue(rig.Feedback)! == 1,
                "32 C2 requests retain their own storage");
            rig.Feedback.EndSoundBatch();
            s_bodyActor=hero;
            // Sample only this test thread on one available logical processor. Restore its original mask on exit.
            // Compare each installed handler with its actual original, measured using identical timing boundaries.
            nint thread = GetCurrentThread();
            int cpu = BenchmarkProcessor();
            nuint previousMask = SetThreadAffinityMask(thread, (nuint)1 << (cpu % (8 * IntPtr.Size)));
            try
            {
                Console.WriteLine($"C3-0 benchmark cpu={cpu} frequency={Stopwatch.Frequency} single_thread={previousMask!=0}");
                var measurements=new List<BodyMeasurement>();
                var accepted=new int[paths.Length];
                Action[] originals = {
                    static ()=>{}, static ()=>{}, static ()=>s_airCount++, static ()=>s_airCount++,
                    static ()=>s_airCount++, static ()=>{}, static ()=>{} };
                void ResetActor(){s_bodyActor=hero;InteractionSync.InRemoteHapticAction=false;Time();}
                for(int index=0;index<paths.Length;index++)
                {
                    var path=paths[index]; int slot=index;
                    void Drain(){if(ring.Take(out var item) && item.Action==path.Cue)accepted[slot]++;}
                    measurements.Add(new(path.Name,path.Fire,originals[index],ResetActor,Drain,checkFull:true));
                }
                Hook_JumpBeheaded.orig_normalJump jumpSfx=_=>Request(js);
                Hook_AirJumpBeheaded.orig_onStart airSfx=_=>{s_airCount++;Request(js);};
                Hook_DodgeRoll.orig_onStart rollSfx=_=>Request(rs);
                Hook_Hero.orig_commonCliffGrabEffect ledgeSfx=_=>Request(ls);
                var withSound=new (string Name,Action Fire,Action Original)[]{
                    ("jump.cached",()=>jump(jumpSfx,j),()=>jumpSfx(j)),
                    ("air.cached",()=>air(airSfx,a),()=>airSfx(a)),
                    ("roll.cached",()=>dodge(rollSfx,roll),()=>rollSfx(roll)),
                    ("ledge.cached",()=>grip(ledgeSfx,hero),()=>ledgeSfx(hero))};
                int requests=0, plays=0;
                void DropSound(){if(rig.Feedback.HasPending(audio))requests++;rig.Feedback.EndSoundBatch();ring.Take(out _);}
                void DrainPlay(){if(ring.Take(out var item) && item.Action==CatalogueCue.Jump)plays++;}
                var candidate=new DualSenseFeedback.PendingSound{Event=ev,Owner=owner,Epoch=owner.Epoch,Family=SoundFamily.Jump,
                    Group=group,Action=CatalogueCue.Jump,Gain=1};
                void PreparePlay(Sound sound){ResetActor();candidate.Sound=sound;candidate.Stamp=now;rig.Feedback.Nominee=candidate;}
                foreach(var test in withSound)measurements.Add(new(test.Name,test.Fire,test.Original,ResetActor,DropSound));
                measurements.Add(new("Sound.play.cached",()=>play(start,js,false,1,group,null!),()=>start(js,false,1,group,null!),
                    ()=>PreparePlay(js),DrainPlay));
                measurements.Add(new("Sound.play.uncaptured",()=>play(start,uncaptured,false,1,group,null!),()=>start(uncaptured,false,1,group,null!),
                    ()=>PreparePlay(uncaptured),DrainPlay));
                measurements.Add(new("jump.remote",paths[0].Fire,originals[0],()=>{ResetActor();s_bodyActor=remote;},static ()=>{}));
                measurements.Add(new("jump.replay",paths[0].Fire,originals[0],()=>{ResetActor();InteractionSync.InRemoteHapticAction=true;},static ()=>{}));
                // Interleave distinct actions throughout the run. A burst of CPU load affects all curves in the same interval.
                long warmed=Stopwatch.GetTimestamp()+3*Stopwatch.Frequency;
                do {foreach(var measure in measurements)measure.Sample(-1);} while(Stopwatch.GetTimestamp()<warmed);
                Array.Clear(accepted);requests=plays=0;
                for(int i=0;i<100000;i++)foreach(var measure in measurements)measure.Sample(i);
                foreach(var measure in measurements)measure.Report(sc);
                for(int i=0;i<paths.Length;i++)sc.True(accepted[i]==100000,paths[i].Name+" exactly 100k actual onsets");
                sc.Equal(400000,requests,"every cached action submitted its game sound event");
                sc.Equal(200000,plays,"every measured Sound.play published its cached clip or fallback");
                var lost=FastTag(js);
                int recovered=0;
                var evicted=new BodyMeasurement("Sound.play.jump-evicted",()=>play(start,js,false,1,group,null!),
                    ()=>start(js,false,1,group,null!),()=>{PreparePlay(js);lost.SetTarget(null!);},
                    ()=>{if(ring.Take(out var item) && item.Action==CatalogueCue.Jump && ReferenceEquals(item.Clip,jc))recovered++;},true);
                for(int i=-3000;i<100000;i++){if(i==0)recovered=0;evicted.Sample(i);}
                evicted.Report(sc);
                sc.Equal(100000,recovered,"every jump retains its exact clip after a fast-tag collision");
                s_bodyActor=hero;InteractionSync.InRemoteHapticAction=false;
            }
            finally { if(previousMask!=0)SetThreadAffinityMask(thread,previousMask); }
            sc.True(rig.Wire.Count==0 && !rig.Feedback.Faulted,"HD actions never wrote to the motor sink");
        }
        finally {shims.UnpatchSelf();InteractionSync.InRemoteHapticAction=false;s_bodyActor=null!;}
    }
}
