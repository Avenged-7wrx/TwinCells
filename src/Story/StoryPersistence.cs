// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.IO;

namespace TwinCells.Story;

// Identifies the original occurrence across retries. The reconnecting transport's
// seat, connection ticket and packet sequence are deliberately absent.
internal sealed record StoryEventId(string CoopId, Guid Session, long Run, int Launch, long Visit,
    long Source, long Action, StoryKind Kind, int Step);

internal sealed record StoryFact(StoryPlayer Player, StoryEventId Id, long Revision, StorySource Offer,
    string Picker, long Request, StoryPhase Phase, StoryReason Viewing, StoryProgress Before, StoryProgress Effects)
{
    internal bool Terminal => Id.Kind == StoryKind.Advance && StoryRoutes.Terminal(Offer.Route) &&
        Id.Step == StoryRoutes.Steps(Offer.Route).Length - 1;

    internal bool Valid()
    {
        if (Player?.Valid() != true || Id == null || !StoryWire.Token(Id.CoopId, 128) || Id.Session == Guid.Empty ||
            Id.Run <= 0 || Id.Launch <= 0 || Id.Visit <= 0 || Id.Source <= 0 || Id.Action <= 0 ||
            Revision < 0 || Request <= 0 || !new StoryPlayer(Picker, Player.Slot).Valid() ||
            !StoryRoutes.Valid(Offer) || Before?.Valid() != true || Effects?.Valid() != true) return false;
        if (Id.Kind is StoryKind.Permit or StoryKind.EpisodePrepare or StoryKind.Commit)
        {
            if (Id.Step != 0 || Phase != 0 || Viewing != 0) return false;
            if (Id.Kind == StoryKind.Commit) return Effects == StoryProgress.Empty ||
                StoryRoutes.Allows(Offer, new(StoryDisposition.Earned, Effects));
            return Effects == StoryProgress.Empty && (Id.Kind == StoryKind.Permit) == StoryRoutes.Award(Offer.Route);
        }
        var steps = StoryRoutes.Steps(Offer.Route);
        if ((uint)Id.Step >= (uint)steps.Length || steps[Id.Step] != Phase) return false;
        if (Id.Kind == StoryKind.Step) return Viewing == StoryReason.None && Effects == StoryProgress.Empty;
        if (Id.Kind == StoryKind.Finished) return Effects == StoryProgress.Empty &&
            (Viewing == StoryReason.Watched || (Phase == StoryPhase.Credits && Viewing == StoryReason.NativeSkip));
        var result = new StoryOutcome(StoryDisposition.Scene, Effects);
        return Id.Kind == StoryKind.Advance && Viewing == 0 && StoryRoutes.PhaseResults(Phase, new(result, result));
    }
}

internal sealed record StoryCursor(long Number, string Hash)
{
    internal static readonly StoryCursor Empty = new(0, "");
}

internal sealed record StoryHistory(StoryCursor Durable, StoryCursor Saved, IReadOnlyList<StoryFact> Facts,
    string? FoldedTerminalWorld = null)
{
    internal bool Retired(string? coopId)
    {
        if (FoldedTerminalWorld!=null && FoldedTerminalWorld==coopId) return true;
        foreach (var f in Facts) if (f.Id.CoopId == coopId && f.Terminal) return true;
        return false;
    }
}

// 2b supplies the same participant-addressed journal and field-verified publication
// from its agreed parent generation. Only the manual adapter knows physical slot paths.
internal interface IStoryProgressStore
{
    StoryPlayer Player { get; }
    string? PairKey { get; }
    StoryHistory Read();
    StoryCursor Append(StoryCursor parent, StoryFact fact);
    StoryHistory Checkpoint();
}

internal static class StoryProjection
{
    // Null on the right means untouched. A divergent personal counter stays local.
    // The absolute campaign result (including a legal zero) always survives in the journal.
    internal static StoryProgress Merge(StoryProgress local, StoryProgress before, StoryProgress effect)
    {
        static int? Field(int? value, int? previous, int? next) =>
            next.HasValue && value.GetValueOrDefault() == previous.GetValueOrDefault() ? next : value;
        return new(local.Items | effect.Items, local.BossCellHead || effect.BossCellHead,
            Field(local.KingKilled,before.KingKilled,effect.KingKilled),
            Field(local.CollectorMet,before.CollectorMet,effect.CollectorMet),
            Field(local.CollectorKilled,before.CollectorKilled,effect.CollectorKilled),
            Field(local.GiantKilled,before.GiantKilled,effect.GiantKilled),
            Field(local.KickedBackByBerserk,before.KickedBackByBerserk,effect.KickedBackByBerserk),
            Field(local.SewerCreature,before.SewerCreature,effect.SewerCreature),
            Field(local.TickPriest,before.TickPriest,effect.TickPriest),
            Field(local.SawGiantDisapeared,before.SawGiantDisapeared,effect.SawGiantDisapeared),
            Field(local.CavernDoorOpened,before.CavernDoorOpened,effect.CavernDoorOpened));
    }
}

// The two User images may have different personal milestones. Verify each separately.
internal sealed record StoryFields(StoryProgress Profile,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.Never)] StoryProgress? RunProfile);
internal interface IStoryImageCodec
{
    byte[] EmptyProfile();
    StoryFields Inspect(byte[] image);
    byte[] Project(byte[] image, StoryFields target);
}
