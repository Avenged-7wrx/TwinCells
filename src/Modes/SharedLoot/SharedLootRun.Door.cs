using TwinCells.Diagnostics;
using TwinCells.Network;

namespace TwinCells.Modes.SharedLoot;

internal enum DoorHold { None, Partner, Claim, Save, Launch }

internal sealed partial class SharedLootRun : IDoorFlushObserver
{
    private static class DoorLog
    {
        internal static readonly PerfCounters.Counter Fence = new("fence"), Ack = new("ack");
        static DoorLog() => PerfCounters.Register("LOOT_EXIT",Fence,Ack);
    }

    void IDoorFlushObserver.DoorFlushed(bool host) => (host ? DoorLog.Fence : DoorLog.Ack).Add();

    internal static DoorHold DoorStatus(NetNode net,bool ready,bool launching)
    {
        if (current is not { ending:null, candidate: { } tx } run || run.net != net ||
            run.channel.Faulted || run.exitCommitted) return DoorHold.None;
        if (run.PartnerGone) return ready && launching ? DoorHold.Launch : DoorHold.None;
        if (run.partnerAway) return !ready ? DoorHold.Partner : launching || !net.IsHost ? DoorHold.Launch : DoorHold.None;
        if (!ready && net.IsHost) return DoorHold.Partner;
        if (ready && launching) return DoorHold.Launch;
        if (tx.Saving) return DoorHold.Save;
        if (tx.DoorWorkPending || HasEarnedCell(net)) return DoorHold.Claim;
        // The host needs the partner's ACK. Only the host can launch the transition.
        return !ready || net.IsHost ? DoorHold.Partner : DoorHold.Launch;
    }

    private ReceiveInbox? orderedInbox;
    long ILootEffects.CaptureBoundary() => orderedInbox?.GameplayBoundary ?? 0;
    bool ILootEffects.WaitingThrough(long boundary) =>
        orderedInbox?.PendingThrough(boundary) == true || net.HasEarlierLootEffects();

    bool ILootEffects.ApplyingThrough(long boundary) => orderedInbox?.ApplyingThrough(boundary) == true;
    bool ILootEffects.DownedForExit => DeadCellsMultiplayerMod.ModEntry.IsLocalPlayerDowned();

    internal static bool DoorCanPublishReady(NetNode net,bool pressed)
    {
        if (net.IsHost || current is not { ending:null, candidate: { } tx } run || run.net != net || run.channel.Faulted) return true;
        // The host is downed in another room: this loot world is closed and has nothing to settle.
        return tx.ClientReady(pressed) || !run.native.Enabled && run.ReadPartnerAway();
    }

    internal static bool DoorCanCommit(NetNode net,string door)
    {
        if (current is not { ending:null, candidate: { } tx } run || run.net != net || run.channel.Faulted) return true;
        run.SyncWorld();
        // The living player leaves a downed partner behind, or goes to rescue him. The loot world of the other room is
        // closed, so nobody there can acknowledge a fence.
        if (run.ReadPartnerAway())
        {
            tx.CancelDoor();
            return !tx.OwnRequestPending;
        }
        return run.PartnerGone || run.native.Enabled && tx.HostDoor(door) && !tx.Saving;
    }

    // The run outlives a lost link, but nobody is left to acknowledge a fence, and losing the link has cancelled the open
    // cut (LootChannel.Disconnect). The same holds for a partner who waits in the lobby: he cannot come back into this
    // world. A link that only pauses and a restart keep the usual rules.
    private bool PartnerGone => connection == null && net.PairPartnerOutside && net.CurrentPairLink is not { TitlePending: true } &&
        !net.RestartPending;

    internal static void WithdrawDoor(NetNode net)
    {
        if (net.IsHost && current is { ending:null } run && run.net == net) run.candidate?.CancelDoor();
    }
}
