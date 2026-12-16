// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.SharedLootAssertions;

namespace TwinCells.Tests.Offline;

public static class SharedLootLedgerKeyTests
{
    const string Run = "0123456789abcdef0123456789abcdef";
    static readonly string Hash = new('a', 64);
    static LootLedger Ledger(int first = 1, int second = 0)
    {
        var l = new LootLedger(Run, 17);
        Need(l.BeginWorld(1));
        Need(l.InitializeKeys(new Dictionary<string, int> { { "PrisonKey", first }, { "BossKey", second } }));
        return l;
    }

    static LootLedger.Entry Spawn(LootLedger l, string source, LootKind kind = LootKind.Door)
    {
        Need(l.TrySpawn(source, kind, Hash, out var e));
        return e;
    }

    static LootLedger.Receipt Reserve(LootLedger l, LootLedger.Entry e, string request, string key = "PrisonKey", int count = 1, int member = 1)
    {
        Need(l.TryReserveKey(request, e.Id, member, e.Revision, key, count, 0, out var q));
        return q;
    }

    static LootLedger.Entry CommitKey(LootLedger l, string source)
    {
        var e = Spawn(l, source, LootKind.Key);
        Need(l.TryReserve(source, e.Id, 1, e.Revision, ClaimAction.PickUp, 0, 0, out var q));
        Need(l.MarkNativeStarted(e.Id, q.Lease) && l.Commit(e.Id, q.Lease, 0, out _));
        return e;
    }

    static LootLedger.Checkpoint Checkpoint()
    {
        var l = Ledger(2, 3);
        var key = CommitKey(l, "key");
        Need(l.CreditKey(key.Id, "PrisonKey", 2));
        var door = Spawn(l, "door");
        var q = Reserve(l, door, "door");
        Need(l.MarkNativeStarted(door.Id, q.Lease) && l.Commit(door.Id, q.Lease, 0, out _));
        var cancel = Spawn(l, "cancel");
        q = Reserve(l, cancel, "cancel");
        Need(l.MarkNativeStarted(cancel.Id, q.Lease) && l.Abort(cancel.Id, q.Lease, true, out _));
        Need(l.CreditCumulative(1, 20, out _, out _) && l.CreditCumulative(2, 30, out _, out _));
        Need(l.TryCheckpoint(out var state));
        return state;
    }

    public static void TestKeyInitializationIsAtomicValidatedAndOneTime(TestContext t)
    {
        foreach (var invalid in new Dictionary<string, int>? []
        {
            null,
            new()
            {
                {
                    "good",
                    1
                },
                {
                    "bad-key",
                    1
                }
            },
            new()
            {
                {
                    "good",
                    -1
                }
            },
            new()
            {
                {
                    "good",
                    LootLedger.MaxKeyCount + 1
                }
            },
            Enumerable.Range(0, 129).ToDictionary(n => "Key" + n, n => 1)
        }

        )
        {
            var l = new LootLedger(Run);
            Need(l.BeginWorld(1));
            Need(!l.InitializeKeys(invalid) && !l.KeysInitialized && l.KeySnapshot().Count == 0 && l.KeyRevision == 0);
            Need(l.InitializeKeys(new Dictionary<string, int> { { "A", 0 } }));
            Need(!l.InitializeKeys(new Dictionary<string, int> { { "B", 9 } }) && l.KeyBalance("A") == 0 && l.KeyBalance("B") == 0);
        }
    }

    public static void TestKeyCreditRequiresACommittedKeyOccurrenceAndBindsDuplicatePayload(TestContext t)
    {
        var l = Ledger(0);
        var key = Spawn(l, "key", LootKind.Key);
        Need(!l.CreditKey(key.Id, "PrisonKey", 1));
        Need(l.TryReserve("key", key.Id, 1, 1, ClaimAction.PickUp, 0, 0, out var q));
        Need(!l.CreditKey(key.Id, "PrisonKey", 1));
        Need(l.MarkNativeStarted(key.Id, q.Lease) && l.Commit(key.Id, q.Lease, 0, out _));
        Parallel.For(0, 32, n => Need(l.CreditKey(key.Id, "PrisonKey", 2)));
        Need(l.KeyBalance("PrisonKey") == 2 && l.KeyRevision == 1);
        Need(!l.CreditKey(key.Id, "BossKey", 2) && !l.CreditKey(key.Id, "PrisonKey", 1));
        var equipment = Spawn(l, "equipment", LootKind.Equipment);
        Need(l.TryReserve("equipment", equipment.Id, 1, 1, ClaimAction.PickUp, 0, 0, out q));
        Need(l.MarkNativeStarted(equipment.Id, q.Lease) && l.Commit(equipment.Id, q.Lease, 0, out _));
        Need(!l.CreditKey(equipment.Id, "PrisonKey", 1));
        Need(l.Balance == 17 && l.WalletRevision == 0);
    }

