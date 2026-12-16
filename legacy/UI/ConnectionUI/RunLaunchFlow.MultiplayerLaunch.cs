using System;
using dc;
using dc.pr;
using dc.tool;
using dc.ui;
using TwinCells.Difficulty;

namespace DeadCellsMultiplayerMod
{
    internal static partial class LobbySession
    {
        internal static bool _launchHooksAttached;
        internal static bool _hasAuthoritativePendingNewGameLaunch;
        internal static bool _authoritativePendingNewGameCustom;
        internal static bool _authoritativePendingNewGameStreamEnabled;
        internal static string _cachedGeneratePayloadSignature = string.Empty;
        internal static string? _cachedGeneratePayloadJson;
        // Host Custom Mode rules live in save/customGameData_{slot}.json. The client must receive
        // that file before startNewGame(true); otherwise GameData.load/checkIntegrity null-derefs.
        internal static bool _remoteCustomGameDataReady;
        internal static string? _pendingRemoteCustomGameDataJson;

        internal static void InitializeMultiplayerLaunchHooks()
        {
            if (_launchHooksAttached)
                return;

            Hook_TitleScreen.startNewGame += Hook_TitleScreen_startNewGame;
            Hook_TitleScreen.close += OnClientTitleClose;
            Hook_Main.transition += OnClientLaunchTransition;
            Hook_TitleScreen.confirmNewGame += Hook_TitleScreen_confirmNewGame;
            _launchHooksAttached = true;
        }

        internal static void Hook_TitleScreen_startNewGame(Hook_TitleScreen.orig_startNewGame orig, TitleScreen self, bool custom)
        {
            var streamEnabled = TryGetStreamEnabled(self);
            NormalizePendingNewGameLaunch(ref custom, ref streamEnabled);
            if (!AllowHostTitleNewGame(self, custom, streamEnabled))
                return;
            RememberPendingLaunch(PendingLaunchAction.NewGame, custom, streamEnabled, sendToRemote: _role == NetRole.Host);
            // CustomGame.close() saves customGameData_{slot}.json immediately before this hook.
            // Push that authoritative file to the client before the RunLaunch barrier / native load.
            if (custom && _role == NetRole.Host)
                SendCustomGameDataToRemote();
            orig(self, custom);
        }

        internal static void Hook_TitleScreen_confirmNewGame(Hook_TitleScreen.orig_confirmNewGame orig, TitleScreen self, bool custom)
        {
            var streamEnabled = TryGetStreamEnabled(self);
            NormalizePendingNewGameLaunch(ref custom, ref streamEnabled);
            if (!AllowHostTitleNewGame(self, custom, streamEnabled))
                return;
            RememberPendingLaunch(PendingLaunchAction.NewGame, custom, streamEnabled, sendToRemote: _role == NetRole.Host);
            if (custom && _role == NetRole.Host)
                SendCustomGameDataToRemote();
            orig(self, custom);
        }

        private static bool AllowHostTitleNewGame(TitleScreen? screen, bool custom, bool streamEnabled)
        {
            if (NetRef is not { IsHost: true, IsAlive: true } ||
                PrepareHostDifficultyLaunch(PendingLaunchAction.NewGame, custom, streamEnabled))
                return true;
            if (screen != null)
                ShowHostStatusMenu(screen);
            return false;
        }

        internal static void RememberPendingLaunch(PendingLaunchAction action, bool custom, bool streamEnabled, bool sendToRemote, bool assignNewCoopWorld = true)
        {
            if (sendToRemote && (action != PendingLaunchAction.NewGame || assignNewCoopWorld))
                PrepareCoopIdentityForPendingLaunch(action);
            else if (sendToRemote)
                SendCoopStateToRemote();

            lock (Sync)
            {
                RunLaunchCoordinator.SetPendingLaunchIntent(action, custom, streamEnabled);
                if (action == PendingLaunchAction.NewGame && sendToRemote && !assignNewCoopWorld)
                    _pendingNewCoopWorldIdAssigned = false;
                InvalidateGeneratePayloadCacheLocked();
            }

            if (sendToRemote)
            {
                SendLaunchModeToRemote();
                SendCachedGeneratePayload();
            }
        }

        internal static void NormalizePendingNewGameLaunch(ref bool custom, ref bool streamEnabled)
        {
            lock (Sync)
            {
                if (_hasAuthoritativePendingNewGameLaunch)
                {
                    custom = _authoritativePendingNewGameCustom;
                    streamEnabled = _authoritativePendingNewGameStreamEnabled;
                }
            }
        }

        internal static void SetAuthoritativePendingNewGameLaunch(bool custom, bool streamEnabled)
        {
            lock (Sync)
            {
                _hasAuthoritativePendingNewGameLaunch = true;
                _authoritativePendingNewGameCustom = custom;
                _authoritativePendingNewGameStreamEnabled = streamEnabled;
            }
        }

