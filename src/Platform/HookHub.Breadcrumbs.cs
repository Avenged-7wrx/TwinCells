// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// HookHub's two breadcrumb patches (migration design 1.4 rule 4, 2.2 rows 1 and 2; port review 3.8, 4.8; batch M1 B5a).
// HookHub patches no non-part method, with exactly these two exceptions: a prefix on DeadBase.PinAnchoredGroundedCorpse
// (part 1, step p1.pin.target) and a prefix and a finalizer on DeadBase.EnsureViewportTracksHero (part 2, steps
// p2.ensure.enter and p2.ensure.exit), owner TwinCells.HookHub.Breadcrumbs. Both methods already carry the part's own
// patch (part 1's postfix AfterPin, part 2's transpiler ReplaceTarget), so an "any foreign patch" verdict of Opt cannot
// change (infra.md 3.3.4 rule 2).
//   * When: right after the part's own HookHub.Patch of that target succeeded (and, for a reported transpiler, decided ok),
//     inside the same install (InstallPatch, HookHub.Journal.cs). So a module that is off, not built, failed before that
//     Patch or rolled back has no breadcrumb patch (port review 0.2 finding 11: the bisect's "off" variant removes all
//     of the part's code from the path). A second Patch of the same target by the same module adds none.
//   * Which target: a production row names its target by a typed resolver (HookHub.Method(typeof(DeadBase), nameof(..),
//     ..) in src/Platform/Parts/HookHub.Breadcrumbs.Parts.cs, the file the platform suites do not compile, like the Create
//     methods of ModuleTable.Parts.cs), resolved only when its own module patches (so a missing legacy member fails that
//     module, never HookHub's type); a test row names it by its target key (HookHub.TargetKey).
//   * Journal: each breadcrumb patch is one record of the part's own module (kind prefix/finalizer, owner
//     TwinCells.HookHub.Breadcrumbs, flag breadcrumb), so the module's rollback removes it (Harmony.Unpatch(target, method))
//     and the adoption net holds it. HookHubCommit counts these records apart (breadcrumbs=<n>, printed only when not 0) and
//     leaves them out of harmony=<n>, so harmony= stays the part's own patch count. No counter: the methods are not part
//     methods (the parts pass counts parts/ only; D-M1-03: no counting patch on a base method).
//   * A failure to resolve the target or to install a breadcrumb patch fails the module like any other install failure
//     (Patch throws, the transaction's failure is set, ModuleHost rolls the module back).
//   * The prefix runs first (Priority.First) so the mark precedes any other prefix that might skip the original; the
//     finalizer is void and takes no exception, so Harmony rethrows the original's exception unchanged.
// The marks themselves are LastStep's (src/Diagnostics/LastStep.cs): never throw, no allocation; the one-shot QA stall
// (TC_QA_STALL) may fire at any of the three steps. The rows are a test seam (BreadcrumbRows, TestOverrides.BreadcrumbRows):
// G10 and the HookHub suite point them at stand-in targets; ResetForTest restores the production rows.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TwinCells.Diagnostics;

namespace TwinCells.Platform
{
    /// <summary>One breadcrumb patch of HookHub: the module that must have patched the target first, the target (a typed
    /// resolver, or a target key for tests), and the prefix and finalizer steps (null = none).</summary>
    internal sealed class BreadcrumbRow
    {
        /// <summary>A row whose target is resolved by a typed designator when its module patches (production).</summary>
        public BreadcrumbRow(ModuleId module, Func<MethodBase> resolve, string? prefix, string? finalizer)
        {
            Module = module;
            Resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
            Prefix = prefix;
            Finalizer = finalizer;
        }

        /// <summary>A row whose target is named by its target key (HookHub.TargetKey; tests on stand-in targets).</summary>
        public BreadcrumbRow(ModuleId module, string targetKey, string? prefix, string? finalizer)
        {
            Module = module;
            TargetKey = targetKey ?? throw new ArgumentNullException(nameof(targetKey));
            Prefix = prefix;
            Finalizer = finalizer;
        }

        public ModuleId Module { get; }

        public Func<MethodBase>? Resolve { get; }

        public string? TargetKey { get; }

        /// <summary>The step of the prefix mark (LastStep.Enter), or null.</summary>
        public string? Prefix { get; }

        /// <summary>The step of the finalizer mark (LastStep.Exit), or null.</summary>
        public string? Finalizer { get; }
    }

    public static partial class HookHub
    {
        /// <summary>The Harmony owner id of the breadcrumb patches (migration design 1.4 rule 4).</summary>
        public const string BreadcrumbOwner = "TwinCells.HookHub.Breadcrumbs";

        private static IReadOnlyList<BreadcrumbRow>? s_productionBreadcrumbRows;
        private static IReadOnlyList<BreadcrumbRow>? s_breadcrumbRows;
        private static Harmony? s_breadcrumbHarmony;

        /// <summary>The production rows of parts 1 and 2 (src/Platform/Parts/HookHub.Breadcrumbs.Parts.cs; none where
        /// the parts are not compiled, as in the platform suites).</summary>
        internal static IReadOnlyList<BreadcrumbRow> ProductionBreadcrumbRows
        {
            get
            {
                lock (s_gate)
                {
                    if (s_productionBreadcrumbRows == null)
                    {
                        var rows = new List<BreadcrumbRow>();
                        ProductionBreadcrumbs(rows);
                        s_productionBreadcrumbRows = rows.AsReadOnly();
                    }

                    return s_productionBreadcrumbRows;
                }
            }
        }

