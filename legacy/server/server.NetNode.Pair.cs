using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;
using Steamworks;
using TwinCells.Pairs;
using TwinCells.Modes.SharedLoot;

public sealed partial class NetNode
{
    // Null represents the single client-side host reader. Host seats are always bound to
    // the actual ClientConnection / SteamClientConnection, never to its reusable actor id.
    internal sealed class PairLink(object? peer)
    {
        internal volatile bool LootOff;
        internal volatile bool LootLeft; // the partner is at the title and the host stays: nobody answers for the loot any more
        internal string? LateReadyScope;
        internal readonly object? Peer = peer;
        internal string? FramedOffer;
        internal volatile string? Offer;
        internal volatile string? Boundary = "lobby";
        internal volatile PairWorker? Worker;
        internal volatile bool TitlePending;
        // One rejection already queued before this link's return to the lobby.
        internal volatile string? ResyncAck;
        // The partner's EXIT since the last PLAY. A stopped exchange never takes it out of its mailbox.
        internal volatile string? LastExit;
        internal volatile int WithdrawnQaReadyRevision;
        // Run IDs increase within the host session. This receipt belongs to this physical connection only.
        // The launch coordinator reads and updates it under its own lock.
        internal Guid RetiredSessionId;
        internal long RetiredRunId;
    }
    private object? _pairLock;
    private object PairLock => LazyInitializer.EnsureInitialized(ref _pairLock, static () => new object());
    private volatile PairLink? _pairLink;
    private long _pairAdmissionGeneration;
    private volatile bool _pairWelcome;
    private volatile bool _pairWelcomeFramed;
    private string? _declinedPairNonce;
    private readonly PairProblem _pairProblem = new();
    internal bool PairPlayPending => _pairLink?.Worker?.Current?.PlayPending == true;
    internal bool PairPlaying => _pairLink is { TitlePending: false } link && link.Worker?.Current?.Playing == true;
    internal bool PairFailed => _pairProblem.Reason != null || _pairLink?.Worker?.Current?.View.Status == PairCopy.Error;
    internal bool HasPairOffer => _pairLink is { } link && (link.Offer != null || link.Worker != null);
    internal bool PairLinked => _pairLink?.Worker != null;
    internal PairLink? CurrentPairLink => _pairLink;
    // Without a running exchange the panel still shows the bound session: its HEAD, a waiting save and kept saves.
    internal PairView PairPanel => _pairProblem.Reason is { } why ? new(PairCopy.Error, Detail:why)
        : _pairLink?.Worker?.Current?.View ?? PairExchange.Idle(PairMode.Bound);

    private static bool PairWorldOpenOn(PairLink link) =>
        !link.TitlePending && link.Worker?.Current is { WorldAdmitted: true, Playing: true };

    internal bool PairWorldOpen
    {
        get
        {
            var link = _pairLink;
            return link == null ? !PairMode.Enabled : PairWorldOpenOn(link);
        }
    }

    // Both players are in this pair world. A partner whose link is gone, who waits in the lobby after a reconnect or
    // who has left for the title can neither revive the host nor confirm the save the next run starts from.
    internal bool PairTogether => _pairLink is { } link && PairWorldOpenOn(link) && link.Worker?.Current is { PartnerLeft: false };
    // The one answer for doors, exits, revives and restarts of a host in a pair run. Nobody can enter a running pair world, so
    // a partner who connects again waits in the lobby until the host is back there. Always false on manual slots, where a
    // late join really enters the world.
    internal bool PairPartnerOutside => IsHost && PairMode.Enabled && !PairTogether;
    internal bool PartnerAtTitle => _pairLink?.Worker?.Current is { Playing: true, PartnerLeft: true };
    // This PC is in the lobby and the partner is still in his run.
    internal bool PartnerInWorld => _pairLink?.Worker?.Current?.PartnerInWorld == true;
    // A guest whose pair exchange is not in a common run, or who declined it: no line about the host's world reaches him.
    internal bool PairEntryClosed => !IsHost && (!PairWorldOpen || _declinedPairNonce != null);

