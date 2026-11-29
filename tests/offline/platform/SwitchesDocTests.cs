// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Offline tests of docs/switches.md (M1 batch B12, migration design 1.1 docs/ and 4.1 row B12): the table "All names" lists
// exactly the names of src/Platform/SwitchTable.cs, in the order of SwitchTable.Describe() (kind, row and name of every
// line), with the owner part of each module row (SwitchTable.Rows), "TwinCells" for ModuleHost's own names, the
// canonical name each alias stands for, and a non-empty default, read time and effect. A name added to or removed from
// the table in code fails these tests until the page follows.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TwinCells.Platform;

namespace TwinCells.Tests.Offline
{
    public static class SwitchesDocTests
    {
        private const string Header = "| Name | Kind | Row | Owner part | Alias of | Default | Read | Effect |";

        // The rows of the table "All names": name (without backticks), kind, row, owner, alias of, default, read, effect.
        private static List<string[]> ReadTable(TestContext ctx)
        {
            var path = Path.Combine(ctx.Need("RepoRoot"), "docs", "switches.md");
            TestContext.True(File.Exists(path), "docs/switches.md exists");
            var lines = File.ReadAllLines(path);
            int start = Array.FindIndex(lines, l => l.Trim() == "## All names");
            TestContext.True(start >= 0, "docs/switches.md has the section '## All names'");
            var rows = new List<string[]>();
            bool header = false;
            for (int i = start + 1; i < lines.Length; i++)
            {
                var l = lines[i].Trim();
                if (l.StartsWith("## ", StringComparison.Ordinal))
                    break;
                if (!l.StartsWith("|", StringComparison.Ordinal))
                    continue;
                if (!header)
                {
                    TestContext.Equal(Header, l, "header of the table 'All names'");
                    header = true;
                    continue;
                }

                if (l.StartsWith("|---", StringComparison.Ordinal))
                    continue;
                var cells = l.Substring(1, l.Length - 2).Split('|').Select(c => c.Trim()).ToArray();
                TestContext.Equal(8, cells.Length, "cells in docs/switches.md line " + (i + 1));
                TestContext.True(cells[0].Length > 2 && cells[0][0] == '`' && cells[0][cells[0].Length - 1] == '`',
                                 "the name in docs/switches.md line " + (i + 1) + " is written in backticks");
                cells[0] = cells[0].Substring(1, cells[0].Length - 2);
                rows.Add(cells);
            }

            TestContext.True(header && rows.Count > 0, "the table 'All names' has rows");
            return rows;
        }

        public static void TestSwitchesDocListsEveryNameInDescribeOrder(TestContext ctx)
        {
            var doc = ReadTable(ctx).Select(r => r[1] + "\t" + r[2] + "\t" + r[0]).ToArray();
            var code = SwitchTable.Describe();
            TestContext.SameItems(code, doc, "docs/switches.md names (kind, row, name) against SwitchTable.Describe()");
            TestContext.True(code.SequenceEqual(doc, StringComparer.Ordinal), "docs/switches.md lists the names in SwitchTable.Describe() order");
            ctx.Note("names=" + doc.Length);
        }

        public static void TestSwitchesDocOwnersAliasesAndTexts(TestContext ctx)
        {
            foreach (var r in ReadTable(ctx))
            {
                string name = r[0], kind = r[1], row = r[2], owner = r[3], aliasOf = r[4];
                string expectOwner = "TwinCells";
                string expectAlias = "-";
                if (int.TryParse(row, out int n))
                {
                    TestContext.True(n >= 1 && n <= SwitchTable.Rows.Count, "row of " + name + " is a module row");
                    expectOwner = SwitchTable.Rows[n - 1].Part;
                    if (kind == "alias")
                        expectAlias = "`" + SwitchTable.Rows[n - 1].Canonical + "`";
                }
                else if (kind == "alias" && row == "all")
                    expectAlias = "`" + SwitchTable.AllCanonical + "`";
                else if (name == SwitchTable.QaFailAfterAlias)
                    expectAlias = "`" + SwitchTable.QaFailAfterName + "`";

                TestContext.Equal(expectOwner, owner, "owner part of " + name);
                TestContext.Equal(expectAlias, aliasOf, "the canonical name the alias " + name + " stands for");
                for (int c = 5; c < 8; c++)
                    TestContext.True(r[c].Length > 0 && r[c] != "?", "column " + (c + 1) + " (default, read, effect) of " + name + " is filled");
            }
        }
    }
}
