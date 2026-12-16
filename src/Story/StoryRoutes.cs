// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;

namespace TwinCells.Story;

// Wire ordinals are append-only. The V35 entry/callback pins are in docs/story-routes.md.
internal enum StoryRoute
{
    Vine = 1, Teleport, Ram, Spider, Explorer, Custom, Challenger,
    HandOrb, QueenScriptedOrb, DraculaOrb, GiantOrb, PrisonStartOrb,
    HandNote, ScoringLocked, ScoringEnter, ScoringReturn, Astrolab,
    BeholderDeath, GiantDeath, GiantDeath4, ThroneKing, ThroneRevealed,
    CollectorMeet, CollectorRepeat, CollectorNormal, CollectorKing,
    Queen, DraculaPhase, DraculaEnding, RichterReturn,
    FountainDirect, FountainCredits, LighthouseDirect, LighthouseCredits,
    TimeKeeperFight, TimeKeeperKickBack
}

internal enum StoryPhase
{
    None, Note, LockedDoor, NewScoringGame, LoadSave, LevelExit, BeholderDeath,
    GiantDeath, GiantDeath4, KillKingCinem, NextScene, Credits, AfterCredits,
    TerminalBoundary, RevealedCinem, MeetCollectorEnd, StartCollectorFight,
    EndCollectorPreSmash, SmashCinem, EndCollectorPostSmash, EndCollectorPostSmashKS,
    DoubleHero, TitleScreen, QueenDefeated, EndQueenPreSmash, KillQueenCinem,
    FakeKillDooku, KillDookuBeastCinem, RichterDeath, HomunculusFountainExit,
    LighthousePipeExit, EnterRoomBoss, EnterTimeKeeperRoomFirst, StartCollectorFightAlt
}

internal static class StoryRoutes
{
    internal static bool Award(StoryRoute route) => route is >= StoryRoute.Vine and <= StoryRoute.PrisonStartOrb;

    internal static bool Valid(StorySource s) => s != null && Enum.IsDefined(s.Route) &&
        StoryWire.Token(s.Marker, 96) && s.Ordinal is >= 0 and <= 4095 && (s.Route switch
        {
            StoryRoute.Vine => s.Item == StoryItem.LadderKey,
            StoryRoute.Teleport => s.Item == StoryItem.TeleportKey,
            StoryRoute.Ram => s.Item == StoryItem.BreakableGroundKey,
            StoryRoute.Spider => s.Item == StoryItem.WallJumpKey,
            StoryRoute.Explorer => s.Item == StoryItem.ExploKey,
            StoryRoute.Custom => s.Item == StoryItem.CustomKey,
            StoryRoute.Challenger => s.Item == StoryItem.ScoringKey,
            StoryRoute.GiantOrb => s.Item == StoryItem.BossRune5,
            StoryRoute.PrisonStartOrb => s.Item is >= StoryItem.BossRune1 and <= StoryItem.BossRune5,
            StoryRoute.HandOrb or StoryRoute.QueenScriptedOrb or StoryRoute.DraculaOrb =>
                s.Item is >= StoryItem.BossRune1 and <= StoryItem.BossRune4,
            _ => s.Item == StoryItem.None
        });

