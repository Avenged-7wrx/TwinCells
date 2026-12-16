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
    internal const string LocalOnly = "local";
    private Dictionary<IntPtr,(object Row,string Producer)> queuedSources = new();
    private ArrayObj? draining;

    internal static string ChestSource(TreasureChest chest) => FormattableString.Invariant($"C{chest.cx}.{chest.cy}");
    internal static string MobSource(int id) => id < 0 ? LocalOnly : FormattableString.Invariant($"M{id}");

    private void ChestCooldown(Hook_TreasureChest.orig_onCooldownEnd orig, TreasureChest chest, dc.String key, int subIndex)
    {
        if (!Enabled && CaptureLevel == null && (host || !awaitingFirstEpoch)) { orig(chest,key,subIndex); return; }
        using var source = new SharedLootRun.SharedSource(this, FormattableString.Invariant($"{ChestSource(chest)}Q{chest.popIdx}"));
        orig(chest,key,subIndex);
    }

    // v35 Mob.dropLoot appends individual timed records to level.newLoots. Remember
    // the actual native row, since the timer can pop coincident rewards out of order.
    private void DropMobLoot(Hook_Mob.orig_dropLoot orig, Mob mob)
    {
        if (mob._level.HashlinkPointer != (LiveLevel ?? CaptureLevel)?.HashlinkPointer) { orig(mob); return; }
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
            queuedSources[pointer] = (row,producer == LocalOnly ? LocalOnly : FormattableString.Invariant($"{producer}Q{i-first}"));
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
        if (queuedSources.Count == 0 || level.HashlinkPointer != (LiveLevel ?? CaptureLevel)?.HashlinkPointer) { orig(level); return; }
        var previous = draining;
        using var source = new SharedLootRun.SharedSource(this,null);
        draining = level.newLoots;
        try { orig(level); }
        finally { draining = previous; }
    }

    private bool RemoveQueueEntry(Hook_ArrayObj.orig_remove orig, ArrayObj array, object row)
    {
        bool removed = orig(array,row);
        if (removed && draining != null && array.HashlinkPointer == draining.HashlinkPointer)
            Source = queuedSources.Remove(RowPointer(row),out var entry) ? entry.Producer : null;
        return removed;
    }
}
