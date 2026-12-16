using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using TwinCells.Loading;
using Range = TwinCells.Loading.LevelAssetReadAhead.Range;

public static class LevelLoadPreparationFixture
{
    private sealed class HeldRanges : IReadOnlyList<Range>, IDisposable
    {
        internal readonly ManualResetEventSlim Started = new(), Release = new();
        public int Count => 1;
        public Range this[int index] => new(0, 4096);
        public IEnumerator<Range> GetEnumerator()
        {
            Started.Set();
            Release.Wait(TimeSpan.FromSeconds(10));
            yield return this[0];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public void Dispose() { Started.Dispose(); Release.Dispose(); }
    }

    private sealed class FaultedRanges : IReadOnlyList<Range>
    {
        public int Count => 1;
        public Range this[int index] => throw new InvalidOperationException("unexpected read failure");
        public IEnumerator<Range> GetEnumerator() => throw new InvalidOperationException("unexpected read failure");
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void WaitFor(LevelAssetReadAhead.Job job) =>
        Check(SpinWait.SpinUntil(() => job.End != 0, TimeSpan.FromSeconds(10)), "worker did not finish");

    public static void Run(string file)
    {
        var worker = new LevelAssetReadAhead();
        var capped = new LevelAssetReadAhead.Job(file, new Range[] { new(-1, int.MaxValue), new(1, 15 * 1024 * 1024) });
        worker.Enqueue(capped);
        WaitFor(capped);
        Check(capped.Start > 0 && capped.End >= capped.Start && capped.Status == "limit" && capped.Bytes == LevelAssetReadAhead.MaxBytes,
            "read-ahead exceeded its budget or missed the valid file range");
        Console.WriteLine($"PASS bounded ranged reads bytes={capped.Bytes} elapsedMs={capped.End - capped.Start}");

        using var held = new HeldRanges();
        var running = new LevelAssetReadAhead.Job(file, held);
        var replaced = new LevelAssetReadAhead.Job(file, new Range[] { new(0, 4096) });
        var latest = new LevelAssetReadAhead.Job(file, new Range[] { new(4096, 4096) });
        try
        {
            worker.Enqueue(running);
            Check(held.Started.Wait(TimeSpan.FromSeconds(10)), "first worker never reached the file read");
            worker.Enqueue(replaced);
            worker.Enqueue(latest);
            Check(replaced.Start == 0 && latest.Start == 0, "replacement started while an old worker held the slot");
        }
        finally { held.Release.Set(); }
        WaitFor(running);
        WaitFor(latest);
        Check(running.Status == "cancelled" && running.Bytes == 0 && replaced.Start == 0 && replaced.Bytes == 0 &&
            latest.Status == "done" && latest.Bytes == 4096, "cancelled or superseded asset read published work");
        Console.WriteLine($"PASS one worker, replaced target never started, latest target bytes={latest.Bytes}");

        var cancelled = new LevelAssetReadAhead.Job(file, new Range[] { new(0, 8192) });
        cancelled.Cancel();
        worker.Enqueue(cancelled);
        WaitFor(cancelled);
        Check(cancelled.Start == 0 && cancelled.Status == "cancelled" && cancelled.Bytes == 0, "aborted job read bytes");
        Console.WriteLine("PASS abort before worker start");

        var reports = 0;
        var resilient = new LevelAssetReadAhead(ex =>
        {
            if (ex is InvalidOperationException { Message: "unexpected read failure" }) Interlocked.Increment(ref reports);
            throw new Exception("test diagnostic failure");
        });
        var faulted = new LevelAssetReadAhead.Job(file, new FaultedRanges());
        resilient.Enqueue(faulted);
        WaitFor(faulted);
        var recovery = new LevelAssetReadAhead.Job(file, new Range[] { new(0, 4096) });
        resilient.Enqueue(recovery);
        WaitFor(recovery);
        Check(faulted.Status == "cancelled" && reports == 1 && recovery.Status == "done" && recovery.Bytes == 4096,
            "unexpected worker fault escaped cancellation, was reported more than once, or blocked the next job");
        Console.WriteLine("PASS unexpected worker failure cancelled and reported once, and next job completed");
    }
}