    public static void TestTwoDoorsRacingForLastKeyReserveExactlyOneNativeAction(TestContext t)
    {
        for (int round = 0; round < 64; round++)
        {
            var l = Ledger();
            var a = Spawn(l, "a");
            var b = Spawn(l, "b");
            LootLedger.Receipt? qa = null, qb = null;
            bool wa = false, wb = false;
            Parallel.Invoke(() => wa = l.TryReserveKey("a", a.Id, 1, 1, "PrisonKey", 1, 0, out qa), () => wb = l.TryReserveKey("b", b.Id, 2, 1, "PrisonKey", 1, 0, out qb));
            Need(wa ^ wb);
            Need(l.RequestCount == 1 && l.KeyBalance("PrisonKey") == 1 && l.KeyRevision == 0);
            var winner = wa ? a : b;
            var q = wa ? qa : qb;
            Need(q != null);
            Need(l.MarkNativeStarted(winner.Id, q.Lease));
            Parallel.For(0, 16, n => Need(l.Commit(winner.Id, q.Lease, 0, out _)));
            Need(l.KeyBalance("PrisonKey") == 0 && l.KeyRevision == 1 && l.Balance == 17 && l.WalletRevision == 0);
        }
    }

    public static void TestDoorIdempotencyKeyCannotChangeKeyKindQuantityOrTransactionType(TestContext t)
    {
        var l = Ledger(3, 3);
        var e = Spawn(l, "door");
        var q = Reserve(l, e, "same");
        Need(l.TryReserveKey("same", e.Id, 1, 1, "PrisonKey", 1, 0, out var repeat) && repeat.Lease == q.Lease);
        Need(!l.TryReserveKey("same", e.Id, 1, 1, "BossKey", 1, 0, out _) && !l.TryReserveKey("same", e.Id, 1, 1, "PrisonKey", 2, 0, out _));
        Need(!l.TryReserve("same", e.Id, 1, 1, ClaimAction.PickUp, 0, 0, out _));
        Need(l.RequestCount == 1 && l.KeyBalance("PrisonKey") == 3);
    }

    public static void TestKeyKindsAndMultiKeyHoldsRemainIndependent(TestContext t)
    {
        var l = Ledger(2, 1);
        var a = Spawn(l, "a");
        var b = Spawn(l, "b");
        var c = Spawn(l, "c");
        var qa = Reserve(l, a, "a", "PrisonKey", 2);
        Need(!l.TryReserveKey("no", c.Id, 1, 1, "PrisonKey", 1, 0, out _));
        var qb = Reserve(l, b, "b", "BossKey", 1, 2);
        Need(l.MarkNativeStarted(a.Id, qa.Lease) && l.Commit(a.Id, qa.Lease, 0, out _));
        Need(l.MarkNativeStarted(b.Id, qb.Lease) && l.Commit(b.Id, qb.Lease, 0, out _));
        Need(l.KeyBalance("PrisonKey") == 0 && l.KeyBalance("BossKey") == 0 && l.KeyRevision == 2);
    }

    public static void TestUnknownDoorOutcomeHoldsLastKeyUntilExactLateCommitOnce(TestContext t)
    {
        var l = Ledger();
        var a = Spawn(l, "a");
        var b = Spawn(l, "b");
        var q = Reserve(l, a, "a");
        Need(l.MarkNativeStarted(a.Id, q.Lease) && l.KeepNativePending(a.Id, q.Lease));
        Need(l.Expire(3600000) == 0);
        Need(l.Abort(a.Id, q.Lease, false, out var uncertain));
        Need(l.Abort(a.Id, q.Lease, false, out var again) && again.Revision == uncertain.Revision);
        Need(!l.TryReserveKey("b", b.Id, 2, 1, "PrisonKey", 1, 0, out _) && !l.Commit(a.Id, "wrong", 0, out _) && !l.BeginWorld(2) && !l.TryCheckpoint(out _));
        Need(l.KeyBalance("PrisonKey") == 1 && l.KeyRevision == 0);
        Parallel.For(0, 32, n => Need(l.Commit(a.Id, q.Lease, 0, out _)));
        Need(l.KeyBalance("PrisonKey") == 0 && l.KeyRevision == 1);
        Need(!l.Abort(a.Id, q.Lease, true, out _));
    }

