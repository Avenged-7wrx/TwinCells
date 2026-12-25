using System.Net.Sockets;
using TwinCells.Modes.SharedLoot;
using System.Text;
using Steamworks;
using DeadCellsMultiplayerMod.Network;

public sealed partial class NetNode
{
    // Game-thread state belongs to this connection. The world adapter exposes the
    // admitted wire epoch even with Shared Loot off. No ledger or coop key is needed.
    private PairLootWorld? _drawWorld;
    internal CsfLootEpoch LastDrawEpoch;
    internal long NextDrawFlushTicks;

    // Steam callbacks run on workers. Only the game thread invalidates the ticket.
    private int _drawResync;
    private void RequestDrawResync()
    {
        Volatile.Read(ref _mobAnimNames)?.Repeat(); // the recovered path may have dropped a MOBANIM2 as well
        Volatile.Write(ref _drawResync, 1);
    }
    internal bool TakeDrawResync() =>
        Volatile.Read(ref _drawResync) != 0 && Interlocked.Exchange(ref _drawResync, 0) != 0;

    internal bool TryReadDrawEpoch(out CsfLootEpoch epoch)
    {
        epoch = default;
        // The adapter reads under _sync. Leave the dirty queue intact on contention
        // so frame presentation never waits for the reader.
        if (!Monitor.TryEnter(_sync)) return false;
        try
        {
            if (RestartPending) return false;
            _drawWorld ??= new PairLootWorld(this, string.Empty);
            if (_drawWorld.TryRead(out var world)) epoch = world.Ticket;
            return true;
        }
        finally { Monitor.Exit(_sync); }
    }

    private void CloseClientConnection()
    {
        try { _stream?.Close(); } catch { }
        try { _client?.Close(); } catch { }
        _stream = null;
        _client = null;
    }

    internal static bool IsRealtimeSteamLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var trimmed = line.TrimStart();
        if (trimmed.Length == 0)
            return false;

        if (IsPositionLine(trimmed) || IsEchoLine(trimmed))
            return true;

