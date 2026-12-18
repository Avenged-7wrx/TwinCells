// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Threading;
using dc.en;
using dc.hxd.res;
using dc.hxd.snd;
using dc.hxd.fmt.pak;
using dc.level;
using dc.pr;
using dc.tool;
using dc.tool.skill;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using HarmonyLib;
using TwinCells.Platform.Haptics;
using Ev = dc.level._LevelAudio.Event;
using File = dc.hxd.fmt.pak.File;
using Buffer = dc.hxd.snd.Buffer;
using Mob = dc.en.Mob;
using Hero = dc.en.Hero;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    // Real generated getters read HashLink memory. This fixture substitutes a small typed object graph.
    private sealed class SoundWorld : IDisposable
    {
        private readonly Harmony _mock = new("TwinCells.Tests.G10.SoundWorld");
        private readonly List<nint> _allocations = new();
        private readonly List<Action> _clear = new();
        // A fake reference property must behave like a field, including
        // reference identity, updates by the original and a default on miss.
        // Keep List growth and lookup helpers out of the measured getter.
        // Primitive offsets and ColdUploadGraph's real proxy reads are unchanged.
        private sealed class PropertyValues<T>
        {
            internal (object Owner,T Value)[] Items = Array.Empty<(object,T)>();
            internal void Set(object instance, T value)
            {
                for (int i = 0; i < Items.Length; i++)
                    if (ReferenceEquals(instance, Items[i].Owner)) { Items[i].Value = value; return; }
                Array.Resize(ref Items, Items.Length+1);
                Items[^1] = (instance,value);
            }
        }
        private static class Values<T>
        {
            internal static readonly Dictionary<MethodBase,int> Getters = new();
            internal static PropertyValues<T>?[] Fields = Array.Empty<PropertyValues<T>?>();
            internal static int Add()
            {
                int slot=Array.IndexOf(Fields,null);
                if(slot<0)
                {
                    slot=Fields.Length;
                    Array.Resize(ref Fields,slot+1);
                }
                Fields[slot]=new();
                return slot;
            }
            internal static T Read(int slot, object instance)
            {
                var items=Fields[slot]!.Items;
                for(int i=0;i<items.Length;i++)
                    if(ReferenceEquals(instance,items[i].Owner)) return items[i].Value;
                return default!;
            }
        }
        private static readonly Dictionary<MethodBase, DynamicMethod> Prefixes = new();
        private static DynamicMethod GetterPrefix(MethodBase original) => Prefixes[original];
        internal Action CachedFill = null!;
        internal Action<T> Writer<T>(object instance,Type type,string property,T initial)
        {
            Value(instance,type,property,initial);
            var getter=AccessTools.PropertyGetter(type,property);
            var field=Values<T>.Fields[Values<T>.Getters[AccessTools.DeclaredMethod(getter.DeclaringType,getter.Name)]]!;
            return value=>field.Set(instance,value);
        }
        internal void Value<T>(object instance, Type type, string name, T value, bool method = false)
        {
            MethodInfo getter = method ? AccessTools.Method(type,name) : AccessTools.PropertyGetter(type,name);
            getter = AccessTools.DeclaredMethod(getter.DeclaringType,getter.Name);
            var map = Values<T>.Getters;
            if (!map.TryGetValue(getter, out int slot))
            {
                slot = Values<T>.Add();
                map.Add(getter, slot);
                _clear.Add(() => { map.Remove(getter); Values<T>.Fields[slot] = null; });
                var prefix = new DynamicMethod("sound_" + getter.Name, typeof(bool),
                    new[] { typeof(object), typeof(T).MakeByRefType() }, typeof(SoundWorld), true);
                prefix.DefineParameter(1, ParameterAttributes.None, "__instance");
                prefix.DefineParameter(2, ParameterAttributes.None, "__result");
                var il = prefix.GetILGenerator();
                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, slot); il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, AccessTools.Method(typeof(Values<T>), "Read"));
                il.Emit(OpCodes.Stobj, typeof(T)); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ret);
                Prefixes[getter] = prefix;
                _mock.Patch(getter, prefix: new HarmonyMethod(typeof(SoundWorld), nameof(GetterPrefix)));
            }
            Values<T>.Fields[slot]!.Set(instance, value);
        }
        internal Action<T> Setter<T>(object instance, Type type, string name, T initial)
        {
            Value(instance, type, name, initial);
            var getter = AccessTools.PropertyGetter(type, name);
            var values = Values<T>.Fields[Values<T>.Getters[getter]]!;
            return value => values.Set(instance, value);
        }

        internal dc.String Name(string text)
        {
            var name = Proxy<dc.String>();
            nint address = Marshal.StringToHGlobalUni(text);
            _allocations.Add(address);
            Value(name,typeof(dc.String),"bytes",address);
            Value(name,typeof(dc.String),"length",text.Length);
            return name;
        }
        internal (Sound, SoundClip) Upload(InstalledPad rig, string directory, string leaf, int id, Action<Sound>? beforeRetry = null)
        {
            var m = rig.Output.AudioOwner!;
            var raw = new short[26460];
            for (int i=0;i<raw.Length;i++) raw[i]=(short)(16000*Math.Sin(i*(id+.1)*.025)*Math.Exp(-i/2700d));
            var pinned = GCHandle.Alloc(raw,GCHandleType.Pinned);
            try
            {
                var root = Proxy<PakEntry>(); var dir = Proxy<PakEntry>(); var file = Proxy<PakEntry>();
                var data = Proxy<File>(); var sound = Proxy<Sound>(); var buf = Proxy<Buffer>();
                var manager = Proxy<Manager>(); var bytes = Proxy<dc.haxe.io.Bytes>(); var format = Proxy<SampleFormat.I16>();
                Value(file,typeof(PakEntry),"parent",dir); Value(dir,typeof(PakEntry),"parent",root);
                Value(root,typeof(PakEntry),"name",Name("sfx")); Value(dir,typeof(PakEntry),"name",Name(directory));
                Value(file,typeof(PakEntry),"name",Name(leaf)); Value(file,typeof(PakEntry),"file",data);
                Value(data,typeof(File),"dataPosition",id); Value(data,typeof(File),"checksum",id);
                Value<dc.hxd.fs.FileEntry>(sound,typeof(Sound),"entry",file); Value(buf,typeof(Buffer),"sound",sound);
                Value(manager,typeof(Manager),"cachedBytes",bytes); Value<SampleFormat>(manager,typeof(Manager),"targetFormat",format);
                Value(manager,typeof(Manager),"targetChannels",1); Value(buf,typeof(Buffer),"sampleRate",44100);
                Value(buf,typeof(Buffer),"samples",raw.Length); Value(bytes,typeof(dc.haxe.io.Bytes),"length",raw.Length*2);
                Value(bytes,typeof(dc.haxe.io.Bytes),"b",pinned.AddrOfPinnedObject());
                var fill = rig.Handler<Hook_Manager.hook_fillSoundBuffer>();
                CachedFill = () => fill(static (_,_,_,_)=>{},manager,buf,null!,default);
                long key = ((long)id<<32)|(uint)id;
                if (beforeRetry != null)
                {
                    // First normal upload cannot supply the advertised PCM prefix. Publish no clip.
                    Value(bytes,typeof(dc.haxe.io.Bytes),"length",raw.Length * 2 - 1);
                    CachedFill();
                    if (m.Bank!.Find(key) != null) throw new Exception("incomplete upload accepted");
                    beforeRetry(sound);
                    Value(bytes,typeof(dc.haxe.io.Bytes),"length",raw.Length * 2);
                }
                if (!SpinWait.SpinUntil(() => {
                    if (m.Bank!.Find(key) != null) return true;
                    if (m.Bank.Available) CachedFill();
                    return false;
                },4000)) throw new TimeoutException("upload "+leaf);
                return (sound,m.Bank!.Find(key)!);
            }
            finally { pinned.Free(); }
        }
        [DllImport("kernel32")]
        private static extern uint GetCurrentProcessorNumber();
        [DllImport("kernel32")]
        private static extern bool QueryThreadCycleTime(nint thread, out ulong cycles);

        // WinNT.h PERFORMANCE_DATA v1. The unused tail holds 16 hardware counters (none requested).
        [StructLayout(LayoutKind.Explicit, Size=288)]
        private struct DispatchData
        {
            [FieldOffset(0)] internal ushort Size;
            [FieldOffset(2)] internal byte Version;
            [FieldOffset(4)] internal uint Switches;
            [FieldOffset(8)] internal ulong WaitReasons;
        }
        [DllImport("kernel32")]
        private static extern uint EnableThreadProfiling(nint thread, uint flags, ulong counters, out nint handle);
        [DllImport("kernel32")]
        private static extern uint ReadThreadProfilingData(nint handle, uint flags, ref DispatchData data);
        [DllImport("kernel32")]
        private static extern uint DisableThreadProfiling(nint handle);

        private static bool SchedulingEvidence(bool profiled, uint switches, ulong reasons) =>
            profiled && switches != 0 && reasons == (1UL << 31);

        private static bool Preempted(bool profiled, uint switches, ulong reasons, ulong cycles, double limit) =>
            SchedulingEvidence(profiled, switches, reasons) && cycles > 0 && cycles <= limit;

        private const int UploadP95LimitUs = 225;
        private const int UploadOutlierUs = 300;

        // 256 wall samples, including interruptions. p98 (rank 251) is just outside
        // the four permitted preemptions. Still publish the raw p99 and maximum.
        // Every slow call needs positive, dispatcher-only evidence and a normal
        // thread-work budget. Even a proven descheduling must stay below 6 ms.
        private static bool UploadTail(double p95, double p98, double maximum, int outliers, int unexplained = 0) =>
            p95 <= UploadP95LimitUs && p98 < 270 && maximum < 6000 && outliers <= 4 && unexplained == 0;

        internal void MeasureColdUpload(Sc sc, InstalledPad rig)
        {
            var bank = rig.Output.AudioOwner!.Bank!;
            var root = Proxy<PakEntry>(); var dir = Proxy<PakEntry>(); var entry = Proxy<PakEntry>();
            var file = Proxy<File>(); var sound = Proxy<Sound>(); var buf = Proxy<Buffer>();
            var manager = Proxy<Manager>(); var bytes = Proxy<dc.haxe.io.Bytes>(); var format = Proxy<SampleFormat.F32>();
            const int size = 2 * SoundBank.SnapshotBytes;
            var storage = new byte[size]; // Silence leaves no clip in the cache.
            var pin = GCHandle.Alloc(storage, GCHandleType.Pinned);
            nint dispatchHandle=0;
            try
            {
                // The real proxy getters below use an offline backing object. No native VM is loaded.
                _mock.UnpatchSelf();
                using var graph=new ColdUploadGraph(rig.World);
                graph.Link(entry,typeof(PakEntry),"parent",dir);graph.Link(dir,typeof(PakEntry),"parent",root);
                graph.Link(root,typeof(PakEntry),"name",graph.Name("sfx"));graph.Link(dir,typeof(PakEntry),"name",graph.Name("weapon"));
                graph.Link(entry,typeof(PakEntry),"name",graph.Name("hit_broadsword.wav"));graph.Link(entry,typeof(PakEntry),"file",file);
                graph.Int(file,typeof(File),"dataPosition",99);var checksum=graph.Int(file,typeof(File),"checksum",113);
                graph.Link(sound,typeof(Sound),"entry",entry);graph.Link(buf,typeof(Buffer),"sound",sound);
                graph.Link(manager,typeof(Manager),"cachedBytes",bytes);graph.Link(manager,typeof(Manager),"targetFormat",format);
                graph.Int(manager,typeof(Manager),"targetChannels",2);graph.Int(buf,typeof(Buffer),"sampleRate",48000);
                graph.Int(buf,typeof(Buffer),"samples",size/8);graph.Int(bytes,typeof(dc.haxe.io.Bytes),"length",size);
                graph.Pointer(bytes,typeof(dc.haxe.io.Bytes),"b",pin.AddrOfPinnedObject());
                sc.True(ReferenceEquals(buf.sound,sound) && ReferenceEquals(sound.entry,entry) && ReferenceEquals(entry.file,file) &&
                    ReferenceEquals(entry.parent,dir) && ReferenceEquals(dir.parent,root) && file.checksum==113 &&
                    bytes.b==pin.AddrOfPinnedObject() && ReferenceEquals(manager.cachedBytes,bytes) && ReferenceEquals(manager.targetFormat,format) &&
                    buf.samples==size/8 && buf.sampleRate==48000 && bytes.length==size && manager.targetChannels==2,
                    "pinned proxy getters return the stored native integers, pointers and managed wrappers");
                var fill = rig.Handler<Hook_Manager.hook_fillSoundBuffer>();
                Hook_Manager.orig_fillSoundBuffer original = static (_,_,_,_)=>{};
                var weak = (WeakReference<Sound>[])AccessTools.Field(typeof(DualSenseFeedback),"_sounds").GetValue(rig.Feedback);
                int slot = RuntimeHelpers.GetHashCode(sound) & 127;
                var ticks = new long[256];
                var work = new ulong[ticks.Length]; var migrated = new bool[ticks.Length]; var pauseTicks = new long[ticks.Length];
                var switches = new uint[ticks.Length]; var reasons = new ulong[ticks.Length];
                var perMicrosecond = new double[ticks.Length];
                nint thread = GetCurrentThread();
                bool hasCycles = OperatingSystem.IsWindows() && QueryThreadCycleTime(thread, out _);
                var dispatch = new DispatchData { Size=288, Version=1 };
                bool hasDispatch = hasCycles && EnableThreadProfiling(thread,1,0,out dispatchHandle)==0;
                var profiled = new bool[ticks.Length];
                int accepted = 0;
                long allocated = 0;
                for (int i = -24; i < ticks.Length; i++)
                {
                    if (!SpinWait.SpinUntil(()=>bank.Available,2000)) throw new TimeoutException("cold upload worker");
                    Marshal.WriteInt32(checksum,i+1000);
                    weak[slot].SetTarget(null!);
                    ulong beginCycles=0, endCycles=0;
                    uint processor = hasCycles ? GetCurrentProcessorNumber() : 0;
                    long gc = GC.GetTotalPauseDuration().Ticks;
                    // Reading dispatch data clears interval wait reasons. Discard waits for the worker outside the callback.
                    bool readDispatch=hasDispatch && ReadThreadProfilingData(dispatchHandle,1,ref dispatch)==0;
                    uint beforeSwitches=dispatch.Switches;
                    if (hasCycles) QueryThreadCycleTime(thread, out beginCycles);
                    long before = GC.GetAllocatedBytesForCurrentThread(), t = Stopwatch.GetTimestamp();
                    fill(original,manager,buf,null!,default);
                    long elapsed = Stopwatch.GetTimestamp()-t;
                    long bytesUsed = GC.GetAllocatedBytesForCurrentThread()-before;
                    if (hasCycles) QueryThreadCycleTime(thread, out endCycles);
                    readDispatch=readDispatch && ReadThreadProfilingData(dispatchHandle,1,ref dispatch)==0;
                    if (i >= 0)
                    {
                        allocated += bytesUsed; ticks[i] = elapsed; work[i] = endCycles - beginCycles;
                        migrated[i] = hasCycles && processor != GetCurrentProcessorNumber();
                        pauseTicks[i] = GC.GetTotalPauseDuration().Ticks-gc;
                        profiled[i]=readDispatch; switches[i]=dispatch.Switches-beforeSwitches; reasons[i]=dispatch.WaitReasons;
                    }
                    if (Volatile.Read(ref LastCapture(bank)) == ((99L << 32) | (uint)(i+1000)))
                    {
                        if (i >= 0) accepted++;
                    }
                    else if (!bank.Available) throw new InvalidOperationException("skipped snapshot retained its buffer");
                }
                double us = 1e6 / Stopwatch.Frequency;
                // Calibrate against the same thread's short, uninterrupted calls. Cycles are corroborating
                // evidence only. A GC pause alone cannot excuse any wall outlier.
                int references = 0;
                for (int i=0; i<ticks.Length; i++)
                    if (work[i]>0 && ticks[i]*us is >= 4 and <= UploadP95LimitUs && !migrated[i] && pauseTicks[i]==0 && (!profiled[i] || switches[i]==0))
                        perMicrosecond[references++] = work[i] / (ticks[i]*us);
                Array.Sort(perMicrosecond,0,references);
                double cycleLimit = references < 64 ? 0 : UploadP95LimitUs * perMicrosecond[references/2];
                int outliers=0, unexplained=0;
                for (int i=0; i<ticks.Length; i++)
                {
                    if (ticks[i]*us < UploadOutlierUs) continue;
                    outliers++;
                    double gcUs=pauseTicks[i]*.1;
                    bool scheduled=Preempted(profiled[i],switches[i],reasons[i],work[i],cycleLimit);
                    if (!scheduled) unexplained++;
                    Console.WriteLine(FormattableString.Invariant($"C2 upload outlier sample={i} wall_us={ticks[i]*us:F3} cycles={work[i]} migrated={migrated[i]} gc_us={gcUs:F1} switches={switches[i]} wait_reasons=0x{reasons[i]:X} profiled={profiled[i]} dispatcher_only_under_budget={scheduled}"));
                }
                Array.Sort(ticks);
                double p95 = ticks[243] * us, p98 = ticks[250] * us, p99 = ticks[253] * us, maximum = ticks[^1] * us;
                Console.WriteLine(FormattableString.Invariant($"C2 cold upload hook copied={SoundBank.SnapshotBytes} n={ticks.Length} accepted={accepted} skipped={ticks.Length-accepted} p50_us={ticks[128]*us:F3} p95_us={p95:F3} p98_us={p98:F3} p99_us={p99:F3} max_us={maximum:F3} over{UploadOutlierUs}={outliers} unexplained={unexplained} cycle_limit={cycleLimit:F0} dispatch={hasDispatch} reference_n={references} bytes={allocated}"));
                sc.True(accepted >= ticks.Length/2 && allocated == 0 && UploadTail(p95, p98, maximum, outliers, unexplained),
                    "64 KiB first upload acceptance, allocation and wall-time tail");
                sc.True(UploadTail(144,195,480,4) && UploadTail(156.3,249,4597.5,3) &&
                    !UploadTail(138,210,300,1,1) && !UploadTail(138,210,480,5) &&
                    !UploadTail(138,210,6000,1) && !UploadTail(240,255,276,0) && !UploadTail(138,270,420,3),
                    "unexplained, frequent, severe or broad upload delays fail independently");
                sc.True(Preempted(true,1,1UL<<31,102240,283333) &&
                    !Preempted(true,1,1UL<<31,0,283333) && !Preempted(true,1,1UL<<31,283334,283333) &&
                    !Preempted(true,1,1UL<<31,1,0) && !Preempted(false,1,1UL<<31,10,20) &&
                    !Preempted(true,1,0x10,10,20) && !Preempted(true,1,1UL<<37,10,20),
                    "no absent counters, large CPU work, sleep or wrapper waits may excuse wall outliers");
                sc.True(SchedulingEvidence(true,1,1UL<<31) && !SchedulingEvidence(true,1,0x10) &&
                    !SchedulingEvidence(true,1,0x80000040) && !SchedulingEvidence(true,1,1UL << 37) && !SchedulingEvidence(true,0,0) && !SchedulingEvidence(false,1,1UL<<31),
                    "a sleeping, waiting or uninterrupted slow callback stays unexplained");

                if (!SpinWait.SpinUntil(()=>bank.Available,2000)) throw new TimeoutException("post-measurement sound worker");
                const int blockedChecksum=194096;
                Marshal.WriteInt32(checksum,blockedChecksum);
                weak[slot].SetTarget(null!);
                var blocked=graph.HoldWrapperWriter(sound,()=>fill(original,manager,buf,null!,default));
                bool published=Volatile.Read(ref LastCapture(bank))==((99L<<32)|(uint)blockedChecksum);
                Console.WriteLine(FormattableString.Invariant($"C2 actual proxy writer queued={blocked.Queued} subsequent_fields={blocked.Reads} published={published} wall_us={blocked.Microseconds:F1}"));
                sc.True(blocked.Queued && blocked.Reads==0 && !published && bank.Available,
                    "expired first proxy read starts no metadata walk or snapshot");
                // Stop even if a later proxy, not the initial Buffer.sound, was the blocked object.
                weak[slot].SetTarget(null!);
                var metadata=graph.HoldWrapperWriter(entry,()=>fill(original,manager,buf,null!,default));
                published=Volatile.Read(ref LastCapture(bank))==((99L<<32)|(uint)blockedChecksum);
                Console.WriteLine(FormattableString.Invariant($"C2 actual metadata writer queued={metadata.Queued} subsequent_fields={metadata.Reads} published={published} wall_us={metadata.Microseconds:F1}"));
                sc.True(metadata.Queued && metadata.Reads==0 && !published && bank.Available,
                    "expired entry getter starts no file, parent or snapshot read");

            }
            finally { if(dispatchHandle!=0) DisableThreadProfiling(dispatchHandle); pin.Free(); }
        }
        public void Dispose()
        {
            _mock.UnpatchSelf();
            Prefixes.Clear();
            s_soundViewport=null;
            foreach(var clear in _clear) clear();
            foreach(var address in _allocations) Marshal.FreeHGlobal(address);
        }
    }

    internal static void SoundHaptics(Sc sc)
    {
        sc.Install(18,27);
        using var conn = new CancellationTokenSource();
        var sink = new ClockedRender();
        using var rig = new InstalledPad(false,new MotionSettings(HapticMode.Hd,true,true,100),_=>sink);
        rig.CompleteInstall();
        rig.FrameUntil(()=>{rig.Poll();return rig.Output.AudioOwner != null;},"HD owner");
        rig.Feedback.UpdateSoundView();
        using var w = new SoundWorld();
        var (stepSound,stepClip)=w.Upload(rig,"hero","step_pipe_wet5.wav",1);
        var (landSound,landClip)=w.Upload(rig,"hero","land.wav",2);
        var (hitSound,hitClip)=w.Upload(rig,"weapon","hit_broadsword.wav",3);
        var (blastSound,blastClip)=w.Upload(rig,"active","active_grenade_explo.wav",4);
        var level=s_heroLevel!;var audio=Proxy<LevelAudio>();var group=Proxy<ChannelGroup>();var channel=Proxy<Channel>();
        var hero=rig.World.Hero;var remote=Proxy<Hero>();var ev=Proxy<Ev>();var nested=Proxy<Ev>();
        var grenade=Proxy<Grenade>();var mob=Proxy<Mob>();var view=Proxy<dc.Viewport>();var skill=Proxy<WeaponSkill>();
        w.Value(level,typeof(Level),"lAudio",audio);s_soundViewport=view;
        w.Value(view,typeof(dc.Viewport),"wid",480);w.Value(view,typeof(dc.Viewport),"hei",240);
        w.Value(group,typeof(ChannelGroup),"mute",false);w.Value(group,typeof(ChannelGroup),"volume",1d);
        w.Value(ev,typeof(Ev),"volume",1d); w.Value<dc.Entity?>(ev,typeof(Ev),"target",null);
        w.Value<HaxeProxy.Runtime.HlFunc<bool>?>(ev,typeof(Ev),"holdCond",null);w.Value<Ev?>(ev,typeof(Ev),"next",null);
        w.Value<dc.String?>(ev,typeof(Ev),"group",null);
        w.Value(hero,typeof(Hero),"isPlayingRunAnim",true,true);w.Value(remote,typeof(Hero),"isPlayingRunAnim",true,true);
        w.Value(hero,typeof(dc.Entity),"cx",0); w.Value(hero,typeof(dc.Entity),"cy",0);
        w.Value(hero,typeof(dc.Entity),"xr",0d);w.Value(hero,typeof(dc.Entity),"yr",0d);
        w.Value(mob,typeof(dc.Entity),"cx",5);w.Value(grenade,typeof(dc.Entity),"isOnScreen",true);
        w.Value<dc.Entity>(grenade,typeof(dc.Entity),"parent",hero); w.Value(grenade,typeof(Grenade),"explodeSound",blastSound);
        w.Value(s_weapon!,typeof(Weapon),"disableSounds",false);w.Value(s_weapon!,typeof(Weapon),"customSoundManagement",false);
        w.Value(s_weapon!,typeof(Weapon),"get_curSkill",skill,true);w.Value(skill,typeof(OldSkill),"sfxHit",hitSound);
        w.Value<dc.Entity>(rig.World.Attack,typeof(dc.tool.atk.AttackData),"carrier",mob);
        var step=rig.Handler<Hook_Hero.hook_playStepSound>();var land=rig.Handler<Hook_Hero.hook_onLand>();
        var request=rig.Handler<Hook_LevelAudio.hook_playEvent>();var point=rig.Handler<Hook_LevelAudio.hook_playEventAt>();
        var tick=rig.Handler<dc.en.Hook_Grenade.hook_fixedUpdate>();var batch=rig.Handler<Hook_LevelAudio.hook_postUpdate>();
        var nominate=rig.Handler<Hook_LevelAudio.hook_getSfxChannelGroup>();var accept=rig.Handler<Hook_LevelAudio.hook_canPlaySfxOn>();
        var play=rig.Handler<Hook_Sound.hook_play>();var hit=rig.Handler<dc.en.Hook_Mob.hook_beforeTryToPreventDeath>();
        var damage=rig.Handler<Hook_Hero.hook_applyAttackResult>();var hurt=rig.Handler<Hook_Hero.hook_damageFeedback>();
        void Request(Sound res, Ev? current=null) => request((_,_,_,_,_)=>current??ev,audio,res,1,null,null!);
        void Commit(Sound res,bool ok=true) => batch(_=>{
            nominate((_,_)=>group,audio,ev);
            if(accept((_,_)=>ok,audio,group)) play((_,_,_,_,_)=>channel,res,null,1,group,null!);
        },audio);
        var model=new MotionMixer();
        var marker=AccessTools.Field(typeof(KingWeaponSupport),"_contextDepth");
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            rig.Role(role,conn);rig.Poll();
            var m=rig.Output.AudioOwner!;
            // Prime the connection generation before registering a pending event.
            rig.Feedback.LocalMovement(hero);
            rig.Feedback.UpdateSoundView();
            long now=rig.Quiet(); m.Reset();model.Generation(m.Epoch);
            void Time() {now+=250;rig.At(now);}
            void Expect(string label,MotionEvent? expected=null)
            {
                if(expected.HasValue) model.Start(expected.Value,100);
                sink.Expect(sc,model,role+" "+label);
            }
            int combatStarts = 0;
            void Shot(HdCue kind,MotorPulse pulse,float pan=0,SoundClip? clip=null)
            { combatStarts++; Expect(kind.ToString(),new(default,1,now,m.Epoch,clip,kind,pan,pulse,clip?.Trim??0)); }
            step(_=>Request(stepSound),remote); Commit(stepSound);
            marker.SetValue(null,1); try {step(_=>Request(stepSound),hero);Commit(stepSound);}finally{marker.SetValue(null,0);}
            step(_=>Request(stepSound),hero); Commit(stepSound,false);
            w.Value(ev,typeof(Ev),"next",nested);step(_=>Request(stepSound),hero);Commit(stepSound);
            w.Value<Ev?>(ev,typeof(Ev),"next",null);
            Expect("foreign, replay, declined and grouped requests");
            for(int i=0;i<2;i++)
            {
                Time();step(_=>Request(stepSound),hero);Commit(stepSound);
                Expect("actual step",new(i==0?MotionCue.LeftStep:MotionCue.RightStep,0,now,m.Epoch,stepClip,
                    Pan:i==0?-1:1,Delay:stepClip.Trim));
            }
            Time();
            step(_=>Request(stepSound),hero);
            step(_=>Request(stepSound,nested),hero);
            w.Value(ev,typeof(Ev),"next",nested);
            w.Value<Ev?>(nested,typeof(Ev),"next",null);
            Commit(stepSound);
            Expect("two local contacts in one admitted group, left",new(MotionCue.LeftStep,0,now,m.Epoch,stepClip,Pan:-1,Delay:stepClip.Trim));
            Expect("two local contacts in one admitted group, right",new(MotionCue.RightStep,0,now,m.Epoch,stepClip,Pan:1,Delay:stepClip.Trim));
            w.Value<Ev?>(ev,typeof(Ev),"next",null);
            Time();land((h,_)=>{ Request(landSound);step(_=>Request(stepSound,nested),h);},hero,1.5);Commit(landSound);
            Expect("one centred landing",new(MotionCue.Landing,1,now,m.Epoch,landClip,Delay:landClip.Trim));
            var cache=(IDictionary)AccessTools.Field(typeof(DualSenseFeedback),"_weaponFeedback").GetValue(rig.Feedback);
            var traits=AccessTools.Inner(typeof(DualSenseFeedback),"WeaponFeedback");
            var noBow=Enum.Parse(AccessTools.Inner(typeof(DualSenseFeedback),"BowKind"),"None");
            foreach(var weight in new[]{HitWeight.Fast,HitWeight.Ordinary,HitWeight.Heavy})
            {
                Time();cache[s_weapon!]=Activator.CreateInstance(traits,weight,noBow);
                hit((_,_,_)=>{},mob,rig.World.Attack,1);
                Shot(HdCue.Hit,MotorPulse.Dealt(weight,false),.5f,hitClip);
            }
            Time();s_life=100;int originals=rig.Originals;
            damage((h,a)=>{s_life-=5;hurt((_,_,_)=>rig.Stock(.2,.15),h,a,.05);},hero,rig.World.Attack);
            Shot(HdCue.Damage,MotorPulse.Hurt(5,100),.5f);
            sc.Equal(originals,rig.Originals,"HD absorbs nested stock original");
            Time();tick(g=>point((_,_,_,_,_,_,_)=>ev,audio,blastSound,120,0,1,null,null!),grenade);Commit(blastSound);
            Expect("distance-scaled grenade",new(default,.25f,now,m.Epoch,blastClip,HdCue.Explosion,.5f,Delay:blastClip.Trim));
            Time();w.Value<dc.Entity>(grenade,typeof(dc.Entity),"parent",remote);
            tick(g=>point((_,_,_,_,_,_,_)=>ev,audio,blastSound,120,0,1,null,null!),grenade);Commit(blastSound);
            w.Value<dc.Entity>(grenade,typeof(dc.Entity),"parent",hero);
            tick(g=>point((_,_,_,_,_,_,_)=>ev,audio,blastSound,900,0,1,null,null!),grenade);Commit(blastSound);
            Expect("foreign and distant grenade");
            var policy=(VibrationPolicy)AccessTools.Field(typeof(DualSenseFeedback),"_vibration").GetValue(rig.Feedback);
            policy.Reset();Time();policy.BeginDraw();policy.DrawProgress(.25);DualSenseHooks.Frame(.016);
            Shot(HdCue.Draw,MotorPulse.Draw(.25));
            Time();policy.Released();DualSenseHooks.Frame(.016);Shot(HdCue.Release,new(15000,54000,26));
            foreach(var life in new[]{LifeFeedback.Downed,LifeFeedback.Revived})
            {
                Time();policy.Life(life);DualSenseHooks.Frame(.016);
                Shot(HdCue.Life,life==LifeFeedback.Downed?new(62000,23000,100):new(11000,39000,45));
                Time();DualSenseHooks.Frame(.016);
                Shot(HdCue.Life,life==LifeFeedback.Downed?new(47000,10000,150):new(19000,50000,65));
            }
            Time();rig.Stock(.5,.08);Shot(HdCue.Stock,new(32767,32767,80));
            if (role == NetRole.Client)
            {
                Time();
                var (again, recovered) = w.Upload(rig,"hero","step_wood1.wav",12,missing => {
                    step(_=>Request(missing),hero); Commit(missing);
                    Expect("missed snapshot uses calibrated fallback",new(MotionCue.LeftStep,0,now,m.Epoch));
                });
                Time(); step(_=>Request(again),hero); Commit(again);
                Expect("next normal upload supplies captured clip",new(MotionCue.RightStep,0,now,m.Epoch,recovered,Pan:1,Delay:recovered.Trim));
                Time(); step(_=>Request(again),hero); Time(); Commit(again);
                Expect("late playback cannot replay the original contact");
                Time();
                w.Upload(rig,"active","small_explo.wav",13,missing => {
                    w.Value(grenade,typeof(Grenade),"explodeSound",missing);
                    tick(g=>point((_,_,_,_,_,_,_)=>ev,audio,missing,120,0,1,null,null!),grenade);Commit(missing);
                    Expect("uncaptured whitelisted grenade retains C2 silence");
                });
                w.Value(grenade,typeof(Grenade),"explodeSound",blastSound);
            }
            rig.Barrier();
            sc.True(rig.Wire.IsEmpty && rig.Pad.NativeStarts==0 && rig.Originals==originals && rig.Leaves==0,
                role+" zero SDL rumble calls, stops, native starts and original leaves");
            Console.WriteLine($"C2 combat role={role} SDL={rig.Wire.Count} native={rig.Pad.NativeStarts} leaves={rig.Leaves} starts={combatStarts}");
        }
        rig.Feedback.EndCoverage();
        rig.Feedback.EndCoverage();
        rig.Barrier();
        sc.True(SpinWait.SpinUntil(() => System.Linq.Enumerable.Any(rig.Pad.Log,s => s.Contains("clip coverage")),2000), "coverage worker flushed");
        var coverage = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(rig.Pad.Log, s => s.Contains("clip coverage")));
        sc.True(coverage.Length == 1 && coverage[0].Contains("captured=26 fallback=1 silent=1"),
            "one level receipt, only admitted local sounds and confirmed whitelisted hits: "+string.Join("|",coverage));
        Console.WriteLine("C2FIX "+string.Join("|",coverage));
        var owner=rig.Output.AudioOwner!;
        var ring=PcmRing(owner);
        var pending=new DualSenseFeedback.PendingSound { Event=ev, Sound=stepSound, Owner=owner, Clip=stepClip,
            Epoch=owner.Epoch, Family=SoundFamily.Step, Group=group };
        void Queue() => rig.Feedback.QueueSound(ev,stepSound,owner,stepClip,0,0,1);
        void Clear() => rig.Feedback.EndSoundBatch();
        Hook_LevelAudio.orig_playEvent ask = (_,_,_,_,_)=>ev;
        Hook_LevelAudio.orig_playEventAt askAt = (_,_,_,_,_,_,_)=>ev;
        Hook_Grenade.orig_fixedUpdate detonate = _=>point(askAt,audio,blastSound,120,0,1,null,null!);
        Hook_Sound.orig_play start = (_,_,_,_,_)=>channel;
        Cost(sc,"fillSoundBuffer.cached",w.CachedFill);
        Cost(sc,"playEvent",()=>request(ask,audio,stepSound,1,null,null!));
        Cost(sc,"fixedUpdate.idle",()=>tick(static _=>{},grenade));
        Cost(sc,"playEventAt.with-grenade",()=>tick(detonate,grenade),null,Clear);
        Cost(sc,"postUpdate.pending",()=>batch(static _=>{},audio),Queue);
        Cost(sc,"getSfxChannelGroup.pending",()=>nominate((_,_)=>group,audio,ev),
            ()=>{ Queue(); rig.Feedback.Committing=audio; },Clear);
        var worldPending=pending;
        worldPending.Sound=blastSound; worldPending.Clip=null; worldPending.Family=SoundFamily.Explosion;
        Cost(sc,"canPlaySfxOn.grenade",()=>accept(static (_,_)=>true,audio,group),()=>rig.Feedback.Nominee=worldPending,Clear);
        Cost(sc,"Sound.play.accepted",()=>play(start,stepSound,null,1,group,null!),
            ()=>{ rig.At(rig.Pad.Now+150); pending.Stamp=owner.Now; rig.Feedback.Nominee=pending; },()=>ring.Take(out _));
        // Use the same quiet physical-core selection as the catalogue fixture. Only the measuring
        // caller is pinned; the real converter continues at its ordinary background priority.
        nint caller=GetCurrentThread();
        int cpu=BenchmarkProcessor();
        nuint previousMask=SetThreadAffinityMask(caller,(nuint)1 << (cpu % (8*IntPtr.Size)));
        try
        {
            Console.WriteLine($"C2 cold upload timing cpu={cpu} pinned={previousMask!=0}");
            w.MeasureColdUpload(sc,rig);
        }
        finally { if (previousMask!=0) SetThreadAffinityMask(caller,previousMask); }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field,Name="_key")]
    private static extern ref long LastCapture(SoundBank bank);

    [UnsafeAccessor(UnsafeAccessorKind.Field,Name="_pcm")]
    private static extern ref MotionRing PcmRing(MotionSession session);

    private static void Cost(Sc sc, string name, Action fire, Action? prepare=null, Action? finish=null)
    {
        var ticks=new long[100000];
        long warmUntil=Stopwatch.GetTimestamp()+Stopwatch.Frequency/8;
        do { for(int i=0;i<1000;i++) {prepare?.Invoke();fire();finish?.Invoke();} }
        while(Stopwatch.GetTimestamp()<warmUntil);
        long bytes=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<ticks.Length;i++)
        {
            prepare?.Invoke();
            long start=Stopwatch.GetTimestamp();
            fire();
            ticks[i]=Stopwatch.GetTimestamp()-start;
            finish?.Invoke();
        }
        bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
        Array.Sort(ticks);
        double us=1e6/Stopwatch.Frequency;
        Console.WriteLine($"C2 hook={name} n={ticks.Length} p50_us={ticks[50000]*us:F3} p95_us={ticks[95000]*us:F3} p99_us={ticks[99000]*us:F3} bytes={bytes}");
        sc.True(bytes==0 && ticks[95000]*us<=2.0,"producer budget "+name);
    }
}
