using System.Globalization;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.AdvancedCoop;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using DeadCellsMultiplayerMod.Network;
using TwinCells.Difficulty;

public sealed partial class NetNode
{

    // The move queue is latest per generation/id. Ordered decoded queues reject a whole
    // chunk on exhaustion so the receiving connection can close with a diagnostic.
    // PDOWN coalesces per sender and ATK keeps its newest window: neither closes the link.
    private const int PendingMobStateLimit = 8192;
    private const int PendingMobMoveLimit = 8192;
    private const int PendingMobHitLimit = 2048;
    private const int PendingMobDieLimit = 2048;
    private const int PendingMobAttackLimit = 2048;
    private const int PendingMobDrawLimit = 4096;
    private const int PendingAttackLimit = 1024;
    private const int PendingControlStateLimit = 256;
    private const int PendingInteractionLimit = 512;
    private const int PendingBossCineLimit = 64;
    private const int MaxProtocolLineChars = 1_100_000;
    private const int MaxIdentityFieldChars = 128;

    private static void AppendBoundedLocked<T>(List<T> target, IReadOnlyList<T> items, int maxCount)
    {
        if (items == null || items.Count == 0 || maxCount <= 0)
            return;

        var firstIncoming = Math.Max(0, items.Count - maxCount);
        var incomingCount = items.Count - firstIncoming;
        var overflow = target.Count + incomingCount - maxCount;
        if (overflow > 0)
        {
            if (overflow >= target.Count)
                target.Clear();
            else
                target.RemoveRange(0, overflow);
        }

        for (var i = firstIncoming; i < items.Count; i++)
            target.Add(items[i]);
    }

    private static void AppendBoundedLocked<T>(PendingQueue<T> target, IReadOnlyList<T> items, int maxCount)
    {
        target.AppendBounded(items, maxCount);
    }

    private void AppendLatestMobMovesLocked(IReadOnlyList<MobMoveSnapshot> moves)
    {
        if (moves == null || moves.Count == 0)
            return;

        for (var i = 0; i < moves.Count; i++)
        {
            var move = moves[i];
            // Movement is disposable presentation traffic. If the consumer is stalled, keeping a
            // complete history is actively harmful: the game thread would spend time applying
            // positions that are already obsolete. Start a fresh latest-only window at the bound.
            _pendingMobMoves.Upsert((move.Generation, move.Index), move);
        }
    }

    private static void AddBoundedLocked<T>(List<T> target, T item, int maxCount)
    {
        if (maxCount <= 0)
            return;
        if (target.Count >= maxCount)
            target.RemoveRange(0, target.Count - maxCount + 1);
        target.Add(item);
    }

    private static void AddBoundedLocked<T>(PendingQueue<T> target, T item, int maxCount)
    {
        target.AddBounded(item, maxCount);
    }

    /// <summary>
    /// Lines that can be fully handled on the network thread, without hopping to the game thread.
    /// </summary>
    /// <remarks>
    /// Preserve the receive-age and wire-epoch observation points on the reader. Only disposable
    /// mob movement and the managed authority needed to wake a synchronous load bypass the FIFO.
    /// </remarks>
    internal bool TryHandleFastPathLine(string line, int? senderId)
    {
        if (IsSupersededNetworkSession())
            return true;
        if (string.IsNullOrEmpty(line))
            return false;

        if (TryHandleMobTrafficFastPath(line, senderId))
            return true;

        if ((line[0] == 'L' || line[0] == 'R') && TryHandleRestartTraffic(line, senderId))
            return true;

        if (_role == NetRole.Host)
            return TryHandleHostFastPathLine(line, senderId);

        if (_role != NetRole.Client)
            return false;

        // A newly connected peer may see live broadcast data while its post-restart replay
        // waits for the host world. Its baseline is ordered before admissible ordinary state.
        if (Volatile.Read(ref _clientBaselineReceived) == 0 && IsReplayWorldLine(line))
            return true;

        return TryHandleClientFastPathLine(line);
    }

    // The outer receive hook is installed before the wire-epoch prefix on this method.
    // Keep an actual call site when Harmony compiles that outer replacement.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal bool TryHandleMobTrafficFastPath(string line, int? senderId)
    {
        if (!IsMobMove(line)) return false;
        // An epoch envelope still goes through wire validation. A move with no
        // matching decoder has no reliable side effect and needs no FIFO slot.
        TryBufferMobTraffic(line, senderId);
        return true;
    }

