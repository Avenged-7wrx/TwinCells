using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.tool;
using TwinCells.Pairs;
using Game = dc.pr.Game;

namespace TwinCells.Modes.SharedLoot;

// The host arbitrates a shared occurrence before the native gateway records its local effects.
internal sealed partial class SharedLootRun
{
    private bool gatewayReleased;
    internal static SharedLootRun? Gate => current is { ending:null, gatewayReleased: false } run ? run : null;

    private const int ReceiptCapacity = 64, IntentCapacity = 16;
    // Process-wide so a ticket from an earlier run never matches a receipt of a later one.
    private static int gateOrder;
    private readonly GateReceipt[] receipts = new GateReceipt[ReceiptCapacity];
    private readonly GateIntent[] intents = new GateIntent[IntentCapacity];
    private int receiptCount, activeItem, recycleOrder, recycleChildren, recycleTotal, ejectCount, completedIntent;
    private readonly int[] ejections = new int[4];
    private int armedItemUid;
    private object? ejectFloor;
    private IntPtr ejectArmed, ejectOutgoing;

    private struct GateIntent
    {
        internal int Order;
        internal IntPtr Source, Item;
        internal int Uid, ItemUid;
        internal GateAction Action;
        internal object? Floor;
        internal ItemDrop? Drop;
    }

    internal bool Recycling => recycleOrder != 0;
    internal bool EjectArmed => ejectArmed != IntPtr.Zero;

    internal GateTicket GateEnter(GateEntry entry, dc.Entity actor, Hero? hero, bool longPress)
    {
        if (candidate != null)
        {
            try { if (TransactionContact(entry,actor,hero,longPress,out var ticket)) return ticket; }
            catch (Exception ex) { Fail(ex); return new(GateRoute.Denied,entry,GateAction.None,null,0,0,0,0); }
        }
        return NativeContact(entry,actor,hero,longPress);
    }

    internal GateTicket NativeContact(GateEntry entry, dc.Entity actor, Hero? hero, bool longPress)
    {
        // The SL4 admission answer, called once and in the same place as before.
        bool allowed = entry switch
        {
            GateEntry.Gold or GateEntry.Gem => BeforeMoneyPickup(actor),
            GateEntry.Cell => BeforeCellPickup((GenericCell)actor, hero!),
            GateEntry.Item => !native.Quarantined(actor) && !TicketPending((ItemDrop)actor),
            _ => true
        };
        try
        {
            if (entry == GateEntry.Recycle) return EnterRecycle((ItemDrop)actor, hero);
            var action = entry == GateEntry.Item ? LootGateway.ItemAction((ItemDrop)actor, longPress) : GateAction.PickUp;
            var key = (actor.HashlinkPointer, actor.__uid);
            if (allowed && TryLocal(hero, out _))
            {
                if (!net.IsHost) TakeAlone(actor, hero!, action);
                // Alone in a room that has not been published yet, the host takes a gem without the ledger.
                else if (action == GateAction.PickUp && actor is ItemDrop gem && LootEquipment.IsTreasure(gem.item) &&
                    !NativeLoot.NoItemEffect(gem, hero!, action)) native.TookTreasure(gem);
            }
            int order = NextOrder();
            if (!allowed)
            {
                Store(order, entry, action, GateRoute.Denied, key, 0, 0, default);
                return new(GateRoute.Denied, entry, action, null, 0, 0, order, 0);
            }
            var route = native.Enabled && native.HasOccurrence(key)
                ? actor is ItemDrop bound && native.StockAtActivation(bound) ? GateRoute.Excluded : GateRoute.Eligible
                : PairNativeDrops.OwnsActor(actor) ? GateRoute.PairOwned : native.IsPersonal(key) ? GateRoute.Personal
                : actor is ItemDrop ? GateRoute.Excluded : GateRoute.Native;
            if (entry == GateEntry.Item)
                return EnterItem((ItemDrop)actor,key,action,route,order);
            // A numeric witness is the local hero's own counters across orig, read for eligible shared actors only.
            int before = 0, combo = 0;
            Game? game = null;
            if (route == GateRoute.Eligible && TryLocal(hero, out var local))
            {
                game = local;
                if (entry == GateEntry.Cell) before = hero!.cells;
                else { before = game!.data.money; combo = hero!.goldCombo; }
            }
            Store(order, entry, action, route, key, 0, 0, default);
            return new(route, entry, action, game, before, combo, order, 0);
        }
        catch (Exception ex)
        {
            Fail(ex);
            return allowed ? default : new(GateRoute.Denied, entry, GateAction.None, null, 0, 0, 0, 0);
        }
    }

