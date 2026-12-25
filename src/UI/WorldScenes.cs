// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using dc;
using dc.cine;
using dc.cine.coll;
using dc.cine.dlcp;
using dc.cine.kf;
using dc.cine.queen;
using dc.pr;
using DeadCellsMultiplayerMod;
using ModCore.Utilities;
using Serilog;

namespace TwinCells.UI;

internal static partial class WorldScenes
{
    // #623:17 marks *all* children destroyed. Take the natural finish/skip bit
    // before that, not from Level.onDispose after the blanket mark.
    private static void BeforeDispose(dc.libs.Hook__Process.orig__dispose orig, dc.libs.Process process)
    {
        if (process is Game game && (LobbySession.NetRef != null || LobbySession.ClosingClientWorld))
            Retire(game);
        else if (process is FakeHeroDeath revival)
            DeadCellsMultiplayerMod.Mobs.Bosses.QueenRevival.Settle(revival);
        orig(process);
    }

    internal static void Retire(Game game)
    {
        try
        {
            var children = game.children;
            for (int i = (children?.length ?? 0) - 1; i >= 0; --i)
                if (children!.getDyn(i) is GameCinematic scene)
                    RetireOne(game, scene);
        }
        catch (Exception ex) { Log.Warning(ex, "[NetMod][Restart] Could not inspect departing scenes"); }

        try { if (game.curCine is { } current) RetireOne(game, current); }
        catch (Exception ex) { Log.Warning(ex, "[NetMod][Restart] Could not inspect current scene"); }
        // #13912 creates a sibling on Main. Its own cinematic, save and title
        // transition (#13922) test Game.ME for null, but not for replacement.
        try
        {
            if (Same(game, Game.Class.ME) && game.parent is Main { children: { } siblings })
                for (int i = siblings.length - 1; i >= 0; --i)
                    if (siblings.getDyn(i) is dc.ui.EndScoreMode score)
                    {
                        score.onDisposeCb = null!;
                        score.paused = score.destroyed = true;
                    }
        }
        catch (Exception ex) { Log.Warning(ex, "[NetMod][Restart] Retiring end score"); }
    }

    private static void RetireOne(Game game, GameCinematic scene)
    {
        bool finished = scene.destroyed;
        scene.onDisposeCb = null!;
        scene.destroyed = true;
        // Nobody plays on in this world, so QueenRevival has nothing to settle.
        if (scene is FakeHeroDeath) TryRelease(() => scene.cm?.destroy());
        if (game.curCine?.HashlinkPointer == scene.HashlinkPointer) game.curCine = null!;

        bool current = Same(game, Game.Class.ME);
        if (current && scene is BeholderDeath or FakeHeroDeath or HeroDeathBase or HeroDeathRespawn)
            TryRelease(() => Boot.Class.ME?.cancelSlowMo());
        try
        {
            // A live level still owns its camera and entities. Use virtual cleanup there
            // except for travel, scene creation, earned writes and overlays on Main
            // that the inherited #4382 never removes (#10364, #12866, #12910).
            if (current && !LobbySession.ClosingClientWorld && !game.destroyed && game.curLevel?.viewport != null &&
                scene is not (LevelTransition or GotoClockTower or HomunculusAnal or KeyframesCinematic or
                    GiantDisapeared or GiantEscape or GiantNoise or DLCPUnlock or Credits or ExitToAdele or ExitToQueen))
            {
                ModEntry.TryAssignProcessController(scene, game);
                scene.disposeImmediately();
                return;
            }
        }
        catch (Exception ex) { Log.Warning(ex, "[NetMod][Restart] Retiring {Scene}", scene.GetType().Name); }

        game.children?.remove(scene);
        scene.parent = null!;
        if (finished && current)
        {
            try { PreserveFinish(game.user, scene); }
            catch (Exception ex) { Log.Warning(ex, "[NetMod][Restart] Finishing {Scene}", scene.GetType().Name); }
        }
        try { ReleaseEffects(scene, current); }
        catch (Exception ex) { Log.Warning(ex, "[NetMod][Restart] Releasing {Scene}", scene.GetType().Name); }
        try
        {
            scene.root?.remove();
            scene.timeText?.remove();
            scene.skipTip?.remove();
            scene.topBar?.remove();
            scene.bottomBar?.remove();
            scene.cm?.destroy();
        }
        catch (Exception ex) { Log.Warning(ex, "[NetMod][Restart] Releasing scene visuals"); }
    }