        internal static void ClearAuthoritativePendingNewGameLaunch()
        {
            lock (Sync)
            {
                _hasAuthoritativePendingNewGameLaunch = false;
                _authoritativePendingNewGameCustom = false;
                _authoritativePendingNewGameStreamEnabled = false;
            }
        }

        internal static bool TryGetAuthoritativePendingNewGameLaunch(out bool custom, out bool streamEnabled)
        {
            lock (Sync)
            {
                if (_hasAuthoritativePendingNewGameLaunch)
                {
                    custom = _authoritativePendingNewGameCustom;
                    streamEnabled = _authoritativePendingNewGameStreamEnabled;
                    return true;
                }
            }

            custom = false;
            streamEnabled = false;
            return false;
        }

        internal static void InvalidateGeneratePayloadCacheLocked()
        {
            _cachedGeneratePayloadSignature = string.Empty;
            _cachedGeneratePayloadJson = null;
        }

        internal static bool TryGetStreamEnabled(TitleScreen? screen)
        {
            try
            {
                return screen != null && screen.isStreamEnable;
            }
            catch
            {
                return false;
            }
        }

        internal static string GetModeLabel(bool isCustom)
        {
            return isCustom ? "Custom Mode" : "Normal Mode";
        }

        internal static bool ResolveCurrentSaveIsCustom(TitleScreen? screen)
        {
            if (TwinCells.Pairs.PairMode.Enabled) return TwinCells.Pairs.PairMode.Bound?.IsCustom == true;
            try
            {
                var mainGameData = screen?.user?.mainGameData;
                if (mainGameData != null)
                    return mainGameData.isCustom;
            }
            catch
            {
            }

            lock (Sync)
            {
                return RunLaunchCoordinator.GetPendingLaunchIntent().Custom;
            }
        }

        internal static string GetContinueButtonLabel(TitleScreen? screen)
        {
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"Continue ({GetModeLabel(ResolveCurrentSaveIsCustom(screen))})");
        }

        internal static string GetStartNormalModeButtonLabel()
        {
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{GetModeLabel(isCustom: false)}");
        }

        internal static void ContinueHostRun(TitleScreen screen)
        {
            if (IsMultiplayerSaveMenuOpen)
                return;

            bool custom = ResolveCurrentSaveIsCustom(screen);
            bool streamEnabled = TryGetStreamEnabled(screen);
            if (!PrepareHostDifficultyLaunch(PendingLaunchAction.LoadSave, custom, streamEnabled))
                { AbortPairLaunch(); return; }
            if (!CanHostStartContinue(out var reason))
            {
                _log?.Warning("[NetMod] Continue Coop blocked on host: {Reason}", reason);
                AbortPairLaunch();
                return;
            }

            var head = TwinCells.Pairs.PairMode.Bound?.Store.Head?.Manifest;
            var saved = ResolveContinueDifficulty(head, reportFallback: true);
            if (!LobbySession.CanStartLootMode(saved.Mode))
                { AbortPairLaunch(); return; }
            if (NetRef is { IsHost: true } &&
                (saved.Level != DifficultySession.Options.ContinueLevel || saved.Mode != DifficultySession.Options.ContinueMode))
            {
                PublishLobbyDifficulty();
                RequestLobbyMenuRefresh();
                AbortPairLaunch();
                return;
            }
            StartHostServerOnly();
            TwinCells.Difficulty.CoopDifficultyHooks.BeginHostRun(NetRef, saved.Level, saved.Mode, "continue");
            ClearAuthoritativePendingNewGameLaunch();
            TrySendContinueLaunchPrerequisites(screen);
            RememberPendingLaunch(
                PendingLaunchAction.LoadSave,
                custom,
                streamEnabled,
                sendToRemote: true);
            if (NetRef is { IsHost: true } host)
                host.AwaitingContinuedWorld = true;
            TryLaunchContinue(screen);
        }

        internal static void CaptureContinuedWorld(NetNode net, dc.pr.Game game, string levelId)
        {
            if (!ReferenceEquals(net, NetRef)) return;
            if (RunLaunchCoordinator.GetPendingLaunchIntent().Action != PendingLaunchAction.LoadSave)
            {
                net.AwaitingContinuedWorld = false;
                return;
            }
            var data = game.data;
            if (data == null || string.IsNullOrWhiteSpace(levelId)) return;
            if (CommitHostContinuedRun(net, data.gameSeed, levelId, ReadBossCellsForLaunch(), ResolveSaveSlotNumber(null)))
                net.AwaitingContinuedWorld = false;
        }

