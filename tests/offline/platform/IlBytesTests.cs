// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Offline tests of src/Platform/IlBytes.cs (M1 B2a; migration design D-M1-07): on methods of the framework assemblies this
// process loaded from files, IlBytes.Get returns exactly the bytes the runtime's own reflection returns (the oracle below;
// this test assembly is not part of TwinCells.dll, so gate G6's rule R4 does not apply to it), null exactly where the
// runtime has no body, the same metadata tokens (resolvable in the method's module), and it refuses a method without an
// assembly file (in-memory assembly, DynamicMethod).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.RegularExpressions;
using TwinCells.Platform;

namespace TwinCells.Tests.Offline
{
    public static class IlBytesTests
    {
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        // the runtime's own body bytes (the reflection call D-M1-07 replaces in the product)
        private static byte[]? Oracle(MethodBase m) => m.GetMethodBody()?.GetILAsByteArray();

        private static IEnumerable<MethodBase> Known()
        {
            yield return typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static).First(m => m.Name == "Where" && m.GetParameters()[1].ParameterType.GetGenericArguments().Length == 2);
            yield return typeof(Enumerable).GetMethod("Range")!;
            yield return typeof(List<int>).GetMethod("Add")!;
            yield return typeof(List<string>).GetConstructor(Type.EmptyTypes)!;
            yield return typeof(Dictionary<string, int>).GetMethod("TryGetValue")!;
            yield return typeof(StringBuilder).GetProperty("Length")!.GetGetMethod()!;
            yield return typeof(Regex).GetMethod("IsMatch", new[] { typeof(string), typeof(string) })!;
            yield return typeof(Regex).TypeInitializer ?? (MethodBase)typeof(Regex).GetMethod("Escape")!;
            yield return typeof(Path).GetMethod("Combine", new[] { typeof(string), typeof(string) })!;
            yield return typeof(string).GetMethod("Join", new[] { typeof(string), typeof(IEnumerable<string>) })!;
            // a generic method instantiated: its token is the definition's
            yield return typeof(Enumerable).GetMethod("Empty")!.MakeGenericMethod(typeof(int));
        }

        public static void TestSameBytesAsTheRuntime(TestContext ctx)
        {
            int n = 0;
            foreach (var m in Known())
            {
                TestContext.True(!string.IsNullOrEmpty(m.Module.Assembly.Location), m.DeclaringType + "::" + m.Name + " comes from a file");
                var want = Oracle(m);
                var got = IlBytes.Get(m);
                TestContext.True(want != null && got != null && want.SequenceEqual(got), "IL of " + m.DeclaringType + "::" + m.Name + " (" + (got?.Length ?? -1) + " vs " + (want?.Length ?? -1) + " bytes)");
                n++;
            }

            // a whole type: every declared method and constructor with a body, and every one without
            int bodies = 0, none = 0;
            foreach (var m in typeof(Regex).GetMethods(All).Cast<MethodBase>().Concat(typeof(Regex).GetConstructors(All)).Concat(typeof(Stream).GetMethods(All)).Concat(typeof(object).GetMethods(All)))
            {
                if (m.IsGenericMethodDefinition && m.GetMethodBody() == null)
                    continue;
                var want = Oracle(m);
                var got = IlBytes.Get(m);
                if (want == null)
                {
                    TestContext.True(got == null, "no body for " + m.DeclaringType + "::" + m.Name + " (abstract, extern or runtime)");
                    none++;
                }
                else
                {
                    TestContext.True(got != null && want.SequenceEqual(got), "IL of " + m.DeclaringType + "::" + m.Name);
                    bodies++;
                }
            }

            TestContext.True(bodies > 20 && none > 0, "bodies=" + bodies + " without=" + none);
            ctx.Note("methods=" + (n + bodies + none) + " bodies=" + (n + bodies) + " noBody=" + none);
        }

        public static void TestTokensResolveInTheModule(TestContext ctx)
        {
            // call (0x28) / callvirt (0x6F) / newobj (0x73) operands of a known body are tokens of the method's own module
            var m = typeof(Regex).GetMethod("IsMatch", new[] { typeof(string), typeof(string) })!;
            var il = IlBytes.Get(m)!;
            int resolved = 0;
            for (int i = 0; i + 4 < il.Length; i++)
            {
                if (il[i] != 0x28 && il[i] != 0x6F && il[i] != 0x73)
                    continue;
                int token = BitConverter.ToInt32(il, i + 1);
                int table = token >> 24;
                if (table != 0x06 && table != 0x0A && table != 0x2B)
                    continue;
                try
                {
                    if (m.Module.ResolveMember(token) is MethodBase) resolved++;
                }
                catch (Exception)
                {
                    // a byte that only looks like a call opcode inside another operand
                }
            }

            TestContext.True(resolved > 0, "at least one call operand resolves as a method of " + m.Module.Name + " (resolved=" + resolved + ")");
        }

