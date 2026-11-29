// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.DeadCamera (M1 batch B5a; tests-matrix 1.2 row 2, 1.3 "bound kind"; the later row DeadCamera.managed
// moved in). It replaces the Alpha2 route-S drivers Test-Managed.ps1 / Invoke-Managed.ps1 of host-death-20261109/camera-target
// as bound.CorpseRotation does for part 1 (BoundKit.cs, CorpseRotationBound.cs header).
// Modes (tests-matrix 1.3): baseline = switched off by TC_DEAD_CAMERA_DISABLE, fixed = installed (the part's transpiler with
// its sites=5/5 decision, HookHub's p2.ensure.enter prefix and p2.ensure.exit finalizer), disabled = switched off by the
// promoted alias COOP_SYNC_DISABLE_DEAD_CAMERA. The 39 Alpha2 checks run unchanged but where M1 installs (DeadCameraChecks.cs,
// derived: Run calls the driver's Install hook where it called DeadCameraPatch.Install(), after the native leaves; the
// idempotence check asserts nothing installed for the off modes), then the control expectation and the M1 lines (one
// install, terminal line, the transpiler decision, the patches on the target, the rollback). Default context (G9.ps1
// $DefaultContext: HarmonyX).
// Pinned (suites.json): fixed 46/46, baseline and disabled 41/46 (Alpha2's 5 repair oracles fail).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class DeadCameraBound
    {
        private const string Owner = "CoopDeadCameraFix.CurrentDownedTarget.20261109";
        private const string Leaves = "Fixture.DeadCamera.NativeLeaves";

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            if (mode == "baseline")
                env["TC_DEAD_CAMERA_DISABLE"] = "1";
            else if (mode == "disabled")
                env["COOP_SYNC_DISABLE_DEAD_CAMERA"] = "1";
            else if (mode != "fixed")
                throw new ArgumentException("unknown mode " + mode);
            // the install runs inside DeadCameraChecks.Run where Alpha2 called DeadCameraPatch.Install(), after the fixture's
            // native leaves (as bound.CorpseRotation; installed first, the patched copy throws NullReferenceException, B5a)
            int installs = 0;
            DeadCameraChecks.Install = m => { installs++; BoundKit.Install(run, env, ModuleId.DeadCamera); };
            bool on = mode == "fixed";
            var target = BoundKit.Legacy("DeadCellsMultiplayerMod.DeadBase", "EnsureViewportTracksHero");
            try
            {
                var result = typeof(DeadCameraChecks).GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, new object[] { mode })!;
                BoundKit.AddAlpha2Checks(run, result);
                string expected = on
                    ? "^CoopDeadCameraFix 0\\.1\\.0-candidate installed in \\d+ ms: harmony=1 transpilers=1 breadcrumbs=2 hooks=0 adopted=0$"
                    : mode == "baseline" ? "^CoopDeadCameraFix switched off by TC_DEAD_CAMERA_DISABLE$"
                    : "^CoopDeadCameraFix switched off by COOP_SYNC_DISABLE_DEAD_CAMERA \\(alias of TC_DEAD_CAMERA_DISABLE\\)$";
                run.Check("m1-installed-once", installs == 1, installs + " install(s) through the driver");
                run.One("m1-module-line", expected);
                var decided = run.Hub().Count(l => Regex.IsMatch(l, "^CoopDeadCameraFix transpiler 1 on DeadCellsMultiplayerMod\\.DeadBase::EnsureViewportTracksHero\\(System\\.Boolean\\): sites=5/5 ok$"));
                run.Check("m1-transpiler-decision", decided == (on ? 1 : 0), decided + " decision line(s): " + string.Join(" | ", run.Hub()));
                var tr = BoundKit.Owners(target, "transpiler"); var pre = BoundKit.Owners(target, "prefix"); var fin = BoundKit.Owners(target, "finalizer");
                run.Check("m1-patches-on-target", on ? tr.SequenceEqual(new[] { Owner }) && pre.SequenceEqual(new[] { HookHub.BreadcrumbOwner }) && fin.SequenceEqual(new[] { HookHub.BreadcrumbOwner }) : !BoundKit.Patched(target),
                          "transpiler [" + string.Join(",", tr) + "] prefix [" + string.Join(",", pre) + "] finalizer [" + string.Join(",", fin) + "]");
            }
            finally
            {
                DeadCameraChecks.Install = null;
                BoundKit.Unpatch(Leaves);
                if (on)
                {
                    var rb = HookHub.Rollback(ModuleId.DeadCamera);
                    run.Check("m1-rollback", rb.Complete && rb.Steps == 3 && rb.Done == 3, rb.Text);
                }
                else
                    run.Check("m1-rollback", true);
                run.Check("m1-nothing-left", !BoundKit.Patched(target), "patches left on " + HookHub.TargetKey(target));
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }
    }
}
