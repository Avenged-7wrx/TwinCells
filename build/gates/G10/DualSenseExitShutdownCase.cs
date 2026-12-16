// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;

namespace TwinCells.Tests.Parts.G10;

// Each replay runs in its own G10 PowerShell child and initiates real CLR shutdown.
internal static class DualSenseExitShutdownCase
{
    private static readonly ManualResetEventSlim s_ready = new(), s_retired = new(), s_tickReturned = new();
    private static readonly object s_logGate = new();
    private static readonly FieldInfo s_active = AccessTools.DeclaredField(typeof(DualSenseHooks), "s_feedback");
    private static readonly MethodInfo s_retry = AccessTools.DeclaredMethod(typeof(DualSenseHooks), "RetryExit");
    private static DualSenseCases.FakeExitWindow s_window = null!;
    private static readonly MethodInfo s_boot = AccessTools.PropertyGetter(Assembly.Load("GameProxy").GetType("dc.Boot", throwOnError: true)!, "Class");
    private static string s_trace = "";
    private static int s_bootEntries, s_exitEntries, s_nativeRequests, s_lateEntries, s_queuedCloses;

    public static void Run(string trace, string hold)
    {
        s_trace = trace;
        var pad = new DualSenseCases.FakeSdl();
        using var output = new DualSenseOutput(4, false, false, _ => { }, _ => 1, () => pad);
        var feedback = new DualSenseFeedback();
        AccessTools.DeclaredField(typeof(DualSenseFeedback), "_output").SetValue(feedback, output);
        s_active.SetValue(null, feedback);
        if (hold is "direct" or "permanent" or "stalled")
        {
            using var held = new ManualResetEventSlim();
            if (hold == "stalled")
                pad.DuringStiffWrite = () => held.Wait(5000);
            output.Select(1, 1);
            if (!SpinWait.SpinUntil(() => DualSenseOutput.FeaturesOf(output.Status) == PadFeedback.Triggers, 5000))
                throw new TimeoutException("direct exit acquire");
            output.Publish(output.Status, new TriggerChange(TriggerSides.Both, TriggerSides.Both), null, false);
            if (!SpinWait.SpinUntil(() => pad.Stiff, 5000)) throw new TimeoutException("direct exit resistance");
            pad.RejectNeutral = true;
            var releaser = new Thread(() =>
            {
                if (SpinWait.SpinUntil(() => Volatile.Read(ref pad.Rejections) != 0, 5000))
                    pad.RejectNeutral = false;
            }) { IsBackground = true };
            if (hold == "direct") releaser.Start();
            var direct = AccessTools.DeclaredMethod(typeof(DualSenseHooks), "ProcessExit").CreateDelegate<EventHandler>();
            AppDomain.CurrentDomain.ProcessExit += (sender, args) =>
            {
                var elapsed = Stopwatch.StartNew();
                direct(sender, args);
                bool observed = hold == "direct" ? !pad.Stiff && pad.Rejections > 0 && output.Stopped :
                    elapsed.ElapsedMilliseconds < 1000 && pad.Stiff && (hold == "stalled" || pad.Rejections > 0);
                Log($"shutdown_observer pass={observed} direct=True mode={hold} elapsed_ms={elapsed.ElapsedMilliseconds} rejected={pad.Rejections} stiff={pad.Stiff} workerStopped={output.Stopped}");
            };
            Environment.Exit(0);
        }
        using var window = new DualSenseCases.FakeExitWindow(feedback, NativeStandIn);
        s_window = window;

        var patch = new Harmony("TwinCells.Tests.G10.CLRShutdown");
        var exit = AccessTools.PropertyGetter(s_boot.ReturnType, "exit");
        patch.Patch(s_boot, prefix: GenericMethod(nameof(BootStandIn), s_boot.ReturnType));
        patch.Patch(exit, prefix: GenericMethod(nameof(ExitFieldStandIn), exit.ReturnType));
        switch (hold)
        {
            case "acknowledged":
                patch.Patch(AccessTools.DeclaredMethod(typeof(DualSenseFeedback), "PollExit"), postfix: Method(nameof(HoldAcknowledgedTick)));
                break;
            case "before-dispatch":
                patch.Patch(AccessTools.DeclaredMethod(typeof(DualSenseExitPump), "PostClose"),
                    prefix: Method(nameof(WaitBeforeDispatch)));
                break;
            case "queued":
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(hold));
        }
        if (hold != "queued")
            patch.Patch(s_retry, postfix: Method(nameof(RetryReturned)));

