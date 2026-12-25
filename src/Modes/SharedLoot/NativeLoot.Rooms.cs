using System.Collections.Immutable;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.pr;
using TwinCells.Pairs;
using Game = dc.pr.Game;

namespace TwinCells.Modes.SharedLoot;

// What this PC remembers about the rooms of the current floor. The ledger covers only the room the host stands in.
internal sealed partial class NativeLoot
{
    // Set by the run on every frame. Host: he settles his pickups without the partner. Guest: the host is in another room and
    // cannot answer, so this room is played natively and reported.
    internal bool PartnerAway;
    // Guest: the host is in another room. His loot world here can still be open for a moment.
    internal bool HostElsewhere;
    // Guest: he has been alone here long enough for the host's room line to arrive, so both cannot take the same item.
    internal bool FreeReplicas;
    internal Action<Level,string>? ChestOpened;
    internal Action? ChestWasEmptied;
    private bool Free => PartnerAway && !host && !Enabled;

    // Any room of the floor that the rest of this file belongs to.
    private Level? visited;
    // Rolled on this guest while he was alone. His pickups count as shared ones, no scan may bind or remove them.
    private readonly HashSet<(IntPtr,int)> own = new();
    // Equipment among them. The host gets it as shared loot as soon as both stand in its room.
    internal readonly List<(ItemDrop Drop,int Uid)> Leftovers = new();
    // Some of it still waits for its offer.
    internal bool Offering;
    private readonly Dictionary<IntPtr,(string Map,ImmutableDictionary<long,string> Origins)> rooms = new();
    private ImmutableDictionary<long,string> unvisited = ImmutableDictionary<long,string>.Empty;
    // Both PCs: the shared items in rooms that the guest has copies of, by the ids of the last snapshot he asked for there.
    // The host keeps the originals here, the guest his copies. Either of them can go back alone, and each side reports an
    // item that is taken in the meantime. The next snapshot of a room replaces them.
    private readonly Dictionary<string,Replica> left = new(StringComparer.Ordinal);
    private readonly Dictionary<(IntPtr,int),string> leftIds = new();
    // Host: the guest has asked for the loot of the current room.
    private bool lending;
    internal Action<string>? Taken;

    internal bool IsOwn(Entity actor) => own.Contains((actor.HashlinkPointer,actor.__uid));

    internal void Lend(Level level)
    {
        lending = true;
        foreach (var (id,_) in LeftIn(level)) Forget(id); // he starts over with this room
        StartScan(level);
    }

    private KeyValuePair<string,Replica>[] LeftIn(Level level) => left.Count == 0 ? [] :
        left.Where(row => row.Value.Actor._level.HashlinkPointer == level.HashlinkPointer).ToArray();
    private void Leave(string id,Replica copy)
    {
        if (leftIds.Remove(copy.Identity,out var old)) left.Remove(old);
        left[id] = copy;
        leftIds[copy.Identity] = id;
    }
    private Replica Forget(string id)
    {
        if (left.Remove(id,out var copy)) leftIds.Remove(copy.Identity);
        return copy;
    }
    // The guest walks out. His copies stay where they are.
    private void LeaveReplicas()
    {
        foreach (var (id,copy) in replicas)
        {
            occurrences.Remove(copy.Identity);
            Leave(id,copy);
        }
        replicas = new(StringComparer.Ordinal);
    }
    // The same loot scope opens again. After an accepted door the guest has left his copies here (Depart).
    internal void Return(Level level)
    {
        departing = false;
        if (host) return;
        foreach (var (id,copy) in LeftIn(level))
        {
            Forget(id);
            replicas[id] = copy;
            occurrences[copy.Identity] = id;
        }
    }
    // The host's are his own live items. Only the guest's copies have to go.
    private void Dispose(IEnumerable<KeyValuePair<string,Replica>> copies)
    {
        var old = new Dictionary<string,Replica>(copies);
        foreach (var id in old.Keys) Forget(id);
        if (!host && old.Count != 0) disposal.Enqueue((old.Values.GetEnumerator(),new(),new(),null));
    }

