// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Offline tests of src/Platform/PatchCounters.cs (M1 B2a; migration design D-M1-03, 1.4 item 10): the layout accepts exactly
// the build/patch-methods.tsv form of build/lib/PartsPass.cs (single-use slots, multi-target slots with "0 direct" and
// subs 1..n) and refuses every other form; slot and sub-slot isolation; the direct and unmatched cells; the disabled flag;
// determinism of the snapshot, the delta lines and the table; exact counts under concurrency; the two Hit signatures that
// the parts pass inserts and G-PARITY's COUNTER class pins. The round trip runs the REAL parts pass on sample parts
// compiled with the REAL src/Platform and src/Diagnostics files, loads the rewritten code and counts its calls.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TwinCells.Build;
using TwinCells.Platform;

namespace TwinCells.Tests.Offline
{
    public static class PatchCountersTests
    {
        // The lines tests/offline/partspass/PartsPassTests.cs pins for its Basic and Multi samples (one part each).
        private static readonly string[] BasicLines =
        {
            "1\t-\t01-CorpseRotation\tpostfix\tCorpsePatch::AfterBar\tLegacy.Target::Bar()",
            "2\t-\t01-CorpseRotation\tprefix\tCorpsePatch::BeforeQux\tLegacy.Target::Qux()",
        };

        private static readonly string[] MultiLines =
        {
            "1\t0\t02-DeadCamera\tdirect\tCameraPatch::Before\t-",
            "1\t1\t02-DeadCamera\tprefix\tCameraPatch::Before\tLegacy.Target::Foo(System.Int32)",
            "1\t2\t02-DeadCamera\tprefix\tCameraPatch::Before\tLegacy.Target::Foo(System.String)",
            "2\t0\t02-DeadCamera\tdirect\tCameraPatch::Reuse\t-",
            "2\t1\t02-DeadCamera\tpostfix\tCameraPatch::Reuse\tLegacy.Target::Bar()",
            "2\t2\t02-DeadCamera\tpostfix\tCameraPatch::Reuse\tLegacy.Target::Baz()",
        };

        // the two in one layout (slot numbers continue: part order, then method key)
        private static readonly string[] Combined =
        {
            "1\t-\t01-CorpseRotation\tpostfix\tCorpsePatch::AfterBar\tLegacy.Target::Bar()",
            "2\t-\t01-CorpseRotation\tprefix\tCorpsePatch::BeforeQux\tLegacy.Target::Qux()",
            "3\t0\t02-DeadCamera\tdirect\tCameraPatch::Before\t-",
            "3\t1\t02-DeadCamera\tprefix\tCameraPatch::Before\tLegacy.Target::Foo(System.Int32)",
            "3\t2\t02-DeadCamera\tprefix\tCameraPatch::Before\tLegacy.Target::Foo(System.String)",
            "4\t0\t02-DeadCamera\tdirect\tCameraPatch::Reuse\t-",
            "4\t1\t02-DeadCamera\tpostfix\tCameraPatch::Reuse\tLegacy.Target::Bar()",
            "4\t2\t02-DeadCamera\tpostfix\tCameraPatch::Reuse\tLegacy.Target::Baz()",
        };

        private sealed class Target
        {
            public void Foo(int x) { }
            public void Foo(string s) { }
            public static int Bar() => 1;
            public static void Baz() { }
        }

        private static MethodBase M(string name, params Type[] args) =>
            typeof(Target).GetMethod(name, BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance, null, args, null)!;

        private static PatchCounterLayout Layout(params string[] lines) => PatchCounterLayout.Parse(lines);

