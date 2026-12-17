using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.tool;
using dc.ui;
using System.Runtime.CompilerServices;
using TwinCells.Pairs;
using Game = dc.pr.Game;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class SharedLootRun : ILootEffects
{
    private LootChannel.Transactions? candidate;
    private Dictionary<string,PickupIntent>? pickups;
    private readonly record struct PickupIntent(Entity Actor,int Uid,Hero Hero,GateEntry Entry,object Floor,bool LongPress,
        IntPtr Item,int ItemUid,dc.h2d.Object? Sprite = null,double Original = 0)
    {
        internal void ClearPending()
        {
            if (Sprite != null && !Actor.destroyed && Actor.__uid == Uid &&
                Actor.spr?.HashlinkPointer == Sprite.HashlinkPointer && Sprite.alpha == Original * 0.65)
                Sprite.alpha = Original;
        }
    }
    private PickupIntent? permission;
    private bool permissionUsed;

    private int pendingCells;
    private Predicate<string>? cellReply;

    // A decoded EXITCOMMIT waits for a cell already touched on this floor. Its
    // matching response can complete while the exit still fences later loot.
    internal static Predicate<string>? PendingCellReply(NetNode net) =>
        current is { ending:null, pendingCells:>0 } run && run.net == net && !net.IsHost
            ? run.cellReply ??= run.IsEarnedReply : null;

    private bool IsEarnedReply(string line)
    {
        int separator = line.IndexOf('|');
        if (separator <= 0) return false;
        var tag = line.AsSpan(0,separator);
        var body = line.AsSpan(separator+1);
        if (tag is "LOOT_OFF") return body.SequenceEqual(coop);
        if (tag is not ("LOOT_GRANT" or "LOOT_COMMIT" or "LOOT_DENY" or "LOOT_QUARANTINE")) return false;
        int next = body.IndexOf('|');
        if (next < 1) return false;
        foreach (var (id,intent) in pickups!)
            if (intent.Entry == GateEntry.Cell && LootWire.MatchesOccurrence(body[..next],id,candidate?.WireScope)) return true;
        return false;
    }

    private void ActivateTransactions()
    {
        channel.RequireWalletAck = true;
        native.PublisherOmitsProducer = true;
        candidate = channel.InjectTransactions(this,static () => Environment.TickCount64,frameRecords:true);
        if (connection != null) orderedInbox = net.LootInbox(connection);
        channel.WriteWallet = WriteWallet;
        pickups = new(StringComparer.Ordinal);
        native.TransactionActors = new(StringComparer.Ordinal);
        ChoiceHooks = new(
            (() => Hook_ReplaceItem.onValidate += ValidateChoice, () => Hook_ReplaceItem.onValidate -= ValidateChoice),
            (() => Hook_ReplaceSingleItem.onValidate += ValidateSingle, () => Hook_ReplaceSingleItem.onValidate -= ValidateSingle),
            (() => Hook_ReplaceItemWithDual.onValidate += ValidateDual, () => Hook_ReplaceItemWithDual.onValidate -= ValidateDual),
            (() => Hook_Hero.onItemRecycling += Recycled, () => Hook_Hero.onItemRecycling -= Recycled),
            (() => Hook_BreakableProp.onDie += PropMoney, () => Hook_BreakableProp.onDie -= PropMoney),
            (() => Hook_GoldNugget.onDie += NuggetMoney, () => Hook_GoldNugget.onDie -= NuggetMoney),
            (() => Hook_PileOfGold.drop += PileMoney, () => Hook_PileOfGold.drop -= PileMoney),
            (() => Hook_PiggyBank.drop += PiggyMoney, () => Hook_PiggyBank.drop -= PiggyMoney),
            (() => Hook_VaniaTorch.onDamage += TorchMoney, () => Hook_VaniaTorch.onDamage -= TorchMoney),
            (() => Hook_Hero.addMoney += AddMoney, () => Hook_Hero.addMoney -= AddMoney),
            (() => Hook_Hero.substractMoney += SubtractMoney, () => Hook_Hero.substractMoney -= SubtractMoney));
        ChoiceHooks.Install(deferRollback:true);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TransactionContact(GateEntry entry,Entity actor,Hero? hero,bool longPress,out GateTicket ticket)
    {
        ticket = default;
        if (entry == GateEntry.Recycle || ending != null || channel.Faulted) return false;
        if (permission is { } p && !permissionUsed && entry == p.Entry && (ReferenceEquals(hero,p.Hero) || hero?.HashlinkPointer == p.Hero.HashlinkPointer) &&
            (ReferenceEquals(actor,p.Actor) || actor.HashlinkPointer == p.Actor.HashlinkPointer) && actor.__uid == p.Uid && ReferenceEquals(native.FloorToken,p.Floor))
        {
            if (entry == GateEntry.Item)
            {
                var drop = (ItemDrop)actor;
                var source = drop.item;
                if (choiceContext is not { } choice || longPress != p.LongPress ||
                    source?.HashlinkPointer != p.Item || source.__uid != p.ItemUid ||
                    !native.Enabled || native.Quarantined(drop) || native.StockAtActivation(drop))
                {
                    ticket = new(GateRoute.Denied,entry,GateAction.None,null,0,0,0,0);
                    return true;
                }
                var action = choice.Grant.Action == ClaimAction.Recycle ? GateAction.Recycle : GateAction.PickUp;
                if (LootGateway.ItemAction(drop,longPress) != action)
                {
                    ticket = new(GateRoute.Denied,entry,action,null,0,0,0,0);
                    return true;
                }
                ticket = EnterItem(drop,(actor.HashlinkPointer,p.Uid),action,GateRoute.Eligible,NextOrder());
            }
            permissionUsed = true;
            return true;
        }
        SyncWorld();
        if (entry != GateEntry.Item && actor.destroyed)
        { ticket = new(GateRoute.Denied,entry,GateAction.PickUp,null,0,0,0,0); return true; }
        var actorKey = (actor.HashlinkPointer,actor.__uid);
        if (!native.Enabled || PairNativeDrops.OwnsActor(actor) || native.IsPersonal(actorKey)) return false;
        if (native.IsStaged(actorKey))
        {
            if (entry != GateEntry.Item)
            {
                native.HoldContact(actor);
                if (TryLocal(hero,out _)) native.HoldStaged(actor,hero!);
            }
            ticket = new(GateRoute.Denied,entry,GateAction.None,null,0,0,0,0);
            return true;
        }
        string? id;
        if (actor is GenericCell cell)
        {
            if (!native.BoundCellContact(cell,hero!,actorKey,false,out id))
            { ticket = new(GateRoute.Denied,entry,GateAction.PickUp,null,0,0,0,0); return true; }
        }
        else native.TryBoundOccurrence(actorKey,out id);
        ClaimAction claimAction = ClaimAction.PickUp;
        InventItem? sourceItem = null;
        if (entry == GateEntry.Item && actor is ItemDrop item)
        {
            if (id == null)
            {
                if (!native.AwaitingEquipmentScan(item) || native.StockAtActivation(item)) return false;
                ticket = new(GateRoute.Denied,entry,GateAction.None,null,0,0,0,0);
                return true;
            }
            if (native.StockAtActivation(item)) return false;
            var action = LootGateway.ItemAction(item,longPress);
            claimAction = action == GateAction.Recycle ? ClaimAction.Recycle : ClaimAction.PickUp;
            sourceItem = item.item;
            if (hero != null && NativeLoot.NoItemEffect(item,hero,action))
            {
                Store(NextOrder(),entry,action,GateRoute.Denied,actorKey,0,0,
                    new RewardWitness { Kind = WitnessKind.NoEffect });
                // Native may display its usual error message. Every reward branch
                // is unreachable under the captured predicate, so no lease exists.
                return true;
            }
        }
        ticket = new(GateRoute.Denied,entry,GateAction.PickUp,null,0,0,0,0);
        if (entry != GateEntry.Item) native.HoldContact(actor);
        if (id == null || !channel.Settled || hero == null || !TryLocal(hero,out _) || entry == GateEntry.Item && actor.destroyed) return true;
        if (!pickups!.TryAdd(id,new(actor,actorKey.__uid,hero,entry,native.FloorToken,longPress,
            sourceItem?.HashlinkPointer ?? IntPtr.Zero,sourceItem?.__uid ?? 0))) return true;
        if (entry == GateEntry.Cell) pendingCells++;
        if (!candidate!.Request(id,claimAction)) ((ILootEffects)this).Release(id);
        else if (!net.IsHost && actor.spr is { } visual)
        {
            double alpha = visual.alpha;
            pickups[id] = pickups[id] with { Sprite = visual, Original = alpha };
            visual.alpha = alpha * 0.65;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    bool ILootEffects.CanReserve(string id,ClaimAction action)
    {
        if (native.ActorFor(id) is not { destroyed:false } actor || !SameLevel(actor._level,level) ||
            !native.TryOccurrence(actor,out var bound) || bound != id) return false;
        if (actor is ItemDrop drop)
            return !native.StockAtActivation(drop) && (action == ClaimAction.PickUp ||
                action == ClaimAction.Recycle && !NativeLoot.NoItemEffect(drop,level!.game.hero,GateAction.Recycle));
        return action == ClaimAction.PickUp && actor is GoldOre or Gem or GenericCell;
    }

    int ILootEffects.SaleValue(string id) => native.ActorFor(id) is ItemDrop drop ? drop.item.getSellValue(null) : -1;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    LootRecord? ILootEffects.Pick(LootRecord grant,LootSpawn spawn)
    {
        if (!pickups!.TryGetValue(grant.Id,out var intent) || !ReferenceEquals(intent.Floor,native.FloorToken) ||
            intent.Actor.destroyed || intent.Actor.__uid != intent.Uid || intent.Hero.destroyed ||
            !SameLevel(intent.Hero._level,level) || !TryLocal(intent.Hero,out var game) ||
            !native.TryBoundOccurrence((intent.Actor.HashlinkPointer,intent.Uid),out var id) || id != grant.Id)
            return LootChannel.Transactions.Witness(grant,"unknown");
        intent.ClearPending();
        var hero = intent.Hero;
        permission = intent;
        permissionUsed = false;
        native.NextFrame(); // retire the proximity caller's veto before entering the granted native call
        try
        {
            if (grant.Action == ClaimAction.PickUp) LootGateway.Observer?.Granted(intent.Actor,hero,in grant);
            if (intent.Actor is ItemDrop item) return ActivateChoice(grant,intent,item);
            if (intent.Actor is GenericCell cell)
            {
                if (cell.value != spawn.Value || cell.disableStats != spawn.Flag) return LootChannel.Transactions.Witness(grant,"unknown");
                int before = hero.cells;
                cell.magnetedTo = hero;
                cell.pickUp(hero);
                int delta = hero.cells-before;
                return permissionUsed && delta == spawn.Value ? LootChannel.Transactions.Witness(grant,"applied",cells:delta) :
                    LootChannel.Transactions.Witness(grant,"unknown");
            }
            var data = game!.data;
            int money = data.money, combo = hero.goldCombo;
            if (intent.Actor is GoldOre gold && gold.value == spawn.Value && gold.fromCombo == spawn.Flag) gold.pickUp(hero);
            else if (intent.Actor is Gem gem && gem.value == spawn.Value && gem.fromCombo == spawn.Flag) gem.pickUp(hero);
            int credit = data.money-money;
            return permissionUsed && (credit == spawn.Value || credit == 0 && hero.goldCombo > combo)
                ? LootChannel.Transactions.Witness(grant,"applied",credit) : LootChannel.Transactions.Witness(grant,"unknown");
        }
        finally { permission = null; }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    string? ILootEffects.GiveCells(int amount,bool disableStats)
    {
        var hero = Game.Class.ME?.hero;
        if (hero == null || hero.destroyed || !SameLevel(hero._level,level)) return null;
        int before = hero.cells;
        hero.addCells(amount,ref disableStats);
        return hero.cells-before == amount ? "applied" : "unknown";
    }

    void ILootEffects.ConfirmPickup(in LootRecord commit) => LootGateway.Observer?.Confirmed(in commit);

    void ILootEffects.Release(string id)
    {
        if (!pickups!.Remove(id,out var intent)) return;
        LootGateway.Observer?.Released(id);
        intent.ClearPending();
        if (intent.Entry == GateEntry.Cell) pendingCells--;
        if (intent.Entry == GateEntry.Item)
        {
            if (choices.Remove((intent.Item,intent.ItemUid),out var choice) && !choice.Finished) CloseMenu(choice);
            int slot = FindItem(intent.Item,intent.ItemUid);
            if (slot >= 0 && intents[slot].Uid == intent.Uid && intents[slot].Source == intent.Actor.HashlinkPointer) intents[slot] = default;
            return;
        }
    }

    private LootSubscriptions? ChoiceHooks;
    private readonly Dictionary<(IntPtr,int),Choice> choices = new();
    private Choice? choiceContext;
    private List<Choice>? guestMenus;

    private sealed class Choice(LootRecord grant,PickupIntent intent,InventItem item)
    {
        internal readonly LootRecord Grant = grant;
        internal readonly PickupIntent Intent = intent;
        internal readonly InventItem Item = item;
        internal (IntPtr Pointer,int Uid,int Slot)[] Inventory = [];
        internal dc.libs.Process? Menu;
        internal int Children;
        internal bool Finished, Recycled;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private LootRecord? ActivateChoice(LootRecord grant,PickupIntent intent,ItemDrop drop)
    {
        var item = drop.item;
        if (item == null || item.HashlinkPointer != intent.Item || item.__uid != intent.ItemUid)
            return LootChannel.Transactions.Witness(grant,"unknown");
        var action = LootGateway.ItemAction(drop,intent.LongPress);
        if ((action == GateAction.PickUp) != (grant.Action == ClaimAction.PickUp) || action == GateAction.None ||
            NativeLoot.NoItemEffect(drop,intent.Hero,action))
            return LootChannel.Transactions.Witness(grant,native.StockAtActivation(drop) ? "unknown" : "none");
        if (action == GateAction.PickUp)
        {
            LootEquipment.DetachRoomItem(drop,level!.game);
            if (!ReferenceEquals(item,drop.item))
            {
                item = drop.item;
                permission = intent = intent with { Item = item.HashlinkPointer, ItemUid = item.__uid };
                pickups![grant.Id] = intent;
            }
        }
        var choice = new Choice(grant,intent,item);
        if (!choices.TryAdd((intent.Item,intent.ItemUid),choice)) return LootChannel.Transactions.Witness(grant,"unknown");
        var inventory = intent.Hero.inventory.items;
        int count = inventory.length;
        if (count != 0)
        {
            choice.Inventory = new (IntPtr,int,int)[count];
            for (int i=0;i<count;i++)
                if (inventory.getDyn(i) is InventItem held) choice.Inventory[i] = (held.HashlinkPointer,held.__uid,held.posID);
        }
        var previous = choiceContext;
        int money = action == GateAction.Recycle ? level!.game.data.money : 0;
        choiceContext = choice;
        try { drop.onActivate(intent.Hero,intent.LongPress); }
        finally { choiceContext = previous; }
        if (choice.Finished) return null;
        if (!permissionUsed) return LootChannel.Transactions.Witness(grant,"unknown");
        if (action == GateAction.Recycle)
        {
            int credit = level!.game.data.money-money;
            choice.Finished = true;
            return choice.Recycled && drop.destroyed && credit >= 0 && (choice.Children == 0 || credit == 0)
                ? LootChannel.Transactions.Witness(grant,"applied",credit,children:choice.Children)
                : LootChannel.Transactions.Witness(grant,"unknown");
        }
        // A registered, live native replacement process owns the source even
        // if the player leaves it open past lease expiry. Once assigned, later
        // ejections take the independent swap path, never a second parent claim.
        var active = dc.ui.Process.Class.ALL;
        for (int i=0; active != null && i<active.length; i++)
        {
            if (active.getDyn(i) is not dc.ui.Process menu || menu.destroyed) continue;
            var bound = menu switch { ReplaceSingleItem single => single.source,
                ReplaceItemWithDual dual => dual.source, ReplaceItem replace => replace.source, _ => null };
            if (bound?.HashlinkPointer != drop.HashlinkPointer || bound.__uid != intent.Uid) continue;
            native.AssignMenuDrop(grant.Id,drop);
            choice.Finished = true;
            if (!net.IsHost)
            {
                choice.Menu = menu;
                (guestMenus ??= new()).Add(choice);
            }
            // This process is personal now. Do not intercept validation while DONE is in flight.
            choices.Remove((intent.Item,intent.ItemUid));
            return LootChannel.Transactions.Witness(grant,"applied");
        }
        // All three replacement processes are constructed directly under Main.ME.
        // Capture the exact open menu once so a cut can close it before a later validation.
        var menus = Main.Class.ME.children;
        for (int i=menus.length-1;i>=0;i--)
        {
            object? menu = menus.getDyn(i);
            var (source,offered) = menu switch
            {
                ReplaceItem m => (m.source,m.item),
                ReplaceSingleItem m => (m.source,m.item),
                ReplaceItemWithDual m => (m.source,m.item),
                _ => default
            };
            if (source?.HashlinkPointer == drop.HashlinkPointer && source.__uid == intent.Uid &&
                offered?.HashlinkPointer == intent.Item && offered.__uid == intent.ItemUid)
            { choice.Menu = (dc.libs.Process)menu; return null; }
        }
        return LootChannel.Transactions.Witness(grant,"unknown");
    }

    // A validated choice destroys the source. A closed menu with the exact source
    // still on the guest floor must return it to the host before the next save.
    private void ReturnDeclinedDrops()
    {
        for (int i=guestMenus!.Count-1;i>=0;i--)
        {
            var choice = guestMenus[i];
            var intent = choice.Intent;
            var drop = (ItemDrop)intent.Actor;
            if (ReferenceEquals(intent.Floor,native.FloorToken))
            {
                if (!native.Enabled || !channel.Settled) continue;
                if (!drop.destroyed && drop.__uid == intent.Uid && SameLevel(drop._level,level))
                {
                    if (!choice.Menu!.destroyed) continue;
                    var item = drop.item;
                    if (item?.HashlinkPointer == intent.Item && item.__uid == intent.ItemUid &&
                        native.IsPersonal((drop.HashlinkPointer,intent.Uid)) && !native.StockAtActivation(drop) &&
                        !candidate!.Offer(null,0,native.ChildImage(drop),drop)) channel.Fault("child-stage");
                }
            }
            guestMenus.RemoveAt(i);
        }
    }

    private void ChoiceCompleted(Choice choice,Hero hero,InventItem picked,IntPtr pointer,int uid,GateIntent intent,bool gone)
    {
        if (choice.Finished || choice.Grant.Action != ClaimAction.PickUp ||
            !(ReferenceEquals(hero,choice.Intent.Hero) || hero.HashlinkPointer == choice.Intent.Hero.HashlinkPointer) ||
            !ReferenceEquals(native.FloorToken,choice.Intent.Floor)) return;
        var drop = (ItemDrop)choice.Intent.Actor;
        var offered = drop.item;
        bool sameSource = drop.__uid == choice.Intent.Uid && (ReferenceEquals(offered,picked) ||
            offered?.HashlinkPointer == pointer && offered.__uid == uid);
        bool destroyed = ReferenceEquals(intent.Drop,drop) ? gone : drop.destroyed;
        var inventory = hero.inventory.items;
        int count = inventory.length;
        bool held = false, unchanged = !destroyed && count == choice.Inventory.Length;
        for (int i=0;sameSource && i<count;i++)
        {
            var current = inventory.getDyn(i) as InventItem;
            if (ReferenceEquals(current,picked)) { held = true; break; }
            var currentPointer = current?.HashlinkPointer ?? IntPtr.Zero;
            int currentUid = current?.__uid ?? 0;
            if (current != null && currentPointer == pointer && currentUid == uid) { held = true; break; }
            if (unchanged && choice.Inventory[i] != (currentPointer,currentUid,current?.posID ?? 0)) unchanged = false;
        }
        string outcome = sameSource && destroyed && held ? "applied" :
            sameSource && !destroyed && !held && unchanged && choice.Children == 0 ? "none" : "unknown";
        choice.Finished = true;
        choice.Menu = null;
        candidate!.Complete(LootChannel.Transactions.Witness(choice.Grant,outcome,children:choice.Children));
    }

    private static void CloseMenu(Choice choice)
    {
        if (choice.Menu is not { destroyed:false } menu) return;
        choice.Finished = true;
        choice.Menu = null;
        var callback = menu switch
        {
            ReplaceItem m => m.endCb,
            ReplaceSingleItem m => m.endCb,
            ReplaceItemWithDual m => m.endCb,
            _ => null
        };
        menu.destroy();
        Game.Class.ME?.resume();
        callback?.Invoke(false);
    }

    private Choice? MatchingChoice(Entity source,InventItem item)
    {
        if (source == null || item == null || !choices.TryGetValue((item.HashlinkPointer,item.__uid),out var choice)) return null;
        if (choice.Intent.Actor.HashlinkPointer != source.HashlinkPointer || choice.Intent.Uid != source.__uid) return null;
        SyncWorld();
        if (!native.Enabled || !ReferenceEquals(choice.Intent.Floor,native.FloorToken) ||
            !pickups!.ContainsKey(choice.Grant.Id)) choice.Finished = true;
        return choice;
    }

    private void ValidateChoice(Hook_ReplaceItem.orig_onValidate orig,ReplaceItem menu)
    {
        var prior = choiceContext;
        choiceContext = MatchingChoice(menu.source,menu.item);
        try { if (choiceContext is not { Finished:true } && !menu.destroyed) orig(menu); }
        finally { choiceContext = prior; }
    }

    private void ValidateSingle(Hook_ReplaceSingleItem.orig_onValidate orig,ReplaceSingleItem menu)
    {
        var prior = choiceContext;
        choiceContext = MatchingChoice(menu.source,menu.item);
        try { if (choiceContext is not { Finished:true } && !menu.destroyed) orig(menu); }
        finally { choiceContext = prior; }
    }

    private void ValidateDual(Hook_ReplaceItemWithDual.orig_onValidate orig,ReplaceItemWithDual menu)
    {
        var prior = choiceContext;
        choiceContext = MatchingChoice(menu.source,menu.item);
        try { if (choiceContext is not { Finished:true } && !menu.destroyed) orig(menu); }
        finally { choiceContext = prior; }
    }

    private void Recycled(Hook_Hero.orig_onItemRecycling orig,Hero hero,InventItem item)
    {
        orig(hero,item);
        if (choiceContext is { Grant.Action:ClaimAction.Recycle } choice &&
            hero.HashlinkPointer == choice.Intent.Hero.HashlinkPointer && item.HashlinkPointer == choice.Intent.Item &&
            item.__uid == choice.Intent.ItemUid) choice.Recycled = true;
    }

    private bool StageDependent(Choice choice,Entity actor)
    {
        if (!choice.Finished && choice.Children < LootWire.MaxChildren &&
            candidate!.Offer(choice.Grant,choice.Children,native.ChildImage(actor),actor)) choice.Children++;
        else channel.Fault("child-stage");
        return true;
    }

    bool ILootEffects.BindChild(string id,int sequence,LootRecord offer,bool origin) => native.BindChild(id,sequence,offer,origin);
    bool ILootEffects.StageChild(string key,object actor,LootSpawn spawn) => native.Stage(key,(Entity)actor,spawn);
    void ILootEffects.DiscardChild(string key) => native.Discard(key);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    void ILootEffects.Consume(string id)
    {
        if (native.ActorFor(id) is not { destroyed:false } actor) return;
        if (actor is ItemDrop) GateRetired((actor.HashlinkPointer,actor.__uid));
        native.NextFrame(); // retire this actor even following a vetoed proximity callback
        actor.destroy();
        if (!actor.destroyed) unsafeFloor = true;
    }
}
