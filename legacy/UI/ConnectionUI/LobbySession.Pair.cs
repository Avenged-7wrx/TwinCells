using dc.pr;
using System.Diagnostics;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using TwinCells.Diagnostics;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using TwinCells.Platform;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    private static bool _pairOptions;
    private static string? _pairNotice;
    internal static string PairMenuLabel => PairText("Pair progress", "Прогресс пары", "Progreso en pareja");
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
    internal static string PairText(string en, string ru, string es) => LobbyText.Spanish ? es : PairText(en, ru);

    // DefaultPause #37851 discards writeSave's false result. As in Shared Loot, the first
    // quit leaves Main's retry armed (#5656). A deliberate second quit may still leave.
    private static (IntPtr World, long Captures)? warnedQuit;
    private static bool HoldOrdinaryQuit(dc.Main main)
    {
        if (PairMode.Bound is not { Host:true, LootRevision:0, CoopId:not null } pair ||
            !IsInActualRun() || IsRestartInFlight(NetRef) || main.curProcess is not Game { destroyed:false } game ||
            ModEntry.RunIsEnding(game) || !SceneHolds(game)) return false;
        if (warnedQuit == (game.HashlinkPointer, pair.Captures))
        {
            warnedQuit = null;
            _storageNotice = PairText("You left during a scene without saving.", "Вы вышли во время сцены без сохранения.",
                "Saliste durante una escena sin guardar.");
            return false;
        }
        warnedQuit = (game.HashlinkPointer, pair.Captures);
        MultiplayerUI.PushSystemMessage(SharedLootLobby.SceneNotice(TwinCells.UI.GameLanguage.IsRussian(), partner:false));
        return true;
    }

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
        ClearStorageNotice();
        _pairOptions = false;
        if (PairMode.Enabled)
        {
            TwinCells.Difficulty.CoopDifficultyHooks.EndRun("leave-pair");
            AdvancedCoop.CoopAdvancedHardening.ResetSessionState();
            PairMode.Leave();
        }
        partnerExit?.Cancel();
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
        _pairNotice = PairText("Your partner kept manual slots. Pair progress is off.", "Напарник оставил ручные слоты. Прогресс пары выключен.",
            "Tu compañero eligió ranuras manuales. Progreso en pareja desactivado.");
        RequestLobbyMenuRefresh();
    }

    internal static void NotifyPairPaused() => MultiplayerUI.PushSystemMessage(PairText(
        "Pair progress sync paused. The run continues; the host keeps the save until you meet in the lobby.",
        "Синхронизация прогресса пары приостановлена. Забег продолжается, хост хранит сохранение до встречи в лобби."));

    // A restart hold cannot end without the exchange. It ends the run instead, with its own message.
    internal static void PairExchangeStopped()
    {
        if (restartPairNode == null && IsInActualRun()) NotifyPairPaused();
    }

    // Every string drawn here goes through the glyph filter: the plain ConnectionUI menu has no other sanitizer.
    private static void PairInfo(string text, int? color = null) =>
        ConnectionUI.AddPendingInfo(LobbyUiPageRules.Plain(text), color ?? 0xFFFFFF, false, lobbyStatus: true);

    // The exit and the slots button do different things before and after the pair is linked, so they bring their own help.
    private static void PairButton(string label, string help, Action onClick, ConnectionUI.MenuBack back = ConnectionUI.MenuBack.ByLabel) =>
        ConnectionUI.AddPending(new ConnectionUI.PendingButton
            { Label = label, Help = help, OnClick = onClick, Back = back, OwnHelp = true });

    // Keep diagnostics in the log. This text can reach either the title panel or the in-run HUD.
    private static string? _storageNotice;
    private static string PartnerLeftAtStart() => PairText("Your partner left. Returning to the lobby.",
        "Напарник вышел. Возвращаемся в лобби.", "Tu compañero se ha ido. Volviendo a la sala.");
    private static string SaveRefusal() => PairText("Last save failed. Progress since the checkpoint is unsaved.",
        "Последнее сохранение не удалось. Прогресс после контрольной точки не сохранён.",
        "Error al guardar. El progreso desde el punto de control no se ha guardado.");
    internal static void StorageFailure(Exception error, bool load = false)
    {
        try { _log?.Warning(load ? error : null, "[NetMod][SaveGuard] {Operation} refused: {Reason}", load ? "Load" : "Save", error.GetBaseException().Message); }
        catch { }
        try
        {
            string message = load && PairMode.Enabled && PairMode.Bound == null ? PartnerLeftAtStart() : load
                ? PairText("Could not load this save. Reconnect before trying again. See the log for details.", "Не удалось загрузить сохранение. Переподключитесь перед повтором. Подробности в журнале.",
                    "No se pudo cargar la partida. Vuelve a conectarte y consulta el registro.")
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

    internal static void ClearStorageNotice()
    {
        _storageNotice = null;
        warnedQuit = null;
    }

    // The host has left a Shared Loot run that he played on without his partner. No save was due, so none has failed. The partner
    // may be back in this lobby already, so the notice of the run (SharedLootLobby.AloneNotice) would be wrong here.
    internal static void TellUnsavedAlone()
    {
        _storageNotice = PairText("You played on alone, so that part was not saved. Continue goes on from the last shared save.",
            "Вы играли дальше без напарника, эта часть не сохранена. Продолжение начнётся с последнего общего сохранения.",
            "No se guardó lo que jugaste a solas. Continuar usa el último guardado compartido.");
        RequestLobbyMenuRefresh();
    }
    internal static void PartnerLoadRefused(NetNode net)
    {
        if (net != NetRef || PairMode.Bound is not { } pair || pair.LoadExitQueued) return;
        pair.NativeLoadFailed = true;
        pair.CountLoadRefusal();
        StorageFailure(new InvalidDataException("Partner refused the pair checkpoint"),true);
        if (IsInActualRun() || Game.Class.ME is { destroyed:false }) PairNativeIO.ReturnAfterFailedLoad();
        else ReturnPairToLobby(net);
    }

    private static void PairHeadInfo(PairManifest? head, bool russian)
    {
        string summary = LobbyUiView.PairSummary(head!,russian);
        // History rows describe a saved revision. The current head specifically
        // identifies the last confirmed checkpoint, even after a later refused save.
        if (head?.HasRun == true)
            summary = (russian ? "Последняя контрольная точка: " : LobbyText.Spanish ? "Último punto de control: " : "Last checkpoint: ") + summary;
        ConnectionUI.AddPendingInfo(LobbyUiPageRules.Plain(summary),0xFFFFFF,pairHead:true);
        if (head != null) PairInfo(LobbyUiView.PairDetails(head,russian));
    }

    // What a branch button has no room for.
    private static string PairProfile(PairManifest save, bool russian) => (save.HasRun
            ? LobbyText.LootName(save.Summary.CoopMode, russian) + " · " +
              LobbyText.DifficultyName((TwinCells.Difficulty.CoopDifficulty)save.Summary.CoopDifficulty, russian) + " · "
            : "") + PairText($"Boss Cells {save.Summary.BossCells} · Generation {save.Generation}",
                $"Стволовые клетки {save.Summary.BossCells} · Поколение {save.Generation}", $"Células de jefe {save.Summary.BossCells} · Generación {save.Generation}");

    private static void DrawPairOfferNotice()
    {
        if (NetRef?.HasPairOffer == true)
            PairInfo(PairText("Your partner selected pair progress.", "Напарник выбрал прогресс пары.", "Tu compañero eligió el progreso en pareja."));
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
            UiButton(PairText("Turn on pair progress", "Включить прогресс пары", "Activar progreso en pareja"), () => SelectPair(screen));
        }
        else
        {
            var v = net?.PairPanel ?? PairExchange.Idle(PairMode.Bound);
            // Playing on alone can produce newer local saves without moving the shared checkpoint.
            if (_storageNotice == null && PairMode.Bound is { } pair && pair.Store.RefusedAfter(v.Local) &&
                (!pair.Host || pair.Store.RefusedAfter(pair.SavedDraft) && pair.Store.RefusedAfter(pair.Store.NewestAsideSave)))
                PairInfo(SaveRefusal(),0xFFD080);
            PairHeadInfo(v.Local, ru);
            var status = v.Status switch {
                PairCopy.Identity => PairText("Waiting for both players to enable pair progress", "Ожидается включение режима у обоих игроков",
                    "Esperando a que ambos activen el progreso en pareja"),
                PairCopy.Checking => PairText("Checking history", "Проверка истории", "Comprobando historial"),
                PairCopy.Receiving => PairText("Receiving a copy", "Получение копии", "Recibiendo copia"),
                PairCopy.Sending => PairText("Sending a copy", "Отправка копии", "Enviando copia"),
                PairCopy.Waiting => PairText("Confirmation pending", "Ожидается подтверждение", "Confirmación pendiente"),
                PairCopy.Fork => PairText("Choose the same branch on both PCs", "Выберите одну ветвь на обоих ПК", "Elegid la misma rama en ambos PC"),
                PairCopy.Ready => PairText("In sync", "Синхронизирована", "Sincronizada"),
                PairCopy.Error when v.Detail?.Contains("Duplicate or mixed pair identity", StringComparison.Ordinal) == true =>
                    PairText("Duplicate or mixed pair identity. Use distinct player IDs on the same transport.",
                        "Идентификаторы совпадают или имеют разный тип. Нужны разные ID и один тип подключения.",
                        "Usad identificadores distintos y el mismo tipo de conexión."),
                _ => v.Detail switch {
                    "Both peers lack a recoverable generation" => PairText("Neither player has a recoverable checkpoint.",
                        "Ни у одного из игроков нет контрольной точки, которую можно восстановить.",
                        "Ninguno de los dos tiene un punto de control recuperable."),
                    "LAN peer key changed" => PairText("Partner's LAN identity key changed", "Изменился ключ LAN-идентификатора напарника",
                        "Cambió la clave LAN de tu compañero"),
                    "LAN peer proof failed" => PairText("Partner's LAN identity could not be verified", "Не удалось подтвердить LAN-идентификатор напарника",
                        "No se pudo verificar la identidad LAN de tu compañero"),
                    "Steam peer identity mismatch" => PairText("Steam identities do not match", "Идентификаторы Steam не совпадают", "Las identidades de Steam no coinciden"),
                    "Leave the previous pair world first" => PairText("Leave the previous pair run first", "Сначала выйдите из предыдущего забега пары",
                        "Sal de la partida en pareja anterior"),
                    "No verified Steam lobby peer" => PairText("Your partner is not in this Steam lobby. Connect again with a new invite.",
                        "Напарника нет в этом лобби Steam. Подключитесь заново по новому приглашению.",
                        "Tu compañero no está en esta sala de Steam. Usa otra invitación."),
                    _ => PairText("Exchange stopped. See the log for details.", "Обмен остановлен. Подробности в журнале.",
                        "Intercambio interrumpido. Consulta el registro.")
                }
            };
            PairInfo(PairText("Partner copy  ", "Копия напарника  ", "Copia del compañero  ") + status);
            if (v.Status != PairCopy.Error && net?.PartnerInWorld == true)
                PairInfo(PairText("Your partner is still in the run. You go on together when he is back in the lobby.",
                    "Напарник ещё в забеге. Вы продолжите вместе, когда он вернётся в лобби.",
                    "Tu compañero sigue jugando. Podréis continuar juntos cuando vuelva a la sala."), 0xFFD080);
            if (v.Pending) PairInfo(LobbyText.Spanish ? "Guardado local. Falta la confirmación de tu compañero." : PairSession.WaitingText(ru), 0xFFD080);
            if (v.StoryPending) PairInfo(PairText("Story progress is waiting for a confirmed pair save.",
                "Сюжетный прогресс ожидает подтверждённого сохранения пары.",
                "El progreso de la historia espera la confirmación del guardado en pareja."), 0xFFD080);
            if (v.PeerPending)
                PairInfo(PairText("Your partner's last save is waiting for your confirmation.",
                    "Последнее сохранение напарника ждёт вашего подтверждения.",
                    "El último guardado de tu compañero espera tu confirmación."), 0xFFD080);
            if (v.Unattested && v.Pending)
            {
                PairInfo(v.LocalHash==null
                    ? PairText("Your partner has no record for this save. Keep it aside to check an earlier save or start a new pair run.",
                        "У напарника нет записи для этого сохранения. Отложите его: подойдёт более раннее или начнётся новый забег.",
                        "Tu compañero no tiene este guardado. Apártalo para buscar otro anterior o empezar una partida.")
                    : PairText("Your partner has no record for this save. Keep it aside to return to an earlier shared save.",
                        "У напарника нет записи для этого сохранения. Отложите его, чтобы вернуться к предыдущему общему сохранению.",
                        "Tu compañero no tiene este guardado. Apártalo para volver a un guardado compartido anterior."), 0xFFD080);
                // Each press takes one save, and the page looks the same afterwards.
                UiButton(PairText("Keep this save aside", "Отложить это сохранение", "Apartar este guardado") + (v.AsideSteps > 1
                        ? PairText($" ({v.AsideStep} of {v.AsideSteps})", $" ({v.AsideStep} из {v.AsideSteps})", $" ({v.AsideStep} de {v.AsideSteps})") : ""),
                    () => net?.PairCommand(x => x.SetAside()));
            }
            else if (v.Unattested)
                PairInfo(PairText("You have no record for your partner's save. Your partner can keep it aside.",
                    "У вас нет записи для сохранения напарника. Напарник может отложить его.",
                    "No tienes el guardado de tu compañero. Tu compañero puede apartarlo."), 0xFFD080);
            if (v.Aside > 0)
                PairInfo(PairText($"Saves kept aside: {v.Aside}", $"Отложенные сохранения: {v.Aside}", $"Guardados apartados: {v.Aside}") +
                    (v.AsideLatest is { } kept ? $" | {LobbyUiView.PairLevel(kept, ru)}, {LobbyUiView.PairTime(kept)}" : ""), 0x9098A8);
            if (v.Status == PairCopy.Fork && v.LocalHash != null && v.OtherHash != null)
            {
                if (v.Detail is { } missing)
                    PairInfo(PairText("If your partner is still receiving, reconnect using a PC with checkpoint ",
                        "Если напарник всё ещё получает копию, подключите ПК с контрольной точкой ",
                        "Si tu compañero aún recibe datos, conecta un PC con el punto de control ") + missing[..12], 0xFFD080);
                foreach (var (hash, m) in new[]{ (v.LocalHash,v.Local), (v.OtherHash,v.Other) }.OrderBy(x => x.Item1, StringComparer.Ordinal))
                {
                    string marks = (v.Vote == hash ? PairText("[you] ", "[вы] ", "[tú] ") : "") + (v.PartnerVote == hash ? PairText("[partner] ", "[напарник] ", "[compañero] ") : "");
                    UiButton(LobbyUiPageRules.Plain($"{marks}{hash[..8]} | {LobbyUiView.PairLevel(m!, ru)}, {LobbyUiView.PairTime(m!)}"),
                        () => net?.PairCommand(x => x.Vote(hash)), LobbyUiPageRules.Plain(PairProfile(m!, ru)));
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
            if (idle && v.Status == PairCopy.Ready && v.Earlier is { } earlier)
            {
                PairInfo(PairText("This save could not be loaded twice. The host can go back to an earlier shared save:",
                    "Это сохранение дважды не загрузилось. Хост может вернуться к более раннему общему сохранению:",
                    "La carga falló dos veces. El anfitrión puede volver a un guardado compartido anterior:"), 0xFFD080);
                PairInfo($"{LobbyUiView.PairSummary(earlier, ru)}, {LobbyUiView.PairTime(earlier)}", 0x9098A8);
                if (host) UiButton(PairText("Go back to the earlier save", "Вернуться к раннему сохранению", "Volver al guardado anterior"), () => net?.PairCommand(x => x.StepBack()));
            }
            if (host)
            {
                bool canLaunch = idle && v.Status == PairCopy.Ready && !v.Pending && !v.PeerPending && AllPlayersReady();
                bool canContinueMode = LobbySession.CanStartLootMode(v.Local?.Summary.CoopMode ?? (int)LootMode.Ordinary) &&
                    (v.Local?.HasRun != true || PairStore.Playable(PairMode.Bound?.Store.Head,out _));
                bool canStartMode = LobbySession.CanStartLootMode(HostDifficultyOptions().Mode);
                UiButton(PairText("Continue", "Продолжить", "Continuar"), () => net?.PairCommand(x => x.Play(true)),
                    help: canContinueMode ? null : SharedLootUnavailable(ru),
                    isEnabled:canLaunch && v.Local?.HasRun == true && canContinueMode);
                UiButton(PairText("New run for this pair", "Новый забег этой пары", "Nueva partida en pareja"), () => net?.PairCommand(x => x.Play(false)),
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
        // Only a running pair exchange ends the connection. An offer is declined, an unanswered selection dropped.
        bool ends = PairMode.Enabled && linked;
        // The host's panel has five buttons in this row, so the label is short and the help says the rest.
        PairButton(ends ? PairText("Leave: slots", "Выйти: слоты", "Ir a ranuras") : PairText("Manual slots", "Ручные слоты", "Ranuras manuales"),
            ends ? PairText("Leave for manual slots: the connection ends, then the save slots open", "Выйти к ручным слотам: связь прервётся, затем откроются слоты",
                "Se cerrará la conexión y se abrirán las ranuras manuales")
                : PairText("Choose a save slot without pair progress", "Выбрать слот сохранения без прогресса пары",
                    "Elegir una ranura sin progreso en pareja"),
            () => {
                if (PairMode.Enabled && linked) DisconnectFromMenu(screen, false);
                else if (PairMode.Enabled) LeavePairSelection();
                _pairOptions = false;
                OpenMultiplayerSlotMenu(screen);
            });
        PairButton(ends ? PairText("Disconnect", "Отключиться", "Desconectar") : PairText("Back", "Назад", "Atrás"),
            ends ? PairText("End the connection and return to the main menu", "Прервать связь и вернуться в главное меню",
                "Desconectar y volver al menú principal")
                : PairText("Return to the lobby", "Вернуться в лобби", "Volver a la sala"),
            () => {
                if (PairMode.Enabled && linked) { DisconnectFromMenu(screen); return; }
                if (PairMode.Enabled) LeavePairSelection();
                else if (net?.HasPairOffer == true) net.DeclinePair();
                ShowLobby(screen, host);
            }, ends ? ConnectionUI.MenuBack.Leave : ConnectionUI.MenuBack.Back);
        UiCommit(showLobby: true);
        return true;
    }

    private static void DrawSharedLootOptions(TitleScreen screen)
    {
        var offered = HostDifficultyOptions();
        bool ru = TwinCells.UI.GameLanguage.IsRussian();
        string label = PairText("Mode (new run): ", "Режим (новый забег): ", "Modo (nueva partida): ") + LobbyText.LootName(offered.Mode, ru);
        UiButton(label, () => CycleSharedLootMode(screen), LobbyText.Spanish ? "Beta. Oro común y células para ambos. El equipo es para quien lo recoja." : SharedLootLobby.Help(ru), CanChangeDifficulty());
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

    private static bool waitingForPauseSave;
    private static void BeforePauseRestart(NetNode net, Action launch)
    {
        if (restartPairNode != null) return;
        // DefaultPause saves before launch. Do not pause either world until the asynchronous loot cut
        // has produced its PAIR draft. In particular a guest may still need to close a choice window.
        waitingForPauseSave = SharedLootRun.AwaitingCut(net);
        BeforePairRestart(net, () =>
        {
            if (!net.PairTogether || net.PairFailed || !ModEntry.IsPreviousWorldLive(net)) { PauseRefused(net); return; }
            // A capture may have arrived after the worker sent RELEASE, before this main-thread turn.
            if (PairMode.Bound?.HasPending == true || SharedLootRun.AwaitingCut(net))
                BeforePauseRestart(net, launch);
            else launch();
        });
    }

    private static void PauseRefused(NetNode? net) => MultiplayerUI.PushSystemMessage(net?.PairFailed == true
        ? PairText("Pair sync stopped. Return to the menu and host again or rejoin.",
            "Синхронизация пары остановлена. Вернитесь в меню и создайте лобби заново.",
            "La sincronización se detuvo. Volved al menú y cread otra sala.")
        : net?.PairTogether != true
        ? PairText("Restart needs your partner in the run.", "Для перезапуска нужен напарник в забеге.", "Para reiniciar, tu compañero debe estar en la partida.")
        : PairText("Restart unavailable. Wait for the level and the pair save, then try again.",
            "Дождитесь загрузки уровня и сохранения пары, затем повторите перезапуск.",
            "Espera a que se cargue el nivel y se guarde la partida en pareja. Luego vuelve a intentarlo."));

    internal static void BeforePairRestart(NetNode net, Action continuation)
    {
        if (restartPairNode != null) return;
        restartPairNode = net;
        pairHoldStarted = Environment.TickCount64;
        afterPairCheckpoint = continuation;
        if (!waitingForPauseSave) net.PairCommand(x => x.HoldRestart());
    }

    internal static void PausePairRestart(NetNode net, string boundary)
    {
        if (NetRef != net || Game.Class.ME is not { } game || (restartPairNode != null && restartPairNode != net)) return;
        restartPairNode = net;
        pairHoldStarted = Environment.TickCount64;
        pausedPairGame = game;
        // A restart and a guest EXIT can overlap. Both holds must remember
        // the original state, and only the last owner may restore it.
        wasPairPaused = partnerExit?.OriginalPause(game) ?? game.paused;
        game.paused = true;
        if (game.paused) net.PairBoundary(boundary);
    }

    // Back in a menu that predates the hold calls Game.resume. Only the hold's
    // owner can release the world, and only its original pause should be restored.
    private static void KeepPairPaused()
    {
        if ((pausedPairGame != null || partnerExit != null) && Game.Class.ME is { destroyed:false, paused:false } game &&
            (pausedPairGame?.HashlinkPointer == game.HashlinkPointer || partnerExit?.OriginalPause(game) != null))
            game.paused = true;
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
        if (!waitingForPauseSave) restartPairNode?.PairBoundary(null);
        waitingForPauseSave = false;
        if (pausedPairGame is { } game && game.HashlinkPointer != IntPtr.Zero && !game.destroyed &&
            partnerExit?.OriginalPause(game) == null)
            game.paused = wasPairPaused;
        pausedPairGame = null; restartPairNode = null; afterPairCheckpoint = null;
    }

    private static void CheckPairRestart()
    {
        if (restartPairNode is not { } net) return;
        if (waitingForPauseSave)
        {
            if (NetRef != net || !net.PairTogether || net.PairFailed || Environment.TickCount64 - pairHoldStarted >= 5000)
            {
                ClearPairRestart();
                if (NetRef == net && net.PairTogether && !net.PairFailed && SharedLootRun.AwaitingCut(net))
                    MultiplayerUI.PushSystemMessage(PairText(
                        "Restart unavailable. Finish any item swap on both PCs, then try again.",
                        "Перезапуск недоступен. Завершите выбор предметов на обоих ПК и попробуйте снова.",
                        "No se puede reiniciar. Terminen de elegir objetos en ambos equipos y vuelvan a intentarlo."));
                else if (NetRef == net) PauseRefused(net);
            }
            else if (!SharedLootRun.AwaitingCut(net))
            {
                waitingForPauseSave = false;
                net.PairCommand(x => x.HoldRestart());
            }
            return;
        }
        if (partnerExit is { AtTitle: true } exit && exit.SameRun()) return; // the title ends this hold
        if (NetRef == net && net.HasRemote && Environment.TickCount64 - pairHoldStarted < 90000)
        {
            // The partner's EXIT takes the host along, in a hold as well. The pause of this hold can have replaced that
            // action in the queue.
            if (net.IsHost && net.PartnerAtTitle) { PairReturnToTitle(); return; }
            if (!net.PairFailed && !net.PairPartnerOutside) return;
        }
        EndPairHold(net);
    }

    // Nobody can end this hold any more. Its world does not restart, so the player leaves it.
    private static void EndPairHold(NetNode net)
    {
        bool together = !net.PairPartnerOutside;
        ClearPairRestart();
        if (NetRef != net) return;
        // The run this hold belonged to is over. Only the lobby was still waiting for it.
        if (!IsInActualRun()) { RequestLobbyMenuRefresh(); return; }
        // A partner who dropped or left for the title meets the host in this lobby. One who hangs, or whose exchange
        // has stopped, still stands in the world and leaves it only with the session.
        LeaveRun(!net.IsHost
            ? PairText("The save could not be confirmed, so the run stopped. Join again and go on from the lobby.",
                "Сохранение не подтверждено, забег остановлен. Подключитесь снова и продолжите из лобби.")
            : Game.Class.ME?.user is { mainGame: null } ? RunIsOver()
            : !together ? RestartNeedsPartner()
            : PairText("Your partner did not confirm the last save. Host again and continue from it.",
                "Напарник не подтвердил последнее сохранение. Создайте лобби снова и продолжите с него."),
            keepSession: !together);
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

    // A way out of the world and every save of it wait for these. Native code writes no save while a scene, a dialog or a
    // popup is open (Game.prepareSave), and an ending that is cut off leaves a run that can neither go on nor finish. The
    // downed scenes of this mod do not count (Hook_Game_hasCinematic), but a popup beside one does.
    internal static bool SceneHolds(Game? game)
    {
        // Between two worlds there is nothing to leave or to save. The title or the next world comes by itself.
        if (IsRestartInFlight(NetRef) || game is not { destroyed: false }) return true;
        if (ModEntry.RunIsEnding(game)) return true;
        try { return game.hasCinematic() || dc.ui.ModalPopUp.Class.ME != null; }
        catch { return false; }
    }

    // This state belongs to the main pump, including the native pause. A reconnect
    // may reuse the session and a Continue may reuse the same world and seed.
    private static PartnerExit? partnerExit;
    private sealed class PartnerExit(PairSession pair, NetNode? net, Func<bool> write)
    {
        internal readonly NetNode? Owner = net;
        private readonly NetNode.PairLink? link = net?.CurrentPairLink;
        private readonly PortableCore.RunLaunchDescriptor? launch = RunLaunchCoordinator.GetCurrentHostDescriptor();
        private readonly string? world = pair.CoopId;
        private readonly long captures = pair.Captures;
        private bool waiting, waited; // for the end of a scene, or for a save that the game has put off
        private long? putOff; // the captures when it did. It has noted the request and saves by itself (Main.waitToSave)
        private Guid departureCut;
        private volatile Task? shutdownWriter;
        private Game? frozen;
        private bool wasPaused;
        internal bool AtTitle { get; private set; } // asked for the title, which fades in while the world runs on
        private static readonly PerfCounters.Histogram capture = new("capture");
        private static readonly PerfCounters.Histogram wait = new("wait");
        static PartnerExit() => PerfCounters.Register("PAIR_EXIT", capture, wait);

        internal bool? OriginalPause(Game game) =>
            frozen?.HashlinkPointer == game.HashlinkPointer ? wasPaused : null;

        // OnPairMain already admitted this EXIT on the original connection.
        // After capture the intent belongs to that PLAY, even across a reconnect.
        internal bool SameRun()
        {
            var live = RunLaunchCoordinator.GetCurrentHostDescriptor();
            return PairMode.Bound == pair && IsInActualRun() && !LeavingRun && NetRef?.CurrentPairLink?.TitlePending != true &&
                (launch == null ? live == null : launch.HasSameIdentity(live)) && pair.CoopId == world &&
                (frozen == null || Game.Class.ME?.HashlinkPointer == frozen.HashlinkPointer && !frozen.destroyed);
        }

        private bool DepartureDurable()
        {
            bool SameLink() => NetRef == Owner && Owner?.CurrentPairLink == link;
            if (SameLink() && SharedLootRun.DepartureSaved(pair)) return true;
            // The reader can retire the link even during DepartureSaved. Only
            // the exact cut validated on entry may replace the lost departure.
            // The loot world may also have moved on during the scene that the exit waited for.
            return (waited || !SameLink()) && pair.Captures == captures && pair.HasSavedLootCut(departureCut);
        }

        // The general shutdown hook can already have unbound the session and
        // exhausted its 2 s transport budget. Never take the session lock, wait
        // for the main pump or touch native state on this thread.
        private void DrainExitWrite(object? sender, EventArgs args)
        {
            if (shutdownWriter is not { } writer) return;
            try
            {
                if (writer.Wait(TimeSpan.FromSeconds(8)))
                    _log?.Information("[PAIR] process exit checkpoint durable");
                else _log?.Warning("[PAIR] process exit checkpoint timed out");
            }
            catch (AggregateException ex) { _log?.Warning(ex.GetBaseException(), "[PAIR] process exit checkpoint failed"); }
        }

        private void EndWait()
        {
            if (shutdownWriter != null)
            {
                shutdownWriter = null;
                AppDomain.CurrentDomain.ProcessExit -= DrainExitWrite;
            }
            pair.ExitPending = false;
            Resume();
        }

        internal void Cancel()
        {
            if (partnerExit != this) return;
            partnerExit = null;
            EndWait();
        }

        private void Resume()
        {
            if (frozen is { } game && game.HashlinkPointer != IntPtr.Zero &&
                pausedPairGame?.HashlinkPointer != game.HashlinkPointer &&
                Game.Class.ME?.HashlinkPointer == game.HashlinkPointer && !game.destroyed)
                game.paused = wasPaused;
            frozen = null;
        }

        internal void Start()
        {
            partnerExit = this; // writeSave and Boot can both re-enter.
            pair.ExitPending = true;
            try
            {
                if (pair.LootRevision > 0)
                {
                    // A stale/absent departure is refused immediately. A valid cut
                    // still in flight must be checked again after the writer.
                    departureCut = pair.CheckDeparture(SharedLootRun.DepartureSaved);
                    // The ending of the run needs no cut. It leaves this world by itself.
                    if (departureCut == Guid.Empty && Game.Class.ME is { destroyed: false } game && !ModEntry.RunIsEnding(game)) throw MissingCut();
                }
                if (Holds()) Wait(tell: true);
                else Leave();
            }
            catch { Cancel(); throw; }
        }

        // The host may still choose the colour of a scroll. A settled cut is written already, and nothing that he chooses would reach it.
        private bool Holds() => SceneHolds(Game.Class.ME) || departureCut == Guid.Empty && TwinCells.UI.WorldWindows.Choosing;

        private void Wait(bool tell)
        {
            waiting = waited = true;
            // A world that a restart hold has paused never ends its scene, and the partner who could end the hold has left.
            if (restartPairNode != null) ClearPairRestart();
            if (tell) MultiplayerUI.PushSystemMessage(PairText("Your partner has left. You follow after this scene.",
                "Напарник вышел. Вы выйдете следом после этой сцены."));
        }

        // Every frame. Nothing here depends on time: the scene decides, or the game itself, which saves as soon as it can.
        internal void Tick()
        {
            if (!waiting) return;
            try
            {
                if (!SameRun() || pair.NativeLoadFailed) { Cancel(); return; }
                if (!Holds()) Leave();
            }
            catch (Exception ex) { Cancel(); PartnerExitRefused(ex); }
        }

        private void Leave()
        {
            if (pair.LootRevision > 0 && departureCut == Guid.Empty) throw MissingCut();
            var start = Stopwatch.GetTimestamp();
            Task? writer = pair.ExitWriter;
            if (departureCut == Guid.Empty && putOff is { } asked)
            {
                if (pair.Captures == asked)
                {
                    if (ModEntry.IsLocalPlayerDowned()) throw NotSaved(); // he may lie there for good
                    return;
                }
            }
            else if (departureCut == Guid.Empty && (writer = PairNativeIO.CheckpointBeforeExit(pair, write)) == null)
            {
                if (ModEntry.IsLocalPlayerDowned()) throw NotSaved();
                putOff = pair.Captures;
                Wait(tell: false);
                return;
            }
            waiting = false;
            capture.Observe(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            Advance(writer!, null);
        }

        private static IOException NotSaved() => new("The game cannot save this world before pair exit");

        private static IOException MissingCut() =>
            new("Partner at title, retaining the last settled Shared Loot checkpoint");

        private void Advance(Task writer, Exception? error)
        {
            if (partnerExit != this) return;
            try
            {
                if (!SameRun() || pair.NativeLoadFailed) { Cancel(); return; }
                if (error != null) { Cancel(); PartnerExitRefused(error); return; }
                // A later save chains after this one, even on failure. Observe
                // the captured result first, then any newer draft or publication.
                if (writer.IsCompletedSuccessfully) writer = pair.ExitWriter;
                if (!writer.IsCompletedSuccessfully)
                {
                    shutdownWriter = writer;
                    if (frozen == null)
                    {
                        AppDomain.CurrentDomain.ProcessExit += DrainExitWrite;
                        var game = Game.Class.ME ?? throw new IOException("Missing pair world at exit");
                        wasPaused = pausedPairGame?.HashlinkPointer == game.HashlinkPointer ? wasPairPaused : game.paused;
                        frozen = game;
                        game.paused = true;
                        if (!game.paused) throw new IOException("Could not hold pair world at exit");
                        MultiplayerUI.PushSystemMessage(PairText("Saving pair progress...", "Сохраняем прогресс пары...", "Guardando progreso en pareja..."));
                    }
                    _ = PostWhenDurable(writer);
                    return;
                }
                if (departureCut != Guid.Empty && !DepartureDurable()) throw MissingCut();
                _log?.Information("[PAIR] host checkpoint durable before partner exit");
                EndWait();
                AtTitle = true;
                ForceExitToMainMenu(); // Stay latched until the title retires this PLAY.
            }
            catch (Exception ex) { Cancel(); PartnerExitRefused(ex); }
        }

        private async Task PostWhenDurable(Task writer)
        {
            var start = Stopwatch.GetTimestamp();
            Exception? error = null;
            try { await pair.WaitForExitWriter(writer).ConfigureAwait(false); }
            catch (Exception ex) { error = ex; }
            wait.Observe(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            // Non-coalesced: a late old completion must not replace the new owner's.
            MainThreadPump.EnqueueMainThread(() => Advance(writer, error));
        }
    }

    // The host stays in a world that could not be saved on the way out. One that waits for a restart has no use for
    // that save: its own is on disk, and only the partner could have ended the wait.
    private static void PartnerExitRefused(Exception error)
    {
        if (restartPairNode is not { } net || net != NetRef)
        {
            NetRef?.PartnerLeftLoot();
            StorageFailure(error);
            if (NetRef?.PartnerAtTitle == true) TellPartnerInLobby();
            return;
        }
        _log?.Warning("[PAIR] exit save refused in a restart hold: {Reason}", error.GetBaseException().Message);
        EndPairHold(net);
    }

    // The host is in a run that his partner cannot enter again. In Shared Loot he makes no save without him.
    private static void TellPartnerInLobby() => MultiplayerUI.PushSystemMessage(PairMode.Bound is { LootRevision: > 0 }
        ? PairText("Your partner is back in the lobby. Quit to go on together from the last shared save.",
            "Напарник снова в лобби. Выйдите в меню, и вы продолжите вместе с последнего общего сохранения.")
        : PairText("Your partner is back in the lobby. Quit to the menu to go on together.",
            "Напарник снова в лобби. Выйдите в меню, чтобы продолжить вместе."), 12.0, 1.5);

    internal static void PairReturnToTitle()
    {
        if (!PairMode.Enabled) return;
        if (SharedLootRun.CrossingHostExit()) return;
        if (IsInActualRun())
        {
            try
            {
                var pair = PairMode.Current;
                if (pair.Host)
                {
                    if (LeavingRun) return;
                    if (partnerExit is { } previous)
                    {
                        if (previous.SameRun()) return;
                        previous.Cancel();
                    }
                    new PartnerExit(pair, NetRef, () => dc.Main.Class.ME.writeSave()).Start();
                    return;
                }
                PairNativeIO.CaptureDepartingGuest(Game.Class.ME?.user);
            }
            catch (Exception ex) { PartnerExitRefused(ex); return; }
            ForceExitToMainMenu();
        }
        else if (NetRef is { } net)
        {
            ReturnPairToLobby(net);
            if (!IsRestartInFlight(net) && PairMode.Bound?.LoadExitQueued != true && Game.Class.ME is { destroyed:false })
            {
                net.AwaitingReadyHero = false;
                MultiplayerUI.PushSystemMessage(_storageNotice = PartnerLeftAtStart());
                ForceExitToMainMenu();
            }
        }
        else TwinCells.Difficulty.CoopDifficultyHooks.EndRun("pair-title");
    }

    internal static void ReturnPairToLobby(NetNode net)
    {
        PairMode.Bound?.DiscardRestartMoney();
        net.PauseRequestDeadline = 0;
        if (!IsRestartInFlight(net)) net.ManualRestartDepartingWorld = null;
        if (partnerExit is { } exit && (exit.Owner == net || net == NetRef)) exit.Cancel();
        // A restart hold ends with its run. Close its boundary before PairAtTitle opens the lobby's.
        if (restartPairNode == net) ClearPairRestart();
        _leftWorld = null;
        ModEntry.ForgetEndedWorld();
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
        // Closed from here on. No line of the world that is left behind may reach the next one, whatever it says.
        net.ForgetEndedWorld();
        net.ClearRemoteRoomMarkers();
        // The launch has reset the host's own Ready without a word, so the guest still shows it from before the run.
        SetLocalReady(false, sendToRemote: true, refreshMenu: true);
        if (net.IsHost)
        {
            DifficultySession.ReviseOffer();
            PublishLobbyDifficulty(resend: true);
        }
    }
}
