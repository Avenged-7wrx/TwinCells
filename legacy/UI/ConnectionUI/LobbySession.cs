using System.Runtime.InteropServices;
using Stopwatch = System.Diagnostics.Stopwatch;
using TwinCells.Diagnostics;
using System.Globalization;
using System.Reflection;
using dc.pr;
using dc.ui;
using Newtonsoft.Json;
using Serilog;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using DeadCellsMultiplayerMod.PortableCore;
using DeadCellsMultiplayerMod.Tools;
using ModCore.Modules;


namespace DeadCellsMultiplayerMod
{
    internal static class SteamMenuMetrics
    {
        internal static readonly PerfCounters.Histogram Gap = new("menuGapMs");
        internal static readonly PerfCounters.Gauge Ready = new("lobbyReadyMs");
        internal static readonly PerfCounters.Counter Cancelled = new("cancelCleanups");

        static SteamMenuMetrics() => PerfCounters.Register("STEAM_MENU", Gap, Ready, Cancelled);
    }

    internal static partial class LobbySession
    {
        public static void Initialize(ILogger logger)
        {
            logger.Information("\x1b[32m[[ModEntry.LobbySession] Initializing LobbySession...]\x1b[0m ");
            InitializeRunLaunchHandshake(logger);
            lock (Sync)
            {
                _log = logger;
                _role = NetRole.None;
                _inActualRun = false;
                _serverSeed = null;
                _remoteSeed = null;
                _pendingAutoStart = false;
                _autoStartTriggered = false;
                _continueLaunchInProgress = false;
                _continueLaunchStartedAt = DateTime.MinValue;
                _genArrived = false;
                _seedArrived = false;
                _deathRestartCooldownUntil = DateTime.MinValue;
                _cachedLevelDescSync = null;
                _hostDisconnectCountdownActive = false;
                _hostDisconnectCountdownGame = null;
                _hostDisconnectCountdownUntil = DateTime.MinValue;
                _lastHostDisconnectCountdown = -1;
                _hostDisconnectSavePending = false;
                _hostDisconnectSaveRetryAt = DateTime.MinValue;
                _hostDisconnectSaveDeadline = DateTime.MinValue;
                _menuTransport = ConnectionTransport.Lan;
                _steamLobbyId = 0;
                _steamLobbyCode = string.Empty;
                _steamHostSteamId = 0UL;
                _steamFriendJoinPageActive = false;
                _steamFriendLobbyRefreshInFlight = false;
                _nextSteamFriendLobbyRefreshTicks = 0;
                _steamFriendLobbySignature = string.Empty;
                _steamFriendLobbies.Clear();
                _hasAuthoritativePendingNewGameLaunch = false;
                _authoritativePendingNewGameCustom = false;
                _authoritativePendingNewGameStreamEnabled = false;
                ResetRemoteCoopStateLocked();
                _receivedNewCoopWorldPrepared = false;
                ResetLobbyReadyStateLocked();
                InvalidateGeneratePayloadCacheLocked();
                ResetRunLaunchCompatStateLocked();
                MainThreadPump.ResetMainThreadQueuesLocked();
                ResetClientLaunchSessionLocked();
            }

            RunMultiplayerSaveStartupRecovery(logger);
            TitleMenuHooks.InitializeMenuUiHooks();
        }

        public static void MarkInRun()
        {
            var net = NetRef;
            if (IsRestartInFlight(net) && !TryCompleteRestart(net!))
                return;
            _hostRefusalNotice = _lobbyLine = null;
            int consumeSequence = 0;
            int pendingBossDoor = 0;
            lock (Sync)
            {
                _inActualRun = true;
                _continueLaunchInProgress = false;
                _continueLaunchStartedAt = DateTime.MinValue;
                _clientLevelGraphWaitStartedTicks = 0;
                _clientLevelGraphWaitExpired = false;
                MarkClientLaunchInRunLocked();

                // Belt-and-suspenders: once the hero is live, the current remote execute/seed
                // sequence is definitively consumed. Prevents late host rebroadcasts from
                // forcing unconsumed_host_launch restarts on an already-built world.
                if (_role == NetRole.Client && _remoteSeedSequence > _consumedRemoteSeedSequence &&
                    GameDataSync.IsBossRushLaunchKind(_remoteLaunchKind))
                {
                    // This is the hero in the room containing the door. Its readiness can race
                    // the host's next descriptor and must not consume or confirm that next run.
                    pendingBossDoor = _remoteSeedSequence;
                }
                else
                {
                    consumeSequence = Math.Max(_structuredLaunchExecuteSequence, _remoteSeedSequence);
                    if (consumeSequence > 0)
                        MarkRemoteLaunchSequenceConsumedLocked(consumeSequence);
                }
            }
            ClearClientRestartPending();

            if (pendingBossDoor > 0)
                NotifyClientLaunchQueued(pendingBossDoor, reserveForDoor: true);

            if (consumeSequence > 0)
            {
                _log?.Information(
                    "[NetMod][RunLaunch] Marked remote launch consumed seq={Sequence} (mark_in_run)",
                    consumeSequence);
            }

            // Terminal launch signal, outside the lock because it performs a network send.
            // On the client this also stops the host's launch beacon; on the host it publishes the
            // run-live state that a late joiner replays.
            SendRunReadyFromHero();
        }

        internal static bool IsClientInActualRun()
        {
            var state = ReadSessionSnapshot();
            return state.Role == NetRole.Client && state.InActualRun;
        }

        internal static bool IsInActualRun()
        {
            return ReadSessionSnapshot().InActualRun;
        }

        /// <summary>Read-only current session role, for diagnostics outside this class.</summary>
        internal static NetRole CurrentRole
        {
            get { return RunLaunchCoordinator.CurrentRole; }
        }

        public static void SetRole(NetRole role)
        {
            NetRole previous;
            lock (Sync)
            {
                // Read the previous role INSIDE the lock. Reading it outside let two concurrent
                // transitions observe the same "previous" value, so one of them reported a no-op
                // change to the coordinator and its launch state was never reset for the new role.
                previous = _role;
                _role = role;
                if (role == NetRole.None)
                    ClearStructuredLaunchFlagsLocked();
            }

            var node = NetRef;
            if (previous != role && previous != NetRole.None && node != null &&
                (node.RestartPending || node.ManualRestartDepartingWorld is not null) && node.IsHost == (previous == NetRole.Host))
                node.CloseRestartConnection();

            if (role != NetRole.Host)
                StopHostRunLaunchBeacon($"role_changed_to_{role}");

            RunLaunchCoordinator.OnRoleChanged(previous, role);
            if (previous == NetRole.Client && role != NetRole.Client)
                GameDataSync.ClearRemoteSerializerState(restoreLocal: true, reason: "client_role_ended");
        }

        public static int ForceGenerateServerSeed(string reason)
        {
            var seed = Random.Shared.Next(1, MaxSeed + 1);
            lock (Sync)
            {
                _serverSeed = seed;
            }
            if (_role == NetRole.Host)
                MUser.UpdateCoopRunSeed(seed, _playerId);
            _log?.Information("[NetMod] Generated host seed {Seed} ({Reason})", seed, reason);
            return seed;
        }

        public static bool TryGetHostRunSeed(out int seed)
        {
            lock (Sync)
            {
                if (_serverSeed.HasValue)
                {
                    seed = _serverSeed.Value;
                    return true;
                }
            }

            seed = 0;
            return false;
        }

