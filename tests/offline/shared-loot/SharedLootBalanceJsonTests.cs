// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.SharedLootAssertions;

namespace TwinCells.Tests.Offline;

public static class SharedLootBalanceJsonTests
{
    private static readonly JsonSerializerOptions Compact = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
    };

    private static LootLedger SpendLastGold(out LootLedger.Receipt receipt)
    {
        var ledger = new LootLedger("0123456789abcdef0123456789abcdef", openingBalance: 1_000);
        Need(ledger.BeginWorld(1));
        Need(ledger.TrySpawn("perk-reset", LootKind.Expense, new string('a', 64), out var expense));
        Need(ledger.TryReserve("spend", expense.Id, 1, expense.Revision, ClaimAction.Buy, 1_000, 0, out var held));
        Need(ledger.MarkNativeStarted(expense.Id, held.Lease));
        Need(ledger.Commit(expense.Id, held.Lease, 0, out var committed));
        receipt = committed;
        return ledger;
    }

    public static void TestCommittedZeroBalanceIsAnExplicitNumericField(TestContext t)
    {
        SpendLastGold(out var receipt);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(receipt, Compact));
        Need(json.RootElement.TryGetProperty(nameof(LootLedger.Receipt.Balance), out var balance),
            "zero balance was omitted from the committed receipt");
        Need(balance.ValueKind == JsonValueKind.Number && balance.GetInt32() == 0);
        Need(!json.RootElement.TryGetProperty(nameof(LootLedger.Receipt.KeyCount), out _),
            "the fixture must exercise default suppression");
    }

    public static void TestCheckpointRoundTripKeepsExplicitZeroAndReplayReceipt(TestContext t)
    {
        var ledger = SpendLastGold(out var receipt);
        Need(ledger.TryCheckpoint(out var checkpoint));
        var json = JsonSerializer.Serialize(checkpoint, Compact);
        using var doc = JsonDocument.Parse(json);
        Need(doc.RootElement.TryGetProperty(nameof(LootLedger.Checkpoint.Balance), out var balance) && balance.GetInt32() == 0);
        var savedReceipt = doc.RootElement.GetProperty(nameof(LootLedger.Checkpoint.Requests))[0];
        Need(savedReceipt.TryGetProperty(nameof(LootLedger.SavedReceipt.Balance), out balance) && balance.GetInt32() == 0);
        Need(LootLedger.TryRestore(JsonSerializer.Deserialize<LootLedger.Checkpoint>(json, Compact), out var restored));
        Need(restored.Balance == 0 && restored.WalletRevision == 1);
        Need(restored.Commit(receipt.LootId, receipt.Lease, 0, out var replay));
        Need(replay.Balance == 0 && replay.WalletRevision == 1 && restored.Balance == 0);
    }

    public static void TestCombatBudgetRoundTripKeepsExplicitZeroBalance(TestContext t)
    {
        var ledger = new LootLedger("0123456789abcdef0123456789abcdef", openingBalance: 100);
        Need(ledger.BeginWorld(1));
        Need(ledger.TryGrantCombat(2, 0, 100, out _));
        Need(ledger.TryReportCombat(2, 100, out _));
        ledger.BeginCombatRecall();
        var budget = ledger.GetCombatBudget(2);
        Need(budget.Balance == 0);

        var json = JsonSerializer.Serialize(budget, Compact);
        using var doc = JsonDocument.Parse(json);
        Need(doc.RootElement.TryGetProperty(nameof(LootLedger.CombatBudget.Balance), out var balance),
            $"combat budget omitted zero Balance from {json}");
        Need(balance.ValueKind == JsonValueKind.Number && balance.GetInt32() == 0);
        var restored = JsonSerializer.Deserialize<LootLedger.CombatBudget>(json, Compact);
        Need(restored is not null && restored.Member == 2 && restored.Balance == 0);
        Need(restored.Authorized == 100 && restored.Spent == 100 && restored.WalletRevision == 1 && restored.Recalling);
    }

    public static void TestCheckpointRejectsMissingOrNonNumericBalance(TestContext t)
    {
        var ledger = SpendLastGold(out _);
        Need(ledger.TryCheckpoint(out var checkpoint));
        foreach (bool removeReceiptBalance in new[] { false, true })
        {
            var json = JsonSerializer.SerializeToNode(checkpoint, Compact)!.AsObject();
            var wallet = removeReceiptBalance ? json[nameof(LootLedger.Checkpoint.Requests)]![0]!.AsObject() : json;
            Need(wallet.Remove(nameof(LootLedger.Checkpoint.Balance)));
            Reject(json);
            wallet[nameof(LootLedger.Checkpoint.Balance)] = "0";
            Reject(json);
        }
    }

    private static void Reject(JsonObject json)
    {
        try
        {
            _ = json.Deserialize<LootLedger.Checkpoint>(Compact);
        }
        catch (JsonException)
        {
            return;
        }

        throw new TestFailure("checkpoint accepted a missing or non-numeric balance");
    }
}