        public static void TestLayoutAcceptsThePartsPassForm(TestContext ctx)
        {
            var b = Layout(BasicLines);
            TestContext.True(b.SlotCount == 2 && !b.IsMultiTarget(1) && !b.IsMultiTarget(2) && b.TargetCount(1) == 0, "single-use slots");
            TestContext.Equal("CoopCorpseRotationFix/postfix/Legacy.Target::Bar()/CorpsePatch::AfterBar|CoopCorpseRotationFix/prefix/Legacy.Target::Qux()/CorpsePatch::BeforeQux",
                string.Join("|", b.Keys.Select(k => k.Key)), "keys <Part>/<kind>/<target>/<method> with the Alpha2 part name");
            var m = Layout(MultiLines);
            TestContext.True(m.SlotCount == 2 && m.IsMultiTarget(1) && m.IsMultiTarget(2) && m.TargetCount(1) == 2 && m.TargetCount(2) == 2, "multi-target slots");
            TestContext.Equal("1/0/direct,1/1/prefix,1/2/prefix,1/-2/unmatched,2/0/direct,2/1/postfix,2/2/postfix,2/-2/unmatched",
                string.Join(",", m.Keys.Select(k => k.Slot + "/" + k.Sub + "/" + k.Kind)), "one cell per sub plus the unmatched cell");
            TestContext.Equal(2, m.SubOf(1, "Legacy.Target::Foo(System.String)"), "SubOf");
            TestContext.Equal(PatchCounters.Unmatched, m.SubOf(1, "Legacy.Target::Bar()"), "SubOf of another slot's target");
            TestContext.Equal("CoopDeadCameraFix/direct/-/CameraPatch::Before", m.Keys[0].Key, "direct key");
            var c = Layout(new[] { "# Gate G-PATCH header", "", "# columns: slot<TAB>sub<TAB>part<TAB>kind<TAB>method<TAB>target" }.Concat(Combined).Concat(new[] { "" }).ToArray());
            TestContext.Equal(4, c.SlotCount, "comment and blank lines are skipped");
            TestContext.Equal(0, PatchCounterLayout.Empty.SlotCount, "the empty layout");
            var probe = Layout("1\t-\t14-Revive\tprobe\tReviveDamageBoundary::Invoke\tdc.Hook_Entity::applyAttackResult", "2\t-\t14-Revive\thelper\tX::H\tY::T()");
            TestContext.Equal("CoopReviveFix/probe/dc.Hook_Entity::applyAttackResult/ReviveDamageBoundary::Invoke", probe.Keys[0].Key, "a native probe and a transpiler helper are single-use kinds");
        }

        public static void TestLayoutRefusesOtherForms(TestContext ctx)
        {
            var bad = new Dictionary<string, string[]>
            {
                ["five columns"] = new[] { "1\t-\t01-CorpseRotation\tpostfix\tCorpsePatch::AfterBar" },
                ["slot 0"] = new[] { "0\t-\t01-CorpseRotation\tpostfix\tA::B\tT::M()" },
                ["slot gap"] = new[] { "1\t-\t01-CorpseRotation\tpostfix\tA::B\tT::M()", "3\t-\t01-CorpseRotation\tpostfix\tA::C\tT::M()" },
                ["slot back"] = new[] { "1\t-\t01-CorpseRotation\tpostfix\tA::B\tT::M()", "2\t-\t01-CorpseRotation\tpostfix\tA::C\tT::M()", "1\t-\t01-CorpseRotation\tpostfix\tA::D\tT::M()" },
                ["two single lines"] = new[] { "1\t-\t01-CorpseRotation\tpostfix\tA::B\tT::M()", "1\t-\t01-CorpseRotation\tprefix\tA::B\tT::N()" },
                ["single direct"] = new[] { "1\t-\t01-CorpseRotation\tdirect\tA::B\t-" },
                ["single without target"] = new[] { "1\t-\t01-CorpseRotation\tpostfix\tA::B\t-" },
                ["unknown kind"] = new[] { "1\t-\t01-CorpseRotation\treverse\tA::B\tT::M()" },
                ["no direct line"] = new[] { "1\t1\t02-DeadCamera\tprefix\tA::B\tT::M()", "1\t2\t02-DeadCamera\tprefix\tA::B\tT::N()" },
                ["one target"] = new[] { "1\t0\t02-DeadCamera\tdirect\tA::B\t-", "1\t1\t02-DeadCamera\tprefix\tA::B\tT::M()" },
                ["sub gap"] = new[] { "1\t0\t02-DeadCamera\tdirect\tA::B\t-", "1\t1\t02-DeadCamera\tprefix\tA::B\tT::M()", "1\t3\t02-DeadCamera\tprefix\tA::B\tT::N()" },
                ["target order"] = new[] { "1\t0\t02-DeadCamera\tdirect\tA::B\t-", "1\t1\t02-DeadCamera\tprefix\tA::B\tT::N()", "1\t2\t02-DeadCamera\tprefix\tA::B\tT::M()" },
                ["same target twice"] = new[] { "1\t0\t02-DeadCamera\tdirect\tA::B\t-", "1\t1\t02-DeadCamera\tprefix\tA::B\tT::M()", "1\t2\t02-DeadCamera\tpostfix\tA::B\tT::M()" },
                ["probe as a target use"] = new[] { "1\t0\t02-DeadCamera\tdirect\tA::B\t-", "1\t1\t02-DeadCamera\tprobe\tA::B\tT::M()", "1\t2\t02-DeadCamera\tprefix\tA::B\tT::N()" },
                ["two methods in a slot"] = new[] { "1\t0\t02-DeadCamera\tdirect\tA::B\t-", "1\t1\t02-DeadCamera\tprefix\tA::B\tT::M()", "1\t2\t02-DeadCamera\tprefix\tA::C\tT::N()" },
                ["unknown folder"] = new[] { "1\t-\t31-Nope\tpostfix\tA::B\tT::M()" },
                ["folder name mismatch"] = new[] { "1\t-\t02-CorpseRotation\tpostfix\tA::B\tT::M()" },
                ["method without ::"] = new[] { "1\t-\t01-CorpseRotation\tpostfix\tAB\tT::M()" },
                ["duplicate key"] = new[] { "1\t-\t01-CorpseRotation\tpostfix\tA::B\tT::M()", "2\t-\t01-CorpseRotation\tpostfix\tA::B\tT::M()" },
            };
            foreach (var kv in bad)
            {
                bool threw = false;
                try { PatchCounterLayout.Parse(kv.Value); } catch (FormatException) { threw = true; }
                TestContext.True(threw, "refused: " + kv.Key);
            }
        }

