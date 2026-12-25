using DeadCellsMultiplayerMod;
using TwinCells.Network;
using Stopwatch = System.Diagnostics.Stopwatch;

public sealed partial class NetNode
{
    // Game thread only. A fixture node is made without a constructor, so this is created on demand.
    private RunClock? _runClock;
    internal RunClock RunClock => _runClock ??= new();

    internal bool WantsRunClock => _role == NetRole.Host && !RestartPending && PairWorldOpen && HasAnyConnection() &&
        AllPeersSupport(Extension113.RunClock1);

    /// <summary>Host only: the clock of the run, about once a second and at every start and stop.</summary>
    internal void SendRunClock(double seconds, bool running, (string Level, double End)[]? table)
    {
        if (RunLaunchCoordinator.GetCurrentHostDescriptor() is { } launch)
            SendRaw(new RunClockBeat(launch.RunId, launch.Sequence, LootRestartGeneration, seconds, running, table).Encode());
    }

    // A beat of the run that this PC plays. One of the world before a restart arrives here too and must not set the new clock.
    private void ReceiveRunClock(string line)
    {
        if (_role == NetRole.Host || RestartPending || !PeerSupports(1, Extension113.RunClock1) || !RunClockBeat.TryParse(line, out var beat) ||
            !OwnRun(beat.Run, beat.Sequence, beat.Restart))
            return;
        RunClock.Hear(beat, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
    }

    /// <summary>Guest only: the run that this PC plays now, in the same restart generation.</summary>
    internal bool OwnRun(long run, int sequence, long restart) => restart == LootRestartGeneration &&
        RunLaunchCoordinator.GetCurrentRemoteDescriptor() is { } launch && launch.RunId == run && launch.Sequence == sequence;
}