    private bool TryBufferMobTraffic(string line, int? senderId)
    {
        // A host relaying another peer's MOBEVENT die must keep its position in the ordered
        // forward stream, so that one case stays on the main-thread path.
        if (_role == NetRole.Host && InnerMobLine(line).StartsWith("MOBEVENT|", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var forceSenderId = _role == NetRole.Host && senderId.HasValue;
            if (!TryHandleMobTrafficLineCore(line, senderId, forceSenderId, out _))
                return false;

            NetNodeMobTrafficStats.RecordFastPathLine();
            NetTrafficDiagnostics.TryFlush(_log, _role.ToString());
            return true;
        }
        catch (PendingReceiveFull) { throw; }
        catch (Exception ex)
        {
            // A malformed mob packet must never tear down the receive loop.
            _log.Warning("[NetNode] Mob fast-path line handling failed: {msg}", ex.Message);
            return true;
        }
    }

    // The prefix owns these values until the synchronous enqueue finishes. No cache keyed by
    // line, no lookup on a different thread and no reuse during a nested receive.
    internal sealed class DecodedMobTraffic
    {
        internal List<MobStateSnapshot>? States;
        internal List<MobMoveSnapshot>? Moves;
        internal List<MobEventUpdate>? Events;
        internal List<MobDraw>? Draws;
        internal MobAttack Attack;
        internal MobHit Hit;
        internal MobDie Die;

        internal void Clear()
        {
            States=null; Moves=null; Events=null; Draws=null;
            Attack=default; Hit=default; Die=default;
        }
    }

    /// <summary>
    /// Shared handling for every MOB* protocol line. Pure parse plus a bounded enqueue; safe to run
    /// on either the network thread or the game thread.
    /// </summary>
    // Keep a patchable call from the fast path and the ordered reader even after tiering.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal bool TryHandleMobTrafficLineCore(string line, int? senderId, bool forceSenderId, out string? forwardLine)
        => ApplyMobTraffic(line, senderId, forceSenderId, out forwardLine, null);

    // Unwrapped calls (epoch patch disabled) still parse here. The epoch prefix passes the
    // validated records directly and holds _sync until the same bounded queues have copied them.
    internal bool ApplyMobTraffic(string line, int? senderId, bool forceSenderId, out string? forwardLine,
        DecodedMobTraffic? decoded)
    {
        forwardLine = null;

        if (line.StartsWith("MOBSTATE2|", StringComparison.OrdinalIgnoreCase))
        {
            var parsedStates = decoded?.States ?? new List<MobStateSnapshot>();
            if (decoded != null || MobWireBinary.TryParseMobStatesBase64(line["MOBSTATE2|".Length..].TrimEnd('\r', '\n'), parsedStates))
            {
                MobSyncTrace.RecordWireReceive("state", parsedStates.Count, line.Length);
                lock (_sync)
                {
                    // MOBSTATE packets are often split into multiple wire lines when a level has
                    // many mobs. The old client path replaced the pending list with each incoming
                    // packet, so after level transitions the client only consumed the final chunk
                    // of the host's bootstrap/full-resync. First Prison worked because it usually
                    // fit in one packet; bigger next levels did not. Always append and let
                    // TryConsumeMobStates swap/clear the accumulated frame batch. Generation checks
                    // in MobSync still reject stale old-level states.
                    if (parsedStates.Count > 0)
                        AppendBoundedLocked(_pendingMobStates, parsedStates, PendingMobStateLimit);

                    _hasRemote = true;
                }
            }

            return true;
        }

        if (line.StartsWith("MOBSTATE|", StringComparison.OrdinalIgnoreCase))
        {
            var parsedStates = decoded?.States ?? ParseMobStatesPayload(line["MOBSTATE|".Length..]);
            if (parsedStates.Count == 0) return true;
            MobSyncTrace.RecordWireReceive("state", parsedStates.Count, line.Length);
            lock (_sync)
            {
                // MOBSTATE packets can be chunked. Appending on the client is required so a
                // full next-level mob bootstrap is consumed as one accumulated frame batch instead
                // of keeping only the last chunk.
                AppendBoundedLocked(_pendingMobStates, parsedStates, PendingMobStateLimit);
                _hasRemote = true;
            }
            return true;
        }

        if (line.StartsWith("MOBREG|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Host)
                return true;

            var payload = line["MOBREG|".Length..];
            if (TryParseMobRegistryPayload(payload, out var parsedRegistry) && parsedRegistry.Count > 0)
            {
                lock (_sync)
                {
                    AppendBoundedLocked(_pendingMobRegistry, parsedRegistry, PendingMobStateLimit);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("MOBMOVE|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role != NetRole.Host)
            {
                var parsedMoves = decoded?.Moves ?? ParseMobMovesPayload(line["MOBMOVE|".Length..]);
                lock (_sync)
                {
                    if (parsedMoves.Count > 0)
                    {
                        MobSyncTrace.RecordWireReceive("move", parsedMoves.Count, line.Length);
                        AppendLatestMobMovesLocked(parsedMoves);
                        _hasRemote = true;
                    }
                }
            }
            return true;
        }

        if (line.StartsWith("MOBHIT|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role != NetRole.Host)
                return true;

            var hit = decoded?.Hit ?? default;
            if (decoded != null || TryParseMobHitPayload(line["MOBHIT|".Length..], senderId, forceSenderId, out hit))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingMobHits, hit, PendingMobHitLimit);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("MOBDIE|", StringComparison.OrdinalIgnoreCase))
        {
            // Death is host-authoritative. A client may report damage intent, never a completed
            // death; do not enqueue or relay a spoofed/stale client MOBDIE to other peers.
            if (_role == NetRole.Host)
                return true;

            var die = decoded?.Die ?? default;
            if (decoded != null || TryParseMobDiePayload(line["MOBDIE|".Length..], senderId, forceSenderId, out die))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingMobDies, die, PendingMobDieLimit);
                    _hasRemote = true;
                }

            }
            return true;
        }

        if (line.StartsWith("MOBDRAW|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role != NetRole.Host)
                return true;

            var draws = decoded?.Draws ?? default;
            if (decoded != null || TryParseMobDrawPayload(line["MOBDRAW|".Length..], senderId, forceSenderId, out draws))
            {
                lock (_sync)
                {
                    AppendBoundedLocked(_pendingMobDraws, draws!, PendingMobDrawLimit);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("MOBEVENT|", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = decoded?.Events ?? ParseMobEventsPayload(line["MOBEVENT|".Length..]);
            var effectiveUserId = forceSenderId && senderId.HasValue ? senderId.Value : (senderId ?? 0);
            var hasDieToForward = false;
            if (parsed.Count > 0)
            {
                lock (_sync)
                {
                    foreach (var u in parsed)
                    {
                        if (u.Events == null)
                            continue;
                        foreach (var ev in u.Events)
                        {
                            if (string.IsNullOrEmpty(ev))
                                continue;
                            if (ev.StartsWith("attack|", StringComparison.Ordinal) && _role != NetRole.Host)
                            {
                                if (TryParseMobAttackEvent(ev, u.Index, u.X, u.Y, u.Dir, u.Type, u.Generation, out var attack))
                                    AddBoundedLocked(_pendingMobAttacks, attack, PendingMobAttackLimit);
                            }
                            else if (ev.StartsWith("hit|", StringComparison.Ordinal))
                            {
                                if (TryParseMobHitEvent(ev, u.Index, u.X, u.Y, effectiveUserId, u.Type, u.Generation, out var hit))
                                {
                                    AddBoundedLocked(_pendingMobHits, hit, PendingMobHitLimit);
                                }
                            }
                            else if (ev == "die")
                            {
                                var die = new MobDie(effectiveUserId, u.Index, u.X, u.Y, u.Generation, u.Type);
                                AddBoundedLocked(_pendingMobDies, die, PendingMobDieLimit);
                                if (_role == NetRole.Host && senderId.HasValue)
                                    hasDieToForward = true;
                            }
                        }
                    }
                    _hasRemote = true;
                }
                if (hasDieToForward)
                    forwardLine = line;
            }
            return true;
        }

        if (line.StartsWith("MOBATK|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Host)
                return true;

            var attack = decoded?.Attack ?? default;
            if (decoded != null || TryParseMobAttackPayload(line["MOBATK|".Length..], out attack))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingMobAttacks, attack, PendingMobAttackLimit);
                    _hasRemote = true;
                }
            }
            return true;
        }

        return false;
    }

    private static bool TryReadBufferedLine(ReadOnlySpan<char> buffer, ref int head, int scan, out string line)
    {
        scan = Math.Max(head, scan);
        int lf = buffer[scan..].IndexOf('\n');
        int next = lf < 0 ? buffer.Length : scan + lf + 1;
        // Include LF as ProtocolWire.EncodeLine does. A following line in the same
        // read must not count towards this one's limit.
        if (next - head > MaxProtocolLineChars)
            throw new InvalidDataException($"Incoming protocol line exceeded {MaxProtocolLineChars} characters.");
        if (lf < 0)
        {
            line = string.Empty;
            return false;
        }
        line = buffer[head..(next - 1)].Trim().ToString();
        head = next;
        return true;
    }

    private static string ClampProtocolText(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || maxChars <= 0)
            return string.Empty;
        return value.Length <= maxChars ? value : value[..maxChars];
    }

    // The existing relay identifies senders by slot. Keep its outgoing sequence monotonic
    // across slot reuse, while duplicates from one connection still map to the same number.
    private struct InteractionSequence
    {
        private long high, offset;
        private bool retired;

        internal void Retire() => retired = true;

        internal long Project(long sequence)
        {
            if (retired)
            {
                offset = sequence <= high ? high - sequence + 1 : 0;
                retired = false;
            }
            if (sequence > long.MaxValue - offset) return -1;
            var value = sequence + offset;
            high = Math.Max(high, value);
            return value;
        }
    }

    private (InteractionSequence Plate, InteractionSequence Elevator)[]? _interactionSequences;

    private long ProjectInteractionSequenceLocked(int id, long sequence, bool plate)
    {
        if (!IsHost || sequence <= 0 || id < 2 || id > 4) return sequence;
        var streams = _interactionSequences ??= new (InteractionSequence, InteractionSequence)[MaxClientSlots+2];
        return plate ? streams[id].Plate.Project(sequence) : streams[id].Elevator.Project(sequence);
    }

    internal bool HandleLine(string line, int? senderId, out string? forwardLine)
    {
        forwardLine = null;
        var forceSenderId = _role == NetRole.Host && senderId.HasValue;

        if (line.Length >= "HEADANIM|".Length && line[0] is ('H' or 'h') &&
            line.StartsWith("HEADANIM|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            ParseHeadAnimPayload(payload, out var parsedId, out var animName);
            var effectiveId = ResolvePlayerId(parsedId, senderId, forceSenderId);
            if (effectiveId.HasValue)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.HeadAnim = animName;
                    state.HasHeadAnim = true;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildHeadAnimLine(effectiveId.Value, animName);
            }
            return true;
        }

        if (line.StartsWith("INTERCHEST|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line.AsSpan("INTERCHEST|".Length);
            if (TryParseInterTreasureChestPayload(payload, out var ev) && AdmitInteraction(ev.LevelId,ev.Branch,senderId))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterTreasureChestEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = FixtureFrame(ev.LevelId, ev.X, ev.Y, RelayedChestFrame, string.Empty, false, ev.Branch);
            }
            return true;
        }

        if (line.StartsWith("ID|"))
        {
            if (_role == NetRole.Host || Volatile.Read(ref _clientBaselineReceived) == 0)
                return true;

            var part = line["ID|".Length..];
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
            {
                // A baseline already proves a compatible WELCOME. Only an assigned guest ID
                // completes LAN admission; unrelated packets can set HasRemote before this.
                if (parsedId == 1 || !IsPlayerId(parsedId) || (!_useSteamTransport &&
                    Interlocked.CompareExchange(ref _tcpClientHandshake, TcpHandshakeComplete, 0) == TcpHandshakeExpired))
                    return true;
                ID = parsedId;
                lock (_sync)
                {
                    _hasRemote = true;
                    _connectedClientCount = 1;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = 1;
                }
                _log.Information("[NetNode] Assigned ID {Id}", ID);
                if (!_useSteamTransport)
                {
                    MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:client-connected", () =>
                    {
                        if (!IsCurrentNetworkSession())
                            return;
                        LobbySession.SetRole(_role);
                        LobbySession.NotifyRemoteConnected(_role);
                    });
                }
            }
            return true;
        }

        if (line.StartsWith("WELCOME", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Client && RejectIncompatiblePeer(line, "WELCOME"))
                return false;
            if (_role == NetRole.Client)
            {
                _pairWelcome = true;
                ApplyRemoteLobbyLaunchMode();
                ShowReceivedDifficultyOffer();
            }
            lock (_sync) _hasRemote = true;
            return true;
        }

        if (line.StartsWith("HELLO", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Client)
                return true;

            if (RejectIncompatiblePeer(line, "HELLO"))
                return false;

            if (_role == NetRole.Host && senderId.HasValue)
                CompleteHostHandshake(senderId.Value);

            lock (_sync) _hasRemote = true;
            if (_role == NetRole.Host && _useSteamTransport && senderId.HasValue)
            {
                SteamClientConnection? steamConnection = null;
                lock (_clientsLock)
                {
                    _steamClients.TryGetValue(senderId.Value, out steamConnection);
                }

                if (steamConnection != null)
                    _ = Task.Run(() => SendInitialStateToSteamClient(steamConnection, forceSend: true));
            }
            return true;
        }

        if (line.StartsWith("PING", StringComparison.OrdinalIgnoreCase))
        {
            lock (_sync) _hasRemote = true;
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.CommitTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.CommitTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchCommitPayload(payload);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.AckTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.AckTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchAckPayload(payload);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.ExecuteTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.ExecuteTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchExecutePayload(payload);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.QueuedTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.QueuedTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchQueuedPayload(payload);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.ReadyTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.ReadyTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLevelReadyPayload(payload);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.CancelTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.CancelTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchCancelPayload(payload);
            return true;
        }

        if (line.StartsWith("SEED|"))
        {
            var partsSeed = line.Split('|');
            if (partsSeed.Length >= 4 &&
                int.TryParse(partsSeed[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sequence) &&
                int.TryParse(partsSeed[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hostSeed))
            {
                var launchKind = partsSeed[3];
                lock (_sync) _hasRemote = true;
                RunLaunchFlow.ReceiveHostRunSeed(sequence, hostSeed, launchKind);
                _log.Information(
                    "[NetNode] Received host run seed seq={Sequence} seed={Seed} launch={LaunchKind}",
                    sequence,
                    hostSeed,
                    launchKind);
            }
            else
            {
                _log.Warning("[NetNode] Malformed SEED line: \"{line}\"");
            }
            return true;
        }

        if (line.StartsWith("HXSYNC|", StringComparison.Ordinal))
        {
            var payload = line["HXSYNC|".Length..];
            lock (_sync) _hasRemote = true;
            GameDataSync.ReceiveSerializerSync(this, payload);
            return true;
        }

        if (line.StartsWith("BOSSRUNE|"))
        {
            var payload = line["BOSSRUNE|".Length..];
            lock (_sync) _hasRemote = true;
            GameDataSync.ReceiveBossRune(payload);
            return true;
        }

        if (line.StartsWith("BOSSRUNE_UPDATE_CELLS|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["BOSSRUNE_UPDATE_CELLS|".Length..].Trim();
            if (TryParseInterBossRuneUpdateCellsPayload(payload, out var ev) && AdmitInteraction(ev.LevelId,ev.Branch,senderId))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingBossRuneUpdateCells, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                {
                    forwardLine =
                        $"BOSSRUNE_UPDATE_CELLS|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{(ev.Add ? 1 : 0)}|{ev.LevelId}{InteractionRoom.Trailer(ev.Branch)}\n";
                }
            }
            return true;
        }

        if (line.StartsWith("USER|"))
        {
            var payload = line["USER|".Length..];
            var effectiveId = ResolvePayloadId(payload, senderId, forceSenderId, out var username);
            username = ClampProtocolText(username, MaxIdentityFieldChars);
            if (effectiveId.HasValue)
            {
                int primaryId;
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.Username = username;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                    primaryId = _primaryRemoteId;
                }

                if (effectiveId.Value == primaryId)
                    LobbySession.ReceiveRemoteUsername(username);

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildTaggedLine("USER", effectiveId.Value, username);
            }
            return true;
        }

        if (line.StartsWith("READY|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["READY|".Length..];
            var parts = payload.Split('|');
            if (parts.Length >= 2 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedReadyId))
            {
                var effectiveId = ResolvePlayerId(parsedReadyId, senderId, forceSenderId);
                if (effectiveId.HasValue)
                {
                    var ready = string.Equals(parts[1], "1", StringComparison.Ordinal);
                    if (forceSenderId && !ready && PairPlaying)
                        return true;
                    if (forceSenderId)
                        ReceiveDifficultyReady(effectiveId.Value, ready);
                    lock (_sync)
                    {
                        var state = GetOrCreateRemoteLocked(effectiveId.Value);
                        state.Ready = ready;
                        state.HasRemote = true;
                        _hasRemote = true;
                        if (_primaryRemoteId == 0)
                            _primaryRemoteId = effectiveId.Value;
                    }

                    ReadySync.ReceiveRemoteReady(effectiveId.Value, ready);

                    if (_role == NetRole.Host && senderId.HasValue)
                        forwardLine = BuildReadyLine(effectiveId.Value, ready);
                }
            }

            return true;
        }

        if (line.StartsWith("COOPID|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["COOPID|".Length..];
            var effectiveId = ResolvePayloadId(payload, senderId, forceSenderId, out var coopPayload);

            ParseCoopStatePayload(coopPayload, out var coopId, out var hasContinueSave);
            if (effectiveId.HasValue)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.CoopId = coopId;
                    state.HasContinueSave = hasContinueSave;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                CoopIdentity.ReceiveRemoteCoopState(effectiveId.Value, coopId, hasContinueSave);

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildCoopStateLine(effectiveId.Value, coopId, hasContinueSave);
            }

            return true;
        }

        if (line.StartsWith("LAUNCHMODE|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role != NetRole.Client)
                return true;
            var payload = line["LAUNCHMODE|".Length..];
            var parts = payload.Split('|');
            int revision = parts.Length == 7 ? ReadLaunchModeRevision(parts[6]) : 0;
            if ((parts.Length == 6 || revision > 0) &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var actionValue))
            {
                var custom = string.Equals(parts[1], "1", StringComparison.Ordinal);
                var streamEnabled = string.Equals(parts[2], "1", StringComparison.Ordinal);
                var newCoopWorldPrepared = string.Equals(parts[3], "1", StringComparison.Ordinal);
                var coopId = SanitizeProtocolToken(parts[4], 128);
                var hostHasContinueSave = string.Equals(parts[5], "1", StringComparison.Ordinal);

                lock (_sync)
                    _hasRemote = true;

                ReceiveDifficultyLaunchMode(
                    revision,
                    actionValue,
                    custom,
                    streamEnabled,
                    newCoopWorldPrepared,
                    coopId,
                    hostHasContinueSave);
            }
            else
            {
                _log.Warning("[NetNode] Malformed LAUNCHMODE line: \"{line}\"", line);
            }

            return true;
        }

        if (line.StartsWith("LOBBYSTATE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["LOBBYSTATE|".Length..];
            lock (_sync) _hasRemote = true;
            CoopAdvancedHardening.ReceiveLobbyState(payload);
            if (_role == NetRole.Host && senderId.HasValue)
                forwardLine = line.EndsWith("\n", StringComparison.Ordinal) ? line : line + "\n";
            return true;
        }

        if (line.StartsWith("RUNEPROG|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["RUNEPROG|".Length..];
            lock (_sync) _hasRemote = true;
            // Permanent progression belongs to the host's selected save. Clients receive that
            // state for the session, but their own save never imports unlocks into the host.
            if (_role != NetRole.Host)
                CoopAdvancedHardening.ReceiveRuneProgress(payload);
            return true;
        }

        if (line.StartsWith("LDESC|"))
        {
            var payload = line["LDESC|".Length..];
            lock (_sync) _hasRemote = true;
            LobbySession.ReceiveLevelDesc(payload);
            return true;
        }

        if (line.StartsWith("LSEED|"))
        {
            var payload = line["LSEED|".Length..];
            lock (_sync) _hasRemote = true;
            GameDataSync.ReceiveLevelSeed(this, payload);
            return true;
        }

        if (line.StartsWith("LGRAPH|"))
        {
            var payload = line["LGRAPH|".Length..];
            lock (_sync) _hasRemote = true;
            GameDataSync.ReceiveLevelGraph(this, payload);
            return true;
        }

        if (line.StartsWith("SKIN|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["SKIN|".Length..];
            var effectiveId = ResolvePayloadId(payload, senderId, forceSenderId, out var skin);
            skin = ClampProtocolText(skin, MaxIdentityFieldChars);
            if (effectiveId.HasValue)
            {
                int primaryId;
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.Skin = skin;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                    primaryId = _primaryRemoteId;
                }

                var skinId = effectiveId.Value;
                var skinValue = skin;
                MainThreadPump.EnqueueMainThreadCoalesced(string.Create(CultureInfo.InvariantCulture, $"net:skin:{skinId}"), () =>
                {
                    if (!IsCurrentNetworkSession())
                        return;
                    try
                    {
                        ModEntry.SetClientSkin(skinId, skinValue);
                        if (skinId == primaryId)
                            GameDataSync.ReceiveHeroSkin(skinValue);
                    }
                    catch (Exception ex)
                    {
                        _log.Warning("[NetNode] Failed to handle hero skin: {msg}", ex.Message);
                    }
                });

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildTaggedLine("SKIN", effectiveId.Value, skin);
            }
            return true;
        }

        if (line.StartsWith("HEAD|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["HEAD|".Length..];
            var effectiveId = ResolvePayloadId(payload, senderId, forceSenderId, out var skinHead);
            skinHead = ClampProtocolText(skinHead, MaxIdentityFieldChars);
            if (effectiveId.HasValue)
            {
                int primaryId;
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.Head = skinHead;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                    primaryId = _primaryRemoteId;
                }

                var headId = effectiveId.Value;
                var headSkinValue = skinHead;
                MainThreadPump.EnqueueMainThreadCoalesced(string.Create(CultureInfo.InvariantCulture, $"net:head:{headId}"), () =>
                {
                    if (!IsCurrentNetworkSession())
                        return;
                    try
                    {
                        ModEntry.SetClientHeadSkin(headId, headSkinValue);
                        if (headId == primaryId)
                            GameDataSync.ReceiveHeroHeadSkin(headSkinValue);
                    }
                    catch (Exception ex)
                    {
                        _log.Warning("[NetNode] Failed to handle hero skin: {msg}", ex.Message);
                    }
                });

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildTaggedLine("HEAD", effectiveId.Value, skinHead);
            }
            return true;
        }

        if (line.StartsWith("GEN|"))
        {
            var payload = line["GEN|".Length..];
            lock (_sync) _hasRemote = true;
            LobbySession.ReceiveGeneratePayload(payload);
            return true;
        }

        if (line.StartsWith("CGDATA|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["CGDATA|".Length..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveCustomGameData(payload);
            return true;
        }

        if (line.StartsWith("LEVEL|", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("LEVELEPOCH|", StringComparison.OrdinalIgnoreCase))
        {
            ReceiveLevel(line, senderId, forceSenderId);
            return true;
        }

        if (line.StartsWith("ZROOM|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["ZROOM|".Length..];
            ParseRoomPayload(payload, out var parsedId, out var roomLevelValue, out var roomIdValue, out var extension);
            var effectiveId = ResolvePlayerId(parsedId, senderId, forceSenderId);

            if (effectiveId.HasValue && roomIdValue >= 0)
            {
                bool own = parsedId == senderId && senderId.HasValue;
                bool capable = extension == roomIdValue && extension.HasValue;
                if (own) ObserveOwnRoom(senderId!.Value,capable);
                if (roomIdValue > 0) RememberSplit(roomLevelValue);
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    if (state.RoomId != roomIdValue || state.RoomLevelId != roomLevelValue)
                        state.CutDisplayPosition();
                    state.RoomLevelId = roomLevelValue;
                    state.RoomId = roomIdValue;
                    state.HasRoom = true;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildRoomLine(effectiveId.Value, roomLevelValue, roomIdValue, own && capable);
            }
            return true;
        }

        if (line.StartsWith("ANIM|", StringComparison.OrdinalIgnoreCase))
        {
            ParseAnimPayload(line.AsSpan("ANIM|".Length), out var parsedId, out var name, out var q, out var gFlag);
            var effectiveId = forceSenderId ? senderId : parsedId ?? senderId;
            if (effectiveId.HasValue)
            {
                if (!IsPlayerId(effectiveId.Value))
                    throw PendingReceiveFull.Animation("actor-id", effectiveId.Value, 0, 0, name.Length);
                string animName;
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    animName = state.EnqueueAnimation(name, q, gFlag);
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildAnimLine(effectiveId.Value, animName, q, gFlag);
            }
            return true;
        }


        if (line.StartsWith("INV|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            ParseWeaponPayload(payload, out var parsedId, out var kind, out var slot, out var permanentId, out var ammo);
            var effectiveId = ResolvePlayerId(parsedId, senderId, forceSenderId);
            if (effectiveId.HasValue)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.WeaponKind = kind;
                    state.WeaponSlot = slot;
                    state.WeaponPermanentId = permanentId;
                    state.WeaponAmmo = ammo ?? int.MinValue;
                    state.HasWeaponUpdate = true;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildWeaponLine("INV", effectiveId.Value, kind, slot, permanentId, ammo);
            }
            return true;
        }

        if (line.StartsWith("ATK|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            ParseAttackPayload(payload, out var parsedId, out var kind, out var slot, out var permanentId, out var ammo, out var action);
            var effectiveId = ResolvePlayerId(parsedId, senderId, forceSenderId);
            if (effectiveId.HasValue)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    // Its consumer is parked during cinematics; stale attacks are not worth the link.
                    _pendingAttacks.EvictOldestAtBound();
                    AddBoundedLocked(_pendingAttacks, new RemoteAttack(effectiveId.Value, kind, slot, permanentId, ammo, action), PendingAttackLimit);
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildAttackLine(effectiveId.Value, kind, slot, permanentId, ammo, action);
            }
            return true;
        }

        if (line.StartsWith("HP|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            ParseHpPayload(payload, out var parsedId, out var life, out var maxLife, out var lif, out var bonusLife, out var recover);
            var effectiveId = ResolvePlayerId(parsedId, senderId, forceSenderId);
            if (effectiveId.HasValue)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.Life = life;
                    state.MaxLife = maxLife;
                    state.Lif = lif;
                    state.BonusLife = bonusLife;
                    state.Recover = recover;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildHpLine(effectiveId.Value, life, maxLife, lif, bonusLife, recover);
            }
            return true;
        }

        // Mob traffic is pure parse + enqueue and never touches the Haxe runtime, so it is handled
        // by one shared core that both this ordered main-thread path and the network-thread fast
        // path can call. Whichever path reaches a given line first is the only one that runs it.
        if (TryHandleMobTrafficLineCore(line, senderId, forceSenderId, out var mobForwardLine))
        {
            forwardLine = mobForwardLine;
            return true;
        }

        if (line.StartsWith("SPAWNANCHOR|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Host)
                return true;

            var parts = line["SPAWNANCHOR|".Length..].Split('|');
            if (parts.Length >= 3 &&
                TryParseCell(parts[0], out var anchorCx) &&
                TryParseCell(parts[1], out var anchorCy))
            {
                var anchorLevel = ClampProtocolText(parts[2], MaxIdentityFieldChars);
                lock (_sync)
                {
                    _latestHostSpawnAnchor = new HostSpawnAnchor(anchorCx, anchorCy, anchorLevel);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("EXITCOMMIT|", StringComparison.OrdinalIgnoreCase))
        {
            // Host-authored transition decision. A client must never originate one, and the host
            // must never adopt one: accepting a client-origin commit would let a peer drag the
            // whole party through a door it alone decided on.
            if (_role == NetRole.Host)
                return true;

            var payload = line["EXITCOMMIT|".Length..];
            if (TryParseExitCommitPayload(payload, out var commit) && AdmitExitBranch(commit.FromLevelId, commit.Branch, senderId))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingExitTransitionCommits, commit, PendingControlStateLimit);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("EXITREADY|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["EXITREADY|".Length..];
            if (TryParseExitReadyPayload(payload, senderId, forceSenderId, out var state) && AdmitExitBranch(state.LevelId, state.Branch, senderId))
            {
                lock (_sync)
                {
                    // EXITREADY is resent as a snapshot while the client is still loading.
                    if (_role == NetRole.Client)
                        _pendingExitReadyStates.UpsertLatest(state, static (old, next) => old.UserId == next.UserId);
                    else
                        AddBoundedLocked(_pendingExitReadyStates, state, PendingControlStateLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildExitReadyLine(state);
            }
            return true;
        }

        if (line.StartsWith("PDOWN|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["PDOWN|".Length..];
            if (TryParsePlayerDownPayload(payload, senderId, forceSenderId, out var state))
            {
                lock (_sync)
                {
                    if (RestartPending || (_handlingPosition is { } framed && ReferenceEquals(framed.Line, line) &&
                        framed.Stamp.Epoch != _downedWorld)) return true;
                    var peer = GetOrCreateRemoteLocked(state.UserId);
                    peer.DownedX = state.X;
                    peer.DownedY = state.Y;
                    if (peer.MotionDown != state.IsDowned || (state.IsDowned && state.LevelId != peer.DownedLevelId))
                    {
                        peer.MotionDown = state.IsDowned;
                        peer.DownedLevelId = state.LevelId;
                        peer.DownedSinceTicks = state.ReceivedAtTicks;
                        peer.History.Clear();
                    }
                    // Changes and heartbeats can queue while a cinematic parks the consumer.
                    _pendingPlayerDownStates.CoalesceLatest(state,
                        static (old, next) => old.UserId == next.UserId,
                        static (old, next) => old.IsDowned == next.IsDowned);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildPlayerDownLine(state);
            }
            return true;
        }

        if (line.StartsWith("PREVIVE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["PREVIVE|".Length..];
            if (TryParsePlayerRevivePayload(payload, senderId, forceSenderId, out var request))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingPlayerReviveRequests, request, PendingControlStateLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildPlayerReviveLine(request);
            }
            return true;
        }

        if (line.StartsWith("BOSSCINE|", StringComparison.OrdinalIgnoreCase))
        {
            // Boss-room presentation is host-authoritative. Never enqueue or relay a client-origin
            // intro back to the listen server/other peers; doing so can restart a live arena and
            // freeze both the host boss and every player behind a second cinematic lock.
            if (_role == NetRole.Host)
                return true;

            var payload = line["BOSSCINE|".Length..].Trim();
            if (!string.IsNullOrWhiteSpace(payload))
            {
                var levelId = payload.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(levelId))
                {
                    lock (_sync)
                    {
                        AddBoundedLocked(_pendingBossCineLevelIds, levelId, PendingBossCineLimit);
                        _hasRemote = true;
                    }

                }
            }
            return true;
        }

        if (line.StartsWith("INTERDOOR|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERDOOR|".Length..];
            if (TryParseInterDoorPayload(payload, senderId, forceSenderId, out var ev) && AdmitInteraction(ev.LevelId,ev.Branch,senderId))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterDoorEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERDOOR|{ev.UserId}|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.Action}|{(ev.Broken ? 1 : 0)}|{ev.LevelId}{InteractionRoom.Trailer(ev.Branch)}\n";
            }
            return true;
        }

        if (line.StartsWith("INTERELEV|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERELEV|".Length..];
            if (TryParseInterElevatorPayload(payload, senderId, forceSenderId, out var ev) && AdmitInteraction(ev.LevelId,ev.Branch,senderId))
            {
                lock (_sync)
                {
                    var sequence = ProjectInteractionSequenceLocked(ev.UserId, ev.Sequence, false);
                    if (ev.Sequence > 0 && sequence < 0) return true;
                    if (sequence != ev.Sequence) ev = new(ev.UserId, ev.X, ev.Y, sequence, ev.LevelId) { Branch=ev.Branch };
                    AddBoundedLocked(_pendingInterElevatorEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                {
                    forwardLine =
                        string.Create(CultureInfo.InvariantCulture, $"INTERELEV|{ev.UserId}|{ev.X}|{ev.Y}|{ev.Sequence}|{ev.LevelId}{InteractionRoom.Trailer(ev.Branch)}\n");
                }
            }
            return true;
        }

        if (line.StartsWith("INTERELEVSTATE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERELEVSTATE|".Length..];
            if (TryParseInterElevatorStatePayload(payload, senderId, forceSenderId, out var ev) && AdmitInteraction(ev.LevelId,ev.Branch,senderId))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterElevatorStateEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                {
                    forwardLine =
                        $"INTERELEVSTATE|{ev.UserId.ToString(CultureInfo.InvariantCulture)}|{ev.AnchorX.ToString(CultureInfo.InvariantCulture)}|{ev.AnchorY.ToString(CultureInfo.InvariantCulture)}|{ev.Sequence.ToString(CultureInfo.InvariantCulture)}|{ev.PlatformX.ToString(CultureInfo.InvariantCulture)}|{ev.PlatformY.ToString(CultureInfo.InvariantCulture)}|{(ev.Moving ? 1 : 0)}|{ev.LevelId}{InteractionRoom.Trailer(ev.Branch)}\n";
                }
            }
            return true;
        }

        if (line.StartsWith("INTERPLATE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERPLATE|".Length..];
            if (TryParseInterPressurePlatePayload(payload, senderId, forceSenderId, out var ev) && AdmitInteraction(ev.LevelId,ev.Branch,senderId))
            {
                lock (_sync)
                {
                    var sequence = ProjectInteractionSequenceLocked(ev.UserId, ev.Sequence, true);
                    if (ev.Sequence > 0 && sequence < 0) return true;
                    if (sequence != ev.Sequence) ev = new(ev.UserId, ev.X, ev.Y, sequence, ev.LevelId) { Branch=ev.Branch };
                    AddBoundedLocked(_pendingInterPressurePlateEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = string.Create(CultureInfo.InvariantCulture, $"INTERPLATE|{ev.UserId}|{ev.X}|{ev.Y}|{ev.Sequence}|{ev.LevelId}{InteractionRoom.Trailer(ev.Branch)}\n");
            }
            return true;
        }

        if (line.StartsWith("INTERVINELADDER|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERVINELADDER|".Length..];
            if (TryParseInterVineLadderPayload(payload, out var ev) && AdmitInteraction(ev.LevelId,ev.Branch,senderId))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterVineLadderEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERVINELADDER|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}{InteractionRoom.Trailer(ev.Branch)}\n";
            }
            return true;
        }

        if (line.StartsWith("INTERTELEPORT|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERTELEPORT|".Length..];
            if (TryParseInterTeleportPayload(payload, out var ev) && AdmitInteraction(ev.LevelId,ev.Branch,senderId))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterTeleportEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERTELEPORT|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}{InteractionRoom.Trailer(ev.Branch)}\n";
            }
            return true;
        }

        if (line.StartsWith("BOSSHEROTELE|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Host)
                return true;

            var payload = line["BOSSHEROTELE|".Length..];
            if (TryParseBossHeroTeleportPayload(payload, senderId, forceSenderId, out var ev))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingBossHeroTeleports, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

            }
            return true;
        }

        if (line.StartsWith("INTERBREAK|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERBREAK|".Length..];
            if (TryParseInterBreakableGroundPayload(payload, out var ev) && AdmitInteraction(ev.LevelId,ev.Branch,senderId))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterBreakableGroundEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERBREAK|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}{InteractionRoom.Trailer(ev.Branch)}\n";
            }
            return true;
        }

        if (line.StartsWith("INTERPORTAL|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERPORTAL|".Length..];
            if (TryParseInterPortalPayload(payload, out var ev) && AdmitInteraction(ev.LevelId,ev.Branch,senderId))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterPortalEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERPORTAL|{ev.Action}|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}{InteractionRoom.Trailer(ev.Branch)}\n";
            }
            return true;
        }

        if (line.StartsWith("DIED", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Host)
            {
                var _remoteId = senderId ?? 0;
                _log.Information("[NetNode] Remote hero died (id {Id})", _remoteId);
                forwardLine = "DIED\n";
            }
            GameDataSync.ApplyRemoteDeath();
            return true;
        }

        if (line.StartsWith("KICK"))
        {
            return false;
        }

        if (line.StartsWith("BYE", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (line.StartsWith("MOTIONEDGE|", StringComparison.Ordinal))
        {
            ReceiveMotionEdge(line, senderId, out forwardLine);
            return true;
        }
        if (ReadPositionForApply(line, senderId, out var remoteId, out var cx, out var cy, out var dir, out var hasDir, out var positionLevelId, out var positionSequence, out var segment, out var slotBase, out var generation, out var stamp))
        {
            if (forceSenderId && senderId.HasValue)
                remoteId = senderId.Value;
            if (!IsPlayerId(remoteId) || remoteId == ID) return true;
            int forwardDir = dir;
            long forwardSequence = positionSequence;
            lock (_sync)
            {
                var framed = _handlingPosition;
                bool stamped = framed != null && ReferenceEquals(framed.Line, line);
                if (RestartPending || (stamped && framed!.Stamp.Epoch != _positionWorld) ||
                    (generation.HasValue && generation.Value != PairedPositionGeneration)) return true;
                var state = GetOrCreateRemoteLocked(remoteId);
                if (_role == NetRole.Host)
                {
                    // Slot reuse is assigned by this host independently of the lobby CAP patch.
                    slotBase = _retiredPositionSequences?[remoteId] ?? 0;
                }
                else if (slotBase != state.PositionSlotBase)
                {
                    if (slotBase < state.PositionSlotBase) return true;
                    state.PositionSlotBase = slotBase;
                    state.LastPositionSequence = state.PositionSegment = 0;
                    state.HasLegacyLevel = state.UsesLevelEpoch = false;
                    state.AnnouncedLevelId = null;
                    state.MotionDown = state.MotionLift = false;
                    state.CutDisplayPosition();
                }

                // Steam movement uses the intentionally-unreliable realtime channel, which may
                // deliver an older packet after the player has already crossed a passage. Without
                // an ordering fence that old coordinate could win and briefly place the remote
                // shell inside geometry from the new world. Protocol 19 position packets carry a
                // monotonic sender sequence; ignore any packet older than the last accepted one.
                if (positionSequence > 0 && state.LastPositionSequence > 0 && positionSequence <= state.LastPositionSequence)
                    return true;
                if (segment < state.PositionSegment) return true;
                if (state.UsesLevelEpoch && segment == state.PositionSegment && state.AnnouncedLevelId != null &&
                    !string.IsNullOrWhiteSpace(positionLevelId) && positionLevelId != state.AnnouncedLevelId) return true;
                if (segment != state.PositionSegment)
                {
                    state.History.Clear();
                    state.PositionSegment = segment;
                }
                long lastApplied = state.LastPositionSequence;
                if (positionSequence > 0)
                    state.LastPositionSequence = positionSequence;
                if (_role == NetRole.Host)
                {
                    // Reserve relay sequence space even if a sender jumps straight to Int64.MaxValue.
                    if (slotBase > 0 || positionSequence > long.MaxValue / 2)
                        forwardSequence = Math.Max(slotBase, state.LastRelayedPositionSequence) + 1;
                    state.LastRelayedPositionSequence = Math.Max(forwardSequence, state.LastRelayedPositionSequence);
                }

                var prevX = state.X;
                var hadRemote = state.HasRemote;
                state.X = cx;
                state.Y = cy;
                state.HasPosition = state.HasDisplayPosition = true;
                if (!string.IsNullOrWhiteSpace(positionLevelId))
                {
                    var level = ClampProtocolText(positionLevelId, MaxIdentityFieldChars);
                    if (state.LevelId != level) state.History.Clear();
                    state.LevelId = level;
                    // A legacy LEVEL has no comparable POS segment. Only the next reliable LEVEL can supersede it.
                    if (!state.HasLegacyLevel) state.AnnouncedLevelId = level;
                }
                else state.LevelId = state.AnnouncedLevelId;
                if (!state.MotionDown)
                {
                    if (stamped)
                    {
                        for (int i = 0; i < framed!.EarlierCount; i++)
                        {
                            var sample = framed.EarlierAt(i);
                            if (sample.Sequence > lastApplied)
                                state.History.Add(sample.Time, sample.X, sample.Y, sample.SenderClock, sample.Sequence);
                        }
                    }
                    state.History.Add(stamped ? framed!.Stamp.Time : MotionNow(), cx, cy, stamp, positionSequence);
                }
                if (hasDir)
                {
                    state.Dir = dir;
                }
                else if (hadRemote && cx != prevX)
                {
                    state.Dir = cx < prevX ? -1 : 1;
                }
                state.HasRemote = true;
                _hasRemote = true;
                if (_primaryRemoteId == 0)
                    _primaryRemoteId = remoteId;
                forwardDir = state.Dir;
            }
            if (_role == NetRole.Host && senderId.HasValue && NeedsPositionRelay(line))
                forwardLine = BuildPosLine(remoteId, cx, cy, forwardDir, positionLevelId, forwardSequence, segment, slotBase, generation, stamp);
        }

        // Lobby offers and the one-bit run override share no tag with gameplay.
        // Keep their prefix checks after the recognized gameplay records.
        if (line.Length > 0)
        {
            switch (line[0])
            {
                case 'C' when line.StartsWith(CoopDifficultyRules.OptionsTag, StringComparison.Ordinal):
                    ReceiveDifficultyOptions(line);
                    break;
                case 'C' when line.StartsWith(CoopDifficultyRules.AckTag, StringComparison.Ordinal):
                    ReceiveDifficultyAck(line, senderId);
                    break;
                case 'E' when line.StartsWith(MobSyncTag, StringComparison.Ordinal):
                    ReceiveDifficultyMobSync(line);
                    break;
            }
        }
        return true;
    }
}