        public static void TestSlotIsolation(TestContext ctx)
        {
            try
            {
                PatchCounters.Configure(Layout(Combined), false);
                for (int i = 0; i < 3; i++) PatchCounters.Hit(1);
                for (int i = 0; i < 5; i++) PatchCounters.Hit(2);
                PatchCounters.Hit(0);
                PatchCounters.Hit(5);
                PatchCounters.Hit(-7);
                PatchCounters.Hit(int.MaxValue);
                TestContext.True(PatchCounters.Read(1) == 3 && PatchCounters.Read(2) == 5 && PatchCounters.Read(1, PatchCounters.Single) == 3, "single-use slots count apart");
                TestContext.True(PatchCounters.Read(3) == 0 && PatchCounters.Read(4) == 0, "other slots untouched");
                TestContext.Equal(4L, PatchCounters.Unconfigured, "hits on slots the layout lacks");
                bool threw = false;
                try { PatchCounters.Read(9); } catch (ArgumentOutOfRangeException) { threw = true; }
                TestContext.True(threw, "Read of an absent slot throws");
            }
            finally { PatchCounters.Configure(PatchCounterLayout.Empty, false); }
        }

        public static void TestSubSlotIsolation(TestContext ctx)
        {
            try
            {
                PatchCounters.Configure(Layout(Combined), false);
                TestContext.True(PatchCounters.BindTarget(3, 1, M("Foo", typeof(int))) && PatchCounters.BindTarget(3, 2, M("Foo", typeof(string))), "bind slot 3");
                TestContext.True(PatchCounters.BindTarget(4, 1, M("Bar")) && PatchCounters.BindTarget(4, 2, M("Baz")), "bind slot 4");
                TestContext.True(!PatchCounters.BindTarget(1, 1, M("Bar")) && !PatchCounters.BindTarget(3, 0, M("Bar")) && !PatchCounters.BindTarget(3, 3, M("Bar")) && !PatchCounters.BindTarget(9, 1, M("Bar")),
                    "BindTarget refuses single slots, sub 0, subs beyond n and absent slots");
                PatchCounters.Hit(3, null);
                PatchCounters.Hit(3, M("Foo", typeof(int)));
                PatchCounters.Hit(3, M("Foo", typeof(int)));
                PatchCounters.Hit(3, M("Foo", typeof(string)));
                PatchCounters.Hit(3, M("Bar"));
                PatchCounters.Hit(3);
                // the method looked up again from its handle (the runtime returns the cached, bound object here; the case of an
                // equal but different method object is TestMatchesAnotherObjectOfTheSameMethod)
                var again = MethodBase.GetMethodFromHandle(M("Foo", typeof(string)).MethodHandle, typeof(Target).TypeHandle)!;
                PatchCounters.Hit(3, again);
                PatchCounters.Hit(4, M("Baz"));
                PatchCounters.Hit(1, M("Bar"));
                TestContext.Equal("1,2,2,2", string.Join(",", PatchCounters.Read(3, 0), PatchCounters.Read(3, 1), PatchCounters.Read(3, 2), PatchCounters.Read(3, PatchCounters.Unmatched)),
                    "direct, Foo(int), Foo(string), unmatched (another target and Hit without original)");
                TestContext.True(PatchCounters.Read(4, 2) == 1 && PatchCounters.Read(4, 1) == 0 && PatchCounters.Read(4, 0) == 0, "slot 4 apart from slot 3");
                TestContext.True(PatchCounters.Read(1) == 1, "Hit(slot, original) on a single-use slot counts its one cell");
                TestContext.True(PatchCounters.Read(3) == 7, "Read(slot) sums every cell of the slot");
            }
            finally { PatchCounters.Configure(PatchCounterLayout.Empty, false); }
        }

