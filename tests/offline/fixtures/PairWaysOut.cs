using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using DeadCellsMultiplayerMod.PortableCore;
using HaxeProxy.Runtime;
using HarmonyLib;
using ArrayObj = dc.hl.types.ArrayObj;
using Hero = dc.en.Hero;
using InventItem = dc.tool.InventItem;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;

// NET13 XFIXA. What the merged ways out of a run do to each other: a downed player and the next world, a Restart and a
// partner's Save & Quit against a scene that is still running, and the exits while the partner waits in the pair lobby.
// Rows of Test-PairRunEnd, on its two seats. New product members are looked up by name, so the rows also run on an older build.
public static partial class PairNativeFixture
{
    static bool sceneOpen;    // Game.hasCinematic: a scene, a dialog or a popup
    static bool savePutOff;   // Main.writeSave: refused for now, noted in Main.waitToSave
    static int sceneEnds;     // onDisposeCb of the scene that a restart has disposed
    static bool endThrough;   // User.newGame goes on behind the restart boundary, where the old world is let go
    public static bool SceneOpen(ref bool __result) { __result = sceneOpen; return false; }
    static bool popupOpen;    // beside his own downed scene, which Hook_Game_hasCinematic hides together with it
    public static bool PopupClass(ref dc.ui._ModalPopUp __result) { __result = Blank<dc.ui._ModalPopUp>(); return false; }
    public static bool PopupMe(ref dc.ui.ModalPopUp __result) { __result = popupOpen ? Blank<dc.ui.ModalPopUp>() : null; return false; }
    // The choice of a colour behind a scroll (ui.TierSelect #19015). Two of the three are enough here, and the second one is highlighted.
    static dc.ui.TierSelect scrollOpen;
    public static bool WindowClass(ref dc.ui._Process __result) { __result = Blank<dc.ui._Process>(); return false; }
    public static bool Windows(ref ArrayObj __result) { __result = VmList(); if (scrollOpen != null) __result.push(scrollOpen); if (restartYes != null) __result.push(restartYes); return false; }
    static InventItem OpenScroll(Hero hero)
    {
        scrollOpen = Blank<dc.ui.TierSelect>();
        scrollOpen.hero = hero; scrollOpen.controller = Blank<dc.tool.ControllerAccess>(); scrollOpen.tiers = VmList(); scrollOpen.curTierId = 1;
        for (int i = 0; i < 2; i++) { var tier = Blank<dc.ui.TierInfo>(); tier.ii = Blank<InventItem>(); tier.ii.posID = -1; tier.ii.ammo = 70 + i; scrollOpen.tiers.push(tier); }
        return ((dc.ui.TierInfo)scrollOpen.tiers.getDyn(1)).ii;
    }
    // Hero.computeTiers #1961: the scrolls in the inventory make the tier and with it the health, and the health keeps its share.
    public static bool Tiers(Hero __instance)
    {
        double share = (double)__instance.life / __instance.maxLife;
        int scrolls = 0;
        for (int i = 0; i < __instance.inventory.items.length; i++) if (__instance.inventory.items.getDyn(i) is InventItem { ammo: 71 }) scrolls++;
        __instance.brutalityTier = 3 + scrolls; __instance.maxLife = 102 + 40 * scrolls;
        __instance.curRally = __instance.life = __instance.oldLife = (int)(share * __instance.maxLife);
        return false;
    }
    // libs.$Process._dispose #623: the callback runs last, whoever disposed the scene.
    public static bool SceneDisposed(dc.libs.Process __instance) { __instance.onDisposeCb?.Invoke(); return false; }
    // GameCinematic.new #4407 op 18-32: a new scene ends the running one. Only the vanilla deaths cannot be cancelled.
    public static bool SceneReplaced(dc.GameCinematic __instance)
    {
        if (nativeGame.curCine is { } running) running.destroyed = true;
        nativeGame.curCine = __instance;
        return false;
    }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<dc.haxe.ds.IntMap, Dictionary<int, object>> buckets = new();
    public static void LevelBucket(dc.haxe.ds.IntMap __instance, int __0, ref object __result)
    {
        if (buckets.TryGetValue(__instance, out var map)) __result = map.GetValueOrDefault(__0);
    }

    static bool Down => (bool)typeof(ModEntry).GetField("_localFakeDead", All).GetValue(ModEntry.Instance);
    static int Notices(string part) => smokeNotices.Count(n => n.Contains(part, StringComparison.OrdinalIgnoreCase));
    static void Ticks(int count) { for (int i = 0; i < count; i++) { LobbySession.TickMenu(0); EndPump(); } }

    // Before the first row of the driver: a product method that has run once keeps the getters it inlined.
    static void InstallWaysOut()
    {
        Properties(typeof(Game), "curCine controller");
        Properties(typeof(dc.tool.ControllerAccess), "parent");
        Properties(typeof(dc.tool.Controller), "exclusiveId");
        Properties(typeof(dc.libs.Process), "onDisposeCb");
        Properties(typeof(dc.Entity), "dir");
        Properties(typeof(Level), "entitiesByClass");
        Hooks.Patch(typeof(dc.haxe.ds.IntMap).GetMethod("get", All), postfix: new HarmonyMethod(typeof(PairNativeFixture), nameof(LevelBucket)));
        Stub(typeof(Game), "hasCinematic", nameof(SceneOpen));
        Stub(typeof(dc.ui.ModalPopUp), "get_Class", nameof(PopupClass));
        Stub(typeof(dc.ui._ModalPopUp), "get_ME", nameof(PopupMe));
        Properties(typeof(dc.ui.TierSelect), "hero controller tiers curTierId");
        Properties(typeof(dc.ui.TierInfo), "ii");
        Properties(typeof(dc.Entity), "oldLife bonusLife");
        Stub(typeof(dc.ui.Process), "get_Class", nameof(WindowClass));
        Stub(typeof(dc.ui._Process), "get_ALL", nameof(Windows));
        Stub(typeof(Hero), "computeTiers", nameof(Tiers));
    }

    // The reward popup of the Collector is no ModalPopUp and no scene, but it has the controls (ui.RewardPopup #19109).
    static void RewardPopup(Game game, bool open)
    {
        game.controller ??= Blank<dc.tool.ControllerAccess>();
        game.controller.parent ??= Blank<dc.tool.Controller>();
        game.controller.parent.exclusiveId = open ? Text("RewardPopup") : null;
    }

    // After the King the player steers the head (Throne.nextScene #9713 op 236) until it drops into the fountain.
    static void HeadOut(Game game, bool walks)
    {
        var bucket = VmList();
        if (walks) bucket.push(Blank<dc.en.Homunculus>());
        buckets.AddOrUpdate(game.curLevel.entitiesByClass ??= Blank<dc.haxe.ds.IntMap>(), new() { [17969] = bucket });
    }

