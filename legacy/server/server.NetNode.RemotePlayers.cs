using System.Diagnostics;
using System.Globalization;
using AnimationEdge = (string Name, int? Queue, bool? G, long Time, bool Loop);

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
            peer.SyncAnimationScope();
            peer.HasRemote = _hasRemote = true;
            if (_primaryRemoteId == 0) _primaryRemoteId = id.Value;
        }
    }

    internal long OpeningGeneration;
    internal string? HiddenDisconnect;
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
        private readonly Queue<AnimationEdge> _animations = new();
        private AnimationEdge _animationTail;
        private bool _repeatPending, _offeredLoop, _cursorHeld, _deferredRepair;
        private bool _repairOnAck;
        public bool AttackInInbox;
        private AnimationEdge PendingLoop;
        // The last loop a presenter finished with, while no newer edge has arrived.
        private AnimationEdge _shownLoop;
        private bool _attackAfterEdge;
        private long LastConsumeTicks = -1;
        private long _animationSegment, _animationSlot, _animationCut, _lastLoopReceipt;
        public int? AttackDir;
        public long AttackSample;
        private long _attackBound;
        private string? _animationLevel;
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
        private int _inventory0, _inventory1;

        // An INV without a slot can replace either weapon.
        public void CountInventory(int slot)
        {
            if (slot != 1) _inventory0++;
            if (slot != 0) _inventory1++;
        }

        public int InventoryRevision(int slot) => slot == 0 ? _inventory0 : slot == 1 ? _inventory1 : 0;

        public RemotePlayerState(int id)
        {
            Id = id;
        }

        public void BindAttack(long now)
        {
            _attackBound = now;
            AttackDir = Dir;
            AttackSample = History.LatestSampleTime;
        }

        public void RefreshAttackTurn()
        {
            // A correction must not open another window. Confirmations with the same
            // direction must not extend the cursor hold past the actual turn, either.
            if (AttackDir is int held && held != Dir && History.InAttackTurnWindow(_attackBound))
            {
                AttackDir = Dir;
                AttackSample = History.LatestSampleTime;
            }
        }

        // Accessed under NetNode._sync. A POS can advance the segment or level without a LEVEL.
        // Check before accepting the next edge as well as before showing an old pending loop.
        public void SyncAnimationScope()
        {
            var level = HasDisplayPosition ? LevelId : AnnouncedLevelId ?? LevelId;
            // A spatial cut retires a cursor hold. A parked, untimed feed has no hold
            // and must retain its last loop across jumps on the same level.
            bool segment = _animationSegment != PositionSegment;
            if (_animationSlot != PositionSlotBase || (_animationLevel != null && _animationLevel != level) ||
                (segment && !HasDisplayPosition))
                ClearAnimations();
            else if (segment)
                CarryTeleportAnimations();
            else if (_animationCut != History.CutRevision)
            {
                AttackDir = null;
                if (_cursorHeld) ClearAnimations();
            }
            _animationCut = History.CutRevision;
            _animationSegment = PositionSegment;
            _animationSlot = PositionSlotBase;
            _animationLevel = level;
        }

        // Protocol 112 has no ANIM segment. On a POS-only teleport the native play
        // can precede the announcing POS, even across a draw. Keep the unplayed
        // suffix since the last old pose. A tie on the reader clock favours delivery.
        // Without a newer edge, TCP may never resend the last unplayed loop.
        private void CarryTeleportAnimations()
        {
            long fence = History.ArrivalBeforeClear ?? long.MinValue;
            while (_animations.TryPeek(out var edge) && edge.Time < fence)
            {
                _animationNameBytes -= _animations.Dequeue().Name.Length * sizeof(char);
                if (edge.Loop) PendingLoop = edge;
            }
            if (_animations.Count == 0)
            {
                _animationsFolded = false;
                // Re-arm only outstanding work. A coalesced repeat owns its latest
                // receipt. Leave an ATK/INT-cleared tail empty for weapon repair.
                if (_animationTail.Name != null)
                {
                    if (!_repeatPending) _animationTail = PendingLoop;
                    _repeatPending = _animationTail.Loop;
                    if (_repeatPending) _animationTail.Time = _lastLoopReceipt;
                    PendingLoop = default;
                }
            }
            else if (PendingLoop.Time < fence) PendingLoop = default;
            _offeredLoop = _cursorHeld = _deferredRepair = _repairOnAck = false;
            AttackDir = null;
        }

        public void ClearAnimations()
        {
            _animations.Clear();
            _animationNameBytes = 0;
            _animationsFolded = false;
            _animationTail = PendingLoop = _shownLoop = default;
            _cursorHeld = _repeatPending = _offeredLoop = _repairOnAck = _deferredRepair = false;
            AttackInInbox = _attackAfterEdge = false;
            _animationLevel = null;
            AttackDir = null;
            LastConsumeTicks = -1;
        }

        public string EnqueueAnimation(ReadOnlySpan<char> name, int? queue, bool? g, long arrival)
        {
            SyncAnimationScope();
            if (name.Length is 0 or > MaxAnimationNameChars)
                throw PendingReceiveFull.Animation("name-length", Id, _animations.Count, _animationNameBytes, name.Length);
            // Before the first positioned snapshot the first arrival bounds the parked interval.
            if (LastConsumeTicks < 0) LastConsumeTicks = arrival;
            _repairOnAck = _deferredRepair = false;
            if (_animationTail.Loop && queue == _animationTail.Queue && g == _animationTail.G &&
                name.SequenceEqual(_animationTail.Name))
            {
                // A later duplicate cannot postpone a refresh already waiting at the cursor.
                _lastLoopReceipt = arrival;
                if (!_repeatPending) _animationTail.Time = arrival;
                _repeatPending = _animations.Count == 0;
                return _animationTail.Name;
            }

            _repeatPending = _attackAfterEdge = false;
            _shownLoop = default;
            var storedName = name.ToString();
            var loop = DeadCellsMultiplayerMod.ModEntry.IsRemoteLoop(storedName);
            if (_animationsFolded || _animations.Count >= MaxAnimationItems ||
                name.Length * sizeof(char) > MaxAnimationNameBytes - _animationNameBytes)
            {
                // While parked keep just the predecessor needed by either fold: a shot
                // immediately before a loop, or the last loop before a trailing shot.
                AnimationEdge tail = default, lastLoop = default;
                while (_animations.TryDequeue(out var old))
                {
                    tail = old;
                    if (old.Loop) lastLoop = old;
                }
                _animationNameBytes = 0;
                _animationsFolded = true;
                var keep = loop ? (tail.Loop ? default : tail) : lastLoop;
                if (keep.Name != null) AddAnimation(keep);
            }
            _animationTail = (storedName, queue, g, arrival, loop);
            if (loop) _lastLoopReceipt = arrival;
            AddAnimation(_animationTail);
            return storedName;
        }

        private void AddAnimation(AnimationEdge edge)
        {
            _animations.Enqueue(edge);
            _animationNameBytes += edge.Name.Length * sizeof(char);
        }

        // ATK and INT have their own ordered queue. An equal ANIM after either is a new edge.
        public void BreakAnimationRepeat(bool interrupt)
        {
            SyncAnimationScope();
            _animationTail = default;
            _repeatPending = _deferredRepair = _repairOnAck = false;
            AttackInInbox = true;
            // INT can trail the loop that replaced the swing. That loop is still the current one.
            if (!interrupt) _attackAfterEdge = true;
        }

        public AnimationEdge TakeFolded(long now, bool waitingForAttack = false)
        {
            SyncAnimationScope();
            bool stalled = LastConsumeTicks >= 0 && now - LastConsumeTicks > Stopwatch.Frequency / 4;
            LastConsumeTicks = now;
            _cursorHeld = _offeredLoop = _repairOnAck = false;
            // A displayed post-ATK loop needs one repair after the weapon takes
            // the press. Dialog frames and unsuccessful readiness probes do not count.
            if (_deferredRepair)
            {
                if (waitingForAttack) return default;
                _deferredRepair = false;
                _repeatPending = true;
            }
            if (!_repeatPending && _animations.Count == 0 && PendingLoop.Name == null)
                return default;

            // Fold every eligible edge in this draw. The unread suffix stays in the same
            // bounded queue, charged to the same byte budget. A parked consumer still
            // discards all shots, including a future shot that would otherwise escape later.
            double through = History.AnimationThrough(now);
            long oldest = now - 150 * Stopwatch.Frequency / 1000;
            AnimationEdge previous = default, newest = default;
            if (_repeatPending && (stalled || _animationTail.Time <= through || _animationTail.Time < oldest))
            {
                newest = _animationTail;
                _repeatPending = false;
            }
            while (_animations.TryPeek(out var edge))
            {
                if (!stalled && edge.Time > through && edge.Time >= oldest) break;
                _animations.Dequeue();
                _animationNameBytes -= edge.Name.Length * sizeof(char);
                previous = newest;
                newest = edge;
                if (stalled && edge.Loop) PendingLoop = edge;
            }
            if (_animations.Count == 0)
            {
                _animationNameBytes = 0;
                _animationsFolded = false;
            }
            _cursorHeld = _repeatPending || _animations.Count != 0;

            if (newest.Loop) PendingLoop = newest;
            if (!stalled && newest.Name != null)
            {
                if (!newest.Loop)
                {
                    PendingLoop = default;
                    return newest;
                }
                if (previous.Name != null && !previous.Loop &&
                    now - previous.Time < 150 * Stopwatch.Frequency / 1000)
                    return previous;
            }

            if (PendingLoop.Time > through && PendingLoop.Time >= oldest)
            {
                _cursorHeld = true;
                return default;
            }
            _offeredLoop = PendingLoop.Name != null;
            // ATK/INT clears the tail. Only the latest loop received after that
            // boundary can repair a later weapon step, even across several acks.
            _repairOnAck = waitingForAttack && !stalled && !_cursorHeld && _animationTail.Loop;
            return PendingLoop;
        }

        public void FinishLoop(bool heldByWeapon = false)
        {
            // An ack for the preceding one-shot must not consume the next frame's loop.
            if (!_offeredLoop) return;
            _deferredRepair = !heldByWeapon && _repairOnAck;
            _shownLoop = _animations.Count == 0 ? PendingLoop : default; // a waiting edge is newer
            PendingLoop = default;
            _offeredLoop = false;
        }

        // A swing sends no pose until it is over. A sprite that showed this loop until now keeps
        // it meanwhile, but a new one starts idle instead of running on the spot.
        public void ReofferLoop(bool newSprite)
        {
            if (PendingLoop.Name == null && !_repeatPending && _animations.Count == 0 && !(newSprite && _attackAfterEdge))
                PendingLoop = _shownLoop;
        }

        public void RetireWorld()
        {
            CutDisplayPosition();
            MotionDown = MotionLift = false;
            AnnouncedLevelId = LevelId = RoomLevelId = null;
            HasLegacyLevel = false;
            RoomId = null;
            HasPosition = HasRoom = HasHeadAnim = HasWeaponUpdate = false;
            HeadAnim = string.Empty;
            ClearAnimations();
        }
    }
}
