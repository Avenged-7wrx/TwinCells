using System;
using dc.hxsl;

public static partial class MobDrawNative
{
    internal static dc.Hook_Main.hook_transition? TransitionSubscriber;
    internal static Action? Fade, Factory, SceneDraw;
    internal static int Launches, Hides, ForcedFrames;
    internal static bool AllowSwap = true;

    public static bool SubscribeTransition(dc.Hook_Main.hook_transition __0) { TransitionSubscriber += __0; return false; }
    public static bool UnsubscribeTransition(dc.Hook_Main.hook_transition __0) { TransitionSubscriber -= __0; return false; }
    public static bool LoadSaveEnum() => false;
    public static bool NativeLaunch() { Launches++; CaptureTransition(); return false; }

    internal static void InstallOrderBoundary()
    {
        Replace(typeof(dc.Hook_Main), "add_transition", nameof(SubscribeTransition));
        Replace(typeof(dc.Hook_Main), "remove_transition", nameof(UnsubscribeTransition));
        Replace(typeof(dc.Main), "launchGame", nameof(NativeLaunch));
        patches.Patch(typeof(dc.LaunchMode.LoadSave).GetConstructor(System.Type.EmptyTypes)!,
            new HarmonyLib.HarmonyMethod(typeof(MobDrawNative), nameof(LoadSaveEnum)));
        PresentationOverride = () => { ForcedFrames++; SubmitOrderFrame(); };
    }

    // A game frame (native) runs Boot.render inside the installed render-event adapter. The
    // forced presentation override models only the scene, clock and swap, as before.
    internal static void SubmitOrderFrame(bool native = false)
    {
        var engine = engineClass.CURRENT;
        if (!engine.ready) return;
        var m = MainInstance;
        bool opaque = m.isLoading && m.mask.visible && m.mask.alpha >= 1 && m.loading.visible &&
            m.loading.bgMask.visible && m.loading.bgMask.alpha >= 1 && m.loading.loadingFlow.visible;
        if (native) renderEnter();
        try
        {
            SceneDraw?.Invoke();
            CurrentDriver.curShader = priorProgram;
        }
        finally { if (native) renderLeave(); }
        engine.lastTime = ++displayClock;
        if (native) NativeFrames++;
        if (!AllowSwap) return;
        windowClass.inst.window.lastFrame = ++displayClock;
        FrontCovered = opaque;
        LoadingSwaps++;
    }

    // Pinned Main.transition captures this factory now. The game calls it after the fade
    // and disposes the cover once, even when LoadSave returns the existing game.
    internal static void CaptureTransition()
    {
        var main = MainInstance;
        var process = main.curProcess;
        main.isLoading = false;
        main.mask.alpha = 0;
        FrontCovered = false;
        HaxeProxy.Runtime.HlFunc<dc.libs.Process> next = () => process;
        void Capture(dc.Main m, int? color, HaxeProxy.Runtime.HlFunc<dc.libs.Process> body,
            HaxeProxy.Runtime.Ref<bool> pause, double? duration, Hashlink.Virtuals.virtual_bossRuneActivated_gameTimeS_level_ data)
        {
            m.isLoading = true;
            Fade = () => { m.mask.alpha = 1; m.curProcess = null!; };
            Factory = () => { m.curProcess = body(); m.isLoading = false; Hides++; };
        }
        if (TransitionSubscriber == null) Capture(main, null, next, default, null, null!);
        else TransitionSubscriber(Capture, main, null, next, default, null, null!);
    }

    // Update N completes the fade; the game renders and presents frame N; update N+1 runs the
    // captured factory (pinned #8397 queues #8398 on the delayer for one frame).
    internal static void CoveredVisit()
    {
        CaptureTransition();
        Fade!();
        SubmitOrderFrame(native: true);
        Factory!();
        SubmitOrderFrame(native: true);
    }

    internal static void StockSlotCold() => maps.GetOrCreateValue(CurrentDriver.programs).Remove(0);
    internal static void StockSlotWarm() => maps.GetOrCreateValue(CurrentDriver.programs)[0] = priorProgram;    internal static void SelectStockMask() => CurrentDriver.selectShader(Blank<RuntimeShader>());
}

