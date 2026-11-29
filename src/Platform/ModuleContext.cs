// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The module contract of ModuleHost (migration design 1.3; infra.md 3.1.1, 3.1.3; batch B3b). Pure: no game, DCCM, Serilog or
// Harmony type, so tests/offline/platform and G9's platform suite compile it with the rest of src/Platform. The DCCM side
// (the production Install(ModBase), the Serilog sink, the IOnGameInit receiver) is in src/Platform/Dccm/.
//   * ModuleRow.Create (ModuleTable.cs) is one static method per row that news the part's entry type and returns a
//     ModuleInstance: the entry object plus its typed calls (Initialize, and OnFrameUpdate / OnGameInit for the frame and
//     game-init rows). Typed delegates made inside that one method keep the JIT isolation of infra 3.1.1 (a type-load or
//     JIT failure surfaces when ModuleHost invokes the delegate, inside its try/catch) and need no interface on the entry
//     type, so a ported entry keeps its Alpha2 shape minus ModBase (class ENTRY of G-PARITY).
//   * ModuleContext: Id, Name (the Alpha2 part name), Version (parts.json), DataRoot (TwinCells' ModInfo.ModDataRoot; the
//     D-M1-16 fallback to an old CoopPack / CoopPadFix marker is part 27's and lands with it in B7) and Log.
//     M1 B7b (D-M1-16; migration design 1.3; port review 2.8, 2.9): only part 27 (CoopPadFix) reads a data root, for its
//     D-pad decision marker CoopPadFix.state. Its context passes TwinCells' data root, except when TwinCells' marker is
//     absent and an old marker exists in the sibling folder CoopPack (the Alpha2 pack) or CoopPadFix (the standalone part)
//     of coremod\data: then it passes that old folder, CoopPack first (PadMarkerRoot). The part reads the old marker there
//     (a present marker decides kept-marker, which writes nothing), so an upgrader whose D-pad option is 2 on purpose is not
//     migrated to 0 again. Every other row gets TwinCells' data root unchanged; a null or empty root stays as it is.
//   * IRollbackAware: an entry that must reset state after HookHub rolled it back (CSF's RepairInitializationComplete,
//     1.4 item 5) implements it; ModuleHost calls AfterRollback once, after the rollback.
//   * IModuleLogSink: where ModuleHost writes its lines (whole lines, prefix included). Production: the TwinCells Serilog
//     logger; G10 and the offline tests: a list.
//   * TestOverrides: the inputs InstallForTest takes instead of the process (1.3 "Test install seam"): the switch
//     environment, module-owned GameProxy members reported missing, the FileMatches answer, the build data, the clock and
//     the file writer.
using System;
using System.Collections.Generic;

namespace TwinCells.Platform
{
    /// <summary>The per-module data ModuleHost hands to a module's Create method.</summary>
    public sealed class ModuleContext
    {
        private readonly Action<string> _log;

        internal ModuleContext(ModuleRow row, string? dataRoot, Action<string> log)
            : this(row, dataRoot, log, System.IO.File.Exists)
        {
        }

        /// <summary>M1 B7b: the constructor with the file test of the D-M1-16 fallback (tests pass a stand-in).</summary>
        internal ModuleContext(ModuleRow row, string? dataRoot, Action<string> log, Func<string, bool> fileExists)
        {
            Id = row.Id;
            Name = row.Name;
            Version = row.Version;
            DataRoot = row.Id == ModuleId.Pad ? PadMarkerRoot(dataRoot, fileExists) : dataRoot;
            _log = log;
        }

        /// <summary>M1 B7b (D-M1-16): the file name of part 27's D-pad decision marker (PadFixRules.StateFileName in
        /// parts/27-Pad/PadFixRules.cs; G10 install-once checks that both are equal).</summary>
        internal const string PadMarkerFile = "CoopPadFix.state";

        /// <summary>M1 B7b (D-M1-16): the old data folders, siblings of TwinCells' data root under coremod\data, whose marker
        /// part 27 reads when TwinCells' own is absent, in this order: the Alpha2 pack's folder (the guarded name CoopPack:
        /// build/gates/g6-allowlist.txt row of this file; src/Platform is compiled without src/Compat by the platform suites, so
        /// LegacyNames.Pack cannot be named here), then the standalone part's.</summary>
        internal static readonly string[] OldPadRoots = { "CoopPack", "CoopPadFix" };

        /// <summary>M1 B7b (D-M1-16): part 27's data root. <paramref name="dataRoot"/> (TwinCells' data root) when it is null
        /// or empty, when it holds <see cref="PadMarkerFile"/>, or when no old folder of <see cref="OldPadRoots"/> beside it
        /// holds one; else the first old folder that holds one. Never throws (a path that cannot be read keeps TwinCells'
        /// root); never writes.</summary>
        internal static string? PadMarkerRoot(string? dataRoot, Func<string, bool> fileExists)
        {
            if (string.IsNullOrEmpty(dataRoot) || fileExists == null)
                return dataRoot;
            try
            {
                if (fileExists(System.IO.Path.Combine(dataRoot, PadMarkerFile)))
                    return dataRoot;
                var parent = System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(dataRoot));
                if (string.IsNullOrEmpty(parent))
                    return dataRoot;
                foreach (var old in OldPadRoots)
                {
                    var root = System.IO.Path.Combine(parent, old);
                    if (fileExists(System.IO.Path.Combine(root, PadMarkerFile)))
                        return root;
                }
            }
            catch
            {
                // a path that cannot be read keeps TwinCells' data root
            }

