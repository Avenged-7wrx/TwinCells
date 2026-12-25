// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Linq;
using TwinCells.Compat;
using TwinCells.CoopGuide;

public static class CoopGuideChecks
{
    public static List<string> Run(out int total)
    {
        var failed = new List<string>();
        int count = 0;
        void Check(string name, bool passed)
        {
            count++;
            if (!passed)
                failed.Add(name);
        }

        Check("arm-prison-start", CoopGuideRules.CanArm(false, "PrisonStart", false, guideEnabled: true));
        Check("arm-wrong-level", !CoopGuideRules.CanArm(false, "PrisonCourtyard", false, guideEnabled: true));
        Check("arm-no-level", !CoopGuideRules.CanArm(false, null, false, guideEnabled: true));
        Check("arm-existing-intro", !CoopGuideRules.CanArm(true, "PrisonStart", false, guideEnabled: true));
        Check("arm-already-spawned-on-level", !CoopGuideRules.CanArm(false, "PrisonStart", true, guideEnabled: true));
        Check("toggle-off-blocks-arm", !CoopGuideRules.CanArm(false, "PrisonStart", false, guideEnabled: false));

        bool routed = CoopGuideRules.BlocksWorldJoin(nonActivationWorldForLaunch: true, complete: true, routed: true);
        Check("routed-join-blocks-after-completion", routed);
        Check("pending-world-join-blocks", CoopGuideRules.BlocksWorldJoin(true, false, false));
        Check("completed-unrouted-world-allows", !CoopGuideRules.BlocksWorldJoin(true, true, false));
        Check("branch-activation-or-other-launch-allows", !CoopGuideRules.BlocksWorldJoin(false, false, true));
        bool midRun = CoopGuideRules.UpdateJoinLatch(false, true, false, spawnPending: true, worldJoin: false);
        Check("mid-run-join-skips-spawn", CoopGuideRules.SpawnSkipReason(midRun, false) == "mid-run-join");
        bool routedLatch = CoopGuideRules.UpdateJoinLatch(false, true, false, spawnPending: false, worldJoin: routed);
        Check("routed-join-skips-spawn", CoopGuideRules.SpawnSkipReason(routedLatch, false) == "mid-run-join");
        Check("join-latch-survives-same-run-restart", CoopGuideRules.UpdateJoinLatch(midRun, true, false, false, false));
        Check("join-latch-clears-on-new-net", !CoopGuideRules.UpdateJoinLatch(midRun, false, false, false, false));
        Check("join-latch-clears-on-new-launch", !CoopGuideRules.UpdateJoinLatch(midRun, true, true, false, false));
        Check("seen-latch-skips-spawn", CoopGuideRules.SpawnSkipReason(false, true) == "seen");
        Check("blocked-join-takes-precedence-over-seen", CoopGuideRules.SpawnSkipReason(true, true) == "mid-run-join");
        Check("fresh-run-allows-spawn", CoopGuideRules.SpawnSkipReason(false, false) == null);

        var pairScope = CoopGuideRules.PersistenceScope(manualSlots: false, pairKnown: true);
        var manualScope = CoopGuideRules.PersistenceScope(manualSlots: true, pairKnown: false);
        var missingScope = CoopGuideRules.PersistenceScope(manualSlots: false, pairKnown: false);
        Check("pair-progress-uses-pair-scope", pairScope == CoopGuideScope.Pair);
        Check("manual-slot-uses-per-person-scope", manualScope == CoopGuideScope.ManualSlot);
        Check("missing-pair-does-not-use-manual-scope", missingScope == CoopGuideScope.None);
        Check("manual-slot-wins-over-known-pair",
            CoopGuideRules.PersistenceScope(manualSlots: true, pairKnown: true) == manualScope);
        Check("sixth-bubble-display-claims-without-full-reveal",
            CoopGuideRules.ShouldClaim(pairScope, false, false, sixthLineDisplayed: true,
                departedPrisonStart: false, highestFullyRevealed: 0));
        Check("departure-after-fully-revealed-two-claims",
            CoopGuideRules.ShouldClaim(manualScope, false, false, sixthLineDisplayed: false,
                departedPrisonStart: true, highestFullyRevealed: 2));
        Check("departure-before-fully-revealed-two-does-not-claim",
            !CoopGuideRules.ShouldClaim(pairScope, false, false, sixthLineDisplayed: false,
                departedPrisonStart: true, highestFullyRevealed: 1));
        Check("reveal-two-without-departure-does-not-claim",
            !CoopGuideRules.ShouldClaim(pairScope, false, false, sixthLineDisplayed: false,
                departedPrisonStart: false, highestFullyRevealed: 2));
        Check("routed-join-cannot-claim-on-departure",
            !CoopGuideRules.ShouldClaim(pairScope, routedLatch, false, sixthLineDisplayed: false,
                departedPrisonStart: true, highestFullyRevealed: 2));
        Check("mid-run-join-cannot-claim-on-sixth-display",
            !CoopGuideRules.ShouldClaim(manualScope, midRun, false, sixthLineDisplayed: true,
                departedPrisonStart: false, highestFullyRevealed: 5));
        Check("no-scope-prevents-claim",
            !CoopGuideRules.ShouldClaim(missingScope, false, false, sixthLineDisplayed: true,
                departedPrisonStart: false, highestFullyRevealed: 5));
        Check("claimed-latch-prevents-retry-even-after-write-failure",
            !CoopGuideRules.ShouldClaim(pairScope, false, true, sixthLineDisplayed: true,
                departedPrisonStart: true, highestFullyRevealed: 6));
        Check("show-again-clears-current-pair-and-manual", CoopGuideRules.ResetScopes(pairKnown: true) == (true, false, true));
        Check("show-again-without-pair-clears-all-pairs-and-manual", CoopGuideRules.ResetScopes(pairKnown: false) == (false, true, true));

        var noRetirement = CoopGuideCancelReason.None;
        var disconnect = CoopGuideCancelReason.Disconnect;
        var restart = CoopGuideCancelReason.Restart;
        Check("lost-net-retires", CoopGuideRules.SessionRetirement(false, false, false, true, false) == disconnect);
        Check("lost-partner-retires", CoopGuideRules.SessionRetirement(true, false, false, true, false) == disconnect);
        Check("initial-partner-absent-waits", CoopGuideRules.SessionRetirement(true, false, false, false, false) == noRetirement);
        Check("all-down-restart-retires", CoopGuideRules.SessionRetirement(true, true, false, true, false) == restart);
        Check("manual-restart-retires", CoopGuideRules.SessionRetirement(true, false, true, true, false) == restart);

        Check("spawn-ready", CoopGuideRules.CanSpawn(true, false, false, false));
        Check("spawn-partner-absent-waits", !CoopGuideRules.CanSpawn(false, false, false, false));
        Check("spawn-restart-pending-waits", !CoopGuideRules.CanSpawn(true, true, false, false));
        Check("spawn-awaiting-hero-waits", !CoopGuideRules.CanSpawn(true, false, true, false));
        Check("spawn-cinematic-active-waits", !CoopGuideRules.CanSpawn(true, false, false, true));

        // DIALOGUE-v2.md lines 24–30 and 34–40. Pin the approved spoken text.
        string[] russian =
        {
            "Двое безголовых в одной камере? Охрана такого не переживёт.",
            "Выходы тут с характером: пока не подойдёте оба, никого не выпустят. Лежачего друга прихватят с собой.",
            "Друг прилёг отдохнуть? Встань над ним и держи кнопку взаимодействия. Фляга отдаст один глоток. Нет глотка, нет и чуда.",
            "Ляжете оба, и всё по новой, с самой первой камеры. Я буду здесь. Я всегда здесь.",
            "Золото теперь общее, так что делите по-честному. Оружие достаётся тому, кто первым схватил.",
            "Добыча у каждого своя. Вынесут тебя через выход без сознания, и золото со свитками останутся тут. Я присмотрю.",
            "Забыли правила? Заговорите со мной ещё раз. Мне всё равно некуда идти."
        };
        string[] english =
        {
            "Two headless ones in one cell? The guards will never live this down.",
            "The exits here are picky: nobody gets out until you are both there. A friend who is down gets dragged along.",
            "Your friend is taking a nap? Stand over them and hold the interact button. Your flask gives up one sip. No sip, no miracle.",
            "If you both go down, it all starts over from the very first cell. I will be here. I am always here.",
            "Gold is shared now, so split it fairly. Weapons go to whoever grabs them first.",
            "Your loot is your own. Get carried through an exit while out cold, and your gold and scrolls stay here. I will look after them.",
            "Forgot the rules? Talk to me again. Not like I have anywhere to be."
        };
        string[] ids = { "1", "2", "3", "4", "5a", "5b", "6" };

        foreach (var (languageId, runMode, expectRussian, expectShared) in new[]
        {
            ("en", 0, false, false),
            ("fr:12345", 1, false, true),
            ("ru", 0, true, false),
            ("RU:12345", 1, true, true)
        })
        {
            string scenario = $"{languageId}:{runMode}";
            var dialogue = new CoopGuideQueue();
            Check($"start:{scenario}", dialogue.Start(PeerCompat.IsRussianLanguageId(languageId), runMode));
            int fifth = expectShared ? 4 : 5;
            int[] expected = { 0, 1, 2, 3, fifth, 6 };
            for (int i = 0; i < expected.Length; i++)
            {
                int index = expected[i];
                Check($"line:{ids[index]}:{scenario}",
                    dialogue.Slot == i + 1 && dialogue.LineId == ids[index] &&
                    dialogue.Text == (expectRussian ? russian : english)[index]);
                Check($"spoken-line-has-no-editorial-prefix:{ids[index]}:{scenario}",
                    !dialogue.Text.StartsWith('('));
                Check($"native-complete:{ids[index]}:{scenario}", dialogue.CompleteLine());
            }
            Check($"idle-after-six:{scenario}", !dialogue.IsActive &&
                dialogue.LineId == string.Empty && dialogue.Text == string.Empty);
        }

        var queue = new CoopGuideQueue();
        Check("fresh-idle", !queue.IsActive && queue.Slot == 0 && !queue.CompleteLine() && !queue.MarkFullyRevealed());
        Check("unset-locale-and-unknown-mode-use-english-ordinary",
            queue.Start(PeerCompat.IsRussianLanguageId(null), -1) && queue.Text == english[0] && !queue.SharedLoot);
        Check("active-talk-cannot-replace", !queue.Start(true, 1) && queue.Text == english[0]);
        Check("no-reveal-without-observation", queue.HighestFullyRevealed == 0);
        Check("reveal-does-not-advance", queue.MarkFullyRevealed() && queue.Slot == 1 && queue.HighestFullyRevealed == 1);
        Check("repeat-reveal-no-change", !queue.MarkFullyRevealed());
        Check("native-completion-advances", queue.CompleteLine() && queue.Slot == 2);
        Check("arrival-at-two-is-not-reveal", queue.HighestFullyRevealed == 1);
        Check("second-line-revealed", queue.MarkFullyRevealed() && queue.HighestFullyRevealed == 2);
        Check("none-does-not-cancel", !queue.Cancel(CoopGuideCancelReason.None) && queue.IsActive);
        Check("leaving-room-releases-queue", queue.Cancel(CoopGuideCancelReason.RoomExit) &&
            !queue.IsActive && queue.LastCancelReason == CoopGuideCancelReason.RoomExit && queue.HighestFullyRevealed == 2);
        Check("stale-completion-after-cancel", !queue.CompleteLine() && !queue.Cancel(CoopGuideCancelReason.Reload));
        Check("replay-from-one", queue.Start(true, 1) && queue.Slot == 1 && queue.Text == russian[0] &&
            queue.LastCancelReason == CoopGuideCancelReason.None);
        Check("replay-keeps-reveal-checkpoint", !queue.MarkFullyRevealed() && queue.HighestFullyRevealed == 2);

        foreach (var reason in Enum.GetValues<CoopGuideCancelReason>().Where(r => r != CoopGuideCancelReason.None))
        {
            var interrupted = new CoopGuideQueue();
            interrupted.Start(false, 0);
            Check($"cancel:{reason}", interrupted.Cancel(reason) && interrupted.LastCancelReason == reason &&
                !interrupted.IsActive && interrupted.HighestFullyRevealed == 0);
        }

        var probes = new List<(int, int)>();
        bool placed = CoopGuideRules.TryFindPlacement(10, 20, (x, y) =>
        {
            probes.Add((x, y));
            return x == 7;
        }, out int cellX, out int cellY);
        Check("first-accepted-placement", placed && cellX == 7 && cellY == 20 &&
            probes.SequenceEqual(new[] { (12, 20), (8, 20), (13, 20), (7, 20) }));
        probes.Clear();
        placed = CoopGuideRules.TryFindPlacement(10, 20, (x, y) =>
        {
            probes.Add((x, y));
            return false;
        }, out _, out _);
        Check("no-placement-is-bounded", !placed && probes.SequenceEqual(
            new[] { (12, 20), (8, 20), (13, 20), (7, 20), (14, 20), (6, 20), (15, 20), (5, 20), (16, 20), (4, 20) }));
        Check("placement-skips-overflow",
            CoopGuideRules.TryFindPlacement(int.MaxValue, 0, (_, _) => true, out cellX, out _) &&
            cellX == int.MaxValue - 2);

        const int mapWidth = 100;
        const int feet = 180;
        static bool ClearOf(int blockedX, int blockedY, int left, int top, int width, int height) =>
            blockedX < left || blockedX >= left + width || blockedY < top || blockedY >= top + height;
        bool WallAt65(int left, int top, int width, int height) =>
            ClearOf(65, feet, left, top, width, height);
        Check("placement-rejects-wall-next-to-feet",
            !CoopGuideRules.HasClearFootprint(64, feet, mapWidth, WallAt65));
        Check("placement-rejects-sprite-edge-and-ceiling",
            !CoopGuideRules.HasClearFootprint(64, feet, mapWidth,
                (left, top, width, height) => ClearOf(62, feet - 4, left, top, width, height)));
        Check("placement-allows-ground-below-feet",
            CoopGuideRules.HasClearFootprint(64, feet, mapWidth,
                (left, top, width, height) => ClearOf(64, feet + 1, left, top, width, height)));
        Check("placement-rejects-footprint-outside-map",
            !CoopGuideRules.HasClearFootprint(1, feet, mapWidth, (_, _, _, _) => true) &&
            !CoopGuideRules.HasClearFootprint(mapWidth - 2, feet, mapWidth, (_, _, _, _) => true) &&
            !CoopGuideRules.HasClearFootprint(64, 3, mapWidth, (_, _, _, _) => true));
        Check("placement-tries-next-cell-when-sprite-would-clip",
            CoopGuideRules.TryFindPlacement(62, feet,
                (x, y) => CoopGuideRules.HasClearFootprint(x, y, mapWidth, WallAt65), out cellX, out cellY) &&
            cellX == 60 && cellY == feet);

        foreach (bool mirror in new[] { false, true })
        {
            // PROBE-B12H, PrisonTube2: the flat start floor is not full collision.
            // Mirror the room to exercise the other horizontal probe order.
            var room = new dc.level.Room { MainX = mirror ? 49 : 150 };
            var map = new dc.level.LevelMap(room, mirror);
            var level = new dc.pr.Level(map);
            bool found = CoopGuidePlacement.TryFind(level, room, room.MainX, 45, out int x, out int y, out string anchor);
            Check($"PrisonTube2-places-on-start-floor:{(mirror ? "left-first" : "right-first")}",
                found && x == room.MainX + 2 && y == 45 && anchor == "main" &&
                map.getGroundY(x, y - 2) == y && !map.checkCollRect(x, y + 1, 1, 1, true));
        }

        total = count;
        return failed;
    }
}

