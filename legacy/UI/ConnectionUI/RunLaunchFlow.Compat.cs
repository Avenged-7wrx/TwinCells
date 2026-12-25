using System.Globalization;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using DeadCellsMultiplayerMod.PortableCore;
using ModCore.Modules;
using TwinCells.Compat;

namespace DeadCellsMultiplayerMod;

/// <summary>
/// Sequenced seed / precommit / protocol-mismatch helpers for run launch.
/// </summary>
internal static partial class LobbySession
{
    internal static int _serverSeedSequence;
    internal static int _remoteSeedSequence;
    internal static int _consumedRemoteSeedSequence;
    internal static string _remoteLaunchKind = string.Empty;

    internal const int RemoteRunSeedWaitMs = 2000;
    internal const int RunSeedTransitionGraceMs = 2000;

    internal static long _clientRestartPendingUntilTicks;
    internal const int ClientRestartPendingTtlMs = 12000;

    internal static int? _precommittedHostSeed;
    internal static int _precommittedHostSeedSequence;
    internal static string _precommittedHostLaunchKind = string.Empty;
    internal static long _precommittedHostSeedExpiresAtTicks;
    internal const int PrecommittedHostSeedTtlMs = 300000;

    internal static DateTime _lastRoomStatusAutoRefresh = DateTime.MinValue;

    internal static void ResetRunLaunchCompatStateLocked()
    {
        ClearRefusal();
        _serverSeedSequence = 0;
        _remoteSeedSequence = 0;
        _consumedRemoteSeedSequence = 0;
        _remoteLaunchKind = string.Empty;
        _clientLevelGraphWaitStartedTicks = 0;
        _clientLevelGraphWaitExpired = false;
        _nextClientLaunchBlockLogTicks = 0;
        ClearStructuredLaunchFlagsLocked();
        ClearPrecommittedHostRunSeedLocked();
        _clientRestartPendingUntilTicks = 0;
    }

    internal static void MarkClientRestartPending()
    {
        Volatile.Write(ref _clientRestartPendingUntilTicks, Environment.TickCount64 + ClientRestartPendingTtlMs);
    }

    internal static void ClearClientRestartPending()
    {
        Volatile.Write(ref _clientRestartPendingUntilTicks, 0);
    }

    internal static bool IsClientRestartPending()
    {
        var until = Volatile.Read(ref _clientRestartPendingUntilTicks);
        return until != 0 && Environment.TickCount64 < until;
    }

    public static int RegisterHostRunSeed(int seed, string launchKind, string reason)
    {
        int sequence;
        lock (Sync)
        {
            _serverSeed = seed;
            sequence = _serverSeedSequence == int.MaxValue ? 1 : _serverSeedSequence + 1;
            _serverSeedSequence = sequence;
        }

        _log?.Information(
            "[NetMod] Registered host run seed seq={Sequence} seed={Seed} launch={LaunchKind} ({Reason})",
            sequence,
            seed,
            launchKind ?? string.Empty,
            reason);
        return sequence;
    }

    // Only the local press owns this reservation. EXITCOMMIT hands it to the native selector or scene.
    internal static (int Sequence, int Cx, int Cy)? ReservedBossRushDoor;

    internal static void ReleaseUnusedBossRushDoor()
    {
        if (ReservedBossRushDoor is not { } door) return;
        ReservedBossRushDoor = null;
        if (RunLaunchCoordinator.GetDisplacingHostSequence() == door.Sequence)
            ReleaseHostDoorLaunch("bossrush_door_left");
    }

