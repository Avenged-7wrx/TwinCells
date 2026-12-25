using System;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;

public sealed partial class NetNode
{
    private const string RunCommitPrefix = RunLaunchWireCodec.CommitTag + "|";
    private int _framedRunSequence;

    private void ObserveRunRoomBoundary(string line)
    {
        bool paired = TwinCells.Pairs.PairMode.Enabled;
        if (_role != NetRole.Client || Volatile.Read(ref _clientBaselineReceived) == 0 ||
            (paired && !TwinCells.Story.StoryProtocol.Enabled) ||
            !RunLaunchWireCodec.TryDecodeCommit(line[RunCommitPrefix.Length..], out var descriptor, out _) ||
            descriptor == null || descriptor.Sequence <= _framedRunSequence ||
            descriptor.ProtocolVersion != BuildInfo.NetworkProtocolVersion || !descriptor.TryValidate(out _) ||
            !LobbySession.CanStartLootMode(descriptor.CoopMode))
            return;

        Volatile.Write(ref _framedRunSequence, descriptor.Sequence);
        FenceStoryLaunch(descriptor);
        if (descriptor.BossRush) GameDataSync.MarkBossRushLaunch(this);
        if (!paired && descriptor.LaunchKind == RunLaunchDescriptor.NewGameKind)
            GameDataSync.ClearRemoteRoomAuthority(this);
    }

    private enum FastPathRole
    {
        Host,
        Client
    }

    private enum FastPathKind
    {
        LevelSeedRequest,
        LevelGraphRequest,
        SerializerSync,
        LevelSeed,
        LevelGraph
    }

    private readonly record struct FastPathRegistration(
        string Prefix,
        FastPathRole Role,
        FastPathKind Kind);

    private static readonly FastPathRegistration[] FastPathRegistrations =
    [
        new("LSEEDREQ|", FastPathRole.Host, FastPathKind.LevelSeedRequest),
        new("LGRAPHREQ|", FastPathRole.Host, FastPathKind.LevelGraphRequest),
        new("HXSYNC|", FastPathRole.Client, FastPathKind.SerializerSync),
        new("LSEED|", FastPathRole.Client, FastPathKind.LevelSeed),
        new("LGRAPH|", FastPathRole.Client, FastPathKind.LevelGraph)
    ];

    private static bool TryGetFastPathRegistration(
        string line,
        FastPathRole role,
        out FastPathRegistration registration)
    {
        for (var i = 0; i < FastPathRegistrations.Length; i++)
        {
            var candidate = FastPathRegistrations[i];
            if (candidate.Role == role && line.StartsWith(candidate.Prefix, StringComparison.Ordinal))
            {
                registration = candidate;
                return true;
            }
        }

        registration = default;
        return false;
    }

    private bool TryHandleHostFastPathLine(string line, int? senderId)
    {
        if (!TryGetFastPathRegistration(line, FastPathRole.Host, out var registration))
            return false;

        switch (registration.Kind)
        {
            case FastPathKind.LevelSeedRequest:
            {
                var levelId = ClampProtocolText(line[registration.Prefix.Length..], MaxIdentityFieldChars);
                if (!string.IsNullOrWhiteSpace(levelId))
                    ResendOrdinaryLevel(levelId, senderId, seed: true);
                return true;
            }

            case FastPathKind.LevelGraphRequest:
            {
                var levelId = ClampProtocolText(line[registration.Prefix.Length..], MaxIdentityFieldChars);
                if (!string.IsNullOrWhiteSpace(levelId))
                    ResendOrdinaryLevel(levelId, senderId, seed: false);
                return true;
            }
        }

        return false;
    }

    private bool TryHandleClientFastPathLine(string line)
    {
        if (!TryGetFastPathRegistration(line, FastPathRole.Client, out var registration))
            return false;

        try
        {
            var payload = line[registration.Prefix.Length..];
            switch (registration.Kind)
            {
                case FastPathKind.SerializerSync:
                    lock (_sync) _hasRemote = true;
                    GameDataSync.ReceiveSerializerSync(this, payload);
                    return true;

                case FastPathKind.LevelSeed:
                    lock (_sync) _hasRemote = true;
                    GameDataSync.ReceiveLevelSeed(this, payload);
                    return true;

                case FastPathKind.LevelGraph:
                    lock (_sync) _hasRemote = true;
                    GameDataSync.ReceiveLevelGraph(this, payload);
                    return true;
            }
        }
        catch (Exception ex)
        {
            _log.Warning("[NetNode] Client fast-path line handling failed: {msg}", ex.Message);
            return true; // Already dispatched. Do not retry the same payload on the game thread.
        }

        return false;
    }
}
