// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// HookHub's journal (migration design 1.4 items 5, 7-10; infra.md 3.3.2; batch B3a). ModuleHost (B3) drives one install
// transaction per module: Begin(id) -> the part's Initialize (its HookHub calls are journaled) -> Commit(id) (adoption scan,
// the transpiler decisions, the counts of the "installed" line) or, on any failure, Rollback(id). None of these members is
// in build/hookhub-api.tsv: parts cannot call them.
//   * Journal: per module, one record per patch a Patch call left on its target (target, owner, kind, patch method), per
//     native subscription (event, handler) and per reverse patch, in install order. A Patch or AddEvent of a committed
//     module is journaled as "late" (Opt at IOnGameEndInit, 1.3). A module that is not begun, or rolled back, cannot install.
//   * Rollback undoes in reverse order exactly what was recorded: Harmony.Unpatch(target, patchMethod) per patch record
//     (never UnpatchSelf), EventInfo.RemoveEventHandler(null, handler) per subscription, on the exact event it was added
//     to. A record the part already undid (its own rollback through HookHub.Unpatch/Remove) is a no-op step; a record that
//     another module removed is a takeover (1.4 item 7) and also a no-op. Every step is tried; the result names the first
//     step that threw. The rollback runs after the outer Patch call has returned (never from inside a transpiler report).
//   * Adoption (1.4 item 8): Begin snapshots Harmony's patch table, Commit diffs it; a patch that appeared during the
//     transaction is adopted only for the worker's known parent owner. Other concurrent owners retain their patches.
//   * Transpiler slots (D-M1-22): Configure gives the rows of build/transpilers.tsv; each reported row is one slot with a
//     TranspilerSlotState (TranspilerExpect.cs). Patch decides a slot when the slot's own transpiler reports inside that
//     Patch call (the owner's own install of it, in its transaction or late); a slot that did not report there, or reported
//     another count, fails the owner (Patch throws after Harmony returned; Commit reports the failure). Later reports are
//     compared and logged (rerun lines, RerunMismatch). M1 B3 fixes round 1: a late install (after the owner's Commit:
//     Opt at IOnGameEndInit) has no Commit and no rollback after it, so its MISMATCH or missing report only makes Patch
//     throw (the failure is recorded, nothing reads it): the transpiler stays on its target and the module stays
//     Installed until the part's own catch undoes it with HookHub.Unpatch(ModuleId.Opt, harmony, target,
//     HarmonyPatchType.All, harmony.Id) (SRC OptHost.cs:195-197 unpatches by owner). The Opt batch (B11) ports that catch
//     and its G10 scenario; G10 late-mismatch pins this behaviour until then.
//   * selfAsserted rows (D-M1-24; M1 B4b): part 18's worker-made transpilers have no slot (they assert their own exact
//     counts and throw); Configure keeps their (part, transpiler, target) and Commit counts the module's live transpiler
//     records that match one as selfAsserted=<n> in the installed line (printed only when not 0: part 18's adopted parent
//     transpilers, 6 in the game process).
//   * Counters (D-M1-03): each install binds the per-target sub-slot of a multi-target patch method
//     (PatchCounters.BindTarget) and marks its counter cell installed (PatchCounters.SetInstalled); a rollback or an
//     uninstall clears the mark. InstallLines() is the install list of the run (coremod/logs/twincells-hookhub-install.tsv,
//     1.4 item 10; gap G2-B3-1 item 4).
// Threading: installs run on the game thread; a transpiler report can come from any thread that makes Harmony rebuild a
// method. HookHub never holds its lock while it calls Harmony (Harmony takes its own lock and runs the transpilers, which
// report here), so the two locks are never taken in opposite orders.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using HarmonyLib;

namespace TwinCells.Platform
{
    /// <summary>The counts ModuleHost prints in a module's installed line, and whether the transaction failed.</summary>
    public sealed class HookHubCommit
    {
        internal HookHubCommit(ModuleId module, int harmony, int transpilers, int hooks, int reverse, int adopted, int late, string? failure, int selfAsserted = 0, int breadcrumbs = 0)
        {
            Module = module;
            Harmony = harmony;
            Transpilers = transpilers;
            Hooks = hooks;
            Reverse = reverse;
            Adopted = adopted;
            Late = late;
            Failure = failure;
            SelfAsserted = selfAsserted;
            Breadcrumbs = breadcrumbs;
        }

        public ModuleId Module { get; }

        /// <summary>Harmony patch records (prefix, postfix, transpiler, finalizer) the transaction left installed, without
        /// HookHub's own breadcrumb records (M1 B5a: those are <see cref="Breadcrumbs"/>).</summary>
        public int Harmony { get; }

        /// <summary>M1 B5a (migration design 1.4 rule 4): HookHub's breadcrumb patches the transaction left installed (owner
        /// TwinCells.HookHub.Breadcrumbs; part 1: 1, part 2: 2; 0 for every other module).</summary>
        public int Breadcrumbs { get; }

        public int Transpilers { get; }

        /// <summary>Native subscriptions (AddEvent).</summary>
        public int Hooks { get; }

        public int Reverse { get; }

        public int Adopted { get; }

        public int Late { get; }

        /// <summary>M1 B4b (D-M1-24): the live transpiler records that are selfAsserted rows of build/transpilers.tsv (part
        /// 18's worker-made transpilers, which assert their own counts and have no HookHub slot); 0 for every other module.</summary>
        public int SelfAsserted { get; }

        /// <summary>Null when the transaction may be committed; else why the module fails (ModuleHost rolls it back).</summary>
        public string? Failure { get; }