    public static void TestProvenLateDoorCancellationReleasesHeldKeyOnceForAnotherDoor(TestContext t)
    {
        var l = Ledger();
        var a = Spawn(l, "a");
        var b = Spawn(l, "b");
        var q = Reserve(l, a, "a");
        Need(l.MarkNativeStarted(a.Id, q.Lease) && l.Abort(a.Id, q.Lease, false, out _));
        Need(!l.Abort(a.Id, "wrong", true, out _));
        Need(!l.TryReserveKey("b", b.Id, 2, 1, "PrisonKey", 1, 0, out _));
        Need(l.Abort(a.Id, q.Lease, true, out var done));
        Need(l.Abort(a.Id, q.Lease, true, out var twice) && twice.Revision == done.Revision);
        var qb = Reserve(l, b, "b", "PrisonKey", 1, 2);
        Need(l.MarkNativeStarted(b.Id, qb.Lease) && l.Commit(b.Id, qb.Lease, 0, out _));
        Need(l.KeyBalance("PrisonKey") == 0 && l.KeyRevision == 1 && !l.Commit(a.Id, q.Lease, 0, out _));
    }

    public static void TestPreNativeDoorTimeoutReturnsKeyButStartedTimeoutQuarantinesIt(TestContext t)
    {
        foreach (bool started in new[]
        {
            false,
            true
        }

        )
        {
            var l = Ledger();
            var a = Spawn(l, "a");
            var b = Spawn(l, "b");
            var q = Reserve(l, a, "a");
            if (started)
                Need(l.MarkNativeStarted(a.Id, q.Lease));
            Need(l.Expire(30000) == 1 && l.Expire(30001) == 0);
            Need(l.TryReserveKey("b", b.Id, 2, 1, "PrisonKey", 1, 0, out _) != started);
            Need(l.KeyBalance("PrisonKey") == 1 && l.KeyRevision == 0);
        }
    }

    public static void TestInvalidDoorKeyDemandsNeverReserveOrdinaryLootOrMutateCounts(TestContext t)
    {
        var l = Ledger();
        var e = Spawn(l, "equipment", LootKind.Equipment);
        Need(!l.TryReserveKey("x", e.Id, 1, 1, "PrisonKey", 1, 0, out _));
        var door = Spawn(l, "door");
        foreach (string? key in new[]
        {
            null,
            "",
            "bad key",
            new string ('A', 97),
            "Missing"
        }

        )
            Need(!l.TryReserveKey("x", door.Id, 1, 1, key, 1, 0, out _));
        foreach (int n in new[]
        {
            int.MinValue,
            -1,
            0,
            2,
            int.MaxValue
        }

        )
            Need(!l.TryReserveKey("x", door.Id, 1, 1, "PrisonKey", n, 0, out _));
        Need(l.RequestCount == 0 && l.KeyBalance("PrisonKey") == 1 && l.KeyBalance("bad-key") == -1);
    }

    public static void TestOverflowingKeyCreditIsAtomicAndRemainsRetryableAfterADoorSpend(TestContext t)
    {
        var l = Ledger(LootLedger.MaxKeyCount);
        var key = CommitKey(l, "key");
        Need(!l.CreditKey(key.Id, "PrisonKey", 1) && l.KeyRevision == 0);
        var door = Spawn(l, "door");
        var q = Reserve(l, door, "door");
        Need(l.MarkNativeStarted(door.Id, q.Lease) && l.Commit(door.Id, q.Lease, 0, out _));
        Need(l.CreditKey(key.Id, "PrisonKey", 1) && l.CreditKey(key.Id, "PrisonKey", 1));
        Need(l.KeyBalance("PrisonKey") == LootLedger.MaxKeyCount && l.KeyRevision == 2);
    }

