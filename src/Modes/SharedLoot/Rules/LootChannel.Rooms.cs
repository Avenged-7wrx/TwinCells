namespace TwinCells.Modes.SharedLoot;

// The two players may stand in different rooms of one floor. The ledger follows the host's room and stays usable there.
internal sealed partial class LootChannel
{
    private readonly LootShare share = new();

    // Host: the partner is in another room, or has come back and has not asked for the snapshot yet. The host settles his own
    // pickups through the ledger. Nothing waits for a receipt that a closed loot world cannot send.
    internal bool Alone { get; private set; }
    // The partner has asked for a snapshot since he left. A request from before that says nothing about him now.
    private bool answered;
    internal bool Answered => answered;
    internal bool Operable => Settled || Alone && !Faulted && link != null && snapshot == null && !preparing;

    internal void PartnerLeft()
    {
        if (!host || Alone || link == null) return;
        Alone = true;
        answered = false;
        transactions?.PartnerLeft();
        economy?.Changed(); // his next wallet goes to the other room
    }
    internal void PartnerIsBack() => Alone = false;

    private string? Attempt => economy is { Active:true } live ? FormattableString.Invariant($"{coop}.{live.Attempt}") : null;
    internal bool ShareDue => share.Due;
    internal void EarnShare(int cells,bool bonus) => share.Earn(cells,bonus,false);
    internal void PayShare(Func<int,bool,string?> give) => share.Pay(give,log);

    internal void ReceiveShare(ReadOnlySpan<char> body)
    {
        Span<Range> f = stackalloc Range[4];
        if (Faulted || !LootWire.FitsPayload(body) || body.Split(f,'|') != 3 || !body[f[0]].SequenceEqual(Attempt) ||
            !LootWire.Unsigned(body[f[1]],out long plain) || !LootWire.Unsigned(body[f[2]],out long bonus)) return;
        // The total includes every COMMIT ahead of it in the stream. A delivery still waiting for the hero is one of them.
        if (!host) transactions?.AbandonWaiting();
        share.Owe(plain,bonus);
    }

    // One purse in two rooms. The host's bank goes to the guest as LOOT_BANK|attempt|wallet, and the guest's journal to the host as
    // LOOT_PURSE|attempt|number|amount (amount 0: a gain total, otherwise a purchase). The rules are those of LOOT_WALLET,
    // LOOT_GAIN and LOOT_SPEND: growing numbers, so a repeated line changes nothing.
    internal void ReportPurse()
    {
        if (host || Faulted || link != null || economy is not { ApartDue:true } || Attempt is not { } attempt) return;
        economy.ReportApart(attempt);
        FlushPickupPacket?.Invoke();
    }

    // Guest: a new floor can come with a purse of its own.
    internal void ShowPurseAgain() { if (!host) economy?.ShowAgain(); }

    // False: the line is about another attempt than the one of this PC. The guest may still be loading it.
    internal bool ReceivePurse(ReadOnlySpan<char> body)
    {
        int cut = body.IndexOf('|');
        if (Faulted || cut < 1) return true;
        if (!body[..cut].SequenceEqual(Attempt)) return false;
        economy!.ReceiveApart(body[(cut+1)..]);
        return true;
    }

    // Guest: his loot world can close in the frame in which he has picked something up. The host still settles these receipts.
    // Without them his next wallet would take the gold away again, and the host would miss his cells.
    internal void SendReceipts()
    {
        if (host || link == null) return;
        while (outbox.TryDequeue(out var line))
            if (line.StartsWith("LOOT_DONE|",StringComparison.Ordinal)) send(line);
        FlushPickupPacket?.Invoke();
    }

    // A guest can be alone on a floor or after a restart before he has any loot world there. His gold and cells count from then on.
    internal bool Runs(long attempt) => economy is { Active:true } live && live.Attempt == attempt;
    internal void PrepareAttempt(long attempt) => economy?.Prepare(attempt);

    internal sealed partial class Transactions
    {
        // A partner who left the room can no longer answer a delivery, a save cut or a door. A grant on its way to him comes
        // back unused (ReadClosed), and then the item is free again.
        internal void PartnerLeft()
        {
            CancelDoor();
            if (closingSave) ReleaseSave();
            while (open.Values.FirstOrDefault(static d => d.Reply.Op == LootOp.Commit) is { } delivery) Unknown(delivery,"cut",false);
        }

