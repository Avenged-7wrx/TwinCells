// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.SharedLootAssertions;

namespace TwinCells.Tests.Offline;

public static class SharedLootProtocolLedgerTests
{
    const string Run = "0123456789abcdef0123456789abcdef";
    static readonly string PayloadHash = new('a', 64);
    static LootLedger Ledger(int bank = 0)
    {
        var l = new LootLedger(Run, bank);
        Need(l.BeginWorld(1));
        return l;
    }

    static LootLedger.Entry Spawn(LootLedger l, string source = "drop1", LootKind kind = LootKind.Equipment)
    {
        Need(l.TrySpawn(source, kind, PayloadHash, out var e));
        return e;
    }

    static LootLedger.Receipt Reserve(LootLedger l, LootLedger.Entry e, string request = "req1", int who = 1, ClaimAction action = ClaimAction.PickUp, int price = 0, long now = 0)
    {
        Need(l.TryReserve(request, e.Id, who, e.Revision, action, price, now, out var r));
        return r;
    }

    public static void TestLedgerValidatesInitialIdentityAndBalance(TestContext t)
    {
        foreach (int bank in new[]
        {
            -1,
            LootLedger.MaxMoney + 1
        }

        )
        {
            bool rejected = false;
            try
            {
                new LootLedger(Run, bank);
            }
            catch (ArgumentException)
            {
                rejected = true;
            }

            Need(rejected);
        }

        Need(!new LootLedger(Run).BeginWorld(0));
    }

    public static void TestLedgerSourceEventsAreIdempotentAndPayloadBound(TestContext t)
    {
        var l = Ledger();
        var a = Spawn(l);
        Need(l.TrySpawn("drop1", a.Kind, PayloadHash, out var b) && a.Id == b.Id && l.Count == 1);
        Need(!l.TrySpawn("drop1", LootKind.Gold, PayloadHash, out _));
        Need(!l.TrySpawn("drop1", a.Kind, new string ('b', 64), out _));
    }

    public static void TestLedgerReturnedEntriesAreDetached(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        e.State = LootState.Claimed;
        e.Owner = 99;
        Need(l.TryGet(e.Id, out var actual) && actual.State == LootState.Available && actual.Owner == 0);
        var snap = l.Snapshot();
        snap[0].Revision = 999;
        Need(l.TryGet(e.Id, out actual) && actual.Revision == 1);
    }

    public static void TestLedgerNativeRetirementPreventsRewardWithoutChangingBank(TestContext t)
    {
        var l = Ledger(123);
        var e = Spawn(l);
        Need(l.TryRetire(e.Id, e.Revision, out var retired) && retired.State == LootState.Retired && retired.Revision == e.Revision + 1 && retired.Owner == 0);
        Need(!l.TryReserve("late", e.Id, 1, retired.Revision, ClaimAction.PickUp, 0, 0, out _));
        Need(l.Balance == 123 && l.WalletRevision == 0 && l.RequestCount == 0 && l.Expire(long.MaxValue) == 0);
        retired.State = LootState.Available;
        Need(l.TryGet(e.Id, out var actual) && actual.State == LootState.Retired);
        Need(l.BeginWorld(2));
    }

    public static void TestLedgerRetirementDuplicateOnlyReplaysOriginalExpectedRevision(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        Need(l.TryRetire(e.Id, 1, out var first));
        Need(l.TryRetire(e.Id, 1, out var duplicate) && duplicate.Revision == first.Revision);
        foreach (long revision in new[]
        {
            long.MinValue,
            -1L,
            0L,
            2L,
            3L,
            long.MaxValue
        }

        )
            Need(!l.TryRetire(e.Id, revision, out _));
        Need(l.TryGet(e.Id, out var actual) && actual.Revision == 2 && actual.State == LootState.Retired);
        Need(l.TrySpawn("drop1", e.Kind, PayloadHash, out var replay) && replay.Id == e.Id && replay.State == LootState.Retired);
    }

