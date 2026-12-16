using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using dc.hxsl;

public static partial class MobDrawNative
{
    internal static RuntimeShader CurrentLink(dc.h2d.Drawable sprite) => cacheClass.INST.link(Chain(sprite.shaders));
    private static dc.h3d.impl.GlDriver CurrentDriver => (dc.h3d.impl.GlDriver)engineClass.CURRENT.driver;
    internal static bool ResidentProgram(RuntimeShader runtime) => maps.GetOrCreateValue(CurrentDriver.programs).ContainsKey(runtime.id);
    internal static void LoseProgram(RuntimeShader runtime,string mode)
    {
        var table=maps.GetOrCreateValue(CurrentDriver.programs);
        if (mode=="Evict") table.Remove(runtime.id);
        else if (mode=="Object") table[runtime.id]=priorProgram;
        else ((dc.h3d.impl._GlDriver.CompiledProgram)table[runtime.id]).p=mode=="Zero" ? 0 : priorProgram.p;
    }
    internal static int? HandleAt(int id) =>
        (maps.GetOrCreateValue(CurrentDriver.programs).GetValueOrDefault(id) as dc.h3d.impl._GlDriver.CompiledProgram)?.p;

    internal static void ReplaceBackend(bool file, bool freshIds=false)
    {
        if (file)
        {
            var next=Blank<CacheFile>();
            next.linkCache=Blank<SearchMap>();
            next.linkers=Stock.linkers;
            var changed=new HashSet<ShaderInstance>(ReferenceEqualityComparer.Instance);
            foreach (var row in Catalog)
            {
                Use(row);
                var chain=Chain(row.Tail);
                if (freshIds)
                    for (var n=chain; n!=null; n=n.next)
                        if (changed.Add(n.s.instance)) n.s.instance.id=++nextShaderId;
                Register(next,Blank<RuntimeShader>(),chain);
            }
            if (freshIds)
            {
                if (changed.Count<2) throw new Exception("Expected distinct file-cache stage identities");
                Console.WriteLine("FILE-CACHE replacedInstanceIds="+changed.Count);
            }
            cacheClass.INST=next;
        }
        else
        {
            var next=Blank<dc.h3d.impl.GlDriver>();
            next.programs=Blank<dc.haxe.ds.IntMap>();
            next.curShader=Blank<dc.h3d.impl._GlDriver.CompiledProgram>();
            maps.GetOrCreateValue(next.programs)[PriorId]=next.curShader;
            maps.GetOrCreateValue(next.programs)[0]=priorProgram; // stock controls are resident on either driver
            engineClass.CURRENT.driver=next;
        }
    }

    public static void Visibility(string[] rows,string mode)
    {
        KeyRows=rows; CadenceRun=SkipCatalog=true;
        Install();
        if (BootOnly)
        {
            if (loadingHook!=null || HookFrames!=0 || BootPrograms!=(Deferred ? 0 : 753)) throw new Exception("unexpected render preparation callback");
            var active=MainInstance;
            int cpuBefore=Compiles, gpuBefore=GpuPrepares;
            Action draw=() => {
                if (mode=="Uncover") { active.mask.alpha=.5; active.mask.alpha=1; }
            };
            active.isLoading=mode!="Play"; active.mask.alpha=mode=="Fade" ? .5 : 1;
            for (int i=0;i<133;i++) ForceRender(draw);
            if (Compiles!=cpuBefore || GpuPrepares!=gpuBefore) throw new Exception("presentation started preparation");
            Console.WriteLine($"VISIBLE mode={mode} forcedDraws=133 shaderForceRenderHook=absent privateHxSL=0 privateGL=0");
            return;
        }
        if (HookFrames!=0 || BootPrograms!=1 || BootCompiles!=64) throw new Exception("expected cold production hook");
        var main=MainInstance;
        var engine=engineClass.CURRENT;
        int originalCalls=0, cpu=Compiles, gpu=GpuPrepares, walks=SceneWalks;
        long stockTicks=0,stockBytes=0;
        void Present(dc.Boot boot)
        {
            long start=Stopwatch.GetTimestamp(), bytes=GC.GetAllocatedBytesForCurrentThread();
            Busy(2); engine.lastTime+=.041;
            if (mode=="Uncover") main.mask.alpha=.5;
            originalCalls++;
            stockBytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
            stockTicks=Stopwatch.GetTimestamp()-start;
        }
        dc.Hook_Boot.orig_forceRender original=Present;
        var hook=loadingHook!;
        (double Us,long Bytes) Call(bool hooked)
        {
            main.isLoading=mode!="Play";
            main.mask.alpha=mode=="Fade" ? .5 : 1;
            long bytes=GC.GetAllocatedBytesForCurrentThread(),start=Stopwatch.GetTimestamp();
            if (hooked) hook(original,BootInstance); else original(BootInstance);
            return ((Stopwatch.GetTimestamp()-start-stockTicks)*1e6/Stopwatch.Frequency,
                GC.GetAllocatedBytesForCurrentThread()-bytes-stockBytes);
        }
        Call(false); // Warm only the stock delegate, timer and fixture field accessors.
        var direct=Call(false);
        var first=Call(true);
        var paired=new double[65];
        long allocation=first.Bytes;
        for (int i=0;i<paired.Length;i++)
        {
            var a=Call((i&1)==0);
            var b=Call((i&1)!=0);
            var hooked=(i&1)==0 ? a : b;
            var bare=(i&1)==0 ? b : a;
            paired[i]=hooked.Us-bare.Us;
            allocation+=hooked.Bytes;
        }
        Array.Sort(paired);
        double cold=first.Us-direct.Us, median=paired[paired.Length/2];
        Console.WriteLine(FormattableString.Invariant($"VISIBLE mode={mode} coldHookUs={first.Us:F2} coldDirectUs={direct.Us:F2} coldDeltaUs={cold:F2} warmPairedMedianUs={median:F2} pairs={paired.Length} hookBytes={allocation} coverWalks={SceneWalks-walks} privateHxSL={Compiles-cpu} privateGL={GpuPrepares-gpu} originals={originalCalls}"));
        if (allocation!=0 || SceneWalks!=walks || cpu!=Compiles || gpu!=GpuPrepares || originalCalls!=133 ||
            cold>35 || median>8) throw new Exception("visible production hook exceeded cost or entered the cover walk");
    }
}

