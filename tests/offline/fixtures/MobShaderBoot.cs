using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using dc.hxsl;

public static partial class MobDrawNative
{
    public static void ProbeSamples(string path,string[] rows)
    {
        KeyRows=rows; CadenceRun=true;
        Install();
        var probe=System.Reflection.Assembly.LoadFrom(path).GetType("ShaderStoryWindow",true)!;
        var start=probe.GetMethod("Start",Any)!.CreateDelegate<Action>();
        var frame=probe.GetMethod("Frame",Any)!.CreateDelegate<Action>();
        var take=probe.GetMethod("Take",Any)!;
        start();
        var chain=Chain(List(typeof(dc.shader.NormalMap),typeof(dc.shader.DirLighted)));
        foreach(bool covered in new[]{true,false,true,false})
        {
            MainInstance.isLoading=covered;
            Stock.link(chain);
            frame();
        }
        foreach(string phase in new[]{"first","reset"})
            Console.WriteLine("PROBE-SAMPLE "+take.Invoke(null,new object[]{phase})!.ToString()!.Replace("\r","").Replace("\n",""));
    }

    // Pinned #8398 calls the supplied factory and then hideLoading once. The fade tween ends
    // one update earlier (#8397 queues #8398 on the delayer for one frame), so the game renders
    // and presents its own loading frame before the factory runs.
    internal static double Transition(Action? create=null)
    {
        double hideMs=0;
        void Native(dc.Main main,int? color,HaxeProxy.Runtime.HlFunc<dc.libs.Process> next,HaxeProxy.Runtime.Ref<bool> pause,
            double? duration,Hashlink.Virtuals.virtual_bossRuneActivated_gameTimeS_level_ data)
        {
            if (Deferred) NativeLoadingFrame();
            next();
            long start=Stopwatch.GetTimestamp();
            if (!Deferred) Boundary();
            hideMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        HaxeProxy.Runtime.HlFunc<dc.libs.Process> factory=()=>{create?.Invoke(); return MainInstance.curProcess;};
        if (Deferred) Sync.GetMethod("PrepareClientTransition",Any)!.CreateDelegate<dc.Hook_Main.hook_transition>()(
            Native,MainInstance,null,factory,default,null,null!);
        else Native(MainInstance,null,factory,default,null,null!);
        return hideMs;
    }

    internal static void Boundary(bool refresh=false)
    {
        if (Deferred) { Transition(); return; }
        if (refresh)
            Sync.GetMethod("RefreshLoading",Any)!.CreateDelegate<dc.Hook_Main.hook_refreshLoadingText>()(_=>{},MainInstance);
        else
            Sync.GetMethod("BeforeHideLoading",Any)!.CreateDelegate<dc.Hook_Main.hook_hideLoading>()(_=>{},MainInstance);
    }

    internal static void ForceRender(Action callback)
    {
        bootClass.isInForceRender=true;
        try { callback(); }
        finally { bootClass.isInForceRender=false; }
    }

    internal static void MeasureKey(ShaderList? tail, string label)
    {
        var chain=Chain(tail);
        var resident=LinkOriginal(Stock,chain);
        nint expected=ShaderAbi.Address(resident), c=ShaderAbi.Address(Stock), list=ShaderAbi.Address(chain);
        (double Us,long Bytes) Call(ShaderAbi.Link call)
        {
            long b=GC.GetAllocatedBytesForCurrentThread(), t=Stopwatch.GetTimestamp();
            var value=call(c,list);
            long elapsed=Stopwatch.GetTimestamp()-t, used=GC.GetAllocatedBytesForCurrentThread()-b;
            if(value!=expected) throw new Exception("wrong native program "+label);
            return (elapsed*1e6/Stopwatch.Frequency,used);
        }
        ShaderAbi.SetResident!(expected);
        try
        {
            Call(ShaderAbi.Bare!);
            var direct=Call(ShaderAbi.Bare!);
            var first=Call(ShaderAbi.Entry!);
            long bytes=first.Bytes;
            var pairs=new double[65];
            for(int i=0;i<pairs.Length;i++)
            {
                var a=Call((i&1)==0 ? ShaderAbi.Entry! : ShaderAbi.Bare!);
                var b=Call((i&1)==0 ? ShaderAbi.Bare! : ShaderAbi.Entry!);
                bytes+=a.Bytes+b.Bytes;
                pairs[i]=(i&1)==0 ? a.Us-b.Us : b.Us-a.Us;
            }
            Array.Sort(pairs);
            Console.WriteLine(FormattableString.Invariant($"LINK name={label} firstExtraUs={first.Us-direct.Us:F3} medianExtraUs={pairs[32]:F3} firstBytes={first.Bytes} totalBytes={bytes} pairs=65"));
            if(bytes!=0) throw new Exception("visible link allocated "+label);
        }
        finally {ShaderAbi.SetResident(0);}
    }
}

public static partial class MobDrawChecks
{
    private static void CheckSolo()
    {
        int cpu=MobDrawNative.Compiles, gpu=MobDrawNative.GpuPrepares;
        var target=Guardian("ad70e08c");
        Setup(false); WarmAt(); MobDrawNative.Use(target); mob.spr.shaders=target.Tail;
        session.GetProperty("NetRef",Any)!.SetValue(null,null);
        for(int i=0;i<60;i++)
        {
            before();
            try { Assert(MobDrawNative.CurrentLink(mob.spr).id==0 && !HasCarrier(mob.spr.shaders),"solo draw changed"); }
            finally { after(); }
        }
        MobDrawNative.ReplaceBackend(false);
        if (MobDrawNative.BootOnly) for(int i=0;i<4;i++) MobDrawNative.Transition();
        before(); after();
        var ticks=new long[129]; long bytes=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<ticks.Length;i++)
        {
            long t=Stopwatch.GetTimestamp(); before(); after(); ticks[i]=Stopwatch.GetTimestamp()-t;
        }
        bytes=GC.GetAllocatedBytesForCurrentThread()-bytes; Array.Sort(ticks);
        Console.WriteLine(FormattableString.Invariant($"SOLO-FRAME samples={ticks.Length} renderCallbacksMedianUs={ticks[64]*1e6/Stopwatch.Frequency:F3} bytes={bytes}"));
        Assert(bytes==0,"solo render callbacks allocated");
        Console.WriteLine($"SOLO bootHxSL={cpu} bootGL={gpu} replacementGL={MobDrawNative.GpuPrepares-gpu} draws=60 adapter={MobDrawNative.CacheEnabled}");
        Assert(cpu==0 && gpu==0 && MobDrawNative.Compiles==0 && MobDrawNative.GpuPrepares==0 && !MobDrawNative.CacheEnabled,"ordinary solo paid for private shaders");
    }

