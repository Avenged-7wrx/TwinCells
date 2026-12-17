// M2 B11 GC2: the GC root tail workload of fixtures/GcRootTail.cs (compiled together with it, one partial class) driven
// through DCCM's REAL native GC entry. Dedicated process (tests/offline/Test-GcRootTailNative.ps1).
// In the game libhl's gc_major, gc_mark and gc_allocator_after_mark are detoured to DCCM's [UnmanagedCallersOnly]
// ModCore.Native.Native.Hook_gc_major, Hook_gc_mark and Hook_gc_allocator_after_mark (their function pointers,
// MethodHandle.GetFunctionPointer). Here one HashLink collection is one call of Hook_gc_major's function pointer (a P/Invoke
// delegate): its HL_EV_BEGORE_GC broadcast reaches the real NativeEventReceiver (gcLock, GC.Collect(1)); its "original" is
// Hook_gc_mark's function pointer, whose original is Hook_gc_allocator_after_mark's: that one broadcasts HL_EV_GC_SEARCH_ROOT
// through the real EventSystem (DCCM's SearchRoots at -9999, then every other receiver in priority order), runs the managed-root
// scan it compiled in, then its original, which is the model's managed-root bookkeeping and sweep; Hook_gc_major's
// HL_EV_AFTER_GC runs CleanStrongRef and releases gcLock. Every DCCM method on that path is the pinned one, unchanged.
// Stand-ins beyond fixtures/GcRootTail.cs's (whose EventSystem.AddReceiver stand-in is off here, so receivers register for real):
//   * Native.CreateNative returns an uninitialised WindowsX64Native (Native.Current; no libhl is loaded);
//   * HashlinkNative.cached_hl_gc_get_page, the resolved libhl export the managed-root scan calls first for every reported
//     root, is a 3-byte machine-code stub `xor eax, eax; ret` (no HashLink page: the scan skips the root and touches nothing).
// Probes (DCCM event receivers of this fixture): at -10000 the scan starts (stale-Free bookkeeping); at -9999, registered after
// DCCM's receiver and so run right after SearchRoots, the leftover count and an allocation snapshot; at -9997, right after
// Twin Cells' receiver (-9998), the allocation snapshot first, then the result code from GcRootTail's public counters and the
// table check (a repaired leftover must be gone). A Harmony prefix on Native.GcScanManagedRef, attached after the native hooks
// first ran (as Twin Cells is installed after the game's first collections), counts the calls that still reach it.
#nullable disable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using ModCore.Events;
using ModCore.Events.Interfaces;

public static partial class GcRootTailFixture
{
    static Action entry;                               // Hook_gc_major's native entry, as libhl calls it
    static Action sweepOriginal;                       // kept alive: its function pointer is Hook_gc_allocator_after_mark's original
    static Type windows;
    static int lastFreed;
    static readonly List<object> probes = new();
    public static long NativeCollections, Sweeps, Searches, ScanCalls, LeftoversAfter, PostBad;
    public static long AllocBaseline, AllocNothingMax, AllocNothingNonzero, AllocNothingLastAt = -1, AllocFreedMax, AllocFreedCount, AllocFirstRepair = -1;
    static long allocBefore;
    static int roots0, count0;
    static bool tailBound, sawRepair;
    static Func<long> tailFreed, tailLeftAlone, tailFaults;
    static Func<int> tailLast;
    static long freed0, leftAlone0, faults0;

    [DllImport("kernel32", SetLastError = true)] static extern nint VirtualAlloc(nint address, nint size, uint type, uint protect);
    [DllImport("kernel32", SetLastError = true)] static extern bool VirtualProtect(nint address, nint size, uint protect, out uint old);

    static bool FakeCurrent(ref object __result) { __result = RuntimeHelpers.GetUninitializedObject(windows); return false; }
    static void CountScan() => ScanCalls++;

