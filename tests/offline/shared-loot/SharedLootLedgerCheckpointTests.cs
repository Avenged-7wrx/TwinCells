// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Linq;
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.SharedLootAssertions;

namespace TwinCells.Tests.Offline;

public static class SharedLootLedgerCheckpointTests
{
    const string Run = "0123456789abcdef0123456789abcdef";
    static readonly string Hash = new('a', 64);
    static LootLedger.Entry Spawn(LootLedger l, string source)
    {
        Need(l.TrySpawn(source, LootKind.Equipment, Hash, out var entry));
        return entry;
    }

    static LootLedger.Receipt Reserve(LootLedger l, LootLedger.Entry e, string request, int price = 0)
    {
        Need(l.TryReserve(request, e.Id, 1, e.Revision, price == 0 ? ClaimAction.PickUp : ClaimAction.Buy, price, 0, out var receipt));
        return receipt;
    }

    static LootLedger.Checkpoint Fixture()
    {
        var l = new LootLedger(Run, 100);
        Need(l.BeginWorld(1));
        Spawn(l, "available");
        var paid = Spawn(l, "paid");
        var q = Reserve(l, paid, "paid");
        Need(l.MarkNativeStarted(paid.Id, q.Lease) && l.Commit(paid.Id, q.Lease, 100, out _));
        var cancelled = Spawn(l, "cancelled");
        q = Reserve(l, cancelled, "cancelled", 80);
        Need(l.MarkNativeStarted(cancelled.Id, q.Lease) && l.Abort(cancelled.Id, q.Lease, true, out _));
        var retired = Spawn(l, "retired");
        Need(l.TryRetire(retired.Id, retired.Revision, out _));
        Need(l.CreditCumulative(1, 25, out _, out _) && l.CreditCumulative(2, 50, out _, out _));
        Need(l.TryCheckpoint(out var saved));
        return saved;
    }

    public static void TestCheckpointRestoresCommittedReceiptWithoutReplayingItsBankCredit(TestContext t)
    {
        var saved = Fixture();
        Need(LootLedger.TryRestore(saved, out var l));
        var paid = saved.Requests.Single(r => r.Status == "COMMITTED");
        Need(l.Commit(paid.Id, paid.Lease, 100, out var receipt) && receipt.Status == "COMMITTED");
        Need(l.Commit(paid.Id, paid.Lease, 100, out _) && !l.Commit(paid.Id, paid.Lease, 101, out _));
        Need(l.Balance == 275 && l.WalletRevision == 3 && !l.MarkNativeStarted(paid.Id, paid.Lease));
        Need(l.TryReserve(paid.Request, paid.Id, 1, paid.ExpectedRevision, paid.Action, paid.Price, 0, out receipt) && receipt.Status == "COMMITTED");
    }

    public static void TestCheckpointRestoresAbortedReceiptWithoutSpendingAgain(TestContext t)
    {
        var saved = Fixture();
        Need(LootLedger.TryRestore(saved, out var l));
        var old = saved.Requests.Single(r => r.Status == "ABORTED");
        Need(l.Abort(old.Id, old.Lease, false, out _) && !l.Commit(old.Id, old.Lease, 100, out _));
        Need(l.Balance == 275 && l.WalletRevision == 3);
        Need(l.TryGet(old.Id, out var entry));
        var next = Reserve(l, entry, "replacement", 275);
        Need(l.MarkNativeStarted(entry.Id, next.Lease) && l.Commit(entry.Id, next.Lease, 0, out _) && l.Balance == 0);
    }

    public static void TestCheckpointRetainsCumulativeCursorsAcrossRestoreAndNextWorld(TestContext t)
    {
        var saved = Fixture();
        Need(LootLedger.TryRestore(saved, out var l));
        Need(l.CreditCursor(1) == 25 && l.CreditCursor(2) == 50);
        Need(l.CreditCumulative(1, 20, out _, out _) && l.CreditCumulative(2, 50, out _, out _) && l.Balance == 275 && l.WalletRevision == 3);
        Need(l.BeginWorld(2) && l.CreditCumulative(2, 55, out _, out _) && l.Balance == 280 && l.WalletRevision == 4);
    }

    public static void TestCheckpointNewSourceIDsAndLeasesAdvancePastSavedHistory(TestContext t)
    {
        var saved = Fixture();
        Need(LootLedger.TryRestore(saved, out var l));
        Need(l.TrySpawn("available", LootKind.Equipment, Hash, out var prior) && prior.Id == saved.Sources.Single(s => s.Source == "available").Id);
        var added = Spawn(l, "new");
        Need(added.Id == Run + ":1:" + (saved.NextId + 1));
        var q = Reserve(l, added, "new");
        Need(q.Lease == Run + ":L" + (saved.NextLease + 1));
        Need(l.Abort(added.Id, q.Lease, true, out _) && l.BeginWorld(2));
        var next = Spawn(l, "nextworld");
        Need(next.Id == Run + ":2:" + (saved.NextId + 2));
    }