        return trimmed.StartsWith("MOTIONEDGE|", StringComparison.Ordinal) ||
               trimmed.StartsWith("ANIM|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("HEADANIM|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBSTATE|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBSTATE2|", StringComparison.OrdinalIgnoreCase) ||
               IsMoveBody(trimmed) ||
               trimmed.StartsWith("INTERELEVSTATE|", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsDroppableTcpRealtimeLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var trimmed = line.TrimStart();
        if (trimmed.Length == 0)
            return false;

        if (IsPositionLine(trimmed) || IsEchoLine(trimmed))
            return true;

        // A keep-alive whose predecessor is still in flight carries no information: the write that
        // is already queued proves the same thing. Queuing another behind a wedged socket would
        // just accumulate tasks on the send semaphore.
        if (trimmed.StartsWith("PING", StringComparison.OrdinalIgnoreCase))
            return true;

        // Only packets that are superseded by a newer frame may be dropped when TCP is
        // congested. Full MOBSTATE bootstrap/resync chunks, HP, hits, deaths and control
        // messages must remain reliable and ordered.
        return trimmed.StartsWith("MOTIONEDGE|", StringComparison.Ordinal) ||
               IsMoveBody(trimmed) ||
               trimmed.StartsWith("INTERELEVSTATE|", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEchoLine(string line) =>
        line.StartsWith("ECHO|", StringComparison.Ordinal) || line.StartsWith("ECHOR|", StringComparison.Ordinal);

    private static bool IsPositionLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var separatorIndex = line.IndexOf('|');
        if (separatorIndex <= 0)
            return false;

        for (var i = 0; i < separatorIndex; i++)
        {
            if (!char.IsDigit(line[i]))
                return false;
        }

        return true;
    }

    internal static EP2PSend ResolveSteamSendType(string line)
    {
        // Full mob tables are split into multiple chunks and form the authoritative bootstrap for
        // a level. Sending those chunks unreliably can leave the client permanently missing a
        // subset of enemies even though ordinary movement packets continue to arrive.
        if (line.StartsWith("MOBEVENT|", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("MOBSTATE|", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("MOBSTATE2|", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("MOBREG|", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("MOBDIE|", StringComparison.OrdinalIgnoreCase))
        {
            return EP2PSend.k_EP2PSendReliable;
        }

        return IsRealtimeSteamLine(line)
            ? EP2PSend.k_EP2PSendUnreliable
            : EP2PSend.k_EP2PSendReliable;
    }

    private int GetSteamOutgoingChannel()
    {
        return _role == NetRole.Host
            ? SteamP2PChannelHostToClient
            : SteamP2PChannelClientToHost;
    }

    private bool HasAnyConnection()
    {
        if (_role == NetRole.Host)
        {
            lock (_clientsLock)
            {
                return _useSteamTransport ? _steamClients.Count > 0 : _clients.Count > 0;
            }
        }
        if (_useSteamTransport)
        {
            lock (_sync) return _hasRemote;
        }

        return _stream != null && _client != null && _client.Connected;
    }

    /// <summary>Sends a pre-encoded mob protocol line. Line must start with MOB.</summary>
    public Task SendMobWireLine(string line)
    {
        if (string.IsNullOrEmpty(line))
            return Task.CompletedTask;

        if (!line.StartsWith("MOB", StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        if (_role != NetRole.Host && _role != NetRole.Client)
            return Task.CompletedTask;

        if (!HasAnyConnection())
            return Task.CompletedTask;

        return SendLineSafe(line);
    }

    internal Task SendLineSafe(string line)
    {
        if (_role == NetRole.Client && PairWorldBlocked(null, line)) return Task.CompletedTask;
        var transport = ReadTransportSnapshot();
        if (!transport.HasConnection)
            return Task.CompletedTask;

        if (IsDroppableTcpRealtimeLine(line) && !_realtimePacketBudget.TryConsume(ProtocolWire.FramedLength(line)))
        {
            NetTrafficDiagnostics.RecordBudgetDrop();
            return Task.CompletedTask;
        }

        NetTrafficDiagnostics.TryFlush(_log, NetTrafficDiagnostics.RoleName(_role));

        if (transport.Role == NetRole.Host)
            return BroadcastLineSafe(line);

        if (transport.Kind == DeadCellsMultiplayerMod.Network.NetTransportKind.Steam && _steamBridge != null)
            return SendLineToSteamBridgeSafe(_steamHostId.m_SteamID, line, ResolveSteamSendType(line), GetSteamOutgoingChannel());

        return SendLineToStreamSafe(_stream, _sendLock, line);
    }

    // ClientIds has three slots. Call-local snapshots keep dictionary order even on
    // concurrent or nested broadcasts. No endpoint is held past the call by a cache.
    [System.Runtime.CompilerServices.InlineArray(3)]
    private struct BroadcastSlots<T>
    {
        private T _first;
    }

    private int SnapshotPeers<T>(Dictionary<int, T> table, ref BroadcastSlots<T> peers)
    {
        int count = 0;
        lock (_clientsLock)
            foreach (var peer in table.Values)
                peers[count++] = peer;
        return count;
    }

    internal Task BroadcastLineSafe(string line)
    {
        try
        {
            if (PairWorldBlocked(_pairLink?.Peer, line)) return Task.CompletedTask;
            if (IsReplayWorldLine(line))
            {
                lock (_hostCacheSync)
                    return PublishHostWorldLocked(line);
            }

            bool tagged = NeedsBranchSupport(line);
            var bridge = _steamBridge;
            if (_useSteamTransport && bridge != null)
            {
                BroadcastSlots<SteamClientConnection> clients = default;
                int count = SnapshotPeers(_steamClients, ref clients);
                if (count == 0) return Task.CompletedTask;
                if (_batchSends)
                {
                    BroadcastSlots<Task> writes = default;
                    int n = 0;
                    for (int i = 0; i < count; i++)
                    {
                        var peer = clients[i];
                        if (tagged && !peer.BranchSupport) continue;
                        var write = SendLineToSteamClientSafe(peer, line);
                        if (!write.IsCompletedSuccessfully) writes[n++] = write;
                    }
                    return n switch
                    {
                        0 => Task.CompletedTask,
                        1 => writes[0],
                        _ => Task.WhenAll(writes[..n])
                    };
                }
                var sendType = ResolveSteamSendType(line);
                var encoded = ProtocolWire.EncodeLine(line, MaxProtocolLineChars);
                if (!encoded.Success)
                {
                    _log.Warning("[NetNode] Rejected Steam broadcast: {Error}", encoded.Error);
                    return Task.CompletedTask;
                }
                // Both bridges can retain these arrays through retries after admission.
                var bytes = encoded.Bytes;
                var oldExit = ExitForPeer(line, false);
                var oldBytes = ReferenceEquals(line, oldExit) ? bytes : ProtocolWire.EncodeLine(oldExit, MaxProtocolLineChars).Bytes;
                for (int i = 0; i < count; i++)
                {
                    var client = clients[i];
                    if ((!tagged || client.BranchSupport) && !PairWorldBlocked(client, line))
                        TrySendSteamPayload(bridge, client.SteamId.m_SteamID, sendType, SteamP2PChannelHostToClient,
                            client.BranchSupport ? bytes : oldBytes, client);
                }
                return Task.CompletedTask;
            }

            BroadcastSlots<ClientConnection> snapshot = default;
            int total = SnapshotPeers(_clients, ref snapshot);
            BroadcastSlots<Task> pending = default;
            int used = 0;
            for (int i = 0; i < total; i++)
            {
                var client = snapshot[i];
                if (tagged && !client.BranchSupport) continue;
                var task = SendLineToClientSafe(client, line);
                if (total == 1) return task;
                if (!task.IsCompletedSuccessfully) pending[used++] = task;
            }
            return used switch
            {
                0 => Task.CompletedTask,
                1 => pending[0],
                _ => Task.WhenAll(pending[..used])
            };
        }
        catch (Exception ex)
        {
            // As with the old async wrapper, synchronous failures reach the caller through its Task.
            return Task.FromException(ex);
        }
    }

    private async Task SendKnownUsersToSteamClientSafe(SteamClientConnection connection, long replayGeneration)
    {
        List<RemotePlayerState> snapshot;
        lock (_sync)
        {
            if (_remotes.Count == 0)
                return;
            snapshot = new List<RemotePlayerState>(_remotes.Values);
        }

        foreach (var state in snapshot)
        {
            var username = state.Username;
            if (string.IsNullOrWhiteSpace(username))
                continue;
            var line = BuildTaggedLine("USER", state.Id, username);
            await SendReplayLine(connection, replayGeneration, line).ConfigureAwait(false);
            await SendReplayLine(connection, replayGeneration, BuildReadyLine(state.Id, state.Ready)).ConfigureAwait(false);
            await SendReplayLine(connection, replayGeneration, BuildCoopStateLine(state.Id, state.CoopId, state.HasContinueSave)).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(state.Skin))
            {
                var skinLine = BuildTaggedLine("SKIN", state.Id, state.Skin);
                await SendReplayLine(connection, replayGeneration, skinLine).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(state.Head))
            {
                var headLine = BuildTaggedLine("HEAD", state.Id, state.Head);
                await SendReplayLine(connection, replayGeneration, headLine).ConfigureAwait(false);
            }
        }
    }

    internal readonly record struct TcpWrite(NetworkStream Stream, SemaphoreSlim Gate, string Line,
        ClientConnection? Peer, long Admission, TaskCompletionSource Completion,LootWalletSuffix Wallet)
    {
        internal int Capacity => ProtocolWire.FramedLength(Line) + Wallet.Capacity;
    }

    // Retain the encoded offer even on a miss. Keep the producer's retry and
    // LINK's per-attempt refusal when immediate admission fails.
    private bool TryWriteTcpPosition(NetworkStream? stream, SemaphoreSlim? gate, byte[] bytes, long sequence,
        ClientConnection? peer = null)
    {
        if (_disposed || stream == null || gate == null) return false;
        var queue = peer?.TcpWrites ?? _tcpClientWrites;
        if (!_batchSends) return EnterTcpPosition(queue, stream, gate, bytes, sequence, peer);
        lock (_clientsLock)
        {
            if (peer == null && !ReferenceEquals(_stream, stream)) return false;
            bool idle = Volatile.Read(ref queue.Count) == 0 && gate.CurrentCount != 0;
            // With an idle writer the parked pose waits only for this frame's own packet, so the
            // producer keeps its cadence as after a direct write. A lost one still asks for a retry.
            return DrainForPosition(peer) && (EnterTcpPosition(queue, stream, gate, bytes, sequence, peer) || idle);
        }
    }

    private bool EnterTcpPosition(TcpWriteQueue queue, NetworkStream stream, SemaphoreSlim gate, byte[] bytes, long sequence,
        ClientConnection? peer)
    {
        long admission = Volatile.Read(ref _pairAdmissionGeneration);
        if (!queue.Realtime.TryEnterPose(this, gate, stream, bytes, sequence, admission, queue.Turn)) return false;
        Interlocked.Increment(ref _positionAdmissions);
        _ = CompleteTcpPosition(stream, gate, bytes, sequence, peer, queue.Realtime, admission);
        return true;
    }

    internal sealed class TcpRealtimeBuffer
    {
        private const int Lines = 4;
        private const int Capacity = 16 * 1024;
        private readonly byte[] _wire = new byte[Capacity];
        private struct Entry
        {
            internal Stream Stream;
            internal string Line;
            internal long Admission;
            internal int Size;
            internal TcpRealtimeCounters.Tag Tag;
        }
        private Entry[] _pending = new Entry[Lines], _sending = new Entry[Lines];
        private int _count, _bytes, _taken;
        // Batching parks a sample behind the reliable write offered before it. A later sample joins
        // the same turn, so a growing FIFO cannot keep movement waiting. Always null without batching.
        private Task? _after;
        private bool Ready => _after is not { IsCompleted: false };
        // ProtocolWire produces immutable bytes once per fan-out. Retain the same array,
        // bounded like the other entries, until this connection's writer takes ownership.
        private struct Pose
        {
            internal Stream Stream;
            internal byte[] Bytes;
            internal long Sequence, Admission, World, Supersessions;
        }
        private Pose _pose, _sendingPose;

        internal bool TryEnterPose(NetNode owner, SemaphoreSlim gate, Stream stream, byte[] bytes,
            long sequence, long admission, Task? after = null)
        {
            lock (this)
            {
                if (after == null && gate.Wait(0))
                {
                    _pose = default; // This direct retry already supersedes any missed offer.
                    Take();
                    return true;
                }
                TcpRealtimeCounters.PoseSkipped.Add();
                if (_count == 0 && _pose.Bytes == null) _after = after;
                _pose = default;
                if (bytes.Length <= Capacity)
                {
                    _pose = new Pose { Stream = stream, Bytes = bytes, Sequence = sequence,
                        Admission = admission, World = Interlocked.Read(ref owner._positionWorld),
                        Supersessions = owner.PositionSupersessions };
                    MakeRoom(0, 0);
                }
                return false;
            }
        }

        // Serialize the failed try-lock and append with the release check. Otherwise a final
        // offer can miss its only wakeup. No monitor spans an encode, socket write or await.
        internal bool TryEnter(SemaphoreSlim gate, Stream stream, string? line = null, long admission = 0, int size = 0,
            Task? after = null)
        {
            lock (this)
            {
                if (after == null && gate.Wait(0))
                {
                    Take();
                    return true;
                }
                if (_count == 0 && _pose.Bytes == null) _after = after;
                if (line == null)
                    TcpRealtimeCounters.PoseSkipped.Add();
                else
                    Append(stream, line, admission, size);
                return false;
            }
        }

        private void Append(Stream stream, string line, long admission, int size)
        {
            // The classifier sees the inner tag via WireEpoch. Keep the whole addressed line.
            var body = InnerMobLine(line).TrimStart();
            TcpRealtimeCounters.Tag tag;
            if (IsMoveBody(body)) tag = TcpRealtimeCounters.Move;
            else if (body.StartsWith("MOTIONEDGE|", StringComparison.Ordinal)) tag = TcpRealtimeCounters.Edge;
            else if (body.StartsWith("INTERELEVSTATE|", StringComparison.OrdinalIgnoreCase)) tag = TcpRealtimeCounters.Lift;
            else
            {
                bool pose = IsPositionLine(line);
                if (body.StartsWith("PING", StringComparison.OrdinalIgnoreCase)) TcpRealtimeCounters.PingSkipped.Add();
                else if (pose) TcpRealtimeCounters.PoseSkipped.Add();
                // A relayed pose is dropped on a busy socket, but not because batching has just
                // flushed this frame's own packet ahead of it.
                if (!pose || Ready) return;
                tag = TcpRealtimeCounters.Move;
            }

            if (size > Capacity - (_pose.Bytes?.Length ?? 0))
            {
                tag.Dropped.Add();
                return;
            }
            MakeRoom(1, size);
            _pending[_count++] = new Entry { Stream = stream, Line = line, Admission = admission, Size = size, Tag = tag };
            _bytes += size;
            tag.Buffered.Add();
        }

        private void MakeRoom(int lines, int size)
        {
            if (_pose.Bytes != null)
            {
                lines++;
                size += _pose.Bytes.Length;
            }
            while (_count + lines > Lines || _bytes + size > Capacity)
            {
                _pending[0].Tag.Dropped.Add();
                _bytes -= _pending[0].Size;
                _count--;
                Array.Copy(_pending, 1, _pending, 0, _count);
                _pending[_count] = default;
            }
        }

        private void Take()
        {
            if (!Ready) return;
            _sendingPose = _pose;
            _pose = default;
            _taken = _count;
            if (_taken == 0) return;
            (_sending, _pending) = (_pending, _sending);
            _count = _bytes = 0;
        }

        internal void EnterReliable()
        {
            lock (this) Take();
        }

        private int EncodeAt(string line, int offset)
        {
            int end = offset + Encoding.UTF8.GetBytes(line.AsSpan(), _wire.AsSpan(offset));
            if (!line.EndsWith('\n')) _wire[end++] = (byte)'\n';
            return end;
        }

        internal ReadOnlyMemory<byte> Encode(string line, int size) =>
            size <= Capacity ? _wire.AsMemory(0, EncodeAt(line, 0)) : ProtocolWire.EncodeLine(line, MaxProtocolLineChars).Bytes;

        internal async ValueTask Flush(NetNode owner, Stream stream, ClientConnection? peer, CancellationToken token)
        {
            int size = 0;
            for (int i = 0; i < _taken; i++)
            {
                var item = _sending[i];
                _sending[i] = default;
                if (owner._disposed || !ReferenceEquals(item.Stream, stream) ||
                    !owner.PairWriteAllowed(item.Admission, peer, item.Line))
                    item.Tag.Skipped.Add();
                else
                    size = EncodeAt(item.Line, size);
            }
            _taken = 0;
            var pose = _sendingPose;
            _sendingPose = default;
            if (size != 0)
            {
                var bytes = _wire.AsMemory(0, size);
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                NetTrafficDiagnostics.RecordSent(bytes.Span);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
            // The prefix can park across a reconnect or world cut. Never consume a forced
            // refresh here: only the next game-thread sample owns that flag.
            if (pose.Bytes == null || owner._disposed || !ReferenceEquals(pose.Stream, stream) ||
                !ReferenceEquals(stream, peer?.Stream ?? owner._stream) ||
                pose.Admission != Volatile.Read(ref owner._pairAdmissionGeneration) ||
                pose.World != Interlocked.Read(ref owner._positionWorld) || !owner.PairWorldAllowed(peer)) return;
            Interlocked.Increment(ref owner._positionAdmissions);
            try
            {
                await stream.WriteAsync(pose.Bytes.AsMemory(), token).ConfigureAwait(false);
                NetTrafficDiagnostics.RecordSent(pose.Bytes);
                await stream.FlushAsync(token).ConfigureAwait(false);
                Interlocked.Increment(ref owner._positionWrites);
                TcpRealtimeCounters.PoseFlushed.Add();
            }
            catch
            {
                owner.PositionWriteFailed(pose.Sequence);
                throw;
            }
        }

        // Let any waiting reliable head take the gate first. It drains the pending prefix.
        // Otherwise finish the tail even if no more lines arrive, independent of the caller's fence.
        internal async Task Release(NetNode owner, Stream stream, SemaphoreSlim gate, ClientConnection? peer, bool held = true)
        {
            while (true)
            {
                lock (this)
                {
                    try
                    {
                        if (held) gate.Release();
                        held = true;
                        // A parked reliable head takes the latest due pose in EnterReliable.
                        if ((_count == 0 && _pose.Bytes == null) || !Ready || !gate.Wait(0)) return;
                        // Only leave a newer sample to the producer if the gate is idle.
                        // The FIFO can retake it between offers even without a realtime prefix.
                        if (_count == 0 && _pose.Supersessions != owner.PositionSupersessions)
                        {
                            var queue = peer?.TcpWrites ?? owner._tcpClientWrites;
                            lock (queue)
                            {
                                // Count includes the head between Dequeue and WaitAsync.
                                // Even the last reliable writer may flush one extra due pose.
                                if (queue.Count == 0)
                                {
                                    _pose = default;
                                    gate.Release();
                                    return;
                                }
                            }
                        }
                    }
                    catch (ObjectDisposedException) { return; }
                    Take();
                }
                try
                {
                    await Flush(owner, stream, peer, owner._cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    NetTrafficDiagnostics.RecordSendError();
                    owner._log.Warning("[NetNode] send error: {msg}", ex.Message);
                }
            }
        }
    }

    internal sealed class TcpWriteQueue : IThreadPoolWorkItem
    {
        internal readonly Queue<TcpWrite> Pending = new();
        internal readonly TcpRealtimeBuffer Realtime = new();
        internal NetNode? Owner;
        internal byte[]? Buffer;
        internal Task Tail = Task.CompletedTask;
        internal Task? Retirement;
        internal TaskCompletionSource? Active;
        internal int Count;
        internal int Chars;
        // The reliable write that realtime offered now has to follow. The caller holds _clientsLock.
        internal Task? Turn => _batchSends && Volatile.Read(ref Count) != 0 ? Tail : null;
        void IThreadPoolWorkItem.Execute() => _ = Owner!.DrainReliableTcp(this);
    }

    private const int MaxTcpQueueLines = 8192;
    private TcpWriteQueue _tcpClientWrites = new();

    private Task SendLineToStreamSafe(NetworkStream? stream, SemaphoreSlim? sendLock, string line,
        ClientConnection? peer = null, long? queuedAdmission = null)
    {
        var admission = queuedAdmission ?? Volatile.Read(ref _pairAdmissionGeneration);
        if (stream == null || sendLock == null || _disposed || string.IsNullOrEmpty(line) || !PairWriteAllowed(admission, peer, line))
            return Task.CompletedTask;
        if (_batchSends)
            return OfferFrameLine(peer, line, IsDroppableTcpRealtimeLine(line), admission,
                queuedAdmission.HasValue, stream, sendLock);
        if (IsDroppableTcpRealtimeLine(line))
            return WriteTcpLine(stream, sendLock, line, peer, admission, realtime: true);

        return QueueReliableTcpLine(stream, sendLock, line, peer, admission);
    }

    private Task QueueReliableTcpLine(NetworkStream stream, SemaphoreSlim sendLock, string line,
        ClientConnection? peer, long admission,LootWalletSuffix wallet = default)
    {
        // PAIR loot also enters directly, including wallet-only packets.
        if (_batchSends)
            return OfferFrameLine(peer, wallet.Scope == null ? line : wallet.AppendTo(line),
                false, admission, false, stream, sendLock);
        return EnqueueReliableTcp(stream, sendLock, line, peer, admission, wallet);
    }

    private Task EnqueueReliableTcp(NetworkStream stream, SemaphoreSlim sendLock, string line,
        ClientConnection? peer, long admission, LootWalletSuffix wallet)
    {
        // Keep direct reliable traffic (including MOBDIE) bounded per connection. Only the
        // head of each FIFO can wait behind an in-flight realtime write on the socket.
        // The entry bound lets a busy fight (about 400 lines a second) outlive a stall of 20 s,
        // when the socket itself gives up. The byte bound limits the memory.
        var queue = peer?.TcpWrites ?? _tcpClientWrites;
        lock (queue)
        {
            if (queue.Retirement != null) return queue.Retirement;
            int capacity = ProtocolWire.FramedLength(line) + wallet.Capacity;
            if (queue.Count >= MaxTcpQueueLines || capacity > 4 * MaxProtocolLineChars - queue.Chars)
                return RetireTcpWriterLocked(queue, peer, stream, "reliable queue full");
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Pending.Enqueue(new(stream, sendLock, line, peer, admission, completion,wallet));
            queue.Tail = completion.Task;
            queue.Chars += capacity;
            if (queue.Count++ == 0)
            {
                queue.Owner = this;
                ThreadPool.UnsafeQueueUserWorkItem(queue, preferLocal: false);
            }
            return completion.Task;
        }
    }

    private async Task DrainReliableTcp(TcpWriteQueue queue)
    {
        while (true)
        {
            TcpWrite write;
            Task? retirement;
            lock (queue)
            {
                write = queue.Pending.Dequeue();
                queue.Active = write.Completion;
                retirement = queue.Retirement;
            }
            Exception? failure = null;
            try
            {
                if (retirement != null || !await WriteTcpLine(write.Stream, write.Gate, write.Line,
                        write.Peer, write.Admission, realtime: false, queue,write.Wallet).ConfigureAwait(false))
                {
                    if (retirement == null && !_disposed && _cts?.IsCancellationRequested != true)
                        lock (queue) retirement = RetireTcpWriterLocked(queue, write.Peer, write.Stream, "reliable write failed");
                }
                if (retirement != null) await retirement.ConfigureAwait(false);
            }
            catch (Exception ex) { failure = ex; }
            if (!_batchSends)
            {
                if (FinishTcpWrite(queue, write, failure)) return;
                continue;
            }
            // Turn is read under the same lock, so a sample cannot park on this write after its wakeup.
            bool last;
            lock (_clientsLock) last = FinishTcpWrite(queue, write, failure);
            if (!last) continue; // The next head takes a parked prefix in EnterReliable.
            _ = queue.Realtime.Release(this, write.Stream, write.Gate, write.Peer, held: false);
            return;
        }
    }

    private static bool FinishTcpWrite(TcpWriteQueue queue, in TcpWrite write, Exception? failure)
    {
        lock (queue)
        {
            // Count the in-flight head against both bounds. Each write owns its
            // fence even when a successor is parked, cancelled or superseded.
            queue.Chars -= write.Capacity;
            queue.Active = null;
            if (failure == null) write.Completion.TrySetResult();
            else write.Completion.TrySetException(failure);
            return --queue.Count == 0;
        }
    }

    private Task RetireTcpWriterLocked(TcpWriteQueue queue, ClientConnection? peer, NetworkStream stream, string reason)
    {
        return queue.Retirement ??= Task.Run(() =>
        {
            _log.Warning("[NetNode] Retiring TCP peer {Id}: {Reason}", peer?.AssignedId ?? 1, reason);
            if (peer != null)
                CleanupHostClient(peer);
            else
                stream.Close(); // RecvLoop owns client disconnect, including the pre-publication HELLO.
        });
    }

    private async Task<bool> WriteTcpLine(NetworkStream stream, SemaphoreSlim sendLock, string line,
        ClientConnection? peer, long admission, bool realtime, TcpWriteQueue? writer = null,LootWalletSuffix wallet = default)
    {
        var queue = writer ?? peer?.TcpWrites ?? _tcpClientWrites;
        var pending = queue.Realtime;
        int size = realtime ? Encoding.UTF8.GetByteCount(line) + (line.EndsWith('\n') ? 0 : 1) : 0;
        ReadOnlyMemory<byte> bytes;
        if (realtime && line.Length > 0 && size <= MaxProtocolLineChars)
            bytes = default; // Encode in gate-owned storage only after writing any older prefix.
        else if (writer != null && line.Length > 0 && ProtocolWire.FramedLength(line) + wallet.Capacity <= 8192 && Encoding.UTF8.GetByteCount(line) <= 8192 - wallet.Capacity - (line.EndsWith('\n') ? 0 : 1))
        {
            var buffer = writer.Buffer ??= new byte[8192];
            int prefix = Encoding.UTF8.GetBytes(wallet.InCommit ? line.AsSpan(0,line.Length-1) : line.AsSpan(),buffer);
            if (wallet.Scope == null && !line.EndsWith('\n')) buffer[prefix++] = (byte)'\n';
            bytes = buffer.AsMemory(0,prefix + wallet.Write(buffer.AsSpan(prefix)));
        }
        else
        {
            if (wallet.Scope != null) line = wallet.AppendTo(line);
            var encoded = ProtocolWire.EncodeLine(line, MaxProtocolLineChars);
            if (!encoded.Success)
            {
                _log.Warning("[NetNode] Rejected TCP protocol line: {Error}", encoded.Error);
                return false;
            }
            bytes = encoded.Bytes;
        }
        var token = _cts?.Token ?? CancellationToken.None;
        var locked = false;
        try
        {
            if (realtime)
            {
                locked = pending.TryEnter(sendLock, stream, line, admission, size, queue.Turn);
                if (!locked) return true;
            }
            else
            {
                await sendLock.WaitAsync(token).ConfigureAwait(false);
                locked = true;
                pending.EnterReliable();
            }
            await pending.Flush(this, stream, peer, token).ConfigureAwait(false);
            // A retired world is a successful discard. It must not retire the socket or its control FIFO.
            // A rejected RUNCOMMIT queues its ACK, then immediately retires PLAY. Let
            // that exact FIFO entry precede PAIR_EXIT, only on the original link and stream.
            if (!PairWriteAllowed(admission, peer, line) &&
                !(ReferenceEquals(stream, _stream) && ReferenceEquals(line, _pairLink?.ResyncAck)))
                return true;
            if (bytes.IsEmpty) bytes = pending.Encode(line, size);
            await stream.WriteAsync(bytes, token).ConfigureAwait(false);
            NetTrafficDiagnostics.RecordSent(bytes.Span);
            await stream.FlushAsync(token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            NetTrafficDiagnostics.RecordSendError();
            _log.Warning("[NetNode] send error: {msg}", ex.Message);
        }
        finally
        {
            if (locked) _ = pending.Release(this, stream, sendLock, peer);
        }
        return false;
    }

    internal Task SendLineToSteamClientSafe(SteamClientConnection client, string line, EP2PSend? sendType = null)
    {
        if (PairWorldBlocked(client, line)) return Task.CompletedTask;
        line = ExitForPeer(line, client.BranchSupport);
        var bridge = _steamBridge;
        if (bridge == null)
            return client.RetireAfterWriteFailure(this);
        if (_batchSends)
            return OfferFrameLine(client, line, (sendType ?? ResolveSteamSendType(line)) == EP2PSend.k_EP2PSendUnreliable,
                Volatile.Read(ref _pairAdmissionGeneration), sendType.HasValue, bridge: bridge,
                account: client.SteamId.m_SteamID, channel: SteamP2PChannelHostToClient);
        var encoded = ProtocolWire.EncodeLine(line, MaxProtocolLineChars);
        if (!encoded.Success)
        {
            _log.Warning("[NetNode] Rejected Steam payload for {SteamId}: {Error}", client.SteamId.m_SteamID, encoded.Error);
            return client.RetireAfterWriteFailure(this);
        }
        var bytes = encoded.Bytes;
        var st = sendType ?? ResolveSteamSendType(line);
        if (st != EP2PSend.k_EP2PSendUnreliable)
            return FinishSteamClientWrite(client, client.SendTracked(bridge, st, SteamP2PChannelHostToClient, bytes));
        TrySendSteamPayload(bridge, client.SteamId.m_SteamID, st, SteamP2PChannelHostToClient, bytes, client);
        return Task.CompletedTask;
    }

    private async Task FinishSteamClientWrite(SteamClientConnection client, Task<bool> written)
    {
        if (!await written.ConfigureAwait(false))
            await client.RetireAfterWriteFailure(this).ConfigureAwait(false);
    }

    private Task SendLineToSteamBridgeSafe(ulong steamId, string line, EP2PSend sendType, int channel)
    {
        if (_steamBridge == null || steamId == 0UL)
            return Task.CompletedTask;
        // A host answers a refused account here. It has no seat, so there is no frame to join.
        if (_batchSends && _role == NetRole.Client)
            return OfferFrameLine(null, line, sendType == EP2PSend.k_EP2PSendUnreliable,
                Volatile.Read(ref _pairAdmissionGeneration), false, bridge: _steamBridge, account: steamId, channel: channel);

        var encoded = ProtocolWire.EncodeLine(line, (int)Math.Min((uint)MaxProtocolLineChars, SteamMaxPacketSizeBytes));
        if (!encoded.Success)
        {
            _log.Warning(
                "[NetNode] Steam payload too large for {SteamId} (protocol limit {Limit} bytes)",
                steamId,
                MaxProtocolLineChars);
            return Task.CompletedTask;
        }
        var bytes = encoded.Bytes;
        TrySendSteamPayload(_steamBridge, steamId, sendType, channel, bytes, null);
        return Task.CompletedTask;
    }

    private void TrySendSteamPayload(DeadCellsMultiplayerMod.ISteamP2PBridge bridge, ulong steamId,
        EP2PSend mode, int channel, byte[] bytes, SteamClientConnection? peer)
    {
        bool accepted;
        if (_batchSends)
        {
            // The background keepalive is independent of the frame pump.
            lock (_clientsLock)
            {
                if (_finalControlWrite != null || _disposed || !ReferenceEquals(bridge, _steamBridge) ||
                    (peer != null && !IsCurrentPeerLocked(peer)) || InboxFor(peer)?.SendClosed == true) return;
                var dest = _sendPeers?[peer?.AssignedId ?? 1];
                if (dest != null)
                {
                    if (dest.Closed && ReferenceEquals(dest.Peer, peer)) return;
                    FlushPeer(dest, NetTrafficDiagnostics.FlushReason.Urgent);
                }
                accepted = bridge.TrySend(steamId, mode, channel, bytes, out _);
            }
        }
        else if (peer == null)
            accepted = bridge.TrySend(steamId, mode, channel, bytes, out _);
        else
        {
            // Snapshot broadcasters may resume after a fast same-account rejoin. Fence
            // just the queue admission against slot replacement; the writer owns all I/O.
            lock (_clientsLock)
            {
                if (!IsCurrentPeerLocked(peer)) return;
                accepted = bridge.TrySend(steamId, mode, channel, bytes, out _);
            }
        }
        if (!accepted && mode != EP2PSend.k_EP2PSendUnreliable)
            RetireFailedSteamWrite(steamId, peer);
    }

    private int _clientWriteFailed;
    private int _steamEventPipeLost;

    // The transport worker reports SDK/pipe failures before processing the old account's
    // close. Capture that connection now; a delayed cleanup cannot touch its replacement.
    private void OnReliableSteamWriteFailed(ulong steamId)
    {
        if (steamId == 0)
        {
            if (Interlocked.Exchange(ref _steamEventPipeLost, 1) != 0) return;
            // Terminal event-pipe loss. Stop admissions on this
            // transport before allowing any of its reserved addresses to be released.
            _steamBridge?.Dispose();
            _ = _cts?.CancelAsync();
            if (_role == NetRole.Client)
            {
                RetireFailedSteamWrite(_steamHostId.m_SteamID, null);
                return;
            }
            List<SteamClientConnection> peers;
            lock (_clientsLock) peers = new(_steamClients.Values);
            foreach (var failed in peers) CleanupHostSteamClient(failed);
            lock (_clientsLock)
            {
                _steamClientIdsBySteam.Clear();
                lock (_usedClientIds) _usedClientIds.Clear();
            }
            NotifyHostLobbyLost();
            return;
        }
        SteamClientConnection? peer = null;
        if (_role == NetRole.Host)
        {
            lock (_clientsLock)
                if (_steamClientIdsBySteam.TryGetValue(steamId, out var id))
                    _steamClients.TryGetValue(id, out peer);
        }
        RetireFailedSteamWrite(steamId, peer);
    }

    private void RetireFailedSteamWrite(ulong steamId, SteamClientConnection? peer)
    {
        if (peer != null)
            _ = peer.RetireAfterWriteFailure(this);
        else if (_role == NetRole.Client && steamId == _steamHostId.m_SteamID &&
                 Interlocked.Exchange(ref _clientWriteFailed, 1) == 0)
            _ = Task.Run(() => { if (IsCurrentNetworkSession()) CleanupClient(); });
    }
}
