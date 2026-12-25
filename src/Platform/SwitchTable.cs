// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The module switch table of M1 (migration design 1.6; decisions D-M1-09, D-M1-10, D-M1-18; batch B2). One row per module
// (parts.json order, table 1.2): its ModuleId, its Alpha2 part name (the log and matrix name, D-M1-11), the canonical
// install-time switch TC_<X>_DISABLE, the aliases (the COOP_PACK_* row switch of the pack and the three promoted inner
// names of parts 1, 2 and 14), and the inner switches the part itself keeps reading (declared here for gate G11 only;
// SwitchTable never reads them). Plus the global switch, the QA switches, the internal and retired names,
// TC_PATCH_COUNTERS_DISABLE, TC_DIFFICULTY_DISABLE and (M2 BETA1 B4) TC_SHARED_LOOT_DISABLE. The harness side
// (offline verification) carries the same canonical names, aliases, part names and QA names.
//
// Rules (read once, at install, by ModuleHost in B3, through Read):
//   * Only the exact value "1" switches a module (or all modules) off, as in the pack (PackHost.cs:62, 77). Any other
//     value of a module switch is ignored and reported in a note.
//   * Precedence: the module is off when the canonical name or any alias is "1" (several names never turn it back on).
//     The off line names the canonical name when it is "1", else the first alias in table order that is "1", and then
//     its canonical name: "<Part> switched off by <VAR>[ (alias of <TC_X>)]". ModuleHost prints it after the prefix
//     "[TwinCells.Modules] " (LogPrefix); the harness checks that one line per switched-off module.
//   * QA switches act only with COOP_PROBE=1 (D-M1-10): TC_QA_MODULE_FAIL_AFTER=<Part> (alias COOP_QA_PACK_FAIL_AFTER),
//     TC_QA_FAULT=<Part>@frame|@gameinit|@gate:<gate>, TC_QA_STALL=<step>:<ms>. <Part> is an Alpha2 part name of this
//     table, <step> a breadcrumb id of LastStep. When the canonical QA name and its alias are both set and differ, the
//     canonical value wins and the alias is reported as ignored. Every armed QA switch gets one "QA armed: ..." note,
//     every ignored one a note with the reason.
//   * Retired names (COOP_PACK_SHARED_PROXY_DISABLE, COOP_QA_OPT_T3_SYMBOLIC, from M2 BETA1 B4 TC_QA_SHARED_LOOT and
//     from NET13 B56 COOP_COMBO_PARTB_DISABLE) are reported "ignored (retired)"; COOP_LOBBY_VERSION_DISABLE=1 is accepted and reported "VERSION removed" (D-M1-13).
//   * M2 BETA1 B4: Shared Loot is a player beta. The PAIR host may offer it unless TC_SHARED_LOOT_DISABLE=1 (the kill
//     switch; any other value is reported in a note) or all modules are off. It never depends on COOP_PROBE.
// Gate G11 reads the table through Describe() (the reading contract in build/gates/G11.ps1): one line per name,
// "<kind>\t<row>\t<NAME>", kind canonical|alias|inner|innerPrefix|qa|internal|retired, row 1..31, 'all' or '-'.
// A name that several parts read (COOP_SYNC_DISABLE_COLORS: parts 7, 10, 19; COOP_SYNC_DISABLE_BRANCHES: parts 19, 20) is
// declared once, as an inner name of the part that owns its family (19); the other parts list it in Reads.
// Ten Alpha2 part names are guarded names of gate G6 (src/Compat/LegacyNames.cs GuardedMods); their literals in this file
// are reviewed rows of build/gates/g6-allowlist.txt. No constant here is concatenated with a part name at compile time.
// Pure: no game, DCCM or Harmony type. tests/offline/platform/SwitchTableTests.cs runs it.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using TwinCells.Diagnostics;

namespace TwinCells.Platform
{
    /// <summary>One module row of the switch table.</summary>
    public sealed class SwitchRow
    {
        internal SwitchRow(int number, string moduleId, string part, string canonical, string[] aliases, string[] inner,
                           string[] innerPrefixes, string[] reads, string[] internals)
        {
            Number = number;
            ModuleId = moduleId;
            Part = part;
            Canonical = canonical;
            Aliases = Array.AsReadOnly(aliases);
            Inner = Array.AsReadOnly(inner);
            InnerPrefixes = Array.AsReadOnly(innerPrefixes);
            Reads = Array.AsReadOnly(reads);
            Internal = Array.AsReadOnly(internals);
        }

        /// <summary>1..31, module table order (the folder number parts/NN-ModuleId).</summary>
        public int Number { get; }

        /// <summary>The folder name after NN- (migration design table 1.2).</summary>
        public string ModuleId { get; }

        /// <summary>The Alpha2 part name: log and matrix name, and the &lt;Part&gt; of the QA switches.</summary>
        public string Part { get; }

        /// <summary>TC_&lt;X&gt;_DISABLE (row 14: TC_REVIVE_BOUNDARY_DISABLE).</summary>
        public string Canonical { get; }

        /// <summary>Install-time aliases in precedence order (promoted inner name first, then COOP_PACK_*).</summary>
        public IReadOnlyList<string> Aliases { get; }

        /// <summary>Inner switches the part reads itself (not read here).</summary>
        public IReadOnlyList<string> Inner { get; }

        /// <summary>Prefixes from which the part builds inner names at run time.</summary>
        public IReadOnlyList<string> InnerPrefixes { get; }

        /// <summary>Inner names this part also reads that another row declares.</summary>
        public IReadOnlyList<string> Reads { get; }

        /// <summary>Internal names of this row (never a switch).</summary>
        public IReadOnlyList<string> Internal { get; }
    }

    /// <summary>The resolved state of one module's install-time switch.</summary>
    public readonly struct ModuleSwitch
    {
        internal ModuleSwitch(int row, string canonical, bool off, string? by)
        {
            Row = row;
            Canonical = canonical;
            Off = off;
            By = by;
        }

        public int Row { get; }

        public string Canonical { get; }

        /// <summary>True when the canonical name or an alias is "1".</summary>
        public bool Off { get; }

        /// <summary>The name that switched it off (precedence: canonical, then aliases in table order); null when on.</summary>
        public string? By { get; }

        public bool ByAlias => By != null && !string.Equals(By, Canonical, StringComparison.Ordinal);
    }