    public static void TestCheckpointObjectsAreDetachedFromRestoredLiveLedger(TestContext t)
    {
        var saved = Fixture();
        Need(LootLedger.TryRestore(saved, out var l));
        string id = saved.Entries[0].Id;
        saved.Entries[0].Hash = new string ('b', 64);
        saved.Credits[1] = 999;
        saved.Requests[0].Credit = 999;
        Need(l.TryGet(id, out var live) && live.PayloadHash == Hash && l.CreditCursor(1) == 25 && l.Balance == 275);
        Need(l.TryCheckpoint(out var again));
        again.Entries[0].Hash = "changed";
        Need(l.TryGet(id, out live) && live.PayloadHash == Hash);
    }

    public static void TestCheckpointRefusesReservedNativeDecisionsAndUnresolvedQuarantine(TestContext t)
    {
        foreach (int state in new[]
        {
            0,
            1,
            2
        }

        )
        {
            var l = new LootLedger(Run, 100);
            Need(l.BeginWorld(1));
            var e = Spawn(l, "pending");
            var q = Reserve(l, e, "pending");
            if (state > 0)
                Need(l.MarkNativeStarted(e.Id, q.Lease));
            if (state == 1)
                Need(l.KeepNativePending(e.Id, q.Lease));
            if (state == 2)
                Need(l.Abort(e.Id, q.Lease, false, out _));
            Need(!l.TryCheckpoint(out var bad) && bad == null);
        }
    }

    public static void TestCheckpointRejectsNullAndMalformedScalarBounds(TestContext t)
    {
        Need(!LootLedger.TryRestore(null, out _));
        foreach (var edit in new Action<LootLedger.Checkpoint>[]
        {
            s => s.Schema = 0,
            s => s.Run = "invalid",
            s => s.World = 0,
            s => s.Balance = -1,
            s => s.Balance = LootLedger.MaxMoney + 1,
            s => s.WalletRevision = -1,
            s => s.NextId = 0,
            s => s.NextLease = 0,
            s => s.Credits = new long[2],
            s => s.Credits[0] = 1,
            s => s.Credits[1] = -1
        }

        )
        {
            var saved = Fixture();
            edit(saved);
            Need(!LootLedger.TryRestore(saved, out _));
        }
    }

    public static void TestCheckpointRejectsDuplicateOccurrenceIDs(TestContext t)
    {
        var s = Fixture();
        s.Entries[1].Id = s.Entries[0].Id;
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsDuplicateSourceEventIdentities(TestContext t)
    {
        var s = Fixture();
        s.Sources[1].Source = s.Sources[0].Source;
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsMultipleSourcesClaimingTheSameOccurrence(TestContext t)
    {
        var s = Fixture();
        s.Sources[1].Id = s.Sources[0].Id;
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsASourcePointingOutsideSavedWorld(TestContext t)
    {
        var s = Fixture();
        s.Sources[0].Id = Run + ":2:1";
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsDuplicateRequestIdentities(TestContext t)
    {
        var s = Fixture();
        s.Requests[1].Request = s.Requests[0].Request;
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsADuplicatedNativeLease(TestContext t)
    {
        var s = Fixture();
        s.Requests[1].Lease = s.Requests[0].Lease;
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsAForeignLeaseAndOccurrence(TestContext t)
    {
        var s = Fixture();
        s.Requests[0].Lease = "fedcba9876543210fedcba9876543210:L1";
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsACurrentEntryWithoutMatchingReceiptLease(TestContext t)
    {
        var s = Fixture();
        s.Entries.Single(e => e.State == LootState.Claimed).Lease = Run + ":L2";
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsReservedEntriesImportedFromAPendingGame(TestContext t)
    {
        var s = Fixture();
        s.Entries[0].State = LootState.Reserved;
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsQuarantinedEntriesImportedAsResumable(TestContext t)
    {
        var s = Fixture();
        s.Entries[0].State = LootState.Quarantined;
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsUncertainNativeReceipts(TestContext t)
    {
        var s = Fixture();
        s.Requests[0].Status = "UNCERTAIN";
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsCancellationWithCreditedMoney(TestContext t)
    {
        var s = Fixture();
        s.Requests.Single(r => r.Status == "ABORTED").Credit = 1;
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsAnInconsistentTerminalOwner(TestContext t)
    {
        var s = Fixture();
        s.Entries.Single(e => e.State == LootState.Claimed).Owner = 2;
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsCurrentReceiptRevisionInconsistentWithTheEntry(TestContext t)
    {
        var s = Fixture();
        s.Entries.Single(e => e.State == LootState.Claimed).Revision++;
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }

    public static void TestCheckpointRejectsAbortedAvailableEntryWithAnInventedRevision(TestContext t)
    {
        var s = Fixture();
        s.Entries.Single(e => e.State == LootState.Available && e.Request != null).Revision++;
        Need(!LootLedger.TryRestore(s, out var invalid) && invalid == null, "malformed checkpoint accepted");
    }
}
