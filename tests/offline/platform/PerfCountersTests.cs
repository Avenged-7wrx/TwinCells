// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using TwinCells.Build;
using TwinCells.Diagnostics;

namespace TwinCells.Tests.Offline;

public static class PerfCountersTests
{
    private static readonly long Window = 5 * Stopwatch.Frequency;
    private static long _now;

    private static void Flush(List<string> lines, string role = "Host") =>
        PerfCounters.TryFlush(lines.Add, role, _now += Window);

    private static void Reject(Action register)
    {
        try { register(); }
        catch (ArgumentException) { return; }
        throw new TestFailure("Invalid registration accepted");
    }

    public static void TestRegistration(TestContext ctx)
    {
        var a = new PerfCounters.Counter("a");
        var b = new PerfCounters.Gauge("b");
        var fields = new PerfCounters.Field[] { a, b };
        Reject(() => PerfCounters.Register("bad group", a));
        Reject(() => PerfCounters.Register("EMPTY"));
        Reject(() => PerfCounters.Register("BAD", new PerfCounters.Counter("x=y")));
        Reject(() => PerfCounters.Register("BAD", new PerfCounters.Counter("role")));
        Reject(() => PerfCounters.Register("BAD", a, new PerfCounters.Counter("a")));
        Reject(() => PerfCounters.Register("BAD", b, new PerfCounters.Counter("bMax")));
        PerfCounters.Register("ORDER", fields);
        Reject(() => PerfCounters.Register("ORDER", new PerfCounters.Counter("c")));
        Reject(() => PerfCounters.Register("REUSE", a));
        Array.Reverse(fields);
        var lines = new List<string>();
        Flush(lines);
        TestContext.Equal(0, lines.Count, "empty groups");
        a.Add(1L << 33);
        b.Set(-2);
        b.Set(-8);
        Flush(lines);
        TestContext.Equal("[TwinCells.Perf] g=ORDER role=Host a=8589934592 b=-8 bMax=-2",
            lines.Single(), "fixed order and signed gauge");
    }

    public static void TestFourWriters(TestContext ctx)
    {
        var count = new PerfCounters.Counter("events");
        var depth = new PerfCounters.Gauge("depth");
        var elapsed = new PerfCounters.Histogram("ms");
        PerfCounters.Register("WRITERS", count, depth, elapsed);
        using var start = new ManualResetEventSlim();
        var threads = Enumerable.Range(1, 4).Select(id => new Thread(() =>
        {
            start.Wait();
            for (int i = 0; i < 25000; i++)
            {
                count.Add();
                depth.Set(id);
                elapsed.Observe(id);
            }
        })).ToArray();
        foreach (var t in threads) t.Start();
        start.Set();
        foreach (var t in threads) t.Join();
        depth.Set(0);
        var lines = new List<string>();
        Flush(lines);
        TestContext.Equal("[TwinCells.Perf] g=WRITERS role=Host events=100000 depth=0 depthMax=4 msP50=2 msP95=4 msMax=4",
            lines.Single(), "four simultaneous producers");
    }

    public static void TestPercentilesAndGrammar(TestContext ctx)
    {
        var time = new PerfCounters.Histogram("cost");
        PerfCounters.Register("FRAME", time);
        for (int i = 1; i <= 100; i++)
            time.Observe(i <= 50 ? 0.1 : i <= 95 ? 1.001 : 2312.125);
        var lines = new List<string>();
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
            Flush(lines, "Guest");
        }
        finally { CultureInfo.CurrentCulture = culture; }
        TestContext.Equal("[TwinCells.Perf] g=FRAME role=Guest costP50=0.25 costP95=2 costMax=2312.125",
            lines.Single(), "nearest ranks, invariant ms and uncapped maximum");
        var rows = LogGrammar.Parse(File.ReadAllLines(Path.Combine(ctx.Need("RepoRoot"), "docs", "log-grammar.tsv")), out var errors);
        TestContext.Equal(0, errors.Count, "grammar errors");
        var row = rows.Single(r => r.Id == "msg.perf");
        TestContext.True(LogGrammar.LineRegex(row, LogGrammar.DefaultClasses(Array.Empty<string>())).IsMatch(lines.Single()),
            "actual line matches registered grammar");
        time.Observe(2500);
        Flush(lines);
        TestContext.Equal("[TwinCells.Perf] g=FRAME role=Host costP50=2000 costP95=2000 costMax=2500",
            lines[1], "top bucket");
        time.Observe(0.25);
        time.Observe(0.5);
        Flush(lines);
        TestContext.Equal("[TwinCells.Perf] g=FRAME role=Host costP50=0.25 costP95=0.5 costMax=0.5",
            lines[2], "inclusive bucket edges, prior maximum reset");

