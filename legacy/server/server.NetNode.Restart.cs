using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Network;
using DeadCellsMultiplayerMod.PortableCore;
using TwinCells.Restart;

public sealed partial class NetNode
{
    // The receiver and the game thread share managed data only. A replacement NetNode owns
    // a different reducer, gate and generation space, even when the transport reuses a slot.
    internal readonly object RestartSync = new();
    internal readonly RestartMachine<GameDataSync.LevelGraphSync> Restart = new();
    private int _restartPending;
    private int _restartRejects;
    private int _clientBaselineReceived;
    private sealed record PendingWorldReady(long Generation, int Sequence)
    {
        internal readonly TaskCompletionSource<bool> Receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private PendingWorldReady? _pendingWorldReady;
    internal bool RestartPending => Volatile.Read(ref _restartPending) != 0;
    internal void ClearRestartPending()
    {
        // Client callers hold RestartSync. BEGIN alone cannot label an outgoing pose as live.
        if (_role == NetRole.Client && Restart.Phase == RestartPhase.Committed)
            Volatile.Write(ref _pairedPositionGeneration, Restart.Generation);
        Volatile.Write(ref _restartPending, 0);
    }

    private sealed class HostRestart(long generation, int runSeed, long seedFloor, long graphFloor, HashSet<object> peers)
    {
        internal readonly long Generation = generation;
        internal readonly long SeedFloor = seedFloor;
        internal readonly long GraphFloor = graphFloor;
        internal readonly string Begin = RestartWire.Begin(generation, runSeed, seedFloor, graphFloor);
        internal readonly HashSet<object> Peers = peers;
        internal readonly TaskCompletionSource<bool> Live = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? Seed;
        internal string? Graph;
        internal string? Failure;
        internal string? ReplaySeed;
        internal string? ReplayGraph;
        internal string? NextOrdinarySeed;
        internal long LastOrdinaryGraphSequence;
        internal long SeedSequence;
        internal long GraphSequence;
        internal double PostRand;
    }

    // Accessed under _hostCacheSync. Only the newest retry bundle survives. A receiver keeps
    // its immutable generation cache through commit so slower boundary peers can still retry.
    private HostRestart? _hostRestart;
    private bool _cachedRestartSeedIsCurrent;
    private bool _cachedRestartGraphIsCurrent;
    // A handshake can finish before either transport has sent the joiner's initial baseline.
    // Only a peer that finished its entire world replay may participate in a later boundary.
    private readonly HashSet<object> _worldReplayed = new();
    private long _nextReplayEpoch;
    private const int WorkerReplayBatchSize = 8;
    private sealed class WorldReplay(long generation, long receiptBase)
    {
        internal readonly long Generation = generation;
        internal long Deadline = NextDeadline();
        internal static long NextDeadline() => Environment.TickCount64 + (long)(HandshakeTimeoutSeconds * 1000);
        internal readonly TaskCompletionSource<bool> BaselineAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Only this snapshot on this TCP connection can consume an early receipt.
        internal bool EarlyTcpAck;
        internal void AcceptBaseline()
        {
            if (BaselineAck.TrySetResult(true))
                Volatile.Write(ref Deadline, NextDeadline());
        }
        internal readonly Queue<string> Updates = new();
        // Each replay owns a disjoint ordered sequence range, including same-account rejoins.
        internal long Issued = receiptBase, Accepted = receiptBase;
        internal int BatchCount;
        internal int Chars;
        internal bool Overflow;
    }
    private readonly Dictionary<object, WorldReplay> _replayingWorld = new();
    // _hostCacheSync orders each peer's snapshot, catch-up, authority and retry publications.
    // A continuation drains one immutable line after its predecessor on a worker thread.
    internal sealed class PeerWorldWrites
    {
        internal Task Tail = Task.CompletedTask;
        internal int Count;
        internal int Chars;
        internal bool Closed;
        internal int ConfirmedLaunchSequence;
    }

    // Caller holds _hostCacheSync so the story publication and PT3R use the same floors.
    private (long Generation, long SeedFloor, long GraphFloor) NextHostRestartBoundary() =>
        (checked((_hostRestart?.Generation ?? 0) + 1), Interlocked.Read(ref _nextHostLevelSeedSequence),
            GameDataSync.LastIssuedGraphSequence);

    // The guest can still be choosing in the prison after the host has entered the rush.
    internal bool IsDisplacedBossRushRun(long sequence)
    {
        lock (_hostCacheSync)
            return sequence > 0 && sequence == _displacedHostRun.Sequence &&
                _cachedHostRunLaunchSequence == _cachedHostRunSeedSequence && GameDataSync.IsBossRushLaunchKind(_cachedHostLaunchKind);
    }

