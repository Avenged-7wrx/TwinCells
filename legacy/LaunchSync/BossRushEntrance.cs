using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    private const string BossRushStart = "BossRushHUB";

    // Main thread, guest only. His own Main.launchGame, held until the host's first Boss Rush level is here.
    // The native call builds a Game whose first level loads inside its constructor and cannot wait.
    private sealed record RushEntrance(GameDataSync.LevelPairWait Wait, NetNode Net, IntPtr World, Action Launch, bool Free)
    {
        internal readonly (int Run, long Admission, long Restart) Scope = Net.LevelPairScope;
        internal bool Cancelled;
    }
    private static RushEntrance? _rushEntrance;

    internal static IntPtr UnusedBossRushWorld;
    internal static int BossRushExitRun;
    internal static bool GuestChoosingBosses;
    private static bool _bossListClosed;

    // The guest's own selector or its scene can hide the HUD. Deliver once when he can see it.
    internal static void FinishBossSelector()
    {
        GuestChoosingBosses = false;
        if (!_bossListClosed) return;
        _bossListClosed = false;
        TellLobby(PairText("The host closed the boss list. Press the door again.",
            "Хост закрыл список боссов. Нажмите на дверь ещё раз.",
            "El anfitrión cerró la lista de jefes. Vuelve a activar la puerta."));
    }

    private static GameDataSync.LevelPairWait WaitForHub(NetNode net, int sequence, bool custom)
    {
        GameDataSync.FenceBossRush(net);
        var wait = new GameDataSync.LevelPairWait(net, BossRushStart, Environment.TickCount64, sequence);
        if (custom) wait.Deadline = long.MaxValue;
        return wait;
    }

    private static void EnterBossRush(NetNode net, bool custom, Action launch)
    {
        _rushEntrance = null;
        if (dc.pr.Game.Class.ME is not { } game) return;
        UnusedBossRushWorld = IntPtr.Zero;
        var applied = BossRushExitRun;
        BossRushExitRun = 0;
        if (RunLaunchCoordinator.GetCurrentRemoteDescriptor() is not { BossRush: true } rush ||
            rush.Sequence != applied || rush.Sequence <= _consumedRemoteSeedSequence || !net.IsLiveClientOwner() || net.RestartPending)
        {
            LeaveBossRushDoor(game);
            FinishBossSelector();
            return;
        }
        GuestChoosingBosses = _bossListClosed = false;
        _rushEntrance = new(WaitForHub(net, rush.Sequence, custom), net, game.HashlinkPointer, launch, custom);
        TickBossRushEntrance();
        if (!custom || _rushEntrance == null) return;
        LeaveBossRushDoor(game);
        MultiplayerUI.PushSystemMessage(PairText("Waiting for the host to choose the bosses.",
            "Ждём, пока хост выберет боссов.", "Esperando a que el anfitrión elija los jefes."));
    }

    private static void TickBossRushEntrance()
    {
        if (_rushEntrance is not { } held) return;
        var game = dc.pr.Game.Class.ME;
        bool here = game is { destroyed: false } && game.HashlinkPointer == held.World;
        var net = held.Net;
        var scope = net.LevelPairScope;
        var status = GameDataSync.PairStatus.Cancelled;
        if (here && !held.Cancelled && net.IsLiveClientOwner() && !net.RestartPending &&
            scope.Admission == held.Scope.Admission && scope.Restart == held.Scope.Restart &&
            RunLaunchCoordinator.GetCurrentRemoteDescriptor() is { BossRush: true } rush &&
            rush.Sequence >= held.Wait.Sequence && rush.Sequence > _consumedRemoteSeedSequence)
        {
            // The reader can frame a renewal after this frame's drain. RUNEXEC can be another frame later.
            // Keep the original continuation and its door type through both gaps. Never poll an older pair.
            var now = Environment.TickCount64;
            if (scope.Run <= rush.Sequence && HasPendingRemoteBossRushLaunch())
            {
                if (rush.Sequence != held.Wait.Sequence)
                    _rushEntrance = held = held with { Wait = WaitForHub(net, rush.Sequence, held.Free) };
                status = held.Wait.Poll(now);
            }
            if (status == GameDataSync.PairStatus.Cancelled && net.LevelPairScope.Run >= held.Wait.Sequence)
                status = now < held.Wait.Deadline ? GameDataSync.PairStatus.Waiting : GameDataSync.PairStatus.Expired;
        }
        if (status == GameDataSync.PairStatus.Waiting)
        {
            // As in the scene before it: no steps and no pause menu.
            if (!held.Free) game!.hero?.lockControlsS(0.25);
            Mobs.MobsSynchronization.MobsSynchronization.PrepareWhileWaiting();
            return;
        }
        _rushEntrance = null;
        if (status == GameDataSync.PairStatus.Ready) held.Launch();
        else if (status == GameDataSync.PairStatus.Expired) GameDataSync.AbortMissingLevelPair(held.Net, BossRushStart);
        else if (here && !held.Free) LeaveBossRushDoor(game!);
    }

    // UseBRDoor #16696 ends with an invisible hero, no HUD and no music. The launch behind it replaces all three.
    private static void LeaveBossRushDoor(dc.pr.Game game)
    {
        if (game.hero is { destroyed: false } hero)
        {
            hero.spr?.get_anim()?.stopWithStateAnims();
            hero.set_sprAlpha(1);
            hero.unlockControls();
        }
        game.hud?.show(null);
        game.curLevel?.playMusic();
        ModEntry.FinishRemoteKingLevelTransition();
    }

    internal enum HostMode { Run, BossRush, Training, Daily, Other }

    // Nobody joins a host in one of these modes. His session goes on.
    internal static void LeaveHostMode(HostMode mode)
    {
        _log?.Information("[NetMod][RunLaunch] Leaving the session: a guest cannot join the host's mode {Mode}", mode);
        LeaveClientLobby(mode switch
        {
            HostMode.BossRush => PairText("Your partner is in Boss Rush.", "Напарник сейчас в Boss Rush.", "Tu compañero está en Boss Rush."),
            HostMode.Training => PairText("Your partner is in training.", "Напарник сейчас на тренировке.", "Tu compañero está entrenando."),
            HostMode.Daily => PairText("Your partner is playing the Daily Challenge.", "Напарник сейчас проходит ежедневное испытание.",
                "Tu compañero está jugando el desafío diario."),
            _ => PairText("Your partner is in another mode.", "Напарник сейчас в другом режиме.", "Tu compañero está en otro modo.")
        }, mode == HostMode.Other
            ? PairText("Join again from the menu.", "Присоединитесь снова из меню.", "Únete de nuevo desde el menú.")
            : PairText("Join again when they are back.", "Присоединитесь снова, когда он вернётся.", "Únete de nuevo cuando vuelva."));
    }

    // The lobby is about to start this launch, but it starts ordinary runs only. The host is still at the door or loading:
    // of a host who plays, his world decides (CoopSyncFixes.ModeOf).
    private static bool LobbyFacesBossRushLocked(NetNode? net) => net != null && _pendingAutoStart && !InWorld() &&
        RunLaunchCoordinator.GetCurrentRemoteDescriptor() is { BossRush: true } && !CoopSyncFixes.WaitsForHostWorld(net);

    // A guest who joins again at once would only be refused while his partner plays the rush.
    internal static string LevelSyncFailed() => RunLaunchCoordinator.GetCurrentRemoteDescriptor() is { BossRush: true }
        ? PairText("Boss Rush did not synchronize. Join again when your partner is back from it.",
            "Boss Rush не синхронизировался. Присоединитесь снова, когда напарник вернётся из него.",
            "Boss Rush no se sincronizó. Únete de nuevo cuando tu compañero vuelva.")
        : Localize("Level failed to synchronize with the host. Return to the menu and rejoin.");
}
