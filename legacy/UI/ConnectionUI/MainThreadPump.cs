using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Diagnostics;
using TwinCells.Network;
using TwinCells.Diagnostics;
using DeadCellsMultiplayerMod.Tools;

namespace DeadCellsMultiplayerMod;

/// <summary>
/// Unified main-thread pump: Frame-owned network dispatch and the regular UI queue.
/// </summary>
internal static class MainThreadPump
{
    private readonly struct MainThreadWorkItem
    {
        public readonly Action? Action;
        public readonly string? CoalesceKey;

        public MainThreadWorkItem(Action action)
        {
            Action = action;
            CoalesceKey = null;
        }

        public MainThreadWorkItem(string coalesceKey)
        {
            Action = null;
            CoalesceKey = coalesceKey;
        }
    }

    private static readonly ConcurrentQueue<MainThreadWorkItem> _mainThreadQueue = new();
    private static readonly ConcurrentDictionary<MethodInfo, string> _mainThreadActionLabelCache = new();
    private static readonly object MainThreadCoalesceSync = new();
    private static readonly Dictionary<string, Action> _coalescedMainThreadActions = new(StringComparer.Ordinal);
    private static readonly HashSet<string> _pendingCoalescedMainThreadKeys = new(StringComparer.Ordinal);
    private static int _mainThreadQueueDepth;
    private const int MainThreadQueueMaxActionsPerPump = 64;
    private const double MainThreadQueueBudgetMs = 4.0;

    private static readonly ReceiveDrain NetworkDrain = new(Stopwatch.GetTimestamp, Stopwatch.Frequency);

    private static readonly object CriticalMainThreadCoalesceSync = new();
    private static readonly Dictionary<string, Action> _criticalCoalescedActions = new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<string> _criticalCoalescedKeys = new();
    private const int MainThreadQueueMaxPendingCritical = 64;
    private static long _lastMainThreadCoalescedDropLogTicks;

    internal static void ResetMainThreadQueuesLocked()
    {
        while (_criticalCoalescedKeys.TryDequeue(out _)) { }
        lock (CriticalMainThreadCoalesceSync)
            _criticalCoalescedActions.Clear();

        _mainThreadQueueDepth = _mainThreadQueue.Count;
        lock (MainThreadCoalesceSync)
        {
            _coalescedMainThreadActions.Clear();
            _pendingCoalescedMainThreadKeys.Clear();
        }
    }

    internal static void EnqueueMainThread(Action action)
    {
        if (action == null)
            return;

        _mainThreadQueue.Enqueue(new MainThreadWorkItem(action));
        Interlocked.Increment(ref _mainThreadQueueDepth);
    }

    internal static void EnqueueMainThreadCoalesced(string coalesceKey, Action action)
    {
        if (action == null)
            return;

        if (string.IsNullOrWhiteSpace(coalesceKey))
        {
            EnqueueMainThread(action);
            return;
        }

        var shouldEnqueue = false;
        lock (MainThreadCoalesceSync)
        {
            _coalescedMainThreadActions[coalesceKey] = action;
            if (_pendingCoalescedMainThreadKeys.Add(coalesceKey))
                shouldEnqueue = true;
        }

        if (!shouldEnqueue)
            return;

        _mainThreadQueue.Enqueue(new MainThreadWorkItem(coalesceKey));
        Interlocked.Increment(ref _mainThreadQueueDepth);
    }

    internal static void EnqueueClientApplication(NetNode? owner, string key, Action apply)
    {
        EnqueueCriticalMainThreadCoalesced(key, () =>
        {
            if (owner?.IsLiveClientOwner() == true) apply();
        });
    }

    internal static void EnqueueCriticalMainThreadCoalesced(string coalesceKey, Action action)
    {
        if (action == null || string.IsNullOrWhiteSpace(coalesceKey))
            return;

        bool isNewKey;
        lock (CriticalMainThreadCoalesceSync)
        {
            isNewKey = !_criticalCoalescedActions.ContainsKey(coalesceKey);
            if (isNewKey && _criticalCoalescedActions.Count >= MainThreadQueueMaxPendingCritical)
            {
                LogCriticalMainThreadCoalescedDropRateLimited(coalesceKey);
                return;
            }

            _criticalCoalescedActions[coalesceKey] = action;
        }

        if (isNewKey)
            _criticalCoalescedKeys.Enqueue(coalesceKey);
    }

