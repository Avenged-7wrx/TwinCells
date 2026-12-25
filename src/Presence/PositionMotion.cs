using System;
using System.Diagnostics;

namespace TwinCells.Presence;

internal readonly record struct PositionPose(double X, double Y, int Dir, string? Level);

// Single owner on the game thread. A rejected attempt consumes its deadline, never its pose.
internal sealed class PositionProducer
{
    internal const int Rate = 30;
    internal static readonly long Period = Stopwatch.Frequency / Rate;
    internal static readonly long Idle = Stopwatch.Frequency / 10;
    private PositionPose _latest, _lastAttempt;
    private bool _offered, _hasSent, _dirty, _force;
    private int _repeats;
    private long _due, _lastSent, _lastChange, _edgeAvailable, _lastIdleSlot;
    private long _origin, _retryAt, _retryCreditAt, _turnUntil;
    internal long TimeSinceStart(long now) => now - _origin;
    private int _xSign, _ySign;
    private bool _moving, _pacedRepeats, _idleConfirmed, _retried;
    internal long Offers, Supersessions;
    internal void Force() => _force = true;

    internal bool Offer(PositionPose pose, long now, bool limited, bool retry)
    {
        Offers++;
        if (!double.IsFinite(pose.X) || !double.IsFinite(pose.Y)) return false;
        if (!_offered) _origin = _retryCreditAt = now;
        bool immediate = !_offered || _force || pose.Level != _latest.Level;
        int dx = pose.X.CompareTo(_latest.X), dy = pose.Y.CompareTo(_latest.Y);
        bool changed = _offered && !immediate && (dx != 0 || dy != 0);
        // A pure turn paces confirmations without changing the last translation or its signs.
        bool edge = !immediate && dx == 0 && dy == 0 && pose.Dir != _latest.Dir;
        if (edge) _pacedRepeats = true;
        if (changed)
        {
            // Quantized coordinates can repeat between video frames. One stationary frame
            // is not a stop. A genuine start or reversal can borrow the next cadence slot.
            bool rested = _hasSent && now - _lastChange >= 2 * Period;
            edge = rested || (_moving && (dx * _xSign < 0 || dy * _ySign < 0));
            if (dx != 0 || rested) _xSign = dx;
            if (dy != 0 || rested) _ySign = dy;
            _lastChange = now;
            _moving = _pacedRepeats = true;
        }
        if (immediate)
        {
            _turnUntil = 0;
            _xSign = _ySign = 0;
            _moving = _pacedRepeats = _idleConfirmed = false;
            _lastChange = now;
        }
        if (_dirty && _offered && pose != _latest) Supersessions++;
        _dirty |= immediate || retry || !_hasSent || pose != _lastAttempt;
        _latest = pose;
        _offered = true;
        _force = false;
        if (limited && !immediate)
        {
            // Quantized feet can move a frame after facing changes. Preserve that first
            // displacement even if the turn advanced the deadline across a cadence slot.
            if (changed && now < _turnUntil)
            {
                _turnUntil = 0;
                return true;
            }
            // Spend one unused send slot on a newer pose during an outage. An
            // unchanged rejected pose needs no second format or writer probe here.
            if (_retryAt != 0 && !_retried && now >= _retryAt && now < _due &&
                now >= _retryCreditAt && now - _lastSent >= Period && pose != _lastAttempt)
            {
                _retried = true;
                _due = now + Period;
                return true;
            }
            // Finish charges every attempt. While ahead of cadence, leave further speculative
            // turns to the ordinary slot so alternating turns and starts cannot outrun 30 Hz.
            if (now < _due && _dirty && edge && now >= _edgeAvailable &&
                (changed || _retryCreditAt <= _due))
            {
                _edgeAvailable = _due + Period;
                _due += Period;
                if (!changed) _turnUntil = _due;
                return true;
            }
            if (_dirty || (_pacedRepeats && _repeats > 0))
            {
                // After movement, space the two trailing confirmations so short
                // plateaus between quantized poses do not spend a moving slot.
                if (now < _due || (!_dirty && now - _lastSent < 2 * Period)) return false;
            }
            else if (_repeats == 0)
            {
                // Keep the 100 ms idle slots for motion-edge borrowing. A wire
                // refresh at 120 ms must not move a start or its following turn.
                if (now - _lastIdleSlot >= Idle)
                {
                    _lastIdleSlot = now;
                    AdvanceDeadline(now);
                }
                return now - _lastSent >= (_idleConfirmed ? Idle + Idle / 5 : Idle);
            }
        }
        if (immediate) _due = now + Period;
        else AdvanceDeadline(now);
        return true;
    }

    private void AdvanceDeadline(long now)
    {
        // Carry the monotonic cadence through fractional frame periods. Missed slots expire.
        if (now >= _due) _due = now + Period - (now - _due) % Period;
    }

    internal void Finish(bool allAdmitted, long now)
    {
        _lastAttempt = _latest;
        // Charge every writer attempt, including a refusal. At most one spare
        // attempt can accumulate while offers are skipped.
        _retryCreditAt = Math.Max(now, _retryCreditAt + Period);
        if (!allAdmitted)
        {
            _dirty = true;
            if (!_retried) _retryAt = now + Period / 2;
            AdvanceDeadline(now);
            return;
        }
        _retryAt = 0;
        _retried = false;
        _idleConfirmed = !_dirty && _repeats == 0;
        if (!_idleConfirmed) _lastIdleSlot = now;
        if (_dirty) _repeats = 2;
        else if (_repeats > 0) _repeats--;
        _dirty = false;
        _hasSent = true;
        _lastSent = now;
    }
}

// The first two POS of a burst can be lost. Supply observed horizontal feet while
// the next sender step could put the visible rider more than a cell behind.
internal struct HorizontalMotionEdges
{
    private bool _ready;
    private long _time, _segment, _generation, _nextStart;
    private double _x, _y, _reportedX;
    private long _launch;
    private string? _level;
    private int _fast; // Last speed sent to seven-field peers.
    internal long LegacyOnset { get; private set; }

