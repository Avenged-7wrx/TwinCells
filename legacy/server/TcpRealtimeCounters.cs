// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using TwinCells.Diagnostics;

namespace DeadCellsMultiplayerMod.Network;

internal static class TcpRealtimeCounters
{
    internal sealed class Tag(string name)
    {
        internal readonly PerfCounters.Counter Buffered = new(name + "Buffered");
        internal readonly PerfCounters.Counter Skipped = new(name + "Skipped");
        internal readonly PerfCounters.Counter Dropped = new(name + "Dropped");
    }

    internal static readonly Tag Move = new("move");
    internal static readonly Tag Edge = new("edge");
    internal static readonly Tag Lift = new("lift");
    internal static readonly PerfCounters.Counter PoseSkipped = new("poseSkipped");
    internal static readonly PerfCounters.Counter PoseFlushed = new("poseFlushed");
    internal static readonly PerfCounters.Counter PingSkipped = new("pingSkipped");

    static TcpRealtimeCounters() => PerfCounters.Register("TCPRT",
        Move.Buffered, Move.Skipped, Move.Dropped,
        Edge.Buffered, Edge.Skipped, Edge.Dropped,
        Lift.Buffered, Lift.Skipped, Lift.Dropped, PoseSkipped, PoseFlushed, PingSkipped);
}
