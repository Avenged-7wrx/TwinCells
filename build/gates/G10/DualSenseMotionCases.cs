// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using dc.en;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using HarmonyLib;
using TwinCells.Platform.Haptics;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    private sealed class ClockedRender : IMotionSink
    {
        private readonly AutoResetEvent _request = new(false), _done = new(false);
        private readonly float[] _pcm = new float[480 * 4];
        public int Available() => _request.WaitOne(10) ? 480 : 0;
        public void Write(float[] block, int count, MotionSession owner, int epoch)
        {
            if (owner.BlockCurrent(epoch)) Array.Copy(block, _pcm, count * 4);
            else Array.Clear(_pcm);
            _done.Set();
        }
        public void Dispose() { _request.Dispose(); _done.Dispose(); }
        internal void Expect(Sc sc, MotionMixer reference, string message)
        {
            var expected = new float[_pcm.Length]; reference.Fill(expected, false);
            _request.Set();
            if (!_done.WaitOne(3000)) throw new TimeoutException(message);
            sc.True(_pcm.SequenceEqual(expected), message + ": all 1,920 samples, including front-channel silence");
        }
    }

    private static bool s_running;
    private static bool RunAnim(ref bool __result) { __result = s_running; return false; }

    internal static void Motion(Sc sc)
    {
        sc.Install(18, 27);
        using var connection = new CancellationTokenSource();
        var animation = new Harmony("TwinCells.Tests.G10.Motion");
        animation.Patch(AccessTools.DeclaredMethod(typeof(Hero), "isPlayingRunAnim"),
            prefix: new HarmonyMethod(typeof(DualSenseLiveCases), nameof(RunAnim)));
        try
        {
            foreach (bool hd in new[] { false, true })
            {
                var sink = new ClockedRender();
                using var rig = new InstalledPad(false, new MotionSettings(hd ? HapticMode.Hd : HapticMode.Motors, true, hd, 100),
                    hd ? path => path == "memory:physical-usb" ? sink : throw new InvalidOperationException(path) : null);
                rig.CompleteInstall();
                if (!SpinWait.SpinUntil(() =>
                    {
                        rig.Poll(); return rig.Output.Movement()?.Route == (hd ? MotionRoute.Hd : MotionRoute.Motors);
                    }, 3000))
                    throw new TimeoutException($"movement owner hd={hd} wants={rig.Feedback.WantsVibration} status={rig.Output.Status} " +
                        string.Join(" ", new[] { "_movementEnabled", "_movementWindow", "_motion", "_motionSettings", "_selection", "_appliedSelection" }
                            .Select(n => n + "=" + AccessTools.Field(typeof(DualSenseOutput), n).GetValue(rig.Output))) +
                        $" log={string.Join("|", rig.Pad.Log)}");
                var step = rig.Handler<Hook_Hero.hook_playStepSound>();
                var land = rig.Handler<Hook_Hero.hook_onLand>();
                var hero = rig.World.Hero;
                var remote = Proxy<Hero>();
                int originals = 0;
                Hook_Hero.orig_playStepSound orig = _ => originals++;
                Hook_Hero.orig_onLand nested = (actor, _) => step(orig, actor);
                var marker = AccessTools.Field(typeof(KingWeaponSupport), "_contextDepth");
                var model = new MotionMixer();
                foreach (var role in new[] { NetRole.None, NetRole.Host, NetRole.Client })
                {
                    rig.Role(role, connection);
                    rig.Poll();
                    long t = rig.Quiet();
                    var m = rig.Output.Movement()!; m.Reset(); model.Generation(m.Epoch);
                    s_running = true;
                    step(orig, remote); land(nested, remote, 1.5);
                    marker.SetValue(null, 1);
                    try { step(orig, hero); land(nested, hero, 1.5); }
                    finally { marker.SetValue(null, 0); }
                    s_running = false; step(orig, hero); s_running = true;
                    land(nested, hero, double.NaN); land(nested, hero, 0);
                    if (hd) sink.Expect(sc, model, $"{role} remote, replay, walking, invalid height");
                    else { Thread.Sleep(25); sc.Equal(0, rig.Wire.Count, $"{role} no forbidden motor starts"); }
                    void Event(int offset, MotionCue cue, float weight)
                    {
                        rig.At(t + offset);
                        if (cue == MotionCue.Landing) land(nested, hero, weight * 1.5);
                        else step(orig, hero);
                        var e = new MotionEvent(cue, weight, t + offset, m.Epoch);
                        if (hd)
                        {
                            model.Start(e, 100); sink.Expect(sc, model, $"{role} {cue} {weight}");
                            sc.True(rig.Wire.All(w => w.Pulse.IsSilent), $"{role} no duplicate motor");
                        }
                        else
                        {
                            if (!SpinWait.SpinUntil(() => rig.Wire.Any(w => !w.Pulse.IsSilent), 3000)) throw new TimeoutException($"{role} {cue}");
                            var starts = rig.Wire.Where(w => !w.Pulse.IsSilent).ToArray();
                            sc.True(starts.Length == 1 && starts[0].At == t + offset && starts[0].Pulse == e.Motor(100), $"{role} exact motor {cue}");
                            rig.Wire.Clear();
                        }
                    }
                    Event(0, MotionCue.LeftStep, 0); Event(80, MotionCue.RightStep, 0);
                    Event(160, MotionCue.LeftStep, 0); Event(650, MotionCue.Landing, .25f); Event(900, MotionCue.Landing, 1);
                    s_option = false; step(orig, hero); land(nested, hero, 1); rig.Poll();
                    sc.True(rig.Output.Movement() == null, $"{role} game Vibrations off");
                    s_option = true; rig.Poll(); rig.Settle();
                    rig.Handler<Hook_Game.hook_pause>()(_ => { }, Game.Class.ME);
                    sc.True(rig.Output.Movement() == null, $"{role} menu retires immediately");
                    rig.Settle();
                    rig.Handler<Hook_Hero.hook_onDie>()(_ => { }, remote);
                    sc.True(rig.Output.Movement() != null, $"{role} remote death keeps local movement");
                    rig.Handler<Hook_Hero.hook_onDie>()(_ => { }, hero);
                    sc.True(rig.Output.Movement() == null, $"{role} local death retires immediately");
                    rig.Poll();
                }
                rig.Handler<dc.ui.hud.Hook_MiniMap.hook_fullscreen>()(_ => { }, null!);
                sc.True(rig.Output.Movement() == null, "map opens before next frame");
                rig.Settle();
                var previous = rig.Output.Movement()!;
                int before = previous.Epoch;
                rig.Pad.Focus = 0;
                step(orig, hero);
                sc.True(rig.Output.Movement() == null && previous.Epoch != before, "focus loss retires queued generation");
                rig.Pad.Focus = 1;
                rig.FrameUntil(() => { rig.Poll(); return rig.Output.Movement() != null; }, "focused world");
                rig.Handler<Hook_Game.hook_onDispose>()(_ => { }, Game.Class.ME);
                sc.True(rig.Output.Movement() == null, "level disposal retires old actor");
                rig.Settle();
                if (!hd) MotionCosts(sc, rig, step, land);
                rig.Output.WatchPads([], 0);
                sc.True(rig.Output.Movement() == null && previous.Route == MotionRoute.Closed, "USB unplug closes the old route immediately");
                sc.True(originals > 0, "originals reached, including nested landing footstep");
            }
            int opens = 0;
            using (var disabled = new InstalledPad(false, new MotionSettings(HapticMode.Auto, false, true, 100), _ => { opens++; return null; }))
            {
                disabled.CompleteInstall();
                disabled.Handler<Hook_Hero.hook_playStepSound>()(_ => { }, disabled.World.Hero);
                disabled.Handler<Hook_Hero.hook_onLand>()((_, _) => { }, disabled.World.Hero, 1);
                Thread.Sleep(50);
                sc.True(opens == 1 && disabled.Output.Movement() == null && disabled.Wire.All(w => w.Pulse.IsSilent), "movement disabled has zero starts while combat independently probes HD");
            }
            opens = 0;
            using (var bt = new InstalledPad(false, new MotionSettings(HapticMode.Auto, true, true, 50), _ => { opens++; return null; }, bluetooth: true))
            {
                bt.CompleteInstall();
                bt.FrameUntil(() => { bt.Poll(); return bt.Output.Movement()?.Route == MotionRoute.Motors; }, "Bluetooth motors");
                bt.Handler<Hook_Hero.hook_playStepSound>()(_ => { }, bt.World.Hero);
                sc.True(SpinWait.SpinUntil(() => bt.Wire.Any(w => w.Pulse == new MotorPulse(16000, 11000, 52)), 3000) && opens == 0,
                    "identified physical Bluetooth Sony uses only the 50 percent motor fallback");
            }
        }
        finally { animation.UnpatchSelf(); }
    }

    private static void MotionCosts(Sc sc, InstalledPad rig, Hook_Hero.hook_playStepSound step, Hook_Hero.hook_onLand land)
    {
        var hero = rig.World.Hero;
        // An output with no device discovery sleeps indefinitely. Its selected identities are the
        // installed rig's. Only this test reads its ring, after each timed production callback.
        long now = 100;
        rig.FrameUntil(() => { rig.Poll(); return rig.Feedback.LocalMovement(hero)?.Route == MotionRoute.Motors; }, "motor producer ready for timing");
        using var output = new DualSenseOutput(4, true, false, _ => { }, _ => 1, () => null, clock: () => now);
        var wake = (int[])AccessTools.Field(typeof(DualSenseOutput), "_wakeState").GetValue(output);
        if (!SpinWait.SpinUntil(() => Volatile.Read(ref wake[0]) == 1, 2000))
            throw new TimeoutException("timing worker must be parked before borrowing the selected device");
        var measured = new MotionSession(InstalledPad.Id, 100, () => now);
        measured.Open(null, null, () => true, _ => { });
        foreach (var name in new[] { "_selection", "_appliedSelection", "_movementWindow" })
        {
            var field = AccessTools.Field(typeof(DualSenseOutput), name);
            field.SetValue(output, field.GetValue(rig.Output));
        }
        AccessTools.Field(typeof(DualSenseOutput), "_motion").SetValue(output, measured);
        AccessTools.Field(typeof(DualSenseOutput), "_motionWatch").SetValue(output, AccessTools.Field(typeof(DualSenseOutput), "_watch").GetValue(output));
        output.EnableMovement(true);
        Set(rig.Feedback, "_output", output);
        try
        {
            Hook_Hero.orig_playStepSound empty = _ => { };
            Hook_Hero.orig_onLand emptyLand = (_, _) => { };
            Hook_Hero.orig_onDie emptyDeath = _ => { };
            var death = rig.Handler<Hook_Hero.hook_onDie>();
            Measure("baseline", () => empty(hero), false);
            Measure("step", () => step(empty, hero), true);
            Measure("landing", () => land(emptyLand, hero, 1.5), true);
            Measure("death", () => death(emptyDeath, hero), false);
            void Measure(string name, Action fire, bool writes)
            {
                var ticks = new long[100000];
                // Let tiered compilation settle for the whole callback and fixture before the steady-state window.
                long warmUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
                do
                {
                    for (int i = 0; i < 5000; i++) { output.EnableMovement(true); now += 150; fire(); measured.TakeMotor(out _); }
                } while (Stopwatch.GetTimestamp() < warmUntil);
                int accepted = 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < ticks.Length; i++)
                {
                    now += 150;
                    output.EnableMovement(true);
                    long start = Stopwatch.GetTimestamp(); fire(); ticks[i] = Stopwatch.GetTimestamp() - start;
                    if (measured.TakeMotor(out _)) accepted++;
                }
                bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Array.Sort(ticks); double us = 1e6 / Stopwatch.Frequency;
                Console.WriteLine($"C1 {name} n={ticks.Length} p50_us={ticks[50000]*us:F3} p95_us={ticks[95000]*us:F3} p99_us={ticks[99000]*us:F3} bytes={bytes} accepted={accepted}");
                sc.True(accepted == (writes ? ticks.Length : 0) && bytes == 0 && ticks[95000]*us <= .500001, "complete installed hook budget " + name);
            }
        }
        finally { Set(rig.Feedback, "_output", rig.Output); measured.Close(); }
    }
}
