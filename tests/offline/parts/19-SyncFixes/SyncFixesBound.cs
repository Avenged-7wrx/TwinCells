// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.SyncFixes (M1 batch B10a-cont; tests-matrix 1.2 rows 19; migration design 4.1 row B10 "G9 bound
// PaletteChecks x2, CineGateChecks (+51 source mutants alone), ElevatorRideChecks without the pin section"; the later row
// SyncFixes.suites of tests/offline/parts/suites.json moved in). Part 19 (CoopSyncFixes) offline: its install fails at its
// first native subscription (G10 install-once), so these modes call the part's own members, never its Initialize, and patch
// nothing. Alpha2 ran the five entries of its CoopSyncFixes row (alpha2-pack tests/suites.json) on the CoopSyncFixes
// sources compiled with each checks file; here the checks run against the CoopSyncFixes inside TwinCells.dll (the shipped
// bytes, through its InternalsVisibleTo of TwinCells.Tests.Parts), one named result line per check:
//   palette            PaletteChecks (Alpha2 entry palette): Test-Palette.ps1 ran them with COOP_TWO_PLAYER_COLORS unset;
//                      G9's child starts without COOP_* variables and this mode unsets it too. 20 checks.
//   palette-pair       the same checks with COOP_TWO_PLAYER_COLORS=1 (entry palette-pair, Test-Palette.ps1 -PairProfile).
//                      TwoPlayerColors is a static readonly field of CoopSyncFixes, read once by its type initializer, so
//                      the variable is set here before anything touches CoopSyncFixes (RunPalette is a separate method that
//                      is never inlined; nothing in this process reached CoopSyncFixes before). 20 checks.
//   cine-gate          CineGateChecks (entry cine-gate, CineGate-Test-Managed.ps1): the rule, the monitor and the compiled
//                      wiring, 435 checks; plus Alpha2's report line "checks=<n> failed=<f>" checked against the lines.
//   elevator           ElevatorRideChecks without the pin section (entry elevator, Elevator-Test-Managed.ps1; M1 deletes the
//                      pins, port review 6 P2): its rules and csf groups; plus the driver's floor (MinimumChecks 150)
//                      and its failure list checked against the lines. NET batch 2 also exercises host STATE scheduling.
//   wire-epoch         NET batch 2's host stamping, address validation, wire bytes and allocations on managed fixtures.
//   cine-gate-mutants  the 51 source mutants of CineGate-Test-Mutants.ps1 (entry cine-gate-mutants; tests-matrix 1.3: "keep the
//                      51 cine-gate mutants as a source-level run on the M1 CSF sources compiled alone"). The 39 files of
//                      parts/19-SyncFixes (parts/order.tsv order, line ends LF) and this folder's CineGateChecks.cs are
//                      compiled in memory with the Roslyn of pwsh (assembly name TwinCells.Tests.Parts, so TwinCells.dll's
//                      InternalsVisibleTo applies; CoopSyncFixes then names the source type, CS0436 suppressed) against
//                      TwinCells.dll, the build's worker, RefDir's DCCM files and the compile form of RefDir's GameProxy
//                      (build/retarget-gameproxy.ps1's AssemblyRef row copy, done here in memory and checked against the
//                      compile and runtime-source rows of build/refs-manifest.tsv). The unmutated set must compile and pass
//                      every check; then each mutant (each find exactly once in CoopSyncFixes.Manifest.cs at that point, as
//                      Alpha2's) must compile without an error or a warning the unmutated set does not have (Alpha2's
//                      Add-Type turned warnings into errors: "broken") and must fail at least one check ("killed"). Each
//                      compiled set is loaded into a collectible context of its own that resolves through this suite's
//                      context, run, and unloaded.
// Never reads the audit pair, the game install or a save; no game, no VM, no network; nothing is patched or hooked.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class SyncFixesBound
    {
        private const string PairSwitch = "COOP_TWO_PLAYER_COLORS";

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            switch (mode)
            {
                case "palette":
                    Palette(run, false);
                    break;
                case "palette-pair":
                    Palette(run, true);
                    break;
                case "cine-gate":
                    CineGate(run);
                    break;
                case "elevator":
                    Elevator(run);
                    break;
                case "wire-epoch":
                    run.Lines.AddRange(global::CoopSyncFixesWireEpochChecks.Run());
                    break;
                case "cine-gate-mutants":
                    Mutants(run, settings);
                    break;
                default:
                    throw new ArgumentException("unknown mode " + mode);
            }

            return run.Lines;
        }

        // ---------------------------------------------------------------- palette, palette-pair
        private static void Palette(BoundRun run, bool pair)
        {
            string? prior = Environment.GetEnvironmentVariable(PairSwitch);
            try
            {
                Environment.SetEnvironmentVariable(PairSwitch, pair ? "1" : null);
                RunPalette(run, pair);
            }
            finally
            {
                Environment.SetEnvironmentVariable(PairSwitch, prior);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunPalette(BoundRun run, bool pair)
        {
            var lines = new List<string>();
            global::CoopSyncFixesPaletteChecks.RunPaletteChecks(pair, lines);
            run.Lines.AddRange(lines);
        }

        // ---------------------------------------------------------------- cine-gate
        private static void CineGate(BoundRun run)
        {
            var lines = new List<string>();
            string[] report = global::CoopSyncFixesCineGateChecks.RunCineGateChecks(lines);
            run.Lines.AddRange(lines);
            string want = "checks=" + lines.Count + " failed=" + lines.Count(l => l.StartsWith("FAIL ", StringComparison.Ordinal));
            run.Check("cine-gate-report", report.Length == 1 + lines.Count(l => l.StartsWith("FAIL ", StringComparison.Ordinal)) && report[0] == want,
                      "report '" + (report.Length > 0 ? report[0] : "") + "', expected '" + want + "'");
        }

        // ---------------------------------------------------------------- elevator
        private static void Elevator(BoundRun run)
        {
            string[] failed = global::CoopSyncFixesElevatorRideChecks.Run(null!, out int total, out _);
            var lines = global::CoopSyncFixesElevatorRideChecks.Results.ToList();
            run.Lines.AddRange(lines);
            var failLines = lines.Where(l => l.StartsWith("FAIL ", StringComparison.Ordinal)).Select(l => l.Substring(5)).ToList();
            // Elevator-Test-Managed.ps1: "RESULT: FAIL only $total checks ran" below its MinimumChecks=150
            run.Check("elevator-report", total == lines.Count && total >= 150 && failed.SequenceEqual(failLines),
                      "total=" + total + " lines=" + lines.Count + " failed=[" + string.Join(" | ", failed) + "] (MinimumChecks 150)");
        }

        // ---------------------------------------------------------------- cine-gate-mutants
        // Alpha2 CineGate-Test-Mutants.ps1 (71644517), its $mutants table in its order: name, find1, replace1[, find2,
        // replace2]; "\n" is its $n. Generated from the script's own table, not retyped.
        private static readonly string[][] MutantTable =
        {
            // the rule
            new[] { "no-cine-holds", "if(!cine)return CineGateNone;", "if(!cine)return CineGateHoldAlpha1;" },
            new[] { "alpha1-ignored", "        if(alpha1Rule)return CineGateHoldAlpha1;\n", "" },
            new[] { "transition-ignored", "        if(levelTransition)return CineGateHoldTransition;\n", "" },
            new[] { "transition-after-identity", "if(levelTransition)return CineGateHoldTransition;", "if(levelTransition && identityReady)return CineGateHoldTransition;" },
            new[] { "identity-ignored", "        if(!identityReady)return CineGateHoldIdentity;\n", "" },
            new[] { "hero-live-ignored", "if(!heroLive || heroLevel==IntPtr.Zero", "if(heroLevel==IntPtr.Zero" },
            new[] { "null-pointers-ignored", "heroLevel==IntPtr.Zero || trackedLevel==IntPtr.Zero)return CineGateHoldNoLevel;", "false)return CineGateHoldNoLevel;" },
            new[] { "branch-ignored", "return heroLevel==trackedLevel?CineGateOpen:CineGateHoldBranch;", "return CineGateOpen;" },
            new[] { "branch-inverted", "heroLevel==trackedLevel?CineGateOpen", "heroLevel!=trackedLevel?CineGateOpen" },
            new[] { "alpha1-behaviour-restored", "return heroLevel==trackedLevel?CineGateOpen:CineGateHoldBranch;", "return CineGateHoldAlpha1;" },
            new[] { "holds-strict", "verdict>=CineGateHoldTransition", "verdict>CineGateHoldTransition" },
            new[] { "holds-open", "verdict>=CineGateHoldTransition", "verdict>=CineGateOpen" },
            new[] { "reason-renamed", "CineGateHoldBranch=>\"branch-not-reconciled\"", "CineGateHoldBranch=>\"branch\"" },
            // the monitor
            new[] { "range-unchecked", "if(verdict<CineGateNone || verdict>=CineGateVerdicts)throw new ArgumentOutOfRangeException(nameof(verdict));", "" },
            new[] { "switch-not-closed", "if(cine!=Cine && Cine!=IntPtr.Zero)line=Close(nowMs);", "if(cine==IntPtr.Zero && Cine!=IntPtr.Zero)line=Close(nowMs);" },
            new[] { "frames-not-cleared", "LongMark=0;Array.Clear(Frames,0,Frames.Length);Episodes++;", "LongMark=0;Episodes++;" },
            new[] { "episodes-not-counted", "Array.Clear(Frames,0,Frames.Length);Episodes++;}", "Array.Clear(Frames,0,Frames.Length);Episodes+=0;}" },
            new[] { "change-not-logged", "line??=Type+\" now \"", "var unused=Type+\" now \"" },
            new[] { "verdict-not-updated", "+\")\";Verdict=verdict;}", "+\")\";}" },
            new[] { "totals-not-counted", "Frames[verdict]++;Totals[verdict]++;", "Frames[verdict]++;" },
            new[] { "long-mark-not-advanced", "{LongMark++;line??=", "{line??=" },
            new[] { "long-marks-ignored", "if(LongMark<LongMarksMs.Length && nowMs-StartedMs>=LongMarksMs[LongMark])", "if(LongMark<0 && nowMs-StartedMs>=LongMarksMs[LongMark])" },
            new[] { "close-keeps-type", "Cine=IntPtr.Zero;Type=null;Verdict=CineGateNone;return line;", "Cine=IntPtr.Zero;Verdict=CineGateNone;return line;" },
            new[] { "held-counts-open", "for(int v=CineGateHoldTransition;v<CineGateVerdicts;v++)", "for(int v=CineGateOpen;v<CineGateVerdicts;v++)" },
            new[] { "seconds-truncated", "ToString(\"0.0\",", "ToString(\"0\"," },
            new[] { "burst-off-by-one", "windowLines>=LogBurst", "windowLines>LogBurst" },
            new[] { "window-never-renews", "nowMs-windowStart>=LogWindowMs", "nowMs-windowStart>=LogWindowMs*1000" },
            new[] { "clock-back-ignored", "nowMs<windowStart || ", "" },
            new[] { "suppressed-unreported", "if(pendingSuppressed>0){line+=\" (+\"+pendingSuppressed+\" gate lines suppressed)\";pendingSuppressed=0;}", "" },
            new[] { "suppressed-repeated", "gate lines suppressed)\";pendingSuppressed=0;}", "gate lines suppressed)\";}" },
            new[] { "fault-limit-late", "Faults>=FaultLimit", "Faults>FaultLimit" },
            new[] { "latch-not-set", "Latched=true;LinesWritten++;", "Latched=false;LinesWritten++;" },
            new[] { "latch-repeats", "if(!Latched && Faults>=FaultLimit)", "if(Faults>=FaultLimit)" },
            new[] { "latch-ignored", "UseAlpha1=>Alpha1Rule || Latched", "UseAlpha1=>Alpha1Rule" },
            new[] { "switch-ignored", "UseAlpha1=>Alpha1Rule || Latched", "UseAlpha1=>Latched" },
            new[] { "burst-raised", "LogBurst=12;", "LogBurst=24;" },
            new[] { "fault-limit-raised", "FaultLimit=3,", "FaultLimit=5," },
            // the wiring
            new[] { "wrapper-alpha1", "&& HoldConsumeForCinematic())return false;", "&& dc.pr.Game.Class.ME?.curCine!=null)return false;" },
            new[] { "wrapper-never-holds", "&& HoldConsumeForCinematic())return false;", "&& false)return false;" },
            new[] { "wrapper-host-too", "net!=null && !net.IsHost && HoldConsumeForCinematic()", "net!=null && HoldConsumeForCinematic()" },
            new[] { "wrapper-activation-switch-ignored", "if(!Disabled(\"ACTIVATION\") && net!=null && !net.IsHost && HoldConsumeForCinematic())", "if(net!=null && !net.IsHost && HoldConsumeForCinematic())" },
            new[] { "transition-read-dropped", "transition=cine is dc.cine.LevelTransition;", "transition=false;" },
            new[] { "ready-read-dropped", "ready=(bool)(CineGateReadyField??=Mobs.GetField(\"s_levelIdentityReady\",Flags)).GetValue(null);", "ready=(CineGateReadyField??=null)==null;" },
            new[] { "tracked-read-dropped", "var tracked=(CineGateTrackedField??=Mobs.GetField(\"currentLevel\",Flags)).GetValue(null) as Level;", "var tracked=(CineGateTrackedField??=null)==null?level:null;" },
            new[] { "destroyed-ignored", "heroLive=hero!=null && !hero.destroyed && level!=null && !level.destroyed;", "heroLive=hero!=null && level!=null;" },
            new[] { "alpha1-switch-unread", "CineGate.Alpha1Rule=Disabled(\"CINEGATE\");", "" },
            new[] { "alpha1-latch-unread", "bool alpha1=CineGate.UseAlpha1,", "bool alpha1=false," },
            new[] { "close-catch-narrowed", "catch(Exception error){try{LogCineGate(CineGate.Fault(error,now),true);}catch{}}", "catch(InvalidCastException error){try{LogCineGate(CineGate.Fault(error,now),true);}catch{}}" },
            new[] { "fault-not-reported", "            try{LogCineGate(CineGate.Fault(error,now),true);}catch{}\n            return true;", "            _=error;\n            return true;" },
            new[] { "close-not-observed", "try{LogCineGate(CineGate.Observe(IntPtr.Zero,null,CineGateNone,now),false);}", "try{}" },
            new[] { "mode-line-dropped", "Log.Information(\"[CoopSyncFixes] Cinematic gate: {CineGateMode:l}\",", "Log.Information(\"{CineGateMode:l}\"," },
        };

        private const string CsfFolder = "19-SyncFixes";
        private const string ManifestFile = "CoopSyncFixes.Manifest.cs";
        private const string ChecksFile = "CineGateChecks.cs";
        private const string ChecksType = "CoopSyncFixesCineGateChecks";

        /// <summary>The path build/gates/G9.ps1 compiled this file from (its suite folder, the repository's or a copy).</summary>
        private static string ThisFile([CallerFilePath] string path = "") => path;

        private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b));

        /// <summary>build/retarget-gameproxy.ps1 in memory: the System.Private.CoreLib AssemblyRef row of the runtime GameProxy
        /// gets the bytes of its mscorlib row (Roslyn reports CS0012 and CS1545 against the runtime file).</summary>
        private static byte[] RetargetGameProxy(byte[] bytes)
        {
            var copy = (byte[])bytes.Clone();
            using var pe = new PEReader(new MemoryStream(bytes, false));
            var md = pe.GetMetadataReader();
            int start = pe.PEHeaders.MetadataStartOffset;
            int offset = md.GetTableMetadataOffset(TableIndex.AssemblyRef);
            int size = md.GetTableRowSize(TableIndex.AssemblyRef);
            int row = 0, mscorlib = 0, corelib = 0;
            foreach (var h in md.AssemblyReferences)
            {
                row++;
                string name = md.GetString(md.GetAssemblyReference(h).Name);
                if (name == "mscorlib")
                    mscorlib = row;
                else if (name == "System.Private.CoreLib")
                    corelib = row;
            }

            if (mscorlib == 0 || corelib == 0)
                throw new InvalidOperationException("GameProxy.dll has no mscorlib and System.Private.CoreLib AssemblyRef pair");
            Array.Copy(copy, start + offset + (mscorlib - 1) * size, copy, start + offset + (corelib - 1) * size, size);
            return copy;
        }

        private sealed class MutantContext : AssemblyLoadContext
        {
            private readonly AssemblyLoadContext _suite;

            public MutantContext(AssemblyLoadContext suite) : base("twincells-g9-csf-mutant", isCollectible: true)
            {
                _suite = suite;
            }

            protected override Assembly? Load(AssemblyName assemblyName) => _suite.LoadFromAssemblyName(assemblyName);
        }

        /// <summary>Loads one compiled set into a collectible context of its own, runs its CineGateChecks into
        /// <paramref name="lines"/> and unloads the context; returns the exception text, if the checks threw.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string? RunSet(byte[] image, AssemblyLoadContext suite, List<string> lines)
        {
            var ctx = new MutantContext(suite);
            try
            {
                var asm = ctx.LoadFromStream(new MemoryStream(image, false));
                var method = asm.GetType(ChecksType, true)!.GetMethod("RunCineGateChecks") ?? throw new MissingMethodException(ChecksType, "RunCineGateChecks");
                method.Invoke(null, new object[] { lines });
                return null;
            }
            catch (Exception ex)
            {
                var inner = ex;
                while (inner is TargetInvocationException && inner.InnerException != null)
                    inner = inner.InnerException;
                return inner.GetType().Name + ": " + inner.Message;
            }
            finally
            {
                ctx.Unload();
            }
        }

        private static Dictionary<string, int> Warnings(IEnumerable<Diagnostic> diagnostics) =>
            diagnostics.Where(d => d.Severity == DiagnosticSeverity.Warning && !d.IsSuppressed)
                       .GroupBy(d => d.Id + " " + d.GetMessage(CultureInfo.InvariantCulture), StringComparer.Ordinal)
                       .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        private static byte[]? Emit(CSharpCompilation compilation, out string? error, out Dictionary<string, int> warnings)
        {
            using var ms = new MemoryStream();
            var result = compilation.Emit(ms);
            warnings = Warnings(result.Diagnostics);
            var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (!result.Success)
            {
                error = errors.Count + " error(s), first " + (errors.Count > 0 ? errors[0].ToString() : "(none)");
                return null;
            }

            error = null;
            return ms.ToArray();
        }

        private static void Mutants(BoundRun run, IReadOnlyDictionary<string, string> settings)
        {
            string repo = settings["RepoRoot"], refDir = settings["RefDir"], modDir = settings["ModDir"];
            string checksPath = Path.Combine(Path.GetDirectoryName(ThisFile())!, ChecksFile);
            if (!File.Exists(checksPath))
                throw new FileNotFoundException("the suite folder's " + ChecksFile + " is missing", checksPath);

            // the 39 files of parts/19-SyncFixes in parts/order.tsv order (the build's compile order of the part)
            var files = new List<string>();
            foreach (var l in File.ReadAllLines(Path.Combine(repo, "parts", "order.tsv")))
            {
                if (l.Length == 0 || l.StartsWith("#", StringComparison.Ordinal))
                    continue;
                var c = l.Split('\t');
                if (c.Length >= 5 && c[1] == CsfFolder && c[4] != "deleted")
                    files.Add(c[2]);
            }

            run.Check("mutants-sources", files.Count == 39 && files.Contains(ManifestFile) && files.All(f => File.Exists(Path.Combine(repo, "parts", CsfFolder, f))),
                      files.Count + " parts/order.tsv rows of " + CsfFolder + " (39 expected, with " + ManifestFile + ", each file present)");

            // the compile form of RefDir's GameProxy, checked against both rows of build/refs-manifest.tsv
            string? compilePin = null, runtimePin = null;
            foreach (var l in File.ReadAllLines(Path.Combine(repo, "build", "refs-manifest.tsv")))
            {
                var c = l.Split('\t');
                if (c.Length >= 4 && c[0] == "GameProxy.dll" && c[1] == "compile")
                    compilePin = c[3];
                else if (c.Length >= 4 && c[0] == "GameProxy.dll" && c[1] == "runtime-source")
                    runtimePin = c[3];
            }

            byte[] runtimeProxy = File.ReadAllBytes(Path.Combine(refDir, "GameProxy.dll"));
            if (compilePin == null || runtimePin == null || Sha(runtimeProxy) != runtimePin)
                throw new InvalidOperationException("RefDir's GameProxy.dll is not the runtime-source row of build/refs-manifest.tsv (" + Sha(runtimeProxy) + ")");
            byte[] compileProxy = RetargetGameProxy(runtimeProxy);
            if (Sha(compileProxy) != compilePin)
                throw new InvalidOperationException("the retargeted GameProxy is " + Sha(compileProxy) + ", not the compile row of build/refs-manifest.tsv " + compilePin);

            var refs = new List<MetadataReference>();
            string refPack = Path.Combine(AppContext.BaseDirectory, "ref");
            foreach (var f in Directory.GetFiles(refPack, "*.dll").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                refs.Add(MetadataReference.CreateFromFile(f));
            refs.Add(MetadataReference.CreateFromFile(Path.Combine(modDir, "TwinCells.dll")));
            refs.Add(MetadataReference.CreateFromFile(Path.Combine(modDir, "TwinCells.SteamWorker.dll")));
            refs.Add(MetadataReference.CreateFromImage(compileProxy));
            foreach (var f in Directory.GetFiles(refDir, "*.dll").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (string.Equals(Path.GetFileName(f), "GameProxy.dll", StringComparison.OrdinalIgnoreCase))
                    continue;
                try { AssemblyName.GetAssemblyName(f); } catch (BadImageFormatException) { continue; }   // native DLLs of the host folder
                refs.Add(MetadataReference.CreateFromFile(f));
            }

            // G9.ps1 Compile-Exact's parse options (C# 14, its defines)
            if (!LanguageVersionFacts.TryParse("14.0", out var languageVersion))
                throw new InvalidOperationException("C# 14 is not supported by this Roslyn");
            var parse = new CSharpParseOptions(languageVersion, DocumentationMode.None, SourceCodeKind.Regular, new[] { "TRACE", "DEBUG", "NET", "NET10_0", "NETCOREAPP" });
            string Text(string path) => File.ReadAllText(path).Replace("\r\n", "\n");
            var trees = new List<SyntaxTree>();
            SyntaxTree? manifestTree = null;
            string manifestText = "";
            foreach (var f in files)
            {
                string text = Text(Path.Combine(repo, "parts", CsfFolder, f));
                var tree = CSharpSyntaxTree.ParseText(text, parse, "parts/" + CsfFolder + "/" + f, System.Text.Encoding.UTF8);
                trees.Add(tree);
                if (f == ManifestFile)
                {
                    manifestTree = tree;
                    manifestText = text;
                }
            }

            trees.Add(CSharpSyntaxTree.ParseText(Text(checksPath), parse, "tests/offline/parts/" + CsfFolder + "/" + ChecksFile, System.Text.Encoding.UTF8));
            var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithOptimizationLevel(OptimizationLevel.Debug).WithDeterministic(true)
                .WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic> { ["CS0436"] = ReportDiagnostic.Suppress, ["CS1701"] = ReportDiagnostic.Suppress, ["CS1702"] = ReportDiagnostic.Suppress });
            var baseline = CSharpCompilation.Create("TwinCells.Tests.Parts", trees, refs, options);
            var suiteContext = AssemblyLoadContext.GetLoadContext(typeof(ModuleHost).Assembly) ?? AssemblyLoadContext.Default;

            // the unmutated set: compiles, and every check passes
            byte[]? baseImage = Emit(baseline, out string? baseError, out var baseWarnings);
            var baseLines = new List<string>();
            string? baseThrew = baseImage == null ? null : RunSet(baseImage, suiteContext, baseLines);
            int baseFailed = baseLines.Count(l => !l.StartsWith("PASS ", StringComparison.Ordinal));
            run.Check("mutants-baseline", baseImage != null && baseThrew == null && baseLines.Count > 0 && baseFailed == 0,
                      baseImage == null ? "the unmutated set does not compile: " + baseError
                      : "the unmutated set: " + baseLines.Count + " checks, " + baseFailed + " failed" + (baseThrew == null ? "" : ", threw " + baseThrew)
                        + " (first failure: " + baseLines.FirstOrDefault(l => !l.StartsWith("PASS ", StringComparison.Ordinal)) + ")");
            if (baseImage == null || manifestTree == null)
                return;

            int killed = 0, survived = 0, broken = 0;
            foreach (var m in MutantTable)
            {
                string name = m[0], text = manifestText, problem = "";
                for (int i = 1; i + 1 < m.Length && problem.Length == 0; i += 2)
                {
                    int count = 0, at = text.IndexOf(m[i], StringComparison.Ordinal);
                    while (at >= 0) { count++; at = text.IndexOf(m[i], at + m[i].Length, StringComparison.Ordinal); }   // non-overlapping, as Alpha2's [regex]::Matches
                    if (count != 1)
                        problem = "pattern " + ((i + 1) / 2) + " found " + count + " times";
                    else
                        text = text.Replace(m[i], m[i + 1]);
                }

                if (problem.Length > 0)
                {
                    broken++;
                    run.Check("mutant-" + name, false, "broken (" + problem + ")");
                    continue;
                }

                var mutated = baseline.ReplaceSyntaxTree(manifestTree, CSharpSyntaxTree.ParseText(text, parse, manifestTree.FilePath, System.Text.Encoding.UTF8));
                byte[]? image = Emit(mutated, out string? error, out var warnings);
                string? added = warnings.Where(w => !baseWarnings.TryGetValue(w.Key, out int n) || w.Value > n).Select(w => w.Key).FirstOrDefault();
                if (image == null || added != null)
                {
                    broken++;
                    run.Check("mutant-" + name, false, "broken (" + (image == null ? "does not compile: " + error : "a new warning: " + added) + ")");
                    continue;
                }

                var lines = new List<string>();
                string? threw = RunSet(image, suiteContext, lines);
                int failedChecks = lines.Count(l => !l.StartsWith("PASS ", StringComparison.Ordinal));
                if (threw != null || failedChecks > 0)
                {
                    killed++;
                    run.Check("mutant-" + name, true);
                }
                else
                {
                    survived++;
                    run.Check("mutant-" + name, false, "survived (" + lines.Count + " checks pass)");
                }
            }

            // Alpha2's verdict: "MUTANTS: 51 killed=51 survived=0 broken=0"
            run.Check("mutants-summary", MutantTable.Length == 51 && killed == 51 && survived == 0 && broken == 0,
                      "MUTANTS: " + MutantTable.Length + " killed=" + killed + " survived=" + survived + " broken=" + broken);
        }
    }
}
