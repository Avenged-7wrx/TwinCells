using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.pr;
using dc.tool;
using dc.tool.weap;
using System.Collections.Immutable;
using HaxeProxy.Runtime;
using TwinCells.Pairs;
using Level = dc.pr.Level;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class NativeLoot
{
    private readonly bool host;
    private readonly Func<LootSpawn,int> author;
    private readonly Action<int> retire;
    private readonly Action<Exception> fail;
    private readonly Action<string> log;
    private Dictionary<(IntPtr, int),int> ids = new();
    private Dictionary<(IntPtr, int),string> occurrences = new();
    private readonly record struct Replica(Entity Actor,(IntPtr,int) Identity);
    private Dictionary<string,Replica> replicas = new(StringComparer.Ordinal);
    internal Dictionary<string,Entity>? TransactionActors;
    internal bool PublisherOmitsProducer;
    private readonly Dictionary<string,(Entity Actor,int Uid,LootSpawn Image)> stagedChildren = new(StringComparer.Ordinal);
    private readonly HashSet<(IntPtr,int)> stagedActors = new();
    private readonly Dictionary<(IntPtr,int),Hero> stagedContacts = new();
    private readonly Queue<(Entity Actor,Hero Hero)> childContacts = new();
    private LootMatches unpaired = new(), unmatchedHost = new();
    private LinkedList<(GenericCell Actor,string? Producer)> cells = new();
    private Dictionary<(IntPtr,int),LinkedListNode<(GenericCell Actor,string? Producer)>> pending = new();
    private Dictionary<(IntPtr,int),Hero> waitingPickup = new();
    private Queue<(GenericCell Actor,Hero Hero)> boundPickups = new();
    private HashSet<(IntPtr Pointer, int Uid)> personal = new();
    private Dictionary<IntPtr,Entity> stockOwners = new();
    private readonly HashSet<(IntPtr,int)> guardedCells = new();
    private readonly HashSet<(IntPtr,int)> clientFloor = new();
    // Unmatched gems are inert. A bound gem exposes its original value to native
    // collectors, including the Gold Gorger, until this mode releases the floor.
    private sealed class TrackedGem(Gem actor,int amount)
    {
        internal readonly Gem Actor = actor;
        internal readonly int Amount = amount;
        internal long Generation;
        internal LinkedListNode<TrackedGem>? Node;
    }
    private readonly Dictionary<(IntPtr,int),TrackedGem> gemAmounts = new();
    private readonly LinkedList<TrackedGem> armed = new();
    private long gemGeneration = 1;
    private const int ImmediateDisarms = 32;
    private bool collectorHook;
    private bool DisarmsPending => armed.First is { } first && first.Value.Generation != gemGeneration;
    private Level? beforeFirstEpoch;
    private bool awaitingFirstEpoch = true;
    private Entity? deniedContact;
    private bool departing, replacementCut;
    private int personalDepth, replayDepth, moneySourceDepth;
    private Level? earlyMoneyFloor;
    private HashSet<(IntPtr,int)>? earlyMoney;
    internal readonly struct MoneyDropScope : IDisposable
    {
        private readonly NativeLoot owner;
        internal MoneyDropScope(NativeLoot owner) { this.owner=owner; owner.moneySourceDepth++; }
        public void Dispose() => owner.moneySourceDepth--;
    }

    private void MarkLocalMoney(Entity actor)
    {
        var key=(actor.HashlinkPointer,actor.__uid);
        personal.Add(key);
        var floor=actor._level;
        if (floor == null || floor.HashlinkPointer == (LiveLevel ?? CaptureLevel)?.HashlinkPointer ||
            floor.HashlinkPointer != Game.Class.ME?.curLevel?.HashlinkPointer) return;
        if (earlyMoneyFloor?.HashlinkPointer != floor.HashlinkPointer) { earlyMoneyFloor=floor; earlyMoney=new(); }
        if (earlyMoney!.Count >= LootLedger.MaxWorldEntries && !earlyMoney.Contains(key))
        { fail(new InvalidDataException("local currency capacity")); return; }
        earlyMoney.Add(key);
    }
    internal string? Source;
    internal Level? CaptureLevel;
    private HashSet<string> consumed = new(StringComparer.Ordinal);
    private Dictionary<(IntPtr,int),(Entity Actor,string? Producer)> closedSources = new();
    private Dictionary<(IntPtr,int),long> sourcesByActor = new();
    internal ImmutableDictionary<long,string> FloorOrigins = ImmutableDictionary<long,string>.Empty;
    internal ImmutableDictionary<long,string>? Restoring;
    private ImmutableDictionary<long,string>? recoveredFloor;
    internal Action<int,int,int>? Moved;
    internal Func<bool>? Admitted;
    internal bool Quarantined(Entity actor) => clientFloor.Contains((actor.HashlinkPointer,actor.__uid)) &&
        !TakesAlone((actor.HashlinkPointer,actor.__uid)) && (!Enabled || LiveLevel?.HashlinkPointer != actor._level.HashlinkPointer || Admitted?.Invoke() == false ||
            !TryOccurrence(actor,out _));
    internal Func<int,string> PublishedId = null!;
    internal bool Enabled;
    internal Level? LiveLevel;
    internal readonly LootSubscriptions Hooks;

    internal NativeLoot(bool host, Func<LootSpawn,int> author, Action<int> retire, Action<Exception> fail, Action<string> log)
    {
        this.host = host;
        this.author = author;
        this.retire = retire;
        this.fail = fail;
        this.log = log;
        Hooks = new(
            (() => Hook__Loot.create += Create, () => Hook__Loot.create -= Create),
            (() => Hook_Entity.init += Init, () => Hook_Entity.init -= Init),
            (() => Hook_ItemDrop.init += InitDrop, () => Hook_ItemDrop.init -= InitDrop),
            (() => Hook_Entity.destroy += Destroy, () => Hook_Entity.destroy -= Destroy),
            (() => Hook_CupidityDagger.dropAdditionalGold += Cupidity, () => Hook_CupidityDagger.dropAdditionalGold -= Cupidity),
            (() => Hook_GoldDigger.dropGold += Digger, () => Hook_GoldDigger.dropGold -= Digger),
            (() => Hook_TreasureChest.onCooldownEnd += ChestCooldown, () => Hook_TreasureChest.onCooldownEnd -= ChestCooldown),
            (() => Hook_Mob.dropLoot += DropMobLoot, () => Hook_Mob.dropLoot -= DropMobLoot),
            (() => Hook_Level.updatedDelayedLoots += DrainMobLoot, () => Hook_Level.updatedDelayedLoots -= DrainMobLoot),
            (() => dc.hl.types.Hook_ArrayObj.remove += RemoveQueueEntry, () => dc.hl.types.Hook_ArrayObj.remove -= RemoveQueueEntry),
            (() => Hook_Gem.pickUp += PickGem, () => Hook_Gem.pickUp -= PickGem),
            (() => Hook_ItemDrop.recycle += Recycle, () => Hook_ItemDrop.recycle -= Recycle),
            (() => Hook_Hero.dropAndUpdateItem += DropAndUpdate, () => Hook_Hero.dropAndUpdateItem -= DropAndUpdate),
            (() => Hook_Hero.onAfterPickItem += AfterPick, () => Hook_Hero.onAfterPickItem -= AfterPick));
    }

    internal void Enter(Level level)
    {
        ChangeRoom(level);
        // The menu can admit the client well before CSF publishes the first epoch.
        // Keep this floor's producer slots for the ordinary first discovery scan.
        var early = beforeFirstEpoch?.HashlinkPointer == level.HashlinkPointer ? closedSources : null;
        if (early != null) closedSources = new();
        DetachFloor();
        if (early != null) closedSources = early;
        beforeFirstEpoch = null;
        awaitingFirstEpoch = false;
        CaptureLevel = LiveLevel = level;
        departing = replacementCut = hadCut = cutDone = false;
        ids = new();
        occurrences = new();
        consumed = new(StringComparer.Ordinal);
        earlyMoneyFloor = null; earlyMoney = null;
        // Loot of the guest's own kills can still wait for its timer when the host is back.
        if (host) queuedSources = new();
        else
        {
            foreach (var (row,entry) in queuedSources) if (entry.Producer is not (AloneKill or LocalOnly)) queuedSources.Remove(row);
            NameQueue(level);
        }
        pending = new(); cells = new(); waitingPickup = new(); boundPickups = new();
        tracked = new(); stockOwners = new();
        sourcesByActor = new();
        FloorOrigins = Restoring ?? ImmutableDictionary<long,string>.Empty;
        recoveredFloor = Restoring == null ? null : ImmutableDictionary<long,string>.Empty;
        StartScan(level);
    }

    private static SliceKind Kind(Entity e) => e switch
    {
        ItemDrop drop => LootEquipment.IsTreasure(drop.item) ? SliceKind.Treasure : SliceKind.Equipment,
        GoldOre => SliceKind.Gold, Gem => SliceKind.Gem,
        GenericCell => SliceKind.Cell, _ => SliceKind.Other
    };

    private bool Stock(ItemDrop drop)
    {
        var item = drop.item;
        if (LootEquipment.IsTreasure(item)) return drop.inArmory;
        if (drop.inArmory || !LootEquipment.Eligible(item)) return true;
        // A Forge offer aliases the hero's inventory. Booth/shrine stock can alias a drop too.
        // This lookup runs on equipment creation or the single world-entry cut only.
        var inventory = drop._level.game.hero?.inventory?.items;
        int count = inventory?.length ?? 0;
        if (count == 0 && stockOwners.Count == 0) return false;
        var pointer = item.HashlinkPointer;
        for (int i = 0; i < count; i++)
            if (inventory!.getDyn(i) is InventItem held && (ReferenceEquals(held,item) || held.HashlinkPointer == pointer)) return true;
        foreach (var owner in stockOwners.Values)
        {
            var held = owner switch { ShopBooth booth when !booth.destroyed => booth.item,
                UpgradeShrine shrine when !shrine.destroyed => shrine.item, _ => null };
            if (held != null && (ReferenceEquals(held,item) || held.HashlinkPointer == pointer)) return true;
        }
        return false;
    }

    private Loot Create(Hook__Loot.orig_create orig, LootType type, Level level, int x, int y)
    {
        // InvItem is not an equipment factory in v35 (its branch throws). Equipment goes through ItemDrop.init.
        bool currency = type is LootType.MoneyGold or LootType.MoneyGem or LootType.MoneyGoldCombo or LootType.MoneyGemCombo;
        bool cell = type is LootType.GenericCell or LootType.GenericCellBonus;
        if (!Enabled || host || Source == null || Source == LocalOnly || personalDepth != 0 || currency && moneySourceDepth != 0 || replayDepth != 0 ||
            LiveLevel == null || level.HashlinkPointer != LiveLevel.HashlinkPointer || !(currency || cell)) return orig(type, level, x, y);
        var kind = cell ? SliceKind.Cell : type is LootType.MoneyGem or LootType.MoneyGemCombo ? SliceKind.Gem : SliceKind.Gold;
        if (unmatchedHost.Take(new LootSpawn { Kind = kind, Producer = Source }) == null) return orig(type, level, x, y);
        try
        {
            // Several native callers dereference the factory result unconditionally to set velocity or tail colour.
            // Supply a retired base Loot with no reward. Entity.destroy schedules native GC and leaves it usable
            // for the rest of the caller's synchronous dispatch. No local currency/cell factory is invoked.
            var result = new Loot(level, x, y);
            result.destroy();
            log("suppress factory=" + type.Index);
            return result;
        }
        catch (Exception ex) { fail(ex); return orig(type, level, x, y); }
    }

    private void Init(Hook_Entity.orig_init orig, Entity e)
    {
        orig(e);
        if (LootGateway.Child(e)) return;
        if (replayDepth != 0) return;
        // PartnerSpent: the partner has been paid for this. A loot world that is closed at the moment would find it on the floor later.
        if (following) { if (Kind(e) != SliceKind.Other) e.destroy(); return; }
        if (TransactionActors != null && (moneySourceDepth != 0 || personalDepth != 0 || Source == LocalOnly) && e is GoldOre or Gem)
        { MarkLocalMoney(e); return; }
        if (personalDepth > 0 || Source == LocalOnly || IsCursed(Source) || e is GenericCell && OutOfHero(e))
        { if (Kind(e) is not (SliceKind.Other or SliceKind.Treasure)) personal.Add((e.HashlinkPointer, e.__uid)); return; }
        if (!Enabled)
        {
            RememberClosed(e,Source);
            return;
        }
        if (e is ShopBooth or UpgradeShrine) stockOwners[e.HashlinkPointer] = e;
        else if (e is GenericCell cell && LiveLevel?.HashlinkPointer == e._level.HashlinkPointer)
        {
            // A roll of the guest that makes way for the host's must not be on the screen for a frame first.
            if (MakesWay(Source)) { Observe(e); return; }
            // Some callers set value, scale or disableStats after init returns.
            var key = (e.HashlinkPointer,e.__uid);
            if (pending.ContainsKey(key) || occurrences.ContainsKey(key)) return;
            if (pending.Count < LootLedger.MaxWorldEntries)
            {
                pending.Add(key,cells.AddLast((cell,Source)));
                guardedCells.Add(key);
            }
            else fail(new InvalidDataException("pending cell capacity"));
        }
        else if (e is GoldOre or Gem or GenericCell) Observe(e);
    }

    // The mutation Ygdar Orus Li Ox saves a hero and throws his cells around him (Hero.tryToApplyYoloPerk #2038 op1801..1876). He collects
    // them again, so they are no find that both would get. An enemy, a chest and a shrine name their cells. These come without a
    // name, in the hero's own cell, before his counter goes to 0.
    private bool OutOfHero(Entity cell) => Source == null && draining == null && Game.Class.ME?.hero is { cells:>0 } hero &&
        cell.cx == hero.cx && cell.cy == hero.cy && cell._level.HashlinkPointer == hero._level?.HashlinkPointer && !PairNativeDrops.OwnsActor(cell);

    internal void FinishCreates() => AdvanceCreates(LootWire.Deadline());
    internal bool HasBoundPickup => boundPickups.Count != 0;

    internal void AdvanceCreates(long deadline)
    {
        if (cells.First == null && boundPickups.Count == 0 && childContacts.Count == 0) return;
        for (int n = 0; n < LootWire.SendsPerFrame; n++)
        {
            if ((host || Admitted?.Invoke() != false) && boundPickups.TryDequeue(out var pickup))
            {
                waitingPickup.Remove((pickup.Actor.HashlinkPointer,pickup.Actor.__uid));
                if (!pickup.Actor.destroyed && !pickup.Hero.destroyed &&
                    pickup.Hero._level?.HashlinkPointer == pickup.Actor._level.HashlinkPointer && TryOccurrence(pickup.Actor,out _))
                {
                    // GenericCell.pickUp credits cells, then dereferences magnetedTo as Hero.
                    // A fresh authoritative replacement has never run native magnet acquisition.
                    pickup.Actor.magnetedTo = pickup.Hero;
                    pickup.Actor.pickUp(pickup.Hero);
                }
            }
            else if (childContacts.Count != 0 && Admitted?.Invoke() == true && childContacts.TryDequeue(out var child))
            {
                if (!child.Actor.destroyed && !child.Hero.destroyed && child.Hero._level?.HashlinkPointer == LiveLevel?.HashlinkPointer &&
                    TryOccurrence(child.Actor,out _))
                {
                    if (child.Actor is GoldOre gold) gold.pickUp(child.Hero);
                    else if (child.Actor is Gem gem) gem.pickUp(child.Hero);
                }
            }
            else if (cells.First is { } first) FinalizeCell(first);
            else break;
            if (LootWire.Expired(deadline)) break;
        }
    }

    private void FinalizeCell(LinkedListNode<(GenericCell Actor,string? Producer)> node)
    {
        var (actor,source) = node.Value;
        guardedCells.Remove((actor.HashlinkPointer,actor.__uid));
        pending.Remove((actor.HashlinkPointer,actor.__uid));
        cells.Remove(node);
        ObserveFrom(actor,source);
    }

    internal void Close()
    {
        DisarmGems();
        CaptureLevel ??= LiveLevel;
        Enabled = cutDone = false;
        LiveLevel = null;
    }

    internal bool BeforeCellPickup(GenericCell cell, Hero hero) => CellContact(cell,hero,true);

    internal bool CellContact(GenericCell cell, Hero hero,bool consume)
    {
        var key = (cell.HashlinkPointer,cell.__uid);
        if (IsPersonal(key) || PairNativeDrops.OwnsActor(cell)) return true;
        return BoundCellContact(cell,hero,key,consume,out _);
    }

    internal bool BoundCellContact(GenericCell cell, Hero hero,(IntPtr,int) key,bool consume,out string? occurrence)
    {
        occurrence = null;
        if (!Enabled || LiveLevel?.HashlinkPointer != cell._level.HashlinkPointer)
        {
            if (TakesAlone(key) || CaptureLevel?.HashlinkPointer != cell._level.HashlinkPointer && !clientFloor.Contains(key) &&
                !occurrences.ContainsKey(key) && !guardedCells.Contains(key)) return true;
            return WaitForCell(cell,hero);
        }
        if (!host && Admitted?.Invoke() == false) return WaitForCell(cell,hero);
        if (pending.TryGetValue(key, out var entry))
        {
            if (!host) waitingPickup.TryAdd(key,hero);
            FinalizeCell(entry);
        }
        if (cell.destroyed) return false;
        if (occurrences.TryGetValue(key,out occurrence)) return !consume || host || consumed.Add(occurrence);
        if (!host && unpaired.Contains(cell)) waitingPickup.TryAdd(key,hero);
        return DenyContact(cell);
    }

    private bool WaitForCell(GenericCell cell, Hero hero)
    {
        var key = (cell.HashlinkPointer,cell.__uid);
        if (!host && !departing && cell._level.HashlinkPointer == (LiveLevel ?? CaptureLevel)?.HashlinkPointer &&
            waitingPickup.TryAdd(key,hero) && occurrences.ContainsKey(key))
            boundPickups.Enqueue((cell,hero));
        return DenyContact(cell);
    }

    private bool DenyContact(Entity actor)
    {
        if (!host && (leftIds.ContainsKey((actor.HashlinkPointer,actor.__uid)) ||
            !departing && actor._level.HashlinkPointer == (LiveLevel ?? CaptureLevel ?? beforeFirstEpoch)?.HashlinkPointer))
            deniedContact = actor;
        return false;
    }

    internal void NextFrame() => deniedContact = null;
    internal void HoldContact(Entity actor) => deniedContact = actor;

    internal bool BeforeMoneyPickup(Entity actor)
    {
        if (Quarantined(actor)) return DenyContact(actor);
        if (TakesAlone((actor.HashlinkPointer,actor.__uid))) return true;
        if (!Enabled && CaptureLevel != null && CaptureLevel.HashlinkPointer == actor._level.HashlinkPointer &&
            !IsPersonal((actor.HashlinkPointer,actor.__uid)) && !PairNativeDrops.OwnsActor(actor))
            return DenyContact(actor);
        return true;
    }

    private void PickGem(Hook_Gem.orig_pickUp orig, Gem gem, Hero hero)
    {
        var gate = LootGateway.Enter(GateEntry.Gem, gem, hero);
        if (!gate.Runs) return;
        orig(gem,hero);
        LootGateway.Exit(in gate, gem, hero);
    }

    private void GuardGem(Entity e,bool bound = false)
    {
        if (e is not Gem gem) return;
        var key = (e.HashlinkPointer,e.__uid);
        if (!gemAmounts.TryGetValue(key,out var entry))
            gemAmounts.Add(key,entry = new(gem,gem.value));
        if (entry.Node?.List != null) armed.Remove(entry.Node);
        if (!bound) { gem.value = 0; return; }
        entry.Generation = gemGeneration;
        armed.AddLast(entry.Node ??= new(entry));
        if (armed.Count > ImmediateDisarms && !collectorHook)
        {
            Hook_Gem.pickUpByEntity += CollectGem;
            collectorHook = true;
        }
        gem.value = entry.Amount;
    }

    private void DisarmGems()
    {
        if (armed.Last?.Value.Generation != gemGeneration) return;
        gemGeneration++;
        DrainGems(ImmediateDisarms);
    }

    private void DrainGems(int limit)
    {
        for (int i=0;i<limit && DisarmsPending;i++)
        {
            var entry = armed.First!.Value;
            armed.RemoveFirst();
            if (!entry.Actor.destroyed) entry.Actor.value = 0;
        }
    }

    // Above the eager bound an enemy can arrive before the next cleanup slice.
    // Gem.pickUpByEntity reads value inside orig (v35 op9), so clear a retired
    // generation before letting that native call read it.
    private void CollectGem(Hook_Gem.orig_pickUpByEntity orig,Gem gem,Entity collector)
    {
        if (gemAmounts.TryGetValue((gem.HashlinkPointer,gem.__uid),out var tracked) &&
            tracked.Generation != gemGeneration) gem.value = 0;
        orig(gem,collector);
    }

    private void ForgetGem((IntPtr,int) key)
    {
        if (gemAmounts.Remove(key,out var entry) && entry.Node?.List != null) armed.Remove(entry.Node);
    }

    internal int GemAmount(Gem gem) => gemAmounts.TryGetValue((gem.HashlinkPointer,gem.__uid),out var entry) ? entry.Amount : gem.value;

    private LootSpawn Describe(Entity e) => e switch
    {
        ItemDrop d => new(Kind(d), e.cx, e.cy, 0, d.isNew, 1, null, LootEquipment.Pack(d.item)),
        GoldOre g => new(SliceKind.Gold, e.cx, e.cy, g.value, g.fromCombo, 1, null, "-"),
        Gem g => new(SliceKind.Gem, e.cx, e.cy, GemAmount(g), g.fromCombo, 1, null, "-"),
        GenericCell c => new(SliceKind.Cell, e.cx, e.cy, c.value, c.disableStats, c.scale, c.colorOverride, "-"),
        _ => throw new InvalidOperationException("unexpected loot kind")
    };
    private void InitDrop(Hook_ItemDrop.orig_init orig, ItemDrop drop)
    {
        orig(drop);
        LootGateway.Ejected(drop);
        if (replayDepth != 0 || following || stagedActors.Contains((drop.HashlinkPointer,drop.__uid))) return;
        if (!Dug(drop,out bool fromFire)) drop.destroy();
        else if (IsGift(drop)) KeepOwn(drop);
        else ObserveFrom(drop,fromFire ? LocalOnly : Source);
    }
    private void RememberClosed(Entity e,string? producer)
    {
        if (Kind(e) == SliceKind.Other || KeepKill(e,producer) || OwnTreasure(e,ref producer)) return;
        if (IsCursed(producer)) producer = LocalOnly; // all but its gems
        if (Free) { RememberAlone(e,producer); return; }
        // The host's copy of this nugget, pile or wall pays (Breaks), and needs no ticket of the guest for that.
        if (!host && LootFixture.IsSource(producer)) { MadeWay?.Invoke(true); e.destroy(); return; }
        if (!host && StillMine(e,producer) || departing && e is ItemDrop) return;
        if (!host && awaitingFirstEpoch && CaptureLevel == null && !departing && producer != null &&
            e._level.HashlinkPointer == Game.Class.ME?.curLevel?.HashlinkPointer)
            beforeFirstEpoch ??= e._level;
        if (e._level.HashlinkPointer != (CaptureLevel ?? beforeFirstEpoch)?.HashlinkPointer) return;
        var key = (e.HashlinkPointer,e.__uid);
        if (producer == LocalOnly) personal.Add(key);
        else if ((producer != null || !host && e is not ItemDrop) && !personal.Contains(key) &&
                 !PairNativeDrops.OwnsActor(e) && !occurrences.ContainsKey(key))
        {
            if (e is ItemDrop stock && Stock(stock)) return;
            if (closedSources.Count >= LootLedger.MaxWorldEntries) { fail(new InvalidDataException("closed producer capacity")); return; }
            closedSources[key] = (e,producer);
            if (!host) { clientFloor.Add(key); GuardGem(e); HandOver(e,producer); }
            else if (e is ItemDrop equipment && producer != null) SetOrigin(key,equipment,producer);
        }
    }

    // The host decides what falls here. A roll of the guest that he knows to be the host's as well must never appear: the host
    // publishes his, and a second one can only hang on the guest. After the first snapshot of the room that holds for every roll
    // whose origin the guest cannot name, too. Before that, what lies in the room can still turn out to be the host's own.
    private bool MakesWay(string? producer) => !host && PublisherOmitsProducer && (producer != null || cutDone);
    private bool cutDone;
    // QA evidence: rolls that made way, and whether their producer was known.
    internal Action<bool>? MadeWay;

    private void SetOrigin((IntPtr,int) key,ItemDrop equipment,string producer)
    {
        long origin = OriginKey(equipment);
        if (LootEquipment.IsTreasure(equipment.item)) return; // any gem on the floor is shared, whatever threw it out
        sourcesByActor[key] = origin;
        FloorOrigins = FloorOrigins.SetItem(origin,producer);
        recoveredFloor = recoveredFloor?.SetItem(origin,producer);
    }

    private void RemoveOrigin(long origin)
    {
        FloorOrigins = FloorOrigins.Remove(origin);
        recoveredFloor = recoveredFloor?.Remove(origin);
    }

    private static long OriginKey(int id,bool fresh) => ((long)id << 1) | (fresh ? 1L : 0L);
    // The pinned save retains InventItem.permanentId. Before a native ID is
    // assigned, use the serialized entity UID in a separate key space.
    private static long OriginKey(ItemDrop d) => d.item.permanentId > 0
        ? OriginKey(d.item.permanentId,d.isNew) : ~OriginKey(d.__uid,d.isNew);

    private void Observe(Entity e) => ObserveFrom(e, Source);
    private void ObserveFrom(Entity e,string? producer)
    {
        try
        {
            if (!Enabled) { RememberClosed(e,producer); return; }
            if (LiveLevel == null || e.destroyed || !e.initDone || LiveLevel.HashlinkPointer != e._level.HashlinkPointer || KeepKill(e,producer)) return;
            var key = (e.HashlinkPointer, e.__uid);
            var kind = Kind(e);
            if (kind == SliceKind.Treasure) { if (!IsPersonal(key) && OwnTreasure(e,ref producer)) return; }
            else if (personalDepth > 0 || producer == LocalOnly || IsCursed(producer)) { personal.Add(key); return; }
            if (closedSources.Remove(key,out var remembered)) { producer ??= remembered.Producer; clientFloor.Remove(key); }
            bool rolled = producer != null;
            if (IsPersonal(key) || stagedActors.Contains(key) || occurrences.ContainsKey(key) || clientFloor.Contains(key) || PairNativeDrops.OwnsActor(e)) return;
            if (!LootWire.Ported(kind, false, e is ItemDrop drop && Stock(drop))) return;
            // Hero.pickItem creates the removed equipment with isNew=false. Only a
            // known chest/death producer can make such an item a shared world roll.
            if (producer == null && kind == SliceKind.Equipment && e is ItemDrop restored && Restoring != null)
            {
                if (!Restoring.TryGetValue(OriginKey(restored),out producer))
                    Restoring.TryGetValue(~OriginKey(restored.__uid,restored.isNew),out producer);
                // The guest's copy of a saved item gives way to the host's, once.
                if (!host && producer != null) unvisited = unvisited.Remove(OriginKey(restored)).Remove(~OriginKey(restored.__uid,restored.isNew));
            }
            if (kind == SliceKind.Equipment && e is ItemDrop { isNew: false } && producer == null) return;
            if (rolled && AlreadyOpened(e,producer)) { e.destroy(); return; }
            if (!host)
            {
                if (rolled && StillMine(e,producer)) return;
                if (MakesWay(producer))
                {
                    // Candidate SPAWN contains no native producer identity. The
                    // host publishes this roll; never guess a binding by position.
                    HandOver(e,producer);
                    // A saved item has its origin from the save.
                    MadeWay?.Invoke(producer != null && producer != Nameless);
                    e.destroy();
                    return;
                }
            }
            var spec = Describe(e) with { Producer = producer };
            if (!spec.Valid) throw new InvalidDataException("native loot outside wire bounds");
            if (!host)
            {
                if (unmatchedHost.Take(spec) is { } replica)
                {
                    if (waitingPickup.Remove(key,out var hero) && replica is GenericCell {destroyed:false} cell)
                        boundPickups.Enqueue((cell,hero));
                    e.destroy();
                }
                else if (replacementCut && producer != null)
                {
                    // Across a replacement cut the delayed callback can belong to a roll
                    // the host already removed. Only its authoritative SPAWN can expose it.
                    e.destroy();
                }
                else { unpaired.Add(spec,e); clientFloor.Add(key); GuardGem(e); }
                return;
            }
            int id = author(spec);
            if (id > 0)
            {
                if (e is ItemDrop equipment && producer != null)
                    SetOrigin(key,equipment,producer);
                ids.Add(key, id);
                occurrences.Add(key, PublishedId(id));
                TransactionActors?.Add(occurrences[key],e);
                if (rolled) ReportChest(e._level,producer);
                while (tracked.Count < id) tracked.Add(default);
                tracked[id-1] = (key,scanVersion);
            }
        }
        catch (Exception ex) { fail(ex); }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void Destroy(Hook_Entity.orig_destroy orig, Entity e)
    {
        if (Enabled && e is ShopBooth or UpgradeShrine) stockOwners.Remove(e.HashlinkPointer);
        if (Kind(e) != SliceKind.Other)
        {
            var key = (e.HashlinkPointer, e.__uid);
            if (deniedContact?.HashlinkPointer == key.HashlinkPointer && deniedContact.__uid == key.__uid)
            {
                // pickUpdate calls destroy immediately after virtual pickUp, even on veto.
                // This veto cancels only the caller's destroy. Binding still owns the first contact.
                deniedContact = null;
                return;
            }
            personal.Remove(key);
            own.Remove(key);
            earlyMoney?.Remove(key);
            ForgetGem(key);
            guardedCells.Remove(key);
            clientFloor.Remove(key);
            closedSources.Remove(key);
            if (sourcesByActor.Remove(key,out long origin)) RemoveOrigin(origin);
            else if (host && Restoring != null && e is ItemDrop { item: not null } restored)
                FloorOrigins = FloorOrigins.Remove(OriginKey(restored)).Remove(~OriginKey(restored.__uid,restored.isNew));
            if (pending.Remove(key,out var node)) node.List?.Remove(node);
            waitingPickup.Remove(key);
            unpaired.Destroyed(key);
            unmatchedHost.Destroyed(key);
            if (ids.Remove(key, out int id)) retire(id);
            if (occurrences.Remove(key, out var occurrence))
            {
                TransactionActors?.Remove(occurrence);
                if (replicas.Remove(occurrence)) consumed.Add(occurrence);
            }
            ReportTaken(key,occurrence);
        }
        orig(e);
    }
    private void Cupidity(Hook_CupidityDagger.orig_dropAdditionalGold orig, CupidityDagger weapon, Mob mob)
    {
        personalDepth++;
        try { orig(weapon, mob); } finally { personalDepth--; }
    }
    private void Digger(Hook_GoldDigger.orig_dropGold orig, GoldDigger weapon, int amount, int chunks, Entity target)
    {
        personalDepth++;
        try { orig(weapon, amount, chunks, target); } finally { personalDepth--; }
    }

    internal bool TryOccurrence(Entity actor, out string? id) => occurrences.TryGetValue((actor.HashlinkPointer, actor.__uid), out id);
    internal void AssignMenuDrop(string id, ItemDrop drop)
    {
        var key = (drop.HashlinkPointer,drop.__uid);
        if (!occurrences.TryGetValue(key,out var actual) || actual != id)
            throw new InvalidOperationException("Equipment menu changed occurrence");
        personal.Add(key);
        occurrences.Remove(key);
        ids.Remove(key);
        replicas.Remove(id);
        TransactionActors?.Remove(id);
        ReportTaken(key,id);
        clientFloor.Remove(key);
        if (sourcesByActor.Remove(key,out long origin)) RemoveOrigin(origin);
        // A cancelled personal grant becomes native ejected equipment. The
        // stock save retains isNew; a cold floor scan must not publish it again.
        drop.isNew=false;
    }
    internal bool TryBoundOccurrence((IntPtr,int) actor, out string? id) => occurrences.TryGetValue(actor, out id);
    internal Entity? ActorFor(string id) => host ? TransactionActors?.GetValueOrDefault(id) : replicas.GetValueOrDefault(id).Actor;
    internal bool HasActor(string id) => consumed.Contains(id) || replicas.TryGetValue(id, out var replica) && !replica.Actor.destroyed;
    internal void Relocate(string id,int x,int y)
    {
        if (replicas.TryGetValue(id,out var replica) && !replica.Actor.destroyed)
        {
            var actor = replica.Actor;
            actor.cx = x;
            actor.cy = y;
            GuardGem(actor,true);
        }
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal void Despawn(string id)
    {
        consumed.Remove(id);
        if (!replicas.Remove(id, out var replica)) return;
        var (actor,key) = replica;
        if (actor is ItemDrop) LootGateway.Retired(key);
        deniedContact = null;
        if (actor is Gem) ForgetGem(key);
        clientFloor.Remove(key);
        unmatchedHost.Destroyed(key);
        occurrences.Remove(key);
        if (!actor.destroyed) actor.destroy();
    }

    internal bool IsStaged((IntPtr,int) actor) => stagedActors.Contains(actor);
    internal LootSpawn ChildImage(Entity actor) => Describe(actor);
    internal bool Stage(string key,Entity actor,LootSpawn image)
    {
        if (!Enabled || actor.destroyed || actor._level.HashlinkPointer != LiveLevel?.HashlinkPointer ||
            occurrences.ContainsKey((actor.HashlinkPointer,actor.__uid)) || !stagedActors.Add((actor.HashlinkPointer,actor.__uid))) return false;
        stagedChildren.Add(key,(actor,actor.__uid,image));
        if (actor is ItemDrop)
        {
            personal.Remove((actor.HashlinkPointer,actor.__uid));
            own.Remove((actor.HashlinkPointer,actor.__uid));
        }
        if (actor is Gem) GuardGem(actor);
        return true;
    }

    internal void HoldStaged(Entity actor,Hero hero) => stagedContacts.TryAdd((actor.HashlinkPointer,actor.__uid),hero);

    internal void Discard(string key)
    {
        if (!stagedChildren.Remove(key,out var staged)) return;
        var actor = staged.Actor;
        stagedActors.Remove((actor.HashlinkPointer,staged.Uid));
        stagedContacts.Remove((actor.HashlinkPointer,staged.Uid));
        if (actor.__uid == staged.Uid && !actor.destroyed) { deniedContact = null; actor.destroy(); }
    }

    internal void DiscardChildren()
    {
        while (stagedChildren.Count != 0) Discard(stagedChildren.Keys.First());
        childContacts.Clear();
    }

    internal bool BindChild(string id,int sequence,LootRecord offer,bool origin)
    {
        if (!Enabled || LiveLevel == null) return false;
        Entity actor;
        if (origin)
        {
            if (!stagedChildren.TryGetValue(offer.Offer,out var staged) || staged.Actor.destroyed ||
                staged.Uid != staged.Actor.__uid || staged.Image != offer.Spawn ||
                staged.Actor._level.HashlinkPointer != LiveLevel.HashlinkPointer) return false;
            actor = staged.Actor;
            stagedChildren.Remove(offer.Offer);
            stagedActors.Remove((actor.HashlinkPointer,staged.Uid));
        }
        else
        {
            replayDepth++;
            try { actor = CreateReplica(LiveLevel,offer.Spawn); }
            finally { replayDepth--; }
        }
        var key = (actor.HashlinkPointer,actor.__uid);
        occurrences.Add(key,id);
        if (host)
        {
            // Replaced weapons and declined menu items of both players come this way. These non-new
            // drops need a saved origin to survive a later host scan (a room change, a Continue).
            // MQ is valid in v1 and distinct from every numeric mob/chest source.
            if (actor is ItemDrop swap) SetOrigin(key,swap,"MQ");
            ids.Add(key,sequence);
            TransactionActors!.Add(id,actor);
            while (tracked.Count < sequence) tracked.Add(default);
            tracked[sequence-1] = (key,scanVersion);
        }
        else
        {
            replicas.Add(id,new(actor,key));
            clientFloor.Add(key);
        }
        if (stagedContacts.Remove(key,out var hero)) childContacts.Enqueue((actor,hero));
        if (!host) GuardGem(actor,true);
        else if (origin && actor is Gem gem && gemAmounts.Remove(key,out var saved)) gem.value = saved.Amount;
        return true;
    }

    private static Entity CreateReplica(Level level,LootSpawn s)
    {
        bool flag = s.Flag;
        double scale = s.Scale;
        using var wall = new SecretCell(level,s);
        Entity actor = s.Kind switch
        {
            SliceKind.Equipment or SliceKind.Treasure =>
                new ItemDrop(level,s.X,s.Y,LootEquipment.Unpack(s.Item,level.game,s.Kind == SliceKind.Treasure),flag,Ref<bool>.Null),
            SliceKind.Gold => new GoldOre(level,s.X,s.Y,s.Value,Ref<bool>.From(ref flag)),
            SliceKind.Gem => new Gem(level,s.X,s.Y,s.Value,Ref<bool>.From(ref flag)),
            SliceKind.Cell => new GenericCell(level,s.X,s.Y,Ref<bool>.From(ref flag),Ref<double>.From(ref scale),s.Color) { value=s.Value },
            _ => throw new InvalidDataException("loot kind")
        };
        try
        {
            actor.init();
            if (!actor.initDone || actor.destroyed) throw new InvalidDataException("native spawn failed");
            wall.Place(actor);
            return actor;
        }
        catch { if (!actor.destroyed) actor.destroy(); throw; }
    }

    internal void Materialize(Level level, string occurrence, LootSpawn s)
    {
        if (host || level == null || level.destroyed || level.HashlinkPointer != LiveLevel?.HashlinkPointer)
            throw new InvalidOperationException("closed native loot world");
        replayDepth++;
        Entity? actor = null;
        Hero? picker = null;
        try
        {
            var local = unpaired.Take(s);
            if (local != null)
            {
                if (local.destroyed) { consumed.Add(occurrence); return; }
                var localKey = (local.HashlinkPointer,local.__uid);
                waitingPickup.Remove(localKey,out picker);
                if (Describe(local) == (s with { Producer = null }))
                {
                    replicas.Add(occurrence,new(local,localKey));
                    occurrences.Add(localKey,occurrence);
                    GuardGem(local,true);
                    if (picker != null && local is GenericCell cell) boundPickups.Enqueue((cell,picker));
                    return;
                }
                // The native rolls diverged. Keep the host payload and location.
                clientFloor.Remove(localKey);
                local.destroy();
            }
            actor = CreateReplica(level,s);
            var key = (actor.HashlinkPointer,actor.__uid);
            occurrences.Add(key,occurrence);
            replicas.Add(occurrence,new(actor,key));
            clientFloor.Add(key);
            GuardGem(actor,true);
            if (cutDone && actor is Loot fallen)
                try { Drop(fallen,s); }
                catch (Exception ex) { log("drop motion failed: " + ex.GetType().Name); } // the reward itself is there
            if (picker != null && actor is GenericCell replacement) boundPickups.Enqueue((replacement,picker));
            if (local == null) unmatchedHost.Add(s, actor);
        }
        catch { if (actor != null && !actor.destroyed) actor.destroy(); throw; }
        finally { replayDepth--; }
    }
}
