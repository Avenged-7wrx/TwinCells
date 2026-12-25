// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.elevator;
using dc.hxd.res;
using dc.level;
using DeadCellsMultiplayerMod.Interaction;
using TwinCells.Platform.Haptics;
using Event = dc.level._LevelAudio.Event;
using Math = System.Math;

internal sealed partial class DualSenseFeedback
{
    // One ride, owned by this local feedback session. Audio admission and physics can
    // arrive in either order. Never let a late channel complete a different journey.
    private struct Ride
    {
        internal Elevator Lift;
        internal Hero Hero;
        internal MotionSession Owner;
        internal int Id, Epoch, BoardX;
        internal long Deadline;
        internal double Foot, X, HalfWidth, Left, Right, Distance, Target;
        internal float Pan;
        internal bool Client, Moving, RightLink, AwaitStart, AwaitChain, AwaitStop, Arrived, InPhysics;
        internal SoundClip? Start, Chain;
        internal LevelAudio? Audio;
        internal Event? StartEvent, LoopEvent;
        internal Sound? StartSound, LoopSound, Bell;
    }
    private Ride _ride;
    // A nested synchronous activation may replace the whole session. Never reuse
    // a previous session's tag on the calling thread.
    [ThreadStatic] private static int t_liftSerial;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static double Foot(Entity e) => (e.cy + e.yr) * 24;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool Riding(Hero hero, double left, double right, double foot)
    {
        int x = hero.cx;
        return x >= left && x < right && Math.Abs(Foot(hero) - foot) <= 2 && hero.dy + hero.bdy >= 0;
    }

    internal bool OnLift(Hero hero, MotionSession owner) =>
        _ride.Moving && _ride.Owner == owner && owner.Epoch == _ride.Epoch && Same(_ride.Hero, hero) &&
        Riding(hero, _ride.Left, _ride.Right, Foot(_ride.Lift));

    internal int ArmLift(Elevator lift, Hero actor, bool client)
    {
        if (InteractionSync.InRemoteHapticAction || !LocalFeedbackActor(actor) ||
            _output?.DoorCandidate is not { } m || _movementOptions?.gamepadRumble != true || actor.life <= 0) return 0;
        // A passenger must be at the old destination, with nonnegative
        // vertical speed. The native action itself supplies the platform Y.
        // A client sending only ACT has no such witness.
        double y = lift.ty;
        if (!(Math.Abs(Foot(actor) - y) <= 2) || !(actor.dy + actor.bdy >= 0)) return 0;
        if (client && (y != Foot(lift) || !Same(lift._level, _level))) return 0;
        if (_ride.Moving && _ride.Target == y && Same(_ride.Lift, lift) && Foot(lift) != y) return 0;
        int id = ++t_liftSerial;
        if (id == 0) id = ++t_liftSerial;
        if (_ride.Id != 0) _ride = default;
        _ride.Id = id;
        _ride.Lift = lift;
        _ride.Hero = actor;
        _ride.Owner = m;
        _ride.Audio = m.Route == MotionRoute.Hd && m.Sound.Enabled ? _soundLevel : null;
        _ride.Epoch = m.Epoch;
        _ride.Foot = y;
        _ride.BoardX = actor.cx;
        _ride.HalfWidth = lift.cWid * .5;
        _ride.Client = client;
        _ride.Deadline = m.Now + 500;
        return id;
    }

    internal void Activated(int id, bool returned)
    {
        ref var r = ref _ride;
        if (r.Id != id) return;
        if (!returned) { r = default; return; }
        // In all three pinned bodies, ty is the only changed coordinate.
        // The position and anchored loop on the current audio bus occur
        // only after ty != footY. Without that pair, confirm via the lift.
        if (r.AwaitStart && r.AwaitChain) return;
        if (r.Lift.ty == r.Foot || r.Foot != Foot(r.Lift) || !Same(r.Lift._level, _level)) r = default;
    }

