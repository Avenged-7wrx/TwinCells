// M2 B11 GC: offline reproduction of the use-after-free in DCCM's HashLink GC root table. Dedicated process
// (tests/offline/Test-GcRootTail.ps1). The REAL HashlinkObjManager of the pinned DCCM 35.13.5 HashlinkSharp.dll (207FC8DD)
// runs unchanged: GetHandle, AllocObjHandle, ObjHandle.Init and Free, NativeEventReceiver.SearchRoots and CleanStrongRef.
// Only HashLink is a stand-in (Harmony prefixes), at the six calls that would enter libhl or the event system:
//   * the class constructor's trap string (GCTrapObject, MarkStateful, hl_add_root) and its event receiver registration;
//   * HashlinkMarshal.EnsureThreadRegistered;
//   * HashlinkObjPtr.GetMemSize, i.e. hl_gc_get_memsize(p) (GetObjWrapperPtr makes the slot p + memsize - 8 of it).
// The heap stand-in is a MODEL of libhl's fixed-size pages, not libhl: 4 KB pages of one block size, hl_gc_get_memsize = the
// page's block size for any p inside the page's block range (no block-start or liveness check), -1 for a released page; a
// mark leaves every block not reached by the game or by a reported DCCM root free; a page without a live block is released
// at once (gc_flush_empty_pages) and a new page takes the lowest released address. Whether a Free() is stale does not depend
// on the model (its object was swept); where its write lands does. DCCM's
// allocation hook zeroes the last 8 bytes of every new object. One simulated HashLink collection is what DCCM's hooks do in
// gc_major: GC.Collect(1, Optimized, true) (HL_EV_BEGORE_GC), SearchRoots (HL_EV_GC_SEARCH_ROOT), [the repair under test,
// where Twin Cells' receiver runs, right after DCCM's in the same HL_EV_GC_SEARCH_ROOT broadcast], the managed-root scan (roots
// HashLink did not reach become 0 and are kept alive), CleanStrongRef (HL_EV_AFTER_GC), sweep. M2 B11 GC2: Green sends the
// receiver GcRootTail.Install registered the two events it handles (ViaReceiver); fixtures/GcRootTailNative.cs (the same class,
// Test-GcRootTailNative.ps1) runs the same workload through DCCM's real native GC entry instead (NativeCollect).
// A Free() is stale when the HashLink object its slot was created for is gone: the block was swept (free, reused by another
// object, or its page released or re-laid out). Such a Free reads libhl's page table for freed memory and writes 8 zero
// bytes at p + memsize - 8, which in the real process lands in a free block, in another object, or past the page.
#nullable disable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Hashlink.Marshaling.ObjHandle;
using Hashlink.Proxy;
using ModCore.Events.Interfaces;

public static partial class GcRootTailFixture
{
    const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    const int PageSize = 4096, PageCount = 2048;
    static readonly int[] Sizes = { 32, 48, 64, 96, 128 };

    // ---------------------------------------------------------------- the HashLink heap stand-in
    static nint arena, sink;
    static nint fakeType;
    static readonly int[] pageBlock = new int[PageCount];      // block size of a mapped page; 0 = released
    static readonly int[] pageUsed = new int[PageCount];
    static readonly bool[][] blockLive = new bool[PageCount][];
    static readonly int[][] blockEpoch = new int[PageCount][];
    static int epochs;

    static int Blocks(int size) => PageSize / size;
    static int PageOf(nint p) => p < arena || p >= arena + (nint)PageSize * PageCount ? -1 : (int)((p - arena) / PageSize);
    static nint PageBase(int page) => arena + (nint)page * PageSize;

    static nint Alloc(int size)
    {
        int page = -1;
        for (int i = 0; i < PageCount && page < 0; i++)
            if (pageBlock[i] == size && pageUsed[i] < Blocks(size)) page = i;
        if (page < 0)
        {
            for (int i = 0; i < PageCount && page < 0; i++)
                if (pageBlock[i] == 0) page = i;
            if (page < 0) throw new InvalidOperationException("heap stand-in is full");
            for (int z = 0; z < PageSize; z += 8) Marshal.WriteInt64(PageBase(page) + z, 0);   // a fresh VirtualAlloc page is zeroed
            pageBlock[page] = size;
            pageUsed[page] = 0;
            blockLive[page] = new bool[Blocks(size)];
            blockEpoch[page] = new int[Blocks(size)];
        }
        int b = Array.IndexOf(blockLive[page], false);
        blockLive[page][b] = true;
        blockEpoch[page][b] = ++epochs;
        pageUsed[page]++;
        nint p = PageBase(page) + (nint)b * size;
        Marshal.WriteIntPtr(p, fakeType);        // hl_type* of an HOBJ
        Marshal.WriteInt32(p + 8, epochs);
        Marshal.WriteIntPtr(p + size - 8, 0);    // DCCM's gc_allocator_alloc hook: the hidden wrapper slot starts at 0
        return p;
    }