    static void WaysOut(Action<string, Action> row)
    {
        Stub(typeof(dc.LaunchMode.NewGame).GetConstructor(new[] { typeof(bool), typeof(bool) }), nameof(Skip));
        void Row(string name, Action body) => row(name, () =>
        {
            sceneOpen = savePutOff = popupOpen = false; scrollOpen = null;
            try { body(); }
            finally { sceneOpen = savePutOff = popupOpen = false; scrollOpen = null; endWrite = null; Array.Clear(ModEntry.clientIds); }
        });

        foreach (int loot in new[] { 0, 1 })
            Row($"X1 the host dies alone, the partner returns, New run loot={loot}", () => NextRunAfterDeath(loot));
        foreach (string partner in new[] { "none", "together" })
            Row($"X1 the run ends while the host is down partner={partner}", () => NextRunAfterEnding(partner));
        Row("X1 the guest is down when the host leaves", GuestDownAtExit);

        Row("X2 control: guest Restart without a scene", () => GuestRestart("none"));
        foreach (string scene in new[] { "credits", "reward popup", "last scene", "walk to the fountain" })
            Row($"X2 guest Restart during the ending of the host scene={scene}", () => GuestRestart(scene));
        Row("X2 guest Restart after an ending that has broken off", GuestRestartAfterBrokenEnding);
        Row("X2 a partner who falls does not break the ending off", BodyBesideEnding);
        Row("X2 a host who falls as the last boss dies does not break the ending off", OwnBodyBesideEnding);
        Row("X2 the guest dies while the host lies down and the ending plays", AllDownInEnding);
        Row("X2 control: both are down after an ending that has broken off", AllDownAfterBrokenEnding);
        Row("X2 a restart ends the scene without its continuation", RestartDropsScene);

        foreach (string then in new[] { "scene ends", "link lost first", "in a restart hold", "partner back in the lobby" })
            Row($"X3 the partner leaves while the host has a scene open, {then}", () => FollowAfterScene(then));
        Row("X3 the game puts the save off without a scene", FollowPutOff);
        Row("X3 control: a save that the disk refuses", FollowRefused);
        foreach (string loot in new[] { "none", "settled", "not settled" })
        {
            foreach (string gap in new[] { "reward popup", "walk to the fountain" })
                Row($"X3 the partner leaves while the host watches the ending loot={loot} gap={gap}", () => FollowAfterEnding(loot, gap));
            foreach (string when in new[] { "in the last scene", "while the title fades in", "between the world and the title" })
                Row($"X3 the partner leaves {when} of an ending that goes to the title loot={loot}", () => FollowToTitle(loot, when));
        }
        Row("X3 the partner leaves while the host's restart loads", () => FollowAfterRestart(false));
        Row("D PAIR_EXIT during an active host generation", () => FollowAfterRestart(true));
        foreach (string when in new[] { "before", "after", "after, and the host falls" })
            Row($"X3 the ending breaks off {when} the partner leaves", () => FollowAfterBrokenEnding(when));
        foreach (string then in new[] { "scene ends", "the loot world has moved on", "link lost first" })
            Row($"X3 Shared Loot, a settled departure while the host has a scene open, {then}", () => FollowWithCut(then));
        Row("X3 the partner leaves while the host chooses the colour of a scroll", FollowAfterScroll);
        Row("X3 Shared Loot, a settled departure while the host chooses the colour of a scroll", FollowScrollWithCut);
        Row("X3 a save counts the highlighted colour of an open scroll", ScrollInTheSave);
        Row("X3 the host is down and the game cannot save", FollowDowned);
        Row("Y4 the partner leaves while a popup is open beside the downed host", FollowAfterPopup);

        foreach (string partner in new[] { "none", "together" })
            Row($"X6 an accepted invite waits for the end of the run partner={partner}", () => InviteAfterEnding(partner));
        Row("X6 an accepted invite does not wait for an ending that has broken off", InviteAfterBrokenEnding);
        Row("X6 an accepted invite waits for the colour of a scroll", InviteAfterScroll);

        foreach (int loot in new[] { 0, 1 })
        foreach (var (partner, players) in new[] { ("together", 2), ("gone", 1), ("lobby", 1), ("left", 1) })
            Row($"X4 X11 players counted at an exit partner={partner} loot={loot}", () => ExitCount(partner, loot, players));
        Row("X4 control: manual slots count a late joiner", () => ExitCount("none", 0, 2));
        Row("X4 the host reads that the partner is back in the lobby", PartnerBack);
        Row("X4 the guest reads that the host is still in the run", HostStillInRun);
        foreach (bool russian in new[] { false, true })
            Row($"X11 a refused exit of the Shared Loot host leaves the doors to him russian={russian}", () => RefusedLootExit(russian));
    }

    // The next world of the same process: Main.getGame, User.newGame and the first updates of its hero.
    static void EnterNextWorld(EndSeat s)
    {
        try { GameDataSync.user_hook_new_game((_, _, _, _, _, _) => throw new RestartRoute("native"), Blank<dc.User>(), 41, null, false, false, Blank<dc.LaunchMode.NewGame>()); }
        catch (Exception) { } // the fixture has no native User. The hook has let the old world go by then
        var next = nativeGame = Player(3);
        LinkWorld(next);
        next.curLevel.map.id = Text("PrisonStart");
        ModEntry.Instance.game = next;
        ModEntry.me = next.hero;
        LobbySession._inActualRun = true;
        downLines.Clear();
        var maintain = typeof(ModEntry).GetMethod("MaintainLocalFakeDeath", All);
        for (int i = 0; i < 100; i++, nowMs += 50) maintain.Invoke(ModEntry.Instance, new object[] { s.Net });
        Console.WriteLine($"  next world down={Down} pdown={downLines.Count} last=[{downLines.LastOrDefault()}]");
        Check(!Down && !downLines.Any(l => l.StartsWith("PDOWN|")), "the player stands in the next world");
    }

    static void NextRunAfterDeath(int loot)
    {
        var s = new EndSeat("gone", loot);
        nowMs = 20000;
        s.Fall(); s.LieFor(12000);
        Check(endTitles.Count == 1 && SessionPhase() == "Lobby", "the host is in the pair lobby");
        Check(!Down, "nobody lies down in a lobby");
        s.Partner("together");
        EnterNextWorld(s);
    }

    static void NextRunAfterEnding(string partner)
    {
        var s = new EndSeat(partner);
        nowMs = 20000;
        s.Fall();
        Check(Down, "the host lies down");
        s.EndRun();
        NextRun(s, partner == "together");
    }

    // The launch that every ending makes, up to the point where User.newGame has let the old world go.
    static void NextRun(EndSeat s, bool pair)
    {
        s.Launch(true, 0.2, reachesNewGame: false);
        if (pair) { Confirm(s); LobbySession.FinishPairRestart(s.Net); EndPump(); }
        Check(s.Launches == 1, "the next run is launched");
        endPreviousLive = false; endThrough = true;
        try { GameDataSync.user_hook_new_game((_, _, _, _, _, _) => throw new RestartRoute("native"), Blank<dc.User>(), 41, null, false, false, Blank<dc.LaunchMode.NewGame>()); }
        catch (Exception) { } // the fixture has no native User
        finally { endThrough = false; }
        Console.WriteLine($"  pending={s.Net.RestartPending} down={Down}");
        Check(s.Net.RestartPending && ModEntry.me == null, "it begins, and the old world is gone");
        Check(!Down, "nobody lies down in it");
    }

