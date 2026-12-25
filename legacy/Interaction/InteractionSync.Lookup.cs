using dc;
using dc.en;
using dc.en.inter;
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
    private static T? FindNearestByPos<T>(Level level, double x, double y, double maxDistSq) where T : Entity
    {
        var candidates = GetInteractionCandidates<T>(level);
        if (candidates == null || candidates.Count == 0)
            return null;

        T? nearest = null;
        double nearestSq = maxDistSq;
        for (var i = 0; i < candidates.Count; i++)
        {
            var e = candidates[i];
            if (e?.spr == null) continue;
            try
            {
                var dx = e.spr.x - x;
                var dy = e.spr.y - y;
                var dSq = dx * dx + dy * dy;
                if (dSq < nearestSq)
                {
                    nearestSq = dSq;
                    nearest = e;
                }
            }
            catch { }
        }
        return nearest;
    }

    private static object? TryGetLevelTriggers(Level level)
    {
        try
        {
            var fromProperty = LevelTriggersProperty?.GetValue(level);
            if (fromProperty != null)
                return fromProperty;
            return LevelTriggersField?.GetValue(level);
        }
        catch
        {
            return null;
        }
    }

    private static int GetTriggerArrayLength(object? triggers)
    {
        if (triggers is ArrayObj ao)
            return ao.length;
        if (triggers is ArrayDyn ad)
            return ad.get_length();
        return 0;
    }

    private static T? GetTriggerAt<T>(object? triggers, int i) where T : class
    {
        if (triggers is ArrayObj ao)
            return ao.getDyn(i) as T;
        if (triggers is ArrayDyn ad)
            return ad.getDyn(i) as T;
        return null;
    }

    private static T? FindNearestTriggerByPos<T>(Level level, double x, double y, double maxDistSq) where T : Entity
    {
        try
        {
            var triggers = GetInteractionTriggerCandidates<T>(level);
            if (triggers == null || triggers.Count == 0)
                return null;

            T? nearest = null;
            var nearestSq = maxDistSq;
            for (var i = 0; i < triggers.Count; i++)
            {
                var t = triggers[i];
                if (t?.spr == null) continue;
                var dx = t.spr.x - x;
                var dy = t.spr.y - y;
                var dSq = dx * dx + dy * dy;
                if (dSq < nearestSq)
                {
                    nearestSq = dSq;
                    nearest = t;
                }
            }
            return nearest;
        }
        catch
        {
            return null;
        }
    }

    // The lookup cache has one owner at a time. Mutations of suspended levels cannot
    // invalidate this one, and returning to a suspended level always builds a fresh list.
    private static void FixtureChanged(Level? level)
    {
        if (level != null && ReferenceEquals(level, _cachedInteractionLevel))
            _fixtureRevision++;
    }

    private static bool IsFixture(Entity entity) =>
        entity is Door or Elevator or VineLadder or Teleport or Portal or PressurePlate or
            dc.en.inter.button.Button or TreasureChest or SwitchBossRune or BreakableGround;

    private void RegisterFixture(Hook_Level.orig_registerEntity orig, Level level, Entity entity)
    {
        // Entity.set_level registers before assigning _level. Trust the event owner.
        try { orig(level, entity); }
        finally
        {
            if (ReferenceEquals(level, _cachedInteractionLevel) && IsFixture(entity)) _fixtureRevision++;
        }
    }

    private void UnregisterFixture(Hook_Level.orig_unregisterEntity orig, Level level, Entity entity)
    {
        try { orig(level, entity); }
        finally
        {
            if (ReferenceEquals(level, _cachedInteractionLevel) && IsFixture(entity)) _fixtureRevision++;
            if (entity is Door door && ReferenceEquals(level, _interactionRuntimeLevel))
            {
                _dirtyDoors.Remove(door);
                _lastAuthoritativeDoorState.Remove(door);
                _lastDoorStateSentTickMs.Remove(door);
            }
        }
    }

    private void ObserveElevatorStep(Hook_Elevator.orig_onStep orig, Elevator elevator)
    {
        // Standing on a platform can call onStep every frame. Only a motion edge matters.
        static int Direction(Elevator e)
        {
            try { return System.Math.Abs(e.speed) > 0.01 ? System.Math.Sign(e.speed) : 0; }
            catch { return 0; }
        }
        var before = Direction(elevator);
        Hook_Elevator_onStep(orig, elevator);
        if (Direction(elevator) != before) FixtureChanged(elevator._level);
    }

    private void ObservePlateTrigger(Hook_PressurePlate.orig_trigger orig, PressurePlate plate, Entity by)
    {
        var level = plate._level;
        Hook_PressurePlate_trigger(orig, plate, by);
        FixtureChanged(level);
    }

    private static LevelInteractionCache GetInteractionCache(Level level)
    {
        var triggerCount = GetTriggerArrayLength(TryGetLevelTriggers(level));
        if (!ReferenceEquals(_cachedInteractionLevel, level) ||
            _cachedFixtureRevision != _fixtureRevision ||
            triggerCount != _cachedInteractionTriggerCount ||
            Environment.TickCount64 - _fixtureScanMs >= FixtureRepairMs)
        {
            RebuildInteractionCache(level);
        }

        return CachedInteractionLevelData;
    }

    private static void RebuildInteractionCache(Level? level)
    {
        CachedInteractionLevelData.Clear();
        _cachedInteractionLevel = level;
        _cachedInteractionTriggerCount = -1;

        if (level == null)
            return;

        // Capture before the scan so a nested mutation requests another pass. A failed
        // scan leaves the trigger count invalid and cannot publish a partial cache hit.
        var revision = _fixtureRevision;
        var entities = level.entities;
        if (entities != null)
        {
            for (var i = 0; i < entities.length; i++)
            {
                switch (entities.getDyn(i))
                {
                    case Door door:
                        CachedInteractionLevelData.Doors.Add(door);
                        break;
                    case Elevator elevator:
                        CachedInteractionLevelData.Elevators.Add(elevator);
                        break;
                    case VineLadder vineLadder:
                        CachedInteractionLevelData.VineLadders.Add(vineLadder);
                        break;
                    case Teleport teleport:
                        CachedInteractionLevelData.Teleports.Add(teleport);
                        break;
                    case Portal portal:
                        CachedInteractionLevelData.Portals.Add(portal);
                        break;
                    case PressurePlate pressurePlate:
                        CachedInteractionLevelData.PressurePlates.Add(pressurePlate);
                        break;
                    // Not synchronized: each player picks his own Boss Rush upgrade, and one press marks all three buttons.
                    case dc.en.inter.button.BossRushTierButton:
                        break;
                    case dc.en.inter.button.Button button:
                        CachedInteractionLevelData.Buttons.Add(button);
                        break;
                    case TreasureChest treasureChest:
                        CachedInteractionLevelData.TreasureChests.Add(treasureChest);
                        break;
                    case SwitchBossRune switchBossRune:
                        CachedInteractionLevelData.SwitchBossRunes.Add(switchBossRune);
                        break;
                    case BreakableGround ground:
                        CachedInteractionLevelData.BreakableGrounds.Add(ground);
                        break;
                }
            }
        }

        var triggers = TryGetLevelTriggers(level);
        var triggerCount = GetTriggerArrayLength(triggers);
        for (var i = 0; i < triggerCount; i++)
        {
            switch (GetTriggerAt<Entity>(triggers, i))
            {
                case Elevator elevator:
                    CachedInteractionLevelData.TriggerElevators.Add(elevator);
                    break;
                case Teleport teleport:
                    CachedInteractionLevelData.TriggerTeleports.Add(teleport);
                    break;
                case dc.en.inter.button.BossRushTierButton:
                    break;
                case dc.en.inter.button.Button button:
                    CachedInteractionLevelData.TriggerButtons.Add(button);
                    break;
            }
        }
        _cachedInteractionTriggerCount = triggerCount;
        _cachedFixtureRevision = revision;
        _fixtureScanMs = Environment.TickCount64;
    }

    private static IReadOnlyList<T>? GetInteractionCandidates<T>(Level level) where T : Entity
    {
        var cache = GetInteractionCache(level);
        if (typeof(T) == typeof(Door))
            return (IReadOnlyList<T>)(object)cache.Doors;
        if (typeof(T) == typeof(Elevator))
            return (IReadOnlyList<T>)(object)cache.Elevators;
        if (typeof(T) == typeof(VineLadder))
            return (IReadOnlyList<T>)(object)cache.VineLadders;
        if (typeof(T) == typeof(Teleport))
            return (IReadOnlyList<T>)(object)cache.Teleports;
        if (typeof(T) == typeof(PressurePlate))
            return (IReadOnlyList<T>)(object)cache.PressurePlates;
        if (typeof(T) == typeof(dc.en.inter.button.Button))
            return (IReadOnlyList<T>)(object)cache.Buttons;
        if (typeof(T) == typeof(TreasureChest))
            return (IReadOnlyList<T>)(object)cache.TreasureChests;
        if (typeof(T) == typeof(SwitchBossRune))
            return (IReadOnlyList<T>)(object)cache.SwitchBossRunes;
        return null;
    }

    private static IReadOnlyList<T>? GetInteractionTriggerCandidates<T>(Level level) where T : Entity
    {
        var cache = GetInteractionCache(level);
        if (typeof(T) == typeof(Elevator))
            return (IReadOnlyList<T>)(object)cache.TriggerElevators;
        if (typeof(T) == typeof(Teleport))
            return (IReadOnlyList<T>)(object)cache.TriggerTeleports;
        if (typeof(T) == typeof(dc.en.inter.button.Button))
            return (IReadOnlyList<T>)(object)cache.TriggerButtons;
        return null;
    }

}