    internal bool Observe(long now, PositionPose pose, long segment, long generation, out long onset, out int speed,
        bool positionSent = false)
    {
        onset = now;
        LegacyOnset = -1;
        speed = 0;
        if (!double.IsFinite(pose.X) || !double.IsFinite(pose.Y))
        {
            _ready = false;
            return false;
        }
        long dt = now - _time;
        bool sameWorld = _ready && _level == pose.Level && _segment == segment && _generation == generation;
        // After the two launch slots, a successful POS already reports these feet.
        bool covered = positionSent && now - _launch > 2 * PositionProducer.Period;
        if (covered) _reportedX = pose.X;
        if (sameWorld && dt >= 0 && dt < Stopwatch.Frequency / 110) return false;
        long previousTime = _time;
        double step = pose.X - _x;
        // A running burst can span a missed sender frame. Its next measured displacement
        // distinguishes continued travel from a stop over the 100 ms burst interval.
        long maxInterval = Stopwatch.Frequency / (_fast == 0 ? 20 : 10);
        double vx = sameWorld && dt > 0 && dt <= maxInterval
            ? (pose.X - _x) * Stopwatch.Frequency / dt : 0;
        bool horizontal = sameWorld && Math.Abs(pose.Y - _y) <= .5;
        _ready = true;
        _time = now; _x = pose.X; _y = pose.Y;
        _level = pose.Level; _segment = segment; _generation = generation;
        if (!sameWorld) { _fast = 0; _nextStart = now; return false; }
        // Hysteresis keeps quantized 60 Hz velocities around the threshold from
        // generating a start followed by a stop at the very same rounded speed.
        bool fast = horizontal && Math.Abs(vx) >= (_fast == 0 ? 500 : 420) && Math.Abs(vx) <= 1440;
        if (!fast)
        {
            if (_fast == 0) return false;
            // End the old velocity at the start of this interval. A fix-2
            // receiver projects up to this stamp when it anchors the stop.
            onset = previousTime;
        }
        else
        {
            bool launch = _fast == 0 || Math.Sign(vx) != Math.Sign(_fast);
            bool legacyUpdate = now >= _nextStart && (launch || Math.Abs(vx - _fast) >= 160);
            if (!legacyUpdate && (launch || covered || Math.Abs(pose.X - _reportedX) + Math.Abs(step) <= 22))
                return false;

            speed = (int)Math.Round(vx);
            _reportedX = pose.X;
            if (!legacyUpdate) return true; // Sampled X does not change the legacy forecast or its deadline.
            if (launch) _launch = now;
            LegacyOnset = previousTime;
        }
        _nextStart = now + Stopwatch.Frequency / 10;
        _fast = speed;
        return true;
    }
}

internal sealed partial class PositionHistory
{
    // Field ten stays readable by tune 1. Field eleven supplies the remaining bits.
    // -1 is absent. Values below -1 preserve a narrow stamp through an upgraded relay.
    internal const string Digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_";
    private static readonly long Hz = Stopwatch.Frequency;
    // Presence also compiles on its own. SwitchTable.Describe registers this inner name.
    internal static readonly char Variant = Environment.GetEnvironmentVariable("TC_PLAYOUT_VARIANT") switch
    {
        "B" => 'B', "C" => 'C', _ => 'A'
    };
    private static readonly double PredictionHorizon = .080 * Hz;
    private static readonly double ShortPrediction = .032 * Hz;
    private const double PredictionLimit = 2.76, PredictionKnee = 2.4;
    private const double CorrectionSpeed = 320, UnconfirmedCorrectionSpeed = 160;
    private const double SmallError = 6, SegmentJump = 96;
    internal static long Stamp(long ticks) => ticks / Hz * 1000 + ticks % Hz * 1000 / Hz;

    internal static int WriteClock(long stamp, Span<char> field)
    {
        long value = stamp >= 0 ? stamp : -2 - stamp;
        field[0] = Digits[(int)(value >> 6 & 63)];
        field[1] = Digits[(int)(value & 63)];
        if (stamp < 0) return 2;
        field[2] = '|';
        value >>= 12;
        int end = 3;
        // The high word is little-endian base 64. Zero still identifies a full stamp.
        do
        {
            field[end++] = Digits[(int)(value & 63)];
            value >>= 6;
        } while (value > 0);
        return end;
    }

    internal static bool TryClock(string low, string? high, out long stamp)
    {
        stamp = -1;
        if (low.Length != 2) return false;
        int a = Digits.IndexOf(low[0]), b = Digits.IndexOf(low[1]);
        if (a < 0 || b < 0) return false;
        long value = a * 64 + b;
        if (high == null) { stamp = -2 - value; return true; }
        if (high.Length is < 1 or > 9 || (high.Length > 1 && high[^1] == '0')) return false;
        for (int i = 0, shift = 12; i < high.Length; i++, shift += 6)
        {
            int digit = Digits.IndexOf(high[i]);
            if (digit < 0 || (shift == 60 && digit > 7)) return false;
            value |= (long)digit << shift;
        }
        stamp = value;
        return true;
    }

    private readonly (long Time, double X, double Y, long Seq, int Dir)[] _samples = new (long, double, double, long, int)[12];
    private int _head, _count;
    internal int Count => _count;
    private long _stamp = -1, _arrival, _lastRead, _bucketStart, _motionInterval, _previousInterval;
    private double _floor, _jitter, _min, _max, _previousMin, _previousMax;
    private readonly DelayWindow? _window = Variant == 'B' ? new() : null;
    private double _cursor, _drawX, _drawY;
    private bool _reading, _recovering, _lost;
    private bool _displayed, _cut, _pinChanged, _repayingGap;
    private long _displayTime, _revealStart, _transition;
    // Newest receipt already on the sprite. A frame clock can stamp a draw before it.
    private long _drawnArrival;
    private double _displayX, _displayY, _targetX, _targetY, _frameSeconds;
    private double _pinOffsetX, _pinOffsetY;
    private long _edgeStamp = -1;
    private double _edgeX, _edgeTime;
    private int _edgeSpeed;
    private bool _edgeActive, _followingEdge, _rapidCorrection;
    internal long SoftTransition { get; private set; }
    internal bool Pinned { get; private set; }
    internal void Reveal()
    {
        _cut = true;
        if (_window != null) _window.Fast = false;
    }
    internal void SetPin(bool pinned)
    {
        if (pinned == Pinned) return;
        Pinned = pinned;
        if (_window != null) _window.Fast = false;
        if (pinned) _edgeActive = false;
        _pinChanged = true;
    }
    // The sample endpoints which contributed to the last sprite placement (also usable by QA).
    internal long Left { get; private set; }
    internal long Right { get; private set; }
    internal double Weight { get; private set; }
    // The existing placement adapter reads the result alongside Left/Right without
    // changing the NetNode.Position signatures or evaluating the motion a second time.
    private int _dir;
    internal int Dir => _dir;
    internal long CutRevision { get; private set; }
    internal long? ArrivalBeforeClear { get; private set; }
    // Receipt of the last sample that faced another way than its predecessor on this path.
    // Later confirmations can drain in the same frame and must not date the turn.
    internal long? TurnArrival { get; private set; }
    internal long LatestSampleTime => _count == 0 ? 0 : _samples[_head].Time;
    internal bool CursorReached(long now, long sample) =>
        _count < 2 || Pinned || PreviewCursor(now) >= sample;
    internal bool Stationary
    {
        get
        {
            if (_count < 2) return false;
            var previous = _samples[(_head - 1 + _samples.Length) % _samples.Length];
            return _samples[_head].X == previous.X && _samples[_head].Y == previous.Y;
        }
    }

    internal void Clear()
    {
        ArrivalBeforeClear = _count == 0 ? null : _arrival;
        TurnArrival = null;
        ObserveSequence(0, 0, 0);
        Pinned = false;
        _pinChanged = false;
        _cut = true;
        ResetSamples(cut: true);
    }

    private void ResetSamples(bool cut)
    {
        // LEVEL can already have cut the old history before the first POS of the new level.
        if (cut && _count != 0) CutRevision++;
        _count = 0;
        _repayingGap = false;
        _edgeStamp = -1;
        _edgeActive = _followingEdge = _rapidCorrection = false;
        _motionInterval = _previousInterval = 0;
        _stamp = -1;
        _reading = _recovering = _lost = false;
        _floor = _jitter = _min = _max = 0;
        _window?.Reset();
        _previousMin = double.PositiveInfinity;
        _previousMax = double.NegativeInfinity;
        Left = Right = 0;
        _dir = 0;
        Weight = 0;
    }

