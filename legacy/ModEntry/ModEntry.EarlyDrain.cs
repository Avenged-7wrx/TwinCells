// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using ModCore.Events;
using ModCore.Events.Interfaces.Game;

namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        // Game (-100) broadcasts IOnHeroUpdate from its frame callback. Claim only
        // the inbox here. A title hook may already have claimed it for this stamp.
        private sealed class EarlyDrain : IEventReceiver, IOnFrameUpdate
        {
            internal static readonly EarlyDrain Instance = new();
            int IEventReceiver.Priority => -101;

            public void OnFrameUpdate(double dt)
            {
                using var f = MainThreadPump.EnterFrame();
                Presence.Run(_presenceFrameStamp, DrainNetworkFrame, null, null);
            }
        }
    }
}

// Adaptive budget probe only. Leave the dequeue, loot fence and seat cursors
// to RunOneReceive. As in HasQueuedReceive, never nest peer and inbox locks.
public sealed partial class NetNode
{
    internal bool HasKeptBefore(long frameStart)
    {
        if (!IsCurrentNetworkSession()) return false;
        if (_role != NetRole.Host) return _clientReceive?.HasKeptBefore(frameStart) == true;
        foreach (int id in ClientIds)
        {
            object? peer;
            lock (_clientsLock)
                peer = _useSteamTransport ? _steamClients.GetValueOrDefault(id) : _clients.GetValueOrDefault(id);
            if (peer != null && InboxFor(peer).HasKeptBefore(frameStart)) return true;
        }
        return false;
    }
}

namespace TwinCells.Network
{
    internal sealed partial class ReceiveInbox
    {
        internal bool HasKeptBefore(long frameStart)
        {
            lock (_gate)
                return NextKeep.TryPeek(out var head) && head.Arrival < frameStart;
        }
    }
}
