// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// A guest's own start of an ordinary lift while the host's answer is on its way (docs/protocol-113.md, B59). Pure rules:
// part 19 reads the native lift before each of its physics ticks, asks here and writes back what it gets. A blend only
// changes the velocity of the next native tick. The game itself then moves the platform, its collision row, its riders and
// the eased sprites together, so nobody is moved without the lift under them. The same rules hold for the rest of the ride,
// and for a ride that the host has started: a STATE is one or two ticks old, more after a hitch, and the rider must not step back.
namespace TwinCells.Network;

/// <summary>One lift, native or from a STATE. Feet and target in pixels, velocities in cells per 30 Hz physics tick.</summary>
internal struct LiftMotion
{
    internal double Foot, Target, Dy, Bdy;
    /// <summary>What one native tick adds to Dy on the way to the target: acceleration * speed.</summary>
    internal double Push;
    internal int Dir;
    internal bool Moving;
}

internal sealed class LiftPrediction(string track, long request, IntPtr lift, IntPtr rider, long now, double? rttP95)
{
    internal enum Phase { Waiting, Blending, Following, Returning, Over }

    /// <summary>What the caller does before this native tick.</summary>
    internal enum Verdict
    {
        /// <summary>Write the motion back and let the tick run. A STATE that arrived is already taken into account.</summary>
        Native,
        /// <summary>The prediction is over. The newest STATE, if there is one, follows the ordinary rules.</summary>
        Ordinary,
        /// <summary>The prediction is over. Write the newest host tuple exactly.</summary>
        Restore
    }

    internal enum Result { None, Confirmed, Refused, TimedOut, Cancelled }

    internal const int BlendTicks = 5;      // 150 ms, rounded up to whole physics ticks
    internal const double SnapPx = 48;      // a larger disagreement is corrected at once
    // Once both are known to make the same trip, a lift that is ahead only slows down. The host's game stood still for a moment, and
    // no such moment may pull the platform back under the rider. This much is lost in about a second.
    internal const double AheadPx = 240;
    private const double CellPx = 24;
    private const long SilenceMs = 1500;    // the age bound of a STATE

    internal readonly string Track = track;
    internal readonly long Request = request, SentAt = now, Deadline = now + WaitMs(rttP95);
    internal readonly IntPtr Lift = lift, Rider = rider;

    /// <summary>
    /// Set by the pump: a STATE with this request arrived, the host's NACK did, or neither was among the messages at the deadline.
    /// </summary>
    internal bool Echoed, Refused, Expired;

    internal Phase Stage { get; private set; }
    /// <summary>The last native tick of this lift. Without one the prediction has lost its lift.</summary>
    internal long SeenAt { get; private set; } = now;
    internal Result Outcome { get; private set; }
    /// <summary>How far the local lift was from the host's tuple when the wait ended.</summary>
    internal double CorrectionPx { get; private set; }
    /// <summary>This tick runs with a changed velocity. Call Settle after it.</summary>
    internal bool Steered { get; private set; }
    /// <summary>This tick puts the lift back on the floor it left. To the pad that looks like an arrival, so it is told before.</summary>
    internal bool Landing { get; private set; }

    private bool _started, _measured;
    private int _left, _dir;
    private long _silentAt;
    private double _lead, _velocity, _target, _ahead = SnapPx;

    /// <summary>A ride that needs no answer: the host has started it, or its prediction is long over.</summary>
    internal static LiftPrediction Follow(string track, IntPtr lift, IntPtr rider, long now) =>
        new(track, 0, lift, rider, now, null) { Stage = Phase.Following, _silentAt = now + SilenceMs, _ahead = AheadPx };

    /// <summary>Both make the same trip, and the distance is too large to ignore and too small for a jump.</summary>
    internal static bool ShouldFollow(in LiftMotion lift, in LiftMotion state, double tolerance) =>
        lift.Foot != lift.Target && SameTrip(lift, state) && (lift.Foot - state.Foot) * lift.Dir is var lead &&
        (lead > tolerance && lead < AheadPx || -lead > tolerance && -lead < SnapPx);

    /// <summary>How long the guest waits for the echo. The 400 ms are for a link without a fresh sample.</summary>
    internal static long WaitMs(double? rttP95) =>
        rttP95 is double rtt && double.IsFinite(rtt) && rtt > 0 ? Math.Max(300, (long)Math.Ceiling(2 * rtt)) : 400;

    /// <param name="riding">The hero who pressed still stands on the platform, alive and on this level.</param>
    /// <param name="state">The newest STATE that was not applied yet.</param>
    /// <param name="truth">The newest valid STATE, applied or held back.</param>
    /// <param name="tolerance">The ordinary deadband at this speed.</param>
    internal Verdict Tick(long now, bool riding, ref LiftMotion lift, LiftMotion? state, in LiftMotion truth, double tolerance)
    {
        Steered = Landing = false;
        SeenAt = now;
        switch (Stage)
        {
            case Phase.Waiting:
                if (!_started)
                {
                    // Another hook kept the native activation from running, so there is nothing to confirm or to take back.
                    if (lift.Foot == lift.Target) return End(Verdict.Ordinary);
                    _started = true;
                }
                if (Echoed && state is { } echo)
                {
                    Decide(Result.Confirmed, lift.Foot - echo.Foot);
                    return Meet(now, ref lift, echo, tolerance);
                }
                // Anything else from the host is a keepalive, or a trip it does not connect to this request. It waits as truth.
                if (Refused) Decide(Result.Refused, lift.Foot - truth.Foot);
                else if (!riding) Decide(Result.Cancelled, lift.Foot - truth.Foot);
                else if (Expired) Decide(Result.TimedOut, lift.Foot - truth.Foot);
                else return Verdict.Native;
                return TakeBack(now, ref lift, state, truth, tolerance);
            case Phase.Blending:
            case Phase.Following:
                if (state is { } next) return Meet(now, ref lift, next, tolerance);
                if (now >= _silentAt) return End(Verdict.Ordinary);
                if (Stage == Phase.Blending && _measured) Blend(ref lift);
                return Verdict.Native;
            case Phase.Returning:
                if (state is not { Moving: true } late) return Return(ref lift, truth);
                // The host moved after all, for a late request or for somebody else. On the same trip the lift turns round here.
                lift.Target = _target;
                lift.Dir = _dir;
                return Meet(now, ref lift, late, tolerance);
            default:
                return Verdict.Ordinary;
        }
    }

