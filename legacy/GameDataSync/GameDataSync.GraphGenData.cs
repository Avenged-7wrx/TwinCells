using System;
using dc.level;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using RoomGenData = Hashlink.Virtuals.virtual_altarItemGroup_brLegendaryMultiTreasure_broken_cells_doorCost_doorCurse_flaskRefill_forcePauseTimer_forcedMerchantType_isCliffPath_itemInWall_itemLevelBonus_killsMultiTreasure_locked_maxPerks_mins_noHealingShop_shouldBeFlipped_specificBiome_subTeleportTo_timedMultiTreasure_zDoorLock_zDoorType_;

namespace DeadCellsMultiplayerMod;

internal partial class GameDataSync
{
    private static readonly LevelGraphGenDataSync EmptyGenData = new();

    private static LevelGraphGenDataSync? TryCaptureLevelGraphGenData(RoomNode node)
    {
        // An unavailable proxy field must not prevent capture of the rest of the graph.
        try { return CaptureLevelGraphGenData(node.genData); }
        catch { return null; }
    }

    private static LevelGraphGenDataSync? CaptureLevelGraphGenData(RoomGenData? data)
    {
        if (data == null) return null;

        // All 23 native fields. Profile-gated generator branches (blueprints, forge, bridge,
        // difficulty) set several of them, so a client never keeps its own values.
        var biome = data.specificBiome?.ToString();
        var mins = data.mins;
        var sync = new LevelGraphGenDataSync
        {
            SpecificBiome = string.IsNullOrWhiteSpace(biome) ? null : biome,
            ZDoorLock = data.zDoorLock,
            ForcePauseTimer = data.forcePauseTimer,
            ShouldBeFlipped = data.shouldBeFlipped,
            GenSubTeleportTo = data.subTeleportTo,
            ZDoorType = CaptureZDoorType(data.zDoorType),
            AltarItemGroup = data.altarItemGroup,
            BrLegendaryMultiTreasure = data.brLegendaryMultiTreasure,
            Broken = data.broken,
            Cells = data.cells,
            DoorCost = data.doorCost,
            DoorCurse = data.doorCurse,
            FlaskRefill = data.flaskRefill,
            ForcedMerchantType = data.forcedMerchantType is HaxeEnum merchant ? merchant.RawIndex : null,
            IsCliffPath = data.isCliffPath,
            ItemInWall = data.itemInWall?.ToString(),
            ItemLevelBonus = data.itemLevelBonus,
            KillsMultiTreasure = data.killsMultiTreasure,
            Locked = data.locked,
            MaxPerks = data.maxPerks,
            // JSON cannot carry a non-finite number; the graph send must not fail over it.
            Mins = mins is double minutes && double.IsFinite(minutes) ? minutes : null,
            NoHealingShop = data.noHealingShop,
            TimedMultiTreasure = data.timedMultiTreasure
        };
        return FindGenDataDifference(sync, EmptyGenData) == null ? null : sync;
    }

    private static void ApplyLevelGraphGenData(RoomNode node, LevelGraphGenDataSync? host)
    {
        // The host decides every GenData field. A null record means all fields are null,
        // which is the empty GenData the native constructor just created (RoomNode.hx:62).
        if (host == null) return;

        var doorType = CreateZDoorTypeFromSync(host.ZDoorType);
        if (host.ZDoorType != null && doorType == null)
            throw new InvalidOperationException(GraphImport.Rejected + "unsupported GenData.ZDoorType " + host.ZDoorType.RawIndex);
        var merchant = host.ForcedMerchantType is int index ? CreateMerchantTypeFromIndex(index) : null;
        if (host.ForcedMerchantType != null && merchant == null)
            throw new InvalidOperationException(GraphImport.Rejected + "unsupported GenData.ForcedMerchantType " + host.ForcedMerchantType);

        // A new virtual leaves the client's original rooms intact for a graph or RNG rollback.
        node.genData = new RoomGenData
        {
            specificBiome = host.SpecificBiome?.AsHaxeString(),
            zDoorLock = host.ZDoorLock,
            forcePauseTimer = host.ForcePauseTimer,
            shouldBeFlipped = host.ShouldBeFlipped,
            subTeleportTo = host.GenSubTeleportTo,
            zDoorType = doorType,
            altarItemGroup = host.AltarItemGroup,
            brLegendaryMultiTreasure = host.BrLegendaryMultiTreasure,
            broken = host.Broken,
            cells = host.Cells,
            doorCost = host.DoorCost,
            doorCurse = host.DoorCurse,
            flaskRefill = host.FlaskRefill,
            forcedMerchantType = merchant,
            isCliffPath = host.IsCliffPath,
            itemInWall = host.ItemInWall?.AsHaxeString(),
            itemLevelBonus = host.ItemLevelBonus,
            killsMultiTreasure = host.KillsMultiTreasure,
            locked = host.Locked,
            maxPerks = host.MaxPerks,
            mins = host.Mins,
            noHealingShop = host.NoHealingShop,
            timedMultiTreasure = host.TimedMultiTreasure
        };
    }

