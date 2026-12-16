// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Linq;
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.SharedLootAssertions;

namespace TwinCells.Tests.Offline;

public static class SharedLootScrollRulesTests
{
    static bool Excludes(string pair, int stat) => stat switch
    {
        0 => pair == "TSUp",
        1 => pair == "BSUp",
        _ => pair == "BTUp"
    };
    public static void TestScrollKindClassificationKeepsSingleAndDualScrollsDistinct(TestContext t)
    {
        foreach (string kind in new[]
        {
            "BTUp",
            "BSUp",
            "TSUp"
        }

        )
            Need(ScrollRules.Dual(kind) && ScrollRules.Scroll(kind));
        foreach (string kind in new[]
        {
            "AnyUp",
            "AllUp",
            "BrutalityUp",
            "TacticUp",
            "SurvivalUp",
            "QuarterUp"
        }

        )
            Need(!ScrollRules.Dual(kind) && ScrollRules.Scroll(kind));
        foreach (string? kind in new[]
        {
            null,
            "",
            "StartBow",
            "Blueprint",
            "btup",
            "BTUp "
        }

        )
            Need(!ScrollRules.Dual(kind) && !ScrollRules.Scroll(kind));
    }

    public static void TestScrollInvalidMemberStatsAndMissingOccurrenceFailBeforeGeneration(TestContext t)
    {
        foreach (var c in new[]
        {
            ("", 1, 1, 1, 1),
            ("x", 0, 1, 1, 1),
            ("x", 3, 1, 1, 1),
            ("x", 1, -1, 1, 1),
            ("x", 1, 1, -1, 1),
            ("x", 1, 1, 1, -1)
        }

        )
        {
            bool bad = false;
            try
            {
                new ScrollRules().Choose(c.Item1, c.Item2, c.Item3, c.Item4, c.Item5);
            }
            catch (ArgumentException)
            {
                bad = true;
            }

            Need(bad);
        }

        bool nullBad = false;
        try
        {
            new ScrollRules().Choose(null, 1, 1, 1, 1);
        }
        catch (ArgumentException)
        {
            nullBad = true;
        }

        Need(nullBad);
    }

    public static void TestScrollFreshRollFavorsPairOutsideEachRecipientDominantStat(TestContext t)
    {
        const int n = 12000;
        foreach (int strongest in new[]
        {
            0,
            1,
            2
        }

        )
        {
            int outside = 0;
            for (int i = 0; i < n; i++)
            {
                var stats = new[]
                {
                    2,
                    2,
                    2
                };
                stats[strongest] = 20;
                string pick = new ScrollRules().Choose("dominance:" + i, 1, stats[0], stats[1], stats[2]);
                if (Excludes(pick, strongest))
                    outside++;
            }

            double ratio = (double)outside / n;
            Need(ratio > .88 && ratio < .94, "first-roll off-build probability outside tolerance: " + ratio);
        }
    }

    public static void TestScrollRecipientBuildChangesChoicesIndependently(TestContext t)
    {
        int bothAppropriate = 0, differentPlayers = 0;
        for (int i = 0; i < 4000; i++)
        {
            string id = "members:" + i;
            string host = new ScrollRules().Choose(id, 1, 30, 1, 1);
            string guest = new ScrollRules().Choose(id, 2, 1, 30, 1);
            if (host == "TSUp" && guest == "BSUp")
                bothAppropriate++;
            string sameBuildGuest = new ScrollRules().Choose(id, 2, 30, 1, 1);
            if (host != sameBuildGuest)
                differentPlayers++;
        }

        Need(bothAppropriate > 3000, "recipient stats not reflected in generated pairs");
        Need(differentPlayers > 300, "member streams appear coupled");
    }

    public static void TestScrollTwoWayStatTiesFavorBothTiedExclusions(TestContext t)
    {
        int first = 0, second = 0, other = 0;
        for (int i = 0; i < 9000; i++)
        {
            string kind = new ScrollRules().Choose("tie:" + i, 1, 12, 12, 1);
            if (kind == "TSUp")
                first++;
            else if (kind == "BSUp")
                second++;
            else if (kind == "BTUp")
                other++;
            else
                throw new TestFailure("non-dual result");
        }

        Need(first > 3600 && second > 3600 && other > 500 && other < 1200, "tied builds are biased or ignored");
    }

    public static void TestScrollAllWayTiesProduceEveryPairWithoutStatPreference(TestContext t)
    {
        var counts = new Dictionary<string, int>
        {
            {
                "BTUp",
                0
            },
            {
                "BSUp",
                0
            },
            {
                "TSUp",
                0
            }
        };
        for (int i = 0; i < 9000; i++)
            counts[new ScrollRules().Choose("all-tie:" + i, 2, 0, 0, 0)]++;
        Need(counts.Values.All(n => n > 2700 && n < 3300), "uniform tie pool outside tolerance");
    }

    public static void TestScrollReplayIsDeterministicAndSeparateRuleInstancesAreIsolated(TestContext t)
    {
        var a = new ScrollRules();
        var b = new ScrollRules();
        var unrelated = new ScrollRules();
        for (int i = 0; i < 10000; i++)
        {
            string id = "sequence:" + i;
            string x = a.Choose(id, 1, i % 19, i % 13, i % 7);
            unrelated.Choose("other:" + i, 2, 99, 1, 1);
            string y = b.Choose(id, 1, i % 19, i % 13, i % 7);
            Need(x == y && ScrollRules.Dual(x));
        }
    }

    public static void TestScrollLongAdaptiveSequenceRemainsBoundedForExtremeStatInputs(TestContext t)
    {
        var rules = new ScrollRules();
        int outside = 0, inside = 0;
        for (int i = 0; i < 100000; i++)
        {
            string pick = rules.Choose("bounded:" + i, (i % 2) + 1, int.MaxValue, 0, 0);
            Need(ScrollRules.Dual(pick));
            if (pick == "TSUp")
                outside++;
            else
                inside++;
        }

        Need(outside > 1000 && inside > 1000, "adaptive history lost a possible outcome");
    }
}
