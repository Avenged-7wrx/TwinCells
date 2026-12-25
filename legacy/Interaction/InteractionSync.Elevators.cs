using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.inter.elevator;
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
    private const int ElevatorInterSendMinIntervalMs = 100;

    // The bank lift has several floors and a button can raise the top of the castle lift, so neither fits the CSFEL1 tuple.
    // Each player runs an own copy of them. INTERELEV is sent once per ride and names its end: the column, and the height of the
    // platform there. The partner's copy then makes the same ride natively, with whoever stands on it.
    private readonly Dictionary<Elevator, double> _liftEnds = new(ReferenceEqualityComparer.Instance);

    // Guest: its rides that the host has not answered yet, oldest first. The castle lift takes a new press in the shaft, so there can
    // be several within one round trip.
    private readonly List<(Elevator Lift, double End, long At)> _openLiftEnds = new();
    private const int LiftAnswerMs = 1500;

    private static bool RidesByEnd(Elevator? elevator) => elevator is MultiFloorElevator or PurpleElevator;

    // The first step of a ride. The lift takes a new end from a player on it, a door, a button or the bank teleporter.
    private void SendLiftEnd(Elevator lift, NetNode net)
    {
        var end = lift.ty;
        if (_liftEnds.TryGetValue(lift, out var known) && known == end)
            return;
        var room = net.AddressInteraction(lift._level);
        if (room.Wire == null)
            return;
        _liftEnds[lift] = end;
        if (!net.IsHost)
            _openLiftEnds.Add((lift, end, System.Environment.TickCount64));
        net.SendInterElevator(net.id, (lift.cx + lift.xr) * TileSizePx, end, ++_nextElevatorSequence, room);
    }

    // An answer to a ride that this player has replaced since. It would turn the platform under him, and his newer ride gets an answer
    // as well, also when its first step has not sent it yet. The host does not answer from another room, so an old ride counts for a
    // short time only.
    private bool AnswersReplacedRide(Elevator lift, double end)
    {
        var open = _openLiftEnds;
        while (open.Count > 0 && System.Environment.TickCount64 - open[0].At > LiftAnswerMs)
            open.RemoveAt(0);
        var answered = 0;
        while (answered < open.Count && !(ReferenceEquals(open[answered].Lift, lift) && open[answered].End == end))
            answered++;
        if (answered == open.Count)
            return false;
        var newer = _liftEnds.TryGetValue(lift, out var sent) && sent != lift.ty;
        for (var i = open.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(open[i].Lift, lift))
                continue;
            if (i > answered)
                newer = true;
            else
                open.RemoveAt(i);
        }
        return newer;
    }

    private bool TryApplyLiftEnd(Level level, in InterElevatorEvent ev, NetNode? net)
    {
        var elevators = GetInteractionCandidates<Elevator>(level);
        for (var i = 0; i < (elevators?.Count ?? 0); i++)
        {
            var lift = elevators![i];
            if (!RidesByEnd(lift) || System.Math.Abs((lift.cx + lift.xr) * TileSizePx - ev.X) >= 1)
                continue;
            if (_elevatorLastAppliedSequence.TryGetValue((lift, ev.UserId), out var last) && ev.Sequence <= last)
                return true;
            if (AnswersReplacedRide(lift, ev.Y))
            {
                _elevatorLastAppliedSequence[(lift, ev.UserId)] = ev.Sequence;
                return true;
            }
            if (lift.ty != ev.Y && !StartLift(level, lift, ev.Y))
                continue;
            _elevatorLastAppliedSequence[(lift, ev.UserId)] = ev.Sequence;
            _liftEnds[lift] = lift.ty;
            // Both players can start at once. The host has the last word, so both lifts end on the same floor.
            if (net is { IsHost: true })
                net.SendInterElevator(net.id, ev.X, lift.ty, ++_nextElevatorSequence, net.AddressInteraction(level));
            return true;
        }
        return false;
    }

    private static bool StartLift(Level level, Elevator lift, double end)
    {
        var row = (int)(end / TileSizePx) - 1;
        if ((row + 1) * TileSizePx != end)
            return false;
        if (lift is MultiFloorElevator bank)
        {
            // The door's own call. It takes any rider along, closes the door the lift leaves and opens this one on arrival.
            for (var i = 0; i < (bank.elevatorDoors?.length ?? 0); i++)
                if (bank.elevatorDoors!.getDyn(i) is ElevatorDoor door && door.cy == row)
                {
                    bank.onDistantTrigger(door, ModEntry.me);
                    return true;
                }
            return false;
        }
        if (row > lift.yBottom || row < lift.yTop && !HasLiftButton(level, row))
            return false;
        // What PurpleElevatorButton.onActivate does. PurpleElevator.onActivate would ask this player's own story first.
        if (row < lift.yTop)
            lift.setYTop(row);
        lift.ty = end;
        lift.moveDir = (lift.cy + lift.yr) * TileSizePx < end ? 1 : -1;
        try { PlayLiftStart(level, lift); } catch { /* a silent ride is still a ride */ }
        return true;
    }

    // The start sound, and the chains while the lift moves.
    private static void PlayLiftStart(Level level, Elevator lift)
    {
        var audio = level.lAudio;
        audio.playEventAt(lift.sfxElevatorStart, (lift.cx + lift.xr) * TileSizePx, (lift.cy + lift.yr) * TileSizePx, null, null, null);
        var chains = audio.playEventOn(lift.sfxElevatorLoop, lift, null, null, null);
        chains.fadeInTime = 1.5;
        var loop = true;
        chains.holdWhile(new HlFunc<bool>(lift.isMoving), Ref<bool>.From(ref loop), Ref<double>.Null, null);
    }

    private static bool HasLiftButton(Level level, int row)
    {
        var entities = level.entities;
        for (var i = 0; i < (entities?.length ?? 0); i++)
            if (entities!.getDyn(i) is PurpleElevatorButton button && button.cy == row)
                return true;
        return false;
    }

    private void Hook_Elevator_onStep(Hook_Elevator.orig_onStep orig, Elevator self)
    {
        orig(self);
        if (_applyingRemoteElevatorEvents || _applyingRemoteElevatorStateEvents)
            return;
        if (!IsNetReadyForSend(LobbySession.NetRef))
            return;
        try
        {
            if (RidesByEnd(self))
            {
                SendLiftEnd(self, LobbySession.NetRef!);
                return;
            }
            var now = System.Environment.TickCount64;
            if (_elevatorLastInterSendTickMs.TryGetValue(self, out var last) && now - last < ElevatorInterSendMinIntervalMs)
                return;
            _elevatorLastInterSendTickMs[self] = now;

            var net = LobbySession.NetRef!;
            var (x, y) = GetElevatorStableAnchor(self);
            var sequence = ++_nextElevatorSequence;
            var room = net.AddressInteraction(self._level);
            net.SendInterElevator(net.id, x, y, sequence, room);

            // Host publishes platform state so clients stay aligned while the car moves.
            if (net.IsHost)
            {
                var (px, py) = GetEntityPixelPos(self);
                var moving = false;
                try { moving = System.Math.Abs(self.speed) > 0.01; } catch { }
                net.SendInterElevatorState(net.id, x, y, sequence, px, py, moving, room);
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Elevator send failed");
        }
    }

    internal static void TryApplyElevatorRemoteActivation(Elevator elevator)
    {
        if (elevator == null)
            return;

        elevator.onStep();
    }

    private static (double x, double y) GetElevatorStableAnchor(Elevator e)
    {
        if (e == null)
            return (0, 0);
        try
        {
            return ((e.cx + e.xr) * TileSizePx, (e.cy + e.yr) * TileSizePx);
        }
        catch
        {
            return GetEntityPixelPos(e);
        }
    }

    private void ApplyRemoteElevatorEvents(List<InterElevatorEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level == null || events == null || events.Count == 0)
            return;

        var net = LobbySession.NetRef;
        UseSequenceConnection(net);
        var localId = net?.id ?? 0;
        _applyingRemoteElevatorEvents = true;
        try
        {
            _scratchAppliedElevators.Clear();
            foreach (var ev in events)
            {
                if (ev.UserId > 0 && ev.UserId == localId)
                    continue;
                if (!IsInteractionEventForCurrentLevel(ev.LevelId, ev.Branch))
                    continue;

                try
                {
                    if (TryApplyLiftEnd(level, ev, net))
                        continue;
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply lift ride failed x={X} y={Y}", ev.X, ev.Y);
                    continue;
                }

                var elevator = FindElevatorByPos(level, ev.X, ev.Y);
                if (RidesByEnd(elevator))
                    continue;
                if (elevator == null)
                {
                    _log.Warning("[InteractionSync] No Elevator found at x={X} y={Y}", ev.X, ev.Y);
                    continue;
                }

                if (!_scratchAppliedElevators.Add(elevator))
                    continue;

                if (ev.Sequence > 0 && ev.UserId > 0)
                {
                    var key = (elevator, ev.UserId);
                    if (_elevatorLastAppliedSequence.TryGetValue(key, out var lastSequence) &&
                        ev.Sequence <= lastSequence)
                    {
                        continue;
                    }
                    _elevatorLastAppliedSequence[key] = ev.Sequence;
                }

                try
                {
                    TryApplyElevatorRemoteActivation(elevator);
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply elevator event failed x={X} y={Y}", ev.X, ev.Y);
                }
            }
        }
        finally
        {
            _applyingRemoteElevatorEvents = false;
        }
    }

    private void ApplyRemoteElevatorStateEvents(List<InterElevatorStateEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level == null || events == null || events.Count == 0)
            return;

        var net = LobbySession.NetRef;
        UseSequenceConnection(net);
        var localId = net?.id ?? 0;
        _applyingRemoteElevatorStateEvents = true;
        try
        {
            foreach (var ev in events)
            {
                if (ev.UserId > 0 && ev.UserId == localId)
                    continue;
                if (!IsInteractionEventForCurrentLevel(ev.LevelId, ev.Branch))
                    continue;

                var elevator = FindElevatorByPos(level, ev.AnchorX, ev.AnchorY);
                if (elevator == null || RidesByEnd(elevator))
                    continue;

                // The activation and the position share a sequence, but arrive independently.
                var key = (elevator, ev.UserId);
                bool ordered = ev.Sequence > 0 && ev.UserId > 0;
                if (ordered && _elevatorLastStateSequence.TryGetValue(key, out var last) && ev.Sequence <= last)
                    continue;
                try
                {
                    TryApplyElevatorRemoteState(elevator, ev);
                    if (ordered) _elevatorLastStateSequence[key] = ev.Sequence;
                }
                catch (Exception ex)
                {
                    _log.Warning(
                        ex,
                        "[InteractionSync] Apply elevator state failed anchor=({X},{Y}) platform=({PX},{PY})",
                        ev.AnchorX,
                        ev.AnchorY,
                        ev.PlatformX,
                        ev.PlatformY);
                }
            }
        }
        finally
        {
            _applyingRemoteElevatorStateEvents = false;
        }
    }

    internal static void TryApplyElevatorRemoteState(Elevator elevator, InterElevatorStateEvent ev)
    {
        if (elevator == null)
            return;

        var tileX = ev.PlatformX / TileSizePx;
        var tileY = ev.PlatformY / TileSizePx;
        var cx = (int)System.Math.Floor(tileX);
        var cy = (int)System.Math.Floor(tileY);
        elevator.cx = cx;
        elevator.cy = cy;
        elevator.xr = tileX - cx;
        elevator.yr = tileY - cy;
        if (!ev.Moving)
        {
            try { elevator.speed = 0; } catch { }
        }
    }

    private static Elevator? FindElevatorByStableAnchor(Level level, double anchorX, double anchorY)
    {
        var elevators = GetInteractionCandidates<Elevator>(level);
        if (elevators == null || elevators.Count == 0)
            return null;

        Elevator? nearest = null;
        var nearestSq = ElevatorPosTolerance * ElevatorPosTolerance;
        for (var i = 0; i < elevators.Count; i++)
        {
            var e = elevators[i];
            if (e == null)
                continue;
            try
            {
                var (ax, ay) = GetElevatorStableAnchor(e);
                var dx = ax - anchorX;
                var dy = ay - anchorY;
                if (System.Math.Abs(dx) >= ElevatorPosTolerance ||
                    System.Math.Abs(dy) >= ElevatorPosTolerance)
                    continue;

                var distanceSq = dx * dx + dy * dy;
                if (distanceSq < nearestSq)
                {
                    nearestSq = distanceSq;
                    nearest = e;
                }
            }
            catch
            {
                // Keep searching other elevators.
            }
        }

        return nearest;
    }

    private static Elevator? FindElevatorByTrackBounds(Level level, double x, double y)
    {
        var elevators = GetInteractionCandidates<Elevator>(level);
        if (elevators == null || elevators.Count == 0)
            return null;

        Elevator? nearest = null;
        double nearestSq = double.MaxValue;
        for (var i = 0; i < elevators.Count; i++)
        {
            var elevator = elevators[i];
            if (elevator == null)
                continue;

            try
            {
                var leftPx = elevator.xLeft * TileSizePx - ElevatorPosTolerance;
                var rightPx = (elevator.xRight + 1) * TileSizePx + ElevatorPosTolerance;
                var topPx = elevator.yTop * TileSizePx - ElevatorPosTolerance;
                var bottomPx = (elevator.yBottom + 1) * TileSizePx + ElevatorPosTolerance;

                if (x < leftPx || x > rightPx || y < topPx || y > bottomPx)
                    continue;

                var anchorX = elevator.spr?.x ?? ((elevator.cx + elevator.xr) * TileSizePx);
                var anchorY = elevator.spr?.y ?? ((elevator.cy + elevator.yr) * TileSizePx);
                var dx = anchorX - x;
                var dy = anchorY - y;
                var dSq = dx * dx + dy * dy;
                if (dSq < nearestSq)
                {
                    nearestSq = dSq;
                    nearest = elevator;
                }
            }
            catch
            {
                // ignore bad elevator state
            }
        }

        return nearest;
    }

    private static Elevator? FindElevatorInTriggers(Level level, double x, double y) =>
        FindNearestTriggerByPos<Elevator>(level, x, y, ElevatorPosTolerance * ElevatorPosTolerance * 4);

    private static VineLadder? FindVineLadderByPos(Level level, double x, double y)
    {
        return FindInteractByPos<VineLadder>(level, x, y, PlatePosTolerance);
    }


    private static Elevator? FindElevatorByPos(Level level, double x, double y)
    {
        var byAnchor = FindElevatorByStableAnchor(level, x, y);
        if (byAnchor != null)
            return byAnchor;

        var byPos = FindInteractByPos<Elevator>(level, x, y, ElevatorPosTolerance);
        if (byPos != null)
            return byPos;

        var byTrack = FindElevatorByTrackBounds(level, x, y);
        if (byTrack != null)
            return byTrack;

        var nearest = FindNearestByPos<Elevator>(level, x, y, ElevatorPosTolerance * ElevatorPosTolerance * 4);
        if (nearest != null)
            return nearest;
        return FindElevatorInTriggers(level, x, y);
    }
}