    // Resolve the wrapper once on entry. A reentrant activation can replace the
    // ride before native physics returns, even on the same elevator.
    internal int LiftId(Elevator lift) =>
        _ride.Id != 0 && !_ride.Arrived && Same(lift, _ride.Lift) ? _ride.Id : 0;
    internal int BeginLiftTick(Elevator lift)
    {
        if (_ride.InPhysics || _ride.Id == 0 || _ride.Arrived || !Same(lift, _ride.Lift)) return 0;
        _ride.InPhysics = true;
        return _ride.Id;
    }
    internal void CancelLift(int id) { if (_ride.Id == id) _ride = default; }

    // Two single-use slots are sufficient: f@17642, f@17649 and f@23329 issue
    // one positional start and one anchored loop, in that order. Never scan a level.
    internal void LiftPoint(int id, LevelAudio audio, Sound sound, Event? ev, double x, double y, double? volume)
    {
        ref var r = ref _ride;
        if (r.Id != id || !Same(r.Audio, audio) || InteractionSync.InRemoteHapticAction) return;
        if (!((volume ?? 1) > 0)) ev = null;
        if (!r.Moving)
        {
            // playEventAt receives (cx+xr, cy+yr) * 24 before physics.
            // Another old target means the lift was already moving.
            if (r.Foot != y) { r = default; return; }
            r.X = x;
            r.AwaitStart = true;
            r.StartEvent = ev;
            r.StartSound = sound;
        }
        else if (Same(sound, r.Lift.sfxElevatorStop))
        {
            r.AwaitStop = true;
            if (ev != null)
                QueueSound(ev, sound, r.Owner, null, 0, 0, 1, SoundFamily.LiftStop, CatalogueCue.LiftStop, r.Epoch, id);
        }
    }

    internal void LiftLoop(int id, LevelAudio audio, Entity target, Sound sound, Event? ev, double? volume)
    {
        ref var r = ref _ride;
        if (r.Id != id || r.Moving || !Same(r.Audio, audio) || !Same(r.Lift, target) ||
            InteractionSync.InRemoteHapticAction) return;
        r.AwaitChain = true;
        r.LoopEvent = (volume ?? 1) > 0 ? ev : null;
        r.LoopSound = sound;
    }

    private bool NominateLift(Event ev, dc.hxd.snd.ChannelGroup group)
    {
        ref var r = ref _ride;
        bool loop = Same(ev, r.LoopEvent);
        if (!loop && !Same(ev, r.StartEvent)) return false;
        var sound = loop ? r.LoopSound : r.StartSound;
        if (loop) r.LoopEvent = null; else r.StartEvent = null;
        if (!(ev.volume > 0) || !Same(sound, loop ? r.Lift.sfxElevatorLoop : r.Lift.sfxElevatorStart) ||
            (!loop && ev.next is { } next && EqualGroup(ev.group, next.group))) return true;
        // The loop is the exact event returned for this anchor (f@2915 creates
        // a fresh event). Its target was already verified in AfterLiftSound.
        Nominee.Group = group;
        Nominee.Sound = sound!;
        Nominee.Epoch = r.Epoch;
        Nominee.Owner = r.Owner;
        Nominee.Ride = r.Id;
        if (!loop) Nominee.Stamp = r.Owner.Now;
        Nominee.Family = loop ? SoundFamily.LiftChain : SoundFamily.LiftStart;
        Nominee.Action = loop ? CatalogueCue.LiftChain : CatalogueCue.LiftStart;
        return true;
    }

