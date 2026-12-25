using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using dc.cine;
using dc.level;
using dc.libs;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using TwinCells.Loading;
using Graph = DeadCellsMultiplayerMod.GameDataSync.LevelGraphSync;
using LevelInfo = Hashlink.Virtuals.virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_;
using Node = DeadCellsMultiplayerMod.GameDataSync.LevelGraphNodeSync;
using RoomGenData = Hashlink.Virtuals.virtual_altarItemGroup_brLegendaryMultiTreasure_broken_cells_doorCost_doorCurse_flaskRefill_forcePauseTimer_forcedMerchantType_isCliffPath_itemInWall_itemLevelBonus_killsMultiTreasure_locked_maxPerks_mins_noHealingShop_shouldBeFlipped_specificBiome_subTeleportTo_timedMultiTreasure_zDoorLock_zDoorType_;

public static partial class CastleGraphFixture
{
    static string replayedJson;

    static RoomNode ProfileRoom(LevelStruct level, string uid) =>
        (RoomNode)level.nodes.get(uid.AsHaxeString());

    static (LevelStruct Level, RoomNode Root) BuildProfile(Graph model)
    {
        var level = Local(out _);
        Check(GameDataSync.GraphImport.TryApply(level, model, Blank<Rand>(), out var root, out var reason), reason);
        return (level, root);
    }

    static Graph ReplayHostGraph(NetNode host, NetNode client, string levelId,
        (LevelStruct Level, RoomNode Root) source, LevelStruct destination, out RoomNode root)
    {
        // Generate the real LGRAPH JSON in the host's replay cache. There are no
        // sockets or Steam clients in this process.
        var cache = (Dictionary<string, string>)typeof(NetNode)
            .GetField("_cachedHostLevelGraphsByLevelId", All).GetValue(host);
        cache.Clear();
        ((Dictionary<string, string>)typeof(NetNode)
            .GetField("_cachedHostLevelSeedsByLevelId", All).GetValue(host)).Clear();
        var rng = Blank<Rand>();
        rng.seed = 13;
        var field = typeof(GameDataSync).GetField("_nextLevelGraphSequence", All);
        field.SetValue(null, Math.Max((long)field.GetValue(null), sequence));
        host.SendLevelSeed(levelId, rng.seed);
        GameDataSync.SendLevelGraph(levelId, source.Root, source.Level, rng, host);
        Check(cache.TryGetValue(levelId, out var json), "host did not publish " + levelId);
        replayedJson = json;
        var transmitted = JsonSerializer.Deserialize<Graph>(json);
        sequence = (int)transmitted.Seq;
        GameDataSync.ReceiveLevelGraph(client, json);
        Check(GameDataSync.TryApplyRemoteLevelGraph(levelId, destination, rng, 0, out root, out var reason), reason);
        return transmitted;
    }

    static Node ProfileNode(Graph world, string type, Node parent, string name = null,
        int group = 1, bool zRoot = false)
    {
        // Relative UIDs after a common prefix, using the pinned setUID suffix loop.
        var stem = name ?? type;
        var uid = stem;
        for (int suffix = 1; world.Nodes.Any(n => n.Uid == uid); suffix++) uid = stem + suffix;
        var node = NodeAt(world, uid, parent.Uid, zRoot);
        node.RType = type;
        node.Group = group;
        if (zRoot) Pair(world, parent, node);
        return node;
    }

    static bool ProfileRune(ZDoorType.BossRune __instance, int __0)
    { Set(__instance, "rune", __0); return false; }

    static bool ProfileRuneValue(ZDoorType.BossRune __instance, ref int __result)
    { __result = Get<int>(__instance, "rune"); return false; }