        internal static void RestartCurrentWorldWithLoading(dc.pr.Game game, dc.LaunchMode launchMode)
        {
            var main = dc.Main.Class.ME;
            if (main == null)
                throw new InvalidOperationException("Main is unavailable for restart launch.");

            PrepareCurrentWorldForRestartTransition(game);
            Mobs.MobsSynchronization.MobsSynchronization.BeforeClientShaderLaunch();
            // A DefaultPause confirmation passes the same two nulls and can still be open.
            // fast = true would read as the launch of a story exit, which the guest refuses.
            _launchingRestart = true;
            try { main.launchGame(launchMode, null, null); }
            finally { _launchingRestart = false; }
        }

        internal static void PrepareCurrentWorldForRestartTransition(dc.pr.Game game)
        {
            // A restart tears the world down exactly like a biome transition does, so it needs the
            // same fence: freeze mob sync mutation before the old registries are destroyed, and let
            // the new level's registry commit reopen it. Without this, packets addressed to the
            // run being discarded were still applied while it was being disposed.
            try { DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition(); } catch { }

            try { ModEntry.Instance?.DisposeCoopGhostRuntimeForWorldTeardown(game); } catch { }

            // Client same-run restart tears down PrisonStart via Level.onDispose. Pre-dispose
            // Homunculi / heal hero.controller here so the later native GC pass cannot hit
            // Homunculus.dispose's unconditional hero.controller.manualLock write.
            var reason = NetRef?.ManualRestartDepartingWorld is not null ? "host_manual_restart_prepare" : "client_restart_prepare";
            try { ModEntry.PrepareLevelProcessTeardown(game.curLevel, reason); } catch { }

            TwinCells.UI.WorldScenes.Retire(game);

            try
            {
                if (game.controller != null)
                    game.controller.manualLock = false;
            }
            catch
            {
            }
        }

        internal static void QueueClientRestartFromHostSeed(int seed, string reason, NetNode? expectedNet, long expectedGeneration)
        {
            MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:client-restart", () =>
            {
                if (!CanReconcileClientLaunch(expectedNet, expectedGeneration)) return;
                MarkClientRestartPending();
                ModEntry.ResetDownedPlayersForRestart();

                var game = ModEntry.Instance?.game;
                if (game?.user == null)
                {
                    _log?.Warning("[NetMod] Skipping client restart ({Reason}): game not ready", reason);
                    lock (Sync)
                    {
                        _seedArrived = true;
                        _autoStartTriggered = false;
                        SignalClientLaunchProgressLocked();
                    }
                    return;
                }

                _log?.Information("[NetMod] Client restarting run from host seed {Seed} ({Reason})", seed, reason);
                GameDataSync.ClearPendingBossRuneReloadState();
                GameDataSync.RestoreRemoteUserData(game.user);
                GameDataSync.ResetGeneratedLevelSyncForRestart();
                GameDataSync.BeginSameRunRestart(seed);
                var restartLaunch = GameDataSync.BuildSameRunRestartLaunchMode();
                try
                {
                    RestartCurrentWorldWithLoading(game, restartLaunch);
                }
                catch (Exception ex)
                {
                    GameDataSync.CancelSameRunRestart();
                    _log?.Warning("[NetMod] Client loading restart failed: {Message}", ex.Message);
                }
            });
        }

        public static bool TryGetRemoteSeed(out int seed)
        {
            lock (Sync)
            {
                if (_remoteSeed.HasValue)
                {
                    seed = _remoteSeed.Value;
                    return true;
                }
            }

            seed = 0;
            return false;
        }

        public static void ReceiveLevelDesc(string json)
        {
            try
            {
                var sync = JsonConvert.DeserializeObject<LevelDescSync>(json);
                if (sync == null) return;

                CacheLevelDescSync(sync);
                NotifyLevelDescReceived();
                _log?.Information("[NetMod] Client received LevelDesc");
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to parse LevelDesc: {Message}", ex.Message);
            }
        }

        public static void ReceiveRemoteUsername(string username)
        {
            var cleaned = CleanUsername(username);
            string previous;
            lock (Sync)
            {
                previous = _remoteUsername;
                if (string.Equals(previous, cleaned, StringComparison.Ordinal))
                    return;

                _remoteUsername = cleaned;
            }

            // Lobby heartbeats re-send the same name ~2/sec; only react on real changes.
            _log?.Information("[NetMod] Received remote username {Username}", cleaned);
            // Username can legitimately be re-announced by handshake replay, reconnect recovery
            // and lobby heartbeats. Treat it as identity state only; connection notifications are
            // emitted by the handshake lifecycle, not every time a name packet changes.
            RequestLobbyMenuRefresh();
        }

        internal static void SendCachedGeneratePayload()
        {
            var net = NetRef;
            if (net == null) return;

            LevelDescSync? levelDesc;
            lock (Sync)
            {
                levelDesc = _cachedLevelDescSync;
            }

            var json = BuildGeneratePayloadJson(levelDesc);
            SendCoopStateToRemote();
            net.SendGeneratePayload(json);
        }

        internal static void CacheLevelDescSync(LevelDescSync? sync)
        {
            lock (Sync)
            {
                _cachedLevelDescSync = sync;
            }
        }

        internal static LevelDescSync? GetCachedLevelDescSync()
        {
            lock (Sync)
            {
                return _cachedLevelDescSync;
            }
        }

        // The first level must load inline once the native Game exists. After the usual
        // lobby grace period, spend the generator's network budget here, outside Sync.
        private static bool InitialLevelPairReady(NetNode net, string target, long sequence, long now)
        {
            var wait = net.InitialLevelWait;
            if (wait == null || wait.Level != target || wait.Sequence != sequence)
                net.InitialLevelWait = wait = new GameDataSync.LevelPairWait(net, target, now, sequence);
            var status = wait.Poll(now);
            if (status == GameDataSync.PairStatus.Waiting) return false;
            net.InitialLevelWait = null;
            if (status == GameDataSync.PairStatus.Expired)
                GameDataSync.AbortMissingLevelPair(net, target);
            return status == GameDataSync.PairStatus.Ready;
        }

