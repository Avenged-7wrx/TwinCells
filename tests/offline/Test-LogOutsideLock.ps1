# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
# Real registry, tombstone, death and Serilog paths. No VM, socket or native entity.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "LOG-OUTSIDE-LOCK SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-mob-log-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:DCCM_MOB_SYNC_TRACE = $env:DCCM_MOB_SYNC_ASSERT = $null
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$source = "$work/LogChecks.cs"
@'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using dc.en;
using HarmonyLib;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using System.Diagnostics;
using DeadCellsMultiplayerMod.Network;
using TwinCells.Diagnostics;
using TwinCells.Network;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Trace = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncTrace;
using Settings = DeadCellsMultiplayerMod.MultiplayerSettingsStorage;

public static class LogChecks
{
    static object Field(string name) => AccessTools.Field(typeof(MS), name).GetValue(null)!;
    static T Method<T>(string name) where T : Delegate => AccessTools.Method(typeof(MS), name).CreateDelegate<T>();
    static readonly object Gate = Field("Sync");
    static readonly Action<int,string> Invalidate = Method<Action<int,string>>("InvalidateTrackedSyncCacheLocked");
    static readonly Action<int,string> Clear = Method<Action<int,string>>("RemoveClientMobTombstoneLocked");
    static readonly List<(LogEventLevel Level, string Text)> Lines = new();
    static int checks, failures, locked;
    const string Summary = "[MobSync] SUPPRESSED kind={Kind:l} count={Count}";
    sealed class Capture : ILogEventSink
    {
        public Action? OnFirst;
        public void Emit(LogEvent e)
        {
            // Serilog contains sink exceptions. Record the observation and assert outside Emit.
            if (Monitor.IsEntered(Gate)) locked++;
            Lines.Add((e.Level, e.RenderMessage(CultureInfo.InvariantCulture)));
            var first = OnFirst;
            OnFirst = null;
            first?.Invoke();
        }
    }

    static void Check(bool ok, string detail)
    {
        checks++;
        if (!ok) { failures++; Console.WriteLine("FAIL " + detail); }
    }

    static void Frame()
    {
        lock (Gate)
        {
            Invalidate(81, "gone");
            Trace.LogRegisterTracked("host", 81, 2, "Zombie");
            Trace.LogBindSyncId("spawn", 81, "Zombie", 10, 20);
            Trace.LogIncomingHitApply(81, 17, 2, false, false);
            Trace.LogClientTombstoneCreated(81, "Zombie", "gone");
            Trace.LogHitResolveFail(81, "gone");
        }
        Trace.FlushPerformance("client");
    }

