// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using dc;
using dc.en;
using dc.libs.heaps;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using dc.tool.hero;
using dc.tool.skill;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Type = System.Type;
using Array = System.Array;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    private static readonly MotorPulse Hit = MotorPulse.Dealt(HitWeight.Ordinary, false);
    private static readonly Hook_GamePad.orig_rumble StockOriginal = (_, _, _) => s_originals++;
    private static int s_life, s_originals, s_readyReads;
    private static bool s_cooling;
    private static bool s_option = true, s_paused, s_modalHistory;
    private static int s_padIndex;
    private static dc.Viewport? s_soundViewport;
    private static bool SoundViewport(ref dc.Viewport __result) { __result=s_soundViewport!; return false; }
    private static Level? s_mainLevel, s_heroLevel;
    private static Weapon? s_weapon;
    private static Hero? s_weaponOwner;
    private static T Proxy<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static void Set(DualSenseFeedback feedback, string field, object value) =>
        AccessTools.Field(typeof(DualSenseFeedback), field).SetValue(feedback, value);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_nextPoll")]
    private static extern ref long NextPoll(DualSenseFeedback feedback);
    private static bool Until(Func<bool> done) => SpinWait.SpinUntil(done, 2500);
    private static T Hook<T>(string name) where T : Delegate =>
        AccessTools.DeclaredMethod(typeof(DualSenseHooks), name).CreateDelegate<T>();

    private sealed class Pad : ISdlPadApi
    {
        internal long Now = 1000;
        internal int Focus = 1, Attempts, Stops, StiffId, NativeStarts;
        internal bool Reject, RejectStartOnly, Steam, Native, XboxPeer, SteamXbox;
        internal volatile bool ConnectedPad = true, RefuseNeutral, RefuseStop;
        internal string? UsbPath;
        internal bool Bluetooth;
        internal int RejectResistance, ResistAttempts, NeutralRefusals, StopRefusals;
        internal volatile bool Resisted;
        internal Action? OnStiff, OnNeutral, OnStart;
        internal Action<MotorPulse>? OnMotor;
        internal readonly ConcurrentQueue<(int Id, uint Ms)> Pulses = new();
        internal readonly ConcurrentQueue<string> Log = new();
        public bool SteamOwnsPlayStation => Steam;
        public string Instance => "in-memory SDL";
        public string Error => "stand-in rejection";
        public nint Find(uint id) => (nint)id;
        public nint Open(uint id) => (nint)id;
        public void Close(nint pad) { }
        public bool Connected(nint pad) => ConnectedPad;
        public SdlPadIdentity Identify(nint pad, uint id) => id == 2 && XboxPeer
            ? new(3, 3, 0x045E, 0x02EA, true, SteamXbox, SteamXbox, true, !SteamXbox)
            : new(6, 6, 0x054C, 0x0CE6, !Bluetooth, false, false, true, true, UsbPath, Bluetooth);
        public bool HasStockHaptic(nint pad) => Native;
        public nint OpenStock(nint pad) => pad;
        public void CloseStock(nint haptic) { }
        public uint StockDuration(nint haptic) => 0;
        public bool PlayStock(nint haptic, double strength, uint duration)
        {
            Interlocked.Increment(ref NativeStarts);
            return true;
        }
        public nint OpenTriggers(nint pad) => pad;
        public void CloseTriggers(nint hid) { }
        public int Send(nint hid, byte[] packet)
        {
            bool stiff = packet[10] == 0x21 || packet[21] == 0x21;
            if (stiff)
            {
                Interlocked.Increment(ref ResistAttempts);
                OnStiff?.Invoke();
                if (Interlocked.Exchange(ref RejectResistance, 0) != 0) return -1;
            }
            else if (Resisted)
            {
                OnNeutral?.Invoke();
                if (RefuseNeutral) { Interlocked.Increment(ref NeutralRefusals); return -1; }
            }
            StiffId = (int)hid;
            Resisted = stiff;
            return 48;
        }
        public bool Rumble(nint pad, MotorPulse pulse)
        {
            OnMotor?.Invoke(pulse);
            Pulses.Enqueue(((int)pad, pulse.DurationMs));
            if (pulse.IsSilent) Interlocked.Increment(ref Stops);
            else { OnStart?.Invoke(); Interlocked.Increment(ref Attempts); }
            if (pulse.IsSilent && RefuseStop) { Interlocked.Increment(ref StopRefusals); return false; }
            return !Reject && (pulse.IsSilent || !RejectStartOnly);
        }
        internal DualSenseOutput Output()
        {
            var output = new DualSenseOutput(4, true, false, Log.Enqueue, _ => Volatile.Read(ref Focus),
                () => this, clock: () => Volatile.Read(ref Now));
            output.WatchPads([1], 1);
            if (!Until(() => output.Eligibility(1) != PadFeedback.None)) throw new TimeoutException("probe");
            output.ClaimStock(1);
            output.Select(1, 1);
            if (!Until(() => output.StockClaimed && DualSenseOutput.FeaturesOf(output.Status) != 0)) throw new TimeoutException("acquire");
            return output;
        }
    }

    internal static void Run(Sc sc)
    {
        sc.Install(18, 27);
        var pad = new Pad();
        var session = new SdlPadSession(pad, 4, true, false, pad.Log.Enqueue, () => pad.Now);
        session.ClaimStock(1);
        session.Acquire(1);
        pad.Reject = true;
        session.Apply(TriggerSides.Right, Hit, false);
        pad.Reject = false;
        session.Apply(TriggerSides.Right, Hit, false);
        int during = pad.Attempts;
        pad.Now += 100;
        session.Apply(TriggerSides.Right, Hit, false);
        sc.True(during == 1 && pad.Attempts == 2 && session.MotorConfirmed && pad.Resisted, "1: same ID recovers at +100ms with resistance intact");
        Console.WriteLine($"DS2 1 backoff attempts={during} recoveredAttempts={pad.Attempts} stiff={pad.Resisted}");
        session.Release();

        using var world = new ProxyWorld();
        Damage(sc, world);
        Handover(sc);
        Shutdown(sc, world);
        Refocus(sc, world);
        Diagnostics(sc, world);
        pad = new Pad { Steam = true };
        int callbacks = 0;
        using (var output = new DualSenseOutput(4, true, false, pad.Log.Enqueue, _ => 1, () => pad,
            _ => Interlocked.Increment(ref callbacks)))
        {
            output.WatchPads([1], 1);
            Until(() => pad.Log.Any(line => line.StartsWith("SDL id=")));
            // Synchronise with the scan that printed the classification.
            output.Select(1, 1);
            Until(() => output.SelectionAcknowledged);
            var feedback = new DualSenseFeedback();
            if (output.Eligibility(1) != 0)
            {
                output.ClaimStock(1);
                Until(() => output.StockClaimed && DualSenseOutput.FeaturesOf(output.Status) != 0);
                feedback = world.Feedback(output);
            }
            s_originals = 0;
            feedback.RouteStockRumble(StockOriginal, world.GamePad, .2, .15);
            Until(() => !output.StockRumbling(long.MaxValue));
            sc.True(output.Eligibility(1) == 0 && !output.NeedsFrame && callbacks == 0 && s_originals == 1 &&
                pad.Attempts == 0, "7: unmarked Sony with Steam PlayStation routing stays dormant and forwards stock once");
            Console.WriteLine($"DS2 7 unmarked steam features={output.Eligibility(1)} callbacks={callbacks} original={s_originals} starts={pad.Attempts}");
        }
        Costs(sc, world);
    }

    private static void Damage(Sc sc, ProxyWorld world)
    {
        var pad = new Pad();
        using var output = pad.Output();
        var feedback = world.Feedback(output);
        var outer = Hook<Hook_Hero.hook_applyAttackResult>("AroundHeroHit");
        var inner = Hook<Hook_Hero.hook_damageFeedback>("AroundHurtFeedback");
        var stock = Hook<Hook_GamePad.hook_rumble>("FilterStockRumble");
        s_originals = 0;
        void Attack(int loss)
        {
            s_life = 100;
            outer((hero, attack) =>
            {
                s_life -= loss;
                inner((_, _, _) => stock(StockOriginal, world.GamePad, .2, .15), hero, attack, .05);
            }, world.Hero, world.Attack);
            Drain(output);
            pad.Now += 200;
            feedback.Frame();
        }
        Attack(5);
        Until(() => pad.Pulses.Any(p => p.Ms == 52));
        var starts = pad.Pulses.Where(p => p.Ms != 0).Select(p => p.Ms).ToArray();
        sc.True(s_originals == 1 && starts.SequenceEqual(new uint[] { 52 }), "2: a nested 5-HP loss and a 200ms frame gap produce one HP-scaled pulse");
        Console.WriteLine($"DS2 2 originals={s_originals} starts_ms={string.Join(",", starts)}");
        int prior = pad.Attempts;
        Attack(0);
        sc.True(Until(() => pad.Attempts > prior) && s_originals == 2, "zero HP loss preserves the nested stock cue exactly once");
    }

    private static void Handover(Sc sc)
    {
        var pad = new Pad();
        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        using var output = pad.Output();
        pad.OnStiff = () => { entered.Set(); proceed.Wait(3000); };
        output.Publish(output.Status, new TriggerChange(TriggerSides.Left, TriggerSides.Left), Hit, false);
        if (!entered.Wait(2500)) throw new TimeoutException("HID entry");
        output.WatchPads([1, 2], 2);
        output.Select(2, 1);
        proceed.Set();
        sc.True(Until(() => pad.StiffId == 2) && pad.Attempts == 0 && !pad.Resisted, "3: switching during HID drops the old motor after the write");
        Console.WriteLine($"DS2 3 selected=2 lastHid={pad.StiffId} staleStarts={pad.Attempts}");
    }

    private static void Shutdown(Sc sc, ProxyWorld world)
    {
        var pad = new Pad();
        using var output = pad.Output();
        world.Feedback(output);
        output.Publish(output.Status, new TriggerChange(TriggerSides.Left, TriggerSides.Left), Hit, false);
        Until(() => pad.Attempts == 1);
        pad.Now += 33;
        bool stopped = SpinWait.SpinUntil(() => pad.Stops != 0, 250);
        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        pad.OnNeutral = () => { entered.Set(); proceed.Wait(3000); };
        var shutdown = Hook<EventHandler>("ProcessExit");
        var exit = new Thread(() => shutdown(null, EventArgs.Empty)) { IsBackground = true };
        exit.Start();
        bool reached = entered.Wait(2500);
        bool early = exit.Join(100);
        proceed.Set();
        sc.True(reached && exit.Join(2500) && !early && !pad.Resisted && stopped, "4: direct CLR callback awaits neutral and the worker stops a 32ms pulse without an SDL update");
        Console.WriteLine($"DS2 4 explicitStop={stopped} CLRreturnedWhileHeld={early} endStiff={pad.Resisted}");
        AccessTools.Field(typeof(DualSenseHooks), "s_shuttingDown").SetValue(null, 0);
    }

    private static void Refocus(Sc sc, ProxyWorld world)
    {
        var pad = new Pad();
        using var output = pad.Output();
        var feedback = world.Feedback(output);
        pad.Focus = 0;
        Until(() => DualSenseOutput.FeaturesOf(output.Status) == 0);
        feedback.ObserveOutputStatus(output.Status);
        pad.Focus = 1;
        feedback.Dealt(world.Attack);
        feedback.Frame();
        bool hit = Until(() => pad.Attempts > 0);
        pad.Focus = 0;
        Until(() => DualSenseOutput.FeaturesOf(output.Status) == 0);
        feedback.ObserveOutputStatus(output.Status);
        pad.Focus = 1;
        Until(() => DualSenseOutput.FeaturesOf(output.Status) != 0);
        feedback.ObserveOutputStatus(output.Status);
        int before = pad.Attempts;
        feedback.RouteStockRumble(StockOriginal, world.GamePad, .2, .15);
        bool stock = Until(() => pad.Attempts > before);
        sc.True(hit && stock, "5: first hit and first stock cue after focus, before the next 34ms poll");
        Console.WriteLine($"DS2 5 beforeOptionPoll hit={hit} stock={stock}");
    }

    private static void Diagnostics(Sc sc, ProxyWorld world)
    {
        var pad = new Pad();
        using var output = pad.Output();
        var feedback = world.Feedback(output);
        pad.Reject = true;
        output.Publish(output.Status, default, Hit, false);
        Until(() => pad.Attempts != 0);
        output.Publish(output.Status, default, Hit, false);
        Until(() => pad.Log.Any(s => s.Contains("reason=back-off")) || DualSenseOutput.FeaturesOf(output.Status) == 0);
        pad.Focus = 0;
        for (int i = 0; i < 1000; i++)
            feedback.Dealt(world.Attack);
        feedback.Hurt(105, 100, world.Hero);
        feedback.RouteStockRumble(StockOriginal, Proxy<GamePad>(), .2, .15);
        s_paused = true;
        feedback.Suspend();
        feedback.RouteStockRumble(StockOriginal, world.GamePad, .2, .15);
        Until(() => pad.Log.Any(s => s.Contains("reason=paused")));
        s_paused = false;
        output.Dispose();
        Until(() => output.Stopped);
        var cue = pad.Log.Where(s => s.Contains(" cue=")).ToArray();
        foreach (var line in cue) Console.WriteLine("DS2 log " + line);
        sc.True(cue.Any(s => s.Contains("cue=hit outcome=dropped reason=not-focused count=1000 ")) &&
            cue.Any(s => s.Contains("cue=damage outcome=dropped reason=not-focused")) &&
            cue.Any(s => s.Contains("cue=stock outcome=dropped reason=other-pad-selected")) &&
            cue.Any(s => s.Contains("reason=paused")) && cue.Any(s => s.Contains("reason=rc=0")) && cue.Any(s => s.Contains("reason=back-off")) &&
            cue.Length < 15, "6: bounded per-source evidence accounts for 1,000 repeated drops and individual reasons");
        Console.WriteLine($"DS2 6 repeatedHits=1000 eventLines={cue.Length}");
    }

    private static void Costs(Sc sc, ProxyWorld world)
    {
        var pad = new Pad();
        using var output = pad.Output();
        var feedback = world.Feedback(output);
        world.Equip(feedback);
        var stock = Hook<Hook_GamePad.hook_rumble>("FilterStockRumble");
        const int n = 4000;
        void Measure(string path, Action action)
        {
            for (int i = 0; i < 500; i++) action();
            var ticks = new long[n];
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < ticks.Length; i++)
            {
                long start = Stopwatch.GetTimestamp();
                action();
                ticks[i] = Stopwatch.GetTimestamp() - start;
            }
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            Array.Sort(ticks);
            double us = 1e6 / Stopwatch.Frequency;
            Console.WriteLine($"DS2 cost {path} n={n} mean_us={ticks.Average()*us:F3} p50_us={ticks[n/2]*us:F3} p95_us={ticks[n*95/100]*us:F3} bytes_per_call={(double)bytes/n:F3}");
            if (path is "unchanged-frame" or "due-frame-two-skills" or "stock-handler-with-original" or
                "native-stock-handler-with-original" or "hit-producer")
                sc.Equal(0L, bytes, path + " allocates zero bytes");
        }
        Measure("timer-overhead", static () => { });
        NextPoll(feedback) = long.MaxValue;
        Measure("unchanged-frame", feedback.Frame);
        s_readyReads = 0;
        Measure("due-frame-two-skills", () => { NextPoll(feedback) = 0; feedback.Frame(); });
        sc.Equal(2 * (n + 500), s_readyReads, "each due frame sampled both equipped skills");
        Measure("stock-original-stand-in", () => StockOriginal(world.GamePad, .2, .15));
        Measure("stock-handler-with-original", () => stock(StockOriginal, world.GamePad, .2, .15));
        Drain(output);
        Measure("hit-producer", () => feedback.Dealt(world.Attack));
        Drain(output);
        long simulatedUs = 0, nextUs = 0;
        int frames = 0, polls = 0, events = 0;
        Measure("60Hz-frame-one-stock-per-second", () =>
        {
            simulatedUs += 16_667;
            bool due = simulatedUs >= nextUs;
            if (due) { nextUs = simulatedUs + 34_000; polls++; }
            NextPoll(feedback) = due ? 0 : long.MaxValue;
            if (frames++ % 60 == 0) { stock(StockOriginal, world.GamePad, .2, .15); events++; }
            feedback.Frame();
        });
        Console.WriteLine($"DS2 cost cadence framesWithWarmup={frames} duePolls={polls} stockCalls={events} skillReadsPerDue=2");
        var native = new Pad { Native = true };
        using var nativeOutput = native.Output();
        world.Feedback(nativeOutput);
        Measure("native-stock-handler-with-original", () => stock(StockOriginal, world.GamePad, .2, .15));
    }

    internal sealed class ProxyWorld : IDisposable
    {
        private readonly Harmony _mock = new("TwinCells.Tests.Live2.GameFields");
        internal readonly GamePad GamePad = Proxy<GamePad>();
        internal readonly dc.sdl.GameController ControllerDevice = Proxy<dc.sdl.GameController>();
        internal readonly Hero Hero = Proxy<Hero>();
        internal readonly AttackData Attack = Proxy<AttackData>();
        private readonly Level _level = Proxy<Level>();
        private readonly HeroActiveSkillsManager _manager = Proxy<HeroActiveSkillsManager>();
        private readonly Hero _oldHero = ModEntry.me;
        private readonly NetNode? _oldNet = ModEntry._net;
        private readonly FieldInfo _active = AccessTools.Field(typeof(DualSenseHooks), "s_feedback");
        private readonly object? _oldFeedback;

        internal ProxyWorld()
        {
            MobLife = -1;
            _oldFeedback = _active.GetValue(null);
            ModEntry.me = Hero;
            Patch(AccessTools.PropertyGetter(typeof(HaxeProxy.Runtime.HaxeProxyBase), "HashlinkPointer"), nameof(Default), typeof(nint));
            Return(typeof(Boot), "Class", Proxy<dc._Boot>()); Return(typeof(dc._Boot), "ME", Proxy<Boot>());
            Return(typeof(Boot), "controller", Proxy<Controller>()); Return(typeof(Controller), "gc", GamePad);
            var bindings = AccessTools.Method(typeof(Controller), "get_bindings");
            Patch(bindings, nameof(Default), bindings.ReturnType);
            Return(typeof(dc.Options), "Class", Proxy<dc._Options>());
            var actions = AccessTools.PropertyGetter(typeof(dc._Options), "inGameAction");
            Patch(actions, nameof(Default), actions.ReturnType);
            Return(typeof(GamePad), "device", Proxy<dc.hxd.Pad>());
            Return(typeof(dc.hxd.Pad), "d", ControllerDevice);
            s_padIndex = 1;
            Bool(typeof(dc.hxd.Pad), "connected", true); Patch(AccessTools.PropertyGetter(typeof(dc.hxd.Pad), "index"), nameof(PadIndex));
            Return(typeof(Game), "Class", Proxy<dc.pr._Game>()); Return(typeof(dc.pr._Game), "ME", Proxy<Game>());
            s_mainLevel = s_heroLevel = _level;
            Patch(AccessTools.PropertyGetter(typeof(Game), "curLevel"), nameof(MainLevel));
            Patch(AccessTools.PropertyGetter(typeof(Hero), "_level"), nameof(HeroLevel));
            Return(typeof(Game), "hero", Hero);
            Bool(typeof(Game), "destroyed", false);
            Patch(AccessTools.PropertyGetter(typeof(Level), "viewport"), nameof(SoundViewportForWorld));
            Return(typeof(Level), "map", Proxy<dc.level.LevelMap>());
            s_gone=null;
            Patch(AccessTools.PropertyGetter(typeof(Hero),"destroyed"),nameof(Gone));
            Patch(AccessTools.PropertyGetter(typeof(Game), "paused"), nameof(Paused));
            Patch(AccessTools.PropertyGetter(typeof(Game), "wasModalPause"), nameof(ModalHistory));
            Return<GameCinematic?>(typeof(Game), "curCine", null); Return<dc.ui.HUD?>(typeof(Game), "hud", null);
            Return<dc.String?>(typeof(Controller), "exclusiveId", null);
            Return(typeof(dc.ui.Options), "Class", Proxy<dc.ui._Options>()); Return<dc.ui.Options?>(typeof(dc.ui._Options), "ME", null);
            Return(typeof(Boot), "engine", Proxy<dc.h3d.Engine>()); Return(typeof(dc.h3d.Engine), "window", Proxy<dc.hxd.Window>());
            Return(typeof(dc.hxd.Window), "window", Proxy<dc.sdl.Window>()); Return(typeof(dc.sdl.Window), "win", (nint)1);
            Return(typeof(Main), "Class", Proxy<dc._Main>()); Return(typeof(dc._Main), "ME", Proxy<Main>());
            Return(typeof(Main), "options", Proxy<dc.Options>()); Patch(AccessTools.PropertyGetter(typeof(dc.Options), "gamepadRumble"), nameof(Option));
            Patch(AccessTools.PropertyGetter(typeof(Hero), "life"), nameof(Health));
            Patch(AccessTools.PropertyGetter(typeof(Hero), "maxLife"), nameof(Maximum));
            s_weapon = Proxy<Weapon>(); s_weaponOwner = Hero;
            Patch(AccessTools.PropertyGetter(typeof(AttackData), "sourceWeapon"), nameof(SourceWeapon));
            Patch(AccessTools.PropertyGetter(typeof(Weapon), "owner"), nameof(WeaponOwner));
            Return<dc.Entity>(typeof(AttackData), "source", Hero);
            Return(typeof(AttackData), "inflictedDmg", 1); Return<HitResult?>(typeof(AttackData), "hitResult", null);
            foreach (var m in new[] { AccessTools.PropertyGetter(typeof(Weapon), "itemInf"), AccessTools.PropertyGetter(typeof(Weapon), "item"),
                AccessTools.Method(typeof(Weapon), "get_curSkillInf") })
                Patch(m, nameof(Default), m.ReturnType);
            Return(typeof(Hero), "activeSkillsManager", _manager);
            Patch(AccessTools.PropertyGetter(typeof(HeroActiveSkillsManager), "skillControlLocks"), nameof(Default), typeof(dc.haxe.ds.IntMap));
            Patch(AccessTools.Method(typeof(OldSkill), "isReady"), nameof(Ready));
            s_life = 100;
            s_paused = s_modalHistory = false;
        }

        internal DualSenseFeedback Feedback(DualSenseOutput output)
        {
            var f = new DualSenseFeedback();
            Set(f, "_output", output); Set(f, "_selected", 1u); Set(f, "_gamePadId", 1u); Set(f, "_stockPadId", 1u);
            Set(f, "_gamePad", GamePad); Set(f, "_stockPad", GamePad); Set(f, "_windowPointer", (nint)1);
            Set(f, "_hero", Hero); Set(f, "_level", _level); Set(f, "_status", output.Status); Set(f, "_motorEnabled", true);
            Set(f, "_hookFeatures", (PadFeedback)3); Set(f, "_hookStep", DualSenseHooks.NativeFeedbackSteps);
            NextPoll(f) = long.MaxValue;
            _active.SetValue(null, f);
            return f;
        }

        internal DualSenseFeedback ColdFeedback(DualSenseOutput output)
        {
            var feedback = new DualSenseFeedback();
            Set(feedback, "_output", output);
            _active.SetValue(null, feedback);
            return feedback;
        }

        internal void LoadLevel() => s_mainLevel = s_heroLevel = _level;
        internal void ExposeConnectedGamepad()
        {
            Return(typeof(Controller), "activeGamepads", Proxy<dc.hl.types.ArrayObj>());
            s_items = null;
            Patch(AccessTools.PropertyGetter(typeof(dc.hl.types.ArrayObj),"length"),nameof(ArrayCount));
            Slot<object>.Value = GamePad;
            Patch(AccessTools.Method(typeof(dc.hl.types.ArrayObj), "getDyn"), nameof(Read), typeof(object));
        }
        internal void Options(bool open) => Slot<dc.ui.Options?>.Value = open ? Proxy<dc.ui.Options>() : null;
        private static dc.hl.types.ArrayObj? s_items;
        private static int s_itemCount;
        internal void InventoryCount(dc.hl.types.ArrayObj items,int count) { s_items=items;s_itemCount=count; }
        private static bool ArrayCount(dc.hl.types.ArrayObj __instance,ref int __result)
        {
            __result=ReferenceEquals(__instance,s_items)?s_itemCount:1;
            return false;
        }
        internal void SetHero(Hero? value) => Slot<Hero>.Value=value!;
        internal void Cinematic(GameCinematic? value) => Slot<GameCinematic?>.Value = value;
        internal void Transition(bool active) => Slot<GameCinematic?>.Value = active ? Proxy<dc.cine.LevelTransition>() : null;

        internal void Equip(DualSenseFeedback f)
        {
            var cache = (TriggerBindingCache)AccessTools.Field(typeof(DualSenseFeedback), "_bindings").GetValue(f)!;
            cache.Refresh([new PadBinding(1, 6, -1, -1), new PadBinding(2, 7, -1, -1)]);
            Set(f, "_manager", _manager); Set(f, "_loadoutDirty", false);
            foreach (var (field, action) in new[] { ("_left", 1), ("_right", 2) })
            {
                var member = AccessTools.Field(typeof(DualSenseFeedback), field);
                member.SetValue(f, Activator.CreateInstance(member.FieldType, action, action, Proxy<OldSkill>(), Proxy<InventItem>(), false, false));
            }
        }

        private static class Slot<T> { internal static T Value = default!; }
        private static bool Read<T>(ref T __result) { __result = Slot<T>.Value; return false; }
        internal void UseStoredAddresses(bool enabled)
        {
            var getter = AccessTools.PropertyGetter(typeof(HaxeProxy.Runtime.HaxeProxyBase), "HashlinkPointer");
            if (enabled) _mock.Unpatch(getter, HarmonyPatchType.Prefix, _mock.Id);
            else Patch(getter, nameof(Default), typeof(nint));
        }

        private static bool Default<T>(ref T __result) { __result = default!; return false; }
        private static bool Yes(ref bool __result) { __result = true; return false; }
        private static bool No(ref bool __result) { __result = false; return false; }
        internal static int MobLife = -1;
        internal static void Result(HitResult? result,int damage)
        {
            Slot<HitResult?>.Value=result;
            Slot<int>.Value=damage;
        }
        private static bool Health(dc.Entity __instance,ref int __result)
        { __result = MobLife>=0 && __instance is dc.en.Mob ? MobLife : s_life; return false; }
        private static bool SoundViewportForWorld(ref dc.Viewport __result) => SoundViewport(ref __result);
        private static bool Maximum(ref int __result) { __result = 100; return false; }
        private static bool Option(ref bool __result) { __result = s_option; return false; }
        internal static Entity? s_gone;
        private static bool Gone(Entity __instance,ref bool __result)
        {
            __result=ReferenceEquals(__instance,s_gone);
            return false;
        }
        private static bool Paused(ref bool __result) { __result = s_paused; return false; }
        private static bool ModalHistory(ref bool __result) { __result = s_modalHistory; return false; }
        private static bool PadIndex(ref int __result) { __result = s_padIndex; return false; }
        private static bool MainLevel(ref Level? __result) { __result = s_mainLevel; return false; }
        private static bool HeroLevel(ref Level? __result) { __result = s_heroLevel; return false; }
        private static bool SourceWeapon(ref Weapon? __result) { __result = s_weapon; return false; }
        private static bool WeaponOwner(ref Hero? __result) { __result = s_weaponOwner; return false; }
        private static bool Ready(ref bool __result) { s_readyReads++; __result = !s_cooling; return false; }
        private void Return<T>(Type type, string property, T value)
        {
            Slot<T>.Value = value;
            Patch(AccessTools.PropertyGetter(type, property), nameof(Read), typeof(T));
        }
        private void Bool(Type type, string property, bool value) =>
            Patch(AccessTools.PropertyGetter(type, property), value ? nameof(Yes) : nameof(No));
        private void Patch(MethodInfo method, string prefix, Type? argument = null)
        {
            method = AccessTools.DeclaredMethod(method.DeclaringType, method.Name, method.GetParameters().Select(p => p.ParameterType).ToArray());
            var replacement = AccessTools.DeclaredMethod(typeof(ProxyWorld), prefix);
            _mock.Patch(method, prefix: new HarmonyMethod(argument == null ? replacement : replacement.MakeGenericMethod(argument)));
        }
        public void Dispose()
        {
            _active.SetValue(null, _oldFeedback);
            ModEntry.me = _oldHero;
            ModEntry._net = _oldNet;
            _mock.UnpatchSelf();
        }
    }
}