    private static bool SameFloor(Level? previous,Level level)
    {
        if (previous == null) return false;
        if (previous.HashlinkPointer == level.HashlinkPointer) return true;
        if (level.game?.subLevels is not { } floor) return false;
        bool here = false, there = false;
        for (int i = 0; i < floor.length; i++)
        {
            var room = (floor.getDyn(i) as Level)?.HashlinkPointer;
            here |= room == level.HashlinkPointer;
            there |= room == previous.HashlinkPointer;
        }
        return here && there;
    }

    // Called on every frame and before a room is entered. Only another floor or a restart is a new start. A guest can be alone
    // on it before he has a ticket there, so this must not wait for the first loot scope.
    internal bool OnFloor(Level here)
    {
        if (visited?.HashlinkPointer == here.HashlinkPointer) return false;
        bool same = SameFloor(visited,here);
        visited = here;
        if (same) return false;
        personal = earlyMoneyFloor?.HashlinkPointer == here.HashlinkPointer ? earlyMoney! : new();
        own.Clear(); Leftovers.Clear();
        emptied.Clear(); reported.Clear(); handed.Clear(); unreported.Clear();
        spent.Clear(); asked.Clear(); broken.Clear(); lastHit = default;
        rooms.Clear(); queuedSources.Clear();
        unvisited = ImmutableDictionary<long,string>.Empty;
        Dispose(left);
        return true;
    }

    // Every host room change raises the CSF epoch and opens a new loot scope.
    private void ChangeRoom(Level level)
    {
        OnFloor(level);
        var previous = LiveLevel ?? CaptureLevel;
        bool sameFloor = SameFloor(previous,level);
        if (!host)
        {
            if (sameFloor && previous!.HashlinkPointer != level.HashlinkPointer) LeaveReplicas();
            Dispose(LeftIn(level));
        }
        else if (sameFloor && lending && TransactionActors != null)
            foreach (var (key,id) in occurrences)
                if (TransactionActors.TryGetValue(id,out var actor)) Leave(id,new(actor,key));
        TransactionActors?.Clear();
        lending = false;
        // A loaded floor names its origins once, for all of its rooms.
        if (Restoring != null) { unvisited = Restoring; return; }
        if (!sameFloor) return;
        if (host) rooms[previous!.HashlinkPointer] = (previous.map?.id?.ToString() ?? "",FloorOrigins);
        Restoring = rooms.TryGetValue(level.HashlinkPointer,out var known) ? known.Origins : unvisited.IsEmpty ? null : unvisited;
    }

    // A checkpoint names one floor. Its origins cover every room the host has seen there, and what he has not found again yet.
    internal bool Remembers(string map) => !unvisited.IsEmpty || rooms.Values.Any(room => room.Map == map);
    internal ImmutableDictionary<long,string> AllOrigins()
    {
        if (rooms.Count == 0 && unvisited.IsEmpty) return FloorOrigins;
        var all = FloorOrigins.ToBuilder();
        foreach (var (room,known) in rooms)
            if (room != (LiveLevel ?? CaptureLevel)?.HashlinkPointer) all.AddRange(known.Origins.Where(row => !all.ContainsKey(row.Key)));
        all.AddRange(unvisited.Where(row => !all.ContainsKey(row.Key)));
        return all.Count > LootLedger.MaxWorldEntries ? FloorOrigins : all.ToImmutable();
    }

    // ---- the guest alone ----

    // What he rolled while the host was in the room and only his ticket was missing (closedSources) belongs to the host's copy.
    private bool TakesAlone((IntPtr,int) key) => Free && !closedSources.ContainsKey(key) && (FreeReplicas || !clientFloor.Contains(key));

    // The local hero takes this actor natively. Return the shared id it had, so that the host can remove his copy.
    internal string? TakeAlone(Entity actor)
    {
        var key = (actor.HashlinkPointer,actor.__uid);
        if (actor is Gem gem && gemAmounts.ContainsKey(key))
        {
            gem.value = GemAmount(gem);
            ForgetGem(key);
        }
        clientFloor.Remove(key);
        if (occurrences.Remove(key,out var id)) return replicas.Remove(id) ? id : null;
        if (!leftIds.TryGetValue(key,out id)) return null;
        Forget(id);
        return id;
    }

