// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// One clock for the run: the host's (docs/protocol-113.md, "Run clock"). The game counts a run in GameData.gameTimeS, and the
// timed doors, the speedrun table and the end screen all read it. Each PC stops its own count in its own shops and scenes, so two
// seats drift apart. Pure rules: the guest hears the host about once a second and follows without steps back.
using System.Globalization;
using System.Text;

namespace TwinCells.Network;

internal sealed class RunClock
{
    /// <summary>A larger distance is another clock: a late join, a Continue or a new world. It is taken over at once.</summary>
    internal const double CutSeconds = 2;
    // Without news the guest goes on for as long as one lost beat takes. A host whose game stands still stops his clock as well.
    private const double AloneSeconds = 1.5;
    // The distance to the host is closed by running this much faster. Ahead of him the guest just waits.
    private const double CatchUp = 1.5;

    // The slowest of the last beats counts. The guest then runs a little behind the host, and a stop never finds him ahead.
    private readonly double[] _delays = new double[8];
    private int _beats;
    private double _host = -1, _heardAt, _last;
    private bool _synced;

    internal bool Heard => _host >= 0;
    internal bool Running { get; private set; }
    internal double Shown { get; private set; }

    // What the host has said last, and the world of this PC that the clock belongs to.
    internal long Run, Restart = -1;
    internal int Sequence;
    internal IntPtr World;
    private (string Level, double End)[]? _table;

    // Host: what has gone out.
    internal double Sent = -1;
    internal bool SentRunning, Served;
    internal long NextBeat;
    internal int TableBeat, TableRows = -1;

    /// <summary>Another world on this PC, or another run of the host. The next step begins with this PC's own clock.</summary>
    internal void Enter(IntPtr world)
    {
        World = world;
        _synced = false;
    }

    internal void Forget()
    {
        _host = -1;
        _beats = 0;
        _synced = Running = false;
        _table = null;
        Restart = -1;
    }

    internal void Hear(in RunClockBeat beat, double now)
    {
        // After a pause the distance is a new one. So is the clock of another run, and one that went back.
        if (beat.Run != Run || beat.Sequence != Sequence || beat.Restart != Restart || beat.Seconds < _host || beat.Running && !Running) _beats = 0;
        // The beats of a level load of this PC all come out of the queue at once. Only the newest tells the distance.
        else if (Running && _beats > 0 && now - _heardAt < 0.25) _beats--;
        (Run, Sequence, Restart) = (beat.Run, beat.Sequence, beat.Restart);
        _host = beat.Seconds;
        _heardAt = now;
        Running = beat.Running;
        if (Running) _delays[_beats++ % _delays.Length] = beat.Seconds - now;
        if (beat.Table != null) _table = beat.Table;
    }

    /// <summary>
    /// The link lives and yet no beat has come for longer than any level load. The host's part has given up, so the own clock goes on.
    /// </summary>
    internal bool Silent(double now) => now - _heardAt > 30;

    /// <summary>Once per frame. `own` is what this PC shows now, `cut` tells that the clock was set and did not run there.</summary>
    internal double Step(double now, double own, out bool cut)
    {
        double dt = Math.Clamp(now - _last, 0, 1);
        _last = now;
        double target = _host;
        if (Running)
        {
            double delay = double.MaxValue;
            for (int i = Math.Min(_beats, _delays.Length) - 1; i >= 0; i--) delay = Math.Min(delay, _delays[i]);
            target = Math.Min(delay + now, _host + AloneSeconds);
        }
        // Two PCs that begin a run within a moment of each other come together without a step.
        if (!_synced) Shown = own;
        _synced = true;
        cut = Math.Abs(target - Shown) > CutSeconds;
        // Where the host's clock stands still the two must show the same: at a stop, in his scenes and on the end screen.
        if (cut || !Running) Shown = Math.Max(0, target);
        else if (target > Shown) Shown = Math.Min(target, Shown + dt * CatchUp);
        return Shown;
    }

    internal (string Level, double End)[]? TakeTable()
    {
        var table = _table;
        _table = null;
        return table;
    }
}

// RUNCLOCK|run|sequence|restart|us|running[|level:us,level:us]. Microseconds, so that both end screens print the same millisecond.
internal readonly record struct RunClockBeat(long Run, int Sequence, long Restart, double Seconds, bool Running, (string Level, double End)[]? Table)
{
    internal const string Tag = "RUNCLOCK|";
    private const long MaxUs = 360_000_000_000; // 100 h
    private const int MaxRows = 64, MaxLine = 4096;

    internal string Encode()
    {
        var line = new StringBuilder(Tag);
        line.Append(CultureInfo.InvariantCulture, $"{Run}|{Sequence}|{Restart}|{Us(Seconds)}|{(Running ? 1 : 0)}");
        for (int i = 0; Table != null && i < Table.Length && i < MaxRows; i++)
            line.Append(i == 0 ? '|' : ',').Append(Table[i].Level).Append(':').Append(CultureInfo.InvariantCulture, $"{Us(Table[i].End)}");
        return line.ToString();
        static long Us(double seconds) => (long)Math.Clamp(Math.Round(seconds * 1e6), 0, MaxUs);
    }

    internal static bool TryParse(string line, out RunClockBeat beat)
    {
        beat = default;
        if (line.Length > MaxLine || !line.StartsWith(Tag, StringComparison.Ordinal)) return false;
        var fields = line[Tag.Length..].Split('|');
        if (fields.Length is not (5 or 6) || !Number(fields[0], long.MaxValue, out long run) || !Number(fields[1], int.MaxValue, out long sequence) ||
            !Number(fields[2], long.MaxValue, out long restart) || !Number(fields[3], MaxUs, out long us) || fields[4] is not ("0" or "1")) return false;
        (string, double)[]? table = null;
        if (fields.Length == 6)
        {
            var rows = fields[5].Split(',');
            if (rows.Length > MaxRows) return false;
            table = new (string, double)[rows.Length];
            for (int i = 0; i < rows.Length; i++)
            {
                int colon = rows[i].IndexOf(':');
                if (colon is < 1 or > 64 || !IsLevel(rows[i].AsSpan(0, colon)) || !Number(rows[i].AsSpan(colon + 1), MaxUs, out long end)) return false;
                table[i] = (rows[i][..colon], end / 1e6);
            }
        }
        beat = new(run, (int)sequence, restart, us / 1e6, fields[4] == "1", table);
        return true;
    }

    // The ids of the game's level table are plain identifiers.
    internal static bool IsLevel(ReadOnlySpan<char> id)
    {
        foreach (char c in id)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
        return id.Length is > 0 and <= 64;
    }

    private static bool Number(ReadOnlySpan<char> digits, long most, out long value) =>
        long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value <= most;
}
