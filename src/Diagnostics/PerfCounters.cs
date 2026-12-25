// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Threading;

namespace TwinCells.Diagnostics;

// Keep typed handles in the owning module, e.g. static readonly PerfCounters.Counter Drops = new("drops").
// At install (or in its static constructor), call PerfCounters.Register("RX", Drops, Depth, Age) once.
// Writers call Drops.Add(), Depth.Set(queue.Count), Age.Observe(milliseconds) directly, without a lookup.
// Traffic supplies the sink and role. An idle update may call Tick(Stopwatch.GetTimestamp()) thereafter.
internal static class PerfCounters
{
    internal abstract class Field(string name)
    {
        internal readonly string Name = name;
        internal bool Registered;
        internal abstract bool Drain(StringBuilder line);

        protected void Append(StringBuilder line, string suffix, long value) =>
            line.Append(" ").Append(Name).Append(suffix).Append('=').Append(CultureInfo.InvariantCulture, $"{value}");
    }

    internal sealed class Counter(string name) : Field(name)
    {
        private long _value;

        internal void Add(long delta = 1) => Interlocked.Add(ref _value, delta);

        internal override bool Drain(StringBuilder line)
        {
            long value = Interlocked.Exchange(ref _value, 0);
            Append(line, "", value);
            return value != 0;
        }
    }

    internal sealed class Gauge(string name) : Field(name)
    {
        // One atomic pair (last, max). Last > max is impossible, so even zero and int.MinValue are samples.
        private const long Empty = 0x80000000L;
        private long _pair = Empty;

        internal void Set(int value)
        {
            long old, next;
            do
            {
                old = Volatile.Read(ref _pair);
                next = ((long)value << 32) | (uint)Math.Max(value, (int)old);
            } while (Interlocked.CompareExchange(ref _pair, next, old) != old);
        }

        internal override bool Drain(StringBuilder line)
        {
            long pair = Interlocked.Exchange(ref _pair, Empty);
            Append(line, "", pair >> 32);
            Append(line, "Max", pair == Empty ? 0 : (int)pair);
            return pair != Empty;
        }
    }

    internal sealed class Histogram : Field
    {
        // Bounds in ms: .25, .5, 1, ... 1024. Overflow uses 2000. Cap both estimates
        // at the window maximum. Pack count and max together so a drain cannot split a sample.
        private readonly uint _first;
        private readonly long[] _bins;
        private readonly uint[] _counts;

        internal Histogram(string name) : this(name, 250, 14) { }

        // Bounds from .001 ms on, for calls that mostly end far below a quarter of a millisecond.
        internal static Histogram Fine(string name) => new(name, 1, 22);

        private Histogram(string name, uint first, int buckets) : base(name)
        {
            _first = first;
            _bins = new long[buckets];
            _counts = new uint[buckets];
        }

        internal void Observe(double milliseconds)
        {
            if (!double.IsFinite(milliseconds) || milliseconds < 0) return;
            uint us = (uint)Math.Min(uint.MaxValue, Math.Ceiling(milliseconds * 1000));
            int index = us <= _first ? 0 : Math.Min(_bins.Length - 1, 1 + BitOperations.Log2((us - 1) / _first));
            ref long bin = ref _bins[index];
            long old, next;
            do
            {
                old = Volatile.Read(ref bin);
                long count = (uint)(old >> 32) + 1L;
                next = (count << 32) | Math.Max(us, (uint)old);
            } while (Interlocked.CompareExchange(ref bin, next, old) != old);
        }

        private uint Percentile(long rank)
        {
            if (rank == 0) return 0;
            for (int i = 0; i < _counts.Length - 1; i++)
                if ((rank -= _counts[i]) <= 0) return _first << i;
            return 2_000_000;
        }

        private void AppendMs(StringBuilder line, string suffix, uint us) =>
            line.Append(" ").Append(Name).Append(suffix).Append('=').Append(CultureInfo.InvariantCulture, $"{us / 1000.0:0.###}");

        internal override bool Drain(StringBuilder line)
        {
            long count = 0;
            uint max = 0;
            for (int i = 0; i < _bins.Length; i++)
            {
                long bin = Interlocked.Exchange(ref _bins[i], 0);
                _counts[i] = (uint)(bin >> 32);
                count += _counts[i];
                max = Math.Max(max, (uint)bin);
            }
            AppendMs(line, "P50", Math.Min(max, Percentile((count + 1) / 2)));
            AppendMs(line, "P95", Math.Min(max, Percentile((count * 95 + 99) / 100)));
            AppendMs(line, "Max", max);
            return count != 0;
        }
    }

