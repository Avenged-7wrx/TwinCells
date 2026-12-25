using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using dc.pr;
using dc.ui;
using HaxeProxy.Runtime;
using Newtonsoft.Json;
using ModCore.Utilities;
using Microsoft.Win32;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using DeadCellsMultiplayerMod.PortableCore;
using ModCore.Modules;
using TwinCells.Compat;

namespace DeadCellsMultiplayerMod
{
    internal static partial class LobbySession
    {
        internal static string GetSteamLobbyCodeForUi()
        {
            if (!string.IsNullOrWhiteSpace(_steamLobbyCode))
                return _steamLobbyCode;

            if (_steamLobbyId > 0)
                return SteamConnect.BuildLobbyCodeFromLobbyId(_steamLobbyId);

            return string.Empty;
        }

        internal static bool TryCopySteamLobbyCodeFromUi()
        {
            var code = GetSteamLobbyCodeForUi();
            if (string.IsNullOrWhiteSpace(code))
                return false;

            return SteamConnect.TryCopyLobbyCodeToClipboard(code);
        }

        internal static void AbortClientWorldSync(string reason, NetNode? expectedNet = null, Action<NetNode>? onRetired = null)
        {
            if (CurrentRole != NetRole.Client)
                return;

            expectedNet ??= NetRef;
            if (expectedNet == null) return;
            long generation;
            lock (expectedNet.RestartSync)
            {
                if (!ReferenceEquals(NetRef, expectedNet) || expectedNet.RestartPending) return;
                generation = expectedNet.Restart.Generation;
            }
            QueueOrdinaryWorldExit(expectedNet, generation, reason, onRetired);
        }

        private static void QueueOrdinaryWorldExit(NetNode expectedNet, long generation, string reason, Action<NetNode>? onRetired = null)
        {
            var safeReason = string.IsNullOrWhiteSpace(reason) ? "authoritative world sync failed" : reason.Trim();
            MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:abort-world-desync", () =>
            {
                if (CurrentRole != NetRole.Client || !expectedNet.TryRetireOrdinaryWorld(generation))
                    return;

                onRetired?.Invoke(expectedNet);
                _log?.Error("[NetMod][LevelSync] Aborting client session instead of continuing a divergent world: {Reason}", safeReason);
                // Never keep playing after seed/graph authority has failed. Returning through the
                // normal world-exit path is safer than throwing from a Hashlink generation hook
                // and also guarantees the transport/save/serializer cleanup runs. A run closes its HUD
                // in the same call, so the reason is a menu notice there too.
                LeaveClientLobby(LevelSyncFailed());
            });
        }

        internal static void ForceExitToMainMenu()
        {
            if (ClosingClientWorld && _pendingClientLoad is { Creating: true } load)
            {
                load.ReturnAfterCreation = true;
                return;
            }
            try
            {
                var boot = dc.Boot.Class?.ME;
                if (boot != null)
                {
                    _forcedExit = true;
                    try { boot.returnToMainMenu(); }
                    finally { _forcedExit = false; }
                    return;
                }
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Boot.returnToMainMenu failed: {Message}", ex.Message);
            }

            try
            {
                var titleScreen = GetTitleScreen();
                if (titleScreen != null)
                {
                    titleScreen.mainMenu();
                    return;
                }
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] TitleScreen.mainMenu failed: {Message}", ex.Message);
            }

