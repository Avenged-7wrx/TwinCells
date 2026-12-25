using System.Diagnostics;
using System.Globalization;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using DeadCellsMultiplayerMod.Network;
using TwinCells.Presence;
using TwinCells.Network;

public sealed partial class NetNode
{
    internal static bool LimitPositionOffers;
    private readonly PositionProducer _positionProducer = new();
    private HorizontalMotionEdges _horizontalEdges;
    internal long PositionOffers => Interlocked.Read(ref _positionProducer.Offers);
    internal long PositionSupersessions => Interlocked.Read(ref _positionProducer.Supersessions);
    internal long PositionAdmissions => Interlocked.Read(ref _positionAdmissions);
    internal long PositionWrites => Interlocked.Read(ref _positionWrites);
    private long _positionAdmissions, _positionWrites, _failedPositionWrite, _lastPositionAttempt;
    private long _positionWorld, _positionSegment;
    private long _previousLevelSegment, _downedWorld;
    private string? _sentPositionLevel;
    // PT3R shares this generation across the connection. _positionWorld is a local queue fence
    // and also changes on room cuts, so it cannot identify a sender's world on the wire.
    private long _pairedPositionGeneration;
    private long PairedPositionGeneration =>
        _role == NetRole.Client && Volatile.Read(ref _clientBaselineReceived) == 0
            ? -1 : Volatile.Read(ref _pairedPositionGeneration);
    // Retired relay sequences survive the RemotePlayerState, for the lifetime of this host.
    private long[]? _retiredPositionSequences;
    internal void MarkPositionTeleport()
    {
        // Only the game thread applies the teleport and samples the local pose. Keep this
        // segment on later writes so a busy writer or a lost first datagram cannot erase it.
        _positionSegment++;
        ForceNextPosition();
    }
    private int _forcePosition;
    private int _forceDownedReport = 1;
    internal void ForceNextPosition()
    {
        // A downed player does not produce ordinary poses. Give the first report after
        // a handshake, pair rebind or world cut its own wakeup, independent of TickSend.
        Interlocked.Exchange(ref _forceDownedReport, 1);
        Interlocked.Exchange(ref _forcePosition, 1);
    }
    internal bool TakeDownedRefresh() => Interlocked.Exchange(ref _forceDownedReport, 0) != 0;

    // Production samples Stopwatch. Offline transport fixtures supply the same clock to both ends.
    internal Func<long>? MotionClock;
    internal long MotionNow() => MotionClock?.Invoke() ?? Stopwatch.GetTimestamp();

    private bool TryWritePosition(string line, long sequence)
    {
        LinkQuality.Transport.Set(_useSteamTransport ? 2 : 1);
        if (!_realtimePacketBudget.TryConsume(line.Length))
        {
            NetTrafficDiagnostics.RecordBudgetDrop();
            return LinkQuality.Admission(false);
        }
        if (!ProtocolWire.TryEncode(line, MaxProtocolLineChars, out var bytes)) return LinkQuality.Admission(false);
        NetTrafficDiagnostics.TryFlush(_log, NetTrafficDiagnostics.RoleName(_role));
        if (_role != NetRole.Host)
            return LinkQuality.Admission(PairWorldAllowed(null) && (_useSteamTransport
                ? TryWriteSteamPosition(_steamHostId.m_SteamID, SteamP2PChannelClientToHost, bytes, sequence)
                : TryWriteTcpPosition(_stream, _sendLock, bytes, sequence)));

        // Only the bounded nonblocking admission is done under the incarnation lock.
        bool any = false, all = true;
        lock (_clientsLock)
        {
            if (_useSteamTransport)
            {
                foreach (var peer in _steamClients.Values)
                {
                    if (!peer.HandshakeComplete || peer.Retired || !PairWorldAllowed(peer)) continue;
                    any = true;
                    all &= TryWriteSteamPosition(peer.SteamId.m_SteamID, SteamP2PChannelHostToClient, bytes, sequence, peer);
                }
            }
            else
            {
                foreach (var peer in _clients.Values)
                {
                    if (!peer.HandshakeComplete || peer.Refused || !PairWorldAllowed(peer)) continue;
                    any = true;
                    all &= TryWriteTcpPosition(peer.Stream, peer.SendLock, bytes, sequence, peer);
                }
            }
        }
        return LinkQuality.Admission(any && all);
    }

