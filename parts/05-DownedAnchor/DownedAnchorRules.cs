using System;
using System.Collections.Generic;

// Pure rules for the local downed anchor. The caller supplies the current native
// collision grid and the hazard check from the same level.
public static class DownedAnchorRules
{
    public const double CellPx = 24.0;
    public const double MaxHistoryDistancePx = 144.0;
    private const double MaxHistoryAgeSeconds = 12.0;
    private const double MaxProbeStepPx = 4 * CellPx;
    private const double FeetAboveGroundTolerance = 0.34;
    private const double GroundInsetPx = 4.0;
    private const int MaxDropCells = 40;
    private const int MaxFloodCells = 4096;
    private const int SolidMask = 3;
    // The pinned game's stationary SimpleElevator writes 291 (3 | 32 | 256).
    // Only the specific observed combination is treated as dynamic support.
    private const int LiftMask = 32 | 256;

    public enum Support { Unknown, Supported, Unsupported }
    public enum Action { Keep, History, NearestGround, NoSafeGround, StraightDown }

    public delegate bool CellReader(int cx, int cy, out int flags, out double groundYr);

    public readonly struct Sample
    {
        public readonly double X, Y, AgeSeconds;
        public readonly bool SameLevel;

        public Sample(double x, double y, double ageSeconds, bool sameLevel)
        {
            X = x;
            Y = y;
            AgeSeconds = ageSeconds;
            SameLevel = sameLevel;
        }
    }

    public readonly struct Decision
    {
        public readonly Action Action;
        public readonly double X, Y;
        public readonly Support Original;

        public Decision(Action action, double x, double y, Support original)
        {
            Action = action;
            X = x;
            Y = y;
            Original = original;
        }
    }

    public readonly struct TrapArea
    {
        private readonly double _x, _y, _extent;

        public TrapArea(double x, double baseY, double height, double radius)
        {
            double orbit = double.IsFinite(radius) ? Math.Max(0.0, radius) : 0.0;
            _x = x;
            _y = orbit > 0.0 ? baseY - height * 0.5 : baseY;
            _extent = orbit + CellPx;
        }

        public bool Contains(double x, double y) =>
            Math.Abs(x - _x) <= _extent && Math.Abs(y - _y) <= _extent;
    }

    // The footprint is the union of recent contacts on the current native level.
    // Retain a fixed number of contacts and refresh consecutive identical points.
    public sealed class ContactBuffer
    {
        private readonly (double X, double Y, long Ticks)[] _points = new (double, double, long)[64];
        private IntPtr _level;
        private int _next, _count;

        public void Record(IntPtr level, double x, double y, long ticks)
        {
            if (level == IntPtr.Zero || !double.IsFinite(x) || !double.IsFinite(y)) return;
            if (level != _level)
            {
                Clear();
                _level = level;
            }

            int previous = (_next + _points.Length - 1) % _points.Length;
            if (_count > 0 && _points[previous].X == x && _points[previous].Y == y)
            {
                _points[previous] = (x, y, ticks);
                return;
            }

            _points[_next] = (x, y, ticks);
            _next = (_next + 1) % _points.Length;
            if (_count < _points.Length) _count++;
        }

        public bool Contains(IntPtr level, long now, long lifetime, double x, double y)
        {
            if (level != _level) return false;
            for (int i = 0; i < _count; i++)
            {
                var point = _points[i];
                long age = now - point.Ticks;
                if (age >= 0 && age <= lifetime &&
                    Math.Abs(x - point.X) <= 3 * CellPx && Math.Abs(y - point.Y) <= CellPx)
                    return true;
            }
            return false;
        }

        public void Clear()
        {
            _next = 0;
            _count = 0;
            _level = IntPtr.Zero;
        }
    }

    public static bool BreakHistory(double previousX, double previousY, double x, double y) =>
        Math.Abs(x - previousX) > MaxProbeStepPx || y - previousY > CellPx;

    public static bool TryFeetCell(double x, double y, out int cx, out int cy, out double yr)
    {
        cx = cy = 0;
        yr = 0;
        if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
        double fx = x / CellPx, fy = y / CellPx;
        if (Math.Abs(fx) > 1e6 || Math.Abs(fy) > 1e6) return false;
        cx = (int)Math.Floor(fx);
        cy = (int)Math.Floor(fy);
        yr = fy - cy;
        // Exact cell boundaries belong to the feet row immediately above the floor.
        if (yr < 1e-6) { cy--; yr = 1.0; }
        return true;
    }

    private static double FloorTop(double groundYr) =>
        double.IsFinite(groundYr) && groundYr > 0.0 && groundYr <= 1.0 ? groundYr : 1.0;