// The placement adapter is compiled as-is against the native query results
// observed in the start room. The bridge types below supply only its dependencies.
namespace dc
{
    internal class Entity
    {
        internal bool destroyed => false;
        internal int cx => 0;
        internal int cy => 0;
    }
}

namespace dc.en
{
    internal class Interactive : Entity { }
    internal class LevelTrap : Entity { }
}

namespace dc.en.inter
{
    internal class Exit : Interactive { }
    internal class Portal : Interactive { }
    internal class Door : Interactive { }
    internal class ZDoor : Interactive { }
    internal class EntranceTeleporter : Interactive { }
}

namespace dc.hl.types
{
    internal sealed class ArrayObj
    {
        internal int length => 0;
        internal object? getDyn(int index) => throw new IndexOutOfRangeException();
    }
}

namespace dc.level
{
    internal sealed class Room
    {
        internal string rTemplate => "PrisonTube2";
        internal int x => 0;
        internal int y => 0;
        internal int MainX { get; init; }
        internal Marker? getMarker(string kind, string id, ref bool required) =>
            (kind, id) == ("UsableBody", "main") ? new Marker(MainX, 45) : null;
    }

    internal sealed record Marker(int cx, int cy);

    internal sealed class LevelMap(Room room, bool mirror)
    {
        internal int wid => 200;
        internal int hei => 100;
        internal Room getRoomAt(int x, int y) => room;
        internal int getGroundY(int x, int y) => 45;

        internal bool checkCollRect(int x, int y, int width, int height, bool collision)
        {
            int left = mirror ? wid - x - width : x;
            return collision ? left >= 154 || y > 46 : left + width <= 156 && y + height <= 46;
        }
    }
}

namespace dc.pr
{
    internal sealed class Level(dc.level.LevelMap levelMap)
    {
        internal dc.level.LevelMap map => levelMap;
        internal dc.hl.types.ArrayObj entities { get; } = new();
    }
}

namespace Hashlink
{
    internal interface IHashlinkPointer
    {
        IntPtr HashlinkPointer { get; }
    }
}

namespace ModCore.Utilities
{
    internal static class StringBridge
    {
        internal static string AsHaxeString(this string value) => value;
    }
}

namespace TwinCells.CoopGuide
{
    internal class CoopGuide
    {
        internal IntPtr HashlinkPointer => new(1);
    }

    internal static class CoopGuidePart
    {
        internal static bool Same(dc.level.Room left, dc.level.Room right) => ReferenceEquals(left, right);
    }
}
