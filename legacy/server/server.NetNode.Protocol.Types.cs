using System;
using System.Collections.Generic;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public sealed partial class NetNode
{
    // Unknown connections hold optional preparation. The join protocol opens it
    // after a fresh admission or after a joining client finishes world activation.
    internal volatile bool LevelAssetReadAheadAllowed;

    internal bool HostMobSyncDisabled;
    // Set only by an accepted pre-extension protocol-109 snapshot, never by a single registry packet.
    internal bool LegacyMobRegistry;

    public readonly struct RemoteSnapshot
    {
        public readonly int Id;
        public readonly double X;
        public readonly double Y;
        public readonly int Dir;
        public readonly string? LevelId;
        public readonly string? RoomLevelId;
        public readonly int? RoomId;
        public readonly bool HasRoom;
        public readonly string? Anim;
        public readonly int? AnimQueue;
        public readonly bool? AnimG;
        public readonly bool HasAnim;
        public readonly string? Username;
        public readonly string? HeadAnim;
        public readonly bool HasHeadAnim;

        public RemoteSnapshot(
            int id,
            double x,
            double y,
            int dir,
            string? levelId,
            string? roomLevelId,
            int? roomId,
            bool hasRoom,
            string? anim,
            int? animQueue,
            bool? animG,
            bool hasAnim,
            string? username,
            string? headAnim,
            bool hasHeadAnim)
        {
            Id = id;
            X = x;
            Y = y;
            Dir = dir;
            LevelId = levelId;
            RoomLevelId = roomLevelId;
            RoomId = roomId;
            HasRoom = hasRoom;
            Anim = anim;
            AnimQueue = animQueue;
            AnimG = animG;
            HasAnim = hasAnim;
            Username = username;
            HeadAnim = headAnim;
            HasHeadAnim = hasHeadAnim;
        }
    }

    public readonly struct RemoteWeaponSnapshot
    {
        public readonly int Id;
        public readonly string? Kind;
        public readonly int Slot;
        public readonly int PermanentId;
        public readonly int? Ammo;

        public RemoteWeaponSnapshot(int id, string? kind, int slot, int permanentId, int? ammo)
        {
            Id = id;
            Kind = kind;
            Slot = slot;
            PermanentId = permanentId;
            Ammo = ammo;
        }
    }

    public readonly struct RemoteAttack
    {
        // Local reader time, and the slot's INV count at that point. Neither the wire nor
        // part 19's comparison uses them.
        internal long ReceivedAtTicks { get; init; }
        internal int InventoryRevision { get; init; }
        public readonly int Id;
        public readonly string? Kind;
        public readonly int Slot;
        public readonly int PermanentId;
        public readonly int? Ammo;
        public readonly RemoteAttackAction Action;

        public RemoteAttack(int id, string? kind, int slot, int permanentId, int? ammo, RemoteAttackAction action)
        {
            Id = id;
            Kind = kind;
            Slot = slot;
            PermanentId = permanentId;
            Ammo = ammo;
            Action = action;
        }
    }

    public readonly struct RemoteHpSnapshot
    {
        public readonly int Id;
        public readonly int Life;
        public readonly int MaxLife;
        public readonly int Lif;
        public readonly int BonusLife;
        public readonly int Recover;
        public readonly string? Username;

        public RemoteHpSnapshot(int id, int life, int maxLife, int lif, int bonusLife, int recover, string? username)
        {
            Id = id;
            Life = life;
            MaxLife = maxLife;
            Lif = lif;
            BonusLife = bonusLife;
            Recover = recover;
            Username = username;
        }
    }

    public readonly struct RemoteUserSnapshot
    {
        public readonly int Id;
        public readonly string? Username;

        public RemoteUserSnapshot(int id, string? username)
        {
            Id = id;
            Username = username;
        }
    }

    public readonly struct MobStateSnapshot
    {
        // Local reader Stopwatch time. Neither state codec serializes this.
        internal long ArrivalTicks { get; init; }
        public readonly int Index;
        public readonly int Generation;
        public readonly double X;
        public readonly double Y;
        public readonly int Dir;
        public readonly int Life;
        public readonly int MaxLife;
        public readonly string AnimPayload;
        public readonly string Type;
        public readonly string StatePayload;
        public readonly double Time;
        public readonly double Dx;
        public readonly double Dy;

        public MobStateSnapshot(int index, double x, double y, int dir, int life, int maxLife, string animPayload, string type, string statePayload = "", int generation = 0, double time = 0.0, double dx = 0.0, double dy = 0.0)
        {
            Index = index;
            Generation = generation;
            X = x;
            Y = y;
            Dir = dir;
            Life = life;
            MaxLife = maxLife;
            AnimPayload = animPayload ?? string.Empty;
            Type = type ?? string.Empty;
            StatePayload = statePayload ?? string.Empty;
            Time = time;
            Dx = dx;
            Dy = dy;
        }
    }

    public readonly struct MobMoveSnapshot
    {
        // Follows the pose, even when its animation was carried from a prior MOVE.
        internal long ArrivalTicks { get; init; }
        // The explicit animation of a MOBMOVE2 row: its MOBANIM2 slot (zero without one), row flags and frame. The guest
        // fills AnimPayload in when it knows the slot. AnimTime is the host time of the change, also under a newer pose.
        internal byte AnimSlot { get; init; }
        internal byte AnimFlags { get; init; }
        internal ushort AnimFrame { get; init; }
        internal double AnimTime { get; init; }
        internal bool HasAnim => AnimSlot != 0 || !string.IsNullOrEmpty(AnimPayload);
        public readonly int Index;
        public readonly int Generation;
        public readonly double X;
        public readonly double Y;
        public readonly int Dir;
        public readonly string AnimPayload;
        public readonly double Time;
        public readonly double Dx;
        public readonly double Dy;

        public MobMoveSnapshot(int index, double x, double y, int dir, string animPayload, int generation = 0, double time = 0.0, double dx = 0.0, double dy = 0.0)
        {
            Index = index;
            Generation = generation;
            X = x;
            Y = y;
            Dir = dir;
            AnimPayload = animPayload ?? string.Empty;
            Time = AnimTime = time;
            Dx = dx;
            Dy = dy;
        }

        internal MobMoveSnapshot Bind(int index, int generation) => new(index, X, Y, Dir, AnimPayload, generation, Time, Dx, Dy)
            { AnimSlot = AnimSlot, AnimFlags = AnimFlags, AnimFrame = AnimFrame };

        // This pose with the animation of another row, or with none.
        internal MobMoveSnapshot WithAnim(in MobMoveSnapshot source, string? payload = null) =>
            new(Index, X, Y, Dir, payload ?? source.AnimPayload, Generation, Time, Dx, Dy)
            {
                ArrivalTicks = ArrivalTicks, AnimSlot = source.AnimSlot, AnimFlags = source.AnimFlags,
                AnimFrame = source.AnimFrame, AnimTime = source.AnimTime
            };
    }

    public readonly struct MobHit
    {
        public readonly int UserId;
        public readonly int MobIndex;
        public readonly int Generation;
        public readonly int Hp;
        public readonly double X;
        public readonly double Y;
        public readonly string Type;
        public readonly double DamageHint;
        public readonly string? Source;

        // The 113 combat records. A guest strike (Legacy, Seq above 0) has its damage in DamageHint and its sender in
        // UserId. In a verdict UserId is the actor, Hp the HP after the strike or -1, and DamageHint the HP it took.
        internal HitOutcome Outcome { get; init; }
        internal uint Seq { get; init; }
        internal StrikeTerms Terms { get; init; }
        internal ulong Time { get; init; }

        public MobHit(int userId, int mobIndex, int hp, double x, double y, string type = "", int generation = 0, double damageHint = 0.0)
            : this(userId, mobIndex, hp, x, y, type, generation, damageHint, null) { }

        public MobHit(int userId, int mobIndex, int hp, double x, double y, string type, int generation, double damageHint, string? source)
        {
            UserId = userId;
            MobIndex = mobIndex;
            Generation = generation;
            Hp = hp;
            X = x;
            Y = y;
            Type = type ?? string.Empty;
            Source = source;
            DamageHint = double.IsFinite(damageHint) && damageHint > 0.0 ? damageHint : 0.0;
        }
    }

    public readonly struct MobDie
    {
        public readonly int UserId;
        public readonly int MobIndex;
        public readonly int Generation;
        public readonly double X;
        public readonly double Y;
        public readonly string Type;

        public readonly char StoryReward;

        public MobDie(int userId, int mobIndex, double x, double y, int generation = 0, string type = "")
            : this(userId, mobIndex, x, y, generation, type, '\0') { }

        public MobDie(int userId, int mobIndex, double x, double y, int generation, string type, char storyReward)
        {
            StoryReward = storyReward;
            UserId = userId;
            MobIndex = mobIndex;
            X = x;
            Y = y;
            Generation = generation;
            Type = type ?? string.Empty;
        }
    }

    // Optional birth evidence in protocol 109. X/Y on MOBREG remain live world positions.
    public readonly record struct MobSpawn(int Room, int X, int Y, int Flags, string Kind, string? Rune)
    {
        internal const int Registered = 1, Planned = 2, Elite = 4, Shrine = 8, NoEliteSkill = 16;
        internal bool Known => (Flags & Registered) != 0 && (Flags & ~31) == 0 &&
            !string.IsNullOrEmpty(Kind) && Kind.Length <= 256 && (Rune == null || Rune.Length <= 256);
    }

    public readonly record struct BossPartActivation(int AttackTier, int LifeTier, bool Visible)
    {
        internal bool Valid => AttackTier > 0 && LifeTier > 0;
    }

    public readonly struct MobRegistryEntry
    {
        public readonly int NetId;
        public readonly int Generation;
        public readonly string Type;
        public readonly double X;
        public readonly double Y;

        public readonly MobSpawn Spawn;
        // A mob parent's host NetId, or the complemented marker cell of a level-authored manager.
        public long BossOwner { get; init; }
        // Hand side (1 left, 2 right) or the tentacle factory's sweep argument (0/1).
        public int BossSlot { get; init; }
        public double HurtParent { get; init; }
        public BossPartActivation? Activation { get; init; }

        public MobRegistryEntry(int netId, int generation, string type, double x, double y)
            : this(netId, generation, type, x, y, default) { }

        public MobRegistryEntry(int netId, int generation, string type, double x, double y, MobSpawn spawn)
        {
            Spawn = spawn;
            NetId = netId;
            Generation = generation;
            Type = type ?? string.Empty;
            X = x;
            Y = y;
        }
    }

    public readonly struct MobAttack
    {
        public readonly int Index;
        public readonly int Generation;
        public readonly string SkillId;
        public readonly bool RequiresTargetInArea;
        public readonly int? Data;
        public readonly double X;
        public readonly double Y;
        public readonly int TargetUserId;
        public readonly int Dir;
        public readonly double BlockSeconds;
        public readonly double ForcedDirSeconds;
        public readonly string Type;
        public readonly int AttackSeq;
        public readonly string? GridPattern;

        public MobAttack(int index, string skillId, bool requiresTargetInArea, int? data, double x, double y, int targetUserId, int dir = 0, double blockSeconds = 0, double forcedDirSeconds = 0, string type = "", int generation = 0, int attackSeq = 0)
            : this(index, skillId, requiresTargetInArea, data, x, y, targetUserId, dir, blockSeconds, forcedDirSeconds, type, generation, attackSeq, null) { }

        public MobAttack(int index, string skillId, bool requiresTargetInArea, int? data, double x, double y, int targetUserId, int dir, double blockSeconds, double forcedDirSeconds, string type, int generation, int attackSeq, string? gridPattern)
        {
            Index = index;
            Generation = generation;
            SkillId = skillId ?? string.Empty;
            RequiresTargetInArea = requiresTargetInArea;
            Data = data;
            X = x;
            Y = y;
            TargetUserId = targetUserId;
            Dir = dir;
            BlockSeconds = blockSeconds;
            ForcedDirSeconds = forcedDirSeconds;
            Type = type ?? string.Empty;
            AttackSeq = attackSeq;
            GridPattern = gridPattern;
        }
    }

    public readonly struct MobEventUpdate
    {
        public readonly int Index;
        public readonly int Generation;
        public readonly double X;
        public readonly double Y;
        public readonly int Dir;
        public readonly IReadOnlyList<string> Events;
        public readonly string Type;

        public MobEventUpdate(int index, double x, double y, int dir, IReadOnlyList<string> events, string type = "", int generation = 0)
        {
            Index = index;
            Generation = generation;
            X = x;
            Y = y;
            Dir = dir;
            Events = events ?? Array.Empty<string>();
            Type = type ?? string.Empty;
        }
    }

    public readonly struct MobDraw
    {
        public readonly int UserId;
        public readonly int MobIndex;
        public readonly int Generation;
        public readonly bool IsOutOfGame;
        public readonly bool IsOnScreen;

        public MobDraw(int userId, int mobIndex, bool isOutOfGame, bool isOnScreen, int generation = 0)
        {
            UserId = userId;
            MobIndex = mobIndex;
            Generation = generation;
            IsOutOfGame = isOutOfGame;
            IsOnScreen = isOnScreen;
        }
    }

    public readonly struct ExitReadyState
    {
        public readonly int UserId;
        public readonly int DoorCx;
        public readonly int DoorCy;
        public readonly bool Pressed;
        public readonly bool InsideCircle;
        public readonly bool IsOutOfGame;
        public readonly bool IsOnScreen;
        public readonly string LevelId;
        public int? Branch { get; init; }

        public ExitReadyState(int userId, int doorCx, int doorCy, bool pressed, bool insideCircle, bool isOutOfGame, bool isOnScreen, string? levelId = null)
        {
            UserId = userId;
            DoorCx = doorCx;
            DoorCy = doorCy;
            Pressed = pressed;
            InsideCircle = insideCircle;
            IsOutOfGame = isOutOfGame;
            IsOnScreen = isOnScreen;
            LevelId = levelId ?? string.Empty;
        }
    }

    public readonly struct PlayerDownState
    {
        // Local provenance for a body consumed after a disconnect or a world cut. Never serialized.
        internal readonly long ReceivedAtTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        public readonly int UserId;
        public readonly bool IsDowned;
        public readonly double X;
        public readonly double Y;
        public readonly string LevelId;
        public readonly bool HasHeadPosition;
        public readonly double HeadX;
        public readonly double HeadY;
        public readonly bool HasHeadAnim;
        public readonly string? HeadAnim;

        public PlayerDownState(int userId, bool isDowned, double x, double y, string levelId, bool hasHeadPosition = false, double headX = 0, double headY = 0, bool hasHeadAnim = false, string? headAnim = null)
        {
            UserId = userId;
            IsDowned = isDowned;
            X = x;
            Y = y;
            LevelId = levelId ?? string.Empty;
            HasHeadPosition = hasHeadPosition;
            HeadX = headX;
            HeadY = headY;
            HasHeadAnim = hasHeadAnim;
            HeadAnim = hasHeadAnim ? (headAnim ?? string.Empty) : null;
        }
    }

    public readonly struct HostSpawnAnchor
    {
        public readonly int Cx;
        public readonly int Cy;
        public readonly string LevelId;

        public HostSpawnAnchor(int cx, int cy, string? levelId)
        {
            Cx = cx;
            Cy = cy;
            LevelId = levelId ?? string.Empty;
        }
    }

    public readonly struct ExitTransitionCommit
    {
        public readonly long Sequence;
        public readonly int DoorCx;
        public readonly int DoorCy;
        public readonly string FromLevelId;
        public readonly string DestinationLevelId;
        internal long ReceivedAtTick { get; init; }
        public int? Branch { get; init; }

        public ExitTransitionCommit(long sequence, int doorCx, int doorCy, string? fromLevelId, string? destinationLevelId)
        {
            Sequence = sequence;
            DoorCx = doorCx;
            DoorCy = doorCy;
            FromLevelId = fromLevelId ?? string.Empty;
            DestinationLevelId = destinationLevelId ?? string.Empty;
        }
    }

    public readonly struct PlayerReviveRequest
    {
        public readonly int ReviverId;
        public readonly int TargetId;
        // Local PREVIVE reader clock only. The wire carries just the two IDs.
        internal long ReceivedAtTicks { get; init; }

        public PlayerReviveRequest(int reviverId, int targetId)
        {
            ReviverId = reviverId;
            TargetId = targetId;
        }
    }
}
