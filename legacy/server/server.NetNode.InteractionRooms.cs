using System.Globalization;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;

public sealed partial class NetNode
{
    // Fixed-position fixtures repeat immutable frames. Sequence-bearing actions always encode afresh.
    [ThreadStatic] private static Dictionary<(string Room, long XBits, long YBits, int User, string Action, bool Broken, int? Branch), string>? _fixtureFrames;
    private const int RelayedChestFrame = -1;

    private static string FixtureFrame(string room, double x, double y, int user, string action, bool broken, int? branch = null)
    {
        var frames = _fixtureFrames ??= new();
        var key = (room, BitConverter.DoubleToInt64Bits(x), BitConverter.DoubleToInt64Bits(y), user, action, broken, branch);
        if (frames.TryGetValue(key, out var line)) return line;
        if (frames.Count >= 256) frames.Clear();
        line = user switch
        {
            RelayedChestFrame => string.Create(CultureInfo.InvariantCulture, $"INTERCHEST|{x}|{y}|{room}{InteractionRoom.Trailer(branch)}\n"),
            0 => string.Create(CultureInfo.InvariantCulture, $"INTERCHEST|{x}|{y}|{room}"),
            _ => string.Create(CultureInfo.InvariantCulture, $"INTERDOOR|{user}|{x}|{y}|{action}|{(broken ? 1 : 0)}|{room}")
        };
        frames.Add(key, line);
        return line;
    }
    private volatile bool _hostBranchSupport;
    private volatile string? _ownRoomLine;
    // Both untagged network ingress and game-thread application consult this session history.
    private HashSet<string>? _splitInteractionLevels;
    private const int MaxSplitInteractionLevels = 128;
    internal bool HasSentInteractionRoom => _ownRoomLine != null;

    // One prepared address for the active connection. Layout writers discard the snapshot instead
    // of retaining old worlds on a long-lived node. Readers always check current membership.
    private ChestRoute? _chestRoute;
    [ThreadStatic] private static int s_chestLayoutEditDepth;

    internal static void InvalidateChestLayout()
    {
        if (LobbySession.NetRef is { } net) Volatile.Write(ref net._chestRoute, null);
    }

    internal readonly ref struct ChestLayoutEdit
    {
        public ChestLayoutEdit()
        {
            if (s_chestLayoutEditDepth++ == 0)
            {
                BranchMapIdentity.LayoutChanged();
                InvalidateChestLayout();
            }
        }
        public void Dispose()
        {
            if (--s_chestLayoutEditDepth == 0) BranchMapIdentity.LayoutChanged();
        }
    }

    private sealed class ChestRoute(Level source, Level current, dc.hl.types.ArrayObj siblings,
        (Level Level, dc.level.LevelMap Map)[] members, InteractionRoom address, string? plainId)
    {
        internal readonly InteractionRoom Address = address;
        // A main-room token cannot collide with a sublevel. Native mutations to map metadata
        // are bracketed by ChestLayoutEdit; level and membership replacements are checked live.
        private readonly dc.level.LevelMap? _currentBranchMap =
            current.isSubLevel || current.isSecret ? current.map : null;
        private readonly bool _checkMaps = !InteractionSync.ChestMapWritesObserved;

        internal bool Matches(NetNode net, Level level)
        {
            if (!ReferenceEquals(level, source) || level.game is not { } game || !ReferenceEquals(game.curLevel, current) ||
                (_checkMaps && _currentBranchMap != null && !ReferenceEquals(current.map, _currentBranchMap)) ||
                !ReferenceEquals(game.subLevels, siblings) || siblings.length != members.Length ||
                (plainId != null && net.KnownSplit(plainId))) return false;
            for (int i = 0; i < members.Length; i++)
            {
                ref var member = ref members[i];
                if (!ReferenceEquals(siblings.getDyn(i) as Level, member.Level) ||
                    (_checkMaps && !ReferenceEquals(member.Level.map, member.Map))) return false;
            }
            return true;
        }
    }

