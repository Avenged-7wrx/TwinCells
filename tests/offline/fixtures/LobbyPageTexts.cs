// NET13-GAMEFIX D3 and D7. Every text of the lobby pages at 1280x720, in the four languages of the mod, with the longest values. The
// DLL builds and measures the pages, the managed scene of MenuPadChecks holds them. On a line of 16 px a Russian character is 7 px wide,
// a Latin one 6 and a Chinese one 15. In the captures of the in-game check the fonts of the game are 3 % (Russian) and 6 % narrower.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using HarmonyLib;
using TwinCells.Difficulty;
using TwinCells.Pairs;
using Lobby = DeadCellsMultiplayerMod.LobbySession;
using S = MenuScene;

public static partial class MenuPadChecks
{
    static readonly List<string> cut = new();
    static bool offerChanged;
    static bool Offered(ref DifficultyOptions? __result) { __result = CoopDifficultyHooks.Session.Options; return false; }
    static bool NoticeOf(ref int __result) { __result = offerChanged ? CoopDifficultyHooks.Session.Revision : 0; return false; }
    // The player's own name and a friend's name have no limit, so the page shortens them.
    static void WasCut(string __0, string __result) { if (__0 != __result) cut.Add(__0); }
    static IEnumerable<string> CutNow()
    {
        var shown = Shown().OfType<dc.ui.Text>().Select(t => (string?)S.Peek(t, "text") ?? "").Where(t => t.EndsWith("...")).ToList();
        return cut.Distinct().Where(c => shown.Any(t => c.StartsWith(t[..^3], StringComparison.Ordinal))).ToList();
    }
    static int WideText(dc.h2d.Text t) => ((string?)S.Peek(t, "text") ?? "").Sum(c => c > 0x2E80 ? 15 : language == "ru" ? 7 : 6);

    const string LongId = "T_AfterBridge";
    // Lang.t of "Passage vers le Gué des Brumes et le Sanctuaire Endormi", the longest level name of the game.
    static readonly Dictionary<string, string> LongLevel = new()
    {
        ["en"] = "Passage to the Stilt Village and the Slumbering Sanctuary", ["ru"] = "Проход к Деревне на сваях и к Дремлющему святилищу",
        ["es"] = "Pasaje a la Aldea sobre Pilotes y al Santuario Durmiente", ["zh"] = "\u901A\u5F80\u9AD8\u811A\u6751\u548C\u6C89\u7761\u5723\u6240\u7684\u901A\u9053"
    };
    static bool LevelName(string __0, ref string __result) { __result = __0 == LongId ? LongLevel[language!] : __0; return false; }

    static PairManifest Save(int level, int mode, bool run = true) => new(1, 1, "v35", "pair", "coop", 1234, null, run,
        new PairSummary(LongId, 1, 1, 5, false, "2026-12-23T08:09:10.0000000Z", level, mode), Array.Empty<PairFile>());

    static Dictionary<string, string> Translations(string folder, string language)
    {
        var all = new Dictionary<string, string>();
        var file = Path.Combine(folder, $"main.{language}.po");
        foreach (Match m in Regex.Matches(File.ReadAllText(file), "msgid \"((?:[^\"\\\\]|\\\\.)+)\"\\s*msgstr \"((?:[^\"\\\\]|\\\\.)+)\""))
            all[Regex.Unescape(m.Groups[1].Value)] = Regex.Unescape(m.Groups[2].Value);
        return all;
    }

    static (double X, double Y, double W, double H, string Text) Box(dc.ui.Text t) => (S.Number(t, "x"), S.Number(t, "y"),
        WideText(t) * S.Number(t, "scaleX", 1), 16 * S.Number(t, "scaleY", 1), (string?)S.Peek(t, "text") ?? "");
    static bool Meet((double X, double Y, double W, double H, string Text) a, (double X, double Y, double W, double H, string Text) b) =>
        a.X < b.X + b.W - 3 && b.X < a.X + a.W - 3 && a.Y < b.Y + b.H - 3 && b.Y < a.Y + a.H - 3; // a line box has some air above and below

