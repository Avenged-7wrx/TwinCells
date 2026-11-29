// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// M1 B7b (D-M1-16; migration design 4.1 row B7 "D-M1-16 offline test for the marker fallback"; port review 2.8, 6 item 11):
// part 27's data root. ModuleContext passes TwinCells' data root, except when TwinCells' marker CoopPadFix.state is absent
// and an old marker exists in the sibling folder CoopPack (the Alpha2 pack) or CoopPadFix (the standalone part) of
// coremod\data: then the old folder, CoopPack first. Only row 27 gets the fallback. The file test is a stand-in here (no
// disk); G10 install-once runs the same rule on real folders with the real part 27 (its StatePath is the old marker's).
// No native row can see this path: every native row runs with COOP_PROBE=1, whose marker lives under <game>\qa\CoopPadFix
// (migration design 5.2 P5, risk K8).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TwinCells.Platform;

namespace TwinCells.Tests.Offline
{
    public static class ModuleContextTests
    {
        private static readonly string Data = Path.Combine("C:" + Path.DirectorySeparatorChar, "game", "coremod", "data");
        private static readonly string Twin = Path.Combine(Data, "TwinCells");
        private static readonly string Pack = Path.Combine(Data, "CoopPack");
        private static readonly string Standalone = Path.Combine(Data, "CoopPadFix");

        private static string Marker(string root) => Path.Combine(root, "CoopPadFix.state");

        private static string? Root(string? dataRoot, params string[] markers)
        {
            var set = new HashSet<string>(markers.Select(Marker), StringComparer.Ordinal);
            return ModuleContext.PadMarkerRoot(dataRoot, p => set.Contains(p));
        }

        public static void TestPadMarkerRootFallback(TestContext ctx)
        {
            TestContext.Equal("CoopPadFix.state", ModuleContext.PadMarkerFile, "the marker file name (PadFixRules.StateFileName; G10 install-once compares both)");
            TestContext.Equal("CoopPack,CoopPadFix", string.Join(",", ModuleContext.OldPadRoots), "the old folders, the pack's first");
            TestContext.Equal(Twin, Root(Twin), "no marker anywhere: TwinCells' data root (the part decides and records there)");
            TestContext.Equal(Twin, Root(Twin, Twin), "TwinCells' own marker: TwinCells' data root");
            TestContext.Equal(Twin, Root(Twin, Twin, Pack, Standalone), "TwinCells' own marker wins over the old ones");
            TestContext.Equal(Pack, Root(Twin, Pack), "only the Alpha2 pack's marker: its folder coremod\\data\\CoopPack (read there; a present marker is kept-marker, no write)");
            TestContext.Equal(Standalone, Root(Twin, Standalone), "only the standalone part's marker: its folder coremod\\data\\CoopPadFix");
            TestContext.Equal(Pack, Root(Twin, Pack, Standalone), "both old markers: the pack's first");
            TestContext.Equal(Pack, Root(Twin + Path.DirectorySeparatorChar, Pack), "a data root with a trailing separator finds the same sibling");
            TestContext.Equal(Twin, Root(Twin, Path.Combine(Data, "Other")), "a marker in another sibling folder is not read");
            TestContext.Equal(null, Root(null, Pack), "no data root (offline): null stays null");
            TestContext.Equal("", Root("", Pack), "an empty data root stays empty");
            TestContext.Equal(Twin, ModuleContext.PadMarkerRoot(Twin, _ => throw new IOException("denied")), "a file test that throws keeps TwinCells' data root");
            var asked = new List<string>();
            ModuleContext.PadMarkerRoot(Twin, p => { asked.Add(p); return false; });
            TestContext.Equal(string.Join("|", new[] { Marker(Twin), Marker(Pack), Marker(Standalone) }), string.Join("|", asked), "it asks for exactly the three marker files, TwinCells' first");
        }

        public static void TestOnlyRow27GetsTheFallback(TestContext ctx)
        {
            var packOnly = new HashSet<string>(new[] { Marker(Pack) }, StringComparer.Ordinal);
            foreach (var row in ModuleTable.Rows)
            {
                var c = new ModuleContext(row, Twin, _ => { }, p => packOnly.Contains(p));
                TestContext.Equal(row.Id == ModuleId.Pad ? Pack : Twin, c.DataRoot, "row " + row.Number + " data root with only the pack's marker");
                TestContext.True(c.Id == row.Id && c.Name == row.Name && c.Version == row.Version, "row " + row.Number + " context fields");
                TestContext.Equal(null, new ModuleContext(row, null, _ => { }, p => true).DataRoot, "row " + row.Number + " without a data root");
            }

            TestContext.Equal(Twin, new ModuleContext(ModuleTable.Row(ModuleId.Pad), Twin, _ => { }, p => false).DataRoot, "row 27 without any marker: TwinCells' data root");
        }
    }
}
