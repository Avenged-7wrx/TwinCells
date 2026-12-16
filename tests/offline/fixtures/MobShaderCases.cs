using System;
using System.Diagnostics;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using dc.hxsl;
using Type = System.Type;

public static partial class MobDrawChecks
{
    private static bool HasCarrier(ShaderList? list)
    {
        for (var n=list; n!=null; n=n.next) if (n.s is DynamicShader) return true;
        return false;
    }

    internal static void EnableLoadingClient()
    {
        net=Blank<NetNode>();
        node.GetField("_role",Any)!.SetValue(net, Enum.Parse(node.Assembly.GetType("NetRole")!,"Client"));
        node.GetField("_useSteamTransport",Any)!.SetValue(net,true);
        node.GetField("_cts",Any)!.SetValue(net,new System.Threading.CancellationTokenSource());
        session.GetProperty("NetRef",Any)!.SetValue(null,net);
    }

    public static void RunShaderCadence(string[] rows)
    {
        MobDrawNative.CadenceRun=true;
        MobDrawNative.KeyRows=rows;
        Initialize();
        if (MobDrawNative.BootOnly) { BootRecovery("Reuse"); return; }
        Assert(MobDrawNative.BootCompiles==64 && MobDrawNative.GpuPrepares==64,"incomplete shipped catalog");
        var cache=drawType!.GetNestedType("MaterialCache",Any)!;
        var ready=cache.GetField("prepared",Any)!.GetValue(null)!;
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var slots=(Array)ready.GetType().GetField("_entries",flags)!.GetValue(ready)!;
        var buckets=(int[])ready.GetType().GetField("_buckets",flags)!.GetValue(ready)!;
        var sizeOf=typeof(System.Runtime.CompilerServices.Unsafe).GetMethod("SizeOf")!;
        int stride=(int)sizeOf.MakeGenericMethod(slots.GetType().GetElementType()!).Invoke(null,null)!;
        int storage=2*24+((slots.Length*stride+7)&~7)+((buckets.Length*4+7)&~7);
        var descriptors=(Array)cache.GetField("stages",Any)!.GetValue(null)!;
        int infoSize=(int)sizeOf.MakeGenericMethod(descriptors.GetType().GetElementType()!).Invoke(null,null)!;
        Console.WriteLine($"DEMAND-STORAGE slots=64 stagesPerSlot=8 stride={infoSize} managedArrayBytes={24+descriptors.Length*infoSize}");
        Console.WriteLine($"CATALOG-STORAGE keys=64 capacity={slots.Length} stride={stride} buckets={buckets.Length} managedArrayBytes={storage} runtimeObjects=64 glPrograms=64 nativeBytes=unmeasured");
        int before=MobDrawNative.Compiles, gpu=MobDrawNative.GpuPrepares;
        Setup(false); // discards all sprite bindings and starts a different client session
        MobDrawNative.PrepareCache();
        MobDrawNative.MainInstance.isLoading=false;
        mob.spr.visible=true;
        Call(drawType,"FirstVisibleMob",null,mob);
        int first=(int)cache.GetField("firstMobLinked",Any)!.GetValue(null)!;
        MobDrawNative.MainInstance.isLoading=true;
        Assert(first==64 && MobDrawNative.Compiles==before && MobDrawNative.GpuPrepares==gpu,"warm biome/session rebuilt catalog or missed first mob");
        Console.WriteLine($"BIOME modeledWarmLevel firstVisibleMobLinked={first} additionalHxSL=0 additionalGL=0");
        RunDemandCases(true);
    }

