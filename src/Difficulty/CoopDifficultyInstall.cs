// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using TwinCells.Platform;

namespace TwinCells.Difficulty;

internal static class CoopDifficultyInstall
{
    internal static int Install(Action subscribe)
    {
        HookHub.Begin(ModuleId.Difficulty);
        try
        {
            subscribe();
            var receipt = HookHub.Commit(ModuleId.Difficulty);
            if (receipt.Failure != null)
                throw new InvalidOperationException(receipt.Failure);
            return receipt.Hooks;
        }
        catch
        {
            HookHub.Rollback(ModuleId.Difficulty);
            throw;
        }
    }
}
