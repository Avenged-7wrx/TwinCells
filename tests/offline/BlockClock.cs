// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TwinCells.Tests.Offline;

// Windows thread time has a coarser accounting interval than either deadline.
// Use scheduled cycles, calibrated against busy QPC intervals on this machine.
// The wall clock stays inside the cycle bracket, including in the sink thread.
// Keep both tails. Never subtract other threads' CPU time or drop a slow block.
internal struct BlockClock
{
    [DllImport("kernel32")]
    private static extern nint GetCurrentThread();
    [DllImport("kernel32")]
    private static extern bool QueryThreadCycleTime(nint thread, out ulong cycles);

    private static ulong Cycles()
    {
        if (!QueryThreadCycleTime(GetCurrentThread(), out var value))
            throw new InvalidOperationException("cannot read thread cycles");
        return value;
    }

    private static readonly double CyclesPerTick = Calibrate();
    private static double Calibrate()
    {
        if (!OperatingSystem.IsWindows()) return 0; // retain the strict wall gate
        Span<double> rates = stackalloc double[17];
        for (int i = 0; i < rates.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            ulong before = Cycles();
            while (Stopwatch.GetTimestamp() - start < Stopwatch.Frequency / 1000) { }
            ulong after = Cycles();
            long elapsed = Stopwatch.GetTimestamp() - start;
            if (after <= before) throw new InvalidOperationException("thread clock did not advance");
            rates[i] = (after - before) / (double)elapsed;
        }
        // Descheduling lowers the ratio. Use the upper quartile of busy samples,
        // not nominal GHz or a single observation of a potentially idle thread.
        rates.Sort();
        return rates[12];
    }

    private long _wall;
    private ulong _cycles;
    internal long WallMax, CostMax;
    internal int WallMisses, CostMisses;

    internal void Start()
    {
        if (CyclesPerTick > 0) _cycles = Cycles();
        _wall = Stopwatch.GetTimestamp();
    }

    internal long Stop(long limit, bool measured)
    {
        long wall = Stopwatch.GetTimestamp() - _wall;
        long cost = wall;
        if (CyclesPerTick > 0)
        {
            ulong end = Cycles();
            if (end <= _cycles) throw new InvalidOperationException("thread clock did not advance");
            cost = Math.Min(wall, (long)Math.Ceiling((end - _cycles) / CyclesPerTick));
        }
        if (measured)
        {
            WallMax = Math.Max(WallMax, wall);
            CostMax = Math.Max(CostMax, cost);
            if (wall >= limit) WallMisses++;
            if (cost >= limit) CostMisses++;
        }
        return cost;
    }

    public override string ToString() => FormattableString.Invariant(
        $"wall_max_us={WallMax*1e6/Stopwatch.Frequency:F3} wall_misses={WallMisses} cost_max_us={CostMax*1e6/Stopwatch.Frequency:F3} cost_misses={CostMisses} cycles_per_tick={CyclesPerTick:F3}");
}
