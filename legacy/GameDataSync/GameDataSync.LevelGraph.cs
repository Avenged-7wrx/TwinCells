using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using dc.level;
using ModCore.Utilities;
using Rand = dc.libs.Rand;

namespace DeadCellsMultiplayerMod
{
    internal partial class GameDataSync
    {
        private static readonly object _levelGraphLock = new();
        private static readonly Dictionary<string, LevelGraphSync> _remoteLevelGraphs = new(StringComparer.Ordinal);
        // The seed hook runs inside generateGraph. A nested load of the same level owns a separate claim.
        [ThreadStatic] private static LevelGraphLoad? _currentGraphLoad;
        private static readonly Dictionary<(string LevelId, LevelGraphLoad? Load), LevelGraphSync> _claimedLevelGraphs = new();

        internal sealed class LevelGraphLoad : IDisposable
        {
            private readonly LevelGraphLoad? _previous;
            internal readonly string LevelId;
            internal LevelPairWait? Challenge;

            internal LevelGraphLoad(string levelId)
            {
                LevelId = levelId;
                _previous = _currentGraphLoad;
                _currentGraphLoad = this;
            }

            public void Dispose()
            {
                lock (_levelGraphLock)
                    _claimedLevelGraphs.Remove((LevelId, this));
                _currentGraphLoad = _previous;
            }
        }

        private static (string, LevelGraphLoad?) ClaimKey(string levelId) =>
            (levelId, _currentGraphLoad?.LevelId == levelId ? _currentGraphLoad : null);

        // Read the timestamp of the exact payload pinned by the seed barrier. A
        // newer graph arriving for the same level cannot change this trace.
        internal static long ClaimedLevelPairReceiptTick(string levelId)
        {
            lock (_levelGraphLock)
                return _claimedLevelGraphs.GetValueOrDefault(ClaimKey(levelId))?.ReceivedAtTick ?? 0;
        }
        private static long _nextLevelGraphSequence;
        // Graph ordering is per level, not global. A challenge room/sublevel can legitimately
        // arrive after the next biome's graph (or vice versa) during late-join replay. A single
        // global "last sequence" incorrectly discarded valid graphs for other level ids and left
        // the client generating its own world.
        private static readonly Dictionary<string, long> _lastReceivedLevelGraphSequenceByLevelId = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, long> _lastAppliedLevelGraphSequenceByLevelId = new(StringComparer.Ordinal);
        private const int MaxRemoteLevelGraphPayloadChars = 1_000_000;
        private const int MaxRemoteLevelGraphNodes = 4096;
        private const int MaxCachedRemoteLevelGraphs = 8;
        internal const int OrdinaryGraphWaitMs = 25000;

        internal sealed class LevelGraphSync
        {
            public int V { get; set; } = 1;
            public long Seq { get; set; }
            public string LevelId { get; set; } = string.Empty;
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public RemoteLevelSeedSync? GenerationSeed { get; set; }
            [JsonIgnore]
            public long ReceivedAtTick { get; set; }
            public string? RootUid { get; set; }
            public int ZLinkId { get; set; }
            public double? PostGraphRandSeed { get; set; }
            public List<LevelGraphNodeSync> Nodes { get; set; } = new();
            // Local to this received payload, including claims and retries. Never serialized.
            internal int DoorDiagnosticLogged;
        }

        internal sealed class LevelGraphNodeSync
        {
            public string Uid { get; set; } = string.Empty;
            public string? ParentUid { get; set; }
            public string? SubTeleportUid { get; set; }
            public bool IsZRoot { get; set; }
            public string RType { get; set; } = string.Empty;
            public int Group { get; set; }
            public int Id { get; set; }
            public int Flags { get; set; }
            public string? ForcedTemplateId { get; set; }
            public string? ExitLevel { get; set; }
            public string? ExitName { get; set; }
            public int? ExitColor { get; set; }
            public int ChildPriority { get; set; }
            public int X { get; set; }
            public int Y { get; set; }
            public int SpawnDistance { get; set; }
            public double FillerWeight { get; set; }
            public int? ParentLinkConstraint { get; set; }
            public List<string>? ChildrenUids { get; set; }
            public List<string>? ZChildrenUids { get; set; }
            public List<int>? Npcs { get; set; }
            public List<LevelGraphZLinkSync>? ZLinks { get; set; }
            public LevelGraphGenDataSync? GenData { get; set; }
        }