    /// <summary>TC_QA_MODULE_FAIL_AFTER (or its alias), armed.</summary>
    public sealed class QaFailAfter
    {
        internal QaFailAfter(string name, string part, int row) { Name = name; Part = part; Row = row; }

        /// <summary>The variable whose value was used.</summary>
        public string Name { get; }

        public string Part { get; }

        public int Row { get; }
    }

    public enum QaFaultKind
    {
        Frame,
        GameInit,
        Gate,
    }

    /// <summary>TC_QA_FAULT, armed.</summary>
    public sealed class QaFault
    {
        internal QaFault(string part, int row, QaFaultKind kind, string? gate) { Part = part; Row = row; Kind = kind; Gate = gate; }

        public string Part { get; }

        public int Row { get; }

        public QaFaultKind Kind { get; }

        /// <summary>The FaultGate owner for <see cref="QaFaultKind.Gate"/>, else null.</summary>
        public string? Gate { get; }
    }

    /// <summary>TC_QA_STALL, armed.</summary>
    public sealed class QaStall
    {
        internal QaStall(string step, int milliseconds) { Step = step; Milliseconds = milliseconds; }

        public string Step { get; }

        public int Milliseconds { get; }
    }

    /// <summary>The switch values of one process, read once (SwitchTable.Read).</summary>
    public sealed class SwitchSnapshot
    {
        private readonly ModuleSwitch[] _modules;

        internal SwitchSnapshot(ModuleSwitch[] modules, string? allOffBy, bool probe, bool countersDisabled, QaFailAfter? failAfter,
                                QaFault? fault, QaStall? stall, List<string> notes, bool difficultyOff = false,
                                bool sharedLootLobby = false, string? sharedLootOffBy = null)
        {
            _modules = modules;
            AllOffBy = allOffBy;
            Probe = probe;
            CountersDisabled = countersDisabled;
            FailAfter = failAfter;
            Fault = fault;
            DifficultyOff = difficultyOff;
            SharedLootLobby = sharedLootLobby;
            SharedLootOffBy = sharedLootOffBy;
            Stall = stall;
            Notes = notes.AsReadOnly();
        }

        /// <summary>True when TC_MODULES_DISABLE or COOP_PACK_DISABLE is "1": no module installs.</summary>
        public bool AllOff => AllOffBy != null;

        public string? AllOffBy { get; }

        /// <summary>COOP_PROBE is "1" (a QA run): the QA switches may act.</summary>
        public bool Probe { get; }

        /// <summary>TC_PATCH_COUNTERS_DISABLE is "1".</summary>
        public bool CountersDisabled { get; }

        internal bool DifficultyOff { get; }

        /// <summary>M2 BETA1 B4: the PAIR host may offer Shared Loot (on unless TC_SHARED_LOOT_DISABLE=1 or all modules
        /// are off; COOP_PROBE plays no part).</summary>
        internal bool SharedLootLobby { get; }

        /// <summary>The name whose value 1 switched Shared Loot off (TC_SHARED_LOOT_DISABLE, else the all-off name), or
        /// null when it is on.</summary>
        internal string? SharedLootOffBy { get; }

        public QaFailAfter? FailAfter { get; }

        public QaFault? Fault { get; }

        public QaStall? Stall { get; }
        // 0 disables injection, -1 selects the deterministic burst pattern.
        internal int RxDrop { get; init; }

        /// <summary>"experiments: ..." with the effective value of every inner setting of row "-" that is set, or null.</summary>
        internal string? Experiments { get; init; }

        /// <summary>Log lines (after <see cref="SwitchTable.LogPrefix"/>) for ignored values, conflicts, retired names, the
        /// VERSION note and each QA switch (armed or ignored), in a fixed order.</summary>
        public IReadOnlyList<string> Notes { get; }

        /// <summary>The switch state of module row 1..31.</summary>
        public ModuleSwitch Module(int row)
        {
            if (row < 1 || row > _modules.Length)
                throw new ArgumentOutOfRangeException(nameof(row), row, "module row 1.." + _modules.Length);
            return _modules[row - 1];
        }

        public bool IsOff(int row) => Module(row).Off;

        /// <summary>"&lt;Part&gt; switched off by &lt;VAR&gt;[ (alias of &lt;TC_X&gt;)]" for a switched-off row.</summary>
        public string OffLine(int row)
        {
            var m = Module(row);
            if (!m.Off)
                throw new InvalidOperationException("module row " + row + " is not switched off");
            return SwitchTable.Rows[row - 1].Part + " switched off by " + m.By + (m.ByAlias ? " (alias of " + m.Canonical + ")" : string.Empty);
        }

        /// <summary>"all modules switched off by &lt;VAR&gt;[ (alias of TC_MODULES_DISABLE)]", or null when not all off.</summary>
        public string? AllOffLine => AllOffBy == null
            ? null
            : "all modules switched off by " + AllOffBy +
              (string.Equals(AllOffBy, SwitchTable.AllCanonical, StringComparison.Ordinal) ? string.Empty : " (alias of " + SwitchTable.AllCanonical + ")");
    }

    public static class SwitchTable
    {
        /// <summary>The prefix of ModuleHost's lines (infra 3.1.5): OffLine, AllOffLine and the notes follow it.</summary>
        public const string LogPrefix = "[TwinCells.Modules] ";

