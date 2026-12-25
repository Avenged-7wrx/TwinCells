using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using dc.haxe.ds;
using dc.hl.types;
using dc.level;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using TwinCells.Restart;
using Door = Hashlink.Virtuals.virtual_contentClue_dest_doorId_id_;
using Graph = DeadCellsMultiplayerMod.GameDataSync.LevelGraphSync;
using Node = DeadCellsMultiplayerMod.GameDataSync.LevelGraphNodeSync;
using Edge = DeadCellsMultiplayerMod.GameDataSync.LevelGraphZLinkSync;
using Rand = dc.libs.Rand;
using RoomGenData = Hashlink.Virtuals.virtual_altarItemGroup_brLegendaryMultiTreasure_broken_cells_doorCost_doorCurse_flaskRefill_forcePauseTimer_forcedMerchantType_isCliffPath_itemInWall_itemLevelBonus_killsMultiTreasure_locked_maxPerks_mins_noHealingShop_shouldBeFlipped_specificBiome_subTeleportTo_timedMultiTreasure_zDoorLock_zDoorType_;
using Type = System.Type;

// Use the real mod, real GameProxy signatures and real Harmony parameter binding.
// Only the VM heap, native room operations and the final UI/teardown are replaced.
public static partial class CastleGraphFixture
{
    const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly Harmony Hooks = new("TwinCells.Offline.Castle");
    static readonly ConditionalWeakTable<object, Dictionary<string, object>> Fields = new();
    static readonly ConditionalWeakTable<ArrayObj, List<object>> Items = new();
    static readonly ConditionalWeakTable<StringMap, Dictionary<string, object>> Maps = new();
    static readonly MethodInfo Postfix = typeof(CoopSyncFixes).GetMethod("RestoreGraphLinkIds", All);
    static readonly List<string> DoorLogs = new();
    static readonly List<string> GraphLogs = new();
    static readonly List<string> LoadLogs = new();
    static readonly List<(RoomNode Room, ArrayObj Old)> Written = new();
    static int sequence, nearDirections, writes, exits, passed, failed;
    static string fault;
    static Action queuedExit;
    static ILogger logger;

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static void Check(bool yes, string message) { if (!yes) throw new InvalidOperationException(message); }
    static void Set(object o, string key, object value) => Fields.GetOrCreateValue(o)[key] = value;
    static T Get<T>(object o, string key) =>
        Fields.GetOrCreateValue(o).TryGetValue(key, out var value) && value != null ? (T)value : default;
    // Proxy field accesses stand in for HashLink boundary crossings; watched objects are counted separately.
    static int proxyCalls, watchedReads;
    static HashSet<object> watched;
    static bool Read<T>(object __instance, MethodBase __originalMethod, ref T __result)
    {
        proxyCalls++;
        if (watched != null && watched.Contains(__instance)) watchedReads++;
        __result = Get<T>(__instance, __originalMethod.Name.Substring(4));
        return false;
    }
    static bool Write<T>(object __instance, MethodBase __originalMethod, T __0)
    {
        proxyCalls++;
        var key = __originalMethod.Name.Substring(4);
        if (__instance is Rand && fault == "RNG setter" && __0 is double seed && seed == 770047897)
        {
            Set(__instance, key, __0);
            throw new InvalidOperationException("RNG setter wrote then threw");
        }
        if (__instance is RoomNode room && key == "zLinks")
        {
            writes++;
            Written.Add((room, Get<ArrayObj>(room, key)));
            if (fault == "silent setter" && writes == 2) return false;
            Set(room, key, __0);
            if (fault == "throwing setter" && writes == 2) throw new InvalidOperationException("proxy wrote then threw");
            return false;
        }
        Set(__instance, key, __0);
        return false;
    }
    static void Properties(Type type, string names)
    {
        foreach (var name in names.Split(' '))
        {
            var property = type.GetProperty(name, All) ?? throw new Exception(type + "." + name);
            foreach (var method in property.GetAccessors(true))
            {
                var handler = typeof(CastleGraphFixture).GetMethod(method == property.GetMethod ? nameof(Read) : nameof(Write), All);
                Hooks.Patch(method, new HarmonyMethod(handler.MakeGenericMethod(property.PropertyType)));
            }
        }
    }
    static void Stub(MethodBase method, string handler)
    {
        try { Hooks.Patch(AccessTools.GetDeclaredMember(method), new HarmonyMethod(typeof(CastleGraphFixture), handler)); }
        catch (Exception ex) { throw new Exception($"Fixture binding {method?.DeclaringType}.{method?.Name} to {handler}", ex); }
    }
    static void Stub(Type type, string name, string handler) => Stub(type.GetMethod(name, All), handler);
    static bool Skip() => false;
    static bool Text(string __0, ref dc.String __result)
    {
        __result = Blank<dc.String>(); Set(__result, "text", __0); return false;
    }
    static bool Show(object __instance, ref string __result) { __result = Get<string>(__instance, "text"); return false; }
    static bool Pointer(object __instance, ref IntPtr __result)
    { if (__instance is dc.libs.heaps.slib.AnimManager) animationReads++; __result = (IntPtr)RuntimeHelpers.GetHashCode(__instance); return false; }
    static ArrayObj VmList()
    {
        var list = Blank<ArrayObj>();
        Items.Add(list, new());
        return list;
    }
    static List<object> Backing(ArrayObj array) => Items.TryGetValue(array, out var items) ? items :
        throw new InvalidOperationException("ArrayObj has no VM backing (#52:2)");
    static bool DynamicArray(ref ArrayDyn __result)
    { dynamicArrays++; __result = Blank<ArrayDyn>(); __result.array = VmList(); return false; }
    static bool Push(ArrayObj __instance, object __0, ref int __result)
    {
        var list = Backing(__instance);
        list.Add(__0); __result = __instance.length = list.Count; return false;
    }
    static bool At(ArrayObj __instance, int __0, ref object __result)
    { __result = Backing(__instance)[__0]; return false; }
    static bool Put(StringMap __instance, dc.String __0, object __1)
    { Maps.GetOrCreateValue(__instance)[__0.ToString()] = __1; return false; }
    static bool Lookup(StringMap __instance, dc.String __0, ref object __result)
    { Maps.GetOrCreateValue(__instance).TryGetValue(__0.ToString(), out __result); return false; }
    static bool RoomCtor(RoomNode __instance, LevelStruct __2)
    {
        Set(__instance, "struct", __2);
        foreach (var name in new[] { "children", "zChildren", "zLinks", "npcs" }) Set(__instance, name, VmList());
        return false;
    }
    static bool Parent(RoomNode __instance, RoomNode __0, ref RoomNode __result)
    { Set(__instance, "parent", __0); __result = __0; return false; }
    static bool ZRoot(RoomNode __instance, bool __0, ref bool __result)
    { Set(__instance, "isZRoot", __0); __result = __0; return false; }
    static bool TimedDoor(ZDoorType.Timed __instance, double __0)
    { Set(__instance, "timedDoorSeconds", __0); return false; }
    static bool TimedDoorSeconds(ZDoorType.Timed __instance, ref double __result)
    { __result = Get<double>(__instance, "timedDoorSeconds"); return false; }
    static bool Template(RoomNode __instance, dc.String __0, ref RoomNode __result)
    {
        var template = Blank<virtual_active_flags_group_id_type_>();
        template.id = __0; Set(__instance, "forcedTemplate", template); __result = __instance; return false;
    }
    static bool AddChild(RoomNode __instance, RoomNode __0, ZDoorContentClue __1, ref RoomNode __result)
    {
        var id = __instance.@struct.zLinkId++;
        Set(__0, "parent", __instance); Set(__0, "isZRoot", true);
        var to = __0;
        if (fault == "stale destination") { to = Blank<RoomNode>(); to.uid = __0.uid; }
        var forward = new Door { id = id, dest = to, contentClue = __1 };
        __instance.zLinks.pushDyn(fault == "unreadable entry" ? (object)"broken" : forward);
        __0.zLinks.pushDyn(new Door { id = id, dest = __instance, contentClue = __1 });
        nearDirections += 2; __result = __0; return false;
    }
    sealed class Sink : ILogEventSink
    {
        public void Emit(LogEvent e)
        {
            if (e.MessageTemplate.Text.Contains("Z-links level=")) DoorLogs.Add(e.RenderMessage());
            if (e.MessageTemplate.Text.Contains("[LoadSyncGraph]")) GraphLogs.Add(e.RenderMessage());
            if (e.MessageTemplate.Text.Contains("[LoadSync] role=")) LoadLogs.Add(e.RenderMessage());
        }
    }
    static bool Logger(ref ILogger __result) { __result = logger; return false; }
    static bool Client(ref NetRole __result) { __result = NetRole.Client; return false; }
    static bool Queue(string __0, Action __1)
    { if (__0 == "game:abort-world-desync") queuedExit = __1; return false; }
    static bool Exit() { exits++; return false; }
    static bool Localize(string __0, ref string __result) { __result = __0; return false; }
    static void Install()
    {
        logger = new LoggerConfiguration().WriteTo.Sink(new Sink()).CreateLogger();
        typeof(GameDataSync).GetField("_log", All).SetValue(null, logger);
        Properties(typeof(LevelStruct), "nodes all zLinkId");
        Properties(typeof(RoomNode), "uid rType group id flags childPriority x y spawnDistance fillerWeight exitLevel exitName exitColor parent isZRoot parentLinkConstraint children zChildren zLinks subTeleportTo genData forcedTemplate struct npcs");
        Stub(typeof(RoomGenData).GetConstructor(Type.EmptyTypes), nameof(Skip));
        Properties(typeof(RoomGenData), string.Join(" ", typeof(RoomGenData).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(p => p.Name)));
        Stub(typeof(ZDoorType.Timed).GetProperty("Param0").GetMethod, nameof(TimedDoorSeconds));
        Stub(typeof(ZDoorType.Timed).GetConstructor(new[] { typeof(double) }), nameof(TimedDoor));
        Properties(typeof(virtual_active_flags_group_id_type_), "id");
        Properties(typeof(Door), "dest id doorId contentClue");
        Properties(typeof(ArrayBase), "length"); Properties(typeof(ArrayDyn), "array"); Properties(typeof(Rand), "seed");
        Stub(typeof(HaxeProxyBase), "get_HashlinkPointer", nameof(Pointer));
        Stub(typeof(HaxeProxyBase), "ToString", nameof(Show));
        Stub(typeof(StringUtils), "AsHaxeString", nameof(Text));
        Stub(typeof(ArrayUtils), "CreateDyn", nameof(DynamicArray));
        Stub(typeof(ArrayObj), "pushDyn", nameof(Push)); Stub(typeof(ArrayObj), "getDyn", nameof(At));
        Stub(typeof(StringMap).GetConstructors()[0], nameof(Skip));
        Stub(typeof(StringMap), "set", nameof(Put)); Stub(typeof(StringMap), "get", nameof(Lookup));
        Stub(typeof(RoomNode).GetConstructors()[0], nameof(RoomCtor));
        Stub(typeof(RoomNode).GetMethods(All).Single(m => m.Name == "set_parent" && m.ReturnType == typeof(RoomNode)), nameof(Parent));
        Stub(typeof(RoomNode).GetMethods(All).Single(m => m.Name == "set_isZRoot" && m.ReturnType == typeof(bool)), nameof(ZRoot));
        Stub(typeof(RoomNode), "addZChild", nameof(AddChild)); Stub(typeof(RoomNode), "forceTemplate", nameof(Template));
        Stub(typeof(Door).GetConstructors()[0], nameof(Skip));
        foreach (var clue in typeof(ZDoorContentClue).GetNestedTypes().Where(t => t.IsSubclassOf(typeof(ZDoorContentClue))))
            Stub(clue.GetConstructors()[0], nameof(Skip));
        foreach (var merchant in typeof(MerchantType).GetNestedTypes().Where(t => t.IsSubclassOf(typeof(MerchantType))))
            Stub(merchant.GetConstructor(Type.EmptyTypes), nameof(Skip));
        Stub(typeof(ModEntry).GetProperty("Logger", All).GetMethod, nameof(Logger));
        Stub(typeof(LobbySession), "get_CurrentRole", nameof(Client));
        Stub(typeof(MainThreadPump), "EnqueueCriticalMainThreadCoalesced", nameof(Queue));
        Stub(typeof(LobbySession), "HandleWorldExit", nameof(Exit));
        Stub(typeof(LobbySession), "Localize", nameof(Localize));
        Stub(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI), "PushSystemMessage", nameof(Skip));
        Hooks.Patch(typeof(GameDataSync).GetMethod("ApplyLevelGraph", All), postfix: new HarmonyMethod(Postfix));
    }

    static Graph Make(string level) => new() { LevelId = level, Seq = ++sequence, RootUid = "A", PostGraphRandSeed = 770047897 };
    static Node NodeAt(Graph g, string uid, string parent = null, bool zRoot = false)
    {
        int index = g.Nodes.Count;
        var node = new Node { Uid = uid, RType = "Room", ParentUid = parent, IsZRoot = zRoot,
            Id = 40 + index, Group = 1 + index, X = 5 * index, Y = -3 * index, Flags = 1 << (index % 4),
            SpawnDistance = index, FillerWeight = .5 + index, ChildPriority = 2 * index,
            ChildrenUids = new(), ZChildrenUids = new(), ZLinks = new() };
        if (parent != null)
        {
            var owner = g.Nodes.Single(n => n.Uid == parent);
            (zRoot ? owner.ZChildrenUids : owner.ChildrenUids).Add(uid);
        }
        g.Nodes.Add(node); return node;
    }
    static void Pair(Graph g, Node a, Node b, string forward = null, string reverse = null, int? clue = null)
    {
        int id = g.ZLinkId++;
        a.ZLinks.Add(new Edge { DestUid = b.Uid, Id = id, DoorId = forward, ContentClue = clue });
        b.ZLinks.Add(new Edge { DestUid = a.Uid, Id = id, DoorId = reverse });
    }
    static Graph Hallway(string level = "Castle", int count = 1, bool swap = false, bool parallel = false)
    {
        var g = Make(level);
        var root = NodeAt(g, "A");
        for (int i = 0; i < count; i++)
        {
            var other = NodeAt(g, "B" + i, "A");
            var start = swap ? other : root;
            var end = swap ? root : other;
            var near = NodeAt(g, "H" + i, start.Uid, true);
            var far = NodeAt(g, "F" + i, near.Uid);
            near.RType = far.RType = "Special";
            near.ForcedTemplateId = far.ForcedTemplateId = level == "PurpleGarden" ? null : "CastleZDoorRoom";
            far.SubTeleportUid = other.Uid;
            Pair(g, start, near);
            Pair(g, end, far, "entrance" + i, null, (int)ZDoorContentClue.Indexes.CKey);
            if (parallel)
            {
                Pair(g, end, far, null, "exit" + i);
                far.ZLinks[0].ContentClue = (int)ZDoorContentClue.Indexes.CExit;
                far.ZLinks.Reverse();
            }
        }
        if (swap) g.Nodes.Reverse();
        return g;
    }
    static LevelStruct Local(out RoomNode root)
    {
        var level = Blank<LevelStruct>();
        level.nodes = new StringMap(); level.all = VmList(); level.zLinkId = 91;
        root = Blank<RoomNode>(); root.uid = "local".AsHaxeString(); Set(root, "struct", level);
        level.nodes.set(root.uid, root); level.all.pushDyn(root);
        return level;
    }

    static void ProfileShiftedGenData()
    {
        Graph Profile(bool solved)
        {
            var g = Make("PurpleGarden");
            var start = NodeAt(g, "A");
            var bridge = NodeAt(g, "bridge", start.Uid);
            var lore = NodeAt(g, "lore", start.Uid);
            Node DoorAfter(Node owner)
            {
                const string name = "GenericZDoor";
                var uid = name;
                for (int suffix = 1; g.Nodes.Any(n => n.Uid == uid); suffix++) uid = name + suffix;
                var node = NodeAt(g, uid, owner.Uid);
                node.RType = name;
                return node;
            }
            // Model setUID's suffix loop and the optional pair before a later same-name room.
            if (!solved)
            {
                DoorAfter(bridge).GenData = new() { SpecificBiome = "PurpleGarden", ZDoorLock = false,
                    ForcePauseTimer = true, ShouldBeFlipped = false, GenSubTeleportTo = 0 };
                DoorAfter(bridge);
            }
            DoorAfter(lore).GenData = new() { SpecificBiome = "Lore", ZDoorLock = true };
            return g;
        }

        var client = Profile(solved: true);
        var host = Profile(solved: false);
        var target = Local(out _);
        var rng = Blank<Rand>();
        Check(GameDataSync.GraphImport.TryApply(target, client, rng, out _, out var reason), reason);
        var firstUid = "GenericZDoor".AsHaxeString();
        var local = (RoomNode)target.nodes.get(firstUid);
        local.genData = new RoomGenData { specificBiome = "Lore".AsHaxeString(), zDoorLock = true, cells = 7 };
        var localData = local.genData;
        Check(local.parent.uid.ToString() == "lore" && host.Nodes.Single(n => n.Uid == "GenericZDoor2").ParentUid == "lore",
            "profile fixture did not shift the common door's UID");
        Check(Bind(host, target, rng, out var root, out reason), reason);
        EqualLayout(host, target, root);
        var bridgeData = ((RoomNode)target.nodes.get(firstUid)).genData;
        var loreData = ((RoomNode)target.nodes.get("GenericZDoor2".AsHaxeString())).genData;
        Console.WriteLine($"GenData profile shift: same UID parent=lore -> bridge, imported biome={bridgeData?.specificBiome?.ToString() ?? "null"}, later UID=GenericZDoor2 biome={loreData?.specificBiome?.ToString() ?? "null"}");
        Check(bridgeData?.specificBiome?.ToString() == "PurpleGarden" && bridgeData.zDoorLock == false &&
            bridgeData.forcePauseTimer == true && bridgeData.shouldBeFlipped == false && bridgeData.subTeleportTo == 0 &&
            bridgeData.cells == null, "shifted UID used the other door's GenData");
        Check(loreData?.specificBiome?.ToString() == "Lore" && loreData.zDoorLock == true,
            "host GenData was lost at a UID absent on the client");
        Check(localData.specificBiome.ToString() == "Lore" && localData.cells == 7, "import mutated the original native data");
    }

    static void StableRoomGenData()
    {
        var host = Make("PrisonStart");
        var source = NodeAt(host, "A");
        var target = Local(out _);
        var rng = Blank<Rand>();
        Check(GameDataSync.GraphImport.TryApply(target, host, rng, out var local, out var reason), reason);
        var original = local.genData = new RoomGenData { cells = 7, zDoorLock = true, subTeleportTo = 4 };
        source.GenData = new() { ZDoorLock = false,
            ZDoorType = new() { RawIndex = (int)ZDoorType.Indexes.Timed, DoubleParam0 = 22.5 } };
        Check(Bind(host, target, rng, out var applied, out reason), reason);
        // The host sent no cells, so the room has none: the client never keeps its own GenData.
        Check(applied.genData.cells == null && applied.genData.zDoorLock == false && applied.genData.subTeleportTo == null &&
            applied.genData.zDoorType is ZDoorType.Timed { Param0: 22.5 }, "a client-only GenData field survived the host record");
        Check(original.cells == 7 && original.zDoorLock == true && original.subTeleportTo == 4, "host import mutated original data");
        source.GenData = null;
        host.Seq = ++sequence;
        var imported = applied.genData;
        Check(Bind(host, target, rng, out applied, out reason), reason);
        Check(!ReferenceEquals(applied.genData, imported) && applied.genData?.cells == null &&
            applied.genData?.zDoorLock == null && applied.genData?.zDoorType == null,
            "null host GenData retained a client-only lock, door type or cells");
    }

    static void GraphProbe()
    {
        var host = Make("Probe");
        var source = NodeAt(host, "A");
        source.Npcs = new();
        source.GenData = new() { ZDoorLock = false, ForcePauseTimer = true, GenSubTeleportTo = 0,
            ZDoorType = new() { RawIndex = (int)ZDoorType.Indexes.Timed, DoubleParam0 = 22.5 } };
        var target = Local(out _);
        var rng = Blank<Rand>();
        Check(GameDataSync.GraphImport.TryApply(target, host, rng, out var local, out var reason), reason);
        using var load = new GameDataSync.LevelGraphLoad(host.LevelId);
        Pin(host);
        Check(GameDataSync.TryWaitApplyRemoteLevelPair(host.LevelId, rng, 0, 0), "seed barrier did not claim the test graph");
        var newer = Make(host.LevelId);
        NodeAt(newer, "A");
        Pin(newer);
        rng.seed = host.PostGraphRandSeed.Value;
        void Expected(string result, string field)
        {
            var before = GraphLogs.Count;
            GameDataSync.TraceClaimedLevelGraph(host.LevelId, target, local, rng);
            Check(GraphLogs.Count == before + 1 && GraphLogs[^1].Contains($"seq={host.Seq} result=\"{result}\"") &&
                (field == null || GraphLogs[^1].Contains($"uid=\"A\" field=\"{field}\"")), "wrong claim or graph diagnostic: " + GraphLogs.LastOrDefault());
            Console.WriteLine(GraphLogs[^1]);
        }
        Expected("match", null);
        local.genData.zDoorType = new ZDoorType.Timed(21);
        Expected("different", "GenData.ZDoorType.DoubleParam0");
        local.genData.zDoorType = new ZDoorType.Timed(22.5);
        local.genData.zDoorLock = true;
        Expected("different", "GenData.ZDoorLock");
        local.genData.zDoorLock = false;
        rng.seed -= 1;
        Expected("different", "PostGraphRandSeed");
        Check(rng.seed == host.PostGraphRandSeed - 1, "probe changed the local RNG");
    }

    static void LoadProbeSpans()
    {
        var host = Blank<NetNode>();
        typeof(NetNode).GetField("_role", All).SetValue(host, NetRole.Host);
        var mod = Blank<ModEntry>();
        var loadType = typeof(ModEntry).GetNestedType("LevelLoad", All);
        var load = Activator.CreateInstance(loadType, All, null, new object[] { host, "exit", "Castle", 7L, 1000L, 0L }, null);
        void SetTick(string field, long tick) => loadType.GetField(field, All).SetValue(load, tick);
        SetTick("CineStart", 1050);
        SetTick("NativeStart", 1230);
        SetTick("FirstGraphEntry", 1410);
        SetTick("HostSaveMs", 92);
        SetTick("HostDisposeMs", 45);
        SetTick("GenEnd", 1550);
        SetTick("WorldEnd", 2000);
        typeof(ModEntry).GetField("_levelLoad", All).SetValue(mod, load);
        typeof(ModEntry).GetMethod("FinishLevelLoad", All).Invoke(mod, new[] { load, "control", (object)2100L });
        if (!ModEntry.TraceLevelLoads)
        {
            Check(LoadLogs.Count == 0, "load timing was logged with the probe disabled");
            return;
        }

        Check(LoadLogs.Count == 1 && LoadLogs[0].Contains("cineMs=180 hostPreGenMs=180 hostSaveMs=92 hostDisposeMs=45 layoutBuildMs=450 snapshotMs=null"),
            "incorrect spans for the observed host transition: " + LoadLogs.LastOrDefault());
        var instance = typeof(ModEntry).GetProperty("Instance", All);
        var previous = instance.GetValue(null);
        try
        {
            instance.SetValue(null, mod);
            ModEntry.RecordLevelSnapshot(ModEntry._net, "PurpleGarden", 11, Environment.TickCount64 - 28);
        }
        finally { instance.SetValue(null, previous); }
        Check(LoadLogs.Count == 2 && LoadLogs[1].Contains("role=\"client\" kind=\"snapshot\" level=\"PurpleGarden\" seq=11") &&
            !LoadLogs[1].Contains("snapshotMs=null"), "missing snapshot-only timing: " + LoadLogs.LastOrDefault());
        foreach (var line in LoadLogs) Console.WriteLine(line);
    }
    static void Pin(Graph g) => GameDataSync.PinWorldLevelPair(g.LevelId,
        new GameDataSync.RemoteLevelSeedSync { Seq = g.Seq, Seed = 13 }, g);
    static long Ack(string level) =>
        ((Dictionary<string,long>)typeof(GameDataSync).GetField("_lastAppliedLevelGraphSequenceByLevelId", All)
            .GetValue(null)).GetValueOrDefault(level);
    static bool Bind(Graph g, LevelStruct target, Rand rng, out RoomNode root, out string reason)
    { Pin(g); return GameDataSync.TryApplyRemoteLevelGraph(g.LevelId, target, rng, 0, out root, out reason); }
    static void EqualLayout(Graph host, LevelStruct target, RoomNode root)
    {
        RoomNode Room(string uid) => uid == null ? null : (RoomNode)target.nodes.get(uid.AsHaxeString());
        void Children(List<string> uids, ArrayObj actual) =>
            Check(actual.length == uids.Count && uids.Select((uid,i) => ReferenceEquals(actual.getDyn(i),Room(uid))).All(b => b), "child order");
        Check(ReferenceEquals(root, Room(host.RootUid)) && target.zLinkId == host.ZLinkId && target.all.length == host.Nodes.Count, "root, count or counter");
        for (int i = 0; i < host.Nodes.Count; ++i)
        {
            var src = host.Nodes[i];
            var n = Room(src.Uid);
            Check(ReferenceEquals(target.all.getDyn(i), n) && ReferenceEquals(n.parent, Room(src.ParentUid)) && n.isZRoot == src.IsZRoot &&
                ReferenceEquals(n.subTeleportTo, Room(src.SubTeleportUid)) && n.forcedTemplate?.id?.ToString() == src.ForcedTemplateId, "tree or template at " + src.Uid);
            Check(n.uid.ToString() == src.Uid && n.rType.ToString() == src.RType && n.group == src.Group && n.id == src.Id &&
                n.x == src.X && n.y == src.Y && n.flags == src.Flags && n.childPriority == src.ChildPriority &&
                n.spawnDistance == src.SpawnDistance && n.fillerWeight == src.FillerWeight, "host room layout at " + src.Uid);
            Children(src.ChildrenUids, n.children); Children(src.ZChildrenUids, n.zChildren);
            Check(n.zLinks.length == src.ZLinks.Count, "template door count at " + src.Uid);
            for (int j = 0; j < src.ZLinks.Count; ++j)
            {
                var hostDoor = src.ZLinks[j];
                var actual = (Door)n.zLinks.getDyn(j);
                Check(ReferenceEquals(actual.dest, Room(hostDoor.DestUid)) && actual.id == hostDoor.Id &&
                    actual.doorId?.ToString() == hostDoor.DoorId && actual.contentClue?.RawIndex == hostDoor.ContentClue,
                    $"ordinal {j}, marker/clue or traversal key {src.Uid}->{hostDoor.DestUid}#{hostDoor.Id}");
            }
        }
    }
    static void Valid(Graph g, bool repeat = false, bool equalSkip = false)
    {
        var target = Local(out _); var rng = Blank<Rand>();
        for (int i = 0; i < (repeat ? 2 : 1); ++i)
        {
            nearDirections = 0;
            Check(Bind(g, target, rng, out var root, out var reason), reason);
            EqualLayout(g, target, root);
            Check(nearDirections == 2 * g.Nodes.Count(n => n.IsZRoot && n.ParentUid != null), "tree fixture");
            Check(rng.seed == g.PostGraphRandSeed && Ack(g.LevelId) == g.Seq && !GameDataSync.HasPendingRemoteLevelGraph(g.LevelId), "RNG/ack/consume");
            if (equalSkip)
            {
                var previous = writes;
                var copy = Hallway();
                var before = DoorLogs.Count;
                for (int attempt = 0; attempt < 2; ++attempt)
                {
                    object[] args = Postfix.GetParameters().Length == 3 ? new object[] { target, copy, true } :
                        new object[] { target, copy, root, "", true };
                    Postfix.Invoke(null, args);
                    Check((bool)args[^1], "rejected equal graph");
                }
                Check(writes == previous && DoorLogs.Count == before + 1 && DoorLogs[^1].Contains("already equal"), "verified skip must log once and perform zero writes");
            }
        }
        Console.Write($"[tree directions={nearDirections}, host directions={g.Nodes.Sum(n => n.ZLinks.Count)}] ");
    }
    static void Invalid(Graph g, bool ordinaryExit = false)
    {
        var target = Local(out var local); var all = target.all; var map = target.nodes; var rng = Blank<Rand>(); rng.seed = 13;
        var ack = Ack(g.LevelId);
        int before = DoorLogs.Count;
        Check(!Bind(g, target, rng, out var root, out var reason), "accepted divergent graph");
        Check(root == null && ReferenceEquals(target.all, all) && ReferenceEquals(target.nodes, map) &&
            ReferenceEquals(target.all.getDyn(0), local) && target.zLinkId == 91, "original graph not restored");
        Check(rng.seed == 13 && Ack(g.LevelId) == ack && GameDataSync.HasPendingRemoteLevelGraph(g.LevelId), "rejected graph acknowledged/consumed or RNG advanced");
        Check(reason.Contains("source=") && reason.Contains("dest=") && reason.Contains("id=") && reason.Contains("actual=") && reason.Length < 1000, "missing or unbounded diagnostic: " + reason);
        if (fault.EndsWith("setter"))
            foreach (var change in Written.Take(2)) Check(ReferenceEquals(change.Room.zLinks, change.Old), "partial door publication");
        if (ordinaryExit)
        {
            var mod = Blank<ModEntry>();
            typeof(ModEntry).GetField("_netRole", All).SetValue(mod, NetRole.Client);
            var nativeInfo = typeof(ModEntry).GetMethod("Hook_LevelGen_generateGraph", All);
            var biome = RuntimeHelpers.GetUninitializedObject(nativeInfo.GetParameters()[3].ParameterType);
            Properties(biome.GetType(), "id"); Set(biome, "id", g.LevelId.AsHaxeString());
            Hook_LevelGen.orig_generateGraph generate = (_, _, _, _) => local;
            var returned = nativeInfo.Invoke(mod, new object[] { generate, null, null, biome, rng });
            Check(ReferenceEquals(returned, local) && queuedExit != null, "cached mismatch bypassed ordinary exit");
            // The guest walks into this level from a live one.
            LobbySession._inActualRun = true;
            queuedExit();
            Check(exits == 1, "ordinary session did not retire");
        }
        Check(DoorLogs.Count == before + 1, "expected one bounded door diagnostic");
    }
    static void Restart(bool reject)
    {
        var graph = Hallway(RestartWire.Level);
        if (reject) graph.Nodes[^1].ZLinks.Clear();
        var net = Blank<NetNode>();
        var machine = new RestartMachine<Graph>();
        typeof(NetNode).GetField("Restart", All).SetValue(net, machine);
        typeof(NetNode).GetField("RestartSync", All).SetValue(net, new object());
        typeof(NetNode).GetField("_restartPending", All).SetValue(net, 1);
        long now = Environment.TickCount64;
        foreach (var packet in new[] {
            new RestartPacket(RestartKind.Baseline, 1), new RestartPacket(RestartKind.Begin, 2),
            new RestartPacket(RestartKind.Seed, 2, Sequence:graph.Seq, Rng:13),
            new RestartPacket(RestartKind.Graph, 2, Sequence:graph.Seq, Payload:"fixture") })
            Check(machine.Receive(packet, graph, now) == RestartResult.Accepted, "restart ingress");
        Check(machine.TryClaim(now, 0, 0, true) && machine.StartLoading(2, now), "restart claim/load");
        var target = Local(out _); var all = target.all; var map = target.nodes; var rng = Blank<Rand>();
        var ack = Ack(graph.LevelId);
        Check(GameDataSync.HandleRestartSeed(net, graph.LevelId, rng) && rng.seed == 13, "restart seed");
        Check(GameDataSync.HandleRestartGraph(net, graph.LevelId, target, rng, out var root), "restart fell through");
        if (reject)
            Check(root == null && machine.Phase == RestartPhase.Failed && machine.Failure == "graph-application" &&
                !machine.GraphApplied && rng.seed == 13 && Ack(graph.LevelId) == ack &&
                ReferenceEquals(target.all, all) && ReferenceEquals(target.nodes, map) && target.zLinkId == 91,
                "restart failed to retire divergent graph or restore original state");
        else
        {
            EqualLayout(graph, target, root);
            Check(machine.GraphApplied && rng.seed == graph.PostGraphRandSeed && Ack(graph.LevelId) == graph.Seq, "restart receipt");
        }
    }
    static void Case(string name, Action run, string inject = "")
    {
        fault = inject; nearDirections = writes = 0; Written.Clear();
        try { run(); passed++; Console.WriteLine("PASS " + name); }
        catch (Exception ex) { failed++; Console.WriteLine("FAIL " + name + " -- " + ex.GetBaseException().Message); }
    }
    public static void Run(object host, object connection)
    {
        Install();
        ModEntry._net = (NetNode)connection;
        RunProfileCases((NetNode)host, ModEntry._net);
        RunTransitionCases(ModEntry._net);
        Case("Castle hallway", () => Valid(Hallway()));
        Case("Castle reversed ends and reversed node order", () => Valid(Hallway(swap:true)));
        Case("three hallways, ordered parallel doors with distinct IDs, repeat", () => Valid(Hallway(count:3, parallel:true), repeat:true));
        Case("PurpleGarden unsolved bridge", () => Valid(Hallway("PurpleGarden", swap:true)));
        Case("PurpleGarden solved and zero-link import", () => { var g = Make("PurpleGarden"); NodeAt(g,"A"); NodeAt(g,"bridge","A"); Valid(g); });
        Case("profile-gated doors shift GenericZDoor UID bindings", ProfileShiftedGenData);
        Case("stable room takes every GenData field from the host, including nulls and the timed door", StableRoomGenData);
        Case("native capture compares the claimed graph, nullable GenData, and post-graph RNG", GraphProbe);
        Case("load timing spans and snapshot-only receipt respect COOP_PROBE", LoadProbeSpans);
        Case("PrisonStart ordinary Z-child and SewerShort RunicZDoor", () => {
            foreach (var level in new[] { "PrisonStart", "SewerShort" }) {
                var g = Make(level); var a = NodeAt(g,"A"); var b = NodeAt(g,"B","A",true);
                Pair(g,a,b,level == "SewerShort" ? "RunicZDoor" : null); Valid(g);
            }
        });
        Case("verified equal skip, duplicate retry", () => Valid(Hallway(), equalSkip:true));
        Case("unreadable native entry reconstructed", () => Valid(Hallway()), "unreadable entry");
        Case("same UID in a stale destination object rebound", () => {
            var g = Make("SewerShort"); Pair(g, NodeAt(g,"A"), NodeAt(g,"B","A",true)); Valid(g);
        }, "stale destination");
        Case("missing destination UID", () => { var g = Hallway(); g.Nodes[0].ZLinks[0].DestUid = "absent"; Invalid(g); });
        Case("missing reciprocal", () => { var g = Hallway(); g.Nodes[^1].ZLinks.Clear(); Invalid(g); });
        Case("conflicting duplicate ID", () => { var g = Hallway(); g.Nodes[^1].ZLinks[0].Id = 0; Invalid(g); });
        Case("null serialized link", () => { var g = Hallway(); g.Nodes[^1].ZLinks.Add(null); Invalid(g); });
        Case("invalid content clue", () => { var g = Hallway(); g.Nodes[^1].ZLinks[0].ContentClue = 9999; Invalid(g); });
        Case("unresolved sub-teleport", () => { var g = Hallway(); g.Nodes[^1].SubTeleportUid = "absent"; Invalid(g); });
        Case("assignment throws after write", () => Invalid(Hallway()), "throwing setter");
        Case("silent setter detected by readback", () => Invalid(Hallway()), "silent setter");
        Case("retry retained payload after rollback", () => {
            var g = Hallway(); var target = Local(out _); var rng = Blank<Rand>();
            Check(!Bind(g, target, rng, out var first, out _) && first == null && GameDataSync.HasPendingRemoteLevelGraph(g.LevelId),
                "faulted bind did not retain the payload");
            fault = "";
            Check(GameDataSync.TryApplyRemoteLevelGraph(g.LevelId, target, rng, 0, out var recovered, out var reason), reason);
            EqualLayout(g, target, recovered);
            Check(Ack(g.LevelId) == g.Seq && rng.seed == g.PostGraphRandSeed && !GameDataSync.HasPendingRemoteLevelGraph(g.LevelId),
                "retry failed to commit the original pair");
        }, "throwing setter");
        Case("post-RNG failure rolls back graph and RNG", () => {
            var g = Hallway(); var target = Local(out _); var all = target.all; var map = target.nodes;
            var rng = Blank<Rand>(); rng.seed = 13; var ack = Ack(g.LevelId);
            Check(!Bind(g, target, rng, out var root, out _) && root == null && rng.seed == 13 &&
                Ack(g.LevelId) == ack && ReferenceEquals(target.all, all) && ReferenceEquals(target.nodes, map) &&
                target.zLinkId == 91, "partly committed graph or RNG");
        }, "RNG setter");
        Case("restart graph success restores RNG and acknowledges", () => Restart(false));
        Case("restart rejects malformed graph without RNG or acknowledgement", () => Restart(true));
        Case("cached mismatch reaches guarded world exit", () => { var g = Hallway(); g.Nodes[^1].ZLinks.Clear(); Invalid(g, true); });
        Console.WriteLine($"Castle graph replay passed={passed} failed={failed}");
        if (failed != 0) throw new Exception($"{failed} Castle graph regressions");
    }
}
