using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using dc.en;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using HarmonyLib;
using TwinCells.Pairs;

// NET13 XFIX2B. What is left of a partner and of a world after they are gone: lines that still wait for a hero update (Y5) and
// the body of a partner who is in the lobby while the host plays on (Y6). Rows of Test-PairRunEnd, on its two seats.
public static partial class PairNativeFixture
{
    static readonly List<int> goneBodies = new(), askedBodies = new();

    public static bool BodyGone(int __0) { goneBodies.Add(__0); ModEntry.clients[__0] = null; return false; }
    public static bool BodyAsked(int __0, ref GhostKing __result) { askedBodies.Add(__0); __result = null; return false; }
    public static bool GuardOff(ref bool __result) { __result = false; return false; }
    public static bool Fell(int __1) { smokeNotices.Add("player " + __1 + " fell!"); return false; }

    static void GoneRows(Action<string, Action> row)
    {
        var fell = typeof(ModEntry).GetMethod("NotifyRemotePlayerDowned", All);
        Hooks.Unpatch(fell, HarmonyPatchType.Prefix, Hooks.Id);
        Stub(fell, nameof(Fell));
        Stub(typeof(ModEntry), "DisposeClientSlot", nameof(BodyGone));
        Stub(typeof(ModEntry), "EnsureClientKingSlot", nameof(BodyAsked));
        Stub(typeof(ModEntry), "get_IsRemoteKingTransitionActive", nameof(GuardOff));
        Stub(typeof(ModEntry), "get_IsRemoteKingCreationBlocked", nameof(GuardOff));
        foreach (var name in new[] { "awake", "initDone", "bonusLife", "radius" }) Properties(typeof(Hero).GetProperty(name, All).DeclaringType, name);
        Stub(typeof(ModEntry), "TryGetReadyLocalHero", nameof(ReadyHero));
        foreach (var name in new[] { "SendHeroCoords", "ApplyPendingSkins", "UpdateGhostHeads" }) Stub(typeof(ModEntry), name, nameof(Skip));
        Stub(typeof(GhostHero), "UpdateLabels", nameof(Skip));
        // The options of the run that is started again. This heap has no native fields for them.
        foreach (var name in new[] { "ResolveCurrentRunIsCustom", "ResolveCurrentRunStreamEnabled" }) Stub(typeof(GameDataSync), name, nameof(GuardOff));
        void Row(string name, Action body) => row(name, () =>
        {
            goneBodies.Clear(); askedBodies.Clear();
            try { body(); }
            finally { Array.Clear(ModEntry.clients); Array.Clear(ModEntry.clientIds); LobbySession._role = LobbySession._role == NetRole.None ? NetRole.Host : LobbySession._role; }
        });
        foreach (bool report in new[] { false, true })
            Row($"Y5 the host is at the title and starts again, a report of the downed guest in the gap={report}", () => HostTitleGap(report));
        Row("Y5 the host presses Restart while the guest lies down", RestartGap);
        Row("Y5 the guest quits while the host lies down", GuestTitleGap);
        Row("Y5 a guest who starts the next run after the host keeps the lines of the new world", GuestStartsLate);
        foreach (bool late in new[] { false, true })
            Row($"Y4 the guest quits from a pause menu, a scene has started behind it={late}", () => QuitBehindScene(late));
        foreach (string partner in new[] { "stands", "lies down" })
        foreach (bool scene in new[] { false, true })
            Row($"Y6 the host plays on without his partner, who {partner} beside him, a scene of the host is open={scene}", () => HostAlone(partner, scene));
        Row("Y6 control: a partner in this world keeps his body", PartnerStays);
        Row("LAST8 hero wrapper changes during combat", HeroRewrapped);
        Row("Y6 both report their health again in the next world", HealthOfNextWorld);
        Row("Y5 both continue on the same passage, and the partner chooses there again", GateOfNextWorld);
    }

