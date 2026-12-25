// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using dc;
using dc.pr;
using dc.ui;
using DeadCellsMultiplayerMod;
using Serilog;
using Proc = dc.libs.Process;

namespace TwinCells.UI;

internal static partial class WorldScenes
{
    // #5461 adds the window listener immediately before calling #624. Its virtual
    // init runs BEFORE addChild. #634 also calls init on reload, without adding one.
    private static Game? constructing;
    private static void Construct(Hook__Game.orig___constructor__ orig, Game game, User user, dc.tool.GameData data)
    {
        var old = constructing;
        constructing = game;
        try { orig(game, user, data); }
        finally { constructing = old; }
    }

    internal static void Init(Hook_Game.orig_init orig, Game game)
    {
        var targets = Same(constructing, game) ? dc.hxd.Window.Class.getInstance()?.eventTargets : null;
        var listener = targets?.q as dc.haxe.ds._List.ListNode;
        var siblings = Main.Class.ME?.children;
        int start = siblings?.length ?? 0;
        try { orig(game); }
        catch (Exception ex)
        {
            Log.Error(ex, "[NetMod][Restart] Game.init failed");
            // #5289 and #5459 join Main and ui.Process.ALL before their constructors
            // return to #636. A failed constructor has no safe virtual destructor.
            TryRelease(() =>
            {
                for (int i = (siblings?.length ?? 0) - 1; i >= start; --i)
                {
                    if (siblings!.getDyn(i) is not dc.ui.Process ui) continue;
                    if (ui is HUD && game.hud == null || ui is LogManager && game.log == null)
                    {
                        Detach(ui);
                        dc.ui.Process.Class.ALL?.remove(ui);
                        if (ui is HUD && HUD.Class.ME?.HashlinkPointer == ui.HashlinkPointer) HUD.Class.ME = null!;
                    }
                }
            });
            if (!ReadyForDispose(game) && listener != null)
                TryRelease(() => targets!.remove((object)listener.item)); // exact #666, not a new delegate
            TryRelease(() => Abandon(game));
            throw;
        }
    }

    private static void TryRelease(Action action)
    {
        try { action(); }
        catch (Exception ex) { Log.Warning(ex, "[NetMod][Restart] Releasing failed factory resources"); }
    }

    internal static void AbandonNewGame(Game? previous)
    {
        if (Game.Class?.ME is { } game && !Same(previous, game)) TryRelease(() => Abandon(game));
    }

    private static bool ReadyForDispose(Game game) =>
        game.controller != null && game.twitchVotes != null && game.log != null && game.hud != null;

    internal static bool RejectIncomplete(Game? previous, Game game)
    {
        if (Same(previous, game) || ReadyForDispose(game)) return false;
        TryRelease(() => Abandon(game));
        return true;
    }

    private static void Abandon(Game game)
    {
        game.paused = game.destroyed = true;
        game.onDisposeCb = null!;
        Retire(game);
        if (ModEntry.Instance is { } mod && Same(mod.game, game)) mod.game = null;
        if (ReadyForDispose(game))
        {
            // Attached games reach #623 on the next sweep. #624 may still be in init.
            if (game.parent == null) TryRelease(game.disposeImmediately);
            return;
        }

        // #677:6/13/37/66 has no null checks that can recover. Do not leave this
        // process for a second sweep. At this stage no level has been generated.
        Detach(game);
        if (game.controller is { } controls)
        {
            controls.onActPressed = static (_, _) => { };
            TryRelease(() => controls.dispose(default(HaxeProxy.Runtime.Ref<bool>)));
        }
        if (game.log is { } log) log.destroyed = true;
        if (game.hud is { } hud) hud.destroyed = true;
        if (Same(game, Game.Class.ME)) Game.Class.ME = null!;
    }

    private static void Detach(Proc process)
    {
        process.paused = process.destroyed = true;
        // Continue (#250) registers a root before onReload calls init.
        if (process.parent is { } parent) parent.children?.remove(process);
        else Proc.Class.ROOTS?.remove(process);
        process.parent = null!;
        TryRelease(() => process.root?.remove());
        TryRelease(() => process.delayer?.destroy());
        TryRelease(() => process.cd?.destroy());
        TryRelease(() => process.tw?.destroy());
    }
}