        // The host walks into another room while the guest's answer to a grant is still on its way. The cut quarantines the
        // lease as always, so nobody else can get that coin or cell. The exact DONE can still settle it for half a minute:
        // native has paid the guest, and without the bank credit his next wallet would take the gold away again.
        internal void HostMoves()
        {
            // Called on every frame of the door scene. The first call has counted, and the cut has closed these grants since.
            if (open.Count == 0) return;
            unanswered = 0;
            answerBy = milliseconds() + AnswerMs;
            foreach (var d in open.Values)
                if (d.Reply is { Op:LootOp.Grant, Recipient:2 } && TryPublication(d.Id,out var row) && row.Spawn.Kind != SliceKind.Equipment)
                {
                    d.Late = (channel.Ledger!,row.Spawn);
                    unanswered++;
                }
        }
        // The guest answers each of them within one trip there and back. A bank that he sees before that lacks what he has just picked up.
        private const int AnswerMs = 1000;
        private int unanswered;
        private long answerBy;
        internal bool AwaitsAnswer => unanswered > 0 && milliseconds() < answerBy;

        private bool SettleLate(Decision d,LootRecord done)
        {
            if (d.Late is not { } late || d.Reply.Op != LootOp.Quarantine || done.Op != LootOp.Done || done.Id != d.Id || done.Lease != d.Reply.Lease)
                return false;
            d.Late = null; // one answer to one grant
            unanswered--;
            if (done.Outcome != "applied" || done.Children != 0 || milliseconds() >= d.Deadline ||
                !ValidReward(late.Spawn,d.Action,done) || !late.Ledger.CommitRevision(d.Id,done.Lease,done.Credit,out long revision)) return false;
            d.DoneLease = done.Lease;
            d.DoneOutcome = done.Outcome;
            d.DoneCredit = done.Credit;
            d.DoneCells = done.Cells;
            d.DoneChildren = done.Children;
            d.Reply = new(LootOp.Commit,d.Id,d.Request,done.Lease,revision,++order,2,d.Action,Credit:done.Credit,Cells:done.Cells);
            if (done.Cells != 0) channel.share.Take(-done.Cells,late.Spawn.Flag);
            if (done.Credit != 0) channel.economy!.Changed();
            return true;
        }

        // A weapon the guest replaced while the host was on his way out. Nobody has published it, so it stays the guest's.
        private bool ReturnSwap(LootRecord offer)
        {
            if (!offer.Parent.StartsWith("swap:",StringComparison.Ordinal) || channel.Attempt is not { } attempt) return false;
            // Past the queue: the next room empties it.
            channel.SendEconomy(FormattableString.Invariant($"LOOT_BACK|{attempt}|{offer.Offer}\n"));
            channel.FlushPickupPacket?.Invoke();
            return true;
        }
        internal void TakeBack(string key)
        {
            if (stagedOffers.TryGetValue(key,out var offer) && offer.Parent.StartsWith("swap:",StringComparison.Ordinal))
            {
                stagedOffers.Remove(key);
                effects.ReturnChild(key);
            }
        }

        // Guest, while his loot world is closed. An item the host takes or loses in that time must disappear here as well:
        // return its id. A grant that arrives now has not been used, and the host has to know that.
        internal string? ReadClosed(string line)
        {
            int cut = line.IndexOf('|');
            if (channel.IsHost || channel.Faulted || channel.scope == null || cut < 0 || !LootWire.Fits(line,"")) return null;
            var tag = line.AsSpan(0,cut);
            var body = line.AsSpan(cut+1);
            if (tag is "LOOT_RETIRE") { if (body.StartsWith("@",StringComparison.Ordinal)) body = body[(body.IndexOf('|')+1)..]; }
            else if (tag is "LOOT_COMMIT") { if (body.IndexOf('!') is >= 0 and var wallet) body = body[..wallet]; }
            else if (tag is not "LOOT_GRANT") return null;
            if (!LootWire.TryRecord(tag,body,channel.scope,out var row)) return null;
            if (row.Op != LootOp.Grant) return row.Recipient == Self ? null : row.Id;
            if (row.Recipient == Self && executions.Get(LootWire.RequestIndex(row.Request)) == null)
            {
                channel.SendEconomy(EncodeRecord(Witness(row,"none")));
                channel.FlushPickupPacket?.Invoke();
            }
            return null;
        }

        // The host leaves his room or stays with a downed partner elsewhere. Only his own requests of this frame can delay it.
        internal bool OwnRequestPending => hostIntents.Count != 0 && channel.Operable;
    }
}