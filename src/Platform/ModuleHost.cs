// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// ModuleHost (migration design 1.3, D-M1-01, D-M1-02, D-M1-10; infra.md 3.1.2-3.1.5; batch B3b): installs the listed modules of
// ModuleTable in parts.json order, each in one HookHub transaction, forwards the DCCM frame and game-init events to the
// modules that take them, and logs one terminal line per module. Pure (no game, DCCM or Serilog type); the DCCM side is
// src/Platform/Dccm/ (Install(ModBase), the Serilog sink, the IOnGameInit receiver).
//
// Install (once per process, game thread, never throws into DCCM):
//   1. "start: modules=<n> dll=<sha256> build=<build>", the switch notes of SwitchTable (B2 texts), "experiments: ..." when
//      an inner setting is set, then the QA arming
//      (FaultGate gate fault by part AND gate owner, gap G2-B3-2; LastStep stall), the counter layout and the transpiler
//      rows (HookHub.Configure).
//   2. TC_MODULES_DISABLE / COOP_PACK_DISABLE = 1: "all modules switched off by <VAR>[ (alias of TC_MODULES_DISABLE)]"
//      and nothing else (no module runs, no summary), as the pack (PackHost.cs:62).
//   3. Pre-pass, before any module runs: Off (its switch or an alias is "1"), else NotBuilt (Create == null), else Failed
//      (module-owned GameProxy members missing, or the build data a built module needs is missing), else Pending. So an
//      earlier module that asks Present() about a later one sees exactly the PackParts.Present answer.
//   4. Rows in table order: Off -> "<Part> switched off by <VAR>[ (alias of <TC_X>)]" (B2 text); NotBuilt -> "<Part> not
//      built"; Failed -> "<Part> <ver> failed: <why>"; Pending -> HookHub.Begin, Create(ctx), Initialize(), the QA
//      fail-after (TC_QA_MODULE_FAIL_AFTER, any module), HookHub.Commit (adoption scan, transpiler decisions), then
//      "<Part> <ver> installed in <ms> ms: harmony=.. transpilers=.. hooks=.. adopted=.." (or "deferred to game init" for
//      the game-init row), or on any failure HookHub.Rollback, IRollbackAware.AfterRollback and "<Part> <ver> failed:
//      <msg>; rollback complete (k/n steps)" / "...; rollback incomplete (k/n steps; first failed: <step>)".
//   5. The frame list (Installed frame rows) and the game-init list (Deferred rows) in table order, then "summary:
//      installed=.. deferred=.. off=.. failed=.. notBuilt=.. totalMs=.. harmony=.. transpilers=.. hooks=.. adopted=..
//      rerunMismatch=..[; rollback incomplete; restart recommended]".
// A second Install logs "install called again: ignored (modules install once per process)".
// Frame(dt) (first statement of ModEntry.OnFrameUpdate, D-M1-02): each Installed frame module whose module gate is not
// tripped gets OnFrameUpdate, then gate.Ok(); an exception is gate.Fail("frame", e) ("<Part> frame fault: <msg>", "<Part>
// frame switched off for this session after <n> faults", the FaultGate texts of B2, Standard policy 8/64). TC_QA_FAULT=
// <Part>@frame makes that module's forwarder throw. No allocation per frame. Every 5 s: changed key count and total hits
// (per-key DeltaLines with COOP_PROBE=1); with COOP_PROBE=1 every 30 s and at process exit:
// twincells-counters.tsv (PatchCounters.TableLines) and twincells-hookhub-install.tsv (HookHub.InstallLines; rewritten
// with the table, so the late installs of Opt and the game-init installs are in it). After an all-off Install neither
// (M1 B3 fixes round 2: Frame and the exit write do nothing, as the pack, PackHost.cs:62).
// GameInit() (GameInitReceiver, once): "game init: deferred=<n>", then each Deferred module's OnGameInit in a reopened
// HookHub transaction: "<Part> installed at game init in <ms> ms: <counts>" or "<Part> failed at game init: <msg>;
// rollback ..." (also when HookHub.Begin itself throws: "<Part> failed at game init: host error: <msg>; rollback ...",
// M1 B3 fixes round 2). TC_QA_FAULT=<Part>@gameinit makes that call throw. A second delivery logs "game init again:
// ignored".
// Module scope: every call into a module (Create, Initialize, AfterRollback, OnFrameUpdate, OnGameInit) runs inside
// FaultGate.EnterModule(<row>), so a FaultGate the module constructs there belongs to it (gap G2-B3-2). A gate with the
// armed TC_QA_FAULT owner constructed outside every module call is not armed; FaultGate.QaNote prints one note for it
// (M1 B3 fixes round 1), and one for a gate of that owner built during another module's call (M1 B3 fixes round 2).
// Test seam (1.3): InstallForTest(table, ids, sink, overrides) runs the same steps for the listed rows only (the others
// are NotBuilt and print nothing); TwinCells.Tests.Parts (G10 now, G9's bound suites from B5) reaches it through the one
// InternalsVisibleTo of TwinCells.dll. The line texts are listed in docs/log-grammar.md (D-M1-31).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using TwinCells.Diagnostics;