    internal void Add(long time, double x, double y) => Add(time, x, y, -1, 0);

    internal bool ChangeHorizontalVelocity(long stamp, int speed, double? observedX = null)
    {
        if (_stamp < 0 || stamp < 0 || stamp <= _edgeStamp || Math.Abs((double)speed) > 1440 ||
            Math.Abs((double)stamp - _stamp) > 200) return false;
        var end = _samples[_head];
        if (observedX.HasValue && (!double.IsFinite(observedX.Value) || speed == 0 ||
            Math.Abs(observedX.Value - end.X) > Math.Min(SegmentJump, 3 + 1440 * (Math.Abs(stamp - _stamp) + 2) / 1000.0))) return false;
        if (_count >= 2 && _stamp > stamp)
        {
            var previous = _samples[(_head - 1 + _samples.Length) % _samples.Length];
            double ms = (end.Time - previous.Time) * 1000.0 / Hz;
            if (_stamp - ms >= stamp && !MatchesVelocity(end.X - previous.X, speed, ms)) return false;
        }
        double onset = end.Time + (stamp - _stamp) * (Hz / 1000.0);
        // Older velocity-only peers still describe direction. Only a POS or an
        // explicitly witnessed X can advance the endpoint, including when a stop is lost.
        _edgeX = observedX ?? end.X;
        _edgeTime = onset;
        _window?.Steer(speed);
        _edgeSpeed = speed;
        _edgeStamp = stamp;
        _edgeActive = !Pinned && (observedX.HasValue || speed == 0);
        return true;
    }

    private double EdgeX(double time)
    {
        var end = _samples[_head];
        double anchor = Math.Max(end.Time, _edgeTime);
        double x = end.Time >= _edgeTime ? end.X : _edgeX;
        return x + _edgeSpeed * Math.Clamp(time - anchor, -.033 * Hz, 0) / Hz;
    }

    private static bool MatchesVelocity(double travel, int speed, double ms)
    {
        double expected = speed * ms / 1000;
        return Math.Abs(travel - expected) <= 3 + .25 * Math.Abs(expected);
    }

    // Full builds observe every retained endpoint, even equal-time replacements.
    // Only Clear cuts the sequence stream. A clock reanchor can itself follow loss.
    partial void ObserveSequence(long sequence, long arrival, long stamp);

    internal void Add(long arrival, double x, double y, long stamp, long seq) =>
        Add(arrival, x, y, stamp, seq, 1);

    internal void Add(long arrival, double x, double y, long stamp, long seq, int dir)
    {
        ObserveSequence(seq, arrival, stamp);
        long time = arrival;
        if (_count != 0)
        {
            var last = _samples[_head];
            long elapsed = arrival - _arrival;
            long ms = stamp >= 0 && _stamp >= 0 ? stamp - _stamp : 0;
            bool newerEdge = _edgeStamp > _stamp;
            long sinceEdge = stamp - Math.Max(_stamp, _edgeStamp);
            double edgeTravel = x - (newerEdge ? _edgeX : last.X);
            if (_window != null && (dir != last.Dir || (x - last.X) * _edgeSpeed < 0)) _window.Fast = false;
            // When the stop and last POS share a stamp, the next POS can still
            // contain the final fraction of horizontal travel. A change in Y
            // already identifies a new trajectory on that first sample.
            if (_edgeActive && _edgeSpeed == 0 && !newerEdge && sinceEdge > 0 &&
                (Math.Abs(y - last.Y) > .00001 || (_edgeStamp < _stamp && Math.Abs(edgeTravel) > .00001)))
                _edgeActive = false;
            else if (_edgeActive && _edgeSpeed != 0 && sinceEdge > 0 && !MatchesVelocity(edgeTravel, _edgeSpeed, sinceEdge))
            {
                // A shortened interval can be the final moving POS. Retire its velocity
                // at these accepted feet; the ordinary predictor still has the old fast segment.
                _edgeActive = edgeTravel * _edgeSpeed >= 0 && y == last.Y;
                _edgeSpeed = 0;
                _edgeTime = last.Time + ms * (Hz / 1000.0);
                _edgeX = x;
            }
            bool jump = Math.Abs(x - last.X) > SegmentJump || Math.Abs(y - last.Y) > SegmentJump;
            bool restart = jump || (_stamp < 0) != (stamp < 0) || elapsed > Hz / 4 || ms is < 0 or > 250;
            // A cut starts another path, so its first direction is not a turn. A clock
            // restart keeps the path: only the older turns are gone.
            if (dir != last.Dir && (!jump || Pinned)) TurnArrival = arrival;
            else if (restart) TurnArrival = null;
            if (restart)
            {
                // A missing interval gives us no path across a large spatial discontinuity.
                // A nearby clock reanchor still repays its residual on the visible sprite.
                // While pinned the platform supplies the visible position. Its own
                // displacement is checked at placement, even if the POS stream stalls.
                _cut |= jump && !Pinned;
                ResetSamples(cut: jump && !Pinned);
                _repayingGap = _displayed && !_cut && !Pinned;
            }
            else
            {
                if (stamp >= 0)
                {
                    time = last.Time + ms * Hz / 1000;
                    if (ms > 0)
                    {
                        // Within one stamp quantum the local interval gives the finer
                        // speed estimate. A compressed arrival must use sender time.
                        long interval = time - last.Time;
                        _previousInterval = _motionInterval;
                        _motionInterval = Math.Abs(elapsed - interval) < Hz / 1000 ? elapsed : interval;
                    }
                    TrackClock(arrival, arrival - time, Math.Max(0, elapsed));
                    if (_reading && _cursor > last.Time)
                    {
                        _recovering = true;
                        // Idle confirmations are deliberately more than two slots apart.
                        // Only a missing sequence identifies a dropped moving sample.
                        if (x == last.X && y == last.Y) _lost = false;
                        else if (seq - last.Seq > 1) _lost = true;
                    }
                }
                if (time <= last.Time)
                {
                    _samples[_head] = (last.Time, x, y, seq, dir);
                    _arrival = Math.Max(arrival, _arrival);
                    _stamp = stamp;
                    return;
                }
            }
        }
        if (_count == 0)
        {
            _window?.Start(arrival);
            _bucketStart = arrival;
            _previousMin = double.PositiveInfinity;
            _previousMax = double.NegativeInfinity;
        }
        _head = (_head + 1) % _samples.Length;
        _samples[_head] = (time, x, y, seq, dir);
        _count = Math.Min(_count + 1, stamp < 0 ? 4 : _samples.Length);
        _arrival = arrival;
        _stamp = stamp;
    }

    // Only B needs this storage. Keep the original offsets so that a changing path
    // floor applies equally to old and new arrivals. Include zero excess delay in
    // the population, otherwise an isolated spike on a quiet link is the whole p90.
    private sealed class DelayWindow
    {
        private readonly (long Arrival, double Offset)[] _ring = new (long, double)[64];
        private int _next, _count;
        private double _releaseRate;
        private int _heading;
        internal bool Fast;

