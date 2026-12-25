using System.Collections.Concurrent;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

namespace TwinCells.Presence
{
    internal sealed partial class PositionHistory
    {
        // One 30 Hz position period plus one 60 Hz frame. Compare the reader ticks of the
        // turn itself, not sender time, a later confirmation or the draw that drains them.
        // A turn received before the bind always counts. It was only drained later, behind
        // a blocked line or a spent budget, and a full drain would have bound the press to it.
        private const int AttackTurnWindowMs = 50;
        internal bool InAttackTurnWindow(long bound) =>
            TurnArrival is long turn && turn - bound <= AttackTurnWindowMs * Hz / 1000;
    }
}

public sealed partial class NetNode
{
    private static class EmptyListCache<T>
    {
        internal static readonly List<T> Instance = new(0);
    }

    private static class ConsumedListPool<T>
    {
        internal static readonly ConcurrentBag<List<T>> Pool = new();
    }

    private const int RetainedConsumedListCapacity = 1024;
    [ThreadStatic] private static HashSet<object>? lootBatchesInUse;

    private static List<T> RentConsumedList<T>(int minCapacity = 0)
    {
        if (!ConsumedListPool<T>.Pool.TryTake(out var list))
            return minCapacity > 0 ? new List<T>(minCapacity) : new List<T>();

        if (list.Capacity < minCapacity)
            list.Capacity = minCapacity;

        return list;
    }

    public static void ReleaseConsumedList<T>(List<T>? list)
    {
        if (list == null || ReferenceEquals(list, EmptyListCache<T>.Instance))
            return;

        lootBatchesInUse?.Remove(list);
        list.Clear();
        if (list.Capacity > RetainedConsumedListCapacity)
            list = new List<T>(RetainedConsumedListCapacity);

        ConsumedListPool<T>.Pool.Add(list);
    }

    public bool TryGetRemote(out int remoteId, out double rx, out double ry)
    {
        lock (_sync)
        {
            if (_primaryRemoteId != 0 && _remotes.TryGetValue(_primaryRemoteId, out var state) && state.HasRemote && state.HasPosition)
            {
                remoteId = state.Id;
                rx = state.X;
                ry = state.Y;
                return true;
            }
            remoteId = 0;
            rx = 0;
            ry = 0;
            return false;
        }
    }

    public bool TryGetRemotePosition(int userId, out double x, out double y, out string? levelId)
    {
        lock (_sync)
        {
            if (userId > 0 && _remotes.TryGetValue(userId, out var state) && state.HasRemote && state.HasPosition)
            {
                x = state.X;
                y = state.Y;
                levelId = state.LevelId;
                return true;
            }

            x = 0;
            y = 0;
            levelId = null;
            return false;
        }
    }

    internal bool TryGetDownedRoom(int userId, long receivedAt, out string? levelId, out int? roomId)
    {
        levelId = null;
        roomId = null;
        if (IsSupersededNetworkSession() || RestartPending) return false;
        if (_role == NetRole.Host)
        {
            lock (_clientsLock)
            {
                if (_useSteamTransport
                    ? !_steamClients.TryGetValue(userId, out var steam) || !steam.HandshakeComplete || steam.Retired
                    : !_clients.TryGetValue(userId, out var tcp) || !tcp.HandshakeComplete || tcp.Refused)
                    return false;
                return ReadDownedRoom(userId, receivedAt, out levelId, out roomId);
            }
        }
        return ReadDownedRoom(userId, receivedAt, out levelId, out roomId);
    }

