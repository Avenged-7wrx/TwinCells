using Steamworks;
using DeadCellsMultiplayerMod.Tools;
using System.Threading;


namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        private static readonly object s_steamCallbackPumpLock = new();
        private static int s_steamCallbackShutdown;
        private static bool s_steamProcessExitHookInstalled;
        private static bool s_steamMainThreadPumpLogged;

        private static void TryParseConnectLobbyFromCommandLine()
        {
            var args = Environment.GetCommandLineArgs();
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "+connect_lobby", StringComparison.OrdinalIgnoreCase) &&
                    ulong.TryParse(args[i + 1], out var lobbyId) && lobbyId > 0)
                {
                    Instance?.Logger.Information("[NetMod][Steam] Launch parameter +connect_lobby detected lobbyId={LobbyId}", lobbyId);
                    MainThreadPump.EnqueueMainThreadCoalesced("steam:overlay-join", () => LobbySession.HandleSteamOverlayJoinRequest(lobbyId));
                    return;
                }
            }
        }

        private static void TryDeferredSteamOverlayCallbackRegistration()
        {
            if (!s_steamOverlayCallbackPending || (s_steamOverlayJoinCallback != null && s_steamRichPresenceJoinCallback != null))
                return;
            if (s_steamOverlayCallbackRetryCount >= SteamOverlayCallbackMaxRetries)
            {
                s_steamOverlayCallbackPending = false;
                Instance?.Logger.Warning("[NetMod] Steam overlay join callback registration gave up after {Count} retries", SteamOverlayCallbackMaxRetries);
                MarkSteamUnavailable($"overlay callbacks never registered after {SteamOverlayCallbackMaxRetries} retries");
                return;
            }
            s_steamOverlayCallbackRetryCount++;
            var shouldLogFailure = s_steamOverlayCallbackRetryCount == 1 || s_steamOverlayCallbackRetryCount % 60 == 0;
            var initialized = TryEnsureSteamApiInitialized(
                $"callback registration attempt {s_steamOverlayCallbackRetryCount}",
                shouldLogFailure);

            if (!initialized && s_steamUnavailable)
            {
                // Positively known to be unusable — stop retrying. LAN/direct IP is unaffected.
                s_steamOverlayCallbackPending = false;
                return;
            }

            if (!initialized && shouldLogFailure)
            {
                Instance?.Logger.Debug(
                    "[NetMod] Steam overlay: SteamAPI.Init()=false (attempt {Attempt}). Trying callback without Init (game may have Steam).",
                    s_steamOverlayCallbackRetryCount);
            }

            lock (s_steamCallbackPumpLock)
            {
                if (Volatile.Read(ref s_steamCallbackShutdown) != 0) return;
                try
                {
                    s_steamOverlayJoinCallback = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);
                    s_steamRichPresenceJoinCallback = Callback<GameRichPresenceJoinRequested_t>.Create(OnGameRichPresenceJoinRequested);
                }
                catch (Exception ex)
                {
                    try { ReleaseSteamOverlayCallbacks(); }
                    catch (Exception cleanup) { Instance?.Logger.Warning(cleanup, "[NetMod][Steam] Callback release failed"); }
                    s_steamOverlayCallbackPending = false;
                    MarkSteamUnavailable($"overlay callback registration threw: {ex.GetType().Name}");
                    return;
                }
            }

            s_steamOverlayCallbackPending = false;
            StartSteamCallbackPumpTimer();
            Instance?.Logger.Information(
                "[NetMod] Steam overlay join callbacks registered (attempt {Attempt}, steamInitialized={Initialized})",
                s_steamOverlayCallbackRetryCount,
                initialized);
        }

        private static void WriteOverlayJoinDiagnostic(string callbackType, string data)
        {
            try
            {
                var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dccm_overlay_join_fired.txt");
                System.IO.File.WriteAllText(path, $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z | {callbackType} | {data}");
            }
            catch
            {
                // Diagnostics must never abort a Steam callback or join request.
            }
        }

        private static void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t data)
        {
            WriteOverlayJoinDiagnostic("GameLobbyJoinRequested_t", data.m_steamIDLobby.m_SteamID.ToString());
            Instance?.Logger.Information("[NetMod][Steam] GameLobbyJoinRequested_t callback fired");
            var lobbyId = data.m_steamIDLobby.m_SteamID;
            if (lobbyId == 0UL)
                return;
            Instance?.Logger.Information("[NetMod][Steam] Overlay lobby join requested lobbyId={LobbyId}", lobbyId);
            EnqueueAndProcessOverlayJoin(lobbyId, "GameLobbyJoinRequested_t");
        }

        private static void OnGameRichPresenceJoinRequested(GameRichPresenceJoinRequested_t data)
        {
            var connect = data.m_rgchConnect ?? string.Empty;
            WriteOverlayJoinDiagnostic("GameRichPresenceJoinRequested_t", connect);
            Instance?.Logger.Information("[NetMod][Steam] GameRichPresenceJoinRequested_t callback fired");
            if (string.IsNullOrWhiteSpace(connect))
            {
                Instance?.Logger.Information("[NetMod][Steam] Rich Presence join requested but connect string is empty (host may not have set Rich Presence)");
                return;
            }
            Instance?.Logger.Information("[NetMod][Steam] Overlay Rich Presence join requested connect={Connect}", connect);
            var lobbyId = TryParseLobbyIdFromConnectString(connect);
            if (lobbyId == 0UL)
            {
                Instance?.Logger.Warning("[NetMod][Steam] Could not parse lobby ID from connect string: {Connect}", connect);
                return;
            }
            EnqueueAndProcessOverlayJoin(lobbyId, "GameRichPresenceJoinRequested_t");
        }

        private static void EnqueueAndProcessOverlayJoin(ulong lobbyId, string source)
        {
            var nowTicks = Environment.TickCount64;
            if (lobbyId == s_lastOverlayJoinLobbyId &&
                nowTicks - s_lastOverlayJoinTicks < SteamOverlayJoinDedupMs)
            {
                Instance?.Logger.Debug("[NetMod][Steam] Ignoring duplicate overlay join request lobbyId={LobbyId} source={Source}", lobbyId, source);
                return;
            }

            s_lastOverlayJoinLobbyId = lobbyId;
            s_lastOverlayJoinTicks = nowTicks;
            Instance?.Logger.Information("[NetMod][Steam] Queueing overlay join request lobbyId={LobbyId} source={Source}", lobbyId, source);
            MainThreadPump.EnqueueMainThreadCoalesced("steam:overlay-join", () => LobbySession.HandleSteamOverlayJoinRequest(lobbyId));
        }

        private static ulong TryParseLobbyIdFromConnectString(string connect)
        {
            if (string.IsNullOrWhiteSpace(connect))
                return 0UL;
            var parts = connect.Split((char[]?)[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (string.Equals(parts[i], "+connect_lobby", StringComparison.OrdinalIgnoreCase) &&
                    ulong.TryParse(parts[i + 1], out var lobbyId) && lobbyId > 0)
                    return lobbyId;
            }
            if (ulong.TryParse(connect.Trim(), out var direct) && direct > 0)
                return direct;
            return 0UL;
        }

        internal static bool TryRunSteamCallbacksSerialized()
        {
            if (s_steamUnavailable || Volatile.Read(ref s_steamCallbackShutdown) != 0 ||
                Environment.HasShutdownStarted ||
                AppDomain.CurrentDomain.IsFinalizingForUnload())
            {
                return false;
            }
            if (!Monitor.TryEnter(s_steamCallbackPumpLock))
                return false;

            try
            {
                if (s_steamUnavailable || Volatile.Read(ref s_steamCallbackShutdown) != 0) return false;
                SteamAPI.RunCallbacks();
                return true;
            }
            catch (Exception ex)
            {
                Instance?.Logger.Debug("[NetMod][Steam] Steam callback pump skipped after error: {Message}", ex.Message);
                return false;
            }
            finally
            {
                Monitor.Exit(s_steamCallbackPumpLock);
            }
        }

        /// <summary>
        /// Call from LobbySession when at main menu so Steam overlay join callbacks are pumped even if frame update is throttled.
        /// </summary>
        internal static void PumpSteamCallbacksForOverlay()
        {
            var callbacksStart = RuntimeHitchWatch.Start();
            TryRunSteamCallbacksSerialized();
            var callbacksMs = RuntimeHitchWatch.GetElapsedMilliseconds(callbacksStart);
            if (callbacksMs >= RuntimeHitchWatch.InteractionSlowThresholdMs)
            {
                RuntimeHitchWatch.LogSlow(
                    Instance?.Logger,
                    "ModEntry.TryRunSteamCallbacks",
                    callbacksMs,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"steamReady={(s_steamApiReady ? 1 : 0)} pendingOverlay={(s_steamOverlayCallbackPending ? 1 : 0)}"));
            }

            var auxStart = RuntimeHitchWatch.Start();
            TryDeferredSteamOverlayCallbackRegistration();
            TryPollSteamOverlayJoinFromLaunchData();
            var auxMs = RuntimeHitchWatch.GetElapsedMilliseconds(auxStart);
            if (auxMs >= RuntimeHitchWatch.InteractionSlowThresholdMs)
            {
                RuntimeHitchWatch.LogSlow(
                    Instance?.Logger,
                    "ModEntry.PumpSteamCallbacksForOverlay",
                    auxMs,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"steamReady={(s_steamApiReady ? 1 : 0)} pendingOverlay={(s_steamOverlayCallbackPending ? 1 : 0)}"));
            }
        }

        internal static bool EnsureSteamApiForNetworking(string source)
        {
            return TryEnsureSteamApiInitialized(source, logFailure: true);
        }

        internal static T RunSteamNetworkingSerialized<T>(Func<T> action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));

            lock (s_steamCallbackPumpLock)
                return action();
        }

        internal static void RunSteamNetworkingSerialized(Action action)
        {
            if (action == null)
                return;

            lock (s_steamCallbackPumpLock)
                action();
        }

        private static bool TryEnsureSteamApiInitialized(string source, bool logFailure)
        {
            if (s_steamApiReady)
                return true;

            if (s_steamUnavailable)
                return false;

            try
            {
                SteamConnect.PrepareSteamNativePathForRuntime();
                lock (s_steamCallbackPumpLock)
                {
                    if (s_steamApiReady)
                        return true;
                    if (SteamAPI.Init())
                    {
                        s_steamApiReady = true;
                        Instance?.Logger.Information("[NetMod][Steam] SteamAPI.Init succeeded ({Source})", source);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                // No steam_api64.dll, no running Steam client, or a non-Steam install: Init can
                // THROW here rather than return false. That must never escape into the game loop.
                MarkSteamUnavailable($"SteamAPI.Init threw: {ex.GetType().Name}");
                return false;
            }

            if (logFailure)
                Instance?.Logger.Debug("[NetMod][Steam] SteamAPI.Init returned false ({Source})", source);

            return false;
        }

        private static void TryPollSteamOverlayJoinFromLaunchData()
        {
            if (s_steamUnavailable || !s_steamApiReady)
                return;

            var nowTicks = Environment.TickCount64;
            if (nowTicks < s_nextSteamLaunchPollTicks)
                return;

            s_nextSteamLaunchPollTicks = nowTicks + SteamOverlayLaunchPollIntervalMs;
            try { PollSteamLaunchData(); }
            catch (Exception ex)
            {
                s_nextSteamLaunchPollTicks = nowTicks + 5000;
                Instance?.Logger.Debug("[NetMod][Steam] Launch poll failed: {Error}", ex.GetType().Name);
            }
        }

        private static void PollSteamLaunchData()
        {
            string steamLaunchCommand = string.Empty;
            var launchCommandLength = SteamApps.GetLaunchCommandLine(out steamLaunchCommand, 2048);
            steamLaunchCommand = (steamLaunchCommand ?? string.Empty).Trim();
            if (launchCommandLength > 0 &&
                !string.IsNullOrWhiteSpace(steamLaunchCommand) &&
                !string.Equals(steamLaunchCommand, s_lastSteamLaunchCommand, StringComparison.Ordinal))
            {
                s_lastSteamLaunchCommand = steamLaunchCommand;
                var lobbyId = TryParseLobbyIdFromConnectString(steamLaunchCommand);
                if (lobbyId > 0UL)
                {
                    Instance?.Logger.Information("[NetMod][Steam] Detected overlay join from Steam launch command: {Command}", steamLaunchCommand);
                    EnqueueAndProcessOverlayJoin(lobbyId, "SteamApps.GetLaunchCommandLine");
                    return;
                }
            }

            var connectLobby = (SteamApps.GetLaunchQueryParam("connect_lobby") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(connectLobby) ||
                string.Equals(connectLobby, s_lastSteamLaunchConnectLobbyParam, StringComparison.Ordinal))
                return;

            s_lastSteamLaunchConnectLobbyParam = connectLobby;
            if (ulong.TryParse(connectLobby, out var lobbyId2) && lobbyId2 > 0UL)
            {
                Instance?.Logger.Information("[NetMod][Steam] Detected overlay join from Steam launch query param connect_lobby={LobbyId}", lobbyId2);
                EnqueueAndProcessOverlayJoin(lobbyId2, "SteamApps.GetLaunchQueryParam");
            }
        }

        /// <summary>
        /// Background timer pumps Steam callbacks so overlay Join works when game loop is paused (overlay open).
        /// Callbacks run on timer thread; we EnqueueMainThread for game ops.
        /// </summary>
        private static void StartSteamCallbackPumpTimer()
        {
            if (Volatile.Read(ref s_steamCallbackShutdown) != 0)
                return;

            // Never call SteamAPI.RunCallbacks from a ThreadPool timer. Dead Cells can invalidate its
            // Steam pipe during level/main-menu teardown while that timer is still alive; the native
            // ManualDispatch call then raises an uncatchable 0xC0000005. Boot/Hero/menu hooks already
            // pump callbacks every game frame on the main thread, which is both sufficient and safe.
            var staleTimer = Interlocked.Exchange(ref s_steamCallbackPumpTimer, null);
            try { staleTimer?.Dispose(); } catch { }

            if (!s_steamMainThreadPumpLogged)
            {
                s_steamMainThreadPumpLogged = true;
                Instance?.Logger.Information("[NetMod][Steam] Callback pump uses main-thread hooks only");
            }
        }

        private static void EnsureSteamProcessExitHook()
        {
            if (s_steamProcessExitHookInstalled)
                return;
            lock (s_steamCallbackPumpLock)
            {
                if (s_steamProcessExitHookInstalled)
                    return;
                AppDomain.CurrentDomain.ProcessExit += OnSteamProcessExit;
                s_steamProcessExitHookInstalled = true;
            }
        }

        /// <summary>
        /// Idempotent multiplayer teardown safe to call from a shutdown hook. It only touches
        /// managed network state - never Dead Cells objects - because by the time this runs the
        /// game's own objects may already be destroyed.
        /// </summary>
        internal static void ShutdownMultiplayerForProcessExit(string reason)
        {
            if (Interlocked.Exchange(ref s_multiplayerShutdownStarted, 1) != 0)
                return;

            try
            {
                Interlocked.Exchange(ref s_steamCallbackShutdown, 1);
                Interlocked.Exchange(ref s_steamCallbackPumpTimer, null)?.Dispose();
                LobbySession.EndNetworkSession(LobbySession.SessionExit.ProcessExit);
                // A disconnected in-run pair deliberately keeps its store while play continues.
                // The process has no next world. Drain its writer and release its file lease.
                var pairClosed = Task.Run(() => {
                    TwinCells.Pairs.PairMode.Leave();
                    return TwinCells.Pairs.PairMode.Retiring;
                });
                var transports = NetNode.RetiringTransports;
                var cleanup = Task.WhenAll(pairClosed, transports).ContinueWith(drained => {
                    // Finish using the Steam pipe before unregistering the overlays. A native
                    // call already in progress keeps its wrappers until its owner returns.
                    try { lock (s_steamCallbackPumpLock) ReleaseSteamOverlayCallbacks(); }
                    finally { drained.GetAwaiter().GetResult(); }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                if (!cleanup.Wait(TimeSpan.FromSeconds(2)))
                {
                    Instance?.Logger.Warning("[NetMod][Session] multiplayer shutdown timed out ({Reason}) transport={Transport} pair={Pair} callbacks={Callbacks}",
                        reason, transports.Status, pairClosed.Status, cleanup.Status);
                    return;
                }
                Instance?.Logger.Information("[NetMod][Session] multiplayer shutdown complete ({Reason})", reason);
            }
            catch (Exception ex)
            {
                Instance?.Logger.Warning(ex, "[NetMod][Session] multiplayer shutdown failed ({Reason})", reason);
            }
        }

        private static int s_multiplayerShutdownStarted;
        internal static bool ProcessExitStarted => Volatile.Read(ref s_multiplayerShutdownStarted) != 0;

        // The callback pump, registration and release share the same lock.
        private static void ReleaseSteamOverlayCallbacks()
        {
            try { Interlocked.Exchange(ref s_steamOverlayJoinCallback, null)?.Dispose(); }
            finally { Interlocked.Exchange(ref s_steamRichPresenceJoinCallback, null)?.Dispose(); }
        }

        private static void OnSteamProcessExit(object? sender, EventArgs e) =>
            ShutdownMultiplayerForProcessExit("process_exit");
    }
}