    // Only an admitted physical PAIR connection may carry a loot snapshot.
    internal PairLink? LootLink => _pairLink is { TitlePending: false, LootLeft: false } link &&
        link.Worker?.Current is { WorldAdmitted: true, Playing: true, PlaysSharedLoot: true } ? link : null;
    internal Task SendLootPacket(PairLink link,string packet,LootWalletSuffix wallet = default)
    {
        long admission = Volatile.Read(ref _pairAdmissionGeneration);
        if (!ReferenceEquals(LootLink,link)) return Task.CompletedTask;
        // Every packet here is reliable and already bound to this PAIR seat. Preserve the
        // generation observed before checking that binding, including on the client writer.
        if (!_disposed && !_useSteamTransport)
        {
            if (link.Peer is ClientConnection peer)
                return QueueReliableTcpLine(peer.Stream, peer.SendLock, packet, peer, admission,wallet);
            if (_role == NetRole.Client && _stream is { } stream && _client?.Connected == true)
                return QueueReliableTcpLine(stream, _sendLock, packet, null, admission,wallet);
            return Task.CompletedTask;
        }
        if (wallet.Scope != null) packet = wallet.AppendTo(packet);
        return link.Peer switch
        {
            ClientConnection tcp => SendLineToClientSafe(tcp,packet),
            SteamClientConnection steam => SendLineToSteamClientSafe(steam,packet,EP2PSend.k_EP2PSendReliable),
            _ => SendLineSafe(packet)
        };
    }

    internal TwinCells.Network.ReceiveInbox LootInbox(PairLink link) => InboxFor(link.Peer);

    // The host could not follow his partner out of the run. Not earlier: until then a departure that is settling needs the link.
    internal void PartnerLeftLoot()
    {
        if (IsHost && PartnerAtTitle && _pairLink is { } link) link.LootLeft = true;
    }

    // The partner's last ROOM report names another room than this one. Without a report the room is unknown.
    internal bool PartnerInOtherRoom(string? room, int token)
    {
        if (string.IsNullOrEmpty(room)) return false;
        lock (_sync)
            foreach (var peer in _remotes.Values)
                if (peer.HasRemote && peer.HasRoom && (peer.RoomId != token || peer.RoomLevelId != room)) return true;
        return false;
    }

    internal long LootRestartGeneration => PairedPositionGeneration;

    internal bool MatchesPairLaunch(RunLaunchDescriptor descriptor)
    {
        var link = _pairLink;
        if (link == null) return !PairMode.Enabled;
        if (link.TitlePending || link.Worker?.Current is not { } exchange) return false;
        return descriptor.LaunchKind switch
        {
            RunLaunchDescriptor.NewGameKind => exchange.MatchesLaunchOptions(false, descriptor.CoopMode, descriptor.CoopDifficulty),
            RunLaunchDescriptor.ContinueKind => exchange.MatchesLaunchOptions(true, descriptor.CoopMode, descriptor.CoopDifficulty),
            _ => false
        };
    }

    private bool PairWorldAllowed(object? peer)
    {
        var link = _pairLink;
        return link == null ? !PairMode.Enabled : ReferenceEquals(peer, link.Peer) && PairWorldOpenOn(link);
    }

    private bool PairWorldBlocked(object? peer, string line) => !PairWorldAllowed(peer) && !PairLobbyControl(line);

    private bool PairWriteAllowed(long generation, object? peer, string line) =>
        (generation == Volatile.Read(ref _pairAdmissionGeneration) && PairWorldAllowed(peer)) || PairLobbyControl(line);

    private void AdvancePairAdmission()
    {
        Interlocked.Increment(ref _pairAdmissionGeneration);
        ForceNextPosition();
    }

    private static bool IsPairLine(string line) => line.Length != 0 && line[0] == 'P' &&
        line.StartsWith("PAIR_", StringComparison.Ordinal);

    private static bool PairLobbyControl(string line)
    {
        var tag = line.AsSpan();
        int end = tag.IndexOfAny('|', '\n', ' ');
        if (end >= 0) tag = tag[..end];
        return tag is "HELLO" or "WELCOME" or "ID" or "USER" or "USERNAME" or "READY" or "PING" or "BYE" or "KICK" or "SKIN" or "HEAD" ||
            tag is "COPTS" or "COPTACK" or "CPCOL1" ||
            IsPairLine(line) || line.StartsWith("RESTART|base", StringComparison.Ordinal) ||
            (tag is "LAUNCHMODE" && IsLobbyLaunchMode(line)) ||
            line.StartsWith("RESTART|ack|", StringComparison.Ordinal);
    }

