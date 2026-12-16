// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Syntax-tree unit tests of build/lib/PartsPass.cs (M1 B1a) on sample sources. tests/offline/Run-OfflineTests.ps1
// compiles this file with TestKit.cs and PartsPass.cs (Roslyn of the pinned pwsh 7 as a reference) and runs every Test*
// method. Each test builds a small compilation in memory: a stand-in of the M1 platform API (HookHub, PatchCounters,
// ModuleId) and of HarmonyLib, a "legacy" target type, and one or more parts/ files; it runs the pass and checks the
// rewritten text, the G-PATCH data lines, the report and, where it matters, the emitted IL flags and run-time behaviour
// of the rewritten code (loaded into a collectible context). Nothing is written to disk.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TwinCells.Build;

namespace TwinCells.Tests.Offline
{
    public static class PartsPassTests
    {
        // ---------------------------------------------------------------- samples
        const string Platform = """
            using System;
            using System.Collections.Generic;
            using System.Reflection;
            namespace HarmonyLib
            {
                public class HarmonyMethod { public int priority = -1; public MethodInfo method; }
                // review round 5: Harmony is IDisposable (Dispose = UnpatchSelf); Patch/Patches are its patch records
                public class Patch { public MethodInfo PatchMethod { get; set; } public string owner; }
                public class Patches { public System.Collections.Generic.List<Patch> Prefixes = new System.Collections.Generic.List<Patch>(); }
                public class Harmony : IDisposable
                {
                    public Harmony(string id) { }
                    public void Dispose() { }
                    public string Id => "";
                    public MethodInfo Patch(MethodBase original, HarmonyMethod prefix = null, HarmonyMethod postfix = null, HarmonyMethod transpiler = null, HarmonyMethod finalizer = null) => null;
                    public void PatchAll() { }
                    public void UnpatchSelf() { }
                    public static Harmony CreateAndPatchAll(Type type, string harmonyInstanceId = null) => null;
                    public static object GetPatchInfo(MethodBase method) => null;
                    public static MethodInfo ReversePatch(MethodBase original, HarmonyMethod standin) => null;
                    public ReversePatcher CreateReversePatcher(MethodBase original, HarmonyMethod standin) => null;
                    public PatchProcessor CreateProcessor(MethodBase original) => null;
                }
                public class ReversePatcher { public MethodInfo Patch() => null; }
                public class PatchProcessor { public MethodInfo Patch() => null; }
            }
            namespace dc
            {
                public static class Hook_Entity
                {
                    public static event Action<int> applyAttackResult;
                    public static void Raise() => applyAttackResult?.Invoke(0);
                }
            }
            namespace TwinCells.Platform
            {
                public enum ModuleId { None = 0, CorpseRotation = 1, DeadCamera = 2, Diag = 3, SteamInvite = 18, SyncFixes = 19 }
                public static class HookHub
                {
                    public static MethodBase Method(Type type, string name, params Type[] args) => null;
                    public static MethodBase Ctor(Type type, params Type[] args) => null;
                    public static MethodBase Getter(Type type, string name) => null;
                    public static MethodBase Setter(Type type, string name) => null;
                    public static MethodBase Explicit(Type iface, string name, Type impl) => null;
                    public static MethodBase Dccm(string type, string member, string signature) => null;
                    public static MethodBase Nested(Type type, string prefix) => null;
                    public static EventInfo Event(Type type, string name) => null;
                    public static HarmonyLib.HarmonyMethod Prefix(Type type, string name, int priority = -1, string[] before = null, string[] after = null) => null;
                    public static HarmonyLib.HarmonyMethod Postfix(Type type, string name, int priority = -1, string[] before = null, string[] after = null) => null;
                    public static HarmonyLib.HarmonyMethod Finalizer(Type type, string name, int priority = -1, string[] before = null, string[] after = null) => null;
                    public static HarmonyLib.HarmonyMethod Transpiler(Type type, string name, int priority = -1, string[] before = null, string[] after = null) => null;
                    public static void Patch(ModuleId module, HarmonyLib.Harmony harmony, MethodBase target, HarmonyLib.HarmonyMethod prefix = null, HarmonyLib.HarmonyMethod postfix = null, HarmonyLib.HarmonyMethod transpiler = null, HarmonyLib.HarmonyMethod finalizer = null) { }
                    public static void AddEvent(ModuleId module, EventInfo ev, Delegate handler, MethodBase probe = null) { }
                    public static void Unpatch(ModuleId module, HarmonyLib.Harmony harmony, MethodBase target, MethodInfo patch) { }
                    // M1 B3a (gap G-B3-8): the reverse-patch route
                    public static MethodInfo ReversePatch(ModuleId module, MethodBase original, MethodBase standin) => null;
                    public static void Remove(ModuleId module, string key, Delegate handler) { }
                    public static void Add<T>(ModuleId module, string key, T handler, Action<T> add, Action<T> remove, MethodBase probe = null) where T : Delegate { }
                    public static void Matched(int sites) => throw new InvalidOperationException("not rewritten");
                    public static void Matched(int slot, int sites) { PatchCounters.Log.Add("matched " + slot + "=" + sites); }
                    // M1 B7a (gap G3-P-4): the report of a transpiler with a row per target
                    public static void Matched(int slot, int sites, MethodBase original) { PatchCounters.Log.Add("matched " + slot + "=" + sites + "@" + (original == null ? "null" : original.Name)); }
                    // review round 4 (finding H5/H6): members no hookhub-api.tsv row names
                    public static bool Verbose;
                    public static List<string> Journal => PatchCounters.Log;
                    public static class Tx { public static void Begin(ModuleId module) { } }
                }
                public static class PatchCounters
                {
                    public static readonly List<string> Log = new List<string>();
                    public static void Hit(int slot) { Log.Add(slot.ToString()); }
                    public static void Hit(int slot, int sub) { Log.Add(slot + ":" + sub); }
                }
            }
            // review round 4 (findings R17/R18): stand-ins of the native install routes of ModCore and HaxeProxy
            namespace ModCore
            {
                // review round 5 (minor finding "HashlinkHooks::Instance is never consulted"): as in ModCore, Instance and
                // Logger are declared on the generic base of the module
                public abstract class Module<T> where T : Module<T>, new()
                {
                    public static T Instance { get; } = new T();
                    public object Logger => null;
                }
            }
            namespace ModCore.Modules
            {
                public sealed class HashlinkHooks : ModCore.Module<HashlinkHooks>
                {
                    public object CreateHook(string type, string name, Delegate hook, bool late) => null;
                    public sealed class HookHandle { public void Enable() { } }
                }
                public sealed class NativeHooks { public static object CreateHook(IntPtr target, IntPtr hook, bool enable) => null; }
            }
            // M1 B6a: the D-M1-08 file pin helper (src/Startup/EnvironmentPins.Files.cs) and a decoy of the same simple name
            namespace TwinCells.Startup
            {
                public static class EnvironmentPins
                {
                    public static bool FileMatches(string fileName) => fileName != null;
                    public static bool Other(string fileName) => fileName != null;
                }
            }
            namespace Decoy
            {
                public static class EnvironmentPins { public static bool FileMatches(string fileName) => fileName != null; }
            }
            namespace HaxeProxy.Runtime.Internals
            {
                public static class HaxeProxyHelper
                {
                    public static void AddHook(int index, Delegate hook) { }
                    public static void RemoveHook(int index, Delegate hook) { }
                    public static T GetProxy<T>(object value) => default;
                }
            }
            """;

        const string Legacy = """
            using System;
            namespace Legacy
            {
                public class Target
                {
                    public void Foo(int x) { }
                    public void Foo(string s) { }
                    public static int Bar() => 1;
                    private static void Baz() { }
                    private void Qux() { }
                    public int Prop => 3;
                }
                public interface IHero { void OnHeroUpdate(double dt); }
                public class Hero : IHero { void IHero.OnHeroUpdate(double dt) { } }
            }
            // review round 6: the legacy type of the reviewed unsafe-accessor rows (SRC CoopSyncFixes.WireEpoch.cs:246-248)
            public sealed class NetNode { object _sync = new object(); object _clientsLock = new object(); bool _useSteamTransport; int _other; public override string ToString() => _sync.ToString() + _clientsLock + _useSteamTransport + _other; }
            """;

        const string Basic = """
            using System;
            using HarmonyLib;
            using TwinCells.Platform;

            public static class CorpsePatch
            {
                public static void Install(Harmony h)
                {
                    HookHub.Patch(ModuleId.CorpseRotation, h, HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)),
                        postfix: HookHub.Postfix(typeof(CorpsePatch), nameof(AfterBar)));
                    HookHub.Patch(ModuleId.CorpseRotation, h, HookHub.Method(typeof(Legacy.Target), "Qux"),
                        prefix: HookHub.Prefix(typeof(CorpsePatch), nameof(BeforeQux), priority: 600, after: new[] { "other.id" }));
                }

                static void AfterBar()
                {
                    Touched++;
                }

                static bool BeforeQux() => Touched >= 0;

                internal static int Touched;
            }
            """;
        const string BasicSubs = "01-CorpseRotation\tparts\tCorpsePatch::AfterBar\tpin\n01-CorpseRotation\tparts\tCorpsePatch::BeforeQux\tpin\n";

        const string Multi = """
            using System;
            using System.Reflection;
            using HarmonyLib;
            using TwinCells.Platform;

            public static class CameraPatch
            {
                public static void Install(Harmony h)
                {
                    HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), "Foo", typeof(int)), prefix: HookHub.Prefix(typeof(CameraPatch), nameof(Before)));
                    HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), "Foo", typeof(string)), prefix: HookHub.Prefix(typeof(CameraPatch), nameof(Before)));
                    HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)), postfix: HookHub.Postfix(typeof(CameraPatch), nameof(Reuse)));
                    HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), "Baz"), postfix: HookHub.Postfix(typeof(CameraPatch), nameof(Reuse)));
                }
                public static void DirectCall() { Before(); }
                static void Before() { }
                static void Reuse(ref int __result) { __result++; }
            }
            """;
        const string MultiSubs = "02-DeadCamera\tparts\tCameraPatch::Before\tcam\n02-DeadCamera\tparts\tCameraPatch::Reuse\tcam\n";

        const string Helper = """
            using System;
            using HarmonyLib;
            using TwinCells.Platform;

            public static class DiagHooks
            {
                static readonly Harmony Shared = new Harmony("diag.owner");
                public static void Install()
                {
                    Patch(typeof(Legacy.Target), nameof(Legacy.Target.Bar), pre: nameof(PreA));
                    Patch(typeof(Legacy.Target), "Baz", post: nameof(PostB));
                }
                private static void Patch(Type type, string name, string pre = null, string post = null)
                {
                    HookHub.Patch(ModuleId.Diag, Shared, HookHub.Method(type, name),
                        pre == null ? null : HookHub.Prefix(typeof(DiagHooks), pre),
                        post == null ? null : HookHub.Postfix(typeof(DiagHooks), post));
                }
                static void PreA() { }
                static void PostB() { }
            }
            """;
        const string HelperSubs = "03-Diag\tparts\tDiagHooks::PreA\ttiming\n03-Diag\tparts\tDiagHooks::PostB\ttiming\n";

        // ---------------------------------------------------------------- harness
        sealed class Part
        {
            public readonly string Folder, File, Text;
            public Part(string folder, string file, string text) { Folder = folder; File = file; Text = text; }
        }

        static CSharpParseOptions ParseOptions()
        {
            LanguageVersionFacts.TryParse("14.0", out var v);
            return new CSharpParseOptions(v, DocumentationMode.None, SourceCodeKind.Regular, Array.Empty<string>());
        }

        static PassInput Input(TestContext ctx, Part[] parts, string transpilers = "", string subfeatures = "", MetadataReference extraRef = null)
        {
            var po = ParseOptions();
            var input = new PassInput();
            var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(Legacy, po, "/_/legacy/Legacy.cs") };
            foreach (var p in parts)
            {
                var t = CSharpSyntaxTree.ParseText(p.Text, po, "/_/parts/" + p.Folder + "/" + p.File);
                trees.Add(t);
                input.Parts.Add(new PartSource { Tree = t, RelPath = "parts/" + p.Folder + "/" + p.File, Folder = p.Folder, Number = int.Parse(p.Folder.Substring(0, 2)), ModuleId = p.Folder.Substring(3) });
            }
            trees.Add(CSharpSyntaxTree.ParseText(Platform, po, "/_/src/Platform.cs"));
            var refs = Directory.GetFiles(ctx.Need("RefPackDir"), "*.dll").OrderBy(x => x, StringComparer.Ordinal)
                .Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToList();
            if (extraRef != null) refs.Add(extraRef);
            var co = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithOptimizationLevel(OptimizationLevel.Release)
                .WithDeterministic(true).WithNullableContextOptions(NullableContextOptions.Disable);
            input.Compilation = CSharpCompilation.Create("PartsPassSample", trees, refs, co);
            input.TranspilerLines.AddRange(Lines(transpilers));
            input.SubfeatureLines.AddRange(Lines(subfeatures));
            // review round 3: the repository's reviewed lists, as build.ps1 passes them
            var root = ctx.Need("RepoRoot");
            input.HookHubApiLines.AddRange(File.ReadAllLines(Path.Combine(root, "build", "hookhub-api.tsv")));
            input.RulesLines.AddRange(File.ReadAllLines(Path.Combine(root, "build", "partspass-rules.tsv")));
            // review round 5 (D-M1-30): the reviewed deny list
            input.DenyListLines.AddRange(File.ReadAllLines(Path.Combine(root, "build", "deny-list.tsv")));
            return input;
        }

        static PassResult Run(TestContext ctx, Part[] parts, string transpilers = "", string subfeatures = "") =>
            PartsPass.Run(Input(ctx, parts, transpilers, subfeatures));

        static IEnumerable<string> Lines(string s) => s.Length == 0 ? Array.Empty<string>() : s.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');

        static string Text(PassResult r, string file) => r.NewTrees.Single(t => t.FilePath.EndsWith("/" + file, StringComparison.Ordinal)).GetText().ToString();

        static void NoErrors(PassResult r) => TestContext.True(r.Errors.Count == 0, "unexpected errors: " + string.Join(" | ", r.Errors));

        static void HasError(PassResult r, string fragment) =>
            TestContext.True(r.Errors.Any(e => e.Contains(fragment, StringComparison.Ordinal)), "expected an error containing '" + fragment + "', got: " + (r.Errors.Count == 0 ? "none" : string.Join(" | ", r.Errors)));

        static void Contains(string text, string fragment, string what) =>
            TestContext.True(text.Contains(fragment, StringComparison.Ordinal), what + ": '" + fragment + "' not found in:\n" + text);

        static void LinesKept(PassResult r)
        {
            for (int i = 0; i < r.OldTrees.Count; i++)
                TestContext.Equal(BuildFacts.LineCount(r.OldTrees[i]), BuildFacts.LineCount(r.NewTrees[i]), "line count of " + r.NewTrees[i].FilePath);
        }

        static Assembly Load(PassResult r)
        {
            using var ms = new MemoryStream();
            var er = r.Output.Emit(ms);
            if (!er.Success)
                throw new TestFailure("rewritten code does not compile: " + string.Join(" | ", er.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(6)));
            ms.Position = 0;
            return new AssemblyLoadContext("partspass-" + Guid.NewGuid().ToString("N"), true).LoadFromStream(ms);
        }

        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        const MethodImplAttributes Jitp = MethodImplAttributes.NoInlining | MethodImplAttributes.NoOptimization;

        static MethodImplAttributes Flags(Assembly a, string type, string method) => a.GetType(type, true).GetMethod(method, All).MethodImplementationFlags;

        static void IsJitp(MethodBase m, string what) => TestContext.True((m.MethodImplementationFlags & Jitp) == Jitp, what + " lacks NoInlining|NoOptimization (" + m.MethodImplementationFlags + ")");

        static void NotJitp(MethodBase m, string what) => TestContext.True((m.MethodImplementationFlags & MethodImplAttributes.NoOptimization) == 0, what + " was given NoOptimization");

        static List<string> Log(Assembly a) => (List<string>)a.GetType("TwinCells.Platform.PatchCounters", true).GetField("Log").GetValue(null);

        // ---------------------------------------------------------------- empty parts/: a no-op
        public static void TestEmptyPartsIsNoOp(TestContext ctx)
        {
            var input = Input(ctx, new Part[0]);
            var r = PartsPass.Run(input);
            NoErrors(r);
            TestContext.True(ReferenceEquals(r.Output, input.Compilation), "the output compilation is the input compilation");
            TestContext.Equal(0, r.NewTrees.Count + r.PatchTargets.Count + r.PatchMethods.Count + r.Report.JitpMethods + r.Report.CounterSlots, "nothing produced");
            // M1 B3a: build/transpilers.tsv holds the rows of every part (migration design 2.1): a row of a part that is not built is
            // checked for its form only; a subfeatures.tsv row still needs a built part
            var stale = PartsPass.Run(Input(ctx, new Part[0], "1\t05-DownedAnchor\tX::T\tY::M()\t1\treported\t-", "05-DownedAnchor\tparts\tX::M\tsub"));
            TestContext.True(!stale.Errors.Any(e => e.StartsWith("build/transpilers.tsv", StringComparison.Ordinal)), "a transpilers.tsv row of an unbuilt part is accepted: " + string.Join(" | ", stale.Errors));
            HasError(stale, "build/subfeatures.tsv:1: part 05-DownedAnchor is not built");
            var other = PartsPass.Run(Input(ctx, new Part[0], "1\t05-Downed\tX::T\tY::M()\t1\treported\t-", ""));
            HasError(other, "build/transpilers.tsv:1: part 05-Downed is not a parts/ folder NN-ModuleId");
        }

        // M1 B3a (gap G2-B3-3): the expected count of build/transpilers.tsv is one positive decimal integer, the rule of the
        // run-time TranspilerRow.TryParse (src/Platform/TranspilerExpect.cs; tests/offline/platform/TranspilerExpectTests.cs
        // checks both rules on the same values); anything else fails the build, with no part built
        public static void TestTranspilerCountIsAPositiveInteger(TestContext ctx)
        {
            foreach (var bad in new[] { "0", "-1", "+1", " 1", "1 ", "0-2", "found 2", "1.0", "2147483648", "x" })
            {
                var r = PartsPass.Run(Input(ctx, new Part[0], "1\t05-DownedAnchor\tX::T\tY::M()\t" + bad + "\treported\t-", ""));
                HasError(r, "build/transpilers.tsv:1: expected count '" + bad + "' is not a positive integer");
            }

            foreach (var good in new[] { "1", "2", "7", "01" })
            {
                var r = PartsPass.Run(Input(ctx, new Part[0], "1\t05-DownedAnchor\tX::T\tY::M()\t" + good + "\treported\t-", ""));
                TestContext.True(r.Errors.Count == 0, "count '" + good + "' is accepted: " + string.Join(" | ", r.Errors));
            }

            // the committed file: 14 reported rows, every one of the pass's form (no part is built yet)
            var lines = File.ReadAllLines(Path.Combine(ctx.Need("RepoRoot"), "build", "transpilers.tsv"));
            var committed = PartsPass.Run(Input(ctx, new Part[0], string.Join("\n", lines), ""));
            TestContext.True(committed.Errors.Count == 0, "build/transpilers.tsv passes the pass's rules: " + string.Join(" | ", committed.Errors));
            // (the row count and the run-time parse of every row: tests/offline/platform/TranspilerExpectTests.cs)
        }

        // M1 B3a (gap G-B3-7): a transpiler helper that build/transpilers.tsv lists for two transpilers of its part has one
        // counter key whose target joins both targets; a helper with any other use is still refused
        public static void TestSharedTranspilerHelper(TestContext ctx)
        {
            const string rows = "1\t02-DeadCamera\tSharedTr::TrA\tLegacy.Target::Bar()\t1\treported\tSharedTr::Helper\n" +
                                "2\t02-DeadCamera\tSharedTr::TrB\tLegacy.Target::Qux()\t1\treported\tSharedTr::Helper";
            const string subs = "02-DeadCamera\tparts\tSharedTr::TrA\tsub\n02-DeadCamera\tparts\tSharedTr::TrB\tsub";
            var r = Run(ctx, new[] { new Part("02-DeadCamera", "Shared.cs", SharedHelper) }, rows, subs);
            NoErrors(r);
            TestContext.Equal("1\t-\t02-DeadCamera\thelper\tSharedTr::Helper\tLegacy.Target::Bar()|Legacy.Target::Qux()", string.Join("|", r.PatchMethods),
                "one helper key, the two targets joined by '|' in ordinal order");
            Contains(Text(r, "Shared.cs"), "global::TwinCells.Platform.PatchCounters.Hit(1);", "one counter in the shared helper");
            // the helper is also a Harmony postfix: two kinds would share the key (still an error)
            var mixed = Run(ctx, new[] { new Part("02-DeadCamera", "Shared.cs", SharedHelper.Replace("/*extra*/", "HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)), postfix: HookHub.Postfix(typeof(SharedTr), nameof(Helper)));")) },
                rows, subs + "\n02-DeadCamera\tparts\tSharedTr::Helper\tsub");
            HasError(mixed, "counted method SharedTr::Helper has 3 uses (postfix Legacy.Target::Bar(), helper Legacy.Target::Bar(), helper Legacy.Target::Qux())");
        }

        // M1 B3a (gap G-B3-8): HookHub.ReversePatch is extracted as kind 'reverse' (target = the original, method = the
        // stand-in); the stand-in is not counted and needs no subfeatures.tsv row; it must be a static method of the part
        public static void TestReversePatchRoute(TestContext ctx)
        {
            var r = Run(ctx, new[] { new Part("02-DeadCamera", "Hot.cs", ReverseSample) });
            NoErrors(r);
            TestContext.SameItems(new[] { "02-DeadCamera\treverse\tLegacy.Target::Bar()\tHotStub::Stub\t-\t-\t-\t-\tHotStub::Install" }, r.PatchTargets, "one reverse row");
            TestContext.Equal(0, r.PatchMethods.Count, "the stand-in has no counter");
            Contains(Text(r, "Hot.cs"), "NoInlining", "the stand-in gets the JIT-parity attribute like every part method");
            var inst = Run(ctx, new[] { new Part("02-DeadCamera", "Hot.cs", ReverseSample.Replace("static int Stub()", "int Stub()").Replace("public static class HotStub", "public class HotStub")) });
            HasError(inst, "HookHub.ReversePatch: the stand-in must be HookHub.Method(typeof(T), nameof(T.M)) of a static method in 02-DeadCamera");
            var foreign = Run(ctx, new[] { new Part("02-DeadCamera", "Hot.cs", ReverseSample.Replace("HookHub.Method(typeof(HotStub), nameof(Stub))", "HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar))")) });
            HasError(foreign, "HookHub.ReversePatch: the stand-in must be HookHub.Method(typeof(T), nameof(T.M)) of a static method in 02-DeadCamera");
            var mod = Run(ctx, new[] { new Part("02-DeadCamera", "Hot.cs", ReverseSample.Replace("ModuleId.DeadCamera", "ModuleId.Diag")) });
            HasError(mod, "ModuleId 3 in 02-DeadCamera");
        }

        private const string ReverseSample = """
            using System.Reflection;
            using HarmonyLib;
            using TwinCells.Platform;

            public static class HotStub
            {
                public static MethodInfo Copy;
                public static void Install(Harmony h)
                {
                    Copy = HookHub.ReversePatch(ModuleId.DeadCamera, HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)), HookHub.Method(typeof(HotStub), nameof(Stub)));
                }
                static int Stub() => 0;
            }
            """;

