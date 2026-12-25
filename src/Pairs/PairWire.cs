using System.Globalization;
using System.Security.Cryptography;

namespace TwinCells.Pairs;

// Production limits are immutable per store. The bounded checker uses the same
// policies with small graphs and byte sizes. Frame size stays wire-compatible.
internal sealed record PairHistoryLimits(int WalkEntries = PairStore.HistoryLimit,
    int HistoryEntries = PairStore.HistoryLimit, int ReceivedEntries = PairStore.HistoryLimit,
    int HistoryBytes = PairStore.HistoryBytesLimit, int ManifestBytes = PairStore.HeaderLimit,
    int BatchEntries = 1024, int BatchBytes = 2 * 1024 * 1024, int BatchWireBytes = 12 * PairWire.Chunk)
{
    internal static readonly PairHistoryLimits Default = new();
    internal void Validate()
    {
        if (WalkEntries < 1 || HistoryEntries < 1 || ReceivedEntries < 1 || HistoryBytes < 1 ||
            ManifestBytes is < 1 or > PairStore.HeaderLimit || BatchEntries is < 1 or > 1024 ||
            BatchBytes is < 1 or > 2 * 1024 * 1024 || BatchWireBytes is < 1 or > 12 * PairWire.Chunk)
            throw new ArgumentOutOfRangeException(nameof(PairHistoryLimits));
    }
}

// One reliable pull at a time per direction. The receiver chooses the next offset;
// queued text and partial disk space are bounded independently of the size of a save.
internal static class PairWire
{
    internal const int Chunk = 12 * 1024, MaxLine = 18 * 1024;
    internal const int AnswerLimit = PairStore.HeroLimit + PairStore.StoryLaneLimit + 4096;
    internal static int Number(string s, int max)
    {
        if (!int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ||
            n > max || s != n.ToString(CultureInfo.InvariantCulture)) throw Bad();
        return n;
    }
    internal static InvalidDataException Bad() => new("Invalid pair exchange");
    internal static string Hash(string s) => PairFiles.IsHash(s) ? s : throw Bad();
    internal static string[] Fields(string line)
    {
        if (line.Length > MaxLine || line.IndexOfAny(['\r','\n']) >= 0) throw Bad();
        var f = line.Split('|', 12);
        if (f.Length < 4 || !f[0].StartsWith("PAIR_", StringComparison.Ordinal)) throw Bad();
        return f;
    }
    internal static byte[] Bytes(string s, int max)
    {
        if (s.Length > (max + 2) / 3 * 4) throw Bad();
        var bytes = Convert.FromBase64String(s);
        return bytes.Length <= max ? bytes : throw Bad();
    }
    internal static int Limit(string kind) => kind switch {
        "header" => PairStore.HeaderLimit, "save" => PairStore.PayloadLimit, "hero" => AnswerLimit, _ => throw Bad()
    };
}

internal sealed class PairProof : IDisposable
{
    private readonly bool host;
    private readonly PlayerId local;
    private readonly LanIdentity? signer;
    private readonly Func<PlayerId,PairIdentity>? verifySteam;
    private readonly string pins;
    private readonly byte[] nonce = LanIdentity.Nonce();
    private LanIdentity.Challenge? challenge;
    private byte[]? peerNonce, key;
    internal PairIdentity? Players { get; private set; }
    internal string? Connection { get; private set; }
    internal string Id => string.Join('|', "PAIR_ID", host ? "host" : "client", local.Value,
        Convert.ToBase64String(nonce), signer == null ? "-" : Convert.ToBase64String(signer.PublicKey));

    internal PairProof(bool host, LanIdentity signer, string pins)
        => (this.host, local, this.signer, this.pins) = (host, signer.Id, signer, pins);
    internal PairProof(bool host, PlayerId local, Func<PlayerId,PairIdentity> verifySteam)
        => (this.host, this.local, this.verifySteam, pins) = (host, local, verifySteam, "");

    internal string Identify(string[] f)
    {
        if (Players != null || f.Length != 5 || f[0] != "PAIR_ID" || f[1] != (host ? "client" : "host")) throw PairWire.Bad();
        var peer = PlayerId.Parse(f[2]);
        peerNonce = PairWire.Bytes(f[3], 32);
        if (peerNonce.Length != 32 || nonce.SequenceEqual(peerNonce)) throw PairWire.Bad();
        Players = signer == null ? verifySteam!(peer) : new(local, peer);
        if (Players.Local != local || Players.Peer != peer) throw PairWire.Bad();
        var h = host ? nonce : peerNonce;
        var c = host ? peerNonce : nonce;
        Connection = PairFiles.Hash([.."TwinCells/pair/113"u8, ..Convert.FromHexString(Players.Key), ..h, ..c]);
        string sig = "-";
        if (signer != null)
        {
            key = PairWire.Bytes(f[4], 256);
            challenge = new(signer, peer, nonce);
            sig = Convert.ToBase64String(challenge.Sign(peerNonce));
        }
        else if (f[4] != "-") throw PairWire.Bad();
        return $"PAIR_PROOF|{Connection}|{Players.Key}|{sig}";
    }

