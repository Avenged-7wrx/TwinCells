using TwinCells.Network;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class SharedLootRun
{
    private ReceiveInbox? orderedInbox;
    long ILootEffects.CaptureBoundary() => orderedInbox?.GameplayBoundary ?? 0;
    bool ILootEffects.WaitingThrough(long boundary) =>
        orderedInbox?.PendingThrough(boundary) == true || net.HasEarlierLootEffects();

    bool ILootEffects.ApplyingThrough(long boundary) => orderedInbox?.ApplyingThrough(boundary) == true;
    bool ILootEffects.DownedForExit => DeadCellsMultiplayerMod.ModEntry.IsLocalPlayerDowned();

    internal static bool DoorCanPublishReady(NetNode net,bool pressed)
    {
        if (net.IsHost || current is not { ending:null, candidate: { } tx } run || run.net != net || run.channel.Faulted) return true;
        return tx.ClientReady(pressed);
    }

    internal static bool DoorCanCommit(NetNode net,string door)
    {
        if (current is not { ending:null, candidate: { } tx } run || run.net != net || run.channel.Faulted) return true;
        run.SyncWorld();
        return run.native.Enabled && tx.HostDoor(door) && !tx.Saving;
    }

    internal static void WithdrawDoor(NetNode net)
    {
        if (net.IsHost && current is { ending:null } run && run.net == net) run.candidate?.CancelDoor();
    }
}
