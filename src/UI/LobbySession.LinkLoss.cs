// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using dc.pr;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

// What a player reads when a connection fails or ends, and what an invite does in the middle of a run. Main thread only.
internal static partial class LobbySession
{
    internal enum JoinFailure { NoAnswer, Unreachable, SameAccount, Handshake, NoSteam }

    private static (string Title, string Detail) JoinFailureText(JoinFailure failure, string? address) => failure switch
    {
        JoinFailure.Unreachable => (
            PairText($"Could not connect to {address}.", $"Не удалось подключиться к {address}."),
            PairText("Check the address and port. The host may need to allow Dead Cells in the firewall.",
                "Проверьте адрес и порт. Хосту может понадобиться разрешить Dead Cells в брандмауэре.")),
        JoinFailure.SameAccount => (
            PairText("Both PCs use the same Steam account.", "На обоих ПК один и тот же аккаунт Steam."),
            PairText("Use two Steam accounts, or play over LAN.", "Нужны два аккаунта Steam. Или играйте по локальной сети.")),
        JoinFailure.NoSteam => (
            PairText("Steam is not ready.", "Steam не готов."),
            PairText("Check that Steam is running and online, then try again.", "Проверьте, что Steam запущен и в сети, и попробуйте ещё раз.")),
        JoinFailure.Handshake => (
            PairText("The host answered, but the join did not finish.", "Хост ответил, но подключение не завершилось."),
            PairText("Try again in a moment.", "Попробуйте ещё раз чуть позже.")),
        _ => (
            PairText("The host did not answer.", "Хост не ответил."),
            PairText("Check that the host is still in the game and online, then try again.",
                "Проверьте, что хост всё ещё в игре и в сети, и попробуйте ещё раз."))
    };

    // The resolver's own text stays in the log. It is written for the log.
    private static string InviteFailureText(string? error)
    {
        bool Has(string part) => error?.Contains(part, StringComparison.OrdinalIgnoreCase) == true;
        if (Has("own Steam lobby")) return PairText("This is your own lobby.", "Это ваше собственное лобби.");
        if (Has("code does not exist") || Has("Clipboard") || Has("code is invalid"))
            return PairText("There is no lobby with this code. Copy the code again and retry.",
                "Лобби с таким кодом нет. Скопируйте код ещё раз и повторите попытку.");
        if (Has("host data is unavailable") || Has("data request failed") || Has("callback timeout") || Has("lobby id is invalid"))
            return PairText("The lobby is closed, or the host has left. Ask for a new invite.",
                "Лобби закрыто, или хост вышел. Попросите новое приглашение.");
        if (Has("API init failed") || Has("app restart"))
            return PairText("Steam is not ready. Check that Steam is running and online.",
                "Steam не готов. Проверьте, что Steam запущен и в сети.");
        return PairText("Could not open this lobby. Check Steam and try again.",
            "Не удалось открыть это лобби. Проверьте Steam и попробуйте ещё раз.");
    }

    // There is no HUD on the join page. The hint stays behind the Steam overlay until the player goes back.
    private static void ShowSteamFriendsHint(TitleScreen screen)
    {
        var suppressed = _suppressAutoButton;
        _suppressAutoButton = true;
        try
        {
            screen.clearMenu();
            UiBegin();
            UiInfo(Localize("Choose a friend playing this mod, then select Join Game"), 0xF7FC65);
            UiButton(Localize("Back"), () => ShowJoinTransportMenu(screen), Localize("Return to join menu"));
            UiCommit();
        }
        catch (Exception ex) { _log?.Warning("[NetMod] Failed to show the Steam friends hint: {Message}", ex.Message); }
        finally { _suppressAutoButton = suppressed; }
    }

    private static string? _lobbyLine; // until somebody joins, a run starts or the session ends

    // A new session resets the run flag, so inside a session it is reliable. The native Game can be away for a moment
    // between two worlds.
    private static bool SessionHasHud() => IsInActualRun() || InWorld();

    // One line for a player who stays in the session: on the HUD in a run, on the lobby page outside of one.
    private static void TellLobby(string text)
    {
        if (SessionHasHud())
        {
            MultiplayerUI.PushSystemMessage(text);
            return;
        }
        _lobbyLine = text;
        RequestLobbyMenuRefresh();
    }

    private static void DrawLobbyLine()
    {
        if (_lobbyLine != null) PairInfo(_lobbyLine, 0xFFD080);
    }