            return dataRoot;
        }

        public ModuleId Id { get; }

        /// <summary>The Alpha2 part name (log and matrix name, D-M1-11).</summary>
        public string Name { get; }

        /// <summary>The part version of parts.json.</summary>
        public string Version { get; }

        /// <summary>TwinCells' data root (ModInfo.ModDataRoot), or null when ModuleHost has none (offline).</summary>
        public string? DataRoot { get; }

        /// <summary>Writes "[TwinCells.Modules] &lt;Part&gt;: &lt;text&gt;". Never throws.</summary>
        public void Log(string text)
        {
            try
            {
                _log(Name + ": " + (text ?? string.Empty));
            }
            catch
            {
                // a log line never breaks a module
            }
        }
    }

    /// <summary>What a module's Create method returns: the entry object and its typed calls.</summary>
    public sealed class ModuleInstance
    {
        public ModuleInstance(object entry, Action initialize, Action<double>? frame = null, Action? gameInit = null)
        {
            Entry = entry ?? throw new ArgumentNullException(nameof(entry));
            Initialize = initialize ?? throw new ArgumentNullException(nameof(initialize));
            Frame = frame;
            GameInit = gameInit;
        }

        /// <summary>The part's entry object.</summary>
        public object Entry { get; }

        /// <summary>The entry's Initialize (its HookHub installs run here, inside the module's transaction).</summary>
        public Action Initialize { get; }

        /// <summary>The entry's OnFrameUpdate (frame rows: SteamInvite, SyncFixes, BossOutro, BossTarget), or null.</summary>
        public Action<double>? Frame { get; }

        /// <summary>The entry's OnGameInit (the game-init row: ShrineDeath), or null.</summary>
        public Action? GameInit { get; }
    }

    /// <summary>An entry that resets its own state after HookHub rolled its module back (1.4 item 5).</summary>
    public interface IRollbackAware
    {
        void AfterRollback();
    }

    /// <summary>The state of a module in this process (infra.md 3.1.3).</summary>
    public enum ModuleState
    {
        /// <summary>Not run yet (the pre-pass found it on, built and verified).</summary>
        Pending,

        Installed,

        /// <summary>Initialized; its game-init install is still to come.</summary>
        Deferred,

        /// <summary>Its switch, an alias or the global switch is "1".</summary>
        Off,

        Failed,

        /// <summary>Its part is not ported yet (ModuleRow.Create is null), or InstallForTest did not list it.</summary>
        NotBuilt,
    }

    /// <summary>Receives ModuleHost's lines (whole lines, prefix included).</summary>
    public interface IModuleLogSink
    {
        void Info(string line);

        void Warn(string line);
    }

    /// <summary>A sink that keeps the lines (G10, the offline tests).</summary>
    public sealed class ListModuleLogSink : IModuleLogSink
    {
        private readonly object _gate = new object();
        private readonly List<string> _lines = new List<string>();

        public void Info(string line) => Add(line);

        public void Warn(string line) => Add(line);

        private void Add(string line)
        {
            lock (_gate)
                _lines.Add(line);
        }

        /// <summary>A copy of the lines so far, in order.</summary>
        public List<string> Lines
        {
            get
            {
                lock (_gate)
                    return new List<string>(_lines);
            }
        }
    }

    /// <summary>The inputs of ModuleHost.InstallForTest that replace the process (migration design 1.3).</summary>
    internal sealed class TestOverrides
    {
        /// <summary>The switch environment (null or empty = unset). Default: nothing set.</summary>
        public Func<string, string?>? Environment { get; set; }

        /// <summary>Module-owned GameProxy members reported missing, per module (the pre-pass fails exactly those).</summary>
        public IReadOnlyDictionary<ModuleId, int>? MissingProxyMembers { get; set; }

        /// <summary>The answer of EnvironmentPins.FileMatches while this run lasts (ModuleHost.FileMatchesOverride; the
        /// pinned-file check of D-M1-08 consults it first). Null = no override.</summary>
        public Func<string, bool>? FileMatches { get; set; }

        /// <summary>The transpiler rows (default: none).</summary>
        public IReadOnlyList<TranspilerRow>? Transpilers { get; set; }

        /// <summary>The counter layout (default: PatchCounterLayout.Empty).</summary>
        public PatchCounterLayout? Layout { get; set; }

        /// <summary>The build data resources that are missing (default: none).</summary>
        public IReadOnlyList<string>? MissingBuildData { get; set; }

        /// <summary>Monotonic clock in Stopwatch ticks for the 5 s / 30 s counter cadence. Default: Stopwatch.GetTimestamp.</summary>
        public Func<long>? Clock { get; set; }

        /// <summary>Receives the files ModuleHost writes with COOP_PROBE=1 (name, lines). Default: dropped.</summary>
        public Action<string, IReadOnlyList<string>>? WriteFile { get; set; }

        public string? DataRoot { get; set; }

        /// <summary>M1 B5a: HookHub's breadcrumb rows for this run (HookHub.Breadcrumbs.cs; G10 points them at stand-in
        /// targets). Null = the production rows of parts 1 and 2.</summary>
        public IReadOnlyList<BreadcrumbRow>? BreadcrumbRows { get; set; }

        /// <summary>The dll= value of the start line.</summary>
        public string Dll { get; set; } = "test";

        /// <summary>The build= value of the start line.</summary>
        public string Build { get; set; } = "test";
    }
}
