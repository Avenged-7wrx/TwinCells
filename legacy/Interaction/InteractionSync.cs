using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.PortableCore;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace DeadCellsMultiplayerMod.Interaction;

public partial class InteractionSync :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnHeroUpdate
{
    private const double PosTolerance = 1.0;

    private const double PlatePosTolerance = 8.0;

    private const double ChestPosTolerance = 16.0;

    private const double DoorPosTolerance = 16.0;

    private const double TeleportPosTolerance = 48.0;

    private const double SwitchBossRunePosTolerance = 32.0;

    private const double ElevatorPosTolerance = 48.0;

    private const double PortalPosTolerance = 48.0;

    private const double TileSizePx = 24.0;

    private const double DoorProximityRadiusPx = 100.0;

    private static readonly double DoorProximityRadiusSq = DoorProximityRadiusPx * DoorProximityRadiusPx;

    private const int DoorCloseDelayMs = 250;

    private const int DoorStateHeartbeatMs = 2000;

    private readonly ILogger _log;

    // A sublevel can suspend its parent without disposing it. Native init/open
    // can also run before the first hero tick, so writers use the actor's owner.
    private sealed class LevelLatches
    {
        internal readonly HashSet<Door> Open = new(ReferenceEqualityComparer.Instance);
        internal readonly Dictionary<Door, bool> AutoClose = new(ReferenceEqualityComparer.Instance);
        internal readonly Dictionary<Door, (double X, double Y)> Anchors = new(ReferenceEqualityComparer.Instance);
        internal readonly HashSet<VineLadder> Ladders = new(ReferenceEqualityComparer.Instance);
        internal readonly HashSet<Teleport> Teleports = new(ReferenceEqualityComparer.Instance);
        internal readonly Dictionary<TriggeredDoor, ScriptedDoor> Scripted = new(ReferenceEqualityComparer.Instance);
        // The plates that the partner stepped on.
        internal readonly HashSet<PressurePlate> PartnerPlates = new(ReferenceEqualityComparer.Instance);
        // The hero cell of every blow that broke a floor here, whoever struck it.
        internal readonly HashSet<(int X, int Y)> BrokenFloors = new();
    }

    private readonly Dictionary<Level, LevelLatches> _latches = new(ReferenceEqualityComparer.Instance);
    private NetNode? _interactionConnection;
    private HashSet<Door> _openedDoors = new(ReferenceEqualityComparer.Instance);

    private readonly List<Door> _scratchDoorsToRemove = new();

    private readonly List<Door> _scratchDoorsToClose = new();

    private readonly HashSet<Elevator> _scratchAppliedElevators = new();