    // libhl hl_gc_get_memsize on a fixed-size page
    static int MemSize(nint p)
    {
        int page = PageOf(p);
        if (page < 0 || pageBlock[page] == 0) return -1;
        int size = pageBlock[page];
        return p - PageBase(page) < (nint)Blocks(size) * size ? size : -1;
    }

    // ---------------------------------------------------------------- counters
    public static long Frees, FreesInScan, UnknownFrees, StaleFrees, StaleReleased, StaleFreeBlock, StaleReused, StaleRelaid;
    public static long WrapperWrites, InteriorWrites, CrossPageFaults, CrossPageWrites;
    public static long Collections, Leftovers, LostLinks, Duplicates, Wraps;
    static readonly Dictionary<int, long> RepairCodes = new();
    static bool inScan;
    // the slot incarnation (its weak GCHandle value) -> the object it was created for
    static readonly Dictionary<nint, (nint Ptr, int Size, int Epoch)> created = new();

    // ---------------------------------------------------------------- stand-ins at the libhl boundary (Harmony prefixes)
    static bool Skip() => false;
    static bool NotRegistered(ref bool __result) { __result = false; return false; }

    // HashlinkObjPtr.GetMemSize (hl_gc_get_memsize), which GetObjWrapperPtr turns into the slot p + memsize - 8. The slot of a
    // block start is the object's real last word (live or free). A slot that would cross the end of the page or land inside
    // the next block is counted and then suppressed (-1: no write), so the stand-in heap stays intact.
    static bool MemSizeOf(ref HashlinkObjPtr __instance, ref int __result)
    {
        nint p = __instance.Pointer;
        int size = MemSize(p);
        __result = size;
        if (size <= 0) return false;
        int page = PageOf(p);
        nint off = p - PageBase(page);
        if (inScan) WrapperWrites++;
        if (p + size > PageBase(page) + PageSize)
        {
            // the slot crosses the end of the page: in libhl the next region may be unmapped (an access violation)
            if (page + 1 >= PageCount || pageBlock[page + 1] == 0) CrossPageFaults++; else CrossPageWrites++;
            __result = -1;
        }
        else if (off % size != 0)
        {
            InteriorWrites++;                   // p + memsize - 8 is inside the next block (another object or free memory)
            __result = -1;
        }
        return false;
    }
    static void BeforeFree(nint ___hlPtr, GCHandle ___weakRef)
    {
        Frees++;
        if (inScan) FreesInScan++;
        nint gch = ___weakRef.IsAllocated ? GCHandle.ToIntPtr(___weakRef) : 0;
        if (gch == 0 || !created.TryGetValue(gch, out var c) || c.Ptr != ___hlPtr) { UnknownFrees++; return; }
        int page = PageOf(___hlPtr);
        if (page < 0 || pageBlock[page] == 0) { StaleFrees++; StaleReleased++; return; }
        if (pageBlock[page] != c.Size) { StaleFrees++; StaleRelaid++; return; }
        int b = (int)((___hlPtr - PageBase(page)) / c.Size);
        if (!blockLive[page][b]) { StaleFrees++; StaleFreeBlock++; return; }
        if (blockEpoch[page][b] != c.Epoch) { StaleFrees++; StaleReused++; }
    }

    // ---------------------------------------------------------------- the real DCCM members
    delegate void RootsSearch(ref IOnNativeEvent.Event_gc_roots data);
    static Func<nint, HashlinkObjHandle> getHandle;
    static RootsSearch search;
    static MethodInfo searchRoots, cleanStrongRef;
    static FieldInfo rootsArray, rootsCount, pageStart, index;
    // the event SearchRoots fills, pinned: rootsData is the Event_gc_roots* a receiver gets (HL_EV_GC_SEARCH_ROOT's Data)
    static readonly IOnNativeEvent.Event_gc_roots[] rootsEvent = new IOnNativeEvent.Event_gc_roots[1];
    static nint rootsData;
    static bool prepared, nativeEvents;