    static void BridgeShopsAndRewards(NetNode host, NetNode client, bool hostSolved)
    {
        (Graph Model, LevelStruct Level, RoomNode Root, Node[] Common, Node[] Bridge) Build(bool solved)
        {
            var g = Make("PurpleGarden");
            var start = NodeAt(g, "A");
            var tower = ProfileNode(g, "Corridor", start, "towerBase");
            var sanctuary = ProfileNode(g, "Corridor", start, "lore");
            var side = ProfileNode(g, "Corridor", start, "food");
            var bridge = new List<Node>();
            if (!solved)
            {
                var near = ProfileNode(g, "GenericZDoor", start);
                var first = ProfileNode(g, "Combat", near, zRoot: true);
                var second = ProfileNode(g, "Combat", first);
                bridge.AddRange(new[] { near, first, second, ProfileNode(g, "GenericZDoor", second) });
            }

            var power = ProfileNode(g, "Shop", ProfileNode(g, "Combat", start), "powerShop");
            var weapon = ProfileNode(g, "Shop", ProfileNode(g, "Combat", tower));
            var food = ProfileNode(g, "Shop", ProfileNode(g, "Combat", side), "foodShop");
            var nearRune = ProfileNode(g, "GenericZDoor", start);
            var farRune = ProfileNode(g, "GenericZDoor", nearRune, zRoot: true);
            var lore = ProfileNode(g, "GenericZDoor", sanctuary);
            var timed = ProfileNode(g, "GenericZDoor_LR", ProfileNode(g, "Combat", farRune));
            var kills = ProfileNode(g, "GenericZDoor_LR", ProfileNode(g, "Combat", timed), zRoot: true);
            var timedReward = ProfileNode(g, "MultiTreasure", timed);
            var killsReward = ProfileNode(g, "MultiTreasure", kills);
            var native = BuildProfile(g);
            RoomNode Room(Node node) => ProfileRoom(native.Level, node.Uid);
            Room(power).genData = new RoomGenData { forcedMerchantType = Blank<MerchantType.Actives>() };
            Room(weapon).genData = new RoomGenData { forcedMerchantType = Blank<MerchantType.Weapons>() };
            Room(food).genData = new RoomGenData { forcedMerchantType = Blank<MerchantType.Heals>() };
            Room(nearRune).genData = new RoomGenData { zDoorType = new ZDoorType.BossRune(2), cells = 5 };
            Room(farRune).genData = new RoomGenData { zDoorType = new ZDoorType.BossRune(2), cells = 6 };
            Room(lore).genData = new RoomGenData { specificBiome = "Lore".AsHaxeString(), cells = 7 };
            Room(timed).genData = new RoomGenData { zDoorType = new ZDoorType.Timed(120) };
            Room(kills).genData = new RoomGenData { zDoorType = Blank<ZDoorType.PerfectKills>() };
            Room(timedReward).genData = new RoomGenData { timedMultiTreasure = true };
            Room(killsReward).genData = new RoomGenData { killsMultiTreasure = true };
            return (g, native.Level, native.Root,
                new[] { power, weapon, food, nearRune, farRune, lore, timedReward, killsReward }, bridge.ToArray());
        }

        var h = Build(hostSolved);
        var c = Build(!hostSolved);
        Check(h.Common[0].Uid == c.Common[0].Uid && h.Common[0].ParentUid != c.Common[0].ParentUid &&
            h.Common[3].Uid != c.Common[3].Uid, "fixture did not shift the native parent and door UIDs");
        var sent = ReplayHostGraph(host, client, h.Model.LevelId, (h.Level, h.Root), c.Level, out var root);
        EqualLayout(sent, c.Level, root);
        RoomGenData Data(int i) => ProfileRoom(c.Level, h.Common[i].Uid).genData;
        var powerType = Data(0)?.forcedMerchantType?.GetType().Name ?? "absent";
        var weaponType = Data(1)?.forcedMerchantType?.GetType().Name ?? "absent";
        var foodType = Data(2)?.forcedMerchantType?.GetType().Name ?? "absent";
        bool runes = Data(3)?.zDoorType is ZDoorType.BossRune { Param0: 2 } &&
            Data(4)?.zDoorType is ZDoorType.BossRune { Param0: 2 };
        bool bridge = h.Bridge.All(n => ProfileRoom(c.Level, n.Uid).genData is null);
        bool lore = Data(5)?.specificBiome?.ToString() == "Lore" && Data(5).cells == 7;
        bool timed = Data(6)?.timedMultiTreasure == true;
        bool kills = Data(7)?.killsMultiTreasure == true;
        Console.WriteLine($"profile PurpleGarden hostSolved={hostSolved} parent={h.Common[0].ParentUid}/{c.Common[0].ParentUid} " +
            $"power={powerType} weapon={weaponType} food={foodType} BossRune(2)={runes} bridge={bridge} lore={lore} timedReward={timed} killsReward={kills}");
        Check(powerType == "Actives" && weaponType == "Weapons" && foodType == "Heals" &&
            runes && bridge && lore && timed && kills, "profile shift lost room GenData");
        Check(Data(3).cells == 5 && Data(4).cells == 6, "rune door did not retain its supplementary fields");
    }

    static void CheckWireFlag(NetNode host, NetNode client, string level, string uid, string type,
        int group, bool value, bool armory)
    {
        var model = Make(level);
        ProfileNode(model, type, NodeAt(model, "A"), uid, group);
        var h = BuildProfile(model);
        var c = BuildProfile(model);
        RoomGenData Value(bool flag) => armory
            ? new RoomGenData { forcePauseTimer = flag }
            : new RoomGenData { shouldBeFlipped = flag };
        ProfileRoom(h.Level, uid).genData = Value(value);
        ProfileRoom(c.Level, uid).genData = Value(!value);
        var sent = ReplayHostGraph(host, client, level, h, c.Level, out var root);
        EqualLayout(sent, c.Level, root);
        var wire = sent.Nodes.Single(n => n.Uid == uid).GenData;
        var data = ProfileRoom(c.Level, uid).genData;
        bool? published = armory ? wire?.ForcePauseTimer : wire?.ShouldBeFlipped;
        bool? applied = armory ? data?.forcePauseTimer : data?.shouldBeFlipped;
        Console.WriteLine($"HEAD/HEAD {level}/{uid} host={value} clientBefore={!value} published={published} applied={applied}");
        Check(published == value && applied == value, level + " did not apply the host's nullable bool");
    }