        internal void Reset()
        {
            _count = _next = _heading = 0;
            _releaseRate = 0;
            Fast = false;
        }

        // A stop ends the run it belongs to and keeps the entry it earned. Only the
        // opposite heading starts a new run, also when a stop came in between.
        internal void Steer(int speed)
        {
            if (speed == 0) return;
            if (Math.Sign(speed) == -_heading) Fast = false;
            _heading = Math.Sign(speed);
        }

        internal void Start(long arrival)
        {
            _ring[0] = (arrival, 0);
            _count = _next = 1;
        }

        internal double Track(long arrival, double offset, double floor, long elapsed, double jitter, bool late)
        {
            _ring[_next] = (arrival, offset);
            _next = (_next + 1) % _ring.Length;
            _count = Math.Min(_count + 1, _ring.Length);
            // Nearest rank p90 is at most seventh from the top in 64 samples.
            Span<double> top = stackalloc double[7];
            int n = 0;
            for (int i = 0; i < _count; i++)
            {
                var sample = _ring[i];
                if (arrival - sample.Arrival >= Hz) continue;
                int j = Math.Min(n++, top.Length);
                while (j > 0 && top[j - 1] < sample.Offset)
                {
                    if (j < top.Length) top[j] = top[j - 1];
                    j--;
                }
                if (j < top.Length) top[j] = sample.Offset;
            }
            double target = Math.Max(0, top[n / 10] - floor);
            if (late && offset - floor > jitter)
            {
                _releaseRate = 0;
                return Math.Max(target, offset - floor);
            }
            // Linear release in arrival time. A compressed batch cannot spend the
            // same interval twice. Larger drops can steepen the current descent.
            _releaseRate = Math.Max(_releaseRate, (jitter - target) / (.300 * Hz));
            double next = Math.Max(target, jitter - elapsed * _releaseRate);
            if (next == target) _releaseRate = 0;
            return next;
        }
    }

    private void TrackClock(long arrival, double offset, long elapsed)
    {
        // Two one-second buckets expire both sides of a persistent path change.
        // A 2.5 ms/s slew follows slow oscillators between quiet samples.
        if (arrival - _bucketStart >= Hz)
        {
            _previousMin = _min;
            _previousMax = _max;
            _min = _max = offset;
            _bucketStart = arrival;
        }
        _min = Math.Min(_min, offset);
        _max = Math.Max(_max, offset);
        double oldFloor = _floor;
        _floor = Math.Min(offset, Math.Max(Math.Min(_previousMin, _min), _floor + .0025 * elapsed));
        if (_window != null)
        {
            // Check the previous draw and the unsaturated cursor at receipt. Its
            // 32 ms prediction cap alone cannot reach a normal 33 ms POS interval.
            double reserve = Math.Min(.150 * Hz, .040 * Hz + .72 * _jitter) - Math.Max(0, .0395 * Hz - _jitter);
            bool late = _reading && (arrival - offset < _cursor || offset - _floor > reserve);
            // A rising floor reduces the same excess immediately, without a second slew.
            double prior = Math.Max(0, _jitter - Math.Max(0, _floor - oldFloor));
            _jitter = _window.Track(arrival, offset, _floor, elapsed, prior, late);
            return;
        }
        _jitter = Math.Min(Math.Max(_previousMax, _max) - _floor,
            Math.Max(offset - _floor, _jitter - .04 * elapsed));
    }

    // A cinematic snapshot precedes placement. Project the same bounded cursor without
    // advancing the reader, consuming a correction, or using the extra prediction tail.
    private double CursorAt(long now, out double desired)
    {
        if (_stamp < 0) return desired = now - PositionProducer.Period;
        var newest = _samples[_head];
        double delay = Math.Clamp(.040 * Hz + .72 * _jitter, .040 * Hz, .150 * Hz);
        double lead = Math.Max(0, .0395 * Hz - _jitter);
        if (Variant == 'C') lead = Math.Max(0, lead - PositionProducer.Period);
        desired = now - _floor - delay + lead;
        if (!_reading) return Math.Min(desired, newest.Time);
        double dt = Math.Max(0, now - _lastRead);
        double horizon = Stationary ? double.PositiveInfinity : newest.Time + ShortPrediction;
        return Math.Min(horizon, _cursor + Math.Clamp(desired - _cursor, .75 * dt, 2 * dt));
    }

    private double PreviewCursor(long now)
    {
        if (_pinChanged && !Pinned) return _samples[_head].Time;
        now = Math.Max(now, _displayTime);
        if (_reading && _lastRead == now) return _cursor;
        return CursorAt(now, out _);
    }

    // Below 5 ms of jitter the cursor is close enough to the reader to play an edge at once.
    // C keeps the cursor a send period further back on purpose, so there the edge waits for it.
    // An untimed or lone sample has no such delay.
    internal double AnimationThrough(long now) =>
        _jitter < .005 * Hz && (Variant != 'C' || _stamp < 0 || _count < 2) ? double.PositiveInfinity :
        _floor + PreviewCursor(now);

    internal int PreviewDir(long now, int latest)
    {
        if (_count < 2 || Pinned) return latest;
        if (_displayed && _displayTime == now) return Dir;
        double target = PreviewCursor(now);
        int index = _head;
        for (int i = 1; i < _count && target < _samples[index].Time; i++)
            index = (index - 1 + _samples.Length) % _samples.Length;
        return FacingAt(index);
    }

    // At rest use the last turn at these feet. Stop at the first displacement, so the turn
    // neither leads motion into the stop nor disappears when the next run sample arrives.
    private int FacingAt(int index)
    {
        while (index != _head)
        {
            int next = (index + 1) % _samples.Length;
            if (_samples[index].X != _samples[next].X || _samples[index].Y != _samples[next].Y) break;
            index = next;
        }
        return _samples[index].Dir;
    }

    internal bool Read(long now, out double x, out double y, Func<int,int,bool>? solid = null) =>
        Read(now, out x, out y, out _dir, solid);