    static void Prepare(Harmony harmony)
    {
        if (prepared) return;
        prepared = true;
        var sharp = typeof(HashlinkObjHandle).Assembly;
        var manager = sharp.GetType("Hashlink.Marshaling.ObjHandle.HashlinkObjManager", true);
        var receiver = manager.GetNestedType("NativeEventReceiver", BindingFlags.NonPublic);
        var slot = manager.GetNestedType("ObjHandle", BindingFlags.NonPublic);
        Assembly Loaded(string name)
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                if (a.GetName().Name == name) return a;
            throw new InvalidOperationException(name + " is not loaded");
        }
        var native = Loaded("ModCore.Native");
        var common = Loaded("ModCore.Common");
        var skip = new HarmonyMethod(typeof(GcRootTailFixture), nameof(Skip));
        void Patch(MethodBase target, string prefix)
        {
            try { harmony.Patch(target ?? throw new MissingMethodException(prefix), prefix: new HarmonyMethod(typeof(GcRootTailFixture), prefix)); }
            catch (Exception e) { throw new InvalidOperationException("stand-in " + prefix + " on " + target?.DeclaringType + "::" + target?.Name + ": " + e.Message, e); }
        }
        Patch(manager.GetNestedType("GCTrapObject", BindingFlags.NonPublic).GetConstructor(Any, null, Type.EmptyTypes, null), nameof(Skip));
        Patch(sharp.GetType("Hashlink.Proxy.HashlinkObj", true).GetMethod("MarkStateful", Any), nameof(Skip));
        Patch(native.GetType("Hashlink.HashlinkNative", true).GetMethod("hl_add_root", Any), nameof(Skip));
        if (!nativeEvents) Patch(common.GetType("ModCore.Events.EventSystem", true).GetMethod("AddReceiver", Any), nameof(Skip));
        Patch(sharp.GetType("Hashlink.Marshaling.HashlinkMarshal", true).GetMethod("EnsureThreadRegistered", Any), nameof(NotRegistered));
        Patch(typeof(HashlinkObjPtr).GetMethod("GetMemSize", Any), nameof(MemSizeOf));
        Patch(slot.GetMethod("Free", Any), nameof(BeforeFree));
        RuntimeHelpers.RunClassConstructor(manager.TypeHandle);
        RuntimeHelpers.RunClassConstructor(receiver.TypeHandle);
        getHandle = manager.GetMethod("GetHandle", Any).CreateDelegate<Func<nint, HashlinkObjHandle>>();
        searchRoots = receiver.GetMethod("SearchRoots", Any);
        search = searchRoots.CreateDelegate<RootsSearch>();
        cleanStrongRef = receiver.GetMethod("CleanStrongRef", Any);
        rootsData = GCHandle.Alloc(rootsEvent, GCHandleType.Pinned).AddrOfPinnedObject();
        rootsArray = receiver.GetField("rootsArray", Any);
        rootsCount = receiver.GetField("rootsCount", Any);
        pageStart = manager.GetField("currentPageStartIndex", Any);
        index = manager.GetField("currentIndex", Any);
        var kind = native.GetType("Hashlink.TypeKind", true);
        fakeType = Marshal.AllocHGlobal(64);
        for (int z = 0; z < 64; z += 8) Marshal.WriteInt64(fakeType + z, 0);
        Marshal.WriteInt32(fakeType, Convert.ToInt32(Enum.Parse(kind, "HOBJ")));
        arena = Marshal.AllocHGlobal(PageSize * PageCount);
        sink = Marshal.AllocHGlobal(16);
    }

    // ---------------------------------------------------------------- the game and the mod
    static readonly HashSet<nint> gameRoots = new();
    static readonly Dictionary<nint, HashlinkObjHandle> cache = new();     // the mod's long-lived proxies (mob tables, level refs)

    static HashlinkObjHandle Wrap(nint p)
    {
        Wraps++;
        var h = getHandle(p);
        int size = MemSize(p);
        nint gch = Marshal.ReadIntPtr(p + size - 8);
        if (h != null && gch != 0 && GCHandle.FromIntPtr(gch).Target == h)
        {
            int page = PageOf(p);
            created[gch] = (p, size, blockEpoch[page][(int)((p - PageBase(page)) / size)]);
        }
        return h;
    }

    // A temporary proxy: the mod reads a field through it and drops it (no reference survives the call).
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Touch(nint p)
    {
        var h = Wrap(p);
        if (cache.TryGetValue(p, out var held) && !ReferenceEquals(held, h)) Duplicates++;
    }

    // fixtures/GcRootTailNative.cs: one collection through DCCM's native Hook_gc_major (done = true), else the model below
    static partial void NativeCollect(ref int freed, ref bool done);

    // HL_EV_BEGORE_GC of the receiver under test (ViaReceiver); DCCM's own part of that event is the GC.Collect(1) below
    static Action BeforeGc;

    static int Collect(Func<int> repair, bool forced)
    {
        Collections++;
        if (forced) GC.Collect(2, GCCollectionMode.Forced, true);
        bool done = false;
        int nativeFreed = 0;
        NativeCollect(ref nativeFreed, ref done);
        if (done) return nativeFreed;
        GC.Collect(1, GCCollectionMode.Optimized, true);                     // HL_EV_BEGORE_GC
        BeforeGc?.Invoke();
        rootsEvent[0] = default;
        inScan = true;
        search(ref rootsEvent[0]);                                          // HL_EV_GC_SEARCH_ROOT
        int roots = (int)rootsCount.GetValue(null);
        int count = (int)pageStart.GetValue(null) + (int)index.GetValue(null);
        if (count > roots) Leftovers++;
        if (repair != null)
        {
            int code = repair();
            RepairCodes[code] = RepairCodes.TryGetValue(code, out var n) ? n + 1 : 1;
        }
        inScan = false;
        var marked = ScanRoots();
        cleanStrongRef.Invoke(null, null);                                  // HL_EV_AFTER_GC
        return Sweep(marked);
    }

    // the managed-root scan: a reported root keeps its object; roots HashLink did not reach become 0 (alive through .NET only)
    static HashSet<nint> ScanRoots()
    {
        int roots = (int)rootsCount.GetValue(null);
        var reported = (IntPtr[])rootsArray.GetValue(null);
        var marked = new HashSet<nint>(gameRoots);
        for (int i = 0; i < roots; i++)
        {
            nint p = reported[i];
            if (p == 0) continue;
            if (!gameRoots.Contains(p)) reported[i] = 0;
            marked.Add(p);
        }
        return marked;
    }

    // sweep, then gc_flush_empty_pages
    static int Sweep(HashSet<nint> marked)
    {
        int freed = 0;
        for (int page = 0; page < PageCount; page++)
        {
            int size = pageBlock[page];
            if (size == 0) continue;
            for (int b = 0; b < blockLive[page].Length; b++)
            {
                if (!blockLive[page][b] || marked.Contains(PageBase(page) + (nint)b * size)) continue;
                blockLive[page][b] = false;
                pageUsed[page]--;
                freed++;
            }
            if (pageUsed[page] == 0) { pageBlock[page] = 0; blockLive[page] = null; blockEpoch[page] = null; }
        }
        return freed;
    }

    static void CheckLinks()
    {
        foreach (var kv in cache)
        {
            nint gch = Marshal.ReadIntPtr(kv.Key + MemSize(kv.Key) - 8);
            if (gch == 0 || !ReferenceEquals(GCHandle.FromIntPtr(gch).Target, kv.Value)) LostLinks++;
        }
    }

    // Let CleanStrongRef release DCCM's initial strong reference, then drop the local proxy.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void PrimeWrapper(nint p, Func<int> repair)
    {
        var proxy = Wrap(p);
        Collect(repair, true);
        GC.KeepAlive(proxy);
    }

    internal static Func<long> Counter(Type part, string name) => part.GetProperty(name, BindingFlags.Static | BindingFlags.Public).GetMethod.CreateDelegate<Func<long>>();

    // M2 B11 GC2: the repair as production runs it, through the receiver GcRootTail.Install registered (its private static
    // Active; the model skips EventSystem.AddReceiver): HL_EV_BEGORE_GC once per collection (BeforeGc) and HL_EV_GC_SEARCH_ROOT
    // with the Event_gc_roots SearchRoots just filled. The result code is read back from the part's public counters.
    public static Func<int> ViaReceiver(Type part)
    {
        var receiver = part.GetField("Active", Any)?.GetValue(null) as IOnNativeEvent ?? throw new InvalidOperationException("GcRootTail registered no receiver");
        Func<long> freed = Counter(part, "Freed"), leftAlone = Counter(part, "LeftAlone"), faults = Counter(part, "Faults");
        var last = part.GetProperty("LastLeftAlone", BindingFlags.Static | BindingFlags.Public).GetMethod.CreateDelegate<Func<int>>();
        BeforeGc = () => receiver.OnNativeEvent(new IOnNativeEvent.Event(IOnNativeEvent.EventId.HL_EV_BEGORE_GC, 0));
        return () =>
        {
            long f = freed(), l = leftAlone(), x = faults();
            receiver.OnNativeEvent(new IOnNativeEvent.Event(IOnNativeEvent.EventId.HL_EV_GC_SEARCH_ROOT, rootsData));
            if (faults() != x) return -100;
            if (freed() != f) return 1;
            return leftAlone() != l ? last() : 0;
        };
    }

    // Run after the workload has drained the table. Keep the HL object alive through the game,
    // but let its temporary .NET proxy die. Observe the word before sweep, in this repair only.
    public static bool CheckLiveWrapper(Func<int> repair)
    {
        int size = Sizes[0];
        nint p = Alloc(size);
        gameRoots.Add(p);
        PrimeWrapper(p, repair);
        nint word = p + size - 8;
        bool cleared = false;
        Collect(() =>
        {
            long before = Frees;
            bool linked = Marshal.ReadIntPtr(word) != 0;
            int code = repair();
            cleared = linked && code == 1 && Frees == before + 1 && Marshal.ReadIntPtr(word) == 0;
            Console.WriteLine($"live wrapper: linked={linked} code={code} frees={Frees - before} zero={Marshal.ReadIntPtr(word) == 0}");
            return code;
        }, true);
        gameRoots.Remove(p);
        return cleared;
    }

    // A level: load (the game allocates its objects, the mod keeps proxies for some), frames (temporary objects and
    // temporary proxies, a HashLink collection every third frame), teardown (the game and the mod drop the level at once).
    // the stand-ins and the real DCCM members (Run calls it too; once per process)
    public static void Setup() => Prepare(new Harmony("tc.offline.gcroottail"));

    public static string Run(string mode, int seed, int levels, Func<int> repair, int loadThreads)
    {
        Setup();
        using var stop = new CancellationTokenSource();
        var load = new List<Thread>();
        for (int t = 0; t < loadThreads; t++)
        {
            var th = new Thread(() => { long x = 0; while (!stop.IsCancellationRequested) { x++; if ((x & 0xFFFFF) == 0) { var a = new byte[64]; GC.KeepAlive(a); } } }) { IsBackground = true };
            th.Start();
            load.Add(th);
        }
        var rng = new Random(seed);
        var level = new List<nint>();
        try
        {
            for (int l = 0; l < levels; l++)
            {
                int main = Sizes[l % Sizes.Length], other = Sizes[(l * 3 + 1) % Sizes.Length];
                int objects = 300 + rng.Next(500);
                for (int i = 0; i < objects; i++)
                {
                    nint p = Alloc(rng.Next(3) == 0 ? other : main);
                    level.Add(p);
                    gameRoots.Add(p);
                    if (rng.Next(2) == 0) cache[p] = Wrap(p);
                }
                for (int frame = 0; frame < 60; frame++)
                {
                    var temps = new List<nint>();
                    for (int i = 0; i < 24; i++)
                    {
                        nint p = Alloc(Sizes[rng.Next(Sizes.Length)]);
                        temps.Add(p);
                        gameRoots.Add(p);
                        if (rng.Next(2) == 0) Touch(p);
                    }
                    for (int i = 0; i < 16; i++) Touch(level[rng.Next(level.Count)]);
                    foreach (var p in temps) gameRoots.Remove(p);
                    if (frame % 3 == 2) { Collect(repair, frame % 6 == 5); CheckLinks(); }
                }
                foreach (var p in level) gameRoots.Remove(p);
                level.Clear();
                cache.Clear();
                Collect(repair, true);
                Collect(repair, false);
            }
            Collect(repair, true);
            Collect(repair, true);
        }
        finally
        {
            stop.Cancel();
            foreach (var th in load) th.Join();
        }
        var codes = new List<string>();
        foreach (var kv in RepairCodes) codes.Add(kv.Key + ":" + kv.Value);
        codes.Sort(StringComparer.Ordinal);
        return $"mode={mode} seed={seed} levels={levels} load={loadThreads} collections={Collections} wraps={Wraps} leftovers={Leftovers} " +
               $"repair=[{string.Join(",", codes)}] frees={Frees} freesInScan={FreesInScan} unknownFrees={UnknownFrees} staleFrees={StaleFrees} " +
               $"(released={StaleReleased} relaid={StaleRelaid} freeBlock={StaleFreeBlock} reused={StaleReused}) " +
               $"slotWritesInScan={WrapperWrites} interiorWrites={InteriorWrites} crossPageFaults={CrossPageFaults} crossPageWrites={CrossPageWrites} " +
               $"lostLinks={LostLinks} duplicates={Duplicates}";
    }
}