    // The other seat. The host uses Save & Quit, and his EXIT takes the downed guest along.
    static void GuestDownAtExit()
    {
        endTitles.Clear(); smokeNotices.Clear();
        var net = Node(false);
        Field(net, "ID", 2); Field(net, "_hasRemote", true);
        var game = nativeGame = Player(5);
        LinkWorld(game);
        var entry = new EndSeatEntry(net, NetRole.Client, game);
        LobbySession._role = NetRole.Client;
        RunLaunchCoordinator.OnRoleChanged(NetRole.None, NetRole.Client);
        PairMode.Request();
        PairMode.Bind(System.IO.Path.Combine(root, Guid.NewGuid().ToString("N")), new(PlayerId.Lan(Guid.NewGuid()), PlayerId.Lan(Guid.NewGuid())), false);
        SetLink(net, new NetNode.PairLink(null) { Worker = InlineWorker(LiveExchange(true), out endWorker), Boundary = null });
        LobbySession._inActualRun = true;
        nowMs = 20000;
        typeof(ModEntry).GetMethod("EnterLocalFakeDeath", All).Invoke(entry.Mod, new object[] { game.hero, net });
        Check(Down, "the guest lies down");
        LobbySession.PairReturnToTitle();
        EndPump();
        Console.WriteLine($"  titles={endTitles.Count} session={(LobbySession.NetRef == net ? "open" : "ended")} down={Down}");
        Check(endTitles.Count == 1 && LobbySession.NetRef == net && !Down, "the guest is in the pair lobby and nobody lies there");
    }

    // A ModEntry of one seat with the collections that its constructor makes.
    sealed class EndSeatEntry
    {
        internal readonly ModEntry Mod = Blank<ModEntry>();
        internal EndSeatEntry(NetNode net, NetRole role, Game game)
        {
            Mod.game = game;
            typeof(ModCore.Module).GetField("<Logger>k__BackingField", All).SetValue(Mod, Serilog.Log.Logger);
            Field(Mod, "_netRole", role);
            FillEntry(Mod);
            typeof(ModEntry).GetProperty("Instance", All).SetValue(null, Mod);
            ModEntry._net = net; ModEntry.me = game.hero;
        }
    }

    static bool EndingLine(string line) => line.StartsWith("BOSSCINE|") && line.Contains("@run-ending");

    // One of the scenes that end the run has started on the host. His own hook tells the guest.
    static void EndingStarts(EndSeat s)
    {
        downLines.Clear();
        typeof(ModEntry).GetMethod("AnnounceHostScene", All).Invoke(ModEntry.Instance, new object[] { Blank<dc.cine.kf.KillKingCinem>() });
        Check(downLines.Count(EndingLine) == Math.Min(1, NetNode.ConnectedClientCount), "the guest hears that the ending plays");
    }

    static void PeerInRun(EndSeat s)
    {
        var peer = ((IDictionary)typeof(NetNode).GetField("_steamClients", All).GetValue(s.Net))[2];
        ((HashSet<object>)typeof(NetNode).GetField("_worldReplayed", All).GetValue(s.Net)).Add(peer);
        Field(peer, "ReadyGeneration", 0L); Field(peer, "ReadyRunSequence", 1);
        Field(s.Net, "_hasRemote", true);
    }

    static void GuestRestart(string scene)
    {
        var s = new EndSeat("together");
        PeerInRun(s);
        if (scene != "none") EndingStarts(s);
        // A reward popup and the walk to the fountain stand between two scenes of one ending.
        RewardPopup(s.Game, scene == "reward popup");
        HeadOut(s.Game, scene == "walk to the fountain");
        if (scene == "credits") s.Game.curCine = Blank<dc.cine.Credits>();
        if (scene == "last scene") s.Game.curCine = Blank<dc.cine.AfterCredits>();
        sceneOpen = scene is "credits" or "last scene";
        downLines.Clear();
        LobbySession.RestartAtGuestRequest(s.Net, 1); EndPump();
        Console.WriteLine($"  hold={s.HeldNode} commands={s.Commands} told=[{string.Join(",", downLines)}]");
        if (scene == "none")
        {
            Check(s.HeldNode == "held" && s.Commands == 1, "a Restart without a scene is accepted");
            return;
        }
        Check(s.HeldNode == "free" && s.Commands == 0 && !s.Net.RestartPending && !s.Game.paused, "the ending goes on");
        Check(downLines.Count(EndingLine) == 1, "the guest is told why nothing restarts");
        LobbySession.RestartAtGuestRequest(s.Net, 1); EndPump();
        Check(downLines.Count(EndingLine) == 2, "each time he asks");
        // The ending finishes and saves the run, then launches the next one for both.
        s.Game.curCine = null; sceneOpen = false;
        s.EndRun(); s.Launch(true, 0.2);
        Check(s.HeldNode == "held" && s.Launches == 0 && !s.Pair.Store.Waiting().Manifest.HasRun, "the finished run is saved and both go on");
        Confirm(s); LobbySession.FinishPairRestart(s.Net); EndPump();
        Check(s.Launches == 1 && endTitles.Count == 0 && !s.Pair.NativeLoadFailed && LobbySession.NetRef == s.Net, "the next run starts");
    }

    // Nothing of the ending is left on the screen, so the host has no story scene to wait for.
    static void GuestRestartAfterBrokenEnding()
    {
        var s = new EndSeat("together");
        PeerInRun(s);
        EndingStarts(s);
        sceneOpen = true;
        downLines.Clear();
        LobbySession.RestartAtGuestRequest(s.Net, 1); EndPump();
        Check(s.HeldNode == "free" && downLines.Count(EndingLine) == 1, "refused while the scene plays");
        sceneOpen = false;
        RewardPopup(s.Game, false); HeadOut(s.Game, false);
        LobbySession.RestartAtGuestRequest(s.Net, 1); EndPump();
        Console.WriteLine($"  hold={s.HeldNode} commands={s.Commands} told=[{string.Join(",", downLines)}]");
        Check(s.HeldNode == "held" && s.Commands == 1 && downLines.Count(EndingLine) == 1, "accepted as soon as it is gone");
    }