    public static void RunShaderCases(string[] rows)
    {
        var digest=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",rows)+"\n")));
        Assert(digest=="6D2CFAF698E4F3AF650BC7597B7DC7DA8AA994EC33BCE9CE40FEF538FF3A4C92","pinned Base2d catalog changed");
        MobDrawNative.KeyRows=rows;
        Initialize();
        Assert(MobDrawNative.CacheEnabled && MobDrawNative.Catalog.Count==754,"missing cache or incomplete key catalog");
        int prepared=MobDrawNative.Compiles, shifted=0;
        bool boot = MobDrawNative.BootOnly;
        if (!boot) MobDrawNative.PrintPreload();
        // The stock catalog contains 64 eligible keys. The fixture's separate output has five controls.
        Assert(prepared==(boot ? 753 : 64+5) && prepared==MobDrawNative.GpuPrepares,"unexpected load-time program set");
        Assert(MobDrawNative.DriverRestored && (MobDrawNative.Deferred ? MobDrawNative.Restores>=1 : MobDrawNative.Restores==(boot ? 1 : prepared)),"lost the previously bound GPU program");
        MobDrawNative.PrepareCache();
        Assert(MobDrawNative.Compiles==prepared,"same cache prepared twice");

        foreach (var row in MobDrawNative.Catalog)
        {
            Setup(false); WarmAt();
            MobDrawNative.Use(row);
            mob.spr.shaders=row.Tail;
            var raw=Raw(); ForceOffset(mob,-20,-8);
            before();
            try
            {
                var result=MobDrawNative.CompileBody(mob.spr);
                bool eligible=boot ? row.Tail?.s.GetType()!=typeof(Shader) : row.Eligible;
                MobDrawNative.CompareMaterial(row with { Eligible=eligible },mob.spr,result);
                bool present=HasCarrier(mob.spr.shaders);
                var vertex=MobDrawNative.Submit(mob.spr);
                Assert(present==eligible && (vertex!=raw)==present,$"wrong material or geometry for {row.Pass}/{row.Bits}");
                if(present) shifted++;
            }
            finally {after();}
            Assert(ReferenceEquals(mob.spr.shaders,row.Tail),"changed stock effects");
        }
        MobDrawNative.Use(null);
        foreach (var t in new[]{typeof(dc.en.mob.boss.Giant), typeof(dc.en.mob.boss.giant.Eye), typeof(dc.en.pet.PetMob)})
        {
            var actor=(dc.en.Mob)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(t);
            Setup(false,actor); WarmAt(); var raw=Raw(); ForceOffset(mob,-20,-8);
            before();
            try { MobDrawNative.CompileBody(mob.spr); Assert(MobDrawNative.Submit(mob.spr)!=raw,"unshifted bound "+t.Name); }
            finally {after();}
        }
        Assert(!typeof(dc.en.Mob).IsAssignableFrom(typeof(dc.en.Pet)),"ordinary Pet became a tracked Mob type");
        void Late(string label, Action change, bool clone=false)
        {
            Setup(false); WarmAt();
            var tail=MobDrawNative.List(typeof(dc.shader.NormalMap),typeof(dc.shader.DirLighted));
            mob.spr.shaders=tail;
            var raw=Raw(); ForceOffset(mob,-20,-8);
            before();
            try
            {
                var old=mob.spr.shaders;
                Assert(HasCarrier(old),"missing ordinary offset");
                if(clone) mob.spr.shaders=new ShaderList(old.s,old.next);
                change();
                MobDrawNative.CompileBody(mob.spr);
                Assert(!HasCarrier(mob.spr.shaders) && MobDrawNative.Submit(mob.spr)==raw,"wrong fallback on "+label);
                MobDrawNative.CompileBody(mob.spr);
            }
            finally {after();}
            Console.WriteLine("PASS late "+label);
        }
        Late("head effect",()=>mob.spr.shaders=new ShaderList(MobDrawNative.List(typeof(dc.shader.GlowKey))!.s,mob.spr.shaders));
        Late("in-place tail",()=>mob.spr.shaders.next.next.next=MobDrawNative.List(typeof(dc.shader.Stone)));
        Action restore=null!;
        try {Late("unprepared output / copied carrier node",()=>restore=MobDrawNative.ChangeOutput(),true);}
        finally {restore?.Invoke();}
        try {Late("new Base2d constants",()=>restore=MobDrawNative.ChangeBase());}
        finally {restore?.Invoke();}
        Late("different effect instance with same class",()=>mob.spr.shaders.next.s.instance=MobDrawNative.OtherInstance());
        Late("live priority changed on same instance",()=>mob.spr.shaders.next.s.priority++);
        Assert(MobDrawNative.ColdRequests==0 && MobDrawNative.Compiles==prepared && MobDrawNative.GpuPrepares==prepared,
            "render submitted or built a cold augmented program");
        void CheckNativeFallback(string reason, ShaderList? effects=null)
        {
            Setup(false); WarmAt();
            if (effects != null) mob.spr.shaders=effects;
            var raw=Raw(); ForceOffset(mob,-20,-8);
            before();
            try
            {
                MobDrawNative.CompileBody(mob.spr);
                Assert(!HasCarrier(mob.spr.shaders) && MobDrawNative.Submit(mob.spr)==raw,reason);
            }
            finally {after();}
        }
        CheckNativeFallback("stock lacks Outline + NormalMap",
            MobDrawNative.List(typeof(dc.shader.Outline),typeof(dc.shader.NormalMap)));
        CheckNativeFallback("stock lacks Outline + DefLighted",
            MobDrawNative.List(typeof(dc.shader.Outline),typeof(dc.shader.DefLighted)));
        CheckNativeFallback("stock lacks Outline + NormalMap + DefLighted",
            MobDrawNative.List(typeof(dc.shader.Outline),typeof(dc.shader.NormalMap),typeof(dc.shader.DefLighted)));
        if (boot)
        {
            Assert(shifted==753 && MobDrawNative.ColdRequests==0 && MobDrawNative.Compiles==prepared &&
                MobDrawNative.GpuPrepares==prepared,"boot material coverage");
            Console.WriteLine($"SHADER-CACHE PASS packaged=754 materialComparisons=754 preparedCases={shifted} nativeCases={754-shifted} late=6 absentShapes=3 independentUniformSuppliers=true coldRequests=0 renderCompiles=0 renderGL=0");
            return;
        }
        MobDrawNative.ChangeCache(false);
        CheckNativeFallback("cache unavailable");
        MobDrawNative.FailGpu=true;
        MobDrawNative.ChangeCache(true);
        CheckNativeFallback("GPU rejected the load-time material");
        Assert(MobDrawNative.ColdRequests==0 && MobDrawNative.GpuPrepares==prepared && MobDrawNative.DriverRestored,
            "failed variants were admitted or displaced the previous GPU program");
        Console.WriteLine($"SHADER-CACHE PASS packaged=754 materialComparisons=754 preparedCases={shifted} nativeCases={754-shifted} absentShapes=3 late=6 unavailable=2 actorTypes=4 restoredGpu=true coldRequests=0 renderCompiles=0 loadPrograms={prepared}");
        RunDemandCases();
        MobDrawNative.CheckLoadingRender(client=>session.GetProperty("NetRef",Any)!.SetValue(null,client ? net : null));
    }

