// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;

namespace TwinCells.Tests.Parts.G10;

internal static class DualSenseCases
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;

    internal static void Boundaries(Sc sc)
    {
        CheckDormantFrames(sc);
        CheckReadinessBoundary(sc);
        CheckSelectedPadRemovalHook(sc);
        CheckReconnect(sc);
        CheckIdleExitDuringStalledProbe(sc);
        CheckExitFromMessagePump(sc);
        CheckLossCleanup(sc);
        DualSenseNativeRouteCases.Run(sc);
        DualSenseInstallCases.Run(sc);
    }

    private static void CheckLossCleanup(Sc sc)
    {
        var sdl = new FakeSdl();
        using var output = new DualSenseOutput(4, false, false, _ => { }, _ => 1, () => sdl,
            enabled => ModuleHost.SetFrameEnabled(ModuleId.Pad, enabled));
        var feedback = new DualSenseFeedback();
        void Set(string name, object value) => typeof(DualSenseFeedback).GetField(name, PrivateInstance)!.SetValue(feedback, value);
        Set("_output", output);
        var run = typeof(ModuleHost).GetField("s_run", PrivateStatic)!.GetValue(null)!;
        var frames = run.GetType().GetField("FrameSlots")!;
        bool HasPadFrame() => ((Array)frames.GetValue(run)!).Length == 2;
        int originalRecords = HookHub.InstallLines().Count;
        for (uint id = 1; id <= 3; id++)
        {
            sdl.IsConnected = true;
            output.WatchPads([id], id);
            sc.True(SpinWait.SpinUntil(() => output.Eligibility(id) != PadFeedback.None && HasPadFrame(), 5000),
                "a supported device arms the row");
            Set("_gamePadId", id);
            Set("_selected", id);
            Set("_nextPoll", long.MaxValue);
            Set("_hookFeatures", PadFeedback.Triggers);
            Set("_hookStep", DualSenseHooks.NativeFeedbackSteps);
            HookHub.AddEvent(ModuleId.Pad, Events.DrawEvent, (Action)OnDraw);
            output.Select(id, 1);
            sc.True(SpinWait.SpinUntil(() => DualSenseOutput.FeaturesOf(output.Status) != PadFeedback.None, 5000), "output acquired");
            feedback.Frame();
            sdl.IsConnected = false;
            sc.True(SpinWait.SpinUntil(() => output.Eligibility(id) == PadFeedback.None, 5000), "worker publishes removal");
            sc.True(HasPadFrame(), "row stays armed for game-thread cleanup");
            feedback.Frame();
            sc.True(SpinWait.SpinUntil(() => output.SelectionAcknowledged, 5000), "selection reset was consumed");
            if (HasPadFrame())
                feedback.Frame();
            sc.True(!HasPadFrame() && Events.DrawSubscribers == 0, "cleanup removes the late callback and frame membership");
            sc.Equal(originalRecords, HookHub.InstallLines().Count, "reconnect does not retain late rolled-back journal records");
        }
    }

    private static void OnDraw() { }

    private static void CheckDormantFrames(Sc sc)
    {
        int ticks = 0;
        var row = ModuleTable.Row(ModuleId.Pad);
        var table = sc.Table().Select(r => r.Id == row.Id
            ? row.WithCreate(_ => new ModuleInstance(new object(), new CoopPadFix().Initialize, _ => ticks++))
            : r).ToArray();
        var prior = Environment.GetEnvironmentVariable(PadFixRules.PartSwitch);
        try
        {
            Environment.SetEnvironmentVariable(PadFixRules.PartSwitch, "1");
            sc.Install(table, 18, 27);
        }
        finally
        {
            Environment.SetEnvironmentVariable(PadFixRules.PartSwitch, prior);
            // Subsequent scenarios run in this child too.
            PadFixStatus.Disabled = false;
            typeof(CoopPadFix).GetField("InstallAttempted", PrivateStatic)!.SetValue(null, false);
        }

        for (int i = 0; i < 10_000; i++)
            ModuleHost.Frame(0.01);
        sc.Equal(0, ticks, "COOP_PAD_DISABLE takes zero frame callbacks through the real initializer");
        var cold = typeof(DualSenseHooks).GetMethod("Install", PrivateStatic)!;
        var active = typeof(DualSenseHooks).GetMethod("InstallFeedbackHooks", PrivateStatic)!;
        sc.True(!AttachesMobHook(cold) && AttachesMobHook(active),
            "the hot mob adapter attaches only at the eligibility boundary");
        ModuleHost.SetFrameEnabled(ModuleId.Pad, true);
        ModuleHost.Frame(0.01);
        sc.Equal(1, ticks, "an eligibility edge schedules feedback");
        sc.Seq(new[] { 18 }, World.FrameOrder.Distinct(), "the other row keeps its frame callbacks");
        sc.Equal(10_001, World.FrameOrder.Count, "the other frame row runs on every tick");
        ModuleHost.SetFrameEnabled(ModuleId.Pad, false);
        ModuleHost.Frame(0.01);
        sc.Equal(1, ticks, "removing the eligibility edge stops callbacks");
        prior = Environment.GetEnvironmentVariable(DualSenseFeedback.Disable);
        try
        {
            Environment.SetEnvironmentVariable(DualSenseFeedback.Disable, "1");
            ModuleHost.SetFrameEnabled(ModuleId.Pad, true);
            DualSenseHooks.Install();
            ModuleHost.Frame(0.01);
            sc.Equal(1, ticks, "TC_DUALSENSE_DISABLE leaves feedback dormant");
        }
        finally { Environment.SetEnvironmentVariable(DualSenseFeedback.Disable, prior); }
    }

    private static bool AttachesMobHook(MethodBase entry) => PatchProcessor.GetOriginalInstructions(entry)
        .Any(instruction => instruction.operand is MethodInfo method && method.Name == "BeforeMobDeathCheck");

    private static void CheckReadinessBoundary(Sc sc)
    {
        var method = typeof(DualSenseFeedback).GetMethod("Sample", PrivateInstance)!;
        var calls = PatchProcessor.GetOriginalInstructions(method).Select(x => x.operand).OfType<MethodInfo>();
        sc.True(calls.Any(m => m.DeclaringType?.FullName == "dc.Entity" && m.Name == "moveBlocked"),
            "live readiness consults the native movement predicate");
        sc.True(!calls.Any(m => m.Name == "canUseActiveSkill"), "sampling never plays refusal effects");
    }

    private static void CheckSelectedPadRemovalHook(Sc sc)
    {
        using var resource = typeof(ModuleHost).Assembly.GetManifestResourceStream(ModuleHost.PatchMethodsResource)!;
        using var reader = new StreamReader(resource);
        string methods = reader.ReadToEnd();
        sc.True(methods.Contains("event:dc.tool.Hook_Controller::onAnyPadDisabled", StringComparison.Ordinal),
            "registered removal targets the method that calls Boot's overwritten callback");
        sc.True(!methods.Contains("event:dc.tool.Hook_Controller::onPadDisabled", StringComparison.Ordinal),
            "the unused default callback is absent");
    }

    private static void CheckReconnect(Sc sc)
    {
        var sdl = new FakeSdl();
        using var output = new DualSenseOutput(4, false, false, _ => { }, _ => 1, () => sdl);
        var feedback = new DualSenseFeedback();
        var type = typeof(DualSenseFeedback);
        var dirty = type.GetField("_loadoutDirty", PrivateInstance)!;
        type.GetField("_output", PrivateInstance)!.SetValue(feedback, output);
        type.GetField("_selected", PrivateInstance)!.SetValue(feedback, 1u);
        type.GetField("_nextPoll", PrivateInstance)!.SetValue(feedback, long.MaxValue);

        output.Select(1, 1);
        sc.True(SpinWait.SpinUntil(() => DualSenseOutput.FeaturesOf(output.Status) != PadFeedback.None, 5000), "fake pad acquired");
        feedback.Frame();
        dirty.SetValue(feedback, false);
        output.Select(0, 0);
        sc.True(SpinWait.SpinUntil(() => output.SelectionAcknowledged, 5000), "worker acknowledges the selection reset");
        feedback.Frame();
        output.Select(1, 1);
        sc.True(SpinWait.SpinUntil(() => DualSenseOutput.FeaturesOf(output.Status) != PadFeedback.None, 5000), "fake pad reacquired");
        feedback.Frame();
        sc.Equal(true, (bool)dirty.GetValue(feedback)!, "returning trigger capability invalidates the old slot cache");
        for (int i = 0; i < 10_000; i++)
            feedback.Frame();
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 100_000; i++)
            feedback.Frame();
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        sc.Equal(0L, bytes, "unchanged non-due frames with a pad allocate zero bytes");
        Console.WriteLine($"DS pad steady frames=100000 elapsed_ms={elapsed:F3} allocated_bytes={bytes}");
    }

    private static void CheckIdleExitDuringStalledProbe(Sc sc)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var sdl = new FakeSdl { BeforeFind = () => { entered.Set(); release.Wait(5000); } };
        using var output = new DualSenseOutput(4, false, false, _ => { }, _ => 1, () => sdl);
        var feedback = new DualSenseFeedback();
        typeof(DualSenseFeedback).GetField("_output", PrivateInstance)!.SetValue(feedback, output);
        var active = typeof(DualSenseHooks).GetField("s_feedback", PrivateStatic)!;
        active.SetValue(null, feedback);
        try
        {
            output.WatchPads([1], 1);
            sc.True(entered.Wait(5000), "SDL probe is stalled with no published capabilities");
            int originals = 0;
            var clock = Stopwatch.StartNew();
            sc.True(TryExit(() => { originals++; return true; }), "idle close passes immediately during a stalled probe");
            sc.Equal(1, originals, "idle close calls the original once");
            sc.True(clock.ElapsedMilliseconds < 300 && !output.Stopped, "accepted teardown does not join the worker");
            Console.WriteLine($"DS idle exit originals={originals} elapsed_ms={clock.Elapsed.TotalMilliseconds:F3}");
        }
        finally
        {
            release.Set();
            DualSenseHooks.Uninstall();
            SpinWait.SpinUntil(() => output.Stopped, 5000);
        }
    }

    private static void CheckExitFromMessagePump(Sc sc)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var sdl = new FakeSdl { DuringStiffWrite = () => { inside.Set(); release.Wait(5000); }, RejectNeutral = true };
        using var output = new DualSenseOutput(4, false, false, _ => { }, _ => 1, () => sdl);
        var feedback = new DualSenseFeedback();
        typeof(DualSenseFeedback).GetField("_output", PrivateInstance)!.SetValue(feedback, output);
        var active = typeof(DualSenseHooks).GetField("s_feedback", PrivateStatic)!;
        active.SetValue(null, feedback);
        int originals = 0;
        bool accept = false, stiffAtExit = false;
        int thread = Environment.CurrentManagedThreadId, exitThread = 0;
        bool Original()
        {
            originals++;
            stiffAtExit |= sdl.Stiff;
            exitThread = Environment.CurrentManagedThreadId;
            return accept;
        }

        using var window = new FakeExitWindow(feedback, () => TryExit(Original));
        try
        {
            output.Select(1, 1);
            sc.True(SpinWait.SpinUntil(() => output.Status != 0, 5000), "wired trigger pad acquired");
            output.Publish(output.Status, new TriggerChange(TriggerSides.Both, TriggerSides.Both), null, false);
            sc.True(inside.Wait(5000) && sdl.Stiff, "driver stalls after making both triggers stiff");
            var clock = Stopwatch.StartNew();
            sc.Equal(false, TryExit(Original), "close defers for a possibly in-flight trigger write");
            double enqueueMs = clock.Elapsed.TotalMilliseconds;
            PumpMessages(() => false, 150);
            sc.True(!window.DispatchClose() && originals == 0, "a stalled driver cannot post a close");
            release.Set();
            sc.True(PumpMessages(() => Volatile.Read(ref sdl.Rejections) > 0, 1000), "worker attempts to clear both triggers");
            PumpMessages(() => false, 150);
            sc.True(!window.DispatchClose() && originals == 0 && sdl.Stiff, "a rejected reset keeps the close deferred");

            sdl.RejectNeutral = false;
            bool neutralBeforePost = false, received = false;
            bool retried = PumpMessages(() => received || (received = window.DispatchClose(() =>
            {
                neutralBeforePost = !sdl.Stiff;
                sc.Equal(0, originals, "posting the queued close does not call Boot");
                DualSenseHooks.RetryExit();
            })), 1000);
            sc.True(retried && neutralBeforePost && originals == 1 && exitThread == thread &&
                !stiffAtExit && window.NormalCloses == 1,
                "one ordinary game-window close follows neutralization with no frames");
            Console.WriteLine($"DS active exit enqueue_ms={enqueueMs:F3} close_posted={retried} normal_closes={window.NormalCloses} neutral_before_post={neutralBeforePost} originals={originals} stiff_at_exit={stiffAtExit}");
            if (!retried)
                return;
            sc.True(ReferenceEquals(feedback, active.GetValue(null)) && !feedback.Faulted, "native veto keeps feedback alive");
            PumpMessages(() => false, 50);
            sc.True(!window.DispatchClose() && originals == 1, "native veto leaves no duplicate close in the queue");

            accept = true;
            output.Select(2, 1);
            sc.True(SpinWait.SpinUntil(() => DualSenseOutput.FeaturesOf(output.Status) != PadFeedback.None, 5000),
                "output can reacquire after veto");
            output.Publish(output.Status, new TriggerChange(TriggerSides.Both, TriggerSides.Both), null, false);
            sc.True(SpinWait.SpinUntil(() => sdl.Stiff, 5000), "second pad is stiff");
            sdl.RejectNeutral = true;
            sc.Equal(false, TryExit(Original), "second close waits for reset");
            PumpMessages(() => false, 150);
            sc.True(!window.DispatchClose() && originals == 1, "failed reset cannot post the second close");
            sdl.Stiff = false;
            sdl.IsConnected = false;
            sc.True(PumpMessages(() => originals == 2 || window.DispatchClose(), 1000), "confirmed unplug lets the queued close proceed");
            sc.True(originals == 2 && !stiffAtExit && active.GetValue(null) == null && feedback.Faulted,
                "accepted close retires feedback");
            sc.True(SpinWait.SpinUntil(() => output.Stopped, 5000), "confirmed exit retires the worker");
        }
        finally
        {
            release.Set();
            sdl.RejectNeutral = false;
            DualSenseHooks.Uninstall();
            SpinWait.SpinUntil(() => output.Stopped, 5000);
        }
    }

    // A hidden window provides the SDL window-data property and records the messages
    // forwarded to the original procedure, without loading SDL or the game.
    internal sealed class FakeExitWindow : IDisposable
    {
        private const uint CloseMessage = 0x0010;
        private readonly nint _window;
        private readonly WindowProc _procedure;
        private readonly Func<bool> _close;
        private readonly nint _data = Marshal.AllocHGlobal(IntPtr.Size);
        internal int NormalCloses { get; private set; }

        internal FakeExitWindow(DualSenseFeedback feedback, Func<bool> close)
        {
            _close = close;
            _procedure = OnMessage;
            _window = CreateWindowExW(0, "Static", "", 0, 0, 0, 1, 1, 0, 0, 0, 0);
            try
            {
                nint pointer = _data;
                Marshal.WriteIntPtr(_data, pointer);
                if (_window == 0 || SetPropW(_window, "SDL_WindowData", _data) == 0 ||
                    SetWindowSubclass(_window, _procedure, 0, 0) == 0)
                    throw new InvalidOperationException("Could not create the exit fixture window.");
                typeof(DualSenseFeedback).GetField("_windowPointer", PrivateInstance)!.SetValue(feedback, pointer);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal bool DispatchClose(Action? beforeDispatch = null)
        {
            if (PeekMessageW(out var message, _window, CloseMessage, CloseMessage, 1) == 0)
                return false;
            beforeDispatch?.Invoke();
            DispatchMessageW(ref message);
            return true;
        }

        private nint OnMessage(nint window, uint message, nuint wParam, nint lParam, nuint id, nint data)
        {
            if (message != CloseMessage)
                return DefSubclassProc(window, message, wParam, lParam);
            if (wParam == 0 && lParam == 0)
                NormalCloses++;
            _close();
            return 0;
        }

        public void Dispose()
        {
            if (_window != 0)
                DestroyWindow(_window);
            Marshal.FreeHGlobal(_data);
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint WindowProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nint data);

        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style,
            int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int SetPropW(nint window, string name, nint data);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int DestroyWindow(nint window);

        [DllImport("comctl32.dll", ExactSpelling = true)]
        private static extern int SetWindowSubclass(nint window, WindowProc procedure, nuint id, nint data);

        [DllImport("comctl32.dll", ExactSpelling = true)]
        private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    }

    internal static bool PumpMessages(Func<bool> done, int milliseconds)
    {
        const uint timer = 0x0113;
        var clock = Stopwatch.StartNew();
        while (!done() && clock.ElapsedMilliseconds < milliseconds)
        {
            while (PeekMessageW(out var message, 0, timer, timer, 1) != 0)
                DispatchMessageW(ref message);
            Thread.Sleep(1);
        }
        return done();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int PeekMessageW(out Message message, nint window, uint min, uint max, uint remove);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DispatchMessageW(ref Message message);

    internal static bool TryExit(Func<bool> original)
    {
        var entry = typeof(DualSenseHooks).GetMethod("AroundExit", PrivateStatic)!;
        var parameters = entry.GetParameters();
        var boot = Expression.Parameter(parameters[1].ParameterType);
        var callback = Expression.Lambda(parameters[0].ParameterType, Expression.Invoke(Expression.Constant(original)), boot).Compile();
        return (bool)entry.Invoke(null, new object?[] { callback, null })!;
    }

    internal sealed class FakeSdl : ISdlPadApi
    {
        internal int Closes, Rejections;
        internal Action? BeforeFind, DuringStiffWrite;
        internal volatile bool IsConnected = true, Stiff, RejectNeutral;
        public string Instance => "fixture SDL";
        public string Error => "fixture rejection";
        public bool HasStockHaptic(nint pad) => true;
        public nint Find(uint id)
        {
            BeforeFind?.Invoke();
            return (nint)id;
        }
        public nint Open(uint id) => (nint)id;
        public void Close(nint pad) => Interlocked.Increment(ref Closes);
        public bool Connected(nint pad) => IsConnected;
        public nint OpenStock(nint pad) => 0;
        public void CloseStock(nint haptic) { }
        public uint StockDuration(nint haptic) => 0;
        public bool PlayStock(nint haptic, double strength, uint duration) => true;
        public nint OpenTriggers(nint pad) => pad;
        public void CloseTriggers(nint hid) { }
        public SdlPadIdentity Identify(nint pad, uint id) => new(6, 6, 0x054C, 0x0CE6, true, false, false, true, true);
        public int Send(nint pad, byte[] packet)
        {
            bool stiff = packet[10] == 0x21 || packet[21] == 0x21;
            if (!stiff && Stiff && RejectNeutral)
            {
                Interlocked.Increment(ref Rejections);
                return -1;
            }
            Stiff = stiff;
            if (stiff)
                DuringStiffWrite?.Invoke();
            return 48;
        }
        public bool Rumble(nint pad, MotorPulse pulse) => true;
    }
}
