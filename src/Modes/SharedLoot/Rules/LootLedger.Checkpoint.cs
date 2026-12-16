// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Serialization;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class LootLedger
{
    // Plain data only. A checkpoint never contains native pointers or entities and cannot perform a reward.
    public sealed class Checkpoint
    {
        public int Schema { get; set; } = 1;
        public string Run { get; set; } = null!;
        public long World { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public LootWorld? PublicationWorld { get; set; }
        public long NextId { get; set; }
        public long NextLease { get; set; }
        public long WalletRevision { get; set; }

        [JsonRequired]
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public int Balance { get; set; }
        public long[] Credits { get; set; } = null!;
        public bool KeysInitialized { get; set; }
        public long KeyRevision { get; set; }
        public SavedKey[] Keys { get; set; } = null!;
        public KeyCredit[] KeyCredits { get; set; } = null!;
        public SavedEntry[] Entries { get; set; } = null!;
        public SavedSource[] Sources { get; set; } = null!;
        public SavedReceipt[] Requests { get; set; } = null!;
        public CombatCheckpoint Combat { get; set; } = null!;
    }

    public sealed class SavedEntry
    {
        public string Id { get; set; } = null!;
        public string Hash { get; set; } = null!;
        public string? Request { get; set; }
        public string? Lease { get; set; }
        public LootKind Kind { get; set; }
        public LootState State { get; set; }
        public long Revision { get; set; }
        public int Owner { get; set; }
    }

    public sealed class SavedSource
    {
        public string Source { get; set; } = null!;
        public string Id { get; set; } = null!;
    }

    public sealed class SavedKey
    {
        public string Kind { get; set; } = null!;
        public int Count { get; set; }
    }

    public sealed class SavedReceipt
    {
        public string Request { get; set; } = null!;
        public string Id { get; set; } = null!;
        public string Lease { get; set; } = null!;
        public string Status { get; set; } = null!;
        public ClaimAction Action { get; set; }
        public long Revision { get; set; }
        public long ExpectedRevision { get; set; }
        public long WalletRevision { get; set; }
        public int Claimant { get; set; }

        [JsonRequired]
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public int Balance { get; set; }
        public int Price { get; set; }
        public int Credit { get; set; }
        public string? KeyKind { get; set; }
        public int KeyCount { get; set; }
    }

    public bool TryCheckpoint([NotNullWhen(true)] out Checkpoint? state)
    {
        lock (Gate)
        {
            state = null;
            if (World < 1 || HeldMoney != 0 || !CaptureCombatCore(out var combat))
                return false;
            foreach (var e in Entries.Values)
                if (e.State == LootState.Reserved || e.State == LootState.Quarantined)
                    return false;
            foreach (var e in Entries.Values)
                if (e.Kind == LootKind.Key && e.State == LootState.Claimed && !KeyCredits.ContainsKey(e.Id))
                    return false;
            var saved = new Checkpoint
            {
                Run = RunId,
                World = World,
                PublicationWorld = PublicationWorld,
                NextId = NextId,
                NextLease = NextLease,
                Balance = Balance,
                WalletRevision = WalletRevision,
                Credits = (long[])ExternalCredits.Clone(),
                Combat = combat,
                Entries = new SavedEntry[Entries.Count],
                Sources = new SavedSource[Sources.Count],
                Requests = new SavedReceipt[Requests.Count],
                KeysInitialized = KeysInitialized,
                KeyRevision = KeyRevision,
                Keys = new SavedKey[Keys.Count],
                KeyCredits = new KeyCredit[KeyCredits.Count]
            };
            int i = 0;
            foreach (var e in Entries.Values)
                saved.Entries[i++] = new SavedEntry
                {
                    Id = e.Id,
                    Hash = e.PayloadHash,
                    Kind = e.Kind,
                    State = e.State,
                    Revision = e.Revision,
                    Owner = e.Owner,
                    Request = e.Request,
                    Lease = e.Lease
                };
            i = 0;
            foreach (var s in Sources)
                saved.Sources[i++] = new SavedSource
                {
                    Source = s.Key,
                    Id = s.Value
                };
            i = 0;
            foreach (var r in Requests.Values)
                saved.Requests[i++] = new SavedReceipt
                {
                    Request = r.Request,
                    Id = r.LootId,
                    Lease = r.Lease,
                    Status = r.Status,
                    Revision = r.Revision,
                    ExpectedRevision = r.ExpectedRevision,
                    WalletRevision = r.WalletRevision,
                    Claimant = r.Claimant,
                    Balance = r.Balance,
                    Price = r.Price,
                    Credit = r.Credit,
                    Action = r.Action,
                    KeyKind = r.KeyKind,
                    KeyCount = r.KeyCount
                };
            i = 0;
            foreach (var p in Keys)
                saved.Keys[i++] = new SavedKey
                {
                    Kind = p.Key,
                    Count = p.Value
                };
            i = 0;
            foreach (var p in KeyCredits.Values)
                saved.KeyCredits[i++] = new KeyCredit
                {
                    Id = p.Id,
                    Kind = p.Kind,
                    Count = p.Count
                };
            state = saved;
            return true;
        }
    }

    public static bool TryRestore(Checkpoint? s, [NotNullWhen(true)] out LootLedger? ledger)
    {
        ledger = null;
        if (s == null || s.Schema != 1 || !RunIdentity.Valid(s.Run) || s.World < 1 || s.NextId < 0 || s.NextLease < 0 || s.Balance < 0 || s.Balance > MaxMoney || s.WalletRevision < 0 || s.Credits == null || s.Credits.Length != 3 || s.Credits[0] != 0 || s.Credits[1] < 0 || s.Credits[2] < 0 || s.Entries == null || s.Entries.Length > MaxWorldEntries || s.Sources == null || s.Sources.Length != s.Entries.Length || s.Requests == null || s.Requests.Length > MaxWorldRequests || s.KeyRevision < 0 || s.Keys == null || s.Keys.Length > MaxKeyKinds || s.KeyCredits == null || s.KeyCredits.Length > s.Entries.Length || !s.KeysInitialized && (s.Keys.Length != 0 || s.KeyCredits.Length != 0 || s.KeyRevision != 0))
            return false;
        var restored = new LootLedger(s.Run, s.Balance)
        {
            World = s.World,
            NextId = s.NextId,
            NextLease = s.NextLease,
            WalletRevision = s.WalletRevision,
            KeysInitialized = s.KeysInitialized,
            KeyRevision = s.KeyRevision
        };
        if (s.PublicationWorld is { } w && (!w.Valid || w.Ticket.Run != s.Run || w.Ticket.Epoch != s.World)) return false;
        restored.PublicationWorld = s.PublicationWorld;
        string idPrefix = (s.PublicationWorld?.Scope ?? s.Run + ":" + s.World.ToString(CultureInfo.InvariantCulture)) + ":", leasePrefix = s.Run + ":L";
        foreach (var e in s.Entries)
        {
            if (e == null || !Sequence(e.Id, idPrefix, s.NextId) || !Hash(e.Hash) || e.Revision < 1 || !Enum.IsDefined(typeof(LootKind), e.Kind) || (e.State != LootState.Available && e.State != LootState.Claimed && e.State != LootState.Retired) || (e.State == LootState.Claimed ? e.Owner < 1 || e.Owner > 2 : e.Owner != 0) || ((e.Request == null) != (e.Lease == null)) || (e.Lease != null && (!ValidRequest(e.Request) || !Sequence(e.Lease, leasePrefix, s.NextLease))) || (e.State == LootState.Claimed && e.Request == null) || !restored.Entries.TryAdd(e.Id, new Entry { Id = e.Id, PayloadHash = e.Hash, Kind = e.Kind, State = e.State, Revision = e.Revision, Owner = e.Owner, Request = e.Request, Lease = e.Lease }))
                return false;
        }

        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in s.Sources)
            if (source == null || string.IsNullOrEmpty(source.Source) || source.Source.Length > 160 || source.Id == null || !restored.Entries.ContainsKey(source.Id) || !covered.Add(source.Id) || !restored.Sources.TryAdd(source.Source, source.Id))
                return false;
        var leases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in s.Requests)
        {
            if (r == null || !ValidRequest(r.Request) || r.Id == null || !restored.Entries.TryGetValue(r.Id, out var entry) || !Sequence(r.Lease, leasePrefix, s.NextLease) || !leases.Add(r.Lease) || r.Claimant < 1 || r.Claimant > 2 || !Enum.IsDefined(typeof(ClaimAction), r.Action) || r.Price < 0 || r.Price > MaxMoney || (r.Action != ClaimAction.Buy && r.Price != 0) || r.Credit < 0 || r.Credit > MaxMoney || (r.KeyKind == null ? r.KeyCount != 0 : !ValidKey(r.KeyKind) || r.KeyCount < 1 || r.KeyCount > MaxKeyCount || !s.KeysInitialized || entry.Kind != LootKind.Door || r.Action != ClaimAction.PickUp || r.Price != 0) || r.Balance < 0 || r.Balance > MaxMoney || r.Revision < 2 || r.Revision > entry.Revision || r.ExpectedRevision < 1 || r.ExpectedRevision >= r.Revision || r.WalletRevision < 0 || r.WalletRevision > s.WalletRevision || (r.Status != "COMMITTED" && r.Status != "ABORTED") || (r.Status == "ABORTED" && r.Credit != 0) || !restored.Requests.TryAdd(r.Request, new Receipt { Request = r.Request, LootId = r.Id, Lease = r.Lease, Status = r.Status, Revision = r.Revision, ExpectedRevision = r.ExpectedRevision, WalletRevision = r.WalletRevision, Claimant = r.Claimant, Balance = r.Balance, Price = r.Price, Credit = r.Credit, Action = r.Action, KeyKind = r.KeyKind, KeyCount = r.KeyCount }))
                return false;
        }

        foreach (var entry in restored.Entries.Values)
        {
            if (entry.Request == null)
                continue;
            if (!restored.Requests.TryGetValue(entry.Request, out var r) || r.LootId != entry.Id || r.Lease != entry.Lease || entry.Revision != r.Revision + (entry.State == LootState.Retired ? 1 : 0) || (entry.State == LootState.Claimed ? r.Status != "COMMITTED" || entry.Owner != r.Claimant : r.Status != "ABORTED"))
                return false;
            // Commit/Abort replay uses the retained receipt; no native action is restarted.
            entry.NativeStarted = entry.State == LootState.Claimed;
        }

        foreach (var r in restored.Requests.Values)
            if (r.Status == "COMMITTED" && restored.Entries[r.LootId].Request != r.Request)
                return false;
        foreach (var key in s.Keys)
            if (key == null || !ValidKey(key.Kind) || key.Count < 0 || key.Count > MaxKeyCount || !restored.Keys.TryAdd(key.Kind, key.Count))
                return false;
        foreach (var credit in s.KeyCredits)
            if (credit == null || credit.Id == null || !ValidKey(credit.Kind) || credit.Count < 1 || credit.Count > MaxKeyCount || !restored.Keys.ContainsKey(credit.Kind) || !restored.Entries.TryGetValue(credit.Id, out var entry) || entry.Kind != LootKind.Key || entry.State != LootState.Claimed || !restored.KeyCredits.TryAdd(credit.Id, new KeyCredit { Id = credit.Id, Kind = credit.Kind, Count = credit.Count }))
                return false;
        foreach (var entry in restored.Entries.Values)
            if (entry.Kind == LootKind.Key && entry.State == LootState.Claimed && !restored.KeyCredits.ContainsKey(entry.Id))
                return false;
        long minimumKeyRevision = restored.KeyCredits.Count;
        foreach (var receipt in restored.Requests.Values)
            if (receipt.Status == "COMMITTED" && receipt.KeyKind != null)
                minimumKeyRevision++;
        if (restored.KeyRevision < minimumKeyRevision)
            return false;
        if (!restored.RestoreCombatCore(s.Combat))
            return false;
        Array.Copy(s.Credits, restored.ExternalCredits, 3);
        ledger = restored;
        return true;
    }

    static bool Sequence([NotNullWhen(true)] string? value, string prefix, long maximum)
    {
        if (value == null || !value.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        string suffix = value.Substring(prefix.Length);
        return suffix.Length > 0 && suffix[0] != '0' && long.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out long n) && n > 0 && n <= maximum;
    }
}