    internal void KeepOwn(ItemDrop drop)
    {
        if (own.Add((drop.HashlinkPointer,drop.__uid))) Leftovers.Add((drop,drop.__uid));
    }

    internal void Unstage(string offer)
    {
        if (!stagedChildren.Remove(offer,out var staged)) return;
        stagedActors.Remove((staged.Actor.HashlinkPointer,staged.Uid));
        stagedContacts.Remove((staged.Actor.HashlinkPointer,staged.Uid));
        if (staged.Actor is ItemDrop drop && drop.__uid == staged.Uid && !drop.destroyed) KeepOwn(drop);
    }

    private void RememberAlone(Entity e,string? producer)
    {
        if (Kind(e) == SliceKind.Other || PairNativeDrops.OwnsActor(e) ||
            e._level.HashlinkPointer != Game.Class.ME?.curLevel?.HashlinkPointer) return;
        var key = (e.HashlinkPointer,e.__uid);
        if (producer == LocalOnly) { personal.Add(key); return; }
        // An unknown item can be shop stock or a quest reward. An item swapped out of the hands is kept by the gateway, a gift by InitDrop.
        if (e is ItemDrop stock && (producer == null || Stock(stock))) return;
        if (AlreadyOpened(e,producer)) { e.destroy(); return; }
        if (ChestOf(producer) is { } chest)
        {
            if (handed.Contains((e._level.HashlinkPointer,chest))) { e.destroy(); return; }
            ReportChest(e._level,chest);
        }
        if (e is ItemDrop drop) KeepOwn(drop);
        else own.Add(key);
    }

    // ---- one chest pays once ----
    // The two PCs shuffle its items differently, so a chest cannot be split. It belongs to the player who gets its first item.

    // Emptied: the partner has it. Reported: this PC has told him so, or has shown the message about it.
    // Handed: the guest has given up an item of it for the host's copy, so that copy pays all of them.
    private readonly HashSet<(IntPtr Room,string Chest)> emptied = new(), reported = new(), handed = new();
    // Host: chests he opened while the partner was in the room, or still loading. He may not have seen it.
    private readonly List<(Level Room,string Chest)> unreported = new();

    private static string? ChestOf(string? producer) => producer is ['C',..]
        ? producer.IndexOf('Q') is > 0 and var pop ? producer[..pop] : producer : null;

    // The native lid. The other PC learns it before the first item appears, and before the event that opens its copy.
    internal void Opens(TreasureChest chest)
    {
        if (chest.isOpen) return;
        var source = ChestSource(chest);
        var fixture = (chest._level.HashlinkPointer,source);
        if (emptied.Contains(fixture)) SayEmpty(fixture);
        else if (host ? PartnerAway : HostElsewhere) ReportChest(chest._level,source);
    }

    private void SayEmpty((IntPtr,string) fixture)
    {
        if (reported.Add(fixture)) ChestWasEmptied?.Invoke();
    }

    private bool AlreadyOpened(Entity e,string? producer)
    {
        if (emptied.Count == 0 || PaidBy(producer) is not { } source || !emptied.Contains((e._level.HashlinkPointer,source))) return false;
        if (source[0] == 'C') SayEmpty((e._level.HashlinkPointer,source));
        return true;
    }

    // A chest the guest opened alone can still throw out items when the host is back. The host's copy will not pay them.
    private bool StillMine(Entity e,string? producer)
    {
        if (reported.Count == 0 || ChestOf(producer) is not { } chest) return false;
        var fixture = (e._level.HashlinkPointer,chest);
        if (!reported.Contains(fixture) || emptied.Contains(fixture)) return false;
        if (e is ItemDrop drop) KeepOwn(drop);
        else own.Add((e.HashlinkPointer,e.__uid));
        return true;
    }

    // The same for an enemy that he has killed as its owner. The mob code and the loot code learn of the host's return at
    // different moments, so only the kill itself counts.
    private bool KeepKill(Entity e,string? producer)
    {
        if (producer != AloneKill) return false;
        if (e is not ItemDrop drop) own.Add((e.HashlinkPointer,e.__uid));
        else if (!Stock(drop)) KeepOwn(drop);
        return true;
    }