        internal sealed class LevelGraphZLinkSync
        {
            public int Id { get; set; }
            public string DestUid { get; set; } = string.Empty;
            public string? DoorId { get; set; }
            public int? ContentClue { get; set; }
        }

        internal sealed class LevelGraphGenDataSync
        {
            // All 23 native RoomGenData fields. Each one decides layout, loot, doors or fixtures,
            // so the client takes every one of them from the host. Twin Cells pairs are
            // same-build only; an absent field reads back as null, so unset fields cost nothing.
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SpecificBiome { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? ZDoorLock { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? ForcePauseTimer { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? ShouldBeFlipped { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? GenSubTeleportTo { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LevelGraphZDoorTypeSync? ZDoorType { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? AltarItemGroup { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? BrLegendaryMultiTreasure { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Broken { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Cells { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? DoorCost { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? DoorCurse { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? FlaskRefill { get; set; }
            // MerchantType raw index; its five constructors take no parameters.
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ForcedMerchantType { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? IsCliffPath { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ItemInWall { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ItemLevelBonus { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? KillsMultiTreasure { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Locked { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? MaxPerks { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? Mins { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? NoHealingShop { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? TimedMultiTreasure { get; set; }
        }

        internal sealed class LevelGraphZDoorTypeSync
        {
            public int RawIndex { get; set; }
            public int? IntParam0 { get; set; }
            public double? DoubleParam0 { get; set; }
        }

        internal static void ReceiveLevelGraph(NetNode sender, string payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return;
            if (payload.Length > MaxRemoteLevelGraphPayloadChars)
            {
                _log?.Warning("[NetMod] Rejected oversized level graph payload ({Length} chars)", payload.Length);
                return;
            }

            try
            {
                var graph = JsonSerializer.Deserialize<LevelGraphSync>(payload);
                if (graph == null || string.IsNullOrWhiteSpace(graph.LevelId))
                    return;
                if (graph.LevelId.Length > 128 || graph.Nodes == null || graph.Nodes.Count == 0 || graph.Nodes.Count > MaxRemoteLevelGraphNodes)
                {
                    _log?.Warning(
                        "[NetMod] Rejected invalid level graph level={LevelId} nodes={Count}",
                        graph.LevelId,
                        graph.Nodes?.Count ?? -1);
                    return;
                }

                graph.ReceivedAtTick = Environment.TickCount64;
                if (!TryPublishReceivedGraph(sender, graph, out var ignoredMessage, out var watermark))
                {
                    if (ignoredMessage != null)
                        _log?.Debug(ignoredMessage, graph.Seq, watermark, graph.LevelId);
                    return;
                }

                _log?.Information(
                    "[NetMod] Received level graph for {LevelId} ({Count} nodes, seq={Seq})",
                    graph.LevelId,
                    graph.Nodes.Count,
                    graph.Seq);

                // Lobby auto-start waits on HasPendingRemoteLevelGraph; re-arm if seed/exec
                // already arrived before this LGRAPH.
                LobbySession.NotifyClientLaunchPrerequisiteProgress();

                var reason = LevelReloadReason.GraphUpdated;
                // Graph and boss-rune packets can arrive in either order. Fold a pending boss-rune
                // change into the same coalesced reload so only one reloadAfterBossRuneModif runs.
                if (HasPendingBossRuneReloadForLevel(graph.LevelId))
                    reason |= LevelReloadReason.BossRuneChanged;
                ScheduleLevelReload(sender, graph.LevelId, reason, payload);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to parse level graph sync: {Message}", ex.Message);
            }
        }

        private static bool TryPublishReceivedGraph(NetNode sender, LevelGraphSync graph, out string? ignoredMessage, out long watermark)
        {
            ignoredMessage = null;
            watermark = 0;
            lock (_levelGraphLock)
            {
                // Parsing may have crossed a disconnect and transient cache reset.
                if (sender.IsSupersededNetworkSession() || graph.Seq <= _restartGraphFloor || (graph.LevelId == RestartLevel && sender.RestartPending))
                    return false;
                var staged = _stagedLevelSeeds.GetValueOrDefault(graph.LevelId);
                // Older cached payloads have no embedded version. Their FIFO seed precedes the graph.
                var seed = graph.GenerationSeed ?? staged;
                _newestGraph = Math.Max(_newestGraph, graph.Seq);
                _newestSeed = Math.Max(_newestSeed, seed?.Seq ?? -1);
                var previous = _remoteLevelGraphs.GetValueOrDefault(graph.LevelId);
                if (seed != null && (seed.Seq <= _restartSeedFloor || !double.IsFinite(seed.Seed) ||
                    (staged?.Seq == seed.Seq && staged.Seed != seed.Seed) ||
                    (previous?.GenerationSeed?.Seq == seed.Seq && previous.GenerationSeed.Seed != seed.Seed) ||
                    seed.Seq < _lastAppliedLevelSeedSequenceByLevelId.GetValueOrDefault(graph.LevelId) ||
                    seed.Seq < previous?.GenerationSeed?.Seq))
                    return false;
                if (graph.Seq > 0)
                {
                    if (_lastAppliedLevelGraphSequenceByLevelId.TryGetValue(graph.LevelId, out var appliedSeq) &&
                        graph.Seq <= appliedSeq)
                    {
                        ignoredMessage = "[NetMod] Ignored already-applied level graph seq={Seq} applied={Applied} level={LevelId}";
                        watermark = appliedSeq;
                        return false;
                    }
                    if (_lastReceivedLevelGraphSequenceByLevelId.TryGetValue(graph.LevelId, out var lastSeq) &&
                        (graph.Seq < lastSeq || (graph.Seq == lastSeq &&
                            (seed == null || (previous?.Seq == lastSeq && previous.GenerationSeed != null)))))
                    {
                        ignoredMessage = "[NetMod] Ignored stale level graph seq={Seq} last={Last} level={LevelId}";
                        watermark = lastSeq;
                        return false;
                    }

                    _lastReceivedLevelGraphSequenceByLevelId[graph.LevelId] = graph.Seq;
                }

                if (seed == null)
                {
                    // An orphan advances the watermark but cannot displace a complete pair.
                    if (!_remoteLevelGraphs.ContainsKey(graph.LevelId))
                    {
                        _remoteLevelGraphs[graph.LevelId] = graph;
                        TrimRemoteLevelGraphCacheLocked();
                    }
                    return false;
                }

                if (staged != null && staged.Seq <= seed.Seq)
                    _stagedLevelSeeds.Remove(graph.LevelId);
                _lastReceivedLevelSeedSequenceByLevelId[graph.LevelId] = Math.Max(seed.Seq,
                    _lastReceivedLevelSeedSequenceByLevelId.GetValueOrDefault(graph.LevelId));
                PublishLevelPairLocked(graph.LevelId, seed, graph);
                return true;
            }
        }

        /// <summary>
        /// The received graph is the ONLY way a client can reproduce the host's procedural layout;
        /// the run seed alone does not determine it. Expiring it on a wall-clock TTL (it used to be
        /// 60s, and the expiry also ran from inside the wait loop) silently converted "the client
        /// took a while to reach LevelGen" into "the client generated an unrelated map with
        /// different rooms, passages and exits" - the mid-run-join and slow-client desync.
        ///
        /// Cache pressure is bounded by count (LRU) only. Entries are consumed on apply,
        /// replaced per level generation and cleared at run and connection boundaries.
        /// </summary>
        private static void PublishLevelPairLocked(string levelId, RemoteLevelSeedSync seed, LevelGraphSync graph)
        {
            graph.GenerationSeed = seed;
            _remoteLevelGraphs[levelId] = graph;
            _remoteLevelSeedsByLevelId[levelId] = seed;
            TrimRemoteLevelGraphCacheLocked();
            Monitor.PulseAll(_levelGraphLock);
        }

        internal static void PinWorldLevelPair(string levelId, RemoteLevelSeedSync seed, LevelGraphSync graph)
        {
            // A host snapshot may cross the next seed hook. The graph owns its original seed.
            seed = graph.GenerationSeed ?? seed;
            lock (_levelGraphLock)
            {
                // The route hook can repin the same immutable snapshot just before graph binding.
                if (_claimedLevelGraphs.TryGetValue(ClaimKey(levelId), out var claim) && claim.Seq == graph.Seq &&
                    claim.GenerationSeed?.Seq == seed.Seq && claim.GenerationSeed.Seed == seed.Seed)
                    return;
                PublishLevelPairLocked(levelId, seed, graph);
            }
        }

        private static void TrimRemoteLevelGraphCacheLocked()
        {
            while (_remoteLevelGraphs.Count > MaxCachedRemoteLevelGraphs)
            {
                string? oldestKey = null;
                long oldestTick = long.MaxValue;
                foreach (var pair in _remoteLevelGraphs)
                {
                    var tick = pair.Value?.ReceivedAtTick ?? 0;
                    if (oldestKey == null || tick < oldestTick)
                    {
                        oldestKey = pair.Key;
                        oldestTick = tick;
                    }
                }

                if (oldestKey == null)
                    break;
                _remoteLevelGraphs.Remove(oldestKey);
                _claimedLevelGraphs.Remove((oldestKey, null));
                _remoteLevelSeedsByLevelId.Remove(oldestKey);
            }
            TrimReceivedGraphSequencesLocked();
        }

        private static void TrimReceivedGraphSequencesLocked(string? current = null)
        {
            // Read only managed state on the transport thread. The active load can
            // already have consumed its pair or received a newer, seedless graph.
            current ??= LobbySession.NetRef?.RestartPending == true ? RestartLevel : ModEntry.Instance?.levelId;
            foreach (string key in _lastReceivedLevelGraphSequenceByLevelId.Keys)
                if (key != current && !_remoteLevelGraphs.ContainsKey(key))
                    _lastReceivedLevelGraphSequenceByLevelId.Remove(key);
            TrimReceivedSeedSequencesLocked(current);
        }

        private static void TrimReceivedSeedSequencesLocked(string? current)
        {
            // LSEED keys the same fence by a host-chosen LevelId. Keep it for every staged or cached level
            // and the restart level (claim watermark); an applied seed stays fenced by the applied map.
            foreach (string key in _lastReceivedLevelSeedSequenceByLevelId.Keys)
                if (key != current && key != RestartLevel && !_remoteLevelGraphs.ContainsKey(key) &&
                    !_stagedLevelSeeds.ContainsKey(key) && !_remoteLevelSeedsByLevelId.ContainsKey(key))
                    _lastReceivedLevelSeedSequenceByLevelId.Remove(key);
        }

        internal static bool HasPendingRemoteLevelGraph(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            lock (_levelGraphLock)
            {
                return TryGetLevelPairGraphLocked(levelId, out _);
            }
        }

        private static bool HasRemoteLevelGraphCached(string levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            lock (_levelGraphLock)
            {
                return TryGetLevelPairGraphLocked(levelId, out _);
            }
        }

        public static void SendLevelGraph(string levelId, RoomNode? root, LevelStruct? graph, Rand? rng, NetNode? net)
        {
            if (net == null || !net.IsAlive)
            {
                _log?.Information("[NetMod] Skip level graph send for {LevelId}: net unavailable", levelId);
                return;
            }
            if (!net.PairWorldOpen) return;

            if (graph == null || string.IsNullOrWhiteSpace(levelId))
            {
                _log?.Warning("[NetMod] Skip level graph send: invalid graph/levelId (level={LevelId})", levelId);
                return;
            }

            try
            {
                var sync = CaptureLevelGraph(levelId, graph);
                if (sync == null)
                {
                    _log?.Warning("[NetMod] CaptureLevelGraph returned null for {LevelId} (allLen={AllLen})", levelId, graph.all?.length ?? -1);
                    return;
                }

                if (sync.Nodes.Count == 0)
                {
                    _log?.Warning("[NetMod] Captured empty level graph for {LevelId} (allLen={AllLen})", levelId, graph.all?.length ?? -1);
                    return;
                }

                try
                {
                    sync.RootUid = root?.uid?.ToString();
                }
                catch
                {
                }

                try
                {
                    if (rng != null)
                        sync.PostGraphRandSeed = rng.seed;
                }
                catch
                {
                }

                sync.Seq = Interlocked.Increment(ref _nextLevelGraphSequence);
                sync.GenerationSeed = net.GetLevelGraphSeed(levelId);
                var json = JsonSerializer.Serialize(sync);
                net.SendLevelGraph(levelId, json, sync.Seq, sync.PostGraphRandSeed);
                _log?.Information("[NetNode] Sent level graph for {LevelId} ({Count} nodes, seq={Seq}, postRand={PostRand})",
                    levelId,
                    sync.Nodes.Count,
                    sync.Seq,
                    sync.PostGraphRandSeed.HasValue ? sync.PostGraphRandSeed.Value.ToString(CultureInfo.InvariantCulture) : "n/a");
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to send level graph for {LevelId}: {Message}", levelId, ex.Message);
            }
        }

        public static bool TryApplyRemoteLevelGraph(string levelId, LevelStruct? graph, Rand? rng, int timeoutMs, out RoomNode? appliedRoot, out string reason)
        {
            reason = string.Empty;
            appliedRoot = null;
            if (graph == null || string.IsNullOrWhiteSpace(levelId))
            {
                reason = "invalid arguments";
                return false;
            }

            if (!TryWaitGetRemoteLevelGraph(levelId, timeoutMs, out var remoteGraph))
            {
                reason = "remote graph not received";
                return false;
            }

            if (remoteGraph == null || remoteGraph.Nodes == null || remoteGraph.Nodes.Count == 0)
            {
                reason = "remote graph payload empty";
                return false;
            }

            var applied = GraphImport.TryApply(graph, remoteGraph, rng, out appliedRoot, out reason);

            if (applied && remoteGraph.Seq > 0)
            {
                lock (_levelGraphLock)
                {
                    _lastAppliedLevelGraphSequenceByLevelId[levelId] = Math.Max(remoteGraph.Seq,
                        _lastAppliedLevelGraphSequenceByLevelId.GetValueOrDefault(levelId));
                }
            }

            // Only consume a graph after it was successfully bound. If application failed
            // because the local LevelStruct was still being replaced, keep the authoritative
            // payload cached: the already-scheduled in-level reload can retry it and a repeated
            // host cache response with the same sequence does not have to be accepted again.
            if (!applied)
                return false;

            ConsumeRemoteLevelGraph(levelId, remoteGraph);

            // FTL / HL cast correlation: pair with host "Sent level graph" and client combat/restart logs.
            // Repro surface: client PrisonStart (or any level) with remote graph, host_restart, then dive/combat.
            try
            {
                var rootUid = remoteGraph.RootUid ?? "?";
                try
                {
                    if (appliedRoot != null)
                        rootUid = appliedRoot.uid?.ToString() ?? rootUid;
                }
                catch
                {
                }

                _log?.Information(
                    "[NetMod] Remote level graph applied (FTL correlation) levelId={LevelId} nodes={Count} rootUid={RootUid} postRandSeed={PostRand} postRandApplied={PostRandApplied}",
                    levelId,
                    remoteGraph.Nodes.Count,
                    rootUid,
                    remoteGraph.PostGraphRandSeed.HasValue
                        ? remoteGraph.PostGraphRandSeed.Value.ToString(CultureInfo.InvariantCulture)
                        : "n/a",
                    rng != null && remoteGraph.PostGraphRandSeed.HasValue);
            }
            catch
            {
            }

            return true;
        }

        private static bool TryWaitGetRemoteLevelGraph(string levelId, int timeoutMs, out LevelGraphSync? graph)
        {
            graph = null;
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            var connection = LobbySession.NetRef;
            var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
            var nextRequestAt = 0L;

            while (true)
            {
                var now = Environment.TickCount64;
                lock (_levelGraphLock)
                {
                    if (!ReferenceEquals(connection, LobbySession.NetRef) || connection?.RestartPending == true) return false;
                    if (TryGetLevelPairGraphLocked(levelId, out var found))
                    {
                        graph = found;
                        return true;
                    }
                }

                var remaining = deadline - now;
                if (timeoutMs <= 0 || remaining <= 0)
                    return false;

                // Reliable delivery can still be interrupted by a reconnect, a transition race or
                // a host send that happened just before this client finished switching levels.
                // Request the cached authoritative graph periodically instead of ever silently
                // committing a locally generated layout.
                if (now >= nextRequestAt)
                {
                    try { LobbySession.NetRef?.RequestLevelGraph(levelId); } catch { }
                    nextRequestAt = now + 1000;
                }

                lock (_levelGraphLock)
                {
                    if (!ReferenceEquals(connection, LobbySession.NetRef) || connection?.RestartPending == true) return false;
                    if (TryGetLevelPairGraphLocked(levelId, out var found))
                    {
                        graph = found;
                        return true;
                    }

                    Monitor.Wait(_levelGraphLock, (int)Math.Min(Math.Max(1, remaining), 250));
                }
            }
        }

        private static bool TryGetLevelPairGraphLocked(string levelId, out LevelGraphSync? graph)
        {
            return _claimedLevelGraphs.TryGetValue(ClaimKey(levelId), out graph) ||
                (_remoteLevelGraphs.TryGetValue(levelId, out graph) && graph.GenerationSeed != null);
        }

        private static void ConsumeRemoteLevelGraph(string levelId, LevelGraphSync applied)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            lock (_levelGraphLock)
            {
                if (_claimedLevelGraphs.GetValueOrDefault(ClaimKey(levelId)) == applied)
                    _claimedLevelGraphs.Remove(ClaimKey(levelId));
                if (_remoteLevelGraphs.GetValueOrDefault(levelId) == applied)
                {
                    _remoteLevelGraphs.Remove(levelId);
                    _remoteLevelSeedsByLevelId.Remove(levelId);
                    TrimReceivedGraphSequencesLocked();
                }
            }
        }

        private static void ClearRemoteRoomAuthorityLocked()
        {
            PendingChallenge = null;
            _stagedLevelSeeds.Clear();
            _claimedLevelGraphs.Clear();
            _remoteLevelSeedsByLevelId.Clear();
            _remoteLevelGraphs.Clear();
            Monitor.PulseAll(_levelGraphLock);
        }

        internal static void ClearRemoteRoomAuthority(NetNode sender)
        {
            lock (_levelGraphLock)
                if (ReferenceEquals(LobbySession.NetRef, sender) && !sender.IsSupersededNetworkSession())
                    ClearRemoteRoomAuthorityLocked();
        }

        internal static void ResetGeneratedLevelSyncForRestart()
        {
            lock (_levelGraphLock)
                ClearRemoteRoomAuthorityLocked();
            ResetLevelReloadState();
            ClearPendingBossRuneReloadState();
        }

        internal static void ResetTransientNetworkState()
        {
            ClearSessionWorldState();
            ClearRemoteSerializerState(restoreLocal: true, "transient_network_reset");
        }

        internal static void ClearSessionWorldState()
        {
            CancelSameRunRestart();
            lock (_levelGraphLock)
            {
                ClearRemoteRoomAuthorityLocked();
                _restartSeedFloor = _newestSeed = -1;
                _lastReceivedLevelSeedSequenceByLevelId.Clear();
                _lastAppliedLevelSeedSequenceByLevelId.Clear();
                _restartGraphFloor = _newestGraph = -1;
                _bossRushFloor = (-1, -1);
                _lastReceivedLevelGraphSequenceByLevelId.Clear();
                _lastAppliedLevelGraphSequenceByLevelId.Clear();
            }
            Interlocked.Exchange(ref _nextLevelGraphSequence, 0);

            ResetLevelReloadState();
            ClearPendingBossRuneReloadState();
        }
    }
}