    // The guest is with the host on this floor and has no ticket for its loot yet. A coin waits for it, and so does a gem.
    // Native picks up most gems by themselves as soon as the hero stands on them (ItemDrop.fixedUpdate #10058 op1072..1217).
    private bool TicketPending(ItemDrop drop) => !net.IsHost && candidate != null && connection != null && !channel.Faulted &&
        !native.Enabled && !native.PartnerAway && LootEquipment.IsTreasure(drop.item) && !PairNativeDrops.OwnsActor(drop) &&
        !native.IsPersonal((drop.HashlinkPointer,drop.__uid));

    private GateTicket EnterItem(ItemDrop drop,(IntPtr,int) key,GateAction action,GateRoute route,int order)
    {
        int outer = activeItem;
        activeItem = order;
        ejectArmed = IntPtr.Zero;
        ejectCount = 0;
        // Completion can fire inside orig, so the intent opens first.
        int intent = route == GateRoute.Eligible && action != GateAction.None ? OpenIntent(drop,key,action,order) : 0;
        Store(order,GateEntry.Item,action,route,key,intent,0,default);
        return new(route,GateEntry.Item,action,null,0,0,order,outer);
    }

    private GateTicket EnterRecycle(ItemDrop drop, Hero? hero)
    {
        // ItemDrop.recycle has one caller, ItemDrop.onActivate; attach to that activation.
        var key = (drop.HashlinkPointer, drop.__uid);
        int parent = 0, intent = 0;
        var route = GateRoute.Native;
        var outer = receipts[activeItem & (ReceiptCapacity - 1)];
        if (activeItem != 0 && outer.Order == activeItem && outer.Actor == key.HashlinkPointer && outer.Uid == key.__uid)
        {
            parent = outer.Order;
            route = outer.Route;
            intent = outer.Intent;
        }
        Game? game = TryLocal(hero, out var local) ? local : null;
        int money = game?.data.money ?? 0;
        int order = NextOrder();
        Store(order, GateEntry.Recycle, GateAction.Recycle, route, key, intent, parent, default);
        int previous = recycleOrder;
        recycleOrder = order;
        recycleChildren = recycleTotal = 0;
        return new(route, GateEntry.Recycle, GateAction.Recycle, game, money, 0, order, previous);
    }

    internal void GateExit(in GateTicket ticket, dc.Entity actor, Hero? hero)
    {
        try
        {
            ref var receipt = ref receipts[ticket.Order & (ReceiptCapacity - 1)];
            bool live = receipt.Order == ticket.Order;
            bool economy = ticket.Route == GateRoute.Eligible;
            switch (ticket.Entry)
            {
                case GateEntry.Gold or GateEntry.Gem:
                    if (live && ticket.Game is { } game)
                    {
                        int money = game.data.money - ticket.Before, combo = hero!.goldCombo - ticket.Combo;
                        int value; bool flag;
                        if (actor is Gem gem) { value = native.GemAmount(gem); flag = gem.fromCombo; }
                        else { var gold = (GoldOre)actor; value = gold.value; flag = gold.fromCombo; }
                        receipt = receipt with { Witness = new(WitnessKind.Money, money, combo, 0, value, flag, 0, 0,
                            false, false, economy, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0) };
                    }
                    break;
                case GateEntry.Cell:
                    if (live && ticket.Game != null && actor is GenericCell cell)
                        receipt = receipt with { Witness = new(WitnessKind.Cells, 0, 0, hero!.cells - ticket.Before, cell.value, cell.disableStats,
                            0, 0, cell.destroyed, false, economy, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0) };
                    break;
                case GateEntry.Item:
                    if (activeItem == ticket.Order) activeItem = ticket.Outer;
                    int slot = FindIntent(ticket.Order);
                    bool gone = actor.destroyed;
                    // A recycle is synchronous: its intent ends with this activation either way.
                    if (slot >= 0 && ticket.Action == GateAction.Recycle && choiceContext == null) intents[slot] = default;
                    bool completed = ticket.Action == GateAction.Recycle ? gone && economy : completedIntent == ticket.Order;
                    if (live)
                        receipt = receipt with { Witness = new(WitnessKind.Item, 0, 0, 0, 0, false, 0, 0,
                            gone, completed, economy, ((ItemDrop)actor).item?.HashlinkPointer ?? IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0) };
                    break;
                case GateEntry.Recycle:
                    if (live)
                    {
                        bool sold = actor.destroyed;
                        int money = ticket.Game is { } g ? g.data.money - ticket.Before : 0;
                        receipt = receipt with { Witness = new(WitnessKind.Recycle, money, 0, 0, 0, false, recycleChildren, recycleTotal,
                            sold, sold, economy, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0) };
                    }
                    recycleOrder = ticket.Outer;
                    break;
            }
        }
        catch (Exception ex) { Fail(ex); }
    }

