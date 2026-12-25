using DeadCellsMultiplayerMod.Interaction;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using TwinCells.Modes.SharedLoot;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using DeadCellsMultiplayerMod.Network;
using DeadCellsMultiplayerMod.PortableCore;
using TwinCells.Difficulty;
using TwinCells.Restart;

public sealed partial class NetNode
{
    public void TickSend(double cx, double cy, int dir, string? levelId = null)
    {
        long generation = PairedPositionGeneration;
        if (ID <= 0 || generation < 0 || RestartPending || !PairWorldOpen || !HasAnyConnection()) return;
        long now = MotionNow();
        if (Interlocked.Exchange(ref _forcePosition, 0) != 0) _positionProducer.Force();
        var pose = new TwinCells.Presence.PositionPose(cx, cy, dir, levelId);
        // Level generation can announce the destination while the hero still samples the old map.
        long segment = _sentPositionLevel == null || levelId == _sentPositionLevel ? _positionSegment : _previousLevelSegment;
        bool positionSent = false;
        if (_positionProducer.Offer(pose, now, LimitPositionOffers,
            Interlocked.Read(ref _failedPositionWrite) == _lastPositionAttempt && _lastPositionAttempt != 0))
        {
            long seq = Interlocked.Increment(ref _nextPositionSequence);
            _lastPositionAttempt = seq;
            var line = BuildPosLine(ID, cx, cy, dir, levelId, seq, segment, 0, generation,
                TwinCells.Presence.PositionHistory.Stamp(_positionProducer.TimeSinceStart(now)));
            positionSent = TryWritePosition(line, seq);
            _positionProducer.Finish(positionSent, now);
        }
        if (LimitPositionOffers && _horizontalEdges.Observe(now, pose, segment, generation, out var onset, out var speed, positionSent))
        {
            // Fix-2 peers use seven-field starts, speed changes and stops. A newer peer
            // uses the measured X below even if the corresponding POS is lost.
            if (_horizontalEdges.LegacyOnset >= 0)
                SendRaw(BuildMotionEdge(ID, segment, 0, generation,
                    TwinCells.Presence.PositionHistory.Stamp(_positionProducer.TimeSinceStart(_horizontalEdges.LegacyOnset)), speed, null));
            SendRaw(BuildMotionEdge(ID, segment, 0, generation,
                TwinCells.Presence.PositionHistory.Stamp(_positionProducer.TimeSinceStart(onset)), speed, speed == 0 ? null : cx));
        }
    }


    internal void SendRunLaunchCommit(RunLaunchDescriptor descriptor, bool flush = false)
    {
        if (descriptor == null)
            return;

        var payload = RunLaunchWireCodec.EncodeCommitPayload(descriptor);
        var line = $"{RunLaunchWireCodec.CommitTag}|{payload}";
        if (_role == NetRole.Host)
        {
            // A renewal inside User.newGame replaces a reservation for the same live prison run.
            var playing = descriptor.BossRush ? RunLaunchCoordinator.GetPlayingRunSequence() : 0;
            Task sent;
            lock (_hostCacheSync)
            {
                if (!PairWorldOpen) return;
                var sequenceChanged = !_cachedHostRunLaunchSequence.HasValue ||
                                      _cachedHostRunLaunchSequence.Value != descriptor.Sequence;
                if (sequenceChanged && (playing == 0 || playing != _displacedHostRun.Sequence))
                    _displacedHostRun = (_cachedHostRunLaunchSequence ?? 0, _cachedHostRunCommitPayload, _cachedHostRunExecutePayload,
                        _cachedHostRunReadyPayload, _cachedHostSeed, _cachedHostRunSeedSequence, _cachedHostLaunchKind);
                _cachedHostRunCommitPayload = payload;
                FenceStoryLaunch(descriptor);
                if (sequenceChanged)
                {
                    _lateLevelPairs = null;
                    if (!TwinCells.Pairs.PairMode.Enabled && descriptor.LaunchKind == RunLaunchDescriptor.NewGameKind)
                        ClearHostRoomAuthorityLocked();
                    _cachedHostRunExecutePayload = null;
                    _cachedHostRunReadyPayload = null;
                }
                _cachedHostRunLaunchSequence = descriptor.Sequence;
                sent = PublishHostWorldLocked(line + "\n");
            }
            if (flush && !_useSteamTransport) WaitControlWrite(sent, line, 500);
            return;
        }

        if (!HasAnyConnection())
        {
            _log.Information(
                "[NetNode][RunLaunch] Cached RUNCOMMIT seq={Sequence}: no connected client",
                descriptor.Sequence);
            return;
        }

        if (flush)
            SendControlAndFlush(line, 500);
        else
            SendRaw(line);
    }

    internal void SendRunLaunchAck(RunLaunchAck ack, PairLink? resync)
    {
        if (ack == null || !HasAnyConnection())
            return;

        var line = RunLaunchWireCodec.BuildAckLine(ack);
        // Only this negative receipt must survive PairAtTitle closing its own world.
        if (resync != null && !ack.Accepted && !_useSteamTransport)
            resync.ResyncAck = line;
        SendRaw(line);
    }

    internal void SendRunLaunchQueued(RunLaunchQueued queued, bool flush = false)
    {
        // Client -> host confirmation. Not host-cached: the host is the only recipient and it is
        // already connected when the client queues its launch.
        if (queued == null || !HasAnyConnection())
            return;

        var line = RunLaunchWireCodec.BuildQueuedLine(queued);
        if (flush)
            SendControlAndFlush(line, 500);
        else
            SendRaw(line);
    }

    internal void SendRunLaunchExecute(RunLaunchExecute execute, bool flush = false)
    {
        if (execute == null)
            return;

        var payload = RunLaunchWireCodec.EncodeExecutePayload(execute);
        var line = $"{RunLaunchWireCodec.ExecuteTag}|{payload}";
        if (_role == NetRole.Host)
        {
            Task sent;
            lock (_hostCacheSync)
            {
                if (!PairWorldOpen) return;
                _cachedHostRunExecutePayload = payload;
                _cachedHostRunLaunchSequence = execute.Sequence;
                sent = PublishHostWorldLocked(line + "\n");
            }
            if (flush && !_useSteamTransport) WaitControlWrite(sent, line, 500);
            return;
        }

        if (!HasAnyConnection())
            return;

        if (flush)
            SendControlAndFlush(line, 500);
        else
            SendRaw(line);
    }

    internal void SendRunLevelReady(RunLevelReady ready)
    {
        if (ready == null)
            return;

        var payload = RunLaunchWireCodec.EncodeReadyPayload(ready);
        if (_role == NetRole.Host)
        {
            lock (_hostCacheSync)
            {
                if (!PairWorldOpen) return;
                _cachedHostRunReadyPayload = payload;
                _cachedHostRunLaunchSequence = ready.Sequence;
                _ = PublishHostWorldLocked($"{RunLaunchWireCodec.ReadyTag}|{payload}\n");
                return;
            }
        }

        if (HasAnyConnection())
        {
            if (_role == NetRole.Client)
                StartClientWorldReady(ready.Sequence, $"{RunLaunchWireCodec.ReadyTag}|{payload}\n");
            else
                SendRaw($"{RunLaunchWireCodec.ReadyTag}|{payload}");
        }
    }

    internal void SendRunLaunchCancel(RunLaunchCancel cancel, bool flush = false)
    {
        if (cancel == null)
            return;

        var line = RunLaunchWireCodec.BuildCancelLine(cancel);
        if (_role == NetRole.Host)
        {
            Task sent;
            lock (_hostCacheSync)
            {
                if (!PairWorldOpen) return;
                ClearCachedHostRunLaunch(cancel.Sequence);
                sent = PublishHostWorldLocked(line + "\n");
            }
            if (flush && !_useSteamTransport) WaitControlWrite(sent, line, 500);
            return;
        }
        if (!HasAnyConnection())
            return;

        if (flush)
            SendControlAndFlush(line, 500);
        else
            SendRaw(line);
    }

    // The coordinator resumed the run a cancelled door commit displaced. Its replay entries come back when nothing
    // newer was cached since, so joiners and restart boundaries keep that run. Nothing is sent: the connected
    // peers already hold them.
    internal void RestoreDisplacedHostRunLaunch(int sequence)
    {
        if (_role != NetRole.Host || sequence <= 0)
            return;

        lock (_hostCacheSync)
        {
            var run = _displacedHostRun;
            if (run.Sequence != sequence || _cachedHostRunLaunchSequence.HasValue)
                return;

            _displacedHostRun = default;
            _cachedHostRunLaunchSequence = run.Sequence;
            _cachedHostRunCommitPayload = run.Commit;
            _cachedHostRunExecutePayload = run.Execute;
            _cachedHostRunReadyPayload = run.Ready;
            if (!_cachedHostRunSeedSequence.HasValue)
            {
                _cachedHostSeed = run.Seed;
                _cachedHostRunSeedSequence = run.SeedSequence;
                _cachedHostLaunchKind = run.LaunchKind;
            }
        }
    }