    // PAIR_ID|role|player|nonce|key. A retry on the same connection has a fresh nonce.
    private static ReadOnlySpan<char> PairOfferNonce(string line)
    {
        Span<Range> fields = stackalloc Range[5];
        return line.AsSpan().Split(fields, '|') >= 4 ? line.AsSpan(fields[3]) : default;
    }

    private bool IsDeclinedOffer(string line) =>
        _declinedPairNonce is { } nonce && PairOfferNonce(line).SequenceEqual(nonce);

    // Close admission on the reader before the next record can take a managed fast path.
    // The framed line still owns its normal inbox slot and only that callback publishes the offer.
    private void ObservePairFrame(string line, object? peer)
    {
        if (line[0] == 'W' && peer == null && !_pairWelcomeFramed &&
            line.StartsWith("WELCOME|", StringComparison.Ordinal) &&
            TryAcceptHandshake(Volatile.Read(ref _firstWelcomeLine) ?? "", "WELCOME", out _, out _, out _))
            _pairWelcomeFramed = true;

        if (_pairLink != null || line[0] != 'P' || line.Length > PairWire.MaxLine ||
            !line.StartsWith("PAIR_ID|", StringComparison.Ordinal) ||
            (peer == null ? !_pairWelcome && !_pairWelcomeFramed : !SolePairClient(peer)) ||
            (!PairMode.Enabled && LobbySession.IsInActualRun())) return;

        lock (PairLock)
        {
            if (_pairLink != null || IsSupersededNetworkSession() || IsDeclinedOffer(line)) return;
            _pairLink = new(peer) { FramedOffer = line };
            AdvancePairAdmission();
        }
    }

    private void ApplyPairLine(string line, object? peer)
    {
        bool handshaken = _pairWelcome;
        if (peer != null)
            lock (_clientsLock)
                handshaken = IsCurrentPeerLocked(peer) &&
                    peer is ClientConnection { HandshakeComplete: true, Refused: false } or SteamClientConnection { HandshakeComplete: true, Retired: false };
        bool offer = line.StartsWith("PAIR_ID|", StringComparison.Ordinal);
        bool admissible = offer && handshaken && (peer == null || SolePairClient(peer)) &&
            (PairMode.Enabled || !LobbySession.IsInActualRun());
        lock (PairLock)
        {
            if (!IsCurrentNetworkSession()) return;
            var link = _pairLink;
            if (link == null || !ReferenceEquals(link.Peer, peer)) return;
            // A local selection may already have created a worker when an old ID drains.
            if (offer && IsDeclinedOffer(line)) return;
            if (link.FramedOffer is { } framed)
            {
                if (!ReferenceEquals(framed, line)) return;
                link.FramedOffer = null;
                if (!admissible)
                {
                    if (link.Worker == null) _pairLink = null;
                    return;
                }
            }
            if (!handshaken) return;
            if (line.Length > PairWire.MaxLine)
            {
                PairFailure("Pair packet exceeds limit", peer);
                return;
            }
            if (line.StartsWith("PAIR_NO|", StringComparison.Ordinal)) { PairDeclinedByPeer(peer); return; }
            if (link.Worker is { } worker)
            {
                if (line.StartsWith("PAIR_EXIT|", StringComparison.Ordinal)) link.LastExit = line;
                else if (line.StartsWith("PAIR_PLAY", StringComparison.Ordinal)) link.LastExit = null;
                if (!worker.Post(exchange => exchange.Receive(line))) PairFailure("Pair receive queue closed", peer);
            }
            else if (offer && link.Offer == null)
            {
                link.Offer = line;
                MainThreadPump.EnqueueMainThreadCoalesced("pair:offer", () => {
                    if (ReferenceEquals(_pairLink, link) && IsCurrentNetworkSession())
                    {
                        if (PairMode.Enabled) StartPair();
                        LobbySession.RequestLobbyMenuRefresh();
                    }
                });
            }
        }
    }

    private bool SolePairClient(object? peer)
    {
        lock (_clientsLock)
        {
            return peer is (ClientConnection { HandshakeComplete: true, Refused: false } or
                SteamClientConnection { HandshakeComplete: true, Retired: false }) &&
                IsCurrentPeerLocked(peer) && CountCompletedHostClientsLocked() == 1;
        }
    }

