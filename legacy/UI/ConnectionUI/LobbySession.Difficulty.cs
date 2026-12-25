using dc.pr;
using DeadCellsMultiplayerMod.PortableCore;
using TwinCells.Difficulty;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using TwinCells.UI;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    private static bool _hostDifficultyLoaded;
    private static (bool Pair, int Slot)? _offeredContinueSource;
    private static CoopDifficultySession DifficultySession => CoopDifficultyHooks.Session;

    private static DifficultyOptions HostDifficultyOptions()
    {
        if (!_hostDifficultyLoaded)
        {
            _hostDifficultyLoaded = true;
            DifficultySession.TrySelect(MultiplayerSettingsStorage.CoopDifficultyPreference, CoopDifficultyRules.Ordinary);
        }
        var options = DifficultySession.Options;
        if (options.Mode != CoopDifficultyRules.Ordinary && !SharedLootOptionsEnabled &&
            DifficultySession.TrySelect(options.Level, CoopDifficultyRules.Ordinary))
            return DifficultySession.Options;
        return options;
    }

    private static (CoopDifficulty Level, int Mode) ContinueDifficultyOffer(NetNode net)
    {
        if (PairMode.Enabled)
        {
            var head = net.PairPanel.Local;
            if (head is not { HasRun: true })
                return default;
            var saved = ResolveContinueDifficulty(head, reportFallback: false);
            return LobbySession.CanStartLootMode(saved.Mode) || SharedLootOptionsEnabled ? saved : default;
        }
        return HasLocalContinueSaveState(out _) ? ResolveContinueDifficulty(null, reportFallback: false) : default;
    }

    private static (CoopDifficulty Level, int Mode) ResolveContinueDifficulty(PairManifest? head, bool reportFallback)
    {
        bool pair = PairMode.Enabled;
        var source = pair ? DifficultySource.ContinuePair : DifficultySource.ContinueOrdinary;
        var (rawLevel, rawMode) = pair
            ? ((int?)head?.Summary.CoopDifficulty, (int?)head?.Summary.CoopMode)
            : MUser.GetRunOptions();
        var candidate = (CoopDifficulty)rawLevel.GetValueOrDefault();
        var level = CoopDifficultyRules.ResolveLevel(source, candidate);
        if (reportFallback && !CoopDifficultyRules.IsLevel(candidate))
            _log?.Information("[Difficulty] continue source={Source} stored={Stored} fallback={Fallback}", pair ? "pair-head" : "slot", rawLevel, level);
        int mode = rawMode.GetValueOrDefault();
        return (level, pair && CoopDifficultyRules.IsMode(mode) ? mode : CoopDifficultyRules.Ordinary);
    }

    private static void PublishLobbyDifficulty(bool resend = false)
    {
        if (NetRef is not { IsHost: true, IsAlive: true } net)
            return;
        var options = HostDifficultyOptions();
        if (DifficultySession.Run == CoopDifficulty.Unset && !net.PairPlayPending && !net.PairPlaying)
        {
            bool pair = PairMode.Enabled;
            var source = (pair, pair ? 0 : ResolveSaveSlotNumber(null));
            var saved = ContinueDifficultyOffer(net);
            bool changedProfile = DifficultySession.TrySetContinue(saved.Level, saved.Mode);
            bool changedSource = _offeredContinueSource is { } previous && previous != source;
            _offeredContinueSource = source;
            if (changedSource)
            {
                if (!changedProfile)
                    DifficultySession.ReviseOffer();
                lock (Sync)
                {
                    _pendingNewCoopWorldIdAssigned = false;
                    InvalidateGeneratePayloadCacheLocked();
                }
            }
            if (changedProfile || changedSource)
            {
                options = DifficultySession.Options;
                resend = true;
            }
        }
        if (!resend || !net.HasRemote)
            return;
        if (PairMode.Enabled)
            net.SendDifficultyOptions(options);
        else
            SendLaunchModeToRemote(options);
    }

    private static bool IsSelectedHostLaunch(PendingLaunchAction action, bool custom)
    {
        var intent = RunLaunchCoordinator.GetPendingLaunchIntent();
        return intent.Action == action && intent.Custom == custom;
    }

    // The first click on a different action offers it to the lobby. World identity
    // and saves are prepared only after the current seats have pressed Ready.
    private static bool PrepareHostDifficultyLaunch(PendingLaunchAction action, bool custom, bool streamEnabled)
    {
        if (NetRef is not { IsHost: true, IsAlive: true } net)
            return true;
        if (!PairMode.Enabled)
        {
            bool changed = !IsSelectedHostLaunch(action, custom);
            if (changed)
            {
                if (!CanChangeDifficulty())
                    return false;
                lock (Sync)
                {
                    RunLaunchCoordinator.SetPendingLaunchIntent(action, custom, streamEnabled);
                    _pendingNewCoopWorldIdAssigned = false;
                    InvalidateGeneratePayloadCacheLocked();
                }
                DifficultySession.ReviseOffer();
            }
            PublishLobbyDifficulty(resend: changed);
            if (changed)
                RequestLobbyMenuRefresh();
        }
        return CanLaunchHostDifficulty(net, action);
    }

    private static bool CanLaunchHostDifficulty(NetNode net, PendingLaunchAction action, bool needsConsent = true)
    {
        var options = HostDifficultyOptions();
        bool resume = action == PendingLaunchAction.LoadSave;
        bool matchesProfile = resume
            ? CoopDifficultyRules.IsLevel(options.ContinueLevel)
            : DifficultySession.Run == CoopDifficulty.Unset ||
                (DifficultySession.Run == options.Level && DifficultySession.RunMode == options.Mode);
        bool matchesAction = PairMode.Enabled
            ? IsInActualRun() || net.CurrentPairLink?.Worker?.Current?.MatchesPlay(resume, options.Revision) == true
            : RunLaunchCoordinator.GetPendingLaunchIntent().Action == action;
        return net.PairWorldOpen && matchesAction &&
            matchesProfile && LobbySession.CanStartLootMode(options.ModeFor(resume)) &&
            (!needsConsent || net.HasDifficultyConsent(options.Revision));
    }

    private static bool CanCommitHostDifficulty(NetNode net, int seed, int sequence, string launchKind)
    {
        var committed = RunLaunchCoordinator.GetCurrentHostDescriptor();
        // A replay of this descriptor, or an in-run Boss Rush transition, uses the
        // already accepted run. A different lobby launch needs current consent.
        return (committed != null && net.PairWorldOpen &&
                ((committed.Sequence == sequence && committed.RunSeed == seed && committed.LaunchKind == launchKind) ||
                 (IsInActualRun() && GameDataSync.IsBossRushLaunchKind(launchKind)))) ||
            CanLaunchHostDifficulty(net, PendingLaunchAction.NewGame);
    }

    internal static void NotifyPairLobbyChanged(NetNode net)
    {
        if (net.IsHost && !net.PairPlaying)
            MainThreadPump.EnqueueMainThreadCoalesced("ui:pair-options", () =>
            {
                if (ReferenceEquals(NetRef, net))
                    PublishLobbyDifficulty();
            });
        RequestLobbyMenuRefresh();
    }

    internal static void NotifyDifficultyOptionsChanged(NetNode net)
    {
        if (!ReferenceEquals(NetRef, net) || IsInActualRun())
            return;
        SetLocalReady(false, sendToRemote: true, refreshMenu: true);
    }

    private static bool CanChangeDifficulty() =>
        NetRef is { IsHost: true, IsAlive: true, PairPlayPending: false, PairPlaying: false } &&
        DifficultySession.Run == CoopDifficulty.Unset && !IsInActualRun() &&
        !_continueLaunchInProgress && restartPairNode == null &&
        RunLaunchCoordinator.GetSessionSnapshot().Phase is not (PortableCore.CoopSessionPhase.LaunchCommitted or
            PortableCore.CoopSessionPhase.LoadingLevel or PortableCore.CoopSessionPhase.TransitionCommitted);

    private static void CycleLobbyDifficulty(TitleScreen screen)
    {
        if (!CanChangeDifficulty())
            return;
        var options = HostDifficultyOptions();
        var next = CoopDifficultyRules.Next(options.Level);
        if (!DifficultySession.TrySelect(next, options.Mode))
            return;
        try { MultiplayerSettingsStorage.CoopDifficultyPreference = next; }
        catch (Exception ex) { _log?.Warning("[Difficulty] Could not save host preference: {Message}", ex.Message); }
        PublishLobbyDifficulty(resend: true);
        ShowHostStatusMenu(screen);
    }

    private static void DrawHostDifficulty(TitleScreen screen, bool pair, PairManifest? head = null)
    {
        bool ru = GameLanguage.IsRussian();
        var options = HostDifficultyOptions();
        var active = DifficultySession.Run;
        var level = !pair && CoopDifficultyRules.IsLevel(active) ? active : options.Level;
        bool enabled = CanChangeDifficulty();
        // The hint is one line, so the button says one more thing: the one that matters most now.
        string more = LobbyText.DifficultyText("diffScope", ru);
        if (pair ? head?.HasRun == true : options.ContinueLevel != CoopDifficulty.Unset)
        {
            string saved = pair
                ? LobbyText.DifficultyName((CoopDifficulty)head!.Summary.CoopDifficulty, ru)
                : LobbyText.DifficultyName(options.ContinueLevel, ru);
            var savedHelp = LobbyText.DifficultyText("diffContinue", ru, saved);
            if (pair)
                PairInfo(savedHelp, 0xE0E0E0);
            else more = savedHelp;
        }
        if (!MultiplayerSettingsStorage.EnableMobsSync)
            more = LobbyText.DifficultyText("diffSyncOff", ru);
        string help = (enabled
            ? LobbyText.DifficultyText("diffHelp", ru, CoopDifficultyRules.Hp(level), CoopDifficultyRules.Damage(level))
            : LobbyText.DifficultyText("diffLocked", ru) + ".") + " " + more;
        UiButton(LobbyText.DifficultyText(pair ? "diffNew" : "difficulty", ru, LobbyText.DifficultyName(level, ru)),
            () => CycleLobbyDifficulty(screen), help, enabled);
    }

    private static int DrawClientDifficulty(bool pair)
    {
        var net = NetRef;
        var options = net?.RemoteDifficultyOptions;
        bool ru = GameLanguage.IsRussian();
        bool continuing = !pair && RunLaunchCoordinator.GetPendingLaunchIntent().Action == PendingLaunchAction.LoadSave;
        var level = options is { } offered
            ? continuing && offered.ContinueLevel != CoopDifficulty.Unset ? offered.ContinueLevel : offered.Level
            : CoopDifficulty.Unset;
        if (options is { } offer)
        {
            if (pair)
            {
                PairInfo(PairText("New run: ", "Новый забег: ", "Nueva partida: ") + PairProfile(offer.Mode, level, ru), 0xE0E0E0);
                PairInfo(PairText("Continue offer: ", "Предложено для продолжения: ", "Al continuar: ") +
                    (CoopDifficultyRules.IsLevel(offer.ContinueLevel)
                        ? PairProfile(offer.ContinueMode, offer.ContinueLevel, ru)
                        : PairText("Unavailable", "Недоступно", "No disponible")), 0xE0E0E0);
            }
            else UiInfo(LobbyText.DifficultyText("difficulty", ru, LobbyText.DifficultyName(level, ru)), 0xE0E0E0);
            // After a refused load Ready is off for good, and the storage notice says to reconnect. Any other save notice has its
            // own line and leaves room for this one.
            if (net!.DifficultyNoticeRevision == offer.Revision && (!pair || TwinCells.Pairs.PairMode.Bound?.NativeLoadFailed != true))
            {
                if (pair)
                    PairInfo(PairText("The host changed the run options. Press Ready again.",
                        "Хост изменил параметры забега. Нажмите «Готов» ещё раз.",
                        "El anfitrión cambió las opciones. Pulsa Listo otra vez."), 0xFFD080);
                else UiInfo(LobbyText.DifficultyText("diffChanged", ru, LobbyText.DifficultyName(level, ru)), 0xFFD080);
            }
        }
        else if (pair && net?.RefusedSharedLootOffer is { } refused)
        {
            // M2 BETA1 B4: Shared Loot is off on this PC. The host's offer cannot be acknowledged (Ready stays disabled and
            // its hint names the switch); show what the host offered and which part is refused. Short: the longest line
            // ("Предложено для продолжения: Общая добыча · выключена", 52 chars) stays within the shipped pair lines.
            string off = LobbyText.LootName((int)LootMode.SharedLoot, ru) + " · " + PairText("off", "выключена", "desactivado");
            PairInfo(PairText("New run: ", "Новый забег: ", "Nueva partida: ") + (refused.Mode != CoopDifficultyRules.Ordinary
                ? off : PairProfile(refused.Mode, refused.Level, ru)), 0xFFD080);
            PairInfo(PairText("Continue offer: ", "Предложено для продолжения: ", "Al continuar: ") +
                (!CoopDifficultyRules.IsLevel(refused.ContinueLevel) ? PairText("Unavailable", "Недоступно", "No disponible")
                    : refused.ContinueMode != CoopDifficultyRules.Ordinary ? off
                    : PairProfile(refused.ContinueMode, refused.ContinueLevel, ru)), 0xFFD080);
        }
        else
            UiInfo(LobbyText.DifficultyText("diffClient", ru), 0xE0E0E0);
        return options?.Revision ?? 0;
    }

    private static string PairProfile(int mode, CoopDifficulty level, bool ru) =>
        LobbyText.LootName(mode, ru) + " · " + LobbyText.DifficultyName(level, ru);
}
