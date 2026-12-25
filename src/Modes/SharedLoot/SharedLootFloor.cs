using System.Text.Json.Nodes;
using dc;
using dc.en.inter;
using dc.en.loot;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class SharedLootRun
{
    // Explicit, game-thread QA read. Enumerate the level itself, including unbound
    // actors. Query the host ledger independently with the occurrence IDs requested.
    internal static string ObserveFloor(bool host, int x, int y, string[] ids)
    {
        var run = ProbeRun(host);
        if (ids.Length > LootWire.MaxOutbox) throw new ArgumentOutOfRangeException(nameof(ids));
        var actors = new JsonArray();
        var entities = run.level!.entities;
        for (int i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not Entity e || e.destroyed || System.Math.Abs((long)e.cx-x) > 2 || System.Math.Abs((long)e.cy-y) > 2) continue;
            var (kind,value) = e switch
            {
                GoldOre g => ("Gold",g.value), Gem g => ("Gem",run.native.GemAmount(g)),
                GenericCell c => ("Cell",c.value), ItemDrop d => (LootEquipment.IsTreasure(d.item) ? "Treasure" : "Equipment",0), _ => ("",0)
            };
            if (kind.Length == 0) continue;
            run.native.TryOccurrence(e,out var id);
            var observed = new JsonObject { ["uid"]=e.__uid, ["pointer"]=e.HashlinkPointer.ToInt64(), ["kind"]=kind,
                ["x"]=e.cx, ["y"]=e.cy, ["value"]=value, ["id"]=id };
            if (e is Gem gem) observed["nativeValue"] = gem.value;
            actors.Add(observed);
        }
        var ledger = new JsonArray();
        if (host) foreach (var id in ids)
        {
            if (run.channel.Ledger == null || !run.channel.Ledger.TryGet(id,out var entry))
                throw new InvalidDataException("missing host ledger occurrence " + id);
            ledger.Add(new JsonObject { ["id"]=entry.Id, ["kind"]=entry.Kind.ToString(), ["state"]=entry.State.ToString() });
        }
        return new JsonObject { ["scope"]=run.channel.Scope, ["role"]=host ? "host" : "client",
            ["x"]=x, ["y"]=y, ["actors"]=actors, ["ledger"]=ledger }.ToJsonString();
    }
}
