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
    private static bool _returningFromClientLoad;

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
                    _log?.Warning("[NetMod][RunLaunch] Deferred client launch failed: {Message}", ex.Message);
                    FailClientAutoStart(owner);
                }
            };
        }
        orig(screen, next);
    }

    // Main.transition may have already scheduled its world factory. Boot's return to title
    // uses the same transition API. Give the pending transition the native title factory so
    // the two fades cannot race and install the departed world after the new title.
    private sealed class PendingClientLoad(NetNode owner, HlFunc<dc.libs.Process> destination)
    {
        internal readonly NetNode Owner = owner;
        internal HlFunc<dc.libs.Process> Destination = destination;
        internal bool Creating, ReturnAfterCreation;
        internal dc.libs.Process Create()
        {
            Creating = true;
            try { return Destination(); }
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
        if (_returningFromClientLoad && _pendingClientLoad is { } departing)
        {
            departing.Destination = next;
            return;
        }
        // Save + title occurs in one Boot update. Do not retain native arguments
        // across frames. Boot will create its own title transition on release.
        if (_pairNativeLaunch == null && _clientNativeLaunch == null &&
            TwinCells.Modes.SharedLoot.SharedLootRun.HoldDeparture(ModEntry.BootFrame)) return;
        // Main.launchGame schedules getGame on the native delayer. Its callback needs a real
        // Process on failure. Never install a null Game or silently retry using a manual slot.
        if (_pairNativeLaunch is { } pair)
        {
            var destination = next;
            var node = NetRef;
            next = () => {
                if (ReferenceEquals(pair,TwinCells.Pairs.PairMode.Bound))
                {
                    try { if (destination() is { } world && !pair.NativeLoadFailed) return world; }
                    catch(Exception ex) { pair.NativeLoadFailed=true; StorageFailure(ex,true); }
                    ClearContinueLaunchGuard();
                    if (node != null && node==NetRef) ReturnPairToLobby(node);
                }
                return new TitleScreen(null);
            };
        }
        if (_clientNativeLaunch is not { } owner)
        {
            orig(main, color, next, dispose, duration, data);
            return;
        }
        var load = new PendingClientLoad(owner, next);
        _pendingClientLoad = load;
        try { orig(main, color, load.Create, dispose, duration, data); }
        catch
        {
            if (ReferenceEquals(_pendingClientLoad, load)) _pendingClientLoad = null;
            throw;
        }
    }
}