    // Only the writes from #13768, #13781, #13795, #17672 and #14142:99-170.
    // Never call track, open GiantDisapeared, advance dialogue, or save from here.
    private static void PreserveFinish(User? user, GameCinematic scene)
    {
        if (user == null) return;
        string? flag = scene switch
        {
            GiantDisapeared or GiantEscape => "sawGiantDisapeared",
            GiantNoise => "heardGiantNoise",
            DLCPUnlock => "DLCPUnlockCineDone",
            _ => null
        };
        if (flag != null) user.story?.counters?.set(flag.AsHaxeString(), 1);
        if (scene is not HomunculusAnal || user.userStats is not { runs: > 10, biomes: { } biomes } ||
            user.itemMeta is not { } items || user.story?.getNpcProgress(new NpcId.Knight()) != 4) return;
        var key = "TrainingUnlock".AsHaxeString();
        if (items.hasPermanentItem(key)) return;
        int visits = 0;
        for (int i = 0; i < biomes.length; i++)
            if (biomes.getDyn(i) is BiomeStat stat && stat.id?.ToString() == "PrisonCourtyard")
                visits = stat.reached;
        if (visits > 1) items.addPermanentItem(key);
    }

    private static void ReleaseEffects(GameCinematic scene, bool current)
    {
        if (scene is KeyframesCinematic frames)
        {
            // #14424 without #4382's deferred bars or the subclass onEnd.
            if (current && Audio.Class.ME is { } audio) audio.keyFrameCineMute = false;
            var pool = frames.fxPool;
            frames.fxPool = null!;
            pool?.dispose();
        }
        // Main also owns display objects and processes outside scene.root. Do not
        // destroy entities or manipulate a viewport in the outgoing level's GC pass.
        switch (scene)
        {
            case KillDookuBeastCinem d: d.music?.stop(); d.sfx?.stop(); break;
            case KillQueenCinem q: q.music?.stop(); break;
            case KillKingCinem k: k.music?.stop(); break;
            case CollectorTransform c: c.music?.stop(); break;
            case Credits c: c.fg?.remove(); break;
            case DoubleHero d: d.whiteFlash?.remove(); d.logo?.remove(); d.fxPool?.dispose(); break;
            case ExitToAdele e: e.blackScreen?.remove(); break;
            case ExitToQueen e: e.blackScreen?.remove(); break;
            case TakeControlCultist t: t.blackScreen?.remove(); break;
            case PurpleTeleport p: p.mask?.remove(); break;
            case PurpleTeleportLevelTransition p: p.mask?.remove(); break;
            case HeroDeathRespawn respawn: respawn.maskFront?.remove(); break;
            case FakeHeroDeath f:
                f.mask?.remove(); f.fxSb?.remove(); f.pool?.dispose();
                if (f.gameOverScreen != null) f.gameOverScreen.destroyed = true;
                break;
            case HeroDeathBase d:
                d.mask?.remove();
                if (d.gameOver != null) d.gameOver.destroyed = true;
                if (d is HeroDeath h) { h.fxSb?.remove(); h.pool?.dispose(); }
                if (d is HeroDeathDLCP dlc) { dlc.titleMask?.remove(); dlc.wrapper?.remove(); }
                if (d is RichterDeath r) { r.titleMask?.remove(); r.wrapper?.remove(); }
                break;
            case EndCollectorPostSmash c:
                c.deadHero?.remove(); c.blackBg?.remove(); c.endMask?.remove();
                c.rayOfLight?.remove(); c.consumeFx?.dispose();
                break;
        }
    }
}
