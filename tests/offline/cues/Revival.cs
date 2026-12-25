// The Queen's revival of the player of this screen (FakeHeroDeath #12922). All steps of the scene are the game's; the partner's
// messages keep coming in between.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using dc.cine;
using dc.en;
using dc.en.mob.boss;
using DeadCellsMultiplayerMod;

public static partial class BossCueChecks
{
    // The holds of #12922 on the player. He also has its effect 13.
    static readonly int[] HeroHolds = { -1807745024, 815792128, 335544320, 264241152, 736100352, 1258291199, 1256194049 };
    const int SceneFrames = 2400;

    static MethodInfo? dispose;
    static void Dispose(object cine)
    {
        dispose ??= typeof(LobbySession).Assembly.GetType("TwinCells.UI.WorldScenes", true)!.GetMethod("BeforeDispose", Any)!;
        dispose.Invoke(null, new object?[] { (dc.libs.Hook__Process.orig__dispose)(process =>
        {
            Vm.Virtual(process, "onDispose");
            object? clock = Vm.Of(process).GetValueOrDefault("tw"), later = Vm.Of(process).GetValueOrDefault("delayer");
            timers.RemoveAll(t => ReferenceEquals(t.Owner, clock) || ReferenceEquals(t.Owner, later));
        }), cine });
    }
    static object? Current => Vm.Of(game).GetValueOrDefault("curCine");
    static bool Runs(object? scene) => scene != null && Vm.Of(scene).GetValueOrDefault("destroyed") is not true;

    static FakeHeroDeath Fall(Queen queen)
    {
        Vm.Of(hero)["life"] = 0;
        var scene = Vm.New<FakeHeroDeath>();
        Vm.Run(12922, 0, int.MaxValue, scene, hero, queen, false, Info(new object?[] { queen, "grabHero" }), Vm.Argument(12922, 5));
        return scene;
    }

    // One frame of the world with a scene in it. GameCinematic.update (#4392) runs the steps, and a finished scene is taken away.
    static void Frame(Action? network, List<object> scenes)
    {
        Tick(network, () =>
        {
            foreach (var scene in scenes.ToArray())
            {
                if (Runs(scene) && scene != hung) Vm.Call(2426, Vm.Of(scene)["cm"], 1d);
                if (Runs(scene)) continue;
                scenes.Remove(scene);
                Dispose(scene);
            }
        });
    }

    // What the player and the Queen look like when the scene has let go of them.
    static void Free(Queen queen, bool dead = false)
    {
        var row = Vm.Of(hero);
        foreach (int key in HeroHolds) Require(!Holds(hero, key), $"the player is still held ({key})");
        Require(Vm.List(Vm.List(row["affects"]!)[13]!).Count == 0, "the player still has the effect of the scene");
        Require(row["visible"] is true && row["hasGravity"] is true, "the player is hidden or floats");
        Require(!ReferenceEquals(row.GetValueOrDefault("collisionMode"), Vm.GlobalAt(1308)), "the player goes through walls");
        Require(HeroLife() >= 800, $"the player has {HeroLife()} of 1000");
        Require(Vm.Of(queen).GetValueOrDefault("grabbedHero") == null, "she still holds the player");
        if (dead) return;
        Require(Convert.ToDouble(Vm.Of(queen)["sprAlpha"]) == 1 && Vm.Of(Anim(queen)).GetValueOrDefault("suspended") is not true, "her picture is not back");
        Require(Charged(queen) == null, "she still charges " + Charged(queen));
    }
    static void UnderHost(Queen queen)
    {
        Require(Locked(queen), "her brain is free");
        Require(thoughts.GetValueOrDefault(queen) == 0, $"her brain was free for {thoughts.GetValueOrDefault(queen)} steps");
    }

    static readonly string[] Clips = { "idle", "run", "atkA", "atkLoad", "parry", "stab" };