    private async Task CompleteTcpPosition(Stream stream, SemaphoreSlim gate, byte[] bytes, long sequence,
        ClientConnection? peer, TcpRealtimeBuffer realtime, long admission)
    {
        try
        {
            var token = _cts?.Token ?? CancellationToken.None;
            await realtime.Flush(this, stream, peer, token).ConfigureAwait(false);
            if (admission != Volatile.Read(ref _pairAdmissionGeneration) || !PairWorldAllowed(peer)) return;
            await stream.WriteAsync(bytes.AsMemory(), token).ConfigureAwait(false);
            NetTrafficDiagnostics.RecordSent(bytes);
            await stream.FlushAsync(token).ConfigureAwait(false);
            Interlocked.Increment(ref _positionWrites);
        }
        catch (Exception ex)
        {
            PositionWriteFailed(sequence);
            NetTrafficDiagnostics.RecordSendError();
            _log.Warning("[NetNode] Position write failed: {Error}", ex.Message);
        }
        finally { _ = realtime.Release(this, stream, gate, peer); }
    }

    private bool TryWriteSteamPosition(ulong account, int channel, byte[] bytes, long sequence, SteamClientConnection? peer = null)
    {
        Task<bool> written;
        if (_batchSends)
        {
            lock (_clientsLock)
                if (!DrainForPosition(peer) || _steamBridge is not { } bridge ||
                    !bridge.TrySendPosition(account, channel, bytes, out written)) return false;
        }
        else if (_steamBridge == null || !_steamBridge.TrySendPosition(account, channel, bytes, out written)) return false;
        Interlocked.Increment(ref _positionAdmissions);
        _ = CompleteSteamPosition(written, sequence);
        return true;
    }

    private async Task CompleteSteamPosition(Task<bool> written, long sequence)
    {
        if (await written.ConfigureAwait(false))
        {
            Interlocked.Increment(ref _positionWrites);
        }
        else if (written.AsyncState is not SteamOutboundQueue.PoseReceipt { Superseded: true })
        {
            SteamTelemetry.PoseFailed.Add();
            PositionWriteFailed(sequence);
        }
    }

    private void PositionWriteFailed(long sequence)
    {
        // A late failure cannot replace the retry request for a newer write.
        long previous;
        do
        {
            previous = Interlocked.Read(ref _failedPositionWrite);
            if (previous >= sequence) return;
        } while (Interlocked.CompareExchange(ref _failedPositionWrite, sequence, previous) != previous);
    }

    // Numeric legacy forms may start with a sign or decimal point as well as an actor ID.
    private static bool HasPositionPrefix(string line) =>
        line.Length != 0 && line[0] is (>= '0' and <= '9' or '+' or '-' or '.');

    // The optional velocity cue is stamped at framing with the position epoch, like a pose.
    private static bool IsMotionEdge(string line) => line.StartsWith("MOTIONEDGE|", StringComparison.Ordinal);

