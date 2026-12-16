// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;

namespace TwinCells.Platform.Haptics;

internal enum HitWeight : byte { Fast, Ordinary, Heavy }
internal enum LifeFeedback : byte { Downed, Revived }

internal readonly record struct MotorPulse(ushort Low, ushort High, uint DurationMs)
{
    internal bool IsSilent => Low == 0 && High == 0;

    internal MotorPulse Scale(int percent) =>
        new((ushort)((Low * percent + 50) / 100), (ushort)((High * percent + 50) / 100), DurationMs);

    internal static MotorPulse Dealt(HitWeight weight, bool critical)
    {
        var pulse = weight switch
        {
            HitWeight.Fast => new MotorPulse(11000, 27000, 20),
            HitWeight.Heavy => new MotorPulse(42000, 27000, 52),
            _ => new MotorPulse(28000, 36000, 32),
        };
        return critical
            ? new MotorPulse((ushort)(pulse.Low * 3 / 2), (ushort)(pulse.High * 3 / 2), pulse.DurationMs + 12)
            : pulse;
    }

    internal static MotorPulse Hurt(double lost, double maximum)
    {
        if (!(lost > 0) || !(maximum > 0))
            return default;
        double share = Math.Clamp(lost / (0.4 * maximum), 0, 1);
        return new MotorPulse(Round(28000 + 35000 * share), Round(12000 + 27000 * share), Round(45 + 55 * share));
    }

    internal static MotorPulse Draw(double progress)
    {
        double p = double.IsNaN(progress) ? 0 : Math.Clamp(progress, 0, 1);
        double q = p * p * (3 - 2 * p);
        return new MotorPulse(Round(28000 * q), Round(12000 * q), 60);
    }

    private static ushort Round(double value) => (ushort)(value + 0.5);

    internal int Strength => Low + High;
}

// One producer on the game thread. All times use the same monotonic milliseconds clock.
internal sealed class VibrationPolicy(int strength)
{
    private enum Priority : byte { None, Draw, Release, Combat, Life }

    private readonly int _strength = Math.Clamp(strength, 0, 100);
    private readonly PulseLimit _releaseLimit = new(6);
    private readonly Queue<LifeFeedback> _life = new(4);
    private MotorPulse _secondPulse;
    private Priority _playing;
    private long _playingUntil, _secondAt, _lifeUntil, _drawAt;
    private bool _drawing, _released;
    private double _progress;
    internal bool HasWork => _drawing || _playing == Priority.Draw || _released || _life.Count != 0 || _lifeUntil != 0;
    // The pulse Take returned last: a bow draw or release that a combat contact may replace on the motors.
    internal string CueName => _playing switch { Priority.Draw => "draw", Priority.Release => "release", _ => "life" };
    internal bool YieldsToCombat => _playing is Priority.Draw or Priority.Release;

    // One command per confirmed combat event, including several contacts in the same game frame.
    // Remember its duration only to keep a lower-priority bow sample from interrupting it.
    internal MotorPulse Combat(long now, MotorPulse pulse)
    {
        _playing = Priority.Combat;
        _playingUntil = Math.Max(_playingUntil, now + pulse.DurationMs);
        return pulse.Scale(_strength);
    }

    internal void Released()
    {
        EndDraw();
        _released = true;
    }

    internal void BeginDraw()
    {
        _drawing = true;
        _progress = 0;
        _drawAt = 0;
    }

    internal void DrawProgress(double progress) => _progress = progress;
    internal void EndDraw() => _drawing = false;

    internal void Life(LifeFeedback feedback)
    {
        EndDraw();
        _released = false;
        _life.Enqueue(feedback);
    }

    internal void Reset()
    {
        EndDraw();
        YieldMotors();
    }

    internal void YieldMotors()
    {
        _released = false;
        _life.Clear();
        _secondAt = _lifeUntil = _playingUntil = 0;
        _playing = Priority.None;
    }

    // A true result with a silent pulse is an explicit stop. Resetting the device is the caller's responsibility.
    internal bool Take(long now, out MotorPulse pulse)
    {
        bool released = _released;
        _released = false;
        pulse = default;

        if (_lifeUntil != 0)
        {
            if (_secondAt != 0 && now >= _secondAt)
            {
                _secondAt = 0;
                _lifeUntil = now + _secondPulse.DurationMs;
                return Play(now, Priority.Life, _secondPulse, out pulse);
            }
            if (now < _lifeUntil)
                return false;
            _lifeUntil = 0;
        }
        if (_life.TryDequeue(out var life))
        {
            MotorPulse first;
            uint gap;
            if (life == LifeFeedback.Downed)
            {
                first = new MotorPulse(62000, 23000, 100);
                _secondPulse = new MotorPulse(47000, 10000, 150);
                gap = 75;
            }
            else
            {
                first = new MotorPulse(11000, 39000, 45);
                _secondPulse = new MotorPulse(19000, 50000, 65);
                gap = 55;
            }
            _secondAt = _lifeUntil = now + first.DurationMs + gap;
            return Play(now, Priority.Life, first, out pulse);
        }

        bool playing = now < _playingUntil;
        if (released && (!playing || _playing < Priority.Release) && _releaseLimit.Allow(now))
            return Play(now, Priority.Release, new MotorPulse(15000, 54000, 26), out pulse);
        if (_drawing && (!playing || _playing == Priority.Draw) && now >= _drawAt)
        {
            _drawAt = now + 40;
            var draw = MotorPulse.Draw(_progress);
            if (!draw.Scale(_strength).IsSilent)
                return Play(now, Priority.Draw, draw, out pulse);
        }
        if (!_drawing && _playing == Priority.Draw)
        {
            _playing = Priority.None;
            _playingUntil = 0;
            return playing;
        }
        return false;
    }

    private bool Play(long now, Priority priority, MotorPulse command, out MotorPulse pulse)
    {
        pulse = command.Scale(_strength);
        if (pulse.IsSilent)
            return false;
        _playing = priority;
        _playingUntil = now + pulse.DurationMs;
        return true;
    }

    private sealed class PulseLimit(int capacity)
    {
        private readonly long[] _starts = new long[capacity];
        private int _oldest, _count;

        internal bool Allow(long now)
        {
            int length = _starts.Length;
            if (_count != 0 && now - _starts[(_oldest + _count - 1) % length] < 90)
                return false;
            while (_count != 0 && now - _starts[_oldest] >= 1000)
            {
                _oldest = (_oldest + 1) % length;
                _count--;
            }
            if (_count == length)
                return false;
            _starts[(_oldest + _count++) % length] = now;
            return true;
        }
    }
}