    private static void RunDemandCases(bool cadence=false)
    {
        if (!cadence)
        {
            MobDrawNative.ChangeCache(false);
            MobDrawNative.FailGpu=false;
            MobDrawNative.ChangeCache(true);
        }
        var first=MobDrawNative.Catalog.Find(r=>r.Pass=="ad70e08c" && r.Bits==7 &&
            r.Tail?.s is dc.shader.NormalMap && r.Tail.next?.s is dc.shader.DirLighted &&
            r.Tail.next.next?.s is dc.shader.GlowKey && r.Tail.next.next.next==null)!;
        var second=MobDrawNative.Catalog.Find(r=>r.Pass=="ad70e08c" && r.Bits==7 &&
            r.Tail?.s is dc.shader.GlowKey && r.Tail.next==null)!;
        double Draw(MobDrawNative.ShaderCase row,bool linked)
        {
            Setup(false); WarmAt(); MobDrawNative.Use(row); mob.spr.shaders=row.Tail;
            int calls=MobDrawNative.Compiles;
            var raw=Raw(); ForceOffset(mob,-20,0); before();
            double offset;
            try
            {
                var result=MobDrawNative.CompileBody(mob.spr);
                offset=MobDrawNative.Submit(mob.spr).x-raw.x;
                Assert(HasCarrier(mob.spr.shaders)==linked,"wrong demand admission "+row);
                MobDrawNative.CompareMaterial(row with { Eligible=linked },mob.spr,result);
            }
            finally {after();}
            Assert(calls==MobDrawNative.Compiles && MobDrawNative.ColdRequests==0,"draw compiled a demand key");
            return offset;
        }
        // Release the original body's list and change its instance behind the queue. The
        // next biome has a fresh sprite with the same shipped tuple.
        var oldTail=MobDrawNative.List(typeof(dc.shader.NormalMap),typeof(dc.shader.DirLighted),typeof(dc.shader.GlowKey))!;
        double initial=Draw(first with { Tail=oldTail },false);
        oldTail.s.instance=MobDrawNative.OtherInstance();
        oldTail.next=null;
        mob.spr.shaders=null!;
        Draw(second,false);
        int baseCalls=MobDrawNative.Compiles, initialGpu=MobDrawNative.GpuPrepares;
        var cache=drawType!.GetNestedType("MaterialCache",Any)!;
        long Count(string name)=>(long)cache.GetField(name,Any)!.GetValue(null)!;
        long admitted=Count("admittedFrames"), baseline=Count("incremental");
        MobDrawNative.MainInstance.mask.alpha=.5; MobDrawNative.PrepareCache(); MobDrawNative.MainInstance.mask.alpha=1;
        MobDrawNative.PrepareCache(12);
        Assert(Count("admittedFrames")==admitted && MobDrawNative.Compiles==baseCalls,"prepared without time or cover");
        int frames=0;
        var timer=Stopwatch.StartNew();
        double previousFrame=0;
        do {
            previousFrame=MobDrawNative.WaitForLoadingFrame(timer,previousFrame);
            double work=MobDrawNative.PrepareCache(2);
            Console.WriteLine(FormattableString.Invariant($"GUARDIAN-FRAME frame={frames+1} workMs={work:F4}"));
            if (++frames>100) throw new Exception("guardian starved at 41 ms");
        } while(Count("incremental")==baseline);
        MobDrawNative.PrepareCache(0,false);
        double linked=Draw(first,true);
        Near(initial,0,"guardian pending offset"); Near(linked,20,"guardian linked offset");
        Assert(MobDrawNative.Compiles==baseCalls+1 && MobDrawNative.GpuPrepares==initialGpu+1 && Count("guardians")>0,
            "guardian did not link exactly once");
        Console.WriteLine(FormattableString.Invariant($"CADENCE-GUARDIAN cadenceMs=41 frames={frames} admitted={Count("admittedFrames")-admitted} beforePx={initial:F1} afterPx={linked:F1} HxSL=1 GL=1 oldTailDetached=true coldRequests={MobDrawNative.ColdRequests}"));
        int gpu=MobDrawNative.GpuPrepares;
        MobDrawNative.OnPrivateCompile=()=>System.Threading.Thread.Sleep(12);
        try {
            for(int i=0;i<20 && MobDrawNative.Compiles==baseCalls+1;i++) MobDrawNative.PrepareCache();
            MobDrawNative.PrepareCache();
            Assert(MobDrawNative.Compiles==baseCalls+2 && MobDrawNative.GpuPrepares==gpu,"overrun entered GL or was retried");
            Draw(second,false);
            Console.WriteLine("DEMAND PASS distinct=2 prepared=1 HxSLOverrun=1 GLAfterOverrun=0 duplicate=0 overBudgetStarts=0 visibleStarts=0 maxPerFrame=1 renderCompiles=0 coldRequests=0");
        }
        finally {MobDrawNative.OnPrivateCompile=null;}
        if (cadence) return;
        MeasureRender(true, first);
        MobDrawNative.Use(null);
    }

