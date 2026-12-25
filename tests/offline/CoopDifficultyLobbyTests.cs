using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using TwinCells.Difficulty;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static class CoopDifficultyLobbyTests
{
    public static void TestR9LobbyShapesAndLabels(TestContext test)
    {
        foreach (bool russian in new[] { false, true })
        {
            string label = CoopDifficultyRules.Text("difficulty", russian, CoopDifficultyRules.Name(CoopDifficulty.Hard, russian));
            string pairLabel = CoopDifficultyRules.Text("diffNew", russian, CoopDifficultyRules.Name(CoopDifficulty.Normal, russian));
            string save = russian ? "Сохранение: слот 4" : "Save: Slot 4";
            string back = russian ? "Назад" : "Back";
            string pair = russian ? "Прогресс пары" : "Pair progress";
            string[] old = { "Continue (Normal Mode)", "Normal Mode", "Custom Mode", "Ready: On", save, back };
            var labels = old.Take(3).Append(label).Concat(old.Skip(3).Take(2)).ToArray();
            foreach (var tail in new[] { new[] { back }, new[] { "Invite Steam friends", back }, new[] { pair, back },
                new[] { pair, "Invite Steam friends", back } })
            {
                var kinds = LobbyUiRules.Classify(true, labels.Concat(tail).ToArray(), back);
                Equal(UiButtonKind.Difficulty, kinds[3], "host difficulty after Custom");
                Equal(UiButtonKind.Save, kinds[5], "localized save by position");
                Equal(UiButtonKind.Back, kinds[^1], "the exit stays last");
                var rows = LobbyUiRules.Rows(true, kinds);
                Equal(2, rows.Count, "host buttons fit between the color controls and the hint");
                Equal(3, rows[0][^1], "the selector follows Custom Mode in the launch row");
                if (tail.Length >= 2 && tail[^2] == "Invite Steam friends")
                    Equal(UiButtonKind.Invite, kinds[^2], "Steam invite");
            }
            Equal(UiButtonKind.Save, LobbyUiRules.Classify(true, old, back)[4], "old host shape");
            Equal(UiButtonKind.Difficulty, LobbyUiRules.Classify(true, new[] { pairLabel, back }, back)[0], "pair fallback");
            Equal(label, LobbyUiRules.SelectedDifficulty(label), "client line retains translated label");
            Equal(pairLabel, LobbyUiRules.SelectedDifficulty(pairLabel), "pair line retains translated label");
            Equal<string?>(null, LobbyUiRules.LabelKey(UiButtonKind.Difficulty), "button keeps supplied label");
            Equal<string?>(null, LobbyUiRules.HelpKey(UiButtonKind.Difficulty), "button keeps live difficulty help");
        }
    }

    // The tags of the base mod's NetNode.HandleLine (release IL 9853-14209), CSF and CoopLobby. The list lived in part 24's
    // checks until NET13 B56 deleted its CCMB1 exchange.
    private static readonly string[] PinnedTags =
    {
        "ANIM|","ATK|","BOSSCINE|","BOSSHEROTELE|","BOSSRUNE|","BOSSRUNE_UPDATE_CELLS|","BYE","CGDATA|","COOPID|","DIED","EXITCOMMIT|",
        "EXITREADY|","GEN|","HEAD","HEAD|","HEADANIM|","HELLO","HP|","HPMULT|","HXSYNC|","ID|","INTERBREAK|","INTERCHEST|","INTERDOOR|","INTERELEV|",
        "INTERELEVSTATE|","INTERPLATE|","INTERPORTAL|","INTERTELEPORT|","INTERVINELADDER|","INV","INV|","KICK","LAUNCHMODE|","LDESC|","LEVEL|","LGRAPH|",
        "LOBBYSTATE|","LSEED|","PDOWN|","PING","PREVIVE|","READY|","RESTART|","RUNACK","RUNACK|","RUNCANCEL","RUNCANCEL|","RUNCOMMIT","RUNCOMMIT|",
        "RUNEPROG|","RUNEXEC","RUNEXEC|","RUNQUEUED","RUNQUEUED|","RUNREADY","RUNREADY|","SEED|","SKIN","SKIN|","SPAWNANCHOR|","USER","USER|","WELCOME","ZROOM|",
        "MOB","CSFJOIN1","CSFJ","CSFEPOCH|","MOBEPOCH|","CSFEL1|","CSFCINEANIM1|","CPCOL1|"
    };

    public static void TestR10OptionsTagIsolation(TestContext test)
    {
        var root = test.Settings["RepoRoot"];
        var lines = Directory.GetFiles(Path.Combine(root, "legacy/server"), "*.cs").Select(File.ReadAllText);
        var tags = lines.SelectMany(line => Regex.Matches(line, @"""([A-Z][A-Z0-9_]*\|)""")
            .Select(match => match.Groups[1].Value)).Concat(PinnedTags).Append("PAIR_")
            .Append(CoopDifficultyRules.OptionsTag).Append(CoopDifficultyRules.AckTag)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var options in new[] { CoopDifficultyRules.OptionsTag, CoopDifficultyRules.AckTag })
            foreach (var tag in tags)
                if (tag != options)
                    True(!tag.StartsWith(options, StringComparison.OrdinalIgnoreCase) &&
                        !options.StartsWith(tag, StringComparison.OrdinalIgnoreCase), $"tag collision {options} / {tag}");
    }

    public static void TestR11RetiredWireAndReceivePersistence(TestContext test)
    {
        var root = test.Settings["RepoRoot"];
        foreach (string tree in new[] { "legacy", "parts", "src" })
            foreach (string file in Directory.GetFiles(Path.Combine(root, tree), "*.cs", SearchOption.AllDirectories))
                True(!File.ReadAllText(file).Contains("HPMULT|", StringComparison.OrdinalIgnoreCase), file);

        string wire = File.ReadAllText(Path.Combine(root, "legacy/server/server.NetNode.Difficulty.cs"));
        var receive = wire[wire.IndexOf("private void ReceiveDifficultyOptions(", StringComparison.Ordinal)..
            wire.IndexOf("private void ReceiveDifficultyAck(", StringComparison.Ordinal)];
        True(!receive.Contains("MultiplayerSettingsStorage", StringComparison.Ordinal), "receive stores the offer in memory");
        string lobby = File.ReadAllText(Path.Combine(root, "legacy/UI/ConnectionUI/LobbySession.Difficulty.cs"));
        var changed = lobby[lobby.IndexOf("internal static void NotifyDifficultyOptionsChanged(", StringComparison.Ordinal)..
            lobby.IndexOf("private static bool CanChangeDifficulty(", StringComparison.Ordinal)];
        True(!changed.Contains("MultiplayerSettingsStorage", StringComparison.Ordinal), "notice only resets local Ready");
    }
}
