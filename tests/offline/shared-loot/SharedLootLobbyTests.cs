// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// M2 BETA1 B4: the player-facing Shared Loot beta texts (SharedLootLobby) and their fit. The game cannot run offline, so
// the fit is a character budget: the lobby hint box is 600 mockup px at size 12 (LobbyUiView.SetHint, StageW - 40),
// about 83 Latin / 77 Cyrillic characters at 100 % and 104 / 96 after the 80 % shrink (then it ellipsizes); a pair
// panel line must not outgrow the shipped pair lines; a HUD notice must not outgrow the longest shipped pair notice
// (LobbySession.NotifyPairPaused, read from the source here).
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static class SharedLootLobbyTests
{
    private const string KillSwitch = "TC_SHARED_LOOT_DISABLE";
    private const int HintLatin = 83, HintCyrillic = 77;

    private static int HintBudget(bool russian) => russian ? HintCyrillic : HintLatin;

    public static void TestPlanTexts(TestContext t)
    {
        Equal("Beta. Shared gold. Both get cells. Gear goes to whoever picks it up.", SharedLootLobby.Help(false), "help EN");
        Equal("Бета. Золото общее. Клетки получают оба. Вещи получает тот, кто их поднял.", SharedLootLobby.Help(true), "help RU");
        Equal("Shared Loot is off for the rest of this run after an error. Play continues as Ordinary.",
            SharedLootLobby.OffNotice(false), "LOOT_OFF notice EN");
        Equal("Общая добыча отключена до конца забега из-за ошибки. Игра продолжается в обычном режиме.",
            SharedLootLobby.OffNotice(true), "LOOT_OFF notice RU");
        Equal("Shared Loot", SharedLootLobby.Name((int)LootMode.SharedLoot, false), "name EN");
        Equal("Общая добыча", SharedLootLobby.Name((int)LootMode.SharedLoot, true), "name RU");
        Equal("Ordinary", SharedLootLobby.Name((int)LootMode.Ordinary, false), "ordinary EN");
        Equal("Обычный", SharedLootLobby.Name((int)LootMode.Ordinary, true), "ordinary RU");
    }

    public static void TestUnavailableNamesTheKillSwitch(TestContext t)
    {
        Equal("Shared Loot is off on this PC (TC_SHARED_LOOT_DISABLE=1).", SharedLootLobby.Unavailable(false, KillSwitch), "EN");
        Equal("Общая добыча выключена на этом ПК (TC_SHARED_LOOT_DISABLE=1).", SharedLootLobby.Unavailable(true, KillSwitch), "RU");
        foreach (bool russian in new[] { false, true })
        {
            True(SharedLootLobby.Unavailable(russian, KillSwitch).Contains(KillSwitch + "=1", StringComparison.Ordinal),
                "the hint names the kill switch and its value");
            True(SharedLootLobby.Unavailable(russian, "COOP_PACK_DISABLE").Contains("COOP_PACK_DISABLE=1", StringComparison.Ordinal),
                "the hint names the switch that turned every module off");
            string other = SharedLootLobby.Unavailable(russian, null);
            True(!other.Contains("=1", StringComparison.Ordinal) && !other.Contains("DISABLE", StringComparison.Ordinal),
                "no switch is named when none is the reason");
            True(!SharedLootLobby.Unavailable(russian, KillSwitch).Contains("build", StringComparison.OrdinalIgnoreCase) &&
                !other.Contains("build", StringComparison.OrdinalIgnoreCase), "the beta build is no longer the reason");
        }
        // Every hint of the mode comes from SharedLootLobby; nothing player-facing says QA any more.
        var root = t.Settings["RepoRoot"];
        string pair = File.ReadAllText(Path.Combine(root, "legacy/UI/ConnectionUI/LobbySession.Pair.cs"));
        True(!pair.Contains("QA only", StringComparison.Ordinal) && !pair.Contains("Только QA", StringComparison.Ordinal),
            "the mode button no longer says QA only");
        True(pair.Contains("SharedLootLobby.Help(ru)", StringComparison.Ordinal), "the mode button shows the beta help");
        Equal(2, Regex.Matches(pair, @"\? null : SharedLootUnavailable\(ru\)").Count, "Continue and New run name the reason");
        True(pair.Contains("RefusedSharedLootOffer != null ? SharedLootUnavailable(ru)", StringComparison.Ordinal),
            "the client Ready hint names the reason");
    }

    public static void TestCanStart(TestContext t)
    {
        foreach (bool enabled in new[] { false, true })
        {
            True(SharedLootLobby.CanStart((int)LootMode.Ordinary, enabled), "Ordinary always starts");
            Equal(enabled, SharedLootLobby.CanStart((int)LootMode.SharedLoot, enabled), "Shared Loot follows the gate");
            True(!SharedLootLobby.CanStart(2, enabled) && !SharedLootLobby.CanStart(-1, enabled), "unknown modes never start");
        }
    }

    public static void TestTextsAreGlyphSafeAndFit(TestContext t)
    {
        var root = t.Settings["RepoRoot"];
        string pair = File.ReadAllText(Path.Combine(root, "legacy/UI/ConnectionUI/LobbySession.Pair.cs"));
        var paused = Regex.Match(pair, @"NotifyPairPaused\(\) => MultiplayerUI\.PushSystemMessage\(PairText\(\s*""([^""]+)"",\s*""([^""]+)""\)\);");
        True(paused.Success, "read the shipped pair notice");
        foreach (bool russian in new[] { false, true })
        {
            string help = SharedLootLobby.Help(russian), notice = SharedLootLobby.OffNotice(russian);
            var hints = new[] { help, SharedLootLobby.Unavailable(russian, KillSwitch), SharedLootLobby.Unavailable(russian, "COOP_PACK_DISABLE"),
                SharedLootLobby.Unavailable(russian, null) };
            foreach (string text in hints.Append(notice).Append(SharedLootLobby.Name((int)LootMode.SharedLoot, russian)))
            {
                Equal(text, LobbyUiPageRules.Plain(text), "glyph-safe: " + text);
                True(text.All(c => c < 0x80 || c >= 0x0400 && c <= 0x04FF), "Latin or Cyrillic only: " + text);
                True(russian == text.Any(c => c >= 0x0400 && c <= 0x04FF), "one language per text: " + text);
            }
            foreach (string hint in hints)
                True(hint.Length <= HintBudget(russian), $"hint fits at 100 % ({hint.Length} <= {HintBudget(russian)}): {hint}");
            int shipped = paused.Groups[russian ? 2 : 1].Value.Length;
            True(notice.Length <= shipped, $"the LOOT_OFF notice ({notice.Length}) is not longer than the shipped pair notice ({shipped})");
        }
    }

    public static void TestRefusedOfferLinesFit(TestContext t)
    {
        // The client's pair panel lines for a refused offer (LobbySession.DrawClientDifficulty) must not outgrow the lines
        // it already shows for an accepted Shared Loot offer.
        var root = t.Settings["RepoRoot"];
        string lobby = File.ReadAllText(Path.Combine(root, "legacy/UI/ConnectionUI/LobbySession.Difficulty.cs"));
        True(lobby.Contains("\" · \" + PairText(\"off\", \"выключена\")", StringComparison.Ordinal), "read the refused-offer suffix");
        foreach (bool russian in new[] { false, true })
        {
            string loot = SharedLootLobby.Name((int)LootMode.SharedLoot, russian);
            string refused = loot + " · " + (russian ? "выключена" : "off");
            string accepted = loot + " · " + (russian ? "Нормальная" : "Normal");
            foreach (string prefix in russian ? new[] { "Новый забег: ", "Предложено для продолжения: " } : new[] { "New run: ", "Continue offer: " })
            {
                True((prefix + refused).Length <= (prefix + accepted).Length, "refused line fits: " + prefix + refused);
                True(LobbyUiRules.SelectedDifficulty(prefix + refused) != null || LobbyUiRules.ContinueDifficulty(prefix + refused) != null,
                    "the overlay shows the refused line: " + prefix);
            }
        }
    }
}