    private static MerchantType? CreateMerchantTypeFromIndex(int index)
    {
        try
        {
            return index switch
            {
                0 => new MerchantType.Mini(),
                1 => new MerchantType.Actives(),
                2 => new MerchantType.Heals(),
                3 => new MerchantType.Weapons(),
                4 => new MerchantType.Talismans(),
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    private static string? FindGenDataDifference(LevelGraphGenDataSync? host, LevelGraphGenDataSync? local)
    {
        if (host == null || local == null) return host == local ? null : "GenData";
        if (host.SpecificBiome != local.SpecificBiome) return "GenData.SpecificBiome";
        if (host.ZDoorLock != local.ZDoorLock) return "GenData.ZDoorLock";
        if (host.ForcePauseTimer != local.ForcePauseTimer) return "GenData.ForcePauseTimer";
        if (host.ShouldBeFlipped != local.ShouldBeFlipped) return "GenData.ShouldBeFlipped";
        if (host.GenSubTeleportTo != local.GenSubTeleportTo) return "GenData.GenSubTeleportTo";
        if (host.AltarItemGroup != local.AltarItemGroup) return "GenData.AltarItemGroup";
        if (host.BrLegendaryMultiTreasure != local.BrLegendaryMultiTreasure) return "GenData.BrLegendaryMultiTreasure";
        if (host.Broken != local.Broken) return "GenData.Broken";
        if (host.Cells != local.Cells) return "GenData.Cells";
        if (host.DoorCost != local.DoorCost) return "GenData.DoorCost";
        if (host.DoorCurse != local.DoorCurse) return "GenData.DoorCurse";
        if (host.FlaskRefill != local.FlaskRefill) return "GenData.FlaskRefill";
        if (host.ForcedMerchantType != local.ForcedMerchantType) return "GenData.ForcedMerchantType";
        if (host.IsCliffPath != local.IsCliffPath) return "GenData.IsCliffPath";
        if (host.ItemInWall != local.ItemInWall) return "GenData.ItemInWall";
        if (host.ItemLevelBonus != local.ItemLevelBonus) return "GenData.ItemLevelBonus";
        if (host.KillsMultiTreasure != local.KillsMultiTreasure) return "GenData.KillsMultiTreasure";
        if (host.Locked != local.Locked) return "GenData.Locked";
        if (host.MaxPerks != local.MaxPerks) return "GenData.MaxPerks";
        if (!Nullable.Equals(host.Mins, local.Mins)) return "GenData.Mins";
        if (host.NoHealingShop != local.NoHealingShop) return "GenData.NoHealingShop";
        if (host.TimedMultiTreasure != local.TimedMultiTreasure) return "GenData.TimedMultiTreasure";
        var a = host.ZDoorType;
        var b = local.ZDoorType;
        if (a == null || b == null) return a == b ? null : "GenData.ZDoorType";
        if (a.RawIndex != b.RawIndex) return "GenData.ZDoorType.RawIndex";
        if (a.IntParam0 != b.IntParam0) return "GenData.ZDoorType.IntParam0";
        return a.DoubleParam0.Equals(b.DoubleParam0) ? null : "GenData.ZDoorType.DoubleParam0";
    }
}