    internal static ReadOnlySpan<StoryPhase> Steps(StoryRoute route) => route switch
    {
        StoryRoute.HandNote => [StoryPhase.Note],
        StoryRoute.ScoringLocked => [StoryPhase.LockedDoor],
        StoryRoute.ScoringEnter => [StoryPhase.NewScoringGame],
        StoryRoute.ScoringReturn => [StoryPhase.LoadSave],
        StoryRoute.Astrolab => [StoryPhase.LevelExit],
        StoryRoute.BeholderDeath => [StoryPhase.BeholderDeath],
        StoryRoute.GiantDeath => [StoryPhase.GiantDeath],
        StoryRoute.GiantDeath4 => [StoryPhase.GiantDeath4],
        StoryRoute.ThroneKing => [StoryPhase.KillKingCinem, StoryPhase.NextScene, StoryPhase.Credits,
            StoryPhase.AfterCredits, StoryPhase.TerminalBoundary],
        StoryRoute.ThroneRevealed => [StoryPhase.RevealedCinem],
        StoryRoute.CollectorMeet => [StoryPhase.MeetCollectorEnd, StoryPhase.StartCollectorFight],
        StoryRoute.CollectorRepeat => [StoryPhase.StartCollectorFightAlt],
        StoryRoute.CollectorNormal => [StoryPhase.EndCollectorPreSmash, StoryPhase.SmashCinem,
            StoryPhase.EndCollectorPostSmash, StoryPhase.Credits, StoryPhase.TerminalBoundary],
        StoryRoute.CollectorKing => [StoryPhase.EndCollectorPreSmash, StoryPhase.SmashCinem,
            StoryPhase.EndCollectorPostSmashKS, StoryPhase.DoubleHero, StoryPhase.Credits, StoryPhase.TitleScreen],
        StoryRoute.Queen => [StoryPhase.QueenDefeated, StoryPhase.EndQueenPreSmash, StoryPhase.KillQueenCinem,
            StoryPhase.Credits, StoryPhase.TerminalBoundary],
        StoryRoute.DraculaPhase => [StoryPhase.FakeKillDooku],
        StoryRoute.DraculaEnding => [StoryPhase.KillDookuBeastCinem, StoryPhase.Credits, StoryPhase.TerminalBoundary],
        StoryRoute.RichterReturn => [StoryPhase.RichterDeath, StoryPhase.LoadSave],
        StoryRoute.FountainDirect => [StoryPhase.HomunculusFountainExit, StoryPhase.TerminalBoundary],
        StoryRoute.FountainCredits => [StoryPhase.HomunculusFountainExit, StoryPhase.Credits, StoryPhase.TerminalBoundary],
        StoryRoute.LighthouseDirect => [StoryPhase.LighthousePipeExit, StoryPhase.TerminalBoundary],
        StoryRoute.LighthouseCredits => [StoryPhase.LighthousePipeExit, StoryPhase.Credits, StoryPhase.TerminalBoundary],
        StoryRoute.TimeKeeperFight => [StoryPhase.EnterRoomBoss],
        StoryRoute.TimeKeeperKickBack => [StoryPhase.EnterTimeKeeperRoomFirst, StoryPhase.TerminalBoundary],
        _ => []
    };

    internal static bool Terminal(StoryRoute route)
    {
        var steps = Steps(route);
        return !steps.IsEmpty && steps[^1] is StoryPhase.TerminalBoundary or StoryPhase.TitleScreen;
    }

    internal static bool Allows(StorySource source, StoryOutcome outcome)
    {
        if (outcome?.Effects is not { } effects || !effects.Valid()) return false;
        if (!Award(source.Route)) return outcome.Disposition == StoryDisposition.Scene && effects == StoryProgress.Empty;
        if (outcome.Disposition == StoryDisposition.Owned) return effects == StoryProgress.Empty;
        return outcome.Disposition == StoryDisposition.Earned && effects.Items == StoryProgress.Bit(source.Item) &&
            effects == new StoryProgress(effects.Items, source.Item == StoryItem.BossRune5 && effects.BossCellHead,
                SewerCreature: source.Item == StoryItem.TeleportKey ? effects.SewerCreature : null);
    }

    internal static bool PhaseResults(StoryPhase phase, StoryResults? results) => results == null ||
        (PhaseResult(phase, results.Host) && PhaseResult(phase, results.Partner));

    private static bool PhaseResult(StoryPhase phase, StoryOutcome result)
    {
        if (result?.Disposition != StoryDisposition.Scene || result.Effects is not { } p || !p.Valid()) return false;
        var empty = StoryProgress.Empty;
        return p == empty || p == (phase switch
        {
            StoryPhase.NextScene => empty with { KingKilled = 1, Items = p.Items & StoryProgress.Bit(StoryItem.HomKey) },
            StoryPhase.GiantDeath or StoryPhase.GiantDeath4 => empty with { GiantKilled = 1 },
            StoryPhase.MeetCollectorEnd => empty with { CollectorMet = 1 },
            StoryPhase.EndCollectorPostSmash => empty with { CollectorKilled = 1 },
            StoryPhase.EndCollectorPostSmashKS => empty with { CollectorKilled = p.CollectorKilled == 1 ? 1 : null,
                KickedBackByBerserk = p.KickedBackByBerserk == 0 ? 0 : null },
            StoryPhase.EnterTimeKeeperRoomFirst => empty with { KickedBackByBerserk = 1 },
            _ => empty
        });
    }
}