    /// <summary>
    /// After a steered tick. The native friction ran on the changed velocity, so put the one of the host's trip back.
    /// </summary>
    internal bool Settle(ref LiftMotion lift, double friction)
    {
        if (!Steered) return false;
        Steered = false;
        if (lift.Foot == lift.Target) return false;     // arrived, the game has stopped the lift
        lift.Dy = (_velocity + lift.Dir * lift.Push) * friction;
        return true;
    }

    // Both lifts make the same trip and this one is a round trip ahead. Take the host's velocity now, while the lead is still
    // small, and lose the lead over the next ticks. At full speed the same lead would be several cells.
    private Verdict Meet(long now, ref LiftMotion lift, in LiftMotion state, double tolerance)
    {
        double lead = (lift.Foot - state.Foot) * lift.Dir;
        if (!SameTrip(lift, state) || !(lead < _ahead) || !(lead > -SnapPx)) return End(Verdict.Ordinary);
        _ahead = AheadPx;
        _silentAt = now + SilenceMs;
        // Later STATEs differ by up to one tick of travel. Only a real change, such as a hitch of the host, starts again.
        if (_measured && Math.Abs(lead - _lead) <= tolerance)
        {
            if (Stage == Phase.Blending) Blend(ref lift);
            return Verdict.Native;
        }
        _measured = true;
        _lead = lead;
        _left = BlendTicks;
        if (lift.Foot != lift.Target)
        {
            lift.Dy = state.Dy;
            lift.Bdy = state.Bdy;
        }
        Stage = Phase.Blending;
        Blend(ref lift);
        return Verdict.Native;
    }

    private void Blend(ref LiftMotion lift)
    {
        // A platform that is already there waits for the host's stop.
        if (lift.Foot == lift.Target) return;
        double step = Math.Max(0, (lift.Dy + lift.Bdy) * lift.Dir + lift.Push) * CellPx;
        // Never backwards, and never slower than half of the lift's own pace. A long lead takes more than the 150 ms. Forwards it
        // stops short of the floor: only the game's own arrival ends the motion, and it covers the last 10 px.
        double shift = _lead > 0
            ? Math.Min(_lead / _left, step / 2)
            : -Math.Min(-_lead / _left, Math.Max(0, Math.Abs(lift.Target - lift.Foot) - step - 1));
        _lead -= shift;
        if (_left > 1) _left--;
        _velocity = lift.Dy;
        lift.Dy -= lift.Dir * shift / CellPx;
        Steered = shift != 0;
        if (Math.Abs(_lead) >= 0.01) return;
        _lead = 0;
        Stage = Phase.Following;
    }

    private Verdict TakeBack(long now, ref LiftMotion lift, LiftMotion? state, in LiftMotion truth, double tolerance)
    {
        if (SameTrip(lift, truth))
        {
            // The host is already on this very trip for somebody else. Its next STATE is as good as an echo.
            if (state is { } same) return Meet(now, ref lift, same, tolerance);
            Stage = Phase.Blending;
            _silentAt = now + SilenceMs;
            return Verdict.Native;
        }
        if (truth.Moving || truth.Foot != truth.Target) return End(Verdict.Restore);
        Stage = Phase.Returning;
        _target = lift.Target;
        _dir = lift.Dir;
        _left = Math.Max(BlendTicks, (int)Math.Ceiling(Math.Min(1000, Math.Abs(truth.Foot - lift.Foot) / CellPx)));
        return Return(ref lift, truth);
    }

    private Verdict Return(ref LiftMotion lift, in LiftMotion truth)
    {
        double rest = truth.Foot - lift.Foot;
        // Done, or the host's lift came to rest somewhere else in the meantime.
        if (Math.Abs(rest) < 0.01 || Math.Abs(rest) > _left * CellPx + 0.01) return End(Verdict.Restore);
        lift.Target = truth.Target;
        // Without a direction the game cannot play its arrival, which jumps the last 10 px and shakes the camera.
        lift.Dir = 0;
        lift.Bdy = 0;
        lift.Dy = rest / _left / CellPx - (rest > 0 ? lift.Push : -lift.Push);
        Landing = --_left == 0;
        return Verdict.Native;
    }

    private static bool SameTrip(in LiftMotion lift, in LiftMotion state) =>
        state.Moving && state.Dir == lift.Dir && state.Target == lift.Target;

    private void Decide(Result outcome, double error)
    {
        Outcome = outcome;
        CorrectionPx = Math.Abs(error);
    }

    private Verdict End(Verdict verdict)
    {
        Stage = Phase.Over;
        return verdict;
    }
}
