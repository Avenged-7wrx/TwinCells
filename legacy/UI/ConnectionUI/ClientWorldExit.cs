using dc;
using dc.pr;
using HaxeProxy.Runtime;
using Hashlink.Virtuals;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    private static NetNode? _clientNativeLaunch;
    private static TwinCells.Pairs.PairSession? _pairNativeLaunch;
    private static PendingClientLoad? _pendingClientLoad;
    private static bool _forcedExit; // the mod leaves, not the player

    private static bool ClientLoadingLocked() =>
        _clientLaunchPhase is ClientLaunchPhase.Starting or ClientLaunchPhase.RestartPending ||
        _continueLaunchInProgress || (_pendingClientLoad is { } load && ReferenceEquals(load.Owner, NetRef));

    // startNewGame closes the title before its tween invokes Main.launchGame. The callback
    // belongs to that client even if another title or lobby is already open when it fires.
    private static void OnClientTitleClose(Hook_TitleScreen.orig_close orig, TitleScreen screen, HlAction next)
    {
        var owner = NetRef;
        if (next != null && owner is { IsHost: false } && _clientLaunchPhase == ClientLaunchPhase.Starting)
        {
            var launch = next;
            next = () =>
            {
                if (!owner.IsLiveClientOwner()) return;
                try { launch(); }
                catch (Exception ex)
                {
                    (_log ?? Serilog.Log.Logger).Error(ex, "[NetMod][RunLaunch] Deferred client launch failed");
                    FailClientAutoStart(owner);
                }
            };
        }
        orig(screen, next);
    }

    // BEGIN overtook this door's fade. User.newGame skipped construction, so #5644 can
    // return null or the retired Game. Neither is the result of the common restart.
    internal static void SkipBossRushFactory(NetNode owner)
    {
        if (_pendingClientLoad is { Creating: true } load && load.Owner == owner)
            load.SkippedBossRush = true;
    }

    // #8397 clears curProcess before #8398 installs the destination on the next frame.
    // A completed fade with a process still present was cancelled without #8397.
    private sealed class PendingClientLoad(NetNode owner, HlFunc<dc.libs.Process> destination)
    {
        internal readonly NetNode Owner = owner;
        internal dc.libs.misc.Tween? Fade;
        private readonly bool solo = SoloHost(owner);
        internal HlFunc<dc.libs.Process> Destination = destination;
        internal bool Creating, ReturnAfterCreation, SkippedBossRush;
        internal dc.libs.Process Create()
        {
            Creating = true;
            var previous = Game.Class?.ME;
            try
            {
                var process = Destination();
                if (SkippedBossRush) return null!; // #8398:18. AdvanceRestart can launch inline via #5648:56.
                if (process is Game candidate && TwinCells.UI.WorldScenes.RejectIncomplete(previous, candidate))
                    throw new InvalidOperationException("The native factory returned an incomplete Game.");
                if (process == null)
                {
                    TwinCells.UI.WorldScenes.AbandonNewGame(previous);
                    if (Owner.RestartPending) FailNativeRestart(Owner, "native-launch");
                }
                // A failed User.newGame can leave a Game without a curLevel. #686 reads
                // curLevel unconditionally, before the next TickMenu can take us out.
                if (process is Game game)
                {
                    bool failed;
                    lock (Owner.RestartSync)
                        failed = Owner.RestartPending && (Owner.HostRestartFailure != null ||
                            Owner.Restart.Phase == TwinCells.Restart.RestartPhase.Failed);
                    if (failed)
                    {
                        TwinCells.UI.WorldScenes.AbandonNewGame(previous);
                        return null!; // #8398:18. ExitRestart owns the message and the only title.
                    }
                    if (ReturnAfterCreation) game.paused = true;
                }
                return process!;
            }
            catch (Exception ex)
            {
                (_log ?? Serilog.Log.Logger).Error(ex, "[NetMod][Restart] Native world factory failed");
                TwinCells.UI.WorldScenes.AbandonNewGame(previous);
                if (!ReturnAfterCreation && (solo || !Owner.RestartPending &&
                    (!Owner.IsHost || !ReferenceEquals(NetRef, Owner)))) throw;
                if (Owner.RestartPending) FailNativeRestart(Owner, "native-launch");
                else if (!ReturnAfterCreation) ExitRestart(Owner, 0, "launch", "native-launch");
                // #8398 op18 explicitly accepts null. ExitRestart (or the already queued
                // return below) owns the only title factory and the notice.
                return null!;
            }
            finally
            {
                if (ReferenceEquals(_pendingClientLoad, this)) _pendingClientLoad = null;
                // A level-generation wait can pump disconnect inside getGame. Let native code
                // install its result before Boot starts the return transition.
                if (ReturnAfterCreation)
                    MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:exit-departed-load", () =>
                    {
                        if (ClosingClientWorld && NetRef == null) ForceExitToMainMenu();
                    });
            }
        }
    }

    private static void OnClientLaunchTransition(Hook_Main.orig_transition orig, Main main, int? color,
        HlFunc<dc.libs.Process> next, Ref<bool> dispose, double? duration, virtual_bossRuneActivated_gameTimeS_level_ data)
    {
        // Save + title occurs in one Boot update. Do not retain native arguments
        // across frames. Boot will create its own title transition on release.
        if (_pairNativeLaunch == null && _clientNativeLaunch == null)
        {
            // The pause menu stays open when a scene starts behind it. The game then puts the save of a quit off and leaves
            // all the same, so neither the cut nor the hero of this player would be taken.
            bool putOff = !_forcedExit && main?.waitToSave == true;
            if (TwinCells.Modes.SharedLoot.SharedLootRun.HoldDeparture(ModEntry.BootFrame, putOff) ||
                putOff && HoldOrdinaryQuit(main!))
            {
                ResumePauseMenu(playMusic:false);
                return;
            }
            if (putOff) TwinCells.Pairs.PairNativeIO.KeepDepartingGuest();
            TwinCells.Pairs.PairNativeIO.StoreDeparture();
        }
        if (_forcedExit)
        {
            // A held quit still needs game frames. Only stop a world we are actually leaving.
            if (main?.curProcess is Game { destroyed: false } world)
            {
                world.paused = true;
                TwinCells.UI.WorldScenes.Retire(world);
            }
            // Only the one-frame factory handoff needs redirecting. With a current
            // process, Boot must always get its own fade, even after #2901.
            if (ClosingClientWorld && _pendingClientLoad is { } departing && main?.curProcess == null)
            {
                departing.Destination = next;
                return;
            }
        }
        // A refused pair load returns to its lobby. Never retry using a manual slot.
        if (_pairNativeLaunch is { } pair)
        {
            var destination = next;
            var node = NetRef;
            next = () => {
                if (ReferenceEquals(pair,TwinCells.Pairs.PairMode.Bound))
                {
                    try { if (!pair.NativeLoadFailed && destination() is { } world && !pair.NativeLoadFailed) return world; }
                    catch(Exception ex)
                    {
                        (_log ?? Serilog.Log.Logger).Error(ex, "[NetMod][Restart] Pair factory failed");
                        pair.NativeLoadFailed=true;
                        StorageFailure(ex,true);
                    }
                    ClearContinueLaunchGuard();
                    if (node != null && node==NetRef)
                    {
                        if (node.RestartPending)
                        {
                            FailNativeRestart(node,"native-launch");
                            return null!;
                        }
                        ReturnPairToLobby(node);
                    }
                }
                return new TitleScreen(null);
            };
        }
        next = TwinCells.UI.WorldScenes.ContinueDestination(next);
        if (_clientNativeLaunch is not { } owner)
        {
            orig(main, color, next, dispose, duration, data);
            if (_pendingClientLoad is { Creating: false }) _pendingClientLoad = null;
            return;
        }
        var load = new PendingClientLoad(owner, next);
        _pendingClientLoad = load;
        try
        {
            orig(main, color, load.Create, dispose, duration, data);
            if (_pendingClientLoad == load && main?.tw?.tlist is { length: > 0 } list)
                load.Fade = list.getDyn(list.length - 1) as dc.libs.misc.Tween; // #5648:48
        }
        catch
        {
            if (ReferenceEquals(_pendingClientLoad, load)) _pendingClientLoad = null;
            throw;
        }
    }
}
