// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Text.Json;
using TwinCells.Restart;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static class RestartTests
{
    private const string Json = """{"LevelId":"PrisonStart","Seq":22,"Nodes":[{"Uid":"a|b"}],"PostGraphRandSeed":411}""";
    private static readonly string Begin = RestartWire.Begin(3, -443, 10, 20);
    private static readonly string Seed = RestartWire.Seed(3, 11, 2.345e-12);
    private static readonly string Graph = RestartWire.Graph(3, 22, Json);

    private static RestartPacket Packet(string line)
    {
        Equal(RestartDecode.Valid, RestartWire.Decode(line, out var packet), line);
        return packet;
    }

    private static RestartResult Deliver(RestartMachine<string> machine, string line, long now = 0)
    {
        var packet = Packet(line);
        string? parsed = null;
        if (packet.Kind == RestartKind.Graph)
        {
            using var document = JsonDocument.Parse(packet.Payload);
            var body = document.RootElement;
            if (RestartWire.ValidGraph(packet, body.GetProperty("Seq").GetInt64(),
                body.GetProperty("LevelId").GetString(), body.GetProperty("Nodes").GetArrayLength(),
                body.GetProperty("PostGraphRandSeed").GetDouble())) parsed = packet.Payload;
        }
        return machine.Receive(packet, parsed, now);
    }

    private static RestartMachine<string> Joined()
    {
        var machine = new RestartMachine<string>();
        Equal(RestartResult.Accepted, Deliver(machine, RestartWire.Baseline(0, 0, 0)), "join fence");
        return machine;
    }

    private static RestartMachine<string> CompletePair()
    {
        var machine = Joined();
        foreach (var line in new[] { Begin, Seed, Graph }) Equal(RestartResult.Accepted, Deliver(machine, line), line);
        return machine;
    }

    private static void Finish(RestartMachine<string> machine, long now)
    {
        True(machine.StartLoading(3, now), "start once");
        True(machine.RecordSeed(3, 11, now), "seed receipt");
        True(machine.RecordGraph(3, 22, now), "graph receipt");
        True(machine.TryCommit(3, true, now), "live");
    }

    public static void TestSixOrdersAndDuplicateLaunch(TestContext t)
    {
        var messages = new[] { Begin, Seed, Graph };
        foreach (var order in new[] { "012", "021", "102", "120", "201", "210" })
        {
            var machine = Joined();
            int launches = 0, ordinaryClaims = 0;
            for (int i = 0; i < 3; i++)
            {
                var line = messages[order[i] - '0'];
                Equal(RestartResult.Accepted, Deliver(machine, line, i), order);
                Equal(RestartResult.Duplicate, Deliver(machine, line, i), order + " collecting duplicate");
                if (!machine.BlocksOrdinary) ordinaryClaims++;
                if (machine.TryClaim(i, 10, 20, true) && machine.StartLoading(3, i)) launches++;
                Equal(i == 2 ? 1 : 0, launches, order + " launches after each fragment");
            }
            foreach (var line in messages)
            {
                Equal(RestartResult.Duplicate, Deliver(machine, line, 3), "duplicate in native load");
                if (!machine.BlocksOrdinary) ordinaryClaims++;
                True(!machine.TryClaim(3, 0, 0, true) && !machine.StartLoading(3, 3), "one claim and native call");
            }
            Equal(0, ordinaryClaims, "restart guard in all " + order + " prefixes");
            True(!machine.TryCommit(3, true, 3), "hero alone is insufficient");
            True(!machine.RecordSeed(3, 12, 3), "reject unrelated seed receipt");
            True(machine.RecordGraph(3, 22, 3), "graph receipt first");
            True(!machine.RecordGraph(3, 22, 3), "graph receipt once");
            True(!machine.TryCommit(3, true, 3), "both receipts required");
            True(machine.RecordSeed(3, 11, 3), "exact seed");
            True(!machine.TryCommit(3, false, 3), "new ready world required");
            True(machine.TryCommit(3, true, 3), "single commit");
            foreach (var line in messages)
                Equal(RestartResult.Duplicate, Deliver(machine, line, 4), "duplicate after commit");
            True(!machine.TryClaim(4, 0, 0, true) && !machine.TryCommit(3, true, 4), "commit and launch never replay");
            True(!machine.BlocksOrdinary, "ordinary next run resumes");
        }
    }

    public static void TestGraphHeaderReservesBeforeParse(TestContext t)
    {
        var m = Joined();
        Equal(RestartResult.Accepted, m.ObserveGraphHeader(3, 22), "valid header arms fence before parse");
        True(m.BlocksOrdinary && m.Graph == null, "ordinary launch blocked during parse");
        Deliver(m, Begin, 23);
        Deliver(m, Seed, 24);
        True(!m.TryClaim(25, 0, 0, true), "partial graph cannot claim");
        Equal(RestartResult.Rejected, m.ObserveGraphHeader(2, 26), "superseded generation skipped before parse");
        Equal(RestartResult.Failed, Deliver(m, Graph, 10022), "budget includes decode");
        var closed = Joined();
        closed.ObserveGraphHeader(3, 0);
        closed.Close();
        Equal(RestartResult.Rejected, Deliver(closed, Graph, 2), "old parse completion after teardown");
        var complete = CompletePair();
        complete.TryClaim(0, 0, 0, true);
        Finish(complete, 0);
        Equal(RestartResult.Accepted, complete.ObserveGraphHeader(3, 1), "can compare post-commit payload");
        Equal(RestartResult.Duplicate, complete.Receive(Packet(Graph), null, 1), "duplicate can skip DTO parse");
        True(!complete.BlocksOrdinary, "late graph does not re-arm");
    }

    public static void TestGenerationAndSequenceFloors(TestContext t)
    {
        var machine = new RestartMachine<string>();
        Equal(RestartResult.Accepted, Deliver(machine, RestartWire.Baseline(2, 8, 19)), "fresh replay fence");
        Equal(RestartResult.Duplicate, Deliver(machine, RestartWire.Baseline(2, 8, 19)), "same baseline");
        Equal(RestartResult.Rejected, Deliver(machine, RestartWire.Baseline(4, 999, 999)), "baseline cannot jump on existing connection");
        True(!machine.BlocksOrdinary && !machine.TryClaim(0, 0, 0, true), "baseline ordinary replay");
        Equal(RestartResult.Rejected, Deliver(machine, RestartWire.Seed(2, 999, 1)), "at baseline g");
        Equal(RestartResult.Accepted, Deliver(machine, Seed), "current seed");
        Equal(RestartResult.Rejected, Deliver(machine, RestartWire.Seed(1, 999, 1)), "old g high seq");
        Equal(RestartResult.Rejected, Deliver(machine, RestartWire.Graph(1, 999, Json.Replace("22", "999"))),
            "old graph cannot install a higher sequence or affect the current floor");
        Equal(RestartResult.Rejected, Deliver(machine, RestartWire.Fail(2, "old")), "old failure");
        Equal(RestartResult.Accepted, Deliver(machine, Graph), "current graph");
        Equal(RestartResult.Accepted, Deliver(machine, Begin), "current begin");
        True(!machine.TryClaim(0, 10, 20, false), "native readiness");
        True(machine.TryClaim(0, 10, 20, true), "stale high sequence did not poison claim");
        Finish(machine, 0);
        Equal(RestartResult.Duplicate, Deliver(machine, RestartWire.Baseline(3, 10, 20)), "current committed replay re-acknowledged");
        Equal(RestartResult.Rejected, Deliver(machine, RestartWire.Baseline(3, 8, 19)), "committed floors must match");
        Equal(RestartPhase.Committed, machine.Phase, "HELLO retry keeps world committed");
        var nextBegin = RestartWire.Begin(4, 99, 11, 22);
        Equal(RestartResult.Accepted, Deliver(machine, nextBegin), "next boundary");
        Equal(RestartResult.Rejected, Deliver(machine, Graph), "prior graph is stale");
        Equal(RestartResult.Accepted, Deliver(machine, RestartWire.Seed(4, 12, 17)), "second seed");
        Equal(RestartResult.Accepted, Deliver(machine, RestartWire.Graph(4, 23, Json.Replace("22", "23"))), "second graph");
        True(machine.TryClaim(1, 11, 22, true) && machine.StartLoading(4, 1), "consecutive restart launches once");
        True(!machine.RecordSeed(3, 11, 1), "old native callback");
        True(machine.RecordSeed(4, 12, 1) && machine.RecordGraph(4, 23, 1) && machine.TryCommit(4, true, 1), "consecutive restart live");

        foreach (var sequence in new[] { new[] { Begin, RestartWire.Seed(3, 10, 0) },
            new[] { Graph, RestartWire.Begin(3, 99, 0, 22) } })
        {
            var floored = Joined();
            Deliver(floored, sequence[0]);
            Equal(RestartResult.Failed, Deliver(floored, sequence[1]), "floor equality");
            True(!floored.TryClaim(1, 0, 0, true), "floor cannot launch");
        }
        foreach (var watermarks in new[] { (11L, 0L), (0L, 22L) })
        {
            var floored = CompletePair();
            True(!floored.TryClaim(0, watermarks.Item1, watermarks.Item2, true), "local watermark equality");
            Equal("sequence-at-watermark", floored.Failure, "preserve ordinary watermark");
        }
    }

    public static void TestConflictsAndTerminalFailures(TestContext t)
    {
        foreach (var conflict in new[] { RestartWire.Begin(3, 90, 10, 20), RestartWire.Seed(3, 11, 9),
            RestartWire.Graph(3, 22, Json.Replace("a|b", "c")), RestartWire.Seed(4, 31, 33), RestartWire.Fail(3, "host-failure") })
        {
            var m = CompletePair();
            Equal(RestartResult.Failed, Deliver(m, conflict), "conflict " + conflict);
            True(!m.TryClaim(1, 0, 0, true) && m.BlocksOrdinary, "failed transactions cannot launch");
        }
        var claimed = CompletePair();
        True(claimed.TryClaim(0, 0, 0, true), "pair is pinned before native launch");
        foreach (string line in new[] { Begin, Seed, Graph })
            Equal(RestartResult.Duplicate, Deliver(claimed, line, 1), "duplicate after claim and before launch");
        True(claimed.BlocksOrdinary && !claimed.TryClaim(1, 0, 0, true), "claim remains exclusive");
        True(claimed.StartLoading(3, 1), "claimed pair launches once");
        Equal(RestartResult.Failed, Deliver(claimed, RestartWire.Graph(3, 22, Json.Replace("a|b", "c")), 2),
            "conflicting in-flight graph invalidates the load");
        True(!claimed.TryCommit(3, true, 3) && !claimed.StartLoading(3, 3), "failed load cannot commit or relaunch");

        var live = CompletePair();
        live.TryClaim(0, 0, 0, true);
        Finish(live, 0);
        Equal(RestartResult.Rejected, Deliver(live, RestartWire.Seed(3, 99, 1), 1), "conflict after commit");
        Equal(RestartPhase.Committed, live.Phase, "committed authority survives late conflicting data");

        var loading = CompletePair();
        True(loading.TryClaim(0, 0, 0, true) && loading.StartLoading(3, 0), "claim before native failure");
        loading.Fail(2, "stale-callback");
        Equal(RestartPhase.Loading, loading.Phase, "old callback cannot fail this load");
        loading.Fail(3, "native-failure");
        True(!loading.RecordGraph(3, 22, 1) && !loading.TryCommit(3, true, 1) && !loading.StartLoading(3, 1), "native failure terminal");
        Equal(RestartPhase.Loading, loading.FailedPhase, "phase of native failure");
        Equal(RestartResult.Rejected, Deliver(loading, Begin), "duplicate after failure");
        var arrivedFirst = Joined();
        Equal(RestartResult.Failed, Deliver(arrivedFirst, RestartWire.Fail(3, "native-failure")), "fail before begin");
        Equal(RestartResult.Rejected, Deliver(arrivedFirst, Begin), "late begin cannot resurrect");
    }

    public static void TestDeadlinesAndRequests(TestContext t)
    {
        var machine = Joined();
        Deliver(machine, Seed, 50);
        machine.DueRequests(1049, out var seed, out var graph);
        True(!seed && !graph, "one second request cadence");
        machine.DueRequests(1050, out seed, out graph);
        True(!seed && graph, "graph request includes begin in reply");
        machine.DueRequests(1051, out seed, out graph);
        True(!seed && !graph, "no per-frame request");
        Deliver(machine, Graph, 1100);
        machine.DueRequests(2050, out seed, out graph);
        True(seed && !graph, "one request if only begin missing");
        Deliver(machine, Seed, 10049);
        Equal(RestartResult.Failed, Deliver(machine, Begin, 10050), "deadline wins tie on last fragment");
        True(!machine.TryClaim(10050, 0, 0, true), "no late claim");
        var claimAtDeadline = CompletePair();
        True(!claimAtDeadline.TryClaim(10000, 0, 0, true), "deadline wins tie on claim");
        var justInTime = CompletePair();
        True(justInTime.TryClaim(9999, 0, 0, true), "claim just inside collection budget");
        True(justInTime.StartLoading(3, 29000), "claim to native load does not reset budget");
        long due = 9999 + RestartMachine<string>.ClaimToLiveMs;
        True(justInTime.RecordSeed(3, 11, due - 1) && justInTime.RecordGraph(3, 22, due - 1), "last live receipts in time");
        True(!justInTime.TryCommit(3, true, due), "deadline wins tie on live world");
        Equal("live-timeout", justInTime.Failure, "load deadline");
        var claimed = CompletePair();
        claimed.TryClaim(0, 0, 0, true);
        True(!claimed.StartLoading(3, RestartMachine<string>.ClaimToLiveMs), "delayed native launch expires");
    }

    public static void TestSupersededConnection(TestContext t)
    {
        var old = CompletePair();
        old.TryClaim(0, 0, 0, true);
        old.Close();
        var replacement = CompletePair(); // New connection may reuse IDs and generation.
        True(!old.StartLoading(3, 1) && !old.RecordSeed(3, 11, 1), "torn-down deferred call");
        Equal(RestartResult.Rejected, Deliver(old, RestartWire.Fail(3, "late")), "late old fail");
        Equal(RestartResult.Rejected, Deliver(old, RestartWire.Seed(9, 999, 17)), "closed client cannot arm");
        True(replacement.TryClaim(1, 0, 0, true), "fresh independent connection");
        Finish(replacement, 1);
        Equal(RestartPhase.Committed, replacement.Phase, "replacement live");
    }

    public static void TestWireFramingAndGraphValidation(TestContext t)
    {
        Equal("RESTART|begin|3|-443|10|20", Begin, "invariant begin grammar");
        var parsedSeed = Packet(Seed);
        Equal(2.345e-12, parsedSeed.Rng, "RNG precision");
        Equal(Json, Packet(Graph).Payload, "graph JSON may contain pipes");
        Equal(RestartKind.SeedRequest, Packet(RestartWire.Request(3, true)).Kind, "seed request");
        Equal(RestartKind.GraphRequest, Packet(RestartWire.Request(3, false)).Kind, "graph request");
        Equal(0L, Packet(RestartWire.Baseline(0, 0, 0)).Generation, "fresh session baseline");
        foreach (string line in new[] { "HXSYNC|1", "LSEED|PrisonStart|3.3", "LSEED|Challenge|99|1.1",
            "LGRAPH|" + Json, "LGRAPHREQ|PrisonStart", "LSEEDREQ|Challenge" })
            Equal(RestartDecode.Ordinary, RestartWire.Decode(line, out _), "ordinary " + line);
        foreach (string line in new[] { "RESTART|45", "RESTART|begin|0|1|0|0", "RESTART|begin|2|1|0",
            "RESTART|begin|2|1|0|-1", "RESTART|fail|1|hello there", "RESTART|fail|1|a\nb",
            "RESTART|baseline|2|0|0|extra", "LSEEDREQ|PrisonStart|0", "LGRAPHREQ|Challenge|1",
            "LSEED|PrisonStart|999|NaN|5", "LSEED|PrisonStart|1|1e999|3", "LSEED|Challenge|1|9|3",
            "LSEED|PrisonStart|0|9|3", "LGRAPH|R|0|1|{}", "LGRAPH|R|1|0|{}", "LGRAPH|R|2|1|",
            RestartWire.Graph(1, 1, new string('x', RestartWire.MaxGraphChars + 1)) })
            Equal(RestartDecode.Invalid, RestartWire.Decode(line, out _), "malformed restart line");
        var packet = Packet(Graph);
        True(RestartWire.ValidGraph(packet, 22, "PrisonStart", 1, 411), "graph header matches");
        True(!RestartWire.ValidGraph(packet, 21, "PrisonStart", 1, 411), "seq mismatch");
        True(!RestartWire.ValidGraph(packet, 22, "Challenge", 1, 411), "different world");
        True(!RestartWire.ValidGraph(packet, 22, "PrisonStart", 4097, 411), "oversized graph");
        True(!RestartWire.ValidGraph(packet, 22, "PrisonStart", 1, null), "missing post RNG");
        True(!RestartWire.ValidGraph(packet, 22, "PrisonStart", 1, double.PositiveInfinity), "finite post RNG");
        Equal(RestartResult.Failed, Deliver(Joined(), RestartWire.Graph(3, 23, Json)),
            "malformed graph cannot reach claim");
    }
}