        public bool Ok => Failure == null;

        /// <summary>"harmony=&lt;n&gt; transpilers=&lt;n&gt;[ selfAsserted=&lt;n&gt;][ breadcrumbs=&lt;n&gt;] hooks=&lt;n&gt; adopted=&lt;n&gt;"
        /// (infra.md 3.1.5; migration design section 3, G-PATCH runtime half). M1 B4b: selfAsserted=&lt;n&gt; is printed only when n
        /// is not 0 (part 18, D-M1-24), so every other module's line keeps its B3 text. M1 B5a: breadcrumbs=&lt;n&gt; likewise,
        /// only when not 0 (parts 1 and 2, migration design 1.4 rule 4).</summary>
        public string Counts => "harmony=" + Harmony.ToString(CultureInfo.InvariantCulture) + " transpilers=" + Transpilers.ToString(CultureInfo.InvariantCulture) +
                                (SelfAsserted != 0 ? " selfAsserted=" + SelfAsserted.ToString(CultureInfo.InvariantCulture) : string.Empty) +
                                (Breadcrumbs != 0 ? " breadcrumbs=" + Breadcrumbs.ToString(CultureInfo.InvariantCulture) : string.Empty) +
                                " hooks=" + Hooks.ToString(CultureInfo.InvariantCulture) + " adopted=" + Adopted.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>What a rollback did: k of n steps succeeded (steps that were already undone count as done).</summary>
    public sealed class HookHubRollback
    {
        internal HookHubRollback(ModuleId module, int steps, int done, string? firstFailed, List<string>? order = null)
        {
            Module = module;
            Steps = steps;
            Done = done;
            FirstFailed = firstFailed;
            Order = (order ?? new List<string>()).AsReadOnly();
        }

        /// <summary>Every step in the order it ran: "&lt;result&gt; &lt;record&gt;", result undone (a Harmony.Unpatch or a
        /// RemoveEventHandler ran), noop (already undone by the part, taken over, or a reverse patch) or failed.</summary>
        public IReadOnlyList<string> Order { get; }

        public ModuleId Module { get; }

        public int Steps { get; }

        public int Done { get; }

        public bool Complete => FirstFailed == null;

        /// <summary>The first step that threw (its description), or null.</summary>
        public string? FirstFailed { get; }

        /// <summary>"rollback complete (k/n steps)" or "rollback incomplete (k/n steps; first failed: &lt;step&gt;)" (infra.md
        /// 3.1.5).</summary>
        public string Text => "rollback " + (Complete ? "complete" : "incomplete") + " (" + Done.ToString(CultureInfo.InvariantCulture) + "/" +
                              Steps.ToString(CultureInfo.InvariantCulture) + " steps" + (Complete ? ")" : "; first failed: " + FirstFailed + ")");
    }

    public static partial class HookHub
    {
        private enum RecordKind
        {
            Harmony,
            Native,
            Reverse,
        }

        private enum RecordState
        {
            Installed,
            UndoneByPart,
            TakenOver,
            RolledBack,
            RollbackFailed,
        }

        private sealed class Record
        {
            public int Seq;
            public ModuleId Module;
            public RecordKind Kind;
            public string PatchKind = string.Empty;   // prefix, postfix, transpiler, finalizer, native, reverse
            public Harmony? Harmony;
            public string Owner = "-";
            public MethodBase? Target;
            public MethodInfo? PatchMethod;
            public EventInfo? Event;
            public Delegate? Handler;
            public string TargetKey = "-";
            public string MethodKey = "-";
            public bool Late;
            public bool Adopted;
            // M1 B5a: a breadcrumb patch of HookHub itself (HookHub.Breadcrumbs.cs), journaled for the part's module
            public bool Breadcrumb;
            public RecordState State;
            public List<PatchCounterKey> Counters = new List<PatchCounterKey>();

            public string Describe() => PatchKind + " " + TargetKey + " " + (Kind == RecordKind.Native ? MethodKey : Owner + "::" + MethodKey);
        }

        private enum JournalState
        {
            Open,
            Committed,
            RolledBack,
        }

        private sealed class Journal
        {
            public ModuleId Module;
            public JournalState State;
            public string? Failure;
            public List<Record> Records = new List<Record>();
            public HashSet<string>? Snapshot;
        }

        private sealed class SlotInfo
        {
            public TranspilerRow Row = null!;
            public ModuleId Module;
            public TranspilerSlotState State = null!;
        }

        /// <summary>One Patch call of HookHub (thread-static stack): which slot it installs and what reports it saw.</summary>
        private sealed class PatchCall
        {
            public ModuleId Module;
            public int Slot;
            public int? Reported;
            public TranspilerReport? Outcome;
        }

        private static readonly object s_gate = new object();
        private static readonly Dictionary<ModuleId, Journal> s_journals = new Dictionary<ModuleId, Journal>();
        private static readonly List<Record> s_all = new List<Record>();
        private static Dictionary<int, SlotInfo> s_slots = new Dictionary<int, SlotInfo>();
        private static Dictionary<string, int> s_slotByInstall = new Dictionary<string, int>(StringComparer.Ordinal);
        // M1 B4b (D-M1-24): the selfAsserted rows (part 18), keyed by InstallKey(part, transpiler, target); no slot, counted
        // in the Commit line only
        private static HashSet<string> s_selfAsserted = new HashSet<string>(StringComparer.Ordinal);
        private static bool s_configured;
        private static Action<string>? s_sink;
        private static ModuleId? s_open;
        private static int s_seq;

