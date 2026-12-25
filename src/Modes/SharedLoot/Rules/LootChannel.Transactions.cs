using System.Globalization;
using System.Runtime.CompilerServices;

namespace TwinCells.Modes.SharedLoot;

internal interface ILootEffects
{
    bool CanReserve(string id, ClaimAction action);
    // Null means that an asynchronous native choice still owns this grant.
    LootRecord? Pick(LootRecord grant, LootSpawn spawn);
    // Null means the local hero is unavailable and native has not been called.
    string? GiveCells(int amount, bool disableStats);
    // Optional, local-only receipt. A grant, a secondary award and a returned item are not pickups.
    void ConfirmPickup(in LootRecord commit) { }
    void ClaimRefusedAtLimit() { }
    void Release(string id);
    void Consume(string id);
    int SaleValue(string id) => -1;
    long CaptureBoundary() => 0;
    bool WaitingThrough(long boundary) => false;
    bool ApplyingThrough(long boundary) => false;
    bool DownedForExit => false;
    int? OpeningMoney() => 0;
    string? FreezeHero(Guid cut) => null;
    bool ProjectMoney(int bank) => true;
    // Only the origin can adopt a staged actor. A remote offer creates one canonical copy.
    bool BindChild(string id,int sequence,LootRecord offer,bool origin) => false;
    bool StageChild(string key,object actor,LootSpawn spawn) => false;
    void DiscardChild(string key) { }
    void ReturnChild(string key) { }
}

internal sealed partial class LootChannel
{
    private Transactions? transactions;
    private bool IsHost => host;
    internal Transactions InjectTransactions(ILootEffects effects, Func<long> milliseconds,bool frameRecords = false)
    {
        if (scope != null || transactions != null) throw new InvalidOperationException("select features before world entry");
        economy = new(this,effects,frameRecords);
        return transactions = new(this,effects,milliseconds,frameRecords);
    }

    private static int Sequence(string id) => int.Parse(id.AsSpan(id.LastIndexOf(':')+1),NumberStyles.None,CultureInfo.InvariantCulture);

    internal sealed partial class Transactions(LootChannel channel, ILootEffects effects, Func<long> milliseconds,bool frameRecords)
    {
        private sealed class Decision(LootRecord claim)
        {
            internal readonly string Id = claim.Id, Request = claim.Request;
            internal readonly ClaimAction Action = claim.Action;
            private readonly long expected = claim.Revision;
            internal bool MatchesClaim(LootRecord row) => row.Op == LootOp.Claim && row.Id == Id &&
                row.Request == Request && row.Revision == expected && row.Action == Action;
            internal LootRecord Reply;
            internal string? DoneLease, DoneOutcome;
            internal int DoneCredit, DoneCells, DoneChildren;
            internal Receipt? Secondary;
            internal bool Delivered, Started, BonusCells;
            internal int SaleValue, OfferedValue;
            internal List<Child>? Children;
            internal long Deadline;
            // The host has walked out of the room of this grant. See HostMoves.
            internal (LootLedger Ledger,LootSpawn Spawn)? Late;

            internal bool MatchesDone(LootRecord row) => row.Op == LootOp.Done && Id == row.Id &&
                Request == row.Request && DoneLease == row.Lease && DoneOutcome == row.Outcome &&
                DoneCredit == row.Credit && DoneCells == row.Cells && DoneChildren == row.Children;
        }

        // Optional terminal records live only on the paths that actually need them.
        private sealed record Receipt(LootRecord Row);
        private sealed class ExchangeReceipt(LootRecord first)
        {
            internal readonly LootRecord First = first;
            // These receipts live only on this floor. Replay the very same wire image,
            // taking the usual money-report and frame queue ordering on every send.
            internal string? Response;
            // Guest: native has run this grant and may have paid it.
            internal bool Used;
        }
        // Numeric money and equipment have no partner delivery to acknowledge. Their
        // occurrence slot is the whole terminal receipt on the receiving peer.
        private static readonly ExchangeReceipt ConsumedWithoutAck = new(default);
        private sealed class Child(LootRecord offer)
        {
            internal readonly LootRecord Offer = offer;
            internal int Sequence;
            internal string? Publication;
            internal bool Acknowledged;
        }

        private readonly LootReceiptPages<Decision> requests = new(2 * LootWire.RunReceipts);
        private readonly Dictionary<string,Decision> open = new(StringComparer.Ordinal);
        private readonly Dictionary<string,LootRecord> local = new(StringComparer.Ordinal);
        private readonly System.Collections.BitArray refused = new(LootLedger.MaxWorldRequests);
        private readonly LootReceiptPages<ExchangeReceipt> executions = new(2 * LootWire.RunReceipts);
        private readonly LootReceiptPages<ExchangeReceipt> awards = new(LootLedger.MaxWorldRequests);
        private readonly Dictionary<string,(LootRecord Commit,bool Flag,long Deadline)> waitingCells = new(StringComparer.Ordinal);
        private readonly Dictionary<string,(string Request,string Lease)> sealedCells = new(StringComparer.Ordinal);
        // The wire carries the whole scope on each leg. A lookup can reuse only a
        // canonical publication from this floor, after the decoder checked its prefix.
        private sealed class PublicationEntry(string id,string? wire)
        {
            internal readonly string Id = id;
            internal readonly string? Wire = wire;
            internal LootRecord Row;
        }
        private readonly LootReceiptPages<PublicationEntry> publications = new(LootLedger.MaxWorldRequests);
        internal string? WireScope { get; set; }
        private readonly string?[] requestKeys = new string?[64], leaseKeys = new string?[64];
        internal string? KnownOccurrence(int seq) => publications.Get(seq-1)?.Id;

