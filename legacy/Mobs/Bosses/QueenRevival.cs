using System;
using dc;
using dc.cine;
using dc.en;
using dc.en.mob.boss;
using dc.pr;
using dc.tool._Cooldown;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.Bosses
{
    /// <summary>
    /// A player who dies for the first time while the Queen has more than half of her life is caught by her, revived and thrown back
    /// into the fight (FakeHeroDeath #12922). The scene hides him, holds him and holds her, each for 99999 s, and only its last steps
    /// let go again. Offline nothing can break it off. Here the partner fights on and can kill her in the middle of it.
    /// </summary>
    internal static class QueenRevival
    {
        // The cooldowns that hold the player (#12922:27), as the steps #13051 to #13057 take them off, and his effect (#13058).
        private static readonly int[] Holds = { -1807745024, 815792128, 335544320, 264241152, 736100352, 1258291199, 1256194049 };
        private const int Held = 13;

        internal static bool Runs()
        {
            try { return Game.Class.ME?.curCine is FakeHeroDeath { destroyed: false }; }
            catch (Exception) { return false; }
        }

        // She dies. The next step of the scene would look for her picture.
        internal static void End(Queen queen)
        {
            try
            {
                if (Game.Class.ME?.curCine is not FakeHeroDeath { destroyed: false } scene ||
                    scene.queen?.HashlinkPointer != queen.HashlinkPointer) return;
                Settle(scene);
                scene.destroyed = true;
            }
            catch (Exception ex) { Log.Warning(ex, "[MobsSync] Could not end the Queen's revival"); }
        }

        // In front of the end of every such scene. Nothing is left to do for one that has played to its last step.
        internal static void Settle(FakeHeroDeath scene)
        {
            if (Game.Class.ME is not { destroyed: false } game || scene.hero is not { destroyed: false } hero ||
                hero._level is not { destroyed: false } level) return;
            // A skip runs all steps at once. Then nobody waits for the flight to her hand, whose end (#13071) sets this back.
            if (scene.recoveringHero) Try(() => hero.collisionMode = new CollisionMode.Normal());
            if (!StepsLeft(scene)) return;

            var queen = scene.queen;
            bool next = game.curCine is { destroyed: false } other && other.HashlinkPointer != scene.HashlinkPointer;
            Try(() => { foreach (int key in Holds) Release(hero, key); });
            Try(() => hero.removeAllAffects(Held));
            Try(() => { hero.hasGravity = true; hero.visible = true; });
            Try(() => { if (hero.heroHead != null) hero.heroHead.cineHeadMode = null!; });
            // What the scene gives him in four steps (#13036).
            Try(() => { int gift = (int)(hero.maxLife * 0.8) - hero.life; if (gift > 0) hero.heal(gift); });
            Try(() => { if (queen != null) { queen.grabbedHero = hero; queen.releaseGrabbedHero(); } });
            if (queen is { destroyed: false, spr: not null })
            {
                Try(() => { queen.sprAlpha = 1; queen.setDepth(Const.Class.DP_ROOM_MAIN); queen.spr.get_anim().unsuspend(); });
                // The next scene holds her by itself.
                if (!next && queen.life > 0)
                {
                    Try(queen.unlockAi);
                    Try(scene.restartMusic);
                }
            }
            Try(() => { if (scene.gameOverScreen != null) scene.gameOverScreen.destroyed = true; });
            Try(() => scene.container?.remove());
            Try(() => game.hud?.show(null));
            if (!next) Try(() => level.viewport?.track(hero, true));
            Try(scene.cm.destroy);
        }

        private static bool StepsLeft(FakeHeroDeath scene)
        {
            var queues = scene.cm?.queues;
            for (int i = 0; queues != null && i < queues.length; i++)
                if (queues.getDyn(i) is dc.hl.types.ArrayObj { length: > 0 }) return true;
            return false;
        }

        private static void Release(Hero hero, int key)
        {
            if (hero.cd is not { fastCheck: { } map } holds || !map.exists(key)) return;
            if (map.get(key) is CdInst hold)
            {
                holds.cdList?.remove(hold);
                hold.frames = 0;
            }
            map.remove(key);
        }

        private static void Try(Action step)
        {
            try { step(); }
            catch (Exception ex) { Log.Warning(ex, "[MobsSync] A step after the Queen's revival failed"); }
        }
    }
}
