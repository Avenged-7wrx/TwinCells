// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.BossOutro (M1 batch B7a; tests-matrix 1.2 row 21; the later row BossOutro.bind moved in). It replaces
// the Alpha2 driver CoopBossOutroFix/Test-Bind.ps1 (C38258BF... pack suite snapshot; it loaded the audit host's DCCM host
// assemblies, GameProxy, the base release 378BE6B0 and the part DLL into its pwsh and ran the part's own install steps by
// reflection), without its IL-pin step: here the part is BossOutroPatch inside the built TwinCells.dll, and each mode is one
// G9 child process with TwinCells.dll and the pinned DCCM host files of RefDir (no audit host copy).
// Modes:
//   bind    Test-Bind's steps in its order, by reflection on BossOutroPatch: VerifyFiles (M1: only the HarmonyX file check,
//           through EnvironmentPins.FileMatches; the base and hlboot pins are deleted), ValidateProxy (M1: deleted, class
//           PROXYV and D-M1-12; the step now asserts it is gone), Bind (the delegates and fields; M1: the 14 IL pins are
//           deleted, so the step asserts that the IlPins table is gone instead of counting it), BindHook (the event, the
//           handler/orig ABI and the DynamicMethod adapter; M1: the add_/remove_ f@11626 accessor check is deleted), the three
//           Harmony patches under the private owner CoopBossOutroFix.BindCheck (prefixes on ShouldProcessClientVisualState
//           and TryQueueClientMobAttack, finalizer on RunWithAuthoritativeClientMobDie), the three patched calls with null
//           arguments (the guard is unarmed; the originals return at their first branch), no fault, and the unpatch. As in
//           Alpha2 the native hook is not added (that needs the running game);
//   module  the real module through ModuleHost.InstallForTest: its three Harmony patches are made through HookHub, then the
//           native subscription Hook_Behemoth.tryToPreventDeath cannot be made offline (GameProxy's add accessor needs the
//           HashLink VM, as part 14's does), so the part's own catch removes the handler (that fails the same way: the "hook
//           rollback" text, which only a failure at or after HookHub.AddEvent reaches, since hookAdded is set just before it)
//           and undoes the three patches through HookHub.Unpatch; the module line is failed with rollback complete (3/3
//           steps), nothing is left, the verdict field prints core (D-M1-12) and the gate was built in row 21's call (K6).
// Both modes patch with HarmonyX, so both run in the child's default context (G9.ps1 $DefaultContext).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class BossOutroBound
    {
        private const string BindOwner = "CoopBossOutroFix.BindCheck";
        private const string ModuleOwner = "CoopBossOutroFix.Outro.20261112";
        private const BindingFlags S = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static object? Call(string name)
        {
            var m = typeof(global::BossOutroPatch).GetMethod(name, S) ?? throw new MissingMethodException("BossOutroPatch", name);
            try { return m.Invoke(null, null); }
            catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
        }

        private static object? Get(string field) => (typeof(global::BossOutroPatch).GetField(field, S) ?? throw new MissingFieldException("BossOutroPatch", field)).GetValue(null);

        /// <summary>One Test-Bind step: PASS when the body returns, FAIL with the base exception's message when it throws.</summary>
        private static void Step(BoundRun run, string name, Func<string?> body)
        {
            try
            {
                string? why = body();
                run.Check(name, why == null, why ?? string.Empty);
            }
            catch (Exception e)
            {
                run.Check(name, false, e.GetBaseException().GetType().Name + ": " + e.GetBaseException().Message);
            }
        }

        private static object? Invoke(MethodInfo m, params object?[] args)
        {
            try { return m.Invoke(null, args); }
            catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
        }

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            try
            {
                switch (mode)
                {
                    case "bind":
                        Bind(run);
                        break;
                    case "module":
                        Module(run);
                        break;
                    default:
                        throw new ArgumentException("unknown mode " + mode);
                }
            }
            finally
            {
                BoundKit.Unpatch(BindOwner);
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }

        private static void Bind(BoundRun run)
        {
            var p = typeof(global::BossOutroPatch);
            Step(run, "VerifyFiles", () => { Call("VerifyFiles"); return null; });
            Step(run, "ValidateProxy-deleted", () => p.GetMethod("ValidateProxy", S) == null ? null : "BossOutroPatch.ValidateProxy still exists (M1 PROXYV deletes it)");
            Step(run, "Bind", () =>
            {
                Call("Bind");
                if (p.GetField("IlPins", S) != null)
                    return "the IlPins table still exists (M1 PIN deletes it)";
                return Get("_visualTarget") == null || Get("_dieTarget") == null || Get("_attackTarget") == null ? "a target was not bound" : null;
            });
            Step(run, "BindHook", () =>
            {
                Call("BindHook");
                var h = Get("_hookHandler") as Delegate;
                var ev = Get("_hookEvent") as EventInfo;
                if (h == null || ev == null)
                    return "no handler or event";
                return ev.DeclaringType?.FullName == "dc.en.mob.boss.Hook_Behemoth" && ev.Name == "tryToPreventDeath" && ev.EventHandlerType == h.GetType() ? null
                    : "event " + ev.DeclaringType?.FullName + "." + ev.Name + " handler " + h.GetType().FullName;
            });
            var visual = (MethodInfo)Get("_visualTarget")!;
            var die = (MethodInfo)Get("_dieTarget")!;
            var attack = (MethodInfo)Get("_attackTarget")!;
            Step(run, "harmony-patches", () =>
            {
                var harmony = new Harmony(BindOwner);
                harmony.Patch(visual, prefix: new HarmonyMethod(p.GetMethod("BeforeVisualState", S)));
                harmony.Patch(die, finalizer: new HarmonyMethod(p.GetMethod("AfterAuthoritativeDie", S)));
                harmony.Patch(attack, prefix: new HarmonyMethod(p.GetMethod("BeforeQueueAttack", S)));
                var i1 = Harmony.GetPatchInfo(visual);
                var i2 = Harmony.GetPatchInfo(die);
                var i3 = Harmony.GetPatchInfo(attack);
                return i1 != null && i2 != null && i3 != null && i1.Prefixes.Count == 1 && i2.Finalizers.Count == 1 && i3.Prefixes.Count == 1 ? null : "patch counts differ";
            });
            Step(run, "patched-ShouldProcessClientVisualState-null-false", () => { var r = Invoke(visual, new object?[] { null }); return r is bool b && !b ? null : "got " + r; });
            Step(run, "patched-RunWithAuthoritativeClientMobDie-returns", () => { Invoke(die, null, null); return null; });
            Step(run, "patched-TryQueueClientMobAttack-returns", () => { Invoke(attack, null, null, false, null, 0, 0); return null; });
            Step(run, "no-fault", () => global::BossOutroPatch.Faults == 0 ? null : "faults=" + global::BossOutroPatch.Faults);
            Step(run, "unpatch", () =>
            {
                new Harmony(BindOwner).UnpatchSelf();
                return BoundKit.Patched(visual) || BoundKit.Patched(die) || BoundKit.Patched(attack) ? "patches left" : null;
            });
        }

        private static void Module(BoundRun run)
        {
            BoundKit.Install(run, new Dictionary<string, string>(), ModuleId.BossOutro);
            run.One("m1-module-line", "^CoopBossOutroFix 0\\.2\\.0-alpha failed: Object reference not set to an instance of an object\\.; rollback complete \\(3/3 steps\\)$");
            var error = global::BossOutroPatch.InitializationError ?? "";
            run.Check("m1-failure-cause", error.StartsWith("Object reference not set to an instance of an object.", StringComparison.Ordinal) && error.Contains("; hook rollback: ", StringComparison.Ordinal),
                      error + " (not a failure at HookHub.AddEvent: the hook rollback did not run)");
            var lines = HookHub.InstallLines().Where(l => l.StartsWith("21\t", StringComparison.Ordinal)).ToList();
            run.Check("m1-records-undone", lines.Count == 3 && lines.All(l => l.Contains("\tundone\t", StringComparison.Ordinal)) && lines.All(l => !l.Contains("\tnative\t", StringComparison.Ordinal)), string.Join(" | ", lines));
            run.Check("m1-not-present", !ModuleHost.Present(ModuleId.BossOutro) && ModuleHost.StateOf(ModuleId.BossOutro) == ModuleState.Failed, "state " + ModuleHost.StateOf(ModuleId.BossOutro));
            run.Check("m1-part-state", !global::BossOutroPatch.Ready && !global::BossOutroPatch.Disabled && global::BossOutroPatch.ProxyCheck == "core",
                      "Ready=" + global::BossOutroPatch.Ready + " Disabled=" + global::BossOutroPatch.Disabled + " ProxyCheck=" + global::BossOutroPatch.ProxyCheck);
            var targets = new[] { "ShouldProcessClientVisualState", "RunWithAuthoritativeClientMobDie", "TryQueueClientMobAttack" }
                .Select(n => BoundKit.Legacy("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization", n)).ToList();
            run.Check("m1-nothing-left", targets.All(t => !BoundKit.Patched(t)) && Harmony.GetAllPatchedMethods().All(m => BoundKit.Owners(m, "prefix").Concat(BoundKit.Owners(m, "finalizer")).All(o => o != ModuleOwner)),
                      "patches left: " + string.Join(", ", targets.Where(BoundKit.Patched).Select(HookHub.TargetKey)));
            var gate = typeof(global::BossOutroPatch).GetField("Gate", S)?.GetValue(null) as FaultGate;
            run.Check("m1-gate-built-in-row-21", gate != null && gate.Module == 21 && gate.Owner == "BossOutroPatch.Gate", "module " + (gate == null ? "none" : gate.Module.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
    }
}
