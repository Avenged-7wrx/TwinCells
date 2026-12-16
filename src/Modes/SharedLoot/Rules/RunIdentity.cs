// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System.Diagnostics.CodeAnalysis;

namespace TwinCells.Modes.SharedLoot;

internal static class RunIdentity
{
    internal static bool Valid([NotNullWhen(true)] string? value)
    {
        if (value is not { Length: 32 }) return false;
        foreach (char character in value)
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
}