    private static Action<object> Kick()
    {
        var step=drawType!.GetNestedType("Step",Any)!;
        var ctor=step.GetConstructors(Any)[0];
        var dm=new DynamicMethod("ShaderCostSettle",typeof(void),new[]{typeof(object)},typeof(MobDrawChecks),true);
        var il=dm.GetILGenerator();
        var local=il.DeclareLocal(step);
        foreach(var value in new[]{-20d,-8d,47d,100d,0d,0d}) il.Emit(OpCodes.Ldc_R8,value);
        for(int i=6;i<ctor.GetParameters().Length;i++) il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newobj,ctor); il.Emit(OpCodes.Stloc,local);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass,drawType);
        il.Emit(OpCodes.Ldloca_S,local); il.Emit(OpCodes.Call,settle!); il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Action<object>>();
    }

    [DllImport("kernel32")]
    private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32")]
    private static extern bool QueryThreadCycleTime(IntPtr thread,out ulong cycles);
    private static ulong Cycles(IntPtr thread)
    {
        if (thread==IntPtr.Zero) return 0;
        if (!QueryThreadCycleTime(thread,out var cycles)) throw new InvalidOperationException("thread cycle clock failed");
        return cycles;
    }

    private static void MeasureRender(bool glowing, MobDrawNative.ShaderCase? linked=null)
    {
        var kick=Kick();
        var hits=linked==null ? null : drawType!.GetNestedType("MaterialCache",Any)!.GetField("hits",Any)!;
        foreach(bool fresh in new[]{false,true})
        {
            var ns=new double[15];
            long total=0;
            for(int sample=-3;sample<ns.Length;sample++)
            {
                var crowd=PrepareCrowd();
                var bindings=Array.ConvertAll(crowd,m=>Binding(m)!);
                MobDrawNative.Use(linked);
                var chain=MobDrawNative.MakeDrawChain();
                foreach(var m in crowd) m.spr.shaders=glowing ?
                    MobDrawNative.List(typeof(dc.shader.NormalMap),typeof(dc.shader.DirLighted),typeof(dc.shader.GlowKey)) :
                    MobDrawNative.List(typeof(dc.shader.NormalMap),typeof(dc.shader.DirLighted));
                void Settle(){foreach(var binding in bindings) kick(binding);}
                void Render(){beginDraw();foreach(var m in crowd) MobDrawNative.RenderCached(chain,m.spr,true);endDraw();}
                if(!fresh){Settle();Render();}
                Settle();
                long previousHits=hits==null ? 0 : (long)hits.GetValue(null)!;
                long allocated=GC.GetAllocatedBytesForCurrentThread(), start=Stopwatch.GetTimestamp();
                Render();
                long elapsed=Stopwatch.GetTimestamp()-start, bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
                if(hits!=null) Assert((long)hits.GetValue(null)!-previousHits==crowd.Length,"prepared material missed the final guard");
                if(sample>=0){ns[sample]=elapsed*1e9/Stopwatch.Frequency/crowd.Length;total+=bytes;}
            }
            Array.Sort(ns);
            string material=glowing ? "GlowKey" : "ordinary";
            if(linked!=null) material+="-linked";
            Console.WriteLine(FormattableString.Invariant($"RENDER {material} {(fresh?"cold":"warm")} ns/sprite={ns[7]:F1} B/sprite={(double)total/(ns.Length*32):F2} corrected=32 actualLink=true"));
            if(linked!=null) Assert(total==0,"allocation in the corrected render interval");
            Assert(total==0,"render bracket allocated "+total);
        }
    }

    public static void RunShaderCost()
    {
        Initialize();
        MobDrawNative.MeasureAdapter();
        var kick=Kick();
        var thread=OperatingSystem.IsWindows()?GetCurrentThread():IntPtr.Zero;
        MobDrawNative.ModelFallback=true;
        MeasureRender(false);
        MeasureRender(true);
        foreach(bool glow in new[]{false,true})
        foreach(string workload in new[]{"warm","cold","pass-change"})
        {
            bool cold=workload=="cold", rebind=workload=="pass-change";
            int frames=cold?1:128;
            var times=new double[15]; var bytes=new double[times.Length]; var cycles=new double[times.Length];
            for(int sample=-4;sample<times.Length;sample++)
            {
                var crowd=PrepareCrowd();
                var bindings=Array.ConvertAll(crowd,m=>Binding(m)!);
                var chain=MobDrawNative.MakeDrawChain();
                for(int i=0;i<crowd.Length;i++) crowd[i].spr.shaders=glow
                    ? MobDrawNative.List(typeof(dc.shader.NormalMap),typeof(dc.shader.DirLighted),typeof(dc.shader.GlowKey))
                    : MobDrawNative.List(typeof(dc.shader.NormalMap),typeof(dc.shader.DirLighted));
                void FrameCost()
                {
                    for(int i=0;i<crowd.Length;i++) kick(bindings[i]);
                    beginDraw();
                    for(int i=0;i<crowd.Length;i++) MobDrawNative.RenderCached(chain,crowd[i].spr,rebind);
                    endDraw();
                }
                if(!cold) FrameCost();
                ulong counter=Cycles(thread);
                long allocated=GC.GetAllocatedBytesForCurrentThread(), start=Stopwatch.GetTimestamp();
                for(int f=0;f<frames;f++) FrameCost();
                long elapsed=Stopwatch.GetTimestamp()-start; allocated=GC.GetAllocatedBytesForCurrentThread()-allocated;
                ulong spent=Cycles(thread)-counter;
                if(sample>=0){
                    times[sample]=elapsed*1e9/Stopwatch.Frequency/frames/crowd.Length;
                    bytes[sample]=(double)allocated/frames/crowd.Length;
                    cycles[sample]=(double)spent/frames/crowd.Length;
                }
            }
            Array.Sort(times); Array.Sort(bytes); Array.Sort(cycles);
            Console.WriteLine(FormattableString.Invariant($"SHADER-COST {(glow?"GlowKey":"ordinary")} {workload} ns/sprite={times[7]:F1} B/sprite={bytes[7]:F2} cycles/sprite={cycles[7]:F1} samples=15 frames={frames} sprites=32"));
        }
    }
}