    private static readonly PropertyInfo? LevelTriggersProperty = typeof(Level).GetProperty("triggers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly FieldInfo? LevelTriggersField = typeof(Level).GetField("triggers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly LevelInteractionCache CachedInteractionLevelData = new();

    private static Level? _cachedInteractionLevel;

    private const int FixtureRepairMs = 2000;
    private static long _fixtureRevision;
    private static long _cachedFixtureRevision;
    private static long _fixtureScanMs;

    private static int _cachedInteractionTriggerCount = -1;

    private bool _applyingRemoteDoorEvents;

    private bool _applyingRemoteChestEvents;

    private bool _applyingRemotePressurePlateEvents;

    /// <summary>
    /// Generated GameProxy builds do not expose Hook_Button/Hook_ATSwitch consistently. Track each
    /// button's activation edge from the hero update instead, which keeps this compatible with the
    /// proxy shipped by the current DCCM/game build.
    /// </summary>
    private readonly Dictionary<dc.en.inter.button.Button, bool> _buttonActivationState = new();

    private bool _applyingRemoteVineLadderEvents;

    private bool _applyingRemoteTeleportEvents;

    private bool _applyingRemoteBreakableGroundEvents;

    private bool _applyingRemotePortalEvents;

    private bool _applyingRemoteElevatorEvents;

    private bool _applyingRemoteElevatorStateEvents;

    /// <summary>Throttle elevator activation pulses — onStep can fire every frame while riding.</summary>
    private readonly Dictionary<Elevator, long> _elevatorLastInterSendTickMs = new();

    private readonly Dictionary<(Elevator Elevator, int UserId), long> _elevatorLastAppliedSequence = new();
    private readonly Dictionary<(Elevator Elevator, int UserId), long> _elevatorLastStateSequence = new();

    /// <summary>
    /// Keyed on Entity rather than PressurePlate: the same INTERPLATE pulse now also carries button
    /// activations, and a button is a different Interactive subclass.
    /// </summary>
    private readonly Dictionary<(Entity Activator, int UserId), long> _pressurePlateLastAppliedSequence = new();

    private readonly Dictionary<Door, string> _lastAuthoritativeDoorState = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<Door, long> _lastDoorStateSentTickMs = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Door> _dirtyDoors = new(ReferenceEqualityComparer.Instance);
    private int _doorCursor;
    private string? _doorRoom;
    private int _doorToken;
    private int _doorPeers;
    private int _activeButtonCount;

    private Level? _interactionRuntimeLevel;

    private long _nextElevatorSequence;

    private long _nextPressurePlateSequence;

    private NetNode? _sequenceConnection;

    private void UseSequenceConnection(NetNode? net)
    {
        if (ReferenceEquals(_sequenceConnection, net)) return;
        _sequenceConnection = net;
        _elevatorLastAppliedSequence.Clear();
        _elevatorLastStateSequence.Clear();
        _pressurePlateLastAppliedSequence.Clear();
    }

    public InteractionSync(ModEntry entry)
    {
        _log = entry.Logger;
        _ = WatchChestMapWrites.Value;
        EventSystem.AddReceiver(this);
    }

    // Native layout writers are bracketed below. Managed setters can also change the address
    // or turn a retained sublevel into a second main room without replacing the collection.
    private static readonly Lazy<bool> WatchChestMapWrites = new(() =>
    {
        try
        {
            var changed = new HarmonyLib.HarmonyMethod(typeof(NetNode), nameof(NetNode.InvalidateChestLayout));
            var harmony = new HarmonyLib.Harmony("TwinCells.interaction.level-map");
            foreach (var property in new[] { typeof(Level).GetProperty(nameof(Level.map)),
                typeof(Level).GetProperty(nameof(Level.isSubLevel)), typeof(Level).GetProperty(nameof(Level.isSecret)),
                typeof(dc.level.LevelMap).GetProperty(nameof(dc.level.LevelMap.id)) })
                harmony.Patch(property!.GetSetMethod(true)!, postfix: changed);
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[InteractionSync] Using live retained maps for chest routing");
            return false;
        }
    });

    internal static bool ChestMapWritesObserved => WatchChestMapWrites.IsValueCreated && WatchChestMapWrites.Value;

    void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
    {
        entry.Logger.Information("\x1b[32m[[InteractionSync] Initializing InteractionSync...]\x1b[0m ");

        // Same native events as LevelExitSync and MonsterSynchronization.
        Hook_Level.registerEntity += RegisterFixture;
        Hook_Level.unregisterEntity += UnregisterFixture;
        Hook_Door.init += Hook_Door_init;
        Hook_Door.open += Hook_Door_open;
        Hook_Door.close += Hook_Door_close;
        Hook_Door.onDamage += Hook_Door_onDamage;
        Hook_Door.onDie += Hook_Door_onDie;
        // These existing story hooks also cover scripts which write _closed directly.
        Hook_Door.unserialize += (orig, door, data) =>
        {
            orig(door, data);
            DoorChanged(door._level, door);
        };
        dc.en.inter.door.Hook_BossDoor.closeAndLock += (orig, door, complete) =>
        {
            orig(door, complete);
            DoorChanged(door._level, door);
        };
        dc.en.inter.door.Hook_BossDoor.openAndUnlock += (orig, door, duration) =>
        {
            orig(door, duration);
            DoorChanged(door._level, door);
        };
        Hook_Elevator.onStep += ObserveElevatorStep;
        Hook_PressurePlate.trigger += ObservePlateTrigger;
        // Button/ATSwitch generated hook classes are not present in every GameProxy build. Their
        // activation edges are detected in PollLocalButtonActivations from IOnHeroUpdate instead.
        // Don't hook executeOn - it fires every frame when standing, causing infinite event flood
        Hook_TreasureChest.open += (orig, chest, by) =>
        {
            var level = chest._level;
            Hook_TreasureChest_open(orig, chest, by);
            FixtureChanged(level);
        };
        RegisterChestLayoutHooks();
        Hook_VineLadder.activate += Hook_VineLadder_activate;
        Hook_Teleport.open += Hook_Teleport_open;
        Hook_Portal.show += (orig, portal) =>
        {
            var level = portal._level;
            Hook_Portal_show(orig, portal);
            FixtureChanged(level);
        };
        Hook_Portal.close += (orig, portal) =>
        {
            var level = portal._level;
            Hook_Portal_close(orig, portal);
            FixtureChanged(level);
        };
        Hook_Hero.breakBreakableGround += Hook_Hero_breakBreakableGround;
        Hook_Hero.curse += Hook_Hero_curse;
        Hook_TriggeredDoor.onDistantTrigger += Hook_TriggeredDoor_onDistantTrigger;
        Hook_SwitchBossRune.canBeActivated += Hook_SwitchBossRune_canBeActivated;
        Hook_SwitchBossRune.close += Hook_SwitchBossRune_close;
        Hook_SwitchBossRune.updateCells += (orig, rune, add) =>
        {
            var level = rune._level;
            Hook_SwitchBossRune_updateCells(orig, rune, add);
            FixtureChanged(level);
        };
    }

    private static (double x, double y) GetEntityPixelPos(Entity e)
    {
        try
        {
            var sprite = e?.spr;
            return sprite == null ? (0, 0) : (sprite.x, sprite.y);
        }
        catch
        {
            return (0, 0);
        }
    }

    private void RegisterChestLayoutHooks()
    {
        // These writers can change an already published map without replacing the sublevel array.
        Hook_Level.init += static (orig, level) => { using var edit = new NetNode.ChestLayoutEdit(); orig(level); };
        Hook_Level.onDispose += (orig, level) =>
        {
            using var edit = new NetNode.ChestLayoutEdit();
            try { orig(level); }
            finally { DisposeInteractionLevel(level); }
        };
        Hook_Level.unserializeInit += static (orig, level) => { using var edit = new NetNode.ChestLayoutEdit(); orig(level); };
        Hook_Level.unserialize += static (orig, level, data) => { using var edit = new NetNode.ChestLayoutEdit(); orig(level, data); };
        dc.level.Hook_LevelMap.set_infos += static (orig, map, info) => { using var edit = new NetNode.ChestLayoutEdit(); return orig(map, info); };
        dc.level.Hook_LevelMap.init += static (orig, map) => { using var edit = new NetNode.ChestLayoutEdit(); orig(map); };
        dc.level.Hook_LevelMap.unserializeInit += static (orig, map) => { using var edit = new NetNode.ChestLayoutEdit(); orig(map); };
        dc.level.Hook_LevelMap.unserialize += static (orig, map, data) => { using var edit = new NetNode.ChestLayoutEdit(); orig(map, data); };
        dc.level.Hook_Room.unserialize += ChestRoomUnserialize;
        dc.level.Hook_LevelGen.buildData += static (orig, gen, user, info, seed, plan, random) =>
        {
            using var edit = new NetNode.ChestLayoutEdit();
            return orig(gen, user, info, seed, plan, random);
        };
        dc.level.gen.Hook_MapBuilder.buildMap += static (orig, builder) => { using var edit = new NetNode.ChestLayoutEdit(); return orig(builder); };
        dc.level.gen.mapbuilder.Hook_TumulusMapBuilder.buildMap += static (orig, builder) => { using var edit = new NetNode.ChestLayoutEdit(); return orig(builder); };
    }

    private static void ChestRoomUnserialize(dc.level.Hook_Room.orig_unserialize orig, dc.level.Room room, dc.hxbit.Serializer data)
    {
        using var edit = new NetNode.ChestLayoutEdit();
        orig(room, data);
    }

    private static bool IsFinitePosition(double x, double y)
    {
        return double.IsFinite(x) && double.IsFinite(y);
    }

    private static bool IsInteractionEventForCurrentLevel(string? id, int? branch) =>
        LobbySession.NetRef?.MatchesInteraction(ModEntry.me?._level,id,branch) == true;

    private static T SafeRead<T>(Func<T> fn, T fallback)
    {
        return NativeCall.Read(fn, fallback);
    }

    [ThreadStatic] internal static bool InRemoteHapticAction;
    // In a negotiated session the client sends ACT instead of calling the native activation.
    internal static Action<Elevator, dc.en.Hero>? LocalLiftRequested;
    // A lift this player started itself lands on the floor it left again, because the host refused or stayed silent (NET13 B59).
    internal static Action<Elevator>? LocalLiftCancelled;

    private static void ApplyAndRelease<T>(List<T> events, Action<List<T>> apply)
    {
        bool previous = InRemoteHapticAction;
        InRemoteHapticAction = true;
        try
        {
            apply(events);
        }
        finally
        {
            InRemoteHapticAction = previous;
            NetNode.ReleaseConsumedList(events);
        }
    }

    private static bool IsNetReadyForSend(NetNode? net) =>
        net != null && net.IsAlive && net.id > 0;

    private bool TrySendInteractEvent(Entity entity, Action<double, double> send, string logContext)
    {
        if (!IsNetReadyForSend(LobbySession.NetRef))
            return false;
        try
        {
            var (x, y) = GetEntityPixelPos(entity);
            send(x, y);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] {LogContext} send failed", logContext);
            return false;
        }
    }

