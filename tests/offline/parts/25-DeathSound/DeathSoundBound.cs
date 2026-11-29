// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.DeathSound (M1 B9 fixes round 1; verifier finding "part 25: the X1 Present condition, the inner kill
// switch and Priority.Last have no offline behaviour test", and B9b's residual "part 25's 0Harmony check has no behaviour test
// under the FileMatches seam"; tests-matrix 1.2 row 25 has the rules suite rules.DeathSound, this suite is added on top of it,
// as bound.Load was for part 9). Part 25 (CoopDeathSoundFix) offline: its install fails at its first native subscription (the
// GameProxy add accessor needs the HashLink VM), after Bind and its three Harmony patches (G10 install-once), so these modes
// stop before any patch and run collectible:
//   x1         migration design 2.3 X1 ("typed + Present"): Bind reads part 16 only while row 16 is present
//              (`ModuleHost.Present(ModuleId.ShrineDeath)?typeof(ShrineLateDeathPatch):null`, DeathSoundPatch.cs:196, SRC's
//              Companion through PackParts.FindType). Bind is public and patches nothing (SRC: "also run offline by
//              Test-Offline.ps1"); it runs three times: row 16 switched off (TC_SHRINE_DEATH_DISABLE: no receipts bound),
//              row 16 deferred (present: bound, as in Alpha2 and G10 install-once) and row 16 failed at game init (no part
//              17: not present, no receipts bound). CoopSyncFixes is absent (row 19 not built): no snapshot fence. The
//              FileMatches seam answers true for 0Harmony.dll, the one file Bind asks for.
//   killswitch the part's inner switch COOP_DEATH_SOUND_DISABLE=1 (DeathSoundRules.KillSwitch, read from the process
//              environment at install, so this driver sets it): Install binds nothing and patches nothing, the part is ready
//              and disabled, the module line says installed ... harmony=0.
//   fm         the FileMatches seam answers false for 0Harmony.dll: Bind's converted check (D-M1-08, DeathSoundPatch.cs:155)
//              throws SRC's text before any patch; the module fails with it and a rollback of 0 steps.
// Priority.Last of BeforeDeathHook (DeathSoundPatch.PatchManaged) is not observable offline (the install's own catch undoes
// the patches at the native subscription); G-PARITY's hash-pinned rows check it.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class DeathSoundBound
    {
        private const string Owner = "CoopDeathSoundFix.NetworkDeathSound.20261112";
        private const string MsType = "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization";

        // the two Harmony targets of part 25 (SRC DeathSoundPatch.cs PatchManaged): none may carry its owner in these modes
        private static MethodBase[] Targets() => new[] { BoundKit.Legacy(MsType, "RunWithAuthoritativeClientMobDie"), BoundKit.Legacy(MsType, "Hook_Mob_onDie") };

        private static void Install(BoundRun run, IDictionary<string, string> env, Func<string, bool> fileMatches, params ModuleId[] ids)
        {
            BoundKit.BuildData(out var rows, out var layout);
            var o = new TestOverrides { Environment = n => env.TryGetValue(n, out var v) ? v : null, Transpilers = rows, Layout = layout, Dll = "g9", Build = "g9", FileMatches = fileMatches };
            ModuleHost.InstallForTest(ModuleTable.Rows, ids, run.Sink, o);
        }

        private static void NothingPatched(BoundRun run, string tag)
        {
            run.Check(tag + "-nothing-patched", Targets().All(t => !BoundKit.Owners(t, "prefix").Concat(BoundKit.Owners(t, "finalizer")).Contains(Owner)), "a patch of " + Owner + " is left");
            var records = HookHub.InstallLines().Where(l => l.StartsWith("25\t", StringComparison.Ordinal)).ToList();
            run.Check(tag + "-nothing-journaled", records.Count == 0, string.Join(" | ", records));
        }

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            var asked = new List<string>();
            switch (mode)
            {
                case "x1":
                    try
                    {
                        Func<string, bool> match = n => { asked.Add(n); return true; };
                        // row 16 switched off: not present, so Bind binds no receipts
                        Install(run, new Dictionary<string, string> { ["TC_SHRINE_DEATH_DISABLE"] = "1" }, match, ModuleId.ShrineDeath);
                        run.One("x1-off-line", "^CoopShrineDeathFix switched off by TC_SHRINE_DEATH_DISABLE$");
                        global::DeathSoundPatch.Bind();
                        run.Check("x1-off-not-bound", ModuleHost.StateOf(ModuleId.ShrineDeath) == ModuleState.Off && !global::DeathSoundPatch.ShrineReceiptsBound,
                                  "ShrineReceiptsBound=" + global::DeathSoundPatch.ShrineReceiptsBound + " with row 16 " + ModuleHost.StateOf(ModuleId.ShrineDeath));
                        run.Check("x1-off-no-fence", !global::DeathSoundPatch.SnapshotFenceBound && global::DeathSoundPatch.ProxyFingerprint == "core",
                                  "SnapshotFenceBound=" + global::DeathSoundPatch.SnapshotFenceBound + " proxy=" + global::DeathSoundPatch.ProxyFingerprint);
                        // row 16 deferred (present at row 25's install, as in Alpha2): Bind binds part 16's receipts
                        Install(run, new Dictionary<string, string>(), match, ModuleId.ShrineDeath);
                        run.One("x1-deferred-line", "^CoopShrineDeathFix 0\\.1\\.0-candidate deferred to game init$");
                        global::DeathSoundPatch.Bind();
                        run.Check("x1-deferred-bound", ModuleHost.Present(ModuleId.ShrineDeath) && global::DeathSoundPatch.ShrineReceiptsBound,
                                  "ShrineReceiptsBound=" + global::DeathSoundPatch.ShrineReceiptsBound + " with row 16 " + ModuleHost.StateOf(ModuleId.ShrineDeath));
                        // row 16 failed at game init (part 17 is not present): not present, no receipts bound
                        ModuleHost.GameInit();
                        run.One("x1-failed-line", "^CoopShrineDeathFix failed at game init: Exact companion required: ShrineReplicaPatch; rollback complete \\(0/0 steps\\)$");
                        global::DeathSoundPatch.Bind();
                        run.Check("x1-failed-not-bound", ModuleHost.StateOf(ModuleId.ShrineDeath) == ModuleState.Failed && !global::DeathSoundPatch.ShrineReceiptsBound,
                                  "ShrineReceiptsBound=" + global::DeathSoundPatch.ShrineReceiptsBound + " with row 16 " + ModuleHost.StateOf(ModuleId.ShrineDeath));
                        run.Check("x1-files-asked", string.Join(",", asked) == "0Harmony.dll,0Harmony.dll,0Harmony.dll", "asked [" + string.Join(",", asked) + "], expected 0Harmony.dll once per Bind");
                        NothingPatched(run, "x1");
                    }
                    finally
                    {
                        ModuleHost.ResetForTest();
                    }

                    break;
                case "killswitch":
                    string? saved = Environment.GetEnvironmentVariable(global::DeathSoundRules.KillSwitch);
                    try
                    {
                        Environment.SetEnvironmentVariable(global::DeathSoundRules.KillSwitch, "1");
                        Install(run, new Dictionary<string, string>(), n => { asked.Add(n); return true; }, ModuleId.DeathSound);
                        run.One("killswitch-line", "^CoopDeathSoundFix 0\\.2\\.0-alpha installed in \\d+ ms: harmony=0 transpilers=0 hooks=0 adopted=0$");
                        run.Check("killswitch-state", global::DeathSoundPatch.Disabled && global::DeathSoundPatch.ReadyToRun && global::DeathSoundPatch.InitializationError == null &&
                                                      ModuleHost.StateOf(ModuleId.DeathSound) == ModuleState.Installed,
                                  "Disabled=" + global::DeathSoundPatch.Disabled + " ReadyToRun=" + global::DeathSoundPatch.ReadyToRun + " error=[" + global::DeathSoundPatch.InitializationError + "] state " + ModuleHost.StateOf(ModuleId.DeathSound));
                        run.Check("killswitch-nothing-bound", asked.Count == 0 && !global::DeathSoundPatch.ShrineReceiptsBound && !global::DeathSoundPatch.SnapshotFenceBound && global::DeathSoundPatch.ProxyFingerprint == null,
                                  "Bind ran: asked [" + string.Join(",", asked) + "] proxy=" + global::DeathSoundPatch.ProxyFingerprint);
                        NothingPatched(run, "killswitch");
                    }
                    finally
                    {
                        Environment.SetEnvironmentVariable(global::DeathSoundRules.KillSwitch, saved);
                        ModuleHost.ResetForTest();
                    }

                    break;
                case "fm":
                    try
                    {
                        Install(run, new Dictionary<string, string>(), n => { asked.Add(n); return n != "0Harmony.dll"; }, ModuleId.DeathSound);
                        run.One("fm-line", "^CoopDeathSoundFix 0\\.2\\.0-alpha failed: Pinned HarmonyX 2\\.16\\.1 file changed; rollback complete \\(0/0 steps\\)$");
                        string error = global::DeathSoundPatch.InitializationError ?? "";
                        run.Check("fm-state", !global::DeathSoundPatch.ReadyToRun && !global::DeathSoundPatch.Disabled && error == "Pinned HarmonyX 2.16.1 file changed" &&
                                              ModuleHost.StateOf(ModuleId.DeathSound) == ModuleState.Failed,
                                  "ReadyToRun=" + global::DeathSoundPatch.ReadyToRun + " error=[" + error + "] state " + ModuleHost.StateOf(ModuleId.DeathSound));
                        run.Check("fm-files-asked", string.Join(",", asked) == "0Harmony.dll", "asked [" + string.Join(",", asked) + "], expected [0Harmony.dll]");
                        NothingPatched(run, "fm");
                    }
                    finally
                    {
                        ModuleHost.ResetForTest();
                    }

                    break;
                default:
                    throw new ArgumentException("unknown mode " + mode);
            }

            return run.Lines;
        }
    }
}
