// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Serilog;
using TwinCells.Diagnostics;
using Level = dc.pr.Level;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

// Keep this type outside the partial class. Its member order pins the OptClient closure name.
internal static class MobCounters
{
    internal enum Source { Untagged = 0, Dirty, Active, Boss, CatchUp, Bootstrap, Tombstone, Reinterest, Activation }

    private static readonly PerfCounters.Counter StateLines = new("state2Lines");
    private static readonly PerfCounters.Counter StateBytes = new("state2Bytes");
    private static readonly PerfCounters.Counter[] Lines;
    private static readonly PerfCounters.Counter[] Bytes;
    private static readonly PerfCounters.Counter MoveLines = new("moveLines");
    private static readonly PerfCounters.Counter MoveRows = new("moveRows");
    private static readonly PerfCounters.Counter MoveBytes = new("moveBytes");
    private static readonly PerfCounters.Counter AnimLines = new("animLines");
    private static readonly PerfCounters.Counter AnimBytes = new("animBytes");
    private static readonly PerfCounters.Counter DieLines = new("dieLines");
    private static readonly PerfCounters.Histogram KillMs = new("killMs");
    internal static readonly PerfCounters.Counter StatesApplied = new("statesApplied");
    internal static readonly PerfCounters.Counter StaleDrops = new("staleDrops");
    internal static readonly PerfCounters.Gauge Replicas = new("replicas");

    static MobCounters()
    {
        string[] names = ["untagged", "dirty", "active", "boss", "catchUp", "bootstrap", "tombstone", "reinterest", "activation"];
        Lines = new PerfCounters.Counter[names.Length];
        Bytes = new PerfCounters.Counter[names.Length];
        var fields = new System.Collections.Generic.List<PerfCounters.Field> { StateLines, StateBytes };
        for (int i = 0; i < names.Length; i++)
        {
            fields.Add(Lines[i] = new(names[i] + "Lines"));
            fields.Add(Bytes[i] = new(names[i] + "Bytes"));
        }
        fields.AddRange([MoveLines, MoveRows, MoveBytes, AnimLines, AnimBytes, DieLines, KillMs, StatesApplied, StaleDrops, Replicas]);
        PerfCounters.Register("MOB", fields.ToArray());
    }

    // State encoding is synchronous. Restore the caller's tag even on a nested send or exception.
    // MOBSTATE2 stays reliable. Changing transport would also change HP ordering and baselines.
    [ThreadStatic] private static Source _source;

    internal readonly ref struct Tag
    {
        private readonly Source _previous;
        internal Tag(Source source)
        {
            _previous = _source;
            _source = source;
        }
        public void Dispose() => _source = _previous;
    }

    // Coalescing can mix initial publication, draw requests and ordinary edges in ONE line.
    // Charge the complete encoded line to the largest row group, without splitting the batch.
    internal struct DirtySources
    {
        private int _dirty, _bootstrap, _reinterest, _activation;

        // wake: an enemy near a guest that slept in the host's game.
        internal void Add(bool initial, bool draw, bool wake = false)
        {
            if (initial) _bootstrap++;
            else if (draw) _reinterest++;
            else if (wake) _activation++;
            else _dirty++;
        }

        internal Tag Take()
        {
            int most = Math.Max(Math.Max(_bootstrap, _reinterest), Math.Max(_activation, _dirty));
            var source = _bootstrap == most ? Source.Bootstrap : _reinterest == most ? Source.Reinterest
                : _activation == most ? Source.Activation : Source.Dirty;
            this = default;
            return new Tag(source);
        }
    }

    internal static void RecordState(int bytes)
    {
        StateLines.Add();
        StateBytes.Add(bytes);
        Lines[(int)_source].Add();
        Bytes[(int)_source].Add(bytes);
    }

    internal static void RecordMove(int rows, string line)
    {
        MoveLines.Add();
        MoveRows.Add(rows);
        MoveBytes.Add(Encoding.UTF8.GetByteCount(line));
    }

    // The names behind MOBMOVE2, repeats after a loss included. A joining guest's copies are not counted here.
    internal static void RecordAnim(string line)
    {
        AnimLines.Add();
        AnimBytes.Add(line.Length); // ASCII
    }

    // Game thread. Carry the entry tick through native/deferred callbacks on the stack or
    // in the existing story closure. Only terminal deaths ever reach this table. Normally
    // it has one entry, but refused submissions can leave several kills awaiting a retry.
    private static readonly (int Id, int Generation, long Ticks)[] Kills = new (int, int, long)[512];
    private static int _killCount;

    internal static void RememberDeath(Level? level, int id, int generation, long started)
    {
        if (level == null) return;
        SelectLevel(level);
        for (int i = 0; i < _killCount; i++)
            if (Kills[i].Id == id && Kills[i].Generation == generation) return;
        if (_killCount < Kills.Length)
            Kills[_killCount++] = (id, generation, started);
    }

