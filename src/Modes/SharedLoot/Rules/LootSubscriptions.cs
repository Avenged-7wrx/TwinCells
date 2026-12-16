namespace TwinCells.Modes.SharedLoot;

internal sealed class LootSubscriptions(params (Action Add, Action Remove)[] hooks)
{
    internal int Count { get; private set; }

    internal void Install(bool deferRollback = false)
    {
        if (Count != 0) return;
        try
        {
            while (Count < hooks.Length)
            {
                hooks[Count].Add();
                Count++;
            }
        }
        catch { if (!deferRollback) Remove(); throw; }
    }

    internal void Remove()
    {
        while (Count > 0)
        {
            hooks[Count - 1].Remove();
            Count--;
        }
    }
}
