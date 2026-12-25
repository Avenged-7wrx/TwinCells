using System.Globalization;
using DeadCellsMultiplayerMod;
using TwinCells.Difficulty;
using TwinCells.Pairs;
using TwinCells.Restart;

public sealed partial class NetNode
{
    private readonly CoopDifficultySession _remoteDifficulty = new();
    private const string MobSyncTag = "ENEMYSYNC|";
    private bool _remoteDifficultyMobSync = true;
    private string? _cachedDifficultyMobSync;
    private long _difficultyMobSyncAdmission = -1;
    private int _shownDifficultyRevision;
    private bool _readyTakenBack;
    private int _firstOfferRevision;
    private RemoteLobbyLaunchMode? _remoteLobbyLaunchMode;
    private bool _receivedWorldLaunchMode;
    private bool _restartJoinLaunchResolved;

    private readonly record struct RemoteLobbyLaunchMode(int Revision, int Action, bool Custom, bool Stream,
        bool Prepared, string CoopId, bool HasContinueSave)
    {
        internal void Apply() =>
            RunLaunchFlow.ReceiveLaunchMode(Action, Custom, Stream, Prepared, CoopId, HasContinueSave);
    }

    internal int DifficultyNoticeRevision { get; private set; }
    internal DifficultyOptions? RemoteDifficultyOptions
    {
        get
        {
            if (!_pairWelcome || _remoteDifficulty.RemoteOptions is not { } options ||
                (options.HasSharedLoot && !LobbySession.SharedLootOptionsEnabled))
                return null;
            return PairMode.Enabled || _remoteLobbyLaunchMode is not { } launch || launch.Revision == options.Revision
                ? options : null;
        }
    }
    // M2 BETA1 B4: the PAIR host's current offer carries Shared Loot (new run or Continue profile) and this PC has the
    // mode off (TC_SHARED_LOOT_DISABLE=1): RemoteDifficultyOptions hides it, so no ACK or READY can consent to it. The
    // PAIR panel shows it and says why; null otherwise.
    internal DifficultyOptions? RefusedSharedLootOffer =>
        _pairWelcome && PairMode.Enabled && _remoteDifficulty.RemoteOptions is { HasSharedLoot: true } options &&
        !LobbySession.SharedLootOptionsEnabled ? options : null;
    internal bool HasRemoteLaunchMode => _receivedWorldLaunchMode || _remoteLobbyLaunchMode != null;
    internal bool RemoteDifficultyMobSync => Volatile.Read(ref _remoteDifficultyMobSync);

    internal bool AcknowledgeDifficultyOptions(int displayedRevision)
    {
        if (_role != NetRole.Client || RemoteDifficultyOptions?.Revision != displayedRevision ||
            !_remoteDifficulty.TryAcknowledgeRemote(displayedRevision))
            return false;
        ForgetTakenReady();
        return true;
    }

    // A new offer ends the Ready for the one before. Only a guest who had pressed it is told so.
    private bool ReadyInLobby => _remoteDifficulty.AcknowledgedOptions != null && !PairPlaying;

    private void ForgetTakenReady()
    {
        _readyTakenBack = false;
        DifficultyNoticeRevision = 0;
    }

    internal bool CanReplayWithdrawnReady
    {
        get
        {
            // QA only: the old-ACK replay control needs COOP_PROBE=1 (M2 BETA1 B4: the mode itself no longer does).
            int withdrawn = _pairLink?.WithdrawnQaReadyRevision ?? 0;
            return withdrawn > 0 && _role == NetRole.Client && ID > 0 && PairLinked && !PairPlaying &&
                TwinCells.Platform.ModuleHost.ActiveSwitches?.Probe == true &&
                LobbySession.SharedLootOptionsEnabled && RemoteDifficultyOptions is { } current && current.Revision > withdrawn;
        }
    }

    internal void ReplayWithdrawnReady()
    {
        if (_pairLink is not { } link || !CanReplayWithdrawnReady || _remoteDifficulty.AcknowledgedOptions != null)
            return;
        int withdrawn = Interlocked.Exchange(ref link.WithdrawnQaReadyRevision, 0);
        if (withdrawn <= 0) return;
        _ = SendLineSafe(CoopDifficultyRules.EncodeAck(withdrawn) + "\n" + BuildReadyLine(ID, true));
        LobbySession.RequestLobbyMenuRefresh();
    }

    internal void SendDifficultyOptions(DifficultyOptions options)
    {
        if (_role == NetRole.Host && HasRemote)
            _ = SendLineSafe(CoopDifficultyRules.EncodeOptions(options) + "\n");
    }

    internal bool HasDifficultyConsent(int revision)
    {
        lock (_clientsLock)
        {
            foreach (var client in _clients.Values)
                if (client.HandshakeComplete && !client.Refused &&
                    (client.DifficultyRevision != revision || !client.DifficultyReady))
                    return false;
            foreach (var client in _steamClients.Values)
                if (client.HandshakeComplete && !client.Retired &&
                    (client.DifficultyRevision != revision || !client.DifficultyReady))
                    return false;
            return true;
        }
    }

