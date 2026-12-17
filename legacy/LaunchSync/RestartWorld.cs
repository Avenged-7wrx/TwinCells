using System;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using TwinCells.Restart;

// Native-world state belongs to the node that opened the boundary. Its lifetime ends with that
// connection. The receive loop never dereferences the game wrapper.
public sealed partial class NetNode
{
    internal dc.pr.Game? RestartPreviousWorld;
    internal dc.pr.Game? LastLiveWorld;
    internal dc.pr.Game? ManualRestartDepartingWorld;
    internal long HostLoadingGeneration;
    internal int HostRestartRunSeed;
    internal long HostLaunchTime;
    internal bool HostDeathLaunchDue;
    internal bool AwaitingContinuedWorld;
    internal bool AwaitingReadyHero;
    internal string? HostRestartFailure;

    internal void PublishRestartJoinIntent()
    {
        var intent = RunLaunchCoordinator.GetPendingLaunchIntent();
        if (intent.Action != PendingLaunchAction.LoadSave) return;
        // A new peer must generate the committed PrisonStart. Loading its original save
        // would put it back in the biome that the host continued before this restart.
        RunLaunchCoordinator.SetPendingLaunchIntent(PendingLaunchAction.NewGame, intent.Custom, intent.StreamEnabled);
        string coopId;
        bool hasContinueSave;
        lock (_hostCacheSync)
        {
            coopId = _cachedHostCoopId ?? string.Empty;
            hasContinueSave = _cachedHostHasContinueSave;
        }
        var level = LobbySession.GetCachedLevelDescSync();
        if (level?.LevelId != RestartWire.Level)
            level = new LobbySession.LevelDescSync { LevelId = RestartWire.Level };
        SendGeneratePayload(LobbySession.BuildGeneratePayloadJson(level, coopId, hasContinueSave));
        if (intent.Custom) LobbySession.SendCustomGameDataToRemote();
    }
}

namespace DeadCellsMultiplayerMod
{
    internal static partial class LobbySession
    {
        internal static bool IsRestartInFlight(NetNode? net) => net?.RestartPending == true;

        private static long ClientGeneration(NetNode? node)
        {
            if (node == null) return 0;
            lock (node.RestartSync) return node.Restart.Generation;
        }

        private static bool CanReconcileClientLaunch(NetNode? node, long generation) =>
            node != null && ReferenceEquals(node, NetRef) && node.IsAlive &&
            !node.RestartPending && ClientGeneration(node) == generation;

        internal static bool QueueHostRestartFromDeath()
        {
            var net = NetRef;
            var game = ModEntry.Instance?.game;
            if (net == null || !net.IsHost || !net.IsAlive || game?.user == null) return false;
            if (net.RestartPending || net.ManualRestartDepartingWorld is not null) return true;
            var now = DateTime.UtcNow;
            if (now < _deathRestartCooldownUntil) return false;
            _deathRestartCooldownUntil = now.AddMilliseconds(DeathRestartCooldownMs);
            // Nobody can be at a door when everyone is down: restart the live run, not a Boss Rush seed.
            ReleaseHostDoorLaunch(AllDownRestartReason);
            // TickMenu owns native launch, outside the fake-death hook. No critical-queue capacity
            // is required to deliver the launch or to release the all-down latch.
            var descriptor = RunLaunchCoordinator.GetCurrentHostDescriptor();
            return descriptor != null && QueueHostRestart(net, descriptor.RunSeed);
        }

        internal static bool QueueHostRestart(NetNode net, int seed)
        {
            if (TwinCells.Pairs.PairMode.Enabled && net.PairPlaying)
            {
                BeforePairRestart(net, () => StartDeathRestart(net, seed));
                return true;
            }
            return StartDeathRestart(net, seed);
        }

        private static bool StartDeathRestart(NetNode net, int seed)
        {
            var game = ModEntry.Instance?.game;
            if (game?.user == null || !BeginHostWorld(net, seed, game)) return false;
            net.HostDeathLaunchDue = true;
            return true;
        }