public static partial class MobDrawChecks
{
    private static MobDrawNative.ShaderCase Guardian(string pass) => MobDrawNative.Catalog.Single(row=>
        row.Pass==pass && row.Bits==7 && row.Tail?.s is dc.shader.NormalMap && row.Tail.next?.s is dc.shader.DirLighted &&
        row.Tail.next.next?.s is dc.shader.GlowKey && row.Tail.next.next.s.constBits==0 && row.Tail.next.next.next==null);

    private static (double Px,RuntimeShader Runtime) VisibleBody(MobDrawNative.ShaderCase row)
    {
        Setup(false); WarmAt();
        MobDrawNative.MainInstance.isLoading=false;
        MobDrawNative.Use(row); mob.spr.shaders=row.Tail;
        double raw=Raw().x; ForceOffset(mob,-20,0); before();
        try { var runtime=MobDrawNative.CurrentLink(mob.spr); return (MobDrawNative.DrawProgram(runtime,mob.spr).Px,runtime); }
        finally { after(); MobDrawNative.MainInstance.isLoading=true; }
    }

    private sealed class ShaderSink : Serilog.Core.ILogEventSink
    {
        internal readonly List<string> Lines=new();
        public void Emit(Serilog.Events.LogEvent e) => Lines.Add(e.RenderMessage(CultureInfo.InvariantCulture));
    }