    internal long BeginHostRestart(int runSeed)
    {
        if (_role != NetRole.Host || !IsCurrentNetworkSession())
            return 0;
        HostRestart restart;
        List<object> racing = new();
        lock (_clientsLock)
        lock (_hostCacheSync)
        {
            if (!PairWorldOpen || (_hostRestart != null && !_hostRestart.Live.Task.IsCompleted))
                return 0;
            HashSet<object> peers = new();
            foreach (var peer in _clients.Values)
            {
                if (!_worldReplayed.Contains(peer) || _replayingWorld.ContainsKey(peer) || !peer.HandshakeComplete ||
                    peer.ReadyGeneration != (_hostRestart?.Generation ?? 0) ||
                    (peer.ReadyRunSequence != _cachedHostRunLaunchSequence && !IsDisplacedBossRushRun(peer.ReadyRunSequence)))
                    racing.Add(peer);
                else
                    peers.Add(peer);
            }
            foreach (var peer in _steamClients.Values)
            {
                if (!_worldReplayed.Contains(peer) || _replayingWorld.ContainsKey(peer) || !peer.HandshakeComplete ||
                    peer.ReadyGeneration != (_hostRestart?.Generation ?? 0) ||
                    (peer.ReadyRunSequence != _cachedHostRunLaunchSequence && !IsDisplacedBossRushRun(peer.ReadyRunSequence)))
                    racing.Add(peer);
                else
                    peers.Add(peer);
            }
            var (generation, seedFloor, graphFloor) = NextHostRestartBoundary();
            if (!StoryAllowsHostRestart(runSeed, generation, seedFloor, graphFloor, peers)) return 0;
            restart = new HostRestart(generation, runSeed, seedFloor, graphFloor, peers);
            _hostRestart = restart;
            Volatile.Write(ref _restartPending, 1);
            CutPositionWorld();
            _cachedRestartSeedIsCurrent = _cachedRestartGraphIsCurrent = false;
            ClearHostLevelPayloadsLocked();
            _cachedHostLevelDescPayload = null;
            _cachedHostRunReadyPayload = null;
        }
        RestartLog.Begin(_log, restart.Generation, "host", runSeed);
        foreach (var peer in racing)
            CloseReplayPeer(peer);
        SendToBoundary(restart, restart.Begin);
        return restart.Generation;
    }

    // Only a later join reads these entries. The connected peers get the seed with the restart boundary.
    internal void CacheHostRunSeed(RunLaunchDescriptor run)
    {
        lock (_hostCacheSync)
        {
            if (_cachedHostRunCommitPayload != null && _cachedHostRunLaunchSequence == run.Sequence)
                _cachedHostRunCommitPayload = RunLaunchWireCodec.EncodeCommitPayload(run);
            if (_cachedHostRunSeedSequence == run.Sequence)
            {
                _cachedHostSeed = run.RunSeed;
                _cachedHostLaunchKind = run.LaunchKind;
            }
        }
    }

    internal bool FinishHostRestart(long g, string? failure = null, RunLevelReady? ready = null)
    {
        HostRestart? restart;
        string? failLine = null;
        lock (_hostCacheSync)
        {
            restart = _hostRestart;
            if (restart == null || restart.Generation != g || restart.Live.Task.IsCompleted ||
                (failure == null && (!PairWorldOpen || restart.ReplaySeed == null || restart.ReplayGraph == null || ready == null)))
                return false;
            if (failure != null)
                failLine = restart.Failure = RestartWire.Fail(g, failure);
            else
            {
                // Release waiting joiners only after the ordinary encodings of the exact
                // generation that reached the live hero and its ready receipt are all visible.
                restart.LastOrdinaryGraphSequence = restart.GraphSequence;
                _cachedHostLevelSeedsByLevelId[RestartWire.Level] = restart.ReplaySeed!;
                _cachedHostLevelGraphsByLevelId[RestartWire.Level] = restart.ReplayGraph!;
                TrimHostLevelPayloadCacheLocked(_cachedHostLevelSeedsByLevelId, RestartWire.Level);
                TrimHostLevelPayloadCacheLocked(_cachedHostLevelGraphsByLevelId, RestartWire.Level);
                _cachedHostRunReadyPayload = RunLaunchWireCodec.EncodeReadyPayload(ready!);
                _cachedHostRunLaunchSequence = ready!.Sequence;
                Volatile.Write(ref _pairedPositionGeneration, g);
            }
            restart.Live.TrySetResult(failure == null);
            ClearRestartPending();
        }
        if (failLine != null)
            SendToBoundary(restart, failLine);
        return true;
    }

    internal bool TryGetHostRestartPair(long g, out long seedSeq, out long graphSeq, out double postRand)
    {
        lock (_hostCacheSync)
        {
            var restart = _hostRestart;
            if (restart != null && restart.Generation == g && restart.Seed != null && restart.Graph != null)
            {
                seedSeq = restart.SeedSequence;
                graphSeq = restart.GraphSequence;
                postRand = restart.PostRand;
                return true;
            }
            seedSeq = graphSeq = 0;
            postRand = 0;
            return false;
        }
    }

    internal void RequestPauseRestart(int sequence)
    {
        lock (RestartSync)
            if (!RestartPending && IsCurrentNetworkSession())
                SendRaw(RestartWire.PauseRequest(Restart.Generation, sequence));
    }