    public static void TestLedgerStaleRetirementCannotConsumeARenewedNativeLease(TestContext t)
    {
        var l = Ledger(100);
        var e = Spawn(l);
        var old = Reserve(l, e, "old", 1, ClaimAction.Buy, 80);
        Need(!l.TryRetire(e.Id, e.Revision, out _));
        Need(l.TryGet(e.Id, out var reserved) && !l.TryRetire(e.Id, reserved.Revision, out _));
        Need(l.Abort(e.Id, old.Lease, true, out _));
        Need(l.TryGet(e.Id, out var available));
        Need(!l.TryRetire(e.Id, e.Revision, out _));
        var renewed = Reserve(l, available, "new", 2, ClaimAction.Buy, 100);
        Need(!l.TryRetire(e.Id, available.Revision, out _) && l.MarkNativeStarted(e.Id, renewed.Lease));
        Need(l.Commit(e.Id, renewed.Lease, 0, out _));
        Need(l.Balance == 0 && l.WalletRevision == 1);
    }

    public static void TestLedgerRetirementAndFirstClaimRaceHasOneWinner(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        bool retired = false, reserved = false;
        LootLedger.Receipt? receipt = null;
        Parallel.Invoke(() => retired = l.TryRetire(e.Id, 1, out _), () => reserved = l.TryReserve("race", e.Id, 1, 1, ClaimAction.PickUp, 0, 0, out receipt));
        Need(retired != reserved);
        if (reserved)
        {
            Need(receipt != null);
            Need(l.MarkNativeStarted(e.Id, receipt.Lease) && l.Commit(e.Id, receipt.Lease, 100, out _));
            Need(l.Balance == 100);
        }
        else
            Need(l.Balance == 0 && l.RequestCount == 0);
    }

    public static void TestLedgerRetirementRefusesUncertainNativeEffectsAndClaimedRewards(TestContext t)
    {
        var l = Ledger();
        var a = Spawn(l, "a");
        var b = Spawn(l, "b");
        var qa = Reserve(l, a, "a");
        var qb = Reserve(l, b, "b");
        Need(l.MarkNativeStarted(a.Id, qa.Lease) && l.MarkNativeStarted(b.Id, qb.Lease));
        Need(l.Abort(a.Id, qa.Lease, false, out _) && l.Commit(b.Id, qb.Lease, 100, out _));
        Need(l.TryGet(a.Id, out a) && l.TryGet(b.Id, out b));
        Need(!l.TryRetire(a.Id, a.Revision, out _) && !l.TryRetire(b.Id, b.Revision, out _));
        Need(!l.BeginWorld(2) && l.Balance == 100);
    }

    public static void TestLedgerRetirementAfterProvedNoEffectUsesCurrentRevision(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        var q = Reserve(l, e);
        Need(l.MarkNativeStarted(e.Id, q.Lease) && l.Abort(e.Id, q.Lease, true, out _));
        Need(l.TryGet(e.Id, out var restored));
        Need(l.TryRetire(e.Id, restored.Revision, out var retired));
        Need(!l.MarkNativeStarted(e.Id, q.Lease) && !l.Commit(e.Id, q.Lease, 100, out _));
        Need(retired.State == LootState.Retired && l.Balance == 0);
        Need(!l.TryRetire(null, 1, out _) && !l.TryRetire("missing", 1, out _));
    }

    public static void TestLedgerRaceGivesOneFirstClaimant(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        bool a = false, b = false;
        LootLedger.Receipt? ar = null, br = null;
        Parallel.Invoke(() => a = l.TryReserve("r1", e.Id, 1, 1, ClaimAction.PickUp, 0, 0, out ar), () => b = l.TryReserve("r2", e.Id, 2, 1, ClaimAction.PickUp, 0, 0, out br));
        Need(a != b && l.RequestCount == 1);
        var win = a ? ar : br;
        Need(win != null);
        Need(l.MarkNativeStarted(e.Id, win.Lease));
        Need(!l.MarkNativeStarted(e.Id, win.Lease));
        Need(l.Commit(e.Id, win.Lease, 0, out _));
        Need(l.TryGet(e.Id, out var result) && result.State == LootState.Claimed && result.Owner == (a ? 1 : 2));
    }

