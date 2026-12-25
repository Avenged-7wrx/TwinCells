using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.en.inter.door;
using dc.level;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using DeadCellsMultiplayerMod.PortableCore;
using HarmonyLib;
using ModCore.Mods;
using Serilog;
using Rand = dc.libs.Rand;
using Type = System.Type;

// Game-owned objects and orig delegates live in this CLR. Transport uses the
// mod's fully initialized, transportless warmup node (no socket or Steam SDK).
public static class SessionTeardown
{
    const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static readonly Harmony Hooks = new("TwinCells.Offline.SessionTeardown");
    static readonly HashSet<Delegate> readAheadHooks = new();
    static readonly Type Entry = typeof(ModEntry), Lobby = typeof(LobbySession);
    static ModEntry mod;
    static string folder, levelId;
    static int failures, seedWaits, graphWaits, downs, pauses, deaths, saves, levelLoads, graphLoads, customPreparations;
    static bool fullWait;
    static double randSeed;
    static ItemMetaManager itemMeta;

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static void Check(bool ok, string detail)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + detail);
        if (!ok) failures++;
    }
    sealed class SlowSink : Serilog.Core.ILogEventSink
    {
        internal volatile int Written;
        public void Emit(Serilog.Events.LogEvent e)
        {
            if (!e.MessageTemplate.Text.StartsWith("[NetTraffic] PERF")) return;
            System.Threading.Thread.Sleep(400);
            Written++;
        }
    }
    static object Call(Type t, object target, string name, params object[] args) =>
        t.GetMethod(name, All).Invoke(target, args);
    static void Patch(Type t, string method, string prefix) =>
        Hooks.Patch(AccessTools.GetDeclaredMember(t.GetMethod(method, All)), new HarmonyMethod(typeof(SessionTeardown), prefix));
    static bool Skip() => false;
    // A save is refused while u.mainGame.hero.focused cannot be read, so give the saved user a hero of its own.
    internal static readonly User SaveUser = Blank<User>();
    static readonly Game saveGame = Blank<Game>();
    static readonly Hero saveHero = Blank<Hero>();
    static bool ReadSaveGame(User __instance, ref Game __result)
    {
        if (!ReferenceEquals(__instance, SaveUser)) return true;
        __result = saveGame;
        return false;
    }
    static bool ReadSaveHero(Game __instance, ref Hero __result)
    {
        if (!ReferenceEquals(__instance, saveGame)) return true;
        __result = saveHero;
        return false;
    }
    static bool AddReadAheadHook(Delegate __0)
    {
        if (PrivateRole != NetRole.Client || ModEntry._net == null ||
            ModEntry._net != LobbySession.NetRef || !readAheadHooks.Add(__0))
            throw new Exception("Client read-ahead hook added without its owner or added twice");
        return false;
    }
    static bool RemoveReadAheadHook(Delegate __0)
    {
        if (!readAheadHooks.Remove(__0)) throw new Exception("Unmatched read-ahead hook removal");
        return false;
    }
    static bool Logger(ref ILogger __result) { __result = Log.Logger; return false; }
    static bool MainClass(ref dc._Main __result) { __result = Blank<dc._Main>(); return false; }
    static bool Localize(string __0, ref string __result) { __result = __0; return false; }
    static bool LevelName(ref dc.String __result) { __result = Blank<dc.String>(); return false; }
    static bool Text(ref string __result) { __result = levelId; return false; }
    static bool ReadSeed(ref double __result) { __result = randSeed; return false; }
    static bool WriteSeed(double __0) { randSeed = __0; return false; }
    static bool Graph(ref LevelStruct __result) { __result = Blank<LevelStruct>(); return false; }
    static bool Downed() { downs++; return false; }
    static void PreparingCustomUser() { customPreparations++; }
    static bool ReadItemMeta(ref ItemMetaManager __result) { __result = itemMeta; return false; }
    static bool WriteItemMeta(ItemMetaManager __0) { itemMeta = __0; return false; }
    static void SeedWait(ref int __2, ref int __3) { seedWaits++; if (!fullWait) __2 = __3 = 0; }
    static void GraphWait(ref int __1) { graphWaits++; if (!fullWait) __1 = 0; }

    static void Install()
    {
        // Only native boundaries are replaced. Both waits still run their production bodies.
        Patch(Entry, "get_Logger", nameof(Logger));
        Patch(typeof(dc.Main), "get_Class", nameof(MainClass));
        Patch(typeof(dc._Main), "get_ME", nameof(Skip));
        Patch(typeof(Game), "get_Class", nameof(Skip));
        Patch(typeof(Hook_Game), "add_loadMainLevel", nameof(AddReadAheadHook));
        Patch(typeof(Hook_Game), "remove_loadMainLevel", nameof(RemoveReadAheadHook));
        Patch(typeof(dc.cine.Hook__LevelTransition), "add___constructor__", nameof(AddReadAheadHook));
        Patch(typeof(dc.cine.Hook__LevelTransition), "remove___constructor__", nameof(RemoveReadAheadHook));
        Patch(typeof(dc.Boot), "get_Class", nameof(Skip));
        Patch(typeof(dc.hxbit.Serializer), "get_Class", nameof(Skip));
        Patch(Lobby, "Localize", nameof(Localize));
        Patch(typeof(dc.String), "ToString", nameof(Text));
        var biome = Entry.GetMethod("Hook__LevelStruct_get", All).GetParameters()[2].ParameterType;
        Patch(biome, "get_id", nameof(LevelName));
        Patch(typeof(Rand), "get_seed", nameof(ReadSeed));
        Patch(typeof(Rand), "set_seed", nameof(WriteSeed));
        Patch(typeof(RoomNode), "get_struct", nameof(Graph));
        Patch(Entry, "EnterLocalFakeDeath", nameof(Downed));
        Patch(typeof(GameDataSync), "TryWaitApplyRemoteLevelPair", nameof(SeedWait));
        Patch(typeof(GameDataSync), "TryWaitGetRemoteLevelGraph", nameof(GraphWait));
        Patch(typeof(GhostHero), "PurgeGhostKingsFromCurrentGame", nameof(Skip));
        // These are native observations of a save/user or an on-screen effect.
        Patch(typeof(User), "pickDeathItem", nameof(Skip));
        Hooks.Patch(typeof(LaunchMode.NewGame).GetConstructors()[0], new HarmonyMethod(typeof(SessionTeardown), nameof(Skip)));
        Patch(Lobby, "PrepareUserForCustomModeLaunch", nameof(PreparingCustomUser));
        Patch(typeof(User), "onReload", nameof(Skip));
        Patch(typeof(User), "get_itemMeta", nameof(ReadItemMeta));
        Patch(typeof(User), "set_itemMeta", nameof(WriteItemMeta));
        Patch(typeof(User), "get_mainGameData", nameof(Skip));
        Patch(typeof(User), "get_mainGame", nameof(ReadSaveGame));
        Patch(typeof(Game), "get_hero", nameof(ReadSaveHero));
        Patch(typeof(Hero), "get_focused", nameof(Skip));
        Hooks.Patch(typeof(ItemMetaManager).GetConstructor(new[] { typeof(User) }), new HarmonyMethod(typeof(SessionTeardown), nameof(Skip)));
        Patch(typeof(ItemMetaManager), "set__user", nameof(Skip));
        Patch(typeof(ItemMetaManager), "onReload", nameof(Skip));
        Patch(typeof(dc.Entity), "get_cx", nameof(Skip));
        Patch(typeof(dc.Entity), "get_cy", nameof(Skip));
        Patch(typeof(dc.Entity), "get__level", nameof(Skip));
        Patch(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI), "PushSystemMessage", nameof(Skip));
        // M2 BETA1 B1: m2-sl5 removed NetNode.SendHpMultipliers (HPMULT), so the host start no longer sends anything to skip.
        mod = new ModEntry(Blank<ModInfo>());
        Entry.GetProperty("Instance", All).SetValue(null, mod);
        LobbySession._log = Log.Logger;
    }

    static NetRole PrivateRole => (NetRole)Entry.GetField("_netRole", All).GetValue(mod);
    static NetNode Start(NetRole role)
    {
        var node = (NetNode)Activator.CreateInstance(typeof(NetNode), true);
        typeof(NetNode).GetField("_role", All).SetValue(node, role);
        var factory = (Action)(() => ModEntry._net = node);
        Call(Entry, mod, role == NetRole.Host ? "StartHostCore" : "StartClientCore", factory);
        if (PrivateRole != role || LobbySession.CurrentRole != role || LobbySession.NetRef != node)
            throw new Exception("Session did not start as " + role);
        if (readAheadHooks.Count != (role == NetRole.Client && !ModEntry.TraceLevelLoads ? 2 : 0))
            throw new Exception("Unexpected read-ahead hook count after starting " + role);
        return node;
    }
    static void Drain()
    {
        for (int i = 0; i < 32; i++)
            if (Call(typeof(MainThreadPump), null, "RunOne", true) == null) return;
        throw new Exception("Critical queue did not drain");
    }
    static void Prime(NetNode node)
    {
        GameDataSync.ReceiveLevelSeed(node, "PrisonStart|7|77");
        GameDataSync.ReceiveLevelGraph(node, "{\"LevelId\":\"PrisonStart\",\"Seq\":7,\"Nodes\":[{\"Uid\":\"root\"}]}");
        if (!GameDataSync.HasPendingRemoteLevelGraph("PrisonStart")) throw new Exception("Missing fixture graph");
        LobbySession.ReceiveLaunchMode((int)PendingLaunchAction.NewGame, true, true, false, null, false);
        if (!LobbySession.TryGetAuthoritativePendingNewGameLaunch(out var custom, out var stream) || !custom || !stream)
            throw new Exception("Missing fixture launch mode");
        LobbySession.ReceiveHostRunSeed(5, 503, RunLaunchDescriptor.NewGameKind);
    }

    static int InvokeSave(bool onlyGameData)
    {
        int before = saves;
        Hook__Save.orig_save write = (_, flag) => {
            if (flag != onlyGameData) throw new Exception("Changed save mode");
            System.IO.File.AppendAllText(System.IO.Path.Combine(folder, "slot"), (++saves).ToString() + "\n");
        };
        Call(Entry, mod, "Hook__Save_save", write, SaveUser, onlyGameData);
        return saves - before;
    }
    static void Play(string label, bool newGame, bool measure)
    {
        levelId = newGame ? "MissingLevel" : "PrisonStart";
        var biomeType = Entry.GetMethod("Hook__LevelStruct_get", All).GetParameters()[2].ParameterType;
        var biome = RuntimeHelpers.GetUninitializedObject(biomeType);
        int sw = seedWaits, gw = graphWaits, down = downs, death = deaths, pause = pauses, oldSaves = saves;
        int levels = levelLoads, graphs = graphLoads;
        bool customAtTitle = false, streamAtTitle = false;
        LobbySession.NormalizePendingNewGameLaunch(ref customAtTitle, ref streamAtTitle);
        if (newGame)
            LobbySession.Hook_TitleScreen_startNewGame((_, c) => customAtTitle = c, null, false);
        var mode = newGame ? (LaunchMode)Blank<LaunchMode.NewGame>() : Blank<LaunchMode.LoadSave>();
        fullWait = measure;
        randSeed = 41;
        var elapsed = Stopwatch.StartNew();
        LobbySession.OnMainLaunchGame((_, chosen, _, _) => {
            if (chosen != mode) throw new Exception("Changed launch");
            var rng = Blank<Rand>();
            Hook__LevelStruct.orig_get generate = (_, _, _) => { levelLoads++; return Blank<LevelStruct>(); };
            Hook_LevelGen.orig_generateGraph graph = (_, _, _, _) => { graphLoads++; return Blank<RoomNode>(); };
            Call(Entry, mod, "Hook__LevelStruct_get", generate, null, biome, rng);
            Call(Entry, mod, "Hook_LevelGen_generateGraph", graph, null, null, biome, rng);
        }, null, mode, null, null);
        elapsed.Stop();
        fullWait = false;
        InvokeSave(false);
        InvokeSave(true);
        ModEntry.me = Blank<Hero>();
        Call(Entry, mod, "Hook_Hero_onHeroDie", (Hook_Hero.orig_onHeroDie)(_ => deaths++), ModEntry.me);
        Call(Entry, mod, "Hook_Game_pause", (Hook_Game.orig_pause)(_ => pauses++), null);
        ModEntry.me = null;
        bool ok = saves - oldSaves == 2 && seedWaits == sw && graphWaits == gw && randSeed == 41 &&
            levelLoads == levels + 1 && graphLoads == graphs + 1 && deaths == death + 1 && downs == down &&
            pauses == pause + 1 && !customAtTitle && !streamAtTitle && !LobbySession.ShouldUseMultiplayerSaveStore();
        Check(ok, $"{label} {(newGame ? "NewGame" : "Continue")} saves={saves-oldSaves} seedWait={seedWaits-sw} graphWait={graphWaits-gw} levelMs={elapsed.ElapsedMilliseconds} rng={randSeed} death={deaths-death} downed={downs-down} pause={pauses-pause} custom={customAtTitle} stream={streamAtTitle}");
    }
    static void Case(string name)
    {
        var node = Start(NetRole.Client);
        Prime(node);
        if (name == "drop-run") LobbySession.MarkInRun();
        switch (name)
        {
            case "drop-run": case "drop-lobby":
                Call(typeof(NetNode), node, "CleanupClient"); Drain(); break;
            case "kick":
                if ((bool)Call(typeof(NetNode), node, "HandleLine", "KICK", 1, null))
                    throw new Exception("KICK continued reader");
                Call(typeof(NetNode), node, "CleanupClient"); Drain(); break;
            case "sync-abort":
                LobbySession.AbortClientWorldSync("fixture lost graph"); Drain(); break;
            case "menu": LobbySession.StopNetworkFromMenu(); break;
            case "quit":
                levelId = "Quit";
                int quitCalls = 0;
                LobbySession.WrapQuitCallbackIfNeeded(Blank<dc.String>(), () => quitCalls++)();
                Check(quitCalls == 1, "original quit callback invoked once");
                break;
            case "failed-join": LobbySession.NotifyClientConnectFailed(); break;
            case "PT3R": Call(Lobby, null, "ExitRestart", node, 1L, "loading", "fixture"); break;
        }
        bool countdown = LobbySession._hostDisconnectCountdownActive;
        Check(countdown == (name == "drop-run"), $"{name} countdown={countdown}");
        if (countdown)
        {
            Check(InvokeSave(false) == 0, "departing client world cannot write during countdown");
            Lobby.GetField("_hostDisconnectCountdownGame", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, Blank<Game>());
            LobbySession.UpdateHostDisconnectCountdown();
            Check(!LobbySession._hostDisconnectCountdownActive && InvokeSave(false) == 1,
                "countdown cancels and save resumes if the old world disappears before title");
        }
        LobbySession.TryDisconnectWhenReturningToMainMenu();
        LobbySession.ResetOriginalMainMenuUiState();
        bool graph = GameDataSync.HasPendingRemoteLevelGraph("PrisonStart");
        bool pending = LobbySession.TryGetAuthoritativePendingNewGameLaunch(out _, out _);
        bool clean = PrivateRole == NetRole.None && ModEntry._net == null && LobbySession.NetRef == null &&
            LobbySession.CurrentRole == NetRole.None && !node.IsAlive && !graph && !pending && !LobbySession._remoteSeed.HasValue;
        Check(clean, $"{name} role={PrivateRole} privateNode={ModEntry._net != null} publicNode={LobbySession.NetRef != null} alive={node.IsAlive} graph={graph} remoteSeed={LobbySession._remoteSeed} pendingMode={pending}");
        Check(readAheadHooks.Count == 0, name + " released client read-ahead hooks before solo play");
        Play(name, true, name == "drop-lobby");
        Play(name, false, false);
        var host = Start(NetRole.Host);
        Check(InvokeSave(false) == 1 && !GameDataSync.HasPendingRemoteLevelGraph("PrisonStart") &&
            !LobbySession.TryGetAuthoritativePendingNewGameLaunch(out _, out _), name + " rehost saves with clean launch");
        LobbySession.StopNetworkFromMenu();
        var next = Start(NetRole.Client);
        Check(next != node && next.IsAlive && !host.IsAlive && InvokeSave(false) == 0 &&
            !LobbySession.TryGetAuthoritativePendingNewGameLaunch(out _, out _), name + " rejoin blocks client save");
        LobbySession.StopNetworkFromMenu();
    }

    static void Deliver(Guid session, int seq, bool boss)
    {
        var desc = new RunLaunchDescriptor(session, seq, seq, BuildInfo.NetworkProtocolVersion, 403 + seq,
            boss ? "dc.LaunchMode+BossRush" : RunLaunchDescriptor.NewGameKind, "PrisonStart", null,
            0, 0, boss, 0, 0, boss ? 403 + seq : 0, 0, 0, "door", "", 0, "PrisonStart",
            2, 0); // M2 BETA1 B1: the m2-sl5 CoopDifficulty and CoopMode fields (Normal, Ordinary)
        LobbySession.ReceiveRunLaunchCommitPayload(RunLaunchWireCodec.EncodeCommitPayload(desc));
        LobbySession.ReceiveRunLaunchExecutePayload(RunLaunchWireCodec.EncodeExecutePayload(new(session, seq, seq)));
        if (!RunLaunchCoordinator.HasExecutableRemoteLaunch(seq)) throw new Exception("Invalid fixture commit/execute");
    }
    static (bool Client, bool Queued, bool Host) BossDoor(bool returning)
    {
        if (returning)
        {
            Start(NetRole.Client);
            Deliver(Guid.NewGuid(), 2, false);
            LobbySession.MarkInRun();
            LobbySession.NotifyRemoteDisconnected(NetRole.Client);
        }
        var net = Start(NetRole.Client);
        var session = Guid.NewGuid();
        Deliver(session, 1, false);
        LobbySession.MarkInRun();
        Deliver(session, 2, true);
        var door = Blank<BossRushDoor>();
        var exits = Blank<LevelExitSync>();
        bool eligible = LobbySession.HasPendingRemoteBossRushLaunch();
        bool admitted = exits.TryBeginCoordinatedTransition(net, door, Blank<Hero>());
        bool queued = RunLaunchCoordinator.HasLocalQueued(2);
        var watermark = LobbySession._consumedRemoteSeedSequence;
        LobbySession.StopNetworkFromMenu();
        var host = Start(NetRole.Host);
        // Model the other process, whose first ordinary launch used sequence 1.
        LobbySession._serverSeedSequence = 1;
        LobbySession.PrecommitHostBossRushRunSeed("door", 0, 0, out _, out var sequence);
        if (sequence != 2) throw new Exception("Fresh host did not precommit sequence 2");
        if (queued)
        {
            var descriptor = RunLaunchCoordinator.GetCurrentHostDescriptor();
            var line = RunLaunchWireCodec.BuildQueuedLine(new(descriptor.SessionId, descriptor.RunId, sequence, true, ""));
            LobbySession.ReceiveRunLaunchQueuedPayload(line.Split('|', 2)[1]);
        }
        bool committed = exits.TryBeginCoordinatedTransition(host, door, Blank<Hero>());
        Console.WriteLine($"P1 {(returning ? "rejoin" : "fresh")} seq={sequence} watermark={watermark} executable=true eligible={eligible} clientPassed={admitted} RUNQUEUED={queued} hostPassed={committed}");
        LobbySession.StopNetworkFromMenu();
        return (admitted, queued, committed);
    }

    static void CheckFailedExitOwnership()
    {
        var client = Start(NetRole.Client);
        var exits = Blank<LevelExitSync>();
        typeof(LevelExitSync).GetField("_log", All).SetValue(exits, Log.Logger);
        Patch(Entry, "PrepareRemoteKingsForLevelTransition", nameof(Skip));
        var door = Blank<dc.en.inter.Exit>();
        var hero = Blank<Hero>();
        var activeLoad = Entry.GetField("_levelLoad", All);
        object Track(NetNode owner, long sequence)
        {
            owner.LastAppliedExitTransitionSequence = sequence;
            var record = Activator.CreateInstance(activeLoad.FieldType, All, null,
                new object[] { owner, "exit", "Castle", sequence, 1L, 0L }, null);
            activeLoad.SetValue(mod, record);
            return record;
        }
        void FailActivation(Action duringActivate)
        {
            Action activate = () => { duringActivate(); throw new IOException("fixture exit failure"); };
            Call(typeof(LevelExitSync), exits, "TriggerExitTransition", door, hero, activate);
        }

        Track(client, 1);
        FailActivation(() => { });
        Check(activeLoad.GetValue(mod) == null, "failed door cancelled its own load");
        Track(client, 2);
        object next = null;
        FailActivation(() => next = Track(client, 3));
        Check(next != null && ReferenceEquals(activeLoad.GetValue(mod), next), "failed door preserved a newer exit on its connection");
        next = null;
        FailActivation(() => next = Track(Start(NetRole.Client), 3));
        Check(next != null && ReferenceEquals(activeLoad.GetValue(mod), next), "failed door preserved a replacement connection with the same sequence");
        LobbySession.StopNetworkFromMenu();
    }

    public static void Run(string scratch)
    {
        folder = scratch;
        Install();
        var freshDoor = BossDoor(false);
        Check(BossDoor(true) == freshDoor, "P1 returning and fresh clients have the same door outcome");
        CheckFailedExitOwnership();
        foreach (var name in new[] { "drop-lobby", "drop-run", "sync-abort", "kick", "menu", "quit", "PT3R", "failed-join" })
            Case(name);
        var host = Start(NetRole.Host);
        LobbySession.SetAuthoritativePendingNewGameLaunch(true, true);
        LobbySession.NotifyRemoteDisconnected(NetRole.Host);
        Check(PrivateRole == NetRole.Host && host.IsAlive && host == LobbySession.NetRef &&
            LobbySession.TryGetAuthoritativePendingNewGameLaunch(out _, out _), "peer left live host retains node and mode");
        LobbySession.StopNetworkFromMenu();
        Check(!LobbySession.TryGetAuthoritativePendingNewGameLaunch(out _, out _), "S5 host menu exit releases custom and stream");
        foreach (bool selected in new[] { false, true })
        {
            bool? custom = null, stream = null;
            itemMeta = null;
            int before = customPreparations;
            GameDataSync.user_hook_new_game((_, _, _, s, c, _) => { custom = c; stream = s; },
                Blank<User>(), 341, null, selected, selected, new LaunchMode.NewGame(selected, selected));
            Check(custom == selected && stream == selected && (itemMeta != null) == selected && customPreparations - before == (selected ? 1 : 0),
                $"S5 User.newGame selected={selected} custom={custom} stream={stream} customPreparations={customPreparations-before}");
        }
        var client = Start(NetRole.Client);
        Prime(client);
        bool liveCustom = false, liveStream = false;
        LobbySession.NormalizePendingNewGameLaunch(ref liveCustom, ref liveStream);
        int oldDowns = downs, oldPauses = pauses, oldDeaths = deaths;
        ModEntry.me = Blank<Hero>();
        Call(Entry, mod, "Hook_Hero_onHeroDie", (Hook_Hero.orig_onHeroDie)(_ => deaths++), ModEntry.me);
        Call(Entry, mod, "Hook_Game_pause", (Hook_Game.orig_pause)(_ => pauses++), null);
        ModEntry.me = null;
        Check(InvokeSave(false) == 0 && liveCustom && liveStream && downs == oldDowns + 1 &&
            deaths == oldDeaths && pauses == oldPauses, "live client follows host mode, blocks save and pause, and enters downed");
        // An old critical callback may drain between installing the next node and its first frame.
        LobbySession.AbortClientWorldSync("departing session");
        var replacement = Start(NetRole.Host);
        Drain();
        Check(!client.IsAlive && replacement == LobbySession.NetRef && PrivateRole == NetRole.Host,
            "queued old sync abort cannot retire replacement host");
        var failed = (NetNode)Activator.CreateInstance(typeof(NetNode), true);
        try
        {
            Call(Entry, mod, "StartClientCore", (Action)(() => {
                ModEntry._net = failed;
                throw new IOException("fixture factory failure");
            }));
            throw new Exception("Join unexpectedly succeeded");
        }
        catch (TargetInvocationException e) when (e.InnerException is IOException) { }
        Check(!failed.IsAlive && !replacement.IsAlive && PrivateRole == NetRole.None && ModEntry._net == null &&
            LobbySession.NetRef == null && LobbySession.CurrentRole == NetRole.None, "failed replacement factory releases both owners");
        client = Start(NetRole.Client);
        Prime(client);
        // The last frame has claimed a counter window, and a pool thread still writes it.
        var sink = new SlowSink();
        using var slow = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        AccessTools.Field(typeof(DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics), "_lastFlushTicks").SetValue(null, 0L);
        DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics.TryFlush(slow, "Client");
        ModEntry.ShutdownMultiplayerForProcessExit("fixture");
        Check(sink.Written == 1, "process quit waits for the claimed counter window");
        Check(PrivateRole == NetRole.None && !client.IsAlive && ModEntry._net == null && LobbySession.NetRef == null &&
            LobbySession.CurrentRole == NetRole.None && !GameDataSync.HasPendingRemoteLevelGraph("PrisonStart") &&
            !LobbySession.TryGetAuthoritativePendingNewGameLaunch(out _, out _), "process quit releases managed session");
        if (failures != 0) throw new Exception($"{failures} session assertions failed");
    }
}