        // A call that is timed for each enemy ends far below the first bound. P50 has to show the usual one, not the worst.
        var call = PerfCounters.Histogram.Fine("call");
        PerfCounters.Register("CALLS", call);
        for (int i = 0; i < 100; i++) call.Observe(i < 90 ? 0.012 : i < 99 ? 0.033 : 0.19);
        Flush(lines);
        TestContext.Equal("[TwinCells.Perf] g=CALLS role=Host callP50=0.016 callP95=0.064 callMax=0.19", lines[3], "fine bounds");
        foreach (double ms in new[] { 0, 0.001, 0.0011, 0.002, 1500, 90000 }) call.Observe(ms);
        Flush(lines);
        TestContext.Equal("[TwinCells.Perf] g=CALLS role=Host callP50=0.002 callP95=2000 callMax=90000", lines[4], "fine edges and overflow");
    }

    public static void TestIdleAndTrafficShareWindow(TestContext ctx)
    {
        var a = new PerfCounters.Counter("n");
        var b = new PerfCounters.Gauge("pending");
        var h = new PerfCounters.Histogram("dt");
        PerfCounters.Register("RX", a, b, h);
        var sent = new PerfCounters.Counter("bytes");
        PerfCounters.Register("TX", sent);
        var lines = new List<string>();
        Flush(lines, "Guest");
        a.Add(7);
        b.Set(4);
        h.Observe(32);
        sent.Add(17);
        PerfCounters.Tick(_now + Window - 1);
        TestContext.Equal(0, lines.Count, "early tick");
        PerfCounters.Tick(_now += Window);
        PerfCounters.Finish();
        TestContext.Equal(2, lines.Count, "one line per active group");
        TestContext.Equal("[TwinCells.Perf] g=RX role=Guest n=7 pending=4 pendingMax=4 dtP50=32 dtP95=32 dtMax=32",
            lines[0], "idle sink and role");
        TestContext.Equal("[TwinCells.Perf] g=TX role=Guest bytes=17", lines[1], "second group");
        b.Set(0);
        PerfCounters.TryFlush(lines.Add, "Host", _now + 1);
        TestContext.Equal(2, lines.Count, "no double flush");
        PerfCounters.Tick(_now += Window);
        PerfCounters.Finish();
        TestContext.Equal("[TwinCells.Perf] g=RX role=Host n=0 pending=0 pendingMax=0 dtP50=0 dtP95=0 dtMax=0",
            lines[2], "zero sample is active, all fields reset, current role");
        Flush(lines);
        TestContext.Equal(3, lines.Count, "empty window");
    }

    // The frame, send and receive callers claim a window. The sink runs elsewhere, one window at a time.
    public static void TestClaimedWindowsAreWrittenOffTheCaller(TestContext ctx)
    {
        var n = new PerfCounters.Counter("n");
        PerfCounters.Register("CLAIM", n);
        var lines = new List<string>();
        var threads = new HashSet<int>();
        using var open = new ManualResetEventSlim();
        using var stuck = new ManualResetEventSlim();
        void Sink(string line)
        {
            threads.Add(Environment.CurrentManagedThreadId);
            if (lines.Count == 0) { stuck.Set(); open.Wait(5000); }
            lines.Add(line);
        }
        PerfCounters.TryFlush(Sink, "Host", _now += Window);
        TestContext.Equal(0, lines.Count, "nothing to report yet");
        n.Add(3);
        PerfCounters.Tick(_now += Window);
        TestContext.True(stuck.Wait(5000), "the pool writes the window");
        TestContext.Equal(0, lines.Count, "the caller returned while the sink was busy");
        n.Add(4);
        // A deadline met while the writer is busy. The head is the traffic line of the network caller.
        long claimed = _now += Window;
        PerfCounters.Queue(claimed, () => { Sink("head"); PerfCounters.TryFlush(Sink, "Host", claimed); });
        PerfCounters.Tick(_now + 1);
        open.Set();
        PerfCounters.Finish();
        PerfCounters.Finish();
        TestContext.Equal("[TwinCells.Perf] g=CLAIM role=Host n=3 | head | [TwinCells.Perf] g=CLAIM role=Host n=4",
            string.Join(" | ", lines), "both windows, in order, each sample once");
        // A sink that throws must not escape on the pool thread or keep the next window back.
        PerfCounters.Queue(_now += Window, () => throw new InvalidOperationException("sink"));
        PerfCounters.Finish();
        n.Add(5);
        PerfCounters.Tick(_now += Window);
        PerfCounters.Finish();
        TestContext.Equal("[TwinCells.Perf] g=CLAIM role=Host n=5", lines[^1], "the window after a failed one");
        PerfCounters.TryFlush(_ => { }, "Host", _now += Window);
    }
}
