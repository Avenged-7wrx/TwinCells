using System.Buffers;
using System.Text.Json;
using dc.hl.types;
using dc.tool;
using ModCore.Utilities;
using TwinCells.Pairs;

namespace TwinCells.Modes.SharedLoot;

// A single equipment root with bounded alternate/paired item links. Wire links are local table indexes.
// The DTO has no native entity, serializer reference, UID, permanent id or wallet fields.
internal static class LootEquipment
{
    private sealed record Node(string Kind, int Level, int Ammo, int Slot, string[] Active, string[] Inactive, int Pair, int Alt);
    private const int MaxNodes = 8, MaxAffixes = 64;
    private static bool Token(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    private static dc.String? startItem;
    internal static bool Eligible(InventItem? item) =>
        item?.kind is InventItemKind.Weapon or InventItemKind.Active or InventItemKind.Talisman &&
        !item.overridedMoneyValue.HasValue && !item.hasAffix(startItem ??= "StartItem".AsHaxeString());

    // Gems from MinorGem to LegendGem, gold bars and the cursed artefact (data.cdb group PreciousLoot). Hero.pickItem never puts
    // one into the inventory: Hero.applyItemPickEffect pays its price at once.
    internal static bool IsTreasure(InventItem? item) => item?.kind is InventItemKind.PreciousLoot;

    // Level.attachRoomLoots passes FreeItem's item straight to the native ItemDrop
    // constructor. Keep the generation descriptor on the map when native pickItem
    // transfers the physical drop into a slot (possibly via a replacement menu).
    internal static void DetachRoomItem(dc.en.inter.ItemDrop drop, dc.pr.Game game)
    {
        var rooms = drop._level.map?.rooms;
        if (rooms == null || rooms.length == 0) return;
        var item = drop.item;
        var pending = new Stack<dc.level.Room>();
        var visited = new HashSet<IntPtr>();
        void Visit(ArrayObj? list)
        {
            for (int i = 0; list != null && i < list.length; i++)
                if (list.getDyn(i) is dc.level.Room room && visited.Add(room.HashlinkPointer))
                    pending.Push(room);
        }
        Visit(rooms);
        while (pending.TryPop(out var room))
        {
            var loots = room.loots;
            for (int i = 0; loots != null && i < loots.length; i++)
                if (loots.getDyn(i) is dc.level.RoomLoot.FreeItem entry &&
                    entry.Param2?.HashlinkPointer == item.HashlinkPointer)
                {
                    // Same bounded graph and fresh identities as a materialized peer
                    // item. Keep the actor used by the occurrence and the menu.
                    drop.item = Unpack(Pack(item), game);
                    return;
                }
            Visit(room.children);
        }
    }

    private static string[] Affixes(ArrayObj values)
    {
        if (values == null || values.length is < 0 or > MaxAffixes) throw new InvalidDataException("item affixes");
        var result = new string[values.length];
        for (int i = 0; i < result.Length; i++) result[i] = ((dc.String)values.getDyn(i)).ToString();
        return result;
    }

    private static void Validate(Node[] nodes)
    {
        if (nodes.Length is < 1 or > MaxNodes) throw new InvalidDataException("item node count");
        foreach (var n in nodes)
            if (n == null || !Token(n.Kind) || n.Level is < -1 or > 1000 || n.Ammo is < -1 or > 100000 ||
                n.Slot is < -1 or > 1024 || n.Active is not { Length: <= MaxAffixes } || n.Inactive is not { Length: <= MaxAffixes } ||
                !n.Active.All(Token) || !n.Inactive.All(Token) || n.Pair < -1 || n.Pair >= nodes.Length || n.Alt < -1 || n.Alt >= nodes.Length)
                throw new InvalidDataException("item fields");
        var reached = new HashSet<int>();
        void Visit(int i) { if (i >= 0 && reached.Add(i)) { Visit(nodes[i].Pair); Visit(nodes[i].Alt); } }
        Visit(0);
        if (reached.Count != nodes.Length) throw new InvalidDataException("disconnected item graph");
    }

    // Game thread only. The writer and its buffer are reused across publications.
    private static readonly ArrayBufferWriter<byte> output = new(1024);
    private static readonly Utf8JsonWriter json = new(output);

    internal static string Pack(InventItem root)
    {
        // A gem is worth the price of its kind. Nothing else about it can differ.
        if (IsTreasure(root)) return Write([new(root.getItemKind().ToString(), 0, 0, -1, [], [], -1, -1)]);
        var items = ItemRoots.Walk(new ReadOnlySpan<InventItem>(in root), MaxNodes, "item graph bound");
        var nodes = new Node[items.Count];
        for (int i = 0; i < nodes.Length; i++)
        {
            var n = items[i];
            nodes[i] = new(n.getItemKind().ToString(), n._itemLevel, n.ammo, n.posID,
                Affixes(n.affixes), Affixes(n.inactiveAffixes), Index(items, n.pairedItem), Index(items, n.altItem));
        }
        return Write(nodes);
    }

    private static string Write(Node[] nodes)
    {
        Validate(nodes);
        output.ResetWrittenCount();
        json.Reset(output);
        // Byte-identical to System.Text.Json's default serialization of Node[]: declaration order,
        // compact, and Validate admits only ASCII letters, digits and '_' in strings (no escapes).
        json.WriteStartArray();
        foreach (var n in nodes)
        {
            json.WriteStartObject();
            json.WriteString("Kind", n.Kind);
            json.WriteNumber("Level", n.Level);
            json.WriteNumber("Ammo", n.Ammo);
            json.WriteNumber("Slot", n.Slot);
            WriteList("Active", n.Active);
            WriteList("Inactive", n.Inactive);
            json.WriteNumber("Pair", n.Pair);
            json.WriteNumber("Alt", n.Alt);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.Flush();
        if (output.WrittenCount > LootWire.ItemBytes) throw new InvalidDataException("item bytes");
        return Convert.ToBase64String(output.WrittenSpan);
    }

    private static int Index(List<InventItem> items, InventItem? item) =>
        item == null ? -1 : ItemRoots.IndexOf(items, item.HashlinkPointer);

    private static void WriteList(string name, string[] values)
    {
        json.WriteStartArray(name);
        foreach (var v in values) json.WriteStringValue(v);
        json.WriteEndArray();
    }

    internal static InventItem Unpack(string image, dc.pr.Game game, bool treasure = false)
    {
        if (!LootWire.IsItem(image)) throw new InvalidDataException("item image");
        Span<byte> bytes = stackalloc byte[LootWire.ItemBytes];
        if (!Convert.TryFromBase64String(image, bytes, out int size)) throw new InvalidDataException("item image");
        var nodes = Read(bytes[..size]);
        Validate(nodes);
        var items = new InventItem[nodes.Length];
        if (treasure)
        {
            var gem = InventItem.Class.fromItem.Invoke(nodes[0].Kind.AsHaxeString(), null);
            if (nodes.Length != 1 || !IsTreasure(gem) || gem.getItemKind().ToString() != nodes[0].Kind)
                throw new InvalidDataException("unknown treasure kind");
            ItemRoots.Fresh(gem, game.data);
            return gem;
        }
        for (int i = 0; i < nodes.Length; i++)
        {
            var n = nodes[i];
            var item = InventItem.Class.fromItem.Invoke(n.Kind.AsHaxeString(), null);
            if (item?.kind is not (InventItemKind.Weapon or InventItemKind.Active or InventItemKind.Talisman) ||
                item.getItemKind().ToString() != n.Kind) throw new InvalidDataException("unknown equipment kind");
            item._itemLevel = n.Level;
            item.ammo = n.Ammo;
            item.posID = n.Slot;
            ItemRoots.Fresh(item, game.data);
            item.affixes = NativeHero.Strings(n.Active);
            item.inactiveAffixes = NativeHero.Strings(n.Inactive);
            items[i] = item;
        }
        for (int i = 0; i < nodes.Length; i++)
        {
            items[i].pairedItem = nodes[i].Pair < 0 ? null! : items[nodes[i].Pair];
            items[i].altItem = nodes[i].Alt < 0 ? null! : items[nodes[i].Alt];
        }
        return items[0];
    }

    // Strict reader: exactly one array of at most eight objects, each with the eight members
    // exactly once in any order, integers only, string lists of at most 64, nothing after the array.
    private static Node[] Read(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = 3 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) throw Malformed();
        var nodes = new List<Node>(2);
        while (true)
        {
            if (!reader.Read()) throw Malformed();
            if (reader.TokenType == JsonTokenType.EndArray) break;
            if (reader.TokenType != JsonTokenType.StartObject || nodes.Count == MaxNodes) throw Malformed();
            nodes.Add(ReadNode(ref reader));
        }
        // Trailing data after the single array is refused (whitespace only ends the value).
        if (reader.Read()) throw Malformed();
        return nodes.ToArray();
    }

    private static Node ReadNode(ref Utf8JsonReader reader)
    {
        string? kind = null; string[]? active = null, inactive = null;
        int level = 0, ammo = 0, slot = 0, pair = 0, alt = 0, seen = 0;
        while (true)
        {
            if (!reader.Read()) throw Malformed();
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName) throw Malformed();
            int member = reader.ValueTextEquals("Kind") ? 0 : reader.ValueTextEquals("Level") ? 1 :
                reader.ValueTextEquals("Ammo") ? 2 : reader.ValueTextEquals("Slot") ? 3 :
                reader.ValueTextEquals("Active") ? 4 : reader.ValueTextEquals("Inactive") ? 5 :
                reader.ValueTextEquals("Pair") ? 6 : reader.ValueTextEquals("Alt") ? 7 : -1;
            if (member < 0 || (seen & (1 << member)) != 0 || !reader.Read()) throw Malformed();
            seen |= 1 << member;
            switch (member)
            {
                case 0: kind = reader.TokenType == JsonTokenType.String ? reader.GetString() : throw Malformed(); break;
                case 4: active = ReadList(ref reader); break;
                case 5: inactive = ReadList(ref reader); break;
                default:
                    if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int value)) throw Malformed();
                    if (member == 1) level = value; else if (member == 2) ammo = value; else if (member == 3) slot = value;
                    else if (member == 6) pair = value; else alt = value;
                    break;
            }
        }
        if (seen != 0xFF) throw Malformed();
        return new(kind!, level, ammo, slot, active!, inactive!, pair, alt);
    }

    private static string[] ReadList(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw Malformed();
        var values = new List<string>();
        while (true)
        {
            if (!reader.Read()) throw Malformed();
            if (reader.TokenType == JsonTokenType.EndArray) return values.ToArray();
            if (reader.TokenType != JsonTokenType.String || values.Count == MaxAffixes) throw Malformed();
            values.Add(reader.GetString()!);
        }
    }

    private static InvalidDataException Malformed() => new("item image members");

}