    internal void RequestRestartParts(long g, bool seed, bool graph)
    {
        if (_role != NetRole.Client || !IsCurrentNetworkSession())
            return;
        if (seed)
            SendRaw(RestartWire.Request(g, true));
        if (graph)
            SendRaw(RestartWire.Request(g, false));
    }

    private bool IsCurrentPeerLocked(object peer) => peer switch
    {
        ClientConnection tcp => _clients.TryGetValue(tcp.AssignedId, out var current) && ReferenceEquals(tcp, current),
        SteamClientConnection steam => _steamClients.TryGetValue(steam.AssignedId, out var current) && ReferenceEquals(steam, current),
        _ => false
    };

    private bool IsDepartedSlotVacant(int id, bool last)
    {
        if (!IsCurrentNetworkSession())
            return false;
        lock (_clientsLock)
            return !_clients.ContainsKey(id) && !_steamClients.ContainsKey(id) &&
                   (!last || _connectedClientCount == 0);
    }

    // A join receipt belongs to the transport instance, including when a slot is reused.
    // Gameplay and recovery requests still visit the Harmony-observed TryHandleFastPathLine.
    private bool DispatchAuthorityOrFastPath(string line, int? senderId, object? peer)
    {
        if (peer != null && line[0] == 'R')
        {
            if (ReceiveJoinReceipt(peer, line))
                return true;
            // Bind the receipt to the actual reader before the UI dispatch can cross slot reuse.
            if (line.StartsWith("RUNQUEUED|", StringComparison.Ordinal) &&
                RunLaunchWireCodec.TryDecodeQueued(line["RUNQUEUED|".Length..], out var queued, out _) && queued?.Queued == true)
                ConfirmHostPeerLaunch(peer, queued.SessionId, queued.RunId, queued.Sequence);
            else if (line.StartsWith("RUNREADY|", StringComparison.Ordinal) &&
                RunLaunchWireCodec.TryDecodeReady(line["RUNREADY|".Length..], out var ready, out _) && ready != null)
                ConfirmHostPeerLaunch(peer, ready.SessionId, ready.RunId, ready.Sequence);
        }
        if (peer != null && line[0] == 'L' && (line.StartsWith("LSEEDREQ|", StringComparison.Ordinal) ||
                             line.StartsWith("LGRAPHREQ|", StringComparison.Ordinal)))
        {
            lock (_clientsLock)
                return !IsCurrentPeerLocked(peer) || TryHandleFastPathLine(line, senderId);
        }
        return TryHandleFastPathLine(line, senderId);
    }

    private void ConfirmHostPeerLaunch(object peer, Guid session, long run, int sequence)
    {
        var current = RunLaunchCoordinator.GetCurrentHostDescriptor();
        if (current == null || current.SessionId != session || current.RunId != run || current.Sequence != sequence)
            return;
        lock (_clientsLock)
        lock (_hostCacheSync)
        {
            if (!IsCurrentPeerLocked(peer) || sequence != _cachedHostRunLaunchSequence)
                return;
            var writes = peer is ClientConnection tcp ? tcp.WorldWrites : ((SteamClientConnection)peer).WorldWrites;
            writes.ConfirmedLaunchSequence = sequence;
        }
    }

