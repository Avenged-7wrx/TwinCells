using System.Globalization;

namespace TwinCells.Modes.SharedLoot;

internal interface IDoorFlushObserver
{
    void DoorFlushed(bool host);
}

internal sealed partial class LootChannel
{
    internal sealed partial class Transactions
    {
        private string? doorKey;
        private long doorBoundary, cutSerial, cut, through;
        private bool intakeClosed, pendingAck, acknowledged;

        internal bool ClientReady(bool pressed)
        {
            if (!pressed)
            {
                if (cut == 0 || !effects.DownedForExit) CancelDoor();
                return true;
            }
            intakeClosed = true;
            channel.economy!.FlushReports();
            return channel.Settled && channel.immediateSends == 0 && channel.IdleSender;
        }

        internal void CancelDoor()
        {
            doorKey = null;
            cut = through = 0;
            intakeClosed = pendingAck = acknowledged = false;
        }

        internal bool HostDoor(string key)
        {
            if (!intakeClosed || key != doorKey)
            {
                CancelDoor();
                doorKey = key;
                intakeClosed = true;
                doorBoundary = effects.CaptureBoundary();
            }
            if (!channel.Settled || effects.WaitingThrough(doorBoundary) || !SettledEffects()) return false;
            if (cut != 0 && through == order) return acknowledged;
            cut = checked(++cutSerial);
            through = order;
            acknowledged = false;
            QueueDoor(string.Create(CultureInfo.InvariantCulture,$"LOOT_FENCE|{channel.scope}|{cut}|door|{through}"));
            return false;
        }

        private void QueueDoor(string line)
        {
            if (channel.QueueOrSendIdle(line) && effects is IDoorFlushObserver observer)
                observer.DoorFlushed(channel.IsHost);
        }

        // Read-only UI snapshot. Do not recapture the boundary or poll native effects.
        internal bool DoorWorkPending => !SettledEffects() || (channel.IsHost
            ? doorKey != null && (cut == 0 || through != order)
            : !channel.Settled || cut == 0 && channel.immediateSends != 0);

        private bool SettledEffects() => open.Count == 0 && hostIntents.Count == 0 && local.Count == 0 &&
            waitingCells.Count == 0 && stagedOffers.Count == 0 && channel.IdleSender && channel.economy?.NeedsFrame != true &&
            !channel.share.Pending && !channel.share.Due;

        internal void ReceiveFence(ReadOnlySpan<char> tag,ReadOnlySpan<char> body)
        {
            Span<Range> fields = stackalloc Range[7];
            if (!LootWire.FitsPayload(body)) return;
            int n = body.Split(fields,'|');
            bool host = channel.IsHost;
            if (host != (tag is "LOOT_FENCE_ACK") || !body[fields[0]].SequenceEqual(channel.scope)) return;
            if (host && n == 3 && body[fields[1]] is "open")
            {
                if (channel.awaitingWallet && channel.ready && channel.snapshot == null && channel.economy!.Published &&
                    body[fields[2]].SequenceEqual(FormattableString.Invariant($"{channel.hostCut}.{channel.clientCut}")))
                {
                    channel.awaitingWallet = false;
                    channel.share.PartnerOpened();
                }
                return;
            }
            if (n == 6) { ReceiveSave(body,fields,n); return; }
            if (n != (host ? 3 : 4) ||
                !long.TryParse(body[fields[1]],NumberStyles.None,CultureInfo.InvariantCulture,out long serial) || serial <= 0 ||
                !long.TryParse(body[fields[n-1]],NumberStyles.None,CultureInfo.InvariantCulture,out long watermark)) return;
            if (host)
            {
                if (intakeClosed && cut == serial && through == watermark) acknowledged = true;
            }
            else if (body[fields[2]] is "resume")
            {
                if (closingSave && serial == saveSerial && watermark == saveOrder) ResetSave();
            }
            else if (body[fields[2]] is "door" && (serial > cutSerial || serial == cut && watermark == through) &&
                (intakeClosed || effects.DownedForExit))
            {
                // A downed guest never presses Ready. Close here, then drain and ACK as usual.
                intakeClosed = true;
                cutSerial = cut = serial;
                through = watermark;
                pendingAck = true;
            }
        }

        private void AdvanceFence()
        {
            if (capturePending) CapturePeer();
            if (!pendingAck || !channel.Settled || !SettledEffects()) return;
            pendingAck = false;
            QueueDoor(string.Create(CultureInfo.InvariantCulture,$"LOOT_FENCE_ACK|{channel.scope}|{cut}|{through}"));
        }
    }
}
