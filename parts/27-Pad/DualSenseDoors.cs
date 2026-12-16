// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc;
using dc.en;
using dc.en.inter;
using dc.hxd.res;
using dc.level;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using TwinCells.Platform.Haptics;
using Event = dc.level._LevelAudio.Event;

internal sealed partial class DualSenseFeedback
{
    internal MotionSession? DoorOwner(Door door, Hero? actor) =>
        actor != null && LocalFeedbackActor(actor) && !InteractionSync.InRemoteHapticAction &&
        _output?.DoorCandidate is { } owner && Same(door._level, _level) ? owner : null;

    internal Hero? DoorAttacker(AttackData attack)
    {
        if (_hero == null) return null;
        var weapon = attack.sourceWeapon;
        if (weapon != null)
            return Same(weapon.owner, _hero) && weapon is not KingWeapon && !KingWeaponSupport.IsKingWeapon(weapon) ? _hero : null;
        var source = attack.source;
        if (Same(source, _hero)) return _hero;
        return source is not (Hero or GhostKing) && Same(attack.carrier, _hero) ? _hero : null;
    }

    internal static bool IsDoorBreakPath(dc.String? path)
    {
        const string expected = "sfx/inter/door_break.wav";
        Span<char> name = stackalloc char[expected.Length];
        return Name(path, name) == expected.Length && name.SequenceEqual(expected);
    }

    internal float DoorPan(double worldX) => double.IsFinite(worldX)
        ? (float)System.Math.Clamp((worldX - _heroX) * _invHalfWidth, -1, 1) : 0;

    internal void FinishDoor(in DualSenseHooks.DoorContact contact)
    {
        var owner = contact.Owner!;
        if (owner.Epoch != contact.Epoch || InteractionSync.InRemoteHapticAction ||
            MobsSynchronization.IsHapticHitReplay || KingWeaponSupport.IsInKingContext) return;
        if (contact.Requested)
        {
            if (contact.Event != null)
                QueueSound(contact.Event, contact.Sound!, owner, null, 0, contact.Pan, 1,
                    contact.Cue == CatalogueCue.DoorBreak ? SoundFamily.DoorBreak : SoundFamily.DoorOpen,
                    contact.Cue, contact.Epoch);
            return;
        }
        // The actor and level were resolved at entry. Lifecycle changes invalidate that epoch.
        // Match the game option, life and current foreground device again immediately before publication.
        if (_downed || !_motorEnabled || _hero == null || _hero.life <= 0 || _movementOptions?.gamepadRumble != true) return;
        CheckMovementConnection();
        if (_output?.ActionSession(contact.Cue) == owner)
            owner.Action(contact.Cue, SourcePan(contact.Door), 1, expectedEpoch: contact.Epoch);
    }
}

internal static partial class DualSenseHooks
{
    internal struct DoorContact
    {
        internal Door? Door;
        internal AttackData? Attack;
        internal MotionSession? Owner;
        internal CatalogueCue Cue;
        internal int Epoch;
        internal Resource? BreakResource;
        internal Sound? Sound;
        internal Event? Event;
        internal float Pan;
        internal bool Requested;
    }

    // One dynamic witness per game thread. A door can be used by either player during its life.
    // Entering another action hides this witness, and unwinding restores it even when the game throws.
    [ThreadStatic] private static DoorContact s_door;

    private static DoorContact EnterDoor(Door door, Hero hero, CatalogueCue cue)
    {
        var outer = s_door;
        s_door = default;
        if (outer.Cue != CatalogueCue.DoorBreak && DualSenseFeedback.Same(outer.Door, door)) outer.Owner = null;
        if (Active is { } f)
            try
            {
                if (f.DoorOwner(door, hero) is { } owner && !door.broken && door._closed)
                    s_door = new() { Door = door, Cue = cue, Owner = owner, Epoch = owner.Epoch };
            }
            catch (Exception ex) { f.Fault(ex); }
        return outer;
    }

    private static void ObserveDoorSound(ref DoorContact c, DualSenseFeedback f, LevelAudio audio,
        Sound sound, Event? ev, double x, double? volume)
    {
        if (c.Cue == CatalogueCue.None || c.Owner!.Route != MotionRoute.Hd || !c.Owner.Sound.Enabled ||
            !DualSenseFeedback.Same(c.Cue == CatalogueCue.DoorBreak ? c.BreakResource : c.Door!.openSfx, sound)) return;
        c.Requested = true;
        c.Event = (volume ?? 1) > 0 && f.CurrentSoundLevel(audio) ? ev : null;
        c.Sound = sound;
        c.Pan = f.DoorPan(x);
    }