    static void CheckShiftedChallengeRewards(NetNode host, NetNode client, bool hostExtraDoor)
    {
        (LevelStruct Level, RoomNode Root, Node[] Doors, Node[] Rewards) Build(bool extraDoor)
        {
            var g = Make("T_Throne");
            var start = NodeAt(g, "A");
            if (extraDoor)
                ProfileNode(g, "MultiTreasure", ProfileNode(g, "GenericZDoor_LR", start));
            var timed = ProfileNode(g, "GenericZDoor_LR", start);
            var kills = ProfileNode(g, "GenericZDoor_LR", start);
            var timedReward = ProfileNode(g, "MultiTreasure", timed);
            var killsReward = ProfileNode(g, "MultiTreasure", kills);
            var native = BuildProfile(g);
            ProfileRoom(native.Level, timed.Uid).genData = new RoomGenData { zDoorType = new ZDoorType.Timed(120) };
            ProfileRoom(native.Level, kills.Uid).genData = new RoomGenData { zDoorType = Blank<ZDoorType.PerfectKills>() };
            ProfileRoom(native.Level, timedReward.Uid).genData = new RoomGenData { timedMultiTreasure = true };
            ProfileRoom(native.Level, killsReward.Uid).genData = new RoomGenData { killsMultiTreasure = true };
            return (native.Level, native.Root, new[] { timed, kills }, new[] { timedReward, killsReward });
        }

        var h = Build(hostExtraDoor);
        var c = Build(!hostExtraDoor);
        var sent = ReplayHostGraph(host, client, "T_Throne", (h.Level, h.Root), c.Level, out var root);
        EqualLayout(sent, c.Level, root);
        Check(h.Rewards[0].Uid != c.Rewards[0].Uid && h.Rewards[0].ParentUid != c.Rewards[0].ParentUid,
            "challenge fixture must shift the door and reward UIDs");
        var timed = ProfileRoom(c.Level, h.Rewards[0].Uid).genData;
        var kills = ProfileRoom(c.Level, h.Rewards[1].Uid).genData;
        var timedDoor = ProfileRoom(c.Level, h.Doors[0].Uid).genData?.zDoorType;
        var killsDoor = ProfileRoom(c.Level, h.Doors[1].Uid).genData?.zDoorType;
        Console.WriteLine($"profile challenge hostExtraDoor={hostExtraDoor} timedReward={timed?.timedMultiTreasure} " +
            $"killsReward={kills?.killsMultiTreasure} timedDoor={timedDoor is ZDoorType.Timed { Param0: 120 }} " +
            $"killsDoor={killsDoor is ZDoorType.PerfectKills { Param0: 30 }}");
        Check(timed?.timedMultiTreasure == true && timed.killsMultiTreasure == null &&
            kills?.killsMultiTreasure == true && kills.timedMultiTreasure == null &&
            timedDoor is ZDoorType.Timed { Param0: 120 } && killsDoor is ZDoorType.PerfectKills { Param0: 30 },
            "challenge door or its reward picked up another room's fields");
    }

    static void CheckCastleBiome(NetNode host, NetNode client, bool hostDookuExit)
    {
        var withExit = Hallway();
        var dooku = ProfileNode(withExit, "Exit", withExit.Nodes[0], "dookuExit");
        dooku.ExitLevel = "T_DookuArena";
        dooku.ForcedTemplateId = "CastleExitToDooku";
        var noExit = Hallway();
        var h = BuildProfile(hostDookuExit ? withExit : noExit);
        var c = BuildProfile(hostDookuExit ? noExit : withExit);
        ProfileRoom(h.Level, "H0").genData = new RoomGenData { specificBiome = "Castle".AsHaxeString() };
        var sent = ReplayHostGraph(host, client, "Castle", h, c.Level, out var root);
        EqualLayout(sent, c.Level, root);
        Check(ProfileRoom(c.Level, "H0").genData?.specificBiome?.ToString() == "Castle",
            "lost the Castle hallway biome");
        Check((ProfileRoom(c.Level, dooku.Uid)?.exitLevel?.ToString() == "T_DookuArena") == hostDookuExit,
            "Castle boss exit disagrees with host progress");
        Console.WriteLine($"profile Castle hostDookuExit={hostDookuExit} importedHallwayBiome=Castle exitLayout=match");
    }

    static void CheckDoorKinds(NetNode host, NetNode client)
    {
        var model = Make("Throne");
        var start = NodeAt(model, "A");
        var kinds = Enum.GetValues<ZDoorType.Indexes>();
        var doors = new List<(Node Room, ZDoorType Kind)>();
        foreach (var kind in kinds)
        {
            var door = kind switch
            {
                ZDoorType.Indexes.BossRune => new ZDoorType.BossRune(5),
                ZDoorType.Indexes.Timed => new ZDoorType.Timed(120),
                ZDoorType.Indexes.PerfectKills => Blank<ZDoorType.PerfectKills>(),
                _ => (ZDoorType)Activator.CreateInstance(typeof(ZDoorType).GetNestedType(kind.ToString()))
            };
            doors.Add((ProfileNode(model, "GenericZDoor", start), door));
        }
        var h = BuildProfile(model);
        foreach (var (node, kind) in doors)
            ProfileRoom(h.Level, node.Uid).genData = new RoomGenData { zDoorType = kind };
        var c = Local(out _);
        var sent = ReplayHostGraph(host, client, "Throne", h, c, out var root);
        EqualLayout(sent, c, root);
        foreach (var (node, kind) in doors)
        {
            var result = ProfileRoom(c, node.Uid).genData?.zDoorType;
            Check(result?.Index == kind.Index &&
                (result is not ZDoorType.BossRune rune || rune.Param0 == 5) &&
                (result is not ZDoorType.Timed timed || timed.Param0 == 120) &&
                (result is not ZDoorType.PerfectKills kills || kills.Param0 == 30), "lost " + kind.Index);
        }
        Console.WriteLine($"doorKinds={kinds.Length} ThroneBossRune=5 timed=120 kills=30");
    }