    private static void BootRecovery(string mode)
    {
        var cache=drawType!.GetNestedType("MaterialCache",Any)!;
        long Count(string n)=>Convert.ToInt64(cache.GetField(n,Any)!.GetValue(null));
        var target=Guardian("ad70e08c");
        MobDrawNative.ShaderCase Ordinary(string pass)=>MobDrawNative.Catalog.Single(r=>
            r.Pass==pass && r.Bits==7 && r.Tail?.s is dc.shader.NormalMap && r.Tail.next?.s is dc.shader.DirLighted && r.Tail.next.next==null);
        var common=Ordinary(target.Pass);
        int cpu=MobDrawNative.Compiles, gpu=MobDrawNative.GpuPrepares;
        if (mode=="ColdJoin")
        {
            double first=VisibleBody(target).Px;
            int rows=((Array)cache.GetField("catalog",Any)!.GetValue(null)!).Length;
            Console.WriteLine($"COLD-JOIN visiblePx={first} catalogRows={rows} HxSL={MobDrawNative.Compiles} GL={MobDrawNative.GpuPrepares} adapter={MobDrawNative.CacheEnabled}");
            Assert(first==0 && rows==0 && MobDrawNative.Compiles==0 && MobDrawNative.GpuPrepares==0 && !MobDrawNative.CacheEnabled,"visible join started shader preparation");
            MobDrawNative.Transition();
            Near(VisibleBody(target).Px,20,"first guardian after the joining client's load");
            return;
        }
        if (mode=="ColdLimit")
        {
            Near(VisibleBody(target).Px,20,"mandatory primary guardian");
            Near(VisibleBody(Guardian("fa790cec")).Px,20,"mandatory alternate guardian");
            Near(VisibleBody(common).Px,20,"mandatory crowd material");
            Console.WriteLine($"COLD-LIMIT delayedHxslMs=525 firstLoadHxSL={cpu} firstLoadGL={gpu} firstUIPrepares={MobDrawNative.BootPrograms} visibleBuilds={MobDrawNative.GpuPrepares-gpu} slowLookupsBeforeFirstCompile={MobDrawNative.LookupsAtFirstCompile}");
            Assert(cpu==3 && gpu==3 && MobDrawNative.Compiles==cpu && MobDrawNative.GpuPrepares==gpu,"optional material started beyond the cold deadline");
            Assert(MobDrawNative.LookupsAtFirstCompile==1,"slow active-program lookup starved the first mandatory stage");
            return;
        }
        if (mode=="Cold")
        {
            Console.WriteLine($"COLD firstUIHxSL={MobDrawNative.BootCompiles} firstUIGL={MobDrawNative.BootPrograms} coveredHxSL={cpu} coveredGL={gpu} coveredPresents={MobDrawNative.CoveredPresents}");
            Assert(MobDrawNative.BootCompiles==0 && MobDrawNative.BootPrograms==0 && MobDrawNative.CoveredPresents>0 && gpu>0,"private work before UI or without a presented cover");
            return;
        }
        if(mode!="Partial") Assert(cpu==753 && gpu==cpu && Count("ordinaryCount")==64 && Count("failed")==0,"incomplete covered catalog");
        if(mode=="Priority")
        {
            var stage=target.Tail!.s;
            foreach(int priority in new[]{11,24})
            {
                stage.priority=priority;
                var first=VisibleBody(target);
                MobDrawNative.Transition();
                var next=VisibleBody(target);
                Console.WriteLine($"PRIORITY normalMap={priority} firstPx={first.Px} nextPx={next.Px} HxSL={MobDrawNative.Compiles-cpu} GL={MobDrawNative.GpuPrepares-gpu}");
                Near(first.Px,0,"unprepared custom priority"); Near(next.Px,20,"repaired custom priority");
                MobDrawNative.Use(target); mob.spr.shaders=target.Tail; ForceOffset(mob,-20,0); before();
                try { MobDrawNative.CompareMaterial(target with {Eligible=true},mob.spr,MobDrawNative.CurrentLink(mob.spr)); }
                finally {after();}
            }
            stage.priority=10;
            Near(VisibleBody(target).Px,20,"canonical priority still resident");
            return;
        }
        if (mode=="Actors")
        {
            Setup(false); WarmAt();
            var motion=Map("clientMobTargets")[mob];
            for(int i=0;i<65;i++)
            {
                var enemy=Blank<dc.en.Mob>();
                int id=1000+i;
                enemy.life=enemy.maxLife=100;
                enemy.visible=enemy.isOnScreen=enemy.easeSpritePos=true;
                enemy._level=level;
                enemy.spr=Blank<dc.libs.heaps.slib.HSprite>();
                enemy.spr.visible=true;
                enemy.spr.parent=mob.spr.parent;
                enemy.setPosPixel(47,100);
                Map("MobToId")[enemy]=id; Map("IdToMob")[id]=enemy;
                Map("clientMobTargets")[enemy]=motion;
                Accept(enemy,id,11); Accept(enemy,id,11);
                RunFixed(enemy,0,0); RunFixed(enemy,0,0); enemy.spr.syncPos();
                var row=i==64 ? target : common;
                MobDrawNative.Use(row);
                ShaderList? Copy(ShaderList? n)=>n==null ? null : new ShaderList(n.s,Copy(n.next));
                enemy.spr.shaders=Copy(row.Tail);
                double x=enemy.spr.absX;
                ForceOffset(enemy,-20,0); before();
                try { MobDrawNative.CurrentLink(enemy.spr); Near(MobDrawNative.Submit(enemy.spr).x-x,20,"crowd actor "+i); }
                finally { after(); }
            }
            Near(VisibleBody(target).Px,20,"first guardian after registry reset");
            Console.WriteLine("CROWD ordinaryPointers=64 sameVisitGuardianPx=20 resetFirstGuardianPx=20");
        }
        else if (mode is "Links" or "ReportLinks")
        {
            Setup(false); WarmAt();
            if(mode=="ReportLinks") Call(ms,"ReportMobShaderWindow",null,"test");
            foreach (var row in new[]{common,Ordinary("fa790cec"),target})
            {
                var name=ReferenceEquals(row,target) ? "guardian-"+row.Pass : row.Pass;
                MobDrawNative.Use(row);
                mob.spr.shaders=row.Tail;
                ForceOffset(mob,-20,0); before();
                try
                {
                    MobDrawNative.MeasureKey(row.Tail,"stock-"+name);
                    Assert(HasCarrier(mob.spr.shaders),"expected a prepared carrier");
                    MobDrawNative.MeasureKey(mob.spr.shaders,"corrected-"+name);
                }
                finally { after(); }
            }
            MeasureRender(false, common);
            MeasureRender(true, target);
        }
        else if (mode=="Keys")
        {
            var sink=new ShaderSink();
            var previous=Serilog.Log.Logger;
            using var logger=new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
            Serilog.Log.Logger=logger;
            try
            {
                void Report(string phase,long warm,long moving)
                {
                    sink.Lines.Clear(); Call(ms,"ReportMobShaderWindow",null,phase);
                    foreach(var line in sink.Lines) Console.WriteLine(line);
                    var record=sink.Lines.Single(l=>l.Contains("material=ad70e08c/7:"));
                    Assert(record.Contains($"warmLinks={warm} movingLinks={moving} "),"target counters "+phase);
                }
                Report("start",0,0);
                Near(VisibleBody(Guardian("fa790cec")).Px,20,"alternate pass");
                Report("parent1",0,0);
                void Visit(string phase,bool wrongActor=false,bool stock=false)
                {
                    Setup(false); WarmAt(); MobDrawNative.Use(target); mob.spr.shaders=target.Tail;
                    var arm=cache.GetMethod("Arm",Any)?.CreateDelegate<Action<nint>>();
                    var selected=cache.GetMethod("Selected",Any)?.CreateDelegate<Action<dc.h3d.impl.GlDriver,RuntimeShader>>();
                    arm?.Invoke(wrongActor ? Blank<dc.en.Mob>().HashlinkPointer : mob.HashlinkPointer);
                    MobDrawNative.MainInstance.isLoading=false;
                    try
                    {
                        ForceOffset(mob,-20,0); before();
                        var runtime=MobDrawNative.CurrentLink(mob.spr);
                        var driver=(dc.h3d.impl.GlDriver)dc.h3d.Engine.Class.CURRENT.driver;
                        var pixel=MobDrawNative.DrawProgram(stock ? Blank<RuntimeShader>() : runtime,mob.spr);
                        selected?.Invoke(driver,runtime);
                        Near(pixel.Px,stock ? 0 : 20,"independent selected vertex program");
                        Console.WriteLine($"DRAW phase={phase} actor={mob.HashlinkPointer:X} selectedHandle={pixel.Handle} pixel={pixel.Px}");
                    }
                    finally {after(); MobDrawNative.MainInstance.isLoading=true;}
                }
                Visit("live1"); Report("live1",1,1);
                MobDrawNative.Boundary(); Report("parent2",1,1);
                Visit("live2"); Report("live2",2,2);
                if(MobDrawNative.Deferred)
                {
                    Assert(sink.Lines.Single(l=>l.Contains("MobShaderActor")).Contains("gpuDraws=1 "),"missing actor GL witness");
                    Visit("wrongActor",wrongActor:true); Report("wrongActor",3,3);
                    Assert(sink.Lines.Single(l=>l.Contains("MobShaderActor")).Contains("gpuDraws=0 "),"credited another actor");
                    Visit("wrongGL",stock:true); Report("wrongGL",4,4);
                    Assert(sink.Lines.Single(l=>l.Contains("MobShaderActor")).Contains("gpuDraws=0 "),"credited stock program");
                }
            }
            finally {Serilog.Log.Logger=previous;}
        }
        else if(mode is "Partial" or "Reuse")
        {
            for(int i=0;i<12;i++) MobDrawNative.PrepareCache(12);
            Near(VisibleBody(target).Px,20,"first guardian without loading draws");
            Assert(cpu==MobDrawNative.Compiles && gpu==MobDrawNative.GpuPrepares,"first visible guardian built a program");
            MobDrawNative.Boundary();
            Near(VisibleBody(target).Px,20,"warm reconnect");
            Console.WriteLine("REUSE firstPx=20 secondVisitPx=20 setupRuns="+Count("setupRuns"));
            if(mode=="Partial") { Console.WriteLine("PASS mode=Partial visibleHxSL=0 visibleGL=0 unprepared=0"); return; }
        }
        else
        {
            var current=VisibleBody(target);
            Near(current.Px,20,"initial guardian");
            if(mode is "File" or "FileIds" or "Slow3" or "Slow12") MobDrawNative.ReplaceBackend(true, mode=="FileIds");
            else if(mode is "Driver" or "FailGpu") MobDrawNative.ReplaceBackend(false);
            else if(mode=="NoCache") MobDrawNative.ChangeCache(false);
            else MobDrawNative.LoseProgram(current.Runtime,mode);
            int? foreign=MobDrawNative.HandleAt(current.Runtime.id);
            var native=VisibleBody(target);
            Assert(native.Px==0 && !ReferenceEquals(current.Runtime,native.Runtime) && MobDrawNative.ResidentProgram(native.Runtime),
                "unsafe visible fallback "+mode);
            if(mode=="NoCache") MobDrawNative.ReplaceBackend(true);
            var main=MobDrawNative.MainInstance;
            for(int i=0;i<100;i++)
                MobDrawNative.ForceRender(()=>{
                    main.mask.alpha=.5; MobDrawNative.Boundary();
                    main.mask.alpha=1; MobDrawNative.Boundary(true);
                });
            main.mask.alpha=.5; MobDrawNative.Boundary(); main.mask.alpha=1;
            var parent=main.mask.parent; main.mask.parent=null; MobDrawNative.Boundary(); main.mask.parent=parent;
            main.isLoading=false; MobDrawNative.Boundary(); main.isLoading=true;
            Assert(cpu==MobDrawNative.Compiles && gpu==MobDrawNative.GpuPrepares,"shader work in presentation or unsafe boundary "+mode);
            if(mode=="FailGpu")
            {
                MobDrawNative.FailGpu=true;
                for(int i=0;i<4;i++) MobDrawNative.Boundary();
                Near(VisibleBody(target).Px,0,"failed driver selection");
                MobDrawNative.FailGpu=false;
            }
            if(mode.StartsWith("Slow",StringComparison.Ordinal))
            {
                int delay=mode=="Slow12" ? 12 : 3;
                double elapsedMs=0;
                MobDrawNative.OnPrivateCompile=()=>{
                    long start=Stopwatch.GetTimestamp(), end=start+delay*Stopwatch.Frequency/1000;
                    while(Stopwatch.GetTimestamp()<end) System.Threading.Thread.SpinWait(32);
                    elapsedMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                };
                var slow=MobDrawNative.OnPrivateCompile;
                MobDrawNative.OnPrivateCompile=()=>{ MobDrawNative.OnPrivateCompile=null; slow!(); };
                double hide;
                try { hide=MobDrawNative.Transition(); }
                finally {MobDrawNative.OnPrivateCompile=null;}
                int draws=0, afterCpu=MobDrawNative.Compiles, afterGpu=MobDrawNative.GpuPrepares;
                Setup(false); WarmAt(); MobDrawNative.MainInstance.isLoading=false;
                MobDrawNative.Use(target); mob.spr.shaders=target.Tail;
                for(int i=0;i<60;i++)
                {
                    ForceOffset(mob,-20,0); before();
                    try { if (MobDrawNative.DrawProgram(MobDrawNative.CurrentLink(mob.spr),mob.spr).Px!=0) draws++; }
                    finally { after(); }
                }
                MobDrawNative.MainInstance.isLoading=true;
                Console.WriteLine(FormattableString.Invariant($"SINGLE-VISIT delayMs={elapsedMs:F3} hideMs={hide:F4} hides=1 displacedDraws={draws}/60 visibleHxSL={MobDrawNative.Compiles-afterCpu} visibleGL={MobDrawNative.GpuPrepares-afterGpu}"));
                Assert(elapsedMs>=delay && draws==60 && hide<8.33 && MobDrawNative.Compiles==afterCpu && MobDrawNative.GpuPrepares==afterGpu,"guardian missed the single reveal or shader work blocked hide");
            }
            int steps=0;
            // Do not show the guardian again until load maintenance has had its opportunity.
            do {MobDrawNative.Boundary((steps++&1)==0);}
            while(steps<100 && (MobDrawNative.GpuPrepares==gpu || Count("preparedCount")!=753));
            var corrected=VisibleBody(target);
            double px=corrected.Px, ordinary=VisibleBody(common).Px;
            if(mode is "Handle" or "Object" or "Zero")
            {
                for(int i=steps;i<100;i++) MobDrawNative.Boundary();
                Console.WriteLine($"RESIDENCY mode={mode} foreignHandle={foreign} oldId={current.Runtime.id} selectedId={corrected.Runtime.id} selectedHandle={MobDrawNative.HandleAt(corrected.Runtime.id)} pixelFromSelectedProgram={px} GLRebuilds={MobDrawNative.GpuPrepares-gpu}");
                Assert(MobDrawNative.GpuPrepares==gpu+1 && corrected.Runtime.id!=current.Runtime.id && px==20 &&
                    MobDrawNative.HandleAt(current.Runtime.id)==foreign,"occupied program adopted, overwritten or repeatedly rebuilt");
            }
            Console.WriteLine($"RECOVER mode={mode} fallbackPx={native.Px} forcedDraws=100 forcedHxSL=0 forcedGL=0 boundaries={steps} guardianPx={px} ordinaryPx={ordinary} repairHxSL={MobDrawNative.Compiles-cpu} repairGL={MobDrawNative.GpuPrepares-gpu} ready={Count("preparedCount")} coldRequests={MobDrawNative.ColdRequests}");
            Near(px,20,"repaired guardian "+mode); Near(ordinary,20,"repaired ordinary "+mode);
            Assert(Count("preparedCount")==753 && MobDrawNative.ColdRequests==0,"incomplete rebuild");
            return;
        }
        Assert(cpu==MobDrawNative.Compiles && gpu==MobDrawNative.GpuPrepares && MobDrawNative.ColdRequests==0,"visible shader work");
        Console.WriteLine($"PASS mode={mode} visibleHxSL=0 visibleGL=0 unprepared=0");
    }
}
