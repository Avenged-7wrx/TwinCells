// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.ReviveBoundary (M1 batch B5a; tests-matrix 1.2 row 14: "BoundaryChecks becomes bound (new coverage
// for a PT3 suspect part)"; the later row Revive.boundary moved in). Alpha2 never ran it: its route-S driver failed to
// compile against CoopPack (suites.json of the pack, reason). Here BoundaryChecks runs against the part 14 types inside the
// built TwinCells.dll: the native handler ABI of the actual GameProxy Hook_Entity.applyAttackResult event, the
// DynamicMethod forwarder and handler with their exact exception identity, and the scalar classification; the check of the
// deleted per-part pin method now asserts it is gone (derived, BoundaryChecks.cs). Modes:
//   boundary  BoundaryChecks (21 checks) with nothing installed;
//   install   the real module through ModuleHost.InstallForTest: offline the native subscription cannot be made (GameProxy's
//             add accessor calls HaxeProxyHelper.AddHook, which needs the HashLink VM's module), so the module fails closed
//             with nothing journaled (rollback complete (0/0 steps)) and is not Present; M1 B6a (gap G5-B6-2): the failure is
//             pinned to that cause (the NullReferenceException of GameProxy's add accessor reached through HookHub.AddEvent),
//             so a regression that fails the install earlier (an event lookup, the ABI check, the handler emit) fails the mode;
//   off       TC_REVIVE_BOUNDARY_DISABLE: switched off, Initialize never runs (Ready and Disabled stay false);
//   alias     COOP_REVIVE_BOUNDARY_DISABLE (install-time already in Alpha2; promoted alias in M1): switched off by the alias.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class ReviveBoundaryBound
    {
        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            try
            {
                switch (mode)
                {
                    case "boundary":
                        {
                            var json = JObject.Parse(CoopReviveBoundaryChecks.Run());
                            foreach (var c in (JArray)json["checks"]!)
                                run.Check((string)c["name"]!, (bool)c["pass"]!, "failed");
                            run.Check("boundary-result", (string)json["result"]! == "PASS" && (int)json["failures"]! == 0, "result " + json["result"] + " failures " + json["failures"]);
                            break;
                        }

                    case "install":
                        BoundKit.Install(run, new Dictionary<string, string>(), ModuleId.Revive);
                        run.One("m1-module-line", "^CoopReviveFix 0\\.1\\.1-portability-candidate failed: Object reference not set to an instance of an object\\.; rollback complete \\(0/0 steps\\)$");
                        var error = CoopReviveFix.InitializationError ?? "";
                        run.Check("m1-failure-cause", error.Contains("System.NullReferenceException", StringComparison.Ordinal) && error.Contains("at dc.Hook_Entity.add_applyAttackResult(", StringComparison.Ordinal) && error.Contains("at TwinCells.Platform.HookHub.AddEvent(", StringComparison.Ordinal),
                                  BoundKit.FirstLine(error) + " (not the native add accessor through HookHub.AddEvent)");
                        run.Check("m1-not-present", !ModuleHost.Present(ModuleId.Revive) && ModuleHost.StateOf(ModuleId.Revive) == ModuleState.Failed, "state " + ModuleHost.StateOf(ModuleId.Revive));
                        run.Check("m1-no-live-record", HookHub.InstallLines().Skip(1).All(l => !l.Contains("\tinstalled\t", StringComparison.Ordinal)), string.Join(" | ", HookHub.InstallLines()));
                        run.Check("m1-part-state", !CoopReviveFix.Ready && !CoopReviveFix.Disabled && CoopReviveFix.InitializationError != null, "Ready=" + CoopReviveFix.Ready + " Disabled=" + CoopReviveFix.Disabled);
                        break;

                    case "off":
                    case "alias":
                        {
                            var env = new Dictionary<string, string>(StringComparer.Ordinal) { [mode == "off" ? "TC_REVIVE_BOUNDARY_DISABLE" : "COOP_REVIVE_BOUNDARY_DISABLE"] = "1" };
                            BoundKit.Install(run, env, ModuleId.Revive);
                            run.One("m1-module-line", mode == "off" ? "^CoopReviveFix switched off by TC_REVIVE_BOUNDARY_DISABLE$"
                                                                    : "^CoopReviveFix switched off by COOP_REVIVE_BOUNDARY_DISABLE \\(alias of TC_REVIVE_BOUNDARY_DISABLE\\)$");
                            run.Check("m1-off-state", ModuleHost.StateOf(ModuleId.Revive) == ModuleState.Off && !ModuleHost.Present(ModuleId.Revive), "state " + ModuleHost.StateOf(ModuleId.Revive));
                            run.Check("m1-initialize-never-ran", !CoopReviveFix.Ready && !CoopReviveFix.Disabled && CoopReviveFix.InitializationError == null, "Ready=" + CoopReviveFix.Ready + " Disabled=" + CoopReviveFix.Disabled + " error=" + CoopReviveFix.InitializationError);
                            break;
                        }

                    default:
                        throw new ArgumentException("unknown mode " + mode);
                }
            }
            finally
            {
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }
    }
}
