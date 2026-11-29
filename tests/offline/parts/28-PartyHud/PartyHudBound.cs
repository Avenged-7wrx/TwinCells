// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.PartyHud (M1 batch B8b; tests-matrix 1.2 row 28; the later row PartyHud.install moved in). It replaces
// the Alpha2 driver CoopPartyHud/Test-Install.ps1 (pack suite snapshot; it loaded the audit host's DCCM host assemblies,
// GameProxy, the base release 378BE6B0, the part DLL and the QA probe into a fresh pwsh and ran CoopPartyHudPatch.Install by
// reflection), without the binary and IL pins: here the part is CoopPartyHudPatch inside the built TwinCells.dll, installed
// as module 28 through ModuleHost.InstallForTest, and each mode is one G9 child process with TwinCells.dll and the pinned
// DCCM host files of RefDir (no audit host copy).
// Modes:
//   install   Test-Install's checks in its order: the switch as asked, the per-part GameProxy check (M1: VerifySymbolic is
//             deleted, class PROXYV and D-M1-12; the check asserts it is gone), the install (M1: the module line and no
//             InitializationError; RequireExactBinaries and the 18 IL pins are deleted, class PIN), the five patches by owner
//             (DrawPartyChip and KingLifeUpdate unpatched), Ready and Running, the symbolic field (M1: "core", D-M1-12, where
//             Alpha2 checked a 64-hex pin), the HandleLine prefix on four lines (two CPHUD1 lines consumed, two others passed),
//             the snapshot, the patched originals on a game-free LifeSlot (UpdateSlotLabel, UpdateLifeBar store their Last*
//             values) with no fault, then the first fault switches the part off. Not ported: the seven checks of the QA probe's
//             label fixture (CoopPartyHudProbe.dll, a test-only module the harness lane H2 rebuilds; they test the probe's
//             Priority.First prefix, not the part). M1 additions: the gate built in row 28's call (checklist K6) with its
//             policy, five installed records and the rollback through HookHub (5/5 steps), nothing left;
//   disabled  the same with COOP_PARTY_HUD_DISABLE=1 (set by this driver in its own child process, as Test-Install -Disabled
//             did in its child): nothing patched, Disabled set, not Ready, not Running; M1: the module line installed with
//             harmony=0.
// install patches with HarmonyX and runs in the child's default context (G9.ps1 $DefaultContext); disabled patches nothing.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TwinCells.Platform;
using MultiplayerUI = DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI;

namespace TwinCells.Tests.Parts.Bound
{
    public static class PartyHudBound
    {
        private const string Owner = "CoopPartyHud.Panel.20261112";
        private const string Switch = "COOP_PARTY_HUD_DISABLE";
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        private static (int Pre, int Post, int Other) Count(MethodBase m)
        {
            var info = Harmony.GetPatchInfo(m);
            if (info == null)
                return (0, 0, 0);
            return (info.Prefixes.Count(p => p.owner == Owner), info.Postfixes.Count(p => p.owner == Owner),
                    info.Transpilers.Count(p => p.owner == Owner) + info.Finalizers.Count(p => p.owner == Owner));
        }

