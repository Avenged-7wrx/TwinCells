using System.Diagnostics;
using System.Globalization;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.inter.zdoor;
using dc.h2d;
using dc.pr;
using dc.ui;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using ModCore.Utilities;
using Serilog;
using DoorHold = TwinCells.Modes.SharedLoot.DoorHold;

namespace DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;

public class LevelExitSync :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnHeroUpdate
{
    private sealed class DoorVisual
    {
        public Entity? Door;
        public string DoorKey = string.Empty;
        public Graphics? Circle;
        public dc.ui.Text? Counter;
        public bool? LastActive;
        public int LastTextWidth = -1;
        public int LastReadyCount = -1;
        public int LastExpectedCount = -1;
        public DoorHold LastHold;
    }

    private sealed class PlayerExitState
    {
        public int UserId;
        public string DoorKey = string.Empty;
        public int DoorCx;
        public int DoorCy;
        public bool Pressed;
        public bool InsideCircle;
        public bool IsOutOfGame;
        public bool IsOnScreen;
        public long LastTick;
        /// <summary>Level this readiness was reported for; empty means unknown/legacy.</summary>
        public string LevelId = string.Empty;
        public int? Branch;
        public bool InParentRoom;
    }

    private const double ExitCircleRadiusPx = 84.0;
    private const double ExitCounterYOffsetPx = 100.0;
    private const double ExitStateResendSeconds = 0.20;
    private const double CounterScale = 1.10;
    private const int CounterColor = 0xFFFFFF;
    private const int MarkerColor = 0x68AD3D;
    private const int CircleColor = 0x59D5FF;
    private const double CircleAlphaIdle = 0.10;
    private const double CircleAlphaActive = 0.22;
    private const int PointerFxSuppressionKey = 188743680;

    private readonly ILogger _log;

    private readonly Dictionary<(int Cx, int Cy), DoorVisual> _doorVisuals = new();
    private readonly Dictionary<int, PlayerExitState> _playerStates = new();
    private readonly HashSet<int> _activePlayerIds = new();
    private readonly HashSet<int> _activePlayerScratchIds = new();
    private readonly Dictionary<string, int> _readyPlayerCounts = new(StringComparer.Ordinal);
    private readonly List<int> _stalePlayerIds = new();
    private readonly List<(int Cx, int Cy)> _staleDoorVisualKeys = new();
    private readonly Dictionary<string, Entity> _exitTargetsByDoorKey = new(StringComparer.Ordinal);
    private Pointer? _exitPointer;
    private string _exitPointerDoorKey = string.Empty;

    private Level? _lastLevel;
    private string _localDoorKey = string.Empty;
    private int _localDoorCx;
    private int _localDoorCy;
    private bool _localPressed;
    private bool _localInsideCircle;
    private bool _localDoorOutOfGame;
    private bool _localDoorOnScreen;
    private bool _hasLastSentState;
    private int _lastSentDoorCx;
    private int _lastSentDoorCy;
    private byte _lastSentStateFlags;
    private long _lastLocalStateSendTick;
    private bool _suppressDoorActivateHook;
    private string _transitionDoorKey = string.Empty;
    private bool _timerPausedByExit;
    private string _downedExitFollowDoorKey = string.Empty;
    private int? _downedExitFollowBranch;
    private BossRushDoor? _downedBossDoor;
    private NetNode? _downedBossHost;
    private int _downedBossSequence;
    private bool _rescueAuthorized;
    private long _downedExitFollowStartedTicks;
    private const double DownedExitFollowDelaySeconds = 15.0;

    // Protocol 17 Boss Rush launch barrier (non-blocking, polled per frame by the door coordinator).
    private string _bossRushGateDoorKey = string.Empty;
    private long _bossRushGateStartTicks;
    private const double BossRushLaunchGateTimeoutSeconds = 15.0;

    // The custom door opens a window for the bosses. Each player can also close it without a choice.
    private BossRushDoor? _bossSelectorDoor;

    /// <summary>
    /// Diagnostics for a rendezvous that never completes. The exit is a mutual "everyone at the
    /// same door" gate with no timeout by design (leaving alone would strand the other player), so
    /// when it does not resolve the game simply appears frozen at the doorway with the run timer
    /// paused. The overwhelmingly common cause is a WORLD DESYNC: the peers generated different
    /// layouts, so their exits sit at different grid coordinates and the door keys can never match.
    /// Naming that out loud is the difference between an unexplained hang and an actionable report.
    /// </summary>
    private string _exitStallDoorKey = string.Empty;
    private long _exitStallStartedTicks;
    private long _nextExitStallLogTicks;
    private const double ExitStallReportAfterSeconds = 12.0;
    private const double ExitStallReportIntervalSeconds = 10.0;

    /// <summary>
    /// Start of the current ready retry interval. Only the host can commit the transition.
    /// </summary>
    private long _clientAwaitingCommitSinceTicks;
    private const double ClientReadyRetrySeconds = 6.0;

    /// <summary>Exit/portal/boss-door entities only — avoids scanning <c>level.entities</c> every hero frame.</summary>
    private readonly List<Entity?> _exitTargetCandidates = new();

    private Level? _exitCandidatesLevel;
    private int _exitTargetCandidatesVersion;
    private Level? _nearestExitCacheLevel;
    private bool _nearestExitCacheHasValue;
    private double _nearestExitCacheHeroX = double.NaN;
    private double _nearestExitCacheHeroY = double.NaN;
    private bool _nearestExitCacheInsideCircle;
    private int _nearestExitCacheCandidatesVersion = -1;
    private Entity? _nearestExitCacheTarget;
    private bool _readyStateCacheDirty = true;
    private bool _watchedDoorCacheDirty = true;
    private bool _doorVisualRefreshDirty = true;
    private DoorHold _doorHold;
    private bool _exitPointerDirty = true;
    private int _cachedExpectedPlayerCount = 1;
    private string _cachedWatchedDoorKey = string.Empty;
    private int _cachedDownedSignature;
    private bool _hasCachedDownedSignature;

    private const double NearestExitCacheReuseDistancePx = 18.0;
    private const double NearestExitCacheReuseDistanceSq = NearestExitCacheReuseDistancePx * NearestExitCacheReuseDistancePx;

    public LevelExitSync(ModEntry entry)
    {
        _log = entry.Logger;
        EventSystem.AddReceiver(this);
    }

    void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
    {
        entry.Logger.Information("\x1b[32m[[ModEntry.LevelExitSync] Initializing LevelExitSync...]\x1b[0m ");
        Hook_Exit.postUpdate += Hook_Exit_postUpdate;
        Hook_Exit.onActivate += Hook_Exit_onActivate;
        Hook_Portal.onActivate += Hook_Portal_onActivate;
        Hook_ZDoor.onActivate += Hook_ZDoor_onActivate;
        Hook_EntranceTeleporter.onActivate += Hook_EntranceTeleporter_onActivate;
        Hook_BossRushDoor.onActivate += Hook_BossRushDoor_onActivate;
        Hook_TrainingDoor.onActivate += Hook_TrainingDoor_onActivate;
        Hook_ScoringDoor.onActivate += Hook_ScoringDoor_onActivate;
        Hook_Level.registerEntity += Hook_Level_registerEntity;
        Hook_Level.unregisterEntity += Hook_Level_unregisterEntity;
        Hook_Level.onDispose += Hook_Level_onDispose;
    }

    private void Hook_Exit_postUpdate(Hook_Exit.orig_postUpdate orig, Exit self)
    {
        orig(self);
        if (HasExitDestination(self)) EnsureDoorVisual(self);
    }

    private void Hook_Exit_onActivate(Hook_Exit.orig_onActivate orig, Exit self, Hero by, bool inf)
    {
        // A BgDoor can represent the entrance we arrived through. Solo rejects it
        // in Exit.canBeActivated before onActivate looks up the destination's DLC.
        if (HasExitDestination(self)) ActivateExit(orig, self, by, inf);
    }

    private void ActivateExit(Hook_Exit.orig_onActivate orig, Exit self, Hero by, bool inf) =>
        HandleExitTargetActivate(self, by, () => orig(self, by, inf), null);

    private void Hook_Portal_onActivate(Hook_Portal.orig_onActivate orig, Portal self, Hero by, bool lp)
    {
        HandleExitTargetActivate(
            self,
            by,
            () => orig(self, by, lp),
            target => SafeRead(() => target.visible, false));
    }

    // #24843 and #24591 use the same door to return via LoadSave. Only block entry.
    private static bool RefuseSoloDoor()
    {
        if (!TwinCells.Pairs.PairMode.Enabled && LobbySession.NetRef is not { IsAlive: true, HasRemote: true }) return false;
        MultiplayerUI.PushSystemMessage(LobbySession.PairText(
            "Training and the Daily Challenge are solo only.",
            "Тренировка и ежедневное испытание доступны только в одиночной игре.",
            "El entrenamiento y el desafío diario solo están disponibles en solitario."));
        return true;
    }

    private void Hook_TrainingDoor_onActivate(Hook_TrainingDoor.orig_onActivate orig, TrainingDoor self, Hero by, bool pressed)
    {
        if (self._level?.game?.isTraining() == true || !RefuseSoloDoor()) orig(self, by, pressed);
    }

    private void Hook_ScoringDoor_onActivate(Hook_ScoringDoor.orig_onActivate orig, ScoringDoor self, Hero by, bool pressed)
    {
        if (self._level?.game?.isScoring() == true || !RefuseSoloDoor()) orig(self, by, pressed);
    }

    private void Hook_BossRushDoor_onActivate(Hook_BossRushDoor.orig_onActivate orig, BossRushDoor self, Hero by, bool cine)
    {
        if (RefusePairBossRush(self, by))
            return;
        // Another press cannot turn a committed exit back into a reservation.
        if (!_suppressDoorActivateHook && LobbySession.ReservedBossRushDoor == null &&
            RunLaunchCoordinator.GetDisplacingHostSequence() > 0) return;
        // The host's commit for this door is spent. Until he takes his launch back, the guest may still choose and follow.
        if (LobbySession.UnusedBossRushWorld != IntPtr.Zero && ReferenceEquals(by, ModEntry.me) &&
            by._level?.game is { curCine: null } game && game.HashlinkPointer == LobbySession.UnusedBossRushWorld &&
            self.bossRushType?.ToString() == "custom" && LobbySession.HasPendingRemoteBossRushLaunch())
        {
            LobbySession.UnusedBossRushWorld = IntPtr.Zero;
            TriggerExitTransition(self, by, () => orig(self, by, cine));
            return;
        }
        TryPrecommitBossRushEntranceSeed(self, by);
        HandleExitTargetActivate(
            self,
            by,
            () => orig(self, by, cine),
            target => !SafeRead(() => target.locked, true));
    }

    private void Hook_ZDoor_onActivate(Hook_ZDoor.orig_onActivate orig, ZDoor self, Hero by, bool pressed)
    {
        if (!ModEntry.HasAnyPlayerDownedForCombat() || !IsCoordinatedZDoor(self) || self.lockZDoor)
        {
            orig(self, by, pressed);
            return;
        }
        HandleExitTargetActivate(self, by, () => orig(self, by, pressed), null);
    }

    private void Hook_EntranceTeleporter_onActivate(Hook_EntranceTeleporter.orig_onActivate orig, EntranceTeleporter self, Hero by, bool pressed)
    {
        if (!ModEntry.HasAnyPlayerDownedForCombat() || EntranceLink(self) == null)
        {
            orig(self, by, pressed);
            return;
        }
        HandleExitTargetActivate(self, by, () => orig(self, by, pressed), null);
    }

