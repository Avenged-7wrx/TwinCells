using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using TwinCells.Modes.SharedLoot;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using HashlinkNET.Bytecode;
using HaxeProxy.Runtime;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using dc.level;
using dc.pr;
using String = dc.String;

// Q2 #2 (crash-risk engineering review): a late joiner into a Challenge rift generates the rift's map eagerly inside the
// route root's load, through native Game.genSecretLevel. The pinned bytecode seeds that map with data.gameSeed +
// Game.getUniqId(), and getUniqId returns data.uniq++: one id per loadMainLevel and per genSecretLevel. A joiner who skipped
// the levels the host walked through holds a smaller counter, builds the Challenge with another seed than the host, and the
// committed-child check retires the join ("Level failed to synchronize").
//
// The fixture runs two peers in one process, each in the real game order, with the built TwinCells.dll's own code:
// - the host generates its path through the production loadMainLevel / genSecretLevel adapters (route hooks, WorldLoadHook,
//   SecretFamily and generated-graph adapters) and its graph hook (ModEntry.Hook_LevelGen_generateGraph, which caches the
//   level pairs), rebuilds its mob registry per level (MobsSynchronization.RebuildMobArray and the installed wire-epoch and
//   manifest patches), takes the Challenge portal through the Portal.onActivate and activateSubLevel route hooks, stamps the
//   joiner's connection context on its real ID send, and answers the joiner's CSFJGET through NetNode.HandleLine ->
//   ReadWorldLine -> CaptureWorld -> frozen transfer -> SendLineToClientSafe (TCP) or SendLineToSteamClientSafe (Steam);
// - the joiner reads every host line through its transport reader (ReadIncomingLinesLoop or the Steam payload reader) and the
//   main-thread drain (RunOneReceive -> HandleLine), asks for the world from its OnFrameUpdate, routes the late join from its
//   OnFrameUpdate (LevelTransition.goto), and loads the route root through the production loadMainLevel and genSecretLevel
//   adapters and its graph hook, which imports the pinned host graphs (PinRouteImport / ObserveJoinGraph).
// The fixture supplies only what needs the HashLink VM: proxy fields and pointers as managed tables, the native bodies of
// getUniqId, loadMainLevel, genSecretLevel, generateGraph, Portal.onActivate and activateSubLevel (in the order of the pinned
// bytecode, which BytecodePin checks against hlboot.dat), the native graph export and import (CaptureLevelGraph,
// GraphImport.TryApply), the effective boss rune read, the native event subscription, LevelTransition.goto's closure, the
// localisation table, the HUD message queue and the final native world exit. Stand-ins outside the VM, each named where it
// runs: the host's _LevelStruct.get seed hook is its NetNode.SendLevelSeed; the connect handshake around ID (WELCOME, restart
// baseline and ACK, Test-PatchedJoin's) is the joiner reading a no-restart baseline line before the host's stamped ID and
// the run commit/execute lines the host's connect replay sends from its caches; the joiner's own new game (PrisonStart, id 0)
// is its counter at 1 and the coordinator's loading/playing entry points; the game's registry rebuild on a level change is a
// direct MobsSynchronization.RebuildMobArray call. Both peers share the process, so the run-launch coordinator's static state
// is kept per peer. The run stops once the route root (with its eager child) is loaded; the portal replay, spawn and the
// READY/ACCEPT/DONE exchange after it are not driven. No game, socket or Steam.
public static partial class ChallengeSeedJoin
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    static readonly Harmony Hooks = new("TwinCells.Offline.ChallengeSeedJoin");
    static readonly Assembly Mod = typeof(NetNode).Assembly;
    static readonly Type Csf = Mod.GetType("CoopSyncFixes", true)!;
    static readonly Type Sync = Mod.GetType("DeadCellsMultiplayerMod.GameDataSync", true)!;
    static readonly Type Lobby = Mod.GetType("DeadCellsMultiplayerMod.LobbySession", true)!;
    static readonly Type Entry = Mod.GetType("DeadCellsMultiplayerMod.ModEntry", true)!;
    static readonly Type Pump = Mod.GetType("DeadCellsMultiplayerMod.MainThreadPump", true)!;
    static readonly Type Coordinator = Mod.GetType("DeadCellsMultiplayerMod.RunLaunchCoordinator", true)!;
    static readonly Type Mobs = Mod.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization", true)!;
    static readonly Type Role = Mod.GetType("NetRole", true)!;
    const string AbortKey = "game:abort-world-desync";
    const string Unverified = "Committed eager Challenge graph identity/application was not verified";
    const string Failed = "Level failed to synchronize with the host. Return to the menu and rejoin.";
    const string RootLevel = "SewerShort", ChildLevel = "Challenge";
    const int RunSeed = 23;                // GameData.gameSeed of the run, the same on both peers (RUNCOMMIT seed)
    const int PortalX = 40, PortalY = 12, PortalRoom = 3;

    static int passed, failed;
    static readonly Sink Lines = new();
    static readonly List<string> Imports = new(), HudMessages = new(), Gotos = new();
    static int worldExits;
    static object entry = null!;
    static MethodInfo generateGraph = null!;
    static Delegate nativeGraph = null!;
    static Hook_Game.hook_genSecretLevel secretOuter = null!, secretInner = null!;
    static Hook_Game.hook_loadMainLevel loadOuter = null!, loadInner = null!;
    static Hook_Game.hook_activateSubLevel subHook = null!;
    static dc.en.inter.Hook_Portal.hook_onActivate portalHook = null!;
    static object frameHost = null!;
    static Peer? current;
    static Exception? escaped;

    sealed class Sink : ILogEventSink
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public void Emit(LogEvent e) => Lines.Enqueue(e.Level + " " + Render(e) + (e.Exception == null ? "" : " | " + e.Exception.GetType().Name + ": " + e.Exception.Message));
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
        public string[] Matching(string text) => Lines.Where(l => l.Contains(text, StringComparison.Ordinal)).ToArray();
    }

    // One simulated game process: its NetNode, its Game, its counter history and the level it generated.
    sealed class Peer
    {
        public string Name = "";
        public bool Host, Steam;
        public NetNode Net = null!;
        public Game Game = null!;
        public dc.en.Hero Hero = null!;
        public object? Connection;                 // host: the joiner's ClientConnection / SteamClientConnection
        public TcpFixtureStream? Wire;             // TCP: the stream this peer writes to (host: the joiner's peer stream)
        public RestartRecordingBridge? Bridge;     // Steam: this peer's recording bridge
        public int Sent;                           // wire lines already relayed to the other peer
        public readonly List<LevelMap> Generated = new();
        public readonly List<(string Level, int Seed, int Counter)> Seeds = new();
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
        yield return new(OpCodes.Call, typeof(ChallengeSeedJoin).GetMethod(get ? nameof(Get) : nameof(Set))!.MakeGenericMethod(type));
        yield return new(OpCodes.Ret);
    }
    static void Properties(Type type, string names)
    {
        foreach (var name in names.Split(' '))
        {
            var property = type.GetProperty(name, Inst | BindingFlags.DeclaredOnly) ?? throw new MissingMemberException(type.FullName, name);
            foreach (var accessor in property.GetAccessors(true))
                Hooks.Patch(accessor, transpiler: new HarmonyMethod(typeof(ChallengeSeedJoin), nameof(PropertyBody)));
        }
    }
    static void Stub(MethodBase? target, string handler)
    {
        if (target == null) throw new MissingMethodException(handler);
        Hooks.Patch(target, new HarmonyMethod(typeof(ChallengeSeedJoin), handler));
    }
    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static int nextPointer;
    public static bool Pointer(object __instance, ref IntPtr __result)
    {
        int value = Get<int>(__instance, "pointer");
        if (value == 0) Set(__instance, value = Interlocked.Increment(ref nextPointer), "pointer");
        __result = new IntPtr(value); return false;
    }
    static String Text(string value) { var s = Blank<String>(); Set(s, value, "text"); return s; }
    public static bool MakeText(string __0, ref String __result) { __result = Text(__0); return false; }
    public static bool ShowText(object __instance, ref string __result) { __result = Get<string>(__instance, "text"); return false; }
    public static bool GameClass(ref _Game __result) { __result = Blank<_Game>(); return false; }
    public static bool CurrentGame(ref Game __result) { __result = current?.Game!; return false; }
    public static bool TransitionClass(ref dc.cine._LevelTransition __result) { __result = Blank<dc.cine._LevelTransition>(); return false; }
    public static bool TransitionGoto(ref HlFunc<dc.cine.LevelTransition, String> __result)
    { __result = id => { Gotos.Add(id.ToString()); return null!; }; return false; }
    public static bool Skip() => false;
    public static bool Localize(string message, ref string __result) { __result = message; return false; }
    public static bool Hud(string message) { HudMessages.Add(message); return false; }
    public static bool WorldExit() { worldExits++; return false; }
    public static bool NoRune(ref int __result) { __result = 0; return false; }
    public static bool RoomAt(LevelMap __instance, int __0, int __1, ref Room __result)
    { __result = Get<Room>(__instance, "roomAt:" + __0 + ":" + __1); return false; }
    // CaptureLevelGraph serializes the native LevelStruct. Its outcome is one node per level here.
    public static bool Export(string levelId, ref object __result)
    {
        var type = Sync.GetNestedType("LevelGraphSync", Any)!;
        var sync = Activator.CreateInstance(type, true)!;
        type.GetProperty("LevelId")!.SetValue(sync, levelId);
        var nodes = (IList)type.GetProperty("Nodes")!.GetValue(sync)!;
        var node = Activator.CreateInstance(Sync.GetNestedType("LevelGraphNodeSync", Any)!, true)!;
        node.GetType().GetProperty("Uid")!.SetValue(node, levelId + "-root");
        nodes.Add(node);
        __result = sync; return false;
    }
    // GraphImport.TryApply binds the host graph to the native LevelStruct; it succeeds here.
    public static bool Import(object sync, ref RoomNode root, ref string reason, ref bool __result)
    {
        Imports.Add((string)sync.GetType().GetProperty("LevelId")!.GetValue(sync)!);
        root = null!; reason = string.Empty; __result = true; return false;
    }

    // ---- the native bodies, in the order of the pinned bytecode (BytecodePin) ----
    // Game.getUniqId (#650): GetThis data; Field uniq; Mov; Incr; SetField uniq; Ret the old value.
    static int GetUniqId(Game self) { var data = self.data; int id = data.uniq; data.uniq = id + 1; return id; }
    // Game.loadMainLevel (#656 ops 1201-1211): seed = data.gameSeed + getUniqId(); a forced seed replaces it; LevelGen.generate.
    // The new Level then runs Level.generateSecretExit (#2370), which calls Game.genSecretLevel once per room secret item.
    static void NativeLoadMainLevel(Game self, dc.cine.LevelTransition cine, String id, Ref<bool> activate, int? forcedSeed)
    {
        var peer = current!;
        int counter = self.data.uniq;
        int seed = unchecked(self.data.gameSeed + GetUniqId(self));
        if (forcedSeed.HasValue) seed = forcedSeed.Value;
        var map = Generate(peer, id.ToString(), seed, counter);
        var level = NewLevel(self, map, secret: false);
        self.curLevel = level;
        var room = Blank<Room>(); room.id = PortalRoom;
        Set(map, room, "roomAt:" + PortalX + ":" + PortalY);
        // Level.generateSecretExit: the route root has one room with one secret item (the Challenge rift's chest).
        var item = Blank<dc.tool.InventItem>();
        var child = secretOuter(SecretInner, self, level, item);
        // generateSecretExit then places the rift's hidden Portal and its SecretLever in that room (#2370 ops 1315-1325).
        var portal = Blank<dc.en.inter.Portal>();
        portal.cx = PortalX; portal.cy = PortalY; portal.isExit = false; portal.destMap = child; portal._level = level; portal.visible = false;
        var lever = Blank<dc.en.inter.SecretLever>(); lever.portal = portal; lever._level = level; lever.isUsed = false;
        Set(level.entities, 2, "length"); Set(level.entities, portal, "item:0"); Set(level.entities, lever, "item:1");
        Set(level, portal, "portal");
        Set(level, lever, "lever");
        Set(level, child, "secretChild");
    }
    public static bool Item(object __instance, int __0, ref object __result) { __result = Get<object>(__instance, "item:" + __0); return false; }
    // Portal.onActivate: the VM runs the hooked chain (the route hook) around the native body.
    public static bool PortalActivate(dc.en.inter.Portal __instance, dc.en.Hero __0, bool __1) { portalHook(NativePortalActivate, __instance, __0, __1); return false; }
    // SecretLever.onActivate: SecretExitOpening's cinematic marks the lever used and shows the portal.
    static int reveals;
    public static bool LeverActivate(dc.en.inter.SecretLever __instance) { reveals++; __instance.isUsed = true; __instance.portal.visible = true; return false; }
    static LevelMap SecretInner(Game self, Level refLevel, dc.tool.InventItem item) => secretInner(NativeGenSecretLevel, self, refLevel, item);
    // Game.genSecretLevel (#652 ops 11-18): seed = data.gameSeed + getUniqId(); LevelGen.generate(Challenge, seed).
    static LevelMap NativeGenSecretLevel(Game self, Level refLevel, dc.tool.InventItem item)
    {
        var peer = current!;
        int counter = self.data.uniq;
        int seed = unchecked(self.data.gameSeed + GetUniqId(self));
        return Generate(peer, ChildLevel, seed, counter);
    }
    // LevelGen.generate: generateGraph (the managed graph hook wraps the native body) and buildData -> LevelMap(seed).
    static LevelMap Generate(Peer peer, string levelId, int seed, int counter)
    {
        if (peer.Host) peer.Net.SendLevelSeed(levelId, 0.25 + peer.Seeds.Count); // the host's _LevelStruct.get seed hook
        SetField(entry, "levelId", levelId);
        SetField(entry, "_netRole", Enum.Parse(Role, peer.Host ? "Host" : "Client"));
        try { generateGraph.Invoke(entry, new object?[] { nativeGraph, null, peer.Game.user, null, null }); }
        catch (TargetInvocationException error) { throw error.InnerException!; }
        var map = Blank<LevelMap>(); map.id = Text(levelId); map.seed = seed;
        peer.Generated.Add(map); peer.Seeds.Add((levelId, seed, counter));
        return map;
    }
    public static RoomNode NativeGenerateGraph(object self, object user, object l, object rng)
    {
        var root = Blank<RoomNode>(); root.@struct = Blank<LevelStruct>(); return root;
    }
    static Level NewLevel(Game game, LevelMap map, bool secret)
    {
        var level = Blank<Level>(); level.game = game; level.map = map; level.isSecret = secret; level.isSubLevel = false;
        level.entities = Blank<dc.hl.types.ArrayObj>();
        return level;
    }
    // Portal.onActivate: the hero enters the portal; the game activates the secret sub-level it leads to.
    static void NativePortalActivate(dc.en.inter.Portal self, dc.en.Hero by, bool lp)
    {
        bool save = false, anim = false;
        subHook(NativeActivateSubLevel, current!.Game, self.destMap, null, Ref<bool>.From(ref save), Ref<bool>.From(ref anim));
    }
    static void NativeActivateSubLevel(Game self, LevelMap map, int? linkId, Ref<bool> shouldSave, Ref<bool> outAnim)
    {
        var level = NewLevel(self, map, secret: true);
        self.curLevel = level; self.hero._level = level;
    }
    static void LoadInner(Game self, dc.cine.LevelTransition cine, String id, Ref<bool> activate, int? forcedSeed) =>
        loadInner(NativeLoadMainLevel, self, cine, id, activate, forcedSeed);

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
    static object? CallOn(object target, string name, params object?[] args)
    {
        var method = target.GetType().GetMethods(Inst).Single(m => m.Name == name && m.GetParameters().Length == args.Length);
        try { return method.Invoke(target, args); }
        catch (TargetInvocationException error) { throw error.InnerException!; }
    }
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
        Stub(typeof(dc.cine.LevelTransition).GetProperty("Class")!.GetMethod, nameof(TransitionClass));
        Stub(typeof(dc.cine._LevelTransition).GetProperty("goto")!.GetMethod, nameof(TransitionGoto));
        Properties(typeof(dc.libs.Process), "destroyed ftime");
        Properties(typeof(Game), "data hero curCine curLevel user");
        foreach (var mode in new[] { "isBossRush", "isTraining", "isScoring" }) Stub(typeof(Game).GetMethod(mode), nameof(Skip)); // an ordinary run
        Properties(typeof(dc.tool.GameData), "gameSeed uniq");
        Properties(typeof(Level), "game map isSecret isSubLevel entities");
        Properties(typeof(LevelMap), "id seed rooms");
        Properties(typeof(Room), "id");
        Properties(typeof(dc.Entity), "_level life destroyed cx cy visible spr");
        Properties(typeof(dc.en.inter.Portal), "isExit destMap");
        Properties(typeof(dc.en.inter.SecretLever), "portal isUsed");
        Stub(typeof(dc.hl.types.ArrayObj).GetMethod("getDyn", new[] { typeof(int) }), nameof(Item));
        Stub(typeof(dc.en.inter.Portal).GetMethod("onActivate", new[] { typeof(dc.en.Hero), typeof(bool) }), nameof(PortalActivate));
        Stub(typeof(dc.en.inter.SecretLever).GetMethod("onActivate", new[] { typeof(dc.en.Hero), typeof(bool) }), nameof(LeverActivate));
        Properties(typeof(RoomNode), "struct uid");
        Properties(typeof(dc.hl.types.ArrayBase), "length");
        Stub(typeof(LevelMap).GetMethod("getRoomAt", new[] { typeof(int), typeof(int) }), nameof(RoomAt));
        foreach (var (hook, name) in new[] { (typeof(Hook_Game), nameof(Hook_Game.genSecretLevel)), (typeof(Hook_Game), nameof(Hook_Game.loadMainLevel)),
                     (typeof(Hook_Game), nameof(Hook_Game.activateSubLevel)), (typeof(dc.cine.Hook_LevelTransition), nameof(dc.cine.Hook_LevelTransition.loadNewLevel)),
                     (typeof(dc.en.inter.Hook_Portal), nameof(dc.en.inter.Hook_Portal.onActivate)) })
            Stub(hook.GetEvent(name)!.GetAddMethod(true), nameof(Skip)); // no HashLink VM to subscribe to
        Stub(Sync.GetNestedType("GraphImport", Any)!.GetMethod("TryApply", Any), nameof(Import));
        Stub(Sync.GetMethod("CaptureLevelGraph", Static), nameof(Export));
        Stub(Sync.GetMethod("GetEffectiveBossRune", Static), nameof(NoRune));
        Stub(Lobby.GetMethod("Localize", Static), nameof(Localize));
        Stub(Lobby.GetMethod("HandleWorldExit", Static), nameof(WorldExit));
        Stub(Mod.GetType("DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI", true)!.GetMethod("PushSystemMessage", Static), nameof(Hud));

        Log.Logger = logger;
        Call(Sync, "ConfigureLogger", logger);
        FieldOf(Lobby, "_log").SetValue(null, logger);
        entry = RuntimeHelpers.GetUninitializedObject(Entry);
        SetField(entry, "<Logger>k__BackingField", logger);
        generateGraph = Entry.GetMethod("Hook_LevelGen_generateGraph", Any)!;
        nativeGraph = Delegate.CreateDelegate(generateGraph.GetParameters()[0].ParameterType, typeof(ChallengeSeedJoin).GetMethod(nameof(NativeGenerateGraph))!);

        // The production install of the touched module parts, in CoopSyncFixes.Initialize order, in one HookHub transaction.
        var hub = Mod.GetType("TwinCells.Platform.HookHub", true)!;
        var module = Enum.Parse(Mod.GetType("TwinCells.Platform.ModuleId", true)!, "SyncFixes");
        using (var reader = new StreamReader(Mod.GetManifestResourceStream("TwinCells.PatchMethods.tsv")!))
        {
            var layout = Call(Mod.GetType("TwinCells.Platform.PatchCounterLayout", true)!, "Parse", (object)reader.ReadToEnd().Split('\n'));
            Call(Mod.GetType("TwinCells.Platform.PatchCounters", true)!, "Configure", layout, false);
        }
        var harmony = new Harmony("local.deadcells.syncfixes.1");
        Call(hub, "Begin", module);
        Call(Csf, "InitializeJoinProtocol", harmony);
        Call(Csf, "InitializeWorldJoin", harmony);
        Call(Csf, "InitializeRoutes");
        Call(Csf, "InitializeWireEpoch", harmony);
        Call(hub, "Commit", module);

        // Native event order: a later subscription wraps the earlier one.
        var routes = (IList)StaticField(Csf, "RouteHooks")!;
        loadInner = (Hook_Game.hook_loadMainLevel)StaticField(Csf, "WorldLoadHook")!;      // InitializeWorldJoin
        loadOuter = (Hook_Game.hook_loadMainLevel)routes[0]!;                                // InitializeRoutes: BeforeRouteMain
        subHook = (Hook_Game.hook_activateSubLevel)routes[1]!;                               // BeforeRouteSub
        portalHook = (dc.en.inter.Hook_Portal.hook_onActivate)routes[3]!;                    // BeforeRoutePortal
        secretInner = (Hook_Game.hook_genSecretLevel)StaticField(Csf, "SecretFamilyHook")!;  // InitializeSecretFamily
        secretOuter = (Hook_Game.hook_genSecretLevel)StaticField(Csf, "GeneratedRouteGraphHook")!;
        frameHost = RuntimeHelpers.GetUninitializedObject(Csf);
        registryInitial = RegistryState.Select(f => f.GetValue(null)).ToArray();
        Check(Text("x").ToString() == "x" && routes.Count == 4, "fixture: managed proxy strings and the production native-hook adapters are in place");
    }

    // ---- the two peers ----
    static NetNode NewNode(bool host, bool steam)
    {
        var node = (NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
        foreach (var f in typeof(NetNode).GetFields(Inst))
        {
            if (f.Name == "_remotes") f.SetValue(node, Activator.CreateInstance(f.FieldType));
            if (f.FieldType.Name.StartsWith("PendingQueue", StringComparison.Ordinal) || f.FieldType.Name.StartsWith("LatestValueQueue", StringComparison.Ordinal))
                f.SetValue(node, f.FieldType.GetConstructor(Inst, null, new[] { typeof(int) }, null)!.Invoke(new object[] { 128 }));
        }
        if (typeof(NetNode).GetField("_positionProducer", Inst) is { } producer) producer.SetValue(node, Activator.CreateInstance(producer.FieldType, true));
        SetField(node, "_log", Log.Logger);
        SetField(node, "_role", Enum.Parse(Role, host ? "Host" : "Client"));
        SetField(node, "_useSteamTransport", steam);
        SetField(node, "RestartSync", new object());
        SetField(node, "_sync", new object());
        var writes = FieldOf(typeof(NetNode), "_tcpClientWrites"); writes.SetValue(node, Activator.CreateInstance(writes.FieldType, true));
        var restart = FieldOf(typeof(NetNode), "Restart"); restart.SetValue(node, Activator.CreateInstance(restart.FieldType, true));
        var welcome = (string)Call(typeof(NetNode), "BuildWelcomeLine")!;
        CallOn(node, "NoteIncomingHandshakeLine", welcome.Trim());
        if (host)
        {
            foreach (var name in new[] { "_hostCacheSync", "_clientsLock", "_clients", "_steamClients", "_replayingWorld", "_cachedHostLevelSeedsByLevelId",
                         "_cachedHostLevelGraphsByLevelId", "_worldReplayed", "_usedClientIds", "_steamClientIdsBySteam", "_remotes" })
            { var f = FieldOf(typeof(NetNode), name); f.SetValue(node, Activator.CreateInstance(f.FieldType, true)); }
            foreach (var name in new[] { "_pendingAttacks", "_pendingMobHits", "_pendingMobDies", "_pendingExitReadyStates", "_pendingPlayerDownStates", "_pendingPlayerReviveRequests" })
            { var f = FieldOf(typeof(NetNode), name); f.SetValue(node, f.FieldType.GetConstructor(Inst, null, new[] { typeof(int) }, null)!.Invoke(new object[] { 16 })); }
            SetField(node, "ID", 1);
        }
        // IsAlive: Steam needs a live cancellation source, TCP a listener (host) or a client socket object. Neither opens a socket.
        if (steam) SetField(node, "_cts", new CancellationTokenSource());
        else if (host) SetField(node, "_listener", RuntimeHelpers.GetUninitializedObject(typeof(System.Net.Sockets.TcpListener)));
        else
        {
            // Only TcpClient.Connected is read (Test-RestartReadyFix2's technique); the protocol bytes go to the recording stream.
            var socket = (System.Net.Sockets.Socket)RuntimeHelpers.GetUninitializedObject(typeof(System.Net.Sockets.Socket));
            GC.SuppressFinalize(socket);
            typeof(System.Net.Sockets.Socket).GetField("_isConnected", Inst)!.SetValue(socket, true);
            var tcp = (System.Net.Sockets.TcpClient)RuntimeHelpers.GetUninitializedObject(typeof(System.Net.Sockets.TcpClient));
            GC.SuppressFinalize(tcp);
            tcp.Client = socket;
            SetField(node, "_client", tcp);
        }
        if (!host) SetField(node, "_hasRemote", true);                  // connected to its host
        return node;
    }
    static Peer NewPeer(string name, bool host, bool steam, int counter)
    {
        var peer = new Peer { Name = name, Host = host, Steam = steam, Net = NewNode(host, steam) };
        var game = Blank<Game>(); var data = Blank<dc.tool.GameData>(); data.gameSeed = RunSeed; data.uniq = counter;
        game.data = data; game.user = Blank<dc.User>();
        var hero = Blank<dc.en.Hero>(); hero.life = 100; hero.cx = 5; hero.cy = 5;
        game.hero = hero;
        peer.Game = game; peer.Hero = hero;
        if (steam)
        {
            peer.Bridge = (RestartRecordingBridge)(object)DispatchProxy.Create(FieldOf(typeof(NetNode), "_steamBridge").FieldType, typeof(RestartRecordingBridge));
            SetField(peer.Net, "_steamBridge", peer.Bridge);
            if (!host) SetField(peer.Net, "_steamHostId", new Steamworks.CSteamID(101UL));
        }
        else if (!host)
        {
            peer.Wire = TcpFixtureStream.Create(); peer.Wire.Lines = new ConcurrentQueue<string>();
            SetField(peer.Net, "_stream", peer.Wire);
            SetField(peer.Net, "_sendLock", new SemaphoreSlim(1, 1));
        }
        return peer;
    }
    // The run-launch coordinator and the mob registry's level identity are static state, one copy per game process. Each
    // simulated process keeps its own: switching processes saves the leaving one's fields and restores the other's (the first
    // time: the coordinator freshly initialized, the registry as installed).
    static readonly FieldInfo[] CoordinatorState = Coordinator.GetFields(Static).Where(f => !f.IsLiteral && !f.IsInitOnly && f.Name != "_log").ToArray();
    static readonly FieldInfo[] RegistryState = Mobs.GetFields(Static | BindingFlags.DeclaredOnly).Where(f => !f.IsLiteral && !f.IsInitOnly).ToArray();
    static readonly Dictionary<Peer, (object?[] Coordinator, object?[] Registry)> processStates = new();
    static object?[] registryInitial = null!;
    static ILogger log = null!;
    static void Use(Peer peer)
    {
        if (current != null && !ReferenceEquals(current, peer))
        {
            processStates[current] = (CoordinatorState.Select(f => f.GetValue(null)).ToArray(), RegistryState.Select(f => f.GetValue(null)).ToArray());
            if (processStates.TryGetValue(peer, out var saved))
                for (int i = 0; i < CoordinatorState.Length; i++) CoordinatorState[i].SetValue(null, saved.Coordinator[i]);
            else Call(Coordinator, "Initialize", log);
            var registry = saved.Registry ?? registryInitial;
            for (int i = 0; i < RegistryState.Length; i++) RegistryState[i].SetValue(null, registry[i]);
        }
        current = peer;
        FieldOf(Entry, "me").SetValue(null, peer.Hero);
        FieldOf(Lobby, "<NetRef>k__BackingField").SetValue(null, peer.Net);
        FieldOf(Entry, "_net").SetValue(null, peer.Net);
        SetField(entry, "_netRole", Enum.Parse(Role, peer.Host ? "Host" : "Client"));
    }
    static void Frame(Peer peer) { Use(peer); CallOn(frameHost, "OnFrameUpdate", 1.0 / 60); }
    // The game's mob registry rebuild when a level becomes current (also publishes the host's wire epoch and manifest).
    static void Rebuild(Peer peer, Level level) { Use(peer); Check((bool)Call(Mobs, "RebuildMobArray", level)!, peer.Name + ": the mob registry accepted " + level.map.id); }
    static void Load(Peer peer, string id, int? forced)
    {
        Use(peer);
        bool activate = true;
        try { loadOuter(LoadInner, peer.Game, null!, Text(id), Ref<bool>.From(ref activate), forced); }
        catch (Exception error) { escaped = error; } // in the game an exception here unwinds into HashLink: Fatal Error
        peer.Hero._level = peer.Game.curLevel;
    }
    // Everything the sender wrote since the last relay, as the receiver's transport delivers it.
    static string[] Drain(Peer from, string account)
    {
        string[] all = from.Steam
            ? from.Bridge!.Delivered.Where(l => l.StartsWith(account + " ", StringComparison.Ordinal)).Select(l => l.Substring(l.IndexOf(' ') + 1)).ToArray()
            : from.Wire!.Lines!.ToArray();
        var fresh = all.Skip(from.Sent).ToArray(); from.Sent = all.Length; return fresh;
    }
    static void Receive(Peer to, string[] lines, object? peer, int sender)
    {
        if (lines.Length == 0) return;
        FrameLines(to, lines, peer, sender);
        ApplyLines(to);
    }
    // The transport reader alone. Its lines wait in the receive queue for the next game frame.
    static void FrameLines(Peer to, string[] lines, object? peer, int sender)
    {
        Use(to);
        var wire = string.Join("\n", lines) + "\n";
        Task.Run(async () =>
        {
            if (to.Steam)
                await (Task)typeof(NetNode).GetMethod("ProcessIncomingSteamPayloadAsync", Inst)!.Invoke(to.Net, new object?[] { wire, sender, peer, CancellationToken.None })!;
            else
            {
                using var memory = new MemoryStream(Encoding.UTF8.GetBytes(wire));
                await (Task)typeof(NetNode).GetMethod("ReadIncomingLinesLoop", Inst)!.Invoke(to.Net, new object?[] { memory, sender, peer, CancellationToken.None })!;
            }
        }).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }
    static void ApplyLines(Peer to)
    {
        Use(to);
        var apply = typeof(NetNode).GetMethod("RunOneReceive", Inst)!;
        while (apply.Invoke(to.Net, new object[] { false }) != null) { }
    }
    static string[] Await(Func<string[]> read, string last)
    {
        var deadline = Environment.TickCount64 + 5000;
        var seen = new List<string>();
        while (Environment.TickCount64 < deadline)
        {
            seen.AddRange(read());
            if (seen.Any(l => l.StartsWith(last, StringComparison.Ordinal))) return seen.ToArray();
            Thread.Sleep(5);
        }
        throw new TimeoutException("no " + last + " on the wire; saw " + string.Join(" / ", seen.Select(l => l.Length > 60 ? l.Substring(0, 60) : l)));
    }
    static void Reset()
    {
        foreach (var name in new[] { "_remoteLevelGraphs", "_claimedLevelGraphs", "_lastAppliedLevelGraphSequenceByLevelId",
                     "_lastReceivedLevelGraphSequenceByLevelId", "_remoteLevelSeedsByLevelId", "_stagedLevelSeeds" })
            ((IDictionary)StaticField(Sync, name)!).Clear();
        Call(Pump, "ResetMainThreadQueuesLocked");
        Imports.Clear(); HudMessages.Clear(); Gotos.Clear(); worldExits = 0; escaped = null;
    }

    static string[] Connect(Peer host, Peer client)
    {
        Use(host);
        object connection;
        if (host.Steam)
        {
            connection = Activator.CreateInstance(typeof(NetNode).GetNestedType("SteamClientConnection", Inst)!, new object[] { new Steamworks.CSteamID(202UL), 2 })!;
            CallOn(connection, "TryCompleteHandshake");
            ((IDictionary)GetField(host.Net, "_steamClients")!).Add(2, connection);
            ((Task)CallOn(host.Net, "SendLineToSteamClientSafe", connection, "ID|2\n", null)!).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        else
        {
            var type = typeof(NetNode).GetNestedType("ClientConnection", Inst)!;
            connection = RuntimeHelpers.GetUninitializedObject(type);
            foreach (var name in new[] { "TcpWrites", "WorldWrites" }) { var f = type.GetField(name, Inst)!; f.SetValue(connection, Activator.CreateInstance(f.FieldType, true)); }
            host.Wire = TcpFixtureStream.Create(); host.Wire.Lines = new ConcurrentQueue<string>();
            type.GetField("<AssignedId>k__BackingField", Inst)!.SetValue(connection, 2);
            type.GetField("<Stream>k__BackingField", Inst)!.SetValue(connection, host.Wire);
            type.GetField("<SendLock>k__BackingField", Inst)!.SetValue(connection, new SemaphoreSlim(1, 1));
            var receive = type.GetField("Receive", Inst)!;
            receive.SetValue(connection, receive.FieldType.GetConstructor(Inst, null, new[] { typeof(int), typeof(int) }, null)!.Invoke(new object[] { 16384, 16777216 }));
            CallOn(connection, "TryCompleteHandshake");
            ((IDictionary)GetField(host.Net, "_clients")!).Add(2, connection);
            ((Task)CallOn(host.Net, "SendLineToClientSafe", connection, "ID|2\n")!).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        host.Connection = connection;
        var id = Await(() => Drain(host, "202"), "ID|2|");
        // The connect handshake around ID (WELCOME, the restart baseline and its ACK) is Test-PatchedJoin's; here the joiner
        // gets the host's baseline line for a world without a restart, the host's stamped ID, and the run commit and execute
        // the host's connect replay sends from its caches (server.Tcp.cs / server.NetNode.Steam.cs: CommitTag, ExecuteTag).
        Use(client);
        Call(Coordinator, "OnRemoteConnected", Enum.Parse(Role, "Client"));
        Receive(client, new[] { "RESTART|baseline|0|0|0" }, null, 1);
        Receive(client, id, null, 1);
        return id;
    }

    // The pair serializer's separate full-native restore fixture checks this receipt on both seats.
    // Here only the disk/VM boundary is supplied. Both wire states, maps and graph caches start cold.
    static readonly string Checkpoint = new('a', 64);
    public static bool LoadedCheckpoint(Level __0, ref string? __result)
    { __result = ReferenceEquals(__0, current?.Hero._level) ? Checkpoint : null; return false; }

    static void RestoreWarmBaseline(Peer seat)
    {
        Use(seat);
        var level = seat.Game.curLevel;
        var previous = NewLevel(seat.Game,level.map,false);
        int token = (int)Call(Mobs,"ComputeLevelIdentityToken",level)!;
        void SetPrior(Level prior) => FieldOf(Mobs,"s_lastCommittedLevelRef").SetValue(null,new WeakReference<Level>(prior));
        FieldOf(Mobs,"s_lastCommittedLevelId").SetValue(null,level.map.id.ToString());
        FieldOf(Mobs,"s_lastCommittedIdentityToken").SetValue(null,token);
        FieldOf(Mobs,"s_lastCommittedTrackedCount").SetValue(null,85);
        FieldOf(Mobs,"s_lastResetReason").SetValue(null,"level_change_external");
        bool Accept(Level candidate,int count) => (bool)Call(Mobs,"ShouldAcceptRebuildCandidateLocked",
            candidate,token,317,count,null,0,null)!;
        SetPrior(level);
        Check(!Accept(level,84),"same live registry still rejects a partial rebuild");
        SetPrior(previous);
        Check(!Accept(previous,84) && Accept(level,84),"warm Continue 84/85 only on the verified replacement Level");
        // A cleared checkpoint may also contain no living mobs. Restore one non-mob entity
        // so the normal registry builder sees a populated, fully loaded native Level.
        Set(level.entities,1,"length");
        Set(level.entities,seat.Hero,"item:0");
    }

    static (Peer Host, Peer Guest, string Name, string[] World) BeginCheckpoint(bool steam, bool warm, Action<Peer, Peer>? beforeSnapshot = null)
    {
        var host = NewPeer("host", true, steam, 0);
        var guest = NewPeer("guest", false, steam, 0);
        Use(host);
        Connect(host, guest); // ID is issued in the lobby, before there is a run descriptor.
        var name = steam ? "PrisonStart" : "Ossuary";
        foreach (var seat in new[] {host, guest})
        {
            Use(seat);
            var map = Blank<LevelMap>();
            map.id = Text(name); map.seed = 13;
            seat.Game.curLevel = seat.Hero._level = NewLevel(seat.Game, map, false);
        }
        var receipt = Mod.GetType("TwinCells.Pairs.PairNativeIO", true)!.GetMethod("RestoredCheckpoint", Static);
        if (receipt != null) Stub(receipt, nameof(LoadedCheckpoint)); // same driver also runs against B12
        if (warm) RestoreWarmBaseline(host);
        Rebuild(host, host.Game.curLevel);
        var descriptor = Call(Coordinator, "CreateOrReuseHostDescriptor", RunSeed, 1, "dc.LaunchMode+LoadSave", name, null,
            0, 0, 0UL, 0, 2, 0, 0, 0, 0, null, null, 0UL, null)!;
        CallOn(host.Net, "SendRunLaunchCommit", descriptor, false);
        CallOn(host.Net, "SendRunLaunchExecute", Call(Coordinator, "MarkHostExecute", descriptor), false);
        Call(Csf, "ContinueWireWorld", host.Net);
        Call(Coordinator, "MarkLocalLoading", 1, "host_loaded_save");
        Call(Coordinator, "MarkLocalPlaying", name);
        var codec = Mod.GetType("DeadCellsMultiplayerMod.RunLaunchWireCodec", true)!;
        Receive(guest, new[] {
            codec.GetField("CommitTag", Static)!.GetValue(null) + "|" + GetField(host.Net, "_cachedHostRunCommitPayload"),
            codec.GetField("ExecuteTag", Static)!.GetValue(null) + "|" + GetField(host.Net, "_cachedHostRunExecutePayload") }, null, 1);
        Call(Coordinator, "MarkLocalLoading", 1, "client_loaded_save");
        Call(Coordinator, "MarkLocalPlaying", name);
        if (warm) RestoreWarmBaseline(guest);
        Rebuild(guest, guest.Game.curLevel);
        FieldOf(Lobby, "_inActualRun").SetValue(null, true); // Both native heroes have reached Playing.
        Frame(host);
        Receive(guest, Await(() => Drain(host, "202"), "CSFEPOCH|").Where(l => l.StartsWith("CSFEPOCH|")).ToArray(), null, 1);
        Frame(guest);
        var act = Await(() => Drain(guest, "101"), "CSFJACT|").Single(l => l.StartsWith("CSFJACT|"));
        Check(((IDictionary)GetField(host.Net, "_cachedHostLevelGraphsByLevelId")!).Count == 0 &&
              ((IDictionary)GetField(host.Net, "_cachedHostLevelSeedsByLevelId")!).Count == 0 &&
              !(bool)Call(Csf, "WireConsumeReady", guest.Net)!, name + ": pending activation, empty generation caches, mob wire closed");
        Receive(host, new[] {act.Replace(Checkpoint, new string('b', 64))}, host.Connection, 2);
        Check(!Drain(host, "202").Any(l => l.StartsWith("CSFJLEVEL|")), "another checkpoint cannot authorize activation");
        beforeSnapshot?.Invoke(host, guest);
        Receive(host, new[] {act}, host.Connection, 2);
        var world = Await(() => Drain(host, "202"), "CSFJMOBPART|").Where(l => l.StartsWith("CSFJ")).ToArray();
        Check(world.Any(l => l.StartsWith("CSFJLEVEL|")) && !world.Any(l => l.StartsWith("CSFJGRAPH")), "checkpoint and full manifest supplied without generating a floor");
        return (host, guest, name, world);
    }

    static void CheckpointActivation(bool steam, bool warm)
    {
        var (host, guest, name, world) = BeginCheckpoint(steam, warm);
        Receive(guest, world, null, 1);
        Frame(guest);
        Check(Lines.Has("Bound full mob snapshot level=" + name) && !(bool)Call(Csf, "WireConsumeReady", guest.Net)!,
            "manifest bound; mob stream still closed before FINISH");
        foreach (var (request, response) in new[] {("CSFJREADY|", "CSFJACCEPT|"), ("CSFJDONE|", "CSFJFINISH|")})
        {
            var end = Environment.TickCount64 + 5000;
            string[] reply;
            do { Frame(guest); reply = Drain(guest, "101"); if (reply.Any(l => l.StartsWith(request))) break; Thread.Sleep(10); }
            while (Environment.TickCount64 < end);
            Receive(host, reply.Where(l => l.StartsWith(request)).ToArray(), host.Connection, 2);
            Receive(guest, Await(() => Drain(host, "202"), response), null, 1);
        }
        object?[] a = {host.Net, null}, b = {guest.Net, null};
        Check((bool)Call(Csf, "TryReadLootEpoch", a)! && (bool)Call(Csf, "TryReadLootEpoch", b)! && Equals(a[1], b[1]) &&
              (bool)Call(Csf, "WireConsumeReady", guest.Net)! && Lines.Has("World join completed level=" + name) && Gotos.Count == 0,
            name + ": both loot epochs equal; stamped mob stream open on the restored floor");
        CheckRestoredLootCut(host, guest);
        long accepted = (long)StaticField(Csf, "WireAccepted")!;
        Use(host);
        var epoch = a[1]!;
        int floor = (int)epoch.GetType().GetProperty("Floor")!.GetValue(epoch)!;
        int generation = (int)epoch.GetType().GetProperty("Generation")!.GetValue(epoch)!;
        host.Net.SendMobDie(floor, 4, 5, generation, "Zombie");
        Receive(guest, Await(() => Drain(host, "202"), "MOBEPOCH|"), null, 1);
        Check((long)StaticField(Csf, "WireAccepted")! == accepted + 1 &&
              guest.Net.TryConsumeMobDies(out var dies) && dies.Any(d => d.MobIndex == floor && d.Generation == generation),
            "guest consumed host-stamped MOBDIE on the restored floor");
    }

    static void CheckRestoredLootCut(Peer host, Peer guest)
    {
        string coop = Guid.NewGuid().ToString("N");
        Use(host);
        bool hostReady = new PairLootWorld(host.Net, coop).TryRead(out var hostWorld);
        Use(guest);
        bool guestReady = new PairLootWorld(guest.Net, coop).TryRead(out var guestWorld);
        Check(hostReady && guestReady && hostWorld == guestWorld, "actual Shared Loot sources name the same restored world");

        var hostLines = new Queue<string>();
        var guestLines = new Queue<string>();
        var server = new LootChannel(true, coop, hostLines.Enqueue, (_, _) => { }, _ => { });
        var client = new LootChannel(false, coop, guestLines.Enqueue, (_, _) => { }, _ => { });
        server.Enter(hostWorld, host.Net);
        client.Enter(guestWorld, guest.Net);
        string ready = "LOOT_READY|" + hostWorld.Scope;
        bool hostSentReady = false, guestSentReady = false;
        for (int frame = 0; frame < 32 && !(server.Settled && client.Settled); frame++)
        {
            server.Flush();
            client.Flush();
            while (hostLines.TryDequeue(out var line))
            {
                hostSentReady |= line == ready;
                client.Receive(guest.Net, 1, line);
            }
            while (guestLines.TryDequeue(out var line))
            {
                guestSentReady |= line == ready;
                server.Receive(host.Net, 2, line);
            }
        }
        Check(hostSentReady && guestSentReady && server.Settled && client.Settled,
            "both seats sent LOOT_READY and settled the loot cut before changing floors");
    }

    // A friend joins on the third floor or later. Afterwards both games have to count levels alike: the rift of this floor
    // and the next floor take their seeds from the counter. The host stands on the main map, or in the rift.
    static void LevelCounterJoin(bool steam, int walked, string tag, bool rift, bool off)
    {
        var codec = Mod.GetType("DeadCellsMultiplayerMod.RunLaunchWireCodec", true)!;
        var host = NewPeer("host", host: true, steam, walked);
        Use(host);
        var descriptor = Call(Coordinator, "CreateOrReuseHostDescriptor", RunSeed, 1, "dc.LaunchMode+NewGame", "PrisonStart", null, 0, 0, 0UL, 0, 2, 0, 0, 0, 0, null, null, 0UL, null)!;
        CallOn(host.Net, "SendRunLaunchCommit", descriptor, false);
        CallOn(host.Net, "SendRunLaunchExecute", Call(Coordinator, "MarkHostExecute", descriptor), false);
        Call(Coordinator, "MarkLocalLoading", 1, "offline_fixture_load");
        Call(Coordinator, "MarkLocalPlaying", "PrisonStart");
        Load(host, RootLevel, null);
        var floor = host.Game.curLevel;
        Rebuild(host, floor);
        Frame(host);
        if (rift)
        {
            Use(host);
            portalHook(NativePortalActivate, Get<dc.en.inter.Portal>(floor, "portal"), host.Hero, false);
            Rebuild(host, host.Game.curLevel);
            Frame(host);
        }

        var client = NewPeer("joiner", host: false, steam, 1); // its own PrisonStart took id 0
        var start = NewLevel(client.Game, Blank<LevelMap>(), secret: false);
        start.map.id = Text("PrisonStart"); start.map.seed = RunSeed;
        client.Game.curLevel = client.Hero._level = start;
        Connect(host, client);
        // The host's connect replay carries the generator pair of every level it built (server.Tcp.cs, server.NetNode.Steam.cs).
        string[] Pairs(string level) => new[] {
            "LSEED|" + ((IDictionary)GetField(host.Net, "_cachedHostLevelSeedsByLevelId")!)[level],
            "LGRAPH|" + ((IDictionary)GetField(host.Net, "_cachedHostLevelGraphsByLevelId")!)[level] };
        Receive(client, [codec.GetField("CommitTag", Static)!.GetValue(null) + "|" + GetField(host.Net, "_cachedHostRunCommitPayload"),
            .. Pairs(RootLevel), .. Pairs(ChildLevel),
            codec.GetField("ExecuteTag", Static)!.GetValue(null) + "|" + GetField(host.Net, "_cachedHostRunExecutePayload")], null, 1);
        Use(client);
        object?[] consume = { 100, null, null };
        if ((bool)Call(Coordinator, "TryConsumeRemoteLaunch", consume)!)
        { Call(Coordinator, "MarkLocalLoading", 1, "offline_fixture_load"); Call(Coordinator, "MarkLocalPlaying", "PrisonStart"); }

        Frame(client);
        var request = Await(() => Drain(client, "101"), "CSFJGET|");
        Receive(host, request.Where(l => l.StartsWith("CSFJ", StringComparison.Ordinal)).ToArray(), host.Connection, 2);
        var world = Await(() => Drain(host, "202"), "CSFJMOBPART|");
        Check(world.Any(l => l.Contains("\"LevelCounter\":" + walked)) == !off, tag + "the header names the host's counter" + (off ? " only with the switch on" : ""));
        Receive(client, world, null, 1);
        Frame(client);
        Check(Gotos.SequenceEqual(new[] { RootLevel }), tag + "joiner is routed to the host's floor");
        Load(client, RootLevel, null);
        string Seeds(Peer peer) => string.Join(",", peer.Seeds.Select(s => s.Level + "=" + s.Seed + "@" + s.Counter));
        if (off)
        {
            Check(client.Game.data.uniq == 3 && Lines.Matching("Aligned the level counter").Length == 0,
                tag + "COOP_SYNC_DISABLE_ROUTE_GENERATED_GRAPH keeps the joiner's own count [" + Seeds(client) + "]");
            return;
        }
        Check(escaped == null && client.Seeds.Count == 2 && client.Seeds.SequenceEqual(host.Seeds),
            tag + "same floor and same rift on both seats: host [" + Seeds(host) + "] joiner [" + Seeds(client) + "]");
        Check(Lines.Matching("Pinned eager route seed").Length == 0 && Lines.Matching("Aligned the level counter").Length == (walked == 1 ? 0 : 1),
            tag + "the counter is written once, and only if it differs");

        // The next floor is an ordinary load on both seats.
        const string next = "Bridge";
        Load(host, next, null);
        Drain(host, "202");
        Receive(client, [.. Pairs(next), .. Pairs(ChildLevel)], null, 1);
        Load(client, next, null);
        Check(escaped == null && client.Seeds.Count == 4 && client.Seeds.SequenceEqual(host.Seeds) && client.Game.data.uniq == host.Game.data.uniq,
            tag + "same next floor on both seats: host [" + Seeds(host) + "] joiner [" + Seeds(client) + "] escaped=" + escaped?.Message);
        Check(worldExits == 0 && !Lines.Has("Aborting incomplete world join") && !Lines.Has("Rejecting world join"), tag + "no abort");
    }

    // Scenario: the host walked `walked` main levels before the route root (PrisonStart, PrisonCourtyard, ...); the joiner
    // walked only its own PrisonStart. Each loadMainLevel and genSecretLevel takes one id from GameData.uniq.
    public static int Run(bool steam, string scenario, int walked)
    {
        var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(Lines).CreateLogger();
        var tag = (steam ? "Steam" : "TCP") + " " + scenario + ": ";
        try
        {
            log = logger;
            Install(logger);
            Reset();
            Call(Coordinator, "Initialize", logger);

            if (scenario is "Checkpoint" or "WarmCheckpoint")
            {
                CheckpointActivation(steam,scenario == "WarmCheckpoint");
                return failed;
            }
            if (scenario is "MainMap" or "MainMapOff" or "RiftCounter") { LevelCounterJoin(steam, walked, tag, scenario == "RiftCounter", scenario == "MainMapOff"); return failed; }
            // ---- the host's run, in game order ----
            var host = NewPeer("host", host: true, steam, walked);
            Use(host);
            // M2 BETA1 B1: m2-sl5 added the required coopDifficulty and coopMode after saveSlot (Normal = 2, Ordinary = 0).
            var descriptor = Call(Coordinator, "CreateOrReuseHostDescriptor", RunSeed, 1, "dc.LaunchMode+NewGame", "PrisonStart", null, 0, 0, 0UL, 0, 2, 0, 0, 0, 0, null, null, 0UL, null)!;
            var execute = Call(Coordinator, "MarkHostExecute", descriptor)!;
            CallOn(host.Net, "SendRunLaunchCommit", descriptor, false);    // cached for a later joiner's connect replay
            CallOn(host.Net, "SendRunLaunchExecute", execute, false);
            Call(Coordinator, "MarkLocalLoading", 1, "offline_fixture_load");
            Call(Coordinator, "MarkLocalPlaying", "PrisonStart");
            int hostRootCounter = host.Game.data.uniq;
            Load(host, RootLevel, null);
            var hostRoot = host.Game.curLevel;
            Rebuild(host, hostRoot);
            Frame(host);                                                     // TickNativeRoutes: the route root and its graph pair
            var hostChild = Get<LevelMap>(hostRoot, "secretChild");
            var hostPortal = Get<dc.en.inter.Portal>(hostRoot, "portal");
            Use(host);
            portalHook(NativePortalActivate, hostPortal, host.Hero, false);   // the host enters the Challenge rift
            Rebuild(host, host.Game.curLevel);
            Frame(host);                                                     // TickNativeRoutes: the committed Portal edge
            var hostSeeds = string.Join(",", host.Seeds.Select(s => s.Level + "=" + s.Seed + "@" + s.Counter));
            Check(escaped == null && host.Seeds.Count == 2 && host.Seeds[0].Counter == hostRootCounter && host.Seeds[1].Counter == hostRootCounter + 1 &&
                  hostChild.seed == RunSeed + hostRootCounter + 1 && host.Hero._level.map == hostChild,
                tag + "host generated " + RootLevel + " and its " + ChildLevel + " child through the production adapters in bytecode order and stands in the rift [" + hostSeeds + "]");

            // ---- the joiner connects mid-run ----
            var client = NewPeer("joiner", host: false, steam, 1);          // its own PrisonStart took id 0
            var clientRoot0 = NewLevel(client.Game, Blank<LevelMap>(), secret: false);
            clientRoot0.map.id = Text("PrisonStart"); clientRoot0.map.seed = RunSeed; client.Game.curLevel = clientRoot0; client.Hero._level = clientRoot0;
            var id = Connect(host, client);
            var connection = host.Connection!;
            var codec = Mod.GetType("DeadCellsMultiplayerMod.RunLaunchWireCodec", true)!;
            var launch = new[] { codec.GetField("CommitTag", Static)!.GetValue(null) + "|" + GetField(host.Net, "_cachedHostRunCommitPayload"),
                                 codec.GetField("ExecuteTag", Static)!.GetValue(null) + "|" + GetField(host.Net, "_cachedHostRunExecutePayload") };
            Receive(client, launch, null, 1);
            Use(client);
            object?[] consume = { 100, null, null };
            bool launched = (bool)Call(Coordinator, "TryConsumeRemoteLaunch", consume)!;
            // The joiner's native new game (its own PrisonStart) and hero: their managed coordinator entry points.
            if (launched) { Call(Coordinator, "MarkLocalLoading", 1, "offline_fixture_load"); Call(Coordinator, "MarkLocalPlaying", "PrisonStart"); }
            Check(client.Net.id == 2 && id[0].StartsWith("ID|2|CSFJOIN1|", StringComparison.Ordinal) && launched && Lines.Has("Explicit late-join context armed"),
                tag + "joiner accepted the host's stamped late-join context (ID|2|CSFJOIN1) and its run commit");

            // ---- the joiner asks for the world; the host captures and sends it ----
            Frame(client);
            var request = Await(() => Drain(client, "101"), "CSFJGET|");
            Receive(host, request.Where(l => l.StartsWith("CSFJ", StringComparison.Ordinal)).ToArray(), connection, 2);
            var world = Await(() => Drain(host, "202"), "CSFJMOBPART|");
            // These rows check the eager child's own pin, which has to work without the host's level counter too.
            world = world.Select(l => System.Text.RegularExpressions.Regex.Replace(l, ",\"LevelCounter\":-?\\d+", "")).ToArray();
            Receive(client, world, null, 1);
            var graphText = string.Concat(world.Where(l => l.StartsWith("CSFJGRAPHPART|", StringComparison.Ordinal))
                .Select(l => Encoding.UTF8.GetString(Convert.FromBase64String((string)Newtonsoft.Json.Linq.JObject.Parse(l.Split('|', 4)[3])["data"]!))));
            var bundle = Newtonsoft.Json.Linq.JObject.Parse(graphText);
            var carried = (int)(double)bundle["Graphs"]![1]!["Map"]!["Seed"]!;
            Check(carried == hostChild.seed && (int)(double)bundle["Graphs"]![0]!["Map"]!["Seed"]! == hostRoot.map.seed && (string)bundle["Steps"]![0]!["Kind"]! == "Portal",
                tag + "host's captured route bundle carries its native child seed " + carried + " (root " + (int)(double)bundle["Graphs"]![0]!["Map"]!["Seed"]! + ", " + world.Length + " world lines)");

            // ---- the joiner routes the late join and loads the route root ----
            Frame(client);
            Check(Gotos.SequenceEqual(new[] { RootLevel }) && Lines.Has("Routing late join to " + RootLevel), tag + "joiner routed the late join to " + RootLevel + " (LevelTransition.goto)");
            int clientRootCounter = client.Game.data.uniq;
            Load(client, RootLevel, null);                                   // the transition's native load
            var clientRoot = client.Game.curLevel;
            var clientChild = Get<LevelMap>(clientRoot, "secretChild");
            var joins = Csf.GetField("WorldJoins", Static)!.GetValue(null)!;
            object?[] lookup = { client.Net, null };
            joins.GetType().GetMethod("TryGetValue")!.Invoke(joins, lookup);
            var state = lookup[1]!;
            var slots = string.Join(",", ((IEnumerable)GetField(state, "RouteAppliedSlots")!).Cast<int>().OrderBy(i => i));
            var queue = (IDictionary)StaticField(Pump, "_criticalCoalescedActions")!;
            bool queued = queue.Contains(AbortKey);
            var clientSeeds = string.Join(",", client.Seeds.Select(s => s.Level + "=" + s.Seed + "@" + s.Counter));
            Console.WriteLine("  " + tag + "host [" + hostSeeds + "] joiner [" + clientSeeds + "] imports=[" + string.Join(",", Imports) + "] appliedSlots=[" + slots +
                "] queued=[" + string.Join(",", queue.Keys.Cast<string>()) + "] escaped=" + (escaped == null ? "none" : escaped.GetType().Name + ": " + escaped.Message) +
                " counter host=" + host.Game.data.uniq + " joiner=" + client.Game.data.uniq);
            foreach (var line in Lines.Lines.Where(l => l.Contains("eager", StringComparison.OrdinalIgnoreCase) || l.Contains("Aborting", StringComparison.Ordinal) ||
                         l.Contains("Routing late join", StringComparison.Ordinal) || l.Contains("DESYNC", StringComparison.Ordinal) || l.Contains("Rejecting", StringComparison.Ordinal)))
                Console.WriteLine("    log " + line);

            Check(escaped == null && client.Seeds.Count == 2 && client.Seeds[0].Level == RootLevel && client.Seeds[0].Seed == hostRoot.map.seed &&
                  client.Seeds[0].Counter == clientRootCounter && Imports.Take(1).SequenceEqual(new[] { RootLevel }),
                tag + "joiner loaded the root with the host's forced seed " + hostRoot.map.seed + " and its own counter " + clientRootCounter);
            Check(Lines.Has("Scoped eager route graph source=" + RootLevel + " slot=1 level=" + ChildLevel), tag + "joiner scoped the committed " + ChildLevel + " child inside the root load");
            Check(clientChild != null && clientChild.seed == hostChild.seed,
                tag + "joiner's native genSecretLevel built the " + ChildLevel + " with the host's seed (joiner " + clientChild?.seed + ", host " + hostChild.seed + ")");
            Check(slots == "0,1" && Lines.Has("Eager route graph applied slot=1 level=" + ChildLevel) && !queued && worldExits == 0 && !Lines.Has("Aborting incomplete world join"),
                tag + "late join continues: the eager child is verified and applied, no abort is queued");
            Check(client.Game.data.uniq == host.Game.data.uniq,
                tag + "joiner's generator counter continues from the host's value (joiner " + client.Game.data.uniq + ", host " + host.Game.data.uniq + ")");
            var pinned = Lines.Matching("Pinned eager route seed");
            if (scenario == "Matching")
                Check(pinned.Length == 0 && client.Seeds[1].Counter == clientRootCounter + 1, tag + "a joiner whose counter already matches is not written (native ids " + clientRootCounter + "," + client.Seeds[1].Counter + ")");
            else
                Check(pinned.Length == 1 && pinned[0].Contains("seed=" + hostChild.seed, StringComparison.Ordinal), tag + "the counter is pinned once for the committed child (" + string.Join(" ", pinned) + ")");
            if (queued)
            {
                var exit = (Action)queue[AbortKey]!; queue.Remove(AbortKey); exit();
                Console.WriteLine("  " + tag + "queued exit ran: exits=" + worldExits + " hud=[" + string.Join(" / ", HudMessages) + "]" +
                    (HudMessages.Contains(Failed) ? " (\"Level failed to synchronize\")" : ""));
                Check(false, tag + "joiner follows the committed portal into the host's rift: not reached, the join was retired");
            }
            else
            {
            // ---- the same join on its next frames: the committed portal, the rift, the world target and the host's approval ----
            // Each step below compares the child's identity with the host's again (portal destination, entered map, identity token).
            var lever = Get<dc.en.inter.SecretLever>(clientRoot, "lever");
            Frame(client);                                                   // TickClientRoute: the unique committed portal boundary
            Check(reveals == 1 && lever.isUsed && GetField(state, "RoutePortal") != null && !queue.Contains(AbortKey),
                tag + "joiner matched the committed portal boundary (destination " + ChildLevel + " seed " + clientChild!.seed + ") and revealed it with its SecretLever");
            Frame(client);                                                   // the revealed portal is activated (Portal.onActivate)
            var rift = client.Hero._level;
            Check(rift.map == clientChild && rift.isSecret, tag + "joiner entered its " + ChildLevel + " through the native portal activation");
            Rebuild(client, rift);                                           // the game's registry rebuild for the joiner's new level
            Frame(client);                                                   // TickClientRoute: the committed child entered; manifest at the target
            Check((bool)GetField(state, "GraphApplied")! && (int)GetField(state, "RouteCursor")! == 1 && (bool)GetField(state, "ManifestApplied")! && !queue.Contains(AbortKey),
                tag + "joiner completed the route and applied the world manifest at the host's target (identity token " + Call(Mobs, "ComputeLevelIdentityToken", rift) + ")");
            Thread.Sleep(1100);                                              // world requests repeat at most once per second
            Frame(client);
            var ready = Await(() => Drain(client, "101"), "CSFJREADY|");
            Receive(host, ready.Where(l => l.StartsWith("CSFJ", StringComparison.Ordinal)).ToArray(), connection, 2);
            var accept = Await(() => Drain(host, "202"), "CSFJACCEPT|");
            Receive(client, accept, null, 1);
            Check((bool)GetField(state, "Accepted")! && !queue.Contains(AbortKey) && !Lines.Has("Aborting incomplete world join") && !Lines.Has("Rejecting world join"),
                tag + "host accepted the joiner's readiness in its rift (CSFJREADY -> CSFJACCEPT) and the late join continues to its spawn");
            }
        }
        catch (Exception error)
        {
            Check(false, tag + "fixture error " + error);
            foreach (var line in Lines.Lines.Where(l => !l.Contains("[MobSync", StringComparison.Ordinal)).TakeLast(40)) Console.WriteLine("    log " + line);
        }
        finally
        {
            FieldOf(Lobby, "<NetRef>k__BackingField").SetValue(null, null);
            FieldOf(Entry, "_net").SetValue(null, null);
            logger.Dispose();
        }
        Console.WriteLine("challenge seed join " + tag + passed + " passed, " + failed + " failed");
        return failed;
    }

    // ---- the pinned bytecode the native bodies above follow ----
    static IEnumerable<HlObjField> Fields(HlTypeWithObj type) =>
        (type.Obj.Super?.Value is HlTypeWithObj parent ? Fields(parent) : Enumerable.Empty<HlObjField>()).Concat(type.Obj.Fields);
    public static int BytecodePin(string hlboot)
    {
        var binary = File.ReadAllBytes(hlboot);
        var sha = Convert.ToHexString(SHA256.HashData(binary));
        var pinned = (string)Mod.GetType("TwinCells.Startup.EnvironmentPins", true)!.GetField("HlbootSha256", Static)!.GetValue(null)!;
        Check(sha == pinned, "bytecode: hlboot.dat is the pinned game code (" + sha.Substring(0, 16) + ")");
        var code = HlCode.FromBytes(binary);
        var types = code.Types.OfType<HlTypeWithObj>().GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.First());
        int Find(string type, string method) => types[type].Obj.Protos.Single(p => p.Name == method).FIndex;
        int field(string type, string name) => Fields(types[type]).Select((f, i) => (f, i)).Single(x => x.f.Name == name).i;
        var getUniqId = Find("pr.Game", "getUniqId"); var gen = Find("pr.Game", "genSecretLevel"); var load = Find("pr.Game", "loadMainLevel");
        var generate = Find("level.LevelGen", "generate"); var secretExit = Find("pr.Level", "generateSecretExit");
        int data = field("pr.Game", "data"), uniq = field("tool.GameData", "uniq"), gameSeed = field("tool.GameData", "gameSeed");
        (HlOpcodeKind Kind, int[] P)[] Ops(int id) => code.GetFunctionById(id).Opcodes.Select(o => (o.Kind, o.Parameters.ToArray())).ToArray();
        var u = Ops(getUniqId);
        Check(u.Length == 7 && u[0].Kind == HlOpcodeKind.GetThis && u[0].P[1] == data && u[2].Kind == HlOpcodeKind.Field && u[2].P[2] == uniq &&
              u[3].Kind == HlOpcodeKind.Mov && u[3].P[0] == u[6].P[0] && u[3].P[1] == u[2].P[0] && u[4].Kind == HlOpcodeKind.Incr && u[4].P[0] == u[2].P[0] &&
              u[5].Kind == HlOpcodeKind.SetField && u[5].P[1] == uniq && u[5].P[2] == u[2].P[0] && u[6].Kind == HlOpcodeKind.Ret,
            "bytecode: Game.getUniqId #" + getUniqId + " returns GameData.uniq and stores uniq+1");
        // seed = data.gameSeed + getUniqId() (Field, Call1, Add), then the LevelGen.generate call whose seed argument (the
        // third after the call's destination, function and count: this, user, seed) is that sum. Returns the ops in between.
        (HlOpcodeKind Kind, int[] P)[]? SeedThen(int fn, out int callIndex, out int sum, out int addIndex)
        {
            var o = Ops(fn); callIndex = -1; sum = -1; addIndex = -1;
            for (int i = 0; i + 2 < o.Length; i++)
                if (o[i].Kind == HlOpcodeKind.Field && o[i].P[2] == gameSeed && o[i + 1].Kind == HlOpcodeKind.Call1 && o[i + 1].P[1] == getUniqId &&
                    o[i + 2].Kind == HlOpcodeKind.Add && o[i + 2].P[1] == o[i].P[0] && o[i + 2].P[2] == o[i + 1].P[0])
                {
                    sum = o[i + 2].P[0]; addIndex = i + 2;
                    for (int j = i + 3; j < o.Length; j++)
                        if (o[j].Kind == HlOpcodeKind.CallN && o[j].P[1] == generate && o[j].P.Skip(3).ElementAt(2) == sum)
                        { callIndex = j; return o.Skip(i + 3).Take(j - i - 3).ToArray(); }
                }
            return null;
        }
        var genBetween = SeedThen(gen, out var genCall, out var genSum, out _);
        Check(genBetween != null && !genBetween.Any(o => o.P.Length > 0 && o.P[0] == genSum),
            "bytecode: Game.genSecretLevel #" + gen + " passes data.gameSeed + getUniqId() unchanged as LevelGen.generate's seed (op " + genCall + ")");
        var loadBetween = SeedThen(load, out var loadCall, out var loadSum, out _);
        Check(loadBetween != null && loadBetween.Any(o => o.Kind == HlOpcodeKind.JNull) && loadBetween.Any(o => o.Kind == HlOpcodeKind.Mov && o.P[0] == loadSum),
            "bytecode: Game.loadMainLevel #" + load + " takes an id before a forced seed replaces the sum (op " + loadCall + ")");
        var callers = code.Functions.Where(f => f.Opcodes.Any(o => o.Kind == HlOpcodeKind.Call1 && o.Parameters.ToArray() is var p && p.Length > 1 && p[1] == getUniqId))
            .Select(f => f.FunctionIndex).OrderBy(i => i).ToArray();
        Check(callers.SequenceEqual(new[] { gen, load }.OrderBy(i => i)), "bytecode: only genSecretLevel and loadMainLevel take ids (callers " + string.Join(",", callers) + ")");
        var exits = code.GetFunctionById(secretExit).Opcodes.Count(o => o.Kind == HlOpcodeKind.Call3 && o.Parameters.ToArray()[1] == gen);
        Check(exits == 1, "bytecode: Level.generateSecretExit #" + secretExit + " calls genSecretLevel per room secret item");
        Console.WriteLine("challenge seed bytecode: " + passed + " passed, " + failed + " failed");
        return failed;
    }
}