        // B2 review round 1 (mutant "counters-same-by-reference" survived): a method object reached through a derived type
        // (ReflectedType differs) is another object than the bound one, and still the same method; Harmony's __originalMethod
        // need not be the instance HookHub bound
        private class BaseTarget { public void Foo(int x) { } public void Bar() { } }
        private sealed class DerivedTarget : BaseTarget { }

        public static void TestMatchesAnotherObjectOfTheSameMethod(TestContext ctx)
        {
            try
            {
                PatchCounters.Configure(Layout(Combined), false);
                var bound = typeof(BaseTarget).GetMethod("Foo")!;
                TestContext.True(PatchCounters.BindTarget(3, 1, bound) && PatchCounters.BindTarget(3, 2, typeof(BaseTarget).GetMethod("Bar")!), "bind slot 3");
                var viaDerived = typeof(DerivedTarget).GetMethod("Foo")!;
                TestContext.True(!ReferenceEquals(viaDerived, bound) && viaDerived.ReflectedType == typeof(DerivedTarget) && viaDerived.MethodHandle.Equals(bound.MethodHandle), "another object of the same method");
                PatchCounters.Hit(3, viaDerived);
                PatchCounters.Hit(3, viaDerived);
                TestContext.Equal("2,0,0", string.Join(",", PatchCounters.Read(3, 1), PatchCounters.Read(3, 2), PatchCounters.Read(3, PatchCounters.Unmatched)), "counted in the bound target's cell, not as unmatched");
            }
            finally { PatchCounters.Configure(PatchCounterLayout.Empty, false); }
        }

        // migration design 1.4 item 10 (mutant "counters-no-padding" survived): each cell is one 64-byte cache line of longs
        public static void TestCellsArePaddedToACacheLine(TestContext ctx)
        {
            TestContext.Equal(64, PatchCounters.Stride * sizeof(long), "bytes per counter cell");
        }

        public static void TestDisabledAndReconfigure(TestContext ctx)
        {
            try
            {
                PatchCounters.Configure(Layout(BasicLines), true);
                TestContext.True(PatchCounters.Disabled, "TC_PATCH_COUNTERS_DISABLE=1");
                PatchCounters.Hit(1);
                PatchCounters.Hit(2, null);
                PatchCounters.Hit(99);
                TestContext.True(PatchCounters.Read(1) == 0 && PatchCounters.Read(2) == 0 && PatchCounters.Unconfigured == 0, "a disabled table counts nothing");
                PatchCounters.Configure(Layout(BasicLines), false);
                PatchCounters.Hit(1);
                TestContext.True(!PatchCounters.Disabled && PatchCounters.Read(1) == 1, "a new layout starts at zero and counts");
            }
            finally { PatchCounters.Configure(PatchCounterLayout.Empty, false); }
        }

        private static string[] Run(Action hits)
        {
            PatchCounters.Configure(Layout(Combined), false);
            PatchCounters.BindTarget(3, 1, M("Foo", typeof(int)));
            PatchCounters.BindTarget(3, 2, M("Foo", typeof(string)));
            hits();
            return PatchCounters.TableLines().Concat(new[] { "--" }).Concat(PatchCounters.DeltaLines(3)).ToArray();
        }

        public static void TestDeterministicTableAndDeltas(TestContext ctx)
        {
            try
            {
                Action hits = () => { PatchCounters.Hit(2); PatchCounters.Hit(1); PatchCounters.Hit(3, M("Foo", typeof(string))); PatchCounters.Hit(3, null); PatchCounters.Hit(4, M("Bar")); PatchCounters.Hit(77); };
                var a = Run(hits);
                var b = Run(hits);
                TestContext.Equal(string.Join("\n", a), string.Join("\n", b), "same hits, same table and delta lines");
                TestContext.Equal("# key\tslot\tsub\thits", a[0], "table header");
                TestContext.True(a.Contains("CoopDeadCameraFix/prefix/Legacy.Target::Foo(System.String)/CameraPatch::Before\t3\t2\t1") &&
                                 a.Contains("CoopDeadCameraFix/unmatched/?/CameraPatch::Reuse\t4\tunmatched\t1") && a.Contains("unconfigured\t0\t-\t1"), "table rows");
                var deltas = a.SkipWhile(l => l != "--").Skip(1).ToArray();
                TestContext.Equal("hits CoopCorpseRotationFix/postfix/Legacy.Target::Bar()/CorpsePatch::AfterBar=+1 CoopCorpseRotationFix/prefix/Legacy.Target::Qux()/CorpsePatch::BeforeQux=+1 CoopDeadCameraFix/direct/-/CameraPatch::Before=+1|" +
                                  "hits CoopDeadCameraFix/prefix/Legacy.Target::Foo(System.String)/CameraPatch::Before=+1 CoopDeadCameraFix/unmatched/?/CameraPatch::Reuse=+1 unconfigured=+1",
                    string.Join("|", deltas), "changed keys only, at most 3 per line, layout order");
                TestContext.Equal(0, PatchCounters.DeltaLines().Count, "no change, no line");
                PatchCounters.Hit(1); PatchCounters.Hit(1);
                TestContext.Equal("hits CoopCorpseRotationFix/postfix/Legacy.Target::Bar()/CorpsePatch::AfterBar=+2", string.Join("|", PatchCounters.DeltaLines()), "the next delta");
            }
            finally { PatchCounters.Configure(PatchCounterLayout.Empty, false); }
        }

