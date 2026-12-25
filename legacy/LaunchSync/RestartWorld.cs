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
    internal int GuestRestartRunSequence;
    internal dc.pr.Game? LastLiveWorld;
    internal dc.pr.Game? ManualRestartDepartingWorld;
    internal long HostLoadingGeneration;
    internal int HostRestartRunSeed;
    internal double HostRestartLevelSeed;
    internal long HostLaunchTime;
    internal bool HostDeathLaunchDue;
    internal long PauseRequestDeadline; // guest, main thread only
    internal bool LaunchedNextRun; // the native launch that follows a finished run, not a restart of it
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
            // The partner's EXIT is taking this world to the title already. Ask again if its save is refused.
            if (partnerExit?.SameRun() == true) return false;
            // The ending of this run still plays. It saves the finished run and goes on to the next one by itself.
            if (ModEntry.RunIsEnding(dc.pr.Game.Class.ME)) return false;
            if (net.PairPartnerOutside)
            {
                LeaveRun(RestartNeedsPartner());
                return true;
            }
            var now = DateTime.UtcNow;
            if (now < _deathRestartCooldownUntil) return false;
            if (now > _deathRestartCooldownUntil.AddMilliseconds(5 * DeathRestartCooldownMs)) _deathRestartRefusals = 0;
            _deathRestartCooldownUntil = now.AddMilliseconds(DeathRestartCooldownMs);
            // Nobody can be at a door when everyone is down: restart the live run, not a Boss Rush seed.
            ReleaseHostDoorLaunch(AllDownRestartReason);
            // TickMenu owns native launch, outside the fake-death hook. No critical-queue capacity
            // is required to deliver the launch or to release the all-down latch.
            var descriptor = RunLaunchCoordinator.GetCurrentHostDescriptor();
            if (descriptor != null && QueueHostRestart(net, descriptor.RunSeed)) return true;
            // Nobody can get up again. A restart that is refused every time must not leave them lying there.
            if (++_deathRestartRefusals < DeathRestartAttempts) return false;
            LeaveRun(PairText("The run could not restart. Start it again from the menu.",
                "Перезапустить забег не удалось. Запустите его снова из меню."), keepSession: false);
            return true;
        }

        private const int DeathRestartAttempts = 10;
        private static int _deathRestartRefusals;

        internal static bool QueueHostRestart(NetNode net, int seed)
        {
            if (TwinCells.Pairs.PairMode.Enabled && net.PairPlaying)
            {
                // Both players can fall while a pause save still needs live frames.
                if (waitingForPauseSave) ClearPairRestart();
                BeforePairRestart(net, () =>
                {
                    // A loot receipt can create a draft after RELEASE and before this frame.
                    if (net.PairTogether && TwinCells.Pairs.PairMode.Bound?.HasPending == true)
                        QueueHostRestart(net, seed);
                    else if (!StartDeathRestart(net, seed)) LeaveRun(RestartNeedsPartner());
                });
                return true;
            }
            return StartDeathRestart(net, seed);
        }

        // These texts are shown as one HUD line, which neither wraps nor filters missing glyphs. None may be longer than
        // NotifyPairPaused.
        private static string RestartNeedsPartner() => PairText(
            "The run can restart only with your partner. Meet in the lobby and continue from the last save.",
            "Перезапустить забег можно только с напарником. Встретьтесь в лобби и продолжите с последнего сохранения.");
        private static string RunIsOver() => PairText(
            "The run is over and saved on this PC. Meet your partner in the lobby to start the next one.",
            "Забег завершён и сохранён на этом ПК. Следующий начните с напарником из лобби.");
        private static string NotWithPairProgress() => PairText(
            "This launch does not work with Pair progress. Continue from the last save in the lobby.",
            "Такой запуск не работает в режиме \"Прогресс пары\". Продолжите с последнего сохранения в лобби.");

        // The run on this PC has no way on. The title ends it without another save. With the session open it returns
        // to the pair lobby, where a partner who comes back finds the host. Without one the title shows the reason.
        private static void LeaveRun(string why, bool keepSession = true)
        {
            bool host = NetRef is not { IsHost: false };
            _log?.Information("[NetMod][RunLaunch] Leaving the run for the title keepSession={KeepSession}", keepSession && NetRef != null);
            if (!keepSession && NetRef != null) HandleWorldExit(); // takes a guest to the title as well
            MultiplayerUI.PushSystemMessage(why);
            if (NetRef != null)
            {
                _storageNotice = why;
                _leftWorld = dc.pr.Game.Class.ME;
            }
            else
            {
                // Also stops a save or a second launch out of the host's departing world. The next title clears it.
                if (host) ClosingClientWorld = true;
                QueueRefusal(new RefusalNotice(false, PairText("The co-op run has ended.", "Совместный забег завершён."), why, "") { Hosted = host });
            }
            if (host) MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:leave-run", ForceExitToMainMenu);
        }

        // The world that LeaveRun is taking to the title. A partner's EXIT that arrives late must not save it once more.
        private static dc.pr.Game? _leftWorld;
        private static bool LeavingRun => _leftWorld is { } left && dc.pr.Game.Class.ME?.HashlinkPointer == left.HashlinkPointer;

        // User.newGame refused a launch that both players had confirmed, because the partner's link has gone since. The old
        // world is gone too. The loader ends at the title by itself, only a stranded one needs help.
        internal static void LeaveSkippedLaunch(bool runIsOver)
        {
            string why = runIsOver ? RunIsOver() : RestartNeedsPartner();
            _log?.Information("[NetMod][RunLaunch] Partner lost before the new world");
            MultiplayerUI.PushSystemMessage(why);
            _storageNotice = why;
            MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:leave-run", () =>
            {
                if (dc.Main.Class.ME is { curProcess: null }) ForceExitToMainMenu();
            });
        }

        private static bool StartDeathRestart(NetNode net, int seed)
        {
            var game = ModEntry.Instance?.game;
            if (game?.user == null || !BeginHostWorld(net, seed, game)) return false;
            net.HostDeathLaunchDue = true;
            return true;
        }

        // DefaultPause closes without undoing modalPause. Only Restart also stops the level music.
        private static void ResumePauseMenu(bool playMusic)
        {
            if (dc.pr.Game.Class?.ME is not { destroyed:false, wasModalPause:true } game) return;
            game.resume();
            KeepPairPaused();
            if (playMusic) game.curLevel?.playMusic();
        }

        private static bool _launchingRestart; // main thread: Main.launchGame runs for a co-op restart, not for a menu

        // DefaultPause marks itself destroyed, saves, then calls Main.launchGame from
        // its Yes callback. The transition disposes the old level before User.newGame.
        internal static void OnMainLaunchGame(dc.Hook_Main.orig_launchGame orig, dc.Main main,
            dc.LaunchMode mode, bool? fast, double? duration)
        {
            var net = NetRef;
            // DefaultPause passes two nulls. The confirmation belongs to Main and can
            // outlive the playing flag, even after the guest has claimed loading.
            bool confirmed = !_launchingRestart && mode is dc.LaunchMode.NewGame && fast is null && duration is null &&
                (net != null || TwinCells.Pairs.PairMode.Enabled) && IsConfirmedPauseRestart();
            if (confirmed && net != null &&
                (net.RestartPending || net.ManualRestartDepartingWorld != null || restartPairNode == net))
            {
                ResumePauseMenu(playMusic:waitingForPauseSave);
                return;
            }
            // A story scene on the guest ended his copy of the run (User.endMainGame) and starts the next one.
            // Only the host does that. The guest keeps this world and follows the host's launch.
            if (net is { IsHost: false, IsAlive: true, RestartPending: false } && mode is dc.LaunchMode.NewGame && fast is not null &&
                main?.user is { mainGame: null } && dc.pr.Game.Class.ME != null && IsInActualRun() &&
                ModEntry.Instance?.RefuseGuestRunEnd() == true)
                return;
            if (!TwinCells.Story.ManualStoryRuntime.Barrier())
            {
                if (confirmed) ResumePauseMenu(playMusic:true);
                FailClientAutoStart(net);
                // Credits and story exits end the run (User.endMainGame) and save before this
                // one-shot launch; nothing retries it. Leave that ended world for the title.
                // Daily, Training and Boss Rush games never set mainGame and leave the same way.
                if (main?.user is { mainGame: null } && dc.pr.Game.Class.ME != null)
                    MainThreadPump.EnqueueCriticalMainThreadCoalesced("story:ended-world", ForceExitToMainMenu);
                return;
            }
            ModEntry.EndingIsOver();
            // #2363 (Boss Rush) and #25330 (Richter) use LoadSave to return to the main game.
            // #5644 can restore a local world without generating a floor. A guest cannot follow it.
            if (mode is dc.LaunchMode.LoadSave && net is { IsAlive:true } && !SoloHost(net) &&
                (IsInActualRun() || net.RestartPending || net.ManualRestartDepartingWorld != null))
            {
                if (net.RestartPending || net.ManualRestartDepartingWorld != null || restartPairNode == net || LeavingRun) return;
                if (!net.IsHost)
                {
                    MultiplayerUI.PushSystemMessage(PairText("Wait for the host to leave this mode.",
                        "Дождитесь, пока хост выйдет из режима.", "Espera a que el anfitrión salga de este modo."));
                    return;
                }
                // A pair checkpoint may still be waiting for confirmation. Never load over it.
                if (TwinCells.Pairs.PairMode.Enabled) { LeaveRun(NotWithPairProgress()); return; }
                // #2364 runs under PrisonStart's transition, away from the doors. Persist the
                // two scene completions (#16684, #16694) before #5644 rereads this profile.
                if (main?.user?.userStats?.bossRushData is { } rush && (rush.newGameMode != null || rush.unlockCustomMode) &&
                    dc.pr.Game.Class.ME?.isBossRush() == true)
                {
                    rush.newGameMode = null;
                    rush.unlockCustomMode = false;
                    main.writeSave();
                }
                ReleaseHostDoorLaunch("return_to_main_game");
                if (RunLaunchCoordinator.GetCurrentHostDescriptor() is not { } run || !QueueHostRestart(net, run.RunSeed))
                    LeaveRun(PairText("Could not return together. Host a new game from the menu.",
                        "Не удалось вернуться вместе. Создайте игру заново из меню.",
                        "No se pudo volver en pareja. Crea otra partida desde el menú."), keepSession:false);
                return;
            }
            // The player leaves for an accepted invite when this scene is over. The ending has saved the finished run already.
            if (mode is dc.LaunchMode.NewGame && fast == true && main?.user is { mainGame: null } && dc.pr.Game.Class.ME != null && TakeWaitingInvite())
            {
                MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:leave-run", ForceExitToMainMenu);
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
            if (confirmed && net?.IsAlive != true && TwinCells.Pairs.PairMode.Enabled && main?.user is { mainGame: not null })
            {
                ResumePauseMenu(playMusic:true);
                PauseRefused(null);
                return;
            }
            // Only the host opens the restart boundary. Stop the confirmed menu action before
            // Main can dispose this world or User.newGame can claim a reserved Boss Rush door.
            bool pauseRestart = confirmed && net is { IsAlive: true } && IsInActualRun() &&
                (world != null || TwinCells.Pairs.PairMode.Enabled);
            if (pauseRestart && net is { IsHost:false })
            {
                ResumePauseMenu(playMusic:true);
                var sequence = RunLaunchCoordinator.GetPlayingRunSequence();
                if (sequence > 0 && (!TwinCells.Pairs.PairMode.Enabled || net.PairTogether && !net.PairFailed))
                {
                    net.RequestPauseRestart(sequence);
                    if (TwinCells.Pairs.PairMode.Enabled)
                    {
                        net.PauseRequestDeadline = Environment.TickCount64 + 8000;
                        MultiplayerUI.PushSystemMessage(PairText(
                            "Restart requested. Waiting for the host and the pair save.",
                            "Перезапуск запрошен. Ждём хоста и сохранения пары.",
                            "Reinicio solicitado. Esperando al anfitrión y al guardado en pareja."));
                    }
                }
                else if (TwinCells.Pairs.PairMode.Enabled) PauseRefused(net);
                return;
            }
            // A confirmed Restart is never the door's Boss Rush launch: resume the run a door commit displaced.
            bool prepare = false;
            if (pauseRestart && ModEntry.IsPreviousWorldLive(net!))
            {
                ReleaseHostDoorLaunch(HostPauseRestartReason);
                prepare = RunLaunchCoordinator.TryGetActiveRunSeedForNativeRestart(out _, out _) &&
                    !HasPrecommittedHostBossRushLaunch();
            }
            // Credits and the other story exits have ended this run (User.endMainGame) and saved it. Their launch is
            // the next run of both players, not a restart. Pause menus never pass fast.
            bool endedRun = net is { IsHost: true, IsAlive: true, RestartPending: false } && mode is dc.LaunchMode.NewGame &&
                fast == true && IsInActualRun() && main?.user is { mainGame: null };
            if ((pauseRestart || endedRun) && TwinCells.Pairs.PairMode.Enabled)
            {
                void Launch()
                {
                    net!.LaunchedNextRun = endedRun;
                    LaunchAfterPairCheckpoint(orig, main!, mode, fast, duration, net, world, prepare);
                }
                if (endedRun)
                {
                    if (net!.PairTogether) BeforePairRestart(net, Launch);
                    else LeaveRun(RunIsOver());
                }
                else
                {
                    if (!prepare || !net!.PairTogether || net.PairFailed) PauseRefused(net);
                    else BeforePauseRestart(net, Launch);
                    // A refusal or an outstanding loot choice leaves the level playable.
                    ResumePauseMenu(playMusic:restartPairNode == null || waitingForPauseSave);
                }
                return;
            }
            // The session can end while the host's pair world goes on. His native death or ending comes here.
            if (net == null && mode is dc.LaunchMode.NewGame && TwinCells.Pairs.PairMode.Enabled && !ClosingClientWorld &&
                main != null && dc.pr.Game.Class.ME != null)
            {
                LeaveRun(main.user is { mainGame: null } ? RunIsOver() : RestartNeedsPartner());
                return;
            }
            if (net != null) net.LaunchedNextRun = endedRun; // User.newGame of this launch reads it
            if (mode is dc.LaunchMode.LoadSave && net is { IsHost: true, IsAlive: true } && SoloHost(net) &&
                RunLaunchCoordinator.GetCurrentHostDescriptor() is { BossRush: true } && dc.pr.Game.Class.ME?.isBossRush() == true &&
                RunLaunchCoordinator.EndBossRush(null, solo: true) is { } ordinary)
            {
                net.CacheHostRunSeed(ordinary);
                RunLaunchCoordinator.RearmLocalReadyAfterRestart();
            }
            if (net is { IsHost: false } && mode is dc.LaunchMode.NewBossRushGame entrance)
            {
                // #25177 passes null. Only the selector (#37937) supplies a list of bosses.
                EnterBossRush(net, entrance.Param3 != null, () => LaunchAfterPairCheckpoint(orig, main!, mode, fast, duration, net, world, prepare));
                return;
            }
            if (net is { IsHost: false } || !ClosingClientWorld)
                LaunchAfterPairCheckpoint(orig, main!, mode, fast, duration, net, world, prepare);
        }

        private static bool SoloHost(NetNode? net) => net is { IsHost: true } &&
            !TwinCells.Pairs.PairMode.Enabled && NetNode.ConnectedClientCount == 0;

        private static void LaunchAfterPairCheckpoint(dc.Hook_Main.orig_launchGame orig, dc.Main main, dc.LaunchMode mode,
            bool? fast, double? duration, NetNode? net, dc.pr.Game? world, bool prepare)
        {
            var pairLaunch = TwinCells.Pairs.PairMode.Enabled;
            bool solo = SoloHost(net);
            var previousPair = _pairNativeLaunch;
            // A pair checkpoint may resume here long after OnMainLaunchGame returned.
            var previousLaunch = _clientNativeLaunch;
            if (net != null && (!net.IsHost || prepare || net.LaunchedNextRun || net.RestartPending))
                _clientNativeLaunch = net;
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
                    else
                    {
                        var departing = prepare ? world : _launchingRestart ? net?.RestartPreviousWorld : null;
                        TwinCells.Pairs.PairNativeIO.BeginNewGame(pair, mode is dc.LaunchMode.NewGame ? departing : null);
                    }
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
                (_log ?? Serilog.Log.Logger).Error(ex, "[NetMod][Restart] Native launch failed");
                if (prepare && (solo || !net!.RestartPending)) net!.ManualRestartDepartingWorld = null;
                if (solo) throw;
                if (!pairLaunch)
                {
                    if (net?.RestartPending == true) { FailNativeRestart(net, "native-launch"); return; }
                    // A cancelled manual action before BEGIN still owns a playable world.
                    // An ending has already consumed its run and has nowhere to return to.
                    if (net is { IsHost: true, LaunchedNextRun: true })
                    {
                        ExitRestart(net, 0, "launch", "native-launch");
                        return;
                    }
                    throw;
                }
                if (prepare && !net!.RestartPending && TwinCells.Pairs.PairMode.Bound is { ProfileLaunch:false })
                {
                    PauseRefused(net);
                    return;
                }
                // Out of a running world the way out below names the reason. No save has failed to load there.
                bool leaving = main != null && dc.pr.Game.Class.ME != null;
                TwinCells.Pairs.PairNativeIO.LoadFailed(ex, notify: !leaving);
                ClearContinueLaunchGuard();
                // ExitRestart owns the way out of a claimed restart. Do not wait for its time limit.
                if (net?.RestartPending == true) { FailNativeRestart(net, "native-launch"); return; }
                // The title ends a run that is still marked live. Otherwise only the launch is retired here.
                if (net != null && !(leaving && IsInActualRun())) ReturnPairToLobby(net);
                // This launch was the only way out of the world it came from, and nothing retries it.
                if (leaving) LeaveRun(main!.user is { mainGame: null } ? RunIsOver() :
                    net?.PairTogether == true ? NotWithPairProgress() : RestartNeedsPartner());
            }
            finally { _pairNativeLaunch=previousPair; _clientNativeLaunch=previousLaunch; }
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
                net.ManualRestartDepartingWorld != null || !IsInActualRun() || !ModEntry.IsPreviousWorldLive(net)) return;
            var playing = RunLaunchCoordinator.GetPlayingRunSequence();
            if (playing != sequence && !net.IsDisplacedBossRushRun(sequence)) return;
            // The restart would throw away the finished run, which only the end of the ending saves.
            if (ModEntry.RunIsEnding(dc.pr.Game.Class.ME))
            {
                ModEntry.TellGuestRunIsEnding();
                return;
            }
            ReleaseHostDoorLaunch(GuestPauseRestartReason);
            if (RunLaunchCoordinator.GetCurrentHostDescriptor() is { } live && live.Sequence == playing)
            {
                if (!TwinCells.Pairs.PairMode.Enabled) QueueHostRestart(net, live.RunSeed);
                else if (!net.PairTogether || net.PairFailed) PauseRefused(net);
                else BeforePauseRestart(net, () => { if (!StartDeathRestart(net, live.RunSeed)) PauseRefused(net); });
            }
        }

        // User.newGame of a launch that follows a finished run. The session keeps the launch identity both peers have
        // agreed on. Only the seed is new, and the restart boundary carries it to the partner.
        internal static int TakeNextRunSeed(NetNode net, int committed)
        {
            if (!net.LaunchedNextRun) return committed;
            net.LaunchedNextRun = false;
            int seed = ForceGenerateServerSeed("next_run");
            if (RunLaunchCoordinator.AdoptRunSeed(seed) is { } run) net.CacheHostRunSeed(run);
            return seed;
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
                if (!net.IsAlive) FailNativeRestart(net, "disconnected");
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
                    catch (Exception ex)
                    {
                        (_log ?? Serilog.Log.Logger).Error(ex, "[NetMod][Restart] Host launch failed");
                        FailNativeRestart(net, "native-launch");
                    }
                }
                else
                    MarkInRun();
                return;
            }

            if (!net.IsAlive) FailNativeRestart(net, "disconnected");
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
                // A new door can arrive before the replacement hero. Seeds are not launch identities.
                var claimed = RunLaunchCoordinator.AdoptRunSeed(runSeed);
                net.GuestRestartRunSequence = claimed?.Sequence ?? 0;
                // A guest still choosing never loaded this rush. From this claim on, the
                // next door must displace the common return, not the prison before the rush.
                if (claimed is { BossRush: true })
                    RunLaunchCoordinator.MarkLocalLoading(claimed.Sequence, "bossrush_return");
                ModEntry.ResetDownedPlayersForRestart();
                GameDataSync.ClearPendingBossRuneReloadState();
                GameDataSync.RestoreRemoteUserData(gameToRestart!.user);
                GameDataSync.BeginSameRunRestart(runSeed);
                var mode = GameDataSync.BuildSameRunRestartLaunchMode();
                RestartLog.Launch(_log, generation, "client");
                RestartCurrentWorldWithLoading(gameToRestart, mode);
            }
            catch (Exception ex)
            {
                (_log ?? Serilog.Log.Logger).Error(ex, "[NetMod][Restart] Guest launch failed");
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
                    if (descriptor.BossRush && RunLaunchCoordinator.EndBossRush(net.HostRestartLevelSeed) is { } ordinary)
                        net.CacheHostRunSeed(ordinary);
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
                    GuestChoosingBosses = _bossListClosed = false;
                    if (RunLaunchCoordinator.EndBossRush(restart.Rng, guestSequence: net.GuestRestartRunSequence) is { } ordinary)
                    {
                        BossRushExitRun = 0;
                        UnusedBossRushWorld = IntPtr.Zero;
                        lock (Sync) _remoteLaunchKind = ordinary.LaunchKind;
                    }
                    net.ClearRestartPending();
                }
                ModEntry.RestartHeroLoaded(hero!);
                net.OpeningGeneration = generation;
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
            ClosingClientWorld = true; // fence saves on both seats until the title opens
            _menuSelection = NetRole.None;
            // There is no HUD at the title. The notice waits for the next title on both seats, never for the closed one.
            var closed = _titleScreenRef;
            QueueRefusal(new RefusalNotice(false, PairText("The co-op restart failed.", "Не удалось перезапустить забег."),
                reason == "disconnected" ? PairText("The connection was lost during the restart.", "Соединение пропало во время перезапуска.") : "",
                net.IsHost ? PairText("You can host again from the menu.", "Вы можете снова создать игру из меню.")
                    : PairText("You can connect again from the menu.", "Вы можете подключиться снова из меню.")) { Hosted = net.IsHost });
            ForceExitToMainMenu();
            if (ReferenceEquals(closed, _titleScreenRef)) _titleScreenRef = null;
        }
    }
}
