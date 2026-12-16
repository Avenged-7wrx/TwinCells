// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using dc.en;
using dc.libs.heaps;
using dc.pr;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Array = System.Array;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    // Replace only the generated native event accessors. The installer, counted delegates, producer,
    // lifecycle, queue and worker are the delivered code. No level-load callback is dispatched.
    private static readonly Dictionary<System.Type, Delegate> OwnerHandlers = new();
    private static bool CaptureOwnerHook(MethodBase __originalMethod, Delegate __0)
    {
        if (__originalMethod.Name.StartsWith("add_", StringComparison.Ordinal))
            OwnerHandlers[__0.GetType()] = __0;
        return false;
    }

    private static void CaptureOwnerHooks(Harmony mock)
    {
        var prefix = new HarmonyMethod(typeof(DualSenseLiveCases), nameof(CaptureOwnerHook));
        using var members = new StreamReader(typeof(ModuleHost).Assembly.GetManifestResourceStream(ModuleHost.PatchMethodsResource)!);
        foreach (var row in members.ReadToEnd().Split('\n').Select(line => line.TrimEnd('\r').Split('\t')))
        {
            if (row.Length != 6 || !row[4].StartsWith("DualSenseHooks::") || !row[5].StartsWith("event:")) continue;
            var names = row[5][6..].Split("::");
            var ev = typeof(Hook_Game).Assembly.GetType(names[0], true)!.GetEvent(names[1])!;
            mock.Patch(ev.GetAddMethod()!, prefix: prefix);
            mock.Patch(ev.GetRemoveMethod()!, prefix: prefix);
        }
    }

    internal static void LateWorld(Sc sc)
    {
        sc.Install(18, 27);
        using var world = new ProxyWorld();
        using var connected = new CancellationTokenSource();
        var pad = new Pad();
        using var output = new DualSenseOutput(4, true, false, pad.Log.Enqueue, _ => 1, () => pad, clock: () => pad.Now);
        var f = world.ColdFeedback(output);
        s_padIndex = 3;
        ModEntry.me = null!;
        ModEntry._net = null;
        s_mainLevel = s_heroLevel = null;
        output.WatchPads([3], 3);
        if (!Until(() => output.Eligibility(3) == (PadFeedback)3)) throw new TimeoutException("USB discovery");
        world.LoadLevel();
        var mock = new Harmony("TwinCells.Tests.G10.LateWorld");
        CaptureOwnerHooks(mock);
        try
        {
            if (!SpinWait.SpinUntil(() =>
            {
                f.Frame();
                return OwnerHandlers.ContainsKey(typeof(dc.tool.skill.Hook_OldSkill.hook_interrupt));
            }, 10000)) throw new TimeoutException("late native installation");
            void Poll() { NextPoll(f) = 0; f.Frame(); }
            void Barrier()
            {
                output.ClaimStock(3);
                if (!Until(() => output.StockClaimed)) throw new TimeoutException("owner replay barrier");
            }
            void SettleGameplay()
            {
                Poll();
                if (output.Selected(3))
                {
                    if (!Until(() => DualSenseOutput.FeaturesOf(output.Status) != 0)) throw new TimeoutException("focused owner pad");
                    Poll();
                }
                Barrier();
            }
            Poll();
            Barrier();
            var hit = (Hook_Mob.hook_beforeTryToPreventDeath)OwnerHandlers[typeof(Hook_Mob.hook_beforeTryToPreventDeath)];
            var hurt = (Hook_Hero.hook_applyAttackResult)OwnerHandlers[typeof(Hook_Hero.hook_applyAttackResult)];
            var inner = (Hook_Hero.hook_damageFeedback)OwnerHandlers[typeof(Hook_Hero.hook_damageFeedback)];
            var stock = (Hook_GamePad.hook_rumble)OwnerHandlers[typeof(Hook_GamePad.hook_rumble)];
            void HitMob() => hit((_, _, _) => { }, null, world.Attack, 1);
            void HurtHero() => hurt((h, a) =>
            {
                s_life -= 5;
                inner((_, _, _) => stock(StockOriginal, world.GamePad, .2, .15), h, a, .05);
            }, world.Hero, world.Attack);

            foreach (var role in new[] { NetRole.None, NetRole.Host, NetRole.Client })
            {
                if (role != NetRole.None)
                {
                    var net = Proxy<NetNode>();
                    AccessTools.Field(typeof(NetNode), "_role").SetValue(net, role);
                    AccessTools.Field(typeof(NetNode), "_useSteamTransport").SetValue(net, true);
                    AccessTools.Field(typeof(NetNode), "_cts").SetValue(net, connected);
                    ModEntry._net = net;
                    ModEntry.me = world.Hero;
                    sc.True(net.IsAlive && net.IsHost == (role == NetRole.Host), "active replay role " + role);
                }
                SettleGameplay();
                Console.WriteLine($"DS3 owner gate role={role} coopHero={(ModEntry.me == null ? "missing" : "local")} mainLevel=current selected={output.Selected(3)}");
                int start = pad.Attempts, originals = s_originals;
                s_life = 100;
                for (int i = 0; i < 17; i++)
                {
                    HitMob();
                    if (i == 0 || i == 15) HurtHero();
                    if (i == 8) stock(StockOriginal, world.GamePad, .2, .15);
                }
                f.Frame();
                Barrier();
                Console.WriteLine($"DS3 owner role={role} id=3 loadCallbacks=0 mob=17 hurt=2 stock=3 originals={s_originals-originals} motorStarts={pad.Attempts-start}/20");
                sc.True(pad.Attempts-start == 20 && s_originals-originals == 3, "17 outgoing, two HP losses and one independent stock start in " + role);
            }
            s_mainLevel = null;
            SettleGameplay();
            Console.WriteLine($"DS3 owner gate role=Client coopHero=local mainLevel=missing selected={output.Selected(3)}");
            sc.True(output.Selected(3), "live hero level works with no main-level slot");
            world.LoadLevel();
            ModEntry.me = Proxy<Hero>();
            SettleGameplay();
            Console.WriteLine($"DS3 owner gate role=Client coopHero=other mainLevel=current selected={output.Selected(3)}");
            sc.True(output.Selected(3), "a stale multiplayer hero never replaces the live local hero");
            s_mainLevel = null;
            s_modalHistory = true;
            Poll();
            int prior = pad.Attempts;
            HitMob();
            s_weapon = null;
            HitMob(); // Skill with a local source and no sourceWeapon.
            f.Frame();
            Barrier();
            sc.Equal(2, pad.Attempts-prior, "attached hero level and actual pause survive stale co-op, main-level and modal history");
            s_heroLevel = null;
            Poll();
            HitMob();
            Barrier();
            int withoutLevel = pad.Attempts;
            sc.Equal(prior+2, withoutLevel, "unloaded world is silent");
            world.LoadLevel();
            s_paused = true;
            Poll();
            HitMob();
            Barrier();
            sc.Equal(withoutLevel, pad.Attempts, "actual pause blocks the hit");
            s_paused = false;
            HitMob();
            Barrier();
            sc.Equal(withoutLevel+1, pad.Attempts, "first unpaused event before another frame");
            var otherWeapon = Proxy<dc.tool.Weapon>();
            s_weapon = otherWeapon;
            s_weaponOwner = Proxy<Hero>();
            int afterLocal = pad.Attempts;
            HitMob();
            Barrier();
            sc.Equal(afterLocal, pad.Attempts, "remote weapon on the client has no motor output");
            s_weaponOwner = world.Hero;
            using var entered = new ManualResetEventSlim();
            using var unblock = new ManualResetEventSlim();
            pad.OnStart = () => { entered.Set(); unblock.Wait(2000); };
            HitMob();
            if (entered.Wait(300))
            {
                HitMob();
                Interlocked.Add(ref pad.Now, 200);
            }
            unblock.Set();
            Barrier();
            sc.Equal(afterLocal+1, pad.Attempts, "the admitted contact plays and the queued contact expires during the 200ms stall");
            sc.True(pad.Log.Any(s => s.Contains("state=local gameplay") && s.Contains("loaded=True paused=False") && s.Contains("coopHero=missing")) &&
                pad.Log.Any(s => s.Contains("state=paused") && s.Contains("paused=True")) &&
                pad.Log.Any(s => s.Contains("state=no-loaded-level") && s.Contains("loaded=False")), "ordered gameplay transitions carry their deciding live inputs");
            output.Close();
            foreach (var line in pad.Log.Where(s => s.Contains("state=") || s.Contains("history flush=")))
                Console.WriteLine("DS3 owner " + line);
        }
        finally
        {
            ModuleHost.ReleaseLateHooks(ModuleId.Pad, native: true);
            ModuleHost.ReleaseLateHooks(ModuleId.Pad, native: false);
            mock.UnpatchSelf();
            OwnerHandlers.Clear();
        }
    }

    internal static void Live3(Sc sc)
    {
        sc.Install(18, 27);
        using var world = new ProxyWorld();
        foreach (bool trigger in new[] { false, true })
        {
            RefusingQuit(sc, world, trigger);
            DirectClose(sc, trigger);
        }
        StockEdges(sc);
        FirstUnpausedHit(sc, world);
        MixedPads(sc);
        TriggerRetry(sc);
        EventCosts(sc, world);
        History(sc);
    }

    // Re-claiming the same stock ID acknowledges all earlier commands without touching hardware.
    private static void Drain(DualSenseOutput output)
    {
        output.ClaimStock(1);
        if (!Until(() => output.StockClaimed)) throw new TimeoutException("worker FIFO barrier");
    }

    private static void RefusingQuit(Sc sc, ProxyWorld world, bool trigger)
    {
        var pad = new Pad();
        using var output = pad.Output();
        var feedback = world.Feedback(output);
        int originals = 0;
        using var window = new DualSenseCases.FakeExitWindow(feedback, () => DualSenseCases.TryExit(() => ++originals > 0));
        output.Publish(output.Status, trigger ? new(TriggerSides.Left, TriggerSides.Left) : default, trigger ? null : Hit, false);
        Drain(output);
        pad.RefuseNeutral = trigger;
        pad.RefuseStop = !trigger;
        var timer = Stopwatch.StartNew();
        try
        {
            bool deferred = !DualSenseCases.TryExit(() => ++originals > 0);
            bool closed = DualSenseCases.PumpMessages(() => window.DispatchClose() || originals != 0, 1100);
            long ms = timer.ElapsedMilliseconds;
            int refused = trigger ? pad.NeutralRefusals : pad.StopRefusals;
            sc.True(deferred && closed && originals == 1 && refused > 0 && ms < 1000,
                "permanently rejected " + (trigger ? "neutral" : "motor zero") + " cannot hold the normal window close");
            Console.WriteLine($"DS3 quit trigger={trigger} original={originals} refusals={refused} ms={ms}");
        }
        finally
        {
            pad.ConnectedPad = false;
            DualSenseHooks.Uninstall();
        }
    }

    private static void DirectClose(Sc sc, bool stall)
    {
        var pad = new Pad();
        using var output = pad.Output();
        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        output.Publish(output.Status, new(TriggerSides.Left, TriggerSides.Left), null, false);
        Drain(output);
        if (stall) pad.OnNeutral = () => { entered.Set(); proceed.Wait(3000); };
        else pad.RefuseNeutral = true;
        var timer = Stopwatch.StartNew();
        var closing = Task.Run(output.Close);
        try
        {
            bool attempted = stall ? entered.Wait(500) : Until(() => Volatile.Read(ref pad.NeutralRefusals) > 0);
            bool closed = closing.Wait(1000);
            sc.True(attempted && closed && timer.ElapsedMilliseconds < 1000, "direct teardown has a wall-clock bound even inside the driver");
            Console.WriteLine($"DS3 CLR stall={stall} returned={closed} attempted={attempted} ms={timer.ElapsedMilliseconds} stiff={pad.Resisted}");
        }
        finally
        {
            pad.ConnectedPad = false;
            proceed.Set();
            if (!closing.Wait(3000) || !Until(() => output.Stopped)) throw new TimeoutException("exit fixture cleanup");
        }
    }

    private static void StockEdges(Sc sc)
    {
        foreach (bool native in new[] { false, true })
        {
            var pad = new Pad { Native = native };
            var session = new SdlPadSession(pad, 4, true, false, pad.Log.Enqueue, () => pad.Now);
            session.Acquire(1);
            session.ClaimStock(1);
            session.ObserveNativeStock(1, 2000, native ? null : new MotorPulse(10, 10, 1000));
            pad.Now = 1020;
            pad.RejectStartOnly = !native;
            session.ObserveNativeStock(1, 1070, native ? null : new MotorPulse(20, 20, 50));
            pad.RejectStartOnly = false;
            pad.Now = native ? 1100 : 1121;
            string result = session.ApplyMotor(Hit, false);
            sc.Equal(SdlPadSession.Accepted, result, "eligible hit after " + (native ? "shorter native stock" : "failed mirror replacement and back-off"));
            Console.WriteLine($"DS3 stock native={native} at={pad.Now} hit={result}");
            session.Release();
            session.ReleaseStock(true);
        }
        var usb = new Pad();
        using var output = usb.Output();
        output.ObserveNativeStock(1, 1000, output.BeginNativeStock(), .5, new(20, 20, 1000));
        Drain(output);
        usb.Now = 1020;
        usb.Focus = 0;
        if (!Until(() => DualSenseOutput.FeaturesOf(output.Status) == 0 && usb.Stops > 0)) throw new TimeoutException("accepted zero on blur");
        usb.Now = 1100;
        usb.Focus = 1;
        if (!Until(() => DualSenseOutput.FeaturesOf(output.Status) != 0)) throw new TimeoutException("focus restored");
        bool held = output.StockRumbling(usb.Now);
        output.Publish(output.Status, default, Hit, false);
        Drain(output);
        sc.True(!held && usb.Attempts == 2, "stopped one-second mirror permits the first refocused hit at +100ms");
        Console.WriteLine($"DS3 refocus stockHeld={held} firstStarts={usb.Attempts-1}");
    }

    private static void FirstUnpausedHit(Sc sc, ProxyWorld world)
    {
        var pad = new Pad();
        using var output = pad.Output();
        var feedback = world.Feedback(output);
        Hook<Hook_Game.hook_pause>("BeforePause")(_ => s_paused = true, Game.Class.ME);
        feedback.RouteStockRumble(StockOriginal, world.GamePad, .2, .15);
        feedback.Dealt(world.Attack);
        Drain(output);
        int paused = pad.Attempts;
        s_paused = false;
        Hook<Hook_Mob.hook_beforeTryToPreventDeath>("BeforeMobDeathCheck")((_, _, _) => { }, null, world.Attack, 1);
        feedback.Frame();
        Drain(output);
        sc.True(paused == 0 && pad.Attempts == 1, "pause silences cues and first unpaused hit beats the poll");
        Console.WriteLine($"DS3 pause startsDuring={paused} firstAfter={pad.Attempts-paused}");
    }

    private static void MixedPads(Sc sc)
    {
        foreach (bool steam in new[] { false, true })
        {
            var pad = new Pad { XboxPeer = true, SteamXbox = steam };
            using var output = pad.Output();
            using var entered = new ManualResetEventSlim();
            using var proceed = new ManualResetEventSlim();
            output.Publish(output.Status, new(TriggerSides.Left, TriggerSides.Left), null, false);
            Drain(output);
            pad.OnStart = () => { entered.Set(); proceed.Wait(3000); };
            output.Publish(output.Status, default, Hit, false);
            if (!entered.Wait(2500)) throw new TimeoutException("occupied motor");
            output.WatchPads([1, 2], 1);
            output.Publish(output.Status, new(TriggerSides.Left, TriggerSides.None), null, false);
            proceed.Set();
            if (!Until(() => pad.Log.Any(line => line.StartsWith("SDL id=2 ")))) throw new TimeoutException("peer scan");
            Drain(output);
            long status = output.Status;
            bool free = !pad.Resisted;
            pad.Now += 200;
            output.Publish(status, new(TriggerSides.Left, TriggerSides.Left), Hit, false);
            Drain(output);
            bool restored = pad.Resisted && pad.Attempts == 2 && pad.Pulses.All(p => p.Id == 1);
            sc.True(free && restored && DualSenseOutput.FeaturesOf(status) == (PadFeedback)3, "independent Xbox preserves cooldown release and both Sony outputs");
            Console.WriteLine($"DS3 peer steamXbox={steam} released={free} bothEffects={restored} features={DualSenseOutput.FeaturesOf(status)}");
        }
    }

    private static void TriggerRetry(Sc sc)
    {
        var pad = new Pad();
        using var output = pad.Output();
        pad.RejectResistance = 1;
        output.Publish(output.Status, new(TriggerSides.Left, TriggerSides.Left), Hit, false);
        Drain(output);
        pad.Now += 99;
        Drain(output);
        int early = pad.ResistAttempts;
        pad.Now++;
        bool recovered = Until(() => pad.Resisted);
        sc.True(early == 1 && recovered && pad.ResistAttempts == 2 && pad.Attempts == 1,
            "retry desired resistance after 100ms on the same connection while motors stay usable");
        Console.WriteLine($"DS3 trigger before100={early} recovered={recovered} resistAttempts={pad.ResistAttempts} motors={pad.Attempts}");
        // No motor ticket can mask the quiet interval between the neutral and resistance retry.
        var triggers = new Pad { RejectResistance = 1 };
        using var triggerOutput = triggers.Output();
        triggerOutput.Publish(triggerOutput.Status, new(TriggerSides.Left, TriggerSides.Left), null, false);
        Drain(triggerOutput);
        // A second round trip ensures the worker has passed its idle ticket accounting.
        Drain(triggerOutput);
        bool pending = triggerOutput.MayHaveEffects;
        Volatile.Write(ref triggers.Now, 1100);
        bool stiff = Until(() => triggers.Resisted);
        sc.True(pending && stiff && triggerOutput.MayHaveEffects, "a trigger-only retry retains its exit reset ticket across confirmed neutral");
        Console.WriteLine($"DS3 trigger-only pending={pending} stiff={stiff} resetOwed={triggerOutput.MayHaveEffects}");
    }

    private static void EventCosts(Sc sc, ProxyWorld world)
    {
        var command = AccessTools.Inner(typeof(DualSenseOutput), "Command");
        int size = (int)typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))!.MakeGenericMethod(command).Invoke(null, null)!;
        Console.WriteLine($"DS3 queue commandBytes={size}");
        var pad = new Pad();
        using var output = pad.Output();
        var stock = Hook<Hook_GamePad.hook_rumble>("FilterStockRumble");
        var mob = Hook<Hook_Mob.hook_beforeTryToPreventDeath>("BeforeMobDeathCheck");
        var outer = Hook<Hook_Hero.hook_applyAttackResult>("AroundHeroHit");
        var inner = Hook<Hook_Hero.hook_damageFeedback>("AroundHurtFeedback");
        Hook_Mob.orig_beforeTryToPreventDeath originalMob = (_, _, _) => { };
        Hook_Hero.orig_damageFeedback stockInside = (_, _, _) => stock(StockOriginal, world.GamePad, .2, .15);
        Hook_Hero.orig_applyAttackResult damage = (h, a) => { s_life = 95; inner(stockInside, h, a, .05); };
        var update = AccessTools.DeclaredMethod(typeof(DualSenseFeedback), "UpdateMotorOption").CreateDelegate<Action<DualSenseFeedback>>();
        var traits = AccessTools.DeclaredMethod(typeof(DualSenseFeedback), "Traits");
        const int n = 1000, warmup = 100;
        foreach (string path in new[] { "stock", "hit", "nested-damage" })
        {
            long bytes = 0;
            long[] times = new long[n];
            int starts = pad.Attempts, originals = s_originals;
            for (int i = -warmup; i < n; ++i)
            {
                var f = world.Feedback(output);
                update(f);
                if (path == "hit") traits.Invoke(f, [world.Attack.sourceWeapon]);
                s_life = 100;
                pad.Now += 1000;
                Drain(output);
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                if (path == "stock") stock(StockOriginal, world.GamePad, .2, .15);
                else
                {
                    if (path == "hit") mob(originalMob, null, world.Attack, 1);
                    else outer(damage, world.Hero, world.Attack);
                    f.Frame();
                }
                long elapsed = Stopwatch.GetTimestamp() - start, allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                if (i >= 0) { times[i] = elapsed; bytes += allocated; }
                Drain(output);
            }
            Array.Sort(times);
            double us = 1e6 / Stopwatch.Frequency;
            sc.True(bytes == 0 && pad.Attempts-starts == n+warmup && s_originals-originals == (path == "hit" ? 0 : n+warmup),
                "warmed " + path + " allocates zero through real hook and dispatch with every start");
            Console.WriteLine($"DS3 cost {path} n={n} p50_us={times[n/2]*us:F2} p95_us={times[n*95/100]*us:F2} B/event={(double)bytes/n:F1} starts={pad.Attempts-starts} originals={s_originals-originals}");
        }
    }

    private static void History(Sc sc)
    {
        foreach (bool swap in new[] { false, true })
        {
            var pad = new Pad();
            using var output = pad.Output();
            bool[] accepted = [true, false, !swap, swap, true, false];
            for (int i = 0; i < accepted.Length; ++i)
            {
                pad.Now = 1000 + i * 200;
                pad.RejectStartOnly = !accepted[i];
                output.Publish(output.Status, default, Hit, false);
                Drain(output);
            }
            int live = pad.Log.Count(s => s.StartsWith("history "));
            output.Close();
            string history = string.Join(" ", pad.Log.Where(s => s.StartsWith("history ")));
            int last = -1;
            bool ordered = true;
            for (int i = 0; i < accepted.Length; ++i)
            {
                string entry = $"seq={i+1} ms={1000+i*200} id=1 source=hit outcome={(accepted[i] ? "played reason=rc=1" : "dropped reason=rc=0")}";
                int at = history.IndexOf(entry, StringComparison.Ordinal);
                ordered &= at > last;
                last = at;
            }
            sc.True(live == 1 && ordered && output.Stopped, "one live batch then an ordered per-hit history at idle exit");
            Console.WriteLine($"DS3 log swapped={swap} liveBatches={live} ordered={ordered} {history}");
        }
    }
}
