// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// One-time, read-only import of the base mod settings (decision D6, project plan section 5.8). Pure: the caller reads the old
// file (read-only) and hands its text in; this file never touches the disk. tests/offline/SettingsImportTests.cs runs it.
//
// Source: coremod/config/DeadCellsMultiplayerMod.MultiplayerSettings.json, written by DCCM Config<T> (Newtonsoft,
// indented, property names as in MultiplayerSettingsData). Target: TwinCells.Settings.json with the same data class.
//
// Rules:
//   * Import only once (ShouldImport): when the TwinCells settings file does not exist yet, or when the previous start
//     could not read the old file. The decision is recorded in coremod/config/TwinCells.Settings.import.txt.
//   * Copy the 5 player settings: EnableMobsSync, MobsInterpolationQuality, MobsHpMultiplier, BossesHpMultiplier,
//     SyncVerticalPosition. Values keep their JSON kind; a value of the wrong kind is "failed" and the key stays at its
//     default. Clamping is left to MultiplayerSettingsStorage (EnsureDataNormalizedUnsafe), as for any file.
//   * Exclude every debug key (V17, V20): the 9 Module*Enabled switches and the 5 Debug* keys, and the diagnostics
//     switch ShowPerfLogs (owner decision D-a, 2026-11-17: it sits on the Debug page, which players will not see, so
//     an imported "on" could not be turned off). All 15 start at their defaults in TwinCells.
//   * Keys are matched case-insensitively, as Newtonsoft does when it reads the old file. Keys this table does not know
//     are counted as "unknown" and dropped.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace TwinCells.Settings
{
    public sealed class LegacySettingsImportResult
    {
        /// <summary>False when the old text was absent or empty (nothing to import).</summary>
        public bool SourcePresent { get; internal set; }

        /// <summary>False when the old text was present but not a JSON object (nothing imported).</summary>
        public bool SourceParsed { get; internal set; }

        /// <summary>The imported keys as a JSON object (canonical key names), or "{}" when nothing was imported.</summary>
        public string Json { get; internal set; } = "{}";

        public List<string> ImportedKeys { get; } = new List<string>();
        public List<string> ExcludedKeys { get; } = new List<string>();
        public List<string> FailedKeys { get; } = new List<string>();
        public List<string> UnknownKeys { get; } = new List<string>();

        public int Imported => ImportedKeys.Count;
        public int Excluded => ExcludedKeys.Count;
        public int Failed => FailedKeys.Count;
        public int Unknown => UnknownKeys.Count;

        /// <summary>Parse error message, when <see cref="SourceParsed"/> is false.</summary>
        public string Error { get; internal set; } = string.Empty;
    }

    public static class LegacySettingsImport
    {
        private enum Kind { Bool, Number }

        /// <summary>Keys copied from the old file, with the JSON kind they must have.</summary>
        public static readonly IReadOnlyList<string> ImportKeys = new[]
        {
            "EnableMobsSync",
            "MobsInterpolationQuality",
            "MobsHpMultiplier",
            "BossesHpMultiplier",
            "SyncVerticalPosition",
        };

        // The JSON kind of ImportKeys[index]: the three multipliers/quality values are numbers, the rest booleans.
        // (A switch, not a static array: an array initialiser would add a compiler-made <PrivateImplementationDetails>
        // field to the assembly, one more G-IL difference for nothing.)
        private static Kind KindOf(int importIndex)
        {
            switch (importIndex)
            {
                case 1:
                case 2:
                case 3:
                    return Kind.Number;
                default:
                    return Kind.Bool;
            }
        }

        /// <summary>The 9 module switches of the debug section (MultiplayerSettingsData.Module*Enabled).</summary>
        public static readonly IReadOnlyList<string> ModuleSwitchKeys = new[]
        {
            "ModuleMultiplayerModLangEnabled",
            "ModuleCineHooksEnabled",
            "ModuleMultiplayerUIEnabled",
            "ModuleLevelInitEnabled",
            "ModuleMobsSynchronizationEnabled",
            "ModuleMinimapRevealEnabled",
            "ModuleLevelExitSyncEnabled",
            "ModuleInteractionSyncEnabled",
            "ModuleConnectionUIEnabled",
        };

        /// <summary>The 5 debug keys (MultiplayerSettingsData.Debug*).</summary>
        public static readonly IReadOnlyList<string> DebugKeys = new[]
        {
            "DebugPlayerImmortal",
            "DebugUseExplorersRune",
            "DebugMobsSyncTrace",
            "DebugBossSyncTrace",
            "DebugStartPerkId",
        };

        /// <summary>
        /// Diagnostics switches outside the Module*/Debug* names that are not imported either (decision D-a):
        /// MultiplayerSettingsData.ShowPerfLogs (hitch lines in the log, Debug page).
        /// </summary>
        public static readonly IReadOnlyList<string> DiagnosticKeys = new[]
        {
            "ShowPerfLogs",
        };

        /// <summary>
        /// Marker file next to the settings (coremod/config) that records the import decision (review R2-5), so the import
        /// is "once" even when the player later deletes TwinCells.Settings.json to reset it, and so a start whose read of
        /// the old file failed retries on the next start. First word "done" or "retry"; the rest is information.
        /// </summary>
        public const string MarkerFileName = "TwinCells.Settings.import.txt";

        public enum Marker
        {
            None = 0,
            Done = 1,
            Retry = 2,
        }

        public static Marker ParseMarker(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return Marker.None;
            // First word (no char[] literal: that would add a <PrivateImplementationDetails> data field).
            var trimmed = text.Trim();
            var end = 0;
            while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end]))
                end++;
            var word = trimmed.Substring(0, end);
            if (string.Equals(word, "done", StringComparison.OrdinalIgnoreCase))
                return Marker.Done;
            if (string.Equals(word, "retry", StringComparison.OrdinalIgnoreCase))
                return Marker.Retry;
            return Marker.None;
        }

        /// <summary>
        /// Import when the old file exists and either nothing was decided yet and the TwinCells settings do not exist,
        /// or the last attempt could not read the old file (marker "retry"). A "done" marker never imports again.
        /// </summary>
        public static bool ShouldImport(Marker marker, bool twinCellsSettingsExist, bool legacySettingsExist)
            => legacySettingsExist && (marker == Marker.Retry || (marker == Marker.None && !twinCellsSettingsExist));

        /// <summary>Log reason when <see cref="ShouldImport"/> is false.</summary>
        public static string SkipReason(Marker marker, bool twinCellsSettingsExist, bool legacySettingsExist)
            => marker == Marker.Done ? "already decided (" + MarkerFileName + ")"
                : !legacySettingsExist ? "no legacy settings file"
                : "TwinCells settings exist";

        public static LegacySettingsImportResult Import(string? legacyJson)
        {
            var result = new LegacySettingsImportResult();
            if (string.IsNullOrWhiteSpace(legacyJson))
                return result;

            result.SourcePresent = true;
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(legacyJson, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                });
            }
            catch (JsonException ex)
            {
                result.Error = ex.Message;
                return result;
            }

            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    result.Error = "root is " + document.RootElement.ValueKind;
                    return result;
                }

                result.SourceParsed = true;

                // Group by name (case-insensitive, first spelling kept). A key that occurs more than once is ambiguous
                // and counts as failed, whatever its kind.
                var order = new List<string>();
                var values = new Dictionary<string, List<JsonElement>>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!values.TryGetValue(property.Name, out var list))
                    {
                        values.Add(property.Name, list = new List<JsonElement>());
                        order.Add(property.Name);
                    }

                    list.Add(property.Value);
                }

                var buffer = new MemoryStream();
                using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    foreach (var name in order)
                    {
                        var list = values[name];
                        var importIndex = IndexOf(ImportKeys, name);
                        if (importIndex >= 0)
                        {
                            var canonical = ImportKeys[importIndex];
                            if (list.Count == 1 && TryWrite(writer, canonical, KindOf(importIndex), list[0]))
                                result.ImportedKeys.Add(canonical);
                            else
                                result.FailedKeys.Add(canonical);
                        }
                        else if (IndexOf(ModuleSwitchKeys, name) >= 0 || IndexOf(DebugKeys, name) >= 0 ||
                                 IndexOf(DiagnosticKeys, name) >= 0)
                        {
                            result.ExcludedKeys.Add(name);
                        }
                        else
                        {
                            result.UnknownKeys.Add(name);
                        }
                    }

                    writer.WriteEndObject();
                }

                result.Json = Encoding.UTF8.GetString(buffer.ToArray());
            }

            return result;
        }

        private static bool TryWrite(Utf8JsonWriter writer, string name, Kind kind, JsonElement value)
        {
            switch (kind)
            {
                case Kind.Bool:
                    if (value.ValueKind != JsonValueKind.True && value.ValueKind != JsonValueKind.False)
                        return false;
                    writer.WriteBoolean(name, value.GetBoolean());
                    return true;
                case Kind.Number:
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) ||
                        double.IsNaN(number) || double.IsInfinity(number))
                        return false;
                    writer.WriteNumber(name, number);
                    return true;
                default:
                    return false;
            }
        }

        private static int IndexOf(IReadOnlyList<string> keys, string name)
        {
            for (var i = 0; i < keys.Count; i++)
            {
                if (string.Equals(keys[i], name, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return -1;
        }
    }
}
