// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class LootLedger
{
    public const int MaxKeyKinds = 128, MaxKeyCount = 10000;
    readonly Dictionary<string, int> Keys = new(StringComparer.Ordinal), HeldKeys = new(StringComparer.Ordinal);
    readonly Dictionary<string, KeyCredit> KeyCredits = new(StringComparer.Ordinal);
    public sealed class KeyCredit
    {
        public string Id { get; set; } = null!;
        public string Kind { get; set; } = null!;
        public int Count { get; set; }
    }

    public bool KeysInitialized { get; private set; }
    public long KeyRevision { get; private set; }

    public bool InitializeKeys(IReadOnlyDictionary<string, int>? initial)
    {
        lock (Gate)
        {
            if (KeysInitialized || initial == null || initial.Count > MaxKeyKinds)
                return false;
            foreach (var p in initial)
                if (!ValidKey(p.Key) || p.Value < 0 || p.Value > MaxKeyCount)
                    return false;
            foreach (var p in initial)
                Keys.Add(p.Key, p.Value);
            KeysInitialized = true;
            return true;
        }
    }

    public int KeyBalance(string? kind)
    {
        lock (Gate)
            return ValidKey(kind) ? KeyBalanceCore(kind) : -1;
    }

    public Dictionary<string, int> KeySnapshot()
    {
        lock (Gate)
            return new Dictionary<string, int>(Keys, StringComparer.Ordinal);
    }

    public bool CreditKey(string? committedLootId, string? kind, int count)
    {
        lock (Gate)
        {
            if (!KeysInitialized || !ValidKey(kind) || count <= 0 || count > MaxKeyCount || !Entries.TryGetValue(committedLootId ?? "", out var entry) || entry.State != LootState.Claimed || entry.Kind != LootKind.Key)
                return false;
            if (KeyCredits.TryGetValue(entry.Id, out var old))
                return old.Kind == kind && old.Count == count;
            if (!Keys.ContainsKey(kind) && Keys.Count >= MaxKeyKinds || KeyBalanceCore(kind) > MaxKeyCount - count)
                return false;
            Keys[kind] = KeyBalanceCore(kind) + count;
            KeyRevision++;
            KeyCredits.Add(entry.Id, new KeyCredit { Id = entry.Id, Kind = kind, Count = count });
            return true;
        }
    }

    int KeyBalanceCore(string kind) => Keys.TryGetValue(kind, out int n) ? n : 0;
    int HeldKeyCore(string kind) => HeldKeys.TryGetValue(kind, out int n) ? n : 0;
    public static bool ValidKey([NotNullWhen(true)] string? kind)
    {
        if (string.IsNullOrEmpty(kind) || kind.Length > 96)
            return false;
        foreach (char c in kind)
            if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') && c != '_')
                return false;
        return true;
    }
}
