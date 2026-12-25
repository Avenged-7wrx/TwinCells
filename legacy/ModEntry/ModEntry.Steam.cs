using Steamworks;
using DeadCellsMultiplayerMod.Tools;
using System.Diagnostics;
using System.Threading;
using TwinCells.Diagnostics;


namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        private static readonly object s_steamCallbackPumpLock = new();
        private static int s_steamCallbackShutdown;
        // Set under s_steamCallbackPumpLock right before the game unloads the Steam client. Every SDK call of the game
        // process holds that lock and looks here first: a call into the unloaded DLL is an uncatchable 0xC0000005.
        private static volatile bool s_steamGone;
        internal static bool SteamGone => s_steamGone;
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
            if (Environment.GetEnvironmentVariable(TwinCells.Platform.SwitchTable.ProbeName) != TwinCells.Platform.SwitchTable.On)
                return;
            MainThreadPump.EnqueueMainThread(() => SaveOverlayJoinDiagnostic(callbackType, data));
        }

        private static void SaveOverlayJoinDiagnostic(string callbackType, string data)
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
            // Steam also repeats an accepted invite in its launch data, any time later. That is no second accept.
            if (lobbyId == s_lastOverlayJoinLobbyId &&
                (nowTicks - s_lastOverlayJoinTicks < SteamOverlayJoinDedupMs || source.StartsWith("SteamApps.", StringComparison.Ordinal)))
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

        internal static bool TryRunSteamCallbacksSerialized(Action<long>? observe = null)
        {
            if (s_steamUnavailable || Volatile.Read(ref s_steamCallbackShutdown) != 0 ||
                Environment.HasShutdownStarted ||
                AppDomain.CurrentDomain.IsFinalizingForUnload())
            {
                return false;
            }
            if (!Monitor.TryEnter(s_steamCallbackPumpLock))
            {
                observe?.Invoke(-1);
                return false;
            }

            long start = Stopwatch.GetTimestamp();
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
                long elapsed = Stopwatch.GetTimestamp() - start;
                Monitor.Exit(s_steamCallbackPumpLock);
                observe?.Invoke(elapsed);
            }
        }

        /// <summary>
        /// Call from LobbySession when at main menu so Steam overlay join callbacks are pumped even if frame update is throttled.
        /// </summary>
        internal static void PumpSteamCallbacksForOverlay()
        {
            var callbacksStart = RuntimeHitchWatch.Start();
            TryRunSteamCallbacksSerialized(SteamP2PInProcessBridge.HasSdkOwner ? SteamTelemetry.ObserveCallbacks : null);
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

        // Polls and writes still wait on the same monitor. Only callbacks can skip a busy turn.
        internal readonly ref struct SteamIoLock
        {
            private readonly PerfCounters.Histogram _hold, _wait;
            private readonly long _start, _waitTicks;

            internal SteamIoLock(PerfCounters.Histogram hold, PerfCounters.Counter busy, PerfCounters.Histogram wait)
            {
                _hold = hold;
                _wait = wait;
                if (Monitor.TryEnter(s_steamCallbackPumpLock))
                {
                    _start = Stopwatch.GetTimestamp();
                    _waitTicks = 0;
                    return;
                }
                long before = Stopwatch.GetTimestamp();
                busy.Add();
                Monitor.Enter(s_steamCallbackPumpLock);
                _start = Stopwatch.GetTimestamp();
                _waitTicks = _start - before;
            }

            public void Dispose()
            {
                long end = Stopwatch.GetTimestamp();
                Monitor.Exit(s_steamCallbackPumpLock);
                _hold.Observe(Stopwatch.GetElapsedTime(_start, end).TotalMilliseconds);
                if (_waitTicks != 0) _wait.Observe(_waitTicks * 1000.0 / Stopwatch.Frequency);
            }
        }

        internal static T RunSteamNetworkingSerialized<T>(Func<T> action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));

            lock (s_steamCallbackPumpLock)
            {
                if (s_steamGone) throw new InvalidOperationException("Steam is already shut down");
                return action();
            }
        }

        // The callers without a result only clean up or tell friends something. Both end with the Steam client.
        internal static void RunSteamNetworkingSerialized(Action action)
        {
            if (action == null)
                return;

            lock (s_steamCallbackPumpLock)
                if (!s_steamGone) action();
        }

        private static bool TryEnsureSteamApiInitialized(string source, bool logFailure)
        {
            if (s_steamGone)
                return false;

            if (s_steamApiReady)
                return true;

            if (s_steamUnavailable)
                return false;

            try
            {
                SteamConnect.PrepareSteamNativePathForRuntime();
                lock (s_steamCallbackPumpLock)
                {
                    if (s_steamGone)
                        return false;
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
            string? connectParam;
            int launchCommandLength;
            // The game thread does not wait for the packet reader or a write. The next poll comes half a second later.
            if (!Monitor.TryEnter(s_steamCallbackPumpLock))
                return;
            try
            {
                if (s_steamGone)
                    return;
                launchCommandLength = SteamApps.GetLaunchCommandLine(out steamLaunchCommand, 2048);
                connectParam = SteamApps.GetLaunchQueryParam("connect_lobby");
            }
            finally { Monitor.Exit(s_steamCallbackPumpLock); }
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

            var connectLobby = (connectParam ?? string.Empty).Trim();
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
        /// <returns>Whether the session, the Steam bridge and the pair store were closed within <see cref="TeardownMs"/>.</returns>
        internal static bool ShutdownMultiplayerForProcessExit(string reason)
        {
            if (Interlocked.Exchange(ref s_multiplayerShutdownStarted, 1) != 0)
            {
                // The normal quit has done it in Hook__Api_shutdown. The second line shows that the exit came this far.
                if (s_multiplayerShutdownDone)
                    Instance?.Logger.Information("[NetMod][Session] multiplayer shutdown complete ({Reason})", reason);
                return s_multiplayerShutdownDone;
            }

            var clock = Stopwatch.StartNew();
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
                // The bridge closes its sessions and leaves the lobby after its node is done with it. A host start in the menu
                // can still own a bridge, or a lobby that nobody has taken. Leaving that one calls Steam at once, so it runs here too.
                var bridge = Task.Run(() => {
                    LobbySession.CancelSteamMenuStart();
                    return SteamP2PInProcessBridge.PendingRetirement;
                });
                var cleanup = Task.WhenAll(pairClosed, transports, bridge).ContinueWith(drained => {
                    // Finish using the Steam pipe before unregistering the overlays. A native
                    // call already in progress keeps its wrappers until its owner returns.
                    try { lock (s_steamCallbackPumpLock) ReleaseSteamOverlayCallbacks(); }
                    finally { drained.GetAwaiter().GetResult(); }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                if (!cleanup.Wait(TeardownMs))
                {
                    Instance?.Logger.Warning("[NetMod][Session] multiplayer shutdown timed out ({Reason}) transport={Transport} bridge={Bridge} pair={Pair} callbacks={Callbacks}",
                        reason, transports.Status, bridge.Status, pairClosed.Status, cleanup.Status);
                    return false;
                }
                s_multiplayerShutdownDone = true;
                Instance?.Logger.Information("[NetMod][Session] multiplayer shutdown complete ({Reason})", reason);
                return true;
            }
            catch (Exception ex)
            {
                Instance?.Logger.Warning(ex, "[NetMod][Session] multiplayer shutdown failed ({Reason})", reason);
                return false;
            }
            // The pool may not get another turn, so wait for a counter window that is still claimed. A log that hangs must not
            // hold the quit: the window gets what the teardown has left of its time, and is lost after that.
            finally { Task.Run(PerfCounters.Finish).Wait((int)Math.Max(0, TeardownMs - clock.ElapsedMilliseconds)); }
        }

        private static int s_multiplayerShutdownStarted;
        private static volatile bool s_multiplayerShutdownDone;
        internal static bool ProcessExitStarted => Volatile.Read(ref s_multiplayerShutdownStarted) != 0;

        // The callback pump, registration and release share the same lock.
        private static void ReleaseSteamOverlayCallbacks()
        {
            try { Interlocked.Exchange(ref s_steamOverlayJoinCallback, null)?.Dispose(); }
            finally { Interlocked.Exchange(ref s_steamRichPresenceJoinCallback, null)?.Dispose(); }
        }

        private static void OnSteamProcessExit(object? sender, EventArgs e) =>
            ShutdownMultiplayerForProcessExit("process_exit");

        private const int TeardownMs = 2000, SteamRetireMs = 500;

        // Boot.onExit runs this once the game has accepted the quit, and it unloads the Steam client. ProcessExit comes only
        // after that, so the session ends here: the packet reader stops, and the goodbye and the lobby still have Steam.
        // The game thread waits TeardownMs for the teardown and the last counters together, and SteamRetireMs for each of the
        // two SDK locks. It makes no Steam call of its own before that. Without a limit are only its few log lines and the
        // marker file of the save guard, so it depends on a disk that answers. So does the rest of the exit: the core mod
        // writes a log line on this thread as well, right before the process ends.
        private static void Hook__Api_shutdown(dc.steam.Hook__Api.orig_shutdown orig)
        {
            if (s_steamGone)
                return;
            bool retired = false;
            try { retired = ShutdownMultiplayerForProcessExit("steam_shutdown") && TryRetireSteam(); }
            catch (Exception ex) { Instance?.Logger.Warning(ex, "[NetMod][Steam] Steam shutdown hook failed"); }
            if (retired)
                orig();
            else // Something may still be inside the client. The process ends now, and Steam closes the connection with it.
                Instance?.Logger.Warning("[NetMod][Steam] Steam client left open for the process exit");
        }

        // False when a call still holds the SDK. Then nothing is marked, and the client has to stay loaded.
        private static bool TryRetireSteam()
        {
            if (!Monitor.TryEnter(s_steamCallbackPumpLock, SteamRetireMs))
                return false;
            try
            {
                // The pad worker has a lock of its own, so that a vibration never waits behind the packet reader.
                if (!TwinCells.Platform.DualSenseSdl.TryRetireSteam(SteamRetireMs))
                    return false;
                s_steamGone = true;
                return true;
            }
            finally { Monitor.Exit(s_steamCallbackPumpLock); }
        }
    }
}