    void IOnHeroUpdate.OnHeroUpdate(double dt)
    {
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
        {
            UseInteractionConnection(null);
            return;
        }

        GameDataSync.PumpBossRuneHudRefresh();

        EnsureInteractionRuntimeLevel(ModEntry.me?._level);
        PollLocalButtonActivations(ModEntry.me?._level);

        if (net.TryConsumeInterDoorEvents(out var doorEvents))
            ApplyAndRelease(doorEvents, ApplyRemoteDoorEvents);

        if (net.TryConsumeInterElevatorEvents(out var elevEvents))
            ApplyAndRelease(elevEvents, ApplyRemoteElevatorEvents);

        if (net.TryConsumeInterElevatorStateEvents(out var elevatorStateEvents))
            ApplyAndRelease(elevatorStateEvents, ApplyRemoteElevatorStateEvents);

        if (net.TryConsumeInterPressurePlateEvents(out var plateEvents))
            ApplyAndRelease(plateEvents, ApplyRemotePressurePlateEvents);
        SettleScriptedDoors();

        // Buttons latch once. Use the already polled values, including remote presses,
        // without invoking isActivated again or counting the periodic wire repeats.
        int active = 0;
        foreach (bool pressed in _buttonActivationState.Values)
            if (pressed) active++;
        if (active != _activeButtonCount)
        {
            _activeButtonCount = active;
            FixtureChanged(_interactionRuntimeLevel);
        }

        if (net.TryConsumeInterTreasureChestEvents(out var chestEvents))
            ApplyAndRelease(chestEvents, ApplyRemoteTreasureChestEvents);

        if (net.TryConsumeInterVineLadderEvents(out var vineLadderEvents))
            ApplyAndRelease(vineLadderEvents, ApplyRemoteVineLadderEvents);

        if (net.TryConsumeInterTeleportEvents(out var teleportEvents))
            ApplyAndRelease(teleportEvents, ApplyRemoteTeleportEvents);

        if (net.TryConsumeInterPortalEvents(out var portalEvents))
            ApplyAndRelease(portalEvents, ApplyRemotePortalEvents);

        if (net.IsHost)
        {
            CheckAndCloseDoorsWhenNoOneNearby();
            BroadcastAuthoritativeDoorStates(net);
            // Same cadence, same reasoning as the door broadcast: keep re-asserting the mechanisms
            // that DRIVE those doors so a missed activation packet, a peer that was still loading,
            // or a late joiner all converge instead of staying permanently out of sync.
            BroadcastAuthoritativePersistentInteractions(net);
        }
        else RepeatToReturningHost(net);
        if (net.TryConsumeInterBreakableGroundEvents(out var breakableGroundEvents))
            ApplyAndRelease(breakableGroundEvents, ApplyRemoteBreakableGroundEvents);

        if (net.TryConsumeBossRuneUpdateCells(out var updateCellsEvents))
            ApplyAndRelease(updateCellsEvents, ApplyRemoteBossRuneUpdateCells);
    }