    public static void TestLedgerDuplicateRequestBindsActionPriceRevisionClaimantAndLoot(TestContext t)
    {
        var l = Ledger(100);
        var a = Spawn(l);
        var b = Spawn(l, "drop2");
        var q = Reserve(l, a, "same", 1, ClaimAction.Buy, 50);
        Need(l.TryReserve("same", a.Id, 1, 1, ClaimAction.Buy, 50, 100, out var again) && again.Lease == q.Lease);
        Need(!l.TryReserve("same", a.Id, 2, 1, ClaimAction.Buy, 50, 100, out _));
        Need(!l.TryReserve("same", b.Id, 1, 1, ClaimAction.Buy, 50, 100, out _));
        Need(!l.TryReserve("same", a.Id, 1, 1, ClaimAction.Recycle, 0, 100, out _));
        Need(!l.TryReserve("same", a.Id, 1, 1, ClaimAction.Buy, 0, 100, out _));
        Need(!l.TryReserve("same", a.Id, 1, 2, ClaimAction.Buy, 50, 100, out _));
    }

    public static void TestLedgerRepeatedConcurrentCommitCreditsBankOnce(TestContext t)
    {
        var l = Ledger(20);
        var e = Spawn(l, "gold", LootKind.Gold);
        var q = Reserve(l, e);
        Need(l.MarkNativeStarted(e.Id, q.Lease));
        bool a = false, b = false;
        Parallel.Invoke(() => a = l.Commit(e.Id, q.Lease, 100, out _), () => b = l.Commit(e.Id, q.Lease, 100, out _));
        Need(a && b && l.Balance == 120 && l.WalletRevision == 1);
        Need(!l.Commit(e.Id, q.Lease, 200, out _));
        Need(l.Balance == 120 && l.WalletRevision == 1);
    }

    public static void TestLedgerBankReservesCannotOverspendUnderRace(TestContext t)
    {
        var l = Ledger(100);
        var a = Spawn(l, "shop1");
        var b = Spawn(l, "shop2");
        bool x = false, y = false;
        LootLedger.Receipt? xr = null, yr = null;
        Parallel.Invoke(() => x = l.TryReserve("buy1", a.Id, 1, 1, ClaimAction.Buy, 80, 0, out xr), () => y = l.TryReserve("buy2", b.Id, 2, 1, ClaimAction.Buy, 80, 0, out yr));
        Need(x != y && l.Balance == 100);
        var e = x ? a : b;
        var q = x ? xr : yr;
        Need(q != null);
        Need(l.MarkNativeStarted(e.Id, q.Lease) && l.Commit(e.Id, q.Lease, 0, out _));
        Need(l.Balance == 20 && l.WalletRevision == 1);
    }

    public static void TestCumulativeCreditDuplicateAndReorderedTotalsHaveNoRepeatedAward(TestContext t)
    {
        var l = Ledger(7);
        Need(l.CreditCumulative(1, 100, out var money, out var revision) && money == 107 && revision == 1);
        foreach (long total in new[]
        {
            100L,
            99L,
            0L,
            50L,
            100L
        }

        )
            Need(l.CreditCumulative(1, total, out money, out revision) && money == 107 && revision == 1);
        Need(l.CreditCursor(1) == 100 && l.CreditCursor(2) == 0 && l.RequestCount == 0);
        Need(l.CreditCumulative(1, 125, out money, out revision) && money == 132 && revision == 2);
    }

    public static void TestCumulativeCreditZeroAndInvalidStreamsCannotReviseTheBank(TestContext t)
    {
        var l = Ledger(20);
        Need(l.CreditCumulative(1, 0, out var money, out var revision) && money == 20 && revision == 0);
        foreach (int member in new[]
        {
            int.MinValue,
            -1,
            0,
            3,
            int.MaxValue
        }

        )
            Need(!l.CreditCumulative(member, 100, out _, out _));
        Need(!l.CreditCumulative(1, -1, out _, out _) && !l.CreditCumulative(2, long.MinValue, out _, out _));
        Need(l.Balance == 20 && l.WalletRevision == 0 && l.CreditCursor(1) == 0 && l.CreditCursor(2) == 0);
    }

