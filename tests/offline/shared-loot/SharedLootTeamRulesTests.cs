// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.SharedLootAssertions;

namespace TwinCells.Tests.Offline;

public static class SharedLootTeamRulesTests
{
    static void Equal(int actual, int expected)
    {
        if (actual != expected)
            throw new TestFailure(actual + " != " + expected);
    }

    static void True(bool actual)
    {
        if (!actual)
            throw new TestFailure("Expected true");
    }

    static void Refuses(Action run)
    {
        try
        {
            run();
        }
        catch (ArgumentException)
        {
            return;
        }

        throw new TestFailure("Invalid input accepted");
    }

    public static void TestOneEligibleIdentityContributesExactlyOneTeamKill(TestContext t)
    {
        int c = 29, m = 29;
        TeamRules.Enemy(ref c, ref m);
        Equal(c, 30);
        Equal(m, 30);
    }

    public static void TestNewStreakPreservesTheCompletedMaximum(TestContext t)
    {
        int c = 1, m = 60;
        TeamRules.Enemy(ref c, ref m);
        Equal(c, 2);
        Equal(m, 60);
    }

    public static void TestEitherPlayerSNormalDamageBreaksOnlyTheCurrentStreak(TestContext t)
    {
        int c = 59, m = 60;
        TeamRules.Hit(ref c, ref m, false);
        Equal(c, 0);
        Equal(m, 60);
    }

    public static void TestRepeatedNormalHitsAreIdempotent(TestContext t)
    {
        int c = 0, m = 60;
        for (int i = 0; i < 50; i++)
            TeamRules.Hit(ref c, ref m, false);
        Equal(c, 0);
        Equal(m, 60);
    }

    public static void TestBossDamageResetsBothCountersToTheNativeFailureSentinel(TestContext t)
    {
        int c = 0, m = 60;
        TeamRules.Hit(ref c, ref m, true);
        Equal(c, -99999);
        Equal(m, -99999);
    }

    public static void TestOneEnemyAfterBossDamageCannotRecoverANoHitDoor(TestContext t)
    {
        int c = -99999, m = -99999;
        TeamRules.Enemy(ref c, ref m);
        Equal(c, -99998);
        Equal(TeamRules.DoorResult("kills", 0, m, 0), 2);
    }

    public static void TestMamaTickSMaximumOnlySentinelRemainsAValidNativeState(TestContext t)
    {
        True(TeamRules.Valid(15, -99999));
    }

    public static void TestPerfectDoorAcceptsExactThreshold(TestContext t)
    {
        Equal(TeamRules.DoorResult("kills", 60, 60, 0), 1);
    }

    public static void TestPerfectDoorRejectsOneMissingEligibleEnemy(TestContext t)
    {
        Equal(TeamRules.DoorResult("kills", 60, 59, 0), 2);
    }

    public static void TestTimedDoorAcceptsJustBelowPinnedThresholdPlusOneSecond(TestContext t)
    {
        Equal(TeamRules.DoorResult("time", 2, 0, 120.999), 1);
    }

    public static void TestTimedDoorRejectsEqualityAtPinnedThresholdPlusOneSecond(TestContext t)
    {
        Equal(TeamRules.DoorResult("time", 2, 0, 121), 2);
    }

    public static void TestTimedDoorRejectsOverdueHostTime(TestContext t)
    {
        Equal(TeamRules.DoorResult("time", 2, 0, 125), 2);
    }

    public static void TestOrdinaryNewMainLevelResetsCounters(TestContext t)
    {
        True(!TeamRules.PreserveMainTransition(0, "PrisonStart", false));
    }

    public static void TestNativeGroupOnePreservesContinuousPhase(TestContext t)
    {
        True(TeamRules.PreserveMainTransition(1, "Passage", false));
    }

    public static void TestBossRushHubAndActiveBossRushPreservePhase(TestContext t)
    {
        True(TeamRules.PreserveMainTransition(0, "BossRushHUB", false));
        True(TeamRules.PreserveMainTransition(0, "Other", true));
    }

    public static void TestUnsupportedOrMalformedAuthoredDoorPolicyIsRejected(TestContext t)
    {
        Refuses(() => TeamRules.DoorResult("coins", 60, 60, 0));
        Refuses(() => TeamRules.DoorResult("kills", 0.5, 60, 0));
        Refuses(() => TeamRules.DoorResult("time", double.NaN, 0, 0));
        Refuses(() => TeamRules.DoorResult("time", 2, 0, double.PositiveInfinity));
    }

    public static void TestBoundedRandomStreaksPreserveBestAndIncrementOnlyOncePerEvent(TestContext t)
    {
        var random = new Random(14761);
        int current = 0, best = 0, expectedCurrent = 0, expectedBest = 0;
        for (int i = 0; i < 4000; i++)
        {
            if (random.Next(8) == 0)
            {
                TeamRules.Hit(ref current, ref best, false);
                expectedCurrent = 0;
            }
            else
            {
                TeamRules.Enemy(ref current, ref best);
                expectedCurrent++;
                expectedBest = Math.Max(expectedBest, expectedCurrent);
            }

            Equal(current, expectedCurrent);
            Equal(best, expectedBest);
        }
    }
}