        internal static void OpenHostCustomMode(TitleScreen screen)
        {
            if (IsMultiplayerSaveMenuOpen)
                return;

            bool streamEnabled = TryGetStreamEnabled(screen);
            if (!PrepareHostDifficultyLaunch(PendingLaunchAction.NewGame, custom: true, streamEnabled) || !AllPlayersReady())
                return;

            if (!EnsureCustomModeScreenUser(screen))
            {
                _log?.Warning("[NetMod] Failed to prepare custom mode user for selected multiplayer save slot");
                return;
            }

            SetAuthoritativePendingNewGameLaunch(
                custom: true,
                streamEnabled);
            RememberPendingLaunch(
                PendingLaunchAction.NewGame,
                custom: true,
                streamEnabled,
                sendToRemote: true,
                assignNewCoopWorld: false);

            try
            {
                // Vanilla CustomGame's "for mod" constructor path clears CustomGame.user and
                // exits through _Boot.exit() on close. The preset widgets then dereference
                // user.itemMeta, which crashes on default preset clicks. Use the normal
                // title-screen custom mode flow and keep multiplayer launch state in our
                // pending-launch hooks instead of opting into the native mod-only branch.
                screen.customModeMenu(isForMod: false);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to open custom mode menu: {Message}", ex.Message);
            }
        }

        internal static bool EnsureCustomModeScreenUser(TitleScreen? screen)
        {
            if (screen == null)
                return false;

            if (TwinCells.Pairs.PairMode.Enabled)
            {
                try
                {
                    var session = TwinCells.Pairs.PairMode.Current;
                    session.BeginProfilePreview();
                    try
                    {
                        screen.user = session.Revision == null ? new User() :
                            Save.Class.tryLoad.Invoke() ?? throw new InvalidDataException("Pair profile load failed");
                        return TryPrepareCustomModeUser(screen.user, out _);
                    }
                    finally { TwinCells.Pairs.PairNativeIO.EndProfilePreview(session); }
                }
                catch(Exception ex) { StorageFailure(ex,true); return false; }
            }

            if (TryPrepareCustomModeUser(screen.user, out var currentUser))
            {
                screen.user = currentUser;
                return true;
            }

            try
            {
                var loadedUser = Save.Class.tryLoad.Invoke();
                if (TryPrepareCustomModeUser(loadedUser, out var preparedLoadedUser))
                {
                    screen.user = preparedLoadedUser;
                    return true;
                }
            }
            catch (Exception ex)
            {
                _log?.Debug("[NetMod] Save.tryLoad() failed while opening custom mode: {Message}", ex.Message);
            }

            try
            {
                var freshUser = new User();
                if (TryPrepareCustomModeUser(freshUser, out var preparedFreshUser))
                {
                    screen.user = preparedFreshUser;
                    return true;
                }
            }
            catch (Exception ex)
            {
                _log?.Debug("[NetMod] Fresh User() failed while opening custom mode: {Message}", ex.Message);
            }

            return false;
        }

        /// <summary>
        /// Main.getGame(NewGame) loads User via Save.tryLoad independently of TitleScreen.user.
        /// Prepare the live User that User.newGame will use so CustomGameData.checkIntegrity
        /// does not null-deref itemMeta on the client.
        /// </summary>
        internal static bool PrepareUserForCustomModeLaunch(User? user)
        {
            return TryPrepareCustomModeUser(user, out _);
        }

        internal static bool TryPrepareCustomModeUser(User? candidate, out User preparedUser)
        {
            preparedUser = null!;
            if (candidate == null)
                return false;

            try
            {
                candidate.onReload();
            }
            catch
            {
            }

            try
            {
                var itemMeta = candidate.itemMeta ?? new ItemMetaManager(candidate);
                itemMeta._user = candidate;
                try
                {
                    itemMeta.onReload();
                }
                catch
                {
                }

                candidate.itemMeta = itemMeta;
            }
            catch
            {
            }

            try
            {
                var mainGameData = candidate.mainGameData;
                if (mainGameData != null && mainGameData.sUser == null)
                    mainGameData.sUser = candidate;
            }
            catch
            {
            }

            if (candidate.itemMeta == null)
                return false;

            preparedUser = candidate;
            return true;
        }

