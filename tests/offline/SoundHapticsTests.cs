// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using TwinCells.Platform.Haptics;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static class SoundHapticsTests
{
    public static void TestWorkerScratchDoesNotEscape(TestContext context)
    {
        var scratch = new SoundDsp.Workspace();
        float[]? published = null, saved = null;
        foreach (var (frames, channels, family) in new[] {
            (8192, 2, SoundFamily.Step), (1600, 1, SoundFamily.Hit),
            (31200, 1, SoundFamily.Weather), (2400, 2, SoundFamily.Flask), (512, 1, SoundFamily.Step) })
        {
            var input = new float[frames * channels];
            for (int i = 106; i < frames; i++)
                for (int c = 0; c < channels; c++)
                    input[i * channels + c] = (float)Math.Sin((i - 106) * (0.017 + c * 0.001));
            var fresh = SoundDsp.Build(input, channels, family, true, out int expected);
            var actual = SoundDsp.Build(input, channels, family, true, out int trim, scratch);
            True(expected == trim && actual.AsSpan().SequenceEqual(fresh), "active range, trim and samples");
            if (published != null) True(published.AsSpan().SequenceEqual(saved), "previous clip held by mixer");
            published = actual;
            saved = (float[])actual.Clone();
            try
            {
                SoundDsp.Build(new float[64], 1, family, true, out _, scratch);
                True(false, "silent clip reused the previous tail");
            }
            catch (System.IO.InvalidDataException) { }
        }
    }

    public static void TestWhitelistAndSettings(TestContext context)
    {
        foreach (var row in new[] { ("step",6),("step_wet",6),("step_pipe",6),("step_pipe_wet",6),("step_water",2),
            ("step_wood",3),("step_wood_wet",3) })
        {
            for (int i=1;i<=row.Item2;i++) Equal(SoundFamily.Step,SoundCatalog.Match("sfx","hero",row.Item1+i+".wav"),"material");
            Equal(SoundFamily.None,SoundCatalog.Match("sfx","hero",row.Item1+(row.Item2+1)+".wav"),"unlisted variation");
        }
        foreach(var path in new[]{("music","weapon","hit_blade.wav"),("sfx","npc","hit_blade.wav"),("sfx","ui","explode.wav"),
            ("sfx","amb","explode.wav"),("sfx","hero","footStepAdd.wav"),("sfx","hero","jump.wav")})
            Equal(SoundFamily.None,SoundCatalog.Match(path.Item1,path.Item2,path.Item3),"non-admitted family");
        var names=new[]{"HAPTICS","STEPS","LAND","HITS","EXPLOSIONS","OFFSET_MS"};
        var saved=Array.ConvertAll(names,n=>Environment.GetEnvironmentVariable("TC_DUALSENSE_SOUND_"+n));
        try
        {
            for(int i=0;i<names.Length;i++) Environment.SetEnvironmentVariable("TC_DUALSENSE_SOUND_"+names[i],null);
            Equal(new SoundSettings(true,true,true,true,true,0),SoundSettings.Read(),"HD defaults");
            foreach(string n in names) Environment.SetEnvironmentVariable("TC_DUALSENSE_SOUND_"+n,n=="OFFSET_MS"?"-150":"off");
            Equal(new SoundSettings(false,false,false,false,false,-100),SoundSettings.Read(),"sound switches and offset range");
        }
        finally
        {
            for(int i=0;i<names.Length;i++) Environment.SetEnvironmentVariable("TC_DUALSENSE_SOUND_"+names[i],saved[i]);
        }
    }

    public static void TestShortTailsStayFiniteOrFallBack(TestContext context)
    {
        for (int tail = 1; tail <= 40; tail++)
        {
            var pcm = new float[64];
            Array.Fill(pcm, 1f, 64 - tail, tail);
            try
            {
                float[] clip = SoundDsp.Build(pcm, 1, SoundFamily.Hit, true, out _);
                True(Array.TrueForAll(clip, value => float.IsFinite(value) && Math.Abs(value) <= .9f), "finite tail " + tail);
            }
            catch (System.IO.InvalidDataException) { } // A rejected excerpt produces no cached clip.
        }
    }

    public static void TestSnapshotCopyDeadline(TestContext context)
    {
        var bank=new SoundBank();
        const int channels=2, rate=48000, size=SoundBank.SnapshotBytes;
        var pcm=new byte[size];
        var pin=GCHandle.Alloc(pcm,GCHandleType.Pinned);
        try
        {
            nint address=pin.AddrOfPinnedObject();
            True(!bank.Capture(2,SoundFamily.Step,address,size,size-2,1,channels,rate),"bounded by actual buffer length");
            True(!bank.Capture(2,SoundFamily.Step,address,size,size,2,2,192000),"unsupported upload skipped");
            True(!bank.Capture(2,SoundFamily.Step,address,size,size,1,channels,rate,Stopwatch.GetTimestamp()-1) &&
                bank.Available && bank.Find(2)==null,"expired snapshot leaves its slot available without publishing partial data");
            var ticks=new long[256];
            var clock=new BlockClock();
            int accepted=0;
            long bytes=0;
            for(int i=-20;i<ticks.Length;i++)
            {
                // Hand the CPU to the below-normal converter between uploads.
                // Keep the 2 s liveness guard outside the callback measurement.
                long wait=Stopwatch.GetTimestamp();
                while(!bank.Available)
                {
                    if(Stopwatch.GetElapsedTime(wait).TotalSeconds>=2)
                        throw new TestFailure($"converter did not release its slot at sample {i}");
                    Thread.Sleep(1);
                }
                long before=GC.GetAllocatedBytesForCurrentThread();
                clock.Start();
                bool copied=bank.Capture(i+25,SoundFamily.Hit,address,size,size,1,channels,rate);
                long elapsed=clock.Stop(Stopwatch.Frequency/10000,i>=0);
                if(i>=0){bytes+=GC.GetAllocatedBytesForCurrentThread()-before;ticks[i]=elapsed;if(copied) accepted++;}
            }
            Array.Sort(ticks); double us=1e6/Stopwatch.Frequency;
            Console.WriteLine($"C2 upload bytes_per_copy={size} n={ticks.Length} accepted={accepted} skipped={ticks.Length-accepted} p50_us={ticks[128]*us:F3} p95_us={ticks[243]*us:F3} max_us={ticks[^1]*us:F3} allocated={bytes} cap={SoundBank.SnapshotBytes} {clock}");
            True(accepted>=ticks.Length/2 && bytes==0 && ticks[^1]*us<100,"bounded callback under 0.1 ms including admitted native PCM copies");
        }
        finally {bank.Close();pin.Free();}
    }

    private sealed class ManualSink : IMotionSink
    {
        internal readonly AutoResetEvent Tick = new(false), Done = new(false);
        internal bool Active;
        public int Available() => Tick.WaitOne(10) ? 480 : 0;
        public void Write(float[] block, int frames, MotionSession owner, int epoch)
        {
            Active = Array.Exists(block, x => x != 0);
            Done.Set();
        }
        public void Dispose() { }
        internal bool Next()
        {
            Tick.Set();
            if (!Done.WaitOne(2000)) throw new TestFailure("missing in-memory block");
            return Active;
        }
    }

    public static void TestDisabledCategoriesAndSoundOffFallback(TestContext context)
    {
        foreach (bool soundOn in new[] {true,false})
        {
            var settings = new SoundSettings(soundOn,false,false,false,false,0);
            var session = new MotionSession(4,100,()=>50,settings);
            var sink = new ManualSink();
            session.Open("memory", _=>sink, ()=>true, _=>{});
            True(SpinWait.SpinUntil(()=>session.Route==MotionRoute.Hd,2000),"memory output");
            try
            {
                var clip = new SoundClip(1,SoundFamily.Explosion,new float[] {0,.5f,-.5f,0},0);
                session.Step(); session.Land(1.5); session.Explosion(clip,-1,1);
                session.Combat(HdCue.Hit,MotorPulse.Dealt(HitWeight.Heavy,false),.8f);
                session.Combat(HdCue.Damage,MotorPulse.Hurt(20,100),-.8f);
                Equal(!soundOn,sink.Next(),"disabled families silent and sound-off keeps synthesized HD combat and C1 movement");
                True(!session.TakeMotor(out _),"HD always excludes motors");
            }
            finally {session.Close();sink.Tick.Set();}
        }
    }

    public static void TestHdMixBalanceDelayAndPriority(TestContext context)
    {
        var wave=new float[480*4]; for(int i=1;i<wave.Length-1;i++) wave[i]=(i%48-24)/90f;
        var clip=new SoundClip(1,SoundFamily.Explosion,wave,0);
        var mixer=new MotionMixer();var pcm=new float[480*4];
        var e=new MotionEvent(default,1,0,0,clip,HdCue.Explosion,.5f,Delay:480);
        mixer.Start(e,100);mixer.Fill(pcm,false);
        True(Array.TrueForAll(pcm,x=>x==0),"one block of alignment delay");
        mixer.Fill(pcm,false);
        for(int i=0;i<480;i++)
            True(pcm[4*i]==0 && pcm[4*i+1]==0 && pcm[4*i+2]==wave[i]*(1-.9f*.5f) && pcm[4*i+3]==wave[i],
                "BL far, BR full strength");
        var silence=new SoundClip(2,SoundFamily.Hit,new float[960],0);
        mixer=new MotionMixer();
        for(int i=0;i<4;i++) mixer.Start(e with {Delay=0,Clip=silence,Kind=HdCue.Hit,Pulse=MotorPulse.Dealt(HitWeight.Ordinary,false)},100);
        mixer.Start(e with {Delay=0,Kind=HdCue.Movement},100);mixer.Fill(pcm,false);
        True(Array.TrueForAll(pcm,x=>x==0),"step cannot steal a hit voice");
        mixer.Start(e with {Delay=0,Kind=HdCue.Damage,Pulse=MotorPulse.Hurt(20,100)},100);mixer.Fill(pcm,false);
        True(Array.Exists(pcm,x=>x!=0),"damage steals an occupied hit voice");
    }
}