    // The pinned Door.onDie passes this particular loader result straight to playEventAt.
    // Keep the generic Resource proxy so separate wrappers for the same HL pointer also match.
    private static Resource AfterDoorResource(dc.hxd.res.Hook_Loader.orig_loadCache orig, Loader loader, dc.String path, dc.hl.Class type)
    {
        var resource = orig(loader, path, type);
        ref var c = ref s_door;
        if (c.Cue == CatalogueCue.DoorBreak && c.Owner is { Route: MotionRoute.Hd, Sound.Enabled: true })
            try { if (DualSenseFeedback.IsDoorBreakPath(path)) c.BreakResource = resource; }
            catch (Exception ex) { Active?.Fault(ex); }
        if (s_use.Owner != null)
            try { ObserveUseResource(path, resource); } catch (Exception ex) { Active?.Fault(ex); }
        return resource;
    }

    private static void Opened(Door door)
    {
        if (s_door.Owner != null && Active is { } f)
            try { if (!door._closed && !door.broken) f.FinishDoor(in s_door); }
            catch (Exception ex) { f.Fault(ex); }
    }

    private static void AroundDoorOpen(Hook_Door.orig_onActivate orig, Door door, Hero hero, bool longPress)
    {
        var outer = EnterDoor(door, hero, CatalogueCue.DoorOpen);
        try { orig(door, hero, longPress); Opened(door); }
        finally { s_door = outer; }
    }

    private static void AroundDoorKick(Hook_Door.orig_openWithAKick orig, Door door, Hero hero)
    {
        var outer = EnterDoor(door, hero, CatalogueCue.DoorKick);
        try { orig(door, hero); Opened(door); }
        finally { s_door = outer; }
    }

    private static void AroundDoorAttack(Hook_Entity.orig_applyAttackResult orig, Entity target, AttackData attack)
    {
        if (target is not Door && s_door.Door == null) { orig(target, attack); return; }
        var outer = s_door;
        if (outer.Cue != CatalogueCue.DoorBreak && DualSenseFeedback.Same(outer.Door, target)) outer.Owner = null;
        s_door = new() { Door = target as Door, Attack = attack };
        try { orig(target, attack); }
        finally { s_door = outer; }
    }

    private static void AroundDoorDamage(Hook_Door.orig_onDamage orig, Door door, AttackData attack)
    {
        ref var contact = ref s_door;
        if (DualSenseFeedback.Same(contact.Door, door) && DualSenseFeedback.Same(contact.Attack, attack) && Active is { } f)
            try
            {
                var hero = f.DoorAttacker(attack);
                contact.Owner = f.DoorOwner(door, hero);
                contact.Epoch = contact.Owner?.Epoch ?? -1;
            }
            catch (Exception ex) { f.Fault(ex); }
        orig(door, attack);
    }

    private static void AroundDoorKill(Hook_Entity.orig_kill orig, Entity target)
    {
        if (s_door.Door == null || s_door.Cue == CatalogueCue.DoorKick && DualSenseFeedback.Same(s_door.Door, target))
        { orig(target); return; }
        var outer = s_door;
        s_door = default;
        try { orig(target); }
        finally { s_door = outer; }
    }

    private static void AroundDoorDeath(Hook_Door.orig_onDie orig, Door door)
    {
        ref var contact = ref s_door;
        if (contact.Door == null) { orig(door); return; }
        bool sameDoor = DualSenseFeedback.Same(contact.Door, door);
        if (sameDoor && contact.Owner != null && (contact.Attack != null || contact.Cue == CatalogueCue.DoorKick) &&
            !InteractionSync.InRemoteHapticAction && Active is { } f)
        {
            bool intact = false;
            try { intact = !door.broken; } catch (Exception ex) { f.Fault(ex); }
            if (intact)
            {
                // Consume the existing actor proof in place. The enclosing hit or kick owns stack restoration.
                contact.Attack = null;
                contact.Cue = CatalogueCue.DoorBreak;
                contact.BreakResource = null;
                contact.Requested = false;
                contact.Event = null;
                try
                {
                    orig(door);
                    if (contact.Owner != null)
                        try { if (door.broken) f.FinishDoor(in contact); } catch (Exception ex) { f.Fault(ex); }
                }
                finally { contact.Owner = null; }
                return;
            }
        }
        var outer = contact;
        if (sameDoor && outer.Cue != CatalogueCue.DoorBreak) outer.Owner = null;
        contact = default;
        try { orig(door); }
        finally { contact = outer; }
    }
}