    // ModEntry.TryGetReadyLocalHero is false for as long as Game.curCine is set.
    public static bool ReadyHero(ref Game __0, ref Hero __1, ref bool __result) { __0 = nativeGame; __1 = nativeGame.hero; __result = !sceneOpen; return false; }
    // The part of ModEntry.OnFrameUpdate that places the partner. The presenters of a scene are patches of parts 4 and 19.
    static void PresentFrame() => typeof(ModEntry).GetMethod("RunFramePresence", All).Invoke(ModEntry.Instance, null);

    // One decoded line of every kind waits in the queues of this node. They are found by their type, so none is left out.
    static IEnumerable<(string Name, IList Items)> Queues(NetNode net) =>
        from f in typeof(NetNode).GetFields(All)
        where !f.IsStatic && f.Name.StartsWith("_pending") && f.FieldType.IsGenericType && f.FieldType.Name is "PendingQueue`1" or "LatestValueQueue`2"
        select (f.Name, (IList)f.FieldType.GetField("_items", All).GetValue(f.GetValue(net)));
    static void FillQueues(NetNode net)
    {
        foreach (var (_, items) in Queues(net))
        {
            var kind = items.GetType().GetGenericArguments()[0];
            items.Add(kind == typeof(string) ? "PrisonStart|roomGiant" : Activator.CreateInstance(kind));
        }
    }
    static string Waiting(NetNode net) => string.Join(",", Queues(net).Where(q => q.Items.Count != 0).Select(q => q.Name[8..]));
    static int Downs(NetNode net) => Queues(net).Single(q => q.Name == "_pendingPlayerDownStates").Items.Count;

    static bool GuestLine(NetNode net, string line)
    {
        bool blocked = (bool)typeof(NetNode).GetMethod("PairWorldBlocked", All).Invoke(net, new object[] { net.CurrentPairLink?.Peer, line });
        if (!blocked) net.HandleLine(line, 2, out _);
        return !blocked;
    }
    static IDictionary Fallen => (IDictionary)typeof(ModEntry).GetField("_remoteDowned", All).GetValue(ModEntry.Instance);
    // The two steps of ModEntry.UpdateFakeDeathFlow that read the partner's reports.
    static void HeroUpdate(NetNode net)
    {
        ModEntry.Instance.ConsumeRemoteDownedStates(net);
        typeof(ModEntry).GetMethod("PruneRemoteDownedStates", All).Invoke(ModEntry.Instance, new object[] { net });
    }
    static void NextWorldUpdate(EndSeat s)
    {
        var next = nativeGame = Player(3); LinkWorld(next);
        ModEntry.Instance.game = next; ModEntry.me = next.hero;
        smokeNotices.Clear();
        HeroUpdate(s.Net);
        Console.WriteLine($"  first hero update of the next world: fallen={Fallen.Count} notices=[{string.Join(" | ", smokeNotices)}]");
        Check(Fallen.Count == 0 && Notices("fell!") == 0, "nobody lies down in the next world");
    }

    static void HostTitleGap(bool report)
    {
        nowMs = 20000;
        var s = new EndSeat("together");
        string level = s.Game.curLevel.map.id.ToString(), down = $"PDOWN|2|1|480|240|{level}";
        Check(GuestLine(s.Net, "LEVEL|2|" + level) && GuestLine(s.Net, down), "the guest reports");
        HeroUpdate(s.Net);
        Console.WriteLine($"  in the run: fallen={Fallen.Count} notices=[{string.Join(" | ", smokeNotices)}]");
        Check(Fallen.Count == 1 && Notices("fell!") == 1, "the guest lies on the floor");
        // After the last hero update the title still drains the inbox (TitleMenuHooks, PumpTitlePresence).
        if (report) { nowMs += 400; GuestLine(s.Net, down); FillQueues(s.Net); }
        Console.WriteLine($"  at the title: waiting=[{Waiting(s.Net)}]");
        nativeGame = null;
        LobbySession.TryDisconnectWhenReturningToMainMenu();
        EndPump();
        Console.WriteLine($"  in the lobby: phase={SessionPhase()} waiting=[{Waiting(s.Net)}]");
        Check(SessionPhase() == "Lobby" && LobbySession.NetRef == s.Net, "the host is in the pair lobby");
        Check(Waiting(s.Net) == "", "no line of the ended world may wait for the next one");
        if (report) Check(!s.Net.TryGetDownedRoom(2, long.MaxValue, out _, out _), "and the partner is not marked as fallen");
        NextWorldUpdate(s);
    }

