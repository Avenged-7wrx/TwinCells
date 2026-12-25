using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using Serilog;
using TwinCells.Diagnostics;

namespace DeadCellsMultiplayerMod.Tools;

internal static class RuntimeHitchWatch
{
    private const double LogCooldownSeconds = 2.0;
    private static readonly long LogCooldownTicks = (long)(Stopwatch.Frequency * LogCooldownSeconds);
    private static readonly ConcurrentDictionary<string, long> LastLogTicksByKey = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, int> SuppressedCountsByKey = new(StringComparer.Ordinal);

    internal const double MainThreadQueueSlowThresholdMs = 8.0;
    internal const double MainThreadQueueActionsSlowThresholdMs = 6.0;
    internal const double MainThreadQueueActionSlowThresholdMs = 4.0;
    internal const int MainThreadQueueDepthThreshold = 128;
    internal const double ModFrameSlowThresholdMs = 8.0;
    internal const double ModHeroSlowThresholdMs = 8.0;
    internal const double ModHeroStepSlowThresholdMs = 2.0;
    internal const double MobSyncConsumeSlowThresholdMs = 6.0;
    internal const double MobSyncFlushSlowThresholdMs = 6.0;
    internal const double LevelExitSlowThresholdMs = 4.0;
    internal const double LevelExitStepSlowThresholdMs = 2.0;
    internal const double InteractionSlowThresholdMs = 4.0;
    internal const double GhostRuntimeSlowThresholdMs = 4.0;
    internal const double GhostRuntimeStepSlowThresholdMs = 2.0;
    internal static bool Enabled => MultiplayerSettingsStorage.ShowPerfLogs;

    internal static long Start() => Stopwatch.GetTimestamp();

    internal static double GetElapsedMilliseconds(long startTimestamp) =>
        Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

    // The existing detailed step timers still use Enabled. The frame postfix supplies its own
    // monotonic clock and gap, including before a session and with the QA probe switched off.
    private const int Limit = 6;
    private static readonly long[] Recent = new long[Limit];
    private static readonly long GapTicks = (Stopwatch.Frequency + 39) / 40;
    private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;
    private static int oldest, suppressed;
    private static SuppressedGap worst;
    private static long logLines;
    private static Sample previous;
    private static readonly WeakReference<object> LastSession = new(null!);

    // All spans are game-thread spans. The two ModEntry callbacks can return early.
    [ThreadStatic] private static long frameTicks, heroTicks, mobTicks;

    internal readonly struct Stamp(bool hero, long start) : IDisposable
    {
        public void Dispose()
        {
            if (start == 0) return;
            long elapsed = Stopwatch.GetTimestamp() - start;
            if (hero) heroTicks += elapsed;
            else frameTicks += elapsed;
        }
    }

    internal static Stamp MeasureFrame() => CoopDiagHooks.Ready ? new(false, Start()) : default;
    internal static Stamp MeasureHero() => CoopDiagHooks.Ready ? new(true, Start()) : default;
    internal static void EndMob(long start) => mobTicks += Stopwatch.GetTimestamp() - start;
    internal static void CountLine() => Interlocked.Increment(ref logLines);

    private readonly struct Sample()
    {
        internal readonly int Gen0 = GC.CollectionCount(0), Gen1 = GC.CollectionCount(1), Gen2 = GC.CollectionCount(2);
        internal readonly long Pause = GC.GetTotalPauseDuration().Ticks;
        internal readonly long Methods = JitInfo.GetCompiledMethodCount(currentThread: true);
        internal readonly long Collections = GcRootTail.Collections;
        internal readonly long Dispatches = ChainCache.Hits + ChainCache.Uncached;
        internal readonly long Lines = Volatile.Read(ref logLines);
    }

    // Only the game thread writes this. Retain the deltas of one interval, never a log string.
    private struct SuppressedGap
    {
        internal int Gen0, Gen1, Gen2;
        internal long Gap, Pause, Jit, Hl, Hooks, Logs, Frame, Hero, Mob;
    }