    // The run flag is late in a first load and outlives a solo run at the title. The native Game is the world itself.
    // An invite that started the game arrives before the first title, with no world at all.
    private static bool InWorld()
    {
        lock (Sync)
            if (ClientLoadingLocked()) return true;
        // The host has closed the title and its first Game is on the way.
        if (CurrentRole == NetRole.Host && RunLaunchCoordinator.GetSessionSnapshot().Phase is PortableCore.CoopSessionPhase.LaunchCommitted
            or PortableCore.CoopSessionPhase.LoadingLevel or PortableCore.CoopSessionPhase.TransitionCommitted) return true;
        try { return Game.Class.ME is { destroyed: false }; }
        catch { return IsInActualRun(); }
    }

    private const int InviteConfirmMs = 20_000, KeptInviteMs = 5 * 60_000;
    private static ulong _inviteConfirmLobby;
    private static long _inviteConfirmUntil;
    internal static long _pendingOverlayJoinUntil;

    private static bool _inviteLeaves; // the player has confirmed the kept invite and leaves when this scene is over

    // True: the invite was answered here. One click in the Steam overlay must not end a run, so the player has to accept
    // the same invite again within 20 s.
    private static bool AnswerInviteInWorld(ulong lobbyId)
    {
        if (!InWorld()) return false;
        if (lobbyId == _steamLobbyId && NetRef is { IsAlive: true })
        {
            MultiplayerUI.PushSystemMessage(PairText("You are already in this game.", "Вы уже в этой игре."), 6.0, 1.5);
            return true;
        }
        if (_inviteLeaves && lobbyId == _pendingOverlayJoinLobbyId)
        {
            TellInviteWaits();
            return true;
        }
        long now = Environment.TickCount64;
        bool loading;
        lock (Sync) loading = ClientLoadingLocked();
        if (loading || IsRestartInFlight(NetRef) || lobbyId != _inviteConfirmLobby || now > _inviteConfirmUntil)
        {
            _inviteConfirmLobby = lobbyId;
            _inviteConfirmUntil = now + InviteConfirmMs;
            _log?.Information("[NetMod][Steam] Invite in a run needs a second accept (lobbyId={LobbyId})", lobbyId);
            MultiplayerUI.PushSystemMessage(PairText(
                "Accept the invite again within 20 seconds to leave this run and join.",
                "Примите приглашение ещё раз в течение 20 секунд, чтобы выйти из забега и подключиться."), 12.0, 1.5);
            return true;
        }
        _inviteConfirmLobby = 0;
        _pendingOverlayJoinLobbyId = lobbyId;
        _inviteLeaves = true;
        if (!LeaveForInvite()) TellInviteWaits();
        return true;
    }

    private static void TellInviteWaits() => MultiplayerUI.PushSystemMessage(PairText(
        "You leave after this scene and join the invited game.",
        "Вы выйдете после этой сцены и подключитесь к приглашению."), 8.0, 1.5);

    // The pause menu leaves a run the same way, and no scene, dialog or popup can be open behind it: native code would save
    // nothing (SceneHolds). Nor can the choice of a scroll. The title ends the session, tells the partner and picks the invite up.
    private static bool LeaveForInvite()
    {
        if (_pendingOverlayJoinLobbyId is not { } lobbyId) { _inviteLeaves = false; return true; } // a title was faster
        _pendingOverlayJoinUntil = Environment.TickCount64 + KeptInviteMs; // counts from the moment the player leaves
        bool loading;
        lock (Sync) loading = ClientLoadingLocked();
        if (loading || SceneHolds(Game.Class.ME) || TwinCells.UI.WorldWindows.Choosing) return false;
        _inviteLeaves = false;
        _log?.Information("[NetMod][Steam] Leaving the run for an accepted invite (lobbyId={LobbyId})", lobbyId);
        try { dc.Main.Class.ME?.writeSave(); }
        catch (Exception ex) { _log?.Warning("[NetMod][Steam] Save before the invite failed: {Message}", ex.Message); }
        ForceExitToMainMenu();
        return true;
    }

    // The scene was the ending of the run. The launch of the next run is replaced by the way to the title.
    private static bool TakeWaitingInvite()
    {
        bool leaves = _inviteLeaves && _pendingOverlayJoinLobbyId != null;
        _inviteLeaves = false;
        return leaves;
    }

    // The way out for an accepted invite was held with a hint (SharedLootRun.HoldQuit). For 20 s the same invite or the pause
    // menu goes on with it. After that the player has changed his mind, and no later title may join it.
    internal static void KeepInviteForNextQuit()
    {
        if (_pendingOverlayJoinLobbyId is not { } lobbyId) return;
        _inviteConfirmLobby = lobbyId;
        _inviteConfirmUntil = _pendingOverlayJoinUntil = Environment.TickCount64 + InviteConfirmMs;
    }

