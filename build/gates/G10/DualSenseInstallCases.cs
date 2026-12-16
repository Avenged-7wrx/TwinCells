// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;

namespace TwinCells.Tests.Parts.G10;

internal static class DualSenseInstallCases
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo Active = AccessTools.DeclaredField(typeof(DualSenseHooks), "s_feedback");

    internal static void Run(Sc sc)
    {
        CheckFailedInstallEvidence(sc);
        CheckStockOpenRecovery(sc);
        CheckStockOpenRecovery(sc, gamepadOnly: true);
    }

    private static bool RejectStockSubscription() => throw new InvalidOperationException("stand-in stock subscription failure");

    private static void CheckFailedInstallEvidence(Sc sc)
    {
        sc.Env["COOP_PROBE"] = "1";
        sc.Install(18, 27);
        var sdl = new Transport();
        using var output = new DualSenseOutput(4, true, false, _ => { }, _ => 1, () => sdl);
        var feedback = new DualSenseFeedback();
        Set(feedback, "_output", output);
        Set(feedback, "_gamePadId", 1u);
        output.WatchPads([1], 1);
        sc.True(SpinWait.SpinUntil(() => output.Eligibility(1) == (PadFeedback)3, 5000), "wired pad capabilities detected");
        var features = output.Eligibility(1);
        Set(feedback, "_hookFeatures", features);
        Set(feedback, "_hookWork", Task.CompletedTask);
        ModuleHost.SetPadCapability(features, ModuleHost.PadInstallState.Pending);
        var add = Assembly.Load("GameProxy").GetType("dc.libs.heaps.Hook_GamePad", true)!
            .GetEvent("rumble")!.GetAddMethod()!;
        var patch = new Harmony("TwinCells.Tests.G10.RejectPadSubscription");
        patch.Patch(add, prefix: new HarmonyMethod(typeof(DualSenseInstallCases), nameof(RejectStockSubscription)));
        Active.SetValue(null, feedback);
        try
        {
            sc.Equal("# dualsense\t3\t0\t3\tPending", Snapshot(sc), "pending install distinguishes detected and installed capabilities");
            DualSenseHooks.Frame(.016);
            sc.True(SpinWait.SpinUntil(() =>
            {
                DualSenseHooks.Frame(.016);
                return (PadFeedback)typeof(DualSenseFeedback).GetField("_hookFeatures", Instance)!.GetValue(feedback)! == PadFeedback.None;
            }, 5000), "failed late install rolled back");
            string failed = Snapshot(sc);
            sc.Equal("# dualsense\t0\t0\t3\tFailed", failed, "failed install remains visible after rollback");
            sc.True(feedback.Faulted && sdl.Connected(1), "the supported pad stays connected after rollback");
            Console.WriteLine($"DS failed install connected={sdl.Connected(1)} header={failed.Replace('\t', '/')}");
        }
        finally
        {
            DualSenseHooks.Uninstall();
            patch.Unpatch(add, HarmonyPatchType.All, patch.Id);
        }
    }

    private static string Snapshot(Sc sc)
    {
        ModuleHost.AtExit();
        string Get(string name) => sc.Files[name].Single(x => x.StartsWith("# dualsense\t", StringComparison.Ordinal));
        string header = Get(ModuleHost.InstallListFile);
        sc.Equal(header, Get(ModuleHost.CountersFile), "install list and counters name the same pad evidence");
        return header;
    }

    private static void CheckStockOpenRecovery(Sc sc, bool gamepadOnly = false)
    {
        long now = 100;
        var sdl = new Transport { HasHaptic = !gamepadOnly };
        using var output = new DualSenseOutput(4, true, false, _ => { }, _ => 1, () => sdl, clock: () => Volatile.Read(ref now));
        using var world = new DualSenseLiveCases.ProxyWorld();
        var feedback = world.Feedback(output);
        var filter = AccessTools.DeclaredMethod(typeof(DualSenseHooks), "FilterStockRumble");
        var gamePad = world.GamePad;
        int nativeCalls = 0;
        var leaf = AccessTools.DeclaredMethod(typeof(DualSenseHooks), "AfterNativeRumble").CreateDelegate<dc.sdl.Hook_GameController.hook_rumble>();
        var stock = filter.CreateDelegate<dc.libs.heaps.Hook_GamePad.hook_rumble>();
        void Stock(double seconds) => stock((pad, strength, duration) =>
        {
            nativeCalls++;
            leaf((_, _, _) => !gamepadOnly, pad.device.d, strength, (int)(duration * 1000));
        }, gamePad, .5, seconds);
        Active.SetValue(null, feedback);
        try
        {
            output.WatchPads([1], 1);
            sc.True(SpinWait.SpinUntil(() => output.Eligibility(1) != PadFeedback.None, 5000), "worker detected the game-selected pad");
            output.ClaimStock(1);
            output.Select(1, 1);
            if (gamepadOnly)
            {
                sc.True(SpinWait.SpinUntil(() => output.StockClaimed && output.Status != 0, 5000), "PS5 gamepad-only route ready");
                Set(feedback, "_status", output.Status);
                Set(feedback, "_motorEnabled", true);
                feedback.ReplacingHurtRumble = true;
                Stock(.08);
                sc.True(SpinWait.SpinUntil(() => output.MotorConfirmed, 5000), "first hurt reaches the shared gamepad motor");
                sc.Equal(1, nativeCalls, "first hurt also reaches the original");
                sc.Equal(0, sdl.Opens, "no legacy joystick haptic is needed");
                Stock(.08);
                sc.Equal(2, nativeCalls, "proven motor still forwards the original once");
                Volatile.Write(ref now, 300);
                sdl.RejectMotor = true;
                output.Publish(output.Status, default, new MotorPulse(100, 200, 200), false);
                sc.True(SpinWait.SpinUntil(() => sdl.Starts >= 2 && !output.MotorConfirmed, 5000), "rejection clears the last motor confirmation");
                sc.True(DualSenseOutput.FeaturesOf(output.Status) != PadFeedback.None, "transient rc preserves the selected device");
                Stock(.08);
                sc.Equal(3, nativeCalls, "the native fallback survives a later motor failure");
                Console.WriteLine($"DS gamepad-only motor_attempts={sdl.Starts} rejection_enabled={sdl.RejectMotor} native_calls={nativeCalls} haptic_opens={sdl.Opens}");
                return;
            }
            sc.True(SpinWait.SpinUntil(() => sdl.Opens == 1 && output.Status != 0, 5000), "first haptic open returns zero");
            Stock(.9);
            sc.Equal(1, nativeCalls, "pending haptic claim forwards the original stock call");
            var pulse = new MotorPulse(100, 200, 200);
            void PulseThenBarrier()
            {
                int sends = sdl.Sends;
                output.Publish(output.Status, new TriggerChange(TriggerSides.Left, TriggerSides.Left), pulse, false);
                output.Publish(output.Status, new TriggerChange(TriggerSides.Left, TriggerSides.None), null, false);
                sc.True(SpinWait.SpinUntil(() => sdl.Sends >= sends + 2, 5000), "worker consumes the motor and trigger commands");
            }
            PulseThenBarrier();
            sc.Equal(0, sdl.Starts, "custom motors remain blocked while the claim is pending");

            sdl.Available = true;
            Volatile.Write(ref now, 350);
            output.GameSelection(1);
            bool claimed = SpinWait.SpinUntil(() => sdl.Opens >= 2, 1000);
            sc.True(claimed && output.StockRumbling(999), "the worker retries and retains the deadline of the native cue");
            PulseThenBarrier();
            sc.Equal(0, sdl.Starts, "a late claim cannot overwrite the native cue");
            Console.WriteLine($"DS stock recovered={claimed} native_calls={nativeCalls} opens={sdl.Opens} blocked_starts={sdl.Starts} embargo_at_999={output.StockRumbling(999)}");
            if (!claimed)
                return;

            Volatile.Write(ref now, 1000);
            PulseThenBarrier();
            sc.Equal(1, sdl.Starts, "fresh custom output resumes at the remembered deadline");
            Stock(.08);
            sc.Equal(2, nativeCalls, "next stock cue is delivered through the original exactly once");
            sc.True(output.StockRumbling(1000), "native replay reserves the selected motors");
        }
        finally
        {
            sdl.RejectMotor = false;
            DualSenseHooks.Uninstall();
            SpinWait.SpinUntil(() => output.Stopped, 5000);
        }
    }

    private static void Set(DualSenseFeedback feedback, string field, object value) =>
        typeof(DualSenseFeedback).GetField(field, Instance)!.SetValue(feedback, value);

    private sealed class Transport : ISdlPadApi
    {
        internal volatile bool Available;
        internal volatile int Opens, Starts, Sends;
        internal bool HasHaptic = true;
        internal volatile bool RejectMotor;
        public string Instance => "fixture SDL";
        public string Error => "fixture rejection";
        public bool HasStockHaptic(nint pad) => HasHaptic;
        public nint Find(uint id) => (nint)id;
        public nint Open(uint id) => (nint)id;
        public void Close(nint pad) { }
        public bool Connected(nint pad) => true;
        public SdlPadIdentity Identify(nint pad, uint id) => new(6, 6, 0x054C, 0x0CE6, true, false, false, true, true);
        public nint OpenStock(nint pad) { Opens++; return Available ? pad : 0; }
        public void CloseStock(nint haptic) { }
        public uint StockDuration(nint haptic) => 0; // Only the forwarded call can establish the deadline.
        public bool PlayStock(nint haptic, double strength, uint duration) => true;
        public nint OpenTriggers(nint pad) => pad;
        public void CloseTriggers(nint hid) { }
        public int Send(nint pad, byte[] packet) { Sends++; return 48; }
        public bool Rumble(nint pad, MotorPulse pulse) { if (pulse.IsSilent) return true; Starts++; return !RejectMotor; }
    }
}
