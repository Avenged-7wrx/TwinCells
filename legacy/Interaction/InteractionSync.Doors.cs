using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace DeadCellsMultiplayerMod.Interaction;

public partial class InteractionSync
{
    private const int DoorProbeBudget = 8;
    private bool _remoteDoorMutation;
    private readonly List<(int Index, string State)> _doorSends = new();
    private bool _replayingDoorDeath;

    private void DoorChanged(Level? level, Door door)
    {
        // A replay can close dozens of doors. State changes don't alter membership,
        // so defer their invalidation until after the last positional lookup. Actual
        // registrations and removals still invalidate immediately.
        if (_applyingRemoteDoorEvents && ReferenceEquals(level, _cachedInteractionLevel))
            _remoteDoorMutation = true;
        else
            FixtureChanged(level);
        if (level != null && ReferenceEquals(level, _interactionRuntimeLevel) && _interactionConnection is { IsHost: true })
            _dirtyDoors.Add(door);
    }

    private void Hook_Door_init(Hook_Door.orig_init orig, Door self)
    {
        orig(self);
        if (self == null)
            return;

        var net = LobbySession.NetRef;
        if (net != null && net.IsAlive && self._level is { } level)
        {
            DoorChanged(level, self);
            var state = Latches(level, net);
            state.Anchors[self] = ComputeDoorStableAnchor(self);
            state.AutoClose.TryAdd(self, SafeRead(() => self.autoClose, false));
            self.autoClose = false;
            if (self is TriggeredDoor scripted)
                state.Scripted[scripted] = new() { BornClosed = scripted._closed, Moved = OpenedByStory(level, scripted) };
        }
    }

    private void Hook_Door_open(Hook_Door.orig_open orig, Door self, int durationMs, int? finalRatio, double? _tween)
    {
        orig(self, durationMs, finalRatio, _tween);
        if (LobbySession.NetRef is { IsAlive: true } net && self._level is { } level)
        {
            DoorChanged(level, self);
            Latches(level, net).Open.Add(self);
        }
        TrySendDoorEvent(self, "open");
    }

    private void Hook_Door_close(Hook_Door.orig_close orig, Door self, Ref<int> delayMs)
    {
        var level = self._level;
        orig(self, delayMs);
        DoorChanged(level, self);
        if (level != null && _latches.TryGetValue(level, out var state)) state.Open.Remove(self);
        TrySendDoorEvent(self, "close");
    }

    private void Hook_Door_onDamage(Hook_Door.orig_onDamage orig, Door self, AttackData a)
    {
        var level = self._level;
        orig(self, a);
        DoorChanged(level, self);
        TrySendDoorEvent(self, "damage");
    }

    private void Hook_Door_onDie(Hook_Door.orig_onDie orig, Door self)
    {
        var level = self._level;
        Mobs.MobsSynchronization.GuestStrikes.SmashDoor(orig, self);
        DoorChanged(level, self);
        if (level != null && _latches.TryGetValue(level, out var state)) state.Open.Remove(self);
        TrySendDoorEvent(self, "die");
    }

    private void TrySendDoorEvent(Door self, string action)
    {
        // The Sanctuary switches flip these doors on every PC. A door line on top would flip or undo that.
        if (_applyingRemoteDoorEvents || self is ATDoor)
            return;
        var net = LobbySession.NetRef;
        if (!IsNetReadyForSend(net))
            return;
        try
        {
            var (x, y) = GetDoorStableAnchor(self);
            var broken = action == "die" || SafeRead(() => self.broken, false);
            net!.SendInterDoor(net.id, x, y, action, broken, net.AddressInteraction(self._level));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Door send failed");
        }
    }

    private (double X, double Y) GetDoorStableAnchor(Door door)
    {
        if (door == null)
            return (0, 0);

        if (door._level is not { } level || LobbySession.NetRef is not { IsAlive: true } net)
            return ComputeDoorStableAnchor(door);
        var anchors = Latches(level, net).Anchors;
        if (anchors.TryGetValue(door, out var anchor))
            return anchor;

        anchor = ComputeDoorStableAnchor(door);
        anchors[door] = anchor;
        return anchor;
    }

