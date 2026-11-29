// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Minimal offline test kit (no test framework, no NuGet): tests/offline/Run-OfflineTests.ps1 compiles the pure src/
// files together with tests/offline/*.cs in memory (pwsh 7 Roslyn) and calls TestRunner.Run. Every public static method
// named Test* with one TestContext parameter in a class of this namespace is a test.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace TwinCells.Tests.Offline
{
    public sealed class TestFailure : Exception
    {
        public TestFailure(string message) : base(message) { }
    }

    public sealed class TestSkipped : Exception
    {
        public TestSkipped(string message) : base(message) { }
    }

    public sealed class TestContext
    {
        public TestContext(IReadOnlyDictionary<string, string> settings) { Settings = settings; }

        /// <summary>Paths handed in by the runner (FixtureDir, RefDir, GameProxy, MemberList, AuditModsDir, RepoRoot).</summary>
        public IReadOnlyDictionary<string, string> Settings { get; }

        /// <summary>The context of the test that runs now (set by TestRunner before each test), for sample helpers that
        /// read repository files (M1 B1 review round 3: the reviewed G-PARITY and parts-pass lists).</summary>
        public static TestContext Current { get; internal set; }

        public List<string> Notes { get; } = new List<string>();

        public string Need(string key)
        {
            if (!Settings.TryGetValue(key, out var v) || string.IsNullOrEmpty(v))
                throw new TestSkipped("setting " + key + " not given");
            return v;
        }

        public void Note(string text) => Notes.Add(text);

        public static void True(bool condition, string what)
        {
            if (!condition)
                throw new TestFailure(what);
        }

        public static void Equal<T>(T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new TestFailure(what + ": expected <" + expected + "> but got <" + actual + ">");
        }

        public static void SameItems(IEnumerable<string> expected, IEnumerable<string> actual, string what)
        {
            var e = expected.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var a = actual.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (!e.SequenceEqual(a, StringComparer.Ordinal))
                throw new TestFailure(what + ": expected [" + string.Join(", ", e) + "] but got [" + string.Join(", ", a) + "]");
        }
    }

    public static class TestRunner
    {
        /// <summary>Runs every test; returns one line per test ("PASS name", "FAIL name: why", "SKIP name: why").</summary>
        public static List<string> Run(Assembly assembly, IReadOnlyDictionary<string, string> settings)
        {
            var lines = new List<string>();
            var tests = assembly.GetTypes()
                .Where(t => t.Namespace == typeof(TestRunner).Namespace && t.IsClass && t.IsAbstract && t.IsSealed)
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .Where(m => m.Name.StartsWith("Test", StringComparison.Ordinal) && m.GetParameters().Length == 1 &&
                            m.GetParameters()[0].ParameterType == typeof(TestContext))
                .OrderBy(m => m.DeclaringType!.Name + "." + m.Name, StringComparer.Ordinal)
                .ToList();
            foreach (var test in tests)
            {
                var name = test.DeclaringType!.Name + "." + test.Name;
                var context = new TestContext(settings);
                TestContext.Current = context;
                try
                {
                    test.Invoke(null, new object[] { context });
                    lines.Add("PASS " + name + (context.Notes.Count > 0 ? "  [" + string.Join("; ", context.Notes) + "]" : ""));
                }
                catch (TargetInvocationException ex) when (ex.InnerException is TestSkipped skipped)
                {
                    lines.Add("SKIP " + name + ": " + skipped.Message);
                }
                catch (TargetInvocationException ex)
                {
                    var inner = ex.InnerException ?? ex;
                    lines.Add("FAIL " + name + ": " + (inner is TestFailure ? inner.Message : inner.ToString()));
                }
            }

            return lines;
        }
    }
}