    internal static bool PrecommitHostBossRushRunSeed(
        string bossRushType,
        int doorCx,
        int doorCy,
        out int seed,
        out int sequence)
    {
        const string launchKind = "dc.LaunchMode+BossRush";
        seed = 0;
        sequence = 0;

        var net = NetRef;
        if (net == null || !net.IsAlive || !net.IsHost)
            return false;

        lock (Sync)
        {
            var expired = _precommittedHostSeedExpiresAtTicks != 0 &&
                          Environment.TickCount64 >= _precommittedHostSeedExpiresAtTicks;
            if (expired)
                ClearPrecommittedHostRunSeedLocked();

            if (_precommittedHostSeed.HasValue &&
                _precommittedHostSeedSequence > 0 &&
                GameDataSync.IsBossRushLaunchKind(_precommittedHostLaunchKind))
            {
                seed = _precommittedHostSeed.Value;
                sequence = _precommittedHostSeedSequence;
            }
        }

        var previous = RunLaunchCoordinator.GetCurrentHostDescriptor();
        bool changedDoor = sequence > 0 && previous?.Sequence == sequence && previous.Route != bossRushType;
        if (sequence <= 0 || changedDoor)
        {
            // Resume the displaced run before replacing its reservation, even between two hero ticks.
            ReleaseHostDoorLaunch(changedDoor ? "bossrush_door_left" : "bossrush_precommit_expired");
            seed = ForceGenerateServerSeed("bossrush_door_precommit");
            sequence = RegisterHostRunSeed(seed, launchKind, "bossrush_door_precommit");

            lock (Sync)
            {
                _precommittedHostSeed = seed;
                _precommittedHostSeedSequence = sequence;
                _precommittedHostLaunchKind = launchKind;
                _precommittedHostSeedExpiresAtTicks = Environment.TickCount64 + PrecommittedHostSeedTtlMs;
            }
        }

        try
        {
            CommitHostRunLaunchFromHook(seed, sequence, launchKind, bossRushType);
            net.SendSeed(sequence, seed, launchKind);
            _log?.Information(
                "[NetMod][BossRushSeed] Precommitted seq={Sequence} seed={Seed} type={BossRushType} door={DoorCx}:{DoorCy}",
                sequence,
                seed,
                string.IsNullOrWhiteSpace(bossRushType) ? "unknown" : bossRushType,
                doorCx,
                doorCy);
            return true;
        }
        catch (Exception ex)
        {
            _log?.Warning(
                "[NetMod][BossRushSeed] Failed to precommit Boss Rush seed at door={DoorCx}:{DoorCy}: {Message}",
                doorCx,
                doorCy,
                ex.Message);
            return false;
        }
    }

    internal static bool HasPrecommittedHostBossRushLaunch()
    {
        lock (Sync)
        {
            var expired = _precommittedHostSeedExpiresAtTicks != 0 &&
                          Environment.TickCount64 >= _precommittedHostSeedExpiresAtTicks;
            if (expired)
                ClearPrecommittedHostRunSeedLocked();

            return _precommittedHostSeed.HasValue &&
                   _precommittedHostSeedSequence > 0 &&
                   GameDataSync.IsBossRushLaunchKind(_precommittedHostLaunchKind);
        }
    }

    internal static bool HasPendingRemoteBossRushLaunch()
    {
        var descriptor = RunLaunchCoordinator.GetCurrentRemoteDescriptor();
        if (descriptor == null || !descriptor.BossRush)
            return false;

        lock (Sync)
        {
            return descriptor.Sequence > _consumedRemoteSeedSequence &&
                   _remoteSeedSequence == descriptor.Sequence &&
                   RunLaunchCoordinator.HasExecutableRemoteLaunch(descriptor.Sequence);
        }
    }

    internal static bool TryGetPendingRemoteBossRushSeed(out int seed)
    {
        lock (Sync)
        {
            if (_remoteSeed.HasValue &&
                _remoteSeedSequence > _consumedRemoteSeedSequence &&
                GameDataSync.IsBossRushLaunchKind(_remoteLaunchKind))
            {
                seed = _remoteSeed.Value;
                return true;
            }
        }

        seed = 0;
        return false;
    }

    internal static bool TryConsumePrecommittedHostRunSeed(
        string launchKind,
        out int seed,
        out int sequence)
    {
        lock (Sync)
        {
            var expired = _precommittedHostSeedExpiresAtTicks != 0 &&
                          Environment.TickCount64 >= _precommittedHostSeedExpiresAtTicks;
            if (expired)
                ClearPrecommittedHostRunSeedLocked();

            if (!_precommittedHostSeed.HasValue || _precommittedHostSeedSequence <= 0)
            {
                seed = 0;
                sequence = 0;
                return false;
            }

            var requestedNewGame = !string.IsNullOrWhiteSpace(launchKind) &&
                                   launchKind.Contains("NewGame", StringComparison.OrdinalIgnoreCase);
            var stagedNewGame = !string.IsNullOrWhiteSpace(_precommittedHostLaunchKind) &&
                                _precommittedHostLaunchKind.Contains("NewGame", StringComparison.OrdinalIgnoreCase);
            var requestedBossRush = GameDataSync.IsBossRushLaunchKind(launchKind);
            var stagedBossRush = GameDataSync.IsBossRushLaunchKind(_precommittedHostLaunchKind);
            if (!string.Equals(launchKind, _precommittedHostLaunchKind, StringComparison.Ordinal) &&
                !(requestedNewGame && stagedNewGame) &&
                !(requestedBossRush && stagedBossRush))
            {
                seed = 0;
                sequence = 0;
                return false;
            }

            seed = _precommittedHostSeed.Value;
            sequence = _precommittedHostSeedSequence;
            ClearPrecommittedHostRunSeedLocked();
            return true;
        }
    }

