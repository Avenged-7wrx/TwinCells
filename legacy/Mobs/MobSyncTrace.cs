using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using DeadCellsMultiplayerMod;
using Serilog;
using Serilog.Events;
using TwinCells.Diagnostics;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

/// <summary>Opt-in verbose tracing for mob sync (env DCCM_MOB_SYNC_TRACE=1 or debug settings).</summary>
internal static class MobSyncTrace
{
    private static long s_hostObservationCalls;
    private static long s_hostVisibleObservations;
    private static long s_hostAnimPayloadBuilds;
    private static long s_hostStatePayloadBuilds;
    private static long s_wireSendBatches;
    private static long s_wireSendEntries;
    private static long s_wireSendBytes;
    private static long s_wireReceiveBatches;
    private static long s_wireReceiveEntries;
    private static long s_wireReceiveBytes;
    private static long s_lastPerfLogTicks;
    private static readonly ConcurrentDictionary<string, long> s_focusLogLastTicks = new();
    private static readonly long FocusLogIntervalTicks = Math.Max(1L, Stopwatch.Frequency);

    private static readonly bool EnvTraceEnabled = string.Equals(
        Environment.GetEnvironmentVariable("DCCM_MOB_SYNC_TRACE"),
        "1",
        StringComparison.Ordinal);
    private static readonly bool EnvAssertEnabled = string.Equals(
        Environment.GetEnvironmentVariable("DCCM_MOB_SYNC_ASSERT"),
        "1",
        StringComparison.Ordinal);
    internal static readonly bool ClientDiagProbeEnabled = Environment.GetEnvironmentVariable(
        TwinCells.Platform.SwitchTable.ProbeName) == TwinCells.Platform.SwitchTable.On;

    public static bool Enabled => EnvTraceEnabled || MultiplayerSettingsStorage.DebugMobsSyncTrace;
    public static bool AssertEnabled => EnvAssertEnabled || MultiplayerSettingsStorage.DebugMobsSyncTrace;

    // B01 totals are independent of sampling and the Debug threshold. Probe
    // fields are populated only with detailed tracing enabled.
    internal static class Attacks
    {
        internal static readonly PerfCounters.Counter Culled = new("culled");
        internal static readonly PerfCounters.Counter Teleport = new("teleport");
        internal static readonly PerfCounters.Counter Tells = new("tells");
        internal static readonly PerfCounters.Counter Shots = new("shots");
        internal static readonly PerfCounters.Counter Truncated = new("truncated");
        // Wind-ups that the game did not take, and blows that came without theirs and therefore hurt nobody.
        internal static readonly PerfCounters.Counter Refused = new("refused");
        internal static readonly PerfCounters.Counter Silent = new("silent");
        static Attacks() => PerfCounters.Register("MOB_ATTACK", Culled, Teleport, Tells, Shots, Truncated, Refused, Silent);
    }

    // Only the pending boss queue delays dispatch after the game-thread drain.
    // The packet copy retains the same skill string through retry. Keep diagnostic
    // stamps bounded even when the real queue discards an entry without replay.
    private static (string? Skill, int Index, int Generation, int Seq, double Frame)[]? s_queued;
    private static int s_nextQueued, s_ordinal;
    private static double s_dispatchFrame = double.NaN;

    internal static void Queued(in NetNode.MobAttack attack, double frame)
    {
        s_queued ??= new (string?, int, int, int, double)[64];
        s_queued[s_nextQueued++ & 63] = (attack.SkillId, attack.Index, attack.Generation, attack.AttackSeq, frame);
    }