    // The body of the partner is a scene of its own on the host. Its native constructor would end the one that is running,
    // and with it the ending of the run.
    static void BodyBesideEnding()
    {
        var body = typeof(RemoteDownedCorpse).GetConstructors(All).Single(c => !c.IsStatic);
        Stub(body, nameof(SceneReplaced));
        try
        {
            var s = new EndSeat("together");
            var ensure = typeof(ModEntry).GetMethod("EnsureRemoteDownedCine", All);
            Field(ModEntry.Instance, "_remoteDownedCines", new Dictionary<int, RemoteDownedCorpse>());
            object Fall(int user)
            {
                var state = Activator.CreateInstance(ensure.GetParameters()[0].ParameterType, true);
                Field(state, "UserId", user);
                return ensure.Invoke(ModEntry.Instance, new[] { state, System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(ensure.GetParameters()[1].ParameterType) });
            }
            EndingStarts(s);
            var scene = s.Game.curCine = Blank<dc.cine.kf.KillKingCinem>();
            var body2 = Fall(2);
            Console.WriteLine($"  during the scene: body={body2 != null} scene ended={scene.destroyed}");
            Check(!scene.destroyed && s.Game.curCine == scene, "the scene goes on");
            s.Game.curCine = null;
            Check(Fall(2) != null, "the body lies there when it is over");
            Check(Fall(3) != null, "and the body of one player does not hold back another's");
        }
        finally { Hooks.Unpatch(body, HarmonyPatchType.Prefix, Hooks.Id); }
    }

    static void OwnBodyBesideEnding()
    {
        // The real start of the body, which the other rows of this driver do without.
        var start = typeof(ModEntry).GetMethod("StartLocalDeadCine", All);
        var body = typeof(DeadBase).GetConstructors(All).Single(c => !c.IsStatic);
        Hooks.Unpatch(start, HarmonyPatchType.Prefix, Hooks.Id);
        Stub(body, nameof(SceneReplaced));
        try
        {
            var s = new EndSeat("together");
            nowMs = 20000;
            object Body() => typeof(ModEntry).GetField("_localDeadCine", All).GetValue(ModEntry.Instance);
            s.Fall();
            EndingStarts(s);
            var scene = s.Game.curCine = Blank<dc.cine.dlcp.KillDookuBeastCinem>(); sceneOpen = true;
            s.LieFor(3000);
            Console.WriteLine($"  during the scene: body={Body() != null} scene ended={scene.destroyed}");
            Check(Down && Body() == null && !scene.destroyed && s.Game.curCine == scene, "the scene goes on");
            s.Game.curCine = null; sceneOpen = false;
            s.LieFor(100);
            Check(Down && Body() != null, "his body lies there when it is over, so the partner can raise him");
        }
        finally { Hooks.Unpatch(body, HarmonyPatchType.Prefix, Hooks.Id); Stub(start, nameof(Skip)); }
    }

    static void AllDownInEnding()
    {
        var s = new EndSeat("together");
        nowMs = 20000;
        s.Fall();
        EndingStarts(s);
        s.PartnerDown();
        void Nothing(string where)
        {
            s.LieFor(6000);
            Console.WriteLine("  " + Seat(s) + $" commands={s.Commands}");
            Check(s.HeldNode == "free" && s.Commands == 0 && !s.Net.RestartPending && endTitles.Count == 0, "nothing restarts " + where);
        }
        s.Game.curCine = Blank<dc.cine.Credits>(); sceneOpen = true;
        Nothing("while a scene plays");
        s.Game.curCine = null; sceneOpen = false;
        RewardPopup(s.Game, true);
        Nothing("behind the reward popup");
        RewardPopup(s.Game, false);
        s.EndRun(); s.Launch(true, 0.2);
        Check(s.HeldNode == "held" && endTitles.Count == 0, "the ending goes on to the next run");
    }

    // Neither a scene nor a popup, and no launch either. Whatever went wrong there, two downed players have no other way on.
    static void AllDownAfterBrokenEnding()
    {
        var s = new EndSeat("together");
        nowMs = 20000;
        s.Fall();
        EndingStarts(s);
        s.PartnerDown(); s.LieFor(6000);
        Console.WriteLine("  " + Seat(s) + $" commands={s.Commands}");
        Check(s.HeldNode == "held" && s.Commands == 1, "the run restarts");
    }

    // A scene can still be disposed by a restart, for example when a time limit ends it. Credits.onDispose would end the run
    // and launch the next one inside the restart's own launch.
    static void RestartDropsScene()
    {
        var prepare = typeof(LobbySession).GetMethod("PrepareCurrentWorldForRestartTransition", All);
        Hooks.Unpatch(prepare, HarmonyPatchType.Prefix, Hooks.Id);
        Stub(typeof(dc.libs.Process), "disposeImmediately", nameof(SceneDisposed));
        try
        {
            var s = new EndSeat("none");
            foreach (dc.GameCinematic scene in new dc.GameCinematic[] { Blank<dc.cine.Credits>(), Blank<dc.cine.EnterTimeKeeperRoomFirst>() })
            {
                sceneEnds = 0;
                scene.onDisposeCb = new HlAction(() => sceneEnds++);
                s.Game.curCine = scene;
                LobbySession.PrepareCurrentWorldForRestartTransition(s.Game);
                Console.WriteLine($"  {scene.GetType().Name}: continued={sceneEnds} curCine={(s.Game.curCine == null ? "none" : "set")}");
                Check(sceneEnds == 0 && s.Game.curCine == null, "the restart is the only launch");
            }
        }
        finally { Stub(typeof(LobbySession), "PrepareCurrentWorldForRestartTransition", nameof(Skip)); }
    }

    static void Followed(EndSeat s, string draft, long captures)
    {
        Console.WriteLine("  " + Seat(s) + $" captures={s.Pair.Captures - captures}");
        Check(endTitles.Count == 1 && LobbySession.NetRef == s.Net && endFinals.Count == 0 && SessionPhase() == "Lobby" && s.HeldNode == "free",
            "the host follows once, his session stays open");
        Check(s.Pair.Captures == captures + 1 && s.Pair.Store.Waiting() is { Manifest.HasRun: true } saved && saved.Hash != draft, "with his world saved once");
        Check(Notices("save failed") == 0 && s.LobbyLine == null && Notices("You follow") <= 1, "and no false alarm");
    }

    static void FollowAfterScene(string then)
    {
        var s = new EndSeat("together");
        using var pair = new EndPair(s);
        var draft = s.Pair.Store.Waiting().Hash;
        long captures = s.Pair.Captures;
        int asked = 0;
        // User.prepareSave refuses while Game.hasCinematic is true.
        endWrite = () => { asked++; savePutOff = sceneOpen; if (!sceneOpen) s.WriteSave(); };
        sceneOpen = true;
        if (then == "in a restart hold") { LobbySession.BeforePairRestart(s.Net, () => { }); pair.RunHost(); EndPump(); Ticks(1); Check(s.Game.paused, "the world waits in the hold"); }
        pair.Leave(host: false); pair.Deliver(); EndPump();
        Ticks(50);
        Console.WriteLine("  during the scene: " + Seat(s) + $" knows={pair.HostKnows} asked={asked} paused={s.Game.paused}");
        Check(endTitles.Count == 0 && s.Pair.Captures == captures && LobbySession._inActualRun, "the scene is not cut off");
        Check(!s.Game.paused && s.HeldNode == "free", "and it can end");
        Check(Notices("save failed") == 0 && Notices("You follow") == 1, "the host reads that his partner has left, and no false save error");
        smokeNotices.ForEach(Fits);
        if (then == "link lost first") s.Partner("gone");
        if (then == "partner back in the lobby") { s.Partner("gone"); s.Partner("lobby"); }
        Ticks(5);
        sceneOpen = savePutOff = false; // Main.update would now write a save that was put off
        Until(() => { LobbySession.TickMenu(0); return endTitles.Count != 0; });
        Ticks(3);
        Followed(s, draft, captures);
    }

