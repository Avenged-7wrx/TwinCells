using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using HarmonyLib;
using Serilog;

// HOST-07 (B11 HOSTILE, audit area 0). A connected guest that already holds its connection nonce repeats one valid
// CSFJACT control line. Every repeat reaches the host's HandleLine prefix (CoopSyncFixes.ReadWorldLine) on the
// game-thread drain, runs CaptureWorld (graph JObject.Parse, SHA-256 of the graph, BuildManifestSnapshot and its
// SHA-256) and, once the previous send finished, queues the whole frozen transfer again. A legitimate guest repeats a
// world control once per 1000 ms (CoopSyncFixes.World.cs NextRequest=now+1000) plus one at each stage change.
// Expected (fixed host): within T ms of repeats the host captures and resends at most 11 + T/500 times (a burst of 10,
// one refill that can already be due when the window opens, then one per 500 ms), and a control sent after the budget
// refilled is served again (the guest's own retry).
public static partial class ChallengeSeedJoin
{
    static int hostileCaptures;
    static readonly Stopwatch hostileCaptureClock = new();
    public static void HostileCaptureBefore() => hostileCaptureClock.Start();
    public static void HostileCaptureAfter() { hostileCaptureClock.Stop(); hostileCaptures++; }

    static string HostileGraph(string id, int seq, int nodes)
    {
        var text = new StringBuilder();
        text.Append("{\"LevelId\":\"").Append(id).Append("\",\"Seq\":").Append(seq).Append(",\"Nodes\":[");
        for (int i = 0; i < nodes; i++)
        {
            if (i != 0) text.Append(',');
            text.Append("{\"Uid\":\"n").Append(i).Append("\",\"Id\":\"room").Append(i)
                .Append("\",\"Parent\":\"n").Append(Math.Max(0, i - 1))
                .Append("\",\"Flags\":[\"a\",\"b\",\"c\"],\"Cx\":").Append(i * 7 % 997).Append(",\"Cy\":").Append(i * 13 % 991)
                .Append(",\"Pad\":\"").Append(new string('x', 96)).Append("\"}");
        }
        return text.Append("]}").ToString();
    }

    static (long Levels, long Chars) CountWorldLines(IEnumerable<string> lines)
    {
        long levels = 0, chars = 0;
        foreach (var line in lines)
        {
            if (line.StartsWith("CSFJLEVEL|", StringComparison.Ordinal)) levels++;
            if (line.StartsWith("CSFJ", StringComparison.Ordinal)) chars += line.Length;
        }
        return (levels, chars);
    }