    /// <summary>Nothing is cut, nothing lies on something else, and nothing is outside the window. Each button's hint counts too.</summary>
    static void LookAt(string label, Action show, params string[] must)
    {
        ConnectionUI.DismissAndHide();
        Frame();
        cut.Clear();
        Open(show, fresh: false);
        Frame();
        var lost = CutNow().ToList();
        var problems = new List<string>();
        var scene = Shown();
        var texts = scene.OfType<dc.ui.Text>().Select(Box).Where(t => t.Text.Length > 0).ToList();
        var frames = scene.OfType<dc.h2d.Graphics>().Select(g => (G: g, D: S.Drawn(g))).Where(f => f.D.Count >= 2 && f.D[1].W < f.D[0].W && f.D[0].H < 105)
            .Select(f => (X: S.Number(f.G, "x"), Y: S.Number(f.G, "y"), W: f.D[0].W, H: f.D[0].H, Text: "")).ToList();
        for (int i = 0; i < texts.Count; i++)
        {
            var t = texts[i];
            // The cards hold their own texts, in the coordinates of the card.
            if (t.X < 0 || t.Y < 0 || t.X + t.W > S.Width + 1 || t.Y + t.H > S.Height + 1) problems.Add($"outside: {t.Text}");
            for (int j = i + 1; j < texts.Count; j++) if (Meet(t, texts[j]) && !OnCard(t) && !OnCard(texts[j])) problems.Add($"\"{t.Text}\" on \"{texts[j].Text}\"");
            foreach (var f in frames) if (Meet(t, f) && !OnCard(t) && (t.X < f.X || t.X + t.W > f.X + f.W + 1)) problems.Add($"\"{t.Text}\" over the edge of a button");
        }
        for (int i = 0; i < frames.Count; i++) for (int j = i + 1; j < frames.Count; j++) if (Meet(frames[i], frames[j])) problems.Add($"two buttons on each other at {frames[i].X:0},{frames[i].Y:0}");
        foreach (var discs in scene.OfType<dc.h2d.Graphics>().Select(g => S.Peek(g, "discs")).OfType<List<(double X, double Y, double R, int Color)>>())
            foreach (var d in discs.Where(d => d.R > 7 && d.R < 30))
                foreach (var f in frames) if (Meet(f, (d.X - d.R, d.Y - d.R, 2 * d.R, 2 * d.R, ""))) problems.Add($"a button on the colours at {f.X:0},{f.Y:0}");
        var all = string.Join(" | ", texts.Select(t => t.Text));
        foreach (var word in must) if (!all.Contains(word)) problems.Add($"\"{word}\" is not there");
        if (all.Contains("lan:") || all.Contains(LongId)) problems.Add("an internal id is on the page");
        // The hint of every button.
        foreach (var hit in scene.OfType<dc.h2d.Interactive>().Where(i => S.Peek(i, "onOver") != null).ToList())
        {
            cut.Clear();
            S.MouseX += 40;
            ((HaxeProxy.Runtime.HlAction<dc.hxd.Event>)S.Peek(hit, "onOver")!).Invoke(null!);
            Frame();
            lost.AddRange(CutNow().Select(c => "hint: " + c));
            ((HaxeProxy.Runtime.HlAction<dc.hxd.Event>)S.Peek(hit, "onOut")!).Invoke(null!);
        }
        // And of every selection with the gamepad: the hint of the button and the state of the lobby share the line.
        foreach (var way in new[] { "down", "right", "right", "right", "up", "left", "left", "left", "up", "right", "right" })
        {
            cut.Clear();
            Tap(way);
            lost.AddRange(CutNow().Select(c => "selected: " + c));
        }
        lost = lost.Distinct().ToList();
        Check(texts.Count > 4 && lost.Count == 0 && problems.Count == 0, $"D3 {label}: {texts.Count} texts" + (lost.Count == 0 ? "" : $"; cut {lost.Count}: " + string.Join(" // ", lost)) +
            (problems.Count == 0 ? "" : "; " + string.Join(" // ", problems.Distinct().Take(6))));
        if (Environment.GetEnvironmentVariable("LOBBY_TEXTS") == "1") Console.WriteLine("    " + all);

        bool OnCard((double X, double Y, double W, double H, string Text) t) => t.X < 180 * Scale && t.Y < 206 * Scale && t.Text is "Ann" or "Bob" || cards.Contains(t.Text);
    }
    static readonly HashSet<string> cards = new();

