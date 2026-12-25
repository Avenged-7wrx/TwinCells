using System;
using System.Collections.Generic;
using dc.level;

namespace DeadCellsMultiplayerMod;

internal partial class GameDataSync
{
    internal const int OrdinarySeedWaitMs = 15000;
    internal enum PairStatus { Waiting, Ready, Cancelled, Expired }

    // Owned by one main-thread continuation. Never hold a native RNG or consume the
    // pair here. The real generator claims it in its own (possibly nested) load.
    internal sealed class LevelPairWait(NetNode owner, string level, long start, long sequence = 0)
    {
        internal readonly string Level = level;
        internal readonly long Sequence = sequence;
        internal long Deadline = start + OrdinarySeedWaitMs;
        internal long NextRequest;
        private bool graphWindow;
        internal double GeneratorSeed;
        internal LevelGraphSync? Local;
        internal PairStatus Result;
        // A whole room cut or restart can occur between two menu/cinematic ticks.
        // Read only the published generations, never take RestartSync under the graph lock.
        private readonly (int Run, long Admission, long Restart) scope = owner.LevelPairScope;
        internal bool Current => owner.IsLiveClientOwner() && !owner.RestartPending &&
            scope == owner.LevelPairScope && (Sequence == 0 || scope.Run <= Sequence);

        internal PairStatus Poll(long now)
        {
            lock (_levelGraphLock)
            {
                if (!Current) return PairStatus.Cancelled;
                if (TryGetLevelPairGraphLocked(Level, out _)) return PairStatus.Ready;
                if (!graphWindow && _stagedLevelSeeds.ContainsKey(Level))
                {
                    graphWindow = true;
                    Deadline = now + OrdinaryGraphWaitMs;
                }
            }

            if (now >= Deadline) return PairStatus.Expired;
            if (now >= NextRequest)
            {
                NextRequest = now + 1000;
                try
                {
                    owner.RequestLevelSeed(Level);
                    owner.RequestLevelGraph(Level);
                }
                catch { } // A failed send is retried on the next request tick.
            }
            return PairStatus.Waiting;
        }
    }

    // Game.genSecretLevel runs inside loadMainLevel. It has to return a real map
    // to the portal constructor, with no delayer callback of its own. If a pair
    // arrives during generateGraph, import it normally. Otherwise keep only a
    // managed snapshot. A transition cannot enter it until the host confirms
    // the generator seed, ordered graph, doors, exits and final RNG exactly.
    internal static volatile LevelPairWait? PendingChallenge;

    internal static bool BeginLateChallenge(NetNode net, string level, double seed)
    {
        if (level != "Challenge" || _currentGraphLoad is not { LevelId: "Challenge" } load ||
            PendingChallenge != null || !net.IsLiveClientOwner() || net.RestartPending) return false;
        long now = Environment.TickCount64;
        load.Challenge = new LevelPairWait(net, level, now) { GeneratorSeed = seed };
        load.Challenge.Poll(now);
        return true;
    }

    internal static bool DeferChallengeProof(LevelPairWait wait, LevelStruct? graph, RoomNode? root, double postSeed)
    {
        if (graph == null || root == null) return false;
        try
        {
            var local = CaptureLevelGraph(wait.Level, graph);
            if (local == null || local.Nodes.Count == 0 || local.Nodes.Count != graph.all.length) return false;
            local.RootUid = root.uid.ToString();
            local.PostGraphRandSeed = postSeed;
            lock (_levelGraphLock)
            {
                if (!wait.Current || PendingChallenge != null) return false;
                wait.Local = local;
                PendingChallenge = wait;
            }
            return true;
        }
        catch (Exception ex)
        {
            _log?.Warning(ex, "[NetMod][LevelSync] Unable to capture pending Challenge");
            return false;
        }
    }

    internal static void TickChallengeProof(LevelPairWait wait, NetNode? connection)
    {
        var result = wait.Poll(Environment.TickCount64);
        if (result == PairStatus.Waiting) return;
        bool mismatch = false;
        lock (_levelGraphLock)
        {
            if (PendingChallenge != wait) return;
            if (!wait.Current || connection != LobbySession.NetRef) result = PairStatus.Cancelled;
            if (result == PairStatus.Ready)
            {
                if (!_remoteLevelGraphs.TryGetValue(wait.Level, out var host) || host.GenerationSeed == null)
                    return;
                try
                {
                    mismatch = host.GenerationSeed.Seed != wait.GeneratorSeed ||
                        FirstLevelGraphDifference(host, wait.Local!) != null;
                }
                catch { mismatch = true; }
                if (mismatch) result = PairStatus.Cancelled;
                else
                {
                    if (host.GenerationSeed.Seq > 0) _lastAppliedLevelSeedSequenceByLevelId[wait.Level] = host.GenerationSeed.Seq;
                    if (host.Seq > 0)
                        _lastAppliedLevelGraphSequenceByLevelId[wait.Level] = Math.Max(host.Seq,
                            _lastAppliedLevelGraphSequenceByLevelId.GetValueOrDefault(wait.Level));
                    ConsumeRemoteLevelGraph(wait.Level, host);
                }
            }
            wait.Result = result;
            PendingChallenge = null;
        }
        if (result == PairStatus.Expired) AbortMissingLevelPair(connection!, wait.Level);
        else if (mismatch && wait.Current)
            LobbySession.AbortClientWorldSync("level graph unavailable: Challenge (host graph differs)", connection);
    }

    internal static void AbortMissingLevelPair(NetNode owner, string levelId)
    {
        if (!owner.IsLiveClientOwner() || owner.RestartPending) return;
        _log?.Error(
            "[NetMod][LevelSync] authoritative seed/graph missing for {LevelId} (seed budget={SeedMs}ms, graph budget={GraphMs}ms)",
            levelId, OrdinarySeedWaitMs, OrdinaryGraphWaitMs);
        LobbySession.AbortClientWorldSync($"level seed timeout: {levelId}", owner);
    }
}