    // Pinned T_SewerShort: entrance -> Collector -> [SmallBlacksmith once the forge menu was seen]
    // -> Special(PerkShop) -> Healing -> exit. With two boss cells Transition.applyDifficulty sets
    // the fountain's broken and flaskRefill on both sides; the forge shifts the fountain's ancestors.
    static (LevelStruct Level, RoomNode Root) SewerFountainGraph(bool sawForge, bool hardFountain)
    {
        var g = Make("T_SewerShort");
        var start = NodeAt(g, "A");
        start.RType = "Entrance";
        start.Group = 25;
        start.ForcedTemplateId = "EntranceSewerDown";
        var collector = ProfileNode(g, "Collector", start);
        var perk = ProfileNode(g, "Special", collector);
        perk.ForcedTemplateId = "PerkShop";
        var healing = ProfileNode(g, "Healing", perk);
        ProfileNode(g, "Exit", healing, "exit").ExitLevel = "SewerShort";
        if (sawForge)
        {
            var smith = ProfileNode(g, "SmallBlacksmith", collector);
            collector.ChildrenUids.Remove(perk.Uid);
            smith.ChildrenUids.Add(perk.Uid);
            perk.ParentUid = smith.Uid;
        }
        var world = BuildProfile(g);
        if (hardFountain)
            ProfileRoom(world.Level, healing.Uid).genData = new RoomGenData { broken = true, flaskRefill = true };
        return world;
    }

    static void CheckSewerFountain(NetNode host, NetNode client, bool hostSawForge, bool clientSawForge,
        bool hostHard, bool clientHard)
    {
        var h = SewerFountainGraph(hostSawForge, hostHard);
        var c = SewerFountainGraph(clientSawForge, clientHard);
        var sent = ReplayHostGraph(host, client, "T_SewerShort", h, c.Level, out var root);
        EqualLayout(sent, c.Level, root);
        var data = ProfileRoom(c.Level, "Healing").genData;
        bool smith = ProfileRoom(c.Level, "SmallBlacksmith") != null;
        bool? expected = hostHard ? true : null;
        Console.WriteLine($"T_SewerShort fountain hostForge={hostSawForge} clientForge={clientSawForge} hostHard={hostHard} " +
            $"clientHard={clientHard} smithImported={smith} broken={data?.broken?.ToString() ?? "null"} flaskRefill={data?.flaskRefill?.ToString() ?? "null"}");
        Check(smith == hostSawForge && data?.broken == expected && data?.flaskRefill == expected,
            "the client's fountain differs from the host's broken/flaskRefill");
    }

    // Pinned Cemetery.hx:194-195 walls CemSecretKey into the Combat room under bigCrypt until
    // the profile has revealed the ShopCategories blueprint.
    static (LevelStruct Level, RoomNode Root) CemeteryWallKeyGraph(bool shopCategoriesRevealed)
    {
        var g = Make("Cemetery");
        var start = NodeAt(g, "A");
        start.RType = "Entrance";
        start.Group = 40;
        start.ForcedTemplateId = "CemEntrance";
        var crypt = ProfileNode(g, "Combat", start, "bigCrypt", 40);
        crypt.ForcedTemplateId = "CemBigCrypt";
        ProfileNode(g, "Combat", crypt, group: 41).Flags = 0;
        var world = BuildProfile(g);
        if (!shopCategoriesRevealed)
            ProfileRoom(world.Level, "Combat").genData = new RoomGenData { itemInWall = "CemSecretKey".AsHaxeString() };
        return world;
    }

    static void CheckCemeteryWallKey(NetNode host, NetNode client, bool hostRevealed, bool clientRevealed)
    {
        static string Key(LevelStruct level) => ProfileRoom(level, "Combat").genData?.itemInWall?.ToString() ?? "none";
        foreach (var visit in new[] { "first", "re-entry" })
        {
            var h = CemeteryWallKeyGraph(hostRevealed);
            var c = CemeteryWallKeyGraph(clientRevealed);
            string expected = Key(h.Level), before = Key(c.Level);
            var sent = ReplayHostGraph(host, client, "Cemetery", h, c.Level, out var root);
            EqualLayout(sent, c.Level, root);
            var after = Key(c.Level);
            Console.WriteLine($"Cemetery {visit} hostShopCategories={hostRevealed} clientShopCategories={clientRevealed} " +
                $"host={expected} clientBefore={before} clientAfter={after}");
            Check(after == expected, "the client's architect key differs from the host's");
        }
    }

    static RoomGenData FullGenData(bool first) => first
        ? new RoomGenData
        {
            specificBiome = "Castle".AsHaxeString(), zDoorLock = false, forcePauseTimer = true, shouldBeFlipped = false,
            subTeleportTo = 0, zDoorType = new ZDoorType.Timed(22.5), altarItemGroup = 3, brLegendaryMultiTreasure = true,
            broken = true, cells = 30, doorCost = 1500, doorCurse = 2, flaskRefill = true,
            forcedMerchantType = Blank<MerchantType.Talismans>(), isCliffPath = false,
            itemInWall = "CemSecretKey".AsHaxeString(), itemLevelBonus = 1, killsMultiTreasure = false, locked = true,
            maxPerks = 4, mins = 1.5, noHealingShop = true, timedMultiTreasure = false
        }
        : new RoomGenData
        {
            specificBiome = "Lore".AsHaxeString(), zDoorLock = true, forcePauseTimer = false, shouldBeFlipped = true,
            subTeleportTo = 4, zDoorType = new ZDoorType.Timed(120), altarItemGroup = 1, brLegendaryMultiTreasure = false,
            broken = false, cells = 5, doorCost = 0, doorCurse = 0, flaskRefill = false,
            forcedMerchantType = Blank<MerchantType.Mini>(), isCliffPath = true,
            itemInWall = "OtherKey".AsHaxeString(), itemLevelBonus = 0, killsMultiTreasure = true, locked = false,
            maxPerks = 1, mins = 3.25, noHealingShop = false, timedMultiTreasure = true
        };

