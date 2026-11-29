// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.LastStep (M1 batch B5a; migration design 4.1 row B5 "G9 LastStep suite checks the breadcrumb order
// enter/exit of parts 1, 2, 14 and that the stall fires once only with COOP_PROBE=1"; 2.2 rows 1, 2, 14; D-M1-10). It runs
// the real part code and HookHub's breadcrumb patches inside the built TwinCells.dll on the actual legacy DeadBase bodies,
// with the native leaves of the Alpha2 fixtures (CorpseRotationChecks, DeadCameraChecks: only their private Leaves, Reset,
// Pin and Original are used, by reflection), and reads LastStep.Current at fixed places: a sampling prefix (Priority.First)
// on a leaf the body reaches, and after the call. Each mode is its own child process (G9), so the two fixtures never meet.
//   corpse        part 1 installed: in the legacy pin body (Entity.setPosPixel) the last mark is p1.pin.target (open,
//                 seq 1); at the rotation read of AfterPin p1.after.capture (open, seq 3); at its posChanged write
//                 p1.after.write (open, seq 4); after the call p1.after.exit (closed, seq 5)
//   camera        part 2 installed: at the legacy selector (ModEntry.ResolvePreferredCameraTarget) p2.select.resolve (open,
//                 seq 3); at the native Viewport.track of the legacy body p2.select.exit (closed, seq 4); after the call
//                 p2.ensure.exit (closed, seq 5), so ensure.enter and select.enter were 1 and 2
//   revive        ReviveDamageBoundary.Invoke: in the predicate p14.hit.enter (open, seq 1), in the forwarder p14.hit.forward
//                 (open, seq 2), after it p14.hit.exit (closed, seq 3); a suppressed hit marks enter and exit only; a
//                 forwarder that throws keeps its exception object and still marks the exit (the finally)
//   stall-probe   COOP_PROBE=1 and TC_QA_STALL=p2.select.enter:1234 with part 2 installed: three calls sleep exactly once,
//                 1234 ms, at p2.select.enter (open), with one armed note, one stall line and one ended line
//   stall-noprobe TC_QA_STALL alone: the "ignored: COOP_PROBE is not 1" note, no sleep and no stall line in two calls
//   stall-revive  COOP_PROBE=1 and TC_QA_STALL=p14.hit.forward:77 (no module listed): two hits sleep once, at p14.hit.forward
// The stall's sleep is LastStep.StallSleep (the test seam), so no real sleep happens.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using TwinCells.Diagnostics;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class LastStepBound
    {
        private const BindingFlags I = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags S = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const string Samples = "Fixture.LastStep.Samples";
        private static readonly List<(string Leaf, Crumb Crumb)> s_samples = new List<(string, Crumb)>();

        private static void SamplePos() => s_samples.Add(("setPosPixel", LastStep.Current));
        private static void SampleRotation() => s_samples.Add(("get_rotation", LastStep.Current));
        private static void SamplePosChanged() => s_samples.Add(("set_posChanged", LastStep.Current));
        private static void SampleResolve() => s_samples.Add(("ResolvePreferredCameraTarget", LastStep.Current));
        private static void SampleTrack() => s_samples.Add(("track", LastStep.Current));

        private static MethodInfo Declared(MethodInfo m) =>
            m.DeclaringType!.GetMethod(m.Name, (m.IsStatic ? S : I) | BindingFlags.DeclaredOnly, null, m.GetParameters().Select(p => p.ParameterType).ToArray(), null)!;

        private static void Sample(Harmony h, MethodInfo target, string sampler) =>
            h.Patch(Declared(target), prefix: new HarmonyMethod(typeof(LastStepBound).GetMethod(sampler, S)) { priority = Priority.First });

        private static string Show(Crumb c) => c.IsEmpty ? "none" : c.Step + (c.IsExit ? " (closed)" : " (open)") + " seq=" + c.Seq;

        private static void Expect(BoundRun run, string name, Crumb c, string step, bool exit, long seq) =>
            run.Check(name, !c.IsEmpty && c.Step == step && c.IsExit == exit && c.Seq == seq, "got " + Show(c) + ", expected " + step + (exit ? " (closed)" : " (open)") + " seq=" + seq);

        private static Crumb Last(string leaf) => s_samples.Where(s => s.Leaf == leaf).Select(s => s.Crumb).LastOrDefault();

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            var h = new Harmony(Samples);
            s_samples.Clear();
            try
            {
                switch (mode)
                {
                    case "corpse": Corpse(run, h); break;
                    case "camera": Camera(run, h); break;
                    case "revive": Revive(run); break;
                    case "stall-probe": StallCamera(run, true); break;
                    case "stall-noprobe": StallCamera(run, false); break;
                    case "stall-revive": StallRevive(run); break;
                    default: throw new ArgumentException("unknown mode " + mode);
                }
            }
            finally
            {
                LastStep.StallSleep = Thread.Sleep;
                BoundKit.Unpatch(Samples);
                BoundKit.Unpatch("Fixture.CorpseRotation.NativeLeaves");
                BoundKit.Unpatch("Fixture.DeadCamera.NativeLeaves");
                foreach (var id in new[] { ModuleId.CorpseRotation, ModuleId.DeadCamera })
                    if (ModuleHost.StateOf(id) == ModuleState.Installed)
                        run.Check("rollback-" + id, HookHub.Rollback(id).Complete);
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }

        private static void Corpse(BoundRun run, Harmony h)
        {
            // the fixture's leaves and the samples first, then the install (Harmony compiles the patched target at install;
            // as in Alpha2's Run, the leaves must be in place before it)
            var f = typeof(CorpseRotationChecks);
            BoundKit.Call(f, "Leaves");
            BoundKit.Call(f, "Reset");
            Sample(h, typeof(dc.Entity).GetMethod("setPosPixel", I)!, nameof(SamplePos));
            Sample(h, typeof(dc.libs.heaps.slib.HSprite).GetProperty("rotation", I)!.GetMethod!, nameof(SampleRotation));
            Sample(h, typeof(dc.libs.heaps.slib.HSprite).GetProperty("posChanged", I)!.SetMethod!, nameof(SamplePosChanged));
            BoundKit.Install(run, new Dictionary<string, string>(), ModuleId.CorpseRotation);
            run.One("module-installed", "^CoopCorpseRotationFix \\S+ installed in \\d+ ms: harmony=1 transpilers=0 breadcrumbs=1 hooks=0 adopted=0$");
            LastStep.Reset();
            BoundKit.Call(f, "Pin");
            var first = s_samples.Where(s => s.Leaf == "setPosPixel").Select(s => s.Crumb).FirstOrDefault();
            Expect(run, "p1-pin-target-in-legacy-body", first, "p1.pin.target", false, 1);
            Expect(run, "p1-after-capture-at-rotation-read", Last("get_rotation"), "p1.after.capture", false, 3);
            Expect(run, "p1-after-write-at-posChanged", Last("set_posChanged"), "p1.after.write", false, 4);
            Expect(run, "p1-after-exit-closed", LastStep.Current, "p1.after.exit", true, 5);
            run.Check("p1-one-pin-one-write", s_samples.Count(s => s.Leaf == "setPosPixel") == 1 && s_samples.Count(s => s.Leaf == "set_posChanged") == 1,
                      string.Join(", ", s_samples.Select(s => s.Leaf)));
        }

        private static void Camera(BoundRun run, Harmony h)
        {
            var f = typeof(DeadCameraChecks);
            BoundKit.Call(f, "Leaves");
            BoundKit.Call(f, "Reset");
            Sample(h, typeof(DeadCellsMultiplayerMod.ModEntry).GetMethod("ResolvePreferredCameraTarget", S)!, nameof(SampleResolve));
            Sample(h, typeof(dc.Viewport).GetMethod("track", I, null, new[] { typeof(dc.Entity), typeof(bool?) }, null)!, nameof(SampleTrack));
            BoundKit.Install(run, new Dictionary<string, string>(), ModuleId.DeadCamera);
            run.One("module-installed", "^CoopDeadCameraFix \\S+ installed in \\d+ ms: harmony=1 transpilers=1 breadcrumbs=2 hooks=0 adopted=0$");
            LastStep.Reset();
            BoundKit.Call(f, "Original", false);
            Expect(run, "p2-select-resolve-at-selector", Last("ResolvePreferredCameraTarget"), "p2.select.resolve", false, 3);
            Expect(run, "p2-select-exit-before-native-track", Last("track"), "p2.select.exit", true, 4);
            Expect(run, "p2-ensure-exit-closed", LastStep.Current, "p2.ensure.exit", true, 5);
            run.Check("p2-one-resolve-one-track", s_samples.Count(s => s.Leaf == "ResolvePreferredCameraTarget") == 1 && s_samples.Count(s => s.Leaf == "track") == 1,
                      string.Join(", ", s_samples.Select(s => s.Leaf)));
        }

        private static void Revive(BoundRun run)
        {
            LastStep.Reset();
            var seen = new List<Crumb>();
            var b = new ReviveDamageBoundary(t => { seen.Add(LastStep.Current); return false; }, (o, t, a) => seen.Add(LastStep.Current), null!, null!);
            b.Invoke(null!, null!, null!);
            Expect(run, "p14-hit-enter-in-predicate", seen.ElementAtOrDefault(0), "p14.hit.enter", false, 1);
            Expect(run, "p14-hit-forward-in-forwarder", seen.ElementAtOrDefault(1), "p14.hit.forward", false, 2);
            Expect(run, "p14-hit-exit-closed", LastStep.Current, "p14.hit.exit", true, 3);
            seen.Clear();
            var suppress = new ReviveDamageBoundary(t => true, (o, t, a) => seen.Add(LastStep.Current), null!, null!);
            suppress.Invoke(null!, null!, null!);
            Expect(run, "p14-suppressed-enter-exit-only", LastStep.Current, "p14.hit.exit", true, 5);
            run.Check("p14-suppressed-no-forward", seen.Count == 0, seen.Count + " forward call(s)");
            var sentinel = new InvalidOperationException("original identity sentinel");
            var throwing = new ReviveDamageBoundary(t => false, (o, t, a) => throw sentinel, null!, null!);
            Exception? caught = null;
            try { throwing.Invoke(null!, null!, null!); } catch (Exception e) { caught = e; }
            run.Check("p14-forward-exception-identity", ReferenceEquals(caught, sentinel), "caught " + caught?.GetType().Name);
            Expect(run, "p14-exit-after-forward-exception", LastStep.Current, "p14.hit.exit", true, 8);
        }

        private static void StallCamera(BoundRun run, bool probe)
        {
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["TC_QA_STALL"] = "p2.select.enter:1234" };
            if (probe)
                env["COOP_PROBE"] = "1";
            var sleeps = new List<int>();
            Crumb atSleep = default;
            var f = typeof(DeadCameraChecks);
            BoundKit.Call(f, "Leaves");
            BoundKit.Install(run, env, ModuleId.DeadCamera);
            LastStep.StallSleep = ms => { sleeps.Add(ms); atSleep = LastStep.Current; };
            for (int i = 0; i < 3; i++)
            {
                BoundKit.Call(f, "Reset");
                BoundKit.Call(f, "Original", false);
            }

            var m = run.Modules();
            if (probe)
            {
                run.One("armed-note", "^QA armed: TC_QA_STALL=p2\\.select\\.enter:1234 \\(sleeps once, at the first mark of that step\\)$");
                run.Check("stall-once", sleeps.SequenceEqual(new[] { 1234 }), "sleeps [" + string.Join(",", sleeps) + "]");
                Expect(run, "stall-at-select-enter", atSleep, "p2.select.enter", false, 2);
                run.One("stall-line", "^QA stall at p2\\.select\\.enter: sleeping 1234 ms \\(TC_QA_STALL\\)$");
                run.One("stall-ended-line", "^QA stall at p2\\.select\\.enter ended$");
            }
            else
            {
                run.One("ignored-note", "^TC_QA_STALL=p2\\.select\\.enter:1234 ignored: COOP_PROBE is not 1 \\(QA switches act only in QA runs\\)$");
                run.Check("no-sleep", sleeps.Count == 0, "sleeps [" + string.Join(",", sleeps) + "]");
                run.Check("no-stall-line", m.All(l => !l.StartsWith("QA stall at ", StringComparison.Ordinal)), string.Join(" | ", m.Where(l => l.StartsWith("QA", StringComparison.Ordinal))));
            }

            run.Check("not-pending", !LastStep.StallPending, "a stall is still pending");
        }

        private static void StallRevive(BoundRun run)
        {
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["TC_QA_STALL"] = "p14.hit.forward:77", ["COOP_PROBE"] = "1" };
            var sleeps = new List<int>();
            Crumb atSleep = default;
            BoundKit.Install(run, env);
            LastStep.StallSleep = ms => { sleeps.Add(ms); atSleep = LastStep.Current; };
            var b = new ReviveDamageBoundary(t => false, (o, t, a) => { }, null!, null!);
            b.Invoke(null!, null!, null!);
            b.Invoke(null!, null!, null!);
            run.One("armed-note", "^QA armed: TC_QA_STALL=p14\\.hit\\.forward:77 \\(sleeps once, at the first mark of that step\\)$");
            run.Check("stall-once", sleeps.SequenceEqual(new[] { 77 }), "sleeps [" + string.Join(",", sleeps) + "]");
            Expect(run, "stall-at-hit-forward", atSleep, "p14.hit.forward", false, 2);
            run.One("stall-line", "^QA stall at p14\\.hit\\.forward: sleeping 77 ms \\(TC_QA_STALL\\)$");
        }
    }
}
