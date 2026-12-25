// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
namespace TwinCells.Restart;

internal enum RestartPhase { Idle, Collecting, Claimed, Loading, Committed, Failed }
internal enum RestartResult { Accepted, Duplicate, Rejected, Failed }

// One instance per client connection. The NetNode serializes ingress, claims and receipts under
// the same lock. Native calls happen after the transition and carry its connection and generation.
internal sealed class RestartMachine<TGraph> where TGraph : class
{
    internal const long CollectionMs = 10_000;
    internal const long RequestMs = 1_000;
    // Load through the first initialized hero. The opening itself can wait for input forever.
    // A joining seat uses the same budget while this world replaces the previous one.
    internal const long ClaimToLiveMs = 60_000;

    internal RestartPhase Phase { get; private set; }
    internal long Generation { get; private set; }
    internal bool HasBegin { get; private set; }
    internal int RunSeed { get; private set; }
    internal long SeedFloor { get; private set; }
    internal long GraphFloor { get; private set; }
    internal long SeedSequence { get; private set; }
    internal double Rng { get; private set; }
    internal long GraphSequence { get; private set; }
    internal TGraph? Graph { get; private set; }
    internal bool SeedApplied { get; private set; }
    internal bool GraphApplied { get; private set; }
    internal string Failure { get; private set; } = "";
    internal RestartPhase FailedPhase { get; private set; }
    internal bool BlocksOrdinary => !_closed && Phase is RestartPhase.Collecting or RestartPhase.Claimed
        or RestartPhase.Loading or RestartPhase.Failed;
    internal bool CanReportWorldReady => !_closed && _baselineSeen && Phase is RestartPhase.Idle or RestartPhase.Committed;

    private string _graphPayload = "";
    private bool _closed;
    private bool _baselineSeen;
    private long _startedAt;
    private long _lastRequestAt;
    private long _seedFence;
    private long _graphFence;

    internal RestartResult Receive(RestartPacket packet, TGraph? parsedGraph, long nowMs)
    {
        if (_closed) return RestartResult.Rejected;
        var priorPhase = Phase;
        CheckDeadline(nowMs);
        if (Phase == RestartPhase.Failed)
            return priorPhase == Phase ? RestartResult.Rejected : RestartResult.Failed;

        if (packet.Kind == RestartKind.Baseline)
        {
            if (_baselineSeen)
                return Phase is RestartPhase.Idle or RestartPhase.Committed && packet.Generation == Generation &&
                    packet.SeedFloor == SeedFloor && packet.GraphFloor == GraphFloor
                    ? RestartResult.Duplicate : RestartResult.Rejected;
            if (Phase != RestartPhase.Idle) return RestartResult.Rejected;
            _baselineSeen = true;
            Generation = packet.Generation;
            SeedFloor = _seedFence = packet.SeedFloor;
            GraphFloor = _graphFence = packet.GraphFloor;
            return RestartResult.Accepted;
        }

        if (packet.Kind is RestartKind.SeedRequest or RestartKind.GraphRequest) return RestartResult.Rejected;
        var admission = AdmitGeneration(packet.Generation, nowMs);
        if (admission != RestartResult.Accepted) return admission;

        switch (packet.Kind)
        {
            case RestartKind.Fail:
                Fail(Generation, packet.Payload);
                return RestartResult.Failed;

            case RestartKind.Begin:
                if (HasBegin)
                    return RunSeed == packet.RunSeed && SeedFloor == packet.SeedFloor && GraphFloor == packet.GraphFloor
                        ? RestartResult.Duplicate : RejectConflict("conflicting-begin");
                if (packet.SeedFloor < _seedFence || packet.GraphFloor < _graphFence)
                    return RejectConflict("regressed-floor");
                HasBegin = true;
                RunSeed = packet.RunSeed;
                SeedFloor = packet.SeedFloor;
                GraphFloor = packet.GraphFloor;
                break;

            case RestartKind.Seed:
                if (SeedSequence > 0)
                    return SeedSequence == packet.Sequence && Rng == packet.Rng
                        ? RestartResult.Duplicate : RejectConflict("conflicting-seed");
                SeedSequence = packet.Sequence;
                Rng = packet.Rng;
                break;

            case RestartKind.Graph:
                if (GraphSequence > 0)
                    return GraphSequence == packet.Sequence && _graphPayload == packet.Payload
                        ? RestartResult.Duplicate : RejectConflict("conflicting-graph");
                if (parsedGraph == null) return RejectConflict("invalid-graph");
                Graph = parsedGraph;
                GraphSequence = packet.Sequence;
                _graphPayload = packet.Payload;
                break;

            default:
                return RestartResult.Rejected;
        }

        if (HasBegin && ((SeedSequence != 0 && SeedSequence <= SeedFloor) ||
            (GraphSequence != 0 && GraphSequence <= GraphFloor))) return RejectConflict("sequence-at-floor");
        return RestartResult.Accepted;
    }

