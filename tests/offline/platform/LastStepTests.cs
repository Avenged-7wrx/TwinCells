// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Offline tests of src/Diagnostics/LastStep.cs (M1 B2a; migration design 1.1, 2.2 rows 1, 2, 3, 14, D-M1-10): the record
// keeps the last mark in order (step, exit flag, sequence, thread), the tail text, the known breadcrumb ids, a consistent
// record under concurrent writers, and the one-shot QA stall: armed only with COOP_PROBE=1 and a valid TC_QA_STALL, it
// sleeps exactly once, at the first mark of its step, after recording that mark.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TwinCells.Diagnostics;
using TwinCells.Platform;

namespace TwinCells.Tests.Offline
{
    public static class LastStepTests
    {
        private static SwitchSnapshot Env(params string[] pairs)
        {
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < pairs.Length; i += 2)
                env[pairs[i]] = pairs[i + 1];
            return SwitchTable.Read(n => env.TryGetValue(n, out var v) ? v : null);
        }

        // runs body with LastStep reset, the sleep recorded instead of slept, and the log captured
        private static void WithRecorder(Action<List<int>, List<string>> body)
        {
            var sleeps = new List<int>();
            var log = new List<string>();
            var oldSleep = LastStep.StallSleep;
            var oldLog = LastStep.Log;
            LastStep.Reset();
            LastStep.StallSleep = ms => sleeps.Add(ms);
            LastStep.Log = log.Add;
            try
            {
                body(sleeps, log);
            }
            finally
            {
                LastStep.StallSleep = oldSleep;
                LastStep.Log = oldLog;
                LastStep.Reset();
            }
        }

        public static void TestOrderOfMarks(TestContext ctx)
        {
            WithRecorder((_, _) =>
            {
                TestContext.True(LastStep.Current.IsEmpty && LastStep.Current.Seq == 0, "no mark yet");
                TestContext.Equal("last step none", LastStep.Tail(), "tail before the first mark");
                LastStep.Enter("p2.select.enter");
                var a = LastStep.Current;
                TestContext.True(a.Step == "p2.select.enter" && !a.IsExit && a.Seq == 1 && a.ThreadId == Environment.CurrentManagedThreadId, "first mark");
                LastStep.Enter("p2.select.resolve");
                LastStep.Exit("p2.select.exit");
                var c = LastStep.Current;
                TestContext.True(c.Step == "p2.select.exit" && c.IsExit && c.Seq == 3, "the last mark wins, in order");
                TestContext.True(c.Timestamp >= a.Timestamp, "time does not go back");
                var tail = LastStep.Tail(c, c.Timestamp + Stopwatch.Frequency * 4);
                TestContext.Equal("last step p2.select.exit (closed) seq=3 thread=" + c.ThreadId + " age=4000 ms", tail, "tail of an exit mark");
                LastStep.Enter("p1.after.enter");
                TestContext.True(LastStep.Tail().StartsWith("last step p1.after.enter (open) seq=4 thread=", StringComparison.Ordinal), "tail of an enter mark: " + LastStep.Tail());
            });
        }

        public static void TestKnownSteps(TestContext ctx)
        {
            TestContext.Equal("p1.pin.target p1.after.enter p1.after.capture p1.after.write p1.after.exit p2.ensure.enter p2.ensure.exit p2.select.enter p2.select.resolve p2.select.exit p14.hit.enter p14.hit.forward p14.hit.exit",
                string.Join(" ", LastStep.KnownSteps), "the breadcrumb ids of migration design 2.2");
            foreach (var s in LastStep.KnownSteps)
                TestContext.True(System.Text.RegularExpressions.Regex.IsMatch(s, "^p(\\d+)\\.[A-Za-z0-9_]+(\\.[A-Za-z0-9_]+)*$"), "G-PARITY BREADCRUMB step form: " + s);
            TestContext.True(!LastStep.IsKnownStep(null) && !LastStep.IsKnownStep("P2.select.enter") && !LastStep.IsKnownStep("p2.select") && !LastStep.IsKnownStep("p3.x.enter"), "unknown ids");
        }

        public static void TestStallOnlyWithProbe(TestContext ctx)
        {
            WithRecorder((sleeps, log) =>
            {
                foreach (var env in new[] { Env("TC_QA_STALL", "p2.select.enter:4000"), Env("COOP_PROBE", "0", "TC_QA_STALL", "p2.select.enter:4000"), Env("COOP_PROBE", "1"), Env("COOP_PROBE", "1", "TC_QA_STALL", "p2.select.enter:0") })
                {
                    TestContext.True(!LastStep.Arm(env), "not armed: " + string.Join(" | ", env.Notes));
                    LastStep.Enter("p2.select.enter");
                }

                TestContext.True(!LastStep.Arm(null), "Arm(null)");
                TestContext.True(sleeps.Count == 0 && log.Count == 0 && !LastStep.StallPending, "no stall without COOP_PROBE=1 and a valid TC_QA_STALL");
            });
        }

