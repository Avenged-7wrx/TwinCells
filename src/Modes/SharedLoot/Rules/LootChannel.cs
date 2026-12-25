using System.Globalization;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace TwinCells.Modes.SharedLoot;

// Owned by the main thread. The queue is outbound deltas only. Receive applies each record inline.
internal sealed partial class LootChannel(bool host, string coop, Action<string> send, Action<string, LootSpawn> spawn, Action<string> log)
{
    private string? scope;
    private object? link;
    private int sequence;
    private readonly ImmutableSortedDictionary<int,string>.Builder live = ImmutableSortedDictionary.CreateBuilder<int,string>();
    private Dictionary<int,(LootSpawn Item,LinkedListNode<int> Node)> seen = new();
    // OPEN appends a boundary. Visiting an ID moves it behind the boundary.
    // After END the remaining prefix is exactly the missing IDs, even across interrupted cuts.
    private LinkedList<int> members = new();
    private LinkedListNode<int>? boundary;
    private HashSet<int> retired = new();
    private bool ended;
    private Dictionary<int,LootSpawn> published = new();
    private readonly Queue<string> outbox = new();
    private readonly Queue<string> retirements = new();
    private bool ready, opened, complete, sendFault, preparing;
    private bool sendRecut, sendRecutAck, awaitRecut;
    private int expected, received, lastSnapshotId, snapshotIndex, snapshotCount;
    private int hostCut, clientCut;
    private string cutPrefix = "";
    private object? cutLink;
    private ImmutableSortedDictionary<int,string>? snapshot;
    private ImmutableSortedDictionary<int,string>.Enumerator cursor;
    internal bool Faulted { get; private set; }
    internal int SnapshotReceipts { get; private set; }
    internal string? Scope => scope;
    internal LootLedger? Ledger { get; private set; }
    internal bool TracePickups;
    private void Picked(LootRecord commit,SliceKind kind)
    {
        if (TracePickups) log($"picked id={commit.Id} kind={kind} role={(commit.Recipient == 1 ? "host" : "client")}");
    }
    private void ExitLog(string stage,LootRecord r,string state) =>
        log($"exit-{stage} id={r.Id} request={r.Request} state={state}");
    internal Action? BeforeSnapshot;
    internal Func<long,bool>? AdvanceSnapshot;
    internal Action? BeginClientCut;
    internal Func<long,bool>? FinishClientCut;
    internal Action<string,int,int>? Relocate;
    internal Action<string>? Despawn;
    internal Func<string,bool>? HasActor;
    internal Action? OnFault;
    internal bool Settled => !Faulted && !awaitingWallet && (host ? ready && snapshot == null : complete) && (economy?.Ready ?? true);
    internal bool IdleSender => outbox.Count == 0 && retirements.Count == 0;
    internal bool NeedsFrame => previousBatch != 0 || immediateSends != 0 || !IdleSender || sendFault || sendRecut || sendRecutAck || snapshot != null ||
        preparing || ended && !complete || transactions is { NeedsFrame: true } || economy is { NeedsFrame: true } || share.Pending;
    internal string Occurrence(int id) => transactions?.KnownOccurrence(id) ?? scope + ":" + id.ToString(CultureInfo.InvariantCulture);

    internal void Enter(LootWorld world, object connection)
    {
        if (Faulted || !world.Valid || world.Coop != coop || !PrepareAttempt(world)) return;
        string next = world.Scope;
        if (scope == next && ReferenceEquals(link, connection)) return;
        // Disconnect emptied the sender. Until Enter only ReplayClosed can enqueue on
        // this host. Keep those replies ahead of READY on the same link and attempt.
        bool keepExitReplies = link == null && ReferenceEquals(cutLink, connection) && transactions?.HasExitReceipts == true;
        if (scope != next || !ReferenceEquals(cutLink, connection))
        {
            hostCut = clientCut = 0;
            cutPrefix = "";
            cutLink = connection;
        }
        if (scope != next)
        {
            transactions?.ChangeFloor();
            if (transactions != null) transactions.WireScope = LootWire.PackScope(next);
            live.Clear();
            seen = new();
            members = new(); boundary = null;
            retired = new(); published = new();
            sequence = 0;
            if (host) Ledger = new LootLedger(world,transactions != null,economy?.Bank);
        }
        scope = next;
        link = connection;
        ResetExchange(keepExitReplies);
        Queue("LOOT_READY|" + scope);
    }

