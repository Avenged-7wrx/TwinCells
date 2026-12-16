using System.Globalization;
using System.Runtime.CompilerServices;
using dc.level;
using dc.pr;

namespace DeadCellsMultiplayerMod.Interaction;

internal readonly record struct InteractionRoom(string? Wire)
{
    internal static string Clean(string? level) =>
        (level ?? string.Empty).Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);

    internal static string Trailer(int? branch) => branch switch
    {
        null => string.Empty,
        0 => "|b=0",
        _ => string.Create(CultureInfo.InvariantCulture, $"|b={branch}")
    };

    internal static int? ReadBranch(ReadOnlySpan<char> tail)
    {
        if (!tail.StartsWith("b=", StringComparison.Ordinal)) return null;
        return int.TryParse(tail[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : -1;
    }

    internal static int? ReadBranch(string[] fields, int at)
    {
        if (fields.Length <= at) return null;
        if (fields.Length == at+1) return ReadBranch(fields[at]);
        for (int i=at; i<fields.Length; i++)
            if (fields[i].StartsWith("b=",StringComparison.Ordinal)) return -1;
        return null;
    }

    internal static bool MatchesId(Level level, string? id) =>
        string.IsNullOrWhiteSpace(id) || string.Equals(BranchMapIdentity.IdOf(level.map), id.Trim(), StringComparison.Ordinal);

    internal static bool TryDescribe(Level level, string id, bool checkLegacy, out int token, out bool split)
    {
        token = CoopBranchVisibilityPatch.TokenFor(level, out var key);
        split = token != 0;
        if (token < 0 || key == null || key.EndsWith("|SUB:", StringComparison.Ordinal)) return false;

        // Membership is live even when subLevels is edited in place without changing its length.
        // Only a second main can collide with main. Sublevel hashes are in a disjoint range.
        var game = level.game;
        var retained = game?.subLevels;
        var current = game?.curLevel;
        int count = retained?.length ?? 0;
        var expectedId = id.Trim();
        for (int i = -1; i < count; i++)
        {
            var other = i < 0 ? current : retained!.getDyn(i) as Level;
            if (other == null || ReferenceEquals(other, level)) continue;
            if (token == 0 && other.isSubLevel)
            {
                if (!split && string.Equals(BranchMapIdentity.IdOf(other.map), expectedId, StringComparison.Ordinal)) split = true;
                continue;
            }
            var otherMap = other.map;
            if (otherMap == null || other.HashlinkPointer == level.HashlinkPointer) continue;
            var identity = BranchMapIdentity.For(otherMap);
            if (!string.Equals(identity.ReadId(otherMap), expectedId, StringComparison.Ordinal)) continue;
            split = true;
            bool sub = other.isSubLevel, secretOnly = !sub && other.isSecret;
            if (!sub && !secretOnly) { if (token == 0) return false; }
            else if (token != 0 && identity.SubToken(other, otherMap, secretOnly, out _) == token) return false;
        }
        if (checkLegacy && !split) split = BranchMapIdentity.For(level.map).HasBranches(level.map);
        return true;
    }
}

// One entry per native map, collected with its proxy. Network ingress and the game thread
// each have their own view. Never publish partially constructed keys between them.
internal sealed class BranchMapIdentity
{
    [ThreadStatic] private static ConditionalWeakTable<LevelMap, BranchMapIdentity>? _maps;
    [ThreadStatic] private static int _observedLayoutRevision;
    private static int _layoutRevision;
    internal static void LayoutChanged() => Interlocked.Increment(ref _layoutRevision);
    internal static BranchMapIdentity For(LevelMap map)
    {
        int revision = Volatile.Read(ref _layoutRevision);
        if (_observedLayoutRevision != revision)
        {
            _maps = null;
            _observedLayoutRevision = revision;
        }
        return (_maps ??= new()).GetValue(map, static _ => new BranchMapIdentity());
    }

    private dc.String? _nativeId;
    private string? _id;
    private string? _key;
    private string? _plainWire, _taggedWire;
    private int _token, _wireToken;
    private int _seed, _width, _height, _uid;
    private bool _secretOnly;
    private dc.hl.types.ArrayObj? _rooms, _layoutRooms;
    private int _count, _layoutCount;
    private bool _layoutSplit;

    internal static string? IdOf(LevelMap? map) => map == null ? null : For(map).ReadId(map);

    internal string? ReadId(LevelMap map)
    {
        var id = map.id;
        if (!ReferenceEquals(_nativeId, id))
        {
            if (_nativeId != null) NetNode.InvalidateChestLayout();
            _nativeId = id;
            _id = id?.ToString();
            _key = _plainWire = _taggedWire = null;
        }
        return _id;
    }

    internal InteractionRoom Address(string id, int? token)
    {
        var plain = _plainWire ??= InteractionRoom.Clean(id);
        if (!token.HasValue) return new(plain);
        if (_taggedWire == null || _wireToken != token.Value)
        {
            _wireToken = token.Value;
            _taggedWire = plain + InteractionRoom.Trailer(token);
        }
        return new(_taggedWire);
    }

    internal int SubToken(Level level, LevelMap map, bool secretOnly, out string? key)
    {
        var id = ReadId(map);
        var rooms = map.rooms;
        int count = rooms?.length ?? 0;
        int seed = map.seed, width = map.wid, height = map.hei, uid = level.__uid;
        bool complete = map.initDone && rooms != null;
        if (complete && _key != null && ReferenceEquals(rooms, _rooms) && count == _count &&
            seed == _seed && width == _width && height == _height && uid == _uid && _secretOnly == secretOnly)
        {
            key = _key;
            return _token;
        }
        if (_key != null) NetNode.InvalidateChestLayout();
        var ids = new List<int>();
        bool child = false;
        for (int i = 0; i < count; i++)
        {
            if (rooms!.getDyn(i) is not Room { isZChild: true } room) continue;
            child = true;
            var links = room.zLinks;
            for (int j = 0; j < (links?.length ?? 0); j++)
                if (links!.getDyn(j) is Hashlink.Virtuals.virtual_contentClue_doorId_id_map_ link) ids.Add(link.id);
        }
        key = CoopBranchVisibilityRules.Key(id, seed, width, height, secretOnly, child, ids);
        _key = complete && CoopBranchVisibilityRules.KeyComplete(secretOnly, child, ids.Count) ? key : null;
        _rooms = rooms;
        _count = count;
        _seed = seed;
        _width = width;
        _height = height;
        _uid = uid;
        _secretOnly = secretOnly;
        _token = key == null ? -1 : CoopBranchVisibilityRules.Token(key);
        return _token;
    }

    internal bool HasBranches(LevelMap map)
    {
        var rooms = map.rooms;
        if (rooms == null) { _layoutRooms = null; return true; }
        int count = rooms.length;
        bool complete = map.initDone;
        if (complete && ReferenceEquals(rooms, _layoutRooms) && count == _layoutCount) return _layoutSplit;
        bool split = false;
        for (int i = 0; i < count; i++)
            if (rooms.getDyn(i) is Room room && (room.isZChild || room.zLinks?.length > 0))
            {
                split = true;
                break;
            }
        _layoutRooms = complete ? rooms : null;
        _layoutCount = count;
        return _layoutSplit = split;
    }
}