public static partial class MobDrawChecks
{
    public static void ShaderOrder(string[] rows, string mode)
    {
        MobDrawNative.KeyRows = rows;
        MobDrawNative.CadenceRun = MobDrawNative.SkipCatalog = MobDrawNative.JoinInPlay = true;
        Initialize();
        MobDrawNative.InstallOrderBoundary();
        var pumpType = session.Assembly.GetType("DeadCellsMultiplayerMod.MainThreadPump", true)!;
        var pump = pumpType.GetMethod("ProcessMainThreadQueue", Any)!.CreateDelegate<Action>();
        var enqueue = pumpType.GetMethod("EnqueueMainThread", Any)!.CreateDelegate<Action<Action>>();
        Field("s_hooksInstalled").SetValue(null, true);
        session.GetField("_steamFriendJoinPageActive", Any)!.SetValue(null, false);
        Setup(false);
        pump();
        Assert(MobDrawNative.TransitionSubscriber != null, "client did not subscribe");
        var guardian = Guardian("ad70e08c");
        void Body(MobDrawNative.ShaderCase row)
        {
            WarmAt();
            MobDrawNative.Use(row);
            mob.spr.shaders = row.Tail;
        }
        (double px, RuntimeShader runtime) Draw(bool impulse)
        {
            if (impulse) ForceOffset(mob, -20, 0);
            before();
            try
            {
                var runtime = MobDrawNative.CurrentLink(mob.spr);
                return (MobDrawNative.DrawProgram(runtime, mob.spr).Px, runtime);
            }
            finally { after(); }
        }

        if (mode == "FrameCost")
        {
            // The subscribed client's render-callback pair (PlayerTint.BeforeRender/AfterRender)
            // with nothing queued, during gameplay and while the opaque loading cover draws.
            double Pair(bool loading, out long bytes)
            {
                MobDrawNative.MainInstance.isLoading = loading;
                MobDrawNative.MainInstance.mask.alpha = loading ? 1 : 0;
                for (int i = 0; i < 32; i++) { before(); after(); }
                var ticks = new long[129];
                long start = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < ticks.Length; i++)
                {
                    long t = System.Diagnostics.Stopwatch.GetTimestamp();
                    before(); after();
                    ticks[i] = System.Diagnostics.Stopwatch.GetTimestamp() - t;
                }
                bytes = GC.GetAllocatedBytesForCurrentThread() - start;
                Array.Sort(ticks);
                return ticks[64] * 1e6 / System.Diagnostics.Stopwatch.Frequency;
            }
            double gameplay = Pair(false, out long gameplayBytes), loading = Pair(true, out long loadingBytes);
            MobDrawNative.MainInstance.isLoading = false;
            Console.WriteLine(FormattableString.Invariant($"FRAME-COST subscribed={MobDrawNative.TransitionSubscriber != null} samples=129 gameplayPairMedianUs={gameplay:F3} gameplayBytes={gameplayBytes} loadingPairMedianUs={loading:F3} loadingBytes={loadingBytes}"));
            Assert(gameplayBytes == 0 && loadingBytes == 0, "subscribed render callbacks allocated");
            return;
        }
        if (mode != "ColdMenuBudget")
        {
            MobDrawNative.CoveredVisit();
            for (int i = 0; i < 10 && MobDrawNative.GpuPrepares < 753; i++) MobDrawNative.CoveredVisit();
            Assert(MobDrawNative.GpuPrepares == 753, "catalog did not settle through the subscribed factory");
            Body(guardian);
            Near(Draw(true).px, 20, "original connection");
        }
        if (mode is "WarmVisit" or "CoverScene")
        {
            if (mode == "CoverScene")
            {
                Body(Guardian("fa790cec"));
                MobDrawNative.LoseProgram(Draw(true).runtime, "Evict");
                Setup(false, keepSession: true);
                Body(guardian);
                Near(Draw(true).px, 20, "queued primary");
            }
            int forces = MobDrawNative.ForcedFrames, builds = MobDrawNative.GpuPrepares, scene = 0, privateBinds = 0, onGameplay = 0;
            bool forcing = false;
            MobDrawNative.PresentationOverride = () => {
                MobDrawNative.ForcedFrames++;
                if (!MobDrawNative.FrontCovered) onGameplay++;
                forcing = true;
                try { MobDrawNative.SubmitOrderFrame(); } finally { forcing = false; }
            };
            // Sample the actor inside every mod-forced scene. The game's own loading frame
            // precedes the factory and is not mod work.
            MobDrawNative.SceneDraw = () => {
                if (forcing && MobDrawNative.MainInstance.isLoading)
                {
                    scene++;
                    if (Draw(false).runtime.id != 0) privateBinds++;
                }
            };
            MobDrawNative.CoveredVisit();
            MobDrawNative.SceneDraw = null;
            Console.WriteLine($"COVER mode={mode} forced={MobDrawNative.ForcedFrames-forces} forcedOnGameplay={onGameplay} forcedScenes={scene} privateBinds={privateBinds} builds={MobDrawNative.GpuPrepares-builds}");
            Assert(onGameplay == 0, "mod-forced scene while gameplay was displayed");
            Assert(mode == "WarmVisit" ? MobDrawNative.ForcedFrames == forces : scene >= 1 && MobDrawNative.GpuPrepares == builds + 1,
                "wrong cover work");
            Assert(privateBinds == 0, "private driver bind inside a forced cover scene");
            Setup(false, keepSession: true);
            Body(guardian);
            Near(Draw(true).px, 20, "reveal after cover-producing scene");
            return;
        }
        if (mode is "MissedLoadingFrame" or "UnswappedLoadingFrame" or "ForcedSceneActor")
        {
            // A queued resident primary, an evicted alternate and the ordinary HUD program bound.
            var alternateRow = Guardian("fa790cec");
            Body(alternateRow);
            MobDrawNative.LoseProgram(Draw(true).runtime, "Evict");
            Setup(false, keepSession: true);
            Body(guardian);
            Near(Draw(true).px, 20, "queued primary");
            MobDrawNative.BindStockUi();
            int forces = MobDrawNative.ForcedFrames, cpu0 = MobDrawNative.Compiles, gpu0 = MobDrawNative.GpuPrepares;
            int forcedOnGameplay = 0, stockOnGameplay = 0, privateOnGameplay = 0, buildsOnGameplay = 0;
            bool inScene = false;
            double heldMs = 0;
            MobDrawNative.PresentationOverride = () => {
                MobDrawNative.ForcedFrames++;
                if (!MobDrawNative.FrontCovered) forcedOnGameplay++;
                MobDrawNative.SubmitOrderFrame();
            };
            // The loading background (h2d.Graphics) selects a stock program in every scene that
            // draws the cover. ForcedSceneActor samples the actor pass instead.
            MobDrawNative.SceneDraw = () => {
                inScene = true;
                try {
                    if (mode == "ForcedSceneActor") Draw(false);
                    else MobDrawNative.SelectStockMask();
                } finally { inScene = false; }
            };
            MobDrawNative.OnDriverSelect = () => {
                if (MobDrawNative.FrontCovered) return;
                if (inScene) stockOnGameplay++; else privateOnGameplay++;
            };
            MobDrawNative.OnGlBuild = () => {
                if (MobDrawNative.FrontCovered) return;
                buildsOnGameplay++;
                long t = System.Diagnostics.Stopwatch.GetTimestamp();
                System.Threading.Thread.Sleep(65);
                heldMs = System.Diagnostics.Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            };
            string path;
            if (mode == "ForcedSceneActor")
            {
                // Level finalization outside the transition factory (the entitiesPostCreate hook),
                // with the loading mask raised but the last presented image still gameplay.
                MobDrawNative.StockSlotCold();
                MobDrawNative.MainInstance.isLoading = true;
                MobDrawNative.MainInstance.mask.alpha = 1;
                MobDrawNative.FrontCovered = false;
                M("PrepareClientLevel", MobDrawNative.MainInstance);
                MobDrawNative.MainInstance.isLoading = false;
                path = "out-of-factory";
            }
            else
            {
                MobDrawNative.CaptureTransition();
                MobDrawNative.Fade!();
                // Frame N: an unready device neither renders nor presents it; a missed swap renders it only.
                if (mode == "MissedLoadingFrame") MobDrawNative.SetDeviceReady(false);
                else MobDrawNative.AllowSwap = false;
                var sceneDraw = MobDrawNative.SceneDraw;
                MobDrawNative.SceneDraw = null;
                MobDrawNative.SubmitOrderFrame(native: true);
                MobDrawNative.SceneDraw = sceneDraw;
                MobDrawNative.SetDeviceReady(true);
                MobDrawNative.AllowSwap = true;
                if (mode == "MissedLoadingFrame") { MobDrawNative.ReplaceBackend(false); MobDrawNative.StockSlotCold(); }
                Assert(!MobDrawNative.FrontCovered, "loading frame was presented");
                MobDrawNative.Factory!();
                path = "factory";
            }
            MobDrawNative.SceneDraw = null;
            MobDrawNative.OnDriverSelect = MobDrawNative.OnGlBuild = null;
            MobDrawNative.PresentationOverride = () => { MobDrawNative.ForcedFrames++; MobDrawNative.SubmitOrderFrame(); };
            Console.WriteLine(FormattableString.Invariant($"GAMEPLAY-HELD mode={mode} path={path} forced={MobDrawNative.ForcedFrames-forces} forcedOnGameplay={forcedOnGameplay} stockSelectsOnGameplay={stockOnGameplay} privateSelectsOnGameplay={privateOnGameplay} glBuildsOnGameplay={buildsOnGameplay} heldMs={heldMs:F3} privateHxSL={MobDrawNative.Compiles-cpu0} privateGL={MobDrawNative.GpuPrepares-gpu0}"));
            Assert(forcedOnGameplay == 0 && stockOnGameplay == 0 && privateOnGameplay == 0 && buildsOnGameplay == 0,
                "mod-forced scene work while the last presented image was gameplay");
            // Stock rendering continues until the game presents a later cover. Its ordinary
            // frames rebuild the stock UI program on a replacement driver in the meantime.
            MobDrawNative.StockSlotWarm();
            MobDrawNative.CoveredVisit();
            Setup(false, keepSession: true);
            Body(alternateRow);
            double recovered = Draw(true).px;
            Setup(false, keepSession: true);
            Body(guardian);
            double primary = Draw(true).px;
            Console.WriteLine($"NEXT-PRESENTED-LOAD mode={mode} alternatePx={recovered} primaryPx={primary}");
            Near(recovered, 20, "alternate after the next presented load");
            Near(primary, 20, "primary after the next presented load");
            return;
        }
        session.GetProperty("NetRef", Any)!.SetValue(null, null);
        pump();
        Assert(MobDrawNative.TransitionSubscriber == null && !MobDrawNative.LinkGuardApplied(), "disconnect did not retire hooks");
        var departed = net;
        bool budget = mode is "MenuBudget" or "ColdMenuBudget";
        int drained = 0;
        if (budget) for (int i = 0; i < 64; i++) enqueue(() => drained++);
        Setup(false);
        Assert(!ReferenceEquals(net, departed), "rejoin reused the departed connection");
        pump();
        Assert(!budget || drained == 64 && MobDrawNative.TransitionSubscriber == null, "menu did not outrun the queue");
        if (mode.Contains("Menu", StringComparison.Ordinal))
        {
            int hides = MobDrawNative.Hides;
            session.GetMethod("TryLaunchContinue", Any)!.Invoke(null, new object?[]{null});
            Assert(MobDrawNative.Launches == 1, "Continue did not reach Main.launchGame");
            pump();
            MobDrawNative.Fade!();
            MobDrawNative.SubmitOrderFrame(native: true);
            Assert(MobDrawNative.FrontCovered, "stock did not present the cover");
            MobDrawNative.AllowSwap = mode != "MenuMissedSwap";
            MobDrawNative.SetDeviceReady(mode != "MenuUnready");
            MobDrawNative.Factory!();
            MobDrawNative.AllowSwap = true;
            MobDrawNative.SetDeviceReady(true);
            MobDrawNative.SubmitOrderFrame(native: true);
            Assert(MobDrawNative.Hides == hides + 1 && !MobDrawNative.FrontCovered, "Continue did not reveal once");
            Setup(false, keepSession: true);
        }
        Body(guardian);
        if (mode == "Priority")
        {
            guardian.Tail!.s.priority = 11;
            Near(Draw(true).px, 0, "unknown priority on gameplay");
            MobDrawNative.CoveredVisit();
            Setup(false, keepSession: true);
            Body(guardian);
        }
        int cpu = MobDrawNative.Compiles, gpu = MobDrawNative.GpuPrepares, misses = MobDrawNative.ColdRequests;
        var first = Draw(true);
        int corrected = first.px == 20 ? 1 : 0;
        for (int i = 1; i < 60; i++)
        {
            var sample = Draw(true);
            if (sample.px != 0 && sample.runtime.id != 0) corrected++;
        }
        Console.WriteLine($"ORDER mode={mode} drained={drained} firstPx={first.px} corrected={corrected}/60 visibleHxSL={MobDrawNative.Compiles-cpu} visibleGL={MobDrawNative.GpuPrepares-gpu} stockMisses={MobDrawNative.ColdRequests-misses}");
        Assert(corrected == 60 && MobDrawNative.Compiles == cpu && MobDrawNative.GpuPrepares == gpu &&
            MobDrawNative.ColdRequests == misses, "first eligible guardian lost verified smoothing");
    }
}
