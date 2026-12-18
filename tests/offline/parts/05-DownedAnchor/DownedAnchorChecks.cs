using System;
using System.Collections.Generic;
using R = DownedAnchorRules;

public static class DownedAnchorChecks
{
    private sealed class Map
    {
        public readonly int Width, Height;
        private readonly int[] flags;
        private readonly double[] tops;
        public bool Unreadable;

        public Map(int width = 64, int height = 50)
        {
            Width = width;
            Height = height;
            flags = new int[width * height];
            tops = new double[width * height];
        }

        public void Floor(int first, int last, int floorRow, int mask = 3, double top = 1.0)
        {
            for (int x = first; x <= last; x++)
            {
                flags[x + floorRow * Width] = mask;
                if (floorRow > 0) tops[x + (floorRow - 1) * Width] = top;
            }
        }

        public void Wall(int column, int firstRow, int lastRow)
        {
            for (int row = firstRow; row <= lastRow; row++)
                flags[column + row * Width] = 3;
        }

        public bool Read(int x, int y, out int mask, out double top)
        {
            mask = 0;
            top = double.NaN;
            if (Unreadable || (uint)x >= (uint)Width || (uint)y >= (uint)Height) return false;
            mask = flags[x + y * Width];
            top = tops[x + y * Width];
            return true;
        }

        public R.Support Support(double x, double y) => R.Classify(Px(x), Px(y), Width, Height, Read);

        public R.Decision Decide(double x, double y, R.Sample[] history = null,
            Func<double, double, bool> hazardous = null, bool unsafeDeath = false) =>
            R.Decide(Px(x), Px(y), unsafeDeath, history ?? Array.Empty<R.Sample>(), Width, Height, Read, hazardous ?? Clear);
    }

    private static double Px(double cells) => cells * R.CellPx;
    private static bool Clear(double x, double y) => false;
    private static bool At(double actual, double cells) => Math.Abs(actual - Px(cells)) <= 1e-6;
    private static R.Sample Sample(double x, double y, double age = 1, bool sameLevel = true) =>
        new R.Sample(Px(x), Px(y), age, sameLevel);