        [ThreadStatic]
        private static List<PatchCall>? t_calls;

        // ---------------------------------------------------------------- configuration (ModuleHost, tests)
        /// <summary>The transpiler rows of build/transpilers.tsv (the reported ones become slots) and the line sink. Clears
        /// every journal. Throws on a row whose part is no module folder or on a duplicate slot.</summary>
        internal static void Configure(IEnumerable<TranspilerRow> transpilers, Action<string>? sink)
        {
            if (transpilers == null)
                throw new ArgumentNullException(nameof(transpilers));
            var slots = new Dictionary<int, SlotInfo>();
            var byInstall = new Dictionary<string, int>(StringComparer.Ordinal);
            var selfAsserted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in transpilers)
            {
                var row = ModuleTable.RowOfFolder(r.Part) ?? throw new ArgumentException("transpilers.tsv slot " + r.Slot.ToString(CultureInfo.InvariantCulture) + ": part " + r.Part + " is no module folder");
                if (slots.ContainsKey(r.Slot))
                    throw new ArgumentException("duplicate transpiler slot " + r.Slot.ToString(CultureInfo.InvariantCulture));
                if (r.SelfAsserted)
                {
                    selfAsserted.Add(InstallKey(r.Part, r.Transpiler, r.Target));
                    continue;
                }

                slots[r.Slot] = new SlotInfo { Row = r, Module = row.Id, State = new TranspilerSlotState(r.Expect, row.Name, r.Target) };
                byInstall[InstallKey(r.Part, r.Transpiler, r.Target)] = r.Slot;
            }

            lock (s_gate)
            {
                s_slots = slots;
                s_slotByInstall = byInstall;
                s_selfAsserted = selfAsserted;
                s_configured = true;
                s_sink = sink;
                s_journals.Clear();
                s_all.Clear();
                s_open = null;
                s_seq = 0;
            }
        }

        /// <summary>Tests: forget every journal, slot and sink (installed Harmony patches are not touched).</summary>
        internal static void ResetForTest()
        {
            lock (s_gate)
            {
                s_slots = new Dictionary<int, SlotInfo>();
                s_slotByInstall = new Dictionary<string, int>(StringComparer.Ordinal);
                s_selfAsserted = new HashSet<string>(StringComparer.Ordinal);
                s_breadcrumbRows = null;
                s_configured = false;
                s_sink = null;
                s_journals.Clear();
                s_all.Clear();
                s_open = null;
                s_seq = 0;
            }
        }

        private static string InstallKey(string part, string transpiler, string target) => part + "\t" + transpiler + "\t" + target;

        // ---------------------------------------------------------------- transactions (ModuleHost)
        /// <summary>Opens the install transaction of a module (a module that committed may be begun again: its game-init
        /// install). One transaction at a time.</summary>
        internal static void Begin(ModuleId module)
        {
            CheckModule(module);
            var snapshot = PatchTable();
            lock (s_gate)
            {
                if (s_open != null)
                    throw new InvalidOperationException("HookHub.Begin(" + module + ") while the transaction of " + s_open + " is open");
                if (s_journals.TryGetValue(module, out var j) && j.State == JournalState.RolledBack)
                    throw new InvalidOperationException("HookHub.Begin(" + module + ") after its rollback");
                if (j == null)
                    s_journals[module] = j = new Journal { Module = module };
                j.State = JournalState.Open;
                j.Failure = null;
                j.Snapshot = snapshot;
                s_open = module;
            }
        }