    private static bool CompletedChestMap(Level? level, dc.level.LevelMap? map)
    {
        if (level == null || map == null || !map.initDone || map.rooms == null) return false;
        if (!level.isSubLevel && !level.isSecret) return true;
        int token = CoopBranchVisibilityPatch.TokenFor(level, out var key);
        return token > 0 && key != null && !key.EndsWith("|SUB:", StringComparison.Ordinal);
    }

    internal InteractionRoom AddressChest(Level? level)
    {
        if (level != null && (IsHost || _hostBranchSupport) &&
            Volatile.Read(ref _chestRoute) is { } cached && cached.Matches(this, level)) return cached.Address;

        Volatile.Write(ref _chestRoute, null);
        var address = AddressInteraction(level);
        if (address.Wire == null || s_chestLayoutEditDepth != 0 || level == null || (!IsHost && !_hostBranchSupport) ||
            level.map is not { } map || !CompletedChestMap(level, map) ||
            level.game is not { } game || game.subLevels is not { } siblings ||
            game.curLevel is not { } current || !CompletedChestMap(current, current.map)) return address;

        // A larger or partially generated collection stays on the live resolver.
        int count = siblings.length;
        if (count > 16) return address;
        bool retained = ReferenceEquals(level, current);
        // Main addresses depend on the biome id and on there being no second main of that id.
        // Without setter observation, resolve them live. The Z fallback still checks map replacements.
        bool main = !level.isSubLevel && !level.isSecret;
        if (main && (!retained || !InteractionSync.ChestMapWritesObserved)) return address;
        var members = count == 0 ? Array.Empty<(Level, dc.level.LevelMap)>() : new (Level, dc.level.LevelMap)[count];
        for (int i = 0; i < count; i++)
        {
            if (siblings.getDyn(i) is not Level member || member.map is not { } memberMap) return address;
            // Sublevel tokens cannot collide with main (0). Warming main needs membership,
            // without computing every retained sublevel's Z links at level entry.
            if (main ? !memberMap.initDone || memberMap.rooms == null : !CompletedChestMap(member, memberMap))
                return address;
            members[i] = (member, memberMap);
            retained |= ReferenceEquals(member, level);
        }
        if (retained)
        {
            string? plainId = address.Wire.Contains("|b=", StringComparison.Ordinal) ? null : BranchMapIdentity.IdOf(map);
            Volatile.Write(ref _chestRoute, new ChestRoute(level, current, siblings, members, address, plainId));
        }
        return address;
    }

    private void RememberSplit(string id)
    {
        if (id.Length == 0) return;
        var maps = LazyInitializer.EnsureInitialized(ref _splitInteractionLevels, static () => new(StringComparer.Ordinal));
        lock (maps)
            if (maps.Count < MaxSplitInteractionLevels) maps.Add(id);
    }

    private bool KnownSplit(string id)
    {
        var maps = Volatile.Read(ref _splitInteractionLevels);
        if (maps == null) return false;
        lock (maps)
            return maps.Count >= MaxSplitInteractionLevels || maps.Contains(id);
    }

    private void ObserveOwnRoom(int sender, bool capable)
    {
        if (!IsHost)
        {
            if (sender == 1) _hostBranchSupport = capable;
            return;
        }
        lock (_clientsLock)
        {
            if (_useSteamTransport && _steamClients.TryGetValue(sender,out var steam)) steam.BranchSupport = capable;
            else if (_clients.TryGetValue(sender,out var tcp)) tcp.BranchSupport = capable;
        }
    }

    private bool SupportsInteractionBranch(int? sender)
    {
        if (!IsHost) return _hostBranchSupport;
        if (!sender.HasValue) return false;
        lock (_clientsLock)
            return _useSteamTransport ? _steamClients.TryGetValue(sender.Value,out var steam) && steam.BranchSupport
                : _clients.TryGetValue(sender.Value,out var tcp) && tcp.BranchSupport;
    }

