using System.Globalization;

namespace TwinCells.Modes.SharedLoot;

internal sealed class LootBank(int balance)
{
    internal int Balance = balance;
    internal long Revision;
    internal readonly long[] Gains = new long[3], Debits = new long[3];
    internal bool Credit(int member,long total)
    {
        if (member is < 1 or > 2 || total < 0) return false;
        long seen = Gains[member];
        if (total <= seen) return true;
        long delta = total - seen;
        if (delta > LootLedger.MaxMoney - Balance || Revision == long.MaxValue) return false;
        Balance += (int)delta;
        Gains[member] = total;
        Revision++;
        return true;
    }

    internal LootWallet Wallet => new(Revision,Balance,Gains[1],Gains[2],Debits[1],Debits[2]);
}

internal readonly record struct LootWallet(long Revision,int Balance,long HostGain,long PeerGain,long HostDebit,long PeerDebit)
{
    internal string Encode(string scope,string end,string prefix = "",string tag = "LOOT_WALLET") =>
        string.Create(CultureInfo.InvariantCulture,
            $"{prefix}{tag}|{scope}|{Revision}|{Balance}|{HostGain}|{PeerGain}|{HostDebit}|{PeerDebit}{end}");
    internal bool Precedes(LootWallet next) => HostGain <= next.HostGain && PeerGain <= next.PeerGain &&
        HostDebit <= next.HostDebit && PeerDebit <= next.PeerDebit;
}

// The frame captures all six authoritative fields. Only a singleton COMMIT in the
// same scope can lend its envelope to the wallet. A standalone wallet keeps its scope.
internal readonly record struct LootWalletSuffix(string? Scope,LootWallet Wallet,bool InCommit = false)
{
    internal int Capacity => Scope == null ? 0 : Scope.Length + 144;
    // Equal gain cursors and zero debits have an absolute three-field spelling.
    // Decoding it never consults a preceding receipt or a previous connection.
    private bool CommonGain => InCommit && Wallet.HostGain == Wallet.PeerGain && Wallet.HostDebit == 0 && Wallet.PeerDebit == 0;
    internal string AppendTo(string packet)
    {
        if (!InCommit) return Wallet.Encode(Scope!,"\n",packet);
        var terminal = packet.AsSpan(0,packet.Length-1);
        return CommonGain
            ? string.Create(CultureInfo.InvariantCulture,$"{terminal}!{Wallet.Revision}:{Wallet.Balance}:{Wallet.HostGain}\n")
            : string.Create(CultureInfo.InvariantCulture,$"{terminal}!{Wallet.Revision}|{Wallet.Balance}|{Wallet.HostGain}|{Wallet.PeerGain}|{Wallet.HostDebit}|{Wallet.PeerDebit}\n");
    }

    internal int Write(Span<byte> destination)
    {
        if (Scope == null) return 0;
        if (CommonGain)
        {
            if (System.Text.Unicode.Utf8.TryWrite(destination,CultureInfo.InvariantCulture,
                $"!{Wallet.Revision}:{Wallet.Balance}:{Wallet.HostGain}\n",out int shortLength)) return shortLength;
            throw new InvalidOperationException("wallet exceeded its reserved space");
        }
        var header = InCommit ? "!" : "LOOT_WALLET|";
        if (!System.Text.Unicode.Utf8.TryWrite(destination,CultureInfo.InvariantCulture,
            $"{header}{(InCommit ? "" : Scope)}{(InCommit ? "" : "|")}{Wallet.Revision}|{Wallet.Balance}|{Wallet.HostGain}|{Wallet.PeerGain}|{Wallet.HostDebit}|{Wallet.PeerDebit}\n",out int length))
            throw new InvalidOperationException("wallet exceeded its reserved space");
        return length;
    }
}

internal sealed partial class LootChannel
{
    private Economy? economy;
    internal Action<string,LootWallet>? WriteWallet;
    internal bool PrepareAttempt(LootWorld world) => economy == null || economy.Prepare(world.Restart);
    internal void RetireAttempt()
    {
        if (economy?.Active != true) return;
        transactions!.RetireAttempt();
        economy.Retire();
        share.Reset();
        Ledger = null;
    }
    internal void ObserveMoney(long delta) => economy?.Observe(delta);

    // A replay can change the bank after FlushUntil. Coalesce the entire drain.
    // Never pass a cut, COMMIT or queued send, or spend a ninth send slot.
    internal void FinishReceive()
    {
        if (Faulted || economy is not { ReceivedChange: true } e || !e.Published && !Alone) return;
        bool slot = IdleSender && !sendRecut && !sendRecutAck && snapshot == null &&
            immediateSends + previousBatch < LootWire.SendsPerFrame;
        if (e.SendWallet(slot))
        {
            immediateSends++;
            FlushPickupPacket?.Invoke();
        }
    }

