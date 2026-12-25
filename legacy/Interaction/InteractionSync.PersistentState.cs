using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.pr;

// Read the sticky ZROOM markers without consuming snapshots or waiting on the reader.
// The host can stay in the same room while a peer leaves and comes back.
public sealed partial class NetNode
{
    internal int InteractionPeers(string levelId, int token, int previous)
    {
        if (!Monitor.TryEnter(_sync)) return previous;
        try
        {
            int mask = 0;
            for (int n = -1; n < ClientIds.Length; n++)
            {
                int id = n < 0 ? 1 : ClientIds[n]; // 1 is the host, seen from a guest
                if (_remotes.TryGetValue(id, out var peer) && peer.HasRoom &&
                    peer.RoomId == token && peer.RoomLevelId == levelId &&
                    (peer.AnnouncedLevelId == null || peer.AnnouncedLevelId == levelId))
                    mask |= 1 << id;
            }
            return mask;
        }
        finally { Monitor.Exit(_sync); }
    }
}

namespace DeadCellsMultiplayerMod.Interaction
{

/// <summary>
/// Host-authoritative convergence for latching world mechanisms.
/// </summary>
/// <remarks>
/// Buttons, vine ladders and teleports were synchronized as ONE-SHOT EVENTS: the activating peer
/// sent a single packet and the other side applied it if — and only if — that packet happened to
/// arrive while the receiver was already in the same level with its entities built. Anything that
/// broke that single delivery lost the state permanently:
///   * the receiver was still loading, so <c>IsInteractionEventForCurrentLevel</c> rejected it;
///   * the entity lookup ran before the level cache contained the fixture;
///   * the player joined afterwards and was never told at all.
/// The visible result is the reported regression: one player opens a switch door and it stays shut
/// for the other, forever, with no way to retry.
///
/// Doors already solved this with <see cref="BroadcastAuthoritativeDoorStates"/> — a host-owned
/// periodic re-publish of the RESULTING state rather than the triggering event. This file extends
/// that same proven mechanism to the mechanisms that drive those doors, instead of adding a second
/// interaction protocol: it reuses the existing INTERPLATE / INTERTELEPORT / INTERVINELADDER
/// channels and the existing apply paths, and simply keeps re-asserting the latched state until
/// every peer agrees. Convergence therefore also covers late join for free — a client that loads
/// two minutes into a level receives the current state on the next heartbeat.
///
/// Only LATCHING mechanisms are re-asserted. Momentary ones (a pressure plate held down by weight)
/// are deliberately excluded: re-triggering those every heartbeat would re-run their effect. A plate
/// that works only once is a latch too. The doors of a plate are in InteractionSync.ScriptedDoors.cs.
///
/// The host drops what a guest does while the two are in different rooms, and only the host repeats.
/// So a guest says his own changes once more when the host's room marker shows that they met again.
/// </remarks>
public partial class InteractionSync
{
    // Identity for every collection here is the live game object, so reference equality is used
    // explicitly rather than relying on whatever Equals/GetHashCode the generated Haxe proxy
    // happens to expose. This matches how the mob registry keys its own per-entity tables.

    /// <summary>
    /// Idempotency window for latched mechanisms.
    /// </summary>
    /// <remarks>
    /// VineLadder.activate() and Teleport.open() are not guarded natively, so a heartbeat would
    /// re-run the activation and its FX every beat. This is a TIME window rather than a
    /// once-per-level claim on purpose: nothing on the wire distinguishes a heartbeat repeat from a
    /// genuine second activation, and a permanent claim would silently swallow the latter. The
    /// window only has to exceed the heartbeat period to suppress the repeats.
    /// </remarks>
    private readonly Dictionary<Entity, long> _lastPersistentInteractionApplyTickMs =
        new(ReferenceEqualityComparer.Instance);

    private const int PersistentInteractionRetriggerGuardMs = DoorStateHeartbeatMs + 1000;

    private long _lastPersistentInteractionHeartbeatMs;

    /// <summary>Guards momentary pressure plates against heartbeat-induced repeat triggering.</summary>
    private readonly Dictionary<PressurePlate, long> _lastRemotePlateTriggerTickMs =
        new(ReferenceEqualityComparer.Instance);

    private const int RemotePlateRetriggerGuardMs = 1000;

    private void ClearPersistentInteractionStateForLevel()
    {
        _lastPersistentInteractionApplyTickMs.Clear();
        _lastRemotePlateTriggerTickMs.Clear();
        _lastPersistentInteractionHeartbeatMs = 0;
    }

