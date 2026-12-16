// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Globalization;
using TwinCells.Modes.SharedLoot;

namespace TwinCells.Difficulty;

internal enum CoopDifficulty { Unset, Easy, Normal, Hard }
internal enum DifficultySource { New, ContinueOrdinary, ContinuePair, Restart, Join }
internal readonly record struct DifficultyOptions(
    int Revision, int Mode, CoopDifficulty Level, int ContinueMode, CoopDifficulty ContinueLevel)
{
    internal bool HasSharedLoot => Mode != CoopDifficultyRules.Ordinary || ContinueMode != CoopDifficultyRules.Ordinary;
    internal int ModeFor(bool resume) => resume ? ContinueMode : Mode;
}

internal static class CoopDifficultyRules
{
    internal const CoopDifficulty Default = CoopDifficulty.Normal;
    internal const CoopDifficulty Legacy = CoopDifficulty.Easy;
    internal const int Ordinary = (int)LootMode.Ordinary;
    internal const int SharedLootProtocol = 105;
    internal const string OptionsTag = "COPTS|";
    internal const string AckTag = "COPTACK|";
    private const int MaxOptionsLineLength = 64;

    // Indexed by CoopDifficulty. Boss tuning has its own column in the same table.
    private static readonly (double MobHp, double BossHp, double Damage)[] PresetFactors =
    {
        (1.0, 1.0, 1.0), // Unset
        (1.0, 1.0, 1.0), // Easy
        (1.5, 2.0, 1.0), // Normal
        (1.5, 3.0, 1.5), // Hard
    };

    internal static bool IsLevel(CoopDifficulty level) => level is >= CoopDifficulty.Easy and <= CoopDifficulty.Hard;
    internal static bool IsMode(int mode) => mode is Ordinary or (int)LootMode.SharedLoot;

    internal static double Hp(CoopDifficulty level, bool boss = false)
    {
        var factors = PresetFactors[IsLevel(level) ? (int)level : 0];
        return boss ? factors.BossHp : factors.MobHp;
    }

    internal static double Damage(CoopDifficulty level) => PresetFactors[IsLevel(level) ? (int)level : 0].Damage;

    internal static CoopDifficulty Next(CoopDifficulty level) => level == CoopDifficulty.Hard
        ? CoopDifficulty.Easy : level + 1;

    internal static string SavedName(CoopDifficulty level, bool russian) => IsLevel(level)
        ? Name(level, russian) : Text("diffOld", russian);

    internal static string Name(CoopDifficulty level, bool russian) => level switch
    {
        CoopDifficulty.Easy => russian ? "Лёгкая" : "Easy",
        CoopDifficulty.Normal => russian ? "Нормальная" : "Normal",
        CoopDifficulty.Hard => russian ? "Сложная" : "Hard",
        _ => string.Empty,
    };

    internal static string Text(string key, bool russian, params object[] args)
    {
        var format = key switch
        {
            "difficulty" => russian ? "Сложность: {0}" : "Difficulty: {0}",
            "diffNew" => russian ? "Сложность (новый забег): {0}" : "Difficulty (new run): {0}",
            "diffOld" => russian ? "Лёгкая (старое сохранение)" : "Easy (old save)",
            "diffHelp" => russian ? "Здоровье врагов x{0}, урон врагов x{1}. Нажмите, чтобы сменить." :
                "Enemy health x{0}, enemy damage x{1}. Click to change.",
            "diffScope" => russian ? "Силовые поля, пилоны и бомбы боссов не меняют здоровье." :
                "Force fields, pylons and boss bombs keep normal health.",
            "diffSyncOff" => russian ? "Здоровье врагов меняется только с синхронизацией мобов." :
                "Enemy health scaling needs mob sync.",
            "diffContinue" => russian ? "Продолжение сохранит сложность забега: {0}" :
                "Continue keeps the saved run's difficulty: {0}",
            "diffClient" => russian ? "Сложность выбирает хост" : "The host chooses the difficulty",
            "diffLocked" => russian ? "Зафиксирована на этот забег" : "Fixed for this run",
            "diffChanged" => russian ? "Хост выбрал сложность: {0}. Нажмите Готов ещё раз." :
                "The host set the difficulty to {0}. Press Ready again.",
            "diffRun" => russian ? "Сложность: {0} (здоровье врагов x{1}, урон врагов x{2})" :
                "Difficulty: {0} (enemy health x{1}, enemy damage x{2})",
            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        };
        return string.Format(russian ? CultureInfo.GetCultureInfo("ru-RU") : CultureInfo.InvariantCulture, format, args);
    }

