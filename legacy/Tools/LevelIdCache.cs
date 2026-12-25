// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using dc.pr;
using Hashlink.Proxy;

namespace DeadCellsMultiplayerMod.Tools
{
    // One live level on the game thread. Keep the untrimmed native spelling, including
    // whitespace. A level can acquire a different map when entering a sub-level.
    internal static class LevelIdCache
    {
        private static HashlinkObj? s_level, s_map;
        private static string? s_id;

        internal static string? Get(Level? level)
        {
            var map = level?.map;
            if (level == null || map == null)
                return null;

            // Alias proxies can share an owner. A recycled address has a new owner.
            var levelOwner = level.HashlinkObj;
            var mapOwner = map.HashlinkObj;
            if (levelOwner == null || levelOwner.HashlinkPointer == 0 ||
                mapOwner == null || mapOwner.HashlinkPointer == 0)
                return map.id?.ToString();

            if (ReferenceEquals(s_level, levelOwner) && ReferenceEquals(s_map, mapOwner))
                return s_id;

            var id = map.id?.ToString();
            if (id != null)
            {
                s_level = levelOwner;
                s_map = mapOwner;
                s_id = id;
            }
            return id;
        }

        internal static void Clear()
        {
            s_level = s_map = null;
            s_id = null;
        }
    }
}