    private void UseInteractionConnection(NetNode? net)
    {
        if (ReferenceEquals(net, _interactionConnection)) return;
        if (_interactionConnection != null)
        {
            foreach (var state in _latches.Values)
                foreach (var (door, original) in state.AutoClose)
                {
                    try { if (!door.destroyed) door.autoClose = original; }
                    catch (Exception ex) { _log.Debug(ex, "[InteractionSync] Door already gone at disconnect"); }
                }
            _latches.Clear();
            _openedDoors.Clear();
            _interactionRuntimeLevel = null;
            ClearRuntimeStateForLevel();
            UseSequenceConnection(null);
        }
        _interactionConnection = net;
    }

    private LevelLatches Latches(Level level, NetNode net)
    {
        UseInteractionConnection(net);
        if (!_latches.TryGetValue(level, out var state))
            _latches.Add(level, state = new());
        return state;
    }

    private void DisposeInteractionLevel(Level level)
    {
        _latches.Remove(level);
        if (ReferenceEquals(level, _interactionRuntimeLevel))
        {
            _interactionRuntimeLevel = null;
            _openedDoors.Clear();
            ClearRuntimeStateForLevel();
        }
        else if (ReferenceEquals(level, _cachedInteractionLevel)) ClearInteractionCache();
    }

