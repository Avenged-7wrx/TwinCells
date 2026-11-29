// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.Inventory (M1 batch B6a; tests-matrix 1.2 row 8, 1.3 "bound kind"; the later row Inventory.managed
// moved in). It replaces the Alpha2 route-E drivers Test-Managed.ps1, Invoke-Managed.ps1 and Invoke-ResetBoundary.ps1 of
// inventory-slots-20261108 (they loaded the base release 378BE6B0 and the candidate DLL from the audit host and ran
// InventorySlotChecks once per mode and ResetBoundaryCheck once, each in an isolated pwsh), as bound.CorpseRotation does
// for part 1 (BoundKit.cs, CorpseRotationBound.cs header): each mode is one G9 child process with TwinCells.dll and the
// pinned DCCM host files of RefDir, and the module is installed (or switched off) through ModuleHost.InstallForTest at
// the place where Alpha2 called InventorySlotPatch.Install(). The Alpha2 preflight of Invoke-Managed.ps1 (a Mono.Cecil
// read of the base DLL: NetNode's static initializer and the INV range of HandleLine call only the listed methods) is not
// repeated: G-IL keeps every legacy body equal to the release 378BE6B0, so the preflight's subject is unchanged.
// Modes (tests-matrix 1.3): baseline = the module switched off by its canonical switch TC_INVENTORY_DISABLE (nothing
// installed: the actual legacy parser and consumer alone, as Alpha2's baseline, which installed nothing); fixed = installed
// (the part's three reported transpilers with their sites=1/1 decisions); disabled = installed with the part's inner switch
// COOP_INVENTORY_SLOTS_DISABLE=1 (call time in Alpha2 and in M1: the transpilers stay, the helpers return at once; read
// from the process environment at install, so this driver sets it as Invoke-Managed.ps1 did); reset = installed, then
// ResetBoundaryCheck (the ClearRemoteRoomMarkers window, Invoke-ResetBoundary.ps1; its inner switch cleared). The 36 Alpha2
// checks run unchanged (InventorySlotChecks.cs, derived only where M1 installs), then the control expectation (Alpha2's
// rule: fixed = no failure, baseline and disabled = exactly the 6 repair oracles fail), then the M1 lines: one install
// through the driver, the module's terminal line, the three transpiler decisions, the transpilers on the three targets,
// and after the run the rollback leaves nothing. Default context for the modes that patch (G9.ps1 $DefaultContext:
// HarmonyX); baseline patches nothing and runs collectible.
// Pinned (suites.json): fixed 43/43, baseline and disabled 37/43 (Alpha2's 6 repair oracles fail, as in its G9 run:
// checks=36 failed=6), reset 7/7.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class InventoryBound
    {
        private const string Owner = "CoopInventoryFix.PendingSlots.20261108";
        private const string InnerSwitch = "COOP_INVENTORY_SLOTS_DISABLE";

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            if (mode == "baseline")
                env["TC_INVENTORY_DISABLE"] = "1";
            else if (mode != "fixed" && mode != "disabled" && mode != "reset")
                throw new ArgumentException("unknown mode " + mode);
            bool on = mode != "baseline";
            const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var targets = new MethodBase[]
            {
                typeof(NetNode).GetMethod("HandleLine", F, null, new[] { typeof(string), typeof(int?), typeof(string).MakeByRefType() }, null)!,
                typeof(NetNode).GetMethod("TryConsumeRemoteWeaponSnapshots", F, null, new[] { typeof(List<NetNode.RemoteWeaponSnapshot>).MakeByRefType() }, null)!,
                typeof(NetNode).GetMethod("ClearRemoteRoomMarkers", F, null, Type.EmptyTypes, null)!,
            };
            string? saved = Environment.GetEnvironmentVariable(InnerSwitch);
            int installs = 0;
            try
            {
                // Invoke-Managed.ps1 set the inner switch for mode disabled and cleared it otherwise; Invoke-ResetBoundary.ps1 cleared it
                Environment.SetEnvironmentVariable(InnerSwitch, mode == "disabled" ? "1" : null);
                if (mode == "reset")
                {
                    ResetBoundaryCheck.Install = () => { installs++; BoundKit.Install(run, env, ModuleId.Inventory); };
                    var r = ResetBoundaryCheck.Run(true);
                    var t = r.GetType();
                    string result = (string)t.GetProperty("result")!.GetValue(r)!;
                    var snapshots = (string[])t.GetProperty("snapshots")!.GetValue(r)!;
                    run.Check("reset-result", result == "PASS", "result " + result + " snapshots [" + string.Join(",", snapshots) + "] early " + t.GetProperty("early")!.GetValue(r) + " earlyCount " + t.GetProperty("earlyCount")!.GetValue(r));
                }
                else
                {
                    InventorySlotChecks.Install = m => { installs++; BoundKit.Install(run, env, ModuleId.Inventory); };
                    var result = InventorySlotChecks.Run(mode);
                    BoundKit.AddAlpha2Checks(run, result);
                }

                string expected = on
                    ? "^CoopInventoryFix 0\\.1\\.0-candidate installed in \\d+ ms: harmony=3 transpilers=3 hooks=0 adopted=0$"
                    : "^CoopInventoryFix switched off by TC_INVENTORY_DISABLE$";
                run.Check("m1-installed-once", installs == 1, installs + " install(s) through the driver");
                run.One("m1-module-line", expected);
                // the three reported transpilers decide in their own install (build/transpilers.tsv slots 2-4, one site each)
                var decided = run.Hub().Where(l => Regex.IsMatch(l, "^CoopInventoryFix transpiler [234] on NetNode::(HandleLine|TryConsumeRemoteWeaponSnapshots|ClearRemoteRoomMarkers)\\(.*\\): sites=1/1 ok$")).ToList();
                bool slots = decided.Select(l => l.Substring("CoopInventoryFix transpiler ".Length, 1)).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(on ? new[] { "2", "3", "4" } : new string[0]);
                run.Check("m1-transpiler-decisions", decided.Count == (on ? 3 : 0) && slots, decided.Count + " decision line(s): " + string.Join(" | ", run.Hub()));
                var owners = targets.Select(m => BoundKit.Owners(m, "transpiler")).ToList();
                run.Check("m1-patches-on-targets", on ? owners.All(o => o.SequenceEqual(new[] { Owner })) && targets.All(m => BoundKit.Owners(m, "prefix").Count == 0 && BoundKit.Owners(m, "postfix").Count == 0 && BoundKit.Owners(m, "finalizer").Count == 0)
                                                      : targets.All(m => !BoundKit.Patched(m)),
                          string.Join("; ", targets.Select((m, i) => HookHub.TargetKey(m) + " transpiler [" + string.Join(",", owners[i]) + "]")));
            }
            finally
            {
                InventorySlotChecks.Install = null;
                ResetBoundaryCheck.Install = null;
                Environment.SetEnvironmentVariable(InnerSwitch, saved);
                if (on)
                {
                    var rb = HookHub.Rollback(ModuleId.Inventory);
                    run.Check("m1-rollback", rb.Complete && rb.Steps == 3 && rb.Done == 3, rb.Text);
                }
                else
                    run.Check("m1-rollback", true);
                run.Check("m1-nothing-left", targets.All(m => !BoundKit.Patched(m)), "patches left on " + string.Join(", ", targets.Where(BoundKit.Patched).Select(HookHub.TargetKey)));
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }
    }
}