        public static void TestExactUnderConcurrency(TestContext ctx)
        {
            try
            {
                PatchCounters.Configure(Layout(Combined), false);
                PatchCounters.BindTarget(3, 1, M("Foo", typeof(int)));
                PatchCounters.BindTarget(3, 2, M("Foo", typeof(string)));
                var fooInt = M("Foo", typeof(int));
                Parallel.For(0, 8, t =>
                {
                    for (int i = 0; i < 50000; i++)
                    {
                        PatchCounters.Hit(1 + (t & 1));
                        PatchCounters.Hit(3, (t & 2) == 0 ? fooInt : null);
                    }
                });
                TestContext.Equal("200000,200000,200000,200000", string.Join(",", PatchCounters.Read(1), PatchCounters.Read(2), PatchCounters.Read(3, 1), PatchCounters.Read(3, 0)), "exact totals");
            }
            finally { PatchCounters.Configure(PatchCounterLayout.Empty, false); }
        }

        public static void TestFrameAndConcurrentHitsShareOneExactTotal(TestContext ctx)
        {
            try
            {
                var layout = Layout(Combined);
                PatchCounters.Configure(layout, false);
                PatchCounters.Hit(1); // before the first frame
                PatchCounters.BindFrameWriter();
                var key = layout.Keys[0];
                PatchCounters.SetInstalled(key, true);
                using var start = new ManualResetEventSlim();
                void Write()
                {
                    start.Wait();
                    PatchCounters.BindFrameWriter(); // another frame thread cannot take over
                    for (int i = 0; i < 25000; i++)
                    {
                        PatchCounters.Hit(1);
                        PatchCounters.Hit(2);
                        PatchCounters.Hit(3, 1);
                        PatchCounters.Hit(3);
                        PatchCounters.Hit(-1);
                    }
                }
                var peers = Enumerable.Range(0, 4).Select(_ => new Thread(Write)).ToArray();
                foreach (var t in peers) t.Start();
                start.Set();
                Write();
                PatchCounters.SetInstalled(key, false);
                foreach (var t in peers) t.Join();
                TestContext.True(!PatchCounters.IsInstalled(1, PatchCounters.Single), "rollback clears only installation");
                TestContext.Equal(125001L, PatchCounters.Read(1), "frame plus helpers and pre-frame");
                TestContext.Equal(125000L, PatchCounters.Read(2, PatchCounters.Single), "single");
                TestContext.Equal(125000L, PatchCounters.Read(3, 1), "target");
                TestContext.Equal(125000L, PatchCounters.Read(3, PatchCounters.Unmatched), "unmatched");
                TestContext.Equal(125000L, PatchCounters.Unconfigured, "invalid");
                TestContext.Equal(625001L, PatchCounters.Snapshot().Sum(r => r.Hits), "full table sum");
                TestContext.True(PatchCounters.TableLines()[1].EndsWith("\t125001", StringComparison.Ordinal), "probe total");
                TestContext.Equal("hits changed=5 total=625001", PatchCounters.DeltaSummary()!, "player totals");
                TestContext.Equal(0, PatchCounters.DeltaLines().Count, "common baseline");
                PatchCounters.Hit(1);
                TestContext.Equal("hits " + key.Key + "=+1", PatchCounters.DeltaLines().Single(), "full probe delta");
                TestContext.True(PatchCounters.DeltaSummary() == null, "no idle line");
                PatchCounters.Configure(layout, true);
                PatchCounters.BindFrameWriter();
                PatchCounters.Hit(1);
                TestContext.True(PatchCounters.Read(1) == 0 && PatchCounters.DeltaSummary() == null, "disabled new state");
                PatchCounters.Configure(layout, false);
                PatchCounters.BindFrameWriter();
                PatchCounters.Hit(2);
                TestContext.Equal("hits changed=1 total=1", PatchCounters.DeltaSummary()!, "fresh layout and baseline");
            }
            finally { PatchCounters.Configure(PatchCounterLayout.Empty, false); }
        }