        /// <summary>Closes the open transaction: adopts patches no record holds, and reports the counts and any failure (a
        /// transpiler that did not decide ok, a failure Patch recorded). On a failure the transaction stays committed in
        /// name only: ModuleHost rolls the module back.</summary>
        internal static HookHubCommit Commit(ModuleId module)
        {
            CheckModule(module);
            var now = PatchTable();
            var adoptedLines = new List<string>();
            HookHubCommit result;
            lock (s_gate)
            {
                if (s_open != module || !s_journals.TryGetValue(module, out var j))
                    throw new InvalidOperationException("HookHub.Commit(" + module + ") without its open transaction");
                // The worker installs its parent patches directly. A table delta alone is not ownership.
                var held = new HashSet<string>(s_all.Where(r => r.Kind == RecordKind.Harmony && r.State != RecordState.RolledBack).Select(r => TableKey(r.Target!, r.PatchKind, r.Owner, r.PatchMethod!)), StringComparer.Ordinal);
                foreach (var e in now.Except(j.Snapshot ?? new HashSet<string>(), StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
                {
                    if (held.Contains(e))
                        continue;
                    var rec = Adopt(j, e);
                    if (rec != null)
                        adoptedLines.Add(Name(module) + " adopted " + rec.Describe() + " (installed outside HookHub during its transaction)");
                }

                if (j.Failure == null)
                {
                    foreach (var s in s_slots.Values.Where(s => s.Module == module))
                    {
                        bool installed = j.Records.Any(r => r.Kind == RecordKind.Harmony && r.PatchKind == "transpiler" && r.State == RecordState.Installed &&
                                                            InstallKey(Folder(module), r.MethodKey, r.TargetKey) == InstallKey(s.Row.Part, s.Row.Transpiler, s.Row.Target));
                        if (installed && (!s.State.Decided || !s.State.Ok))
                        {
                            j.Failure = "transpiler " + s.Row.Slot.ToString(CultureInfo.InvariantCulture) + " on " + s.Row.Target + " did not report its count in its install";
                            break;
                        }
                    }
                }

                var live = j.Records.Where(r => r.State == RecordState.Installed).ToList();
                // M1 B5a: HookHub's own breadcrumb records are counted apart (breadcrumbs=<n>), not in harmony=<n>
                result = new HookHubCommit(module, live.Count(r => r.Kind == RecordKind.Harmony && !r.Breadcrumb), live.Count(r => r.Kind == RecordKind.Harmony && r.PatchKind == "transpiler"),
                    live.Count(r => r.Kind == RecordKind.Native), live.Count(r => r.Kind == RecordKind.Reverse), live.Count(r => r.Adopted), live.Count(r => r.Late), j.Failure,
                    live.Count(r => r.Kind == RecordKind.Harmony && r.PatchKind == "transpiler" && IsSelfAsserted(module, r)),
                    live.Count(r => r.Kind == RecordKind.Harmony && r.Breadcrumb));
                j.State = JournalState.Committed;
                j.Snapshot = null;
                s_open = null;
            }

            foreach (var l in adoptedLines)
                Emit(l);
            return result;
        }

        /// <summary>Undoes every record of the module in reverse order (closing its transaction if open). The module cannot
        /// install again afterwards.</summary>
        internal static HookHubRollback Rollback(ModuleId module)
        {
            CheckModule(module);
            List<Record> records;
            lock (s_gate)
            {
                if (!s_journals.TryGetValue(module, out var j))
                {
                    if (s_open == module)
                        s_open = null;
                    return new HookHubRollback(module, 0, 0, null);
                }

                if (s_open == module)
                    s_open = null;
                j.State = JournalState.RolledBack;
                records = j.Records.ToList();
            }

            return Undo(module, records);
        }

        /// <summary>Undo the committed module's late installs, retaining its startup hooks and ability to reattach.</summary>
        internal static HookHubRollback UndoLate(ModuleId module, bool native)
        {
            CheckModule(module);
            List<Record> records;
            lock (s_gate)
            {
                records = s_journals.TryGetValue(module, out var j) && j.State == JournalState.Committed
                    ? j.Records.Where(r => r.Late && r.State == RecordState.Installed &&
                        (r.Kind == RecordKind.Native) == native).ToList()
                    : new List<Record>();
            }
            var result = Undo(module, records);
            lock (s_gate)
            {
                if (s_journals.TryGetValue(module, out var journal))
                    journal.Records.RemoveAll(r => r.Late && r.State == RecordState.RolledBack);
                s_all.RemoveAll(r => r.Module == module && r.Late && r.State == RecordState.RolledBack);
            }
            return result;
        }

        static partial void GuardPadEvent();

        private const string CineGuard = "event:dc.libs.heaps.slib.Hook_AnimManager::_update";

        private static HookHubRollback Undo(ModuleId module, List<Record> records)
        {
            records.Reverse();
            int done = 0;
            string? first = null;
            var order = new List<string>();
            foreach (var r in records)
            {
                RecordState state;
                lock (s_gate)
                    state = r.State;
                if (state != RecordState.Installed || r.Kind == RecordKind.Reverse)
                {
                    // undone by the part, taken over, already rolled back, or a reverse patch (the copy replaced the part's
                    // own stand-in, which nothing calls once the module is off): a no-op step
                    if (r.Kind == RecordKind.Reverse && state == RecordState.Installed)
                        lock (s_gate)
                            r.State = RecordState.RolledBack;
                    done++;
                    order.Add("noop " + r.Describe());
                    continue;
                }

                try
                {
                    if (r.Kind == RecordKind.Harmony)
                        r.Harmony!.Unpatch(r.Target!, r.PatchMethod!);
                    else
                        r.Event!.RemoveEventHandler(null, r.Handler!);
                    lock (s_gate)
                        r.State = RecordState.RolledBack;
                    MarkCounters(r, false);
                    done++;
                    order.Add("undone " + r.Describe());
                }
                catch (Exception e)
                {
                    lock (s_gate)
                        r.State = RecordState.RollbackFailed;
                    first ??= r.Describe();
                    order.Add("failed " + r.Describe());
                    Emit(Name(module) + " rollback step failed: " + r.Describe() + ": " + Innermost(e).Message);
                }
            }

            return new HookHubRollback(module, records.Count, done, first, order);
        }

        /// <summary>The module whose transaction is open, or null.</summary>
        internal static ModuleId? OpenTransaction
        {
            get
            {
                lock (s_gate)
                    return s_open;
            }
        }

        /// <summary>The failure recorded for a module (a transpiler mismatch, a missing report), or null.</summary>
        internal static string? FailureOf(ModuleId module)
        {
            lock (s_gate)
                return s_journals.TryGetValue(module, out var j) ? j.Failure : null;
        }

        /// <summary>Later reports whose count differed from the expected one, over every slot (summary field
        /// rerunMismatch, D-M1-22).</summary>
        public static int RerunMismatch
        {
            get
            {
                Dictionary<int, SlotInfo> slots;
                lock (s_gate)
                    slots = s_slots;
                return slots.Values.Sum(s => s.State.RerunMismatch);
            }
        }

        /// <summary>The install list of this run (twincells-hookhub-install.tsv): a header, then one line per journal record
        /// in install order: module, part, kind, owner, target, method, counter key ('-' = none), state, flags.</summary>
        public static IReadOnlyList<string> InstallLines() => InstallLines(null);

        internal static IReadOnlyList<string> InstallLines(string? capability)
        {
            var lines = new List<string> { "# module\tpart\tkind\towner\ttarget\tmethod\tcounter\tstate\tflags" };
            lock (s_gate)
            {
                foreach (var r in s_all)
                {
                    string flags = (r.Late ? "late" : string.Empty) + (r.Adopted ? (r.Late ? "," : string.Empty) + "adopted" : string.Empty);
                    // M1 B5a: HookHub's own breadcrumb patch (HookHub.Breadcrumbs.cs)
                    if (r.Breadcrumb)
                        flags += (flags.Length == 0 ? string.Empty : ",") + "breadcrumb";
                    // a string[] (not nine arguments, which the compiler would pass through a made inline-array type)
                    lines.Add(string.Join("\t", new[]
                    {
                        ((int)r.Module).ToString("D2", CultureInfo.InvariantCulture), Name(r.Module), r.PatchKind, r.Owner, r.TargetKey, r.MethodKey,
                        r.Counters.Count == 0 ? "-" : string.Join("|", r.Counters.Select(k => k.Key)), StateText(r.State), flags.Length == 0 ? "-" : flags,
                    }));
                }
            }

            if (capability != null)
                lines.Add(capability);
            return lines;
        }

        private static string StateText(RecordState s) => s switch
        {
            RecordState.Installed => "installed",
            RecordState.UndoneByPart => "undone",
            RecordState.TakenOver => "takenOver",
            RecordState.RolledBack => "rolledBack",
            _ => "rollbackFailed",
        };

        // ---------------------------------------------------------------- the install paths (HookHub.cs)
        private static Journal JournalFor(ModuleId module, string what, out bool late)
        {
            CheckModule(module);
            if (!s_journals.TryGetValue(module, out var j))
                throw new InvalidOperationException("HookHub." + what + "(" + module + ") outside its install transaction (the module was not begun)");
            if (j.State == JournalState.RolledBack)
                throw new InvalidOperationException("HookHub." + what + "(" + module + ") after its rollback");
            late = j.State == JournalState.Committed;
            return j;
        }

        private static void InstallPatch(ModuleId module, Harmony harmony, MethodBase target, HarmonyMethod? prefix, HarmonyMethod? postfix,
                                         HarmonyMethod? transpiler, HarmonyMethod? finalizer)
        {
            string targetKey = TargetKey(target);
            int slot = 0;
            lock (s_gate)
            {
                var j = JournalFor(module, "Patch", out _);
                if (transpiler != null)
                {
                    var tr = transpiler.method ?? throw new ArgumentException("the transpiler HarmonyMethod has no method", nameof(transpiler));
                    string tkey = MethodKey(tr);
                    if (!s_configured || !s_slotByInstall.TryGetValue(InstallKey(Folder(module), tkey, targetKey), out slot))
                    {
                        j.Failure ??= "transpiler " + tkey + " on " + targetKey + " has no reported row in build/transpilers.tsv";
                        throw new InvalidOperationException(Name(module) + ": " + j.Failure);
                    }
                }
            }

            var boundPrefix = BindCounterEntry(module, targetKey, "prefix", prefix);
            var boundPostfix = BindCounterEntry(module, targetKey, "postfix", postfix);
            var boundFinalizer = BindCounterEntry(module, targetKey, "finalizer", finalizer);
            var calls = t_calls ??= new List<PatchCall>();
            var call = new PatchCall { Module = module, Slot = slot };
            calls.Add(call);
            ExceptionDispatchInfo? error = null;
            try
            {
                harmony.Patch(target, prefix: boundPrefix, postfix: boundPostfix, transpiler: transpiler, finalizer: boundFinalizer, ilmanipulator: null);
            }
            catch (Exception e)
            {
                error = ExceptionDispatchInfo.Capture(e);
            }
            finally
            {
                calls.Remove(call);
            }

            // journal what the call left on the target (also after a throw: whatever Harmony kept is rolled back later)
            var info = Harmony.GetPatchInfo(target);
            var added = new List<Record>();
            lock (s_gate)
            {
                var j = JournalFor(module, "Patch", out bool late);
                foreach (var (kind, logical, hm) in new[] { ("prefix", prefix, boundPrefix), ("postfix", postfix, boundPostfix),
                             ("transpiler", transpiler, transpiler), ("finalizer", finalizer, boundFinalizer) })
                {
                    if (hm?.method == null || info == null)
                        continue;
                    bool present = PatchesOf(info, kind).Any(p => p.owner == harmony.Id && SameMethod(p.PatchMethod, hm.method));
                    bool held = j.Records.Any(r => r.Kind == RecordKind.Harmony && r.State == RecordState.Installed && r.PatchKind == kind && r.Owner == harmony.Id &&
                                                   SameMethod(r.Target, target) && SameMethod(r.PatchMethod, hm.method));
                    if (!present || held)
                        continue;
                    var rec = new Record
                    {
                        Seq = ++s_seq, Module = module, Kind = RecordKind.Harmony, PatchKind = kind, Harmony = harmony, Owner = harmony.Id, Target = target,
                        PatchMethod = hm.method, TargetKey = targetKey, MethodKey = MethodKey(logical!.method), Late = late,
                    };
                    j.Records.Add(rec);
                    s_all.Add(rec);
                    added.Add(rec);
                }
            }

            foreach (var r in added)
            {
                BindCounters(r);
                if (r.Late)
                    Emit(Name(module) + " late " + r.Describe());
            }

            if (error != null)
                error.Throw();

            if (slot != 0)
            {
                string? failure = null;
                SlotInfo? s;
                lock (s_gate)
                    s_slots.TryGetValue(slot, out s);
                if (call.Reported == null)
                    failure = "transpiler " + slot.ToString(CultureInfo.InvariantCulture) + " on " + targetKey + " did not report its count in its install";
                else if (call.Outcome == TranspilerReport.DecidedMismatch)
                    failure = "transpiler " + slot.ToString(CultureInfo.InvariantCulture) + " on " + targetKey + ": sites=" + call.Reported.Value.ToString(CultureInfo.InvariantCulture) + "/" +
                              (s == null ? "?" : s.Row.Expect.Sites.ToString(CultureInfo.InvariantCulture)) + " MISMATCH";
                else if (call.Outcome != TranspilerReport.DecidedOk && s != null && !s.State.Ok)
                    failure = "transpiler " + slot.ToString(CultureInfo.InvariantCulture) + " on " + targetKey + " is not decided ok";
                if (failure != null)
                {
                    // the line of a slot that never reported (a reported count already printed its own sites=<n>/<exp> line)
                    if (call.Reported == null && s != null)
                        Emit(Name(module) + " transpiler " + slot.ToString(CultureInfo.InvariantCulture) + " on " + s.Row.Target + ": sites=none/" +
                             s.Row.Expect.Sites.ToString(CultureInfo.InvariantCulture) + " MISMATCH");
                    lock (s_gate)
                    {
                        if (s_journals.TryGetValue(module, out var j))
                            j.Failure ??= failure;
                    }

                    throw new InvalidOperationException(Name(module) + ": " + failure);
                }
            }

            // M1 B5a (migration design 1.4 rule 4): the module's own patch of this target is in; HookHub's breadcrumb patches of
            // that module and target follow (parts 1 and 2 only; HookHub.Breadcrumbs.cs)
            InstallBreadcrumbs(module, target, targetKey);
        }

        private static HarmonyMethod? BindCounterEntry(ModuleId module, string targetKey, string kind, HarmonyMethod? patch)
        {
            var body = patch?.method;
            if (body == null || !HasCounterEntry(body))
                return patch;

            var methodKey = MethodKey(body);
            var key = PatchCounters.Layout.Find(Folder(module), kind, methodKey, targetKey);
            if (key == null || key.Sub <= 0)
                throw new InvalidOperationException(methodKey + ": no counter sub-slot for " + kind + " on " + targetKey);

            // Preserve priority, before/after, and the rest of Harmony's descriptor. A caller can reuse it for several targets.
            var bound = patch!.Clone();
            bound.method = CounterEntry(body, key.Sub);
            return bound;
        }

        private static bool HasCounterEntry(MethodInfo method)
        {
            var parameters = method.GetParameters();
            return parameters.Length != 0 && parameters[^1].Name == "__tcCounterSub" && parameters[^1].ParameterType == typeof(int);
        }

        private static MethodInfo CounterEntry(MethodInfo method, int sub)
        {
            string name = "__tcCounter_" + method.Name + "_" + sub.ToString(CultureInfo.InvariantCulture);
            return method.DeclaringType!.GetMethod(name, Declared | BindingFlags.Static)
                ?? throw new MissingMethodException(TypeKey(method.DeclaringType), name);
        }

        private static MethodInfo CounterEntryForUnpatch(MethodBase original, MethodInfo patch)
        {
            if (!HasCounterEntry(patch))
                return patch;

            string targetKey = TargetKey(original);
            string methodKey = MethodKey(patch);
            var key = PatchCounters.Layout.Keys.SingleOrDefault(k => k.Sub > 0 && k.Method == methodKey && k.Target == targetKey);
            return key == null ? patch : CounterEntry(patch, key.Sub);
        }

        private static void InstallEvent(ModuleId module, EventInfo ev, Delegate handler, MethodBase? probe)
        {
            bool guard;
            lock (s_gate)
            {
                JournalFor(module, "AddEvent", out bool late);
                guard = late && module == ModuleId.Pad;
            }
            if (guard)
                GuardPadEvent();
            ev.AddEventHandler(null, handler);
            Record rec;
            lock (s_gate)
            {
                var j = JournalFor(module, "AddEvent", out bool late);
                var counted = probe ?? handler.Method;
                rec = new Record
                {
                    Seq = ++s_seq, Module = module, Kind = RecordKind.Native, PatchKind = "native", Event = ev, Handler = handler, TargetKey = EventKey(ev),
                    MethodKey = counted.DeclaringType == null ? counted.Name : MethodKey(counted), Late = late, PatchMethod = counted as MethodInfo,
                };
                j.Records.Add(rec);
                s_all.Add(rec);
            }

            BindCounters(rec);
            if (rec.Late)
                Emit(Name(module) + " late " + rec.Describe());
        }

        private static MethodInfo InstallReverse(ModuleId module, MethodBase original, MethodInfo standin)
        {
            lock (s_gate)
                JournalFor(module, "ReversePatch", out _);
            var copy = Harmony.ReversePatch(original, new HarmonyMethod(standin));
            lock (s_gate)
            {
                var j = JournalFor(module, "ReversePatch", out bool late);
                var rec = new Record
                {
                    Seq = ++s_seq, Module = module, Kind = RecordKind.Reverse, PatchKind = "reverse", Target = original, PatchMethod = standin, TargetKey = TargetKey(original),
                    MethodKey = MethodKey(standin), Late = late,
                };
                j.Records.Add(rec);
                s_all.Add(rec);
            }

            return copy;
        }

        // ---------------------------------------------------------------- uninstall bookkeeping
        private static void AfterUnpatch(ModuleId module, MethodBase? original, HarmonyPatchType? type, MethodInfo? patch, string owner, string what)
        {
            var changed = new List<(Record Rec, bool Takeover)>();
            lock (s_gate)
            {
                foreach (var r in s_all)
                {
                    if (r.Kind != RecordKind.Harmony || r.State != RecordState.Installed)
                        continue;
                    if (original != null && !SameMethod(r.Target, original))
                        continue;
                    if (owner != "*" && r.Owner != owner)
                        continue;
                    if (patch != null && !SameMethod(r.PatchMethod, patch))
                        continue;
                    if (type != null && type != HarmonyPatchType.All && !string.Equals(r.PatchKind, type.Value.ToString(), StringComparison.OrdinalIgnoreCase))
                        continue;
                    bool takeover = r.Module != module;
                    r.State = takeover ? RecordState.TakenOver : RecordState.UndoneByPart;
                    changed.Add((r, takeover));
                }
            }

            foreach (var (r, takeover) in changed)
            {
                MarkCounters(r, false);
                if (takeover)
                    Emit(Name(module) + " removed " + Name(r.Module) + "'s " + r.Describe() + " (" + what + "; takeover)");
            }
        }

        private static void AfterRemove(ModuleId module, EventInfo ev, Delegate handler)
        {
            var changed = new List<(Record Rec, bool Takeover)>();
            lock (s_gate)
            {
                for (int i = s_all.Count - 1; i >= 0; i--)
                {
                    var r = s_all[i];
                    if (r.Kind != RecordKind.Native || r.State != RecordState.Installed || !SameEvent(r.Event!, ev) || !Equals(r.Handler, handler))
                        continue;
                    bool takeover = r.Module != module;
                    r.State = takeover ? RecordState.TakenOver : RecordState.UndoneByPart;
                    changed.Add((r, takeover));
                    // This late guard comes and goes with each cinematic. Keep only live leases
                    // in the rollback journal, just as UndoLate does for retired Pad events.
                    if (!takeover && r.Late && module == ModuleId.SyncFixes && r.TargetKey == CineGuard)
                    {
                        s_journals[module].Records.Remove(r);
                        s_all.RemoveAt(i);
                    }
                    break;   // RemoveEventHandler removes one subscription (the last one added)
                }
            }

            foreach (var (r, takeover) in changed)
            {
                MarkCounters(r, false);
                if (takeover)
                    Emit(Name(module) + " removed " + Name(r.Module) + "'s " + r.Describe() + " (takeover)");
            }
        }

        // ---------------------------------------------------------------- transpiler reports
        /// <summary>M1 B7a (gap G3-P-4): the slot of the row of slot <paramref name="slot"/>'s part and transpiler whose target
        /// is <paramref name="original"/> (the install key HookHub.Patch uses), then Report.</summary>
        private static void ReportFor(int slot, int sites, MethodBase original)
        {
            SlotInfo? s;
            int actual = 0;
            string targetKey = original == null ? "null" : TargetKey(original);
            lock (s_gate)
            {
                s_slots.TryGetValue(slot, out s);
                if (s != null && original != null)
                    s_slotByInstall.TryGetValue(InstallKey(s.Row.Part, s.Row.Transpiler, targetKey), out actual);
            }

            if (s == null || actual == 0)
            {
                Emit("transpiler report for unknown slot " + slot.ToString(CultureInfo.InvariantCulture) + " on " + targetKey + ": sites=" + sites.ToString(CultureInfo.InvariantCulture) + " (ignored)");
                return;
            }

            Report(actual, sites);
        }

        private static void Report(int slot, int sites)
        {
            SlotInfo? s;
            lock (s_gate)
                s_slots.TryGetValue(slot, out s);
            if (s == null)
            {
                Emit("transpiler report for unknown slot " + slot.ToString(CultureInfo.InvariantCulture) + ": sites=" + sites.ToString(CultureInfo.InvariantCulture) + " (ignored)");
                return;
            }

            // the owner's own install of this slot: the innermost HookHub.Patch call of this thread that installs it
            PatchCall? call = null;
            var calls = t_calls;
            if (calls != null)
                for (int i = calls.Count - 1; i >= 0 && call == null; i--)
                    if (calls[i].Slot == slot && calls[i].Module == s.Module)
                        call = calls[i];
            var outcome = s.State.Report(sites, call != null, out var line);
            if (call != null && call.Reported == null)
            {
                call.Reported = sites;
                call.Outcome = outcome;
            }

            if (line != null)
                Emit(line);
        }

        // ---------------------------------------------------------------- counters
        private static void BindCounters(Record r)
        {
            var layout = PatchCounters.Layout;
            if (layout.SlotCount == 0)
                return;
            string part = Folder(r.Module);
            var keys = new List<PatchCounterKey>();
            switch (r.Kind)
            {
                case RecordKind.Harmony when r.PatchKind != "transpiler":
                    {
                        var k = layout.Find(part, r.PatchKind, r.MethodKey, r.TargetKey);
                        if (k != null)
                        {
                            if (k.Sub >= 1)
                                PatchCounters.BindTarget(k.Slot, k.Sub, r.Target!);
                            keys.Add(k);
                        }

                        break;
                    }

                case RecordKind.Harmony:
                    {
                        // a transpiler's counted helpers (build/transpilers.tsv helpers column)
                        int slot;
                        lock (s_gate)
                            s_slotByInstall.TryGetValue(InstallKey(part, r.MethodKey, r.TargetKey), out slot);
                        SlotInfo? s = null;
                        if (slot != 0)
                            lock (s_gate)
                                s_slots.TryGetValue(slot, out s);
                        if (s != null)
                            foreach (var h in s.Row.Helpers)
                            {
                                var k = layout.Find(part, "helper", h, r.TargetKey);
                                if (k != null)
                                    keys.Add(k);
                            }

                        break;
                    }

                case RecordKind.Native:
                    {
                        var k = layout.Find(part, "probe", r.MethodKey, r.TargetKey);
                        if (k != null)
                            keys.Add(k);
                        break;
                    }
            }

            lock (s_gate)
                r.Counters = keys;
            foreach (var k in keys)
                PatchCounters.SetInstalled(k, true);
        }

        private static void MarkCounters(Record r, bool installed)
        {
            List<PatchCounterKey> keys;
            lock (s_gate)
                keys = r.Counters.ToList();
            foreach (var k in keys)
                PatchCounters.SetInstalled(k, installed);
        }

        // ---------------------------------------------------------------- adoption (1.4 item 8)
        private static HashSet<string> PatchTable()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in Harmony.GetAllPatchedMethods().ToList())
            {
                var info = Harmony.GetPatchInfo(m);
                if (info == null)
                    continue;
                foreach (var kind in new[] { "prefix", "postfix", "transpiler", "finalizer" })
                    foreach (var p in PatchesOf(info, kind))
                        set.Add(TableKey(m, kind, p.owner, p.PatchMethod));
            }

            return set;
        }