namespace TwinCells.Platform
{
    public static partial class ModuleHost
    {
        /// <summary>The prefix of ModuleHost's lines (the same as SwitchTable's notes).</summary>
        public const string LogPrefix = SwitchTable.LogPrefix;

        /// <summary>File name of the counter table written with COOP_PROBE=1 (coremod/logs).</summary>
        public const string CountersFile = "twincells-counters.tsv";

        /// <summary>File name of the install list written with COOP_PROBE=1 (coremod/logs).</summary>
        public const string InstallListFile = "twincells-hookhub-install.tsv";

        /// <summary>Resource names of the build data (build/transpilers.tsv rows and the parts pass's patch-methods lines).</summary>
        public const string TranspilersResource = "TwinCells.Transpilers.tsv";

        public const string PatchMethodsResource = "TwinCells.PatchMethods.tsv";

        private const int DeltaSeconds = 5;
        private const int TableSeconds = 30;

        private sealed class Slot
        {
            public ModuleRow Row = null!;
            public ModuleState State;
            public bool Listed;
            public volatile bool FrameEnabled = true;
            public ModuleInstance? Instance;
            public FaultGate Gate = null!;
            public HookHubCommit? Commit;
        }

        private sealed class Run
        {
            public Slot[] Slots = Array.Empty<Slot>();
            public Slot[] FrameSlots = Array.Empty<Slot>();
            public IModuleLogSink Log = null!;
            public SwitchSnapshot Switches = null!;
            public Func<long> Clock = Stopwatch.GetTimestamp;
            public Action<string, IReadOnlyList<string>>? WriteFile;
            public string? DataRoot;
            public bool GameInitDone;
            public bool RollbackIncomplete;
            public long NextDelta;
            public long NextTable;
            public long? FirstFrameAliasGeneration;
            public int QaFrameRow;
            public int QaGameInitRow;
            public volatile PadEvidence Pad = new(default, default, default, PadInstallState.None);
        }

        internal enum PadInstallState { None, Pending, Ready, Failed }
        private sealed record PadEvidence(PadFeedback Active, PadFeedback Observed, PadFeedback Detected, PadInstallState State);

        /// <summary>Where Install takes its inputs from (the DCCM side builds it; tests use TestOverrides).</summary>
        internal sealed class HostInputs
        {
            public Func<string, string?> Environment = _ => null;
            public string Dll = "unknown";
            public string Build = "unknown";
            public string? DataRoot;
            public IReadOnlyList<TranspilerRow> Transpilers = Array.Empty<TranspilerRow>();
            public PatchCounterLayout Layout = PatchCounterLayout.Empty;
            public IReadOnlyList<string> MissingBuildData = Array.Empty<string>();
            public IReadOnlyDictionary<ModuleId, int> MissingProxyMembers = new Dictionary<ModuleId, int>();
            public Func<long> Clock = Stopwatch.GetTimestamp;
            public Action<string, IReadOnlyList<string>>? WriteFile;
        }

        private static readonly object s_gate = new object();
        private static volatile Run? s_run;
        internal static SwitchSnapshot? ActiveSwitches => s_run?.Switches;
        internal static Func<(long Generation, bool CanCertify, long ChannelFallbacks)>? ReadAliasObserver;
        private static bool s_installed;

