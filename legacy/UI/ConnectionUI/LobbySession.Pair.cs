using dc.pr;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using TwinCells.Platform;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    private static bool _pairOptions;
    private static string? _pairNotice;
    internal static string PairMenuLabel => PairText("Pair progress", "Прогресс пары");
    internal static string PairPins => Path.Combine(Path.GetDirectoryName(GetConfigPath())!, "pair-identity", "peers");
    internal static string PairPlayerId => _playerId;
    // M2 BETA1 B4: a player beta. On unless TC_SHARED_LOOT_DISABLE=1 (or all modules off) or a Shared Loot GameProxy
    // member is missing; it never depends on COOP_PROBE. Every gate of the mode reads this.
    internal static bool SharedLootOptionsEnabled => PairMode.Enabled && ModuleHost.ActiveSwitches?.SharedLootLobby == true &&
        !TwinCells.Startup.StartupGate.ModuleProxyFailures.ContainsKey(ModuleId.SharedLoot);

    internal static bool CanStartLootMode(int mode) => mode == (int)LootMode.Ordinary ||
        SharedLootLobby.CanStart(mode, SharedLootOptionsEnabled);

    // Why this PC cannot start, continue or accept a Shared Loot run (names the kill switch when it is the reason).
    internal static string SharedLootUnavailable(bool russian) =>
        SharedLootLobby.Unavailable(russian, ModuleHost.ActiveSwitches?.SharedLootOffBy);
    internal static string PairText(string en, string ru) => TwinCells.UI.GameLanguage.IsRussian() ? ru : en;

    private static void ShowPairOptions(TitleScreen screen)
    {
        _pairOptions = true;
        if (CurrentRole == NetRole.Host) ShowHostStatusMenu(screen); else ShowClientWaitingMenu(screen);
    }

    private static void ShowLobby(TitleScreen screen, bool host)
    {
        _pairOptions = false;
        if (host) ShowHostStatusMenu(screen); else ShowClientWaitingMenu(screen);
    }

    private static void SelectPair(TitleScreen screen)
    {
        if (IsInActualRun()) return;
        _storageNotice = _pairNotice = null;
        AdvancedCoop.CoopAdvancedHardening.ResetSessionState();
        ClearNetworkCaches();
        ClearRemoteCustomGameDataState();
        lock (Sync) InvalidateGeneratePayloadCacheLocked();
        InvalidateLocalContinueSaveStateCache();
        SetLocalReady(false, sendToRemote:true, refreshMenu:false);
        PairNativeIO.Select();
        NetRef?.StartPair();
        PublishLobbyDifficulty(resend: true);
        ShowPairOptions(screen);
    }

    private static void LeavePairSelection()
    {
        _storageNotice = null;
        _pairOptions = false;
        if (PairMode.Enabled)
        {
            TwinCells.Difficulty.CoopDifficultyHooks.EndRun("leave-pair");
            AdvancedCoop.CoopAdvancedHardening.ResetSessionState();
            PairMode.Leave();
        }
    }

    // The partner kept manual slots: pair mode turns off here too and the normal lobby returns, still connected.
    internal static void PairDeclinedByPartner()
    {
        LeavePairSelection();
        if (NetRef is { IsHost: true })
            PublishLobbyDifficulty(resend: true);
        else
            NetRef?.ApplyRemoteLobbyLaunchMode();
        SendCoopStateToRemote();
        _pairNotice = PairText("Your partner kept manual slots. Pair progress is off.", "Напарник оставил ручные слоты. Прогресс пары выключен.");
        RequestLobbyMenuRefresh();
    }

    internal static void NotifyPairPaused() => MultiplayerUI.PushSystemMessage(PairText(
        "Pair progress sync paused. The run continues; the host keeps the save until you meet in the lobby.",
        "Синхронизация прогресса пары приостановлена. Забег продолжается, хост хранит сохранение до встречи в лобби."));

    // Every string drawn here goes through the glyph filter: the plain ConnectionUI menu has no other sanitizer.
    private static void PairInfo(string text, int? color = null) =>
        ConnectionUI.AddPendingInfo(LobbyUiPageRules.Plain(text), color ?? 0xFFFFFF, false, lobbyStatus: true);

    // Keep diagnostics in the log. This text can reach either the title panel or the in-run HUD.
    private static string? _storageNotice;
    private static string SaveRefusal() => PairText("Last save failed. Progress since the checkpoint is unsaved.",
        "Последнее сохранение не удалось. Прогресс после контрольной точки не сохранён.");
    internal static void StorageFailure(Exception error, bool load = false)
    {
        try { _log?.Warning("[NetMod][SaveGuard] {Operation} refused: {Reason}", load ? "Load" : "Save", error.GetBaseException().Message); }
        catch { }
        try
        {
            string message = load
                ? PairText("Could not load this save. Reconnect before trying again. See the log for details.", "Не удалось загрузить сохранение. Переподключитесь перед повтором. Подробности в журнале.")
                : SaveRefusal();
            _storageNotice = message;
            if (!load && PairMode.Bound is { } pair)
            {
                try { pair.Store.RememberRefusal(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            MultiplayerUI.PushSystemMessage(message);
            RequestLobbyMenuRefresh();
        }
        catch { }
    }

    internal static void ClearStorageNotice() => _storageNotice = null;
    internal static void PartnerLoadRefused(NetNode net)
    {
        if (net != NetRef || PairMode.Bound is not { } pair) return;
        pair.NativeLoadFailed = true;
        StorageFailure(new InvalidDataException("Partner refused the pair checkpoint"),true);
        if (IsInActualRun()) ForceExitToMainMenu();
        else ReturnPairToLobby(net);
    }

    private static void PairHeadInfo(PairManifest? head, bool russian)
    {
        string summary = LobbyUiView.PairSummary(head!,russian);
        // History rows describe a saved revision. The current head specifically
        // identifies the last confirmed checkpoint, even after a later refused save.
        string saved = russian ? "Сохранено: " : "Saved: ";
        if (head?.HasRun == true && summary.StartsWith(saved,StringComparison.Ordinal))
            summary = (russian ? "Последняя контрольная точка: " : "Last checkpoint: ") + summary[saved.Length..];
        ConnectionUI.AddPendingInfo(LobbyUiPageRules.Plain(summary),0xFFFFFF,pairHead:true);
    }

    private static void DrawPairOfferNotice()
    {
        if (NetRef?.HasPairOffer == true)
            PairInfo(PairText("Your partner selected pair progress.", "Напарник выбрал прогресс пары."));
    }

    private static bool DrawPairPanel(TitleScreen screen, bool host)
    {
        var net = NetRef;
        if (!_pairOptions && !PairMode.Enabled) return false;
        _pairOptions = true;
        _inHostStatusMenu = host; _inClientWaitingMenu = !host;
        bool ru = TwinCells.UI.GameLanguage.IsRussian();
        bool linked = net?.PairLinked == true;
        if (!PairMode.Enabled)
        {
            DrawPairOfferNotice();
            UiButton(PairText("Turn on pair progress", "Включить прогресс пары"), () => SelectPair(screen));
        }
        else
        {
            var v = net?.PairPanel ?? PairExchange.Idle(PairMode.Bound);
            string partner = v.Partner == null ? "-" : $"{LobbyModel.Clean(_remoteUsername)} ({v.Partner})";
            if (_storageNotice == null && PairMode.Bound?.Store.RefusedAfter(v.Local) == true)
                PairInfo(SaveRefusal(),0xFFD080);
            PairInfo(PairText("Partner  ", "Напарник  ") + partner);
            PairHeadInfo(v.Local, ru);
            var status = v.Status switch {
                PairCopy.Identity => PairText("Waiting for both players to enable pair progress", "Ожидается включение режима у обоих игроков"),
                PairCopy.Checking => PairText("Checking history", "Проверка истории"),
                PairCopy.Receiving => PairText("Receiving a copy", "Получение копии"),
                PairCopy.Sending => PairText("Sending a copy", "Отправка копии"),
                PairCopy.Waiting => PairText("Confirmation pending", "Ожидается подтверждение"),
                PairCopy.Fork => PairText("Choose the same branch on both PCs", "Выберите одну ветвь на обоих ПК"),
                PairCopy.Ready => PairText("In sync", "Синхронизирована"),
                PairCopy.Error when v.Detail?.Contains("Duplicate or mixed pair identity", StringComparison.Ordinal) == true =>
                    PairText("Duplicate or mixed pair identity. Use distinct player IDs on the same transport.",
                        "Идентификаторы совпадают или имеют разный тип. Нужны разные ID и один тип подключения."),
                _ => v.Detail switch {
                    "LAN peer key changed" => PairText("Partner's LAN identity key changed", "Изменился ключ LAN-идентификатора напарника"),
                    "LAN peer proof failed" => PairText("Partner's LAN identity could not be verified", "Не удалось подтвердить LAN-идентификатор напарника"),
                    "Steam peer identity mismatch" => PairText("Steam identities do not match", "Идентификаторы Steam не совпадают"),
                    "Leave the previous pair world first" => PairText("Leave the previous pair run first", "Сначала выйдите из предыдущего забега пары"),
                    _ => PairText("Exchange stopped", "Обмен остановлен") + (string.IsNullOrEmpty(v.Detail) ? "" : " - " + v.Detail)
                }
            };
            PairInfo(PairText("Partner copy  ", "Копия напарника  ") + status);
            if (v.Pending) PairInfo(PairSession.WaitingText(ru), 0xFFD080);
            if (v.StoryPending) PairInfo(PairText("Story progress is waiting for a confirmed pair save.",
                "Сюжетный прогресс ожидает подтверждённого сохранения пары."), 0xFFD080);
            if (v.PeerPending)
                PairInfo(PairText("Your partner's last save is waiting for your confirmation.",
                    "Последнее сохранение напарника ждёт вашего подтверждения."), 0xFFD080);
            if (v.Unattested && v.Pending)
            {
                PairInfo(v.LocalHash==null
                    ? PairText("Your partner has no record for this save. Keep it aside to check an earlier save or start a new pair run.",
                        "У напарника нет записи для этого сохранения. Отложите его, чтобы проверить предыдущую копию или начать новый совместный забег.")
                    : PairText("Your partner has no record for this save. Keep it aside to return to an earlier shared save.",
                        "У напарника нет записи для этого сохранения. Отложите его, чтобы вернуться к предыдущему общему сохранению."), 0xFFD080);
                UiButton(PairText("Keep this save aside", "Отложить это сохранение"), () => net?.PairCommand(x => x.SetAside()));
            }
            else if (v.Unattested)
                PairInfo(PairText("You have no record for your partner's save. Your partner can keep it aside.",
                    "У вас нет записи для сохранения напарника. Напарник может отложить его."), 0xFFD080);
            if (v.Aside > 0)
                PairInfo(PairText($"Saves kept aside: {v.Aside}", $"Отложенные сохранения: {v.Aside}") +
                    (v.AsideLatest is { } kept ? " | " + LobbyUiView.PairSummary(kept, ru) : ""), 0x9098A8);
            if (v.Status == PairCopy.Fork && v.LocalHash != null && v.OtherHash != null)
            {
                if (v.Detail is { } missing)
                    PairInfo(PairText("If your partner is still receiving, reconnect using a PC with checkpoint ",
                        "Если напарник всё ещё получает копию, подключите ПК с контрольной точкой ") + missing[..12], 0xFFD080);
                foreach (var (hash, m) in new[]{ (v.LocalHash,v.Local), (v.OtherHash,v.Other) }.OrderBy(x => x.Item1, StringComparer.Ordinal))
                {
                    string marks = (v.Vote == hash ? PairText("[you] ", "[вы] ") : "") + (v.PartnerVote == hash ? PairText("[partner] ", "[напарник] ") : "");
                    UiButton(LobbyUiPageRules.Plain(marks + hash[..8] + " | " + LobbyUiView.PairSummary(m!, ru)),
                        () => net?.PairCommand(x => x.Vote(hash)));
                }
            }
            int revision = 0;
            if (host)
            {
                DrawHostDifficulty(screen, pair: true, v.Local);
                if (SharedLootOptionsEnabled)
                    DrawSharedLootOptions(screen);
            }
            else revision = DrawClientDifficulty(pair: true);

            bool idle = net is { PairPlayPending: false, PairPlaying: false } && restartPairNode == null && PairMode.Bound?.NativeLoadFailed != true;
            if (host)
            {
                bool canLaunch = idle && v.Status == PairCopy.Ready && !v.Pending && !v.PeerPending && AllPlayersReady();
                bool canContinueMode = LobbySession.CanStartLootMode(v.Local?.Summary.CoopMode ?? (int)LootMode.Ordinary) &&
                    (v.Local?.HasRun != true || PairStore.Playable(PairMode.Bound?.Store.Head,out _));
                bool canStartMode = LobbySession.CanStartLootMode(HostDifficultyOptions().Mode);
                UiButton(PairText("Continue", "Продолжить"), () => net?.PairCommand(x => x.Play(true)),
                    help: canContinueMode ? null : SharedLootUnavailable(ru),
                    isEnabled:canLaunch && v.Local?.HasRun == true && canContinueMode);
                UiButton(PairText("New run for this pair", "Новый забег этой пары"), () => net?.PairCommand(x => x.Play(false)),
                    help: canStartMode ? null : SharedLootUnavailable(ru), isEnabled:canLaunch && canStartMode);
            }
            bool ready = ReadSessionSnapshot().LocalReady;
            // M2 BETA1 B4: a Shared Loot offer this PC refuses leaves Ready disabled; its hint says why.
            string? readyHelp = !host && net?.RefusedSharedLootOffer != null ? SharedLootUnavailable(ru) : null;
            UiButton(ready ? PairText("Ready: On", "Готов: да") : PairText("Ready: Off", "Готов: нет"),
                () => ToggleLocalReadyFromMenu(screen, revision), help: readyHelp,
                isEnabled:idle && v.Status == PairCopy.Ready && (host || revision > 0));
            if (!host && idle && !ready && net?.CanReplayWithdrawnReady == true)
                UiButton(PairText("Replay old ACK (QA)", "Повтор ACK (QA)"), net.ReplayWithdrawnReady);
        }
        // The lobby code and the Steam invite stay available while the pair panel is open.
        if (host && _menuTransport == ConnectionTransport.Steam && _steamLobbyId != 0UL)
            UiButton(Localize("Invite Steam friends"), () => OpenSteamHostInviteOverlay(screen), Localize("Open the Steam friends invite list"));
        UiButton(PairText("Manual slots", "Ручные слоты"), () => {
            // Only a running pair exchange ends the connection. An offer is declined, an unanswered selection dropped.
            if (PairMode.Enabled && linked) DisconnectFromMenu(screen, false);
            else if (PairMode.Enabled) LeavePairSelection();
            _pairOptions = false;
            OpenMultiplayerSlotMenu(screen);
        });
        UiButton(PairText("Back", "Назад"), () => {
            if (PairMode.Enabled && linked) { DisconnectFromMenu(screen); return; }
            if (PairMode.Enabled) LeavePairSelection();
            else if (net?.HasPairOffer == true) net.DeclinePair();
            ShowLobby(screen, host);
        });
        UiCommit(showLobby: true);
        return true;
    }

    private static void DrawSharedLootOptions(TitleScreen screen)
    {
        var offered = HostDifficultyOptions();
        bool ru = TwinCells.UI.GameLanguage.IsRussian();
        string label = PairText("Mode (new run): ", "Режим (новый забег): ") + SharedLootLobby.Name(offered.Mode, ru);
        UiButton(label, () => CycleSharedLootMode(screen), SharedLootLobby.Help(ru), CanChangeDifficulty());
    }

    private static void CycleSharedLootMode(TitleScreen screen)
    {
        if (!SharedLootOptionsEnabled || !CanChangeDifficulty())
            return;
        var options = HostDifficultyOptions();
        var next = options.Mode == (int)LootMode.Ordinary ? LootMode.SharedLoot : LootMode.Ordinary;
        if (!DifficultySession.TrySelect(options.Level, (int)next))
            return;
        PublishLobbyDifficulty(resend: true);
        ShowHostStatusMenu(screen);
    }

    internal static bool LaunchPair(bool resume)
    {
        if (NetRef is not { IsHost:true } || GetTitleScreen() is not { } screen || !AllPlayersReady()) return false;
        if (resume) ContinueHostRun(screen); else StartHostRunNormalMode(screen);
        return true;
    }

    private static NetNode? restartPairNode;
    private static Game? pausedPairGame;
    private static bool wasPairPaused;
    private static Action? afterPairCheckpoint;
    private static long pairHoldStarted;

    internal static void BeforePairRestart(NetNode net, Action continuation)
    {
        if (restartPairNode != null) return;
        restartPairNode = net;
        pairHoldStarted = Environment.TickCount64;
        afterPairCheckpoint = continuation;
        net.PairCommand(x => x.HoldRestart());
    }

    internal static void PausePairRestart(NetNode net, string boundary)
    {
        if (NetRef != net || Game.Class.ME is not { } game || (restartPairNode != null && restartPairNode != net)) return;
        restartPairNode = net;
        pairHoldStarted = Environment.TickCount64;
        pausedPairGame = game;
        wasPairPaused = game.paused;
        game.paused = true;
        if (game.paused) net.PairBoundary(boundary);
    }

    internal static void FinishPairRestart(NetNode net)
    {
        if (restartPairNode != net) return;
        var continuation = afterPairCheckpoint;
        ClearPairRestart();
        if (NetRef == net && net.IsAlive) continuation?.Invoke();
    }

    private static void ClearPairRestart()
    {
        restartPairNode?.PairBoundary(null);
        if (pausedPairGame is { } game && game.HashlinkPointer != IntPtr.Zero && !game.destroyed)
            game.paused = wasPairPaused;
        pausedPairGame = null; restartPairNode = null; afterPairCheckpoint = null;
    }

    private static void CheckPairRestart()
    {
        if (restartPairNode is not { } net) return;
        if (NetRef == net && net.HasRemote && !net.PairFailed &&
            Environment.TickCount64 - pairHoldStarted < 90000) return;
        ClearPairRestart();
        if (NetRef == net) HandleWorldExit();
    }

    private static void AbortPairLaunch()
    {
        if (!PairMode.Enabled || IsInActualRun() || NetRef is { RestartPending:true }) return;
        ClearContinueLaunchGuard();
        if (NetRef is { } net)
        {
            net.AwaitingContinuedWorld = false;
            ReturnPairToLobby(net);
        }
        else TwinCells.Difficulty.CoopDifficultyHooks.EndRun("aborted-launch");
    }

    internal static void PairReturnToTitle()
    {
        if (!PairMode.Enabled) return;
        if (SharedLootRun.CrossingHostExit()) return;
        if (IsInActualRun())
        {
            try
            {
                var pair = PairMode.Current;
                if (pair.Host && pair.LootRevision > 0)
                {
                    // The guest is already at title. A new cut cannot be taken here.
                    pair.Flush();
                    if (!SharedLootRun.DepartureSaved(pair))
                        throw new IOException("Partner at title, retaining the last settled Shared Loot checkpoint");
                    _log?.Information("[PAIR] host checkpoint durable before partner exit");
                }
                else if (pair.Host)
                {
                    PairNativeIO.CheckpointBeforeExit(pair, () => dc.Main.Class.ME.writeSave());
                    _log?.Information("[PAIR] host checkpoint durable before partner exit");
                }
                else PairNativeIO.CaptureDepartingGuest(Game.Class.ME?.user);
            }
            catch (Exception ex) { StorageFailure(ex); return; }
            ForceExitToMainMenu();
        }
        else if (NetRef is { } net)
            ReturnPairToLobby(net);
        else TwinCells.Difficulty.CoopDifficultyHooks.EndRun("pair-title");
    }

    internal static void ReturnPairToLobby(NetNode net)
    {
        TwinCells.Difficulty.CoopDifficultyHooks.EndRun("pair-title");
        // Retire this PLAY before the worker can admit the next one. Keep the host's session,
        // run ID counter and seed sequence so even a retry of the same save has a fresh identity.
        // A partner who left during the run has already retired the link. The run still ends
        // here, or the next New would replay its seed as a native restart.
        lock (Sync)
        {
            ResetLobbyLaunchStateLocked();
            ClearStructuredLaunchFlagsLocked();
            ClearPrecommittedHostRunSeedLocked();
            _pendingNewCoopWorldIdAssigned = false;
            InvalidateGeneratePayloadCacheLocked();
        }
        int sequence = RunLaunchCoordinator.RetirePairLaunch(net.CurrentPairLink);
        if (sequence > 0) net.ClearCachedHostRunLaunch(sequence);
        net.PairAtTitle();
        if (net.IsHost)
        {
            DifficultySession.ReviseOffer();
            PublishLobbyDifficulty(resend: true);
            RequestLobbyMenuRefresh();
        }
        else SetLocalReady(false, sendToRemote: true, refreshMenu: true);
    }
}
