// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static class DualSenseOutputTests
{
    private static readonly SdlPadIdentity WiredSony = new(6, 6, 0x054C, 0x0CE6, true, false, false, true, true);

    public static void TestIdleExitClosesAcquiredPad(TestContext context)
    {
        var sdl = new FakeSdl();
        using var output = new DualSenseOutput(4, false, false, _ => { }, _ => 1, () => sdl);
        output.Select(1, 1);
        WaitFor(() => DualSenseOutput.FeaturesOf(output.Status) != PadFeedback.None, "quiet pad acquired");
        using var returned = new ManualResetEventSlim();
        using var released = new ManualResetEventSlim();
        bool returnedDuringClose = false;
        sdl.BeforeClose = () => { returnedDuringClose = returned.Wait(80); released.Set(); };
        output.Close();
        returned.Set();
        True(released.Wait(5000) && !returnedDuringClose && output.Stopped && sdl.TriggerHandles == 0,
            "exit waited for the owner to release an idle SDL handle without a cue or outstanding effect");
    }

    public static void TestTriggerPackets(TestContext context)
    {
        byte[] packet = Enumerable.Repeat((byte)0xFF, DualSensePacket.Size).ToArray();
        DualSensePacket.Encode(packet, TriggerSides.Both, TriggerSides.Right, 4);
        byte[] expected = new byte[47];
        expected[0] = 0x0C;
        Convert.FromHexString("21FF03DBB66D1B00000000").CopyTo(expected, 10);
        expected[21] = 0x05;
        True(expected.SequenceEqual(packet), "two sides, zone zero and no other bits");

        DualSensePacket.Encode(packet, TriggerSides.Left, TriggerSides.Left, 8);
        Array.Clear(expected);
        expected[0] = 0x08;
        Convert.FromHexString("21FF03FFFFFF3F00000000").CopyTo(expected, 21);
        True(expected.SequenceEqual(packet), "left only with all force bits at maximum");

        byte[] report = new byte[48];
        DualSenseSdl.CopyUsbEffect(report, packet);
        Equal((byte)0x02, report[0], "wired DualSense USB report ID");
        True(report.AsSpan(1).SequenceEqual(packet), "USB transport preserves the full trigger payload");
    }

    public static void TestStrictDeviceEligibility(TestContext context)
    {
        var both = PadFeedback.Triggers | PadFeedback.Motors;
        Equal(both, WiredSony.Features(true, false), "the pinned Sony USB controller");
        Equal(PadFeedback.Triggers, WiredSony.Features(false, true), "strength zero is independent");
        Equal(PadFeedback.Triggers, (WiredSony with { Rumble = false }).Features(true, false), "trigger motor capability is unrelated");
        foreach (var rejected in new[] {
            WiredSony with { SteamInput = true }, WiredSony with { Virtual = true }, WiredSony with { Wired = false },
            WiredSony with { HardwarePath = false }, WiredSony with { Type = 2 }, WiredSony with { Product = 0x0DF2 },
        })
            Equal(PadFeedback.None, rejected.Features(true, true), "reject ambiguous controller even with Xbox opt-in");

        var xbox = WiredSony with { Type = 3, RealType = 3, Vendor = 0x045E };
        Equal(PadFeedback.None, xbox.Features(true, false), "Xbox defaults off");
        Equal(PadFeedback.Motors, xbox.Features(true, true), "opt-in Xbox is motor only");
        Equal(PadFeedback.None, (xbox with { SteamInput = true }).Features(true, true), "virtual Xbox never accepted");
        Equal(PadFeedback.None, (xbox with { Rumble = false }).Features(true, true), "opt-in still needs rumble");
        True(DualSenseSdl.IsHardwarePath(@"\\?\hid#vid_054c&pid_0ce6&mi_03#", 0x054C, 0x0CE6), "Windows HID path");
        True(!DualSenseSdl.IsHardwarePath("XInput#0", 0x054C, 0x0CE6), "virtual path");
        True(!DualSenseSdl.MatchesPin(Path.Combine(context.Need("RefDir"), "SDL3-CS.dll")), "managed SDL binding cannot satisfy the native pin");
    }

    public static void TestSessionResetAndNoRedundantOutput(TestContext context)
    {
        var sdl = new FakeSdl();
        var pad = new SdlPadSession(sdl, 4, true, false, _ => { }, () => 100);
        pad.Acquire(0);
        Equal(0, sdl.Calls.Count, "never enumerate or open another controller");
        pad.ClaimStock(1);
        sdl.Calls.Clear();
        pad.Acquire(1);
        pad.Apply(TriggerSides.Left, new MotorPulse(1, 2, 300), false);
        for (int i = 0; i < 10_000; i++)
            pad.Apply(TriggerSides.Left, null, false);
        pad.Release();
        pad.Release();
        Equal("open:1,trigger:12/5/5,trigger:8/0/33,rumble:1/2/300,rumble:0/0/0,trigger:12/5/5,close:1",
            string.Join(",", sdl.Calls), "exact initial neutral, writes only on change, stop then clear then close");
        Equal(0, sdl.TriggerHandles, "release closes the separate trigger handle");
    }

    public static void TestFailuresAndUnplug(TestContext context)
    {
        var sdl = new FakeSdl();
        var pad = new SdlPadSession(sdl, 4, true, false, _ => { });
        sdl.Identity = WiredSony with { SteamInput = true };
        pad.Acquire(1);
        Equal("open:1,close:1", string.Join(",", sdl.Calls), "unknown/virtual device produces no effects");

        pad.ForgetRemoved([2]);
        sdl.Identity = WiredSony;
        pad.Acquire(2);
        sdl.FailNextSend = true;
        pad.Apply(TriggerSides.Both, new MotorPulse(1, 2, 30), false);
        Equal(PadFeedback.Triggers | PadFeedback.Motors, pad.Features, "transient resistance failure keeps both routes eligible");
        Equal("trigger:12/5/5", sdl.Calls.Last(), "ambiguous resistance receives a completed neutral");
        pad.ClaimStock(2);
        pad.Apply(TriggerSides.None, new MotorPulse(1, 2, 30), false);
        True(pad.MotorConfirmed, "motors remain available on the same connection");
        pad.Release();

        pad.Acquire(3);
        pad.Apply(TriggerSides.Right, new MotorPulse(1, 2, 30), false);
        sdl.IsConnected = false;
        pad.CheckConnection();
        Equal("close:3", sdl.Calls.Last(), "detached handle is closed without writing");
        sdl.IsConnected = true;
        pad.Acquire(4);
        Equal("trigger:12/5/5", sdl.Calls.Last(), "new instance starts neutral");
        pad.Release();
        Equal(5, sdl.Calls.Count(c => c.StartsWith("close:", StringComparison.Ordinal)), "one close per reference");

        sdl.TriggerOpenUnavailable = true;
        pad.Acquire(5);
        Equal(PadFeedback.Motors, pad.Features, "unavailable adaptive triggers leave the gamepad motors usable");
        pad.ClaimStock(5);
        pad.Apply(TriggerSides.Both, new MotorPulse(1, 2, 300), false);
        True(sdl.Calls.Contains("rumble:1/2/300"), "gamepad rumble works without a second HID handle");
        pad.Release();
        True(!pad.NeedsReset && sdl.TriggerHandles == 0, "failed HID open leaves no exit obligation");
    }

    public static void TestWorkerFocusAndSelectionBarriers(TestContext context)
    {
        var sdl = new FakeSdl();
        nuint window = 1;
        using var output = new DualSenseOutput(4, true, false, _ => { }, pointer =>
            pointer == 1 ? (nint)Volatile.Read(ref window) : 0, () => sdl);
        output.Select(1, 1);
        WaitFor(() => (DualSenseOutput.FeaturesOf(output.Status) & PadFeedback.Triggers) != 0, "worker acquired selected pad");
        long first = output.Status;
        output.Publish(first, new TriggerChange(TriggerSides.Left, TriggerSides.Left), null, false);
        WaitFor(() => sdl.Calls.Contains("trigger:8/0/33"), "first trigger");
        Volatile.Write(ref window, 0);
        WaitFor(() => DualSenseOutput.FeaturesOf(output.Status) == PadFeedback.None, "worker detects focus loss without a producer tick");
        Equal("trigger:12/5/5,close:1", string.Join(",", sdl.Calls.TakeLast(2)), "focus loss reset ordering");
        output.Publish(first, new TriggerChange(TriggerSides.Right, TriggerSides.Right), null, false);
        Volatile.Write(ref window, 2);
        WaitFor(() => DualSenseOutput.FeaturesOf(output.Status) != PadFeedback.None, "replacement HWND for same SDL window reacquires");
        True(first != output.Status && !sdl.Calls.Contains("trigger:4/33/0"), "stale producer generation discarded");

        Volatile.Write(ref window, 0);
        WaitFor(() => DualSenseOutput.FeaturesOf(output.Status) == PadFeedback.None, "old HWND can no longer acquire");
        Volatile.Write(ref window, 2);
        output.Select(0, 0);
        output.Select(2, 1);
        WaitFor(() => DualSenseOutput.FeaturesOf(output.Status) != PadFeedback.None && sdl.Calls.Contains("open:2"), "replacement acquired");
        var calls = sdl.Calls.ToArray();
        True(Array.LastIndexOf(calls, "close:1") < Array.IndexOf(calls, "open:2"), "selection barrier releases before opening replacement");
        output.Dispose();
        WaitFor(() => output.Stopped, "worker acknowledges shutdown");
        Equal("close:2", sdl.Calls.Last(), "worker resets and closes asynchronously");

        using var refused = new ManualResetEventSlim();
        using var unavailable = new DualSenseOutput(4, true, false, _ => refused.Set(), _ => 1, () => null);
        unavailable.Select(1, 1);
        True(refused.Wait(5000), "worker refused a mismatched or absent SDL module");
        unavailable.Dispose();
        Equal(PadFeedback.None, DualSenseOutput.FeaturesOf(unavailable.Status), "missing pin publishes no capability");
    }

    public static void TestEligibilityArmsOnlySupportedSelection(TestContext context)
    {
        var sdl = new FakeSdl { UnsupportedId = 1 };
        int framesEnabled = 0;
        using var output = new DualSenseOutput(4, true, false, _ => { }, _ => 10, () => sdl,
            enabled => Volatile.Write(ref framesEnabled, enabled ? 1 : 0));
        Equal(0, framesEnabled, "no pad leaves frame scheduling disabled");
        output.WatchPads([1, 2], 1);
        WaitFor(() => output.Eligibility(2) != PadFeedback.None, "device capabilities inspected on the worker");
        Equal(0, Volatile.Read(ref framesEnabled), "stays dormant when the game chose an unsupported pad");
        True(!sdl.Calls.Any(c => c.StartsWith("trigger:") || c.StartsWith("rumble:")), "preflight sends no effects");

        output.GameSelection(0);
        WaitFor(() => Volatile.Read(ref framesEnabled) == 1, "can wait for selection when a supported candidate is connected");
        output.GameSelection(2);
        Equal(1, Volatile.Read(ref framesEnabled), "eligible selection stays armed");
        output.WatchPads([1], 0);
        True(!output.NeedsFrame, "removing the eligible pad leaves only the game-thread cleanup pass");
        output.WatchPads([], 0);
        True(!output.NeedsFrame, "no pad remains dormant");
    }

    public static void TestStockRumbleAndExpiredCustomOwnership(TestContext context)
    {
        var sdl = new FakeSdl();
        long now = 100;
        var pad = new SdlPadSession(sdl, 4, true, false, _ => { }, () => now);
        var custom = new MotorPulse(100, 200, 20);
        pad.ClaimStock(1);
        pad.Acquire(1);
        pad.Apply(TriggerSides.None, custom, false);
        now = 145;
        pad.Release();
        Equal(2, sdl.Calls.Count(c => c.StartsWith("rumble:")), "release explicitly stops the expired pulse");

        sdl.PreexistingStock = 900;
        pad.ClaimStock(2);
        pad.Acquire(2);
        now += 899;
        pad.Apply(TriggerSides.None, custom, false);
        Equal(2, sdl.Calls.Count(c => c.StartsWith("rumble:")), "the cue playing before hook attachment keeps its full remaining window");
        now++;
        pad.Apply(TriggerSides.None, custom, false);
        pad.ObserveNativeStock(2, now + 80);
        now += 10;
        long duringStock = now;
        pad.Apply(TriggerSides.None, custom, true);
        pad.Release();
        Equal(3, sdl.Calls.Count(c => c.StartsWith("rumble:")), "neither refresh nor cleanup stops the newer stock cue");
        pad.Acquire(2);
        now += 80;
        pad.Apply(TriggerSides.None, new MotorPulse(500, 600, 180), false, postedAt: duringStock);
        Equal(3, sdl.Calls.Count(c => c.StartsWith("rumble:")), "queued pulses from during stock are discarded");
        pad.Apply(TriggerSides.None, custom, false);
        pad.Release();
        Equal("rumble:100/200/20,rumble:0/0/0", string.Join(",", sdl.Calls.Where(c => c.StartsWith("rumble:")).TakeLast(2)),
            "fresh custom rumble owns the motors again and can be stopped before its deadline");
        pad.ReleaseStock(true);
    }

    public static void TestCombatDuringNativeStockRestartsItsRemainingEffect(TestContext context)
    {
        var sdl = new FakeSdl();
        long now = 100;
        var pad = new SdlPadSession(sdl, 4, true, false, _ => { }, () => now);
        pad.Acquire(3);
        pad.ClaimStock(3);
        pad.ObserveNativeStock(3, 1100, strength: .7);
        now = 160;
        var contact = MotorPulse.Dealt(HitWeight.Ordinary, false);
        for (int i = 0; i < 3; i++)
            Equal(SdlPadSession.Accepted, pad.ApplyMotor(contact, false, combat: true), "each contact starts the native haptic");
        Equal(3, sdl.Calls.Count(c => c == "stock:940"), "original effect retains its deadline");
        Equal(.7, sdl.LastHapticStrength, "original effect retains its strength");
        Equal("stock", pad.ApplyMotor(contact, false), "a noncombat update still yields to native");
        now = 1101;
        Equal(SdlPadSession.Accepted, pad.ApplyMotor(contact, false, 1080, combat: true), "next contact goes to the gamepad motors");
        Equal(1, sdl.Calls.Count(c => c == "rumble:28000/36000/11"), "one gamepad motor start for the remaining 11 ms");
        pad.Release();
        pad.ReleaseStock(true);
    }

    public static void TestFullStrengthDurationBoundary(TestContext context)
    {
        var sdl = new FakeSdl { HasHaptic = false };
        long now = 100;
        var pad = new SdlPadSession(sdl, 4, true, false, _ => { }, () => now);
        pad.Acquire(3);
        pad.ClaimStock(3);
        pad.ObserveNativeStock(3, now + 101, new MotorPulse(65535, 65280, 101));
        True(sdl.Calls.Contains("rumble:60000/60000/101"), "long mirror keeps its time and caps both channels before HID quantization");
        now += 60;
        pad.ApplyMotor(MotorPulse.Dealt(HitWeight.Fast, false), false, combat: true);
        True(sdl.Calls.Contains("rumble:60000/60000/41"), "overlap cannot raise the tail of a capped mirror");
        now += 41;
        pad.ApplyMotor(new MotorPulse(65535, 65535, 100), false);
        True(sdl.Calls.Contains("rumble:65535/65535/100"), "full preview at the boundary");
        now += 100;
        pad.ApplyMotor(new MotorPulse(40000, 65535, 150), false);
        True(sdl.Calls.Contains("rumble:40000/60000/150"), "sustained ceiling is per channel");
        pad.Release();
        pad.ReleaseStock(true);

        sdl.HasHaptic = true;
        pad.Acquire(3);
        pad.ClaimStock(3);
        pad.ObserveNativeStock(3, now + 101, strength: 1);
        pad.ApplyMotor(MotorPulse.Dealt(HitWeight.Heavy, true), false, combat: true);
        Equal(60000.0 / 65535, sdl.LastHapticStrength, "native reissue over 100 ms uses the same ceiling");
        now++;
        pad.ApplyMotor(MotorPulse.Dealt(HitWeight.Heavy, true), false, combat: true);
        Equal(1.0, sdl.LastHapticStrength, "100 ms native remainder can play at the requested strength");
        pad.Release();
        pad.ReleaseStock(true);
    }

    public static void TestStalledWorkerKeepsStockAndResetOrdered(TestContext context)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var sdl = new FakeSdl();
        sdl.BeforeRumble = () => { entered.Set(); release.Wait(5000); };
        using var output = new DualSenseOutput(4, true, false, _ => { }, _ => 1, () => sdl);
        output.WatchPads([1], 1);
        output.ClaimStock(1);
        output.Select(1, 1);
        WaitFor(() => DualSenseOutput.FeaturesOf(output.Status) != PadFeedback.None, "output acquired");
        output.Publish(output.Status, default, new MotorPulse(100, 200, 1000), false);
        True(entered.Wait(5000), "custom motor is parked inside fake SDL");
        var clock = Stopwatch.StartNew();
        try
        {
            long stock = output.BeginNativeStock();
            sdl.Calls.Enqueue("original:900");
            output.ObserveNativeStock(1, 900, stock, .5);
            long reset = output.RequestReset();
            True(clock.ElapsedMilliseconds < 100, "game producer returns during a stalled SDL call");
            True(!output.ResetAcknowledged(reset), "reset is pending until SDL releases the reference");
            release.Set();
            WaitFor(() => output.ResetAcknowledged(reset), "worker acknowledges reset");
            var calls = sdl.Calls.ToArray();
            int custom = Array.IndexOf(calls, "rumble:100/200/1000");
            int native = Array.IndexOf(calls, "original:900");
            int restored = Array.FindIndex(calls, line => line.StartsWith("stock:"));
            int closed = Array.LastIndexOf(calls, "close:1");
            True(native >= 0 && custom > native && restored > custom && closed > restored,
                "original returns during the stall and its remaining cue is restored after the overlapping custom write");
            True(!calls.Contains("rumble:0/0/0"), "reset cannot stop the stock cue");
        }
        finally { release.Set(); }
    }

    public static void TestGamepadOnlyPulsesAndDiagnostics(TestContext context)
    {
        var sdl = new FakeSdl { HasHaptic = false, Identity = WiredSony with { Path = "selected USB path" } };
        var lines = new ConcurrentQueue<string>();
        long now = 100;
        var pad = new SdlPadSession(sdl, 4, true, false, lines.Enqueue, () => now);
        pad.Acquire(3);
        Equal(StockRoute.GamepadOnly, pad.ClaimStock(3), "physical PS5 without joystick haptics");
        var pulse = new MotorPulse(100, 200, 90);
        pad.Apply(TriggerSides.Right, pulse, false);
        pad.Apply(TriggerSides.None, pulse, false);
        True(pad.MotorConfirmed, "only a successful nonzero motor send confirms this selection");
        pad.ObserveNativeStock(3, 150, pulse);
        True(sdl.Calls.Contains("rumble:100/200/50"), "stock mirror uses the remaining duration");
        pad.Release();
        True(!pad.MotorConfirmed && sdl.Calls.Contains("rumble:0/0/0"), "reset owns the mirrored pulse and invalidates proof");
        True(lines.Any(l => l.Contains("shared=True path=selected USB path")), "shared gamepad identified in log");
        Equal(1, lines.Count(l => l.Contains("SDL_RumbleGamepad custom rc=1")), "first success logged once");
        Equal(1, lines.Count(l => l.Contains("SDL_hid_write resistance rc=48")), "actual HID byte count");
        pad.Acquire(3);
        sdl.RejectMotor = true;
        now = 200;
        pad.Apply(TriggerSides.None, pulse, false);
        True(!pad.MotorConfirmed && lines.Any(l => l.Contains("SDL_RumbleGamepad custom rc=0 failed error=stand-in error")),
            "a rejected first send supplies its SDL error and leaves stock available");
    }

    public static void TestMotorBackoffIsEventDrivenAndCapped(TestContext context)
    {
        var sdl = new FakeSdl { HasHaptic = false, RejectMotor = true };
        long now = 100;
        var pad = new SdlPadSession(sdl, 4, true, false, _ => { }, () => now);
        pad.Acquire(1);
        pad.ClaimStock(1);
        var hit = MotorPulse.Dealt(HitWeight.Ordinary, false);
        int starts = 0;
        foreach (int delay in new[] { 100, 200, 400, 800, 1000, 1000 })
        {
            pad.Apply(TriggerSides.Left, hit, false);
            ++starts;
            now += delay - 1;
            pad.Apply(TriggerSides.Left, hit, false);
            pad.MotorWait(Timeout.Infinite);
            Equal(starts, sdl.Calls.Count(c => c.StartsWith("rumble:")), "no timer-driven attempt and no start before the retry");
            ++now;
        }
        sdl.RejectMotor = false;
        pad.Apply(TriggerSides.Left, hit, false);
        True(pad.MotorConfirmed && pad.NeedsReset, "same pad recovered with the trigger obligation intact");
        pad.Release();
        Equal("rumble:0/0/0,trigger:12/5/5,close:1", string.Join(",", sdl.Calls.TakeLast(3)), "both outputs reset on release");
    }

    public static void TestSteamPeerKeepsPhysicalSonyStockInEitherEnumerationOrder(TestContext context)
    {
        foreach (var order in new[] { new uint[] { 1, 2 }, new uint[] { 2, 1 } })
        {
            var sdl = new FakeSdl { SteamId = 2 };
            var pad = new SdlPadSession(sdl, 4, true, false, _ => { });
            var eligible = new System.Collections.Generic.Dictionary<uint, PadFeedback>();
            foreach (uint id in order)
            {
                var features = pad.Probe(id);
                if (features != PadFeedback.None)
                    eligible[id] = features;
            }
            pad.KeepSteamStock(eligible);
            pad.Acquire(1);
            True(eligible.Count == 0 && pad.Id == 0 && sdl.TriggerHandles == 0, "Steam peer owns an unmarked physical Sony in either order");
            pad.ForgetRemoved([1]);
            pad.Acquire(1);
            Equal(PadFeedback.Triggers | PadFeedback.Motors, pad.Features, "physical route returns when the Steam endpoint leaves");
            pad.Release();
        }
    }

    public static void TestLatestStockDurationAndExplicitStops(TestContext context)
    {
        var sdl = new FakeSdl { HasHaptic = false };
        long now = 1000;
        var pad = new SdlPadSession(sdl, 4, true, false, _ => { }, () => now);
        pad.Acquire(1);
        pad.ClaimStock(1);
        pad.ObserveNativeStock(1, now + 300, new MotorPulse(10, 20, 300));
        now += 20;
        pad.ObserveNativeStock(1, now + 50, new MotorPulse(20, 30, 50));
        now += 80;
        pad.MotorWait(Timeout.Infinite);
        pad.Apply(TriggerSides.None, new MotorPulse(40, 50, 32), false);
        now += 33;
        sdl.RejectMotor = true;
        pad.MotorWait(Timeout.Infinite);
        True(pad.NeedsReset, "clock expiry and rejected stop retain ownership");
        sdl.RejectMotor = false;
        True(pad.Release() && !pad.NeedsReset, "release retries zero even beyond the motor deadline");
        Equal("rumble:10/20/300,rumble:0/0/0,rumble:20/30/50,rumble:0/0/0,rumble:40/50/32,rumble:0/0/0,rumble:0/0/0",
            string.Join(",", sdl.Calls.Where(c => c.StartsWith("rumble:"))), "one explicit stop per owned pulse and a retry for the rejected stop");
    }

    public static void TestTriggerRetryUsesLatestSidesAndCappedBackoff(TestContext context)
    {
        var sdl = new FakeSdl();
        long now = 1000;
        var pad = new SdlPadSession(sdl, 4, true, false, _ => { }, () => now);
        pad.Acquire(1);
        foreach (int delay in new[] { 100, 200, 400, 800, 1000, 1000 })
        {
            sdl.FailNextSend = true;
            pad.ApplyTriggers(TriggerSides.Left);
            int calls = sdl.Calls.Count;
            Equal("trigger:12/5/5", sdl.Calls.Last(), "ambiguous resistance was neutralized");
            now += delay - 1;
            pad.ApplyTriggers(TriggerSides.Right);
            Equal(calls, sdl.Calls.Count, "no retry before the capped deadline");
            now++;
        }
        pad.ApplyTriggers(TriggerSides.None);
        True(!pad.NeedsReset, "cooldown during back-off never restores obsolete resistance");
        pad.ApplyTriggers(TriggerSides.Right);
        Equal("trigger:4/33/0", sdl.Calls.Last(), "same-ID recovery uses the latest side");
        pad.Release();
    }

    public static void TestBoundedCommandsDuringDriverStall(TestContext context)
    {
        var sdl = new FakeSdl { HasHaptic = false };
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var output = new DualSenseOutput(4, true, false, _ => { }, _ => 1, () => sdl);
        output.WatchPads([1], 1);
        output.Select(1, 1);
        output.ClaimStock(1);
        WaitFor(() => output.StockClaimed && DualSenseOutput.FeaturesOf(output.Status) != 0, "claimed");
        sdl.BeforeRumble = () => { entered.Set(); release.Wait(10000); };
        output.Publish(output.Status, new(TriggerSides.Left, TriggerSides.Left), MotorPulse.Dealt(HitWeight.Ordinary, false), false);
        True(entered.Wait(5000), "worker blocked in fake SDL");
        try
        {
            output.TraceCue(1, "hit", "coalesced");
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 65536; i++) output.TraceCue(1, "hit", "coalesced");
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            context.Note($"P11 cues=65536 producerBytes={bytes}");
            Equal(0L, bytes, "P11 bounded producer behind blocked worker");
            long reset = output.RequestReset();
            release.Set();
            WaitFor(() => output.ResetAcknowledged(reset), "control behind overflow");
            True(!output.Stopped && !output.MayHaveEffects, "diagnostic overflow preserves reset");
        }
        finally { release.Set(); output.Close(); }
    }

    public static void TestSaturatedControlsNeutralizeBeforeDiagnostics(TestContext context)
    {
        var sdl = new FakeSdl { HasHaptic = false };
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool drained = false, neutral = false;
        using var output = new DualSenseOutput(4, true, false, line => {
            if (line.Contains("state=backlog")) { drained = true; neutral = sdl.TriggerHandles == 0; }
        }, _ => 1, () => sdl);
        output.WatchPads([1], 1);
        output.Select(1, 1);
        output.ClaimStock(1);
        WaitFor(() => output.StockClaimed && DualSenseOutput.FeaturesOf(output.Status) != 0, "claimed");
        sdl.BeforeRumble = () => { entered.Set(); release.Wait(10000); };
        output.Publish(output.Status, new(TriggerSides.Left, TriggerSides.Left), MotorPulse.Dealt(HitWeight.Ordinary, false), false);
        True(entered.Wait(5000), "worker blocked in fake SDL");
        try
        {
            output.TraceWorld(1, "backlog", "");
            for (int i = 0; i < 10000; i++)
                output.Publish(output.Status, new(TriggerSides.Left, TriggerSides.Left), null, false);
            release.Set();
            WaitFor(() => output.Stopped, "saturated controls stopped safely");
            True(drained && neutral && !output.MayHaveEffects, "neutralized before draining diagnostics");
        }
        finally { release.Set(); output.Close(); }
    }

    public static void TestJournalOverflowAndControlOrderingDuringDriverStall(TestContext context)
    {
        var sdl = new FakeSdl { HasHaptic = false };
        var lines = new ConcurrentQueue<string>();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        long now = 1000;
        using var output = new DualSenseOutput(4, true, false, lines.Enqueue, _ => 1, () => sdl, clock: () => Volatile.Read(ref now));
        output.WatchPads([1], 1);
        output.Select(1, 1);
        output.ClaimStock(1);
        WaitFor(() => output.StockClaimed && DualSenseOutput.FeaturesOf(output.Status) != 0, "selected and claimed");
        sdl.BeforeRumble = () => { entered.Set(); release.Wait(5000); };
        output.Publish(output.Status, new(TriggerSides.Left, TriggerSides.Left), MotorPulse.Dealt(HitWeight.Ordinary, false), false);
        True(entered.Wait(5000), "worker held in SDL");
        try
        {
            const int count = 6000;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < count; i++)
            {
                if (i == 1000 || i == 1001) Interlocked.Increment(ref now);
                if (i == 1000) output.TraceCue(1, "damage", "paused");
                else output.TraceCue(1, "hit", "coalesced");
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Equal(0L, allocated, "a 6000-event burst behind a parked worker uses prearmed storage");
            output.Publish(output.Status, new(TriggerSides.Left, TriggerSides.None), null, false);
            long reset = output.RequestReset();
            True(!output.ResetAcknowledged(reset), "producer queued the entire burst and reset before releasing the driver");
            release.Set();
            WaitFor(() => output.ResetAcknowledged(reset), "ordered reset behind the burst");
            output.Close();
            var history = lines.Where(s => s.StartsWith("history ")).ToArray();
            Equal(2, history.Length, "one miss batch and one exit batch for 6000 drops in two milliseconds");
            string[] ordered = [
                "overflow=5935 | seq=3 ms=1000 id=1 source=hit outcome=dropped reason=coalesced durationMs=0 throughSeq=1001",
                "seq=1002 ms=1001 id=1 source=damage outcome=dropped reason=paused durationMs=0",
                "seq=1003 ms=1002 id=1 source=hit outcome=dropped reason=coalesced durationMs=0 throughSeq=5937",
                "seq=5938 ms=1002", "seq=6001 ms=1002"
            ];
            int position = 0;
            foreach (string entry in ordered)
            {
                int index = history[1].IndexOf(entry, position, StringComparison.Ordinal);
                True(index >= 0, "ordered drop history preserves " + entry);
                position = index + entry.Length;
            }
            True(history[0].Contains("seq=2 ms=1000") && lines.Any(s => s.Contains("reason=coalesced count=5999 ")),
                "all individual misses are recoverable even after the ring wraps");
            True(sdl.Calls.Contains("trigger:12/5/5") && sdl.TriggerHandles == 0 && sdl.HidThread != Environment.CurrentManagedThreadId,
                "event pressure cannot lose the release or move HID onto the producer thread");
        }
        finally { release.Set(); }
    }

    public static void TestMissingHandleRetriesAndLossRevokesEligibility(TestContext context)
    {
        var sdl = new FakeSdl { HandleMissing = true };
        using var output = new DualSenseOutput(4, true, false, _ => { }, _ => 1, () => sdl);
        output.WatchPads([1], 1);
        WaitFor(() => Volatile.Read(ref sdl.Lookups) == 1, "first lookup missed");
        True(!output.NeedsFrame, "unknown handle creates no frame membership");
        sdl.HandleMissing = false;
        WaitFor(() => output.Eligibility(1) != PadFeedback.None, "worker retry recovers without a device edge");
        output.Select(1, 1);
        WaitFor(() => DualSenseOutput.FeaturesOf(output.Status) != PadFeedback.None, "first pad publishes output");
        sdl.FailNextSend = true;
        output.Publish(output.Status, new TriggerChange(TriggerSides.Left, TriggerSides.Left), null, false);
        WaitFor(() => sdl.Calls.Contains("trigger:8/0/33") && !sdl.FailNextSend, "the connected driver rejected one write");
        True((DualSenseOutput.FeaturesOf(output.Status) & PadFeedback.Motors) != 0 && output.NeedsFrame,
            "a rejected trigger write retains the motor route");

        output.WatchPads([2], 2);
        WaitFor(() => output.Eligibility(2) != PadFeedback.None, "replacement pad is eligible");
        output.Select(2, 1);
        WaitFor(() => DualSenseOutput.FeaturesOf(output.Status) != PadFeedback.None, "replacement is acquired");
        sdl.IsConnected = false;
        WaitFor(() => DualSenseOutput.FeaturesOf(output.Status) == PadFeedback.None && !output.NeedsFrame,
            "SDL-only removal revokes eligibility without a HashLink edge");
    }

    private static void WaitFor(Func<bool> condition, string message) => True(SpinWait.SpinUntil(condition, 5000), message);

    public static void TestFootfallsAndTriggersDuringCombat(TestContext context)
    {
        long now = 100;
        var api = new FakeSdl { HasHaptic = false };
        var pad = new SdlPadSession(api, 4, true, false, _ => { }, () => now);
        pad.ClaimStock(1);
        pad.Acquire(1);
        api.Calls.Clear();
        var foot = new MotionEvent(MotionCue.LeftStep, 0, now, 0).Motor(100);
        True(pad.ApplyMovement(foot, () => null), "initial movement");
        now = 101; pad.ApplyTriggers(TriggerSides.Left);
        True(api.Calls.Contains("trigger:10/0/33"), "fallback trigger retains SELECT, without amplitude-valid bits");
        now = 103; pad.ApplyTriggers(TriggerSides.None);
        api.Calls.Clear();
        now = 105;
        Equal(SdlPadSession.Accepted, pad.ApplyMotor(new MotorPulse(42000, 27000, 80), false, now, combat: true), "hit replaces foot without zero");
        now = 110;
        Equal("combat-active", pad.ApplyMotor(new MotorPulse(9000, 4000, 60), false, now, yieldsToCombat: true), "late bow sample preserves the hit");
        now = 112;
        pad.ApplyTriggers(TriggerSides.Right);
        True(pad.ApplyMovement(foot, () => null), "second physical onset can add to the held hit");
        True(api.Calls.Last().EndsWith("/73"), "the driver already holds the full remaining hit even if the worker stalls");
        pad.StopMovementMotor();
        now = 164; pad.MotorWait(33);
        True(api.Calls.Contains("rumble:42000/27000/21"), "original combat survives the short foot accent through its deadline");
        True(!api.Calls.Contains("rumble:0/0/0") && !api.Calls.Any(c => c.StartsWith("trigger:")), "no trigger report or zero during combat");
        now = 185; pad.MotorWait(33); pad.ApplyTriggers(TriggerSides.Right);
        True(api.Calls.TakeLast(2).SequenceEqual(new[] {"rumble:0/0/0", "trigger:4/33/0"}), "one stop then latest trigger");
        api.Calls.Clear();
        pad.ApplyMotor(new MotorPulse(8000, 4000, 60), false, now, yieldsToCombat: true);
        now += 47;
        pad.ApplyMotor(new MotorPulse(9000, 4500, 60), false, now, yieldsToCombat: true);
        True(api.Calls.SequenceEqual(new[]{"rumble:8000/4000/60","rumble:9000/4500/60"}), "overlapping bow samples replace in place");
        api.Calls.Clear();
        now += 80;
        pad.ApplyMotor(new MotorPulse(12000,5000,60),false,now);
        now += 30;
        pad.ApplyMotor(new MotorPulse(13000,6000,60),false,now);
        True(api.Calls.SequenceEqual(new[]{"rumble:12000/5000/60","rumble:13000/6000/60"}), "managed effect refresh has no zero");
        pad.Release();
    }

    public static void TestLevelCoverageOffThread(TestContext context)
    {
        int producer = Environment.CurrentManagedThreadId, seen = 0, wrong = 0;
        using var coverage = new DualSenseOutput.ClipCoverageLog(line => {
            int level = Interlocked.Increment(ref seen);
            if (Environment.CurrentManagedThreadId == producer || line != $"clip coverage level={level} captured=1 fallback=2 silent=3")
                Interlocked.Increment(ref wrong);
        });
        coverage.Post(1,1,2,3);
        True(SpinWait.SpinUntil(() => Volatile.Read(ref seen) == 1, 2000), "worker warm");
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i=2; i<=1025; ++i) coverage.Post(i,1,2,3);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        True(SpinWait.SpinUntil(() => Volatile.Read(ref seen) == 1025, 2000) && bytes == 0 && wrong == 0,
            $"all ordered level lines off producer; producer bytes={bytes}");
        Console.WriteLine($"C2FIX level summaries={seen} off_game_thread_errors={wrong} producer_bytes={bytes}");
    }

    private sealed class FakeSdl : ISdlPadApi
    {
        internal readonly ConcurrentQueue<string> Calls = new();
        internal SdlPadIdentity Identity = WiredSony;
        internal volatile bool IsConnected = true, FailNextSend, HandleMissing, TriggerOpenUnavailable;
        internal int Lookups;
        internal uint PreexistingStock;
        internal Action? BeforeRumble, BeforeClose;
        internal uint UnsupportedId;
        internal uint SteamId;
        internal bool HasHaptic = true, RejectMotor;
        internal int TriggerHandles, HidThread;
        public string Instance => "test SDL3";
        public string Error => "stand-in error";
        public bool HasStockHaptic(nint pad) => HasHaptic;

        public nint Find(uint id)
        {
            Interlocked.Increment(ref Lookups);
            return HandleMissing ? 0 : (nint)id;
        }
        public nint Open(uint id)
        {
            Calls.Enqueue("open:" + id);
            return (nint)id;
        }
        public void Close(nint pad) { BeforeClose?.Invoke(); Calls.Enqueue("close:" + pad); }
        public bool Connected(nint pad) => IsConnected;
        public SdlPadIdentity Identify(nint pad, uint id) => id == SteamId ? Identity with { SteamInput = true } :
            id == UnsupportedId ? Identity with { Virtual = true } : Identity;
        public nint OpenStock(nint pad) => pad;
        public void CloseStock(nint haptic) => Calls.Enqueue("closeStock:" + haptic);
        public uint StockDuration(nint haptic) => PreexistingStock;
        internal double LastHapticStrength;
        public bool PlayStock(nint haptic, double strength, uint duration)
        {
            LastHapticStrength = strength;
            Calls.Enqueue("stock:" + duration);
            return true;
        }
        public nint OpenTriggers(nint pad)
        {
            if (TriggerOpenUnavailable)
                return 0;
            TriggerHandles++;
            return pad + 1000;
        }
        public void CloseTriggers(nint hid) => TriggerHandles--;
        public int Send(nint hid, byte[] packet)
        {
            HidThread = Environment.CurrentManagedThreadId;
            True(hid > 1000 && TriggerHandles == 1, "trigger output uses the separate HID handle");
            Calls.Enqueue($"trigger:{packet[0]}/{packet[10]}/{packet[21]}");
            if (!FailNextSend)
                return 48;
            FailNextSend = false;
            return -1;
        }
        public bool Rumble(nint pad, MotorPulse pulse)
        {
            BeforeRumble?.Invoke();
            Calls.Enqueue($"rumble:{pulse.Low}/{pulse.High}/{pulse.DurationMs}");
            return !RejectMotor;
        }
    }
}
