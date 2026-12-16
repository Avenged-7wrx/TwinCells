using System;
using System.Collections.Generic;
using System.Linq;
using dc.level;
using ModCore.Utilities;
using Graph = DeadCellsMultiplayerMod.GameDataSync.LevelGraphSync;
using Node = DeadCellsMultiplayerMod.GameDataSync.LevelGraphNodeSync;
using RoomGenData = Hashlink.Virtuals.virtual_altarItemGroup_brLegendaryMultiTreasure_broken_cells_doorCost_doorCurse_flaskRefill_forcePauseTimer_forcedMerchantType_isCliffPath_itemInWall_itemLevelBonus_killsMultiTreasure_locked_maxPerks_mins_noHealingShop_shouldBeFlipped_specificBiome_subTeleportTo_timedMultiTreasure_zDoorLock_zDoorType_;

public static partial class CastleGraphFixture
{
    readonly record struct ProfileRoomSpec(string Type, string Name = null, string Exit = null, string Biome = null,
        string Template = null, bool Pause = false);

    sealed record ProfileBranch(string Level, string Condition, ProfileRoomSpec[] Present, ProfileRoomSpec[] Other = null);

    static ProfileRoomSpec[] Rooms(params string[] types) =>
        types.Select(type => new ProfileRoomSpec(type)).ToArray();

