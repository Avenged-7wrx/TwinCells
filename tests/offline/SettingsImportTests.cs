// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Settings import (decision D6, project plan section 5.8) and the menu config location. The import result is also read back
// into the real data class (legacy/MultiplayerSettingsStorage.cs, compiled in) with Newtonsoft, as the mod does.
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using DeadCellsMultiplayerMod;
using TwinCells.Settings;

namespace TwinCells.Tests.Offline
{
    public static class SettingsImportTests
    {
        // ShowPerfLogs is a diagnostics switch and is not imported (owner decision D-a, 2026-11-17).
        private static readonly string[] Expected5 =
        {
            "EnableMobsSync", "MobsInterpolationQuality", "MobsHpMultiplier", "BossesHpMultiplier", "SyncVerticalPosition",
        };

        public static void TestFixtureImportExcludesDebugKeysAndLeavesOldFileUnchanged(TestContext ctx)
        {
            var path = Path.Combine(ctx.Need("FixtureDir"), "legacy-settings.json");
            var before = SHA256.HashData(File.ReadAllBytes(path));
            var writeTimeBefore = File.GetLastWriteTimeUtc(path);

            // The mod reads the old file through a read-only FileStream; do the same here.
            string text;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
                text = reader.ReadToEnd();
            var result = LegacySettingsImport.Import(text);

            TestContext.True(result.SourcePresent && result.SourceParsed, "fixture parsed");
            TestContext.SameItems(Expected5, result.ImportedKeys, "imported keys");
            TestContext.Equal(15, result.Excluded, "excluded count (9 Module*Enabled + 5 Debug* + ShowPerfLogs)");
            TestContext.SameItems(LegacySettingsImport.ModuleSwitchKeys.Concat(LegacySettingsImport.DebugKeys).Concat(LegacySettingsImport.DiagnosticKeys),
                result.ExcludedKeys, "excluded keys");
            TestContext.Equal(0, result.Failed, "failed");
            TestContext.Equal(0, result.Unknown, "unknown");
            TestContext.True(result.Json.IndexOf("Debug", StringComparison.OrdinalIgnoreCase) < 0, "no Debug* key in the imported JSON");
            TestContext.True(result.Json.IndexOf("Module", StringComparison.OrdinalIgnoreCase) < 0, "no Module*Enabled key in the imported JSON");
            TestContext.True(result.Json.IndexOf("ShowPerfLogs", StringComparison.OrdinalIgnoreCase) < 0, "no ShowPerfLogs in the imported JSON");

            // Read back into the real data class, as MultiplayerSettingsStorage.EnsureLegacyImportUnsafe does.
            var data = Newtonsoft.Json.JsonConvert.DeserializeObject<MultiplayerSettingsData>(result.Json)!;
            TestContext.Equal(false, data.EnableMobsSync, "EnableMobsSync imported");
            TestContext.Equal(0.55, data.MobsInterpolationQuality, "MobsInterpolationQuality imported");
            TestContext.Equal(2.5, data.MobsHpMultiplier, "MobsHpMultiplier imported");
            TestContext.Equal(3.0, data.BossesHpMultiplier, "BossesHpMultiplier imported");
            TestContext.Equal("Normal", data.CoopDifficulty, "older settings get the default preset");
            TestContext.Equal(true, data.SyncVerticalPosition, "SyncVerticalPosition imported");
            TestContext.Equal(false, data.ShowPerfLogs, "ShowPerfLogs at default (fixture: true; decision D-a)");
            TestContext.Equal(false, data.DebugPlayerImmortal, "DebugPlayerImmortal at default (fixture: true)");
            TestContext.Equal(true, data.ModuleMobsSynchronizationEnabled, "ModuleMobsSynchronizationEnabled at default (fixture: false)");
            TestContext.Equal(false, data.DebugUseExplorersRune, "DebugUseExplorersRune at default");
            TestContext.Equal(false, data.DebugMobsSyncTrace, "DebugMobsSyncTrace at default");
            TestContext.Equal(false, data.DebugBossSyncTrace, "DebugBossSyncTrace at default");
            TestContext.Equal(MultiplayerSettingsStorage.NoStartPerkValue, data.DebugStartPerkId, "DebugStartPerkId at default");

            var after = SHA256.HashData(File.ReadAllBytes(path));
            TestContext.True(before.AsSpan().SequenceEqual(after), "old file bytes unchanged");
            TestContext.Equal(writeTimeBefore, File.GetLastWriteTimeUtc(path), "old file write time unchanged");
            ctx.Note("imported=" + result.Imported + " excluded=" + result.Excluded + " failed=" + result.Failed + " unknown=" + result.Unknown +
                     " oldSha256=" + Convert.ToHexString(before).Substring(0, 16));
        }