    // One writer (AfterFrame). Advance all baselines even for suppressed hitches. No strings,
    // settings reads, new arrays, per-hook lookups or LastStep formatting on an ordinary frame.
    internal static string? Frame(long now, long gap, bool online)
    {
        Sample before = previous, current = new();
        previous = current;
        long frame = frameTicks, hero = heroTicks, mob = mobTicks;
        frameTicks = heroTicks = mobTicks = 0;
        if (gap <= 0) return null;

        int g0 = current.Gen0 - before.Gen0, g1 = current.Gen1 - before.Gen1, g2 = current.Gen2 - before.Gen2;
        long hl = current.Collections - before.Collections;
        // The traffic sink remembers its last network role. Never roll idle or solo frames into it.
        if (online)
        {
            FrameCounters.Frames.Add();
            FrameCounters.Gap.Observe(gap * TickMs);
            if (g0 != 0) FrameCounters.Gen0.Add(g0);
            if (g1 != 0) FrameCounters.Gen1.Add(g1);
            if (g2 != 0) FrameCounters.Gen2.Add(g2);
            if (hl != 0) FrameCounters.HashLink.Add(hl);
            FrameCounters.Hooks.Add(current.Dispatches - before.Dispatches);
            if (current.Pause != before.Pause) FrameCounters.Pause.Add(current.Pause / 10 - before.Pause / 10);
        }
        if (gap < GapTicks) return null;

        if (online) FrameCounters.Hitches.Add();
        // Last six admissions, not calendar minutes. A burst cannot double at a window boundary.
        if (Recent[oldest] != 0 && now - Recent[oldest] < 60 * Stopwatch.Frequency)
        {
            suppressed++;
            if (online) FrameCounters.Suppressed.Add();
            if (gap > worst.Gap)
                worst = new SuppressedGap
                {
                    Gap = gap, Gen0 = g0, Gen1 = g1, Gen2 = g2, Pause = current.Pause - before.Pause,
                    Jit = current.Methods - before.Methods, Hl = hl, Hooks = current.Dispatches - before.Dispatches,
                    Logs = current.Lines - before.Lines, Frame = frame, Hero = hero, Mob = mob
                };
            return null;
        }
        Recent[oldest] = now;
        oldest = (oldest + 1) % Limit;
        int held = suppressed;
        suppressed = 0;
        // Twelve bounded numbers, including separators. Format only on admission, without
        // allocating an intermediate string for the suppressed sample.
        Span<char> detail = stackalloc char[320];
        int length = 1;
        detail[0] = '-';
        if (held != 0)
        {
            detail.TryWrite(CultureInfo.InvariantCulture,
                $"{worst.Gap * TickMs:0.00}:{worst.Gen0}/{worst.Gen1}/{worst.Gen2}:{worst.Pause / 10000.0:0.00}" +
                $":{worst.Jit}:{worst.Hl}:{worst.Hooks}:{worst.Logs}" +
                $":{worst.Frame * TickMs:0.00}:{worst.Hero * TickMs:0.00}:{worst.Mob * TickMs:0.00}", out length);
            worst = default;
        }
        return string.Create(CultureInfo.InvariantCulture,
            $"{CoopDiagRules.Prefix}{FrameLog.Hitch}{CoopDiagSnapshot.Role} gap={gap * TickMs:0.00}" +
            $" gc={g0}/{g1}/{g2} pause={(current.Pause - before.Pause) / 10000.0:0.00} jit={current.Methods - before.Methods}" +
            $" hl={hl} hooks={current.Dispatches - before.Dispatches} logs={current.Lines - before.Lines}" +
            $" frameMs={frame * TickMs:0.00} heroMs={hero * TickMs:0.00} mobMs={mob * TickMs:0.00} suppressed={held}" +
            $" worst={detail[..length]} lvl={CoopDiagRules.Clean(CoopDiagSnapshot.Level, 48)} cine={CoopDiagRules.Clean(CoopDiagSnapshot.CineType)} {LastStep.Tail()}");
    }

    // Weak identity handles reconnects even when no idle frame was sampled between two nodes.
    internal static string? Session(object? active)
    {
        LastSession.TryGetTarget(out var last);
        if (ReferenceEquals(active, last)) return null;
        LastSession.SetTarget(active!);
        if (active == null) return null;

        var names = new List<string>();
        foreach (string key in Environment.GetEnvironmentVariables().Keys)
            if (key.StartsWith("DOTNET_gc", StringComparison.OrdinalIgnoreCase))
                names.Add(CoopDiagRules.Clean(key));
        names.Sort(StringComparer.Ordinal);
        return CoopDiagRules.Prefix + FrameLog.GcInfo + CoopDiagRules.Bool(GCSettings.IsServerGC)
            + " LatencyMode=" + GCSettings.LatencyMode + " DOTNET_gc=" + (names.Count == 0 ? "-" : string.Join(",", names));
    }