    private Task QueuePeerWriteLocked(object peer, string line, long replayReceipt = 0)
    {
        var admission = Volatile.Read(ref _pairAdmissionGeneration);
        var writes = peer is ClientConnection tcp ? tcp.WorldWrites : ((SteamClientConnection)peer).WorldWrites;
        if (writes.Closed)
            return writes.Tail;
        int chars = ProtocolWire.FramedLength(line);
        if (writes.Count >= 128 || writes.Chars + chars > 4 * MaxProtocolLineChars)
        {
            writes.Closed = true;
            return Task.Run(() => CloseReplayPeer(peer));
        }
        writes.Count++;
        writes.Chars += chars;
        writes.Tail = writes.Tail.ContinueWith(async _ =>
        {
            try
            {
                lock (_clientsLock)
                    if (!IsCurrentPeerLocked(peer)) return;
                if (!PairWriteAllowed(admission, peer, line)) return;
                if (peer is ClientConnection client)
                    await SendQueuedTcpLine(client, line, admission).ConfigureAwait(false);
                else if (replayReceipt != 0 && _steamBridge is SteamP2PWorkerBridge worker)
                    await worker.QueueReplayLine(this, (SteamClientConnection)peer, line, replayReceipt).ConfigureAwait(false);
                else
                    await SendLineToSteamClientSafe((SteamClientConnection)peer, line, Steamworks.EP2PSend.k_EP2PSendReliable).ConfigureAwait(false);
            }
            finally
            {
                lock (_hostCacheSync)
                {
                    writes.Count--;
                    writes.Chars -= chars;
                }
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        return writes.Tail;
    }

    private void SendToBoundary(HostRestart restart, string line)
    {
        lock (_clientsLock)
        lock (_hostCacheSync)
        {
            foreach (var peer in restart.Peers)
                if (IsCurrentPeerLocked(peer))
                    _ = QueuePeerWriteLocked(peer, line + "\n");
        }
    }

    private static bool IsReplayWorldLine(string line) => line.Length != 0 && line[0] switch
    {
        'L' => line.StartsWith("LSEED|", StringComparison.Ordinal) || line.StartsWith("LGRAPH|", StringComparison.Ordinal) ||
               line.StartsWith("LDESC|", StringComparison.Ordinal),
        'G' => line.StartsWith("GEN|", StringComparison.Ordinal),
        'S' => line.StartsWith("SEED|", StringComparison.Ordinal),
        'H' => line.StartsWith("HXSYNC|", StringComparison.Ordinal),
        'E' => line.StartsWith(MobSyncTag, StringComparison.Ordinal),
        'R' => line.StartsWith("RUNCOMMIT|", StringComparison.Ordinal) || line.StartsWith("RUNEXEC|", StringComparison.Ordinal) ||
               line.StartsWith("RUNREADY|", StringComparison.Ordinal) || line.StartsWith("RUNCANCEL|", StringComparison.Ordinal) ||
               line.StartsWith("RUNEPROG|", StringComparison.Ordinal),
        'B' => line.StartsWith("BOSSRUNE|", StringComparison.Ordinal),
        'C' => line.StartsWith("CGDATA|", StringComparison.Ordinal) || line.StartsWith("COOPID|", StringComparison.Ordinal),
        _ => false
    };

    private void HandleRestartRequest(RestartPacket packet, int? senderId)
    {
        if (!senderId.HasValue || !IsCurrentNetworkSession())
            return;
        lock (_clientsLock)
        lock (_hostCacheSync)
        {
            var restart = _hostRestart;
            if (restart == null || restart.Generation != packet.Generation)
                return;
            object? peer = _useSteamTransport ? _steamClients.GetValueOrDefault(senderId.Value) : _clients.GetValueOrDefault(senderId.Value);
            if (peer == null || !restart.Peers.Contains(peer))
                return;
            if (restart.Failure != null)
            {
                _ = QueuePeerWriteLocked(peer, restart.Failure + "\n");
                return;
            }
            _ = QueuePeerWriteLocked(peer, restart.Begin + "\n");
            var part = packet.Kind == RestartKind.SeedRequest ? restart.Seed : restart.Graph;
            if (part != null)
                _ = QueuePeerWriteLocked(peer, part + "\n");
        }
    }

    private void MarkClientRestartPending(string line)
    {
        if (!RestartPending)
        {
            StopClientWorldReadyLocked();
            Volatile.Write(ref _restartPending, 1);
            CutPositionWorld();
            BeginReceiveRestart(line);
            GameDataSync.WakeOrdinaryWorldWaits();
        }
    }

    // Called once when the hero enters a run. Only the matching host receipt releases
    // ordinary RUNREADY, so the host cannot report this client playing before admission.
    private void StartClientWorldReady(int sequence, string ordinary)
    {
        lock (RestartSync)
        {
            if (!IsCurrentNetworkSession() || !Restart.CanReportWorldReady)
                return;
            if (_pendingWorldReady is { } previous)
            {
                if (previous.Generation == Restart.Generation && previous.Sequence == sequence)
                    return;
                previous.Receipt.TrySetResult(false);
            }
            var pending = _pendingWorldReady = new PendingWorldReady(Restart.Generation, sequence);
            var token = _cts?.Token ?? CancellationToken.None;
            _ = Task.Run(() => RetryClientWorldReady(pending, ordinary, token));
        }
    }

    private async Task RetryClientWorldReady(PendingWorldReady pending, string ordinary, CancellationToken token)
    {
        var line = RestartWire.WorldReady(pending.Generation, pending.Sequence) + "\n";
        var deadline = Environment.TickCount64 + (long)(HandshakeTimeoutSeconds * 1000);
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!CanSendWorldReady(pending)) return;

                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) break;
                await SendLineSafe(line).WaitAsync(TimeSpan.FromMilliseconds(remaining), token).ConfigureAwait(false);
                remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) break;
                try
                {
                    if (!await pending.Receipt.Task.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(remaining, 750)), token).ConfigureAwait(false))
                        return;
                }
                catch (TimeoutException) { continue; }
                if (!CanSendWorldReady(pending)) return;
                _ = SendLineSafe(ordinary);
                return;
            }
        }
        catch (TimeoutException) { } // The outstanding write used the entire budget.
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        finally
        {
            lock (RestartSync)
                if (ReferenceEquals(_pendingWorldReady, pending)) _pendingWorldReady = null;
        }
        if (!token.IsCancellationRequested)
            _log.Warning("[NetNode] World ready receipt timed out generation={Generation} seq={Sequence}", pending.Generation, pending.Sequence);
    }

    private bool CanSendWorldReady(PendingWorldReady pending)
    {
        lock (RestartSync)
            return IsCurrentNetworkSession() && ReferenceEquals(_pendingWorldReady, pending) &&
                Restart.Generation == pending.Generation && Restart.CanReportWorldReady;
    }

    private void StopClientWorldReadyLocked()
    {
        _pendingWorldReady?.Receipt.TrySetResult(false);
        _pendingWorldReady = null;
    }

    private void LogRestartReject(long g, int flag, string reason)
    {
        if ((Interlocked.Or(ref _restartRejects, flag) & flag) == 0)
            RestartLog.Reject(_log, g, reason);
    }

    // Constructors start the transport workers before StartClientCore publishes NetRef.
    // Wait once on the receive worker so the first baseline and its following world state
    // remain ordered, without ever applying cache fences for an unpublished or replaced node.
    private async Task<bool> AwaitClientPublication(CancellationToken token)
    {
        var started = Environment.TickCount64;
        while (!IsCurrentNetworkSession())
        {
            if (IsSupersededNetworkSession() || Environment.TickCount64 - started >= 8_000)
                return false;
            await Task.Delay(10, token).ConfigureAwait(false);
        }
        return true;
    }

    private bool TryHandleRestartTraffic(string line, int? senderId)
    {
        var decoded = RestartWire.Decode(line, out var packet);
        if (decoded == RestartDecode.Ordinary)
            return false;
        if (decoded != RestartDecode.Valid)
        {
            LogRestartReject(0, 1, "malformed");
            return true;
        }

        if (packet.Kind is RestartKind.BaselineAck or RestartKind.WorldReady or RestartKind.PauseRequest)
            return true; // Only the transport instance that supplied the receipt may consume it.
        var request = packet.Kind is RestartKind.SeedRequest or RestartKind.GraphRequest;
        if (_role == NetRole.Host && request)
            HandleRestartRequest(packet, senderId);
        else if (_role != NetRole.Client || request || senderId != 1)
            LogRestartReject(packet.Generation, 2, "wrong-role");
        else
        {
            if (!IsCurrentNetworkSession() || !TryAcceptHandshake(_firstWelcomeLine ?? "", "WELCOME", out _, out _, out _))
                return true;
            if (packet.Kind == RestartKind.WorldReadyAck)
            {
                lock (RestartSync)
                    if (_pendingWorldReady is { } pending && pending.Generation == packet.Generation &&
                        pending.Sequence == packet.Sequence)
                        pending.Receipt.TrySetResult(true);
                return true;
            }
            GameDataSync.LevelGraphSync? graph = null;
            if (packet.Kind == RestartKind.Graph)
            {
                lock (RestartSync)
                {
                    if (!IsCurrentNetworkSession())
                        return true;
                    var envelope = Restart.ObserveGraphHeader(packet.Generation, Environment.TickCount64);
                    if (Restart.BlocksOrdinary) MarkClientRestartPending(line);
                    if (envelope != RestartResult.Accepted)
                    {
                        if (envelope == RestartResult.Rejected)
                            LogRestartReject(packet.Generation, 8, "generation");
                        return true;
                    }
                    // Receive checks sequence and the original JSON for repeats. No second
                    // deserialization, and no frame-thread lock held during the first one.
                    if (Restart.GraphSequence != 0)
                    {
                        var repeat = Restart.Receive(packet, null, Environment.TickCount64);
                        if (repeat == RestartResult.Rejected)
                            LogRestartReject(packet.Generation, 8, "generation");
                        return true;
                    }
                }
                GameDataSync.TryParseRestartGraph(packet, out graph);
            }
            bool acknowledge;
            lock (RestartSync)
            {
                if (!IsCurrentNetworkSession())
                    return true;
                var result = Restart.Receive(packet, graph, Environment.TickCount64);
                if (result == RestartResult.Failed || Restart.BlocksOrdinary) MarkClientRestartPending(line);
                if (result == RestartResult.Accepted && packet.Kind is RestartKind.Begin or RestartKind.Baseline)
                {
                    if (packet.Kind == RestartKind.Baseline)
                    {
                        Volatile.Write(ref _pairedPositionGeneration, packet.Generation);
                        CutPositionWorld();
                    }
                    // Generation zero is the initial handshake, before any restart floor exists.
                    if (packet.Generation > 0)
                        GameDataSync.FenceRestartCache(this, packet.SeedFloor, packet.GraphFloor);
                    if (packet.Kind == RestartKind.Begin)
                        RestartLog.Begin(_log, packet.Generation, "client", packet.RunSeed);
                    else
                        Volatile.Write(ref _clientBaselineReceived, 1);
                }
                acknowledge = packet.Kind == RestartKind.Baseline && result is RestartResult.Accepted or RestartResult.Duplicate;
                if (result == RestartResult.Rejected)
                    LogRestartReject(packet.Generation, 8, "generation");
            }
            if (acknowledge)
            {
                // WELCOME may still be queued on the game thread. The receive adapter already
                // validated it, so send the receipt on this transport before ID is assigned.
                var ack = RestartWire.BaselineAck(packet.Generation) + "\n";
                if (_useSteamTransport)
                    _ = SendLineToSteamBridgeSafe(_steamHostId.m_SteamID, ack, Steamworks.EP2PSend.k_EP2PSendReliable, SteamP2PChannelClientToHost);
                else
                    _ = SendLineToStreamSafe(_stream, _sendLock, ack);
            }
        }
        return true;
    }

    // Claim the queued ordinary exit against ingress. A newer restart supersedes this exit.
    // Once claimed, no tagged callback can arm this connection during native teardown.
    internal bool TryRetireOrdinaryWorld(long generation)
    {
        lock (RestartSync)
            return IsCurrentNetworkSession() && Restart.TryCloseOrdinary(generation);
    }

    internal void CloseRestartConnection()
    {
        lock (RestartSync)
        {
            if (_role == NetRole.Client && RestartPending &&
                Restart.Phase is RestartPhase.Collecting or RestartPhase.Claimed or RestartPhase.Loading or RestartPhase.Failed)
            {
                var phase = Restart.Phase == RestartPhase.Failed ? Restart.FailedPhase : Restart.Phase;
                var reason = Restart.Phase == RestartPhase.Failed ? Restart.Failure : "disconnected";
                RestartLog.Fail(_log, Restart.Generation, phase.ToString().ToLowerInvariant(), reason);
            }
            Restart.Close();
            StopClientWorldReadyLocked();
            ClearRestartPending();
            LastLiveWorld = RestartPreviousWorld = ManualRestartDepartingWorld = null;
        }
        lock (_hostCacheSync)
        {
            if (_hostRestart != null && _hostRestart.Live.TrySetResult(false))
                RestartLog.Fail(_log, _hostRestart.Generation, "loading", "disconnected");
            _hostRestart = null;
            _replayingWorld.Clear();
            _worldReplayed.Clear();
        }
    }

    private void CloseReplayPeer(object peer)
    {
        if (peer is ClientConnection tcp)
            CleanupHostClient(tcp);
        else
            CleanupHostSteamClient((SteamClientConnection)peer);
    }

    // Called on transport workers, never the game thread. Equal boundary participants need the
    // tagged bundle only. New peers wait for the committed world before ordinary launch replay.
    private bool ReceiveJoinReceipt(object peer, string line)
    {
        if (_role != NetRole.Host || !line.StartsWith("RESTART|", StringComparison.Ordinal) ||
            RestartWire.Decode(line, out var packet) != RestartDecode.Valid)
            return false;

        if (packet.Kind == RestartKind.PauseRequest)
        {
            if (CanRequestPauseRestart(peer, packet)) QueuePauseRestart(peer, packet);
            return true;
        }
        if (packet.Kind is not (RestartKind.BaselineAck or RestartKind.WorldReady)) return false;

        lock (_clientsLock)
        lock (_hostCacheSync)
        {
            if (!IsCurrentPeerLocked(peer) || packet.Generation != (_hostRestart?.Generation ?? 0))
                return true;
            if (packet.Kind == RestartKind.BaselineAck)
            {
                if (!_replayingWorld.TryGetValue(peer, out var replay) || replay.Generation != packet.Generation)
                    return true;
                if (peer is ClientConnection { Refused: false } tcpPeer)
                {
                    if (tcpPeer.HandshakeComplete) replay.AcceptBaseline();
                    else replay.EarlyTcpAck = true;
                }
                else if (peer is SteamClientConnection { HandshakeComplete: true })
                    replay.AcceptBaseline();
            }
            else if ((_cachedHostRunLaunchSequence == packet.Sequence || IsDisplacedBossRushRun(packet.Sequence)) &&
                _worldReplayed.Contains(peer) && !_replayingWorld.ContainsKey(peer))
            {
                if (peer is ClientConnection tcp)
                {
                    tcp.ReadyGeneration = packet.Generation;
                    tcp.ReadyRunSequence = (int)packet.Sequence;
                }
                else if (peer is SteamClientConnection steam)
                {
                    steam.ReadyGeneration = packet.Generation;
                    steam.ReadyRunSequence = (int)packet.Sequence;
                }
                // A duplicate also gets its ACK: the receipt itself might have been lost.
                _ = QueuePeerWriteLocked(peer, RestartWire.WorldReadyAck(packet.Generation, packet.Sequence) + "\n");
            }
        }
        return true;
    }

    private void QueuePauseRestart(object peer, RestartPacket packet) =>
        MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:guest-pause-restart", () =>
        {
            if (CanRequestPauseRestart(peer, packet))
                LobbySession.RestartAtGuestRequest(this, packet.Sequence);
        });

    private bool CanRequestPauseRestart(object peer, RestartPacket packet)
    {
        lock (_clientsLock)
        lock (_hostCacheSync)
        {
            if (!IsCurrentPeerLocked(peer) || !_worldReplayed.Contains(peer) || RestartPending ||
                packet.Generation != (_hostRestart?.Generation ?? 0)) return false;
            return peer is ClientConnection tcp
                ? tcp.HandshakeComplete && tcp.ReadyGeneration == packet.Generation && tcp.ReadyRunSequence == packet.Sequence
                : peer is SteamClientConnection steam && steam.HandshakeComplete &&
                  steam.ReadyGeneration == packet.Generation && steam.ReadyRunSequence == packet.Sequence;
        }
    }

    private async Task<bool> SendJoinWelcome(object peer, CancellationToken token)
    {
        Task send;
        lock (_clientsLock)
        lock (_hostCacheSync)
        {
            if (!IsCurrentPeerLocked(peer)) return false;
            // The guest judges the first line it gets. An ordinary WELCOME from a host without part 19
            // has no capability tokens and would read as another version of the same build.
            var welcome = WireCoreMissing ? TwinCells.Compat.PeerCompat.CoreRejectLine(BuildWelcomeLine()) : WelcomeOffer();
            send = QueuePeerWriteLocked(peer, welcome);
        }
        try
        {
            await send.WaitAsync(TimeSpan.FromSeconds(HandshakeTimeoutSeconds), token).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        CloseReplayPeer(peer);
        return false;
    }

    // No gameplay lock is held across a write, an acknowledgement, or a retry delay.
    private async Task<bool> AwaitBaselineReceipt(object peer, long generation, string baseline, CancellationToken token)
    {
        Task<bool> acknowledged;
        WorldReplay waiting;
        lock (_hostCacheSync)
        {
            if (!_replayingWorld.TryGetValue(peer, out var replay) || replay.Generation != generation)
                return false;
            waiting = replay;
            acknowledged = replay.BaselineAck.Task;
        }
        var deadline = Environment.TickCount64 + (long)(HandshakeTimeoutSeconds * 1000);
        var slowHost = Environment.TickCount64 + (long)(SlowHostJoinSeconds * 1000);
        while (!token.IsCancellationRequested)
        {
            lock (_clientsLock)
                if (!IsCurrentPeerLocked(peer)) return false;
            if (HelloWaits(peer) && Environment.TickCount64 < slowHost)
            {
                deadline = WorldReplay.NextDeadline();
                Volatile.Write(ref waiting.Deadline, deadline);
            }
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) break;
            // Bound the queued write itself as well as the receipt. A stalled bridge cannot
            // extend admission beyond the deadline or accumulate retries behind its first write.
            try
            {
                await SendReplayLine(peer, generation, baseline)
                    .WaitAsync(TimeSpan.FromMilliseconds(remaining), token).ConfigureAwait(false);
                remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) break;
                return await acknowledged.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(remaining, 750)), token).ConfigureAwait(false);
            }
            catch (TimeoutException) { }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
        }
        CloseReplayPeer(peer);
        return false;
    }

    private async Task<bool> AwaitWorldReplay(object peer, CancellationToken token)
    {
        Task<bool>? ready;
        lock (_hostCacheSync)
        {
            var restart = _hostRestart;
            if (restart == null)
                return true;
            if (restart.Peers.Contains(peer))
                return false;
            ready = restart.Live.Task;
        }
        try
        {
            if (await ready.WaitAsync(TimeSpan.FromMilliseconds(RestartMachine<GameDataSync.LevelGraphSync>.ClaimToLiveMs), token).ConfigureAwait(false))
                return true;
        }
        catch (TimeoutException) { }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        CloseReplayPeer(peer);
        return false;
    }

    private bool StartReplayLocked(object peer, out long generation, out string? baseline)
    {
        var restart = _hostRestart;
        generation = restart?.Generation ?? 0;
        baseline = RestartWire.Baseline(generation, restart?.SeedFloor ?? 0, restart?.GraphFloor ?? 0) + "\n";
        if (!IsCurrentPeerLocked(peer))
            return false;
        if (restart != null)
        {
            if (!restart.Live.Task.IsCompletedSuccessfully || !restart.Live.Task.Result ||
                restart.Peers.Contains(peer))
                return false;
        }
        if (!_replayingWorld.TryAdd(peer, new WorldReplay(generation, ++_nextReplayEpoch << 32)))
            return false;
        return true;
    }

    private Task QueueReplayWriteLocked(object peer, WorldReplay replay, string line)
    {
        long sequence = 0;
        if (replay.BaselineAck.Task.IsCompletedSuccessfully && peer is SteamClientConnection &&
            _steamBridge is SteamP2PWorkerBridge worker)
        {
            worker.ReplayProgress ??= ReceiveReplayProgress;
            sequence = ++replay.Issued;
            replay.BatchCount++;
        }
        return QueuePeerWriteLocked(peer, line, sequence);
    }

    private void ReceiveReplayProgress(ulong account, long sequence)
    {
        lock (_clientsLock)
        lock (_hostCacheSync)
        {
            if (!_steamClientIdsBySteam.TryGetValue(account, out int slot) || !_steamClients.TryGetValue(slot, out var peer) ||
                !_replayingWorld.TryGetValue(peer, out var replay) || sequence <= replay.Accepted || sequence > replay.Issued ||
                replay.Deadline <= Environment.TickCount64) return;
            replay.Accepted = sequence;
            Volatile.Write(ref replay.Deadline, WorldReplay.NextDeadline());
        }
    }

    private Task SendReplayLine(object peer, long generation, string line)
    {
        Task send;
        WorldReplay replay;
        lock (_clientsLock)
        lock (_hostCacheSync)
        {
            if (!IsCurrentPeerLocked(peer) || !_replayingWorld.TryGetValue(peer, out replay!) ||
                replay.Generation != generation || generation != (_hostRestart?.Generation ?? 0)) return Task.CompletedTask;
            send = QueueReplayWriteLocked(peer, replay, line);
        }
        return AwaitReplayWrite(peer, replay, send);
    }

    private async Task AwaitReplayWrite(object peer, WorldReplay replay, Task write)
    {
        try
        {
            await WaitForReplayProgress(replay, write).ConfigureAwait(false);
            if (!replay.BaselineAck.Task.IsCompletedSuccessfully) return;
            if (peer is SteamClientConnection steam && _steamBridge is SteamP2PWorkerBridge worker)
            {
                if (replay.BatchCount >= WorkerReplayBatchSize &&
                    !await ConfirmReplayBatch(replay, steam, worker).ConfigureAwait(false)) CloseReplayPeer(peer);
            }
            else Volatile.Write(ref replay.Deadline, WorldReplay.NextDeadline());
        }
        catch (TimeoutException) { CloseReplayPeer(peer); }
        catch (OperationCanceledException) { CloseReplayPeer(peer); }
    }

    private async Task WaitForReplayProgress(WorldReplay replay, Task operation)
    {
        while (true)
        {
            long deadline = Volatile.Read(ref replay.Deadline);
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) throw new TimeoutException();
            try
            {
                await operation.WaitAsync(TimeSpan.FromMilliseconds(remaining), _cts?.Token ?? default).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException) when (Volatile.Read(ref replay.Deadline) > deadline) { }
        }
    }

    private async Task<bool> ConfirmReplayBatch(WorldReplay replay, SteamClientConnection peer, SteamP2PWorkerBridge worker)
    {
        using var pending = new CancellationTokenSource();
        var confirmed = worker.ConfirmWritesAsync(peer.SteamId.m_SteamID, Timeout.Infinite, pending.Token);
        try
        {
            await WaitForReplayProgress(replay, confirmed).ConfigureAwait(false);
            if (!await confirmed.ConfigureAwait(false)) return false;
            replay.BatchCount = 0;
            Volatile.Write(ref replay.Deadline, WorldReplay.NextDeadline());
            return true;
        }
        catch (TimeoutException) { return false; }
        catch (OperationCanceledException) { return false; }
        finally { pending.Cancel(); }
    }

    private void RemoveRestartPeer(object peer)
    {
        lock (_hostCacheSync)
        {
            _replayingWorld.Remove(peer);
            _worldReplayed.Remove(peer);
            _hostRestart?.Peers.Remove(peer);
        }
    }

    // Called in the same cache critical section as the mutation. A joining peer either
    // snapshots that mutation later or gets this line strictly behind its snapshot.
    private Task PublishHostWorldLocked(string line, bool includeReplay = true)
    {
        if (!PairWorldOpen) return Task.CompletedTask;
        List<Task>? sends = null;
        foreach (var peer in _worldReplayed)
        {
            if (!_replayingWorld.ContainsKey(peer))
                (sends ??= new()).Add(QueuePeerWriteLocked(peer, line));
        }
        if (!includeReplay)
            return sends == null ? Task.CompletedTask : Task.WhenAll(sends);
        foreach (var replay in _replayingWorld.Values)
        {
            int chars = ProtocolWire.FramedLength(line);
            if (replay.Updates.Count >= 128 || replay.Chars + chars > 4 * MaxProtocolLineChars)
                replay.Overflow = true;
            else
            {
                replay.Updates.Enqueue(line);
                replay.Chars += chars;
            }
        }
        return sends == null ? Task.CompletedTask : Task.WhenAll(sends);
    }

    private async Task FinishReplay(object peer)
    {
        bool confirmed = false;
        while (true)
        {
            Task send;
            Task<bool>? confirmation = null;
            WorldReplay replay;
            lock (_clientsLock)
            lock (_hostCacheSync)
            {
                if (!IsCurrentPeerLocked(peer) || !_replayingWorld.TryGetValue(peer, out replay!))
                    return;
                var writes = peer is ClientConnection tcp ? tcp.WorldWrites : ((SteamClientConnection)peer).WorldWrites;
                int remaining = (int)(Volatile.Read(ref replay.Deadline) - Environment.TickCount64);
                if (remaining <= 0 || writes.Closed || replay.Overflow || replay.Generation != (_hostRestart?.Generation ?? 0)) break;
                if (replay.Updates.TryDequeue(out var line))
                {
                    replay.Chars -= ProtocolWire.FramedLength(line);
                    send = QueueReplayWriteLocked(peer, replay, line);
                    confirmed = false;
                }
                else if (!confirmed && peer is SteamClientConnection remote && _steamBridge is SteamP2PWorkerBridge worker)
                {
                    send = confirmation = ConfirmReplayBatch(replay, remote, worker);
                }
                else
                {
                    _replayingWorld.Remove(peer);
                    _worldReplayed.Add(peer);
                    return;
                }
            }
            if (confirmation == null)
                await AwaitReplayWrite(peer, replay, send).ConfigureAwait(false);
            else
            {
                if (!await confirmation.ConfigureAwait(false)) break;
                confirmed = true;
            }
        }
        CloseReplayPeer(peer);
    }
}
