// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace TwinCells.Modes.SharedLoot;

internal enum LootKind
{
    Equipment,
    Food,
    FlaskCharge,
    Scroll,
    ScrollFragment,
    Gold,
    Cells,
    Blueprint,
    Rune,
    BossCell,
    Key,
    Fountain,
    CursedChest,
    Door,
    Expense
}

internal enum LootState
{
    Available,
    Reserved,
    Claimed,
    Quarantined,
    Retired
}

internal enum ClaimAction
{
    PickUp,
    Buy,
    Recycle
}

// Pure, host-owned transaction ledger. It cannot grant an item itself. The native adapter must reserve BEFORE
// an irreversible native effect and report an observed success. Unknown native results quarantine rather than retry.
// Every identity is host-assigned within a run/world; pointers, permanentId, coordinates and item kind are not IDs.
internal sealed partial class LootLedger
{
    public const int MaxWorldEntries = 4_096, MaxWorldRequests = 8_192, MaxMoney = 99_999_999;
    internal const int LeaseDurationMs = 30_000;

    public sealed class Entry
    {
        public string Id { get; internal set; } = null!;
        public LootKind Kind { get; internal set; }
        public string PayloadHash { get; internal set; } = null!;
        public LootState State { get; internal set; }
        public long Revision { get; internal set; }
        public int Owner { get; internal set; }

        internal string? Request, Lease;
        internal long Deadline;
        internal int Price;
        internal bool NativeStarted;
        public Entry Copy() => (Entry)MemberwiseClone();
    }

    public sealed class Receipt
    {
        public string Request { get; internal set; } = null!;
        public string LootId { get; internal set; } = null!;
        public string Lease { get; internal set; } = null!;
        public string Status { get; internal set; } = null!;
        public long Revision { get; internal set; }
        public int Claimant { get; internal set; }

        // A settled debit may leave an authoritative balance of zero.
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public int Balance { get; internal set; }
        public long WalletRevision { get; internal set; }
        public string? KeyKind { get; internal set; }
        public int KeyCount { get; internal set; }

        internal ClaimAction Action;
        internal int Price, Credit;
        internal long ExpectedRevision;
        internal Receipt? NextIssued;
        public Receipt Copy()
        {
            var copy = (Receipt)MemberwiseClone();
            copy.NextIssued = null;
            return copy;
        }
    }

    private readonly LootBank bank;
    private object Gate => bank;
    readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> Sources = new(StringComparer.Ordinal);
    // Keep insertion order for checkpoints and the original arbitrary-key API. On an
    // injected transaction channel, canonical member serials have bounded, lazy pages.
    private sealed class ReceiptBook
    {
        private readonly Dictionary<string,Receipt> named = new(StringComparer.Ordinal);
        private LootReceiptPages<Receipt>? numbered;
        private Receipt? first, last;
        internal int Count => named.Count + (numbered?.Count ?? 0);
        internal IEnumerable<Receipt> Values => numbered == null ? named.Values : InIssueOrder();
        internal void EnableNumbers() => numbered = new(2 * LootWire.RunReceipts);
        private IEnumerable<Receipt> InIssueOrder()
        {
            for (var receipt=first; receipt!=null; receipt=receipt.NextIssued) yield return receipt;
        }
        internal bool TryGetValue(string key,[NotNullWhen(true)] out Receipt? value)
        {
            if (numbered != null && LootWire.RequestIndex(key) is >= 0 and var index)
                return (value = numbered.Get(index)) != null;
            return named.TryGetValue(key,out value);
        }
        internal Receipt this[string key] => TryGetValue(key,out var value) ? value : throw new KeyNotFoundException(key);
        internal bool TryAdd(string key,Receipt value)
        {
            if (numbered != null && LootWire.RequestIndex(key) is >= 0 and var index)
            {
                if (numbered.Get(index) != null) return false;
                numbered.Add(index,value);
            }
            else if (!named.TryAdd(key,value)) return false;
            if (numbered != null)
            {
                if (last == null) first = value;
                else last.NextIssued = value;
                last = value;
            }
            return true;
        }
        internal void Add(string key,Receipt value)
        {
            if (!TryAdd(key,value)) throw new InvalidOperationException("duplicate receipt");
        }
        internal void Clear() { named.Clear(); numbered?.Clear(); first = last = null; }
    }

