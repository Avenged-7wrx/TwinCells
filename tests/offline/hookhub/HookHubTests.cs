// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// M1 B3a: HookHub (src/Platform/HookHub*.cs) with the real HarmonyX 2.16.1 of the DCCM reference folder, on stand-in
// targets of this assembly (tests/offline/Run-OfflineTests.ps1 loads 0Harmony.dll from RefDir first). Covered: the
// designator contract (gap G-B3-5), the keys against the parts pass's keys, the install routes and their journal, the
// rollback order and an incomplete rollback, uninstalls by the part (no-op steps) and HookHub never invoking a patch method
// it is given (gap G-B3-6), the transpiler slot decisions (ok, MISMATCH, no report, no row) and the re-run logging of
// D-M1-22, late installs and installs outside a transaction, adoption, a takeover, the counters bound and marked installed,
// the reverse-patch route (gap G-B3-8), and the public surface against build/hookhub-api.tsv and G-PARITY's uninstall
// shapes (gaps G-B3-4, G-B2-2); M1 B4b: the selfAsserted count of part 18's adopted transpilers (D-M1-24). Each test uses
// its own stand-in methods and leaves no patch behind.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TwinCells.Build;
using TwinCells.Platform;

namespace TwinCells.Tests.Offline
{
    // ---------------------------------------------------------------- stand-ins
    public interface IHhFace
    {
        void Run();
    }

    public sealed class HhImpl : IHhFace
    {
        void IHhFace.Run() { }
    }

    public class HhDesign
    {
        public HhDesign() { }

        public HhDesign(int x) { _ = x; }

        public int Prop { get; set; }

        public int ReadOnly => 1;

        public static event Action? Ping;

        public static int Unique(int a) => a;

        public static int Over(int a) => a;

        public static int Over(string s) => s.Length;

        public static void Ref(ref int a, string s) { a += s.Length; }

        public static void Pre() { }

        public void InstancePatch() { }

        public static int Use()
        {
            Func<int, int> f = x => x + 1;
            Ping?.Invoke();
            return f(1);
        }
    }

    // M1 B3c (gap G-B3-9): an overloaded name with a parameterless overload, a private one too
    public class HhVoid
    {
        public HhVoid() { }

        private HhVoid(int x) { _ = x; }

        public static int Reset() => 0;

        public static int Reset(int x) => x;

        private static int Hidden() => 0;

        private static int Hidden(string s) => s.Length;

        public static int Only(int x) => x;

        public static int Touch() => Hidden() + Hidden("x");
    }

    public static class HhT3
    {
        public static int PingCount;

        public static event Action? Ping;

        [MethodImpl(MethodImplOptions.NoInlining)] public static int Add(int a, int b) => a + b;

        [MethodImpl(MethodImplOptions.NoInlining)] public static int Mul(int a, int b) => a * b;

        public static void Raise() => Ping?.Invoke();
    }

    public static class HhP3
    {
        public static int PrefixHits;

        public static void Prefix() => PrefixHits++;

        public static void Postfix(ref int __result) => __result += 100;

        public static void OnPing() => HhT3.PingCount++;
    }

    public static class HhT4
    {
        private static Action? s_handlers;

        public static event Action Boom
        {
            add => s_handlers += value;
            remove => throw new InvalidOperationException("remove refused");
        }

        [MethodImpl(MethodImplOptions.NoInlining)] public static int Sq(int a) => a * a;
    }

    public static class HhP4
    {
        public static void Post(ref int __result) => __result += 1;

        public static void OnBoom() { }
    }

    public static class HhT5
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public static int Neg(int a) => -a;

        [MethodImpl(MethodImplOptions.NoInlining)] public static int Twice(int a) => 2 * a;

