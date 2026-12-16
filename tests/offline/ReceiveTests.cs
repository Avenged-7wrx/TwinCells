using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Serilog;
using TwinCells.Network;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static class ReceiveTests
{
    private static ReceiveInbox.Result Offer(ReceiveInbox q, string line, int actor = 0, string? world = null,
        long sequence = 0, bool handshake = false, bool terminal = false) =>
        q.Admit(line, actor, world, sequence, handshake, terminal, out _, out _);

    private static List<string> Drain(ReceiveInbox q)
    {
        var output = new List<string>();
        while (q.TryTake(false, out var item))
        {
            output.Add(item!.Line);
            q.Applied();
        }
        return output;
    }

    public static void TestPositionsSeparatedByPeerWorldRoomAndEdges(TestContext t)
    {
        var q = new ReceiveInbox();
        Offer(q, "a-old", 1, "A", 100);
        Offer(q, "other-actor", 2, "A", 3);
        Offer(q, "a-latest", 1, "A", 102);
        Offer(q, "reorder", 1, "A", 101);
        Offer(q, "duplicate", 1, "A", 102);
        Offer(q, "b", 1, "B", 103);
        Offer(q, "a-return", 1, "A", 104);
        Offer(q, "ZROOM|1|A|3");
        Offer(q, "room3", 1, "A", 105);
        q.PublishFence("RESTART|begin", out _, out _); // worker-published PT3R authority for the same world
        Offer(q, "same-seed", 1, "A", 106);
        Offer(q, "MOBHIT|edge");
        Offer(q, "after-hit", 1, "A", 107);
        Equal("a-latest,other-actor,b,a-return,ZROOM|1|A|3,room3,RESTART|begin,same-seed,MOBHIT|edge,after-hit",
            string.Join(",", Drain(q)), "admission order");
    }

    public static void TestPublishedAuthorityKeepsSameSeedBarrier(TestContext t)
    {
        var q = new ReceiveInbox();
        Offer(q, "before", 1, "PrisonStart", 10);
        q.PublishFence("RESTART|begin|2|-43|11|12", out _, out _);
        Offer(q, "after", 1, "PrisonStart", 11);
        True(q.TryTake(false, out var before) && before!.Barrier == 0, "old world stamp"); q.Applied();
        True(q.TryTake(false, out var cut) && cut!.PublishedAuthority && cut.Barrier == 1, "published boundary"); q.Applied();
        True(q.TryTake(false, out var after) && after!.Barrier == cut!.Barrier && after.World == before!.World, "same-name new world"); q.Applied();
    }

    public static void TestItemAndByteExhaustionRejectWholeLine(TestContext t)
    {
        var q = new ReceiveInbox(2, 60);
        Offer(q, "hit"); Offer(q, "die");
        Equal(ReceiveInbox.Result.Exhausted, q.Admit("overflow", 0, null, 0, false, false, out int count, out int bytes), "item limit");
        Equal(2, count, "count"); Equal(8, bytes, "wire bytes");
        Equal(ReceiveInbox.Result.Closed, Offer(q, "again"), "single failure edge");
        q = new ReceiveInbox(8, 6);
        Offer(q, "éé"); // five UTF-8 bytes with LF
        Equal(ReceiveInbox.Result.Exhausted, q.Admit("A", 0, null, 0, false, false, out count, out bytes), "byte limit");
        Equal(1, count, "byte exhaustion count"); Equal(5, bytes, "multibyte payload");
    }

    public static void TestReservedControlAndTerminalReceiptAtFullCapacity(TestContext t)
    {
        var q = new ReceiveInbox(2, 5);
        Offer(q, "a"); Offer(q, "bb");
        Equal(ReceiveInbox.Result.Accepted, Offer(q, "WELCOME", handshake:true), "reserved handshake");
        Equal(ReceiveInbox.Result.Accepted, Offer(q, "KICK", terminal:true), "reserved terminal");
        var done = q.FinishAtEof();
        Equal(ReceiveInbox.Result.Closed, Offer(q, "KICK", terminal:true), "duplicate terminal");
        foreach (string line in new[] { "WELCOME", "a", "bb", "KICK" })
        {
            bool control = line == "WELCOME" || line == "KICK";
            if (!control) True(!q.TryTake(true, out _), "EOF backlog took a reserved turn");
            True(q.TryTake(control, out var item) && item!.Line == line, "ordered service " + line);
            True(!done.IsCompleted, "callback still owns EOF " + line);
            q.Applied();
        }
        True(done.IsCompletedSuccessfully && q.Count == 0, "EOF released exactly once");
    }

    public static void TestPoseSlotsCannotConsumeMustKeepCapacity(TestContext t)
    {
        var q = new ReceiveInbox(2, 16);
        for (int i = 0; i < 64; i++) Offer(q, "pose", 1, i.ToString(), i + 1);
        Equal(ReceiveInbox.Result.PoseEvicted, Offer(q, "overflow", 1, "another", 66), "oldest sealed pose evicted");
        Equal(ReceiveInbox.Result.Accepted, Offer(q, "hit"), "reserved must-keep space");
        True(q.Count == 65, "no evicted FIFO event");
        var kept = Drain(q);
        Equal("overflow,hit", string.Join(",", kept.TakeLast(2)), "newest pose precedes the hit");
        q = new ReceiveInbox();
        for (int actor = 2; actor <= 4; actor++) Offer(q, "peer" + actor, actor, "A", 1);
        for (int i = 0; i < 256; i++) Offer(q, "move" + i, 1, i.ToString(), i + 1);
        var recent = Enumerable.Range(195, 61).Select(i => "move" + i);
        True(new[] { "peer2", "peer3", "peer4" }.Concat(recent).SequenceEqual(Drain(q)),
            "three live actors and the newest sealed poses survive ring wraparound");
    }

    public static void TestSlowLoadWhileConsumerIsStopped(TestContext t)
    {
        var q = new ReceiveInbox();
        var kept = new List<string>();
        string[] kinds = { "MOBREG", "MOBSTATE2", "MOBHIT", "MOBDIE", "ATK", "ANIM", "INTERDOOR", "RUNREADY" };
        for (int i = 0; i < 12_000; i++)
        {
            string line = kinds[i % kinds.Length] + "|" + i + "|" + new string('x', 500);
            Equal(ReceiveInbox.Result.Accepted, Offer(q, line), "slow load");
            kept.Add(line);
            for (int j = 0; j < 2; j++)
            {
                int sequence = i * 2 + j + 1;
                Offer(q, "pose|" + sequence, 1, "PrisonStart", sequence);
            }
        }
        q.KeepDepth(out int count, out int bytes);
        Equal(12_000, count, "paused reliable depth");
        Equal(kept.Sum(line => System.Text.Encoding.UTF8.GetByteCount(line) + 1), bytes, "retained reliable bytes");
        var drained = Drain(q);
        True(kept.SequenceEqual(drained.Where(line => !line.StartsWith("pose|"))), "12k reliable records intact");
        Equal("pose|24000", drained[^1], "latest state after slow load");
        int lastEvent = -1;
        foreach (var line in drained)
        {
            if (line.StartsWith("pose|"))
                Equal((lastEvent + 1) * 2, int.Parse(line.AsSpan(5)), "retained pose did not cross an edge");
            else lastEvent++;
        }
    }

    public static void TestFrameBudgetAndReservedServiceWithFakeClock(TestContext t)
    {
        long ticks = 0;
        var drain = new ReceiveDrain(() => ticks, 1_000_000);
        using var frame = drain.EnterFrame();
        using (drain.EnterFrame())
            Equal(0, drain.Run(_ => "nested title", (_,_)=>{}), "nested callback outside action");
        var reserved = new List<int>();
        int calls = 0;
        Equal(64, drain.Run(control => { if (control) reserved.Add(calls); calls++; return "hit"; },
            (_, _) => throw new Exception("unexpected overrun")), "item budget");
        True(reserved.SequenceEqual(Enumerable.Range(0,8).Select(n=>n*8)), "reserved slots");
        int overruns = 0;
        calls = 0;
        Equal(2, drain.Run(_ => {
            ticks += ++calls == 1 ? 250 : 1250;
            Equal(0, drain.Run(_ => "nested", (_,_)=>{}), "nested frame");
            return "LGRAPH";
        }, (kind, ms) => { Equal("LGRAPH", kind, "overrun action"); Equal(1.25, ms, "action duration"); overruns++; }),
            "deadline between actions");
        Equal(1, overruns, "one record");
        Equal(1, drain.Run(_ => { ticks += 1000; return "hit"; }, (_,_) => throw new Exception("exact 1 ms")), "deadline equality");
    }

    public static void TestIncompleteAdmissionCounterExcludesTerminalReceipt(TestContext t)
    {
        var q = new ReceiveInbox();
        Offer(q, "KICK", terminal:true);
        var eof = q.FinishAtEof();
        True(!eof.IsCompleted, "terminal outstanding");
        ReceiveLog.ObserveAdmission(default, Log.Logger, 1).GetAwaiter().GetResult();
        string first = ReceiveLog.Heartbeat("HB");
        var capacity = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var measured = ReceiveLog.ObserveAdmission(new ValueTask(capacity.Task), Log.Logger, 1);
        True(!measured.IsCompleted && first.Contains(" rxwait=0 "), "independent waits");
        capacity.SetResult();
        measured.GetAwaiter().GetResult();
        True(ReceiveLog.Heartbeat("HB").Contains(" rxwait=1 "), "measured incomplete admission");
        q.Retire();
        True(eof.IsCompletedSuccessfully, "retirement released terminal");
    }
}