        /// <summary>Adds the production rows (migration design 2.2 rows 1 and 2). No body without the parts.</summary>
        static partial void ProductionBreadcrumbs(List<BreadcrumbRow> rows);

        /// <summary>Test seam (G10, the HookHub suite): the breadcrumb rows in force; ResetForTest restores the production
        /// rows (null = the production rows).</summary>
        internal static IReadOnlyList<BreadcrumbRow> BreadcrumbRows
        {
            get
            {
                lock (s_gate)
                    return s_breadcrumbRows ?? ProductionBreadcrumbRows;
            }
            set
            {
                lock (s_gate)
                    s_breadcrumbRows = value;
            }
        }

        // After the module's own successful Patch of target: the breadcrumb patches of its rows for that target, once.
        private static void InstallBreadcrumbs(ModuleId module, MethodBase target, string targetKey)
        {
            List<BreadcrumbRow> rows;
            lock (s_gate)
            {
                // the production rows are made outside the lock below only once; reading them here is safe (lock re-entry)
                rows = (s_breadcrumbRows ?? ProductionBreadcrumbRows).Where(r => r.Module == module).ToList();
            }

            if (rows.Count == 0)
                return;
            var mine = new List<BreadcrumbRow>();
            foreach (var row in rows)
            {
                if (row.TargetKey != null)
                {
                    if (string.Equals(row.TargetKey, targetKey, StringComparison.Ordinal))
                        mine.Add(row);
                    continue;
                }

                MethodBase resolved;
                try
                {
                    resolved = row.Resolve!();
                }
                catch (Exception e)
                {
                    string failure = "breadcrumb patch on " + targetKey + ": " + Innermost(e).Message;
                    lock (s_gate)
                        JournalFor(module, "Patch", out _).Failure ??= failure;
                    throw new InvalidOperationException(Name(module) + ": " + failure, e);
                }

                if (SameMethod(resolved, target))
                    mine.Add(row);
            }

            if (mine.Count == 0)
                return;
            lock (s_gate)
            {
                var j = JournalFor(module, "Patch", out _);
                if (j.Records.Any(r => r.Breadcrumb && r.State == RecordState.Installed && SameMethod(r.Target, target)))
                    return;
            }

            foreach (var row in mine)
            {
                var harmony = s_breadcrumbHarmony ??= new Harmony(BreadcrumbOwner);
                HarmonyMethod? prefix = row.Prefix == null ? null : new HarmonyMethod(BreadcrumbMethod(row.Prefix, false)) { priority = Priority.First };
                HarmonyMethod? finalizer = row.Finalizer == null ? null : new HarmonyMethod(BreadcrumbMethod(row.Finalizer, true));
                Exception? error = null;
                try
                {
                    harmony.Patch(target, prefix: prefix, finalizer: finalizer);
                }
                catch (Exception e)
                {
                    error = e;
                }

                // journal what the call left (also after a throw, so the module's rollback removes it)
                var info = Harmony.GetPatchInfo(target);
                lock (s_gate)
                {
                    var j = JournalFor(module, "Patch", out bool late);
                    foreach (var (kind, hm) in new[] { ("prefix", prefix), ("finalizer", finalizer) })
                    {
                        if (hm?.method == null || info == null)
                            continue;
                        if (!PatchesOf(info, kind).Any(p => p.owner == BreadcrumbOwner && SameMethod(p.PatchMethod, hm.method)))
                            continue;
                        var rec = new Record
                        {
                            Seq = ++s_seq, Module = module, Kind = RecordKind.Harmony, PatchKind = kind, Harmony = harmony, Owner = BreadcrumbOwner, Target = target,
                            PatchMethod = hm.method, TargetKey = targetKey, MethodKey = MethodKey(hm.method), Late = late, Breadcrumb = true,
                        };
                        j.Records.Add(rec);
                        s_all.Add(rec);
                    }

                    if (error != null)
                        j.Failure ??= "breadcrumb patch on " + targetKey + ": " + Innermost(error).Message;
                }

                if (error != null)
                    throw new InvalidOperationException(Name(module) + ": breadcrumb patch on " + targetKey + ": " + Innermost(error).Message, error);
            }
        }

        // The patch method of a step: one static method per step, so Harmony sees distinct patch methods.
        private static MethodInfo BreadcrumbMethod(string step, bool exit)
        {
            int i = Array.IndexOf(BreadcrumbPatches.Steps, step);
            string name = (exit ? "Exit" : "Enter") + i.ToString(CultureInfo.InvariantCulture);
            return (i < 0 ? null : typeof(BreadcrumbPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                   ?? throw new ArgumentException("no breadcrumb patch method for step '" + step + "' (" + (exit ? "exit" : "enter") + ")", nameof(step));
        }

        /// <summary>The breadcrumb patch methods: EnterN marks Steps[N] entered, ExitN marks it left. Steps 0-2 are the
        /// production steps; 3 and 4 are the test steps of the HookHub suite and G10 (never a production row).</summary>
        private static class BreadcrumbPatches
        {
            internal static readonly string[] Steps = { "p1.pin.target", "p2.ensure.enter", "p2.ensure.exit", "p0.test.enter", "p0.test.exit" };

            private static void Enter0() => LastStep.Enter(Steps[0]);

            private static void Enter1() => LastStep.Enter(Steps[1]);

            private static void Exit2() => LastStep.Exit(Steps[2]);

            private static void Enter3() => LastStep.Enter(Steps[3]);

            private static void Exit4() => LastStep.Exit(Steps[4]);
        }
    }
}
