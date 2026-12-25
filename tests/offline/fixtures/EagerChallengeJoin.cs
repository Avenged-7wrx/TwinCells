using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using HaxeProxy.Runtime;
using Newtonsoft.Json;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using dc.level;
using dc.pr;
using String = dc.String;

// Q1 (crash-risk engineering review): during a mid-run join into a Challenge rift the client loads the route root, and
// the native root load generates the Challenge child eagerly through Game.genSecretLevel. The managed adapter of that
// native hook (CoopSyncFixes.InitializeGeneratedRouteGraphs) checks the child afterwards; a failed check must abort the
// join through the ordinary queued world exit and must never leave the hook, because the caller is HashLink code and an
// exception there ends the game with a Fatal Error.
//
// Everything checked runs in the built TwinCells.dll: the real loadMainLevel adapter (WorldLoadHook, with its forced-seed
// pin), the real genSecretLevel adapter (GeneratedRouteGraphHook: BeginGeneratedRouteGraph, ValidateGeneratedRouteGraph,
// EndGeneratedRouteGraph), the client's LevelGen.generateGraph hook (ModEntry.Hook_LevelGen_generateGraph) with the
// installed PinRouteImport/ObserveJoinGraph patches on GameDataSync.TryApplyRemoteLevelGraph, the route bundle validator,
// the route pins, LobbySession.AbortClientWorldSync and its queued exit. The fixture supplies only what needs the HashLink
// VM: proxy fields and pointers as managed tables, the native bodies of loadMainLevel / genSecretLevel / generateGraph,
// the native event subscription, the outcome of the native graph import (GraphImport.TryApply), the localisation table,
// the HUD message queue and the final native world exit. No game, no socket, no Steam.
public static class EagerChallengeJoin
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    static readonly Harmony Hooks = new("TwinCells.Offline.EagerChallengeJoin");
    static readonly Assembly Mod = typeof(NetNode).Assembly;
    static readonly Type Csf = Mod.GetType("CoopSyncFixes", true)!;
    static readonly Type Sync = Mod.GetType("DeadCellsMultiplayerMod.GameDataSync", true)!;
    static readonly Type Lobby = Mod.GetType("DeadCellsMultiplayerMod.LobbySession", true)!;
    static readonly Type Entry = Mod.GetType("DeadCellsMultiplayerMod.ModEntry", true)!;
    static readonly Type Pump = Mod.GetType("DeadCellsMultiplayerMod.MainThreadPump", true)!;
    static readonly Type Coordinator = Mod.GetType("DeadCellsMultiplayerMod.RunLaunchCoordinator", true)!;
    static readonly Type Role = Mod.GetType("NetRole", true)!;
    const string AbortKey = "game:abort-world-desync";
    const string Unverified = "Committed eager Challenge graph identity/application was not verified";
    const string RootLevel = "SewerShort", ChildLevel = "Challenge";
    const int RootSeed = 101, ChildSeed = 202, RootSequence = 7, ChildSequence = 9;

    enum Scenario { Applied, Rejected, SeedMismatch, RestartRace }

    static int passed, failed;
    static readonly Sink Lines = new();
    static readonly List<string> Imports = new(), HudMessages = new();
    static int worldExits;
    static Scenario scenario;
    static NetNode net = null!;
    static object entry = null!;
    static MethodInfo generateGraph = null!;
    static Delegate nativeGraph = null!;
    static Hook_Game.hook_genSecretLevel secretHook = null!;
    static Game game = null!;
    static Level rootLevel = null!;
    static LevelMap challengeMap = null!;
    static Exception? escaped;
    static LevelMap? secretResult;
    static int? forcedSeedSeen;

    sealed class Sink : ILogEventSink
    {
        public readonly List<string> Lines = new();
        public void Emit(LogEvent e) => Lines.Add(e.Level + " " + Render(e) + (e.Exception == null ? "" : " | " + e.Exception.GetType().Name + ": " + e.Exception.Message));
        // Property values as the plain text the game log shows them, without Serilog's quotes around strings.
        static string Render(LogEvent e)
        {
            var text = new StringBuilder();
            foreach (var token in e.MessageTemplate.Tokens)
                if (token is PropertyToken p && e.Properties.TryGetValue(p.PropertyName, out var value))
                    text.Append(value is ScalarValue s ? Convert.ToString(s.Value, CultureInfo.InvariantCulture) : value.ToString());
                else text.Append(token.ToString());
            return text.ToString();
        }
        public bool Has(string text) => Lines.Any(l => l.Contains(text, StringComparison.Ordinal));
    }

    // ---- proxy fields, pointers and strings as managed tables (the PairNativeFixture technique) ----
    static readonly ConditionalWeakTable<object, Dictionary<string, object?>> Memory = new();
    public static T Get<T>(object target, string key) => Memory.GetOrCreateValue(target).TryGetValue(key, out var v) && v != null ? (T)v : default!;
    public static void Set<T>(object target, T value, string key) => Memory.GetOrCreateValue(target)[key] = value;
    public static IEnumerable<CodeInstruction> PropertyBody(MethodBase __originalMethod)
    {
        var m = (MethodInfo)__originalMethod; bool get = m.Name.StartsWith("get_", StringComparison.Ordinal);
        var type = get ? m.ReturnType : m.GetParameters()[0].ParameterType;
        yield return new(OpCodes.Ldarg_0);
        if (!get) yield return new(OpCodes.Ldarg_1);
        yield return new(OpCodes.Ldstr, m.Name.Substring(4));
        yield return new(OpCodes.Call, typeof(EagerChallengeJoin).GetMethod(get ? nameof(Get) : nameof(Set))!.MakeGenericMethod(type));
        yield return new(OpCodes.Ret);
    }
    static void Properties(Type type, string names)
    {
        foreach (var name in names.Split(' '))
        {
            var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                ?? throw new MissingMemberException(type.FullName, name);
            foreach (var accessor in property.GetAccessors(true))
                Hooks.Patch(accessor, transpiler: new HarmonyMethod(typeof(EagerChallengeJoin), nameof(PropertyBody)));
        }
    }
    static void Stub(MethodBase? target, string handler)
    {
        if (target == null) throw new MissingMethodException(handler);
        Hooks.Patch(target, new HarmonyMethod(typeof(EagerChallengeJoin), handler));
    }
    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static int nextPointer;
    public static bool Pointer(object __instance, ref IntPtr __result)
    {
        int value = Get<int>(__instance, "pointer");
        if (value == 0) Set(__instance, value = ++nextPointer, "pointer");
        __result = new IntPtr(value); return false;
    }
    static String Text(string value) { var s = Blank<String>(); Set(s, value, "text"); return s; }
    public static bool MakeText(string __0, ref String __result) { __result = Text(__0); return false; }
    public static bool ShowText(object __instance, ref string __result) { __result = Get<string>(__instance, "text"); return false; }
    public static bool GameClass(ref _Game __result) { __result = Blank<_Game>(); return false; }
    public static bool CurrentGame(ref Game __result) { __result = game; return false; }
    public static bool Skip() => false;
    public static bool Localize(string message, ref string __result) { __result = message; return false; }
    public static bool Hud(string message) { HudMessages.Add(message); return false; }
    public static bool WorldExit() { worldExits++; return false; }
    // GraphImport.TryApply binds the host graph to the native LevelStruct. Its outcome is the scenario's.
    public static bool Import(object sync, ref RoomNode root, ref string reason, ref bool __result)
    {
        var level = (string)sync.GetType().GetProperty("LevelId")!.GetValue(sync)!;
        Imports.Add(level);
        root = null!;
        if (scenario == Scenario.Rejected && level == ChildLevel) { reason = "host graph rejected: fixture rejected the Challenge graph"; __result = false; }
        else { reason = string.Empty; __result = true; }
        return false;
    }

    // ---- the native bodies ----
    // Game.loadMainLevel: generates the root's graph, then Level.generateSecretExit calls the hooked Game.genSecretLevel.
    static void NativeLoadMainLevel(Game self, dc.cine.LevelTransition cine, String id, Ref<bool> activate, int? forcedSeed)
    {
        forcedSeedSeen = forcedSeed;
        GenerateGraph(id.ToString());
        try { secretResult = secretHook(NativeGenSecretLevel, self, rootLevel, null!); }
        catch (Exception error) { escaped = error; } // in the game this exception unwinds into HashLink: Fatal Error
    }
    // Game.genSecretLevel: the host may start a restart while the child generates; the child's graph goes through LevelGen.
    static LevelMap NativeGenSecretLevel(Game self, Level refLevel, dc.tool.InventItem item)
    {
        if (scenario == Scenario.RestartRace) SetField(net, "_restartPending", 1);
        if (scenario == Scenario.Applied)
        {
            // A cached pair from another visit must lose to the scoped child BEFORE graph import.
            var stale = GraphJson(ChildLevel, ChildSequence - 1).Replace("0.25", "0.75");
            Call(Csf, "PinOneWorldGraph", ChildLevel, ChildLevel + "|" + (ChildSequence - 1) + "|0.75", stale);
            var rng = Blank<dc.libs.Rand>();
            bool claimed = Call(Sync, "TryWaitApplyRemoteLevelPair", ChildLevel, rng, 0, 0) is true;
            Check(claimed && rng.seed == 0.25, $"W07 eager child overrides stale pair, seed={rng.seed}");
        }
        GenerateGraph(ChildLevel);
        return challengeMap;
    }
    public static RoomNode NativeGenerateGraph(object self, object user, object l, object rng)
    {
        var root = Blank<RoomNode>(); root.@struct = Blank<LevelStruct>(); return root;
    }
    static void GenerateGraph(string levelId)
    {
        SetField(entry, "levelId", levelId);
        try { generateGraph.Invoke(entry, new object?[] { nativeGraph, null, null, null, null }); }
        catch (TargetInvocationException error) { throw error.InnerException!; }
    }

    // ---- reflection helpers ----
    static FieldInfo FieldOf(Type type, string name)
    {
        for (var t = type; t != null; t = t.BaseType)
            if (t.GetField(name, Any | BindingFlags.DeclaredOnly) is { } f) return f;
        throw new MissingFieldException(type.FullName, name);
    }
    static void SetField(object target, string name, object? value) => FieldOf(target.GetType(), name).SetValue(target, value);
    static object? GetField(object target, string name) => FieldOf(target.GetType(), name).GetValue(target);
    static object? StaticField(Type type, string name) => FieldOf(type, name).GetValue(null);
    static object? Call(Type type, string name, params object?[] args)
    {
        var method = type.GetMethods(Static).Single(m => m.Name == name && m.GetParameters().Length == args.Length);
        try { return method.Invoke(null, args); }
        catch (TargetInvocationException error) { throw error.InnerException!; }
    }
    static bool RestartPending() => (bool)typeof(NetNode).GetProperty("RestartPending", Any)!.GetValue(net)!;
    static string Hash(string text) => (string)Call(Csf, "HashText", text)!;
    static void Check(bool ok, string what)
    {
        if (ok) passed++; else failed++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    }

    static void Install(ILogger logger)
    {
        Stub(typeof(HaxeProxyBase).GetProperty("HashlinkPointer")!.GetMethod, nameof(Pointer));
        var proxyText = typeof(HaxeProxyBase).GetMethod("ToString", Type.EmptyTypes)!;
        if (proxyText.DeclaringType == typeof(object)) throw new InvalidOperationException("HaxeProxyBase does not declare ToString");
        Stub(proxyText, nameof(ShowText));
        var stringText = typeof(String).GetMethod("ToString", Type.EmptyTypes)!;
        if (stringText.DeclaringType != typeof(HaxeProxyBase) && stringText.DeclaringType != typeof(object)) Stub(stringText, nameof(ShowText));
        Stub(typeof(ModCore.Utilities.StringUtils).GetMethod("AsHaxeString", new[] { typeof(string) }), nameof(MakeText));
        Stub(typeof(Game).GetProperty("Class")!.GetMethod, nameof(GameClass));
        Stub(typeof(_Game).GetProperty("ME")!.GetMethod, nameof(CurrentGame));
        Properties(typeof(dc.libs.Process), "destroyed");
        Properties(typeof(Level), "game map");
        Properties(typeof(LevelMap), "id seed rooms");
        Properties(typeof(dc.libs.Rand), "seed");
        Properties(typeof(RoomNode), "struct");
        foreach (var name in new[] { nameof(Hook_Game.genSecretLevel), nameof(Hook_Game.loadMainLevel) })
            Stub(typeof(Hook_Game).GetEvent(name)!.GetAddMethod(true), nameof(Skip)); // no HashLink VM to subscribe to
        var import = Sync.GetNestedType("GraphImport", Any)!.GetMethod("TryApply", Any);
        Stub(import, nameof(Import));
        Stub(Lobby.GetMethod("Localize", Static), nameof(Localize));
        Stub(Lobby.GetMethod("HandleWorldExit", Static), nameof(WorldExit));
        Stub(Mod.GetType("DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI", true)!.GetMethod("PushSystemMessage", Static), nameof(Hud));

        Log.Logger = logger;
        Call(Sync, "ConfigureLogger", logger);
        FieldOf(Lobby, "_log").SetValue(null, logger);
        entry = RuntimeHelpers.GetUninitializedObject(Entry);
        SetField(entry, "<Logger>k__BackingField", logger);
        SetField(entry, "_netRole", Enum.Parse(Role, "Client"));
        generateGraph = Entry.GetMethod("Hook_LevelGen_generateGraph", Any)!;
        nativeGraph = Delegate.CreateDelegate(generateGraph.GetParameters()[0].ParameterType, typeof(EagerChallengeJoin).GetMethod(nameof(NativeGenerateGraph))!);

        // The production install, in its module transaction: the generated-graph adapter (and its seed prefix), the
        // loadMainLevel adapter, and InitializeWorldJoin's PinRouteImport/ObserveJoinGraph patch of TryApplyRemoteLevelGraph.
        var hub = Mod.GetType("TwinCells.Platform.HookHub", true)!;
        var module = Enum.Parse(Mod.GetType("TwinCells.Platform.ModuleId", true)!, "SyncFixes");
        using (var reader = new StreamReader(Mod.GetManifestResourceStream("TwinCells.PatchMethods.tsv")!))
        {
            var layout = Call(Mod.GetType("TwinCells.Platform.PatchCounterLayout", true)!, "Parse", (object)reader.ReadToEnd().Split('\n'));
            Call(Mod.GetType("TwinCells.Platform.PatchCounters", true)!, "Configure", layout, false);
        }
        Call(hub, "Begin", module);
        Call(Csf, "InitializeGeneratedRouteGraphs");
        Call(Csf, "RegisterJoinLevelSeedHook");
        Call(Csf, "Patch", new Harmony("local.deadcells.syncfixes.1"), Sync, "TryApplyRemoteLevelGraph", "PinRouteImport", "ObserveJoinGraph");
        Call(hub, "Commit", module);
        secretHook = (Hook_Game.hook_genSecretLevel)StaticField(Csf, "GeneratedRouteGraphHook")!;
        Check(Text("x").ToString() == "x" && StaticField(Csf, "WorldLoadHook") is Hook_Game.hook_loadMainLevel,
            "fixture: managed proxy strings and both production native-hook adapters are in place");
    }

    static void Reset()
    {
        foreach (var name in new[] { "_remoteLevelGraphs", "_claimedLevelGraphs", "_lastAppliedLevelGraphSequenceByLevelId",
                     "_lastReceivedLevelGraphSequenceByLevelId", "_remoteLevelSeedsByLevelId", "_stagedLevelSeeds" })
            ((IDictionary)StaticField(Sync, name)!).Clear();
        Call(Pump, "ResetMainThreadQueuesLocked");
        Lines.Lines.Clear(); Imports.Clear(); HudMessages.Clear(); worldExits = 0;
        escaped = null; secretResult = null; forcedSeedSeen = null;
    }

    static NetNode NewClient()
    {
        var node = (NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
        SetField(node, "_log", Log.Logger);
        SetField(node, "_role", Enum.Parse(Role, "Client"));
        SetField(node, "_sync", new object());
        SetField(node, "RestartSync", new object());
        var restart = FieldOf(typeof(NetNode), "Restart");
        restart.SetValue(node, Activator.CreateInstance(restart.FieldType, true));
        return node;
    }

    static string GraphJson(string level, int sequence) =>
        "{\"LevelId\":\"" + level + "\",\"Seq\":" + sequence + ",\"GenerationSeed\":{\"Seq\":" + sequence + ",\"Seed\":0.25},\"Nodes\":[{\"Uid\":\"" + level + "-root\"}]}";

    // A client joining while the host stands in the Challenge rift entered from SewerShort: the host's route bundle is
    // root SewerShort (slot 0) -> Portal -> Challenge (slot 1), exactly as CaptureRouteBundle sends it.
    static object Join(object context)
    {
        var rootMap = new { Level = RootLevel, Branch = "MAIN", Seed = (double)RootSeed };
        var childMap = new { Level = ChildLevel, Branch = "MAIN", Seed = (double)ChildSeed };
        string rootJson = GraphJson(RootLevel, RootSequence), childJson = GraphJson(ChildLevel, ChildSequence);
        var text = JsonConvert.SerializeObject(new
        {
            V = 1, Root = rootMap, Target = childMap,
            Steps = new[] { new { Kind = "Portal", PortalType = typeof(dc.en.inter.Portal).FullName, Link = 0, Room = 3, X = 10, Y = 20, IsExit = false, Source = rootMap, Destination = childMap } },
            Graphs = new[]
            {
                new { Slot = 0, Map = rootMap, Sequence = (long)RootSequence, SeedPayload = RootLevel + "|" + RootSequence + "|0.25", Json = rootJson, Hash = Hash(rootJson) },
                new { Slot = 1, Map = childMap, Sequence = (long)ChildSequence, SeedPayload = ChildLevel + "|" + ChildSequence + "|0.25", Json = childJson, Hash = Hash(childJson) },
            },
        });
        var bundleType = Csf.GetNestedType("RouteBundle", Any)!;
        // The host hashes the steps after its own JSON round trip (CaptureWorld); do the same.
        var steps = bundleType.GetField("Steps")!.GetValue(JsonConvert.DeserializeObject(text, bundleType));
        var header = Activator.CreateInstance(Csf.GetNestedType("WorldHeader", Any)!, true)!;
        foreach (var (name, value) in new (string, object)[]
                 {
                     ("Nonce", GetField(context, "Nonce")!), ("SessionId", GetField(context, "SessionId")!), ("RunId", 1L), ("Sequence", 1),
                     ("Level", ChildLevel), ("Seed", (double)ChildSeed), ("Generation", 1), ("Epoch", 1L), ("TransferId", 1L),
                     ("GraphSequence", (long)ChildSequence), ("RouteVersion", 1), ("RouteHash", Hash(JsonConvert.SerializeObject(steps))),
                 })
            SetField(header, name, value);
        var args = new object?[] { net, null };
        Check(Call(Csf, "PendingWorld", args) is true && args[1] != null, scenario + ": the client has a pending late world join");
        var state = args[1]!;
        SetField(state, "Header", header);
        SetField(state, "Route", Call(Csf, "ValidateRouteBundle", text, header));
        SetField(state, "Graph", text);
        Call(Csf, "PinRouteSlot", state, 0);
        SetField(state, "Routed", true); // OnFrameUpdate: "Routing late join to SewerShort"
        return state;
    }

    static void RunScenario(Scenario which)
    {
        scenario = which;
        Reset();
        net = NewClient();
        FieldOf(Lobby, "<NetRef>k__BackingField").SetValue(null, net);
        FieldOf(Entry, "_net").SetValue(null, net);
        FieldOf(Coordinator, "_role").SetValue(null, Enum.Parse(Role, "Client"));
        // The route loads from a live hero.
        FieldOf(Lobby, "_inActualRun").SetValue(null, true);
        FieldOf(Lobby, "_pendingRefusal").SetValue(null, null);
        var context = Activator.CreateInstance(Csf.GetNestedType("JoinContext", Any)!, true)!;
        SetField(context, "Nonce", "q1-" + which); SetField(context, "LateJoin", true);
        SetField(context, "SessionId", Guid.NewGuid()); SetField(context, "RunId", 1L); SetField(context, "Sequence", 1);
        var connections = StaticField(Csf, "ClientConnections")!;
        connections.GetType().GetMethod("Add")!.Invoke(connections, new[] { net, context });
        var state = Join(context);

        game = Blank<Game>();
        var rootMap = Blank<LevelMap>(); rootMap.id = Text(RootLevel); rootMap.seed = RootSeed;
        rootLevel = Blank<Level>(); rootLevel.game = game; rootLevel.map = rootMap;
        challengeMap = Blank<LevelMap>(); challengeMap.id = Text(ChildLevel);
        challengeMap.seed = which == Scenario.SeedMismatch ? ChildSeed + 1 : ChildSeed; // a different per-process getUniqId

        var load = (Hook_Game.hook_loadMainLevel)StaticField(Csf, "WorldLoadHook")!;
        bool activate = true;
        Exception? outer = null;
        try { load(NativeLoadMainLevel, game, null!, Text(RootLevel), Ref<bool>.From(ref activate), null); }
        catch (Exception error) { outer = error; }

        var applied = (IEnumerable)GetField(state, "RouteAppliedSlots")!;
        var slots = string.Join(",", applied.Cast<int>().OrderBy(i => i));
        var queue = (IDictionary)StaticField(Pump, "_criticalCoalescedActions")!;
        bool queued = queue.Contains(AbortKey);
        var tag = which + ": ";
        Console.WriteLine("  " + tag + "imports=[" + string.Join(",", Imports) + "] appliedSlots=[" + slots + "] restartPending=" + RestartPending() +
            " queued=[" + string.Join(",", queue.Keys.Cast<string>()) + "] escaped=" + (escaped == null ? "none" : escaped.GetType().Name + ": " + escaped.Message));
        foreach (var line in Lines.Lines.Where(l => l.Contains("CoopSyncFixes", StringComparison.Ordinal) || l.Contains("LevelSync", StringComparison.Ordinal)))
            Console.WriteLine("    log " + line);

        Check(outer == null && forcedSeedSeen == RootSeed && Imports.FirstOrDefault() == RootLevel && slots.StartsWith("0", StringComparison.Ordinal),
            tag + "the loadMainLevel adapter pinned the root seed " + RootSeed + " and the root graph was imported (forcedSeed=" + forcedSeedSeen + ")");
        Check(Lines.Has("Scoped eager route graph source=" + RootLevel + " slot=1 level=" + ChildLevel),
            tag + "BeginGeneratedRouteGraph scoped the committed Challenge child inside the root load");
        Check(escaped == null, tag + "no exception left the native genSecretLevel hook" +
            (escaped == null ? "" : " (escaped " + escaped.GetType().Name + ": " + escaped.Message + ")"));
        Check(ReferenceEquals(secretResult, challengeMap), tag + "the native Challenge map is returned to the native caller unchanged");
        Check(StaticField(Csf, "GeneratedRouteGraph") == null && StaticField(Csf, "GeneratedRouteLoad") == null,
            tag + "both thread-static generation scopes are restored");

        switch (which)
        {
            case Scenario.Applied:
                Check(slots == "0,1" && Lines.Has("Eager route graph applied slot=1 level=" + ChildLevel + " sequence=" + ChildSequence),
                    tag + "the eager Challenge graph is verified and applied (slots 0,1)");
                Check(!queued && worldExits == 0 && !Lines.Has("Aborting incomplete world join"), tag + "the join continues: no abort, no world exit");
                break;
            case Scenario.Rejected:
                Check(slots == "0" && Lines.Has("WORLD DESYNC: host level graph for " + ChildLevel), tag + "the host Challenge graph was rejected (WORLD DESYNC)");
                CheckAbort(tag, queued, true);
                break;
            case Scenario.SeedMismatch:
                Check(slots == "0,1" && !Lines.Has("WORLD DESYNC"), tag + "the graph import was acknowledged but the native child seed differs (" + (ChildSeed + 1) + " vs host " + ChildSeed + ")");
                CheckAbort(tag, queued, true);
                break;
            case Scenario.RestartRace:
                Check(RestartPending() && slots == "0" && !Lines.Has("WORLD DESYNC") && Imports.Count == 1,
                    tag + "a host restart arrived during the child generation: no import, the ordinary desync abort is skipped by design");
                CheckAbort(tag, queued, false);
                break;
        }
        FieldOf(Lobby, "<NetRef>k__BackingField").SetValue(null, null);
        FieldOf(Entry, "_net").SetValue(null, null);
    }

    static void CheckAbort(string tag, bool queued, bool expected)
    {
        Check(Lines.Has("Aborting incomplete world join | InvalidOperationException: " + Unverified),
            tag + "the failed check is logged with the existing join-abort message");
        if (!expected)
        {
            Check(!queued && worldExits == 0, tag + "no ordinary world exit is queued: the pending restart retires this load");
            return;
        }
        Check(queued, tag + "the ordinary world exit is queued (" + AbortKey + ")");
        if (!queued) return;
        var queue = (IDictionary)StaticField(Pump, "_criticalCoalescedActions")!;
        var exit = (Action)queue[AbortKey]!;
        queue.Remove(AbortKey);
        exit(); // the main-thread pump runs it on the next frame
        // The HUD closes with the world, so the message waits for the title as a menu notice.
        var notice = StaticField(Lobby, "_pendingRefusal");
        Check(worldExits == 1 && HudMessages.Count == 0 && notice != null &&
              (string)GetField(notice, "Title")! == "Level failed to synchronize with the host. Return to the menu and rejoin." &&
              Lines.Has("Aborting client session instead of continuing a divergent world"),
            tag + "the queued exit leaves the world once with the existing message (exits=" + worldExits + ")");
    }

    public static int Run()
    {
        var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(Lines).CreateLogger();
        try
        {
            Install(logger);
            foreach (Scenario which in Enum.GetValues(typeof(Scenario)))
            {
                try { RunScenario(which); }
                catch (Exception error) { Check(false, which + ": fixture error " + error); }
            }
        }
        finally { logger.Dispose(); }
        Console.WriteLine("eager challenge join: " + passed + " passed, " + failed + " failed");
        return failed;
    }
}