    private bool AdmitLift(in PendingSound sound, SoundClip? clip)
    {
        ref var r = ref _ride;
        if (r.Id != sound.Ride || r.Owner != sound.Owner || r.Epoch != sound.Epoch) return false;
        switch (sound.Action)
        {
            case CatalogueCue.LiftStart when r.AwaitStart && !r.Arrived:
                r.Start = clip; r.AwaitStart = false;
                if (r.Moving && OnLift(r.Hero, r.Owner))
                    r.Owner.Action(sound.Action, r.Pan, 1, clip, sound.Stamp, r.Epoch);
                return true;
            case CatalogueCue.LiftChain when r.AwaitChain && !r.Arrived:
                r.Chain = clip; r.AwaitChain = false; return true;
            case CatalogueCue.LiftStop when r.Arrived && r.AwaitStop:
                if (Same(r.Hero, _hero) && Riding(r.Hero, r.Left, r.Right, Foot(r.Lift)))
                    StopWithBell(ref r,clip,sound.Stamp);
                r = default;
                return true;
            default: return false;
        }
    }

    internal void LiftTick(int id, bool standaloneArrival)
    {
        ref var r = ref _ride;
        if (r.Id != id || r.Arrived || (standaloneArrival && r.InPhysics)) return;
        r.InPhysics = false;
        var lift = r.Lift;
        var hero = r.Hero;
        var owner = r.Owner;
        double y = Foot(lift), target = lift.ty;
        if (!r.Moving)
        {
            // Fixed shaft geometry. Test the captured column and the post-physics
            // column against the very same bounds, then reuse them for this ride.
            int cx = lift.cx;
            r.Left = cx - r.HalfWidth; r.Right = cx + r.HalfWidth;
            if (r.BoardX < r.Left || r.BoardX >= r.Right) { r = default; return; }
            if (!r.AwaitStart) r.X = (cx + lift.xr) * 24;
        }
        // fixedUpdate writes the hero directly on the upward branch, and rewrites
        // snapped entities at the very end. Observe both only after the original.
        if (!double.IsFinite(target) || !double.IsFinite(y) || !Riding(hero, r.Left, r.Right, y) ||
            !LocalFeedbackActor(hero) || InteractionSync.InRemoteHapticAction || hero.life <= 0 ||
            _movementOptions?.gamepadRumble != true)
        { r = default; return; }
        CheckMovementConnection();
        if (owner.Epoch != r.Epoch || _output?.ActionSession(CatalogueCue.LiftChain) != owner)
        { r = default; return; }

        if (!r.Moving)
        {
            long now = owner.Now;
            if (now > r.Deadline) { r = default; return; }
            if (target == y) { if (!r.Client || y != r.Foot) r = default; return; }
            r.Moving = true;
            double first = Math.Abs(y - r.Foot);
            if (first > 0 && first <= 24 && lift.oldFootY == r.Foot) r.Distance = first - Math.Truncate(first * .125) * 8;
            r.Foot = y;
            r.Target = target;
            r.Pan = DoorPan(r.X);
            if (!r.AwaitStart) owner.Action(CatalogueCue.LiftStart, r.Pan, 1, r.Start, now, r.Epoch);
            return;
        }

        double delta = Math.Abs(y - r.Foot);
        // oldFootY is taken inside the native tick, after any host correction.
        // Never bill that jump to the chain, even for corrections smaller than one link.
        r.Pan += .18f * (DoorPan(r.X) - r.Pan);
        if (target == y)
        {
            r.Foot = y;
            r.Moving = false;
            r.Arrived = true;
            if (!r.AwaitStop)
            {
                StopWithBell(ref r);
                r = default;
            }
            return;
        }
        bool correction = !standaloneArrival && lift.oldFootY != r.Foot || delta > 24 || target != r.Target;
        r.Foot = y;
        r.Target = target;
        if (correction) { r.Distance = 0; return; }
        r.Distance += delta;
        if (r.Distance < 8) return;
        // Nonnegative and bounded by one cell plus a residual link.
        r.Distance -= Math.Truncate(r.Distance * .125) * 8;
        if (!r.AwaitChain && owner.Action(CatalogueCue.LiftChain, r.Pan + (r.RightLink ? .35f : -.35f),
            1, r.Chain, expectedEpoch: r.Epoch)) r.RightLink = !r.RightLink;
    }
}