    private void PairFailure(string why, object? peer)
    {
        var link = _pairLink;
        link?.Worker?.Stop();
        if (link?.LastExit is { } exit) link.Worker?.Current?.ReadLastExit(exit);
        // Every later line or command of a stopped worker fails again: only the first failure is logged and shown.
        if (!_pairProblem.Raise(why)) return;
        _log?.Warning("[PAIR] connection stopped: {Reason}", why);
        // The co-op world keeps running; only the save exchange stopped. Say so instead of failing silently.
        if (LobbySession.IsInActualRun()) MainThreadPump.EnqueueMainThreadCoalesced("pair:paused", LobbySession.PairExchangeStopped);
        LobbySession.RequestLobbyMenuRefresh();
    }

    // A player who keeps pair progress off declines the partner's offer without leaving the session.
    internal void DeclinePair()
    {
        object? peer;
        lock (PairLock)
        {
            if (_pairLink is not { Worker: null, Offer: not null } link) return;
            peer = link.Peer;
            _pairLink = null;
            _declinedPairNonce = PairOfferNonce(link.Offer).ToString();
        }
        const string line = "PAIR_NO|-|-|-\n";
        _ = peer switch {
            ClientConnection tcp => SendLineToClientSafe(tcp, line),
            SteamClientConnection steam => SendLineToSteamClientSafe(steam, line, EP2PSend.k_EP2PSendReliable),
            _ => SendLineSafe(line)
        };
        _log?.Information("[PAIR] partner offer declined; manual slots stay selected");
    }

    private void PairDeclinedByPeer(object? peer)
    {
        var link = _pairLink;
        if (link == null || !ReferenceEquals(link.Peer, peer) || LobbySession.IsInActualRun()) return;
        MainThreadPump.EnqueueMainThreadCoalesced("pair:declined", () => {
            if (!ReferenceEquals(_pairLink, link) || !IsCurrentNetworkSession()) return;
            RetirePair(peer);
            LobbySession.PairDeclinedByPartner();
        });
    }