    private static bool IsCoordinatedZDoor(ZDoor door)
    {
        try
        {
            if (door.destMap is not { } destination || door._level?.map is not { } source ||
                source.HashlinkPointer == destination.HashlinkPointer || door.linkId < 0) return false;
            if (door is TeleportZDoor or PurpleTeleportZDoor) return true;
            var id = Interaction.BranchMapIdentity.IdOf(source);
            var next = Interaction.BranchMapIdentity.IdOf(destination);
            return !string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(next) &&
                (id != next || id == "Castle" && source.getRoomAt(door.cx, door.cy)?.rTemplate?.ToString() == "CastleZDoorRoom");
        }
        catch { return false; }
    }

    // The pinned entrance cinematic receives zLinks[0].map and .id only in its
    // two-marker arm. The other arm moves the hero to coordinates on the current map.
    private static Hashlink.Virtuals.virtual_contentClue_doorId_id_map_? EntranceLink(EntranceTeleporter door)
    {
        try
        {
            var room = door.getTargetRoom();
            if (room?.zLinks is not { length: > 0 } links ||
                links.getDyn(0) is not Hashlink.Virtuals.virtual_contentClue_doorId_id_map_ link ||
                link.id < 0 || link.map is not { } destination || door._level?.map is not { } source ||
                destination.HashlinkPointer == source.HashlinkPointer || room.getZParent() is not { } parent) return null;
            bool pop = false;
            var kind = _zDoorMarker ??= "ZDoor".AsHaxeString();
            return room.getMarker(kind, null, ref pop) != null && parent.getMarker(kind, null, ref pop) != null ? link : null;
        }
        catch { return null; }
    }

    private static dc.String? _zDoorMarker;

    private static bool LeadsIntoDownedMap(Entity target, Level current)
    {
        var destination = target switch
        {
            ZDoor door => door.destMap,
            EntranceTeleporter entrance => EntranceLink(entrance)?.map,
            _ => null
        };
        return destination != null && destination.HashlinkPointer == current.map.HashlinkPointer;
    }

    // A pair save holds one run and Boss Rush is another one, so the door could only end the run for both.
    private bool RefusePairBossRush(BossRushDoor door, Hero by)
    {
        if (!TwinCells.Pairs.PairMode.Enabled || _suppressDoorActivateHook || by == null ||
            !ReferenceEquals(by, ModEntry.me) || SafeRead(() => door.locked, true))
            return false;
        MultiplayerUI.PushSystemMessage(LobbySession.PairText(
            "Boss Rush does not work with Pair progress. Choose Manual slots in the lobby to play it.",
            "Boss Rush не работает в режиме \"Прогресс пары\". Для него выберите в лобби \"Ручные слоты\"."));
        return true;
    }

    private void TryPrecommitBossRushEntranceSeed(BossRushDoor door, Hero by)
    {
        if (_suppressDoorActivateHook || door == null || by == null)
            return;

        var localHero = ModEntry.me;
        var net = LobbySession.NetRef;
        if (localHero == null || !ReferenceEquals(by, localHero) ||
            net == null || !net.IsAlive || !net.IsHost)
        {
            return;
        }

        if (SafeRead(() => door.locked, true) || !IsEntityInsideExitCircle(localHero, door))
            return;

        // Only stage a new run when entering Boss Rush from the normal world. BossRushDoor is also
        // used inside the mode for arena progression; those transitions must continue using the
        // already-running Boss Rush state instead of generating a new run seed.
        var alreadyInBossRush = SafeRead(() => localHero._level?.game?.isBossRush() ?? false, false);
        if (alreadyInBossRush)
            return;

        var sequence = ArmBossRushEntrance(door);
        if (sequence > 0) LobbySession.ReservedBossRushDoor = (sequence, door.cx, door.cy);
    }

    private int ArmBossRushEntrance(BossRushDoor door)
    {
        var bossRushType = SafeRead(() => door.bossRushType?.ToString() ?? string.Empty, string.Empty);
        if (LobbySession.PrecommitHostBossRushRunSeed(
                bossRushType,
                door.cx,
                door.cy,
                out var seed,
                out var sequence))
        {
            _log.Information(
                "[ExitSync][BossRushSeed] Host armed Boss Rush door seq={Sequence} seed={Seed} type={BossRushType} door={DoorCx}:{DoorCy}",
                sequence,
                seed,
                string.IsNullOrWhiteSpace(bossRushType) ? "unknown" : bossRushType,
                door.cx,
                door.cy);
            return sequence;
        }
        return 0;
    }

    private void Hook_Level_registerEntity(Hook_Level.orig_registerEntity orig, Level self, Entity clid)
    {
        orig(self, clid);
        TryTrackExitTargetCandidate(self, clid);
    }

    private void Hook_Level_unregisterEntity(Hook_Level.orig_unregisterEntity orig, Level self, Entity clid)
    {
        TryUntrackExitTargetCandidate(self, clid);
        orig(self, clid);
    }

    private void Hook_Level_onDispose(Hook_Level.orig_onDispose orig, Level self)
    {
        var localLevel = ModEntry.me?._level;
        if (localLevel != null && ReferenceEquals(localLevel, self))
            ModEntry.PrepareRemoteKingsForLevelTransition("level-onDispose-current");

        if (ReferenceEquals(_exitCandidatesLevel, self))
        {
            _exitCandidatesLevel = null;
            _exitTargetCandidates.Clear();
            _exitTargetsByDoorKey.Clear();
            InvalidateNearestExitCache();
            _exitPointerDirty = true;
        }

        orig(self);
    }

    private void HandleExitTargetActivate<T>(T target, Hero by, Action origActivate, Func<T, bool>? canCoordinate)
        where T : Entity
    {
        if (_suppressDoorActivateHook)
        {
            origActivate();
            return;
        }

        if (target == null)
        {
            origActivate();
            return;
        }

        if (canCoordinate != null && !canCoordinate(target))
        {
            origActivate();
            return;
        }

        var localHero = ModEntry.me;
        if (by == null || localHero == null || !ReferenceEquals(by, localHero))
        {
            origActivate();
            return;
        }

        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive || net.id <= 0)
        {
            origActivate();
            return;
        }

        if (!IsEntityInsideExitCircle(localHero, target))
        {
            origActivate();
            return;
        }

        // Prevent boss arena doors from opening for clients during active boss fights.
        // Block the activation outright: falling through to origActivate() here let the
        // client transition natively and ALONE while the host kept coordinating at the door.
        if (net != null && !net.IsHost && IsInBossFight())
        {
            MultiplayerUI.PushSystemMessage(
                FormatLocalized("The exit stays sealed until the boss falls."),
                4.0,
                1.0);
            return;
        }

        // A stationary guest may still have the negative result from the boss fight.
        InvalidateNearestExitCache();
        var targetDoorKey = BuildDoorKey(target.cx, target.cy);
        _localDoorKey = targetDoorKey;
        _localDoorCx = target.cx;
        _localDoorCy = target.cy;
        _localDoorOutOfGame = SafeRead(() => target.isOutOfGame, false);
        _localDoorOnScreen = SafeRead(() => target.isOnScreen, false);
        _localInsideCircle = true;
        var wasReadyHere = _localPressed &&
                           string.Equals(_localDoorKey, targetDoorKey, StringComparison.Ordinal) &&
                           _localInsideCircle;
        _localPressed = true;

        UpdateLocalPlayerState(net!, forceSend: true);
        if (!wasReadyHere)
            PushReachedExitMessage(net!.id, target, net!);

        if (AreAllPlayersReadyForDoor(_localDoorKey, net!) &&
            TryBeginCoordinatedTransition(net!, target, localHero))
        {
            ApplyLocalTimerPause(false);
            TriggerExitTransition(target, localHero, origActivate);
            return;
        }

