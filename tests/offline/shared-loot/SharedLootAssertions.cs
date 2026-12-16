// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System.Diagnostics.CodeAnalysis;

namespace TwinCells.Tests.Offline;

internal static class SharedLootAssertions
{
    internal static void Need([DoesNotReturnIf(false)] bool condition, string message = "assertion failed")
        => TestContext.True(condition, message);
}