    internal static long TakeDeath(int id, int generation)
    {
        for (int i = _killCount - 1; i >= 0; i--)
        {
            var kill = Kills[i];
            if (kill.Id != id || kill.Generation != generation) continue;
            Kills[i] = Kills[--_killCount];
            return kill.Ticks;
        }
        return 0;
    }

    internal static void RecordDeath(long started, long now)
    {
        DieLines.Add();
        if (started != 0) KillMs.Observe((now - started) * 1000.0 / Stopwatch.Frequency);
    }

    // A rebuild can reuse a level, a restart can reuse its token. Keep the samples
    // across visits but never a strong reference to a level or actor.
    private sealed class Window
    {
        internal long Elapsed, LastTicks;
        internal double Frames, LastFrame;
        internal double[]? Ratios = new double[4096]; // null after reporting
        internal int Samples, Seen, Stride = 1;
    }

    private static readonly ConditionalWeakTable<Level, Window> Windows = new();
    private static readonly WeakReference<Level> Current = new(null!);
    private static Window? _window;
    // The place that each enemy moved to last, and when that showed.
    private static readonly (int Id, double X, double Frame)[] Previous = new (int, double, double)[1024];
    // An enemy that has stood for longer than this says nothing about one step when it walks on.
    private const double LongestStepFrames = 8;

    private static void SelectLevel(Level level)
    {
        if (Current.TryGetTarget(out var last) && ReferenceEquals(last, level)) return;
        Current.SetTarget(level);
        _killCount = 0;
        _window = null;
    }

    internal static void Frame(Level? level)
    {
        if (level == null) return;
        SelectLevel(level);
        var window = _window ?? Windows.GetOrCreateValue(level);
        if (window.Ratios == null)
        {
            _window = window;
            return;
        }
        double frame;
        try { frame = level.ftime; }
        catch { return; }
        if (!double.IsFinite(frame)) return;
        long now = Stopwatch.GetTimestamp();
        if (_window == null)
        {
            // Neither motion nor elapsed time should span another level's visit.
            _window = window;
            Array.Clear(Previous);
        }
        else if (window.Seen != 0) // the ten seconds begin with the first enemy that moves
        {
            window.Elapsed += now - window.LastTicks;
            window.Frames += frame - window.LastFrame;
        }
        window.LastTicks = now;
        window.LastFrame = frame;
        if (window.Elapsed < 10 * Stopwatch.Frequency) return;
        double rate = window.Frames * Stopwatch.Frequency / window.Elapsed;
        var ratios = window.Ratios;
        window.Ratios = null;
        string unit = "na";
        int samples = window.Samples;
        if (samples > 0)
        {
            // A frame shows a step up to one frame late, so a single step looks too long or too short. The harmonic mean is the
            // whole way through the whole time. A warp is far away from the median and stays out of it.
            Array.Sort(ratios, 0, samples);
            double median = (ratios[(samples - 1) / 2] + ratios[samples / 2]) * 0.5, inverse = 0;
            int usual = 0;
            for (int i = 0; i < samples; i++)
                if (ratios[i] >= median / 2 && ratios[i] <= median * 2) { inverse += 1 / ratios[i]; usual++; }
            unit = (usual == 0 ? median : usual / inverse).ToString("0.###", CultureInfo.InvariantCulture);
        }
        Log.Information("{Line:l}", string.Create(CultureInfo.InvariantCulture, $"[MobSync] FTIME rate={rate:0.###} dxUnit={unit}"));
    }

    internal static void SampleHost(int id, double x, double frame, dc.en.Mob mob)
    {
        if (_window?.Ratios == null) return;
        double dx;
        try { dx = mob.dx; }
        catch { return; }
        SampleMotion(id, x, frame, dx);
    }

    // Guest observations use only accepted host coordinates, host time and wire dx (dx + bdx).
    internal static void SampleMotion(int id, double x, double frame, double dx)
    {
        var window = _window;
        if (window?.Ratios is not { } ratios || id <= 0 || !double.IsFinite(x) || !double.IsFinite(frame) || frame <= 0) return;
        ref var prior = ref Previous[id % Previous.Length];
        var old = prior;
        bool later = old.Id == id && frame > old.Frame;
        // The game moves an enemy in fixed steps of two units. Above 30 fps the frames in between show the old place.
        if (later && x == old.X) return;
        prior = (id, x, frame);
        if (!later || dx == 0 || frame - old.Frame > LongestStepFrames) return;
        double ratio = Math.Abs((x - old.X) / (frame - old.Frame) / dx);
        if (!double.IsFinite(ratio) || ratio <= 0) return;
        // Thin uniformly across the entire ten seconds, even in a dense room.
        if (window.Seen++ % window.Stride != 0) return;
        if (window.Samples == ratios.Length)
        {
            window.Samples /= 2;
            for (int i = 0; i < window.Samples; i++) ratios[i] = ratios[2 * i];
            window.Stride *= 2;
        }
        ratios[window.Samples++] = ratio;
    }
}