    internal void ClearCachedHostRunLaunch(int sequence)
    {
        if (_role != NetRole.Host)
            return;

        lock (_hostCacheSync)
        {
            if (_cachedHostRunLaunchSequence.HasValue &&
                _cachedHostRunLaunchSequence.Value != sequence)
            {
                return;
            }

            _lateLevelPairs = null;
            _cachedHostRunCommitPayload = null;
            _cachedHostRunExecutePayload = null;
            _cachedHostRunReadyPayload = null;
            _cachedHostRunLaunchSequence = null;
            if (_cachedHostRunSeedSequence == sequence)
            {
                _cachedHostSeed = null;
                _cachedHostRunSeedSequence = null;
                _cachedHostLaunchKind = null;
            }
        }
    }

    public void LevelSend(int senderId, string lvl) => SendLevelId(senderId, lvl);

    public void SendSeed(int sequence, int seed, string launchKind)
    {
        var safeLaunchKind = (launchKind ?? string.Empty)
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
        var line = $"SEED|{sequence}|{seed}|{safeLaunchKind}\n";
        if (_role == NetRole.Host)
        {
            lock (_hostCacheSync)
            {
                if (!PairWorldOpen) return;
                // The door and User.newGame can publish the same reservation. A join
                // snapshot and a recovery beat each read the cache independently.
                if (_cachedHostRunSeedSequence == sequence && _cachedHostSeed == seed &&
                    _cachedHostLaunchKind == safeLaunchKind && GameDataSync.IsBossRushLaunchKind(safeLaunchKind))
                    return;
                _cachedHostSeed = seed;
                _cachedHostRunSeedSequence = sequence;
                _cachedHostLaunchKind = safeLaunchKind;
                _ = PublishHostWorldLocked(line);
            }
        }

        if (!HasAnyConnection())
        {
            _log.Information("[NetNode] Cached run seed seq={Sequence} seed={Seed}: no connected client", sequence, seed);
            return;
        }
        if (_role != NetRole.Host) _ = SendLineSafe(line);
        _log.Information("[NetNode] Sent run seed seq={Sequence} seed={Seed} launch={LaunchKind}", sequence, seed, safeLaunchKind);
    }

    public void SendRunRestart(int seed)
    {
        if (_role == NetRole.Host && !RestartPending)
            LobbySession.QueueHostRestart(this, seed);
    }

    public void SendSerializerSync(int seq, int uid)
    {
        if (_role != NetRole.Host)
            return;
        lock (_hostCacheSync)
        {
            if (!PairWorldOpen) return;
            _cachedHostSerializerSeq = seq;
            _cachedHostSerializerUid = uid;
            _ = PublishHostWorldLocked(string.Create(CultureInfo.InvariantCulture, $"HXSYNC|{seq}|{uid}\n"));
        }
    }

    public void SendUsername(string username)
    {
        if (!HasAnyConnection())
        {
            _log.Information("[NetNode] Skip sending username: no connected client");
            return;
        }

        var safe = (username ?? "guest").Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (safe.Length == 0) safe = "guest";

        var idPart = ID > 0 ? $"{ID}|" : string.Empty;
        SendRaw("USER|" + idPart + safe);
        _log.Information("[NetNode] Sent username {Username}", safe);
    }

    public void SendReady(bool ready)
    {
        if (ID <= 0)
            return;

        if (!HasAnyConnection())
            return;

        string line = BuildReadyLine(ID, ready);
        if (_role == NetRole.Client)
        {
            if (!ready)
            {
                if (_pairLink is { } link && LobbySession.SharedLootOptionsEnabled &&
                    _remoteDifficulty.AcknowledgedOptions is { HasSharedLoot: true } withdrawn)
                    link.WithdrawnQaReadyRevision = withdrawn.Revision;
                _remoteDifficulty.RevokeRemoteAck();
            }
            else if (_remoteDifficulty.AcknowledgedOptions is { } options &&
                (!options.HasSharedLoot || LobbySession.SharedLootOptionsEnabled))
                line = CoopDifficultyRules.EncodeAck(options.Revision) + "\n" + line;
            else
                return;
        }
        _ = SendLineSafe(line);
    }

    public void SendCoopState(string? coopId, bool hasContinueSave)
    {
        var safeCoopId = SanitizeProtocolToken(coopId, 128);
        var line = ID > 0
            ? BuildCoopStateLine(ID, safeCoopId, hasContinueSave)
            : $"COOPID|{safeCoopId}|{(hasContinueSave ? 1 : 0)}\n";
        if (_role == NetRole.Host)
        {
            lock (_hostCacheSync)
            {
                if (!PairWorldOpen) return;
                _cachedHostCoopId = safeCoopId;
                _cachedHostHasContinueSave = hasContinueSave;
                _ = PublishHostWorldLocked(line);
            }
        }

        if (!HasAnyConnection())
            return;

        if (_role != NetRole.Host) _ = SendLineSafe(line);
        _log.Information(
            "[NetNode] Sent coop id state hasId={HasId} hasContinue={HasContinue}",
            !string.IsNullOrWhiteSpace(safeCoopId),
            hasContinueSave);
    }

    internal void SendLaunchMode(
        int action,
        bool custom,
        bool streamEnabled,
        bool newCoopWorldPrepared,
        string? coopId,
        bool hostHasContinueSave,
        DifficultyOptions? options,
        int revision)
    {
        if (_role != NetRole.Host)
            return;
        // A superseding Normal launch can also be selected while the host is alone.
        if (!custom)
        {
            lock (_hostCacheSync) _cachedHostCustomGameDataPayload = null;
        }
        if (!HasAnyConnection())
            return;

        var safeCoopId = SanitizeProtocolToken(coopId, 128);
        var line = string.Create(
            CultureInfo.InvariantCulture,
            $"LAUNCHMODE|{action}|{(custom ? 1 : 0)}|{(streamEnabled ? 1 : 0)}|{(newCoopWorldPrepared ? 1 : 0)}|{safeCoopId}|{(hostHasContinueSave ? 1 : 0)}");
        if (revision > 0)
            line += "|rev=" + revision.ToString(CultureInfo.InvariantCulture);
        line += "\n";
        if (options is { } offered)
            line += CoopDifficultyRules.EncodeOptions(offered) + "\n";
        _ = SendLineSafe(line);
    }

    // What this host has told the partner of this link. Null for one who has just joined, also if the same process has told another.
    internal int? HostBossRune { get { lock (_hostCacheSync) return _cachedHostBossRune; } }

    public void SendBossRune(int bossRune)
    {
        if (_role == NetRole.Host)
        {
            lock (_hostCacheSync)
            {
                if (!PairWorldOpen) return;
                _cachedHostBossRune = bossRune;
                _ = PublishHostWorldLocked($"BOSSRUNE|{bossRune.ToString(CultureInfo.InvariantCulture)}\n");
                return;
            }
        }

        if (!HasAnyConnection())
        {
            _log.Information("[NetNode] Skip sending boss rune: no connected client");
            return;
        }

        var payload = bossRune.ToString(CultureInfo.InvariantCulture);
        SendRaw("BOSSRUNE|" + payload);
        // _log.Information("[NetNode] Sent boss rune {BossRune}", bossRune);
    }

