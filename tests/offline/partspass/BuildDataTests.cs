// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// M1 B3c: unit tests of the two DLL-side build-data tools on small assemblies compiled here (Roslyn of the pinned pwsh 7):
//   * build/gates/ProxyRefs.cs ExtractOwned: the owner column of build/gameproxy-members.txt (migration design 1.7) - a member
//     only parts reference is owned by those modules (folder order), anything a core type, a compiler-made type of a core
//     type or an assembly attribute references is core;
//   * build/gates/GPatch.cs: gate G-PATCH's DLL half - every check named in its header can fail (a planted defect per check
//     on a stand-in TwinCells.dll, a stand-in GameProxy.dll and a stand-in ModCore.dll), and the unplanted input passes.
// tests/offline/Run-OfflineTests.ps1 compiles this file into the parts-pass suite with ProxyRefs.cs and GPatch.cs. The
// stand-ins are written below the runner's TempDir (skipped without it).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TwinCells.Gates;

namespace TwinCells.Tests.Offline
{
    public static class BuildDataTests
    {
        static MetadataReference[] RefPack(TestContext ctx) =>
            Directory.GetFiles(ctx.Need("RefPackDir"), "*.dll").Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToArray();

        static byte[] Compile(TestContext ctx, string name, string source, IEnumerable<MetadataReference>? extra = null, IEnumerable<ResourceDescription>? resources = null)
        {
            var comp = CSharpCompilation.Create(name, new[] { CSharpSyntaxTree.ParseText(source) }, RefPack(ctx).Concat(extra ?? Array.Empty<MetadataReference>()),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Disable, optimizationLevel: OptimizationLevel.Release));
            using var pe = new MemoryStream();
            var r = comp.Emit(pe, manifestResources: resources);
            if (!r.Success)
                throw new InvalidOperationException(name + ": " + string.Join(" | ", r.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(5)));
            return pe.ToArray();
        }

        const string Game = @"
namespace dc
{
    public class A { public int F; public void M1() { } public void M2() { } public void M3() { } public static void M4() { } }
    public class B { public static void M5() { } }
    public class C { }
    public class Mark : System.Attribute { }
}
namespace Game
{
    public class T
    {
        public T() { }
        private T(int x) { }
        public void Foo(int x) { }
        private void Foo(string s) { }
        public void Bar() { }
        public void Reset() { }
        public void Reset(int x) { }
        public static event System.Action Ping;
        static void Touch() { Ping?.Invoke(); }
        public class Inner { }
    }
}";

        // ------------------------------------------------------------ ProxyRefs.ExtractOwned
        public static void TestGameProxyMemberOwners(TestContext ctx)
        {
            var gp = Compile(ctx, "GameProxy", Game);
            var gpRef = MetadataReference.CreateFromImage(gp);
            const string User = @"
[assembly: dc.Mark]
namespace Legacy { public static class L { public static void Use(dc.A a) { a.M1(); } } }
namespace Shrine { public static class P { public static void Use(dc.A a) { a.M2(); var f = a.F; System.Action x = () => a.M3(); x(); dc.B.M5(); var l = new System.Collections.Generic.List<dc.C>(); l.Clear(); } } }
namespace ShrineDeath { public static class Q { public static void Use(dc.A a) { a.M2(); } } }
namespace Src { public static class S { public static void Use() { dc.A.M4(); } } }";
            var image = Compile(ctx, "TwinCells", User, new[] { gpRef });
            var origins = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Legacy.L"] = "legacy",
                ["Shrine.P"] = "parts/17-Shrine",
                ["ShrineDeath.Q"] = "parts/16-ShrineDeath",
                ["Src.S"] = "src",
            };
            var lines = ProxyRefs.ExtractOwned(image, "GameProxy", origins);
            string Owner(string prefix)
            {
                var l = lines.Where(x => x.StartsWith(prefix, StringComparison.Ordinal)).ToList();
                TestContext.Equal(1, l.Count, "one line for " + prefix + ": " + string.Join(" | ", lines));
                return l[0].Substring(l[0].LastIndexOf('\t') + 1);
            }