    private bool AdmitExitBranch(string id, int? branch, int? sender) =>
        !branch.HasValue || (branch >= 0 && id.Length != 0 && SupportsInteractionBranch(sender));

    private int? LocalExitBranch(string? id)
    {
        if ((!IsHost && !_hostBranchSupport) || string.IsNullOrEmpty(id) || ModEntry.me?._level is not { } level ||
            !InteractionRoom.MatchesId(level, id)) return null;
        return InteractionRoom.TryDescribe(level, id, false, out int token, out _) ? token : null;
    }

    // Exit coordination still has a useful local-room protocol on older peers.
    // Preserve the original frame for that connection, including its terminating newline.
    private static string ExitForPeer(string line, bool branchSupport)
    {
        if (branchSupport || line.Length == 0 || line[0] != 'E') return line;
        int at = line.LastIndexOf("|b=", StringComparison.Ordinal);
        if (at < 0) return line;
        int fields = line.AsSpan(0, at).Count('|');
        if ((fields == 8 && line.StartsWith("EXITREADY|", StringComparison.Ordinal)) ||
            (fields == 5 && line.StartsWith("EXITCOMMIT|", StringComparison.Ordinal)))
            return string.Concat(line.AsSpan(0, at), "\n");
        return line;
    }

    internal InteractionRoom AddressInteraction(Level? level)
    {
        if (level?.map is not { } map || BranchMapIdentity.IdOf(map) is not { Length: >0 } id) return default;
        if (!InteractionRoom.TryDescribe(level,id,true,out int token,out bool split)) return default;
        if (split) RememberSplit(id);
        if (!split && !KnownSplit(id)) return BranchMapIdentity.For(map).Address(id,null);
        if (!IsHost && !_hostBranchSupport) return default;
        return BranchMapIdentity.For(map).Address(id,token);
    }

    internal InteractionRoom AddressInteraction(string? id)
    {
        var level = ModEntry.me?._level;
        return level != null && InteractionRoom.MatchesId(level,id) ? AddressInteraction(level) : default;
    }

    internal bool MatchesInteraction(Level? level, string? id, int? branch)
    {
        if (level == null || BranchMapIdentity.IdOf(level.map) is not { Length: >0 } map) return false;
        if (string.IsNullOrWhiteSpace(id) ? branch.HasValue : !string.Equals(map,id.Trim(),StringComparison.Ordinal))
            return false;
        if (!branch.HasValue && KnownSplit(map)) return false;
        if (!InteractionRoom.TryDescribe(level,map,!branch.HasValue,out int token,out bool split)) return false;
        if (split) RememberSplit(map);
        return branch.HasValue ? branch == token : !split;
    }

    // Only the directly connected host may vouch for a relay. Old hosts strip the trailer.
    private bool AdmitInteraction(string id, int? branch, int? sender)
    {
        if (branch.HasValue) return branch >= 0 && id.Length != 0 && SupportsInteractionBranch(sender);
        if (KnownSplit(id)) return false;
        // Legacy events may enter the queue before hero creation. Forwarding
        // also requires a live local world, and application checks the target room again.
        return ModEntry.me?._level is not { } level || MatchesInteraction(level,id,null);
    }

    private static bool IsPositionalInteraction(string line) =>
        (line[0] is 'I' or 'i' && line.StartsWith("INTER",StringComparison.OrdinalIgnoreCase)) ||
        (line[0] is 'B' or 'b' && line.StartsWith("BOSSRUNE_UPDATE_CELLS|",StringComparison.OrdinalIgnoreCase));

    private static bool NeedsBranchSupport(string line) =>
        line.Length != 0 && IsPositionalInteraction(line) && line.Contains("|b=",StringComparison.Ordinal);

    private static bool MayForwardInteraction(string line) =>
        !IsPositionalInteraction(line) || NeedsBranchSupport(line) || ModEntry.me?._level != null;
}