    // The host fights on: a new clip every 20 frames, a blow on her now and then, and the throw of a player there.
    static void Host(Queen queen, int at, double trip, ref int life, bool hits, bool throws)
    {
        int host = at - (int)(trip / 2 * .06);
        if (host < 0) return;
        if (hits && host % 90 == 45) life -= 7;
        if (host % 3 == 0) Pose(queen, Clips[host / 20 % Clips.Length], life);
        if (throws && host % 200 == 60) Cue(queen, "@oldprep:throwHero");
        if (throws && host % 200 == 120) Cue(queen, "@oldexec:throwHero");
    }

    sealed record Turn(int Frame, Queen Queen, List<object> Scenes);
    static List<(double At, string Cue)> throwCues = null!;
    static int length;

    static void Scene(string name, double trip, Action<Turn>? meanwhile = null, bool clips = true, bool hits = false, bool throws = false,
        bool dead = false, Func<int, bool>? connected = null, NetRole seat = NetRole.Client, bool expectDrop = false) =>
        Row("Revival: " + name, () =>
        {
            Seat(seat);
            hung = null;
            var queen = Enemy<Queen>("en.mob.boss.Queen.initOffensiveSkills");
            Vm.Of(level)["boss"] = queen;
            Pass(4);
            var scenes = new List<object> { Fall(queen) };
            object first = scenes[0];
            int life = 1000;
            for (int i = 0; i < SceneFrames; i++)
            {
                int at = i;
                Frame(() =>
                {
                    if (clips && Convert.ToInt32(Vm.Of(queen)["life"]) > 0 && (connected?.Invoke(at) ?? true)) Host(queen, at, trip, ref life, hits, throws);
                    meanwhile?.Invoke(new Turn(at, queen, scenes));
                }, scenes);
            }
            Require(!scenes.Contains(first), "the scene never ends");
            Free(queen, dead);
            if (expectDrop) Require(Times("throwHero") == 0, "the expired lease still let her throw the player");
            Require(!ReferenceEquals(Current, first), "the game still has the scene");
            if (dead) return;
            Require(Current == null, "a scene is left");
            if (LobbySession.NetRef == null) return;
            UnderHost(queen);
            // Her next attack, in which she holds a player on this screen.
            runs.Clear();
            Deliver(queen, throwCues, trip, ready: Throw.Brain);
            Require(Times("throwHero") == 1, "her next attack was not shown");
            UnderHost(queen);
        });

