// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using dc;
using dc.en;
using dc.libs.heaps;
using dc.sdl;
using dc.tool;
using dc.tool.skill;
using dc.tool.weap;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;

namespace TwinCells.Tests.Parts.G10;

// Live fix 6: the five review-live5 orders. Boot discovers the selected gamepad, the feedback frame performs the
// production late installation one step per frame, and every game callback enters through its installed handler.
// Only the native event accessors, the SDL transport, the clock and the game's field getters are stand-ins.
internal static partial class DualSenseLiveCases
{
    internal static void Live6(Sc sc)
    {
        sc.Install(18, 27);
        using var connection = new CancellationTokenSource();
        using (var rig = new InstalledPad(native: false))
        {
            rig.CompleteInstall();
            foreach (var role in new[] { NetRole.None, NetRole.Host, NetRole.Client })
            {
                rig.Role(role, connection);
                Live6Bow(sc, rig, role);
                Live6DiagnosticBeforeContact(sc, rig, role);
                Live6DisabledPreview(sc, rig, role);
            }
        }
        using (var rig = new InstalledPad(native: true))
        {
            rig.CompleteInstall();
            foreach (var role in new[] { NetRole.None, NetRole.Host, NetRole.Client })
            {
                rig.Role(role, connection);
                Live6RefusedReplacement(sc, rig, role);
            }
        }
        // The required order: the level is loaded first and installation finishes in solo.
        foreach (bool accepted in new[] { true, false })
            Live6FirstClaim(sc, accepted);
    }

    private sealed class InstalledPad : IDisposable
    {
        internal const uint Id = 3;
        internal readonly ProxyWorld World = new();
        internal readonly Pad Pad;
        internal readonly DualSenseOutput Output;
        internal readonly DualSenseFeedback Feedback;
        internal readonly ConcurrentQueue<(long At, MotorPulse Pulse)> Wire = new();
        private readonly Harmony _captures = new("TwinCells.Tests.G10.Live6");
        private readonly Hook_GameController.orig_rumble _driver;
        private int _enabled;
        internal int Originals, Leaves, Mobs;
        internal bool Accept = true, Returned;

        internal InstalledPad(bool native, MotionSettings? settings = null, Func<string, IMotionSink?>? openAudio = null, bool bluetooth = false)
        {
            _driver = (_, _, _) => { Leaves++; return Accept; };
            s_padIndex = (int)Id;
            World.LoadLevel();
            s_mainLevel = null;
            ModEntry.me = null!;
            ModEntry._net = null;
            World.ExposeConnectedGamepad();
            Pad = new Pad { Native = native, UsbPath = openAudio == null ? null : "memory:physical-usb", Bluetooth = bluetooth };
            Pad.OnMotor = pulse => Wire.Enqueue((Volatile.Read(ref Pad.Now), pulse));
            Output = new DualSenseOutput(4, true, false, Pad.Log.Enqueue, _ => Volatile.Read(ref Pad.Focus), () => Pad,
                enableFrame: on => Volatile.Write(ref _enabled, on ? 1 : 0), clock: () => Volatile.Read(ref Pad.Now),
                settings: settings, openAudio: openAudio);
            CaptureOwnerHooks(_captures);
            DualSenseHooks.Install();
            Feedback = (DualSenseFeedback)AccessTools.Field(typeof(DualSenseHooks), "s_feedback").GetValue(null)!;
            Set(Feedback, "_output", Output);
            int boots = 0;
            Handler<Hook_Boot.hook_init>()(_ => boots++, Boot.Class.ME);
            if (boots != 1 || !SpinWait.SpinUntil(() => Volatile.Read(ref _enabled) != 0, 7000))
                throw new TimeoutException("boot discovery");
        }