    // A coin created inside ItemDrop.recycle (Loot.create + init, then allocateTo the recycler).
    internal bool GateChild(dc.Entity coin)
    {
        int value = coin switch { GoldOre g => g.value, Gem g => g.value, _ => -1 };
        if (value < 0) return false;
        recycleChildren++;
        recycleTotal += value;
        return choiceContext is { Grant.Action:ClaimAction.Recycle } sale && StageDependent(sale,coin);
    }

    internal void GateArmEject(Hero hero, InventItem outgoing, InventItem? dropped)
    {
        if (dropped == null || !TryLocal(hero, out _)) return;
        ejectArmed = dropped.HashlinkPointer;
        armedItemUid = dropped.__uid;
        ejectOutgoing = outgoing?.HashlinkPointer ?? IntPtr.Zero;
    }

    // The next ItemDrop initialized for the armed item pointer is the ejected actor (never by position).
    internal void GateEjected(ItemDrop drop)
    {
        var item = drop.item;
        if (item?.HashlinkPointer != ejectArmed || item.__uid != armedItemUid) return;
        if (!ReferenceEquals(ejectFloor,native.FloorToken)) { ejectCount = 0; ejectFloor = native.FloorToken; }
        if (ejectCount == ejections.Length) { ejectArmed = IntPtr.Zero; channel.Fault("choice-ejection-cap"); return; }
        var key = (drop.HashlinkPointer, drop.__uid);
        int order = NextOrder();
        Store(order, GateEntry.Eject, GateAction.None, GateRoute.Native, key, 0, 0, new(WitnessKind.Eject, 0, 0, 0, 0, drop.isNew,
            0, 0, false, false, false, ejectArmed, ejectOutgoing, key.HashlinkPointer, key.__uid));
        ejections[ejectCount++] = order;
        if (candidate != null && (native.Enabled || !net.IsHost) && !native.StockAtActivation(drop))
        {
            try
            {
                bool open = native.Enabled && channel.Operable;
                if (!open && !net.IsHost) native.KeepOwn(drop); // offered as soon as the loot world opens
                else if (!open) native.ShareSwap(drop); // the partner is still opening this room
                else if (choiceContext is { } choice) StageDependent(choice,drop);
                else candidate.Offer(null,0,native.ChildImage(drop),drop);
            }
            catch (Exception ex) { Fail(ex); }
            // Independent swaps have no later parent completion to consume the ring slot.
            if (choiceContext == null) ejectCount = 0;
        }
        ejectArmed = IntPtr.Zero;
    }