    // NET13-GAMEFIXF 1. The scroll has left the floor, and only the choice puts it into the hero. A save in between would lose it.
    static HeroFields SavedHero(EndSeat s) => HeroRecord.Read(s.Pair.Store.Waiting().Files[s.Ids.Local.HeroFile], s.Ids.Local).Fields;
    static void FollowAfterScroll()
    {
        var s = new EndSeat("together");
        using var pair = new EndPair(s);
        long captures = s.Pair.Captures;
        int items = s.Game.hero.inventory.items.length;
        endWrite = s.WriteSave;
        var colour = OpenScroll(s.Game.hero);
        pair.Leave(host: false); pair.Deliver(); EndPump(); Ticks(50);
        Check(endTitles.Count == 0 && s.Pair.Captures == captures && Notices("You follow") == 1 && Notices("save failed") == 0, "the host chooses first, and he reads why he follows");
        scrollOpen = null; s.Game.hero.inventory.items.push(colour); s.Game.hero.computeTiers(); // Confirm
        Until(() => { LobbySession.TickMenu(0); return endTitles.Count != 0; });
        Ticks(3);
        s.Pair.Flush();
        var saved = SavedHero(s);
        Console.WriteLine("  " + Seat(s) + $" items={saved.Inventory.Roots} tier={saved.BrutalityTier}");
        Check(endTitles.Count == 1 && s.Pair.Captures == captures + 1 && saved.Inventory.Roots == items + 1 && saved.BrutalityTier == 4, "he follows once, and the scroll is in the save");
    }
    static void FollowScrollWithCut()
    {
        var s = new EndSeat("together", 1);
        using var pair = new EndPair(s);
        SettledCut(s);
        long captures = s.Pair.Captures;
        OpenScroll(s.Game.hero);
        pair.Leave(host: false); pair.Deliver(); EndPump();
        Until(() => { LobbySession.TickMenu(0); return endTitles.Count != 0; });
        Check(endTitles.Count == 1 && s.Pair.Captures == captures && Notices("save failed") == 0, "the save is written already, so he does not wait");
    }
    static void ScrollInTheSave()
    {
        var game = Player(2);
        var hero = game.hero;
        hero.bonusLife = 5; hero.oldLife = 11; hero.life = 57; hero.curRally = 8.5;
        var before = (hero.inventory.items.length, hero.brutalityTier, hero.life, hero.oldLife, hero.maxLife, hero.bonusLife, hero.curRally);
        HeroFields Save() => NativeHero.Capture(PlayerId.Lan(Guid.NewGuid()), game).Fields;
        var without = Save();
        OpenScroll(hero);
        var with = Save();
        Check(with.Inventory.Roots == without.Inventory.Roots + 1 && with.BrutalityTier == without.BrutalityTier + 1 && with.MaxLife == 142 && with.Life == 79, $"the save has the scroll, its tier and its health ({with.Inventory.Roots}, {with.BrutalityTier}, {with.Life}/{with.MaxLife})");
        Check(before == (hero.inventory.items.length, hero.brutalityTier, hero.life, hero.oldLife, hero.maxLife, hero.bonusLife, hero.curRally) && scrollOpen.controller != null, "the player keeps his health and goes on choosing");
        var loaded = Player(5);
        NativeHero.Hydrate(NativeHero.Capture(PlayerId.Lan(Guid.NewGuid()), game), loaded);
        Check(Enumerable.Range(0, loaded.hero.inventory.items.length).Count(i => loaded.hero.inventory.items.getDyn(i) is InventItem { ammo: 71, posID: -1 }) == 1 &&
            Enumerable.Range(0, loaded.hero.inventory.items.length).All(i => loaded.hero.inventory.items.getDyn(i) is not InventItem { ammo: 70 }), "a Continue has the highlighted colour once and no other");
        scrollOpen.hero = Player(3).hero;
        Check(Save().Inventory.Roots == without.Inventory.Roots, "a choice of another hero is not his");
        scrollOpen.hero = hero; scrollOpen.controller = null;
        Check(Save().Inventory.Roots == without.Inventory.Roots, "nor does one count twice that is confirmed and closes");
    }

    // Level.prepareSave and Hero.prepareSave can refuse for some frames without any scene.
    static void FollowPutOff()
    {
        var s = new EndSeat("together");
        using var pair = new EndPair(s);
        var draft = s.Pair.Store.Waiting().Hash;
        long captures = s.Pair.Captures;
        savePutOff = true;
        pair.Leave(host: false); pair.Deliver(); EndPump();
        Ticks(20);
        Check(endTitles.Count == 0 && Notices("save failed") == 0, "a save that is only put off is no failure");
        s.WriteSave(); s.Pair.Flush(); // Main.update
        Until(() => { LobbySession.TickMenu(0); return endTitles.Count != 0; });
        Followed(s, draft, captures);
    }

    static void FollowRefused()
    {
        var s = new EndSeat("together");
        using var pair = new EndPair(s);
        long captures = s.Pair.Captures;
        pair.Leave(host: false); pair.Deliver(); EndPump(); // writeSave returns true, but the save guard kept nothing
        Ticks(20);
        Console.WriteLine("  " + Seat(s));
        Check(endTitles.Count == 0 && Notices("save failed") == 1 && s.Pair.Captures == captures && LobbySession._inActualRun, "a real refusal is told once and the host stays");
        Check(Notices("Your partner is back in the lobby. Quit to the menu") == 1, "and he reads where his partner is");
    }

    static void FollowDowned()
    {
        var s = new EndSeat("together");
        using var pair = new EndPair(s);
        var draft = s.Pair.Store.Waiting().Hash;
        nowMs = 20000;
        s.Fall(); s.LieFor(3000);
        savePutOff = true; // for as long as he lies there
        pair.Leave(host: false); pair.Deliver(); EndPump();
        for (int i = 0; i < 240 && endTitles.Count == 0; i++) { s.LieFor(50); LobbySession.TickMenu(0); }
        Console.WriteLine("  " + Seat(s));
        Check(endTitles.Count == 1 && LobbySession.NetRef == s.Net && s.Pair.Store.Waiting()?.Hash == draft && !Down, "he does not lie there for ever");
    }