        // DefaultPause marks itself destroyed, saves, then calls Main.launchGame from
        // its Yes callback. The transition disposes the old level before User.newGame.
        internal static void OnMainLaunchGame(dc.Hook_Main.orig_launchGame orig, dc.Main main,
            dc.LaunchMode mode, bool? fast, double? duration)
        {
            var net = NetRef;
            if (!TwinCells.Story.ManualStoryRuntime.Barrier())
            {
                FailClientAutoStart(net);
                // Credits and story exits end the run (User.endMainGame) and save before this
                // one-shot launch; nothing retries it. Leave that ended world for the title.
                // Daily, Training and Boss Rush games never set mainGame and leave the same way.
                if (main?.user is { mainGame: null } && dc.pr.Game.Class.ME != null)
                    MainThreadPump.EnqueueCriticalMainThreadCoalesced("story:ended-world", ForceExitToMainMenu);
                return;
            }
            if (net is { IsHost: true, IsAlive: true, RestartPending: false } && !IsInActualRun() &&
                mode is (dc.LaunchMode.NewGame or dc.LaunchMode.LoadSave) &&
                !CanLaunchHostDifficulty(net, mode is dc.LaunchMode.LoadSave ? PendingLaunchAction.LoadSave : PendingLaunchAction.NewGame))
            {
                if (net.AwaitingContinuedWorld)
                {
                    net.AwaitingContinuedWorld = false;
                    ClearContinueLaunchGuard();
                    TwinCells.Difficulty.CoopDifficultyHooks.EndRun("continue-consent");
                }
                if (TwinCells.Pairs.PairMode.Enabled) AbortPairLaunch();
                RequestLobbyMenuRefresh();
                return;
            }
            var world = net?.LastLiveWorld;
            // Only the host opens the restart boundary. Stop the confirmed menu action before
            // Main can dispose this world or User.newGame can claim a reserved Boss Rush door.
            if (net is { IsHost: false, IsAlive: true } && mode is dc.LaunchMode.NewGame &&
                fast is null && duration is null && world != null && IsInActualRun() && IsConfirmedPauseRestart())
            {
                var sequence = RunLaunchCoordinator.GetPlayingRunSequence();
                if (!net.RestartPending && sequence > 0)
                    net.RequestPauseRestart(sequence);
                return;
            }
            bool pauseRestart = mode is dc.LaunchMode.NewGame && fast is null && duration is null &&
                net is { IsHost: true, IsAlive: true, RestartPending: false, ManualRestartDepartingWorld: null } &&
                world is not null && IsInActualRun() && ModEntry.IsPreviousWorldLive(net) && IsConfirmedPauseRestart();
            // A confirmed Restart is never the door's Boss Rush launch: resume the run a door commit displaced.
            if (pauseRestart)
                ReleaseHostDoorLaunch(HostPauseRestartReason);
            bool prepare = pauseRestart && RunLaunchCoordinator.TryGetActiveRunSeedForNativeRestart(out _, out _) &&
                !HasPrecommittedHostBossRushLaunch();
            if (prepare && TwinCells.Pairs.PairMode.Enabled && net!.PairPlaying)
            {
                BeforePairRestart(net, () => LaunchAfterPairCheckpoint(orig, main, mode, fast, duration, net, world, true));
                return;
            }
            if (net is { IsHost: false })
            {
                _clientNativeLaunch = net;
                try { LaunchAfterPairCheckpoint(orig, main, mode, fast, duration, net, world, prepare); }
                finally { _clientNativeLaunch = null; }
            }
            else if (!ClosingClientWorld)
                LaunchAfterPairCheckpoint(orig, main, mode, fast, duration, net, world, prepare);
        }

        private static void LaunchAfterPairCheckpoint(dc.Hook_Main.orig_launchGame orig, dc.Main main, dc.LaunchMode mode,
            bool? fast, double? duration, NetNode? net, dc.pr.Game? world, bool prepare)
        {
            var pairLaunch = TwinCells.Pairs.PairMode.Enabled;
            var previousPair = _pairNativeLaunch;
            try
            {
                if (pairLaunch)
                {
                    var pair = TwinCells.Pairs.PairMode.Current;
                    if (pair.NativeLoadFailed) throw new InvalidDataException("Pair load was refused");
                    if (mode is dc.LaunchMode.LoadSave)
                    {
                        pair.BeginContinue();
                        if (main != null) TwinCells.Pairs.PairNativeIO.CheckContinue(main,pair);
                    }
                    else pair.BeginNewGame();
                    _pairNativeLaunch = pair;
                }
                if (prepare)
                {
                    net!.ManualRestartDepartingWorld = world;
                    PrepareCurrentWorldForRestartTransition(world!);
                }
                orig(main, mode, fast, duration);
            }
            catch (Exception ex)
            {
                if (prepare)
                {
                    if (net!.RestartPending) FailNativeRestart(net, "native-launch");
                    else net.ManualRestartDepartingWorld = null;
                }
                if (!pairLaunch) throw;
                TwinCells.Pairs.PairNativeIO.LoadFailed(ex);
                ClearContinueLaunchGuard();
                if (net != null) ReturnPairToLobby(net);
            }
            finally { _pairNativeLaunch=previousPair; }
        }

        private static bool IsConfirmedPauseRestart()
        {
            var menus = dc.ui.Process.Class.ALL;
            for (int i = 0; i < menus.length; i++)
                if (menus.getDyn(i) is dc.ui.Confirmation { from: dc.ui.pause.DefaultPause { destroyed: true } })
                    return true;
            return false;
        }