    public static int RunHost07(bool steam, int graphNodes, int mobs, int repeats)
    {
        log = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Sink(Lines).CreateLogger();
        Install(log);
        Reset();
        Call(Coordinator, "Initialize", log);
        Properties(typeof(dc.Entity), "maxLife dir __uid");
        Stub(Mobs.GetMethod("BuildMobStateTypeSignature", Static), nameof(MobText));
        Stub(Mobs.GetMethod("BuildHostMobStatePayload", Static), nameof(MobText));
        Stub(Mobs.GetMethod("GetWorldX", Static), nameof(Position));
        Stub(Mobs.GetMethod("GetWorldY", Static), nameof(Position));
        Hooks.Patch(AccessTools.Method(Csf, "CaptureWorld"),
            prefix: new HarmonyMethod(typeof(ChallengeSeedJoin), nameof(HostileCaptureBefore)),
            postfix: new HarmonyMethod(typeof(ChallengeSeedJoin), nameof(HostileCaptureAfter)));

        var (host, guest, _) = StartCachedRun(steam);
        Use(host);
        int seq = 0;
        foreach (var level in RunLevels) PublishLevel(host.Net, level, ++seq);
        const string id = "Throne";
        var graph = HostileGraph(id, seq, graphNodes);
        host.Net.SendLevelGraph(id, graph);
        var act = RequestActivation(host, guest, id, seq);
        Use(host);
        for (int i = 0; i < mobs; i++) HostBirth(host);

        // The legitimate first request: one capture, one transfer.
        Receive(host, new[] { act }, host.Connection, 2);
        var first = Await(() => Drain(host, "202"), "CSFJMOBPART|").Where(l => l.StartsWith("CSFJ")).ToArray();
        var firstCount = CountWorldLines(first);
        Check(hostileCaptures == 1 && firstCount.Levels == 1,
            $"HOST-07 first ACT served once (captures={hostileCaptures} levels={firstCount.Levels} transferChars={firstCount.Chars})");
        double firstCaptureMs = hostileCaptureClock.Elapsed.TotalMilliseconds;

        // The hostile guest: the identical valid ACT once per host frame.
        int before = hostileCaptures;
        hostileCaptureClock.Reset();
        long resentLevels = 0, resentChars = 0;
        var clock = Stopwatch.StartNew();
        var drainClock = new Stopwatch();
        for (int i = 0; i < repeats; i++)
        {
            drainClock.Start();
            Receive(host, new[] { act }, host.Connection, 2);
            drainClock.Stop();
            Thread.Sleep(16);
            var sent = CountWorldLines(Drain(host, "202"));
            resentLevels += sent.Levels; resentChars += sent.Chars;
        }
        Thread.Sleep(250);
        var tail = CountWorldLines(Drain(host, "202"));
        resentLevels += tail.Levels; resentChars += tail.Chars;
        clock.Stop();
        int captures = hostileCaptures - before;
        long elapsed = clock.ElapsedMilliseconds;
        long allowed = 11 + elapsed / 500;
        Console.WriteLine(FormattableString.Invariant($"HOST-07 transport={(steam ? "simSteam" : "memoryTCP")} graphChars={graph.Length} mobs={mobs} repeats={repeats} elapsedMs={elapsed} captures={captures} captureMsTotal={hostileCaptureClock.Elapsed.TotalMilliseconds:F1} captureMsFirst={firstCaptureMs:F2} gameThreadDrainMsTotal={drainClock.Elapsed.TotalMilliseconds:F1} resentTransfers={resentLevels} resentChars={resentChars}"));
        Check(captures <= allowed,
            $"HOST-07 repeated identical ACT is throttled: captures={captures} allowed<={allowed} in {elapsed} ms");
        Check(resentLevels <= allowed,
            $"HOST-07 repeated identical ACT does not resend the frozen transfer every frame: transfers={resentLevels} allowed<={allowed} in {elapsed} ms");

        // Variant: a fresh activation number and token on every frame (each is a valid, newer request).
        Thread.Sleep(1600);
        Drain(host, "202");
        var head = act.Substring(0, act.LastIndexOf('|') + 1);
        var request = Newtonsoft.Json.Linq.JObject.Parse(act.Substring(head.Length));
        long number = (long)request["Number"]!;
        string NextRequest()
        {
            request["Number"] = ++number;
            request["Token"] = Guid.NewGuid().ToString("N");
            return head + request.ToString(Newtonsoft.Json.Formatting.None);
        }
        before = hostileCaptures; resentLevels = 0;
        clock.Restart();
        for (int i = 0; i < repeats; i++)
        {
            Receive(host, new[] { NextRequest() }, host.Connection, 2);
            Thread.Sleep(16);
            resentLevels += CountWorldLines(Drain(host, "202")).Levels;
        }
        Thread.Sleep(250);
        resentLevels += CountWorldLines(Drain(host, "202")).Levels;
        clock.Stop();
        captures = hostileCaptures - before; elapsed = clock.ElapsedMilliseconds;
        allowed = 11 + elapsed / 500;
        Console.WriteLine(FormattableString.Invariant($"HOST-07 fresh-token variant repeats={repeats} elapsedMs={elapsed} captures={captures} transfers={resentLevels}"));
        Check(captures <= allowed && resentLevels <= allowed,
            $"HOST-07 fresh-token ACT flood is bounded: captures={captures} transfers={resentLevels} allowed<={allowed} in {elapsed} ms");

        // Control: after one refill period the guest's next request is served again (a dropped control only waits for the retry).
        Thread.Sleep(600);
        Drain(host, "202");
        before = hostileCaptures;
        Receive(host, new[] { NextRequest() }, host.Connection, 2);
        var served = CountWorldLines(Await(() => Drain(host, "202"), "CSFJMOBPART|"));
        Check(hostileCaptures - before == 1 && served.Levels == 1,
            $"HOST-07 a request after the refill is served (captures={hostileCaptures - before} levels={served.Levels})");
        Console.WriteLine($"HOST-07 passed={passed} failed={failed}");
        return failed;
    }
}