    readonly ReceiptBook Requests = new();
    public string RunId { get; }
    private string? publicationPrefix;
    internal LootWorld? PublicationWorld
    {
        get;
        private set { field = value; publicationPrefix = value.HasValue ? value.Value.Scope + ":" : null; }
    }
    public long World { get; private set; }
    public int Balance { get => bank.Balance; private set => bank.Balance = value; }
    public long WalletRevision { get => bank.Revision; private set => bank.Revision = value; }

    long NextId, NextLease;
    int HeldMoney;
    private long[] ExternalCredits => bank.Gains;
    readonly int[] outstanding = new int[3];
    public int Count
    {
        get
        {
            lock (Gate)
                return Entries.Count;
        }
    }

    public int RequestCount
    {
        get
        {
            lock (Gate)
                return Requests.Count;
        }
    }

    public LootLedger(string? runId, int openingBalance = 0) : this(runId, new LootBank(openingBalance)) { }

    private LootLedger(string? runId, LootBank authority)
    {
        if (!RunIdentity.Valid(runId) || authority.Balance is < 0 or > MaxMoney)
            throw new ArgumentException("Invalid run or balance");
        RunId = runId;
        bank = authority;
    }

    internal LootLedger(LootWorld world,bool numbered = false, LootBank? authority = null) : this(world.Ticket.Run, authority ?? new LootBank(0))
    {
        if (!world.Valid) throw new ArgumentException("Invalid loot world");
        PublicationWorld = world;
        World = world.Ticket.Epoch;
        if (numbered) Requests.EnableNumbers();
    }

    // Called only after BOTH players have left the previous world and all leases are resolved. Old IDs then cannot match.
    public bool BeginWorld(long world)
    {
        lock (Gate)
        {
            if (PublicationWorld.HasValue || world <= World || HeldMoney != 0 || !CombatCleanCore())
                return false;
            foreach (var e in Entries.Values)
                if (e.State == LootState.Reserved || e.State == LootState.Quarantined)
                    return false;
            World = world;
            Entries.Clear();
            Sources.Clear();
            Requests.Clear();
            KeyCredits.Clear();
            HeldKeys.Clear();
            return true;
        }
    }

    public bool TrySpawn(string? sourceEvent, LootKind kind, string? payloadHash, [NotNullWhen(true)] out Entry? result)
    {
        lock (Gate)
        {
            result = null;
            if (World < 1 || string.IsNullOrEmpty(sourceEvent) || sourceEvent.Length > 160 ||
                !Hash(payloadHash) || !Enum.IsDefined(kind))
                return false;
            if (Sources.TryGetValue(sourceEvent, out var prior))
            {
                var e = Entries[prior];
                if (e.Kind != kind || e.PayloadHash != payloadHash)
                    return false;
                result = e.Copy();
                return true;
            }

            if (Entries.Count >= MaxWorldEntries || NextId == long.MaxValue)
                return false;
            var entry = new Entry
            {
                Id = (publicationPrefix ?? FormattableString.Invariant($"{RunId}:{World}:")) +
                    (++NextId).ToString(System.Globalization.CultureInfo.InvariantCulture),
                Kind = kind,
                PayloadHash = payloadHash,
                State = LootState.Available,
                Revision = 1
            };
            Entries.Add(entry.Id, entry);
            Sources.Add(sourceEvent, entry.Id);
            result = entry.Copy();
            return true;
        }
    }

