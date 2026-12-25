using dc;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using Hashlink.Proxy;
using Hashlink.Proxy.Objects;
using HaxeProxy.Runtime;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class NativeLoot
{
    // AloneKill: an enemy that this guest has killed as its owner (MobsSynchronization.OwnsRoom). The host's copy of it pays nothing.
    // Nameless: a waiting reward in the host's room whose origin the guest does not know. It must not count as his own.
    internal const string LocalOnly = "local", AloneKill = "alone", Nameless = "M";
    private Dictionary<IntPtr,(object Row,string Producer)> queuedSources = new();
    private ArrayObj? draining;
    private bool namelessFall;

    internal static string ChestSource(TreasureChest chest) => FormattableString.Invariant($"C{chest.cx}.{chest.cy}");
    internal static string MobSource(int id) => id < 0 ? LocalOnly : FormattableString.Invariant($"M{id}");

    private void ChestCooldown(Hook_TreasureChest.orig_onCooldownEnd orig, TreasureChest chest, dc.String key, int subIndex)
    {
        if (!Enabled && !PartnerAway && CaptureLevel == null && (host || !awaitingFirstEpoch)) { orig(chest,key,subIndex); return; }
        using var source = new SharedLootRun.SharedSource(this, FormattableString.Invariant($"{ChestSource(chest)}Q{chest.popIdx}"));
        orig(chest,key,subIndex);
    }

    // v35 Mob.dropLoot appends individual timed records to level.newLoots. Remember
    // the actual native row, since the timer can pop coincident rewards out of order.
    private void DropMobLoot(Hook_Mob.orig_dropLoot orig, Mob mob)
    {
        // The guest can be alone in a room for which he has never had a loot world.
        bool alone = Source == AloneKill;
        if (!alone && mob._level.HashlinkPointer != (LiveLevel ?? CaptureLevel)?.HashlinkPointer) { orig(mob); return; }
        var queue = mob._level.newLoots;
        int first = queue.length;
        string producer = Source ?? MobSource(MS.IsSyncMob(mob) && MS.TryGetMobSyncId(mob,out int id) ? id : -1);
        using var source = new SharedLootRun.SharedSource(this,producer);
        orig(mob);
        int end = queue.length;
        for (int i = first; i < end; i++)
        {
            if (queuedSources.Count >= LootLedger.MaxWorldEntries) { fail(new InvalidDataException("delayed loot capacity")); return; }
            object row = queue.getDyn(i);
            var pointer = RowPointer(row);
            if (pointer == IntPtr.Zero) { fail(new InvalidDataException("unknown native loot queue row")); return; }
            queuedSources[pointer] = (row,alone || producer == LocalOnly ? producer : FormattableString.Invariant($"{producer}Q{i-first}"));
        }
    }

    private static IntPtr RowPointer(object row)
    {
        var raw = row is HaxeProxyBase proxy ? proxy.HashlinkObj : row as HashlinkObj;
        if (raw is HashlinkVirtual view && view.GetValue() is { } backing) raw = backing;
        return raw?.HashlinkPointer ?? (row as HaxeProxyBase)?.HashlinkPointer ?? IntPtr.Zero;
    }

    private void DrainMobLoot(Hook_Level.orig_updatedDelayedLoots orig, Level level)
    {
        if (!host && falling == null && level.HashlinkPointer == LiveLevel?.HashlinkPointer) falling = level.newLoots;
        if (queuedSources.Count == 0 && falling is not { length: >0 } ||
            host && level.HashlinkPointer != (LiveLevel ?? CaptureLevel)?.HashlinkPointer)
        {
            // Before his first ticket on a floor the guest has no names for the rows. What falls out of them is no gift (IsGift) all the same.
            namelessFall = true;
            try { orig(level); }
            finally { namelessFall = false; }
            return;
        }
        NameOwn(level);
        var previous = draining;
        using var source = new SharedLootRun.SharedSource(this,null);
        draining = level.newLoots;
        try { orig(level); }
        finally
        {
            if (falling?.HashlinkPointer == draining?.HashlinkPointer) namedRows = falling?.length ?? 0;
            draining = previous;
        }
    }

    private bool RemoveQueueEntry(Hook_ArrayObj.orig_remove orig, ArrayObj array, object row)
    {
        bool removed = orig(array,row);
        if (removed && draining != null && array.HashlinkPointer == draining.HashlinkPointer) Source = TakeRow(row);
        return removed;
    }

    // Level.dropMobLoots #2383 pushes a fresh virtual whose timer is Null<Float>. updatedDelayedLoots #2385 reads the row as a
    // virtual with a plain Float, and at that moment HashLink puts one dynamic object behind both. So the pointer of the push is
    // not the pointer seen here. The remembered row leads to that object as well by now.
    private string? TakeRow(object row)
    {
        var pointer = RowPointer(row);
        if (!queuedSources.Remove(pointer,out var entry))
            foreach (var (key,queued) in queuedSources)
                if (RowPointer(queued.Row) == pointer) { queuedSources.Remove(key,out entry); break; }
        // In the host's room every enemy's row has a name on the guest, and so have the gold of his lore scenes and every row that was
        // there before him. If one is lost all the same, the host has a reward like it, and a second one would pay twice.
        return entry.Row != null ? entry.Producer : MakesWay(null) && Enabled ? Nameless : null;
    }

    // Guest: rewards that still wait for their timer when he comes in, also out of a loaded save, are the host's as well.
    private ArrayObj? falling;
    // Rows of it that have a name. Native appends new ones and closes the gap of one that has fallen.
    private int namedRows;
    private void NameQueue(Level level)
    {
        NameOwn(level);
        falling = level.newLoots;
        namedRows = 0;
        NameRest("M0");
    }

    // Guest: only Mob.dropLoot #1052 and LoreManager.onDropGold #4361 fill the queue. The rewards of an enemy got their name when they were
    // pushed. A new row without one is the gold of a lore scene. Each player reads the scene for himself, so it is his own.
    private void NameOwn(Level level)
    {
        if (!host && falling != null && falling.HashlinkPointer == level.newLoots?.HashlinkPointer) NameRest(LocalOnly);
    }

    private void NameRest(string producer)
    {
        for (int i = namedRows; falling != null && i < falling.length; i++)
        {
            object row = falling.getDyn(i);
            var pointer = RowPointer(row);
            if (pointer != IntPtr.Zero && !queuedSources.ContainsKey(pointer) && queuedSources.Values.All(known => RowPointer(known.Row) != pointer))
                queuedSources[pointer] = (row,producer);
        }
        namedRows = falling?.length ?? 0;
    }
}