    private void RememberHostLatchedVineLadder(VineLadder? vineLadder)
    {
        if (vineLadder == null)
            return;
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
            return;
        if (vineLadder._level is { } level && Latches(level, net).Ladders.Add(vineLadder))
            FixtureChanged(level);
    }

    private void RememberHostLatchedTeleport(Teleport? teleport)
    {
        if (teleport == null)
            return;
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
            return;
        if (teleport._level is { } level && Latches(level, net).Teleports.Add(teleport))
            FixtureChanged(level);
    }

    /// <summary>
    /// True when a latched mechanism may be applied now; false while inside the repeat-suppression
    /// window that filters out the host's state heartbeat.
    /// </summary>
    private bool TryClaimPersistentInteractionApply(Entity? entity)
    {
        if (entity == null)
            return false;

        var now = System.Environment.TickCount64;
        // Slide on every observation. Only a gap in the heartbeat permits another activation.
        var repeat = _lastPersistentInteractionApplyTickMs.TryGetValue(entity, out var last) &&
                     now - last < PersistentInteractionRetriggerGuardMs;
        _lastPersistentInteractionApplyTickMs[entity] = now;
        return !repeat;
    }

    /// <summary>
    /// Host: re-assert every latched mechanism's current state on the existing interaction channels.
    /// Runs on the same cadence as the door state broadcast.
    /// </summary>
    private void BroadcastAuthoritativePersistentInteractions(NetNode net)
    {
        if (!net.IsHost || !IsNetReadyForSend(net))
            return;

        var level = ModEntry.me?._level;
        if (level == null)
            return;

        var now = System.Environment.TickCount64;
        if (_lastPersistentInteractionHeartbeatMs != 0 &&
            now - _lastPersistentInteractionHeartbeatMs < DoorStateHeartbeatMs)
        {
            return;
        }
        var room = net.AddressInteraction(level);
        if (room.Wire == null)
            return;
        _lastPersistentInteractionHeartbeatMs = now;

        var cache = GetInteractionCache(level);
        BroadcastLatchedButtons(net, level, cache.Buttons, room);
        BroadcastLatchedButtons(net, level, cache.TriggerButtons, room);
        BroadcastSpentPlates(net, level, cache.PressurePlates, room);
        BroadcastLatchedVineLadders(net, level, room);
        BroadcastLatchedTeleports(net, level, room);
        BroadcastShownPortals(net, level, cache.Portals, room);
    }

    private const int MeetingCheckMs = 100;
    private long _nextMeetingCheckMs;

    /// <summary>
    /// Guest: once the host is in this room, repeat the switches, plates, ladders, teleporters, portals, doors and
    /// broken floors of this PC. The host skips whatever has already happened on his side.
    /// </summary>
    private void RepeatToReturningHost(NetNode net)
    {
        var now = System.Environment.TickCount64;
        if (now < _nextMeetingCheckMs || ModEntry.me?._level is not { } level || !IsNetReadyForSend(net))
            return;
        _nextMeetingCheckMs = now + MeetingCheckMs;

        var room = net.AddressInteraction(level);
        if (room.Wire == null)
        {
            _doorRoom = null;
            return;
        }
        if (_doorRoom != room.Wire)
        {
            _doorRoom = room.Wire;
            _doorToken = CoopBranchVisibilityPatch.TokenFor(level, out _);
            _doorPeers = 0;
        }

        // Bit 1 is the host.
        int here = net.InteractionPeers(BranchMapIdentity.IdOf(level.map)!, _doorToken, _doorPeers) & 1 << 1;
        bool met = here != 0 && _doorPeers == 0;
        _doorPeers = here;
        if (met) RepeatLocalChanges(net, level, room);
    }

    private void RepeatLocalChanges(NetNode net, Level level, InteractionRoom room)
    {
        var cache = GetInteractionCache(level);
        BroadcastLatchedButtons(net, level, cache.Buttons, room);
        BroadcastLatchedButtons(net, level, cache.TriggerButtons, room);
        BroadcastSpentPlates(net, level, cache.PressurePlates, room);
        BroadcastLatchedVineLadders(net, level, room);
        BroadcastLatchedTeleports(net, level, room);
        BroadcastShownPortals(net, level, cache.Portals, room);
        foreach (var door in cache.Doors)
        {
            try
            {
                if (!ReferenceEquals(door._level, level))
                    continue;
                if (door.broken)
                    TrySendDoorEvent(door, "die");
                else if (door is TriggeredDoor scripted)
                {
                    if (Scripted(level, net, scripted) is { Unconfirmed: true } state)
                        SayScriptedDoor(scripted, state);
                }
                // The host's copy accepts this only from a door without a lock: the bank door and one that can be broken for a
                // curse. The others he opens himself, with his own gold or key.
                else if (!door._closed && (door is BankMoneyCheckDoor || door is MoneyDoor && door._breakable))
                    TrySendDoorEvent(door, "open");
            }
            catch
            {
                // This door is going away. Go on with the others.
            }
        }
        RepeatBrokenFloors(net, level, room);
    }