        internal static void RestartAtGuestRequest(NetNode net, long sequence)
        {
            if (!ReferenceEquals(net, NetRef) || !net.IsAlive || !net.IsHost || net.RestartPending ||
                net.ManualRestartDepartingWorld != null || !IsInActualRun() || !ModEntry.IsPreviousWorldLive(net) ||
                RunLaunchCoordinator.GetPlayingRunSequence() != sequence) return;
            ReleaseHostDoorLaunch(GuestPauseRestartReason);
            if (RunLaunchCoordinator.GetCurrentHostDescriptor() is { } live && live.Sequence == sequence)
                QueueHostRestart(net, live.RunSeed);
        }

        internal static bool BeginNativeHostRestart(NetNode net, int seed)
        {
            if (!BeginHostWorld(net, seed, net.ManualRestartDepartingWorld ?? net.LastLiveWorld)) return false;
            RestartLog.Launch(_log, net.HostLoadingGeneration, "host");
            return true;
        }

        private static bool BeginHostWorld(NetNode net, int seed, dc.pr.Game? game)
        {
            if (!ReferenceEquals(net, NetRef) || !net.IsHost || !net.IsAlive) return false;
            if (net.RestartPending)
            {
                FailNativeRestart(net, "overlapping-native-launch");
                return false;
            }
            var generation = net.BeginHostRestart(seed);
            if (generation == 0) return false;
            net.HostLoadingGeneration = generation;
            net.HostRestartRunSeed = seed;
            net.HostLaunchTime = Environment.TickCount64;
            net.RestartPreviousWorld = game;
            GameDataSync.ResetGeneratedLevelSyncForRestart();
            return true;
        }

        internal static void RejectNativeClientRestart(NetNode net)
        {
            long generation;
            lock (net.RestartSync)
            {
                if (!ReferenceEquals(NetRef, net) || net.RestartPending) return;
                generation = net.Restart.Generation;
            }
            RestartLog.Reject(_log, generation, "unclaimed-native-launch");
            QueueOrdinaryWorldExit(net, generation, "unclaimed-native-launch");
        }

        internal static void FailNativeRestart(NetNode net, string reason)
        {
            lock (net.RestartSync)
            {
                if (net.IsHost) net.HostRestartFailure ??= reason;
                else net.Restart.Fail(net.Restart.Generation, reason);
            }
        }

        private static void AdvanceRestart(NetNode net)
        {
            if (!ReferenceEquals(net, NetRef)) return;
            if (net.IsHost)
            {
                if (net.HostLoadingGeneration == 0) return;
                if (Environment.TickCount64 - net.HostLaunchTime >= RestartMachine<GameDataSync.LevelGraphSync>.ClaimToLiveMs)
                    FailNativeRestart(net, "live-timeout");
                string? failure;
                lock (net.RestartSync) failure = net.HostRestartFailure;
                if (failure != null)
                {
                    ExitRestart(net, net.HostLoadingGeneration, "loading", failure);
                    return;
                }
                if (net.HostDeathLaunchDue)
                {
                    net.HostDeathLaunchDue = false;
                    try
                    {
                        var game = net.RestartPreviousWorld;
                        if (game?.user == null) throw new InvalidOperationException("missing restart world");
                        ModEntry.ResetDownedPlayersForRestart();
                        GameDataSync.SendBossRune(game.user, net);
                        GameDataSync.BeginSameRunRestart(net.HostRestartRunSeed);
                        var mode = GameDataSync.BuildSameRunRestartLaunchMode();
                        RestartLog.Launch(_log, net.HostLoadingGeneration, "host");
                        RestartCurrentWorldWithLoading(game, mode);
                    }
                    catch (Exception)
                    {
                        FailNativeRestart(net, "native-launch");
                    }
                }
                else
                    MarkInRun();
                return;
            }

            var restart = net.Restart;
            var now = Environment.TickCount64;
            var gameToRestart = ModEntry.Instance?.game;
            bool requestSeed, requestGraph, launch, loading;
            int runSeed;
            long generation;
            string? failureCode;
            RestartPhase failedPhase;
            lock (net.RestartSync)
            {
                restart.DueRequests(now, out requestSeed, out requestGraph);
                launch = restart.Phase == RestartPhase.Collecting &&
                    GameDataSync.TryClaimRestart(net, now, gameToRestart?.user != null && net.IsAlive);
                generation = restart.Generation;
                runSeed = restart.RunSeed;
                if (launch)
                {
                    net.RestartPreviousWorld = gameToRestart;
                    RestartLog.Claim(_log, generation, restart.SeedSequence, restart.GraphSequence);
                    launch = restart.StartLoading(generation, Environment.TickCount64);
                }
                loading = restart.Phase == RestartPhase.Loading;
                failedPhase = restart.FailedPhase;
                failureCode = restart.Phase == RestartPhase.Failed ? restart.Failure : null;
            }
            if (failureCode != null)
            {
                ExitRestart(net, generation, failedPhase.ToString().ToLowerInvariant(), failureCode);
                return;
            }
            if (requestSeed || requestGraph) net.RequestRestartParts(generation, requestSeed, requestGraph);
            if (!launch)
            {
                if (loading)
                    MarkInRun();
                return;
            }
            try
            {
                if (!ReferenceEquals(NetRef, net) || !net.IsAlive) return;
                lock (net.RestartSync)
                    if (restart.Generation != generation || restart.Phase != RestartPhase.Loading) return;
                lock (Sync)
                {
                    _remoteSeed = runSeed;
                    _inActualRun = false;
                    MarkClientLaunchRestartPendingLocked();
                }
                ModEntry.ResetDownedPlayersForRestart();
                GameDataSync.ClearPendingBossRuneReloadState();
                GameDataSync.RestoreRemoteUserData(gameToRestart!.user);
                GameDataSync.BeginSameRunRestart(runSeed);
                var mode = GameDataSync.BuildSameRunRestartLaunchMode();
                RestartLog.Launch(_log, generation, "client");
                RestartCurrentWorldWithLoading(gameToRestart, mode);
            }
            catch (Exception)
            {
                FailNativeRestart(net, "native-launch");
            }
        }