    private bool ReadDownedRoom(int userId, long receivedAt, out string? levelId, out int? roomId)
    {
        lock (_sync)
        {
            levelId = null;
            roomId = null;
            // A slot and its game-thread body can outlive the peer or a same-ID world restart.
            if (RestartPending || !_hasRemote || !_remotes.TryGetValue(userId, out var state) ||
                !state.MotionDown || receivedAt < state.DownedSinceTicks) return false;
            if ((state.HasLegacyLevel || state.UsesLevelEpoch) && state.AnnouncedLevelId != null &&
                state.AnnouncedLevelId != state.DownedLevelId) return false;
            if (state.HasRoom)
            {
                levelId = state.RoomLevelId;
                roomId = state.RoomId;
            }
            return true;
        }
    }

    public bool TryConsumeRemoteSnapshot(out List<RemoteSnapshot> snapshot)
    {
        if (!ConsumeRemoteSnapshot(out snapshot, forPlacement: false)) return false;
        // The cinematic presenter plays body edges outside the weapon latch.
        // Retire only that peer's older pose, on the game thread after releasing _sync.
        if (ReferenceEquals(this, ModEntry._net))
            foreach (var remote in snapshot)
                if (ModEntry.TryGetClientIndex(id, remote.Id, out var index))
                {
                    ModEntry.InvalidatePresentedDir(index);
                    if (remote.HasAnim) ModEntry.RetireAttackPose(index);
                }
        return true;
    }

    // Cinematics consume edges only. The normal presenter also needs the last name
    // until its current head has actually played it, including after a rebuild.
    internal bool ConsumeRemoteSnapshot(out List<RemoteSnapshot> snapshot, bool forPlacement)
    {
        lock (_sync)
        {
            // The scene presenter places these bodies on the same frame stamp.
            long now = forPlacement ? 0 : ModEntry.FrameTicks ?? MotionNow();
            snapshot = EmptyListCache<RemoteSnapshot>.Instance;
            foreach (var state in _remotes.Values)
            {
                if (!state.HasRemote || !state.HasDisplayPosition)
                    continue;

                if (ReferenceEquals(snapshot, EmptyListCache<RemoteSnapshot>.Instance))
                    snapshot = RentConsumedList<RemoteSnapshot>(_remotes.Count);

                // Ordinary presence can use the actual placed pivot, including any cut
                // during collision recovery. Cinematics need their body in this snapshot.
                var anim = forPlacement ? default : state.TakeFolded(now);
                var hasHeadAnim = state.HasHeadAnim || (forPlacement && state.HeadAnim.Length != 0);
                var hasRoom = state.HasRoom;
                var headAnim = hasHeadAnim ? state.HeadAnim : null;
                var roomLevelId = hasRoom ? state.RoomLevelId : null;
                var roomId = hasRoom ? state.RoomId : null;

                snapshot.Add(new RemoteSnapshot(
                    state.Id,
                    state.X,
                    state.Y,
                    forPlacement ? state.Dir : state.History.PreviewDir(now, state.Dir),
                    state.LevelId,
                    roomLevelId,
                    roomId,
                    hasRoom,
                    anim.Name,
                    anim.Queue,
                    anim.G,
                    anim.Name != null,
                    state.Username,
                    headAnim,
                    hasHeadAnim));
            }

            return snapshot.Count > 0;
        }
    }

    internal void NoteQueuedAttack(int id)
    {
        lock (_sync)
            if (_remotes.TryGetValue(id, out var state))
            {
                state.SyncAnimationScope();
                state.BindAttack(MotionNow());
            }
    }

    // Called before the native weapon reads king.dir. A blocked press can receive
    // a newer turn while it waits. A successful prepare starts the fixed window.
    internal int? GetAttackFacing(int id, bool active)
    {
        lock (_sync)
        {
            if (!_remotes.TryGetValue(id, out var state)) return null;
            state.SyncAnimationScope();
            if (active) state.RefreshAttackTurn();
            // A chained prepare after a block may have no override left. Only
            // an actual press takes this path, never a pulse on a raised shield.
            else if (state.HasDisplayPosition) state.BindAttack(MotionNow());
            return state.AttackDir;
        }
    }

