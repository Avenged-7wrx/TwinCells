using System;
using System.IO;
using System.Runtime.CompilerServices;
using SettingsSnapshot = DeadCellsMultiplayerMod.MultiplayerSettingsData.SettingsSnapshot;
using ModCore.Storage;
using TwinCells.Difficulty;

namespace DeadCellsMultiplayerMod;

public enum DebugModuleId
{
    MultiplayerModLang,
    CineHooks,
    MultiplayerUI,
    LevelInit,
    MobsSynchronization,
    MinimapReveal,
    LevelExitSync,
    InteractionSync,
    ConnectionUI
}

public sealed class MultiplayerSettingsData
{
    // Keep the public JSON shape. The immutable frame view copies the flags directly,
    // so loading it cannot call an unrelated (possibly patched) settings getter.
    internal sealed class SettingsSnapshot(MultiplayerSettingsData data)
    {
        internal readonly bool EnableMobsSync = data._enableMobsSync;
        internal readonly bool SyncVerticalPosition = data._syncVerticalPosition;
        internal readonly bool DebugPlayerImmortal = data._debugPlayerImmortal;
        internal readonly bool DebugUseExplorersRune = data._debugUseExplorersRune;
        internal readonly bool DebugMobsSyncTrace = data._debugMobsSyncTrace;
        internal readonly bool DebugBossSyncTrace = data._debugBossSyncTrace;
        internal readonly bool ShowPerfLogs = data._showPerfLogs;
        internal readonly double MobsInterpolationQuality = data.MobsInterpolationQuality;
        internal readonly double MobsHpMultiplier = data.MobsHpMultiplier;
        internal readonly double BossesHpMultiplier = data.BossesHpMultiplier;
        internal readonly string DebugStartPerkId = data.DebugStartPerkId;
    }

    private bool _enableMobsSync = true, _syncVerticalPosition, _debugPlayerImmortal, _debugUseExplorersRune;
    private bool _debugMobsSyncTrace, _debugBossSyncTrace, _showPerfLogs;

    public bool EnableMobsSync { get => _enableMobsSync; set => _enableMobsSync = value; }

    public double MobsInterpolationQuality { get; set; } = 0.20;

    public double MobsHpMultiplier { get; set; } = 1.0;

    public double BossesHpMultiplier { get; set; } = 1.0;

    public string CoopDifficulty { get; set; } = nameof(TwinCells.Difficulty.CoopDifficulty.Normal);

    public bool SyncVerticalPosition { get => _syncVerticalPosition; set => _syncVerticalPosition = value; }

    public bool GuideEnabled { get; set; } = true;

    public bool GuideSeen { get; set; }

    public bool ModuleMultiplayerModLangEnabled { get; set; } = true;

    public bool ModuleCineHooksEnabled { get; set; } = true;

    public bool ModuleMultiplayerUIEnabled { get; set; } = true;

    public bool ModuleLevelInitEnabled { get; set; } = true;

    public bool ModuleMobsSynchronizationEnabled { get; set; } = true;

    public bool ModuleMinimapRevealEnabled { get; set; } = true;

    public bool ModuleLevelExitSyncEnabled { get; set; } = true;

    public bool ModuleInteractionSyncEnabled { get; set; } = true;

    public bool ModuleConnectionUIEnabled { get; set; } = true;

    public bool DebugPlayerImmortal { get => _debugPlayerImmortal; set => _debugPlayerImmortal = value; }

    public bool DebugUseExplorersRune { get => _debugUseExplorersRune; set => _debugUseExplorersRune = value; }

    public bool DebugMobsSyncTrace { get => _debugMobsSyncTrace; set => _debugMobsSyncTrace = value; }

    public bool DebugBossSyncTrace { get => _debugBossSyncTrace; set => _debugBossSyncTrace = value; }

    public bool ShowPerfLogs { get => _showPerfLogs; set => _showPerfLogs = value; }

    public string DebugStartPerkId { get; set; } = MultiplayerSettingsStorage.NoStartPerkValue;
}

public static class MultiplayerSettingsStorage
{
    // Twin Cells (M0b): coremod/config/TwinCells.Settings.json. The base mod's file is imported once, read-only
    // (EnsureLegacyImportUnsafe; decision D6, project plan section 5.8).
    private const string ConfigName = TwinCells.Identity.Product.SettingsConfigName;
    private const double InterpolationMin = 0.20;
    private const double InterpolationMax = 1.00;
    private const double HpMultiplierMin = 0.25;
    private const double HpMultiplierMax = 8.00;
    public const string NoStartPerkValue = "None";