        private static bool TryCompleteRestart(NetNode net)
        {
            if (!ReferenceEquals(net, NetRef) || !net.IsAlive ||
                !ModEntry.TryGetRestartHero(net.RestartPreviousWorld, out var hero)) return false;
            lock (net.RestartSync)
            {
                long generation, seed, graph;
                double rng;
                if (net.IsHost)
                {
                    generation = net.HostLoadingGeneration;
                    if (generation == 0 || net.HostDeathLaunchDue || net.HostRestartFailure != null ||
                        Environment.TickCount64 - net.HostLaunchTime >= RestartMachine<GameDataSync.LevelGraphSync>.ClaimToLiveMs ||
                        !net.TryGetHostRestartPair(generation, out seed, out graph, out rng)) return false;
                    // The authority generates the pair inside the native launch. Its pair claim is
                    // observable only after both components have been produced.
                    var descriptor = RunLaunchCoordinator.GetCurrentHostDescriptor();
                    if (descriptor == null)
                    {
                        FailNativeRestart(net, "missing-run-descriptor");
                        return false;
                    }
                    net.PublishRestartJoinIntent();
                    var ready = new RunLevelReady(descriptor.SessionId, descriptor.RunId, descriptor.Sequence, RestartWire.Level);
                    if (!net.FinishHostRestart(generation, ready: ready))
                    {
                        FailNativeRestart(net, "disconnected");
                        return false;
                    }
                    RestartLog.Claim(_log, generation, seed, graph);
                    net.HostLoadingGeneration = 0;
                }
                else
                {
                    var restart = net.Restart;
                    generation = restart.Generation;
                    seed = restart.SeedSequence;
                    graph = restart.GraphSequence;
                    if (restart.Graph?.PostGraphRandSeed is not double applied) return false;
                    if (!restart.TryCommit(generation, true, Environment.TickCount64)) return false;
                    rng = applied;
                    net.ClearRestartPending();
                }
                ModEntry.me = hero!;
                net.LastLiveWorld = hero!._level?.game;
                net.ManualRestartDepartingWorld = null;
                RunLaunchCoordinator.RearmLocalReadyAfterRestart();
                net.RestartPreviousWorld = null;
                RestartLog.Applied(_log, generation, seed, graph, rng);
                RestartLog.Commit(_log, generation, net.IsHost ? "host" : "client");
                return true;
            }
        }

        private static void ExitRestart(NetNode net, long generation, string phase, string reason)
        {
            if (!ReferenceEquals(net, NetRef)) return;
            RestartLog.Fail(_log, generation, phase, reason);
            if (net.IsHost) net.FinishHostRestart(generation, reason);
            else lock (net.RestartSync)
            {
                net.Restart.Close();
                net.ClearRestartPending();
            }
            net.RestartPreviousWorld = null;
            GameDataSync.CancelSameRunRestart();
            // This also releases the native hook owner's private role/node and resets the
            // serializer, generated caches and queued callbacks before a solo run or rejoin.
            EndNetworkSession(net.IsHost ? SessionExit.Menu : SessionExit.WorldExit);
            _menuSelection = NetRole.None;
            ForceExitToMainMenu();
            MultiplayerUI.PushSystemMessage(FormatLocalized("Co-op restart failed ({0}). Rejoin from the menu.", reason));
        }
    }
}