    internal (string? Name, int? Queue, bool? G, long Time) TakePresentedBody(
        in RemoteSnapshot remote, long now, bool interpolate, bool queued, bool active, out int dir)
    {
        dir = remote.Dir;
        lock (_sync)
        {
            if (!_remotes.TryGetValue(remote.Id, out var state) || !state.HasDisplayPosition)
                return default;
            var edge = state.TakeFolded(now, queued || state.AttackInInbox);
            if (active) state.RefreshAttackTurn();
            if (state.AttackDir is int attack &&
                (queued || active || !state.History.CursorReached(now, state.AttackSample)))
                dir = attack;
            else
            {
                state.AttackDir = null;
                if (interpolate) dir = state.History.PreviewDir(now, remote.Dir);
            }
            return (edge.Name, edge.Queue, edge.G, edge.Time);
        }
    }

    internal void AckAnimation(int id) => RetireAnimationOffer(id, heldByWeapon: false);

    // A live slot can already show the loop, or B09 can own it until the swing ends.
    // Re-offering a latched loop would continually renew the weapon manager's deadline.
    internal void RetireAnimationOffer(int id, bool heldByWeapon)
    {
        lock (_sync)
            if (_remotes.TryGetValue(id, out var state))
                state.FinishLoop(heldByWeapon);
    }

    // TCP sends a loop once. A sprite that lost its pose with a scene, a new shell or a new
    // outfit gets the partner's current loop back from here. A matching sprite does not restart it.
    internal void ReofferBody(int id, bool newSprite)
    {
        lock (_sync)
            if (_remotes.TryGetValue(id, out var state))
                state.ReofferLoop(newSprite);
    }

    // True when a newer INV for the same slot arrived after this attack.
    internal bool IsWeaponOutdated(in RemoteAttack attack)
    {
        lock (_sync)
            return _remotes.TryGetValue(attack.Id, out var state) &&
                state.InventoryRevision(attack.Slot) != attack.InventoryRevision;
    }

    internal void AckHeadAnimation(int id, string name)
    {
        lock (_sync)
            if (_remotes.TryGetValue(id, out var state) && ReferenceEquals(state.HeadAnim, name))
                state.HasHeadAnim = false;
    }

    public bool TryConsumeRemoteWeaponSnapshots(out List<RemoteWeaponSnapshot> snapshot)
    {
        lock (_sync)
        {
            snapshot = EmptyListCache<RemoteWeaponSnapshot>.Instance;
            foreach (var state in _remotes.Values)
            {
                if (!state.HasRemote || !state.HasPosition || !state.HasWeaponUpdate)
                    continue;

                if (ReferenceEquals(snapshot, EmptyListCache<RemoteWeaponSnapshot>.Instance))
                    snapshot = RentConsumedList<RemoteWeaponSnapshot>(_remotes.Count);

                int? ammo = state.WeaponAmmo != int.MinValue ? state.WeaponAmmo : (int?)null;
                snapshot.Add(new RemoteWeaponSnapshot(state.Id, state.WeaponKind, state.WeaponSlot, state.WeaponPermanentId, ammo));
                state.HasWeaponUpdate = false;
            }

            return snapshot.Count > 0;
        }
    }

    public bool TryConsumeRemoteAttacks(out List<RemoteAttack> attacks)
    {
        lock (_sync)
        {
            // The swap drains every actor, including any press evicted at the bound.
            if (!TryConsumePending(_pendingAttacks, out attacks)) return false;
            foreach (var state in _remotes.Values) state.AttackInInbox = false;
            return true;
        }
    }

    public void ClearMobSyncQueues()
    {
        lock (_sync)
        {
            TrackedMobAliasCache.Reset(); // A wire epoch can change without rebuilding the local level.
            _pendingMobStates.Clear();
            _pendingMobMoves.Clear();
            _pendingMobHits.Clear();
            _pendingMobDies.Clear();
            _pendingMobAttacks.Clear();
            _pendingMobDraws.Clear();
            _pendingMobRegistry.Clear();
        }
    }

