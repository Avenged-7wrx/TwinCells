using System.Globalization;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class LootChannel
{
    internal Action<long>? OnDeparture;
    internal void QueueDeparture(long request)
    {
        if (host) Queue(FormattableString.Invariant($"LOOT_SAVED|{scope}|{request}"));
        else Queue(FormattableString.Invariant($"LOOT_DEPART|{scope}|{request}"));
    }

    // At OPEN the host has only sent a snapshot. Only the client can attest that
    // it finished the native cut and projected the opening absolute wallet.
    internal bool RequireWalletAck;
    private bool awaitingWallet;
    private void AcknowledgeWallet()
    {
        if (!awaitingWallet || host || !complete || economy?.Ready != true) return;
        awaitingWallet = false;
        Queue(FormattableString.Invariant($"LOOT_FENCE_ACK|{scope}|open|{hostCut}.{clientCut}"));
    }

    internal sealed partial class Transactions
    {
        internal long Now => milliseconds();
        internal bool Departing;
        private Guid saveId;
        private long saveSerial, saveOrder, saveRevision, saveBoundary, saveDeadline;
        internal bool Saving => closingSave;
        internal bool SaveExpired => closingSave && milliseconds() >= saveDeadline;
        private bool closingSave, capturePending;
        private string? peerHash;

        internal void ResetSave()
        {
            saveId = default;
            closingSave = capturePending = false;
            peerHash = null;
        }

        // Door and checkpoint cuts share the settlement rule and sequence space,
        // never the withdrawal bit. A ready refresh cannot reopen a frozen save.
        internal bool PollSave(out Guid id, out string? hash, out int balance, int holdMs = LootLedger.LeaseDurationMs)
        {
            id = default; hash = null; balance = 0;
            if (!channel.IsHost || !channel.Settled || channel.economy?.Bank is not { } bank) return false;
            if (!closingSave)
            {
                closingSave = true;
                saveDeadline = checked(milliseconds()+holdMs);
                saveBoundary = effects.CaptureBoundary();
            }
            if (effects.WaitingThrough(saveBoundary) || !SettledEffects()) return false;
            if (saveId == default || saveOrder != order || saveRevision != bank.Revision)
            {
                saveId = Guid.NewGuid();
                saveSerial = checked(++cutSerial);
                saveOrder = order;
                saveRevision = bank.Revision;
                peerHash = null;
                channel.Queue(FormattableString.Invariant(
                    $"LOOT_FENCE|{channel.scope}|{saveSerial}|save|{saveOrder}|{saveRevision}|{saveId:N}"));
                return false;
            }
            if (peerHash == null) return false;
            id = saveId;
            hash = peerHash;
            balance = bank.Balance;
            return true;
        }

        internal bool StillFrozen(Guid id) => closingSave && saveId == id && peerHash != null &&
            channel.Settled && saveOrder == order && channel.economy!.Bank!.Revision == saveRevision && SettledEffects();

        internal void ReleaseSave()
        {
            // A saved ACK covers the door only if the latter was already held,
            // with no intervening transaction, money report or pending effect.
            if (doorKey != null && saveId != default && StillFrozen(saveId) && !effects.WaitingThrough(doorBoundary))
            {
                cut = saveSerial;
                through = saveOrder;
                acknowledged = true;
            }
            if (closingSave && saveId != default && !channel.Faulted)
                channel.Queue(FormattableString.Invariant($"LOOT_FENCE|{channel.scope}|{saveSerial}|resume|{saveOrder}"));
            ResetSave();
        }

        private void ReceiveSave(ReadOnlySpan<char> body,Span<Range> f,int n)
        {
            if (n != 6 ||
                !long.TryParse(body[f[1]],NumberStyles.None,CultureInfo.InvariantCulture,out long number) || number <= 0 ||
                !long.TryParse(body[f[3]],NumberStyles.None,CultureInfo.InvariantCulture,out long mark)) return;
            if (channel.IsHost)
            {
                var hash = body[f[5]];
                if (closingSave && saveSerial == number && saveOrder == mark && body[f[2]] is "saved" &&
                    Guid.TryParseExact(body[f[4]],"N",out var ack) && ack == saveId && hash.Length == 64 &&
                    hash.IndexOfAnyExcept("0123456789abcdef") < 0 && peerHash == null) peerHash = hash.ToString();
                return;
            }
            if (body[f[2]] is not "save" || number <= cutSerial ||
                !long.TryParse(body[f[4]],NumberStyles.None,CultureInfo.InvariantCulture,out long revision) ||
                !Guid.TryParseExact(body[f[5]],"N",out var id) || id == default) return;
            saveId = id;
            saveSerial = cutSerial = number;
            saveOrder = mark;
            saveRevision = revision;
            saveBoundary = effects.CaptureBoundary();
            closingSave = capturePending = true;
        }

        private void CapturePeer()
        {
            // A previously sent observation must also be reflected by the wallet.
            // If it changed the bank, the host reissues the fence at its new revision.
            if (!channel.Settled || !SettledEffects() || effects.WaitingThrough(saveBoundary) ||
                !channel.economy!.Applied(saveRevision)) return;
            if (effects.FreezeHero(saveId) is not { } digest || !channel.economy.Applied(saveRevision) ||
                !SettledEffects()) return;
            capturePending = false;
            channel.Queue(FormattableString.Invariant(
                $"LOOT_FENCE_ACK|{channel.scope}|{saveSerial}|saved|{saveOrder}|{saveId:N}|{digest}"));
        }
    }
}