    public static int RunTexts(string languages)
    {
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(new Sink()).CreateLogger();
        Lobby._log = Serilog.Log.Logger;
        Install();
        realOffer = true;
        Patch(typeof(NetNode), "get_RemoteDifficultyOptions", nameof(Offered));
        Patch(typeof(NetNode), "get_DifficultyNoticeRevision", nameof(NoticeOf));
        Patch(typeof(Lobby), "get_SharedLootOptionsEnabled", nameof(Yes));
        if (typeof(ConnectionUI).Assembly.GetType("TwinCells.UI.LevelNames") is { } levels) S.Prefix(levels.GetMethod("Of", All)!, nameof(LevelName), typeof(MenuPadChecks));
        S.Hooks.Patch(typeof(LobbyUiRules).GetMethod("Ellipsize", All), postfix: new HarmonyMethod(typeof(MenuPadChecks), nameof(WasCut)));
        if (typeof(CoopSyncFixes).GetMethod("OutsideHostRun", All) != null) Patch(typeof(CoopSyncFixes), "OutsideHostRun", nameof(Outside));
        if (typeof(NetNode).GetProperty("HostContinuesSlot", All) != null) Patch(typeof(NetNode), "get_HostContinuesSlot", nameof(ContinuesSlot));
        LobbyUiNative.TextWidth = WideText;
        (S.Width, S.Height) = (1280, 720);
        Layer(true);
        typeof(Lobby).GetField("<NetRef>k__BackingField", All)!.SetValue(null, Blank<NetNode>());
        typeof(Lobby).GetField("_remoteUsername", All)!.SetValue(null, "Bob");
        var options = typeof(Lobby).GetField("_pairOptions", All)!;
        var session = CoopDifficultyHooks.Session;
        foreach (var tongue in new[] { "en", "ru", "es", "zh" })
        {
            language = tongue;
            bool ru = russian = language == "ru";
            S.Texts.Clear();
            foreach (var (from, to) in Translations(languages, language)) S.Texts[from] = to;
            var finished=Save(0,0,false);
            var between=ru ? "Между забегами" : language=="es" ? "Entre partidas" : "Between runs";
            Check(LobbyUiView.PairSummary(finished,ru)==between && LobbyUiView.PairLevel(finished,ru)==between,
                $"finished save {language} with a level shows {between}");
            cards.Clear();
            foreach (var key in new[] { "ready", "notReady", "playing", "host", "hostYou", "you", "player2", "waiting" }) cards.Add(LobbyText.Get(key));
            string Difficulty(CoopDifficulty level) => !language.StartsWith("es") ? CoopDifficultyRules.Name(level,ru) :
                level switch { CoopDifficulty.Easy => "Fácil", CoopDifficulty.Hard => "Difícil", _ => "Normal" };
            foreach (bool steam in new[] { false, true })
            {
                Lobby._menuTransport = steam ? Lobby.ConnectionTransport.Steam : Lobby.ConnectionTransport.Lan;
                Lobby._steamLobbyId = steam ? 5UL : 0;
                string on = steam ? "Steam" : "LAN";
                void Host() { Lobby._role = NetRole.Host; Lobby.ShowHostStatusMenu(title); }
                void Guest() { Lobby._role = NetRole.Client; Lobby.ShowClientWaitingMenu(title); }
                (pairOn, linked) = (false, false);
                options.SetValue(null, false);
                Lobby._steamFriendLobbies = Friends("Ada", "Ben", "Cid", "Dee", "Eve");
                if (!steam)
                    foreach (var (name, show) in new (string, Action)[]
                    {
                        ("hub", () => Lobby.ShowMultiplayerMenu(title)), ("host page", () => Lobby.ShowHostTransportMenu(title)), ("Steam host page", () => Lobby.ShowSteamHostModeMenu(title)),
                        ("join page", () => Lobby.ShowJoinTransportMenu(title)), ("LAN host page", () => Lobby.ShowConnectionMenu(title, NetRole.Host)), ("LAN join page", () => Lobby.ShowConnectionMenu(title, NetRole.Client))
                    })
                        LookAt($"{language} {name}", show);
                foreach (var level in Enum.GetValues<CoopDifficulty>().Where(CoopDifficultyRules.IsLevel))
                {
                    session.TrySelect(level, 0);
                    string name = Difficulty(level);
                    LookAt($"{language} {on} slots page, host, {name}", Host, name);
                    LookAt($"{language} {on} slots page, guest, {name}", Guest, name);
                }
                options.SetValue(null, true);
                LookAt($"{language} {on} pair page before it is on, host", Host);
                (pairOn, linked) = (true, true);
                foreach (var level in Enum.GetValues<CoopDifficulty>().Where(CoopDifficultyRules.IsLevel))
                    foreach (int mode in new[] { 0, 1 })
                    {
                        session.TrySelect(level, mode); session.TrySetContinue(level, mode);
                        string name = Difficulty(level), modeName = language == "es" ? (mode == 0 ? "Estándar" : "Botín compartido")
                            : TwinCells.Modes.SharedLoot.SharedLootLobby.Name(mode, ru);
                        pairView = new(PairCopy.Ready, "lan:6087e7745a324eb0b313651a6e7b2515", Save((int)level, mode), LocalHash: new string('a', 64));
                        LookAt($"{language} {on} pair page, host, {name}, {modeName}", Host, name, modeName);
                        LookAt($"{language} {on} pair page, guest, {name}, {modeName}", Guest, name, modeName);
                        offerChanged = true;
                        LookAt($"{language} {on} pair page, guest, new options, {name}, {modeName}", Guest, name, modeName);
                        offerChanged = false;
                    }
                var mine = Save((int)CoopDifficultyRules.Next(CoopDifficulty.Normal), 1); var other = Save((int)CoopDifficulty.Normal, 1);
                foreach (var (state, view) in new (string, PairView)[]
                {
                    ("fork", new(PairCopy.Fork, "p", mine, other, new string('1', 64), new string('2', 64), Vote: new string('1', 64), PartnerVote: new string('2', 64), Detail: new string('3', 64), Aside: 12, AsideLatest: mine)),
                    ("save aside", new(PairCopy.Waiting, "p", mine, null, new string('1', 64), Pending: true, Unattested: true, StoryPending: true, Aside: 12, AsideLatest: mine)),
                    ("first save aside", new(PairCopy.Waiting, "p", mine, Pending: true, Unattested: true)),
                    ("partner's save aside", new(PairCopy.Ready, "p", mine, PeerPending: true, Unattested: true)),
                    ("go back", new(PairCopy.Ready, "p", mine, LocalHash: new string('1', 64), Earlier: other)),
                    ("no save", new(PairCopy.Checking, "p")), ("between runs", new(PairCopy.Ready, "p", Save(0, 0, false))),
                    ("mixed ids", new(PairCopy.Error, "p", mine, Detail: "Duplicate or mixed pair identity")), ("no lobby peer", new(PairCopy.Error, "p", mine, Detail: "No verified Steam lobby peer"))
                })
                {
                    pairView = view;
                    LookAt($"{language} {on} pair page, host, {state}", Host);
                    LookAt($"{language} {on} pair page, guest, {state}", Guest);
                }
                pairView = new(PairCopy.Ready, "p", mine);
                // What the page says about the last run. The host has played on alone, or a save or a load has failed.
                var notice = typeof(Lobby).GetField("_storageNotice", All)!;
                foreach (var (state, tell) in new (string, Action)[]
                {
                    ("played on alone", () => typeof(Lobby).GetMethod("TellUnsavedAlone", All)?.Invoke(null, null)),
                    ("save failed", () => Lobby.StorageFailure(new IOException("x"))), ("load failed", () => Lobby.StorageFailure(new IOException("x"), true))
                })
                {
                    notice.SetValue(null, null); tell();
                    var said = (string?)notice.GetValue(null) ?? "?";
                    LookAt($"{language} {on} pair page, host, {state}", Host, said);
                    if (state != "played on alone") LookAt($"{language} {on} pair page, guest, {state}", Guest, said);
                }
                notice.SetValue(null, null);
                partnerPlays = true;
                LookAt($"{language} {on} pair page, host, the partner still plays", Host, LongLevel[language]);
                LookAt($"{language} {on} pair page, guest, the partner still plays", Guest, LongLevel[language]);
                if (steam) continue;
                // The guest came back while the host plays on, then the host comes back as well.
                string Line(bool plays)
                {
                    partnerPlays = plays;
                    ConnectionUI.DismissAndHide(); Frame();
                    Open(Guest); Frame(); System.Threading.Thread.Sleep(150); Frame(); Frame();
                    return Hint();
                }
                var (busy, free) = (Line(true), Line(false));
                string waits = LobbyText.Get("waitHost");
                Check(free == waits && busy != waits && busy.Length > 0, $"D7 {language} guest's hint while the host plays: \"{busy}\", in the lobby: \"{free}\"");
                partnerPlays = false;
                // His game has started again, so his pair progress is off and the slots page is the first that he sees.
                (pairOn, linked) = (false, false);
                options.SetValue(null, false);
                cut.Clear();
                outside = true; busy = Line(false); outside = false;
                Check(busy == LobbyText.Get("hostPlays") && !CutNow().Any(), $"D7 {language} hint of the guest's slots page while the host is in a pair run: \"{busy}\"");
                // He has pair progress on, and the host plays an ordinary slot. A new run takes him in without pair progress, a continued save never does.
                (pairOn, linked) = (true, true);
                options.SetValue(null, true);
                foreach (var (saved, key, word) in new[] { (false, "hostSlot", ru ? "без прогресса пары" : language == "es" ? "sin progreso en pareja" : "without pair progress"), (true, "hostSave", ru ? "один продолжает" : language == "es" ? "sigue su partida en solitario" : "continues his own save alone") })
                {
                    cut.Clear();
                    outside = true; continuesSlot = saved; busy = Line(false); outside = false; continuesSlot = null;
                    Check(busy == LobbyText.Get(key) && busy.Contains(word) && !CutNow().Any(),
                        $"POLISH {language} hint of the guest's pair page while the host plays {(saved ? "on from the save of an ordinary slot" : "a new run on an ordinary slot")}: \"{busy}\"");
                }
                foreach (var (page, pair, show) in new[] { ("host's pair page", true, (Action)Host), ("guest's pair page", true, Guest), ("host's slots page", false, Host), ("guest's slots page", false, Guest) })
                {
                    (pairOn, linked) = (pair, pair);
                    options.SetValue(null, pair);
                    var labels = new List<string>();
                    foreach (bool ready in new[] { false, true })
                    {
                        Lobby._localReady = ready;
                        Open(show, fresh: false); Frame();
                        labels.Add(Buttons().Select(b => b.Text).FirstOrDefault(t => t.StartsWith(ru ? "Готов" : language == "es" ? "Listo" : "Ready")) ?? "");
                    }
                    Lobby._localReady = false;
                    Check(labels[0].Length > 0 && labels[1].Length > 0 && labels[0] != labels[1], $"D7 {language} {page}: the button says \"{labels[0]}\" and then \"{labels[1]}\"");
                }
            }
        }
        // An error notice has no lobby layer. Its text once left the box on the right.
        foreach (var tongue in new[] { "en", "ru" })
        {
            language = tongue;
            russian = tongue == "ru";
            S.Texts.Clear();
            foreach (var (from, to) in Translations(languages, tongue)) S.Texts[from] = to;
            foreach (var (head, body) in new[]
            {
                (russian ? "Ошибка подключения." : "Connection failed.", russian ? "Проверьте подключение и повторите попытку." : "Check the connection and try again."),
                (Lobby.Localize("Co-op level sync failed. Return to the menu and rejoin the host."), ""),
                (russian ? "Не удалось синхронизировать уровень с хостом. Вернитесь в меню и подключитесь снова." : "Could not synchronise the level with the host. Return to the menu and connect again.", russian ? "Хост закрыл лобби." : "The host has closed the lobby.")
            })
            {
                ConnectionUI.DismissAndHide(); Frame();
                Open(() => Lobby.ShowConnectionErrorPopup(title, head, body, () => { }), fresh: false);
                var texts = Shown().OfType<dc.ui.Text>().Select(Box).Where(t => t.Text.Length > 0).ToList();
                var button = Shown().OfType<dc.h2d.Interactive>().Where(i => S.Number(i, "w") < S.Width * 0.9).Select(i => (X: S.Number(i, "x"), Y: S.Number(i, "y"), W: S.Number(i, "w"))).First();
                var words = string.Join(" ", texts.OrderBy(t => t.Y).Select(t => t.Text));
                var wide = texts.Where(t => t.X + t.W > button.X + button.W + 1).Select(t => t.Text).ToList();
                bool apart = texts.All(a => texts.All(b => a == b || !Meet(a, b))) && texts.Where(t => t.Y < button.Y).All(t => t.Y + t.H < button.Y + 3);
                Check(wide.Count == 0 && apart && words.StartsWith((head + " " + body).Trim()), $"D7 {tongue} error notice \"{head}\": {texts.Count} texts in the box" + (wide.Count == 0 ? "" : ", too wide: " + string.Join(" / ", wide)));
            }
        }
        Console.WriteLine($"LobbyTexts checks={checks} failed={failures}");
        return failures;
    }
}
