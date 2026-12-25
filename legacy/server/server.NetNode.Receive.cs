using System.Text;
using DeadCellsMultiplayerMod;
using TwinCells.Network;
using TwinCells.Platform;

public sealed partial class NetNode
{
    private sealed class PendingReceiveFull(int count, string detail = "") : Exception
    {
        internal readonly int Count = count;
        internal readonly string Detail = detail;

        internal static PendingReceiveFull Animation(string reason, int actor, int count, int bytes, int chars) =>
            new(count, FormattableString.Invariant($" reason={reason} actor={actor} pendingNameBytes={bytes} incomingNameChars={chars}"));
    }

    internal void RetireClientReceive() => _clientReceive?.Retire();

    // Game thread only. No verdict means part 19 has not held this link.
    internal bool ManifestConsumeHeld;
    private long _lastEarlyMoveWarning;
    private bool _lateOrderedMob;

    internal bool TryConsumeEarlyMobMoves(out List<MobMoveSnapshot> moves)
    {
        // A single reader publishes ordered rows before any subsequent MOVE.
        // Keep the test and the take together so a STATE + MOVE cannot slip
        // between them. Release _sync before any gameplay or part callbacks.
        lock (_sync)
        {
            // A retry can move ordered work into typed queues after their consumers.
            // Keep FIX20's ordering until those rows have actually been consumed.
            if (_lateOrderedMob)
                _lateOrderedMob = _pendingMobRegistry.Count != 0 || _pendingMobStates.Count != 0 ||
                    _pendingMobAttacks.Count != 0 || _pendingMobDies.Count != 0 ||
                    _pendingMobHits.Count != 0 || _pendingMobDraws.Count != 0;
            if (_clientReceive?.OrderedMobCount > 0 || _lateOrderedMob)
            {
                ReceiveLog.DeferredMobMoves.Add();
                moves = EmptyListCache<MobMoveSnapshot>.Instance;
                return false;
            }
            return TryConsumeMobMoves(out moves);
        }
    }