        public static void TestWrongKindDuplicateUnknownAndCase(TestContext ctx)
        {
            var json = "{ \"enablemobssync\": true, \"MobsHpMultiplier\": \"2\", \"ShowPerfLogs\": true, \"ShowPerfLogs\": false," +
                       " \"SomethingNew\": 1, \"MobsInterpolationQuality\": 0.3, \"DebugPlayerImmortal\": true }";
            var r = LegacySettingsImport.Import(json);
            TestContext.SameItems(new[] { "EnableMobsSync", "MobsInterpolationQuality" }, r.ImportedKeys, "imported (case-insensitive key, canonical name)");
            TestContext.SameItems(new[] { "MobsHpMultiplier" }, r.FailedKeys, "failed: string for a number");
            TestContext.SameItems(new[] { "SomethingNew" }, r.UnknownKeys, "unknown");
            // Decision D-a: ShowPerfLogs is excluded (counted once, although repeated), not failed.
            TestContext.SameItems(new[] { "ShowPerfLogs", "DebugPlayerImmortal" }, r.ExcludedKeys, "excluded: diagnostics switch (repeated) and debug key");
            var data = Newtonsoft.Json.JsonConvert.DeserializeObject<MultiplayerSettingsData>(r.Json)!;
            TestContext.Equal(1.0, data.MobsHpMultiplier, "failed key stays at default");
            TestContext.Equal(false, data.ShowPerfLogs, "excluded ShowPerfLogs stays at default");
            TestContext.Equal(true, data.EnableMobsSync, "EnableMobsSync");
        }

        public static void TestRepeatedImportKeyFails(TestContext ctx)
        {
            // A key that occurs more than once (in any spelling) is ambiguous: failed, left at its default. Until decision
            // D-a the repeated ShowPerfLogs above covered this rule; it is an excluded key now, so an import key is used.
            var r = LegacySettingsImport.Import("{ \"SyncVerticalPosition\": true, \"syncverticalposition\": false, \"EnableMobsSync\": false }");
            TestContext.SameItems(new[] { "SyncVerticalPosition" }, r.FailedKeys, "failed: repeated key (case-insensitive)");
            TestContext.SameItems(new[] { "EnableMobsSync" }, r.ImportedKeys, "imported");
            TestContext.Equal(0, r.Excluded, "excluded");
            TestContext.Equal(0, r.Unknown, "unknown");
            TestContext.True(r.Json.IndexOf("SyncVerticalPosition", StringComparison.OrdinalIgnoreCase) < 0, "repeated key not in the imported JSON");
            var data = Newtonsoft.Json.JsonConvert.DeserializeObject<MultiplayerSettingsData>(r.Json)!;
            TestContext.Equal(false, data.SyncVerticalPosition, "repeated key stays at default false (first value was true)");
            TestContext.Equal(false, data.EnableMobsSync, "EnableMobsSync imported (default true)");
        }

        public static void TestEmptyAndBrokenSources(TestContext ctx)
        {
            var empty = LegacySettingsImport.Import("   ");
            TestContext.True(!empty.SourcePresent && empty.Json == "{}", "whitespace: nothing to import");
            var none = LegacySettingsImport.Import(null);
            TestContext.True(!none.SourcePresent, "null: nothing to import");
            var broken = LegacySettingsImport.Import("{ \"EnableMobsSync\": tru");
            TestContext.True(broken.SourcePresent && !broken.SourceParsed && broken.Error.Length > 0, "broken JSON reported, nothing imported");
            var array = LegacySettingsImport.Import("[1,2]");
            TestContext.True(array.SourcePresent && !array.SourceParsed, "non-object root reported");
        }

