// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;

namespace TwinCells.Platform.Haptics;

internal readonly record struct PadBinding(int Action, int A, int B, int C)
{
    internal bool Uses(int code) => A == code || B == code || C == code;
}

internal readonly record struct TriggerBindings(int? Left, int? Right);

internal sealed class TriggerBindingCache
{
    internal bool NeedsRefresh { get; private set; } = true;
    internal TriggerBindings Bindings { get; private set; }

    internal void Invalidate() => NeedsRefresh = true;

    // Rows are effective gameplay actions. A repeated code on the same action is harmless.
    internal bool Refresh(ReadOnlySpan<PadBinding> rows)
    {
        if (!NeedsRefresh)
            return false;

        Bindings = new TriggerBindings(Resolve(rows, 6), Resolve(rows, 7));
        NeedsRefresh = false;
        return true;
    }

    private static int? Resolve(ReadOnlySpan<PadBinding> rows, int code)
    {
        int? action = null;
        foreach (var row in rows)
        {
            if (row.Action < 0 || !row.Uses(code))
                continue;
            if (action.HasValue && action != row.Action)
                return null;
            action = row.Action;
        }
        return action;
    }
}

internal readonly record struct SkillSlot(int Action, bool Equipped, bool Usable, bool Ready)
{
    internal bool IsReady(int? action) => Action == action && Equipped && Usable && Ready;
}

[Flags]
internal enum TriggerSides : byte
{
    None = 0,
    Right = 0x04,
    Left = 0x08,
    Both = Left | Right,
}

internal readonly record struct TriggerChange(TriggerSides Sides, TriggerSides Stiff);

internal sealed class TriggerPolicy
{
    private TriggerSides _stiff;

    // Slot order is independent of the player's trigger bindings.
    internal TriggerChange Update(TriggerBindings bindings, SkillSlot first, SkillSlot second)
    {
        TriggerSides stiff = TriggerSides.None;
        if (first.IsReady(bindings.Left) || second.IsReady(bindings.Left))
            stiff |= TriggerSides.Left;
        if (first.IsReady(bindings.Right) || second.IsReady(bindings.Right))
            stiff |= TriggerSides.Right;
        return Change(stiff);
    }

    internal TriggerChange Clear() => Change(TriggerSides.None);

    private TriggerChange Change(TriggerSides stiff)
    {
        var changed = _stiff ^ stiff;
        _stiff = stiff;
        return new TriggerChange(changed, stiff & changed);
    }
}