        // Solo, or an active Steam session as host (local co-op hero) or client (co-op hero cache from the peer).
        internal void Role(NetRole role, CancellationTokenSource connection)
        {
            if (role == NetRole.None)
            {
                ModEntry._net = null;
                ModEntry.me = null!;
                return;
            }
            var net = Proxy<NetNode>();
            AccessTools.Field(typeof(NetNode), "_role").SetValue(net, role);
            AccessTools.Field(typeof(NetNode), "_useSteamTransport").SetValue(net, true);
            AccessTools.Field(typeof(NetNode), "_cts").SetValue(net, connection);
            ModEntry._net = net;
            ModEntry.me = role == NetRole.Client ? Proxy<Hero>() : World.Hero;
        }

        internal T Handler<T>() where T : Delegate => (T)OwnerHandlers[typeof(T)];
        internal bool Subscribed<T>() where T : Delegate => OwnerHandlers.ContainsKey(typeof(T));

        // One installation step per game frame, as the feedback frame performs it.
        internal void FrameUntil(Func<bool> done, string phase)
        {
            if (!SpinWait.SpinUntil(() => { DualSenseHooks.Frame(.016); return done(); }, 15000))
                throw new TimeoutException(phase);
        }

        internal void CompleteInstall()
        {
            FrameUntil(() => Subscribed<Hook_OldSkill.hook_interrupt>() && Output.Selected(Id) &&
                (DualSenseOutput.FeaturesOf(Output.Status) & PadFeedback.Motors) != 0, "late installation");
            Poll();
            Barrier();
        }

        internal void Poll()
        {
            Feedback.PollSoon();
            DualSenseHooks.Frame(.016);
        }

        // Back in gameplay: the worker acknowledged the selection and the producer observed its status.
        internal void Settle()
        {
            FrameUntil(() => Output.Selected(Id) && (DualSenseOutput.FeaturesOf(Output.Status) & PadFeedback.Motors) != 0, "gameplay selection");
            Poll();
            Barrier();
        }

        // Re-claiming the selected stock id acknowledges every earlier command without touching the pad.
        internal void Barrier()
        {
            Output.ClaimStock(Id);
            if (!SpinWait.SpinUntil(() => Output.StockClaimed, 7000)) throw new TimeoutException("worker FIFO barrier");
        }

        internal void At(long ms) => Interlocked.Exchange(ref Pad.Now, ms);

        // A fresh start time with every earlier motor stopped and the trace cleared.
        internal long Quiet(long ahead = 2000)
        {
            long t = Volatile.Read(ref Pad.Now) + ahead;
            At(t);
            Barrier();
            Wire.Clear();
            return t;
        }

        internal void StockOriginal(GamePad receiver, double strength, double seconds)
        {
            Originals++;
            var leaf = OwnerHandlers.GetValueOrDefault(typeof(Hook_GameController.hook_rumble)) as Hook_GameController.hook_rumble;
            int ms = (int)(seconds * 1000);
            Returned = leaf == null ? _driver(receiver.device.d, strength, ms) : leaf(_driver, receiver.device.d, strength, ms);
        }

        internal void Stock(double strength, double seconds) =>
            Handler<Hook_GamePad.hook_rumble>()(StockOriginal, World.GamePad, strength, seconds);

        internal void HitMob(bool foreign = false)
        {
            if (foreign) s_weaponOwner = Proxy<Hero>();
            try { Handler<Hook_Mob.hook_beforeTryToPreventDeath>()((_, _, _) => Mobs++, null, World.Attack, 1); }
            finally { s_weaponOwner = World.Hero; }
        }

        internal string Trace(long origin) =>
            string.Join(",", Wire.Select(w => $"{w.At-origin}:{w.Pulse.Low}/{w.Pulse.High}/{w.Pulse.DurationMs}"));

        public void Dispose()
        {
            try
            {
                Pad.OnStiff = Pad.OnNeutral = Pad.OnStart = null;
                DualSenseHooks.Uninstall();
                ModuleHost.ReleaseLateHooks(ModuleId.Pad, native: true);
                ModuleHost.ReleaseLateHooks(ModuleId.Pad, native: false);
                _captures.UnpatchSelf();
                OwnerHandlers.Clear();
                Output.Dispose();
            }
            finally
            {
                World.Dispose();
                s_padIndex = 1;
                s_option = true;
                s_paused = false;
                s_life = 100;
            }
        }
    }

