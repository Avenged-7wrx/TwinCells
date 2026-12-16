using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using dc.en;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using HarmonyLib;
using Hashlink.Proxy;
using Hashlink.Proxy.Objects;
using HaxeProxy.Runtime;
using TwinCells.Platform;

namespace TwinCells.Tests.Offline;

// Reuse the B13 managed VM heap below the pinned getters. Recorded B14 SewerShort shape:
// 129 canonical actors, one distinct incoming proxy per actor, 129 x 129 identity attempts.
// Native addresses are synthetic. No dereference of an actual game pointer.
public static partial class NativeMobIdentityScanTests
{
    static T Proxy<T>(IntPtr p) where T : HaxeProxyBase
    {
        var wrapper = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        var backing = (HashlinkObject)RuntimeHelpers.GetUninitializedObject(typeof(HashlinkObject));
        GC.SuppressFinalize(wrapper);
        GC.SuppressFinalize(backing);
        typeof(HashlinkObj).GetField("<HashlinkPointer>k__BackingField", Instance)!.SetValue(backing, p);
        typeof(HaxeProxyBase).GetField("<HashlinkObj>k__BackingField", Instance)!.SetValue(wrapper, backing);
        return wrapper;
    }

    public static int RunB16Identity()
    {
        IReadOnlyList<string>? Read(string name)
        {
            using var stream = typeof(NetNode).Assembly.GetManifestResourceStream(name);
            if (stream == null) return null;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Split('\n');
        }
        ModuleHost.ReadBuildData(Read, out var rows, out var layout, out var errors);
        TestContext.Equal(0, errors.Count, "build resources");
        PatchCounters.Configure(layout, false);
        var leaves = new Harmony("TwinCells.B16.Offline.Leaves");
        leaves.Patch(AccessTools.Method(typeof(HookHub), "AddEvent"), prefix: Patch(nameof(SkipNativeEvent)));
        leaves.Patch(AccessTools.Method(typeof(CoopSyncFixes), "Disabled"), prefix: Patch(nameof(DisableUnrelatedFeatures)));
        HookHub.Configure(rows, null);
        HookHub.Begin(ModuleId.SyncFixes);
        new CoopSyncFixes().Initialize();
        TestContext.True(HookHub.Commit(ModuleId.SyncFixes).Ok, "CSF install");
        var node = (NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
        GC.SuppressFinalize(node);
        AccessTools.Field(typeof(NetNode), "_role").SetValue(node, NetRole.Client);
        AccessTools.Property(typeof(LobbySession), "NetRef").SetValue(null, node);
        var active = Proxy<Level>(100);
        var other = Proxy<Level>(200);
        AccessTools.Field(typeof(MobsSynchronization), "currentLevel").SetValue(null, active);
        AccessTools.Field(typeof(MobsSynchronization), "s_levelIdentityReady").SetValue(null, true);
        AccessTools.Field(typeof(MobsSynchronization), "s_levelIdentityToken").SetValue(null, 1);
        using var heap = new ReplayHeap(typeof(dc.Entity), typeof(HashlinkObj).Assembly);
        const int n = 129;
        var list = new List<Mob>();
        var ids = new Dictionary<Mob, int>(TrackedMobAliasCache.MapKeys.NetIds);
        var slots = new Dictionary<Mob, int>(TrackedMobAliasCache.MapKeys.Indices);
        var incoming = new Mob[n];
        for (int i = 0; i < n; i++)
        {
            var address = heap.Allocate(active);
            list.Add(Proxy<Mob>(address));
            ids[list[i]] = i + 1;
            incoming[i] = Proxy<Mob>(address);
        }
        // Model the archived canCertify=False, channelFallbacks=0. Never populate a certified alias.
        var generation = AccessTools.Inner(typeof(TrackedMobAliasCache), "PatchGeneration");
        long Hits() => PatchCounters.Snapshot().Single(r => r.Key.EndsWith("/CoopSyncFixes::NativeIdentity", StringComparison.Ordinal)).Hits;
        int Frame()
        {
            int sum = 0;
            for (int i = 0; i < n; i++) sum += TrackedMobAliasCache.Scan(incoming[i], list, ids, slots);
            return sum;
        }
        int expected = n * (n - 1) / 2;
        long Direct()
        {
            long start = Hits();
            TestContext.Equal(expected, Frame(), "direct scan");
            return Hits() - start;
        }
        // Direct lookup is not the cold certification or retry path of EnsureMobTracked.
        AccessTools.Field(generation, "s_unclaimed").SetValue(null, 0L);
        long direct = Direct();
        AccessTools.Field(generation, "s_unclaimed").SetValue(null, 1L);
        Console.WriteLine($"O01 certifiable direct scan calls={direct}");
        // Warm the complete loop through tiered promotion, not just the call counters.
        var warm = Stopwatch.StartNew();
        do { if (Frame() != expected) throw new Exception("warm scan"); } while (warm.ElapsedMilliseconds < 1500);
        long count = Hits();
        TestContext.Equal(expected, Frame(), "scan");
        count = Hits() - count;
        var batches = new double[11];
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int batch = 0; batch < batches.Length; batch++)
        {
            long start = Stopwatch.GetTimestamp();
            int actual = 0;
            for (int i = 0; i < 32; i++) actual += Frame();
            batches[batch] = (Stopwatch.GetTimestamp() - start) * (1e6 / Stopwatch.Frequency) / 32;
            if (actual != 32 * expected) throw new Exception("wrong index sum");
        }
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        Array.Sort(batches);
        Console.WriteLine(FormattableString.Invariant($"O01 n={n} calls/frame={count} us/frame median={batches[5]:F2} min={batches[0]:F2} max={batches[^1]:F2} allocated={bytes} B frames=352"));
        int levelReads = 0;
        s_onReplayLevel = _ => levelReads++;
        TestContext.True(!MobsSynchronization.AreLikelySameNativeMobProxy(list[0], incoming[1]), "unequal pointers");
        s_onReplayLevel = null;
        Console.WriteLine($"O01 standalone mismatch levelReads={levelReads}");

        int decisions = 0;
        void Cases()
        {
            foreach (var probe in incoming)
            {
                // Old comparator order, including ambiguity and the lowest positive owner.
                int winner = -1, lowest = int.MaxValue, unmapped = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    decisions++;
                    bool match = ReferenceEquals(item, probe) || (!item.destroyed && !probe.destroyed &&
                        item._level.HashlinkPointer == active.HashlinkPointer && probe._level.HashlinkPointer == active.HashlinkPointer &&
                        item.HashlinkPointer != IntPtr.Zero && item.HashlinkPointer == probe.HashlinkPointer);
                    TestContext.Equal(match, MobsSynchronization.AreLikelySameNativeMobProxy(item, probe), "pair decision");
                    if (!match) continue;
                    if (ids.TryGetValue(item, out var id) && id > 0)
                    {
                        if (id < lowest) { lowest = id; winner = i; }
                    }
                    else if (lowest == int.MaxValue) winner = ++unmapped == 1 ? i : -1;
                }
                slots.Clear();
                TestContext.Equal(winner, TrackedMobAliasCache.Scan(probe, list, ids, slots), "recorded selection");
                TestContext.True(winner < 0 ? slots.Count == 0 : slots.Count == 1 && slots[list[winner]] == winner, "canonical repair");
            }
        }
        Cases();
        list.Reverse();
        Cases();
        var copy = Proxy<Mob>(incoming[1].HashlinkPointer);
        list.Add(copy); ids[copy] = 1;
        var wrong = heap.Allocate(other);
        var dead = heap.Allocate(active);
        Marshal.WriteByte(dead, 1, 1);
        list.Add(Proxy<Mob>(wrong)); list.Add(Proxy<Mob>(dead));
        incoming[2] = Proxy<Mob>(wrong); incoming[3] = Proxy<Mob>(dead);
        Cases();
        ids.Clear();
        Cases();
        // A live getter installs a new policy. The very next slot must observe it.
        var late = new Harmony("TwinCells.B16.Offline.Late");
        s_foreignCalls = 0;
        s_onReplayLevel = _ =>
        {
            s_onReplayLevel = null;
            late.Patch(AccessTools.Method(typeof(MobsSynchronization), "AreLikelySameNativeMobProxy"), postfix: Patch(nameof(ForeignPostfix)));
        };
        ids[list[^1]] = 1;
        TestContext.Equal(list.Count - 1, TrackedMobAliasCache.Scan(incoming[^1], list, ids, slots), "policy changed inside first positive pair");
        TestContext.Equal(list.Count - 1, s_foreignCalls, "every following slot ran live");
        late.UnpatchSelf();
        ids.Clear();
        // Detach simulation. No VM read for a reference-equal detached wrapper.
        var zero = Proxy<Mob>(IntPtr.Zero);
        list.Clear(); list.Add(zero);
        TestContext.Equal(0, TrackedMobAliasCache.Scan(zero, list, ids, slots), "zero self");
        list.AddRange(incoming);
        // Zero and unknown addresses must reach the live comparator even on a dense scan.
        CheckZeroAndForeign(list, ids, slots, incoming, zero);
        TrackedMobAliasCache.Configure(null, null, string.Empty);
        var off = Hits();
        TestContext.Equal(0, TrackedMobAliasCache.Scan(incoming[0], list, ids, slots), "disabled shortcut");
        TestContext.Equal((long)list.Count, Hits() - off, "full live walk with the CSF contract disabled");
        Console.WriteLine($"O01 comparisons in reference set={decisions} zero/foreign/disabled controls passed");
        TestContext.Equal(0L, bytes, "steady scan allocation");
        TestContext.Equal((long)n, count, "one live predicate per actor");
        TestContext.Equal(0, levelReads, "mismatch reached level reads");
        TestContext.Equal((long)n, direct, "certifiable direct scan");
        return 0;
    }

    static void CheckZeroAndForeign(List<Mob> list, Dictionary<Mob, int> ids, Dictionary<Mob, int> slots,
        Mob[] incoming, Mob zero)
    {
        // Simulate native fields on the detached wrapper rather than reading a null VM address.
        var foreign = new Harmony("TwinCells.B16.Offline.Foreign");
        foreach (var item in list) State[item] = (false, list[1]._level);
        foreign.Patch(AccessTools.PropertyGetter(typeof(dc.Entity), "destroyed"), prefix: Patch(nameof(Destroyed)));
        foreign.Patch(AccessTools.PropertyGetter(typeof(dc.Entity), "_level"), prefix: Patch(nameof(Level)));
        TestContext.Equal(0, TrackedMobAliasCache.Scan(zero, list, ids, slots), "zero input");
        TestContext.Equal(1, TrackedMobAliasCache.Scan(incoming[0], list, ids, slots), "zero candidate");
        foreign.UnpatchSelf();
        list.RemoveAt(0);
        foreign.Patch(AccessTools.PropertyGetter(typeof(NetNode), "IsHost"), prefix: Patch(nameof(ThrowRole)));
        TestContext.Equal(0, TrackedMobAliasCache.Scan(incoming[0], list, ids, slots), "a failed optional role read still scans");
        foreign.UnpatchSelf();
        ids[list[^1]] = 1;
        s_foreignCalls = 0;
        foreign.Patch(AccessTools.Method(typeof(MobsSynchronization), "AreLikelySameNativeMobProxy"), postfix: Patch(nameof(ForeignPostfix)));
        TestContext.Equal(list.Count - 1, TrackedMobAliasCache.Scan(incoming[0], list, ids, slots), "foreign winner");
        TestContext.Equal(list.Count, s_foreignCalls, "live foreign comparator");
        foreign.UnpatchSelf();
    }
}
