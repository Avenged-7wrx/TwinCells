// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using TwinCells.Modes.SharedLoot;

namespace TwinCells.CoopGuide;

internal static class CoopGuideRules
{
    internal const int LineCount = 6;

    // M2 spike: conversation range is independent of the native one-shot greet radius.
    internal const int ConversationRange = 7;

    // M2 spike: probe a few cells either side of the chosen anchor. The room adapter checks
    // ground height, room boundaries and clearance, and selects the anchor for each variant.
    private static readonly int[] PlacementOffsets = { 2, -2, 3, -3, 4, -4, 5, -5, 6, -6 };

    // DIALOGUE-v2.md, payload only. The table stores both variants of slot five.
    private static readonly (string Id, string Russian, string English)[] Lines =
    {
        ("1", "Двое безголовых в одной камере? Охрана такого не переживёт.",
            "Two headless ones in one cell? The guards will never live this down."),
        ("2", "Выходы тут с характером: пока не подойдёте оба, никого не выпустят. Лежачего друга прихватят с собой.",
            "The exits here are picky: nobody gets out until you are both there. A friend who is down gets dragged along."),
        ("3", "Друг прилёг отдохнуть? Встань над ним и держи кнопку взаимодействия. Фляга отдаст один глоток. Нет глотка, нет и чуда.",
            "Your friend is taking a nap? Stand over them and hold the interact button. Your flask gives up one sip. No sip, no miracle."),
        ("4", "Ляжете оба, и всё по новой, с самой первой камеры. Я буду здесь. Я всегда здесь.",
            "If you both go down, it all starts over from the very first cell. I will be here. I am always here."),
        ("5a", "Золото теперь общее, так что делите по-честному. Оружие достаётся тому, кто первым схватил.",
            "Gold is shared now, so split it fairly. Weapons go to whoever grabs them first."),
        ("5b", "Добыча у каждого своя. Вынесут тебя через выход без сознания, и золото со свитками останутся тут. Я присмотрю.",
            "Your loot is your own. Get carried through an exit while out cold, and your gold and scrolls stay here. I will look after them."),
        ("6", "Забыли правила? Заговорите со мной ещё раз. Мне всё равно некуда идти.",
            "Forgot the rules? Talk to me again. Not like I have anywhere to be.")
    };

    internal static bool CanArm(bool existing, string? levelId, bool alreadySpawned, bool guideEnabled)
        => guideEnabled && !existing && levelId == "PrisonStart" && !alreadySpawned;

    internal static string? SpawnSkipReason(bool blockedJoin, bool seen)
        => blockedJoin ? "mid-run-join" : seen ? "seen" : null;

    internal static CoopGuideScope PersistenceScope(bool manualSlots, bool pairKnown)
        => manualSlots ? CoopGuideScope.ManualSlot : pairKnown ? CoopGuideScope.Pair : CoopGuideScope.None;

    internal static bool ShouldClaim(CoopGuideScope scope, bool blockedJoin, bool alreadyClaimed,
        bool sixthLineDisplayed, bool departedPrisonStart, int highestFullyRevealed)
        => scope != CoopGuideScope.None && !blockedJoin && !alreadyClaimed &&
            (sixthLineDisplayed || (departedPrisonStart && highestFullyRevealed >= 2));

    internal static (bool ClearPair, bool ClearAllPairs, bool ClearManual) ResetScopes(bool pairKnown)
        => (pairKnown, !pairKnown, true);

    internal static bool BlocksWorldJoin(bool nonActivationWorldForLaunch, bool complete, bool routed)
        => nonActivationWorldForLaunch && (!complete || routed);

    internal static bool UpdateJoinLatch(bool blocked, bool sameNet, bool launchChanged, bool spawnPending, bool worldJoin)
        => (blocked && sameNet && !launchChanged) || spawnPending || worldJoin;