    // A CSF closure can be one-sided while the physical connection survives. The marker
    // precedes the fresh READY in the same reliable stream and invalidates the other half's cut.
    internal void Reopen(LootWorld world, object connection)
    {
        Enter(world, connection);
        if (Faulted) return;
        ResetExchange();
        if (host) hostCut = checked(hostCut + 1);
        else clientCut = checked(clientCut + 1);
        UpdatePrefix();
        sendRecut = true;
        sendRecutAck = host;
        awaitRecut = !host;
        Queue("LOOT_READY|" + scope);
    }

    internal void AnnounceFault() => sendFault = Faulted;

    internal void Disconnect()
    {
        transactions?.Cut();
        link = null;
        Alone = false;
        ResetExchange();
    }

    private void ResetExchange(bool keepExitReplies = false)
    {
        transactions?.CancelDoor();
        transactions?.ResetSave();
        awaitingWallet = RequireWalletAck;
        economy?.ResetExchange();
        if (snapshot != null) cursor.Dispose();
        snapshot = null;
        preparing = false;
        if (boundary != null) members.Remove(boundary);
        boundary = null;
        ended = false;
        if (!keepExitReplies) outbox.Clear();
        retirements.Clear();
        ready = opened = complete = answered = false;
        sendRecut = sendRecutAck = awaitRecut = false;
        expected = received = lastSnapshotId = 0;
    }

    internal void ReplayReady()
    {
        if (!Faulted && !host && link != null && scope != null) Queue("LOOT_READY|" + scope);
    }

    internal int Author(LootSpawn item) => Publish(item,"-");

