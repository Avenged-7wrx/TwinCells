// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Offline tests of src/Platform/TranspilerExpect.cs (M1 B2a; migration design D-M1-22, D-M1-24): exact expected counts, the
// build/transpilers.tsv row rules of the parts pass, and the per-slot report rules: the first report inside the owner's
// own transaction decides, every later report is compared and logged once per change, an early report decides nothing.
using System;
using System.Collections.Generic;
using System.Linq;
using TwinCells.Platform;

namespace TwinCells.Tests.Offline
{
    public static class TranspilerExpectTests
    {
        // M1 B3a (gap G2-B3-3): the parts pass and the run-time parser apply one rule to the expected count, and every row
        // of the committed build/transpilers.tsv parses at run time (slots, parts, modes)
        public static void TestPassAndRuntimeAgreeOnTheCount(TestContext ctx)
        {
            foreach (var v in new[] { "0", "-1", "+1", " 1", "1 ", "0-2", "found 2", "1.0", "2147483648", "x", "", "1", "2", "7", "01", "22" })
                TestContext.Equal(TranspilerExpect.TryParseCount(v, out _), TwinCells.Build.Pass.PositiveCount(v), "the two rules agree on '" + v + "'");
            var rows = new List<TranspilerRow>();
            foreach (var l in System.IO.File.ReadAllLines(System.IO.Path.Combine(ctx.Need("RepoRoot"), "build", "transpilers.tsv")))
            {
                if (l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal)) continue;
                TestContext.True(TranspilerRow.TryParse(l, out var r, out var e), "row parses at run time: " + e + " (" + l + ")");
                rows.Add(r!);
            }

            // M1 B4a: B3a's 14 reported rows (slots 1-14) and part 18's 8 selfAsserted rows (slots 15-22, D-M1-24)
            TestContext.Equal(22, rows.Count, "22 rows (B3a's 14 reported, B4a's 8 selfAsserted of part 18)");
            TestContext.True(rows.All(r => ModuleTable.RowOfFolder(r.Part) != null), "rows of module folders");
            TestContext.True(rows.All(r => r.SelfAsserted == (r.Part == "18-SteamInvite")), "selfAsserted exactly the rows of part 18");
            TestContext.Equal(14, rows.Count(r => !r.SelfAsserted), "14 reported rows");
            TestContext.Equal(rows.Count, rows.Select(r => r.Slot).Distinct().Count(), "distinct slots");
            TestContext.Equal("02,08,08,08,11,15,16,17,19,19,19,20,23,23", string.Join(",", rows.Where(r => !r.SelfAsserted).Select(r => r.Part.Substring(0, 2))), "the reported parts of migration design 2.1, in part order");
            TestContext.Equal("15,16,17,18,19,20,21,22", string.Join(",", rows.Where(r => r.SelfAsserted).Select(r => r.Slot)), "part 18's slots 15-22 (S1, S2, S6, S7, S12, S13, W1, W2)");
        }

        public static void TestExactCounts(TestContext ctx)
        {
            var e = new TranspilerExpect(5, 2);
            TestContext.True(e.IsSet && e.Slot == 5 && e.Sites == 2, "properties");
            TestContext.True(e.Matches(2) && !e.Matches(1) && !e.Matches(3) && !e.Matches(0) && !e.Matches(-2), "only the exact count matches");
            TestContext.Equal("sites=2/2 ok", e.Verdict(2), "verdict ok");
            TestContext.Equal("sites=3/2 MISMATCH", e.Verdict(3), "verdict mismatch");
            TestContext.True(!default(TranspilerExpect).IsSet && !default(TranspilerExpect).Matches(0), "default(TranspilerExpect) expects nothing and matches nothing");
            foreach (var bad in new Action[] { () => new TranspilerExpect(0, 1), () => new TranspilerExpect(1, 0), () => new TranspilerExpect(-1, 1) })
            {
                bool threw = false;
                try { bad(); } catch (ArgumentOutOfRangeException) { threw = true; }
                TestContext.True(threw, "slot and count are at least 1");
            }

            foreach (var ok in new[] { ("1", 1), ("6", 6), ("22", 22) })
                TestContext.True(TranspilerExpect.TryParseCount(ok.Item1, out int n) && n == ok.Item2, "count '" + ok.Item1 + "'");
            foreach (var bad in new[] { "0", "-1", "+2", " 2", "2 ", "0x2", "1-2", "2.0", "", null, "２", "found 2" })
                TestContext.True(!TranspilerExpect.TryParseCount(bad, out _), "not a count: '" + bad + "'");
        }

