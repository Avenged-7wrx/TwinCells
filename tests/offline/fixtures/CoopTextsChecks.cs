// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
// Every message has a Russian text. The literals come from the sources, the translation from the built DLL and from the
// packaged ru.po (the released res.pak holds the same entries, so an entry added to ru.po alone does not count as new).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HarmonyLib;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

public static class CoopTextsChecks
{
    const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly Dictionary<string, string> po = new();
    static readonly HashSet<string> used = new();
    static int checks, failures;

    // Lines of the plain panel that the lobby layer covers with its own Russian text, and lines that no player reads.
    // The five menu pages must keep their exact message: LobbyUiPages compares it to know the page.
    static readonly Dictionary<string, string> Known = new()
    {
        ["Boss Rush"] = "the game's own name of the mode",
        ["Quitter le jeu"] = "a message of the game itself, looked up to find its button",
        ["Connecting to Steam lobby..."] = "head label of the plain panel",
        ["Back to join options"] = "page message, the layer shows its own hint",
        ["Disconnect and return to join options"] = "page message, the layer shows its own hint",
        // titles and lines of the five pages (LobbyUiPages.Expect)
        ["Co-op multiplayer"] = "page",
        ["Host a session or join a friend over LAN or Steam."] = "page",
        ["Host options"] = "page",
        ["LAN uses IP/port. Steam uses friends or a lobby code."] = "page",
        ["Steam lobby visibility"] = "page",
        ["Friends-only stays private. Public creates a shareable lobby code."] = "page",
        ["Join a session"] = "page",
        ["Friends hosting right now appear below."] = "page",
        ["No friends currently hosting \u2014 list refreshes automatically."] = "page",
        ["LAN host setup"] = "page",
        ["Share your IP and port with players on the same network."] = "page",
        ["LAN join setup"] = "page",
        ["Enter the host IP and port, then Join."] = "page"
    };

    // What may stand in a message besides the text of the call: every one of these gives a text in the game's language, from
    // its own table or from calls that this check reads.
    static readonly HashSet<string> Speaks = new()
    {
        "Localize", "FormatLocalized", "PairText", "SaveText", "LobbyText.Get", "LobbyText.Format", "LobbyText.DifficultyText", "CoopDifficultyRules.Text",
        "SharedLootLobby.SceneNotice", "SharedLootLobby.AloneNotice", "SharedLootLobby.OffNotice", "SharedLootLobby.EmptyChestNotice", "SaveRefusal", "PartnerLeftAtStart", "HostPairWaitingText",
        "GameLanguage.Pick", "RunIsOver", "RestartNeedsPartner", "LevelSyncFailed"
    };
    // Messages that arrive through a parameter or a field, with the place that makes the text.
    static readonly Dictionary<string, string> Carried = new()
    {
        ["MultiplayerUI.cs:net?.HiddenDisconnect"] = "NotifyRemoteDisconnected defers the formatted disconnect notice while the HUD is hidden",
        ["MultiplayerUI.cs:@string"] = "DebugUI, not called by the mod",
        ["CoopReviveCostPatch.cs:text"] = "PushMessageNative, from CoopReviveCostRules' own en and ru table",
        ["RestartWorld.cs:why"] = "LeaveRun, every caller passes a PairText",
        ["LobbySession.LinkLoss.cs:text"] = "TellLobby, every caller passes a PairText or FormatLocalized",
        ["SharedLootRun.Departure.cs:message"] = "Tell, the notices of SharedLootLobby (SharedLootLobbyTests)",
        ["RunLaunchFlow.Compat.cs:notice.Body"] = "RefusalNotice, made from PeerCompat and SameVersion texts",
        ["RunLaunchFlow.Compat.cs:notice.Detail"] = "RefusalNotice, version numbers"
    };

