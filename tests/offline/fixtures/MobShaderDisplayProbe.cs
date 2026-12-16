using System;
using System.Reflection;
using System.Text.Json;
using dc.hxsl;

public static partial class MobDrawNative
{
    private static dc.h2d.Hook_RenderContext.hook_drawScene? sceneObserver;
    private static dc.h2d.Hook_Graphics.hook_draw? maskObserver;
    private static dc.h3d.impl.Hook_GlDriver.hook_draw? geometryObserver;
    private static dc.sdl.Hook_Window.hook_present? swapObserver;
    public static bool ObserveScene(dc.h2d.Hook_RenderContext.hook_drawScene __0) { sceneObserver = __0; return false; }
    public static bool ObserveMask(dc.h2d.Hook_Graphics.hook_draw __0) { maskObserver = __0; return false; }
    public static bool ObserveGeometry(dc.h3d.impl.Hook_GlDriver.hook_draw __0) { geometryObserver = __0; return false; }
    public static bool ObserveSwap(dc.sdl.Hook_Window.hook_present __0) { swapObserver = __0; return false; }
    public static bool ObserveCompiler(Hook_Cache.hook_compileRuntimeShader __0) { CompileObserver = __0; return false; }
    internal static void InstallPresentationObservers()
    {
        FieldsOn(typeof(dc.h3d.Engine), "currentTargetTex");
        FieldsOn(typeof(dc.h2d.RenderContext), "scene");
        BootInstance.s2d.ctx.scene = BootInstance.s2d;
        Replace(typeof(dc.h2d.Hook_RenderContext), "add_drawScene", nameof(ObserveScene));
        Replace(typeof(dc.h2d.Hook_Graphics), "add_draw", nameof(ObserveMask));
        Replace(typeof(dc.h3d.impl.Hook_GlDriver), "add_draw", nameof(ObserveGeometry));
        Replace(typeof(dc.sdl.Hook_Window), "add_present", nameof(ObserveSwap));
        Replace(typeof(Hook_Cache), "add_compileRuntimeShader", nameof(ObserveCompiler));
        ObserveAllSelections = true;
    }

    internal static void PresentProbeFrame(bool submitGeometry, bool render = true, bool swap = true)
    {
        if (render)
        {
            sceneObserver!(ctx => {
                if (MainInstance.mask.alpha >= 1 && MainInstance.isLoading)
                    maskObserver!((g,c) => {
                        if (submitGeometry) geometryObserver!((d,b,s,n)=>{},CurrentDriver,null!,0,2);
                    }, MainInstance.loading.bgMask, ctx);
            }, BootInstance.s2d.ctx);
            engineClass.CURRENT.lastTime = ++displayClock;
        }
        if (swap) swapObserver!(w => w.lastFrame = ++displayClock, windowClass.inst.window);
    }

    internal static void StartPrivateBuilds()
    {
        // Feed an observed private shader to the modeled stock compiler and an empty GL slot.
        // The probe must count both real starts even when the visible regression is injected.
        var compiler = (Cache)materialCache!.GetField("compiler",Any)!.GetValue(null)!;
        var slots = (System.Collections.IList)materialCache.GetField("slots",Any)!.GetValue(null)!;
        var slot = slots[0]!;
        var material = slot.GetType().GetField("Material",Any)!.GetValue(slot)!;
        var evaluated = (ShaderList)material.GetType().GetProperty("Evaluated",Any)!.GetValue(material)!;
        var runtime = compiler.compileRuntimeShader(evaluated);
        LoseProgram(runtime, "Evict");
        CurrentDriver.selectShader(runtime);
    }
}