        public static void TestRefusesMethodsWithoutFile(TestContext ctx)
        {
            var inMemory = typeof(IlBytesTests).GetMethod(nameof(TestRefusesMethodsWithoutFile))!;
            TestContext.True(string.IsNullOrEmpty(inMemory.Module.Assembly.Location), "this test assembly was loaded from bytes");
            bool threw = false;
            try { IlBytes.Get(inMemory); } catch (InvalidOperationException e) { threw = e.Message.Contains("without a file", StringComparison.Ordinal); }
            TestContext.True(threw, "a method of an in-memory assembly is refused");
            var dm = new DynamicMethod("x", typeof(int), Type.EmptyTypes);
            var g = dm.GetILGenerator();
            g.Emit(OpCodes.Ldc_I4_1);
            g.Emit(OpCodes.Ret);
            threw = false;
            try { IlBytes.Get(dm); } catch (InvalidOperationException e) { threw = e.Message.Contains("DynamicMethod", StringComparison.Ordinal); }
            TestContext.True(threw, "a DynamicMethod is refused");
            threw = false;
            try { IlBytes.Get(null!); } catch (ArgumentNullException) { threw = true; }
            TestContext.True(threw, "null is refused");
        }

        // B2 review round 1 (two mutants survived: no MVID check of the file, a cache that ignores the MVID): an assembly
        // loaded from a file of TempDir, the file then replaced by another build. Needs the TempDir setting (Run-OfflineTests
        // -LogDir, G9 -ReportDir); the files stay there (a loaded file cannot be deleted).
        public static void TestRefusesAReplacedFile(TestContext ctx)
        {
            var dir = Path.Combine(ctx.Need("TempDir"), "ilbytes-mvid-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var refs = Directory.GetFiles(ctx.Need("RefPackDir"), "*.dll").OrderBy(x => x, StringComparer.Ordinal)
                .Select(f => (Microsoft.CodeAnalysis.MetadataReference)Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(f)).ToList();
            byte[] Build(int value)
            {
                var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("public static class MvidProbe { public static int Value() { return " + value + "; } }");
                var comp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("IlBytesMvidProbe", new[] { tree }, refs,
                    new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary).WithDeterministic(true));
                using var ms = new MemoryStream();
                var r = comp.Emit(ms);
                TestContext.True(r.Success, "probe assembly " + value + " compiles");
                return ms.ToArray();
            }

            var path = Path.Combine(dir, "IlBytesMvidProbe.dll");
            File.WriteAllBytes(path, Build(1));
            string Refusal(MethodBase m) { try { IlBytes.Get(m); return "read"; } catch (InvalidOperationException e) { return e.Message; } }
            var second = new System.Runtime.Loader.AssemblyLoadContext("ilbytes-mvid-2", isCollectible: true);
            try
            {
                IlBytes.Clear();
                // build 1 is read (and cached), then its context is unloaded: the runtime caches a mapped image by path, so a
                // second build at the same path loads only once the first one is gone
                var weak = ReadFirstBuild(path, out Guid mvid1);
                for (int i = 0; i < 50 && weak.IsAlive; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); System.Threading.Thread.Sleep(20); }
                TestContext.True(!weak.IsAlive, "the context of build 1 unloaded");
                File.Delete(path);
                File.WriteAllBytes(path, Build(2));
                var m2 = second.LoadFromAssemblyPath(path).GetType("MvidProbe", true)!.GetMethod("Value")!;
                TestContext.True(mvid1 != m2.Module.ModuleVersionId && string.Equals(path, m2.Module.FullyQualifiedName, StringComparison.OrdinalIgnoreCase),
                    "two builds loaded from one path (" + mvid1 + "; " + m2.Module.ModuleVersionId + " " + m2.Module.FullyQualifiedName + ")");
                var cached = Refusal(m2);
                TestContext.True(cached.Contains("is another build", StringComparison.Ordinal), "the cached image of build 1 is not used for build 2: " + cached);
                IlBytes.Clear();
                TestContext.True(IlBytes.Get(m2)!.SequenceEqual(Oracle(m2)!), "build 2 reads its own file");
                // the loaded file replaced on disk (moved aside, as an update replaces a file in use) by build 1
                File.Move(path, path + ".loaded");
                File.WriteAllBytes(path, Build(1));
                IlBytes.Clear();
                var replaced = Refusal(m2);
                TestContext.True(replaced.Contains("(MVID differs)", StringComparison.Ordinal), "build 2's method, its file replaced: " + replaced);
            }
            finally
            {
                IlBytes.Clear();
                second.Unload();
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static WeakReference ReadFirstBuild(string path, out Guid mvid)
        {
            var first = new System.Runtime.Loader.AssemblyLoadContext("ilbytes-mvid-1", isCollectible: true);
            var m1 = first.LoadFromAssemblyPath(path).GetType("MvidProbe", true)!.GetMethod("Value")!;
            TestContext.True(IlBytes.Get(m1)!.SequenceEqual(Oracle(m1)!), "build 1 is read from its file");
            mvid = m1.Module.ModuleVersionId;
            first.Unload();
            return new WeakReference(first, trackResurrection: true);
        }

        public static void TestCacheAndClear(TestContext ctx)
        {
            var m = typeof(Enumerable).GetMethod("Range")!;
            var a = IlBytes.Get(m)!;
            var b = IlBytes.Get(m)!;
            TestContext.True(!ReferenceEquals(a, b) && a.SequenceEqual(b), "each call returns its own copy of the same bytes");
            a[0] ^= 0xFF;
            TestContext.True(IlBytes.Get(m)!.SequenceEqual(b), "a caller's change does not reach the cache");
            IlBytes.Clear();
            TestContext.True(IlBytes.Get(m)!.SequenceEqual(b), "the same bytes after Clear");
            IlBytes.Clear();
        }
    }
}