    static void RestartGap()
    {
        nowMs = 20000;
        var s = new EndSeat("together");
        PeerInRun(s);
        string level = s.Game.curLevel.map.id.ToString(), down = $"PDOWN|2|1|480|240|{level}";
        GuestLine(s.Net, "LEVEL|2|" + level); GuestLine(s.Net, down); HeroUpdate(s.Net);
        Check(Fallen.Count == 1, "the guest lies on the floor");
        s.Launch(null, null, reachesNewGame: false);
        Confirm(s); LobbySession.FinishPairRestart(s.Net);
        nowMs += 400;
        if (!s.Net.RestartPending) GuestLine(s.Net, down);
        FillQueues(s.Net);
        Field(s.Net, "_restartPending", 0); // the fixture opens the boundary in User.newGame
        endPreviousLive = false; endThrough = true;
        nativeGame = null; // Main.transition has dropped the old world
        try { GameDataSync.user_hook_new_game((_, _, _, _, _, _) => throw new RestartRoute("native"), Blank<dc.User>(), 41, null, false, false, Blank<dc.LaunchMode.NewGame>()); }
        catch (Exception) { } // the fixture has no native User. The hook has let the old world go by then
        finally { endThrough = false; }
        Check(ModEntry.me == null, "User.newGame has let the old world go");
        Console.WriteLine($"  the new world begins: waiting=[{Waiting(s.Net)}]");
        Check(Waiting(s.Net) == "", "no line of the ended world may wait for the next one");
        NextWorldUpdate(s);
    }

    static EndSeatEntry GuestSeat(out NetNode net, bool playing)
    {
        endTitles.Clear(); smokeNotices.Clear();
        net = Node(false);
        Field(net, "ID", 2); Field(net, "_hasRemote", true);
        var game = nativeGame = Player(5);
        LinkWorld(game);
        var entry = new EndSeatEntry(net, NetRole.Client, game);
        LobbySession._role = NetRole.Client;
        RunLaunchCoordinator.OnRoleChanged(NetRole.None, NetRole.Client);
        PairMode.Request();
        PairMode.Bind(System.IO.Path.Combine(root, Guid.NewGuid().ToString("N")), new(PlayerId.Lan(Guid.NewGuid()), PlayerId.Lan(Guid.NewGuid())), false);
        SetLink(net, new NetNode.PairLink(null) { Worker = InlineWorker(LiveExchange(playing), out endWorker), Boundary = null });
        LobbySession._inActualRun = true;
        return entry;
    }

    static void GuestTitleGap()
    {
        nowMs = 20000;
        GuestSeat(out var net, true);
        FillQueues(net);
        nativeGame = null;
        LobbySession.TryDisconnectWhenReturningToMainMenu();
        EndPump();
        Console.WriteLine($"  guest in the lobby: session={(LobbySession.NetRef == net ? "open" : "ended")} waiting=[{Waiting(net)}]");
        Check(LobbySession.NetRef == net && Waiting(net) == "", "no line of the ended world may wait for the next one");
    }

    // The host can be some seconds ahead. What he says about the new world is already here when the guest's old one ends.
    static void GuestStartsLate()
    {
        nowMs = 20000;
        GuestSeat(out var net, true);
        FillQueues(net);
        var all = Waiting(net);
        ModEntry.ForgetEndedWorld(); // User.newGame
        Console.WriteLine($"  the guest's new run begins: waiting=[{Waiting(net)}]");
        Check(Downs(net) == 0 && !Waiting(net).Contains("Revive"), "who lay down is forgotten");
        Check(Waiting(net) == all.Replace("PlayerDownStates,", "").Replace("PlayerReviveRequests,", ""), "and nothing else is lost");
    }