    // The game saves nothing beside a popup (Game.prepareSave). Without this wait the host would lose the whole way out.
    static void FollowAfterPopup()
    {
        var s = new EndSeat("together");
        using var pair = new EndPair(s);
        var draft = s.Pair.Store.Waiting().Hash;
        long captures = s.Pair.Captures;
        int asked = 0;
        endWrite = () => { asked++; savePutOff = popupOpen; if (!popupOpen) s.WriteSave(); };
        nowMs = 20000;
        s.Fall(); s.LieFor(1000);
        popupOpen = true;
        pair.Leave(host: false); pair.Deliver(); EndPump(); Ticks(20);
        Console.WriteLine($"  beside the popup: asked={asked} " + Seat(s));
        Check(endTitles.Count == 0 && asked == 0 && s.Pair.Captures == captures && Notices("save failed") == 0 && Notices("You follow") == 1, "nobody leaves and nothing is saved beside it");
        popupOpen = savePutOff = false;
        Until(() => { LobbySession.TickMenu(0); return endTitles.Count != 0; });
        Ticks(3);
        Console.WriteLine($"  after it: asked={asked}");
        Check(asked == 1, "then he saves once");
        Followed(s, draft, captures);
    }

    // The full cut of a guest who quits together with the host is on disk before his EXIT (SharedLootRun.CompleteDeparture).
    static Guid SettledCut(EndSeat s)
    {
        LiveLoot(s);
        var run = liveLoot.GetValue(null);
        var channel = typeof(SharedLootRun).GetField("channel", All).GetValue(run);
        Field(channel, "scope", "floor");
        var field = typeof(SharedLootRun).GetField("departure", All);
        var departure = Activator.CreateInstance(field.FieldType, All, null, new object[] { s.Pair, s.Net.CurrentPairLink, "floor", 1L, 0L }, null);
        var cut = Guid.NewGuid();
        Field(departure, "Cut", cut); Field(departure, "Saved", true);
        field.SetValue(run, departure);
        s.Pair.Save([2], new("PrisonCourtyard",17,4,2,false,DateTimeOffset.UtcNow.ToString("O"),2,1), NativeHero.Capture(s.Ids.Local, s.Game),
            loot: new(1,17,7), proof: new(cut, new string('a',64)));
        s.Pair.Flush();
        return cut;
    }

    static void FollowWithCut(string then)
    {
        var s = new EndSeat("together", 1);
        using var pair = new EndPair(s);
        SettledCut(s);
        var saved = s.Pair.Store.Waiting().Hash;
        long captures = s.Pair.Captures;
        sceneOpen = true;
        pair.Leave(host: false); pair.Deliver(); EndPump(); Ticks(20);
        Console.WriteLine("  during the scene: " + Seat(s));
        Check(endTitles.Count == 0 && Notices("You follow") == 1 && Notices("save failed") == 0, "the scene is not cut off");
        if (then == "the loot world has moved on") liveLoot.SetValue(null, null);
        if (then == "link lost first") { liveLoot.SetValue(null, null); s.Partner("gone"); }
        Ticks(3);
        sceneOpen = false;
        Until(() => { LobbySession.TickMenu(0); return endTitles.Count != 0; });
        Ticks(3);
        Console.WriteLine("  " + Seat(s));
        Check(endTitles.Count == 1 && LobbySession.NetRef == s.Net && SessionPhase() == "Lobby" && s.Pair.Captures == captures && s.Pair.Store.Waiting()?.Hash == saved,
            "the host follows once with the cut both had settled");
        Check(Notices("save failed") == 0 && s.LobbyLine == null, "and no false alarm");
    }

    // loot: none (an ordinary run), settled (both have the cut of the partner's quit) or not settled.
    static EndSeat EndingSeat(string loot, out Action settle)
    {
        var s = new EndSeat("together", loot == "none" ? 0 : 1);
        settle = () => { if (loot == "settled") SettledCut(s); else if (loot != "none") LiveLoot(s); };
        return s;
    }

    static void FollowAfterEnding(string loot, string gap)
    {
        var s = EndingSeat(loot, out var settle);
        using var pair = new EndPair(s);
        settle();
        EndingStarts(s);
        s.Game.curCine = Blank<dc.cine.Credits>();
        sceneOpen = true;
        pair.Leave(host: false); pair.Deliver(); EndPump();
        Ticks(30);
        s.Game.curCine = null; sceneOpen = false;
        RewardPopup(s.Game, gap == "reward popup"); HeadOut(s.Game, gap != "reward popup");
        Ticks(30);
        Console.WriteLine("  between two scenes: " + Seat(s));
        Check(endTitles.Count == 0 && Notices("You follow") == 1 && Notices("save failed") == 0, "the ending is not cut off, and nobody reads of a failed save");
        s.EndRun();
        var done = s.Pair.Store.Waiting();
        Check(!done.Manifest.HasRun, "the ending saved a finished run");
        s.Launch(true, 0.2);
        Ticks(5);
        Console.WriteLine("  " + Seat(s));
        Check(s.Launches == 0 && endTitles.Count == 1 && LobbySession.NetRef == s.Net && SessionPhase() == "Lobby", "then the host is in the lobby, once");
        Check(s.LobbyLine?.Contains("run is over") == true && s.Pair.Store.Waiting()?.Hash == done.Hash, "with the finished run");
        Check(Notices("save failed") == 0, "and no false alarm");
    }

    // In the King's outfit the last credits end the run, save it and go straight to the title (DoubleHero #10674). The old
    // world runs on while the title fades in. Then it is gone some frames before the title is there (Main #8397, #8398).
    static void FollowToTitle(string loot, string when)
    {
        var s = EndingSeat(loot, out var settle);
        using var pair = new EndPair(s);
        settle();
        int writes = 0;
        endWrite = () => writes++;
        void Exit(string now) { if (when == now) { pair.Leave(host: false); pair.Deliver(); EndPump(); } }
        EndingStarts(s);
        s.Game.curCine = Blank<dc.cine.Credits>();
        sceneOpen = true;
        Exit("in the last scene");
        Ticks(10);
        s.Game.curCine = null; sceneOpen = false;
        s.EndRun();
        if (liveLoot.GetValue(null) is { } run) Field(run, "ending", "finished"); // the Shared Loot run retires with it
        var done = s.Pair.Store.Waiting();
        long captures = s.Pair.Captures;
        Exit("while the title fades in");
        Ticks(20);
        Check(endTitles.Count == 0 && LobbySession._inActualRun, "the game is on its way to the title already");
        s.Game.destroyed = true;
        Ticks(1);
        nativeGame = null;
        Exit("between the world and the title");
        Ticks(3);
        Console.WriteLine("  before the title: " + Seat(s) + $" writes={writes} captures={s.Pair.Captures - captures}");
        LobbySession.TryDisconnectWhenReturningToMainMenu(); // TitleScreen.mainMenu
        Ticks(3);
        Console.WriteLine("  " + Seat(s));
        Check(endTitles.Count == 0 && LobbySession.NetRef == s.Net && SessionPhase() == "Lobby" && !LobbySession._inActualRun, "the host is in the lobby");
        Check(Notices("save failed") == 0 && s.LobbyLine == null, "no false alarm");
        Check(writes == 0 && s.Pair.Captures == captures && s.Pair.Store.Waiting()?.Hash == done.Hash, "the finished run is saved once");
    }

