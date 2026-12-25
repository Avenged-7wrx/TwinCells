using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

public static partial class MobDrawNative
{
    internal static void ModelSessionSubscription()
    {
        Replace(typeof(dc.Hook_Main), "add_transition", nameof(SkipTransitionSubscription));
        Replace(typeof(dc.Hook_Main), "remove_transition", nameof(SkipTransitionSubscription));
    }

    public static bool SkipTransitionSubscription() => false;
    internal static Func<int> CountPrepared()
    {
        var count = materialCache!.GetField("preparedCount", Any)!;
        return () => (int)count.GetValue(null)!;
    }
    // What he has met so far is not asked for.
    internal static void ForgetMet() => materialCache!.GetField("requestCount", Any)!.SetValue(null, 0);
    // HashlinkObjManager of the pinned loader: when an old wrapper of an object is collected, the next collection of the game's memory cuts off the
    // wrapper that the mod holds. From then on the game hands out another one for the same file cache, driver or program.
    internal static void RewrapNatives()
    {
        var cache=(dc.hxsl.CacheFile)cacheClass.INST;
        var file=ShaderAbi.Rewrap(cache);
        file.linkCache=cache.linkCache; file.linkers=cache.linkers;
        cacheClass.INST=file;
        var old=CurrentDriver;
        var driver=ShaderAbi.Rewrap(old);
        driver.programs=old.programs; driver.curShader=old.curShader;
        engineClass.CURRENT.driver=driver;
        var table=maps.GetOrCreateValue(driver.programs);
        foreach (int id in new List<int>(table.Keys))
            if (table[id] is dc.h3d.impl._GlDriver.CompiledProgram program && !ReferenceEquals(program,priorProgram))
            {
                var copy=ShaderAbi.Rewrap(program);
                copy.p=program.p;
                table[id]=copy;
            }
    }
    internal static void BindStockUi() => CurrentDriver.curShader = priorProgram;
    internal static void SetDeviceReady(bool value) => engineClass.CURRENT.ready = value;
    internal static bool LinkGuardApplied()
    {
        var hook = materialCache!.GetField("adapter", Any)!.GetValue(null);
        return hook != null && (bool)hook.GetType().GetProperty("IsApplied")!.GetValue(hook)!;
    }
}

public static partial class MobDrawChecks
{
    public static void ShaderBoundary(string[] rows, string mode)
    {
        MobDrawNative.KeyRows = rows;
        MobDrawNative.CadenceRun = true;
        bool reconnect = mode.StartsWith("Reconnect", StringComparison.Ordinal);
        MobDrawNative.JoinInPlay = !reconnect && mode != "WarmSecondary";
        MobDrawNative.SkipCatalog = MobDrawNative.JoinInPlay || mode == "ReconnectPartial";
        if (mode == "ReconnectPartial")
            MobDrawNative.OnPrivateCompile = () => { MobDrawNative.OnPrivateCompile = null; Thread.Sleep(525); };
        Initialize();
        if (reconnect) CheckShaderReconnect(mode);
        else CheckPresentedLoad(mode);
    }

