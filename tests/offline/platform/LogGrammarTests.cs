// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// M1 B3b (decision D-M1-31): the log-grammar reference docs/log-grammar.tsv against the code, statically, in both
// directions (gate G10 checks the same reference against the lines its scenarios print).
//   * Forward: every format string of the scanned files (src/Platform, src/Platform/Dccm, src/Diagnostics,
//     src/Startup/StartupGate.cs and, from M1 B3c, src/Startup/EnvironmentPins.cs) must match a row whose sources name its
//     file. A format string is the outermost string
//     expression (concatenations, conditionals, interpolations) around a string literal, outside throw statements and
//     expressions, exception constructions and attributes, that has a literal piece with a space or a "<letter>=". Each
//     variant (conditionals with the same condition text choose the same branch) is matched with its literal pieces in
//     order and its holes as "anything" against the row's template, channel prefix included (optional parts expanded,
//     placeholders kept as "{name}"). Serilog properties "{Name}" / "{Name:l}" inside a literal are holes, except in a
//     Serilog message template (M1 B3 fixes round 1): the first argument of an Information / Warning / Error / Debug / Fatal
//     / Verbose call is always a format string and keeps its properties as text, render specifier included, so "{Line}"
//     no longer matches a row written for "{Line:l}" (Serilog quotes a string property without ":l", which would break an
//     anchored harness match). A template that is only properties (the "{Line:l}" through which every [TwinCells.Modules]
//     and [TwinCells.HookHub] line passes) is a row of channel serilog. A string that is no log text is an "ignore" row of
//     its file whose template is the expression's source text (whitespace runs as one space).
//   * Reverse: every fixed character of every row (each optional part present and absent) is made by a string literal of
//     the row's source files (literals inside throws included: msg rows name exception texts), found in order around the
//     placeholders; a row without a fixed character (a serilog row) must be one Serilog template of its sources exactly;
//     every ignore row names an expression that exists.
//   * The reference parses, its ids are unique and each appears in docs/log-grammar.md, the channel prefixes equal the
//     code's LogPrefix constants, every source file of a row exists and is scanned.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using TwinCells.Build;
using TwinCells.Platform;

namespace TwinCells.Tests.Offline
{
    public static class LogGrammarTests
    {
        private static readonly string[] ScanDirs = { "src/Platform", "src/Platform/Dccm", "src/Diagnostics" };
        // M1 B3c: plus EnvironmentPins.cs, whose problem texts are printed inside verify.failed's {Problems}
        private static readonly string[] ScanFiles = { "src/Startup/EnvironmentPins.cs", "src/Startup/StartupGate.cs", "src/Restart/RestartLog.cs", "src/Network/ReceiveLog.cs" };
        private static readonly Regex SerilogHole = new Regex("\\{[A-Za-z][A-Za-z0-9_]*(:[^{}]*)?\\}", RegexOptions.CultureInvariant);
        private static readonly Regex Texty = new Regex(" |[A-Za-z]=", RegexOptions.CultureInvariant);
        // M1 B3 fixes round 1: the Serilog level methods whose first argument is the message template
        private static readonly string[] SerilogMethods = { "Information", "Warning", "Error", "Debug", "Fatal", "Verbose" };

        private sealed class Root
        {
            public string File = string.Empty;
            public string Text = string.Empty;      // normalised source text
            public bool Format;                     // forward-checked (not in a throw, texty; or a Serilog template)
            public bool Serilog;                    // a Serilog message template (properties kept as text)
            public List<string> Variants = new List<string>();
            public int Line;
        }

        private static string Repo(TestContext ctx) => ctx.Need("RepoRoot");

        private static List<GrammarRow> Rows(TestContext ctx)
        {
            var rows = LogGrammar.Parse(File.ReadAllLines(Path.Combine(Repo(ctx), "docs", "log-grammar.tsv")), out var errors);
            TestContext.True(errors.Count == 0, "docs/log-grammar.tsv: " + string.Join("; ", errors.Take(5)));
            return rows;
        }