        /// <summary>The answer of EnvironmentPins.FileMatches while an InstallForTest run sets it (TestOverrides.FileMatches);
        /// null otherwise. The pinned-file check of D-M1-08 (src/Startup/EnvironmentPins.Files.cs, batch B3c) consults it
        /// first.</summary>
        internal static Func<string, bool>? FileMatchesOverride { get; private set; }

        // ---------------------------------------------------------------- queries
        /// <summary>The state of a module in this process (NotBuilt before Install ran).</summary>
        public static ModuleState StateOf(ModuleId id)
        {
            if (!ModuleTable.IsDefined(id))
                throw new ArgumentOutOfRangeException(nameof(id), (int)id, "not a module");
            var run = s_run;
            return run == null ? ModuleState.NotBuilt : run.Slots[(int)id - 1].State;
        }

        /// <summary>Pending, Installed or Deferred: exactly the pack's PackParts.Present rule (PackParts.cs:61-65).</summary>
        public static bool Present(ModuleId id)
        {
            var s = StateOf(id);
            return s == ModuleState.Pending || s == ModuleState.Installed || s == ModuleState.Deferred;
        }

        // M1 B10b (migration design D-M1-17): the two transitional cross-part lookups of B8a are deleted. Parts 7, 10, 16, 17, 25,
        // 28 and 30 read CoopSyncFixes (part 19) typed: Present(ModuleId.SyncFixes) ? typeof(CoopSyncFixes) : null where Alpha2
        // used PackParts.FindType, typeof(CoopSyncFixes) where it scanned the loaded assemblies (X3, X4). G6 -M1Exit and
        // G-PARITY -M1Exit forbid the two names from here on.

        // ---------------------------------------------------------------- install
        /// <summary>The production install (src/Platform/Dccm calls it with the process inputs). Returns false when an
        /// earlier call already installed (the second call only logs that).</summary>
        internal static bool InstallOnce(HostInputs inputs, IModuleLogSink log)
        {
            lock (s_gate)
            {
                if (s_installed)
                {
                    Say(log, false, "install called again: ignored (modules install once per process)");
                    return false;
                }

                s_installed = true;
            }

            var ids = new ModuleId[ModuleTable.Count];
            for (int i = 0; i < ids.Length; i++)
                ids[i] = (ModuleId)(i + 1);
            InstallCore(ModuleTable.Rows, ids, log, inputs);
            return true;
        }

        /// <summary>The test seam of migration design 1.3: the same pre-pass, switch reading, HookHub transactions and rollback
        /// for the listed rows of <paramref name="table"/> (31 rows in order, for example the code table with stub Create
        /// methods). Clears the state of an earlier run first (HookHub journals, counters, QA arming, LastStep).</summary>
        internal static void InstallForTest(IReadOnlyList<ModuleRow> table, ModuleId[] ids, IModuleLogSink sink, TestOverrides? overrides)
        {
            if (table == null)
                throw new ArgumentNullException(nameof(table));
            if (ids == null)
                throw new ArgumentNullException(nameof(ids));
            if (sink == null)
                throw new ArgumentNullException(nameof(sink));
            if (table.Count != ModuleTable.Count)
                throw new ArgumentException("the table has " + table.Count.ToString(CultureInfo.InvariantCulture) + " rows, not " + ModuleTable.Count.ToString(CultureInfo.InvariantCulture), nameof(table));
            for (int i = 0; i < table.Count; i++)
                if (table[i] == null || table[i].Number != i + 1)
                    throw new ArgumentException("row " + (i + 1).ToString(CultureInfo.InvariantCulture) + " is missing or out of order", nameof(table));
            foreach (var id in ids)
                if (!ModuleTable.IsDefined(id))
                    throw new ArgumentOutOfRangeException(nameof(ids), (int)id, "not a module");
            var o = overrides ?? new TestOverrides();
            ResetForTest();
            FileMatchesOverride = o.FileMatches;
            // M1 B5a: the breadcrumb rows of this run (null = production; ResetForTest restored them)
            if (o.BreadcrumbRows != null)
                HookHub.BreadcrumbRows = o.BreadcrumbRows;
            var inputs = new HostInputs
            {
                Environment = o.Environment ?? (_ => null),
                Dll = o.Dll,
                Build = o.Build,
                DataRoot = o.DataRoot,
                Transpilers = o.Transpilers ?? Array.Empty<TranspilerRow>(),
                Layout = o.Layout ?? PatchCounterLayout.Empty,
                MissingBuildData = o.MissingBuildData ?? Array.Empty<string>(),
                MissingProxyMembers = o.MissingProxyMembers ?? new Dictionary<ModuleId, int>(),
                Clock = o.Clock ?? Stopwatch.GetTimestamp,
                WriteFile = o.WriteFile,
            };
            InstallCore(table, ids, sink, inputs);
        }