    private static string BuildMotionEdge(int id, long segment, long slot, long generation, long onset, int speed, double? observedX) =>
        observedX.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"MOTIONEDGE|{id}|{segment}|{slot}|{generation}|{onset}|{speed}|{observedX.Value:R}\n")
            : string.Create(CultureInfo.InvariantCulture, $"MOTIONEDGE|{id}|{segment}|{slot}|{generation}|{onset}|{speed}\n");

    private void ReceiveMotionEdge(string line, int? senderId, out string? forward)
    {
        forward = null;
        if (line.Length > 144) return;
        var fields = line.Split('|');
        if (fields.Length is not (7 or 8) ||
            !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
            !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out long segment) ||
            !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out long slot) ||
            !long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out long generation) ||
            !long.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out long onset) ||
            !int.TryParse(fields[6], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int speed)) return;
        double? observedX = null;
        if (fields.Length == 8)
        {
            if (!double.TryParse(fields[7], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)) return;
            observedX = x;
        }
        bool relay = _role == NetRole.Host && senderId.HasValue;
        if (relay) id = senderId.GetValueOrDefault();
        lock (_sync)
        {
            var framed = _handlingPosition;
            if (id == ID || id <= 0 || id > MaxClientSlots + 1 || RestartPending || generation != PairedPositionGeneration ||
                framed == null || !ReferenceEquals(framed.Line, line) || framed.Stamp.Epoch != _positionWorld ||
                !_remotes.TryGetValue(id, out var peer) || !peer.HasDisplayPosition || peer.MotionDown ||
                segment != peer.PositionSegment || (!relay && slot != peer.PositionSlotBase) ||
                !peer.History.ChangeHorizontalVelocity(onset, speed, observedX)) return;
            if (relay)
                forward = BuildMotionEdge(id, segment, _retiredPositionSequences?[id] ?? 0, generation, onset, speed, observedX);
        }
    }

    // Keep HandleLine as the Harmony admission and observation point. Only the game
    // thread sets this context, scoped to this exact inbox item and invocation.
    private TwinCells.Network.ReceiveInbox.Item? _handlingPosition;
    // A PDOWN uses the same scoped inbox item as a pose, but its epoch survives a room-only cut.
    private const long DownedFrame = -2;
    // Bare LEVEL shares that world epoch and follows normal control admission.
    private const long LegacyLevelFrame = -3;
    private bool HandleFramedLine(TwinCells.Network.ReceiveInbox.Item item, int? senderId, object? peer, out string? forward)
    {
        // PREVIVE, ANIM and ATK need reader arrival, with normal control admission.
        if (item.Stamp.Time == LegacyLevelFrame || item.Line.StartsWith("PREVIVE|", StringComparison.OrdinalIgnoreCase) ||
            item.Line.StartsWith("ANIM|", StringComparison.OrdinalIgnoreCase) ||
            item.Line.StartsWith("ATK|", StringComparison.OrdinalIgnoreCase))
            return HandleStampedPosition(item, senderId, out forward);
        if (item.Stamp.Time != DownedFrame && !HasPositionPrefix(item.Line) && !IsMotionEdge(item.Line))
            return HandleLine(item.Line, senderId, out forward);
        if (peer != null)
        {
            lock (_clientsLock)
            {
                if (!IsCurrentPeerLocked(peer) || peer is ClientConnection { HandshakeComplete: false } ||
                    peer is SteamClientConnection { HandshakeComplete: false })
                {
                    forward = null;
                    return true;
                }
                return HandleStampedPosition(item, senderId, out forward);
            }
        }
        return HandleStampedPosition(item, senderId, out forward);
    }

    private bool HandleStampedPosition(TwinCells.Network.ReceiveInbox.Item item, int? senderId, out string? forward)
    {
        var previous = _handlingPosition;
        _handlingPosition = item;
        try { return HandleLine(item.Line, senderId, out forward); }
        finally { _handlingPosition = previous; }
    }

    private bool ReadPositionForApply(string line, int? senderId, out int id, out double x, out double y,
        out int direction, out bool hasDirection, out string? level, out long sequence, out long segment,
        out long slotBase, out long? generation, out long clock)
    {
        // Direct HandleLine calls and a line replaced by a prefix still parse their own text.
        if (_handlingPosition is not { } item || !ReferenceEquals(item.Line, line) || item.Stamp.Parsed is not { } pose)
            return TryParsePositionLine(line, senderId, out id, out x, out y, out direction, out hasDirection,
                out level, out sequence, out segment, out slotBase, out generation, out clock);

        id = pose.Id;
        x = item.Stamp.X;
        y = item.Stamp.Y;
        direction = pose.Direction;
        hasDirection = pose.HasDirection;
        level = pose.Level;
        sequence = pose.Sequence;
        segment = item.Stamp.Segment;
        slotBase = item.Stamp.SlotBase;
        generation = pose.Generation;
        clock = item.Stamp.SenderClock;
        return true;
    }

    private bool NeedsPositionRelay(string line)
    {
        // A framed host apply holds the current sender's slot under _clientsLock.
        // Direct callers still get the canonical forward line, including offline observers.
        if (_handlingPosition is not { } item || !ReferenceEquals(item.Line, line) ||
            !Monitor.IsEntered(_clientsLock)) return true;
        return (_useSteamTransport ? _steamClients.Count : _clients.Count) > 1;
    }

    // The local world and slot revisions also change on same-map reloads
    // and on reconnects which reuse the same numeric id.
    internal bool TryGetRevivePeer(int id, out (int Seat, long World, long Admission) scope, out string? level)
    {
        lock (_sync)
        {
            scope = (SeatRevision(id), _downedWorld, Volatile.Read(ref _pairAdmissionGeneration));
            _remotes.TryGetValue(id, out var peer);
            level = peer?.AnnouncedLevelId ?? peer?.LevelId;
            return IsAlive && !RestartPending && IsPlayerId(id);
        }
    }

    // The game gave up on a body that stopped reporting. Release his avatar with it, or it stays
    // at the body until the next LEVEL with another id or his next revive.
    internal void ReleaseDowned(int id)
    {
        lock (_sync)
        {
            if (!_remotes.TryGetValue(id, out var peer) || !peer.MotionDown) return;
            peer.MotionDown = false;
            peer.History.Clear();
        }
    }

    internal bool HasFreshPoseSamples(int id, int minimum)
    {
        lock (_sync)
            return _remotes.TryGetValue(id, out var peer) && peer.HasDisplayPosition &&
                !peer.MotionDown && peer.History.Count >= minimum;
    }

    internal bool TryReadPositionHistory(int id, long now, out double x, out double y)
    {
        lock (_sync)
        {
            if (_remotes.TryGetValue(id, out var peer) && peer.HasDisplayPosition && !peer.MotionDown && !peer.MotionLift)
                return peer.History.Read(now, out x, out y);
            x = y = 0;
            return false;
        }
    }

    internal long PresentPosition(int id, long now, bool interpolate, double rawX, double rawY,
        double offset, Func<int,int,bool>? solid, bool freshSprite, bool pin,
        out double x, out double y, out double opacity, bool downedView, bool dialog, out bool preview)
    {
        preview = false;
        lock (_sync)
        {
            if (_remotes.TryGetValue(id, out var peer))
            {
                // Dialog presentation may read the last DOWN. Leave the edge queue,
                // position history and the actual corpse exclusively to FakeDeath.
                if (dialog && !downedView && !pin && peer.MotionDown && !peer.MotionLift &&
                    peer.HasDisplayPosition && !string.IsNullOrEmpty(peer.LevelId) &&
                    peer.DownedLevelId == peer.LevelId &&
                    (peer.AnnouncedLevelId == null || peer.AnnouncedLevelId == peer.LevelId) &&
                    double.IsFinite(peer.DownedX) && double.IsFinite(peer.DownedY))
                {
                    x = peer.DownedX;
                    y = peer.DownedY;
                    opacity = 1;
                    preview = true;
                    return 0;
                }
                if (freshSprite) peer.History.Reveal();
                if (pin) peer.History.SetPin(true);
                peer.History.Present(now, interpolate && !peer.MotionDown && !pin,
                    rawX, rawY, offset, solid, out x, out y, out opacity, pin || peer.MotionDown,
                    peer.MotionDown != downedView);
                return peer.History.SoftTransition;
            }
        }
        x = rawX;
        y = rawY;
        opacity = 0;
        return 0;
    }

    internal void ReleasePositionPin(int id)
    {
        lock (_sync)
            if (_remotes.TryGetValue(id, out var peer)) peer.History.SetPin(false);
    }

    internal void SetPositionLift(int id, bool owned)
    {
        lock (_sync)
        {
            if (!_remotes.TryGetValue(id, out var peer) || peer.MotionLift == owned) return;
            peer.MotionLift = owned;
            if (!owned) peer.History.SetPin(false);
        }
    }

    internal void CutPositionHistory() => CutPositionWorld(leavingWorld: false);

    private void CutPositionWorld(bool leavingWorld = true)
    {
        lock (_sync)
        {
            if (leavingWorld)
            {
                Interlocked.Increment(ref _downedWorld);
                TrackedMobAliasCache.Reset();
            }
            Interlocked.Increment(ref _positionWorld);
            foreach (var peer in _remotes.Values)
            {
                peer.CutDisplayPosition();
                if (leavingWorld)
                {
                    peer.HasPosition = false;
                    peer.LevelId = peer.AnnouncedLevelId = null;
                    peer.HasLegacyLevel = false;
                    peer.MotionDown = peer.MotionLift = false;
                }
            }
        }
        ForceNextPosition();
    }
}