    static partial void NativeCollect(ref int freed, ref bool done)
    {
        if (entry == null) return;
        NativeCollections++;
        lastFreed = -1;
        entry();
        if (lastFreed < 0) throw new InvalidOperationException("Hook_gc_major returned without reaching gc_allocator_after_mark's original");
        freed = lastFreed;
        done = true;
    }

    // Hook_gc_allocator_after_mark's "original" (libhl's sweep): the model's managed-root bookkeeping and sweep
    static void SweepOriginal()
    {
        inScan = false;
        Sweeps++;
        lastFreed = Sweep(ScanRoots());
    }

    sealed class Probe : IEventReceiver, IOnNativeEvent
    {
        readonly int priority;
        readonly int kind;
        public Probe(int priority, int kind) { this.priority = priority; this.kind = kind; }
        int IEventReceiver.Priority => priority;
        public void OnNativeEvent(IOnNativeEvent.Event ev)
        {
            if (ev.EventId != IOnNativeEvent.EventId.HL_EV_GC_SEARCH_ROOT) return;
            if (kind == 0) { inScan = true; return; }
            if (kind == 1) { AfterSearch(); return; }
            AfterTail();
        }
    }

    // -9999, after SearchRoots
    static void AfterSearch()
    {
        Searches++;
        roots0 = (int)rootsCount.GetValue(null);
        count0 = (int)pageStart.GetValue(null) + (int)index.GetValue(null);
        if (count0 > roots0) Leftovers++;
        if (tailBound) { freed0 = tailFreed(); leftAlone0 = tailLeftAlone(); faults0 = tailFaults(); }
        allocBefore = GC.GetAllocatedBytesForCurrentThread();    // last: nothing of this probe is counted
    }

    // -9997, after Twin Cells' receiver
    static void AfterTail()
    {
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;   // first
        int code = 0;
        if (tailBound)
        {
            if (tailFaults() != faults0) code = -100;
            else if (tailFreed() != freed0) code = 1;
            else if (tailLeftAlone() != leftAlone0) code = tailLast();
            RepairCodes[code] = RepairCodes.TryGetValue(code, out var n) ? n + 1 : 1;
        }
        int roots = (int)rootsCount.GetValue(null);
        int count = (int)pageStart.GetValue(null) + (int)index.GetValue(null);
        if (count > roots) LeftoversAfter++;
        if (code == 1 && !(count0 == roots0 + 1 && count == roots && roots == roots0)) PostBad++;
        if (code == 0 && count != count0) PostBad++;
        if (code == 1)
        {
            if (!sawRepair) { sawRepair = true; AllocFirstRepair = allocated; }
            else { AllocFreedMax = Math.Max(AllocFreedMax, allocated); AllocFreedCount++; }
        }
        else if (allocated != 0) { AllocNothingMax = Math.Max(AllocNothingMax, allocated); AllocNothingNonzero++; AllocNothingLastAt = Searches; }
    }

    static Assembly LoadedAssembly(string name)
    {
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            if (a.GetName().Name == name) return a;
        throw new InvalidOperationException(name + " is not loaded");
    }