        private static readonly Dictionary<string, (MethodBase Target, MethodInfo Patch)> s_tableObjects = new Dictionary<string, (MethodBase, MethodInfo)>(StringComparer.Ordinal);

        private static string TableKey(MethodBase target, string kind, string owner, MethodInfo patch)
        {
            string k = target.MethodHandle.Value.ToString(CultureInfo.InvariantCulture) + "|" + kind + "|" + owner + "|" + patch.MethodHandle.Value.ToString(CultureInfo.InvariantCulture);
            lock (s_tableObjects)
                s_tableObjects[k] = (target, patch);
            return k;
        }

        private static Record? Adopt(Journal j, string tableKey)
        {
            (MethodBase Target, MethodInfo Patch) o;
            lock (s_tableObjects)
                if (!s_tableObjects.TryGetValue(tableKey, out o))
                    return null;
            var parts = tableKey.Split('|');
            if (j.Module != ModuleId.SteamInvite || parts[2] != "local.deadcells.steaminvite.parent.1")
                return null;
            var rec = new Record
            {
                Seq = ++s_seq, Module = j.Module, Kind = RecordKind.Harmony, PatchKind = parts[1], Harmony = new Harmony(parts[2]), Owner = parts[2], Target = o.Target,
                PatchMethod = o.Patch, TargetKey = TargetKey(o.Target), MethodKey = MethodKey(o.Patch), Adopted = true,
            };
            j.Records.Add(rec);
            s_all.Add(rec);
            return rec;
        }