    private static bool IsLift(int flags) => (flags & LiftMask) == LiftMask;

    public static bool IsLiftSupport(int flags, double yr, double ground) =>
        IsLift(flags) && yr >= FloorTop(ground) - FeetAboveGroundTolerance;

    public static bool HasLiftSupport(double x, double y, CellReader read)
    {
        return TryFeetCell(x, y, out int cx, out int cy, out double yr) &&
            read(cx, cy, out _, out double ground) &&
            read(cx, cy + 1, out int below, out _) &&
            IsLiftSupport(below, yr, ground);
    }

    public static Support Classify(double x, double y, int width, int height, CellReader read)
    {
        if (read == null || !TryFeetCell(x, y, out int cx, out int cy, out double yr) ||
            cx < 0 || cx >= width || cy < 0 || cy + 1 >= height)
            return Support.Unknown;
        if (!read(cx, cy, out int self, out double ground) ||
            !read(cx, cy + 1, out int below, out _))
            return Support.Unknown;
        if ((self & SolidMask) != 0 || (below & SolidMask) == 0 || IsLift(below))
            return Support.Unsupported;
        double top = FloorTop(ground);
        return yr >= top - FeetAboveGroundTolerance && yr <= top + 1e-6
            ? Support.Supported : Support.Unsupported;
    }

    private static double DistanceSq(double x, double y, double otherX, double otherY)
    {
        double dx = x - otherX, dy = y - otherY;
        return dx * dx + dy * dy;
    }

    private static bool Open(int cx, int cy, CellReader read) =>
        read(cx, cy, out int flags, out _) && (flags & SolidMask) == 0;

    private static bool OpenRouteCell(int cx, int cy, CellReader read) =>
        Open(cx, cy, read) && read(cx, cy + 1, out int below, out _) && !IsLift(below);

