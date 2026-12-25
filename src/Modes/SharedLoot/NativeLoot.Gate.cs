using dc.en;
using dc.en.inter;
using dc.tool;

namespace TwinCells.Modes.SharedLoot;

// SL5 batch 1 witnesses. These three subscriptions are run-scoped like the rest of Hooks and only
// observe: they never veto, defer or change a native argument or result.
internal sealed partial class NativeLoot
{
    private int dropDepth;

    // ItemDrop.recycle (one caller: ItemDrop.onActivate). Its coins are created inside this bracket
    // by Loot.create + Entity.init and allocated to the recycler; Init reports them as children.
    private void Recycle(Hook_ItemDrop.orig_recycle orig, ItemDrop drop, Hero by)
    {
        var gate = LootGateway.Enter(GateEntry.Recycle, drop, by);
        // A granted sale stages its children first in Init. Other sales have no peer
        // occurrence: only their synchronous currency goes through the local wallet.
        using var scope = new MoneyDropScope(this);
        // The bracket always closes, so a failed native call cannot leave later coins attributed to it.
        try { orig(drop, by); }
        finally { LootGateway.Exit(in gate, drop, by); }
    }

    // Every ejection is dropAndUpdateItem(old) followed by new ItemDrop(level, hero.cx, hero.cy, old).init.
    // Only the outermost call arms the returned item, so a recursive paired drop counts once.
    private InventItem DropAndUpdate(Hook_Hero.orig_dropAndUpdateItem orig, Hero hero, InventItem item)
    {
        InventItem dropped;
        dropDepth++;
        try { dropped = orig(hero, item); }
        finally { dropDepth--; }
        if (dropDepth == 0) LootGateway.ArmEject(hero, item, dropped);
        return dropped;
    }

    private void AfterPick(Hook_Hero.orig_onAfterPickItem orig, Hero hero, InventItem item)
    {
        orig(hero, item);
        LootGateway.Completed(hero, item);
    }

    // Keyed by the gateway's single (pointer, UID) read of the actor.
    internal bool IsPersonal((IntPtr, int) key) => personal.Contains(key) || own.Contains(key);
    internal bool HasOccurrence((IntPtr, int) key) => occurrences.ContainsKey(key);

    // Live ownership is checked again at activation: a drop can become a stock or inventory alias after creation.
    internal bool StockAtActivation(ItemDrop drop) => Stock(drop);

    // v35 ItemDrop.onActivate #10050 op0..26 and recycle #10051 op0..27.
    // Cooldown.fastCheck uses the compiled integer key. The excluded map is
    // the pinned String global at index 5962. No native choice is opened here.
    internal static bool NoItemEffect(ItemDrop drop,Hero hero,GateAction action)
    {
        if (drop.destroyed || drop.life <= 0 || drop.pickLocked || drop.cd.fastCheck.exists(425721856)) return true;
        if (action == GateAction.PickUp) return !drop.item.isUsefulFor(hero);
        if (action != GateAction.Recycle || drop.longPressPickup || !drop.allowSale || !drop.item.canBeSold(null)) return true;
        var level = drop._level;
        return level.game.isScoring() || level.game.isTraining() || level.map.id.ToString() == "RichterCastle";
    }

    // DetachFloor replaces the replica table on every floor change, departure and quiesce; an item
    // intent opened under an earlier table belongs to a floor that no longer exists.
    internal object FloorToken => replicas;
}