    private static void CheckShaderReconnect(string mode)
    {
        var guardian = Guardian("ad70e08c");
        var warm = VisibleBody(guardian);
        Near(warm.Px, 20, "guardian before disconnect");
        MobDrawNative.ModelSessionSubscription();
        Field("s_hooksInstalled").SetValue(null, true);
        var installed = Field("clientTransitionInstalled");
        var pump = ms.Assembly.GetType("DeadCellsMultiplayerMod.MainThreadPump", true)!
            .GetMethod("ProcessMainThreadQueue", Any)!.CreateDelegate<Action>();
        var netRef = session.GetProperty("NetRef", Any)!;
        M("ShaderSessionChanged");
        pump();
        Assert((bool)installed.GetValue(null)!, "client transition subscription missing");
        netRef.SetValue(null, null);
        pump();
        Assert(!(bool)installed.GetValue(null)! && !MobDrawNative.LinkGuardApplied(), "disconnect kept a shader hook");
        netRef.SetValue(null, net);
        pump();
        Assert((bool)installed.GetValue(null)!, "reconnect lost transition subscription");
        if (mode != "ReconnectPartial")
            MobDrawNative.LoseProgram(warm.Runtime, mode == "ReconnectHandle" ? "Handle" : "Evict");

        int cpu = MobDrawNative.Compiles, gpu = MobDrawNative.GpuPrepares, misses = MobDrawNative.ColdRequests;
        // Keep the queued binding and the identical sprite head across the setter/queue round trip.
        MobDrawNative.MainInstance.isLoading = false;
        before();
        bool offered, retained;
        dc.hxsl.RuntimeShader queued;
        double queuedPx;
        try
        {
            offered = HasCarrier(mob.spr.shaders);
            queued = MobDrawNative.CurrentLink(mob.spr);
            retained = HasCarrier(mob.spr.shaders);
            queuedPx = MobDrawNative.DrawProgram(queued, mob.spr).Px;
        }
        finally { after(); MobDrawNative.MainInstance.isLoading = true; }
        var target = mode == "ReconnectPartial" ? MobDrawNative.Catalog.Single(row =>
            row.Pass == "fa790cec" && row.Bits == 7 && row.Tail?.s is dc.shader.NormalMap &&
            row.Tail.next?.s is dc.shader.DirLighted && row.Tail.next.next == null) : guardian;
        var fresh = VisibleBody(target);
        Console.WriteLine($"RECONNECT {mode} guard={MobDrawNative.LinkGuardApplied()} queuedCarrier={offered} retainedAfterLink={retained} queuedId={queued.id} queuedPx={queuedPx} freshId={fresh.Runtime.id} freshPx={fresh.Px} visibleHxSL={MobDrawNative.Compiles-cpu} visibleGL={MobDrawNative.GpuPrepares-gpu} stockMisses={MobDrawNative.ColdRequests-misses}");
        // The partial inventory includes the queued primary guardian, but lacks the fresh optional pass.
        bool queuedValid = mode == "ReconnectPartial" ? offered && retained && queued.id == warm.Runtime.id && queuedPx > 0 :
            !retained && queued.id == 0 && queuedPx == 0;
        Assert(queuedValid && fresh.Runtime.id == 0 && fresh.Px == 0 &&
            MobDrawNative.Compiles == cpu && MobDrawNative.GpuPrepares == gpu && MobDrawNative.ColdRequests == misses,
            "unchecked private carrier escaped before the next covered load");
        MobDrawNative.Transition();
        var repaired = VisibleBody(guardian);
        var optional = VisibleBody(target);
        Console.WriteLine($"RECONNECT-RECOVERY {mode} firstGuardianPx={repaired.Px} targetPx={optional.Px} oldId={warm.Runtime.id} selectedId={repaired.Runtime.id} oldHandle={MobDrawNative.HandleAt(warm.Runtime.id)} coveredGL={MobDrawNative.GpuPrepares-gpu}");
        Assert(repaired.Px == 20 && optional.Px == 20 && MobDrawNative.LinkGuardApplied(), "covered reconnect did not recover");
        if (mode == "ReconnectHandle") Assert(repaired.Runtime.id != warm.Runtime.id &&
            MobDrawNative.HandleAt(warm.Runtime.id) == 987654, "recovery took ownership of the stock handle");
        var oldProcess=MobDrawNative.MainInstance.curProcess;
        cpu=MobDrawNative.Compiles; gpu=MobDrawNative.GpuPrepares;
        MobDrawNative.Transition(()=>MobDrawNative.MainInstance.curProcess=
            (dc.pr.TitleScreen)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(dc.pr.TitleScreen)));
        Assert(!MobDrawNative.LinkGuardApplied() && gpu==MobDrawNative.GpuPrepares && cpu==MobDrawNative.Compiles,
            "title destination touched the outgoing native shader cache");
        MobDrawNative.MainInstance.curProcess=oldProcess;
        Console.WriteLine("B11 title transition nativeCompiles=0 nativePrepares=0 adapter=false");
    }

    private static void CheckPresentedLoad(string mode)
    {
        bool warm = mode == "WarmSecondary", interrupted = mode == "InterruptedSwap";
        var target = Guardian(warm ? "fa790cec" : "ad70e08c");
        if (warm)
        {
            var alternate = VisibleBody(target);
            Near(alternate.Px, 20, "warm secondary");
            MobDrawNative.LoseProgram(alternate.Runtime, "Evict");
            MobDrawNative.BindStockUi();
        }
        MobDrawNative.FrontCovered = false;
        MobDrawNative.SwapLoadingFrame = mode != "ColdNoSwap";
        MobDrawNative.RenderLoadingFrame = mode != "ColdNoDraw";
        MobDrawNative.SetDeviceReady(mode != "ColdUnready");
        int attempts = 0, swaps = MobDrawNative.LoadingSwaps, frontCpu = 0, frontDriver = 0, frontBuild = 0;
        int cpu = MobDrawNative.Compiles, gpu = MobDrawNative.GpuPrepares;
        double waitMs = 0;
        MobDrawNative.OnCoveredPresent = () => {
            attempts++;
            if (interrupted && attempts == 2) MobDrawNative.SwapLoadingFrame = false;
        };
        MobDrawNative.OnPrivateCompile = () => {
            if (!MobDrawNative.FrontCovered) frontCpu++;
            if (interrupted && MobDrawNative.Compiles == cpu + 1) Thread.Sleep(40); // longer than a slice
        };
        MobDrawNative.OnDriverSelect = () => { if (!MobDrawNative.FrontCovered) frontDriver++; };
        MobDrawNative.OnGlBuild = () => {
            if (!MobDrawNative.FrontCovered) frontBuild++;
            if (warm && waitMs == 0)
            {
                long t = Stopwatch.GetTimestamp();
                Thread.Sleep(80);
                waitMs = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            }
        };
        MobDrawNative.Transition();
        MobDrawNative.OnCoveredPresent = MobDrawNative.OnPrivateCompile = null;
        MobDrawNative.OnDriverSelect = MobDrawNative.OnGlBuild = null;
        int prepared = MobDrawNative.GpuPrepares - gpu, compiled = MobDrawNative.Compiles - cpu;
        Console.WriteLine(FormattableString.Invariant($"PRESENT {mode} forceCalls={attempts} swaps={MobDrawNative.LoadingSwaps-swaps} visibleHxSL={frontCpu} visibleDriverSelects={frontDriver} visibleGLBuilds={frontBuild} HxSL={compiled} GL={prepared} injectedDriverMs={waitMs:F3}"));
        Assert(frontCpu == 0 && frontDriver == 0 && frontBuild == 0, "private work started with gameplay on the display");
        Assert(warm ? prepared == 1 && waitMs >= 80 : prepared == 0 && compiled == (interrupted ? 1 : 0),
            "work proceeded without a new covered draw and swap, or covered repair did not run");
        int beforeVisible = MobDrawNative.GpuPrepares;
        Near(VisibleBody(target).Px, warm ? 20 : 0, "first draw after attempted load");
        Assert(beforeVisible == MobDrawNative.GpuPrepares, "first visible draw compiled a program");
        MobDrawNative.RenderLoadingFrame = MobDrawNative.SwapLoadingFrame = true;
        MobDrawNative.SetDeviceReady(true);
        MobDrawNative.Transition();
        Near(VisibleBody(target).Px, 20, "first draw after a successful covered swap");
    }
}