        public const string AllCanonical = "TC_MODULES_DISABLE";
        public const string AllAlias = "COOP_PACK_DISABLE";
        public const string QaFailAfterName = "TC_QA_MODULE_FAIL_AFTER";
        public const string QaFailAfterAlias = "COOP_QA_PACK_FAIL_AFTER";
        public const string QaFaultName = "TC_QA_FAULT";
        public const string QaStallName = "TC_QA_STALL";
        public const string QaRxDropName = "COOP_QA_RX_DROP";
        public const string ProbeName = "COOP_PROBE";
        public const string CountersOffName = "TC_PATCH_COUNTERS_DISABLE";
        public const string DifficultyOffName = "TC_DIFFICULTY_DISABLE";
        public const string SharedLootOffName = "TC_SHARED_LOOT_DISABLE";
        internal const string DifficultyFolder = "33-Difficulty";
        public const string VersionRemovedName = "COOP_LOBBY_VERSION_DISABLE";
        public const string SteamInviteNonceName = "COOP_STEAM_INVITE_NONCE";

        /// <summary>The value that switches something off or arms QA's COOP_PROBE.</summary>
        public const string On = "1";

        // M2 inner settings. Like DualSense options, these do not change the M1 module install table.
        internal static class Receive
        {
            internal const string AdaptiveName = "TC_RX_ADAPTIVE_DRAIN";
            internal static readonly bool Adaptive = Environment.GetEnvironmentVariable(AdaptiveName) == On;
            internal const string FenceLoopName = "TC_RX_FENCE_LOOP";
            internal static readonly bool FenceLoop = Environment.GetEnvironmentVariable(FenceLoopName) == On;
            internal const string DecodeName = "TC_RX_DECODE_OUTSIDE_LOCK";
            internal static readonly bool DecodeOutsideLock = Environment.GetEnvironmentVariable(DecodeName) == On;
        }

        internal static class MobPrediction
        {
            internal const string DisableName = "TC_MOB_PREDICTION_DISABLE";
            internal const string HostClockName = "TC_MOB_HOST_CLOCK";
            internal const string FlyerAlphaName = "TC_MOB_FLYER_ALPHA";
            internal static readonly bool Enabled = Environment.GetEnvironmentVariable(DisableName) != On;
            internal static readonly bool HostClock = Enabled && Environment.GetEnvironmentVariable(HostClockName) == On;
            internal static readonly bool FlyerAlpha = Environment.GetEnvironmentVariable(FlyerAlphaName) == On;
        }

        internal static class TombstoneDiet
        {
            internal const string Name = "TC_MOB_TOMBSTONE_DIET";
            internal static readonly bool Enabled = Environment.GetEnvironmentVariable(Name) == On;
        }

        internal static class KillPending
        {
            // On since B56. "0" is the way back.
            internal const string Name = "TC_MOB_KILL_PENDING";
            internal static readonly bool Enabled = Environment.GetEnvironmentVariable(Name) != "0";
        }

        internal static class SteamPose
        {
            internal const string Name = "TC_STEAM_POSE_LATEST_WINS";
            internal static readonly bool Enabled = Environment.GetEnvironmentVariable(Name) == On;
        }

        internal static class SendCoalesce
        {
            internal const string Name = "TC_SEND_COALESCE";
            internal static readonly bool Enabled = Environment.GetEnvironmentVariable(Name) == On;
        }

        internal static class Combat
        {
            internal const string HeldHitMaxName = "TC_HELD_HIT_MAX_MS";
            internal static readonly int HeldHitMaxMs = Parse(Environment.GetEnvironmentVariable(HeldHitMaxName));

            // "1" enables the initial one-second trial. A measured cutoff is in milliseconds.
            internal static int Parse(string? value) => value == On ? 1000 :
                int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int ms) && ms > 1 ? ms : 0;
        }

        internal static class Partner
        {
            internal const string FollowName = "TC_SPECTATE_FOLLOW";
            internal const string BodyOffName = "TC_PARTNER_BODY_PHYSICS_DISABLE";
            internal const string WeaponFtimeName = "TC_REMOTE_WEAPON_FTIME";
            internal const string FrameClockName = "TC_PRESENCE_FRAME_CLOCK";
            internal static readonly bool FrameClock = Environment.GetEnvironmentVariable(FrameClockName) == On;
            internal static readonly bool WeaponFtime = Environment.GetEnvironmentVariable(WeaponFtimeName) == On;
            internal static readonly bool Follow = Environment.GetEnvironmentVariable(FollowName) == On;
            internal static readonly bool BodyOff = Environment.GetEnvironmentVariable(BodyOffName) == On;
            internal static readonly bool Probe = Environment.GetEnvironmentVariable(ProbeName) == On;
            internal const string Entry = "[NetMod][ENTRY] reason={Reason:l} finishMs={FinishMs:l} visibleMs={VisibleMs:l}";
            internal const string Steps = "[CoopDiag] spectate remote={Remote} follow={Follow} cam={Cam:l} cell={Cell:l} spr={Sprite:l} steps={Steps} camera={CameraSteps:l} body={BodySteps:l} sprite={SpriteSteps:l}";
        }

        // The settings above, in Describe() order. Parse returns the value in effect, or null if it is not recognised
        // and the default stays. The last two have their own section in docs/switches.md, not a row of Describe().
        private sealed class Experiment(string name, Func<string, string?> parse, string unset = "0", bool described = true)
        {
            internal readonly string Name = name, Default = unset;
            internal readonly Func<string, string?> Parse = parse;
            internal readonly bool Described = described;
        }

        private static string? OnlyOne(string value) => value == On ? On : null;
        private static readonly Experiment[] InnerSettings =
        {
            new(Receive.AdaptiveName, OnlyOne),
            new(Receive.FenceLoopName, OnlyOne),
            new(Receive.DecodeName, OnlyOne),
            new(Partner.WeaponFtimeName, OnlyOne),
            // src/Presence/PositionMotion.cs reads this one. It also compiles without this file.
            new("TC_PLAYOUT_VARIANT", static v => v is "A" or "B" or "C" ? v : null, "A"),
            new(Partner.FrameClockName, OnlyOne),
            new(Combat.HeldHitMaxName, static v => Combat.Parse(v) is > 0 and int ms ? ms.ToString(CultureInfo.InvariantCulture) : null),
            new(MobPrediction.DisableName, OnlyOne),
            new(MobPrediction.HostClockName, OnlyOne),
            new(MobPrediction.FlyerAlphaName, OnlyOne),
            new(TombstoneDiet.Name, OnlyOne),
            new(KillPending.Name, static v => v is "0" or On ? v : null, On),
            new(SteamPose.Name, OnlyOne),
            new(SendCoalesce.Name, OnlyOne),
            new(Partner.FollowName, OnlyOne, described: false),
            new(Partner.BodyOffName, OnlyOne, described: false),
        };