    internal static CoopDifficulty ResolveLevel(DifficultySource source, CoopDifficulty candidate) => source switch
    {
        DifficultySource.ContinueOrdinary or DifficultySource.ContinuePair when candidate == CoopDifficulty.Unset => Legacy,
        DifficultySource.New or DifficultySource.ContinueOrdinary or DifficultySource.ContinuePair =>
            IsLevel(candidate) ? candidate : Default,
        DifficultySource.Restart or DifficultySource.Join => IsLevel(candidate) ? candidate : CoopDifficulty.Unset,
        _ => throw new ArgumentOutOfRangeException(nameof(source)),
    };

    internal static bool IsLocalHeroTarget(object? target, object? liveHero, object? cachedHero) =>
        target != null && ReferenceEquals(target, liveHero ?? cachedHero);

    internal static (int MaxLife, int Life) ScaleLife(int baseMax, int life, double coefficient) =>
        ScaleLife(baseMax, baseMax, life, coefficient);

    internal static (int MaxLife, int Life) ScaleLife(int baseMax, int currentMax, int life, double coefficient)
    {
        if (baseMax <= 1)
            return (baseMax, Math.Clamp(life, 0, Math.Max(0, baseMax)));

        int max = (int)Math.Clamp(Math.Round(baseMax * coefficient, MidpointRounding.AwayFromZero), 1, int.MaxValue);
        double ratio = Math.Clamp(life / (double)currentMax, 0, 1);
        return (max, (int)Math.Round(max * ratio, MidpointRounding.AwayFromZero));
    }

    internal readonly record struct LifeScaleState(int BaseMax, int AppliedMax, double Coefficient);

    internal static bool TryScaleLife(int currentMax, int life, double coefficient, ref LifeScaleState state,
        out (int MaxLife, int Life) scaled)
    {
        scaled = (currentMax, life);
        bool alreadyScaled = state.AppliedMax > 0 && currentMax == state.AppliedMax;
        if (alreadyScaled && coefficient == state.Coefficient && life <= currentMax)
            return false;

        int baseMax = alreadyScaled ? state.BaseMax : currentMax;
        scaled = ScaleLife(baseMax, currentMax, life, coefficient);
        state = new LifeScaleState(baseMax, scaled.MaxLife, coefficient);
        return scaled != (currentMax, life);
    }

    internal static string EncodeOptions(DifficultyOptions options)
    {
        if (!IsValid(options))
            throw new ArgumentOutOfRangeException(nameof(options));
        return FormattableString.Invariant(
            $"{OptionsTag}{options.Revision}|{options.Mode}|{(int)options.Level}|{options.ContinueMode}|{(int)options.ContinueLevel}");
    }

    internal static string EncodeAck(int revision)
    {
        if (revision < 1)
            throw new ArgumentOutOfRangeException(nameof(revision));
        return FormattableString.Invariant($"{AckTag}{revision}");
    }

    internal static bool TryParseOptions(string? line, out DifficultyOptions options)
    {
        options = default;
        if (!TrySplit(line, "COPTS", 6, out var fields) || !TryInt(fields[1], out int revision) ||
            !TryInt(fields[2], out int mode) || !TryInt(fields[3], out int level) ||
            !TryInt(fields[4], out int continueMode) || !TryInt(fields[5], out int continueLevel))
            return false;

        var parsed = new DifficultyOptions(revision, mode, (CoopDifficulty)level, continueMode, (CoopDifficulty)continueLevel);
        if (!IsValid(parsed))
            return false;
        options = parsed;
        return true;
    }

    internal static bool TryParseAck(string? line, out int revision)
    {
        revision = 0;
        if (!TrySplit(line, "COPTACK", 2, out var fields) || !TryInt(fields[1], out int parsed) || parsed < 1)
            return false;
        revision = parsed;
        return true;
    }

    private static bool IsValid(DifficultyOptions options) =>
        options.Revision >= 1 && IsMode(options.Mode) && IsLevel(options.Level) && IsMode(options.ContinueMode) &&
        (options.ContinueLevel == CoopDifficulty.Unset ? options.ContinueMode == Ordinary : IsLevel(options.ContinueLevel));

    private static bool TrySplit(string? line, string tag, int count, out string[] fields)
    {
        fields = Array.Empty<string>();
        if (line == null || line.Length > MaxOptionsLineLength || line.Contains('\r') || line.Contains('\n') || line.Contains('\0'))
            return false;
        fields = line.Split('|');
        return fields.Length == count && string.Equals(fields[0], tag, StringComparison.Ordinal);
    }

    private static bool TryInt(string field, out int value) =>
        int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