    private sealed class Group(string name, Field[] fields)
    {
        internal readonly string Name = name;
        private readonly StringBuilder _line = new(80 + fields.Length * 96);

        internal void Drain(Action<string> log, string role)
        {
            _line.Clear().Append($"[TwinCells.Perf] g={Name} role={role}");
            bool active = false;
            foreach (var field in fields) active |= field.Drain(_line);
            if (active) log(_line.ToString());
        }
    }

    private static readonly object Registration = new();
    private static volatile Group[] _groups = [];
    private static Action<string>? _log;
    private static string _role = "unknown";
    private static readonly long Interval = 5 * Stopwatch.Frequency;
    private static long _lastFlush = -Interval;
    private static int _flushing;

    private static bool IsToken(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
        return true;
    }

    internal static void Register(string name, params Field[] fields)
    {
        if (!IsToken(name) || fields == null || fields.Length == 0) throw new ArgumentException("Expected a group name and fields.");
        lock (Registration)
        {
            foreach (var group in _groups)
                if (group.Name == name) throw new ArgumentException("Duplicate group: " + name);

            var keys = new HashSet<string>(StringComparer.Ordinal) { "g", "role" };
            foreach (var field in fields)
            {
                ArgumentNullException.ThrowIfNull(field);
                if (field.Registered || !IsToken(field.Name) || !keys.Add(field.Name) ||
                    (field is Gauge or Histogram && !keys.Add(field.Name + "Max")) ||
                    (field is Histogram && (!keys.Add(field.Name + "P50") || !keys.Add(field.Name + "P95"))))
                    throw new ArgumentException("Invalid or duplicate field: " + field.Name);
            }
            foreach (var field in fields) field.Registered = true;
            _groups = [.. _groups, new Group(name, (Field[])fields.Clone())];
        }
    }

    // Use the traffic gate's exact timestamp. Sampling a second clock can skip a window by a few ticks.
    internal static void TryFlush(Action<string> log, string? role, long? nowTicks = null) =>
        Flush(nowTicks ?? Stopwatch.GetTimestamp(), log, role);

    internal static void Tick(long nowTicks)
    {
        if (nowTicks - Volatile.Read(ref _lastFlush) >= Interval && Volatile.Read(ref _log) != null)
            Queue(nowTicks);
    }

    // One window is a dozen long lines through unbuffered sinks, too slow for a frame or a receive
    // callback. The caller that meets the deadline only claims the window. A pool thread writes it.
    private sealed class Writer : IThreadPoolWorkItem
    {
        internal static readonly Writer Item = new();
        public void Execute() => Finish();
    }

    private static readonly object Writing = new();
    private static long _due;
    private static Action? _head;

    // The head writes its own line first, then the groups with TryFlush. A claim allocates nothing.
    internal static void Queue(long nowTicks, Action? head = null)
    {
        if (head != null) Volatile.Write(ref _head, head);
        if (Interlocked.Exchange(ref _due, nowTicks) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(Writer.Item, preferLocal: false);
    }

    // Process exit calls this too, on the pool and with a limit. It waits for a window being written and writes a claimed one
    // here. Neither has a limit of its own when the log hangs.
    internal static void Finish()
    {
        lock (Writing)
        {
            // Take the deadline before the head. A head published in between has its own queued item.
            long now = Interlocked.Exchange(ref _due, 0);
            if (now == 0) return;
            try
            {
                if (Interlocked.Exchange(ref _head, null) is { } head) head();
                else Flush(now, null, null);
            }
            catch { /* An exception on a pool thread ends the process. A bad sink only loses its lines. */ }
        }
    }

    private static void Flush(long now, Action<string>? log, string? role)
    {
        if (Interlocked.CompareExchange(ref _flushing, 1, 0) != 0) return;
        try
        {
            if (log != null)
            {
                _log = log;
                _role = role != null && IsToken(role) ? role : "unknown";
            }
            if (_log == null || now - _lastFlush < Interval) return;
            Volatile.Write(ref _lastFlush, now);
            foreach (var group in _groups) group.Drain(_log, _role);
        }
        finally { Volatile.Write(ref _flushing, 0); }
    }
}