    private int Publish(LootSpawn item,string offer)
    {
        if (Faulted || !host || scope == null || !item.Valid) return 0;
        if (sequence == LootLedger.MaxWorldRequests || live.Count == LootLedger.MaxWorldEntries)
        {
            Fault("world-capacity");
            return 0;
        }
        int id = sequence + 1;
        string body = item.Encode();
        var kind = item.Kind switch { SliceKind.Equipment => LootKind.Equipment, SliceKind.Cell => LootKind.Cells, _ => LootKind.Gold };
        if (Ledger == null || !Ledger.TrySpawn(id.ToString(CultureInfo.InvariantCulture), kind,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))), out var entry))
        { Fault("ledger-capacity"); return 0; }
        sequence = id;
        string occurrence = entry.Id;
        string line = transactions?.Publication(occurrence,item,entry.Revision,offer) ?? "LOOT_SPAWN|" + occurrence + "|" + body;
        if (!LootWire.Fits(line, body)) { Fault("size"); return 0; }
        live.Add(id,line);
        published.Add(id,item);
        if (ready) Queue(line);
        if (TracePickups) log(FormattableString.Invariant($"author id={occurrence} kind={item.Kind} x={item.X} y={item.Y} value={item.Value}"));
        return id;
    }

    internal void Retire(int id)
    {
        if (!live.ContainsKey(id)) return;
        string? removal = null;
        if (transactions != null)
        {
            string occurrence = Occurrence(id);
            if (Ledger == null || !Ledger.TryGet(occurrence,out var entry) || entry.State != LootState.Available ||
                !Ledger.TryRetire(occurrence,entry.Revision,out var retiredEntry)) return;
            removal = new LootRecord(LootOp.Retire,occurrence,Revision:retiredEntry.Revision,Reason:"lost").Encode();
            transactions.Forget(occurrence);
        }
        live.Remove(id);
        published.Remove(id);
        if (ready) Queue(removal ?? "LOOT_RETIRE|" + Occurrence(id), true);
        if (transactions == null)
        {
            string occurrence = Occurrence(id);
            Ledger?.RetirePublished(id.ToString(CultureInfo.InvariantCulture), occurrence);
        }
    }

    internal void UpdatePosition(int id,int x,int y)
    {
        if (!published.TryGetValue(id,out var item) || item.X == x && item.Y == y) return;
        var moved = item with { X = x, Y = y };
        if (!moved.Valid) { Fault("floor-position"); return; }
        published[id] = moved;
        if (transactions == null) live[id] = "LOOT_SPAWN|" + Occurrence(id) + "|" + moved.Encode();
        else if (live.ContainsKey(id)) live[id] = transactions.Move(Occurrence(id),moved);
    }

    private void UpdatePrefix() => cutPrefix = FormattableString.Invariant($"@{hostCut}.{clientCut}|");

    private void Freeze()
    {
        preparing = false;
        ready = true;
        economy?.OpenExchange();
        // Persistent root: publication/retirement during emission cannot change this cut.
        snapshot = live.ToImmutable();
        snapshotCount = snapshot.Count;
        cursor = snapshot.GetEnumerator();
        snapshotIndex = -1;
    }

    private void SendCut(string line)
    {
        send(cutPrefix.Length == 0 ? line : line.Insert(line.IndexOf('|') + 1, cutPrefix));
    }

    private int immediateSends, previousBatch;
    internal Action? FlushPickupPacket;

    // Avoid the next frame's outbound batch on an idle, settled reliable stream.
    // Backlog, snapshots and retirement fences retain their original ordering.
    private void QueuePickup(string line) => QueueOrSendIdle(line);

    private bool QueueOrSendIdle(string line)
    {
        if (FlushPickupPacket != null && Settled && economy?.NeedsFrame != true && IdleSender && !sendRecut && !sendRecutAck &&
            !awaitRecut && immediateSends + previousBatch < LootWire.SendsPerFrame)
        {
            immediateSends++;
            send(line);
            FlushPickupPacket?.Invoke();
            return true;
        }
        Queue(line);
        return false;
    }

    private void Queue(string line,bool retirement = false)
    {
        if (outbox.Count + retirements.Count >= LootWire.MaxOutbox) Fault("outbox-overflow");
        else (retirement ? retirements : outbox).Enqueue(line);
    }

    internal void Fault(string why, bool notify = true)
    {
        if (Faulted) return;
        Faulted = true;
        transactions?.ForgetExitReceipts();
        transactions?.Cut();
        OnFault?.Invoke();
        ResetExchange();
        sendFault = notify;
        log("off reason=" + why);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal void Receive(object connection, int seat, string line, int framedTagLength = 0)
    {
        if (Faulted || !ReferenceEquals(link, connection) || (host ? seat is < 2 or > 4 : seat != 1) ||
            framedTagLength == 0 && !LootWire.Fits(line, "")) return;
        if (line.StartsWith("LOOT_OFF|",StringComparison.Ordinal) && line.AsSpan(9).SequenceEqual(coop)) { Fault("peer", false); return; }
        if (scope == null) return;
        int sep = framedTagLength == 0 ? line.IndexOf('|') : framedTagLength;
        if (sep < 0) return;
        var tag = line.AsSpan(0, sep);
        var rest = line.AsSpan(sep + 1);
        if (tag.SequenceEqual("LOOT_RECUT") && rest.StartsWith(scope, StringComparison.Ordinal) &&
            rest.Length > scope.Length && rest[scope.Length] == '|' &&
            int.TryParse(rest[(scope.Length + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int request))
        {
            if (request <= (host ? clientCut : hostCut))
            {
                if (host && request == clientCut) sendRecutAck = true;
                return;
            }
            // Both peers can reopen before either marker arrives. Preserve our own
            // outstanding request while accepting the other half of the new cut.
            bool announce = sendRecut;
            bool waiting = awaitRecut;
            transactions?.Cut();
            ResetExchange();
            sendRecut = announce;
            awaitRecut = waiting;
            if (host) clientCut = request; else hostCut = request;
            UpdatePrefix();
            if (host) sendRecutAck = true;
            else
            {
                // The host may have missed our marker while its CSF authority was closed.
                sendRecut = clientCut != 0;
                awaitRecut = clientCut != 0;
                ReplayReady();
            }
            return;
        }
        if (!host && tag.SequenceEqual("LOOT_RECUT_ACK"))
        {
            int dot = rest.IndexOf('.');
            int end = rest.IndexOf('|');
            if (dot <= 1 || end <= dot || rest[0] != '@' || !rest[(end+1)..].SequenceEqual(scope) ||
                !int.TryParse(rest[1..dot],NumberStyles.None,CultureInfo.InvariantCulture,out int h) ||
                !int.TryParse(rest[(dot+1)..end],NumberStyles.None,CultureInfo.InvariantCulture,out int c) ||
                h < hostCut || c != clientCut) return;
            if (h > hostCut)
            {
                ResetExchange();
                hostCut = h;
                UpdatePrefix();
                ReplayReady();
            }
            awaitRecut = false;
            return;
        }
        // A competing claim must not overtake older local requests deferred by the last flush.
        if (host && transactions != null)
            transactions.AdvanceIntents(long.MaxValue, tag is "LOOT_CLAIM" ? LootWire.OutstandingClaims : LootWire.SendsPerFrame);
        if (transactions != null && tag is "LOOT_DEPART" or "LOOT_SAVED")
        {
            if (host == (tag is "LOOT_DEPART") && rest.Length > scope.Length && rest[scope.Length] == '|' &&
                rest[..scope.Length].SequenceEqual(scope) &&
                long.TryParse(rest[(scope.Length+1)..],NumberStyles.None,CultureInfo.InvariantCulture,out long number) && number > 0)
                OnDeparture?.Invoke(number);
            return;
        }
        if (transactions != null && tag is "LOOT_FENCE" or "LOOT_FENCE_ACK")
        {
            transactions.ReceiveFence(tag,rest);
            return;
        }
        if (economy != null && tag is "LOOT_WALLET" or "LOOT_GAIN" or "LOOT_SPEND")
        {
            economy.Receive(tag,rest);
            return;
        }
        if (transactions != null && tag is "LOOT_CLAIM" or "LOOT_GRANT" or "LOOT_DONE" or "LOOT_COMMIT" or
                "LOOT_DENY" or "LOOT_APPLIED" or "LOOT_QUARANTINE" or "LOOT_OFFER")
        {
            if (!host && tag is "LOOT_COMMIT" && rest.IndexOf('!') is >= 0 and var split)
            {
                if (LootWire.FitsPayload(rest) && Economy.TryCommitWallet(rest[(split+1)..],out var wallet) &&
                    LootWire.TryRecord(tag,rest[..split],scope,out var terminal,transactions))
                {
                    transactions.Receive(terminal,1);
                    economy!.Accept(wallet);
                }
                return;
            }
            if (LootWire.TryRecord(tag,rest,scope,out var record,transactions)) transactions.Receive(record,host ? 2 : 1);
            else transactions.ReplayClosed(line,host ? 2 : 1);
            return;
        }
        if (host)
        {
            if (!tag.SequenceEqual("LOOT_READY") || !rest.SequenceEqual(scope)) return;
            if (ready || preparing) { if (ready) economy?.Changed(); log("ready-replay scope=" + scope); return; }
            answered = true;
            BeforeSnapshot?.Invoke();
            if (Faulted) return;
            if (AdvanceSnapshot != null) preparing = true;
            else Freeze();
            return;
        }
        // Either endpoint can finish loading first. The host invites on entry, once.
        if (tag.SequenceEqual("LOOT_READY") && rest.SequenceEqual(scope)) { if (!opened) ReplayReady(); return; }
        if (awaitRecut || !rest.StartsWith(cutPrefix, StringComparison.Ordinal)) return;
        rest = rest[cutPrefix.Length..];
        if (!rest.StartsWith(scope, StringComparison.Ordinal)) return;
        var scoped = rest;
        rest = rest[scope.Length..];
        if (tag.SequenceEqual("LOOT_SPAWN"))
        {
            if (!opened || rest.IsEmpty || rest[0] != ':') return;
            int split = rest.IndexOf('|');
            if (split < 2 || !int.TryParse(rest[1..split], NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
                id is < 1 or > LootLedger.MaxWorldRequests) return;
            LootSpawn item;
            LootRecord record = default;
            if (transactions != null)
            {
                if (!LootWire.TryRecord(tag,scoped,scope,out record)) { Fault("invalid-spawn"); return; }
                item = record.Spawn;
                if (!retired.Contains(id) && !transactions.Observe(record)) return;
            }
            else if (!LootSpawn.TryRead(rest[(split+1)..], out item)) { Fault("invalid-spawn"); return; }
            if (!ended)
            {
                if (id <= lastSnapshotId || ++received > expected) { Fault("snapshot-order"); return; }
                lastSnapshotId = id;
            }
            string occurrence = Occurrence(id);
            if (retired.Contains(id)) return;
            if (seen.TryGetValue(id, out var prior))
            {
                if (prior.Item != item && (ended || prior.Item with { X=item.X, Y=item.Y } != item))
                { Fault("occurrence-changed"); return; }
                members.Remove(prior.Node);
                members.AddLast(prior.Node);
                seen[id] = (item,prior.Node);
                if (ended || HasActor?.Invoke(occurrence) != false)
                {
                    if (!ended) Relocate?.Invoke(occurrence,item.X,item.Y);
                    if (transactions != null && record.Offer != "-") transactions.ReplayChildAck(occurrence);
                    return;
                }
            }
            else seen.Add(id,(item,members.AddLast(id)));
            // Reserve before crossing the native boundary. An unknown outcome is never retried.
            if (transactions?.BindPublished(record,id) != true) spawn(occurrence, item);
            if (TracePickups) log(FormattableString.Invariant($"materialized id={occurrence} kind={item.Kind} x={item.X} y={item.Y} value={item.Value}"));
        }
        else if (tag.SequenceEqual("LOOT_OPEN") && !opened && rest.Length >= 2 && rest[0] == '|' &&
            int.TryParse(rest[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n is >= 0 and <= LootLedger.MaxWorldEntries)
        {
            expected = n;
            opened = true;
            boundary = members.AddLast(0);
            BeginClientCut?.Invoke();
        }
        else if (transactions != null && tag is "LOOT_RETIRE" && LootWire.TryRecord(tag,scoped,scope,out var record))
        {
            int seq = Sequence(record.Id);
            retired.Add(seq);
            transactions.Forget(record.Id);
            RemoveReplica(seq,record.Id);
        }
        else if (transactions == null && tag.SequenceEqual("LOOT_RETIRE") && rest.Length >= 2 && rest[0] == ':' &&
            int.TryParse(rest[1..],NumberStyles.None,CultureInfo.InvariantCulture,out int id) && id is >= 1 and <= LootLedger.MaxWorldRequests)
        {
            retired.Add(id);
            RemoveReplica(id);
        }
        else if (tag.SequenceEqual("LOOT_END") && opened && !ended && rest.IsEmpty)
        {
            if (expected != received) { Fault("snapshot-count"); return; }
            ended = true;
            FinishCut(LootWire.Deadline(),1);
        }
    }

    private void RemoveReplica(int id,string? occurrence = null)
    {
        if (!seen.Remove(id,out var prior)) return;
        members.Remove(prior.Node);
        Despawn?.Invoke(occurrence ?? Occurrence(id));
    }

    private void FinishCut(long deadline,int limit)
    {
        for (int i=0; members.First != boundary; i++)
        {
            if (i == limit || i != 0 && LootWire.Expired(deadline)) return;
            RemoveReplica(members.First!.Value);
        }
        if (FinishClientCut != null && !FinishClientCut(deadline)) return;
        members.Remove(boundary!);
        boundary = null;
        complete = true;
        share.PartnerOpened();
        AcknowledgeWallet();
        log("snapshot-applied scope=" + scope + " count=" + received);
    }

    internal void Flush() => FlushUntil(LootWire.Deadline());

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal void FlushUntil(long deadline)
    {
        int carried = immediateSends;
        previousBatch = 0;
        if (sendFault)
        {
            sendFault = false;
            send("LOOT_OFF|" + coop);
            return;
        }
        transactions?.Advance(deadline);
        if (ended && !complete && !LootWire.Expired(deadline)) FinishCut(deadline,LootWire.CutSteps);
        if (preparing && !LootWire.Expired(deadline))
        {
            if (AdvanceSnapshot!(deadline) && !Faulted) Freeze();
            if (LootWire.Expired(deadline)) return;
        }
        economy?.FlushReports();
        bool cutting = snapshot != null;
        int sent = immediateSends;
        // Advance can now flush a door ACK itself. Like a queued ACK, it also
        // occupies a slot for sends following this pass (including FinishReceive).
        previousBatch = sent - carried;
        immediateSends = 0;
        for (int n = sent; n < LootWire.SendsPerFrame && !Faulted; n++)
        {
            if (sendRecut) { sendRecut = false; send(FormattableString.Invariant($"LOOT_RECUT|{scope}|{(host ? hostCut : clientCut)}")); }
            else if (sendRecutAck) { sendRecutAck = false; SendCut("LOOT_RECUT_ACK|" + scope); }
            // A queued or frozen SPAWN may still be in flight. Announce its
            // retirement first, including across a frame boundary inside a cut.
            else if (retirements.TryDequeue(out var retirement)) SendCut(retirement);
            else if (snapshot != null)
            {
                if (LootWire.Expired(deadline)) break;
                if (snapshotIndex == -1) SendCut("LOOT_OPEN|" + scope + "|" + snapshotCount.ToString(CultureInfo.InvariantCulture));
                else if (cursor.MoveNext()) SendCut(cursor.Current.Value);
                else
                {
                    SendCut("LOOT_END|" + scope);
                    SnapshotReceipts++;
                    log("snapshot-sent scope=" + scope + " count=" + snapshotCount);
                    cursor.Dispose();
                    snapshot = null;
                }
                snapshotIndex++;
            }
            else if (outbox.TryDequeue(out var line))
            {
                if (line.StartsWith("LOOT_SPAWN|", StringComparison.Ordinal) || line.StartsWith("LOOT_RETIRE|", StringComparison.Ordinal)) SendCut(line);
                else send(line);
            }
            // After every queued COMMIT: the total includes them.
            else if (share.Pending && Attempt is { } attempt) send(share.Announce(attempt,link != null && !Alone && (host ? ready : opened),"\n"));
            else if (economy?.SendWallet() != true) break;
            previousBatch++;
            if (cutting && LootWire.Expired(deadline)) break;
        }
    }
}