        /// <summary>Forgets the run (tests): HookHub journals and slots, counters, QA arming, LastStep, the FileMatches
        /// override. Installed Harmony patches are not touched.</summary>
        internal static void ResetForTest()
        {
            lock (s_gate)
            {
                s_run = null;
                s_installed = false;
            }

            FileMatchesOverride = null;
            HookHub.ResetForTest();
            PatchCounters.Configure(PatchCounterLayout.Empty, false);
            FaultGate.ArmQa(null);
            FaultGate.QaNote = null;
            LastStep.Log = null;
            LastStep.Reset();
        }

        private static void InstallCore(IReadOnlyList<ModuleRow> table, ModuleId[] ids, IModuleLogSink log, HostInputs inputs)
        {
            var watch = Stopwatch.StartNew();
            Run? run = null;
            try
            {
                // Read switches once. Forwarded QA faults still require the corresponding module event (G2-B3-2).
                var snapshot = SwitchTable.Read(inputs.Environment, (row, kind) => QaFaultFits(table, row, kind),
                    ids.Contains(ModuleId.CoopGuide));
                var listed = new bool[ModuleTable.Count];
                foreach (var id in ids)
                    listed[(int)id - 1] = true;
                int listedCount = listed.Count(x => x);
                Say(log, false, "start: modules=" + listedCount.ToString(CultureInfo.InvariantCulture) + " dll=" + inputs.Dll + " build=" + inputs.Build);

                foreach (var note in snapshot.Notes)
                    Say(log, false, note);
                if (snapshot.Experiments != null)
                    Say(log, false, snapshot.Experiments);
                LastStep.Log = line => Say(log, false, line);
                LastStep.Arm(snapshot);
                FaultGate.QaNote = line => Say(log, false, line);
                FaultGate.ArmQa(snapshot);
                PatchCounters.Configure(inputs.Layout, snapshot.CountersDisabled);
                HookHub.Configure(inputs.Transpilers, line => SayHub(log, line));

                run = new Run
                {
                    Log = log,
                    Switches = snapshot,
                    Clock = inputs.Clock,
                    WriteFile = inputs.WriteFile,
                    DataRoot = inputs.DataRoot,
                    QaFrameRow = snapshot.Probe && snapshot.Fault != null && snapshot.Fault.Kind == QaFaultKind.Frame ? snapshot.Fault.Row : 0,
                    QaGameInitRow = snapshot.Probe && snapshot.Fault != null && snapshot.Fault.Kind == QaFaultKind.GameInit ? snapshot.Fault.Row : 0,
                };
                var slots = new Slot[ModuleTable.Count];
                for (int i = 0; i < slots.Length; i++)
                    slots[i] = new Slot { Row = table[i], Listed = listed[i], State = ModuleState.NotBuilt };
                run.Slots = slots;
                long now = inputs.Clock();
                run.NextDelta = now + DeltaSeconds * Stopwatch.Frequency;
                run.NextTable = now + TableSeconds * Stopwatch.Frequency;

                if (snapshot.AllOff)
                {
                    foreach (var s in slots)
                        if (s.Listed)
                            s.State = ModuleState.Off;
                    s_run = run;
                    Say(log, false, snapshot.AllOffLine!);
                    return;
                }

                // pre-pass (before any module runs)
                var why = new string?[slots.Length];
                foreach (var s in slots)
                {
                    if (!s.Listed)
                        continue;
                    int n = s.Row.Number;
                    if (snapshot.IsOff(n))
                        s.State = ModuleState.Off;
                    else if (!s.Row.Built)
                        s.State = ModuleState.NotBuilt;
                    else if (inputs.MissingProxyMembers.TryGetValue(s.Row.Id, out int missing) && missing > 0)
                    {
                        s.State = ModuleState.Failed;
                        why[n - 1] = "GameProxy members missing (" + missing.ToString(CultureInfo.InvariantCulture) + ")";
                    }
                    else if (inputs.MissingBuildData.Count > 0)
                    {
                        s.State = ModuleState.Failed;
                        why[n - 1] = "build data missing (" + string.Join(", ", inputs.MissingBuildData) + ")";
                    }
                    else
                        s.State = ModuleState.Pending;
                }

                s_run = run;

                // rows in table order
                foreach (var s in slots)
                {
                    if (!s.Listed)
                        continue;
                    switch (s.State)
                    {
                        case ModuleState.Off:
                            Say(log, false, snapshot.OffLine(s.Row.Number));
                            break;
                        case ModuleState.NotBuilt:
                            Say(log, false, s.Row.Name + " not built");
                            break;
                        case ModuleState.Failed:
                            Say(log, true, s.Row.Name + " " + s.Row.Version + " failed: " + why[s.Row.Number - 1]);
                            break;
                        default:
                            InstallOne(run, s, snapshot);
                            break;
                    }
                }

                lock (s_gate)
                    RefreshFrameSlots(run);
                Say(log, false, Summary(run, watch.ElapsedMilliseconds));
            }
            catch (Exception e)
            {
                try
                {
                    Say(log, true, "host error: " + e.GetType().Name + ": " + FaultGate.Innermost(e));
                }
                catch
                {
                    // never throw into DCCM
                }
            }
        }