        // M1 B3a (gap G2-B3-4, mutant same-handle-only): two instantiations of one generic method (List<object>.Add and
        // List<string>.Add can share a method handle) are two targets, each counted in its own cell
        public static void TestGenericInstantiationsAreDistinctTargets(TestContext ctx)
        {
            try
            {
                var lines = new[] { "1\t0\t01-CorpseRotation\tdirect\tA::B\t-", "1\t1\t01-CorpseRotation\tprefix\tA::B\tL::Add(Object)", "1\t2\t01-CorpseRotation\tprefix\tA::B\tL::Add(String)" };
                PatchCounters.Configure(PatchCounterLayout.Parse(lines), false);
                var addObj = typeof(List<object>).GetMethod("Add")!;
                var addStr = typeof(List<string>).GetMethod("Add")!;
                ctx.Note("handles equal=" + addObj.MethodHandle.Equals(addStr.MethodHandle));
                PatchCounters.BindTarget(1, 1, addObj);
                PatchCounters.BindTarget(1, 2, addStr);
                PatchCounters.Hit(1, addStr); PatchCounters.Hit(1, addStr); PatchCounters.Hit(1, addObj);
                TestContext.Equal("1,2,0", string.Join(",", PatchCounters.Read(1, 1), PatchCounters.Read(1, 2), PatchCounters.Read(1, PatchCounters.Unmatched)), "each instantiation counted in its own cell");
            }
            finally { PatchCounters.Configure(PatchCounterLayout.Empty, false); }
        }

        // M1 B3a (gap G2-B3-1 item 4): HookHub marks the cell of each install installed (and clears it at a rollback); Find
        // returns the key of one install (a shared transpiler helper by any one of its joined targets, gap G-B3-7)
        public static void TestInstalledMarksAndFind(TestContext ctx)
        {
            try
            {
                var lines = new[]
                {
                    "1\t-\t01-CorpseRotation\tpostfix\tCorpsePatch::AfterPin\tDeadBase::Pin()",
                    "2\t0\t02-DeadCamera\tdirect\tCameraPatch::Before\t-",
                    "2\t1\t02-DeadCamera\tprefix\tCameraPatch::Before\tT::A()",
                    "2\t2\t02-DeadCamera\tprefix\tCameraPatch::Before\tT::B()",
                    "3\t-\t08-Inventory\thelper\tInv::Committed\tNetNode::A()|NetNode::B()",
                };
                var layout = PatchCounterLayout.Parse(lines);
                PatchCounters.Configure(layout, false);
                var post = layout.Find("01-CorpseRotation", "postfix", "CorpsePatch::AfterPin", "DeadBase::Pin()");
                var preB = layout.Find("02-DeadCamera", "prefix", "CameraPatch::Before", "T::B()");
                var helper = layout.Find("08-Inventory", "helper", "Inv::Committed", "NetNode::B()");
                TestContext.True(post != null && post.Slot == 1 && post.Sub == PatchCounters.Single, "single-use key");
                TestContext.True(preB != null && preB.Slot == 2 && preB.Sub == 2, "the sub-slot of target T::B()");
                TestContext.True(helper != null && helper.Slot == 3, "a shared helper found by one of its joined targets");
                TestContext.True(layout.Find("02-DeadCamera", "direct", "CameraPatch::Before", "-") == null && layout.Find("02-DeadCamera", "prefix", "CameraPatch::Before", "T::C()") == null &&
                                 layout.Find("01-CorpseRotation", "prefix", "CorpsePatch::AfterPin", "DeadBase::Pin()") == null, "no direct cell, no unknown target, no other kind");
                TestContext.True(!PatchCounters.IsInstalled(1, PatchCounters.Single) && PatchCounters.InstalledKeys().Count == 0, "nothing installed after Configure");
                PatchCounters.SetInstalled(post!, true);
                PatchCounters.SetInstalled(preB!, true);
                PatchCounters.SetInstalled(helper!, true);
                PatchCounters.SetInstalled(helper!, true);
                TestContext.Equal("CoopCorpseRotationFix/postfix/DeadBase::Pin()/CorpsePatch::AfterPin|CoopDeadCameraFix/prefix/T::B()/CameraPatch::Before|CoopInventoryFix/helper/NetNode::A()|NetNode::B()/Inv::Committed",
                    string.Join("|", PatchCounters.InstalledKeys()), "the installed keys in layout order");
                PatchCounters.SetInstalled(helper!, false);
                TestContext.True(PatchCounters.IsInstalled(3, PatchCounters.Single), "a cell two installs use stays installed while one of them does");
                PatchCounters.SetInstalled(helper!, false);
                PatchCounters.SetInstalled(helper!, false);
                PatchCounters.SetInstalled(post!, false);
                TestContext.True(!PatchCounters.IsInstalled(3, PatchCounters.Single) && !PatchCounters.IsInstalled(1, PatchCounters.Single) && PatchCounters.IsInstalled(2, 2), "cleared marks; an extra clear stays at zero");
                PatchCounters.Configure(PatchCounterLayout.Parse(lines), false);
                PatchCounters.SetInstalled(preB!, true);
                TestContext.True(!PatchCounters.IsInstalled(2, 2), "a key of an earlier layout is ignored");
            }
            finally { PatchCounters.Configure(PatchCounterLayout.Empty, false); }
        }

