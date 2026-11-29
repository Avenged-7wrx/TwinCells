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
    }
}
