// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.pr;
using dc.ui;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using DeadCellsMultiplayerMod.PortableCore;
using HarmonyLib;
using HaxeProxy.Runtime;
using TwinCells.Restart;
using Console = System.Console;
using Lobby = DeadCellsMultiplayerMod.LobbySession;
using Mode = dc.LaunchMode;

// The way through the Boss Rush door, on the built DLL. The receive reader and its queue, the run launch, the pair caches, the
// menu tick, the launch hook, User.newGame and both generator hooks are the DLL's own. The order of the native calls comes from
// the bytecode: onActivate #16663, UseBRDoor #16696, its onDisposeCb #25177 (curCine is empty and the hero is invisible then),
// Main.launchGame #5643, transition #5648 (0.3 s, then #8397 disposes the old game and #8398 creates the new one a frame later),
// User.newGame #245, LevelStruct.get #31791 and generateGraph inside the constructor of the new Game.
// One DLL owns the session statics. For crossings, record the sending seat's lines, then play them on the receiving seat.
public static class BossRushDoorRows
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    const string Hub = "BossRushHUB";
    const int FadeMs = 300, SceneFrames = 6;
    static readonly Harmony Hooks = new("TwinCells.Offline.BossRushDoor");
    static readonly Type Csf = typeof(NetNode).Assembly.GetType("CoopSyncFixes", true);
    static readonly List<string> Messages = new(), Sent = new(), Routed = new();
    static readonly List<(Func<long?> When, string Line)> Wire = new();
    static int rows, failures;

    static NetNode net;
    static Game game;
    static LevelExitSync exits;
    static BossRushDoor door;
    static Guid session;
    static string language = "en";
    static bool bossRush, training, scoring;

    // ---- what the hero and the screen show ----
    static double alpha;
    static bool hud, music, locked, stairs;
    static string biomeName = Hub;
    static Action afterDrain;
    static int locks, starts;

    // ---- the native launch ----
    static Action scene, fade, create;
    static int sceneFrames, launches, generated;
    static long fadeEnd, entered, asked;
    static double seedUsed;
    static long graphUsed;
    static int frames;
    static long slowest;

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static MethodInfo Method(Type t, string name) => t.GetMethod(name, Any) ?? throw new MissingMethodException(t.Name, name);
    static object Session(string name, params object[] args) => Method(typeof(SessionTeardown), name).Invoke(null, args);
    static object Call(Type t, string name, object target, params object[] args)
    {
        try { return Method(t, name).Invoke(target, args); }
        catch (TargetInvocationException e) { throw e.InnerException; }
    }
    static FieldInfo Field(Type t, string name) => t.GetField(name, Any) ?? throw new MissingFieldException(t.Name, name);
    // This Harmony runs every prefix, so the stub of the shared session fixture has to go first.
    static MethodInfo Own(MethodBase target)
    {
        var m = AccessTools.GetDeclaredMember((MethodInfo)target);
        Hooks.Unpatch(m, HarmonyPatchType.All, "TwinCells.Offline.SessionTeardown");
        return m;
    }
    static void Patch(MethodBase target, string handler) => Hooks.Patch(Own(target), new HarmonyMethod(typeof(BossRushDoorRows), handler));
    static void Patch(Type t, string name, string handler = nameof(Skip)) => Patch(Method(t, name), handler);
    static readonly HashSet<MethodInfo> stored = new();
    static void Fields(Type type, params string[] names)
    {
        foreach (var name in names)
            foreach (var accessor in type.GetProperty(name, Any).GetAccessors(true))
            {
                var m = Own(accessor);
                if (stored.Add(m)) Hooks.Patch(m, transpiler: new HarmonyMethod(typeof(EagerChallengeJoin), nameof(EagerChallengeJoin.PropertyBody)));
            }
    }
    static void Set<T>(object target, string name, T value) => EagerChallengeJoin.Set(target, value, name);
    static void Check(bool ok, string row, string detail)
    {
        rows++;
        if (!ok) failures++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {row}: {detail}");
    }

    // ---- native bodies ----
    static bool Skip() => false;
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool Pointer(object __instance, ref IntPtr __result) { __result = RuntimeHelpers.GetHashCode(__instance); return false; }
    static bool GameClass(ref _Game __result) { __result = Blank<_Game>(); return false; }
    static bool CurrentGame(ref Game __result) { __result = game; return false; }
    static dc.Main restartMain;
    static bool returnRetired;
    static bool CurrentMain(ref dc.Main __result) { __result = restartMain; return false; }
    static bool Words(object __instance, ref string __result)
    {
        __result = EagerChallengeJoin.Get<string>(__instance, "text") ?? biomeName; // the biome that the generator is asked for
        return false;
    }
    static dc.String Text(string value) { var s = Blank<dc.String>(); Set(s, "text", value); return s; }
    static bool Haxe(string __0, ref dc.String __result) { __result = Text(__0); return false; }
    static bool Localized(string __0, ref string __result) { __result = __0; return false; }
    static bool Russian(ref bool __result) { __result = language == "ru"; return false; }
    static bool Spanish(ref bool __result) { __result = language == "es"; return false; }
    static bool Message(string __0) { Messages.Add(__0); return false; }
    static bool Alpha(double __0, ref double __result) { __result = alpha = __0; return false; }
    static bool Lock() { locked = true; locks++; return false; }
    static bool Unlock() { locked = false; return false; }
    static bool Anim(ref dc.libs.heaps.slib.AnimManager __result) { __result = Blank<dc.libs.heaps.slib.AnimManager>(); return false; }
    static bool StopStairs() { stairs = false; return false; }
    static bool ShowHud() { hud = true; return false; }
    static bool Music() { music = true; return false; }
    static bool Rush(ref bool __result) { __result = bossRush; return false; }
    static bool Training(ref bool __result) { __result = training; return false; }
    static bool Scoring(ref bool __result) { __result = scoring; return false; }
    static bool NewGame() { starts++; return false; }
    static bool Raw(string __0) { Sent.Add(__0.TrimEnd()); return false; }
    static readonly ConcurrentQueue<(NetNode Node, string Line)> Writes = new();
    static bool Write(NetNode __instance, string line, ref Task __result)
    {
        Writes.Enqueue((__instance, line.TrimEnd()));
        __result = Task.CompletedTask;
        return false;
    }
    static string[] Lines(string prefix) => Writes.Where(w => w.Node == net && w.Line.StartsWith(prefix, StringComparison.Ordinal))
        .Select(w => w.Line).ToArray();
    static bool dropped;
    static bool Drop() { dropped = true; return false; }
    static dc.Entity nearest;
    static bool Nearest(ref dc.Entity __result, ref bool insideCircle)
    {
        __result = nearest;
        insideCircle = nearest != null;
        return false;
    }
    static bool realReady;
    static bool Ready() => realReady;
    static void HeroTick(dc.Entity target)
    {
        nearest = target;
        ((ModCore.Events.Interfaces.Game.Hero.IOnHeroUpdate)exits).OnHeroUpdate(1d / 60);
    }
    // Both endpoints are managed. Delay each crossing by its half of the RTT.
    static void Across(int rtt, params string[] lines)
    {
        Until(() => false, rtt / 2);
        Send(lines);
        Frame();
        // The receive budget may split a batch. Do the next player action only once the specified lines arrived.
        if (!Until(() => !net.HasQueuedReceive(), 250)) throw new Exception("receive queue did not drain");
    }
    static bool Import(object sync, ref string reason, ref bool __result)
    {
        graphUsed = Convert.ToInt64(sync.GetType().GetProperty("Seq").GetValue(sync));
        reason = string.Empty;
        __result = true;
        return false;
    }

    sealed class Trace : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent e) => Console.WriteLine("    log " + e.RenderMessage() + (e.Exception == null ? "" : " " + e.Exception));
    }
    static void Install()
    {
        if (Environment.GetEnvironmentVariable("TC_BOSSRUSH_LOG") == "1")
            Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(new Trace()).CreateLogger();
        Session("Install");
        // The generator really waits as long as the DLL asks it to.
        Field(typeof(SessionTeardown), "fullWait").SetValue(null, true);
        Patch(typeof(HaxeProxyBase).GetProperty("HashlinkPointer").GetMethod, nameof(Pointer));
        Patch(typeof(dc.String).GetMethod("ToString", Type.EmptyTypes), nameof(Words));
        Patch(typeof(ModCore.Utilities.StringUtils).GetMethod("AsHaxeString", new[] { typeof(string) }), nameof(Haxe));
        Patch(typeof(Game), "get_Class", nameof(GameClass));
        Patch(typeof(_Game), "get_ME", nameof(CurrentGame));
        Patch(typeof(dc._Main), "get_ME", nameof(CurrentMain));
        Patch(typeof(dc.Main), "launchGame", nameof(InlineRestart));
        Fields(typeof(dc.Main), "curProcess", "user");
        Fields(typeof(Mode.NewGame), "Param0", "Param1");
        Fields(typeof(dc.tool.ControllerAccess), "manualLock");
        Fields(typeof(dc.libs.Process), "children", "tw");
        Fields(typeof(dc.libs.Process), "destroyed", "parent");
        Fields(typeof(dc.cine.LevelTransition), "mainId", "map");
        Fields(typeof(Mode.NewBossRushGame), "Param3");
        Fields(typeof(dc.Entity), "spr", "isOnScreen", "isOutOfGame");
        Patch(typeof(dc.libs.heaps.slib.HSprite), "get_anim", nameof(Anim));
        Patch(typeof(dc.libs.heaps.slib.AnimManager), "stopWithStateAnims", nameof(StopStairs));
        Fields(typeof(Game), "hero", "curCine", "curLevel", "hud", "user", "controller", "twitchVotes", "log", "wasModalPause", "subLevels");
        Fields(typeof(dc.Entity), "destroyed", "_level", "life", "cx", "cy");
        Fields(typeof(Level), "game", "map", "isSubLevel", "isSecret");
        Fields(typeof(dc.level.LevelMap), "id", "seed");
        Fields(typeof(BossRushDoor), "bossRushType", "isCustomBossRushUIOpen", "locked");
        Fields(typeof(Exit), "destLevel");
        Fields(typeof(dc.String), "length");
        Fields(typeof(dc.User), "bossRuneActivated");
        Patch(typeof(Game), "isBossRush", nameof(Rush));
        Patch(typeof(Game), "isTraining", nameof(Training));
        Patch(typeof(Game), "isScoring", nameof(Scoring));
        Patch(typeof(dc.Entity).GetMethods(Any).Single(m => m.Name == "set_sprAlpha" && m.ReturnType == typeof(double)), nameof(Alpha));
        Patch(typeof(Hero), "lockControlsS", nameof(Lock));
        Patch(typeof(Hero), "unlockControls", nameof(Unlock));
        Patch(typeof(HUD), "show", nameof(ShowHud));
        Patch(typeof(Level), "playMusic", nameof(Music));
        Patch(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI), "PushSystemMessage", nameof(Message));
        Patch(typeof(Lobby), "Localize", nameof(Localized));
        Patch(typeof(TwinCells.UI.GameLanguage), "IsRussian", nameof(Russian));
        Patch(typeof(NetNode).Assembly.GetTypes().Single(t => t.Name == "LobbyText"), "get_Spanish", nameof(Spanish));
        Patch(typeof(NetNode).GetMethod("SendRaw", Any, null, new[] { typeof(string) }, null) ?? Method(typeof(NetNode), "SendRaw"), nameof(Raw));
        Patch(typeof(NetNode), "SendLineSafe", nameof(Write));
        Patch(typeof(NetNode), "QueuePeerWriteLocked", nameof(Write));
        Patch(typeof(NetNode), "CloseReplayPeer", nameof(Drop));
        Patch(typeof(Lobby), "IsConfirmedPauseRestart", nameof(Yes));
        Patch(typeof(NetNode).Assembly.GetType("DeadCellsMultiplayerMod.GameDataSync", true).GetNestedType("GraphImport", Any), "TryApply", nameof(Import));
        foreach (var name in new[] { "PrepareRemoteKingsForLevelTransition", "FinishRemoteKingLevelTransition", "SendCurrentRoomTarget" })
            Patch(typeof(ModEntry), name);
        foreach (var name in new[] { "ApplyRemoteBossRune", "CaptureOriginalUserData", "SendHeroSkin", "SendHeroHeadSkin" }) // the player's own profile
            Patch(typeof(GameDataSync), name);
        Patch(typeof(TwinCells.Story.ManualStoryRuntime), "Barrier", nameof(Yes));
        Patch(typeof(TwinCells.Difficulty.CoopDifficultyHooks), "BeginClientRun");
        Patch(typeof(TitleScreen), "startNewGame", nameof(NewGame));
        Patch(typeof(LevelExitSync), "IsEntityInsideExitCircle", nameof(Yes));
        Patch(typeof(LevelExitSync), "FindNearestExitTarget", nameof(Nearest));
        Patch(typeof(LevelExitSync), "AreAllPlayersReadyForDoor", nameof(Ready));
        foreach (var name in new[] { "EnsureDoorVisual", "ApplyLocalTimerPause", "RefreshDoorVisuals", "TryDelayedDownedExitFollow",
            "UpdateExitPointer", "ReportStalledExitRendezvous", "RefreshDownedSignature" }) Patch(typeof(LevelExitSync), name);
        Patch(typeof(ModEntry), "HasHeroRuntime", nameof(Yes));
        Patch(typeof(ModEntry), "ResetDownedPlayersForRestart");
        Patch(typeof(GameDataSync), "RestoreRemoteUserData");
        Patch(typeof(GameDataSync), "SendBossRune");
        Patch(typeof(GameDataSync), "BuildSameRunRestartLaunchMode", nameof(RestartMode));
        Patch(typeof(Lobby), "RestartCurrentWorldWithLoading", nameof(Reload));
        Patch(typeof(LevelExitSync), "IsInBossFight");
        Patch(typeof(LevelExitSync), "PushReachedExitMessage");
        Patch(typeof(LevelExitSync), "UpdateLocalPlayerState");
        Patch(typeof(LevelExitSync), "FindExitTargetByCoordinates", nameof(FindDoor));
        Patch(typeof(BossRushDoor), "onActivate", nameof(NativeActivate));
        exits = Blank<LevelExitSync>();
        Field(typeof(LevelExitSync), "_log").SetValue(exits, Serilog.Log.Logger);
        foreach (var f in typeof(LevelExitSync).GetFields(Any).Where(f => !f.IsStatic && f.GetValue(exits) == null))
            if (f.FieldType == typeof(string)) f.SetValue(exits, string.Empty);
            else if (f.FieldType.IsGenericType && f.FieldType.GetConstructor(Type.EmptyTypes) != null) f.SetValue(exits, Activator.CreateInstance(f.FieldType));
    }

    // ---- the host's lines ----
    static string Commit(int seq, string type)
    {
        bool boss = type != null;
        return RunLaunchWireCodec.BuildCommitLine(new RunLaunchDescriptor(session, seq, seq, BuildInfo.NetworkProtocolVersion, 400 + seq,
            boss ? "dc.LaunchMode+BossRush" : RunLaunchDescriptor.NewGameKind, boss ? "BossRushZone" : "PrisonStart", null,
            0, 0, boss, 0, 0, boss ? 400 + seq : 0, 0, 0, type ?? "", "", 0, boss ? "BossRushZone" : "PrisonStart", 2, 0));
    }
    static string Execute(int seq) => RunLaunchWireCodec.BuildExecuteLine(new(session, seq, seq));
    static string Seed(string level, int seq, double seed) => FormattableString.Invariant($"LSEED|{level}|{seq}|{seed}");
    static string Graph(string level, int seq, int seedSeq, double seed) => FormattableString.Invariant(
        $"LGRAPH|{{\"LevelId\":\"{level}\",\"Seq\":{seq},\"GenerationSeed\":{{\"Seq\":{seedSeq},\"Seed\":{seed}}},\"Nodes\":[{{\"Uid\":\"root\"}}]}}");
    static void Send(params string[] lines)
    {
        foreach (var line in lines)
            foreach (var one in line.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                Call(typeof(NetNode), "DispatchTransportLine", net, one.TrimEnd('\r'), 1, null);
    }
    // The lateness counts from the moment when the generator of the guest asks. A guest who holds his launch would have asked
    // one fade and two frames after it.
    static long? Origin() => asked != 0 ? asked : entered != 0 && Environment.TickCount64 >= entered + FadeMs + 60 ? entered + FadeMs + 60 : null;
    static void Pair(int late, int seq, double seed, int graphLate = 0)
    {
        Wire.Add((() => Origin() + late, Seed(Hub, seq, seed)));
        Wire.Add((() => Origin() + late + graphLate, Graph(Hub, seq + 1, seq, seed)));
    }

    // ---- frames ----
    static void Frame()
    {
        var watch = Stopwatch.StartNew();
        using (MainThreadPump.EnterFrame()) MainThreadPump.ProcessNetworkFrame();
        MainThreadPump.ProcessMainThreadQueue();
        var framed = afterDrain; afterDrain = null; framed?.Invoke();
        if (Lobby.NetRef is { IsHost: false } guest && game?.hero != null && door != null)
            Call(typeof(LevelExitSync), "ConsumeExitTransitionCommits", exits, guest, game.hero, game.curLevel); // OnHeroUpdate
        locked = false; // a native lock runs out by itself, so the mod has to repeat it
        Lobby.TickMenu(1d / 60);
        if (typeof(LevelExitSync).GetMethod("WatchBossSelector", Any) is { } selector && Lobby.NetRef is { } live && game != null)
            selector.Invoke(exits, new object[] { live, game.curLevel });
        if (scene != null && --sceneFrames <= 0) { var end = scene; scene = null; end(); }
        if (create != null) { var next = create; create = null; next(); }
        else if (fade != null && Environment.TickCount64 >= fadeEnd) { var next = fade; fade = null; next(); }
        slowest = Math.Max(slowest, watch.ElapsedMilliseconds);
        frames++;
        while (Wire.Count != 0 && Wire[0].When() is { } at && Environment.TickCount64 >= at)
        {
            var line = Wire[0].Line;
            Wire.RemoveAt(0);
            if (Lobby.NetRef == net) Send(line);
        }
        Thread.Sleep(4);
    }
    static void Frames(int count) { while (count-- > 0) Frame(); }
    static bool Until(Func<bool> done, int ms)
    {
        long end = Environment.TickCount64 + ms;
        while (!done()) { if (Environment.TickCount64 >= end) return false; Frame(); }
        return true;
    }

    // ---- the guest's game ----
    static Game World(string level)
    {
        var g = Blank<Game>();
        var l = Blank<Level>();
        var map = Blank<dc.level.LevelMap>();
        var hero = Blank<Hero>();
        Set(map, "id", Text(level)); Set(l, "map", map); Set(l, "game", g); Set(hero, "_level", l); Set(hero, "life", 100);
        Set(g, "hero", hero); Set(g, "curLevel", l); Set(g, "hud", Blank<HUD>()); Set(g, "user", Blank<dc.User>());
        Set(g, "controller", Blank<dc.tool.ControllerAccess>()); Set(g, "log", Blank<LogManager>());
        Set(g, "twitchVotes", RuntimeHelpers.GetUninitializedObject(typeof(Game).GetProperty("twitchVotes").PropertyType));
        Set(hero, "spr", Blank<dc.libs.heaps.slib.HSprite>());
        ModEntry.me = hero;
        ModEntry.Instance.game = g;
        stairs = false;
        alpha = 1; hud = music = true; locked = false; locks = 0;
        return game = g;
    }
    static void Begin(bool inRun = true, Guid? hostSession = null)
    {
        if (Lobby.NetRef != null) Lobby.StopNetworkFromMenu();
        MainThreadPump.ProcessMainThreadQueue();
        Field(typeof(Lobby), "_pendingRefusal").SetValue(null, null);
        Lobby.ClosingClientWorld = false; // the title did that
        Messages.Clear(); Sent.Clear(); Routed.Clear(); Wire.Clear();
        Writes.Clear(); dropped = realReady = false; nearest = null;
        scene = fade = create = null;
        launches = generated = frames = starts = 0;
        entered = asked = graphUsed = slowest = 0;
        seedUsed = 0; bossRush = training = scoring = false; language = "en";
        game = null; ModEntry.me = null; ModEntry.Instance.game = null; door = null;
        afterDrain = null; biomeName = Hub;
        holdHero = false; loadingHero = null;
        net = (NetNode)Session("Start", NetRole.Client);
        Call(typeof(NetNode), "NoteIncomingHandshakeLine", net, ((string)Call(typeof(NetNode), "BuildWelcomeLine", null)).Trim());
        Field(typeof(NetNode), "_hasRemote").SetValue(net, true);
        Field(typeof(NetNode), "ID").SetValue(net, 2); // without a seat number every door opens natively
        Send(RestartWire.Baseline(0, 0, 0));
        if ((int)Field(typeof(NetNode), "_clientBaselineReceived").GetValue(net) != 1) throw new Exception("no baseline");
        session = hostSession ?? Guid.NewGuid();
        Reset();
        if (!inRun) return;
        World("PrisonStart");
        Lobby.MarkInRun();
        Send(Commit(1, null), Execute(1), Seed("PrisonStart", 5, .5), Graph("PrisonStart", 6, 5, .5));
        Frames(2);
        Send("BOSSRUNE|0");
        Frames(1);
        RunLaunchCoordinator.MarkLocalLoading(1, "initial game");
        Lobby.MarkInRun();
    }
    static void Reset()
    {
        var reset = Method(typeof(LevelExitSync), "ResetLevelState");
        reset.Invoke(exits, new object[reset.GetParameters().Length]);
    }
    static bool Alive => Lobby.NetRef == net && net.IsAlive;
    static string Notice(string part = "Title") => Field(typeof(Lobby), "_pendingRefusal").GetValue(null) is { } n ? (string)Field(n.GetType(), part).GetValue(n) : "";

    // The host has pressed the same door and his commit is on its way before the EXITCOMMIT.
    static void Press(int seq, string type, string route = null, string[] hostLines = null, string exit = null)
    {
        Send(hostLines ?? new[] { Commit(seq, route ?? type), Execute(seq) });
        Frames(1);
        door = Blank<BossRushDoor>();
        Set(door, "bossRushType", Text(type)); Set(door, "_level", game.curLevel);
        entered = asked = 0;
        launches = generated = locks = 0;
        slowest = 0;
        activated = 0;
        Send(exit ?? $"EXITCOMMIT|{seq}|3|4|PrisonStart|BossRush/{type}");
        Frames(2);
        if (activated != 1) throw new Exception("the guest's door did not follow the host");
    }
    static int activated;
    static bool FindDoor(ref dc.Entity __result) { __result = door; return false; }
    static bool NativeActivate(BossRushDoor __instance) { activated++; Activate(__instance.bossRushType.ToString()); return false; }
    static void Activate(string type)
    {
        if (type == "custom") { Set(door, "isCustomBossRushUIOpen", true); return; }
        music = false;
        UseDoor();
    }
    // #37935 closes the window and creates the scene in the same call.
    static void ConfirmBosses() { Set(door, "isCustomBossRushUIOpen", false); music = false; UseDoor(); }
    static void UseDoor()
    {
        game.curCine = Blank<dc.cine.UseBRDoor>();
        hud = false;
        stairs = true; // #16701, plays = 999999
        var mode = Blank<Mode.NewBossRushGame>();
        var list = typeof(Mode.NewBossRushGame).GetProperty("Param3", Any);
        if (door.bossRushType.ToString() == "custom")
            Set(mode, list.GetMethod.Name.Substring(4), RuntimeHelpers.GetUninitializedObject(list.PropertyType));
        sceneFrames = SceneFrames;
        scene = () =>
        {
            alpha = 0;
            game.curCine = null;
            entered = Environment.TickCount64;
            Lobby.OnMainLaunchGame(Launch, null, mode, null, null);
        };
    }
    static void Launch(dc.Main main, Mode mode, bool? fast, double? duration)
    {
        launches++;
        HlFunc<dc.libs.Process> make = () =>
        {
            GameDataSync.user_hook_new_game((_, _, _, _, _, _) => NewWorld(), Blank<dc.User>(), 999, null, false, false, mode);
            return game ?? (returnRetired ? ModEntry.Instance.game : null);
        };
        HlFunc<dc.libs.Process> factory = null;
        Method(typeof(Lobby), "OnClientLaunchTransition").CreateDelegate<dc.Hook_Main.hook_transition>()(
            (_, _, next, _, _, _) => factory = next, main, null, make, default, duration, null);
        fadeEnd = Environment.TickCount64 + FadeMs;
        fade = () =>
        {
            game.destroyed = true;
            if (restartMain != null)
            {
                game.hud = null;
                game.log = null;
                restartMain.curProcess = null;
            }
            game = null;
            create = () => { var result = factory(); if (restartMain != null) restartMain.curProcess = result; };
        };
    }
    static void NewWorld()
    {
        var made = World(Hub);
        bossRush = true;
        Generate(Hub);
        if (game != made) throw new Exception("the world changed inside the generator");
    }
    static void Generate(string level)
    {
        biomeName = level;
        Field(typeof(SessionTeardown), "randSeed").SetValue(null, 41d);
        var mod = ModEntry.Instance;
        var get = Method(typeof(ModEntry), "Hook__LevelStruct_get");
        var biome = RuntimeHelpers.GetUninitializedObject(get.GetParameters()[2].ParameterType);
        var rng = Blank<dc.libs.Rand>();
        dc.level.Hook__LevelStruct.orig_get take = (_, _, _) => Blank<dc.level.LevelStruct>();
        // The seed belongs to this generateGraph call. Calling get outside it leaves a claim with no owner.
        dc.level.Hook_LevelGen.orig_generateGraph grow = (_, _, _, _) =>
        {
            asked = Environment.TickCount64;
            Call(typeof(ModEntry), "Hook__LevelStruct_get", mod, take, null, biome, rng);
            seedUsed = (double)Field(typeof(SessionTeardown), "randSeed").GetValue(null);
            generated++;
            return Blank<dc.level.RoomNode>();
        };
        Call(typeof(ModEntry), "Hook_LevelGen_generateGraph", mod, grow, null, null, biome, rng);
        biomeName = Hub;
    }
    static string State => $"launches={launches} generated={generated} seed={seedUsed} graph={graphUsed} session={(Alive ? "alive" : "ended")} frames={frames} slowest={slowest}ms notice='{Notice()}'";
    static bool Entered(double seed, int graph) => launches == 1 && generated == 1 && seedUsed == seed && graphUsed == graph && Alive && Notice() == "";
    static bool HeroBack => alpha == 1 && hud && music && !locked && !stairs && ModEntry.me == game?.hero;

    // ---- rows ----
    static void Late(string type, int late, int graphLate = 0)
    {
        Begin();
        Press(2, type);
        Pair(late, 10, .25, graphLate);
        if (type == "custom")
        {
            Frames(20);
            ConfirmBosses();
        }
        bool wait = late + graphLate >= 250;
        Until(() => generated != 0 && Environment.TickCount64 > asked + 50 || !Alive, 8000 + late);
        Frames(3);
        Check(Entered(.25, 11) && (!wait || frames > (late + graphLate) / 30) && slowest < 1000, $"guest first, {type}, pair {late}+{graphLate} ms late", State);
    }
    static void HostFirst(string type)
    {
        Begin();
        Press(2, type);
        Send(Seed(Hub, 10, .25), Graph(Hub, 11, 10, .25));
        if (type == "custom") { Frames(20); ConfirmBosses(); }
        Until(() => entered != 0, 3000);
        bool now = launches == 1;
        Until(() => generated != 0 || !Alive, 3000);
        Frames(3);
        Check(now && Entered(.25, 11), $"host first, {type}, pair is here before the launch", State);
    }
    static void Never()
    {
        Begin();
        Press(2, "shortSimple");
        Until(() => entered != 0, 3000);
        int before = frames;
        Until(() => !Alive, 20000);
        long waited = Environment.TickCount64 - entered;
        Frames(3);
        Check(!Alive && waited is >= 15000 and < 18000 && launches == 0 && locks > 100 && frames - before > 300 && slowest < 1000,
            "pair never comes", $"left after {waited} ms, {State}");
        Check(Notice() == "Boss Rush did not synchronize. Join again when your partner is back from it.", "pair never comes", $"the player reads '{Notice()}'");
        Check(Sent.Any(l => l.StartsWith("LSEEDREQ|" + Hub)) && Sent.Any(l => l.StartsWith("LGRAPHREQ|" + Hub)), "pair never comes", "the guest asked for the seed and the graph again");
    }
    // The host's caches still hold the pair of a rush that he played before this guest came. His baseline carries it over, and he
    // answers a request with it as long as his new rush has no level.
    static void Stale(bool resent)
    {
        Begin();
        Send(Seed(Hub, 7, .9), Graph(Hub, 8, 7, .9));
        Press(2, "longHard");
        if (resent) { Until(() => entered != 0, 3000); Send(Seed(Hub, 7, .9), Graph(Hub, 8, 7, .9)); }
        Pair(250, 10, .25);
        Until(() => generated != 0 || !Alive, 5000);
        Frames(3);
        Check(Entered(.25, 11), $"stale pair of an earlier rush, {(resent ? "from the baseline and again after a request" : "from the baseline")}", State);
    }
    static void Leaves(string how, int rtt = 0)
    {
        var host = how == "restart" ? HostBoundary("shortHard", rtt) : default;
        Begin(hostSession: host.Id);
        Press(2, "shortHard", hostLines: host.Entry);
        Until(() => entered != 0, 3000);
        Frames(10);
        bool held = launches == 0 && locks > 0;
        var old = game;
        if (how == "partner gone") Call(typeof(NetNode), "CleanupClient", net);
        else if (how == "session left") Lobby.StopNetworkFromMenu();
        else Across(rtt, host.Begin);
        Frames(3);
        bool back = game == old && HeroBack && launches == 0;
        // Nothing may start later out of the cancelled wait.
        if (Alive) Send(Seed(Hub, 10, .25), Graph(Hub, 11, 10, .25));
        Until(() => false, FadeMs + 100);
        Check(held && back && launches == 0 && generated == 0 && (how != "restart" || host.Kept && net.RestartPending),
            $"{how} during the wait" + (rtt == 0 ? "" : $" RTT={rtt}"),
            $"held={held} hero back={back} alpha={alpha} hud={hud} music={music} locked={locked} stairs={stairs} {State}");
    }
    static void HostCancels(bool inScene)
    {
        Begin();
        Press(2, "longSimple");
        if (!inScene) { Until(() => entered != 0, 3000); Frames(5); }
        Send(RunLaunchWireCodec.BuildCancelLine(new(session, 2, 2, "boss_selector_closed")));
        Until(() => entered != 0, 3000);
        Frames(3);
        bool back = launches == 0 && HeroBack && Alive;
        string first = State;
        Until(() => false, FadeMs + 100);
        if (back)
        {
            Press(3, "longSimple");
            Pair(250, 12, .75);
            Until(() => generated != 0 || !Alive, 5000);
            Frames(3);
        }
        Check(back && Entered(.75, 13), $"host changes his mind {(inScene ? "during the door scene" : "during the wait")}, then both enter", $"hero back={back} [{first}] then {State}");
    }
    static bool RestartMode(ref Mode __result) { __result = Blank<Mode.NewGame>(); return false; }
    static bool holdHero;
    static Hero loadingHero;
    static void BuildPrison(dc.User user, Mode mode)
    {
        GameDataSync.user_hook_new_game((_, _, _, _, _, _) =>
        {
            World(RestartWire.Level);
            Generate(RestartWire.Level);
        }, user, 999, null, false, false, mode);
    }
    static bool Reload()
    {
        if (restartMain != null) return true; // exercise RestartCurrentWorldWithLoading itself
        if (holdHero && !net.IsHost)
        {
            bossRush = false;
            BuildPrison(game.user, Blank<Mode.NewGame>());
            if (GameDataSync.Seed != net.Restart.RunSeed || seedUsed != .625 || graphUsed != 15)
                throw new Exception("wrong replacement world");
            loadingHero = game.hero;
            game.hero = ModEntry.me = null;
            return false;
        }
        // The restart's native constructor has no door. The two generator callbacks record the pair they used.
        Call(typeof(GameDataSync), "ClearSameRunRestart", null);
        bossRush = false;
        World(RestartWire.Level);
        if (!net.IsHost)
        {
            var r = net.Restart;
            if (!r.RecordSeed(r.Generation, r.SeedSequence, Environment.TickCount64) ||
                !r.RecordGraph(r.Generation, r.GraphSequence, Environment.TickCount64)) throw new Exception("restart pair was not claimed");
        }
        return false;
    }
    static void ReturnTogether(params string[] lines)
    {
        Lobby.MarkInRun();
        Send(lines);
        if (!net.RestartPending) throw new Exception("the restart was not taken");
        Frames(4);
        if (net.RestartPending || net.Restart.Phase != RestartPhase.Committed || bossRush)
            throw new Exception("failed to return together: " + net.Restart.Phase + " " + net.Restart.Failure);
    }
    const string PrisonGraph = "{\"LevelId\":\"PrisonStart\",\"Seq\":15,\"PostGraphRandSeed\":53,\"Nodes\":[{\"Uid\":\"root\",\"RType\":\"start\"}]}";
    static void Twice()
    {
        var host = HostBoundary("shortSimple", 0, joined:true);
        Begin(hostSession:host.Id);
        Press(2, "shortSimple", hostLines:host.Entry);
        Pair(250, 10, .25);
        Until(() => generated != 0 || !Alive, 5000);
        Frames(3);
        bool one = Entered(.25, 11);
        string first = State;
        if (one)
        {
            // Once the first rush loaded, nothing is displaced. No RUNCANCEL accompanies the return.
            ReturnTogether(host.Begin.Concat(host.Pair).ToArray());
            Send(RunLaunchWireCodec.BuildReadyLine(new(session, 2, 2, RestartWire.Level))); Frame();
            Press(3, "longHard");
            Until(() => entered != 0, 3000);
            Send(Seed(Hub, 10, .25), Graph(Hub, 11, 10, .25)); // the host answers a request out of his cache
            Pair(250, 20, .75);
            Until(() => generated != 0 || !Alive, 5000);
            Frames(3);
        }
        Check(one && Entered(.75, 21), "two rushes in a row", $"[{first}] then {State}");
    }
    static void CustomSlowHost(string route = "custom")
    {
        Begin();
        Press(2, "custom", route);
        WaitForSelector(route);
    }
    static void WaitForSelector(string route)
    {
        Frames(20);
        ConfirmBosses();
        Until(() => entered != 0, 3000);
        Frames(3);
        bool free = launches == 0 && HeroBack && Messages.SequenceEqual(new[] { "Waiting for the host to choose the bosses." });
        string first = State;
        if (route != "custom" || free) Until(() => !Alive, 16000);
        bool patient = Alive && launches == 0;
        if (Alive) Send(Seed(Hub, 10, .25), Graph(Hub, 11, 10, .25));
        Until(() => generated != 0 || !Alive, 5000);
        Frames(3);
        Check(free && patient && Entered(.25, 11), $"custom, route={route}, the host still chooses after 16 s", $"free={free} patient={patient} [{first}] then {State}");
    }
    // The reserved launch of the host has run out in his window, and his entrance commits the next one without a type.
    static void CustomRenewed()
    {
        Begin();
        Press(2, "custom");
        Frames(20);
        ConfirmBosses();
        Until(() => entered != 0, 3000);
        Frames(3);
        bool held = launches == 0;
        Send(Commit(3, ""), Execute(3), Seed(Hub, 10, .25), Graph(Hub, 11, 10, .25));
        Until(() => generated != 0 || !Alive, 3000);
        Frames(3);
        Check(held && Entered(.25, 11), "custom, the host's launch is renewed after five minutes", State);
    }
    static void CustomGuestCloses(bool hall, bool renew)
    {
        Begin();
        Press(2, "custom");
        Frames(5);
        Set(door, "isCustomBossRushUIOpen", false);
        Field(typeof(LevelExitSync), "_localPressed").SetValue(exits, true);
        Frames(3);
        if (hall)
        {
            // A Z-door changes Level twice, keeping the Game and its hero.
            foreach (var id in new[] { "PrisonStart", "BossRushZone" })
            {
                var level = Blank<Level>();
                var map = Blank<dc.level.LevelMap>();
                Set(map, "id", Text(id)); Set(level, "map", map); Set(level, "game", game);
                Set(game.hero, "_level", level); Set(game, "curLevel", level);
                Call(typeof(LevelExitSync), "ResetLevelState", exits, level);
            }
            door = Blank<BossRushDoor>();
            Set(door, "bossRushType", Text("custom")); Set(door, "_level", game.curLevel);
        }
        if (renew) { Send(Commit(3, ""), Execute(3)); Frame(); }
        int opened = 0;
        var hook = Method(typeof(LevelExitSync), "Hook_BossRushDoor_onActivate").CreateDelegate<Hook_BossRushDoor.hook_onActivate>(exits);
        hook((_, _, _) => { opened++; Activate("custom"); }, door, game.hero, false);
        Frames(3);
        bool again = opened == 1;
        if (again) { ConfirmBosses(); Pair(40, 10, .25); }
        Until(() => generated != 0 || !Alive, again ? 5000 : 500);
        Frames(3);
        Check(again && Entered(.25, 11), $"custom, the guest reopens the list, another Level={hall}, renewed={renew}", $"opened again={opened} {State}");
    }
    static void SplitRenewal(string type, bool beforeTick, bool duringScene)
    {
        Begin();
        Press(2, type);
        bool custom = type == "custom";
        if (custom) ConfirmBosses();
        if (duringScene) Frames(sceneFrames - 1);
        else Until(() => entered != 0, 1000);
        if (beforeTick) afterDrain = () => Send(Commit(3, ""));
        else Send(Commit(3, ""));
        Frame();
        if (beforeTick) Frame();
        bool held = Alive && launches == 0 && (custom ? alpha == 1 && !locked : locked);
        Send(Execute(3), Seed(Hub, 14, .75), Graph(Hub, 15, 14, .75));
        Until(() => generated != 0 || !Alive, 1250);
        Check(held && Entered(.75, 15) && GameDataSync.Seed == 403,
            $"renewed {type}, framed after drain={beforeTick}, at scene end={duringScene}, execute next tick", $"held={held} {State}");
    }
    static void PlainWrongRoute()
    {
        Begin();
        Press(2, "shortSimple", "custom");
        Until(() => entered != 0, 1000);
        bool held = locked && alpha == 0 && Messages.Count == 0;
        var pending = Field(typeof(Lobby), "_rushEntrance").GetValue(null);
        var wait = (GameDataSync.LevelPairWait)pending.GetType().GetProperty("Wait").GetValue(pending);
        Check(held && wait.Deadline - entered is >= 14999 and <= 15100, "plain door with older custom route",
            $"locked={locked}, budget={wait.Deadline-entered} ms");
    }
    static void CancelAndReserve()
    {
        Begin();
        Press(2, "custom");
        ConfirmBosses();
        Until(() => entered != 0, 1000);
        Send(RunLaunchWireCodec.BuildCancelLine(new(session, 2, 2, "boss_selector_closed")),
            Commit(3, "shortSimple"), Execute(3)); // a press, no EXITCOMMIT
        Frames(3);
        Check(Alive && launches == 0 && Field(typeof(Lobby), "_rushEntrance").GetValue(null) == null,
            "cancel then a different reservation in one frame", State);
    }
    const string Closed = "The host closed the boss list. Press the door again.";
    static void ReserveWhileChoosing(string next, bool confirm, int rtt)
    {
        Begin();
        Press(2, "custom");
        if (next == "custom")
        {
            Set(door, "isCustomBossRushUIOpen", false);
            Frame();
            var hook = Method(typeof(LevelExitSync), "Hook_BossRushDoor_onActivate").CreateDelegate<Hook_BossRushDoor.hook_onActivate>(exits);
            hook((_, _, _) => Activate("custom"), door, game.hero, false);
            if (!door.isCustomBossRushUIOpen || (bool)Field(typeof(LevelExitSync), "_localPressed").GetValue(exits))
                throw new Exception("the guest did not reopen through the marker");
        }
        Across(rtt, RunLaunchWireCodec.BuildCancelLine(new(session, 2, 2, "boss_selector_closed")), Commit(3, next), Execute(3));
        bool hidden = Messages.Count == 0 && Lobby.GuestChoosingBosses && Lobby.HasPendingRemoteBossRushLaunch();
        if (confirm) ConfirmBosses(); else Set(door, "isCustomBossRushUIOpen", false);
        Frames(SceneFrames + 2);
        bool clear = Field(typeof(Lobby), "_rushEntrance").GetValue(null) == null && Lobby.UnusedBossRushWorld == IntPtr.Zero;
        Across(rtt, Seed(Hub, 14, .75), Graph(Hub, 15, 14, .75));
        Check(hidden && clear && Alive && launches == 0 && HeroBack && !Lobby.GuestChoosingBosses &&
            Messages.SequenceEqual(new[] { Closed }), $"reservation only, {next}, confirm={confirm} RTT={rtt}",
            $"hidden={hidden} clear={clear} launches={launches} text={string.Join(" / ", Messages)}");
    }
    static void ResetSelector(int rtt)
    {
        Begin(); Press(2, "custom");
        bool watched = Lobby.GuestChoosingBosses;
        Call(typeof(LevelExitSync), "ResetLevelState", exits, Blank<Level>());
        Across(rtt, RunLaunchWireCodec.BuildCancelLine(new(session, 2, 2, "boss_selector_closed")));
        Check(watched && !Lobby.GuestChoosingBosses && Messages.SequenceEqual(new[] { Closed }),
            $"level drops the watched selector RTT={rtt}", $"choosing={Lobby.GuestChoosingBosses} text={string.Join(" / ", Messages)}");
    }
    static void CancelText(string reason, int rtt)
    {
        Begin(); language = "es";
        Across(rtt, Commit(2, "custom"), Execute(2));
        Across(rtt, RunLaunchWireCodec.BuildCancelLine(new(session, 2, 2, reason)));
        Check(Alive && RunLaunchCoordinator.GetPlayingRunSequence() == 1 && !Lobby.HasPendingRemoteBossRushLaunch() &&
            (reason.StartsWith("boss rush") ? Messages.SequenceEqual(new[] { "El anfitrión canceló el inicio de la partida cooperativa." }) : Messages.Count == 0),
            $"cancel {reason} RTT={rtt}", $"text={string.Join(" / ", Messages)}");
    }
    static void DuringScene()
    {
        Begin();
        Press(2, "custom");
        ConfirmBosses();
        Send(RunLaunchWireCodec.BuildCancelLine(new(session, 2, 2, "boss_selector_closed")),
            Commit(3, "custom"), Execute(3), "EXITCOMMIT|3|3|4|PrisonStart|BossRush/custom");
        Frames(2);
        bool once = activated == 1 && !door.isCustomBossRushUIOpen && net.LastAppliedExitTransitionSequence == 3;
        Send(Seed(Hub, 14, .75), Graph(Hub, 15, 14, .75));
        Until(() => generated != 0 || !Alive, 1500);
        Check(once && Entered(.75, 15), "second exit commit during UseBRDoor", $"windows={activated} {State}");
    }
    static void SelectorNotice(string lang, bool waiting)
    {
        Begin();
        language = lang;
        Press(2, "custom");
        if (waiting) { ConfirmBosses(); Until(() => entered != 0, 1000); }
        Messages.Clear();
        var cancel = RunLaunchWireCodec.BuildCancelLine(new(session, 2, 2, "boss_selector_closed"));
        Send(cancel, cancel); Frames(2);
        if (!waiting) { ConfirmBosses(); Frames(SceneFrames + 2); }
        string expected = lang switch
        {
            "ru" => "Хост закрыл список боссов. Нажмите на дверь ещё раз.",
            "es" => "El anfitrión cerró la lista de jefes. Vuelve a activar la puerta.",
            _ => "The host closed the boss list. Press the door again."
        };
        Check(Alive && launches == 0 && Messages.SequenceEqual(new[] { expected }), $"host closed the list, waiting={waiting}, {lang}",
            string.Join(" / ", Messages));
    }
    static void NextLevels()
    {
        Begin(); Press(2, "shortSimple");
        Send(Seed(Hub, 10, .25), Graph(Hub, 11, 10, .25));
        Until(() => generated == 1, 1500);
        Lobby.MarkInRun();
        var original = RunLaunchCoordinator.GetCurrentRemoteDescriptor();
        int seq = 20;
        foreach (var level in new[] { "Bridge", Hub })
        {
            var cine = Blank<dc.cine.LevelTransition>();
            Set(cine, "parent", game); Set(cine, "mainId", Text(level));
            game.curCine = cine;
            int calls = 0;
            Action<dc.cine.LevelTransition> load = _ => { calls++; Generate(level); Set(game.curLevel.map, "id", Text(level)); };
            bool held = (bool)Call(Csf, "DeferNativeTransitionLoad", null, load, cine);
            Send(Seed(level, seq, .875)); Frame();
            Call(Csf, "TickNativeTransitionGates", null);
            held &= calls == 0;
            Send(Graph(level, seq + 1, seq, .875)); Frame();
            Call(Csf, "TickNativeTransitionGates", null);
            Call(Csf, "TickNativeTransitionGates", null);
            game.curCine = null;
            Check(Alive && held && calls == 1 && seedUsed == .875 && graphUsed == seq + 1 && original is { BossRush:true } &&
                  original == RunLaunchCoordinator.GetCurrentRemoteDescriptor(), "next level inside rush, " + level,
                $"held={held}, calls={calls} {State}");
            seq += 2;
        }
    }
    static void HostSeat()
    {
        Begin(false);
        Lobby.StopNetworkFromMenu();
        net = (NetNode)Session("Start", NetRole.Host);
        Field(typeof(NetNode), "ID").SetValue(net, 1);
        World("PrisonStart");
        Lobby.MarkInRun();
        Lobby._serverSeedSequence = 1;
        if (!Lobby.PrecommitHostBossRushRunSeed("custom", 0, 0, out _, out int seq)) throw new Exception("host precommit");
        door = Blank<BossRushDoor>();
        Set(door, "bossRushType", Text("custom")); Set(door, "_level", game.curLevel);
        Call(typeof(LevelExitSync), "TriggerExitTransition", exits, door, game.hero, (Action)(() => Activate("custom")));
        Frames(3);
        bool kept = Lobby.HasPrecommittedHostBossRushLaunch();
        Set(door, "isCustomBossRushUIOpen", false);
        Frames(3);
        Check(kept && !Lobby.HasPrecommittedHostBossRushLaunch(), "host seat, custom", $"he closes his window: reserved launch {(Lobby.HasPrecommittedHostBossRushLaunch() ? "stays" : "is taken back")} (seq {seq})");

        // The host never waits for his guest in the launch itself.
        if (!Lobby.PrecommitHostBossRushRunSeed("shortSimple", 0, 0, out _, out _)) throw new Exception("host precommit");
        launches = 0;
        long before = Environment.TickCount64;
        Lobby.OnMainLaunchGame((_, _, _, _) => launches++, null, Blank<Mode.NewBossRushGame>(), null, null);
        Check(launches == 1 && Environment.TickCount64 - before < 1000, "host seat", $"native launch at once, launches={launches}");
        Lobby.StopNetworkFromMenu();
    }

    // Real host state and the replay that a later guest gets, including the compatibility SEED.
    static string Cached(string name) => (string)Field(typeof(NetNode), "_cachedHost" + name).GetValue(net);
    static string[] Replay()
    {
        var seq = Field(typeof(NetNode), "_cachedHostRunSeedSequence").GetValue(net);
        var seed = Field(typeof(NetNode), "_cachedHostSeed").GetValue(net);
        return new[] { "RUNCOMMIT|" + Cached("RunCommitPayload"), $"SEED|{seq}|{seed}|" + Cached("LaunchKind"),
            "RUNEXEC|" + Cached("RunExecutePayload"), "RUNREADY|" + Cached("RunReadyPayload") };
    }
    static bool CanJoin()
    {
        var ctx = Call(Csf, "CaptureConnectionContext", null, new object());
        return (bool)Field(ctx.GetType(), "LateJoin").GetValue(ctx);
    }
    static void HostPlaying(bool continued = false)
    {
        Begin(false);
        Lobby.StopNetworkFromMenu();
        net = (NetNode)Session("Start", NetRole.Host);
        SetIn(net, "ID", 1);
        World("PrisonStart");
        Call(typeof(LevelExitSync), "ResetLevelState", exits, game.curLevel);
        if (continued)
        {
            Alone();
            var normal = TwinCells.Difficulty.CoopDifficulty.Normal;
            TwinCells.Difficulty.CoopDifficultyHooks.Session.TrySetContinue(normal, 0);
            TwinCells.Difficulty.CoopDifficultyHooks.BeginHostRun(net, normal, 0, "continue");
            Lobby.RememberPendingLaunch(PendingLaunchAction.LoadSave, false, false, sendToRemote:false);
            net.SendGeneratePayload(Lobby.BuildGeneratePayloadJson(new Lobby.LevelDescSync { LevelId = "PrisonStart" }, "", true));
            if (!Lobby.CommitHostContinuedRun(net, 401, "PrisonStart", 0, 1)) throw new Exception("Continue failed");
            Lobby.MarkInRun();
            return;
        }
        Lobby._serverSeedSequence = 1;
        var run = RunLaunchCoordinator.CreateOrReuseHostDescriptor(401, 1, RunLaunchDescriptor.NewGameKind, "PrisonStart",
            .5, 0, 0, 0, 0, 2, 0);
        net.SendRunLaunchCommit(run);
        net.SendSeed(1, 401, run.LaunchKind);
        net.SendRunLaunchExecute(RunLaunchCoordinator.MarkHostExecute(run));
        RunLaunchCoordinator.MarkLocalLoading(1, "host playing");
        Lobby.MarkInRun();
        if (!CanJoin()) throw new Exception("host never reached Playing");
    }
    static void HostPress(string type)
    {
        door = Blank<BossRushDoor>();
        Set(door, "bossRushType", Text(type)); Set(door, "_level", game.curLevel);
        Set(door, "cx", type == "custom" ? 7 : 3); Set(door, "cy", 4);
        var hook = Method(typeof(LevelExitSync), "Hook_BossRushDoor_onActivate").CreateDelegate<Hook_BossRushDoor.hook_onActivate>(exits);
        hook((_, _, _) => throw new Exception("uncommitted door opened"), door, game.hero, false);
    }
    static void ReplayJoin(string[] lines, int seq, string level, string why, bool playing)
    {
        Begin(false);
        Lobby.StoreTitleScreen(titleScreen);
        if (!RunLaunchWireCodec.TryDecodeCommit(lines[0].Split('|')[1], out var run, out _)) throw new Exception("invalid host replay");
        session = run.SessionId;
        Send(lines);
        Send(Seed("PrisonStart", 18, .625), Graph("PrisonStart", 19, 18, .625), "BOSSRUNE|0");
        Frame();
        Lobby.ReceiveGeneratePayload("{\"launchAction\":\"NewGame\",\"levelDesc\":{\"LevelId\":\"PrisonStart\"}}");
        if (playing) LateJoin(seq, level);
        JoinFrames(4);
        Check(playing && starts == 1 && Alive && Notice() == "", why + ", rejoin on " + level,
            $"late={playing} starts={starts} route={run.Route} alive={Alive} notice='{Notice()}'");
    }
    static void Unused(string how)
    {
        HostPlaying();
        if (how == "partner") { HostPeer(); realReady = true; }
        var original = Replay();
        HostPress("shortSimple");
        bool reserved = Lobby.HasPrecommittedHostBossRushLaunch() && !CanJoin();
        if (how == "floor") Call(typeof(LevelExitSync), "ResetLevelState", exits, Blank<Level>());
        else if (how == "partner") { Alone(); Lobby.NotifyRemoteDisconnected(NetRole.Host); }
        else ((ModCore.Events.Interfaces.Game.Hero.IOnHeroUpdate)exits).OnHeroUpdate(1d / 60);
        var replay = Replay();
        bool playing = CanJoin();
        Check(reserved && playing && !Lobby.HasPrecommittedHostBossRushLaunch() && original.SequenceEqual(replay),
            "unused press, host leaves " + how, $"reserved={reserved} playing={playing} cache restored={original.SequenceEqual(replay)}");
        if (how == "circle") ReplayJoin(replay, 1, "SewerShort", "unused press", playing);
        if (how == "partner")
        {
            activated = 0; Messages.Clear();
            HeroTick(door);
            bool immediate = activated == 1 && scene != null && net.NextExitTransitionSequence == 1 &&
                Lobby.HasPrecommittedHostBossRushLaunch() && !net.HasRemote && Messages.Count == 0;
            Check(immediate, "partner left, same press enters on first tick", $"doors={activated} exits={net.NextExitTransitionSequence}");
        }
    }
    static void Alone()
    {
        ((IDictionary)Field(typeof(NetNode), "_steamClients").GetValue(net)).Clear();
        SetIn(net, "_connectedClientCount", 0);
    }
    static void OtherCircle()
    {
        HostPlaying();
        var original = Replay();
        HostPress("shortSimple");
        var exit = Blank<Exit>();
        var name = Text("SewerShort"); Set(name, "length", 10);
        Set(exit, "_level", game.curLevel); Set(exit, "cx", 9); Set(exit, "cy", 4); Set(exit, "destLevel", name);
        realReady = true;
        HeroTick(exit);
        bool released = !Lobby.HasPrecommittedHostBossRushLaunch() && Lobby.ReservedBossRushDoor == null &&
            original.SequenceEqual(Replay()) && net.NextExitTransitionSequence == 0 &&
            (bool)Field(typeof(LevelExitSync), "_localInsideCircle").GetValue(exits) &&
            !(bool)Field(typeof(LevelExitSync), "_localPressed").GetValue(exits);
        int calls = 0;
        Method(typeof(LevelExitSync), "Hook_Exit_onActivate").CreateDelegate<Hook_Exit.hook_onActivate>(exits)(
            (_, _, _) => calls++, exit, game.hero, false);
        Check(released && calls == 1 && net.NextExitTransitionSequence == 1, "straight into ordinary exit circle",
            $"released={released} ordinary calls={calls} exits={net.NextExitTransitionSequence}");
    }
    static void LongReservation(int rtt)
    {
        HostPlaying(); HostPress("shortSimple");
        var run = RunLaunchCoordinator.GetCurrentHostDescriptor();
        Lobby._precommittedHostSeedExpiresAtTicks = 1;
        HeroTick(door);
        Thread.Sleep(rtt / 2);
        RunLaunchCoordinator.ReceiveClientQueued(new(run.SessionId, run.RunId, run.Sequence, true, ""));
        activated = 0; realReady = true;
        HeroTick(door);
        bool consumed = Lobby.TryConsumePrecommittedHostRunSeed(run.LaunchKind, out int seed, out int seq);
        Check(activated == 1 && consumed && seed == run.RunSeed && seq == run.Sequence,
            $"reserved circle past five minutes RTT={rtt}", $"doors={activated} seed retained={consumed}");
    }
    static void ContinueAlone(int rtt)
    {
        HostPlaying(continued:true);
        bool solo = !net.HasRemote && CanJoin() && RunLaunchCoordinator.GetCurrentHostDescriptor().LaunchKind == RunLaunchDescriptor.ContinueKind;
        var rush = EnterHost("shortSimple");
        int native = 0;
        Lobby.OnMainLaunchGame((_, _, _, _) => native++, null, Blank<Mode.LoadSave>(), null, null);
        bossRush = false; World("PrisonStart"); Lobby.MarkInRun();
        var run = RunLaunchCoordinator.GetCurrentHostDescriptor();
        var replay = Replay();
        var intent = RunLaunchCoordinator.GetPendingLaunchIntent();
        var gen = Cached("GeneratePayload");
        var playing = CanJoin();
        Begin(false);
        Lobby.StoreTitleScreen(titleScreen);
        session = run.SessionId;
        LateJoin(run.Sequence, "PrisonStart", run.RunId);
        Until(() => false, rtt / 2);
        Send($"LAUNCHMODE|{(int)intent.Action}|0|0|0||1", "GEN|" + gen, replay[0], replay[1], replay[2], replay[3]);
        // A cold receive slice can end after GEN. The first menu tick with RUNCOMMIT must refuse.
        Until(() => !Alive || RunLaunchCoordinator.GetCurrentRemoteDescriptor() != null, 250);
        bool immediate = !Alive && starts == 0 && Notice() == "You can't join this run.";
        JoinFrames(4);
        Check(solo && native == 1 && playing && rush.BossRush && run.HasSameIdentity(rush) && !run.BossRush &&
            run.LaunchKind == RunLaunchDescriptor.ContinueKind && intent.Action == PendingLaunchAction.LoadSave &&
            RunLaunchWireCodec.TryDecodeCommit(replay[0].Split('|')[1], out var cached, out _) && cached == run &&
            replay[1].EndsWith("|" + run.LaunchKind) && immediate && !Alive && starts == 0 && Notice() == "You can't join this run." &&
            Notice("Detail") == "The host is playing a continued solo save.", $"Continue alone, rush, LoadSave, late join RTT={rtt}",
            $"solo={solo} native={native} intent={intent.Action} kind={run.LaunchKind} playing={playing} immediate={immediate} notice='{Notice()}'");
    }
    static bool CommitDoor()
    {
        var run = RunLaunchCoordinator.GetCurrentHostDescriptor();
        RunLaunchCoordinator.ReceiveClientQueued(new(run.SessionId, run.RunId, run.Sequence, true, ""));
        if (!Lobby.TryBeginLocalBossRushLoad(out var reason)) throw new Exception(reason);
        if (!ReferenceEquals(door._level, game.hero._level)) throw new Exception("door and hero in different rooms");
        return exits.TryBeginCoordinatedTransition(net, door, game.hero);
    }
    static void Committed()
    {
        HostPlaying(); HostPress("custom");
        bool committed = CommitDoor();
        Call(typeof(LevelExitSync), "TriggerExitTransition", exits, door, game.hero, (Action)(() => Activate("custom")));
        Lobby.NotifyRemoteDisconnected(NetRole.Host);
        bool inList = Lobby.HasPrecommittedHostBossRushLaunch();
        ConfirmBosses();
        ((ModCore.Events.Interfaces.Game.Hero.IOnHeroUpdate)exits).OnHeroUpdate(1d / 60);
        Call(typeof(LevelExitSync), "ResetLevelState", exits, Blank<Level>());
        Check(committed && inList && Lobby.HasPrecommittedHostBossRushLaunch(), "committed exit survives disconnect, scene and level reset",
            $"committed={committed} list={inList} scene={Lobby.HasPrecommittedHostBossRushLaunch()}");
    }
    static void SwitchDoors(string first, string second)
    {
        HostPlaying();
        HostPress(first);
        var old = RunLaunchCoordinator.GetCurrentHostDescriptor();
        HostPress(second); // no intervening hero tick to clear the first press
        var next = RunLaunchCoordinator.GetCurrentHostDescriptor();
        Check(next.Sequence > old.Sequence && next.Route == second && next.BossRush &&
              RunLaunchWireCodec.TryDecodeCommit(Cached("RunCommitPayload"), out var replay, out _) && replay == next,
              $"same reservation, {first} then {second}", $"seq={old.Sequence}->{next.Sequence} route={next.Route}");
        if (second != "custom") return;
        if (!CommitDoor()) throw new Exception("switched door never committed");
        var lines = Replay();
        Begin(hostSession: old.SessionId);
        Send(RunLaunchWireCodec.BuildCommitLine(old), RunLaunchWireCodec.BuildExecuteLine(new(old.SessionId, old.RunId, old.Sequence)));
        Frame();
        if (next.Sequence != old.Sequence)
            Send(RunLaunchWireCodec.BuildCancelLine(new(old.SessionId, old.RunId, old.Sequence, "bossrush_door_left")));
        Press(next.Sequence, second, hostLines: new[] { lines[0], lines[2], lines[1] });
        WaitForSelector("after plain press");
    }
    static bool Ordinary(RunLaunchDescriptor run) => run is { BossRush:false, BossRushSeed:0, Route:"", LaunchKind:RunLaunchDescriptor.NewGameKind };
    static object HostPeer(bool tcp = false)
    {
        object peer;
        if (tcp)
        {
            Alone();
            peer = Blank<NetNode.ClientConnection>();
            SetIn(peer, "<AssignedId>k__BackingField", 2);
            SetIn(peer, "ReadyGeneration", -1L);
            SetIn(peer, "WorldWrites", new NetNode.PeerWorldWrites());
            SetIn(peer, "Receive", new TwinCells.Network.ReceiveInbox());
            ((IDictionary)Field(typeof(NetNode), "_clients").GetValue(net)).Add(2, peer);
            SetIn(net, "_listener", Blank<System.Net.Sockets.TcpListener>()); // IsAlive, no socket
            SetIn(net, "_useSteamTransport", false);
        }
        else peer = ((IDictionary)Field(typeof(NetNode), "_steamClients").GetValue(net))[2];
        Call(peer.GetType(), "TryCompleteHandshake", peer);
        ((HashSet<object>)Field(typeof(NetNode), "_worldReplayed").GetValue(net)).Add(peer);
        SetIn(net, "_connectedClientCount", 1);
        return peer;
    }
    static void Receipt(object peer, string line, int rtt)
    {
        Thread.Sleep(rtt / 2);
        ((ValueTask)Call(typeof(NetNode), "DispatchTransportLine", net, line, 2, peer)).GetAwaiter().GetResult();
        using (MainThreadPump.EnterFrame()) MainThreadPump.ProcessNetworkFrame();
        MainThreadPump.ProcessMainThreadQueue();
    }
    static RunLaunchDescriptor EnterHost(string type, bool renew = false)
    {
        HostPress(type);
        if (!(net.HasRemote ? CommitDoor() : exits.TryBeginCoordinatedTransition(net, door, game.hero)))
            throw new Exception("host could not commit the door");
        return LoadHostHub(renew);
    }
    static RunLaunchDescriptor LoadHostHub(bool renew)
    {
        const string kind = "dc.LaunchMode+BossRush";
        if (renew) Lobby._precommittedHostSeedExpiresAtTicks = 1; // five minutes in the selector, after EXITCOMMIT
        if (!Lobby.TryConsumePrecommittedHostRunSeed(kind, out int seed, out int seq))
        {
            if (!renew) throw new Exception("lost host seed");
            seed = 403;
            seq = Lobby.RegisterHostRunSeed(seed, kind, "user.newGame");
        }
        Lobby.CommitHostRunLaunchFromHook(seed, seq, kind);
        net.SendSeed(seq, seed, kind);
        RunLaunchCoordinator.MarkLocalLoading(seq, "host entered");
        bossRush = true; World(Hub);
        net.LastLiveWorld = game;
        Lobby.PublishInitialLevelSeed(Hub, .25, net);
        Lobby.MarkInRun();
        return RunLaunchCoordinator.GetCurrentHostDescriptor();
    }
    static void HostPair(int graph = 15)
    {
        Call(typeof(Lobby), "AdvanceRestart", null, net);
        net.SendLevelSeed("PrisonStart", .625);
        // The native generator advances this counter before publishing. BEGIN reads it on the next restart.
        Field(typeof(GameDataSync), "_nextLevelGraphSequence").SetValue(null, (long)graph);
        net.SendLevelGraph("PrisonStart", PrisonGraph.Replace("\"Seq\":15", "\"Seq\":" + graph), graph, 53);
        Lobby.MarkInRun();
        if (net.RestartPending) throw new Exception("host did not commit the restart");
    }
    // Capture only writes the actual boundary sends to this connection. The host can have a perfectly
    // good cached Begin even when BeginHostRestart has closed the guest as a racing join.
    static (Guid? Id, string[] Entry, string[] Hub, string[] Begin, string[] Pair, bool Kept) HostBoundary(
        string type, int rtt, string pause = null, string resumedReady = null, bool renew = false, bool joined = false)
    {
        HostPlaying();
        var peer = HostPeer();
        var id = RunLaunchCoordinator.GetCurrentHostDescriptor().SessionId;
        if (resumedReady == null)
        {
            Receipt(peer, RestartWire.WorldReady(0, 1), rtt);
            if (!Lines(RestartWire.WorldReadyAck(0, 1)).Any()) throw new Exception("M was never acknowledged");
            var rush = EnterHost(type, renew);
            if (joined) Receipt(peer, RestartWire.WorldReady(0, rush.Sequence), rtt);
        }
        else
        {
            HostPress(type);
            HeroTick(null);
            if (resumedReady.Length > 0) Receipt(peer, resumedReady, rtt);
        }
        var entry = Lines("RUNCOMMIT|").Take(1).Concat(Lines("RUNEXEC|").Take(1)).Concat(Lines("RUNCANCEL|")).ToArray();
        var hub = Lines("RUNCOMMIT|").TakeLast(1).Concat(Lines("RUNEXEC|").TakeLast(1)).Concat(Lines("RUNREADY|")).ToArray();
        SetIn(net, "_nextHostLevelSeedSequence", 12L);
        if (pause != null) Receipt(peer, pause, rtt);
        else if (resumedReady != null) Lobby.QueueHostRestart(net, 401);
        else Lobby.OnMainLaunchGame((_, _, _, _) => throw new Exception("unexpected solo return"), null, Blank<Mode.LoadSave>(), null, null);
        var begin = Lines("RESTART|begin|");
        bool kept = net.RestartPending && !dropped && begin.Length == 1;
        if (net.RestartPending) HostPair();
        return (id, entry, hub, begin, Lines("LSEED|PrisonStart|").Concat(Lines("LGRAPH|R|")).ToArray(), kept);
    }
    static string DuringLoad(int rtt, string[] lines)
    {
        Send(Commit(1, null), Execute(1)); Frames(2);
        RunLaunchCoordinator.MarkLocalLoading(1, "guest loading");
        Across(rtt, lines[0], lines[1]);
        if (Lines("RESTART|ready|").Any()) throw new Exception("ready before the guest hero");
        World("PrisonStart");
        Lobby.MarkInRun();
        if (Lines("RUNREADY|").Any() || Lines("RESTART|ready|").Any(l => l != RestartWire.WorldReady(0, 1)) ||
            Sent.Count(l => l.StartsWith("RUNQUEUED|")) != 1 || !Lobby.HasPendingRemoteBossRushLaunch())
            throw new Exception("guest did not reserve the door during load");
        Across(rtt, lines[2], lines[2]);
        Until(() => Lines("RESTART|ready|").Any(), 250);
        var ready = Lines("RESTART|ready|").SingleOrDefault() ?? "";
        if (ready != "" && (ready != RestartWire.WorldReady(0, 1) || RunLaunchCoordinator.GetSessionSnapshot().Phase != CoopSessionPhase.Playing))
            throw new Exception("wrong resumed ready " + ready);
        return ready;
    }
    static void Boundary(string where, int rtt)
    {
        string pause = null, ready = null;
        if (where == "guest pause")
        {
            Begin();
            Press(2, "custom");
            Set(door, "isCustomBossRushUIOpen", false); Frame();
            net.LastLiveWorld = game;
            Lobby.OnMainLaunchGame((_, _, _, _) => throw new Exception("guest restarted alone"), null, Blank<Mode.NewGame>(), null, null);
            pause = Sent.Single(l => l.StartsWith("RESTART|pause|"));
            if (pause != RestartWire.PauseRequest(0, 1)) throw new Exception("wrong pause identity " + pause);
        }
        if (where == "late hero")
        {
            Begin(false);
            ready = DuringLoad(rtt, new[] { Commit(2, "custom"), Execute(2),
                RunLaunchWireCodec.BuildCancelLine(new(session, 2, 2, "bossrush_door_left")) });
        }
        bool renewed = where == "renewed list";
        var host = HostBoundary("custom", rtt, pause, ready, renewed);
        Begin(ready == null, host.Id);
        if (ready == null)
        {
            Press(2, "custom", hostLines: host.Entry);
            if (!where.EndsWith("list")) { Set(door, "isCustomBossRushUIOpen", false); Frame(); }
            Across(rtt, host.Hub);
        }
        else if (DuringLoad(rtt, host.Entry) != ready) throw new Exception("resumed ready changed on host replay");
        Across(rtt, host.Begin);
        bool taken = net.RestartPending;
        Across(rtt, host.Pair);
        Frames(4);
        int seq = renewed ? 3 : ready == null ? 2 : 1;
        bool reported = Until(() => Lines(RestartWire.WorldReady(1, seq)).Any(), 300);
        var phase = RunLaunchCoordinator.GetSessionSnapshot().Phase;
        Check(host.Kept && taken && host.Pair.Length == 2 && Alive && net.Restart.Phase == RestartPhase.Committed &&
            !net.RestartPending && Ordinary(RunLaunchCoordinator.GetCurrentRemoteDescriptor()) &&
            phase == CoopSessionPhase.Playing && reported && RunLaunchCoordinator.GetPlayingRunSequence() == seq,
            $"real host restart, {where} RTT={rtt}", $"kept={host.Kept} begin={taken} pair={host.Pair.Length} phase={phase} ready={ready} reported={reported}");
    }
    // Send through the host's actual peer and compare its scripted inputs byte for byte with the
    // other seat's output below. Only the socket/SDK write is replaced. Never use a cached BEGIN.
    static string[] RestartWrites() => Lines("RESTART|begin|").Concat(Lines("LSEED|PrisonStart|"))
        .Concat(Lines("LGRAPH|R|")).ToArray();
    static void StartHostRestart(string cause)
    {
        SetIn(net, "_nextHostLevelSeedSequence", 12L);
        net.LastLiveWorld = game;
        if (cause.StartsWith("return"))
            Lobby.OnMainLaunchGame((_, _, _, _) => throw new Exception("solo return"), null, Blank<Mode.LoadSave>(), null, null);
        else if (cause == "death")
        {
            Lobby._deathRestartCooldownUntil = DateTime.MinValue;
            if (!Lobby.QueueHostRestartFromDeath()) throw new Exception("death refused");
        }
        else
            Lobby.OnMainLaunchGame((_, _, _, _) =>
            {
                if (net.ManualRestartDepartingWorld != game || !Lobby.BeginNativeHostRestart(net, 401))
                    throw new Exception("pause restart refused");
                Reload();
            }, null, Blank<Mode.NewGame>(), null, null);
        if (dropped || !net.RestartPending) throw new Exception("initial guest dropped");
        HostPair();
        Call(typeof(LevelExitSync), "ResetLevelState", exits, game.curLevel);
    }

    static bool Report(int generation, RunLaunchDescriptor run, string level, string ack, int rtt)
    {
        Lobby.MarkInRun();
        if (!Until(() => Lines("RESTART|ready|").Length > 0, 300) ||
            !Lines("RESTART|ready|").SequenceEqual(new[] { RestartWire.WorldReady(generation, run.Sequence) }) ||
            Lines("RUNREADY|").Length != 0 || ack == null) return false;
        Across(rtt, ack, ack);
        if (!Until(() => Lines("RUNREADY|").Length > 0, 300)) return false;
        Lobby.MarkInRun();
        Frame();
        return Lines("RESTART|ready|").Length == 1 && Lines("RUNREADY|").SequenceEqual(new[] {
            RunLaunchWireCodec.BuildReadyLine(new(run.SessionId, run.RunId, run.Sequence, level)) });
    }

    // As in ChallengeSeedJoin, supply only the fields read by IsAlive and HasAnyConnection.
    // No constructors, handles or I/O. Detach the stand-ins before the normal session teardown.
    sealed class TcpGuest : IDisposable
    {
        readonly NetNode guest = net;
        public TcpGuest()
        {
            var socket = Blank<System.Net.Sockets.Socket>();
            var client = Blank<System.Net.Sockets.TcpClient>();
            var stream = Blank<System.Net.Sockets.NetworkStream>();
            GC.SuppressFinalize(socket); GC.SuppressFinalize(client); GC.SuppressFinalize(stream);
            SetIn(socket, "_isConnected", true);
            client.Client = socket;
            SetIn(guest, "_client", client);
            SetIn(guest, "_stream", stream);
            SetIn(guest, "_useSteamTransport", false);
        }
        public void Dispose()
        {
            SetIn(guest, "_useSteamTransport", true);
            SetIn(guest, "_client", null);
            SetIn(guest, "_stream", null);
        }
    }

    static void Crossing(string cause, string outcome, bool tcp, int rtt)
    {
        bool first = cause is "first load" or "receipt";
        int g = first ? 0 : 1;
        string label = $"{cause}, {outcome}, {(tcp ? "TCP" : "Steam")} RTT={rtt}";
        HostPlaying();
        net.LastLiveWorld = game;
        var peer = HostPeer(tcp);
        Call(typeof(NetNode), "ObserveOwnRoom", net, 2, true); // both seats support the EXITCOMMIT room trailer
        string[] initial = null, restart = null, reservation, next = null, renewal = null, hub = null;
        string ack, queued, cancel = null, pause = null, hubAck = null;
        string firstExit = null, exit = null;
        RunLaunchDescriptor prison, rush;
        try
        {
            if (!first)
            {
                Receipt(peer, RestartWire.WorldReady(0, 1), 0);
                if (cause.StartsWith("return"))
                {
                    EnterHost(cause == "return" ? "shortSimple" : "custom");
                    initial = Replay();
                    firstExit = Lines("EXITCOMMIT|").Single();
                    if (cause == "return") Receipt(peer, RestartWire.WorldReady(0, 2), 0);
                }
                Writes.Clear();
                StartHostRestart(cause);
                restart = RestartWrites();
                if (restart.Length != 3) throw new Exception("missing restart pair");
            }
            prison = RunLaunchCoordinator.GetCurrentHostDescriptor();
            Writes.Clear();
            HostPress(outcome == "give up" ? "custom" : "longHard");
            rush = RunLaunchCoordinator.GetCurrentHostDescriptor();
            reservation = Replay().Take(3).ToArray();
            if (!rush.BossRush || !reservation.All(l => Lines(l).Any())) throw new Exception("incomplete reservation");
            Receipt(peer, RestartWire.WorldReady(g, 77), 0);
            Receipt(peer, RestartWire.WorldReady(g + 1, prison.Sequence), 0);
            if (Lines("RESTART|readyack|").Any()) throw new Exception("accepted unrelated ready");
            Receipt(peer, RestartWire.WorldReady(g, prison.Sequence), rtt);
            ack = Lines("RESTART|readyack|").SingleOrDefault();
            queued = RunLaunchWireCodec.BuildQueuedLine(new(rush.SessionId, rush.RunId, rush.Sequence, true, ""));
            Receipt(peer, queued, 0);
            if (!Lobby.TryBeginLocalBossRushLoad(out var reason)) throw new Exception(reason);
            if (outcome is "enter" or "give up")
            {
                if (!exits.TryBeginCoordinatedTransition(net, door, game.hero)) throw new Exception("host gate closed");
                exit = Lines("EXITCOMMIT|").Single();
                LoadHostHub(false);
                hub = Replay();
                if (outcome == "enter")
                {
                    Receipt(peer, RestartWire.WorldReady(g, rush.Sequence), rtt);
                    hubAck = Lines(RestartWire.WorldReadyAck(g, rush.Sequence)).SingleOrDefault();
                }
                else
                {
                    Writes.Clear();
                    SetIn(net, "_nextHostLevelSeedSequence", 12L);
                    Lobby.OnMainLaunchGame((_, _, _, _) => throw new Exception("solo return"), null, Blank<Mode.LoadSave>(), null, null);
                    if (!dropped && net.RestartPending) HostPair();
                    next = RestartWrites();
                }
            }
            else if (outcome == "expiry")
            {
                // Five-minute precommit deadline, then another press before the next hero tick.
                Lobby._precommittedHostSeedExpiresAtTicks = 1;
                if (!Lobby.PrecommitHostBossRushRunSeed("longHard", 3, 4, out _, out int renewed) || renewed <= rush.Sequence)
                    throw new Exception("host did not replace expired seed");
                cancel = Lines("RUNCANCEL|").Single();
                renewal = Replay().Take(3).ToArray();
            }
            else
            {
                HeroTick(null);
                cancel = Lines("RUNCANCEL|").Single();
                Writes.Clear();
                pause = RestartWire.PauseRequest(g, prison.Sequence);
                Receipt(peer, pause, rtt);
                if (!dropped && net.RestartPending) HostPair(25);
                next = RestartWrites();
            }
        }
        finally
        {
            if (tcp)
            {
                ((IDictionary)Field(typeof(NetNode), "_clients").GetValue(net)).Remove(2);
                SetIn(net, "_listener", null);
                SetIn(net, "_useSteamTransport", true);
            }
        }
        bool kept = !dropped && ack == RestartWire.WorldReadyAck(g, prison.Sequence) && (next == null || next.Length == 3);
        Begin(!first, prison.SessionId);
        using var wire = tcp ? new TcpGuest() : null;
        Call(typeof(NetNode), "ObserveOwnRoom", net, 1, true);
        if (first)
        {
            Send(Commit(1, null), Execute(1)); Frames(2);
            RunLaunchCoordinator.MarkLocalLoading(1, "first load");
        }
        else
        {
            if (cause == "return from list")
            {
                Press(2, "custom", hostLines:initial.Take(3).ToArray(), exit:firstExit);
                if (!Lobby.GuestChoosingBosses) throw new Exception("guest is not choosing");
            }
            else if (initial != null)
            {
                Press(2, "shortSimple", hostLines:initial.Take(3).ToArray(), exit:firstExit);
                Send(Seed(Hub, 10, .25), Graph(Hub, 11, 10, .25), initial[3]);
                if (!Until(() => generated != 0, 1500)) throw new Exception("first rush failed");
                Lobby.MarkInRun();
            }
            holdHero = true;
            Across(rtt, restart);
            if (net.Restart.Phase != RestartPhase.Loading || loadingHero == null || Lobby.IsInActualRun())
                throw new Exception("replacement hero was not held");
        }
        Writes.Clear(); Sent.Clear();
        if (cause == "receipt")
        {
            World(RestartWire.Level);
            Lobby.MarkInRun();
            if (!Until(() => Lines("RESTART|ready|").Any(), 300)) throw new Exception("no crossing receipt");
        }
        Across(rtt, reservation);
        if (cause != "receipt")
        {
            if (Lines("RESTART|ready|").Any() || Sent.Any(l => l.StartsWith("RUNQUEUED|"))) throw new Exception("premature ready");
            if (first) World(RestartWire.Level);
            else { holdHero = false; game.hero = ModEntry.me = loadingHero; }
            Lobby.MarkInRun();
        }
        bool reserved = Lobby.HasPendingRemoteBossRushLaunch() && RunLaunchCoordinator.GetCurrentRemoteDescriptor() == rush &&
            RunLaunchCoordinator.GetPlayingRunSequence() == prison.Sequence && Sent.Where(l => l.StartsWith("RUNQUEUED|")).SequenceEqual(new[] { queued });
        bool reported = Report(g, prison, RestartWire.Level, ack, rtt);
        if (cause != "receipt" && (!reserved || !reported || !kept))
        {
            Check(false, label, $"reserved={reserved} ready={reported} kept={kept} receipt={string.Join(",", Lines("RESTART|ready|"))}");
            return;
        }
        Across(rtt, reservation); // beacon replay after readiness
        bool once = reserved && reported && kept && Sent.Count(l => l.StartsWith("RUNQUEUED|")) == 1;
        if (cancel != null)
        {
            // Hold the cancellation on the guest's frame clock past the real 8 s retry budget.
            if (cause == "receipt") Until(() => false, 10_000);
            Across(rtt, cancel, cancel);
            Lobby.MarkInRun(); Frames(2);
            var live = RunLaunchCoordinator.GetCurrentRemoteDescriptor();
            once &= Ordinary(live) && live.HasSameIdentity(prison) && live.RunSeed == prison.RunSeed &&
                RunLaunchCoordinator.GetSessionSnapshot().Phase == CoopSessionPhase.Playing &&
                RunLaunchCoordinator.GetPlayingRunSequence() == prison.Sequence && !Lobby.HasPendingRemoteBossRushLaunch() &&
                Messages.Count == 0;
        }
        once &= Lines("RESTART|ready|").Length == 1 && Lines("RUNREADY|").Length == 1;
        Writes.Clear();
        if (renewal != null)
        {
            Across(rtt, renewal);
            Check(once && Alive && Lobby.HasPendingRemoteBossRushLaunch() && RunLaunchCoordinator.GetPlayingRunSequence() == prison.Sequence &&
                Sent.Count(l => l.StartsWith("RUNQUEUED|")) == 2 && !Lines("RESTART|ready|").Any(), label, $"renewed once={once}");
            return;
        }
        if (pause != null)
        {
            net.LastLiveWorld = game;
            Lobby.OnMainLaunchGame((_, _, _, _) => throw new Exception("guest restarted alone"), null, Blank<Mode.NewGame>(), null, null);
            once &= Sent.Where(l => l.StartsWith("RESTART|pause|")).SequenceEqual(new[] { pause });
        }
        else
        {
            Press(rush.Sequence, rush.Route, hostLines:Array.Empty<string>(), exit:exit);
            Across(rtt, hub);
            if (outcome == "enter")
            {
                Across(rtt, Seed(Hub, 20, .75), Graph(Hub, 21, 20, .75));
                Until(() => generated != 0, 1500);
                Check(once && Entered(.75, 21) && GameDataSync.Seed == rush.RunSeed &&
                    Report(g, rush, Hub, hubAck, rtt) && RunLaunchCoordinator.GetPlayingRunSequence() == rush.Sequence &&
                    Sent.Count(l => l.StartsWith("RUNQUEUED|")) == 1, label, $"once={once} {State}");
                return;
            }
            once &= Lobby.GuestChoosingBosses && !bossRush;
        }
        Across(rtt, next); Frames(3);
        var resumed = pause == null ? rush : prison;
        Check(once && Alive && !net.RestartPending && net.Restart.Phase == RestartPhase.Committed && !bossRush &&
            Ordinary(RunLaunchCoordinator.GetCurrentRemoteDescriptor()) && RunLaunchCoordinator.GetPlayingRunSequence() == resumed.Sequence &&
            Report(g + 1, resumed, RestartWire.Level, RestartWire.WorldReadyAck(g + 1, resumed.Sequence), rtt),
            label, $"once={once} ready={reported} kept={kept} phase={net.Restart.Phase} generation={net.Restart.Generation} failure={net.Restart.Failure}");
    }

    static void RestartSelector()
    {
        Begin(); Press(2, "custom");
        Across(86, RunLaunchWireCodec.BuildCancelLine(new(session, 2, 2, "boss_selector_closed")));
        bool held = Lobby.GuestChoosingBosses && (bool)Field(typeof(Lobby), "_bossListClosed").GetValue(null) && !Messages.Any();
        ReturnTogether(RestartWire.Begin(1, 401, 12, 12), RestartWire.Seed(1, 13, .625), RestartWire.Graph(1, 15, PrisonGraph));
        Call(typeof(LevelExitSync), "ResetLevelState", exits, game.curLevel);
        Check(held && Alive && !Lobby.GuestChoosingBosses && !(bool)Field(typeof(Lobby), "_bossListClosed").GetValue(null) &&
            Messages.Count == 0, "restart with a deferred list closure", $"held={held} text={string.Join(" / ", Messages)}");
    }

    // #5648:5,56-63 runs the destination inline if #8397 retired the old process.
    static bool InlineRestart(dc.Main __instance, Mode __0)
    {
        if (__instance != restartMain || __instance.curProcess != null || Game.Class.ME != null ||
            net.RestartPreviousWorld is not { destroyed:true, hud:null, user:not null } ||
            net.Restart.Phase != RestartPhase.Loading) throw new Exception("missing processless claim");
        Lobby.OnMainLaunchGame((main, mode, _, _) =>
        {
            HlFunc<dc.libs.Process> destination = () =>
            {
                BuildPrison(main.user, mode);
                return game;
            };
            Method(typeof(Lobby), "OnClientLaunchTransition").CreateDelegate<dc.Hook_Main.hook_transition>()(
                (_, _, next, _, _, _) => main.curProcess = next(), main, null, destination, default, null, null);
        }, __instance, __0, null, null);
        return false;
    }

    static void RestartInFade(bool retired)
    {
        var host = HostBoundary("custom", 86);
        Begin(hostSession:host.Id);
        Press(2, "custom", hostLines:host.Entry);
        Across(86, host.Hub.Concat(new[] { Seed(Hub, 10, .25), Graph(Hub, 11, 10, .25) }).ToArray());
        ConfirmBosses();
        if (!Until(() => fade != null, 1000)) throw new Exception("missing native fade");
        var old = game;
        restartMain = Blank<dc.Main>();
        restartMain.user = old.user;
        restartMain.curProcess = old;
        returnRetired = retired;
        try
        {
            Writes.Clear();
            Across(86, host.Begin);
            bool fading = net.Restart.Phase == RestartPhase.Collecting && fade != null;
            Until(() => fade == null && create == null, 1000);
            bool free = fading && restartMain.curProcess == null && Game.Class.ME == null && ModEntry.Instance.game == old &&
                old.destroyed && old.user != null && net.Restart.Phase == RestartPhase.Collecting && generated == 0;
            if (free) { Across(86, host.Pair); Frames(2); }
            Check(free && host.Kept && Alive && net.Restart.Phase == RestartPhase.Committed && !net.RestartPending &&
                generated == 1 && seedUsed == .625 && graphUsed == 15 && game != old && game == restartMain.curProcess &&
                Ordinary(RunLaunchCoordinator.GetCurrentRemoteDescriptor()) && RunLaunchCoordinator.GetPlayingRunSequence() == 2 &&
                Report(1, RunLaunchCoordinator.GetCurrentRemoteDescriptor(), RestartWire.Level, RestartWire.WorldReadyAck(1, 2), 86),
                $"BEGIN in fade, factory returned {(retired ? "retired Game" : "null")}",
                $"collecting without process={free} phase={net.Restart.Phase} failure={net.Restart.Failure} {State}");
        }
        finally { restartMain = null; returnRetired = false; }
    }

    static void SameSeed()
    {
        Begin();
        holdHero = true;
        Across(86, RestartWire.Begin(1, 402, 12, 12), RestartWire.Seed(1, 13, .625), RestartWire.Graph(1, 15, PrisonGraph));
        if (loadingHero == null) throw new Exception("missing restart hero");
        Writes.Clear(); Sent.Clear();
        Across(86, Commit(2, "shortHard"), "SEED|2|402|dc.LaunchMode+BossRush", Execute(2));
        holdHero = false;
        game.hero = ModEntry.me = loadingHero;
        Lobby.MarkInRun();
        bool queued = Lobby.HasPendingRemoteBossRushLaunch() && Sent.Count(l => l.StartsWith("RUNQUEUED|")) == 1;
        Across(86, RunLaunchWireCodec.BuildCancelLine(new(session, 2, 2, "bossrush_door_left")));
        var run = RunLaunchCoordinator.GetCurrentRemoteDescriptor();
        Check(queued && Ordinary(run) && run.Sequence == 1 && run.RunSeed == 402 &&
            Report(1, run, RestartWire.Level, RestartWire.WorldReadyAck(1, 1), 86),
            "same seed on two different launches", $"queued={queued} resumed={run?.Sequence}");
    }
    static void TcpBoundary(int ready)
    {
        HostPlaying();
        var run = EnterHost("custom");
        Alone(); // remove the default Steam seat before installing the TCP seat
        var peer = Blank<NetNode.ClientConnection>();
        SetIn(peer, "<AssignedId>k__BackingField", 2);
        peer.TryCompleteHandshake();
        SetIn(peer, "ReadyGeneration", 0L);
        SetIn(peer, "ReadyRunSequence", ready);
        var clients = (IDictionary)Field(typeof(NetNode), "_clients").GetValue(net);
        clients.Add(2, peer);
        ((HashSet<object>)Field(typeof(NetNode), "_worldReplayed").GetValue(net)).Add(peer);
        bool opened = net.BeginHostRestart(run.RunSeed) == 1;
        clients.Remove(2);
        bool racing = ready != 1 && ready != run.Sequence;
        Check(opened && dropped == racing && Lines("RESTART|begin|").Length == (racing ? 0 : 1),
            $"TCP restart ready={ready}", $"dropped={dropped}");
    }
    static void HostReturn(bool alone)
    {
        HostPlaying();
        var peer = alone ? null : HostPeer();
        if (alone) Alone();
        var rush = EnterHost("shortSimple");
        int seq = rush.Sequence;
        if (!alone) Receipt(peer, RestartWire.WorldReady(0, seq), 0);
        var entry = Replay();
        SetIn(net, "_nextHostLevelSeedSequence", 12L);
        int native = 0;
        Lobby.OnMainLaunchGame((_, _, _, _) => native++, null, Blank<Mode.LoadSave>(), null, null);
        string[] returned = null;
        if (!alone)
        {
            HostPair();
            returned = Lines("RESTART|begin|").Concat(Lines("LSEED|PrisonStart|")).Concat(Lines("LGRAPH|R|")).ToArray();
            if (dropped || returned.Length != 3 || native != 0) throw new Exception("host did not send the restart");
        }
        var run = RunLaunchCoordinator.GetCurrentHostDescriptor();
        var replay = Replay();
        var playing = CanJoin();
        string why = alone ? "solo LoadSave" : "common return";
        Check((!alone || native == 1) && playing && Ordinary(run) && run.HasSameIdentity(rush) &&
            RunLaunchWireCodec.TryDecodeCommit(Cached("RunCommitPayload"), out var cached, out _) && cached == run &&
            Cached("LaunchKind") == run.LaunchKind, why + ", host and cached commit", run.ToDiagnosticString());
        if (!alone)
        {
            Begin(hostSession: rush.SessionId);
            // The host produced these lines, including his actual restart seed and generation floors.
            Send(entry.Take(3).ToArray()); Frame();
            door = Blank<BossRushDoor>(); Set(door, "_level", game.curLevel); Set(door, "bossRushType", Text("shortSimple"));
            Send("EXITCOMMIT|2|3|4|PrisonStart|BossRush/shortSimple", Seed(Hub, 10, .25), Graph(Hub, 11, 10, .25), entry[3]);
            if (!Until(() => generated != 0, 1500)) throw new Exception("guest never entered");
            ReturnTogether(returned);
            Send(replay[3]); Frame();
            var remote = RunLaunchCoordinator.GetCurrentRemoteDescriptor();
            Check(Ordinary(remote) && remote == run && Lobby.LevelSyncFailed().StartsWith("Level failed") &&
                RunLaunchCoordinator.TryAcceptRemoteDescriptor(run, null, true, out _, out bool fresh, out _) && !fresh,
                "common return, guest accepts replay and ordinary failure text", remote.ToDiagnosticString() + " " + Lobby.LevelSyncFailed());
        }
        ReplayJoin(replay, seq, "Throne", why, playing);
        if (!alone) ReplayJoin(replay, seq, "SewerShort", why, playing);
    }

    // ---- the late join ----
    static readonly CoopSyncFixes sync = Blank<CoopSyncFixes>();
    static void InstallJoin()
    {
        var transition = Blank<dc.cine._LevelTransition>();
        transitionClass = transition;
        Patch(typeof(dc.cine.LevelTransition), "get_Class", nameof(TransitionClass));
        Fields(typeof(dc.cine._LevelTransition), "goto");
        var route = typeof(dc.cine._LevelTransition).GetProperty("goto", Any);
        var signature = route.PropertyType.GetMethod("Invoke");
        var target = new DynamicMethod("RouteJoin", signature.ReturnType, signature.GetParameters().Select(p => p.ParameterType).ToArray(), typeof(BossRushDoorRows), true);
        var il = target.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, Method(typeof(BossRushDoorRows), nameof(Routing)));
        if (signature.ReturnType != typeof(void)) il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
        route.SetValue(transition, target.CreateDelegate(route.PropertyType));

        var hub = typeof(NetNode).Assembly.GetType("TwinCells.Platform.HookHub", true);
        var module = Enum.Parse(typeof(NetNode).Assembly.GetType("TwinCells.Platform.ModuleId", true), "SyncFixes");
        using (var reader = new System.IO.StreamReader(typeof(NetNode).Assembly.GetManifestResourceStream("TwinCells.PatchMethods.tsv")))
        {
            var layout = Call(typeof(NetNode).Assembly.GetType("TwinCells.Platform.PatchCounterLayout", true), "Parse", null, (object)reader.ReadToEnd().Split('\n'));
            Call(typeof(NetNode).Assembly.GetType("TwinCells.Platform.PatchCounters", true), "Configure", null, layout, false);
        }
        Call(hub, "Begin", null, module);
        Csf.GetMethods(Any).Single(m => m.Name == "Patch" && m.GetParameters().Length == 5)
            .Invoke(null, new object[] { new Harmony("local.deadcells.syncfixes.1"), typeof(Lobby), "TryClaimClientAutoStartLocked", "WaitForWorldSnapshot", null });
        Call(hub, "Commit", null, module);
        foreach (var name in new[] { "RefreshPlayerColors", "ObserveCommittedSecretRoot", "TickNativeRoutes", "TickWireNotices", "EnsureClientActivation", "TickRooms",
                     "TickHostJoinLeases", "TickWorldRetry", "PinWorldCaches", "TickClientRoute", "HostInOtherRoom", "AtWorldTarget" })
            Patch(Csf, name);
        Patch(MobSync, "QuiesceForLevelTransition");
    }
    static readonly Type MobSync = typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization);
    static dc.cine._LevelTransition transitionClass;
    static bool TransitionClass(ref dc.cine._LevelTransition __result) { __result = transitionClass; return false; }
    static void Routing(dc.String level) => Routed.Add(level.ToString());

    static void SetIn(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);
    // The host's world has arrived in full, as #CSFJLEVEL, graph and enemies.
    static void LateJoin(int seq, string level, long? runId = null)
    {
        var context = Activator.CreateInstance(Csf.GetNestedType("JoinContext", Any), true);
        SetIn(context, "Nonce", "n"); SetIn(context, "LateJoin", true); SetIn(context, "SessionId", session);
        SetIn(context, "RunId", runId ?? seq); SetIn(context, "Sequence", seq);
        var connections = Field(Csf, "ClientConnections").GetValue(null);
        connections.GetType().GetMethod("Remove", new[] { typeof(NetNode) }).Invoke(connections, new object[] { net });
        connections.GetType().GetMethod("Add").Invoke(connections, new[] { net, context });
        var args = new object[] { net, null };
        if (!(bool)Method(Csf, "PendingWorld").Invoke(null, args)) throw new Exception("no pending join");
        if (level == null) return;
        var graph = Newtonsoft.Json.JsonConvert.SerializeObject(new { LevelId = level, Seq = 7 });
        var mobs = Newtonsoft.Json.JsonConvert.SerializeObject(new { Level = level, Epoch = 1, Generation = 1, Revision = 1, Seed = 301004d });
        var header = Activator.CreateInstance(Csf.GetNestedType("WorldHeader", Any), true);
        SetIn(header, "Nonce", "n"); SetIn(header, "Level", level); SetIn(header, "Seed", 301004d);
        SetIn(header, "SessionId", session); SetIn(header, "Sequence", seq); SetIn(header, "RunId", runId ?? seq);
        SetIn(header, "Epoch", 1L); SetIn(header, "Generation", 1); SetIn(header, "TransferId", 1L);
        SetIn(header, "GraphSequence", 7L); SetIn(header, "MobRevision", 1L);
        SetIn(header, "HostRunNonce", Guid.NewGuid().ToString("N")); SetIn(header, "Floor", 1);
        SetIn(header, "GraphHash", Call(Csf, "HashText", null, graph)); SetIn(header, "MobHash", Call(Csf, "HashText", null, mobs));
        foreach (var line in (string[])Call(Csf, "BuildWorldTransfer", null, context, header, graph, mobs))
            Call(Csf, "ReadWorldLine", null, net, line, 1, false, null);
        foreach (var name in new[] { "Header", "Graph", "Manifest" })
            if (Field(args[1].GetType(), name).GetValue(args[1]) == null) throw new Exception("world transfer missing " + name);
    }
    static void JoinFrames(int count) { while (count-- > 0) { Frame(); if (Lobby.NetRef == net) sync.OnFrameUpdate(1d / 60); } }
    static void Lobbied(int seq, string type)
    {
        Begin(false);
        Lobby.StoreTitleScreen(titleScreen);
        Send(Commit(seq, type), Execute(seq));
        Send(Seed("PrisonStart", 5, .5), Graph("PrisonStart", 6, 5, .5), "BOSSRUNE|0");
        Frames(1);
        Lobby.ReceiveGeneratePayload("{\"launchAction\":\"NewGame\",\"levelDesc\":{\"LevelId\":\"PrisonStart\"}}");
    }
    static readonly TitleScreen titleScreen = Blank<TitleScreen>();

    static readonly Dictionary<string, (string Title, string Detail)> Texts = new()
    {
        ["BossRush en"] = ("Your partner is in Boss Rush.", "Join again when they are back."),
        ["BossRush ru"] = ("Напарник сейчас в Boss Rush.", "Присоединитесь снова, когда он вернётся."),
        ["BossRush es"] = ("Tu compañero está en Boss Rush.", "Únete de nuevo cuando vuelva."),
        ["Training en"] = ("Your partner is in training.", "Join again when they are back."),
        ["Training ru"] = ("Напарник сейчас на тренировке.", "Присоединитесь снова, когда он вернётся."),
        ["Training es"] = ("Tu compañero está entrenando.", "Únete de nuevo cuando vuelva."),
        ["Daily en"] = ("Your partner is playing the Daily Challenge.", "Join again when they are back."),
        ["Daily ru"] = ("Напарник сейчас проходит ежедневное испытание.", "Присоединитесь снова, когда он вернётся."),
        ["Daily es"] = ("Tu compañero está jugando el desafío diario.", "Únete de nuevo cuando vuelva."),
        ["Other en"] = ("Your partner is in another mode.", "Join again from the menu."),
        ["Other ru"] = ("Напарник сейчас в другом режиме.", "Присоединитесь снова из меню."),
        ["Other es"] = ("Tu compañero está en otro modo.", "Únete de nuevo desde el menú.")
    };
    static bool Reads(string mode) => (Notice(), Notice("Detail")) == Texts[mode + " " + language];

    static void Refused(string mode, string level, string type, string lang)
    {
        Lobbied(2, type);
        language = lang;
        LateJoin(2, level);
        JoinFrames(4);
        Check(starts == 0 && Routed.Count == 0 && !Alive && Reads(mode), $"join from the lobby, host in {level}, {lang}",
            $"runs started={starts} routed={string.Join(",", Routed)} session={(Alive ? "alive" : "ended")} '{Notice()}' '{Notice("Detail")}'");
    }
    static void RefusedInWorld(string mode, string level, string type)
    {
        Begin();
        Send(Commit(2, type), Execute(2));
        Frames(1);
        LateJoin(2, level);
        JoinFrames(4);
        Check(Routed.Count == 0 && !Alive && Reads(mode), $"join out of an ordinary run, host in {level}",
            $"routed={string.Join(",", Routed)} session={(Alive ? "alive" : "ended")} '{Notice()}'");
    }
    static void Admitted(string level, string why)
    {
        Begin();
        LateJoin(1, level);
        JoinFrames(4);
        Check(Alive && Routed.SequenceEqual(new[] { level }), $"join, host in {level} {why}", $"routed={string.Join(",", Routed)} session={(Alive ? "alive" : "ended")}");
    }
    static void OwnMode(string mine)
    {
        Begin();
        if (mine == "Boss Rush") bossRush = true; else if (mine == "Training") training = true; else scoring = true;
        LateJoin(1, "SewerShort");
        JoinFrames(4);
        Check(Routed.Count == 0 && !Alive && Reads("Other"), $"guest still in {mine}, host in SewerShort", $"routed={string.Join(",", Routed)} '{Notice()}' '{Notice("Detail")}'");
    }
    static void LobbyDuringEntrance(bool late)
    {
        Lobbied(2, "shortSimple");
        if (late) LateJoin(2, null); // the host plays, and his world is still on its way
        JoinFrames(4);
        Check(starts == 0 && (late ? Alive : !Alive && Reads("BossRush")), late ? "guest in the lobby waits for the world of a host in Boss Rush" : "guest in the lobby, the host walks into Boss Rush",
            $"ordinary runs started={starts} session={(Alive ? "alive" : "ended")} '{Notice()}'");
    }
    static void OrdinaryLobby()
    {
        Lobbied(2, null);
        JoinFrames(4);
        Check(starts == 1 && Alive, "guest in the lobby, ordinary run", $"runs started={starts}");
        Lobbied(2, null);
        LateJoin(2, "SewerShort");
        JoinFrames(4);
        Check(starts == 1 && Alive, "guest in the lobby, late join of an ordinary run", $"runs started={starts}");
    }
    static void AbortTexts()
    {
        foreach (var (lang, text) in new[]
                 {
                     ("en", "Boss Rush did not synchronize. Join again when your partner is back from it."),
                     ("ru", "Boss Rush не синхронизировался. Присоединитесь снова, когда напарник вернётся из него."),
                     ("es", "Boss Rush no se sincronizó. Únete de nuevo cuando tu compañero vuelva.")
                 })
        {
            Begin();
            Send(Commit(2, "shortSimple"), Execute(2));
            Frames(1);
            language = lang;
            Lobby.AbortClientWorldSync("level seed timeout: BossRushHUB", net);
            Frames(2);
            Check(!Alive && Notice() == text, "text of a failed entrance, " + lang, $"'{Notice()}'");
        }
        Begin();
        Lobby.AbortClientWorldSync("level seed timeout: SewerShort", net);
        Frames(2);
        Check(!Alive && Notice() == "Level failed to synchronize with the host. Return to the menu and rejoin.", "text of a failed ordinary floor", $"'{Notice()}'");
    }

    public static int Run()
    {
        Install();
        var all = new List<Action>();
        foreach (var late in new[] { 0, 40, 250, 1500 }) all.Add(() => Late("shortSimple", late));
        foreach (var type in new[] { "shortHard", "longSimple", "longHard", "custom" }) all.Add(() => Late(type, 250));
        all.Add(() => Late("shortSimple", 40, 900));
        foreach (var type in new[] { "shortSimple", "custom" }) all.Add(() => HostFirst(type));
        all.Add(() => Stale(false)); all.Add(() => Stale(true));
        foreach (var how in new[] { "partner gone", "session left" }) all.Add(() => Leaves(how));
        all.Add(() => HostCancels(false)); all.Add(() => HostCancels(true));
        all.Add(Twice);
        all.Add(() => CustomGuestCloses(false, false)); all.Add(CustomRenewed);
        all.Add(() => CustomGuestCloses(true, false)); all.Add(() => CustomGuestCloses(false, true));
        foreach (var type in new[] { "shortSimple", "custom" })
        {
            all.Add(() => SplitRenewal(type, false, false));
            all.Add(() => SplitRenewal(type, true, false));
            all.Add(() => SplitRenewal(type, false, true));
        }
        foreach (var lang in new[] { "en", "ru", "es" })
        {
            all.Add(() => SelectorNotice(lang, false));
            all.Add(() => SelectorNotice(lang, true));
        }
        all.Add(DuringScene); all.Add(CancelAndReserve); all.Add(PlainWrongRoute);
        all.Add(NextLevels);
        all.Add(HostSeat);
        all.Add(InstallJoin);
        all.Add(RestartSelector);
        all.Add(SameSeed);
        all.Add(() => RestartInFade(false)); all.Add(() => RestartInFade(true));
        foreach (bool tcp in new[] { true, false })
        {
            all.Add(() => Crossing("first load", "give up", tcp, 86));
            all.Add(() => Crossing("receipt", "walk after 10s", tcp, 86));
            all.Add(() => Crossing("return from list", "walk", tcp, 86));
            foreach (int rtt in new[] { 30, 86, 250 })
                foreach (var cause in new[] { "return", "death", "pause" })
                    foreach (var outcome in new[] { "enter", "walk", "expiry" })
                        all.Add(() => Crossing(cause, outcome, tcp, rtt));
        }
        foreach (int ready in new[] { 0, 1, 2, 77 }) all.Add(() => TcpBoundary(ready));
        all.Add(OtherCircle);
        foreach (var rtt in new[] { 30, 86, 250 })
        {
            all.Add(() => Leaves("restart", rtt));
            foreach (var where in new[] { "prison", "list", "renewed list", "guest pause", "late hero" }) all.Add(() => Boundary(where, rtt));
            foreach (var next in new[] { "shortSimple", "custom" })
                foreach (var confirm in new[] { true, false }) all.Add(() => ReserveWhileChoosing(next, confirm, rtt));
            all.Add(() => ResetSelector(rtt));
            foreach (var reason in new[] { "downed_follow_abandoned", "bossrush_precommit_expired", "boss rush launch sync timed out" })
                all.Add(() => CancelText(reason, rtt));
            all.Add(() => ContinueAlone(rtt)); all.Add(() => LongReservation(rtt));
        }
        all.Add(() => SwitchDoors("shortSimple", "custom")); all.Add(() => SwitchDoors("custom", "longSimple"));
        foreach (var how in new[] { "circle", "floor", "partner" }) all.Add(() => Unused(how));
        all.Add(Committed); all.Add(() => HostReturn(false)); all.Add(() => HostReturn(true));
        foreach (var lang in new[] { "en", "ru", "es" })
        {
            all.Add(() => Refused("BossRush", Hub, "shortSimple", lang));
            all.Add(() => Refused("Training", "TrainingDojo", null, lang));
            all.Add(() => Refused("Daily", "S_PrisonStart", null, lang));
        }
        all.Add(() => Refused("BossRush", "BeholderPit", "longHard", "en"));
        all.Add(() => RefusedInWorld("BossRush", Hub, "shortSimple"));
        all.Add(() => RefusedInWorld("BossRush", "DookuArena", "custom"));
        all.Add(() => RefusedInWorld("Training", "TrainingDojo", null));
        all.Add(() => RefusedInWorld("Daily", "S_Castle", null));
        foreach (var mine in new[] { "Boss Rush", "Training", "the Daily Challenge" }) all.Add(() => OwnMode(mine));
        all.Add(() => LobbyDuringEntrance(false)); all.Add(() => LobbyDuringEntrance(true));
        all.Add(OrdinaryLobby);
        all.Add(() => Admitted("SewerShort", "(ordinary floor)")); all.Add(() => Admitted("Throne", "(boss floor of an ordinary run)"));
        all.Add(AbortTexts);
        all.Add(() => CustomSlowHost()); all.Add(() => CustomSlowHost("shortSimple")); all.Add(Never);
        foreach (var row in all)
            try { row(); }
            catch (Exception e) { rows++; failures++; Console.WriteLine("ERROR " + e.GetBaseException()); }
        if (Lobby.NetRef != null) Lobby.StopNetworkFromMenu();
        Console.WriteLine($"Boss Rush door: {rows} rows, {failures} failed");
        return failures;
    }
}
