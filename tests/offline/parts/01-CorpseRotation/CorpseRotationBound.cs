// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.CorpseRotation (M1 batch B5a; tests-matrix 1.2 row 1, 1.3 "bound kind"; the later row
// CorpseRotation.managed moved in). It replaces the Alpha2 route-S drivers Test-Managed.ps1 / Invoke-Managed.ps1 of
// host-death-20261109/corpse-rotation (they loaded the base release 378BE6B0, the play copy's GameProxy and the candidate
// DLL from the audit host and ran CorpseRotationChecks once per mode in an isolated pwsh): here each mode is one G9 child
// process (G9InProc.ps1) with TwinCells.dll and the pinned DCCM host files of RefDir in its default context (HarmonyX cannot
// patch from a collectible one; G9.ps1 $DefaultContext), and the module is installed (or switched off) through
// ModuleHost.InstallForTest, not by the part's own Install, at the place in CorpseRotationChecks.Run where Alpha2 installed
// (after the fixture's native leaves).
// Modes (tests-matrix 1.3): baseline = the module switched off by its canonical switch TC_CORPSE_ROTATION_DISABLE (nothing
// installed: the actual legacy landing alone), fixed = installed (the part's postfix and HookHub's p1.pin.target
// breadcrumb prefix), disabled = switched off by the promoted alias COOP_CORPSE_ROTATION_DISABLE (install time in M1;
// Alpha2's call-time alias left its postfix installed but inert, so the same 4 repair oracles fail). The 31 Alpha2 checks run
// unchanged (CorpseRotationChecks.cs, derived only where M1 installs: Run calls the driver's Install hook where it called
// CorpseRotationPatch.Install(), and the idempotence check asserts nothing installed for the off modes); then the control
// expectation (Alpha2's rule: fixed = no failure, the off modes = exactly the repair oracles fail); then the M1 lines: one
// install through the driver, the module's terminal line, the patches on the target, and after the run the rollback leaves
// nothing.
// Pinned (suites.json): fixed 37/37, baseline and disabled 33/37 (the 4 repair oracles of Alpha2 fail, as in its G9 run).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class CorpseRotationBound
    {
        private const string Owner = "CoopCorpseRotationFix.LocalLandedBody.20261109";
        private const string Leaves = "Fixture.CorpseRotation.NativeLeaves";

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            if (mode == "baseline")
                env["TC_CORPSE_ROTATION_DISABLE"] = "1";
            else if (mode == "disabled")
                env["COOP_CORPSE_ROTATION_DISABLE"] = "1";
            else if (mode != "fixed")
                throw new ArgumentException("unknown mode " + mode);
            // the install runs inside CorpseRotationChecks.Run where Alpha2 called CorpseRotationPatch.Install(), after the
            // fixture's native leaves (Harmony compiles the patched target at install; installed first, the patched copy
            // reaches the real HaxeProxy field access and throws NullReferenceException, measured B5a)
            int installs = 0;
            CorpseRotationChecks.Install = m => { installs++; BoundKit.Install(run, env, ModuleId.CorpseRotation); };
            var target = BoundKit.Legacy("DeadCellsMultiplayerMod.DeadBase", "PinAnchoredGroundedCorpse");
            bool on = mode == "fixed";
            try
            {
                var result = typeof(CorpseRotationChecks).GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, new object[] { mode })!;
                BoundKit.AddAlpha2Checks(run, result);
                string expected = mode == "fixed"
                    ? "^CoopCorpseRotationFix 0\\.1\\.0-candidate installed in \\d+ ms: harmony=1 transpilers=0 breadcrumbs=1 hooks=0 adopted=0$"
                    : mode == "baseline" ? "^CoopCorpseRotationFix switched off by TC_CORPSE_ROTATION_DISABLE$"
                    : "^CoopCorpseRotationFix switched off by COOP_CORPSE_ROTATION_DISABLE \\(alias of TC_CORPSE_ROTATION_DISABLE\\)$";
                run.Check("m1-installed-once", installs == 1, installs + " install(s) through the driver");
                run.One("m1-module-line", expected);
                var post = BoundKit.Owners(target, "postfix"); var pre = BoundKit.Owners(target, "prefix");
                run.Check("m1-patches-on-target", on ? post.SequenceEqual(new[] { Owner }) && pre.SequenceEqual(new[] { HookHub.BreadcrumbOwner }) : !BoundKit.Patched(target),
                          "postfix [" + string.Join(",", post) + "] prefix [" + string.Join(",", pre) + "]");
            }
            finally
            {
                CorpseRotationChecks.Install = null;
                BoundKit.Unpatch(Leaves);
                if (on)
                {
                    var rb = HookHub.Rollback(ModuleId.CorpseRotation);
                    run.Check("m1-rollback", rb.Complete && rb.Steps == 2 && rb.Done == 2, rb.Text);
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
