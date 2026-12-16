using dc;

namespace TwinCells.Modes.SharedLoot;

// A producer's child slots pair in FIFO order, including a divergent local roll or
// a slot whose actor was already picked up. Anonymous rolls still require the whole payload.
internal sealed class LootMatches
{
    private sealed class Slot(LootSpawn key,Entity actor,(IntPtr,int) identity,long order)
    {
        internal readonly LootSpawn Key = key;
        internal readonly Entity Actor = actor;
        internal readonly (IntPtr,int) Identity = identity;
        internal readonly long Order = order;
        internal LinkedListNode<Slot> Group = null!, All = null!;
    }
    private readonly Dictionary<LootSpawn,LinkedList<Slot>> groups = new();
    private readonly Dictionary<(IntPtr,int),Slot> actors = new();
    private readonly LinkedList<Slot> all = new();
    internal long Last { get; private set; }

    private static LootSpawn Key(LootSpawn s) => s.Producer == null ? s : new LootSpawn { Producer = s.Producer };
    internal bool Contains(Entity e) => actors.ContainsKey((e.HashlinkPointer,e.__uid));
    internal void Add(LootSpawn s, Entity e)
    {
        if (all.Count >= LootLedger.MaxWorldRequests) throw new InvalidDataException("loot matching capacity");
        var key = Key(s);
        if (!groups.TryGetValue(key,out var group)) groups.Add(key, group = new());
        var identity = (e.HashlinkPointer,e.__uid);
        var slot = new Slot(key,e,identity,++Last);
        slot.Group = group.AddLast(slot);
        slot.All = all.AddLast(slot);
        actors.Add(identity,slot);
    }
    internal Entity? Take(LootSpawn s) =>
        groups.TryGetValue(Key(s),out var group) ? Unlink(group.First!.Value) : null;

    internal Entity? TakeThrough(long limit) =>
        all.First is { Value: var slot } && slot.Order <= limit ? Unlink(slot) : null;

    // A tagged slot survives destruction until the other producer callback arrives.
    internal void Destroyed((IntPtr,int) actor)
    {
        if (actors.TryGetValue(actor,out var slot) && slot.Key.Producer == null) Unlink(slot);
    }

    private Entity Unlink(Slot slot)
    {
        var group = slot.Group.List!;
        group.Remove(slot.Group);
        if (group.Count == 0) groups.Remove(slot.Key);
        all.Remove(slot.All);
        actors.Remove(slot.Identity);
        return slot.Actor;
    }
}
