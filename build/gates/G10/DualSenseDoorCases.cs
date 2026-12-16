// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using dc;
using dc.en;
using dc.en.inter;
using dc.hxd.res;
using dc.hxd.snd;
using dc.level;
using dc.pr;
using dc.tool.atk;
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
    // A sibling can become busy after preflight. At fixed boundaries, inspect
    // CPU activity only. A change affects the next group, never the group just
    // measured. Keep every original and handler duration, including preemptions.
    // The test thread's initial affinity is restored by each scenario's finally.
    private sealed class HookWindow
    {
        private readonly string _phase;
        internal int Cpu { get; private set; }
        private readonly int _n;
        private readonly ulong _available;
        private readonly ulong[] _core;
        private readonly CpuTimes[] _before, _after, _start;
        private readonly long _time = Stopwatch.GetTimestamp();
        private int _first;
        private bool _ready;

        internal HookWindow(string phase, int cpu)
        {
            _phase = phase;
            Cpu = cpu;
            int count = Environment.ProcessorCount;
            _n = count * System.Runtime.InteropServices.Marshal.SizeOf<CpuTimes>();
            _core = new ulong[count];
            _before = new CpuTimes[count];
            _after = new CpuTimes[count];
            _start = new CpuTimes[count];
            if (count > 64 || cpu >= count || IntPtr.Size != 8) return;
            uint size = 0;
            GetLogicalProcessorInformation(null, ref size);
            var all = new CpuSet[size / System.Runtime.InteropServices.Marshal.SizeOf<CpuSet>()];
            if (!GetLogicalProcessorInformation(all, ref size)) return;
            foreach (var row in all)
                if (row.Relationship == 0)
                    for (int i = 0; i < count; i++)
                        if (((ulong)row.Mask & (1UL << i)) != 0) _core[i] = (ulong)row.Mask;
            using var process = Process.GetCurrentProcess();
            _available = (ulong)process.ProcessorAffinity;
            _ready = NtQuerySystemInformation(8, _before, _n, out int len) == 0 && len == _n;
            Array.Copy(_before, _start, count);
        }

        private long Busy(int i)
        {
            long total = _after[i].Kernel - _before[i].Kernel + _after[i].User - _before[i].User;
            return total - (_after[i].Idle - _before[i].Idle);
        }

        private void Report(int completed)
        {
            for (int i = 0; i < _core.Length; i++)
            {
                if ((_core[Cpu] & (1UL << i)) == 0) continue;
                double total = _after[i].Kernel - _start[i].Kernel + _after[i].User - _start[i].User;
                double busy = total > 0 ? 1 - (_after[i].Idle - _start[i].Idle) / total : 0;
                long ms = (Stopwatch.GetTimestamp() - _time) * 1000 / Stopwatch.Frequency;
                Console.WriteLine(FormattableString.Invariant($"lane_actual phase={_phase} measured_cpu={Cpu} sampled_cpu={i} busy={busy:F3} elapsed_ms={ms} first={_first} count={completed-_first}"));
            }
            _first = completed;
            Array.Copy(_after, _start, _core.Length);
        }

        internal void Check(int completed)
        {
            if (!_ready || completed <= 0 || completed % 500 != 0) return;
            if (NtQuerySystemInformation(8, _after, _n, out int len) != 0 || len != _n) return;
            if (completed == 100000) { Report(completed); return; }
            // Windows accounts CPU time in ticks. Wait for a new observation.
            if (_after[Cpu].Kernel + _after[Cpu].User == _before[Cpu].Kernel + _before[Cpu].User) return;
            bool shared = false;
            ulong occupied = 0;
            for (int i = 0; i < _core.Length; i++)
            {
                if (Busy(i) <= 0) continue;
                occupied |= _core[i];
                if (i != Cpu && _core[i] == _core[Cpu]) shared = true;
            }
            if (shared)
            {
                for (int step = 1; step < _core.Length; step++)
                {
                    int next = (Cpu + step) % _core.Length;
                    if (_core[next] == 0 || _core[next] == _core[Cpu] || (_core[next] & occupied) != 0 ||
                        (_available & (1UL << next)) == 0) continue;
                    if (SetThreadAffinityMask(GetCurrentThread(), (nuint)1 << next) != 0)
                    {
                        Report(completed);
                        Cpu = next;
                    }
                    break;
                }
            }
            Array.Copy(_after, _before, _core.Length);
        }
    }

    private static bool s_closedDoor, s_brokenDoor;
    private static bool DoorClosed(ref bool __result) { __result = s_closedDoor; return false; }
    private static bool DoorBroken(ref bool __result) { __result = s_brokenDoor; return false; }

    internal static void Doors(Sc sc)
    {
        sc.Install(18,27);
        DoorHd(sc);
        DoorFallback(sc, MotionRoute.Motors);
        DoorFallback(sc, MotionRoute.Hd);
    }

    private static void DoorHd(Sc sc)
    {
        using var conn = new CancellationTokenSource();
        var sink = new ClockedRender();
        using var rig = new InstalledPad(false, new MotionSettings(HapticMode.Hd,true,true,100), _ => sink);
        rig.CompleteInstall();
        rig.FrameUntil(() => { rig.Poll(); return rig.Output.AudioOwner != null; }, "door HD owner");
        using var w = new SoundWorld();
        var hero = rig.World.Hero;
        var remote = Proxy<Hero>();
        var door = Proxy<Door>();
        var audio = Proxy<LevelAudio>();
        var ev = Proxy<Ev>(); var group = Proxy<ChannelGroup>(); var channel = Proxy<Channel>();
        var view = Proxy<Viewport>(); s_soundViewport = view;
        w.Value(s_heroLevel!,typeof(Level),"lAudio", audio);
        w.Value(view,typeof(Viewport),"wid",480); w.Value(view,typeof(Viewport),"hei",240);
        w.Value(hero,typeof(Entity),"xr",0d); w.Value(hero,typeof(Entity),"yr",0d);
        w.Value(hero,typeof(Entity),"cx",0); w.Value(hero,typeof(Entity),"cy",0);
        w.Value(door,typeof(Entity),"cx",5); w.Value(door,typeof(Entity),"xr",0d);
        w.Value(ev,typeof(Ev),"volume",1d); w.Value<Ev?>(ev,typeof(Ev),"next",null);
        w.Value<Entity?>(ev,typeof(Ev),"target",null); w.Value<dc.String?>(ev,typeof(Ev),"group",null);
        w.Value<HaxeProxy.Runtime.HlFunc<bool>?>(ev,typeof(Ev),"holdCond",null);
        w.Value(group,typeof(ChannelGroup),"mute",false); w.Value(group,typeof(ChannelGroup),"volume",1d);
        var shim = new Harmony("TwinCells.Tests.G10.DoorState");
        shim.Patch(AccessTools.PropertyGetter(typeof(Door),"_closed"), prefix:new HarmonyMethod(typeof(DualSenseLiveCases),nameof(DoorClosed)));
        shim.Patch(AccessTools.PropertyGetter(typeof(Door),"broken"), prefix:new HarmonyMethod(typeof(DualSenseLiveCases),nameof(DoorBroken)));
        try
        {
            var open = rig.Handler<Hook_Door.hook_onActivate>(); var kick = rig.Handler<Hook_Door.hook_openWithAKick>();
            var hit = rig.Handler<Hook_Entity.hook_applyAttackResult>(); var kill = rig.Handler<Hook_Entity.hook_kill>();
            var damage = rig.Handler<Hook_Door.hook_onDamage>(); var die = rig.Handler<Hook_Door.hook_onDie>();
            var at = rig.Handler<Hook_LevelAudio.hook_playEventAt>(); var batch = rig.Handler<Hook_LevelAudio.hook_postUpdate>();
            var nominate = rig.Handler<Hook_LevelAudio.hook_getSfxChannelGroup>(); var admit = rig.Handler<Hook_LevelAudio.hook_canPlaySfxOn>();
            var play = rig.Handler<Hook_Sound.hook_play>();
            var owner = rig.Output.AudioOwner!;
            var ring = (MotionRing)AccessTools.Field(typeof(MotionSession),"_catalogue").GetValue(owner)!;
            var settings = AccessTools.Field(typeof(DualSenseOutput),"_motionSettings");
            var ghost = AccessTools.Field(typeof(KingWeaponSupport),"_contextDepth");
            var (wood,wc) = w.Upload(rig,"inter","door_open.wav",86);
            var (iron,ic) = w.Upload(rig,"inter","door_iron1.wav",87);
            var (broken,bc) = w.Upload(rig,"inter","door_break.wav",88);
            var (gold,gc) = w.Upload(rig,"inter","door_gold.wav",89);
            var (ethereal,ec) = w.Upload(rig,"active","active_etheral_door_open.wav",90);
            w.Value(door,typeof(Door),"openSfx",wood);
            var cold = Proxy<Sound>(); w.Value<dc.hxd.fs.FileEntry?>(cold, typeof(Sound),"entry",null);
            var loader = Proxy<Loader>(); var resourceType = Proxy<dc.hl.Class>();
            var resolve = rig.Handler<Hook_Loader.hook_loadCache>();
            var breakPath = w.Name("sfx/inter/door_break.wav"); var wrongPath=w.Name("sfx/inter/door_lock1.wav");
            Hook_Loader.orig_loadCache fromCache = (_,_,_)=>broken;
            void ResolveBreak() => resolve(fromCache,loader,breakPath,resourceType);
            var atk = rig.World.Attack; var other = Proxy<AttackData>();
            var level = s_heroLevel!;
            var exception = new InvalidOperationException("test-original");
            long now = rig.Quiet();
            void Reset() { rig.At(now+=500); s_closedDoor=true; s_brokenDoor=false; s_weaponOwner=hero; }
            void Expect(CatalogueCue cue, string label, SoundClip? clip=null)
            {
                if (cue != CatalogueCue.None)
                {
                    bool ok = ring.Take(out var item);
                    sc.True(ok && item.Action==cue && item.Stamp==now && item.Epoch==owner.Epoch &&
                        item.Pan==.5f && ReferenceEquals(item.Clip,clip), label+" expected "+cue);
                }
                sc.True(!ring.Take(out _),label+" queue drained");
            }
            Hook_Door.orig_onActivate opened = static (_,_,_)=>s_closedDoor=false;
            Hook_Door.orig_openWithAKick kicked = static (_,_)=>s_closedDoor=false;
            Hook_Door.orig_onDie died = static _=>{s_brokenDoor=true;s_closedDoor=false;};
            Hook_Door.orig_onDamage damaged = static (_,_)=>{};
            Hook_LevelAudio.orig_playEventAt issued = (_,_,_,_,_,_,_)=>ev;
            void Request(Sound res) => at(issued,audio,res,120,0,1,null,null!);
            void Commit(Sound res,bool ok=true,bool hasChannel=true) => batch(_=>{
                nominate((_,_)=>group,audio,ev);
                if (admit((_,_)=>ok,audio,group))
                    play((_,_,_,_,_)=>hasChannel?channel:null!,res,false,1,group,null!);
            },audio);
            void Die() => die(died,door);
            void Damage(AttackData a) => damage(damaged,door,a);
            Hook_Entity.orig_applyAttackResult lethal = (_,a)=>{Damage(a);Die();};
            var model = new MotionMixer();
            foreach (var role in new[]{ NetRole.None, NetRole.Host, NetRole.Client })
            {
                rig.Role(role,conn);rig.Poll();rig.Feedback.LocalMovement(hero);rig.Feedback.UpdateSoundView();
                foreach (var (sound,clip) in new[]{(wood,wc),(iron,ic),(gold,gc),(ethereal,ec)})
                {
                    w.Value(door,typeof(Door),"openSfx",sound);
                    foreach (bool kicking in new[]{false,true})
                    {
                        Reset();
                        if(kicking) kick((_,_)=>{s_closedDoor=false;Request(sound);},door,hero);
                        else open((_,_,_)=>{s_closedDoor=false;Request(sound);},door,hero,false);
                        Expect(CatalogueCue.None,role+" waits for the channel");
                        Commit(sound);Expect(kicking?CatalogueCue.DoorKick:CatalogueCue.DoorOpen,role+" live door resource",clip);
                    }
                }
                // Another upload may displace the direct-mapped tag after this door event was requested.
                w.Value(door,typeof(Door),"openSfx",wood);
                Reset();open((_,_,_)=>{s_closedDoor=false;Request(wood);},door,hero,false);
                var tags=(WeakReference<Sound>[])AccessTools.Field(typeof(DualSenseFeedback),"_sounds").GetValue(rig.Feedback)!;
                tags[System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(wood)&127].SetTarget(null!);
                Commit(wood);Expect(CatalogueCue.DoorOpen,"cached resource after front-slot collision",wc);
                w.Value(door,typeof(Door),"openSfx",cold);
                Reset();open((_,_,_)=>{s_closedDoor=false;Request(cold);},door,hero,false);
                Commit(cold);Expect(CatalogueCue.DoorOpen,"cold actual sound uses synthesized latch");
                w.Value(door,typeof(Door),"openSfx",wood);
                Reset();hit((_,a)=>{Damage(a);die(d=>{died(d);ResolveBreak();Request(broken);},door);},door,atk);
                Expect(CatalogueCue.None,"break waits for its channel");Commit(broken);Expect(CatalogueCue.DoorBreak,"played break",bc);
                Reset();hit((_,a)=>{Damage(a);die(d=>{died(d);resolve(fromCache,loader,wrongPath,resourceType);Request(broken);},door);},door,atk);
                Expect(CatalogueCue.DoorBreak,"unrelated loader path leaves confirmed break synthetic");
                Commit(broken);Expect(CatalogueCue.None,"unrelated sound cannot publish a second break");
                Reset();open((_,_,_)=>{s_closedDoor=false;Request(wood);},door,hero,false);
                Commit(wood,false);Expect(CatalogueCue.None,"channel denied");
                Reset();kick((_,_)=>{s_closedDoor=false;Request(wood);},door,hero);
                Commit(wood,true,false);Expect(CatalogueCue.None,"null channel");
                Reset();open((_,_,_)=>{s_closedDoor=false;Request(wood);},door,hero,false);
                owner.Reset();Commit(wood);Expect(CatalogueCue.None,"stale event");
                Reset();open(static (_,_,_)=>{},door,hero,false);Expect(CatalogueCue.None,"locked");
                Reset();open(opened,door,remote,false);Expect(CatalogueCue.None,"partner opening");
                Reset();kick(kicked,door,remote);Expect(CatalogueCue.None,"partner kicking");
                Reset();open((_,_,_)=>kick(kicked,door,hero),door,hero,false);Expect(CatalogueCue.DoorKick,"kick wins");
                Reset();open((_,_,_)=>kick(kicked,door,remote),door,hero,false);Expect(CatalogueCue.None,"nested partner wins");
                Reset();kick((_,_)=>kill(_=>Die(),door),door,hero);Expect(CatalogueCue.DoorBreak,"broken kick replaces kick");
                Reset();hit(lethal,door,atk);Expect(CatalogueCue.DoorBreak,"lethal local attack");
                Reset();s_weaponOwner=remote;hit(lethal,door,atk);Expect(CatalogueCue.None,"remote attack");
                Reset();hit((_,a)=>Damage(a),door,atk);kill(_=>Die(),door);Expect(CatalogueCue.None,"independent kill in same tick");
                Reset();hit((_,a)=>Damage(a),door,atk);rig.At(now+=32);kill(_=>Die(),door);Expect(CatalogueCue.None,"later independent kill");
                Reset();hit((_,a)=>{Damage(a);kill(_=>Die(),door);},door,atk);Expect(CatalogueCue.None,"nested independent kill");
                Reset();hit((_,_)=>Die(),door,atk);Expect(CatalogueCue.None,"missing damage");
                Reset();hit((_,_)=>{Damage(other);Die();},door,atk);Expect(CatalogueCue.None,"wrong attack");
                Reset();hit((_,a)=>{Damage(a);hit((_,_)=>die(static _=>{},door),hero,a);Die();},door,atk);
                Expect(CatalogueCue.DoorBreak,"restore outer hit after unrelated target");
                Reset();try {hit((_,a)=>{Damage(a);throw exception;},door,atk);}catch(InvalidOperationException ex)when(ex==exception){}
                kill(_=>Die(),door);Expect(CatalogueCue.None,"exception clears hit");
                Reset();hit((_,a)=>{Damage(a);kick((_,_)=>Die(),door,remote);},door,atk);Expect(CatalogueCue.None,"nested remote kick");
                Reset();hit((_,a)=>{Damage(a);open((_,_,_)=>Die(),door,remote,false);},door,atk);Expect(CatalogueCue.None,"nested remote open");
                Reset();Die();Expect(CatalogueCue.None,"unattributed death");
                Reset();hit((_,a)=>{Damage(a);s_weaponOwner=remote;hit(lethal,door,a);},door,atk);Expect(CatalogueCue.None,"nested remote damage");
                Reset();hit((_,a)=>{Damage(a);Die();Die();},door,atk);Expect(CatalogueCue.DoorBreak,"one death per object life");
                Reset();hit((_,a)=>{Damage(a);die(d=>{died(d);Die();},door);},door,atk);
                Expect(CatalogueCue.DoorBreak,"nested duplicate death preserves the outer confirmed break");
                Reset();InteractionSync.InRemoteHapticAction=true;
                try {open(opened,door,hero,false);s_closedDoor=true;kick(kicked,door,hero);hit(lethal,door,atk);}
                finally {InteractionSync.InRemoteHapticAction=false;} Expect(CatalogueCue.None,"network replay");
                Reset();ghost.SetValue(null,1);try {open(opened,door,hero,false);s_closedDoor=true;kick(kicked,door,hero);hit(lethal,door,atk);}
                finally {ghost.SetValue(null,0);}Expect(CatalogueCue.None,"ghost action");
                Reset();s_heroLevel=Proxy<Level>();try{kick(kicked,door,hero);}finally{s_heroLevel=level;}
                Expect(CatalogueCue.None,"different door level");
                Reset();settings.SetValue(rig.Output,new MotionSettings(HapticMode.Hd,true,false,100));
                open(opened,door,hero,false);s_closedDoor=true;kick(kicked,door,hero);hit(lethal,door,atk);
                Expect(CatalogueCue.None,"environment disabled");
                settings.SetValue(rig.Output,new MotionSettings(HapticMode.Hd,false,true,100));
                Reset();kick(kicked,door,hero);Expect(CatalogueCue.DoorKick,"environment independent of movement");
                settings.SetValue(rig.Output,new MotionSettings(HapticMode.Hd,true,true,100));
                Reset();s_option=false;open(opened,door,hero,false);Expect(CatalogueCue.None,"Vibrations off");
                s_option=true;
                Reset();rig.Pad.Focus=0;kick(kicked,door,hero);Expect(CatalogueCue.None,"lost foreground");
                rig.Pad.Focus=1;rig.Settle();rig.Poll();rig.Feedback.UpdateSoundView();
                Reset();open((_,_,_)=>{s_closedDoor=false;Request(wood);},door,hero,false);
                Commit(wood);
                model.Generation(owner.Epoch);
                model.Start(new(default,1,now,owner.Epoch,wc,HdCue.Catalogue,.5f,Delay:wc.Trim,Action:CatalogueCue.DoorOpen),100);
                for(int n=0;n<12;n++)sink.Expect(sc,model,role+" positioned door PCM "+n);
            }

            // Include the complete lethal attack, the accepted positional sound, and its later publication.
            var samples = new List<BodyMeasurement>();
            var totals = new List<(string Name, int[] Count, bool Starts)>();
            void Measure(string name, Action raw, Action fire, bool starts, Action? prepare=null, Action? cleanup=null)
            {
                var count = new int[1];
                void Drain(){if(ring.Take(out _)) count[0]++;cleanup?.Invoke();}
                samples.Add(new(name,fire,raw,prepare??Reset,Drain,checkFull:true));
                totals.Add((name,count,starts));
            }
            Hook_Entity.orig_applyAttackResult emptyHit=static (_,_)=>{};
            Hook_Entity.orig_kill emptyKill=static _=>{};
            Measure("Door.onActivate",()=>opened(door,hero,false),()=>open(opened,door,hero,false),true);
            Measure("Door.openWithAKick",()=>kicked(door,hero),()=>kick(kicked,door,hero),true);
            Measure("Entity.applyAttackResult.nondoor",()=>emptyHit(hero,atk),()=>hit(emptyHit,hero,atk),false);
            Measure("Entity.kill",()=>emptyKill(door),()=>kill(emptyKill,door),false);
            Measure("Loader.loadCache.idle",()=>fromCache(loader,breakPath,resourceType),ResolveBreak,false);
            Measure("Door.onDamage",()=>damaged(door,atk),()=>damage(damaged,door,atk),false);
            Measure("Door.onDie.standalone",()=>died(door),Die,false);
            Measure("Door.lethal-chain",()=>{damaged(door,atk);died(door);},()=>hit(lethal,door,atk),true);
            int queued=0;
            Hook_Door.orig_onActivate withSfx=(_,_,_)=>{s_closedDoor=false;Request(wood);};
            Measure("Door.onActivate.sound",()=>withSfx(door,hero,false),()=>open(withSfx,door,hero,false),false,cleanup:()=>{
                if(rig.Feedback.HasPending(audio))queued++;rig.Feedback.EndSoundBatch();});
            int cpu=BenchmarkProcessor(); nint thread=GetCurrentThread(); nuint mask=SetThreadAffinityMask(thread,(nuint)1<<(cpu%(8*IntPtr.Size)));
            try
            {
                long until=Stopwatch.GetTimestamp()+Stopwatch.Frequency*2;
                do{foreach(var m in samples)m.Sample(-1);}while(Stopwatch.GetTimestamp()<until);
                foreach(var t in totals)t.Count[0]=0;
                queued=0;
                var outerWindow=new HookWindow("outer",cpu);
                for(int n=0;n<100000;n++)
                {
                    foreach(var m in samples)m.Sample(n);
                    outerWindow.Check(n+1);
                }
                foreach(var m in samples)m.Report(sc);

                // Time inner callbacks under the real caller's active witness, outside its setup and cleanup.
                int index=0, deaths=0, played=0, positioned=0;
                var damageSample=new BodyMeasurement("Door.onDamage.local",()=>damage(damaged,door,atk),
                    ()=>damaged(door,atk),Reset,()=>{},true);
                var deathSample=new BodyMeasurement("Door.onDie.local",Die,()=>died(door),Reset,
                    ()=>{if(ring.Take(out var item) && item.Action==CatalogueCue.DoorBreak)deaths++;},true);
                var pointSample=new BodyMeasurement("LevelAudio.playEventAt.door",()=>Request(wood),
                    ()=>issued(audio,wood,120,0,1,null,null!),()=>{},()=>{},true);
                Hook_Sound.orig_play start=(_,_,_,_,_)=>channel;
                var tag=new DualSenseFeedback.PendingSound{Sound=wood,Group=group,Owner=owner,Epoch=owner.Epoch,
                    Action=CatalogueCue.DoorOpen,Family=SoundFamily.DoorOpen,Gain=1,Pan=.5f};
                var playSample=new BodyMeasurement("Sound.play.door",()=>play(start,wood,false,1,group,null!),
                    ()=>start(wood,false,1,group,null!),()=>{Reset();tag.Stamp=now;rig.Feedback.Nominee=tag;},
                    ()=>{if(ring.Take(out var item) && ReferenceEquals(item.Clip,wc))played++;},true);
                Hook_Entity.orig_applyAttackResult timeDamage=(_,_)=>damageSample.Sample(index);
                Hook_Entity.orig_applyAttackResult timeDie=(_,a)=>{Damage(a);deathSample.Sample(index);};
                Hook_Door.orig_onActivate timePoint=(_,_,_)=>{s_closedDoor=false;pointSample.Sample(index);};
                // The caller and its individual inner callbacks run separate 100k windows. Release the
                // outer lane before choosing a quiet physical core for the inner windows under other builds.
                if (mask!=0) SetThreadAffinityMask(thread,mask);
                int innerCpu=BenchmarkProcessor();
                mask=SetThreadAffinityMask(thread,(nuint)1<<(innerCpu%(8*IntPtr.Size)));
                void InnerSample()
                {
                    Reset();hit(timeDamage,door,atk);
                    Reset();hit(timeDie,door,atk);
                    Reset();open(timePoint,door,hero,false);
                    if(rig.Feedback.HasPending(audio))positioned++;
                    rig.Feedback.EndSoundBatch();
                    playSample.Sample(index);
                }
                index=-1;
                long warmEnd=Stopwatch.GetTimestamp()+Stopwatch.Frequency;
                do { InnerSample(); } while(Stopwatch.GetTimestamp()<warmEnd);
                deaths=played=positioned=0;
                var innerWindow=new HookWindow("inner",innerCpu);
                for(index=0;index<100000;index++) { InnerSample(); innerWindow.Check(index+1); }
                var tags=(WeakReference<Sound>[])AccessTools.Field(typeof(DualSenseFeedback),"_sounds").GetValue(rig.Feedback)!;
                int woodSlot=System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(wood)&127, recovered=0;
                var afterEviction=new BodyMeasurement("Sound.play.door-evicted",()=>play(start,wood,false,1,group,null!),
                    ()=>start(wood,false,1,group,null!),()=>{Reset();tag.Stamp=now;rig.Feedback.Nominee=tag;tags[woodSlot].SetTarget(null!);},
                    ()=>{if(ring.Take(out var item) && ReferenceEquals(item.Clip,wc))recovered++;},true);
                for(index=-3000;index<100000;index++){if(index==0)recovered=0;afterEviction.Sample(index);}
                afterEviction.Report(sc);
                sc.Equal(100000,recovered,"positive clip identity on every front-slot eviction");
                int breakSlot=System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(broken)&127;
                var breakPoint=new BodyMeasurement("LevelAudio.playEventAt.break-uncached",()=>Request(broken),
                    ()=>issued(audio,broken,120,0,1,null,null!),()=>tags[breakSlot].SetTarget(null!),()=>{},true);
                var loaderSample=new BodyMeasurement("Loader.loadCache.local-break",ResolveBreak,
                    ()=>fromCache(loader,breakPath,resourceType),()=>{},()=>{},true);
                Hook_Door.orig_onDie timedBreak=d=>{died(d);loaderSample.Sample(index);breakPoint.Sample(index);};
                Hook_Entity.orig_applyAttackResult timeBreak=(_,a)=>{Damage(a);die(timedBreak,door);};
                int recordedBreaks=0;
                for(index=-3000;index<100000;index++)
                {
                    if(index==0)recordedBreaks=0;
                    Reset();hit(timeBreak,door,atk);
                    if(rig.Feedback.HasPending(audio))recordedBreaks++;
                    rig.Feedback.EndSoundBatch();
                }
                breakPoint.Report(sc);loaderSample.Report(sc);
                sc.Equal(100000,recordedBreaks,"every cold break tagged its actual positional request");
                damageSample.Report(sc);deathSample.Report(sc);pointSample.Report(sc);playSample.Report(sc);
                sc.True(deaths==100000 && played==100000 && positioned==100000,"every individually timed active callback delivered");
                foreach(var t in totals)sc.Equal(t.Starts?100000:0,t.Count[0],t.Name+" measured onsets");
                sc.Equal(100000,queued,"each measured positional sound queued");
            }
            finally{if(mask!=0)SetThreadAffinityMask(thread,mask);}
            sc.True(rig.Wire.Count==0 && !rig.Feedback.Faulted,"HD doors never call SDL rumble");
        }
        finally {shim.UnpatchSelf();InteractionSync.InRemoteHapticAction=false;}
    }
    private static void DoorFallback(Sc sc, MotionRoute route)
    {
        using var conn=new CancellationTokenSource();
        bool hd=route==MotionRoute.Hd;
        var settings=new MotionSettings(hd ? HapticMode.Hd : HapticMode.Motors,false,true,100);
        if(hd) settings=settings with { Sound=settings.Sound with { Enabled=false } };
        var sink=new ClockedRender();
        using var rig=new InstalledPad(false,settings,hd ? _=>sink : null);
        rig.CompleteInstall();
        var hero=rig.World.Hero;var door=Proxy<Door>();
        var shim=new Harmony("TwinCells.Tests.G10.DoorMotorState");
        shim.Patch(AccessTools.PropertyGetter(typeof(Door),"_closed"),prefix:new HarmonyMethod(typeof(DualSenseLiveCases),nameof(DoorClosed)));
        shim.Patch(AccessTools.PropertyGetter(typeof(Door),"broken"),prefix:new HarmonyMethod(typeof(DualSenseLiveCases),nameof(DoorBroken)));
        try
        {
            var open=rig.Handler<Hook_Door.hook_onActivate>();var kick=rig.Handler<Hook_Door.hook_openWithAKick>();
            var die=rig.Handler<Hook_Door.hook_onDie>();
            foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
            {
                rig.Role(role,conn);rig.Settle();
                rig.FrameUntil(()=>{rig.Poll();return rig.Output.ActionSession(CatalogueCue.DoorOpen)?.Route==route;},"door fallback route "+route);
                sc.True(!OwnerHandlers.ContainsKey(typeof(Hook_Loader.hook_loadCache)),role+" fallback omits the sound loader");
                MotionRing? ring=hd ? (MotionRing)AccessTools.Field(typeof(MotionSession),"_catalogue").GetValue(rig.Output.AudioOwner)! : null;
                foreach(var cue in new[]{CatalogueCue.DoorOpen,CatalogueCue.DoorKick,CatalogueCue.DoorBreak})
                {
                    long now=rig.Quiet();s_closedDoor=true;s_brokenDoor=false;
                    switch(cue)
                    {
                        case CatalogueCue.DoorOpen: open(static (_,_,_)=>s_closedDoor=false,door,hero,false);break;
                        case CatalogueCue.DoorKick: kick(static (_,_)=>s_closedDoor=false,door,hero);break;
                        default:kick((d,_)=>die(static _=>{s_closedDoor=false;s_brokenDoor=true;},d),door,hero);break;
                    }
                    if(ring!=null)
                    {
                        sc.True(ring.Take(out var item) && item.Action==cue && item.Clip==null && item.Stamp==now &&
                            !ring.Take(out _), role+" sound-disabled HD waveform "+cue);
                        sc.True(!rig.Wire.Any(w=>!w.Pulse.IsSilent), role+" HD-only ownership "+cue);
                        continue;
                    }
                    bool started=SpinWait.SpinUntil(()=>rig.Wire.Any(w=>!w.Pulse.IsSilent),3000);
                    var starts=rig.Wire.Where(w=>!w.Pulse.IsSilent).ToArray();
                    sc.True(started && starts.Length==1 && starts[0].At==now && starts[0].Pulse==CatalogueHaptics.Motor(cue,1),
                        role+" environment-only motor "+cue);
                }
            }
        }
        finally{shim.UnpatchSelf();}
    }

}