    // Hero.onAfterPickItem ends closure #18933 (after from.destroy()): the positive witness of a pick.
    internal void GateCompleted(Hero hero, InventItem item)
    {
        if (item == null || !TryLocal(hero, out _)) return;
        var pointer = item.HashlinkPointer;
        int uid = item.__uid;
        Choice? choice = null;
        if (candidate != null) choices.TryGetValue((pointer,uid),out choice);
        int slot = FindItem(pointer,uid);
        var intent = slot >= 0 ? intents[slot] : default;
        if (slot >= 0)
        {
            if (choice == null) intents[slot] = default;
            completedIntent = intent.Order;
        }
        RewardWitness eject = default;
        int link = 0;
        int pickOrder = NextOrder();
        for (int i=0; i<ejectCount && ReferenceEquals(ejectFloor,native.FloorToken); i++)
        {
            ref var prior = ref receipts[ejections[i] & (ReceiptCapacity - 1)];
            if (prior.Order != ejections[i]) { channel.Fault("lost-choice-ejection"); return; }
            prior = prior with { Intent = intent.Order, Link = pickOrder, Ordinal = i };
            eject = prior.Witness;
            link = prior.Order;
        }
        ejectCount = 0;
        bool gone = intent.Drop?.destroyed ?? false;
        Store(pickOrder, GateEntry.Pick, GateAction.PickUp, slot >= 0 ? GateRoute.Eligible : GateRoute.Native,
            (intent.Source, intent.Uid), intent.Order, link,
            new(WitnessKind.Pick, 0, 0, 0, 0, false, 0, 0, gone, true, slot >= 0,
                pointer, eject.Outgoing, eject.Ejected, eject.EjectedUid));
        if (choice != null) ChoiceCompleted(choice,hero,item,pointer,uid,intent,gone);
    }

    // An explicit replica retirement ends any intent on that actor; a later callback is unmatched.
    internal void GateRetired((IntPtr Pointer,int Uid) key)
    {
        for (int i = 0; i < IntentCapacity; i++)
            if (intents[i].Order != 0 && intents[i].Source == key.Pointer && intents[i].Uid == key.Uid) intents[i] = default;
    }

    private int OpenIntent(ItemDrop drop, (IntPtr Pointer, int Uid) key, GateAction action, int order)
    {
        var floor = native.FloorToken;
        int slot = -1, oldest = -1;
        for (int i = 0; i < IntentCapacity; i++)
        {
            ref var x = ref intents[i];
            // Coalesce a repeated activation of the same source.
            if (x.Order != 0 && x.Source == key.Pointer && x.Uid == key.Uid) { slot = i; break; }
            if (slot < 0 && (x.Order == 0 || !ReferenceEquals(x.Floor, floor))) slot = i;
            if (x.Order != 0 && (oldest < 0 || x.Order < intents[oldest].Order)) oldest = i;
        }
        if (slot < 0)
        {
            slot = oldest;
            Log("gate intent evicted order=" + intents[slot].Order);
        }
        var item = drop.item;
        intents[slot] = new GateIntent { Order = order, Source = key.Pointer, Uid = key.Uid,
            Item = item?.HashlinkPointer ?? IntPtr.Zero, ItemUid = item?.__uid ?? 0, Action = action, Floor = floor, Drop = drop };
        return order;
    }

    private int FindIntent(int order)
    {
        for (int i = 0; i < IntentCapacity; i++) if (intents[i].Order == order) return i;
        return -1;
    }

    private int FindItem(IntPtr item,int uid)
    {
        var floor = native.FloorToken;
        for (int i = 0; i < IntentCapacity; i++)
            if (intents[i].Order != 0 && intents[i].Item == item && intents[i].ItemUid == uid && ReferenceEquals(intents[i].Floor, floor)) return i;
        return -1;
    }

    private static int NextOrder() => ++gateOrder > 0 ? gateOrder : gateOrder = 1;

    private void Store(int order, GateEntry entry, GateAction action, GateRoute route, (IntPtr Pointer, int Uid) actor,
        int intent, int link, RewardWitness witness)
    {
        receipts[order & (ReceiptCapacity - 1)] = new(order, entry, action, route, actor.Pointer, actor.Uid, intent, link, witness);
        receiptCount++;
    }

    // Only the local hero's counters are a witness. game is null unless the hero is the local one.
    private static bool TryLocal(Hero? hero, out Game? game)
    {
        game = hero == null ? null : Game.Class.ME;
        if (game?.hero is { } me && (ReferenceEquals(me,hero) || me.HashlinkPointer == hero!.HashlinkPointer)) return true;
        game = null;
        return false;
    }

    // QA evidence for the offline regressions and native rows. Copies the ring oldest first.
    internal static GateReceipt[] GateHistory()
    {
        if (current is not { } run) return [];
        var result = new List<GateReceipt>(ReceiptCapacity);
        foreach (var receipt in run.receipts)
        {
            if (receipt.Order == 0) continue;
            int at = result.Count;
            while (at > 0 && result[at - 1].Order > receipt.Order) at--;
            result.Insert(at, receipt);
        }
        return result.ToArray();
    }
}