    // The game puts the save of this quit off (Main.waitToSave), so the mod's save hook never takes the guest's hero. Without him
    // nobody can confirm what the host saves on his way out.
    static int kept;
    public static bool HeroKept() { kept++; return false; }
    static void QuitBehindScene(bool late)
    {
        nowMs = 20000;
        GuestSeat(out _, true);
        Stub(typeof(PairNativeIO), "CaptureDepartingGuest", nameof(HeroKept));
        try
        {
            kept = 0;
            var main = Blank<dc.Main>(); main.waitToSave = late;
            int left = 0;
            dc.Hook_Main.orig_transition title = (_, _, _, _, _, _) => left++;
            typeof(LobbySession).GetMethod("OnClientLaunchTransition", All).CreateDelegate<dc.Hook_Main.hook_transition>()(title, main, null, null, HaxeProxy.Runtime.Ref<bool>.Null, null, default);
            Console.WriteLine($"  left={left} kept={kept}");
            Check(left == 1 && kept == (late ? 1 : 0), late ? "his hero is kept" : "the save itself has kept his hero");
        }
        finally { Hooks.Unpatch(typeof(PairNativeIO).GetMethod("CaptureDepartingGuest", All), HarmonyPatchType.Prefix, Hooks.Id); }
    }

    static GhostKing Body(EndSeat s)
    {
        foreach (var name in new[] { "_pendingClientDisposeTicks", "_remoteLastDoorMarkers" })
        {
            var field = typeof(ModEntry).GetField(name, All);
            field.SetValue(ModEntry.Instance, Activator.CreateInstance(field.FieldType));
        }
        ModEntry._ghost = Blank<GhostHero>();
        Field(ModEntry.Instance, "_ghostOwnerGame", s.Game); Field(ModEntry.Instance, "_ghostOwnerHero", s.Game.hero);
        s.Game.hero.awake = s.Game.hero.initDone = true;
        var body = Blank<GhostKing>();
        body._targetable = true;
        ModEntry.clients[0] = body; ModEntry.clientIds[0] = 2;
        string level = s.Game.curLevel.map.id.ToString();
        GuestLine(s.Net, "LEVEL|2|" + level);
        Check(GuestLine(s.Net, $"2|480|240|1|{level}|5"), "the partner's pose");
        return body;
    }

    static int ghostDisposals;
    public static bool CountGhostDisposal() { ghostDisposals++; return false; }
    static void HeroRewrapped()
    {
        var s=new EndSeat("none");
        var entry=ModEntry.Instance;
        var old=Blank<Hero>();
        Set(old,s.Game.hero.HashlinkPointer.ToInt32(),"pointer");
        ModEntry._ghost=Blank<GhostHero>();
        Field(entry,"_ghostOwnerGame",s.Game); Field(entry,"_ghostOwnerHero",old);
        Field(entry,"_ghostBootstrapNet",s.Net);
        var dispose=typeof(ModEntry).GetMethod("DisposeCoopGhostRuntime",All);
        Stub(dispose,nameof(CountGhostDisposal)); // stop before touching a renderer
        var tick=typeof(ModEntry).GetMethod("EnsureCoopRuntimeBootstrap",All).CreateDelegate<Action>(entry);
        try
        {
            ghostDisposals=0;
            tick();
            int same=ghostDisposals;
            Field(entry,"_ghostOwnerHero",Blank<Hero>());
            tick();
            Check(same==0 && ghostDisposals==1,$"same native hero disposals={same}, different hero={ghostDisposals-same}");
        }
        finally { Hooks.Unpatch(dispose,HarmonyPatchType.Prefix,Hooks.Id); ModEntry._ghost=null; }
    }