        public static void TestRowRulesOfThePartsPass(TestContext ctx)
        {
            TestContext.True(TranspilerRow.TryParse("3\t19-SyncFixes\tCsfDoors::Transpile\tIS::ApplyRemoteDoorEvents()\t2\treported\t-", out var r, out var err), "a reported row: " + err);
            TestContext.True(r!.Slot == 3 && r.Part == "19-SyncFixes" && r.Transpiler == "CsfDoors::Transpile" && r.Target == "IS::ApplyRemoteDoorEvents()" &&
                             r.Expect.Sites == 2 && !r.SelfAsserted && r.Helpers.Count == 0 && r.Note == null, "fields");
            TestContext.True(TranspilerRow.TryParse("7\t18-SteamInvite\tW::SetupTranspiler\tS::TryCreateLobbyForP2PHost()\t7\tselfAsserted\tA::B,C::D\tS1", out var s, out err), "a selfAsserted row of part 18: " + err);
            TestContext.True(s!.SelfAsserted && s.Helpers.SequenceEqual(new[] { "A::B", "C::D" }) && s.Note == "S1", "selfAsserted, helpers and note");
            var bad = new Dictionary<string, string>
            {
                ["6 columns"] = "1\t08-Inventory\tT::X\tN::H()\t1\treported",
                ["9 columns"] = "1\t08-Inventory\tT::X\tN::H()\t1\treported\t-\tnote\textra",
                ["slot 0"] = "0\t08-Inventory\tT::X\tN::H()\t1\treported\t-",
                ["slot text"] = "a\t08-Inventory\tT::X\tN::H()\t1\treported\t-",
                ["no ::"] = "1\t08-Inventory\tTX\tN::H()\t1\treported\t-",
                ["empty target"] = "1\t08-Inventory\tT::X\t\t1\treported\t-",
                ["empty part"] = "1\t\tT::X\tN::H()\t1\treported\t-",
                ["count 0"] = "1\t08-Inventory\tT::X\tN::H()\t0\treported\t-",
                ["count range"] = "1\t08-Inventory\tT::X\tN::H()\t0-2\treported\t-",
                ["mode"] = "1\t08-Inventory\tT::X\tN::H()\t1\tReported\t-",
                ["selfAsserted outside part 18"] = "1\t19-SyncFixes\tT::X\tN::H()\t1\tselfAsserted\t-",
                ["helper"] = "1\t08-Inventory\tT::X\tN::H()\t1\treported\tHelper",
            };
            foreach (var kv in bad)
                TestContext.True(!TranspilerRow.TryParse(kv.Value, out _, out var why) && why.Length > 0, "refused: " + kv.Key);
            TestContext.True(!TranspilerRow.TryParse(null, out _, out _), "no line");
            TestContext.True(TranspilerRow.TryParse("1\t08-Inventory\tT::X\tN::H()\t1\treported\t-\r", out _, out _), "a trailing CR is tolerated, as in the parts pass");
        }

        public static void TestFirstOwnReportDecides(TestContext ctx)
        {
            var st = new TranspilerSlotState(new TranspilerExpect(4, 1), "CoopInventoryFix", "NetNode::HandleLine(System.String)");
            var seen = new List<string>();
            void Rep(int n, bool own, TranspilerReport want)
            {
                var got = st.Report(n, own, out var line);
                TestContext.Equal(want, got, "report " + n + (own ? " (own)" : " (other)"));
                seen.Add(line ?? "-");
            }

            Rep(1, true, TranspilerReport.DecidedOk);
            TestContext.True(st.Decided && st.Ok && st.RerunMismatch == 0, "decided ok");
            Rep(1, false, TranspilerReport.RerunSame);
            Rep(0, false, TranspilerReport.RerunChanged);
            Rep(0, false, TranspilerReport.RerunSame);
            Rep(1, true, TranspilerReport.RerunChanged);
            Rep(1, true, TranspilerReport.RerunSame);
            TestContext.True(st.Decided && st.Ok, "a later mismatch never changes the decision");
            TestContext.Equal(2, st.RerunMismatch, "rerunMismatch counts the differing later reports");
            TestContext.Equal(string.Join("|", new[]
            {
                "CoopInventoryFix transpiler 4 on NetNode::HandleLine(System.String): sites=1/1 ok", "-",
                "CoopInventoryFix transpiler 4 on NetNode::HandleLine(System.String): rerun sites=0/1", "-",
                "CoopInventoryFix transpiler 4 on NetNode::HandleLine(System.String): rerun sites=1/1", "-",
            }), string.Join("|", seen), "one line for the decision and one per change of the count");
        }

        public static void TestMismatchAndEarlyReports(TestContext ctx)
        {
            var st = new TranspilerSlotState(new TranspilerExpect(9, 2), "CoopSyncFixes", "IS::ApplyRemoteDoorEvents()");
            TestContext.Equal(TranspilerReport.Early, st.Report(2, false, out var early), "a report outside the owner's install before the decision");
            TestContext.True(!st.Decided && early!.Contains("early sites=2/2 ok", StringComparison.Ordinal), "early decides nothing: " + early);
            TestContext.Equal(TranspilerReport.DecidedMismatch, st.Report(3, true, out var line), "the first own report decides");
            TestContext.True(st.Decided && !st.Ok && line == "CoopSyncFixes transpiler 9 on IS::ApplyRemoteDoorEvents(): sites=3/2 MISMATCH", "mismatch: " + line);
            TestContext.Equal(TranspilerReport.RerunChanged, st.Report(2, true, out _), "a later own report is a rerun");
            TestContext.True(st.Decided && !st.Ok && st.RerunMismatch == 0, "the decision stays MISMATCH; the rerun matched");
            bool threw = false;
            try { _ = new TranspilerSlotState(default, "p", "t"); } catch (ArgumentException) { threw = true; }
            TestContext.True(threw, "a slot state needs an expectation");
        }
    }
}
