// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.BossTarget (M1 batch B7a; tests-matrix 1.2 row 22; the later row BossTarget.glue moved in). It replaces
// the Alpha2 glue group of CoopBossTargetFix (Test-Managed.ps1 -Group glue, Run-Glue.ps1 and CoopBossTargetGlue.cs of the pack
// suite snapshot: they loaded the built part DLL with the audit host's assemblies and the base release 378BE6B0 into a pwsh per
// mode and ran the real CoopBossTargetPatch.Install against them). Here the part is CoopBossTargetPatch inside the built
// TwinCells.dll, each mode is one G9 child process with TwinCells.dll and the pinned DCCM host files of RefDir (no audit host
// copy), and the module is installed through ModuleHost.InstallForTest where the glue called Install. The glue's checks are
// ported in its order, one result line each (CoopBossTargetGlue.cs:62-116); M1 changes: ProxyPinMode prints core (D-M1-12:
// the per-part GameProxy verifier is deleted, the glue expected raw), the dispose prefix BeforeDisposeSlot is called with the
// MethodBase parameter the parts pass adds to a method on two targets (null: the direct sub-slot), and every mode adds its M1
// lines. Modes (the glue's):
//   main        installed: the four patches (exactly once), idempotence, the bodies that must return before any game call;
//               M1: the module line, per-target counting of BeforeDisposeSlot (D-M1-03; project plan:1033 "both must fire until
//               M4": the patched DisposeClientSlot and DisposeClientSlotForSubLevelTransition, called with slot -1 on an
//               uninitialized ModEntry, each count on their own sub-slot of TwinCells.PatchMethods.tsv and the direct sub-slot
//               not), the gate built in row 22's call (checklist K6), and the rollback through HookHub (4/4 steps);
//   killswitch  the part's inner switch COOP_BOSS_TARGET_DISABLE=1 (process environment, read at install, set here as Run-Glue.ps1
//               set it): Install returns, Disabled, nothing patched; M1: the module line says harmony=0;
//   rollback    a foreign prefix under the part's own Harmony id on DisposeClientSlotForSubLevelTransition: the exactly-once
//               check refuses, the part's catch undoes every patch of its id through HookHub.Unpatch (the foreign one too, as
//               in Alpha2), a second Install refuses; M1: the module line (failed, rollback complete).
// main and rollback patch with HarmonyX and run in the child's default context (G9.ps1 $DefaultContext); killswitch patches
// nothing and runs collectible.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class BossTargetBound
    {
        private const string Id = "CoopBossTargetFix.Nemesis.20261112";
        private const string InnerSwitch = "COOP_BOSS_TARGET_DISABLE";
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        private static readonly Type P = typeof(global::CoopBossTargetPatch);

        private static object? Get(string n)
        {
            var pi = P.GetProperty(n, All);
            if (pi != null)
                return pi.GetValue(null);
            return (P.GetField(n, All) ?? throw new MissingMemberException("CoopBossTargetPatch", n)).GetValue(null);
        }

        private static void Set(string n, object v) => (P.GetField(n, All) ?? throw new MissingFieldException("CoopBossTargetPatch", n)).SetValue(null, v);

        /// <summary>Calls a part method; parameters the caller does not give (the parts pass's MethodBase parameter) get null.</summary>
        private static object? Call(string n, params object?[] a)
        {
            var m = P.GetMethod(n, All) ?? throw new MissingMethodException("CoopBossTargetPatch", n);
            var args = new object?[m.GetParameters().Length];
            Array.Copy(a, args, Math.Min(a.Length, args.Length));
            try { return m.Invoke(null, args); }
            catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
        }

        private static Exception? Throws(Action a)
        {
            try { a(); return null; }
            catch (Exception e) { return e; }
        }

        private static int Ours(MethodBase t)
        {
            var i = Harmony.GetPatchInfo(t);
            return i == null ? 0 : i.Prefixes.Concat(i.Postfixes).Concat(i.Transpilers).Concat(i.Finalizers).Count(p => p.owner == Id);
        }

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            if (mode != "main" && mode != "killswitch" && mode != "rollback")
                throw new ArgumentException("unknown mode " + mode);
            var asm = typeof(ModuleHost).Assembly;
            var sync = asm.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization", true)!;
            var entry = asm.GetType("DeadCellsMultiplayerMod.ModEntry", true)!;
            var ghost = asm.GetType("DeadCellsMultiplayerMod.GhostHero", true)!;
            var king = asm.GetType("DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing", true)!;
            var targets = new MethodBase?[]
            {
                sync.GetMethod("TryClearHostMobInvalidPlayerTargets", All), ghost.GetMethod("DisposeKingRuntime", All, null, new[] { king }, null),
                entry.GetMethod("DisposeClientSlot", All, null, new[] { typeof(int), typeof(bool) }, null), entry.GetMethod("DisposeClientSlotForSubLevelTransition", All, null, new[] { typeof(int), typeof(bool) }, null),
            };
            run.Check("targets-resolve", targets.All(t => t != null), "the four target methods resolve in TwinCells.dll's legacy code");
            string? saved = Environment.GetEnvironmentVariable(InnerSwitch);
            bool installed = false;
            try
            {
                if (mode == "killswitch")
                {
                    Environment.SetEnvironmentVariable(InnerSwitch, "1");
                    run.Check("kill-switch-set", Environment.GetEnvironmentVariable(InnerSwitch) == "1", "kill switch set for this mode");
                    BoundKit.Install(run, new Dictionary<string, string>(), ModuleId.BossTarget);
                    run.One("m1-module-line", "^CoopBossTargetFix 0\\.2\\.0-alpha installed in \\d+ ms: harmony=0 transpilers=0 hooks=0 adopted=0$");
                    run.Check("killswitch-state", (bool)Get("Disabled")! && !(bool)Get("Ready")!, "Disabled=" + Get("Disabled") + " Ready=" + Get("Ready"));
                    run.Check("nothing-patched", (int)Get("PatchedTargets")! == 0 && targets.All(t => Ours(t!) == 0), "PatchedTargets=" + Get("PatchedTargets"));
                }
                else if (mode == "rollback")
                {
                    // a foreign prefix under the part's own Harmony id on the last target: its exactly-once check must refuse and the
                    // rollback must unpatch everything with that id
                    var h = new Harmony(Id);
                    h.Patch(targets[3], prefix: new HarmonyMethod(typeof(BossTargetBound).GetMethod(nameof(Foreign), All)));
                    run.Check("foreign-prefix-placed", Ours(targets[3]!) == 1, "foreign prefix placed");
                    BoundKit.Install(run, new Dictionary<string, string>(), ModuleId.BossTarget);
                    var error = (string?)Get("InitializationError") ?? "";
                    run.One("m1-module-line", "^CoopBossTargetFix 0\\.2\\.0-alpha failed: Patch not installed exactly once: DisposeClientSlotForSubLevelTransition; rollback complete \\(4/4 steps\\)$");
                    run.Check("install-refuses", ModuleHost.StateOf(ModuleId.BossTarget) == ModuleState.Failed && error.Contains("exactly once", StringComparison.Ordinal), "state " + ModuleHost.StateOf(ModuleId.BossTarget) + " error " + error);
                    run.Check("not-ready-after-refusal", !(bool)Get("Ready")!, "Ready=false after the refusal");
                    run.Check("error-recorded", error.Contains("exactly once", StringComparison.Ordinal), "InitializationError recorded: " + error);
                    run.Check("rollback-left-nothing", targets.All(t => Ours(t!) == 0), "rollback left no patch with our id on any target (" + string.Join(",", targets.Select(t => Ours(t!))) + ")");
                    var again = Throws(() => Call("Install"));
                    run.Check("second-install-refuses", again != null && again.Message.Contains("Earlier boss target initialization failed", StringComparison.Ordinal), "a second Install refuses: " + again?.Message);
                }
                else
                {
                    BoundKit.Install(run, new Dictionary<string, string>(), ModuleId.BossTarget);
                    installed = true;
                    run.One("m1-module-line", "^CoopBossTargetFix 0\\.2\\.0-alpha installed in \\d+ ms: harmony=4 transpilers=0 hooks=0 adopted=0$");
                    run.Check("install-succeeds", ModuleHost.StateOf(ModuleId.BossTarget) == ModuleState.Installed, "state " + ModuleHost.StateOf(ModuleId.BossTarget) + " error " + Get("InitializationError"));
                    run.Check("ready", (bool)Get("Ready")! && !(bool)Get("Disabled")! && Get("InitializationError") == null, "Ready=true Disabled=false no error");
                    run.Check("proxy-pin-core", (string?)Get("ProxyPinMode") == "core", "ProxyPinMode prints core (D-M1-12): " + Get("ProxyPinMode"));
                    run.Check("four-patched", (int)Get("PatchedTargets")! == 4, "four methods patched");
                    var clearInfo = Harmony.GetPatchInfo(targets[0]);
                    run.Check("clear-one-postfix", clearInfo != null && clearInfo.Postfixes.Count(p => p.owner == Id) == 1 && clearInfo.Prefixes.Count(p => p.owner == Id) == 0, "TryClearHostMobInvalidPlayerTargets: one postfix");
                    run.Check("postfix-is-AfterClear", clearInfo != null && clearInfo.Postfixes.Single(p => p.owner == Id).PatchMethod.Name == "AfterClear", "postfix is AfterClear");
                    foreach (var t in targets.Skip(1))
                    {
                        var i = Harmony.GetPatchInfo(t);
                        run.Check(t!.Name + "-one-prefix", i != null && i.Prefixes.Count(p => p.owner == Id) == 1 && i.Postfixes.Count(p => p.owner == Id) == 0 && i.Transpilers.Count == 0 && i.Finalizers.Count == 0, t.Name + ": one prefix");
                    }
                    run.Check("install-idempotent", Throws(() => Call("Install")) == null && targets.Sum(t => Ours(t!)) == 4, "Install is idempotent");
                    // bodies that must return before any game call
                    long postfix = (long)Get("PostfixCalls")!, off = (long)Get("OffThread")!, faults = (long)Get("Faults")!;
                    run.Check("postfix-null-mob", Throws(() => Call("AfterClear", new object?[] { null })) == null && (long)Get("PostfixCalls")! == postfix, "postfix ignores a null mob");
                    var plainMob = RuntimeHelpers.GetUninitializedObject(typeof(dc.en.Mob));
                    run.Check("postfix-not-allowlisted", Throws(() => Call("AfterClear", plainMob)) == null && (long)Get("PostfixCalls")! == postfix && (long)Get("OffThread")! == off, "postfix ignores a non-allowlisted mob before any other read");
                    var behemoth = RuntimeHelpers.GetUninitializedObject(typeof(dc.en.mob.boss.Behemoth));
                    Set("GameThread", int.MaxValue);   // a thread that is not this one
                    run.Check("postfix-off-thread", Throws(() => Call("AfterClear", behemoth)) == null && (long)Get("OffThread")! == off + 1 && (long)Get("PostfixCalls")! == postfix, "postfix refuses an allowlisted boss off the game thread");
                    run.Check("no-guarded-fault", (long)Get("Faults")! == faults && !(bool)Get("Tripped")!, "no fault from the guarded paths");
                    run.Check("dispose-prefixes-return", Throws(() => Call("BeforeDisposeSlot", 0)) == null && Throws(() => Call("BeforeDisposeKing", new object?[] { null })) == null, "dispose prefixes return with no records");
                    run.Check("tick-returns", Throws(() => Call("Tick")) == null, "tick returns with no records");
                    run.Check("no-records", (int)Get("RecordCount")! == 0 && (long)Get("DisposeCalls")! == 0, "no records, no dispose work");
                    run.Check("no-faults", (long)Get("Faults")! == 0, "no faults at all");
                    PerTarget(run, entry, targets);
                    var gate = P.GetField("Gate", All)?.GetValue(null) as FaultGate;
                    run.Check("m1-gate-built-in-row-22", gate != null && gate.Module == 22 && gate.Owner == "CoopBossTargetPatch.Gate", "module " + (gate == null ? "none" : gate.Module.ToString(CultureInfo.InvariantCulture)));
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(InnerSwitch, saved);
                if (installed)
                {
                    var rb = HookHub.Rollback(ModuleId.BossTarget);
                    run.Check("m1-rollback", rb.Complete && rb.Steps == 4 && rb.Done == 4, rb.Text);
                }
                else
                    run.Check("m1-rollback", true);
                BoundKit.Unpatch(Id);
                run.Check("m1-nothing-left", targets.All(t => t == null || !BoundKit.Patched(t)), "patches left: " + string.Join(", ", targets.Where(t => t != null && BoundKit.Patched(t)).Select(t => HookHub.TargetKey(t!))));
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }

        /// <summary>D-M1-03: BeforeDisposeSlot is one prefix on two targets; each patched method counts on its own sub-slot
        /// (TwinCells.PatchMethods.tsv), the direct sub-slot 0 not. Slot -1 makes both originals return at their first statement
        /// and the prefix return at its first (no records), so they run on an uninitialized ModEntry.</summary>
        private static void PerTarget(BoundRun run, Type entry, MethodBase?[] targets)
        {
            var asm = typeof(ModuleHost).Assembly;
            var rows = new List<string[]>();
            using (var s = asm.GetManifestResourceStream("TwinCells.PatchMethods.tsv"))
            using (var r = new System.IO.StreamReader(s!, System.Text.Encoding.UTF8))
            {
                string? l;
                while ((l = r.ReadLine()) != null)
                {
                    var c = l.Split('\t');
                    if (c.Length >= 6 && c[2] == "22-BossTarget" && c[4] == "CoopBossTargetPatch::BeforeDisposeSlot")
                        rows.Add(c);
                }
            }

            int SubOf(string name) { var c = rows.FirstOrDefault(x => x[5].Contains("::" + name + "(", StringComparison.Ordinal)); return c == null ? -1 : int.Parse(c[1], CultureInfo.InvariantCulture); }
            int slot = rows.Count == 3 ? int.Parse(rows[0][0], CultureInfo.InvariantCulture) : -1;
            int a = SubOf("DisposeClientSlot"), b = SubOf("DisposeClientSlotForSubLevelTransition");
            run.Check("m1-counter-rows", slot > 0 && a > 0 && b > 0 && a != b && rows.Any(c => c[1] == "0" && c[3] == "direct"), string.Join(" | ", rows.Select(c => string.Join(",", c.Take(4)))));
            if (slot <= 0 || a <= 0 || b <= 0)
                return;
            var me = RuntimeHelpers.GetUninitializedObject(entry);
            long a0 = PatchCounters.Read(slot, a), b0 = PatchCounters.Read(slot, b), d0 = PatchCounters.Read(slot, 0);
            targets[2]!.Invoke(me, new object[] { -1, false });
            run.Check("m1-DisposeClientSlot-counts-own-sub", PatchCounters.Read(slot, a) == a0 + 1 && PatchCounters.Read(slot, b) == b0 && PatchCounters.Read(slot, 0) == d0, slot + "/" + a);
            targets[3]!.Invoke(me, new object[] { -1, false });
            run.Check("m1-DisposeClientSlotForSubLevelTransition-counts-own-sub", PatchCounters.Read(slot, a) == a0 + 1 && PatchCounters.Read(slot, b) == b0 + 1 && PatchCounters.Read(slot, 0) == d0, slot + "/" + b);
        }

        private static void Foreign()
        {
        }
    }
}
