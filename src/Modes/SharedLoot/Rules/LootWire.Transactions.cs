using System.Globalization;
using System.Buffers;
using System.IO.Compression;
using System.Runtime.CompilerServices;

namespace TwinCells.Modes.SharedLoot;

internal enum LootOp { Spawn, Claim, Grant, Done, Commit, Deny, Applied, Quarantine, Retire, Offer }

// Id is the complete occurrence, or the scope for OFFER. Request and lease belong
// to the picker. Role is derived from the admitted physical link on receipt.
internal readonly record struct LootRecord
{
    // SPAWN/OFFER alone carry an image. Hot request and terminal receipts keep
    // scalar terms inline and never reserve space for a native publication.
    private sealed record Image(string Offer,string Parent,int Ordinal,LootSpawn Spawn);
    private readonly Image? image;
    internal LootOp Op { get; }
    internal string Id { get; }
    internal string Request { get; init; }
    internal string Lease { get; }
    internal long Revision { get; init; }
    internal long Order { get; }
    internal int Recipient { get; }
    internal ClaimAction Action { get; }
    internal int Credit { get; }
    internal int Cells { get; }
    internal int Children { get; }
    private readonly string status, detail;
    internal string Outcome => Op is LootOp.Done or LootOp.Applied ? status : "";
    internal string Reason => Op is LootOp.Deny or LootOp.Quarantine or LootOp.Retire ? status : "";
    internal string Part => Op is LootOp.Applied or LootOp.Quarantine ? detail : "";
    internal string Availability => Op == LootOp.Deny ? detail : "";
    internal string Offer => image?.Offer ?? "-";
    internal string Parent => image?.Parent ?? "";
    internal int Ordinal => image?.Ordinal ?? 0;
    internal LootSpawn Spawn => image?.Spawn ?? default;

    internal LootRecord(LootOp Op,string Id,string Request="",string Lease="",long Revision=0,long Order=0,
        int Recipient=0,ClaimAction Action=ClaimAction.PickUp,string Outcome="",int Credit=0,int Cells=0,int Children=0,
        string Part="",string Reason="",string Availability="",string Offer="-",string Parent="",int Ordinal=0,LootSpawn Spawn=default)
    {
        this.Op=Op; this.Id=Id; this.Request=Request; this.Lease=Lease; this.Revision=Revision; this.Order=Order;
        this.Recipient=Recipient; this.Action=Action; this.Credit=Credit; this.Cells=Cells; this.Children=Children;
        status=Op is LootOp.Done or LootOp.Applied ? Outcome : Reason;
        detail=Op == LootOp.Deny ? Availability : Part;
        image=Op is LootOp.Offer or LootOp.Spawn ? new(Offer,Parent,Ordinal,Spawn) : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal string Encode(string terminator = "", string? wireId = null)
    {
        string action = Action == ClaimAction.PickUp ? "P" : "R";
        string id = wireId ?? Id;
        var lease = wireId != null && Lease.Length >= 35 && Lease.AsSpan(0,32).SequenceEqual(Id.AsSpan(0,32))
            ? Lease.AsSpan(32) : Lease.AsSpan();
        return Op switch
        {
            LootOp.Spawn => string.Create(CultureInfo.InvariantCulture,$"LOOT_SPAWN|{Id}|{Revision}|{Offer}|{(Spawn with { Producer = null, Item = LootWire.PackImage(Spawn.Item) }).Encode()}"),
            LootOp.Claim => string.Create(CultureInfo.InvariantCulture,$"LOOT_CLAIM|{id}|{Request}|{Revision}|{action}{terminator}"),
            LootOp.Grant => string.Create(CultureInfo.InvariantCulture,$"LOOT_GRANT|{id}|{Request}|{lease}|{Revision}|{Recipient}|{action}{terminator}"),
            LootOp.Done => string.Create(CultureInfo.InvariantCulture,$"LOOT_DONE|{id}|{Request}|{lease}|{Outcome}|{Credit}|{Cells}|{Children}{terminator}"),
            LootOp.Commit => string.Create(CultureInfo.InvariantCulture,$"LOOT_COMMIT|{id}|{Request}|{lease}|{Order}|{Revision}|{Recipient}|{action}|{Credit}|{Cells}{terminator}"),
            LootOp.Deny => string.Create(CultureInfo.InvariantCulture,$"LOOT_DENY|{id}|{Request}|{Order}|{Revision}|{Reason}|{Availability}{terminator}"),
            LootOp.Applied => $"LOOT_APPLIED|{id}|{Request}|{lease}|{Part}|{Outcome}{terminator}",
            LootOp.Quarantine => string.Create(CultureInfo.InvariantCulture,$"LOOT_QUARANTINE|{id}|{Request}|{lease}|{Order}|{Revision}|{Part}|{Reason}{terminator}"),
            LootOp.Retire => string.Create(CultureInfo.InvariantCulture,$"LOOT_RETIRE|{Id}|{Revision}|{Reason}{terminator}"),
            LootOp.Offer => EncodeOffer(id,wireId != null,terminator),
            _ => throw new InvalidOperationException()
        };
    }

    private string OfferBody() => Spawn.Kind == SliceKind.Equipment ? LootWire.PackImage(Spawn.Item) :
        string.Create(CultureInfo.InvariantCulture,$"{Spawn.Value}.{(Spawn.Flag ? 1 : 0)}");

    private string EncodeOffer(string scope,bool compact,string terminator)
    {
        int cut = Parent.IndexOf('~')+1;
        if (compact && cut > 0 && Parent.Length >= cut+35 && Parent.AsSpan(cut,32).SequenceEqual(Id.AsSpan(0,32)))
            return string.Create(CultureInfo.InvariantCulture,$"LOOT_OFFER|{scope}|{Offer}|{Parent.AsSpan(0,cut)}{Parent.AsSpan(cut+32)}|{Ordinal}|{(int)Spawn.Kind}|{Spawn.X}|{Spawn.Y}|{OfferBody()}{terminator}");
        return string.Create(CultureInfo.InvariantCulture,$"LOOT_OFFER|{scope}|{Offer}|{Parent}|{Ordinal}|{(int)Spawn.Kind}|{Spawn.X}|{Spawn.Y}|{OfferBody()}{terminator}");
    }
}

internal static partial class LootWire
{
    internal const int MaxChildren = 64, RunReceipts = 65536;

    // Both 128-bit IDs and every world counter survive this spelling. The repeated CSF run
    // and lease prefix can be reconstructed exactly, even after the active floor changes.
    internal static string? PackScope(ReadOnlySpan<char> scope)
    {
        if (scope.Length < 104 || scope[32] != ':' || scope[65] != '.') return null;
        int end = scope[66..].IndexOf('.');
        if (end < 1) return null;
        int repeat = 67 + end;
        if (scope.Length <= repeat+32 || scope[repeat+32] != '.' || !scope.Slice(repeat,32).SequenceEqual(scope[..32]) ||
            !Guid.TryParseExact(scope[..32],"N",out var run) || !Guid.TryParseExact(scope.Slice(33,32),"N",out var coop)) return null;
        Span<byte> ids = stackalloc byte[32];
        run.TryWriteBytes(ids); coop.TryWriteBytes(ids[16..]);
        return string.Concat("~",Convert.ToBase64String(ids),scope[65..(repeat-1)],scope[(repeat+32)..]);
    }

    internal static bool MatchesOccurrence(ReadOnlySpan<char> wire,string id,string? packed)
    {
        if (wire.SequenceEqual(id)) return true;
        int split = id.LastIndexOf(':');
        return packed != null && split > 0 && wire.StartsWith(packed,StringComparison.Ordinal) &&
            wire[packed.Length..].SequenceEqual(id.AsSpan(split));
    }

    internal static string? ExpandScope(ReadOnlySpan<char> wire)
    {
        if (wire.Length is < 53 or > 128 || wire[0] != '~' || wire[45] != '.') return null;
        int end = wire[46..].IndexOf('.');
        Span<byte> ids = stackalloc byte[32];
        if (end < 1 || !Convert.TryFromBase64Chars(wire.Slice(1,44),ids,out int size) || size != ids.Length) return null;
        string run = new Guid(ids[..16]).ToString("N"), coop = new Guid(ids[16..]).ToString("N");
        return string.Create(CultureInfo.InvariantCulture,$"{run}:{coop}{wire.Slice(45,end+1)}.{run}{wire[(46+end)..]}");
    }

    // The ledger and native adapter retain the canonical image. Only the candidate wire
    // substitutes a bounded Brotli block for a large base64 field when it saves bytes.
    internal static string PackImage(string image)
    {
        if (image.Length < 256) return image;
        Span<byte> plain = stackalloc byte[ItemBytes];
        Span<byte> packed = stackalloc byte[ItemBytes];
        if (!Convert.TryFromBase64String(image,plain,out int size) ||
            !BrotliEncoder.TryCompress(plain[..size],packed,out int length,quality:1,window:12) ||
            1 + (length+2)/3*4 >= image.Length) return image;
        return "!" + Convert.ToBase64String(packed[..length]);
    }

    internal static bool UnpackImage(ReadOnlySpan<char> field, out string image)
    {
        image = "";
        if (!field.StartsWith("!",StringComparison.Ordinal))
        {
            image = field.ToString();
            return true;
        }
        var encoded = field[1..];
        if (encoded.Length > (ItemBytes+2)/3*4 || encoded.IndexOfAny(" \t\r\n") >= 0) return false;
        Span<byte> packed = stackalloc byte[ItemBytes];
        Span<byte> plain = stackalloc byte[ItemBytes];
        if (!Convert.TryFromBase64Chars(encoded,packed,out int size)) return false;
        using var decoder = new BrotliDecoder();
        if (decoder.Decompress(packed[..size],plain,out int consumed,out int written) != OperationStatus.Done ||
            consumed != size || written == 0) return false;
        image = Convert.ToBase64String(plain[..written]);
        return true;
    }

    // Occurrence, request, lease and wallet fields overwhelmingly fit nine decimal
    // digits. The wider form still uses checked Int64 parsing for long-running attempts.
    internal static bool Unsigned(ReadOnlySpan<char> s,out long value)
    {
        value = 0;
        if (s.Length > 9)
            return s[^1] is >= '0' and <= '9' && long.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out value);
        if (s.IsEmpty) return false;
        int number = 0;
        foreach (char c in s)
        {
            uint digit = (uint)(c-'0');
            if (digit > 9) return false;
            number = number*10+(int)digit;
        }
        value = number;
        return true;
    }

    private static bool Positive(ReadOnlySpan<char> s,out long value) =>
        Unsigned(s,out value) && value > 0 && s[0] != '0';
    private static bool Money(ReadOnlySpan<char> s,out int value)
    {
        value = 0;
        if (!Unsigned(s,out long number) || number > LootLedger.MaxMoney) return false;
        value = (int)number;
        return true;
    }
    internal static int RequestIndex(ReadOnlySpan<char> s) =>
        s.Length >= 3 && s[0] is 'p' or 'h' && s[1] == ':' && Positive(s[2..],out long n) && n <= RunReceipts
        ? (int)n-1 + (s[0] == 'p' ? RunReceipts : 0) : -1;
    private static bool RequestKey(ReadOnlySpan<char> s) => RequestIndex(s) >= 0;
    private static bool LeaseKey(ReadOnlySpan<char> s, ReadOnlySpan<char> scope) => s.Length >= 35 &&
        s[..32].SequenceEqual(scope[..32]) && s[32..34] is ":L" && Positive(s[34..], out _);
    private static bool OfferKey(ReadOnlySpan<char> s)
    {
        int i = s.LastIndexOf(':');
        return i > 2 && RequestKey(s[..i]) && Money(s[(i+1)..], out int n) && n < MaxChildren;
    }
    private static bool Effect(ReadOnlySpan<char> s) => s is "cells" ||
        s.StartsWith("child:", StringComparison.Ordinal) && Money(s[6..], out int n) && n < MaxChildren;
    private static bool Why(ReadOnlySpan<char> s) => s is "lost" or "unknown" or "timeout" or "cut" or "cap" or
        "stale" or "busy" or "closed" or "terms" or "cancel" or "unsupported" or "retired" or "overflow";

    // The scope comes from the admitted channel (or a retained receipt). Comparing
    // it in-place also rejects old world/generation prefixes before any allocation.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryRecord(ReadOnlySpan<char> tag, ReadOnlySpan<char> body, ReadOnlySpan<char> scope, out LootRecord record, LootChannel.Transactions? cache = null)
    {
        record = default;
        bool compact = !body.IsEmpty && body[0] == '~';
        var prefix = compact ? (cache?.WireScope ?? PackScope(scope)).AsSpan() : scope;
        if (scope.Length < 32 || prefix.IsEmpty || !FitsPayload(body) || !body.StartsWith(prefix,StringComparison.Ordinal) ||
            body.IndexOfAny('\r','\n','\0') >= 0) return false;
        Span<Range> f = stackalloc Range[13];
        int count = body.Split(f,'|');
        var id = body[f[0]];
        if (tag is "LOOT_OFFER")
        {
            if (count != 8 || !id.SequenceEqual(prefix) || !OfferKey(body[f[1]]) ||
                !Money(body[f[3]], out int ordinal) || ordinal >= MaxChildren ||
                !Money(body[f[4]], out int kind) || !int.TryParse(body[f[5]],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out int x) ||
                !int.TryParse(body[f[6]],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out int y)) return false;
            var parent = body[f[2]];
            int cut = parent.IndexOf('~');
            bool relative = compact && cut > 0 && parent[(cut+1)..].StartsWith(":L",StringComparison.Ordinal) &&
                Positive(parent[(cut+3)..],out _);
            if (!(parent.StartsWith("swap:",StringComparison.Ordinal) && RequestKey(parent[5..])) &&
                !(cut > 0 && RequestKey(parent[..cut]) && (relative || LeaseKey(parent[(cut+1)..],scope)))) return false;
            var key = body[f[1]];
            int ord = key.LastIndexOf(':');
            if (!key[..ord].SequenceEqual(cut > 0 ? parent[..cut] : parent[5..]) ||
                !Money(key[(ord+1)..],out int suffix) || suffix != ordinal) return false;
            var image = body[f[7]];
            LootSpawn spawn;
            if (kind == (int)SliceKind.Equipment)
            {
                if (!UnpackImage(image,out var item)) return false;
                spawn = new(SliceKind.Equipment,x,y,0,false,1,null,item);
            }
            else
            {
                int dot = image.IndexOf('.');
                if (kind is not ((int)SliceKind.Gold or (int)SliceKind.Gem) || dot < 1 ||
                    !Money(image[..dot],out int amount) || image[(dot+1)..] is not ("0" or "1")) return false;
                spawn = new((SliceKind)kind,x,y,amount,image[(dot+1)..] is "1",1,null,"-");
            }
            if (!spawn.Valid) return false;
            string parentId = relative ? string.Concat(parent[..(cut+1)],scope[..32],parent[(cut+1)..]) : parent.ToString();
            record = new(LootOp.Offer,scope.ToString(),Offer:body[f[1]].ToString(),Parent:parentId,Ordinal:ordinal,Spawn:spawn);
            return true;
        }
        if (id.Length <= prefix.Length + 1 || id[prefix.Length] != ':' ||
            !Positive(id[(prefix.Length+1)..],out long seq) || seq > LootLedger.MaxWorldRequests) return false;
        if (compact && tag is "LOOT_SPAWN" or "LOOT_RETIRE") return false;
        if (tag is "LOOT_SPAWN")
        {
            if (count != 11 || !Positive(body[f[1]],out long rev) || !(body[f[2]] is "-" || OfferKey(body[f[2]])) ||
                !LootSpawn.TryRead(body[f[3].Start..],out var spawn,candidate:true)) return false;
            record = new(LootOp.Spawn,id.ToString(),Revision:rev,Offer:body[f[2]].ToString(),Spawn:spawn);
            return true;
        }
        if (tag is "LOOT_RETIRE")
        {
            if (count != 3 || !Positive(body[f[1]],out long rev) || !Why(body[f[2]])) return false;
            record = new(LootOp.Retire,id.ToString(),Revision:rev,Reason:body[f[2]].ToString());
            return true;
        }
        if (count < 4 || !RequestKey(body[f[1]])) return false;
        var request = body[f[1]];
        string req = cache?.KeyText(request,false) ?? request.ToString();
        string occurrence = cache?.KnownOccurrence((int)seq) ?? (compact ? string.Concat(scope,id[prefix.Length..]) : id.ToString());
        long revision, order;
        if (tag is "LOOT_CLAIM" && count == 4 && Positive(body[f[2]],out revision) && body[f[3]] is "P" or "R")
            record = new(LootOp.Claim,occurrence,req,Revision:revision,Action:body[f[3]] is "P" ? ClaimAction.PickUp : ClaimAction.Recycle);
        else if (tag is "LOOT_DENY" && count == 6 && Positive(body[f[2]],out order) && Positive(body[f[3]],out revision) &&
            Why(body[f[4]]) && body[f[5]] is "A" or "R" or "C" or "Q" or "T")
            record = new(LootOp.Deny,occurrence,req,Revision:revision,Order:order,Reason:body[f[4]].ToString(),Availability:body[f[5]].ToString());
        else
        {
            var leaseField = body[f[2]];
            string lease;
            if (compact && leaseField.StartsWith(":L",StringComparison.Ordinal) && Positive(leaseField[2..],out _))
                lease = cache?.ScopedLease(scope[..32],leaseField) ?? string.Concat(scope[..32],leaseField);
            else if (LeaseKey(leaseField,scope)) lease = cache?.KeyText(leaseField,true) ?? leaseField.ToString();
            else return false;
            int credit, cells;
            if (tag is "LOOT_GRANT" && count == 6 && Positive(body[f[3]],out revision) && body[f[4]] is "1" or "2" && body[f[5]] is "P" or "R")
                record = new(LootOp.Grant,occurrence,req,lease,revision,Recipient:body[f[4]][0]-'0',Action:body[f[5]] is "P" ? ClaimAction.PickUp : ClaimAction.Recycle);
            else if (tag is "LOOT_DONE" && count == 7 && body[f[3]] is "applied" or "none" or "unknown" &&
                Money(body[f[4]],out credit) && Money(body[f[5]],out cells) && Money(body[f[6]],out int children) && children <= MaxChildren)
                record = new(LootOp.Done,occurrence,req,lease,Outcome:body[f[3]] is "applied" ? "applied" : body[f[3]] is "none" ? "none" : "unknown",Credit:credit,Cells:cells,Children:children);
            else if (tag is "LOOT_COMMIT" && count == 9 && Positive(body[f[3]],out order) && Positive(body[f[4]],out revision) &&
                body[f[5]] is "1" or "2" && body[f[6]] is "P" or "R" && Money(body[f[7]],out credit) && Money(body[f[8]],out cells))
                record = new(LootOp.Commit,occurrence,req,lease,revision,order,body[f[5]][0]-'0',body[f[6]] is "P" ? ClaimAction.PickUp : ClaimAction.Recycle,Credit:credit,Cells:cells);
            else if (tag is "LOOT_APPLIED" && count == 5 && Effect(body[f[3]]) && body[f[4]] is "applied" or "unknown")
                record = new(LootOp.Applied,occurrence,req,lease,Outcome:body[f[4]] is "applied" ? "applied" : "unknown",Part:body[f[3]] is "cells" ? "cells" : body[f[3]].ToString());
            else if (tag is "LOOT_QUARANTINE" && count == 7 && Positive(body[f[3]],out order) && Positive(body[f[4]],out revision) &&
                (body[f[5]] is "pickup" || Effect(body[f[5]])) && Why(body[f[6]]))
                record = new(LootOp.Quarantine,occurrence,req,lease,revision,order,Part:body[f[5]].ToString(),Reason:body[f[6]].ToString());
            else return false;
        }
        return true;
    }
}
