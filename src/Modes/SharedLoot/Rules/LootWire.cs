using System.Globalization;
using System.Text;

namespace TwinCells.Modes.SharedLoot;

internal readonly record struct CsfLootEpoch(string Run, long Epoch, int Generation, int Floor, string Level, double Seed);
internal readonly record struct LootWorld(string Coop, long Restart, CsfLootEpoch Ticket)
{
    internal bool Valid => RunIdentity.Valid(Coop) && Restart >= 0 && RunIdentity.Valid(Ticket.Run) &&
        Ticket.Epoch > 0 && Ticket.Generation > 0 && Ticket.Floor > 0;

    // Run is the CSF run nonce. Include it in the key too so the key alone identifies the authority.
    internal string Key => FormattableString.Invariant($"{Coop}.{Restart}.{Ticket.Run}.{Ticket.Epoch}.{Ticket.Generation}.{Ticket.Floor}");
    internal string Scope => Ticket.Run + ":" + Key;
}

// Treasure: an item that is only money, from a small gem to the philosopher's stone. It lies on the floor like equipment and
// pays like a coin.
internal enum SliceKind { Other, Equipment, Gold, Gem, Cell, Treasure }

internal readonly record struct LootSpawn(SliceKind Kind, int X, int Y, int Value, bool Flag, double Scale, int? Color, string Item)
{
    // The occurrence is still host-assigned. This key pairs native callbacks for the same
    // chest or synchronized death, including delayed rolls whose local position may differ.
    internal string? Producer { get; init; }
    internal bool Valid => Kind is >= SliceKind.Equipment and <= SliceKind.Treasure &&
        X is >= -32768 and <= 32768 && Y is >= -32768 and <= 32768 && Value is >= 0 and <= LootLedger.MaxMoney &&
        double.IsFinite(Scale) && Scale is > 0 and <= 64 && (Kind == SliceKind.Cell || Color == null && Scale == 1) &&
        (HasItem(Kind) ? Value == 0 && LootWire.IsItem(Item) : Item == "-") &&
        (Producer == null || ValidProducer(Producer) || LootFixture.IsSource(Producer));

    internal static bool HasItem(SliceKind kind) => kind is SliceKind.Equipment or SliceKind.Treasure;

    internal static bool ValidProducer(string? producer) => producer != null && producer.Length is > 1 and <= 80 &&
        producer[0] is 'C' or 'M' && producer.AsSpan(1).IndexOfAnyExcept("0123456789.-Q") < 0;

    internal string Encode() => FormattableString.Invariant($"{(int)Kind}|{X}|{Y}|{Value}|{(Flag ? 1 : 0)}|{Scale:R}|{(Color.HasValue ? Color.Value.ToString(CultureInfo.InvariantCulture) : "-")}|{Item}") +
        (Producer == null ? "" : "|" + Producer);

    internal static bool TryRead(ReadOnlySpan<char> body, out LootSpawn spawn, bool candidate = false)
    {
        spawn = default;
        if (body.Length > LootWire.PayloadBytes) return false;
        Span<Range> f = stackalloc Range[10];
        int fields = body.Split(f,'|');
        if (fields is not (8 or 9) || !Number(body[f[0]], out int kind) || !Number(body[f[1]], out int x) ||
            !Number(body[f[2]], out int y) || !Number(body[f[3]], out int value) || body[f[4]] is not ("0" or "1") ||
            !double.TryParse(body[f[5]], NumberStyles.Float, CultureInfo.InvariantCulture, out double scale)) return false;
        int? color = null;
        if (body[f[6]] is not "-")
        {
            if (!Number(body[f[6]], out int rgb)) return false;
            color = rgb;
        }
        var field = body[f[7]];
        string image;
        if (candidate && HasItem((SliceKind)kind))
        {
            if (!LootWire.UnpackImage(field, out image)) return false;
        }
        else image = field is "-" ? "-" : field.ToString();
        spawn = new((SliceKind)kind, x, y, value, body[f[4]] is "1", scale, color, image)
            { Producer = fields == 9 ? body[f[8]].ToString() : null };
        return spawn.Valid;
    }
    private static bool Number(ReadOnlySpan<char> field, out int n) => int.TryParse(field, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out n);
}

internal static partial class LootWire
{
    internal const int PayloadBytes = 7680, LineBytes = 8192, MaxOutbox = 256, SendsPerFrame = 8, OutstandingClaims = 16;
    internal const int CutSteps = 8;
    // Cooperative 150 us allowance. A native call already in progress cannot be preempted.
    internal static long Deadline() => System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency * 150 / 1_000_000;
    internal static bool Expired(long deadline) => System.Diagnostics.Stopwatch.GetTimestamp() >= deadline;
    internal const int ItemBytes = 4096;
    internal static bool Family(string line) => line.Length != 0 && line[0] == 'L' &&
        line.StartsWith("LOOT_", StringComparison.Ordinal);
    internal static bool PickupRecord(string line)
    {
        int end = line.IndexOf('|');
        return end > 0 && line.AsSpan(0,end) is "LOOT_CLAIM" or "LOOT_GRANT" or "LOOT_DONE" or "LOOT_COMMIT" or "LOOT_DENY";
    }

    internal static bool FramedSize(string line, out int bytes)
    {
        bytes = 0;
        if (line.Length >= LineBytes || line.AsSpan().ContainsAny('\r','\n','\0')) return false;
        bytes = Encoding.UTF8.GetByteCount(line) + 1;
        return bytes <= LineBytes;
    }

    internal static bool Fits(string line, string payload) => FitsPayload(payload) && FramedSize(line, out _);
    internal static bool FitsPayload(ReadOnlySpan<char> payload) => payload.Length <= PayloadBytes / 3 ||
        payload.Length <= PayloadBytes && Encoding.UTF8.GetByteCount(payload) <= PayloadBytes;

    internal static bool IsItem(string text)
    {
        // The native receiver consumes exactly one item image. Check size before allocating.
        if (text.Length is < 4 or > (ItemBytes + 2) / 3 * 4 || text.Length % 4 != 0) return false;
        Span<byte> bytes = stackalloc byte[ItemBytes];
        return Convert.TryFromBase64String(text, bytes, out int size) && size > 0 &&
            text.AsSpan().IndexOfAny(" \t\r\n") < 0;
    }

    internal static bool Ported(SliceKind kind, bool personal, bool stock) =>
        !personal && !stock && kind is SliceKind.Equipment or SliceKind.Gold or SliceKind.Gem or SliceKind.Cell or SliceKind.Treasure;
}

// Sender reservation window for SL5. SL4 never originates a pickup request.
internal sealed class LootClaimWindow
{
    private readonly HashSet<string> pending = new(StringComparer.Ordinal);
    internal bool TryOpen(string id) => pending.Count < LootWire.OutstandingClaims && pending.Add(id);
    internal bool Settle(string id) => pending.Remove(id);
}