    internal static void LogSlow(ILogger? log, string key, double elapsedMs, string? details = null)
    {
        if (log == null || !MultiplayerSettingsStorage.ShowPerfLogs)
            return;

        if (key == "KingWeaponsManager.Rebuild" && CoopDiagTimers.Enabled)
            FrameCounters.Rebuild.Observe(elapsedMs);

        if (!TryEnterLogWindow(key, out var suppressed))
            return;

        CountLine();
        if (suppressed > 0)
        {
            if (string.IsNullOrWhiteSpace(details))
            {
                log.Warning("[Perf] Slow {Key}: {ElapsedMs:0.00} ms ({Suppressed} similar events suppressed)", key, elapsedMs, suppressed);
            }
            else
            {
                log.Warning("[Perf] Slow {Key}: {ElapsedMs:0.00} ms ({Details}) ({Suppressed} similar events suppressed)", key, elapsedMs, details, suppressed);
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(details))
            log.Warning("[Perf] Slow {Key}: {ElapsedMs:0.00} ms", key, elapsedMs);
        else
            log.Warning("[Perf] Slow {Key}: {ElapsedMs:0.00} ms ({Details})", key, elapsedMs, details);
    }

    internal static void LogCount(ILogger? log, string key, int count, int threshold, string? details = null)
    {
        if (log == null || count < threshold || !MultiplayerSettingsStorage.ShowPerfLogs)
            return;

        if (!TryEnterLogWindow(key, out var suppressed))
            return;

        CountLine();
        if (suppressed > 0)
        {
            if (string.IsNullOrWhiteSpace(details))
            {
                log.Warning("[Perf] High {Key}: {Count} ({Suppressed} similar events suppressed)", key, count, suppressed);
            }
            else
            {
                log.Warning("[Perf] High {Key}: {Count} ({Details}) ({Suppressed} similar events suppressed)", key, count, details, suppressed);
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(details))
            log.Warning("[Perf] High {Key}: {Count}", key, count);
        else
            log.Warning("[Perf] High {Key}: {Count} ({Details})", key, count, details);
    }

    private static bool TryEnterLogWindow(string key, out int suppressed)
    {
        suppressed = 0;
        var now = Stopwatch.GetTimestamp();
        if (LastLogTicksByKey.TryGetValue(key, out var lastTicks) &&
            now - lastTicks < LogCooldownTicks)
        {
            SuppressedCountsByKey.AddOrUpdate(key, 1, static (_, current) => current + 1);
            return false;
        }

        LastLogTicksByKey[key] = now;
        if (SuppressedCountsByKey.TryRemove(key, out var suppressedCount))
            suppressed = suppressedCount;

        return true;
    }
}

// Typed handles are registered once, independent of the detailed ShowPerfLogs switch.
internal static class FrameCounters
{
    internal static readonly PerfCounters.Counter Frames = new("frames"), Hitches = new("hitches"), Suppressed = new("suppressed");
    internal static readonly PerfCounters.Counter Gen0 = new("gc0"), Gen1 = new("gc1"), Gen2 = new("gc2"),
        Pause = new("pauseUs"), HashLink = new("hl"), Hooks = new("hooks");
    internal static readonly PerfCounters.Histogram Gap = new("gapMs"), Pre = PerfCounters.Histogram.Fine("preMs"),
        Fixed = PerfCounters.Histogram.Fine("fixedMs"), Post = PerfCounters.Histogram.Fine("postMs"),
        SendStates = PerfCounters.Histogram.Fine("sendStatesMs"), SendMoves = PerfCounters.Histogram.Fine("sendMovesMs"),
        Rebuild = new("rebuildMs"), Consume = PerfCounters.Histogram.Fine("consumeMs"), Flush = PerfCounters.Histogram.Fine("flushMs");

    // The guest's first pass over the host's poses, before the native update of the frame that MobSync ends.
    private static double earlyMs;
    internal static void EarlyMobMoves(double ms) => earlyMs = ms;

    // Once per frame on either seat. The host replays the guest's strikes in the first one, the guest applies the host's word.
    internal static void MobSync(double consumeMs, double flushMs)
    {
        consumeMs += earlyMs;
        earlyMs = 0;
        if (!CoopDiagTimers.Enabled) return;
        Consume.Observe(consumeMs);
        Flush.Observe(flushMs);
    }

    // One scoped timestamp at each send entry, including early exits. No delegate or heap object.
    internal readonly struct SendStamp(PerfCounters.Histogram? timer) : IDisposable
    {
        private readonly long start = timer == null ? 0 : Stopwatch.GetTimestamp();
        public void Dispose() => timer?.Observe(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    internal static SendStamp MeasureStates() => new(CoopDiagTimers.Enabled ? SendStates : null);
    internal static SendStamp MeasureMoves() => new(CoopDiagTimers.Enabled ? SendMoves : null);

    static FrameCounters() => PerfCounters.Register(FrameLog.Group, Frames, Hitches, Suppressed,
        Gen0, Gen1, Gen2, Pause, HashLink, Gap, Pre, Fixed, Post, SendStates, SendMoves, Rebuild, Hooks, Consume, Flush);
}
