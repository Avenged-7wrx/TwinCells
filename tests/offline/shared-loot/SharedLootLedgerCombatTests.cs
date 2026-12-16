// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.SharedLootAssertions;

namespace TwinCells.Tests.Offline;

public static class SharedLootLedgerCombatTests
{
    const string Run = "0123456789abcdef0123456789abcdef";
    static readonly string Hash = new('a', 64);
    static LootLedger New(int money = 100)
    {
        var l = new LootLedger(Run, money);
        Need(l.BeginWorld(1));
        return l;
    }

    static LootLedger.Entry Item(LootLedger l)
    {
        Need(l.TrySpawn("purchase", LootKind.Equipment, Hash, out var e));
        return e;
    }

    static void Invariant(LootLedger l)
    {
        var a = l.GetCombatBudget(1);
        var b = l.GetCombatBudget(2);
        Need(a.Outstanding >= 0 && b.Outstanding >= 0 && a.Outstanding + b.Outstanding <= l.Balance, "escrow exceeds real bank");
        Need(a.Authorized - a.Spent - a.Returned == a.Outstanding && b.Authorized - b.Spent - b.Returned == b.Outstanding, "counter conservation");
        Need(l.UnheldMoney >= 0 && l.UnheldMoney <= l.Balance, "available money bounds");
    }