    /// <summary>
    /// After Continue/LoadSave the session stays alive, but cached peer level/room markers still
    /// describe the previous world. Clear them so ghost visibility uses fresh LEVEL/ROOM packets
    /// instead of disposing the new GhostKing as "wrong room/level".
    /// </summary>
    public void ClearRemoteRoomMarkers()
    {
        lock (_sync)
        {
            CutPositionWorld();
            foreach (var state in _remotes.Values)
            {
                // The cached coordinates belong to the world being left. Keeping HasPosition=true
                // let the ghost bootstrap immediately recreate a remote player at an old-world
                // coordinate before the first fresh position packet arrived (especially visible
                // after restart/Continue as a teammate inside a wall). Hide the remote until a new
                // packet re-establishes both position and level identity. Part 08 also uses
                // this explicit field write to clear the peer's pending weapon slots.
                state.HasPosition = false;
                state.ClearAnimations();
                state.RoomLevelId = null;
                state.RoomId = null;
                state.HasRoom = false;
            }
        }
    }

    public bool TryConsumeMobStates(out List<MobStateSnapshot> snapshot)
        => TryConsumePending(_pendingMobStates, out snapshot);

    public bool TryConsumeMobMoves(out List<MobMoveSnapshot> moves)
    {
        lock (_sync)
        {
            if (_restartBarrierPending)
            {
                moves = EmptyListCache<MobMoveSnapshot>.Instance;
                return false;
            }
            if (!_pendingMobMoves.TryConsume(out moves)) return false;
            NameMobMovesLocked(moves);
            return true;
        }
    }

    public bool TryConsumeMobHits(out List<MobHit> hits)
        => TryConsumePending(_pendingMobHits, out hits);

    public bool TryConsumeMobDies(out List<MobDie> dies)
        => TryConsumePending(_pendingMobDies, out dies);

    public bool TryConsumeMobAttacks(out List<MobAttack> attacks)
        => TryConsumePending(_pendingMobAttacks, out attacks);

    public bool TryConsumeMobDraws(out List<MobDraw> draws)
        => TryConsumePending(_pendingMobDraws, out draws);

    public bool TryConsumeMobRegistry(out List<MobRegistryEntry> entries)
        => TryConsumePending(_pendingMobRegistry, out entries);

    private static bool TryConsumePendingListLocked<T>(ref List<T> pending, out List<T> snapshot)
    {
        if (pending.Count == 0)
        {
            snapshot = EmptyListCache<T>.Instance;
            return false;
        }

        snapshot = pending;
        pending = RentConsumedList<T>(snapshot.Count);
        return true;
    }

    private bool TryConsumePending<T>(PendingQueue<T> pending, out List<T> snapshot)
    {
        lock (_sync)
        {
            if (!pending.TryConsume(out snapshot)) return false;
            if (LootEffectsPending != null) (lootBatchesInUse ??= new()).Add(snapshot);
            return true;
        }
    }

    public bool TryConsumeExitReadyStates(out List<ExitReadyState> states)
        => TryConsumePending(_pendingExitReadyStates, out states);

    public bool TryConsumeExitTransitionCommits(out List<ExitTransitionCommit> commits)
        => TryConsumePending(_pendingExitTransitionCommits, out commits);

    public bool TryConsumeBossCineLevelIds(out List<string> levelIds)
        => TryConsumePending(_pendingBossCineLevelIds, out levelIds);

    // Same lifetime as deferred entry weapons, including restarts on the same map.
    internal long BossPlacementWorld => Volatile.Read(ref _downedWorld);

    public bool TryConsumeBossHeroTeleportEvents(out List<BossHeroTeleportEvent> events)
        => TryConsumePending(_pendingBossHeroTeleports, out events);

