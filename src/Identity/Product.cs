// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// One place for the product identity (project plan section 3). Pure constants: no game, DCCM or Steam types, so the offline
// tests compile this file as is. BuildInfo, the settings storage, the menu config, the auto-start mutex and the Steam
// lobby keys read their values from here.
namespace TwinCells.Identity
{
    public static class Product
    {
        /// <summary>DCCM modinfo name and mod folder name (coremod/mods/TwinCells).</summary>
        public const string Name = "TwinCells";

        /// <summary>SemVer of this build. build/build.ps1 checks that it equals build/version.txt.</summary>
        public const string Version = "0.3.0-alpha.0";

        /// <summary>Build field of the handshake (HELLO|100|TwinCells-...) and of the Steam lobby keys.</summary>
        public const string Build = Name + "-" + Version;

        /// <summary>
        /// Network protocol. Deliberately far from the 0.5.1 / Alpha2 value 19, so every older peer refuses us on the
        /// protocol number before it looks at anything else (project plan section 5.6).
        /// </summary>
        public const int Protocol = 100;

        /// <summary>DCCM config name: coremod/config/TwinCells.Settings.json.</summary>
        public const string SettingsConfigName = Name + ".Settings";

        /// <summary>Folder of the lobby menu config: (game root)/mods/TwinCells/config.json.</summary>
        public const string MenuConfigFolderName = Name;

        /// <summary>Named mutex of the auto-start window guard.</summary>
        public const string AutoStartMutexName = Name + ".AutoStart";

        /// <summary>Source marker printed at start-up ("[NetMod] Source build: ...").</summary>
        public const string SourceMarker = Build + "-p100";
    }
}
