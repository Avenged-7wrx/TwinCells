using dc.en;
using dc.en.inter;
using dc.tool;

namespace TwinCells.Modes.SharedLoot;

internal enum GateEntry : byte { Gold, Gem, Cell, Item, Recycle, Pick, Eject }
internal enum GateAction : byte { None, PickUp, Recycle }
internal enum GateRoute : byte { Native = 0, PairOwned, Personal, Excluded, Eligible, Denied }
internal enum WitnessKind : byte { None, Money, Cells, Item, Recycle, Pick, Eject, NoEffect }

// One invocation's decision. Default is the Ordinary answer: run native, no receipt. Game is set only when
// the local hero's counters were read before orig (Before is money, or cells for a cell; Combo is goldCombo).
internal readonly struct GateTicket(GateRoute route, GateEntry entry, GateAction action, dc.pr.Game? game,
    int before, int combo, int order, int outer)
{
    internal readonly GateRoute Route = route;
    internal readonly GateEntry Entry = entry;
    internal readonly GateAction Action = action;
    internal readonly dc.pr.Game? Game = game;
    internal readonly int Before = before, Combo = combo;
    internal readonly int Order = order, Outer = outer;
    internal bool Runs => Route != GateRoute.Denied;
}

// Typed native evidence measured around the original call on the local hero. Pointers are local
// bindings only. Economy marks a witness on an eligible shared actor; every other route is excluded.
internal readonly record struct RewardWitness(WitnessKind Kind, int Money, int Combo, int Cells, int Value, bool Flag,
    int Children, int ChildTotal, bool SourceGone, bool Completed, bool Economy,
    IntPtr Item, IntPtr Outgoing, IntPtr Ejected, int EjectedUid);

// QA evidence. Intent is the order of the receipt that opened the item intent; Link is the enclosing
// activation of a recycle or the ejection a completed pick consumed.
internal readonly record struct GateReceipt(int Order, GateEntry Entry, GateAction Action, GateRoute Route,
    IntPtr Actor, int Uid, int Intent, int Link, RewardWitness Witness)
{
    public int Ordinal { get; init; }
}

// Installed only for a local feedback device. No observer can veto or replace a pickup.
internal interface ILocalPickupObserver
{
    void Granted(dc.Entity actor, Hero hero, in LootRecord grant);
    void Confirmed(in LootRecord commit);
    void Released(string id);
}

// The single native decision point. PairNativeDrops.Install alone controls the three
// PAIR entries (Pad only observes completed native effects); the active Shared Loot run (if any) answers through SharedLootRun.Gate.
internal static class LootGateway
{
    internal static ILocalPickupObserver? Observer;

    internal static GateTicket Enter(GateEntry entry, dc.Entity actor, Hero? hero, bool longPress = false) =>
        SharedLootRun.Gate is { } run ? run.GateEnter(entry, actor, hero, longPress) : default;

    internal static void Exit(in GateTicket ticket, dc.Entity actor, Hero? hero)
    {
        if (ticket.Order != 0 && SharedLootRun.Gate is { } run) run.GateExit(in ticket, actor, hero);
    }

    // ItemDrop.onActivate (ItemDrop.hx:334-351): lp without long-press pickup recycles; equal flags pick.
    internal static GateAction ItemAction(ItemDrop drop, bool longPress)
    {
        bool pickOnHold = drop.longPressPickup;
        return longPress && !pickOnHold ? GateAction.Recycle : longPress == pickOnHold ? GateAction.PickUp : GateAction.None;
    }

    // Mode-hook witnesses. These hooks exist only while a Shared Loot run is installed.
    internal static bool Child(dc.Entity coin) => SharedLootRun.Gate is { Recycling:true } run && run.GateChild(coin);

    internal static void ArmEject(Hero hero, InventItem outgoing, InventItem? dropped) =>
        SharedLootRun.Gate?.GateArmEject(hero, outgoing, dropped);

    internal static void Ejected(ItemDrop drop)
    {
        if (SharedLootRun.Gate is { EjectArmed: true } run) run.GateEjected(drop);
    }

    internal static void Completed(Hero hero, InventItem item) => SharedLootRun.Gate?.GateCompleted(hero, item);

    internal static void Retired((IntPtr,int) key) => SharedLootRun.Gate?.GateRetired(key);
}