    private bool TryGetRemoteDifficultyReady(int userId, out bool ready)
    {
        int revision = CoopDifficultyHooks.Session.Revision;
        lock (_clientsLock)
        {
            if (_clients.TryGetValue(userId, out var tcp) && tcp.HandshakeComplete && !tcp.Refused)
            {
                ready = tcp.DifficultyReady && tcp.DifficultyRevision == revision;
                return true;
            }
            if (_steamClients.TryGetValue(userId, out var steam) && steam.HandshakeComplete && !steam.Retired)
            {
                ready = steam.DifficultyReady && steam.DifficultyRevision == revision;
                return true;
            }
            ready = false;
            return false;
        }
    }

    private DifficultyOptions? PairLaunchOptions()
    {
        if (_role == NetRole.Client)
            return _remoteDifficulty.AcknowledgedOptions is { } accepted &&
                (!accepted.HasSharedLoot || LobbySession.SharedLootOptionsEnabled) ? accepted : null;
        var options = CoopDifficultyHooks.Session.Options;
        return HasDifficultyConsent(options.Revision) ? options : null;
    }

    private void ReceiveDifficultyOptions(string line)
    {
        if (_role == NetRole.Host)
        {
            _log.Warning("[NetNode][Difficulty] Host dropped client options");
            return;
        }
        bool ready = ReadyInLobby;
        if (_role != NetRole.Client || !_remoteDifficulty.TryReceiveOptions(false, line))
            return;
        if (_firstOfferRevision == 0) _firstOfferRevision = _remoteDifficulty.RemoteOptions?.Revision ?? 0;
        _readyTakenBack |= ready;
        if (_pairWelcome && RemoteDifficultyOptions == null)
            LobbySession.NotifyDifficultyOptionsChanged(this);
        ShowReceivedDifficultyOffer();
    }

    // An offer stays as it is for the whole run, and the host's return to his lobby makes a new one. A guest who connected during
    // the run knows by that when it is over.
    internal bool HostMadeNewOffer => _remoteDifficulty.RemoteOptions is { } options && options.Revision != _firstOfferRevision;
    // Only a host without pair progress sends the lobby form of LAUNCHMODE, and everyone who connects gets it, also during his run. It says
    // whether he plays on from the save of his slot, which he does alone. Null for a host with pair progress on, or until he has said it.
    internal bool? HostContinuesSlot => _remoteLobbyLaunchMode is { } launch ? launch.Action == (int)PendingLaunchAction.LoadSave : null;

    // Steam can deliver the first offer before the worker's WELCOME. Keep only the
    // latest validated offer for this node and expose it after the handshake.
    private void ShowReceivedDifficultyOffer()
    {
        if (RemoteDifficultyOptions is not { } options || options.Revision == _shownDifficultyRevision)
            return;
        DifficultyNoticeRevision = _readyTakenBack ? options.Revision : 0;
        _shownDifficultyRevision = options.Revision;
        LobbySession.NotifyDifficultyOptionsChanged(this);
    }

    // LAUNCHMODE may be followed by COPTS in the same reliable write. Classify just
    // its first record, and admit only the revisioned lobby form through a PAIR door.
    private static bool IsLobbyLaunchMode(string line)
    {
        var first = line.AsSpan();
        int end = first.IndexOf('\n');
        if (end >= 0) first = first[..end];
        return first.Count('|') == 7 && ReadLaunchModeRevision(first[(first.LastIndexOf('|') + 1)..]) > 0;
    }

    private static int ReadLaunchModeRevision(ReadOnlySpan<char> field) =>
        field.StartsWith("rev=", StringComparison.Ordinal) &&
        int.TryParse(field[4..], NumberStyles.None, CultureInfo.InvariantCulture, out int revision) && revision > 0
            ? revision : 0;

    private void ReceiveDifficultyLaunchMode(int revision, int action, bool custom, bool stream,
        bool prepared, string coopId, bool hasContinueSave)
    {
        if (revision == 0)
        {
            if (!PairMode.Enabled && (_remoteLobbyLaunchMode != null || _restartJoinLaunchResolved))
                return;
            _receivedWorldLaunchMode = true;
            RunLaunchFlow.ReceiveLaunchMode(action, custom, stream, prepared, coopId, hasContinueSave);
            return;
        }

        if (_remoteDifficulty.RemoteOptions is { } options && options.Revision > revision)
            return;
        if (_remoteLobbyLaunchMode is { } previous &&
            (previous.Revision > revision ||
             (previous.Revision == revision &&
              (previous.Action != action || previous.Custom != custom || (previous.Prepared && !prepared)))))
            return;

        _remoteLobbyLaunchMode = new(revision, action, custom, stream, prepared, coopId, hasContinueSave);
        ApplyRemoteLobbyLaunchMode();
        if (_pairWelcome && !PairMode.Enabled && RemoteDifficultyOptions == null)
        {
            _readyTakenBack |= ReadyInLobby;
            LobbySession.NotifyDifficultyOptionsChanged(this);
        }
        ShowReceivedDifficultyOffer();
    }

