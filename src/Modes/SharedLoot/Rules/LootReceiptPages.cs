namespace TwinCells.Modes.SharedLoot;

// Wire numbers are bounded and may arrive out of order. Growing a dictionary of
// full receipts copies every earlier decision on the game thread. Here a first
// insertion touches at most two arrays of 32 references, even for a sparse peer.
internal sealed class LootReceiptPages<T>(int capacity) where T : class
{
    private readonly T?[][][] groups = new T?[(capacity+1023)/1024][][];
    internal int Count { get; private set; }

    internal T? Get(int index) => (uint)index < capacity
        ? groups[index >> 10]?[(index >> 5) & 31]?[index & 31] : null;

    internal void Add(int index,T value)
    {
        if ((uint)index >= capacity) throw new ArgumentOutOfRangeException(nameof(index));
        var group = groups[index >> 10] ??= new T?[32][];
        var page = group[(index >> 5) & 31] ??= new T?[32];
        if (page[index & 31] != null) throw new InvalidOperationException("duplicate receipt");
        page[index & 31] = value;
        Count++;
    }

    internal void Clear() { Array.Clear(groups); Count = 0; }
}