    public static void TestCumulativeCreditConcurrentDuplicateStreamAdvancesOnce(TestContext t)
    {
        var l = Ledger();
        Parallel.For(0, 32, iteration => Need(l.CreditCumulative(1, 100, out _, out _)));
        Need(l.Balance == 100 && l.WalletRevision == 1 && l.CreditCursor(1) == 100);
    }

    public static void TestCumulativeCreditTwoMemberStreamsRemainIndependentUnderReorder(TestContext t)
    {
        var l = Ledger();
        Parallel.For(0, 1000, i =>
        {
            Need(l.CreditCumulative(1, i + 1, out _, out _));
            Need(l.CreditCumulative(2, (i + 1) * 2, out _, out _));
        });
        Need(l.CreditCumulative(1, 1000, out _, out _) && l.CreditCumulative(2, 2000, out _, out _));
        Need(l.Balance == 3000 && l.CreditCursor(1) == 1000 && l.CreditCursor(2) == 2000 && l.RequestCount == 0);
        Need(l.CreditCumulative(1, 500, out _, out _) && l.CreditCumulative(2, 1000, out _, out _));
        Need(l.Balance == 3000);
    }

    public static void TestCumulativeCreditCannotSpendFundsHeldByANativePurchase(TestContext t)
    {
        var l = Ledger(100);
        var a = Spawn(l, "a");
        var b = Spawn(l, "b");
        var first = Reserve(l, a, "first", 1, ClaimAction.Buy, 80);
        Need(l.CreditCumulative(2, 30, out var balance, out _) && balance == 130);
        Need(!l.TryReserve("over", b.Id, 2, 1, ClaimAction.Buy, 51, 0, out _));
        var second = Reserve(l, b, "second", 2, ClaimAction.Buy, 50);
        Need(l.MarkNativeStarted(a.Id, first.Lease) && l.Commit(a.Id, first.Lease, 0, out _));
        Need(l.MarkNativeStarted(b.Id, second.Lease) && l.Commit(b.Id, second.Lease, 0, out _));
        Need(l.Balance == 0 && l.WalletRevision == 3 && l.CreditCursor(2) == 30);
    }

    public static void TestCumulativeOverflowRefusesAtomicallyAndCanRetryAfterASpend(TestContext t)
    {
        var l = Ledger(10);
        Need(!l.CreditCumulative(1, long.MaxValue, out _, out _) && l.CreditCursor(1) == 0);
        Need(l.CreditCumulative(1, LootLedger.MaxMoney - 10, out _, out _));
        Need(!l.CreditCumulative(1, LootLedger.MaxMoney, out var money, out var revision) && money == LootLedger.MaxMoney && revision == 1 && l.CreditCursor(1) == LootLedger.MaxMoney - 10);
        var e = Spawn(l);
        var q = Reserve(l, e, "buy", 1, ClaimAction.Buy, 20);
        Need(l.MarkNativeStarted(e.Id, q.Lease) && l.Commit(e.Id, q.Lease, 0, out _));
        Need(l.CreditCumulative(1, LootLedger.MaxMoney, out money, out revision) && money == LootLedger.MaxMoney - 10 && revision == 3);
    }

    public static void TestCumulativeCursorsSurviveWorldChangesAndResetOnlyForANewRun(TestContext t)
    {
        var l = Ledger();
        Need(l.CreditCumulative(1, 100, out _, out _) && l.CreditCumulative(2, 20, out _, out _) && l.BeginWorld(2));
        Need(l.CreditCumulative(1, 100, out var money, out var revision) && money == 120 && revision == 2);
        Need(l.CreditCursor(1) == 100 && l.CreditCursor(2) == 20);
        Need(l.CreditCumulative(1, 110, out money, out revision) && money == 130 && revision == 3);
        var next = new LootLedger("fedcba9876543210fedcba9876543210");
        Need(next.BeginWorld(1) && next.CreditCursor(1) == 0 && next.CreditCumulative(1, 100, out money, out revision) && money == 100 && revision == 1);
    }

