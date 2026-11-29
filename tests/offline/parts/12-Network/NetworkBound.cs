// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.Network (M1 batch B6b; tests-matrix 1.2 row 12, 1.3 "bound kind"; the later row Network.offline
// moved in). It replaces the Alpha2 route-S drivers Test-Offline.ps1 and Invoke-QueueFixture.ps1 of network-jitter-20261108
// (they loaded the base release 378BE6B0 and the candidate DLL from the audit host and ran QueuePatchChecks once per mode in
// an isolated pwsh), as bound.Inventory does for part 8 (BoundKit.cs, InventoryBound.cs header): each mode is one G9 child
// process with TwinCells.dll and the pinned DCCM host files of RefDir, and the module is installed (or switched off) through
// ModuleHost.InstallForTest at the place where Alpha2 called MobMoveQueuePatch.Install(). The Alpha2 preflight of
// Invoke-QueueFixture.ps1 (a Mono.Cecil read of the base DLL: the invoked queue bodies use no global or native instruction,
// and two SDK dependencies have no module initializer) is not repeated: G-IL keeps every legacy body equal to the release
// 378BE6B0, and RefDir's host files are pinned (build/refs-manifest.tsv).
// Modes (tests-matrix 1.3): baseline = the module switched off by its canonical switch TC_NETWORK_DISABLE (nothing
// installed: the actual legacy LatestValueQueue alone, as Alpha2's baseline, which installed nothing); fixed = installed (the
// part's prefix on the closed LatestValueQueue<(int,int),MobMoveSnapshot>.Upsert); disabled = installed with the part's inner
// switch COOP_NETWORK_REORDER_DISABLE=1 (call time in Alpha2 and in M1: the prefix stays and returns true at once; read from
// the process environment at install, so this driver sets it as Invoke-QueueFixture.ps1 did). The 21 Alpha2 checks run
// unchanged (QueuePatchChecks.cs, derived only where M1 installs; its result has no error texts, so a failed check is
// reported as "failed"), then the control expectation (Alpha2's rule: fixed = no failure, baseline and disabled = exactly
// newestPendingSurvivesReordering and burstKeepsNewestPending fail), then the M1 lines: one install through the driver, the
// module's terminal line, the prefix on its target, and after the run the rollback leaves nothing. Default context for the
// modes that patch (G9.ps1 $DefaultContext: HarmonyX); baseline patches nothing and runs collectible.
// Pinned (suites.json): fixed 27/27, baseline and disabled 25/27 (Alpha2's two expected failures, as in its G9 run: checks=21
// failed=2).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class NetworkBound
    {
        private const string Owner = "CoopNetworkFixes.MobMoveQueue.20261108";
        private const string InnerSwitch = "COOP_NETWORK_REORDER_DISABLE";

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            if (mode == "baseline")
                env["TC_NETWORK_DISABLE"] = "1";
            else if (mode != "fixed" && mode != "disabled")
                throw new ArgumentException("unknown mode " + mode);
            bool on = mode != "baseline";
            var asm = typeof(ModuleHost).Assembly;
            var closed = asm.GetType("NetNode+LatestValueQueue`2", true)!.MakeGenericType(typeof(ValueTuple<int, int>), asm.GetType("NetNode+MobMoveSnapshot", true)!);
            var target = closed.GetMethods(BoundKit.Any).Single(m => m.Name == "Upsert");
            string? saved = Environment.GetEnvironmentVariable(InnerSwitch);
            int installs = 0;
            try
            {
                // Invoke-QueueFixture.ps1 set the inner switch for mode disabled and removed it otherwise
                Environment.SetEnvironmentVariable(InnerSwitch, mode == "disabled" ? "1" : null);
                QueuePatchChecks.Install = m => { installs++; BoundKit.Install(run, env, ModuleId.Network); };
                var result = QueuePatchChecks.Run(mode);
                var t = result.GetType();
                foreach (var kv in (IDictionary<string, bool>)t.GetProperty("checks")!.GetValue(result)!)
                    run.Check(kv.Key, kv.Value, "failed");
                var control = (string)t.GetProperty("controlExpectation")!.GetValue(result)!;
                run.Check("control-expectation", control == "PASS", "Alpha2 control expectation " + control + " (result " + t.GetProperty("result")!.GetValue(result) + ", failed [" + string.Join(",", ((IEnumerable)t.GetProperty("failed")!.GetValue(result)!).Cast<object>()) + "])");

                string expected = on
                    ? "^CoopNetworkFixes 0\\.1\\.0-test installed in \\d+ ms: harmony=1 transpilers=0 hooks=0 adopted=0$"
                    : "^CoopNetworkFixes switched off by TC_NETWORK_DISABLE$";
                run.Check("m1-installed-once", installs == 1, installs + " install(s) through the driver");
                run.One("m1-module-line", expected);
                var owners = BoundKit.Owners(target, "prefix");
                run.Check("m1-patch-on-target", on ? owners.SequenceEqual(new[] { Owner }) && BoundKit.Owners(target, "postfix").Count == 0 && BoundKit.Owners(target, "transpiler").Count == 0 && BoundKit.Owners(target, "finalizer").Count == 0
                                                   : !BoundKit.Patched(target),
                          HookHub.TargetKey(target) + " prefix [" + string.Join(",", owners) + "]");
            }
            finally
            {
                QueuePatchChecks.Install = null;
                Environment.SetEnvironmentVariable(InnerSwitch, saved);
                if (on)
                {
                    var rb = HookHub.Rollback(ModuleId.Network);
                    run.Check("m1-rollback", rb.Complete && rb.Steps == 1 && rb.Done == 1, rb.Text);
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