    // Variants of the pinned graph that depend on local progress, lore, unlocks or DLC.
    // The heap fixture models their placement and projects the real native proxies over LGRAPH.
    static readonly ProfileBranch[] ProfileBranches =
    {
        new("PrisonStart", "Skeleton progress", Rooms("PrisonTube1"),
            new ProfileRoomSpec[] { new("PrisonTube2", "tube"), new("PrisonFlaskRoom", "start") }),
        new("PrisonStart", "kingKilled / kickedBackByBerserk",
            new ProfileRoomSpec[] { new("PrisonTube2NoSkel", "tube") },
            new ProfileRoomSpec[] { new("PrisonTube2", "tube") }),
        new("PrisonStart", "LadderKey / WallJumpKey",
            new ProfileRoomSpec[] { new("LadderGate1", "gSewer") },
            new ProfileRoomSpec[] { new("LadderGate", "gSewer") }),
        new("PrisonStart", "DLC / story opening to PurpleGarden",
            new ProfileRoomSpec[] { new("PurpleCorridor", "PCorridor"), new("Exit", "ePurpleGarden", "T_PurpleGarden") }),
        new("PrisonStart", "greenhouseReached",
            new ProfileRoomSpec[] { new("GreenhouseEntranceOpen", "ghEntrance"), new("Exit", "eGreenhouse", "T_Greenhouse") },
            new ProfileRoomSpec[] { new("GreenhouseEntrance", "ghEntrance"), new("GardenerCorridor"), new("TeleportGate", "gGreenhouse") }),
        new("PrisonStart", "newGame", Rooms("BuyableTreasure")),
        new("PrisonStart", "cavernDoorOpened",
            new ProfileRoomSpec[] { new("PrisonMonsterDoor", "monster"), new("GiantEscapedEmpty") },
            new ProfileRoomSpec[] { new("PrisonMonsterDoor", "monster"), new("GiantEscaped") }),
        new("PrisonStart", "DLCP story trigger",
            new ProfileRoomSpec[] { new("PrisonDLCPTriggerBeforeGiantDoor", "DLCPTrigger") }),
        new("PrisonStart", "PokebombUnlock",
            new ProfileRoomSpec[] { new("SpecializedShopEntrance", Pause: true), new("SpecializedShopPoke", Pause: true),
                new("SpecializedShopMap", Pause: true), new("Teleport", "specShopTeleport", Pause: true) }),
        new("PrisonStart", "PrisonerGold", new ProfileRoomSpec[] { new("SpecializedShopSkin", Pause: true) }),
        new("PrisonStart", "ArmoryUnlock", new ProfileRoomSpec[] { new("PrisonArmory", "armory", Pause: true) }),
        new("PrisonStart", "BRUnlockPopUp / Throne / QueenArena",
            new ProfileRoomSpec[] { new("PZBossRush"), new("BossRushEntrance", Biome: "BossRushZone"),
                new("BossRushStatue"), new("BossRushDoorSS"), new("BossRushDoorSH"), new("BossRushDoorLS"), new("BossRushDoorLH") }),
        new("PrisonStart", "guest lore / prerequisites", new[]
        {
            "BlasphemousRoom", "CurseofTheDeadGodsRoom", "GuacameleeRoom", "HLRoom", "HollowKnightRoom",
            "HotlineMiamiRoom", "HyperLightDrifterRoom", "KatanaZeroRoom", "LegacyBugRoom", "NunchuckPanRoom",
            "RiskOfRainRoom", "ShovelKnightRoom", "SkulRoom", "SlayTheSpireRoom", "TerrariaRoom"
        }.Select(template => new ProfileRoomSpec("GenericZDoor", Template: template)).ToArray()),
        new("PrisonCourtyard", "LadderKey",
            new ProfileRoomSpec[] { new("CLadderGateDone", "cliff") }, new ProfileRoomSpec[] { new("CLadderGate", "cliff") }),
        new("PrisonCourtyard", "greenhouseReached / DLC",
            new ProfileRoomSpec[] { new("TeleportGate"), new("Exit", Exit: "T_Swamp") }),
        new("PrisonCourtyard", "ExplosiveCrossBow / P_EasierCurse",
            Rooms("CSecretStomp", "CSecretWallJump", "CSecretFlower")),
        new("PrisonRoof", "CustomKey",
            new ProfileRoomSpec[] { new("RoofEntrance", "start") },
            new ProfileRoomSpec[] { new("RoofEntrance", "entrance"), new("RoofMiniBoss", "start") }),
        new("PrisonRoof", "StunningGrenade / PreciseBow", Rooms("RoofEndSubRoom", "RoofEndBridge"), Rooms("RoofEndNothing")),
        new("PrisonRoof", "P_EasierCurse", Rooms("RoseKeyConverterRoof")),
        new("SewerShort", "TeleportKey / SewerCreature progress", Rooms("TeleportGateKey", "SewerCreature")),
        new("SewerShort", "NPC progress / DLC",
            new ProfileRoomSpec[] { new("WallJumpGate"), new("Exit", Exit: "T_PrisonCorrupt"), new("Exit", Exit: "T_DookuCastle") }),
        new("SewerShort", "Fisherman progress / DLC",
            new ProfileRoomSpec[] { new("GenericZDoor", Template: "SewersFisherman") }),
        new("PrisonDepths", "greenhouseReached / DLC", new ProfileRoomSpec[] { new("Exit", Exit: "T_SwampAfterPrison") }),
        new("PrisonCorrupt", "Alucard progress / DLC", new ProfileRoomSpec[] { new("Exit", Exit: "T_DookuCastle") }),
        new("Ossuary", "BreakableGroundKey", new ProfileRoomSpec[] { new("OssBoss", "ossBoss"), new("Combat") }),
        new("Ossuary", "Alucard progress / DLC", new ProfileRoomSpec[] { new("Combat"), new("Exit", Exit: "T_DeathArena") }),
        new("Greenhouse", "PrisonerGardener", new ProfileRoomSpec[] { new("GenericZDoor", Template: "GreenhouseLoreQueen") }),
        new("PurpleGarden", "Alucard / AlucardShield", new ProfileRoomSpec[] { new("AlucardIntroRoom", "alucardIntroRoom") }),
        new("PurpleGarden", "SpawnCat / Maria", Rooms("MariaRoom")),
        new("PurpleGarden", "Alucard secondary exit",
            new ProfileRoomSpec[] { new("Exit", Exit: "T_PrisonCorrupt") },
            new ProfileRoomSpec[] { new("TeleportGate"), new("Exit", Exit: "T_Ossuary") }),
        new("AncientTemple", "giantKilled", new ProfileRoomSpec[] { new("GenericZDoor"), new("Exit", Exit: "T_Cavern") }),
        new("AncientTemple", "WallJumpKey", Rooms("MetaWallJumpKey")),
        new("AncientTemple", "PortableDoor", new ProfileRoomSpec[] { new("GenericZDoor", Template: "PortableDoorLore") }),
        new("StiltVillage", "cliffUnlocked",
            new ProfileRoomSpec[] { new("SVInteriorKeyDoor"), new("Exit", Exit: "T_Cliff"), new("EntranceTeleport") }),
        new("StiltVillage", "seenStaphyCine / DLC", new ProfileRoomSpec[] { new("GenericZDoor", Template: "StilltStaphy") }),
        new("Cemetery", "TeleportKey",
            new ProfileRoomSpec[] { new("TeleportGate"), new("Exit", Exit: "T_Crypt") },
            new ProfileRoomSpec[] { new("Exit", Exit: "T_ClockTower") }),
        new("Cemetery", "CavernKey / cavernDoorOpened / DLC",
            new ProfileRoomSpec[] { new("Exit", "CemCavernExit", "T_Cavern") }),
        new("Cemetery", "cliffUnlocked / DLC", new ProfileRoomSpec[] { new("Exit", Exit: "T_Cliff") }),
        new("Cemetery", "P_EasierCurse / ShopCategories", Rooms("RoseKeyConverter", "Combat")),
        new("Crypt", "giantKilled", new ProfileRoomSpec[] { new("GenericZDoor"), new("Exit", Exit: "T_Giant") }),
        new("Crypt", "ExploKey", Rooms("Corridor", "Teleport", "CryptBoss")),
        new("Crypt", "P_EasierCurse", Rooms("RoseKeyConverter")),
        new("Cavern", "metGardener", new ProfileRoomSpec[] { new("Exit", Exit: "T_GardenerStage") }),
        new("Cavern", "PrisonerSanta", Rooms("ChristmasSkinKey")),
        new("Cliff", "BubbleShieldPower", Rooms("GenericZDoor", "CL_Enigma", "CL_EnigmaReward")),
        new("Tumulus", "FlyingSword",
            new ProfileRoomSpec[] { new("TU_InvisiblePlatforms"), new("TU_SwordArena"), new("TU_teleportSecret"),
                new("FlyingSword", Biome: "TumulusInt") }),
        new("TopClockTower", "DookuCastle visit / DLC",
            new ProfileRoomSpec[] { new("Exit", "eDooku", "T_DookuCastleHard", Template: "PurpleCastleExit") }),
        new("TopClockTower", "alucardInClockTowerWithoutDoor", Rooms("LinearRoom")),
        new("T_Castle", "metHotK / kingKilled / Throne visit", new ProfileRoomSpec[] { new("Exit", Exit: "Distillery") }),
        new("T_Castle", "DookuCastle visit / killedDookuBeast",
            new ProfileRoomSpec[] { new("GenericZDoor_LR", Biome: "DookuCastle"), new("Exit", Exit: "DookuCastleHard", Template: "CastleDookuArena") }),
        new("T_Castle", "Queen and the Sea DLC",
            new ProfileRoomSpec[] { new("GenericZDoor_LongLR", Biome: "Cliff"), new("Exit", Exit: "Shipwreck", Template: "DockToShipwreck") }),
        new("Castle", "killedDookuBeast",
            new ProfileRoomSpec[] { new("Exit", Exit: "T_DookuArena", Template: "CastleExitToDooku") }),
        new("Distillery", "Lighthouse visit", new ProfileRoomSpec[] { new("Combat"), new("Exit", "exitLighthouse", "T_Lighthouse") }),
        new("Shipwreck", "Trident", new ProfileRoomSpec[] { new("SW_TridentKey", "tridentKey") }),
        new("Shipwreck", "Trident lore", new ProfileRoomSpec[] { new("GenericZDoor", Template: "ShipwreckTridentRoom") }),
        new("DookuCastle", "Alucard / story exit", new ProfileRoomSpec[] { new("Exit", Exit: "T_Bridge", Template: "DookuCastleCommonExit") },
            new ProfileRoomSpec[] { new("Exit", Exit: "T_DeathArena"), new("Exit", Exit: "T_DookuArena") }),
        new("Transition", "sawForge",
            new ProfileRoomSpec[] { new("SmallBlacksmith", "Collector") }, new ProfileRoomSpec[] { new("Blacksmith", "Collector") }),
        new("Transition", "BankUnlockPopUp / route history", Rooms("BankEntrance")),
        new("T_Bank", "hasSeenLevel", new ProfileRoomSpec[] { new("Exit", Exit: "T_ClockTower") }),
        new("SewerShort", "disableLoreRooms / lore history / requiredMeta", Rooms("GenericZDoor", "GenericZDoor")),
        new("PrisonRoof", "SlayTheSpire / STSEliteKey", Rooms("EliteJail"))
    };

