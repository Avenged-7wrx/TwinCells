// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The game's current language, read live as the Alpha2 LobbyText does (dc.Lang.LANG). Main thread only: it reads a
// Haxe global. The decision itself is the pure PeerCompat.IsRussianLanguageId.
using System;
using TwinCells.Compat;

namespace TwinCells.UI
{
    internal static class GameLanguage
    {
        public static bool IsRussian()
        {
            try
            {
                return PeerCompat.IsRussianLanguageId(dc.Lang.Class.LANG?.ToString());
            }
            catch
            {
                return false;
            }
        }

        // For a line that appears between texts of the packaged language files. Those have Spanish and Chinese too.
        public static string Pick(string en, string ru, string es, string zh)
        {
            if (IsRussian()) return ru;
            try
            {
                return dc.Lang.Class.LANG?.ToString() switch
                {
                    "es" or "es-es" => es,
                    "zh" => zh,
                    _ => en
                };
            }
            catch
            {
                return en;
            }
        }
    }
}