    internal static void Cue(string role, int id, int generation, string type, string skill,
        int seq, double frame, double x, double y, double dx = 0, double dy = 0)
    {
        double age = 0;
        if (role == "client" && s_queued != null)
        {
            for (int i = 0; i < s_queued.Length; i++)
            {
                ref var pending = ref s_queued[i];
                if (!ReferenceEquals(pending.Skill, skill) || pending.Index != id ||
                    pending.Generation != generation || pending.Seq != seq) continue;
                age = Math.Max(0, frame - pending.Frame);
                pending = default;
                break;
            }
        }
        if (s_dispatchFrame != frame) { s_dispatchFrame = frame; s_ordinal = 0; }
        int ordinal = ++s_ordinal;
        if (!Admit("ATTACK_CUE")) return;
        Write(LogEventLevel.Debug,
            "[MobSync] ATTACK_CUE role={Role:l} gen={Gen} syncId={Id} type={Type:l} skill={Skill:l} seq={Seq} utcMs={UtcMs} frame={Frame} ordinal={Ordinal} queueF={QueueF} x={X} y={Y} gapPx={GapPx}",
            role, generation, id, type, skill, seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), frame,
            ordinal, age, x, y, Math.Sqrt(dx * dx + dy * dy));
    }

    // Probe the append interval of this execute only. A cue is not evidence that
    // a shot spawned. Neither deferred spawns nor nested OldSkill base calls are
    // counted as a second shot. No projectile or level reference enters the FIFO.
    internal static int BeforeExecute(dc.en.Mob? owner)
    {
        if (owner == null || !EntityDebug) return -1;
        try { return owner._level?.entities?.length ?? -1; }
        catch { return -1; }
    }

    internal static void AfterExecute(dc.en.Mob owner, string skill, int first, int generation, string role,
        object sync, Dictionary<dc.en.Mob, int> ids)
    {
        try
        {
            long utcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var level = owner._level;
            var entities = level?.entities;
            if (entities == null || role == "none" || string.IsNullOrWhiteSpace(skill)) return;
            int end = entities.length;
            if (end <= first) return;
            // A trace read must never mint an ID for an unregistered host actor.
            int id;
            lock (sync) if (!ids.TryGetValue(owner, out id)) return;
            double frame = level!.ftime;
            if (end - first > 64) { Attacks.Truncated.Add(); end = first + 64; }
            int shot = 0;
            for (int i = first; i < end; i++)
            {
                if (entities.getDyn(i) is not dc.en.Bullet bullet || bullet.destroyed ||
                    bullet.parent is not { } parent || (!ReferenceEquals(parent, owner) &&
                    (owner.HashlinkPointer == IntPtr.Zero || parent.HashlinkPointer != owner.HashlinkPointer))) continue;
                shot++;
                Attacks.Shots.Add();
                if (!Admit("SHOT")) continue;
                double x = (bullet.cx + bullet.xr) * MobsSynchronization.PixelsPerCase;
                double y = (bullet.cy + bullet.yr) * MobsSynchronization.PixelsPerCase;
                Write(LogEventLevel.Debug,
                    "[MobSync] SHOT role={Role:l} gen={Gen} syncId={Id} type={Type:l} skill={Skill:l} shot={Shot} utcMs={UtcMs} frame={Frame} x={X} y={Y}",
                    role, generation, id, owner.GetType().Name, skill, shot,
                    utcMs, frame, x, y);
            }
        }
        catch (Exception)
        {
            // Diagnostics may miss a retired proxy. Do not lose the reliable cue.
            Attacks.Truncated.Add();
        }
    }

    public static void RecordHostObservation(bool visible, bool builtAnimPayload, bool builtStatePayload)
    {
        if (!Enabled)
            return;

        Interlocked.Increment(ref s_hostObservationCalls);
        if (visible)
            Interlocked.Increment(ref s_hostVisibleObservations);
        if (builtAnimPayload)
            Interlocked.Increment(ref s_hostAnimPayloadBuilds);
        if (builtStatePayload)
            Interlocked.Increment(ref s_hostStatePayloadBuilds);
    }

    public static void RecordWireSend(string kind, int entries, int bytes)
    {
        if (!Enabled)
            return;

        Interlocked.Increment(ref s_wireSendBatches);
        Interlocked.Add(ref s_wireSendEntries, entries);
        Interlocked.Add(ref s_wireSendBytes, bytes);
    }

    public static void RecordWireReceive(string kind, int entries, int bytes)
    {
        if (!Enabled)
            return;

        Interlocked.Increment(ref s_wireReceiveBatches);
        Interlocked.Add(ref s_wireReceiveEntries, entries);
        Interlocked.Add(ref s_wireReceiveBytes, bytes);
    }

    public static void FlushPerformance(string role)
    {
        FlushLines();
        if (!Enabled)
            return;

        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref s_lastPerfLogTicks);
        if (previous != 0 && now - previous < Stopwatch.Frequency * 5L)
            return;
        Interlocked.Exchange(ref s_lastPerfLogTicks, now);

        var observations = Interlocked.Exchange(ref s_hostObservationCalls, 0);
        var visible = Interlocked.Exchange(ref s_hostVisibleObservations, 0);
        var animBuilds = Interlocked.Exchange(ref s_hostAnimPayloadBuilds, 0);
        var stateBuilds = Interlocked.Exchange(ref s_hostStatePayloadBuilds, 0);
        var sendBatches = Interlocked.Exchange(ref s_wireSendBatches, 0);
        var sendEntries = Interlocked.Exchange(ref s_wireSendEntries, 0);
        var sendBytes = Interlocked.Exchange(ref s_wireSendBytes, 0);
        var receiveBatches = Interlocked.Exchange(ref s_wireReceiveBatches, 0);
        var receiveEntries = Interlocked.Exchange(ref s_wireReceiveEntries, 0);
        var receiveBytes = Interlocked.Exchange(ref s_wireReceiveBytes, 0);

        Write(LogEventLevel.Information,
            "[MobSync] PERF role={Role} observe={Observe} visible={Visible} animBuild={AnimBuild} stateBuild={StateBuild} sendBatches={SendBatches} sendEntries={SendEntries} sendBytes={SendBytes} recvBatches={ReceiveBatches} recvEntries={ReceiveEntries} recvBytes={ReceiveBytes}",
            role ?? string.Empty,
            observations,
            visible,
            animBuilds,
            stateBuilds,
            sendBatches,
            sendEntries,
            sendBytes,
            receiveBatches,
            receiveEntries,
            receiveBytes);
    }

    public static void LogSendStatesBatch(string role, IReadOnlyList<NetNode.MobStateSnapshot> states)
    {
        if (!Enabled || states == null || states.Count == 0)
            return;

        MinMaxSyncId(states, static s => s.Index, out var minId, out var maxId);
        Write(LogEventLevel.Information,
            "[MobSync] → SEND states {Role} count={Count} syncIdMin={SyncIdMin} syncIdMax={SyncIdMax}",
            role,
            states.Count,
            minId,
            maxId);
    }

    public static void LogSendDrawBatch(string role, IReadOnlyList<NetNode.MobDraw> draws)
    {
        if (!Enabled || draws == null || draws.Count == 0)
            return;

        MinMaxSyncId(draws, static d => d.MobIndex, out var minId, out var maxId);
        Write(LogEventLevel.Information,
            "[MobSync] → SEND draws {Role} count={Count} syncIdMin={SyncIdMin} syncIdMax={SyncIdMax}",
            role,
            draws.Count,
            minId,
            maxId);
    }

    public static void LogSendMovesBatch(string role, IReadOnlyList<NetNode.MobMoveSnapshot> moves)
    {
        if (!Enabled || moves == null || moves.Count == 0)
            return;

        MinMaxSyncId(moves, static m => m.Index, out var minId, out var maxId);
        Write(LogEventLevel.Information,
            "[MobSync] в†’ SEND moves {Role} count={Count} syncIdMin={SyncIdMin} syncIdMax={SyncIdMax}",
            role,
            moves.Count,
            minId,
            maxId);
    }

    public static void LogRecvStates(string context, IReadOnlyList<NetNode.MobStateSnapshot> states)
    {
        if (!Enabled || states == null || states.Count == 0)
            return;

        MinMaxSyncId(states, static s => s.Index, out var minId, out var maxId);
        Write(LogEventLevel.Information,
            "[MobSync] ← RECV states {Context} count={Count} syncIdMin={SyncIdMin} syncIdMax={SyncIdMax}",
            context,
            states.Count,
            minId,
            maxId);
    }

    public static void LogRecvAttacks(string context, IReadOnlyList<NetNode.MobAttack> attacks)
    {
        if (!Enabled || attacks == null || attacks.Count == 0)
            return;

        MinMaxSyncId(attacks, static a => a.Index, out var minId, out var maxId);
        Write(LogEventLevel.Information,
            "[MobSync] ← RECV attacks {Context} count={Count} syncIdMin={SyncIdMin} syncIdMax={SyncIdMax}",
            context,
            attacks.Count,
            minId,
            maxId);
    }

    public static void LogRecvMoves(string context, IReadOnlyList<NetNode.MobMoveSnapshot> moves)
    {
        if (!Enabled || moves == null || moves.Count == 0)
            return;

        MinMaxSyncId(moves, static m => m.Index, out var minId, out var maxId);
        Write(LogEventLevel.Information,
            "[MobSync] в†ђ RECV moves {Context} count={Count} syncIdMin={SyncIdMin} syncIdMax={SyncIdMax}",
            context,
            moves.Count,
            minId,
            maxId);
    }

    public static void LogRecvDraws(string context, IReadOnlyList<NetNode.MobDraw> draws)
    {
        if (!Enabled || draws == null || draws.Count == 0)
            return;

        MinMaxSyncId(draws, static d => d.MobIndex, out var minId, out var maxId);
        Write(LogEventLevel.Information,
            "[MobSync] ← RECV draws {Context} count={Count} syncIdMin={SyncIdMin} syncIdMax={SyncIdMax}",
            context,
            draws.Count,
            minId,
            maxId);
    }

    public static void LogRecvHits(string context, IReadOnlyList<NetNode.MobHit> hits)
    {
        if (!Enabled || hits == null || hits.Count == 0)
            return;

        MinMaxSyncId(hits, static h => h.MobIndex, out var minId, out var maxId);
        Write(LogEventLevel.Information,
            "[MobSync] ← RECV hits {Context} count={Count} syncIdMin={SyncIdMin} syncIdMax={SyncIdMax}",
            context,
            hits.Count,
            minId,
            maxId);
    }

    public static void LogRecvDies(string context, IReadOnlyList<NetNode.MobDie> dies)
    {
        if (!Enabled || dies == null || dies.Count == 0)
            return;

        MinMaxSyncId(dies, static d => d.MobIndex, out var minId, out var maxId);
        Write(LogEventLevel.Information,
            "[MobSync] ← RECV dies {Context} count={Count} syncIdMin={SyncIdMin} syncIdMax={SyncIdMax}",
            context,
            dies.Count,
            minId,
            maxId);
    }

    public static void LogSendMobEvents(string role, IReadOnlyList<NetNode.MobEventUpdate> updates)
    {
        if (!EntityDebug || updates == null || updates.Count == 0)
            return;

        for (var i = 0; i < updates.Count; i++)
        {
            if (!Admit("SEND_EVENT"))
                continue;
            var u = updates[i];
            var events = u.Events;
            var summary = SummarizeEvents(events);
            Write(LogEventLevel.Debug,
                "[MobSync] → SEND mobEvent {Role} syncId={SyncId} x={X} y={Y} dir={Dir} type={MobType} events={EventSummary}",
                role,
                u.Index,
                u.X,
                u.Y,
                u.Dir,
                u.Type ?? string.Empty,
                summary);
        }
    }

    public static void LogRegisterTracked(string role, int syncId, int localIndex, string mobType)
    {
        if (!Admit("REGISTER"))
            return;

        Write(LogEventLevel.Debug,
            "[MobSync] ◎ REGISTER mob tracked {Role} syncId={SyncId} localIndex={LocalIndex} type={MobType}",
            role,
            syncId,
            localIndex,
            mobType ?? string.Empty);
    }

    public static void LogBindSyncId(string reason, int syncId, string mobType, double x, double y)
    {
        if (syncId == MobsSynchronization.ClientFocusDesyncSyncId)
        {
            LogFocus("BIND", syncId, string.Create(CultureInfo.InvariantCulture,
                $"reason={reason} type={mobType} x={x} y={y}"), 0);
            return;
        }

        if (!Admit("BIND"))
            return;

        Write(LogEventLevel.Debug,
            "[MobSync] ◎ BIND syncId reason={Reason} syncId={SyncId} type={MobType} x={X} y={Y}",
            reason,
            syncId,
            mobType ?? string.Empty,
            x,
            y);
    }

    public static void LogRegistryRebuild(
        string role,
        string levelId,
        int trackedBefore,
        int trackedAfter,
        int registryCount,
        int minSyncId,
        int maxSyncId,
        int nextRuntimeSyncId,
        int generation,
        int identityToken)
    {
        if (!Enabled)
            return;

        Write(LogEventLevel.Information,
            "[MobSync] REBUILD role={Role} level={LevelId} trackedBefore={TrackedBefore} trackedAfter={TrackedAfter} registryCount={RegistryCount} minSyncId={MinSyncId} maxSyncId={MaxSyncId} nextRuntimeSyncId={NextRuntimeSyncId} generation={Generation} identityToken={IdentityToken}",
            role ?? string.Empty,
            levelId ?? string.Empty,
            trackedBefore,
            trackedAfter,
            registryCount,
            minSyncId,
            maxSyncId,
            nextRuntimeSyncId,
            generation,
            identityToken);
    }

    public static void LogLevelReset(string reason, string levelId, int trackedBefore)
    {
        s_queued = null;
        s_dispatchFrame = double.NaN;
        FlushLines(reset: true);
        if (!Enabled)
            return;

        Write(LogEventLevel.Information,
            "[MobSync] RESET reason={Reason} level={LevelId} trackedBefore={TrackedBefore}",
            reason ?? string.Empty,
            levelId ?? string.Empty,
            trackedBefore);
    }

    public static void LogEntitiesPostCreateHookEntered(
        string role,
        string levelId,
        string levelKey,
        int entityCount,
        int trackedBefore,
        string currentLevelKey,
        bool identityReady,
        int currentIdentityToken,
        string lastResetReason)
    {
        Write(LogEventLevel.Information,
            "[MobSync] entitiesPostCreate hook entered level={LevelId} levelRef={LevelRef} role={Role} entityCount={EntityCount} trackedBefore={TrackedBefore} currentLevelRef={CurrentLevelRef} identityReady={IdentityReady} currentIdentityToken={CurrentIdentityToken} lastResetReason={LastResetReason}",
            levelId ?? string.Empty,
            levelKey ?? string.Empty,
            role ?? string.Empty,
            entityCount,
            trackedBefore,
            currentLevelKey ?? string.Empty,
            identityReady,
            currentIdentityToken,
            lastResetReason ?? string.Empty);
    }

    public static void LogEntitiesPostCreateDuplicateIgnored(
        string role,
        string levelId,
        string levelKey,
        int entityCount,
        int trackedCurrent,
        int candidateIdentityToken,
        string currentLevelKey)
    {
        Write(LogEventLevel.Information,
            "[MobSync] entitiesPostCreate duplicate ignored reason=committed_identity_duplicate level={LevelId} levelRef={LevelRef} role={Role} entityCount={EntityCount} trackedCurrent={TrackedCurrent} candidateIdentityToken={CandidateIdentityToken} currentLevelRef={CurrentLevelRef}",
            levelId ?? string.Empty,
            levelKey ?? string.Empty,
            role ?? string.Empty,
            entityCount,
            trackedCurrent,
            candidateIdentityToken,
            currentLevelKey ?? string.Empty);
    }

    public static void LogRebuildCandidate(
        string role,
        string levelId,
        string levelKey,
        int entityCount,
        int candidateTracked,
        int candidateIdentityToken,
        int trackedBefore,
        int currentIdentityToken,
        string currentLevelKey,
        string lastResetLevelKey,
        int lastResetTrackedCount,
        int lastResetIdentityToken,
        string lastCommittedLevelKey,
        int lastCommittedTrackedCount,
        int lastCommittedIdentityToken,
        string lastResetReason)
    {
        Write(LogEventLevel.Information,
            "[MobSync] rebuild candidate entityCount={EntityCount} candidateTracked={CandidateTracked} level={LevelId} levelRef={LevelRef} role={Role} trackedBefore={TrackedBefore} candidateIdentityToken={CandidateIdentityToken} currentIdentityToken={CurrentIdentityToken} currentLevelRef={CurrentLevelRef} lastResetLevelRef={LastResetLevelRef} lastResetTracked={LastResetTracked} lastResetIdentityToken={LastResetIdentityToken} lastCommittedLevelRef={LastCommittedLevelRef} lastCommittedTracked={LastCommittedTracked} lastCommittedIdentityToken={LastCommittedIdentityToken} lastResetReason={LastResetReason}",
            entityCount,
            candidateTracked,
            levelId ?? string.Empty,
            levelKey ?? string.Empty,
            role ?? string.Empty,
            trackedBefore,
            candidateIdentityToken,
            currentIdentityToken,
            currentLevelKey ?? string.Empty,
            lastResetLevelKey ?? string.Empty,
            lastResetTrackedCount,
            lastResetIdentityToken,
            lastCommittedLevelKey ?? string.Empty,
            lastCommittedTrackedCount,
            lastCommittedIdentityToken,
            lastResetReason ?? string.Empty);
    }

    public static void LogRebuildDecision(
        string role,
        string levelId,
        string levelKey,
        string decision,
        string reason,
        int trackedBefore,
        int trackedAfter,
        int entityCount,
        int candidateTracked,
        int baselineTrackedCount,
        string baselineSource,
        bool currentIdentityReady,
        int currentIdentityToken,
        int candidateIdentityToken,
        string currentLevelKey,
        string lastResetLevelKey,
        string lastCommittedLevelKey,
        string lastResetReason)
    {
        Write(LogEventLevel.Information,
            "[MobSync] rebuild decision {Decision} reason={Reason} level={LevelId} levelRef={LevelRef} role={Role} trackedBefore={TrackedBefore} trackedAfter={TrackedAfter} entityCount={EntityCount} candidateTracked={CandidateTracked} baselineTracked={BaselineTracked} baselineSource={BaselineSource} currentIdentityReady={CurrentIdentityReady} currentIdentityToken={CurrentIdentityToken} candidateIdentityToken={CandidateIdentityToken} currentLevelRef={CurrentLevelRef} lastResetLevelRef={LastResetLevelRef} lastCommittedLevelRef={LastCommittedLevelRef} lastResetReason={LastResetReason}",
            decision ?? string.Empty,
            reason ?? string.Empty,
            levelId ?? string.Empty,
            levelKey ?? string.Empty,
            role ?? string.Empty,
            trackedBefore,
            trackedAfter,
            entityCount,
            candidateTracked,
            baselineTrackedCount,
            baselineSource ?? string.Empty,
            currentIdentityReady,
            currentIdentityToken,
            candidateIdentityToken,
            currentLevelKey ?? string.Empty,
            lastResetLevelKey ?? string.Empty,
            lastCommittedLevelKey ?? string.Empty,
            lastResetReason ?? string.Empty);
    }

    public static void LogRebuildCommit(
        string role,
        string levelId,
        string levelKey,
        int trackedAfter,
        int registryCount,
        int generation,
        int identityToken)
    {
        Write(LogEventLevel.Information,
            "[MobSync] rebuild commit trackedAfter={TrackedAfter} level={LevelId} levelRef={LevelRef} role={Role} registryCount={RegistryCount} generation={Generation} identityToken={IdentityToken}",
            trackedAfter,
            levelId ?? string.Empty,
            levelKey ?? string.Empty,
            role ?? string.Empty,
            registryCount,
            generation,
            identityToken);
    }

    public static void LogTrackingReset(
        string reason,
        string role,
        string levelId,
        string levelKey,
        int trackedBefore,
        bool identityReady,
        int currentIdentityToken,
        string lastResetLevelKey,
        int lastResetTrackedCount,
        int lastResetIdentityToken,
        string lastCommittedLevelKey,
        int lastCommittedTrackedCount,
        int lastCommittedIdentityToken)
    {
        FlushLines(reset: true);
        Write(LogEventLevel.Information,
            "[MobSync] reset path reason={Reason} level={LevelId} levelRef={LevelRef} role={Role} trackedBefore={TrackedBefore} identityReady={IdentityReady} currentIdentityToken={CurrentIdentityToken} lastResetLevelRef={LastResetLevelRef} lastResetTracked={LastResetTracked} lastResetIdentityToken={LastResetIdentityToken} lastCommittedLevelRef={LastCommittedLevelRef} lastCommittedTracked={LastCommittedTracked} lastCommittedIdentityToken={LastCommittedIdentityToken}",
            reason ?? string.Empty,
            levelId ?? string.Empty,
            levelKey ?? string.Empty,
            role ?? string.Empty,
            trackedBefore,
            identityReady,
            currentIdentityToken,
            lastResetLevelKey ?? string.Empty,
            lastResetTrackedCount,
            lastResetIdentityToken,
            lastCommittedLevelKey ?? string.Empty,
            lastCommittedTrackedCount,
            lastCommittedIdentityToken);
    }

    public static void LogRebuildRejected(
        string reason,
        string role,
        string levelId,
        int trackedCurrent,
        int entityCount,
        int candidateTracked,
        int currentIdentityToken,
        int candidateIdentityToken)
    {
        if (string.Equals(reason, "same_identity_empty", StringComparison.Ordinal) ||
            string.Equals(reason, "replace_empty", StringComparison.Ordinal))
        {
            Write(LogEventLevel.Information,
                "[MobSync] REBUILD rejected reason={Reason} role={Role} level={LevelId} trackedCurrent={TrackedCurrent} entityCount={EntityCount} candidateTracked={CandidateTracked} currentIdentityToken={CurrentIdentityToken} candidateIdentityToken={CandidateIdentityToken}",
                reason ?? string.Empty,
                role ?? string.Empty,
                levelId ?? string.Empty,
                trackedCurrent,
                entityCount,
                candidateTracked,
                currentIdentityToken,
                candidateIdentityToken);
        }
        else
        {
            Write(LogEventLevel.Warning,
                "[MobSync] REBUILD rejected reason={Reason} role={Role} level={LevelId} trackedCurrent={TrackedCurrent} entityCount={EntityCount} candidateTracked={CandidateTracked} currentIdentityToken={CurrentIdentityToken} candidateIdentityToken={CandidateIdentityToken}",
                reason ?? string.Empty,
                role ?? string.Empty,
                levelId ?? string.Empty,
                trackedCurrent,
                entityCount,
                candidateTracked,
                currentIdentityToken,
                candidateIdentityToken);
        }
    }

    public static void LogDeferredMobRegistration(string role, string levelId, string mobType)
    {
        if (!Admit("REGISTER_DEFERRED"))
            return;

        Write(LogEventLevel.Debug,
            "[MobSync] REGISTER deferred role={Role} level={LevelId} type={MobType}",
            role ?? string.Empty,
            levelId ?? string.Empty,
            mobType ?? string.Empty);
    }

    public static void LogStaleTrackedMapping(int syncId, int localIndex, string reason)
    {
        if (!Admit("STALE_MAPPING", 1, level: LogEventLevel.Warning))
            return;

        Write(LogEventLevel.Warning,
            "[MobSync] stale tracked sync mapping syncId={SyncId} localIndex={LocalIndex} reason={Reason}",
            syncId,
            localIndex,
            reason ?? string.Empty);
    }

    private static long s_lastNetworkDrainBurstLogTick;

    /// <summary>
    /// Logs when the reliable protocol queue backed up enough to trigger burst draining — the
    /// condition that, before the adaptive pump, stalled the receive loop and froze client
    /// enemies over a real network. Rate-limited to once per second so a sustained busy room
    /// does not spam the log.
    /// </summary>
    public static void LogNetworkDrainBurst(int backlog, int budget)
    {
        var now = Environment.TickCount64;
        var last = System.Threading.Interlocked.Read(ref s_lastNetworkDrainBurstLogTick);
        if (last != 0 && now - last < 1000)
            return;
        System.Threading.Interlocked.Exchange(ref s_lastNetworkDrainBurstLogTick, now);

        Write(LogEventLevel.Information,
            "[MobSync] network drain burst backlog={Backlog} budget={Budget}",
            backlog,
            budget);
    }

    /// <summary>
    /// Logs which gate rejected a player as an aggro candidate. This is the signal that separates
    /// "the mob never saw the second player" from "the mob saw them and chose someone else".
    /// Rate-limited to once every two seconds across all mobs.
    /// </summary>
    public static void LogTargetAcquire(string mobType, bool remoteShell, string reason)
    {
        if (!Admit("TARGET_ACQUIRE", 1, 2000))
            return;

        Write(LogEventLevel.Debug,
            "[MobTarget] acquire rejected mob={MobType} target={Target} reason={Reason}",
            mobType ?? string.Empty,
            remoteShell ? "client" : "host",
            reason ?? string.Empty);
    }

    private static long s_damageDroppedCount;
    private static long s_damageDroppedSince;

    /// <summary>
    /// Counts hits discarded because the sync id could not be resolved. Reports a running total and
    /// the count since the last report, so the drop RATE is visible rather than one line per packet.
    /// </summary>
    public static void LogDamageDropped(bool isHost, int syncId, int userId, double damageHint)
    {
        System.Threading.Interlocked.Increment(ref s_damageDroppedCount);
        System.Threading.Interlocked.Increment(ref s_damageDroppedSince);

        if (!Enabled || !Admit("DAMAGE_DROPPED", 1, 2000, level: LogEventLevel.Warning))
            return;

        var since = System.Threading.Interlocked.Exchange(ref s_damageDroppedSince, 0L);

        Write(LogEventLevel.Warning,
            "[MobDamage] DROPPED role={Role} syncId={SyncId} fromUser={UserId} damage={Damage} sinceLast={Since} total={Total}",
            isHost ? "host" : "client",
            syncId,
            userId,
            damageHint,
            since,
            System.Threading.Interlocked.Read(ref s_damageDroppedCount));
    }

    private static long s_mobSpawnCount;

    /// <summary>
    /// Reports mobs registered after level bootstrap (malaise waves, summons, elite replacements).
    /// The host allocates a sync id here; the client can only BIND an id to a mob that already
    /// exists locally, so a host-only spawn shows a rising host count with no client counterpart.
    /// </summary>
    public static void LogMobSpawnRegistered(string role, int syncId, string type)
    {
        System.Threading.Interlocked.Increment(ref s_mobSpawnCount);

        if (!Admit("RUNTIME_SPAWN", 1, 2000))
            return;

        Write(LogEventLevel.Debug,
            "[MobSpawn] runtime registration role={Role} syncId={SyncId} type={Type} totalRuntimeSpawns={Total}",
            role ?? string.Empty,
            syncId,
            type ?? string.Empty,
            System.Threading.Interlocked.Read(ref s_mobSpawnCount));
    }

    private static long s_clientSpawnOk;
    private static long s_clientSpawnFail;

    /// <summary>Reports client replica creation for host-only runtime spawns (malaise, summons).</summary>
    public static void LogClientSpawn(string runtimeClass, bool created, string reason)
    {
        if (created)
            System.Threading.Interlocked.Increment(ref s_clientSpawnOk);
        else
            System.Threading.Interlocked.Increment(ref s_clientSpawnFail);

        if (!Admit("CLIENT_SPAWN", 1, 2000))
            return;

        Write(LogEventLevel.Debug,
            "[MobSpawn] clientBind type={Type} resolved={Created} reason={Reason} ok={Ok} failed={Failed}",
            runtimeClass ?? string.Empty,
            created,
            reason ?? string.Empty,
            System.Threading.Interlocked.Read(ref s_clientSpawnOk),
            System.Threading.Interlocked.Read(ref s_clientSpawnFail));
    }

    /// <summary>
    /// Reports damage the host actually applied from a remote hit. hint=0 means the host used the
    /// client's absolute HP result; hint&gt;0 means the host replayed that exact damage natively.
    /// A stream of hint=1 lines is the signature of an unresolvable client damage estimate.
    /// </summary>
    public static void LogDamageApplied(bool isHost, int syncId, int hpBefore, int hpAfter, double hint, bool replayed)
    {
        if (!Admit("DAMAGE_APPLIED", 1))
            return;

        Write(LogEventLevel.Debug,
            "[MobDamage] role={Role} syncId={SyncId} hpBefore={Before} hpAfter={After} hint={Hint} replayedNative={Replayed}",
            isHost ? "host" : "client",
            syncId,
            hpBefore,
            hpAfter,
            hint,
            replayed);
    }

    public static void LogIncomingMappingMismatch(
        string context,
        int syncId,
        string expectedType,
        string actualType,
        string reason)
    {
        if (!Admit("MAPPING_MISMATCH", 1, level: LogEventLevel.Warning))
            return;

        Write(LogEventLevel.Warning,
            "[MobSync] mapping mismatch context={Context} syncId={SyncId} expectedType={ExpectedType} actualType={ActualType} reason={Reason}",
            context ?? string.Empty,
            syncId,
            expectedType ?? string.Empty,
            actualType ?? string.Empty,
            reason ?? string.Empty);
    }

    public static void LogAmbiguousMatchRejected(
        string context,
        int syncId,
        string mobType,
        double x,
        double y,
        int candidateCount)
    {
        if (!Admit("AMBIGUOUS", 4, level: LogEventLevel.Warning))
            return;

        Write(LogEventLevel.Warning,
            "[MobSync] ambiguous fallback rejected context={Context} syncId={SyncId} type={MobType} x={X} y={Y} candidateCount={CandidateCount}",
            context ?? string.Empty,
            syncId,
            mobType ?? string.Empty,
            x,
            y,
            candidateCount);
    }

    public static void LogFallbackMatchResolved(
        string context,
        int syncId,
        string mobType,
        double x,
        double y,
        int candidateCount,
        bool rebound)
    {
        if (!Admit("FALLBACK_RESOLVED"))
            return;

        Write(LogEventLevel.Debug,
            "[MobSync] fallback resolved context={Context} syncId={SyncId} type={MobType} x={X} y={Y} candidateCount={CandidateCount} rebound={Rebound}",
            context ?? string.Empty,
            syncId,
            mobType ?? string.Empty,
            x,
            y,
            candidateCount,
            rebound);
    }

    public static void LogClientTombstoneCreated(int syncId, string mobType, string reason)
    {
        if (!Admit("TOMBSTONE_CREATED"))
            return;

        Write(LogEventLevel.Debug,
            "[MobSync] ◆ TOMBSTONE created syncId={SyncId} type={MobType} reason={Reason}",
            syncId,
            mobType ?? string.Empty,
            reason ?? string.Empty);
    }

    public static void LogClientTombstoneRecovery(int syncId, string mobType, bool recovered, string reason)
    {
        if (!Admit("TOMBSTONE_RECOVERY"))
            return;

        Write(LogEventLevel.Debug,
            "[MobSync] ◆ TOMBSTONE recovery syncId={SyncId} type={MobType} recovered={Recovered} reason={Reason}",
            syncId,
            mobType ?? string.Empty,
            recovered,
            reason ?? string.Empty);
    }

    public static void LogClientTombstoneCleared(int syncId, string reason)
    {
        if (!Admit("TOMBSTONE_CLEARED"))
            return;

        Write(LogEventLevel.Debug,
            "[MobSync] ◆ TOMBSTONE cleared syncId={SyncId} reason={Reason}",
            syncId,
            reason ?? string.Empty);
    }

    public static void LogPacketGenerationRejected(string context, int packetGeneration, int currentGeneration, int count)
    {
        Write(LogEventLevel.Warning,
            "[MobSync] packet generation rejected context={Context} packetGeneration={PacketGeneration} currentGeneration={CurrentGeneration} count={Count}",
            context ?? string.Empty,
            packetGeneration,
            currentGeneration,
            count);
    }

    public static void LogInvariantViolation(string reason, string detail)
    {
        // Both validation passes can report a violation for every tracked mob.
        if (!Admit("INVARIANT", level: LogEventLevel.Warning))
            return;

        Write(LogEventLevel.Warning,
            "[MobSync] invariant violation reason={Reason} detail={Detail}",
            reason ?? string.Empty,
            detail ?? string.Empty);
    }

    public static void LogIncomingHitApply(
        int syncId,
        int hp,
        int userId,
        bool replaySpecial,
        bool forceDie)
    {
        if (syncId == MobsSynchronization.ClientFocusDesyncSyncId)
        {
            LogFocus("APPLY_HIT", syncId, $"hp={hp} user={userId}", 0);
            return;
        }

        if (!Admit("APPLY_HIT"))
            return;

        Write(LogEventLevel.Debug,
            "[MobSync] ◎ APPLY hit syncId={SyncId} hp={Hp} userId={UserId} replaySpecial={ReplaySpecial} forceDie={ForceDie}",
            syncId,
            hp,
            userId,
            replaySpecial,
            forceDie);
    }

    public static void LogClientAttackRoute(string route, int syncId, string skillId)
    {
        if (!Admit("ATTACK_ROUTE"))
            return;

        Write(LogEventLevel.Debug,
            "[MobSync] ◎ CLIENT attack route={Route} syncId={SyncId} skillId={SkillId}",
            route,
            syncId,
            skillId ?? string.Empty);
    }

    private static void MinMaxSyncId<T>(IReadOnlyList<T> items, Func<T, int> getIndex, out int minId, out int maxId)
    {
        minId = int.MaxValue;
        maxId = int.MinValue;
        for (var i = 0; i < items.Count; i++)
        {
            var id = getIndex(items[i]);
            if (id < minId)
                minId = id;
            if (id > maxId)
                maxId = id;
        }

        if (minId == int.MaxValue)
        {
            minId = -1;
            maxId = -1;
        }
    }

    private static string SummarizeEvents(IReadOnlyList<string>? events)
    {
        if (events == null || events.Count == 0)
            return string.Empty;

        var parts = new List<string>(events.Count);
        for (var i = 0; i < events.Count; i++)
        {
            parts.Add(SummarizeOneEvent(events[i]));
        }

        return string.Join("; ", parts);
    }

    private static string SummarizeOneEvent(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "?";

        var pipe = raw.IndexOf('|', StringComparison.Ordinal);
        var head = pipe >= 0 ? raw[..pipe] : raw;
        if (string.Equals(head, "hit", StringComparison.Ordinal))
        {
            var lifePart = pipe >= 0 && pipe + 1 < raw.Length ? raw[(pipe + 1)..] : string.Empty;
            return $"hit life={lifePart}";
        }

        if (!string.Equals(head, "attack", StringComparison.Ordinal))
            return raw.Length <= 120 ? raw : raw[..117] + "...";

        var rest = pipe >= 0 && pipe + 1 < raw.Length ? raw[(pipe + 1)..] : string.Empty;
        var seg = rest.Split('|', 8);
        var skillEnc = seg.Length > 0 ? seg[0] : string.Empty;
        var skill = skillEnc;
        try
        {
            skill = Uri.UnescapeDataString(skillEnc);
        }
        catch
        {
        }

        return $"attack skill={skill}";
    }

    public static void LogRemoveAttempt(
        int syncId,
        string reason,
        bool destroyed,
        int authoritativeClientMobDieDepth,
        string role)
    {
        if (!Admit("REMOVE_ATTEMPT"))
            return;

        Write(LogEventLevel.Debug,
            "[MobSync] REMOVE_ATTEMPT syncId={SyncId} reason={Reason} destroyed={Destroyed} depth={Depth} role={Role}",
            syncId,
            reason ?? string.Empty,
            destroyed,
            authoritativeClientMobDieDepth,
            role ?? string.Empty);
    }

    public static void LogResolveFail(
        int syncId,
        bool hasIdToMob,
        bool hasMobToId,
        bool destroyed,
        int generation,
        string reason,
        bool eligible = true)
    {
        if (!Admit("RESOLVE_FAIL", eligible: eligible))
            return;

        Write(LogEventLevel.Debug,
            "[MobSync] RESOLVE_FAIL syncId={SyncId} hasIdToMob={HasIdToMob} hasMobToId={HasMobToId} destroyed={Destroyed} generation={Generation} reason={Reason}",
            syncId,
            hasIdToMob,
            hasMobToId,
            destroyed,
            generation,
            reason ?? string.Empty);
    }

    /// <summary>Phase 20.1 temporary: hit miss immediately before tombstone recovery.</summary>
    public static void LogHitResolveFail(int syncId, string reason)
    {
        if (!Admit("HIT_RESOLVE_FAIL"))
            return;

        Write(LogEventLevel.Debug,
            "[MobSync] HIT_RESOLVE_FAIL syncId={SyncId} reason={Reason}",
            syncId,
            reason ?? string.Empty);
    }

    /// <summary>Phase 20.1 temporary: always-on lifecycle breadcrumb for the focus sync id.</summary>
    public static void LogFocusSyncLifecycle(string evt, int syncId, string detail) =>
        LogFocus(evt, syncId, detail ?? string.Empty, 0);

    internal static void LogFocusStateApply(int syncId, int life) =>
        LogFocus("STATE_APPLY", syncId, null, life);

    private static void LogFocus(string evt, int syncId, string? detail, int life)
    {
        if (syncId != MobsSynchronization.ClientFocusDesyncSyncId)
            return;

        // Focus tracing is useful for transitions, but state packets can arrive every frame.
        // Keep one breadcrumb per event kind per second so diagnostics cannot dominate runtime IO.
        var eventKey = evt ?? string.Empty;
        var now = Stopwatch.GetTimestamp();
        var previous = s_focusLogLastTicks.GetOrAdd(eventKey, 0L);
        if (previous != 0 && now - previous < FocusLogIntervalTicks)
            return;
        s_focusLogLastTicks[eventKey] = now;

        Write(LogEventLevel.Information,
            "[MobSync] FOCUS syncId={SyncId} event={Event} detail={Detail}",
            syncId,
            evt ?? string.Empty,
            detail ?? $"life={life}");
    }

    /// <summary>Phase 20.1 temporary: once-per-interval ClientConsume tombstone/miss counters.</summary>
    public static void LogClientDiagPerf(
        int tombstoneLookups,
        int tombstoneHits,
        int resolveFails,
        int hitResolveFails,
        int missingSyncPackets)
    {
        Write(LogEventLevel.Information,
            "[MobSync] DIAG_PERF tombstoneLookups={TombstoneLookups} tombstoneHits={TombstoneHits} resolveFails={ResolveFails} hitResolveFails={HitResolveFails} missingSyncPackets={MissingSyncPackets}",
            tombstoneLookups,
            tombstoneHits,
            resolveFails,
            hitResolveFails,
            missingSyncPackets);
    }

    // Capture only scalar values and immutable strings. No proxy or mutable batch
    // survives its call site. The queue retains its storage across frames.
    private static readonly Queue<(LogEventLevel Level, string Template, object[] Args, bool Locked)> Pending = new(16);
    private static volatile bool s_pending;
    private static bool s_writing;
    private static bool s_pumpQueued;

    // IsEnabled is a level check only. Write is confined to the unlocked drain.
    internal static bool EntityDebug => Enabled && Log.IsEnabled(LogEventLevel.Debug);

    private static void Write(LogEventLevel level, string template, params object[] args)
    {
        bool held = MobsSynchronization.TraceMonitor.Held;
        lock (Pending)
            Enqueue(level, template, args, held);
        if (!held)
            Drain();
    }

    // Caller owns Pending. Some locked paths (net loss, final reset) have no
    // active mob frame tail. One ordinary main-thread callback covers the burst.
    private static void Enqueue(LogEventLevel level, string template, object[] args, bool held)
    {
        Pending.Enqueue((level, template, args, held));
        s_pending = true;
        if (held && !s_pumpQueued)
        {
            s_pumpQueued = true;
            MainThreadPump.EnqueueMainThread(Pump);
        }
    }

    private static void Pump()
    {
        lock (Pending)
            s_pumpQueued = false;
        Drain();
    }

    internal static void Drain()
    {
        if (!s_pending || MobsSynchronization.TraceMonitor.Held)
            return;

        while (true)
        {
            (LogEventLevel Level, string Template, object[] Args, bool Locked) row;
            lock (Pending)
            {
                // A sink may itself log. Append behind all earlier rows and let
                // the outer writer finish. Never wait here for a producer's Sync.
                if (s_writing || !Pending.TryPeek(out row) ||
                    (row.Locked && !MobsSynchronization.TraceMonitor.Released))
                    return;
                Pending.Dequeue();
                s_pending = Pending.Count != 0;
                s_writing = true;
            }

            try { Log.Write(row.Level, row.Template, row.Args); }
            finally { lock (Pending) s_writing = false; }
        }
    }

    // Fixed call-site names only, never a sync id, type, or dynamic reason.
    private sealed class Window
    {
        internal long Until;
        internal int Written;
        internal long Suppressed;
        internal LogEventLevel Level;
    }

    private static readonly Dictionary<string, Window> Windows = new(StringComparer.Ordinal);
    private static long s_nextSummary = long.MaxValue;

    private static bool Admit(string kind, int limit = 4, int milliseconds = 1000,
        LogEventLevel level = LogEventLevel.Debug, bool eligible = true)
    {
        if (level == LogEventLevel.Debug && !EntityDebug)
            return false;

        lock (Pending)
        {
            long now = Environment.TickCount64;
            if (!Windows.TryGetValue(kind, out var window))
                Windows.Add(kind, window = new Window { Level = level });
            if (now >= window.Until)
            {
                Close(kind, window);
                window.Until = now + milliseconds;
            }
            if (!eligible || window.Written >= limit)
            {
                window.Suppressed++;
                Volatile.Write(ref s_nextSummary, Math.Min(s_nextSummary, window.Until));
                return false;
            }
            window.Written++;
            return true;
        }
    }

    private static void Close(string kind, Window window)
    {
        if (window.Suppressed != 0)
            Enqueue(window.Level, "[MobSync] SUPPRESSED kind={Kind:l} count={Count}",
                new object[] { kind, window.Suppressed }, MobsSynchronization.TraceMonitor.Held);
        window.Suppressed = 0;
        window.Written = 0;
        window.Until = 0;
    }

    // Report even a burst with no subsequent event of its kind. Closing a
    // level also closes partial windows, including after a trace toggle.
    private static void FlushLines(bool reset = false)
    {
        if (reset || Environment.TickCount64 >= Volatile.Read(ref s_nextSummary))
        {
            lock (Pending)
            {
                long now = Environment.TickCount64;
                long next = long.MaxValue;
                foreach (var (kind, window) in Windows)
                {
                    if (reset || now >= window.Until)
                        Close(kind, window);
                    else if (window.Suppressed != 0)
                        next = Math.Min(next, window.Until);
                }
                Volatile.Write(ref s_nextSummary, next);
            }
        }
        Drain();
    }
}
