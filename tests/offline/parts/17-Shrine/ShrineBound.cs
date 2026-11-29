// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.Shrine (M1 batch B9a; tests-matrix 1.2 row 17). Part 17 (CoopShrineFix) requires CoopSyncFixes (part 19,
// built from B10 on) at install, before any patch (SRC ShrineReplicaPatch.cs:96; Present(SyncFixes) ? typeof(CoopSyncFixes) : null
// from M1 B10b, R1): without it (row 19 not listed here) it fails closed, as an Alpha2 install without CoopSyncFixes did. Alpha2's managed checks
// (ShrineReplicaChecks, which bind CoopSyncFixes' DeadOnClient and install the part) stay in the later row Shrine.managed, owner
// B10. Each mode is one G9 child process with TwinCells.dll and the pinned DCCM host files of RefDir (no audit host copy):
//   csf-absent    row 17 alone through ModuleHost.InstallForTest: the module line carries SRC's text "CoopShrineFix requires
//                 reviewed CoopSyncFixes FFF00CA3" with an empty rollback, nothing is patched, hooked or journaled, the part is
//                 not Ready, the failed row is not Present (gap G8-B9-3; the FIND form's condition), and a second ShrineReplicaPatch.Install
//                 rethrows the remembered error before anything else (SRC :88).
//   check-order   rows 11 and 17 with row 11 switched off (TC_MOB_REGISTRATION_DISABLE): part 17 still fails at its CoopSyncFixes
//                 check, which SRC makes before its part 11 check (:96-99), so the positive-ID text does not appear.
//   switched-off  TC_SHRINE_DISABLE=1, then (a second install) its alias COOP_PACK_SHRINE_DISABLE=1: the row is Off and its entry
//                 never runs.
// No mode patches with HarmonyX (part 17 fails or is off before its Harmony instance; row 11 is off), so every mode runs
// collectible and unloads.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class ShrineBound
    {
        private const string Owner = "CoopShrineFix.NativeSourcePair.20261108";
        private const string MsType = "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization";
        private const string CsfText = "CoopShrineFix requires reviewed CoopSyncFixes FFF00CA3";

        // the four Harmony targets of part 17 (SRC ShrineReplicaPatch.cs:121-125)
        private static MethodBase[] Targets() => new[] { BoundKit.Legacy(MsType, "ConsumeIncomingMobRegistry"), BoundKit.Legacy(MsType, "ResolveTrackedMobForIncomingStateLocked"),
                                                         BoundKit.Legacy(MsType, "TryCaptureClientTombstoneForMappedMobLocked"), BoundKit.Legacy(MsType, "ResetMobTrackingStateLocked") };

        private static bool OwnerLeft() => Targets().Any(t => BoundKit.Owners(t, "prefix").Concat(BoundKit.Owners(t, "transpiler")).Contains(Owner));

        private static void NothingLeft(BoundRun run, string prefix)
        {
            run.Check(prefix + "nothing-patched", !OwnerLeft(), "a patch of " + Owner + " is left");
            var records = HookHub.InstallLines().Where(l => l.StartsWith("17\t", StringComparison.Ordinal)).ToList();
            run.Check(prefix + "nothing-journaled", records.Count == 0, string.Join(" | ", records));
        }

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            switch (mode)
            {
                case "csf-absent":
                    try
                    {
                        BoundKit.Install(run, new Dictionary<string, string>(), ModuleId.Shrine);
                        run.Check("csf-absent", !ModuleHost.Present(ModuleId.SyncFixes), "CoopSyncFixes is present");
                        run.One("failed-line", "^CoopShrineFix 0\\.1\\.0-candidate failed: " + CsfText + "; rollback complete \\(0/0 steps\\)$");
                        string error = global::ShrineReplicaPatch.InitializationError ?? "";
                        run.Check("part17-state", !global::ShrineReplicaPatch.Ready && error == CsfText && ModuleHost.StateOf(ModuleId.Shrine) == ModuleState.Failed,
                                  "Ready=" + global::ShrineReplicaPatch.Ready + " error=[" + error + "] state " + ModuleHost.StateOf(ModuleId.Shrine));
                        NothingLeft(run, "part17-");
                        run.Check("typeifpresent-failed-row", typeof(ModuleHost).Assembly.GetType("ShrineReplicaPatch", false) != null && !ModuleHost.Present(ModuleId.Shrine),
                                  "the failed row 17 is Present although it failed (the FIND form's condition, FindType's; M1 B10b: TypeIfPresent is deleted)");
                        string again = "";
                        try { global::ShrineReplicaPatch.Install(); } catch (InvalidOperationException e) { again = e.Message; }
                        run.Check("second-install-rethrows", again == "Earlier shrine initialization failed: " + CsfText && !OwnerLeft(), "second Install: [" + again + "]");
                    }
                    finally
                    {
                        ModuleHost.ResetForTest();
                    }

                    break;
                case "check-order":
                    try
                    {
                        BoundKit.Install(run, new Dictionary<string, string> { ["TC_MOB_REGISTRATION_DISABLE"] = "1" }, ModuleId.MobRegistration, ModuleId.Shrine);
                        run.One("registration-off-line", "^CoopMobRegistrationFix switched off by TC_MOB_REGISTRATION_DISABLE$");
                        run.One("failed-line", "^CoopShrineFix 0\\.1\\.0-candidate failed: " + CsfText + "; rollback complete \\(0/0 steps\\)$");
                        run.Check("no-positive-id-text", run.Modules().All(l => !l.Contains("positive-ID companion857C", StringComparison.Ordinal)), "the part 11 text appeared before the CoopSyncFixes one");
                        NothingLeft(run, "part17-");
                    }
                    finally
                    {
                        ModuleHost.ResetForTest();
                    }

                    break;
                case "switched-off":
                    foreach (var (name, canonical) in new[] { ("TC_SHRINE_DISABLE", (string?)null), ("COOP_PACK_SHRINE_DISABLE", "TC_SHRINE_DISABLE") })
                    {
                        try
                        {
                            BoundKit.Install(run, new Dictionary<string, string> { [name] = "1" }, ModuleId.Shrine);
                            run.One("off-line-" + name, "^CoopShrineFix switched off by " + name + (canonical == null ? "" : " \\(alias of " + canonical + "\\)") + "$");
                            run.Check("off-state-" + name, ModuleHost.StateOf(ModuleId.Shrine) == ModuleState.Off && !ModuleHost.Present(ModuleId.Shrine), "state " + ModuleHost.StateOf(ModuleId.Shrine));
                            run.Check("off-never-ran-" + name, !global::ShrineReplicaPatch.Ready && global::ShrineReplicaPatch.InitializationError == null && !OwnerLeft(), "the part's installer ran");
                        }
                        finally
                        {
                            ModuleHost.ResetForTest();
                        }
                    }

                    break;
                default:
                    throw new ArgumentException("unknown mode " + mode);
            }

            return run.Lines;
        }
    }
}