    public static void TestLedgerCommitRequiresNativeStartAndExactLease(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        var q = Reserve(l, e);
        Need(!l.Commit(e.Id, q.Lease, 100, out _));
        Need(!l.MarkNativeStarted(e.Id, "wrong") && !l.Commit(e.Id, "wrong", 100, out _));
        Need(l.Balance == 0 && l.WalletRevision == 0);
    }

    public static void TestLedgerUnknownNativeResultBlocksNewOwnershipUntilExactLateEvidence(TestContext t)
    {
        var l = Ledger(100);
        var e = Spawn(l);
        var q = Reserve(l, e, "r1", 1, ClaimAction.Buy, 40);
        Need(l.MarkNativeStarted(e.Id, q.Lease));
        Need(l.Abort(e.Id, q.Lease, false, out var receipt) && receipt.Status == "UNCERTAIN");
        Need(l.TryGet(e.Id, out var uncertain) && uncertain.State == LootState.Quarantined);
        Need(!l.TryReserve("r2", e.Id, 2, uncertain.Revision, ClaimAction.PickUp, 0, 1, out _));
        Need(!l.MarkNativeStarted(e.Id, q.Lease) && !l.Commit(e.Id, "wrong", 0, out _) && !l.BeginWorld(2) && l.Expire(long.MaxValue) == 0);
        Need(l.Balance == 100);
    }

    public static void TestNativePendingUIRequiresTheExactStartedLease(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        Need(!l.KeepNativePending(e.Id, "missing"));
        var q = Reserve(l, e);
        Need(!l.KeepNativePending(e.Id, q.Lease) && !l.KeepNativePending(e.Id, "wrong"));
        Need(l.MarkNativeStarted(e.Id, q.Lease));
        Need(!l.KeepNativePending(e.Id, "wrong") && l.KeepNativePending(e.Id, q.Lease));
        Need(l.TryGet(e.Id, out var before));
        Need(l.KeepNativePending(e.Id, q.Lease) && l.TryGet(e.Id, out var after) && after.Revision == before.Revision);
        Need(l.RequestCount == 1 && l.Balance == 0 && l.WalletRevision == 0);
    }

    public static void TestNativePendingUISurvivesLongThoughtWithoutHeartbeatOrNewLease(TestContext t)
    {
        var l = Ledger(100);
        var e = Spawn(l);
        var q = Reserve(l, e, "choice", 1, ClaimAction.Buy, 80);
        Need(l.MarkNativeStarted(e.Id, q.Lease) && l.KeepNativePending(e.Id, q.Lease));
        foreach (long time in new[]
        {
            30000L,
            600000L,
            3600000L,
            long.MaxValue - 1
        }

        )
            Need(l.Expire(time) == 0);
        Need(l.TryGet(e.Id, out var current) && current.State == LootState.Reserved && current.Owner == 1);
        Need(!l.BeginWorld(2) && !l.TryReserve("other", e.Id, 2, current.Revision, ClaimAction.PickUp, 0, 0, out _));
        Need(l.Commit(e.Id, q.Lease, 0, out _) && l.Balance == 20 && l.WalletRevision == 1);
    }

    public static void TestNativePendingUIExemptionDoesNotExtendAnotherLease(TestContext t)
    {
        var l = Ledger();
        var a = Spawn(l, "a");
        var b = Spawn(l, "b");
        var qa = Reserve(l, a, "a");
        var qb = Reserve(l, b, "b");
        Need(l.MarkNativeStarted(a.Id, qa.Lease) && l.MarkNativeStarted(b.Id, qb.Lease) && l.KeepNativePending(a.Id, qa.Lease));
        Need(l.Expire(120000) == 1);
        Need(l.TryGet(a.Id, out var pending) && pending.State == LootState.Reserved);
        Need(l.TryGet(b.Id, out var expired) && expired.State == LootState.Quarantined);
    }

