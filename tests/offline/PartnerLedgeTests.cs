using System;
using System.Collections.Generic;
using System.Diagnostics;
using TwinCells.Presence;

namespace TwinCells.Tests.Offline;

public static class PartnerLedgeTests
{
    private static readonly long Hz = Stopwatch.Frequency;
    private const int PhysicsRate = 2400;
    private const int Seconds = 4;
    private readonly record struct Feet(double X, double Y);
    private readonly record struct Packet(long Arrival, long Stamp, int Seq, Feet Feet);

    // Same 24 px ledge, fixed-step gravity and 60 Hz producer as the LedgeStuck review.
    private static Feet[] Walk(double x, double stop, int speed, int drop)
    {
        var path = new Feet[PhysicsRate * Seconds + 100];
        double y = 0, vy = 0, time = 0, dt = 1.0 / PhysicsRate;
        for (int i = 0; i < path.Length; i++, time += dt)
        {
            if (time >= .70) x = Math.Min(stop, x + speed * dt);
            int floor = x < 240 ? 0 : drop;
            if (y < floor - 1e-9)
            {
                vy = Math.Min(700, vy + 1400 * dt);
                y = Math.Min(floor, y + vy * dt);
            }
            else { y = floor; vy = 0; }
            path[i] = new Feet(x, y);
        }
        return path;
    }

    private static List<Packet> Send(Feet[] path, double resume)
    {
        var sender = new PositionProducer();
        var packets = new List<Packet>();
        int seq = 0;
        for (int f = 0; f <= Seconds * 60; f++)
        {
            long tick = f * Hz / 60;
            double t = tick / (double)Hz;
            var feet = path[(int)(t / (1.0 / PhysicsRate))];
            if (!sender.Offer(new PositionPose(feet.X, feet.Y, 1, "A"), tick, true, false)) continue;
            sender.Finish(true, tick);
            seq++;
            if (t < .75 || t >= resume)
                packets.Add(new Packet(tick, PositionHistory.Stamp(sender.TimeSinceStart(tick)), seq, feet));
        }
        return packets;
    }

    public static void TestLedgeDropAcrossPositionOutage(TestContext context)
    {
        int failures = 0;
        foreach (int gap in new[] { 150, 200, 250, 300, 350, 400, 450, 500, 600 })
        foreach (int speed in new[] { 140, 280, 400 })
        foreach (int drop in new[] { 24, 48, 72 })
        {
            int runs = 0, frozen = 0, hidden = 0, lateVisible = 0, wrongEndpoint = 0;
            double worstFinal = 0, worstSettle = 0;
            Func<int, int, bool> solid = (cx, cy) => (cx < 10 && cy >= 0) || cy >= drop / 24;
            foreach (int start in new[] { 144, 156, 168, 180, 192, 204, 216 })
            foreach (int stop in new[] { 244, 252, 264, 276 })
            {
                if (stop - start >= 96) continue;
                var path = Walk(start, stop, speed, drop);
                var packets = Send(path, .75 + gap / 1000.0);
                long firstAfter = packets.Find(p => p.Arrival / (double)Hz >= .75 + gap / 1000.0).Arrival;
                double landed = Array.FindIndex(path, p => p.X == stop && p.Y == drop) / (double)PhysicsRate;
                double recoverFrom = Math.Max(firstAfter / (double)Hz, landed);
                foreach (int fps in new[] { 60, 144 })
                for (int phase = 0; phase <= 32; phase += 2)
                {
                    var h = new PositionHistory();
                    int next = 0, still = 0;
                    double lastX = double.NaN, lastY = 0, final = 0, settle = 0;
                    bool stuck = false, hiddenLanding = false;
                    Feet raw = default;
                    for (int f = 0; f <= Seconds * fps; f++)
                    {
                        long now = f * Hz / fps + phase * Hz / 1000;
                        double t = now / (double)Hz;
                        while (next < packets.Count && packets[next].Arrival <= now)
                        {
                            var p = packets[next++];
                            raw = p.Feet;
                            h.Add(p.Arrival, raw.X, raw.Y, p.Stamp, p.Seq);
                        }
                        h.Present(now, true, raw.X, raw.Y - .2, -.2, solid, out double x, out double y, out double alpha);
                        var truth = path[(int)(t / (1.0 / PhysicsRate))];
                        double dx = x - truth.X, dy = y - (truth.Y - .2);
                        final = Math.Sqrt(dx * dx + dy * dy);
                        if (now >= firstAfter && alpha == 0 && x == raw.X && Math.Abs(y - (raw.Y - .2)) < 1e-6)
                            hiddenLanding = true;
                        still = final > 24 && alpha > 0 && Math.Abs(x - lastX) < 1e-6 && Math.Abs(y - lastY) < 1e-6 ? still + 1 : 0;
                        stuck |= still > fps;
                        if (t >= recoverFrom && final > 1) settle = t + 1.0 / fps - recoverFrom;
                        lastX = x;
                        lastY = y;
                    }
                    runs++;
                    if (stuck) frozen++;
                    if (hiddenLanding) hidden++;
                    else
                    {
                        worstSettle = Math.Max(worstSettle, settle);
                        if (settle > .400 + 1.0 / fps) lateVisible++;
                    }
                    if (final > 1e-6) wrongEndpoint++;
                    worstFinal = Math.Max(worstFinal, final);
                }
            }
            context.Note(FormattableString.Invariant($"gapMs={gap} speed={speed} drop={drop} runs={runs} frozen={frozen} hidden={hidden} lateVisible={lateVisible} wrongEndpoint={wrongEndpoint} worstFinalPx={worstFinal:F3} maxVisibleSettleMs={worstSettle * 1000:F3}"));
            failures += frozen + lateVisible + wrongEndpoint;
            TestContext.Equal(612, runs, "review sweep coverage per row");
        }
        TestContext.Equal(0, failures, "ledge recovery exceeded its visible deadline, froze or missed its accepted feet");
    }
}
