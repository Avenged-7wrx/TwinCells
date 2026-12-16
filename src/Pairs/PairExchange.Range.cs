using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;

namespace TwinCells.Pairs;

internal sealed partial class PairExchange
{
    // At most twelve data records plus END can be queued by either supplier.
    // A window close or HEAD change invalidates all frames of the old request.
    private readonly MemoryStream rangeData = new();
    private string? rangeStart;
    private int rangeId, rangeEntries, rangeBytes, rangeWireBytes;
    internal int ReceivedHistoryBytes { get; private set; }
    internal int ReceivedHeaders { get; private set; }
    private int TransferLimit(string kind) => kind == "header" ? Store.Limits.ManifestBytes : PairWire.Limit(kind);
    private static string Decimal(int n) => n.ToString(CultureInfo.InvariantCulture);

    private void ReceiveAllowance(int bytes,int entries)
    {
        if (bytes > Store.Limits.HistoryBytes - ReceivedHistoryBytes ||
            entries > Store.Limits.ReceivedEntries - ReceivedHeaders)
            throw new InvalidDataException("Pair header allowance exhausted. Reconnect to resume verified headers.");
        ReceivedHistoryBytes += bytes;
        ReceivedHeaders += entries;
    }

    private void CancelRange()
    {
        rangeStart = null;
        rangeData.SetLength(0);
    }

    private bool RangeMatches(string rev,string id) =>
        rangeStart != null && rev == remote && id == Decimal(rangeId);

    private void RequestRange(string start)
    {
        var limits = Store.Limits;
        rangeEntries = Math.Min(limits.BatchEntries,limits.ReceivedEntries - ReceivedHeaders);
        rangeBytes = limits.BatchBytes;
        rangeWireBytes = Math.Min(limits.BatchWireBytes,limits.HistoryBytes - ReceivedHistoryBytes);
        rangeData.SetLength(0);
        rangeStart = start;
        rangeId = checked(rangeId + 1);
        Emit("RANGE",remote,Decimal(rangeId),start,Store.VerifiedPrefix ?? Empty,Decimal(rangeEntries),Decimal(rangeBytes),Decimal(rangeWireBytes));
    }

    private void ServeRange(string[] f)
    {
        int id = PairWire.Number(f[4],int.MaxValue);
        string? hash = PairWire.Hash(f[5]);
        var stop = f[6] == Empty ? null : PairWire.Hash(f[6]);
        int entries = Math.Min(PairWire.Number(f[7],PairHistoryLimits.Default.BatchEntries),Store.Limits.BatchEntries);
        int bytes = Math.Min(PairWire.Number(f[8],PairHistoryLimits.Default.BatchBytes),Store.Limits.BatchBytes);
        int wireBytes = Math.Min(PairWire.Number(f[9],PairHistoryLimits.Default.BatchWireBytes),Store.Limits.BatchWireBytes);
        if (entries == 0 || bytes == 0 || wireBytes == 0) throw PairWire.Bad();

        using var plain = new MemoryStream();
        var ends = new List<int>();
        string reason = "next";
        Span<byte> size = stackalloc byte[4];
        int totalBytes = 0;
        while (hash != null && hash != stop && ends.Count < entries)
        {
            if (!Store.HasHeader(hash)) { reason = "gap"; break; }
            var header = Store.HeaderBytes(hash);
            // The frame size limits transmission chunks, not individual manifests in a range.
            if (header.Length > bytes - totalBytes) { reason = "single"; break; }
            var manifest = Store.ReadHeader(hash,header);
            BinaryPrimitives.WriteInt32LittleEndian(size,header.Length);
            plain.Write(size); plain.Write(header);
            ends.Add((int)plain.Length);
            totalBytes += header.Length;
            hash = manifest.Parent;
        }
        if (ends.Count > 0)
        {
            // Incompressible manifests still respect the transport mailbox cap.
            int count = ends.Count;
            using var packed = new MemoryStream();
            while (true)
            {
                packed.SetLength(0);
                using (var zip = new DeflateStream(packed,CompressionLevel.Fastest,true))
                    zip.Write(plain.GetBuffer().AsSpan(0,ends[count-1]));
                if (packed.Length <= wireBytes) break;
                if (count == 1) { Emit("RANGE_END",announced,Decimal(id),"single"); return; }
                count /= 2;
            }
            int length = (int)packed.Length;
            for (int pos = 0; pos < length && MayTransfer; pos += PairWire.Chunk)
                Emit("RANGE_DATA",announced,Decimal(id),Decimal(pos),
                    Convert.ToBase64String(packed.GetBuffer(),pos,Math.Min(PairWire.Chunk,length-pos)));
            // The receiver discovers the next address from verified bytes.
            SentBytes += length;
            reason = "next";
        }
        if (MayTransfer) Emit("RANGE_END",announced,Decimal(id),reason);
    }

    private void ReceiveRangeData(string[] f)
    {
        int pos = PairWire.Number(f[5],rangeWireBytes);
        var data = PairWire.Bytes(f[6],PairWire.Chunk);
        if (pos != rangeData.Length || data.Length == 0 || data.Length > rangeWireBytes-pos) throw PairWire.Bad();
        ReceiveAllowance(data.Length,0);
        ReceivedBytes += data.Length;
        rangeData.Write(data);
    }

    private void FinishRange(string reason)
    {
        var start = rangeStart!;
        if (rangeData.Length == 0)
        {
            CancelRange();
            if (reason == "single") { BeginPull("header",start); return; }
            if (reason != "gap") throw PairWire.Bad();
            skippedHeaders.Add(start);
        }
        else
        {
            if (reason != "next") throw PairWire.Bad();
            rangeData.Position = 0;
            using var zip = new DeflateStream(rangeData,CompressionMode.Decompress,true);
            string? hash = start;
            int count = 0, bytes = 0;
            Span<byte> length = stackalloc byte[4];
            while (zip.Read(length[..1]) != 0)
            {
                if (!MayTransfer) { CancelRange(); return; }
                zip.ReadExactly(length[1..]);
                int size = BinaryPrimitives.ReadInt32LittleEndian(length);
                if (hash == null || ++count > rangeEntries || size < 1 || size > rangeBytes-bytes ||
                    size > Store.Limits.ManifestBytes) throw PairWire.Bad();
                bytes += size;
                var header = new byte[size];
                zip.ReadExactly(header);
                ReceiveAllowance(0,1);
                var manifest = Store.HasHeader(hash) ? Store.ReadHeader(hash,header) : Store.KeepHeader(hash,header);
                hash = manifest.Parent;
            }
            if (count == 0) throw PairWire.Bad();
            CancelRange();
        }
        Advance();
    }
}
