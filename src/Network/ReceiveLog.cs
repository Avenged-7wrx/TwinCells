using System;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Globalization;
using Serilog;

namespace TwinCells.Network;

internal static partial class ReceiveLog
{
    // Admission is synchronous, including nested story controls and restart markers.
    // Keep the framing tick independent of the PDOWN/LEVEL sentinel in PoseStamp.
    [ThreadStatic] internal static long? ReaderArrival;
    internal static long Arrival => ReaderArrival ?? Stopwatch.GetTimestamp();

    private static long _waits, _waitTicks, _coalesced, _poseDrops, _keepDrops;
    internal static void Coalesced() => Interlocked.Increment(ref _coalesced);
    internal static void PoseDrop() => Interlocked.Increment(ref _poseDrops);

    // Measure the actual transport handoff. Socket reads, the EOF receipt and the
    // handshake timer are outside it. A synchronous admission incurs no clock reads.
    internal static ValueTask ObserveAdmission(ValueTask admission, ILogger log, int backlog)
        => admission.IsCompletedSuccessfully ? ValueTask.CompletedTask : ObserveIncomplete(admission, log, backlog);

    private static async ValueTask ObserveIncomplete(ValueTask admission, ILogger log, int backlog)
    {
        long start = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _waits);
        try { await admission.ConfigureAwait(false); }
        finally
        {
            long elapsed = Stopwatch.GetTimestamp() - start;
            Interlocked.Add(ref _waitTicks, elapsed);
            log.Warning("[NetMod][Receive] capacity wait seconds={Seconds:F6} backlog={Backlog}", elapsed / (double)Stopwatch.Frequency, backlog);
        }
    }

    internal static string Heartbeat(string beat) => string.Create(CultureInfo.InvariantCulture,
        $"{beat} rxwait={Interlocked.Read(ref _waits)} rxwaitms={Interlocked.Read(ref _waitTicks) * 1000.0 / Stopwatch.Frequency:F3} rxcoal={Interlocked.Read(ref _coalesced)} rxposedrop={Interlocked.Read(ref _poseDrops)} rxkeepdrop={Interlocked.Read(ref _keepDrops)}");

    internal static void Exhausted(ILogger log, string kind, int count, int bytes, int incoming, int peer, int pendingRecords, string detail)
    {
        Interlocked.Increment(ref _keepDrops);
        log.Warning("[NetMod][Receive] exhausted kind={Kind:l} count={Count} bytes={Bytes} incomingBytes={Incoming} peer={Peer} pendingRecords={Records} action=disconnect{Detail:l}", kind, count, bytes, incoming, peer, pendingRecords, detail);
    }

    internal static void Overrun(ILogger? log, string kind, double elapsed) =>
        log?.Warning("[NetMod][Receive] action overrun kind={Kind:l} ms={Elapsed:F3}", kind, elapsed);

    internal static void Notice(ILogger log, string kind, int peer, string notice) =>
        log.Information("[NetMod][Receive] notice kind={Kind:l} peer={Peer} text={Notice:l}", kind, peer, notice);
}