    private void EnsureInteractionRuntimeLevel(Level? level)
    {
        var net = LobbySession.NetRef;
        UseInteractionConnection(net);
        if (ReferenceEquals(_interactionRuntimeLevel, level))
            return;

        _interactionRuntimeLevel = level;
        _openedDoors = level != null && net != null ? Latches(level, net).Open : new(ReferenceEqualityComparer.Instance);
        if (level != null && _latches.TryGetValue(level, out var latches))
            foreach (var door in latches.Scripted.Values)
                door.ForgetReport();
        try
        {
            if (level != null) LobbySession.NetRef?.AddressChest(level);
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "[InteractionSync] Chest room is not ready yet");
        }

        ClearRuntimeStateForLevel();
    }

    private void ClearRuntimeStateForLevel()
    {
        _scratchDoorsToRemove.Clear();
        _scratchDoorsToClose.Clear();
        _scratchAppliedElevators.Clear();
        _lastAuthoritativeDoorState.Clear();
        _lastDoorStateSentTickMs.Clear();
        _dirtyDoors.Clear();
        _doorSends.Clear();
        _doorCursor = _doorPeers = 0;
        _doorRoom = null;
        _nextMeetingCheckMs = 0;
        _remoteDoorMutation = false;
        _elevatorLastInterSendTickMs.Clear();
        _liftEnds.Clear();
        _openLiftEnds.Clear();
        _elevatorLastAppliedSequence.Clear();
        _elevatorLastStateSequence.Clear();
        _pressurePlateLastAppliedSequence.Clear();
        _buttonActivationState.Clear();
        _activeButtonCount = 0;
        ClearInteractionCache();
        ClearPersistentInteractionStateForLevel();
    }

    private static void ClearInteractionCache()
    {
        CachedInteractionLevelData.Clear();
        _cachedInteractionLevel = null;
        _cachedInteractionTriggerCount = -1;
    }

}
