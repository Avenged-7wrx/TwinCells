// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TwinCells.Story;

// Recovery traffic has no event sequence and can never advance a transaction.
internal sealed record StoryReplay(StoryBinding Binding, int Sender, long From, bool Departing = false, bool Unavailable = false);

internal static class StoryWire
{
    internal const string Prefix = "STORY1|";
    internal const string ReplayPrefix = Prefix + "REPLAY|";
    internal const int MaxChars = 4096;
    internal const int Window = 32;
    internal const int FutureSteps = 2;
    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 8, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static bool Token(string? value, int max)
    {
        if (string.IsNullOrEmpty(value) || value.Length > max) return false;
        foreach (char c in value)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':' or '/')) return false;
        return true;
    }

    internal static bool Authority(StoryKind k) => k is StoryKind.Baseline or StoryKind.SourceOpen or StoryKind.Permit
        or StoryKind.EpisodePrepare or StoryKind.Commit or StoryKind.Advance or StoryKind.Abort
        or StoryKind.SuccessorPrepare or StoryKind.SuccessorCommit;

    internal static string Encode(StoryFrame f)
    {
        if (!Valid(f)) throw new ArgumentException("Invalid story frame");
        var line = Prefix + JsonSerializer.Serialize(f, Options);
        if (line.Length > MaxChars) throw new ArgumentException("Story frame too long");
        return line;
    }

    internal static bool TryDecode(string line, out StoryFrame frame)
    {
        frame = null!;
        if (line.Length > MaxChars || !line.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        try
        {
            var value = JsonSerializer.Deserialize<StoryFrame>(line.AsSpan(Prefix.Length), Options);
            // A single canonical representation forbids duplicate keys, alternate escapes,
            // trailing bytes and aliases for the same receipt. Bound the text before parsing.
            if (value == null || !Valid(value) ||
                !line.AsSpan(Prefix.Length).SequenceEqual(JsonSerializer.Serialize(value, Options))) return false;
            frame = value;
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static string EncodeReplay(StoryReplay replay) => ReplayPrefix + JsonSerializer.Serialize(replay, Options);

    internal static bool TryReplay(string line, out StoryReplay replay)
    {
        replay = null!;
        if (line.Length > MaxChars || !line.StartsWith(ReplayPrefix, StringComparison.Ordinal)) return false;
        try
        {
            var value = JsonSerializer.Deserialize<StoryReplay>(line.AsSpan(ReplayPrefix.Length), Options);
            if (value?.Binding?.Valid() != true || value.From is <= 0 or long.MaxValue ||
                (value.Sender != 1 && value.Sender != value.Binding.Store.PartnerSeat) || EncodeReplay(value) != line) return false;
            replay = value;
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static bool Valid(StoryFrame f)
    {
        if (f?.Binding?.Valid() != true || f.Body is not { } b || f.Sequence is <= 0 or long.MaxValue ||
            (f.Sender != 1 && f.Sender != f.Binding.Store.PartnerSeat) || (Authority(f.Kind) && f.Sender != 1) ||
            b.Source < 0 || b.Request < 0 || b.Action < 0 || b.Revision is < 0 or long.MaxValue ||
            (b.Picker != 0 && b.Picker != 1 && b.Picker != f.Binding.Store.PartnerSeat)) return false;
        // Reconstruct only fields meaningful for this kind. Unused payloads, including
        // a result hidden in a READY or an identity hidden in a STEP, are invalid.
        var key = new StoryBody(Source: b.Source, Action: b.Action, Revision: b.Revision);
        bool action = b.Source > 0 && b.Action > 0;
        bool phase = action && b.Index is >= 0 and < 16 && b.Phase != 0 && Enum.IsDefined(b.Phase);
        var step = key with { Index = b.Index, Phase = b.Phase };
        bool results = b.Results?.Host?.Effects?.Valid() == true && b.Results.Partner?.Effects?.Valid() == true &&
            Enum.IsDefined(b.Results.Host.Disposition) && Enum.IsDefined(b.Results.Partner.Disposition);
        return f.Kind switch
        {
            StoryKind.Baseline => b.Snapshot?.Valid() == true && b == new StoryBody(Revision: b.Revision, Snapshot: b.Snapshot),
            StoryKind.SourceOpen => b.Source > 0 && b.Offer != null && StoryRoutes.Valid(b.Offer) &&
                b == new StoryBody(Source: b.Source, Revision: b.Revision, Offer: b.Offer),
            StoryKind.Intent => b.Source > 0 && b.Request > 0 && b == new StoryBody(Source: b.Source, Request: b.Request, Revision: b.Revision),
            StoryKind.Permit or StoryKind.EpisodePrepare => action && b.Picker != 0 && b.Request > 0 &&
                b == (key with { Picker = b.Picker, Request = b.Request }),
            StoryKind.Ready => action && b == key,
            StoryKind.Observed => action && b.Witness?.Effects?.Valid() == true && Enum.IsDefined(b.Witness.Disposition) &&
                b == (key with { Witness = b.Witness }),
            StoryKind.Commit => action && results && b == (key with { Results = b.Results }),
            StoryKind.Applied => (action || (b.Source == 0 && b.Action == 0)) && b == key,
            StoryKind.Durable or StoryKind.Saved => action && b == key,
            StoryKind.Step or StoryKind.SkipVote => phase && b == step,
            StoryKind.Finished => phase && b.Reason is StoryReason.Watched or StoryReason.NativeSkip &&
                b == (step with { Reason = b.Reason }),
            StoryKind.Advance => phase && (b.Reason == StoryReason.None ? b.Results == null || results :
                b.Reason == StoryReason.NativeSkip && b.Phase == StoryPhase.Credits && b.Results == null) &&
                (b.CreditsOutcome == 0 || (b.CreditsOutcome == StoryReason.NativeSkip && b.Phase == StoryPhase.Credits && b.Reason == 0)) &&
                b == (step with { Results = b.Results, Reason = b.Reason, CreditsOutcome = b.CreditsOutcome }),
            StoryKind.Abort => action && b.Reason is >= StoryReason.Declined and <= StoryReason.Overflow &&
                b == (key with { Reason = b.Reason }),
            StoryKind.Overflow => action && f.Sender == f.Binding.Store.PartnerSeat && b == key,
            StoryKind.DeclineSettled => action && f.Sender == f.Binding.Store.PartnerSeat &&
                (b.Witness == null || (b.Witness.Effects?.Valid() == true && Enum.IsDefined(b.Witness.Disposition))) &&
                b == (key with { Witness = b.Witness }),
            StoryKind.SuccessorPrepare or StoryKind.SuccessorReady or StoryKind.SuccessorCommit or StoryKind.SuccessorLive =>
                action && ValidSuccessor(f.Binding, b.Successor, f.Kind == StoryKind.SuccessorLive) &&
                (f.Kind == StoryKind.SuccessorLive ? b.SeedSequence > b.Successor!.SeedFloor && b.GraphSequence > b.Successor.GraphFloor :
                    b.SeedSequence == 0 && b.GraphSequence == 0) &&
                b == (key with { Successor = b.Successor, SeedSequence = b.SeedSequence, GraphSequence = b.GraphSequence }),
            _ => false
        };
    }

    private static bool ValidSuccessor(StoryBinding binding, StorySuccessor? s, bool live) => s != null &&
        Token(s.CoopId, 128) && s.Seed > 0 && s.SeedFloor is >= 0 and < long.MaxValue &&
        s.GraphFloor is >= 0 and < long.MaxValue && s.Checkpoint > 0 && (live ?
            s.CoopId == binding.Store.CoopId && s.Run == binding.World.Run && s.Launch == binding.World.Launch &&
            s.Seed == binding.World.Seed && s.Epoch == binding.World.Ticket.Epoch && s.Generation == binding.World.Restart :
            s.CoopId != binding.Store.CoopId && s.Run > binding.World.Run && s.Launch > binding.World.Launch &&
            s.Seed != binding.World.Seed && s.Epoch > binding.World.Ticket.Epoch && s.Generation > binding.World.Restart);
}