    private static bool IsAnyPlayerNearby(Level level, double doorX, double doorY)
    {
        var hero = ModEntry.me;
        if (hero != null && ReferenceEquals(hero._level, level))
        {
            if (!SafeRead(() => hero.destroyed, true) && SafeRead(() => hero.life, 0) > 0)
            {
                var (hx, hy) = GetEntityPixelPos(hero);
                var dx = hx - doorX;
                var dy = hy - doorY;
                if (dx * dx + dy * dy <= DoorProximityRadiusSq)
                    return true;
            }
        }

        for (var i = 0; i < ModEntry.clients.Length; i++)
        {
            var client = ModEntry.clients[i];
            if (client == null)
                continue;
            if (!ReferenceEquals(client._level, level))
                continue;
            if (SafeRead(() => client.destroyed, true) || SafeRead(() => client.life, 0) <= 0)
                continue;

            if (!ModEntry.TryGetGhostLogicalPixelPosition(client, out var cx, out var cy))
                continue;
            var dx = cx - doorX;
            var dy = cy - doorY;
            if (dx * dx + dy * dy <= DoorProximityRadiusSq)
                return true;
        }

        return false;
    }

    private void ApplyDoorDie(Door door)
    {
        _openedDoors.Remove(door);
        if (!SafeRead(() => door.broken, false))
        {
            door.life = 0;
            _replayingDoorDeath = true;
            try { Ghost.KingWeaponHooks.ReplayDoorDeath(door); }
            finally { _replayingDoorDeath = false; }
        }
    }

    // A gold door curses the hero of the PC it breaks on. Only the player who broke it has earned that.
    private void Hook_Hero_curse(Hook_Hero.orig_curse orig, Hero self, int count, dc.String reason, Ref<bool> hidePopup, Ref<bool> useAltSound)
    {
        if (!_replayingDoorDeath) orig(self, count, reason, hidePopup, useAltSound);
    }

    // This player opened the door for himself: a payment, a key, a deal, his own story or a timer. The host repeats the state
    // of his copy after every room change, and a shut one must not undo that. A real "close" still works. The doors with a key
    // or a deal can be open and still locked. Nobody else can open those, so an open one is always this player's.
    private static bool WasOpenedHere(Door door) =>
        !door._closed && (door is TimedDoor or LockedDoor or BankNpcDoor || door is MoneyDoor or BankMoneyCheckDoor && !door.locked);

    private void BroadcastAuthoritativeDoorStates(NetNode net)
    {
        var level = ModEntry.me?._level;
        if (level == null || !net.IsHost || !IsNetReadyForSend(net))
            return;

        var room = net.AddressInteraction(level);
        if (room.Wire == null)
        {
            // Ambiguous while loading. Retry even if the resolved address is unchanged.
            _doorRoom = null;
            return;
        }
        bool entered = _doorRoom != room.Wire;
        if (entered)
        {
            // EnsureInteractionRuntimeLevel already clears the cache on A -> B -> A.
            // A branch can also change in place without replacing the Level object.
            if (_doorRoom != null || _lastAuthoritativeDoorState.Count != 0 ||
                !ReferenceEquals(level, _interactionRuntimeLevel))
                RebuildInteractionCache(level);
            _doorCursor = 0;
            _doorToken = CoopBranchVisibilityPatch.TokenFor(level, out _);
        }
        int peers = net.InteractionPeers(BranchMapIdentity.IdOf(level.map)!, _doorToken, _doorPeers);
        bool replay = entered || (peers & ~_doorPeers) != 0;
        if (replay) _lastPersistentInteractionHeartbeatMs = 0;

        var now = System.Environment.TickCount64;
        var doors = GetInteractionCache(level).Doors;
        int start = _doorCursor < doors.Count ? _doorCursor : 0;
        int budget = DoorProbeBudget;
        _doorSends.Clear();
        for (int n = 0; n < doors.Count; n++)
        {
            int i = (start + n) % doors.Count;
            var door = doors[i];
            if (door == null || door is ATDoor) continue;

            // Only touch managed keys here. A due heartbeat is dirty too: probe it
            // before sending so a script seal cannot be overwritten by a stale open.
            bool known = _lastAuthoritativeDoorState.TryGetValue(door, out var previous);
            bool due = known && previous != "state_closed" && previous != OwnDoorState &&
                       (!_lastDoorStateSentTickMs.TryGetValue(door, out var lastSent) ||
                        now - lastSent >= DoorStateHeartbeatMs);
            if (!replay && known && !due && !_dirtyDoors.Contains(door))
            {
                if (budget == 0) continue;
                budget--;
                _doorCursor = i + 1;
            }
            if (!ReferenceEquals(door._level, level))
                continue;
            string state;
            if (door is not TriggeredDoor scripted)
                state = GetAuthoritativeDoorState(door);
            else if (!IsOwnMatter(level, net, scripted))
                state = door.broken ? "state_broken" : door._closed ? "state_closed" : "state_open";
            else
            {
                _lastAuthoritativeDoorState[door] = OwnDoorState;
                continue;
            }

            if (!replay && state == previous && !due)
                continue;

            _doorSends.Add((i, state));
            if (known && state != previous && !_dirtyDoors.Contains(door))
                FixtureChanged(level);
        }

        // Rotate probes only. Keep the original entity order on the wire, including
        // simultaneous edges and a peer rejoining in the middle of a sweep.
        if (start != 0 && _doorSends.Count > 1) _doorSends.Sort();
        foreach (var (index, state) in _doorSends)
        {
            var door = doors[index];
            var (x, y) = GetDoorStableAnchor(door);
            net.SendInterDoor(net.id, x, y, state, state == "state_broken", room);
            _lastAuthoritativeDoorState[door] = state;
            _lastDoorStateSentTickMs[door] = now;
        }
        _dirtyDoors.Clear();
        _doorPeers = peers;
        _doorRoom = room.Wire;
        if (replay) RepeatBrokenFloors(net, level, room);
    }