    static void Revivals()
    {
        Row("Revival: offline the scene ends and she throws the player", () =>
        {
            throwCues = FromHost(Throw);
            Seat(NetRole.Host);
            var queen = Enemy<Queen>("en.mob.boss.Queen.initOffensiveSkills");
            Vm.Of(level)["boss"] = queen;
            var scenes = new List<object> { Fall(queen) };
            int i = 0;
            for (; i < SceneFrames && scenes.Count > 0; i++) Frame(null, scenes);
            Require(scenes.Count == 0, "the scene never ends");
            Require(i < SceneFrames - 600, $"the scene took {i} frames");
            length = i;
            Pass(240);
            Free(queen);
            Require(HeroLife() == 1000, $"she gave him {HeroLife()}");
            Require(Times("throwHero") == 1, "she has not thrown him");
            Require(wire.Any(w => w.Cue == "@oldprep:throwHero"), "the guest does not hear of the throw");
        });
        if (throwCues == null) return;
        Scene("no word from the host, she drops the player without throwing him", 86, clips: false, expectDrop: true);
        foreach (double trip in new[] { 30d, 86, 250 })
        {
            Scene($"the host's clips keep coming, {trip} ms", trip);
            Scene($"the host's clips and throws keep coming, {trip} ms", trip, throws: true);
            Scene($"the host also hits her, {trip} ms", trip, hits: true);
        }
        Scene("the host's clips stop after a while", 86, connected: at => at < 300);
        foreach (int when in new[] { 100, 300, 500 })
            Scene($"the partner is gone in frame {when}", 86, turn =>
            {
                if (turn.Frame == when) HarmonyLib.AccessTools.Property(typeof(LobbySession), "NetRef").SetValue(null, null);
            }, connected: at => at < when);
        // The host falls as well. The end of his own scene sends the throw.
        foreach (int behind in new[] { -200, 0, 40, 300 })
            Scene($"both players at once, the host {behind} frames behind", 86, turn =>
            {
                if (turn.Frame == length + behind) Cue(turn.Queen, "@oldprep:throwHero");
                if (turn.Frame == length + behind + 60) Cue(turn.Queen, "@oldexec:throwHero");
            });
        // She dies on the host's screen in the middle of it. Her death here makes a scene of its own, which cancels this one (#4407:25).
        // The host himself can lie in this scene while the guest gives her the last blow.
        foreach (var seat in new[] { NetRole.Client, NetRole.Host })
            foreach (int when in new[] { 1, 90, 180, 270, 360, 450, 540, 630 })
                Scene($"she is killed in frame {when}, scene of the {(seat == NetRole.Host ? "host" : "guest")}", 86, turn =>
                {
                    if (turn.Frame != when) return;
                    Vm.Of(turn.Queen)["life"] = 0;
                    queenDies!(_ => turn.Scenes.Add(Defeated()), turn.Queen);
                }, clips: seat == NetRole.Client, dead: true, seat: seat);
        foreach (int when in new[] { 1, 200, 400, 600 })
            Scene($"another scene of the game cuts it off in frame {when}", 86, turn =>
            {
                if (turn.Frame != when) return;
                object other = Defeated();
                turn.Scenes.Add(other);
                timers.Add((frame + 60, () => Vm.Of(other)["destroyed"] = true, other));
            }, clips: false);
        // Something else than her clips can hold the scene. The watchdog of the boss scenes sees that nothing moves for 30 s.
        foreach (int when in new[] { 20, 300, 500 })
            Scene($"a scene that hangs from frame {when} on is ended by the watchdog", 86, turn =>
            {
                if (turn.Frame == when) hung = turn.Scenes[0];
                if (turn.Frame == when + 100) Watch(0);
                if (turn.Frame != when + 101) return;
                hung = null;
                Watch(31);
            });
        Scene("a scene that hangs ends when she is dead", 86, turn =>
        {
            if (turn.Frame == 300) hung = turn.Scenes[0];
            if (turn.Frame == 400) Watch(0);
            if (turn.Frame != 401) return;
            Vm.Of(turn.Queen)["life"] = 0; // her death has not come here yet
            Watch(31);
            hung = null;
            turn.Scenes.RemoveAll(s => !Runs(s));
        }, dead: true);
        Row("Revival: the world is left in the middle of it", () =>
        {
            Seat(NetRole.Client);
            var queen = Enemy<Queen>("en.mob.boss.Queen.initOffensiveSkills");
            var scenes = new List<object> { Fall(queen) };
            for (int i = 0; i < 300; i++) Frame(null, scenes);
            Vm.Of(level)["destroyed"] = Vm.Of(hero)["destroyed"] = Vm.Of(scenes[0])["destroyed"] = true;
            Dispose(scenes[0]);
            Require(Current == null && HeroLife() == 0, "a hero of the old world was changed");
        });
    }

    static object? hung;
    static ModEntry? mod;
    // ModEntry's step of this frame, with so many seconds on its watch.
    static void Watch(double seconds)
    {
        void Set(string field, object value) => (typeof(ModEntry).GetField(field, Any) ?? throw new MissingFieldException(field)).SetValue(mod, value);
        if (seconds == 0) mod = (ModEntry)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ModEntry));
        Set("_netRole", Role);
        ModEntry._net = LobbySession.NetRef;
        Set("_watchedBossIntroActiveSeconds", seconds);
        Method(typeof(ModEntry), "EnforceBossIntroCineControlUnlock").Invoke(mod, null);
    }
    static object Defeated()
    {
        var scene = Vm.New("cine.queen.QueenDefeated");
        Vm.Run(4407, 0, int.MaxValue, scene);
        return scene;
    }
}
