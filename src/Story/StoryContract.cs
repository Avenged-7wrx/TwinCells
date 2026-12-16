// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Globalization;
using TwinCells.Identity;

namespace TwinCells.Story;

internal static class StoryProtocol
{
    // Both processes (including the Steam lobby worker) select once, before discovery.
    // The integration can replace this selection without changing the event codec.
    internal const string Capability = "+story1r5";
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("TC_STORY_PREVIEW") == "1";
    internal static string Build => Enabled ? Product.Build + Capability : Product.Build;
}

internal enum StoryKind
{
    Baseline = 1, SourceOpen, Intent, Permit, EpisodePrepare, Ready, Observed, Commit,
    Applied, Durable, Saved, Step, Finished, SkipVote, Advance, Abort,
    SuccessorPrepare, SuccessorReady, SuccessorCommit, SuccessorLive, Overflow, DeclineSettled
}

internal enum StoryItem
{
    None, LadderKey, TeleportKey, BreakableGroundKey, WallJumpKey, ExploKey,
    CustomKey, ScoringKey, HomKey, BossRune1, BossRune2, BossRune3, BossRune4, BossRune5
}

internal enum StoryDisposition { None, Earned, Owned, Scene }
internal enum StoryReason { None, Watched, NativeSkip, Declined, MissingActor, Disconnected, DiskFailure, Gap, Overflow }

internal sealed record StoryPlayer(string Id, Guid Slot)
{
    internal bool Valid()
    {
        if (Slot == Guid.Empty || Id == null) return false;
        if (Id.StartsWith("lan:", StringComparison.Ordinal))
            return Guid.TryParseExact(Id.AsSpan(4), "N", out var id) && id != Guid.Empty && Id == "lan:" + id.ToString("N");
        return Id.StartsWith("steam:", StringComparison.Ordinal) &&
            ulong.TryParse(Id.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var account) &&
            account >> 56 is >= 1 and <= 5 && ((account >> 52) & 15) == 1 &&
            ((account >> 32) & 0xfffff) == 1 && (uint)account != 0 && Id == SteamId(account);
    }

    internal static string SteamId(ulong account) => "steam:" + account.ToString(CultureInfo.InvariantCulture);
}

// PairKey is the confirmed Pair adapter's hash. Null selects the ordinary manual journal.
// Disk base, PT3R generation, part 19 ticket, visit and child-room branch have distinct lifetimes.
internal sealed record StoryStorage(string CoopId, string? PairKey, long BaseRevision,
    StoryPlayer Host, StoryPlayer Partner, int PartnerSeat)
{
    internal bool Valid() => StoryWire.Token(CoopId, 128) && (PairKey == null ||
        (PairKey.Length == 64 && System.Linq.Enumerable.All(PairKey, char.IsAsciiHexDigit))) &&
        BaseRevision >= 0 && BaseRevision < long.MaxValue && Host?.Valid() == true && Partner?.Valid() == true &&
        Host.Id != Partner.Id && Host.Id[0] == Partner.Id[0] && Host.Slot != Partner.Slot && PartnerSeat is >= 2 and <= 4;
}

internal sealed record StoryTicket(Guid RunNonce, long Epoch, int Generation, int Floor, Guid Connection)
{
    internal bool Valid => RunNonce != Guid.Empty && Connection != Guid.Empty && Epoch > 0 && Generation > 0 && Floor > 0;
}

internal sealed record StoryWorld(Guid Session, long Run, int Launch, int Seed, long Restart,
    string Level, long Entry, string Branch, StoryTicket Ticket)
{
    internal bool Valid() => Session != Guid.Empty && Run > 0 && Launch > 0 && Restart >= 0 &&
        Entry > 0 && StoryWire.Token(Level, 128) && StoryWire.Token(Branch, 96) && Ticket?.Valid == true;
}

internal sealed record StoryBinding(StoryStorage Store, StoryWorld World)
{
    internal bool Valid() => Store?.Valid() == true && World?.Valid() == true;
}

// Progress is a typed absolute result at one named revision. Null means the effect
// was absent. Zero is a legal native counter reset. Items are the thirteen ordinal IDs.
internal sealed record StoryProgress(int Items = 0, bool BossCellHead = false, int? KingKilled = null,
    int? CollectorMet = null, int? CollectorKilled = null, int? GiantKilled = null, int? KickedBackByBerserk = null,
    int? SewerCreature = null, int? TickPriest = null, int? SawGiantDisapeared = null, int? CavernDoorOpened = null)
{
    internal static readonly StoryProgress Empty = new();
    internal static int Bit(StoryItem item) => item == StoryItem.None ? 0 : 1 << ((int)item - 1);
    internal bool Valid() => Items is >= 0 and < (1 << 13) &&
        KingKilled is null or 0 or 1 && CollectorMet is null or 0 or 1 && CollectorKilled is null or 0 or 1 &&
        GiantKilled is null or 0 or 1 && KickedBackByBerserk is null or 0 or 1 &&
        SewerCreature is null or (>= 0 and <= 255) && TickPriest is null or (>= 0 and <= 255) &&
        SawGiantDisapeared is null or 0 or 1 && CavernDoorOpened is null or 0 or 1;
}

// Compact used-source snapshot: all serials through Floor, then one bit per serial.
internal sealed record StorySnapshot(StoryProgress Host, StoryProgress Partner, long Floor, ulong Used)
{
    internal bool Valid() => Host?.Valid() == true && Partner?.Valid() == true && Floor is >= 0 and <= long.MaxValue - 64;
}

internal sealed record StorySource(StoryRoute Route, StoryItem Item, string Marker, int Ordinal);
internal sealed record StoryOutcome(StoryDisposition Disposition, StoryProgress Effects);
internal sealed record StoryResults(StoryOutcome Host, StoryOutcome Partner);

// The prior descriptor/ending is in the envelope and action. The prepared target
// is echoed byte-for-byte through commit and the two live receipts.
internal sealed record StorySuccessor(string CoopId, long Run, int Launch, int Seed, long Epoch, long Generation,
    long SeedFloor, long GraphFloor, long Checkpoint);

internal sealed record StoryBody(long Source = 0, long Request = 0, long Action = 0, long Revision = 0,
    int Picker = 0, int Index = 0, StoryPhase Phase = 0, StoryReason Reason = 0,
    StorySource? Offer = null, StorySnapshot? Snapshot = null, StoryResults? Results = null, StoryOutcome? Witness = null,
    StorySuccessor? Successor = null, long SeedSequence = 0, long GraphSequence = 0, StoryReason CreditsOutcome = 0);

internal sealed record StoryFrame(StoryKind Kind, StoryBinding Binding, int Sender, long Sequence, StoryBody Body);