    public static void TestCombatGrantReservesWithoutChangingDisplayedBank(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(1, 0, 40, out var g));
        Need(g.Authorized == 40 && g.Outstanding == 40 && g.Balance == 100 && g.Unheld == 60 && l.WalletRevision == 0);
        Invariant(l);
    }

    public static void TestDuplicateGrantExpectationCannotAuthorizeFundsTwice(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(1, 0, 40, out _));
        Need(!l.TryGrantCombat(1, 0, 40, out _) && l.GetCombatBudget(1).Outstanding == 40 && l.Balance == 100);
    }

    public static void TestTwoConcurrentFullBudgetGrantsCannotSpendTheSameLastCoins(TestContext t)
    {
        for (int n = 0; n < 100; n++)
        {
            var l = New();
            int accepted = 0;
            Parallel.Invoke(() =>
            {
                if (l.TryGrantCombat(1, 0, 80, out _))
                    Interlocked.Increment(ref accepted);
            }, () =>
            {
                if (l.TryGrantCombat(2, 0, 80, out _))
                    Interlocked.Increment(ref accepted);
            });
            Need(accepted == 1 && l.UnheldMoney == 20);
            Invariant(l);
        }
    }

    public static void TestConcurrentPurchaseAndCombatGrantHaveOneWinner(TestContext t)
    {
        for (int n = 0; n < 100; n++)
        {
            var l = New();
            var e = Item(l);
            int accepted = 0;
            Parallel.Invoke(() =>
            {
                if (l.TryGrantCombat(1, 0, 80, out _))
                    Interlocked.Increment(ref accepted);
            }, () =>
            {
                if (l.TryReserve("buy", e.Id, 2, 1, ClaimAction.Buy, 80, 0, out _))
                    Interlocked.Increment(ref accepted);
            });
            Need(accepted == 1 && l.UnheldMoney == 20);
            Invariant(l);
        }
    }

    public static void TestPurchaseCannotUseAnotherMemberSReservedCombatMoney(TestContext t)
    {
        var l = New();
        var e = Item(l);
        Need(l.TryGrantCombat(2, 0, 60, out _));
        Need(!l.TryReserve("too_much".Replace('_', ':'), e.Id, 1, 1, ClaimAction.Buy, 41, 0, out _));
        Need(l.TryReserve("exact", e.Id, 1, 1, ClaimAction.Buy, 40, 0, out var r) && l.MarkNativeStarted(e.Id, r.Lease) && l.Commit(e.Id, r.Lease, 0, out _));
        Need(l.Balance == 60 && l.UnheldMoney == 0);
        Invariant(l);
    }

    public static void TestCumulativeSpendsRejectOverspendAndDeduplicateOutOfOrderReports(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(1, 0, 50, out _));
        Need(l.TryReportCombat(1, 10, out _) && l.TryReportCombat(1, 30, out _) && l.TryReportCombat(1, 20, out _) && l.TryReportCombat(1, 30, out _));
        Need(l.Balance == 70 && l.WalletRevision == 2 && l.GetCombatBudget(1).Outstanding == 20 && l.UnheldMoney == 50);
        Need(!l.TryReportCombat(1, 51, out _) && l.Balance == 70);
        Invariant(l);
    }

    public static void TestConcurrentRepeatedDebitReportsCommitOnce(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(1, 0, 100, out _));
        Parallel.For(0, 128, iteration => Need(l.TryReportCombat(1, 90, out _)));
        Need(l.Balance == 10 && l.WalletRevision == 1 && l.GetCombatBudget(1).Outstanding == 10);
        Invariant(l);
    }

    public static void TestRecallFreezesGrantsAndAtomicallyReturnsFinalUnusedBudget(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(1, 0, 80, out _));
        Need(!l.TryReturnCombat(1, 80, 10, out _));
        l.BeginCombatRecall();
        Need(!l.TryGrantCombat(2, 0, 1, out _) && !l.CombatRecallReady);
        Need(l.TryReturnCombat(1, 80, 10, out var g) && g.Outstanding == 0 && g.Returned == 70 && g.Balance == 90);
        Need(l.TryReturnCombat(1, 80, 10, out _) && l.WalletRevision == 1 && l.CombatRecallReady && l.EndCombatRecall());
        var e = Item(l);
        Need(l.TryReserve("buy", e.Id, 2, 1, ClaimAction.Buy, 90, 0, out var r) && l.MarkNativeStarted(e.Id, r.Lease) && l.Commit(e.Id, r.Lease, 0, out _) && l.Balance == 0);
    }

    public static void TestRecallRejectsStaleGrantBoundaryOrUnderreportedFinalDebit(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(1, 0, 50, out _) && l.TryReportCombat(1, 20, out _));
        l.BeginCombatRecall();
        Need(!l.TryReturnCombat(1, 49, 20, out _) && !l.TryReturnCombat(1, 50, 19, out _) && !l.TryReturnCombat(1, 50, 51, out _));
        Need(l.GetCombatBudget(1).Outstanding == 30 && !l.EndCombatRecall());
        Invariant(l);
    }

    public static void TestReturnedFundsCannotBeSpentFromAnOldNativeBudget(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(1, 0, 60, out _));
        l.BeginCombatRecall();
        Need(l.TryReturnCombat(1, 60, 10, out _) && l.EndCombatRecall());
        Need(!l.TryReportCombat(1, 11, out _) && l.TryReportCombat(1, 0, out _) && l.Balance == 90);
    }

    public static void TestNewGrantsPreserveCumulativeSpentAndReturnedCounters(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(1, 0, 60, out _));
        l.BeginCombatRecall();
        Need(l.TryReturnCombat(1, 60, 10, out _) && l.EndCombatRecall());
        Need(l.TryGrantCombat(1, 60, 20, out var g) && g.Authorized == 80 && g.Returned == 50 && g.Spent == 10);
        Need(l.TryReportCombat(1, 25, out g) && g.Outstanding == 5 && g.Balance == 75);
        Need(l.TryReportCombat(1, 10, out _) && l.Balance == 75);
        Invariant(l);
    }

    public static void TestDisconnectedUnknownRemainderStaysHeldAndBlocksReuse(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(2, 0, 100, out _));
        l.QuarantineCombat(2);
        Need(l.GetCombatBudget(2).Quarantined && !l.TryGrantCombat(2, 100, 1, out _) && l.UnheldMoney == 0 && !l.BeginWorld(2) && !l.TryCheckpoint(out _));
        Need(l.TryReportCombat(2, 40, out var g) && g.Quarantined && g.Outstanding == 60 && l.Balance == 60 && l.UnheldMoney == 0);
        l.BeginCombatRecall();
        Need(!l.CombatRecallReady && !l.EndCombatRecall());
        Need(l.TryReturnCombat(2, 100, 40, out g) && !g.Quarantined && g.Outstanding == 0 && l.CombatRecallReady && l.EndCombatRecall());
        Need(l.UnheldMoney == 60 && l.BeginWorld(2));
    }

    public static void TestLateCompleteDebitCanResolveAllUncertainReservedFunds(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(2, 0, 100, out _));
        l.QuarantineCombat(2);
        Need(l.TryReportCombat(2, 100, out var g) && !g.Quarantined && g.Outstanding == 0 && l.Balance == 0 && l.BeginWorld(2));
    }

    public static void TestCheckpointRefusesAllOutstandingOrIncompleteRecallBudgets(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(1, 0, 20, out _) && !l.TryCheckpoint(out _));
        l.BeginCombatRecall();
        Need(l.TryReturnCombat(1, 20, 0, out _) && !l.TryCheckpoint(out _) && !l.BeginWorld(2));
        Need(l.EndCombatRecall() && l.TryCheckpoint(out _) && l.BeginWorld(2));
    }

    public static void TestCheckpointRestoresCountersWithoutRecreatingAnAuthorization(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(1, 0, 80, out _));
        l.BeginCombatRecall();
        Need(l.TryReturnCombat(1, 80, 30, out _) && l.EndCombatRecall());
        Need(l.TryCheckpoint(out var s));
        Need(LootLedger.TryRestore(s, out var copy) && copy.Balance == 70 && copy.UnheldMoney == 70);
        var g = copy.GetCombatBudget(1);
        Need(g.Authorized == 80 && g.Spent == 30 && g.Returned == 50 && g.Outstanding == 0 && !g.Quarantined && !g.Recalling);
        Need(!copy.TryReportCombat(1, 31, out _) && copy.TryReportCombat(1, 30, out _) && copy.Balance == 70);
        s.Combat.Authorized[1] = 999;
        Need(copy.GetCombatBudget(1).Authorized == 80);
    }

    public static void TestCheckpointRejectsAnyReconstructedLiveOrMalformedBudget(TestContext t)
    {
        foreach (int variant in new[]
        {
            0,
            1,
            2,
            3,
            4
        }

        )
        {
            var l = New();
            Need(l.TryCheckpoint(out var s));
            switch (variant)
            {
                case 0:
                    s.Combat = null;
                    break;
                case 1:
                    s.Combat.Authorized[1] = 1;
                    break;
                case 2:
                    s.Combat.Spent[1] = -1;
                    break;
                case 3:
                    s.Combat.Returned = new long[2];
                    break;
                case 4:
                    s.Combat.Authorized[0] = 1;
                    break;
            }

            Need(!LootLedger.TryRestore(s, out _));
        }
    }

    public static void TestAuthorizationCounterOverflowIsRejectedWithoutMutation(TestContext t)
    {
        var l = New();
        Need(l.TryCheckpoint(out var s));
        s.Combat.Authorized[1] = long.MaxValue;
        s.Combat.Returned[1] = long.MaxValue;
        Need(LootLedger.TryRestore(s, out var restored));
        Need(!restored.TryGrantCombat(1, long.MaxValue, 1, out _) && restored.Balance == 100 && restored.UnheldMoney == 100);
    }

    public static void TestExistingHeldPurchasePreventsCombatGrantsUntilProvenCancellation(TestContext t)
    {
        var l = New();
        var e = Item(l);
        Need(l.TryReserve("buy", e.Id, 1, 1, ClaimAction.Buy, 100, 0, out var r));
        Need(!l.TryGrantCombat(2, 0, 1, out _));
        Need(l.Abort(e.Id, r.Lease, true, out _) && l.TryGrantCombat(2, 0, 100, out _));
        Invariant(l);
    }

    public static void TestWorldFenceRetainsCumulativeCombatIdentityAfterCleanReturn(TestContext t)
    {
        var l = New();
        Need(l.TryGrantCombat(1, 0, 50, out _));
        l.BeginCombatRecall();
        Need(l.TryReturnCombat(1, 50, 15, out _) && l.EndCombatRecall() && l.BeginWorld(2));
        Need(l.GetCombatBudget(1).Authorized == 50 && l.GetCombatBudget(1).Spent == 15 && l.Balance == 85 && l.TryGrantCombat(1, 50, 25, out _));
        Invariant(l);
    }

    public static void TestBoundedRandomGrantReportRecallSequencesConserveTheBank(TestContext t)
    {
        var l = New(100000);
        var random = new Random(151126);
        for (int i = 0; i < 10000; i++)
        {
            int member = random.Next(1, 3);
            var g = l.GetCombatBudget(member);
            switch (random.Next(5))
            {
                case 0:
                    l.TryGrantCombat(member, g.Authorized, random.Next(1, 101), out _);
                    break;
                case 1:
                    l.TryReportCombat(member, g.Spent + random.Next(0, g.Outstanding + 1), out _);
                    break;
                case 2:
                    l.BeginCombatRecall();
                    break;
                case 3:
                    l.TryReturnCombat(member, g.Authorized, g.Spent, out _);
                    break;
                case 4:
                    l.EndCombatRecall();
                    break;
            }

            Invariant(l);
            Need(l.Balance >= 0 && l.Balance <= 100000);
        }
    }
}
