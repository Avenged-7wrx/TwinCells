// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The module table of M1 (migration design 1.3 "Module table"; infra.md 3.1.1; batch B3a). One row per Alpha2 part in
// parts.json order: the ModuleId (enum value = the folder number NN of parts/NN-<ModuleId>/, which the parts pass and
// G-PARITY compare with the folder a call sits in), the Alpha2 part name (taken from the switch table row, so this file
// holds no part-name literal of its own: gate G6 allows those only at the reviewed SwitchTable sites), the part version of
// parts.json (the pack's PartTable.g.cs, PartInfo.Version), the events the pack forwarded to the part (FrameUpdate: 18, 19,
// 21, 22; GameInit: 16), whether the part is wire-relevant (19 SyncFixes and 10 Lobby: logged when off) and one Create
// method per row (JIT isolation, infra 3.1.1). B3 ports no part: every Create is null, and ModuleHost logs such a row as
// "<Part> not built" (notBuilt=30 until the part batches fill the rows; M1 exit requires notBuilt=0). M1 B4b: the Create
// methods are in src/Platform/Parts/ModuleTable.Parts.cs (partial method Creates, handover G3-P-2); row 18 is built.
// Pure: tests/offline/platform (ModuleTableTests) checks the rows against SwitchTable and parts/order.tsv's folder names.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace TwinCells.Platform
{
    /// <summary>Journal owners. IDs 1 through 30 are the Alpha2 modules in parts.json order.</summary>
    public enum ModuleId
    {
        CorpseRotation = 1,
        DeadCamera = 2,
        Diag = 3,
        DialogPresence = 4,
        DownedAnchor = 5,
        Flint = 6,
        Frame = 7,
        Inventory = 8,
        Load = 9,
        Lobby = 10,
        MobRegistration = 11,
        Network = 12,
        Perf = 13,
        Revive = 14,
        RuneDrop = 15,
        ShrineDeath = 16,
        Shrine = 17,
        SteamInvite = 18,
        SyncFixes = 19,
        Opt = 20,
        BossOutro = 21,
        BossTarget = 22,
        BranchVisibility = 23,
        Combo = 24,
        DeathSound = 25,
        Nameplate = 26,
        Pad = 27,
        PartyHud = 28,
        ReviveCost = 29,
        TransitionGate = 30,
        CoopGuide = 31,
        SharedLoot = 32, // Shared Loot run owner (player beta since M2 BETA1 B4), outside the Alpha2 startup table.
        Difficulty = 33, // Core feature with run-time installation, outside the part startup table.
    }

    /// <summary>The DCCM events the pack forwarded to a part (PartTable.g.cs PartEvents).</summary>
    public enum ModuleEvents
    {
        None = 0,
        Frame = 1,
        GameInit = 2,
    }

    /// <summary>One row of the module table.</summary>
    public sealed class ModuleRow
    {
        internal ModuleRow(ModuleId id, string version, ModuleEvents events, bool wireRelevant, Func<ModuleContext, ModuleInstance>? create)
        {
            Id = id;
            Number = (int)id;
            Switch = SwitchTable.Rows[Number - 1];
            Version = version;
            Events = events;
            WireRelevant = wireRelevant;
            Create = create;
        }

        public ModuleId Id { get; }

        /// <summary>The part folder number.</summary>
        public int Number { get; }

        /// <summary>The switch table row of this module (canonical switch and aliases, migration design 1.6).</summary>
        public SwitchRow Switch { get; }

        /// <summary>The Alpha2 part name: log and matrix name (D-M1-11).</summary>
        public string Name => Switch.Part;

        /// <summary>The parts/ folder "NN-ModuleId".</summary>
        public string Folder => Number.ToString("D2", CultureInfo.InvariantCulture) + "-" + Id.ToString();

        /// <summary>PartInfo.Version of parts.json, printed in the module lines.</summary>
        public string Version { get; }

        public ModuleEvents Events { get; }

        /// <summary>A part whose wire tokens peers read (SyncFixes, Lobby): logged when off.</summary>
        public bool WireRelevant { get; }

        /// <summary>Creates the part's entry object and returns it with its typed calls (ModuleContext.cs); null while the
        /// part is not ported ("not built"). M1 B3b: the type was Func&lt;object&gt; in B3a.</summary>
        public Func<ModuleContext, ModuleInstance>? Create { get; }

        public bool Built => Create != null;

        /// <summary>M1 B3b (test seam): the same row with another Create (G10's stub modules, G9's bound suites).</summary>
        internal ModuleRow WithCreate(Func<ModuleContext, ModuleInstance>? create) => new ModuleRow(Id, Version, Events, WireRelevant, create);
    }

    public static partial class ModuleTable
    {
        public const int Count = 31;

        private static readonly ModuleRow[] RowArray = BuildRows();

        /// <summary>The part rows in folder order (Rows[n - 1].Number == n).</summary>
        public static IReadOnlyList<ModuleRow> Rows { get; } = Array.AsReadOnly(RowArray);

        /// <summary>True for the part module values.</summary>
        public static bool IsDefined(ModuleId id) => (int)id >= 1 && (int)id <= Count;

        /// <summary>The row of a module; throws for a value that is no module.</summary>
        public static ModuleRow Row(ModuleId id)
        {
            if (!IsDefined(id))
                throw new ArgumentOutOfRangeException(nameof(id), (int)id, "not a module (1.." + Count.ToString(CultureInfo.InvariantCulture) + ")");
            return RowArray[(int)id - 1];
        }

        /// <summary>The row of a parts/ folder "NN-ModuleId", or null.</summary>
        public static ModuleRow? RowOfFolder(string? folder)
        {
            var s = SwitchTable.RowOfFolder(folder);
            return s == null ? null : RowArray[s.Number - 1];
        }

        /// <summary>The number of rows whose part is not ported yet (Create == null).</summary>
        public static int NotBuilt
        {
            get
            {
                int n = 0;
                foreach (var r in RowArray)
                    if (!r.Built)
                        n++;
                return n;
            }
        }

        // Create = null for every row in B3 (no part is ported; 1.3). A part batch replaces its row's null by a static method
        // of this class that news the part's entry type, one method per row, for example (B3b contract, ModuleContext.cs):
        //   private static ModuleInstance CreateRow21(ModuleContext ctx) { var m = new PartEntry(); return new ModuleInstance(m, m.Initialize, frame: m.OnFrameUpdate); }
        // M1 B4b (handover G3-P-2): those Create methods name part types, so they live in src/Platform/Parts/ModuleTable.Parts.cs,
        // which implements the partial method Creates; the platform suites compile only this file (src/Platform/*.cs, no
        // parts), so there every row keeps Create = null. Row 18 (SteamInvite) is the first built row.
        private static ModuleRow[] BuildRows()
        {
            var rows = BuildBaseRows();
            Creates(rows);
            return rows;
        }

        /// <summary>Gives the built rows their Create method (rows[n - 1] = row n). No body without parts: the call is then
        /// removed by the compiler.</summary>
        static partial void Creates(ModuleRow[] rows);

        private static ModuleRow[] BuildBaseRows() => new[]
        {
            new ModuleRow(ModuleId.CorpseRotation, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.DeadCamera, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.Diag, "0.2.0-alpha", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.DialogPresence, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.DownedAnchor, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.Flint, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.Frame, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.Inventory, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.Load, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.Lobby, "0.1.0-candidate", ModuleEvents.None, true, null),
            new ModuleRow(ModuleId.MobRegistration, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.Network, "0.1.0-test", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.Perf, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.Revive, "0.1.1-portability-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.RuneDrop, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.ShrineDeath, "0.1.0-candidate", ModuleEvents.GameInit, false, null),
            new ModuleRow(ModuleId.Shrine, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.SteamInvite, "0.1.1-steam-invites-test", ModuleEvents.Frame, false, null),
            new ModuleRow(ModuleId.SyncFixes, "1.3.0-integration-test", ModuleEvents.Frame, true, null),
            new ModuleRow(ModuleId.Opt, "0.1.0-candidate", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.BossOutro, "0.2.0-alpha", ModuleEvents.Frame, false, null),
            new ModuleRow(ModuleId.BossTarget, "0.2.0-alpha", ModuleEvents.Frame, false, null),
            new ModuleRow(ModuleId.BranchVisibility, "0.2.0-alpha", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.Combo, "0.2.0-alpha", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.DeathSound, "0.2.0-alpha", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.Nameplate, "0.2.0-alpha", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.Pad, "0.2.0-alpha", ModuleEvents.Frame, false, null),
            new ModuleRow(ModuleId.PartyHud, "0.2.0-alpha", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.ReviveCost, "0.2.0-alpha", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.TransitionGate, "0.2.0-alpha", ModuleEvents.None, false, null),
            new ModuleRow(ModuleId.CoopGuide, "1.0.0", ModuleEvents.Frame, false, null),
        };
    }
}