    public static void TestQuarantineReleasesOnlyOneLiveSlot(TestContext t)
    {
        foreach (bool commit in new[]{true,false})
        {
            var l = Ledger();
            var first = Spawn(l);
            var q = Reserve(l, first);
            Need(l.MarkNativeStarted(first.Id, q.Lease));
            Need(l.Abort(first.Id, q.Lease, false, out var held));
            Need(l.Abort(first.Id, q.Lease, false, out _));
            Need(!l.TryReserve("again", first.Id, 1, held.Revision, ClaimAction.PickUp, 0, 0, out _));
            for (int i=0; i<LootWire.OutstandingClaims; i++)
                Reserve(l, Spawn(l, "live"+i), "claim"+i);
            if (commit) Need(l.Commit(first.Id, q.Lease, 0, out _));
            else Need(l.Abort(first.Id, q.Lease, true, out _));
            var extra = Spawn(l, "extra");
            Need(!l.TryReserve("extra", extra.Id, 1, extra.Revision, ClaimAction.PickUp, 0, 0, out _));
        }
    }

    public static void TestDisconnectQuarantineRetainsHeldPurchaseFundsUntilObservedLateCommit(TestContext t)
    {
        var l = Ledger(100);
        var e = Spawn(l);
        var other = Spawn(l, "other");
        var q = Reserve(l, e, "choice", 1, ClaimAction.Buy, 80);
        Need(l.MarkNativeStarted(e.Id, q.Lease) && l.KeepNativePending(e.Id, q.Lease) && l.Abort(e.Id, q.Lease, false, out _));
        Need(!l.KeepNativePending(e.Id, q.Lease));
        Need(!l.TryReserve("overspend", other.Id, 2, 1, ClaimAction.Buy, 21, 0, out _));
        Need(!l.Commit(e.Id, "different", 5, out _) && l.Balance == 100);
        Need(l.Commit(e.Id, q.Lease, 5, out var done) && done.Status == "COMMITTED" && l.Balance == 25);
        Need(!l.Commit(e.Id, q.Lease, 6, out _));
        var next = Reserve(l, other, "after", 2, ClaimAction.Buy, 25);
        Need(l.MarkNativeStarted(other.Id, next.Lease) && l.Commit(other.Id, next.Lease, 0, out _) && l.Balance == 0);
    }

    public static void TestConcurrentExactLateCommitResolvesQuarantineOnceWithoutNativeRestart(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        var q = Reserve(l, e);
        Need(l.MarkNativeStarted(e.Id, q.Lease) && l.Abort(e.Id, q.Lease, false, out _));
        Need(!l.MarkNativeStarted(e.Id, q.Lease));
        Parallel.For(0, 32, iteration => Need(l.Commit(e.Id, q.Lease, 100, out _)));
        Need(l.Balance == 100 && l.WalletRevision == 1 && l.RequestCount == 1);
        Need(l.TryGet(e.Id, out var final) && final.State == LootState.Claimed && final.Owner == 1);
        Need(!l.KeepNativePending(e.Id, q.Lease) && l.BeginWorld(2));
    }

    public static void TestConfirmedNoEffectRevokedLeaseCannotLaterClaimOrBecomePending(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        var q = Reserve(l, e);
        Need(l.MarkNativeStarted(e.Id, q.Lease) && l.KeepNativePending(e.Id, q.Lease) && l.Abort(e.Id, q.Lease, true, out _));
        Need(l.TryGet(e.Id, out e));
        var replacement = Reserve(l, e, "replacement", 2);
        Need(!l.KeepNativePending(e.Id, q.Lease) && !l.Commit(e.Id, q.Lease, 100, out _));
        Need(l.MarkNativeStarted(e.Id, replacement.Lease) && l.Commit(e.Id, replacement.Lease, 100, out _) && l.Balance == 100);
    }