        // One line, so that the two logs of an A/B run can be told apart.
        private static string? ReadExperiments(Func<string, string?> get)
        {
            var set = new List<string>();
            bool prediction = true;
            foreach (var x in InnerSettings)
            {
                if (get(x.Name) is not { } value) continue;
                var effect = x.Parse(value);
                // The host clock corrects the prediction. It stays off without it.
                if (x.Name == MobPrediction.DisableName) prediction = effect == null;
                if (x.Name == MobPrediction.HostClockName && !prediction) effect = null;
                set.Add(x.Name + "=" + (effect ?? x.Default) + (effect == null && value != x.Default ? " (" + Show(value) + " ignored)" : string.Empty));
            }
            return set.Count == 0 ? null : "experiments: " + string.Join(" ", set);
        }

        // M2 BETA1 B4: TC_QA_SHARED_LOOT (the QA preview of Shared Loot, with COOP_PROBE=1) is retired: the mode is a
        // player beta behind TC_SHARED_LOOT_DISABLE.
        // NET13 B56: COOP_COMBO_PARTB_DISABLE went with Part B of CoopComboFix.
        private static readonly string[] RetiredNames = { "COOP_PACK_SHARED_PROXY_DISABLE", "COOP_QA_OPT_T3_SYMBOLIC", "TC_QA_SHARED_LOOT", "COOP_COMBO_PARTB_DISABLE" };

        // the psd1 patterns of the harness (switch-table-m1.psd1 Qa.StepPattern, Qa.GatePattern)
        private static readonly Regex StepPattern = new Regex("^[a-z][a-z0-9]*(\\.[a-z0-9]+)+$", RegexOptions.CultureInvariant);
        private static readonly Regex GatePattern = new Regex("^[A-Za-z][A-Za-z0-9_.]{0,60}$", RegexOptions.CultureInvariant);

        private static readonly string[] None = Array.Empty<string>();

        private static readonly SwitchRow[] RowArray = BuildRows();

        /// <summary>The 31 module rows, parts.json order (Rows[n - 1].Number == n).</summary>
        public static IReadOnlyList<SwitchRow> Rows { get; } = Array.AsReadOnly(RowArray);

        public static IReadOnlyList<string> Retired { get; } = Array.AsReadOnly(RetiredNames);

        private static string[] A(params string[] names) => names;