    public bool TryConsumePlayerDownStates(out List<PlayerDownState> states)
        => TryConsumePending(_pendingPlayerDownStates, out states);

    public bool TryConsumePlayerReviveRequests(out List<PlayerReviveRequest> requests)
        => TryConsumePending(_pendingPlayerReviveRequests, out requests);

    public bool TryConsumeInterDoorEvents(out List<InterDoorEvent> events)
        => TryConsumePending(_pendingInterDoorEvents, out events);

    public bool TryConsumeInterElevatorEvents(out List<InterElevatorEvent> events)
        => TryConsumePending(_pendingInterElevatorEvents, out events);

    public bool TryConsumeInterElevatorStateEvents(out List<InterElevatorStateEvent> events)
        => TryConsumePending(_pendingInterElevatorStateEvents, out events);

    public bool TryConsumeInterPressurePlateEvents(out List<InterPressurePlateEvent> events)
        => TryConsumePending(_pendingInterPressurePlateEvents, out events);

    public bool TryConsumeInterTreasureChestEvents(out List<InterTreasureChestEvent> events)
        => TryConsumePending(_pendingInterTreasureChestEvents, out events);

    public bool TryConsumeInterVineLadderEvents(out List<InterVineLadderEvent> events)
        => TryConsumePending(_pendingInterVineLadderEvents, out events);

    public bool TryConsumeInterTeleportEvents(out List<InterTeleportEvent> events)
        => TryConsumePending(_pendingInterTeleportEvents, out events);

    public bool TryConsumeInterBreakableGroundEvents(out List<InterBreakableGroundEvent> events)
        => TryConsumePending(_pendingInterBreakableGroundEvents, out events);

    public bool TryConsumeBossRuneUpdateCells(out List<InterBossRuneUpdateCellsEvent> events)
        => TryConsumePending(_pendingBossRuneUpdateCells, out events);

    public bool TryConsumeInterPortalEvents(out List<InterPortalEvent> events)
        => TryConsumePending(_pendingInterPortalEvents, out events);

    public bool TryGetRemoteHpSnapshots(out List<RemoteHpSnapshot> snapshot)
    {
        var outside = PairPartnerOutside; // a partner in the lobby is still connected, but this world shows no plate of him
        lock (_sync)
        {
            if (outside || _remotes.Count == 0)
            {
                snapshot = EmptyListCache<RemoteHpSnapshot>.Instance;
                return false;
            }

            snapshot = RentConsumedList<RemoteHpSnapshot>(_remotes.Count);
            foreach (var state in _remotes.Values)
            {
                if (!state.HasRemote)
                    continue;

                snapshot.Add(new RemoteHpSnapshot(state.Id, state.Life, state.MaxLife, state.Lif, state.BonusLife, state.Recover, state.Username));
            }

            return snapshot.Count > 0;
        }
    }

    public bool TryGetRemoteUserSnapshots(out List<RemoteUserSnapshot> snapshot)
    {
        lock (_sync)
        {
            if (_remotes.Count == 0)
            {
                snapshot = EmptyListCache<RemoteUserSnapshot>.Instance;
                return false;
            }

            snapshot = RentConsumedList<RemoteUserSnapshot>(_remotes.Count);
            foreach (var state in _remotes.Values)
            {
                if (!state.HasRemote)
                    continue;

                snapshot.Add(new RemoteUserSnapshot(state.Id, state.Username));
            }

            return snapshot.Count > 0;
        }
    }

    public bool TryGetRemoteReady(int userId, out bool ready)
    {
        if (_role == NetRole.Host)
            return TryGetRemoteDifficultyReady(userId, out ready);
        lock (_sync)
        {
            if (userId > 0 && _remotes.TryGetValue(userId, out var state) && state.HasRemote)
            {
                ready = state.Ready;
                return true;
            }

            ready = false;
            return false;
        }
    }