            try
            {
                var main = dc.Main.Class?.ME;
                if (main != null)
                    _ = main.onExit();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Main.onExit fallback failed: {Message}", ex.Message);
            }
        }

        internal static void ShowHostStatusMenu(TitleScreen screen)
        {
            if (_menuRebuildDepth > 0)
                return;
            _menuRebuildDepth++;
            var prevSuppress = _suppressAutoButton;
            _suppressAutoButton = true;
            var prevIsMain = GetIsMainMenu(screen);
            try
            {
                SetIsMainMenu(screen, false);
                screen.clearMenu();

                UiBegin();
                PublishLobbyDifficulty();
                // MarkInRun clears the displayed row. A rate-limited toast can still
                // be pending when the pair returns, including its original detail.
                if (_pendingRefusal is { Host: true } host)
                {
                    _drawingRefusal = host;
                    _hostRefusalNotice = host.Body;
                    _hostRefusalDetail = host.Detail;
                }
                if (!string.IsNullOrEmpty(_hostRefusalNotice))
                {
                    ConnectionUI.AddPendingInfo(_hostRefusalNotice, 0xFF9090, false, lobbyStatus: true);
                    if (_hostRefusalDetail != null)
                        ConnectionUI.AddPendingInfo(_hostRefusalDetail, 0xE0E0E0, false, lobbyStatus: true);
                }
                DrawLobbyLine();
                if (DrawPairPanel(screen, true)) return;
                if (_menuTransport == ConnectionTransport.Steam)
                    UiInfo(Localize("Steam lobby — invite friends, then launch when everyone is Ready."), 0x9098A8);
                else
                    UiInfo(Localize("LAN lobby — waiting for players. Launch unlocks when everyone is Ready."), 0x9098A8);
                if (_pairNotice != null) PairInfo(_pairNotice, 0xFFD080);
                var waitingText = HostPairWaitingText();
                if (waitingText != null) PairInfo(waitingText, 0xFFD080);
                var continueLabel = GetContinueButtonLabel(screen);
                var startLabel = GetStartNormalModeButtonLabel();
                var canLaunch = AllPlayersReady() && waitingText == null;
                var continueCompatible = IsHostContinueCompatible(out var continueBlockReason);
                var canSelect = waitingText == null && CanChangeDifficulty();
                var canContinue = continueCompatible && (canLaunch || (canSelect &&
                    !IsSelectedHostLaunch(PendingLaunchAction.LoadSave, ResolveCurrentSaveIsCustom(screen))));
                var disabledContinueReason = waitingText ?? (continueCompatible ? "Not all players ready" : ContinueReasonText(continueBlockReason));
                if (!continueCompatible && continueBlockReason == ContinueReasonGuest)
                {
                    disabledContinueReason = PairText("Guest has no matching slot save. Start in Pair progress to continue together.",
                        "У гостя нет сохранения слота. Чтобы продолжить вдвоём, начните в режиме «Прогресс пары».",
                        "El invitado no tiene la misma partida. Usad el progreso en pareja para continuar juntos.");
                    PairInfo(disabledContinueReason, 0xFFD080);
                }
                UiInfo($"Selected mode: {GetPendingLaunchSummaryLabel()}", 0xE0E0E0);
                UiButton(continueLabel, () => ContinueHostRun(screen), canContinue ? Localize("Continue the selected multiplayer save") : Localize(disabledContinueReason), canContinue);
                UiButton(startLabel, () => StartHostRunNormalMode(screen), GetText.Instance.GetString("Launch game"),
                    canLaunch || (canSelect && !IsSelectedHostLaunch(PendingLaunchAction.NewGame, custom: false)), 0x59D5FF);
                UiButton("Custom Mode", () => OpenHostCustomMode(screen), Localize("Configure and launch multiplayer custom mode"),
                    canLaunch || (canSelect && !IsSelectedHostLaunch(PendingLaunchAction.NewGame, custom: true)));
                DrawHostDifficulty(screen, pair: false);
                UiButton(GetReadyButtonLabel(), () => ToggleLocalReadyFromMenu(screen), Localize("Toggle your ready state"));
                UiButton(GetMultiplayerSaveButtonLabel(), () => OpenMultiplayerSlotMenu(screen), Localize("Choose multiplayer save slot"));
                DrawPairOfferNotice();
                UiButton(PairMenuLabel, () => ShowPairOptions(screen), PairMenuLabel);
                if (_menuTransport == ConnectionTransport.Steam && _steamLobbyId != 0UL)
                {
                    UiButton(
                        Localize("Invite Steam friends"),
                        () => OpenSteamHostInviteOverlay(screen),
                        Localize("Open the Steam friends invite list"));
                }
                UiButton(GetText.Instance.GetString("Back"), () =>
                {
                    var transport = _menuTransport;
                    StopNetworkFromMenu();
                    _menuSelection = NetRole.None;
                    // Return to the setup screen that led here — never hide ConnectionUI after Show*.
                    if (transport == ConnectionTransport.Lan)
                        ShowConnectionMenu(screen, NetRole.Host);
                    else
                        ShowHostTransportMenu(screen);
                    screen.ShouldAutoHideConnectionUI(true);
                }, GetText.Instance.GetString("Back to host setup"));

                RemoveMenuItems(screen, "About Core Modding", GetText.Instance.GetString("Play multiplayer"));
                _inHostStatusMenu = true;
                _inClientWaitingMenu = false;
                UiCommit(showLobby: true);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to open host status menu: {Message}", ex.Message);
            }
            finally
            {
                SetIsMainMenu(screen, prevIsMain);
                _suppressAutoButton = prevSuppress;
                _menuRebuildDepth--;
            }
        }

        internal static void OpenSteamHostInviteOverlay(TitleScreen screen)
        {
            if (SteamConnect.TryOpenInviteOverlay(_steamLobbyId, out var error))
                return;

            _log?.Warning("[NetMod][Steam] Could not open lobby invite overlay: {Error}", error);
            ShowConnectionErrorPopup(
                screen,
                Localize("Steam invite failed"),
                Localize("Could not open the Steam invite list. Check console logs."),
                () => ShowHostStatusMenu(screen));
        }

        internal static void ShowClientWaitingMenu(TitleScreen screen)
        {
            if (_menuRebuildDepth > 0)
                return;
            _menuRebuildDepth++;
            var prevSuppress = _suppressAutoButton;
            _suppressAutoButton = true;
            var prevIsMain = GetIsMainMenu(screen);
            try
            {
                SetIsMainMenu(screen, false);
                screen.clearMenu();

                UiBegin();
                DrawLobbyLine();
                if (DrawPairPanel(screen, false)) return;
                UiInfo(Localize("Connected — ready up and wait for the host to launch."), 0x9098A8);
                if (_clientLaunchFailures > 0)
                    PairInfo(_clientLaunchFailures >= ClientLaunchAttemptLimit
                        ? PairText("Launch failed. Wait for a new launch or reconnect.", "Запуск не удался. Дождитесь нового запуска или переподключитесь.",
                            "Error al iniciar. Espera al próximo intento o vuelve a conectarte.")
                        : PairText("Launch failed. Retrying...", "Запуск не удался. Повторяем попытку...", "Error al iniciar. Reintentando..."), 0xFF9090);
                if (_pairNotice != null) PairInfo(_pairNotice, 0xFFD080);
                UiInfo($"Selected mode: {GetPendingLaunchSummaryLabel()}", 0xE0E0E0);
                int revision = DrawClientDifficulty(pair: false);
                if (_menuTransport == ConnectionTransport.Steam)
                    UiInfo(Localize("Transport: Steam"), 0x8A93A6);
                else
                    UiInfo(Localize("Transport: LAN"), 0x8A93A6);
                UiButton(GetReadyButtonLabel(), () => ToggleLocalReadyFromMenu(screen, revision),
                    Localize("Toggle your ready state"), revision > 0);
                UiButton(GetMultiplayerSaveButtonLabel(), () => OpenMultiplayerSlotMenu(screen), Localize("Choose multiplayer save slot"));
                DrawPairOfferNotice();
                UiButton(PairMenuLabel, () => ShowPairOptions(screen), PairMenuLabel);
                UiButton(
                    GetText.Instance.GetString("Disconnect"),
                    () =>
                    {
                        var transport = _menuTransport;
                        DisconnectFromMenu(screen, restoreTitle: false);
                        if (transport == ConnectionTransport.Lan)
                            ShowConnectionMenu(screen, NetRole.Client);
                        else
                            ShowJoinTransportMenu(screen);
                        screen.ShouldAutoHideConnectionUI(true);
                    },
                    GetText.Instance.GetString("Disconnect and return to join options"));

                RemoveMenuItems(screen, "About Core Modding", GetText.Instance.GetString("Play multiplayer"));
                _inClientWaitingMenu = true;
                _inHostStatusMenu = false;
                UiCommit(showLobby: true);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to open client waiting menu: {Message}", ex.Message);
            }
            finally
            {
                SetIsMainMenu(screen, prevIsMain);
                _suppressAutoButton = prevSuppress;
                _menuRebuildDepth--;
            }
        }

        internal static void ShowLobbyNotFoundPopup(TitleScreen screen, JoinFailure failure, bool steam, string? address)
        {
            var prevSuppress = _suppressAutoButton;
            _suppressAutoButton = true;
            var prevIsMain = GetIsMainMenu(screen);
            try
            {
                SetIsMainMenu(screen, false);
                screen.clearMenu();

                UiBegin();
                var (title, detail) = JoinFailureText(failure, address);
                UiInfo(title, 0xFF9090);
                UiInfo(detail, 0xE0E0E0);
                // Back to the page of this join. The LAN page also switches the transport to LAN.
                UiButton(
                    Localize("OK"),
                    () =>
                    {
                        if (steam) ShowJoinTransportMenu(screen);
                        else ShowConnectionMenu(screen, NetRole.Client);
                    },
                    Localize("Return to join menu"));

                RemoveMenuItems(screen, "About Core Modding", GetText.Instance.GetString("Play multiplayer"));
                _inClientWaitingMenu = false;
                _inHostStatusMenu = false;
                UiCommit();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to open lobby not found popup: {Message}", ex.Message);
            }
            finally
            {
                SetIsMainMenu(screen, prevIsMain);
                _suppressAutoButton = prevSuppress;
            }
        }

        internal static void DisconnectFromMenu(TitleScreen screen, bool restoreTitle = true)
        {
            StopNetworkFromMenu();
            LeavePairSelection();
            _pairNotice = null;
            _menuSelection = NetRole.None;
            _inHostStatusMenu = false;
            _inClientWaitingMenu = false;
            if (restoreTitle)
            {
                try
                {
                    ConnectionUI.DismissAndHide();
                    SetIsMainMenu(screen, false);
                    try { screen.clearMenu(); } catch { }
                    screen.mainMenu();
                }
                catch
                {
                    try { screen.mainMenu(); } catch { }
                }
            }
        }

        internal enum SessionExit { Menu, RemoteDisconnect, WorldExit, Replacement, ProcessExit }

        internal static void StopNetworkFromMenu() => EndNetworkSession(SessionExit.Menu);

        internal static void EndNetworkSession(SessionExit exit)
        {
            var node = NetRef ?? ModEntry._net;
            // A rejected WELCOME closes the transport before its queued popup can run.
            // Only that guest may carry the notice back to the join menu.
            var carry = exit == SessionExit.RemoteDisconnect && _pendingRefusal is { Host: false } guest &&
                ReferenceEquals(guest.Owner, node) && guest.Request == _steamStartRequest ? guest : null;
            bool processExit = exit == SessionExit.ProcessExit;
            lock (Sync)
            {
                if (_role == NetRole.Client && (_inActualRun || ClientLoadingLocked() || exit == SessionExit.WorldExit))
                    ClosingClientWorld = true;
            }
            try
            {
                if (exit == SessionExit.Menu || (exit == SessionExit.WorldExit && node?.IsHost == true))
                    NotifyPairBeforeExit();
                // Steam does not tell the other player that this side has left. Without the goodbye he plays on in a
                // frozen world for about 25 s. A lost link has already sent what it could.
                if (exit != SessionExit.RemoteDisconnect && node != null)
                {
                    _log?.Information(node.IsHost ? "[NetMod] Disposing host server..." : "[NetMod] Disconnecting client from host...");
                    node.SendControlAndFlush(node.IsHost ? "KICK" : "BYE", exit == SessionExit.WorldExit ? 320 : 500);
                }
            }
            catch (Exception ex) { _log?.Warning("[NetMod] Session exit notification failed: {Message}", ex.Message); }

            // The co-op run (difficulty and Shared Loot) ends once here, after the pair notice and before the node is
            // released. A menu stop is "stop-network" and a world exit is "world-exit". A replacement or a start failure
            // follows the caller's own EndRun("start-network"/"start-host"); losing the host keeps the client's run until
            // the title ends it; process exit must not touch hooks or native loot.
            if (exit is SessionExit.Menu or SessionExit.WorldExit)
            {
                try { TwinCells.Difficulty.CoopDifficultyHooks.EndRun(exit == SessionExit.WorldExit ? "world-exit" : "stop-network"); }
                catch (Exception ex) { _log?.Warning("[NetMod] Session cleanup failed: {Message}", ex.Message); }
            }

            try { ModEntry.ReleaseSessionOwner(processExit); }
            catch (Exception ex) { _log?.Warning("[NetMod] Session cleanup failed: {Message}", ex.Message); }
            lock (Sync)
            {
                _serverSeed = _remoteSeed = null;
                _remoteSeedSequence = 0;
                _consumedRemoteSeedSequence = 0;
                _remoteLaunchKind = string.Empty;
                ClearPrecommittedHostRunSeedLocked();
                ReservedBossRushDoor = null;
                UnusedBossRushWorld = IntPtr.Zero;
                BossRushExitRun = 0;
                GuestChoosingBosses = _bossListClosed = false;
                ClearClientRestartPending();
                ClearAuthoritativePendingNewGameLaunch();
                InvalidateGeneratePayloadCacheLocked();
                _cachedLevelDescSync = null;
                ResetLobbyLaunchStateLocked();
                ResetRemoteCoopStateLocked();
                ResetLobbyReadyStateLocked();
            }
            ClearRefusal();
            _lobbyLine = null;
            _lastHostRefusalToastUtc = default;
            ResetHostDisconnectCountdown();
            // Replacement already has the transport selection and request of its next join. The replaced
            // guest's lobby id is still published: leave it here, before the next node publishes its own.
            if (exit == SessionExit.Replacement)
            {
                if (node is { IsHost: false } && TakeSteamCleanup(0) is { } cleanup) _ = Task.Run(cleanup);
            }
            else if (!processExit) ResetSteamState();
            if (carry != null && NetRef == null)
            {
                carry.Owner = null;
                carry.Request = _steamStartRequest;
                QueueRefusal(carry);
            }
        }

        internal static void EditUsername(TitleScreen screen)
        {
            OpenTextInput(screen, GetText.Instance.GetString("Username"), _username, value =>
            {
                var cleaned = CleanUsername(value);
                _username = cleaned;
                SaveConfig();
                SendUsernameToRemote();
                ShowConnectionMenu(screen, _menuSelection == NetRole.None ? NetRole.Host : _menuSelection);
            }, noSpaces: true);
        }

        public static void NotifyRemoteConnected(NetRole role)
        {
            ResetHostDisconnectCountdown();
            _lobbyLine = null;
            if (NetRef is { } connected) connected.HiddenDisconnect = null;
            if (TwinCells.Pairs.PairMode.Enabled) NetRef?.StartPair();
            if (role == NetRole.Host)
            {
                if (TwinCells.Pairs.PairMode.Enabled && NetRef is { PairPlayPending: false, PairPlaying: false })
                    DifficultySession.TryReviseSharedLootOffer(DifficultySession.Revision);
                PublishLobbyDifficulty(resend: true);
            }
            SendUsernameToRemote();
            SendLocalReadyState();
            SendCoopStateToRemote();
            SendLocalCosmeticsToRemote();
            // He can join the pair, but not this running world. Without a word the host goes on alone for ever.
            if (role == NetRole.Host && IsInActualRun() && NetRef?.PairPartnerOutside == true)
                TellPartnerInLobby();

            if (role == NetRole.Host)
            {
                SendCachedDataToRemote();
                lock (Sync)
                {
                    if (_inActualRun)
                        SendCachedGeneratePayload();
                }
                ConnectionUI.NotifyConnectionsChanged();

                if (_menuSelection == NetRole.Host && !IsMultiplayerSaveMenuOpen)
                {
                    var ts = GetTitleScreen();
                    if (ts != null) ShowHostStatusMenu(ts);
                }
            }
            else if (role == NetRole.Client)
            {
                ConnectionUI.NotifyConnectionsChanged();
                if (_menuSelection == NetRole.Client && !IsMultiplayerSaveMenuOpen)
                {
                    var ts = GetTitleScreen();
                    if (ts != null) ShowClientWaitingMenu(ts);
                }
            }

            RequestLobbyMenuRefresh();
        }

        private static void SendLocalCosmeticsToRemote()
        {
            var net = NetRef;
            if (net == null || !net.IsAlive)
                return;

            try
            {
                // Lobby cosmetics must be sent before a game/hero bootstrap exists. Resolve through
                // the same title/save/cache path that renders LobbyBeheaded, then force the first
                // wire send through NetNode so a previous session's dedup state cannot suppress it.
                net.SendHeroSkin(_ConnectionUI.ResolveLocalHeroSkin());
                net.SendHeroHeadSkin(_ConnectionUI.ResolveLocalHeroHeadSkin());
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to send lobby cosmetics: {Message}", ex.Message);
            }
        }

        internal static void NotifyClientConnectAttempt(int attempt)
        {
            if (_menuSelection == NetRole.Client && !IsMultiplayerSaveMenuOpen)
            {
                var ts = GetTitleScreen();
                if (ts != null) ShowClientWaitingMenu(ts);
            }
        }

        internal static void NotifyClientConnectFailed(JoinFailure failure = JoinFailure.NoAnswer)
        {
            if (RetireForSelectedSteamJoin())
                return;
            var node = NetRef;
            StopNetworkFromMenu();
            _menuSelection = NetRole.Client;

            // Under the open save chooser the page would be gone unread as soon as the chooser closes.
            if (IsMultiplayerSaveMenuOpen)
            {
                var (title, detail) = JoinFailureText(failure, node?.DialedAddress);
                QueueRefusal(new RefusalNotice(false, title, detail, "") { Lan = node?.UsesSteam != true });
                return;
            }
            var ts = GetTitleScreen();
            if (ts != null) ShowLobbyNotFoundPopup(ts, failure, node?.UsesSteam == true, node?.DialedAddress);
        }

        public static void NotifyRemoteDisconnected(NetRole role)
        {
            var restartNode = NetRef;
            if (role == NetRole.Client && IsRestartInFlight(restartNode))
            {
                FailNativeRestart(restartNode!, "disconnected");
                AdvanceRestart(restartNode!);
                return;
            }
            if (role == NetRole.Client && RetireForSelectedSteamJoin())
                return;
            if (role == NetRole.Host) ReleaseUnusedBossRushDoor();
            // Clear launch ACK/queued/ready state before any reconnect can reuse this NetNode.
            // This matters when one peer restarts its process while the other peer stays alive.
            try { RunLaunchCoordinator.OnRemoteDisconnected(role); } catch { }
            try { ModEntry.Instance?.HandleNetworkDisconnectGhostCleanup(role); } catch { }

            if (role == NetRole.Host)
            {
                var disconnectedName = string.IsNullOrWhiteSpace(_remoteUsername) ? Localize("Guest") : _remoteUsername.Trim();
                var notice = FormatLocalized("{0} disconnected from the server.", disconnectedName);
                if (restartNode != null && SessionHasHud() && !MultiplayerUI.SystemMessagesVisible)
                    restartNode.HiddenDisconnect = notice;
                else TellLobby(notice);
                NotifyPairBeforeExit();
                _remoteUsername = "guest";
                ResetLobbyReadyState();
                lock (Sync)
                {
                    ResetRemoteCoopStateLocked();
                }
                _genArrived = false;
                _seedArrived = false;
                if (EndClosedLobby()) return;
                if (_menuSelection == NetRole.Host && !IsMultiplayerSaveMenuOpen)
                {
                    var ts = GetTitleScreen();
                    if (ts != null) ShowHostStatusMenu(ts);
                }

                MainThreadPump.EnqueueMainThreadCoalesced("ui:refresh-layout-after-disconnect", () => ConnectionUI.RefreshLayoutAfterDisconnect());
                RequestLobbyMenuRefresh();
                return;
            }

            bool wasInRun, wasLoading;
            lock (Sync)
            {
                wasInRun = _inActualRun;
                wasLoading = ClientLoadingLocked();
            }

            var saved = true;
            var disconnectedLaunch = wasInRun && !wasLoading ? RunLaunchCoordinator.GetCurrentRemoteDescriptor() : null;
            if (wasInRun && !wasLoading)
                saved = TrySaveClientWorldBeforeHostAutoExit("host_disconnect");

            var wasWaiting = _inClientWaitingMenu && !IsMultiplayerSaveMenuOpen;
            EndNetworkSession(SessionExit.RemoteDisconnect);
            _menuSelection = NetRole.None;
            _inHostStatusMenu = false;
            _inClientWaitingMenu = false;
            _remoteUsername = "guest";
            var reason = restartNode?.HostLeft != false
                ? Localize("Host disconnected from server.")
                : PairText("Connection to the host was lost.", "Соединение с хостом потеряно.", "Se perdió la conexión con el anfitrión.");
            bool hud = wasInRun && !wasLoading;
            if (hud) MultiplayerUI.PushSystemMessage(reason);
            if (wasLoading)
                ForceExitToMainMenu();
            else if (wasInRun)
                StartHostDisconnectCountdown(disconnectedLaunch, savePending: !saved);
            else if (wasWaiting && GetTitleScreen() is { } title)
                ShowJoinTransportMenu(title);
            // A toast needs a HUD, and nobody sees it behind the pause menu. At the title, in a load and behind such a page the
            // reason is a menu notice, unless the host refused this guest: that refusal is on screen already.
            if ((!hud || !MultiplayerUI.SystemMessagesVisible) && _pendingRefusal == null && restartNode?.RefusalShown != true)
                QueueRefusal(new RefusalNotice(false, reason, "",
                    PairText("You can connect again from the menu.", "Вы можете подключиться снова из меню.",
                        "Puedes volver a conectarte desde el menú.")));

            MainThreadPump.EnqueueMainThreadCoalesced("ui:refresh-layout-after-disconnect", () => ConnectionUI.RefreshLayoutAfterDisconnect());
            RequestLobbyMenuRefresh();
        }

        internal static void SendUsernameToRemote()
        {
            var net = NetRef;
            if (net == null || !net.HasRemote) return;

            try
            {
                net.SendUsername(_username);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to send username: {Message}", ex.Message);
            }
        }

        internal static void SendCachedDataToRemote()
        {
            var net = NetRef;
            if (net == null) return;

            try
            {
                var ld = GetCachedLevelDescSync();
                if (ld != null)
                    net.SendLevelDesc(JsonConvert.SerializeObject(ld));
                SendCoopStateToRemote();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to re-send LevelDesc: {Message}", ex.Message);
            }
        }

        internal static bool AllPlayersReady()
        {
            RefreshPlayersDisplayFromNetwork();
            if (_playersDisplay.Count == 0)
                return false;
            return _playersDisplay.All(p => p.Ready) &&
                (NetRef is not { IsHost: true } net || net.HasDifficultyConsent(DifficultySession.Revision));
        }

        internal static void ClearNetworkCaches()
        {
            lock (Sync)
            {
                _cachedLevelDescSync = null;
                ResetLobbyLaunchStateLocked();
                ResetRemoteCoopStateLocked();
            }
        }

        // A Steam lookup the player selected from a lobby replaces that lobby's node. When the old
        // node ends first, retire it as that replacement and keep the lookup and its selection.
        // In a run or load, the ordinary host-loss exit owns the world and the lookup is cancelled.
        private static bool RetireForSelectedSteamJoin()
        {
            var node = NetRef ?? ModEntry._net;
            if (node == null || !ReferenceEquals(node, _steamJoinReplaces) || !_steamJoinLobbyResolvePending ||
                _menuSelection != NetRole.Client || _menuTransport != ConnectionTransport.Steam)
                return false;
            lock (Sync)
            {
                if (_inActualRun || ClientLoadingLocked())
                    return false;
            }
            _log?.Information("[NetMod][Steam] Previous lobby connection ended while the selected invite resolves");
            EndNetworkSession(SessionExit.Replacement);
            ConnectionUI.NotifyConnectionsChanged();
            return true;
        }

        internal static void ResetSteamState()
        {
            ++_steamStartRequest;
            _steamJoinLobbyResolvePending = false;
            _steamJoinReplaces = null;
            if (TakeSteamCleanup(0) is { } cleanup) _ = Task.Run(cleanup);
            _steamLobbyCode = string.Empty;
            _steamHostSteamId = 0UL;
            ConnectionUI.NotifyConnectionsChanged();
            if (_menuTransport == ConnectionTransport.Steam)
                _menuTransport = ConnectionTransport.Lan;
        }

        // Capture only the old lobby and process. A later reset or quick rejoin may
        // already have published a replacement by the time the SDK monitor is free.
        internal static Action? TakeSteamCleanup(ulong bridgeLobby)
        {
            var lobby = Interlocked.Exchange(ref _steamLobbyId, 0);
            var stop = SteamConnect.TakeHostLobbyWorker();
            if (lobby == 0 || lobby == bridgeLobby) return stop;
            return () =>
            {
                ModEntry.RunSteamNetworkingSerialized(() =>
                {
                    if (Volatile.Read(ref _steamLobbyId) != lobby) SteamConnect.LeaveLobby(lobby);
                });
                stop?.Invoke();
            };
        }

        internal static void StartHostDisconnectCountdown(RunLaunchDescriptor? disconnectedLaunch, bool savePending)
        {
            var now = DateTime.UtcNow;
            _hostDisconnectCountdownActive = true;
            CaptureHostDisconnectCountdownGame();
            _hostDisconnectCountdownUntil = now.AddSeconds(HostDisconnectCountdownSeconds);
            _lastHostDisconnectCountdown = HostDisconnectCountdownSeconds;
            _hostDisconnectSavePending = savePending;
            _forceMultiplayerSaveStore = savePending;
            if (savePending)
            {
                _hostDisconnectSaveRetryAt = now.AddMilliseconds(HostDisconnectSaveRetryMs);
                _hostDisconnectSaveDeadline = now.AddSeconds(HostDisconnectSaveMaxSeconds);
            }
            else
            {
                _hostDisconnectSaveRetryAt = DateTime.MinValue;
                _hostDisconnectSaveDeadline = DateTime.MinValue;
            }
            // A rejoined Game can reach credits without having called the story hooks yet.
            // Bind the departing launch to the countdown's Game before credits can stop.
            if (disconnectedLaunch != null && _hostDisconnectCountdownGame is { } game)
                MobsSynchronization.TrySelectStoryAchievementRun(game, disconnectedLaunch);
            MultiplayerUI.PushSystemMessage(FormatLocalized("Back to menu in {0}...", HostDisconnectCountdownSeconds));
        }

        internal static void ResetHostDisconnectCountdown()
        {
            _hostDisconnectCountdownActive = false;
            _hostDisconnectCountdownGame = null;
            _hostDisconnectCountdownUntil = DateTime.MinValue;
            _lastHostDisconnectCountdown = -1;
            _hostDisconnectSavePending = false;
            _forceMultiplayerSaveStore = false;
            _hostDisconnectSaveRetryAt = DateTime.MinValue;
            _hostDisconnectSaveDeadline = DateTime.MinValue;
        }

        internal static void UpdateHostDisconnectCountdown()
        {
            // TickMenu also runs without an active connection. Retry from a later tick, never
            // by re-enqueuing from a skipped draw in the same main-thread pump.
            if (_pendingRefusal is { } notice && Environment.TickCount64 >= notice.RetryAt)
                QueueRefusal(notice);
            if (!_hostDisconnectCountdownActive)
                return;

            if (!IsHostDisconnectCountdownGameStillActive())
            {
                _log?.Information("[NetMod] Host-disconnect auto-exit canceled because client already left the run");
                ResetHostDisconnectCountdown();
                ClosingClientWorld = false;
                _titleScreenRef = null; // the next title is not here yet, and the notice of this loss is not for the closed one
                return;
            }

            var now = DateTime.UtcNow;
            if (_hostDisconnectSavePending && now >= _hostDisconnectSaveRetryAt)
            {
                if (TrySaveClientWorldBeforeHostAutoExit("host_disconnect_retry"))
                {
                    _hostDisconnectSavePending = false;
                    _forceMultiplayerSaveStore = false;
                }
                else
                {
                    _forceMultiplayerSaveStore = true;
                    _hostDisconnectSaveRetryAt = now.AddMilliseconds(HostDisconnectSaveRetryMs);
                }
            }

            var remaining = (int)Math.Ceiling((_hostDisconnectCountdownUntil - now).TotalSeconds);
            if (remaining < 0)
                remaining = 0;

            if (remaining != _lastHostDisconnectCountdown)
            {
                _lastHostDisconnectCountdown = remaining;
                MultiplayerUI.PushSystemMessage(FormatLocalized("Back to menu in {0}...", remaining));
            }

            if (remaining > 0)
                return;

            if (_hostDisconnectSavePending && now < _hostDisconnectSaveDeadline)
            {
                _hostDisconnectCountdownUntil = now.AddSeconds(1);
                return;
            }

            _hostDisconnectCountdownActive = false;
            _hostDisconnectCountdownGame = null;
            _hostDisconnectSavePending = false;
            _forceMultiplayerSaveStore = false;
            ForceExitToMainMenu();
        }

        internal static void CaptureHostDisconnectCountdownGame()
        {
            try
            {
                _hostDisconnectCountdownGame = dc.pr.Game.Class.ME ?? ModEntry.Instance?.game;
            }
            catch
            {
                _hostDisconnectCountdownGame = null;
            }
        }

        internal static bool IsHostDisconnectCountdownGameStillActive()
        {
            var scheduledGame = _hostDisconnectCountdownGame;
            if (scheduledGame == null)
                return true;

            try
            {
                // DCCM makes another wrapper for the same game once the garbage collector has taken the last one. So the native
                // object is what counts: a guest whose wrapper had changed stayed in the world of a lost host, alone and without a word.
                return !scheduledGame.destroyed &&
                    (dc.pr.Game.Class.ME ?? ModEntry.Instance?.game)?.HashlinkPointer == scheduledGame.HashlinkPointer;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TrySaveClientWorldBeforeHostAutoExit(string reason)
        {
            if (TwinCells.Pairs.PairMode.Enabled)
            {
                TwinCells.Pairs.PairNativeIO.KeepDepartingGuest();
                GameDataSync.ClearRemoteSerializerState(restoreLocal: true, reason: "pair_disconnect");
                return true;
            }
            try
            {
                var main = dc.Main.Class.ME;
                var user = main?.user;
                if (main == null || user == null)
                    return true;

                // The client world is a transient reconstruction of host-owned graph/entity state.
                // Writing it during a disconnect was the most dangerous possible time: packets may
                // be incomplete and the host serializer identity may still be installed globally.
                // Restore the client's real user/serializer state and let the host-owned MSave stay
                // as the last known-good generation instead of overwriting it with partial state.
                GameDataSync.SwapToOriginalUserData(user);
                GameDataSync.ClearRemoteSerializerState(
                    restoreLocal: true,
                    reason: "client_host_disconnect_no_persist");
                _forceMultiplayerSaveStore = false;
                _log?.Information(
                    "[NetMod][SaveGuard] skipped non-authoritative client world write before host-disconnect auto-exit ({Reason})",
                    reason);
                return true;
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to restore local client state before host-disconnect auto-exit ({Reason}): {Message}", reason, ex.Message);
                return false;
            }
        }

        internal static bool TryValidateClientMultiplayerSave(out string error)
        {
            error = string.Empty;
            try
            {
                var savePath = GetMultiplayerSaveRelativeFilePath(null);
                if (!dc.tool.File.Class.exists.Invoke(MakeHLString(savePath)))
                {
                    error = "no multiplayer save";
                    return false;
                }

                // Same reasoning as TryResolveContinueUser: a readSave probe on an incompatible
                // save throws a HashlinkError that poisons the Haxe VM even though this catch
                // reports it, and the game fatals on a later tick. Presence is all this validation
                // needs; vanilla owns the real load when the player actually continues.
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        internal static string? HostPairWaitingText()
        {
            if (TwinCells.Pairs.PairMode.Bound is not { Host: true, HasPending: true } session) return null;
            return session.HasPending ? TwinCells.Pairs.PairSession.WaitingText(TwinCells.UI.GameLanguage.IsRussian()) : null;
        }

        internal static void NotifyPairBeforeExit()
        {
            TwinCells.Pairs.PairMode.Bound?.PeerDisconnected();
            if (HostPairWaitingText() is { } text) MultiplayerUI.PushSystemMessage(text);
        }

        internal static string Localize(string message)
        {
            return TwinCells.UI.CoopText.Local(message, GetText.Instance?.GetString(message));
        }

        internal static string FormatLocalized(string format, params object[] args)
        {
            var localizedFormat = Localize(format);
            try
            {
                return string.Format(CultureInfo.InvariantCulture, localizedFormat, args);
            }
            catch
            {
                return string.Format(CultureInfo.InvariantCulture, format, args);
            }
        }

        public static void ReceiveGeneratePayload(string json)
        {
            try
            {
                var payload = JsonConvert.DeserializeAnonymousType(json, new
                {
                    levelDesc = new LevelDescSync(),
                    rawDesc = string.Empty,
                    launchAction = string.Empty,
                    launchCustom = false,
                    launchStreamEnabled = false,
                    newCoopWorldPrepared = false,
                    coopId = string.Empty,
                    hostHasContinueSave = false
                });
                if (payload == null) return;

                if (payload.levelDesc != null && !IsChallengeLevel(payload.levelDesc.LevelId))
                {
                    CacheLevelDescSync(payload.levelDesc);
                    _log?.Information("[NetMod] Client cached LevelDescSync from generate payload");
                }

                if (!string.IsNullOrWhiteSpace(payload.rawDesc))
                {
                    _log?.Information("[NetMod] Client received raw LevelDesc: {Json}", payload.rawDesc);
                }

                // Cached GEN supplies world data. A committed restart join can also
                // replace the earlier Continue action while retaining the current offer.
                var net = NetRef;
                if (net is not { HasRemoteLaunchMode: true })
                {
                    ApplyReceivedPendingLaunch(payload.launchAction, payload.launchCustom, payload.launchStreamEnabled);
                    if (!string.IsNullOrWhiteSpace(payload.coopId))
                        ReceiveRemoteCoopState(1, payload.coopId, payload.hostHasContinueSave);
                    lock (Sync)
                    {
                        _receivedLaunchPayload = true;
                        _receivedNewCoopWorldPrepared = payload.newCoopWorldPrepared;
                    }
                    TryStoreRemoteCoopIdForPendingNewGame();
                }
                net?.ResolveRestartJoinLaunch(payload.launchAction, payload.levelDesc?.LevelId);

                lock (Sync)
                {
                    if (_role == NetRole.Client && !_inActualRun)
                    {
                        _genArrived = true;
                        SignalClientLaunchProgressLocked();
                    }
                }

                RequestLobbyMenuRefresh();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to receive generate payload: {Message}", ex.Message);
            }
        }

        internal static bool IsChallengeLevel(string levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId)) return false;
            return levelId.IndexOf("challenge", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal sealed class LevelDescSync
        {
            public string LevelId { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public int MapDepth { get; set; }
            public double MobDensity { get; set; }
            public int MinGold { get; set; }
            public double EliteRoomChance { get; set; }
            public double EliteWanderChance { get; set; }
            public int DoubleUps { get; set; }
            public int TripleUps { get; set; }
            public int QuarterUpsBC3 { get; set; }
            public int QuarterUpsBC4 { get; set; }
            public int WorldDepth { get; set; }
            public int BaseLootLevel { get; set; }
            public double BonusTripleScrollAfterBC { get; set; }
            public double CellBonus { get; set; }
            public int Group { get; set; }
        }

        internal sealed class MenuConfig
        {
            public string user { get; set; } = "guest";
            public string last_ip { get; set; } = "127.0.0.1";
            public int last_port { get; set; } = 1234;
            public string player_id { get; set; } = Guid.NewGuid().ToString("N");
        }

        internal sealed class PlayerInfo
        {
            public int UserId { get; set; }
            public string Name { get; set; } = "guest";
            public bool Ready { get; set; }
            public bool IsHost { get; set; }
        }

        internal static void LoadConfig()
        {
            try
            {
                var path = GetConfigReadPath();
                if (path != null && File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    var cfg = JsonConvert.DeserializeObject<MenuConfig>(json);
                    if (cfg != null)
                    {
                        _username = CleanUsername(string.IsNullOrWhiteSpace(cfg.user) ? GetDefaultUsername() : cfg.user);
                        _mpIp = string.IsNullOrWhiteSpace(cfg.last_ip) ? "127.0.0.1" : cfg.last_ip.Trim();
                        _mpPort = cfg.last_port <= 0 || cfg.last_port > 65535 ? 1234 : cfg.last_port;
                        _playerId = string.IsNullOrWhiteSpace(cfg.player_id) ? Guid.NewGuid().ToString("N") : cfg.player_id.Trim();
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to load config: {Message}", ex.Message);
            }

            _username = CleanUsername(GetDefaultUsername());
            _mpIp = "127.0.0.1";
            _mpPort = 1234;
            _playerId = Guid.NewGuid().ToString("N");
            SaveConfig();
        }

        internal static TwinCells.Pairs.LanIdentity OpenPairLanIdentity()
        {
            var directory = Path.Combine(Path.GetDirectoryName(GetConfigPath())!, "pair-identity");
            var identity = TwinCells.Pairs.LanIdentity.Open(directory, _playerId);
            _playerId = identity.Id.Value[4..];
            return identity;
        }

        internal static void SaveConfig()
        {
            try
            {
                var path = GetConfigPath();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var cfg = new MenuConfig
                {
                    user = _username,
                    last_ip = _mpIp,
                    last_port = _mpPort,
                    player_id = _playerId
                };
                var json = JsonConvert.SerializeObject(cfg, Formatting.Indented);
                File.WriteAllText(path, json);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to save config: {Message}", ex.Message);
            }
        }

        internal static string GetConfigPath()
        {
            var baseDir = AppContext.BaseDirectory;
            var root = Directory.GetParent(baseDir)?.Parent?.Parent?.Parent?.FullName ?? baseDir;
            return TwinCells.Settings.MenuConfigLocation.WritePath(root);
        }

        // Twin Cells (M0b): the file LoadConfig reads. Ours once it exists; until then the base mod's file, read-only.
        internal static string? GetConfigReadPath()
        {
            var baseDir = AppContext.BaseDirectory;
            var root = Directory.GetParent(baseDir)?.Parent?.Parent?.Parent?.FullName ?? baseDir;
            var own = TwinCells.Settings.MenuConfigLocation.WritePath(root);
            var legacy = TwinCells.Settings.MenuConfigLocation.LegacyPath(root);
            var chosen = TwinCells.Settings.MenuConfigLocation.ChooseReadPath(own, File.Exists(own), legacy, File.Exists(legacy));
            if (chosen != null && !string.Equals(chosen, own, StringComparison.Ordinal))
            {
                _log?.Information(
                    "[TwinCells.Settings] Menu config read from the legacy folder (read-only): mods/{Folder:l}/config.json",
                    TwinCells.Compat.LegacyNames.BaseMod);
            }

            return chosen;
        }

        internal static string CleanUsername(string? value)
        {
            var cleaned = string.IsNullOrWhiteSpace(value) ? "guest" : value.Trim();
            cleaned = cleaned.Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
            return cleaned.Length == 0 ? "guest" : cleaned;
        }

        internal static string GetDefaultUsername()
        {
            var steamName = TryGetSteamPersonaName();
            if (!string.IsNullOrWhiteSpace(steamName))
                return CleanUsername(steamName);
            try
            {
                var env = Environment.UserName;
                if (!string.IsNullOrWhiteSpace(env))
                    return CleanUsername(env);
            }
            catch { }
            return "guest";
        }

        internal static string? TryGetSteamPersonaName()
        {
            string? steamPath = null;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                if (key != null)
                {
                    steamPath = key.GetValue("SteamPath") as string;
                    if (string.IsNullOrWhiteSpace(steamPath))
                        steamPath = key.GetValue("InstallPath") as string;
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(steamPath))
            {
                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
                    if (key != null)
                        steamPath = key.GetValue("InstallPath") as string;
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(steamPath))
                return null;

            string loginUsersPath = Path.Combine(steamPath, "config", "loginusers.vdf");
            if (!File.Exists(loginUsersPath))
                return null;

            return TryParseMostRecentPersonaName(loginUsersPath);
        }

        internal static string? TryParseMostRecentPersonaName(string path)
        {
            try
            {
                var lines = File.ReadAllLines(path);
                int depth = 0;
                bool pendingUserBlock = false;
                bool inUserBlock = false;
                int userBlockDepth = 0;
                bool isMostRecent = false;
                string? personaCandidate = null;

                foreach (var rawLine in lines)
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0)
                        continue;

                    if (!inUserBlock && depth == 1 && IsQuotedKeyOnly(line))
                    {
                        pendingUserBlock = true;
                        isMostRecent = false;
                        personaCandidate = null;
                    }

                    if (line.StartsWith("{", StringComparison.Ordinal))
                    {
                        depth++;
                        if (pendingUserBlock && depth == 2)
                        {
                            inUserBlock = true;
                            userBlockDepth = depth;
                            pendingUserBlock = false;
                        }
                        continue;
                    }

                    if (line.StartsWith("}", StringComparison.Ordinal))
                    {
                        if (inUserBlock && depth == userBlockDepth)
                        {
                            if (isMostRecent && !string.IsNullOrWhiteSpace(personaCandidate))
                                return personaCandidate;
                            inUserBlock = false;
                            personaCandidate = null;
                            isMostRecent = false;
                        }
                        depth = Math.Max(0, depth - 1);
                        continue;
                    }

                    if (!inUserBlock)
                        continue;

                    if (TryParseVdfPair(line, out var key, out var value))
                    {
                        if (key.Equals("PersonaName", StringComparison.OrdinalIgnoreCase))
                            personaCandidate = value;
                        else if (key.Equals("MostRecent", StringComparison.OrdinalIgnoreCase))
                            isMostRecent = value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
            catch { }

            return null;
        }

        internal static bool IsQuotedKeyOnly(string line)
        {
            if (!line.StartsWith("\"", StringComparison.Ordinal))
                return false;
            int secondQuote = line.IndexOf('"', 1);
            if (secondQuote < 0)
                return false;
            int thirdQuote = line.IndexOf('"', secondQuote + 1);
            return thirdQuote < 0;
        }

        internal static bool TryParseVdfPair(string line, out string key, out string value)
        {
            key = string.Empty;
            value = string.Empty;
            if (!line.StartsWith("\"", StringComparison.Ordinal))
                return false;
            int keyEnd = line.IndexOf('"', 1);
            if (keyEnd < 0)
                return false;
            int valueStart = line.IndexOf('"', keyEnd + 1);
            if (valueStart < 0)
                return false;
            int valueEnd = line.IndexOf('"', valueStart + 1);
            if (valueEnd < 0)
                return false;
            key = line.Substring(1, keyEnd - 1);
            value = line.Substring(valueStart + 1, valueEnd - valueStart - 1);
            return true;
        }

        internal static void HandleTextInputClipboardShortcuts()
        {
            var textInput = GetActiveTextInput();
            if (textInput == null)
                return;

            if (!IsTextInputActive(textInput))
            {
                ClearActiveTextInput();
                return;
            }

            if (_activeTextInputNoSpaces)
                RemoveSpacesFromTextInput(textInput);

            if (dc.hxd.Key.Class.isPressed(KeyEsc))
            {
                try
                {
                    textInput.cancel();
                }
                finally
                {
                    ClearActiveTextInput();
                }
                return;
            }

            if (dc.hxd.Key.Class.isPressed(KeySpace))
            {
                try
                {
                    textInput.validate();
                }
                finally
                {
                    ClearActiveTextInput();
                }
                return;
            }

            if (!IsCtrlDown())
                return;

            if (dc.hxd.Key.Class.isPressed(KeyC))
            {
                if (TryGetTextInputValue(textInput, out var text))
                    TrySetClipboardText(text);
                return;
            }

            if (dc.hxd.Key.Class.isPressed(KeyV))
            {
                var clip = TryGetClipboardText();
                if (!string.IsNullOrEmpty(clip))
                {
                    if (_activeTextInputNoSpaces)
                        clip = RemoveSpaces(clip);
                    TrySetTextInputValue(textInput, clip);
                }
            }
        }

        internal static bool IsCtrlDown()
        {
            return dc.hxd.Key.Class.isDown(KeyCtrl) || dc.hxd.Key.Class.isDown(KeyLCtrl) || dc.hxd.Key.Class.isDown(KeyRCtrl);
        }

        internal static void RegisterActiveTextInput(TextInput input, bool noSpaces)
        {
            lock (TextInputSync)
            {
                _activeTextInputRef = new WeakReference<TextInput?>(input);
                _activeTextInputNoSpaces = noSpaces;
            }
        }

        internal static void ClearActiveTextInput()
        {
            lock (TextInputSync)
            {
                _activeTextInputRef = null;
                _activeTextInputNoSpaces = false;
            }
        }

        internal static TextInput? GetActiveTextInput()
        {
            lock (TextInputSync)
            {
                if (_activeTextInputRef != null && _activeTextInputRef.TryGetTarget(out var input))
                    return input;
            }

            return null;
        }

        internal static bool IsTextInputActive(TextInput input)
        {
            var active = GetMemberValue(input, "isActive", true) ?? GetMemberValue(input, "active", true);
            if (active is bool activeBool)
                return activeBool;

            var visible = GetMemberValue(input, "visible", true) ?? GetMemberValue(input, "isVisible", true);
            if (visible is bool visibleBool)
                return visibleBool;

            var target = GetTextInputTarget(input);
            var focused = GetMemberValue(target, "hasFocus", true) ?? GetMemberValue(target, "focused", true);
            if (focused is bool focusedBool)
                return focusedBool;

            return true;
        }

        internal static object? GetTextInputTarget(TextInput input)
        {
            return GetMemberValue(input, "input", true)
                ?? GetMemberValue(input, "textInput", true)
                ?? GetMemberValue(input, "textField", true)
                ?? input;
        }

        internal static bool TryGetTextInputValue(TextInput input, out string text)
        {
            text = string.Empty;
            var target = GetTextInputTarget(input);
            if (target == null)
                return false;

            var value = GetMemberValue(target, "text", true)
                ?? GetMemberValue(target, "value", true)
                ?? GetMemberValue(target, "str", true);
            if (value == null)
                return false;

            if (value is dc.String ds)
            {
                text = ds.ToString() ?? string.Empty;
                return true;
            }

            text = value.ToString() ?? string.Empty;
            return true;
        }

        internal static bool TrySetTextInputValue(TextInput input, string text)
        {
            var target = GetTextInputTarget(input);
            if (target == null)
                return false;

            if (TryInvokeTextInputSetter(target, MakeHLString(text))
                || TryInvokeTextInputSetter(target, text))
                return true;

            return TrySetMember(target, "text", MakeHLString(text))
                || TrySetMember(target, "value", MakeHLString(text))
                || TrySetMember(target, "str", MakeHLString(text))
                || TrySetMember(target, "text", text)
                || TrySetMember(target, "value", text)
                || TrySetMember(target, "str", text);
        }

        internal static bool TryInvokeTextInputSetter(object target, object value)
        {
            var type = target.GetType();
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase;
            foreach (var name in new[] { "setText", "set_text", "setValue", "set_value" })
            {
                var method = type.GetMethod(name, flags);
                if (method == null)
                    continue;

                try
                {
                    method.Invoke(target, new[] { value });
                    return true;
                }
                catch
                {
                    // Try next setter.
                }
            }

            return false;
        }

        internal static void RemoveSpacesFromTextInput(TextInput input)
        {
            if (!TryGetTextInputValue(input, out var text))
                return;

            if (!text.Contains(' ', StringComparison.Ordinal))
                return;

            TrySetTextInputValue(input, RemoveSpaces(text));
        }

        internal static string RemoveSpaces(string value)
        {
            return value.Replace(" ", string.Empty, StringComparison.Ordinal);
        }

        internal static string? TryGetClipboardText()
        {
            try
            {
                if (!IsClipboardFormatAvailable(CfUnicodeText))
                    return null;
                if (!OpenClipboard(IntPtr.Zero))
                    return null;

                try
                {
                    var handle = GetClipboardData(CfUnicodeText);
                    if (handle == IntPtr.Zero)
                        return null;

                    var ptr = GlobalLock(handle);
                    if (ptr == IntPtr.Zero)
                        return null;

                    try
                    {
                        return Marshal.PtrToStringUni(ptr);
                    }
                    finally
                    {
                        GlobalUnlock(handle);
                    }
                }
                finally
                {
                    CloseClipboard();
                }
            }
            catch
            {
                return null;
            }
        }

        internal static bool TrySetClipboardText(string text)
        {
            try
            {
                if (!OpenClipboard(IntPtr.Zero))
                    return false;

                try
                {
                    if (!EmptyClipboard())
                        return false;

                    var bytes = (text.Length + 1) * 2;
                    var hGlobal = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
                    if (hGlobal == IntPtr.Zero)
                        return false;

                    var target = GlobalLock(hGlobal);
                    if (target == IntPtr.Zero)
                    {
                        GlobalFree(hGlobal);
                        return false;
                    }

                    try
                    {
                        Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
                        Marshal.WriteInt16(target, text.Length * 2, 0);
                    }
                    finally
                    {
                        GlobalUnlock(hGlobal);
                    }

                    if (SetClipboardData(CfUnicodeText, hGlobal) == IntPtr.Zero)
                    {
                        GlobalFree(hGlobal);
                        return false;
                    }

                    return true;
                }
                finally
                {
                    CloseClipboard();
                }
            }
            catch
            {
                return false;
            }
        }

        internal static void OpenTextInput(TitleScreen screen, string title, string initial, Action<string> onValidate, bool noSpaces = false, string? padSet = null)
        {
            try
            {
                ClearActiveTextInput();
                if (noSpaces && initial.Contains(' ', StringComparison.Ordinal))
                    initial = RemoveSpaces(initial);
                var initialText = initial ?? string.Empty;
                // Custom ConnectionUI prompt (stock TextInput dialog is too ugly for the hub).
                ConnectionUI.ShowTextPrompt(
                    title,
                    initialText,
                    value =>
                    {
                        var text = value ?? string.Empty;
                        if (noSpaces)
                            text = RemoveSpaces(text);
                        onValidate(text);
                    },
                    onCancel: null,
                    noSpaces: noSpaces,
                    padSet: padSet);
            }
            catch (Exception ex)
            {
                ClearActiveTextInput();
                _log?.Warning("[NetMod] Failed to open text input: {Message}", ex.Message);
            }
        }

        internal static void TryAddMenuButton(TitleScreen screen, string label, Action onClick, string? help = null, int? textColor = null)
        {
            try
            {
                AddMenuButton(screen, label, onClick, help, isEnabled: null, textColor: textColor);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Menu add failed for {Label}: {Message}", label, ex.Message);
            }
        }

        /// <summary>
        /// Shared menu-button helper. <paramref name="textColor"/> is opt-in and defaults to the
        /// vanilla white: this method builds Host game, Join game, Ready, Disconnect, OK, Back and
        /// most other entries, so a hardcoded accent here would recolour the entire mod UI.
        /// </summary>
        internal static void AddMenuButton(TitleScreen screen, string label, Action onClick, string? help = null, bool? isEnabled = null, int? textColor = null)
        {
            var cb = new HlAction(onClick);
            var labelStr = MakeHLString(label);
            var helpStr = MakeHLString(help ?? string.Empty);
            int colorVal = textColor ?? 0xFFFFFF;
            var color = Ref<int>.From(ref colorVal);
            screen.addMenu(labelStr, cb, helpStr, isEnabled, color);
        }

        internal static void AddInfoLine(TitleScreen screen, string text, int? infoColor = null)
        {
            int colorVal = infoColor ?? 0xFFFFFF;
            var labelStr = MakeHLString(text);
            var helpStr = MakeHLString(string.Empty);
            var color = Ref<int>.From(ref colorVal);
            var cb = new HlAction(() => { });
            screen.addMenu(labelStr, cb, helpStr, false, color);
        }

        // ---------------------------------------------------------------- ConnectionUI routing

        /// <summary>Starts a ConnectionUI screen (clears the pending model, makes the hub visible).</summary>
        internal static void UiBegin()
        {
            _drawingRefusal = null;
            _steamRefusalTitle = null;
            ConnectionUI.BeginMenu();
        }

        /// <summary>Adds a pretty button to the current ConnectionUI screen.</summary>
        internal static void UiButton(string label, Action onClick, string? help = null, bool? isEnabled = null, int? textColor = null, bool fieldStyle = false)
        {
            ConnectionUI.AddPendingButton(label, help ?? string.Empty, isEnabled ?? true, textColor ?? 0xFFFFFF, onClick, fieldStyle);
        }

        /// <summary>Adds an informational line to the current ConnectionUI screen.</summary>
        internal static void UiInfo(string text, int? infoColor = null)
        {
            // FinishSteamJoin supplies PeerCompat.Title then Body. Use the same
            // explanation for the first paint and any retries of this pre-P2P popup.
            if (_steamRefusalTitle is { } title)
            {
                _steamRefusalTitle = null;
                bool ru = title == PeerCompat.TitleRu;
                if (text is PeerCompat.OtherBuildRu or PeerCompat.OtherBuildEn)
                    text = SameVersion(ru);
                string detail = ru
                    ? "Версии не совпали при проверке лобби Steam. До подключения хоста уведомить нельзя."
                    : "Steam lobby versions differ. The host cannot be notified before P2P.";
                _steamFriendJoinPageActive = false;
                _drawingRefusal = new RefusalNotice(false, title, detail, text);
                QueueRefusal(_drawingRefusal);
                ConnectionUI.AddPendingInfo(detail, 0xE0E0E0);
            }
            else if (infoColor == 0xFF9090 && text is PeerCompat.TitleRu or PeerCompat.TitleEn)
                _steamRefusalTitle = text;
            ConnectionUI.AddPendingInfo(text, infoColor ?? 0xFFFFFF);
        }

        /// <summary>Renders the current ConnectionUI screen.</summary>
        internal static void UiCommit(bool showLobby = false, bool hubLayout = false)
        {
            // Shown on every lobby rebuild while this pair store stays open (not once): the in-run HUD is not
            // available at the title, so the lobby line is the notice.
            if ((showLobby || _pairOptions) && TwinCells.Pairs.PairMode.Bound?.Store.DraftRecovered == true)
            {
                // Recovery can also pick an earlier draft, or leave no save to open.
                var message = PairText("The damaged pair draft was moved to quarantine.",
                    "Повреждённый черновик пары перемещён в карантин.",
                    "El guardado provisional dañado se ha puesto en cuarentena.");
                PairInfo(message, 0xFFD080);
            }
            if (showLobby && _storageNotice is { } notice) PairInfo(notice, 0xFFD080);
            var drawing = _drawingRefusal;
            if (drawing is { Host: false } && (_menuRebuildDepth > 0 || IsMultiplayerSaveMenuOpen || drawing.InRun))
                return;
            ConnectionUI.CommitMenu(showLobby, hubLayout);
            // CommitMenu silently skips a missing/destroyed panel. A different menu's
            // successful commit must not consume this one either.
            if (drawing != null && ReferenceEquals(drawing, _pendingRefusal) &&
                ReferenceEquals(drawing, _drawingRefusal) && ConnectionUI.set_visible)
                _pendingRefusal = _drawingRefusal = null;
        }

        /// <summary>
        /// Leaves the multiplayer hub and forces a real TitleScreen main-menu rebuild.
        /// ShowMultiplayerMenu clears menu items then restores isMainMenu=true, so a bare
        /// <c>mainMenu()</c> can no-op and leave an empty title under a leftover hub.
        /// </summary>
        internal static void ReturnFromMultiplayerHubToTitle(TitleScreen screen)
        {
            try
            {
                StopNetworkFromMenu();
                ConnectionUI.DismissAndHide();
                // Force TitleScreen to treat this as a fresh main-menu build.
                SetIsMainMenu(screen, false);
                try { screen.clearMenu(); } catch { }
                screen.mainMenu();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Return to title failed: {Message}", ex.Message);
                try
                {
                    ConnectionUI.DismissAndHide();
                    SetIsMainMenu(screen, false);
                    screen.mainMenu();
                }
                catch { }
            }
        }

        /// <summary>Shows the ConnectionUI lobby display (player list + lobby code).</summary>
        internal static void UiLobby()
        {
            ConnectionUI.ShowLobbyMode();
        }

        internal static object? GetMemberValue(object? obj, string name, bool ignoreCase)
        {
            if (obj == null || string.IsNullOrWhiteSpace(name)) return null;

            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var type = obj.GetType();
            var flags = ignoreCase ? Flags | BindingFlags.IgnoreCase : Flags;
            try
            {
                var prop = type.GetProperty(name, flags);
                if (prop != null) return prop.GetValue(obj);

                var field = type.GetField(name, flags);
                if (field != null) return field.GetValue(obj);
            }
            catch { }

            return null;
        }

        internal static bool TrySetMember(object? obj, string name, object? value)
        {
            if (obj == null || string.IsNullOrWhiteSpace(name)) return false;

            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase;
            var type = obj.GetType();
            try
            {
                var prop = type.GetProperty(name, Flags);
                if (prop != null && prop.CanWrite)
                {
                    prop.SetValue(obj, value);
                    return true;
                }

                var field = type.GetField(name, Flags);
                if (field != null)
                {
                    field.SetValue(obj, value);
                    return true;
                }
            }
            catch { }

            return false;
        }

        internal static dc.String MakeHLString(string value)
        {
            return value.AsHaxeString();
        }

        internal static bool GetIsMainMenu(TitleScreen screen)
        {
            try
            {
                var val = GetMemberValue(screen, "isMainMenu", true);
                if (val is bool b) return b;
            }
            catch { }
            return false;
        }

        internal static void SetIsMainMenu(TitleScreen screen, bool value)
        {
            try
            {
                TrySetMember(screen, "isMainMenu", value);
            }
            catch { }
        }

        internal static int GetArrayLength(object arrObj)
        {
            try
            {
                var lenObj = GetMemberValue(arrObj, "length", true);
                if (lenObj is IConvertible conv)
                    return conv.ToInt32(null);
            }
            catch { }
            return 0;
        }

        internal static int FindMenuIndexByLabel(object? arrObj, string label)
        {
            if (arrObj == null) return -1;
            try
            {
                var type = arrObj.GetType();
                var getDyn = type.GetMethod("getDyn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (getDyn == null) return -1;

                int len = GetArrayLength(arrObj);
                for (int i = 0; i < len; i++)
                {
                    var item = getDyn.Invoke(arrObj, new object[] { i });
                    var text = GetMenuLabel(item);
                    if (text.Equals(label, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }
            catch { }
            return -1;
        }

        internal static string GetMenuLabel(object? menuItem)
        {
            if (menuItem == null) return string.Empty;

            try
            {
                var t = GetMemberValue(menuItem, "t", true);
                if (t is dc.String ds)
                    return ds.ToString() ?? string.Empty;

                var textValue = GetMemberValue(t ?? menuItem, "text", true)
                             ?? GetMemberValue(t ?? menuItem, "str", true);
                if (textValue != null)
                    return textValue.ToString() ?? string.Empty;

                return t?.ToString() ?? menuItem.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        internal static void RemoveMenuItems(TitleScreen screen, params string[] labels)
        {
            if (labels.Length == 0) return;
            var arrObj = GetMemberValue(screen, "menuItems", true);
            if (arrObj == null) return;

            try
            {
                var type = arrObj.GetType();
                var getDyn = type.GetMethod("getDyn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var removeDyn = type.GetMethod("removeDyn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                              ?? type.GetMethod("remove", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (getDyn == null || removeDyn == null) return;

                var targets = new System.Collections.Generic.List<object>();
                int len = GetArrayLength(arrObj);
                for (int i = 0; i < len; i++)
                {
                    var item = getDyn.Invoke(arrObj, new object[] { i });
                    if (item == null)
                        continue;
                    var label = GetMenuLabel(item);
                    foreach (var l in labels)
                    {
                        if (label.Equals(l, StringComparison.OrdinalIgnoreCase))
                        {
                            targets.Add(item);
                            break;
                        }
                    }
                }

                foreach (var it in targets)
                {
                    removeDyn.Invoke(arrObj, new object[] { it });
                }
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to clean menu items: {Message}", ex.Message);
            }
        }

        internal static void RemoveDuplicatesKeepFirst(TitleScreen screen, params string[] labels)
        {
            if (labels.Length == 0) return;
            var arrObj = GetMemberValue(screen, "menuItems", true);
            if (arrObj == null) return;

            try
            {
                var type = arrObj.GetType();
                var getDyn = type.GetMethod("getDyn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var removeDyn = type.GetMethod("removeDyn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                              ?? type.GetMethod("remove", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (getDyn == null || removeDyn == null) return;

                var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var toRemove = new System.Collections.Generic.List<object>();

                int len = GetArrayLength(arrObj);
                for (int i = 0; i < len; i++)
                {
                    var item = getDyn.Invoke(arrObj, new object[] { i });
                    if (item == null)
                        continue;
                    var label = GetMenuLabel(item);
                    foreach (var l in labels)
                    {
                        if (label.Equals(l, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!seen.Add(label))
                                toRemove.Add(item);
                            break;
                        }
                    }
                }

                foreach (var it in toRemove)
                {
                    removeDyn.Invoke(arrObj, new object[] { it });
                }
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to clean duplicate menu items: {Message}", ex.Message);
            }
        }


        internal static void StoreTitleScreen(TitleScreen ts)
        {
            _titleScreenRef = new WeakReference<TitleScreen?>(ts);
        }

        internal static TitleScreen? GetTitleScreen()
        {
            if (_titleScreenRef != null && _titleScreenRef.TryGetTarget(out var ts))
                return ts;
            return null;
        }
    }
}