    internal void Accept(string[] f)
    {
        if (Players == null || f.Length != 4 || f[1] != Connection || f[2] != Players.Key) throw PairWire.Bad();
        if (challenge != null) challenge.Accept(pins, key!, peerNonce!, PairWire.Bytes(f[3], 64));
        else if (f[3] != "-" || verifySteam!(Players.Peer).Key != Players.Key) throw PairWire.Bad();
    }
    public void Dispose() => signer?.Dispose();
}

// Partial files contain consecutive verified chunks. Unflushed tails after a process
// crash are truncated to the last durable receipt. Each kind has just one resumable slot.
internal sealed partial class PairPartial
{
    static partial void DiskStep(string operation, string path);
    private sealed record Receipt(string Revision, int Offset);
    private readonly string data, receipt, revision;
    private readonly bool hero;
    private byte[]? wholeAnswer;
    private bool hasPartial;
    internal int Offset { get; private set; }
    internal bool Staged { get; private set; }
    internal PairPartial(string root, string kind, string revision)
    {
        PairWire.Limit(kind);
        this.revision = PairWire.Hash(revision);
        hero = kind == "hero";
        string folder = Path.Combine(root, "receive");
        data = Path.Combine(folder, kind + ".part");
        receipt = data + ".json";
        bool hadReceipt = File.Exists(receipt);
        bool hadData = File.Exists(data);
        hasPartial = hadReceipt || hadData;
        if (hadReceipt && hadData)
        {
            try
            {
                var r = PairFiles.Decode<Receipt>(PairFiles.Read(receipt, 256));
                if (r.Revision == revision && r.Offset >= 0 && r.Offset <= PairWire.Limit(kind) && new FileInfo(data).Length >= r.Offset)
                    Offset = r.Offset;
            }
            catch (Exception ex) when (PairFiles.Torn(ex)) { Offset = 0; }
        }
        if (hadData)
        {
            bool truncate;
            using (var file = new FileStream(data, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                truncate = file.Length != Offset;
                if (truncate) file.SetLength(Offset);
            }
            if (truncate) DiskStep("truncate",data);
        }
        // A new pull has no durable offset to record. Retire a stale address
        // before any new bytes can be mistaken for its resumable prefix.
        if (hadReceipt && Offset == 0) Record();
    }
    private void Record() => PairFiles.Atomic(receipt, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Receipt(revision, Offset)));
    internal void Append(int pos, int size, string digest, byte[] bytes, Action<byte[]>? stageWhole = null)
    {
        if (pos != Offset || bytes.Length == 0 || bytes.Length != Math.Min(PairWire.Chunk, size - pos) ||
            PairFiles.Hash(bytes) != digest) throw PairWire.Bad();
        // For a complete immutable header or save, its verified object is also
        // its durable resume point. END still gates reconciliation and ACK.
        if (pos == 0 && bytes.Length == size && (stageWhole != null || hero))
        {
            // A whole answer is bound to this live challenge. After a crash the
            // owner reopens WAITING with a fresh challenge and the answering
            // seat still has local-confirmation.json. END must still validate both.
            if (hero) wholeAnswer = bytes;
            else { stageWhole!(bytes); Staged = true; }
            Offset = size;
            return;
        }
        if (!hasPartial) Directory.CreateDirectory(Path.GetDirectoryName(data)!);
        hasPartial = true;
        using (var file = new FileStream(data, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            file.Position = Offset;
            file.Write(bytes);
            file.Flush(true);
        }
        DiskStep("append",data);
        DiskStep("flush",data);
        Offset += bytes.Length;
        Record();
    }
    internal byte[] Read(int size) => Offset == size ? wholeAnswer ?? PairFiles.Read(data, size) : throw PairWire.Bad();
    internal void Clear()
    {
        if (!hasPartial) return;
        File.Delete(receipt); DiskStep("delete",receipt);
        File.Delete(data); DiskStep("delete",data);
    }
}