        private static SwitchRow[] BuildRows() => new[]
        {
            new SwitchRow(1, "CorpseRotation", "CoopCorpseRotationFix", "TC_CORPSE_ROTATION_DISABLE",
                A("COOP_CORPSE_ROTATION_DISABLE", "COOP_PACK_CORPSE_ROTATION_DISABLE"), None, None, None, None),
            new SwitchRow(2, "DeadCamera", "CoopDeadCameraFix", "TC_DEAD_CAMERA_DISABLE",
                A("COOP_SYNC_DISABLE_DEAD_CAMERA", "COOP_PACK_DEAD_CAMERA_DISABLE"), None, None, None, None),
            new SwitchRow(3, "Diag", "CoopDiag", "TC_DIAG_DISABLE", A("COOP_PACK_DIAG_DISABLE"),
                A("COOP_DIAG_DISABLE", "COOP_DIAG_TIMING_DISABLE", "COOP_DIAG_WATCHDOG_DISABLE", "COOP_DIAG_BOSS_DISABLE", "COOP_DIAG_HEARTBEAT_SECONDS"),
                None, None, None),
            new SwitchRow(4, "DialogPresence", "CoopDialogPresenceFix", "TC_DIALOG_PRESENCE_DISABLE", A("COOP_PACK_DIALOG_PRESENCE_DISABLE"),
                A("COOP_DIALOG_PRESENCE_DISABLE", "COOP_DIALOG_PRESENCE_HEADS_DISABLE"), None, None, None),
            new SwitchRow(5, "DownedAnchor", "CoopDownedAnchorFix", "TC_DOWNED_ANCHOR_DISABLE", A("COOP_PACK_DOWNED_ANCHOR_DISABLE"),
                A("COOP_DOWNED_ANCHOR_DISABLE"), None, None, None),
            new SwitchRow(6, "Flint", "CoopFlintFix", "TC_FLINT_DISABLE", A("COOP_PACK_FLINT_DISABLE"),
                A("COOP_FLINT_GUARD_DISABLE"), None, None, None),
            new SwitchRow(7, "Frame", "CoopFrameFix", "TC_FRAME_DISABLE", A("COOP_PACK_FRAME_DISABLE"),
                A("COOP_FRAME_CALLBACK_DISABLE", "COOP_FRAME_TINT_DISABLE", "COOP_FRAME_BOSSPART_DISABLE", "COOP_FRAME_AFFECT_DISABLE",
                  "COOP_FRAME_POSGATE_DISABLE", "COOP_FRAME_GCROOT_DISABLE", "COOP_FRAME_STATS"),
                None, A("COOP_SYNC_DISABLE_COLORS"), None),
            new SwitchRow(8, "Inventory", "CoopInventoryFix", "TC_INVENTORY_DISABLE", A("COOP_PACK_INVENTORY_DISABLE"),
                A("COOP_INVENTORY_SLOTS_DISABLE"), None, None, None),
            new SwitchRow(9, "Load", "CoopLoadFix", "TC_LOAD_DISABLE", A("COOP_PACK_LOAD_DISABLE"),
                A("COOP_LOAD_CHAIN_DISABLE", "COOP_LOAD_CHAIN_SHADOW", "COOP_LOAD_STATS"), None, None, None),
            new SwitchRow(10, "Lobby", "CoopLobby", "TC_LOBBY_DISABLE", A("COOP_PACK_LOBBY_DISABLE"),
                A("COOP_LOBBY_DISABLE", "COOP_LOBBY_UI_DISABLE", "COOP_LOBBY_CAP_DISABLE", "COOP_LOBBY_COLOR_DISABLE",
                  "COOP_LOBBY_PAGES_DISABLE", "COOP_LOBBY_REFRESH_DISABLE", VersionRemovedName),
                A("COOP_LOBBY_"), A("COOP_SYNC_DISABLE_COLORS"), None),
            new SwitchRow(11, "MobRegistration", "CoopMobRegistrationFix", "TC_MOB_REGISTRATION_DISABLE", A("COOP_PACK_MOB_REGISTRATION_DISABLE"),
                A("COOP_MOB_REGISTRATION_DISABLE"), None, None, None),
            new SwitchRow(12, "Network", "CoopNetworkFixes", "TC_NETWORK_DISABLE", A("COOP_PACK_NETWORK_DISABLE"),
                A("COOP_NETWORK_REORDER_DISABLE"), None, None, None),
            new SwitchRow(13, "Perf", "CoopPerfFix", "TC_PERF_DISABLE", A("COOP_PACK_PERF_DISABLE"),
                A("COOP_PERF_BOSS_DISABLE", "COOP_PERF_STATS"), None, None, None),
            new SwitchRow(14, "Revive", "CoopReviveFix", "TC_REVIVE_BOUNDARY_DISABLE",
                A("COOP_REVIVE_BOUNDARY_DISABLE", "COOP_PACK_REVIVE_DISABLE"), None, None, None, None),
            new SwitchRow(15, "RuneDrop", "CoopRuneDropFix", "TC_RUNE_DROP_DISABLE", A("COOP_PACK_RUNE_DROP_DISABLE"),
                A("COOP_RUNE_DROP_DISABLE"), None, None, None),
            new SwitchRow(16, "ShrineDeath", "CoopShrineDeathFix", "TC_SHRINE_DEATH_DISABLE", A("COOP_PACK_SHRINE_DEATH_DISABLE"),
                A("COOP_SHRINE_EARLY_DEATH_DISABLE"), None, None, None),
            new SwitchRow(17, "Shrine", "CoopShrineFix", "TC_SHRINE_DISABLE", A("COOP_PACK_SHRINE_DISABLE"),
                A("COOP_SHRINE_REPLICA_DISABLE"), None, None, None),
            new SwitchRow(18, "SteamInvite", "CoopSteamInviteFix", "TC_STEAM_INVITE_DISABLE", A("COOP_PACK_STEAM_INVITE_DISABLE"),
                A("COOP_SYNC_DISABLE_STEAM_INVITE_CONNECT_STRING"), None, None, A(SteamInviteNonceName)),
            // CsfSwitches.Off: "COOP_SYNC_DISABLE_" + one of 44 names (SRC CoopSyncFixes.cs:220-229 and the Off/Disabled calls; NET13 B59 ELEVATOR_REQUEST)
            new SwitchRow(19, "SyncFixes", "CoopSyncFixes", "TC_SYNC_FIXES_DISABLE", A("COOP_PACK_SYNC_FIXES_DISABLE"),
                A("COOP_SYNC_DISABLE_ACTIVATION", "COOP_SYNC_DISABLE_ATTACKALIAS", "COOP_SYNC_DISABLE_BATCH", "COOP_SYNC_DISABLE_BRANCHES",
                  "COOP_SYNC_DISABLE_CATCHUP", "COOP_SYNC_DISABLE_CINEGATE", "COOP_SYNC_DISABLE_CINEMATIC_BRANCH",
                  "COOP_SYNC_DISABLE_CINEMATIC_HEADS", "COOP_SYNC_DISABLE_CINEMATIC_PRESENTATION", "COOP_SYNC_DISABLE_COLORS",
                  "COOP_SYNC_DISABLE_CULLED", "COOP_SYNC_DISABLE_DEATH", "COOP_SYNC_DISABLE_DIE_BOUNDARY", "COOP_SYNC_DISABLE_DOORS",
                  "COOP_SYNC_DISABLE_DUPLICATES", "COOP_SYNC_DISABLE_ELEVATOR_DEADBAND", "COOP_SYNC_DISABLE_ELEVATOR_REQUEST", "COOP_SYNC_DISABLE_ELEVATOR_RIDE",
                  "COOP_SYNC_DISABLE_ELEVATORS", "COOP_SYNC_DISABLE_ELITE_DEATH", "COOP_SYNC_DISABLE_EXACTBIRTH",
                  "COOP_SYNC_DISABLE_EXIT_MEMBERSHIP", "COOP_SYNC_DISABLE_HEALTH", "COOP_SYNC_DISABLE_HISTORY", "COOP_SYNC_DISABLE_IDENTITY",
                  "COOP_SYNC_DISABLE_JOIN", "COOP_SYNC_DISABLE_LEASE", "COOP_SYNC_DISABLE_LIFECYCLE", "COOP_SYNC_DISABLE_READY",
                  "COOP_SYNC_DISABLE_REGISTRYBATCH", "COOP_SYNC_DISABLE_RELOAD", "COOP_SYNC_DISABLE_REMOTE_WEAPON_SLOT",
                  "COOP_SYNC_DISABLE_RETENTION", "COOP_SYNC_DISABLE_REVIVE", "COOP_SYNC_DISABLE_ROUTE_GENERATED_GRAPH",
                  "COOP_SYNC_DISABLE_ROUTE_PORTAL", "COOP_SYNC_DISABLE_SECRET_HISTORY", "COOP_SYNC_DISABLE_SLEEPMOTION",
                  "COOP_SYNC_DISABLE_SNAPSHOTFENCE", "COOP_SYNC_DISABLE_TRANSFERS", "COOP_SYNC_DISABLE_WEAPON_IDENTITY",
                  "COOP_SYNC_DISABLE_WIREEPOCH", "COOP_SYNC_DISABLE_WORLD", "COOP_SYNC_DISABLE_ZLINKS",
                  "COOP_TWO_PLAYER_COLORS"),
                A("COOP_SYNC_DISABLE_"), None, None),
            // OptCore.Off: "COOP_OPT_" + HOST|CLIENT|MINIMAP + "_DISABLE"; OptHostRules.ItemSwitch: "COOP_OPT_HOST_" + A1|A3|T1|T2|T3 + "_DISABLE"
            new SwitchRow(20, "Opt", "CoopOpt", "TC_OPT_DISABLE", A("COOP_PACK_OPT_DISABLE"),
                A("COOP_OPT_DISABLE", "COOP_OPT_HOST_DISABLE", "COOP_OPT_CLIENT_DISABLE", "COOP_OPT_MINIMAP_DISABLE",
                  "COOP_OPT_HOST_A1_DISABLE", "COOP_OPT_HOST_A3_DISABLE", "COOP_OPT_HOST_T1_DISABLE", "COOP_OPT_HOST_T2_DISABLE",
                  "COOP_OPT_HOST_T3_DISABLE", "COOP_OPT_MINIMAP_MEMO_DISABLE", "COOP_OPT_SHADOW", "COOP_OPT_STATS"),
                A("COOP_OPT_", "COOP_OPT_HOST_"), A("COOP_SYNC_DISABLE_BRANCHES"), None),
            new SwitchRow(21, "BossOutro", "CoopBossOutroFix", "TC_BOSSOUTRO_DISABLE", A("COOP_PACK_BOSSOUTRO_DISABLE"),
                A("COOP_BOSS_OUTRO_DISABLE"), None, None, None),
            new SwitchRow(22, "BossTarget", "CoopBossTargetFix", "TC_BOSS_TARGET_DISABLE", A("COOP_PACK_BOSS_TARGET_DISABLE"),
                A("COOP_BOSS_TARGET_DISABLE"), None, None, None),
            new SwitchRow(23, "BranchVisibility", "CoopBranchVisibilityFix", "TC_BRANCH_VISIBILITY_DISABLE", A("COOP_PACK_BRANCH_VISIBILITY_DISABLE"),
                A("COOP_BRANCH_VISIBILITY_DISABLE", "COOP_BRANCH_VISIBILITY_MARKER_DISABLE", "COOP_BRANCH_VISIBILITY_HEAD_DISABLE",
                  "COOP_BRANCH_VISIBILITY_CORPSE_DISABLE"),
                None, None, None),
            new SwitchRow(24, "Combo", "CoopComboFix", "TC_COMBO_DISABLE", A("COOP_PACK_COMBO_DISABLE"),
                A("COOP_COMBO_DISABLE"), None, None, None),
            new SwitchRow(25, "DeathSound", "CoopDeathSoundFix", "TC_DEATH_SOUND_DISABLE", A("COOP_PACK_DEATH_SOUND_DISABLE"),
                A("COOP_DEATH_SOUND_DISABLE"), None, None, None),
            new SwitchRow(26, "Nameplate", "CoopNameplateFix", "TC_NAMEPLATE_DISABLE", A("COOP_PACK_NAMEPLATE_DISABLE"),
                A("COOP_NAMEPLATE_DISABLE", "COOP_NAMEPLATE_SCALE", "COOP_NAMEPLATE_ALPHA"), None, None, None),
            new SwitchRow(27, "Pad", "CoopPadFix", "TC_PAD_DISABLE", A("COOP_PACK_PAD_DISABLE"),
                A("COOP_PAD_DISABLE", "COOP_PAD_DPAD_DISABLE", "COOP_PAD_GLYPHS_DISABLE", "COOP_QA_PAD_STATE"), None, None, None),
            new SwitchRow(28, "PartyHud", "CoopPartyHud", "TC_PARTY_HUD_DISABLE", A("COOP_PACK_PARTY_HUD_DISABLE"),
                A("COOP_PARTY_HUD_DISABLE"), None, None, None),
            new SwitchRow(29, "ReviveCost", "CoopReviveCostFix", "TC_REVIVE_COST_DISABLE", A("COOP_PACK_REVIVE_COST_DISABLE"),
                A("COOP_REVIVE_COST_DISABLE"), None, None, None),
            new SwitchRow(30, "TransitionGate", "CoopTransitionGate", "TC_TRANSITION_GATE_DISABLE", A("COOP_PACK_TRANSITION_GATE_DISABLE"),
                A("COOP_TRANSITION_GATE_DISABLE"), None, None, None),
            new SwitchRow(31, "CoopGuide", "CoopGuide", "TC_GUIDE_DISABLE", None, None, None, None, None),
        };