    internal bool Read(long now, out double x, out double y, out int dir, Func<int,int,bool>? solid = null)
    {
        x = y = 0;
        dir = 0;
        if (_count == 0) return false;
        var newest = _samples[_head];
        double target = CursorAt(now, out double desired);
        if (_stamp >= 0)
        {
            double dt = Math.Max(0, now - _lastRead);
            _cursor = target;
            // Extra dead reckoning must not consume interpolation time. A late batch can
            // still contain the part of its sender timeline we have only predicted.
            double sampleTime = _cursor == newest.Time + ShortPrediction
                ? Math.Clamp(desired, _cursor, newest.Time + PredictionHorizon) : _cursor;
            Evaluate(sampleTime, out x, out y, out dir, solid);
            if (_recovering && _count > 1)
            {
                var previous = _samples[(_head - 1 + _samples.Length) % _samples.Length];
                double dx = newest.X - previous.X, dy = newest.Y - previous.Y;
                double travel = Math.Sqrt(dx * dx + dy * dy) * dt / Math.Max(1, _motionInterval);
                // On loss, only the part of six pixels left after normal travel is
                // available for correction. Unpaid distance stays on subsequent frames.
                double spare = _lost && travel < 480 * dt / Hz ? Math.Max(0, 5.95 - travel) : 3.0;
                if (_count >= 3 && _previousInterval > 0 && Math.Abs(dx) >= 24 && travel >= 600 * dt / Hz && dy == 0)
                {
                    var older = _samples[(_head - 2 + _samples.Length) % _samples.Length];
                    // A single accelerating interval may also be a forward correction.
                    double prior = (previous.X - older.X) * _motionInterval / _previousInterval;
                    if (Math.Abs(dx) > 1.4 * Math.Abs(prior))
                        spare = Math.Min(1, spare);
                    else if (Math.Abs(dx - prior) <= .25 * Math.Abs(dx))
                    {
                        // Two matching fast intervals restore the moving path, even if a
                        // slot was lost at launch. Recovery is measured in time here.
                        _lost = false;
                        spare = CorrectionSpeed * dt / Hz;
                    }
                }
                double limit = travel + Math.Min(spare, 500 * dt / Hz);
                dx = x - _drawX;
                dy = y - _drawY;
                double distance = Math.Sqrt(dx * dx + dy * dy);
                if (distance > limit)
                {
                    x = _drawX + dx * (limit / distance);
                    y = _drawY + dy * (limit / distance);
                }
                else if (_cursor >= Math.Min(desired, newest.Time) - .001 * Hz &&
                    (!_lost || _cursor <= newest.Time))
                    _recovering = _lost = false;
            }
            _reading = true;
            _lastRead = now;
            _drawX = x;
            _drawY = y;
            return true;
        }
        Evaluate(target, out x, out y, out dir, null);
        return true;
    }

    // The raw shell and history endpoints can reanchor immediately. Only this sprite pivot
    // carries unpaid displacement across a reanchor, including a long receive gap.
    internal void Present(long now, bool interpolate, double rawX, double rawY, double offset,
        Func<int,int,bool>? solid, out double x, out double y, out double opacity, bool owned = false,
        bool waitingForView = false) =>
        Present(now, interpolate, rawX, rawY, offset, solid, out x, out y, out opacity, out _dir, owned, waitingForView);

    internal void Present(long now, bool interpolate, double rawX, double rawY, double offset,
        Func<int,int,bool>? solid, out double x, out double y, out double opacity, out int dir, bool owned = false,
        bool waitingForView = false)
    {
        now = Math.Max(now, _displayTime);
        x = rawX;
        y = rawY;
        dir = _count == 0 ? 0 : _samples[_head].Dir;
        // The ordinary pass runs before the lift postfix. Keep the last confirmed lift
        // pivot until the postfix supplies the new one or releases the pin.
        if (waitingForView || (Pinned && !owned))
        {
            x = _displayed ? _displayX : rawX;
            y = _displayed ? _displayY : rawY;
            opacity = _displayed ? Math.Clamp((now - _revealStart) / (.100 * Hz), 0, 1) : 0;
            SoftTransition = !_displayed ? _transition + 1 : opacity < 1 ? _transition : 0;
            return;
        }
        if (_pinChanged && !Pinned && _count > 0)
        {
            // The platform owned the pivot while POS kept arriving. Resume at the
            // latest accepted feet, keeping the samples and their velocity for the next draw.
            _cursor = _samples[_head].Time;
            _lastRead = now;
            _reading = true;
            _recovering = _lost = false;
            Evaluate(_cursor, out _drawX, out _drawY, out dir, null);
            if (interpolate)
            {
                x = _drawX;
                y = _drawY + offset;
            }
        }
        else if (interpolate && Read(now, out var sampleX, out var sampleY, out dir, solid))
        {
            x = sampleX;
            y = sampleY + offset;
        }
        else if (Pinned && owned && _count > 0 && rawX == _samples[_head].X &&
            Read(now, out double riderX, out _, out dir, solid))
        {
            // The lift owns height. The rider still walks across the platform between POS.
            x = riderX;
        }
        _followingEdge = false;
        if (_window != null && !_edgeActive) _window.Fast = false;
        if (interpolate && !Pinned && _edgeActive)
        {
            var end = _samples[_head];
            // Play measured travel 12 ms behind the sender on a stable connection.
            // Jittered paths keep their ordinary playout buffer. Never advance on a stale cue.
            double time = now - _floor - .012 * Hz - _jitter;
            if (time - Math.Max(end.Time, _edgeTime) > .090 * Hz)
                _edgeSpeed = 0;
            bool follow = _jitter < .012 * Hz;
            if (_window != null)
                follow = _window.Fast = _window.Fast ? _jitter <= .014 * Hz : _jitter < .010 * Hz;
            if (follow)
            {
                x = EdgeX(time);
                if (solid != null)
                {
                    // A missing moving POS can leave more than one cell to sweep.
                    double start = end.X, feet = end.Y, distance = Math.Clamp(x - end.X, -96, 96);
                    int steps = (int)Math.Ceiling(Math.Abs(distance) / 24);
                    for (int i = 1; i <= steps; i++)
                    {
                        double step = end.X + distance * i / steps;
                        x = step;
                        ClipPrediction(start, feet, ref x, ref feet, solid);
                        if (x != step) break;
                        start = step;
                    }
                }
                _followingEdge = true;
            }
            else
            {
                double limit = end.Time >= _edgeTime ? end.X : _edgeX;
                if (_edgeSpeed > 0) x = Math.Min(x, limit);
                else if (_edgeSpeed < 0) x = Math.Max(x, limit);
            }
        }
        else if (Variant == 'C' && interpolate && !Pinned && _count >= 2 && _stamp >= 0 &&
            _jitter < .005 * Hz && _motionInterval > 0 && _motionInterval <= 1.25 * PositionProducer.Period)
        {
            // A clean dash can cross a whole cell per POS with no fast-X cue.
            // Keep the delayed cursor, but preview enough of the witnessed segment
            // to leave a cell of headroom (including 2 px for stamp rounding).
            var end = _samples[_head];
            var mid = _samples[(_head - 1 + _samples.Length) % _samples.Length];
            double travel = end.X - mid.X;
            if (end.Y == mid.Y && Math.Abs(travel) >= 24 && (end.X - x) * travel > 0)
            {
                double age = Math.Max(0, now - _arrival);
                double lag = Math.Max(0, 22 - Math.Abs(travel) * age / _motionInterval);
                x = end.X - Math.CopySign(Math.Min(lag, Math.Abs(end.X - x)), travel);
            }
        }
        double changeX = x - _targetX, changeY = y - _targetY;
        _targetX = x;
        _targetY = y;
        double dx = x - _displayX, dy = y - _displayY;
        bool pinJump = (_pinChanged || Pinned) &&
            (Math.Abs(dx) > SegmentJump || Math.Abs(dy) > SegmentJump);
        bool handoff = _pinChanged;
        bool releasing = handoff && !Pinned;
        _pinChanged = false;
        if (_cut || !_displayed || pinJump)
        {
            _cut = false;
            _pinOffsetX = _pinOffsetY = 0;
            _repayingGap = false;
            _displayed = true;
            _revealStart = now;
            _transition++;
        }
        else if (owned && Pinned)
        {
            // The ordinary draw and lift postfix can share a timestamp. Preserve the
            // visible pivot on acquisition, then follow all lift travel while the offset drains.
            if (handoff)
            {
                _pinOffsetX = -dx;
                _pinOffsetY = -dy;
            }
            if (_pinOffsetX != 0 || _pinOffsetY != 0)
            {
                double repayX = _pinOffsetX, repayY = _pinOffsetY;
                double seconds = Math.Min((now - _displayTime) / (double)Hz, 1.0 / PositionProducer.Rate);
                LimitVector(ref repayX, ref repayY, UnconfirmedCorrectionSpeed * seconds);
                _pinOffsetX -= repayX;
                _pinOffsetY -= repayY;
                x += _pinOffsetX;
                y += _pinOffsetY;
            }
        }
        else if (!owned)
        {
            double elapsed = (now - _displayTime) / (double)Hz;
            double correctionTime = elapsed;
            double lateFraction = 0;
            if (elapsed > 0)
            {
                double cadence = _frameSeconds > 0 ? _frameSeconds : Math.Min(elapsed, 1.0 / PositionProducer.Rate);
                _frameSeconds = cadence + .15 * (Math.Min(elapsed, .100) - cadence);
                correctionTime = Math.Min(elapsed, Math.Max(1.0 / PositionProducer.Rate, 1.25 * cadence));
                lateFraction = Math.Max(0, 1 - 1.25 * cadence / elapsed);
            }
            if (releasing) correctionTime = 0; // A rejected postfix may re-acquire the pin on this same draw.
            if ((dx != 0 || dy != 0) &&
                BoundDisplayStep(elapsed, correctionTime, lateFraction, changeX, changeY, offset, releasing, solid, ref dx, ref dy))
            {
                // There is no observed path for the debt across this solid. Land at
                // the known endpoint and discard the old, obstructed interpolation.
                x = rawX;
                y = rawY;
                if (interpolate && _count > 0)
                {
                    var end = _samples[_head];
                    x = end.X;
                    y = end.Y + offset;
                    long stamp = _stamp;
                    // This lands on an accepted sample. Release held animation at the
                    // endpoint instead of invalidating the actor's motion segment.
                    ResetSamples(cut: false);
                    Add(_arrival, end.X, end.Y, stamp, end.Seq, end.Dir);
                    Left = end.Seq;
                    dir = end.Dir;
                }
                _targetX = x;
                _targetY = y;
                _revealStart = now;
                _transition++;
            }
            else
            {
                x = _displayX + dx;
                y = _displayY + dy;
            }
        }
        _displayTime = now;
        _drawnArrival = _arrival;
        if (x == _targetX && y == _targetY) _repayingGap = false;
        _displayX = x;
        _displayY = y;
        opacity = Math.Clamp((now - _revealStart) / (.100 * Hz), 0, 1);
        SoftTransition = opacity < 1 ? _transition : 0;
    }

