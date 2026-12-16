// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;

namespace TwinCells.Modes.SharedLoot;

// Pure rules for the separate shared challenge counter. Native personal kills,
// weapon bonuses and onMobDeath callbacks are not replayed or overwritten.
internal static class TeamRules
{
    public const int BossFailure = -99999, MaxCount = 1000000;
    public static bool Valid(int current, int maximum) => current >= BossFailure && current <= MaxCount && maximum >= BossFailure && maximum <= MaxCount;
    public static void Enemy(ref int current, ref int maximum)
    {
        if (!Valid(current, maximum) || current == MaxCount)
            throw new InvalidOperationException("Team challenge count bound exceeded");
        current++;
        maximum = Math.Max(maximum, current);
    }

    public static void Hit(ref int current, ref int maximum, bool boss)
    {
        if (!Valid(current, maximum))
            throw new InvalidOperationException("Invalid team challenge counters");
        current = boss ? BossFailure : 0;
        if (boss)
            maximum = BossFailure;
    }

    public static bool PreserveMainTransition(int nativeGroup, string? nativeId, bool bossRush) => nativeGroup == 1 || nativeId == "BossRushHUB" || bossRush;
    public static int DoorResult(string? kind, double threshold, int maximum, double hostSeconds)
    {
        if (threshold < 0 || threshold > MaxCount || !double.IsFinite(threshold) || !double.IsFinite(hostSeconds) || hostSeconds < 0 || maximum < BossFailure || maximum > MaxCount)
            throw new ArgumentException("Invalid native challenge decision inputs");
        if (kind == "kills" && threshold == Math.Truncate(threshold))
            return maximum >= threshold ? 1 : 2;
        if (kind == "time")
            return hostSeconds < threshold * 60 + 1 ? 1 : 2;
        throw new ArgumentException("Unsupported native challenge type");
    }
}