    private void HandOver(Entity e,string? producer)
    {
        if (ChestOf(producer) is { } chest && handed.Count < LootLedger.MaxWorldEntries) handed.Add((e._level.HashlinkPointer,chest));
    }

    private void ReportChest(Level level,string? producer)
    {
        if (ChestOf(producer) is not { } chest || !reported.Add((level.HashlinkPointer,chest))) return;
        if (!host || PartnerAway) ChestOpened?.Invoke(level,chest);
        else unreported.Add((level,chest));
    }
    internal void ReportRolls()
    {
        foreach (var (level,chest) in unreported) ChestOpened?.Invoke(level,chest);
        unreported.Clear();
    }

    internal static bool IsChest(ReadOnlySpan<char> chest) => chest.Length is > 1 and <= 32 && chest[0] == 'C' &&
        chest[1..].IndexOfAnyExcept("0123456789.-") < 0;
    // The guest's copy pays nothing (AlreadyOpened). The loot leaves the host's copy at once, wherever its room is: his world is
    // the one that is saved. A blueprint is not shared, so each player still finds his own.
    internal void PartnerOpened(Level level,string chest)
    {
        if (emptied.Count >= LootLedger.MaxWorldEntries || !emptied.Add((level.HashlinkPointer,chest)) || !host) return;
        var entities = level.entities;
        for (int i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not TreasureChest { destroyed:false } copy || ChestSource(copy) != chest) continue;
            while (copy.contents is { length:>0 } contents) contents.pop();
            return;
        }
    }

    // Host, when both stand in the room again: the lid follows. The save then keeps an open chest, not an empty closed one.
    private void OpenEmptied(TreasureChest chest)
    {
        var fixture = (chest._level.HashlinkPointer,ChestSource(chest));
        if (chest.isOpen || !emptied.Contains(fixture) || chest._level.game.hero is not { } hero) return;
        reported.Add(fixture); // it needs no message
        try { chest.open(hero); }
        catch (Exception ex) { log("partner chest failed: " + ex.GetType().Name); }
    }

    // ---- the host ----

    // The guest took his copy while the host was in another room. This report comes ahead of the guest's next READY, so
    // nobody holds a lease on the item yet.
    internal void PartnerTook(string id)
    {
        var actor = Forget(id).Actor;
        // The host has just walked out and his next room has no epoch yet.
        if (actor == null && !Enabled && lending) actor = TransactionActors?.GetValueOrDefault(id);
        if (actor == null || actor.destroyed) return;
        NextFrame();
        actor.destroy();
        // A hidden room cleans up when the host comes back. A checkpoint before that must not bring the item back.
        actor._level.savedEntities?.remove(actor);
    }

    // The actor is gone from this PC. If the host took or lost it, the guest may still have a copy in a room he has left.
    private void ReportTaken((IntPtr,int) key,string? id)
    {
        if (leftIds.TryGetValue(key,out var old))
        {
            Forget(old);
            if (host) Taken?.Invoke(old);
        }
        else if (host && id != null && lending && PartnerAway) Taken?.Invoke(id);
    }
    internal void HostTook(string id)
    {
        if (Forget(id) is { Actor:not null } copy) replicas[id] = copy;
        else if (Enabled) return;
        Despawn(id);
    }

    // Loot that lay in the room before the host came is authored by the first scan. A host alone may touch it earlier.
    internal void AuthorNow(Entity actor)
    {
        var key = (actor.HashlinkPointer,actor.__uid);
        if (!pending.ContainsKey(key) && !occurrences.ContainsKey(key)) ObserveFrom(actor,null);
    }

    internal void ShareSwap(ItemDrop drop) => ObserveFrom(drop,"MQ");

    // The player left the room before the declined item could be shared again. Do it on the next visit.
    internal void ShareLater(ItemDrop drop)
    {
        if (!host) { KeepOwn(drop); return; }
        personal.Remove((drop.HashlinkPointer,drop.__uid));
        if (rooms.TryGetValue(drop._level.HashlinkPointer,out var room))
            rooms[drop._level.HashlinkPointer] = room with { Origins = room.Origins.SetItem(OriginKey(drop),"MQ") };
    }
}