    private static void Live6Wait(ManualResetEventSlim signal, string phase)
    {
        if (!signal.Wait(10000)) throw new TimeoutException(phase);
    }

    private static WeaponSkill? s_live6Skill;
    private static bool Live6CurrentSkill(ref WeaponSkill __result) { __result = s_live6Skill!; return false; }
    private static bool Live6QuarterLeft(ref double __result) { __result = 30; return false; }
    private static bool Live6ChargeMax(ref double __result) { __result = 20; return false; }
    private static bool Live6ChargeMul(ref double __result) { __result = 2; return false; }
    private static bool Live6NotCharging(ref bool __result) { __result = false; return false; }

    // Review-live5 blocker 1. A quarter bow draw ranks below combat: the health loss at +10 ms replaces it in place
    // and keeps its full HP-scaled duration, also when the damage original interrupts the charging skill.
    private static void Live6Bow(Sc sc, InstalledPad rig, NetRole role)
    {
        var getters = new Harmony("TwinCells.Tests.G10.Live6.Bow");
        try
        {
            s_live6Skill = Proxy<WeaponSkill>();
            getters.Patch(AccessTools.Method(typeof(Weapon), "get_curSkill"),
                prefix: new HarmonyMethod(typeof(DualSenseLiveCases), nameof(Live6CurrentSkill)));
            foreach (var (property, prefix) in new[] { ("chargeF", nameof(Live6QuarterLeft)), ("chargeMaxF", nameof(Live6ChargeMax)),
                ("chargeMul", nameof(Live6ChargeMul)) })
            {
                var getter = AccessTools.PropertyGetter(typeof(WeaponSkill), property);
                getters.Patch(AccessTools.DeclaredMethod(getter.DeclaringType, getter.Name),
                    prefix: new HarmonyMethod(typeof(DualSenseLiveCases), prefix));
            }
            getters.Patch(AccessTools.DeclaredMethod(typeof(OldSkill), "isCharging"),
                prefix: new HarmonyMethod(typeof(DualSenseLiveCases), nameof(Live6NotCharging)));

            var bow = Proxy<BaseBow>();
            // The item classification is the only seeded state; production caches the same entry per weapon.
            var cache = (IDictionary)AccessTools.Field(typeof(DualSenseFeedback), "_weaponFeedback").GetValue(rig.Feedback)!;
            var entry = cache.GetType().GetGenericArguments()[1];
            cache[bow] = Activator.CreateInstance(entry, HitWeight.Ordinary,
                Enum.Parse(AccessTools.Inner(typeof(DualSenseFeedback), "BowKind"), "Bow"));
            var charge = rig.Handler<Hook_BaseBow.hook_onBowChargeStart>();
            var execute = rig.Handler<Hook_BaseBow.hook_onExecute>();
            var interrupt = rig.Handler<Hook_OldSkill.hook_interrupt>();
            var damage = rig.Handler<Hook_Hero.hook_applyAttackResult>();
            var hurtFeedback = rig.Handler<Hook_Hero.hook_damageFeedback>();
            var hurt = MotorPulse.Hurt(5, 100);
            foreach (var mode in new[] { "idle", "drawing", "interrupt-in-original" })
            {
                // The policy times its own combat window in real milliseconds. Draw after the previous hit ended.
                Thread.Sleep(80);
                long t = rig.Quiet();
                int charges = 0, interrupts = 0, originals = rig.Originals;
                if (mode != "idle")
                {
                    charge(_ => charges++, bow);
                    rig.Poll();
                    rig.Barrier();
                }
                rig.At(t + 10);
                s_life = 100;
                damage((h, a) =>
                {
                    s_life -= 5;
                    if (mode == "interrupt-in-original") interrupt(_ => interrupts++, s_live6Skill!);
                    hurtFeedback((_, _, _) => rig.Stock(.2, .15), h, a, .05);
                }, rig.World.Hero, rig.World.Attack);
                rig.Barrier();
                rig.At(t + 60); rig.Barrier();
                rig.At(t + 62); rig.Barrier();
                var writes = rig.Wire.ToArray();
                string trace = rig.Trace(t);
                // Release without a shot, through the installed execute handler, before the next mode.
                execute(_ => false, bow);
                var expected = new List<(long, MotorPulse)>();
                if (mode != "idle") expected.Add((t, MotorPulse.Draw(.25)));
                expected.Add((t + 10, hurt));
                expected.Add((t + 62, default));
                Console.WriteLine($"DS6 bow role={role} mode={mode} charges={charges} interrupts={interrupts} stockOriginals={rig.Originals-originals} hurt={hurt.Low}/{hurt.High}/{hurt.DurationMs} writes={trace}");
                sc.True(charges == (mode == "idle" ? 0 : 1) && interrupts == (mode == "interrupt-in-original" ? 1 : 0) &&
                    rig.Originals - originals == 1 && writes.SequenceEqual(expected),
                    "health loss replaces a quarter draw at contact for its full duration " + mode + " " + role);
            }
        }
        finally { getters.UnpatchSelf(); s_live6Skill = null; }
    }