    // The fallback process that held the Steam lobby has ended, or Steam has closed the lobby of that process.
    internal static void NotifySteamHostLost()
    {
        _log?.Warning("[NetMod][Steam] The Steam lobby is closed; nobody can join this session any more");
        bool partner = NetRef is { IsAlive: true, HasRemote: true };
        if (partner || SessionHasHud())
        {
            // Friends must not see a lobby that is gone.
            if (NetRef is { IsAlive: true } net) net.TryClearSteamRichPresence();
            if (NetRef is { } closed) closed.LobbyClosed = true;
            _steamLobbyId = 0UL;
            _steamLobbyCode = string.Empty;
            ConnectionUI.NotifyConnectionsChanged();
            TellLobby(partner
                ? PairText("The Steam lobby closed. If your partner leaves, host again from the menu.",
                    "Лобби Steam закрылось. Если напарник выйдет, создайте лобби заново из меню.")
                : PairText("The Steam lobby closed. Your run goes on. To play together, host again from the menu.",
                    "Лобби Steam закрылось. Забег продолжается. Чтобы играть вдвоём, создайте лобби заново из меню."));
            return;
        }
        StopNetworkFromMenu();
        _menuSelection = NetRole.None;
        // The save chooser can be open over the page, and the title of a run that has just ended is not there yet.
        QueueRefusal(new RefusalNotice(false, PairText("The Steam lobby closed.", "Лобби Steam закрылось."),
            PairText("Steam stopped answering. Host the lobby again.", "Steam перестал отвечать. Создайте лобби заново."), "") { Hosted = true });
    }

    // The host is on a lobby page whose lobby is gone, and nobody is left in the session to take the free seat. The page would
    // wait for ever. He comes there when his partner leaves, and at the end of a pair run that went on without a lobby.
    private static bool EndClosedLobby()
    {
        if (NetRef is not { IsHost: true, LobbyClosed: true, HasRemote: false } || SessionHasHud()) return false;
        NotifySteamHostLost();
        return true;
    }

    private static SteamConnect.MenuLobby? _newLobby;
    private static NetNode? _newLobbyOwner;
    private static long _newLobbyRetryAt;

    // Steam closes the lobby of a host whose Steam client was offline for a while. The session and the run are still
    // there, so only the lobby is made again. TickMenu calls this every frame; without a lost lobby it is two reads.
    private static void ReplaceLostSteamLobby()
    {
        var net = NetRef;
        if (_newLobby is not { } pending)
        {
            if (net?.SteamLobbyLost != true || Environment.TickCount64 < _newLobbyRetryAt) return;
            if (net.HostLobbyResult is not { } old) return;
            pending = new SteamConnect.MenuLobby();
            if (pending.Begin(old.HostPort, old.HostIp, old.Visibility, out var refused))
            {
                _newLobby = pending;
                _newLobbyOwner = net;
                return;
            }
            pending.Abandon();
            _newLobbyRetryAt = Environment.TickCount64 + 30_000;
            _log?.Warning("[NetMod][Steam] Could not reopen the Steam lobby: {Error}", refused);
            return;
        }
        bool current = ReferenceEquals(net, _newLobbyOwner) && net is { IsAlive: true };
        if (current && pending.Waiting) return;
        _newLobby = null;
        _newLobbyOwner = null;
        SteamConnect.HostLobbyResult? lobby = null;
        string error = "the session ended";
        if (!current || net!.HostLobbyResult is not { } lost ||
            !pending.Configure(lost.HostPort, lost.HostIp, lost.Visibility, out lobby, out error))
        {
            pending.Abandon();
            if (!current) return;
            _newLobbyRetryAt = Environment.TickCount64 + 30_000;
            _log?.Warning("[NetMod][Steam] Could not reopen the Steam lobby: {Error}", error);
            return;
        }
        net.ReplaceSteamLobby(lobby);
        _steamLobbyId = lobby.LobbyId;
        _steamLobbyCode = SteamConnect.BuildLobbyCodeFromLobbyId(lobby.LobbyId);
        net.TrySetSteamHostRichPresence(lobby.LobbyId);
        _ = Task.Run(() => SteamConnect.LeaveLobby(lost.LobbyId));
        ConnectionUI.NotifyConnectionsChanged();
        _log?.Information("[NetMod][Steam] Steam had closed the lobby; opened a new one: old={Old} new={New}", lost.LobbyId, lobby.LobbyId);
        TellLobby(PairText("Steam had closed the lobby. A new one is open, friends can join again.",
            "Steam закрыл лобби. Открыто новое, друзья снова могут подключиться."));
    }
}