        /// <summary>The row whose Alpha2 part name is <paramref name="part"/> (ordinal), or null.</summary>
        public static SwitchRow? RowOfPart(string? part)
        {
            if (part == null)
                return null;
            foreach (var r in RowArray)
                if (string.Equals(r.Part, part, StringComparison.Ordinal))
                    return r;
            return null;
        }

        /// <summary>The row of a parts/ folder "NN-ModuleId", or null.</summary>
        public static SwitchRow? RowOfFolder(string? folder)
        {
            if (folder == null || folder.Length < 4 || folder[2] != '-')
                return null;
            if (!int.TryParse(folder.Substring(0, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1 || n > RowArray.Length)
                return null;
            var r = RowArray[n - 1];
            return string.Equals(r.ModuleId, folder.Substring(3), StringComparison.Ordinal) ? r : null;
        }

        /// <summary>Gate G11's reading contract: one line per declared name, "&lt;kind&gt;\t&lt;row&gt;\t&lt;NAME&gt;".</summary>
        public static string[] Describe()
        {
            var lines = new List<string>();
            foreach (var r in RowArray)
            {
                string row = r.Number.ToString(CultureInfo.InvariantCulture);
                lines.Add("canonical\t" + row + "\t" + r.Canonical);
                foreach (var a in r.Aliases) lines.Add("alias\t" + row + "\t" + a);
                foreach (var i in r.Inner) lines.Add("inner\t" + row + "\t" + i);
                foreach (var p in r.InnerPrefixes) lines.Add("innerPrefix\t" + row + "\t" + p);
                foreach (var i in r.Internal) lines.Add("internal\t" + row + "\t" + i);
            }

            lines.Add("canonical\tall\t" + AllCanonical);
            lines.Add("alias\tall\t" + AllAlias);
            lines.Add("qa\t-\t" + QaFailAfterName);
            lines.Add("qa\t-\t" + QaFailAfterAlias);
            lines.Add("qa\t-\t" + QaFaultName);
            lines.Add("qa\t-\t" + QaStallName);
            lines.Add("qa\t-\t" + QaRxDropName);
            lines.Add("internal\t-\t" + ProbeName);
            lines.Add("canonical\t-\t" + CountersOffName);
            lines.Add("canonical\t-\t" + DifficultyOffName);
            lines.Add("canonical\t-\t" + SharedLootOffName);
            foreach (var x in InnerSettings)
                if (x.Described) lines.Add("inner\t-\t" + x.Name);
            foreach (var n in RetiredNames) lines.Add("retired\t-\t" + n);
            return lines.ToArray();
        }

        /// <summary>Reads the process environment once (ModuleHost, B3).</summary>
        public static SwitchSnapshot ReadProcess() => Read(Environment.GetEnvironmentVariable);

        /// <summary>Reads every install-time name through <paramref name="env"/> and resolves the module switches,
        /// the global switch, the QA switches and the notes. Empty values are treated as unset for all switches. Never throws for any value.</summary>
        public static SwitchSnapshot Read(Func<string, string?> env) => Read(env, null);

        /// <summary>M1 B3b (gap G2-B3-2): as <see cref="Read(Func{string, string})"/>; <paramref name="qaFaultFits"/>
        /// (row, kind) tells whether TC_QA_FAULT's &lt;Part&gt; can take that kind (ModuleHost passes the module table's
        /// events: @frame only for a frame row, @gameinit only for the game-init row). A value that does not fit is not
        /// armed and gets the note "TC_QA_FAULT=&lt;v&gt; ignored: &lt;Part&gt; has no frame forwarding" (or "... has no
        /// game-init event").</summary>
        public static SwitchSnapshot Read(Func<string, string?> env, Func<int, QaFaultKind, bool>? qaFaultFits) =>
            Read(env, qaFaultFits, includeGuide: true);

        internal static SwitchSnapshot Read(Func<string, string?> env, Func<int, QaFaultKind, bool>? qaFaultFits, bool includeGuide)
        {
            if (env == null)
                throw new ArgumentNullException(nameof(env));
            var notes = new List<string>();
            string? Get(string name)
            {
                var v = env(name);
                return string.IsNullOrEmpty(v) ? null : v;
            }

            // module rows: "1" on any name switches the row off; the canonical name is named first
            var modules = new ModuleSwitch[RowArray.Length];
            for (int i = 0; i < RowArray.Length; i++)
            {
                var r = RowArray[i];
                string? by = null;
                for (int k = -1; k < r.Aliases.Count; k++)
                {
                    var name = k < 0 ? r.Canonical : r.Aliases[k];
                    var v = Get(name);
                    if (v == null)
                        continue;
                    if (v == On)
                        by ??= name;
                    else
                        notes.Add(name + "=" + Show(v) + " ignored: only the value 1 switches a module off");
                }

                modules[i] = new ModuleSwitch(r.Number, r.Canonical, by != null, by);
            }

            // all modules
            string? allBy = null;
            foreach (var name in new[] { AllCanonical, AllAlias })
            {
                var v = Get(name);
                if (v == null)
                    continue;
                if (v == On)
                    allBy ??= name;
                else
                    notes.Add(name + "=" + Show(v) + " ignored: only the value 1 switches all modules off");
            }

            // counters
            var counters = Get(CountersOffName);
            bool countersOff = counters == On;
            if (counters != null && !countersOff)
                notes.Add(CountersOffName + "=" + Show(counters) + " ignored: only the value 1 switches the patch counters off");

            string? guideUnlisted = includeGuide ? null : "CoopGuide is not listed for this run";

            // QA (D-M1-10): only with COOP_PROBE=1
            bool probe = Get(ProbeName) == On;
            var failAfter = ReadFailAfter(Get(QaFailAfterName), Get(QaFailAfterAlias), probe, guideUnlisted, notes);
            var fault = ReadFault(Get(QaFaultName), probe, qaFaultFits, guideUnlisted, notes);
            var stall = ReadStall(Get(QaStallName), probe, notes);
            int rxDrop = ReadRxDrop(Get(QaRxDropName), probe, notes);

            // Shared Loot (M2 BETA1 B4): on by default, off with the kill switch or with all modules; never tied to COOP_PROBE
            var sharedLootOff = Get(SharedLootOffName);
            if (sharedLootOff != null && sharedLootOff != On)
                notes.Add(SharedLootOffName + "=" + Show(sharedLootOff) + " ignored: only the value 1 switches Shared Loot off");
            string? sharedLootOffBy = sharedLootOff == On ? SharedLootOffName : allBy;

            // retired names and the removed VERSION part
            foreach (var name in RetiredNames)
            {
                var v = Get(name);
                if (v != null)
                    notes.Add(name + "=" + Show(v) + " ignored (retired)");
            }

            if (Get(VersionRemovedName) == On)
                notes.Add(VersionRemovedName + "=1 accepted: VERSION removed (D-M1-13)");

            bool difficultyOff = Get(DifficultyOffName) == On || allBy != null;
            return new SwitchSnapshot(modules, allBy, probe, countersOff, failAfter, fault, stall, notes, difficultyOff,
                sharedLootOffBy == null, sharedLootOffBy) { RxDrop = rxDrop, Experiments = ReadExperiments(Get) };
        }

        private static int ReadRxDrop(string? value, bool probe, List<string> notes)
        {
            if (value == null) return 0;
            if (!probe) { notes.Add(ProbeOff(QaRxDropName, value)); return 0; }
            int percent;
            if (value == "burst") percent = -1;
            else if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out percent) || percent is < 1 or > 100)
            {
                notes.Add(QaRxDropName + "=" + Show(value) + " ignored: expected 1..100 or burst");
                return 0;
            }
            notes.Add("QA armed: " + QaRxDropName + "=" + value);
            return percent;
        }