    private static void LogCriticalMainThreadCoalescedDropRateLimited(string key)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var minTicks = System.Diagnostics.Stopwatch.Frequency * 5L;
        var previous = Interlocked.Read(ref _lastMainThreadCoalescedDropLogTicks);
        if (previous != 0 && now - previous < minTicks)
            return;
        if (Interlocked.CompareExchange(ref _lastMainThreadCoalescedDropLogTicks, now, previous) != previous)
            return;

        LobbySession.Log?.Warning(
            "[NetMod] Rejected critical coalesced main-thread work because its queue is full (key={Key})",
            key);
    }

    internal static ReceiveDrain.Frame EnterFrame() => NetworkDrain.EnterFrame();
    internal static int ProcessNetworkFrame()
    {
        // Register RX before starting the 1 ms clock. Cold registration must not
        // displace the second critical callback in a frame with no network yet.
        var cap = ReceiveLog.Cap;
        bool loop = TwinCells.Platform.SwitchTable.Receive.FenceLoop;
        if (loop)
        {
            if (!NetworkDrain.CanRun) return 0;
            _pendingFence = null;
            if (_fenceFrame != ModEntry.BootFrame)
            {
                _fenceFrame = ModEntry.BootFrame;
                _extraRounds = 0;
                _usedTicks = 0;
            }
        }
        bool adaptive = !RetryingFence && TwinCells.Platform.SwitchTable.Receive.Adaptive;
        long start = loop ? NetworkDrain.Now : adaptive ? Stopwatch.GetTimestamp() : 0;
        int count = NetworkDrain.Run(RetryingFence ? RunFenceTurn : RunOne, RecordOverrun);
        bool hitCap = NetworkDrain.HitCap || (RetryingFence && !_stopAtCut && _pendingFence == null &&
            NetworkDrain.Now >= _retryDeadline);
        if (adaptive)
        {
            // One measured frame, independent of the frame rate. Reuse the same
            // 64-item / 1 ms scheduler and its reserved turns for up to four slices.
            if (count != 0 && hitCap && _previousDrainStart != 0)
            {
                _catchUpDeadline = start + 4 * Stopwatch.Frequency / 1000;
                _catchUpCapped = false;
                for (int slice = 1; slice < 4; slice++)
                {
                    count += NetworkDrain.Run(RunCatchUpTurn, RecordOverrun);
                    if (NetworkDrain.HitCap) continue;
                    hitCap = _catchUpCapped;
                    break;
                }
            }
            _previousDrainStart = start;
        }
        if (count != 0 && hitCap &&
            (!_criticalCoalescedKeys.IsEmpty || LobbySession.NetRef?.HasQueuedReceive() == true))
            cap.Add();
        if (count != 0) TwinCells.Modes.SharedLoot.SharedLootRun.FinishReceive();
        if (loop && !RetryingFence) _usedTicks += NetworkDrain.Now - start;
        return count;
    }

    private static class FenceMetrics
    {
        internal static readonly PerfCounters.Counter Loot = new("loot"), Exit = new("exit"),
            Extra = new("extra"), Released = new("released");
        internal static readonly PerfCounters.Histogram Duration = new("extraMs");
        static FenceMetrics() => PerfCounters.Register("RX_FENCE", Loot, Exit, Extra, Released, Duration);
    }

    // Only the game thread runs the pump. Charge the early drain and both retries
    // to the same stamp, excluding hero and mob simulation between the two phases.
    private static NetNode? _pendingFence, _retryOwner;
    private static long _fenceFrame, _usedTicks, _retryDeadline;
    private static int _extraRounds, _released;
    private static bool _stopAtCut;
    internal static bool RetryingFence => _retryOwner != null;

    internal static void RecordFenceItem(bool cut)
    {
        _released++;
        _stopAtCut |= cut;
    }

    private static string? RunFenceTurn(bool reserved)
    {
        // ReceiveDrain always permits its first action. Check even that action
        // against the remaining budget and stop after a transition marker.
        if (_stopAtCut || _fenceFrame != ModEntry.BootFrame || NetworkDrain.Now >= _retryDeadline) return null;
        return RunOne(reserved);
    }

    internal static void ContinueAfterLootFence()
    {
        if (_pendingFence == null || !NetworkDrain.CanEnterFrame) return;
        try
        {
            long remaining = Stopwatch.Frequency / 1000 - _usedTicks;
            if (remaining <= 0) return;
            _retryDeadline = NetworkDrain.Now + remaining;
            while (_pendingFence?.LootEffectsPending != null && _pendingFence == LobbySession.NetRef &&
                _fenceFrame == ModEntry.BootFrame && _extraRounds < 2)
            {
                long start = NetworkDrain.Now;
                if (start >= _retryDeadline) break;
                _retryOwner = _pendingFence;
                _stopAtCut = false;
                _released = 0;
                _extraRounds++;
                try
                {
                    using (EnterFrame()) ProcessNetworkFrame();
                }
                finally
                {
                    _retryOwner = null;
                    long elapsed = NetworkDrain.Now - start;
                    _usedTicks += elapsed;
                    FenceMetrics.Extra.Add();
                    FenceMetrics.Released.Add(_released);
                    FenceMetrics.Duration.Observe(elapsed * 1000.0 / Stopwatch.Frequency);
                }
            }
        }
        finally { _pendingFence = null; }
    }

    // Game thread only. A null from RunOne (including a loot fence) stops the
    // entire drain. Distinguish it from exhausting the shared deadline or age budget.
    private static long _previousDrainStart, _catchUpDeadline;
    private static bool _catchUpCapped;

    private static string? RunCatchUpTurn(bool reserved)
    {
        if (LobbySession.NetRef?.HasKeptBefore(_previousDrainStart) == true &&
            Stopwatch.GetTimestamp() < _catchUpDeadline)
            return RunOne(reserved);

        _catchUpCapped = true;
        return null;
    }

    private static void RecordOverrun(string line, double elapsed) =>
        ReceiveLog.Overrun(LobbySession.Log, NetNode.ReceiveKind(line), elapsed);

    private static bool _preferCritical = true;
    private static string? RunOne(bool reserved)
    {
        var net = LobbySession.NetRef;
        if (_retryOwner != null && (net != _retryOwner || net.LootEffectsPending == null)) return null;
        if (net != null) ReceiveLog.BlockedItems = 0;
        if (!reserved && net?.RunOneReceive(false) is { } ordinary) return ordinary;
        // Alternate the first opportunity when both control sources stay busy,
        // including frames where the very first action consumes the entire budget.
        if (reserved && !_preferCritical && net?.RunOneReceive(true) is { } control)
        {
            _preferCritical = true;
            return control;
        }
        if (_criticalCoalescedKeys.TryDequeue(out var key))
        {
            _preferCritical = false;
            Action? action;
            lock (CriticalMainThreadCoalesceSync)
                _criticalCoalescedActions.Remove(key, out action);
            try { action?.Invoke(); }
            catch (Exception ex) { LobbySession.Log?.Warning("[NetMod] Main thread task failed: {Message}", ex.Message); }
            return key;
        }
        if (reserved && net?.RunOneReceive(true) is { } urgent) return urgent;
        if (reserved && net?.RunOneReceive(false) is { } fallback) return fallback;
        if (net != null && ReceiveLog.BlockedItems != 0)
        {
            ReceiveLog.EndTurn();
            (net.FenceHeadIsExit ? FenceMetrics.Exit : FenceMetrics.Loot).Add();
            if (TwinCells.Platform.SwitchTable.Receive.FenceLoop) _pendingFence = net;
        }
        return null;
    }

    internal static void ProcessMainThreadQueue()
    {
        var hitchStart = RuntimeHitchWatch.Start();
        var perfEnabled = RuntimeHitchWatch.Enabled;
        var startDepth = Volatile.Read(ref _mainThreadQueueDepth);
        var processed = 0;
        var slowActions = 0;
        var maxActionMs = 0.0;
        var maxActionLabel = string.Empty;
        var actionsStart = RuntimeHitchWatch.Start();

        // Keep the Steam friends join page live without requiring the player to back out and
        // reopen it. The discovery pass is rate-limited to 2.5 seconds and stays on the game
        // thread so no Steam API call can outlive the title screen or process shutdown.
        try
        {
            LobbySession.TickSteamFriendLobbyRefresh();
        }
        catch (Exception ex)
        {
            LobbySession.Log?.Debug("[NetMod][Steam] Friend lobby refresh tick failed: {Message}", ex.Message);
        }

        while (_mainThreadQueue.TryDequeue(out var workItem))
        {
            Interlocked.Decrement(ref _mainThreadQueueDepth);
            Action? action = workItem.Action;
            var actionLabel = workItem.CoalesceKey;
            if (actionLabel != null)
            {
                lock (MainThreadCoalesceSync)
                {
                    _pendingCoalescedMainThreadKeys.Remove(actionLabel);
                    _coalescedMainThreadActions.TryGetValue(actionLabel, out action);
                    _coalescedMainThreadActions.Remove(actionLabel);
                }
            }

            if (action == null)
                continue;

            processed++;
            var actionStart = perfEnabled ? RuntimeHitchWatch.Start() : 0;
            try
            {
                action();
            }
            catch (Exception ex)
            {
                LobbySession.Log?.Warning("[NetMod] Main thread task failed: {Message}", ex.Message);
            }
            finally
            {
                if (perfEnabled)
                {
                    var actionMs = RuntimeHitchWatch.GetElapsedMilliseconds(actionStart);
                    if (actionMs > maxActionMs)
                    {
                        actionLabel ??= DescribeMainThreadAction(action);
                        maxActionMs = actionMs;
                        maxActionLabel = actionLabel;
                    }

                    if (actionMs >= RuntimeHitchWatch.MainThreadQueueActionSlowThresholdMs)
                    {
                        slowActions++;
                        actionLabel ??= DescribeMainThreadAction(action);
                        RuntimeHitchWatch.LogSlow(
                            LobbySession.Log,
                            $"LobbySession.MainThreadQueueAction:{actionLabel}",
                            actionMs,
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"action={actionLabel} processed={processed} startDepth={startDepth}"));
                    }
                }
            }

            if (processed >= MainThreadQueueMaxActionsPerPump)
                break;
            if (RuntimeHitchWatch.GetElapsedMilliseconds(actionsStart) >= MainThreadQueueBudgetMs)
                break;
        }

        var actionsMs = RuntimeHitchWatch.GetElapsedMilliseconds(actionsStart);
        var remainingDepth = Volatile.Read(ref _mainThreadQueueDepth);
        var observedDepth = System.Math.Max(startDepth, remainingDepth);
        if (perfEnabled && observedDepth >= RuntimeHitchWatch.MainThreadQueueDepthThreshold)
        {
            RuntimeHitchWatch.LogCount(
                LobbySession.Log,
                "LobbySession.MainThreadQueueDepth",
                observedDepth,
                RuntimeHitchWatch.MainThreadQueueDepthThreshold,
                string.Create(CultureInfo.InvariantCulture, $"processed={processed} remaining={remainingDepth}"));
        }

        if (actionsMs >= RuntimeHitchWatch.MainThreadQueueActionsSlowThresholdMs)
        {
            RuntimeHitchWatch.LogSlow(
                LobbySession.Log,
                "LobbySession.ExecuteMainThreadActions",
                actionsMs,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"processed={processed} slowActions={slowActions} maxAction={maxActionLabel} maxMs={maxActionMs:0.00} remaining={remainingDepth}"));
        }

        var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
        if (hitchMs >= RuntimeHitchWatch.MainThreadQueueSlowThresholdMs)
        {
            RuntimeHitchWatch.LogSlow(
                LobbySession.Log,
                "MainThreadPump.ProcessMainThreadQueue",
                hitchMs,
                string.Create(CultureInfo.InvariantCulture, $"processed={processed} startDepth={startDepth} remaining={remainingDepth}"));
        }
    }

    private static string DescribeMainThreadAction(Action? action)
    {
        if (action == null)
            return "null";

        var method = action.Method;
        return _mainThreadActionLabelCache.GetOrAdd(method, static m =>
        {
            var declaringType = m.DeclaringType?.FullName;
            if (!string.IsNullOrWhiteSpace(declaringType))
                return $"{declaringType}.{m.Name}";

            return m.Name;
        });
    }
}
