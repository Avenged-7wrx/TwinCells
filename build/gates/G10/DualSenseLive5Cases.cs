// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using dc;
using dc.en;
using dc.libs.heaps;
using dc.sdl;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    internal static void Live5(Sc sc)
    {
        sc.Install(18, 27);
        foreach (bool native in new[] { false, true })
        {
            using var world = new ProxyWorld();
            world.ExposeConnectedGamepad();
            world.LoadLevel();
            s_mainLevel = null;
            ModEntry.me = null!;
            var pad = new Pad { Native = native };
            int gameThread = Environment.CurrentManagedThreadId, workerReadsToDeadline = 0;
            long Clock()
            {
                if (Environment.CurrentManagedThreadId != gameThread && Volatile.Read(ref workerReadsToDeadline) > 0 &&
                    Interlocked.Decrement(ref workerReadsToDeadline) == 0)
                    Interlocked.Increment(ref pad.Now);
                return Volatile.Read(ref pad.Now);
            }
            using var observed = new ManualResetEventSlim();
            using var returned = new ManualResetEventSlim();
            void Log(string line)
            {
                pad.Log.Enqueue(line);
                if (!line.Contains("cue=hit outcome=dropped reason=not-focused")) return;
                observed.Set();
                if (!returned.Wait(10000)) throw new TimeoutException("foreground return");
            }
            int enabledFrames = 0;
            using var output = new DualSenseOutput(4, true, false, Log, _ => Volatile.Read(ref pad.Focus),
                () => pad, enableFrame: enabled => Volatile.Write(ref enabledFrames, enabled ? 1 : 0),
                clock: Clock);
            var mock = new Harmony("TwinCells.Tests.G10.Live5.Events");
            CaptureOwnerHooks(mock);
            T Handler<T>() where T : Delegate => (T)OwnerHandlers[typeof(T)];
            try
            {
                DualSenseHooks.Install();
                // Only replace the transport. Boot discovery, selection and late registration run normally.
                var f = (DualSenseFeedback)AccessTools.Field(typeof(DualSenseHooks), "s_feedback").GetValue(null)!;
                Set(f, "_output", output);
                int boots = 0;
                var inventory = Boot.Class.ME.controller.activeGamepads;
                if (inventory.length != 1 || !ReferenceEquals(inventory.getDyn(0), world.GamePad))
                    throw new InvalidOperationException("boot controller inventory does not expose its selected pad");
                Handler<Hook_Boot.hook_init>()((_) => boots++, Boot.Class.ME);
                if (!SpinWait.SpinUntil(() => Volatile.Read(ref enabledFrames) != 0, 5000))
                    throw new TimeoutException("discovery did not enable the first frame");
                if (!SpinWait.SpinUntil(() =>
                {
                    DualSenseHooks.Frame(.016);
                    return OwnerHandlers.ContainsKey(typeof(dc.tool.skill.Hook_OldSkill.hook_interrupt)) &&
                        output.Selected(1) && (DualSenseOutput.FeaturesOf(output.Status) & PadFeedback.Motors) != 0;
                }, 15000)) throw new TimeoutException($"boot={boots} faulted={f.Faulted} eligible={output.Eligibility(1)} selected={output.Selected(1)} {string.Join(" | ", pad.Log)}");
                sc.Equal(1, boots, "loaded level, boot original and discovered gamepad");
                var stock = Handler<Hook_GamePad.hook_rumble>();
                var leaf = Handler<Hook_GameController.hook_rumble>();
                var mob = Handler<Hook_Mob.hook_beforeTryToPreventDeath>();
                void HitMob() => mob((_, _, _) => { }, null, world.Attack, 1);
                int originals = 0, leaves = 0;
                bool accepted = false, actual = false;
                Hook_GameController.orig_rumble driver = (_, _, _) => { leaves++; return accepted; };
                void Original(GamePad receiver, double strength, double seconds)
                {
                    originals++;
                    actual = leaf(driver, receiver.device.d, strength, (int)(seconds * 1000));
                }
                if (native)
                {
                    foreach (bool result in new[] { false, true })
                    {
                        accepted = result;
                        pad.Now += 2000;
                        Drain(output);
                        int beforeOriginal = originals, beforeLeaf = leaves, gamepad = pad.Attempts, haptic = pad.NativeStarts;
                        stock(Original, world.GamePad, .30, 1);
                        Drain(output);
                        bool reserved = output.StockRumbling(pad.Now);
                        pad.Now += 20;
                        HitMob(); Drain(output);
                        Console.WriteLine($"DS5 native accepted={accepted} returned={actual} reserved={reserved} originals={originals-beforeOriginal} leaves={leaves-beforeLeaf} nextGamepad={pad.Attempts-gamepad} nextNative={pad.NativeStarts-haptic}");
                        sc.True(actual == result && reserved == result && originals-beforeOriginal == 1 && leaves-beforeLeaf == 1 &&
                            pad.Attempts-gamepad == (result ? 0 : 1) && pad.NativeStarts-haptic == (result ? 1 : 0),
                            "independent reservation honors selected controller return " + result);
                    }
                    continue;
                }
                void Sample() => stock(Original, world.GamePad, 1, .1);
                var validate = OwnerHandlers.GetValueOrDefault(typeof(dc.ui.Hook_OptionsBase.hook_onValidate))
                    as dc.ui.Hook_OptionsBase.hook_onValidate;
                var damage = Handler<Hook_Hero.hook_applyAttackResult>();
                var hurt = Handler<Hook_Hero.hook_damageFeedback>();
                using var connection = new CancellationTokenSource();
                foreach (var role in new[] { NetRole.None, NetRole.Host, NetRole.Client })
                {
                    if (role != NetRole.None)
                    {
                        var net = Proxy<NetNode>();
                        AccessTools.Field(typeof(NetNode), "_role").SetValue(net, role);
                        AccessTools.Field(typeof(NetNode), "_useSteamTransport").SetValue(net, true);
                        AccessTools.Field(typeof(NetNode), "_cts").SetValue(net, connection);
                        ModEntry._net = net;
                        ModEntry.me = role == NetRole.Client ? Proxy<Hero>() : world.Hero;
                    }
                    world.Options(true);
                    s_paused = role == NetRole.None;
                    s_option = true;
                    int before = pad.Attempts;
                    Sample(); Drain(output); // Cinematic can be the first call in this menu.
                    int cinematicFirst = pad.Attempts-before;
                    void Validate()
                    {
                        // OptionsBase calls the widget's closure. The pinned Options callback
                        // inverts the field and calls rumble only on the enabled edge.
                        void Widget(dc.ui.OptionsBase _) { s_option = !s_option; if (s_option) Sample(); }
                        var menu = dc.ui.Options.Class.ME;
                        if (validate == null) Widget(menu); else validate(Widget, menu);
                    }
                    Validate(); Validate(); Drain(output);
                    int genuine = pad.Attempts-before-cinematicFirst;
                    pad.Now += 125;
                    Sample(); Drain(output);
                    int cinematicNext = pad.Attempts-before-cinematicFirst-genuine;
                    Validate(); Validate(); Drain(output);
                    int second = pad.Attempts-before-cinematicFirst-genuine-cinematicNext;
                    world.Options(false); s_paused = false;
                    HitMob(); Drain(output);
                    Console.WriteLine($"DS5 menu role={role} cinematicFirst={cinematicFirst} toggle={genuine} cinematicNext={cinematicNext} secondToggle={second} fresh={pad.Attempts-before-cinematicFirst-genuine-cinematicNext-second}");
                    sc.True(cinematicFirst == 0 && genuine == 1 && cinematicNext == 0 && second == 1 &&
                        pad.Attempts-before == 3, "menu dispatch scopes both actual enables and rejects either cinematic order " + role);
                    s_life = 100;
                    int start = pad.Attempts, calls = originals, nativeCalls = leaves;
                    int[] batches = [2, 5, 1, 4, 4, 1];
                    for (int batch = 0; batch < batches.Length; batch++)
                    {
                        pad.Now += 250;
                        for (int j = 0; j < batches[batch]; j++) HitMob();
                        if (batch is 0 or 4)
                            damage((h, a) => { s_life -= 5; hurt((_, _, _) => stock(Original, world.GamePad, .2, .15), h, a, .05); },
                                world.Hero, world.Attack);
                        if (batch == 3) stock(Original, world.GamePad, .2, .15);
                        DualSenseHooks.Frame(.016); Drain(output);
                    }
                    int admitted = pad.Attempts - start;
                    s_weaponOwner = Proxy<Hero>(); HitMob(); Drain(output); s_weaponOwner = world.Hero;
                    Console.WriteLine($"DS5 owner role={role} starts={admitted}/20 originals={originals-calls} leaves={leaves-nativeCalls} foreign={pad.Attempts-start-admitted}");
                    sc.True(admitted == 20 && originals-calls == 3 && leaves-nativeCalls == 3 && pad.Attempts-start == admitted,
                        "owner order through boot and installed handlers " + role);
                }
                var writes = new ConcurrentQueue<(long At, MotorPulse Pulse)>();
                pad.OnMotor = pulse => writes.Enqueue((pad.Now, pulse));
                long at = pad.Now + 1000;
                pad.Now = at; Drain(output); writes.Clear();
                stock(Original, world.GamePad, .30, 1); Drain(output);
                pad.Now = at+999; HitMob(); Drain(output);
                pad.Now = at+1000; Drain(output);
                pad.Now = at+1031; Drain(output);
                var expected = new[] { (at, new MotorPulse(19660, 19660, 1000)), (at+1000, Hit with { DurationMs = 31 }), (at+1031, default(MotorPulse)) };
                Console.WriteLine("DS5 tail " + string.Join(",", writes.Select(w => $"{w.At}:{w.Pulse.Low}/{w.Pulse.High}/{w.Pulse.DurationMs}")));
                sc.True(writes.SequenceEqual(expected), "boss amplitude to its deadline, contact amplitude for 31 ms, zero at contact deadline");

                // A millisecond can turn over while the worker is deciding whether to stop.
                // Move that real deadline across successive worker clock reads, after the contact is in its FIFO.
                const int crossings = 24;
                int cleanHandoffs = 0;
                for (int edge = 1; edge <= crossings; edge++)
                {
                    at = pad.Now + 1000;
                    pad.Now = at; Drain(output); writes.Clear();
                    stock(Original, world.GamePad, .30, 1); Drain(output);
                    pad.Now = at + 999; HitMob(); Drain(output);
                    Volatile.Write(ref workerReadsToDeadline, edge);
                    while (Volatile.Read(ref workerReadsToDeadline) > 0) Drain(output);
                    Drain(output);
                    pad.Now = at + 1031; Drain(output);
                    if (writes.SequenceEqual(new[] { (at, new MotorPulse(19660, 19660, 1000)),
                        (at + 1000, Hit with { DurationMs = 31 }), (at + 1031, default(MotorPulse)) })) cleanHandoffs++;
                    else Console.WriteLine($"DS5 handoff crossing={edge} " + string.Join(",", writes.Select(w => $"{w.At-at}:{w.Pulse.Low}/{w.Pulse.High}/{w.Pulse.DurationMs}")));
                }
                Console.WriteLine($"DS5 handoff clean={cleanHandoffs}/{crossings}");
                sc.Equal(crossings, cleanHandoffs, "no intervening stop when the clock advances inside worker dispatch");
                using (var stockEntered = new ManualResetEventSlim())
                using (var stockReturned = new ManualResetEventSlim())
                {
                    at = pad.Now + 1000;
                    pad.Now = at; Drain(output); writes.Clear();
                    pad.OnStart = () => { stockEntered.Set(); if (!stockReturned.Wait(10000)) throw new TimeoutException("stock return"); };
                    try
                    {
                        stock(Original, world.GamePad, .30, 1);
                        if (!stockEntered.Wait(5000)) throw new TimeoutException("stock write did not enter the driver");
                        pad.Now = at + 999; HitMob();
                        pad.Now = at + 1000; stockReturned.Set(); Drain(output);
                        pad.Now = at + 1031; Drain(output);
                        Console.WriteLine("DS5 held stock " + string.Join(",", writes.Select(w => $"{w.At-at}:{w.Pulse.Low}/{w.Pulse.High}/{w.Pulse.DurationMs}")));
                        sc.True(writes.SequenceEqual(new[] { (at, new MotorPulse(19660, 19660, 1000)),
                            (at + 1000, Hit with { DurationMs = 31 }), (at + 1031, default(MotorPulse)) }),
                            "queued contact takes over when the original stock driver returns at the deadline");
                    }
                    finally { stockReturned.Set(); pad.OnStart = null; }
                }
                pad.OnMotor = null;

                using var held = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                pad.OnStart = () => { held.Set(); if (!release.Wait(10000)) throw new TimeoutException("driver hold"); };
                try
                {
                    HitMob();
                    if (!held.Wait(5000)) throw new TimeoutException("first motor entered driver");
                    HitMob(); HitMob();
                    pad.Now += 5; Volatile.Write(ref pad.Focus, 0); release.Set();
                    if (!observed.Wait(5000)) throw new TimeoutException("worker saw background");
                    int beforeReturn = pad.Attempts;
                    pad.Now += 7; Volatile.Write(ref pad.Focus, 1); returned.Set(); Drain(output);
                    int stale = pad.Attempts-beforeReturn;
                    HitMob(); Drain(output);
                    Console.WriteLine($"DS5 worker-only lostFocus queued=2 age=12 stale={stale} fresh={pad.Attempts-beforeReturn-stale}");
                    sc.True(stale == 0 && pad.Attempts-beforeReturn-stale == 1, "per-command worker observation invalidates its batch, fresh hit starts");
                }
                finally { release.Set(); returned.Set(); pad.OnStart = null; }
                StockCost(sc, output, pad, world.GamePad, stock, Original);
            }
            finally
            {
                returned.Set();
                DualSenseHooks.Uninstall();
                ModuleHost.ReleaseLateHooks(ModuleId.Pad, native: true);
                ModuleHost.ReleaseLateHooks(ModuleId.Pad, native: false);
                mock.UnpatchSelf();
                OwnerHandlers.Clear();
                s_option = true; s_paused = false;
            }
        }
    }

    private static void StockCost(Sc sc, DualSenseOutput output, Pad pad, GamePad gamepad,
        Hook_GamePad.hook_rumble stock, Hook_GamePad.orig_rumble original)
    {
        const int n = 1000, warmup = 100;
        var times = new long[n];
        var allocations = new long[n];
        long bytes = 0;
        int starts = pad.Attempts;
        for (int i = -warmup; i < n; i++)
        {
            pad.Now += 1000; Drain(output);
            long allocated = GC.GetAllocatedBytesForCurrentThread(), t = Stopwatch.GetTimestamp();
            stock(original, gamepad, .2, .15);
            long elapsed = Stopwatch.GetTimestamp()-t;
            if (i >= 0)
            {
                times[i] = elapsed;
                allocations[i] = GC.GetAllocatedBytesForCurrentThread() - allocated;
                bytes += allocations[i];
            }
            Drain(output);
        }
        System.Array.Sort(times);
        double us = 1e6 / Stopwatch.Frequency;
        Console.WriteLine($"DS5 stock persistent n={n} p50_us={times[n/2]*us:F2} p95_us={times[n*95/100]*us:F2} B/event={(double)bytes/n:F1} starts={pad.Attempts-starts}");
        if (bytes != 0)
            Console.WriteLine("DS5 allocated bytes by sample " + string.Join(",", Enumerable.Range(0,n).Where(i => allocations[i] != 0).Select(i => $"{i}={allocations[i]}")));
        sc.True(bytes == 0 && pad.Attempts-starts == n+warmup, "persistent stock with controller leaf and every write");
    }
}