        private static string ProbeOff(string name, string value) =>
            name + "=" + Show(value) + " ignored: COOP_PROBE is not 1 (QA switches act only in QA runs)";

        private static QaFailAfter? ReadFailAfter(string? canonical, string? alias, bool probe, string? guideUnlisted, List<string> notes)
        {
            if (canonical == null && alias == null)
                return null;
            if (!probe)
            {
                if (canonical != null) notes.Add(ProbeOff(QaFailAfterName, canonical));
                if (alias != null) notes.Add(ProbeOff(QaFailAfterAlias, alias));
                return null;
            }

            string name = canonical != null ? QaFailAfterName : QaFailAfterAlias;
            string value = canonical ?? alias!;
            if (canonical != null && alias != null && !string.Equals(canonical, alias, StringComparison.Ordinal))
                notes.Add(QaFailAfterAlias + "=" + Show(alias) + " ignored: " + QaFailAfterName + "=" + Show(canonical) + " takes precedence");
            var row = RowOfPart(value);
            if (row == null)
            {
                notes.Add(name + "=" + Show(value) + " ignored: no module part has this name");
                return null;
            }
            if (row.Number == (int)ModuleId.CoopGuide && guideUnlisted != null)
            {
                notes.Add(name + "=" + Show(value) + " ignored: " + guideUnlisted);
                return null;
            }

            notes.Add("QA armed: " + name + "=" + value + (name == QaFailAfterAlias ? " (alias of " + QaFailAfterName + ")" : string.Empty));
            return new QaFailAfter(name, row.Part, row.Number);
        }