        private static List<string> Scanned(TestContext ctx)
        {
            var root = Repo(ctx);
            var files = new List<string>();
            foreach (var d in ScanDirs)
                files.AddRange(Directory.GetFiles(Path.Combine(root, d.Replace('/', Path.DirectorySeparatorChar)), "*.cs", SearchOption.TopDirectoryOnly)
                    .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')));
            files.AddRange(ScanFiles);
            files.Sort(StringComparer.Ordinal);
            return files;
        }

        // ------------------------------------------------------------ extraction
        private static List<Root> Extract(string repo, string rel)
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(repo, rel)));
            var seen = new HashSet<TextSpan>();
            var roots = new List<Root>();
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                if (!(node is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression)) && !(node is InterpolatedStringExpressionSyntax))
                    continue;
                if (node.Parent is InterpolatedStringContentSyntax || node.Ancestors().Any(a => a is InterpolationSyntax))
                    continue;
                ExpressionSyntax top = (ExpressionSyntax)node;
                while (true)
                {
                    var p = top.Parent;
                    if (p is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.AddExpression)) { top = b; continue; }
                    if (p is ParenthesizedExpressionSyntax pe) { top = pe; continue; }
                    if (p is ConditionalExpressionSyntax ce && (ce.WhenTrue == top || ce.WhenFalse == top)) { top = ce; continue; }
                    break;
                }

                if (!seen.Add(top.Span))
                    continue;
                bool inThrow = top.AncestorsAndSelf().Any(a => a is ThrowStatementSyntax || a is ThrowExpressionSyntax || a is AttributeArgumentSyntax ||
                                                                (a is ObjectCreationExpressionSyntax oc && oc.Type.ToString().EndsWith("Exception", StringComparison.Ordinal)));
                var conditions = top.DescendantNodesAndSelf().OfType<ConditionalExpressionSyntax>().Where(c => InConcat(c, top)).Select(c => c.Condition.ToString()).Distinct().ToList();
                var r = new Root { File = rel, Text = Regex.Replace(top.ToString(), "\\s+", " "), Line = top.GetLocation().GetLineSpan().StartLinePosition.Line + 1, Serilog = IsSerilogTemplate(top) };
                for (int mask = 0; mask < (1 << conditions.Count); mask++)
                {
                    var choice = new Dictionary<string, bool>(StringComparer.Ordinal);
                    for (int i = 0; i < conditions.Count; i++)
                        choice[conditions[i]] = (mask & (1 << i)) != 0;
                    var sb = new StringBuilder();
                    Flatten(top, choice, sb, r.Serilog);
                    var v = Collapse(sb.ToString());
                    if (!r.Variants.Contains(v))
                        r.Variants.Add(v);
                }

                r.Format = r.Serilog || (!inThrow && r.Variants.Any(v => v.Split(LogGrammar.Hole).Any(piece => Texty.IsMatch(piece))));
                roots.Add(r);
            }

            return roots;
        }

        // M1 B3 fixes round 1: the root is the first argument of a Serilog level call (log.Information(...),
        // logger?.Warning(...)), i.e. its message template
        private static bool IsSerilogTemplate(ExpressionSyntax top)
        {
            if (!(top.Parent is ArgumentSyntax arg) || !(arg.Parent is ArgumentListSyntax list) || list.Arguments.IndexOf(arg) != 0 || !(list.Parent is InvocationExpressionSyntax call))
                return false;
            string? name = call.Expression switch
            {
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                _ => null,
            };
            return name != null && Array.IndexOf(SerilogMethods, name) >= 0;
        }

        // a conditional that sits in the concatenation of the root (not inside a call argument)
        private static bool InConcat(ConditionalExpressionSyntax c, ExpressionSyntax top)
        {
            SyntaxNode? n = c;
            while (n != null && n != top)
            {
                var p = n.Parent;
                if (!(p is BinaryExpressionSyntax || p is ParenthesizedExpressionSyntax || p is ConditionalExpressionSyntax))
                    return false;
                if (p is ConditionalExpressionSyntax pc && pc.Condition == n)
                    return false;
                n = p;
            }

            return n == top;
        }

        private static void Flatten(ExpressionSyntax e, Dictionary<string, bool> choice, StringBuilder sb, bool serilog)
        {
            switch (e)
            {
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AddExpression):
                    Flatten(b.Left, choice, sb, serilog);
                    Flatten(b.Right, choice, sb, serilog);
                    return;
                case ParenthesizedExpressionSyntax p:
                    Flatten(p.Expression, choice, sb, serilog);
                    return;
                case ConditionalExpressionSyntax c when choice.TryGetValue(c.Condition.ToString(), out var take):
                    Flatten(take ? c.WhenTrue : c.WhenFalse, choice, sb, serilog);
                    return;
                case LiteralExpressionSyntax l when l.IsKind(SyntaxKind.StringLiteralExpression):
                    // a Serilog template keeps its properties ("{Line:l}") as text; elsewhere they are holes
                    sb.Append(serilog ? l.Token.ValueText : SerilogHole.Replace(l.Token.ValueText, LogGrammar.Hole.ToString()));
                    return;
                case LiteralExpressionSyntax l when l.IsKind(SyntaxKind.NullLiteralExpression):
                    return;
                case MemberAccessExpressionSyntax m when m.ToString() == "string.Empty":
                    return;
                case InterpolatedStringExpressionSyntax s:
                    foreach (var part in s.Contents)
                    {
                        if (part is InterpolatedStringTextSyntax t)
                            sb.Append(t.TextToken.ValueText);
                        else
                            sb.Append(LogGrammar.Hole);
                    }

                    return;
                default:
                    sb.Append(LogGrammar.Hole);
                    return;
            }
        }

        private static string Collapse(string shape) => Regex.Replace(shape, LogGrammar.Hole + "+", LogGrammar.Hole.ToString());

        private static string Prefix(GrammarRow r) => r.Channel switch
        {
            "modules" or "hookhub" or "startup" or "guard" or "verify" or "restart" or "diag" or "receive" => LogGrammar.ChannelText(r.Channel),
            _ => string.Empty,
        };

        // ------------------------------------------------------------ tests
        public static void TestTheReferenceIsWellFormed(TestContext ctx)
        {
            var rows = Rows(ctx);
            TestContext.True(rows.Count > 60, "rows: " + rows.Count);
            var scanned = new HashSet<string>(Scanned(ctx), StringComparer.Ordinal);
            foreach (var r in rows)
            {
                foreach (var s in r.Sources)
                {
                    TestContext.True(File.Exists(Path.Combine(Repo(ctx), s)), r.Id + ": source " + s + " exists");
                    TestContext.True(scanned.Contains(s), r.Id + ": source " + s + " is a scanned file");
                }

                TestContext.True(r.Id.StartsWith((r.Channel.StartsWith("file:", StringComparison.Ordinal) ? "file" : r.Channel) + ".", StringComparison.Ordinal), r.Id + ": the id starts with its channel");
            }

            // the prefixes of the code
            TestContext.Equal(LogGrammar.ChannelText("modules"), SwitchTable.LogPrefix, "SwitchTable.LogPrefix");
            TestContext.Equal(LogGrammar.ChannelText("modules"), ModuleHost.LogPrefix, "ModuleHost.LogPrefix");
            TestContext.Equal(LogGrammar.ChannelText("hookhub"), HookHub.LogPrefix, "HookHub.LogPrefix");
            TestContext.True(rows.Any(r => r.Channel == "file:" + ModuleHost.CountersFile) && rows.Any(r => r.Channel == "file:" + ModuleHost.InstallListFile), "the two file channels are ModuleHost's file names");
            // docs/log-grammar.md lists the same ids
            var md = File.ReadAllText(Path.Combine(Repo(ctx), "docs", "log-grammar.md"));
            var mdIds = new HashSet<string>(Regex.Matches(md, "`((?:modules|hookhub|startup|guard|verify|restart|diag|receive|gate|msg|file|ignore|serilog)\\.[a-z0-9.-]+)`").Select(m => m.Groups[1].Value), StringComparer.Ordinal);
            TestContext.SameItems(rows.Select(r => r.Id), mdIds, "ids of docs/log-grammar.tsv and docs/log-grammar.md");
            // the placeholder classes compile for every row
            var classes = LogGrammar.DefaultClasses(SwitchTable.Rows.Select(r => r.Part));
            foreach (var r in rows.Where(r => r.Channel != "ignore"))
                LogGrammar.LineRegex(r, classes);
        }

        public static void TestEveryFormatStringMatchesTheReference(TestContext ctx)
        {
            var rows = Rows(ctx);
            var repo = Repo(ctx);
            var bad = new List<string>();
            int format = 0, ignored = 0;
            var usedIgnore = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in Scanned(ctx))
            {
                var mine = rows.Where(r => r.Sources.Contains(file)).ToList();
                var expansions = mine.Where(r => r.Channel != "ignore").SelectMany(r => LogGrammar.Expansions(r.Template).Select(x => Prefix(r) + x.Text)).ToList();
                foreach (var root in Extract(repo, file).Where(r => r.Format))
                {
                    format++;
                    var ign = mine.FirstOrDefault(r => r.Channel == "ignore" && r.Template == root.Text);
                    if (ign != null)
                    {
                        ignored++;
                        usedIgnore.Add(ign.Id);
                        continue;
                    }

                    foreach (var v in root.Variants)
                    {
                        var rx = LogGrammar.ShapeRegex(v);
                        if (!expansions.Any(x => rx.IsMatch(x)))
                            bad.Add(file + ":" + root.Line + " '" + LogGrammar.ShapeText(v) + "' matches no row of the file (expression: " + root.Text + ")");
                    }
                }
            }

            ctx.Note("format strings=" + format + " ignored=" + ignored);
            TestContext.True(bad.Count == 0, bad.Count + " format string(s) not in docs/log-grammar.tsv: " + string.Join(" || ", bad.Take(8)));
            foreach (var r in rows.Where(r => r.Channel == "ignore"))
                TestContext.True(usedIgnore.Contains(r.Id), r.Id + ": an ignore row names no format string of its file (stale)");
        }

        public static void TestEveryRowIsMadeByTheCode(TestContext ctx)
        {
            var rows = Rows(ctx);
            var repo = Repo(ctx);
            var cache = new Dictionary<string, List<Root>>(StringComparer.Ordinal);
            List<Root> RootsOf(string f) => cache.TryGetValue(f, out var l) ? l : cache[f] = Extract(repo, f);
            var bad = new List<string>();
            foreach (var r in rows.Where(r => r.Channel != "ignore"))
            {
                var variants = r.Sources.SelectMany(RootsOf).SelectMany(x => x.Variants).Distinct().ToList();
                var shapes = variants.Select(LogGrammar.ShapeRegex).ToList();
                string prefix = Prefix(r);
                foreach (var (text, fixedFlags) in LogGrammar.Expansions(r.Template))
                {
                    var e = prefix + text;
                    // M1 B3 fixes round 1: a row without fixed text (a Serilog template of properties only) is one
                    // Serilog template of its sources, exactly
                    if (!fixedFlags.Any(f => f))
                    {
                        if (!r.Sources.SelectMany(RootsOf).Any(x => x.Serilog && x.Variants.Contains(e)))
                            bad.Add(r.Id + " '" + text + "': no Serilog template of " + string.Join(",", r.Sources) + " is exactly this text");
                        continue;
                    }
                    var covered = new bool[e.Length];
                    foreach (var rx in shapes)
                    {
                        int start = 0;
                        while (start <= e.Length)
                        {
                            var m = rx.Match(e, start);
                            if (!m.Success)
                                break;
                            for (int g = 1; g < m.Groups.Count; g++)
                                for (int k = 0; k < m.Groups[g].Length; k++)
                                    covered[m.Groups[g].Index + k] = true;
                            start = m.Index + 1;
                        }
                    }

                    var missing = new StringBuilder();
                    for (int k = 0; k < text.Length; k++)
                        if (fixedFlags[k] && !covered[prefix.Length + k])
                            missing.Append(text[k]);
                    if (missing.Length > 0)
                        bad.Add(r.Id + " '" + text + "': no literal of " + string.Join(",", r.Sources) + " makes '" + missing + "'");
                }
            }

            TestContext.True(bad.Count == 0, bad.Count + " row(s) whose fixed text the code does not make: " + string.Join(" || ", bad.Take(8)));
        }
    }
}