        [MethodImpl(MethodImplOptions.NoInlining)] public static int Half(int a) => a / 2;
    }

    public static class HhP5
    {
        public static int Invoked;

        // a multi-target patch method: Harmony supplies __originalMethod, a reflective call without it would throw
        public static void Multi(MethodBase __originalMethod) { Invoked++; _ = __originalMethod; }

        public static void Single() { Invoked++; }
    }

    public static class HhT6
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public static int A(int x, int y) => x + y;

        [MethodImpl(MethodImplOptions.NoInlining)] public static int B(int x, int y) => x - y;

        [MethodImpl(MethodImplOptions.NoInlining)] public static int C(int x, int y) => x * y;

        [MethodImpl(MethodImplOptions.NoInlining)] public static int E(int x, int y) => x ^ y;
    }

    public static class HhP6
    {
        public static int Slot;
        public static int Report;

        public static IEnumerable<CodeInstruction> Tr(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            if (Report >= 0)
                HookHub.Matched(Slot, Report);
            return list;
        }
    }

    public static class HhT7
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public static int D(int x, int y) => x % (y == 0 ? 1 : y);
    }

    public static class HhP7
    {
        public static int Report = 1;

        public static IEnumerable<CodeInstruction> Tr(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            HookHub.Matched(7, Report);
            return list;
        }

        public static void Pre2() { }
    }

    public static class HhT8
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public static int G(int a) => a + 8;
    }

    public static class HhP8
    {
        public static void Pre() { }
    }

    public static class HhT9
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public static int F(int a) => a + 9;
    }

    public static class HhP9
    {
        public static void Pre() { }
    }

    public static class HhT10
    {
        public static int Calls;

        public static event Action? Draw;

        public static void Raise() => Draw?.Invoke();
    }

    public static class HhP10
    {
        public static void OnDraw() => HhT10.Calls++;
    }

    public static class HhT11
    {
        public static event Action? Ev;

        [MethodImpl(MethodImplOptions.NoInlining)] public static int X() => 1;

        [MethodImpl(MethodImplOptions.NoInlining)] public static int Y() => 2;

        public static void Raise() => Ev?.Invoke();
    }

    public static class HhP11
    {
        public static void Before(MethodBase __originalMethod) => PatchCounters.Hit(1, __originalMethod);

        public static void OnEv() => PatchCounters.Hit(2);
    }

    public static class HhT12
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public static int Triple(int a) => 3 * a;
    }

    public static class HhP12
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public static int Stub(int a) => throw new NotImplementedException("stand-in " + a);
    }

    // M1 B4b (D-M1-24): stand-ins for part 18's selfAsserted transpilers (worker-made, adopted, no HookHub slot)
    public static class HhT13
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public static int Sa(int a) => a + 13;

        [MethodImpl(MethodImplOptions.NoInlining)] public static int Sb(int a) => a - 13;
    }

    public static class HhSelf
    {
        public static IEnumerable<CodeInstruction> Tr1(IEnumerable<CodeInstruction> instructions) => instructions.ToList();

        public static IEnumerable<CodeInstruction> Tr2(IEnumerable<CodeInstruction> instructions) => instructions.ToList();

        public static void Pre() { }
    }

    // M1 B3 fixes round 2: two properties of one name (indexers named Item) and one plain property
    public sealed class HhIndexers
    {
        public int this[int i] { get => i; set { } }

        public int this[string s] => s.Length;

        public int Plain { get; set; }
    }

    // ---------------------------------------------------------------- tests
    public static class HookHubTests
    {
        // M1 B3 fixes round 2 (verifier finding "Getter/Setter throw AmbiguousMatchException, not the documented
        // MissingMemberException, when two properties share a name"): the designator contract holds for two matches
        public static void TestB3R2AccessorAmbiguousName(TestContext ctx)
        {
            var t = typeof(HhIndexers);
            var g = Throws<MissingMemberException>(() => HookHub.Getter(t, "Item"), "two indexers named Item: Getter");
            TestContext.True(g.Message.Contains("2 properties of that name match"), "the message names the count: " + g.Message);
            Throws<MissingMemberException>(() => HookHub.Setter(t, "Item"), "two indexers named Item: Setter");
            TestContext.True(HookHub.Getter(t, "Plain") == t.GetProperty("Plain")!.GetGetMethod(), "a unique property still resolves");
            Throws<MissingMemberException>(() => HookHub.Getter(t, "Missing"), "a missing property");
        }

        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        private static MethodInfo M(Type t, string name) => t.GetMethods(All).Single(m => m.Name == name);

        private static List<string> Setup(params string[] rows)
        {
            HookHub.ResetForTest();
            PatchCounters.Configure(PatchCounterLayout.Empty, false);
            var list = new List<TranspilerRow>();
            foreach (var l in rows)
            {
                if (!TranspilerRow.TryParse(l, out var r, out var e))
                    throw new TestFailure("transpiler row: " + e);
                list.Add(r!);
            }

            var lines = new List<string>();
            HookHub.Configure(list, lines.Add);
            return lines;
        }

        private static T Throws<T>(Action a, string what) where T : Exception
        {
            try
            {
                a();
            }
            catch (T e)
            {
                return e;
            }
            catch (Exception e)
            {
                throw new TestFailure(what + ": threw " + e.GetType().Name + " (" + e.Message + "), expected " + typeof(T).Name);
            }

            throw new TestFailure(what + ": did not throw " + typeof(T).Name);
        }

        private static string K(MethodBase m) => HookHub.TargetKey(m);

        // gap G-B3-5: every designator returns its member or throws; never null
        public static void TestDesignatorsReturnTheMemberOrThrow(TestContext ctx)
        {
            var t = typeof(HhDesign);
            TestContext.True(HookHub.Method(t, "Unique") == M(t, "Unique"), "a unique name");
            TestContext.True(HookHub.Method(t, "Over", typeof(string)) == t.GetMethod("Over", new[] { typeof(string) }), "an overload by its types");
            TestContext.True(HookHub.Method(t, "Ref", typeof(int).MakeByRefType(), typeof(string)) == M(t, "Ref"), "a by-reference parameter");
            Throws<MissingMemberException>(() => HookHub.Method(t, "Over"), "an overloaded name without types");
            Throws<MissingMemberException>(() => HookHub.Method(t, "Missing"), "a missing method");
            Throws<MissingMemberException>(() => HookHub.Method(t, "Over", typeof(long)), "no overload with these types");
            Throws<ArgumentNullException>(() => HookHub.Method(t, null!), "a null name");
            Throws<ArgumentNullException>(() => HookHub.Method(null!, "Unique"), "a null type");
            Throws<ArgumentNullException>(() => HookHub.Method(t, "Over", new Type[] { null! }), "a null argument type");
            Throws<MissingMemberException>(() => HookHub.Ctor(t), "two constructors without types");
            TestContext.True(HookHub.Ctor(t, typeof(int)) == t.GetConstructor(new[] { typeof(int) }), "a constructor by its types");
            TestContext.True(HookHub.Getter(t, "Prop") == t.GetProperty("Prop")!.GetGetMethod() && HookHub.Setter(t, "Prop") == t.GetProperty("Prop")!.GetSetMethod(), "getter and setter");
            Throws<MissingMemberException>(() => HookHub.Setter(t, "ReadOnly"), "a property without a setter");
            Throws<ArgumentNullException>(() => HookHub.Getter(t, null!), "a null property name");
            var ex = HookHub.Explicit(typeof(IHhFace), "Run", typeof(HhImpl));
            TestContext.True(ex.DeclaringType == typeof(HhImpl) && ex.Name.EndsWith("IHhFace.Run", StringComparison.Ordinal), "an explicit implementation: " + ex.Name);
            Throws<MissingMemberException>(() => HookHub.Explicit(typeof(IHhFace), "Run", typeof(HhDesign)), "a type that does not implement the interface");
            TestContext.True(HookHub.Event(t, "Ping") == t.GetEvent("Ping"), "an event");
            Throws<MissingMemberException>(() => HookHub.Event(t, "Pong"), "a missing event");
            var nested = HookHub.Nested(t, "<Use>b__");
            TestContext.True(nested.Name.StartsWith("<Use>b__", StringComparison.Ordinal), "a compiler-made closure method");
            TestContext.Equal("TwinCells.Tests.Offline.HhDesign::<Use>b__*", K(nested), "a Nested designator keeps the parts pass's key");
            Throws<MissingMemberException>(() => HookHub.Nested(t, "<Nothing>b__"), "no such closure");
            Throws<MissingMemberException>(() => HookHub.Dccm("No.Such.DccmType", "M", ""), "a DCCM type that is not loaded");
            Throws<ArgumentNullException>(() => HookHub.Dccm("T", null!, ""), "a null DCCM member");
            var pre = HookHub.Prefix(t, "Pre", 500, new[] { "a.b" }, null);
            TestContext.True(pre != null && pre.method == M(t, "Pre") && pre.priority == 500 && pre.before!.Single() == "a.b" && pre.after == null, "a patch designator carries the order data");
            TestContext.True(HookHub.Postfix(t, "Pre").priority == -1 && HookHub.Finalizer(t, "Pre").method == M(t, "Pre") && HookHub.Transpiler(t, "Pre").method == M(t, "Pre"), "the other patch designators");
            Throws<MissingMemberException>(() => HookHub.Prefix(t, "InstancePatch"), "an instance method is no patch method");
            Throws<MissingMemberException>(() => HookHub.Prefix(t, "Over"), "an overloaded patch method");
            Throws<ArgumentNullException>(() => HookHub.Prefix(t, null!), "a null patch method name");
        }

        // M1 B3c (gap G-B3-9): typeof(void) as the one argument type names the parameterless overload; an empty Type[] still
        // means "no types" (the name must be unique); typeof(void) next to another type throws
        public static void TestParameterlessOverloadIsTypeofVoid(TestContext ctx)
        {
            var t = typeof(HhVoid);
            const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            Throws<MissingMemberException>(() => HookHub.Method(t, "Reset"), "the overloaded name alone");
            Throws<MissingMemberException>(() => HookHub.Method(t, "Reset", Type.EmptyTypes), "an empty Type[] means no types");
            TestContext.True(HookHub.Method(t, "Reset", typeof(void)) == t.GetMethod("Reset", Any, null, Type.EmptyTypes, null), "typeof(void): Reset()");
            TestContext.True(HookHub.Method(t, "Reset", typeof(int)) == t.GetMethod("Reset", Any, null, new[] { typeof(int) }, null), "typeof(int): Reset(int)");
            TestContext.True(HookHub.Method(t, "Hidden", typeof(void)) == t.GetMethod("Hidden", Any, null, Type.EmptyTypes, null), "a private parameterless overload");
            TestContext.Equal("TwinCells.Tests.Offline.HhVoid::Reset()", K(HookHub.Method(t, "Reset", typeof(void))), "the key ends with ()");
            Throws<MissingMemberException>(() => HookHub.Method(t, "Only", typeof(void)), "no parameterless overload");
            Throws<ArgumentException>(() => HookHub.Method(t, "Reset", typeof(int), typeof(void)), "typeof(void) next to another type");
            Throws<MissingMemberException>(() => HookHub.Ctor(t), "two constructors without types");
            TestContext.True(HookHub.Ctor(t, typeof(void)) == t.GetConstructor(Any, null, Type.EmptyTypes, null), "typeof(void): the parameterless constructor");
            TestContext.Equal(1, HhVoid.Touch() + 0, "the stand-in compiles its private overloads");
        }

        // the run-time keys equal the parts pass's keys (build/lib/PartsPass.cs Pass.TypeKey, the TargetV keys)
        public static void TestKeysEqualThePartsPassKeys(TestContext ctx)
        {
            const string src = @"
using System.Collections.Generic;
namespace K
{
    public class Outer<T>
    {
        public class Inner { public void M(T a, List<int> b, int[] c, int[,] d, ref string e, int? f, Inner g) { } }
        public void G<U>(U u, T t, Dictionary<string, List<U>> d) { }
    }
    public class Plain
    {
        public Plain(out int a) { a = 1; }
        public static void P(Outer<string>.Inner x, Dictionary<string, List<Plain>> y, Plain[][] z) { }
        public int this[int i] => i;
    }
}";
            var tree = CSharpSyntaxTree.ParseText(src);
            var refs = Directory.GetFiles(ctx.Need("RefPackDir"), "*.dll").Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToList();
            var comp = CSharpCompilation.Create("TwinCells.HookHubKeys." + Guid.NewGuid().ToString("N"), new[] { tree }, refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var ms = new MemoryStream();
            var er = comp.Emit(ms);
            TestContext.True(er.Success, "sample compiles: " + string.Join(" | ", er.Diagnostics.Take(4)));
            var asm = Assembly.Load(ms.ToArray());
            string PassKey(IMethodSymbol m, INamedTypeSymbol owner) =>
                Pass.TypeKey(owner) + "::" + m.Name + "(" + string.Join(",", m.Parameters.Select(p => Pass.TypeKey(p.Type) + (p.RefKind == RefKind.None ? "" : "&"))) + ")";
            int n = 0;
            void Check(INamedTypeSymbol owner, Type rt)
            {
                foreach (var m in owner.GetMembers().OfType<IMethodSymbol>().Where(x => x.MethodKind == MethodKind.Ordinary || x.MethodKind == MethodKind.Constructor || x.MethodKind == MethodKind.PropertyGet))
                {
                    var rm = (MethodBase?)rt.GetMethods(All).SingleOrDefault(x => x.Name == m.Name) ?? rt.GetConstructors(All).Single(c => c.GetParameters().Length == m.Parameters.Length);
                    TestContext.Equal(PassKey(m, owner), HookHub.TargetKey(rm), "target key of " + m.ToDisplayString());
                    TestContext.Equal(PartsPassMethodKey(m), HookHub.MethodKey(rm), "method key of " + m.ToDisplayString());
                    n++;
                }
            }

            var outer = comp.GetTypeByMetadataName("K.Outer`1")!;
            var plain = comp.GetTypeByMetadataName("K.Plain")!;
            Check(outer, asm.GetType("K.Outer`1", true)!);
            Check(outer.GetTypeMembers("Inner").Single(), asm.GetType("K.Outer`1+Inner", true)!);
            Check(plain, asm.GetType("K.Plain", true)!);
            // a constructed owner: the pass's key of HookHub.Method(typeof(Outer<string>), "G")
            var constructed = outer.Construct(comp.GetSpecialType(SpecialType.System_String));
            Check(constructed, asm.GetType("K.Outer`1", true)!.MakeGenericType(typeof(string)));
            TestContext.Equal("event:TwinCells.Tests.Offline.HhDesign::Ping", HookHub.EventKey(typeof(HhDesign).GetEvent("Ping")!), "event key");
            ctx.Note("methods compared=" + n);
        }

        private static string PartsPassMethodKey(IMethodSymbol m) => Pass.TypeKey(m.ContainingType.OriginalDefinition) + "::" + m.Name;

        public static void TestPatchJournalsAndRollsBackInReverseOrder(TestContext ctx)
        {
            var lines = Setup();
            var h = new Harmony("tc.test.journal");
            try
            {
                HhP3.PrefixHits = 0;
                HhT3.PingCount = 0;
                HookHub.Begin(ModuleId.CorpseRotation);
                HookHub.Patch(ModuleId.CorpseRotation, h, HookHub.Method(typeof(HhT3), nameof(HhT3.Add)), prefix: HookHub.Prefix(typeof(HhP3), nameof(HhP3.Prefix)));
                HookHub.Patch(ModuleId.CorpseRotation, h, HookHub.Method(typeof(HhT3), nameof(HhT3.Mul)), postfix: HookHub.Postfix(typeof(HhP3), nameof(HhP3.Postfix)));
                HookHub.AddEvent(ModuleId.CorpseRotation, HookHub.Event(typeof(HhT3), nameof(HhT3.Ping)), (Action)HhP3.OnPing);
                var c = HookHub.Commit(ModuleId.CorpseRotation);
                TestContext.True(c.Ok, "committed: " + c.Failure);
                TestContext.Equal("harmony=2 transpilers=0 hooks=1 adopted=0", c.Counts, "commit counts");
                TestContext.True(HhT3.Add(1, 2) == 3 && HhP3.PrefixHits == 1 && HhT3.Mul(2, 3) == 106, "the patches run");
                HhT3.Raise();
                TestContext.Equal(1, HhT3.PingCount, "the native handler runs");
                var il = HookHub.InstallLines();
                TestContext.Equal(4, il.Count, "header and three records");
                TestContext.True(il[1].StartsWith("01\tCoopCorpseRotationFix\tprefix\ttc.test.journal\tTwinCells.Tests.Offline.HhT3::Add(System.Int32,System.Int32)\tTwinCells.Tests.Offline.HhP3::Prefix\t-\tinstalled\t-", StringComparison.Ordinal), il[1]);
                TestContext.True(il[3].Contains("\tnative\t-\tevent:TwinCells.Tests.Offline.HhT3::Ping\tTwinCells.Tests.Offline.HhP3::OnPing\t", StringComparison.Ordinal), il[3]);
                var rb = HookHub.Rollback(ModuleId.CorpseRotation);
                TestContext.True(rb.Complete && rb.Steps == 3 && rb.Done == 3, rb.Text);
                TestContext.Equal("rollback complete (3/3 steps)", rb.Text, "rollback text");
                TestContext.Equal("undone native|undone postfix|undone prefix", string.Join("|", rb.Order.Select(o => o.Split(' ')[0] + " " + o.Split(' ')[1])), "reverse install order");
                HhT3.Raise();
                TestContext.True(HhT3.Add(1, 2) == 3 && HhP3.PrefixHits == 1 && HhT3.Mul(2, 3) == 6 && HhT3.PingCount == 1, "nothing runs after the rollback");
                TestContext.True(HookHub.InstallLines().Skip(1).All(l => l.Contains("\trolledBack\t", StringComparison.Ordinal)), "records rolled back");
                Throws<InvalidOperationException>(() => HookHub.Patch(ModuleId.CorpseRotation, h, HookHub.Method(typeof(HhT3), nameof(HhT3.Add)), prefix: HookHub.Prefix(typeof(HhP3), nameof(HhP3.Prefix))), "no install after the rollback");
                Throws<InvalidOperationException>(() => HookHub.Begin(ModuleId.CorpseRotation), "no new transaction after the rollback");
                TestContext.Equal(0, lines.Count, "no line for a clean install and rollback: " + string.Join(" | ", lines));
            }
            finally
            {
                h.UnpatchSelf();
                HookHub.ResetForTest();
            }
        }

        public static void TestRollbackStepThatThrowsIsIncomplete(TestContext ctx)
        {
            var lines = Setup();
            var h = new Harmony("tc.test.incomplete");
            try
            {
                HookHub.Begin(ModuleId.DeadCamera);
                HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(HhT4), nameof(HhT4.Sq)), postfix: HookHub.Postfix(typeof(HhP4), nameof(HhP4.Post)));
                HookHub.AddEvent(ModuleId.DeadCamera, HookHub.Event(typeof(HhT4), nameof(HhT4.Boom)), (Action)HhP4.OnBoom);
                TestContext.True(HookHub.Commit(ModuleId.DeadCamera).Ok, "committed");
                TestContext.Equal(10, HhT4.Sq(3), "postfix runs");
                var rb = HookHub.Rollback(ModuleId.DeadCamera);
                TestContext.True(!rb.Complete && rb.Steps == 2 && rb.Done == 1, rb.Text);
                TestContext.Equal("rollback incomplete (1/2 steps; first failed: native event:TwinCells.Tests.Offline.HhT4::Boom TwinCells.Tests.Offline.HhP4::OnBoom)", rb.Text, "rollback text");
                TestContext.Equal("failed|undone", string.Join("|", rb.Order.Select(o => o.Split(' ')[0])), "every step is tried, in reverse order");
                TestContext.Equal(9, HhT4.Sq(3), "the other step still ran");
                TestContext.True(lines.Count == 1 && lines[0] == "CoopDeadCameraFix rollback step failed: native event:TwinCells.Tests.Offline.HhT4::Boom TwinCells.Tests.Offline.HhP4::OnBoom: remove refused",
                    "the failed step's line: " + string.Join(" | ", lines));
                TestContext.True(HookHub.InstallLines()[2].Contains("\trollbackFailed\t", StringComparison.Ordinal), "the record says rollbackFailed");
            }
            finally
            {
                h.UnpatchSelf();
                HookHub.ResetForTest();
            }
        }

        // a part's own uninstall through HookHub leaves no-op rollback steps; HookHub never invokes a method it is given (G-B3-6)
        public static void TestUninstallsByThePartAndNoInvoke(TestContext ctx)
        {
            Setup();
            var h = new Harmony("tc.test.uninstall");
            var h2 = new Harmony("tc.test.uninstall.self");
            try
            {
                HhP5.Invoked = 0;
                HookHub.Begin(ModuleId.Diag);
                HookHub.Patch(ModuleId.Diag, h, HookHub.Method(typeof(HhT5), nameof(HhT5.Neg)), prefix: HookHub.Prefix(typeof(HhP5), nameof(HhP5.Multi)));
                HookHub.Patch(ModuleId.Diag, h, HookHub.Method(typeof(HhT5), nameof(HhT5.Twice)), prefix: HookHub.Prefix(typeof(HhP5), nameof(HhP5.Multi)));
                HookHub.Patch(ModuleId.Diag, h2, HookHub.Method(typeof(HhT5), nameof(HhT5.Half)), prefix: HookHub.Prefix(typeof(HhP5), nameof(HhP5.Single)));
                HhT5.Neg(1); HhT5.Twice(1); HhT5.Half(4);
                TestContext.Equal(3, HhP5.Invoked, "three patches ran");
                // Harmony.Unpatch(original, patch): the multi-target method is compared, never invoked
                HookHub.Unpatch(ModuleId.Diag, h, HookHub.Method(typeof(HhT5), nameof(HhT5.Neg)), M(typeof(HhP5), nameof(HhP5.Multi)));
                TestContext.Equal(3, HhP5.Invoked, "HookHub.Unpatch did not invoke the patch method it was given");
                // Harmony.Unpatch(original, type, id) and Harmony.UnpatchSelf()
                HookHub.Unpatch(ModuleId.Diag, h, HookHub.Method(typeof(HhT5), nameof(HhT5.Twice)), HarmonyPatchType.All, h.Id);
                HookHub.Unpatch(ModuleId.Diag, h2);
                HhT5.Neg(1); HhT5.Twice(1); HhT5.Half(4);
                TestContext.Equal(3, HhP5.Invoked, "every patch is gone");
                var c = HookHub.Commit(ModuleId.Diag);
                TestContext.Equal("harmony=0 transpilers=0 hooks=0 adopted=0", c.Counts, "nothing installed at the commit");
                TestContext.True(HookHub.InstallLines().Skip(1).All(l => l.Contains("\tundone\t", StringComparison.Ordinal)), "records undone by the part");
                var rb = HookHub.Rollback(ModuleId.Diag);
                TestContext.True(rb.Complete && rb.Steps == 3 && rb.Done == 3 && rb.Order.All(o => o.StartsWith("noop ", StringComparison.Ordinal)), "no-op steps: " + string.Join(" | ", rb.Order));
            }
            finally
            {
                h.UnpatchSelf();
                h2.UnpatchSelf();
                HookHub.ResetForTest();
            }
        }

        // D-M1-22 (1): the first report of a slot inside its owner's own Patch decides; a MISMATCH or a missing report fails the
        // owner after Harmony returned; a transpiler without a reported row is refused before anything is patched
        public static void TestTranspilerSlotDecisions(TestContext ctx)
        {
            const string ns = "TwinCells.Tests.Offline.";
            var lines = Setup(
                "1\t02-DeadCamera\t" + ns + "HhP6::Tr\t" + ns + "HhT6::A(System.Int32,System.Int32)\t1\treported\t-",
                "2\t02-DeadCamera\t" + ns + "HhP6::Tr\t" + ns + "HhT6::B(System.Int32,System.Int32)\t2\treported\t-",
                "3\t09-Load\t" + ns + "HhP6::Tr\t" + ns + "HhT6::C(System.Int32,System.Int32)\t1\treported\t-");
            var h = new Harmony("tc.test.transpiler");
            var tr = HookHub.Transpiler(typeof(HhP6), nameof(HhP6.Tr));
            try
            {
                HookHub.Begin(ModuleId.DeadCamera);
                HhP6.Slot = 1; HhP6.Report = 1;
                HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(HhT6), nameof(HhT6.A)), transpiler: tr);
                TestContext.Equal("CoopDeadCameraFix transpiler 1 on " + ns + "HhT6::A(System.Int32,System.Int32): sites=1/1 ok", lines.LastOrDefault(), "the decision line");
                HhP6.Slot = 2; HhP6.Report = 1;
                var e = Throws<InvalidOperationException>(() => HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(HhT6), nameof(HhT6.B)), transpiler: tr), "a mismatch fails the Patch call");
                TestContext.True(e.Message.Contains("sites=1/2 MISMATCH", StringComparison.Ordinal), e.Message);
                TestContext.Equal("CoopDeadCameraFix transpiler 2 on " + ns + "HhT6::B(System.Int32,System.Int32): sites=1/2 MISMATCH", lines.LastOrDefault(), "the mismatch line");
                TestContext.True(Harmony.GetPatchInfo(typeof(HhT6).GetMethod(nameof(HhT6.B))!)?.Transpilers.Count == 1, "the patch stays until the rollback (after Harmony returned)");
                TestContext.True(HookHub.FailureOf(ModuleId.DeadCamera) != null, "the owner is failed");
                var c = HookHub.Commit(ModuleId.DeadCamera);
                TestContext.True(!c.Ok && c.Failure!.Contains("MISMATCH", StringComparison.Ordinal), "Commit reports the failure: " + c.Failure);
                var rb = HookHub.Rollback(ModuleId.DeadCamera);
                TestContext.True(rb.Complete && rb.Done == 2, rb.Text);
                TestContext.True(Harmony.GetPatchInfo(typeof(HhT6).GetMethod(nameof(HhT6.B))!) is var pb && (pb == null || pb.Transpilers.Count == 0), "rolled back");
                // a transpiler that does not report in its install
                HookHub.Begin(ModuleId.Load);
                HhP6.Slot = 3; HhP6.Report = -1;
                e = Throws<InvalidOperationException>(() => HookHub.Patch(ModuleId.Load, h, HookHub.Method(typeof(HhT6), nameof(HhT6.C)), transpiler: tr), "a missing report fails the Patch call");
                TestContext.Equal("CoopLoadFix transpiler 3 on " + ns + "HhT6::C(System.Int32,System.Int32): sites=none/1 MISMATCH", lines.LastOrDefault(), "the no-report line");
                TestContext.True(!HookHub.Commit(ModuleId.Load).Ok, "Load failed");
                HookHub.Rollback(ModuleId.Load);
                // a transpiler without a reported row: refused before Harmony is called
                HookHub.Begin(ModuleId.DownedAnchor);
                e = Throws<InvalidOperationException>(() => HookHub.Patch(ModuleId.DownedAnchor, h, HookHub.Method(typeof(HhT6), nameof(HhT6.E)), transpiler: tr), "no row");
                TestContext.True(e.Message.Contains("has no reported row in build/transpilers.tsv", StringComparison.Ordinal), e.Message);
                TestContext.True(Harmony.GetPatchInfo(typeof(HhT6).GetMethod(nameof(HhT6.E))!) == null, "nothing patched");
                TestContext.True(!HookHub.Commit(ModuleId.DownedAnchor).Ok, "DownedAnchor failed");
                HookHub.Rollback(ModuleId.DownedAnchor);
            }
            finally
            {
                h.UnpatchSelf();
                HookHub.ResetForTest();
            }
        }

        // D-M1-22 (2): a later report (another module's Patch re-runs the transpiler, a rollback re-runs it) is compared and logged
        public static void TestRerunIsLoggedNotDecided(TestContext ctx)
        {
            const string ns = "TwinCells.Tests.Offline.";
            var lines = Setup("7\t03-Diag\t" + ns + "HhP7::Tr\t" + ns + "HhT7::D(System.Int32,System.Int32)\t1\treported\t-");
            var a = new Harmony("tc.test.rerun.a");
            var b = new Harmony("tc.test.rerun.b");
            var d = typeof(HhT7).GetMethod(nameof(HhT7.D))!;
            try
            {
                HhP7.Report = 1;
                HookHub.Begin(ModuleId.Diag);
                HookHub.Patch(ModuleId.Diag, a, HookHub.Method(typeof(HhT7), nameof(HhT7.D)), transpiler: HookHub.Transpiler(typeof(HhP7), nameof(HhP7.Tr)));
                TestContext.True(HookHub.Commit(ModuleId.Diag).Ok, "Diag committed");
                HhP7.Report = 2;
                HookHub.Begin(ModuleId.Flint);
                HookHub.Patch(ModuleId.Flint, b, HookHub.Method(typeof(HhT7), nameof(HhT7.D)), prefix: HookHub.Prefix(typeof(HhP7), nameof(HhP7.Pre2)));
                TestContext.True(HookHub.Commit(ModuleId.Flint).Ok, "Flint is not failed by Diag's re-run");
                TestContext.Equal("CoopDiag transpiler 7 on " + ns + "HhT7::D(System.Int32,System.Int32): rerun sites=2/1", lines.LastOrDefault(), "the rerun line");
                TestContext.Equal(1, HookHub.RerunMismatch, "rerunMismatch=1");
                int before = lines.Count;
                var rb = HookHub.Rollback(ModuleId.Flint);
                TestContext.True(rb.Complete, rb.Text);
                TestContext.True(lines.Count == before && HookHub.RerunMismatch == 2, "the rollback's re-run with the same count adds no line and is counted: " + string.Join(" | ", lines.Skip(before)));
                TestContext.True(HookHub.FailureOf(ModuleId.Diag) == null && Harmony.GetPatchInfo(d)!.Transpilers.Count == 1, "Diag stays installed");
                HookHub.Rollback(ModuleId.Diag);
            }
            finally
            {
                a.UnpatchSelf();
                b.UnpatchSelf();
                HhP7.Report = 1;
                HookHub.ResetForTest();
            }
        }

        public static void TestLateInstallAndInstallsOutsideATransaction(TestContext ctx)
        {
            var lines = Setup();
            var h = new Harmony("tc.test.late");
            var target = HookHub.Method(typeof(HhT8), nameof(HhT8.G));
            var pre = HookHub.Prefix(typeof(HhP8), nameof(HhP8.Pre));
            try
            {
                Throws<InvalidOperationException>(() => HookHub.Patch(ModuleId.Network, h, target, prefix: pre), "Patch of a module that was not begun");
                TestContext.True(Harmony.GetPatchInfo(target) == null, "nothing patched");
                HookHub.Begin(ModuleId.Perf);
                Throws<InvalidOperationException>(() => HookHub.Begin(ModuleId.Revive), "one transaction at a time");
                TestContext.True(HookHub.OpenTransaction == ModuleId.Perf, "Perf is open");
                HookHub.Commit(ModuleId.Perf);
                HookHub.Begin(ModuleId.Network);
                HookHub.Commit(ModuleId.Network);
                HookHub.Patch(ModuleId.Network, h, target, prefix: pre);
                TestContext.Equal("CoopNetworkFixes late prefix TwinCells.Tests.Offline.HhT8::G(System.Int32) tc.test.late::TwinCells.Tests.Offline.HhP8::Pre", lines.LastOrDefault(), "the late line");
                TestContext.True(HookHub.InstallLines()[1].EndsWith("\tinstalled\tlate", StringComparison.Ordinal), HookHub.InstallLines()[1]);
                var rb = HookHub.Rollback(ModuleId.Network);
                TestContext.True(rb.Complete && rb.Done == 1 && (Harmony.GetPatchInfo(target)?.Prefixes.Count ?? 0) == 0, "the late install is rolled back too");
                Throws<InvalidOperationException>(() => HookHub.Patch(ModuleId.Network, h, target, prefix: pre), "no install after the rollback");
                Throws<ArgumentOutOfRangeException>(() => HookHub.Begin((ModuleId)0), "not a module");
                Throws<ArgumentException>(() => HookHub.Patch(ModuleId.Perf, h, target), "a Patch without a patch method");
            }
            finally
            {
                h.UnpatchSelf();
                HookHub.ResetForTest();
            }
        }

        public static void TestForeignOwnerSurvivesRollback(TestContext ctx)
        {
            Setup();
            var other = new Harmony("tc.test.other");
            var f = typeof(HhT9).GetMethod(nameof(HhT9.F))!;
            try
            {
                HookHub.Begin(ModuleId.SteamInvite);
                System.Threading.Tasks.Task.Run(() => other.Patch(f, prefix: new HarmonyMethod(M(typeof(HhP9), nameof(HhP9.Pre)))))
                    .GetAwaiter().GetResult();
                var c = HookHub.Commit(ModuleId.SteamInvite);
                var rb = HookHub.Rollback(ModuleId.SteamInvite);
                int left = Harmony.GetPatchInfo(f)?.Prefixes.Count(p => p.owner == other.Id) ?? 0;
                TestContext.True(c.Adopted == 0 && rb.Complete && left == 1, $"P12 adopted={c.Adopted} remaining={left}");
            }
            finally
            {
                other.UnpatchSelf();
                HookHub.ResetForTest();
            }
        }

        public static void TestAdoptionOfAnUnrecordedPatch(TestContext ctx)
        {
            var lines = Setup();
            var h = new Harmony("local.deadcells.steaminvite.parent.1");
            var f = typeof(HhT9).GetMethod(nameof(HhT9.F))!;
            try
            {
                HookHub.Begin(ModuleId.SteamInvite);
                h.Patch(f, prefix: new HarmonyMethod(M(typeof(HhP9), nameof(HhP9.Pre))));
                var c = HookHub.Commit(ModuleId.SteamInvite);
                TestContext.Equal("harmony=1 transpilers=0 hooks=0 adopted=1", c.Counts, "the unrecorded patch is adopted");
                TestContext.True(lines.Any(l => l.StartsWith($"CoopSteamInviteFix adopted prefix TwinCells.Tests.Offline.HhT9::F(System.Int32) {h.Id}::", StringComparison.Ordinal)), "the adoption line: " + string.Join(" | ", lines));
                TestContext.True(HookHub.InstallLines()[1].EndsWith("\tinstalled\tadopted", StringComparison.Ordinal), HookHub.InstallLines()[1]);
                var rb = HookHub.Rollback(ModuleId.SteamInvite);
                TestContext.True(rb.Complete && rb.Done == 1 && (Harmony.GetPatchInfo(f)?.Prefixes.Count ?? 0) == 0, "the adopted patch is rolled back");
            }
            finally
            {
                h.UnpatchSelf();
                HookHub.ResetForTest();
            }
        }

        // M1 B4b (D-M1-24): part 18's worker-made transpilers are adopted and counted as selfAsserted=<n> in the Commit line
        // when a selfAsserted row of build/transpilers.tsv names them (part folder, target key, simple Type::Method); another
        // transpiler, another target or another module is not counted, and a module without such records keeps the B3 text
        public static void TestSelfAssertedTranspilersAreCounted(TestContext ctx)
        {
            var sa = typeof(HhT13).GetMethod(nameof(HhT13.Sa))!;
            var sb = typeof(HhT13).GetMethod(nameof(HhT13.Sb))!;
            Setup("15\t18-SteamInvite\tHhSelf::Tr1\t" + K(sa) + "\t1\tselfAsserted\t-\tstand-in of a worker row");
            var h = new Harmony("local.deadcells.steaminvite.parent.1");
            try
            {
                HookHub.Begin(ModuleId.SteamInvite);
                h.Patch(sa, prefix: new HarmonyMethod(M(typeof(HhSelf), nameof(HhSelf.Pre))), transpiler: new HarmonyMethod(M(typeof(HhSelf), nameof(HhSelf.Tr1))));
                h.Patch(sa, transpiler: new HarmonyMethod(M(typeof(HhSelf), nameof(HhSelf.Tr2))));
                h.Patch(sb, transpiler: new HarmonyMethod(M(typeof(HhSelf), nameof(HhSelf.Tr1))));
                var c = HookHub.Commit(ModuleId.SteamInvite);
                TestContext.Equal(1, c.SelfAsserted, "one transpiler record is a selfAsserted row (Tr1 on Sa)");
                TestContext.Equal("harmony=4 transpilers=3 selfAsserted=1 hooks=0 adopted=4", c.Counts, "the Commit line of part 18");
                var rb = HookHub.Rollback(ModuleId.SteamInvite);
                TestContext.True(rb.Complete && rb.Done == 4, "the adopted records roll back: " + rb.Text);
                TestContext.True((Harmony.GetPatchInfo(sa)?.Transpilers.Count ?? 0) == 0 && (Harmony.GetPatchInfo(sb)?.Transpilers.Count ?? 0) == 0, "no transpiler left");

                // the same record shape in another module is not part 18's row
                HookHub.Begin(ModuleId.Shrine);
                h.Patch(sa, transpiler: new HarmonyMethod(M(typeof(HhSelf), nameof(HhSelf.Tr1))));
                var other = HookHub.Commit(ModuleId.Shrine);
                TestContext.Equal("harmony=0 transpilers=0 hooks=0 adopted=0", other.Counts, "another module cannot adopt the worker");
                TestContext.True(HookHub.Rollback(ModuleId.Shrine).Complete, "rolled back");
                TestContext.Equal(1, Harmony.GetPatchInfo(sa)!.Transpilers.Count, "worker still installed");
            }
            finally
            {
                h.UnpatchSelf();
                HookHub.ResetForTest();
            }
        }

        // 1.4 item 7: one module removes another module's native handler (PlayerTint takes over CSF's draw hook)
        public static void TestTakeoverOfAnotherModulesHandler(TestContext ctx)
        {
            var lines = Setup();
            try
            {
                HhT10.Calls = 0;
                var ev = HookHub.Event(typeof(HhT10), nameof(HhT10.Draw));
                Action handler = HhP10.OnDraw;
                HookHub.Begin(ModuleId.SyncFixes);
                HookHub.AddEvent(ModuleId.SyncFixes, ev, handler);
                HookHub.Commit(ModuleId.SyncFixes);
                HookHub.Begin(ModuleId.Frame);
                HookHub.Remove(ModuleId.Frame, ev, handler);
                HookHub.Commit(ModuleId.Frame);
                HhT10.Raise();
                TestContext.Equal(0, HhT10.Calls, "the handler was removed");
                TestContext.Equal("CoopFrameFix removed CoopSyncFixes's native event:TwinCells.Tests.Offline.HhT10::Draw TwinCells.Tests.Offline.HhP10::OnDraw (takeover)", lines.LastOrDefault(), "the takeover line");
                var rb = HookHub.Rollback(ModuleId.SyncFixes);
                TestContext.True(rb.Complete && rb.Done == 1 && rb.Order.Single().StartsWith("noop ", StringComparison.Ordinal), "CSF's rollback treats the removed handler as done");
                TestContext.True(HookHub.InstallLines()[1].Contains("\ttakenOver\t", StringComparison.Ordinal), HookHub.InstallLines()[1]);
                HookHub.Remove(ModuleId.Frame, ev, handler);
                TestContext.Equal(0, HhT10.Calls, "removing an absent handler is a no-op");
            }
            finally { HookHub.ResetForTest(); }
        }

        // D-M1-03 and gap G2-B3-1 item 4: HookHub binds the per-target sub-slots and marks the installed counter cells
        public static void TestCountersAreBoundAndMarkedInstalled(TestContext ctx)
        {
            const string ns = "TwinCells.Tests.Offline.";
            Setup();
            var h = new Harmony("tc.test.counters");
            try
            {
                var layout = PatchCounterLayout.Parse(new[]
                {
                    "1\t0\t02-DeadCamera\tdirect\t" + ns + "HhP11::Before\t-",
                    "1\t1\t02-DeadCamera\tprefix\t" + ns + "HhP11::Before\t" + ns + "HhT11::X()",
                    "1\t2\t02-DeadCamera\tprefix\t" + ns + "HhP11::Before\t" + ns + "HhT11::Y()",
                    "2\t-\t02-DeadCamera\tprobe\t" + ns + "HhP11::OnEv\tevent:" + ns + "HhT11::Ev",
                });
                PatchCounters.Configure(layout, false);
                HookHub.Begin(ModuleId.DeadCamera);
                HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(HhT11), nameof(HhT11.X)), prefix: HookHub.Prefix(typeof(HhP11), nameof(HhP11.Before)));
                HookHub.Patch(ModuleId.DeadCamera, h, HookHub.Method(typeof(HhT11), nameof(HhT11.Y)), prefix: HookHub.Prefix(typeof(HhP11), nameof(HhP11.Before)));
                HookHub.AddEvent(ModuleId.DeadCamera, HookHub.Event(typeof(HhT11), nameof(HhT11.Ev)), (Action)HhP11.OnEv);
                HookHub.Commit(ModuleId.DeadCamera);
                HhT11.X(); HhT11.Y(); HhT11.Y(); HhT11.Raise();
                TestContext.Equal("1,2,0,1", string.Join(",", PatchCounters.Read(1, 1), PatchCounters.Read(1, 2), PatchCounters.Read(1, PatchCounters.Unmatched), PatchCounters.Read(2, PatchCounters.Single)),
                    "each target counted in its sub-slot (bound by HookHub), the probe in its cell");
                TestContext.True(PatchCounters.IsInstalled(1, 1) && PatchCounters.IsInstalled(1, 2) && PatchCounters.IsInstalled(2, PatchCounters.Single) && !PatchCounters.IsInstalled(1, 0), "installed cells");
                TestContext.True(HookHub.InstallLines()[1].Contains("\tCoopDeadCameraFix/prefix/" + ns + "HhT11::X()/" + ns + "HhP11::Before\t", StringComparison.Ordinal), "the counter key in the install list: " + HookHub.InstallLines()[1]);
                HookHub.Rollback(ModuleId.DeadCamera);
                TestContext.True(PatchCounters.InstalledKeys().Count == 0, "no installed cell after the rollback");
            }
            finally
            {
                h.UnpatchSelf();
                PatchCounters.Configure(PatchCounterLayout.Empty, false);
                HookHub.ResetForTest();
            }
        }

        // gap G-B3-8: the reverse-patch route
        public static void TestReversePatchRoute(TestContext ctx)
        {
            Setup();
            try
            {
                HookHub.Begin(ModuleId.Opt);
                var copy = HookHub.ReversePatch(ModuleId.Opt, HookHub.Method(typeof(HhT12), nameof(HhT12.Triple)), HookHub.Method(typeof(HhP12), nameof(HhP12.Stub)));
                TestContext.True(copy != null, "Harmony's copy");
                TestContext.Equal(6, HhP12.Stub(2), "the stand-in now runs the original's body");
                var c = HookHub.Commit(ModuleId.Opt);
                TestContext.True(c.Ok && c.Reverse == 1 && c.Harmony == 0, "one reverse record");
                TestContext.True(HookHub.InstallLines()[1].StartsWith("20\tCoopOpt\treverse\t-\tTwinCells.Tests.Offline.HhT12::Triple(System.Int32)\tTwinCells.Tests.Offline.HhP12::Stub\t", StringComparison.Ordinal), HookHub.InstallLines()[1]);
                var rb = HookHub.Rollback(ModuleId.Opt);
                TestContext.True(rb.Complete && rb.Done == 1 && rb.Order.Single().StartsWith("noop reverse ", StringComparison.Ordinal), "a no-op rollback step");
                Throws<ArgumentException>(() => HookHub.ReversePatch(ModuleId.Opt, HookHub.Method(typeof(HhT12), nameof(HhT12.Triple)), typeof(HhDesign).GetConstructor(Type.EmptyTypes)!), "a constructor stand-in");
            }
            finally { HookHub.ResetForTest(); }
        }

        public static void TestReportsNeverThrow(TestContext ctx)
        {
            var lines = Setup();
            HookHub.Matched(999, 3);
            HookHub.Matched(4);
            TestContext.Equal("transpiler report for unknown slot 999: sites=3 (ignored)|transpiler report without a slot: sites=4 (ignored; the build inserts the slot)", string.Join("|", lines), "the two lines");
            HookHub.ResetForTest();
            HookHub.Configure(new TranspilerRow[0], _ => throw new Exception("sink"));
            HookHub.Matched(1, 1);
            HookHub.Matched(1);
            HookHub.ResetForTest();
        }

        // gaps G-B3-4 and G-B2-2: the public surface is build/hookhub-api.tsv; the uninstalls keep G-PARITY's shapes; every
        // public member that takes a ModuleId is a listed install, uninstall or reverse member (own module) or ModuleTable's
        public static void TestSurfaceIsTheReviewedShapes(TestContext ctx)
        {
            static string Sig(MethodInfo m) => m.Name + "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType.FullName)) + ")";
            var pub = typeof(HookHub).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
            var api = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var l in File.ReadAllLines(Path.Combine(ctx.Need("RepoRoot"), "build", "hookhub-api.tsv")))
            {
                if (l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal)) continue;
                var c = l.Split('\t');
                api[c[0]] = c[1];
            }

            foreach (var kv in api)
                TestContext.True(pub.Any(m => m.Name == kv.Key), "hookhub-api.tsv member " + kv.Key + " is a public HookHub method");
            const string MId = "TwinCells.Platform.ModuleId", H = "HarmonyLib.Harmony", MB = "System.Reflection.MethodBase", HM = "HarmonyLib.HarmonyMethod";
            var expected = new[]
            {
                "AddEvent(" + MId + ",System.Reflection.EventInfo,System.Delegate," + MB + ")",
                "Matched(System.Int32)", "Matched(System.Int32,System.Int32)", "Matched(System.Int32,System.Int32," + MB + ")",   // M1 B7a (gap G3-P-4): the report of a transpiler with a row per target
                "Patch(" + MId + "," + H + "," + MB + "," + HM + "," + HM + "," + HM + "," + HM + ")",
                "Remove(" + MId + ",System.Reflection.EventInfo,System.Delegate)",
                "ReversePatch(" + MId + "," + MB + "," + MB + ")",
                "Unpatch(" + MId + "," + H + ")",
                "Unpatch(" + MId + "," + H + "," + MB + ",HarmonyLib.HarmonyPatchType,System.String)",
                "Unpatch(" + MId + "," + H + "," + MB + ",System.Reflection.MethodInfo)",
            };
            TestContext.SameItems(expected, pub.Where(m => api.TryGetValue(m.Name, out var role) && role != "target" && role != "event" && role != "patch").Select(Sig), "install, uninstall, report and reverse members");
            var patch = pub.Single(m => m.Name == "Patch");
            TestContext.Equal("module,harmony,target,prefix,postfix,transpiler,finalizer", string.Join(",", patch.GetParameters().Select(p => p.Name)), "Patch parameter names (the parts pass finds the HarmonyMethods by name)");
            // G-PARITY UnpatchArguments: the C overload is (ModuleId, Harmony) + the parameters of the Harmony member it replaces
            foreach (var (r, c) in new[] { ("UnpatchSelf()", "Unpatch(" + MId + "," + H + ")"), ("Unpatch(" + MB + ",HarmonyLib.HarmonyPatchType,System.String)", "Unpatch(" + MId + "," + H + "," + MB + ",HarmonyLib.HarmonyPatchType,System.String)"),
                                               ("Unpatch(" + MB + ",System.Reflection.MethodInfo)", "Unpatch(" + MId + "," + H + "," + MB + ",System.Reflection.MethodInfo)") })
            {
                TestContext.True(typeof(Harmony).GetMethods(BindingFlags.Public | BindingFlags.Instance).Any(m => Sig(m) == r), "Harmony has " + r);
                TestContext.True(pub.Any(m => Sig(m) == c), "HookHub has " + c);
            }

            var designators = new[] { "Method", "Ctor", "Getter", "Setter", "Explicit", "Dccm", "Nested", "Event", "Prefix", "Postfix", "Finalizer", "Transpiler" };
            foreach (var d in designators)
                TestContext.True(pub.Where(m => m.Name == d).All(m => m.ReturnType != typeof(void)), d + " returns its member");
            // G-B2-2: who takes a ModuleId
            var takers = typeof(HookHub).Assembly.GetTypes().Where(t => t.Namespace == "TwinCells.Platform" && t.IsPublic)
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => (t, m)))
                .Where(x => x.m.GetParameters().Any(p => p.ParameterType == typeof(ModuleId))).Select(x => x.t.Name + "." + x.m.Name).Distinct().OrderBy(x => x, StringComparer.Ordinal);
            // M1 B3b: ModuleHost.Present and StateOf (queries about any module: no part API in B3, so no G-PARITY row explains a
            // call to them; the transitional and typed cross-part reads of B8-B10 add their own reviewed rows). M1 B8a (D-M1-17):
            // ModuleHost.TypeIfPresent, the transitional query (G-PARITY TRANSITIONAL and FIND pair it through parity-rules.tsv
            // rows; B10 deletes it). M1 B10b: deleted (the parts read CoopSyncFixes typed: Present(id) ? typeof(T) : null)
            TestContext.Equal("HookHub.AddEvent,HookHub.Patch,HookHub.Remove,HookHub.ReversePatch,HookHub.Unpatch,ModuleHost.Present,ModuleHost.StateOf,ModuleTable.IsDefined,ModuleTable.Row", string.Join(",", takers),
                "public members with a ModuleId (HookHub's take the part's own module, G-PARITY ModuleIdArguments; ModuleTable's and ModuleHost's are no part API and stay unexplained there)");
            foreach (var n in new[] { "AddEvent", "Patch", "Remove", "ReversePatch", "Unpatch" })
                TestContext.True(api.TryGetValue(n, out var role) && (role == "install" || role == "install-native" || role == "uninstall" || role == "uninstall-native" || role == "reverse"), n + " has an install, uninstall or reverse row");
            TestContext.True(pub.All(m => m.Name != "Begin" && m.Name != "Commit" && m.Name != "Rollback" && m.Name != "Configure"), "the transaction members are not public (ModuleHost only)");
        }

        // NET13 AUD4: ModuleHost prints the experiments line right after the switch notes, and only when one is set.
        public static void TestExperimentsLineAtInstall(TestContext ctx)
        {
            string[] Lines(params (string Name, string Value)[] env)
            {
                var sink = new ListModuleLogSink();
                try
                {
                    ModuleHost.InstallForTest(ModuleTable.Rows, Array.Empty<ModuleId>(), sink, new TestOverrides
                    {
                        Environment = name => env.FirstOrDefault(x => x.Name == name).Value
                    });
                }
                finally { ModuleHost.ResetForTest(); }
                return sink.Lines.ToArray();
            }

            var set = Lines(("TC_PLAYOUT_VARIANT", "b"), ("TC_SEND_COALESCE", "1"), ("COOP_QA_OPT_T3_SYMBOLIC", "1"));
            TestContext.Equal("[TwinCells.Modules] COOP_QA_OPT_T3_SYMBOLIC=1 ignored (retired)", set[1], "notes first");
            TestContext.Equal("[TwinCells.Modules] experiments: TC_PLAYOUT_VARIANT=A (b ignored) TC_SEND_COALESCE=1", set[2], "then one experiments line");
            TestContext.True(!Lines().Any(l => l.Contains("experiments:", StringComparison.Ordinal)), "a player start prints none");
        }
    }
}