    internal string GetAuthoritativeDoorState(Door door)
    {
        try { if (door.broken) return "state_broken"; }
        catch { /* Continue with the remaining native state probes. */ }

        // A locked door is script-controlled (boss arena seals). Never advertise it as open:
        // the stale _openedDoors entry from walking through it earlier otherwise made the 2s
        // heartbeat force the client's sealed door back open for the whole fight.
        if (TryReadBooleanMember(door, LockedMemberNames))
            return "state_closed";

        if (TryReadBooleanMember(door, OpenedMemberNames))
            return "state_open";

        var ratio = TryReadNumericMember(door, RatioMemberNames);
        if (ratio.HasValue)
            return ratio.Value > 0.45 ? "state_open" : "state_closed";

        // Only when no native state is readable at all, fall back to the open-hook cache.
        return _openedDoors.Contains(door) ? "state_open" : "state_closed";
    }

    private long _nextLockedDoorLogTickMs;

    private bool ShouldRejectRemoteDoorOpen(Door door, in InterDoorEvent ev)
    {
        // Script-sealed doors (boss arena locks) must never be reopened by replayed remote
        // events or heartbeats; the local fight script owns them until the encounter ends.
        if (TryReadBooleanMember(door, LockedMemberNames))
        {
            // The host's player can have paid for his copy. Only a closed guest door disagrees.
            if (ev.Action == "state_open" && System.Environment.TickCount64 >= _nextLockedDoorLogTickMs && door._closed &&
                !DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.HasLivingTrackedBoss())
            {
                _nextLockedDoorLogTickMs = System.Environment.TickCount64 + 30000;
                _log.Information("[InteractionSync] state_open rejected: locked, no boss alive type={DoorType} level={Level} x={X} y={Y}",
                    door.GetType().Name, ev.LevelId, ev.X, ev.Y);
            }
            return true;
        }

        return DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.HasLivingTrackedBoss();
    }

    // Per-frame host hot path: the rotating probes and dirty doors use stable member names.
    // Raw Type.GetProperty/GetField would
    // re-run a full metadata scan per door per frame. Member names are fixed literals and the
    // resolved PropertyInfo/FieldInfo are stable for the runtime type, so cache resolution per
    // (Type, name). Not-found names are cached too so missing members are probed only once.
    // Main-thread only (IOnHeroUpdate.OnHeroUpdate).
    private readonly struct DoorMemberResolution
    {
        public readonly PropertyInfo? Property;
        public readonly FieldInfo? Field;

        public DoorMemberResolution(PropertyInfo? property, FieldInfo? field)
        {
            Property = property;
            Field = field;
        }
    }

    private static readonly Dictionary<(System.Type Type, string Name), DoorMemberResolution> s_doorMemberResolutions = new();

    // Fixed literal probe lists for GetAuthoritativeDoorState/ShouldRejectRemoteDoorOpen.
    // Passed to params helpers as pre-built arrays so the per-frame door broadcast does not
    // allocate a fresh params String[] per door per frame.
    private static readonly string[] LockedMemberNames = { "locked", "isLocked" };
    private static readonly string[] OpenedMemberNames = { "opened", "isOpen", "open" };
    private static readonly string[] RatioMemberNames = { "ratio", "openRatio", "openingRatio", "curRatio" };