        // defence in depth: Arm itself requires the probe flag, even for a snapshot that carries a stall
        public static void TestArmChecksTheProbeItself(TestContext ctx)
        {
            WithRecorder((sleeps, _) =>
            {
                var switches = SwitchTable.Read(n => null);
                var modules = Enumerable.Range(1, ModuleTable.Count).Select(switches.Module).ToArray();
                var noProbe = new SwitchSnapshot(modules, null, false, false, null, null, new QaStall("p2.select.enter", 5), new List<string>());
                TestContext.True(!LastStep.Arm(noProbe), "a stall without the probe flag is not armed");
                LastStep.Enter("p2.select.enter");
                var unknown = new SwitchSnapshot(modules, null, true, false, null, null, new QaStall("p9.nowhere.enter", 5), new List<string>());
                TestContext.True(!LastStep.Arm(unknown), "an unknown step is not armed");
                var tooLong = new SwitchSnapshot(modules, null, true, false, null, null, new QaStall("p2.select.enter", LastStep.MaxStallMilliseconds + 1), new List<string>());
                TestContext.True(!LastStep.Arm(tooLong), "a stall beyond the bound is not armed");
                LastStep.Enter("p2.select.enter");
                TestContext.Equal(0, sleeps.Count, "nothing slept");
            });
        }

        public static void TestStallFiresExactlyOnce(TestContext ctx)
        {
            WithRecorder((sleeps, log) =>
            {
                string? stepDuringSleep = null;
                LastStep.StallSleep = ms => { sleeps.Add(ms); stepDuringSleep = LastStep.Current.Step; };
                TestContext.True(LastStep.Arm(Env("COOP_PROBE", "1", "TC_QA_STALL", "p2.select.enter:4000")), "armed with COOP_PROBE=1");
                TestContext.True(LastStep.StallPending, "pending");
                LastStep.Enter("p2.ensure.enter");
                LastStep.Enter("p2.select.resolve");
                TestContext.Equal(0, sleeps.Count, "other steps do not stall");
                LastStep.Enter("p2.select.enter");
                TestContext.Equal("4000", string.Join(",", sleeps), "the first mark of the step sleeps once");
                TestContext.Equal("p2.select.enter", stepDuringSleep, "the mark is recorded before the sleep (the STALL line names it)");
                LastStep.Enter("p2.select.enter");
                LastStep.Exit("p2.select.enter");
                TestContext.Equal(1, sleeps.Count, "never again");
                TestContext.True(!LastStep.StallPending, "fired");
                TestContext.Equal("QA stall at p2.select.enter: sleeping 4000 ms (TC_QA_STALL)|QA stall at p2.select.enter ended", string.Join("|", log), "the two log lines");
                TestContext.True(LastStep.Arm(Env("COOP_PROBE", "1", "TC_QA_STALL", "p14.hit.exit:7")), "re-armed");
                LastStep.Exit("p14.hit.exit");
                LastStep.Exit("p14.hit.exit");
                TestContext.Equal("4000,7", string.Join(",", sleeps), "a re-arm fires once more, on an exit mark too");
                TestContext.True(!LastStep.Arm(Env("COOP_PROBE", "1")), "an arm without TC_QA_STALL disarms");
            });
        }

        public static void TestThrowingSinksAreIgnored(TestContext ctx)
        {
            WithRecorder((sleeps, _) =>
            {
                LastStep.Log = _ => throw new Exception("sink");
                LastStep.StallSleep = _ => throw new Exception("sleep");
                LastStep.Arm(Env("COOP_PROBE", "1", "TC_QA_STALL", "p1.pin.target:5"));
                LastStep.Enter("p1.pin.target");
                TestContext.True(LastStep.Current.Step == "p1.pin.target" && !LastStep.StallPending, "a mark never throws");
            });
        }

        public static void TestConsistentUnderConcurrentWriters(TestContext ctx)
        {
            WithRecorder((_, _) =>
            {
                const int Writers = 4, Marks = 50000;
                long torn = 0, backwards = 0, reads = 0;
                using var stop = new CancellationTokenSource();
                var reader = Task.Run(() =>
                {
                    long last = 0;
                    while (!stop.IsCancellationRequested)
                    {
                        var c = LastStep.Current;
                        reads++;
                        if (c.IsEmpty) continue;
                        if (c.Step == "p1.after.enter" ? c.IsExit : !c.IsExit) torn++;
                        if (c.Seq < last) backwards++;
                        last = c.Seq;
                    }
                });
                Parallel.For(0, Writers, w =>
                {
                    for (int i = 0; i < Marks; i++)
                    {
                        if ((i & 1) == 0) LastStep.Enter("p1.after.enter");
                        else LastStep.Exit("p1.after.exit");
                    }
                });
                stop.Cancel();
                reader.Wait();
                TestContext.True(torn == 0 && backwards == 0, "every read is one mark (torn=" + torn + ", backwards=" + backwards + ", reads=" + reads + ")");
                TestContext.Equal((long)Writers * Marks, LastStep.Current.Seq, "every mark counted");
            });
        }
    }
}