        private static MethodBase Declared(Type t, string name) => t.GetMethods(All).Single(m => m.Name == name);

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            if (mode != "install" && mode != "disabled")
                throw new ArgumentException("unknown mode " + mode);
            bool disabled = mode == "disabled";
            string? saved = Environment.GetEnvironmentVariable(Switch);
            var ui = typeof(MultiplayerUI);
            var targets = new (string Key, MethodBase Method, string Want)[]
            {
                ("initkingLife", Declared(ui, "initkingLife"), "post"), ("UpdateSlotLabel", Declared(ui, "UpdateSlotLabel"), "pre"),
                ("UpdateLifeBar", Declared(ui, "UpdateLifeBar"), "post"), ("HandleLine", Declared(typeof(NetNode), "HandleLine"), "pre"),
                ("OnFrameUpdate", Declared(typeof(DeadCellsMultiplayerMod.ModEntry), "OnFrameUpdate"), "post"),
                ("DrawPartyChip", Declared(ui, "DrawPartyChip"), "none"), ("KingLifeUpdate", Declared(ui, "KingLifeUpdate"), "none"),
            };
            bool installed = false;
            try
            {
                Environment.SetEnvironmentVariable(Switch, disabled ? "1" : null);
                run.Check("env-disabled-as-asked", (Environment.GetEnvironmentVariable(Switch) == "1") == disabled, "COOP_PARTY_HUD_DISABLE " + Environment.GetEnvironmentVariable(Switch));
                run.Check("verify-symbolic-deleted", typeof(global::CoopPartyHudPins).GetMethod("VerifySymbolic", All) == null && typeof(global::CoopPartyHudPins).GetMethod("RequireExactBinaries", All) == null,
                          "CoopPartyHudPins.VerifySymbolic and RequireExactBinaries are gone (M1 PROXYV, PIN)");
                BoundKit.Install(run, new Dictionary<string, string>(), ModuleId.PartyHud);
                installed = !disabled;
                run.Check("install-no-throw", ModuleHost.StateOf(ModuleId.PartyHud) == ModuleState.Installed && global::CoopPartyHudPatch.InitializationError == null,
                          "state " + ModuleHost.StateOf(ModuleId.PartyHud) + " error " + global::CoopPartyHudPatch.InitializationError);
                foreach (var t in targets)
                {
                    var (pre, post, other) = Count(t.Method);
                    string want = disabled ? "none" : t.Want;
                    bool ok = other == 0 && (want == "pre" ? pre == 1 && post == 0 : want == "post" ? pre == 0 && post == 1 : pre == 0 && post == 0);
                    run.Check("patch:" + t.Key, ok, "pre=" + pre + " post=" + post + " other=" + other + ", want " + want);
                }
                if (disabled)
                {
                    run.Check("disabled-flag", global::CoopPartyHudPatch.Disabled && !global::CoopPartyHudPatch.Ready && !global::CoopPartyHudPatch.Running,
                              "Disabled=" + global::CoopPartyHudPatch.Disabled + " Ready=" + global::CoopPartyHudPatch.Ready + " Running=" + global::CoopPartyHudPatch.Running);
                    run.One("m1-module-line", "^CoopPartyHud 0\\.2\\.0-alpha installed in \\d+ ms: harmony=0 transpilers=0 hooks=0 adopted=0$");
                    return run.Lines;
                }
                run.Check("ready-running", global::CoopPartyHudPatch.Ready && global::CoopPartyHudPatch.Running && !global::CoopPartyHudPatch.Disabled,
                          "Ready=" + global::CoopPartyHudPatch.Ready + " Running=" + global::CoopPartyHudPatch.Running + " Disabled=" + global::CoopPartyHudPatch.Disabled);
                var snap = global::CoopPartyHudPatch.Snapshot();
                run.Check("symbolic-pin-core", (snap["symbolicPin"] as string) == "core", "snapshot symbolicPin " + snap["symbolicPin"] + " (D-M1-12: core)");
                // HandleLine prefix: CPHUD1 lines are consumed (return false, result true, forwardLine null), others pass through
                var pre0 = typeof(global::CoopPartyHudWire).GetMethod("BeforeHandleLine", BindingFlags.NonPublic | BindingFlags.Static)!;
                foreach (var (line, passes) in new[] { ("CPHUD1|S|2|7|4|3", false), ("CPHUD1|garbage", false), ("HP|1|2|3", true), ("CPTG1|C|2", true) })
                {
                    var args = new object?[] { null, line, (int?)2, "keep", false, true };
                    var ret = (bool)pre0.Invoke(null, args)!;
                    bool ok = passes ? ret && (string?)args[3] == "keep" : !ret && (bool)args[4]! && args[3] == null;
                    run.Check("prefix:" + line, ok, "returned " + ret + " forwardLine " + (args[3] ?? "null") + " result " + args[4]);
                }
                snap = global::CoopPartyHudPatch.Snapshot();
                run.Check("snapshot", snap["ready"] is true && snap["tripped"] is false && (snap["symbolicPin"] as string) == "core",
                          "ready " + snap["ready"] + " tripped " + snap["tripped"] + " symbolicPin " + snap["symbolicPin"]);
                // the patched originals still run their own body on a LifeSlot without game objects (no LifeBar, Container, LabelBox
                // or texts): UpdateSlotLabel's prefix never skips, UpdateLifeBar's postfix runs after the original's Last* stores
                var slot = new MultiplayerUI.LifeSlot(0, null!, null!, null!);
                MultiplayerUI.UpdateSlotLabel(slot, "A very long Steam nickname of 32c");
                MultiplayerUI.UpdateLifeBar(slot, 245, 310, 245, 0, 0);
                run.Check("original-lifebar-ran", slot.LastLife == 245 && slot.LastMaxLife == 310, "LastLife " + slot.LastLife + " LastMaxLife " + slot.LastMaxLife);
                run.Check("patched-calls-no-fault", global::CoopPartyHudPatch.Running && (long)global::CoopPartyHudPatch.Snapshot()["faults"] == 0, "faults " + global::CoopPartyHudPatch.Snapshot()["faults"]);
                // checklist K6: the gate is built in row 28's call, with the PartyHud policy (1/1)
                var gate = global::CoopPartyHudPatch.Gate;
                run.Check("m1-gate-built-in-row-28", gate.Module == 28 && gate.Owner == "CoopPartyHudPatch.Gate" && gate.Policy.Name == "PartyHud",
                          "module " + gate.Module.ToString(CultureInfo.InvariantCulture) + " owner " + gate.Owner + " policy " + gate.Policy);
                run.One("m1-module-line", "^CoopPartyHud 0\\.2\\.0-alpha installed in \\d+ ms: harmony=5 transpilers=0 hooks=0 adopted=0$");
                var records = HookHub.InstallLines().Where(l => l.StartsWith("28\t", StringComparison.Ordinal)).ToList();
                run.Check("m1-records", records.Count == 5 && records.All(l => l.Contains("\tinstalled\t", StringComparison.Ordinal)), string.Join(" | ", records));
                // the first fault switches the part off for the session (CoopPartyHudRules: 1 consecutive / 1 total)
                global::CoopPartyHudPatch.Fault("offline test", new Exception("test fault"));
                run.Check("fault-trips", !global::CoopPartyHudPatch.Running, "Running=" + global::CoopPartyHudPatch.Running);
                snap = global::CoopPartyHudPatch.Snapshot();
                run.Check("snapshot-tripped", snap["tripped"] is true && (snap["trippedBy"] as string) == "offline test" && (long)snap["faults"] == 1,
                          "tripped " + snap["tripped"] + " trippedBy " + snap["trippedBy"] + " faults " + snap["faults"]);
            }
            finally
            {
                Environment.SetEnvironmentVariable(Switch, saved);
                if (installed)
                {
                    var rb = HookHub.Rollback(ModuleId.PartyHud);
                    run.Check("m1-rollback", rb.Complete && rb.Steps == 5 && rb.Done == 5, rb.Text);
                    run.Check("m1-nothing-left", targets.All(t => !BoundKit.Patched(t.Method) || Count(t.Method) == (0, 0, 0)),
                              "patches of " + Owner + " left: " + string.Join(", ", targets.Where(t => Count(t.Method) != (0, 0, 0)).Select(t => t.Key)));
                }
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }
    }
}
