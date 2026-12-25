using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using dc.level;
using TwinCells.Restart;
using Rand = dc.libs.Rand;

namespace DeadCellsMultiplayerMod
{
    internal partial class GameDataSync
    {
        private const string RestartLevel = RestartWire.Level;
        // The initial sentinel preserves legacy unsequenced payloads until a generation fence exists.
        private static long _restartSeedFloor = -1;
        private static long _restartGraphFloor = -1;

        internal static long LastIssuedGraphSequence => Interlocked.Read(ref _nextLevelGraphSequence);

        // Receive thread only. Keep the parsed managed graph with its transaction until native binding.
        internal static bool TryParseRestartGraph(RestartPacket packet, out LevelGraphSync? graph)
        {
            graph = null;
            var payload = packet.Payload;
            if (packet.Kind != RestartKind.Graph || payload.Length == 0 || payload.Length > MaxRemoteLevelGraphPayloadChars)
                return false;
            try
            {
                var candidate = JsonSerializer.Deserialize<LevelGraphSync>(payload);
                if (candidate == null || !RestartWire.ValidGraph(packet, candidate.Seq, candidate.LevelId,
                    candidate.Nodes?.Count ?? 0, candidate.PostGraphRandSeed))
                    return false;
                graph = candidate;
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        internal static void WakeOrdinaryWorldWaits()
        {
            lock (_levelGraphLock) Monitor.PulseAll(_levelGraphLock);
        }

        // Snapshot the boundary once on acceptance. Keep post-boundary traffic for other levels.
        internal static void FenceRestartCache(NetNode sender, long seedFloor, long graphFloor)
        {
            lock (_levelGraphLock)
            lock (LobbySession.NetworkOwnerLock)
            {
                if (!ReferenceEquals(LobbySession.NetRef, sender)) return;
                _restartSeedFloor = Math.Max(_restartSeedFloor, seedFloor);
                _restartGraphFloor = Math.Max(_restartGraphFloor, graphFloor);
                foreach (var key in new List<string>(_stagedLevelSeeds.Keys))
                    if (_stagedLevelSeeds[key].Seq <= _restartSeedFloor)
                        _stagedLevelSeeds.Remove(key);
                foreach (var key in _claimedLevelGraphs.Keys.ToArray())
                    if (BelowRestartFloor(_claimedLevelGraphs[key]))
                        _claimedLevelGraphs.Remove(key);
                foreach (var key in new List<string>(_remoteLevelGraphs.Keys))
                    if (BelowRestartFloor(_remoteLevelGraphs[key]))
                    {
                        _remoteLevelSeedsByLevelId.Remove(key);
                        _remoteLevelGraphs.Remove(key);
                    }
                ResetLevelReloadState();
                ClearPendingBossRuneReloadState();
            }
        }

        // Highest pair numbers of this session. The watermarks per level are trimmed.
        private static long _newestSeed = -1, _newestGraph = -1;
        private static (long Seed, long Graph) _bossRushFloor = (-1, -1);

        // Receive thread, in the order of the host's lines: every pair before this launch belongs to an earlier world.
        internal static void MarkBossRushLaunch(NetNode sender)
        {
            lock (_levelGraphLock)
                if (!sender.IsSupersededNetworkSession()) _bossRushFloor = (_newestSeed, _newestGraph);
        }

        // Not at the mark: the host can still take his launch back, and the old world goes on.
        internal static void FenceBossRush(NetNode net) => FenceRestartCache(net, _bossRushFloor.Seed, _bossRushFloor.Graph);

        private static bool BelowRestartFloor(LevelGraphSync graph) =>
            graph.Seq <= _restartGraphFloor || graph.GenerationSeed?.Seq <= _restartSeedFloor;

        // The caller holds RestartSync. These cache locks also serialize claim with ordinary ingress.
        internal static bool TryClaimRestart(NetNode net, long nowMs, bool worldCanRestart)
        {
            if (net.RestartBarrierPending || !net.StoryAllowsClientRestart()) return false;
            var restart = net.Restart;
            lock (_levelGraphLock)
            {
                var seedWatermark = Math.Max(
                    _lastReceivedLevelSeedSequenceByLevelId.GetValueOrDefault(RestartLevel),
                    _lastAppliedLevelSeedSequenceByLevelId.GetValueOrDefault(RestartLevel));
                var graphWatermark = Math.Max(
                    _lastReceivedLevelGraphSequenceByLevelId.GetValueOrDefault(RestartLevel),
                    _lastAppliedLevelGraphSequenceByLevelId.GetValueOrDefault(RestartLevel));
                if (!restart.TryClaim(nowMs, seedWatermark, graphWatermark, worldCanRestart))
                    return false;
                // Any ordinary PrisonStart cached before this pair is older by the claim rule.
                _remoteLevelSeedsByLevelId.Remove(RestartLevel);
                _remoteLevelGraphs.Remove(RestartLevel);
                _stagedLevelSeeds.Remove(RestartLevel);
                foreach (var key in _claimedLevelGraphs.Keys.ToArray())
                    if (key.LevelId == RestartLevel) _claimedLevelGraphs.Remove(key);
                _lastReceivedLevelSeedSequenceByLevelId[RestartLevel] = restart.SeedSequence;
                _lastReceivedLevelGraphSequenceByLevelId[RestartLevel] = restart.GraphSequence;
                TrimReceivedGraphSequencesLocked(RestartLevel);
                return true;
            }
        }

        // A handled restart never falls through to the ordinary 15/25 s waits, including after failure.
        internal static bool HandleRestartSeed(NetNode? net, string level, Rand rng)
        {
            if (net == null || !net.RestartPending || level != RestartLevel)
                return false;
            lock (net.RestartSync)
            {
                var restart = net.Restart;
                if (restart.Phase == RestartPhase.Collecting) return true; // Retiring ordinary load.
                if (restart.Phase != RestartPhase.Loading || rng == null)
                {
                    restart.Fail(restart.Generation, "seed-application");
                    return true;
                }
                try
                {
                    rng.seed = restart.Rng;
                    if (rng.seed != restart.Rng)
                    {
                        restart.Fail(restart.Generation, "seed-application");
                        return true;
                    }
                    if (restart.RecordSeed(restart.Generation, restart.SeedSequence, Environment.TickCount64))
                    {
                        lock (_levelGraphLock)
                            _lastAppliedLevelSeedSequenceByLevelId[level] = restart.SeedSequence;
                    }
                }
                catch (Exception)
                {
                    restart.Fail(restart.Generation, "seed-application");
                }
            }
            return true;
        }

        internal static bool HandleRestartGraph(NetNode? net, string level, LevelStruct? target, Rand rng, out RoomNode? root)
        {
            root = null;
            if (net == null || !net.RestartPending || level != RestartLevel)
                return false;
            LevelGraphSync? graph;
            long generation;
            lock (net.RestartSync)
            {
                var restart = net.Restart;
                generation = restart.Generation;
                graph = restart.Graph;
                if (restart.Phase == RestartPhase.Collecting) return true; // Retiring ordinary load.
                if (restart.Phase != RestartPhase.Loading || !restart.SeedApplied || graph == null ||
                    graph.PostGraphRandSeed == null || target == null || rng == null)
                {
                    restart.Fail(generation, "graph-application");
                    return true;
                }
            }

            // Native room creation may take appreciable time. Do not hold the transport mailbox lock.
            bool applied = GraphImport.TryApply(target, graph, rng, out root, out _);
            lock (net.RestartSync)
            {
                var restart = net.Restart;
                if (!applied)
                    restart.Fail(generation, "graph-application");
                else if (restart.RecordGraph(generation, graph.Seq, Environment.TickCount64))
                {
                    lock (_levelGraphLock)
                        _lastAppliedLevelGraphSequenceByLevelId[level] = graph.Seq;
                }
            }
            return true;
        }
    }
}

