// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System.Collections.Generic;
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.SharedLootAssertions;

namespace TwinCells.Tests.Offline;

public static class SharedLootRequestRecoveryTests
{
    private const string Request = "client:1";
    private const string Run = "0123456789abcdef0123456789abcdef";
    private static readonly string Hash = new('a', 64);

    private static LootLedger Create(out LootLedger.Entry drop, LootKind kind = LootKind.Gold)
    {
        var ledger = new LootLedger(Run, openingBalance: 100);
        Need(ledger.BeginWorld(1));
        Need(ledger.TrySpawn("drop", kind, Hash, out var entry));
        drop = entry;
        return ledger;
    }

    private static LootLedger.Receipt Reserve(LootLedger ledger, LootLedger.Entry drop)
    {
        Need(ledger.TryReserve(Request, drop.Id, 2, drop.Revision, ClaimAction.PickUp, 0, 1, out var reserved));
        return reserved;
    }

    private static bool Recover(LootLedger ledger, LootLedger.Entry drop, long nowMs,
        out LootLedger.Receipt? receipt, out LootLedger.Entry? entry)
        => ledger.TryRecoverUnstarted(Request, drop.Id, 2, drop.Revision, ClaimAction.PickUp, 0, nowMs, out receipt, out entry);

    public static void TestUndeliveredClaimReservesOnceWhenRetried(TestContext t)
    {
        var ledger = Create(out var drop);
        Need(!Recover(ledger, drop, 2, out _, out _));
        var receipt = Reserve(ledger, drop);
        Need(Reserve(ledger, drop).Lease == receipt.Lease);
        Need(ledger.RequestCount == 1 && ledger.Balance == 100);
    }

    public static void TestLostGrantRenewsWindowOnTheSameLease(TestContext t)
    {
        var ledger = Create(out var drop);
        var grant = Reserve(ledger, drop);
        Need(ledger.MarkNativeStarted(drop.Id, grant.Lease));
        Need(Recover(ledger, drop, 20_000, out var recovered, out var entry));
        Need(recovered != null && recovered.Lease == grant.Lease && recovered.Revision == grant.Revision);
        Need(entry != null && entry.State == LootState.Reserved && ledger.RequestCount == 1);
        Need(ledger.Expire(49_999) == 0 && ledger.Expire(50_000) == 1);
    }

    public static void TestQuarantineSurvivesRecoveryUntilExactSettlement(TestContext t)
    {
        var ledger = Create(out var drop);
        var grant = Reserve(ledger, drop);
        Need(ledger.MarkNativeStarted(drop.Id, grant.Lease));
        Need(ledger.Abort(drop.Id, grant.Lease, false, out var uncertain));
        Need(Recover(ledger, drop, 2, out var recovered, out var entry));
        Need(recovered != null && recovered.Status == "UNCERTAIN" && recovered.Revision == uncertain.Revision);
        Need(entry != null && entry.State == LootState.Quarantined && ledger.Balance == 100);
        Need(!ledger.TryCheckpoint(out _) && !ledger.BeginWorld(2));
        Need(!ledger.Commit(drop.Id, "stale", 1, out _));
        Need(ledger.Commit(drop.Id, grant.Lease, 1, out _) && ledger.Commit(drop.Id, grant.Lease, 1, out _));
        Need(ledger.Balance == 101 && ledger.WalletRevision == 1 && ledger.TryCheckpoint(out _));
    }

    public static void TestRecoveryRequiresTheExactHeldRequest(TestContext t)
    {
        var ledger = Create(out var drop);
        Need(!Recover(ledger, drop, 2, out _, out _));
        var grant = Reserve(ledger, drop);
        Need(!Recover(ledger, drop, 2, out _, out _));
        Need(ledger.MarkNativeStarted(drop.Id, grant.Lease));
        Need(!ledger.TryRecoverUnstarted(Request, drop.Id, 1, 1, ClaimAction.PickUp, 0, 2, out _, out _));
        Need(!ledger.TryRecoverUnstarted(Request, drop.Id, 2, 2, ClaimAction.PickUp, 0, 2, out _, out _));
        Need(!ledger.TryRecoverUnstarted(Request, drop.Id, 2, 1, ClaimAction.Buy, 1, 2, out _, out _));
        Need(!ledger.TryRecoverUnstarted(Request, "other", 2, 1, ClaimAction.PickUp, 0, 2, out _, out _));
        Need(!Recover(ledger, drop, long.MaxValue, out _, out _));
        Need(ledger.Commit(drop.Id, grant.Lease, 1, out _));
        Need(!Recover(ledger, drop, 2, out _, out _));
    }

    public static void TestKeyClaimCannotUseGenericRecovery(TestContext t)
    {
        var ledger = Create(out var door, LootKind.Door);
        Need(ledger.InitializeKeys(new Dictionary<string, int> { ["PrisonKey"] = 1 }));
        Need(ledger.TryReserveKey(Request, door.Id, 2, door.Revision, "PrisonKey", 1, 1, out var grant));
        Need(ledger.MarkNativeStarted(door.Id, grant.Lease));
        Need(!Recover(ledger, door, 2, out _, out _));
        Need(ledger.KeyBalance("PrisonKey") == 1 && !ledger.TryCheckpoint(out _));
    }

    public static void TestRecoveredPendingActionRequiresExactLiveLease(TestContext t)
    {
        var ledger = Create(out var drop);
        var grant = Reserve(ledger, drop);
        Need(!ledger.KeepRecoveredNativePending(drop.Id, grant.Lease));
        Need(ledger.MarkNativeStarted(drop.Id, grant.Lease));
        Need(!ledger.KeepRecoveredNativePending(drop.Id, "stale"));
        Need(ledger.KeepRecoveredNativePending(drop.Id, grant.Lease) && ledger.Expire(1_000_000) == 0);
        Need(ledger.Abort(drop.Id, grant.Lease, false, out _));
        Need(ledger.KeepRecoveredNativePending(drop.Id, grant.Lease) && !ledger.TryCheckpoint(out _));
        Need(ledger.Abort(drop.Id, grant.Lease, true, out _));
        Need(!ledger.KeepRecoveredNativePending(drop.Id, grant.Lease) && !Recover(ledger, drop, 2, out _, out _));
        Need(ledger.RequestCount == 1 && ledger.Balance == 100);
    }
}