    // Review-live5 blocker 3. A diagnostic, a trigger-only write or an already expired contact queued between the
    // stalled worker and the live contact cannot insert a motor zero: every order gives the boss amplitude to +1000,
    // the live contact for its last 31 ms, then one zero.
    private static void Live6DiagnosticBeforeContact(Sc sc, InstalledPad rig, NetRole role)
    {
        var results = new List<string>();
        foreach (var order in new[] { "contact-only", "foreign-before", "foreign-after", "two-foreign-before", "trigger-before",
            "expired-contact-before" })
        {
            rig.Output.Publish(rig.Output.Status, new(TriggerSides.Both, TriggerSides.None), null, false);
            long t = rig.Quiet();
            rig.Stock(.30, 1);
            rig.Barrier();
            using var inHid = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            rig.Pad.OnStiff = () => { inHid.Set(); Live6Wait(resume, "trigger write held to the boss deadline"); };
            try
            {
                long held = order == "expired-contact-before" ? 955 : 995;
                rig.At(t + held);
                rig.Output.Publish(rig.Output.Status, new(TriggerSides.Left, TriggerSides.Left), null, false);
                Live6Wait(inHid, "trigger write at +" + held);
                // A contact at +960 whose 32 ms have passed when the held worker resumes at +1000.
                if (order == "expired-contact-before") { rig.At(t + 960); rig.HitMob(); }
                if (order is "foreign-before" or "two-foreign-before") { rig.At(t + 997); rig.HitMob(foreign: true); }
                if (order == "two-foreign-before") rig.HitMob(foreign: true);
                // A feedback frame's trigger-only change, queued behind the held write.
                if (order == "trigger-before")
                {
                    rig.At(t + 998);
                    rig.Output.Publish(rig.Output.Status, new(TriggerSides.Right, TriggerSides.None), null, false, "feedback");
                }
                rig.At(t + 999);
                rig.HitMob();
                if (order == "foreign-after") rig.HitMob(foreign: true);
                rig.At(t + 1000);
                resume.Set();
                rig.Barrier();
                rig.At(t + 1031);
                rig.Barrier();
            }
            finally { resume.Set(); rig.Pad.OnStiff = null; }
            string trace = rig.Trace(t);
            results.Add(trace);
            Console.WriteLine($"DS6 boss-tail role={role} order={order} writes={trace}");
            sc.True(rig.Wire.SequenceEqual(new[] { (t, new MotorPulse(19660, 19660, 1000)),
                (t + 1000, Hit with { DurationMs = 31 }), (t + 1031, default(MotorPulse)) }),
                "single zero at the contact deadline with queue order " + order + " " + role);
        }
        sc.Equal(1, results.Distinct().Count(), "every diagnostic order issues the same three writes " + role);
    }