        public static void TestHitSignaturesAreTheInsertedOnes(TestContext ctx)
        {
            var t = typeof(PatchCounters);
            TestContext.True(t.IsAbstract && t.IsSealed && t.IsPublic && t.FullName == "TwinCells.Platform.PatchCounters", "public static class TwinCells.Platform.PatchCounters");
            var hits = t.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == "Hit").ToList();
            TestContext.Equal("Void(Int32)|Void(Int32,Int32)|Void(Int32,System.Reflection.MethodBase)",
                string.Join("|", hits.Select(m => m.ReturnType.Name + "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType == typeof(int) ? "Int32" : p.ParameterType.FullName)) + ")").OrderBy(x => x, StringComparer.Ordinal)),
                "the two generated signatures and the MethodBase compatibility overload");
        }

        // ---------------------------------------------------------------- round trip through the real parts pass
        // M1 B3a: the real HookHub and ModuleId of src/Platform (compiled with the files below, 0Harmony.dll of RefDir as a
        // reference) replace the B2 stubs of HarmonyLib, HookHub and ModuleId; the sample parts are only compiled and their
        // counted methods called, nothing is patched
        private const string Stubs = """
            using System;
            using System.Reflection;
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
            }
            """;

        // Single-use and shared patches, and a third part with __result and a skipping prefix.
        private const string Basic = """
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

        private const string Multi = """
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
                static void Reuse() { }
            }
            """;

        private const string Result = """
            using System;
            using HarmonyLib;
            using TwinCells.Platform;