    private sealed class Economy(LootChannel channel,ILootEffects effects,bool framed)
    {
        // Keep the original gain/debit order until the authoritative watermarks cover it.
        // Entries survive both ResetExchange and the destruction of the old floor ledger.
        private readonly record struct Report(long Number,int Debit);
        private readonly Report[] journal = channel.IsHost ? [] : new Report[LootWire.MaxOutbox];
        private int head, count, sent;
        private long generation = -1, localGain, localDebit;
        private LootWallet last;
        private bool hasWallet, project, publish, replayAfterDrain, projectApart;
        // Guest only: native has already paid these granted pickups. The bank shows them after their COMMIT.
        private readonly Dictionary<string,int> granted = new(StringComparer.Ordinal);
        private long unbanked;
        internal long Attempt => generation;
        internal LootBank? Bank { get; private set; }
        internal bool Active { get; private set; }
        internal bool Published { get; private set; }
        internal bool ReceivedChange { get; private set; }
        internal bool Applied(long revision) => hasWallet && !project && last.Revision == revision && count == 0;
        internal bool Ready { get; private set; }
        internal bool NeedsFrame => project || Ready && (publish || replayAfterDrain || sent < count) || publish && channel.Alone;
        internal bool HasReports => project || replayAfterDrain || sent < count;
        private string WireScope => framed ? channel.transactions!.WireScope ?? channel.scope! : channel.scope!;
        private string End => framed ? "\n" : "";

        internal bool Prepare(long next)
        {
            if (generation == next) return Active;
            if (next < generation) return false;
            channel.RetireAttempt();
            // The native hero may appear a frame after the replacement level.
            if (channel.IsHost)
            {
                if (effects.OpeningMoney() is not int opening) return false;
                if (opening is < 0 or > LootLedger.MaxMoney) { channel.Fault("opening-money"); return false; }
                Bank = new(opening);
                Bank.Gains[1] = Bank.Gains[2] = localGain = opening;
            }
            generation = next;
            Active = true;
            return true;
        }

        internal void Retire()
        {
            ResetExchange();
            Active = hasWallet = projectApart = false;
            Bank = null;
            localGain = localDebit = 0;
            head = count = 0;
            last = default;
            ForgetGrants();
            unbanked = 0;
        }

        internal void Granted(string id,int credit)
        {
            if (channel.IsHost || credit == 0 || !granted.TryAdd(id,credit)) return;
            unbanked += credit;
        }
        // Banked: the COMMIT arrived. The next wallet includes the credit, so keep showing it until then.
        internal void Decided(string id,bool banked)
        {
            if (granted.Count != 0 && granted.Remove(id,out int credit) && !banked) unbanked -= credit;
        }
        // A cut: no COMMIT will follow. The receipts have left ahead of it (SendReceipts), so the next wallet has these credits.
        internal void ForgetGrants() => granted.Clear();

        internal void ResetExchange()
        {
            ReceivedChange = Published = Ready = publish = project = replayAfterDrain = false;
            sent = 0;
        }

        internal void OpenExchange()
        {
            Ready = true;
            publish = true;
        }
        internal void Changed() => publish = true;

        internal void Observe(long delta)
        {
            if (!Active || delta == 0 || channel.Faulted) return;
            if (delta < -LootLedger.MaxMoney || delta > LootLedger.MaxMoney ||
                delta > 0 && localGain > long.MaxValue - delta || delta < 0 && localDebit == long.MaxValue)
            { channel.Fault("money-overflow"); return; }
            var report = delta > 0 ? new Report(localGain + delta,0) : new Report(localDebit + 1,(int)-delta);
            if (channel.IsHost)
            {
                if (!Apply(report,1)) return;
            }
            else
            {
                // A spend is an ordering boundary, including when both reports cross a door.
                if (report.Debit == 0 && count > sent && journal[(head+count-1)%journal.Length].Debit == 0)
                    journal[(head+count-1)%journal.Length] = report;
                else
                {
                    if (count == journal.Length) { channel.Fault("money-report-capacity"); return; }
                    journal[(head+count++)%journal.Length] = report;
                }
            }
            if (report.Debit == 0) localGain = report.Number;
            else localDebit = report.Number;
        }

        private bool Apply(Report report,int member)
        {
            var bank = Bank!;
            if (report.Debit == 0)
            {
                if (report.Number <= bank.Gains[member]) return true;
                if (!bank.Credit(member,report.Number)) { channel.Fault("gain-overflow"); return false; }
            }
            else
            {
                long seen = bank.Debits[member];
                if (report.Number <= seen) return true;
                if (report.Number - seen != 1) { publish = true; return false; }
                if (bank.Revision == long.MaxValue) { channel.Fault("wallet-overflow"); return false; }
                int charged = Math.Min(bank.Balance,report.Debit);
                bank.Balance -= charged;
                bank.Debits[member] = report.Number;
                bank.Revision++;
                if (charged != report.Debit)
                    channel.LogOverspend(member,report.Debit,charged);
            }
            if (member == 2) ReceivedChange = true;
            publish = true;
            return true;
        }