    // PairNativeIO.Save drops every save until the restart has settled (NetNode.PairCheckpointReady).
    static void FollowAfterRestart(bool loading)
    {
        var s = new EndSeat("together");
        using var pair = new EndPair(s);
        var draft = s.Pair.Store.Waiting().Hash;
        long captures = s.Pair.Captures;
        endWrite = () => { if (!s.Net.RestartPending) s.WriteSave(); };
        Field(s.Net, "_restartPending", 1);
        if (loading)
        {
            s.Net.HostLoadingGeneration = 1;
            s.Net.HostLaunchTime = Environment.TickCount64;
            s.Net.RestartPreviousWorld = s.Game;
        }
        nativeGame = null;
        pair.Leave(host: false); pair.Deliver(); EndPump();
        Check(s.Net.IsAlive && s.Net.PairWorldOpen && s.Net.PairPartnerOutside, "partner left for title, link still open");
        Ticks(20);
        nativeGame = s.Game;
        Ticks(20);
        Console.WriteLine("  while it loads: " + Seat(s));
        Check(endTitles.Count == 0 && s.Pair.Captures == captures && Notices("save failed") == 0, "the restart is not cut off, and nobody reads of a failed save");
        s.Net.HostLoadingGeneration = 0;
        s.Net.RestartPreviousWorld = null;
        Field(s.Net, "_restartPending", 0);
        Until(() => { LobbySession.TickMenu(0); return endTitles.Count != 0; });
        Ticks(3);
        Followed(s, draft, captures);
    }

    static void FollowAfterBrokenEnding(string when)
    {
        var s = new EndSeat("together");
        using var pair = new EndPair(s);
        var draft = s.Pair.Store.Waiting().Hash;
        long captures = s.Pair.Captures;
        bool falls = when.EndsWith("falls");
        endWrite = () => { savePutOff = falls || sceneOpen; if (!savePutOff) s.WriteSave(); };
        EndingStarts(s);
        sceneOpen = true;
        void Leave() { pair.Leave(host: false); pair.Deliver(); EndPump(); }
        if (when != "before") { Leave(); Ticks(30); Check(endTitles.Count == 0 && Notices("You follow") == 1, "the ending is not cut off"); }
        if (falls) { nowMs = 20000; s.Fall(); s.LieFor(3000); }
        sceneOpen = false;
        RewardPopup(s.Game, false); HeadOut(s.Game, false);
        if (when == "before") Leave();
        for (int i = 0; i < 200 && endTitles.Count == 0; i++) { if (falls) s.LieFor(50); else System.Threading.Thread.Sleep(5); Ticks(1); }
        Ticks(3);
        if (!falls) { Followed(s, draft, captures); return; }
        Console.WriteLine("  " + Seat(s));
        Check(endTitles.Count == 1 && LobbySession.NetRef == s.Net && SessionPhase() == "Lobby" && !Down, "he does not lie there for ever");
    }
    // The second accept comes in the credits. The ending saves the finished run, and then the player leaves instead of
    // starting the next one.
    static void InviteAfterEnding(string partner)
    {
        var s = new EndSeat(partner);
        Static(typeof(LobbySession), "_inviteConfirmLobby", 0UL);
        LobbySession._pendingOverlayJoinLobbyId = null;
        int writes = 0;
        endWrite = () => { writes++; savePutOff = sceneOpen; };
        EndingStarts(s);
        s.Game.curCine = Blank<dc.cine.Credits>();
        sceneOpen = true;
        LobbySession.HandleSteamOverlayJoinRequest(731); LobbySession.HandleSteamOverlayJoinRequest(731);
        Ticks(20);
        Console.WriteLine("  in the credits: " + Seat(s) + $" writes={writes}");
        Check(endTitles.Count == 0 && writes == 0 && Notices("after this scene") == 1, "the credits are not cut off");
        s.Game.curCine = null; sceneOpen = false;
        s.EndRun(); s.Launch(true, 0.2);
        Ticks(3);
        Console.WriteLine("  " + Seat(s) + $" kept={LobbySession._pendingOverlayJoinLobbyId}");
        Check(s.Launches == 0 && endTitles.Count == 1 && s.HeldNode == "free" && LobbySession._pendingOverlayJoinLobbyId == 731, "the player leaves once, with the invite");
        if (partner == "together") Check(!s.Pair.Store.Waiting().Manifest.HasRun && LobbySession.NetRef == s.Net, "and the finished run is saved");
        LobbySession._pendingOverlayJoinLobbyId = null;
    }

    static void InviteAfterScroll()
    {
        var s = new EndSeat("together");
        Static(typeof(LobbySession), "_inviteConfirmLobby", 0UL);
        LobbySession._pendingOverlayJoinLobbyId = null;
        int writes = 0;
        endWrite = () => { writes++; s.WriteSave(); };
        OpenScroll(s.Game.hero);
        LobbySession.HandleSteamOverlayJoinRequest(731); LobbySession.HandleSteamOverlayJoinRequest(731);
        Ticks(20);
        Check(endTitles.Count == 0 && writes == 0 && Notices("after this scene") == 1, "the choice is not cut off");
        scrollOpen = null;
        Ticks(3);
        Check(endTitles.Count == 1 && writes == 1 && LobbySession._pendingOverlayJoinLobbyId == 731, "then the player saves and leaves once, with the invite");
        LobbySession._pendingOverlayJoinLobbyId = null;
    }

    static void InviteAfterBrokenEnding()
    {
        var s = new EndSeat("together");
        Static(typeof(LobbySession), "_inviteConfirmLobby", 0UL);
        LobbySession._pendingOverlayJoinLobbyId = null;
        int writes = 0;
        endWrite = () => { writes++; s.WriteSave(); };
        EndingStarts(s);
        sceneOpen = true;
        LobbySession.HandleSteamOverlayJoinRequest(731); LobbySession.HandleSteamOverlayJoinRequest(731);
        Ticks(20);
        Check(endTitles.Count == 0 && writes == 0, "the scene is not cut off");
        sceneOpen = false;
        RewardPopup(s.Game, false); HeadOut(s.Game, false);
        Ticks(3);
        Console.WriteLine("  " + Seat(s) + $" writes={writes} kept={LobbySession._pendingOverlayJoinLobbyId}");
        Check(endTitles.Count == 1 && writes == 1 && LobbySession._pendingOverlayJoinLobbyId == 731, "then the player saves and leaves once, with the invite");
        LobbySession._pendingOverlayJoinLobbyId = null;
    }

