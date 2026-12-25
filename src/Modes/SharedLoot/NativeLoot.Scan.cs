using dc;
using dc.en.inter;
using dc.pr;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class NativeLoot
{
    private List<((IntPtr,int) Key,int Version)> tracked = new();
    private int scanVersion, scanPass = 3, scanIndex, priorIds;
    private long purgeThrough = -1;
    private readonly Queue<(IEnumerator<Replica> Replicas,LootMatches Locals, LinkedList<(dc.en.loot.GenericCell Actor,string? Producer)> Cells,
        IEnumerator<(Entity Actor,string? Producer)>? Closed)> disposal = new();

    internal bool AwaitingEquipmentScan(ItemDrop drop) => !host && scanPass != 3 && (drop.isNew || LootEquipment.IsTreasure(drop.item)) &&
        LiveLevel?.HashlinkPointer == drop._level.HashlinkPointer;

    internal void StartScan(Level level)
    {
        scanVersion++;
        scanPass = 0;
        scanIndex = level.entities.length;
        priorIds = tracked.Count;
    }

    // The pinned entity array appends on init and compacts on removal. Walk its
    // original prefix backwards. Compaction may revisit an identity but cannot
    // skip a surviving earlier element; init/destroy handle the appended suffix.
    internal bool AdvanceScan(long deadline)
    {
        if (scanPass == 3 || LiveLevel == null || !Enabled) return true;
        var entities = LiveLevel.entities;
        for (int steps = 0; steps < LootWire.CutSteps; steps++)
        {
            if (scanPass == 2)
            {
                if (scanIndex >= priorIds)
                {
                    if (host && pending.Count != 0) return false;
                    scanPass = 3;
                    if (recoveredFloor != null)
                    {
                        // The rest of a loaded floor can still lie in rooms the host has not entered.
                        unvisited = unvisited.RemoveRange(recoveredFloor.Keys);
                        FloorOrigins = recoveredFloor;
                        recoveredFloor = null;
                    }
                    Restoring = null;
                    return true;
                }
                var (key, version) = tracked[scanIndex++];
                if (version != scanVersion && ids.TryGetValue(key,out int id) && id == scanIndex)
                {
                    ids.Remove(key);
                    occurrences.Remove(key);
                    if (sourcesByActor.Remove(key,out long origin)) RemoveOrigin(origin);
                    retire(id);
                }
            }
            else
            {
                scanIndex = System.Math.Min(scanIndex,entities.length);
                if (scanIndex == 0)
                {
                    scanPass++;
                    scanIndex = scanPass == 1 ? entities.length : 0;
                    continue;
                }
                if (entities.getDyn(--scanIndex) is Entity { destroyed:false } actor)
                {
                    if (scanPass == 0)
                    {
                        if (actor is ShopBooth or UpgradeShrine) stockOwners[actor.HashlinkPointer] = actor;
                        else if (host && emptied.Count != 0 && actor is TreasureChest chest) OpenEmptied(chest);
                    }
                    else if (Kind(actor) != SliceKind.Other)
                    {
                        var key = (actor.HashlinkPointer,actor.__uid);
                        if (ids.TryGetValue(key,out int id))
                        {
                            tracked[id-1] = (key,scanVersion);
                            Moved?.Invoke(id,actor.cx,actor.cy);
                        }
                        else if (!pending.ContainsKey(key)) ObserveFrom(actor,null);
                    }
                }
            }
            if (LootWire.Expired(deadline)) break;
        }
        return false;
    }

    private bool hadCut;
    internal void BeginClientCut()
    {
        purgeThrough = -1;
        replacementCut = hadCut;
        hadCut = true;
        cutDone = false;
    }

    internal bool FinishClientCut(long deadline)
    {
        if (scanPass != 3 || cells.Count != 0 || disposal.Count != 0) return false;
        // The snapshot is complete. From here on the guest has nothing to add (MakesWay).
        if (purgeThrough < 0) { purgeThrough = unpaired.Last; cutDone = true; }
        for (int i=0;i<LootWire.CutSteps;i++)
        {
            var local = unpaired.TakeThrough(purgeThrough);
            if (local == null) return true;
            clientFloor.Remove((local.HashlinkPointer,local.__uid));
            if (!local.destroyed) local.destroy();
            if (LootWire.Expired(deadline)) break;
        }
        return false;
    }

    private void DetachFloor()
    {
        deniedContact = null;
        if ((!host && (replicas.Count != 0 || unpaired.Last != 0 || closedSources.Count != 0)) || cells.Count != 0)
            disposal.Enqueue((replicas.Values.GetEnumerator(),unpaired,cells,
                !host && closedSources.Count != 0 ? closedSources.Values.GetEnumerator() : null));
        closedSources = new();
        cells = new(); waitingPickup = new(); boundPickups = new();
        replicas = new(StringComparer.Ordinal);
        unpaired = new(); unmatchedHost = new();
    }

    internal void Depart()
    {
        departing = true;
        // The door can also lead to another room of this floor. OnFloor forgets these copies on a new one.
        if (!host) LeaveReplicas();
        DetachFloor();
        // Keep CaptureLevel until the next PAIR/CSF scope so a native pickup on
        // the still-installed departing level cannot acquire ordinary authority.
    }

    internal void Quiesce(bool ordinaryHost = false)
    {
        awaitingFirstEpoch = false;
        Close();
        if (ordinaryHost && !departing)
        {
            // These are the host's own still-live actors. Once the link falls
            // back to Ordinary their original native pickups own the rewards.
            cells = new();
            pending = new();
        }
        DetachFloor();
        Dispose(left);
        CaptureLevel = null;
    }

    internal void RemoveHooks()
    {
        if (Hooks.Count == 0) return;
        // Native hero pickup reads the field directly after unsubscription. Leave the
        // native callback first, then disarm just the surviving gems before removing it.
        DisarmGems();
        if (ReleaseCollector()) Hooks.Remove();
    }

    internal bool ReleaseCollector()
    {
        if (DisarmsPending) return false;
        if (collectorHook) { dc.en.loot.Hook_Gem.pickUpByEntity -= CollectGem; collectorHook = false; }
        return true;
    }

    internal bool AdvanceDisposal(long deadline)
    {
        if (DisarmsPending) DrainGems(LootWire.CutSteps);
        for (int i=0;i<LootWire.CutSteps && disposal.TryPeek(out var old);i++)
        {
            var actor = old.Replicas.MoveNext() ? old.Replicas.Current.Actor : old.Locals.TakeThrough(long.MaxValue);
            if (actor == null && old.Cells.First is { } cell)
            {
                actor = cell.Value.Actor;
                old.Cells.RemoveFirst();
                guardedCells.Remove((actor.HashlinkPointer,actor.__uid));
                pending.Remove((actor.HashlinkPointer,actor.__uid));
            }
            if (actor == null && old.Closed?.MoveNext() == true) actor = old.Closed.Current.Actor;
            if (actor == null)
            {
                old.Replicas.Dispose();
                old.Closed?.Dispose();
                disposal.Dequeue();
                continue;
            }
            clientFloor.Remove((actor.HashlinkPointer,actor.__uid));
            ForgetGem((actor.HashlinkPointer,actor.__uid));
            if (!actor.destroyed) actor.destroy();
            if (LootWire.Expired(deadline)) break;
        }
        return DisposalComplete;
    }
    internal bool DisposalComplete => disposal.Count == 0 && !DisarmsPending;
    internal bool NeedsFrame => !DisposalComplete || Enabled &&
        (cells.Count != 0 || boundPickups.Count != 0 || childContacts.Count != 0 || Offering || !host && scanPass != 3);
}