        internal void FlushReports(bool beforeRecord = false)
        {
            if (project) Project();
            if (!Ready || channel.IsHost) return;
            if (replayAfterDrain && channel.IdleSender)
            {
                replayAfterDrain = false;
                sent = 0;
            }
            // Ordinary frames format at most one send window. A transaction edge
            // also reserves FIFO positions for every observation preceding its record.
            int limit = beforeRecord ? count : Math.Min(count,sent+LootWire.SendsPerFrame);
            while (sent < limit && !channel.Faulted)
            {
                var report = journal[(head+sent++)%journal.Length];
                channel.Queue(report.Debit == 0
                    ? string.Create(CultureInfo.InvariantCulture,$"LOOT_GAIN|{WireScope}|{report.Number}{End}")
                    : string.Create(CultureInfo.InvariantCulture,$"LOOT_SPEND|{WireScope}|{report.Number}|{report.Debit}{End}"));
            }
        }

        internal bool SendWallet(bool canSend = true)
        {
            if (!publish || !channel.IsHost) return false;
            // A partner in another room has no scope that could carry the wallet. He gets it under the attempt.
            string? apart = channel.Alone ? channel.Attempt : null;
            if (apart == null && !Ready) return false;
            var w = Bank!.Wallet;
            if (!effects.ProjectMoney(w.Balance)) return false;
            ReceivedChange = false;
            if (!canSend || apart != null && channel.transactions!.AwaitsAnswer) return false; // Keep publish set for the regular FIFO slice.
            publish = false;
            if (apart != null)
            {
                channel.SendEconomy(w.Encode(apart,End,tag:"LOOT_BANK"));
                return true;
            }
            Published = true;
            if (channel.WriteWallet is { } write) write(WireScope,w);
            else channel.SendEconomy(w.Encode(WireScope,End));
            return true;
        }

        internal void Receive(ReadOnlySpan<char> tag,ReadOnlySpan<char> body)
        {
            int separator = body.IndexOf('|');
            if (!Active || !LootWire.FitsPayload(body) || separator < 0 || !(body[..separator].SequenceEqual(channel.scope) ||
                body[..separator].SequenceEqual(WireScope))) return;
            var terms = body[(separator+1)..];
            if (channel.IsHost)
            {
                if (!Ready || tag is "LOOT_WALLET") return;
                if (tag is "LOOT_GAIN" && Number(terms,out long gain)) Apply(new(gain,0),2);
                else if (tag is "LOOT_SPEND" && terms.IndexOf('|') is > 0 and var split &&
                    Number(terms[..split],out long debit) && debit > 0 && Number(terms[(split+1)..],out long charge) &&
                    charge is > 0 and <= LootLedger.MaxMoney) Apply(new(debit,(int)charge),2);
            }
            else if (tag is "LOOT_WALLET" && TryWallet(terms,out var wallet)) Accept(wallet);
        }

        private static bool Number(ReadOnlySpan<char> field,out long value)
        {
            value = 0;
            return field.Length is > 0 and <= 19 && (field.Length == 1 || field[0] != '0') &&
                LootWire.Unsigned(field,out value);
        }

        internal static bool TryCommitWallet(ReadOnlySpan<char> terms,out LootWallet wallet)
        {
            int first = terms.IndexOf(':');
            if (first < 0) return TryWallet(terms,out wallet);
            wallet = default;
            var tail = terms[(first+1)..];
            int second = tail.IndexOf(':');
            if (second < 1 || !Number(terms[..first],out long revision) || !Number(tail[..second],out long balance) ||
                balance > LootLedger.MaxMoney || !Number(tail[(second+1)..],out long gain)) return false;
            wallet = new(revision,(int)balance,gain,gain,0,0);
            return true;
        }

        private static bool TryWallet(ReadOnlySpan<char> terms,out LootWallet wallet)
        {
            wallet = default;
            Span<Range> fields = stackalloc Range[7];
            if (terms.Split(fields,'|') != 6 || !Number(terms[fields[0]],out long revision) ||
                !Number(terms[fields[1]],out long balance) || balance > LootLedger.MaxMoney ||
                !Number(terms[fields[2]],out long hg) || !Number(terms[fields[3]],out long pg) ||
                !Number(terms[fields[4]],out long hd) || !Number(terms[fields[5]],out long pd)) return false;
            wallet = new(revision,(int)balance,hg,pg,hd,pd);
            return true;
        }