    public bool TryReserve(string? request, string? lootId, int claimant, long expectedRevision, ClaimAction action,
        int authoritativePrice, long nowMs, [NotNullWhen(true)] out Receipt? receipt)
    {
        lock (Gate) return ReserveLocked(request,lootId,claimant,expectedRevision,action,authoritativePrice,null,0,nowMs,out receipt);
    }
    public bool TryReserveKey(string? request, string doorId, int claimant, long expectedRevision, string? keyKind, int count, long nowMs, [NotNullWhen(true)] out Receipt? receipt)
    {
        receipt = null;
        lock (Gate) return ValidKey(keyKind) && count > 0 && ReserveLocked(request, doorId, claimant, expectedRevision, ClaimAction.PickUp, 0, keyKind, count, nowMs, out receipt);
    }

    // The channel consumes two scalars under Gate. Public callers still get an independent snapshot.
    internal bool TryGrant(string request,string id,int member,long expected,ClaimAction action,long now,
        out string lease,out long revision)
    {
        lock (Gate)
        {
            lease = ""; revision = 0;
            if (!ReserveLocked(request,id,member,expected,action,0,null,0,now,out var result,startNative:true)) return false;
            lease = result.Lease;
            revision = result.Revision;
            return true;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool ReserveLocked(string? request, string? lootId, int claimant, long expectedRevision, ClaimAction action,
        int authoritativePrice, string? keyKind, int keyCount, long nowMs, [NotNullWhen(true)] out Receipt? receipt,bool startNative=false)
    {
        receipt = null;
        if (!ValidRequest(request) || claimant < 1 || claimant > 2 ||
            authoritativePrice < 0 || authoritativePrice > MaxMoney || nowMs < 0 || nowMs > long.MaxValue - LeaseDurationMs ||
            !Enum.IsDefined(action) || (action != ClaimAction.Buy && authoritativePrice != 0))
            return false;
        if (Requests.TryGetValue(request, out var previous))
        {
            // An idempotency key is bound to all security-relevant input, not reusable for another player's item.
            if (previous.LootId != lootId || previous.Claimant != claimant ||
                previous.Action != action || previous.Price != authoritativePrice ||
                previous.ExpectedRevision != expectedRevision || previous.KeyKind != keyKind || previous.KeyCount != keyCount)
                return false;
            receipt = startNative ? previous : previous.Copy();
            return (previous.Status is "RESERVED" or "COMMITTED") && (!startNative || MarkNativeStarted(lootId,previous.Lease));
        }

        if (outstanding[claimant] >= LootWire.OutstandingClaims || Requests.Count >= MaxWorldRequests || !Entries.TryGetValue(lootId ?? "", out var e) ||
            e.State != LootState.Available || e.Revision != expectedRevision ||
            authoritativePrice > Balance - HeldMoney - CombatHeldCore() || NextLease == long.MaxValue ||
            keyKind != null && (e.Kind != LootKind.Door || !KeysInitialized || keyCount > KeyBalanceCore(keyKind) - HeldKeyCore(keyKind)))
            return false;
        string lease = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{RunId}:L{++NextLease}");
        e.State = LootState.Reserved;
        e.Owner = claimant;
        e.Request = request;
        e.Lease = lease;
        e.Price = authoritativePrice;
        e.NativeStarted = startNative;
        e.Deadline = nowMs + LeaseDurationMs;
        e.Revision++;
        outstanding[claimant]++;
        HeldMoney += authoritativePrice;
        if (keyKind != null)
            HeldKeys[keyKind] = HeldKeyCore(keyKind) + keyCount;
        var r = new Receipt
        {
            Request = request,
            LootId = e.Id,
            Lease = lease,
            Claimant = claimant,
            Status = "RESERVED",
            Revision = e.Revision,
            Balance = Balance,
            WalletRevision = WalletRevision,
            Action = action,
            Price = authoritativePrice,
            ExpectedRevision = expectedRevision,
            KeyKind = keyKind,
            KeyCount = keyCount
        };
        Requests.Add(request, r);
        receipt = startNative ? r : r.Copy();
        return true;
    }

    public bool MarkNativeStarted(string? lootId, string? lease)
    {
        lock (Gate)
        {
            if (!Lease(lootId, lease, out var e) || e.NativeStarted)
                return false;
            e.NativeStarted = true;
            return true;
        }
    }

    public bool KeepNativePending(string? lootId, string? lease)
    {
        lock (Gate)
        {
            if (!Lease(lootId, lease, out var e) || !e.NativeStarted)
                return false;
            // One observed asynchronous native UI, not a timer heartbeat. Explicit disconnect/abort still quarantines.
            e.Deadline = long.MaxValue;
            return true;
        }
    }

    public bool Commit(string? lootId,string? lease,int sharedCredit,[NotNullWhen(true)] out Receipt? receipt)
    {
        lock (Gate) return CommitLocked(lootId,lease,sharedCredit,true,out receipt);
    }

    internal bool CommitRevision(string id,string lease,int credit,out long revision)
    {
        lock (Gate)
        {
            bool committed = CommitLocked(id,lease,credit,false,out var result);
            revision = result?.Revision ?? 0;
            return committed;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool CommitLocked(string? lootId,string? lease,int sharedCredit,bool snapshot,[NotNullWhen(true)] out Receipt? receipt)
    {
        receipt = null;
        if (sharedCredit < 0 || sharedCredit > MaxMoney || !Entries.TryGetValue(lootId ?? "", out var e) || e.Lease != lease)
            return false;
        if (e.State == LootState.Claimed)
        {
            if (Requests[e.Request!].Credit != sharedCredit)
                return false;
            receipt = snapshot ? Requests[e.Request!].Copy() : Requests[e.Request!];
            return true;
        }

        if ((e.State != LootState.Reserved && e.State != LootState.Quarantined) ||
            !e.NativeStarted || (long)Balance - e.Price + sharedCredit > MaxMoney ||
            (e.Price != 0 || sharedCredit != 0) && WalletRevision == long.MaxValue)
            return false;
        HeldMoney -= e.Price;
        Balance = Balance - e.Price + sharedCredit;
        var transaction = Requests[e.Request!];
        if (transaction.KeyKind != null)
        {
            string key = transaction.KeyKind;
            int count = transaction.KeyCount;
            HeldKeys[key] = HeldKeyCore(key) - count;
            Keys[key] = KeyBalanceCore(key) - count;
            KeyRevision++;
        }

        if (e.Price != 0 || sharedCredit != 0)
            WalletRevision++;
        if (e.State == LootState.Reserved) outstanding[e.Owner]--;
        e.State = LootState.Claimed;
        e.Revision++;
        transaction.Status = "COMMITTED";
        transaction.Revision = e.Revision;
        transaction.Balance = Balance;
        transaction.WalletRevision = WalletRevision;
        transaction.Credit = sharedCredit;
        receipt = snapshot ? transaction.Copy() : transaction;
        return true;
    }

    public bool Abort(string? lootId, string? lease, bool confirmedNoEffect, [NotNullWhen(true)] out Receipt? receipt)
    {
        lock (Gate)
        {
            receipt = null;
            if (string.IsNullOrEmpty(lease) || !Entries.TryGetValue(lootId ?? "", out var e) || e.Lease != lease)
                return false;
            var r = Requests[e.Request!];
            // The exact terminal callback may arrive after disconnect quarantined this lease. Releasing funds
            // requires evidence that this same native action had no effect; it never grants a new lease.
            if (e.State == LootState.Available && r.Status == "ABORTED")
            {
                receipt = r.Copy();
                return true;
            }

            if (e.State == LootState.Quarantined && e.NativeStarted)
            {
                if (!confirmedNoEffect)
                {
                    receipt = r.Copy();
                    return true;
                }
            }
            else if (e.State != LootState.Reserved)
                return false;
            // Count only live reservations. An uncertain result retains its exact
            // lease and holds, but a later settlement cannot release the slot twice.
            if (e.State == LootState.Reserved) outstanding[e.Owner]--;
            // A timeout/disconnect isn't evidence that the engine did not award the item.
            if (e.NativeStarted && !confirmedNoEffect)
            {
                e.State = LootState.Quarantined;
                r.Status = "UNCERTAIN";
            }
            else
            {
                HeldMoney -= e.Price;
                if (r.KeyKind != null)
                    HeldKeys[r.KeyKind] = HeldKeyCore(r.KeyKind) - r.KeyCount;
                e.Price = 0;
                e.State = LootState.Available;
                e.Owner = 0;
                e.NativeStarted = false;
                r.Status = "ABORTED";
            }

            e.Revision++;
            r.Revision = e.Revision;
            receipt = r.Copy();
            return true;
        }
    }

    public int Expire(long nowMs)
    {
        lock (Gate)
        {
            int n = 0;
            foreach (var e in Entries.Values)
                if (e.State == LootState.Reserved && nowMs >= e.Deadline)
                {
                    Abort(e.Id, e.Lease, false, out _);
                    n++;
                }

            return n;
        }
    }

    public bool TryGet(string? lootId, [NotNullWhen(true)] out Entry? result)
    {
        lock (Gate)
        {
            result = Entries.TryGetValue(lootId ?? "", out var entry) ? entry.Copy() : null;
            return result != null;
        }
    }

    internal bool IsAvailable(string id)
    {
        lock (Gate) return Entries.TryGetValue(id,out var entry) && entry.State == LootState.Available;
    }

    // Deferred native goldCombo and other native money gains are coalesced per player. A cumulative cursor
    // makes retries/out-of-order delivery harmless without a growing receipt per visual coin or payout.
    // Ordinary loot credits still live in their pickup COMMIT and MUST NOT also enter this stream.
    public bool CreditCumulative(int member, long total, out int balance, out long revision)
    {
        lock (Gate)
        {
            bool accepted = bank.Credit(member,total);
            balance = Balance;
            revision = WalletRevision;
            return accepted;
        }
    }

    public long CreditCursor(int member)
    {
        lock (Gate)
        {
            if (member < 1 || member > 2)
                throw new ArgumentOutOfRangeException(nameof(member));
            return ExternalCredits[member];
        }
    }

    public bool TryRetire(string? lootId, long expectedRevision, [NotNullWhen(true)] out Entry? result)
    {
        lock (Gate)
        {
            result = null;
            if (!Entries.TryGetValue(lootId ?? "", out var e))
                return false;
            if (e.State == LootState.Retired && e.Revision == expectedRevision + 1)
            {
                result = e.Copy();
                return true;
            }

            if (e.State != LootState.Available || e.Revision != expectedRevision)
                return false;
            e.State = LootState.Retired;
            e.Revision++;
            result = e.Copy();
            return true;
        }
    }

    // An unclaimed actor which left the floor needs no receipt. Keep the sequence monotone.
    internal void RetirePublished(string source, string id)
    {
        lock (Gate)
        {
            if (!Sources.TryGetValue(source, out var bound) || bound != id || !Entries.TryGetValue(id, out var e)) return;
            if (e.State == LootState.Available && e.Request == null)
            {
                Entries.Remove(id);
                Sources.Remove(source);
            }
            else if (e.State == LootState.Available) TryRetire(id, e.Revision, out _);
        }
    }

    public Entry[] Snapshot()
    {
        lock (Gate)
        {
            var result = new Entry[Entries.Count];
            int n = 0;
            foreach (var e in Entries.Values)
                result[n++] = e.Copy();
            return result;
        }
    }

    bool Lease(string? id, string? token, [NotNullWhen(true)] out Entry? e)
    {
        return Entries.TryGetValue(id ?? "", out e) && e.State == LootState.Reserved && e.Lease == token;
    }

    static bool ValidRequest([NotNullWhen(true)] string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 96)
            return false;
        foreach (char c in value)
            if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'z') && c != ':')
                return false;
        return true;
    }

    static bool Hash([NotNullWhen(true)] string? value)
    {
        if (value == null || value.Length != 64)
            return false;
        foreach (char c in value)
            if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f') && !(c >= 'A' && c <= 'F'))
                return false;
        return true;
    }
}