    public static void TestLateProvenCancellationReleasesHeldBankExactlyOnce(TestContext t)
    {
        var l = Ledger(100);
        var a = Spawn(l, "a");
        var b = Spawn(l, "b");
        var q = Reserve(l, a, "choice", 1, ClaimAction.Buy, 80);
        Need(l.MarkNativeStarted(a.Id, q.Lease) && l.KeepNativePending(a.Id, q.Lease));
        Need(l.Abort(a.Id, q.Lease, false, out var uncertain));
        Need(l.Abort(a.Id, q.Lease, false, out var duplicate) && duplicate.Revision == uncertain.Revision);
        Need(!l.TryReserve("held", b.Id, 2, 1, ClaimAction.Buy, 100, 0, out _));
        Need(l.Abort(a.Id, q.Lease, true, out var cancelled) && cancelled.Status == "ABORTED");
        Need(l.Abort(a.Id, q.Lease, true, out duplicate) && duplicate.Revision == cancelled.Revision);
        var purchase = Reserve(l, b, "reused", 2, ClaimAction.Buy, 100);
        Need(l.MarkNativeStarted(b.Id, purchase.Lease) && l.Commit(b.Id, purchase.Lease, 0, out _) && l.Balance == 0 && l.WalletRevision == 1);
    }

    public static void TestLateCancellationCannotRevokeAReplacementNativeLease(TestContext t)
    {
        var l = Ledger(100);
        var e = Spawn(l);
        var old = Reserve(l, e, "old", 1, ClaimAction.Buy, 80);
        Need(l.MarkNativeStarted(e.Id, old.Lease) && l.Abort(e.Id, old.Lease, false, out _) && l.Abort(e.Id, old.Lease, true, out _));
        Need(l.TryGet(e.Id, out e));
        var next = Reserve(l, e, "next", 2, ClaimAction.Buy, 100);
        Need(!l.Abort(e.Id, old.Lease, true, out _) && !l.Abort(e.Id, old.Lease, false, out _));
        Need(l.MarkNativeStarted(e.Id, next.Lease) && l.Commit(e.Id, next.Lease, 0, out _) && l.Balance == 0);
    }

    public static void TestClaimedNativeOutcomeCannotBeCancelledAfterPayment(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        var q = Reserve(l, e);
        Need(l.MarkNativeStarted(e.Id, q.Lease));
        Need(l.Commit(e.Id, q.Lease, 100, out var paid));
        Need(!l.Abort(e.Id, q.Lease, true, out _) && !l.Abort(e.Id, q.Lease, false, out _));
        Need(l.TryGet(e.Id, out var current) && current.State == LootState.Claimed && current.Revision == paid.Revision);
        Need(l.Balance == 100 && l.WalletRevision == 1);
    }

    public static void TestQuarantineCancellationNeedsExactLeaseAndAffirmativeNoEffectEvidence(TestContext t)
    {
        var l = Ledger(100);
        var e = Spawn(l);
        var q = Reserve(l, e, "choice", 1, ClaimAction.Buy, 100);
        Need(l.MarkNativeStarted(e.Id, q.Lease));
        Need(l.Abort(e.Id, q.Lease, false, out var first));
        Need(!l.Abort(e.Id, "different", true, out _));
        Need(l.Abort(e.Id, q.Lease, false, out var repeat) && repeat.Status == "UNCERTAIN" && repeat.Revision == first.Revision);
        Need(l.TryGet(e.Id, out e) && e.State == LootState.Quarantined && !l.BeginWorld(2));
        Need(l.Abort(e.Id, q.Lease, true, out _) && l.Balance == 100 && l.BeginWorld(2));
    }

    public static void TestLedgerConfirmedNoEffectAbortReleasesFunds(TestContext t)
    {
        var l = Ledger(100);
        var e = Spawn(l);
        var q = Reserve(l, e, "r1", 1, ClaimAction.Buy, 80);
        Need(l.MarkNativeStarted(e.Id, q.Lease) && l.Abort(e.Id, q.Lease, true, out _));
        Need(l.TryGet(e.Id, out var again) && again.State == LootState.Available);
        var q2 = Reserve(l, again, "r2", 2, ClaimAction.Buy, 100);
        Need(q2.Lease != q.Lease && !l.Commit(e.Id, q.Lease, 0, out _));
        Need(!l.TryReserve("r1", e.Id, 1, 1, ClaimAction.Buy, 80, 1, out _));
    }