    static void HostAlone(string partner, bool scene)
    {
        nowMs = 20000;
        var s = new EndSeat("together", 1);
        LiveLoot(s);
        using var pair = new EndPair(s);
        Field(s.Worker.Current, "<PlaysSharedLoot>k__BackingField", true);
        var body = Body(s);
        string level = s.Game.curLevel.map.id.ToString(), down = $"PDOWN|2|1|480|240|{level}";
        if (partner == "lies down") { GuestLine(s.Net, down); HeroUpdate(s.Net); Check(Fallen.Count == 1, "he lies beside the host"); }
        PresentFrame();
        Check(goneBodies.Count == 0 && ModEntry.clients[0] == body && askedBodies.Count == 1, "he has a body while he is here");
        Check(s.Net.TryGetRemoteHpSnapshots(out _), "and his health is on the HUD");
        try
        {
            sceneOpen = scene; // it can last for as long as the host reads
            // No settled cut: the host cannot follow and stays in the run.
            pair.Leave(host: false); pair.Deliver(); EndPump(); Ticks(3);
            Check(endTitles.Count == 0 && s.Net.PairPartnerOutside && s.Net.PartnerAtTitle, "the host plays on alone");
            askedBodies.Clear();
            if (!scene) HeroUpdate(s.Net); // the frame of the scene has none
            PresentFrame();
            Console.WriteLine($"  first frame alone: targetable={body._targetable} disposed={goneBodies.Count} fallen={Fallen.Count}");
            Check(!body._targetable, "no enemy may aim at him from now on");
            Check(Fallen.Count == 0, "and he does not lie there any more");
            System.Threading.Thread.Sleep(320); // ClientDisposeTransitionSeconds
            for (int i = 0; i < 3; i++) PresentFrame();
            Console.WriteLine($"  after the walk-out: body={(ModEntry.clients[0] == null ? "gone" : "there")} disposed={goneBodies.Count} asked={askedBodies.Count}");
            Check(ModEntry.clients[0] == null && goneBodies.Count == 1 && askedBodies.Count == 0, "his body is gone and does not come back in this world");
            Check(!s.Net.TryGetRemoteHpSnapshots(out _), "his name and his health are off the HUD");
        }
        finally { sceneOpen = false; }
        smokeNotices.Clear();
        GuestLine(s.Net, down); // on its way when he left
        HeroUpdate(s.Net);
        Console.WriteLine($"  fallen={Fallen.Count} notices=[{string.Join(" | ", smokeNotices)}]");
        Check(Fallen.Count == 0 && Notices("fell!") == 0, "nobody lies there");
        // The next accepted PLAY and his first pose in the new world.
        typeof(PairExchange).GetField("PartnerLeft", All).SetValue(s.Worker.Current, false);
        s.Net.ClearRemoteRoomMarkers();
        PresentFrame();
        Check(askedBodies.Count == 0, "not before his first pose");
        GuestLine(s.Net, "LEVEL|2|" + level); GuestLine(s.Net, $"2|500|240|1|{level}|6");
        PresentFrame();
        Console.WriteLine($"  together again: asked=[{string.Join(",", askedBodies)}]");
        Check(askedBodies.SequenceEqual(new[] { 0 }) && s.Net.TryGetRemoteHpSnapshots(out _), "then he has a body and a health bar again");
    }

    static void PartnerStays()
    {
        nowMs = 20000;
        var s = new EndSeat("together", 1);
        using var pair = new EndPair(s);
        var body = Body(s);
        for (int i = 0; i < 3; i++) { PresentFrame(); System.Threading.Thread.Sleep(160); }
        Check(goneBodies.Count == 0 && ModEntry.clients[0] == body && body._targetable && askedBodies.Count == 3, "nothing changes for him");
    }