    // Main-thread entry after an explicit lobby selection or a completed handshake.
    internal void StartPair()
    {
        if (!PairMode.Enabled || !IsCurrentNetworkSession()) return;
        object? peer = null;
        if (IsHost)
        {
            lock (_clientsLock)
            {
                if (CountCompletedHostClientsLocked() != 1) return;
                peer = _useSteamTransport ? _steamClients.Values.Single(c => c.HandshakeComplete) :
                    _clients.Values.Single(c => c.HandshakeComplete);
            }
        }
        else if (!_pairWelcome || id <= 0) return;
        string save = LobbySession.GetSaveRootPath(), pins = LobbySession.PairPins;
        ulong lobby = LobbySession._steamLobbyId;
        string localId = LobbySession.PairPlayerId;
        lock (PairLock)
        {
            if (!IsCurrentNetworkSession()) return;
            if (_pairLink == null)
            {
                _pairLink = new(peer);
                AdvancePairAdmission();
            }
            var link = _pairLink;
            if (!ReferenceEquals(link.Peer, peer) || link.Worker != null) return;
            _pairProblem.Clear();
            ClearPairCaches();
            link.Boundary = LobbySession.IsInActualRun() ? null : "lobby";
            // Every earlier worker of this process, on any network session, has returned before this one binds.
            var drained = PairMode.Retiring;
            link.Worker = new PairWorker(() => {
                drained.GetAwaiter().GetResult();
                PairProof proof;
                if (_useSteamTransport)
                {
                    ulong local = _steamBridge!.LocalSteamId;
                    ulong owner = IsHost ? local : _steamHostId.m_SteamID;
                    proof = new(IsHost, PlayerId.Steam(local), player => {
                        ulong claim = ulong.Parse(player.Value.AsSpan(6), System.Globalization.CultureInfo.InvariantCulture);
                        int slot = peer is SteamClientConnection steam ? steam.AssignedId : 1;
                        return ProvePairMember(peer, claim, lobby, owner, slot);
                    });
                }
                else proof = new(IsHost, LanIdentity.Open(Path.GetDirectoryName(pins)!, localId), pins);
                var exchange = new PairExchange(IsHost, proof, identities => {
                    if (!ReferenceEquals(_pairLink, link) || !IsCurrentNetworkSession()) throw new OperationCanceledException();
                    if (PairMode.Bound is { } bound)
                    {
                        if (bound.Host == IsHost && bound.Players.Local == identities.Local && bound.Players.Key == identities.Key)
                            return bound;
                        if (LobbySession.IsInActualRun()) throw new InvalidOperationException("Leave the previous pair world first");
                        PairMode.Release(bound);
                    }
                    var result = PairMode.Bind(save,identities,IsHost,new TwinCells.Story.V35StoryImage(new TwinCells.Story.V35StoryUsers()));
                    if (ReferenceEquals(_pairLink, link)) return result;
                    PairMode.Release(result);
                    throw new OperationCanceledException();
                }, line => {
                    if (!ReferenceEquals(_pairLink, link) || !IsCurrentNetworkSession()) throw new OperationCanceledException();
                    var write = peer switch {
                        ClientConnection tcp => SendLineToClientSafe(tcp, line + "\n"),
                        SteamClientConnection steam => SendLineToSteamClientSafe(steam, line + "\n", EP2PSend.k_EP2PSendReliable),
                        _ => SendLineSafe(line + "\n")
                    };
                    // A stalled LAN link keeps its queue for about 20 s, and its end completes this write.
                    write.WaitAsync(TimeSpan.FromSeconds(_useSteamTransport ? 8 : 25)).GetAwaiter().GetResult();
                }, _ => LobbySession.NotifyPairLobbyChanged(this),
                (q, complete) => MainThreadPump.EnqueueMainThreadCoalesced("pair:hero", () => {
                    if (ReferenceEquals(_pairLink, link)) PairNativeIO.AnswerConfirmation(q, PairPlaying, hero => {
                        if (ReferenceEquals(_pairLink, link)) complete(hero);
                    });
                }), (_, resume) => OnPairMain(link, () => { if (!LobbySession.LaunchPair(resume)) LobbySession.ReturnPairToLobby(this); }),
                _ => { /* Keep the native world bound until its owner leaves the lobby/world. */ });
                exchange.LaunchOptions = PairLaunchOptions;
                exchange.CanStartLoot = LobbySession.CanStartLootMode;
                exchange.BoundaryActive = name => link.Boundary == name;
                exchange.OnStoryThread = action => MainThreadPump.EnqueueMainThreadCoalesced("pair:story-readback",() => {
                    if (ReferenceEquals(_pairLink,link) && IsCurrentNetworkSession()) action();
                });
                exchange.PauseRestart = name => OnPairMain(link, () => LobbySession.PausePairRestart(this, name));
                exchange.ReleaseRestart = () => OnPairMain(link, () => LobbySession.FinishPairRestart(this));
                exchange.Observe = line => _log?.Information("[PAIR] {Event} queuePeak={Depth}", line, link.Worker?.PeakDepth ?? 0);
                exchange.ExitRequested = () => OnPairMain(link, LobbySession.PairReturnToTitle);
                exchange.LoadRefused = () => OnPairMain(link, () => LobbySession.PartnerLoadRefused(this));
                exchange.WorldChanged = () => OnPairWorldChanged(link);
                // A partner who joins again during the run reads that it still goes on. The window opens at the title.
                if (link.Boundary == null) exchange.CloseBoundary();
                return exchange;
            }, ex => { if (ReferenceEquals(_pairLink, link)) PairFailure(ex.GetBaseException().Message, peer); });
            if (link.Offer is { } offer) link.Worker.Post(x => x.Receive(offer));
        }
    }

    private void OnPairMain(PairLink link, Action action) =>
        MainThreadPump.EnqueueMainThreadCoalesced("pair:action", () => {
            if (ReferenceEquals(_pairLink, link) && IsCurrentNetworkSession()) action();
        });

    internal void PairCommand(Action<PairExchange> action)
    {
        var link = _pairLink;
        if (link?.Worker is { } worker && !worker.Post(action)) PairFailure("Pair worker unavailable", link.Peer);
    }
    internal void PairBoundary(string? boundary)
    {
        lock (PairLock)
            if (_pairLink is { TitlePending: false } link) SetPairBoundary(link, boundary);
    }

    private void SetPairBoundary(PairLink link, string? boundary)
    {
        if (link.Worker is not { } worker) return;
        link.Boundary = boundary;
        if (boundary == null) worker.Current?.CloseBoundary();
        if (!worker.Post(x => x.Boundary(boundary != null, boundary ?? "-"))) PairFailure("Pair worker unavailable", link.Peer);
    }

