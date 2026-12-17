using System.Diagnostics;
using System.Threading;
using Serilog;

namespace DeadCellsMultiplayerMod.Network;

/// <summary>Allocation-free aggregate transport diagnostics. Individual packets are never logged.</summary>
internal static class NetTrafficDiagnostics
{
    private static long _sentLines;
    private static long _sentBytes;
    private static long _receivedLines;
    private static long _receivedBytes;
    private static long _sendErrors;
    private static long _budgetDrops;
    private static long _lastFlushTicks;

    // Transport payload, including framing. Only datagrams can end a line
    // without LF. A TCP read can split both a line and a UTF-8 scalar.
    internal static int Lines(ReadOnlySpan<byte> payload, bool datagram) =>
        payload.Count((byte)'\n') + (datagram && !payload.IsEmpty && payload[^1] != '\n' ? 1 : 0);

    public static void RecordSent(ReadOnlySpan<byte> payload)
    {
        Interlocked.Add(ref _sentLines, Lines(payload, true));
        Interlocked.Add(ref _sentBytes, payload.Length);
    }

    public static void RecordReceived(ReadOnlySpan<byte> payload, bool datagram)
    {
        Interlocked.Add(ref _receivedLines, Lines(payload, datagram));
        Interlocked.Add(ref _receivedBytes, payload.Length);
    }

    internal static void RecordWorker(WorkerTraffic batch)
    {
        Interlocked.Add(ref _sentLines, batch.SentLines);
        Interlocked.Add(ref _sentBytes, batch.SentBytes);
        Interlocked.Add(ref _receivedLines, batch.ReceivedLines);
        Interlocked.Add(ref _receivedBytes, batch.ReceivedBytes);
    }

    public static void RecordSendError()
    {
        Interlocked.Increment(ref _sendErrors);
    }

    public static void RecordBudgetDrop()
    {
        Interlocked.Increment(ref _budgetDrops);
    }

    public static void TryFlush(ILogger log, string role)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref _lastFlushTicks);
        if (previous != 0 && now - previous < Stopwatch.Frequency * 5L)
            return;
        if (Interlocked.CompareExchange(ref _lastFlushTicks, now, previous) != previous) return;

        var sentLines = Interlocked.Exchange(ref _sentLines, 0);
        var sentBytes = Interlocked.Exchange(ref _sentBytes, 0);
        var receivedLines = Interlocked.Exchange(ref _receivedLines, 0);
        var receivedBytes = Interlocked.Exchange(ref _receivedBytes, 0);
        var sendErrors = Interlocked.Exchange(ref _sendErrors, 0);
        var budgetDrops = Interlocked.Exchange(ref _budgetDrops, 0);

        log.Information(
            "[NetTraffic] PERF role={Role} sentLines={SentLines} sentBytes={SentBytes} receivedLines={ReceivedLines} receivedBytes={ReceivedBytes} sendErrors={SendErrors} budgetDrops={BudgetDrops}",
            role ?? string.Empty,
            sentLines,
            sentBytes,
            receivedLines,
            receivedBytes,
            sendErrors,
            budgetDrops);
    }
}