        private const string SharedHelper = """
            using System.Collections.Generic;
            using HarmonyLib;
            using TwinCells.Platform;

            public static class SharedTr
            {
                public static void Install(Harmony h)
                {
                    HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)), transpiler: HookHub.Transpiler(typeof(SharedTr), nameof(TrA)));
                    HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), "Qux"), transpiler: HookHub.Transpiler(typeof(SharedTr), nameof(TrB)));
                    /*extra*/
                }
                static IEnumerable<int> TrA(IEnumerable<int> code) { var list = new List<int>(code); HookHub.Matched(list.Count); return list; }
                static IEnumerable<int> TrB(IEnumerable<int> code) { var list = new List<int>(code); HookHub.Matched(list.Count); return list; }
                static void Helper() { }
            }
            """;

        // ---------------------------------------------------------------- counters, single target
        public static void TestCounterSingleTarget(TestContext ctx)
        {
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Corpse.cs", Basic) }, "", BasicSubs);
            NoErrors(r);
            LinesKept(r);
            TestContext.SameItems(new[]
            {
                "01-CorpseRotation\tpostfix\tLegacy.Target::Bar()\tCorpsePatch::AfterBar\t?\t-1\t-\t-\tCorpsePatch::Install",
                "01-CorpseRotation\tprefix\tLegacy.Target::Qux()\tCorpsePatch::BeforeQux\t?\t600\t-\tother.id\tCorpsePatch::Install",
            }, r.PatchTargets, "patch-targets lines");
            TestContext.Equal("1\t-\t01-CorpseRotation\tpostfix\tCorpsePatch::AfterBar\tLegacy.Target::Bar()|2\t-\t01-CorpseRotation\tprefix\tCorpsePatch::BeforeQux\tLegacy.Target::Qux()",
                string.Join("|", r.PatchMethods), "patch-methods lines (slot = line order)");
            var text = Text(r, "Corpse.cs");
            var tl = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            int hit = tl.FindIndex(l => l.Contains("global::TwinCells.Platform.PatchCounters.Hit(1);", StringComparison.Ordinal));
            TestContext.True(hit > 0 && tl[hit].Trim() == "{ global::TwinCells.Platform.PatchCounters.Hit(1);" && tl[hit + 1].Trim() == "Touched++;" && tl[hit - 1].Contains("static void AfterBar()", StringComparison.Ordinal),
                "counter as the first statement of AfterBar, on the line of its open brace:\n" + text);
            Contains(text, "static bool BeforeQux() { global::TwinCells.Platform.PatchCounters.Hit(2); return Touched >= 0; }", "expression body becomes a block with the counter");
            TestContext.Equal(2, r.Report.CounterSlots, "counter slots");
            TestContext.Equal(0, r.Report.MultiTargetMethods, "multi-target methods");
            var a = Load(r);
            var log = Log(a);
            a.GetType("CorpsePatch", true).GetMethod("AfterBar", All).Invoke(null, null);
            TestContext.True((bool)a.GetType("CorpsePatch", true).GetMethod("BeforeQux", All).Invoke(null, null), "BeforeQux still returns its value");
            TestContext.Equal("1,2", string.Join(",", log), "run-time hits");
            IsJitp(a.GetType("CorpsePatch", true).GetMethod("Install", All), "Install");
            IsJitp(a.GetType("CorpsePatch", true).GetMethod("AfterBar", All), "AfterBar");
        }

        // ---------------------------------------------------------------- counters, multi target (D-M1-03)
        public static void TestCounterMultiTarget(TestContext ctx)
        {
            var r = Run(ctx, new[] { new Part("02-DeadCamera", "Camera.cs", Multi) }, "", MultiSubs);
            NoErrors(r);
            LinesKept(r);
            TestContext.Equal(string.Join("|", new[]
            {
                "1\t0\t02-DeadCamera\tdirect\tCameraPatch::Before\t-",
                "1\t1\t02-DeadCamera\tprefix\tCameraPatch::Before\tLegacy.Target::Foo(System.Int32)",
                "1\t2\t02-DeadCamera\tprefix\tCameraPatch::Before\tLegacy.Target::Foo(System.String)",
                "2\t0\t02-DeadCamera\tdirect\tCameraPatch::Reuse\t-",
                "2\t1\t02-DeadCamera\tpostfix\tCameraPatch::Reuse\tLegacy.Target::Bar()",
                "2\t2\t02-DeadCamera\tpostfix\tCameraPatch::Reuse\tLegacy.Target::Baz()",
            }), string.Join("|", r.PatchMethods), "patch-methods with per-target sub-slots and direct");
            TestContext.Equal(2, r.Report.MultiTargetMethods, "multi-target methods");
            TestContext.Equal(6, r.Report.SubSlots, "sub-slots (2 targets + direct, twice)");
            var text = Text(r, "Camera.cs");
            Contains(text, "static void Before(int __tcCounterSub = 0) { global::TwinCells.Platform.PatchCounters.Hit(1, __tcCounterSub); }", "shared body takes a sub-slot");
            Contains(text, "__tcCounter_Reuse_2(ref int __result) => Reuse(ref __result, 2);", "target entry forwards by-ref result and its sub-slot");
            var a = Load(r);
            var t = a.GetType("CameraPatch", true);
            t.GetMethod("DirectCall", All).Invoke(null, null);
            t.GetMethod("__tcCounter_Before_1", All).Invoke(null, null);
            t.GetMethod("__tcCounter_Before_2", All).Invoke(null, null);
            var result = new object[] { 7 };
            t.GetMethod("__tcCounter_Reuse_2", All).Invoke(null, result);
            TestContext.Equal(8, (int)result[0], "the entry writes through the original ref parameter");
            TestContext.Equal("1:0,1:1,1:2,2:2", string.Join(",", Log(a)), "the direct call and each entry count exactly once");
            HasError(Run(ctx, new[] { new Part("02-DeadCamera", "Camera.cs", Multi.Replace("static void Before()", "static void Before(MethodBase __originalMethod = null)")) }, "", MultiSubs),
                "requests __originalMethod on every call");

            var bad = Multi.Replace("public static void DirectCall() { Before(); }",
                "public static void DirectCall() { Before(); var m = typeof(CameraPatch).GetMethod(nameof(Before)); var n = typeof(CameraPatch).GetMethod(\"Reuse\"); Action d = Before; }");
            var rb = Run(ctx, new[] { new Part("02-DeadCamera", "Camera.cs", bad) }, "", MultiSubs);
            HasError(rb, "nameof(Before) outside a HookHub designator");
            HasError(rb, "names multi-target method CameraPatch::Reuse");
            HasError(rb, "multi-target method CameraPatch::Before is used as a method group");
            // review finding: the lookup guard reads constant values, not only literals
            var viaConst = Multi.Replace("public static void DirectCall() { Before(); }",
                "const string RN = \"Re\" + \"use\"; public static void DirectCall() { Before(); var n = typeof(CameraPatch).GetMethod(RN); }");
            HasError(Run(ctx, new[] { new Part("02-DeadCamera", "Camera.cs", viaConst) }, "", MultiSubs), "names multi-target method CameraPatch::Reuse");
        }

        // The generated entry and optional sub-slot compile under TwinCells' nullable-enabled options.
        public static void TestCounterParameterAddsNoNullableWarning(TestContext ctx)
        {
            var input = Input(ctx, new[] { new Part("02-DeadCamera", "Camera.cs", Multi) }, "", MultiSubs);
            input.Compilation = input.Compilation.WithOptions(input.Compilation.Options.WithNullableContextOptions(NullableContextOptions.Enable));
            var r = PartsPass.Run(input);
            NoErrors(r);
            int Warnings(Compilation c, string id) { using var ms = new MemoryStream(); return c.Emit(ms).Diagnostics.Count(d => d.Id == id); }
            TestContext.Equal(Warnings(input.Compilation, "CS8625"), Warnings(r.Output, "CS8625"), "CS8625 warnings before and after the pass");
            TestContext.Equal(0, Warnings(r.Output, "CS8632"), "no nullable annotation outside a nullable context");
        }

        // ---------------------------------------------------------------- D-M1-23 (b): one-level helper expansion
        public static void TestHelperExpansionOneLevel(TestContext ctx)
        {
            var r = Run(ctx, new[] { new Part("03-Diag", "Diag.cs", Helper) }, "", HelperSubs);
            NoErrors(r);
            TestContext.SameItems(new[]
            {
                "03-Diag\tpostfix\tLegacy.Target::Baz()\tDiagHooks::PostB\tdiag.owner\t-1\t-\t-\tDiagHooks::Install>DiagHooks::Patch",
                "03-Diag\tprefix\tLegacy.Target::Bar()\tDiagHooks::PreA\tdiag.owner\t-1\t-\t-\tDiagHooks::Install>DiagHooks::Patch",
            }, r.PatchTargets, "one row per helper call site, owner read from the static readonly Harmony");
            TestContext.Equal(2, r.Report.HelperExpansions, "helper expansions");
            Load(r);

            // Install calls Outer, and Outer passes its own parameters to the helper: two levels.
            var twoLevels = Helper.Replace("Patch(typeof(Legacy.Target), nameof(Legacy.Target.Bar), pre: nameof(PreA));",
                "Outer(typeof(Legacy.Target), \"Bar\"); }\n    private static void Outer(Type t, string n) { Patch(t, n, pre: nameof(PreA));");
            TestContext.True(twoLevels != Helper, "sample edit applied");
            HasError(Run(ctx, new[] { new Part("03-Diag", "Diag.cs", twoLevels) }, "", HelperSubs), "one helper level only");

            var notPrivate = Helper.Replace("private static void Patch(", "internal static void Patch(");
            HasError(Run(ctx, new[] { new Part("03-Diag", "Diag.cs", notPrivate) }, "", HelperSubs), "must be private static");

            var assigns = Helper.Replace("HookHub.Patch(ModuleId.Diag, Shared,", "name ??= \"Bar\"; HookHub.Patch(ModuleId.Diag, Shared,");
            HasError(Run(ctx, new[] { new Part("03-Diag", "Diag.cs", assigns) }, "", HelperSubs), "assigns its parameter 'name'");
        }

        // ---------------------------------------------------------------- D-M1-23 (c): array elements under foreach
        public static void TestArrayElementExtraction(TestContext ctx)
        {
            const string src = """
                using HarmonyLib;
                using TwinCells.Platform;

                public static class ArrayPatch
                {
                    static readonly string[] Names = { "Bar", "Baz" };
                    public static void Install(Harmony h)
                    {
                        foreach (var n in Names)
                            HookHub.Patch(ModuleId.CorpseRotation, h, HookHub.Method(typeof(Legacy.Target), n), prefix: HookHub.Prefix(typeof(ArrayPatch), nameof(Pre)));
                        foreach (var n in new[] { "Qux" })
                            HookHub.Patch(ModuleId.CorpseRotation, h, HookHub.Method(typeof(Legacy.Target), n), postfix: HookHub.Postfix(typeof(ArrayPatch), nameof(Post)));
                    }
                    static void Pre() { }
                    static void Post() { }
                }
                """;
            const string subs = "01-CorpseRotation\tparts\tArrayPatch::Pre\ta\n01-CorpseRotation\tparts\tArrayPatch::Post\ta\n";
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Array.cs", src) }, "", subs);
            NoErrors(r);
            TestContext.SameItems(new[]
            {
                "01-CorpseRotation\tpostfix\tLegacy.Target::Qux()\tArrayPatch::Post\t?\t-1\t-\t-\tArrayPatch::Install",
                "01-CorpseRotation\tprefix\tLegacy.Target::Bar()\tArrayPatch::Pre\t?\t-1\t-\t-\tArrayPatch::Install",
                "01-CorpseRotation\tprefix\tLegacy.Target::Baz()\tArrayPatch::Pre\t?\t-1\t-\t-\tArrayPatch::Install",
            }, r.PatchTargets, "one row per array element");
            TestContext.Equal(3, r.Report.ForeachExpansions, "foreach expansions");
            TestContext.Equal(1, r.Report.MultiTargetMethods, "Pre is multi-target through the array");
            Load(r);

            var written = src.Replace("static void Pre() { }", "static void Pre() { Names[0] = \"Foo\"; }");
            HasError(Run(ctx, new[] { new Part("01-CorpseRotation", "Array.cs", written) }, "", subs), "is written, taken by reference or passed on");
        }

        // ---------------------------------------------------------------- rejections
        public static void TestRuntimeArgumentRejected(TestContext ctx)
        {
            const string src = """
                using System;
                using HarmonyLib;
                using TwinCells.Platform;

                public static class RuntimePatch
                {
                    static readonly Type T = typeof(Legacy.Target);
                    public static void Install(Harmony h)
                    {
                        var t = Type.GetType("Legacy.Target");
                        HookHub.Patch(ModuleId.CorpseRotation, h, HookHub.Method(t, "Bar"), prefix: HookHub.Prefix(typeof(RuntimePatch), nameof(Pre)));
                        HookHub.Patch(ModuleId.CorpseRotation, h, HookHub.Method(T, "Baz"), prefix: HookHub.Prefix(typeof(RuntimePatch), nameof(Pre)));
                        string name = "Qux"; name += "";
                        HookHub.Patch(ModuleId.CorpseRotation, h, HookHub.Method(typeof(Legacy.Target), name), prefix: HookHub.Prefix(typeof(RuntimePatch), nameof(Pre)));
                        HookHub.Patch(ModuleId.Diag, h, HookHub.Method(typeof(Legacy.Target), "Bar"), prefix: HookHub.Prefix(typeof(RuntimePatch), nameof(Pre)));
                    }
                    static void Pre() { }
                }
                """;
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Runtime.cs", src) }, "", "01-CorpseRotation\tparts\tRuntimePatch::Pre\tx\n");
            HasError(r, "parts/01-CorpseRotation/Runtime.cs:10: run-time argument (Invocation");
            HasError(r, "run-time argument: field T");
            HasError(r, "local 'name' feeds a HookHub argument but is assigned again");
            HasError(r, "ModuleId 3 in 01-CorpseRotation (expected 1)");
            TestContext.Equal(0, r.NewTrees.Count, "no tree is rewritten when the pass fails");
        }

        public static void TestDirectHarmonyRejected(TestContext ctx)
        {
            const string src = """
                using System;
                using HarmonyLib;

                public static class DirectPatch
                {
                    public static void Install(Harmony h)
                    {
                        h.Patch(typeof(Legacy.Target).GetMethod("Bar"));
                        h.PatchAll();
                        h.UnpatchSelf();
                        typeof(dc.Hook_Entity).GetEvent("applyAttackResult").AddEventHandler(null, (Action<int>)OnHit);
                        dc.Hook_Entity.applyAttackResult += OnHit;
                        dc.Hook_Entity.applyAttackResult -= OnHit;
                    }
                    static void OnHit(int x) { }
                }
                """;
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Direct.cs", src) });
            HasError(r, "Direct.cs:8: direct Harmony call HarmonyLib.Harmony.Patch");
            HasError(r, "direct Harmony call HarmonyLib.Harmony.PatchAll");
            HasError(r, "direct Harmony call HarmonyLib.Harmony.UnpatchSelf");
            HasError(r, "EventInfo.AddEventHandler in parts/");
            HasError(r, "direct native hook '+=' on dc.Hook_Entity.applyAttackResult");
            HasError(r, "direct native hook '-=' on dc.Hook_Entity.applyAttackResult");

            // review finding: an allowlist of Harmony members, not a name prefix (CreateAndPatchAll, CreateProcessor fail;
            // the read-only queries and the reverse-patch API that Alpha2 parts 7 and 20 use stay allowed). Review round 3:
            // the allowlist is build/partspass-rules.tsv, SRC-derived, so CreateReversePatcher (no Alpha2 use) and the
            // ReversePatcher type fail too
            const string more = """
                using System;
                using HarmonyLib;

                public static class MorePatch
                {
                    public static void Install(Harmony h)
                    {
                        Harmony.CreateAndPatchAll(typeof(MorePatch), "x");
                        h.CreateProcessor(null);
                    }
                    public static void Allowed(Harmony h)
                    {
                        _ = Harmony.GetPatchInfo(null);
                        Harmony.ReversePatch(null, null);
                        h.CreateReversePatcher(null, null).Patch();
                        _ = h.Id;
                    }
                }
                """;
            var r2 = Run(ctx, new[] { new Part("01-CorpseRotation", "More.cs", more) });
            HasError(r2, "More.cs:8: direct Harmony call HarmonyLib.Harmony.CreateAndPatchAll");
            HasError(r2, "More.cs:9: direct Harmony call HarmonyLib.Harmony.CreateProcessor");
            HasError(r2, "More.cs:15: direct Harmony call HarmonyLib.Harmony.CreateReversePatcher");
            HasError(r2, "More.cs:15: HarmonyLib.ReversePatcher in parts/ is a guarded type (namespace HarmonyLib)");
            // review round 5 (D-M1-30, finding H1/H2): ReversePatch is no guarded-member row any more and a deny-list row
            HasError(r2, "More.cs:14: direct Harmony call HarmonyLib.Harmony.ReversePatch");
            HasError(r2, "More.cs:14: deny-list reverse-patch: Harmony.ReversePatch");
            HasError(r2, "More.cs:15: deny-list reverse-patch: Harmony.CreateReversePatcher");
            TestContext.Equal(7, r2.Errors.Count, "only the forbidden calls fail (GetPatchInfo and Id stay allowed): " + string.Join(" | ", r2.Errors));
        }

        // review finding: indirect installs (a HookHub or Harmony method group, a delegate, dynamic dispatch) fail
        public static void TestIndirectInstallRejected(TestContext ctx)
        {
            const string src = """
                using System;
                using System.Reflection;
                using HarmonyLib;
                using TwinCells.Platform;

                public static class IndirectPatch
                {
                    public static void Install(Harmony h)
                    {
                        Action<ModuleId, Harmony, MethodBase, HarmonyMethod, HarmonyMethod, HarmonyMethod, HarmonyMethod> p = HookHub.Patch;
                        p(ModuleId.CorpseRotation, h, HookHub.Method(typeof(Legacy.Target), "Baz"), HookHub.Prefix(typeof(IndirectPatch), nameof(Pre)), null, null, null);
                        Action all = h.PatchAll;
                        var e = new Action<EventInfo>(x => { }); Action<object, Delegate> add = typeof(dc.Hook_Entity).GetEvent("applyAttackResult").AddEventHandler;
                        dynamic d = h;
                        d.PatchAll();
                        string ok = nameof(HookHub.Patch);
                    }
                    static void Pre() { }
                }
                """;
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Indirect.cs", src) }, "", "01-CorpseRotation\tparts\tIndirectPatch::Pre\tx\n");
            HasError(r, "Indirect.cs:10: HookHub.Patch used as a method group or delegate");
            HasError(r, "Indirect.cs:12: direct Harmony call HarmonyLib.Harmony.PatchAll");
            HasError(r, "Indirect.cs:13: System.Reflection.EventInfo.AddEventHandler used as a method group or delegate");
            HasError(r, "Indirect.cs:14: the type dynamic in parts/");
            HasError(r, "Indirect.cs:15: dynamic call in parts/");
            TestContext.True(!r.Errors.Any(x => x.Contains(":16:", StringComparison.Ordinal)), "nameof(HookHub.Patch) stays allowed: " + string.Join(" | ", r.Errors));
            // an identifier named `dynamic` is no dynamic type (CoopLoadFix/ChainCache.cs:248 uses one)
            var named = src.Replace("dynamic d = h;\n        d.PatchAll();", "object o = h; if (o is Harmony dynamic) _ = dynamic.Id;").Replace("dynamic d = h;\r\n        d.PatchAll();", "object o = h; if (o is Harmony dynamic) _ = dynamic.Id;");
            TestContext.True(named != src, "sample edit applied");
            TestContext.True(!Run(ctx, new[] { new Part("01-CorpseRotation", "Indirect.cs", named) }, "", "01-CorpseRotation\tparts\tIndirectPatch::Pre\tx\n").Errors.Any(x => x.Contains("dynamic", StringComparison.Ordinal)), "a variable named dynamic is fine");
        }