public static partial class MobDrawChecks
{
    public static void DisplayProbe(string path, string[] rows)
    {
        MobDrawNative.KeyRows = rows;
        MobDrawNative.CadenceRun = MobDrawNative.SkipCatalog = MobDrawNative.JoinInPlay = true;
        Initialize();
        MobDrawNative.InstallOrderBoundary();
        MobDrawNative.InstallPresentationObservers();
        Field("s_hooksInstalled").SetValue(null, true);
        session.GetField("_steamFriendJoinPageActive",Any)!.SetValue(null,false);
        Setup(false);
        var pump = session.Assembly.GetType("DeadCellsMultiplayerMod.MainThreadPump",true)!
            .GetMethod("ProcessMainThreadQueue",Any)!.CreateDelegate<Action>();
        pump();
        var observer = Assembly.LoadFrom(path).GetType("ShaderStoryWindow",true)!;
        observer.GetMethod("Start",Any)!.Invoke(null,null);
        var frame = observer.GetMethod("Frame",Any)!.CreateDelegate<Action>();
        var take = observer.GetMethod("Take",Any)!;
        JsonElement Sample(string phase)
        {
            var json = take.Invoke(null,new object[]{phase})!.ToString()!;
            var p = JsonDocument.Parse(json).RootElement.GetProperty("presentation").Clone();
            Console.WriteLine($"DISPLAY phase={phase} " + p.GetRawText().Replace("\r","").Replace("\n",""));
            return p;
        }
        static int N(JsonElement p, string key) => p.GetProperty(key).GetInt32();
        MobDrawNative.PresentationOverride = () => MobDrawNative.PresentProbeFrame(true);
        session.GetMethod("TryLaunchContinue",Any)!.Invoke(null,new object?[]{null});
        Assert(MobDrawNative.Launches == 1, "cold Continue missed native launch");
        MobDrawNative.Fade!();
        MobDrawNative.PresentProbeFrame(true);
        frame();
        Sample("stockCover");
        MobDrawNative.OnPrivateCompile = () => { MobDrawNative.OnPrivateCompile = null; System.Threading.Thread.Sleep(525); };
        MobDrawNative.Factory!();
        frame();
        var covered = Sample("factory");
        Assert(N(covered,"mandatoryMask")==7 && N(covered,"coveredHxslStarts")==3 && N(covered,"coveredGlStarts")==3 &&
            N(covered,"visibleHxslStarts")==0 && N(covered,"visibleGlStarts")==0, "cold factory attribution");
        // Factory already hid the mask, but the display still holds the stock opaque image.
        MobDrawNative.PresentProbeFrame(false, swap:false);
        MobDrawNative.StartPrivateBuilds();
        covered = Sample("renderOnly");
        Assert(N(covered,"swaps")==0 && N(covered,"coveredGlStarts")==1 && N(covered,"coveredHxslStarts")==1, "render advanced the front image without a swap");
        MobDrawNative.PresentProbeFrame(false, render:false);
        frame();
        // Raising the UI flags again does not cover the previous gameplay image.
        MobDrawNative.MainInstance.isLoading = true;
        MobDrawNative.MainInstance.mask.alpha = 1;
        MobDrawNative.StartPrivateBuilds();
        System.Threading.Thread.Sleep(120);
        frame();
        var visible = Sample("parent2");
        Assert(N(visible,"visibleHxslStarts")==1 && N(visible,"visibleGlStarts")==1 && visible.GetProperty("maxVisibleMs").GetDouble()>=120,
            "parent-reload visible gap or private build disappeared");
        MobDrawNative.PresentProbeFrame(false);
        MobDrawNative.StartPrivateBuilds();
        visible = Sample("noGeometry");
        Assert(N(visible,"visibleGlStarts")==1 && N(visible,"coveredGlStarts")==0, "empty loading mask certified a cover");
        MobDrawNative.PresentProbeFrame(true);
        frame();
        Sample("entry");
        System.Threading.Thread.Sleep(120);
        frame();
        covered = Sample("live2");
        Assert(covered.GetProperty("maxVisibleMs").GetDouble()==0, "covered wait charged to gameplay");
        Console.WriteLine("DISPLAY PASS stock swap, covered factory, render without swap, reveal, visible build starts, empty mask, 120ms visible/covered");
    }
}