    /// <summary>
    /// True only when the entity exposes a usable sprite anchor.
    /// </summary>
    /// <remarks>
    /// Every interaction packet identifies its fixture purely by position, and
    /// <see cref="GetEntityPixelPos"/> silently returns (0,0) when the sprite is missing. A one-shot
    /// event built that way is harmless noise, but a HEARTBEAT built that way is a lie repeated
    /// forever: the receiver resolves (0,0) with an 8px tolerance and can bind it to an unrelated
    /// fixture near the level origin. Never heartbeat a fixture we cannot address.
    /// </remarks>
    private static bool HasAddressableAnchor(Entity entity)
    {
        if (entity == null)
            return false;

        return SafeRead(
            () =>
            {
                if (entity.spr == null)
                    return false;
                var x = entity.spr.x;
                var y = entity.spr.y;
                return IsFinitePosition(x, y) && (x != 0.0 || y != 0.0);
            },
            false);
    }

    private void BroadcastLatchedButtons(
        NetNode net,
        Level level,
        IReadOnlyList<dc.en.inter.button.Button> buttons,
        InteractionRoom room)
    {
        for (var i = 0; i < buttons.Count; i++)
        {
            var button = buttons[i];
            if (button == null)
                continue;
            if (!SafeRead(() => ReferenceEquals(button._level, level), false))
                continue;
            if (!SafeRead(() => button.isActivated(), false))
                continue;
            if (!HasAddressableAnchor(button))
                continue;

            // The receiver skips a button that is already activated, so this is inert once the
            // peers agree and only does work while they genuinely disagree.
            TrySendInteractEvent(
                button,
                (x, y) => net.SendInterPressurePlate(net.id, x, y, ++_nextPressurePlateSequence, room),
                "ButtonStateHeartbeat");
        }
    }

    private void BroadcastSpentPlates(NetNode net, Level level, List<PressurePlate> plates, InteractionRoom room)
    {
        for (var i = 0; i < plates.Count; i++)
        {
            var plate = plates[i];
            // The pulley and trap plates only set off a trap. They have no lasting result.
            if (plate == null || plate.GetType() != typeof(PressurePlate) || !IsSpent(plate) || !HasAddressableAnchor(plate))
                continue;
            try
            {
                if (!ReferenceEquals(plate._level, level))
                    continue;
                var (x, y) = GetEntityPixelPos(plate);
                net.SendInterPressurePlate(net.id, x, y, ++_nextPressurePlateSequence, room);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[InteractionSync] Plate state send failed");
            }
        }
    }

    private void BroadcastLatchedVineLadders(NetNode net, Level level, InteractionRoom room)
    {
        if (!_latches.TryGetValue(level, out var state) || state.Ladders.Count == 0)
            return;

        foreach (var vineLadder in state.Ladders)
        {
            if (vineLadder == null)
                continue;
            if (!SafeRead(() => ReferenceEquals(vineLadder._level, level), false))
                continue;
            if (!HasAddressableAnchor(vineLadder))
                continue;

            TrySendInteractEvent(
                vineLadder,
                (x, y) => net.SendInterVineLadder(x, y, room),
                "VineLadderStateHeartbeat");
        }
    }

    private void BroadcastLatchedTeleports(NetNode net, Level level, InteractionRoom room)
    {
        if (!_latches.TryGetValue(level, out var state) || state.Teleports.Count == 0)
            return;

        foreach (var teleport in state.Teleports)
        {
            if (teleport == null)
                continue;
            if (!SafeRead(() => ReferenceEquals(teleport._level, level), false))
                continue;
            if (!HasAddressableAnchor(teleport))
                continue;

            TrySendInteractEvent(
                teleport,
                (x, y) => net.SendInterTeleport(x, y, room),
                "TeleportStateHeartbeat");
        }
    }
}
}