    // The stand-ins, the native wiring, the probes and `warm` collections on an empty table through the native entry (they
    // compile DCCM's [UnmanagedCallersOnly] hooks, as the game's first collections do before any mod starts). Returns a summary.
    public static string SetupNative(int warm)
    {
        nativeEvents = true;
        var harmony = new Harmony("tc.offline.gcroottail.native");
        var native = LoadedAssembly("ModCore.Native");
        var t = native.GetType("ModCore.Native.Native", true);
        windows = native.GetType("ModCore.Native.WindowsX64Native", true);
        harmony.Patch(t.GetMethod("CreateNative", Any), prefix: new HarmonyMethod(typeof(GcRootTailFixture), nameof(FakeCurrent)));
        Prepare(harmony);                                  // the heap stand-ins; DCCM's receiver registers for real
        // xor eax, eax; ret
        nint stub = VirtualAlloc(0, 4096, 0x3000, 0x04);
        if (stub == 0) throw new InvalidOperationException("VirtualAlloc failed " + Marshal.GetLastPInvokeError());
        Marshal.WriteByte(stub, 0, 0x31); Marshal.WriteByte(stub, 1, 0xC0); Marshal.WriteByte(stub, 2, 0xC3);
        if (!VirtualProtect(stub, 4096, 0x20, out _)) throw new InvalidOperationException("VirtualProtect failed " + Marshal.GetLastPInvokeError());
        var page = native.GetType("Hashlink.HashlinkNative", true).GetField("cached_hl_gc_get_page", Any) ?? throw new MissingFieldException("cached_hl_gc_get_page");
        page.SetValue(null, stub);
        nint Fp(string name) => t.GetMethod(name, Any)!.MethodHandle.GetFunctionPointer();
        sweepOriginal = SweepOriginal;
        t.GetField("orig_gc_allocator_after_mark", Any).SetValue(null, Marshal.GetFunctionPointerForDelegate(sweepOriginal));
        t.GetField("orig_gc_mark", Any).SetValue(null, Fp("Hook_gc_allocator_after_mark"));
        t.GetField("orig_gc_major", Any).SetValue(null, Fp("Hook_gc_mark"));
        entry = Marshal.GetDelegateForFunctionPointer<Action>(Fp("Hook_gc_major"));
        foreach (var (priority, kind) in new[] { (-10000, 0), (-9999, 1), (-9997, 2) })
        {
            var probe = new Probe(priority, kind);
            probes.Add(probe);
            EventSystem.AddReceiver(probe);
        }
        // the first collection compiles the hooks and the probes; the others measure what DCCM's own dispatch allocates between the
        // -9999 and -9997 probes (no Twin Cells receiver yet): the baseline of the allocation row
        for (int i = 0; i < warm; i++) { if (i == 1) AllocNothingMax = 0; Collect(null, false); }
        AllocBaseline = AllocNothingMax;
        var scan = t.GetMethod("GcScanManagedRef", Any, null, new[] { typeof(Span<IntPtr>) }, null) ?? throw new MissingMethodException("GcScanManagedRef");
        harmony.Patch(scan, prefix: new HarmonyMethod(typeof(GcRootTailFixture), nameof(CountScan)));
        return $"warm={warm} allocBaseline={AllocBaseline} sweeps={Sweeps} searches={Searches} rootsArray={((IntPtr[])rootsArray.GetValue(null)).Length}";
    }

    // after GcRootTail (either build) is in place: its public counters, read by the -9997 probe without allocating
    public static void BindTail(Type part)
    {
        tailFreed = Counter(part, "Freed");
        tailLeftAlone = Counter(part, "LeftAlone");
        tailFaults = Counter(part, "Faults");
        tailLast = part.GetProperty("LastLeftAlone", BindingFlags.Static | BindingFlags.Public).GetMethod.CreateDelegate<Func<int>>();
        _ = tailFreed(); _ = tailLeftAlone(); _ = tailFaults(); _ = tailLast();
        tailBound = true;
    }

    public static void ResetNative()
    {
        Collections = Leftovers = 0;
        RepairCodes.Clear();
        Searches = Sweeps = NativeCollections = LeftoversAfter = PostBad = 0;
        AllocNothingMax = AllocNothingNonzero = AllocFreedMax = AllocFreedCount = 0;
        AllocNothingLastAt = -1;
        AllocFirstRepair = -1;
        sawRepair = false;
    }

    public static string NativeLine() =>
        $"native={NativeCollections} sweeps={Sweeps} searches={Searches} scanPrefixCalls={ScanCalls} leftoversAfter={LeftoversAfter} postBad={PostBad} " +
        $"allocBaseline={AllocBaseline} allocFirstRepair={AllocFirstRepair} allocFreedMax={AllocFreedMax} allocFreedCount={AllocFreedCount} allocNothingMax={AllocNothingMax} allocNothingNonzero={AllocNothingNonzero} allocNothingLastAt={AllocNothingLastAt}";
}
