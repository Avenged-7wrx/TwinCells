using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.pr;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod.Interaction;

/// <summary>Doors that a script opens and shuts: plates, zones, an elite's death.</summary>
/// <remarks>
/// A TriggeredDoor stays locked for good, so its lock says nothing about the partner's copy. Every signal of a plate flips it,
/// and each PC replays the partner's plates. If one PC misses a signal, or the door fell shut on one PC only, the next signal
/// leaves the two copies opposite. So both seats also say in which state a signal left the door: the guest after every signal
/// of his own, the host through his door states. The other PC waits until its replayed plates have run, then corrects its copy.
/// The host's word is the last one.
/// </remarks>
public partial class InteractionSync
{
    // A plate acts 0.3 s after the step.
    private const int ScriptedDoorSettleMs = 1000;
    // The host waits as long before he takes over the guest's state. His older reports must not undo it meanwhile.
    private const int ScriptedDoorHoldMs = 3000;
    // A door state that the host keeps to himself. It is no wire word.
    private const string OwnDoorState = "own";

    private sealed class ScriptedDoor
    {
        internal bool BornClosed;
        internal bool Moved;        // not in the state in which the floor was built
        internal bool FellShut;     // a zone behind the door shut it on this PC
        internal bool Unconfirmed;  // guest: the host has not reported the same state yet
        internal long SaidMs;       // guest: when he said it
        internal bool? Reported;    // the partner's copy is shut (true) or open (false)
        internal long Due;          // when to compare. MaxValue: done.
        internal bool Comparing => Reported != null && Due != long.MaxValue;

        // What the partner reported before this player left the room is old. A door that has to open again still has to.
        internal void ForgetReport()
        {
            if (!(FellShut && Moved)) Reported = null;
        }
    }

    // Without a record of its birth only an open door is safe to report.
    private ScriptedDoor Scripted(Level level, NetNode net, TriggeredDoor door)
    {
        var doors = Latches(level, net).Scripted;
        if (!doors.TryGetValue(door, out var state))
            doors.Add(door, state = new() { BornClosed = door._closed, Moved = !door._closed });
        return state;
    }

    // The Cavern door is built open for a player whose own story has opened it before. Without that progress the partner's copy
    // is shut, and the host's floor then has no key for him.
    private static bool OpenedByStory(Level level, TriggeredDoor door)
    {
        try { return !door._closed && level.map?.getRoomAt(door.cx, door.cy)?.rTemplate?.ToString() == "CemCavernExit"; }
        catch { return false; }
    }

    private void Hook_TriggeredDoor_onDistantTrigger(Hook_TriggeredDoor.orig_onDistantTrigger orig, TriggeredDoor self, Interactive trigger, Entity by)
    {
        // A Cavern key only opens this door. Both players can have one, and the signal of the second would shut it for good.
        if (trigger is CemeteryGraveCave && !self._closed && LobbySession.NetRef is { IsAlive: true })
            return;
        orig(self, trigger, by);
        if (LobbySession.NetRef is not { IsAlive: true } net || self._level is not { } level)
            return;
        DoorChanged(level, self);
        var state = Scripted(level, net, self);
        // Such a zone lies right behind an open door and lets the hero through once. The partner still has to come in,
        // and his own zone will shut his copy.
        state.FellShut = trigger is HiddenTrigger && self._closed;
        if (state.FellShut)
        {
            state.Unconfirmed = false;
            if (state.Moved)
            {
                // The plate inside has been used already, by the player who came first. It cannot let this one out.
                state.Reported = false;
                state.Due = CompareAt(state);
            }
            return;
        }

        state.Moved = true;
        if (_applyingRemotePressurePlateEvents ||
            trigger is PressurePlate { multiUse: false } plate && Latches(level, net).PartnerPlates.Contains(plate))
        {
            // The partner's plate. Compare with his state once more.
            state.Unconfirmed = false;
            if (state.Reported != null)
                state.Due = CompareAt(state);
            return;
        }

        state.Reported = null; // older than this signal
        if (!net.IsHost)
            SayScriptedDoor(self, state);
    }

    private static long CompareAt(ScriptedDoor state) =>
        System.Math.Max(System.Environment.TickCount64 + ScriptedDoorSettleMs, state.SaidMs + ScriptedDoorHoldMs);

    private void SayScriptedDoor(TriggeredDoor door, ScriptedDoor state)
    {
        state.Reported = null; // older than this
        state.Unconfirmed = true;
        state.SaidMs = System.Environment.TickCount64;
        TrySendDoorEvent(door, door._closed ? "state_closed" : "state_open");
    }

    private void HearScriptedDoor(Level level, NetNode net, TriggeredDoor door, bool closed)
    {
        var state = Scripted(level, net, door);
        if (net.IsHost)
        {
            // Answer after the comparison, even if nothing changes here. Until then the guest repeats himself at every meeting.
            state.Moved = true;
            _lastAuthoritativeDoorState.Remove(door);
        }
        if (closed == door._closed)
            state.Unconfirmed = false;
        if (state.Comparing && state.Reported == closed)
            return;
        state.Reported = closed;
        state.Due = CompareAt(state);
    }

    private void SettleScriptedDoors()
    {
        if (_interactionRuntimeLevel is not { } level || !_latches.TryGetValue(level, out var latches))
            return;
        foreach (var (door, state) in latches.Scripted)
        {
            if (!state.Comparing || System.Environment.TickCount64 < state.Due)
                continue;
            bool closed = state.Reported!.Value;
            state.Due = long.MaxValue;
            // The host left before he answered. Tell him again when he comes back.
            if (state.Unconfirmed && _doorPeers == 0)
                continue;
            state.Unconfirmed = false;
            try
            {
                if (closed == door._closed || door.broken || HasPersonalGate(level) ||
                    !closed && DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.HasLivingTrackedBoss())
                    continue;
                state.Moved = true;
                ApplyScriptedDoor(level, door, closed);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[InteractionSync] Scripted door update failed");
            }
        }
    }

    private void ApplyScriptedDoor(Level level, TriggeredDoor door, bool closed)
    {
        bool haptics = InRemoteHapticAction;
        InRemoteHapticAction = _applyingRemoteDoorEvents = true;
        try
        {
            int delayMs = 0;
            if (closed) door.close(Ref<int>.From(ref delayMs));
            else door.open(1, 180, null);
        }
        finally
        {
            InRemoteHapticAction = haptics;
            _applyingRemoteDoorEvents = _remoteDoorMutation = false;
            FixtureChanged(level);
        }
    }

    // The host speaks only of a door that somebody has moved, or that his own story opened. The guest's fresh copy is right
    // about the others, and the guest's story can have opened one. A door that fell shut behind the host says nothing about the guest's. And while the host
    // still compares his copy with the guest's, his own state is about to change.
    private bool IsOwnMatter(Level level, NetNode net, TriggeredDoor door)
    {
        if (door.broken)
            return false;
        var state = Scripted(level, net, door);
        if (state.Comparing || state.FellShut && door._closed)
            return true;
        if (door._closed != state.BornClosed)
            state.Moved = true; // an elite's death and some scripts send no signal
        return !state.Moved;
    }

    // The mutation master, the collector and Boss Rush keep a door shut until this player is done with them.
    private static bool HasPersonalGate(Level level)
    {
        if (level.game?.bossRush != null)
            return true;
        var entities = level.entities;
        for (var i = 0; i < entities.length; i++)
            if (entities.getDyn(i) is dc.en.inter.npc.PerkMaster or dc.en.inter.npc.CollectorPanelNpc)
                return true;
        return false;
    }
}