    public static void TestCheckpointWaitsUntilCommittedKeyCreditIsFullyRecorded(TestContext t)
    {
        var l = Ledger();
        var key = CommitKey(l, "key");
        Need(!l.TryCheckpoint(out _));
        Need(l.CreditKey(key.Id, "BossKey", 1) && l.TryCheckpoint(out _));
    }

    public static void TestRestoredKeyBalancesCreditReceiptsAndMoneyCursorsDoNotReplayRewards(TestContext t)
    {
        var saved = Checkpoint();
        Need(LootLedger.TryRestore(saved, out var l));
        Need(l.KeyBalance("PrisonKey") == 3 && l.KeyBalance("BossKey") == 3 && l.KeyRevision == 2 && l.Balance == 67 && l.CreditCursor(1) == 20 && l.CreditCursor(2) == 30);
        var key = saved.KeyCredits.Single();
        Need(l.CreditKey(key.Id, key.Kind, key.Count) && l.KeyRevision == 2 && l.KeyBalance("PrisonKey") == 3);
        var door = saved.Requests.Single(r => r.KeyKind != null && r.Status == "COMMITTED");
        Need(l.Commit(door.Id, door.Lease, 0, out _) && l.KeyBalance("PrisonKey") == 3 && l.KeyRevision == 2);
        var cancel = saved.Requests.Single(r => r.Status == "ABORTED");
        Need(l.Abort(cancel.Id, cancel.Lease, true, out _) && l.KeyBalance("PrisonKey") == 3);
        Need(l.BeginWorld(2) && l.KeyBalance("PrisonKey") == 3 && l.KeyRevision == 2 && l.CreditCursor(1) == 20);
        Need(!l.CreditKey(key.Id, key.Kind, key.Count));
        var fresh = new LootLedger("fedcba9876543210fedcba9876543210");
        Need(!fresh.KeysInitialized && fresh.KeySnapshot().Count == 0 && fresh.KeyRevision == 0);
    }

    public static void TestKeySnapshotsAndRestoredCheckpointResourceObjectsAreDetached(TestContext t)
    {
        var saved = Checkpoint();
        Need(LootLedger.TryRestore(saved, out var l));
        saved.Keys.Single(k => k.Kind == "PrisonKey").Count = 999;
        saved.KeyCredits[0].Count = 999;
        var copy = l.KeySnapshot();
        copy["PrisonKey"] = 998;
        Need(l.KeyBalance("PrisonKey") == 3 && l.KeyRevision == 2);
        Need(l.TryCheckpoint(out var again) && again.KeyCredits[0].Count == 2);
    }

    public static void TestCheckpointRejectsDuplicateMalformedOrIncompleteResourceState(TestContext t)
    {
        foreach (var edit in new Action<LootLedger.Checkpoint>[]
        {
            s => s.Keys[1].Kind = s.Keys[0].Kind,
            s => s.Keys[0].Count = -1,
            s => s.Keys[0].Count = LootLedger.MaxKeyCount + 1,
            s => s.Keys[0].Kind = "bad key",
            s => s.KeyRevision = -1,
            s => s.KeysInitialized = false,
            s => s.KeyCredits = Array.Empty<LootLedger.KeyCredit>(),
            s => s.KeyCredits = new[]
            {
                s.KeyCredits[0],
                s.KeyCredits[0]
            },
            s => s.KeyCredits[0].Count = 0,
            s => s.KeyCredits[0].Kind = "Missing",
            s => s.KeyCredits[0].Id = s.Entries.Single(e => e.Kind == LootKind.Door && e.State == LootState.Claimed).Id,
            s => s.Requests.Single(r => r.KeyKind != null && r.Status == "COMMITTED").KeyCount = 0,
            s => s.Requests.Single(r => r.KeyKind != null && r.Status == "COMMITTED").Action = ClaimAction.Buy
        }

        )
        {
            var saved = Checkpoint();
            edit(saved);
            Need(!LootLedger.TryRestore(saved, out _), "malformed key checkpoint accepted");
        }
    }

    public static void TestCheckpointKeyRevisionCannotPredateRetainedKeyCreditAndDoorCommits(TestContext t)
    {
        var saved = Checkpoint();
        saved.KeyRevision = 0;
        Need(!LootLedger.TryRestore(saved, out _), "zero key revision accepted despite two retained resource mutations");
    }
}
