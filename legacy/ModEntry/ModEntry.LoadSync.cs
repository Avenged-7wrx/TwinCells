using System;
using dc.cine;
using dc.en;
using dc.level;
using dc.libs;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;
using TwinCells.Loading;
using TwinCells.Diagnostics;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private static readonly bool s_traceLevelLoads = Environment.GetEnvironmentVariable("COOP_PROBE") == "1";
    internal static bool TraceLevelLoads => s_traceLevelLoads;
    private const int LevelLoadTraceTimeoutMs = 90000;
    private const int UnstartedLevelLoadTimeoutMs = 15000;
    private LevelLoad? _levelLoad;

    // Player builds have no host loadMainLevel hook. Observe the shared commit, generator
    // and hero level change instead. Never feed these records into asset preparation.
    private LevelLoad? _playerLoad;
    private long _lastHeld;

    private void PlayerCommit(NetNode net, string kind, string target, long sequence, long tick)
    {
        if (s_traceLevelLoads || string.IsNullOrEmpty(target) || _netRole == NetRole.None ||
            net != _net || net != LobbySession.NetRef || !net.IsAlive) return;
        if (_playerLoad is { } current && current.Connection == net && current.Sequence == sequence &&
            current.Kind == kind && current.Target == target) return;
        _playerLoad = new LevelLoad(net, kind, target, sequence, tick);
    }

    private LevelLoad? PlayerLevelGraph(string target)
    {
        if (_netRole == NetRole.None || _net is not { IsAlive: true } net || net != LobbySession.NetRef)
            return null;
        if (_playerLoad is { } load && load.Connection == net)
        {
            if (load.Target == target) return load;
            // Do not attribute an eager child graph to its parent.
            if (load.FirstGraphEntry != 0 && load.GenEnd == 0) return null;
        }
        return _playerLoad = new LevelLoad(net, "graph", target, 0, 0) { HeldStart = _lastHeld };
    }

    private void CompletePlayerLevel(string target)
    {
        if (s_traceLevelLoads || _netRole == NetRole.None || _net is not { IsAlive: true } net ||
            net != LobbySession.NetRef || string.IsNullOrEmpty(target)) return;
        var load = _playerLoad;
        if (load == null || load.Connection != net || load.Target != target)
            load = new LevelLoad(net, "level", target, 0, 0) { HeldStart = _lastHeld };
        else
            _playerLoad = null;
        _lastHeld = CoopDiagTimers.HeldNow();
        try
        {
            Serilog.Log.Information(
                FrameLog.Load + "{Role} kind={Kind} level={Level} seq={Seq} originTickMs={Origin} " +
                "pairMs={Pair} HeldTransitionFrames={Held} genStartMs={GenStart} genEndMs={GenEnd} result=level",
                net.IsHost ? "host" : "client", load.Kind, target, load.Sequence, load.Origin,
                load.Offset(load.Authority), Math.Max(0, _lastHeld - load.HeldStart),
                load.Offset(load.GenStart), load.Offset(load.GenEnd));
        }
        catch (Exception) { /* Observations must never stop level entry. */ }
    }

    private LevelAssetReadAhead? _levelAssetReadAhead;
    private bool _clientLevelReadAheadHooks;
    private bool _clientTransitionHook;
    private nint _readAheadCine;

    private sealed class LevelLoad(NetNode connection, string kind, string target, long sequence, long commitTick,
        long origin = 0)
    {
        internal readonly NetNode Connection = connection;
        internal readonly string Kind = kind, Target = target;
        internal readonly long Sequence = sequence, CommitTick = commitTick;
        internal readonly long Origin = origin != 0 ? origin : commitTick != 0 ? commitTick : Environment.TickCount64;
        internal long HeldStart = CoopDiagTimers.HeldNow();
        internal nint Cine, Departure, Destination;
        internal bool NativeStarted;
        internal long CineStart, NativeStart, FirstGraphEntry;
        internal long Authority, GenStart, GenEnd, WorldEnd;
        internal long? HostSaveMs, HostDisposeMs, SnapshotMs;
        internal bool PrepAttempted;
        internal LevelAssetReadAhead.Job? Preparation;

        internal long? Offset(long tick) => tick != 0 ? tick - Origin : null;
    }

    private void InstallLevelLoadProbeHooks()
    {
        if (!s_traceLevelLoads) return;
        Hook_Game.loadMainLevel += Hook_LoadMainLevel;
        Hook__LevelTransition.__constructor__ += Hook_LevelTransitionConstruct;
        Hook__Save.save += MeasureHostLevelSave;
        Hook_Process.disposeImmediately += MeasureHostLevelDispose;
    }

    private void SetClientLevelReadAheadHooks(bool enabled)
    {
        _playerLoad = null;
        _lastHeld = CoopDiagTimers.HeldNow();
        // The native fallbacks cover story transitions without a co-op commit.
        // The probe already observes those entry points when enabled.
        if (s_traceLevelLoads || (enabled == _clientLevelReadAheadHooks && enabled == _clientTransitionHook)) return;
        // Record each successful subscription independently so a retry can resume after a throw.
        if (enabled && !_clientLevelReadAheadHooks)
        {
            Hook_Game.loadMainLevel += Hook_LoadMainLevel;
            _clientLevelReadAheadHooks = true;
        }
        if (enabled != _clientTransitionHook)
        {
            if (enabled) Hook__LevelTransition.__constructor__ += Hook_LevelTransitionConstruct;
            else Hook__LevelTransition.__constructor__ -= Hook_LevelTransitionConstruct;
            _clientTransitionHook = enabled;
        }
        if (!enabled)
        {
            if (_clientLevelReadAheadHooks) Hook_Game.loadMainLevel -= Hook_LoadMainLevel;
            _clientLevelReadAheadHooks = false;
            _readAheadCine = 0;
            if (_levelLoad is { } load) FinishLevelLoad(load, "session-ended");
        }
    }

    private LevelLoad? HostLevelBeforeGeneration() =>
        _levelLoad is { NativeStarted: true, Departure: not 0, FirstGraphEntry: 0, WorldEnd: 0 } load &&
        load.Connection.IsHost ? load : null;

    private void MeasureHostLevelSave(Hook__Save.orig_save orig, dc.User user, bool onlyGameData)
    {
        var load = HostLevelBeforeGeneration();
        var start = load != null ? Environment.TickCount64 : 0;
        try { orig(user, onlyGameData); }
        catch (Exception ex) { LobbySession.StorageFailure(ex); }
        finally
        {
            if (load != null) load.HostSaveMs = load.HostSaveMs.GetValueOrDefault() + Environment.TickCount64 - start;
        }
    }

    private void MeasureHostLevelDispose(Hook_Process.orig_disposeImmediately orig, dc.libs.Process self)
    {
        var load = HostLevelBeforeGeneration();
        var measure = load != null && self.HashlinkPointer == load.Departure;
        var start = measure ? Environment.TickCount64 : 0;
        try { orig(self); }
        finally
        {
            if (measure) load!.HostDisposeMs = load.HostDisposeMs.GetValueOrDefault() + Environment.TickCount64 - start;
        }
    }

    private NetNode? ObservedLevelLoadConnection()
    {
        if (_netRole == NetRole.None || (_netRole == NetRole.Host && !s_traceLevelLoads)) return null;
        var net = _net;
        return net is { IsAlive: true } && ReferenceEquals(net, LobbySession.NetRef) ? net : null;
    }

    internal void ObserveLevelCommit(NetNode net, string kind, string target, long sequence, long tick)
    {
        PlayerCommit(net, kind, target, sequence, tick);
        if (string.IsNullOrEmpty(target) || !ReferenceEquals(net, ObservedLevelLoadConnection())) return;
        if (_levelLoad is { } current && current.Connection == net && current.Kind == kind &&
            current.Sequence == sequence && current.Target == target) return;
        BeginLevelLoad(net, kind, target, sequence, tick, null, allowPreparation: true);
    }

    internal void CancelLevelRunCommit(NetNode? net, long sequence)
    {
        if (_playerLoad is { Kind: "run" } record && record.Connection == net && record.Sequence == sequence)
            _playerLoad = null;
        if (_levelLoad is { Kind: "run" } load && load.Connection == net && load.Sequence == sequence)
            FinishLevelLoad(load, "run-cancelled");
    }

    internal void CancelLevelExitCommit(NetNode? net, long sequence)
    {
        if (_playerLoad is { Kind: "exit" } record && record.Connection == net && record.Sequence == sequence)
            _playerLoad = null;
        if (_levelLoad is { Kind: "exit" } load && load.Connection == net && load.Sequence == sequence)
            FinishLevelLoad(load, "exit-failed");
    }

    private LevelLoad? BeginLevelLoad(NetNode net, string kind, string target, long sequence, long commitTick,
        LevelMap? map, bool allowPreparation)
    {
        if (_levelLoad is { } previous) FinishLevelLoad(previous, "superseded");
        bool attempt = allowPreparation && !net.IsHost && !IsProtectedLevelLoad(net);
        var job = attempt ? PrepareLevelAssets(target, map) : null;
        // A commit keeps its record even when the assets are already resident, so the
        // constructor and loader of its transition reuse that result instead of planning
        // again. Native transitions with nothing to read allocate nothing without the probe.
        if (!s_traceLevelLoads && job == null && !(attempt && kind is ("exit" or "run"))) return null;
        var load = new LevelLoad(net, kind, target, sequence, commitTick)
        {
            PrepAttempted = attempt,
            Preparation = job
        };
        _levelLoad = load;
        return load;
    }

    private static bool IsProtectedLevelLoad(NetNode net) =>
        net.RestartPending || net.ManualRestartDepartingWorld is not null ||
        (!net.IsHost && !net.LevelAssetReadAheadAllowed);

    private LevelAssetReadAhead.Job? PrepareLevelAssets(string target, LevelMap? map)
    {
        try
        {
            var job = NativeLevelAssets.Plan(target, map);
            if (job != null)
                (_levelAssetReadAhead ??= new LevelAssetReadAhead(LogLevelAssetFailure)).Enqueue(job);
            return job;
        }
        catch (Exception)
        {
            // Asset lookup is optional. Vanilla still owns all loading and error handling.
            return null;
        }
    }

    private void LogLevelAssetFailure(Exception error) =>
        Logger.Warning(error, "[NetMod][LoadSync] Asset read-ahead worker failed and cancelled the job");

    private void Hook_LevelTransitionConstruct(Hook__LevelTransition.orig___constructor__ orig,
        LevelTransition self, dc.String mainId, LevelMap map, int? linkId, CPoint reloadPosition, Ref<bool> instant)
    {
        LevelLoad? load = null;
        var net = ObservedLevelLoadConnection();
        if (!s_traceLevelLoads && net != null) _readAheadCine = self.HashlinkPointer;
        if (net != null &&
            (s_traceLevelLoads || (mainId != null && reloadPosition == null && !IsProtectedLevelLoad(net))))
        {
            var target = mainId?.ToString() ?? map?.id?.ToString();
            if (!string.IsNullOrEmpty(target))
            {
                var kind = mainId is null ? "z-door" : reloadPosition is null ? "story" : "reload";
                if (_levelLoad is { NativeStarted: false, Cine: 0 } active && active.Connection == net &&
                    active.Target == target && kind == "story" && active.Kind is "exit" or "run")
                    load = active;
                else
                    load = BeginLevelLoad(net, kind, target, 0, 0, map, allowPreparation: kind == "story");
                if (load != null)
                {
                    load.Cine = self.HashlinkPointer;
                    if (s_traceLevelLoads) load.CineStart = Environment.TickCount64;
                }
            }
        }
        else if (!s_traceLevelLoads && _levelLoad is { } previous)
            FinishLevelLoad(previous, "superseded");

        try { orig(self, mainId, map, linkId, reloadPosition, instant); }
        catch
        {
            if (load != null) FinishLevelLoad(load, "native-error");
            throw;
        }
    }

    private LevelLoad? EnterNativeLevelLoad(NetNode net, string? target, string kind, nint cine)
    {
        if (string.IsNullOrEmpty(target)) return null;
        var load = _levelLoad;
        if (load?.NativeStarted == true && load.WorldEnd == 0) return null; // Eager child in a parent load.
        if (load == null || load.Connection != net || load.Target != target || load.NativeStarted ||
            (cine != 0 && load.Cine != 0 && cine != load.Cine))
            load = BeginLevelLoad(net, kind, target, 0, 0, null, allowPreparation: kind == "main");
        if (load == null) return null;
        if (IsProtectedLevelLoad(net)) load.Preparation?.Cancel();
        load.NativeStarted = true;
        if (s_traceLevelLoads) load.NativeStart = Environment.TickCount64;
        return load;
    }

    private void Hook_LoadMainLevel(Hook_Game.orig_loadMainLevel orig, Game self, LevelTransition cine,
        dc.String destination, Ref<bool> shouldSave, int? forceSeed)
    {
        LevelLoad? load = null;
        if (ObservedLevelLoadConnection() is { } net && (s_traceLevelLoads || !IsProtectedLevelLoad(net)))
        {
            var cinePointer = cine?.HashlinkPointer ?? 0;
            // This constructor already considered preparation. Preserve the no-read
            // path for reloads and avoid a second lookup when its assets were cached.
            if (s_traceLevelLoads || _levelLoad != null || cinePointer == 0 || cinePointer != _readAheadCine)
                load = EnterNativeLevelLoad(net, destination?.ToString() ?? cine?.mainId?.ToString(), "main", cinePointer);
        }
        if (!s_traceLevelLoads && load == null && _levelLoad is { NativeStarted: false } previous)
            FinishLevelLoad(previous, "superseded");
        if (s_traceLevelLoads && load != null && load.Connection.IsHost)
            load.Departure = self.curLevel?.HashlinkPointer ?? 0;
        // #9938:17 enters here. The old hero is still in the source map. The
        // same transition reads its offset again at :99, after #656 returns.
        var client = LobbySession.NetRef;
        CPoint? point = null;
        (int X, int Y) from = default;
        try
        {
            if (client is { IsHost: false, IsAlive: true } && cine?.heroPosAfterBossRuneReload is { } pending &&
                self?.hero is { } hero)
            {
                from = (hero.cx, hero.cy);
                point = pending;
            }
        }
        catch (Exception error) { Serilog.Log.Warning(error, "[NetMod] Unable to sample the reload origin"); }
        try { orig(self, cine, destination, shouldSave, forceSeed); }
        catch
        {
            if (load != null) FinishLevelLoad(load, "native-error");
            throw;
        }
        if (point != null && ReferenceEquals(client, LobbySession.NetRef))
        {
            try { GameDataSync.LandReload(self, point, from); }
            catch (Exception error) { Serilog.Log.Warning(error, "[NetMod] Keeping native landing after a reload placement error"); }
        }
        if (load != null) CompleteNativeLevelLoad(load, self);
    }

    private void CompleteNativeLevelLoad(LevelLoad load, Game game)
    {
        load.Preparation?.Cancel();
        if (!ReferenceEquals(_levelLoad, load)) return;
        if (!s_traceLevelLoads)
        {
            _levelLoad = null;
            return;
        }
        load.WorldEnd = Environment.TickCount64;
        load.Destination = game.curLevel?.HashlinkPointer ?? 0;
    }

    private LevelLoad? ObserveLevelGraph(string target) =>
        _levelLoad is { NativeStarted: true, WorldEnd: 0 } load && load.Target == target ? load : null;

    internal static void RecordLevelSnapshot(NetNode net, string target, long transfer, long headerTick)
    {
        if (headerTick == 0 || Instance is not { } entry) return;
        var elapsed = Environment.TickCount64 - headerTick;
        if (entry._levelLoad is { } load && load.Connection == net && load.Target == target && load.SnapshotMs == null)
        {
            load.SnapshotMs = elapsed;
            return;
        }

        // A late-join or activation snapshot can complete without a native level-load trace.
        var snapshot = new LevelLoad(net, "snapshot", target, transfer, 0, headerTick) { SnapshotMs = elapsed };
        try { entry.WriteLevelLoad(snapshot, "snapshot", 0); } catch { }
    }

    private void TickLevelLoad(LevelLoad load)
    {
        var elapsed = Environment.TickCount64 - load.Origin;
        if (!ReferenceEquals(load.Connection, LobbySession.NetRef) || !load.Connection.IsAlive)
            FinishLevelLoad(load, "session-ended");
        else if (load.Kind == "run" && !load.NativeStarted && load.Connection.RestartPending)
            FinishLevelLoad(load, "restart");
        else if (elapsed >= (load.NativeStarted ? LevelLoadTraceTimeoutMs : UnstartedLevelLoadTimeoutMs))
            FinishLevelLoad(load, "timeout");
    }

    private void ObserveLevelControl(LevelLoad load, Game game, Hero hero)
    {
        if (load.WorldEnd == 0 || load.Destination == 0 || hero._level?.HashlinkPointer != load.Destination) return;
        var controller = hero.controller;
        if (controller?.parent is not { } parent || controller.manualLock || parent.isLocked ||
            game.curCine != null || game.paused || game.hasCinematic() || hero.controlsLocked(Ref<bool>.Null) ||
            hero.life <= 0 || IsLocalPlayerDowned()) return;
        FinishLevelLoad(load, "control", Environment.TickCount64);
    }

    private void FinishLevelLoad(LevelLoad load, string result, long control = 0)
    {
        if (!ReferenceEquals(_levelLoad, load)) return;
        _levelLoad = null;
        var job = load.Preparation;
        job?.Cancel();
        if (!s_traceLevelLoads) return;
        WriteLevelLoad(load, result, control);
    }

    private void WriteLevelLoad(LevelLoad load, string result, long control)
    {
        static long? Span(long start, long end) => start != 0 && end >= start ? end - start : null;
        var job = load.Preparation;
        Logger.Information(
            FrameLog.Load + "{Role} kind={Kind} level={Level} seq={Seq} originTickMs={Origin} " +
            "commitMs={Commit} prepStartMs={PrepStart} prepEndMs={PrepEnd} pairMs={Pair} " +
            "genStartMs={GenStart} genEndMs={GenEnd} worldEndMs={WorldEnd} controlMs={Control} " +
            "cineMs={Cine} hostPreGenMs={HostPreGen} hostSaveMs={HostSave} hostDisposeMs={HostDispose} " +
            "layoutBuildMs={LayoutBuild} snapshotMs={Snapshot} " +
            "prep={Prep} bytes={Bytes} result={Result} HeldTransitionFrames={Held}",
            load.Connection.IsHost ? "host" : "client", load.Kind, load.Target, load.Sequence, load.Origin,
            load.Offset(load.CommitTick), load.Offset(job?.Start ?? 0), load.Offset(job?.End ?? 0),
            load.Offset(load.Authority), load.Offset(load.GenStart), load.Offset(load.GenEnd), load.Offset(load.WorldEnd),
            load.Offset(control), Span(load.CineStart, load.NativeStart),
            load.Connection.IsHost ? Span(load.NativeStart, load.FirstGraphEntry) : null, load.HostSaveMs, load.HostDisposeMs,
            Span(load.GenEnd, load.WorldEnd), load.SnapshotMs, job is null ? (load.PrepAttempted ? "unavailable" : "off") :
                job.End == 0 ? "cancelled-in-flight" : job.Status, job?.Bytes ?? 0, result, Math.Max(0, CoopDiagTimers.HeldNow() - load.HeldStart));
    }
}