    internal static void CancelPrecommittedHostRunSeed(string reason = "precommitted_launch_cancelled")
        => CancelHostSeedIfCurrent(reason, 0, null);

    internal static void CancelHostSeedIfCurrent(string reason, int expectedSequence, NetNode? expectedHost)
    {
        int sequence;
        lock (Sync)
        {
            sequence = _precommittedHostSeedSequence;
            if (expectedHost != null && (!ReferenceEquals(NetRef, expectedHost) || sequence != expectedSequence))
                return;
            ClearPrecommittedHostRunSeedLocked();
        }

        if (sequence > 0)
            CancelHostStructuredLaunch(sequence, reason);
    }

    /// <summary>
    /// A confirmed pause-menu Restart or the all-down death restart is never a Boss Rush door launch. Release a
    /// door commit that still displaces the live run (pending, or expired without a cancel) so the restart is
    /// decided by the resumed run instead of consuming the Boss Rush seed.
    /// </summary>
    internal static void ReleaseHostDoorLaunch(string reason)
    {
        var displacing = RunLaunchCoordinator.GetDisplacingHostSequence();
        int pending;
        lock (Sync)
        {
            pending = _precommittedHostSeedSequence;
            if (pending > 0 || displacing > 0)
                ClearPrecommittedHostRunSeedLocked();
        }

        if (displacing > 0)
            CancelHostStructuredLaunch(displacing, reason);
        if (pending > 0 && pending != displacing)
            CancelHostStructuredLaunch(pending, reason);
    }

    internal static void ClearPrecommittedHostRunSeedLocked()
    {
        _precommittedHostSeed = null;
        _precommittedHostSeedSequence = 0;
        _precommittedHostLaunchKind = string.Empty;
        _precommittedHostSeedExpiresAtTicks = 0;
    }

    public static bool TryGetKnownSeed(out int seed)
    {
        lock (Sync)
        {
            if (_serverSeed.HasValue)
            {
                seed = _serverSeed.Value;
                return true;
            }

            if (_remoteSeed.HasValue)
            {
                seed = _remoteSeed.Value;
                return true;
            }
        }

        seed = 0;
        return false;
    }

    /// <summary>
    /// Protocol seed receive path used by the text NetNode (SEED|seq|seed|kind).
    /// </summary>
    public static void ReceiveHostRunSeed(int sequence, int seed, string launchKind)
    {
        var scheduleInRunReconcile = false;
        lock (Sync)
        {
            if (sequence <= 0)
                return;

            if (sequence < _remoteSeedSequence)
                return;

            if (sequence == _remoteSeedSequence)
            {
                if (_remoteSeed == seed)
                    Monitor.PulseAll(Sync);
                return;
            }

            _remoteSeed = seed;
            _remoteSeedSequence = sequence;
            _remoteLaunchKind = launchKind ?? string.Empty;
            if (_role == NetRole.Client)
            {
                var isBossRushSeed = GameDataSync.IsBossRushLaunchKind(launchKind);
                if (_inActualRun)
                {
                    scheduleInRunReconcile = sequence > _consumedRemoteSeedSequence && !isBossRushSeed;
                }
                else
                {
                    _seedArrived = true;
                    SignalClientLaunchProgressLocked();
                }
            }

            Monitor.PulseAll(Sync);
        }

        _log?.Information(
            "[NetMod] Client received host run seed seq={Sequence} seed={Seed} launch={LaunchKind}",
            sequence,
            seed,
            launchKind ?? string.Empty);

        if (scheduleInRunReconcile)
            ScheduleClientRunSeedReconcile(sequence, seed);
    }

