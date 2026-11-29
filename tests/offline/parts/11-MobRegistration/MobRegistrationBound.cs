// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.MobRegistration (M1 batch B6b; tests-matrix 1.2 row 11, 1.3 "bound kind"; the later row
// MobRegistration.managed moved in). It replaces the Alpha2 route-S drivers Test-Managed.ps1 and Invoke-Managed.ps1 of
// mob-registration-20261108 (they loaded the base release 378BE6B0, GameProxy and the candidate DLL from the audit host and
// ran MobRegistrationChecks once per mode in an isolated pwsh), as bound.Inventory does for part 8 (BoundKit.cs,
// InventoryBound.cs header): each mode is one G9 child process with TwinCells.dll and the pinned DCCM host files of RefDir,
// and the module is installed (or switched off) through ModuleHost.InstallForTest at the place where Alpha2 called
// MobRegistrationPatch.Install(). Alpha2's pin checks of the base, the candidate and GameProxy (Invoke-Managed.ps1:6-8) are
// not repeated: G-IL keeps every legacy body equal to the release 378BE6B0, and G9 pins RefDir's GameProxy.dll.
// Modes (tests-matrix 1.3): baseline = the module switched off by its canonical switch TC_MOB_REGISTRATION_DISABLE (nothing
// installed: the actual legacy registry alone, as Alpha2's baseline, which installed nothing); fixed = installed (the
// part's reported transpiler on MobsSynchronization.AddTrackedMobLocked with its sites=1/1 decision); disabled = installed
// with the part's inner switch COOP_MOB_REGISTRATION_DISABLE=1 (call time in Alpha2 and in M1: the transpiler stays,
// CommitAllowed keeps the original >=0 gate; read from the process environment at install, so this driver sets it as
// Invoke-Managed.ps1 did). The 32 Alpha2 checks run unchanged (MobRegistrationChecks.cs, derived only where M1 installs;
// it patches its native leaves with its own Harmony owner, so every mode patches), then the control expectation (Alpha2's
// rule: fixed = no failure, baseline and disabled = exactly the 8 repair oracles fail), then the M1 lines: one install
// through the driver, the module's terminal line, the transpiler decision, the transpiler on its target, and after the run
// the rollback leaves nothing. Default context for every mode (G9.ps1 $DefaultContext: HarmonyX patches the fixture's
// leaves and the part's target).
// Pinned (suites.json): fixed 39/39, baseline and disabled 31/39 (Alpha2's 8 repair oracles fail, as in its G9 run:
// checks=32 failed=8).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class MobRegistrationBound
    {
        private const string Owner = "CoopMobRegistrationFix.PositiveIdentity.20261108";
        private const string LeafOwner = "Fixture.Registry.NativeLeaves";
        private const string InnerSwitch = "COOP_MOB_REGISTRATION_DISABLE";

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            if (mode == "baseline")
                env["TC_MOB_REGISTRATION_DISABLE"] = "1";
            else if (mode != "fixed" && mode != "disabled")
                throw new ArgumentException("unknown mode " + mode);
            bool on = mode != "baseline";
            var target = BoundKit.Legacy("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization", "AddTrackedMobLocked");
            string? saved = Environment.GetEnvironmentVariable(InnerSwitch);
            int installs = 0;
            try
            {
                // Invoke-Managed.ps1 set the inner switch for mode disabled and cleared it otherwise
                Environment.SetEnvironmentVariable(InnerSwitch, mode == "disabled" ? "1" : null);
                MobRegistrationChecks.Install = m => { installs++; BoundKit.Install(run, env, ModuleId.MobRegistration); };
                var result = MobRegistrationChecks.Run(mode);
                BoundKit.AddAlpha2Checks(run, result);

                string expected = on
                    ? "^CoopMobRegistrationFix 0\\.1\\.0-candidate installed in \\d+ ms: harmony=1 transpilers=1 hooks=0 adopted=0$"
                    : "^CoopMobRegistrationFix switched off by TC_MOB_REGISTRATION_DISABLE$";
                run.Check("m1-installed-once", installs == 1, installs + " install(s) through the driver");
                run.One("m1-module-line", expected);
                // the reported transpiler decides in its own install (build/transpilers.tsv slot 5, the commit-guard anchor)
                var decided = run.Hub().Where(l => Regex.IsMatch(l, "^CoopMobRegistrationFix transpiler 5 on DeadCellsMultiplayerMod\\.Mobs\\.MobsSynchronization\\.MobsSynchronization::AddTrackedMobLocked\\(dc\\.en\\.Mob\\): sites=1/1 ok$")).ToList();
                run.Check("m1-transpiler-decision", decided.Count == (on ? 1 : 0), decided.Count + " decision line(s): " + string.Join(" | ", run.Hub()));
                var owners = BoundKit.Owners(target, "transpiler");
                run.Check("m1-patch-on-target", on ? owners.SequenceEqual(new[] { Owner }) && BoundKit.Owners(target, "prefix").Count == 0 && BoundKit.Owners(target, "postfix").Count == 0 && BoundKit.Owners(target, "finalizer").Count == 0
                                                   : !BoundKit.Patched(target),
                          HookHub.TargetKey(target) + " transpiler [" + string.Join(",", owners) + "]");
            }
            finally
            {
                MobRegistrationChecks.Install = null;
                Environment.SetEnvironmentVariable(InnerSwitch, saved);
                if (on)
                {
                    var rb = HookHub.Rollback(ModuleId.MobRegistration);
                    run.Check("m1-rollback", rb.Complete && rb.Steps == 1 && rb.Done == 1, rb.Text);
                }
                else
                    run.Check("m1-rollback", true);
                run.Check("m1-nothing-left", !BoundKit.Patched(target), "patches left on " + HookHub.TargetKey(target));
                BoundKit.Unpatch(LeafOwner);
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }
    }
}