    private static DoorMemberResolution ResolveDoorMember(System.Type type, string name)
    {
        var key = (type, name);
        if (s_doorMemberResolutions.TryGetValue(key, out var cached))
            return cached;

        PropertyInfo? property = null;
        FieldInfo? field = null;
        try
        {
            property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (property?.CanRead != true)
                property = null;
            field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }
        catch
        {
            // Ignore optional/generated members that cannot be resolved in this game build.
        }

        var resolution = new DoorMemberResolution(property, field);
        s_doorMemberResolutions[key] = resolution;
        return resolution;
    }

    private static double? TryReadNumericMember(object instance, params string[] names)
    {
        if (instance == null)
            return null;

        var type = instance.GetType();
        foreach (var name in names)
        {
            try
            {
                var member = ResolveDoorMember(type, name);
                if (member.Property?.GetValue(instance) is { } pv)
                    return Convert.ToDouble(pv, System.Globalization.CultureInfo.InvariantCulture);

                if (member.Field?.GetValue(instance) is { } fv)
                    return Convert.ToDouble(fv, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                // Ignore optional/generated members that cannot be read in this game build.
            }
        }

        return null;
    }

    internal void ApplyRemoteDoorEvents(List<InterDoorEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        _applyingRemoteDoorEvents = true;
        try
        {
            var net = LobbySession.NetRef;
            var localId = net?.id ?? 0;
            foreach (var ev in events)
            {
                if (ev.UserId == localId)
                    continue;
                if (!IsInteractionEventForCurrentLevel(ev.LevelId, ev.Branch))
                    continue;

                var door = FindDoorByPos(level, ev.X, ev.Y);
                if (door == null || door is ATDoor)
                    continue;

                try
                {
                    if (net != null && door is TriggeredDoor scripted && ev.Action is "state_open" or "state_closed")
                    {
                        HearScriptedDoor(level, net, scripted, ev.Action == "state_closed");
                        continue;
                    }

                    switch (ev.Action)
                    {
                        case "open":
                            if (ShouldRejectRemoteDoorOpen(door, ev))
                                break;
                            door.open(300, null, null);
                            break;
                        case "close":
                            if (SafeRead(() => door.broken, false))
                                break;
                            _openedDoors.Remove(door);
                            try
                            {
                                int delayMs = DoorCloseDelayMs;
                                door.close(Ref<int>.From(ref delayMs));
                            }
                            catch (Exception ex)
                            {
                                _log.Warning(ex, "[InteractionSync] close failed (door may be broken)");
                            }
                            break;
                        case "damage":
                            if (ev.Broken)
                                ApplyDoorDie(door);
                            break;
                        case "die":
                        case "state_broken":
                            ApplyDoorDie(door);
                            break;
                        case "state_open":
                            if (!SafeRead(() => door.broken, false) && !ShouldRejectRemoteDoorOpen(door, ev))
                            {
                                door.open(180, null, null);
                                _openedDoors.Add(door);
                            }
                            break;
                        case "state_closed":
                            if (!SafeRead(() => door.broken, false) && !WasOpenedHere(door))
                            {
                                _openedDoors.Remove(door);
                                int stateDelayMs = 0;
                                door.close(Ref<int>.From(ref stateDelayMs));
                            }
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply door event failed x={X} y={Y} action={Action}", ev.X, ev.Y, ev.Action);
                }
            }
        }
        finally
        {
            _applyingRemoteDoorEvents = false;
            if (_remoteDoorMutation)
            {
                _remoteDoorMutation = false;
                FixtureChanged(level);
            }
        }
    }

    private Door? FindDoorByPos(Level level, double x, double y)
    {
        var byAnchor = FindDoorByStableAnchor(level, x, y);
        if (byAnchor != null)
            return byAnchor;

        // Doors can be attached or proxy-wrapped after the early level cache is created. Refresh
        // once on a miss so elevator cache changes cannot leave button doors permanently invisible
        // to the interaction synchronizer.
        RebuildInteractionCache(level);
        byAnchor = FindDoorByStableAnchor(level, x, y);
        if (byAnchor != null)
            return byAnchor;

        var byPos = FindInteractByPos<Door>(level, x, y, DoorPosTolerance);
        if (byPos != null)
            return byPos;
        return FindNearestDoor(level, x, y);
    }

    private Door? FindDoorByStableAnchor(Level level, double x, double y)
    {
        var candidates = GetInteractionCandidates<Door>(level);
        if (candidates == null || candidates.Count == 0)
            return null;

        Door? nearest = null;
        var nearestSq = DoorPosTolerance * DoorPosTolerance * 4.0;
        for (var i = 0; i < candidates.Count; i++)
        {
            var door = candidates[i];
            if (door == null)
                continue;

            try
            {
                if (!ReferenceEquals(door._level, level) || SafeRead(() => door.destroyed, true))
                    continue;
                var anchor = GetDoorStableAnchor(door);
                var dx = anchor.X - x;
                var dy = anchor.Y - y;
                var distanceSq = dx * dx + dy * dy;
                if (distanceSq < nearestSq)
                {
                    nearestSq = distanceSq;
                    nearest = door;
                }
            }
            catch
            {
                // Keep searching other doors.
            }
        }

        return nearest;
    }

    private static Door? FindNearestDoor(Level level, double x, double y) =>
        FindNearestByPos<Door>(level, x, y, DoorPosTolerance * DoorPosTolerance * 4);




    private void CheckAndCloseDoorsWhenNoOneNearby()
    {
        var level = ModEntry.me?._level;
        if (level == null || _openedDoors.Count == 0 || !_latches.TryGetValue(level, out var state))
            return;

        static bool Destroyed(Door d) { try { return d.destroyed; } catch { return true; } }
        static bool Broken(Door d) { try { return d.broken; } catch { return false; } }

        _scratchDoorsToRemove.Clear();
        _scratchDoorsToClose.Clear();
        foreach (var door in _openedDoors)
        {
            try
            {
                if (door == null || Destroyed(door) || Broken(door))
                {
                    _scratchDoorsToRemove.Add(door!);
                    continue;
                }
                if (!state.AutoClose.TryGetValue(door, out var hadAutoClose) || !hadAutoClose)
                    continue;
                if (!ReferenceEquals(door._level, level))
                    continue;

                var (doorX, doorY) = GetDoorStableAnchor(door);
                if (IsAnyPlayerNearby(level, doorX, doorY))
                    continue;
                if (Broken(door))
                    continue;

                _scratchDoorsToClose.Add(door);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[InteractionSync] Door auto-close check failed");
            }
        }

        if (_scratchDoorsToClose.Count > 0)
        {
            for (var i = 0; i < _scratchDoorsToClose.Count; i++)
            {
                var door = _scratchDoorsToClose[i];
                _openedDoors.Remove(door);
                try
                {
                    int delayMs = DoorCloseDelayMs;
                    door.close(Ref<int>.From(ref delayMs));
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] closeFast failed (door may be broken)");
                }
            }
        }

        if (_scratchDoorsToRemove.Count > 0)
        {
            for (var i = 0; i < _scratchDoorsToRemove.Count; i++)
                _openedDoors.Remove(_scratchDoorsToRemove[i]);
        }
    }

    private static (double X, double Y) ComputeDoorStableAnchor(Door door)
    {
        if (door == null)
            return (0, 0);

        // Door sprites can shift, tween, disappear, or be replaced during opening. The logical
        // entity coordinates remain fixed at the doorway and are therefore safe to use as the
        // cross-machine identity for button-controlled and pressure-plate doors.
        try
        {
            var x = (door.cx + door.xr) * TileSizePx;
            var y = (door.cy + door.yr) * TileSizePx;
            if (IsFinitePosition(x, y))
                return (x, y);
        }
        catch
        {
            // Fall back to the render anchor for unusual scripted door variants.
        }

        return GetEntityPixelPos(door);
    }
    private static bool TryReadBooleanMember(object instance, params string[] names)
    {
        if (instance == null)
            return false;

        var type = instance.GetType();
        foreach (var name in names)
        {
            try
            {
                var member = ResolveDoorMember(type, name);
                // Every pinned Door subclass inherits this Boolean. Reflection boxes
                // it on every heartbeat, including frames where the door stays shut.
                if (name == "locked" && member.Property?.DeclaringType == typeof(Door) && instance is Door door)
                    return door.locked;
                if (member.Property?.GetValue(instance) is bool propertyValue)
                    return propertyValue;

                if (member.Field?.GetValue(instance) is bool fieldValue)
                    return fieldValue;
            }
            catch
            {
                // Ignore optional/generated members that cannot be read in this game build.
            }
        }

        return false;
    }
}