    private bool BoundDisplayStep(double elapsed, double correctionTime, double lateFraction,
        double changeX, double changeY, double offset, bool releasing, Func<int,int,bool>? solid, ref double dx, ref double dy)
    {
        var end = _samples[_head];
        var mid = _samples[(_head - 1 + _samples.Length) % _samples.Length];
        bool horizontal = _count >= 2 && end.X != mid.X && end.Y == mid.Y;
        bool vertical = _count >= 2 && end.Y != mid.Y && end.X == mid.X;
        // The Boot stamp can precede a pose drained and drawn in the same frame. That
        // pose is new for one draw only. On the live clock this is the last draw time.
        long lastDraw = Math.Max(_displayTime, _drawnArrival);
        // Follow an observed turn immediately. A prediction returning to a fixed
        // coordinate must not reverse the repayment on that axis.
        if (!releasing && dx * changeX + dy * changeY < 0)
        {
            if (!_followingEdge && (!vertical || Math.Abs(dx) <= SmallError)) dx = .5 * changeX;
            if (!horizontal || Math.Abs(dy) <= SmallError) dy = .5 * changeY;
        }
        // Compare both source intervals on each axis so a single large displaced
        // POS cannot spend the speed of that displacement as normal travel.
        double baseX = 0, baseY = 0;
        bool confirmedFast = false;
        double speed = UnconfirmedCorrectionSpeed;
        if (_count >= 3 && !releasing)
        {
            var start = _samples[(_head - 2 + _samples.Length) % _samples.Length];
            double recent = Hz * elapsed / (_motionInterval > 0 ? _motionInterval : end.Time - mid.Time);
            double prior = Hz * elapsed / (_previousInterval > 0 ? _previousInterval : mid.Time - start.Time);
            if (start.X == mid.X && start.Y == mid.Y)
            {
                // A first burst after rest is indistinguishable from an isolated correction.
                // Ease into the observed segment. Only the next agreeing POS can carry its full speed.
                double sx = end.X - mid.X, sy = end.Y - mid.Y;
                double distance = Math.Sqrt(sx * sx + sy * sy);
                if (distance is >= 12 and <= 48)
                {
                    double along = (dx * sx + dy * sy) / distance;
                    double shown = ((_displayX - mid.X) * sx + (_displayY - mid.Y - offset) * sy) / distance;
                    double remainingPreview = Math.Min(16, .5 * distance + 2) - Math.Max(0, shown);
                    double step = _arrival > lastDraw ? 6 : 12;
                    double allowance = Math.Min(step - speed * correctionTime, 640 * elapsed);
                    double scale = Math.Max(0, Math.Min(along, Math.Min(remainingPreview, allowance))) / distance;
                    scale = Math.Min(scale, Math.Max(recent, PositionProducer.Rate * elapsed));
                    baseX = Math.Clamp(sx * scale, Math.Min(0, dx), Math.Max(0, dx));
                    baseY = Math.Clamp(sy * scale, Math.Min(0, dy), Math.Max(0, dy));
                }
            }
            else
            {
                var before = _samples[(_head - 3 + _samples.Length) % _samples.Length];
                baseX = SharedTravel(dx, end.X - mid.X, mid.X - start.X, recent, prior,
                    _count >= 4 && start.X == before.X, end.Seq - mid.Seq);
                baseY = SharedTravel(dy, end.Y - mid.Y, mid.Y - start.Y, recent, prior,
                    _count >= 4 && start.Y == before.Y, end.Seq - mid.Seq);
                double recentX = (end.X - mid.X) * recent, priorX = (mid.X - start.X) * prior;
                confirmedFast = horizontal && elapsed > 0 && Math.Abs(recentX) >= 600 * elapsed &&
                    Math.Abs(recentX - priorX) <= .25 * Math.Abs(recentX);
                if (horizontal || vertical)
                {
                    // A change of pace along an established axis can be a lunge or a forward
                    // correction. Until the next POS, preview at most one cell beyond the old path.
                    double desired = horizontal ? dx : dy;
                    double last = horizontal ? end.X - mid.X : end.Y - mid.Y;
                    double previous = horizontal ? mid.X - start.X : mid.Y - start.Y;
                    double ordinary = Math.Abs(previous * prior), travel = Math.Abs(last * recent);
                    if (desired * last > 0 && last * previous > 0 && Math.Abs(last) <= 48 &&
                        travel >= 600 * elapsed && travel > 1.4 * ordinary && end.Seq - mid.Seq <= 1)
                    {
                        double shown = horizontal ? _displayX - mid.X : _displayY - mid.Y - offset;
                        double accepted = Math.Max(0, (last - shown) * Math.Sign(last));
                        long interval = _motionInterval > 0 ? _motionInterval : end.Time - mid.Time;
                        double age = Math.Max(0, (lastDraw - _arrival + interval) / (double)Hz);
                        double ahead = Math.Max(0, shown * Math.Sign(last) - ordinary * age / elapsed);
                        double step = _arrival > lastDraw ? 8 : 12;
                        double extra = Math.Max(0, Math.Min(24 - ahead, step) - speed * correctionTime);
                        double credit = Math.Min(accepted, Math.Min(travel, ordinary + extra));
                        double available = Math.Max(Math.Abs(horizontal ? baseX : baseY), credit);
                        double value = Math.CopySign(Math.Min(Math.Abs(desired), available), desired);
                        if (horizontal) baseX = value;
                        else baseY = value;
                    }
                }
            }
        }
        if (_followingEdge && dx * _edgeSpeed > 0)
            baseX = Math.CopySign(Math.Min(Math.Abs(dx), Math.Abs(_edgeSpeed) * elapsed), dx);
        // Confirmed source travel and outstanding visual error use separate budgets.
        // The latter is a vector length per second, including during fast travel.
        if (dx == baseX && dy == baseY) { _rapidCorrection = _repayingGap = false; return false; }
        dx -= baseX;
        dy -= baseY;
        double remaining = dx * dx + dy * dy;
        // Small interpolation noise gets the quiet budget. A material correction
        // corroborated by the stream is repaid at twice that rate until it settles.
        if ((_count >= 2 && remaining > 48 * 48) || ((_repayingGap || confirmedFast) && remaining > SmallError * SmallError))
            _rapidCorrection = true;
        if (_rapidCorrection) speed = CorrectionSpeed;
        // A late game update can be followed immediately by the next draw. Give all
        // confirmed travel its elapsed time, and avoid stacking catch-up on that burst.
        double budget = speed * correctionTime;
        if (lateFraction > 0) budget = Math.Max(0, budget - lateFraction * Math.Sqrt(baseX * baseX + baseY * baseY));
        // When POS keeps one coordinate fixed, restore that coordinate first.
        // Jitter along the moving axis can spend the remainder of the same disk.
        if (horizontal && dy != 0) LimitTransverse(ref dy, ref dx, budget);
        else if (vertical && dx != 0) LimitTransverse(ref dx, ref dy, budget);
        else LimitVector(ref dx, ref dy, budget);
        if (remaining <= budget * budget) _rapidCorrection = false;
        if (solid != null)
        {
            double fromX = _displayX + baseX, fromY = _displayY + baseY;
            double endX = fromX + dx, endY = fromY + dy;
            double clearX = endX, clearY = endY;
            ClipPrediction(fromX, fromY, ref clearX, ref clearY, solid);
            if (clearX != endX || clearY != endY)
            {
                // A reset has no intervening samples to establish a route around this corner.
                // Clip speculative travel, but land at the accepted feet if their repayment is blocked.
                bool blockedDebt = (endX - clearX) * (end.X - clearX) > 0 ||
                    (endY - clearY) * (end.Y + offset - clearY) > 0;
                if (!releasing && blockedDebt && (_repayingGap || lastDraw - _arrival > PredictionHorizon ||
                    (_count >= 2 && end.X == mid.X && end.Y == mid.Y))) return true;
                if (!releasing && remaining > SmallError * SmallError &&
                    BeyondSolid(fromX, fromY, end.X, end.Y + offset, solid)) return true;
                dx = clearX - fromX;
                dy = clearY - fromY;
            }
        }
        if (remaining <= budget * budget) _repayingGap = false;
        dx += baseX;
        dy += baseY;
        return false;
    }

