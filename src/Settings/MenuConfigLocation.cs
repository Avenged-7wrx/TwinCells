// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Location of the lobby menu config (user name, last IP and port, player id). The base mod keeps it at
// (game root)/mods/DeadCellsMultiplayerMod/config.json (outside coremod; VERIFIED on the audit copies). Twin Cells
// writes (game root)/mods/TwinCells/config.json. Until that file exists, the old one is READ (never written), so the
// remembered name, address and player id carry over; the first save creates the new file and the old one is never
// read again. Pure: tests/offline/SettingsImportTests.cs runs it.
using System.IO;
using TwinCells.Compat;
using TwinCells.Identity;

namespace TwinCells.Settings
{
    public static class MenuConfigLocation
    {
        public const string FileName = "config.json";

        /// <summary>(root)/mods/TwinCells/config.json: the only file Twin Cells writes.</summary>
        public static string WritePath(string gameRoot)
            => Path.Combine(gameRoot, "mods", Product.MenuConfigFolderName, FileName);

        /// <summary>(root)/mods/DeadCellsMultiplayerMod/config.json: read-only fallback.</summary>
        public static string LegacyPath(string gameRoot)
            => Path.Combine(gameRoot, "mods", LegacyNames.BaseMod, FileName);

        /// <summary>
        /// The file to read: ours when it exists, else the legacy one when that exists, else null (start with defaults).
        /// </summary>
        public static string? ChooseReadPath(string writePath, bool writePathExists, string legacyPath, bool legacyPathExists)
        {
            if (writePathExists)
                return writePath;
            return legacyPathExists ? legacyPath : null;
        }
    }
}
