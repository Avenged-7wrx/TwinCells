// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The legacy identifiers Twin Cells still has to name (project plan section 3, legacy identifier allowlist; gate G6).
// Every string literal that contains the old mod name lives here, except the gettext domain, which stays at its
// original site (legacy/Tools/MultiplayerUILang.cs). build/gates/G6.ps1 fails on any other occurrence.
// Pure constants: no game, DCCM or Steam types.
namespace TwinCells.Compat
{
    public static class LegacyNames
    {
        /// <summary>
        /// The community base mod (DeadCellsMultiplayerMod 0.5.1, MIT, (c) 2025 Alexey): its DCCM modinfo name, its
        /// assembly name, and its lobby menu config folder (game root)/mods/&lt;name&gt;/config.json.
        /// Allowlisted for coexistence detection (legacy guard) and the read-only menu config fallback.
        /// </summary>
        public const string BaseMod = "DeadCellsMultiplayerMod";

        /// <summary>The Alpha2 Harmony pack (Twin Cells Alpha2): folder and assembly name.</summary>
        public const string Pack = "CoopPack";

        /// <summary>The paused "Shared Loot" mode build of Alpha2: folder and assembly name.</summary>
        public const string Mode = "CoopTwinCells";

        /// <summary>
        /// DCCM config name of the base mod settings: coremod/config/DeadCellsMultiplayerMod.MultiplayerSettings.json.
        /// Source of the one-time read-only settings import (decision D6, project plan section 5.8). Never opened for writing.
        /// </summary>
        public const string SettingsConfigName = "DeadCellsMultiplayerMod.MultiplayerSettings";

        /// <summary>File name of <see cref="SettingsConfigName"/> in coremod/config (DCCM adds ".json").</summary>
        public const string SettingsFileName = "DeadCellsMultiplayerMod.MultiplayerSettings.json";

        /// <summary>
        /// The mods whose presence keeps Twin Cells from installing anything, by DCCM modinfo name or assembly name
        /// (not by folder name: DCCM identifies a mod by its modinfo, review R1-2). The base mod and both Alpha2 builds
        /// first, then the standalone Coop fix mods of 2026-11-08..10 (Alpha1 era), which all depend on the base mod
        /// assembly (review R2-3). CoopSteamInviteWorker is the second assembly of CoopSteamInviteFix.
        /// </summary>
        public static readonly string[] GuardedMods =
        {
            BaseMod, Pack, Mode,
            "CoopSyncFixes", "CoopNetworkFixes", "CoopFlintFix", "CoopInventoryFix", "CoopMobRegistrationFix", "CoopReviveFix",
            "CoopRuneDropFix", "CoopShrineFix", "CoopShrineDeathFix", "CoopSteamInviteFix", "CoopSteamInviteWorker",
            "CoopSessionRecorder", "CoopProbe",
        };

        /// <summary>
        /// A mod that declares a modinfo dependency on one of these, or an assembly that references one of them, is
        /// built on the old mod and is treated as legacy whatever its name (review R2-3).
        /// </summary>
        public static readonly string[] DependencyMarkers = { BaseMod, Pack, "CoopSyncFixes" };
    }
}