        // The decoder, grant, receipt and removal normally share the canonical
        // occurrence object. A different id still goes through full validation.
        private PublicationEntry? lastPublication;
        private PublicationEntry? FindPublication(string id)
        {
            if (lastPublication is { } last && ReferenceEquals(last.Id,id)) return last;
            int cut = id.LastIndexOf(':');
            if (cut < 0 || !LootWire.Unsigned(id.AsSpan(cut+1),out long seq) || seq is < 1 or > LootLedger.MaxWorldRequests) return null;
            var entry = publications.Get((int)seq-1);
            return entry?.Id == id ? lastPublication = entry : null;
        }

        private bool TryPublication(string id,out LootRecord row)
        {
            var entry = FindPublication(id);
            row = entry == null ? default : entry.Row;
            return row.Id != null;
        }

        private static int KeySlot(ReadOnlySpan<char> value) => (value.Length*11+value[^1]*3+value[^2]) & 63;

        internal string KeyText(ReadOnlySpan<char> value,bool lease)
        {
            var cache = lease ? leaseKeys : requestKeys;
            int slot = KeySlot(value);
            return cache[slot] is { } known && value.SequenceEqual(known) ? known : cache[slot] = value.ToString();
        }

        internal string ScopedLease(ReadOnlySpan<char> run,ReadOnlySpan<char> suffix)
        {
            int slot = (KeySlot(suffix)+32*11) & 63;
            string? known = leaseKeys[slot];
            return known != null && known.Length == 32+suffix.Length && known.AsSpan(32).SequenceEqual(suffix) &&
                known.AsSpan(0,32).SequenceEqual(run) ? known : leaseKeys[slot] = string.Concat(run,suffix);
        }

        private void Remember(LootRecord row)
        {
            int seq = Sequence(row.Id);
            var entry = publications.Get(seq-1);
            if (entry == null)
            {
                string? wire = WireScope == null ? null : string.Concat(WireScope,row.Id.AsSpan(channel.Scope!.Length));
                publications.Add(seq-1,entry = new(row.Id,wire));
            }
            entry.Row = row;
        }

        // The socket writer accepts a complete LF-terminated packet. Keep this same
        // string for singleton sends and let the normal frame coalesce larger bursts.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private string EncodeRecord(LootRecord row)
        {
            string? wireId = null;
            if (frameRecords && row.Op == LootOp.Offer) wireId = WireScope;
            else if (frameRecords)
            {
                if (FindPublication(row.Id) is { } entry) wireId = entry.Wire;
                else
                {
                    int cut = row.Id.LastIndexOf(':');
                    if (LootWire.PackScope(row.Id.AsSpan(0,cut)) is { } packed)
                        wireId = string.Concat(packed,row.Id.AsSpan(cut));
                }
            }
            return row.Encode(frameRecords ? "\n" : "",wireId);
        }

        private void QueueRecord(LootRecord row) =>
            QueueEncoded(EncodeRecord(row),row.Op is LootOp.Claim or LootOp.Grant);

        private void QueueEncoded(string line,bool pickup = false)
        {
            if (!channel.IsHost && channel.economy!.HasReports) channel.economy.FlushReports(beforeRecord:true);
            if (channel.Faulted) return;
            if (pickup && frameRecords) channel.QueuePickup(line);
            else channel.Queue(line);
        }

        private readonly Queue<(LootRecord Claim,long Through)> hostIntents = new();
        private readonly Dictionary<string,LootRecord> childAcks = new(StringComparer.Ordinal);
        internal void ReplayChildAck(string id)
        {
            if (childAcks.TryGetValue(id,out var ack)) QueueRecord(ack);
        }
        private readonly Dictionary<string,Child> offers = new(StringComparer.Ordinal);
        private readonly Dictionary<string,LootRecord> stagedOffers = new(StringComparer.Ordinal);
        private readonly int[] charged = new int[3];
        private int serial, worldRequests;
        private long order;
        private int Self => channel.IsHost ? 1 : 2;
        internal bool NeedsFrame => pendingAck || capturePending || open.Count != 0 || hostIntents.Count != 0 || waitingCells.Count != 0;
        private static int Member(string req) => req[0] == 'h' ? 1 : 2;

        internal string Publication(string id,LootSpawn spawn,long revision,string offer)
        {
            // The candidate body has exactly eleven fields. Producer is local SL4
            // matching metadata and is never serialized as a twelfth field.
            var row = new LootRecord(LootOp.Spawn,id,Revision:revision,Offer:offer,Spawn:spawn with { Producer = null });
            Remember(row);
            return row.Encode();
        }