    public static void TestLedgerExpiryBeforeNativeReleasesButAfterNativeQuarantines(TestContext t)
    {
        var l = Ledger();
        var a = Spawn(l, "a");
        var b = Spawn(l, "b");
        var qa = Reserve(l, a, "a");
        var qb = Reserve(l, b, "b");
        Need(l.MarkNativeStarted(b.Id, qb.Lease));
        Need(l.Expire(29999) == 0 && l.Expire(30000) == 2 && l.Expire(30001) == 0);
        Need(l.TryGet(a.Id, out a) && a.State == LootState.Available);
        Need(l.TryGet(b.Id, out b) && b.State == LootState.Quarantined);
    }

    public static void TestLedgerBalanceOverflowIsRejectedWithoutMutation(TestContext t)
    {
        var l = Ledger(LootLedger.MaxMoney);
        var e = Spawn(l, "gold", LootKind.Gold);
        var q = Reserve(l, e);
        Need(l.MarkNativeStarted(e.Id, q.Lease));
        Need(!l.Commit(e.Id, q.Lease, 1, out _));
        Need(l.Balance == LootLedger.MaxMoney && l.WalletRevision == 0);
        Need(l.Abort(e.Id, q.Lease, false, out var uncertain) && uncertain.Status == "UNCERTAIN");
    }

    public static void TestLedgerWorldFenceRejectsOldIdsAndUnresolvedLeases(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        var q = Reserve(l, e);
        Need(!l.BeginWorld(2));
        Need(l.MarkNativeStarted(e.Id, q.Lease) && l.Commit(e.Id, q.Lease, 0, out _));
        Need(l.BeginWorld(2) && !l.BeginWorld(2) && l.Count == 0 && l.RequestCount == 0);
        var next = Spawn(l);
        Need(next.Id != e.Id && !l.TryGet(e.Id, out _));
        Need(!l.TryReserve("old", e.Id, 1, 1, ClaimAction.PickUp, 0, 0, out _));
    }

    public static void TestLedgerMalformedInputsAndDeadlineOverflowRejected(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        foreach (var id in new[]
        {
            null,
            "",
            "UPPER",
            "bad key",
            new string ('a', 97)
        }

        )
            Need(!l.TryReserve(id, e.Id, 1, 1, ClaimAction.PickUp, 0, 0, out _));
        Need(!l.TryReserve("ok", e.Id, 0, 1, ClaimAction.PickUp, 0, 0, out _));
        Need(!l.TryReserve("ok", e.Id, 1, 1, ClaimAction.PickUp, 1, 0, out _));
        Need(!l.TryReserve("ok", e.Id, 1, 1, (ClaimAction)100, 0, 0, out _));
        Need(!l.TryReserve("ok", e.Id, 1, 1, ClaimAction.PickUp, 0, long.MaxValue, out _));
        Need(l.RequestCount == 0 && l.TryGet(e.Id, out var unchanged) && unchanged.State == LootState.Available);
    }

    public static void TestLedgerWorldEntryBoundIsExact(TestContext t)
    {
        var l = Ledger();
        for (int i = 0; i < LootLedger.MaxWorldEntries; i++)
            Need(l.TrySpawn("s" + i, LootKind.Equipment, PayloadHash, out _));
        Need(l.Count == LootLedger.MaxWorldEntries && !l.TrySpawn("overflow", LootKind.Equipment, PayloadHash, out _));
        Need(l.TrySpawn("s0", LootKind.Equipment, PayloadHash, out _) && l.Count == LootLedger.MaxWorldEntries);
    }

    public static void TestLedgerRequestHistoryBoundFailsClosed(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l);
        for (int i = 0; i < LootLedger.MaxWorldRequests; i++)
        {
            Need(l.TryGet(e.Id, out e));
            var q = Reserve(l, e, "r" + i);
            Need(l.Abort(e.Id, q.Lease, true, out _));
        }

        Need(l.RequestCount == LootLedger.MaxWorldRequests && l.TryGet(e.Id, out e));
        Need(!l.TryReserve("overflow", e.Id, 1, e.Revision, ClaimAction.PickUp, 0, 0, out _));
    }
}