        private static bool QaFaultFits(IReadOnlyList<ModuleRow> table, int row, QaFaultKind kind)
        {
            if (row < 1 || row > table.Count)
                return false;
            var events = table[row - 1].Events;
            return kind switch
            {
                QaFaultKind.Frame => events == ModuleEvents.Frame,
                QaFaultKind.GameInit => events == ModuleEvents.GameInit,
                _ => true,
            };
        }

        private static void InstallOne(Run run, Slot s, SwitchSnapshot snapshot)
        {
            var row = s.Row;
            var gate = FaultGate.ForModule(row);
            gate.Sink = line => Say(run.Log, true, line);
            s.Gate = gate;
            var watch = Stopwatch.StartNew();
            Exception? error = null;
            try
            {
                HookHub.Begin(row.Id);
            }
            catch (Exception e)
            {
                s.State = ModuleState.Failed;
                Say(run.Log, true, row.Name + " " + row.Version + " failed: host error: " + FaultGate.Innermost(e));
                return;
            }

            int previous = FaultGate.EnterModule(row.Number);
            try
            {
                var ctx = new ModuleContext(row, run.DataRoot, line => Say(run.Log, false, line));
                var instance = row.Create!(ctx) ?? throw new InvalidOperationException("Create returned no module");
                s.Instance = instance;
                CheckShape(row, instance);
                instance.Initialize();
                var failAfter = snapshot.Probe ? snapshot.FailAfter : null;
                if (failAfter != null && failAfter.Row == row.Number)
                    throw new InvalidOperationException("QA fault injection (" + failAfter.Name + ")");
            }
            catch (Exception e)
            {
                error = e;
            }
            finally
            {
                FaultGate.ExitModule(previous);
            }

            HookHubCommit? commit = null;
            try
            {
                commit = HookHub.Commit(row.Id);
            }
            catch (Exception e)
            {
                error ??= e;
            }

            if (error == null && commit != null && commit.Ok)
            {
                s.Commit = commit;
                if (row.Events == ModuleEvents.GameInit)
                {
                    s.State = ModuleState.Deferred;
                    Say(run.Log, false, row.Name + " " + row.Version + " deferred to game init");
                }
                else
                {
                    s.State = ModuleState.Installed;
                    Say(run.Log, false, row.Name + " " + row.Version + " installed in " + watch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms: " + commit.Counts);
                }

                return;
            }

            string message = error != null ? FaultGate.Innermost(error) : commit!.Failure!;
            s.State = ModuleState.Failed;
            Say(run.Log, true, row.Name + " " + row.Version + " failed: " + message + "; " + RollBack(run, s));
        }

        // The calls a module gives must fit its row's events (a porting mistake fails the module, never the host).
        private static void CheckShape(ModuleRow row, ModuleInstance instance)
        {
            if ((instance.Frame != null) != (row.Events == ModuleEvents.Frame))
                throw new InvalidOperationException(row.Events == ModuleEvents.Frame
                    ? "a frame module without OnFrameUpdate"
                    : "OnFrameUpdate given for a module without frame forwarding");
            if ((instance.GameInit != null) != (row.Events == ModuleEvents.GameInit))
                throw new InvalidOperationException(row.Events == ModuleEvents.GameInit
                    ? "a game-init module without OnGameInit"
                    : "OnGameInit given for a module without a game-init event");
        }

        // HookHub.Rollback, then IRollbackAware.AfterRollback (in the module's scope); returns the rollback text
        private static string RollBack(Run run, Slot s)
        {
            string text;
            try
            {
                var rb = HookHub.Rollback(s.Row.Id);
                text = rb.Text;
                if (!rb.Complete)
                    run.RollbackIncomplete = true;
            }
            catch (Exception e)
            {
                run.RollbackIncomplete = true;
                text = "rollback incomplete (0/0 steps; first failed: host error: " + FaultGate.Innermost(e) + ")";
            }

            if (s.Instance?.Entry is IRollbackAware aware)
            {
                int previous = FaultGate.EnterModule(s.Row.Number);
                try
                {
                    aware.AfterRollback();
                }
                catch (Exception e)
                {
                    run.RollbackIncomplete = true;
                    text += "; AfterRollback failed: " + FaultGate.Innermost(e);
                }
                finally
                {
                    FaultGate.ExitModule(previous);
                }
            }

            return text;
        }

        private static string Summary(Run run, long totalMs)
        {
            int installed = 0, deferred = 0, off = 0, failed = 0, notBuilt = 0, harmony = 0, transpilers = 0, hooks = 0, adopted = 0;
            foreach (var s in run.Slots)
            {
                if (!s.Listed)
                    continue;
                switch (s.State)
                {
                    case ModuleState.Installed: installed++; break;
                    case ModuleState.Deferred: deferred++; break;
                    case ModuleState.Off: off++; break;
                    case ModuleState.Failed: failed++; break;
                    case ModuleState.NotBuilt: notBuilt++; break;
                }

                if (s.Commit != null && (s.State == ModuleState.Installed || s.State == ModuleState.Deferred))
                {
                    harmony += s.Commit.Harmony;
                    transpilers += s.Commit.Transpilers;
                    hooks += s.Commit.Hooks;
                    adopted += s.Commit.Adopted;
                }
            }

            return "summary: installed=" + N(installed) + " deferred=" + N(deferred) + " off=" + N(off) + " failed=" + N(failed) + " notBuilt=" + N(notBuilt) +
                   " totalMs=" + totalMs.ToString(CultureInfo.InvariantCulture) + " harmony=" + N(harmony) + " transpilers=" + N(transpilers) + " hooks=" + N(hooks) +
                   " adopted=" + N(adopted) + " rerunMismatch=" + N(HookHub.RerunMismatch) + (run.RollbackIncomplete ? "; rollback incomplete; restart recommended" : string.Empty);
        }

        // ---------------------------------------------------------------- frame (D-M1-02)
        // Hardware-dependent rows can change their membership on an edge, without adding a branch to frame dispatch.
        internal static void SetFrameEnabled(ModuleId id, bool enabled)
        {
            var run = s_run;
            if (run == null)
                return;
            var slot = run.Slots[(int)id - 1];
            if (slot.FrameEnabled == enabled)
                return;
            slot.FrameEnabled = enabled;
            if (slot.State == ModuleState.Installed)
                RefreshFrameSlots(run);
        }

        internal static bool ReleaseLateHooks(ModuleId id, bool native) => HookHub.UndoLate(id, native).Complete;

        internal static void SetPadCapability(PadFeedback features, PadInstallState? state = null)
        {
            var run = s_run;
            if (run == null)
                return;
            var prior = run.Pad;
            run.Pad = new(features, state == PadInstallState.Ready ? prior.Observed | features : prior.Observed,
                prior.Detected | features, state ?? prior.State);
        }

        private static void RefreshFrameSlots(Run run)
        {
            Slot[] prior, next;
            do
            {
                prior = Volatile.Read(ref run.FrameSlots);
                next = run.Slots.Where(s => s.FrameEnabled && s.State == ModuleState.Installed &&
                    s.Row.Events == ModuleEvents.Frame && s.Instance?.Frame != null).ToArray();
            }
            while (!ReferenceEquals(Interlocked.CompareExchange(ref run.FrameSlots, next, prior), prior));
        }

        /// <summary>The first statement of ModEntry.OnFrameUpdate: forwards the frame to the installed frame modules (table
        /// order), then the counter cadence. A no-op before Install and after an all-off Install (M1 B3 fixes round 2: no
        /// counter line and no QA file either, as the pack did nothing, PackHost.cs:62); with nothing installed only the
        /// counter cadence runs.</summary>
        public static void Frame(double dt)
        {
            var run = s_run;
            if (run == null || run.Switches.AllOff)
                return;
            PatchCounters.BindFrameWriter();
            var frames = Volatile.Read(ref run.FrameSlots);
            if (run.Switches.Probe && !run.FirstFrameAliasGeneration.HasValue && ReadAliasObserver is { } read)
                run.FirstFrameAliasGeneration = read().Generation;
            for (int i = 0; i < frames.Length; i++)
            {
                var s = frames[i];
                if (s.State != ModuleState.Installed || s.Gate.Tripped)
                    continue;
                int previous = FaultGate.EnterModule(s.Row.Number);
                try
                {
                    if (run.QaFrameRow == s.Row.Number)
                        throw new InvalidOperationException("QA fault injection (" + SwitchTable.QaFaultName + "=" + s.Row.Name + "@frame)");
                    s.Instance!.Frame!(dt);
                    s.Gate.Ok();
                }
                catch (Exception e)
                {
                    s.Gate.Fail("frame", e);
                }
                finally
                {
                    FaultGate.ExitModule(previous);
                }
            }

            long now = run.Clock();
            if (now >= run.NextDelta)
            {
                run.NextDelta = now + DeltaSeconds * Stopwatch.Frequency;
                LogCounterDeltas(run);
            }

            if (run.Switches.Probe && now >= run.NextTable)
            {
                run.NextTable = now + TableSeconds * Stopwatch.Frequency;
                WriteProbeFiles(run);
            }
        }

        private static void LogCounterDeltas(Run run)
        {
            try
            {
                if (run.Switches.Probe)
                {
                    foreach (var line in PatchCounters.DeltaLines(20))
                        SayHub(run.Log, line);
                }
                else if (PatchCounters.DeltaSummary() is string summary)
                    SayHub(run.Log, summary);
                ReportAliasObserver(run);
            }
            catch
            {
                // counters never break a frame
            }
        }

        private static void ReportAliasObserver(Run run)
        {
            if (run.FirstFrameAliasGeneration is long first && ReadAliasObserver is { } read)
            {
                var (current, canCertify, channelFallbacks) = read();
                SayHub(run.Log, $"mob alias observer post-start notifications={current - first} generation={current} canCertify={canCertify} channelFallbacks={channelFallbacks}");
            }
        }

        private static void WriteProbeFiles(Run run)
        {
            var write = run.WriteFile;
            if (write == null)
                return;
            try
            {
                var pad = run.Pad;
                string capability = $"# dualsense\t{(byte)pad.Active}\t{(byte)pad.Observed}\t{(byte)pad.Detected}\t{pad.State}";
                write(CountersFile, PatchCounters.TableLines(capability));
                write(InstallListFile, HookHub.InstallLines(capability));
            }
            catch
            {
                // a QA file never breaks a frame
            }
        }


        /// <summary>Process exit (src/Platform/Dccm): with COOP_PROBE=1 the counter table and the install list once more
        /// (never after an all-off Install, M1 B3 fixes round 2).</summary>
        internal static void AtExit()
        {
            var run = s_run;
            if (run != null && run.Switches.Probe && !run.Switches.AllOff)
            {
                ReportAliasObserver(run);
                WriteProbeFiles(run);
            }
        }

        // ---------------------------------------------------------------- game init (GameInitReceiver)
        /// <summary>DCCM's IOnGameInit (GameInitReceiver): installs the deferred modules once, each in a reopened HookHub
        /// transaction. Never throws.</summary>
        internal static void GameInit()
        {
            var run = s_run;
            if (run == null)
                return;
            try
            {
                lock (s_gate)
                {
                    if (run.GameInitDone)
                    {
                        Say(run.Log, false, "game init again: ignored");
                        return;
                    }

                    run.GameInitDone = true;
                }

                var deferred = run.Slots.Where(s => s.State == ModuleState.Deferred).ToList();
                Say(run.Log, false, "game init: deferred=" + N(deferred.Count));
                foreach (var s in deferred)
                    InstallAtGameInit(run, s);
            }
            catch (Exception e)
            {
                try
                {
                    Say(run.Log, true, "host error: " + e.GetType().Name + ": " + FaultGate.Innermost(e));
                }
                catch
                {
                    // never throw into DCCM
                }
            }
        }

        private static void InstallAtGameInit(Run run, Slot s)
        {
            var row = s.Row;
            var watch = Stopwatch.StartNew();
            Exception? error = null;
            try
            {
                HookHub.Begin(row.Id);
            }
            catch (Exception e)
            {
                // M1 B3 fixes round 2 (verifier finding "HookHub.Begin throws at game init: Failed but keeps its Initialize
                // patches"): as every other failure, the module is rolled back (its committed journal) and AfterRollback runs
                s.State = ModuleState.Failed;
                Say(run.Log, true, row.Name + " failed at game init: host error: " + FaultGate.Innermost(e) + "; " + RollBack(run, s));
                return;
            }

            int previous = FaultGate.EnterModule(row.Number);
            try
            {
                if (run.QaGameInitRow == row.Number)
                    throw new InvalidOperationException("QA fault injection (" + SwitchTable.QaFaultName + "=" + row.Name + "@gameinit)");
                s.Instance!.GameInit!();
            }
            catch (Exception e)
            {
                error = e;
            }
            finally
            {
                FaultGate.ExitModule(previous);
            }

            HookHubCommit? commit = null;
            try
            {
                commit = HookHub.Commit(row.Id);
            }
            catch (Exception e)
            {
                error ??= e;
            }

            if (error == null && commit != null && commit.Ok)
            {
                s.Commit = commit;
                s.State = ModuleState.Installed;
                Say(run.Log, false, row.Name + " installed at game init in " + watch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms: " + commit.Counts);
                return;
            }

            s.State = ModuleState.Failed;
            string message = error != null ? FaultGate.Innermost(error) : commit!.Failure!;
            Say(run.Log, true, row.Name + " failed at game init: " + message + "; " + RollBack(run, s));
        }

        // ---------------------------------------------------------------- build data
        /// <summary>Reads the build data resources through <paramref name="open"/> (null = the resource is absent): the
        /// transpiler rows of build/transpilers.tsv and the counter layout of the parts pass's patch-methods lines. An absent
        /// resource gives no rows / the empty layout and is named in <paramref name="missing"/>; a malformed one throws.</summary>
        internal static void ReadBuildData(Func<string, IReadOnlyList<string>?> open, out IReadOnlyList<TranspilerRow> transpilers,
                                           out PatchCounterLayout layout, out IReadOnlyList<string> missing)
        {
            var absent = new List<string>();
            var rows = new List<TranspilerRow>();
            var tLines = open(TranspilersResource);
            if (tLines == null)
                absent.Add(TranspilersResource);
            else
            {
                foreach (var raw in tLines)
                {
                    var l = raw?.TrimEnd('\r') ?? string.Empty;
                    if (l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal))
                        continue;
                    if (!TranspilerRow.TryParse(l, out var r, out var error))
                        throw new FormatException(TranspilersResource + ": " + error);
                    rows.Add(r!);
                }
            }

            var pLines = open(PatchMethodsResource);
            if (pLines == null)
            {
                absent.Add(PatchMethodsResource);
                layout = PatchCounterLayout.Empty;
            }
            else
                layout = PatchCounterLayout.Parse(pLines);

            transpilers = rows;
            missing = absent;
        }

        // ---------------------------------------------------------------- lines
        private static void Say(IModuleLogSink log, bool warn, string text)
        {
            try
            {
                if (warn)
                    log.Warn(LogPrefix + text);
                else
                    log.Info(LogPrefix + text);
            }
            catch
            {
                // a sink that throws is ignored
            }
        }

        private static void SayHub(IModuleLogSink log, string text)
        {
            try
            {
                log.Info(HookHub.LogPrefix + text);
            }
            catch
            {
                // a sink that throws is ignored
            }
        }

        private static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
    }
}