        internal static string GetCustomGameDataRelativePath(int? slot = null)
        {
            if (TwinCells.Pairs.PairMode.Enabled) return TwinCells.Pairs.PairMode.Current.Prefix + TwinCells.Pairs.PairStore.Custom;
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"customGameData_{ResolveSaveSlotNumber(slot)}.json");
        }

        internal static bool TryReadLocalCustomGameDataJson(out string json)
        {
            json = string.Empty;
            try
            {
                var relativePath = GetCustomGameDataRelativePath();
                if (!dc.tool.File.Class.exists.Invoke(MakeHLString(relativePath)))
                {
                    _log?.Warning(
                        "[NetMod] Host customGameData file missing at {Path}",
                        GetAbsoluteSavePath(relativePath));
                    return false;
                }

                var bytes = dc.tool.File.Class.getBytes.Invoke(MakeHLString(relativePath));
                var text = bytes?.toString()?.ToString();
                if (string.IsNullOrWhiteSpace(text))
                {
                    _log?.Warning("[NetMod] Host customGameData file is empty: {Path}", relativePath);
                    return false;
                }

                json = text;
                return true;
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to read host customGameData: {Message}", ex.Message);
                return false;
            }
        }

        internal static bool TryWriteLocalCustomGameDataJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return false;

            try
            {
                var relativePath = GetCustomGameDataRelativePath();
                if (TwinCells.Pairs.PairMode.Enabled)
                {
                    TwinCells.Pairs.PairMode.Current.SetRules(System.Text.Encoding.UTF8.GetBytes(json));
                    return true;
                }
                var absolutePath = GetAbsoluteSavePath(relativePath);
                var directory = System.IO.Path.GetDirectoryName(absolutePath);
                if (!string.IsNullOrWhiteSpace(directory))
                    System.IO.Directory.CreateDirectory(directory);

                // Prefer the game File API so PATH / relative resolution matches CustomGameData.load.
                var hlBytes = dc.haxe.io.Bytes.Class.ofString.Invoke(MakeHLString(json), null);
                dc.tool.File.Class.saveBytes.Invoke(MakeHLString(relativePath), hlBytes);
                _log?.Information(
                    "[NetMod] Wrote host customGameData ({Length} chars) to {Path}",
                    json.Length,
                    relativePath);
                return true;
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to write customGameData via File API: {Message}", ex.Message);
                if (TwinCells.Pairs.PairMode.Enabled) return false;
            }

            try
            {
                var absolutePath = GetAbsoluteSavePath(GetCustomGameDataRelativePath());
                var directory = System.IO.Path.GetDirectoryName(absolutePath);
                if (!string.IsNullOrWhiteSpace(directory))
                    System.IO.Directory.CreateDirectory(directory);
                System.IO.File.WriteAllText(absolutePath, json);
                _log?.Information(
                    "[NetMod] Wrote host customGameData ({Length} chars) via absolute path",
                    json.Length);
                return true;
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to write customGameData: {Message}", ex.Message);
                return false;
            }
        }

        internal static void SendCustomGameDataToRemote()
        {
            var net = NetRef;
            if (net == null || !net.IsAlive || !net.IsHost)
                return;

            if (!TryReadLocalCustomGameDataJson(out var json))
            {
                _log?.Warning("[NetMod] Skipping CGDATA send: local customGameData unavailable");
                return;
            }

            net.SendCustomGameData(json);
            lock (Sync)
            {
                // Host already has the file; mark ready so local state stays consistent.
                _remoteCustomGameDataReady = true;
                _pendingRemoteCustomGameDataJson = json;
            }
        }

        public static void ReceiveCustomGameData(string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
            {
                _log?.Warning("[NetMod] Ignoring empty CGDATA payload");
                return;
            }

            string json;
            try
            {
                // Wire format is base64 so indented customGameData JSON cannot split the line protocol.
                var raw = Convert.FromBase64String(payload.Trim());
                json = System.Text.Encoding.UTF8.GetString(raw);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to decode CGDATA payload: {Message}", ex.Message);
                return;
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                _log?.Warning("[NetMod] Decoded CGDATA payload was empty");
                return;
            }

            lock (Sync)
            {
                _pendingRemoteCustomGameDataJson = json;
            }

            // Disk write must happen on the game thread-safe path before auto-start consumes it.
            MainThreadPump.EnqueueClientApplication(
                NetRef, "game:apply-custom-game-data",
                () =>
                {
                    string? pending;
                    lock (Sync)
                        pending = _pendingRemoteCustomGameDataJson;

                    if (string.IsNullOrWhiteSpace(pending))
                        return;

                    if (!TryWriteLocalCustomGameDataJson(pending))
                    {
                        _log?.Warning("[NetMod] Client failed to materialize host customGameData");
                        return;
                    }

                    lock (Sync)
                    {
                        _remoteCustomGameDataReady = true;
                        SignalClientLaunchProgressLocked();
                    }

                    _log?.Information("[NetMod] Client applied host customGameData ({Length} chars)", pending.Length);
                });
        }

        internal static void ClearRemoteCustomGameDataState()
        {
            lock (Sync)
            {
                _remoteCustomGameDataReady = false;
                _pendingRemoteCustomGameDataJson = null;
            }
        }

        internal static void StartHostRunNormalMode(TitleScreen screen)
        {
            if (IsMultiplayerSaveMenuOpen)
                return;

            bool streamEnabled = TryGetStreamEnabled(screen);
            if (!PrepareHostDifficultyLaunch(PendingLaunchAction.NewGame, custom: false, streamEnabled) || !AllPlayersReady())
                { AbortPairLaunch(); return; }

            StartHostServerOnly();
            SetAuthoritativePendingNewGameLaunch(
                custom: false,
                streamEnabled);
            RememberPendingLaunch(
                PendingLaunchAction.NewGame,
                custom: false,
                streamEnabled,
                sendToRemote: true);
            TryLaunchNewGame(screen, custom: false, streamEnabled);
        }

        internal static void TryLaunchContinue(TitleScreen? screen)
        {
            if (!TwinCells.Pairs.PairMode.Enabled && !TwinCells.Story.ManualStoryRuntime.CanContinue()) return;
            if (!TryBeginContinueLaunch())
                return;
            if (NetRef is { IsHost: false } && RunLaunchCoordinator.GetCurrentRemoteDescriptor() is { } descriptor)
                RunLaunchCoordinator.MarkLocalLoading(descriptor.Sequence, "client_load_save");

            try
            {
                ModEntry.Instance?.PrepareForContinueLaunch();

                var main = dc.Main.Class.ME;
                if (main != null)
                {
                    if (NetRef is { IsHost: false, RestartPending: true }) return;
                    Mobs.MobsSynchronization.MobsSynchronization.BeforeClientShaderLaunch();
                    main.launchGame(new LaunchMode.LoadSave(), null, 0.8);
                    return;
                }
            }
            catch (Exception ex)
            {
                if (TwinCells.Pairs.PairMode.Enabled) StorageFailure(ex,true);
                _log?.Warning("[NetMod] Continue launch failed: {Message}", ex.Message);
                ClearContinueLaunchGuard();
            }

            if (TwinCells.Pairs.PairMode.Enabled) { AbortPairLaunch(); return; }
            try
            {
                if (NetRef is not { IsHost: false, RestartPending: true })
                    screen?.saveMenu();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Continue fallback failed: {Message}", ex.Message);
                ClearContinueLaunchGuard();
            }
        }

        internal static bool TryBeginContinueLaunch()
        {
            var now = DateTime.UtcNow;
            lock (Sync)
            {
                if (_continueLaunchInProgress &&
                    (now - _continueLaunchStartedAt).TotalMilliseconds < ContinueLaunchGuardMs)
                {
                    return false;
                }

                _continueLaunchInProgress = true;
                _continueLaunchStartedAt = now;
                return true;
            }
        }

        internal static void ClearContinueLaunchGuard()
        {
            lock (Sync)
            {
                _continueLaunchInProgress = false;
                _continueLaunchStartedAt = DateTime.MinValue;
            }
        }

        internal static void TrySendContinueLaunchPrerequisites(TitleScreen? screen)
        {
            var net = NetRef;
            if (net == null || !net.IsAlive || !net.IsHost)
                return;

            var user = TryResolveContinueUser(screen);
            if (user == null)
                return;

            GameDataSync.SendBossRune(user, net);
            GameDataSync.SendCurrentHeroCosmetics(user, net, force: true);
        }

        internal static User? TryResolveContinueUser(TitleScreen? screen)
        {
            try
            {
                if (screen?.user != null)
                    return screen.user;
            }
            catch
            {
            }

            try
            {
                if (dc.Main.Class.ME?.user != null)
                    return dc.Main.Class.ME.user;
            }
            catch
            {
            }

            // Deliberately NOT falling back to Save.tryLoad() here. This resolver only feeds
            // boss-rune and cosmetics packets, but hxbit deserialization of an incompatible or
            // damaged save throws a HashlinkError that the C# catch below cannot actually contain:
            // the Haxe VM is left poisoned and the next mainLoop tick fatals with an unrelated
            // cast ("Can't cast level.SpotFlags to tool._Cooldown.CdInst"). A missing cosmetic
            // packet is a cosmetic problem; a poisoned VM takes down the host and force-drops the
            // client. If neither live user reference exists, do nothing.
            return null;
        }

        internal static void TryLaunchNewGame(TitleScreen? screen, bool custom, bool streamEnabled)
        {
            SetAuthoritativePendingNewGameLaunch(custom, streamEnabled);

            if (custom && screen != null)
            {
                // Best-effort TitleScreen prep. Main.getGame reloads User via Save.tryLoad;
                // GameDataSync.user_hook_new_game prepares that live instance before GameData ctor.
                if (!EnsureCustomModeScreenUser(screen) && (_role == NetRole.Host || TwinCells.Pairs.PairMode.Enabled))
                {
                    _log?.Warning(
                        "[NetMod] Custom Mode launch aborted: TitleScreen user/itemMeta is not ready on host");
                    AbortPairLaunch();
                    return;
                }
            }

            // Client Custom Mode: go straight to Main.launchGame. TitleScreen.startNewGame can
            // divert into the mods options UI when showModsUI is enabled, which never starts a run.
            if (custom && _role == NetRole.Client)
            {
                var main = dc.Main.Class.ME;
                if (main == null)
                {
                    _log?.Warning("[NetMod] Custom Mode client launch aborted: Main is unavailable");
                    AbortPairLaunch();
                    return;
                }

                try
                {
                    if (_structuredLaunchExecuteSequence > 0)
                        NotifyClientLaunchQueued(_structuredLaunchExecuteSequence);

                    _log?.Information(
                        "[NetMod] Launching NewGame custom={Custom} stream={Stream} role={Role}",
                        custom,
                        streamEnabled,
                        _role);
                    if (IsRestartInFlight(NetRef)) return;
                    main.launchGame(new LaunchMode.NewGame(custom, streamEnabled), null, 0.8);
                }
                catch (Exception ex)
                {
                    if (TwinCells.Pairs.PairMode.Enabled) StorageFailure(ex,true);
                    _log?.Warning("[NetMod] Direct custom-mode client launch failed: {Message}", ex.Message);
                    AbortPairLaunch();
                }

                return;
            }

            if (screen != null)
            {
                try
                {
                    // Structured RunLaunch barrier: tell the host we are invoking the native loader now.
                    if (_role == NetRole.Client && _structuredLaunchExecuteSequence > 0)
                        NotifyClientLaunchQueued(_structuredLaunchExecuteSequence);

                    _log?.Information(
                        "[NetMod] Launching NewGame custom={Custom} stream={Stream} role={Role}",
                        custom,
                        streamEnabled,
                        _role);
                    if (NetRef is { IsHost: false, RestartPending: true }) return;
                    screen.startNewGame(custom);
                    return;
                }
                catch (Exception ex)
                {
                    if (TwinCells.Pairs.PairMode.Enabled) { StorageFailure(ex,true); return; }
                    _log?.Warning("[NetMod] startNewGame failed, falling back to direct launch: {Message}", ex.Message);
                }
            }

            var fallbackMain = dc.Main.Class.ME;
            if (fallbackMain == null) { AbortPairLaunch(); return; }

            try
            {
                if (_role == NetRole.Client && _structuredLaunchExecuteSequence > 0)
                    NotifyClientLaunchQueued(_structuredLaunchExecuteSequence);

                if (NetRef is { IsHost: false, RestartPending: true }) return;
                fallbackMain.launchGame(new LaunchMode.NewGame(custom, streamEnabled), null, 0.8);
            }
            catch (Exception ex)
            {
                if (TwinCells.Pairs.PairMode.Enabled) StorageFailure(ex,true);
                _log?.Warning("[NetMod] Direct new-game launch failed: {Message}", ex.Message);
                AbortPairLaunch();
            }
        }

        internal static string BuildGeneratePayloadJson(LevelDescSync? levelDesc) =>
            BuildGeneratePayloadJson(levelDesc, MUser.GetCurrentCoopId() ?? string.Empty, HasLocalContinueSaveState(out _));

        internal static string BuildGeneratePayloadJson(LevelDescSync? levelDesc, string coopId, bool hostHasContinueSave)
        {
            PendingLaunchAction action;
            bool custom;
            bool streamEnabled;
            bool newCoopWorldPrepared;
            lock (Sync)
            {
                var intent = RunLaunchCoordinator.GetPendingLaunchIntent();
                action = intent.Action;
                custom = intent.Custom;
                streamEnabled = intent.StreamEnabled;
                newCoopWorldPrepared = _pendingNewCoopWorldIdAssigned;
            }

            var signature = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{levelDesc?.LevelId}|{levelDesc?.MapDepth}|{levelDesc?.Group}|{(int)action}|{(custom ? 1 : 0)}|{(streamEnabled ? 1 : 0)}|{(newCoopWorldPrepared ? 1 : 0)}|{coopId}|{(hostHasContinueSave ? 1 : 0)}");

            lock (Sync)
            {
                if (string.Equals(_cachedGeneratePayloadSignature, signature, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(_cachedGeneratePayloadJson))
                {
                    return _cachedGeneratePayloadJson!;
                }
            }

            var payload = new
            {
                levelDesc = levelDesc ?? new LevelDescSync(),
                rawDesc = string.Empty,
                launchAction = action.ToString(),
                launchCustom = custom,
                launchStreamEnabled = streamEnabled,
                newCoopWorldPrepared,
                coopId,
                hostHasContinueSave
            };
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(payload);

            lock (Sync)
            {
                _cachedGeneratePayloadSignature = signature;
                _cachedGeneratePayloadJson = json;
            }

            return json;
        }

        internal static void ApplyReceivedPendingLaunch(string? actionText, bool launchCustom, bool launchStreamEnabled)
        {
            PendingLaunchAction action;
            if (!Enum.TryParse(actionText, ignoreCase: true, out action))
                action = PendingLaunchAction.NewGame;

            lock (Sync)
            {
                _hasAuthoritativePendingNewGameLaunch = action == PendingLaunchAction.NewGame;
                _authoritativePendingNewGameCustom = action == PendingLaunchAction.NewGame && launchCustom;
                _authoritativePendingNewGameStreamEnabled = action == PendingLaunchAction.NewGame && launchStreamEnabled;
                RunLaunchCoordinator.SetPendingLaunchIntent(action, launchCustom, launchStreamEnabled);
                // Opening Custom Mode announces custom=true before CGDATA exists. Clear readiness
                // until the host's saved customGameData file arrives — but only if we have not
                // already received that file. This announcement is re-published by the host launch
                // beacon, and unconditionally clearing readiness there would revoke a prerequisite
                // the client had already satisfied, on every beat, forever.
                if (action == PendingLaunchAction.NewGame && launchCustom)
                {
                    if (string.IsNullOrWhiteSpace(_pendingRemoteCustomGameDataJson))
                        _remoteCustomGameDataReady = false;
                }
                else
                {
                    _remoteCustomGameDataReady = true;
                    _pendingRemoteCustomGameDataJson = null;
                }
            }
        }

        public static void ReceiveLaunchMode(
            int actionValue,
            bool launchCustom,
            bool launchStreamEnabled,
            bool newCoopWorldPrepared,
            string? coopId,
            bool hostHasContinueSave)
        {
            var action = Enum.IsDefined(typeof(PendingLaunchAction), actionValue)
                ? (PendingLaunchAction)actionValue
                : PendingLaunchAction.NewGame;

            ApplyReceivedPendingLaunch(action.ToString(), launchCustom, launchStreamEnabled);

            if (!string.IsNullOrWhiteSpace(coopId))
                ReceiveRemoteCoopState(1, coopId, hostHasContinueSave);

            lock (Sync)
            {
                _receivedLaunchPayload = true;
                _receivedNewCoopWorldPrepared = newCoopWorldPrepared;
            }

            TryStoreRemoteCoopIdForPendingNewGame();
            RequestLobbyMenuRefresh();
        }

        internal static void SendLaunchModeToRemote(DifficultyOptions? options = null)
        {
            var net = NetRef;
            if (net == null || !net.IsAlive || !net.IsHost)
                return;

            PendingLaunchAction action;
            bool custom;
            bool streamEnabled;
            bool newCoopWorldPrepared;
            lock (Sync)
            {
                var intent = RunLaunchCoordinator.GetPendingLaunchIntent();
                action = intent.Action;
                custom = intent.Custom;
                streamEnabled = intent.StreamEnabled;
                newCoopWorldPrepared = _pendingNewCoopWorldIdAssigned;
            }

            var coopId = MUser.GetCurrentCoopId() ?? string.Empty;
            var hostHasContinueSave = HasLocalContinueSaveState(out _);
            int revision = TwinCells.Pairs.PairMode.Enabled ? 0 : options?.Revision ?? DifficultySession.Revision;
            net.SendLaunchMode((int)action, custom, streamEnabled, newCoopWorldPrepared, coopId, hostHasContinueSave, options, revision);
        }

        /// <summary>
        /// How long the client prefers to wait for the host's level graph before starting anyway.
        /// </summary>
        /// <remarks>
        /// Waiting for the graph in the LOBBY was a design inversion. The graph is consumed during
        /// the client's own LevelGen pass, which already blocks for it (see
        /// Hook_LevelGen_generateGraph), so gating the lobby on it only delayed the client's load
        /// without adding any guarantee — and turned "the graph for this exact level id never got
        /// cached" into "the client never leaves the main menu", with no error and no recovery.
        /// The gate is now a bounded preference: if the graph is already here we start immediately
        /// with everything in hand; if it is not, we still start and let the generation-time wait
        /// (which is where the data is actually needed) do its job.
        /// </remarks>
        internal const int ClientLevelGraphPreferenceGraceMs = 5000;
        internal static long _clientLevelGraphWaitStartedTicks;
        /// <summary>
        /// Sticky for the current launch once the grace window expires.
        /// </summary>
        /// <remarks>
        /// This predicate is evaluated at least twice per frame — once to arm
        /// (<see cref="ReevaluateClientLaunchArmLocked"/>) and once to claim
        /// (<see cref="TryClaimClientAutoStartLocked"/>) — so it MUST be idempotent. A
        /// non-sticky expiry would report "ready" to the arming call, restart its own timer, and
        /// then report "not ready" to the claim a microsecond later, arming and disarming forever
        /// on a 5s cycle without ever launching. Cleared with the rest of the launch state.
        /// </remarks>
        internal static bool _clientLevelGraphWaitExpired;
        internal static long _nextClientLaunchBlockLogTicks;
        internal const int ClientLaunchBlockLogIntervalMs = 5000;

        internal static bool IsPendingLaunchReadyForAutoStartLocked()
        {
            if (RunLaunchCoordinator.GetPendingLaunchIntent().Action == PendingLaunchAction.LoadSave)
            {
                if (!CanClientAcceptContinueLaunchLocked(out var reason))
                {
                    LogClientContinueBlockReasonLocked(reason);
                    return false;
                }

                if (_genArrived && GameDataSync.HasRemoteBossRune())
                    return true;

                LogClientLaunchBlockLocked(_genArrived ? "boss rune not received" : "generate payload not received");
                return false;
            }

            if (!_genArrived || !_seedArrived)
            {
                LogClientLaunchBlockLocked(_genArrived ? "run seed not received" : "generate payload not received");
                return false;
            }

            if (RunLaunchCoordinator.GetPendingLaunchIntent().Custom && !_remoteCustomGameDataReady)
            {
                LogClientLaunchBlockLocked("custom mode rules not received");
                return false;
            }

            return IsRemoteRunSyncReadyForLaunchLocked();
        }

        internal static bool IsRemoteRunSyncReadyForLaunchLocked()
        {
            if (!GameDataSync.HasRemoteBossRune())
            {
                LogClientLaunchBlockLocked("boss rune not received");
                return false;
            }

            var levelId = GetCachedLevelDescSync()?.LevelId;
            if (!string.IsNullOrWhiteSpace(levelId) && GameDataSync.HasPendingRemoteLevelGraph(levelId))
                return true;

            if (GameDataSync.HasPendingRemoteLevelGraph("PrisonStart"))
                return true;

            if (_clientLevelGraphWaitExpired)
                return true;

            var now = Environment.TickCount64;
            if (_clientLevelGraphWaitStartedTicks == 0)
            {
                _clientLevelGraphWaitStartedTicks = now;
                LogClientLaunchBlockLocked("waiting for the host level graph");
                return false;
            }

            var waited = now - _clientLevelGraphWaitStartedTicks;
            if (waited < ClientLevelGraphPreferenceGraceMs)
            {
                LogClientLaunchBlockLocked("waiting for the host level graph");
                return false;
            }

            _clientLevelGraphWaitExpired = true;
            _log?.Information(
                "[NetMod][RunLaunch] Starting without a pre-cached host level graph after {Ms}ms; " +
                "LevelGen will wait for the authoritative graph instead",
                waited);
            return true;
        }

        /// <summary>
        /// Rate-limited report of the single prerequisite currently blocking the client auto-start.
        /// Without this, "the client stayed in the lobby" produced no evidence at all.
        /// </summary>
        internal static void LogClientLaunchBlockLocked(string reason)
        {
            if (_role != NetRole.Client)
                return;

            var now = Environment.TickCount64;
            if (now < _nextClientLaunchBlockLogTicks)
                return;
            _nextClientLaunchBlockLogTicks = now + ClientLaunchBlockLogIntervalMs;

            _log?.Information(
                "[NetMod][RunLaunch] Client launch waiting: {Reason} " +
                "(phase={ClientPhase}/{PortablePhase} gen={Gen} seed={Seed} commit={Commit} exec={Exec} seedSeq={SeedSeq} bossRune={BossRune} custom={Custom})",
                reason,
                _clientLaunchPhase,
                RunLaunchCoordinator.MapClientLaunchPhaseToSessionPhase(_clientLaunchPhase),
                _genArrived,
                _seedArrived,
                _structuredLaunchCommitArrived,
                _structuredLaunchExecuteSequence,
                _remoteSeedSequence,
                GameDataSync.HasRemoteBossRune(),
                _remoteCustomGameDataReady);
        }

        /// <summary>
        /// <paramref name="screen"/> is optional: the title screen is only a convenience entry
        /// point. If the weak reference to it has been collected, the launch still has to happen —
        /// both branches below fall back to Main.launchGame — because the alternative is a client
        /// that holds a fully valid authoritative launch and never leaves the menu.
        /// </summary>
        internal static void TryAutoStartPendingLaunch(TitleScreen? screen)
        {
            // The profile also needs to precede a launch that wins the race with the main-thread inbox.
            if (RunLaunchCoordinator.GetCurrentRemoteDescriptor() is { } descriptor)
                TwinCells.Difficulty.CoopDifficultyHooks.BeginClientRun(NetRef, descriptor);
            PendingLaunchAction action;
            bool custom;
            bool streamEnabled;
            lock (Sync)
            {
                var intent = RunLaunchCoordinator.GetPendingLaunchIntent();
                action = intent.Action;
                custom = intent.Custom;
                streamEnabled = intent.StreamEnabled;
            }

            if (action == PendingLaunchAction.LoadSave)
            {
                TryLaunchContinue(screen);
                return;
            }

            TryLaunchNewGame(screen, custom, streamEnabled);
        }
    }
}
