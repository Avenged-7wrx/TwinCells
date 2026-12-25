using System;
using System.Linq;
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
        if (mode == "LoadingScreen")
        {
            LoadingScreens(row => { Setup(false, keepSession: true); Body(row); return Draw(true).px; });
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

    // A walk through a door builds all maps of the next floor under one loading screen, and each of them passes
    // Level.entitiesPostCreate. In the first in-game runs (T1-E, F and G) every map cost the guest 0.48 s: 3.5 to 5.5 s more
    // than the host on a floor with seven to ten maps, and nothing if the whole floor came through one Main.transition.
    private static void LoadingScreens(Func<MobDrawNative.ShaderCase, double> px)
    {
        var main = MobDrawNative.MainInstance;
        var prepared = MobDrawNative.CountPrepared();
        int failed = 0, floors = 0;
        // One material takes 3 ms of the compiler and 8 ms of the driver, so the whole catalog needs many floors, as in the game.
        static void Busy(int ms)
        {
            long end = System.Diagnostics.Stopwatch.GetTimestamp() + ms * System.Diagnostics.Stopwatch.Frequency / 1000;
            while (System.Diagnostics.Stopwatch.GetTimestamp() < end) System.Threading.Thread.SpinWait(32);
        }
        MobDrawNative.OnPrivateCompile = () => Busy(3);
        MobDrawNative.OnGlBuild = () => Busy(8);
        int onGameplay = 0;
        MobDrawNative.PresentationOverride = () => {
            MobDrawNative.ForcedFrames++;
            if (!MobDrawNative.FrontCovered) onGameplay++;
            // A swap waits for the display.
            System.Threading.Thread.Sleep(5);
            MobDrawNative.SubmitOrderFrame();
        };
        // A map passes the mod's own hook. What follows there belongs to the enemies of the map and not to this test.
        var stop = new OperationCanceledException();
        Field("RoomCreated").SetValue(null, (Action<dc.pr.Level>)(_ => throw stop));
        var hook = ms.GetMethod("Hook_Level_entitiesPostCreate", Any)!.CreateDelegate<Action<dc.pr.Hook_Level.orig_entitiesPostCreate, dc.pr.Level>>();
        void Room()
        {
            try { hook(_ => { }, level); throw new InvalidOperationException("the hook has not reached the room"); }
            catch (OperationCanceledException reached) when (ReferenceEquals(reached, stop)) { }
        }
        // What the held door of the guest calls in each frame (CoopSyncFixes.TickNativeTransitionGates).
        var held = ms.GetMethod("PrepareWhileWaiting", Any)?.CreateDelegate<Action>();
        // The floor of one seat: how long the mod keeps the loading screen, in ms, how much it prepares meanwhile, and its frames.
        (double Ms, int Builds, int Forced, double First, double Late, int Waiting) Floor(int maps, int rtt)
        {
            main.isLoading = false; main.mask.alpha = 0;
            for (int i = 0; i < 3; i++) MobDrawNative.SubmitOrderFrame(native: true);
            main.isLoading = true; main.mask.alpha = 1;
            MobDrawNative.SubmitOrderFrame(native: true);
            double ms = 0, first = 0;
            int builds = MobDrawNative.GpuPrepares, forced = MobDrawNative.ForcedFrames;
            // The door waits under the cover until the host has built his floor and his line is here. T1-F: 32 to 126 frames.
            double line = 300 + rtt, late;
            long door = System.Diagnostics.Stopwatch.GetTimestamp();
            while ((late = System.Diagnostics.Stopwatch.GetElapsedTime(door).TotalMilliseconds - line) < 0)
            {
                System.Threading.Thread.Sleep(5);
                MobDrawNative.SubmitOrderFrame(native: true);
                held?.Invoke();
            }
            int waiting = MobDrawNative.GpuPrepares - builds;
            for (int map = 0; map < maps; map++)
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                Room();
                double took = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (map == 0) first = took;
                ms += took;
            }
            main.isLoading = false; main.mask.alpha = 0;
            MobDrawNative.SubmitOrderFrame(native: true);
            return (ms, MobDrawNative.GpuPrepares - builds, MobDrawNative.ForcedFrames - forced, first, late, waiting);
        }
        void Row(bool ok, string what) { if (!ok) failed++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} LOADING-SCREEN {what}"); }

        MobDrawNative.ShaderCase Enemy(params System.Type[] stages) => MobDrawNative.Catalog.Single(row =>
        {
            int i = 0;
            for (var n = row.Tail; n != null; n = n.next) if (i >= stages.Length || n.s.GetType() != stages[i++] || n.s.constBits != 0) return false;
            return i == stages.Length && row.Pass == "ad70e08c" && row.Bits == 7;
        });
        var guardian = Guardian("ad70e08c");
        // The ordinary bodies are the slots 3 to 65 of the catalog, and this one stands at 218: the Concierge and the last boss.
        var marked = Enemy(typeof(dc.shader.Outline), typeof(dc.shader.NormalMap), typeof(dc.shader.DirLighted));
        var concierge = Enemy(typeof(dc.shader.NormalMap), typeof(dc.shader.DirLighted), typeof(dc.shader.GlowKey), typeof(dc.shader.ColorMap));
        // One of the last materials, and its game gives the first effect another priority than the catalog knows.
        var odd = Enemy(typeof(dc.shader.Reflected), typeof(dc.shader.NormalMap), typeof(dc.shader.DirLighted), typeof(dc.shader.GlowKey), typeof(dc.shader.ColorMap));
        double Odd()
        {
            int stock = odd.Tail!.s.priority;
            odd.Tail.s.priority = 5;
            try { return px(odd); }
            finally { odd.Tail.s.priority = stock; }
        }
        var netRef = session.GetProperty("NetRef", Any)!;
        var hostNet = Blank<NetNode>();
        foreach (var (field, value) in new (string, object)[] { ("ID", 1), ("_role", Enum.Parse(node.Assembly.GetType("NetRole")!, "Host")),
            ("_useSteamTransport", true), ("_cts", new System.Threading.CancellationTokenSource()), ("_sync", new object()) })
            node.GetField(field, Any)!.SetValue(hostNet, value);
        foreach (int rtt in new[] { 30, 120, 250 })
        {
            // Another file cache needs every material again.
            MobDrawNative.ReplaceBackend(true);
            foreach (int maps in new[] { 3, 7, 10 })
            {
                netRef.SetValue(null, hostNet);
                Assert(hostNet.IsHost && hostNet.IsAlive, "the host is no host");
                var host = Floor(maps, rtt);
                netRef.SetValue(null, net);
                int before = prepared();
                var guest = Floor(maps, rtt);
                floors++;
                bool whole = prepared() == 753;
                // The budget, the material that runs over it and the frame behind it.
                Row(host.Builds == 0 && host.Forced == 0 && host.Ms < 20, FormattableString.Invariant($"rtt={rtt} maps={maps} host: {host.Ms:F0} ms, prepared {host.Builds}"));
                Row(guest.Ms < 600, FormattableString.Invariant($"rtt={rtt} maps={maps} guest: {guest.Ms:F0} ms on the loading screen, {guest.First:F0} ms of it for the first map, forced frames {guest.Forced}"));
                // The time that the door waits anyway is not lost, and it does not wait longer for that. The first floor behind a new
                // file cache has nothing to go on with.
                Row((whole || maps == 3 || guest.Waiting >= (300 + rtt) / 33) && guest.Late < 100, FormattableString.Invariant($"rtt={rtt} maps={maps} guest: {guest.Waiting} prepared while his door waited, and it has opened {guest.Late:F0} ms behind the host's line"));
                // What is left over comes with the next floors, and never while the player plays. What he has met comes first.
                int cpu = MobDrawNative.Compiles, gpu = MobDrawNative.GpuPrepares;
                double first = px(guardian), body = px(marked), boss = px(concierge), strange = Odd();
                Row((whole || guest.Builds > 10) && first == 20 && cpu == MobDrawNative.Compiles && gpu == MobDrawNative.GpuPrepares && onGameplay == 0,
                    $"rtt={rtt} maps={maps} guest: prepared {guest.Builds} here and {prepared()} in all (before {before}), first guardian px={first}, built while he plays {MobDrawNative.GpuPrepares - gpu}, forced frames over the game {onGameplay}");
                Row(maps == 3 || body == 20 && boss == 20 && strange == 20, $"rtt={rtt} maps={maps} guest: smoothed px of a marked enemy {body}, the Concierge {boss} and one with a priority of its own {strange}{(maps == 3 ? ", not asked for on the first floor" : "")}");
            }
        }
        // He meets an enemy whose effects are prepared, but for another pass. It is drawn raw, and the next loading screen has it.
        MobDrawNative.ReplaceBackend(true);
        Floor(3, 30);
        static string Effects(MobDrawNative.ShaderCase row)
        {
            string text = "";
            for (var n = row.Tail; n != null; n = n.next) text += FormattableString.Invariant($"{n.s.instance.id}:{n.s.priority} ");
            return text;
        }
        var ready = MobDrawNative.Catalog.Where(row => row.Tail != null && px(row) == 20).ToHashSet();
        var known = ready.Select(Effects).ToHashSet();
        var others = MobDrawNative.Catalog.Where(row => row.Tail != null && !ready.Contains(row) && known.Contains(Effects(row))).ToArray();
        Assert(others.Length != 0, "no effects are prepared for one pass only");
        MobDrawNative.ForgetMet();
        double early = others.Sum(px);
        Floor(1, 30);
        Row(early == 0 && others.All(row => px(row) == 20), $"effects that were prepared for another pass only: {others.Length} materials, px={early}, behind the next loading screen {string.Join(' ', others.Select(px))}");
        MobDrawNative.OnPrivateCompile = MobDrawNative.OnGlBuild = null;
        while (prepared() < 753 && floors++ < 40) Floor(1, 30);
        Row(prepared() == 753, $"the whole catalog is there after {floors} floors ({prepared()} of 753)");
        var warm = Floor(10, 120);
        Row(warm.Forced == 0 && warm.Builds == 0, FormattableString.Invariant($"a floor with nothing left to prepare: {warm.Ms:F1} ms, forced frames {warm.Forced}"));
        // The game's memory has been collected, and the same cache, driver and programs come under other wrappers.
        MobDrawNative.RewrapNatives();
        double kept = px(guardian);
        warm = Floor(10, 120);
        Row(kept == 20 && px(guardian) == 20 && warm.Forced == 0 && warm.Builds == 0, FormattableString.Invariant($"the same objects under new wrappers: guardian px={kept} and {px(guardian)} behind the next floor, {warm.Ms:F1} ms, prepared again {warm.Builds}"));
        // The catalog does not know this one. He meets it on every floor, and no loading screen shows a frame more for that.
        var unknown = guardian.Tail!.s.instance;
        guardian.Tail.s.instance = MobDrawNative.OtherInstance();
        double raw = px(guardian);
        guardian.Tail.s.instance = unknown;
        warm = Floor(10, 120);
        Row(raw == 0 && warm.Forced == 0 && warm.Builds == 0, FormattableString.Invariant($"after an enemy that the catalog does not know (px={raw}): {warm.Ms:F1} ms, forced frames {warm.Forced}"));
        Field("RoomCreated").SetValue(null, null);
        Assert(failed == 0, failed + " loading screen rows failed");
    }
}