    static LevelExitSync ExitCounter()
    {
        var sync = Blank<LevelExitSync>();
        foreach (var name in new[] { "_activePlayerIds", "_activePlayerScratchIds", "_playerStates", "_stalePlayerIds" })
        {
            var field = typeof(LevelExitSync).GetField(name, All);
            field.SetValue(sync, Activator.CreateInstance(field.FieldType));
        }
        return sync;
    }

    static void ExitCount(string partner, int loot, int players)
    {
        var s = new EndSeat(partner, loot);
        if (partner == "none")
        {
            var peer = new NetNode.SteamClientConnection(new Steamworks.CSteamID(42), 2);
            peer.TryCompleteHandshake();
            ((IDictionary)typeof(NetNode).GetField("_steamClients", All).GetValue(s.Net))[2] = peer;
            Field(s.Net, "_connectedClientCount", 1);
        }
        if (partner is not "gone") ModEntry.clientIds[0] = 2; // his avatar outlives his way to the title
        var peers = typeof(CoopSyncFixes).GetMethod("ReadExitPeers", All).Invoke(null, new object[] { s.Net });
        var ids = (HashSet<int>)peers.GetType().GetField("Ids", All).GetValue(peers);
        // Without part 19 the coordinator counts by itself.
        var sync = ExitCounter();
        sync.RefreshActivePlayers(s.Net);
        int plain = sync.ComputeExpectedPlayerCount(s.Net);
        Console.WriteLine($"  partner={partner} counted=[{string.Join(",", ids.OrderBy(x => x))}] plain={plain} clients={NetNode.ConnectedClientCount} together={Together(s.Net)}");
        Check(ids.Count == players && ids.Contains(1), $"{players} at the exit");
        Check(plain == players, "the same count without the membership patch");
    }

    // In Shared Loot a host without his partner makes no save. The line that sends him to the menu says what that costs.
    static string PartnerWaits(int loot, bool russian) => loot == 0
        ? russian ? "Напарник снова в лобби. Выйдите в меню, чтобы продолжить вместе." : "Your partner is back in the lobby. Quit to the menu to go on together."
        : russian ? "Напарник снова в лобби. Выйдите в меню, и вы продолжите вместе с последнего общего сохранения."
            : "Your partner is back in the lobby. Quit to go on together from the last shared save.";

    static void PartnerBack()
    {
        Stub(typeof(NetNode), "StartPair", nameof(Skip));
        try
        {
            foreach (int loot in new[] { 0, 1 })
            foreach (bool russian in new[] { false, true })
            {
                var s = new EndSeat("lobby", loot);
                smokeRussian = russian;
                smokeNotices.Clear();
                LobbySession.NotifyRemoteConnected(NetRole.Host);
                EndPump(); Ticks(3);
                Console.WriteLine($"  notices=[{string.Join(" | ", smokeNotices)}]");
                Check(Notices(PartnerWaits(loot, russian)) == 1 && smokeNotices.Count == 1 && endTitles.Count == 0, "one line, and the run goes on");
                smokeNotices.ForEach(Fits);
                smokeRussian = false;
                endWorker?.TrySetResult();
                PairMode.Leave();
                if (!PairMode.Retiring.Wait(10000)) throw new Exception("pair session did not retire");
            }
            // On a manual slot he joins the running world itself.
            var slot = new EndSeat("none");
            smokeNotices.Clear();
            LobbySession.NotifyRemoteConnected(NetRole.Host);
            EndPump();
            Check(Notices("back in the lobby") == 0, "a manual slot says nothing");
        }
        finally { Hooks.Unpatch(typeof(NetNode).GetMethod("StartPair", All), HarmonyPatchType.Prefix, Hooks.Id); }
    }

    // The reconnected guest and the real exchange of both PCs. The host's window is closed until he leaves his run.
    static void HostStillInRun()
    {
        var a = PlayerId.Steam(0x0110000100000000UL + 39734273UL);
        var b = PlayerId.Steam(0x0110000100000000UL + 39734274UL);
        string path = System.IO.Path.Combine(root, Guid.NewGuid().ToString("N"));
        var wire = new Queue<(bool ToHost, string Line)>();
        PairSession host = null, guest = null;
        PairExchange End(bool left, PlayerId local) => new(left, new(left, local, p => new(local, p)),
            p => left ? host ??= new PairSession(new PairStore(System.IO.Path.Combine(path, "host"), p, TwinCells.Startup.EnvironmentPins.HlbootSha256), true)
                      : guest ??= new PairSession(new PairStore(System.IO.Path.Combine(path, "guest"), p, TwinCells.Startup.EnvironmentPins.HlbootSha256), false),
            line => wire.Enqueue((!left, line)), _ => { }, (_, reply) => reply(null), (_, _) => { }, _ => { });
        using var h = End(true, a); using var g = End(false, b);
        void Drain() { for (int n = 0; wire.TryDequeue(out var frame); n++) { if (n > 2000) throw new Exception("PAIR did not quiesce"); (frame.ToHost ? h : g).Receive(frame.Line); } }
        var waits = typeof(PairExchange).GetProperty("PartnerInWorld", All);
        Check(waits != null, "the guest can tell a host in his run from one in the lobby");
        h.CloseBoundary(); // StartPair of a host whose run goes on
        h.Start(); g.Start(); Drain();
        Console.WriteLine($"  host in the run: guest={g.View.Status} waits={waits.GetValue(g)}");
        Check((bool)waits.GetValue(g) && g.View.Status != PairCopy.Error, "the guest waits for a host in his run");
        h.AtTitle(); Drain();
        Console.WriteLine($"  host in the lobby: guest={g.View.Status} host={h.View.Status} waits={waits.GetValue(g)}");
        Check(!(bool)waits.GetValue(g) && g.View.Status == PairCopy.Ready && h.View.Status == PairCopy.Ready, "both can start when he is back");
    }

    static void RefusedLootExit(bool russian)
    {
        var s = new EndSeat("together", 1);
        smokeRussian = russian;
        LiveLoot(s);
        using var pair = new EndPair(s);
        Field(s.Worker.Current, "<PlaysSharedLoot>k__BackingField", true);
        Check(s.Net.LootLink != null, "the shared run is linked");
        pair.Leave(host: false); pair.Deliver(); EndPump(); Ticks(3);
        Console.WriteLine("  " + Seat(s) + $" knows={pair.HostKnows} lootLink={(s.Net.LootLink == null ? "none" : "set")}");
        Check(endTitles.Count == 0 && pair.HostKnows && Notices(russian ? "сохранение не удалось" : "save failed") == 1, "without a shared cut the host stays and is told");
        Check(Notices(PartnerWaits(1, russian)) == 1, "and he reads where his partner is, and what the way there costs");
        smokeNotices.ForEach(Fits);
        smokeRussian = false;
        // He walks on alone. No door of any later floor may wait for an answer of the partner in the lobby.
        Check(s.Net.LootLink == null, "the loot of this run no longer waits for the partner");
        var run = liveLoot.GetValue(null);
        Check((bool)typeof(SharedLootRun).GetProperty("PartnerGone", All).GetValue(run), "and neither do its doors");
    }
}