    // Ingress reserves a graph-first restart under the connection lock, parses the managed
    // DTO outside it and then submits the packet. Ordinary launch cannot race that parse.
    internal RestartResult ObserveGraphHeader(long generation, long nowMs)
    {
        if (_closed) return RestartResult.Rejected;
        var previous = Phase;
        CheckDeadline(nowMs);
        if (Phase == RestartPhase.Failed)
            return previous == Phase ? RestartResult.Rejected : RestartResult.Failed;
        return AdmitGeneration(generation, nowMs);
    }

    private RestartResult AdmitGeneration(long generation, long nowMs)
    {
        if (!_baselineSeen || generation <= 0 || generation < Generation) return RestartResult.Rejected;
        if (generation == Generation && Phase == RestartPhase.Idle) return RestartResult.Rejected;

        if (generation > Generation)
        {
            if (BlocksOrdinary) return RejectConflict("overlapping-generation");
            Generation = generation;
            Phase = RestartPhase.Collecting;
            HasBegin = SeedApplied = GraphApplied = false;
            RunSeed = 0;
            Rng = 0;
            SeedSequence = GraphSequence = 0;
            Graph = null;
            _graphPayload = "";
            _startedAt = _lastRequestAt = nowMs;
        }

        return RestartResult.Accepted;
    }

    internal bool TryClaim(long nowMs, long priorSeedWatermark, long priorGraphWatermark, bool worldCanRestart)
    {
        CheckDeadline(nowMs);
        if (_closed || Phase != RestartPhase.Collecting || !HasBegin || SeedSequence == 0 || Graph == null)
            return false;
        if (SeedSequence <= priorSeedWatermark || GraphSequence <= priorGraphWatermark)
        {
            Fail(Generation, "sequence-at-watermark");
            return false;
        }
        if (!worldCanRestart) return false;
        Phase = RestartPhase.Claimed;
        _startedAt = nowMs;
        return true;
    }

    internal bool StartLoading(long g, long nowMs)
    {
        CheckDeadline(nowMs);
        if (_closed || Generation != g || Phase != RestartPhase.Claimed) return false;
        Phase = RestartPhase.Loading;
        return true;
    }

    internal bool RecordSeed(long g, long seq, long nowMs)
    {
        CheckDeadline(nowMs);
        if (_closed || Generation != g || Phase != RestartPhase.Loading || SeedSequence != seq || SeedApplied)
            return false;
        SeedApplied = true;
        return true;
    }

    internal bool RecordGraph(long g, long seq, long nowMs)
    {
        CheckDeadline(nowMs);
        if (_closed || Generation != g || Phase != RestartPhase.Loading || GraphSequence != seq || GraphApplied)
            return false;
        GraphApplied = true;
        return true;
    }

    internal bool TryCommit(long g, bool newWorldReady, long nowMs)
    {
        CheckDeadline(nowMs);
        if (_closed || Generation != g || Phase != RestartPhase.Loading || !SeedApplied || !GraphApplied ||
            !newWorldReady) return false;
        Phase = RestartPhase.Committed;
        _seedFence = SeedSequence;
        _graphFence = GraphSequence;
        Graph = null;
        return true;
    }

    internal void CheckDeadline(long nowMs)
    {
        if (_closed) return;
        if (Phase == RestartPhase.Collecting && nowMs - _startedAt >= CollectionMs)
            Fail(Generation, "collect-timeout");
        else if (Phase is RestartPhase.Claimed or RestartPhase.Loading && nowMs - _startedAt >= ClaimToLiveMs)
            Fail(Generation, "live-timeout");
    }

    internal void DueRequests(long nowMs, out bool seed, out bool graph)
    {
        seed = graph = false;
        CheckDeadline(nowMs);
        if (_closed || Phase != RestartPhase.Collecting || nowMs - _lastRequestAt < RequestMs) return;
        _lastRequestAt = nowMs;
        seed = SeedSequence == 0;
        graph = GraphSequence == 0;
        // Each response repeats begin. If only begin is missing, request one component.
        if (!HasBegin && !seed && !graph) seed = true;
    }

    private RestartResult RejectConflict(string reason)
    {
        if (Phase == RestartPhase.Committed) return RestartResult.Rejected;
        Fail(Generation, reason);
        return RestartResult.Failed;
    }

    internal void Fail(long g, string reason)
    {
        if (_closed || g != Generation || Phase is RestartPhase.Idle or RestartPhase.Failed) return;
        FailedPhase = Phase;
        Phase = RestartPhase.Failed;
        Failure = reason;
        Graph = null;
        _graphPayload = "";
    }

    internal bool TryCloseOrdinary(long generation)
    {
        if (_closed || Generation != generation || BlocksOrdinary) return false;
        Close();
        return true;
    }

    internal void Close()
    {
        if (BlocksOrdinary) Fail(Generation, "disconnected");
        _closed = true;
        Graph = null;
        _graphPayload = "";
    }
}
