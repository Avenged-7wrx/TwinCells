// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace TwinCells.Modes.SharedLoot;

// The pinned LootGen.initDoubleUps (#19024, ops83-225) favors a pair excluding the strongest stat:
// initial in-build/off-build weights 10/100, +40 to in-build after an off-build roll, off-build *3 after in-build.
// Keep this bookkeeping private to the feature; never consume or reseed the game's world RNG.
internal sealed class ScrollRules
{
    int InBuild = 10, OffBuild = 100;
    public int[] Checkpoint() => new[]
    {
        InBuild,
        OffBuild
    };
    public static bool TryRestore(int[]? state, [NotNullWhen(true)] out ScrollRules? rules)
    {
        rules = null;
        if (state == null || state.Length != 2 || state[0] < 10 || state[0] > 100000000 || state[1] < 100 || state[1] > 100000000)
            return false;
        rules = new ScrollRules
        {
            InBuild = state[0],
            OffBuild = state[1]
        };
        return true;
    }

    public static bool Dual(string? kind) => kind == "BTUp" || kind == "BSUp" || kind == "TSUp";
    public static bool Scroll(string? kind) => Dual(kind) || kind == "AnyUp" || kind == "AllUp" || kind == "BrutalityUp" || kind == "TacticUp" || kind == "SurvivalUp" || kind == "QuarterUp";
    public string Choose(string? occurrence, int member, int brutality, int tactics, int survival)
    {
        if (string.IsNullOrEmpty(occurrence) || member < 1 || member > 2 || brutality < 0 || tactics < 0 || survival < 0)
            throw new ArgumentException("Invalid scroll context");
        int max = Math.Max(brutality, Math.Max(tactics, survival));
        var favored = new List<string>(3);
        var ordinary = new List<string>(3);
        foreach (var pair in new[]
        {
            ("TSUp", brutality == max),
            ("BSUp", tactics == max),
            ("BTUp", survival == max)
        }

        )
            if (pair.Item2)
                favored.Add(pair.Item1);
            else
                ordinary.Add(pair.Item1);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(occurrence + ":scroll:" + member));
        uint roll = (uint)hash[0] | (uint)hash[1] << 8 | (uint)hash[2] << 16 | (uint)hash[3] << 24;
        var pool = favored;
        if (ordinary.Count != 0)
        {
            if (roll % (uint)(InBuild + OffBuild) < InBuild)
            {
                pool = ordinary;
                OffBuild = Math.Min(100000000, OffBuild * 3);
            }
            else
                InBuild = Math.Min(100000000, InBuild + 40);
        }

        return pool[hash[4] % pool.Count];
    }
}