    internal static CoopGuideCancelReason SessionRetirement(bool currentSession, bool allDownRestart, bool manualRestart,
        bool hadPartner, bool hasPartner)
    {
        if (!currentSession)
            return CoopGuideCancelReason.Disconnect;
        if (allDownRestart || manualRestart)
            return CoopGuideCancelReason.Restart;
        return hadPartner && !hasPartner ? CoopGuideCancelReason.Disconnect : CoopGuideCancelReason.None;
    }

    internal static bool CanSpawn(bool hasPartner, bool restartPending, bool awaitingHero, bool cinematic)
        => hasPartner && !restartPending && !awaitingHero && !cinematic;

    // The adapter provides the house language decision from GameLanguage.IsRussian().
    internal static (string Id, string Text) GetLine(int slot, bool isRussian, bool sharedLoot)
    {
        int index = slot switch
        {
            5 => sharedLoot ? 4 : 5,
            6 => 6,
            >= 1 and <= 4 => slot - 1,
            _ => throw new ArgumentOutOfRangeException(nameof(slot))
        };
        var line = Lines[index];
        return (line.Id, isRussian ? line.Russian : line.English);
    }

    internal static bool HasClearFootprint(int x, int floor, int mapWidth, Func<int, int, int, int, bool> isClear)
    {
        // Architect's visible idle frames are up to 100×114 px, anchored at the
        // bottom centre of the 105×121 px source frame. Level cells are 24 px.
        const int halfWidth = 2;
        const int height = 5;
        return x >= halfWidth && x < mapWidth - halfWidth && floor >= height - 1 &&
            isClear(x - halfWidth, floor - height + 1, halfWidth * 2 + 1, height);
    }

    internal static bool TryFindPlacement(int originX, int originY, Func<int, int, bool> accept, out int x, out int y)
    {
        foreach (int offset in PlacementOffsets)
        {
            long candidateX = (long)originX + offset;
            if (candidateX is >= int.MinValue and <= int.MaxValue && accept((int)candidateX, originY))
            {
                x = (int)candidateX;
                y = originY;
                return true;
            }
        }

        x = y = 0;
        return false;
    }
}

internal enum CoopGuideScope
{
    None,
    Pair,
    ManualSlot
}

internal enum CoopGuideCancelReason
{
    None,
    RoomExit,
    OutOfRange,
    Downed,
    Cinematic,
    Disconnect,
    Teardown,
    Restart,
    Reload,
    SpeechUnavailable
}

internal sealed class CoopGuideQueue
{
    private bool _isRussian;
    private bool _sharedLoot;

    internal int Slot { get; private set; }
    internal bool IsActive => Slot != 0;
    internal bool SharedLoot => _sharedLoot;
    internal string LineId => IsActive ? CoopGuideRules.GetLine(Slot, _isRussian, _sharedLoot).Id : string.Empty;
    internal string Text => IsActive ? CoopGuideRules.GetLine(Slot, _isRussian, _sharedLoot).Text : string.Empty;
    internal int HighestFullyRevealed { get; private set; }
    internal CoopGuideCancelReason LastCancelReason { get; private set; }

    // Used by both native greeting and Talk. Capture language and mode for this sequence.
    internal bool Start(bool isRussian, int runMode)
    {
        if (IsActive)
            return false;

        _isRussian = isRussian;
        _sharedLoot = runMode == (int)LootMode.SharedLoot;
        LastCancelReason = CoopGuideCancelReason.None;
        Slot = 1;
        return true;
    }

    // The adapter observes full reveal while the local listener is present.
    internal bool MarkFullyRevealed()
    {
        if (Slot <= HighestFullyRevealed)
            return false;

        HighestFullyRevealed = Slot;
        return true;
    }

    // A native completion event releases the slot. Observing full reveal alone does not.
    internal bool CompleteLine()
    {
        if (!IsActive)
            return false;

        Slot = Slot == CoopGuideRules.LineCount ? 0 : Slot + 1;
        return true;
    }

    internal bool Cancel(CoopGuideCancelReason reason)
    {
        if (!IsActive || reason == CoopGuideCancelReason.None)
            return false;

        Slot = 0;
        LastCancelReason = reason;
        return true;
    }
}