    // A player reports his health when it changes. While the host plays on alone his partner in the lobby drops the reports, so
    // the health that they saw last can be any value, and the same value at the next start was never reported again.
    static void HealthOfNextWorld()
    {
        nowMs = 20000;
        var s = new EndSeat("together");
        var type = typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI);
        var ui = (DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        var slots = type.GetField("_slots", All); slots.SetValue(ui, Array.CreateInstance(slots.FieldType.GetElementType(), 0));
        Field(ui, "_boundNet", s.Net); Field(ui, "_lastHostConnectedClientCount", NetNode.ConnectedClientCount);
        var instance = type.GetField("_instance", All); var before = instance.GetValue(null);
        instance.SetValue(null, ui);
        string[] Reports(Game game) { downLines.Clear(); ui.KingLifeUpdate(game.hero); return downLines.Where(l => l.StartsWith("HP|")).ToArray(); }
        try
        {
            var first = Reports(s.Game);
            Check(first.Length == 1 && Reports(s.Game).Length == 0, "he reports his health once");
            Check(GuestLine(s.Net, "HP|2|35|100|35|0|0") && s.Net.TryGetRemoteHP(out int life, out _, out _, out _, out _) && life == 35, "his partner has lost blood");
            nativeGame = null;
            LobbySession.TryDisconnectWhenReturningToMainMenu(); EndPump();
            Check(SessionPhase() == "Lobby", "both are in the pair lobby");
            s.Link(true); // the next PLAY
            var next = nativeGame = Player(2); LinkWorld(next);
            bool known = s.Net.TryGetRemoteHpSnapshots(out var seen) && seen.Any(p => p.MaxLife > 0);
            var again = Reports(next);
            Console.WriteLine($"  next world: health of the partner known={known} own report=[{string.Join(",", again)}] first=[{string.Join(",", first)}]");
            Check(!known, "the health of the ended world is not shown in the next one");
            Check(again.SequenceEqual(first), "he reports it again, although it is the same");
            Check(GuestLine(s.Net, "HP|2|100|100|100|0|0") && s.Net.TryGetRemoteHpSnapshots(out seen) && seen.Single().Life == 100, "and his partner's report fills the bar");
        }
        finally { instance.SetValue(null, before); }
    }

    // Part 30: Guillain's door waits until the partner is done there, too. The entry save of a passage is older than his choice.
    static void GateOfNextWorld()
    {
        nowMs = 20000;
        const string level = "T_Courtyard";
        var gate = typeof(CoopTransitionGatePatch);
        object State(string name) => gate.GetField(name, All).GetValue(null);
        object Call(string name, params object[] args) => gate.GetMethod(name, All).Invoke(null, args);
        var entries = (IDictionary)State("Entries"); var done = (IList)State("PartnerDone");
        var line = new object[] { $"CPTG1|D|2|{level}|0|PerkMaster|79:28|1", null };
        Check((bool)typeof(CoopTransitionGateRules).GetMethod("TryParse", All).Invoke(null, line), "the partner's DONE");
        var key = line[1].GetType().GetField("Key", All).GetValue(line[1]);
        var s = new EndSeat("together");
        // The host is done at the door. What does it do?
        string Door()
        {
            Call("EnsureSession", s.Net); Call("EnsureLevel", level);
            s.Net.HandleLine("LEVEL|2|" + level, 2, out _);
            Call("UpdatePartner", s.Net, level, 1000L);
            gate.GetField("PartnerSeenMs", All).SetValue(null, Environment.TickCount64); // he has the part as well
            var entry = Activator.CreateInstance(gate.GetNestedType("Entry", All), true);
            Field(entry, "Key", key); Field(entry, "LocalDone", true); Field(entry, "LastWantOpen", true);
            entries["host"] = entry;
            var decide = new[] { Call("InputsFor", s.Net, entry, true), null };
            typeof(CoopTransitionGateRules).GetMethod("Decide", All).Invoke(null, decide);
            return (string)decide[1];
        }
        Check(Door() == "waiting", "the door waits for the partner");
        done.Add(key);
        Check(Door() == "partner-done", "and opens when he is done");
        nativeGame = null;
        LobbySession.TryDisconnectWhenReturningToMainMenu(); EndPump();
        Check(SessionPhase() == "Lobby", "both are in the pair lobby");
        int repeated = entries.Count; // sent every 500 ms, for as long as the entry stays
        s.Link(true);
        string reason = Door();
        Console.WriteLine($"  next world: door={reason} own DONE repeated={repeated}");
        Check(repeated == 0, "this PC does not call its player done before he has chosen again");
        Check(reason == "waiting", "and the door waits for the partner again");
        Call("EnsureSession", new object[] { null });
    }
}