    // A clipped corner can slide along the free axis. Only land behind a reveal
    // when an entire blocking column or row separates the pivot from accepted feet.
    // On ascent an accepted sample inside a standable row is evidence of a
    // pass-through platform. A gap across an unobserved ceiling has no such path.
    private bool BeyondSolid(double x, double y, double targetX, double targetY, Func<int,int,bool> solid)
    {
        int cx = (int)Math.Floor(x / 24), tx = (int)Math.Floor(targetX / 24);
        int cy = (int)Math.Floor((y - .00001) / 24), ty = (int)Math.Floor((targetY - .00001) / 24);
        int left = Math.Min(cx, tx), right = Math.Max(cx, tx);
        int top = Math.Min(cy, ty), bottom = Math.Max(cy, ty);
        // A history reset already handles long displacements. Keep this rare map read bounded.
        if ((long)right - left > 6 || (long)bottom - top > 6) return true;
        for (int n = 1; n < right - left; n++)
            if (solid(left + n, cy) && solid(left + n, ty)) return true;
        for (int n = 1; n < bottom - top; n++)
        {
            int row = top + n;
            if (!solid(cx, row) || !solid(tx, row)) continue;
            bool traversed = false;
            for (int i = 0; ty < cy && i < _count; i++)
            {
                var sample = _samples[(_head - i + _samples.Length) % _samples.Length];
                int col = (int)Math.Floor(sample.X / 24);
                if (col >= left && col <= right && (int)Math.Floor((sample.Y - .00001) / 24) == row)
                { traversed = true; break; }
            }
            if (!traversed) return true;
        }
        return false;
    }

    private static void LimitTransverse(ref double transverse, ref double along, double budget)
    {
        transverse = Math.Clamp(transverse, -budget, budget);
        double spare = Math.Sqrt(Math.Max(0, budget * budget - transverse * transverse));
        along = Math.Clamp(along, -spare, spare);
    }

    private static double SharedTravel(double desired, double last, double previous,
        double recentScale, double priorScale, bool startedAtRest, long slots)
    {
        if (desired * last <= 0) return 0;
        double recent = last * recentScale, prior = previous * priorScale;
        // The sender sends the first change after an idle heartbeat immediately. Its
        // long idle interval underestimates launch speed. A second agreeing
        // displacement provides the first measured moving velocity.
        if (startedAtRest && previous * last > 0 && Math.Abs(previous) is >= 12 and <= 80 &&
            Math.Abs(last) <= 2 * Math.Clamp(slots, 1, 2) * Math.Abs(previous) + 1)
            prior = recent;
        if (recent * prior <= 0) return 0;
        return Math.CopySign(Math.Min(Math.Abs(desired), Math.Min(Math.Abs(recent), Math.Abs(prior))), desired);
    }

    private static void LimitVector(ref double x, ref double y, double limit)
    {
        double squared = x * x + y * y;
        if (squared <= limit * limit) return;
        double scale = limit / Math.Sqrt(squared);
        x *= scale;
        y *= scale;
    }