    internal void PairAtTitle()
    {
        PairLink link;
        PairWorker worker;
        ForgetTakenReady(); // the run used it up
        lock (PairLock)
        {
            if (_pairLink is not { TitlePending: false, Worker: { } running } current) return;
            (link, worker) = (current, running);
            // The worker still needs Playing to announce EXIT. Fence world traffic here,
            // before a slow save or a queued protocol action can delay AtTitle.
            link.TitlePending = true;
            AdvancePairAdmission();
            // Both mob-sync caches live for the connection across PAIR runs.
            // Only a new PAIR baseline resets the replay cache.
            link.Boundary = "lobby";
            if (!worker.Finished.IsCompleted && !worker.Post(x => {
                x.AtTitle();
                // OFF belongs to the retired PLAY. Keep admission closed until both latches are reset.
                link.LateReadyScope = null;
                link.LootOff = link.LootLeft = false;
                link.TitlePending = false;
            })) PairFailure("Pair worker unavailable", link.Peer);
        }
        // An exchange that has stopped, or stops with this command unread, announces nothing. The partner must still
        // learn that this player has left the world: he can neither help nor confirm a restart there any more.
        _ = worker.Finished.ContinueWith(_ => {
            if (link.TitlePending && ReferenceEquals(_pairLink, link) && worker.Current?.Abandon() is { } exit) SendPairExit(link.Peer, exit);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void SendPairExit(object? peer, string exit)
    {
        _log?.Information("[PAIR] exit sent for a stopped exchange");
        _ = peer switch {
            ClientConnection tcp => SendLineToClientSafe(tcp, exit + "\n"),
            SteamClientConnection steam => SendLineToSteamClientSafe(steam, exit + "\n", EP2PSend.k_EP2PSendReliable),
            _ => SendLineSafe(exit + "\n")
        };
    }

    internal void RetirePair(object? peer, bool sessionEnding = false)
    {
        var gate = Volatile.Read(ref _pairLock);
        if (gate == null || (!sessionEnding && _pairLink == null)) return;
        Action disconnect;
        lock (gate)
        {
            if (_pairLink is not { } link || (!sessionEnding && !ReferenceEquals(link.Peer, peer))) return;
            link.Boundary = null;
            _pairLink = null;
            AdvancePairAdmission();
            link.Worker?.Stop();
            // Reserved inside the link lock: a StartPair after this point binds only after the stopped worker returned
            // and the disconnect below ran. A session retired outside a run is released after both.
            bool outsideRun = !LobbySession.IsInActualRun();
            if (outsideRun || sessionEnding) SharedLootRun.RetireLink(this,link,sessionEnding);
            disconnect = PairMode.Retire(link.Worker?.Finished ?? Task.CompletedTask, PairMode.Bound, outsideRun);
        }
        // Outside the link lock: the reader and StartPair never wait for the session gate.
        if (sessionEnding && ModEntry.ProcessExitStarted)
        {
            // PairMode.Retiring already includes the disconnect completion and guards the lease.
            // Let the process-exit budget cover any in-flight checkpoint holding the session gate.
            _ = Task.Run(() =>
            {
                try { disconnect(); }
                catch (Exception ex) { _log?.Warning(ex, "[PAIR] disconnect failed during process exit"); }
            });
        }
        else disconnect();
    }

    private void OnPairWorldChanged(PairLink link)
    {
        lock (PairLock)
        {
            if (!ReferenceEquals(_pairLink, link) || !IsCurrentNetworkSession()) throw new OperationCanceledException();
            if (IsHost)
            {
                lock (_hostCacheSync)
                {
                    CutStoryRoomAuthority();
                    ClearHostRoomAuthorityLocked();
                }
            }
            else
            {
                CutStoryRoomAuthority();
                GameDataSync.ClearRemoteRoomAuthority(this);
            }
        }
    }

    private void ClearPairCaches()
    {
        lock (_hostCacheSync)
        {
            _cachedHostGeneratePayload = _cachedHostCustomGameDataPayload = _cachedHostRuneProgressPayload = _cachedHostCoopId = null;
            _cachedHostHasContinueSave = false;
            _cachedDifficultyMobSync = null;
            Volatile.Write(ref _remoteDifficultyMobSync, true);
            _cachedHostLevelDescPayload = _cachedHostRunCommitPayload = _cachedHostRunReadyPayload = _cachedHostRunExecutePayload = null;
            _cachedHostRunLaunchSequence = _cachedHostRunSeedSequence = _cachedHostSeed = _cachedHostBossRune = null;
            _displacedHostRun = default;
            _cachedHostSerializerSeq = _cachedHostSerializerUid = null;
            ClearHostRoomAuthorityLocked();
        }
    }
}
