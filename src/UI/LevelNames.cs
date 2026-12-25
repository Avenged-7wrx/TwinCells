// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The game's own name of a level, in the game's language: Data.level name through Lang.t, as HUD.initSpeedrunPanel #5295 and
// Exit.getDestName #9948 write it. Main thread only.
using System;
using Hashlink.Proxy.Objects;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using LevelInfo = Hashlink.Virtuals.virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_;

namespace TwinCells.UI;

internal static class LevelNames
{
    /// <summary>The id itself when the game does not know the level.</summary>
    internal static string Of(string id)
    {
        try
        {
            // IndexId.initSheet #6104 stores the JSON DynObj itself. StringMap.get returns
            // it through GetProxy<object>, which leaves HashlinkDynObj unwrapped.
            var row = dc.Data.Class.level?.byId?.get(id.AsHaxeString());
            if (row is HashlinkDynObj raw) row = raw.AsHaxe<HaxeDynObj>();
            var info = row as LevelInfo ?? (row as HaxeDynObj)?.ToVirtual<LevelInfo>();
            if (info?.name is { } name && dc.Lang.Class.t?.get(name, null)?.ToString() is { Length: > 0 } text) return text;
        }
        catch (Exception) { }
        return id;
    }
}
