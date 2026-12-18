// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Gate G10 (build/gates/G10/Invoke-ModuleHarness.ps1; migration design section 3 row G10, infra.md 3.2.4, tests-matrix 2.1):
// per-module fault isolation with the real ModuleHost, HookHub, FaultGate, SwitchTable and PatchCounters of the built
// TwinCells.dll and the real HarmonyX 2.16.1 of the RefDir, on the stub modules of Stubs.cs. This assembly is named
// TwinCells.Tests.Parts (the one InternalsVisibleTo of TwinCells.dll, migration design section 10 item 12) and runs in a child
// process of its own (G10Child.ps1), so the process-wide state of TwinCells.dll and Harmony is the harness's alone.
// Every scenario: ModuleHost.InstallForTest with the code table's rows (ModuleRow.WithCreate: stub Create methods), the
// scenario's switch environment and overrides, then its checks. Afterwards (M1 B3 fixes round 1) what the scenario left
// must be exactly HookHub's live records: every patch of a stub owner still on a target is held by an installed (or
// rollback-failed) record of the install list, every such record's patch is still there, and the stand-in events have as
// many subscriptions as live native records (a scenario that leaves a patch or a subscription HookHub does not hold, for
// example an adopted patch a rollback missed, fails); then every stub Harmony owner is unpatched, the stand-in events are
// cleared and the patch table must be empty. The last scenario, log-grammar, matches every line every scenario printed
// against docs/log-grammar.tsv (D-M1-31) and requires every row marked g10 to have been printed at least once. The
// scenario ids are pinned in build/gates/G10/scenarios.txt (Invoke-ModuleHarness.ps1 compares them).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HarmonyLib;
using TwinCells.Build;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.G10
{
    /// <summary>One scenario run: its checks, failures, sink and inputs.</summary>
    public sealed class Sc
    {
        public Sc(string id) { Id = id; }

        public string Id { get; }

        public int Checks { get; private set; }

        public List<string> Failures { get; } = new List<string>();

        public ListModuleLogSink Sink { get; } = new ListModuleLogSink();

        public Dictionary<string, string> Env { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

        internal TestOverrides Overrides { get; } = new TestOverrides();

        public long Now;

        public Dictionary<string, List<string>> Files { get; } = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        public int FileWrites;

        public List<string> Lines => Sink.Lines;

        /// <summary>Lines printed into the counter and install files (for the grammar check).</summary>
        public List<string> FileLines { get; } = new List<string>();

        public List<string> GateLines { get; } = new List<string>();

        public bool True(bool condition, string what)
        {
            Checks++;
            if (!condition)
                Failures.Add(what);
            return condition;
        }

        public void Equal<T>(T expected, T actual, string what) =>
            True(EqualityComparer<T>.Default.Equals(expected, actual), what + ": expected <" + expected + "> got <" + actual + ">");

        public void Seq<T>(IEnumerable<T> expected, IEnumerable<T> actual, string what)
        {
            var e = expected.ToList();
            var a = actual.ToList();
            True(e.SequenceEqual(a), what + ": expected [" + string.Join(",", e) + "] got [" + string.Join(",", a) + "]");
        }

        /// <summary>The ModuleHost lines without their prefix.</summary>
        public List<string> Modules() => Lines.Where(l => l.StartsWith(ModuleHost.LogPrefix, StringComparison.Ordinal)).Select(l => l.Substring(ModuleHost.LogPrefix.Length)).ToList();

        /// <summary>The HookHub lines without their prefix.</summary>
        public List<string> Hub() => Lines.Where(l => l.StartsWith(HookHub.LogPrefix, StringComparison.Ordinal)).Select(l => l.Substring(HookHub.LogPrefix.Length)).ToList();

        /// <summary>Exactly one line of <paramref name="lines"/> matches.</summary>
        public string? One(List<string> lines, string regex, string what)
        {
            var hits = lines.Where(l => Regex.IsMatch(l, regex)).ToList();
            True(hits.Count == 1, what + ": " + hits.Count + " lines match /" + regex + "/" + (hits.Count == 0 ? " (lines: " + Short(lines) + ")" : ""));
            return hits.Count > 0 ? hits[0] : null;
        }

        public void None(List<string> lines, string regex, string what)
        {
            var hits = lines.Where(l => Regex.IsMatch(l, regex)).ToList();
            True(hits.Count == 0, what + ": " + hits.Count + " lines match /" + regex + "/: " + Short(hits));
        }

        private static string Short(List<string> l)
        {
            var s = string.Join(" | ", l);
            return s.Length > 600 ? s.Substring(0, 600) + "..." : s;
        }

        // ------------------------------------------------------------ install
        /// <summary>The code table with the stub Create of each row (or the row plan's own Create).</summary>
        public IReadOnlyList<ModuleRow> Table() =>
            ModuleTable.Rows.Select(r => r.WithCreate(World.Plan(r.Number)?.Create ?? StubEntry.Create)).ToList();

        public void Install(params int[] rows) => Install(Table(), rows);

        /// <summary>M1 B11a: the same install with a table the scenario built (for example the code table with one row's Create
        /// removed, or the real rows of a part beside a stand-in row).</summary>
        public void Install(IReadOnlyList<ModuleRow> table, params int[] rows)
        {
            var ids = (rows.Length == 0 ? Enumerable.Range(1, ModuleTable.Count) : rows).Select(n => (ModuleId)n).ToArray();
            var o = Overrides;
            o.Environment = name => Env.TryGetValue(name, out var v) ? v : null;
            o.Clock = () => Now;
            o.WriteFile = (name, lines) => { FileWrites++; Files[name] = lines.ToList(); FileLines.AddRange(lines.Select(l => "file:" + name + "\t" + l)); };
            o.Dll = "g10";
            o.Build = "g10";
            o.Layout ??= Harness.DefaultLayout();
            ModuleHost.InstallForTest(table, ids, Sink, o);
        }

        /// <summary>Advances the fake clock by <paramref name="seconds"/>.</summary>
        public void Advance(double seconds) => Now += (long)(seconds * Stopwatch.Frequency);
    }

    public static class Harness
    {
        // Keep host occupancy beside the samples, including the negative suite's
        // embedded run. The two OS queries are outside the measured hooks.
        [System.Runtime.InteropServices.DllImport("kernel32")]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        private static (long idle, long total) HostLoad() =>
            OperatingSystem.IsWindows() && GetSystemTimes(out long idle, out long kernel, out long user)
            ? (idle, kernel + user) : default;

        public static readonly string[] Parts = ModuleTable.Rows.Select(r => r.Name).ToArray();

        public static string Part(int row) => ModuleTable.Row((ModuleId)row).Name;

        public static string Ver(int row) => Regex.Escape(ModuleTable.Row((ModuleId)row).Version);

        public static string P(int row) => Regex.Escape(Part(row));

        /// <summary>The counter layout of the default stubs: slot n = row n's prefix PNN on its target TNN.</summary>
        public static PatchCounterLayout DefaultLayout(params string[] extra) => PatchCounterLayout.Parse(DefaultLayoutLines().Concat(extra));

        public static List<string> DefaultLayoutLines(int lastRow = ModuleTable.Count)
        {
            var lines = new List<string>();
            for (int n = 1; n <= lastRow; n++)
            {
                var row = ModuleTable.Row((ModuleId)n);
                var pm = typeof(Patches).GetMethod("P" + n.ToString("D2"))!;
                lines.Add(n.ToString(CultureInfo.InvariantCulture) + "\t-\t" + row.Folder + "\tprefix\t" + HookHub.MethodKey(pm) + "\t" + HookHub.TargetKey(Targets.Of(n)));
            }

            return lines;
        }

        /// <summary>The terminal line regex of a default stub row (installed, or deferred for the game-init row).</summary>
        public static string Installed(int row, int harmony = 1, int transpilers = 0, int hooks = 0, int adopted = 0) =>
            ModuleTable.Row((ModuleId)row).Events == ModuleEvents.GameInit
                ? "^" + P(row) + " " + Ver(row) + " deferred to game init$"
                : "^" + P(row) + " " + Ver(row) + " installed in \\d+ ms: harmony=" + harmony + " transpilers=" + transpilers + " hooks=" + hooks + " adopted=" + adopted + "$";

        public static string Failed(int row, string message, string rollback) =>
            "^" + P(row) + " " + Ver(row) + " failed: " + message + "; " + rollback + "$";

        public static string Off(int row, string var, string? canonical) =>
            "^" + P(row) + " switched off by " + Regex.Escape(var) + (canonical == null ? "" : " \\(alias of " + Regex.Escape(canonical) + "\\)") + "$";

        private static readonly Regex Terminal = new Regex("^(" + string.Join("|", ModuleTable.Rows.Select(r => Regex.Escape(r.Name))) + ") (switched off by |not built$|\\S+ (installed in |deferred to game init$|failed: ))");

        /// <summary>Checks the terminal lines: one per expected row, in table order, each matching its regex.</summary>
        public static void ExpectTerminals(Sc sc, IDictionary<int, string> byRow)
        {
            var lines = sc.Modules().Where(l => Terminal.IsMatch(l)).ToList();
            var rows = byRow.Keys.OrderBy(k => k).ToList();
            sc.Equal(rows.Count, lines.Count, "terminal lines (one per module): " + string.Join(" | ", lines.Take(40)));
            for (int i = 0; i < Math.Min(rows.Count, lines.Count); i++)
                sc.True(Regex.IsMatch(lines[i], byRow[rows[i]]), "row " + rows[i] + " line '" + lines[i] + "' !~ /" + byRow[rows[i]] + "/");
        }

        /// <summary>Default expectations for every row, with the given rows replaced.</summary>
        public static Dictionary<int, string> Defaults(IDictionary<int, string>? changed = null, IEnumerable<int>? rows = null)
        {
            var d = new Dictionary<int, string>();
            foreach (var n in rows ?? Enumerable.Range(1, ModuleTable.Count))
                d[n] = changed != null && changed.TryGetValue(n, out var r) ? r : Installed(n);
            return d;
        }

        public static string Summary(int installed, int deferred, int off, int failed, int notBuilt, int harmony, int transpilers = 0, int hooks = 0, int adopted = 0, int rerun = 0, bool incomplete = false) =>
            "^summary: installed=" + installed + " deferred=" + deferred + " off=" + off + " failed=" + failed + " notBuilt=" + notBuilt + " totalMs=\\d+ harmony=" + harmony +
            " transpilers=" + transpilers + " hooks=" + hooks + " adopted=" + adopted + " rerunMismatch=" + rerun + (incomplete ? "; rollback incomplete; restart recommended" : "") + "$";

        public static void ExpectSummary(Sc sc, string regex)
        {
            var m = sc.Modules();
            var sums = m.Where(l => l.StartsWith("summary:", StringComparison.Ordinal)).ToList();
            sc.Equal(1, sums.Count, "one summary line");
            if (sums.Count == 1)
                sc.True(Regex.IsMatch(sums[0], regex), "summary '" + sums[0] + "' !~ /" + regex + "/");
        }

        public static void ExpectStart(Sc sc, int modules = ModuleTable.Count)
        {
            var m = sc.Modules();
            sc.True(m.Count > 0 && m[0] == "start: modules=" + modules + " dll=g10 build=g10", "first line is the start line: " + (m.Count > 0 ? m[0] : "<none>"));
        }

        public static bool Patched(MethodBase target, string? owner = null)
        {
            var info = Harmony.GetPatchInfo(target);
            if (info == null)
                return false;
            var all = info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers);
            return owner == null ? all.Any() : all.Any(p => p.owner == owner);
        }

        /// <summary>M1 B3 fixes round 1: what a scenario left that HookHub's live records do not account for. A patch of a
        /// stub owner on a target is held by an installed or rollback-failed Harmony record of HookHub.InstallLines (kind,
        /// owner, target key, method key); every such record's patch must be on its target; each stand-in event has as many
        /// subscriptions as live native records on it.</summary>
        public static List<string> Unheld()
        {
            var owners = new HashSet<string>(World.AllOwners(), StringComparer.Ordinal);
            var table = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in Harmony.GetAllPatchedMethods().ToList())
            {
                var info = Harmony.GetPatchInfo(m);
                if (info == null)
                    continue;
                foreach (var (kind, list) in new[] { ("prefix", info.Prefixes), ("postfix", info.Postfixes), ("transpiler", info.Transpilers), ("finalizer", info.Finalizers) })
                    foreach (var p in list)
                        if (owners.Contains(p.owner))
                            table.Add(kind + " " + HookHub.TargetKey(m) + " " + p.owner + "::" + HookHub.MethodKey(p.PatchMethod));
            }

            var held = new HashSet<string>(StringComparer.Ordinal);
            int draw = 0, sticky = 0;
            foreach (var line in HookHub.InstallLines().Skip(1))
            {
                var c = line.Split('\t');
                if (c[7] != "installed" && c[7] != "rollbackFailed")
                    continue;
                if (c[2] == "native")
                {
                    if (c[4].EndsWith("::" + nameof(Events.Draw), StringComparison.Ordinal))
                        draw++;
                    else if (c[4].EndsWith("::" + nameof(Events.Sticky), StringComparison.Ordinal))
                        sticky++;
                    continue;
                }

                if (c[2] != "reverse")
                    held.Add(c[2] + " " + c[4] + " " + c[3] + "::" + c[5]);
            }

            var bad = table.Where(x => !held.Contains(x)).OrderBy(x => x, StringComparer.Ordinal).Select(x => "a patch HookHub does not hold: " + x).ToList();
            bad.AddRange(held.Where(x => !table.Contains(x)).OrderBy(x => x, StringComparer.Ordinal).Select(x => "a live HookHub record whose patch is gone: " + x));
            if (draw != Events.DrawSubscribers)
                bad.Add("Draw has " + Events.DrawSubscribers + " subscription(s), HookHub holds " + draw);
            if (sticky != Events.StickySubscribers)
                bad.Add("Sticky has " + Events.StickySubscribers + " subscription(s), HookHub holds " + sticky);
            return bad;
        }

        /// <summary>Unpatches every stub owner, clears the stand-in events, and returns the methods still patched.</summary>
        public static List<string> Cleanup()
        {
            foreach (var id in World.AllOwners())
            {
                try { new Harmony(id).UnpatchSelf(); } catch { /* next owner */ }
            }

            // M1 B8a (gap G7-B8-1 of offline verification): also every owner whose patch methods are TwinCells.dll's or the
            // worker's (the real parts of install-once and HookHub's breadcrumbs), so a failed install-once check cannot leave
            // real patches behind for the scenarios after it (install-once checks its own rollbacks before this)
            var real = new HashSet<string>(StringComparer.Ordinal);
            var tc = typeof(ModuleHost).Assembly;
            foreach (var m in Harmony.GetAllPatchedMethods().ToList())
            {
                var info = Harmony.GetPatchInfo(m);
                if (info == null)
                    continue;
                foreach (var p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers))
                {
                    var asm = p.PatchMethod?.DeclaringType?.Assembly;
                    if (asm != null && (ReferenceEquals(asm, tc) || asm.GetName().Name == "TwinCells.SteamWorker"))
                        real.Add(p.owner);
                }
            }

            foreach (var id in real)
            {
                try { new Harmony(id).UnpatchSelf(); } catch { /* next owner */ }
            }

            Events.Reset();
            // HarmonyX keeps a method in GetAllPatchedMethods once patched; a method counts while a patch is left on it
            return Harmony.GetAllPatchedMethods().Where(m => Patched(m)).Select(m => HookHub.TargetKey(m)).ToList();
        }

        /// <summary>M1 B11b (gap G10-B11-2): the repository's build/patch-targets.txt and the SHA-256 of its data rows that the
        /// build under test recorded (build.json partsPass.patchTargetsSha256), from the spec; null when not given.</summary>
        public static string? PatchTargetsPath, PatchTargetsSha;

        /// <summary>M1 B11b: the data rows of build/patch-targets.txt (columns split), when their SHA-256 (G-PATCH's DataSha: trimmed
        /// non-comment rows joined by LF, with a final LF) equals the build's; else null and the reason.</summary>
        public static List<string[]>? BuildPatchTargets(out string why)
        {
            why = "";
            if (PatchTargetsPath == null || PatchTargetsSha == null || !File.Exists(PatchTargetsPath))
            {
                why = "the spec names no build/patch-targets.txt and build.json hash (" + (PatchTargetsPath ?? "null") + ", " + (PatchTargetsSha ?? "null") + ")";
                return null;
            }

            var rows = File.ReadAllLines(PatchTargetsPath).Select(l => l.TrimEnd()).Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal)).ToList();
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", rows) + "\n")));
            if (!string.Equals(sha, PatchTargetsSha, StringComparison.OrdinalIgnoreCase))
            {
                why = "build/patch-targets.txt data rows SHA-256 " + sha.Substring(0, 16) + " differ from the build's (build.json " + PatchTargetsSha + ")";
                return null;
            }

            return rows.Select(l => l.Split('\t')).ToList();
        }

        // ------------------------------------------------------------ run
        // ReceiptRig timings depend on which proxy hooks ran earlier in this CLR. Give each
        // fixture the same fresh process as -Only, once, in list order. Inherit the gate's
        // DCCM sandbox and process-tree timeout. Keep every line for the single grammar pass.
        private static Dictionary<string, object> RunReceipt(JsonElement spec, string id, List<(string Scenario, string Line)> allLines)
        {
            var input = JsonNode.Parse(spec.GetRawText())!.AsObject();
            var folder = Path.GetDirectoryName(spec.GetProperty("result").GetString()!)!;
            var path = Path.Combine(folder, id + ".spec.json");
            var output = Path.Combine(folder, id + ".result.json");
            input["only"] = new JsonArray(id);
            input["result"] = output;
            input["receipt"] = true;
            File.WriteAllText(path, input.ToJsonString());

            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-File", spec.GetProperty("child").GetString()!, "-Spec", path },
            };
            using var child = Process.Start(start)!;
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            child.WaitForExit();
            Console.Write(stdout.GetAwaiter().GetResult());
            Console.Error.Write(stderr.GetAwaiter().GetResult());
            if (child.ExitCode != 0)
                throw new InvalidOperationException(id + " child exit " + child.ExitCode);

            using var doc = JsonDocument.Parse(File.ReadAllText(output));
            var root = doc.RootElement;
            if (root.GetProperty("error").GetString() is string error)
                throw new InvalidOperationException(id + ": " + error);
            var result = root.GetProperty("scenarios").EnumerateArray().Single();
            if (result.GetProperty("id").GetString() != id || result.GetProperty("checks").GetInt32() == 0)
                throw new InvalidOperationException("missing checks for " + id);
            foreach (var line in root.GetProperty("grammarLines").EnumerateArray())
                allLines.Add((id, line.GetString()!));
            return result.Deserialize<Dictionary<string, object>>()!;
        }

        /// <summary>Runs the scenarios (all, or those named in Only) and writes the result JSON. Returns 0.</summary>
        public static int Run(string specPath)
        {
            var spec = JsonDocument.Parse(File.ReadAllText(specPath)).RootElement;
            string resultPath = spec.GetProperty("result").GetString()!;
            string refDir = spec.GetProperty("refDir").GetString()!;
            string grammarPath = spec.GetProperty("grammar").GetString()!;
            var only = new HashSet<string>(spec.GetProperty("only").EnumerateArray().Select(e => e.GetString()!), StringComparer.Ordinal);
            var receipts = Scenarios.ReceiptCases().Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            bool receipt = spec.TryGetProperty("receipt", out var single) && single.GetBoolean();
            if (receipt && (only.Count != 1 || !receipts.Contains(only.Single())))
                throw new InvalidOperationException("expected exactly one receipt scenario");
            // M1 B11b (gap G10-B11-2): the build data transpiler-chain-csf reads (build/patch-targets.txt and the build's
            // build.json partsPass.patchTargetsSha256); absent in a spec without them (the scenario then fails)
            PatchTargetsPath = spec.TryGetProperty("patchTargets", out var ptp) ? ptp.GetString() : null;
            PatchTargetsSha = spec.TryGetProperty("patchTargetsSha256", out var pts) ? pts.GetString() : null;
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                var name = new AssemblyName(e.Name).Name;
                if (name == null || name.EndsWith(".resources", StringComparison.Ordinal) || name.StartsWith("TwinCells.G10.", StringComparison.Ordinal))
                    return null;
                var p = Path.Combine(refDir, name + ".dll");
                return File.Exists(p) ? Assembly.LoadFrom(p) : null;
            };

            var results = new List<Dictionary<string, object>>();
            var allLines = new List<(string Scenario, string Line)>();
            string? error = null;
            try
            {
                var leftover = Cleanup();
                if (leftover.Count > 0)
                    throw new InvalidOperationException("patched before the first scenario: " + string.Join(", ", leftover));
                foreach (var (id, body) in Scenarios.All())
                {
                    if (only.Count > 0 && !only.Contains(id) && (receipt || id != "log-grammar"))
                        continue;
                    if (only.Count != 1 && receipts.Contains(id))
                    {
                        results.Add(RunReceipt(spec, id, allLines));
                        continue;
                    }
                    var sc = new Sc(id);
                    var watch = Stopwatch.StartNew();
                    if (id == "log-grammar")
                        CheckGrammar(sc, grammarPath, allLines, only.Count > 0);
                    else
                    {
                        World.Reset();
                        ModuleHost.ResetForTest();
                        try
                        {
                            var before = id.StartsWith("dualsense-", StringComparison.Ordinal) ? HostLoad() : default;
                            body(sc);
                            if (before.total > 0)
                            {
                                var after = HostLoad();
                                if (after.total > before.total)
                                    Console.WriteLine(FormattableString.Invariant($"host_cpu_percent scenario={id} busy={100.0 * (1.0 - (double)(after.idle-before.idle)/(after.total-before.total)):F2}"));
                            }
                        }
                        catch (Exception e)
                        {
                            sc.True(false, "scenario threw " + e.GetType().Name + ": " + e.Message + " at " + (e.StackTrace ?? "").Split('\n').FirstOrDefault()?.Trim());
                        }

                        var unheld = Unheld();
                        sc.True(unheld.Count == 0, "what the scenario left is exactly HookHub's live records: " + string.Join("; ", unheld.Take(6)));
                        var left = Cleanup();
                        sc.True(left.Count == 0, "no patch left after the cleanup: " + string.Join(", ", left));
                        foreach (var l in sc.Lines.Concat(sc.FileLines).Concat(sc.GateLines))
                            allLines.Add((id, l));
                    }

                    results.Add(new Dictionary<string, object>
                    {
                        ["id"] = id,
                        ["status"] = sc.Failures.Count == 0 ? "PASS" : "FAIL",
                        ["checks"] = sc.Checks,
                        ["failures"] = sc.Failures.Take(12).ToList(),
                        ["lines"] = sc.Lines.Take(200).ToList(),
                        ["ms"] = watch.ElapsedMilliseconds,
                    });
                }
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
            }
            finally
            {
                ModuleHost.ResetForTest();
            }

            var doc = new Dictionary<string, object?> { ["error"] = error, ["scenarios"] = results };
            if (receipt)
                doc["grammarLines"] = allLines.Select(x => x.Line).ToArray();
            File.WriteAllText(resultPath, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            return 0;
        }

        // ------------------------------------------------------------ log grammar (D-M1-31)
        /// <summary>Every line of every scenario matches a row of docs/log-grammar.tsv of its channel; every row marked g10
        /// is printed by at least one scenario (skipped with Only, which runs a subset).</summary>
        private static void CheckGrammar(Sc sc, string grammarPath, List<(string Scenario, string Line)> lines, bool partial)
        {
            var rows = LogGrammar.Parse(File.ReadAllLines(grammarPath), out var errors);
            sc.True(errors.Count == 0, "docs/log-grammar.tsv parses: " + string.Join("; ", errors.Take(5)));
            var classes = LogGrammar.DefaultClasses(Parts);
            var compiled = rows.Select(r => (Row: r, Rx: LogGrammar.LineRegex(r, classes))).ToList();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int unmatched = 0;
            foreach (var (scenario, raw) in lines)
            {
                string? channel = null, text = null;
                if (raw.StartsWith(ModuleHost.LogPrefix, StringComparison.Ordinal)) { channel = ModuleHost.LogPrefix; text = raw.Substring(ModuleHost.LogPrefix.Length); }
                else if (raw.StartsWith(HookHub.LogPrefix, StringComparison.Ordinal)) { channel = HookHub.LogPrefix; text = raw.Substring(HookHub.LogPrefix.Length); }
                else if (raw.StartsWith("file:", StringComparison.Ordinal)) { int tab = raw.IndexOf('\t'); channel = raw.Substring(0, tab); text = raw.Substring(tab + 1); }
                else if (raw.StartsWith("gate:", StringComparison.Ordinal)) { channel = "gate"; text = raw.Substring(5); }
                if (channel == null)
                {
                    sc.True(false, scenario + ": a line of no channel: " + raw);
                    unmatched++;
                    continue;
                }

                var hit = compiled.Where(c => LogGrammar.ChannelText(c.Row.Channel) == channel && c.Rx.IsMatch(text!)).ToList();
                sc.True(hit.Count > 0, scenario + ": line matches no row of docs/log-grammar.tsv: " + raw);
                if (hit.Count == 0)
                    unmatched++;
                foreach (var h in hit)
                    seen.Add(h.Row.Id);
            }

            if (!partial)
                foreach (var r in rows.Where(r => r.Coverage == "g10"))
                    sc.True(seen.Contains(r.Id), "row " + r.Id + " (coverage g10) was printed by no scenario: " + r.Template);
            sc.True(lines.Count > 0, "lines were checked: " + lines.Count + " (unmatched " + unmatched + ")");
        }
    }
}
