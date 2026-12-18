// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// M1 B3a: the module table (src/Platform/ModuleTable.cs) and the meaning of a ModuleId (gap G-B2-2): the enum value is the
// folder number NN of parts/NN-<name>/ and the enum name is the folder's module name, for all 31 rows; the rows agree with
// the switch table, with the parts pass's folder list and with the pack's PartTable.g.cs (versions, events, wire-relevant).
using System;
using System.Collections.Generic;
using System.Linq;
using TwinCells.Build;
using TwinCells.Platform;

namespace TwinCells.Tests.Offline
{
    public static class ModuleTableTests
    {
        public static void TestModuleIdIsTheFolderNumberAndName(TestContext ctx)
        {
            var values = (ModuleId[])Enum.GetValues(typeof(ModuleId));
            TestContext.Equal(33, values.Length, "31 part module ids and two core owners");
            TestContext.Equal(ModuleId.CoopGuide, values[30], "CoopGuide is part 31");
            TestContext.Equal(ModuleId.SharedLoot, values[31], "Shared Loot has a separate mode owner");
            TestContext.Equal(ModuleId.Difficulty, values[32], "Difficulty has its own journal owner");
            for (int n = 1; n <= 31; n++)
            {
                var id = (ModuleId)n;
                TestContext.True(Enum.IsDefined(typeof(ModuleId), id), "value " + n + " is a module");
                TestContext.Equal(PartsOrder.Folders[n - 1], n.ToString("D2") + "-" + id, "enum " + n + " = parts/ folder (PartsPass.PartsOrder)");
                TestContext.Equal(SwitchTable.Rows[n - 1].ModuleId, id.ToString(), "enum " + n + " = switch row module name");
            }

            TestContext.True(!ModuleTable.IsDefined((ModuleId)0) && !ModuleTable.IsDefined(ModuleId.SharedLoot) && !ModuleTable.IsDefined(ModuleId.Difficulty) && ModuleTable.IsDefined(ModuleId.CoopGuide), "IsDefined is 1..31");
            bool threw = false;
            try { ModuleTable.Row((ModuleId)0); } catch (ArgumentOutOfRangeException) { threw = true; }
            TestContext.True(threw, "Row(0) throws");
        }

        public static void TestRowsAgreeWithTheSwitchTableAndThePack(TestContext ctx)
        {
            TestContext.Equal(31, ModuleTable.Rows.Count, "31 rows");
            for (int n = 1; n <= 31; n++)
            {
                var r = ModuleTable.Rows[n - 1];
                TestContext.True(r.Number == n && (int)r.Id == n && ReferenceEquals(r, ModuleTable.Row(r.Id)), "row " + n + " in order");
                TestContext.True(ReferenceEquals(r.Switch, SwitchTable.Rows[n - 1]) && r.Name == SwitchTable.Rows[n - 1].Part, "row " + n + " takes its part name from the switch row");
                TestContext.Equal(PartsOrder.Folders[n - 1], r.Folder, "row " + n + " folder");
                TestContext.True(ReferenceEquals(ModuleTable.RowOfFolder(r.Folder), r), "RowOfFolder(" + r.Folder + ")");
                // M1 B4b (handover G3-P-2): the Create methods are in src/Platform/Parts/ModuleTable.Parts.cs, which this suite
                // does not compile (no part types here), so every row is unbuilt in this assembly; the built table of
                // TwinCells.dll (row 18 from B4b) is checked by G10's install-once scenario
                TestContext.True(r.Create == null && !r.Built, "row " + n + " is not built without the parts (Create = null)");
            }

            TestContext.Equal(31, ModuleTable.NotBuilt, "notBuilt=31 without the parts");
            TestContext.True(ModuleTable.RowOfFolder("31-Nothing") == null && ModuleTable.RowOfFolder("19-Syncfixes") == null && ModuleTable.RowOfFolder(null) == null, "no row for other folders");
            // the pack's PartTable.g.cs (alpha2-pack build becb85fd, source/pack/PartTable.g.cs:7-36): FrameUpdate 18, 19, 21, 22;
            // GameInit 16; CsfRollback 19 (wire-relevant 10 and 19, infra.md 3.1.1)
            TestContext.Equal("16", string.Join(",", ModuleTable.Rows.Where(r => r.Events == ModuleEvents.GameInit).Select(r => r.Number)), "game-init rows");
            TestContext.Equal("18,19,21,22,27,31", string.Join(",", ModuleTable.Rows.Where(r => r.Events == ModuleEvents.Frame).Select(r => r.Number)), "frame rows");
            TestContext.Equal("10,19", string.Join(",", ModuleTable.Rows.Where(r => r.WireRelevant).Select(r => r.Number)), "wire-relevant rows");
            var versions = new Dictionary<int, string>
            {
                [3] = "0.2.0-alpha", [12] = "0.1.0-test", [14] = "0.1.1-portability-candidate", [18] = "0.1.1-steam-invites-test", [19] = "1.3.0-integration-test",
            };
            for (int n = 21; n <= 30; n++) versions[n] = "0.2.0-alpha";
            versions[31] = "1.0.0";
            foreach (var r in ModuleTable.Rows)
                TestContext.Equal(versions.TryGetValue(r.Number, out var v) ? v : "0.1.0-candidate", r.Version, "version of row " + r.Number);
        }
    }
}