    public bool TryGetRemoteLevelId(out string? levelId) =>
        TryGetPrimaryRemotePresence(out _, out levelId) && !string.IsNullOrEmpty(levelId);

    // Read identity and announced level from the same peer, even before its first POS.
    internal bool TryGetPrimaryRemotePresence(out int remoteId, out string? levelId)
    {
        lock (_sync)
        {
            if (_primaryRemoteId != 0 && _remotes.TryGetValue(_primaryRemoteId, out var state))
            {
                remoteId = state.HasRemote ? state.Id : 0;
                levelId = state.AnnouncedLevelId;
                return state.HasRemote;
            }
            remoteId = 0;
            levelId = null;
            return false;
        }
    }

    public bool TryGetRemoteHP(out int life, out int maxLife, out int lif, out int bonusLife, out int recover)
    {
        lock (_sync)
        {
            if (_primaryRemoteId != 0 && _remotes.TryGetValue(_primaryRemoteId, out var state))
            {
                life = state.Life;
                maxLife = state.MaxLife;
                lif = state.Lif;
                bonusLife = state.BonusLife;
                recover = state.Recover;
                return state.HasRemote;
            }
            life = 0;
            maxLife = 0;
            lif = 0;
            bonusLife = 0;
            recover = 0;
            return false;
        }
    }

    public bool TryGetRemoteAnim(out string? anim, out int? queueAnim, out bool? g)
    {
        lock (_sync)
        {
            if (_primaryRemoteId != 0 && _remotes.TryGetValue(_primaryRemoteId, out var state) && state.HasRemote)
            {
                var edge = state.TakeFolded(MotionNow());
                if (edge.Name != null)
                {
                    // This direct getter has no separate presentation step.
                    state.FinishLoop();
                    (anim, queueAnim, g) = (edge.Name, edge.Queue, edge.G);
                    return true;
                }
            }
            anim = null;
            queueAnim = null;
            g = null;
            return false;
        }
    }

    public bool TryGetRemoteUsername(int userId, out string? username)
    {
        lock (_sync)
        {
            if (userId > 0 && _remotes.TryGetValue(userId, out var state) && state.HasRemote)
            {
                username = state.Username;
                return !string.IsNullOrWhiteSpace(username);
            }

            username = null;
            return false;
        }
    }

    public bool TryGetRemoteSkin(int userId, out string? skin)
    {
        lock (_sync)
        {
            if (userId > 0 && _remotes.TryGetValue(userId, out var state) && state.HasRemote)
            {
                skin = state.Skin;
                return !string.IsNullOrWhiteSpace(skin);
            }

            skin = null;
            return false;
        }
    }

    public void CopyRemoteUserIdsTo(HashSet<int> target, bool includePrimary = true)
    {
        if (target == null)
            return;

        lock (_sync)
        {
            foreach (var state in _remotes.Values)
            {
                if (!state.HasRemote)
                    continue;
                if (!includePrimary && state.Id == _primaryRemoteId)
                    continue;
                if (state.Id > 0)
                    target.Add(state.Id);
            }
        }
    }

    public void CopyConnectedClientIdsTo(HashSet<int> target)
    {
        if (target == null)
            return;

        lock (_clientsLock)
        {
            foreach (var pair in _clients)
            {
                if (pair.Key > 0 && pair.Value.HandshakeComplete)
                    target.Add(pair.Key);
            }
            foreach (var pair in _steamClients)
            {
                if (pair.Key > 0 && pair.Value.HandshakeComplete)
                    target.Add(pair.Key);
            }
        }
    }

    private bool IsHostClientHandshakeComplete(int userId)
    {
        if (userId <= 0)
            return false;

        lock (_clientsLock)
        {
            return (_clients.TryGetValue(userId, out var tcpClient) && tcpClient.HandshakeComplete) ||
                (_steamClients.TryGetValue(userId, out var steamClient) && steamClient.HandshakeComplete);
        }
    }
}