    static void Check(bool ok, string detail)
    {
        checks++;
        if (!ok) failures++;
        if (!ok || !detail.StartsWith("text ")) Console.WriteLine((ok ? "PASS " : "FAIL ") + detail);
    }
    static bool Cyrillic(string text) => text.Any(c => c is >= '\u0400' and <= '\u04FF');
    static bool Readable(string text) => text.Any(char.IsLetter);
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool Packaged(string __0, ref string __result) { __result = po.GetValueOrDefault(__0, __0); return false; }

    static void ReadPo(string path)
    {
        static string Join(string quoted) => Regex.Unescape(string.Concat(Regex.Matches(quoted, "\"((?:[^\"\\\\]|\\\\.)*)\"").Select(m => m.Groups[1].Value)));
        const string strings = "((?:\"(?:[^\"\\\\]|\\\\.)*\"\\s*)+)";
        foreach (Match m in Regex.Matches(File.ReadAllText(path), "(?m)^msgid " + strings + "msgstr " + strings))
            if (Join(m.Groups[2].Value) is { Length: > 0 } text) po[Join(m.Groups[1].Value)] = text;
    }

    // Literals of an expression that are not inside another call: that call answers for its own arguments.
    static IEnumerable<string> Literals(SyntaxNode node)
    {
        foreach (var child in node.DescendantNodesAndSelf(n => n is not InvocationExpressionSyntax))
        {
            if (child is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } literal) yield return literal.Token.ValueText;
            if (child is InterpolatedStringTextSyntax part) yield return part.TextToken.ValueText;
        }
    }
    static string Called(InvocationExpressionSyntax call) => call.Expression switch
    {
        IdentifierNameSyntax name => name.Identifier.Text,
        MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.Text,
        _ => ""
    };

    // Where the text of a message comes from: the message itself, or behind a local variable. Bad: a part that nobody
    // translates.
    static void Follow(string file, ExpressionSyntax from, List<string> literals, List<string> bad, int depth = 0)
    {
        void On(ExpressionSyntax next) => Follow(file, next, literals, bad, depth + 1);
        switch (from)
        {
            case ParenthesizedExpressionSyntax x: On(x.Expression); return;
            case PostfixUnaryExpressionSyntax x: On(x.Operand); return;                // text!
            case CastExpressionSyntax x: On(x.Expression); return;
            case AssignmentExpressionSyntax x: On(x.Right); return;                    // notice = text
            case ConditionalExpressionSyntax x: On(x.WhenTrue); On(x.WhenFalse); return;
            case BinaryExpressionSyntax x: On(x.Left); On(x.Right); return;            // a + b, a ?? b
            case LiteralExpressionSyntax x: if (x.IsKind(SyntaxKind.StringLiteralExpression)) literals.Add(x.Token.ValueText); return;
            case InterpolatedStringExpressionSyntax x:
                foreach (var part in x.Contents)
                    if (part is InterpolatedStringTextSyntax words) literals.Add(words.TextToken.ValueText);
                return;
            case InvocationExpressionSyntax x:
                var name = x.Expression.ToString();
                if (Speaks.Any(s => name == s || name.EndsWith("." + s, StringComparison.Ordinal))) return;
                // string.Format(culture, Localize(...), count): the values are numbers or names
                if (name == "string.Format" && x.ArgumentList.Arguments.FirstOrDefault(a => a.Expression is InvocationExpressionSyntax or LiteralExpressionSyntax or ConditionalExpressionSyntax) is { } format)
                {
                    On(format.Expression);
                    return;
                }
                break;
            case IdentifierNameSyntax x when depth < 6:
                var member = x.Ancestors().OfType<MemberDeclarationSyntax>().First();
                string id = x.Identifier.ValueText;
                var set = member.DescendantNodes().Select(n => n switch
                {
                    VariableDeclaratorSyntax v when v.Identifier.ValueText == id => v.Initializer?.Value,
                    AssignmentExpressionSyntax a when a.Left is IdentifierNameSyntax to && to.Identifier.ValueText == id => a.Right,
                    IsPatternExpressionSyntax p when p.Pattern.DescendantNodesAndSelf().OfType<SingleVariableDesignationSyntax>().Any(d => d.Identifier.ValueText == id) => p.Expression,
                    _ => null
                }).OfType<ExpressionSyntax>().ToArray();
                if (set.Length == 0) break;
                foreach (var value in set) On(value);
                return;
        }
        if (!Carried.ContainsKey(file + ":" + from)) bad.Add(from.ToString());
        else used.Add(file + ":" + from);
    }

    static string? Shipped(string owner, string text)
    {
        var type = owner switch
        {
            "FakeDeathManager" or "FakeDeath" => typeof(DeadCellsMultiplayerMod.LobbySession).Assembly.GetTypes().Single(t => t.Name == owner),
            "LevelExitSync" => typeof(DeadCellsMultiplayerMod.LobbySession).Assembly.GetTypes().Single(t => t.Name == owner),
            _ => typeof(DeadCellsMultiplayerMod.LobbySession)
        };
        return (type.GetMethod("Localize", All, null, new[] { typeof(string) }, null) ??
            typeof(DeadCellsMultiplayerMod.LobbySession).GetMethod("Localize", All)!).Invoke(null, new object[] { text }) as string;
    }

    public static int Run(string root, string poFile)
    {
        var hooks = new Harmony("TwinCells.Offline.CoopTexts");
        ReadPo(poFile);
        Check(po.Count >= 131, $"packaged Russian entries: {po.Count}");
        hooks.Patch(typeof(TwinCells.UI.GameLanguage).GetMethod("IsRussian"), new HarmonyMethod(typeof(CoopTextsChecks), nameof(Yes)));
        typeof(ModCore.Module<ModCore.Modules.GetText>).GetField("instance", All)!.SetValue(null, RuntimeHelpers.GetUninitializedObject(typeof(ModCore.Modules.GetText)));
        hooks.Patch(typeof(ModCore.Modules.GetText).GetMethod("GetString", All, null, new[] { typeof(string) }, null), new HarmonyMethod(typeof(CoopTextsChecks), nameof(Packaged)));

        int texts = 0, calls = 0;
        foreach (var file in new[] { "legacy", "src", "parts" }.SelectMany(d => Directory.GetFiles(Path.Combine(root, d), "*.cs", SearchOption.AllDirectories)))
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), new CSharpParseOptions(LanguageVersion.Preview));
            foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var name = Called(call);
                if (name is not ("Localize" or "FormatLocalized" or "GetString" or "PushSystemMessage" or "PairText" or "SaveText" or "Pick") || call.ArgumentList.Arguments.Count == 0) continue;
                calls++;
                string where = Path.GetFileName(file) + ":" + (call.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
                if (name == "PairText")
                {
                    if (call.ArgumentList.Arguments.Count is not (2 or 3)) continue;
                    var english = string.Concat(Literals(call.ArgumentList.Arguments[0]));
                    var russian = string.Concat(Literals(call.ArgumentList.Arguments[1]));
                    if (call.ArgumentList.Arguments.Count == 3 && Readable(english))
                    {
                        var spanish = string.Concat(Literals(call.ArgumentList.Arguments[2]));
                        Check(spanish.Length > 0 && !Cyrillic(spanish) && spanish != english, $"Spanish pair {where}: \"{english}\"");
                    }
                    if (Readable(english)) Check(Cyrillic(russian) && !Cyrillic(english), $"text pair {where}: \"{english}\"");
                    continue;
                }
                if (name is "SaveText" or "Pick")
                {
                    if (call.ArgumentList.Arguments.Count != 4) continue;
                    var four = call.ArgumentList.Arguments.Select(a => string.Concat(Literals(a.Expression))).ToArray();
                    if (name == "Pick") (four[2], four[3]) = (four[3], four[2]); // GameLanguage.Pick has Spanish before Chinese
                    if (four[0].Length == 0) continue;
                    static bool Chinese(string text) => text.Any(c => c is >= '\u4E00' and <= '\u9FFF');
                    Check(!Cyrillic(four[0]) && !Chinese(four[0]) && Cyrillic(four[1]) && Chinese(four[2]) && !Cyrillic(four[3]) && !Chinese(four[3]) &&
                        four[3].Length > 0 && four[3] != four[0], $"text in four languages {where}: \"{four[0]}\"");
                    continue;
                }
                if (name == "PushSystemMessage")
                {
                    var spoken = new List<string>();
                    var bad = new List<string>();
                    Follow(Path.GetFileName(file), call.ArgumentList.Arguments[0].Expression, spoken, bad);
                    spoken.RemoveAll(x => !Readable(x));
                    // Both languages side by side (a choice by IsRussian) or none.
                    Check(bad.Count == 0 && (spoken.Count == 0 || spoken.Any(Cyrillic) && spoken.Any(x => !Cyrillic(x))),
                        $"text message {where}: \"{string.Join(" / ", spoken)}\"{(bad.Count > 0 ? " unknown: " + string.Join(", ", bad) : "")}");
                    continue;
                }
                var literals = Literals(call.ArgumentList.Arguments[0].Expression).Where(Readable).ToArray();
                var owner = call.Ancestors().OfType<TypeDeclarationSyntax>().First().Identifier.Text;
                foreach (var text in literals)
                {
                    texts++;
                    if (po.ContainsKey(text)) continue;
                    if (Known.ContainsKey(text)) { used.Add(text); continue; }
                    // GetString goes to the game's table alone.
                    var shown = name == "GetString" ? text : Shipped(owner, text) ?? "";
                    Check(Cyrillic(shown), $"text {where}: \"{text}\" -> \"{shown}\"");
                }
            }
        }
        Check(calls > 200 && texts > 150, $"scanned calls={calls} texts={texts}");
        Check(used.SetEquals(Known.Keys.Concat(Carried.Keys)), $"every exception is still needed: {string.Join(" / ", Known.Keys.Concat(Carried.Keys).Except(used))}");

        // C52. The reasons beside the locked Continue button.
        var reasons = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "legacy/UI/ConnectionUI/CoopIdentity.cs"))).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.Text != "CanClientAcceptContinueLaunchLocked")      // for the log only
            .SelectMany(m => m.DescendantNodes()).OfType<AssignmentExpressionSyntax>().Where(a => a.Left.ToString() == "reason")
            .SelectMany(a => Literals(a.Right)).Where(x => Readable(x) && x != "OK").Distinct().ToArray();
        var say = typeof(DeadCellsMultiplayerMod.LobbySession).GetMethod("ContinueReasonText", All);
        Check(reasons.Length == 4, $"Continue reasons: {string.Join(" / ", reasons)}");
        foreach (var reason in reasons)
        {
            // As the host lobby does: the reason's own text, then the table.
            var shown = Shipped("LobbySession", say?.Invoke(null, new object[] { reason }) as string ?? reason) ?? "";
            Check(Cyrillic(shown), $"Continue reason \"{reason}\" -> \"{shown}\"");
        }
        // Placeholders survive the translation.
        if (typeof(DeadCellsMultiplayerMod.LobbySession).Assembly.GetType("TwinCells.UI.CoopText") is { } table)
            foreach (var (english, russian) in (Dictionary<string, string>)table.GetField("Russian", All)!.GetValue(null)!)
            {
                static string Holes(string s) => string.Concat(Regex.Matches(s, @"\{\d\}").Select(m => m.Value).Order());
                Check(Holes(english) == Holes(russian), $"text placeholders of \"{english}\"");
                Check(!po.ContainsKey(english), $"text \"{english}\" is not in the packaged table as well");
            }
        Console.WriteLine($"CoopTexts checks={checks} failed={failures}");
        return failures;
    }
}