    // Review-live5 blocker 2. From equipped gameplay, Options releases the stiff trigger. While that neutral
    // write holds the worker, the installed menu action enables vibration (one preview) and later disables it.
    private static void Live6DisabledPreview(Sc sc, InstalledPad rig, NetRole role)
    {
        var validate = rig.Handler<dc.ui.Hook_OptionsBase.hook_onValidate>();
        void Toggle()
        {
            // Pinned onValidate -> selected widget -> flip gamepadRumble -> GamePad.rumble(1, .1) only when enabled.
            void Widget(dc.ui.OptionsBase _) { s_option = !s_option; if (s_option) rig.Stock(1, .1); }
            validate(Widget, dc.ui.Options.Class.ME);
        }
        foreach (var variant in new[] { "disable", "disable-then-enable" })
        {
            rig.Settle();
            rig.Output.Publish(rig.Output.Status, new(TriggerSides.Both, TriggerSides.None), null, false);
            rig.Barrier();
            rig.World.Equip(rig.Feedback);
            rig.Poll(); rig.Barrier();
            if (!rig.Pad.Resisted) throw new InvalidOperationException("equipped trigger was not stiff");
            using var inNeutral = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            long t = rig.Quiet(1000);
            rig.Pad.OnNeutral = () => { inNeutral.Set(); Live6Wait(resume, "menu neutral released"); };
            try
            {
                rig.World.Options(true);
                // The co-op menu does not pause the game.
                s_paused = role == NetRole.None;
                s_option = false;
                int originals = rig.Originals;
                Toggle();
                Live6Wait(inNeutral, "opening the menu released the trigger");
                rig.At(t + 40);
                Toggle();
                rig.Poll();
                if (variant == "disable-then-enable") { rig.At(t + 44); Toggle(); }
                rig.At(t + 48);
                resume.Set();
                rig.Barrier();
                var starts = rig.Wire.Where(w => !w.Pulse.IsSilent).ToArray();
                string trace = rig.Trace(t);
                bool expected = variant == "disable" ? starts.Length == 0 && !s_option && rig.Originals - originals == 1
                    : starts.Length == 1 && starts[0].At == t + 48 && starts[0].Pulse == new MotorPulse(65535, 65535, 96) &&
                      s_option && rig.Originals - originals == 2;
                Console.WriteLine($"DS6 preview role={role} variant={variant} enabledNow={s_option} stockOriginals={rig.Originals-originals} starts={starts.Length} writes={trace}");
                sc.True(expected, "a disable retires the queued preview before any positive write " + variant + " " + role);
                rig.At(t + 400); rig.Barrier();
                int before = rig.Wire.Count(w => !w.Pulse.IsSilent);
                if (!s_option) Toggle();
                else { Toggle(); Toggle(); }
                rig.Barrier();
                int fresh = rig.Wire.Count(w => !w.Pulse.IsSilent) - before;
                Console.WriteLine($"DS6 preview-fresh role={role} variant={variant} enabled={s_option} starts={fresh}");
                sc.True(s_option && fresh == 1, "next genuine enable plays one new preview " + variant + " " + role);
            }
            finally
            {
                resume.Set();
                rig.Pad.OnNeutral = null;
                rig.World.Options(false);
                s_option = true;
                s_paused = false;
            }
            rig.Poll();
            rig.Quiet();
        }
    }