    static void NoDebug(string label)
    {
        for (int i = 0; i < 512; i++) Frame();
        Lines.Clear();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20000; i++) Frame();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Console.WriteLine($"LOG-OUTSIDE-LOCK {label} frames=20000 bytes={bytes} lines={Lines.Count}");
        Check(bytes == 0 && Lines.Count == 0, label + " no allocation, no events");
        Lines.Clear();
    }

    static void Order(Capture sink)
    {
        var tombs = (IDictionary)Field("s_clientMobTombstonesBySyncId");
        tombs[7] = Activator.CreateInstance(tombs.GetType().GetGenericArguments()[1], true);
        sink.OnFirst = () => Trace.LogInvariantViolation("sink", "reentered");
        lock (Gate)
        {
            Invalidate(81, "old");
            lock (Gate)
            {
                Clear(7, "ttl_expired");
                Trace.LogRegisterTracked("host", 83, 2, "Zombie");
                Trace.LogInvariantViolation("index", "stale");
                Trace.LogClientDiagPerf(9, 8, 7, 6, 5);
            }
            Trace.FlushPerformance("client");
            Check(!tombs.Contains(7) && Lines.Count == 0, "nested Sync cannot drain");
        }
        Trace.FlushPerformance("client");
        var expected = new[] {
            (LogEventLevel.Debug, "[MobSync] REMOVE_ATTEMPT syncId=81 reason=\"invalidate:old\" destroyed=True depth=0 role=\"none\""),
            (LogEventLevel.Debug, "[MobSync] ◆ TOMBSTONE cleared syncId=7 reason=\"ttl_expired\""),
            (LogEventLevel.Debug, "[MobSync] ◎ REGISTER mob tracked \"host\" syncId=83 localIndex=2 type=\"Zombie\""),
            (LogEventLevel.Warning, "[MobSync] invariant violation reason=\"index\" detail=\"stale\""),
            (LogEventLevel.Information, "[MobSync] DIAG_PERF tombstoneLookups=9 tombstoneHits=8 resolveFails=7 hitResolveFails=6 missingSyncPackets=5"),
            (LogEventLevel.Warning, "[MobSync] invariant violation reason=\"sink\" detail=\"reentered\"")
        };
        Check(Lines.Where(l => !l.Text.StartsWith("[MobSync] PERF ")).SequenceEqual(expected),
              "FIFO, levels and text including reentrant sink: " + string.Join(" / ", Lines));
        Trace.LogLevelReset("test", "", 0);
        Lines.Clear();
    }

    static bool Destroyed(ref bool __result) { __result = true; return false; }
    static void Deaths(bool trace)
    {
        var tracked = (List<Mob>)Field("trackedMobs");
        var indices = (Dictionary<Mob,int>)Field("trackedMobIndices");
        var forward = (Dictionary<int,Mob>)Field("IdToMob");
        var reverse = (Dictionary<Mob,int>)Field("MobToId");
        var die = Method<Action<Mob,NetNode?,int,double,double,string,int,bool,long>>("CompleteMobDeath");
        const int count = 200;
        var actors = new Mob[count];
        for (int i = 0; i < count; i++)
        {
            var mob = actors[i] = (Mob)RuntimeHelpers.GetUninitializedObject(typeof(dc.en.mob.Zombie));
            GC.SuppressFinalize(mob);
            tracked.Add(mob);
            indices.Add(mob, i);
            forward.Add(1001+i, mob);
            reverse.Add(mob, 1001+i);
        }
        Lines.Clear();
        for (int i = 0; i < count; i++)
        {
            die(actors[i], null, 1001+i, 0, 0, "", 0, false, 0);
            Trace.LogRegisterTracked("client", 1001+i, i, "Zombie");
        }
        Trace.FlushPerformance("host");
        Check(tracked.Count + indices.Count + forward.Count + reverse.Count == 0, "200 terminal deaths clear all mappings");
        int info = Lines.Count(l => l.Level == LogEventLevel.Information);
        int removed = Lines.Count(l => l.Level == LogEventLevel.Debug && l.Text.Contains("REMOVE_ATTEMPT"));
        int registered = Lines.Count(l => l.Level == LogEventLevel.Debug && l.Text.Contains("REGISTER mob"));
        Console.WriteLine($"LOG-OUTSIDE-LOCK deaths={count} trace={trace} info={info} removed={removed} registered={registered}");
        Check(info <= 1 && removed == (trace ? 4 : 0) && registered == removed, "bounded deaths, independent register quota");
        if (!trace) return;
        Check(Lines.Count > 0 && Lines[0].Text.Contains("syncId=1001 reason=\"on_die\" destroyed=True"), "first death captured before cleanup");
        Thread.Sleep(1100);
        Trace.FlushPerformance("host");
        Trace.FlushPerformance("host");
        foreach (var kind in new[] { "REMOVE_ATTEMPT", "REGISTER" })
            Check(Lines.Count(l => l == (LogEventLevel.Debug, $"[MobSync] SUPPRESSED kind={kind} count=196")) == 1,
                  kind + " quiet window still reports exactly once");
        Trace.LogRegisterTracked("client", 5001, 0, "Zombie");
        Check(Lines.Count > 0 && Lines[^1].Text.Contains("syncId=5001"), "new window admits again");
        Lines.Clear();
    }

    static void RunMobPump(string burst)
    {
        // Consume the actual work item. Running the full UI pump also refreshes the Steam lobby.
        var type = typeof(DeadCellsMultiplayerMod.MainThreadPump);
        var queue = (ICollection)AccessTools.Field(type, "_mainThreadQueue").GetValue(null)!;
        var item = new object?[1];
        bool taken = (bool)AccessTools.Method(queue.GetType(), "TryDequeue").Invoke(queue, item)!;
        Check(taken && queue.Count == 0, burst + " schedules exactly one callback");
        if (!taken) return;
        AccessTools.Field(type, "_mainThreadQueueDepth").SetValue(null, queue.Count);
        var callback = (Action?)AccessTools.Field(item[0]!.GetType(), "Action").GetValue(item[0]);
        if (callback?.Method.DeclaringType != typeof(Trace) || callback.Method.Name != "Pump")
            throw new Exception("unexpected main-thread work item");
        callback();
    }

    static void FinalReset()
    {
        Lines.Clear();
        lock (Gate)
        {
            Trace.LogTrackingReset("offline", "none", "", "", 0, false, 0, "", 0, 0, "", 0, 0);
            Trace.LogInvariantViolation("terminal", "last");
            var visitor = new Thread(() => Trace.FlushPerformance("host")) { IsBackground = true };
            visitor.Start();
            if (!visitor.Join(5000)) throw new Exception("cross-thread flush waited for Sync");
            Check(Lines.Count == 0, "another thread cannot drain a locked producer");
        }
        RunMobPump("final reset");
        Check(Lines.Count == 2 && Lines[0].Text.Contains("reset path") &&
              Lines[1].Level == LogEventLevel.Warning && Lines[1].Text.Contains("terminal"),
              "inactive frame drains reset and warning in order");
        Lines.Clear();
        lock (Gate)
        {
            Trace.LogPacketGenerationRejected("first", 1, 2, 1);
            Trace.LogPacketGenerationRejected("second", 1, 2, 1);
        }
        Check(Lines.Count == 0, "second burst awaits its own pump");
        RunMobPump("second locked burst");
        Check(Lines.Count == 2 && Lines[0].Text.Contains("first") && Lines[1].Text.Contains("second"),
              "rearmed pump drains the second burst in order");
        Lines.Clear();
    }

    static void Focus(bool trace)
    {
        lock (Gate)
        {
            // Exhaust both ordinary Debug windows when tracing. Neither may mask ID 43.
            for (int id = 39; id < 43; id++)
            {
                Trace.LogBindSyncId("other", id, "Bat", 0, 0);
                Trace.LogIncomingHitApply(id, 1, 3, false, false);
            }
            Trace.LogBindSyncId("spawn", 43, "Zombie", 10.5, -20);
            Trace.LogIncomingHitApply(43, 17, 2, false, false);
            Trace.LogBindSyncId("repeat", 43, "Bat", 1, 1);
            Trace.LogIncomingHitApply(43, 4, 1, false, false);
            Trace.Drain();
            Check(Lines.Count == 0, $"focus trace={trace} deferred under Sync");
        }
        Trace.Drain();
        var info = Lines.Where(l => l.Level == LogEventLevel.Information).Select(l => l.Text).ToArray();
        Check(info.Count(t => t == "[MobSync] FOCUS syncId=43 event=\"BIND\" detail=\"reason=spawn type=Zombie x=10.5 y=-20\"") == 1,
              $"focus trace={trace} BIND at Information");
        Check(info.Count(t => t == "[MobSync] FOCUS syncId=43 event=\"APPLY_HIT\" detail=\"hp=17 user=2\"") == 1,
              $"focus trace={trace} APPLY_HIT at Information");
        Check(info.Length == 2 && Lines.Count == (trace ? 10 : 2),
              $"focus trace={trace} one per event, ordinary ids only with Debug: " + string.Join(" / ", Lines));
        Lines.Clear();
    }

    static void Floods()
    {
        var resolve = Method<Action<int,bool,bool,bool,string>>("LogResolveFailLocked");
        var before = (int)Field("s_diagResolveFails");
        lock (Gate)
        {
            for (int i = 0; i < 10; i++)
            {
                Trace.LogStaleTrackedMapping(701+i, i, "stale_" + i);
                resolve(701, false, false, true, "missing");
                Trace.LogInvariantViolation("index", "alias " + i);
                Trace.LogClientTombstoneRecovery(701+i, "Zombie", false, "missing");
            }
        }
        Trace.LogLevelReset("flood", "", 0);
        Check((int)Field("s_diagResolveFails") - before == 10, "resolve counter independent of admission");
        Check(Lines.Count(l => l.Level == LogEventLevel.Warning && l.Text.Contains("stale tracked")) == 1 &&
              Lines.Contains((LogEventLevel.Warning, "[MobSync] SUPPRESSED kind=STALE_MAPPING count=9")),
              "warning flood summarized despite different reasons");
        Check(Lines.Count(l => l.Level == LogEventLevel.Warning && l.Text.Contains("invariant violation")) == 4 &&
              Lines.Contains((LogEventLevel.Warning, "[MobSync] SUPPRESSED kind=INVARIANT count=6")),
              "per-entity integrity flood retains warning level");
        Check(Lines.Contains((LogEventLevel.Debug, "[MobSync] SUPPRESSED kind=RESOLVE_FAIL count=9")),
              "15-frame resolve throttle accounted");
        Check(Lines.Contains((LogEventLevel.Debug, "[MobSync] SUPPRESSED kind=TOMBSTONE_RECOVERY count=6")),
              "recovery quota independent of failure and warning");
        Lines.Clear();
    }

    // The five-second counter window. Its caller is a frame, a send or a receive callback.
    sealed class WindowSink : ILogEventSink
    {
        public readonly List<(int Thread, string Text)> Lines = new();
        public readonly ManualResetEventSlim Open = new(true), Stuck = new();
        public int Overlaps;
        int depth;
        public void Emit(LogEvent e)
        {
            if (Interlocked.Increment(ref depth) != 1) Interlocked.Increment(ref Overlaps);
            string text = e.RenderMessage(CultureInfo.InvariantCulture);
            if (!Open.IsSet && text.Contains(" g=AUD_B "))
            {
                Stuck.Set();
                Open.Wait(300); // bounded, so that a synchronous writer fails instead of hanging
            }
            lock (Lines) Lines.Add((Environment.CurrentManagedThreadId, text));
            Interlocked.Decrement(ref depth);
        }
        // The lines of the traffic and of the two test groups. Other groups of this process may be active too.
        public string[] Take()
        {
            lock (Lines)
            {
                var own = Lines.Select(l => l.Text).Where(t => t.StartsWith("[NetTraffic]") || t.Contains(" g=AUD_")).ToArray();
                Lines.Clear();
                return own;
            }
        }
        public bool Reach(int count) => SpinWait.SpinUntil(() => { lock (Lines) return Lines.Count(l => l.Text.Contains(" g=AUD_B ")) >= count; }, 5000);
    }

    static void Windows()
    {
        var trafficDeadline = AccessTools.StaticFieldRefAccess<long>(AccessTools.Field(typeof(NetTrafficDiagnostics), "_lastFlushTicks"));
        var groupDeadline = AccessTools.StaticFieldRefAccess<long>(AccessTools.Field(typeof(PerfCounters), "_lastFlush"));
        var finish = AccessTools.Method(typeof(PerfCounters), "Finish")?.CreateDelegate<Action>() ?? (() => { });
        var a = new PerfCounters.Counter("n");
        var b = new PerfCounters.Counter("n");
        PerfCounters.Register("AUD_A", a);
        PerfCounters.Register("AUD_B", b);
        var sink = new WindowSink();
        using var log = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        void Due()
        {
            trafficDeadline() = 0;
            groupDeadline() = Stopwatch.GetTimestamp() - 6 * Stopwatch.Frequency;
        }
        void Samples(int count) { a.Add(count); b.Add(count); NetTrafficDiagnostics.RecordSent("A\nB\n"u8); }
        void Claim(string role = "Client") { Due(); NetTrafficDiagnostics.TryFlush(log, role); }
        string Traffic(string role, int packets) => $"[NetTraffic] PERF role=\"{role}\" sentLines={2*packets} sentPackets={packets} sentBytes={4*packets} receivedLines=0 receivedBytes=0 sendErrors=0 budgetDrops=0";
        string Group(string name, string role, int n) => $"[TwinCells.Perf] g={name} role={role} n={n}";

        // Warm both paths and drop what earlier cases counted.
        Samples(1);
        Claim();
        Check(sink.Reach(1), "warm-up window arrives");
        finish();
        sink.Take();

        // One callback of a receive pass meets the deadline while the sink is stuck.
        Samples(3);
        Due();
        int game = Environment.CurrentManagedThreadId, turn = 0;
        var late = new List<string>();
        sink.Open.Reset();
        long started = Stopwatch.GetTimestamp();
        int ran = new ReceiveDrain(Stopwatch.GetTimestamp, Stopwatch.Frequency).Run(_ =>
        {
            if (turn++ == 0) NetTrafficDiagnostics.TryFlush(log, "Client");
            return turn <= 4 ? "MOBSTATE2" : null;
        }, (kind, ms) => { if (ms > 100) late.Add($"{kind} {ms:0} ms"); });
        double passMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Check(late.Count == 0 && passMs < 100, $"receive pass does not pay for the window: ran={ran} ms={passMs:0} overruns=[{string.Join(", ", late)}]");
        // The next deadline comes before the first window has left.
        Check(sink.Stuck.Wait(5000), "the first window reaches the sink");
        Samples(4);
        Claim("Host");
        sink.Open.Set();
        Check(sink.Reach(2), "two claimed windows arrive");
        Check(!sink.Lines.Any(l => l.Thread == game), "no window line is written by the claiming thread");
        finish();
        var lines = sink.Take();
        Check(sink.Overlaps == 0 && lines.SequenceEqual([Traffic("Client", 1), Group("AUD_A", "Client", 3), Group("AUD_B", "Client", 3),
              Traffic("Host", 1), Group("AUD_A", "Host", 4), Group("AUD_B", "Host", 4)]),
              $"windows stay whole, in order and exact, overlaps={sink.Overlaps}: " + string.Join(" / ", lines));

        // Shutdown with every pool thread busy: the exit path writes the claimed window itself.
        ThreadPool.GetMinThreads(out int minWorkers, out int minIo);
        ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);
        int cores = Environment.ProcessorCount;
        using var release = new ManualResetEventSlim();
        int busy = 0;
        if (!ThreadPool.SetMinThreads(cores, minIo) || !ThreadPool.SetMaxThreads(cores, maxIo)) throw new Exception("pool limits");
        try
        {
            for (int i = 0; i < cores; i++) ThreadPool.QueueUserWorkItem(_ => { Interlocked.Increment(ref busy); release.Wait(10000); });
            if (!SpinWait.SpinUntil(() => Volatile.Read(ref busy) == cores, 5000)) throw new Exception("pool not saturated");
            Samples(7);
            Claim();
            trafficDeadline() = long.MaxValue / 2; // how the counter drivers keep production windows out
            finish();
            Check(groupDeadline() <= Stopwatch.GetTimestamp(), "a claimed window keeps the time of its claim");
            lines = sink.Take();
            Check(lines.SequenceEqual([Traffic("Client", 1), Group("AUD_A", "Client", 7), Group("AUD_B", "Client", 7)]),
                  "shutdown writes the claimed window, format unchanged: " + string.Join(" / ", lines));
        }
        finally
        {
            release.Set();
            ThreadPool.SetMaxThreads(maxWorkers, maxIo);
            ThreadPool.SetMinThreads(minWorkers, minIo);
        }

        // Claims alone. Let the pool finish each window first, as in play. The pool may still start one
        // of its own threads now and then, so count the claims that allocate instead of the bytes.
        long bytes = 0;
        int dirty = 0;
        for (int i = 0; i < 300; i++)
        {
            Samples(1);
            Due();
            long before = GC.GetAllocatedBytesForCurrentThread();
            NetTrafficDiagnostics.TryFlush(log, "Client");
            PerfCounters.Tick(Stopwatch.GetTimestamp());
            long used = GC.GetAllocatedBytesForCurrentThread() - before;
            if (i >= 50) { bytes += used; if (used != 0) dirty++; }
            Check(sink.Reach(1), "window " + i);
            finish();
            sink.Take();
        }
        // The frame postfix is the second owner of the deadline. It has no traffic line.
        Samples(2);
        groupDeadline() = Stopwatch.GetTimestamp() - 6 * Stopwatch.Frequency;
        sink.Open.Reset();
        started = Stopwatch.GetTimestamp();
        PerfCounters.Tick(started);
        passMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        sink.Open.Set();
        Check(sink.Reach(1) && passMs < 100, $"frame tick only claims: ms={passMs:0}");
        finish();
        lines = sink.Take();
        Check(lines.SequenceEqual([Group("AUD_A", "Client", 2), Group("AUD_B", "Client", 2)]), "idle window: " + string.Join(" / ", lines));
        Console.WriteLine($"LOG-OUTSIDE-LOCK window claims=250 allocating={dirty} bytes={bytes}");
        Check(dirty <= 10, $"a claim allocates nothing itself: allocating={dirty} bytes={bytes}");
        // Leave no deadline for the cases above to meet.
        trafficDeadline() = groupDeadline() = Stopwatch.GetTimestamp();
    }


    public static void Run(string docs)
    {
        new Harmony("TwinCells.Offline.Log").Patch(AccessTools.PropertyGetter(typeof(dc.Entity), "destroyed"),
            new HarmonyMethod(typeof(LogChecks), nameof(Destroyed)));
        var sink = new Capture();
        var level = new LoggingLevelSwitch(LogEventLevel.Debug);
        using var logger = new LoggerConfiguration().MinimumLevel.ControlledBy(level).WriteTo.Sink(sink).CreateLogger();
        Log.Logger = logger;
        Settings.DebugMobsSyncTrace = false;
        NoDebug("trace-off");
        Deaths(false);
        Lines.Clear();
        lock (Gate) Trace.LogStaleTrackedMapping(24, 3, "missing");
        Trace.FlushPerformance("client");
        Check(Lines.Count == 1 && Lines[0].Level == LogEventLevel.Warning, "warning drains with trace off");
        Trace.LogPacketGenerationRejected("test", 4, 5, 6);
        Check(Lines.Count == 2 && Lines[^1].Level == LogEventLevel.Warning, "unlocked warning immediate");
        RunMobPump("earlier stale warning");
        FinalReset();
        Focus(false);
        Settings.DebugMobsSyncTrace = true;
        level.MinimumLevel = LogEventLevel.Information;
        NoDebug("debug-filtered");
        level.MinimumLevel = LogEventLevel.Debug;
        Order(sink);
        Floods();
        Deaths(true);
        // Deaths waits for the one-second window to expire.
        Focus(true);
        lock (Gate)
        {
            for (int i = 0; i < 10; i++) Trace.LogClientTombstoneCreated(i, "Zombie", "gone");
            Trace.LogFocusStateApply(43, 17);
        }
        Settings.DebugMobsSyncTrace = false;
        Trace.LogLevelReset("end", "", 0);
        Check(Lines.Count(l => l.Text == "[MobSync] SUPPRESSED kind=TOMBSTONE_CREATED count=6") == 1,
              "reset closes partial window after trace disabled");
        Check(Lines.Any(l => l.Level == LogEventLevel.Information && l.Text.Contains("life=17")), "focused breadcrumb preserved");
        Check(locked == 0, $"Serilog emits under Sync={locked}");
        Windows();
        foreach (var ext in new[]{"md","tsv"})
            Check(System.IO.File.ReadAllText($"{docs}/log-grammar.{ext}").Contains(Summary), "summary grammar " + ext);
        Console.WriteLine($"LOG-OUTSIDE-LOCK checks={checks} passed={checks-failures} failed={failures} locked={locked}");
        if (failures != 0) throw new Exception("mob logging regression");
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources $source -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try {
    $fixture.GetType('LogChecks',$true)::Run("$root/docs")
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    throw
}