    // A missing GenData and an empty one describe the same native room.
    static string DescribeGenData(RoomGenData d) => string.Join("|",
        d?.specificBiome?.ToString(), d?.zDoorLock, d?.forcePauseTimer, d?.shouldBeFlipped, d?.subTeleportTo,
        d?.zDoorType is ZDoorType.Timed timed ? "Timed:" + timed.Param0 : d?.zDoorType?.GetType().Name,
        d?.altarItemGroup, d?.brLegendaryMultiTreasure, d?.broken, d?.cells, d?.doorCost, d?.doorCurse, d?.flaskRefill,
        d?.forcedMerchantType?.GetType().Name, d?.isCliffPath, d?.itemInWall?.ToString(), d?.itemLevelBonus,
        d?.killsMultiTreasure, d?.locked, d?.maxPerks, d?.mins, d?.noHealingShop, d?.timedMultiTreasure);

    static void CheckEveryGenDataField(NetNode host, NetNode client)
    {
        // A named room keeps its identity on both sides, so only the field source can differ.
        foreach (var (hostData, clientData) in new (int, int)[] { (1, 2), (2, 1), (0, 1), (1, 0) })
        {
            var model = Make("Castle");
            ProfileNode(model, "Treasure", NodeAt(model, "A"), "vault");
            var h = BuildProfile(model);
            var c = BuildProfile(model);
            RoomGenData Data(int which) => which == 0 ? new RoomGenData() : FullGenData(which == 1);
            ProfileRoom(h.Level, "vault").genData = Data(hostData);
            ProfileRoom(c.Level, "vault").genData = Data(clientData);
            string expected = DescribeGenData(ProfileRoom(h.Level, "vault").genData);
            var sent = ReplayHostGraph(host, client, "Castle", h, c.Level, out var root);
            EqualLayout(sent, c.Level, root);
            string actual = DescribeGenData(ProfileRoom(c.Level, "vault").genData);
            // Unset fields stay off the wire; a host room with no GenData sends none.
            bool compact = hostData == 0
                ? !replayedJson.Contains("\"Broken\"") && !replayedJson.Contains("\"ItemInWall\"")
                : replayedJson.Contains("\"ItemInWall\":\"" + (hostData == 1 ? "CemSecretKey" : "OtherKey") + "\"");
            Console.WriteLine($"GenData fields=23 host={hostData} client={clientData} imported={actual} wireBytes={replayedJson.Length} compact={compact}");
            Check(actual == expected, $"imported GenData {actual} differs from the host's {expected}");
            Check(compact, "the host's supplementary GenData is missing from the wire or unset fields were sent");
        }
    }