        public static void TestShouldImportTruthTable(TestContext ctx)
        {
            var none = LegacySettingsImport.Marker.None;
            var done = LegacySettingsImport.Marker.Done;
            var retry = LegacySettingsImport.Marker.Retry;
            TestContext.Equal(true, LegacySettingsImport.ShouldImport(none, false, true), "no TwinCells settings, old file present");
            TestContext.Equal(false, LegacySettingsImport.ShouldImport(none, true, true), "TwinCells settings exist: never again");
            TestContext.Equal(false, LegacySettingsImport.ShouldImport(none, false, false), "no old file");
            TestContext.Equal(false, LegacySettingsImport.ShouldImport(none, true, false), "TwinCells settings exist, no old file");
            // Review R2-5: the marker makes it once, and a failed read is retried.
            TestContext.Equal(false, LegacySettingsImport.ShouldImport(done, false, true), "done + TwinCells settings deleted by the player: old values do not come back");
            TestContext.Equal(true, LegacySettingsImport.ShouldImport(retry, true, true), "retry after a failed read, although defaults were saved meanwhile");
            TestContext.Equal(false, LegacySettingsImport.ShouldImport(retry, true, false), "retry, but the old file is gone");
            TestContext.Equal(done, LegacySettingsImport.ParseMarker("done imported 2026-11-16T00:00:00Z\n"), "parse done");
            TestContext.Equal(retry, LegacySettingsImport.ParseMarker("RETRY read failed"), "parse retry");
            TestContext.Equal(none, LegacySettingsImport.ParseMarker("  "), "parse empty");
            TestContext.Equal(none, LegacySettingsImport.ParseMarker("garbage"), "parse unknown");
            TestContext.True(LegacySettingsImport.SkipReason(done, false, true).StartsWith("already decided", StringComparison.Ordinal), "skip reason done");
            TestContext.Equal("no legacy settings file", LegacySettingsImport.SkipReason(none, false, false), "skip reason no file");
            TestContext.Equal("TwinCells settings exist", LegacySettingsImport.SkipReason(none, true, true), "skip reason own settings");
        }

        public static void TestDebugKeySetsMatchTheDataClass(TestContext ctx)
        {
            // Every property belongs to an import set or is explicitly local to Twin Cells.
            var props = typeof(MultiplayerSettingsData).GetProperties().Select(p => p.Name).ToArray();
            var localOnly = new[]
            {
                nameof(MultiplayerSettingsData.CoopDifficulty),
                nameof(MultiplayerSettingsData.GuideEnabled),
                nameof(MultiplayerSettingsData.GuideSeen)
            };
            var all = LegacySettingsImport.ImportKeys.Concat(LegacySettingsImport.ModuleSwitchKeys).Concat(LegacySettingsImport.DebugKeys)
                .Concat(LegacySettingsImport.DiagnosticKeys).Concat(localOnly).ToArray();
            TestContext.SameItems(props, all, "known import and Twin Cells-only properties");
            var old = LegacySettingsImport.Import("{\"CoopDifficulty\":\"Hard\",\"GuideEnabled\":false,\"GuideSeen\":true}");
            TestContext.SameItems(localOnly, old.UnknownKeys, "difficulty and guide preferences are local");
            var data = Newtonsoft.Json.JsonConvert.DeserializeObject<MultiplayerSettingsData>(old.Json)!;
            TestContext.Equal(true, data.GuideEnabled, "missing guide toggle defaults on");
            TestContext.Equal(false, data.GuideSeen, "missing guide history defaults unseen");
            TestContext.Equal(5, LegacySettingsImport.ImportKeys.Count, "5 imported keys");
            TestContext.Equal(9, LegacySettingsImport.ModuleSwitchKeys.Count, "9 module switches");
            TestContext.Equal(5, LegacySettingsImport.DebugKeys.Count, "5 debug keys");
            TestContext.Equal(1, LegacySettingsImport.DiagnosticKeys.Count, "1 diagnostic key (ShowPerfLogs, decision D-a)");
            TestContext.True(LegacySettingsImport.ModuleSwitchKeys.All(k => k.StartsWith("Module", StringComparison.Ordinal) && k.EndsWith("Enabled", StringComparison.Ordinal)), "Module*Enabled names");
            TestContext.True(LegacySettingsImport.DebugKeys.All(k => k.StartsWith("Debug", StringComparison.Ordinal)), "Debug* names");
        }

        public static void TestMenuConfigLocation(TestContext ctx)
        {
            var root = Path.Combine(Path.GetTempPath(), "game");
            var own = MenuConfigLocation.WritePath(root);
            var legacy = MenuConfigLocation.LegacyPath(root);
            TestContext.Equal(Path.Combine(root, "mods", "TwinCells", "config.json"), own, "write path");
            TestContext.Equal(Path.Combine(root, "mods", "DeadCellsMultiplayerMod", "config.json"), legacy, "legacy path");
            TestContext.Equal(own, MenuConfigLocation.ChooseReadPath(own, true, legacy, true), "own file wins");
            TestContext.Equal(legacy, MenuConfigLocation.ChooseReadPath(own, false, legacy, true), "legacy file read until ours exists");
            TestContext.Equal<string?>(null, MenuConfigLocation.ChooseReadPath(own, false, legacy, false), "neither: defaults");
        }
    }
}
