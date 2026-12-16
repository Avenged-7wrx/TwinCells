// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The log-grammar reference reader (decision D-M1-31; M1 batch B3b): docs/log-grammar.tsv is the one machine-readable list
// of every line the mod's src/ code prints for the harness (docs/log-grammar.md describes it). Used by two checks:
//   * tests/offline/platform/LogGrammarTests.cs (static, both directions: every format string in the scanned src/ files
//     matches a row of its file, and every row's fixed text is made by string literals of its source files);
//   * gate G10 (build/gates/G10, behaviour): every line its scenarios print matches a row of its channel, and every row
//     marked g10 is printed by some scenario.
// Row format (one TAB between columns; '#' lines are comments):
//   id  channel  coverage  sources  template  note
//   channel   modules ("[TwinCells.Modules] "), hookhub ("[TwinCells.HookHub] "), startup / guard / verify (the M0
//             "[TwinCells.Startup] ", "[TwinCells.Guard] ", "[TwinCells.Verify] " lines), file:<name> (a row of a file the mod
//             writes in coremod/logs), gate (a FaultGate line written through a part's own sink, prefix chosen by the part),
//             msg (text that is printed only inside a {msg} of another line), ignore (a string of a scanned file that is no
//             log text; its template is the exact code shape, holes written {}), serilog (M1 B3 fixes round 1: a Serilog
//             message template made only of properties, such as the "{Line:l}" every [TwinCells.Modules] line passes through;
//             no line is matched against it)
//   coverage  g10 (G10 must print it), offline (made by the offline tests only), static (no run makes it; the static check
//             alone covers it)
//   sources   the repository files whose code builds the line, ';'-separated
//   template  the line after the channel prefix: {name} is a placeholder, [ ... ] an optional part, \t a TAB; \{ \} \[ \]
//             \\ are literal characters. M1 B3 fixes round 1: a placeholder of a Serilog template carries its render
//             specifier as in the code ({Product:l}: rendered without quotes); its class is that of the name before ':'
// Placeholder classes (DefaultClasses): Part and Part2 = one of the 30 Alpha2 part names; n, n2, k, ms, slot, exp, hits, NN
// = digits; VAR, TC_X, NAME = an environment variable name; verdict = ok|MISMATCH; counts = key=+n pairs; anything else =
// one or more characters.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TwinCells.Build
{
    public sealed class GrammarRow
    {
        public string Id = string.Empty;
        public string Channel = string.Empty;
        public string Coverage = string.Empty;
        public string[] Sources = Array.Empty<string>();
        public string Template = string.Empty;
        public string Note = string.Empty;
        public int Line;
    }

    /// <summary>One piece of a parsed template.</summary>
    public sealed class GrammarPiece
    {
        public string? Text;            // fixed text
        public string? Placeholder;     // placeholder name
        public List<GrammarPiece>? Optional;   // an optional group
    }

    public static class LogGrammar
    {
        public static readonly string[] Channels = { "modules", "hookhub", "startup", "guard", "verify", "restart", "diag", "receive", "gate", "msg", "ignore", "serilog" };

        public static readonly string[] Coverages = { "g10", "offline", "static" };

        /// <summary>The prefix of a channel's lines ("file:x" stays as it is; gate, msg and ignore have none).</summary>
        public static string ChannelText(string channel) => channel switch
        {
            "modules" => "[TwinCells.Modules] ",
            "hookhub" => "[TwinCells.HookHub] ",
            "startup" => "[TwinCells.Startup] ",
            "guard" => "[TwinCells.Guard] ",
            "verify" => "[TwinCells.Verify] ",
            "diag" => "[CoopDiag] ",
            "receive" => "[NetMod][Receive] ",
            "restart" => "[NetMod][Restart] ",
            _ => channel,
        };

        public static List<GrammarRow> Parse(IEnumerable<string> lines, out List<string> errors)
        {
            errors = new List<string>();
            var rows = new List<GrammarRow>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            int n = 0;
            foreach (var raw in lines)
            {
                n++;
                var l = raw.TrimEnd('\r');
                if (l.Length == 0 || l.StartsWith("#", StringComparison.Ordinal))
                    continue;
                var c = l.Split('\t');
                if (c.Length != 6)
                {
                    errors.Add("line " + n + ": 6 columns (id, channel, coverage, sources, template, note) expected, got " + c.Length);
                    continue;
                }

                var row = new GrammarRow { Id = c[0], Channel = c[1], Coverage = c[2], Sources = c[3].Split(';').Where(s => s.Length > 0).ToArray(), Template = c[4], Note = c[5], Line = n };
                if (!Regex.IsMatch(row.Id, "^[a-z0-9]+(\\.[a-z0-9-]+)+$"))
                    errors.Add("line " + n + ": id '" + row.Id + "' is not <channel>.<name>");
                if (!ids.Add(row.Id))
                    errors.Add("line " + n + ": duplicate id " + row.Id);
                if (Array.IndexOf(Channels, row.Channel) < 0 && !row.Channel.StartsWith("file:", StringComparison.Ordinal))
                    errors.Add("line " + n + ": unknown channel " + row.Channel);
                if (Array.IndexOf(Coverages, row.Coverage) < 0)
                    errors.Add("line " + n + ": unknown coverage " + row.Coverage);
                if (row.Sources.Length == 0)
                    errors.Add("line " + n + ": no source file");
                if (row.Template.Length == 0)
                    errors.Add("line " + n + ": empty template");
                if (row.Channel != "ignore")
                {
                    try
                    {
                        Pieces(row.Template);
                    }
                    catch (FormatException e)
                    {
                        errors.Add("line " + n + ": " + e.Message);
                    }
                }

                rows.Add(row);
            }

            return rows;
        }

        /// <summary>Parses a template into pieces (fixed text, placeholders, one level of optional groups).</summary>
        public static List<GrammarPiece> Pieces(string template)
        {
            int i = 0;
            var list = ParseSeq(template, ref i, false);
            if (i != template.Length)
                throw new FormatException("template '" + template + "': unexpected ']' at " + i);
            return list;
        }

        private static List<GrammarPiece> ParseSeq(string t, ref int i, bool inGroup)
        {
            var list = new List<GrammarPiece>();
            var sb = new StringBuilder();
            void Flush()
            {
                if (sb.Length > 0)
                {
                    list.Add(new GrammarPiece { Text = sb.ToString() });
                    sb.Clear();
                }
            }

            while (i < t.Length)
            {
                char ch = t[i];
                if (ch == '\\' && i + 1 < t.Length)
                {
                    char nx = t[i + 1];
                    sb.Append(nx == 't' ? '\t' : nx);
                    i += 2;
                    continue;
                }

                if (ch == '{')
                {
                    int end = t.IndexOf('}', i);
                    if (end < 0)
                        throw new FormatException("template '" + t + "': '{' without '}'");
                    var name = t.Substring(i + 1, end - i - 1);
                    if (!Regex.IsMatch(name, "^[A-Za-z][A-Za-z0-9_]*(:[A-Za-z0-9]+)?$"))
                        throw new FormatException("template '" + t + "': bad placeholder {" + name + "}");
                    Flush();
                    list.Add(new GrammarPiece { Placeholder = name });
                    i = end + 1;
                    continue;
                }

                if (ch == '[')
                {
                    if (inGroup)
                        throw new FormatException("template '" + t + "': nested '['");
                    Flush();
                    i++;
                    var group = ParseSeq(t, ref i, true);
                    if (i >= t.Length || t[i] != ']')
                        throw new FormatException("template '" + t + "': '[' without ']'");
                    i++;
                    list.Add(new GrammarPiece { Optional = group });
                    continue;
                }

                if (ch == ']')
                {
                    if (!inGroup)
                        throw new FormatException("template '" + t + "': ']' without '['");
                    Flush();
                    return list;
                }

                if (ch == '}')
                    throw new FormatException("template '" + t + "': '}' without '{'");
                sb.Append(ch);
                i++;
            }

            if (inGroup)
                throw new FormatException("template '" + t + "': '[' without ']'");
            Flush();
            return list;
        }

        /// <summary>The placeholder classes (regex per name); <paramref name="parts"/> = the 30 Alpha2 part names.</summary>
        public static Dictionary<string, string> DefaultClasses(IEnumerable<string> parts)
        {
            string partRx = "(?:" + string.Join("|", parts.Select(Regex.Escape)) + ")";
            var d = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Part"] = partRx,
                ["Part2"] = partRx,
                ["verdict"] = "(?:ok|MISMATCH)",
                ["hbBody"] = @"HB #\d+ " + string.Join(" ", "role up win fr ready gap lvl sub tok room ep cine cuid cage down rdown rx rxn dlc pad boss".Split(' ').Select(key => key + @"=\S+")) + @" f=\d+",
                ["waitMs"] = @"\d+\.\d{3}",
                ["Detail"] = @"(?: reason=(?:name-length|actor-id|item-limit|byte-limit) actor=-?\d+ pendingNameBytes=\d+ incomingNameChars=\d+)?",
                ["counts"] = "\\S+=\\+\\d+(?: \\S+=\\+\\d+)*",
            };
            foreach (var digits in new[] { "n", "n2", "k", "ms", "slot", "exp", "hits", "NN" })
                d[digits] = "\\d+";
            foreach (var name in new[] { "VAR", "TC_X", "NAME" })
                d[name] = "[A-Z][A-Z0-9_]*";
            return d;
        }

        /// <summary>The full-line regex of a row (after its channel prefix).</summary>
        public static Regex LineRegex(GrammarRow row, IReadOnlyDictionary<string, string> classes) =>
            new Regex("^" + ToRegex(Pieces(row.Template), classes) + "$", RegexOptions.CultureInvariant);

        private static string ToRegex(List<GrammarPiece> pieces, IReadOnlyDictionary<string, string> classes)
        {
            var sb = new StringBuilder();
            foreach (var p in pieces)
            {
                if (p.Text != null)
                    sb.Append(Regex.Escape(p.Text));
                else if (p.Placeholder != null)
                    sb.Append(classes.TryGetValue(p.Placeholder.Split(':')[0], out var c) ? c : ".+");
                else
                    sb.Append("(?:").Append(ToRegex(p.Optional!, classes)).Append(")?");
            }

            return sb.ToString();
        }

        /// <summary>Every expansion of a template (each optional part present or absent), placeholders kept as their
        /// "{name}" token, escapes resolved; with the fixed-text flag of each character.</summary>
        public static List<(string Text, bool[] Fixed)> Expansions(string template)
        {
            var pieces = Pieces(template);
            var optional = pieces.Where(p => p.Optional != null).ToList();
            var result = new List<(string, bool[])>();
            for (int mask = 0; mask < (1 << optional.Count); mask++)
            {
                var sb = new StringBuilder();
                var fixedFlags = new List<bool>();
                void Emit(List<GrammarPiece> seq)
                {
                    foreach (var p in seq)
                    {
                        if (p.Text != null)
                        {
                            sb.Append(p.Text);
                            fixedFlags.AddRange(Enumerable.Repeat(true, p.Text.Length));
                        }
                        else if (p.Placeholder != null)
                        {
                            var tok = "{" + p.Placeholder + "}";
                            sb.Append(tok);
                            fixedFlags.AddRange(Enumerable.Repeat(false, tok.Length));
                        }
                        else
                        {
                            int k = optional.IndexOf(p);
                            if ((mask & (1 << k)) != 0)
                                Emit(p.Optional!);
                        }
                    }
                }

                Emit(pieces);
                result.Add((sb.ToString(), fixedFlags.ToArray()));
            }

            return result;
        }

        /// <summary>A code shape ("text\u0001text", \u0001 = a hole) as a regex that finds it inside a template expansion: the
        /// fixed pieces in order, each in a group, holes match anything.</summary>
        public static Regex ShapeRegex(string shape)
        {
            var parts = shape.Split(Hole);
            var sb = new StringBuilder();
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                    sb.Append(".*?");
                if (parts[i].Length > 0)
                    sb.Append("(").Append(Regex.Escape(parts[i])).Append(")");
            }

            return new Regex(sb.ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline);
        }

        /// <summary>The hole marker of a code shape.</summary>
        public const char Hole = '\u0001';

        /// <summary>A code shape as an "ignore" template writes it: holes as "{}".</summary>
        public static string ShapeText(string shape) => shape.Replace(Hole.ToString(), "{}").Replace("\t", "\\t");
    }
}