internal static partial class DualSenseHooks
{
    [ThreadStatic] private static int s_liftRequest;

    private static void ClientLiftRequest(Elevator lift, Hero hero)
    {
        if (Active is { } f)
            try { f.ArmLift(lift, hero, true); } catch (Exception ex) { f.Fault(ex); }
    }

    // The lift never left for the other floor, so its last tick back is no arrival.
    private static void ClientLiftCancel(Elevator lift)
    {
        if (Active is { } f)
            try { f.CancelLift(f.LiftId(lift)); } catch (Exception ex) { f.Fault(ex); }
    }

    private static int BeginLift(DualSenseFeedback? f, Elevator lift, Hero hero)
    {
        if (f != null)
            try { return f.ArmLift(lift, hero, false); } catch (Exception ex) { f.Fault(ex); }
        return 0;
    }

    private static void LeaveLift(DualSenseFeedback? f, bool ok, int outer)
    {
        int id = s_liftRequest;
        s_liftRequest = outer;
        if (id != 0)
            try { f!.Activated(id, ok); } catch (Exception ex) { f!.Fault(ex); }
    }

    private static void AroundSimpleLift(Hook_SimpleElevator.orig_onActivate orig, SimpleElevator lift, Hero hero, bool lp)
    {
        var f = Active;
        int outer = s_liftRequest;
        s_liftRequest = BeginLift(f, lift, hero);
        bool ok = false;
        try { orig(lift, hero, lp); ok = true; }
        finally { LeaveLift(f, ok, outer); }
    }

    private static void AroundMultiLift(Hook_MultiFloorElevator.orig_onActivate orig, MultiFloorElevator lift, Hero hero, bool lp)
    {
        var f = Active;
        int outer = s_liftRequest;
        s_liftRequest = BeginLift(f, lift, hero);
        bool ok = false;
        try { orig(lift, hero, lp); ok = true; }
        finally { LeaveLift(f, ok, outer); }
    }

    private static void AroundPurpleLift(Hook_PurpleElevator.orig_onActivate orig, PurpleElevator lift, Hero hero, bool lp)
    {
        var f = Active;
        int outer = s_liftRequest;
        s_liftRequest = BeginLift(f, lift, hero);
        bool ok = false;
        try { orig(lift, hero, lp); ok = true; }
        finally { LeaveLift(f, ok, outer); }
    }

    private static Event AfterLiftSound(Hook_LevelAudio.orig_playEventOn orig, LevelAudio audio, Sound sound,
        Entity target, double? volume, double? pitch, dc.String group)
    {
        var ev = orig(audio, sound, target, volume, pitch, group);
        int id = s_liftRequest;
        if (id != 0 && Active is { } f)
            try { f.LiftLoop(id, audio, target, sound, ev, volume); }
            catch (Exception ex) { f.Fault(ex); }
        return ev!;
    }

    private static void AroundLiftTick(Hook_Elevator.orig_fixedUpdate orig, Elevator lift)
    {
        var f = Active;
        int id = f?.BeginLiftTick(lift) ?? 0;
        if (id == 0) { orig(lift); return; }
        try { orig(lift); }
        catch { f!.CancelLift(id); throw; }
        try { f!.LiftTick(id, false); } catch (Exception ex) { f!.CancelLift(id); f.Fault(ex); }
    }

    private static void AroundLiftArrival(Hook_Elevator.orig_onArrival orig, Elevator lift, int direction)
    {
        var f = Active;
        int id = f?.LiftId(lift) ?? 0;
        if (id == 0) { orig(lift, direction); return; }
        int outer = s_liftRequest;
        s_liftRequest = id;
        try { orig(lift, direction); }
        catch { f!.CancelLift(id); throw; }
        finally { s_liftRequest = outer; }
        if (id == s_bankRide) return;
        try { f!.LiftTick(id, true); } catch (Exception ex) { f!.CancelLift(id); f.Fault(ex); }
    }
}
