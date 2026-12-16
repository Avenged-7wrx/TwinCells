// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using dc.en;
using dc.libs.heaps;
using dc.sdl;
using HarmonyLib;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    internal static void Live4(Sc sc)
    {
        sc.Install(18, 27);
        using var world = new ProxyWorld();
        Overlap(sc, stock: true);
        Overlap(sc, stock: false);
        foreach (var (delay, focusLoss) in new[] { (500, true), (500, false), (10, true), (12, false) })
            QueuedContact(sc, world, delay, focusLoss);
        LiveContact(sc, world);
        OptionsPreview(sc, world);
        NativeHurtResult(sc, world);
    }

    private static void Overlap(Sc sc, bool stock)
    {
        var pad = new Pad();
        var writes = new List<(long At, MotorPulse Pulse)>();
        pad.OnMotor = pulse => writes.Add((pad.Now, pulse));
        using var output = pad.Output();
        var original = stock ? new MotorPulse(19660, 19660, 1000) : new MotorPulse(11000, 39000, 45);
        if (stock) output.ObserveNativeStock(1, 1000, output.BeginNativeStock(), .30, original);
        else output.Publish(output.Status, default, original, false, "feedback");
        Drain(output);
        pad.Now += stock ? 20 : 10;
        output.PublishCombat(output.Status, Hit, "hit", 1);
        Drain(output);
        long due = 1000 + original.DurationMs;
        pad.Now += Hit.DurationMs;
        Drain(output);
        pad.Now = due;
        Drain(output);
        var starts = writes.Where(w => !w.Pulse.IsSilent).ToArray();
        var zeros = writes.Where(w => w.Pulse.IsSilent).ToArray();
        Console.WriteLine($"DS4 overlap stock={stock} due={due} writes=" +
            string.Join(",", writes.Select(w => $"{w.At}:{w.Pulse.Low}/{w.Pulse.High}/{w.Pulse.DurationMs}")));
        sc.True(starts.Length == 2 && starts[1].Pulse.Low == original.Low && starts[1].Pulse.High == original.High &&
            starts[1].At + starts[1].Pulse.DurationMs == due && zeros.Length == 1 && zeros[0].At == due,
            "contact preserves the active amplitude and deadline without a motor zero inside the " + (stock ? "boss" : "revive") + " pulse");
    }

    private static void QueuedContact(Sc sc, ProxyWorld world, int delay, bool focusLoss)
    {
        var pad = new Pad();
        using var output = pad.Output();
        var feedback = world.Feedback(output);
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        pad.OnStiff = () => { entered.Set(); resume.Wait(5000); };
        output.Publish(output.Status, new(TriggerSides.Left, TriggerSides.Left), null, false);
        if (!entered.Wait(2000)) throw new TimeoutException("park worker in trigger write");
        try
        {
            feedback.Dealt(world.Attack);
            if (focusLoss)
            {
                Volatile.Write(ref pad.Focus, 0);
                feedback.Dealt(world.Attack);
                Volatile.Write(ref pad.Focus, 1);
            }
            Interlocked.Add(ref pad.Now, delay);
        }
        finally { resume.Set(); }
        Drain(output);
        int delayed = pad.Attempts;
        uint duration = pad.Pulses.FirstOrDefault(p => p.Ms > 0).Ms;
        feedback.Dealt(world.Attack);
        Drain(output);
        Console.WriteLine($"DS4 queue age={delay} focusLoss={focusLoss} queuedStarts={delayed} duration={duration} firstNewStarts={pad.Attempts-delayed}");
        sc.True((delay >= Hit.DurationMs || focusLoss) ? delayed == 0 : delayed == 1 && duration == Hit.DurationMs-delay,
            $"queued 32ms cue at age {delay}, observed focus loss {focusLoss}");
        sc.Equal(1, pad.Attempts-delayed, "first fresh contact after queue drains");
    }

    private static void LiveContact(Sc sc, ProxyWorld world)
    {
        var pad = new Pad();
        using var output = pad.Output();
        var feedback = world.Feedback(output);
        foreach (string state in new[] { "dead", "detached", "transition" })
        {
            if (state == "dead") s_life = 0;
            if (state == "detached") s_heroLevel = null;
            if (state == "transition") world.Transition(true);
            int prior = pad.Attempts;
            NextPoll(feedback) = 0;
            feedback.Dealt(world.Attack);
            Drain(output);
            int beforeFrame = pad.Attempts;
            feedback.Frame();
            Drain(output);
            sc.Equal(prior, pad.Attempts, state + " contact never reaches the motor before or across its due frame");
            s_life = 100;
            world.LoadLevel();
            world.Transition(false);
            feedback.Dealt(world.Attack);
            Drain(output);
            sc.Equal(beforeFrame+1, pad.Attempts, "first eligible contact after " + state);
            Console.WriteLine($"DS4 world={state} beforePoll={beforeFrame-prior} firstRestored={pad.Attempts-beforeFrame}");
        }
    }

    private static void OptionsPreview(Sc sc, ProxyWorld world)
    {
        var pad = new Pad();
        using var output = pad.Output();
        var feedback = world.Feedback(output);
        var stock = Hook<Hook_GamePad.hook_rumble>("FilterStockRumble");
        world.Options(true);
        s_paused = true;
        try
        {
            NextPoll(feedback) = 0;
            feedback.Frame();
            Drain(output);
            int originals = s_originals;
            s_option = false;
            var validate = Hook<dc.ui.Hook_OptionsBase.hook_onValidate>("AroundOptionsValidate");
            validate(_ => { s_option = true; stock(StockOriginal, world.GamePad, 1, .1); }, dc.ui.Options.Class.ME);
            Drain(output);
            int preview = pad.Attempts;
            uint ms = pad.Pulses.LastOrDefault(p => p.Ms > 0).Ms;
            sc.True(s_originals-originals == 1 && preview == 1 && ms == 100, "Options preview forwards once and starts a 100ms motor");
            feedback.Dealt(world.Attack);
            stock(StockOriginal, world.GamePad, .3, 1);
            Volatile.Write(ref pad.Focus, 0);
            stock(StockOriginal, world.GamePad, 1, .1);
            Volatile.Write(ref pad.Focus, 1);
            s_option = false;
            stock(StockOriginal, world.GamePad, 1, .1);
            s_option = true;
            stock(StockOriginal, Proxy<GamePad>(), 1, .1);
            Drain(output);
            sc.True(pad.Attempts == preview && pad.ResistAttempts == 0 && s_originals-originals == 5,
                "combat, unrelated stock, background, option-off and another pad stay quiet during Options");
            Console.WriteLine($"DS4 preview original=1 starts={preview} duration={ms} excludedStarts={pad.Attempts-preview} resistance={pad.ResistAttempts}");
        }
        finally { world.Options(false); s_paused = false; s_option = true; }
    }

    private static void NativeHurtResult(Sc sc, ProxyWorld world)
    {
        var mock = new Harmony("TwinCells.Tests.G10.NativeHurtResult");
        CaptureOwnerHooks(mock);
        try
        {
            for (int step = 0; step < DualSenseHooks.NativeFeedbackSteps; step++)
                DualSenseHooks.InstallFeedbackHooks(PadFeedback.Motors, step);
            var hurt = (Hook_Hero.hook_applyAttackResult)OwnerHandlers[typeof(Hook_Hero.hook_applyAttackResult)];
            var inner = (Hook_Hero.hook_damageFeedback)OwnerHandlers[typeof(Hook_Hero.hook_damageFeedback)];
            var stock = (Hook_GamePad.hook_rumble)OwnerHandlers[typeof(Hook_GamePad.hook_rumble)];
            var leaf = OwnerHandlers.GetValueOrDefault(typeof(Hook_GameController.hook_rumble)) as Hook_GameController.hook_rumble;
            foreach (bool accepted in new[] { true, false })
            {
                var pad = new Pad { Native = true };
                using var output = pad.Output();
                world.Feedback(output);
                int originals = 0, leaves = 0;
                bool result = !accepted;
                Hook_GameController.orig_rumble driver = (_, _, _) => { leaves++; return accepted; };
                void Original(GamePad _, double amplitude, double seconds)
                {
                    originals++;
                    result = leaf == null ? driver(world.ControllerDevice, amplitude, (int)(seconds*1000)) :
                        leaf(driver, world.ControllerDevice, amplitude, (int)(seconds*1000));
                }
                s_life = 100;
                hurt((h, a) => { s_life = 95; inner((_, _, _) => stock(Original, world.GamePad, .2, .15), h, a, .05); },
                    world.Hero, world.Attack);
                Drain(output);
                bool reserved = output.StockRumbling(pad.Now);
                output.Close();
                string journal = pad.Log.Single(line => line.Contains("cue=damage "));
                Console.WriteLine($"DS4 native accepted={accepted} originals={originals} leaves={leaves} extraStarts={pad.Attempts+pad.NativeStarts} reserved={reserved} {journal}");
                sc.True(originals == 1 && leaves == 1 && result == accepted && pad.Attempts+pad.NativeStarts == 0 &&
                    reserved == accepted && journal.Contains(accepted ? "outcome=played reason=native-accepted" : "outcome=dropped reason=native-refused"),
                    "journal and reservation reflect the actual nested controller return " + accepted);
            }
        }
        finally
        {
            ModuleHost.ReleaseLateHooks(ModuleId.Pad, native: true);
            mock.UnpatchSelf();
            OwnerHandlers.Clear();
        }
    }
}