    internal static void ScheduleClientRunSeedReconcile(int sequence, int seed)
    {
        var expectedNet = NetRef;
        var generation = ClientGeneration(expectedNet);
        _ = Task.Run(async () =>
        {
            await Task.Delay(RunSeedTransitionGraceMs).ConfigureAwait(false);
            MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:run-seed-reconcile", () =>
            {
                if (!CanReconcileClientLaunch(expectedNet, generation)) return;
                var shouldRestart = false;
                lock (Sync)
                {
                    if (_role == NetRole.Client && ReferenceEquals(NetRef, expectedNet) && !IsRestartInFlight(expectedNet) &&
                        _inActualRun &&
                        _remoteSeedSequence == sequence &&
                        _consumedRemoteSeedSequence < sequence)
                    {
                        _inActualRun = false;
                        _pendingAutoStart = false;
                        _autoStartTriggered = false;
                        shouldRestart = true;
                    }
                }

                if (shouldRestart)
                    QueueClientRestartFromHostSeed(seed, $"unconsumed_host_launch_seq_{sequence}", expectedNet, generation);
            });
        });
    }

    public static bool TryConsumeNextRemoteRunSeed(out int seed, out int sequence, out string launchKind)
    {
        if (RunLaunchCoordinator.TryConsumeRemoteLaunch(
                RemoteRunSeedWaitMs,
                out var descriptor,
                out var error) &&
            descriptor != null)
        {
            seed = descriptor.RunSeed;
            sequence = descriptor.Sequence;
            launchKind = descriptor.LaunchKind;
            lock (Sync)
            {
                _remoteSeed = seed;
                _remoteSeedSequence = sequence;
                _remoteLaunchKind = launchKind;
                MarkRemoteLaunchSequenceConsumedLocked(sequence);
                _seedArrived = true;
                Monitor.PulseAll(Sync);
            }

            return true;
        }

        _log?.Error("[NetMod][RunLaunch] {Error}", error);
        seed = 0;
        sequence = 0;
        launchKind = string.Empty;
        return false;
    }

    /// <summary>
    /// Marks a remote launch sequence as consumed so host rebroadcasts of the same
    /// RUNEXEC/SEED cannot schedule a false in-run restart after the client already
    /// started that launch.
    /// </summary>
    internal static void MarkRemoteLaunchSequenceConsumed(int sequence, string reason)
    {
        if (sequence <= 0)
            return;

        lock (Sync)
        {
            if (sequence <= _consumedRemoteSeedSequence)
                return;

            MarkRemoteLaunchSequenceConsumedLocked(sequence);
        }

        _log?.Information(
            "[NetMod][RunLaunch] Marked remote launch consumed seq={Sequence} ({Reason})",
            sequence,
            reason);
    }

    internal static void MarkRemoteLaunchSequenceConsumedLocked(int sequence)
    {
        if (sequence > _consumedRemoteSeedSequence)
            _consumedRemoteSeedSequence = sequence;
    }

    public static void RefreshRoomStatusMenuIfVisible()
    {
        if (IsMultiplayerSaveMenuOpen || (!_inHostStatusMenu && !_inClientWaitingMenu))
            return;
        if ((DateTime.UtcNow - _lastRoomStatusAutoRefresh).TotalSeconds < 1.0)
            return;
        _lastRoomStatusAutoRefresh = DateTime.UtcNow;

        MainThreadPump.EnqueueMainThreadCoalesced("ui:auto-refresh-room-status", () =>
        {
            if (IsMultiplayerSaveMenuOpen)
                return;

            var screen = GetTitleScreen();
            if (screen == null)
                return;
            if (_inHostStatusMenu)
                ShowHostStatusMenu(screen);
            else if (_inClientWaitingMenu)
                ShowClientWaitingMenu(screen);
        });
    }

    // The title and the pending ConnectionUI model can both disappear between dispatch and commit.
    // Main thread only. Keep the latest refusal independently of either, scoped to this join.
    private sealed class RefusalNotice(bool host, string title, string detail, string body)
    {
        internal readonly bool Host = host;
        internal readonly string Title = title, Detail = detail, Body = body;
        internal NetNode? Owner = NetRef;
        internal int Request = _steamStartRequest;
        internal long RetryAt;
        internal bool Hosted; // this PC was the host of the session that ended
        internal bool Lan;    // a join over LAN, so OK leads back to its address page

        // A solo run can leave the flag set at the title, before Steam creates a guest session.
        internal bool InRun => (Host || NetRef != null) && IsInActualRun();
    }

    private static RefusalNotice? _pendingRefusal, _drawingRefusal;
    private static string? _steamRefusalTitle;
    internal static string? _hostRefusalNotice;
    private static string? _hostRefusalDetail;
    private static DateTime _lastHostRefusalToastUtc;

    private static void ClearRefusal()
    {
        _pendingRefusal = _drawingRefusal = null;
        _steamRefusalTitle = null;
        _hostRefusalNotice = _hostRefusalDetail = null;
    }

    internal static void RetireHostRefusal()
    {
        if (_pendingRefusal is not { Host: false }) ClearRefusal();
    }

    private static string SameVersion(bool russian) => russian
        ? "Обоим игрокам нужна одна и та же версия Twin Cells."
        : "Both players need the same version of Twin Cells.";

    private static void QueueRefusal(RefusalNotice notice)
    {
        _pendingRefusal = notice;
        notice.RetryAt = Environment.TickCount64 + 250;
        MainThreadPump.EnqueueMainThreadCoalesced("ui:protocol-mismatch", TryShowPendingRefusal);
    }

    private static void TryShowPendingRefusal()
    {
        if (_pendingRefusal is not { } notice) return;
        if (!ReferenceEquals(notice.Owner, NetRef) || notice.Request != _steamStartRequest)
        {
            ClearRefusal();
            return;
        }
        if (notice.InRun)
        {
            if (!notice.Host) return;
            var now = DateTime.UtcNow;
            if ((now - _lastHostRefusalToastUtc).TotalSeconds >= 30)
            {
                _lastHostRefusalToastUtc = now;
                MultiplayerUI.PushSystemMessage(notice.Body + " " + notice.Detail, 8.0, 1.5);
                ClearRefusal();
            }
            return;
        }
        // A departing world still owns the old title. The next title clears the flag.
        if (IsMultiplayerSaveMenuOpen || _menuRebuildDepth > 0 || (ClosingClientWorld && !notice.Host) ||
            GetTitleScreen() is not { } screen)
            return;
        if (notice.Host)
        {
            if (_inHostStatusMenu) ShowHostStatusMenu(screen);
            return;
        }

        screen.clearMenu();
        UiBegin();
        _drawingRefusal = notice;
        ConnectionUI.AddPendingInfo(notice.Title, 0xFF9090);
        if (notice.Detail.Length != 0) UiInfo(notice.Detail, 0xE0E0E0);
        if (notice.Body.Length != 0) UiInfo(notice.Body, 0xE0E0E0);
        UiButton(Localize("OK"), () =>
        {
            screen.clearMenu();
            if (notice.Hosted) ShowHostTransportMenu(screen);
            else if (notice.Lan) ShowConnectionMenu(screen, NetRole.Client);
            else ShowJoinTransportMenu(screen);
        }, Localize(notice.Hosted ? "Back to hosting options" : "Return to join menu"));
        _steamFriendJoinPageActive = _inClientWaitingMenu = _inHostStatusMenu = false;
        screen.ShouldAutoHideConnectionUI(true);
        UiCommit();
    }

    // Main thread only. End a guest session and say why in the menu, once.
    // A run or a first load owns a native world and returns through the title. The notice waits for it.
    private static void LeaveClientLobby(string title, string detail = "", string body = "")
    {
        // The player has already accepted another invite. That join goes on, and this reason is not about it.
        if (RetireForSelectedSteamJoin()) return;
        bool world;
        lock (Sync) world = _inActualRun || ClientLoadingLocked();
        if (world) HandleWorldExit();
        else DisconnectFromMenu(null!, restoreTitle: false);
        QueueRefusal(new RefusalNotice(false, title, detail, body));
    }

    // GEN and LAUNCHMODE precede RUNCOMMIT, and a restart turns this action into NewGame before its commit is
    // replayed. A committed run that is still LoadSave comes from a slot save. Only its host can play it, also
    // after the Boss Rush door, which commits its own kind.
    private static bool HostContinuesAloneLocked() =>
        _structuredLaunchCommitArrived && !TwinCells.Pairs.PairMode.Enabled &&
        RunLaunchCoordinator.GetPendingLaunchIntent().Action == PendingLaunchAction.LoadSave &&
        RunLaunchCoordinator.GetCurrentRemoteDescriptor() is { LaunchKind: not RunLaunchDescriptor.NewGameKind };

    private static void LeaveSoloContinue()
    {
        _log?.Information("[NetMod][RunLaunch] Leaving the lobby: the host continues a slot save alone");
        LeaveClientLobby(
            PairText("You can't join this run.", "К этому забегу нельзя присоединиться."),
            PairText("The host is playing a continued solo save.", "Хост продолжает своё одиночное сохранение."),
            PairText("Ask the host to start a new run or use Pair progress together.",
                "Попросите хоста начать новый забег или играйте в режиме \"Прогресс пары\"."));
    }

    internal static void NotifyProtocolMismatch(
        string remoteBuild,
        int remoteProtocol,
        string localBuild,
        int localProtocol,
        NetRole localRole)
    {
        var russian = TwinCells.UI.GameLanguage.IsRussian();
        var remote = string.IsNullOrWhiteSpace(remoteBuild) ? (russian ? "неизвестно" : "unknown") : remoteBuild.Trim();
        var remoteLabel = LobbyUiPageRules.Value(remote.Length > 48 ? remote[..45] + "..." : remote);
        var detail = localRole == NetRole.Host
            ? string.Create(CultureInfo.InvariantCulture, $"{(russian ? "Отказано" : "Refused")}: {remoteLabel} (p{remoteProtocol})   {(russian ? "Вы" : "You")}: {localBuild} (p{localProtocol})")
            : russian
            ? string.Create(CultureInfo.InvariantCulture, $"Другой игрок: {remoteLabel} (протокол {remoteProtocol}). Вы: {localBuild} (протокол {localProtocol}).")
            : string.Create(CultureInfo.InvariantCulture, $"Other player: {remoteLabel} (protocol {remoteProtocol}). You: {localBuild} (protocol {localProtocol}).");

        // Twin Cells (M0b, project plan section 6): classify the peer and show the Twin Cells refusal text in the game's
        // language. Callers run on the main thread (NetNode.HandleLine is dispatched there), so the language read is safe.
        var kind = PeerCompat.Classify(remoteProtocol, remote);
        // Our own protocol and build, yet refused: the line has no capability token, so part 19 does not run there.
        if (kind == PeerKind.Same) kind = PeerKind.CoreUnavailable;
        var title = PeerCompat.Title(kind, russian);
        var body = kind == PeerKind.OtherTwinCellsBuild ? SameVersion(russian) : PeerCompat.Body(kind, russian);
        _log?.Warning(
            "[TwinCells.Compat] Refused peer: side={Side:l} kind={Kind:l} remoteProtocol={RemoteProtocol} remoteBuild={RemoteBuild:l} localProtocol={LocalProtocol} localBuild={LocalBuild:l} stage={Stage:l}",
            localRole == NetRole.Client ? "client" : "host",
            PeerCompat.LogName(kind),
            remoteProtocol,
            remote,
            localProtocol,
            localBuild,
            NetRef?.RefusalStage ?? "tcp");

        ShowRefusal(localRole == NetRole.Host, title, detail, body);
    }

    // This game cannot serve any peer, so there is no other build to name.
    internal static void NotifyCoreUnavailable(string? disabledBy, NetRole localRole)
    {
        var russian = TwinCells.UI.GameLanguage.IsRussian();
        ShowRefusal(localRole == NetRole.Host, PeerCompat.Title(PeerKind.CoreUnavailable, russian),
            (russian ? "Причина: " : "Reason: ") + (disabledBy ?? PeerCompat.CoreNotStarted(russian)),
            PeerCompat.LocalCoreBody(russian, disabledBy != null));
    }

    private static void ShowRefusal(bool host, string title, string detail, string body)
    {
        ConnectionUI.NotifyConnectionsChanged();

        var notice = new RefusalNotice(host, title, detail, body);
        if (notice.Host)
        {
            _hostRefusalNotice = body;
            _hostRefusalDetail = detail;
        }
        QueueRefusal(notice);
        if (notice.Host && IsInActualRun()) TryShowPendingRefusal();
    }
}
