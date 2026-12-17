using System.Net.Sockets;
using TwinCells.Modes.SharedLoot;
using System.Text;
using Steamworks;
using DeadCellsMultiplayerMod.Network;

public sealed partial class NetNode
{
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

        if (IsPositionLine(trimmed))
            return true;

        return trimmed.StartsWith("MOTIONEDGE|", StringComparison.Ordinal) ||
               trimmed.StartsWith("ANIM|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("HEADANIM|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBSTATE|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBSTATE2|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBMOVE|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBDRAW|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("INTERELEVSTATE|", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsDroppableTcpRealtimeLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var trimmed = line.TrimStart();
        if (trimmed.Length == 0)
            return false;

        if (IsPositionLine(trimmed))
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
               trimmed.StartsWith("ANIM|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("HEADANIM|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBMOVE|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBDRAW|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("INTERELEVSTATE|", StringComparison.OrdinalIgnoreCase);
    }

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

        NetTrafficDiagnostics.TryFlush(_log, _role.ToString());

        if (transport.Role == NetRole.Host)
            return BroadcastLineSafe(line);

        if (transport.Kind == DeadCellsMultiplayerMod.Network.NetTransportKind.Steam && _steamBridge != null)
            return SendLineToSteamBridgeSafe(_steamHostId.m_SteamID, line, ResolveSteamSendType(line), GetSteamOutgoingChannel());

        return SendLineToStreamSafe(_stream, _sendLock, line);
    }

    internal async Task BroadcastLineSafe(string line)
    {
        if (PairWorldBlocked(_pairLink?.Peer, line)) return;
        if (IsReplayWorldLine(line))
        {
            Task sent;
            lock (_hostCacheSync)
                sent = PublishHostWorldLocked(line);
            await sent.ConfigureAwait(false);
            return;
        }
        bool tagged = NeedsBranchSupport(line);
        var bridge = _steamBridge;
        if (_useSteamTransport && bridge != null)
        {
            List<SteamClientConnection> steamSnapshot;
            lock (_clientsLock)
            {
                steamSnapshot = new List<SteamClientConnection>(_steamClients.Count);
                foreach (var c in _steamClients.Values)
                    steamSnapshot.Add(c);
            }
            if (steamSnapshot.Count == 0) return;
            var sendType = ResolveSteamSendType(line);
            var channel = SteamP2PChannelHostToClient;
            var encoded = ProtocolWire.EncodeLine(line, MaxProtocolLineChars);
            if (!encoded.Success)
            {
                _log.Warning("[NetNode] Rejected Steam broadcast: {Error}", encoded.Error);
                return;
            }
            var bytes = encoded.Bytes;
            var oldExit = ExitForPeer(line, false);
            var oldBytes = ReferenceEquals(line, oldExit) ? bytes : ProtocolWire.EncodeLine(oldExit, MaxProtocolLineChars).Bytes;
            foreach (var client in steamSnapshot)
            {
                if ((!tagged || client.BranchSupport) && !PairWorldBlocked(client, line))
                    TrySendSteamPayload(bridge, client.SteamId.m_SteamID, sendType, channel, client.BranchSupport ? bytes : oldBytes, client);
            }
            return;
        }

        List<ClientConnection> snapshot;
        lock (_clientsLock)
        {
            snapshot = new List<ClientConnection>(_clients.Count);
            foreach (var c in _clients.Values)
                snapshot.Add(c);
        }
        if (snapshot.Count == 0) return;
        var tasks = new Task[snapshot.Count];
        for (var i = 0; i < snapshot.Count; i++)
            tasks[i] = tagged && !snapshot[i].BranchSupport ? Task.CompletedTask : SendLineToClientSafe(snapshot[i], line);
        await Task.WhenAll(tasks).ConfigureAwait(false);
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

    internal sealed class TcpWriteQueue : IThreadPoolWorkItem
    {
        internal readonly Queue<TcpWrite> Pending = new();
        internal NetNode? Owner;
        internal byte[]? Buffer;
        internal Task Tail = Task.CompletedTask;
        internal Task? Retirement;
        internal int Count;
        internal int Chars;
        void IThreadPoolWorkItem.Execute() => _ = Owner!.DrainReliableTcp(this);
    }

    private TcpWriteQueue _tcpClientWrites = new();

    private Task SendLineToStreamSafe(NetworkStream? stream, SemaphoreSlim? sendLock, string line,
        ClientConnection? peer = null, long? queuedAdmission = null)
    {
        var admission = queuedAdmission ?? Volatile.Read(ref _pairAdmissionGeneration);
        if (stream == null || sendLock == null || _disposed || string.IsNullOrEmpty(line) || !PairWriteAllowed(admission, peer, line))
            return Task.CompletedTask;
        if (IsDroppableTcpRealtimeLine(line))
            return WriteTcpLine(stream, sendLock, line, peer, admission, realtime: true);

        return QueueReliableTcpLine(stream, sendLock, line, peer, admission);
    }

    private Task QueueReliableTcpLine(NetworkStream stream, SemaphoreSlim sendLock, string line,
        ClientConnection? peer, long admission,LootWalletSuffix wallet = default)
    {
        // Keep direct reliable traffic (including MOBDIE) bounded per connection. Only the
        // head of each FIFO can wait behind an in-flight realtime write on the socket.
        var queue = peer?.TcpWrites ?? _tcpClientWrites;
        lock (queue)
        {
            if (queue.Retirement != null) return queue.Retirement;
            int capacity = ProtocolWire.FramedLength(line) + wallet.Capacity;
            if (queue.Count >= 512 || capacity > 4 * MaxProtocolLineChars - queue.Chars)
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
                retirement = queue.Retirement;
            }
            Exception? failure = null;
            try
            {
                if (retirement == null && !await WriteTcpLine(write.Stream, write.Gate, write.Line,
                        write.Peer, write.Admission, realtime: false, queue,write.Wallet).ConfigureAwait(false) &&
                    !_disposed && _cts?.IsCancellationRequested != true)
                    lock (queue) retirement = RetireTcpWriterLocked(queue, write.Peer, write.Stream, "reliable write failed");
                if (retirement != null) await retirement.ConfigureAwait(false);
            }
            catch (Exception ex) { failure = ex; }
            lock (queue)
            {
                // Include the in-flight write in both bounds. Complete its own fence even if a
                // later line is parked. Enqueue can schedule again only after our last dequeue.
                queue.Chars -= write.Capacity;
                if (failure == null) write.Completion.SetResult();
                else write.Completion.SetException(failure);
                if (--queue.Count == 0) return;
            }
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
        ReadOnlyMemory<byte> bytes;
        if (writer != null && line.Length > 0 && ProtocolWire.FramedLength(line) + wallet.Capacity <= 8192 && Encoding.UTF8.GetByteCount(line) <= 8192 - wallet.Capacity - (line.EndsWith('\n') ? 0 : 1))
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
                locked = await sendLock.WaitAsync(0).ConfigureAwait(false);
                if (!locked) return true;
            }
            else
            {
                await sendLock.WaitAsync(token).ConfigureAwait(false);
                locked = true;
            }
            // A retired world is a successful discard. It must not retire the socket or its control FIFO.
            // A rejected RUNCOMMIT queues its ACK, then immediately retires PLAY. Let
            // that exact FIFO entry precede PAIR_EXIT, only on the original link and stream.
            if (!PairWriteAllowed(admission, peer, line) &&
                !(ReferenceEquals(stream, _stream) && ReferenceEquals(line, _pairLink?.ResyncAck)))
                return true;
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
            if (locked)
            {
                try { sendLock.Release(); } catch (ObjectDisposedException) { }
            }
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
        if (peer == null)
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
