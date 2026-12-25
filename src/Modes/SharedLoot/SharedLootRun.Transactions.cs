using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.tool;
using dc.ui;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using TwinCells.Diagnostics;
using TwinCells.Pairs;
using Game = dc.pr.Game;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class SharedLootRun : ILootEffects
{
    private LootChannel.Transactions? candidate;
    private Dictionary<string,PickupIntent>? pickups;
    private readonly Func<long> pickupTimestamp = Stopwatch.GetTimestamp;
    private static class PickupLog
    {
        internal static readonly PerfCounters.Histogram Grant = new("claimGrant");
        internal static readonly PerfCounters.Counter Refused = new("refused16");
        // Rolls of the guest that made way for the host's, and those among them that nobody can name.
        internal static readonly PerfCounters.Counter MadeWay = new("madeWay"), Nameless = new("madeWayUnknown");
        static PickupLog() => PerfCounters.Register("LOOT",MadeWay,Nameless,Grant,Refused);
    }
    private static void CountRoll(bool known)
    {
        PickupLog.MadeWay.Add();
        if (!known) PickupLog.Nameless.Add();
    }

    void ILootEffects.ClaimRefusedAtLimit() => PickupLog.Refused.Add();

    // Bind the field accessors once by their exact type. Entity also has a different,
    // double-returning set_sprAlpha method that invokes native code.
    private static class PickupAlpha
    {
        internal static readonly Func<Entity,double> Read;
        internal static readonly Action<Entity,double> Write;
        static PickupAlpha()
        {
            var target = typeof(Entity).GetProperty(nameof(Entity.sprAlpha),typeof(double))
                ?? throw new MissingMemberException(typeof(Entity).FullName,nameof(Entity.sprAlpha));
            Read = target.GetMethod!.CreateDelegate<Func<Entity,double>>();
            Write = target.SetMethod!.CreateDelegate<Action<Entity,double>>();
        }
    }

    private readonly record struct PickupIntent(Entity Actor,int Uid,Hero Hero,GateEntry Entry,object Floor,bool LongPress,
        IntPtr Item,int ItemUid,long Requested,long Started,dc.h2d.Object? Sprite = null,double Original = 0,
        double X = 0,double Y = 0,bool Magnet = false,bool HideUntilDespawn = false,bool Released = false)
    {
        internal double? EasingTarget { get; init; }
        private ((double X,double Y) Native,(double X,double Y) Drawn)? LastTween { get; init; }
        internal bool Numeric => Entry is GateEntry.Gold or GateEntry.Gem or GateEntry.Cell;
        internal bool Treasure { get; init; }
        private bool SameSprite => !Actor.destroyed && Actor.__uid == Uid &&
            Actor.spr?.HashlinkPointer == Sprite!.HashlinkPointer;

        // Move only the render object. Native pickup, magnet ownership and world coordinates
        // stay untouched. Start visibly on contact even if this frame's clock hasn't ticked.
        internal PickupIntent? Animate(double elapsed)
        {
            if (Sprite == null || !SameSprite) return null;
            if (elapsed >= 100 || !Magnet || Hero.destroyed || Hero.spr is not { } target)
            {
                if (Sprite.alpha != 0) Sprite.alpha = 0;
                return null;
            }
            // Remember the latest projection, even across consecutive cues without a native frame.
            var pose = (Sprite.x,Sprite.y);
            var projected = LastTween is { } last && last.Drawn == pose ? last.Native : pose;
            double t = 0.1 + 0.9 * elapsed / 100;
            double x = X + (target.x-X)*t, y = Y + (target.y-Y)*t;
            double alpha = Original * 0.65 * (1 - elapsed / 100.0);
            if (pose.x != x) Sprite.x = x;
            if (pose.y != y) Sprite.y = y;
            if (Sprite.alpha != alpha) Sprite.alpha = alpha;
            return this with { LastTween = (projected,(x,y)) };
        }

        internal void ClearPending()
        {
            if (Sprite == null || !SameSprite) return;
            // LOOT_DENY can follow this frame's tween. Never undo a newer native projection.
            if (LastTween is { } last && last.Drawn == (Sprite.x,Sprite.y))
                (Sprite.x,Sprite.y) = last.Native;
            if (EasingTarget is > 0 && Actor.HashlinkObj is not null && PickupAlpha.Read(Actor) == 0)
                PickupAlpha.Write(Actor,EasingTarget.Value);
            if (Numeric || Sprite.alpha == Original * 0.65) Sprite.alpha = Original;
        }

        internal void HideMoney()
        {
            // Even after the visual lease expires, a valid Grant owns the current binding.
            // OFF and End stop cue frames before bounded disposal reaches every replica.
            if (Actor.HashlinkObj is not null && PickupAlpha.Read(Actor) != 0) PickupAlpha.Write(Actor,0);
            if (Actor.spr is { } visual && visual.alpha != 0) visual.alpha = 0;
        }
    }

    private void AdvancePickupCues()
    {
        long now = candidate!.Now;
        long stamp = pickupTimestamp();
        foreach (var (id,intent) in pickups!)
        {
            // Native postUpdate also eases alpha back toward sprAlpha. A disconnected
            // guest can still have this replica until the next authoritative snapshot.
            if (intent.Sprite == null && intent.HideUntilDespawn)
            {
                if (ReferenceEquals(intent.Floor,native.FloorToken) && native.ActorFor(id) is { destroyed:false } actor &&
                    actor.__uid == intent.Uid && actor.HashlinkPointer == intent.Actor.HashlinkPointer)
                    intent.HideMoney();
                else if (intent.Released) pickups.Remove(id);
                continue;
            }
            if (intent.Sprite == null || !intent.Numeric || !ReferenceEquals(intent.Floor,native.FloorToken)) continue;
            if (now - intent.Requested < LootLedger.LeaseDurationMs)
            {
                if (intent.Animate(Stopwatch.GetElapsedTime(intent.Started,stamp).TotalMilliseconds) is { } next)
                    pickups[id] = next;
            }
            else
            {
                // Expire only the visual. A late host decision still owns the claim and cell fence.
                intent.ClearPending();
                pickups[id] = intent with { Sprite = null };
            }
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
        channel.OnFault += DropReleasedCues;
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
            (() => Hook_VaniaTorch.onDamage += TorchLoot, () => Hook_VaniaTorch.onDamage -= TorchLoot),
            (() => Hook_ItemAltar.onActivate += AltarSale, () => Hook_ItemAltar.onActivate -= AltarSale),
            (() => Hook_LegendaryAltar.onActivate += LegendarySale, () => Hook_LegendaryAltar.onActivate -= LegendarySale),
            (() => Hook_TimedItem.onActivate += TimedSale, () => Hook_TimedItem.onActivate -= TimedSale),
            (() => Hook_CursedChest.onCooldownEnd += CursedReward, () => Hook_CursedChest.onCooldownEnd -= CursedReward),
            (() => Hook_BossRushChest.onCooldownEnd += BossRushReward, () => Hook_BossRushChest.onCooldownEnd -= BossRushReward),
            (() => Hook_HiddenBlock.onDie += WallReward, () => Hook_HiddenBlock.onDie -= WallReward),
            (() => Hook_HiddenGroundBlock.onDie += GroundReward, () => Hook_HiddenGroundBlock.onDie -= GroundReward),
            (() => Hook_CellShrine.fixedUpdate += ShrineReward, () => Hook_CellShrine.fixedUpdate -= ShrineReward),
            (() => Hook_Hero.addMoney += AddMoney, () => Hook_Hero.addMoney -= AddMoney),
            (() => Hook_Hero.substractMoney += SubtractMoney, () => Hook_Hero.substractMoney -= SubtractMoney));
        ChoiceHooks.Install(deferRollback:true);
    }

    // OFF detaches the floor and stops cue frames after Cut. Do not retain the old
    // replica table, or remove an in-flight Request that still owes its own Release.
    private void DropReleasedCues()
    {
        foreach (var (id,intent) in pickups!)
            if (intent.Released) pickups.Remove(id);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TransactionContact(GateEntry entry,Entity actor,Hero? hero,bool longPress,out GateTicket ticket)
    {
        ticket = default;
        if (entry == GateEntry.Recycle || ending != null || channel.Faulted) return false;
        if (permission is { } p && !permissionUsed && entry == p.Entry && (ReferenceEquals(hero,p.Hero) || hero?.HashlinkPointer == p.Hero.HashlinkPointer) &&
            (ReferenceEquals(actor,p.Actor) || actor.HashlinkPointer == p.Actor.HashlinkPointer) && actor.__uid == p.Uid && ReferenceEquals(native.FloorToken,p.Floor))
        {
            if (entry == GateEntry.Item && p.Treasure)
            {
                if (((ItemDrop)actor).item?.HashlinkPointer != p.Item || longPress != p.LongPress)
                { ticket = new(GateRoute.Denied,entry,GateAction.None,null,0,0,0,0); return true; }
            }
            else if (entry == GateEntry.Item)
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
        if (channel.Alone) native.AuthorNow(actor);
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
        if (id == null || !channel.Operable || hero == null || !TryLocal(hero,out _) || entry == GateEntry.Item && actor.destroyed) return true;
        if (!pickups!.TryAdd(id,new(actor,actorKey.__uid,hero,entry,native.FloorToken,longPress,
            sourceItem?.HashlinkPointer ?? IntPtr.Zero,sourceItem?.__uid ?? 0,candidate!.Now,pickupTimestamp())
            { Treasure = LootEquipment.IsTreasure(sourceItem) })) return true;
        if (entry == GateEntry.Cell) pendingCells++;
        if (!candidate!.Request(id,claimAction)) ((ILootEffects)this).Release(id);
        else if (!net.IsHost && actor.spr is { } visual)
        {
            var intent = pickups[id] with
            {
                Sprite = visual, Original = visual.alpha,
                EasingTarget = entry is GateEntry.Gold or GateEntry.Gem && actor.HashlinkObj is not null
                    ? PickupAlpha.Read(actor) : null
            };
            if (intent.Numeric && hero.spr != null)
            {
                intent = intent with { X = visual.x, Y = visual.y, Magnet = true };
                pickups[id] = intent.Animate(0) ?? intent;
            }
            else
            {
                // Equipment stays dim. Without a hero sprite, dim now and hide on the next Frame.
                pickups[id] = intent;
                visual.alpha = intent.Original * 0.65;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    bool ILootEffects.CanReserve(string id,ClaimAction action)
    {
        if (native.ActorFor(id) is not { destroyed:false } actor || !SameLevel(actor._level,level) ||
            !native.TryOccurrence(actor,out var bound) || bound != id) return false;
        if (actor is ItemDrop drop)
            return !native.StockAtActivation(drop) && (action == ClaimAction.PickUp || !LootEquipment.IsTreasure(drop.item) &&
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
        bool hideMoney = !net.IsHost && intent.Entry is GateEntry.Gold or GateEntry.Gem;
        if (hideMoney) intent.HideMoney();
        else intent.ClearPending();
        if (!net.IsHost)
        {
            // The grant may precede Frame. Never animate or restore over the granted native call.
            if (intent.Numeric) pickups[grant.Id] = intent with { Sprite = null, HideUntilDespawn = hideMoney };
            PickupLog.Grant.Observe(Stopwatch.GetElapsedTime(intent.Started,pickupTimestamp()).TotalMilliseconds);
        }
        var hero = intent.Hero;
        permission = intent;
        permissionUsed = false;
        native.NextFrame(); // retire the proximity caller's veto before entering the granted native call
        try
        {
            if (grant.Action == ClaimAction.PickUp) LootGateway.Observer?.Granted(intent.Actor,hero,in grant);
            if (spawn.Kind == SliceKind.Treasure) return TakeTreasure(grant,intent,(ItemDrop)intent.Actor,game!);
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

    // Hero.pickItem #2008 pays a gem item, destroys its drop and reports onAfterPickItem in one call. No menu, no inventory.
    private LootRecord TakeTreasure(LootRecord grant,PickupIntent intent,ItemDrop gem,dc.pr.Game game)
    {
        // It can have been locked since the request. Then it stays on the floor for both.
        if (NativeLoot.NoItemEffect(gem,intent.Hero,GateAction.PickUp)) return LootChannel.Transactions.Witness(grant,"none");
        int money = game.data.money;
        gem.onActivate(intent.Hero,intent.LongPress);
        int credit = game.data.money-money;
        if (!permissionUsed || !gem.destroyed || credit <= 0) return LootChannel.Transactions.Witness(grant,"unknown");
        if (net.IsHost) native.TookTreasure(gem);
        return LootChannel.Transactions.Witness(grant,"applied",credit);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    string? ILootEffects.GiveCells(int amount,bool disableStats)
    {
        var hero = Game.Class.ME?.hero;
        if (hero == null || hero.destroyed || !SameLevel(hero._level,level)) return null;
        return AddCells(hero,amount,disableStats);
    }

    private static string AddCells(Hero hero,int amount,bool disableStats)
    {
        int before = hero.cells;
        hero.addCells(amount,ref disableStats);
        return hero.cells-before == amount ? "applied" : "unknown";
    }

    void ILootEffects.ConfirmPickup(in LootRecord commit) => LootGateway.Observer?.Confirmed(in commit);

    void ILootEffects.Release(string id)
    {
        if (!pickups!.TryGetValue(id,out var intent)) return;
        // Release ends the claim. The disarmed visual survives a cut only while its
        // replica is still bound. AdvancePickupCues drops it as soon as the actor is gone.
        if (intent.HideUntilDespawn) pickups[id] = intent with { Released = true };
        else pickups.Remove(id);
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
    // The open replacement menus of the local player, on either seat. A checkpoint waits for them.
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
        if (OpenMenu(drop,intent.Uid) is { } menu)
        {
            native.AssignMenuDrop(grant.Id,drop);
            choice.Finished = true;
            choice.Menu = menu;
            (guestMenus ??= new()).Add(choice);
            // This process is personal now. Do not intercept validation while DONE is in flight.
            choices.Remove((intent.Item,intent.ItemUid));
            return LootChannel.Transactions.Witness(grant,"applied");
        }
        // All three replacement processes are constructed directly under Main.ME.
        // Capture the exact open menu once so a cut can close it before a later validation.
        var menus = Main.Class.ME.children;
        for (int i=menus.length-1;i>=0;i--)
        {
            object? open = menus.getDyn(i);
            var (source,offered) = open switch
            {
                ReplaceItem m => (m.source,m.item),
                ReplaceSingleItem m => (m.source,m.item),
                ReplaceItemWithDual m => (m.source,m.item),
                _ => default
            };
            if (source?.HashlinkPointer == drop.HashlinkPointer && source.__uid == intent.Uid &&
                offered?.HashlinkPointer == intent.Item && offered.__uid == intent.ItemUid)
            { choice.Menu = (dc.libs.Process)open; return null; }
        }
        return LootChannel.Transactions.Witness(grant,"unknown");
    }

    private static dc.ui.Process? OpenMenu(ItemDrop drop,int uid)
    {
        var active = dc.ui.Process.Class.ALL;
        for (int i=0; active != null && i<active.length; i++)
        {
            if (active.getDyn(i) is not dc.ui.Process menu || menu.destroyed) continue;
            var bound = menu switch { ReplaceSingleItem single => single.source,
                ReplaceItemWithDual dual => dual.source, ReplaceItem replace => replace.source, _ => null };
            if (bound?.HashlinkPointer == drop.HashlinkPointer && bound.__uid == uid) return menu;
        }
        return null;
    }

    // A validated choice destroys the source. A closed menu with the exact source still on
    // the local floor means that the player declined: share the item again before the next save.
    private void ReturnDeclinedDrops()
    {
        for (int i=guestMenus!.Count-1;i>=0;i--)
        {
            var choice = guestMenus[i];
            var intent = choice.Intent;
            var drop = (ItemDrop)intent.Actor;
            // The room may have opened a new scope since. The item is personal, so no scan has touched it.
            if (!drop.destroyed && drop.__uid == intent.Uid)
            {
                if (SameLevel(drop._level,level))
                {
                    // He can have opened a new menu for the same item while he was alone.
                    if (!native.Enabled || !channel.Operable || !choice.Menu!.destroyed || OpenMenu(drop,intent.Uid) != null) continue;
                    var item = drop.item;
                    if (item?.HashlinkPointer == intent.Item && item.__uid == intent.ItemUid &&
                        native.IsPersonal((drop.HashlinkPointer,intent.Uid)) && !native.StockAtActivation(drop) &&
                        !candidate!.Offer(null,0,native.ChildImage(drop),drop)) channel.Fault("child-stage");
                }
                else native.ShareLater(drop);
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
        UI.WorldWindows.Decline(menu);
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

    bool ILootEffects.BindChild(string id,int sequence,LootRecord offer,bool origin)
    {
        if (!origin && saveRetry != null) saveRetry = 0; // his choice may be over: AdvanceSave looks at once
        return native.BindChild(id,sequence,offer,origin);
    }
    bool ILootEffects.StageChild(string key,object actor,LootSpawn spawn) => native.Stage(key,(Entity)actor,spawn);
    void ILootEffects.DiscardChild(string key) => native.Discard(key);
    void ILootEffects.ReturnChild(string key) => native.Unstage(key);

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