        // Either a teammate is not here yet, or (on a client) the host has not committed the
        // transition. Deliberately do NOT call origActivate: letting the native activation run
        // would take this player through alone. The hero-update coordinator retries every frame
        // and performs the transition as soon as the commit lands.
        ApplyLocalTimerPause(true);
    }

    void IOnHeroUpdate.OnHeroUpdate(double dt)
    {
        var hero = ModEntry.me;
        var net = LobbySession.NetRef;
        if (hero == null || net == null || !net.IsAlive || net.id <= 0)
        {
            if (_lastLevel != null || _doorVisuals.Count > 0 || _playerStates.Count > 0 || _exitPointer != null)
                ResetLevelState(null);
            ApplyLocalTimerPause(false);
            return;
        }

        var currentLevel = hero._level;
        if (!ReferenceEquals(_lastLevel, currentLevel))
            ResetLevelState(currentLevel);

        if (ConsumeIncomingExitReadyStates(net))
            MarkExitUiStateDirty();

        if (RefreshActivePlayers(net))
            MarkExitUiStateDirty();

        if (PrunePlayerStates(net.id))
            MarkExitUiStateDirty();

        PruneDoorVisuals(currentLevel);
        WatchBossSelector(net, currentLevel);

        if (RefreshDownedSignature(net.id))
            MarkExitUiStateDirty();

        var nearestTarget = FindNearestExitTarget(hero, currentLevel, out var insideCircle);
        if (ApplyNearestExitSelection(nearestTarget, insideCircle))
            MarkExitUiStateDirty();
        if (nearestTarget != null)
            EnsureDoorVisual(nearestTarget);

        if (LobbySession.ReservedBossRushDoor is { } reserved &&
            (!insideCircle || nearestTarget is not BossRushDoor || _localDoorCx != reserved.Cx || _localDoorCy != reserved.Cy))
        {
            LobbySession.ReleaseUnusedBossRushDoor();
            ClearBossRushGate();
            _localPressed = false;
            MarkExitUiStateDirty();
        }
        else if (LobbySession.ReservedBossRushDoor is { } held && held.Sequence == LobbySession._precommittedHostSeedSequence)
            LobbySession._precommittedHostSeedExpiresAtTicks = Environment.TickCount64 + LobbySession.PrecommittedHostSeedTtlMs;
        if (_localPressed && (!_localInsideCircle || string.IsNullOrEmpty(_localDoorKey)))
        {
            _localPressed = false;
            _transitionDoorKey = string.Empty;
            MarkExitUiStateDirty();
        }

        UpdateLocalPlayerState(net, forceSend: false);
        ApplyLocalTimerPause(_localPressed && _localInsideCircle);
        RefreshDoorVisuals(net);
        TryDelayedDownedExitFollow(hero, currentLevel, net);

        // A host-issued commit always wins over the local rendezvous evaluation.
        ConsumeExitTransitionCommits(net, hero, currentLevel);

        if (_localPressed &&
            _localInsideCircle &&
            nearestTarget != null &&
            !string.IsNullOrEmpty(_localDoorKey) &&
            !string.Equals(_transitionDoorKey, _localDoorKey, StringComparison.Ordinal) &&
            AreAllPlayersReadyForDoor(_localDoorKey, net))
        {
            if (TryBeginCoordinatedTransition(net, nearestTarget, hero))
                TriggerExitTransition(nearestTarget, hero, null);
        }
        else
        {
            // A downed host owns the partner's door without pressing it locally.
            if (_downedExitFollowDoorKey.Length == 0)
                TwinCells.Modes.SharedLoot.SharedLootRun.WithdrawDoor(net);
            _clientAwaitingCommitSinceTicks = 0;
        }

        ReportStalledExitRendezvous(net);
        UpdateExitPointer(net);
    }

    /// <summary>
    /// Gate between "the rendezvous is satisfied" and "actually go through the door".
    /// </summary>
    /// <remarks>
    /// The host decides and publishes; the client waits for that decision. This is what makes the
    /// transition a transaction with an identity instead of two peers independently reacting to the
    /// same readiness state — which is what allowed a duplicated or replayed readiness burst to
    /// start a second transition. A connected client never falls back to an independent local
    /// transition; it re-announces readiness and waits for the authoritative host commit.
    /// </remarks>
    internal bool TryBeginCoordinatedTransition(NetNode net, Entity target, Hero hero)
    {
        if (!HasExitDestination(target))
            return false;
        if (!net.IsAlive)
            return true;

        string levelId;
        try { levelId = hero._level?.map?.id?.ToString() ?? string.Empty; }
        catch { levelId = string.Empty; }

        if (net.IsHost)
        {
            // Losing the partner released the reservation. Honour the press that is still in this circle.
            if (target is BossRushDoor door && _localPressed && !net.HasRemote && !LobbySession.HasPrecommittedHostBossRushLaunch())
                TryPrecommitBossRushEntranceSeed(door, hero);
            // Wait for the authoritative launch and the guest reservation before issuing EXITCOMMIT.
            if (target is BossRushDoor && !TryPassBossRushLaunchGate(target))
                return false;

            if (!TwinCells.Modes.SharedLoot.SharedLootRun.DoorCanCommit(net,
                _localPressed ? _localDoorKey : _downedExitFollowDoorKey))
                return false;
            // Delayed follow may select the living peer's door on the retained parent. The
            // join and launch gates grant the transition before we move or mint its sequence.
            var source = target._level;
            bool otherRoom = source != null && !ReferenceEquals(source, hero._level);
            bool rescue = otherRoom && ModEntry.IsLocalPlayerDowned() && LeadsIntoDownedMap(target, hero._level);
            int sourceBranch = 0;
            if (rescue && !Interaction.InteractionRoom.TryDescribe(source!, levelId, false, out sourceBranch, out _))
                return false;
            if (otherRoom && !rescue && !EnterDownedExitRoom(source!, target, hero))
                return false;

            if (target is BossRushDoor) LobbySession.ReservedBossRushDoor = null;
            var sequence = ++net.NextExitTransitionSequence;
            net.LastAppliedExitTransitionSequence = sequence;
            if (!rescue) TwinCells.Modes.SharedLoot.SharedLootRun.CommitExit(net, sequence);
            _clientAwaitingCommitSinceTicks = 0;
            try
            {
                var destination = ResolveExitDestinationLevelId(target);
                if (target is Exit)
                {
                    ModEntry.Instance?.ObserveLevelCommit(net, "exit", destination, sequence, Environment.TickCount64);
                    if (TwinCells.Pairs.PairMode.Bound is { Host:true, LootRevision:0 })
                        net.PairCommand(pair => pair.BeginArrival(destination));
                }
                if (rescue)
                    net.SendExitCommitForRoom(sequence, target.cx, target.cy, levelId, destination, sourceBranch);
                else
                    net.SendExitTransitionCommit(sequence, target.cx, target.cy, levelId, destination);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[ExitSync] Failed to publish transition commit");
            }
            return true;
        }

        // A fresh Boss Rush host waits for RUNQUEUED before it may issue EXITCOMMIT.
        // Even a living client must acknowledge the launch while waiting at the door.
        if (target is BossRushDoor) TryPassBossRushLaunchGate(target);
        // Client: hold for the host's decision.
        if (_clientAwaitingCommitSinceTicks == 0)
        {
            _clientAwaitingCommitSinceTicks = Stopwatch.GetTimestamp();
            return false;
        }

        if (Stopwatch.GetElapsedTime(_clientAwaitingCommitSinceTicks).TotalSeconds < ClientReadyRetrySeconds)
            return false;

        if (net.HasQueuedLootExit())
        {
            _clientAwaitingCommitSinceTicks = Stopwatch.GetTimestamp();
            _log.Information("[ExitSync] Host transition commit received at door={DoorKey}; finishing earlier floor events", _localDoorKey);
            return false;
        }

        // Never let a connected client independently cross a passage just because a commit packet
        // is late. That fallback created exactly the reported "both used the passage, then ended up
        // desynced" failure: the host and client could invoke two independent native transitions.
        // Keep waiting, refresh our ready state, and let the host's transaction remain authoritative.
        _clientAwaitingCommitSinceTicks = Stopwatch.GetTimestamp();
        try { UpdateLocalPlayerState(net, forceSend: true); } catch { }
        _log.Warning(
            "[ExitSync] Still waiting for host transition commit after {Seconds:F0}s at door={DoorKey}; re-sent ready state and will not transition locally",
            ClientReadyRetrySeconds,
            _localDoorKey);
        return false;
    }

    /// <summary>Client: apply the host's authoritative transition decision.</summary>
    private void ConsumeExitTransitionCommits(NetNode net, Hero hero, Level? currentLevel)
    {
        if (net.LootEffectsPending != null &&
            (net.WaitingForLootBossExit() || TwinCells.Modes.SharedLoot.SharedLootRun.HasEarnedCell(net))) return;
        if (!net.TryConsumeExitTransitionCommits(out var commits))
            return;

        try
        {
            if (net.IsHost || currentLevel == null)
                return;

            var localLevelId = SafeRead(() => currentLevel.map?.id?.ToString() ?? string.Empty, string.Empty);

            // Act on the NEWEST valid commit in the batch, not the first. Applying a commit performs
            // a level transition, so acting on an older one and dropping a newer would send this
            // peer through a door the host has already superseded.
            var hasSelected = false;
            var selected = default(NetNode.ExitTransitionCommit);
            Level? selectedLevel = null;
            for (var i = 0; i < commits.Count; i++)
            {
                var candidate = commits[i];

                // Stale/duplicate rejection by identity, not by timing.
                if (candidate.Sequence <= net.LastAppliedExitTransitionSequence)
                    continue;

                // Level fence: a commit authored for a level we are no longer in must never move us.
                if (candidate.FromLevelId.Length > 0 &&
                    localLevelId.Length > 0 &&
                    !string.Equals(candidate.FromLevelId, localLevelId, StringComparison.Ordinal))
                {
                    _log.Warning(
                        "[ExitSync] Ignoring transition commit seq={Sequence} for level={From} while in level={Local}",
                        candidate.Sequence,
                        candidate.FromLevelId,
                        localLevelId);
                    continue;
                }

                if (!hasSelected || candidate.Sequence > selected.Sequence)
                {
                    var source = ResolveExitRoom(net, currentLevel, candidate.FromLevelId, candidate.Branch, candidate.DoorCx, candidate.DoorCy);
                    if (source == null) continue;
                    hasSelected = true;
                    selected = candidate;
                    selectedLevel = source;
                }
            }

            if (hasSelected)
            {
                var commit = selected;
                var target = FindExitTargetByCoordinates(selectedLevel, commit.DoorCx, commit.DoorCy);
                if (target == null)
                {
                    // The host committed to a door this peer does not have. That is a world
                    // divergence, and silently ignoring it would strand this player behind.
                    _log.Error(
                        "[ExitSync] WORLD DESYNC: host committed transition seq={Sequence} at door {DoorCx}:{DoorCy} in {Level}, " +
                        "but no exit exists there on this client",
                        commit.Sequence,
                        commit.DoorCx,
                        commit.DoorCy,
                        localLevelId);
                    MultiplayerUI.PushSystemMessage(
                        LobbySession.LevelSyncFailed(),
                        8.0,
                        1.0);
                    // Consume the sequence anyway: the host has moved on, and re-evaluating this
                    // same unusable commit on every later batch would only repeat the error.
                    net.LastAppliedExitTransitionSequence = commit.Sequence;
                    return;
                }

                if (target is Exit && (commit.DestinationLevelId.Length == 0 || !HasExitDestination(target)))
                {
                    net.LastAppliedExitTransitionSequence = commit.Sequence;
                    return;
                }
                if (target is BossRushDoor && currentLevel.game?.curCine != null)
                {
                    LobbySession.BossRushExitRun = RunLaunchCoordinator.GetCurrentRemoteDescriptor()?.Sequence ?? 0;
                    net.LastAppliedExitTransitionSequence = commit.Sequence;
                    return;
                }
                if (target is BossRushDoor && !TryPassBossRushLaunchGate(target)) return;
                if (!ReferenceEquals(selectedLevel, currentLevel))
                {
                    if (!CanFollowFromParent(target) || string.IsNullOrEmpty(commit.DestinationLevelId) ||
                        !string.Equals(ResolveExitDestinationLevelId(target), commit.DestinationLevelId, StringComparison.Ordinal))
                        return;
                    if (LeadsIntoDownedMap(target, currentLevel))
                    {
                        net.LastAppliedExitTransitionSequence = commit.Sequence;
                        return;
                    }
                    if (!EnterDownedExitRoom(selectedLevel!, target, hero)) return;
                    hero = selectedLevel!.game.hero;
                }
                net.LastAppliedExitTransitionSequence = commit.Sequence;
                if (target is BossRushDoor)
                    LobbySession.BossRushExitRun = RunLaunchCoordinator.GetCurrentRemoteDescriptor()?.Sequence ?? 0;
                TwinCells.Modes.SharedLoot.SharedLootRun.CommitExit(net, commit.Sequence);
                _clientAwaitingCommitSinceTicks = 0;
                _log.Information(
                    "[ExitSync] Applying host transition commit seq={Sequence} door={DoorCx}:{DoorCy} to={Dest}",
                    commit.Sequence,
                    commit.DoorCx,
                    commit.DoorCy,
                    commit.DestinationLevelId);

                // Ask immediately for the host-authored destination seed/graph. The host may still
                // be generating it. The transition callback retries on frame ticks before loading.
                // Doing this at commit time narrows the transition race substantially on Steam and
                // high-latency direct-IP links.
                if (target is Exit && !string.IsNullOrWhiteSpace(commit.DestinationLevelId))
                {
                    ModEntry.Instance?.ObserveLevelCommit(net, "exit", commit.DestinationLevelId, commit.Sequence, commit.ReceivedAtTick);
                    try { net.RequestLevelSeed(commit.DestinationLevelId); } catch { }
                    try { net.RequestLevelGraph(commit.DestinationLevelId); } catch { }
                }

                TriggerExitTransition(target, hero, null);
            }
        }
        finally
        {
            NetNode.ReleaseConsumedList(commits);
        }
    }

    // The pinned Boss Rush door launches a run variant. Its route can validate the
    // transition, but must never be passed to the level seed/graph request path.
    private static string ResolveExitDestinationLevelId(Entity? target)
    {
        return SafeRead(() => target switch
        {
            Exit exit => exit.destLevel?.ToString(),
            Portal portal => portal.destMap?.id?.ToString(),
            ZDoor door when IsCoordinatedZDoor(door) && door.destMap.id?.ToString() is { Length: >0 } map =>
                string.Create(CultureInfo.InvariantCulture, $"{map}/Z/{door.linkId}"),
            EntranceTeleporter entrance when EntranceLink(entrance) is { } link && link.map.id?.ToString() is { Length: >0 } map =>
                string.Create(CultureInfo.InvariantCulture, $"{map}/Entrance/{link.id}"),
            BossRushDoor boss when boss.bossRushType?.ToString() is { Length: >0 } variant => "BossRush/" + variant,
            _ => null
        } ?? string.Empty, string.Empty);
    }

    private static bool CanFollowFromParent(Entity target) =>
        IsTrackedExitTargetCandidate(target._level, target) &&
        (target is not Portal portal || SafeRead(() => portal.visible, false)) &&
        (target is not ZDoor hallway || !SafeRead(() => hallway.lockZDoor, true)) &&
        (target is not BossRushDoor boss || !SafeRead(() => boss.locked, true)) &&
        !string.IsNullOrEmpty(ResolveExitDestinationLevelId(target));

    // A cross-room recovery needs an explicitly addressed main door or mapped sublevel link.
    // MatchesInteraction checks native room uniqueness, including colliding stable tokens.
    private Level? ResolveExitRoom(NetNode net, Level current, string id, int? branch, int cx, int cy)
    {
        if (!branch.HasValue)
            return ModEntry.IsLocalPlayerDowned() && current.isSubLevel ? null : current;
        if (net.MatchesInteraction(current, id, branch)) return current;
        if (!ModEntry.IsLocalPlayerDowned() || (branch == 0 && !current.isSubLevel) ||
            !string.Equals(current.map?.id?.ToString(), id, StringComparison.Ordinal)) return null;

        var game = current.game;
        if (game?.curLevel?.HashlinkPointer != current.HashlinkPointer || game.subLevels is not { } rooms) return null;
        for (int i = 0; i < rooms.length; ++i)
        {
            if (rooms.getDyn(i) is not Level source || source.map?.seed != current.map.seed ||
                source.game?.HashlinkPointer != game.HashlinkPointer || !net.MatchesInteraction(source, id, branch)) continue;
            if (branch == 0 && !source.isSubLevel && !source.isSecret) return source;
            if (FindExitTargetByCoordinates(source, cx, cy) is ZDoor or EntranceTeleporter) return source;
        }
        return null;
    }

    private bool EnterDownedExitRoom(Level source, Entity target, Hero hero)
    {
        var game = source.game;
        if (!ModEntry.IsLocalPlayerDowned() || hero._level is not { } current ||
            game?.curLevel?.HashlinkPointer != current.HashlinkPointer ||
            (target is not (ZDoor or EntranceTeleporter) && (!current.isSubLevel || source.isSubLevel || source.isSecret)) ||
            !CanFollowFromParent(target)) return false;

        // activateSubLevel synchronously runs initHero / onLevelChanged, which clears fake death.
        // The floor can already be closed. Use the accepted run mode for the O5 waiver.
        try
        {
            if (TwinCells.Difficulty.CoopDifficultyHooks.Session.RunMode == TwinCells.Difficulty.CoopDifficultyRules.Ordinary)
                ModEntry.ApplyLocalDownedExitPenaltyIfNeeded();
            bool save = false, animate = false;
            game.activateSubLevel(source.map, null, ref save, ref animate);
            var active = game.hero;
            if (game.curLevel?.HashlinkPointer != source.HashlinkPointer || active?._level?.HashlinkPointer != source.HashlinkPointer ||
                !IsTrackedExitTargetCandidate(source, target)) return false;
            active.setPosCase(target.cx, target.cy, null, null);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[ExitSync] Failed to return the downed hero to the main exit");
            return false;
        }
    }

    /// <summary>
    /// Emits a rate-limited explanation when the local player has been waiting at an exit far
    /// longer than a teammate could plausibly take to walk over. Reports every peer's door key so a
    /// coordinate mismatch (i.e. divergent world generation) is immediately visible in the log.
    /// </summary>
    private void ReportStalledExitRendezvous(NetNode net)
    {
        var waiting = _localPressed &&
                      _localInsideCircle &&
                      !string.IsNullOrEmpty(_localDoorKey) &&
                      !string.Equals(_transitionDoorKey, _localDoorKey, StringComparison.Ordinal);

        if (!waiting)
        {
            _exitStallDoorKey = string.Empty;
            _exitStallStartedTicks = 0;
            _nextExitStallLogTicks = 0;
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (!string.Equals(_exitStallDoorKey, _localDoorKey, StringComparison.Ordinal))
        {
            _exitStallDoorKey = _localDoorKey;
            _exitStallStartedTicks = now;
            _nextExitStallLogTicks = 0;
            return;
        }

        if (Stopwatch.GetElapsedTime(_exitStallStartedTicks).TotalSeconds < ExitStallReportAfterSeconds)
            return;
        if (_nextExitStallLogTicks != 0 && now < _nextExitStallLogTicks)
            return;

        _nextExitStallLogTicks = now + (long)(Stopwatch.Frequency * ExitStallReportIntervalSeconds);

        var builder = new System.Text.StringBuilder();
        foreach (var state in _playerStates.Values)
        {
            if (state == null || state.UserId <= 0)
                continue;
            if (builder.Length > 0)
                builder.Append(", ");
            builder.Append(CultureInfo.InvariantCulture, $"#{state.UserId}");
            builder.Append(state.Pressed && state.InsideCircle ? "@" : "~");
            builder.Append(string.IsNullOrEmpty(state.DoorKey) ? "none" : state.DoorKey);
            if (!string.IsNullOrEmpty(state.LevelId))
                builder.Append(CultureInfo.InvariantCulture, $"[{state.LevelId}]");
        }

        _log.Warning(
            "[ExitSync] Exit rendezvous stalled for {Seconds:F0}s at door={DoorKey} level={LevelId} expected={Expected} peers=[{Peers}]. " +
            "Door keys that never match usually mean the players generated different worlds.",
            Stopwatch.GetElapsedTime(_exitStallStartedTicks).TotalSeconds,
            _localDoorKey,
            SafeRead(() => ModEntry.me?._level?.map?.id?.ToString() ?? string.Empty, string.Empty),
            _cachedExpectedPlayerCount,
            builder.ToString());

        if (_doorHold is DoorHold.None or DoorHold.Partner)
            MultiplayerUI.PushSystemMessage(
                Localize("Still waiting for your friend at this exit."),
                5.0,
                1.0);
    }


    private void TryDelayedDownedExitFollow(Hero hero, Level? level, NetNode net)
    {
        if (hero == null || level == null || net == null || !net.IsAlive)
            return;
        if (!ModEntry.IsLocalPlayerDowned() || (_localPressed && _localInsideCircle))
        {
            if (_downedExitFollowDoorKey.Length != 0) ResetDownedFollow();
            return;
        }

        PlayerExitState? candidate = null;
        foreach (var state in _playerStates.Values)
        {
            if (state == null || state.UserId <= 0)
                continue;
            if (!state.Pressed || !state.InsideCircle || string.IsNullOrWhiteSpace(state.DoorKey))
                continue;
            if (IsPlayerDownedForExit(state.UserId, net.id))
                continue;
            // The hero update dirties readiness on membership, downed, or door changes.
            // Revalidate at both ends of the dwell even with an unchanged cache.
            bool dwelling = state.DoorKey == _downedExitFollowDoorKey && state.Branch == _downedExitFollowBranch &&
                Stopwatch.GetElapsedTime(_downedExitFollowStartedTicks).TotalSeconds < DownedExitFollowDelaySeconds;
            if (!dwelling || _readyStateCacheDirty) EnsureReadyStateCache(net);
            if (_cachedExpectedPlayerCount > 1)
            {
                if (state.InParentRoom)
                {
                    int parentReady = 0;
                    foreach (var other in _playerStates.Values)
                        if (other.InParentRoom && other.Pressed && other.InsideCircle && other.DoorKey == state.DoorKey &&
                            !IsPlayerDownedForExit(other.UserId, net.id)) parentReady++;
                    if (parentReady < _cachedExpectedPlayerCount) continue;
                }
                else if (!_readyPlayerCounts.TryGetValue(state.DoorKey, out int ready) || ready < _cachedExpectedPlayerCount) continue;
            }
            candidate = state;
            break;
        }

        if (candidate == null)
        {
            ResetDownedFollow();
            return;
        }

        var candidateKey = candidate.DoorKey;
        bool starting = _downedExitFollowDoorKey != candidateKey || _downedExitFollowBranch != candidate.Branch;
        if (starting && _downedExitFollowDoorKey.Length != 0) ResetDownedFollow();
        if (_rescueAuthorized) return;
        if (!starting && !net.IsHost && _downedBossDoor != null)
            TryPassBossRushLaunchGate(_downedBossDoor);
        if (!starting && ((!net.IsHost && candidate.InParentRoom) || _transitionDoorKey == candidateKey ||
            _downedExitFollowStartedTicks != 0 && Stopwatch.GetElapsedTime(_downedExitFollowStartedTicks).TotalSeconds < DownedExitFollowDelaySeconds))
            return;
        var source = ResolveExitRoom(net, level, candidate.LevelId, candidate.Branch, candidate.DoorCx, candidate.DoorCy);
        var target = FindExitTargetByDoorKey(source, candidateKey);
        if (target == null || (!ReferenceEquals(source, level) && !CanFollowFromParent(target)))
        {
            if (_downedBossHost != null) ResetDownedFollow();
            return;
        }
        bool otherRoom = !ReferenceEquals(source, level);
        if (net.IsHost && otherRoom && LeadsIntoDownedMap(target, level))
        {
            // The rescuer needs a commit for their source branch. The host already
            // occupies the destination and keeps its hero, purse and pair window.
            // Keep the cut across retries. A rescue has no follow timer.
            _downedExitFollowDoorKey = candidateKey;
            _downedExitFollowBranch = candidate.Branch;
            if (TryBeginCoordinatedTransition(net, target, hero))
                _rescueAuthorized = true;
            return;
        }
        if (starting)
        {
            _downedExitFollowDoorKey = candidateKey;
            _downedExitFollowBranch = candidate.Branch;
            _downedExitFollowStartedTicks = Stopwatch.GetTimestamp();
            _downedBossDoor = target as BossRushDoor;
            if (_downedBossDoor != null) PrepareDownedBossRush(_downedBossDoor, net);
            // A teammate arriving in this downed hero's own map is a rescue: nothing follows, so announce nothing.
            if (!otherRoom || !LeadsIntoDownedMap(target, level))
                MultiplayerUI.PushSystemMessage(
                    FormatLocalized("Teammate reached the exit. Following in {0} seconds...", (int)DownedExitFollowDelaySeconds),
                    6.0,
                    1.0);
            return;
        }

        try
        {
            // Downed follow still belongs to the same host-authored EXITCOMMIT transaction. The
            // previous timer path invoked the native door directly on every peer and could send a
            // downed client into an independently generated destination. Clients now wait; only
            // the host can authorize and activate this transition.
            if (TryBeginCoordinatedTransition(net, target, hero))
            {
                _downedBossHost = null; // The native launch now owns this sequence.
                TriggerExitTransition(target, ReferenceEquals(source, level) ? hero : source!.game.hero, null);
                _downedExitFollowStartedTicks = 0;
            }
        }
        catch (Exception ex)
        {
            _log.Warning("[ExitSync] Delayed downed-player exit follow failed: {Message}", ex.Message);
        }
    }

    private void PrepareDownedBossRush(BossRushDoor door, NetNode net)
    {
        if (SafeRead(() => door.locked, true)) return;
        if (!net.IsHost) TryPassBossRushLaunchGate(door);
        else if (!SafeRead(() => door._level.game.isBossRush(), false))
        {
            _downedBossSequence = ArmBossRushEntrance(door);
            if (_downedBossSequence > 0) _downedBossHost = net;
        }
    }

    private void ResetDownedFollow()
    {
        if (_downedBossHost != null)
        {
            LobbySession.CancelHostSeedIfCurrent("downed_follow_abandoned", _downedBossSequence, _downedBossHost);
            ClearBossRushGate();
        }
        _downedBossHost = null;
        _downedBossDoor = null;
        _downedExitFollowDoorKey = string.Empty;
        _downedExitFollowBranch = null;
        _downedExitFollowStartedTicks = 0;
        _rescueAuthorized = false;
    }

    private void TriggerExitTransition(Entity target, Hero hero, Action? origActivate)
    {
        if (target == null || hero == null)
            return;

        // Native activation may start a later exit or replace the connection before throwing.
        var connection = LobbySession.NetRef;
        var sequence = connection?.LastAppliedExitTransitionSequence ?? 0;

        if (ModEntry.IsLocalPlayerDowned() &&
            TwinCells.Difficulty.CoopDifficultyHooks.Session.RunMode == TwinCells.Difficulty.CoopDifficultyRules.Ordinary)
            ModEntry.ApplyLocalDownedExitPenaltyIfNeeded();

        _transitionDoorKey = BuildDoorKey(target.cx, target.cy);

        // Arm the level-boundary fence for the whole transition: from this activation until the new
        // level's registry commit, mob sync applies nothing and sends nothing. Every consumer of
        // this fence was already implemented and checked, but nothing ever armed it, so in-flight
        // packets for the level being torn down kept mutating mobs during the load — the source of
        // stale old-level state bleeding into the next biome. The commit
        // (ClearSyncQuiesceAfterRebuild) reopens it, and it also self-expires so a transition that
        // never completes cannot leave sync disabled forever.
        DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();

        ModEntry.PrepareRemoteKingsForLevelTransition(
            string.Create(
                CultureInfo.InvariantCulture,
                $"exit-activate:{target.GetType().Name}:{_transitionDoorKey}"));
        _suppressDoorActivateHook = true;
        try
        {
            if (origActivate != null)
                origActivate();
            else
                InvokeExitTargetActivate(target, hero);
            if (target is BossRushDoor { isCustomBossRushUIOpen: true } door)
            {
                _bossSelectorDoor = door;
                if (connection is { IsHost: false }) LobbySession.GuestChoosingBosses = true;
            }
        }
        catch (Exception ex)
        {
            ModEntry.Instance?.CancelLevelExitCommit(connection, sequence);
            _log.Warning("[ExitSync] Failed to trigger level exit transition: {Message}", ex.Message);
            _localPressed = false;
            MarkExitUiStateDirty();
            ApplyLocalTimerPause(false);
        }
        finally
        {
            _suppressDoorActivateHook = false;
        }
    }

    private static void InvokeExitTargetActivate(Entity target, Hero hero)
    {
        if (target is dc.en.Interactive interactive)
            interactive.onActivate(hero, false);
    }

    /// <summary>
    /// Non-blocking gate for a fresh Boss Rush entry. Returns true when the authoritative launch is
    /// synchronized and this peer may invoke the native loader. While it returns false the door
    /// coordinator simply retries next frame; after a bounded timeout it cancels the launch cleanly
    /// (never falling back to a locally generated Boss Rush).
    /// </summary>
    private bool TryPassBossRushLaunchGate(Entity target)
    {
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
            return true;

        // Internal Boss Rush arena progression reuses the running run; only a fresh entry from the
        // normal world is gated (mirrors TryPrecommitBossRushEntranceSeed).
        var alreadyInBossRush = SafeRead(() => ModEntry.me?._level?.game?.isBossRush() ?? false, false);
        if (alreadyInBossRush)
        {
            ClearBossRushGate();
            return true;
        }

        if (LobbySession.TryBeginLocalBossRushLoad(out var reason))
        {
            // Validate the real, runtime-sourced Boss Rush variant (this door's bossRushType) against
            // the authoritative host Route before the client invokes the native loader. A mismatch is
            // a genuine divergence (different Boss Rush entry) and is surfaced in the logs.
            if (!net.IsHost)
            {
                var localVariant = SafeRead(() => (target as BossRushDoor)?.bossRushType?.ToString() ?? string.Empty, string.Empty);
                LobbySession.ValidateClientBossRushVariant(localVariant);
            }
            if (!string.IsNullOrEmpty(_bossRushGateDoorKey))
                BossSyncDiag.Trace("launch gate cleared role={Role} door={Door}", BossSyncDiag.Role(net), _bossRushGateDoorKey);
            ClearBossRushGate();
            return true;
        }

        var key = BuildDoorKey(target.cx, target.cy);
        if (!string.Equals(_bossRushGateDoorKey, key, StringComparison.Ordinal))
        {
            _bossRushGateDoorKey = key;
            _bossRushGateStartTicks = Stopwatch.GetTimestamp();
            BossSyncDiag.Trace(
                "launch gate hold role={Role} door={Door} reason={Reason}",
                BossSyncDiag.Role(net),
                key,
                reason);
            return false;
        }

        if (Stopwatch.GetElapsedTime(_bossRushGateStartTicks).TotalSeconds >= BossRushLaunchGateTimeoutSeconds)
        {
            ClearBossRushGate();
            _localPressed = false;
            _transitionDoorKey = string.Empty;
            BossSyncDiag.Warn(
                "launch gate TIMEOUT role={Role} door={Door} reason={Reason}",
                BossSyncDiag.Role(net),
                key,
                reason);
            LobbySession.CancelBossRushLaunchGate($"boss rush launch sync timed out ({reason})");
            MultiplayerUI.PushSystemMessage(
                Localize("Boss Rush could not synchronize with your friend. Approach the door again to retry."),
                7.0,
                1.0);
        }

        return false;
    }

    // BossSelector #37935 closes its window and starts the door scene in one call. A window that is gone without that scene
    // was closed by the player, and the native door is ready for another try.
    private void WatchBossSelector(NetNode net, Level? level)
    {
        if (_bossSelectorDoor is not { isCustomBossRushUIOpen: false }) return;
        _bossSelectorDoor = null;
        if (level?.game is not { curCine: null }) return;
        _localPressed = false;
        _transitionDoorKey = string.Empty;
        MarkExitUiStateDirty();
        if (net.IsHost) LobbySession.ReleaseHostDoorLaunch("boss_selector_closed");
        else
        {
            // The hall is a Z child. Coming back creates a new Level in this same Game.
            if (RunLaunchCoordinator.GetCurrentRemoteDescriptor() is { BossRush: true } rush && rush.Sequence == LobbySession.BossRushExitRun)
                LobbySession.UnusedBossRushWorld = level.game.HashlinkPointer;
            LobbySession.FinishBossSelector();
        }
        ModEntry.FinishRemoteKingLevelTransition();
    }

    private void ClearBossRushGate()
    {
        _bossRushGateDoorKey = string.Empty;
        _bossRushGateStartTicks = 0;
    }

    private bool ConsumeIncomingExitReadyStates(NetNode net)
    {
        if (!net.TryConsumeExitReadyStates(out var states))
            return false;

        try
        {
            var currentLevel = ModEntry.me?._level ?? _lastLevel;
            var localId = net.id;
            var anyChanged = false;
            for (int i = 0; i < states.Count; i++)
            {
                var state = states[i];
                if (state.UserId <= 0 || state.UserId == localId)
                    continue;

                var wasReady = _playerStates.TryGetValue(state.UserId, out var prev) &&
                               prev.Pressed &&
                               prev.InsideCircle &&
                               prev.DoorCx == state.DoorCx &&
                               prev.DoorCy == state.DoorCy;
                var isReady = state.Pressed && state.InsideCircle;

                // Level boundary: a door key is only meaningful inside the level it came from.
                // A peer that has already moved on (or has not arrived yet) must not be counted as
                // "ready at this door" just because the grid coordinates happen to collide.
                var reportedLevelId = state.LevelId ?? string.Empty;
                var localLevelId = SafeRead(() => currentLevel?.map?.id?.ToString() ?? string.Empty, string.Empty);
                var source = isReady && state.Branch.HasValue && currentLevel != null
                    ? ResolveExitRoom(net, currentLevel, reportedLevelId, state.Branch, state.DoorCx, state.DoorCy) : currentLevel;
                if ((isReady && state.Branch.HasValue && source == null) || (reportedLevelId.Length > 0 &&
                    localLevelId.Length > 0 &&
                    !string.Equals(reportedLevelId, localLevelId, StringComparison.Ordinal)))
                {
                    // Record presence (so the player still counts as connected) but never as ready.
                    var otherLevelState = GetOrCreatePlayerState(state.UserId);
                    anyChanged |= ApplyPlayerState(
                        otherLevelState,
                        string.Empty,
                        0,
                        0,
                        pressed: false,
                        insideCircle: false,
                        state.IsOutOfGame,
                        state.IsOnScreen);
                    otherLevelState.LevelId = reportedLevelId;
                    otherLevelState.LastTick = Stopwatch.GetTimestamp();
                    continue;
                }

                var trackedState = GetOrCreatePlayerState(state.UserId);
                var inParentRoom = !ReferenceEquals(currentLevel, source);
                anyChanged |= trackedState.Branch != state.Branch || trackedState.InParentRoom != inParentRoom;
                trackedState.Branch = state.Branch;
                trackedState.InParentRoom = inParentRoom;
                anyChanged |= ApplyPlayerState(
                    trackedState,
                    BuildDoorKey(state.DoorCx, state.DoorCy),
                    state.DoorCx,
                    state.DoorCy,
                    state.Pressed,
                    state.InsideCircle,
                    state.IsOutOfGame,
                    state.IsOnScreen);
                trackedState.LevelId = reportedLevelId;
                trackedState.LastTick = Stopwatch.GetTimestamp();

                if (!wasReady && isReady)
                {
                    var target = FindExitTargetByCoordinates(source, state.DoorCx, state.DoorCy);
                    PushReachedExitMessage(state.UserId, target, net);
                }
            }

            return anyChanged;
        }
        finally
        {
            NetNode.ReleaseConsumedList(states);
        }
    }

    internal bool RefreshActivePlayers(NetNode net)
    {
        _activePlayerScratchIds.Clear();
        if (net.id > 0)
            _activePlayerScratchIds.Add(net.id);

        // A pair partner who is not in this world can never come to its doors, connected or not.
        if (!net.PairPartnerOutside)
        {
            net.CopyRemoteUserIdsTo(_activePlayerScratchIds);

            for (int i = 0; i < ModEntry.clientIds.Length; i++)
            {
                var id = ModEntry.clientIds[i];
                if (id > 0)
                    _activePlayerScratchIds.Add(id);
            }
        }

        if (_activePlayerIds.SetEquals(_activePlayerScratchIds))
            return false;

        _activePlayerIds.Clear();
        _activePlayerIds.UnionWith(_activePlayerScratchIds);
        return true;
    }

    private bool PrunePlayerStates(int localId)
    {
        if (_playerStates.Count == 0)
            return false;

        _stalePlayerIds.Clear();
        foreach (var pair in _playerStates)
        {
            if (pair.Key == localId)
                continue;
            if (_activePlayerIds.Contains(pair.Key))
                continue;
            _stalePlayerIds.Add(pair.Key);
        }

        if (_stalePlayerIds.Count == 0)
            return false;

        for (int i = 0; i < _stalePlayerIds.Count; i++)
            _playerStates.Remove(_stalePlayerIds[i]);

        return true;
    }

    private void UpdateLocalPlayerState(NetNode net, bool forceSend)
    {
        var localId = net.id;
        if (localId <= 0)
            return;

        var trackedState = GetOrCreatePlayerState(localId);
        var localStateChanged = ApplyPlayerState(
            trackedState,
            _localDoorKey,
            _localDoorCx,
            _localDoorCy,
            _localPressed,
            _localInsideCircle,
            _localDoorOutOfGame,
            _localDoorOnScreen);
        trackedState.LastTick = Stopwatch.GetTimestamp();
        if (localStateChanged)
            MarkExitUiStateDirty();

        var now = Stopwatch.GetTimestamp();
        var resendTicks = (long)(Stopwatch.Frequency * ExitStateResendSeconds);
        var stateFlags = BuildLocalStateFlags();
        var changed = !_hasLastSentState ||
                      _lastSentDoorCx != _localDoorCx ||
                      _lastSentDoorCy != _localDoorCy ||
                      _lastSentStateFlags != stateFlags;
        var timedOut = _lastLocalStateSendTick == 0 || now - _lastLocalStateSendTick >= resendTicks;
        if (!forceSend && !changed && !timedOut)
            return;

        if (!TwinCells.Modes.SharedLoot.SharedLootRun.DoorCanPublishReady(net,_localPressed && _localInsideCircle))
            return;
        net.SendExitReady(
            _localDoorCx,
            _localDoorCy,
            _localPressed,
            _localInsideCircle,
            _localDoorOutOfGame,
            _localDoorOnScreen,
            SafeRead(() => ModEntry.me?._level?.map?.id?.ToString() ?? string.Empty, string.Empty));
        _hasLastSentState = true;
        _lastSentDoorCx = _localDoorCx;
        _lastSentDoorCy = _localDoorCy;
        _lastSentStateFlags = stateFlags;
        _lastLocalStateSendTick = now;
    }

    private bool AreAllPlayersReadyForDoor(string doorKey, NetNode net)
    {
        if (string.IsNullOrWhiteSpace(doorKey))
            return false;

        EnsureReadyStateCache(net);
        var expected = _cachedExpectedPlayerCount;
        if (expected <= 1)
            return true;

        _readyPlayerCounts.TryGetValue(doorKey, out var ready);
        return ready >= expected;
    }

    internal int ComputeExpectedPlayerCount(NetNode net)
    {
        var localId = net.id;
        var expected = 0;

        foreach (var userId in _activePlayerIds)
        {
            if (userId <= 0)
                continue;
            if (IsPlayerDownedForExit(userId, localId))
                continue;
            expected++;
        }

        var aliveStates = 0;
        foreach (var state in _playerStates.Values)
        {
            if (state.UserId <= 0)
                continue;
            if (IsPlayerDownedForExit(state.UserId, localId))
                continue;
            aliveStates++;
        }
        if (aliveStates > expected)
            expected = aliveStates;

        if (net.IsHost)
        {
            var hostExpected = net.PairPartnerOutside ? 1 : 1 + NetNode.ConnectedClientCount;
            if (localId > 0 && IsPlayerDownedForExit(localId, localId))
                hostExpected--;

            foreach (var userId in _activePlayerIds)
            {
                if (userId <= 0 || userId == localId)
                    continue;
                if (IsPlayerDownedForExit(userId, localId))
                    hostExpected--;
            }

            if (hostExpected < 0)
                hostExpected = 0;
            if (hostExpected > expected)
                expected = hostExpected;
        }

        if (expected <= 0 && localId > 0 && !IsPlayerDownedForExit(localId, localId))
            expected = 1;

        return System.Math.Max(1, expected);
    }

    internal static bool IsPlayerDownedForExit(int userId, int localId)
    {
        if (userId <= 0)
            return false;

        if (localId > 0 && userId == localId)
            return ModEntry.IsLocalPlayerDowned();

        return ModEntry.IsRemotePlayerDowned(userId);
    }

    private void PushReachedExitMessage(int userId, Entity? target, NetNode net)
    {
        var playerName = ResolveUserDisplayName(userId, net);
        var destination = ResolveExitDestinationName(target);
        MultiplayerUI.PushSystemMessage(FormatLocalized("{0} reached the exit to {1}", playerName, destination));
    }

    private static string ResolveExitDestinationName(Entity? target)
    {
        if (target == null)
            return Localize("next area");

        if (target is Exit exit)
        {
            var byFunc = SafeRead(() => exit.getDestName()?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(byFunc))
                return byFunc.Trim();

            var byField = SafeRead(() => exit.destName?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(byField))
                return byField.Trim();

            var byLevel = SafeRead(() => exit.destLevel?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(byLevel))
                return TwinCells.UI.LevelNames.Of(byLevel.Trim());
        }

        if (target is Portal portal)
        {
            var mapId = SafeRead(() => portal.destMap?.id?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(mapId))
                return TwinCells.UI.LevelNames.Of(mapId.Trim());
        }

        if (target is BossRushDoor)
            return Localize("Boss Rush");

        return Localize("next area");
    }

    private static string ResolveUserDisplayName(int userId, NetNode net)
    {
        if (userId <= 0)
            return Localize("Guest");

        if (net.id > 0 && userId == net.id)
            return string.IsNullOrWhiteSpace(LobbySession.Username) ? Localize("Guest") : LobbySession.Username.Trim();

        if (net.TryGetRemoteUsername(userId, out var username))
        {
            var name = username?.Trim();
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        }

        if (userId == 1 && !string.IsNullOrWhiteSpace(LobbySession.RemoteUsername))
            return LobbySession.RemoteUsername.Trim();

        return FormatLocalized("Player {0}", userId);
    }

    private static string Localize(string value)
    {
        try
        {
            var localized = Lang.Class.t.get(value.AsHaxeString(), null)?.ToString();
            if (!string.IsNullOrWhiteSpace(localized))
                return TwinCells.UI.CoopText.Local(value, localized);
        }
        catch
        {
        }

        return TwinCells.UI.CoopText.Local(value, null);
    }

    private static string FormatLocalized(string format, params object[] args)
    {
        var localizedFormat = Localize(format);
        try
        {
            return string.Format(CultureInfo.InvariantCulture, localizedFormat, args);
        }
        catch
        {
            return string.Format(CultureInfo.InvariantCulture, format, args);
        }
    }

    private static string BuildDoorKey(int cx, int cy)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{cx}:{cy}");
    }

    private static bool TryParseDoorKey(string key, out int cx, out int cy)
    {
        cx = 0;
        cy = 0;
        if (string.IsNullOrWhiteSpace(key))
            return false;

        var sep = key.IndexOf(':');
        if (sep <= 0 || sep >= key.Length - 1)
            return false;

        return int.TryParse(key.AsSpan(0, sep), NumberStyles.Integer, CultureInfo.InvariantCulture, out cx) &&
               int.TryParse(key.AsSpan(sep + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out cy);
    }

    private Entity? FindExitTargetByDoorKey(Level? level, string key)
    {
        if (level == null || string.IsNullOrWhiteSpace(key))
            return null;

        EnsureExitTargetCandidates(level);
        if (_exitTargetsByDoorKey.TryGetValue(key, out var direct))
        {
            if (IsTrackedExitTargetCandidate(level, direct))
                return direct;

            _exitTargetsByDoorKey.Remove(key);
        }

        if (!TryParseDoorKey(key, out var cx, out var cy))
            return null;
        return FindExitTargetByCoordinates(level, cx, cy);
    }

    private Entity? FindExitTargetByCoordinates(Level? level, int cx, int cy)
    {
        if (level == null)
            return null;

        EnsureExitTargetCandidates(level);
        var key = BuildDoorKey(cx, cy);
        if (_exitTargetsByDoorKey.TryGetValue(key, out var direct))
        {
            if (IsTrackedExitTargetCandidate(level, direct))
                return direct;

            _exitTargetsByDoorKey.Remove(key);
        }

        var removedCandidates = 0;
        for (int i = _exitTargetCandidates.Count - 1; i >= 0; i--)
        {
            var entity = _exitTargetCandidates[i];
            if (!IsTrackedExitTargetCandidate(level, entity))
            {
                UnindexExitTargetCandidate(entity);
                _exitTargetCandidates.RemoveAt(i);
                removedCandidates++;
                continue;
            }

            if (entity!.cx == cx && entity.cy == cy)
            {
                _exitTargetsByDoorKey[key] = entity;
                if (removedCandidates > 0)
                    HandleRemovedExitTargetCandidates();
                return entity;
            }
        }

        if (removedCandidates > 0)
            HandleRemovedExitTargetCandidates();

        return null;
    }

    private static bool IsSupportedExitTarget(Entity? entity)
    {
        return entity is Exit or Portal or BossRushDoor or EntranceTeleporter || entity is ZDoor door && IsCoordinatedZDoor(door);
    }

    private static bool HasExitDestination(Entity? target) =>
        target is not Exit exit || exit.destLevel is { length: > 0 };

    private static bool IsAvailableExitTarget(Entity? entity) =>
        HasExitDestination(entity) && IsAvailableInteraction(entity);

    private static bool IsAvailableInteraction(Entity? entity)
    {
        if (!IsSupportedExitTarget(entity))
            return false;
        if (entity is ZDoor or EntranceTeleporter && !ModEntry.HasAnyPlayerDownedForCombat())
            return false;
        if (entity is ZDoor { lockZDoor: true } || entity is EntranceTeleporter entrance && EntranceLink(entrance) == null)
            return false;
        try { if (!entity!.visible) return false; } catch { }
        if (entity is BossRushDoor bossDoor)
        {
            try { if (bossDoor.locked) return false; } catch { }
        }
        
        // Prevent boss arena doors from being available for clients during active boss fights
        var net = LobbySession.NetRef;
        if (net != null && !net.IsHost && IsInBossFight())
            return false;
            
        return true;
    }

    private static bool IsInBossFight()
    {
        try
        {
            var hero = ModEntry.me;
            if (hero == null || hero._level == null)
                return false;
            
            var level = hero._level;
            var boss = level.boss;
            if (boss != null && !boss.destroyed && boss.life > 0)
                return true;
            
            // The old level-id fallback kept this true for the whole boss level — including
            // after the kill — which permanently disabled the client's exit door and made the
            // activate hook fall through to an uncoordinated native transition (one player
            // forwards, one stuck). Use the live tracked boss registry instead: it goes false
            // the moment the encounter actually ends and also covers Boss Rush duo clones.
            return DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.HasLivingTrackedBoss();
        }
        catch
        {
        }
        return false;
    }

    private DoorVisual EnsureDoorVisual(Entity target)
    {
        var cell = (target.cx, target.cy);
        if (_doorVisuals.TryGetValue(cell, out var existing))
        {
            if (ReferenceEquals(existing.Door, target) || existing.Door?.HashlinkPointer == target.HashlinkPointer)
            {
                existing.Door = target;
                return existing;
            }
            // A replacement at the same cell needs its own sprite children.
            RemoveDoorVisual(cell);
        }

        var visual = new DoorVisual
        {
            Door = target,
            DoorKey = KeyForCell(cell.cx, cell.cy)
        };

        var parent = target.spr;
        if (parent != null)
        {
            try
            {
                visual.Circle = new Graphics(parent);
                DrawDoorCircle(visual.Circle, false);
                visual.Circle.visible = true;
            }
            catch
            {
                visual.Circle = null;
            }

            try
            {
                var net = LobbySession.NetRef;
                if (net != null && net.IsAlive)
                    EnsureReadyStateCache(net);

                var expected = net != null && net.IsAlive ? _cachedExpectedPlayerCount : System.Math.Max(1, _activePlayerIds.Count);
                var initialLabel = BuildCounterLabel(0, expected);
                visual.Counter = Assets.Class.makeText(initialLabel.AsHaxeString(), dc.ui.Text.Class.COLORS.get("WO".AsHaxeString()), false, parent);
                visual.Counter.customScale = CounterScale;
                visual.Counter.onResize();
                visual.Counter.textColor = CounterColor;
                visual.Counter.alpha = 1.0;
                visual.Counter.y = -ExitCounterYOffsetPx;
                visual.Counter.visible = true;
            }
            catch
            {
                visual.Counter = null;
            }
        }

        _doorVisuals[cell] = visual;
        _doorVisualRefreshDirty = true;
        return visual;
    }

    private void UpdateDoorVisual(DoorVisual visual)
    {
        if (visual.Door == null)
            return;

        if (visual.Circle != null)
        {
            var isActive = !string.IsNullOrEmpty(_localDoorKey) &&
                           string.Equals(_localDoorKey, visual.DoorKey, StringComparison.Ordinal) &&
                           _localInsideCircle;
            if (!visual.LastActive.HasValue || visual.LastActive.Value != isActive)
            {
                DrawDoorCircle(visual.Circle, isActive);
                visual.LastActive = isActive;
            }
            visual.Circle.visible = true;
        }
    }

    private void RefreshDoorVisuals(NetNode? net)
    {
        if (_doorVisuals.Count == 0)
        {
            _doorHold = DoorHold.None;
            _doorVisualRefreshDirty = false;
            return;
        }

        // A claim or a save can settle without changing the ready counts.
        var hold = _localPressed && _localInsideCircle && !string.IsNullOrEmpty(_localDoorKey) &&
            _transitionDoorKey != _localDoorKey && net is { IsAlive: true }
            ? TwinCells.Modes.SharedLoot.SharedLootRun.DoorStatus(net,
                AreAllPlayersReadyForDoor(_localDoorKey, net), _bossRushGateDoorKey == _localDoorKey)
            : DoorHold.None;
        if (!_doorVisualRefreshDirty && hold == _doorHold)
            return;
        _doorHold = hold;

        if (net != null && net.IsAlive)
            EnsureReadyStateCache(net);

        var expected = net != null && net.IsAlive ? _cachedExpectedPlayerCount : System.Math.Max(1, _activePlayerIds.Count);

        foreach (var visual in _doorVisuals.Values)
        {
            UpdateDoorVisual(visual);
            UpdateDoorCounterVisual(visual, expected);
        }

        _doorVisualRefreshDirty = false;
    }

    private void UpdateDoorCounterVisual(DoorVisual visual, int expected)
    {
        var counter = visual.Counter;
        if (counter == null)
            return;

        _readyPlayerCounts.TryGetValue(visual.DoorKey, out var ready);
        var hold = visual.DoorKey == _localDoorKey ? _doorHold : DoorHold.None;
        if (visual.LastReadyCount != ready || visual.LastExpectedCount != expected || visual.LastHold != hold)
        {
            var label = BuildCounterLabel(ready, expected);
            if (hold != DoorHold.None)
                label += DoorHint(hold, TwinCells.UI.GameLanguage.IsRussian());
            counter.set_text(label.AsHaxeString());
            visual.LastReadyCount = ready;
            visual.LastExpectedCount = expected;
            visual.LastHold = hold;
            visual.LastTextWidth = SafeRead(() => counter.textWidth, label.Length * 10);
            var textWidth = visual.LastTextWidth > 0 ? visual.LastTextWidth : label.Length * 10;
            counter.x = -(textWidth * counter.scaleX) * 0.5;
        }

        counter.visible = true;
    }

    private static string DoorHint(DoorHold hold, bool russian) => hold switch
    {
        DoorHold.Partner => russian ? " - Ждём напарника" : " - Waiting for partner",
        DoorHold.Claim => russian ? " - Выдача добычи" : " - Resolving claim",
        DoorHold.Save => russian ? " - Сохранение" : " - Saving",
        DoorHold.Launch => russian ? " - Ждём запуска" : " - Waiting for launch",
        _ => string.Empty
    };

    private static string BuildCounterLabel(int ready, int expected)
    {
        if (ready < 0)
            ready = 0;
        if (expected < 1)
            expected = 1;
        if (ready > expected)
            ready = expected;
        return string.Create(CultureInfo.InvariantCulture, $"{ready}/{expected}");
    }

    private static void DrawDoorCircle(Graphics circle, bool active)
    {
        if (circle == null)
            return;

        try
        {
            Graphics g = circle;
            g.clear();
            int color = CircleColor;
            double alpha = active ? CircleAlphaActive : CircleAlphaIdle;
            g.beginFill(Ref<int>.From(ref color), Ref<double>.From(ref alpha));
            g.drawCircle(0.0, 0.0, ExitCircleRadiusPx, Ref<int>.Null);
            g.endFill();
        }
        catch
        {
        }
    }

    private void EnsureExitTargetCandidates(Level? level)
    {
        if (level == null || level.entities == null)
        {
            _exitTargetCandidates.Clear();
            _exitTargetsByDoorKey.Clear();
            _exitCandidatesLevel = null;
            InvalidateNearestExitCache();
            return;
        }

        if (ReferenceEquals(_exitCandidatesLevel, level))
            return;

        _exitCandidatesLevel = level;
        _exitTargetCandidates.Clear();
        _exitTargetsByDoorKey.Clear();
        var entities = level.entities;
        for (int i = 0; i < entities.length; i++)
        {
            var e = entities.getDyn(i) as Entity;
            if (IsSupportedExitTarget(e))
            {
                _exitTargetCandidates.Add(e);
                IndexExitTargetCandidate(e);
            }
        }
        _exitTargetCandidatesVersion++;
        InvalidateNearestExitCache();
        _exitPointerDirty = true;
    }

    private void TryTrackExitTargetCandidate(Level? level, Entity? entity)
    {
        if (!ReferenceEquals(_exitCandidatesLevel, level) || !IsSupportedExitTarget(entity))
            return;

        if (_exitTargetCandidates.Contains(entity))
            return;

        _exitTargetCandidates.Add(entity);
        IndexExitTargetCandidate(entity);
        _exitTargetCandidatesVersion++;
        InvalidateNearestExitCache();
        _exitPointerDirty = true;
    }

    private void TryUntrackExitTargetCandidate(Level? level, Entity? entity)
    {
        if (!ReferenceEquals(_exitCandidatesLevel, level) || entity == null)
            return;

        var removed = false;
        for (int i = _exitTargetCandidates.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_exitTargetCandidates[i], entity))
            {
                UnindexExitTargetCandidate(entity);
                _exitTargetCandidates.RemoveAt(i);
                removed = true;
            }
        }

        if (removed)
        {
            _exitTargetCandidatesVersion++;
            InvalidateNearestExitCache();
            _exitPointerDirty = true;
        }
    }

    private static bool IsTrackedExitTargetCandidate(Level level, Entity? entity)
    {
        if (!IsSupportedExitTarget(entity))
            return false;
        if (!ReferenceEquals(entity!._level, level))
            return false;
        try { return !entity.destroyed; }
        catch { return true; }
    }

    private Entity? FindNearestExitTarget(Hero hero, Level? level, out bool insideCircle)
    {
        insideCircle = false;
        if (hero == null || level == null)
            return null;

        EnsureExitTargetCandidates(level);
        if (TryGetCachedNearestExitTarget(hero, level, out var cachedTarget, out insideCircle))
            return cachedTarget;

        var heroX = GetEntityX(hero);
        var heroY = GetEntityY(hero);

        Entity? best = null;
        var bestDistSq = double.MaxValue;
        var removedCandidates = 0;
        for (int i = _exitTargetCandidates.Count - 1; i >= 0; i--)
        {
            var target = _exitTargetCandidates[i];
            if (!IsTrackedExitTargetCandidate(level, target))
            {
                UnindexExitTargetCandidate(target);
                _exitTargetCandidates.RemoveAt(i);
                removedCandidates++;
                continue;
            }

            if (!IsAvailableExitTarget(target))
                continue;

            var dx = GetEntityX(target!) - heroX;
            var dy = GetEntityY(target!) - heroY;
            var distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = target;
            }
        }

        if (best == null)
        {
            if (removedCandidates > 0)
                HandleRemovedExitTargetCandidates();
            CacheNearestExitTarget(level, hero, null, false);
            return null;
        }

        if (removedCandidates > 0)
            HandleRemovedExitTargetCandidates();
        insideCircle = bestDistSq <= ExitCircleRadiusPx * ExitCircleRadiusPx;
        CacheNearestExitTarget(level, hero, best, insideCircle);
        return best;
    }

    private static bool IsEntityInsideExitCircle(Entity entity, Entity target)
    {
        if (entity == null || target == null)
            return false;

        var dx = GetEntityX(entity) - GetEntityX(target);
        var dy = GetEntityY(entity) - GetEntityY(target);
        var distSq = dx * dx + dy * dy;
        return distSq <= ExitCircleRadiusPx * ExitCircleRadiusPx;
    }

    private void UpdateExitPointer(NetNode net)
    {
        if (_exitPointer != null && SafeRead(() => _exitPointer.destroyed, true))
        {
            _exitPointer = null;
            _exitPointerDoorKey = string.Empty;
            _exitPointerDirty = true;
        }

        if (!_exitPointerDirty && _exitPointer != null)
            return;

        var watchedDoor = ResolveWatchedDoorKey(net);
        if (string.IsNullOrWhiteSpace(watchedDoor))
        {
            ClearExitPointer();
            _exitPointerDirty = false;
            return;
        }

        if (net == null || !net.IsAlive || AreAllPlayersReadyForDoor(watchedDoor, net))
        {
            ClearExitPointer();
            _exitPointerDirty = false;
            return;
        }

        if (_exitPointer != null &&
            !SafeRead(() => _exitPointer.destroyed, true) &&
            string.Equals(_exitPointerDoorKey, watchedDoor, StringComparison.Ordinal))
        {
            _exitPointerDirty = false;
            return;
        }

        var level = ModEntry.me?._level ?? _lastLevel;
        var door = FindExitTargetByDoorKey(level, watchedDoor);
        if (door == null)
        {
            ClearExitPointer();
            _exitPointerDirty = false;
            return;
        }

        if (_exitPointer != null && !SafeRead(() => _exitPointer.destroyed, true))
        {
            _exitPointer.e = door;
            _exitPointerDoorKey = watchedDoor;
            _exitPointerDirty = false;
            return;
        }

        try
        {
            _exitPointer = new Pointer(door, "".AsHaxeString(), 99999.0, MarkerColor);
            _exitPointerDoorKey = watchedDoor;
            PointerFxHelper.SuppressPointerFx(_exitPointer, PointerFxSuppressionKey);
        }
        catch
        {
            _exitPointer = null;
            _exitPointerDoorKey = string.Empty;
        }
        finally
        {
            _exitPointerDirty = false;
        }
    }

    private string ResolveWatchedDoorKey(NetNode? net)
    {
        if (!_watchedDoorCacheDirty)
            return _cachedWatchedDoorKey;

        if (net != null && net.IsAlive)
            EnsureReadyStateCache(net);

        var watchedDoor = string.Empty;
        if (_localPressed && _localInsideCircle && !string.IsNullOrWhiteSpace(_localDoorKey))
        {
            watchedDoor = _localDoorKey;
        }
        else
        {
            var localId = net?.id ?? 0;
            foreach (var pair in _playerStates)
            {
                var state = pair.Value;
                if (!state.Pressed || !state.InsideCircle)
                    continue;
                if (string.IsNullOrWhiteSpace(state.DoorKey))
                    continue;
                if (state.UserId > 0 && IsPlayerDownedForExit(state.UserId, localId))
                    continue;

                watchedDoor = state.DoorKey;
                break;
            }
        }

        _cachedWatchedDoorKey = watchedDoor;
        _watchedDoorCacheDirty = false;
        return watchedDoor;
    }

    private void ClearExitPointer()
    {
        if (_exitPointer == null)
            return;

        try
        {
            _exitPointer.destroy();
        }
        catch
        {
        }
        finally
        {
            _exitPointer = null;
            _exitPointerDoorKey = string.Empty;
        }
    }

    private void PruneDoorVisuals(Level? currentLevel)
    {
        if (_doorVisuals.Count == 0)
            return;

        _staleDoorVisualKeys.Clear();
        foreach (var pair in _doorVisuals)
        {
            var door = pair.Value.Door;
            var remove = door == null || currentLevel == null;
            if (!remove && door != null)
            {
                try
                {
                    remove = !ReferenceEquals(door._level, currentLevel) || door.destroyed ||
                        door.cx != pair.Key.Cx || door.cy != pair.Key.Cy;
                }
                catch { remove = true; }
            }

            if (!remove)
                continue;

            _staleDoorVisualKeys.Add(pair.Key);
        }

        if (_staleDoorVisualKeys.Count == 0)
            return;

        for (int i = 0; i < _staleDoorVisualKeys.Count; i++)
            RemoveDoorVisual(_staleDoorVisualKeys[i]);

        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
    }

    private void RemoveDoorVisual((int Cx, int Cy) key)
    {
        if (!_doorVisuals.TryGetValue(key, out var visual))
            return;

        try { visual.Circle?.remove(); } catch { }
        try { visual.Counter?.remove(); } catch { }
        _doorVisuals.Remove(key);
        _doorVisualRefreshDirty = true;
    }

    private void ResetLevelState(Level? newLevel)
    {
        LobbySession.ReleaseUnusedBossRushDoor();
        _lastLevel = newLevel;
        _exitCandidatesLevel = null;
        _exitTargetCandidates.Clear();
        _exitTargetsByDoorKey.Clear();
        _exitTargetCandidatesVersion = 0;
        InvalidateNearestExitCache();
        _localDoorKey = string.Empty;
        _localDoorCx = 0;
        _localDoorCy = 0;
        _localPressed = false;
        _localInsideCircle = false;
        _localDoorOutOfGame = true;
        _localDoorOnScreen = false;
        _lastLocalStateSendTick = 0;
        _hasLastSentState = false;
        _lastSentDoorCx = 0;
        _lastSentDoorCy = 0;
        _lastSentStateFlags = 0;
        _transitionDoorKey = string.Empty;
        if (_bossSelectorDoor != null && LobbySession.GuestChoosingBosses) LobbySession.FinishBossSelector();
        _bossSelectorDoor = null;
        // Start a fresh interval so the first press in the next biome cannot trigger an early ready retry.
        _clientAwaitingCommitSinceTicks = 0;
        _exitStallDoorKey = string.Empty;
        _exitStallStartedTicks = 0;
        _nextExitStallLogTicks = 0;
        ResetDownedFollow();
        _readyStateCacheDirty = true;
        _watchedDoorCacheDirty = true;
        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
        _cachedExpectedPlayerCount = 1;
        _cachedWatchedDoorKey = string.Empty;
        _hasCachedDownedSignature = false;
        _cachedDownedSignature = 0;
        _exitPointerDoorKey = string.Empty;

        _staleDoorVisualKeys.Clear();
        foreach (var key in _doorVisuals.Keys)
            _staleDoorVisualKeys.Add(key);
        for (int i = 0; i < _staleDoorVisualKeys.Count; i++)
            RemoveDoorVisual(_staleDoorVisualKeys[i]);

        _playerStates.Clear();
        _activePlayerIds.Clear();
        _activePlayerScratchIds.Clear();
        _readyPlayerCounts.Clear();
        ClearExitPointer();
        ApplyLocalTimerPause(false);
    }

    private void InvalidateNearestExitCache()
    {
        _nearestExitCacheLevel = null;
        _nearestExitCacheHasValue = false;
        _nearestExitCacheHeroX = double.NaN;
        _nearestExitCacheHeroY = double.NaN;
        _nearestExitCacheInsideCircle = false;
        _nearestExitCacheCandidatesVersion = -1;
        _nearestExitCacheTarget = null;
    }

    private bool TryGetCachedNearestExitTarget(Hero hero, Level level, out Entity? target, out bool insideCircle)
    {
        target = null;
        insideCircle = false;
        if (!_nearestExitCacheHasValue ||
            !ReferenceEquals(_nearestExitCacheLevel, level) ||
            _nearestExitCacheCandidatesVersion != _exitTargetCandidatesVersion)
        {
            return false;
        }

        var heroX = GetEntityX(hero);
        var heroY = GetEntityY(hero);
        var dx = heroX - _nearestExitCacheHeroX;
        var dy = heroY - _nearestExitCacheHeroY;
        if (dx * dx + dy * dy > NearestExitCacheReuseDistanceSq)
            return false;

        target = _nearestExitCacheTarget;
        if (target == null)
        {
            insideCircle = _nearestExitCacheInsideCircle;
            return true;
        }
        if (!IsTrackedExitTargetCandidate(level, target) || !IsAvailableExitTarget(target) ||
            target.cx != _localDoorCx || target.cy != _localDoorCy)
        {
            InvalidateNearestExitCache();
            target = null;
            return false;
        }

        insideCircle = IsEntityInsideExitCircle(hero, target);
        _nearestExitCacheInsideCircle = insideCircle;
        return true;
    }

    private void CacheNearestExitTarget(Level level, Hero hero, Entity? target, bool insideCircle)
    {
        _nearestExitCacheLevel = level;
        _nearestExitCacheHasValue = true;
        _nearestExitCacheHeroX = GetEntityX(hero);
        _nearestExitCacheHeroY = GetEntityY(hero);
        _nearestExitCacheInsideCircle = insideCircle;
        _nearestExitCacheCandidatesVersion = _exitTargetCandidatesVersion;
        _nearestExitCacheTarget = target;
    }

    private void ApplyLocalTimerPause(bool paused)
    {
        if (_timerPausedByExit == paused)
            return;

        var game = ModEntry.Instance?.game;
        if (game?.data == null)
            return;

        try
        {
            game.data.stopGameTime = paused;
            _timerPausedByExit = paused;
        }
        catch
        {
        }
    }

    private static double GetEntityX(Entity e)
    {
        if (e == null)
            return 0.0;
        if (e.spr != null)
            return e.spr.x;
        return e.cx * 24.0;
    }

    private static double GetEntityY(Entity e)
    {
        if (e == null)
            return 0.0;
        if (e.spr != null)
            return e.spr.y;
        return e.cy * 24.0;
    }

    private static T SafeRead<T>(Func<T> getter, T fallback)
    {
        try { return getter(); } catch { return fallback; }
    }

    private void MarkExitUiStateDirty()
    {
        _readyStateCacheDirty = true;
        _watchedDoorCacheDirty = true;
        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
    }

    private bool RefreshDownedSignature(int localId)
    {
        unchecked
        {
            var signature = 17;
            foreach (var userId in _activePlayerIds)
            {
                var downed = IsPlayerDownedForExit(userId, localId) ? 1 : 0;
                var combined = (userId * 397) ^ downed;
                signature += combined;
                signature ^= combined;
            }

            if (_hasCachedDownedSignature && signature == _cachedDownedSignature)
                return false;

            _cachedDownedSignature = signature;
            _hasCachedDownedSignature = true;
            InvalidateNearestExitCache();
            return true;
        }
    }

    internal void EnsureReadyStateCache(NetNode net)
    {
        if (!_readyStateCacheDirty)
            return;

        _readyPlayerCounts.Clear();
        foreach (var state in _playerStates.Values)
        {
            if (state.UserId <= 0 || state.InParentRoom)
                continue;
            if (IsPlayerDownedForExit(state.UserId, net.id))
                continue;
            if (!state.Pressed || !state.InsideCircle)
                continue;
            if (string.IsNullOrWhiteSpace(state.DoorKey))
                continue;

            if (_readyPlayerCounts.TryGetValue(state.DoorKey, out var count))
                _readyPlayerCounts[state.DoorKey] = count + 1;
            else
                _readyPlayerCounts[state.DoorKey] = 1;
        }

        _cachedExpectedPlayerCount = ComputeExpectedPlayerCount(net);
        _readyStateCacheDirty = false;
    }

    private string KeyForCell(int cx, int cy)
    {
        if (cx == _localDoorCx && cy == _localDoorCy && !string.IsNullOrEmpty(_localDoorKey))
            return _localDoorKey;
        return _doorVisuals.TryGetValue((cx, cy), out var visual) ? visual.DoorKey : BuildDoorKey(cx, cy);
    }

    private bool ApplyNearestExitSelection(Entity? nearestTarget, bool insideCircle)
    {
        var newDoorCx = nearestTarget?.cx ?? 0;
        var newDoorCy = nearestTarget?.cy ?? 0;
        var newDoorKey = nearestTarget != null ? KeyForCell(newDoorCx, newDoorCy) : string.Empty;
        var newDoorOutOfGame = nearestTarget == null;
        var newDoorOnScreen = false;
        if (nearestTarget != null)
        {
            try { newDoorOutOfGame = nearestTarget.isOutOfGame; } catch { }
            try { newDoorOnScreen = nearestTarget.isOnScreen; } catch { }
        }
        var newInsideCircle = nearestTarget != null && insideCircle;

        if (string.Equals(_localDoorKey, newDoorKey, StringComparison.Ordinal) &&
            _localDoorCx == newDoorCx &&
            _localDoorCy == newDoorCy &&
            _localDoorOutOfGame == newDoorOutOfGame &&
            _localDoorOnScreen == newDoorOnScreen &&
            _localInsideCircle == newInsideCircle)
        {
            return false;
        }

        _localDoorKey = newDoorKey;
        _localDoorCx = newDoorCx;
        _localDoorCy = newDoorCy;
        _localDoorOutOfGame = newDoorOutOfGame;
        _localDoorOnScreen = newDoorOnScreen;
        _localInsideCircle = newInsideCircle;
        return true;
    }

    private static bool ApplyPlayerState(
        PlayerExitState trackedState,
        string doorKey,
        int doorCx,
        int doorCy,
        bool pressed,
        bool insideCircle,
        bool isOutOfGame,
        bool isOnScreen)
    {
        if (trackedState == null)
            return false;

        var changed =
            !string.Equals(trackedState.DoorKey, doorKey, StringComparison.Ordinal) ||
            trackedState.DoorCx != doorCx ||
            trackedState.DoorCy != doorCy ||
            trackedState.Pressed != pressed ||
            trackedState.InsideCircle != insideCircle ||
            trackedState.IsOutOfGame != isOutOfGame ||
            trackedState.IsOnScreen != isOnScreen;

        trackedState.DoorKey = doorKey;
        trackedState.DoorCx = doorCx;
        trackedState.DoorCy = doorCy;
        trackedState.Pressed = pressed;
        trackedState.InsideCircle = insideCircle;
        trackedState.IsOutOfGame = isOutOfGame;
        trackedState.IsOnScreen = isOnScreen;
        return changed;
    }

    private PlayerExitState GetOrCreatePlayerState(int userId)
    {
        if (!_playerStates.TryGetValue(userId, out var state))
        {
            state = new PlayerExitState
            {
                UserId = userId
            };
            _playerStates[userId] = state;
        }

        return state;
    }

    private byte BuildLocalStateFlags()
    {
        byte flags = 0;
        if (_localPressed)
            flags |= 1;
        if (_localInsideCircle)
            flags |= 2;
        if (_localDoorOutOfGame)
            flags |= 4;
        if (_localDoorOnScreen)
            flags |= 8;
        return flags;
    }

    private void IndexExitTargetCandidate(Entity? entity)
    {
        if (!IsSupportedExitTarget(entity))
            return;

        var key = BuildDoorKey(entity!.cx, entity.cy);
        _exitTargetsByDoorKey[key] = entity;
    }

    private void UnindexExitTargetCandidate(Entity? entity)
    {
        if (!IsSupportedExitTarget(entity))
            return;

        var key = BuildDoorKey(entity!.cx, entity.cy);
        if (_exitTargetsByDoorKey.TryGetValue(key, out var indexed) && ReferenceEquals(indexed, entity))
            _exitTargetsByDoorKey.Remove(key);
    }

    private void HandleRemovedExitTargetCandidates()
    {
        _exitTargetCandidatesVersion++;
        InvalidateNearestExitCache();
        _watchedDoorCacheDirty = true;
        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
    }

}
