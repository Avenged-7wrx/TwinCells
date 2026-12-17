using System.Globalization;

public sealed partial class NetNode
{
    private void ReceiveLevel(string line, int? senderId, bool forceSenderId)
    {
        bool ordered = line.StartsWith("LEVELEPOCH|", StringComparison.OrdinalIgnoreCase);
        var fields = line.Split('|', ordered ? 5 : 3);
        int? id = senderId;
        if (fields.Length >= 3)
        {
            if (!int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
                !IsPlayerId(parsed)) return;
            if (!forceSenderId) id = parsed;
        }
        if (id == null || !IsPlayerId(id.Value)) return;
        long world = 0, segment = 0;
        if (ordered && (fields.Length != 5 ||
            !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out world) ||
            !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out segment))) return;
        var level = ClampProtocolText(fields[^1], MaxIdentityFieldChars);
        lock (_sync)
        {
            // Only the local framing stamp identifies the world of a bare LEVEL.
            if (!ordered && (RestartPending || (_handlingPosition is { } framed &&
                ReferenceEquals(framed.Line, line) && framed.Stamp.Epoch != _downedWorld))) return;
            var peer = GetOrCreateRemoteLocked(id.Value);
            if (ordered)
            {
                // Remember the protocol even when this world is stale: its following compatibility
                // LEVEL must not undo the rejection. POS uses the same sender generation and segment.
                peer.UsesLevelEpoch = true;
                if (RestartPending || world != PairedPositionGeneration || segment < peer.PositionSegment) return;
                peer.HasLegacyLevel = false;
            }
            else
            {
                if (peer.UsesLevelEpoch) return;
                peer.HasLegacyLevel = true;
            }
            if (peer.AnnouncedLevelId != level || (ordered && segment != peer.PositionSegment))
                peer.CutDisplayPosition();
            if (ordered) peer.PositionSegment = segment;
            if (peer.MotionDown && peer.DownedLevelId != level) peer.MotionDown = false;
            peer.AnnouncedLevelId = level;
            peer.HasRemote = _hasRemote = true;
            if (_primaryRemoteId == 0) _primaryRemoteId = id.Value;
        }
    }

    /// <summary>Network-layer state for one remote player, separate from its in-world GhostKing.</summary>
    private sealed class RemotePlayerState
    {
        public int Id { get; }
        public double X;
        public double Y;
        public int Dir = 1;
        public bool HasPosition;
        public string? AnnouncedLevelId;
        public bool HasLegacyLevel, UsesLevelEpoch;
        public bool HasDisplayPosition;
        public long LastPositionSequence, LastRelayedPositionSequence;
        public long PositionSegment, PositionSlotBase;

        public void CutDisplayPosition()
        {
            HasDisplayPosition = false;
            DownedX = double.NaN;
            History.Clear();
        }
        public readonly TwinCells.Presence.PositionHistory History = new();
        public bool MotionDown, MotionLift;
        public double DownedX, DownedY;
        public string? DownedLevelId;
        public long DownedSinceTicks;
        public bool HasRemote;
        public string? LevelId;
        public string? RoomLevelId;
        public int? RoomId;
        public bool HasRoom;
        private const int MaxAnimationItems = 1024;
        private const int MaxAnimationNameChars = 256;
        private const int MaxAnimationNameBytes = 64 * 1024;
        private readonly Queue<(string Name, int? Queue, bool? G)> _animations = new();
        private int _animationNameBytes;
        // Set when a parked consumer let the queue reach a bound; cleared when the consumer takes an edge.
        private bool _animationsFolded;
        public int Life;
        public int MaxLife;
        public int Lif;
        public int BonusLife;
        public int Recover;
        public string? Username;
        public bool Ready;
        public string? CoopId;
        public bool HasContinueSave;
        public string? Skin;
        public string? Head;
        public string HeadAnim = string.Empty;
        public bool HasHeadAnim;
        public string? WeaponKind;
        public int WeaponSlot;
        public int WeaponPermanentId;
        public int WeaponAmmo = int.MinValue;
        public bool HasWeaponUpdate;

        public RemotePlayerState(int id)
        {
            Id = id;
        }

        // Accessed under NetNode._sync. Charge the string's UTF-16 payload; the item
        // limit separately bounds the strings' headers and the queue's tuple storage.
        // ANIM is realtime presentation (unreliable on Steam, droppable on TCP). Its consumer, the ghost
        // snapshot, is parked through a cinematic without a presenter, so reaching a bound proves the
        // queued edges are stale: fold them into the newest edge, and let each later edge replace it until
        // the consumer takes one, instead of failing the link. Below the bounds every edge is kept in order.
        public string EnqueueAnimation(ReadOnlySpan<char> name, int? queue, bool? g)
        {
            if (name.Length is 0 or > MaxAnimationNameChars)
                throw PendingReceiveFull.Animation("name-length", Id, _animations.Count, _animationNameBytes, name.Length);
            if (_animationsFolded || _animations.Count >= MaxAnimationItems ||
                name.Length * sizeof(char) > MaxAnimationNameBytes - _animationNameBytes)
            {
                _animations.Clear();
                _animationNameBytes = 0;
                _animationsFolded = true;
            }

            var storedName = name.ToString();
            _animations.Enqueue((storedName, queue, g));
            _animationNameBytes += storedName.Length * sizeof(char);
            return storedName;
        }

        public bool TryTakeAnimation(out (string Name, int? Queue, bool? G) edge)
        {
            if (!_animations.TryDequeue(out edge)) return false;
            _animationNameBytes -= edge.Name.Length * sizeof(char);
            _animationsFolded = false;
            return true;
        }

        public void RetireWorld()
        {
            CutDisplayPosition();
            MotionDown = MotionLift = false;
            AnnouncedLevelId = LevelId = RoomLevelId = null;
            HasLegacyLevel = false;
            RoomId = null;
            HasPosition = HasRoom = HasHeadAnim = HasWeaponUpdate = false;
            _animations.Clear();
            _animationNameBytes = 0;
            _animationsFolded = false;
        }
    }
}
