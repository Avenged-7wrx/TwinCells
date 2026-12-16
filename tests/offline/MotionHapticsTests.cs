// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static class MotionHapticsTests
{
    public static void TestMovementSettings(TestContext context)
    {
        string[] names = ["TC_DUALSENSE_HAPTICS", "TC_DUALSENSE_MOVEMENT", "TC_DUALSENSE_ENVIRONMENT"];
        var saved = Array.ConvertAll(names, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in names) Environment.SetEnvironmentVariable(key, null);
            Equal(new MotionSettings(HapticMode.Auto, true, true, 75), MotionSettings.Read(75), "auto defaults and overall intensity");
            Environment.SetEnvironmentVariable(names[0], "hd"); Environment.SetEnvironmentVariable(names[2], "0");
            Equal(new MotionSettings(HapticMode.Hd, true, false, 50), MotionSettings.Read(50), "device mode and category independence");
            Environment.SetEnvironmentVariable(names[0], "motors"); Environment.SetEnvironmentVariable(names[1], "0");
            Equal(new MotionSettings(HapticMode.Motors, false, false, 0), MotionSettings.Read(0), "both categories off");
        }
        finally { for (int i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], saved[i]); }
    }

    public static void TestExactEndpointAndMixFormat(TestContext context)
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        MotionEndpoint one = new("A", a, true, true), two = new("B", b, true, true);
        Equal("B", MotionEndpoints.Match(b, [one, two]), "two Sony pads select only the chosen HID container");
        Equal(null, MotionEndpoints.Match(Guid.Empty, [one with { Container = Guid.Empty }]), "no empty GUID match");
        Equal(null, MotionEndpoints.Match(a, [one, two with { Container = a }]), "ambiguous container");
        Equal(null, MotionEndpoints.Match(a, [one with { Render = false }, two]), "capture excluded");
        Equal(null, MotionEndpoints.Match(a, [one with { Active = false }]), "inactive render");
        var watch = new MotionWasapi.Watch("B");
        watch.OnDefaultDeviceChanged(0, 0, "A"); watch.OnDefaultDeviceChanged(1, 0, "B");
        True(!watch.Lost, "unrelated render default or capture default cannot reroute the private client");
        watch.OnDefaultDeviceChanged(0, 1, "b");
        True(watch.Lost, "retire when target becomes a game default");
        watch = new MotionWasapi.Watch("B"); watch.OnSessionCreated(0);
        True(!watch.MayWrite && watch.TakeSessionChange() && !watch.TakeSessionChange(), "new session gates the next block until inspected");
        watch.OnStateChanged(0); watch.OnStateChanged(2);
        True(watch.MayWrite, "inactive and expired inventory sessions allow HD");
        watch.OnStateChanged(1);
        True(watch.Lost && !watch.MayWrite, "activation of an already-enumerated game session retires HD");
        watch.OnStateChanged(0);
        True(watch.Lost, "session becoming inactive does not undo retirement");
        nint w = Marshal.AllocCoTaskMem(40);
        try
        {
            Marshal.WriteInt16(w, 0, -2); Marshal.WriteInt16(w, 2, 4); Marshal.WriteInt32(w, 4, 48000);
            Marshal.WriteInt32(w, 8, 768000); Marshal.WriteInt16(w, 12, 16); Marshal.WriteInt16(w, 14, 32);
            Marshal.WriteInt16(w, 16, 22); Marshal.WriteInt16(w, 18, 32); Marshal.WriteInt32(w, 20, 0x33);
            Marshal.StructureToPtr(new Guid("00000003-0000-0010-8000-00aa00389b71"), w + 24, false);
            True(MotionEndpoints.Format(w), "exact probed format");
            Marshal.WriteInt32(w, 20, 0xf); True(!MotionEndpoints.Format(w), "wrong channel mask");
            Marshal.WriteInt32(w, 20, 0x33); Marshal.WriteInt16(w, 2, 2); True(!MotionEndpoints.Format(w), "stereo");
            Marshal.WriteInt16(w, 2, 4); Marshal.WriteInt32(w, 4, 44100); True(!MotionEndpoints.Format(w), "resampling forbidden");
            Marshal.WriteInt32(w, 4, 48000); Marshal.WriteInt16(w, 24, 1); True(!MotionEndpoints.Format(w), "integer PCM");
        }
        finally { Marshal.FreeCoTaskMem(w); }
    }

    private sealed class BrokenSink : IMotionSink
    {
        internal readonly ManualResetEventSlim Inside = new(), Release = new();
        internal bool Disposed;
        public int Available() => 480;
        public void Write(float[] block, int count, MotionSession owner, int epoch)
        {
            Inside.Set(); Release.Wait();
            throw new COMException("device invalidated mid-buffer", unchecked((int)0x88890004));
        }
        public void Dispose() => Disposed = true;
    }

    public static void TestOwnershipFailureAndHungExit(TestContext context)
    {
        long now = 100;
        int switches = 0;
        void Log(string line) { if (line.Contains("movement=motors reason=")) Interlocked.Increment(ref switches); }
        var session = new MotionSession(1, 100, () => now);
        var sink = new BrokenSink();
        session.Open("fake USB", _ => sink, () => true, Log);
        True(sink.Inside.Wait(3000), "worker blocked with a render buffer");
        session.Step(); session.Land(1.5);
        True(!session.TakeMotor(out _), "no parallel motor ownership");
        sink.Release.Set();
        True(SpinWait.SpinUntil(() => Volatile.Read(ref switches) == 1, 3000), "exactly one switch");
        True(sink.Disposed && !session.TakeMotor(out _), "previous stream released and no PCM replay");
        now = 300; session.Step();
        True(session.TakeMotor(out var e) && e.Cue == MotionCue.LeftStep && !session.TakeMotor(out _), "fresh fallback event only, new left/right phase");
        session.Close();
        var busy = new MotionSession(2, 100, () => now);
        busy.Open("busy", _ => throw new COMException("busy"), () => true, Log);
        True(SpinWait.SpinUntil(() => Volatile.Read(ref switches) == 2, 3000), "busy switches exactly once");
        busy.Close();
        var hung = new MotionSession(3, 100, () => now);
        var stuck = new BrokenSink();
        hung.Open("hung", _ => stuck, () => true, Log);
        True(stuck.Inside.Wait(3000), "driver owns outstanding buffer");
        var clock = Stopwatch.StartNew(); hung.Close(); clock.Stop();
        True(clock.ElapsedMilliseconds < 100 && hung.Route == MotionRoute.Closed && !hung.BlockCurrent(0), "bounded exit retires driver ownership");
        stuck.Release.Set();
        True(SpinWait.SpinUntil(() => Volatile.Read(ref stuck.Disposed), 3000), "late return cleans up");
        Equal(2, switches, "closed worker cannot arm motors");
    }

    public static void TestOpenRefusalDiagnostic(TestContext context)
    {
        foreach (bool empty in new[] { false, true })
        {
            var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var m = new MotionSession(3, 100, () => 10);
            m.Open("memory", _ => empty ? null : throw new InvalidOperationException("test route refusal"), () => true, messages.Enqueue);
            True(SpinWait.SpinUntil(() => messages.Count == 1, 3000), "worker logged reason and fallback");
            string[] lines = messages.ToArray();
            True(lines.Length == 1 && lines[0].StartsWith("id=3 movement=motors reason=") &&
                lines[0].EndsWith(empty ? "HD opener returned no sink" : "test route refusal"), "one diagnostic per failed open");
            m.Close();
        }
    }

    public static void TestMotorProfilesRatesAndGeneration(TestContext context)
    {
        long now = 100;
        var session = new MotionSession(3, 50, () => now);
        session.Open(null, null, () => true, _ => { });
        session.Step(); session.Step(); session.Land(1);
        True(session.TakeMotor(out var first) && first.Cue == MotionCue.LeftStep, "one light start");
        Equal(new MotorPulse(16000, 11000, 52), first.Motor(50), "scale once");
        True(session.TakeMotor(out var second) && second.Cue == MotionCue.RightStep, "distinct feet with the same clock tick");
        Equal(new MotorPulse(32000,22000,52), first.Motor(100), "left motor band");
        Equal(new MotorPulse(22000,32000,52), second.Motor(100), "right motor band");
        foreach (int shift in new[] {8,9})
        {
            var l = first.Motor(100); var r = second.Motor(100);
            True((l.Low >> shift) == (r.High >> shift) && (l.High >> shift) == (r.Low >> shift) &&
                (r.Low >> shift) > 0 && l.DurationMs == r.DurationMs, "both grips stay driven after SDL improved and legacy quantization");
        }
        True(session.TakeMotor(out var landing) && landing.Cue == MotionCue.Landing, "landing is independent");
        for (int i = 0; i < 80; i++)
        {
            now += i % 2 == 0 ? 70 : 90;
            session.Step();
            True(session.TakeMotor(out var step) && step.Cue == (i % 2 == 0 ? MotionCue.LeftStep : MotionCue.RightStep), "all fast contacts in phase");
        }
        now += 125; session.Land(double.NaN); session.Land(double.PositiveInfinity); session.Land(-1); session.Land(0);
        True(!session.TakeMotor(out _), "invalid heights");
        session.Land(.15);
        True(session.TakeMotor(out var low) && Math.Abs(low.Weight - .1f) < .00001, "low fall");
        now += 100; session.Land(100); True(session.TakeMotor(out var high) && high.Weight == 1 && high.Motor(50).Low > low.Motor(50).Low, "clamped high fall");
        Equal(new MotorPulse(32000,23000,65), (high with { Weight=0 }).Motor(100), "lowest landing");
        Equal(new MotorPulse(58000,45000,100), high.Motor(100), "highest landing");
        now += 125; session.Step(); session.Reset(); True(!session.TakeMotor(out _), "queued movement retired");
        session.Step(); now += MotionSession.MaxAgeMs;
        True(session.TakeMotor(out _), "fresh at the boundary");
        session.Step(); now += MotionSession.MaxAgeMs + 1;
        True(!session.TakeMotor(out _), "stalled receiver discards late cues");
        session.Close();
        using var waiting = new ManualResetEventSlim();
        using var ready = new ManualResetEventSlim();
        var opening = new MotionSession(4, 100, () => now);
        opening.Open("fake USB", _ => { waiting.Set(); ready.Wait(); return null; }, () => true, _ => { });
        try
        {
            True(waiting.Wait(3000), "worker blocked before first route selection");
            for (int i = 0; i < 600; i++) opening.Step();
            True(!opening.TakeMotor(out _), "no motor writes while selecting HD");
        }
        finally { ready.Set(); }
        True(SpinWait.SpinUntil(() => opening.Route == MotionRoute.Motors, 3000), "fallback published");
        True(!opening.TakeMotor(out _), "no opening burst on fallback");
        opening.Step(); True(opening.TakeMotor(out var fresh) && fresh.Cue == MotionCue.LeftStep, "first live foot after fallback");
        opening.Close();
    }

    public static void TestHdOpeningBurstAndFreshness(TestContext context)
    {
        long now = 200;
        using var inside = new ManualResetEventSlim();
        using var allow = new ManualResetEventSlim();
        var m = new MotionSession(1, 100, () => Volatile.Read(ref now));
        var sink = new PacedMemorySink();
        m.Open("memory", _ => { inside.Set(); allow.Wait(); return sink; }, () => true, _ => { });
        void Block(bool sound)
        {
            int before = sink.Nonzero;
            sink.Tick.Set();
            True(sink.Consumed.WaitOne(2000) && sink.Nonzero == before + (sound ? 1 : 0), "HD block activity");
        }
        try
        {
            True(inside.Wait(2000), "HD opener blocked");
            for (int i=0; i<600; i++) m.Step();
            allow.Set();
            True(SpinWait.SpinUntil(() => m.Route == MotionRoute.Hd, 2000), "HD owns sink");
            Block(false);
            m.Step();
            now += MotionSession.MaxAgeMs + 1;
            Block(false);
            m.Step();
            now += MotionSession.MaxAgeMs;
            Block(true);
        }
        finally { allow.Set(); m.Close(); sink.Tick.Set(); }
    }

    public static void TestRearChannelsAndProbeWaves(TestContext context)
    {
        var pcm = new float[480 * 4];
        foreach (MotionCue cue in Enum.GetValues<MotionCue>())
        {
            var mixer = new MotionMixer();
            mixer.Start(new(cue, 1, 0, 0), 100);
            double left = 0, right = 0, dc = 0, phaseI = 0, phaseQ = 0, peakMeasured = 0;
            int hz = cue == MotionCue.Landing ? 50 : 110, frames = cue == MotionCue.Landing ? 11520 : 6480;
            for (int at = 0; at < frames; at += 480)
            {
                mixer.Fill(pcm, false);
                for (int f = 0; f < 480; f++)
                {
                    int p = f * 4;
                    True(BitConverter.SingleToInt32Bits(pcm[p]) == 0 && BitConverter.SingleToInt32Bits(pcm[p + 1]) == 0, "positive digital zero");
                    float l = pcm[p + 2], r = pcm[p + 3];
                    float v = cue == MotionCue.RightStep ? r : l;
                    True(float.IsFinite(l) && float.IsFinite(r) && Math.Max(Math.Abs(l), Math.Abs(r)) <= MotionMixer.Limit, "finite, peak limited");
                    peakMeasured = Math.Max(peakMeasured, Math.Abs(v));
                    dc += v; left += l*l; right += r*r;
                    double phase = (at + f) * 2 * Math.PI * hz / 48000;
                    phaseI += Math.Cos(phase) * v; phaseQ += Math.Sin(phase) * v;
                }
            }
            double target = cue == MotionCue.Landing ? .899814 : .825;
            True(Math.Abs(peakMeasured - target) < .0001, "isolated full-level cue matches the approved peak after compression");
            Console.WriteLine($"profile={cue} peak={peakMeasured:F6} rms={Math.Sqrt(Math.Max(left,right)/frames):F6} frames={frames}");
            True(Math.Abs(dc / frames) < .0001 && Math.Sqrt(phaseI*phaseI + phaseQ*phaseQ) / frames > .015, "DC and probe frequency");
            True(cue switch { MotionCue.LeftStep => left > 4 * right, MotionCue.RightStep => right > 4 * left, _ => left == right }, "rear energy by side");
            mixer.Fill(pcm, false);
            True(Array.TrueForAll(pcm, x => x == 0), "stop is digital silence");
        }
        var cut = new MotionMixer(); cut.Start(new(MotionCue.Landing, 1, 0, 0), 100);
        cut.Fill(pcm.AsSpan(0, 321 * 4), false); float last = pcm[320 * 4 + 2];
        cut.Generation(1); cut.Fill(pcm, false);
        True(Math.Abs(last - pcm[2]) < .01 && Array.TrueForAll(pcm[384..], x => x == 0), "2 ms cancellation fade ends at zero");
        var overlap = new MotionMixer();
        double meanL = 0, meanR = 0; float peak = 0;
        foreach (var cue in new[] { MotionCue.RightStep, MotionCue.Landing, MotionCue.LeftStep, MotionCue.Landing })
            overlap.Start(new(cue, 1, 0, 0), 100);
        for (int i = 0; i < 24; i++)
        {
            overlap.Fill(pcm, false);
            for (int p = 2; p < pcm.Length; p += 4)
            {
                meanL += pcm[p]; meanR += pcm[p+1];
                peak = Math.Max(peak, Math.Max(Math.Abs(pcm[p]), Math.Abs(pcm[p+1])));
            }
        }
        True(Math.Abs(meanL / 11520) < .000001 && Math.Abs(meanR / 11520) < .000001 && peak < MotionMixer.Limit, "overlap has zero net DC and no clipped peaks");
    }

    public static void TestTenMinutesMemoryRender(TestContext context) => FourVoices(false);
    public static void TestCatalogueBusyFight(TestContext context) => CatalogueFight(false);
    public static void TestDoorBusyFight(TestContext context) => CatalogueFight(true);

    public static void TestLiftBusyFight(TestContext context) => CatalogueFight(true, true);

    public static void TestWorldWaveforms(TestContext context)
    {
        var table = CatalogueHaptics.MakeWaves();
        var teleport=table[(int)CatalogueCue.Teleport]!.Samples;
        foreach (var family in Enum.GetValues<SoundFamily>())
        {
            if (family is SoundFamily.None or SoundFamily.Elevator) continue;
            var wave=SoundDsp.Build(teleport,1,family,true,out int trim);
            True(wave.Length>0 && trim>=0,"finite one-shot DSP profile "+family);
        }
        var lid=table[(int)CatalogueCue.Chest]!.Samples;
        True(teleport.Length==65*48 && lid.Length==51*48 && lid[36*48]==0 && Math.Abs(lid[^1])<1e-6,
            "sweep length and two-part chest");
        foreach(bool captured in new[]{false,true})
        {
            var mixer=new MotionMixer();
            var clip=captured?new SoundClip(15,SoundFamily.Teleport,teleport,0):null;
            mixer.Start(new(default,1,0,0,clip,HdCue.Catalogue,Action:CatalogueCue.Teleport),100);
            var pcm=new float[4*teleport.Length];mixer.Fill(pcm,false);
            double el=0,er=0,ll=0,lr=0;
            for(int i=0;i<teleport.Length;i++)
            {
                double left=pcm[i*4+2],right=pcm[i*4+3];
                True(pcm[i*4]==0 && pcm[i*4+1]==0 && double.IsFinite(left+right),"silent fronts");
                if(i<720){el+=left*left;er+=right*right;}
                if(i>=teleport.Length-720){ll+=left*left;lr+=right*right;}
            }
            True(el>4*er && lr>4*ll && el>0 && lr>0,"portal crosses left to right with and without PCM");
        }
    }

    public static void TestLiftWaveforms(TestContext context)
    {
        var table = CatalogueHaptics.MakeWaves();
        foreach (var (cue,ms) in new[]{ (CatalogueCue.LiftStart,70), (CatalogueCue.LiftChain,19), (CatalogueCue.LiftStop,58) })
        {
            var samples = table[(int)cue]!.Samples;
            double sum=0;float peak=0;
            foreach(var value in samples){sum+=value;peak=Math.Max(peak,Math.Abs(value));}
            True(samples.Length==48*ms && Math.Abs(sum/samples.Length)<1e-6 && peak is > .07f and < .45f &&
                samples[0]==0 && Math.Abs(samples[^1])<1e-7,"finite lift envelope "+cue);
            var unmasked=new MotionMixer();var ducked=new MotionMixer();
            var e=new MotionEvent(default,1,0,0,Kind:HdCue.Catalogue,Pan:-1,Action:cue);
            // A silent reference hit leaves only the ducked rear-channel waveform.
            var hit=new MotionEvent(default,1,0,0,new SoundClip(1,SoundFamily.Hit,new float[480],0),HdCue.Hit);
            unmasked.Start(e,100);ducked.Start(e,100);ducked.Start(hit,100);
            var dry=new float[4*480];var wet=new float[4*480];unmasked.Fill(dry,false);ducked.Fill(wet,false);
            double energy=0;
            for(int i=192;i<480;i++)
            {
                int n=i*4;
                True(dry[n]==0 && dry[n+1]==0 && Math.Abs(dry[n+3]-.1*dry[n+2])<1e-6,"rear balance "+cue);
                True(Math.Abs(wet[n+2]-.15*dry[n+2])<1e-5,"lift yields to combat "+cue);
                energy+=dry[n+2]*dry[n+2];
            }
            True(energy>.001,"non-empty rear signal "+cue);
        }
    }

    private static void CatalogueFight(bool doors, bool lifts=false)
    {
        var mixer = new MotionMixer();
        var reference = new MotionMixer();
        var pcm = new float[480 * 4];
        var dry = new float[pcm.Length];
        var times = new long[60000];
        var sine = new float[4800];
        for (int i = 0; i < sine.Length; i++)
            sine[i] = (float)(.65 * Math.Sin(i * .021) * Math.Sin(Math.PI * i / (sine.Length - 1)));
        var hit = new MotionEvent(default, 1, 0, 0, new SoundClip(1,SoundFamily.Hit,sine,0),
            HdCue.Hit, -.5f, MotorPulse.Dealt(HitWeight.Ordinary,false));
        MotionEvent Cue(CatalogueCue cue, float pan) => new(default,1,0,0,Kind:HdCue.Catalogue,Pan:pan,Action:cue);
        var world = new[] { Cue(CatalogueCue.Jump,0), Cue(CatalogueCue.AirJump,0),
            Cue(CatalogueCue.Roll,-.35f), Cue(CatalogueCue.Ledge,0) };
        if (doors)
            world = [..world, Cue(CatalogueCue.DoorOpen,-.5f),
                Cue(CatalogueCue.DoorKick,.5f) with { Clip=new SoundClip(2,SoundFamily.DoorKick,sine,0) },
                Cue(CatalogueCue.DoorBreak,-.25f)];
        if (lifts)
            world = [..world, Cue(CatalogueCue.LiftStart,0), Cue(CatalogueCue.LiftChain,-.35f),
                Cue(CatalogueCue.LiftStop,.2f) with { Clip=new SoundClip(3,SoundFamily.LiftStop,sine,0) }];
        // All four existing combat voices must survive an entire burst of lower priority actions sample-for-sample.
        for (int i=0;i<4;i++) { reference.Start(hit,100);mixer.Start(hit,100); }
        foreach (var e in world) mixer.Start(e,100);
        mixer.Fill(pcm,false);reference.Fill(dry,false);
        True(pcm.AsSpan().SequenceEqual(dry),"unmasked four-voice C2 mix");
        long bytes=0,sum=0;int missed=0;float peak=0;
        for (int i=-3000;i<times.Length;i++)
        {
            if (i==0) bytes=GC.GetAllocatedBytesForCurrentThread();
            long start=Stopwatch.GetTimestamp();
            if ((i & 3)==0) mixer.Start(hit,100);
            foreach(var e in world) mixer.Start(e,100);
            mixer.Fill(pcm,false);
            long dt=Stopwatch.GetTimestamp()-start;
            if(i<0)continue;
            times[i]=dt;sum+=dt;if(dt>=Stopwatch.Frequency/100)missed++;
            for(int p=0;p<pcm.Length;p+=4)
            {
                if(pcm[p]!=0 || pcm[p+1]!=0 || !float.IsFinite(pcm[p+2]) || !float.IsFinite(pcm[p+3]))
                    throw new TestFailure("catalogue PCM lanes");
                peak=Math.Max(peak,Math.Max(Math.Abs(pcm[p+2]),Math.Abs(pcm[p+3])));
            }
        }
        bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
        Array.Sort(times);double ms=1000d/Stopwatch.Frequency,mean=sum*ms/times.Length,p95=times[57000]*ms;
        Console.WriteLine($"{(lifts ? "C3c lift" : doors ? "C3b doors" : "C3-0")} busy fight simulated_s=600 blocks=60000 actions={times.Length*world.Length} hits=15000 mean_ms={mean:F5} p95_ms={p95:F5} max_ms={times[^1]*ms:F4} deadline_misses={missed} bytes={bytes} peak={peak:F6}");
        True(mean<.10 && p95<=.20 && missed==0 && bytes==0 && peak<=MotionMixer.Limit,"busy fight PCM budget");
    }

    public static void TestCatalogueMotorClock(TestContext context)
    {
        long now=0;
        var m=new MotionSession(1,100,()=>now);
        m.Open(null,null,()=>true,_=>{ },forcedMotors:true);
        var table = new (CatalogueCue Cue,int Low,int High,uint Duration,int Interval)[] {
            (CatalogueCue.Jump,19,13,30,100),(CatalogueCue.AirJump,8,24,27,85),
            (CatalogueCue.Roll,18,10,55,160),(CatalogueCue.Ledge,13,25,26,130),
            (CatalogueCue.DoorOpen,16,19,36,140),(CatalogueCue.DoorKick,42,27,48,130),
            (CatalogueCue.DoorBreak,52,36,57,120), (CatalogueCue.LiftStart,29,12,65,250),
            (CatalogueCue.LiftChain,8,16,18,125), (CatalogueCue.LiftStop,32,19,56,250),
            (CatalogueCue.Teleport,13,25,60,600), (CatalogueCue.Chest,18,22,41,0) };
        foreach (var row in table)
        {
            now+=1000;
            True(m.Action(row.Cue,-1,1),"row admitted "+row.Cue);
            True(m.TakeMotor(out var e) && e.Action==row.Cue,"one accepted motor cue "+row.Cue);
            var expected=new MotorPulse((ushort)Math.Round(row.Low*655.35),(ushort)Math.Round(row.High*655.35),row.Duration);
            True(e.Motor(100)==expected && e.Motor(50)==expected.Scale(50) && e.Motor(0).IsSilent,"catalogue motor levels "+row.Cue);
            now+=row.Interval-1;True(!m.Action(row.Cue,.5f,1) && !m.TakeMotor(out _),"just before cooldown "+row.Cue);
            now++;True(m.Action(row.Cue,0,1) && m.TakeMotor(out _) && !m.TakeMotor(out _),"at cooldown "+row.Cue);
        }
        now+=1000; m.Action(CatalogueCue.Roll,0,1);m.Reset();
        True(!m.TakeMotor(out _),"lifecycle cancels a queued roll");m.Close();
    }
    public static void TestTenMinutesFourSoundVoices(TestContext context) => FourVoices(true);

    private static void FourVoices(bool withClips)
    {
        var mixer = new MotionMixer(); var pcm = new float[480 * 4]; var ticks = new long[60000];
        var step = new MotionEvent(MotionCue.LeftStep, 0, 0, 0); var land = new MotionEvent(MotionCue.Landing, 1, 0, 0);
        if (withClips)
        {
            var samples = new float[12000];
            for (int i=0; i<samples.Length; i++)
                samples[i]=(float)(.8*Math.Sin(i*.021)*Math.Sin(Math.PI*i/(samples.Length-1)));
            step = step with { Clip = new SoundClip(1,SoundFamily.Step,samples,0), Pan = -1 };
            land = land with { Clip = new SoundClip(2,SoundFamily.Land,samples,0) };
        }
        for (int i = 0; i < 2500; i++) { mixer.Start(step, 100); mixer.Fill(pcm, false); }
        int overruns = 0; float peak = 0; long sum = 0;
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < ticks.Length; i++)
        {
            // Restart after four blocks. Even the shortest probe voice lasts five whole blocks.
            if ((i & 3) == 0) { mixer.Generation(i + 1); mixer.Start(step, 100); mixer.Start(land, 100); mixer.Start(step with { Cue = MotionCue.RightStep }, 100); mixer.Start(land, 100); }
            long start = Stopwatch.GetTimestamp();
            mixer.Fill(pcm, (i & 15) == 1);
            long dt = Stopwatch.GetTimestamp() - start;
            ticks[i] = dt; sum += dt;
            if (dt >= Stopwatch.Frequency / 100) overruns++;
            for (int p = 0; p < pcm.Length; p += 4)
            {
                if (BitConverter.SingleToInt32Bits(pcm[p]) != 0 || BitConverter.SingleToInt32Bits(pcm[p+1]) != 0) throw new TestFailure("front channel");
                peak = Math.Max(peak, Math.Max(Math.Abs(pcm[p+2]), Math.Abs(pcm[p+3])));
            }
        }
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        Array.Sort(ticks); double ms = 1000d / Stopwatch.Frequency;
        double mean = sum * ms / ticks.Length, p95 = ticks[57000] * ms;
        Console.WriteLine($"{(withClips ? "C2" : "C1")} PCM simulated_s=600 blocks=60000 voices=4 mean_ms={mean:F5} p95_ms={p95:F5} max_ms={ticks[^1]*ms:F4} deadline_misses={overruns} bytes={bytes} peak={peak:F4}");
        True(mean < .10 && p95 <= .20 && peak < MotionMixer.Limit && bytes == 0 && overruns == 0, "four voices stay below the limit without hard clipping");
    }

    private sealed class PacedMemorySink : IMotionSink
    {
        internal readonly AutoResetEvent Tick = new(false), Consumed = new(false);
        internal int Blocks, Bad, Missed, Nonzero;
        internal long AudioBytes;
        private long _start, _base;
        public int Available()
        {
            Tick.WaitOne();
            _start = Stopwatch.GetTimestamp();
            return 480;
        }
        public void Write(float[] block, int frames, MotionSession owner, int epoch)
        {
            bool sound = false;
            if (frames != 480 || !owner.BlockCurrent(epoch)) Bad++;
            for (int i = 0; i < frames * 4; i += 4)
            {
                if (BitConverter.SingleToInt32Bits(block[i]) != 0 || BitConverter.SingleToInt32Bits(block[i+1]) != 0 ||
                    !(MathF.Abs(block[i+2]) <= MotionMixer.Limit && MathF.Abs(block[i+3]) <= MotionMixer.Limit)) Bad++;
                sound |= block[i+2] != 0 || block[i+3] != 0;
            }
            if (sound) Nonzero++;
            if (++Blocks == 1000) _base = GC.GetAllocatedBytesForCurrentThread();
            if (Blocks > 1000)
            {
                if (Stopwatch.GetTimestamp() - _start >= Stopwatch.Frequency / 100) Missed++;
                AudioBytes = GC.GetAllocatedBytesForCurrentThread() - _base;
            }
            Consumed.Set();
        }
        public void Dispose() => Consumed.Set();
    }

    public static void TestClockedTenMinutePipeline(TestContext context) => ClockedPipeline(false);
    public static void TestClockedTenMinutesWithClips(TestContext context) => ClockedPipeline(true);

    public static void TestClockedTenMinutesWithBodyAndCombat(TestContext context) => ClockedPipeline(true,true);

    private static void ClockedPipeline(bool withClips, bool withBody=false)
    {
        long now = 0;
        var m = new MotionSession(1, 100, () => Volatile.Read(ref now));
        var sink = new PacedMemorySink();
        m.Open("memory", _ => sink, () => true, _ => { });
        True(SpinWait.SpinUntil(() => m.Route == MotionRoute.Hd, 3000), "fake USB stream ready");
        var sine = new float[12000];
        for (int i = 0; i < sine.Length; i++)
            sine[i] = (float)(.8 * Math.Sin(i * .025) * Math.Sin(Math.PI * i / (sine.Length - 1)));
        var step = new SoundClip(1, SoundFamily.Step, sine, 48);
        var land = new SoundClip(2, SoundFamily.Land, sine, 36);
        var hit = new SoundClip(3, SoundFamily.Hit, sine, 10);
        var explosion = new SoundClip(4, SoundFamily.Explosion, sine, 0);
        long bytes = 0;
        try
        {
            for (int i = 0; i < 61000; i++)
            {
                if (i == 1000) bytes = GC.GetAllocatedBytesForCurrentThread();
                Volatile.Write(ref now, i * 10L);
                if (i % 23 == 0) m.Step(withClips ? step : null);
                if (i % 71 == 0) m.Land(.45 + i % 4, withClips ? land : null);
                if (withClips && i % 9 == 0) m.Combat(HdCue.Hit, MotorPulse.Dealt(HitWeight.Ordinary, false), .55f, hit);
                if (withClips && i % 53 == 0) m.Explosion(explosion, -.8f, .8f);
                if(withBody)
                {
                    m.Action(CatalogueCue.Roll,-.35f,1);
                    m.Action(CatalogueCue.Ledge,0,1);
                    m.Action(CatalogueCue.Jump,0,1);
                    m.Action(CatalogueCue.AirJump,0,1);
                }
                sink.Tick.Set();
                if (!sink.Consumed.WaitOne(2000)) throw new TestFailure("missing render block");
            }
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            Console.WriteLine($"{(withBody ? "C3-0" : withClips ? "C2" : "C1")} SPSC-to-sink simulated_s=600 blocks={sink.Blocks-1000} nonzero_with_warmup={sink.Nonzero} missing={61000-sink.Blocks} deadline_misses={sink.Missed} invalid={sink.Bad} producer_bytes={bytes} audio_bytes={sink.AudioBytes}");
            True(sink.Blocks == 61000 && sink.Nonzero > 20000 && sink.Bad == 0 && sink.Missed == 0 && bytes == 0 && sink.AudioBytes == 0, "ten minute end-to-end software sink");
        }
        finally { m.Close(); sink.Tick.Set(); sink.Consumed.WaitOne(2000); }
    }
}