        // ================================================================ M1 B1 review round 2
        // A referenced library with a GameProxy-like API that returns dynamic (dc.hl.types.ArrayObj.getDyn) and stand-ins
        // of MonoMod.RuntimeDetour (a compile reference of TwinCells.dll).
        static MetadataReference RoundTwoLib(TestContext ctx)
        {
            const string src = """
                using System;
                using System.Reflection;
                namespace Game { public class Arr { public static dynamic Get(int i) => null; } }
                namespace MonoMod.RuntimeDetour
                {
                    public class Hook { public Hook(MethodBase from, Delegate to) { } }
                    public static class HookEndpointManager { public static void Add(MethodBase method, Delegate hook) { } }
                }
                namespace MonoMod.Core
                {
                    public interface ICoreDetour { }
                    public abstract class DetourFactory { public static DetourFactory Current => null; public static ICoreDetour CreateDetour(DetourFactory f, MethodBase a, MethodBase b, bool apply) => null; }
                }
                namespace MonoMod.Core.Platforms
                {
                    public sealed class PlatformTriple { public static PlatformTriple Current => null; public object CreateSimpleDetour(IntPtr from, IntPtr to) => null; }
                }
                namespace HarmonyLib.Public.Patching
                {
                    public abstract class MethodPatcher { public void DetourTo(MethodBase replacement) { } }
                    public static class PatchManager { public static MethodPatcher GetMethodPatcher(MethodBase original) => null; }
                }
                """;
            var lib = CSharpCompilation.Create("RoundTwoLib", new[] { CSharpSyntaxTree.ParseText(src, ParseOptions()) },
                Directory.GetFiles(ctx.Need("RefPackDir"), "*.dll").Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var pe = new MemoryStream();
            var er = lib.Emit(pe);
            TestContext.True(er.Success, "the stand-in library compiles: " + string.Join(" | ", er.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
            return MetadataReference.CreateFromImage(pe.ToArray());
        }

        // a statically bound call that returns dynamic (40 unchanged Alpha2 sites, e.g. CoopDiagSnapshot.cs:113
        // `pads.getDyn(i) as GamePad`) is no dispatch; dispatch on its value still fails
        public static void TestDynamicReturnIsNotDispatch(TestContext ctx)
        {
            var lib = RoundTwoLib(ctx);
            const string ok = """
                using HarmonyLib;
                public static class DynUse
                {
                    public static void Ok()
                    {
                        var a = Game.Arr.Get(0) as Harmony;
                        object b = Game.Arr.Get(1);
                        if (Game.Arr.Get(2) is Harmony c) _ = c.Id;
                        _ = a; _ = b;
                    }
                }
                """;
            NoErrors(PartsPass.Run(Input(ctx, new[] { new Part("03-Diag", "DynUse.cs", ok) }, "", "", lib)));
            const string bad = """
                using HarmonyLib;
                public static class DynBad
                {
                    public static void Bad()
                    {
                        var x = Game.Arr.Get(0);
                        x.PatchAll();
                        _ = x.Id;
                        _ = x[1];
                        _ = new Harmony(x);
                    }
                }
                """;
            var r = PartsPass.Run(Input(ctx, new[] { new Part("03-Diag", "DynBad.cs", bad) }, "", "", lib));
            HasError(r, "DynBad.cs:7: dynamic call in parts/");
            HasError(r, "DynBad.cs:8: dynamic member access in parts/");
            HasError(r, "DynBad.cs:9: dynamic indexer access in parts/");
            HasError(r, "DynBad.cs:10: dynamic object creation in parts/");
            TestContext.Equal(4, r.Errors.Count, "one error per dispatch: " + string.Join(" | ", r.Errors));
        }

        // a MonoMod detour is an install outside HookHub
        public static void TestMonoModDetourRejected(TestContext ctx)
        {
            const string src = """
                using System;
                using System.Reflection;
                public static class Detours
                {
                    public static void Install(MethodBase m)
                    {
                        var a = new MonoMod.RuntimeDetour.Hook(m, (Action)P);
                        MonoMod.RuntimeDetour.HookEndpointManager.Add(m, (Action)P);
                        _ = a;
                    }
                    static void P() { }
                }
                """;
            var r = PartsPass.Run(Input(ctx, new[] { new Part("07-Frame", "Detours.cs", src) }, "", "", RoundTwoLib(ctx)));
            HasError(r, "Detours.cs:7: MonoMod.RuntimeDetour.Hook in parts/ is a guarded type (namespace MonoMod)");
            HasError(r, "Detours.cs:8: MonoMod.RuntimeDetour.HookEndpointManager in parts/ is a guarded type (namespace MonoMod)");
            // review round 6 (minor finding: the row's negative test did not assert the row)
            HasError(r, "Detours.cs:7: deny-list monomod: the MonoMod type MonoMod.RuntimeDetour.Hook");
            // review round 3 (finding "other public detour APIs are not rejected", harness F4c-e): MonoMod.Core and HarmonyX's
            // public patching internals fail by the same allow list
            const string core = """
                using System;
                using System.Reflection;
                public static class CoreDetours
                {
                    public static void Install(MethodBase a, MethodBase b)
                    {
                        MonoMod.Core.DetourFactory.CreateDetour(MonoMod.Core.DetourFactory.Current, a, b, true);
                        MonoMod.Core.Platforms.PlatformTriple.Current.CreateSimpleDetour(IntPtr.Zero, IntPtr.Zero);
                        HarmonyLib.Public.Patching.PatchManager.GetMethodPatcher(a).DetourTo(b);
                    }
                }
                """;
            var rc = PartsPass.Run(Input(ctx, new[] { new Part("07-Frame", "Core.cs", core) }, "", "", RoundTwoLib(ctx)));
            HasError(rc, "Core.cs:7: MonoMod.Core.DetourFactory in parts/ is a guarded type");
            HasError(rc, "Core.cs:8: MonoMod.Core.Platforms.PlatformTriple in parts/ is a guarded type");
            HasError(rc, "Core.cs:9: HarmonyLib.Public.Patching.PatchManager in parts/ is a guarded type");
            HasError(rc, "Core.cs:9: HarmonyLib.Public.Patching.MethodPatcher in parts/ is a guarded type");
        }

        // CoopDiag's shape (CoopDiagHooks.cs:71-89): one helper, one patch method named by nameof at several call sites, so
        // the patch method is multi-target; the nameof is a designator use because the helper parameter only feeds HookHub
        const string DiagTimers = """
            using System;
            using HarmonyLib;
            using TwinCells.Platform;

            public static class DiagTimers
            {
                public static void Install(Harmony h)
                {
                    Patch(h, typeof(Legacy.Target), nameof(Legacy.Target.Bar), pre: nameof(TimePre), fin: nameof(BarFinal));
                    Patch(h, typeof(Legacy.Target), "Baz", pre: nameof(TimePre), fin: nameof(BazFinal));
                    Patch(h, typeof(Legacy.Target), "Qux", pre: nameof(TimePre));
                }
                private static void Patch(Harmony harmony, Type type, string name, string pre = null, string post = null, string fin = null)
                {
                    HookHub.Patch(ModuleId.Diag, harmony, HookHub.Method(type, name),
                        pre == null ? null : HookHub.Prefix(typeof(DiagTimers), pre),
                        post is null ? null : HookHub.Postfix(typeof(DiagTimers), post),
                        null,
                        fin != null ? HookHub.Finalizer(typeof(DiagTimers), fin) : null);
                }
                static void TimePre() { }
                static void BarFinal() { }
                static void BazFinal() { }
            }
            """;
        const string DiagTimersSubs = "03-Diag\tparts\tDiagTimers::TimePre\tt\n03-Diag\tparts\tDiagTimers::BarFinal\tt\n03-Diag\tparts\tDiagTimers::BazFinal\tt\n";

        public static void TestHelperNameofOfMultiTargetMethod(TestContext ctx)
        {
            var r = Run(ctx, new[] { new Part("03-Diag", "Timers.cs", DiagTimers) }, "", DiagTimersSubs);
            NoErrors(r);
            TestContext.Equal(1, r.Report.MultiTargetMethods, "TimePre is the one multi-target method");
            // review round 3 (finding G1: the Postfix designator, untaken at every site, was expanded again and counted twice)
            TestContext.Equal(3, r.Report.HelperExpansions, "one expansion per helper call site");
            TestContext.Equal(3, r.Report.HelperSites.Count, "one helper-site line per call site");
            TestContext.Equal(5, r.PatchTargets.Count, "three prefixes and two finalizers: " + string.Join(" | ", r.PatchTargets));
            Contains(Text(r, "Timers.cs"), "static void TimePre(int __tcCounterSub = 0)", "the shared body receives a sub-slot");
            Load(r);
            // the same nameof is no designator use when the helper also passes the parameter to a reflective lookup
            var leaks = DiagTimers.Replace("        HookHub.Patch(ModuleId.Diag, harmony,", "        _ = typeof(DiagTimers).GetMethod(pre ?? \"None\");\n        HookHub.Patch(ModuleId.Diag, harmony,");
            TestContext.True(leaks != DiagTimers, "sample edit applied");
            HasError(Run(ctx, new[] { new Part("03-Diag", "Timers.cs", leaks) }, "", DiagTimersSubs), "nameof(TimePre) outside a HookHub designator");
        }

        // the error names the parameter that is at fault (the verdict was cached with the first parameter's name)
        public static void TestHelperErrorNamesItsParameter(TestContext ctx)
        {
            const string src = """
                using System;
                using HarmonyLib;
                using TwinCells.Platform;
                public static class X
                {
                    public static void Install(Harmony h, string param, Type t)
                    {
                        HookHub.Patch(ModuleId.Diag, h, HookHub.Method(t, "Bar"), prefix: HookHub.Prefix(typeof(X), nameof(P)));
                        HookHub.Patch(ModuleId.Diag, h, HookHub.Method(typeof(Legacy.Target), param), prefix: HookHub.Prefix(typeof(X), nameof(P)));
                    }
                    static void P() { }
                }
                """;
            var r = Run(ctx, new[] { new Part("03-Diag", "X.cs", src) }, "", "03-Diag\tparts\tX::P\tx\n");
            HasError(r, "X.cs:8: helper X::Install must be private static to expand its parameter 't'");
            HasError(r, "X.cs:9: helper X::Install must be private static to expand its parameter 'param'");
        }

        // a partial property whose declaring accessor carries [MethodImpl]: a second one would be CS0579
        public static void TestPartialPropertyAccessorMethodImpl(TestContext ctx)
        {
            const string bad = """
                using System.Runtime.CompilerServices;
                public partial class PP
                {
                    public partial int Prop { [MethodImpl(MethodImplOptions.NoInlining)] get; set; }
                    public partial int Prop { get => field; set => field = value; }
                }
                """;
            HasError(Run(ctx, new[] { new Part("13-Perf", "PP.cs", bad) }), "PP.cs:5: partial property accessor with [MethodImpl] on its declaring part");
            const string good = """
                using System.Runtime.CompilerServices;
                public partial class PP
                {
                    public partial int Prop { get; set; }
                    public partial int Prop { [MethodImpl(MethodImplOptions.NoInlining)] get => field; set => field = value; }
                }
                """;
            var r = Run(ctx, new[] { new Part("13-Perf", "PP.cs", good) });
            NoErrors(r);
            var t = Load(r).GetType("PP", true);
            IsJitp(t.GetMethod("get_Prop", All), "get_Prop (merged)");
            IsJitp(t.GetMethod("set_Prop", All), "set_Prop");
        }

        // review finding: D-M1-23 soundness (cross-part array writes, ref-alias writes, user-defined conversions)
        public static void TestD23SoundnessGaps(TestContext ctx)
        {
            const string subs = "03-Diag\tparts\tX::P\tx\n";
            string X(string body) => "using System;\nusing HarmonyLib;\nusing TwinCells.Platform;\npublic static class X\n{\n    static readonly Harmony H = new Harmony(\"x\");\n" + body + "\n    static void P() { }\n}\n";
            // (a) an internal static readonly array written by another part
            var arr = X("    internal static readonly string[] Names = { \"Bar\" };\n    public static void Install() { foreach (var n in Names) HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), n), prefix: HookHub.Prefix(typeof(X), nameof(P))); }");
            var spoil = new Part("04-DialogPresence", "W.cs", "public static class W { public static void Spoil() { X.Names[0] = \"Baz\"; } }");
            HasError(Run(ctx, new[] { new Part("03-Diag", "X.cs", arr), spoil }, "", subs), "static readonly array Names is written, taken by reference or passed on");
            NoErrors(Run(ctx, new[] { new Part("03-Diag", "X.cs", arr) }, "", subs));
            // (b) a write through a ref alias of a local, and of a helper parameter
            HasError(Run(ctx, new[] { new Part("03-Diag", "X.cs", X("    public static void Install() { string n = \"Bar\"; ref string r = ref n; r = \"Baz\"; HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), n), prefix: HookHub.Prefix(typeof(X), nameof(P))); }")) }, "", subs),
                "deny-list byref-value: local 'n' feeds a HookHub argument but is passed or aliased by reference");
            HasError(Run(ctx, new[] { new Part("03-Diag", "X.cs", X("    public static void Install() { Hook(\"Bar\"); }\n    private static void Hook(string n) { ref string r = ref n; r = \"Baz\"; HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), n), prefix: HookHub.Prefix(typeof(X), nameof(P))); }")) }, "", subs),
                "deny-list byref-value: helper X::Hook passes or aliases its parameter 'n' by reference");
            // (c) a user-defined conversion of default(struct): at run time the name is "P", not null
            HasError(Run(ctx, new[] { new Part("03-Diag", "X.cs", X("    public struct Nm { public static implicit operator string(Nm n) => \"P\"; }\n    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: HookHub.Prefix(typeof(X), default(Nm)), postfix: HookHub.Postfix(typeof(X), nameof(P))); }")) }, "", subs),
                "user-defined conversion");
            HasError(Run(ctx, new[] { new Part("03-Diag", "X.cs", X("    public struct Nm { }\n    static string Name(Nm n) => null;\n    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: HookHub.Prefix(typeof(X), (string)(object)default(Nm))); }")) }, "", subs),
                "default of the value type X/Nm");
        }

        // review finding: a name-only target on a referenced type must be unique among its methods of any access
        public static void TestNameOnlyMetadataTargetAnyAccess(TestContext ctx)
        {
            var lib = CSharpCompilation.Create("GameLib", new[] { CSharpSyntaxTree.ParseText("namespace Game { public class T { public void Foo(int x) { } private void Foo(string s) { } public void Bar() { } private void Baz() { } } }", ParseOptions()) },
                Directory.GetFiles(ctx.Need("RefPackDir"), "*.dll").Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var pe = new MemoryStream();
            TestContext.True(lib.Emit(pe).Success, "the stand-in game library compiles");
            var gameRef = MetadataReference.CreateFromImage(pe.ToArray());
            const string subs = "03-Diag\tparts\tX::P\tx\n";
            string X(string target) => "using HarmonyLib;\nusing TwinCells.Platform;\npublic static class X\n{\n    public static void Install(Harmony h) { HookHub.Patch(ModuleId.Diag, h, " + target + ", prefix: HookHub.Prefix(typeof(X), nameof(P))); }\n    static void P() { }\n}\n";
            HasError(PartsPass.Run(Input(ctx, new[] { new Part("03-Diag", "X.cs", X("HookHub.Method(typeof(Game.T), \"Foo\")")) }, "", subs, gameRef)), "is ambiguous among its declared methods of any access (2)");
            var typed = PartsPass.Run(Input(ctx, new[] { new Part("03-Diag", "X.cs", X("HookHub.Method(typeof(Game.T), \"Foo\", typeof(int))")) }, "", subs, gameRef));
            NoErrors(typed);
            TestContext.True(typed.PatchTargets.Single().Contains("\tGame.T::Foo(System.Int32)\t"), "typed target: " + typed.PatchTargets.Single());
            NoErrors(PartsPass.Run(Input(ctx, new[] { new Part("03-Diag", "X.cs", X("HookHub.Method(typeof(Game.T), \"Bar\")")) }, "", subs, gameRef)));
        }

        // M1 B3c: the rows gate G-PATCH's DLL half (build/gates/GPatch.cs, counter check) pairs: every counted row of
        // patch-targets.txt (prefix, postfix, finalizer; native = its probe) has a patch-methods.tsv row with the same part,
        // method and target and the kind ("probe" for a native hook), and a method on two or more Harmony targets has the
        // direct row (sub 0) and positive subs. M1 B3 fixes round 2: a transpiler has no row of its own (GPatch.CounterRowKind
        // null, D-M1-03), only its build/transpilers.tsv helpers have helper rows
        public static void TestPatchDataRowsAlignForGPatch(TestContext ctx)
        {
            const string native = """
                using System;
                using TwinCells.Platform;
                public static class NativePatch
                {
                    public static void Install() { HookHub.AddEvent(ModuleId.CorpseRotation, HookHub.Event(typeof(dc.Hook_Entity), nameof(dc.Hook_Entity.applyAttackResult)), (Action<int>)OnHit); }
                    static void OnHit(int x) { }
                }
                """;
            // M1 B3 fixes round 2 (verifier finding "G-PATCH fails every build that contains a transpiler install"): three
            // transpiler samples - no helper, one helper, a helper two transpilers share. G-PATCH pairs an install with a
            // counter row only when GPatch.CounterRowKind gives its kind one (a transpiler none: D-M1-03 counts its helpers)
            const string noHelper = """
                using System.Collections.Generic;
                using HarmonyLib;
                using TwinCells.Platform;
                public static class TrNo
                {
                    public static void Install(Harmony h) { HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)), transpiler: HookHub.Transpiler(typeof(TrNo), nameof(Tr))); }
                    static IEnumerable<int> Tr(IEnumerable<int> code) { var list = new List<int>(code); HookHub.Matched(list.Count); return list; }
                }
                """;
            const string oneHelper = """
                using System.Collections.Generic;
                using HarmonyLib;
                using TwinCells.Platform;
                public static class TrOne
                {
                    public static void Install(Harmony h) { HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)), transpiler: HookHub.Transpiler(typeof(TrOne), nameof(Tr))); }
                    static IEnumerable<int> Tr(IEnumerable<int> code) { var list = new List<int>(code); HookHub.Matched(list.Count); return list; }
                    static int Select(int x) => x + 1;
                }
                """;
            var trResults = new[]
            {
                (Run(ctx, new[] { new Part("02-DeadCamera", "TrNo.cs", noHelper) }, "1\t02-DeadCamera\tTrNo::Tr\tLegacy.Target::Bar()\t1\treported\t-", "02-DeadCamera\tparts\tTrNo::Tr\tsub\n"), new string[0]),
                (Run(ctx, new[] { new Part("02-DeadCamera", "TrOne.cs", oneHelper) }, "1\t02-DeadCamera\tTrOne::Tr\tLegacy.Target::Bar()\t1\treported\tTrOne::Select", "02-DeadCamera\tparts\tTrOne::Tr\tsub\n"),
                    new[] { "1\t-\t02-DeadCamera\thelper\tTrOne::Select\tLegacy.Target::Bar()" }),
                (Run(ctx, new[] { new Part("02-DeadCamera", "Shared.cs", SharedHelper) },
                    "1\t02-DeadCamera\tSharedTr::TrA\tLegacy.Target::Bar()\t1\treported\tSharedTr::Helper\n2\t02-DeadCamera\tSharedTr::TrB\tLegacy.Target::Qux()\t1\treported\tSharedTr::Helper",
                    "02-DeadCamera\tparts\tSharedTr::TrA\tsub\n02-DeadCamera\tparts\tSharedTr::TrB\tsub"),
                    new[] { "1\t-\t02-DeadCamera\thelper\tSharedTr::Helper\tLegacy.Target::Bar()|Legacy.Target::Qux()" }),
            };
            var results = new[]
            {
                Run(ctx, new[] { new Part("01-CorpseRotation", "Corpse.cs", Basic) }, "", BasicSubs),
                Run(ctx, new[] { new Part("02-DeadCamera", "Camera.cs", Multi) }, "", MultiSubs),
                Run(ctx, new[] { new Part("01-CorpseRotation", "Native.cs", native) }, "", "01-CorpseRotation\tparts\tNativePatch::OnHit\thit\n"),
            }.Concat(trResults.Select(x => x.Item1)).ToArray();
            int pairs = 0, transpilers = 0;
            foreach (var r in results)
            {
                NoErrors(r);
                var pm = r.PatchMethods.Select(l => l.Split('\t')).ToList();
                foreach (var t in r.PatchTargets.Select(l => l.Split('\t')).Where(c => c[1] != "reverse"))
                {
                    var use = TwinCells.Gates.GPatch.CounterRowKind(t[1]);
                    if (use == null)
                    {
                        // a transpiler: no counter row of its own (G-PATCH pairs none), and no row names it
                        TestContext.Equal("transpiler", t[1], "only a transpiler has no counter row kind");
                        TestContext.True(!pm.Any(p => p[4] == t[3]), "no patch-methods row for the transpiler " + t[3] + ": " + string.Join(" | ", r.PatchMethods));
                        transpilers++;
                        continue;
                    }
                    TestContext.True(pm.Any(p => p[2] == t[0] && p[3] == use && p[4] == t[3] && p[5] == t[2]), "a patch-methods row for " + string.Join(" ", t.Take(4)) + ": " + string.Join(" | ", r.PatchMethods));
                    pairs++;
                }
            }

            TestContext.Equal(7, pairs, "2 Basic + 4 Multi + 1 native installs");
            TestContext.Equal(4, transpilers, "the transpiler installs of the three samples (1 + 1 + 2)");
            foreach (var (r, helperRows) in trResults)
                TestContext.SameItems(helperRows, r.PatchMethods, "the helper rows, and only those, of a transpiler sample");
            var multi = results[1].PatchMethods.Select(l => l.Split('\t')).ToList();
            foreach (var m in new[] { "CameraPatch::Before", "CameraPatch::Reuse" })
            {
                TestContext.True(multi.Count(p => p[4] == m && p[1] == "0" && p[3] == "direct" && p[5] == "-") == 1, m + " has its direct row");
                TestContext.True(multi.Where(p => p[4] == m && p[3] != "direct").All(p => int.TryParse(p[1], out int s) && s > 0), m + " has positive subs");
            }

            TestContext.True(results[0].PatchMethods.All(l => l.Split('\t')[1] == "-"), "one-target methods have subs '-'");
        }

        // M1 B3c (gap G-B3-9): typeof(void) as the one argument type names the parameterless overload of an overloaded name
        public static void TestParameterlessOverloadIsTypeofVoid(TestContext ctx)
        {
            var lib = CSharpCompilation.Create("GameLib", new[] { CSharpSyntaxTree.ParseText("namespace Game { public class T { public void Reset() { } public void Reset(int x) { } private void Hidden() { } private void Hidden(string s) { } public void Only(int x) { } public T() { } public T(int x) { } } }", ParseOptions()) },
                Directory.GetFiles(ctx.Need("RefPackDir"), "*.dll").Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var pe = new MemoryStream();
            TestContext.True(lib.Emit(pe).Success, "the stand-in game library compiles");
            var gameRef = MetadataReference.CreateFromImage(pe.ToArray());
            const string subs = "03-Diag\tparts\tX::P\tx\n";
            string X(string target) => "using HarmonyLib;\nusing TwinCells.Platform;\npublic static class X\n{\n    public static void Install(Harmony h) { HookHub.Patch(ModuleId.Diag, h, " + target + ", prefix: HookHub.Prefix(typeof(X), nameof(P))); }\n    static void P() { }\n}\n";
            string TargetOf(PassResult r) { NoErrors(r); return r.PatchTargets.Single().Split('\t')[2]; }
            // the name alone stays ambiguous; typeof(void) picks Reset()
            HasError(PartsPass.Run(Input(ctx, new[] { new Part("03-Diag", "X.cs", X("HookHub.Method(typeof(Game.T), nameof(Game.T.Reset))")) }, "", subs, gameRef)), "is ambiguous");
            TestContext.Equal("Game.T::Reset()", TargetOf(PartsPass.Run(Input(ctx, new[] { new Part("03-Diag", "X.cs", X("HookHub.Method(typeof(Game.T), nameof(Game.T.Reset), typeof(void))")) }, "", subs, gameRef))), "typeof(void): the parameterless overload");
            TestContext.Equal("Game.T::Reset(System.Int32)", TargetOf(PartsPass.Run(Input(ctx, new[] { new Part("03-Diag", "X.cs", X("HookHub.Method(typeof(Game.T), nameof(Game.T.Reset), typeof(int))")) }, "", subs, gameRef))), "typeof(int): the other overload");
            // a private overloaded pair the compiler cannot see: deferred to G-PATCH with the key "()" (not "(*)")
            TestContext.Equal("Game.T::Hidden()", TargetOf(PartsPass.Run(Input(ctx, new[] { new Part("03-Diag", "X.cs", X("HookHub.Method(typeof(Game.T), \"Hidden\", typeof(void))")) }, "", subs, gameRef))), "deferred parameterless key");
            // a metadata name without a visible parameterless overload is deferred to G-PATCH's DLL half (which resolves it
            // with any access and fails it); typeof(void) next to another type is an error
            TestContext.Equal("Game.T::Only()", TargetOf(PartsPass.Run(Input(ctx, new[] { new Part("03-Diag", "X.cs", X("HookHub.Method(typeof(Game.T), nameof(Game.T.Only), typeof(void))")) }, "", subs, gameRef))), "deferred: no visible parameterless Only");
            // a source type (legacy/) is resolved by the pass: Foo has no parameterless overload; Bar() is found
            HasError(Run(ctx, new[] { new Part("03-Diag", "X.cs", X("HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Foo), typeof(void))")) }, "", subs), "Legacy.Target::Foo() not found");
            TestContext.Equal("Legacy.Target::Bar()", TargetOf(Run(ctx, new[] { new Part("03-Diag", "X.cs", X("HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar), typeof(void))")) }, "", subs)), "a source parameterless method");
            HasError(PartsPass.Run(Input(ctx, new[] { new Part("03-Diag", "X.cs", X("HookHub.Method(typeof(Game.T), nameof(Game.T.Reset), typeof(int), typeof(void))")) }, "", subs, gameRef)), "typeof(void) names the parameterless overload only as the one argument type");
            // constructors: the same rule
            TestContext.Equal("Game.T::.ctor()", TargetOf(PartsPass.Run(Input(ctx, new[] { new Part("03-Diag", "X.cs", X("HookHub.Ctor(typeof(Game.T), typeof(void))")) }, "", subs, gameRef))), "the parameterless constructor");
        }

        // review finding: a counter in front of a first statement that carries a directive keeps the text parseable
        public static void TestCounterBeforeDirective(TestContext ctx)
        {
            var src = Basic.Replace("static void AfterBar()\n    {\n        Touched++;", "static void AfterBar()\n    {\n#if DEBUG\n        Touched++;\n#endif\n        Touched += 0;")
                           .Replace("static void AfterBar()\r\n    {\r\n        Touched++;", "static void AfterBar()\r\n    {\r\n#if DEBUG\r\n        Touched++;\r\n#endif\r\n        Touched += 0;");
            TestContext.True(src != Basic, "sample edit applied");
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Corpse.cs", src) }, "", BasicSubs);
            NoErrors(r);
            LinesKept(r);
            var text = Text(r, "Corpse.cs");
            var again = CSharpSyntaxTree.ParseText(text, ParseOptions());
            TestContext.Equal(0, again.GetDiagnostics().Count(d => d.Severity == DiagnosticSeverity.Error), "the rewritten text re-parses without errors:\n" + text);
            var an = again.GetRoot().DescendantNodesAndTokensAndSelf(descendIntoTrivia: true).ToList();
            var bn = r.NewTrees.Single().GetRoot().DescendantNodesAndTokensAndSelf(descendIntoTrivia: true).ToList();
            int diff = Enumerable.Range(0, Math.Min(an.Count, bn.Count)).FirstOrDefault(i => an[i].Kind() != bn[i].Kind(), -1);
            TestContext.True(diff < 0 && an.Count == bn.Count, "the re-parsed text has the compiled tree's shape" + (diff < 0 ? " (count " + an.Count + " vs " + bn.Count + ")" : ": at " + diff + " re-parsed " + an[diff].Kind() + " '" + an[diff] + "', compiled " + bn[diff].Kind() + " '" + bn[diff] + "'"));
            TestContext.True(text.Split('\n').Any(l => l.TrimEnd('\r') == "#if DEBUG"), "the directive keeps its own line");
        }

        // ---------------------------------------------------------------- native hooks and probes
        public static void TestNativeHookProbe(TestContext ctx)
        {
            const string src = """
                using System;
                using TwinCells.Platform;

                public static class NativePatch
                {
                    public static void Install()
                    {
                        HookHub.AddEvent(ModuleId.CorpseRotation, HookHub.Event(typeof(dc.Hook_Entity), nameof(dc.Hook_Entity.applyAttackResult)), (Action<int>)OnHit);
                        HookHub.AddEvent(ModuleId.CorpseRotation, HookHub.Event(typeof(dc.Hook_Entity), nameof(dc.Hook_Entity.applyAttackResult)), (Action<int>)(x => Probe()), HookHub.Method(typeof(NativePatch), nameof(Probe)));
                    }
                    static Delegate Make() => (Action<int>)(x => { });
                    static void OnHit(int x) { }
                    static void Probe() { }
                }
                """;
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Native.cs", src) }, "", "01-CorpseRotation\tparts\tNativePatch::OnHit\thit\n01-CorpseRotation\tparts\tNativePatch::Probe\thit\n");
            NoErrors(r);
            TestContext.Equal("1\t-\t01-CorpseRotation\tprobe\tNativePatch::OnHit\tevent:dc.Hook_Entity::applyAttackResult|2\t-\t01-CorpseRotation\tprobe\tNativePatch::Probe\tevent:dc.Hook_Entity::applyAttackResult",
                string.Join("|", r.PatchMethods), "the handler method group or the declared probe is counted");
            TestContext.Equal(2, r.Report.NativeHooks, "native hooks");
            var noProbe = src.Replace(", HookHub.Method(typeof(NativePatch), nameof(Probe)));", ");");
            HasError(Run(ctx, new[] { new Part("01-CorpseRotation", "Native.cs", noProbe) }, "", "01-CorpseRotation\tparts\tNativePatch::OnHit\thit\n"), "pass a probe");
            // review round 6 (finding "AddEvent probe is not tied to the handler", H-probe-other): the probe is the handler's
            // own method, a method the lambda handler calls, or the probe of a reviewed addevent-probe row
            const string subs2 = "01-CorpseRotation\tparts\tNativePatch::OnHit\thit\n01-CorpseRotation\tparts\tNativePatch::Probe\thit\n";
            HasError(Run(ctx, new[] { new Part("01-CorpseRotation", "Native.cs", src.Replace("(Action<int>)OnHit);", "(Action<int>)OnHit, HookHub.Method(typeof(NativePatch), nameof(Probe)));")) }, "", subs2),
                "the probe NativePatch::Probe is not the handler NativePatch::OnHit");                                                   // H-probe-other
            HasError(Run(ctx, new[] { new Part("01-CorpseRotation", "Native.cs", src.Replace("(Action<int>)(x => Probe())", "(Action<int>)(x => OnHit(x))")) }, "", subs2),
                "the probe NativePatch::Probe is not called by the lambda handler");
            HasError(Run(ctx, new[] { new Part("01-CorpseRotation", "Native.cs", src.Replace("(Action<int>)(x => Probe())", "Make()")) }, "", subs2),
                "is not tied to the handler 'Make()' (no addevent-probe row event:dc.Hook_Entity::applyAttackResult>NativePatch::Probe");
            NoErrors(Run(ctx, new[] { new Part("01-CorpseRotation", "Native.cs", src.Replace("(Action<int>)OnHit);", "(Action<int>)OnHit, HookHub.Method(typeof(NativePatch), nameof(OnHit)));")) }, "", subs2));
        }

        // M1 B8a (migration design 1.4 item 7; SRC CoopFrameFix/PlayerTint.cs:158-164): the give-back of another module's taken-over
        // handler, HookHub.AddEvent with no probe and a handler that is no method group of the part, is accepted only inside the
        // part method of a reviewed addevent-giveback row for that event, and is not extracted (no counter, no subfeatures row)
        public static void TestAddEventGiveBack(TestContext ctx)
        {
            const string src = """
                using System;
                using TwinCells.Platform;

                public static class TakeOver
                {
                    static Delegate Taken;
                    public static void Install()
                    {
                        HookHub.AddEvent(ModuleId.CorpseRotation, HookHub.Event(typeof(dc.Hook_Entity), nameof(dc.Hook_Entity.applyAttackResult)), (Action<int>)OnHit);
                    }
                    static void GiveBack()
                    {
                        var hook = Taken;
                        HookHub.AddEvent(ModuleId.CorpseRotation, HookHub.Event(typeof(dc.Hook_Entity), nameof(dc.Hook_Entity.applyAttackResult)), hook);
                    }
                    static void Other()
                    {
                        HookHub.AddEvent(ModuleId.CorpseRotation, HookHub.Event(typeof(dc.Hook_Entity), nameof(dc.Hook_Entity.applyAttackResult)), Taken);
                    }
                    static void OnHit(int x) { }
                }
                """;
            const string subs = "01-CorpseRotation\tparts\tTakeOver::OnHit\thit\n";
            var noRow = PartsPass.Run(Input(ctx, new[] { new Part("01-CorpseRotation", "TakeOver.cs", src) }, "", subs));
            HasError(noRow, "an addevent-giveback row event:dc.Hook_Entity::applyAttackResult>TakeOver::GiveBack in build/partspass-rules.tsv");
            var withRow = Input(ctx, new[] { new Part("01-CorpseRotation", "TakeOver.cs", src) }, "", subs);
            withRow.RulesLines.Add("addevent-giveback\tevent:dc.Hook_Entity::applyAttackResult>TakeOver::GiveBack\ttest");
            var ok = PartsPass.Run(withRow);
            // the Other method's give-back has no row of its own: still an error (the row names one method)
            HasError(ok, "an addevent-giveback row event:dc.Hook_Entity::applyAttackResult>TakeOver::Other in build/partspass-rules.tsv");
            TestContext.True(!ok.Errors.Any(e => e.Contains("TakeOver::GiveBack", StringComparison.Ordinal)), "GiveBack's give-back is accepted with its row: " + string.Join(" | ", ok.Errors));
            var only = Input(ctx, new[] { new Part("01-CorpseRotation", "TakeOver.cs", src.Replace("HookHub.AddEvent(ModuleId.CorpseRotation, HookHub.Event(typeof(dc.Hook_Entity), nameof(dc.Hook_Entity.applyAttackResult)), Taken);", "")) }, "", subs);
            only.RulesLines.Add("addevent-giveback\tevent:dc.Hook_Entity::applyAttackResult>TakeOver::GiveBack\ttest");
            var r = PartsPass.Run(only);
            NoErrors(r);
            TestContext.Equal("1\t-\t01-CorpseRotation\tprobe\tTakeOver::OnHit\tevent:dc.Hook_Entity::applyAttackResult", string.Join("|", r.PatchMethods), "the give-back is not extracted: only the method-group install is counted");
            TestContext.Equal(1, r.Report.NativeHooks, "native hooks");
            var bad = Input(ctx, new[] { new Part("01-CorpseRotation", "TakeOver.cs", src) }, "", subs);
            bad.RulesLines.Add("addevent-giveback\tdc.Hook_Entity::applyAttackResult\ttest");
            HasError(PartsPass.Run(bad), "an addevent-giveback row is 'event:Type::name>Type::Method'");
        }

        // ---------------------------------------------------------------- transpiler report slots (D-M1-22)
        public static void TestTranspilerMatchedSlot(TestContext ctx)
        {
            const string src = """
                using System.Collections.Generic;
                using HarmonyLib;
                using TwinCells.Platform;

                public static class TrPatch
                {
                    public static void Install(Harmony h)
                    {
                        HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)), transpiler: HookHub.Transpiler(typeof(TrPatch), nameof(Transpile)));
                    }
                    static IEnumerable<object> Transpile(IEnumerable<object> code)
                    {
                        int sites = 0;
                        foreach (var c in code) { sites++; yield return c; }
                        HookHub.Matched(sites);
                    }
                    static int Select(int x) => x + 1;
                }
                """;
            const string tsv = "7\t02-DeadCamera\tTrPatch::Transpile\tLegacy.Target::Bar()\t1\treported\tTrPatch::Select";
            const string subs = "02-DeadCamera\tparts\tTrPatch::Transpile\tcamera\n";
            var r = Run(ctx, new[] { new Part("02-DeadCamera", "Tr.cs", src) }, tsv, subs);
            NoErrors(r);
            LinesKept(r);
            var text = Text(r, "Tr.cs");
            Contains(text, "HookHub.Matched(7,sites);", "the transpiler's slot is inserted");
            Contains(text, "static int Select(int x) { global::TwinCells.Platform.PatchCounters.Hit(1); return x + 1; }", "the helper of transpilers.tsv is counted");
            TestContext.Equal("1\t-\t02-DeadCamera\thelper\tTrPatch::Select\tLegacy.Target::Bar()", string.Join("|", r.PatchMethods), "helper slot");
            TestContext.Equal("02-DeadCamera\ttranspiler\tLegacy.Target::Bar()\tTrPatch::Transpile\t?\t-1\t-\t-\tTrPatch::Install", string.Join("|", r.PatchTargets), "transpiler row");
            TestContext.Equal(1, r.Report.MatchedRewrites, "Matched rewrites");
            var a = Load(r);
            var t = a.GetType("TrPatch", true);
            var outSeq = ((IEnumerable<object>)t.GetMethod("Transpile", All).Invoke(null, new object[] { new object[] { 1, 2 } })).ToList();
            TestContext.Equal(2, (int)t.GetMethod("Select", All).Invoke(null, new object[] { 1 }), "helper result");
            TestContext.Equal("matched 7=2,1", string.Join(",", Log(a)), "the report carries the slot and the count");
            NotJitp(t.GetMethod("Transpile", All), "iterator transpiler (exempt)");

            HasError(Run(ctx, new[] { new Part("02-DeadCamera", "Tr.cs", src) }, "", subs), "has 0 build/transpilers.tsv rows");
            HasError(Run(ctx, new[] { new Part("02-DeadCamera", "Tr.cs", src.Replace("HookHub.Matched(sites);", "")) }, tsv, subs), "never calls HookHub.Matched(n)");
            HasError(Run(ctx, new[] { new Part("02-DeadCamera", "Tr.cs", src.Replace("=> x + 1;", "{ HookHub.Matched(x); return x + 1; }")) }, tsv, subs), "HookHub.Matched outside a reported transpiler");
            HasError(Run(ctx, new[] { new Part("02-DeadCamera", "Tr.cs", src) }, tsv + "\n8\t02-DeadCamera\tTrPatch::Transpile\tLegacy.Target::Qux()\t1\treported\t-", subs), "stale row");
        }

        // M1 B7a (gap G3-P-4; SRC CoopBranchVisibilityPatch.cs:118-119 installs DownedLevelTestTranspiler on two targets): a
        // reported transpiler with one build/transpilers.tsv row per target declares MethodBase __originalMethod, and its
        // Matched(n) becomes Matched(first slot, n, __originalMethod), which HookHub resolves to the row of the rebuilt target
        public static void TestTranspilerOnTwoTargets(TestContext ctx)
        {
            const string src = """
                using System.Collections.Generic;
                using System.Reflection;
                using HarmonyLib;
                using TwinCells.Platform;

                public static class TwoTr
                {
                    public static void Install(Harmony h)
                    {
                        HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)), transpiler: HookHub.Transpiler(typeof(TwoTr), nameof(Transpile)));
                        HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), "Qux"), transpiler: HookHub.Transpiler(typeof(TwoTr), nameof(Transpile)));
                    }
                    static IEnumerable<object> Transpile(IEnumerable<object> code, MethodBase __originalMethod)
                    {
                        var list = new List<object>(code);
                        HookHub.Matched(list.Count);
                        return list;
                    }
                }
                """;
            const string tsv = "8\t02-DeadCamera\tTwoTr::Transpile\tLegacy.Target::Qux()\t1\treported\t-\n" +
                               "7\t02-DeadCamera\tTwoTr::Transpile\tLegacy.Target::Bar()\t1\treported\t-";
            const string subs = "02-DeadCamera\tparts\tTwoTr::Transpile\tcamera\n";
            var r = Run(ctx, new[] { new Part("02-DeadCamera", "Two.cs", src) }, tsv, subs);
            NoErrors(r);
            LinesKept(r);
            Contains(Text(r, "Two.cs"), "HookHub.Matched(7,list.Count,__originalMethod);", "the first slot and __originalMethod are inserted");
            TestContext.Equal(1, r.Report.MatchedRewrites, "Matched rewrites");
            var a = Load(r);
            var t = a.GetType("TwoTr", true);
            var target = a.GetType("Legacy.Target", true);
            t.GetMethod("Transpile", All).Invoke(null, new object[] { new object[] { 1, 2, 3 }, target.GetMethod("Qux", All) });
            TestContext.Equal("matched 7=3@Qux", string.Join(",", Log(a)), "the report names the rebuilt target (HookHub resolves its row)");

            // without the parameter: the second row is refused (the report could not name its target)
            HasError(Run(ctx, new[] { new Part("02-DeadCamera", "Two.cs", src.Replace(", MethodBase __originalMethod)", ")")) }, tsv, subs),
                "reported transpiler TwoTr::Transpile has more than one install but no parameter `System.Reflection.MethodBase __originalMethod`");
            // a parameter of another type or name is not Harmony's injected one
            HasError(Run(ctx, new[] { new Part("02-DeadCamera", "Two.cs", src.Replace("MethodBase __originalMethod)", "MethodBase original)")) }, tsv, subs), "has more than one install but no parameter");
            // the report inside a lambda or local function cannot pass the method's own parameter
            var inLocal = src.Replace("HookHub.Matched(list.Count);", "void Report(int n) { HookHub.Matched(n); } Report(list.Count);");
            HasError(Run(ctx, new[] { new Part("02-DeadCamera", "Two.cs", inLocal) }, tsv, subs), "HookHub.Matched of a transpiler with more than one install must stand in the method's own body");
            // one method with a reported and a selfAsserted row stays an error (selfAsserted is part 18's mode only, D-M1-24)
            var src18 = src.Replace("ModuleId.DeadCamera", "ModuleId.SteamInvite");
            var tsv18 = tsv.Replace("02-DeadCamera", "18-SteamInvite").Replace("\t1\treported\t-\n", "\t1\tselfAsserted\t-\n");
            HasError(Run(ctx, new[] { new Part("18-SteamInvite", "Two.cs", src18) }, tsv18, subs.Replace("02-DeadCamera", "18-SteamInvite")), "has a reported and a selfAsserted install");
            // a single install keeps the two-argument report, with or without the parameter
            var one = src.Replace("HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), \"Qux\"), transpiler: HookHub.Transpiler(typeof(TwoTr), nameof(Transpile)));", "");
            var r1 = Run(ctx, new[] { new Part("02-DeadCamera", "Two.cs", one) }, "7\t02-DeadCamera\tTwoTr::Transpile\tLegacy.Target::Bar()\t1\treported\t-", subs);
            NoErrors(r1);
            Contains(Text(r1, "Two.cs"), "HookHub.Matched(7,list.Count);", "one install: Matched(slot, n)");
        }

        // M1 B7a (D-M1-23 (b) extended; SRC CoopBranchVisibilityPatch.cs:114-131 and ComboFixPatch.cs:210-219 install through a
        // local function `Patch(target, prefix, ...)` of Install): a local function of a part method is a helper with the rules of
        // a private static one (direct calls, no parameter written, one level); a lambda is still refused
        public static void TestLocalFunctionHelper(TestContext ctx)
        {
            const string src = """
                using System.Reflection;
                using HarmonyLib;
                using TwinCells.Platform;

                public static class LocalPatch
                {
                    public static void Install(Harmony h)
                    {
                        void Patch(MethodBase target, string prefix, string postfix)
                        {
                            HookHub.Patch(ModuleId.CorpseRotation, h, target, prefix: prefix == null ? null : HookHub.Prefix(typeof(LocalPatch), prefix), postfix: postfix == null ? null : HookHub.Postfix(typeof(LocalPatch), postfix));
                        }
                        Patch(HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)), nameof(Pre), null);
                        Patch(HookHub.Method(typeof(Legacy.Target), "Qux"), null, nameof(Post));
                    }
                    static void Pre() { }
                    static void Post() { }
                }
                """;
            const string subs = "01-CorpseRotation\tparts\tLocalPatch::Pre\tx\n01-CorpseRotation\tparts\tLocalPatch::Post\tx\n";
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Local.cs", src) }, "", subs);
            NoErrors(r);
            LinesKept(r);
            TestContext.SameItems(new[]
            {
                "01-CorpseRotation\tpostfix\tLegacy.Target::Qux()\tLocalPatch::Post\t?\t-1\t-\t-\tLocalPatch::Install>LocalPatch::Patch",
                "01-CorpseRotation\tprefix\tLegacy.Target::Bar()\tLocalPatch::Pre\t?\t-1\t-\t-\tLocalPatch::Install>LocalPatch::Patch",
            }, r.PatchTargets, "one row per call of the local helper, the via column names it");
            TestContext.Equal(2, r.Report.HelperExpansions, "helper expansions");
            Load(r);

            // a parameter of the local helper written in its body
            var assigns = src.Replace("HookHub.Patch(ModuleId.CorpseRotation, h, target,", "prefix ??= \"Pre\"; HookHub.Patch(ModuleId.CorpseRotation, h, target,");
            TestContext.True(assigns != src, "sample edit applied");
            HasError(Run(ctx, new[] { new Part("01-CorpseRotation", "Local.cs", assigns) }, "", subs), "assigns its parameter 'prefix'");
            // a lambda is no helper (the leading ';' ends the delegate's declaration after its block body)
            var lambda = src.Replace("void Patch(MethodBase target, string prefix, string postfix)", "System.Action<MethodBase, string, string> Patch = (target, prefix, postfix) =>")
                            .Replace("Patch(HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)), nameof(Pre), null);", "; Patch(HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)), nameof(Pre), null);");
            TestContext.True(lambda != src && lambda.Contains("=>", StringComparison.Ordinal), "sample edit applied");
            HasError(Run(ctx, new[] { new Part("01-CorpseRotation", "Local.cs", lambda) }, "", subs), "run-time argument");
        }

        // ---------------------------------------------------------------- sub-features (migration design 6, input 2)
        public static void TestSubfeatureRows(TestContext ctx)
        {
            var parts = new[] { new Part("01-CorpseRotation", "Corpse.cs", Basic) };
            NoErrors(Run(ctx, parts, "", BasicSubs + "01-CorpseRotation\tworker\tSteamInviteRuntime::SetupTranspiler\tS1\n"));
            HasError(Run(ctx, parts, "", "01-CorpseRotation\tparts\tCorpsePatch::AfterBar\tpin\n"), "prefix method CorpsePatch::BeforeQux has no build/subfeatures.tsv row");
            HasError(Run(ctx, parts, "", BasicSubs + "01-CorpseRotation\tparts\tCorpsePatch::AfterBar\tother\n"), "duplicate row for 01-CorpseRotation CorpsePatch::AfterBar");
            HasError(Run(ctx, parts, "", BasicSubs + "01-CorpseRotation\tparts\tCorpsePatch::Gone\tpin\n"), "stale row: CorpsePatch::Gone");
            HasError(Run(ctx, parts, "", BasicSubs + "01-CorpseRotation\tparts\tCorpsePatch::AfterBar\n"), "4 columns");
        }

        // ---------------------------------------------------------------- JIT parity (D-M1-04)
        public static void TestJitpMergeIntoExistingMethodImpl(TestContext ctx)
        {
            const string src = """
                using System.Runtime.CompilerServices;

                public static class JitSample
                {
                    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int A() => 1;
                    [MethodImpl(MethodImplOptions.NoInlining)] public static int B() => 2;
                    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)] public static int C() => 3;
                    [MethodImpl(256)] public static int D() => 4;
                    [MethodImpl] public static int E() => 5;
                    public static int F() => 6;
                }
                """;
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Jit.cs", src) });
            NoErrors(r);
            LinesKept(r);
            TestContext.Equal(5, r.Report.JitpMethods, "attributed methods (C already had both flags)");
            TestContext.Equal(4, r.Report.JitpMerged, "merged into an existing [MethodImpl]");
            TestContext.Equal(1, r.Report.JitpAlready, "already NoInlining|NoOptimization");
            var a = Load(r); // a second [MethodImpl] would be error CS0579
            foreach (var m in new[] { "A", "B", "C", "D", "E", "F" }) IsJitp(a.GetType("JitSample", true).GetMethod(m, All), m);
            TestContext.True((Flags(a, "JitSample", "A") & MethodImplAttributes.AggressiveInlining) != 0, "A keeps AggressiveInlining");
            TestContext.True((Flags(a, "JitSample", "D") & MethodImplAttributes.AggressiveInlining) != 0, "D keeps its short-form flags (256)");
            Contains(Text(r, "Jit.cs"), "[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining | global::System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)] public static int F()", "new attribute on the declaration's own line");
        }

        public static void TestJitpLambdasAndExemptions(TestContext ctx)
        {
            const string src = """
                using System;
                using System.Linq;
                using System.Linq.Expressions;

                public static class LambdaSample
                {
                    public static int Sum(int[] xs) => xs.Select(x => x + 1).Sum();
                    public static Func<int, int> Twice() => static y => y * 2;
                    public static Func<int, int> Typed() => (int w) => w - 1;
                    public static Func<int, int> Anon() => delegate (int v) { return v; };
                }
                """;
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Lambda.cs", src) });
            NoErrors(r);
            LinesKept(r);
            var text = Text(r, "Lambda.cs");
            Contains(text, "xs.Select([global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining | global::System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)] (x) => x + 1)", "simple lambda parenthesised and attributed");
            Contains(text, "NoOptimization)] static (y) => y * 2", "static simple lambda");
            Contains(text, "NoOptimization)] (int w) => w - 1", "parenthesised lambda");
            Contains(text, "delegate (int v) { return v; }", "anonymous method untouched");
            TestContext.Equal(2, r.Report.LambdasParenthesised, "simple lambdas parenthesised");
            TestContext.Equal(1, r.Report.JitpExempt["anonymous-method"], "anonymous-method exemption");
            // review round 5 (D-M1-30, finding C6): a lambda converted to an expression tree is a deny-list row (it was a
            // JITP exemption before)
            HasError(Run(ctx, new[] { new Part("01-CorpseRotation", "Tree.cs", "using System;\nusing System.Linq.Expressions;\npublic static class TreeSample { public static Expression<Func<int, int>> Tree() => z => z + 1; }\n") }),
                "deny-list expression-tree: a lambda converted to an expression tree");
            var a = Load(r);
            TestContext.Equal(5, (int)a.GetType("LambdaSample", true).GetMethod("Sum", All).Invoke(null, new object[] { new[] { 1, 2 } }), "Sum still works");
            var closures = a.GetType("LambdaSample", true).GetNestedTypes(BindingFlags.NonPublic).SelectMany(t => t.GetMethods(All)).ToList();
            foreach (var name in new[] { "<Sum>", "<Twice>", "<Typed>" })
            {
                var m = closures.SingleOrDefault(x => x.Name.StartsWith(name, StringComparison.Ordinal));
                TestContext.True(m != null, "lambda method " + name + " found");
                IsJitp(m, "lambda " + name);
            }
            NotJitp(closures.Single(x => x.Name.StartsWith("<Anon>", StringComparison.Ordinal)), "anonymous method");
        }

        public static void TestJitpNoConstructorAdded(TestContext ctx)
        {
            const string src = """
                using System;

                public class Holder
                {
                    public static int S = Init();
                    public int I = 5;
                    static int Init() => 7;
                }

                public class WithCtor
                {
                    public int I = 1;
                    public WithCtor() { }
                    static WithCtor() { }
                    ~WithCtor() { }
                    public int Auto { get; set; }
                    public int Expr => 5;
                    public int this[int i] => i;
                    public event Action Changed;
                    public static WithCtor operator +(WithCtor a, WithCtor b) => a;
                    public static explicit operator int(WithCtor w) => w.I;
                    public void Fire() => Changed?.Invoke();
                }
                """;
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Ctor.cs", src) });
            NoErrors(r);
            LinesKept(r);
            var text = Text(r, "Ctor.cs");
            TestContext.True(!text.Contains("Holder(", StringComparison.Ordinal), "no constructor added to Holder");
            Contains(text, "public int Expr { [global::System.Runtime.CompilerServices.MethodImpl(", "expression-bodied property becomes a getter");
            TestContext.Equal(2, r.Report.ImplicitInitializers, "Holder's static and instance initialisers stay in compiler-made constructors");
            TestContext.Equal(1, r.Report.JitpExempt["field-like-event"], "field-like event exempt");
            var a = Load(r);
            var holder = a.GetType("Holder", true);
            TestContext.True((holder.Attributes & TypeAttributes.BeforeFieldInit) != 0, "Holder keeps beforefieldinit");
            NotJitp(holder.TypeInitializer, "Holder's implicit .cctor");
            NotJitp(holder.GetConstructor(Type.EmptyTypes), "Holder's implicit .ctor");
            IsJitp(holder.GetMethod("Init", All), "Holder.Init");
            var w = a.GetType("WithCtor", true);
            IsJitp(w.GetConstructor(Type.EmptyTypes), "explicit .ctor");
            IsJitp(w.TypeInitializer, "explicit .cctor");
            foreach (var m in new[] { "Finalize", "get_Auto", "set_Auto", "get_Expr", "get_Item", "op_Addition", "op_Explicit", "Fire" }) IsJitp(w.GetMethod(m, All), m);
            NotJitp(w.GetMethod("add_Changed", All), "field-like event accessor");
        }

        public static void TestJitpIteratorAndAsyncExempt(TestContext ctx)
        {
            const string src = """
                using System.Collections.Generic;
                using System.Threading.Tasks;

                public static class IterSample
                {
                    public static IEnumerable<int> Items() { yield return 1; }
                    public static async Task<int> Later() { await Task.Yield(); return 1; }
                    public static int Plain() { int L() => 2; return L(); }
                    public static IEnumerable<int> LocalIter() { IEnumerable<int> G() { yield return 3; } return G(); }
                }
                """;
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Iter.cs", src) });
            NoErrors(r);
            TestContext.Equal(2, r.Report.JitpExempt["iterator"], "iterator method and iterator local function");
            TestContext.Equal(1, r.Report.JitpExempt["async"], "async method");
            TestContext.Equal(3, r.Report.JitpMethods, "Plain, its local function L, LocalIter");
            var a = Load(r);
            var t = a.GetType("IterSample", true);
            NotJitp(t.GetMethod("Items", All), "iterator Items");
            NotJitp(t.GetMethod("Later", All), "async Later");
            IsJitp(t.GetMethod("Plain", All), "Plain");
            IsJitp(t.GetMethod("LocalIter", All), "LocalIter");
            IsJitp(t.GetMethods(All).Single(m => m.Name.StartsWith("<Plain>g__L", StringComparison.Ordinal)), "local function L");
            NotJitp(t.GetMethods(All).Single(m => m.Name.StartsWith("<LocalIter>g__G", StringComparison.Ordinal)), "iterator local function G");
        }

        // review finding (JITP residuals): query clauses and record members are reported as exempt; AggressiveOptimization
        // fails
        public static void TestJitpQueryRecordAndAggressiveOptimization(TestContext ctx)
        {
            const string src = """
                using System.Linq;

                public static class QuerySample
                {
                    public static int[] Q(int[] xs) => (from x in xs where x > 1 select x * 2).ToArray();
                }
                public record Point(int X, int Y);
                """;
            var r = Run(ctx, new[] { new Part("01-CorpseRotation", "Query.cs", src) });
            NoErrors(r);
            TestContext.Equal(1, r.Report.JitpExempt["query-expression"], "query expression exempt");
            TestContext.Equal(1, r.Report.JitpExempt["record-members"], "record members exempt");
            TestContext.Equal(1, r.Report.JitpExempt["primary-ctor"], "positional record: primary constructor exempt");
            Load(r);
            const string aggressive = "using System.Runtime.CompilerServices;\npublic static class Hot { [MethodImpl(MethodImplOptions.AggressiveOptimization)] public static int F() => 1; }\n";
            HasError(Run(ctx, new[] { new Part("01-CorpseRotation", "Hot.cs", aggressive) }), "Hot.cs:2: [MethodImpl(AggressiveOptimization)] in parts/");
        }

        // ---------------------------------------------------------------- determinism (G1c runs the pass twice in one process)
        public static void TestDeterministic(TestContext ctx)
        {
            Part[] Parts() => new[]
            {
                new Part("01-CorpseRotation", "Corpse.cs", Basic),
                new Part("02-DeadCamera", "Camera.cs", Multi),
                new Part("03-Diag", "Diag.cs", Helper),
            };
            string subs = BasicSubs + MultiSubs + HelperSubs;
            string Snapshot(PassResult r) => string.Join("\n", r.NewTrees.Select(t => t.FilePath + "\n" + t.GetText())) + "\n" +
                string.Join("\n", r.PatchTargets) + "\n" + string.Join("\n", r.PatchMethods) + "\n" +
                string.Join(",", r.Report.JitpMethods, r.Report.CounterSlots, r.Report.SubSlots, r.Report.HelperExpansions, r.Report.Installs, r.Report.Targets) +
                string.Join(",", r.Report.Changed);
            var r1 = Run(ctx, Parts(), "", subs);
            var r2 = Run(ctx, Parts(), "", subs);
            NoErrors(r1);
            TestContext.True(Snapshot(r1) == Snapshot(r2), "two runs give identical trees, data and report");
            TestContext.Equal(3, r1.NewTrees.Count, "three trees rewritten");
            TestContext.Equal(6, r1.Report.CounterSlots, "slots across parts in part order");
            TestContext.Equal("1\t-\t01-CorpseRotation", string.Join("\t", r1.PatchMethods[0].Split('\t').Take(3)), "slot 1 is in the first part");
            var trees = r1.Output.SyntaxTrees.Select(t => t.FilePath).ToArray();
            TestContext.Equal("/_/legacy/Legacy.cs|/_/parts/01-CorpseRotation/Corpse.cs|/_/parts/02-DeadCamera/Camera.cs|/_/parts/03-Diag/Diag.cs|/_/src/Platform.cs",
                string.Join("|", trees), "tree order kept (ReplaceSyntaxTree)");
            Load(r1);
        }

        // ---------------------------------------------------------------- parts/order.tsv
        const string H1 = "1111111111111111111111111111111111111111111111111111111111111111";
        const string H2 = "2222222222222222222222222222222222222222222222222222222222222222";

        static OrderResult Order(string[] lines, string[] disk, Dictionary<string, string[]> hashes = null) =>
            PartsOrder.Validate(lines, disk, hashes ?? disk.ToDictionary(d => d, d => new[] { H1 }));

        public static void TestPartsOrder(TestContext ctx)
        {
            var good = new[]
            {
                "# header",
                "1\t01-CorpseRotation\tA.cs\t" + H1 + "\tunchanged",
                "2\t01-CorpseRotation\tB.cs\t-\tnew",
                "3\t01-CorpseRotation\tGone.cs\t" + H2 + "\tdeleted",
                "4\t19-SyncFixes\tCoopSyncFixes.Activation.cs\t" + H2 + "\tedited",
                "5\t19-SyncFixes\tCoopSyncFixes.cs\t" + H2 + "\tedited\tnote",
            };
            var disk = new[] { "parts/01-CorpseRotation/A.cs", "parts/01-CorpseRotation/B.cs", "parts/19-SyncFixes/CoopSyncFixes.Activation.cs", "parts/19-SyncFixes/CoopSyncFixes.cs" };
            var ok = Order(good, disk);
            TestContext.True(ok.Errors.Count == 0, "valid order: " + string.Join(" | ", ok.Errors));
            TestContext.Equal(string.Join("|", disk), string.Join("|", ok.Compiled.Select(e => e.RelPath)), "compiled in seq order, deleted left out");
            TestContext.Equal(0, Order(new[] { "# only a header" }, new string[0]).Errors.Count + Order(new string[0], new string[0]).Compiled.Count, "empty order and empty parts/");

            void Fails(string what, string[] lines, string[] d, string fragment, Dictionary<string, string[]> h = null)
            {
                var r = Order(lines, d, h);
                TestContext.True(r.Errors.Any(e => e.Contains(fragment, StringComparison.Ordinal)), what + ": expected '" + fragment + "', got: " + string.Join(" | ", r.Errors));
            }
            Fails("unlisted", good, disk.Append("parts/01-CorpseRotation/Extra.cs").ToArray(), "parts/01-CorpseRotation/Extra.cs is not listed");
            Fails("missing", good, disk.Where(x => !x.EndsWith("B.cs", StringComparison.Ordinal)).ToArray(), "listed file is missing: parts/01-CorpseRotation/B.cs");
            Fails("duplicate", good.Append("6\t19-SyncFixes\tcoopsyncfixes.cs\t" + H2 + "\tedited").ToArray(), disk, "duplicate entry");
            Fails("CSF order", new[] { good[0], good[1], good[2], good[3], "4\t19-SyncFixes\tCoopSyncFixes.cs\t" + H2 + "\tedited", "5\t19-SyncFixes\tCoopSyncFixes.Activation.cs\t" + H2 + "\tedited" }, disk, "19-SyncFixes files are not in OrdinalIgnoreCase order");
            Fails("unknown folder", new[] { "1\t31-Extra\tA.cs\t-\tnew" }, new string[0], "unknown part folder '31-Extra'");
            Fails("folder order", new[] { "1\t02-DeadCamera\tA.cs\t-\tnew", "2\t01-CorpseRotation\tA.cs\t-\tnew" }, new[] { "parts/02-DeadCamera/A.cs", "parts/01-CorpseRotation/A.cs" }, "parts must follow parts.json order");
            Fails("seq gap", new[] { "1\t01-CorpseRotation\tA.cs\t-\tnew", "3\t01-CorpseRotation\tB.cs\t-\tnew" }, new[] { "parts/01-CorpseRotation/A.cs", "parts/01-CorpseRotation/B.cs" }, "seq '3', expected 2");
            Fails("deleted but present", good, disk.Append("parts/01-CorpseRotation/Gone.cs").ToArray(), "is class deleted but exists");
            Fails("unchanged hash", good, disk, "SHA-256 differs from the SRC pin", disk.ToDictionary(d => d, d => new[] { H2 }));
            Fails("case", good, new[] { "parts/01-CorpseRotation/a.cs", disk[1], disk[2], disk[3] }, "case differs");
            Fails("class", new[] { "1\t01-CorpseRotation\tA.cs\t-\tcopied" }, new[] { "parts/01-CorpseRotation/A.cs" }, "change class 'copied'");
        }

        // ---------------------------------------------------------------- type-origin.tsv and empty catches
        public static void TestTypeOriginsAndEmptyCatches(TestContext ctx)
        {
            const string src = """
                public static class Outer
                {
                    public class Inner<T> { }
                    static void M()
                    {
                        try { } catch { }
                        try { } catch (System.Exception) { /* comment only */ }
                        try { } catch { M(); }
                    }
                }
                """;
            var input = Input(ctx, new[] { new Part("01-CorpseRotation", "Outer.cs", src) });
            var lines = BuildFacts.TypeOrigins(input.Compilation, "/_/");
            foreach (var expected in new[] { "Legacy.Target\tlegacy", "Outer\tparts/01-CorpseRotation", "Outer/Inner`1\tparts/01-CorpseRotation", "TwinCells.Platform.HookHub\tsrc" })
                TestContext.True(lines.Contains(expected), "type-origin line '" + expected + "'");
            TestContext.True(lines.SequenceEqual(lines.OrderBy(x => x, StringComparer.Ordinal)), "type-origin lines sorted ordinally");
            TestContext.Equal(2, BuildFacts.EmptyCatches(input.Parts[0].Tree), "empty catches (a comment does not count as a statement)");
            TestContext.Equal("worker", BuildFacts.OriginOfPath("/_/src.SteamWorker/SteamInviteRuntime.cs", "/_/"), "worker origin");
            TestContext.Equal("generated", BuildFacts.OriginOfPath("/_/obj/TwinCells.BuildStamp.g.cs", "/_/"), "stamp origin");
        }

        // ================================================================ M1 B1 review round 3 ("fail closed")
        // The negative samples are the round-3 parts-pass findings (verify-b1-partspass-r3 harness E3a, E3b, E3c, D4, E4,
        // E5, F8, C4, J6, J8, J10, G1; the F4c-e shapes are in TestMonoModDetourRejected).
        const string PreSub = "03-Diag\tparts\tR3::Pre\tx\n";
        static string R3(string body) => "using System;\nusing System.Linq;\nusing System.Reflection;\nusing HarmonyLib;\nusing TwinCells.Platform;\npublic static class R3\n{\n    static readonly Harmony H = new Harmony(\"r3\");\n" + body + "\n    static void Pre() { }\n}\n";
        static PassResult R3Run(TestContext ctx, string body, string subs = PreSub) => Run(ctx, new[] { new Part("03-Diag", "R3.cs", R3(body)) }, "", subs);
        const string PatchN = "HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), n), prefix: HookHub.Prefix(typeof(R3), nameof(Pre)));";

        // D-M1-23: a value the extraction reads must be the value the code installs (finding "unsound for mutable values
        // held in locals or helper parameters")
        public static void TestMutableValuesAreNotExtracted(TestContext ctx)
        {
            HasError(R3Run(ctx, "    public static void Install() { var names = new[] { \"Bar\", \"Baz\" }; names[0] = \"Qux\"; foreach (var n in names) " + PatchN + " }"),
                "local 'names' holds an array that is written or passed on");                                                       // E3a
            HasError(R3Run(ctx, "    public static void Install() { var names = new[] { \"Bar\", \"Baz\" }; Array.Fill(names, \"Qux\"); foreach (var n in names) " + PatchN + " }"),
                "local 'names' holds an array that is written or passed on");                                                       // E3b
            HasError(R3Run(ctx, "    public static void Install() { var ts = new[] { typeof(int) }; ts[0] = typeof(string); HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Foo\", ts), prefix: HookHub.Prefix(typeof(R3), nameof(Pre))); }"),
                "local 'ts' holds an array that is written or passed on");                                                          // E3c
            HasError(R3Run(ctx, "    public static void Install() { var alias = new[] { \"Bar\" }; var other = alias; other[0] = \"Qux\"; foreach (var n in alias) " + PatchN + " }"),
                "local 'alias' holds an array that is written or passed on");                                                       // aliasing
            HasError(R3Run(ctx, "    public static void Install() { P(typeof(Legacy.Target), \"Bar\", \"Baz\"); }\n    private static void P(Type t, params string[] names) { names[0] = \"Qux\"; foreach (var n in names) HookHub.Patch(ModuleId.Diag, H, HookHub.Method(t, n), prefix: HookHub.Prefix(typeof(R3), nameof(Pre))); }"),
                "helper R3::P parameter 'names' holds an array that the helper writes or passes on");                               // D4
            HasError(R3Run(ctx, "    public static void Install() { var pre = HookHub.Prefix(typeof(R3), nameof(Pre)); pre.priority = 900; HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: pre); }"),
                "local 'pre' holds a HookHub designator result that is used other than as a direct HookHub argument");              // E4
            HasError(R3Run(ctx, "    public static void Install() { P(HookHub.Prefix(typeof(R3), nameof(Pre))); }\n    private static void P(HarmonyMethod pre) { pre.priority = 900; HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: pre); }"),
                "helper R3::P parameter 'pre' holds a mutable value");                                                              // E4 through a helper
            HasError(R3Run(ctx, "    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(string), \"NoSuchMethod\") ?? HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: HookHub.Prefix(typeof(R3), nameof(Pre))); }"),
                "`??` on a HookHub designator result");                                                                             // E5
            // controls: an array only iterated, measured and passed straight on; a designator result passed straight on
            NoErrors(R3Run(ctx, "    public static void Install() { var names = new[] { \"Bar\", \"Baz\" }; _ = names.Length; foreach (var n in names) " + PatchN + " }"));
            NoErrors(R3Run(ctx, "    public static void Install() { var pre = HookHub.Prefix(typeof(R3), nameof(Pre)); HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: pre); }"));
            NoErrors(R3Run(ctx, "    public static void Install() { P(typeof(Legacy.Target), \"Bar\", \"Baz\"); }\n    private static void P(Type t, params string[] names) { _ = names.Length; foreach (var n in names) HookHub.Patch(ModuleId.Diag, H, HookHub.Method(t, n), prefix: HookHub.Prefix(typeof(R3), nameof(Pre))); }"));
        }

        // every HookHub member a part calls has a reviewed row of build/hookhub-api.tsv (finding F8: HookHub.Add was ignored)
        public static void TestHookHubApiIsAllowListed(TestContext ctx)
        {
            HasError(R3Run(ctx, "    public static void Install() { HookHub.Add(ModuleId.Diag, \"Hook_Room.onEnter\", new Action<int>(On), a => { }, a => { }); }\n    static void On(int x) { }", ""),
                "HookHub.Add is not in build/hookhub-api.tsv");
            // the uninstall roles are not extracted but take the part's own constant ModuleId
            NoErrors(R3Run(ctx, "    public static void Undo() { HookHub.Unpatch(ModuleId.Diag, H, null, null); HookHub.Remove(ModuleId.Diag, \"k\", null); }", ""));
            HasError(R3Run(ctx, "    public static void Undo() { HookHub.Unpatch(ModuleId.CorpseRotation, H, null, null); }", ""), "ModuleId 1 in 03-Diag (expected 3)");
            // the lists themselves: a row the pass cannot extract, and a missing list, fail the build
            var parts = new[] { new Part("03-Diag", "R3.cs", R3("    public static void Install() { }")) };
            var bad = Input(ctx, parts); bad.HookHubApiLines.Add("Add\tinstall-native\ttest row");
            HasError(PartsPass.Run(bad), "HookHub.Add is not a install-native member the parts pass can extract");
            var none = Input(ctx, parts); none.HookHubApiLines.Clear();
            HasError(PartsPass.Run(none), "build/hookhub-api.tsv is empty or missing");
            var noRules = Input(ctx, parts); noRules.RulesLines.Clear();
            HasError(PartsPass.Run(noRules), "build/partspass-rules.tsv is empty or missing");
            var unsourced = Input(ctx, parts); unsourced.RulesLines.Add("guarded-type\tHarmonyLib.AccessTools\t-");
            HasError(PartsPass.Run(unsourced), "a reviewed row names its value and its source");
        }

        // a multi-target method is named only inside a designator (finding C4: by-name lookups escaped the guard); every part
        public static void TestMultiTargetNameAnywhere(TestContext ctx)
        {
            string G(string extra) => "using System;\nusing System.Linq;\nusing System.Reflection;\nusing HarmonyLib;\nusing TwinCells.Platform;\npublic static class G\n{\n" +
                "    public static void Install(Harmony h)\n    {\n" +
                "        HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), \"Foo\", typeof(int)), prefix: HookHub.Prefix(typeof(G), nameof(Pre)));\n" +
                "        HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), \"Foo\", typeof(string)), prefix: HookHub.Prefix(typeof(G), nameof(Pre)));\n    }\n" +
                "    static void Pre() { }\n    static string Find(string key) => key;\n    public static object Lookup() { " + extra + " }\n}\n";
            const string subs = "02-DeadCamera\tparts\tG::Pre\tx\n";
            NoErrors(Run(ctx, new[] { new Part("02-DeadCamera", "G.cs", G("return null;")) }, "", subs));
            foreach (var form in new[]
            {
                "return typeof(G).GetMember(\"Pre\", BindingFlags.NonPublic | BindingFlags.Static);",
                "return typeof(G).GetTypeInfo().GetDeclaredMethod(\"Pre\");",
                "return Delegate.CreateDelegate(typeof(Action), typeof(G), \"Pre\");",
                "return typeof(G).GetMethods(BindingFlags.NonPublic | BindingFlags.Static).First(m => m.Name == \"Pre\");",
                "return typeof(G).InvokeMember(\"Pre\", BindingFlags.InvokeMethod | BindingFlags.NonPublic | BindingFlags.Static, null, null, null);",
                "return Find(\"G:Pre\");",
                "return Find(\"G.\" + \"Pre\");",
            })
                HasError(Run(ctx, new[] { new Part("02-DeadCamera", "G.cs", G(form)) }, "", subs), "names multi-target method G::Pre");
            // a lookup from another part's folder
            HasError(Run(ctx, new[] { new Part("02-DeadCamera", "G.cs", G("return null;")), new Part("04-DialogPresence", "Other.cs", "public static class Other { public static object F() => typeof(G).GetMethod(\"Pre\", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static); }") }, "", subs),
                "Other.cs:1: the string \"Pre\" names multi-target method G::Pre");
        }

        // JITP scope (findings J6, J10, J8): a partial constructor or partial event accessor with [MethodImpl] on its
        // declaring part, a lambda in a [CallerArgumentExpression] argument, a lambda that is the first element of a collection
        public static void TestJitpPartialCallerArgumentAndCollections(TestContext ctx)
        {
            const string pc = "using System.Runtime.CompilerServices;\npublic partial class PC\n{\n    [MethodImpl(MethodImplOptions.NoInlining)] public partial PC(int a);\n    public partial PC(int a) { _ = a; }\n}\n";
            HasError(Run(ctx, new[] { new Part("13-Perf", "PC.cs", pc) }), "PC.cs:5: partial constructor with [MethodImpl] on its declaring part");
            const string pcOk = "using System.Runtime.CompilerServices;\npublic partial class PC\n{\n    public partial PC(int a);\n    [MethodImpl(MethodImplOptions.NoInlining)] public partial PC(int a) { _ = a; }\n}\n";
            var rok = Run(ctx, new[] { new Part("13-Perf", "PC.cs", pcOk) });
            NoErrors(rok);
            IsJitp(Load(rok).GetType("PC", true).GetConstructor(new[] { typeof(int) }), "partial constructor (merged on the implementing part)");
            const string pe = "using System;\nusing System.Runtime.CompilerServices;\npublic partial class PE\n{\n    [method: MethodImpl(MethodImplOptions.NoInlining)] public partial event Action E;\n    public partial event Action E { add { } remove { } }\n}\n";
            HasError(Run(ctx, new[] { new Part("13-Perf", "PE.cs", pe) }), "PE.cs:6: partial event accessor with [MethodImpl] on its declaring part");
            const string cae = "using System;\nusing System.Runtime.CompilerServices;\npublic static class Cae\n{\n    static string Show(Func<int, int> f, [CallerArgumentExpression(\"f\")] string text = null) => text;\n    public static string Use() => Show(x => x + 1);\n}\n";
            HasError(Run(ctx, new[] { new Part("13-Perf", "Cae.cs", cae) }), "Cae.cs:6: a lambda or local function inside an argument that [CallerArgumentExpression] of Cae::Show captures");
            const string coll = "using System;\npublic static class Coll\n{\n    public static int Use() { Func<int, int>[] arr = [x => x + 1, (x) => x + 2]; return arr[0](1) + arr[1](1); }\n}\n";
            var rc = Run(ctx, new[] { new Part("13-Perf", "Coll.cs", coll) });
            NoErrors(rc);
            LinesKept(rc);
            var text = Text(rc, "Coll.cs");
            Contains(text, "[([global::System.Runtime.CompilerServices.MethodImpl(", "the first element is wrapped in parentheses");
            var again = CSharpSyntaxTree.ParseText(text, ParseOptions(), rc.NewTrees.Single().FilePath);
            TestContext.Equal(0, again.GetDiagnostics().Count(d => d.Severity == DiagnosticSeverity.Error), "the rewritten text re-parses without errors:\n" + text);
            var reparsed = rc.Output.ReplaceSyntaxTree(rc.NewTrees.Single(), again);
            using (var ms = new MemoryStream())
                TestContext.True(reparsed.Emit(ms).Success, "the re-parsed text compiles");
            var t = Load(rc).GetType("Coll", true);
            TestContext.Equal(5, (int)t.GetMethod("Use", All).Invoke(null, null), "both lambdas still run");
            foreach (var m in t.GetNestedTypes(BindingFlags.NonPublic).SelectMany(x => x.GetMethods(All)).Where(x => x.Name.StartsWith("<Use>", StringComparison.Ordinal))) IsJitp(m, "lambda " + m.Name);
            // review round 4 (minor finding J2): a lambda that is the value of a dictionary index initializer, and an
            // element of a collection initializer, re-parse
            const string dict = "using System;\nusing System.Collections.Generic;\npublic static class Dict\n{\n    public static int Use() { var d = new Dictionary<int, Func<int, int>> { [1] = x => x + 7 }; var l = new List<Func<int, int>> { x => x + 1 }; return d[1](1) + l[0](1); }\n}\n";
            var rd = Run(ctx, new[] { new Part("13-Perf", "Dict.cs", dict) });
            NoErrors(rd);
            var dtext = Text(rd, "Dict.cs");
            var dagain = CSharpSyntaxTree.ParseText(dtext, ParseOptions(), rd.NewTrees.Single().FilePath);
            TestContext.Equal(0, dagain.GetDiagnostics().Count(d => d.Severity == DiagnosticSeverity.Error), "the rewritten initializer lambdas re-parse:\n" + dtext);
            TestContext.Equal(10, (int)Load(rd).GetType("Dict", true).GetMethod("Use", All).Invoke(null, null), "both lambdas still run");
        }

        // ================================================================ M1 B1 review round 4 ("fail closed", second pass)
        // The negative samples are the round-4 parts-pass findings (offline verification: D5a-D5g,
        // N3-N6, H5, H6, R17, R18, C2, C3, C7, D8, D10, M5; J2 is in TestJitpPartialCallerArgumentAndCollections).

        // D-M1-23 (c): arrays of (a) values only (finding "extraction is still unsound for mutable values": jagged arrays,
        // foreach variables, arrays of designator results)
        public static void TestMutableArraysOfMutableElements(TestContext ctx)
        {
            const string PatchSig = "HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Foo\", sig), prefix: HookHub.Prefix(typeof(R3), nameof(Pre)));";
            HasError(R3Run(ctx, "    static readonly Type[][] Sigs = { new[] { typeof(int) } };\n    public static void Install() { Tweak(); foreach (var sig in Sigs) " + PatchSig + " }\n    static void Tweak() { Sigs[0][0] = typeof(string); }"),
                "array of type System.Type[][] in a HookHub argument");                                                                   // D5a
            HasError(R3Run(ctx, "    public static void Install() { var sigs = new[] { new[] { typeof(int) } }; sigs[0][0] = typeof(string); foreach (var sig in sigs) " + PatchSig + " }"),
                "array of type System.Type[][] in a HookHub argument");                                                                   // D5b
            HasError(R3Run(ctx, "    static readonly Type[][] Sigs = { new[] { typeof(int) } };\n    public static void Install() { foreach (var sig in Sigs) { sig[0] = typeof(string); " + PatchSig + " } }"),
                "array of type System.Type[][] in a HookHub argument");                                                                   // D5c
            HasError(R3Run(ctx, "    public static void Install() { var pres = new[] { HookHub.Prefix(typeof(R3), nameof(Pre), priority: 400) }; pres[0].priority = 900; foreach (var p in pres) HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: p); }"),
                "array of type HarmonyLib.HarmonyMethod[] in a HookHub argument");                                                        // D5d
            HasError(R3Run(ctx, "    public static void Install() { foreach (var p in new[] { HookHub.Prefix(typeof(R3), nameof(Pre), priority: 400) }) { p.priority = 900; HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: p); } }"),
                "array of type HarmonyLib.HarmonyMethod[] in a HookHub argument");                                                        // D5e
            HasError(R3Run(ctx, "    static readonly HarmonyMethod[] Pres = { HookHub.Prefix(typeof(R3), nameof(Pre), priority: 400) };\n    public static void Install() { Pres[0].priority = 900; foreach (var p in Pres) HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: p); }"),
                "array of type HarmonyLib.HarmonyMethod[] in a HookHub argument");                                                        // D5f
            HasError(R3Run(ctx, "    public static void Install() { P(new[] { new[] { typeof(int) } }); }\n    private static void P(Type[][] sigs) { sigs[0][0] = typeof(string); foreach (var sig in sigs) " + PatchSig + " }"),
                "helper R3::P parameter 'sigs' holds a mutable value");                                                                   // D5g
            // D8: a reflective write by the field's name
            HasError(R3Run(ctx, "    static readonly string[] Names = { \"Bar\" };\n    public static void Install() { ((string[])typeof(R3).GetField(\"Names\", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null))[0] = \"Qux\"; foreach (var n in Names) " + PatchN + " }"),
                "the string \"Names\" names static readonly array Names");
            // controls: arrays of (a) values
            NoErrors(R3Run(ctx, "    static readonly string[] Names = { \"Bar\", \"Baz\" };\n    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Foo\", new[] { typeof(int) }), prefix: HookHub.Prefix(typeof(R3), nameof(Pre))); foreach (var n in Names) " + PatchN + " }"));
        }

        // a multi-target name only inside a designator an install consumes (finding N3-N6)
        public static void TestMultiTargetNameOnlyInInstallDesignators(TestContext ctx)
        {
            string G(string extra) => "using System;\nusing System.Linq;\nusing System.Reflection;\nusing HarmonyLib;\nusing TwinCells.Platform;\npublic static class G\n{\n" +
                "    public static void Install(Harmony h)\n    {\n" +
                "        HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), \"Foo\", typeof(int)), prefix: HookHub.Prefix(typeof(G), nameof(Pre)));\n" +
                "        HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(Legacy.Target), \"Foo\", typeof(string)), prefix: HookHub.Prefix(typeof(G), nameof(Pre)));\n    }\n" +
                "    static void Pre() { }\n    public static object Lookup() { " + extra + " }\n}\n";
            const string subs = "02-DeadCamera\tparts\tG::Pre\tx\n";
            foreach (var form in new[]
            {
                "return HookHub.Method(typeof(G), nameof(Pre)).Invoke(null, Array.Empty<object>());",                                       // N3
                "return HookHub.Prefix(typeof(G), nameof(Pre)).method;",                                                                   // N4
                "return Delegate.CreateDelegate(typeof(Action), (MethodInfo)HookHub.Method(typeof(G), nameof(Pre)));",                   // N5
            })
                HasError(Run(ctx, new[] { new Part("02-DeadCamera", "G.cs", G(form)) }, "", subs), "nameof(Pre) outside a HookHub designator");
            // N6: a helper parameter that feeds an install designator and a standalone designator
            const string n6 = "using System;\nusing HarmonyLib;\nusing TwinCells.Platform;\npublic static class HH\n{\n" +
                "    public static void Install() { Hook(\"Bar\", nameof(Pre)); Hook(\"Baz\", nameof(Pre)); }\n" +
                "    private static void Hook(string target, string pre)\n    {\n" +
                "        HookHub.Patch(ModuleId.DeadCamera, null, HookHub.Method(typeof(Legacy.Target), target), prefix: HookHub.Prefix(typeof(HH), pre));\n" +
                "        HookHub.Method(typeof(HH), pre).Invoke(null, Array.Empty<object>());\n    }\n    static void Pre() { }\n}\n";
            HasError(Run(ctx, new[] { new Part("02-DeadCamera", "HH.cs", n6) }, "", "02-DeadCamera\tparts\tHH::Pre\tx\n"), "nameof(Pre) outside a HookHub designator");
            // control: the same helper without the standalone designator
            NoErrors(Run(ctx, new[] { new Part("02-DeadCamera", "HH.cs", n6.Replace("        HookHub.Method(typeof(HH), pre).Invoke(null, Array.Empty<object>());\n", "")) }, "", "02-DeadCamera\tparts\tHH::Pre\tx\n"));
        }

        // every HookHub symbol a part names is a reviewed method (finding H5/H6); PatchCounters is the build's (C3)
        public static void TestHookHubSurfaceAndPatchCounters(TestContext ctx)
        {
            HasError(R3Run(ctx, "    public static int Install() { HookHub.Verbose = true; return HookHub.Journal.Count; }", ""), "HookHub member TwinCells.Platform.HookHub::Verbose is not in build/hookhub-api.tsv");   // H5
            HasError(R3Run(ctx, "    public static int Install() { return HookHub.Journal.Count; }", ""), "HookHub member TwinCells.Platform.HookHub::Journal is not in build/hookhub-api.tsv");
            HasError(R3Run(ctx, "    public static void Install() { HookHub.Tx.Begin(ModuleId.Diag); }", ""), "(a nested type) is not in build/hookhub-api.tsv");   // H6
            var usingStatic = "using static TwinCells.Platform.HookHub;\n" + R3("    public static void Install() { Verbose = true; }");
            HasError(Run(ctx, new[] { new Part("03-Diag", "R3.cs", usingStatic) }, "", ""), "HookHub member TwinCells.Platform.HookHub::Verbose");
            HasError(R3Run(ctx, "    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: HookHub.Prefix(typeof(R3), nameof(Pre))); }\n    public static void Elsewhere() { PatchCounters.Hit(1); }"),
                "TwinCells.Platform.PatchCounters in parts/: the build inserts every counter");                                           // C3
        }

        // one counter key per <kind>/<target> (finding C2, C7; C6 is the control)
        public static void TestCounterKeysPerKindAndTarget(TestContext ctx)
        {
            const string Ev = "HookHub.Event(typeof(dc.Hook_Entity), nameof(dc.Hook_Entity.applyAttackResult))";
            HasError(R3Run(ctx, "    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: HookHub.Prefix(typeof(R3), nameof(Pre)));\n" +
                                "        HookHub.AddEvent(ModuleId.Diag, " + Ev + ", new Action<int>(x => Pre()), HookHub.Method(typeof(R3), nameof(Pre))); }"),   // review round 6: the probe a lambda handler calls
                "counted method R3::Pre has 2 uses");                                                                                     // C2
            HasError(R3Run(ctx, "    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: HookHub.Prefix(typeof(R3), nameof(Pre)), postfix: HookHub.Postfix(typeof(R3), nameof(Pre))); }"),
                "counted method R3::Pre has 2 uses");                                                                                     // C7
            var c6 = R3Run(ctx, "    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: HookHub.Prefix(typeof(R3), nameof(Pre)));\n" +
                                "        HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Baz\"), postfix: HookHub.Postfix(typeof(R3), nameof(Pre))); }");
            NoErrors(c6);
            TestContext.Equal(1, c6.Report.MultiTargetMethods, "C6: one method on two targets as two kinds has one sub-slot per target");
        }

        // native install routes of ModCore and HaxeProxy (finding R17, R18); the SRC uses stay legal
        public static void TestNativeInstallRoutesRestricted(TestContext ctx)
        {
            HasError(R3Run(ctx, "    public static void Install() { ModCore.Modules.HashlinkHooks.Instance.CreateHook(\"Hero\", \"onDamage\", new Action<int>(On), false); }\n    static void On(int x) { }", ""),
                "guarded member ModCore.Modules.HashlinkHooks.CreateHook in parts/");                                                    // R17
            HasError(R3Run(ctx, "    public static void Install() { HaxeProxy.Runtime.Internals.HaxeProxyHelper.AddHook(1234, new Action<int>(On)); }\n    static void On(int x) { }", ""),
                "guarded member HaxeProxy.Runtime.Internals.HaxeProxyHelper.AddHook in parts/");                                         // R18
            HasError(R3Run(ctx, "    public static object Install() { return ModCore.Modules.NativeHooks.CreateHook(IntPtr.Zero, IntPtr.Zero, true); }", ""),
                "ModCore.Modules.NativeHooks in parts/ is a guarded type (restricted type ModCore.Modules.NativeHooks)");
            HasError(R3Run(ctx, "    public static void Install() { new ModCore.Modules.HashlinkHooks.HookHandle().Enable(); }", ""),
                "ModCore.Modules.HashlinkHooks/HookHandle in parts/ is a guarded type (restricted type ModCore.Modules.HashlinkHooks)");
            // (review round 6: typeof of these types as SRC uses it: a field lookup and a type comparison, OptHost.cs:454, OptMinimap.cs:221)
            NoErrors(R3Run(ctx, "    public static object Install(object v, MethodBase h) { _ = typeof(ModCore.Modules.HashlinkHooks).GetField(\"managers\", BindingFlags.NonPublic | BindingFlags.Instance); _ = h.DeclaringType != typeof(HaxeProxy.Runtime.Internals.HaxeProxyHelper); _ = ModCore.Modules.HashlinkHooks.Instance; return HaxeProxy.Runtime.Internals.HaxeProxyHelper.GetProxy<object>(v); }", ""));
        }

        // a designator never gets a null name (finding D10); selfAsserted is part 18's mode only (finding M5)
        public static void TestNullNameAndSelfAsserted(TestContext ctx)
        {
            HasError(R3Run(ctx, "    public static void Install() { Hook(\"Bar\", pre: nameof(Pre)); }\n    private static void Hook(string target, string pre = null, string post = null)\n    {\n" +
                                "        HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), target), prefix: HookHub.Prefix(typeof(R3), pre), postfix: HookHub.Postfix(typeof(R3), post));\n    }"),
                "HookHub.Postfix with a name that is null here");                                                                       // D10
            const string tr = "    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), transpiler: HookHub.Transpiler(typeof(R3), nameof(Tr))); }\n" +
                              "    static System.Collections.Generic.IEnumerable<int> Tr(System.Collections.Generic.IEnumerable<int> code) => code;";
            HasError(Run(ctx, new[] { new Part("03-Diag", "R3.cs", R3(tr)) }, "1\t03-Diag\tR3::Tr\tLegacy.Target::Bar()\t1\tselfAsserted\t-\n", "03-Diag\tparts\tR3::Tr\tx\n"),
                "selfAsserted is part 18's mode only");                                                                                   // M5
        }

        // ================================================================ review round 5 (M1 decision D-M1-30)
        const string RenameIn = "\n    static void Rename(in string s) { }";

        // D-M1-23 values taken by reference (finding "values passed by reference ... are accepted", D1-D15): deny-list rows
        // byref-value, deconstruct-element and unsafe-ref
        public static void TestRound5ByReferenceValues(TestContext ctx)
        {
            HasError(R3Run(ctx, "    public static void Install() { var n = \"Bar\"; Rename(in n); " + PatchN + " }" + RenameIn), "deny-list byref-value: local 'n' feeds a HookHub argument");    // D13
            HasError(R3Run(ctx, "    public static void Install() { var n = \"Bar\"; Rename(n); " + PatchN + " }" + RenameIn), "deny-list byref-value: local 'n' feeds a HookHub argument");      // D13, no keyword
            HasError(R3Run(ctx, "    public static void Install() { Hook(\"Bar\"); }\n    private static void Hook(string n) { Rename(in n); " + PatchN + " }" + RenameIn),
                "deny-list byref-value: helper R3::Hook passes or aliases its parameter 'n' by reference");                                // D14
            HasError(R3Run(ctx, "    static readonly string[] Names = { \"Bar\" };\n    public static void Install() { foreach (var n in Names) { Rename(n); " + PatchN + " } }" + RenameIn),
                "deny-list byref-value: foreach variable 'n' feeds a HookHub argument");                                                 // D12
            HasError(R3Run(ctx, "    static readonly string[] Names = { \"Bar\" };\n    public static void Install() { foreach (var n in Names) { ref readonly string r = ref n; " + PatchN + " } }"),
                "deny-list byref-value: foreach variable 'n'");
            var d1 = R3Run(ctx, "    static readonly string[] Names = { \"Bar\" };\n    public static void Install() { (Names[0], _) = (\"Baz\", 0); foreach (var n in Names) " + PatchN + " }");
            HasError(d1, "deny-list deconstruct-element: a deconstruction assignment into an array element");                            // D1
            HasError(d1, "static readonly array Names is written, taken by reference or passed on");
            HasError(R3Run(ctx, "    static readonly string[] Names = { \"Bar\" };\n    public static void Install() { Rename(Names[0]); foreach (var n in Names) " + PatchN + " }" + RenameIn),
                "deny-list byref-value: static readonly array Names");                                                                   // D2b
            HasError(R3Run(ctx, "    public static void Install() { var names = new[] { \"Bar\" }; Rename(names[0]); foreach (var n in names) " + PatchN + " }" + RenameIn),
                "deny-list byref-value: local 'names' holds an array");                                                                  // D3
            HasError(R3Run(ctx, "    public static void Install() { Hook(\"Bar\"); }\n    private static void Hook(params string[] names) { Rename(names[0]); foreach (var n in names) " + PatchN + " }" + RenameIn),
                "deny-list byref-value: helper R3::Hook parameter 'names'");                                                             // D4
            HasError(R3Run(ctx, "    static readonly string[] Names = { \"Bar\" };\n    public static void Install() { System.Runtime.CompilerServices.Unsafe.AsRef(in Names[0]) = \"Baz\"; foreach (var n in Names) " + PatchN + " }"),
                "deny-list unsafe-ref: System.Runtime.CompilerServices.Unsafe");                                                        // D2a
            HasError(R3Run(ctx, "    public static void Install() { System.Runtime.InteropServices.MemoryMarshal.GetReference(\"Bar\".AsSpan()) = 'Q'; }", ""),
                "deny-list unsafe-ref: System.Runtime.InteropServices.MemoryMarshal");
            HasError(R3Run(ctx, "    public static void Install() { var n = \"Bar\"; Rename(ref n); " + PatchN + " }\n    static void Rename(ref string s) { }"), "deny-list byref-value: local 'n'");   // D15
            // controls: by-reference uses of values that feed no HookHub argument stay legal (SRC: Interlocked on counters,
            // out locals)
            NoErrors(R3Run(ctx, "    static readonly long[] Counts = new long[4];\n    public static long Install(string s) { System.Threading.Interlocked.Increment(ref Counts[1]); int.TryParse(s, out var v); " +
                                "foreach (var n in new[] { \"Bar\" }) " + PatchN + " return Counts[1] + v; }"));
        }

        // the HarmonyLib surface outside HookHub (finding H1-H5), expression trees (C6), reflection to install routes (A8)
        public static void TestRound5DenyListRows(TestContext ctx)
        {
            HasError(R3Run(ctx, "    public static void Install() { Harmony.ReversePatch(typeof(Legacy.Target).GetMethod(\"Bar\"), new HarmonyMethod()); }", ""), "deny-list reverse-patch: Harmony.ReversePatch");   // H1/H2
            HasError(R3Run(ctx, "    public static void Install() { using (new Harmony(\"tc.other\")) { } }", ""), "deny-list harmony-dispose: a Harmony as a using resource");                    // H3
            HasError(R3Run(ctx, "    public static void Install() { using var h = new Harmony(\"tc.other\"); }", ""), "deny-list harmony-dispose: a Harmony as a using declaration");
            HasError(R3Run(ctx, "    public static void Install() { ((IDisposable)H).Dispose(); }", ""), "deny-list harmony-dispose");
            HasError(R3Run(ctx, "    public static void Install() { H.Dispose(); }", ""), "deny-list harmony-dispose: Dispose of a Harmony");
            HasError(R3Run(ctx, "    public static object Install() { object o = H; return o; }", ""), "deny-list harmony-dispose: a Harmony converted to System.Object");
            HasError(R3Run(ctx, "    public static void Install() { Use(H); }\n    static void Use<T>(T t) where T : IDisposable => t.Dispose();", ""), "deny-list harmony-dispose: a Harmony as the type argument");
            HasError(R3Run(ctx, "    public static void Install() { H.UnpatchSelf(); }", ""), "deny-list harmony-uninstall: Harmony.UnpatchSelf");
            HasError(R3Run(ctx, "    public static void Install(HarmonyLib.Patch p) { p.PatchMethod = null; }", ""), "deny-list harmony-patch-setter: a write to HarmonyLib.Patch.PatchMethod");  // H4
            HasError(R3Run(ctx, "    public static object Install() => new HarmonyLib.Patch { owner = \"x\" };", ""), "deny-list harmony-patch-setter: a write to HarmonyLib.Patch.owner");
            // expression trees (C6) and Expression factories by member name
            HasError(R3Run(ctx, "    public static void Install() { System.Linq.Expressions.Expression<Action> e = () => HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), HookHub.Prefix(typeof(R3), nameof(Pre)), null, null, null); }"),
                "deny-list expression-tree: a lambda converted to an expression tree");
            HasError(R3Run(ctx, "    public static object Install() => System.Linq.Expressions.Expression.Call(typeof(Legacy.Target), \"Bar\", null);", ""), "deny-list expression-tree: Expression.Call by member name");
            // reflection to install routes
            HasError(R3Run(ctx, "    public static object Install() => typeof(Harmony).GetMethods();", ""), "deny-list reflect-install-type: reflection GetMethods on HarmonyLib.Harmony");
            HasError(R3Run(ctx, "    public static object Install() => H.GetType().GetMethod(\"Foo\");", ""), "deny-list reflect-install-type: reflection GetMethod on HarmonyLib.Harmony");
            HasError(R3Run(ctx, "    public static object Install() => typeof(HookHub).GetMethod(\"Foo\");", ""), "deny-list reflect-install-type: reflection GetMethod on TwinCells.Platform.HookHub");
            HasError(R3Run(ctx, "    public static object Install(Type t) => t.GetMethod(\"UnpatchSelf\");", ""), "deny-list reflect-install-name: reflection GetMethod by the install member name \"UnpatchSelf\"");
            HasError(R3Run(ctx, "    public static object Install(Type t) => t.GetMethod(\"add_applyAttackResult\");", ""), "deny-list reflect-install-name");
            var a8 = R3Run(ctx, "    public static void Install() { Type.GetType(\"TwinCells.Platform.PatchCounters\").GetMethod(\"Hit\", new[] { typeof(int) }).Invoke(null, new object[] { 1 }); }", "");
            HasError(a8, "deny-list reflect-install-string: the string \"TwinCells.Platform.PatchCounters\"");                            // A8
            HasError(a8, "deny-list reflect-install-name: reflection GetMethod by the install member name \"Hit\"");
            HasError(R3Run(ctx, "    public static object Install() => Type.GetType(\"HarmonyLib.PatchProcessor, 0Harmony\");", ""), "deny-list reflect-install-string");
            // EventInfo accessors: invoked, stored or passed
            HasError(R3Run(ctx, "    public static void Install(EventInfo e) { e.AddMethod.Invoke(null, new object[] { (Action<int>)On }); }\n    static void On(int x) { }", ""), "deny-list event-accessor: EventInfo.AddMethod");
            HasError(R3Run(ctx, "    public static MethodInfo Install(EventInfo e) { var m = e.GetAddMethod(); return m; }", ""), "deny-list event-accessor: EventInfo.GetAddMethod");
            // controls: the SRC shapes (BossOutroPatch.cs:311-314 shape checks, OptHost.cs:454 managers field, Expression with
            // a FieldInfo, typeof(Harmony).Assembly is no lookup)
            NoErrors(R3Run(ctx, "    public static bool Install(EventInfo e) => e.AddMethod != null && e.AddMethod.IsStatic && e.GetRemoveMethod()?.GetMethodBody() != null;", ""));
            NoErrors(R3Run(ctx, "    public static object Install() => typeof(ModCore.Modules.HashlinkHooks).GetField(\"managers\", BindingFlags.NonPublic | BindingFlags.Instance);", ""));
            NoErrors(R3Run(ctx, "    public static object Install() => System.Linq.Expressions.Expression.Lambda<Func<int>>(System.Linq.Expressions.Expression.Constant(1)).Compile();", ""));
            NoErrors(R3Run(ctx, "    public static object Install() => typeof(Harmony).Assembly.Location + typeof(Legacy.Target).GetMethod(\"Bar\").Name;", ""));
            // a lookup on a Hook_* type whose result is only read (the SRC shape check OptMinimap.cs:205-209) stays legal;
            // the same result invoked fails; a Harmony compared with null is no conversion to object (SRC rollback guards)
            NoErrors(R3Run(ctx, "    public static bool Install(string name) { var add = typeof(dc.Hook_Entity).GetMethod(name); return add == null || add.GetMethodBody() != null; }", ""));
            HasError(R3Run(ctx, "    public static void Install(string name, Action<int> h) { var add = typeof(dc.Hook_Entity).GetMethod(name); add.Invoke(null, new object[] { h }); }", ""),
                "deny-list reflect-install-type: reflection GetMethod on dc.Hook_Entity");
            NoErrors(R3Run(ctx, "    public static bool Install() => H != null && !(H == null);", ""));
            // the inherited member of a restricted type is checked against that type's rows (minor finding)
            HasError(R3Run(ctx, "    public static object Install() => ModCore.Modules.HashlinkHooks.Instance.Logger;", ""), "guarded member ModCore.Modules.HashlinkHooks.Logger (declared in ModCore.Module`1)");
            NoErrors(R3Run(ctx, "    public static object Install() => ModCore.Modules.HashlinkHooks.Instance;", ""));
        }

        // the deny list is one reviewed list: every check has a row with a reason, no unknown id (D-M1-30)
        public static void TestDenyListIsReviewed(TestContext ctx)
        {
            var rows = File.ReadAllLines(Path.Combine(ctx.Need("RepoRoot"), "build", "deny-list.tsv"));
            var errs = DenyList.Validate(rows);
            TestContext.Equal(0, errs.Count, "the repository's deny list is valid: " + string.Join(" | ", errs));
            TestContext.True(DenyList.Validate(rows.Where(l => !l.StartsWith("unsafe-ref\t", StringComparison.Ordinal)).ToList()).Any(e => e.Contains("the check 'unsafe-ref' has no reviewed row")), "a check without its row fails");
            TestContext.True(DenyList.Validate(rows.Concat(new[] { "evil\tparts\tx\ty" }).ToList()).Any(e => e.Contains("no check of scope parts has the id 'evil'")), "an unknown id fails");
            TestContext.True(DenyList.Validate(rows.Select(l => l.StartsWith("monomod\t", StringComparison.Ordinal) ? "monomod\tparts\tx\t-" : l).ToList()).Any(e => e.Contains("names its construct and its reason")), "a row without a reason fails");
            TestContext.True(DenyList.Validate(rows.Concat(new[] { "monomod\tparts\tx\ty" }).ToList()).Any(e => e.Contains("duplicate id monomod")), "a duplicate id fails");
            var input = Input(ctx, new[] { new Part("01-CorpseRotation", "Corpse.cs", Basic) }, "", BasicSubs);
            input.DenyListLines.Clear();
            HasError(PartsPass.Run(input), "build/deny-list.tsv: the check 'unsafe-ref' has no reviewed row");
        }

        // the scope-"all" rows (build.ps1 and the R-opt child): a type-conflict diagnostic, suppressed or not, and a pragma
        // that is bare or names CS0435-CS0438 (finding "CS0436 can be switched off by a #pragma")
        public static void TestTypeConflictRows(TestContext ctx)
        {
            var po = ParseOptions();
            var refs = Directory.GetFiles(ctx.Need("RefPackDir"), "*.dll").OrderBy(x => x, StringComparer.Ordinal).Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToList();
            var co = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithReportSuppressedDiagnostics(true)
                .WithSpecificDiagnosticOptions(DenyList.TypeConflictIds.ToDictionary(x => x, x => ReportDiagnostic.Error));
            var shadow = CSharpSyntaxTree.ParseText("namespace System.Buffers.Binary { internal static class BinaryPrimitives { public static int ReadInt32LittleEndian(System.ReadOnlySpan<byte> s) => 0; } }\n", po, "/_/src/Shadow.cs");
            List<string> Hits(string useText)
            {
                var use = CSharpSyntaxTree.ParseText(useText, po, "/_/legacy/U.cs");
                var comp = CSharpCompilation.Create("TypeConflict", new[] { shadow, use }, refs, co);
                return DenyList.TypeConflicts(new[] { shadow, use }, comp.GetDiagnostics());
            }
            const string Use = "public static class U { public static int R(byte[] b) => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(b); }\n";
            var hidden = Hits("#pragma warning disable CS0436\n" + Use);
            TestContext.True(hidden.Any(h => h.Contains("U.cs:1: deny-list type-conflict-pragma")), "the pragma is a hit: " + string.Join(" | ", hidden));
            TestContext.True(hidden.Any(h => h.Contains("deny-list type-conflict-diagnostic: CS0436 (suppressed)")), "the suppressed CS0436 is a hit: " + string.Join(" | ", hidden));
            TestContext.True(Hits(Use).Any(h => h.Contains("deny-list type-conflict-diagnostic: CS0436 ") && !h.Contains("(suppressed)")), "the reported CS0436 is a hit");
            foreach (var p in new[] { "#pragma warning disable", "#pragma warning disable 436", "#pragma warning disable CS8602, cs0435", "#pragma warning disable 0437" })
                TestContext.True(Hits(p + "\n" + Use).Any(h => h.Contains("deny-list type-conflict-pragma")), "'" + p + "' is a hit");
            var noShadow = CSharpSyntaxTree.ParseText("public static class V { public static int R(byte[] b) => b.Length; }\n", po, "/_/src/V.cs");
            foreach (var p in new[] { "#pragma warning disable CS8602", "#pragma warning restore CS0436", "#pragma warning disable CS0162 // unreachable" })
            {
                var t = CSharpSyntaxTree.ParseText(p + "\npublic static class W { }\n", po, "/_/legacy/W.cs");
                var hits = DenyList.TypeConflicts(new[] { t, noShadow }, CSharpCompilation.Create("NoConflict", new[] { t, noShadow }, refs, co).GetDiagnostics());
                TestContext.Equal(0, hits.Count, "'" + p + "' is no hit: " + string.Join(" | ", hits));
            }
        }

        // ================================================================ review round 6 (D-M1-30: the deny list grows)
        // The negative samples are the round-6 verifiers' evasion cases (probe/Cases.cs E1-E17; the gate lens's deny plants
        // e-makeref-*, e-dispose-*, e-reflect-type-local-box, e-reflect-string-literal, e-reflect-getfields-element) on the
        // stand-in platform of this file; the controls are the SRC shapes each row must keep legal.

        // __makeref/__refvalue/__arglist (findings E1-E3, e-makeref-local, e-makeref-element)
        public static void TestRound6TypedReference(TestContext ctx)
        {
            var e1 = R3Run(ctx, "    public static void Install() { var n = \"Bar\"; TypedReference tr = __makeref(n); __refvalue(tr, string) = \"Baz\"; " + PatchN + " }");
            HasError(e1, "deny-list typed-reference: '__makeref(n)'");                                                                  // E1
            HasError(e1, "deny-list typed-reference: '__refvalue(tr, string)'");
            HasError(e1, "deny-list typed-reference: System.TypedReference");
            HasError(e1, "deny-list byref-value: local 'n' feeds a HookHub argument but is passed or aliased by reference");             // WriteOf names the value too
            HasError(R3Run(ctx, "    static readonly string[] Names = { \"Bar\" };\n    public static void Install() { var tr = __makeref(Names[0]); __refvalue(tr, string) = \"Baz\"; foreach (var n in Names) " + PatchN + " }"),
                "deny-list typed-reference: '__makeref(Names[0])'");                                                                    // E2
            HasError(R3Run(ctx, "    public static void Install() { Hook(\"Bar\"); }\n    private static void Hook(string n) { var tr = __makeref(n); __refvalue(tr, string) = \"Baz\"; " + PatchN + " }"),
                "deny-list typed-reference: '__makeref(n)'");                                                                           // E3
            var al = R3Run(ctx, "    static int V(__arglist) { var it = new ArgIterator(__arglist); return it.GetRemainingCount(); }\n    public static int Install() => V(__arglist(1, 2));", "");
            HasError(al, "deny-list typed-reference: an __arglist parameter");
            HasError(al, "deny-list typed-reference: __arglist");
            HasError(al, "deny-list typed-reference: System.ArgIterator");
        }

        // [UnsafeAccessor] (findings E14, E15): only the reviewed rows (the SRC accessors on NetNode)
        public static void TestRound6UnsafeAccessor(TestContext ctx)
        {
            const string UA = "System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = ";
            HasError(R3Run(ctx, "    [" + UA + "\"_firstChar\")] static extern ref char FirstChar(string s);\n    public static void Install() { FirstChar(\"Bar\") = 'Q'; HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: HookHub.Prefix(typeof(R3), nameof(Pre))); }"),
                "deny-list unsafe-accessor: [UnsafeAccessor] System.String|Field|_firstChar reaches System.String");                    // E14
            HasError(R3Run(ctx, "    [" + UA + "\"owner\")] static extern ref string Owner(Patch p);\n    public static void Install(Patch p) { Owner(p) = \"evil\"; }", ""),
                "deny-list unsafe-accessor: [UnsafeAccessor] HarmonyLib.Patch|Field|owner reaches the install-capable type HarmonyLib.Patch");   // E15
            HasError(R3Run(ctx, "    [" + UA + "\"_other\")] static extern ref int Other(NetNode n);\n    public static int Install(NetNode n) => Other(n);", ""),
                "deny-list unsafe-accessor: [UnsafeAccessor] NetNode|Field|_other (only a reviewed unsafe-accessor row");
            // control: the three reviewed SRC accessors (CoopSyncFixes.WireEpoch.cs:246-248)
            NoErrors(R3Run(ctx, "    [" + UA + "\"_sync\")] static extern ref object SyncField(NetNode net);\n    [" + UA + "\"_clientsLock\")] static extern ref object ClientsLockField(NetNode net);\n" +
                                "    [" + UA + "\"_useSteamTransport\")] static extern ref bool SteamField(NetNode net);\n    public static object Install(NetNode n) => SyncField(n) ?? ClientsLockField(n) ?? SteamField(n);", ""));
        }

        // native code (finding E13): extern + DllImport, Marshal writes, NativeLibrary; the SRC reads stay legal
        public static void TestRound6PInvoke(TestContext ctx)
        {
            var e13 = R3Run(ctx, "    [System.Runtime.InteropServices.DllImport(\"kernel32.dll\")] static extern bool VirtualProtect(IntPtr a, UIntPtr size, uint prot, out uint old);\n" +
                                 "    public static void Install(IntPtr p) { VirtualProtect(p, (UIntPtr)12, 0x40, out _); System.Runtime.InteropServices.Marshal.Copy(new byte[12], 0, p, 12); }", "");
            HasError(e13, "deny-list pinvoke: the extern method R3::VirtualProtect");
            HasError(e13, "deny-list pinvoke: [DllImportAttribute]");
            HasError(e13, "deny-list pinvoke: Marshal.Copy");
            HasError(R3Run(ctx, "    public static IntPtr Install() => System.Runtime.InteropServices.NativeLibrary.Load(\"kernel32.dll\");", ""), "deny-list pinvoke: System.Runtime.InteropServices.NativeLibrary");
            HasError(R3Run(ctx, "    public static void Install(IntPtr p) => System.Runtime.InteropServices.Marshal.WriteInt32(p, 1);", ""), "deny-list pinvoke: Marshal.WriteInt32");
            // controls: SRC reads native memory with Marshal.Read* and takes function pointers (ChainCache.cs:248)
            NoErrors(R3Run(ctx, "    public static long Install(IntPtr p) => System.Runtime.InteropServices.Marshal.ReadInt32(p) + System.Runtime.InteropServices.Marshal.ReadIntPtr(p, 8).ToInt64() + typeof(Legacy.Target).GetMethod(\"Bar\").MethodHandle.GetFunctionPointer().ToInt64();", ""));
        }

        // IL emission (finding E10): the reviewed SRC opcodes only, each a direct OpCodes field (or ?: of two)
        public static void TestRound6IlEmit(TestContext ctx)
        {
            const string Dm = "var dm = new System.Reflection.Emit.DynamicMethod(\"w\", typeof(void), Type.EmptyTypes, typeof(R3).Module, true); var il = dm.GetILGenerator(); ";
            var e10 = R3Run(ctx, "    static readonly string[] Names = { \"Bar\" };\n    public static void Install() { var f = typeof(R3).GetFields(BindingFlags.NonPublic | BindingFlags.Static)[0]; " + Dm +
                                 "il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, f); il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_0); il.Emit(System.Reflection.Emit.OpCodes.Ldnull); il.Emit(System.Reflection.Emit.OpCodes.Stelem_Ref); il.Emit(System.Reflection.Emit.OpCodes.Ret);\n" +
                                 "        ((Action)dm.CreateDelegate(typeof(Action)))(); foreach (var n in Names) " + PatchN + " }");
            HasError(e10, "deny-list il-emit: OpCodes.Stelem_Ref");                                                                     // E10
            HasError(e10, "deny-list reflect-field: reflection GetFields on the part type R3");
            HasError(R3Run(ctx, "    public static void Install(MethodInfo m) { " + Dm + "var op = System.Reflection.Emit.OpCodes.Call; il.Emit(op, m); }", ""), "deny-list il-emit: an OpCode from 'op'");
            HasError(R3Run(ctx, "    public static void Install() { " + Dm + "il.EmitCalli(System.Reflection.Emit.OpCodes.Calli, System.Runtime.InteropServices.CallingConvention.StdCall, typeof(void), Type.EmptyTypes); }", ""),
                "deny-list il-emit: an unmanaged EmitCalli");
            // control: the SRC shapes (CoopSyncFixes.cs:512, ShrineLateDeathPatch.Native.cs:39, the managed calli of CoopSyncFixes.cs:383)
            NoErrors(R3Run(ctx, "    public static void Install(MethodInfo m, bool c) { " + Dm + "il.Emit(c ? System.Reflection.Emit.OpCodes.Callvirt : System.Reflection.Emit.OpCodes.Call, m); " +
                                "il.EmitCalli(System.Reflection.Emit.OpCodes.Calli, CallingConventions.Standard, typeof(void), Type.EmptyTypes, null); il.Emit(System.Reflection.Emit.OpCodes.Ret); }", ""));
        }

        // expression trees built by the factory (finding E12): the reviewed read-only factories only
        public static void TestRound6ExpressionWrites(TestContext ctx)
        {
            var e12 = R3Run(ctx, "    public static void Install(FieldInfo f) { var body = System.Linq.Expressions.Expression.Assign(System.Linq.Expressions.Expression.ArrayAccess(System.Linq.Expressions.Expression.Field(null, f), System.Linq.Expressions.Expression.Constant(0)), System.Linq.Expressions.Expression.Constant(\"Baz\"));\n" +
                                 "        System.Linq.Expressions.Expression.Lambda<Action>(body).Compile()(); }", "");
            HasError(e12, "deny-list expression-tree: the System.Linq.Expressions member System.Linq.Expressions.Expression.Assign");     // E12
            HasError(e12, "deny-list expression-tree: the System.Linq.Expressions member System.Linq.Expressions.Expression.ArrayAccess");
            HasError(R3Run(ctx, "    public static object Install(MethodInfo m) => System.Linq.Expressions.Expression.Call(m, System.Linq.Expressions.Expression.Constant(1));", ""),
                "deny-list expression-tree: the System.Linq.Expressions member System.Linq.Expressions.Expression.Call");
            // control: the SRC shape (CoopDiagSnapshot.cs:25)
            NoErrors(R3Run(ctx, "    public static Func<object> Install(FieldInfo f) => System.Linq.Expressions.Expression.Lambda<Func<object>>(System.Linq.Expressions.Expression.Convert(System.Linq.Expressions.Expression.Field(null, f), typeof(object))).Compile();", ""));
        }

        // reflective field writes (findings E4-E8, e-reflect-string-literal, e-reflect-getfields-element)
        public static void TestRound6ReflectionFields(TestContext ctx)
        {
            var e4 = R3Run(ctx, "    public static void Install() { typeof(string).GetField(\"_firstChar\", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(\"Bar\", 'Q'); " +
                                "HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: HookHub.Prefix(typeof(R3), nameof(Pre))); }");
            HasError(e4, "deny-list reflect-field: reflection GetField on System.String");                                             // E4
            HasError(e4, "deny-list reflect-field: FieldInfo.SetValue on a string constant");
            HasError(e4, "deny-list reflect-install-string: the string \"_firstChar\"");
            HasError(R3Run(ctx, "    static readonly string[] Names = { \"Bar\" };\n    public static void Install() { var f = typeof(R3).GetFields(BindingFlags.NonPublic | BindingFlags.Static).Single(x => x.FieldType == typeof(string[]));\n" +
                                "        ((string[])f.GetValue(null))[0] = \"Baz\"; foreach (var n in Names) " + PatchN + " }"),
                "deny-list reflect-field: reflection GetFields on the part type R3");                                                   // E5
            var e6 = R3Run(ctx, "    public static void Install() { var n = \"Bar\"; Func<string> f = () => n; f.Target.GetType().GetField(\"n\").SetValue(f.Target, \"Baz\"); " + PatchN + " }");
            HasError(e6, "deny-list reflect-field: reflection GetField on a compiler-made closure type");                              // E6
            HasError(e6, "deny-list reflect-field: FieldInfo.SetValue on a closure");
            var e7 = R3Run(ctx, "    public static void Install(Patch p, MethodInfo evil) { typeof(Patch).GetField(\"owner\").SetValue(p, \"evil\"); }", "");
            HasError(e7, "deny-list reflect-field: reflection GetField on the install-capable type HarmonyLib.Patch");                 // E7
            HasError(e7, "deny-list reflect-field: FieldInfo.SetValue on the install-capable type HarmonyLib.Patch");
            HasError(R3Run(ctx, "    public static void Install() { typeof(HookHub).GetField(\"journal\", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null); }", ""),
                "deny-list reflect-field: reflection GetField on the install-capable type TwinCells.Platform.HookHub");               // E8
            HasError(R3Run(ctx, "    public static object Install() { Type s = typeof(string); return s.GetMethod(\"FillStringChecked\", BindingFlags.NonPublic | BindingFlags.Static); }", ""),
                "deny-list reflect-field: a non-public reflection GetMethod on System.String");
            HasError(R3Run(ctx, "    static readonly string[] Names = { \"Bar\" };\n    public static object Install() => typeof(R3).GetField(nameof(Names), BindingFlags.NonPublic | BindingFlags.Static);", ""),
                "deny-list reflect-field: reflection GetField on the part type R3");
            // controls: SRC's public lookup on String (CoopBranchVisibilityPatch.cs:288), field reflection on a non-part type,
            // a part's own non-array field by name (CoopSyncFixes.cs:343-345), the reviewed HashlinkHooks field read
            NoErrors(R3Run(ctx, "    static readonly object Box = new object();\n    public static object Install(object o) { o.GetType().GetField(\"x\", BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(o, 1);\n" +
                                "        typeof(Legacy.Target).GetField(\"y\", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, 2);\n" +
                                "        return typeof(string).GetMethod(\"Equals\", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string), typeof(string), typeof(StringComparison) }, null) ?? (object)typeof(R3).GetField(nameof(Box), BindingFlags.NonPublic | BindingFlags.Static); }", ""));
            NoErrors(R3Run(ctx, "    public static object Install() => typeof(ModCore.Modules.HashlinkHooks).GetField(\"managers\", BindingFlags.NonPublic | BindingFlags.Instance);", ""));
            HasError(R3Run(ctx, "    public static object Install() => typeof(ModCore.Modules.HashlinkHooks).GetField(\"other\", BindingFlags.NonPublic | BindingFlags.Instance);", ""),
                "deny-list reflect-field: reflection GetField on the install-capable type ModCore.Modules.HashlinkHooks");
        }

        // assemblies and modules enumerated (finding E9b): this assembly and the install-capable ones
        public static void TestRound6ReflectionAssembly(TestContext ctx)
        {
            var e9b = R3Run(ctx, "    public static object Install() { var asm = typeof(HarmonyMethod).Assembly; var ht = asm.GetTypes().First(x => x.Name == \"Harmony\"); return Activator.CreateInstance(ht, \"tc.e9b\"); }", "");
            HasError(e9b, "deny-list reflect-assembly: Assembly.GetTypes on the assembly of HarmonyLib.HarmonyMethod");                 // E9b
            HasError(e9b, "deny-list reflect-install-type: 'typeof(HarmonyMethod)' (its Assembly) is the receiver of GetTypes");
            HasError(e9b, "deny-list reflect-install-string: the string \"Harmony\"");
            HasError(R3Run(ctx, "    public static object Install() => Assembly.GetExecutingAssembly().GetTypes();", ""), "deny-list reflect-assembly: Assembly.GetTypes on this assembly");
            HasError(R3Run(ctx, "    public static object Install() => typeof(R3).Module.ResolveField(0x04000001);", ""), "deny-list reflect-assembly: Module.ResolveField on the module of R3");
            HasError(R3Run(ctx, "    public static object Install() => typeof(Legacy.Target).Assembly.DefinedTypes;", ""), "deny-list reflect-assembly: Assembly.DefinedTypes on the assembly of Legacy.Target");
            // controls: a game (referenced) assembly enumerated (SRC CoopSyncFixes.Routes.cs:48); this assembly asked for a
            // type by name (SRC CoopLobby.cs:19)
            NoErrors(R3Run(ctx, "    public static object Install(string n) => typeof(System.Uri).Assembly.GetTypes().Length + (typeof(R3).Assembly.GetType(n, false)?.Name ?? \"\");", ""));
        }

        // Harmony values fail closed (findings E16, E17; e-dispose-generic, -foreach, -array-covariance, -box)
        public static void TestRound6HarmonyValues(TestContext ctx)
        {
            HasError(R3Run(ctx, "    static void Use<T>(T x) => ((IDisposable)x).Dispose();\n    public static void Install(Harmony h) => Use(h);", ""), "deny-list harmony-dispose: a Harmony as a type argument of R3::Use");   // E16
            HasError(R3Run(ctx, "    public static void Install(Harmony h) { object[] arr = new Harmony[] { h }; ((IDisposable)arr[0]).Dispose(); }", ""), "deny-list harmony-dispose: the type HarmonyLib.Harmony[] is built from Harmony");   // E17
            HasError(R3Run(ctx, "    public static void Install(Harmony h) { foreach (IDisposable d in new[] { h }) d.Dispose(); }", ""), "deny-list harmony-dispose: the type HarmonyLib.Harmony[] is built from Harmony");
            HasError(R3Run(ctx, "    public static void Install(Harmony h) { IDisposable[] ds = new[] { h }; ds[0].Dispose(); }", ""), "deny-list harmony-dispose");
            HasError(R3Run(ctx, "    static object Box<T>(T x) => x;\n    public static void Install(Harmony h) { ((IDisposable)Box(h)).Dispose(); }", ""), "deny-list harmony-dispose: a Harmony as a type argument of R3::Box");
            HasError(R3Run(ctx, "    public static void Install(Harmony h) { lock (h) { } }", ""), "deny-list harmony-dispose: a Harmony used as Lock");
            HasError(R3Run(ctx, "    public static object Install(Harmony h) => $\"{h}\";", ""), "deny-list harmony-dispose: a Harmony used as Interpolation");
            HasError(R3Run(ctx, "    sealed class MyH : Harmony { public MyH() : base(\"x\") { } }", ""), "deny-list harmony-dispose: the type R3/MyH derives from Harmony");
            HasError(R3Run(ctx, "    static readonly System.Collections.Generic.List<Harmony> All = new System.Collections.Generic.List<Harmony>();", ""), "is built from Harmony");
            // control: the SRC uses (a part's Harmony field, ??=, null tests, a helper with a Harmony parameter, Id, HookHub)
            NoErrors(R3Run(ctx, "    static Harmony _h;\n    static void Keep(Harmony x) { }\n    public static string Install() { _h ??= new Harmony(\"c\"); var h = _h; var g = h ?? H; if (g == null || g is null || h != g) return null; Keep(g); _ = h;\n" +
                                "        HookHub.Patch(ModuleId.Diag, g, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: HookHub.Prefix(typeof(R3), nameof(Pre))); return g?.Id + h.Id; }"));
        }

        // an install-capable Type flows only to the allowed uses (finding e-reflect-type-local-box)
        public static void TestRound6InstallTypeFlow(TestContext ctx)
        {
            var box = R3Run(ctx, "    static object Box<T>(T x) => x;\n    public static void Install(Harmony h) { Type t = typeof(Harmony); foreach (var m in t.GetMethods()) if (m.Name.EndsWith(\"Self\") && m.GetParameters().Length == 0) m.Invoke(Box(h), null); }", "");
            HasError(box, "deny-list reflect-install-type: reflection GetMethods on HarmonyLib.Harmony");                               // e-reflect-type-local-box
            HasError(box, "deny-list harmony-dispose: a Harmony as a type argument of R3::Box");
            HasError(R3Run(ctx, "    static void Walk(Type t) { foreach (var m in t.GetMethods()) m.Invoke(null, null); }\n    public static void Install() => Walk(typeof(HookHub));", ""),
                "deny-list reflect-install-type: reflection GetMethods on TwinCells.Platform.HookHub");
            HasError(R3Run(ctx, "    static readonly Type T0 = typeof(Harmony);", ""), "deny-list reflect-install-type: 'typeof(Harmony)' is used as FieldInitializer");
            HasError(R3Run(ctx, "    public static object Install() => (typeof(dc.Hook_Entity), 1);", ""), "deny-list reflect-install-type: 'typeof(dc.Hook_Entity)' is used as Tuple");
            HasError(R3Run(ctx, "    public static object Install() => typeof(Harmony).Assembly.GetTypes();", ""), "deny-list reflect-install-type: 'typeof(Harmony)' (its Assembly) is the receiver of GetTypes");
            // a table of Hook_* types only as a reviewed install-type-table row (SRC CoopTransitionGatePins.Symbolic stays,
            // migration design:150-152); the same table under another name fails
            const string Table = "using System;\npublic static class {0} {{ public static readonly (Type Owner, string Member)[] Symbolic = {{ (typeof(dc.Hook_Entity), \"add_applyAttackResult\"), (typeof(Legacy.Target), \"Bar\") }}; public static int N => Symbolic.Length; }}\n";
            NoErrors(Run(ctx, new[] { new Part("30-TransitionGate", "Pins.cs", string.Format(Table, "CoopTransitionGatePins")) }));
            HasError(Run(ctx, new[] { new Part("30-TransitionGate", "Pins.cs", string.Format(Table, "OtherPins")) }), "deny-list reflect-install-type: 'typeof(dc.Hook_Entity)' is used as Tuple");
            // controls: SRC's uses (a name, a comparison, the pins' Assembly.Location directly and through a helper
            // (OptHost.cs:213 PinFile), GetNestedType of a Hook_* type (ComboFixPatch.cs:154), HookHub.Event)
            NoErrors(R3Run(ctx, "    static string Pin(Assembly a) => a.Location;\n    public static object Install(Type t) { var harmonyAssembly = typeof(Harmony).Assembly;\n" +
                                "        return typeof(Harmony).Name + (t == typeof(Harmony)) + harmonyAssembly.Location + Pin(typeof(Harmony).Assembly) + typeof(dc.Hook_Entity).GetNestedType(\"orig_x\") + HookHub.Event(typeof(dc.Hook_Entity), nameof(dc.Hook_Entity.applyAttackResult)); }", ""));
        }

        // strings naming banned types, String internals and the simple names of install types (findings E11, E9b)
        public static void TestRound6Strings(TestContext ctx)
        {
            HasError(R3Run(ctx, "    public static Type Install() => Type.GetType(\"System.Runtime.CompilerServices.Unsafe\");", ""), "deny-list reflect-install-string: the string \"System.Runtime.CompilerServices.Unsafe\"");   // E11
            HasError(R3Run(ctx, "    public static bool Install(Type x) => x.Name == \"PatchProcessor\";", ""), "deny-list reflect-install-string: the string \"PatchProcessor\"");
            HasError(R3Run(ctx, "    public static Type Install() => Type.GetType(\"ModCore.Modules.HashlinkHooks, ModCore\");", ""), "deny-list reflect-install-string: the string \"ModCore.Modules.HashlinkHooks, ModCore\"");
            // control: a message that mentions Harmony (SRC BossOutroPatch.cs:206)
            NoErrors(R3Run(ctx, "    public static string Install() => \"CoopBossOutroFix requires the pinned HarmonyX build\";", ""));
        }

        // ================================================================ M1 B5a (the first ported parts 01, 02, 14)
        // SRC's `MethodInfo target = null; try { target = <lookup>; harmony.Patch(target, ..); } catch { if (target != null)
        // harmony.Unpatch(target, ..); }` and part 14's `static EventInfo Hook`: a member-type local or static field that is
        // null but for exactly one target or event designator result holds that one value (EvalNullOrOneDesignator,
        // EvalMemberField); every other write fails the build
        const string B5Pre = "prefix: HookHub.Prefix(typeof(R3), nameof(Pre))";
        const string B5Ev = "HookHub.Event(typeof(dc.Hook_Entity), nameof(dc.Hook_Entity.applyAttackResult))";

        static void OnlyTarget(PassResult r, string target, string what)
        {
            NoErrors(r);
            TestContext.True(r.PatchTargets.Count >= 1 && r.PatchTargets.All(l => l.Split('\t')[2] == target), what + ": " + string.Join(" | ", r.PatchTargets));
        }

        public static void TestB5aMemberLocalNullOrOneDesignator(TestContext ctx)
        {
            // positive: SRC CorpseRotationPatch.Install's shape (null, one designator, a null test)
            OnlyTarget(R3Run(ctx, "    public static void Install() { MethodBase target = null; try { target = HookHub.Method(typeof(Legacy.Target), \"Bar\"); HookHub.Patch(ModuleId.Diag, H, target, " + B5Pre + "); }\n" +
                                  "        catch { if (target != null) Console.WriteLine(target.Name); target = null; throw; } }"), "Legacy.Target::Bar()", "the one designator is the extracted target");
            // the MutableUse relaxation: a target designator result cannot change in place, so it may be read
            OnlyTarget(R3Run(ctx, "    public static void Install() { var m = HookHub.Method(typeof(Legacy.Target), \"Bar\"); Console.WriteLine(m.Name); HookHub.Patch(ModuleId.Diag, H, m, " + B5Pre + "); }"),
                       "Legacy.Target::Bar()", "a read target designator local");
            // negatives
            HasError(R3Run(ctx, "    public static void Install() { MethodBase t = null; t = HookHub.Method(typeof(Legacy.Target), \"Bar\"); t = HookHub.Method(typeof(Legacy.Target), \"Baz\"); HookHub.Patch(ModuleId.Diag, H, t, " + B5Pre + "); }"),
                     "local 't' feeds a HookHub argument but is assigned two designator results");
            HasError(R3Run(ctx, "    public static void Install() { MethodBase t = null; t = typeof(Legacy.Target).GetMethod(\"Bar\"); HookHub.Patch(ModuleId.Diag, H, t, " + B5Pre + "); }"),
                     "run-time argument");
            HasError(R3Run(ctx, "    public static void Install() { MethodBase t = null; t ??= HookHub.Method(typeof(Legacy.Target), \"Bar\"); HookHub.Patch(ModuleId.Diag, H, t, " + B5Pre + "); }"),
                     "local 't' feeds a HookHub argument but is written other than by a plain assignment");
            HasError(R3Run(ctx, "    public static void Install() { MethodBase t = null; t = HookHub.Method(typeof(Legacy.Target), \"Bar\"); Touch(ref t); HookHub.Patch(ModuleId.Diag, H, t, " + B5Pre + "); }\n    static void Touch(ref MethodBase m) { }"),
                     "deny-list byref-value: local 't' feeds a HookHub argument");
            HasError(R3Run(ctx, "    public static void Install() { MethodBase t = null; t = null; HookHub.Patch(ModuleId.Diag, H, t, " + B5Pre + "); }"),
                     "local 't' feeds a HookHub argument but is only ever null");
            // a local of another type keeps the rule of one initializer and no other write (TestRuntimeArgumentRejected)
            HasError(R3Run(ctx, "    public static void Install() { string n = null; n = \"Bar\"; HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), n), " + B5Pre + "); }"),
                     "local 'n' feeds a HookHub argument but is assigned again");
            // a patch designator result (a HarmonyMethod: priority, before, after are fields) is still checked for its uses
            HasError(R3Run(ctx, "    public static void Install() { var pre = HookHub.Prefix(typeof(R3), nameof(Pre)); Console.WriteLine(pre); HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: pre); }"),
                     "local 'pre' holds a HookHub designator result that is used other than as a direct HookHub argument");
        }

        public static void TestB5aMemberFieldNullOrOneDesignator(TestContext ctx)
        {
            // positive: SRC CoopReviveFix's `static EventInfo Hook` (set in Install, cleared in Uninstall)
            const string Install = "    public static void Install() { Hook = " + B5Ev + "; HookHub.AddEvent(ModuleId.Diag, Hook, new Action<int>(x => Pre()), HookHub.Method(typeof(R3), nameof(Pre))); }\n";
            var ok = R3Run(ctx, "    static EventInfo Hook;\n" + Install + "    public static void Uninstall() { Hook = null; }");
            NoErrors(ok);
            TestContext.True(ok.PatchTargets.Any(l => l.Contains("applyAttackResult", StringComparison.Ordinal)), "the event row: " + string.Join(" | ", ok.PatchTargets));
            // a static MethodBase field with one designator
            OnlyTarget(R3Run(ctx, "    static MethodBase Tgt;\n    public static void Install() { Tgt = HookHub.Method(typeof(Legacy.Target), \"Bar\"); HookHub.Patch(ModuleId.Diag, H, Tgt, " + B5Pre + "); }\n    public static void Off() { Tgt = null; }"),
                       "Legacy.Target::Bar()", "a static target field");
            // negatives
            HasError(R3Run(ctx, "    static MethodBase Tgt;\n    public static void Install() { Tgt = HookHub.Method(typeof(Legacy.Target), \"Bar\"); HookHub.Patch(ModuleId.Diag, H, Tgt, " + B5Pre + "); }\n    public static void Other() { Tgt = HookHub.Method(typeof(Legacy.Target), \"Baz\"); }"),
                     "field Tgt feeds a HookHub argument but is assigned two designator results");
            HasError(R3Run(ctx, "    static MethodBase Tgt;\n    public static void Install() { Tgt = HookHub.Method(typeof(Legacy.Target), \"Bar\"); Touch(ref Tgt); HookHub.Patch(ModuleId.Diag, H, Tgt, " + B5Pre + "); }\n    static void Touch(ref MethodBase m) { }"),
                     "field Tgt feeds a HookHub argument but is written other than by a plain assignment, or used by reference");
            HasError(R3Run(ctx, "    static MethodBase Tgt;\n    public static void Install() { Tgt ??= HookHub.Method(typeof(Legacy.Target), \"Bar\"); HookHub.Patch(ModuleId.Diag, H, Tgt, " + B5Pre + "); }"),
                     "field Tgt feeds a HookHub argument but is written other than by a plain assignment, or used by reference");
            HasError(R3Run(ctx, "    static MethodBase Tgt;\n    static readonly string Name = \"Tgt\";\n    public static void Install() { Tgt = HookHub.Method(typeof(Legacy.Target), \"Bar\"); HookHub.Patch(ModuleId.Diag, H, Tgt, " + B5Pre + "); }"),
                     "the string \"Tgt\" names field Tgt that feeds a HookHub argument");
            HasError(R3Run(ctx, "    static MethodBase Tgt;\n    public static void Install() { Tgt = null; HookHub.Patch(ModuleId.Diag, H, Tgt, " + B5Pre + "); }"),
                     "field Tgt feeds a HookHub argument but is only ever null");
            // a static field of another type keeps the run-time argument rule (TestRuntimeArgumentRejected: field T)
            HasError(R3Run(ctx, "    static string N = \"Bar\";\n    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), N), " + B5Pre + "); }"),
                     "run-time argument: field N");
        }

        // ================================================================ M1 B5b (parts 03 CoopDiag and 05 DownedAnchor)
        // gap G-B5-1 (round-8 finding R8-2): `typeof(T).MakeByRefType()` (inline, or through a local with one initializer, SRC
        // DownedAnchorPatch.cs:83-86) is the by-reference argument type T&; a by-reference parameter matches only it and a
        // by-value parameter only a by-value type (HookHub.TypesMatch compares ParameterType)
        const string B5bTarget = "    public class Loc { public void M(int a, out double x, out double y) { x = y = 0; } public void M(int a, double x, double y) { } public bool R(string s, ref string t) => false; }\n";

        public static void TestB5bByRefArgumentTypes(TestContext ctx)
        {
            OnlyTarget(R3Run(ctx, B5bTarget + "    public static void Install() { var byRef = typeof(double).MakeByRefType(); HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Loc), \"M\", typeof(int), byRef, byRef), " + B5Pre + "); }"),
                       "R3/Loc::M(System.Int32,System.Double&,System.Double&)", "a by-reference local (v8-t2c)");
            OnlyTarget(R3Run(ctx, B5bTarget + "    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Loc), \"R\", typeof(string), typeof(string).MakeByRefType()), " + B5Pre + "); }"),
                       "R3/Loc::R(System.String,System.String&)", "an inline MakeByRefType (v8-t6x)");
            OnlyTarget(R3Run(ctx, B5bTarget + "    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Loc), \"M\", typeof(int), typeof(double), typeof(double)), " + B5Pre + "); }"),
                       "R3/Loc::M(System.Int32,System.Double,System.Double)", "the by-value overload stays the by-value one");
            // negatives: a by-value type for a by-reference parameter (and the other way round) names no method
            HasError(R3Run(ctx, B5bTarget + "    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Loc), \"R\", typeof(string), typeof(string)), " + B5Pre + "); }"),
                     "target R3/Loc::R(System.String,System.String) not found");
            HasError(R3Run(ctx, B5bTarget + "    public static void Install() { var b = typeof(double).MakeByRefType(); HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Loc), \"M\", typeof(int), b, typeof(double)), " + B5Pre + "); }"),
                     "target R3/Loc::M(System.Int32,System.Double&,System.Double) not found");
            // MakeByRefType of a computed type, a by-reference declaring type, a local written twice
            HasError(R3Run(ctx, B5bTarget + "    public static void Install() { Type t = typeof(double); HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Loc), \"R\", typeof(string), t.GetType().MakeByRefType()), " + B5Pre + "); }"),
                     "run-time argument (Invocation 't.GetType()')");
            HasError(R3Run(ctx, B5bTarget + "    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Loc), \"R\", typeof(string), typeof(string).MakeByRefType().MakeByRefType()), " + B5Pre + "); }"),
                     "only typeof(T).MakeByRefType() names a by-reference argument type");
            HasError(R3Run(ctx, B5bTarget + "    public static void Install() { HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Loc).MakeByRefType(), \"R\"), " + B5Pre + "); }"),
                     "a by-reference type declares no member");
            HasError(R3Run(ctx, B5bTarget + "    public static void Install() { var b = typeof(double).MakeByRefType(); b = typeof(int).MakeByRefType(); HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Loc), \"M\", typeof(int), b, b), " + B5Pre + "); }"),
                     "local 'b' feeds a HookHub argument but is assigned again");
        }

        // a helper parameter of a member type (CoopDiagHooks.Patch's typed target, read by Harmony.GetPatchInfo(original), SRC
        // CoopDiagHooks.cs:115) cannot change in place: it may be read; a write or a by-reference use still fails
        public static void TestB5bMemberTypeHelperParameter(TestContext ctx)
        {
            const string Sites = "    public static void Install() { Patch(H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), nameof(Pre)); Patch(H, HookHub.Method(typeof(Legacy.Target), \"Baz\"), nameof(Pre)); }\n";
            var ok = R3Run(ctx, Sites + "    private static void Patch(Harmony h, MethodBase original, string pre) { HookHub.Patch(ModuleId.Diag, h, original, prefix: pre == null ? null : HookHub.Prefix(typeof(R3), pre)); var info = Harmony.GetPatchInfo(original); Console.WriteLine(info == null); }");
            NoErrors(ok);
            TestContext.True(ok.PatchTargets.Count == 2 && ok.PatchTargets.Any(l => l.Contains("Legacy.Target::Bar()")) && ok.PatchTargets.Any(l => l.Contains("Legacy.Target::Baz()")), "both sites: " + string.Join(" | ", ok.PatchTargets));
            HasError(R3Run(ctx, Sites + "    private static void Patch(Harmony h, MethodBase original, string pre) { original = HookHub.Method(typeof(Legacy.Target), \"Qux\"); HookHub.Patch(ModuleId.Diag, h, original, prefix: pre == null ? null : HookHub.Prefix(typeof(R3), pre)); }"),
                     "assigns its parameter 'original'");
            HasError(R3Run(ctx, Sites + "    private static void Patch(Harmony h, MethodBase original, string pre) { Touch(ref original); HookHub.Patch(ModuleId.Diag, h, original, prefix: pre == null ? null : HookHub.Prefix(typeof(R3), pre)); }\n    static void Touch(ref MethodBase m) { }"),
                     "deny-list byref-value: helper R3::Patch passes or aliases its parameter 'original' by reference");
            // a HarmonyMethod parameter keeps the direct-argument rule
            HasError(R3Run(ctx, "    public static void Install() { Patch(H, HookHub.Prefix(typeof(R3), nameof(Pre))); }\n    private static void Patch(Harmony h, HarmonyMethod pre) { Console.WriteLine(pre); HookHub.Patch(ModuleId.Diag, h, HookHub.Method(typeof(Legacy.Target), \"Bar\"), prefix: pre); }"),
                     "parameter 'pre' holds a mutable value that the helper uses other than as a HookHub argument");
        }

        // ================================================================ M1 B6a (parts 04, 06, 08, 09)
        // D-M1-08's direct file pin form names its DCCM file, `EnvironmentPins.FileMatches("0Harmony.dll")` (SRC
        // ChainCache.cs:133, the first FileMatches conversion); "0Harmony.dll" contains the install string 0Harmony
        // (deny-list row reflect-install-string), so the pass accepts exactly a reviewed filematches-file row as the one
        // direct constant argument of TwinCells.Startup.EnvironmentPins.FileMatches, and nothing else
        const string B6aInstall = "HookHub.Patch(ModuleId.Diag, H, HookHub.Method(typeof(Legacy.Target), \"Bar\"), " + B5Pre + ");";

        public static void TestB6aFileMatchesFileName(TestContext ctx)
        {
            foreach (var file in new[] { "0Harmony.dll", "HashlinkSharp.dll", "ModCore.Common.dll" })
                NoErrors(R3Run(ctx, "    public static void Install() { if (string.IsNullOrEmpty(typeof(Harmony).Assembly.Location) || !TwinCells.Startup.EnvironmentPins.FileMatches(\"" + file + "\")) throw new InvalidOperationException(\"pinned\"); " + B6aInstall + " }"));
            // the same string in a local, a field, another method of EnvironmentPins, a same-named decoy type, a named argument
            HasError(R3Run(ctx, "    public static void Install() { var f = \"0Harmony.dll\"; if (!TwinCells.Startup.EnvironmentPins.FileMatches(f)) throw new InvalidOperationException(\"pinned\"); " + B6aInstall + " }"),
                     "deny-list reflect-install-string: the string \"0Harmony.dll\"");
            HasError(R3Run(ctx, "    static readonly string F = \"0Harmony.dll\";\n    public static void Install() { if (!TwinCells.Startup.EnvironmentPins.FileMatches(F)) throw new InvalidOperationException(\"pinned\"); " + B6aInstall + " }"),
                     "deny-list reflect-install-string: the string \"0Harmony.dll\"");
            HasError(R3Run(ctx, "    public static void Install() { if (!TwinCells.Startup.EnvironmentPins.Other(\"0Harmony.dll\")) throw new InvalidOperationException(\"pinned\"); " + B6aInstall + " }"),
                     "deny-list reflect-install-string: the string \"0Harmony.dll\"");
            HasError(R3Run(ctx, "    public static void Install() { if (!Decoy.EnvironmentPins.FileMatches(\"0Harmony.dll\")) throw new InvalidOperationException(\"pinned\"); " + B6aInstall + " }"),
                     "deny-list reflect-install-string: the string \"0Harmony.dll\"");
            HasError(R3Run(ctx, "    public static void Install() { if (!TwinCells.Startup.EnvironmentPins.FileMatches(fileName: \"0Harmony.dll\")) throw new InvalidOperationException(\"pinned\"); " + B6aInstall + " }"),
                     "deny-list reflect-install-string: the string \"0Harmony.dll\"");
            // a name that is no filematches-file row (not exactly the file name), and an install type name
            HasError(R3Run(ctx, "    public static void Install() { if (!TwinCells.Startup.EnvironmentPins.FileMatches(\"0Harmony\")) throw new InvalidOperationException(\"pinned\"); " + B6aInstall + " }"),
                     "deny-list reflect-install-string: the string \"0Harmony\"");
            HasError(R3Run(ctx, "    public static void Install() { if (!TwinCells.Startup.EnvironmentPins.FileMatches(\"HarmonyLib.Harmony, 0Harmony\")) throw new InvalidOperationException(\"pinned\"); " + B6aInstall + " }"),
                     "deny-list reflect-install-string: the string \"HarmonyLib.Harmony, 0Harmony\"");
            // the reviewed rows are the three files of EnvironmentPins.PinnedFiles
            var rows = File.ReadAllLines(Path.Combine(ctx.Need("RepoRoot"), "build", "partspass-rules.tsv")).Where(l => l.StartsWith("filematches-file\t", StringComparison.Ordinal)).Select(l => l.Split('\t')[1]).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            TestContext.True(rows.SequenceEqual(new[] { "0Harmony.dll", "HashlinkSharp.dll", "ModCore.Common.dll" }), "filematches-file rows: " + string.Join(", ", rows));
        }
    }
}