    static void CheckImportCost(NetNode host, NetNode client)
    {
        // A 67-room Castle chain, every fifth room a shop with GenData on both sides.
        var model = Make("Castle");
        var parent = NodeAt(model, "A");
        for (int i = 1; i < 67; i++) parent = ProfileNode(model, i % 5 == 0 ? "Shop" : "Combat", parent);
        var h = BuildProfile(model);
        var c = BuildProfile(model);
        var shops = model.Nodes.Where(n => n.RType == "Shop").Select(n => n.Uid).ToArray();
        // Every native room has a GenData object (RoomNode.hx:62); most of them stay empty.
        foreach (var level in new[] { h.Level, c.Level })
            foreach (var node in model.Nodes)
                ProfileRoom(level, node.Uid).genData = shops.Contains(node.Uid)
                    ? new RoomGenData { forcedMerchantType = Blank<MerchantType.Actives>(), cells = 3 }
                    : new RoomGenData();
        watched = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var node in model.Nodes)
        {
            var room = ProfileRoom(c.Level, node.Uid);
            watched.Add(room);
            if (room.genData != null) watched.Add(room.genData);
        }
        try
        {
            var cache = (Dictionary<string, string>)typeof(NetNode).GetField("_cachedHostLevelGraphsByLevelId", All).GetValue(host);
            var rng = Blank<Rand>();
            rng.seed = 13;
            var field = typeof(GameDataSync).GetField("_nextLevelGraphSequence", All);
            field.SetValue(null, Math.Max((long)field.GetValue(null), sequence));
            host.SendLevelSeed("Castle", rng.seed);
            proxyCalls = watchedReads = 0;
            GameDataSync.SendLevelGraph("Castle", h.Root, h.Level, rng, host);
            int hostCalls = proxyCalls;
            Check(cache.TryGetValue("Castle", out var json), "host did not publish Castle");
            sequence = (int)JsonSerializer.Deserialize<Graph>(json).Seq;
            GameDataSync.ReceiveLevelGraph(client, json);
            proxyCalls = watchedReads = 0;
            Check(GameDataSync.TryApplyRemoteLevelGraph("Castle", c.Level, rng, 0, out _, out var reason), reason);
            int clientCalls = proxyCalls, ownReads = watchedReads;
            bool pools = shops.All(uid => ProfileRoom(c.Level, uid).genData?.forcedMerchantType is MerchantType.Actives &&
                ProfileRoom(c.Level, uid).genData.cells == 3);
            Console.WriteLine($"import cost rooms={model.Nodes.Count} genDataRooms={shops.Length} hostCaptureProxyCalls={hostCalls} " +
                $"clientImportProxyCalls={clientCalls} readsOfClientGeneratedRooms={ownReads} wireBytes={json.Length} shopsMatch={pools}");
            Check(ownReads == 0, "the import read the client's own generated rooms");
            Check(pools, "the import lost the host's shop GenData");
        }
        finally { watched = null; }
    }

    static bool assetPlanStubbed;
    static void StubAssetPlan()
    {
        if (assetPlanStubbed) return;
        Stub(typeof(NativeLevelAssets).GetMethod("Plan", All), nameof(CountAssetPlan));
        assetPlanStubbed = true;
    }

    static void CheckCachedCommitPlansOnce(NetNode client)
    {
        // The stubbed planner returns no job, as for a Castle whose atlas and PAK entries are resident.
        var type = typeof(ModEntry);
        var entry = Blank<ModEntry>();
        type.GetField("_netRole", All).SetValue(entry, NetRole.Client);
        client.LevelAssetReadAheadAllowed = true;
        StubAssetPlan();
        var construct = type.GetMethod("Hook_LevelTransitionConstruct", All)
            .CreateDelegate<Hook__LevelTransition.hook___constructor__>(entry);
        var load = type.GetMethod("Hook_LoadMainLevel", All).CreateDelegate<Hook_Game.hook_loadMainLevel>(entry);
        Hook__LevelTransition.orig___constructor__ constructNative = static (_, _, _, _, _, _) => { };
        Hook_Game.orig_loadMainLevel loadNative = static (_, _, _, _, _) => { };
        var state = type.GetField("_levelLoad", All);
        var destination = "Castle".AsHaxeString();
        long sequence = 300;
        void Transition(string kind, LevelTransition cine)
        {
            sequence++;
            entry.ObserveLevelCommit(client, kind, "Castle", sequence, Environment.TickCount64);
            if (cine != null) construct(constructNative, cine, destination, null, null, null, Ref<bool>.Null);
            load(loadNative, null, cine, destination, Ref<bool>.Null, null);
        }
        bool once = true;
        foreach (var kind in new[] { "exit", "run" })
            foreach (bool viaConstructor in new[] { true, false })
            {
                state.SetValue(entry, null);
                var cine = viaConstructor ? Blank<LevelTransition>() : null;
                assetPlans = 0;
                sequence++;
                entry.ObserveLevelCommit(client, kind, "Castle", sequence, Environment.TickCount64);
                int atCommit = assetPlans;
                entry.ObserveLevelCommit(client, kind, "Castle", sequence, Environment.TickCount64);
                int atRepeat = assetPlans;
                if (viaConstructor) construct(constructNative, cine, destination, null, null, null, Ref<bool>.Null);
                int atConstructor = assetPlans;
                load(loadNative, null, cine, destination, Ref<bool>.Null, null);
                bool pending = state.GetValue(entry) != null;
                Console.WriteLine($"cached Castle {kind.ToUpperInvariant()}COMMIT viaConstructor={viaConstructor} " +
                    $"plansAtCommit={atCommit} afterRepeatedCommit={atRepeat} throughConstructor={atConstructor} " +
                    $"throughLoader={assetPlans} pendingAfterLoad={pending}");
                once &= atCommit == 1 && atRepeat == 1 && atConstructor == 1 && assetPlans == 1 && !pending;
            }
        Check(once, "a cached commit planned the same level twice or left its record behind");

        sequence++;
        entry.ObserveLevelCommit(client, "exit", "Castle", sequence, Environment.TickCount64);
        entry.CancelLevelExitCommit(client, sequence);
        Check(state.GetValue(entry) == null, "a cancelled cached commit kept its record");

        var cached = Blank<LevelTransition>();
        for (int i = 0; i < 1000; i++) Transition("exit", cached);
        assetPlans = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) Transition("exit", cached);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Console.WriteLine($"cached Castle EXITCOMMIT transitions=10000 plans={assetPlans} bytes={bytes} bytesPerTransition={bytes / 10000.0}");
        Check(assetPlans == 10000 && state.GetValue(entry) == null, "repeated cached commits planned more than once each");
    }

    static void TransitionProbeCost(NetNode client)
    {
        var entryType = typeof(ModEntry);
        var entry = Blank<ModEntry>();
        var addMain = typeof(Hook_Game).GetEvent("loadMainLevel").AddMethod;
        var addCine = typeof(Hook__LevelTransition).GetEvent("__constructor__").AddMethod;
        var init = entryType.GetMethods(All).Single(m => m.Name.EndsWith(".OnAdvancedModuleInitializing", StringComparison.Ordinal));
        // WorldWindows.BeforeFloor (GAMEFIXF) is no probe. It closes the choices of the old floor and is always there.
        var start0 = PatchProcessor.GetOriginalInstructions(init);
        int unconditional = start0.Count(i => i.Calls(addMain) || i.Calls(addCine)) -
            start0.Count(i => i.opcode == System.Reflection.Emit.OpCodes.Ldftn && i.operand is MethodInfo { Name: "BeforeFloor", DeclaringType.Name: "WorldWindows" });

        var enter = entryType.GetMethod("EnterNativeLevelLoad", All);
        var complete = entryType.GetMethod("CompleteNativeLevelLoad", All);
        var instance = Expression.Constant(entry);
        var state = Expression.Variable(enter.ReturnType);
        var acquire = Expression.Call(instance, enter, Expression.Constant(client),
            Expression.Constant("Castle"), Expression.Constant("z-door"), Expression.Constant((nint)0));
        var once = Expression.Lambda<Action>(Expression.Block(new[] { state },
            Expression.Assign(state, acquire),
            Expression.IfThen(Expression.NotEqual(state, Expression.Constant(null, state.Type)),
                Expression.Call(instance, complete, state, Expression.Constant(null, typeof(Game)))))).Compile();
        for (int i = 0; i < 1000; i++) once();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) once();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        entryType.GetField("_netRole", All).SetValue(entry, NetRole.Client);
        client.LevelAssetReadAheadAllowed = true;
        Properties(typeof(LevelMap), "id");
        var map = Blank<LevelMap>();
        map.id = "Castle".AsHaxeString();
        var cine = Blank<LevelTransition>();
        var construct = (Hook__LevelTransition.hook___constructor__)entryType
            .GetMethod("Hook_LevelTransitionConstruct", All)
            .CreateDelegate(typeof(Hook__LevelTransition.hook___constructor__), entry);
        Hook__LevelTransition.orig___constructor__ noOp = static (_, _, _, _, _, _) => { };
        for (int i = 0; i < 1000; i++) construct(noOp, cine, null, map, 1, null, Ref<bool>.Null);
        start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) construct(noOp, cine, null, map, 1, null, Ref<bool>.Null);
        long ctorBytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Console.WriteLine($"COOP_PROBE=off startupTransitionSubscriptions={unconditional} cachedZDoorCount=10000 " +
            $"bytes={bytes} bytesPerDoor={bytes / 10000.0} constructorBytes={ctorBytes}");
        Check(unconditional == 0 && bytes == 0 && ctorBytes == 0,
            "probe-off startup installed transition hooks or a no-read path allocated");
    }

    static int transitionSubscriptions;
    static bool CountTransitionSubscription() { transitionSubscriptions++; return false; }

    static int assetPlans;
    static bool CountAssetPlan() { assetPlans++; return false; }

    static bool reloadPlaceStubbed;
    static bool NoReloadPlace(ref CPoint __result) { __result = null; return false; }
    static void CheckReloadWithoutReadAhead()
    {
        var type = typeof(ModEntry);
        var entry = Blank<ModEntry>();
        type.GetField("_netRole", All).SetValue(entry, NetRole.Client);
        ModEntry._net.LevelAssetReadAheadAllowed = true;
        StubAssetPlan();
        var construct = type.GetMethod("Hook_LevelTransitionConstruct", All)
            .CreateDelegate<Hook__LevelTransition.hook___constructor__>(entry);
        var load = type.GetMethod("Hook_LoadMainLevel", All).CreateDelegate<Hook_Game.hook_loadMainLevel>(entry);
        Hook__LevelTransition.orig___constructor__ constructNative = static (_, _, _, _, _, _) => { };
        Hook_Game.orig_loadMainLevel loadNative = static (_, _, _, _, _) => { };
        // The game sets this one only for a change of the Boss Cells. An empty proxy would throw instead of answering null.
        if (!reloadPlaceStubbed) Stub(typeof(LevelTransition).GetProperty("heroPosAfterBossRuneReload").GetMethod, nameof(NoReloadPlace));
        reloadPlaceStubbed = true;
        var cine = Blank<LevelTransition>();
        var destination = "Castle".AsHaxeString();
        var position = Blank<CPoint>();
        void Reload()
        {
            construct(constructNative, cine, destination, null, null, position, Ref<bool>.Null);
            load(loadNative, null, cine, destination, Ref<bool>.Null, null);
        }
        for (int i = 0; i < 1000; i++) Reload();
        assetPlans = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) Reload();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Console.WriteLine($"probe=off reloads=10000 bytes={bytes} assetPlans={assetPlans}");
        Check(bytes == 0 && assetPlans == 0, "reload allocated trace state or planned read-ahead");
    }

    static void CheckTransitionSubscriptions()
    {
        var entryType = typeof(ModEntry);
        var entry = Blank<ModEntry>();
        var events = new[]
        {
            typeof(Hook_Game).GetEvent("loadMainLevel"),
            typeof(Hook__LevelTransition).GetEvent("__constructor__"),
            typeof(Hook__Save).GetEvent("save"),
            typeof(Hook_Process).GetEvent("disposeImmediately")
        };
        foreach (var ev in events)
        {
            Stub(ev.AddMethod, nameof(CountTransitionSubscription));
            Stub(ev.RemoveMethod, nameof(CountTransitionSubscription));
        }
        transitionSubscriptions = 0;
        entryType.GetMethod("InstallLevelLoadProbeHooks", All).Invoke(entry, null);
        int probe = transitionSubscriptions;
        Check(probe == (ModEntry.TraceLevelLoads ? 4 : 0), "unexpected number of probe hook subscriptions");
        var readers = entryType.GetMethod("SetClientLevelReadAheadHooks", All);
        Check(readers != null, "client read-ahead hook lifetime is missing");
        readers.Invoke(entry, new object[] { true });
        readers.Invoke(entry, new object[] { true });
        int readAhead = transitionSubscriptions - probe;
        readers.Invoke(entry, new object[] { false });
        readers.Invoke(entry, new object[] { false });
        int removed = transitionSubscriptions - probe - readAhead;
        Check(readAhead == (ModEntry.TraceLevelLoads ? 0 : 2) && removed == readAhead,
            "read-ahead hooks were duplicated or left behind at disconnect");
        Console.WriteLine($"probeHookAdds={probe} clientReadAheadAdds={readAhead} clientReadAheadRemoves={removed}");
    }

    static void CheckGenerationCancelsReadAhead(NetNode client)
    {
        var type = typeof(ModEntry);
        var stateType = type.GetNestedType("LevelLoad", BindingFlags.NonPublic);
        var cancelled = typeof(LevelAssetReadAhead.Job).GetProperty("Cancelled", All).GetMethod
            .CreateDelegate<Func<LevelAssetReadAhead.Job, bool>>();
        var entry = Blank<ModEntry>();
        type.GetField("_netRole", All).SetValue(entry, NetRole.Client);
        Properties(typeof(LevelInfo), "id");
        foreach (var target in new[] { "Castle", "Challenge" })
        {
            var state = Activator.CreateInstance(stateType, All, null,
                new object[] { client, "exit", "Castle", 17L, 1L, 0L }, null);
            var job = new LevelAssetReadAhead.Job("unused.pak", Array.Empty<LevelAssetReadAhead.Range>());
            stateType.GetField("Preparation", All).SetValue(state, job);
            type.GetField("_levelLoad", All).SetValue(entry, state);
            var info = Blank<LevelInfo>();
            info.id = target.AsHaxeString();

            var graph = Make(target);
            NodeAt(graph, "A");
            using var load = new GameDataSync.LevelGraphLoad(target);
            Pin(graph);
            bool originalEntered = false;
            Hook__LevelStruct.orig_get original = (_, _, _) =>
            {
                Check(cancelled(job), "native generator ran before cancellation");
                originalEntered = true;
                return null;
            };
            type.GetMethod("Hook__LevelStruct_get", All).Invoke(entry, new object[] { original, null, info, Blank<Rand>() });
            Check(originalEntered, "the native generator did not run");
            Console.WriteLine($"readAhead target=Castle generation={target} cancelledBeforeOriginal={cancelled(job)}");
        }
    }

    static void RunProfileCases(NetNode host, NetNode client)
    {
        using var lifetime = new CancellationTokenSource();
        typeof(NetNode).GetField("_cts", All).SetValue(host, lifetime);
        typeof(NetNode).GetField("_cts", All).SetValue(client, lifetime);
        Stub(typeof(ZDoorType.BossRune).GetConstructor(new[] { typeof(int) }), nameof(ProfileRune));
        Stub(typeof(ZDoorType.BossRune).GetProperty("Param0").GetMethod, nameof(ProfileRuneValue));
        Stub(typeof(ZDoorType.PerfectKills).GetConstructor(new[] { typeof(int) }), nameof(Skip));
        Stub(typeof(ZDoorType.PerfectKills).GetProperty("Param0").GetMethod,
            nameof(ProfileKillsValue));
        foreach (var nested in typeof(ZDoorType).GetNestedTypes().Where(t => t.IsSubclassOf(typeof(ZDoorType))))
            if (nested.GetConstructor(Type.EmptyTypes) is { } constructor) Stub(constructor, nameof(Skip));
        Case("all pinned door kinds through the host graph", () => CheckDoorKinds(host, client));
        foreach (bool value in new[] { false, true })
        {
            Case($"PurpleGarden shop and door profile pair, host solved={value}", () => BridgeShopsAndRewards(host, client, value));
            Case($"timed and kills challenge reward profile pair, host extra door={value}", () => CheckShiftedChallengeRewards(host, client, value));
            Case($"Castle hallway profile pair, host Dooku exit={value}", () => CheckCastleBiome(host, client, value));
            Case($"Tumulus stones round-trip {value}", () => CheckWireFlag(host, client, "Tumulus", "stones", "Combat", 93, value, false));
            Case($"PrisonStart armory round-trip {value}", () => CheckWireFlag(host, client, "PrisonStart", "armory", "PrisonArmory", 1, value, true));
        }
        foreach (bool hostForge in new[] { false, true })
            foreach (bool clientForge in new[] { false, true })
            {
                Case($"T_SewerShort broken fountain, host forge={hostForge} client forge={clientForge}",
                    () => CheckSewerFountain(host, client, hostForge, clientForge, true, true));
                Case($"T_SewerShort host fountain over the client's opposite one, host forge={hostForge} client forge={clientForge}",
                    () => CheckSewerFountain(host, client, hostForge, clientForge, hostForge == clientForge, hostForge != clientForge));
                Case($"Cemetery architect key, host ShopCategories={hostForge} client ShopCategories={clientForge}",
                    () => CheckCemeteryWallKey(host, client, hostForge, clientForge));
            }
        Case("every native GenData field follows the host in both directions", () => CheckEveryGenDataField(host, client));
        Case("the import reads none of the client's own generated rooms", () => CheckImportCost(host, client));
        RunProfileBranches(host, client);
        if (!ModEntry.TraceLevelLoads)
        {
            Case("cached Z door has no probe-off hook or allocation", () => TransitionProbeCost(client));
            Case("reload has no probe-off allocation or asset plan", CheckReloadWithoutReadAhead);
            Case("cached Castle EXITCOMMIT and RUNCOMMIT plan their assets once", () => CheckCachedCommitPlansOnce(client));
        }
        Case("probe hooks and client read-ahead hook lifetime", CheckTransitionSubscriptions);
        Case("read-ahead cancellation precedes normal and redirected generation", () => CheckGenerationCancelsReadAhead(client));
    }

    static bool ProfileKillsValue(ref int __result) { __result = 30; return false; }
}