    internal void ApplyRemoteLobbyLaunchMode()
    {
        if (_pairWelcome && !PairMode.Enabled &&
            _remoteLobbyLaunchMode is { } launch &&
            !(_remoteDifficulty.RemoteOptions is { } options && options.Revision > launch.Revision))
            launch.Apply();
    }

    internal void ResolveRestartJoinLaunch(string? action, string? level)
    {
        if (_role != NetRole.Client || PairMode.Enabled || _restartJoinLaunchResolved ||
            action != nameof(PendingLaunchAction.NewGame) || level != RestartWire.Level)
            return;

        // A nonzero join baseline is released only after the restart commits. Established
        // peers advance through the tagged restart phases instead of this idle snapshot.
        lock (RestartSync)
            if (Restart is not { Phase: RestartPhase.Idle, Generation: > 0, CanReportWorldReady: true })
                return;

        _restartJoinLaunchResolved = true;
        // Keep the offer revision and its settings. A repeat of the old LoadSave offer
        // must not undo the committed action, and a higher lobby revision can still win.
        if (_remoteLobbyLaunchMode is { Action: (int)PendingLaunchAction.LoadSave } offer)
            _remoteLobbyLaunchMode = offer with { Action = (int)PendingLaunchAction.NewGame };
        if (RunLaunchCoordinator.GetPendingLaunchIntent() is { Action: PendingLaunchAction.LoadSave } intent)
            LobbySession.ApplyReceivedPendingLaunch(action, intent.Custom, intent.StreamEnabled);
    }

    private void ReceiveDifficultyAck(string line, int? senderId)
    {
        if (_role != NetRole.Host || !senderId.HasValue ||
            !CoopDifficultyHooks.Session.IsCurrentAck(line, out int revision))
            return;

        lock (_clientsLock)
        {
            if (_clients.TryGetValue(senderId.Value, out var tcp) && tcp.HandshakeComplete && !tcp.Refused)
            {
                if (tcp.DifficultyRevision != revision) tcp.DifficultyReady = false;
                tcp.DifficultyRevision = revision;
            }
            else if (_steamClients.TryGetValue(senderId.Value, out var steam) && steam.HandshakeComplete && !steam.Retired)
            {
                if (steam.DifficultyRevision != revision) steam.DifficultyReady = false;
                steam.DifficultyRevision = revision;
            }
        }
    }

    private void ReceiveDifficultyReady(int senderId, bool ready)
    {
        var session = CoopDifficultyHooks.Session;
        int withdrawn = 0;
        lock (_clientsLock)
        {
            if (_clients.TryGetValue(senderId, out var tcp) && tcp.HandshakeComplete && !tcp.Refused)
            {
                if (!ready)
                {
                    if (tcp.DifficultyReady) withdrawn = tcp.DifficultyRevision;
                    tcp.DifficultyRevision = 0;
                }
                tcp.DifficultyReady = ready && tcp.DifficultyRevision > 0;
            }
            else if (_steamClients.TryGetValue(senderId, out var steam) && steam.HandshakeComplete && !steam.Retired)
            {
                if (!ready)
                {
                    if (steam.DifficultyReady) withdrawn = steam.DifficultyRevision;
                    steam.DifficultyRevision = 0;
                }
                steam.DifficultyReady = ready && steam.DifficultyRevision > 0;
            }
        }
        if (withdrawn != 0 && PairMode.Enabled && !PairPlaying && session.TryReviseSharedLootOffer(withdrawn))
            SendDifficultyOptions(session.Options);
    }

    // Only the host's mob-sync override is replicated. The run descriptor owns all factors.
    internal void SendDifficultyMobSync(bool enabled)
    {
        if (_role != NetRole.Host)
            return;
        lock (_hostCacheSync)
        {
            if (!PairWorldOpen)
                return;
            long admission = Volatile.Read(ref _pairAdmissionGeneration);
            bool newPairAdmission = _pairLink != null && admission != _difficultyMobSyncAdmission;
            if (!newPairAdmission && enabled == (_cachedDifficultyMobSync == null))
                return;
            var line = MobSyncTag + (enabled ? "1\n" : "0\n");
            _difficultyMobSyncAdmission = admission;
            _cachedDifficultyMobSync = enabled ? null : line;
            _ = PublishHostWorldLocked(line);
        }
    }

    private void ReceiveDifficultyMobSync(string line)
    {
        if (_role != NetRole.Client || !_pairWelcome || line.Length != MobSyncTag.Length + 1 ||
            line[^1] is not ('0' or '1'))
            return;
        bool enabled = line[^1] == '1';
        if (enabled == RemoteDifficultyMobSync)
            return;
        Volatile.Write(ref _remoteDifficultyMobSync, enabled);
        CoopDifficultyHooks.ClientMobSyncChanged(this);
    }
}