        private static IEnumerable<Patch> PatchesOf(Patches info, string kind) => kind switch
        {
            "prefix" => info.Prefixes,
            "postfix" => info.Postfixes,
            "transpiler" => info.Transpilers,
            _ => info.Finalizers,
        };

        // ---------------------------------------------------------------- small helpers
        private static void CheckModule(ModuleId module)
        {
            if (module != ModuleId.Difficulty && !ModuleTable.IsDefined(module))
                throw new ArgumentOutOfRangeException(nameof(module), (int)module, "not a module");
        }

        private static string Folder(ModuleId module) => module == ModuleId.Difficulty ? SwitchTable.DifficultyFolder : ModuleTable.Row(module).Folder;

        // M1 B4b (D-M1-24): a transpiler record of this module that a selfAsserted row of build/transpilers.tsv names: same
        // part folder, same target key, and the row's Type::Method equal to the patch method's declaring type name (the simple
        // name, as the worker rows write SteamInviteRuntime::SetupTranspiler) and method name. Caller holds s_gate.
        private static bool IsSelfAsserted(ModuleId module, Record r)
        {
            if (s_selfAsserted.Count == 0 || r.PatchMethod?.DeclaringType == null)
                return false;
            return s_selfAsserted.Contains(InstallKey(Folder(module), r.PatchMethod.DeclaringType.Name + "::" + r.PatchMethod.Name, r.TargetKey));
        }

