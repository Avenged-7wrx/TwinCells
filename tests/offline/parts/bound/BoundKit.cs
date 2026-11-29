// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The shared kit of G9's bound suites (kind bound, M1 batch B5a; handovers G2-P-5, G4-P-5; tests-matrix 1.3 "bound kind").
// A bound suite is compiled by build/gates/G9.ps1 under the exact name TwinCells.Tests.Parts against the built TwinCells.dll
// (InternalsVisibleTo) and the DCCM 35.13.5 host files, and loaded with them into one collectible AssemblyLoadContext per
// mode, in a child process of its own (build/gates/G9InProc.ps1); after the run the context must unload (gap G2-B5-1), so a
// suite undoes every patch it made (its module through HookHub.Rollback, its fixture leaves through their own Harmony
// owner). A mode that patches with HarmonyX runs in the child's default context instead (HarmonyX cannot patch from a
// collectible context; G9.ps1 $DefaultContext lists those modes with the measured cause), and still undoes its patches.
// The kit installs one module through ModuleHost.InstallForTest (migration design 1.3 "Test install seam") with the
// build data TwinCells.dll carries (the transpiler rows and the counter layout of its resources) and a switch environment,
// keeps ModuleHost's lines, and writes the result lines the runner counts: "PASS <name>", "FAIL <name>: <why>".
// Never reads the audit pair, the game install or a save; no game, no VM, no network.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public sealed class BoundRun
    {
        public readonly List<string> Lines = new List<string>();
        public ListModuleLogSink Sink = new ListModuleLogSink();

        public void Check(string name, bool ok, string why = "")
        {
            Lines.Add((ok ? "PASS " : "FAIL ") + name + (ok || why.Length == 0 ? string.Empty : ": " + why.Replace('\r', ' ').Replace('\n', ' ')));
        }

        /// <summary>ModuleHost's lines without the "[TwinCells.Modules] " prefix.</summary>
        public List<string> Modules() => Sink.Lines.Where(l => l.StartsWith(ModuleHost.LogPrefix, StringComparison.Ordinal)).Select(l => l.Substring(ModuleHost.LogPrefix.Length)).ToList();

        /// <summary>HookHub's lines without the "[TwinCells.HookHub] " prefix.</summary>
        public List<string> Hub() => Sink.Lines.Where(l => l.StartsWith(HookHub.LogPrefix, StringComparison.Ordinal)).Select(l => l.Substring(HookHub.LogPrefix.Length)).ToList();

        /// <summary>Exactly one ModuleHost line matches.</summary>
        public void One(string name, string regex)
        {
            var hits = Modules().Where(l => Regex.IsMatch(l, regex)).ToList();
            Check(name, hits.Count == 1, hits.Count + " lines match /" + regex + "/: " + string.Join(" | ", Modules().Take(12)));
        }
    }

    public static class BoundKit
    {
        public const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        /// <summary>The build data of TwinCells.dll (its TwinCells.Transpilers.tsv and TwinCells.PatchMethods.tsv resources).</summary>
        public static void BuildData(out IReadOnlyList<TranspilerRow> rows, out PatchCounterLayout layout)
        {
            var asm = typeof(ModuleHost).Assembly;
            ModuleHost.ReadBuildData(name =>
            {
                using var s = asm.GetManifestResourceStream(name);
                if (s == null)
                    return null;
                using var r = new StreamReader(s, System.Text.Encoding.UTF8);
                var lines = new List<string>();
                string? l;
                while ((l = r.ReadLine()) != null)
                    lines.Add(l);
                return lines;
            }, out rows, out layout, out var missing);
            if (missing.Count > 0)
                throw new InvalidOperationException("TwinCells.dll lacks its build data: " + string.Join(", ", missing));
        }

        /// <summary>Installs the listed modules of the code table through ModuleHost.InstallForTest with the switch
        /// environment (TestOverrides.Environment; the process environment is not read) and TwinCells.dll's build data.</summary>
        public static void Install(BoundRun run, IDictionary<string, string> env, params ModuleId[] ids)
        {
            BuildData(out var rows, out var layout);
            var o = new TestOverrides
            {
                Environment = n => env.TryGetValue(n, out var v) ? v : null,
                Transpilers = rows,
                Layout = layout,
                Dll = "g9",
                Build = "g9",
            };
            ModuleHost.InstallForTest(ModuleTable.Rows, ids, run.Sink, o);
        }

        /// <summary>The owners of the patches of one kind on a method ("prefix", "postfix", "transpiler", "finalizer").</summary>
        public static List<string> Owners(MethodBase m, string kind)
        {
            var info = Harmony.GetPatchInfo(m);
            if (info == null)
                return new List<string>();
            var list = kind switch { "prefix" => info.Prefixes, "postfix" => info.Postfixes, "transpiler" => info.Transpilers, _ => info.Finalizers };
            return list.Select(p => p.owner).OrderBy(o => o, StringComparer.Ordinal).ToList();
        }

        public static bool Patched(MethodBase m)
        {
            var info = Harmony.GetPatchInfo(m);
            return info != null && info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers).Any();
        }

        /// <summary>A legacy method of TwinCells.dll by its type and name (one declared method of that name).</summary>
        public static MethodBase Legacy(string type, string name) =>
            typeof(ModuleHost).Assembly.GetType(type, true)!.GetMethods(Any).Single(m => m.Name == name);

        /// <summary>The checks of an Alpha2 Checks result object (its "checks" dictionary and "errors") as result lines, in
        /// the order the checks ran, then its control expectation (Alpha2's verdict rule: fixed = no failure, the other modes
        /// = exactly the repair oracles fail).</summary>
        public static void AddAlpha2Checks(BoundRun run, object result)
        {
            var t = result.GetType();
            var checks = (IDictionary<string, bool>)t.GetProperty("checks")!.GetValue(result)!;
            var errors = (IDictionary<string, string>)t.GetProperty("errors")!.GetValue(result)!;
            foreach (var kv in checks)
                run.Check(kv.Key, kv.Value, errors.TryGetValue(kv.Key, out var e) ? FirstLine(e) : "failed");
            var control = (string)t.GetProperty("controlExpectation")!.GetValue(result)!;
            run.Check("control-expectation", control == "PASS", "Alpha2 control expectation " + control + " (result " + t.GetProperty("result")!.GetValue(result) + ")");
        }

        public static string FirstLine(string s)
        {
            int i = s.IndexOfAny(new[] { '\r', '\n' });
            return i < 0 ? s : s.Substring(0, i);
        }

        /// <summary>Invokes a private static method of a fixture class by name (the Alpha2 Checks keep their fixture private).</summary>
        public static object? Call(Type fixture, string method, params object?[] args) =>
            fixture.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, args);

        /// <summary>Undoes a fixture's own Harmony owner (its leaves) so the context can unload.</summary>
        public static void Unpatch(string owner)
        {
            try { new Harmony(owner).UnpatchSelf(); } catch { }
        }
    }
}