        private static QaFault? ReadFault(string? value, bool probe, Func<int, QaFaultKind, bool>? fits, string? guideUnlisted, List<string> notes)
        {
            if (value == null)
                return null;
            if (!probe)
            {
                notes.Add(ProbeOff(QaFaultName, value));
                return null;
            }

            int at = value.IndexOf('@');
            var row = at > 0 ? RowOfPart(value.Substring(0, at)) : null;
            string where = at >= 0 ? value.Substring(at + 1) : string.Empty;
            QaFault? fault = null;
            if (row != null)
            {
                if (where == "frame")
                    fault = new QaFault(row.Part, row.Number, QaFaultKind.Frame, null);
                else if (where == "gameinit")
                    fault = new QaFault(row.Part, row.Number, QaFaultKind.GameInit, null);
                else if (where.StartsWith("gate:", StringComparison.Ordinal) && GatePattern.IsMatch(where.Substring(5)))
                    fault = new QaFault(row.Part, row.Number, QaFaultKind.Gate, where.Substring(5));
            }
            else if (at > 0 && value.AsSpan(0, at).Equals("Difficulty", StringComparison.OrdinalIgnoreCase) && where == "gate:Difficulty")
            {
                fault = new QaFault("Difficulty", (int)ModuleId.Difficulty, QaFaultKind.Gate, "Difficulty");
            }

            if (fault == null)
            {
                notes.Add(QaFaultName + "=" + Show(value) + " ignored: expected <Part>@frame, <Part>@gameinit or <Part>@gate:<gate> with a module part name");
                return null;
            }
            if (fault.Row == (int)ModuleId.CoopGuide && guideUnlisted != null)
            {
                notes.Add(QaFaultName + "=" + Show(value) + " ignored: " + guideUnlisted);
                return null;
            }

            if (fits != null && fault.Kind != QaFaultKind.Gate && !fits(fault.Row, fault.Kind))
            {
                notes.Add(QaFaultName + "=" + Show(value) + " ignored: " + fault.Part + (fault.Kind == QaFaultKind.Frame ? " has no frame forwarding" : " has no game-init event"));
                return null;
            }

            notes.Add("QA armed: " + QaFaultName + "=" + value);
            return fault;
        }

        private static QaStall? ReadStall(string? value, bool probe, List<string> notes)
        {
            if (value == null)
                return null;
            if (!probe)
            {
                notes.Add(ProbeOff(QaStallName, value));
                return null;
            }

            int colon = value.LastIndexOf(':');
            string step = colon > 0 ? value.Substring(0, colon) : string.Empty;
            int ms = 0;
            bool ok = colon > 0 && StepPattern.IsMatch(step) && LastStep.IsKnownStep(step) &&
                      int.TryParse(value.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ms) &&
                      ms >= 1 && ms <= LastStep.MaxStallMilliseconds;
            if (!ok)
            {
                notes.Add(QaStallName + "=" + Show(value) + " ignored: expected <step>:<ms> with a breadcrumb step of LastStep and 1.." +
                          LastStep.MaxStallMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms");
                return null;
            }

            notes.Add("QA armed: " + QaStallName + "=" + step + ":" + ms.ToString(CultureInfo.InvariantCulture) + " (sleeps once, at the first mark of that step)");
            return new QaStall(step, ms);
        }

        // A value as it may appear in a log line: at most 64 characters, control characters replaced.
        private static string Show(string v)
        {
            var s = v.Length > 64 ? v.Substring(0, 64) + "..." : v;
            var chars = s.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                if (char.IsControl(chars[i]))
                    chars[i] = '?';
            return new string(chars);
        }
    }
}

// Line identifiers shared by the diagnostics module and the player log grammar.
// No new switches. Only the existing module and timing switches govern these observations.
namespace TwinCells.Diagnostics
{
    internal static class FrameLog
    {
        internal const string Hitch = "HITCH role=";
        internal const string GcInfo = "GCINFO IsServerGC=";
        internal const string Avatar = "AVATAR #";
        internal static string Prejit(int prepared, int skipped, int failed, double ms) =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"[CoopDiag] PREJIT prepared={prepared} skipped={skipped} failed={failed} ms={ms:F2}");
        internal static string PrejitError(string entry, string error) =>
            $"[CoopDiag] PREJIT entry={entry} error={error}";
        internal const string Group = "FRAME";
        internal const string Downed = "DOWNED";
        internal const string Revive = "REVIVE";
        internal const string Input = "INPUT role=";
        internal const string Load = "[NetMod][LoadSync] role=";
    }
}
