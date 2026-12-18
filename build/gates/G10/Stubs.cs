// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Gate G10 (build/gates/G10/Invoke-ModuleHarness.ps1): the stub modules and stand-in targets. One stub module per module
// table row (the row's real id, part name, version and events, ModuleRow.WithCreate), each with its own Harmony owner
// "twincells.g10.rNN", its own stand-in target Targets.TNN and its own counted prefix Patches.PNN (the counter call the
// parts pass inserts in a real part is written by hand here: PatchCounters.Hit(NN)). A scenario changes single rows through
// a RowPlan (throw at a given point, extra installs, a custom Create). Real HarmonyX 2.16.1 of the build's RefDir patches
// the stand-ins; stand-in events replace the game's native hook events.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.G10
{
    /// <summary>The stand-in targets (never inlined, so Harmony's detours apply).</summary>
    public static class Targets
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T01(int x) => x + 1;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T02(int x) => x + 2;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T03(int x) => x + 3;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T04(int x) => x + 4;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T05(int x) => x + 5;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T06(int x) => x + 6;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T07(int x) => x + 7;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T08(int x) => x + 8;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T09(int x) => x + 9;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T10(int x) => x + 10;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T11(int x) => x + 11;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T12(int x) => x + 12;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T13(int x) => x + 13;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T14(int x) => x + 14;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T15(int x) => x + 15;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T16(int x) => x + 16;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T17(int x) => x + 17;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T18(int x) => x + 18;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T19(int x) => x + 19;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T20(int x) => x + 20;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T21(int x) => x + 21;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T22(int x) => x + 22;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T23(int x) => x + 23;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T24(int x) => x + 24;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T25(int x) => x + 25;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T26(int x) => x + 26;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T27(int x) => x + 27;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T28(int x) => x + 28;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T29(int x) => x + 29;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T30(int x) => x + 30;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int T31(int x) => x + 31;

        // the game-init install of the game-init row, and extra targets of single scenarios
        [MethodImpl(MethodImplOptions.NoInlining)] public static int G16(int x) => x - 16;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int X1(int x) => x * 2;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int X2(int x) => x * 3;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int X3(int x) => x * 4;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int Direct(int x) => x * 5;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int Late(int x) => x * 6;

        // two literal 7s: the stand-in transpiler A counts them (D-M1-22 scenarios)
        [MethodImpl(MethodImplOptions.NoInlining)] public static int Tr(int x) { return x * 7 + 7; }

        // M1 B7a (gap G3-P-4): three literal 7s: the second target of the stand-in transpiler D (one method, a row per target)
        [MethodImpl(MethodImplOptions.NoInlining)] public static int Tr2(int x) { return x * 7 + 7 - (x & 7); }

        // a multi-target patch method's two targets (D-M1-03 per-target sub-slots)
        [MethodImpl(MethodImplOptions.NoInlining)] public static int MultiA(int x) => x + 100;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int MultiB(int x) => x + 200;

        // counter transparency: a result and a skip decision
        [MethodImpl(MethodImplOptions.NoInlining)] public static int Value(int x) => x * 10;
        [MethodImpl(MethodImplOptions.NoInlining)] public static int Skipped(int x) => x * 11;

        public static MethodBase Of(int row) => typeof(Targets).GetMethod("T" + row.ToString("D2"), BindingFlags.Public | BindingFlags.Static)!;

        public static MethodBase Named(string name) => typeof(Targets).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;
    }

    /// <summary>The stand-in patch methods (the counter call a real part gets from the parts pass is written here).</summary>
    public static class Patches
    {
        public static void P01() { PatchCounters.Hit(1); World.Hit(1); }
        public static void P02() { PatchCounters.Hit(2); World.Hit(2); }
        public static void P03() { PatchCounters.Hit(3); World.Hit(3); }
        public static void P04() { PatchCounters.Hit(4); World.Hit(4); }
        public static void P05() { PatchCounters.Hit(5); World.Hit(5); }
        public static void P06() { PatchCounters.Hit(6); World.Hit(6); }
        public static void P07() { PatchCounters.Hit(7); World.Hit(7); }
        public static void P08() { PatchCounters.Hit(8); World.Hit(8); }
        public static void P09() { PatchCounters.Hit(9); World.Hit(9); }
        public static void P10() { PatchCounters.Hit(10); World.Hit(10); }
        public static void P11() { PatchCounters.Hit(11); World.Hit(11); }
        public static void P12() { PatchCounters.Hit(12); World.Hit(12); }
        public static void P13() { PatchCounters.Hit(13); World.Hit(13); }
        public static void P14() { PatchCounters.Hit(14); World.Hit(14); }
        public static void P15() { PatchCounters.Hit(15); World.Hit(15); }
        public static void P16() { PatchCounters.Hit(16); World.Hit(16); }
        public static void P17() { PatchCounters.Hit(17); World.Hit(17); }
        public static void P18() { PatchCounters.Hit(18); World.Hit(18); }
        public static void P19() { PatchCounters.Hit(19); World.Hit(19); }
        public static void P20() { PatchCounters.Hit(20); World.Hit(20); }
        public static void P21() { PatchCounters.Hit(21); World.Hit(21); }
        public static void P22() { PatchCounters.Hit(22); World.Hit(22); }
        public static void P23() { PatchCounters.Hit(23); World.Hit(23); }
        public static void P24() { PatchCounters.Hit(24); World.Hit(24); }
        public static void P25() { PatchCounters.Hit(25); World.Hit(25); }
        public static void P26() { PatchCounters.Hit(26); World.Hit(26); }
        public static void P27() { PatchCounters.Hit(27); World.Hit(27); }
        public static void P28() { PatchCounters.Hit(28); World.Hit(28); }
        public static void P29() { PatchCounters.Hit(29); World.Hit(29); }
        public static void P30() { PatchCounters.Hit(30); World.Hit(30); }
        public static void P31() { PatchCounters.Hit(31); World.Hit(31); }

        public static void Q16() { World.GameInitHits++; }

        public static void PX() { World.ExtraHits++; }

        public static void PDirect() { World.ExtraHits++; }

        public static void PLate() { World.ExtraHits++; }

        // two modules' prefixes on one shared target (M1 B3 fixes round 2, unpatch-own-owner-shared-target)
        public static void PA() { World.ExtraHits++; }

        public static void PB() { World.ExtraHits += 10; }

        // counter transparency (slot 32 / 33 in the transparency layout)
        public static void CountedPost(ref int __result) { PatchCounters.Hit(32); _ = __result; }

        public static bool CountedSkip(ref int __result) { PatchCounters.Hit(33); __result = -1; return false; }

        // a multi-target patch method (slot 31 of the per-target layout): Harmony passes __originalMethod
        public static void Multi(MethodBase __originalMethod = null!) { PatchCounters.Hit(32, __originalMethod); }



        public static HarmonyMethod Of(int row) => HookHub.Prefix(typeof(Patches), "P" + row.ToString("D2"));
    }

    /// <summary>Stand-in transpilers (D-M1-22): A counts the literal 7s and reports them; B inserts one more 7 (so A's count
    /// changes when B's transpiler runs first); C reports one and changes nothing; N never reports.</summary>
    public static class Transpilers
    {
        public static int SlotA = 1, SlotB = 2, SlotC = 3;

        public static IEnumerable<CodeInstruction> A(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            HookHub.Matched(SlotA, list.Count(i => i.opcode == OpCodes.Ldc_I4_7));
            return list;
        }

        public static IEnumerable<CodeInstruction> B(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            int at = list.FindIndex(i => i.opcode == OpCodes.Ret);
            list.Insert(at, new CodeInstruction(OpCodes.Pop));
            list.Insert(at, new CodeInstruction(OpCodes.Ldc_I4_7));
            HookHub.Matched(SlotB, 1);
            return list;
        }

        public static IEnumerable<CodeInstruction> C(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            HookHub.Matched(SlotC, 1);
            return list;
        }

        public static IEnumerable<CodeInstruction> N(IEnumerable<CodeInstruction> instructions) => instructions.ToList();

        // M1 B7a (gap G3-P-4): one transpiler installed on two targets with a build/transpilers.tsv row each (part 23's
        // DownedLevelTestTranspiler): it reports the literal 7s of the method Harmony rebuilds together with that method, the
        // form the parts pass writes (Matched(first slot, n, __originalMethod)); HookHub judges the report against the row of
        // that target
        public static int SlotD = 1;

        public static IEnumerable<CodeInstruction> D(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var list = instructions.ToList();
            HookHub.Matched(SlotD, list.Count(i => i.opcode == OpCodes.Ldc_I4_7), __originalMethod);
            return list;
        }
    }

    /// <summary>Stand-in native events (the game's Hook_* events in a real part).</summary>
    public static class Events
    {
        private static Action? s_draw;
        private static Action? s_sticky;

        public static event Action Draw
        {
            add => s_draw += value;
            remove => s_draw -= value;
        }

        /// <summary>An event whose remove throws: the rollback step that fails.</summary>
        public static event Action Sticky
        {
            add => s_sticky += value;
            remove => throw new InvalidOperationException("remove refused by the stand-in");
        }

        public static int DrawSubscribers => s_draw?.GetInvocationList().Length ?? 0;

        public static int StickySubscribers => s_sticky?.GetInvocationList().Length ?? 0;

        public static void RaiseDraw() => s_draw?.Invoke();

        public static void Reset()
        {
            s_draw = null;
            s_sticky = null;
        }

        public static EventInfo DrawEvent => HookHub.Event(typeof(Events), nameof(Draw));

        public static EventInfo StickyEvent => HookHub.Event(typeof(Events), nameof(Sticky));
    }

    /// <summary>Native handlers (named methods, so the journal keys are stable).</summary>
    public static class Handlers
    {
        public static void OnDraw() { World.ExtraHits++; }

        public static void OnSticky() { }
    }

    /// <summary>How a scenario changes one row.</summary>
    public sealed class RowPlan
    {
        /// <summary>Runs at the start of Initialize (before the default patch).</summary>
        public Action<StubEntry>? BeforeInit;

        /// <summary>Runs after the default patch in Initialize.</summary>
        public Action<StubEntry>? AfterInit;

        /// <summary>Runs in OnFrameUpdate after the call is counted.</summary>
        public Action<StubEntry, int>? Frame;

        /// <summary>Runs in OnGameInit after the default game-init patch.</summary>
        public Action<StubEntry>? GameInit;

        /// <summary>No default patch in Initialize.</summary>
        public bool NoDefaultPatch;

        /// <summary>Replaces the whole Create of the row.</summary>
        public Func<ModuleContext, ModuleInstance>? Create;

        /// <summary>Called by IRollbackAware.AfterRollback (the default stub implements it).</summary>
        public Action<StubEntry>? AfterRollback;
    }

    /// <summary>The state one scenario sees; reset before every scenario.</summary>
    public static class World
    {
        public static readonly int[] Hits = new int[ModuleTable.Count + 1];
        public static int GameInitHits;
        public static int ExtraHits;
        public static readonly List<int> CreateOrder = new List<int>();
        public static readonly List<int> InitOrder = new List<int>();
        public static readonly List<int> FrameOrder = new List<int>();
        public static readonly List<int> GameInitOrder = new List<int>();
        public static readonly List<int> AfterRollbackOrder = new List<int>();
        public static readonly StubEntry?[] Entries = new StubEntry?[ModuleTable.Count + 1];
        public static readonly Dictionary<int, RowPlan> Plans = new Dictionary<int, RowPlan>();
        public static readonly Dictionary<string, object> Bag = new Dictionary<string, object>(StringComparer.Ordinal);
        public static int Frame;
        /// <summary>M1 B6a (gap G5-B6-1): the breadcrumb step that was current when a stub's counted patch ran (row, step, seq),
        /// so a scenario can check the order in which the patches ran instead of the owners' names.</summary>
        public static readonly List<string> HitSteps = new List<string>();

        public static void Hit(int row)
        {
            Hits[row]++;
            var s = TwinCells.Diagnostics.LastStep.Current;
            HitSteps.Add(row.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + (s.IsEmpty ? "-" : s.Step + ":" + s.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        public static string OwnerOf(int row) => "twincells.g10.r" + row.ToString("D2");

        public static RowPlan? Plan(int row) => Plans.TryGetValue(row, out var p) ? p : null;

        public static RowPlan PlanFor(int row)
        {
            if (!Plans.TryGetValue(row, out var p))
                Plans[row] = p = new RowPlan();
            return p;
        }

        public static void Reset()
        {
            Array.Clear(Hits, 0, Hits.Length);
            GameInitHits = 0;
            ExtraHits = 0;
            CreateOrder.Clear();
            InitOrder.Clear();
            FrameOrder.Clear();
            GameInitOrder.Clear();
            AfterRollbackOrder.Clear();
            Array.Clear(Entries, 0, Entries.Length);
            Plans.Clear();
            Bag.Clear();
            Frame = 0;
            HitSteps.Clear();
            Events.Reset();
        }

        /// <summary>Every Harmony owner a scenario may use (cleaned up after each scenario).</summary>
        public static IEnumerable<string> AllOwners()
        {
            for (int r = 1; r <= ModuleTable.Count; r++)
                yield return OwnerOf(r);
            yield return "twincells.g10.direct";
            yield return Scenarios.WorkerParentOwner;
        }
    }

    /// <summary>The default stub module: one counted prefix on its own target; frame and game-init calls per its row's
    /// events; IRollbackAware.</summary>
    public sealed class StubEntry : IRollbackAware
    {
        public StubEntry(ModuleContext ctx)
        {
            Ctx = ctx;
            Row = (int)ctx.Id;
            Harmony = new Harmony(World.OwnerOf(Row));
        }

        public ModuleContext Ctx { get; }

        public int Row { get; }

        public Harmony Harmony { get; }

        public int FrameCalls { get; private set; }

        public double LastDt { get; private set; }

        /// <summary>A FaultGate the scenario asked the stub to construct during Initialize (module scope).</summary>
        public FaultGate? Gate { get; set; }

        public void Initialize()
        {
            World.InitOrder.Add(Row);
            var plan = World.Plan(Row);
            plan?.BeforeInit?.Invoke(this);
            if (plan == null || !plan.NoDefaultPatch)
                HookHub.Patch(Ctx.Id, Harmony, Targets.Of(Row), prefix: Patches.Of(Row));
            plan?.AfterInit?.Invoke(this);
        }

        public void OnFrameUpdate(double dt)
        {
            FrameCalls++;
            LastDt = dt;
            World.FrameOrder.Add(Row);
            Targets.Of(Row).Invoke(null, new object[] { 0 });
            World.Plan(Row)?.Frame?.Invoke(this, FrameCalls);
        }

        public void OnGameInit()
        {
            World.GameInitOrder.Add(Row);
            HookHub.Patch(Ctx.Id, Harmony, Targets.Named("G16"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.Q16)));
            World.Plan(Row)?.GameInit?.Invoke(this);
        }

        public void AfterRollback()
        {
            World.AfterRollbackOrder.Add(Row);
            World.Plan(Row)?.AfterRollback?.Invoke(this);
        }

        /// <summary>The default Create of every row (one method for all rows: the stubs are one type).</summary>
        public static ModuleInstance Create(ModuleContext ctx)
        {
            int row = (int)ctx.Id;
            World.CreateOrder.Add(row);
            var e = new StubEntry(ctx);
            World.Entries[row] = e;
            var events = ModuleTable.Row(ctx.Id).Events;
            return new ModuleInstance(e, e.Initialize, events == ModuleEvents.Frame ? e.OnFrameUpdate : null, events == ModuleEvents.GameInit ? e.OnGameInit : null);
        }
    }

    // ------------------------------------------------------------------ entries that fail before Initialize
    /// <summary>A field initializer that throws (Alpha2 G10 fail-ctor-field).</summary>
    public sealed class FieldThrowEntry
    {
        private readonly int _value = Throw();

        private static int Throw() => throw new InvalidOperationException("stub field initializer failed");

        public void Initialize() { _ = _value; }
    }

    /// <summary>A static constructor that throws (Alpha2 G10 fail-cctor; its own type: a type-initialization failure is
    /// permanent for the process).</summary>
    public sealed class CctorThrowEntry
    {
        private static readonly int s_value;

        static CctorThrowEntry()
        {
            s_value = 1;
            throw new InvalidOperationException("stub static constructor failed");
        }

        public void Initialize() { _ = s_value; }
    }

    /// <summary>A constructor body that throws (Alpha2 G10 fail-ctor-body).</summary>
    public sealed class CtorThrowEntry
    {
        public CtorThrowEntry() => throw new InvalidOperationException("stub constructor body failed");

        public void Initialize() { }
    }

    public static class SpecialCreates
    {
        public static ModuleInstance FieldThrow(ModuleContext ctx) { var m = new FieldThrowEntry(); return new ModuleInstance(m, m.Initialize); }

        public static ModuleInstance CctorThrow(ModuleContext ctx) { var m = new CctorThrowEntry(); return new ModuleInstance(m, m.Initialize); }

        public static ModuleInstance CtorThrow(ModuleContext ctx) { var m = new CtorThrowEntry(); return new ModuleInstance(m, m.Initialize); }

        public static ModuleInstance ReturnsNull(ModuleContext ctx) => null!;

        /// <summary>JIT isolation (infra 3.1.1): this method references a type of TwinCells.G10.Absent.dll, which the harness
        /// compiled against but never deploys. The type-load failure surfaces when ModuleHost invokes this delegate.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static ModuleInstance Absent(ModuleContext ctx)
        {
            var m = new TwinCells.G10.Absent.AbsentEntry();
            return new ModuleInstance(m, m.Initialize);
        }
    }
}