            public static class ResultPatch
            {
                public static void Install(Harmony h)
                {
                    HookHub.Patch(ModuleId.DownedAnchor, h, HookHub.Getter(typeof(Legacy.Target), nameof(Legacy.Target.Prop)), postfix: HookHub.Postfix(typeof(ResultPatch), nameof(AfterProp)));
                    HookHub.Patch(ModuleId.DownedAnchor, h, HookHub.Method(typeof(Legacy.Target), nameof(Legacy.Target.Bar)), prefix: HookHub.Prefix(typeof(ResultPatch), nameof(SkipBar)));
                }
                static void AfterProp(ref int __result) { __result += 1; }
                static bool SkipBar(ref int __result) { __result = 42; return false; }
            }
            """;

        private const string Subfeatures = "01-CorpseRotation\tparts\tCorpsePatch::AfterBar\tpin\n01-CorpseRotation\tparts\tCorpsePatch::BeforeQux\tpin\n" +
                                           "02-DeadCamera\tparts\tCameraPatch::Before\tcam\n02-DeadCamera\tparts\tCameraPatch::Reuse\tcam\n" +
                                           "05-DownedAnchor\tparts\tResultPatch::AfterProp\tres\n05-DownedAnchor\tparts\tResultPatch::SkipBar\tres";

        public static void TestRoundTripThroughThePartsPass(TestContext ctx)
        {
            var root = ctx.Need("RepoRoot");
            LanguageVersionFacts.TryParse("14.0", out var lv);
            var po = new CSharpParseOptions(lv, DocumentationMode.None, SourceCodeKind.Regular, new[] { "TRACE", "DEBUG", "NET", "NET10_0", "NETCOREAPP" });
            var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(Stubs, po, "/_/src/Stubs.cs") };
            // the real platform: every file of src/Platform and src/Diagnostics
            foreach (var dir in new[] { "Platform", "Diagnostics" })
                foreach (var f in Directory.GetFiles(Path.Combine(root, "src", dir), "*.cs").OrderBy(x => x, StringComparer.Ordinal))
                    trees.Add(CSharpSyntaxTree.ParseText(File.ReadAllText(f), po, "/_/src/" + dir + "/" + Path.GetFileName(f)));
            var input = new PassInput();
            foreach (var (folder, file, text) in new[] { ("01-CorpseRotation", "Corpse.cs", Basic), ("02-DeadCamera", "Camera.cs", Multi), ("05-DownedAnchor", "Result.cs", Result) })
            {
                var t = CSharpSyntaxTree.ParseText(text, po, "/_/parts/" + folder + "/" + file);
                trees.Add(t);
                input.Parts.Add(new PartSource { Tree = t, RelPath = "parts/" + folder + "/" + file, Folder = folder, Number = int.Parse(folder.Substring(0, 2)), ModuleId = folder.Substring(3) });
            }

            var refs = Directory.GetFiles(ctx.Need("RefPackDir"), "*.dll").OrderBy(x => x, StringComparer.Ordinal).Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToList();
            refs.Add(MetadataReference.CreateFromFile(Path.Combine(ctx.Need("RefDir"), "0Harmony.dll")));
            var co = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithOptimizationLevel(OptimizationLevel.Release)
                .WithDeterministic(true).WithNullableContextOptions(NullableContextOptions.Enable);
            input.Compilation = CSharpCompilation.Create("PlatformRoundTrip", trees, refs, co);
            input.SubfeatureLines.AddRange(Subfeatures.Split('\n'));
            input.HookHubApiLines.AddRange(File.ReadAllLines(Path.Combine(root, "build", "hookhub-api.tsv")));
            input.RulesLines.AddRange(File.ReadAllLines(Path.Combine(root, "build", "partspass-rules.tsv")));
            input.DenyListLines.AddRange(File.ReadAllLines(Path.Combine(root, "build", "deny-list.tsv")));
            var r = PartsPass.Run(input);
            TestContext.True(r.Errors.Count == 0, "parts pass errors: " + string.Join(" | ", r.Errors));
            TestContext.Equal(string.Join("|", Combined), string.Join("|", r.PatchMethods.Take(Combined.Length)), "the pass's lines for Basic and Multi");
            TestContext.Equal(10, r.PatchMethods.Count, "the 8 lines of Basic and Multi and the third part's two single-use slots");
            using var ms = new MemoryStream();
            var er = r.Output.Emit(ms);
            TestContext.True(er.Success, "the rewritten parts compile against the real PatchCounters: " + string.Join(" | ", er.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(6)));
            ms.Position = 0;
            var alc = new AssemblyLoadContext("platform-roundtrip-" + Guid.NewGuid().ToString("N"), true);
            try
            {
                var a = alc.LoadFromStream(ms);
                const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
                var pc = a.GetType("TwinCells.Platform.PatchCounters", true)!;
                var layout = a.GetType("TwinCells.Platform.PatchCounterLayout", true)!.GetMethod("Parse")!.Invoke(null, new object[] { r.PatchMethods.ToArray() });
                pc.GetMethod("Configure", All)!.Invoke(null, new object[] { layout!, false });
                var corpse = a.GetType("CorpsePatch", true)!;
                var camera = a.GetType("CameraPatch", true)!;
                var result = a.GetType("ResultPatch", true)!;
                corpse.GetMethod("AfterBar", All)!.Invoke(null, null);
                TestContext.True((bool)corpse.GetMethod("BeforeQux", All)!.Invoke(null, null)!, "BeforeQux still returns its value");
                camera.GetMethod("DirectCall", All)!.Invoke(null, null);
                var before = camera.GetMethod("__tcCounter_Before_2", All)!;
                TestContext.Equal(0, before.GetParameters().Length, "the generated entry keeps the authored signature");
                before.Invoke(null, null);
                before.Invoke(null, null);
                camera.GetMethod("__tcCounter_Reuse_2", All)!.Invoke(null, null);
                camera.GetMethod("Reuse", All)!.Invoke(null, new object[] { -1 });
                var args = new object[] { 5 };
                result.GetMethod("AfterProp", All)!.Invoke(null, args);
                TestContext.Equal(6, (int)args[0], "a postfix still changes __result after the counter");
                var skip = new object[] { 0 };
                TestContext.True(!(bool)result.GetMethod("SkipBar", All)!.Invoke(null, skip)! && (int)skip[0] == 42, "a skipping prefix still returns false and sets __result");
                long Read(int slot, int sub) => (long)pc.GetMethod("Read", new[] { typeof(int), typeof(int) })!.Invoke(null, new object[] { slot, sub })!;
                TestContext.Equal("1,1,1,0,2,0,0,1,1,1,1", string.Join(",", Read(1, -1), Read(2, -1), Read(3, 0), Read(3, 1), Read(3, 2), Read(3, -2), Read(4, 1), Read(4, 2), Read(4, -2), Read(5, -1), Read(6, -1)),
                    "every call counted in its own cell (slot/sub: 1/-, 2/-, 3/direct, 3/Foo(int), 3/Foo(string), 3/unmatched, 4/Bar, 4/Baz, 4/unmatched, 5/-, 6/-)");
            }
            finally { alc.Unload(); }
        }
    }
}