    private static bool ClearRoute(double deathX, double deathY, double x, double y, CellReader read)
    {
        if (!TryFeetCell(deathX, deathY, out int previousX, out int previousY, out _) ||
            !OpenRouteCell(previousX, previousY, read))
            return false;

        double dx = x - deathX, dy = y - deathY;
        int steps = (int)Math.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dy)) / (CellPx / 4));
        for (int step = 1; step <= steps; step++)
        {
            double progress = (double)step / steps;
            if (!TryFeetCell(deathX + dx * progress, deathY + dy * progress, out int cx, out int cy, out _))
                return false;
            if (cx == previousX && cy == previousY) continue;
            if (!OpenRouteCell(cx, cy, read)) return false;
            // A step can change each axis by at most one cell. Check both cells
            // beside a diagonal so the segment cannot graze an unchecked corner.
            if (cx != previousX && cy != previousY &&
                (!OpenRouteCell(cx, previousY, read) || !OpenRouteCell(previousX, cy, read)))
                return false;
            previousX = cx;
            previousY = cy;
        }
        return true;
    }

    private static int Choose(IReadOnlyList<Sample> newestFirst, double deathX, double deathY,
        int width, int height, CellReader read, CandidateHazards hazards)
    {
        for (int i = 0; i < newestFirst.Count; i++)
        {
            var sample = newestFirst[i];
            if (sample.SameLevel && double.IsFinite(sample.AgeSeconds) &&
                sample.AgeSeconds >= 0.0 && sample.AgeSeconds <= MaxHistoryAgeSeconds &&
                DistanceSq(sample.X, sample.Y, deathX, deathY) <= MaxHistoryDistancePx * MaxHistoryDistancePx &&
                TryFeetCell(sample.X, sample.Y, out int cx, out int cy, out _) &&
                Classify(sample.X, sample.Y, width, height, read) == Support.Supported && Open(cx, cy - 1, read) &&
                !hazards.Contains(sample.X, sample.Y) && ClearRoute(deathX, deathY, sample.X, sample.Y, read))
                return i;
        }
        return -1;
    }

    private static bool TryDrop(double x, double y, int cx, int cy, int width, int height, CellReader read,
        CandidateHazards hazards, out double groundY)
    {
        groundY = y;
        if ((uint)cx >= (uint)width || cy < 0) return false;
        for (int row = cy; row + 1 < height && row - cy <= MaxDropCells; row++)
        {
            if (!read(cx, row, out int self, out double ground) || (self & SolidMask) != 0 ||
                !read(cx, row + 1, out int below, out _))
                return false;
            if ((below & SolidMask) == 0) continue;

            // A lift, hazardous floor or low ceiling ends the drop at that floor.
            groundY = (row + FloorTop(ground)) * CellPx;
            return !IsLift(below) && groundY >= y && Open(cx, row - 1, read) && !hazards.Contains(x, groundY);
        }
        return false;
    }

    private static void Enqueue(int cx, int cy, int width, int height, HashSet<int> seen, Queue<int> pending)
    {
        if ((uint)cx >= (uint)width || (uint)cy >= (uint)height || seen.Count >= MaxFloodCells) return;
        int index = cy * width + cx;
        if (seen.Add(index)) pending.Enqueue(index);
    }

    // FIFO visits cells in traversable tile distance from the clamped source, with
    // left/right/up/down as the tie order. A solid or unreadable cell ends that path.
    private static bool TryNearestGround(double x, int column, int row, int width, int height,
        CellReader read, CandidateHazards hazards, out double groundX, out double groundY)
    {
        groundX = groundY = 0.0;
        var seen = new HashSet<int>();
        var pending = new Queue<int>();
        Enqueue(Math.Clamp(column, 0, width - 1), Math.Clamp(row, 0, height - 1), width, height, seen, pending);
        while (pending.TryDequeue(out int index))
        {
            int cx = index % width, cy = index / width;
            if (!read(cx, cy, out int self, out double ground) || (self & SolidMask) != 0) continue;

            if (cy > 0 && cy + 1 < height && read(cx, cy + 1, out int below, out _) &&
                (below & SolidMask) != 0 && !IsLift(below) && Open(cx, cy - 1, read))
            {
                double candidateX = Math.Clamp(x, cx * CellPx + GroundInsetPx, (cx + 1) * CellPx - GroundInsetPx);
                double candidateY = (cy + FloorTop(ground)) * CellPx;
                if (!hazards.Contains(candidateX, candidateY))
                {
                    groundX = candidateX;
                    groundY = candidateY;
                    return true;
                }
            }

            Enqueue(cx - 1, cy, width, height, seen, pending);
            Enqueue(cx + 1, cy, width, height, seen, pending);
            Enqueue(cx, cy - 1, width, height, seen, pending);
            Enqueue(cx, cy + 1, width, height, seen, pending);
        }
        return false;
    }

    private readonly struct CandidateHazards
    {
        private readonly double _deathX, _deathY;
        private readonly bool _unsafeDeath;
        private readonly Func<double, double, bool> _hazardous;

        public CandidateHazards(double deathX, double deathY, bool unsafeDeath, Func<double, double, bool> hazardous)
        {
            _deathX = deathX;
            _deathY = deathY;
            _unsafeDeath = unsafeDeath;
            _hazardous = hazardous;
        }

        public bool Contains(double x, double y) =>
            (_unsafeDeath && Math.Abs(x - _deathX) < CellPx && Math.Abs(y - _deathY) < CellPx) || _hazardous(x, y);
    }

    internal static bool CanKeep(Support support, double x, double y, bool unsafeDeath, Func<double, double, bool> hazardous) =>
        support == Support.Supported && !unsafeDeath && !hazardous(x, y);

    public static Decision Decide(double deathX, double deathY, bool unsafeDeath,
        IReadOnlyList<Sample> newestFirst, int width, int height, CellReader read,
        Func<double, double, bool> hazardous)
    {
        var support = Classify(deathX, deathY, width, height, read);
        if (CanKeep(support, deathX, deathY, unsafeDeath, hazardous))
            return new Decision(Action.Keep, deathX, deathY, support);
        return Recover(deathX, deathY, unsafeDeath, support, newestFirst, width, height, read, hazardous);
    }

    internal static Decision Recover(double deathX, double deathY, bool unsafeDeath, Support support,
        IReadOnlyList<Sample> newestFirst, int width, int height, CellReader read, Func<double, double, bool> hazardous)
    {
        if (read != null && width > 0 && height >= 2 && (long)width * height <= int.MaxValue &&
            TryFeetCell(deathX, deathY, out int cx, out int cy, out _))
        {
            var hazards = new CandidateHazards(deathX, deathY, unsafeDeath, hazardous);
            int pick = Choose(newestFirst, deathX, deathY, width, height, read, hazards);
            if (pick >= 0)
                return new Decision(Action.History, newestFirst[pick].X, newestFirst[pick].Y, support);

            if (TryDrop(deathX, deathY, cx, cy, width, height, read, hazards, out double groundY))
                return new Decision(Action.StraightDown, deathX, groundY, support);
            if (TryNearestGround(deathX, cx, cy, width, height, read, hazards, out double x, out double y))
                return new Decision(Action.NearestGround, x, y, support);
        }

        return new Decision(Action.NoSafeGround, deathX, deathY, support);
    }
}
