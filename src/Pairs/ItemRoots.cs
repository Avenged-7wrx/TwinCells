using dc.tool;
using Serializable = Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_;
using Serializer = dc.hxbit.Serializer;

namespace TwinCells.Pairs;

// The one item-root walker shared by PAIR inventory restore and the shared-loot equipment image.
// Breadth-first over pairedItem then altItem, deduplicated by native pointer at discovery. This is the
// first-visit order of the former NativeHero.Unpack queue and of the former LootEquipment.Pack table.
internal static class ItemRoots
{
    internal static List<InventItem> Walk(ReadOnlySpan<InventItem> roots, int limit, string message)
    {
        var nodes = new List<InventItem>(Math.Min(limit, 16));
        // Eight equipment nodes are compared directly. Inventories use a pointer set.
        var seen = limit > 16 ? new HashSet<IntPtr>() : null;
        // A null root fails as it did in the former restore queue.
        foreach (var root in roots) Add(nodes, seen, root, limit, message);
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.pairedItem is { } paired) Add(nodes, seen, paired, limit, message);
            if (node.altItem is { } alternate) Add(nodes, seen, alternate, limit, message);
        }
        return nodes;
    }

    private static void Add(List<InventItem> nodes, HashSet<IntPtr>? seen, InventItem item, int limit, string message)
    {
        var pointer = item.HashlinkPointer;
        if (seen != null) { if (seen.Contains(pointer)) return; }
        else if (IndexOf(nodes, pointer) >= 0) return;
        if (nodes.Count == limit) throw new InvalidDataException(message);
        seen?.Add(pointer);
        nodes.Add(item);
    }

    internal static int IndexOf(List<InventItem> nodes, IntPtr pointer)
    {
        for (int i = 0; i < nodes.Count; i++) if (nodes[i].HashlinkPointer == pointer) return i;
        return -1;
    }

    // Serialized or published identities belong to another machine. Give each node a fresh
    // permanent id in this world's namespace, in walk order, before anything attaches it to a hero.
    internal static void Fresh(InventItem item, GameData data, Serializer? remap = null)
    {
        remap?.remap(item.ToVirtual<Serializable>());
        item.permanentId = data.getNextItemPermanentId();
    }

    internal static void Reidentify(List<InventItem> nodes, GameData data, Serializer? remap)
    {
        foreach (var item in nodes) Fresh(item, data, remap);
    }
}
