// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.ShrineDeath (M1 batch B9a; tests-matrix 1.2 row 16; the guards part of the later row ShrineDeath.managed
// moved in). Part 16 (CoopShrineDeathFix) is the game-init row: ModuleHost marks it Deferred at Install and installs it from its
// IOnGameInit receiver (ModuleHost.GameInit). Its install needs CoopSyncFixes (part 19, built from B10 on): until then it fails
// closed (migration design 4.1 row B9: "part 16 fails closed as CSF absent"), so the Alpha2 managed checks (LateDeathChecks with
// BaseShrineFixture, which install parts 17 and 16 on CoopSyncFixes) stay in the later row ShrineDeath.managed, owner B10.
// Each mode is one G9 child process with TwinCells.dll and the pinned DCCM host files of RefDir (no audit host copy):
//   guards       Alpha2's GuardChecks (CoopShrineDeathFix/GuardChecks.cs, an exact copy; Alpha2's Test-Guards.ps1 compiled it
//                against the part DLL and ran it) against ShrineLateDeathGuard inside TwinCells.dll: its 34 checks by name, then
//                its count (Alpha2: count=34).
//   gameinit     row 16 alone through ModuleHost.InstallForTest: deferred at Install (the entry's Initialize only logs), then
//                ModuleHost.GameInit: its first companion check finds no part 17 (not built in this run) and fails with SRC's
//                text, nothing patched, hooked or journaled; a second delivery is ignored.
//   csf-absent   rows 16 and 17, row 17 a stand-in that installs nothing (an installed part 17: its Create is replaced, and
//                ShrineReplicaPatch's Published flag, which its Ready property reads, is set by this driver), so part 16's
//                first companion check passes and the second, CoopSyncFixes (Present(SyncFixes) ? typeof(CoopSyncFixes) : null, typed
//                in M1 B10b: row 19 is not listed, so NotBuilt), fails with SRC's text "Exact companion required: CoopSyncFixes": the
//                CSF-absent failure of the design row.
//   companion-11-not-ready, companion-11-disabled (M1 B10b, gap G9-B10-4): rows 11, 16, 17 and 19, the three companions stand-ins
//                (Present without their real installs; part 17 Ready, CoopSyncFixes present), so part 16's checks of parts 17 and 19
//                pass and its check of part 11 with requireEnabled fails with SRC's "Enabled companion required: MobRegistrationPatch"
//                (part 11 not Ready, or Ready and Disabled); nothing patched, hooked or journaled.
//   switched-off TC_SHRINE_DEATH_DISABLE=1, then (a second install) its alias COOP_PACK_SHRINE_DEATH_DISABLE=1: the row is Off,
//                its entry never runs, game init has nothing deferred.
//   companion-not-ready, companion-disabled (M1 B9 fixes round 1; verifier finding "Companion's requireEnabled check of part 17
//                is never false in any committed test"): as csf-absent, but the stand-in part 17 is present and not Ready
//                (Published stays false), or Ready and Disabled (its COOP_SHRINE_REPLICA_DISABLE state, set by this driver):
//                SRC Companion's requireEnabled check fails first with "Enabled companion required: ShrineReplicaPatch"
//                (ShrineLateDeathPatch.cs:88-89), before the CoopSyncFixes check; nothing patched, hooked or journaled.
// No mode patches with HarmonyX (each fails or is off before its first patch), so every mode runs collectible and unloads.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class ShrineDeathBound
    {
        private const string Owner = "CoopShrineDeathFix.ExactNativeRetirement.20261108";
        private const string MsType = "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization";

        // the five Harmony targets of part 16 (SRC ShrineLateDeathPatch.cs:139-144): none may carry its owner after a failed install
        private static MethodBase[] Targets() => new[] { BoundKit.Legacy(MsType, "FlushPendingClientAuthoritativeDeaths"), BoundKit.Legacy(MsType, "RunAuthoritativeClientDeathNow"),
                                                         BoundKit.Legacy(MsType, "ResetMobTrackingStateLocked"), BoundKit.Legacy(MsType, "Hook_Mob_onDie"),
                                                         typeof(global::ShrineReplicaPatch).GetMethods(BoundKit.Any).Single(m => m.Name == "RememberReplica") };

        private static bool OwnerLeft() => Targets().Any(t => BoundKit.Owners(t, "prefix").Concat(BoundKit.Owners(t, "postfix")).Concat(BoundKit.Owners(t, "transpiler")).Contains(Owner));

        private static void Install(BoundRun run, IReadOnlyList<ModuleRow> table, IDictionary<string, string> env, params ModuleId[] ids)
        {
            BoundKit.BuildData(out var rows, out var layout);
            var o = new TestOverrides { Environment = n => env.TryGetValue(n, out var v) ? v : null, Transpilers = rows, Layout = layout, Dll = "g9", Build = "g9" };
            ModuleHost.InstallForTest(table, ids, run.Sink, o);
        }

        // the failed install leaves nothing: no patch of the owner, no HookHub record of row 16, the part not Ready
        private static void NothingLeft(BoundRun run, string expectedError)
        {
            string error = global::ShrineLateDeathPatch.InitializationError ?? "";
            run.Check("part16-state", !global::ShrineLateDeathPatch.Ready && error == expectedError, "Ready=" + global::ShrineLateDeathPatch.Ready + " error=[" + error + "], expected [" + expectedError + "]");
            run.Check("part16-nothing-patched", !OwnerLeft(), "a patch of " + Owner + " is left");
            var records = HookHub.InstallLines().Where(l => l.StartsWith("16\t", StringComparison.Ordinal)).ToList();
            run.Check("part16-nothing-journaled", records.Count == 0, string.Join(" | ", records));
            run.Check("part16-no-transpiler-decision", run.Hub().All(l => !l.StartsWith("CoopShrineDeathFix transpiler ", StringComparison.Ordinal)), string.Join(" | ", run.Hub()));
        }

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            switch (mode)
            {
                case "guards":
                    Guards(run);
                    break;
                case "gameinit":
                    try
                    {
                        Install(run, ModuleTable.Rows, new Dictionary<string, string>(), ModuleId.ShrineDeath);
                        run.One("deferred-line", "^CoopShrineDeathFix 0\\.1\\.0-candidate deferred to game init$");
                        run.Check("deferred-state", ModuleHost.StateOf(ModuleId.ShrineDeath) == ModuleState.Deferred && ModuleHost.Present(ModuleId.ShrineDeath), "state " + ModuleHost.StateOf(ModuleId.ShrineDeath));
                        run.Check("initialize-installs-nothing", !global::ShrineLateDeathPatch.Ready && global::ShrineLateDeathPatch.InitializationError == null && !OwnerLeft(), "the entry's Initialize ran the installer");
                        ModuleHost.GameInit();
                        run.One("gameinit-line", "^game init: deferred=1$");
                        run.One("gameinit-failed-line", "^CoopShrineDeathFix failed at game init: Exact companion required: ShrineReplicaPatch; rollback complete \\(0/0 steps\\)$");
                        run.Check("gameinit-state", ModuleHost.StateOf(ModuleId.ShrineDeath) == ModuleState.Failed && !ModuleHost.Present(ModuleId.ShrineDeath), "state " + ModuleHost.StateOf(ModuleId.ShrineDeath));
                        NothingLeft(run, "Exact companion required: ShrineReplicaPatch");
                        ModuleHost.GameInit();
                        run.One("gameinit-again-line", "^game init again: ignored$");
                    }
                    finally
                    {
                        ModuleHost.ResetForTest();
                    }

                    break;
                case "csf-absent":
                    var published = typeof(global::ShrineReplicaPatch).GetField("Published", BindingFlags.NonPublic | BindingFlags.Static)!;
                    try
                    {
                        // row 17 a stand-in: Present (Installed) without the real install, which needs CoopSyncFixes too
                        var table = ModuleTable.Rows.Select(r => r.Id == ModuleId.Shrine ? r.WithCreate(_ => new ModuleInstance(new object(), () => { })) : r).ToList();
                        Install(run, table, new Dictionary<string, string>(), ModuleId.ShrineDeath, ModuleId.Shrine);
                        run.One("standin-17-line", "^CoopShrineFix 0\\.1\\.0-candidate installed in \\d+ ms: harmony=0 transpilers=0 hooks=0 adopted=0$");
                        published.SetValue(null, true);
                        run.Check("companion-17-ready", global::ShrineReplicaPatch.Ready && !global::ShrineReplicaPatch.Disabled && ModuleHost.Present(ModuleId.Shrine), "part 17 stand-in not present and ready");
                        run.Check("csf-absent", !ModuleHost.Present(ModuleId.SyncFixes) && ModuleHost.StateOf(ModuleId.SyncFixes) == ModuleState.NotBuilt,
                                  "CoopSyncFixes is " + ModuleHost.StateOf(ModuleId.SyncFixes));
                        ModuleHost.GameInit();
                        run.One("gameinit-line", "^game init: deferred=1$");
                        run.One("gameinit-failed-line", "^CoopShrineDeathFix failed at game init: Exact companion required: CoopSyncFixes; rollback complete \\(0/0 steps\\)$");
                        run.Check("gameinit-state", ModuleHost.StateOf(ModuleId.ShrineDeath) == ModuleState.Failed, "state " + ModuleHost.StateOf(ModuleId.ShrineDeath));
                        NothingLeft(run, "Exact companion required: CoopSyncFixes");
                    }
                    finally
                    {
                        published.SetValue(null, false);
                        ModuleHost.ResetForTest();
                    }

                    break;
                case "companion-not-ready":
                case "companion-disabled":
                    var readyField = typeof(global::ShrineReplicaPatch).GetField("Published", BindingFlags.NonPublic | BindingFlags.Static)!;
                    var disabledSetter = typeof(global::ShrineReplicaPatch).GetProperty("Disabled", BindingFlags.Public | BindingFlags.Static)!.GetSetMethod(true)!;
                    bool disabled = mode == "companion-disabled";
                    try
                    {
                        // row 17 a stand-in, Present (Installed) without the real install; not Ready, or Ready and Disabled
                        var table = ModuleTable.Rows.Select(r => r.Id == ModuleId.Shrine ? r.WithCreate(_ => new ModuleInstance(new object(), () => { })) : r).ToList();
                        Install(run, table, new Dictionary<string, string>(), ModuleId.ShrineDeath, ModuleId.Shrine);
                        run.One("standin-17-line", "^CoopShrineFix 0\\.1\\.0-candidate installed in \\d+ ms: harmony=0 transpilers=0 hooks=0 adopted=0$");
                        if (disabled)
                        {
                            readyField.SetValue(null, true);
                            disabledSetter.Invoke(null, new object[] { true });
                        }

                        run.Check("companion-17-" + (disabled ? "disabled" : "not-ready"),
                                  ModuleHost.Present(ModuleId.Shrine) && global::ShrineReplicaPatch.Ready == disabled && global::ShrineReplicaPatch.Disabled == disabled,
                                  "part 17 stand-in present " + ModuleHost.Present(ModuleId.Shrine) + " Ready " + global::ShrineReplicaPatch.Ready + " Disabled " + global::ShrineReplicaPatch.Disabled);
                        ModuleHost.GameInit();
                        run.One("gameinit-line", "^game init: deferred=1$");
                        run.One("gameinit-failed-line", "^CoopShrineDeathFix failed at game init: Enabled companion required: ShrineReplicaPatch; rollback complete \\(0/0 steps\\)$");
                        run.Check("gameinit-state", ModuleHost.StateOf(ModuleId.ShrineDeath) == ModuleState.Failed && !ModuleHost.Present(ModuleId.ShrineDeath), "state " + ModuleHost.StateOf(ModuleId.ShrineDeath));
                        NothingLeft(run, "Enabled companion required: ShrineReplicaPatch");
                    }
                    finally
                    {
                        readyField.SetValue(null, false);
                        disabledSetter.Invoke(null, new object[] { false });
                        ModuleHost.ResetForTest();
                    }

                    break;
                case "companion-11-not-ready":
                case "companion-11-disabled":
                    var p17Published = typeof(global::ShrineReplicaPatch).GetField("Published", BindingFlags.NonPublic | BindingFlags.Static)!;
                    var p11Ready = typeof(global::MobRegistrationPatch).GetField("IsReady", BindingFlags.NonPublic | BindingFlags.Static)!;
                    var p11Disabled = typeof(global::MobRegistrationPatch).GetProperty("Disabled", BindingFlags.Public | BindingFlags.Static)!.GetSetMethod(true)!;
                    bool disabled11 = mode == "companion-11-disabled";
                    try
                    {
                        // rows 16, 17, 19 and 11; rows 17, 19 (a frame row) and 11 are stand-ins, Present (Installed) without their real installs
                        var table = ModuleTable.Rows.Select(r => r.Id == ModuleId.Shrine || r.Id == ModuleId.MobRegistration ? r.WithCreate(_ => new ModuleInstance(new object(), () => { }))
                                                               : r.Id == ModuleId.SyncFixes ? r.WithCreate(_ => new ModuleInstance(new object(), () => { }, _ => { })) : r).ToList();
                        Install(run, table, new Dictionary<string, string>(), ModuleId.MobRegistration, ModuleId.ShrineDeath, ModuleId.Shrine, ModuleId.SyncFixes);
                        run.One("standin-11-line", "^CoopMobRegistrationFix [^ ]+ installed in \\d+ ms: harmony=0 transpilers=0 hooks=0 adopted=0$");
                        run.One("standin-17-line", "^CoopShrineFix 0\\.1\\.0-candidate installed in \\d+ ms: harmony=0 transpilers=0 hooks=0 adopted=0$");
                        run.One("standin-19-line", "^CoopSyncFixes [^ ]+ installed in \\d+ ms: harmony=0 transpilers=0 hooks=0 adopted=0$");
                        p17Published.SetValue(null, true);
                        if (disabled11)
                        {
                            p11Ready.SetValue(null, true);
                            p11Disabled.Invoke(null, new object[] { true });
                        }

                        run.Check("companions-17-19-present", global::ShrineReplicaPatch.Ready && !global::ShrineReplicaPatch.Disabled && ModuleHost.Present(ModuleId.Shrine) && ModuleHost.Present(ModuleId.SyncFixes),
                                  "part 17 Ready " + global::ShrineReplicaPatch.Ready + ", CoopSyncFixes present " + ModuleHost.Present(ModuleId.SyncFixes));
                        run.Check("companion-11-" + (disabled11 ? "disabled" : "not-ready"),
                                  ModuleHost.Present(ModuleId.MobRegistration) && global::MobRegistrationPatch.Ready == disabled11 && global::MobRegistrationPatch.Disabled == disabled11,
                                  "part 11 stand-in present " + ModuleHost.Present(ModuleId.MobRegistration) + " Ready " + global::MobRegistrationPatch.Ready + " Disabled " + global::MobRegistrationPatch.Disabled);
                        ModuleHost.GameInit();
                        run.One("gameinit-line", "^game init: deferred=1$");
                        run.One("gameinit-failed-line", "^CoopShrineDeathFix failed at game init: Enabled companion required: MobRegistrationPatch; rollback complete \\(0/0 steps\\)$");
                        run.Check("gameinit-state", ModuleHost.StateOf(ModuleId.ShrineDeath) == ModuleState.Failed && !ModuleHost.Present(ModuleId.ShrineDeath), "state " + ModuleHost.StateOf(ModuleId.ShrineDeath));
                        NothingLeft(run, "Enabled companion required: MobRegistrationPatch");
                    }
                    finally
                    {
                        p17Published.SetValue(null, false);
                        p11Ready.SetValue(null, false);
                        p11Disabled.Invoke(null, new object[] { false });
                        ModuleHost.ResetForTest();
                    }

                    break;
                case "switched-off":
                    foreach (var (name, canonical) in new[] { ("TC_SHRINE_DEATH_DISABLE", (string?)null), ("COOP_PACK_SHRINE_DEATH_DISABLE", "TC_SHRINE_DEATH_DISABLE") })
                    {
                        try
                        {
                            var sink = run.Sink.Lines.Count;
                            Install(run, ModuleTable.Rows, new Dictionary<string, string> { [name] = "1" }, ModuleId.ShrineDeath);
                            run.One("off-line-" + name, "^CoopShrineDeathFix switched off by " + name + (canonical == null ? "" : " \\(alias of " + canonical + "\\)") + "$");
                            run.Check("off-state-" + name, ModuleHost.StateOf(ModuleId.ShrineDeath) == ModuleState.Off && !ModuleHost.Present(ModuleId.ShrineDeath), "state " + ModuleHost.StateOf(ModuleId.ShrineDeath));
                            ModuleHost.GameInit();
                            run.Check("off-gameinit-" + name, run.Sink.Lines.Skip(sink).Count(l => l.EndsWith("game init: deferred=0", StringComparison.Ordinal)) == 1, "game init line");
                            run.Check("off-never-ran-" + name, !global::ShrineLateDeathPatch.Ready && global::ShrineLateDeathPatch.InitializationError == null && !OwnerLeft(), "the part's installer ran");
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

        // Alpha2's GuardChecks throws at its first failed check (Require); its checks dictionary holds every check that ran
        private static void Guards(BoundRun run)
        {
            object? result = null;
            string? thrown = null;
            try
            {
                result = global::GuardChecks.Run();
            }
            catch (Exception e)
            {
                thrown = e.GetType().Name + ": " + e.Message;
            }

            var checks = (Dictionary<string, bool>)typeof(global::GuardChecks).GetField("Checks", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            foreach (var kv in checks)
                run.Check("guard " + Ascii(kv.Key), kv.Value, "failed");
            int count = result == null ? -1 : (int)result.GetType().GetProperty("count")!.GetValue(result)!;
            string verdict = result == null ? "-" : (string)result.GetType().GetProperty("result")!.GetValue(result)!;
            run.Check("guards-alpha2-count", thrown == null && verdict == "PASS" && count == 34 && checks.Count == 34, "result " + verdict + " count " + count + " (Alpha2: PASS, 34)" + (thrown == null ? "" : "; threw " + thrown));
        }

        // a check name as an ASCII result line ("invalid frame " + double.PositiveInfinity prints the infinity sign)
        private static string Ascii(string s) => new string(s.Select(c => c < 128 ? c : '?').ToArray()).Replace("?", "inf");
    }
}
