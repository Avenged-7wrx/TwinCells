using System;
using System.Collections.Generic;
using dc.hxd.fmt.pak;
using dc.level;
using dc.sys.io;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Modules;
using ModCore.Storage;
using ModCore.Utilities;
using BiomeInfo = Hashlink.Virtuals.virtual_ambient_ambientScale_atlasName_camEffects_celShadow_cloud_commonAtlas_floorJunkDensity_floorStamps_fog_fogScale_glowData_id_lavaBg_lavaSurface_layers_lightColors_oneWayOpaque_reverbKind_reverbMix_scatterConf_smoke_smokeShader_uiProps_vegetation_vegetationRandScale_wallJunkDensity_water_waterLight_;
using LevelInfo = Hashlink.Virtuals.virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_;

namespace TwinCells.Loading;

internal static class NativeLevelAssets
{
    // Called on the game thread. Resolve only CDB fields and PAK directory metadata.
    internal static LevelAssetReadAhead.Job? Plan(string target, LevelMap? map)
    {
        var fs = FsPak.Instance.FileSystem;
        // Boot mounts res.pak first. Other PAKs can replace resources. Their offsets
        // are relative to different files and must never be used with this handle.
        if (fs?.files is not { length: > 0 } files || files.getDyn(0) is not FileInput basePak) return null;
        var data = dc.Data.Class;
        var info = map?.infos ?? (data.level?.byId?.get(target.AsHaxeString()) as HaxeDynObj)?.ToVirtual<LevelInfo>();
        if (info is null) return null;
        var biome = map?.biome ?? (data.biome?.byId?.get(info.biome) as HaxeDynObj)?.ToVirtual<BiomeInfo>();
        if (biome is null) return null;

        var ranges = new List<LevelAssetReadAhead.Range>();
        var basePointer = basePak.HashlinkPointer;
        if (basePointer == 0) return null;

        bool Add(string? path)
        {
            if (string.IsNullOrEmpty(path) || ranges.Count >= LevelAssetReadAhead.MaxRanges ||
                fs.dict?.get(path.AsHaxeString()) is not PakEntry entry) return false;
            if (entry.pak?.HashlinkPointer == basePointer && entry.file is { isDirectory: false, dataSize: > 0 } file &&
                entry.cachedBytes is null && entry.openedBytes is null)
            {
                var range = new LevelAssetReadAhead.Range(file.dataPosition, file.dataSize);
                if (!ranges.Contains(range)) ranges.Add(range);
            }
            return true; // An override or already cached entry still owns the native path.
        }

        void AddAtlas(string stem)
        {
            if (!Add(stem + ".atlas")) return;
            Add(stem + "_n.png");
            Add(stem + ".png");
            for (var index = 0; index < 4; index++)
            {
                Add($"{stem}{index}.png");
                Add($"{stem}_{index}.png");
            }
        }

        // AssetsLibManager.getLevel builds this path from the biome atlas name. The
        // same atlas provides the tileset and the biome's bg/ parallax tile frames.
        // A live level-cache entry already owns that atlas and its normal map.
        if (biome.atlasName?.ToString() is { Length: > 0 } atlasName)
        {
            var name = char.ToLowerInvariant(atlasName[0]) + atlasName.Substring(1);
            if (dc.Assets.Class.lib?.levelCache?.get(name.AsHaxeString()) is null)
                AddAtlas("atlas/" + name);
        }
        if (biome.commonAtlas is int commonAtlas && dc.Assets.Class.currentLevelCommonLoaded != commonAtlas &&
            dc.Assets.Class.getLevelCommonAtlasPath(commonAtlas)?.ToString() is { } commonPath &&
            commonPath.EndsWith(".atlas", StringComparison.Ordinal))
            AddAtlas(commonPath[..^6]);

        // These biome display constructors also load standalone background images.
        var biomeId = biome.id?.ToString();
        if (biomeId is "Sewer" or "Castle" or "Cavern") Add("rgbCloud.png");
        if (biomeId == "Cavern")
        {
            Add("scroller/cavern/archeSmallBg_0.png");
            Add("scroller/cavern/archeSmallBg_1.png");
            Add("scroller/cavern/archeSmallFg_0.png");
            Add("scroller/cavern/archeSmallFg_1.png");
        }

        void AddMusic(dc.String? id)
        {
            if (id is null) return;
            var music = MusicManager.Class;
            var name = music.extractMusicName(id);
            if (!Add(music.getMusicFilePath(name, null)?.ToString()))
                Add(music.getMusicFilePath(name, music.get_defaultFolder())?.ToString());
        }

        AddMusic(info.props?.musicIntro);
        AddMusic(info.props?.musicLoop);
        return ranges.Count == 0 ? null : new LevelAssetReadAhead.Job(FolderInfo.GameRoot.GetFilePath("res.pak"), ranges);
    }
}