    public void SendLevelDesc(string json)
    {
        var safeJson = (json ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (_role == NetRole.Host)
        {
            lock (_hostCacheSync)
            {
                if (!PairWorldOpen) return;
                _cachedHostLevelDescPayload = string.IsNullOrWhiteSpace(safeJson) ? null : safeJson;
                if (_cachedHostLevelDescPayload != null) _ = PublishHostWorldLocked("LDESC|" + safeJson + "\n");
            }
        }

        if (string.IsNullOrWhiteSpace(safeJson))
            return;

        if (!HasAnyConnection())
        {
            _log.Information("[NetNode] Skip sending level desc: no connected client");
            return;
        }

        if (_role != NetRole.Host) SendRaw("LDESC|" + safeJson);
        _log.Information("[NetNode] Sent LevelDesc payload");
    }

    /// <summary>Drops the oldest entry once a per-level cache exceeds its bound.</summary>
    private void TrimHostLevelPayloadCacheLocked(Dictionary<string, string> cache, string written)
    {
        // Dictionary reuses removed slots. Revisiting a level keeps its original insertion stamp.
        var insertions = cache == _cachedHostLevelSeedsByLevelId
            ? _hostSeedInsertions ??= new(StringComparer.Ordinal)
            : _hostGraphInsertions ??= new(StringComparer.Ordinal);
        insertions.TryAdd(written, ++_nextHostLevelInsertion);
        // A new seed retires the old graph but keeps its insertion slot for the
        // replacement. Bound the slots too, even if generation never finishes.
        while (insertions.Count > MaxCachedHostLevelPayloads)
        {
            string? oldest = null;
            long first = long.MaxValue;
            foreach (var (key, stamp) in insertions)
            {
                if (stamp >= first || key == written) continue;
                first = stamp;
                oldest = key;
            }

            if (oldest == null)
                break;
            cache.Remove(oldest);
            if (cache == _cachedHostLevelGraphsByLevelId) _hostGraphVersions?.Remove(oldest);
            insertions.Remove(oldest);
        }
    }

    public void SendLevelSeed(string levelId, double seed)
    {
        var safeSeed = seed.ToString(CultureInfo.InvariantCulture);
        var safeId = (levelId ?? string.Empty).Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (string.IsNullOrWhiteSpace(safeId))
            return;

        // Same level ids are revisited on restart and nested/sublevel flows. A monotonic sequence
        // prevents a delayed previous LSEED from being consumed by the new generation.
        HostRestart? boundary = null;
        if (_role == NetRole.Host)
        {
            lock (_hostCacheSync)
            {
                if (!PairWorldOpen) return;
                var sequence = Interlocked.Increment(ref _nextHostLevelSeedSequence);
                var payload = $"{safeId}|{sequence.ToString(CultureInfo.InvariantCulture)}|{safeSeed}";
                var restart = _hostRestart;
                if (safeId == RestartWire.Level && restart != null && !restart.Live.Task.IsCompleted)
                {
                    if (restart.Seed != null || sequence <= restart.SeedFloor || !double.IsFinite(seed))
                        return;
                    restart.ReplaySeed = payload;
                    _cachedRestartSeedIsCurrent = true;
                    restart.SeedSequence = sequence;
                    HostRestartLevelSeed = seed;
                    restart.Seed = RestartWire.Seed(restart.Generation, sequence, seed);
                    boundary = restart;
                }
                else
                {
                    if (safeId == RestartWire.Level && restart != null)
                    {
                        // The seed hook opens the next native level generation. Established
                        // peers need its seed now. Snapshot readers still need the last pair.
                        restart.NextOrdinarySeed = payload;
                        _ = PublishHostWorldLocked("LSEED|" + payload + "\n", includeReplay: false);
                        return;
                    }
                    // A retry or a reconnect between hooks must never see the new
                    // seed alongside the previous visit's graph.
                    _cachedHostLevelGraphsByLevelId.Remove(safeId);
                    _cachedHostLevelSeedsByLevelId[safeId] = payload;
                    TrimHostLevelPayloadCacheLocked(_cachedHostLevelSeedsByLevelId, safeId);
                    PublishHostWorldLocked("LSEED|" + payload + "\n");
                    if (_hostGraphVersions != null && _hostGraphVersions.TryGetValue(safeId, out var version) &&
                        version.Early != null)
                    {
                        _hostGraphVersions[safeId] = (version.Sequence, null);
                        _cachedHostLevelGraphsByLevelId[safeId] = version.Early;
                        PublishHostWorldLocked("LGRAPH|" + version.Early + "\n");
                    }
                    PublishRequestedPairLocked(safeId, seedArrived: true);
                    return;
                }
            }
        }
        if (boundary != null)
        {
            SendToBoundary(boundary, boundary.Seed!);
            return;
        }

        if (!HasAnyConnection())
        {
            _log.Information("[NetNode] Cached level seed seq={Sequence} for {LevelId}: no connected client", 0L, safeId);
            return;
        }

        SendRaw($"LSEED|{safeId}|{safeSeed}");
        _log.Information("[NetNode] Sent level seed seq={Sequence} for {LevelId}", 0L, safeId);
    }

    internal GameDataSync.RemoteLevelSeedSync? GetLevelGraphSeed(string levelId)
    {
        string? payload;
        lock (_hostCacheSync)
        {
            var restart = levelId == RestartWire.Level ? _hostRestart : null;
            payload = restart?.NextOrdinarySeed ?? (restart != null && !restart.Live.Task.IsCompleted
                ? restart.ReplaySeed : _cachedHostLevelSeedsByLevelId.GetValueOrDefault(levelId));
        }
        if (payload == null)
            return null;
        var parts = payload.Split('|');
        if (parts.Length != 3 ||
            !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sequence) ||
            !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var seed))
            return null;
        return new GameDataSync.RemoteLevelSeedSync { Seq = sequence, Seed = seed };
    }

    // TickMenu owns this wait. A replaced connection never inherits the previous launch.
    internal GameDataSync.LevelPairWait? InitialLevelWait;

    internal (int Run, long Admission, long Restart) LevelPairScope =>
        (Volatile.Read(ref _framedRunSequence), Volatile.Read(ref _pairAdmissionGeneration), PairedPositionGeneration);

    public void RequestLevelSeed(string levelId)
    {
        if (_role != NetRole.Client || !HasAnyConnection() || string.IsNullOrWhiteSpace(levelId))
            return;

        var safeId = levelId.Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (string.IsNullOrWhiteSpace(safeId))
            return;

        SendRaw("LSEEDREQ|" + safeId);
    }

    public void RequestLevelGraph(string levelId)
    {
        if (_role != NetRole.Client || !HasAnyConnection() || string.IsNullOrWhiteSpace(levelId))
            return;

        var safeId = levelId.Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (string.IsNullOrWhiteSpace(safeId))
            return;

        SendRaw("LGRAPHREQ|" + safeId);
    }

    private void ResendOrdinaryLevel(string levelId, int? senderId, bool seed)
    {
        if (_role != NetRole.Host || !senderId.HasValue || !IsCurrentNetworkSession())
            return;
        lock (_clientsLock)
        lock (_hostCacheSync)
        {
            object? peer = _useSteamTransport ? _steamClients.GetValueOrDefault(senderId.Value) : _clients.GetValueOrDefault(senderId.Value);
            if (peer == null)
                return;
            // A snapshot already carries each cached component. A newer publication is queued
            // behind it. An ordinary retry must not jump in front of the remaining snapshot.
            if (!_worldReplayed.Contains(peer) || _replayingWorld.ContainsKey(peer))
                return;
            var restart = _hostRestart;
            if (restart != null && levelId == RestartWire.Level)
            {
                if (restart.Peers.Contains(peer))
                {
                    // This peer may still be collecting after the host commits. A delayed
                    // ordinary request must never deliver the pinned pair as ordinary authority.
                    var tagged = seed ? restart.Seed : restart.Graph;
                    if (tagged != null && (seed ? _cachedRestartSeedIsCurrent : _cachedRestartGraphIsCurrent))
                    {
                        _ = QueuePeerWriteLocked(peer, tagged + "\n");
                        return;
                    }
                }
                if (!restart.Live.Task.IsCompleted)
                    return;
            }
            var cache = seed ? _cachedHostLevelSeedsByLevelId : _cachedHostLevelGraphsByLevelId;
            if (cache.TryGetValue(levelId, out var payload))
            {
                _ = QueuePeerWriteLocked(peer, (seed ? "LSEED|" : "LGRAPH|") + payload + "\n");
                return;
            }

            // RestartWire has its own tagged boundary and publishes both ordinary
            // components together after it. Never replay a pinned seed here.
            if (restart != null && levelId == RestartWire.Level) return;
            var requests = (_lateLevelPairs ??= new()).GetOrCreateValue(peer);
            if (requests.Count >= MaxCachedHostLevelPayloads && !requests.ContainsKey(levelId))
                requests.RemoveAt(0);
            requests[levelId] = (_cachedHostRunLaunchSequence, Volatile.Read(ref _pairAdmissionGeneration),
                _cachedHostLevelSeedsByLevelId.GetValueOrDefault(levelId));
        }
    }

    // Under _hostCacheSync. A recycled slot has a different weak key. Never hold a
    // disconnected peer, copy a graph or create one continuation per retry.
    private ConditionalWeakTable<object, OrderedDictionary<string, (int? Run, long Admission, string? Seed)>>? _lateLevelPairs;
    private Dictionary<string, (long Sequence, string? Early)>? _hostGraphVersions;

    private void PublishRequestedPairLocked(string level, bool seedArrived)
    {
        if (_lateLevelPairs == null || !_cachedHostLevelSeedsByLevelId.TryGetValue(level, out var seed)) return;
        var graph = _cachedHostLevelGraphsByLevelId.GetValueOrDefault(level);
        foreach (var peer in _worldReplayed)
        {
            if (!_lateLevelPairs.TryGetValue(peer, out var requests) ||
                !requests.TryGetValue(level, out var request, out var index)) continue;
            bool current = !_replayingWorld.ContainsKey(peer) && request.Run == _cachedHostRunLaunchSequence &&
                request.Admission == Volatile.Read(ref _pairAdmissionGeneration) &&
                (request.Seed == null || request.Seed == seed);
            if (current && graph == null)
            {
                // Bind the first seed in place. Neither a retry nor this bind renews the FIFO slot.
                requests.SetAt(index, (request.Run, request.Admission, seed));
                continue;
            }
            requests.RemoveAt(index);
            // Prepend the exact seed to the imminent graph on this peer's FIFO.
            // A graph-first publication already queued both halves together.
            if (current && !seedArrived) _ = QueuePeerWriteLocked(peer, "LSEED|" + seed + "\n");
        }
    }

    private void ClearHostLevelPayloadsLocked()
    {
        _lateLevelPairs = null;
        _hostGraphVersions?.Clear();
        _cachedHostLevelSeedsByLevelId.Clear();
        _cachedHostLevelGraphsByLevelId.Clear();
        _hostSeedInsertions?.Clear();
        _hostGraphInsertions?.Clear();
    }

    private void ClearHostRoomAuthorityLocked()
    {
        ClearHostLevelPayloadsLocked();
        if (_hostRestart is not { } restart || !restart.Live.Task.IsCompleted) return;

        // The completed restart shares this link's generation and sequence floors.
        // Its old room payloads and recipients no longer belong to the replay cache.
        restart.Peers.Clear();
        restart.Seed = restart.Graph = restart.ReplaySeed = restart.ReplayGraph = restart.NextOrdinarySeed = null;
        _cachedRestartSeedIsCurrent = _cachedRestartGraphIsCurrent = false;
    }

    public void SendLevelGraph(string levelId, string json) => SendLevelGraph(levelId, json, 0, null);

    // Only the two-argument compatibility sender lacks the graph sequence.
    // Never parse the native generator's serialized graph a second time.
    private static bool TryReadGraphVersion(string level, string json, out long sequence, out bool embedded)
    {
        sequence = 0;
        embedded = false;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("LevelId", out var id) ||
                id.ValueKind != JsonValueKind.String || id.GetString() != level) return false;
            if (root.TryGetProperty("Seq", out var seq) &&
                (seq.ValueKind != JsonValueKind.Number || !seq.TryGetInt64(out sequence))) return false;
            embedded = root.TryGetProperty("GenerationSeed", out var seed) && seed.ValueKind == JsonValueKind.Object;
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal void SendLevelGraph(string levelId, string json, long sequence, double? postRand)
    {
        HostRestart? boundary = null;
        var safeId = (levelId ?? string.Empty).Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (!string.IsNullOrWhiteSpace(json) && !string.IsNullOrWhiteSpace(safeId))
        {
            long graphSequence = sequence;
            bool embedded = false;
            if (_role == NetRole.Host && sequence == 0 &&
                !TryReadGraphVersion(safeId, json, out graphSequence, out embedded)) return;
            lock (_hostCacheSync)
            {
                if (!PairWorldOpen) return;
                var restart = _hostRestart;
                if (safeId == RestartWire.Level && restart != null && !restart.Live.Task.IsCompleted)
                {
                    if (restart.Graph != null || sequence <= restart.GraphFloor || !postRand.HasValue || !double.IsFinite(postRand.Value))
                        return;
                    restart.ReplayGraph = json;
                    _cachedRestartGraphIsCurrent = true;
                    restart.GraphSequence = sequence;
                    restart.PostRand = postRand.Value;
                    restart.Graph = RestartWire.Graph(restart.Generation, sequence, json);
                    boundary = restart;
                }
                else
                {
                    if (safeId == RestartWire.Level && restart != null)
                    {
                        if (sequence > 0 && sequence <= restart.LastOrdinaryGraphSequence)
                            return;
                        restart.LastOrdinaryGraphSequence = Math.Max(sequence, restart.LastOrdinaryGraphSequence);
                        if (restart.NextOrdinarySeed == null)
                        {
                            _ = PublishHostWorldLocked("LGRAPH|" + json + "\n", includeReplay: false);
                            return;
                        }

                        // A join may have consumed the previous complete pair between these
                        // hooks. Publish both new components in order before releasing the cache.
                        _cachedHostLevelSeedsByLevelId[safeId] = restart.NextOrdinarySeed;
                        TrimHostLevelPayloadCacheLocked(_cachedHostLevelSeedsByLevelId, safeId);
                        _ = PublishHostWorldLocked("LSEED|" + restart.NextOrdinarySeed + "\n");
                        restart.NextOrdinarySeed = null;
                        _cachedRestartSeedIsCurrent = _cachedRestartGraphIsCurrent = false;
                    }
                    else if (_role == NetRole.Host)
                    {
                        var versions = _hostGraphVersions ??= new(StringComparer.Ordinal);
                        var prior = versions.GetValueOrDefault(safeId);
                        bool cached = _cachedHostLevelGraphsByLevelId.ContainsKey(safeId);
                        if (graphSequence < prior.Sequence ||
                            (graphSequence == prior.Sequence && prior.Sequence > 0 && !cached)) return;

                        // A same-sequence refresh keeps the current seed. A new
                        // graph-first visit must not expose G2 beside S1, even to
                        // a snapshot reader. Hold the orphan in its bounded slot.
                        if (sequence == 0 && cached && graphSequence > prior.Sequence)
                            _cachedHostLevelSeedsByLevelId.Remove(safeId);
                        if (sequence == 0 && !embedded && !_cachedHostLevelSeedsByLevelId.ContainsKey(safeId))
                        {
                            versions[safeId] = (graphSequence, json);
                            _cachedHostLevelGraphsByLevelId.Remove(safeId);
                            TrimHostLevelPayloadCacheLocked(_cachedHostLevelGraphsByLevelId, safeId);
                            return;
                        }
                        versions[safeId] = (graphSequence, null);
                    }
                    _cachedHostLevelGraphsByLevelId[safeId] = json;
                    TrimHostLevelPayloadCacheLocked(_cachedHostLevelGraphsByLevelId, safeId);
                    if (_role == NetRole.Host)
                    {
                        PublishRequestedPairLocked(safeId, seedArrived: false);
                        PublishHostWorldLocked("LGRAPH|" + json + "\n");
                        return;
                    }
                }
            }
        }
        if (boundary != null)
        {
            SendToBoundary(boundary, boundary.Graph!);
            return;
        }

        if (!HasAnyConnection())
        {
            _log.Information("[NetNode] Cached level graph for {LevelId}: no connected client", safeId);
            return;
        }

        if (string.IsNullOrWhiteSpace(json))
            return;

        SendRaw("LGRAPH|" + json);
        _log.Information("[NetNode] Sent level graph for {LevelId} ({Length} bytes)", safeId, json.Length);
    }

    public void SendGeneratePayload(string json)
    {
        var safeJson = (json ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (_role == NetRole.Host)
        {
            lock (_hostCacheSync)
            {
                if (!PairWorldOpen) return;
                _cachedHostGeneratePayload = string.IsNullOrWhiteSpace(safeJson) ? null : safeJson;
                if (_cachedHostGeneratePayload != null) _ = PublishHostWorldLocked("GEN|" + safeJson + "\n");
            }
        }

        if (string.IsNullOrWhiteSpace(safeJson))
            return;

        if (!HasAnyConnection())
        {
            _log.Information("[NetNode][RunLaunch] Cached generate payload: no connected client");
            return;
        }

        if (_role != NetRole.Host) SendRaw("GEN|" + safeJson);
        _log.Information("[NetNode][RunLaunch] Sent Generate payload ({Length} bytes)", safeJson.Length);
    }

    // A peer still receiving its initial world gets the launch in snapshot/catch-up order.
    // A subsequent beat can repair packet loss once replay finishes. A reused slot is a new recipient.
    internal bool TryResendCachedHostRunLaunch(int sequence, out bool allConfirmed)
    {
        allConfirmed = false;
        lock (_clientsLock)
        lock (_hostCacheSync)
        {
            if (_role != NetRole.Host || !PairWorldOpen || _cachedHostRunLaunchSequence != sequence ||
                (_hostRestart != null && !_hostRestart.Live.Task.IsCompleted) || string.IsNullOrWhiteSpace(_cachedHostRunCommitPayload))
                return false;

            int confirmed = 0;
            foreach (var peer in _worldReplayed)
            {
                if (!IsCurrentPeerLocked(peer) || _replayingWorld.ContainsKey(peer))
                    continue;
                var writes = peer is ClientConnection tcp ? tcp.WorldWrites : ((SteamClientConnection)peer).WorldWrites;
                if (writes.ConfirmedLaunchSequence == sequence)
                {
                    confirmed++;
                    continue;
                }

                if (_cachedHostBossRune.HasValue)
                    _ = QueuePeerWriteLocked(peer, $"BOSSRUNE|{_cachedHostBossRune.Value.ToString(CultureInfo.InvariantCulture)}\n");
                if (!string.IsNullOrWhiteSpace(_cachedHostGeneratePayload))
                    _ = QueuePeerWriteLocked(peer, "GEN|" + _cachedHostGeneratePayload + "\n");
                if (!string.IsNullOrWhiteSpace(_cachedHostCustomGameDataPayload))
                    _ = QueuePeerWriteLocked(peer, "CGDATA|" + _cachedHostCustomGameDataPayload + "\n");
                _ = QueuePeerWriteLocked(peer, $"{RunLaunchWireCodec.CommitTag}|{_cachedHostRunCommitPayload}\n");
                if (_cachedHostSeed.HasValue && _cachedHostRunSeedSequence.HasValue)
                    _ = QueuePeerWriteLocked(peer, $"SEED|{_cachedHostRunSeedSequence.Value}|{_cachedHostSeed.Value}|{_cachedHostLaunchKind ?? string.Empty}\n");
                if (!string.IsNullOrWhiteSpace(_cachedHostRunExecutePayload))
                    _ = QueuePeerWriteLocked(peer, $"{RunLaunchWireCodec.ExecuteTag}|{_cachedHostRunExecutePayload}\n");
            }
            allConfirmed = confirmed > 0 && confirmed == _clients.Count + _steamClients.Count;
            return true;
        }
    }

    public void SendCustomGameData(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return;

        // A later connection's snapshot and launch beacon both read this cache.
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json));
        lock (_hostCacheSync)
        {
            if (!PairWorldOpen) return;
            _cachedHostCustomGameDataPayload = encoded;
            if (_role == NetRole.Host) _ = PublishHostWorldLocked("CGDATA|" + encoded + "\n");
        }

        if (!HasAnyConnection()) return;

        // Base64 keeps the payload on a single protocol line (game JSON is indented).
        if (_role != NetRole.Host) SendRaw("CGDATA|" + encoded);
        _log.Information("[NetNode] Sent customGameData ({Length} chars, {Encoded} encoded)", json.Length, encoded.Length);
    }


    public void SendHP(double life, double maxLife, double lif, double bonusLife, double recover)
    {
        lock (_sync)
        {
            _localHpLife = (int)System.Math.Round(life, System.MidpointRounding.AwayFromZero);
            _localHpMaxLife = (int)System.Math.Round(maxLife, System.MidpointRounding.AwayFromZero);
            _localHpLif = (int)System.Math.Round(lif, System.MidpointRounding.AwayFromZero);
            _localHpBonusLife = (int)System.Math.Round(bonusLife, System.MidpointRounding.AwayFromZero);
            _localHpRecover = (int)System.Math.Round(recover, System.MidpointRounding.AwayFromZero);
            _hasLocalHpSnapshot = true;
        }

        if (!HasAnyConnection())
        {
            return;
        }
        var idPart = ID > 0 ? $"{ID}|" : string.Empty;
        SendRaw($"HP|{idPart}{life}|{maxLife}|{lif}|{bonusLife}|{recover}");
    }

    public void SendLevelId(int senderId, string levelId)
    {
        if (!HasAnyConnection())
        {
            return;
        }

        FlushMobHits();
        var safe = levelId.Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        long world = PairedPositionGeneration;
        if (world < 0)
        {
            SendRaw($"LEVEL|{senderId}|{safe}");
            return;
        }
        if (_sentPositionLevel != levelId)
        {
            _sentPositionLevel = levelId;
            _previousLevelSegment = _positionSegment++;
        }
        // Keep the original three-field LEVEL for older readers. Both lines travel in one reliable write.
        SendRaw(string.Create(CultureInfo.InvariantCulture,
            $"LEVELEPOCH|{senderId}|{world}|{_positionSegment}|{safe}\nLEVEL|{senderId}|{safe}"));
    }

    public void SendRoomTarget(string levelId, int roomId)
    {
        if (ID <= 0 || roomId < 0)
            return;

        if (string.IsNullOrWhiteSpace(levelId)) return;
        var line = BuildRoomLine(ID,levelId,roomId,true);
        if (!HasAnyConnection())
        {
            if (IsHost) _ownRoomLine = line; // a later join replays this actual room
            return;
        }
        _ownRoomLine = line;
        SendRaw(line);
    }

    // A menu stop owns one final record and one bounded off-thread drain.
    private const int FinalDrainMs = 1000;
    private Task? _finalControlWrite;

    public void SendControlAndFlush(string payload, int timeoutMs = 250)
    {
        if (string.IsNullOrWhiteSpace(payload)) return;
        var line = payload.EndsWith('\n') ? payload : payload + "\n";
        if (line is "BYE\n" or "KICK\n" or "BYE\r\n" or "KICK\r\n")
        {
            lock (_clientsLock)
            {
                if (_disposed || _finalControlWrite != null) return;
                // This record goes straight to the bridge, past the lines still waiting for the frame tail.
                if (_batchSends && _steamBridge != null) FlushFrame(NetTrafficDiagnostics.FlushReason.Bypass);
                if (_steamBridge is { } bridge)
                    _finalControlWrite = _role == NetRole.Client && !Volatile.Read(ref _hasRemote)
                        ? Task.CompletedTask : SendFinalSteamControl(bridge, line);
                else
                    _finalControlWrite = HasAnyConnection() ? SendLineSafe(line) : Task.CompletedTask;
            }
            return;
        }
        if (!HasAnyConnection()) return;
        var sent = SendLineSafe(line);
        if (!_useSteamTransport) WaitControlWrite(sent, payload, timeoutMs);
    }

    private Task SendFinalSteamControl(ISteamP2PBridge bridge, string line)
    {
        var packet = ProtocolWire.Encode(line, MaxProtocolLineChars).Bytes;
        Task<bool>[] receipts;
        if (_role == NetRole.Host)
        {
            // SendControlAndFlush holds the registration lock through FIFO admission.
            receipts = new Task<bool>[_steamClients.Count];
            int i = 0;
            foreach (var peer in _steamClients.Values)
                receipts[i++] = SendFinal(bridge, peer.SteamId.m_SteamID, SteamP2PChannelHostToClient, packet);
        }
        else
            receipts = new[] { SendFinal(bridge, _steamHostId.m_SteamID, SteamP2PChannelClientToHost, packet) };
        _finalLinger = receipts.Length != 0;
        return AwaitFinalSteamWrites(receipts, _log, line);
    }

    private static Task<bool> SendFinal(ISteamP2PBridge bridge, ulong peer, int channel, byte[] packet)
    {
        var write = bridge.SendTrackedAsync(peer, Steamworks.EP2PSend.k_EP2PSendReliable, channel, packet);
        // RetireTransport decides how long to wait. Closing the bridge ends a receipt that is still open.
        return bridge is SteamP2PWorkerBridge worker
            ? ConfirmFinalWrite(write, worker.ConfirmWritesAsync(peer, Timeout.Infinite)) : write;
    }

    private static async Task AwaitFinalSteamWrites(Task<bool>[] receipts, Serilog.ILogger log, string line)
    {
        if (Array.IndexOf(await Task.WhenAll(receipts).ConfigureAwait(false), false) >= 0)
            log.Warning("[NetNode] Final Steam control write failed: {Line}", line.TrimEnd());
    }

    private static async Task<bool> ConfirmFinalWrite(Task<bool> written, Task<bool> confirmed) =>
        await written.ConfigureAwait(false) && await confirmed.ConfigureAwait(false);

    private void WaitControlWrite(Task task, string payload, int timeoutMs)
    {
        try
        {
            if (!task.Wait(timeoutMs))
                _log.Warning("[NetNode] Timed out sending control line \"{Payload}\"", payload);
        }
        catch (Exception ex)
        {
            _log.Warning("[NetNode] Failed to send control line \"{Payload}\": {Message}", payload, ex.Message);
        }
    }


    public void SendHeadAnim(string anim)
    {
        if (!HasAnyConnection())
        {
            return;
        }

        var safe = (anim ?? string.Empty).Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        var idPart = ID > 0 ? $"{ID}|" : string.Empty;
        SendRaw($"HEADANIM|{idPart}{safe}");
    }

    public void SendAnim(string anim, int? queueAnim = null, bool? g = null)
    {
        if (!HasAnyConnection())
        {
            return;
            
        }

        var safe = (anim ?? string.Empty).Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (safe.Length == 0) safe = "idle";
        var queuePart = queueAnim.HasValue ? queueAnim.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
        var gPart = g.HasValue ? (g.Value ? "1" : "0") : string.Empty;
        var idPart = ID > 0 ? $"{ID}|" : string.Empty;
        SendRaw($"ANIM|{idPart}{safe}|{queuePart}|{gPart}");
    }

    public void SendInventoryWeapon(string kind, int slot, int permanentId, int? ammo = null)
    {
        if (!HasAnyConnection())
        {
            return;
        }

        var safe = (kind ?? string.Empty).Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (safe.Length == 0) return;

        var idPart = ID > 0 ? $"{ID}|" : string.Empty;
        if (ammo.HasValue)
            SendRaw($"INV|{idPart}{safe}|{slot}|{permanentId}|{ammo.Value}");
        else
            SendRaw($"INV|{idPart}{safe}|{slot}|{permanentId}");
    }

    public void SendAttack(string kind, int slot, int permanentId, int? ammo = null, RemoteAttackAction action = RemoteAttackAction.Attack)
    {
        if (!HasAnyConnection())
        {
            return;
        }

        var safe = (kind ?? string.Empty).Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (safe.Length == 0) return;

        FlushMobHits();
        var idPart = ID > 0 ? $"{ID}|" : string.Empty;
        var actionToken = AttackActionToToken(action);
        if (ammo.HasValue)
            SendRaw($"ATK|{idPart}{safe}|{slot}|{permanentId}|{ammo.Value}|{actionToken}");
        else
            SendRaw($"ATK|{idPart}{safe}|{slot}|{permanentId}|{actionToken}");
    }

    public void SendHeroSkin(string skin)
    {
        var safe = (skin ?? "PrisonerDefault").Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (string.IsNullOrWhiteSpace(safe))
            safe = "PrisonerDefault";

        if (_role == NetRole.Host)
        {
            lock (_hostCacheSync)
            {
                _cachedHostHeroSkin = safe;
            }
        }

        if (!HasAnyConnection())
        {
            _log.Information("[NetNode] Skip sending hero skin: no connected client");
            return;
        }

        var idPart = ID > 0 ? $"{ID}|" : string.Empty;
        SendRaw("SKIN|" + idPart + safe);
        _log.Information("[NetNode] Sent hero skin {Skin}", safe);
    }

    public void SendHeroHeadSkin(string skin)
    {
        var safe = (skin ?? "PrisonerDefault").Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (string.IsNullOrWhiteSpace(safe))
            safe = "BaseFlame";

        if (_role == NetRole.Host)
        {
            lock (_hostCacheSync)
            {
                _cachedHostHeroHeadSkin = safe;
            }
        }

        if (!HasAnyConnection())
        {
            _log.Information("[NetNode] Skip sending hero skin: no connected client");
            return;
        }

        var idPart = ID > 0 ? $"{ID}|" : string.Empty;
        SendRaw("HEAD|" + idPart + safe);
        _log.Information("[NetNode] Sent hero skin {Skin}", safe);
    }

    public void SendHeroDeath()
    {
        if (!HasAnyConnection())
        {
            _log.Information("[NetNode] Skip sending death: no connected client");
            return;
        }

        SendRaw("DIED");
        _log.Information("[NetNode] Sent hero death");
    }

    public void SendPlayerDownState(bool isDowned, double x, double y, string? levelId, double? headX = null, double? headY = null, string? headAnim = null)
    {
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;

        var hasHead = isDowned && headX.HasValue && headY.HasValue;
        var hasAnim = hasHead && !string.IsNullOrWhiteSpace(headAnim);
        var state = new PlayerDownState(ID, isDowned, x, y, levelId ?? string.Empty, hasHead, headX ?? 0, headY ?? 0, hasAnim, headAnim);
        var line = BuildPlayerDownLine(state);
        _ = SendLineSafe(line);
    }

    public void SendPlayerReviveRequest(int targetId)
    {
        if (!HasAnyConnection())
            return;
        if (ID <= 0 || targetId <= 0)
            return;

        var request = new PlayerReviveRequest(ID, targetId);
        var line = BuildPlayerReviveLine(request);
        _ = SendLineSafe(line);
    }

    public void SendMobStates(IReadOnlyList<MobStateSnapshot> states)
    {
        using var stateTimer = DeadCellsMultiplayerMod.Tools.FrameCounters.MeasureStates();
        if (_role != NetRole.Host && _role != NetRole.Client)
            return;
        if (!HasAnyConnection())
            return;
        if (states == null || states.Count == 0)
            return;

        FlushMobHits();
        // All producers share StateBatchBudget. Never silently turn a failed
        // reliable repair into text or let HostScope commit its staged baseline.
        for (int i = 0; i < states.Count; i++)
            if (MobWireBinary.IsGuestAffect(states[i]) != (_role == NetRole.Client))
                throw new InvalidOperationException("Invalid MOBSTATE2 direction.");
        if (!MobWireBinary.TryBuildMobStatesLine(states, out var line) || line == null)
            throw new InvalidOperationException("Invalid or oversized MOBSTATE2 batch.");

        MobCounters.RecordState(line.Length); // ASCII including LF, before envelope and fan-out
        MobSyncTrace.RecordWireSend("state", states.Count, line.Length);
        _ = SendLineSafe(line);
    }

    public void SendMobMoves(IReadOnlyList<MobMoveSnapshot> moves)
    {
        using var moveTimer = DeadCellsMultiplayerMod.Tools.FrameCounters.MeasureMoves();
        if (_role != NetRole.Host)
            return;
        if (!HasAnyConnection())
            return;
        if (moves == null || moves.Count == 0)
            return;

        // No ticket covers these rows before their world is published.
        int floor = MobFloor(moves[0].Generation);
        if (floor <= 0)
            return;
        if (!MobMoveBinary.TryBuildMovesLine(moves, floor, out var line) || line == null)
            throw new InvalidOperationException("Invalid or oversized MOBMOVE2 batch.");

        MobCounters.RecordMove(moves.Count, line);
        MobSyncTrace.RecordWireSend("move", moves.Count, line.Length);
        _ = SendLineSafe(line);
    }

    public void SendMobAttack(int mobIndex, string skillId, bool requiresTargetInArea, int? data, double x, double y, int targetUserId, int dir = 0, int generation = 0)
    {
        if (_role != NetRole.Host)
            return;
        if (!HasAnyConnection())
            return;
        if (mobIndex < 0 || string.IsNullOrWhiteSpace(skillId))
            return;

        FlushMobHits();
        var attack = new MobAttack(mobIndex, skillId, requiresTargetInArea, data, x, y, targetUserId, dir, generation: generation);
        var line = MobWireCodec.BuildMobAttackLine(attack);
        _ = SendLineSafe(line);
    }

    /// <summary>Send event-based mob updates. Format: x, y, dir + events. Sent when something changes, not repeatedly.</summary>
    public void SendMobEvents(IReadOnlyList<MobEventUpdate> updates)
    {
        if (_role != NetRole.Host && _role != NetRole.Client)
            return;
        if (!HasAnyConnection())
            return;
        if (updates == null || updates.Count == 0)
            return;

        if (updates.Count == 1 && updates[0].Events is HitEvent)
        {
            SendCombatRow(updates[0]);
            return;
        }
        FlushMobHits(); // A skill or other event must not overtake damage.
        var line = MobWireCodec.BuildMobEventsLine(updates);
        _ = SendLineSafe(line);
    }


    public void SendMobDie(int mobIndex, double x, double y, int generation = 0, string type = "")
    {
        if (_role != NetRole.Client && _role != NetRole.Host)
            return;
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;

        FlushMobHits();
        var line = MobWireCodec.BuildMobDieLine(new MobDie(ID, mobIndex, x, y, generation, type,
            DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.StoryFinisher(mobIndex, generation)));
        var kill = _role == NetRole.Host ? MobCounters.TakeDeath(mobIndex, generation) : 0;
        MobCounters.RecordDeath(kill, System.Diagnostics.Stopwatch.GetTimestamp());
        _ = SendLineSafe(line);
    }

    /// <summary>
    /// Host spawn table: NetId + type + spawn position so clients bind without using native/list ids.
    /// </summary>
    public void SendMobRegistry(int generation, IReadOnlyList<MobRegistryEntry> entries)
    {
        if (_role != NetRole.Host)
            return;
        if (!HasAnyConnection())
            return;
        if (entries == null || entries.Count == 0)
            return;

        FlushMobHits();
        var line = MobWireCodec.BuildMobRegistryLine(generation, entries);
        _ = SendLineSafe(line);
    }

    public void SendMobDraw(int mobIndex, bool isOutOfGame, bool isOnScreen, int generation = 0)
    {
        if (_role != NetRole.Client)
            return;
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;
        if (mobIndex < 0)
            return;

        var line = MobWireCodec.BuildMobDrawLine(ID, mobIndex, isOutOfGame, isOnScreen, generation);
        _ = SendLineSafe(line);
    }

    public void SendMobDrawBatch(IReadOnlyList<MobDraw> draws)
    {
        if (_role != NetRole.Client)
            return;
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;
        if (draws == null || draws.Count == 0)
            return;

        var line = MobWireCodec.BuildMobDrawLine(draws);
        _ = SendLineSafe(line);
    }

    private ExitReadyState _lastExitReady;
    private long _nextIdleExit, _exitWorld;

    public void SendExitReady(int doorCx, int doorCy, bool pressed, bool insideCircle, bool isOutOfGame, bool isOnScreen, string? levelId = null)
    {
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;

        var state = new ExitReadyState(ID, doorCx, doorCy, pressed, insideCircle, isOutOfGame, isOnScreen, levelId)
            { Branch = pressed && insideCircle ? LocalExitBranch(levelId) : null };
        // LevelExitSync offers a snapshot every 200 ms. Keep that pace while pressed
        // and for one repeat after release. Never suppress a change or a new world.
        if (!pressed)
        {
            long now = MotionNow(), world = Volatile.Read(ref _downedWorld);
            if (now < _nextIdleExit && world == _exitWorld && _lastExitReady.UserId == ID &&
                _lastExitReady.DoorCx == doorCx && _lastExitReady.DoorCy == doorCy &&
                _lastExitReady.InsideCircle == insideCircle && _lastExitReady.IsOutOfGame == isOutOfGame &&
                _lastExitReady.IsOnScreen == isOnScreen && _lastExitReady.LevelId == state.LevelId)
                return;
            _exitWorld = world;
            _nextIdleExit = _lastExitReady.Pressed ? 0 : now + System.Diagnostics.Stopwatch.Frequency;
        }
        else _nextIdleExit = 0;
        _lastExitReady = state;
        var line = BuildExitReadyLine(state);
        _ = SendLineSafe(line);
    }

    /// <summary>Host only: publish where a mid-run joiner should be placed (the host's own cell).</summary>
    public void SendHostSpawnAnchor(int cx, int cy, string? levelId)
    {
        if (_role != NetRole.Host)
            return;
        if (!HasAnyConnection())
            return;
        if (string.IsNullOrWhiteSpace(levelId))
            return;

        var safeLevel = levelId
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
        SendRaw(string.Create(CultureInfo.InvariantCulture, $"SPAWNANCHOR|{cx}|{cy}|{safeLevel}"));
    }

    /// <summary>Client: newest host spawn anchor, if one has arrived.</summary>
    public bool TryGetHostSpawnAnchor(out HostSpawnAnchor anchor)
    {
        lock (_sync)
        {
            if (_latestHostSpawnAnchor.HasValue)
            {
                anchor = _latestHostSpawnAnchor.Value;
                return true;
            }
        }

        anchor = default;
        return false;
    }

    /// <summary>Host only: publish the authoritative decision to run one level transition.</summary>
    public void SendExitTransitionCommit(long sequence, int doorCx, int doorCy, string? fromLevelId, string? destinationLevelId)
        => SendExitCommitForRoom(sequence, doorCx, doorCy, fromLevelId, destinationLevelId, LocalExitBranch(fromLevelId));

    internal void SendExitCommitForRoom(long sequence, int doorCx, int doorCy, string? fromLevelId, string? destinationLevelId, int? branch)
    {
        if (_role != NetRole.Host)
            return;
        if (!HasAnyConnection())
            return;
        if (sequence <= 0)
            return;

        FlushMobHits();
        var commit = new ExitTransitionCommit(sequence, doorCx, doorCy, fromLevelId, destinationLevelId)
            { Branch = branch };
        _ = SendLineSafe(BuildExitCommitLine(commit));
        _log.Information(
            "[NetNode][ExitSync] Sent transition commit seq={Sequence} door={DoorCx}:{DoorCy} from={From} to={To}",
            sequence,
            doorCx,
            doorCy,
            fromLevelId ?? string.Empty,
            destinationLevelId ?? string.Empty);
    }

    public void SendBossCine(string levelId)
    {
        if (!HasAnyConnection())
            return;
        if (string.IsNullOrWhiteSpace(levelId))
            return;

        var safe = levelId.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
        if (string.IsNullOrEmpty(safe))
            return;

        SendRaw($"BOSSCINE|{safe}");
    }

    public void SendBossHeroTeleport(double x, double y, int dir)
    {
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;

        SendRaw(
            $"BOSSHEROTELE|{ID.ToString(CultureInfo.InvariantCulture)}|{x.ToString(CultureInfo.InvariantCulture)}|{y.ToString(CultureInfo.InvariantCulture)}|{dir.ToString(CultureInfo.InvariantCulture)}");
    }

    public void SendInterDoor(int userId, double x, double y, string action, bool broken, string levelId) =>
        SendInterDoor(userId, x, y, action, broken, AddressInteraction(levelId));

    internal void SendInterDoor(int userId, double x, double y, string action, bool broken, InteractionRoom room)
    {
        if (!HasAnyConnection())
            return;
        if (userId <= 0)
            return;
        if (string.IsNullOrWhiteSpace(action))
            return;

        if (room.Wire is not { } safeLevel) return;
        SendRaw(FixtureFrame(safeLevel, x, y, userId, action, broken));
    }

    public void SendInterElevator(double x, double y)
    {
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;

        var room = AddressInteraction(ModEntry.me?._level);
        if (room.Wire == null) return;
        if (room.Wire.Contains("|b=", StringComparison.Ordinal))
        {
            SendInterElevator(ID, x, y, 0, room);
            return;
        }
        SendRaw($"INTERELEV|{x.ToString(CultureInfo.InvariantCulture)}|{y.ToString(CultureInfo.InvariantCulture)}");
    }

    public void SendInterElevator(int userId, double x, double y, long sequence, string levelId) =>
        SendInterElevator(userId, x, y, sequence, AddressInteraction(levelId));

    internal void SendInterElevator(int userId, double x, double y, long sequence, InteractionRoom room)
    {
        if (!HasAnyConnection())
            return;
        if (userId <= 0)
            return;

        if (room.Wire is not { } safeLevel) return;
        SendRaw(
            $"INTERELEV|{userId.ToString(CultureInfo.InvariantCulture)}|{x.ToString(CultureInfo.InvariantCulture)}|{y.ToString(CultureInfo.InvariantCulture)}|{sequence.ToString(CultureInfo.InvariantCulture)}|{safeLevel}");
    }

    public void SendInterElevatorState(
        int userId,
        double anchorX,
        double anchorY,
        long sequence,
        double platformX,
        double platformY,
        bool moving,
        string levelId) =>
        SendInterElevatorState(userId, anchorX, anchorY, sequence, platformX, platformY, moving, AddressInteraction(levelId));

    internal void SendInterElevatorState(
        int userId,
        double anchorX,
        double anchorY,
        long sequence,
        double platformX,
        double platformY,
        bool moving,
        InteractionRoom room)
    {
        if (!HasAnyConnection())
            return;
        if (userId <= 0)
            return;

        if (room.Wire is not { } safeLevel) return;
        SendRaw(
            $"INTERELEVSTATE|{userId.ToString(CultureInfo.InvariantCulture)}|{anchorX.ToString(CultureInfo.InvariantCulture)}|{anchorY.ToString(CultureInfo.InvariantCulture)}|{sequence.ToString(CultureInfo.InvariantCulture)}|{platformX.ToString(CultureInfo.InvariantCulture)}|{platformY.ToString(CultureInfo.InvariantCulture)}|{(moving ? 1 : 0)}|{safeLevel}");
    }

    public void SendInterPressurePlate(int userId, double x, double y, long sequence, string levelId) =>
        SendInterPressurePlate(userId, x, y, sequence, AddressInteraction(levelId));

    internal void SendInterPressurePlate(int userId, double x, double y, long sequence, InteractionRoom room)
    {
        if (!HasAnyConnection())
            return;
        if (userId <= 0)
            return;

        if (room.Wire is not { } safeLevel) return;
        SendRaw(
            $"INTERPLATE|{userId.ToString(CultureInfo.InvariantCulture)}|{x.ToString(CultureInfo.InvariantCulture)}|{y.ToString(CultureInfo.InvariantCulture)}|{sequence.ToString(CultureInfo.InvariantCulture)}|{safeLevel}");
    }

    public void SendInterTreasureChest(double x, double y, string levelId = "") =>
        SendInterTreasureChest(x, y, AddressInteraction(levelId));

    internal void SendInterTreasureChest(double x, double y, InteractionRoom room)
    {
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;

        if (room.Wire is not { } safeLevel) return;
        SendRaw(FixtureFrame(safeLevel, x, y, 0, string.Empty, false));
    }

    public void SendInterVineLadder(double x, double y, string levelId = "") =>
        SendInterVineLadder(x, y, AddressInteraction(levelId));

    internal void SendInterVineLadder(double x, double y, InteractionRoom room)
    {
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;

        if (room.Wire is not { } safeLevel) return;
        SendRaw($"INTERVINELADDER|{x.ToString(CultureInfo.InvariantCulture)}|{y.ToString(CultureInfo.InvariantCulture)}|{safeLevel}");
    }

    public void SendInterTeleport(double x, double y, string levelId = "") =>
        SendInterTeleport(x, y, AddressInteraction(levelId));

    internal void SendInterTeleport(double x, double y, InteractionRoom room)
    {
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;

        if (room.Wire is not { } safeLevel) return;
        SendRaw($"INTERTELEPORT|{x.ToString(CultureInfo.InvariantCulture)}|{y.ToString(CultureInfo.InvariantCulture)}|{safeLevel}");
    }

    public void SendInterBreakableGround(double x, double y, string levelId = "") =>
        SendInterBreakableGround(x, y, AddressInteraction(levelId));

    internal void SendInterBreakableGround(double x, double y, InteractionRoom room)
    {
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;

        if (room.Wire is not { } safeLevel) return;
        SendRaw($"INTERBREAK|{x.ToString(CultureInfo.InvariantCulture)}|{y.ToString(CultureInfo.InvariantCulture)}|{safeLevel}");
    }

    public void SendInterBossRuneUpdateCells(double x, double y, bool add, string levelId = "") =>
        SendInterBossRuneUpdateCells(x, y, add, AddressInteraction(levelId));

    internal void SendInterBossRuneUpdateCells(double x, double y, bool add, InteractionRoom room)
    {
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;

        if (room.Wire is not { } safeLevel) return;
        SendRaw($"BOSSRUNE_UPDATE_CELLS|{x.ToString(CultureInfo.InvariantCulture)}|{y.ToString(CultureInfo.InvariantCulture)}|{(add ? 1 : 0)}|{safeLevel}");
    }

    public void SendInterPortal(double x, double y, string action, string levelId = "") =>
        SendInterPortal(x, y, action, AddressInteraction(levelId));

    internal void SendInterPortal(double x, double y, string action, InteractionRoom room)
    {
        if (!HasAnyConnection())
            return;
        if (ID <= 0)
            return;
        if (string.IsNullOrWhiteSpace(action))
            return;

        if (room.Wire is not { } safeLevel) return;
        SendRaw($"INTERPORTAL|{action}|{x.ToString(CultureInfo.InvariantCulture)}|{y.ToString(CultureInfo.InvariantCulture)}|{safeLevel}");
    }


    public void SendLobbyState(string username, string levelId, int seed, string progressSignature)
    {
        if (!HasAnyConnection())
            return;

        var safeUser = (username ?? "guest").Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        var safeLevel = (levelId ?? string.Empty).Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        var safeProgress = (progressSignature ?? string.Empty).Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        var idPart = ID > 0 ? ID.ToString(CultureInfo.InvariantCulture) : "0";
        SendRaw($"LOBBYSTATE|{idPart}|{safeUser}|{safeLevel}|{seed.ToString(CultureInfo.InvariantCulture)}|{safeProgress}");
    }

    public void SendRuneProgress(string csvPermanentIds)
    {
        if (string.IsNullOrWhiteSpace(csvPermanentIds))
            return;

        var safe = csvPermanentIds.Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        if (_role == NetRole.Host)
        {
            lock (_hostCacheSync)
            {
                if (!PairWorldOpen) return;
                _cachedHostRuneProgressPayload = safe;
                _ = PublishHostWorldLocked("RUNEPROG|" + safe + "\n");
            }
        }

        // Cache even before a friend finishes connecting. Initial-state replay then puts the
        // host save's mobility/rune progression in front of GEN/RUNCOMMIT on every transport.
        if (!HasAnyConnection())
            return;

        if (_role != NetRole.Host) SendRaw($"RUNEPROG|{safe}");
    }

    // The damage hook and the mob frame run on the game thread. Snapshot borrowed
    // events here, before either thread-local single-entry buffer is used again.
    private HitBatch? _mobHits;

    // One strike of a guest or one verdict of the host (docs/protocol-113.md, B56).
    internal sealed class HitEvent : IReadOnlyList<string>
    {
        [ThreadStatic] private static HitEvent? current;
        private StrikeTerms terms;
        private uint seq;
        private int actor, life;
        private HitOutcome outcome;
        private ulong time;

        internal static HitEvent Strike(uint seq, in StrikeTerms terms)
        {
            var hit = current ??= new HitEvent();
            hit.actor = 0;
            hit.seq = seq;
            hit.terms = terms;
            return hit;
        }

        internal static HitEvent Verdict(int actor, uint seq, HitOutcome outcome, int damage, byte kind, int life, ulong time)
        {
            var hit = current ??= new HitEvent();
            hit.actor = actor;
            hit.seq = seq;
            hit.outcome = outcome;
            hit.terms = new(damage, 0, kind, 0, 0);
            hit.life = life;
            hit.time = time;
            return hit;
        }

        internal void AppendTo(StringBuilder line)
        {
            var t = terms;
            if (actor == 0)
            {
                line.Append("hit2");
                Field(line, seq); Field(line, t.Dmg); Field(line, t.Tags); Field(line, t.Kind); Field(line, t.Breach);
                line.Append('|').Append(t.Source ?? "-");
                Field(line, t.Kx); Field(line, t.Ky); Field(line, t.Stun); Field(line, t.Freeze); Field(line, t.Root); Field(line, t.Stone);
                return;
            }
            line.Append("hitres");
            Field(line, actor); Field(line, seq);
            if (outcome == HitOutcome.Hit)
            {
                line.Append("|hit");
                Field(line, t.Dmg); Field(line, t.Kind); Field(line, life);
            }
            else line.Append(outcome == HitOutcome.Gone ? "|gone|0|0|-" : "|none|0|0|-");
            Field(line, (long)time);
        }

        // Write directly to avoid boxing numbers in interpolated builder appends.
        private static void Field(StringBuilder line, long value)
        {
            Span<char> buffer = stackalloc char[24];
            buffer[0] = '|';
            value.TryFormat(buffer[1..], out int n, provider: CultureInfo.InvariantCulture);
            line.Append(buffer[..(n + 1)]);
        }

        // Only tracing and standalone, unframed senders need the individual string.
        public int Count => 1;
        public string this[int index]
        {
            get
            {
                if (index != 0) throw new ArgumentOutOfRangeException(nameof(index));
                var text = new StringBuilder(128); // the longest record has 95
                AppendTo(text);
                return text.ToString();
            }
        }
        public IEnumerator<string> GetEnumerator() { yield return this[0]; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class HitBatch(NetNode owner)
    {
        internal readonly StringBuilder Line = new(4096);
        // The world adapter exposes the admitted ticket even with Shared Loot off.
        internal readonly PairLootWorld Source = new(owner, string.Empty);
        internal LootWorld World;
        internal long Admission;
        // The guest's ticket. A strike keeps the number that this ticket gave it. Zero on a host.
        internal ulong Ticket;
        internal int Count;
        internal int Utf8Extra;

        internal bool Current(NetNode net, in LootWorld world, ulong ticket) =>
            World == world && Ticket == ticket && Admission == Volatile.Read(ref net._pairAdmissionGeneration);

        // With the address and LF. Each § and every other wide character counts as its UTF-8 bytes.
        internal int FramedBytes => MobWireBinary.EnvelopeBytes + Line.Length + Utf8Extra + 1;

        internal void Clear()
        {
            Line.Clear();
            Count = Utf8Extra = 0;
            World = default;
            Ticket = 0;
        }

        // Write directly to avoid boxing numbers in interpolated builder appends.
        private void Integer(int value)
        {
            Span<char> buffer = stackalloc char[16];
            value.TryFormat(buffer, out int n, provider: CultureInfo.InvariantCulture);
            Line.Append(buffer[..n]);
        }

        private void Number(double value, ReadOnlySpan<char> format = default)
        {
            Span<char> buffer = stackalloc char[32];
            value.TryFormat(buffer, out int n, format, CultureInfo.InvariantCulture);
            Line.Append(buffer[..n]);
        }

        // Match MobWireCodec.BuildMobEventsLine. Never collapse repeated victim IDs.
        internal void Append(in MobEventUpdate row, HitEvent hit, int typeBytes)
        {
            Line.Append(Count == 0 ? "MOBEVENT|" : ";");
            Integer(row.Index);
            Line.Append(',');
            Number(row.X);
            Line.Append(',');
            Number(row.Y);
            Line.Append(',');
            Integer(row.Dir);
            Line.Append(',');
            Integer(row.Generation);
            Line.Append(',').Append(row.Type).Append('§');
            hit.AppendTo(Line);
            Utf8Extra += 1 + typeBytes - row.Type.Length;
            Count++;
        }
    }

    // One strike or verdict. False if this link cannot carry it: the peer would refuse the whole line because of it.
    internal bool SendCombatRow(in MobEventUpdate row)
    {
        if (!HasAnyConnection() || row.Events is not HitEvent hit || row.Index <= 0 || row.Generation <= 0 ||
            row.Dir is < -1 or > 1 || !IsWireCoord(row.X) || !IsWireCoord(row.Y) ||
            !CombatRecord.ValidType(row.Type, out int typeBytes)) return false;
        if (BufferMobHit(row, hit, typeBytes)) return true;
        // Without the epoch module nothing addresses a line or flushes a batch. Only offline replays run so.
        if (MobsSynchronization.ClientWireIndex != null) return false;
        FlushMobHits();
        _ = SendLineSafe(MobWireCodec.BuildMobEventsLine([row]));
        return true;
    }

    private bool BufferMobHit(in MobEventUpdate row, HitEvent hit, int typeBytes)
    {
        // Only a published world has a matching frame flush. A stale ID would reject the whole line.
        var batch = _mobHits ??= new HitBatch(this);
        ulong ticket = IsHost ? 0 : MobsSynchronization.ClientWireIndex?.Invoke(this) ?? 0;
        if (!batch.Source.TryRead(out var world) ||
            row.Generation != world.Ticket.Generation || row.Index < world.Ticket.Floor)
            return false;

        if (batch.Count != 0 && !batch.Current(this, world, ticket)) batch.Clear();
        int length = batch.Line.Length, extra = batch.Utf8Extra;
        batch.Append(row, hit, typeBytes);
        if (batch.Count > 1 && batch.FramedBytes > CombatRecord.LineBytes)
        {
            // This row starts the next line.
            batch.Line.Length = length;
            batch.Utf8Extra = extra;
            batch.Count--;
            WriteMobHits();
            batch.Append(row, hit, typeBytes);
        }
        if (batch.Count == 1)
        {
            batch.World = world;
            batch.Ticket = ticket;
            batch.Admission = Volatile.Read(ref _pairAdmissionGeneration);
        }
        return true;
    }

    // The guest's strikes of the old world go with it. Their numbers stay used, because the ticket can go on.
    internal void DiscardMobHits()
    {
        _mobHits?.Clear();
        if (!IsHost) GuestStrikes.Cut(this);
    }

    internal void FlushMobHits()
    {
        // Every ordered line comes through here, so a strike keeps its place in front of it.
        if (!IsHost) GuestStrikes.Drain(this);
        WriteMobHits();
    }

    private void WriteMobHits()
    {
        if (_mobHits is not { Count: > 0 } batch) return;
        // Never stamp an old frame with a replacement world's ticket, even
        // when Continue reuses the same generation. Consume before crossing the send boundary.
        if (!HasAnyConnection() || !batch.Source.TryRead(out var world) ||
            !batch.Current(this, world, IsHost ? 0 : MobsSynchronization.ClientWireIndex?.Invoke(this) ?? 0))
        {
            batch.Clear();
            return;
        }
        var line = batch.Line.Append('\n').ToString();
        batch.Clear();
        _ = SendLineSafe(line);
    }

    private void SendRaw(string payload)
    {
        _ = SendLineSafe(payload.Length == 0 ? "\n" : payload);
    }
}