    internal void WarnEarlyMoveFailure(Exception error)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_lastEarlyMoveWarning != 0 && now - _lastEarlyMoveWarning < System.Diagnostics.Stopwatch.Frequency * 3L)
            return;
        _lastEarlyMoveWarning = now;
        _log.Warning(error, "[MobSync] early move exception contained during queue recovery");
    }

    // Only the reader starts a generation. RestartSync serializes the cut with claims
    // and its FIFO callback. Tagged seed or graph may arrive before begin.
    private long _receiveRestartGeneration;
    private volatile bool _restartBarrierPending;
    internal bool RestartBarrierPending => _restartBarrierPending;

    // The reader raises a restart ahead of the lines still in the queue. A world line that fails
    // meanwhile belongs to the world being replaced: stale, not a setup failure of a live link.
    internal bool OldWorldCut => _role == NetRole.Client && (RestartPending || _restartBarrierPending);

    private void BeginReceiveRestart(string line)
    {
        _receiveRestartGeneration = Restart.Generation;
        // Moves have a single reader and never enter the FIFO. Cut their decoded
        // window here, then keep new-world moves hidden until the marker is applied.
        lock (_sync)
        {
            _pendingMobMoves.Clear();
            _restartBarrierPending = true;
        }
        var result = ClientReceive.PublishFence(line, out int count, out int bytes, retiresOldWorld: true);
        if (result == ReceiveInbox.Result.Accepted) FinishReceiveRestart();
        else if (result == ReceiveInbox.Result.Exhausted) FailReceive(null, line, count, bytes, 1);
    }

    private void FinishReceiveRestart()
    {
        lock (_sync)
        {
            ClearOrderedWorldReceiveLocked();
            foreach (var actor in _remotes.Values) actor.RetireWorld();
            _restartBarrierPending = false;
        }
    }

    private ReceiveInbox InboxFor(object? peer) => peer switch
    {
        ClientConnection tcp => tcp.Receive,
        SteamClientConnection steam => steam.Receive,
        _ => ClientReceive
    };

    // Allow a missed Steam heartbeat plus polling jitter. A display hint only. The reader,
    // keepalive and the transport still own the actual end of a connection.
    internal bool WaitingForLine()
    {
        if (!IsAlive || PairPartnerOutside || IsSupersededNetworkSession()) return false;
        long now = MotionNow();
        static bool Quiet(ReceiveInbox inbox, long now)
        {
            long last = Volatile.Read(ref inbox.LastLine);
            return last > 0 && now - last >= 10 * System.Diagnostics.Stopwatch.Frequency;
        }
        if (!IsHost)
            return Volatile.Read(ref _receiveClientClosed) == 0 && _clientReceive is { } inbox && Quiet(inbox, now);
        lock (_clientsLock)
        {
            foreach (var peer in _clients.Values)
                if (peer.HandshakeComplete && !peer.Refused && Quiet(peer.Receive, now)) return true;
            foreach (var peer in _steamClients.Values)
                if (peer.HandshakeComplete && !peer.Retired && Quiet(peer.Receive, now)) return true;
        }
        return false;
    }

    private static bool IsTerminal(string line) =>
        line.Equals("KICK", StringComparison.Ordinal) || line.Equals("BYE", StringComparison.OrdinalIgnoreCase);

    private static ReadOnlySpan<char> InnerMobLine(string line)
    {
        if (!line.StartsWith("MOBEPOCH|", StringComparison.Ordinal)) return line;
        var envelope = line.AsSpan(9);
        int end = envelope.IndexOf('|');
        return end is >= 0 and <= 192 ? envelope[(end + 1)..] : default;
    }

    private static bool IsMobMove(string line) => IsMoveBody(InnerMobLine(line));

    // Both movement forms are disposable, whatever ticket is in front of them.
    private static bool IsMoveBody(ReadOnlySpan<char> body) =>
        body.StartsWith("MOBMOVE|", StringComparison.OrdinalIgnoreCase) ||
        body.StartsWith(MobMoveBinary.MoveTag, StringComparison.OrdinalIgnoreCase);

    internal static string ReceiveKind(string line)
    {
        var body = InnerMobLine(line);
        if (body.Length > 0 && char.IsAsciiDigit(body[0])) return "pose";
        int end = body.IndexOf('|');
        return body[..Math.Min(end < 0 ? body.Length : end, 32)].ToString();
    }

    // One actual transport handoff per framed line. The terminal receipt is deliberately
    // returned to EOF separately; it is never reported as waiting for queue capacity.
    private ValueTask DispatchTransportLine(string line, int? senderId, object? peer) =>
        DispatchReceivedLine(line, MotionNow(), senderId, peer);

    private ValueTask DispatchReceivedLine(string line, long arrival, int? senderId, object? peer)
    {
        long framedAt = arrival;
        // Stamp the local cut as the line is framed, before any peer lock or observer.
        if (line.Length > 0)
        {
            char prefix = line[0];
            if (prefix is 'P' or 'p' && line.StartsWith("PDOWN|", StringComparison.OrdinalIgnoreCase))
                arrival = DownedFrame;
            else if (prefix is 'L' or 'l' && line.StartsWith("LEVEL|", StringComparison.OrdinalIgnoreCase))
                arrival = LegacyLevelFrame;
        }
        long epoch = arrival is DownedFrame or LegacyLevelFrame
            ? Volatile.Read(ref _downedWorld)
            : Volatile.Read(ref _positionWorld);
        if (RestartPending) epoch = -1;
        if (IsSupersededNetworkSession()) return default;
        var inbox = InboxFor(peer);
        if (!inbox.BeginRead()) return default;
        var previousArrival = ReceiveLog.ReaderArrival;
        ReceiveLog.ReaderArrival = framedAt;
        try
        {
            if (peer != null)
            {
                lock (_clientsLock)
                    if (!IsCurrentPeerLocked(peer) || peer is ClientConnection { Refused: true } or SteamClientConnection { Retired: true })
                        return default;
            }
            if (line.Length != 0) Volatile.Write(ref inbox.LastLine, framedAt);
            LinkQuality.Transport.Set(_useSteamTransport ? 2 : 1);
            if (ModuleHost.ActiveSwitches is { Probe: true, RxDrop: not 0 } switches &&
                IsDroppableTcpRealtimeLine(line) && ResolveSteamSendType(line) == Steamworks.EP2PSend.k_EP2PSendUnreliable &&
                inbox.DropRealtime(switches.RxDrop, IsPositionLine(line))) return default;
            if (TwinCells.Modes.SharedLoot.LootWire.Family(line))
            {
                long generation = Volatile.Read(ref _pairAdmissionGeneration);
                if (LootLink is not { LootOff: false } link || !ReferenceEquals(link.Peer, peer) ||
                    !TwinCells.Modes.SharedLoot.LootWire.FramedSize(line, out int cost)) return default;
                if (inbox.AdmitLoot(line, cost, line.IndexOf('|'), generation, out int heldLoot, out int bytesLoot)
                    == ReceiveInbox.Result.Exhausted) FailReceive(peer, line, heldLoot, bytesLoot, senderId);
                return default;
            }
            NoteIncomingHandshakeLine(line);
            if (peer is ClientConnection { HelloFramed: false } joining && IsHello(line)) joining.HelloFramed = true;
            if (line[0] is 'P' or 'W') ObservePairFrame(line, peer);
            if (PairWorldBlocked(peer, line)) return default;
            // LSEED and LGRAPH can publish at framing while RUNCOMMIT is still in the FIFO.
            if (line[0] == 'R' && line.StartsWith(RunCommitPrefix, StringComparison.Ordinal))
                ObserveRunRoomBoundary(line);
            var admission = AdmitTransportLine(inbox, line, arrival, epoch, senderId, peer);
            return admission.IsCompletedSuccessfully ? admission : ReceiveLog.ObserveAdmission(admission, _log, inbox.Count);
        }
        finally
        {
            ReceiveLog.ReaderArrival = previousArrival;
            inbox.EndRead();
        }
    }

    private ValueTask AdmitTransportLine(ReceiveInbox inbox, string line, long arrival, long epoch, int? senderId, object? peer)
    {
        if (line.Length > 0 && line[0] == 'S' && line.StartsWith(TwinCells.Story.StoryWire.Prefix, StringComparison.Ordinal))
        {
            AdmitStory(inbox, line, senderId, peer);
            return default;
        }
        // PT3R's managed authority caches must release a game thread waiting inside a
        // load. Split the pose window on these records even when the worker consumes them.
        var previousRestart = _receiveRestartGeneration;
        // Pair controls keep their framed position and byte charge, including during a door or restart.
        if (!IsPairLine(line) && DispatchAuthorityOrFastPath(line, senderId, peer))
        {
            if (previousRestart == _receiveRestartGeneration && line[0] is 'L' or 'R' or 'H' &&
                (IsReplayWorldLine(line) || line.StartsWith("RESTART|", StringComparison.Ordinal)) &&
                inbox.PublishFence(line, out int held, out int size) == ReceiveInbox.Result.Exhausted)
                FailReceive(peer, line, held, size, senderId);
            return default;
        }
        if (line.Equals("PING", StringComparison.OrdinalIgnoreCase))
        {
            lock (_sync) _hasRemote = true;
            return default;
        }
        if (line[0] == 'T')
        {
            int end = line.AsSpan().IndexOfAny('|', ' ');
            var kind = end < 0 ? line : end <= 9 ? line[..end] : string.Empty;
            if (kind is "TC1.HB" or "TC1.LIFE" or "TC1.STALL")
            {
                ReceiveLog.Notice(_log, kind, senderId ?? 1, line[..Math.Min(line.Length, 512)]);
                return default;
            }
        }

        int actor = 0;
        long sequence = 0;
        long pairedGeneration = 0;
        string? world = null;
        ReceiveInbox.PoseStamp stamp = default;
        if (arrival is DownedFrame or LegacyLevelFrame)
            stamp = new(arrival, epoch, 0, 0, 0, 0, -1);
        else if (IsMotionEdge(line))
            stamp = new(arrival, epoch, 0, 0, 0, 0, -1);
        else if (HasPositionPrefix(line))
        {
            pairedGeneration = PairedPositionGeneration;
            if (epoch != Volatile.Read(ref _positionWorld) || RestartPending || !TryParsePositionLine(line, senderId, out int id, out double x, out double y,
                out int direction, out bool hasDir, out world, out sequence, out long segment, out long slotBase, out long? generation, out long senderClock) ||
                (generation.HasValue && generation.Value != pairedGeneration))
            {
                // A stale/future generation must never advance the inbox sequence watermark.
                ReceiveLog.PoseDrop();
                return default;
            }
            // Keep the original level even when a long or unkeyed line must use the FIFO.
            stamp = new(arrival, epoch, segment, peer == null ? slotBase : 0, x, y, senderClock)
            {
                Parsed = new(id, direction, hasDir, world, sequence, generation)
            };
            if (hasDir && sequence > 0)
            {
                if (peer is ClientConnection { HandshakeComplete: true } or SteamClientConnection { HandshakeComplete: true })
                    actor = senderId!.Value;
                else if (peer == null && Volatile.Read(ref _clientBaselineReceived) != 0 && id is >= 1 and <= 4 && id != ID)
                    actor = id;
                // Long or unkeyed poses keep their FIFO position but still share the actor's order checks.
                if (line.Length > 256 || world?.Length > MaxIdentityFieldChars) world = null;
            }
        }
        bool handshake = line.StartsWith("HELLO", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("WELCOME", StringComparison.OrdinalIgnoreCase);
        var result = inbox.Admit(line, actor, world, sequence, handshake, IsTerminal(line), out int count, out int bytes, stamp, pairedGeneration);
        if (result == ReceiveInbox.Result.Superseded) ReceiveLog.Coalesced();
        else if (result == ReceiveInbox.Result.PoseEvicted) ReceiveLog.PoseDrop();
        else if (result == ReceiveInbox.Result.Exhausted) FailReceive(peer, line, count, bytes, senderId);
        return default;
    }

    private void FailReceive(object? peer, string line, int count, int bytes, int? senderId, PendingReceiveFull? pending = null)
    {
        if (!InboxFor(peer).ReportFailure()) return;
        ReceiveLog.Exhausted(_log, ReceiveKind(line), count, bytes, Encoding.UTF8.GetByteCount(line) + 1, senderId ?? 1, pending?.Count ?? 0, pending?.Detail ?? "");
        var idle = InboxFor(peer).Retire();
        _ = Task.Run(async () =>
        {
            await idle.ConfigureAwait(false);
            if (peer != null) CloseReplayPeer(peer);
            else if (_useSteamTransport) CleanupClient();
            else CloseClientConnection(); // releases the reader; its finally owns client cleanup
        });
    }

    // Sample only after a budget stop. Do not claim a head, probe the loot fence
    // or advance either round-robin cursor. Never nest the peer and inbox locks.
    internal bool HasQueuedReceive()
    {
        if (!IsCurrentNetworkSession()) return false;
        if (_role != NetRole.Host) return _clientReceive?.Count > 0;
        foreach (int id in ClientIds)
        {
            object? peer;
            lock (_clientsLock)
                peer = _useSteamTransport ? _steamClients.GetValueOrDefault(id) : _clients.GetValueOrDefault(id);
            if (peer != null && InboxFor(peer).Count > 0) return true;
        }
        return false;
    }

    // One reader per connection, up to three host slots. A seat is not released while
    // its game callback is executing. A slow callback never holds the admission lock.
    internal string? RunOneReceive(bool controlOnly)
    {
        if (!IsCurrentNetworkSession()) return null;
        if (_role != NetRole.Host)
            return _clientReceive == null ? null : ApplyOne(_clientReceive, null, 1, controlOnly);
        ref int next = ref (controlOnly ? ref _nextControlSlot : ref _nextReceiveSlot);
        for (int n = 0; n < ClientIds.Length; n++)
        {
            int id = ClientIds[next];
            next = (next + 1) % ClientIds.Length;
            object? peer;
            lock (_clientsLock)
                peer = _useSteamTransport ? _steamClients.GetValueOrDefault(id) : _clients.GetValueOrDefault(id);
            if (peer == null) continue;
            var kind = ApplyOne(InboxFor(peer), peer, id, controlOnly);
            if (kind != null) return kind;
        }
        return null;
    }

    // The first blocked seat labels a turn. Another seat or critical action may
    // still make progress, so only the pump can commit the stop and arm a retry.
    internal bool FenceHeadIsExit;
    private string? BlockAtFence(ReceiveInbox inbox, ReceiveInbox.Item head)
    {
        if (ReceiveLog.BlockedItems == 0) FenceHeadIsExit = head.Line[0] is 'E' or 'e';
        return inbox.Blocked(head);
    }

    private string? ApplyOne(ReceiveInbox inbox, object? peer, int senderId, bool controlOnly)
    {
        var pending = LootEffectsPending;
        if (!inbox.TakeBeforeFence(controlOnly, pending != null, out var item))
        {
            if (item == null) return null;
            var fencedHead = item;
            // A claim or its receipt addresses an already published actor. At the FIFO head
            // it needs no prior mob presentation. Keep death, authority, interaction and exit fences.
            bool earlier = TwinCells.Modes.SharedLoot.LootWire.PickupRecord(item.Line)
                ? HasPendingLootEffects(true) : pending!();
            // Only the ordinary pass owns the 100 ms fallback and the exceptions
            // for prerequisites. A retry can release only a genuinely clear head.
            if (earlier && MainThreadPump.RetryingFence) return BlockAtFence(inbox, fencedHead);
            if (inbox.WaitForLootEffect(earlier, Environment.TickCount64))
            {
                bool tookRegistry = WaitingForLootBossExit() && inbox.TryTakeBossRegistry(out item);
                if (!tookRegistry && (TwinCells.Modes.SharedLoot.SharedLootRun.PendingCellReply(this) is not { } reply ||
                    !inbox.TryTakePrerequisite(reply,out item))) return BlockAtFence(inbox, fencedHead);
            }
            else
            {
                  // Exit validation and an already-earned cell still own the cut.
                  // Drain independent traffic while the normal native exit handler
                  // decides. An absent mob by itself can never retain this head.
                  if (earlier && HasQueuedLootExit())
                  {
                      if (!inbox.TryTakeDuringExit(TwinCells.Modes.SharedLoot.SharedLootRun.PendingCellReply(this),out item)) return BlockAtFence(inbox, fencedHead);
                  }
                  else if (!inbox.TryTake(controlOnly, out item)) return null;
            }
        }
        string line = item!.Line;
        try
        {
            if (MainThreadPump.RetryingFence)
            {
                if (item.OrderedMob && _role == NetRole.Client) _lateOrderedMob = true;
                MainThreadPump.RecordFenceItem(item.PublishedAuthority || item.RetiresOldWorld ||
                    IsReplayWorldLine(line) || line.StartsWith("EXITCOMMIT|", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("LEVEL|", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("PDOWN|", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("RESTART|", StringComparison.OrdinalIgnoreCase));
            }
            ReceiveLog.Age.Observe((MotionNow() - item.Arrival) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            inbox.Released(item);
            if (item.PublishedAuthority)
            {
                if (item.RetiresOldWorld)
                    lock (RestartSync) FinishReceiveRestart();
                return line;
            }
            if (peer is ClientConnection { Refused: true } or SteamClientConnection { Retired: true }) return "retired";
            if (item is ReceiveInbox.Control control)
            {
                switch (control.Payload)
                {
                    case StoryDelivery story: ApplyStory(story, senderId, peer); return line;
                    case StoryReplayDelivery replay: ApplyStoryReplay(replay, peer); return line;
                }
            }
            if (item.LootTagLength != 0 || TwinCells.Modes.SharedLoot.LootWire.Family(line))
            {
                if (item.Stamp.Epoch == Volatile.Read(ref _pairAdmissionGeneration) && LootLink is { LootOff: false } link && ReferenceEquals(peer, link.Peer))
                    TwinCells.Modes.SharedLoot.SharedLootRun.Receive(this, link, senderId, line, item.LootTagLength);
                else if (PairWorldBlocked(peer,line)) return "retired";
                return line;
            }
            if (PairWorldBlocked(peer, line)) return "retired";
            if (IsPairLine(line))
            {
                ApplyPairLine(line, peer);
                return line;
            }
            if (line.StartsWith("MOB", StringComparison.OrdinalIgnoreCase) && TryBufferMobTraffic(line, senderId))
                return line;
            if (!HandleFramedLine(item, senderId, peer, out string? forward))
            {
                if (peer == null && IsTerminal(line)) _hostLeft = true;
                if (peer is ClientConnection tcp && line.StartsWith("HELLO", StringComparison.OrdinalIgnoreCase)
                    && tcp.TryMarkRefused() && tcp.ReceiveCancellation is { } cancellation)
                    ScheduleRefusedTcpPeerClose(cancellation, cancellation.Token);
                else if (_useSteamTransport)
                {
                    if (peer != null) CleanupHostSteamClient((SteamClientConnection)peer);
                    else CleanupClient();
                }
                else if (!IsTerminal(line))
                {
                    if (peer is ClientConnection failed) failed.Dispose();
                    else CloseClientConnection();
                }
            }
            else if (forward != null)
            {
                if (peer is ClientConnection tcp) ForwardLineToOtherClients(tcp, forward);
                else if (peer is SteamClientConnection steam) ForwardLineToOtherSteamClients(steam, forward);
            }
        }
        catch (PendingReceiveFull full)
        {
            inbox.KeepDepth(out int count, out int bytes);
            FailReceive(peer, line, count, bytes, senderId, full);
        }
        catch (Exception ex) { _log.Warning("[NetNode] HandleLine(main-thread) failed: {msg}", ex.Message); }
        finally { inbox.Applied(); }
        return line;
    }
}