    static void CheckProfileBranch(NetNode host, NetNode client, ProfileBranch branch, bool hostPresent)
    {
        (LevelStruct Level, RoomNode Root, Node Shared, (Node Node, ProfileRoomSpec Room)[] Variant) Build(bool present)
        {
            var g = Make(branch.Level);
            var start = NodeAt(g, "A");
            var variation = ProfileNode(g, "Corridor", start, "profileBranch");
            var common = ProfileNode(g, "Corridor", start, "commonBranch");
            var rooms = (present ? branch.Present : branch.Other) ?? Array.Empty<ProfileRoomSpec>();
            // Model a suffix change as well as native presence/absence. The two
            // prefixes are named so an optional room cannot claim shared data.
            if (present) ProfileNode(g, "Combat", variation);
            var variant = rooms.Select(room =>
            {
                var node = ProfileNode(g, room.Type, variation, room.Name);
                node.ExitLevel = room.Exit;
                node.ForcedTemplateId = room.Template;
                return (Node: node, Room: room);
            }).ToArray();
            var shared = ProfileNode(g, "Corridor", ProfileNode(g, "Combat", common));
            var world = BuildProfile(g);
            ProfileRoom(world.Level, shared.Uid).genData = new RoomGenData
            {
                cells = 7,
                zDoorLock = present
            };
            foreach (var (node, room) in variant)
                if (room.Biome != null || room.Pause)
                    ProfileRoom(world.Level, node.Uid).genData = new RoomGenData
                    {
                        specificBiome = room.Biome?.AsHaxeString(),
                        forcePauseTimer = room.Pause ? true : (bool?)null
                    };
            return (world.Level, world.Root, shared, variant);
        }

        var h = Build(hostPresent);
        var c = Build(!hostPresent);
        var sent = ReplayHostGraph(host, client, branch.Level, (h.Level, h.Root), c.Level, out var root);
        EqualLayout(sent, c.Level, root);
        foreach (var (node, expected) in h.Variant)
        {
            var imported = ProfileRoom(c.Level, node.Uid);
            Check(imported.rType.ToString() == expected.Type && imported.exitLevel?.ToString() == expected.Exit &&
                imported.forcedTemplate?.id?.ToString() == expected.Template &&
                imported.genData?.specificBiome?.ToString() == expected.Biome &&
                imported.genData?.forcePauseTimer == (expected.Pause ? true : (bool?)null),
                branch.Condition + " lost " + node.Uid);
        }
        Check(h.Shared.ParentUid != c.Shared.ParentUid, "expected the profile prefix to reassign the common parent UID");
        var data = ProfileRoom(c.Level, h.Shared.Uid).genData;
        Console.WriteLine($"profile {branch.Level} gate={branch.Condition} hostHasBranch={hostPresent} " +
            $"hostRooms={h.Variant.Length} layout=match commonCells={data?.cells} commonLock={data?.zDoorLock}");
        Check(data?.cells == 7 && data.zDoorLock == hostPresent, "common room lost the host field or its supplementary data");
    }

    static void RunProfileBranches(NetNode host, NetNode client)
    {
        foreach (var branch in ProfileBranches)
            foreach (bool present in new[] { true, false })
                Case($"{branch.Level} {branch.Condition} hostHasBranch={present}",
                    () => CheckProfileBranch(host, client, branch, present));
    }
}