        public static void TickMenu(double dt)
        {
            // Tweenie can replace a pending mask fade without invoking its factory (#2901).
            if (_pendingClientLoad is { Creating: false, Fade.done: true } && dc.Main.Class.ME?.curProcess != null)
                _pendingClientLoad = null;
            TwinCells.UI.CoopMenuInput.Watch();
            PollSteamMenuStart();
            ReplaceLostSteamLobby();
            if (NetRef is { LobbyClosed: true }) EndClosedLobby();
            if (restartPairNode != null) CheckPairRestart();
            partnerExit?.Tick();
            KeepPairPaused();
            TickBossRushEntrance();
            if (_inviteLeaves) LeaveForInvite();
            UpdateHostDisconnectCountdown();
            var net = NetRef;
            // HOLD only confirms a checkpoint attempt. The host can still retry or decline.
            if (net is { PauseRequestDeadline: > 0 })
            {
                if (net.RestartPending || !net.IsAlive || !net.PairTogether || !IsInActualRun() || ModEntry.IsLocalPlayerDowned())
                    net.PauseRequestDeadline = 0;
                else if (Environment.TickCount64 >= net.PauseRequestDeadline)
                {
                    net.PauseRequestDeadline = 0;
                    MultiplayerUI.PushSystemMessage(PairText("The host hasn't answered yet.",
                        "Хост пока не ответил.", "El anfitrión aún no ha respondido."));
                }
            }
            if (IsRestartInFlight(net))
            {
                AdvanceRestart(net!);
                return;
            }
            if (DateTime.UtcNow < _autoStartRetryAt)
                return;

            bool shouldStart = false, soloContinue = false, hostRush = false;
            string? missingLevel = null;
            long launchSequence = 0;

            lock (Sync)
            {
                if (_role == NetRole.Client &&
                    !_inActualRun)
                {
                    // Re-arm when late prereqs (LGRAPH / BOSSRUNE) arrive after seed/exec.
                    // Arming is sole-writer via Reevaluate; claim still requires full readiness.
                    ReevaluateClientLaunchArmLocked();
                    soloContinue = HostContinuesAloneLocked();
                    hostRush = !soloContinue && LobbyFacesBossRushLocked(net);
                    if (!soloContinue && !hostRush && TryClaimClientAutoStartLocked())
                    {
                        shouldStart = true;
                        if (_clientLevelGraphWaitExpired && net != null &&
                            RunLaunchCoordinator.GetPendingLaunchIntent().Action != PendingLaunchAction.LoadSave &&
                            RunLaunchCoordinator.GetCurrentRemoteDescriptor() is { } launch &&
                            !GameDataSync.HasPendingRemoteLevelGraph(_cachedLevelDescSync?.LevelId) &&
                            !GameDataSync.HasPendingRemoteLevelGraph("PrisonStart"))
                        {
                            missingLevel = launch.InitialLevelId;
                            launchSequence = launch.Sequence;
                        }
                    }
                }
            }

            if (soloContinue)
                LeaveSoloContinue();
            if (hostRush)
                LeaveHostMode(HostMode.BossRush);
            if (!shouldStart)
                return;

            if (missingLevel != null && !InitialLevelPairReady(net!, missingLevel, launchSequence, Environment.TickCount64))
            {
                lock (Sync)
                    if (ReferenceEquals(net, NetRef) && _remoteSeedSequence == launchSequence &&
                        _clientLaunchPhase == ClientLaunchPhase.Starting)
                        ReleaseClientAutoStartClaimLocked();
                return;
            }
            if (net != null) net.InitialLevelWait = null;

            // A missing TitleScreen reference must not block the launch. TryAutoStartPendingLaunch
            // falls back to Main.launchGame, which is the same entry point the title screen would
            // reach anyway; refusing to start here left the client stranded in the menu holding a
            // complete, valid authoritative launch.
            var ts = GetTitleScreen();
            try
            {
                Mutex? mutex = null;
                bool hasHandle = false;
                try
                {
                    mutex = new Mutex(false, AutoStartMutexName);
                    try
                    {
                        hasHandle = mutex.WaitOne(0);
                    }
                    catch (AbandonedMutexException)
                    {
                        hasHandle = true;
                    }

                    if (!hasHandle)
                    {
                        lock (Sync)
                        {
                            ReleaseClientAutoStartClaimLocked();
                        }
                        _autoStartRetryAt = DateTime.UtcNow.AddMilliseconds(250);
                        return;
                    }

                    if (!ReferenceEquals(net, NetRef) || IsRestartInFlight(net)) return;
                    if (!TryAutoStartPendingLaunch(ts))
                    {
                        FailClientAutoStart(net);
                        return;
                    }
                    // A synchronous story refusal has already released this claim.
                    if (!_autoStartTriggered) return;
                }
                finally
                {
                    if (hasHandle)
                        mutex?.ReleaseMutex();
                    mutex?.Dispose();
                }
                _log?.Information(
                    "[NetMod][RunLaunch] Client auto-started the authoritative run (titleScreen={HasScreen})",
                    ts != null);
            }
            catch (IOException ioEx)
            {
                _log?.Warning("[NetMod][RunLaunch] Auto-start blocked by config lock: {Message}", ioEx.Message);
                FailClientAutoStart(net);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod][RunLaunch] Failed to auto-start new game: {Message}", ex.Message);
                FailClientAutoStart(net);
            }
        }

        internal static void NotifyLevelDescReceived()
        {
            lock (Sync)
            {
                if (_role == NetRole.Client && !_inActualRun)
                    SignalClientLaunchProgressLocked();
            }
        }

        internal static void ShowMultiplayerMenu(TitleScreen screen)
        {
            _steamFriendJoinPageActive = false;
            var prevSuppress = _suppressAutoButton;
            _suppressAutoButton = true;
            var prevIsMain = GetIsMainMenu(screen);
            try
            {
                SetIsMainMenu(screen, false);
                screen.clearMenu();
                UiBegin();
                UiInfo(Localize("Co-op multiplayer"), 0xF7FC65);
                UiInfo(Localize("Host a session or join a friend over LAN or Steam."), 0x9098A8);
                UiButton(
                    GetText.Instance.GetString("Host game"),
                    () => ShowHostTransportMenu(screen),
                    GetText.Instance.GetString("Create a multiplayer session"));
                UiButton(
                    GetText.Instance.GetString("Join game"),
                    () => ShowJoinTransportMenu(screen),
                    GetText.Instance.GetString("Connect to an existing host"));
                UiButton(
                    GetText.Instance.GetString("Back"),
                    () => ReturnFromMultiplayerHubToTitle(screen),
                    GetText.Instance.GetString("Return to main menu"));
                RemoveMenuItems(screen, "About Core Modding", GetText.Instance.GetString("Play multiplayer"));
                _inHostStatusMenu = false;
                _inClientWaitingMenu = false;
                // hubLayout: only this first Host/Join screen uses the wide centered panel.
                UiCommit(hubLayout: true);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to open multiplayer menu: {Message}", ex.Message);
            }
            finally
            {
                SetIsMainMenu(screen, prevIsMain);
                _suppressAutoButton = prevSuppress;
            }
        }

        internal static void ShowHostTransportMenu(TitleScreen screen)
        {
            _steamFriendJoinPageActive = false;
            var prevSuppress = _suppressAutoButton;
            _suppressAutoButton = true;
            var prevIsMain = GetIsMainMenu(screen);
            try
            {
                SetIsMainMenu(screen, false);
                screen.clearMenu();

                UiBegin();
                UiInfo(Localize("Host options"), 0xF7FC65);
                UiInfo(Localize("LAN uses IP/port. Steam uses friends or a lobby code."), 0x9098A8);
                UiButton(
                    GetText.Instance.GetString("Lan host"),
                    () => ShowConnectionMenu(screen, NetRole.Host),
                    GetText.Instance.GetString("Use direct IP/port hosting"));
                UiButton(
                    GetText.Instance.GetString("Steam host"),
                    () => ShowSteamHostModeMenu(screen),
                    GetText.Instance.GetString("Choose who can discover the Steam lobby"));
                UiButton(
                    GetText.Instance.GetString("Back"),
                    () => ShowMultiplayerMenu(screen),
                    GetText.Instance.GetString("Back to multiplayer menu"));

                RemoveMenuItems(screen, "About Core Modding", GetText.Instance.GetString("Play multiplayer"));
                UiCommit();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to open host transport menu: {Message}", ex.Message);
            }
            finally
            {
                SetIsMainMenu(screen, prevIsMain);
                _suppressAutoButton = prevSuppress;
            }
        }

        internal static void ShowSteamHostModeMenu(TitleScreen screen)
        {
            _steamFriendJoinPageActive = false;
            var prevSuppress = _suppressAutoButton;
            _suppressAutoButton = true;
            var prevIsMain = GetIsMainMenu(screen);
            try
            {
                SetIsMainMenu(screen, false);
                screen.clearMenu();

                UiBegin();
                UiInfo(Localize("Steam lobby visibility"), 0xF7FC65);
                UiInfo(Localize("Friends-only stays private. Public creates a shareable lobby code."), 0x9098A8);
                UiButton(
                    GetText.Instance.GetString("Steam friends-only host"),
                    () => StartSteamHost(screen, SteamConnect.SteamLobbyVisibility.FriendsOnly),
                    GetText.Instance.GetString("Create a Steam lobby visible to friends"),
                    textColor: 0x59D5FF);
                UiButton(
                    GetText.Instance.GetString("Steam public host"),
                    () => StartSteamHost(screen, SteamConnect.SteamLobbyVisibility.Public),
                    GetText.Instance.GetString("Create a public Steam lobby with a shareable code"),
                    textColor: 0x59D5FF);
                UiButton(
                    GetText.Instance.GetString("Back"),
                    () => ShowHostTransportMenu(screen),
                    GetText.Instance.GetString("Back to hosting options"));

                RemoveMenuItems(screen, "About Core Modding", GetText.Instance.GetString("Play multiplayer"));
                UiCommit();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to open Steam host mode menu: {Message}", ex.Message);
            }
            finally
            {
                SetIsMainMenu(screen, prevIsMain);
                _suppressAutoButton = prevSuppress;
            }
        }

        internal static void ShowJoinTransportMenu(TitleScreen screen)
        {
            _steamFriendJoinPageActive = true;

            var prevSuppress = _suppressAutoButton;
            _suppressAutoButton = true;
            var prevIsMain = GetIsMainMenu(screen);
            try
            {
                SetIsMainMenu(screen, false);
                screen.clearMenu();

                UiBegin();
                UiInfo(Localize("Join a session"), 0xF7FC65);
                if (_steamFriendLobbies.Count > 0)
                    UiInfo(Localize("Friends hosting right now appear below."), 0x9098A8);
                else
                    UiInfo(Localize("No friends currently hosting — list refreshes automatically."), 0x9098A8);
                UiButton(
                    GetText.Instance.GetString("Lan join"),
                    () =>
                    {
                        _steamFriendJoinPageActive = false;
                        ShowConnectionMenu(screen, NetRole.Client);
                    },
                    GetText.Instance.GetString("Connect by IP/port"));

                if (_steamFriendLobbies.Count > 0)
                {
                    foreach (var friendLobby in _steamFriendLobbies)
                    {
                        var capturedLobbyId = friendLobby.LobbyId;
                        var capturedHostSteamId = friendLobby.HostSteamId;
                        var displayName = string.IsNullOrWhiteSpace(friendLobby.PersonaName)
                            ? Localize("Steam friend")
                            : friendLobby.PersonaName.Trim();

                        ConnectionUI.AddPending(new ConnectionUI.PendingButton
                        {
                            Label = $"{displayName} - {Localize("Join")}",
                            Help = Localize("Join this friend's Steam lobby"),
                            Color = 0x59D5FF,
                            Key = capturedLobbyId.ToString(),
                            OnClick = () =>
                            {
                                _steamFriendJoinPageActive = false;
                                HandleSteamFriendLobbyJoinRequest(capturedLobbyId, capturedHostSteamId);
                            }
                        });
                    }
                }

                UiButton(
                    Localize("Open Steam friends"),
                    () => OpenSteamFriendsJoinOverlay(screen),
                    Localize("Open Steam friends and choose Join Game"));

                UiButton(
                    Localize("Join by Steam lobby code (fallback)"),
                    () =>
                    {
                        _steamFriendJoinPageActive = false;
                        StartSteamJoin(screen);
                    },
                    Localize("Connect by Steam lobby id/code from clipboard"));

                UiButton(
                    GetText.Instance.GetString("Back"),
                    () =>
                    {
                        _steamFriendJoinPageActive = false;
                        ShowMultiplayerMenu(screen);
                    },
                    GetText.Instance.GetString("Back to multiplayer menu"));

                RemoveMenuItems(screen, "About Core Modding", GetText.Instance.GetString("Play multiplayer"));
                UiCommit();

                RequestSteamFriendLobbyRefresh(force: _steamFriendLobbies.Count == 0);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to open join transport menu: {Message}", ex.Message);
            }
            finally
            {
                SetIsMainMenu(screen, prevIsMain);
                _suppressAutoButton = prevSuppress;
            }
        }

        internal static void RequestSteamFriendLobbyRefresh(bool force)
        {
            if (!_steamFriendJoinPageActive || _steamFriendLobbyRefreshInFlight)
                return;

            var now = Environment.TickCount64;
            if (!force && now < _nextSteamFriendLobbyRefreshTicks)
                return;

            _steamFriendLobbyRefreshInFlight = true;
            _nextSteamFriendLobbyRefreshTicks = now + SteamFriendLobbyRefreshMs;
            try
            {
                // Keep Steam Friends discovery on the normal game/main-thread pump. The previous
                // background Task could outlive the title screen or process shutdown and call the
                // native Steam API while Hashlink/.NET teardown was already in progress. Friend
                // enumeration is tiny and runs only every 2.5 seconds while this page is visible.
                var lobbies = SteamConnect.GetJoinableFriendLobbies();
                if (!_steamFriendJoinPageActive)
                    return;

                var signature = string.Join(
                    ";",
                    lobbies.Select(x => $"{x.FriendSteamId}:{x.LobbyId}:{x.HostSteamId}:{x.PersonaName}"));

                var changed = !string.Equals(signature, _steamFriendLobbySignature, StringComparison.Ordinal);
                _steamFriendLobbySignature = signature;
                _steamFriendLobbies = lobbies;

                if (!changed)
                    return;

                var current = GetTitleScreen();
                if (current != null)
                    ShowJoinTransportMenu(current);
            }
            catch (Exception ex)
            {
                _log?.Debug("[NetMod][Steam] Friend lobby refresh failed: {Message}", ex.Message);
            }
            finally
            {
                _steamFriendLobbyRefreshInFlight = false;
            }
        }

        internal static void TickSteamFriendLobbyRefresh()
        {
            if (!_steamFriendJoinPageActive)
                return;

            RequestSteamFriendLobbyRefresh(force: false);
        }

        /// <summary>
        /// One-click path for a lobby discovered from the Steam friends list. FriendGameInfo already
        /// gives us the lobby and, in the normal case, its owner, so do not make the player copy a
        /// code or spin up the legacy resolver worker. The transport handshake still validates
        /// protocol/build compatibility before gameplay state is accepted.
        /// </summary>
        internal static void HandleSteamFriendLobbyJoinRequest(ulong lobbyId, ulong hostSteamId)
        {
            var screen = GetTitleScreen();
            if (screen == null || lobbyId == 0UL)
                return;

            if (hostSteamId == 0UL)
            {
                // Steam had the friend/lobby relationship but not the owner yet. Fall back to the
                // existing resolver; the auto-refresh page remains available if the lobby vanished.
                HandleSteamOverlayJoinRequest(lobbyId);
                return;
            }

            _log?.Information(
                "[NetMod][Steam] One-click friend join lobbyId={LobbyId} hostSteamId={HostSteamId}",
                lobbyId,
                hostSteamId);

            _menuSelection = NetRole.Client;
            _menuTransport = ConnectionTransport.Steam;
            // Keep the previous lobby ID available to TakeSteamCleanup until its node retires.
            if ((NetRef ?? ModEntry._net) == null) _steamLobbyId = 0;
            _steamLobbyCode = string.Empty;
            _steamHostSteamId = hostSteamId;
            ApplySteamPersonaUsername();

            PrepareSteamJoinConnectionUiOnly(screen);
            var join = new SteamConnect.JoinLobbyResult
            {
                Success = true,
                LobbyId = lobbyId,
                HostSteamId = hostSteamId,
                PersonaName = string.Empty,
                Endpoint = null,
                Error = string.Empty
            };
            ApplySteamJoinResult(++_steamStartRequest, screen, true, join, fromOverlay: true);
        }

        internal static void ShowConnectionMenu(TitleScreen screen, NetRole role)
        {
            _menuSelection = role;
            _menuTransport = ConnectionTransport.Lan;

            var prevSuppress = _suppressAutoButton;
            _suppressAutoButton = true;
            var prevIsMain = GetIsMainMenu(screen);
            try
            {
                SetIsMainMenu(screen, false);
                screen.clearMenu();

                UiBegin();
                if (role == NetRole.Host)
                {
                    UiInfo(Localize("LAN host setup"), 0xF7FC65);
                    UiInfo(Localize("Share your IP and port with players on the same network."), 0x9098A8);
                }
                else
                {
                    UiInfo(Localize("LAN join setup"), 0xF7FC65);
                    UiInfo(Localize("Enter the host IP and port, then Join."), 0x9098A8);
                }
                UiButton(
                    $"{GetText.Instance.GetString("Username: ")}{_username}",
                    () => EditUsername(screen),
                    GetText.Instance.GetString("Edit display name"),
                    fieldStyle: true);

                UiButton($"{GetText.Instance.GetString("IP: ")}{_mpIp}", () =>
                {
                    OpenTextInput(screen, GetText.Instance.GetString("IP address"), _mpIp, value =>
                    {
                        _mpIp = string.IsNullOrWhiteSpace(value) ? "127.0.0.1" : value;
                        SaveConfig();
                        ShowConnectionMenu(screen, role);
                    }, noSpaces: true, padSet: TwinCells.UI.PadText.Address);
                }, GetText.Instance.GetString("Edit IP"), fieldStyle: true);

                UiButton($"{GetText.Instance.GetString("Port: ")}{_mpPort}", () =>
                {
                    OpenTextInput(screen, GetText.Instance.GetString("Port"), _mpPort.ToString(), value =>
                    {
                        if (!int.TryParse(value, out var parsed) || parsed <= 0 || parsed > 65535)
                            parsed = 1234;
                        _mpPort = parsed;
                        SaveConfig();
                        ShowConnectionMenu(screen, role);
                    }, noSpaces: true, padSet: TwinCells.UI.PadText.Digits);
                }, GetText.Instance.GetString("Edit port"), fieldStyle: true);

                var actionLabel = role == NetRole.Host
                    ? GetText.Instance.GetString("Host")
                    : GetText.Instance.GetString("Join");
                if (role == NetRole.Host)
                {
                    UiButton(actionLabel, () =>
                    {
                        StartHostServerOnly();
                        if (NetRef is not { IsHost: true, IsAlive: true })
                        {
                            ShowConnectionErrorPopup(screen, PairText("Could not start hosting.", "Не удалось создать лобби.", "No se pudo crear la sala."),
                                PairText("Check the port and try again.", "Проверьте порт и повторите попытку.",
                                    "Comprueba el puerto e inténtalo de nuevo."),
                                () => ShowConnectionMenu(screen, role));
                            return;
                        }
                        ShowHostStatusMenu(screen);
                        screen.ShouldAutoHideConnectionUI(true);
                    }, GetText.Instance.GetString("Start hosting"), textColor: 0x59D5FF);
                }
                else
                {
                    UiButton(actionLabel, () =>
                    {
                        if (!StartNetwork(role, screen)) return;
                        ShowClientWaitingMenu(screen);
                        screen.ShouldAutoHideConnectionUI(true);
                    }, GetText.Instance.GetString("Connect to host"), textColor: 0x59D5FF);
                }

                UiButton(
                    GetText.Instance.GetString("Back"),
                    () =>
                    {
                        // Previous screen is the transport picker (LAN / Steam), not the hub.
                        // Do NOT call ShouldAutoHideConnectionUI(false): that sets ConnectionUI
                        // invisible and makes it look like the menu "just closed".
                        if (role == NetRole.Host)
                            ShowHostTransportMenu(screen);
                        else
                            ShowJoinTransportMenu(screen);
                        screen.ShouldAutoHideConnectionUI(true);
                    },
                    role == NetRole.Host
                        ? GetText.Instance.GetString("Back to hosting options")
                        : GetText.Instance.GetString("Back to join options"));
                RemoveMenuItems(screen, "About Core Modding", GetText.Instance.GetString("Play multiplayer"));
                _inHostStatusMenu = false;
                _inClientWaitingMenu = false;
                UiCommit();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to show connection menu: {Message}", ex.Message);
            }
            finally
            {
                SetIsMainMenu(screen, prevIsMain);
                _suppressAutoButton = prevSuppress;
            }
        }

        private static SteamMenuRequest? _steamPending;
        private static object? _steamWaitPanel;
        private static long _hostBegan, _hostFrame;
        private static int _hostGeneration;

        private sealed class SteamMenuRequest(NetNode.SteamStart start, Action publish)
        {
            internal readonly int Generation = _steamStartRequest;
            internal readonly NetNode.SteamStart Start = start;
            internal readonly Action Publish = publish;
            internal bool Current => Generation == _steamStartRequest && _menuSelection == Start.Role &&
                _menuTransport == ConnectionTransport.Steam && !ModEntry.ProcessExitStarted;
        }

        private static void BeginSteamMenuStart(NetRole role, Action publish)
        {
            CancelSteamMenuStart();
            bool host = role == NetRole.Host;
            var start = new NetNode.SteamStart(role, new Steamworks.CSteamID(host ? 0 : _steamHostSteamId),
                host ? _mpPort : 0, host ? _steamLobbyVisibility : SteamConnect.SteamLobbyVisibility.FriendsOnly, _log);
            if (host && (_hostBegan == 0 || _hostGeneration != _steamStartRequest)) MeasureSteamHostStart();
            Volatile.Write(ref _steamPending, new SteamMenuRequest(start, publish));
            if (ModEntry.ProcessExitStarted) CancelSteamMenuStart();
        }

        internal static void CancelSteamMenuStart()
        {
            var pending = Interlocked.Exchange(ref _steamPending, null);
            if (pending == null) return;
            pending.Start.Dispose();
            SteamMenuMetrics.Cancelled.Add();
        }

        // TickMenu follows the normal owner-thread callback pump and main-thread queue drain.
        private static void PollSteamMenuStart()
        {
            if (_hostFrame != 0)
            {
                long now = Stopwatch.GetTimestamp();
                SteamMenuMetrics.Gap.Observe(Stopwatch.GetElapsedTime(_hostFrame, now).TotalMilliseconds);
                // Include the frame doing the final SDK setup, clipboard and UI work.
                _hostFrame = _hostBegan != 0 && _hostGeneration == _steamStartRequest ? now : 0;
            }

            // Only the owner may poll or dispose the candidate. ProcessExit can detach
            // an idle request. A poll already in progress sees its shutdown flag below.
            if (_steamPending == null) return;
            var pending = Interlocked.Exchange(ref _steamPending, null);
            if (pending == null) return;
            var start = pending.Start;
            if (pending.Current)
            {
                bool done;
                try { done = start.Poll(); }
                catch (Exception ex) { start.Error = ex.Message; done = true; }
                if (!done && pending.Current)
                {
                    Volatile.Write(ref _steamPending, pending);
                    if (ModEntry.ProcessExitStarted) CancelSteamMenuStart();
                    return;
                }
            }

            using (start)
            {
                if (!pending.Current) { SteamMenuMetrics.Cancelled.Add(); return; }
                _steamWaitPanel = null;
                long began = _hostBegan;
                _hostBegan = 0;
                if (!start.Ready)
                {
                    ShowSteamStartFailure(start.Role, start.Error);
                    return;
                }
                start.Publish(pending.Publish);
                if (start.Role == NetRole.Host && NetRef?.HostLobbyResult?.Success == true)
                    SteamMenuMetrics.Ready.Set((int)Math.Ceiling(Stopwatch.GetElapsedTime(began).TotalMilliseconds));
            }
        }

        private static void ShowSteamStartFailure(NetRole role, string error)
        {
            _log?.Warning("[NetMod][SteamWorkerError] {Error}", error);
            ResetSteamState();
            var screen = GetTitleScreen();
            if (screen == null) return;
            ShowConnectionErrorPopup(screen, PairText("Connection failed.", "Ошибка подключения.", "Error de conexión."),
                PairText("Check the connection and try again.", "Проверьте подключение и повторите попытку.",
                    "Comprueba la conexión e inténtalo de nuevo."),
                () =>
                {
                    if (role == NetRole.Host) ShowHostTransportMenu(screen);
                    else ShowJoinTransportMenu(screen);
                });
        }

        private static void MeasureSteamHostStart()
        {
            _hostBegan = _hostFrame = Stopwatch.GetTimestamp();
            _hostGeneration = _steamStartRequest;
        }

        private static int _steamStartRequest;
        // The node that was current when the pending Steam lookup was selected.
        private static NetNode? _steamJoinReplaces;

        private static bool DeferSteamHandoff(NetRole role, Action resume)
        {
            CancelSteamMenuStart();
            int request = ++_steamStartRequest;
            if (role == NetRole.Host) MeasureSteamHostStart();
            // StartHostServerOnly reuses a live host. Every actual replacement must seal
            // its old bridge before sampling retirement or the synchronous factory can wait here.
            if (role != NetRole.Host || NetRef is not { IsAlive: true, IsHost: true })
                ModEntry.Instance?.DetachForSteamReplacement();
            var retirement = SteamP2PInProcessBridge.PendingRetirement;
            if (retirement.IsCompleted) return false;
            _ = retirement.ContinueWith(_ => MainThreadPump.EnqueueMainThread(() =>
            {
                if (request == _steamStartRequest && _menuSelection == role && _menuTransport == ConnectionTransport.Steam && !ModEntry.ProcessExitStarted)
                    resume();
            }), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return true;
        }

        internal static void StartSteamHost(
            TitleScreen screen,
            SteamConnect.SteamLobbyVisibility visibility)
        {
            _menuSelection = NetRole.Host;
            _menuTransport = ConnectionTransport.Steam;
            _steamJoinLobbyResolvePending = false;
            _steamJoinReplaces = null;
            _steamLobbyVisibility = visibility;
            if (NetRef is { IsHost: true, IsAlive: true })
            {
                ++_steamStartRequest;
                CancelSteamMenuStart();
                PublishSteamHost(screen);
                return;
            }
            PrepareSteamJoinConnectionUiOnly(screen);
            if (DeferSteamHandoff(NetRole.Host, () => BeginSteamHost(screen))) return;
            BeginSteamHost(screen);
        }

        private static void BeginSteamHost(TitleScreen screen)
        {
            _steamLobbyId = 0;
            _steamLobbyCode = string.Empty;
            _steamHostSteamId = 0UL;
            ConnectionUI.NotifyConnectionsChanged();
            ApplySteamPersonaUsername();
            BeginSteamMenuStart(NetRole.Host, () => PublishSteamHost(screen));
        }

        private static void PublishSteamHost(TitleScreen screen)
        {
            StartHostServerOnly(bindAnyAddress: true);
            if (NetRef == null || !NetRef.IsAlive || !NetRef.IsHost)
            {
                _log?.Warning("[NetMod][Steam] Host start failed: host server was not created");
                ShowConnectionErrorPopup(
                    screen,
                    GetText.Instance.GetString("Steam host failed"),
                    GetText.Instance.GetString("Could not start Steam host. Check console logs."),
                    () => ShowHostTransportMenu(screen));
                return;
            }

            var lobby = NetRef.HostLobbyResult;
            if (lobby == null || !lobby.Success)
            {
                StopNetworkFromMenu();
                _log?.Warning("[NetMod][SteamWorkerError] {Error}", lobby?.Error ?? "Lobby creation failed");
                ShowConnectionErrorPopup(
                    screen,
                    GetText.Instance.GetString("Steam host failed"),
                    GetText.Instance.GetString("Steam lobby creation failed. Check console logs."),
                    () => ShowHostTransportMenu(screen));
                return;
            }

            if (!string.IsNullOrWhiteSpace(lobby.PersonaName))
                ApplySteamPersonaUsername(lobby.PersonaName);

            _steamLobbyId = lobby.LobbyId;
            _steamLobbyCode = SteamConnect.BuildLobbyCodeFromLobbyId(_steamLobbyId);
            if (!NetRef.TrySetSteamHostRichPresence(_steamLobbyId))
                _log?.Warning("[NetMod][Steam] Lobby created, but Steam rich presence could not be published");
            ConnectionUI.NotifyConnectionsChanged();
            _log?.Information("[NetMod][Steam] Host lobby ready: id={LobbyId} code={LobbyCode}", _steamLobbyId, _steamLobbyCode);


            var copied = SteamConnect.TryCopyLobbyCodeToClipboard(_steamLobbyCode)
                         || SteamConnect.TryCopyLobbyIdToClipboard(lobby.LobbyId);
            if (copied)
                MultiplayerUI.PushSystemMessage(Localize("Lobby code copied to clipboard"));

            ShowHostStatusMenu(screen);
            screen.ShouldAutoHideConnectionUI(true);
        }

        internal static void OpenSteamFriendsJoinOverlay(TitleScreen screen)
        {
            if (SteamConnect.TryOpenFriendsOverlay(out var error))
            {
                ShowSteamFriendsHint(screen);
                return;
            }

            _log?.Warning("[NetMod][Steam] Could not open friends overlay: {Error}", error);
            ShowConnectionErrorPopup(
                screen,
                Localize("Steam join failed"),
                Localize("Could not open the Steam friends overlay. Check console logs."),
                () => ShowJoinTransportMenu(screen));
        }

        internal static void StartSteamJoin(TitleScreen screen)
        {
            CancelSteamMenuStart();
            var request = ++_steamStartRequest;
            _menuSelection = NetRole.Client;
            _menuTransport = ConnectionTransport.Steam;
            // Keep the previous lobby ID available to TakeSteamCleanup until its node retires.
            if ((NetRef ?? ModEntry._net) == null) _steamLobbyId = 0;
            _steamLobbyCode = string.Empty;
            _steamHostSteamId = 0UL;
            ApplySteamPersonaUsername();

            _steamJoinLobbyResolvePending = true;
            _steamJoinReplaces = NetRef ?? ModEntry._net;
            PrepareSteamJoinConnectionUiOnly(screen);
            _ = Task.Run(() =>
            {
                var ok = SteamConnect.TryResolveJoinEndpointFromClipboard(out var join);
                MainThreadPump.EnqueueMainThread(() => ApplySteamJoinResult(request, screen, ok, join, fromOverlay: false));
            });
        }

        internal static void HandleSteamOverlayJoinRequest(ulong lobbyId)
        {
            if (!AnswerInviteInWorld(lobbyId)) JoinInvitedLobby(lobbyId);
        }

        private static void JoinInvitedLobby(ulong lobbyId)
        {
            _steamFriendJoinPageActive = false;
            CancelSteamMenuStart();
            var request = ++_steamStartRequest;
            var screen = GetTitleScreen();
            if (screen == null)
            {
                _pendingOverlayJoinLobbyId = lobbyId;
                _pendingOverlayJoinUntil = Environment.TickCount64 + KeptInviteMs;
                _log?.Information("[NetMod][Steam] Overlay join request queued: not at main menu (lobbyId={LobbyId})", lobbyId);
                return;
            }

            _log?.Information("[NetMod][Steam] Overlay join starting: lobbyId={LobbyId} screen=ok", lobbyId);

            _menuSelection = NetRole.Client;
            _menuTransport = ConnectionTransport.Steam;
            // Keep the previous lobby ID available to TakeSteamCleanup until its node retires.
            if ((NetRef ?? ModEntry._net) == null) _steamLobbyId = 0;
            _steamLobbyCode = string.Empty;
            _steamHostSteamId = 0UL;
            ApplySteamPersonaUsername();

            _steamJoinLobbyResolvePending = true;
            _steamJoinReplaces = NetRef ?? ModEntry._net;
            PrepareSteamJoinConnectionUiOnly(screen);
            _ = Task.Run(() =>
            {
                _log?.Information("[NetMod][Steam] Overlay join resolving lobby (lobbyId={LobbyId})", lobbyId);
                var ok = SteamConnect.TryResolveJoinEndpointFromLobbyId(lobbyId, out var join);
                MainThreadPump.EnqueueMainThread(() => ApplySteamJoinResult(request, screen, ok, join, fromOverlay: true));
            });
        }

        internal static void ApplySteamPersonaUsername(string? preferredPersona = null)
        {
            var candidate = string.IsNullOrWhiteSpace(preferredPersona)
                ? GetDefaultUsername()
                : preferredPersona;

            var cleaned = CleanUsername(candidate);
            if (string.IsNullOrWhiteSpace(cleaned))
                return;

            _username = cleaned;
            SaveConfig();
            SendUsernameToRemote();
        }

        // Keep Back available throughout lookup, SDK retirement and transport startup.
        internal static void PrepareSteamJoinConnectionUiOnly(TitleScreen screen)
        {
            var prevSuppress = _suppressAutoButton;
            _suppressAutoButton = true;
            var prevIsMain = GetIsMainMenu(screen);
            try
            {
                SetIsMainMenu(screen, false);
                screen.clearMenu();
                RemoveMenuItems(screen, "About Core Modding", GetText.Instance.GetString("Play multiplayer"));
                _inClientWaitingMenu = false;
                _inHostStatusMenu = false;
                screen.ShouldAutoHideConnectionUI(true);
                bool host = _menuSelection == NetRole.Host;
                var panel = _steamWaitPanel = new object();
                UiBegin();
                UiInfo(host ? PairText("Creating Steam lobby...", "Создание лобби Steam...", "Creando sala de Steam...") :
                    PairText("Joining Steam lobby...", "Подключение к лобби Steam...", "Entrando en la sala de Steam..."), 0xF7FC65);
                UiButton(Localize("Back"), () =>
                {
                    if (_steamWaitPanel != panel || _menuTransport != ConnectionTransport.Steam) return;
                    _steamWaitPanel = null;
                    if (_steamJoinReplaces != null && ReferenceEquals(_steamJoinReplaces, NetRef ?? ModEntry._net))
                        StopNetworkFromMenu();
                    else ResetSteamState();
                    CancelSteamMenuStart();
                    if (host) ShowSteamHostModeMenu(screen);
                    else ShowJoinTransportMenu(screen);
                });
                UiCommit();
                ConnectionUI.NotifyConnectionsChanged();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to prepare Steam join UI: {Message}", ex.Message);
            }
            finally
            {
                SetIsMainMenu(screen, prevIsMain);
                _suppressAutoButton = prevSuppress;
            }
        }

        internal static void ApplySteamJoinResult(int request, TitleScreen screen, bool ok, SteamConnect.JoinLobbyResult join, bool fromOverlay)
        {
            if (request != _steamStartRequest || _menuSelection != NetRole.Client || _menuTransport != ConnectionTransport.Steam)
                return;
            if (ok && join.HostSteamId != 0UL && DeferSteamHandoff(NetRole.Client,
                () => FinishSteamJoin(screen, ok, join, fromOverlay))) return;
            FinishSteamJoin(screen, ok, join, fromOverlay);
        }

        private static void FinishSteamJoin(TitleScreen screen, bool ok, SteamConnect.JoinLobbyResult join, bool fromOverlay)
        {
            _steamJoinLobbyResolvePending = false;
            _steamJoinReplaces = null;

            if (!ok || join.HostSteamId == 0UL) _steamWaitPanel = null;
            if (fromOverlay)
                _log?.Information("[NetMod][Steam] Overlay join result: ok={Ok} error={Error}", ok, join.Error ?? "(none)");

            if (!ok)
            {
                _log?.Warning("[NetMod][SteamWorkerError] {Error}", join.Error);
                // Twin Cells (M0b): a lobby of Alpha2 / the original mod (no tc_proto) or of another Twin Cells build.
                if (TwinCells.Compat.PeerCompat.TryParseLobbyRefusal(join.Error, out var refusedKind))
                {
                    var russian = TwinCells.UI.GameLanguage.IsRussian();
                    _log?.Warning(
                        "[TwinCells.Compat] Refused Steam lobby: kind={Kind:l} lobbyId={LobbyId}",
                        TwinCells.Compat.PeerCompat.LogName(refusedKind),
                        join.LobbyId);
                    ShowConnectionErrorPopup(
                        screen,
                        TwinCells.Compat.PeerCompat.Title(refusedKind, russian),
                        TwinCells.Compat.PeerCompat.Body(refusedKind, russian),
                        () => ShowJoinTransportMenu(screen));
                    return;
                }

                ShowConnectionErrorPopup(
                    screen,
                    Localize("Steam join failed"),
                    InviteFailureText(join.Error),
                    () => ShowJoinTransportMenu(screen));
                return;
            }

            if (!string.IsNullOrWhiteSpace(join.PersonaName))
                ApplySteamPersonaUsername(join.PersonaName);

            if (join.HostSteamId == 0UL && join.Endpoint == null)
            {
                _log?.Warning("[NetMod][Steam] Join failed: lobby endpoint and host Steam id are missing");
                ShowConnectionErrorPopup(
                    screen,
                    Localize("Steam join failed"),
                    Localize("Steam lobby endpoint is invalid. Check console logs."),
                    () => ShowJoinTransportMenu(screen));
                return;
            }

            if (join.Endpoint != null)
            {
                _mpIp = join.Endpoint.Address.ToString();
                _mpPort = join.Endpoint.Port;
                SaveConfig();
            }
            else if (join.HostSteamId != 0UL)
            {
                _log?.Information("[NetMod][Steam] {Source} join: P2P-only (hostSteamId={HostSteamId})", fromOverlay ? "Overlay" : "Clipboard", join.HostSteamId);
            }
            _steamHostSteamId = join.HostSteamId;
            StartNetwork(NetRole.Client, screen, join);
        }

        private static void PublishSteamClient(TitleScreen screen, SteamConnect.JoinLobbyResult join)
        {
            _steamJoinLobbyResolvePending = false;
            _steamLobbyId = join.LobbyId;
            _steamLobbyCode = SteamConnect.BuildLobbyCodeFromLobbyId(_steamLobbyId);
            if (!StartNetwork(NetRole.Client, screen))
            {
                ResetSteamState();
                return;
            }
            // The resolver joined from its own process, which has ended. Pair progress checks the membership of this one.
            SteamConnect.JoinLobbyBestEffort(join.LobbyId);
            NetRef?.JoinWorkerLobby(join.LobbyId);
            ConnectionUI.NotifyConnectionsChanged();
            _log?.Information("[NetMod][Steam] Joined lobby: id={LobbyId} code={LobbyCode} hostSteamId={HostSteamId}", _steamLobbyId, _steamLobbyCode, _steamHostSteamId);
            ShowClientWaitingMenu(screen);
            screen.ShouldAutoHideConnectionUI(true);
        }

        internal static void ShowConnectionErrorPopup(TitleScreen screen, string title, string details, Action onOk)
        {
            var prevSuppress = _suppressAutoButton;
            _suppressAutoButton = true;
            var prevIsMain = GetIsMainMenu(screen);
            try
            {
                SetIsMainMenu(screen, false);
                screen.clearMenu();

                UiBegin();
                UiInfo(title, 0xFF9090);
                if (!string.IsNullOrWhiteSpace(details))
                    UiInfo(details, 0xE0E0E0);

                UiButton(
                    Localize("OK"),
                    onOk,
                    Localize("Return to previous menu"));

                RemoveMenuItems(screen, "About Core Modding", Localize("Play multiplayer"));
                _inClientWaitingMenu = false;
                _inHostStatusMenu = false;
                UiCommit();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to open connection error popup: {Message}", ex.Message);
            }
            finally
            {
                SetIsMainMenu(screen, prevIsMain);
                _suppressAutoButton = prevSuppress;
            }
        }

        internal static bool StartNetwork(NetRole role, TitleScreen screen, SteamConnect.JoinLobbyResult? steamJoin = null)
        {
            try
            {
                if (ModEntry.Instance == null)
                {
                    _log?.Warning("[NetMod] ModEntry instance unavailable for network start");
                }
                else if (role == NetRole.Host)
                {
                    TwinCells.Difficulty.CoopDifficultyHooks.EndRun("start-network");
                    PrepareLobbyForNewNetworkSession(clearRemoteCoopState: true);
                    var streamEnabled = TryGetStreamEnabled(screen);
                    if (_menuTransport == ConnectionTransport.Steam)
                        ModEntry.Instance.StartSteamHostFromMenu(_mpPort, _steamLobbyVisibility);
                    else
                        ModEntry.Instance.StartHostFromMenu(_mpIp, _mpPort);

                    // Prime host-save mobility/rune progression while still on the main thread.
                    // NetNode caches it even with no completed peer, so a different/clean client
                    // save receives this before its launch and first LevelGen.
                    DeadCellsMultiplayerMod.AdvancedCoop.CoopAdvancedHardening.PrimeHostProgressSnapshot(NetRef);

                    SetAuthoritativePendingNewGameLaunch(custom: false, streamEnabled);
                    RememberPendingLaunch(PendingLaunchAction.NewGame, custom: false, streamEnabled, sendToRemote: true);
                    TryLaunchNewGame(screen, custom: false, streamEnabled);
                    return NetRef is { IsHost: true, IsAlive: true };
                }
                else if (role == NetRole.Client)
                {
                    // First entry only schedules the transport. PublishSteamClient re-enters
                    // without a target once the current request has a ready bridge.
                    if (_menuTransport == ConnectionTransport.Steam && steamJoin is { HostSteamId: > 0 } join)
                    {
                        _steamJoinLobbyResolvePending = true;
                        BeginSteamMenuStart(role, () => PublishSteamClient(screen, join));
                        return false;
                    }
                    TwinCells.Difficulty.CoopDifficultyHooks.EndRun("start-network");
                    PrepareLobbyForNewNetworkSession(clearRemoteCoopState: true);
                    if (_menuTransport == ConnectionTransport.Steam)
                    {
                        if (_steamHostSteamId == 0UL)
                        {
                            _log?.Warning("[NetMod][Steam] Client start aborted: host Steam id is missing");
                            ShowConnectionErrorPopup(
                                screen,
                                GetText.Instance.GetString("Steam join failed"),
                                GetText.Instance.GetString("Steam host id is missing. Check console logs."),
                                () => ShowJoinTransportMenu(screen));
                            return false;
                        }
                    }

                    if (_menuTransport == ConnectionTransport.Steam)
                        ModEntry.Instance.StartSteamClientFromMenu(_steamHostSteamId);
                    else
                        ModEntry.Instance.StartClientFromMenu(_mpIp, _mpPort);
                    // TCP publishes the session before ConnectAsync sets IsAlive.
                    if (NetRef is { IsHost: false }) return true;
                }
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to start network: {Message}", ex.Message);
            }
            ShowConnectionErrorPopup(screen, PairText("Connection failed.", "Ошибка подключения.", "Error de conexión."),
                PairText("Check the connection and try again.", "Проверьте подключение и повторите попытку.",
                    "Comprueba la conexión e inténtalo de nuevo."),
                () => ShowJoinTransportMenu(screen));
            return false;
        }

        internal static void StartHostServerOnly(bool bindAnyAddress = false)
        {
            try
            {
                if (ModEntry.Instance == null)
                {
                    _log?.Warning("[NetMod] ModEntry instance unavailable for host start");
                    return;
                }

                if (NetRef != null && NetRef.IsAlive && NetRef.IsHost)
                {
                    PrepareLobbyForNewNetworkSession();
                    return;
                }

                TwinCells.Difficulty.CoopDifficultyHooks.EndRun("start-host");
                PrepareLobbyForNewNetworkSession(clearRemoteCoopState: true);
                if (_menuTransport == ConnectionTransport.Steam)
                {
                    ModEntry.Instance.StartSteamHostFromMenu(_mpPort, _steamLobbyVisibility);
                }
                else
                {
                    var hostIp = bindAnyAddress ? "0.0.0.0" : _mpIp;
                    ModEntry.Instance.StartHostFromMenu(hostIp, _mpPort);
                }

                DeadCellsMultiplayerMod.AdvancedCoop.CoopAdvancedHardening.PrimeHostProgressSnapshot(NetRef);

            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Host start failed: {Message}", ex.Message);
            }
        }

        // internal static void GameDisposeHook(Hook_Game.orig_onDispose orig, Game self)
        // {
        //     try
        //     {
        //         HandleWorldExit(isDisposeHook: true);
        //     }
        //     catch (Exception ex)
        //     {
        //         _log?.Warning("[NetMod] onDispose hook error: {Message}", ex.Message);
        //     }

        //     orig(self);
        // }

        internal static void HandleWorldExit(bool isDisposeHook = false)
        {
            lock (Sync)
            {
                if (_worldExitHandled) return;
                _worldExitHandled = true;
            }

            var roleBefore = _role;
            try
            {
                TwinCells.Pairs.PairNativeIO.KeepDepartingGuest();
                EndNetworkSession(SessionExit.WorldExit);
                _menuSelection = NetRole.None;
                if (roleBefore == NetRole.Client) ForceExitToMainMenu();
            }
            finally
            {
                lock (Sync) _worldExitHandled = false;
            }
        }
    }
}
