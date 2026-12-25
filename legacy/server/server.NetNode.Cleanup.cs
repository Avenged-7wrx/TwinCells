using System.Globalization;
using DeadCellsMultiplayerMod;

public sealed partial class NetNode
{
    private void CloseFailedReader(object? peer, int? senderId, string line, Exception error)
    {
        _log.Warning("[NetNode] Dispatch failed kind={Kind} peer={Peer} error={Error} line={Line}",
            ReceiveKind(line), senderId ?? 1, error.GetType().Name, line[..Math.Min(128, line.Length)]);
        // Both cleanup paths retire the physical inbox first and defer slot reuse
        // until any in-flight game callback has finished.
        if (peer != null) CloseReplayPeer(peer);
        else CleanupClient();
    }

    private int _receiveClientClosed;
    private void CleanupClient()
    {
        var idle = ClientReceive.Retire();
        if (!idle.IsCompleted)
        {
            _ = idle.ContinueWith(_ => CleanupClient(), TaskScheduler.Default);
            return;
        }
        if (Interlocked.Exchange(ref _receiveClientClosed, 1) != 0) return;
        // A host that did not end the session still holds this seat, and its next door waits for this guest.
        bool goodbye = _useSteamTransport && !_hostLeft && Volatile.Read(ref _hasRemote);
        if (goodbye) SendControlAndFlush("BYE");
        RetirePair(null);
        // Keep the launch/reload guard until the main-thread restart exit consumes Failed.
        // NotifyRemoteDisconnected must see this flag before it considers saving a partial world.
        lock (RestartSync)
        {
            Restart.Close();
            StopClientWorldReadyLocked();
        }
        lock (_sync)
        {
            Interlocked.Increment(ref _downedWorld);
            _hasRemote = false;
            _connectedClientCount = 0;
            _remotes.Clear();
            _primaryRemoteId = 0;
            _pendingAttacks.Clear();
            _pendingMobStates.Clear();
            _pendingMobMoves.Clear();
            _pendingMobHits.Clear();
            _pendingMobDies.Clear();
            _pendingMobAttacks.Clear();
            _pendingMobDraws.Clear();
            _pendingMobRegistry.Clear();
            _pendingExitReadyStates.Clear();
            _pendingBossCineLevelIds.Clear();
            _pendingBossHeroTeleports.Clear();
            _pendingPlayerDownStates.Clear();
            _pendingPlayerReviveRequests.Clear();
            _pendingInterDoorEvents.Clear();
            _pendingInterElevatorEvents.Clear();
            _pendingInterElevatorStateEvents.Clear();
            _pendingInterPressurePlateEvents.Clear();
            _pendingInterTreasureChestEvents.Clear();
            _pendingInterVineLadderEvents.Clear();
            _pendingInterTeleportEvents.Clear();
            _pendingInterBreakableGroundEvents.Clear();
            _pendingBossRuneUpdateCells.Clear();
            _pendingInterPortalEvents.Clear();
        }
        if (_useSteamTransport)
        {
            // After a goodbye the session exit closes it, once the packet had time to leave.
            if (!goodbye && _steamHostId.m_SteamID != 0UL)
                _steamBridge?.TryClosePeer(_steamHostId.m_SteamID);
        }
        else
        {
            CloseClientConnection();
        }
        MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-disconnected", () =>
        {
            if (IsCurrentNetworkSession())
            {
                ShowUnhandledWelcomeRefusal();
                if (Volatile.Read(ref _tcpClientHandshake) == TcpHandshakeExpired && Volatile.Read(ref _peerRefusalShown) == 0)
                    LobbySession.NotifyClientConnectFailed(LobbySession.JoinFailure.Handshake);
                else
                    LobbySession.NotifyRemoteDisconnected(_role);
            }
        });
    }

    private static bool IsPlayerId(int id) => id == 1 || Array.IndexOf(ClientIds, id) >= 0;

    // The host stamps the physical sender. A guest must retain valid relay ids.
    private static int? ResolvePlayerId(int? claimed, int? senderId, bool forceSenderId)
    {
        if (claimed.HasValue && !IsPlayerId(claimed.Value)) return null;
        if (forceSenderId || !claimed.HasValue)
            return senderId.HasValue && IsPlayerId(senderId.Value) ? senderId : null;
        return claimed;
    }

    private RemotePlayerState GetOrCreateRemoteLocked(int id)
    {
        if (!IsPlayerId(id)) throw new ArgumentOutOfRangeException(nameof(id));
        if (!_remotes.TryGetValue(id, out var state))
        {
            state = new RemotePlayerState(id);
            _remotes[id] = state;
        }
        return state;
    }

    private int[]? _seatRevisions;

    internal int SeatRevision(int id)
    {
        var revisions = Volatile.Read(ref _seatRevisions);
        return revisions != null && (uint)id < (uint)revisions.Length ? Volatile.Read(ref revisions[id]) : 0;
    }

    private void RemoveRemoteLocked(int id)
    {
        // A replacement may occupy the same id before the next game frame.
        if (IsPlayerId(id))
        {
            _seatRevisions ??= new int[MaxClientSlots + 2];
            Interlocked.Increment(ref _seatRevisions[id]);
        }
        _remotes.Remove(id);
        if (_primaryRemoteId == id)
        {
            _primaryRemoteId = 0;
            foreach (var key in _remotes.Keys)
            {
                if (_primaryRemoteId == 0 || key < _primaryRemoteId)
                    _primaryRemoteId = key;
            }
        }
    }

    private void RemovePendingPeerStateLocked(int userId)
    {
        if (_role == NetRole.Host && _remotes.TryGetValue(userId, out var peer) && peer.LastRelayedPositionSequence > 0)
        {
            _retiredPositionSequences ??= new long[MaxClientSlots + 2];
            _retiredPositionSequences[userId] = peer.LastRelayedPositionSequence;
        }
        RemoveRemoteLocked(userId);
        if (_interactionSequences != null && (uint)userId < (uint)_interactionSequences.Length)
        {
            _interactionSequences[userId].Plate.Retire();
            _interactionSequences[userId].Elevator.Retire();
        }
        // The receive inbox is retired before slot reuse. Activations already projected
        // and relayed belong to the world and must reach the host's next hero update.
        _pendingAttacks.RemoveAll(a => a.Id == userId);
        _pendingMobHits.RemoveAll(h => h.UserId == userId);
        _pendingMobDies.RemoveAll(d => d.UserId == userId);
        _pendingExitReadyStates.RemoveAll(s => s.UserId == userId);
        _pendingPlayerDownStates.RemoveAll(s => s.UserId == userId);
        _pendingPlayerReviveRequests.RemoveAll(s => s.ReviverId == userId || s.TargetId == userId);
    }

    private static int? ResolvePayloadId(string payload, int? senderId, bool forceSenderId, out string cleanedPayload)
    {
        cleanedPayload = payload;
        var parts = payload.Split(new[] { '|' }, 2);
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
        {
            cleanedPayload = parts[1];
            return ResolvePlayerId(parsedId, senderId, forceSenderId);
        }
        return ResolvePlayerId(null, senderId, forceSenderId);
    }
}