    private void Evaluate(double target, out double x, out double y, out int dir, Func<int,int,bool>? solid)
    {
        var right = _samples[_head];
        if (_stamp >= 0 && target > right.Time && _count > 1)
        {
            var prev = _samples[(_head - 1 + _samples.Length) % _samples.Length];
            double dx = right.X - prev.X, dy = right.Y - prev.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            double age = target - right.Time;
            double interval = right.Time - prev.Time;
            double scale = Math.Min(age, ShortPrediction) / interval;
            double predicted = scale * distance;
            var older = _samples[(_head - 2 + _samples.Length) % _samples.Length];
            bool continuing = _count >= 3 && dx * (prev.X - older.X) + dy * (prev.Y - older.Y) > 0;
            // Leave room for the longer extrapolation only on a corroborated path.
            double knee = continuing ? 2.25 : PredictionKnee;
            double cap = continuing ? 2.60 : PredictionLimit;
            double oldDx = prev.X - older.X, oldDy = prev.Y - older.Y;
            double priorInterval = prev.Time - older.Time;
            double oldDistance = Math.Sqrt(oldDx * oldDx + oldDy * oldDy);
            // A shortened final segment is already braking. Do not project the
            // high-speed headroom past it while waiting for the stationary repeat.
            if (continuing && distance * priorInterval >= .8 * oldDistance * interval)
            {
                // Fast corroborated travel can cover most of a cell between two POS.
                // Keep the prediction within a cell, including on an unannounced stop.
                double extra = Math.Clamp(distance * Hz / interval - 360, 0, 900) * Math.Min(age, ShortPrediction) / Hz;
                knee += extra;
                cap += extra;
                knee = Math.Min(20, knee);
                cap = Math.Min(21, cap);
            }
            else if (continuing && oldDistance * Hz > 360 * priorInterval)
            {
                // A fast move with a shortened final segment may already have landed.
                // Its endpoint is certain. Keep extrapolation within one pixel.
                knee = .5;
                cap = .8;
            }
            if (predicted > knee)
            {
                // Ease into the prediction cap, leaving motion between high-rate draws.
                double shoulder = cap - knee;
                scale = (cap - shoulder * shoulder / (predicted - knee + shoulder)) / distance;
            }
            bool launch = _count >= 3 && older.X == prev.X && older.Y == prev.Y && distance >= 12;
            if (launch) scale = 0;
            x = right.X + scale * dx;
            y = right.Y + scale * dy;
            if (_count >= 3 && distance > 0 && !launch)
            {
                double oldInterval = prev.Time - older.Time;
                double vx = dx * Hz / interval, vy = dy * Hz / interval;
                double oldVx = (prev.X - older.X) * Hz / oldInterval;
                double oldVy = (prev.Y - older.Y) * Hz / oldInterval;
                // Stop extending on a turn or an isolated spike. Gravity acts only on
                // observed vertical travel; a horizontal run never predicts a fall.
                const double missingSlot = .055;
                if (age > missingSlot * Hz && continuing &&
                    Math.Abs(vx - oldVx) + Math.Abs(vy - oldVy) < 160)
                {
                    double extra = age / Hz - missingSlot;
                    double speedScale = Math.Min(1, 180 * interval / (distance * Hz));
                    x += vx * speedScale * extra;
                    y += vy * speedScale * extra;
                }
                if (dy != 0)
                {
                    double gravity = Math.Clamp((vy - oldVy) * 2 * Hz / (interval + oldInterval), 0, 1000);
                    double seconds = Math.Min(age / Hz, .080);
                    y += .5 * gravity * seconds * seconds;
                }
                else if (continuing && oldVy == 0 && _jitter < ShortPrediction / 2 &&
                    Math.Abs(vx) is >= 100 and < 360 && Math.Abs(vx - oldVx) <= .15 * Math.Abs(vx))
                {
                    // Two matching horizontal intervals at 240 px/s cover 8 px per POS.
                    // The ordinary 2.6 px cap stalls a clean run after just 11 ms.
                    // Keep a half-pixel shoulder below 6, even across a lost slot.
                    // The longer loss forecast can still advance, without adding the two.
                    double run = Math.Abs(vx) * age / Hz;
                    if (run > 5.5) run = 6 - .25 / (run - 5);
                    if (run > Math.Abs(x - right.X)) x = right.X + Math.CopySign(run, dx);
                }
                else if (continuing && Math.Abs(vx) >= 400)
                {
                    // Continuing and stopping look identical until the next moving slot.
                    // Forecast just the part of that slot beyond one cell of headroom.
                    double allowance = Math.Clamp(Math.Abs(vx) / PositionProducer.Rate - 23, 4.5, 17);
                    x = right.X + Math.Clamp(x - right.X, -allowance, allowance);
                }
            }
            // Both the loss tail and gravity share the same one-cell sweep as the short forecast.
            double forecastX = x - right.X, forecastY = y - right.Y;
            LimitVector(ref forecastX, ref forecastY, 24 - .00001);
            x = right.X + forecastX;
            y = right.Y + forecastY;
            if (solid != null) ClipPrediction(right.X, right.Y, ref x, ref y, solid);
            Left = right.Seq;
            dir = right.Dir;
            Right = 0;
            Weight = 0;
            return;
        }
        int index = _head;
        for (int offset = 1; offset < _count && target < right.Time; offset++)
        {
            index = (_head - offset + _samples.Length) % _samples.Length;
            var left = _samples[index];
            if (target > left.Time)
            {
                Weight = (target - left.Time) / (right.Time - left.Time);
                Left = left.Seq;
                dir = FacingAt(index);
                Right = right.Seq;
                x = left.X + (right.X - left.X) * Weight;
                y = left.Y + (right.Y - left.Y) * Weight;
                return;
            }
            right = left;
        }
        Left = right.Seq;
        dir = FacingAt(index);
        Right = 0;
        Weight = 0;
        (x, y) = (right.X, right.Y);
    }

    private static void ClipPrediction(double fromX, double fromY, ref double x, ref double y,
        Func<int,int,bool> solid)
    {
        // The entire prediction is shorter than one 24 px cell. Sweep the feet along
        // both axes, including the diagonal corner. Standing feet belong to the cell above.
        const double cell = 24, epsilon = .00001;
        int cx = (int)Math.Floor(fromX / cell), cy = (int)Math.Floor((fromY - epsilon) / cell);
        int nx = (int)Math.Floor(x / cell), ny = (int)Math.Floor((y - epsilon) / cell);
        if (nx != cx && (solid(nx, cy) || (ny != cy && solid(nx, ny))))
        {
            x = nx > cx ? nx * cell - epsilon : cx * cell;
            nx = cx;
        }
        if (ny != cy && (solid(nx, ny) || solid(cx, ny)))
            y = ny > cy ? ny * cell : cy * cell + epsilon;
    }
}

// Title callbacks may drain first without consuming gameplay presentation for the frame.
internal sealed class PresenceFrame
{
    private long _inbox = -1, _pump = -1, _game = -1;
    private bool _active;
    internal void Run(long frame, Action drain, Action? present, Action? pump = null)
    {
        if (_active) return;
        _active = true;
        try
        {
            if (_inbox != frame) { _inbox = frame; drain(); }
            if (pump != null && _pump != frame) { _pump = frame; pump(); }
            if (present != null && _game != frame) { _game = frame; present(); }
        }
        finally { _active = false; }
    }
}
