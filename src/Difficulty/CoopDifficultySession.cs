// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;

namespace TwinCells.Difficulty;

internal sealed class CoopDifficultySession
{
    private readonly object _gate = new();
    private CoopDifficulty _selected = CoopDifficultyRules.Default;
    private int _selectedMode;
    private CoopDifficulty _continueLevel;
    private int _continueMode;
    private int _revision = 1;
    private int _ackedRevision;
    private DifficultyOptions? _remoteOptions;
    private volatile CoopDifficulty _run;
    private int _runMode;

    internal int Revision { get { lock (_gate) return _revision; } }
    internal DifficultyOptions Options
    {
        get { lock (_gate) return new(_revision, _selectedMode, _selected, _continueMode, _continueLevel); }
    }

    internal DifficultyOptions? AcknowledgedOptions
    {
        get { lock (_gate) return _remoteOptions?.Revision == _ackedRevision ? _remoteOptions : null; }
    }

    internal DifficultyOptions? RemoteOptions { get { lock (_gate) return _remoteOptions; } }
    internal CoopDifficulty Run => _run;
    internal int RunMode { get { lock (_gate) return _runMode; } }

    internal bool TrySelect(CoopDifficulty level, int mode)
    {
        if (!CoopDifficultyRules.IsLevel(level) || !CoopDifficultyRules.IsMode(mode))
            return false;
        lock (_gate)
        {
            if (_run != CoopDifficulty.Unset || (_selected == level && _selectedMode == mode))
                return false;
            _revision = checked(_revision + 1);
            _selected = level;
            _selectedMode = mode;
            return true;
        }
    }

    internal bool TrySetContinue(CoopDifficulty level, int mode)
    {
        if (!CoopDifficultyRules.IsMode(mode) ||
            (level == CoopDifficulty.Unset ? mode != CoopDifficultyRules.Ordinary : !CoopDifficultyRules.IsLevel(level)))
            return false;
        lock (_gate)
        {
            if (_run != CoopDifficulty.Unset || (_continueLevel == level && _continueMode == mode))
                return false;
            _revision = checked(_revision + 1);
            _continueLevel = level;
            _continueMode = mode;
            return true;
        }
    }

    internal void ReviseOffer()
    {
        lock (_gate) _revision = checked(_revision + 1);
    }

    // Withdrawal and a new connection retire the shared revision for both options.
    internal bool TryReviseSharedLootOffer(int revision)
    {
        lock (_gate)
        {
            if (_run != CoopDifficulty.Unset || revision != _revision || _revision == int.MaxValue ||
                (_selectedMode == CoopDifficultyRules.Ordinary && _continueMode == CoopDifficultyRules.Ordinary))
                return false;
            _revision++;
            return true;
        }
    }

    internal bool TryReceiveOptions(bool isHost, string? line)
    {
        if (isHost || !CoopDifficultyRules.TryParseOptions(line, out var options))
            return false;
        lock (_gate)
        {
            if (_remoteOptions is { } previous && options.Revision <= previous.Revision)
                return false;
            _remoteOptions = options;
            _ackedRevision = 0;
            return true;
        }
    }

    internal bool IsCurrentAck(string? line, out int revision) =>
        CoopDifficultyRules.TryParseAck(line, out revision) && revision == Revision;

    internal bool TryAcknowledgeRemote(int displayedRevision)
    {
        lock (_gate)
        {
            if (_remoteOptions?.Revision != displayedRevision)
                return false;
            _ackedRevision = displayedRevision;
            return true;
        }
    }

    // Ready Off revokes consent while leaving the last offer visible.
    internal void RevokeRemoteAck()
    {
        lock (_gate) _ackedRevision = 0;
    }

    internal bool BeginRun(CoopDifficulty level, int mode, string source)
    {
        if (!CoopDifficultyRules.IsLevel(level))
            throw new ArgumentOutOfRangeException(nameof(level));
        if (!CoopDifficultyRules.IsMode(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));
        ArgumentException.ThrowIfNullOrEmpty(source);
        lock (_gate)
        {
            if (_run != CoopDifficulty.Unset)
                return false;
            _runMode = mode;
            _run = level;
            return true;
        }
    }

    internal bool EndRun(string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        lock (_gate)
        {
            if (_run == CoopDifficulty.Unset)
                return false;
            _run = CoopDifficulty.Unset;
            _runMode = CoopDifficultyRules.Ordinary;
            return true;
        }
    }
}