        private static string Name(ModuleId module)
        {
            if (module == ModuleId.Difficulty)
                return nameof(ModuleId.Difficulty);
            return ModuleTable.IsDefined(module) ? ModuleTable.Row(module).Name : "module " + ((int)module).ToString(CultureInfo.InvariantCulture);
        }

        private static bool SameMethod(MethodBase? a, MethodBase? b)
        {
            if (ReferenceEquals(a, b))
                return true;
            if (a == null || b == null)
                return false;
            try
            {
                return a.MethodHandle.Equals(b.MethodHandle) && a.DeclaringType == b.DeclaringType;
            }
            catch
            {
                return false;
            }
        }

        private static bool SameEvent(EventInfo a, EventInfo b) => ReferenceEquals(a, b) || (a.DeclaringType == b.DeclaringType && a.Name == b.Name);

        private static Exception Innermost(Exception e)
        {
            while (e is TargetInvocationException && e.InnerException != null)
                e = e.InnerException;
            return e;
        }

        private static void Emit(string line)
        {
            if (string.IsNullOrEmpty(line))
                return;
            Action<string>? sink;
            lock (s_gate)
                sink = s_sink;
            try
            {
                sink?.Invoke(line);
            }
            catch
            {
                // a sink that throws is ignored
            }
        }
    }
}