            TestContext.Equal("core", Owner("T dc.A\t"), "a type a core type uses is core");
            TestContext.Equal("core", Owner("M dc.A::M1("), "a member only legacy uses is core");
            TestContext.Equal("ShrineDeath,Shrine", Owner("M dc.A::M2("), "a member two parts use: both modules, folder order");
            TestContext.Equal("Shrine", Owner("M dc.A::M3("), "a member a part's compiler-made closure uses: that part");
            TestContext.Equal("Shrine", Owner("F dc.A::F:"), "a field only a part reads");
            TestContext.Equal("core", Owner("M dc.A::M4("), "a member only src/ uses is core");
            TestContext.Equal("core", Owner("M dc.Mark::.ctor("), "an assembly attribute is core");
            TestContext.Equal("Shrine", Owner("T dc.B\t"), "a type a part names only as a member's parent (MemberRef closure)");
            TestContext.Equal("Shrine", Owner("T dc.C\t"), "a type a part names only inside a generic instantiation (TypeSpec closure)");
            TestContext.SameItems(ProxyRefs.Extract(image, "GameProxy"), lines.Select(l => l.Substring(0, l.LastIndexOf('\t'))), "the same member lines as Extract");
            TestContext.True(ProxyRefs.ModuleOfOrigin("parts/17-Shrine") == "Shrine" && ProxyRefs.ModuleOfOrigin("legacy") == null && ProxyRefs.ModuleOfOrigin("parts/17-Shrine+src") == null, "ModuleOfOrigin");
            // a part type without its origin row (nothing maps it): core, fail closed
            var none = ProxyRefs.ExtractOwned(image, "GameProxy", new Dictionary<string, string>(StringComparer.Ordinal));
            TestContext.True(none.All(l => l.EndsWith("\tcore", StringComparison.Ordinal)), "no origins: every line core");
        }

        // ------------------------------------------------------------ GPatch
        static readonly string[] Folders = Enumerable.Range(1, 30).Select(n => n.ToString("00") + "-M" + n).ToArray();

        static string Platform(bool transpilerResources)
        {
            var en = string.Join(", ", Enumerable.Range(1, 30).Select(n => "M" + n + " = " + n));
            return @"
namespace TwinCells.Platform
{
    public enum ModuleId { " + en + @" }
    public static class HookHub
    {
        public static System.Reflection.MethodBase Method(System.Type t, string n, params System.Type[] a) => null;
        public static System.Reflection.MethodBase Ctor(System.Type t, params System.Type[] a) => null;
        public static void Matched(int sites) { }
        public static void Matched(int slot, int sites) { }
    }
    public static class PatchCounters { public static void Hit(int slot) { } public static void Hit(int slot, int sub) { } }
}
namespace HarmonyLib { public class Harmony { public void Patch(System.Reflection.MethodBase m) { } } }
namespace PartA
{
    public static class P
    {
        static string Name = ""Foo"";
        public static void Install() { var m = TwinCells.Platform.HookHub.Method(typeof(Game.T), ""Bar""); }
        static void Pre() { TwinCells.Platform.PatchCounters.Hit(1); }
        static void Post(int __tcCounterSub = 0) { TwinCells.Platform.PatchCounters.Hit(2, __tcCounterSub); }
        static void __tcCounter_Post_1() => Post(1);
        static void __tcCounter_Post_2() => Post(2);
        static void Plain() { }
        // M1 B3 fixes round 2: transpilers (no counter of their own) and their counted helpers (slots 3 and 4)
        static System.Collections.Generic.IEnumerable<int> TrA(System.Collections.Generic.IEnumerable<int> c) => c;
        static System.Collections.Generic.IEnumerable<int> TrB(System.Collections.Generic.IEnumerable<int> c) => c;
        static System.Collections.Generic.IEnumerable<int> TrC(System.Collections.Generic.IEnumerable<int> c) => c;
        static System.Collections.Generic.IEnumerable<int> TrD(System.Collections.Generic.IEnumerable<int> c) => c;
        static void HelpOne() { TwinCells.Platform.PatchCounters.Hit(3); }
        static void HelpTwo() { TwinCells.Platform.PatchCounters.Hit(4); }
        // planted defects, used only by the cases that ask for them
        public static void NameOnly() { TwinCells.Platform.HookHub.Method(typeof(Game.T), ""Foo""); }
        public static void CtorOnly() { TwinCells.Platform.HookHub.Ctor(typeof(Game.T)); }
        public static void Direct() { new HarmonyLib.Harmony().Patch(null); }
        public static void Unslotted() { TwinCells.Platform.HookHub.Matched(3); }
        public static void FromField() { TwinCells.Platform.HookHub.Method(typeof(Game.T), Name); }
        // M1 B9a: a counted method whose parameter a lambda captures: the compiler's closure prologue comes first, the counter
        // after it (accepted); a counter after other code (refused)
        static int CapPre(int x) { TwinCells.Platform.PatchCounters.Hit(1); System.Func<int> f = () => x; System.Func<int> g = () => x + 1; return f() + g(); }
        static int CapPreStack(int x) { TwinCells.Platform.PatchCounters.Hit(1); System.Func<int> f = () => x; return f(); }
        static int CapLate(int x) { System.Func<int> f = () => x; int y = f(); TwinCells.Platform.PatchCounters.Hit(1); return y; }
        // M1 B12a (gap G10-B12-7): a local function's display class is a struct in a local; its prologue (ldloca; ldarg; stfld per
        // captured parameter) comes before the counter (accepted, one and two parameters); a counter after other code (refused)
        static int StructPre(int x) { TwinCells.Platform.PatchCounters.Hit(1); int L() => x; return L(); }
        static int StructPre2(int x, int y) { TwinCells.Platform.PatchCounters.Hit(1); int L() => x + y; return L(); }
        static int StructLate(int x) { int L() => x; int y = L(); TwinCells.Platform.PatchCounters.Hit(1); return y; }
    }
}
namespace PartB
{
    // M1 B11b (gap G6-B7-2): by-name lookups of the stand-in ModCore's Manager members (callback, a field; Invoke, a method)
    public static class L
    {
        static System.Type T;
        static System.Reflection.FieldInfo F(System.Type t, string n) => t.GetField(n, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        static System.Reflection.MethodInfo M(System.Type t, string n, params System.Type[] a) => t.GetMethod(n, a);
        public static object Read() => T.GetField(""callback"");
        public static object Via() => F(T, ""callback"");
        public static object ViaEmpty() => M(T, ""callback"");
        public static bool Named(System.Reflection.MemberInfo m) => m.Name == ""callback"";
        public static object OnGame() => typeof(Game.T).GetField(""callback"");
        public static object Delegates() => T.GetMethod(""Invoke"");
        public static object Other() => T.GetField(""nothingInModCore"");
    }
}";
        }

        sealed class World
        {
            public string Dir = "", RefDir = "", Dll = "";
            public string[] Tr = Array.Empty<string>(), Pm = Array.Empty<string>();
            public GPatchInput Input()
            {
                return new GPatchInput
                {
                    Dll = Dll,
                    RefDir = RefDir,
                    TypeOrigin = new[] { "# type\torigin", "PartA.P\tparts/01-M1", "TwinCells.Platform.HookHub\tsrc", "TwinCells.Platform.ModuleId\tsrc", "TwinCells.Platform.PatchCounters\tsrc", "HarmonyLib.Harmony\tsrc" },
                    PatchTargets = new[] { "01-M1\tprefix\tGame.T::Foo(System.Int32)\tPartA.P::Pre\tid\t-\t-\t-\tPartA.P::Install", "01-M1\tpostfix\tGame.T::Bar()\tPartA.P::Post\tid\t-\t-\t-\tPartA.P::Install", "01-M1\tpostfix\tGame.T::Reset()\tPartA.P::Post\tid\t-\t-\t-\tPartA.P::Install" },
                    PatchMethods = Pm,
                    Transpilers = Tr,
                    Subfeatures = new[] { "01-M1\tparts\tPartA.P::Pre\tfoo", "01-M1\tparts\tPartA.P::Post\tbar" },
                    NotInstalled = new[] { "01-M1\tGame.T::Bar()\tenv:TC_X=1" },
                    LegacyPins = Array.Empty<string>(),
                    DccmTargets = new[] { "target\t09-M9\tdccm:ModCore.Hooks.Manager::HookEntry(System.Object[])\tnote" },
                };
            }
        }

        static readonly string[] BaseTranspilers = { "# t", "1\t02-M2\tX::Y\tGame.T::Bar()\t1\treported\t-\tnote" };
        static readonly string[] BasePatchMethods = { "1\t-\t01-M1\tprefix\tPartA.P::Pre\tGame.T::Foo(System.Int32)", "2\t0\t01-M1\tdirect\tPartA.P::Post\t-", "2\t1\t01-M1\tpostfix\tPartA.P::Post\tGame.T::Bar()", "2\t2\t01-M1\tpostfix\tPartA.P::Post\tGame.T::Reset()" };

        /// <summary>The stand-in world; M1 B3 fixes round 2: with the given build/transpilers.tsv and patch-methods.tsv rows
        /// (the DLL embeds exactly those, as build.ps1 does), by default the base rows.</summary>
        static World Make(TestContext ctx, string dir, string[]? transpilers = null, string[]? patchMethods = null)
        {
            var w = new World { Dir = dir, RefDir = Path.Combine(dir, "refs"), Tr = transpilers ?? BaseTranspilers, Pm = patchMethods ?? BasePatchMethods };
            Directory.CreateDirectory(w.RefDir);
            var gp = Compile(ctx, "GameProxy", Game);
            File.WriteAllBytes(Path.Combine(w.RefDir, "GameProxy.dll"), gp);
            File.WriteAllBytes(Path.Combine(w.RefDir, "ModCore.dll"), Compile(ctx, "ModCore", "namespace ModCore.Hooks { internal class Manager { private object HookEntry(object[] args) => null; internal int callback; internal void Invoke() { } } }"));
            File.WriteAllText(Path.Combine(w.RefDir, "native.dll"), "not a PE file");
            var tBytes = System.Text.Encoding.UTF8.GetBytes(string.Join("\n", w.Tr) + "\n");
            var pBytes = System.Text.Encoding.UTF8.GetBytes("# p\n" + string.Join("\n", w.Pm) + "\n");
            var res = new[]
            {
                new ResourceDescription("TwinCells.Transpilers.tsv", () => new MemoryStream(tBytes), true),
                new ResourceDescription("TwinCells.PatchMethods.tsv", () => new MemoryStream(pBytes), true),
            };
            w.Dll = Path.Combine(dir, "TwinCells.dll");
            File.WriteAllBytes(w.Dll, Compile(ctx, "TwinCells", Platform(true), new[] { MetadataReference.CreateFromImage(gp) }, res));
            return w;
        }

        static void Expect(GPatchInput input, string kind, string fragment, string why)
        {
            var r = GPatch.Run(input);
            TestContext.True(!r.Pass && r.Violations.Any(v => v.StartsWith(kind + "\t", StringComparison.Ordinal) && v.Contains(fragment)),
                why + ": expected a '" + kind + "' violation with '" + fragment + "', got [" + string.Join(" || ", r.Violations) + "]");
        }

        public static void TestGPatchDllHalf(TestContext ctx)
        {
            var temp = ctx.Need("TempDir");
            var w = Make(ctx, Path.Combine(temp, "gpatch-" + Guid.NewGuid().ToString("N")));
            // the planted defects of the stand-in live in methods no install names: only the DLL-wide scans see them, so the
            // clean input drops PartA.P from the part origins for those scans (origin src) and adds it back per case
            var clean = w.Input();
            clean.TypeOrigin = clean.TypeOrigin.Select(l => l.StartsWith("PartA.P\t", StringComparison.Ordinal) ? "PartA.P\tsrc" : l).Concat(new[] { "PartA.Built\tparts/01-M1" }).ToArray();
            var ok = GPatch.Run(clean);
            TestContext.True(ok.Pass, "the unplanted input passes: " + string.Join(" || ", ok.Violations));
            TestContext.True(ok.Targets == 3 && ok.Typed == 3 && ok.Slots == 2 && ok.SubSlots == 3 && ok.PatchMethods == 2 && ok.Transpilers == 1 && ok.Reported == 1 && ok.Dccm == 1 && ok.NotBuilt == 29, ok.Verdict);
            TestContext.True(ok.Verdict.StartsWith("G-PATCH (build): targets=3 typed=3 dccm=1 worker=0 patchMethods=2 slots=2 subSlots=3 transpilers=1 reported=1 selfAsserted=0 nonConstant=0 direct=0 legacyPins=0 changed=0 notBuilt=29", StringComparison.Ordinal) && ok.Verdict.EndsWith(" PASS", StringComparison.Ordinal), ok.Verdict);

            GPatchInput With(Action<GPatchInput> edit) { var i = w.Input(); i.TypeOrigin = clean.TypeOrigin; edit(i); return i; }
            // target: name-only "(*)" with a private overload, an exact key that does not exist, the parameterless "()"
            Expect(With(i => i.PatchTargets = i.PatchTargets.Concat(new[] { "01-M1\tprefix\tGame.T::Foo(*)\tPartA.P::Pre\tid\t-\t-\t-\tPartA.P::Install" }).ToArray()), "target", "Game.T::Foo(*)", "a name-only target with a private overload (any access)");
            Expect(With(i => i.PatchTargets = i.PatchTargets.Concat(new[] { "01-M1\tprefix\tGame.T::Foo()\tPartA.P::Pre\tid\t-\t-\t-\tPartA.P::Install" }).ToArray()), "target", "Game.T::Foo()", "no parameterless Foo");
            Expect(With(i => i.PatchTargets = i.PatchTargets.Concat(new[] { "01-M1\tprefix\tGame.T::Reset(*)\tPartA.P::Pre\tid\t-\t-\t-\tPartA.P::Install" }).ToArray()), "target", "Game.T::Reset(*)", "an overloaded name without types");
            Expect(With(i => i.PatchTargets = i.PatchTargets.Concat(new[] { "01-M1\tnative\tevent:Game.T::Pong\tPartA.P::Pre\tid\t-\t-\t-\tPartA.P::Install" }).ToArray()), "target", "event:Game.T::Pong", "a missing event");
            var withEvent = GPatch.Run(With(i => i.PatchTargets = i.PatchTargets.Concat(new[] { "01-M1\tnative\tevent:Game.T::Ping\tPartA.P::Pre\tid\t-\t-\t-\tPartA.P::Install" }).ToArray()));
            TestContext.True(!withEvent.Violations.Any(v => v.StartsWith("target\t", StringComparison.Ordinal)), "a declared event resolves: " + string.Join(" || ", withEvent.Violations));
            Expect(With(i => i.PatchTargets = i.PatchTargets.Concat(new[] { "01-M1\tprefix\tGame.T::<Nothing>b__*\tPartA.P::Pre\tid\t-\t-\t-\tPartA.P::Install" }).ToArray()), "target", "<Nothing>b__*", "a Nested prefix with no method");
            // dccm: an install target without its row; a row that does not resolve; a stale row of a built part
            Expect(With(i => i.PatchTargets = i.PatchTargets.Concat(new[] { "01-M1\tprefix\tdccm:ModCore.Hooks.Manager::HookEntry(System.Object[])\tPartA.P::Pre\tid\t-\t-\t-\tPartA.P::Install" }).ToArray()), "dccm", "has no target row", "a dccm install without its row");
            Expect(With(i => i.DccmTargets = new[] { "target\t09-M9\tdccm:ModCore.Hooks.Manager::HookEntry(System.String)" }), "dccm", "not to exactly one", "a dccm row that does not resolve");
            Expect(With(i => i.DccmTargets = new[] { "target\t01-M1\tdccm:ModCore.Hooks.Manager::HookEntry(System.Object[])" }), "dccm", "stale row", "a dccm row of a built part with no install");
            Expect(With(i => i.DccmTargets = new[] { "bind\t09-M9\tModCore.Hooks.Manager::nothing" }), "dccm", "ModCore.Hooks.Manager::nothing", "a bind row that names nothing");
            TestContext.True(GPatch.Run(With(i => i.DccmTargets = i.DccmTargets.Concat(new[] { "bind\t09-M9\tModCore.Hooks.Manager::callback" }).ToArray())).Pass, "a bind row that names one member");
            // the DLL scans of part types (PartA.P made a part again)
            GPatchInput Part(Action<GPatchInput>? edit = null) => With(i => { i.TypeOrigin = w.Input().TypeOrigin; edit?.Invoke(i); });
            Expect(Part(), "name-only", "HookHub.Method(typeof(Game.T), \"Foo\")", "a name-only HookHub.Method site whose name has a private overload");
            Expect(Part(), "name-only", "HookHub.Ctor(typeof(Game.T))", "a name-only HookHub.Ctor site: Game.T has a public and a private constructor");
            Expect(Part(), "direct", "HarmonyLib.Harmony::Patch", "a direct Harmony.Patch in a part type");
            Expect(Part(), "report", "HookHub.Matched(int) without a slot", "a slot-less report");
            Expect(Part(), "non-constant", "loaded from a field", "a designator argument from a field");
            // counters: a counted method without rows, a slot whose IL has no counter, slot gaps, stale rows
            Expect(With(i => i.PatchTargets = i.PatchTargets.Concat(new[] { "01-M1\tprefix\tGame.T::Bar()\tPartA.P::Plain\tid\t-\t-\t-\tPartA.P::Install" }).ToArray()), "counter", "PartA.P::Plain", "a counted method without patch-methods rows");
            Expect(With(i => i.PatchMethods = new[] { "1\t-\t01-M1\tprefix\tPartA.P::Plain\tGame.T::Foo(System.Int32)" }), "counter", "does not start with PatchCounters.Hit(1", "a slot without its counter in the IL");
            // M1 B9a (the closure-prologue false reject): the counter right after the compiler's closure prologue is the counter at entry
            foreach (var cap in new[] { "CapPre", "CapPreStack" })
            {
                var capOk = GPatch.Run(With(i => i.PatchMethods = new[] { "1\t-\t01-M1\tprefix\tPartA.P::" + cap + "\tGame.T::Foo(System.Int32)" }));
                TestContext.True(!capOk.Violations.Any(v => v.StartsWith("counter\t", StringComparison.Ordinal) && v.Contains("PartA.P::" + cap + "\tslot")),
                                 "a counter after the closure prologue (" + cap + ") is at entry: " + string.Join(" || ", capOk.Violations));
            }
            Expect(With(i => i.PatchMethods = new[] { "1\t-\t01-M1\tprefix\tPartA.P::CapLate\tGame.T::Foo(System.Int32)" }), "counter", "does not start with PatchCounters.Hit(1", "a counter after the closure prologue and other code");
            // M1 B12a (gap G10-B12-7): the struct closure prologue of a local function (B10a's rule), compiled by the C# compiler
            foreach (var st in new[] { "StructPre", "StructPre2" })
            {
                var stOk = GPatch.Run(With(i => i.PatchMethods = new[] { "1\t-\t01-M1\tprefix\tPartA.P::" + st + "\tGame.T::Foo(System.Int32)" }));
                TestContext.True(!stOk.Violations.Any(v => v.StartsWith("counter\t", StringComparison.Ordinal) && v.Contains("PartA.P::" + st + "\tslot")),
                                 "a counter after the struct closure prologue (" + st + ") is at entry: " + string.Join(" || ", stOk.Violations));
            }
            Expect(With(i => i.PatchMethods = new[] { "1\t-\t01-M1\tprefix\tPartA.P::StructLate\tGame.T::Foo(System.Int32)" }), "counter", "does not start with PatchCounters.Hit(1", "a counter after the struct closure prologue and other code");
            // M1 B12a (B12-pre review): every "no patch" row of docs/rewrite-targets.tsv names one member; the file is required at the M1 exit
            Expect(With(i => i.RewriteTargets = new[] { "# r", "M2a-x\tM2a\tGame.T::Nope()\t-\t-\tno patch\tsrc" }), "rewrite-target", "Game.T::Nope() resolves to 0 member(s)", "a 'no patch' key that names no method");
            Expect(With(i => i.RewriteTargets = new[] { "M2a-x\tM2a\tGame.T::Reset(*)\t-\t-\tno patch\tsrc" }), "rewrite-target", "Game.T::Reset(*) resolves to 2 member(s)", "a 'no patch' key that names two methods");
            // M1 B12a fixes, round 1: the location is the file line (comments and blank lines count), and the info line says how
            // many of the 'no patch' rows resolved
            Expect(With(i => i.RewriteTargets = new[] { "# r", "", "M2a-x\tM2a\tGame.T::Nope()\t-\t-\tno patch\tsrc" }), "rewrite-target", "docs/rewrite-targets.tsv line 3\t", "the file line of a 'no patch' key that names no method");
            var noPatchBad = GPatch.Run(With(i => i.RewriteTargets = new[] { "M2a-x\tM2a\tGame.T::Bar()\t-\t-\tno patch\tsrc", "M2a-x\tM2a\tGame.T::Nope()\t-\t-\tno patch\tsrc" }));
            TestContext.True(noPatchBad.Info.Any(l => l.StartsWith("rewrite targets: 1/2 'no patch' row(s)", StringComparison.Ordinal)) && !noPatchBad.Info.Any(l => l.Contains("each resolved")),
                             "the info line counts the resolved 'no patch' rows (1/2), never 'each resolved': " + string.Join(" || ", noPatchBad.Info));
            var noPatchOk = GPatch.Run(With(i => i.RewriteTargets = new[] { "M2a-x\tM2a\tGame.T::Bar()\t-\t-\tno patch\tsrc", "M2a-x\tM2a\tGame.T::Nope()\t-\t-\tmust still fire\tsrc" }));
            TestContext.True(!noPatchOk.Violations.Any(v => v.StartsWith("rewrite-target\t", StringComparison.Ordinal)) && noPatchOk.Info.Any(l => l.StartsWith("rewrite targets: 1/1 'no patch' row(s)", StringComparison.Ordinal)),
                             "a 'no patch' key of one method passes, and rows of other statuses are not resolved here (the map generator joins them): " + string.Join(" || ", noPatchOk.Violations));
            Expect(With(i => i.M1Exit = true), "rewrite-target", "docs/rewrite-targets.tsv", "M1 exit without docs/rewrite-targets.tsv");
            // M1 B12a (gap G7-B12-2): physical-pad is part 27's reason for its two pad hooks only
            Expect(With(i => i.NotInstalled = new[] { "01-M1\tGame.T::Bar()\tphysical-pad" }), "not-installed", "physical-pad is the reason of part 27's two pad hooks only", "a physical-pad row of another part and target");
            Expect(With(i => i.PatchMethods = i.PatchMethods.Select(l => l.StartsWith("2\t", StringComparison.Ordinal) ? "3" + l.Substring(1) : l).ToArray()), "counter", "slots are not 1..2", "a slot gap");
            Expect(With(i => i.PatchMethods = i.PatchMethods.Where(l => !l.EndsWith("\tGame.T::Reset()", StringComparison.Ordinal)).ToArray()), "counter", "the postfix install on Game.T::Reset() (01-M1) has no build/patch-methods.tsv row", "an install without its counter row");
            Expect(With(i => i.PatchMethods = i.PatchMethods.Select(l => l.StartsWith("2\t1\t", StringComparison.Ordinal) ? "2\t-\t" + l.Substring(4) : l).ToArray()), "counter", "a positive sub-slot expected", "a multi-target row without its sub-slot");
            Expect(With(i =>
            {
                i.PatchTargets = i.PatchTargets.Concat(new[] { "01-M1\tprefix\tGame.T::Bar()\tPartA.P::Pre\tid\t-\t-\t-\tPartA.P::Install" }).ToArray();
                i.PatchMethods = new[] { "1\t0\t01-M1\tdirect\tPartA.P::Pre\t-", "1\t1\t01-M1\tprefix\tPartA.P::Pre\tGame.T::Bar()", "1\t2\t01-M1\tprefix\tPartA.P::Pre\tGame.T::Foo(System.Int32)" }.Concat(i.PatchMethods.Where(l => l.StartsWith("2\t", StringComparison.Ordinal))).ToArray();
            }), "counter", "does not start with PatchCounters.Hit(1, __tcCounterSub)", "a multi-target method whose IL has the one-target counter");
            // build data: the committed rows are not this build's; the embedded resources differ from the files
            Expect(With(i => i.BuildPatchTargetsSha = new string('0', 64)), "build-data", "build/patch-targets.txt", "patch-targets.txt changed after the build");
            Expect(With(i => i.Transpilers = i.Transpilers.Select(l => l.Replace("\t1\treported", "\t2\treported")).ToArray()), "build-data", "TwinCells.Transpilers.tsv differs", "transpilers.tsv changed after the build");
            Expect(With(i => i.PatchMethods = i.PatchMethods.Take(3).ToArray()), "build-data", "TwinCells.PatchMethods.tsv differs", "patch-methods changed after the build");
            // subfeatures: a counted method without a row, a stale row of a built part, a worker row of another part
            Expect(With(i => i.Subfeatures = i.Subfeatures.Take(1).ToArray()), "subfeature", "PartA.P::Post", "a counted method without its sub-feature");
            Expect(With(i => i.Subfeatures = i.Subfeatures.Concat(new[] { "01-M1\tparts\tPartA.P::Gone\tx" }).ToArray()), "subfeature", "stale row", "a stale sub-feature row");
            Expect(With(i => i.Subfeatures = i.Subfeatures.Concat(new[] { "02-M2\tworker\tW::X\tx" }).ToArray()), "row", "only part 18 has worker methods", "a worker row of another part");
            // transpilers.tsv: form, an install without its row, M1 exit counts
            Expect(With(i => i.Transpilers = new[] { "1\t02-M2\tX::Y\tGame.T::Bar()\t0\treported\t-" }), "transpiler", "is not one positive integer", "a zero count");
            // M1 B3 fixes round 1: the count and slot rule is the parts pass's and the run time's (PartsPassTests
            // TestTranspilerCountIsAPositiveInteger uses the same values): decimal digits, at least 1, within Int32 ('01' is 1)
            foreach (var bad in new[] { "0", "-1", "+1", " 1", "1 ", "0-2", "found 2", "1.0", "2147483648", "x" })
            {
                Expect(With(i => i.Transpilers = new[] { "1\t02-M2\tX::Y\tGame.T::Bar()\t" + bad + "\treported\t-" }), "transpiler", "expected count '" + bad + "' is not one positive integer", "count '" + bad + "'");
                Expect(With(i => i.Transpilers = new[] { bad + "\t02-M2\tX::Y\tGame.T::Bar()\t1\treported\t-" }), "transpiler", "slot " + bad + " is not a positive integer", "slot '" + bad + "'");
            }

            foreach (var good in new[] { "1", "2", "7", "01" })
            {
                var r = GPatch.Run(With(i => i.Transpilers = new[] { "1\t02-M2\tX::Y\tGame.T::Bar()\t" + good + "\treported\t-" }));
                TestContext.True(!r.Violations.Any(v => v.StartsWith("transpiler\t", StringComparison.Ordinal)), "count '" + good + "' is accepted, as by the parts pass and TranspilerRow.TryParse: " + string.Join(" || ", r.Violations));
                TestContext.True(TwinCells.Build.Pass.PositiveCount(good), "the parts pass accepts '" + good + "' too");
            }

            var slot01 = GPatch.Run(With(i => i.Transpilers = new[] { "01\t02-M2\tX::Y\tGame.T::Bar()\t1\treported\t-" }));
            TestContext.True(!slot01.Violations.Any(v => v.StartsWith("transpiler\t", StringComparison.Ordinal)), "slot '01' is slot 1: " + string.Join(" || ", slot01.Violations));
            Expect(With(i => i.Transpilers = new[] { "1\t02-M2\tX::Y\tGame.T::Bar()\t1\tselfAsserted\t-" }), "transpiler", "part 18's mode only", "selfAsserted outside part 18");
            Expect(With(i => i.Transpilers = new[] { "2\t02-M2\tX::Y\tGame.T::Bar()\t1\treported\t-" }), "transpiler", "slots are not 1..1", "a slot gap");
            Expect(With(i => i.PatchTargets = i.PatchTargets.Concat(new[] { "01-M1\ttranspiler\tGame.T::Bar()\tPartA.P::Pre\tid\t-\t-\t-\tPartA.P::Install" }).ToArray()), "transpiler", "has no build/transpilers.tsv row", "a transpiler install without its row");
            Expect(With(i => i.M1Exit = true), "transpiler", "transpilers=22 reported=14 selfAsserted=8", "M1 exit counts");
            Expect(With(i => i.M1Exit = true), "not-built", "29 module folder(s)", "M1 exit with parts not built");
            // not-installed, legacy pins, manual targets, worker targets, rows
            Expect(With(i => i.NotInstalled = new[] { "01-M1\tGame.T::Bar()\tbecause" }), "row", "reason because", "a free-text reason");
            Expect(With(i => i.NotInstalled = new[] { "01-M1\tGame.T::Nope()\trole:host" }), "not-installed", "Game.T::Nope()", "a reason for a target that is no install");
            Expect(With(i => i.LegacyPins = new[] { "relied-on\t01-M1\tPartA.P::Plain|Void()\t" + new string('A', 64) }), "legacy-pin", "(changed)", "a relied-on body that changed");
            var pin = GPatch.PinHash(w.Dll, "PartA.P::Plain|Void()");
            TestContext.True(GPatch.Run(With(i => i.LegacyPins = new[] { "relied-on\t01-M1\tPartA.P::Plain|Void()\t" + pin })).Pass, "a relied-on body with its hash");
            Expect(With(i => i.LegacyPins = new[] { "twin\t01-M1\tPartA.P::Plain|Void()\t" + pin + "\tPartA.P::Install|Void()" }), "legacy-pin", "twin PartA.P::Install|Void()", "a twin that differs");
            TestContext.Equal(pin, GPatch.PinHash(w.Dll, "PartA.P::Pre|Void()"), "a counted body hashes without its counter (Pre minus Hit(1) = Plain)");
            Expect(With(i => i.ManualTargets = new[] { "01-M1\tGame.T::Nope()" }), "manual", "Game.T::Nope()", "a manual target that is no install");
            // M1 B4a (gap G3-P-1): G-PATCH reads build/worker-targets.tsv. The stand-in world has no worker code, so only the
            // form and pairing rules are tested here; the resolution, patch-method, site-count and install-site checks run
            // on the real build (Test-GateNegatives G-PATCH worker seeds)
            const string wrow = "S1\tparent\tlocal.deadcells.steaminvite.parent.1\t-\tGame.T\tmethod\tBar\tGame.T::Bar()\tPre\t-\t-\t-\t-";
            Expect(With(i => i.WorkerTargets = new[] { "x" }), "row", "13 columns", "a malformed worker-targets.tsv row");
            Expect(With(i => i.WorkerTargets = new[] { wrow.Replace("\tparent\t", "\tworker\t") }), "row", "an S id is a parent row", "an S id in the worker process");
            Expect(With(i => i.WorkerTargets = new[] { wrow.Replace(".parent.1", ".worker.1") }), "row", "is not the parent Harmony id", "the worker owner on a parent row");
            Expect(With(i => i.WorkerTargets = new[] { "S1\tparent\tlocal.deadcells.steaminvite.parent.1\t-\tGame.T\tmethod\tBar\tGame.T::Bar()\t-\t-\tTr\t-\t-" }), "row", "names its build/transpilers.tsv slot", "a transpiler row without its slot and sites");
            Expect(With(i => i.WorkerTargets = new[] { wrow }), "worker", "exists but the build has no worker DLL", "worker-targets.tsv without the worker DLL");
            var standInWorker = Path.Combine(w.Dir, "TwinCells.SteamWorker.dll");
            File.WriteAllBytes(standInWorker, Compile(ctx, "TwinCells.SteamWorker", "namespace CoopSteamPresenceProposal { public static class SteamInviteRuntime { } }"));
            Expect(With(i => i.WorkerDll = standInWorker), "worker", "missing: the build has TwinCells.SteamWorker.dll", "a worker DLL without worker-targets.tsv");
            Expect(With(i => i.NotInstalled = new[] { "01-M1\tGame.T::Bar()\tprocess:worker" }), "not-installed", "part 18-SteamInvite's reason only", "process:worker for another part");
            Expect(With(i => i.NotInstalled = new[] { "18-SteamInvite\tGame.T::Bar()\tprocess:worker" }), "not-installed", "is no target of a worker-process row", "process:worker without its worker row");
            Expect(With(i => { i.WorkerTargets = new[] { "W1\tworker\tlocal.deadcells.steaminvite.worker.1\t-\tGame.T\tmethod\tBar\tGame.T::Bar()\tPre\t-\t-\t-\t-" }; i.NotInstalled = Array.Empty<string>(); }), "not-installed", "has 0 process:worker rows", "a worker-process target without its process:worker row");
            Expect(With(i => i.Transpilers = i.Transpilers.Concat(new[] { "2\t18-SteamInvite\tSteamInviteRuntime::X\tGame.T::Bar()\t1\tselfAsserted\t-" }).ToArray()), "transpiler", "is named by 0 build/worker-targets.tsv rows", "a selfAsserted row no worker row names");
            Expect(With(i => i.PatchTargets = new[] { "99-Nope\tprefix\tGame.T::Bar()\tPartA.P::Pre\tid\t-\t-\t-\tPartA.P::Install" }), "row", "is no module folder", "an unknown part folder");
            Expect(With(i => i.PatchTargets = new[] { "02-M2\tprefix\tGame.T::Bar()\tPartA.P::Pre\tid\t-\t-\t-\tPartA.P::Install" }), "row", "no compiled type", "an install of a part that is not built");

            // M1 B3 fixes round 2 (verifier finding "G-PATCH fails every build that contains a transpiler install"): a built
            // part's transpiler installs pass with the rows the parts pass writes for them - no counter row of the
            // transpiler itself (D-M1-03), one helper row per build/transpilers.tsv helper (a helper two transpilers share
            // has one row, its targets joined by '|'), one subfeatures.tsv row per transpiler. TrA has no helper, TrB one
            // helper of its own, TrC and TrD share HelpTwo (the shapes of the verifier's pb-tr-nohelper and pb-shared)
            string[] tr =
            {
                "# t",
                "1\t01-M1\tPartA.P::TrA\tGame.T::Bar()\t1\treported\t-",
                "2\t01-M1\tPartA.P::TrB\tGame.T::Foo(System.Int32)\t1\treported\tPartA.P::HelpOne",
                "3\t01-M1\tPartA.P::TrC\tGame.T::Reset()\t1\treported\tPartA.P::HelpTwo",
                "4\t01-M1\tPartA.P::TrD\tGame.T::Bar()\t1\treported\tPartA.P::HelpTwo",
            };
            var pmTr = BasePatchMethods.Concat(new[] { "3\t-\t01-M1\thelper\tPartA.P::HelpOne\tGame.T::Foo(System.Int32)", "4\t-\t01-M1\thelper\tPartA.P::HelpTwo\tGame.T::Bar()|Game.T::Reset()" }).ToArray();
            var wt = Make(ctx, Path.Combine(temp, "gpatch-tr-" + Guid.NewGuid().ToString("N")), tr, pmTr);
            GPatchInput Tr(Action<GPatchInput>? edit = null)
            {
                var i = wt.Input();
                i.TypeOrigin = clean.TypeOrigin;
                i.PatchTargets = i.PatchTargets.Concat(new[]
                {
                    "01-M1\ttranspiler\tGame.T::Bar()\tPartA.P::TrA\tid\t-\t-\t-\tPartA.P::Install",
                    "01-M1\ttranspiler\tGame.T::Foo(System.Int32)\tPartA.P::TrB\tid\t-\t-\t-\tPartA.P::Install",
                    "01-M1\ttranspiler\tGame.T::Reset()\tPartA.P::TrC\tid\t-\t-\t-\tPartA.P::Install",
                    "01-M1\ttranspiler\tGame.T::Bar()\tPartA.P::TrD\tid\t-\t-\t-\tPartA.P::Install",
                }).ToArray();
                i.Subfeatures = i.Subfeatures.Concat(new[] { "01-M1\tparts\tPartA.P::TrA\ttr", "01-M1\tparts\tPartA.P::TrB\ttr", "01-M1\tparts\tPartA.P::TrC\ttr", "01-M1\tparts\tPartA.P::TrD\ttr" }).ToArray();
                edit?.Invoke(i);
                return i;
            }

            var withTr = GPatch.Run(Tr());
            TestContext.True(withTr.Pass, "transpiler installs (no helper, a helper, a shared helper) with the parts pass's rows pass: " + string.Join(" || ", withTr.Violations));
            TestContext.True(withTr.Transpilers == 4 && withTr.Reported == 4 && withTr.Slots == 4 && withTr.PatchMethods == 4, withTr.Verdict);
            // the transpiler still needs its sub-feature row (the parts pass requires one), and a counter row naming a
            // transpiler itself is stale (the parts pass never writes one)
            Expect(Tr(i => i.Subfeatures = i.Subfeatures.Where(l => !l.Contains("PartA.P::TrA")).ToArray()), "subfeature", "PartA.P::TrA", "a transpiler without its sub-feature row");
            TestContext.Equal(null, GPatch.CounterRowKind("transpiler"), "no counter row kind for a transpiler");
            TestContext.Equal("probe", GPatch.CounterRowKind("native"), "a native hook's counter row is its probe");
        }

        /// <summary>M1 B12a (gap G10-B12-7 of offline verification, handover G9-P-7): GPatch's struct closure prologue rule
        /// (B10a-5; the same rule as ILParity.cs StructClosurePrologue) both ways on IL shapes the C# compiler does not write:
        /// `(ldloca L; ldarg n; stfld DC::f)+` over one local L, each parameter once, every field of one display struct DC nested
        /// directly in the method's own type. Accepted: one and two parameters; refused (the counter is then not at entry): a
        /// second local, a repeated parameter, a foreign or a deeper-nested display struct, two display structs in one local, and
        /// a statement between the prologue and the counter.</summary>
        public static void TestGPatchStructClosurePrologue(TestContext ctx)
        {
            const string T = "PartA.P", DC = T + "/<>c__DisplayClass5_0", DC2 = T + "/<>c__DisplayClass6_0";
            GPatch.Ins I(string op, long? n = null, string? s = null) => new GPatch.Ins { Op = op, Int = n, Str = s };
            var hit = new GPatch.Ins { Op = "call", Callee = ("TwinCells.Platform.PatchCounters", "Hit", "(System.Int32)") };
            List<GPatch.Ins> With(params GPatch.Ins[] prologue) => prologue.Concat(new[] { I("ldc.i4", 1), hit, I("ret") }).ToList();
            int AtEntry(List<GPatch.Ins> ins) { int k = GPatch.ClosurePrologue(ins, T); return GPatch.CounterLength(ins.Skip(k).ToList(), 1) == 2 ? k : -1; }
            TestContext.Equal(0, AtEntry(With()), "no prologue: the counter is the first statement");
            TestContext.Equal(3, AtEntry(With(I("ldloca.s", 0), I("ldarg.0"), I("stfld", null, DC + "::x"))), "one captured parameter");
            TestContext.Equal(6, AtEntry(With(I("ldloca.s", 0), I("ldarg.0"), I("stfld", null, DC + "::x"), I("ldloca.s", 0), I("ldarg.1"), I("stfld", null, DC + "::y"))), "two captured parameters");
            TestContext.Equal(-1, AtEntry(With(I("ldloca.s", 0), I("ldarg.0"), I("stfld", null, DC + "::x"), I("ldloca.s", 1), I("ldarg.1"), I("stfld", null, DC2 + "::y"))), "a second local is no prologue");
            TestContext.Equal(-1, AtEntry(With(I("ldloca.s", 0), I("ldarg.0"), I("stfld", null, DC + "::x"), I("ldloca.s", 0), I("ldarg.0"), I("stfld", null, DC + "::y"))), "a repeated parameter is no prologue");
            TestContext.Equal(-1, AtEntry(With(I("ldloca.s", 0), I("ldarg.0"), I("stfld", null, "Other.Q/<>c__DisplayClass1_0::x"))), "a foreign display struct is no prologue");
            TestContext.Equal(-1, AtEntry(With(I("ldloca.s", 0), I("ldarg.0"), I("stfld", null, DC + "/Inner::x"))), "a deeper-nested display struct is no prologue");
            TestContext.Equal(-1, AtEntry(With(I("ldloca.s", 0), I("ldarg.0"), I("stfld", null, DC + "::x"), I("ldloca.s", 0), I("ldarg.1"), I("stfld", null, DC2 + "::y"))), "two display structs in one local are no prologue");
            TestContext.Equal(-1, AtEntry(With(I("ldloca.s", 0), I("ldarg.0"), I("stfld", null, DC + "::x"), I("ldc.i4", 5), I("stloc.1"))), "a statement before the counter");
            TestContext.Equal(-1, AtEntry(With(I("ldloca.s", 0), I("ldarg.0"), I("ldfld", null, DC + "::x"))), "a load instead of the store is no prologue");
        }

        /// <summary>M1 B11b (gap G6-B7-2 of offline verification): DCCM bind-row completeness ("dccm-bind"). PartB.L (made a
        /// part, 03-M3) reads the stand-in ModCore's Manager.callback by name four ways: GetField on a Type value, through a part
        /// helper that forwards its string to GetField, through a params helper called with an empty Type[] (Array.Empty), and a
        /// MemberInfo.Name compare. Each needs a bind row of its part naming 'callback', or a reviewed name row for that method;
        /// a lookup on typeof(T) of a non-DCCM type, a delegate method name (Invoke) and a name no DCCM type declares are not
        /// checked; a stale or redundant name row fails.</summary>
        public static void TestGPatchDccmBindRows(TestContext ctx)
        {
            var temp = ctx.Need("TempDir");
            var w = Make(ctx, Path.Combine(temp, "gpatch-bind-" + Guid.NewGuid().ToString("N")));
            var baseInput = w.Input();
            var origins = baseInput.TypeOrigin.Select(l => l.StartsWith("PartA.P\t", StringComparison.Ordinal) ? "PartA.P\tsrc" : l).Concat(new[] { "PartA.Built\tparts/01-M1", "PartB.L\tparts/03-M3" }).ToArray();
            GPatchInput With(params string[] rows) { var i = w.Input(); i.TypeOrigin = origins; i.DccmTargets = i.DccmTargets.Concat(rows).ToArray(); return i; }
            List<string> Binds(GPatchResult r) => r.Violations.Where(v => v.StartsWith("dccm-bind\t", StringComparison.Ordinal)).ToList();
            string[] four = { "PartB.L::Read", "PartB.L::Via", "PartB.L::ViaEmpty", "PartB.L::Named" };

            var none = GPatch.Run(With());
            var b = Binds(none);
            TestContext.Equal(4, b.Count, "four unbound lookups of 'callback': " + string.Join(" || ", none.Violations));
            foreach (var m in four)
                TestContext.True(b.Any(v => v.StartsWith("dccm-bind\t" + m + "\t", StringComparison.Ordinal) && v.Contains("ldstr \"callback\"") && v.Contains("ModCore.Hooks.Manager")), "unbound: " + m);
            TestContext.True(b.Any(v => v.StartsWith("dccm-bind\tPartB.L::Via\t", StringComparison.Ordinal) && v.Contains("helper PartB.L::F")), "the helper form names the helper");
            TestContext.True(b.Any(v => v.StartsWith("dccm-bind\tPartB.L::ViaEmpty\t", StringComparison.Ordinal) && v.Contains("helper PartB.L::M")), "an empty params array (Array.Empty) between the string and the helper");
            TestContext.True(b.Any(v => v.StartsWith("dccm-bind\tPartB.L::Named\t", StringComparison.Ordinal) && v.Contains("MemberInfo.Name ==")), "the MemberInfo.Name compare");
            TestContext.True(!none.Violations.Any(v => v.Contains("PartB.L::OnGame") || v.Contains("PartB.L::Delegates") || v.Contains("PartB.L::Other")), "typeof of a non-DCCM type, Invoke and a non-DCCM name are not checked");
            TestContext.True(none.DccmLookups == 4 && none.DccmBound == 0 && none.DccmNamed == 0, "counts " + none.DccmLookups + "/" + none.DccmBound + "/" + none.DccmNamed);

            var bound = GPatch.Run(With("bind\t03-M3\tModCore.Hooks.Manager::callback"));
            TestContext.True(bound.Pass && bound.DccmBound == 4, "a bind row of the part covers every lookup of that name: " + string.Join(" || ", bound.Violations));
            TestContext.Equal(4, Binds(GPatch.Run(With("bind\t09-M9\tModCore.Hooks.Manager::callback"))).Count, "a bind row of another part covers nothing");
            var named = GPatch.Run(With(four.Select(m => "name\t03-M3\t" + m + " \"callback\"\treviewed").ToArray()));
            TestContext.True(named.Pass && named.DccmNamed == 4, "a name row per method: " + string.Join(" || ", named.Violations));
            TestContext.Equal(3, Binds(GPatch.Run(With("name\t03-M3\tPartB.L::Read \"callback\"\treviewed"))).Count, "a name row covers its own method only");
            Expect(With("bind\t03-M3\tModCore.Hooks.Manager::callback", "name\t03-M3\tPartB.L::OnGame \"callback\"\tx"), "dccm-bind", "stale row", "a name row that matches no DCCM-named lookup (OnGame reads typeof(Game.T))");
            Expect(With("bind\t03-M3\tModCore.Hooks.Manager::callback", "name\t03-M3\tPartB.L::Read \"callback\"\tx"), "dccm-bind", "is redundant", "a name row beside the bind row of the same name");
            Expect(With("name\t03-M3\tPartB.L::Read callback\tx"), "row", "a name row is <Type::Method> \"<string>\"", "a name row without the quoted string");
            // a name row of a part that is not built is not judged (the part's lookups do not exist yet)
            TestContext.True(!Binds(GPatch.Run(With("bind\t03-M3\tModCore.Hooks.Manager::callback", "name\t04-M4\tPartB.L::Read \"callback\"\tx"))).Any(), "a name row of an unbuilt part");
        }
    }
}
