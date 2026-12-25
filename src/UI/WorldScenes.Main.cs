// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using dc;
using dc.cine;
using dc.cine.coll;
using dc.cine.kf;
using dc.cine.queen;
using dc.libs.misc;
using dc.pr;
using HaxeProxy.Runtime;
using Proc = dc.libs.Process;

namespace TwinCells.UI;

internal static partial class WorldScenes
{
    internal static void Install()
    {
        Hook__Game.__constructor__ += Construct;
        Hook_KillKingCinem.onEnd += King;
        Hook_KillQueenCinem.onEnd += Queen;
        Hook_RevealedCinem.onEnd += Revealed;
        Hook_CollectorTransform.onEnd += Collector;
        Hook_SmashCinem.update += Smash;
        Hook_GameCinematic.hideBars += HideBars;
        Hook_HeroDeathContinue.continueGame += ContinueGame;
        Hook_HeroDeathContinue.endGame += EndGame;
        Hook_GameCinematic.checkForSpeedrun += Speedrun;
        dc.libs.Hook__Process._dispose += BeforeDispose;
    }

    private static void Speedrun(Hook_GameCinematic.orig_checkForSpeedrun orig, GameCinematic scene, HlAction next)
    {
        var owner = scene.parent as Game ?? Game.Class.ME;
        orig(scene, () => { if (Live(owner)) next(); });
    }

    private static bool Same(Game? a, Game? b) =>
        a != null && b != null && a.HashlinkPointer == b.HashlinkPointer;

    private static bool Live(Game? game) =>
        game is { destroyed: false } && Same(game, Game.Class.ME);

    // #2884 appends to Main.tw.tlist, #2893 sets onEnd. Scope the change to the new
    // tween of these five producers. A global completeAll would also fire #8397.
    private static void Outro(GameCinematic scene, Action schedule)
    {
        var owner = scene.parent as Game ?? Game.Class.ME;
        var list = Main.Class.ME.tw.tlist;
        int first = list.length;
        schedule();
        if (scene is SmashCinem { isEnding: false }) return;
        for (int i = first; i < list.length; i++)
        {
            if (list.getDyn(i) is not Tween tween || tween.onEnd is not { } end) continue;
            tween.onEnd = () => { if (!scene.destroyed && Live(owner)) end(); };
        }
    }

    private static void King(Hook_KillKingCinem.orig_onEnd orig, KillKingCinem s) => Outro(s, () => orig(s));
    private static void Queen(Hook_KillQueenCinem.orig_onEnd orig, KillQueenCinem s) => Outro(s, () => orig(s));
    private static void Revealed(Hook_RevealedCinem.orig_onEnd orig, RevealedCinem s) => Outro(s, () => orig(s));
    private static void Collector(Hook_CollectorTransform.orig_onEnd orig, CollectorTransform s) => Outro(s, () => orig(s));
    private static void Smash(Hook_SmashCinem.orig_update orig, SmashCinem s) => Outro(s, () => orig(s));

    // #8277 runs on an already disposed scene. It may still release its own bars,
    // but neither it nor #13021/#14552 may show the next world's HUD or move its camera.
    private static void HideBars(Hook_GameCinematic.orig_hideBars orig, GameCinematic scene, HlAction next)
    {
        var owner = scene.parent as Game ?? Game.Class.ME;
        orig(scene, next == null ? null! : () =>
        {
            if (Live(owner)) next();
            else { scene.topBar?.remove(); scene.bottomBar?.remove(); }
        });
    }

    private sealed class ContinueTarget { internal Game? World; }
    private static ContinueTarget? continuing;

    private static void EndGame(Hook_HeroDeathContinue.orig_endGame orig, HeroDeathContinue scene)
    {
        if (!scene.destroyed && Live(scene.parent as Game)) orig(scene);
    }

    // #13972 deliberately edits the *replacement* world's continueCount. Its one
    // Main task is sorted into delays, not necessarily appended. Bind it to the
    // result of this invocation's factory, including a refused or redirected launch.
    private static void ContinueGame(Hook_HeroDeathContinue.orig_continueGame orig, HeroDeathContinue scene)
    {
        if (scene.destroyed || !Live(scene.parent as Game)) return;
        var delays = Main.Class.ME.delayer.delays;
        var prior = new HashSet<IntPtr>();
        for (int i = 0; i < delays.length; ++i)
            if (delays.getDyn(i) is dc.libs._Delayer.Task task) prior.Add(task.HashlinkPointer);
        var target = new ContinueTarget();
        var previous = continuing;
        continuing = target;
        try { orig(scene); }
        finally
        {
            continuing = previous;
            for (int i = 0; i < delays.length; ++i)
            {
                if (delays.getDyn(i) is not dc.libs._Delayer.Task task || prior.Contains(task.HashlinkPointer) ||
                    task.cb is not { } finish) continue;
                task.cb = () =>
                {
                    if (Live(target.World) && target.World!.curLevel is { destroyed: false } level &&
                        Same(level.game, target.World) && target.World.data != null) finish();
                };
            }
        }
    }

    internal static HlFunc<Proc> ContinueDestination(HlFunc<Proc> factory)
    {
        if (continuing is not { } target) return factory;
        return () =>
        {
            var result = factory();
            target.World = result as Game;
            return result;
        };
    }
}