    public static void Recovery(string[] rows,string mode)
    {
        MobDrawNative.KeyRows=rows; MobDrawNative.CadenceRun=true;
        MobDrawNative.SoloBoot=mode=="Solo";
        MobDrawNative.JoinInPlay=mode=="ColdJoin";
        MobDrawNative.SkipCatalog=mode is "Partial" or "ColdLimit" or "ColdJoin";
        if(mode=="ColdLimit")
        {
            MobDrawNative.DelayProgramLookup=true;
            MobDrawNative.OnPrivateCompile=()=>{
                MobDrawNative.LookupsAtFirstCompile=MobDrawNative.DelayedLookups;
                MobDrawNative.OnPrivateCompile=null;
                System.Threading.Thread.Sleep(525);
            };
        }
        if(mode=="Cold" && Environment.GetEnvironmentVariable("TC_SHADER_TIMING")=="1")
        {
            var sink=new ShaderSink();
            var previous=Serilog.Log.Logger;
            using var logger=new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
            Serilog.Log.Logger=logger;
            try { Initialize(); BootRecovery(mode); foreach(var line in sink.Lines) Console.WriteLine(line); }
            finally {Serilog.Log.Logger=previous;}
            return;
        }
        Initialize();
        if(mode=="Solo"){ CheckSolo(); return; }
        if (MobDrawNative.BootOnly) { BootRecovery(mode); return; }
        var cache=drawType!.GetNestedType("MaterialCache",Any)!;
        long Stat(string name)=>Convert.ToInt64(cache.GetField(name,Any)!.GetValue(null));
        var target=Guardian("ad70e08c");
        var ordinary=MobDrawNative.Catalog.Single(row=>row.Pass==target.Pass && row.Bits==7 &&
            row.Tail?.s is dc.shader.NormalMap && row.Tail.next?.s is dc.shader.DirLighted && row.Tail.next.next==null);
        var clock=Stopwatch.StartNew();
        double last=0;
        double Covered()
        {
            last=MobDrawNative.WaitForLoadingFrame(clock,last);
            long start=Stopwatch.GetTimestamp();
            MobDrawNative.PrepareCache(2);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        int gpu=MobDrawNative.GpuPrepares, cpu=MobDrawNative.Compiles;
        if (mode=="Partial")
        {
            Near(VisibleBody(target).Px,0,"partial catalog first guardian");
            for (int i=0;i<12;i++) MobDrawNative.PrepareCache(12);
            Assert(Stat("admittedFrames")==0 && gpu==1 && cpu==64 && MobDrawNative.Compiles==cpu && MobDrawNative.GpuPrepares==gpu,
                "busy original admitted work or setup required presentations");
            long skipsBefore=Stat("budgetSkips");
            double elapsed=Covered();
            double guardianPx=VisibleBody(target).Px;
            double preparationMs=Stat("maxLoadTicks")*1000d/Stopwatch.Frequency;
            double privateMs=Stat("maxCompileTicks")*1000d/Stopwatch.Frequency;
            string timing=FormattableString.Invariant($"wholeMs={elapsed:F4} prepMs={preparationMs:F4} maxPrivateMs={privateMs:F4}");
            string budget=$"admitted={Stat("admittedFrames")} budgetSkips={Stat("budgetSkips")-skipsBefore} overruns={Stat("overruns")}";
            string result=FormattableString.Invariant($"HxSL={MobDrawNative.Compiles-cpu} GL={MobDrawNative.GpuPrepares-gpu} ordinary={Stat("ordinaryCount")} guardianPx={guardianPx}");
            Console.WriteLine($"PARTIAL-FRAME {timing} {budget} {result}");
            Near(guardianPx,20,"guardian priority over partial catalog");
            Assert(Stat("ordinaryCount")==1 && Stat("catalogDone")==0 && Stat("guardianCadence")==1 &&
                MobDrawNative.Compiles==cpu+1 && MobDrawNative.GpuPrepares==gpu+1 && MobDrawNative.ColdRequests==0,
                "incorrect partial-catalog admission");
            Console.WriteLine("PARTIAL bootLoadingDraws=0 bootHxSL=64 bootGL=1 ordinaryLinked=1 busy=12 busyAdmissions=0 covered41ms=1 guardianPx=20");
        }
        else if (mode.StartsWith("Slow",StringComparison.Ordinal))
        {
            double delay=mode=="Slow3" ? 3 : 12;
            double slowDrawMs=0, injectedMs=0;
            Near(VisibleBody(target).Px,0,"encounter before load");
            try
            {
                MobDrawNative.OnPrivateCompile=()=> {
                    long start=Stopwatch.GetTimestamp(), until=start+(long)(delay*Stopwatch.Frequency/1000);
                    while (Stopwatch.GetTimestamp()<until) System.Threading.Thread.SpinWait(32);
                    injectedMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                };
                for (int i=0;i<12 && cpu==MobDrawNative.Compiles;i++) slowDrawMs=Covered();
            }
            finally { MobDrawNative.OnPrivateCompile=null; }
            Assert(MobDrawNative.Compiles==cpu+1 && MobDrawNative.GpuPrepares==gpu,"slow step must defer GL");
            session.GetProperty("NetRef",Any)!.SetValue(null,null);
            Call(drawType,"Reset",null);
            Near(VisibleBody(target).Px,0,"reconnected while pending");
            MobDrawNative.MainInstance.mask.alpha=.5;
            for (int i=0;i<4;i++) MobDrawNative.PrepareCache();
            MobDrawNative.MainInstance.mask.alpha=1;
            Covered(); Covered();
            Assert(MobDrawNative.GpuPrepares==gpu,"bounded back-off skipped");
            int frames=2;
            while (Stat("guardians")==0 && frames<100) {Covered(); frames++;}
            var ready=VisibleBody(target);
            var body=VisibleBody(ordinary);
            Console.WriteLine(FormattableString.Invariant($"RECOVERY mode={mode} coveredAfterStep={frames} reconnectPendingPx=0 targetPx={ready.Px} ordinaryPx={body.Px} HxSL={MobDrawNative.Compiles-cpu} GL={MobDrawNative.GpuPrepares-gpu} setupRuns={Stat("setupRuns")} coldRequests={MobDrawNative.ColdRequests} injectedMs={injectedMs:F3} maxPrivateMs={Stat("maxCompileTicks")*1000d/Stopwatch.Frequency:F3} slowDrawMs={slowDrawMs:F3}"));
            Near(ready.Px,20,"guardian never recovered");
            Assert(frames<=12 && body.Px==20 && MobDrawNative.Compiles==cpu+1 && MobDrawNative.GpuPrepares==gpu+1 &&
                Stat("setupRuns")==1 && MobDrawNative.ColdRequests==0,"incorrect recovery cost");
        }
        else if (mode=="Keys")
        {
            var other=Guardian("fa790cec");
            Near(VisibleBody(other).Px,0,"other initial"); Near(VisibleBody(target).Px,0,"target initial");
            for (int i=0;i<12 && Stat("guardians")==0;i++) Covered();
            Near(VisibleBody(other).Px,20,"alternate"); Near(VisibleBody(ordinary).Px,20,"ordinary");
            Near(VisibleBody(target).Px,0,"target still native");
            var sink=new ShaderSink();
            var previous=Serilog.Log.Logger;
            using var logger=new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
            Serilog.Log.Logger=logger;
            try
            {
                void Report(string phase)
                {
                    sink.Lines.Clear();
                    Call(cache,"Report",null);
                    foreach (var line in sink.Lines) Console.WriteLine(phase+" "+line);
                }
                string Row(string pass)=>sink.Lines.Single(s=>s.Contains("MobShaderKey material="+pass+"/7:NormalMap[0]+DirLighted[0]+GlowKey[0] "));
                Report("PENDING");
                Assert(Row("fa790cec").Contains("prepared=1 at40ms=1 warmLinks=1 offsetX=20") &&
                    Row("ad70e08c").Contains("prepared=0 at40ms=0 warmLinks=0 offsetX=0"),"counter attribution");
                for (int i=0;i<12 && Stat("guardians")<2;i++) Covered();
                Near(VisibleBody(target).Px,20,"target submitted vertex");
                Report("CORRECTED");
                Assert(Row("ad70e08c").Contains("prepared=1 at40ms=1 warmLinks=1 offsetX=20"),"missing target correction");
            }
            finally { Serilog.Log.Logger=previous; }
        }
        else
        {
            var old=VisibleBody(ordinary);
            Near(old.Px,20,"live control");
            Assert(MobDrawNative.ResidentProgram(old.Runtime),"fixture missing resident GL entry");
            bool backend=mode=="File" || mode=="Driver";
            if (backend) MobDrawNative.ReplaceBackend(mode=="File");
            else MobDrawNative.LoseProgram(old.Runtime,mode=="Handle" ? "Handle" : "Evict");
            var fallback=VisibleBody(ordinary);
            bool miss=!MobDrawNative.ResidentProgram(fallback.Runtime);
            Console.WriteLine($"LOSS mode={mode} stale={ReferenceEquals(old.Runtime,fallback.Runtime)} visiblePx={fallback.Px} driverWouldMiss={miss} visibleHxSL={MobDrawNative.Compiles-cpu} visibleGL={MobDrawNative.GpuPrepares-gpu}");
            Assert(!miss && !ReferenceEquals(old.Runtime,fallback.Runtime) && fallback.Px==0 &&
                MobDrawNative.GpuPrepares==gpu && MobDrawNative.Compiles==cpu,"stale runtime on visible draw");
            int frames=0;
            do {Covered(); frames++;} while (frames<250 && (MobDrawNative.GpuPrepares==gpu || Stat("catalogDone")==0));
            Near(VisibleBody(ordinary).Px,20,"covered repair");
            Console.WriteLine($"REBOUND mode={mode} frames={frames} rebuiltHxSL={MobDrawNative.Compiles-cpu} rebuiltGL={MobDrawNative.GpuPrepares-gpu} finalPx=20 setupRuns={Stat("setupRuns")} coldRequests={MobDrawNative.ColdRequests}");
            Assert(MobDrawNative.Compiles-cpu==(mode=="Evict"?0:64) && MobDrawNative.GpuPrepares-gpu==(mode=="Evict"?1:64) &&
                Stat("setupRuns")==1 && MobDrawNative.ColdRequests==0,"unexpected rebuild");
        }
    }
}