    // Review-live5 blocker 4. A one-second native boss cue, a contact deferred to its deadline, then a second stock
    // call. A refusal reported by the selected controller leaves the contact's 12 ms tail, also when the refused
    // original is still running at that deadline. An accepted replacement owns its new interval.
    private static void Live6RefusedReplacement(Sc sc, InstalledPad rig, NetRole role)
    {
        foreach (var replacement in new[] { "none", "refused", "refused-at-deadline", "accepted" })
        {
            long t = rig.Quiet(3000);
            int originals = rig.Originals, leaves = rig.Leaves;
            rig.Accept = true;
            rig.Stock(.30, 1);
            rig.Barrier();
            bool reserved = rig.Returned && rig.Output.StockRumbling(t + 1);
            rig.At(t + 980);
            rig.HitMob();
            rig.Barrier();
            rig.At(t + 990);
            if (replacement != "none")
            {
                rig.Accept = replacement == "accepted";
                if (replacement == "refused-at-deadline")
                {
                    // The refused original is still inside the game when the deferred contact falls due.
                    Hook_GamePad.orig_rumble held = (pad, strength, seconds) =>
                    {
                        rig.At(t + 1000);
                        rig.Barrier();
                        rig.StockOriginal(pad, strength, seconds);
                    };
                    rig.Handler<Hook_GamePad.hook_rumble>()(held, rig.World.GamePad, 1, .1);
                }
                else rig.Stock(1, .1);
                rig.Barrier();
            }
            bool previousHeld = rig.Output.StockRumbling(t + 999);
            rig.At(t + 1000); rig.Barrier();
            rig.At(t + 1012); rig.Barrier();
            var tail = rig.Wire.ToArray();
            bool ownsAfter = rig.Output.StockRumbling(t + 1012);
            int calls = replacement == "none" ? 1 : 2;
            Console.WriteLine($"DS6 native-tail role={role} replacement={replacement} reserved={reserved} lastReturn={rig.Returned} heldAt999={previousHeld} ownsAt1012={ownsAfter} originals={rig.Originals-originals} leaves={rig.Leaves-leaves} writes={rig.Trace(t)}");
            sc.True(reserved && previousHeld && rig.Originals - originals == calls && rig.Leaves - leaves == calls,
                "each original forwarded once and the boss keeps its interval " + replacement + " " + role);
            if (replacement == "accepted")
                sc.True(rig.Returned && ownsAfter && tail.Length == 0, "accepted replacement owns its interval " + role);
            else
                sc.True(!ownsAfter && tail.SequenceEqual(new[] { (t + 1000, Hit with { DurationMs = 12 }), (t + 1012, default(MotorPulse)) }),
                    "contact tail survives a reported refusal " + replacement + " " + role);
        }
    }

    // Review-live5 blocker 5. The stock call arrives in the first frame in which the wrapper is subscribed. The
    // selected controller's return is already observed: an accepted one-second cue is reserved and a contact at
    // +400 ms restarts the native effect; a refused cue reserves nothing and the contact uses the gamepad motors.
    private static void Live6FirstClaim(Sc sc, bool accepted)
    {
        using var rig = new InstalledPad(native: true);
        rig.FrameUntil(() => rig.Subscribed<Hook_GamePad.hook_rumble>(), "stock wrapper subscription");
        if (!SpinWait.SpinUntil(() => rig.Output.StockClaimed, 7000)) throw new TimeoutException("native route claimed");
        bool observer = rig.Subscribed<Hook_GameController.hook_rumble>();
        long t = Volatile.Read(ref rig.Pad.Now);
        rig.Accept = accepted;
        rig.Stock(.30, 1);
        rig.Barrier();
        bool reserved = rig.Output.StockRumbling(t + 1);
        rig.At(t + 400);
        rig.CompleteInstall();
        int gamepad = rig.Pad.Attempts, native = rig.Pad.NativeStarts;
        rig.HitMob();
        rig.Barrier();
        int custom = rig.Pad.Attempts - gamepad, remainder = rig.Pad.NativeStarts - native;
        Console.WriteLine($"DS6 first-claim accepted={accepted} observerAtStock={observer} returned={rig.Returned} originals={rig.Originals} leaves={rig.Leaves} reserved={reserved} contactGamepad={custom} contactNative={remainder}");
        sc.True(observer && rig.Returned == accepted && rig.Originals == 1 && rig.Leaves == 1 && rig.Mobs == 1,
            "first claimed stock call reports the controller return " + accepted);
        sc.True(accepted ? reserved && custom == 0 && remainder == 1 : !reserved && custom == 1 && remainder == 0,
            "first claimed native cue keeps its outcome across late installation " + accepted);
    }
}