        internal string Move(string id,LootSpawn spawn) => TryPublication(id,out var row)
            ? Publication(id,spawn,row.Revision,row.Offer) : throw new KeyNotFoundException(id);
        internal bool Observe(LootRecord row)
        {
            if (TryPublication(row.Id,out var prior))
            {
                if (prior.Offer != row.Offer || prior.Spawn with { X=row.Spawn.X,Y=row.Spawn.Y } != row.Spawn)
                { channel.Fault("occurrence-changed"); return false; }
                if (row.Revision < prior.Revision) return false;
            }
            Remember(row);
            return true;
        }
        internal void Forget(string id)
        {
            if (FindPublication(id) is { } entry) entry.Row = default;
            if (local.Remove(id)) effects.Release(id);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal bool Request(string id,ClaimAction action)
        {
            if (intakeClosed || closingSave || Departing || !channel.Operable || !TryPublication(id,out var row) || local.ContainsKey(id))
                return false;
            // The host asks himself. Refuse here at his limit too: a touched item asks again on every frame, and each
            // request costs a number of this run.
            if (local.Count >= LootWire.OutstandingClaims || channel.IsHost && charged[1] >= LootWire.OutstandingClaims)
            {
                int slot = Sequence(row.Id)-1; // validated by TryPublication on this floor
                if (!refused[slot])
                {
                    refused[slot] = true;
                    effects.ClaimRefusedAtLimit();
                }
                return false;
            }
            // The same goes for an item that is still promised to the guest.
            if (channel.IsHost && !channel.Ledger!.IsAvailable(id)) return false;
            if (serial >= LootWire.RunReceipts) { channel.Fault("receipt-capacity"); return false; }
            string key = NextKey();
            var claim = new LootRecord(LootOp.Claim,id,key,Revision:row.Revision,Action:action);
            local.Add(id,claim);
            // This is the only way back to 16. Start a fresh episode even after a cut.
            if (local.Count == LootWire.OutstandingClaims) refused.SetAll(false);
            if (channel.IsHost) hostIntents.Enqueue((claim,effects.CaptureBoundary()));
            else QueueRecord(claim);
            return !channel.Faulted;
        }

        private string NextKey()
        {
            string key = string.Create(CultureInfo.InvariantCulture,$"{(Self == 1 ? 'h' : 'p')}:{++serial}");
            requestKeys[KeySlot(key)] = key;
            return key;
        }

        internal void Advance(long deadline)
        {
            if (waitingCells.Count != 0)
            {
                var next = waitingCells.Values.First();
                DeliverCells(next.Commit,next.Flag,next.Deadline);
            }
            if (open.Count != 0)
            {
                long now = milliseconds();
                // At most sixteen pending leases per seat. Remove only after iteration.
                for (int i=0;i<LootWire.SendsPerFrame;i++)
                {
                    Decision? expired = null;
                    foreach (var d in open.Values) if (now >= d.Deadline) { expired = d; break; }
                    if (expired == null) break;
                    Unknown(expired,"timeout",true);
                }
            }
            AdvanceIntents(deadline, LootWire.SendsPerFrame);
            AdvanceFence();
        }

        internal void AdvanceIntents(long deadline, int limit)
        {
            for (int i=0;i<limit && hostIntents.TryPeek(out var next) && channel.Operable;i++)
            {
                // Guarantee progress even when native disposal used the whole frame. Never pop a deferred request.
                if (i != 0 && deadline != long.MaxValue && LootWire.Expired(deadline)) break;
                if (effects.WaitingThrough(next.Through)) break;
                hostIntents.Dequeue();
                Claim(next.Claim,1);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal void Receive(LootRecord r,int sender)
        {
            if (channel.Faulted) return;
            if (channel.IsHost)
            {
                switch (r.Op)
                {
                    case LootOp.Offer: AcceptOffer(r,sender); break;
                    case LootOp.Claim: Claim(r,sender); break;
                    case LootOp.Done: Done(r,sender); break;
                    case LootOp.Applied: Applied(r,sender); break;
                }
            }
            else if (sender == 1)
            {
                switch (r.Op)
                {
                    case LootOp.Grant: Grant(r); break;
                    case LootOp.Commit: Commit(r); break;
                    case LootOp.Deny: Denied(r); break;
                    case LootOp.Quarantine: Quarantine(r); break;
                }
            }
        }

        internal bool Offer(LootRecord? parent,int ordinal,LootSpawn spawn,object actor)
        {
            if (!channel.Operable || !spawn.Valid || ordinal < 0 || ordinal >= LootWire.MaxChildren) return false;
            if (parent == null && serial >= LootWire.RunReceipts) { channel.Fault("receipt-capacity"); return false; }
            string request = parent?.Request ?? NextKey();
            string key = string.Create(CultureInfo.InvariantCulture,$"{request}:{ordinal}");
            var row = new LootRecord(LootOp.Offer,channel.Scope!,Offer:key,
                Parent:parent is { } grant ? request+"~"+grant.Lease : "swap:"+request,Ordinal:ordinal,Spawn:spawn);
            if (stagedOffers.ContainsKey(key) || stagedOffers.Count >= LootWire.MaxOutbox ||
                !effects.StageChild(key,actor,spawn)) { channel.Fault("child-stage"); return false; }
            stagedOffers.Add(key,row);
            if (channel.IsHost) AcceptOffer(row,Self);
            else QueueRecord(row);
            return !channel.Faulted;
        }

        private void AcceptOffer(LootRecord row,int sender)
        {
            if (Member(row.Offer) != sender || row.Id != channel.Scope) return;
            if (offers.TryGetValue(row.Offer,out var old))
            {
                if (old.Offer == row && old.Publication != null) channel.Queue(old.Publication);
                return;
            }
            if (!channel.Operable) return;
            if (offers.Count >= LootWire.RunReceipts) { channel.Fault("receipt-capacity"); return; }
            var child = new Child(row);
            if (row.Parent.StartsWith("swap:",StringComparison.Ordinal))
            {
                if (!LootSpawn.HasItem(row.Spawn.Kind) || row.Ordinal != 0 ||
                    requests.Get(LootWire.RequestIndex(row.Parent.AsSpan(5))) != null) return;
                offers.Add(row.Offer,child);
                PublishChild(child,sender);
                return;
            }
            int split = row.Parent.IndexOf('~');
            if (split <= 0 || requests.Get(LootWire.RequestIndex(row.Parent.AsSpan(0,split))) is not { } d ||
                d.Reply.Op != LootOp.Grant || d.Reply.Recipient != sender ||
                !row.Parent.AsSpan(split+1).SequenceEqual(d.Reply.Lease) ||
                !TryPublication(d.Id,out var source) || source.Spawn.Kind != SliceKind.Equipment ||
                row.Ordinal != (d.Children?.Count ?? 0) || milliseconds() >= d.Deadline) return;
            if (d.Action == ClaimAction.PickUp ? row.Spawn.Kind != SliceKind.Equipment || row.Ordinal >= 4 :
                row.Spawn.Kind is not (SliceKind.Gold or SliceKind.Gem) || row.Spawn.Flag || row.Spawn.Value <= 0) return;
            if (d.Action == ClaimAction.Recycle)
            {
                if (row.Spawn.Value > d.SaleValue-d.OfferedValue) return;
                d.OfferedValue += row.Spawn.Value;
            }
            offers.Add(row.Offer,child);
            (d.Children ??= new()).Add(child);
        }

        private bool PublishChild(Child child,int sender)
        {
            int seq = channel.Publish(child.Offer.Spawn,child.Offer.Offer);
            if (seq == 0) return false;
            child.Sequence = seq;
            child.Publication = channel.live[seq];
            if (!effects.BindChild(channel.Occurrence(seq),seq,child.Offer,sender == Self))
            { channel.Fault("child-binding"); return false; }
            stagedOffers.Remove(child.Offer.Offer);
            child.Acknowledged = sender == Self;
            return true;
        }

        internal bool BindPublished(LootRecord row,int sequence)
        {
            if (row.Offer == "-") return false;
            bool origin = Member(row.Offer) == Self;
            LootRecord offer = row;
            if (origin && (!stagedOffers.TryGetValue(row.Offer,out offer) ||
                offer.Spawn with { X=row.Spawn.X,Y=row.Spawn.Y } != row.Spawn))
            { channel.Fault("missing-staged-child"); return true; }
            if (!effects.BindChild(row.Id,sequence,offer,origin))
            { channel.Fault("child-binding"); return true; }
            if (origin)
            {
                stagedOffers.Remove(row.Offer);
                int split = offer.Parent.IndexOf('~');
                if (split > 0)
                {
                    var ack = new LootRecord(LootOp.Applied,row.Id,offer.Parent[..split],offer.Parent[(split+1)..],
                        Part:string.Create(CultureInfo.InvariantCulture,$"child:{offer.Ordinal}"),Outcome:"applied");
                    childAcks[row.Id] = ack;
                    QueueRecord(ack);
                }
            }
            return true;
        }

        private void DiscardOffers(string request)
        {
            for (int i=0;i<LootWire.MaxChildren;i++)
            {
                string key = string.Create(CultureInfo.InvariantCulture,$"{request}:{i}");
                if (!stagedOffers.Remove(key)) break;
                effects.DiscardChild(key);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Claim(LootRecord claim,int sender)
        {
            if (Member(claim.Request) != sender) return;
            int index = LootWire.RequestIndex(claim.Request);
            if (requests.Get(index) is { } previous)
            {
                if (previous.MatchesClaim(claim)) Reply(previous);
                return;
            }
            if (offers.Count != 0 && offers.TryGetValue(claim.Request+":0",out var swap) &&
                swap.Offer.Parent.StartsWith("swap:",StringComparison.Ordinal)) return;
            if (charged[sender] >= LootWire.OutstandingClaims)
            {
                // Keep no receipt and count no request, or repeated touches at the limit use up the floor.
                var refusal = Refusal(claim,"cap");
                if (sender == Self) Denied(refusal);
                else QueueRecord(refusal);
                return;
            }
            if (requests.Count >= LootWire.RunReceipts || worldRequests >= LootLedger.MaxWorldRequests)
            { channel.Fault("receipt-capacity"); return; }
            var d = new Decision(claim);
            requests.Add(index,d);
            worldRequests++;
            var ledger = channel.Ledger!;
            var reason = "closed";
            if (!Departing && (!intakeClosed || sender == 1 || effects.ApplyingThrough(doorBoundary)) &&
                (!closingSave || sender == 1 || effects.ApplyingThrough(saveBoundary)) && channel.Operable && TryPublication(claim.Id,out var row) && effects.CanReserve(claim.Id,claim.Action))
            {
                long now = milliseconds();
                d.SaleValue = claim.Action == ClaimAction.Recycle ? effects.SaleValue(claim.Id) : 0;
                if (d.SaleValue is >= 0 and <= LootLedger.MaxMoney && ledger.TryGrant(claim.Request,claim.Id,sender,claim.Revision,claim.Action,now,out var lease,out long revision))
                {
                    d.Reply = new(LootOp.Grant,claim.Id,claim.Request,lease,revision,Recipient:sender,Action:claim.Action);
                    leaseKeys[KeySlot(lease)] = lease;
                    d.Deadline = checked(now + LootLedger.LeaseDurationMs);
                    open.Add(claim.Request,d);
                    charged[sender]++;
                    channel.live.Remove(Sequence(claim.Id));
                    Reply(d);
                    return;
                }
                reason = row.Revision != claim.Revision ? "stale" : "busy";
            }
            d.Reply = Refusal(claim,reason);
            Reply(d);
        }

        private LootRecord Refusal(LootRecord claim,string reason)
        {
            channel.Ledger!.TryGet(claim.Id,out var entry);
            string availability = entry?.State switch { LootState.Available => "A", LootState.Reserved => "R",
                LootState.Claimed => "C", LootState.Quarantined => "Q", _ => "T" };
            return new(LootOp.Deny,claim.Id,claim.Request,Revision:entry?.Revision ?? 1,Order:++order,Reason:reason,Availability:availability);
        }

        private void Reply(Decision d)
        {
            var r = d.Reply;
            if (r.Op == LootOp.Grant && r.Recipient == 1) Grant(r,d);
            else if (r.Op == LootOp.Deny && Member(r.Request) == 1 && r.Reason != "cancel") Denied(r);
            else QueueRecord(r);
            if (d.Secondary is { } secondary) QueueRecord(secondary.Row);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Grant(LootRecord grant,Decision? decision = null)
        {
            if (grant.Recipient != Self || Member(grant.Request) != Self) return;
            int index = LootWire.RequestIndex(grant.Request);
            if (decision is { Started:true }) return;
            if (!channel.IsHost && executions.Get(index) is { } old)
            {
                if (grant == old.First && old.Response is { } done) QueueEncoded(done);
                return;
            }
            if (!channel.Operable || !local.TryGetValue(grant.Id,out var claim) || grant.Request != claim.Request ||
                grant.Action != claim.Action || grant.Revision != claim.Revision+1 || !TryPublication(grant.Id,out var row)) return;
            // The host decision already owns the immutable grant and DONE.
            if (channel.IsHost) decision!.Started = true;
            else executions.Add(index,new(grant));
            LootRecord? result;
            try { result = effects.Pick(grant,row.Spawn); }
            catch { result = Witness(grant,"unknown"); }
            if (result.HasValue) Complete(result.Value);
        }

        internal static LootRecord Witness(LootRecord grant,string outcome,int credit=0,int cells=0,int children=0) =>
            new(LootOp.Done,grant.Id,grant.Request,grant.Lease,Outcome:outcome,Credit:credit,Cells:cells,Children:children);

        internal void Complete(LootRecord done)
        {
            if (channel.Faulted || !local.ContainsKey(done.Id)) return;
            if (channel.IsHost)
            {
                if (requests.Get(LootWire.RequestIndex(done.Request)) is { Started:true, Reply.Op:LootOp.Grant } decision) Done(done,1,decision);
                return;
            }
            if (executions.Get(LootWire.RequestIndex(done.Request)) is not { Response:null } e ||
                done.Id != e.First.Id || done.Lease != e.First.Lease) return;
            if (done.Outcome == "applied") channel.economy!.Granted(done.Id,done.Credit);
            e.Used = done.Outcome != "none";
            QueueEncoded(e.Response = EncodeRecord(done));
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Done(LootRecord done,int sender,Decision? decision = null)
        {
            var d = decision ?? requests.Get(LootWire.RequestIndex(done.Request));
            if (d == null || Member(d.Request) != sender || d.Id != done.Id) return;
            if (d.Reply.Op != LootOp.Grant)
            {
                if (SettleLate(d,done) || d.MatchesDone(done) || d.Reply.Op == LootOp.Quarantine && d.Reply.Lease == done.Lease) Reply(d);
                return;
            }
            var g = d.Reply;
            if (g.Lease != done.Lease) return;
            if (milliseconds() >= d.Deadline) { Unknown(d,"timeout",true); return; }
            d.DoneLease = done.Lease;
            d.DoneOutcome = done.Outcome;
            d.DoneCredit = done.Credit;
            d.DoneCells = done.Cells;
            d.DoneChildren = done.Children;
            var ledger = channel.Ledger!;
            if (done.Outcome == "none" && d.Children == null && done.Credit == 0 && done.Cells == 0 && done.Children == 0 &&
                ledger.Abort(g.Id,g.Lease,true,out var cancelled))
            {
                open.Remove(g.Request);
                charged[sender]--;
                d.Reply = new(LootOp.Deny,g.Id,g.Request,Revision:cancelled.Revision,Order:++order,Reason:"cancel",Availability:"A");
                Denied(d.Reply);
                QueueRecord(d.Reply);
                return;
            }
            if (done.Outcome != "applied" || !TryPublication(g.Id,out var row) ||
                g.Action == ClaimAction.Recycle && (long)done.Credit + d.OfferedValue != d.SaleValue ||
                done.Children != (d.Children?.Count ?? 0) || !ValidReward(row.Spawn,g.Action,done) || !ledger.CommitRevision(g.Id,g.Lease,done.Credit,out long revision))
            { Unknown(d,"unknown",true); return; }
            var commit = new LootRecord(LootOp.Commit,g.Id,g.Request,g.Lease,revision,++order,sender,g.Action,Credit:done.Credit,Cells:done.Cells);
            d.Reply = commit;
            channel.Picked(commit,row.Spawn.Kind);
            // The claim is settled. A delivery that waits for the partner's receipt must not use up the picker's limit.
            charged[sender]--;
            bool ownCells = row.Spawn.Kind == SliceKind.Cell && sender == Self;
            if (ownCells) channel.share.Earn(done.Cells,row.Spawn.Flag,!channel.Alone);
            if (row.Spawn.Kind == SliceKind.Cell && !(ownCells && channel.Alone))
            {
                d.BonusCells = row.Spawn.Flag;
                d.Deadline = checked(milliseconds()+LootLedger.LeaseDurationMs);
            }
            else open.Remove(g.Request);
            // Nobody has seen this item before the partner asks for the first snapshot of the room.
            if (channel.ready || !channel.Alone) QueueRecord(commit); // ordered before any secondary outcome
            if (channel.Faulted) return;
            ConfirmLocal(in commit);
            Seal(commit.Id,Sequence(commit.Id),reserved:true);
            if (row.Spawn.Kind == SliceKind.Cell && sender != Self)
                DeliverCells(commit,row.Spawn.Flag,d.Deadline);
            if (d.Children != null)
                foreach (var child in d.Children)
                    if (!PublishChild(child,sender)) break;
            if (done.Credit != 0) channel.economy!.Changed();
        }

        private static bool ValidReward(LootSpawn s,ClaimAction action,LootRecord done) => s.Kind switch
            {
                SliceKind.Equipment => done.Cells == 0 && (action == ClaimAction.PickUp ? done.Credit == 0 && done.Children <= 4 :
                    action == ClaimAction.Recycle && (done.Children == 0 || done.Credit == 0)),
                SliceKind.Gold or SliceKind.Gem => action == ClaimAction.PickUp && done.Children == 0 && done.Cells == 0 && (done.Credit == s.Value || s.Flag && done.Credit == 0),
                SliceKind.Treasure => action == ClaimAction.PickUp && done.Children == 0 && done.Cells == 0 && done.Credit > 0,
                SliceKind.Cell => action == ClaimAction.PickUp && done.Children == 0 && done.Credit == 0 && done.Cells == s.Value,
                _ => false
            };

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Commit(LootRecord commit)
        {
            int slot = Sequence(commit.Id)-1;
            if (awards.Get(slot) is { } prior)
            {
                if (prior.Response is { } ack && commit == prior.First && !channel.IsHost) QueueEncoded(ack);
                return;
            }
            if (!TryPublication(commit.Id,out var row) || Member(commit.Request) != commit.Recipient ||
                commit.Revision <= row.Revision || !ValidReward(row.Spawn,commit.Action,commit)) return;
            awards.Add(slot,row.Spawn.Kind == SliceKind.Cell ? new(commit) : ConsumedWithoutAck);
            channel.Picked(commit,row.Spawn.Kind);
            ConfirmLocal(in commit);
            channel.economy!.Decided(commit.Id,true);
            Seal(commit.Id,slot+1);
            if (commit.Recipient == Self || row.Spawn.Kind != SliceKind.Cell) return;
            if (!sealedCells.TryGetValue(commit.Id,out var seal) || seal != (commit.Request,commit.Lease))
                DeliverCells(commit,row.Spawn.Flag,checked(milliseconds()+LootLedger.LeaseDurationMs));
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void DeliverCells(LootRecord commit,bool flag,long deadline)
        {
            // Removing the pending callback and storing the terminal before native
            // prevents re-entrance. Only a proved absent hero can re-arm this work.
            waitingCells.Remove(commit.Id);
            string? outcome;
            bool tried = milliseconds() < deadline;
            try { outcome = tried ? effects.GiveCells(commit.Cells,flag) : "unknown"; }
            catch { outcome = "unknown"; }
            if (channel.IsHost ? !tried : tried && outcome != null) channel.share.Take(channel.IsHost ? -commit.Cells : commit.Cells,flag);
            if (outcome == null && waitingCells.Count < LootWire.OutstandingClaims)
            {
                waitingCells.Add(commit.Id,(commit,flag,deadline));
                return;
            }
            var applied = new LootRecord(LootOp.Applied,commit.Id,commit.Request,commit.Lease,Part:"cells",Outcome:outcome ?? "unknown");
            if (channel.IsHost) Applied(applied,1);
            else QueueEncoded(awards.Get(Sequence(commit.Id)-1)!.Response = EncodeRecord(applied));
        }

        private void ConfirmLocal(in LootRecord commit)
        {
            if (commit.Recipient == Self && commit.Action == ClaimAction.PickUp &&
                local.TryGetValue(commit.Id,out var claim) && claim.Request == commit.Request && claim.Action == commit.Action)
                effects.ConfirmPickup(in commit);
        }

        private void Applied(LootRecord applied,int sender)
        {
            if (applied.Part.StartsWith("child:",StringComparison.Ordinal) &&
                requests.Get(LootWire.RequestIndex(applied.Request)) is { } parent && parent.Reply.Op == LootOp.Commit &&
                parent.Reply.Lease == applied.Lease && parent.Reply.Recipient == sender &&
                int.TryParse(applied.Part.AsSpan(6),out int ordinal) && ordinal >= 0 &&
                parent.Children is { } children && ordinal < children.Count &&
                children[ordinal].Sequence == Sequence(applied.Id) && applied.Outcome == "applied")
            {
                children[ordinal].Acknowledged = true;
                return;
            }
            if (applied.Part != "cells" || !open.TryGetValue(applied.Request,out var d) ||
                d.Reply.Op != LootOp.Commit || sender == d.Reply.Recipient || d.Reply.Id != applied.Id ||
                d.Reply.Lease != applied.Lease || d.Delivered) return;
            d.Delivered = true;
            if (applied.Outcome == "applied") open.Remove(applied.Request);
            else Unknown(d,"unknown",true);
        }

        private void Unknown(Decision d,string reason,bool send)
        {
            var r = d.Reply;
            // The bounded floor receipts (awards/sealedCells) fence replays. Only live leases use slots.
            if (!open.Remove(r.Request)) return;
            if (r.Op == LootOp.Commit)
            {
                if (r.Recipient == Self) channel.share.Undelivered(r.Cells,d.BonusCells);
                d.Secondary = new(new(LootOp.Quarantine,r.Id,r.Request,r.Lease,r.Revision,++order,Part:"cells",Reason:reason));
                if (send) QueueRecord(d.Secondary.Row);
                return;
            }
            charged[r.Recipient]--;
            if (!channel.Ledger!.Abort(r.Id,r.Lease,false,out var held)) throw new InvalidOperationException("lost native lease");
            d.Reply = new(LootOp.Quarantine,r.Id,r.Request,r.Lease,held.Revision,++order,Part:"pickup",Reason:reason);
            Quarantine(d.Reply);
            if (send) QueueRecord(d.Reply);
        }

        private void Denied(LootRecord deny)
        {
            if (local.TryGetValue(deny.Id,out var claim) && claim.Request == deny.Request)
            { local.Remove(deny.Id); effects.Release(deny.Id); }
            if (deny.Availability == "A" && TryPublication(deny.Id,out var row) && deny.Revision > row.Revision)
            {
                row = row with { Revision = deny.Revision };
                Remember(row);
                if (channel.IsHost) channel.live[Sequence(deny.Id)] = row.Encode();
            }
        }

        private void Quarantine(LootRecord r)
        {
            if (r.Part == "cells")
            {
                var prior = awards.Get(Sequence(r.Id)-1);
                if (prior == null && !TryPublication(r.Id,out _)) return;
                if (prior != null && (prior.First.Request != r.Request || prior.First.Lease != r.Lease)) return;
                sealedCells.TryAdd(r.Id,(r.Request,r.Lease));
                waitingCells.Remove(r.Id);
                return;
            }
            int slot = Sequence(r.Id)-1;
            if (r.Part != "pickup" || awards.Get(slot) != null) return;
            awards.Add(slot,new(r));
            channel.economy!.Decided(r.Id,false);
            if (Member(r.Request) == Self && stagedOffers.Count != 0) DiscardOffers(r.Request);
            if (channel.IsHost && requests.Get(LootWire.RequestIndex(r.Request)) is { Children:not null } request)
                foreach (var child in request.Children) effects.DiscardChild(child.Offer.Offer);
            Seal(r.Id,slot+1);
        }

        private void Seal(string id,int seq,bool reserved = false)
        {
            Forget(id);
            if (channel.IsHost)
            {
                // Grant already removed a reserved occurrence from the snapshot.
                if (!reserved) channel.live.Remove(seq);
                channel.published.Remove(seq);
                effects.Consume(id);
            }
            else
            {
                channel.retired.Add(seq);
                channel.RemoveReplica(seq,id);
            }
        }

        internal void Cut()
        {
            CancelDoor();
            AbandonWaiting();
            while (open.Count != 0) Unknown(open.Values.First(),"cut",false);
            foreach (var (id,claim) in local)
            {
                effects.Release(id);
                // The COMMIT that removes this copy cannot reach a closed loot world. The hidden coin must not pay again.
                if (!channel.IsHost && executions.Get(LootWire.RequestIndex(claim.Request)) is { Used:true }) channel.RemoveReplica(Sequence(id),id);
            }
            local.Clear();
            hostIntents.Clear();
            channel.economy?.ForgetGrants();
        }

        internal void AbandonWaiting()
        {
            foreach (var delivery in waitingCells.Values)
            {
                var commit = delivery.Commit;
                // The host's own share of a guest pickup, touched while he was walking through a door. He still gets it.
                if (channel.IsHost) channel.share.Take(-commit.Cells,delivery.Flag);
                sealedCells.TryAdd(commit.Id,(commit.Request,commit.Lease));
                int slot = Sequence(commit.Id)-1;
                var receipt = awards.Get(slot);
                if (receipt == null) awards.Add(slot,receipt = new(commit)); // pending remote-picker delivery on host
                receipt.Response = EncodeRecord(new(LootOp.Applied,commit.Id,commit.Request,commit.Lease,Part:"cells",Outcome:"unknown"));
            }
            waitingCells.Clear();
        }

        internal void RetireAttempt()
        {
            foreach (var decision in open.Values) channel.LogRetirement(decision.Id,Member(decision.Request),"grant");
            foreach (var row in waitingCells.Values) channel.LogRetirement(row.Commit.Id,Self,"cells");
            foreach (var intent in local.Values)
                if (!open.ContainsKey(intent.Request)) channel.LogRetirement(intent.Id,Self,"intent");
            foreach (var offer in stagedOffers.Values) channel.LogRetirement(offer.Offer,Self,"child");
            ForgetExitReceipts();
            ChangeFloor();
            requests.Clear();
            offers.Clear();
            serial = 0;
            order = 0;
        }

        internal void ChangeFloor()
        {
            Cut();
            foreach (var key in stagedOffers.Keys) effects.DiscardChild(key);
            stagedOffers.Clear();
            childAcks.Clear();
            lastPublication = null;
            publications.Clear(); executions.Clear(); awards.Clear(); sealedCells.Clear();
            Array.Clear(charged);
            worldRequests = 0;
        }

        // Protocol 111 closes the door only after the peer has drained its claims,
        // DONEs, secondary cell awards and wallet. Retain the issuing ledger for
        // unanswered old claims, never grant from it or touch a replacement floor.
        private LootLedger? exitLedger;
        private string? exitScope;
        internal bool HasExitReceipts => exitLedger != null;
        internal void FenceExit()
        {
            if (!channel.IsHost || channel.Faulted) return;
            exitLedger = channel.Ledger;
            exitScope = channel.Scope;
        }

        internal void ForgetExitReceipts()
        {
            exitLedger = null;
            exitScope = null;
        }

        private bool DenyClosed(LootRecord claim)
        {
            if (claim.Op != LootOp.Claim || Member(claim.Request) != 2 || exitLedger == null ||
                !exitLedger.TryGet(claim.Id,out var entry)) return false;
            if (requests.Count >= LootWire.RunReceipts) { channel.Fault("receipt-capacity"); return true; }
            var availability = entry.State switch { LootState.Available => "A", LootState.Reserved => "R",
                LootState.Claimed => "C", LootState.Quarantined => "Q", _ => "T" };
            var d = new Decision(claim) { Reply = new(LootOp.Deny,claim.Id,claim.Request,Revision:entry.Revision,
                Order:++order,Reason:"closed",Availability:availability) };
            requests.Add(LootWire.RequestIndex(claim.Request),d);
            Reply(d);
            channel.ExitLog("settled",d.Reply,availability);
            return true;
        }

        internal bool ReplayClosed(string line,int sender)
        {
            if (!channel.IsHost || channel.Faulted || sender != 2 || !LootWire.Fits(line,"")) return false;
            int start = line.IndexOf('|'), end = start < 0 ? -1 : line.IndexOf('|',start+1);
            if (end < 0) return false;
            var id = line.AsSpan(start+1,end-start-1);
            if (line.AsSpan(0,start) is "LOOT_OFFER")
            {
                var offerScope = !id.IsEmpty && id[0] == '~' ? LootWire.ExpandScope(id).AsSpan() : id;
                if (!LootWire.TryRecord("LOOT_OFFER",line.AsSpan(start+1),offerScope,out var offer) || Member(offer.Offer) != sender) return false;
                if (!offers.TryGetValue(offer.Offer,out var child)) return ReturnSwap(offer);
                if (offer != child.Offer || child.Publication == null) return false;
                channel.Queue(child.Publication);
                return true;
            }
            int colon = id.LastIndexOf(':');
            if (colon < 32) return false;
            var oldScope = id[0] == '~' ? LootWire.ExpandScope(id[..colon]).AsSpan() : id[..colon];
            if (!LootWire.TryRecord(line.AsSpan(0,start),line.AsSpan(start+1),oldScope,out var r) ||
                r.Op is not (LootOp.Claim or LootOp.Done)) return false;
            if (requests.Get(LootWire.RequestIndex(r.Request)) is not { } d)
                return oldScope.SequenceEqual(exitScope) && DenyClosed(r);
            if (Member(d.Request) == sender && SettleLate(d,r)) { Reply(d); return true; }
            if (Member(d.Request) != sender || d.Reply.Op == LootOp.Grant || d.Id != r.Id ||
                !(d.MatchesClaim(r) || d.MatchesDone(r) || r.Op == LootOp.Done && d.Reply.Op == LootOp.Quarantine && r.Lease == d.Reply.Lease)) return false;
            Reply(d);
            return true;
        }
    }
}