        var handler = AccessTools.DeclaredMethod(typeof(DualSenseHooks), "ProcessExit").CreateDelegate<EventHandler>();
        int owner = Environment.CurrentManagedThreadId;
        AppDomain.CurrentDomain.ProcessExit += (sender, args) =>
        {
            var clock = Stopwatch.StartNew();
            handler(sender, args);
            clock.Stop();
            Log($"teardown_returned elapsed_ms={clock.Elapsed.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture)} feedback_cleared={s_active.GetValue(null) == null}");
            s_retired.Set();
            bool returned = s_tickReturned.Wait(2500);
            int expectedQueued = hold == "queued" ? 1 : 0;
            bool pass = returned && Environment.CurrentManagedThreadId != owner &&
                s_active.GetValue(null) == null && feedback.Faulted &&
                s_bootEntries == 0 && s_exitEntries == 0 && s_nativeRequests == 0 &&
                s_lateEntries == 0 && window.NormalCloses == 0 && s_queuedCloses == expectedQueued;
            Log($"shutdown_observer pass={pass} dispatch_returned={returned} queued_closes={s_queuedCloses} normal_closes={window.NormalCloses} boot_entries={s_bootEntries} " +
                $"exit_entries={s_exitEntries} native_requests={s_nativeRequests} late_entries={s_lateEntries} output_closed={feedback.Faulted}");
        };

        output.Select(1, 1);
        if (!SpinWait.SpinUntil(() => DualSenseOutput.FeaturesOf(output.Status) == PadFeedback.Triggers, 5000))
            throw new TimeoutException("trigger output not acquired");
        output.Publish(output.Status, new TriggerChange(TriggerSides.Both, TriggerSides.Both), null, false);
        if (!SpinWait.SpinUntil(() => pad.Stiff, 5000))
            throw new TimeoutException("trigger stand-in did not become stiff");
        if (DualSenseCases.TryExit(() => true))
            throw new InvalidOperationException("the initial close did not defer");
        Log("first_close deferred");
        _ = Task.Run(() =>
        {
            if (s_ready.Wait(5000))
            {
                Log("request_CLR_shutdown");
                Environment.Exit(0);
            }
        });

        DualSenseCases.PumpMessages(() =>
        {
            if (hold == "queued" && window.DispatchClose(() => WaitForTeardown("WM_CLOSE queued")))
            {
                s_queuedCloses++;
                DispatchReturned();
            }
            return false;
        }, 7000);
        throw new TimeoutException("CLR shutdown did not terminate the process");
    }

    private static HarmonyMethod Method(string name) => new(typeof(DualSenseExitShutdownCase), name);

    private static HarmonyMethod GenericMethod(string name, Type argument) =>
        new(AccessTools.DeclaredMethod(typeof(DualSenseExitShutdownCase), name).MakeGenericMethod(argument));

    private static void HoldAcknowledgedTick(bool __result)
    {
        if (__result)
            WaitForTeardown("timer reset_acknowledged");
    }

    private static void WaitBeforeDispatch() => WaitForTeardown("timer before_dispatch");

    private static void WaitForTeardown(string position)
    {
        Log(position);
        s_ready.Set();
        if (!s_retired.Wait(3500))
            throw new TimeoutException("teardown did not return during the held dispatch");
        // Keep the owner held beyond the former 250 ms shutdown deadline.
        Thread.Sleep(350);
        Log("dispatch released after 350 ms hold");
    }

    private static bool BootStandIn<T>(ref T __result) where T : class
    {
        RecordEntry("Boot.get_Class", ref s_bootEntries);
        __result = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        return false;
    }

    private static bool ExitFieldStandIn<T>(ref T __result) where T : Delegate
    {
        RecordEntry("Boot.get_exit", ref s_exitEntries);
        __result = (T)Delegate.CreateDelegate(typeof(T), AccessTools.DeclaredMethod(typeof(DualSenseExitShutdownCase), nameof(NativeStandIn)));
        return false;
    }

    private static bool NativeStandIn()
    {
        RecordEntry("Boot.exit stand-in", ref s_nativeRequests);
        return false;
    }

    private static void RecordEntry(string name, ref int count)
    {
        bool late = s_retired.IsSet;
        count++;
        if (late)
            s_lateEntries++;
        Log($"{name} after_teardown={late}");
    }

    private static void RetryReturned()
    {
        if (!s_ready.IsSet)
            return;
        while (s_window.DispatchClose())
            s_queuedCloses++;
        DispatchReturned();
    }

    private static void DispatchReturned()
    {
        Log("dispatch returned");
        s_tickReturned.Set();
    }

    private static void Log(string line)
    {
        lock (s_logGate)
            File.AppendAllText(s_trace, $"{line} thread={Environment.CurrentManagedThreadId}\n");
    }
}