    private static readonly object SyncRoot = new();
    private static readonly Config<MultiplayerSettingsData> Config = new(ConfigName);
    private static readonly Lazy<bool> DebugSection = new(ResolveDebugSectionEnabledUnsafe);
    private static volatile SettingsSnapshot? _snapshot;

    // First load (also after a failed save) is serialized with config writers.
    // Once published, a snapshot has no reference to the mutable Config.Value.
    private static SettingsSnapshot LoadSnapshot()
    {
        lock (SyncRoot)
        {
            if (_snapshot == null)
                EnsureDataNormalizedUnsafe();
            return _snapshot!;
        }
    }

    // Zero until first read. The guide can then check the live toggle without the settings lock.
    private static volatile int _guideEnabledCache;

    internal static bool GuideEnabled
    {
        get
        {
            int cached = _guideEnabledCache;
            if (cached != 0)
                return cached > 0;
            lock (SyncRoot)
            {
                bool enabled = EnsureDataNormalizedUnsafe().GuideEnabled;
                _guideEnabledCache = enabled ? 1 : -1;
                return enabled;
            }
        }
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                bool previous = data.GuideEnabled;
                if (previous != value)
                {
                    data.GuideEnabled = value;
                    try
                    {
                        SaveUnsafe();
                    }
                    catch
                    {
                        data.GuideEnabled = previous;
                        throw;
                    }
                }
                _guideEnabledCache = value ? 1 : -1;
            }
        }
    }

    internal static bool GuideSeen
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().GuideSeen;
        }
    }

    internal static void SetGuideSeen(bool value)
    {
        lock (SyncRoot)
        {
            var data = EnsureDataNormalizedUnsafe();
            bool previous = data.GuideSeen;
            if (previous == value)
                return;
            data.GuideSeen = value;
            try
            {
                SaveUnsafe();
            }
            catch
            {
                data.GuideSeen = previous;
                throw;
            }
        }
    }

    internal static CoopDifficulty CoopDifficultyPreference
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().CoopDifficulty switch
                {
                    nameof(CoopDifficulty.Easy) => CoopDifficulty.Easy,
                    nameof(CoopDifficulty.Normal) => CoopDifficulty.Normal,
                    nameof(CoopDifficulty.Hard) => CoopDifficulty.Hard,
                    _ => CoopDifficultyRules.Default,
                };
        }
        set
        {
            if (!CoopDifficultyRules.IsLevel(value))
                return;
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                var name = value.ToString();
                if (data.CoopDifficulty == name)
                    return;
                data.CoopDifficulty = name;
                SaveUnsafe();
            }
        }
    }

    public static bool IsDebugSectionEnabled => DebugSection.Value;

    public static bool EnableMobsSync
    {
        // Harmony users (including Shared Loot checks) intercept this getter.
        [MethodImpl(MethodImplOptions.NoInlining)]
        get => (_snapshot ?? LoadSnapshot()).EnableMobsSync;
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.EnableMobsSync == value)
                    return;

                data.EnableMobsSync = value;
                SaveUnsafe();
            }
        }
    }

    public static double MobsInterpolationQuality
    {
        get => (_snapshot ?? LoadSnapshot()).MobsInterpolationQuality;
        set
        {
            lock (SyncRoot)
            {
                var clamped = Clamp(value, InterpolationMin, InterpolationMax);
                var data = EnsureDataNormalizedUnsafe();
                if (Approximately(data.MobsInterpolationQuality, clamped))
                    return;

                data.MobsInterpolationQuality = clamped;
                SaveUnsafe();
            }
        }
    }

    public static double MobsHpMultiplier
    {
        get => (_snapshot ?? LoadSnapshot()).MobsHpMultiplier;
        set
        {
            lock (SyncRoot)
            {
                var clamped = Clamp(value, HpMultiplierMin, HpMultiplierMax);
                var data = EnsureDataNormalizedUnsafe();
                if (Approximately(data.MobsHpMultiplier, clamped))
                    return;

                data.MobsHpMultiplier = clamped;
                SaveUnsafe();
            }
        }
    }

    public static double BossesHpMultiplier
    {
        get => (_snapshot ?? LoadSnapshot()).BossesHpMultiplier;
        set
        {
            lock (SyncRoot)
            {
                var clamped = Clamp(value, HpMultiplierMin, HpMultiplierMax);
                var data = EnsureDataNormalizedUnsafe();
                if (Approximately(data.BossesHpMultiplier, clamped))
                    return;

                data.BossesHpMultiplier = clamped;
                SaveUnsafe();
            }
        }
    }

    public static bool SyncVerticalPosition
    {
        get => (_snapshot ?? LoadSnapshot()).SyncVerticalPosition;
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.SyncVerticalPosition == value)
                    return;

                data.SyncVerticalPosition = value;
                SaveUnsafe();
            }
        }
    }

    public static bool DebugPlayerImmortal
    {
        get => (_snapshot ?? LoadSnapshot()).DebugPlayerImmortal;
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.DebugPlayerImmortal == value)
                    return;

                data.DebugPlayerImmortal = value;
                SaveUnsafe();
            }
        }
    }

    public static bool DebugUseExplorersRune
    {
        get => (_snapshot ?? LoadSnapshot()).DebugUseExplorersRune;
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.DebugUseExplorersRune == value)
                    return;

                data.DebugUseExplorersRune = value;
                SaveUnsafe();
            }
        }
    }

    public static bool DebugMobsSyncTrace
    {
        get => (_snapshot ?? LoadSnapshot()).DebugMobsSyncTrace;
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.DebugMobsSyncTrace == value)
                    return;

                data.DebugMobsSyncTrace = value;
                SaveUnsafe();
            }
        }
    }

    public static bool DebugBossSyncTrace
    {
        get => (_snapshot ?? LoadSnapshot()).DebugBossSyncTrace;
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.DebugBossSyncTrace == value)
                    return;

                data.DebugBossSyncTrace = value;
                SaveUnsafe();
            }
        }
    }

    public static bool ShowPerfLogs
    {
        get => (_snapshot ?? LoadSnapshot()).ShowPerfLogs;
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.ShowPerfLogs == value)
                    return;

                data.ShowPerfLogs = value;
                SaveUnsafe();
            }
        }
    }

    public static string DebugStartPerkId
    {
        get => (_snapshot ?? LoadSnapshot()).DebugStartPerkId;
        set
        {
            lock (SyncRoot)
            {
                var normalized = NormalizePerkId(value);
                var data = EnsureDataNormalizedUnsafe();
                if (string.Equals(data.DebugStartPerkId, normalized, StringComparison.Ordinal))
                    return;

                data.DebugStartPerkId = normalized;
                SaveUnsafe();
            }
        }
    }

    public static bool IsModuleEnabled(DebugModuleId moduleId)
    {
        lock (SyncRoot)
        {
            var data = EnsureDataNormalizedUnsafe();
            return moduleId switch
            {
                DebugModuleId.MultiplayerModLang => data.ModuleMultiplayerModLangEnabled,
                DebugModuleId.CineHooks => data.ModuleCineHooksEnabled,
                DebugModuleId.MultiplayerUI => data.ModuleMultiplayerUIEnabled,
                DebugModuleId.LevelInit => data.ModuleLevelInitEnabled,
                DebugModuleId.MobsSynchronization => data.ModuleMobsSynchronizationEnabled,
                DebugModuleId.MinimapReveal => data.ModuleMinimapRevealEnabled,
                DebugModuleId.LevelExitSync => data.ModuleLevelExitSyncEnabled,
                DebugModuleId.InteractionSync => data.ModuleInteractionSyncEnabled,
                DebugModuleId.ConnectionUI => data.ModuleConnectionUIEnabled,
                _ => true
            };
        }
    }

    public static void SetModuleEnabled(DebugModuleId moduleId, bool enabled)
    {
        lock (SyncRoot)
        {
            var data = EnsureDataNormalizedUnsafe();
            var changed = false;
            switch (moduleId)
            {
                case DebugModuleId.MultiplayerModLang:
                    changed = data.ModuleMultiplayerModLangEnabled != enabled;
                    data.ModuleMultiplayerModLangEnabled = enabled;
                    break;
                case DebugModuleId.CineHooks:
                    changed = data.ModuleCineHooksEnabled != enabled;
                    data.ModuleCineHooksEnabled = enabled;
                    break;
                case DebugModuleId.MultiplayerUI:
                    changed = data.ModuleMultiplayerUIEnabled != enabled;
                    data.ModuleMultiplayerUIEnabled = enabled;
                    break;
                case DebugModuleId.LevelInit:
                    changed = data.ModuleLevelInitEnabled != enabled;
                    data.ModuleLevelInitEnabled = enabled;
                    break;
                case DebugModuleId.MobsSynchronization:
                    changed = data.ModuleMobsSynchronizationEnabled != enabled;
                    data.ModuleMobsSynchronizationEnabled = enabled;
                    break;
                case DebugModuleId.MinimapReveal:
                    changed = data.ModuleMinimapRevealEnabled != enabled;
                    data.ModuleMinimapRevealEnabled = enabled;
                    break;
                case DebugModuleId.LevelExitSync:
                    changed = data.ModuleLevelExitSyncEnabled != enabled;
                    data.ModuleLevelExitSyncEnabled = enabled;
                    break;
                case DebugModuleId.InteractionSync:
                    changed = data.ModuleInteractionSyncEnabled != enabled;
                    data.ModuleInteractionSyncEnabled = enabled;
                    break;
                case DebugModuleId.ConnectionUI:
                    changed = data.ModuleConnectionUIEnabled != enabled;
                    data.ModuleConnectionUIEnabled = enabled;
                    break;
            }

            if (changed)
                SaveUnsafe();
        }
    }

    public static void Save()
    {
        lock (SyncRoot)
        {
            EnsureDataNormalizedUnsafe();
            SaveUnsafe();
        }
    }

    private static MultiplayerSettingsData EnsureDataNormalizedUnsafe()
    {
        EnsureLegacyImportUnsafe();
        var data = Config.Value ?? new MultiplayerSettingsData();
        bool changed = false;

        var interpolation = Clamp(data.MobsInterpolationQuality, InterpolationMin, InterpolationMax);
        if (!Approximately(data.MobsInterpolationQuality, interpolation))
        {
            data.MobsInterpolationQuality = interpolation;
            changed = true;
        }

        var mobsHp = Clamp(data.MobsHpMultiplier, HpMultiplierMin, HpMultiplierMax);
        if (!Approximately(data.MobsHpMultiplier, mobsHp))
        {
            data.MobsHpMultiplier = mobsHp;
            changed = true;
        }

        var bossesHp = Clamp(data.BossesHpMultiplier, HpMultiplierMin, HpMultiplierMax);
        if (!Approximately(data.BossesHpMultiplier, bossesHp))
        {
            data.BossesHpMultiplier = bossesHp;
            changed = true;
        }

        var normalizedPerkId = NormalizePerkId(data.DebugStartPerkId);
        if (!string.Equals(data.DebugStartPerkId, normalizedPerkId, StringComparison.Ordinal))
        {
            data.DebugStartPerkId = normalizedPerkId;
            changed = true;
        }

        if (!ReferenceEquals(Config.Value, data))
        {
            Config.Value = data;
            changed = true;
        }

        // Publish only normalized data, including after the one-time import.
        if (changed)
            Config.Save();
        if (changed || _snapshot == null)
            _snapshot = new SettingsSnapshot(data);

        return data;
    }

    private static bool _legacyImportChecked;

    // Twin Cells (M0b): one-time, read-only import of the base mod settings before the TwinCells settings are first
    // loaded. The old file is opened for reading only and never written. Debug keys are excluded
    // (TwinCells.Settings.LegacySettingsImport). The decision is recorded in a marker file next to the settings (review
    // R2-5): "done" never imports again, also after the player deletes TwinCells.Settings.json; "retry" (the old file
    // could not be read) imports on the next start.
    private static void EnsureLegacyImportUnsafe()
    {
        if (_legacyImportChecked)
            return;
        _legacyImportChecked = true;

        try
        {
            var legacyPath = Path.Combine(FolderInfo.Config.FullPath, TwinCells.Compat.LegacyNames.SettingsFileName);
            var markerPath = Path.Combine(FolderInfo.Config.FullPath, TwinCells.Settings.LegacySettingsImport.MarkerFileName);
            var marker = File.Exists(markerPath)
                ? TwinCells.Settings.LegacySettingsImport.ParseMarker(File.ReadAllText(markerPath))
                : TwinCells.Settings.LegacySettingsImport.Marker.None;
            var ownExists = File.Exists(Config.ConfigPath);
            var legacyExists = File.Exists(legacyPath);
            if (!TwinCells.Settings.LegacySettingsImport.ShouldImport(marker, ownExists, legacyExists))
            {
                Serilog.Log.Information(
                    "[TwinCells.Settings] Legacy settings import skipped: {Reason:l}",
                    TwinCells.Settings.LegacySettingsImport.SkipReason(marker, ownExists, legacyExists));
                if (marker != TwinCells.Settings.LegacySettingsImport.Marker.Done)
                    WriteLegacyImportMarker(markerPath, "done skipped");
                return;
            }

            string text;
            try
            {
                using (var stream = new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                    text = reader.ReadToEnd();
            }
            catch (Exception readError) when (readError is IOException || readError is UnauthorizedAccessException)
            {
                Serilog.Log.Warning(
                    "[TwinCells.Settings] Legacy settings import failed: {Error:l}. TwinCells starts with default settings and retries on the next start.",
                    readError.Message);
                WriteLegacyImportMarker(markerPath, "retry read failed");
                return;
            }

            var result = TwinCells.Settings.LegacySettingsImport.Import(text);
            if (!result.SourceParsed)
            {
                Serilog.Log.Warning(
                    "[TwinCells.Settings] Legacy settings import failed: {Error:l}. TwinCells starts with default settings.",
                    result.Error);
                WriteLegacyImportMarker(markerPath, "done not imported (unreadable content)");
                return;
            }

            var data = Newtonsoft.Json.JsonConvert.DeserializeObject<MultiplayerSettingsData>(result.Json) ?? new MultiplayerSettingsData();
            Config.Value = data;
            Config.Save();
            WriteLegacyImportMarker(markerPath, "done imported");
            Serilog.Log.Information(
                "[TwinCells.Settings] Imported legacy settings {Source:l}: imported={Imported} excluded={Excluded} failed={Failed} unknown={Unknown}",
                TwinCells.Compat.LegacyNames.SettingsConfigName,
                result.Imported,
                result.Excluded,
                result.Failed,
                result.Unknown);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(
                "[TwinCells.Settings] Legacy settings import failed: {Error:l}. TwinCells starts with default settings.",
                ex.Message);
        }
    }

    // The marker is Twin Cells' own file in coremod/config; the old settings file is never written.
    private static void WriteLegacyImportMarker(string markerPath, string state)
    {
        try
        {
            File.WriteAllText(markerPath, state + " " + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) + "\n");
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning("[TwinCells.Settings] Could not write {Marker:l}: {Error:l}", TwinCells.Settings.LegacySettingsImport.MarkerFileName, ex.Message);
        }
    }

    private static bool ResolveDebugSectionEnabledUnsafe()
    {
#if DEBUG
        return true;
#else
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; depth < 8 && dir != null; depth++)
            {
                var csprojPath = Path.Combine(dir.FullName, "TwinCells.csproj");
                if (File.Exists(csprojPath))
                {
                    var content = File.ReadAllText(csprojPath);
                    return content.IndexOf("<Debug>true</Debug>", StringComparison.OrdinalIgnoreCase) >= 0;
                }

                dir = dir.Parent;
            }
        }
        catch
        {
        }

        return false;
#endif
    }

    private static string NormalizePerkId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return NoStartPerkValue;

        var trimmed = value.Trim();
        return string.Equals(trimmed, NoStartPerkValue, StringComparison.OrdinalIgnoreCase)
            ? NoStartPerkValue
            : trimmed;
    }

    private static void SaveUnsafe()
    {
        try
        {
            Config.Save();
            _snapshot = new SettingsSnapshot(Config.Value!);
        }
        catch
        {
            // Some settings roll back in their setters. Read the resulting state
            // under SyncRoot on the next access, after the caller has unwound.
            _snapshot = null;
            throw;
        }
    }

    private static bool Approximately(double left, double right)
    {
        return Math.Abs(left - right) <= 0.0001;
    }

    private static double Clamp(double value, double min, double max)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return min;
        if (value < min)
            return min;
        if (value > max)
            return max;
        return value;
    }
}
