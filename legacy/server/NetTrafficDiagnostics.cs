using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using Serilog;
using TwinCells.Diagnostics;

namespace DeadCellsMultiplayerMod.Network;

/// <summary>Allocation-free aggregate transport diagnostics. Individual packets are never logged.</summary>
internal static class NetTrafficDiagnostics
{
    private static long _sentLines;
    private static long _sentPackets;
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
        Interlocked.Increment(ref _sentPackets);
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
        Interlocked.Add(ref _sentPackets, batch.SentPackets);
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

    internal enum FlushReason { Frame, Urgent, Cap, Bypass }

    // Measure the coalescer's output separately from successful transport writes.
    internal static void RecordFlush(FlushReason reason, int lines)
    {
        if (lines > 0) FlushWindow.Instance.Add(reason, lines);
    }

    private sealed class FlushWindow : PerfCounters.Field
    {
        internal static readonly FlushWindow Instance = new();
        private readonly long[] _totals = new long[4];

        private FlushWindow() : base("linesPerPacket") => PerfCounters.Register("SEND", this);

        // Keep each packet (high half) and all its lines (low half) in the same window,
        // even when a writer and a frame thread are recording during a drain.
        internal void Add(FlushReason reason, int lines) =>
            Interlocked.Add(ref _totals[(int)reason], (1L << 32) + lines);

        internal override bool Drain(StringBuilder line)
        {
            long lines = 0, packets = 0;
            Span<uint> counts = stackalloc uint[_totals.Length];
            for (int i = 0; i < counts.Length; i++)
            {
                long sample = Interlocked.Exchange(ref _totals[i], 0);
                lines += (uint)sample;
                counts[i] = (uint)(sample >> 32);
                packets += counts[i];
            }
            if (packets == 0) return false;
            line.Append(CultureInfo.InvariantCulture,
                $" coalescedLines={lines} coalescedPackets={packets} linesPerPacket={(double)lines / packets:0.###}");
            line.Append(CultureInfo.InvariantCulture,
                $" frame={counts[(int)FlushReason.Frame]} urgent={counts[(int)FlushReason.Urgent]} cap={counts[(int)FlushReason.Cap]} bypass={counts[(int)FlushReason.Bypass]}");
            return true;
        }
    }

    private static ILogger? _perfLogger;
    private static string? _perfRole;
    private static long _perfTicks;

    private static void WritePerf(string line) => Volatile.Read(ref _perfLogger)?.Information("{Line:l}", line);

    // Interned names for the three roles. No boxing on the normal send path.
    internal static string RoleName(NetRole role) => role switch
    {
        NetRole.Host => nameof(NetRole.Host),
        NetRole.Client => nameof(NetRole.Client),
        NetRole.None => nameof(NetRole.None),
        _ => role.ToString()
    };

    public static void TryFlush(ILogger log, string role)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = Volatile.Read(ref _lastFlushTicks);
        if (previous != 0 && now - previous < Stopwatch.Frequency * 5L)
            return;
        if (Interlocked.CompareExchange(ref _lastFlushTicks, now, previous) != previous) return;

        // Frames, sends and receive callbacks come here. They only claim the window.
        Volatile.Write(ref _perfTicks, now);
        Volatile.Write(ref _perfRole, role);
        Volatile.Write(ref _perfLogger, log);
        PerfCounters.Queue(now, WriteTraffic);
    }

    private static void WriteTraffic()
    {
        var role = Volatile.Read(ref _perfRole);
        var sentLines = Interlocked.Exchange(ref _sentLines, 0);
        var sentPackets = Interlocked.Exchange(ref _sentPackets, 0);
        var sentBytes = Interlocked.Exchange(ref _sentBytes, 0);
        var receivedLines = Interlocked.Exchange(ref _receivedLines, 0);
        var receivedBytes = Interlocked.Exchange(ref _receivedBytes, 0);
        var sendErrors = Interlocked.Exchange(ref _sendErrors, 0);
        var budgetDrops = Interlocked.Exchange(ref _budgetDrops, 0);

        Volatile.Read(ref _perfLogger)?.Information(
            "[NetTraffic] PERF role={Role} sentLines={SentLines} sentPackets={SentPackets} sentBytes={SentBytes} receivedLines={ReceivedLines} receivedBytes={ReceivedBytes} sendErrors={SendErrors} budgetDrops={BudgetDrops}",
            role ?? string.Empty,
            sentLines,
            sentPackets,
            sentBytes,
            receivedLines,
            receivedBytes,
            sendErrors,
            budgetDrops);

        // The time of the claim. The clock or the deadline of this moment can be another window.
        PerfCounters.TryFlush(WritePerf, role, Volatile.Read(ref _perfTicks));
    }
}