        // ---- the players stand in different rooms (LootChannel.Rooms.cs) ----
        // The journal and its cursors belong to the attempt. Only the envelope of a report needs a loot scope.
        internal bool ApartDue => projectApart || hasWallet && sent < count;
        internal void ShowAgain() => projectApart = hasWallet;
        internal void ReportApart(string attempt)
        {
            if (projectApart) ProjectApart();
            // Before the first wallet the numbers of the guest are relative to zero, not to the bank.
            for (; hasWallet && sent < count; sent++)
            {
                var report = journal[(head+sent)%journal.Length];
                channel.SendEconomy(report.Debit == 0
                    ? string.Create(CultureInfo.InvariantCulture,$"LOOT_PURSE|{attempt}|{report.Number}|0{End}")
                    : string.Create(CultureInfo.InvariantCulture,$"LOOT_PURSE|{attempt}|{report.Number}|{report.Debit}{End}"));
            }
        }

        internal void ReceiveApart(ReadOnlySpan<char> terms)
        {
            if (!Active || !LootWire.FitsPayload(terms)) return;
            if (!channel.IsHost) { if (TryWallet(terms,out var wallet)) Accept(wallet,true); return; }
            int split = terms.IndexOf('|');
            if (split > 0 && Number(terms[..split],out long number) && Number(terms[(split+1)..],out long charge) &&
                charge <= LootLedger.MaxMoney && (number > 0 || charge == 0)) Apply(new(number,(int)charge),2);
        }

        private void ProjectApart() => projectApart = !effects.ProjectMoney(Shown());

        internal void Accept(LootWallet wallet,bool apart = false)
        {
            if (!Active || channel.Faulted || !apart && (!channel.opened || channel.awaitRecut)) return;
            if (hasWallet && wallet.Revision < last.Revision) return;
            if (hasWallet && (wallet.Revision == last.Revision && wallet != last || !last.Precedes(wallet)))
            { channel.Fault("wallet-conflict"); return; }
            if (!hasWallet)
            {
                // Positive observations made before the first WALLET are zero-relative.
                if (wallet.PeerGain > long.MaxValue-localGain || wallet.PeerDebit > long.MaxValue-localDebit)
                { channel.Fault("opening-cursor"); return; }
                localGain += wallet.PeerGain;
                localDebit += wallet.PeerDebit;
                for (int i=0;i<count;i++)
                {
                    ref var report = ref journal[(head+i)%journal.Length];
                    report = report with { Number = report.Number + (report.Debit == 0 ? wallet.PeerGain : wallet.PeerDebit) };
                }
            }
            if (wallet.PeerGain > localGain || wallet.PeerDebit > localDebit)
            { channel.Fault("wallet-cursor"); return; }
            while (count != 0)
            {
                var first = journal[head];
                if (first.Number > (first.Debit == 0 ? wallet.PeerGain : wallet.PeerDebit)) break;
                head = (head+1)%journal.Length;
                count--;
                if (sent > 0) sent--;
            }
            // A gap reply may also acknowledge a gain from the other member.
            // Re-envelope only the surviving ordered tail, including on an equal revision.
            // The outgoing FIFO may still own earlier copies. A partial response
            // cannot enqueue that whole tail again on top of frames already queued.
            replayAfterDrain = count != 0 && !channel.IdleSender;
            if (!replayAfterDrain) sent = 0;
            unbanked = 0;
            foreach (int credit in granted.Values) unbanked += credit;
            last = wallet;
            hasWallet = true;
            // Only a wallet of the open loot world settles its exchange.
            if (apart) { ProjectApart(); return; }
            projectApart = false;
            project = true;
            Project();
        }

        // The bank does not know the reports, purchases and granted pickups that are still on their way to the host.
        // Without them a wallet that crosses them would give spent gold back for a moment, or take new gold away.
        private int Shown()
        {
            long money = last.Balance + (localGain-last.PeerGain) + unbanked;
            for (int i=0;i<count;i++) money -= journal[(head+i)%journal.Length].Debit;
            return (int)Math.Clamp(money,0,LootLedger.MaxMoney);
        }

        private void Project()
        {
            if (!effects.ProjectMoney(Shown())) return;
            project = false;
            Ready = true;
            if (channel.awaitingWallet) channel.AcknowledgeWallet();
        }
    }

    private void LogRetirement(string id,int member,string part) =>
        log(FormattableString.Invariant($"retire id={id} member={member} part={part} reason=restart"));
    private void SendEconomy(string line) => send(line);
    private void LogOverspend(int member,int requested,int charged) =>
        log(FormattableString.Invariant($"overspend member={member} requested={requested} charged={charged} excess={requested-charged}"));
}