    public static List<string> Run(out int total)
    {
        var failed = new List<string>();
        int count = 0;
        void Check(string name, bool pass) { count++; if (!pass) failed.Add(name); }

        Check("feet-cell-boundary", R.TryFeetCell(Px(10.5), Px(20), out int cx, out int cy, out double yr) &&
            cx == 10 && cy == 19 && yr == 1.0);
        Check("feet-cell-mid-tile", R.TryFeetCell(Px(10.5), Px(19.4), out cx, out cy, out yr) &&
            cx == 10 && cy == 19 && Math.Abs(yr - 0.4) < 1e-6);
        Check("feet-cell-nan-rejected", !R.TryFeetCell(double.NaN, 0, out _, out _, out _));
        Check("feet-cell-absurd-coordinate-rejected", !R.TryFeetCell(1e12, 0, out _, out _, out _));

        var flat = new Map(400, 40);
        flat.Floor(0, 399, 20);
        Check("standing-supported", flat.Support(10.5, 20) == R.Support.Supported);
        Check("slightly-above-supported", flat.Support(10.5, 19.8) == R.Support.Supported);
        Check("air-unsupported", flat.Support(10.5, 19.5) == R.Support.Unsupported);
        Check("wall-unsupported", flat.Support(10.5, 20.5) == R.Support.Unsupported);
        Check("outside-grid-unknown", flat.Support(10.5, 40) == R.Support.Unknown);

        var d = flat.Decide(340.5, 20, new[] { Sample(11.5, 20, 1.27), Sample(10.5, 20, 11) });
        Check("long-move-ordinary-death-stays", d.Action == R.Action.Keep && At(d.X, 340.5) && At(d.Y, 20));
        d = flat.Decide(10.5, 20, new[] { Sample(340.5, 20, 9.5) });
        Check("second-stationary-death-stays", d.Action == R.Action.Keep && At(d.X, 10.5) && At(d.Y, 20));
        d = flat.Decide(10.5, 19.8);
        Check("death-near-floor-is-preserved", d.Action == R.Action.Keep && At(d.Y, 19.8));
        d = flat.Decide(10.5, 20, unsafeDeath: true);
        Check("unsafe-supported-death-leaves-contact-footprint", d.Original == R.Support.Supported &&
            d.Action == R.Action.NearestGround && d.X == 212 && d.Y == 480);
        d = flat.Decide(10.5, 18);
        Check("midair-drops-straight-down", d.Action == R.Action.StraightDown && At(d.X, 10.5) && At(d.Y, 20));

        bool SpikeStrip(double x, double y) => x >= Px(7) && x < Px(13) && y == Px(20);
        d = flat.Decide(10.5, 20, new[] { Sample(10.1, 20), Sample(13.5, 20, 2), Sample(17, 20, 3) }, SpikeStrip);
        Check("supported-spike-bed-skips-hazardous-history", d.Action == R.Action.History && At(d.X, 13.5));
        d = flat.Decide(10.5, 20, new[] { Sample(4.49, 20) }, SpikeStrip);
        Check("history-outside-144px-rejected", d.Action == R.Action.NearestGround && At(d.X, 13 + 1.0 / 6));
        d = flat.Decide(10.5, 20, new[] { Sample(16.5, 20) }, SpikeStrip);
        Check("history-at-144px-allowed", d.Action == R.Action.History && At(d.X, 16.5));
        d = flat.Decide(10.5, 20, new[] { Sample(14.5, 20, 12.01), Sample(13.5, 20, -1), Sample(7.5, 20, 1, false) }, SpikeStrip);
        Check("history-other-level-negative-and-stale-rejected", d.Action == R.Action.NearestGround);
        d = flat.Decide(10.5, 20, new[] { Sample(16.5, 20, 0.1), Sample(14.5, 20, 1.5) }, SpikeStrip);
        Check("history-prefers-newest-valid", d.Action == R.Action.History && At(d.X, 16.5));

        var split = new Map();
        split.Floor(0, 9, 20, 1);
        split.Floor(13, 63, 21);
        d = split.Decide(13.5, 21, new[] { Sample(9.5, 20) }, (x, y) => x < Px(14) && y == Px(21));
        Check("one-way-drop-rejects-upper-row-history", d.Action == R.Action.NearestGround);
        var wall = new Map();
        wall.Floor(0, 63, 20);
        wall.Floor(11, 11, 19);
        d = wall.Decide(10.5, 20, new[] { Sample(12.5, 20) }, (x, y) => x < Px(11) && y == Px(20));
        Check("history-rejects-solid-barrier", wall.Support(12.5, 20) == R.Support.Supported &&
            d.Action == R.Action.NearestGround && d.X == 268 && d.Y == 456);
        Check("history-segments-teleport-size-horizontal-jump", R.BreakHistory(0, 0, 97, 0));
        Check("history-segments-fast-downward-step", R.BreakHistory(0, 0, 0, 25));
        Check("history-survives-small-grounded-step", !R.BreakHistory(0, 0, 16, 0));

        var lift = new Map();
        lift.Floor(10, 12, 20, 291, 0.4);
        lift.Floor(10, 15, 30);
        Check("lift-support-probe-dynamic", R.HasLiftSupport(Px(10.5), Px(19.4), lift.Read));
        Check("away-from-lift-no-support-probe", !R.HasLiftSupport(Px(10.5), Px(18.0), lift.Read));
        Check("dynamic-floor-cannot-anchor", lift.Support(10.5, 19.4) == R.Support.Unsupported);
        d = lift.Decide(10.5, 19.4, new[] { Sample(11.5, 19.4) });
        Check("lift-death-uses-static-ground", d.Action == R.Action.NearestGround && d.X == 252 && d.Y == 720);
        lift.Floor(10, 12, 20, 0);
        d = lift.Decide(10.5, 19.4, new[] { Sample(11.5, 19.4) });
        Check("departed-lift-rejects-stale-deck-height", d.Action == R.Action.StraightDown && d.X == 252 && d.Y == 720);

        var liftRoute = new Map();
        liftRoute.Floor(0, 63, 20);
        liftRoute.Floor(11, 11, 20, 291);
        bool DeathColumn(double x, double y) => x >= Px(10) && x < Px(11);
        d = liftRoute.Decide(10.5, 20, new[] { Sample(12.5, 20) }, DeathColumn);
        Check("history-route-rejects-intervening-lift-deck", liftRoute.Support(12.5, 20) == R.Support.Supported &&
            d.Action == R.Action.NearestGround && d.X == 236 && d.Y == 480);

        var slab = new Map();
        slab.Floor(0, 63, 30);
        slab.Floor(0, 63, 24);
        d = slab.Decide(10.5, 26.5, new[] { Sample(10.5, 30) });
        Check("slab-connected-history-stays-under-ceiling", d.Action == R.Action.History && d.X == 252 && d.Y == 720);
        d = slab.Decide(10.5, 26.5);
        Check("slab-straight-drop-stays-under-ceiling", d.Action == R.Action.StraightDown && d.X == 252 && d.Y == 720);
        d = slab.Decide(10.5, 26.5, hazardous: (x, y) => y == 720);
        Check("slab-flood-cannot-reach-the-roof", d.Action == R.Action.NoSafeGround && d.X == 252 && d.Y == 636);

        var dividedRoom = new Map();
        dividedRoom.Floor(0, 9, 30);
        dividedRoom.Wall(10, 0, 49);
        dividedRoom.Floor(11, 63, 28);
        d = dividedRoom.Decide(9.5, 27.5);
        Check("wall-straight-drop-stays-in-death-room", d.Action == R.Action.StraightDown && d.X == 228 && d.Y == 720);
        d = dividedRoom.Decide(9.5, 27.5, new[] { Sample(11.5, 28) }, (x, y) => x == 228 && y == 720);
        Check("wall-flood-stays-in-death-room", d.Action == R.Action.NearestGround && d.X == 212 && d.Y == 720);

        var lowCeiling = new Map();
        lowCeiling.Floor(0, 63, 20);
        lowCeiling.Floor(10, 10, 18);
        d = lowCeiling.Decide(10.5, 19.4, new[] { Sample(10.5, 20) });
        Check("recovery-requires-headroom", d.Action == R.Action.NearestGround && d.X == 236 && d.Y == 480);

        var ledge = new Map();
        ledge.Floor(0, 9, 20);
        d = ledge.Decide(10.5, 20, new[] { Sample(9.5, 20, 0.2) });
        Check("ledge-recovers-to-recent-safe-neighbor", d.Action == R.Action.History && At(d.X, 9.5));
        d = ledge.Decide(10.5, 20);
        Check("pit-uses-closest-side-ledge", d.Action == R.Action.NearestGround && At(d.X, 10 - 1.0 / 6) && At(d.Y, 20));
        d = ledge.Decide(10.5, 85, new[] { Sample(9.5, 20) });
        Check("off-map-void-projects-to-in-level-ground", d.Action == R.Action.NearestGround && At(d.Y, 20));
        d = ledge.Decide(10.5, 20, null, (x, y) => x >= Px(9));
        Check("nearest-ledge-skips-hazardous-edge", d.Action == R.Action.NearestGround && At(d.X, 9 - 1.0 / 6));
        d = new Map().Decide(10.5, 20);
        Check("empty-grid-no-invented-anchor", d.Action == R.Action.NoSafeGround && At(d.X, 10.5) && At(d.Y, 20));
        d = new Map { Unreadable = true }.Decide(10.5, 20, new[] { Sample(8.5, 20) });
        Check("unreadable-grid-no-history-fallback", d.Action == R.Action.NoSafeGround && d.Original == R.Support.Unknown);
        d = flat.Decide(double.NaN, 20, new[] { Sample(8.5, 20) });
        Check("bad-death-coordinate-no-history-fallback", d.Action == R.Action.NoSafeGround && double.IsNaN(d.X));

        var orbit = new R.TrapArea(252, 408, 48, 96);
        d = flat.Decide(10.5, 20, new[] { Sample(16.5, 20) }, orbit.Contains);
        Check("rotating-trap-covers-floor-and-side-swing", orbit.Contains(328, 480) && orbit.Contains(252, 264) &&
            !orbit.Contains(252, 505) && d.Action == R.Action.History && d.X == 396 && d.Y == 480);
        var spike = new R.TrapArea(252, 480, 48, 0);
        Check("static-trap-keeps-base-footprint", spike.Contains(276, 504) && !spike.Contains(252, 432));

        var contacts = new R.ContactBuffer();
        var level = new IntPtr(1);
        var otherLevel = new IntPtr(2);
        contacts.Record(level, 100, 480, 1000);
        contacts.Record(level, 250, 480, 2000);
        Check("contact-union-covers-earlier-and-latest-hit", contacts.Contains(level, 2500, 2500, 40, 480) &&
            contacts.Contains(level, 2500, 2500, 300, 480) && !contacts.Contains(level, 2500, 2500, 175, 480));
        Check("contact-age-expires-independently", !contacts.Contains(level, 3600, 2500, 100, 480) &&
            contacts.Contains(level, 3600, 2500, 250, 480));
        Check("contact-union-level-scoped", !contacts.Contains(otherLevel, 2500, 2500, 250, 480));
        contacts.Record(otherLevel, 400, 480, 2600);
        Check("contact-level-change-retires-previous-points", !contacts.Contains(level, 2600, 2500, 250, 480) &&
            contacts.Contains(otherLevel, 2600, 2500, 400, 480));
        for (int i = 1; i <= 64; i++)
            contacts.Record(otherLevel, 400 + i * 200, 480, 2600);
        Check("contact-union-is-bounded", !contacts.Contains(otherLevel, 2600, 2500, 400, 480) &&
            contacts.Contains(otherLevel, 2600, 2500, 600, 480));
        contacts.Clear();
        Check("contact-reset-retires-all-points", !contacts.Contains(otherLevel, 2600, 2500, 600, 480));

        total = count;
        return failed;
    }
}
