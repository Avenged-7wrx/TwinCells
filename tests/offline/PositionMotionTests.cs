using System;
using System.Diagnostics;
using TwinCells.Presence;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static class PositionMotionTests
{
    public static void TestMovingCadence(TestContext context)
    {
        foreach (int fps in new[] { 30, 60, 144, 240 })
        {
            var gate = new PositionProducer();
            int sent = 0;
            for (int i = 0; i < 2 * fps; i++)
            {
                long time = (long)i * Stopwatch.Frequency / fps;
                if (!gate.Offer(new(i, 0, 1, "A"), time, true, false)) continue;
                gate.Finish(true, time);
                sent++;
            }
            Equal(60, sent, $"moving writes in two seconds at {fps} fps");
            Equal(2L * fps, gate.Offers, "offer count");
            context.Note($"{fps} fps: {gate.Offers} offers, {sent} writes");
        }
    }

    public static void TestStopTurnForceAndMissedDeadlines(TestContext context)
    {
        var gate = new PositionProducer();
        var pose = new PositionPose(1, 2, 1, "A");
        bool Send(long t, PositionPose p)
        {
            if (!gate.Offer(p, t, true, false)) return false;
            gate.Finish(true, t);
            return true;
        }
        long step = PositionProducer.Period;
        True(Send(0, pose) && Send(1, pose) && Send(2, pose) && !Send(3, pose), "exactly two trailing repeats");
        True(!Send(1 + PositionProducer.Idle, pose) && Send(2 + PositionProducer.Idle, pose), "100 ms idle refresh");
        var turned = pose with { Dir = -1 };
        True(Send(3 + PositionProducer.Idle, turned), "turn sent immediately after the idle refresh");
        True(!Send(4 + PositionProducer.Idle, turned), "no immediate duplicate of the turn");
        True(Send(5 + PositionProducer.Idle, turned with { X = 0 }), "first movement still sent after the turn");
        True(!Send(5 * step - 1, turned with { X = -1 }) && Send(5 * step, turned with { X = -1 }),
             "subsequent movement resumes on the paced deadline");
        True(Send(5 * step + 1, pose with { Level = "B" }), "immediate level change");
        gate.Force();
        True(Send(5 * step + 2, pose with { Level = "B" }), "immediate force");
        True(Send(20 * step, pose with { Level = "B", X = 6 }), "one admission after stall");
        True(!Send(20 * step, pose with { Level = "B", X = 7 }), "no catch-up burst");
    }

    public static void TestHistoryWindow(TestContext context)
    {
        var h = new PositionHistory();
        long step = PositionProducer.Period;
        for (int i = 0; i < 6; i++) h.Add(i * step, i * 10, i * 2);
        True(h.Read(0, out var x, out _) && x == 20, "fixed four-sample ring holds oldest");
        True(h.Read(4 * step + step / 2, out x, out var y) && Math.Abs(x - 35) < .001 && Math.Abs(y - 7) < .001, "both axes interpolate");
        h.Add(5 * step, 53, 3);
        True(h.Read(20 * step, out x, out y) && x == 53 && y == 3, "equal-time newest and hold on underrun");
        h.Add(6 * step, 210, 0);
        True(h.Read(5 * step, out x, out _) && x == 210, "unmarked spatial cut");
        h.Add(20 * step, 220, 1);
        True(h.Read(8 * step, out x, out _) && x == 220, "long receive gap reanchors");
        h.Clear();
        True(!h.Read(20 * step, out _, out _), "empty until next sample");
    }

    private static long Ms(int value) => (long)value * Stopwatch.Frequency / 1000;
    private static double Draw(PositionHistory h, int ms)
    {
        True(h.Read(Ms(ms), out var x, out _), "visible timed pose");
        return x;
    }

    public static void TestPlayoutUnderrun(TestContext context)
    {
        var h = new PositionHistory();
        h.Add(Ms(0), 0, 0, 3000, 1);
        h.Add(Ms(34), 10, 0, 3034, 2);
        for (int t = 34; t <= 100; t += 2) Draw(h, t);
        double held = Draw(h, 100);
        True(held > 10 && held <= 13, "starved motion has a short bounded prediction");
        h.Add(Ms(100), 15, 0, 3066, 3);
        True(Math.Abs(Draw(h, 100) - held) < .001, "same-time arrival cannot move the visible pivot");
    }

    public static void TestSteadyRunBetweenPackets(TestContext context)
    {
        // 30 Hz POS with a fast poll, both travel directions and uneven render times.
        // Compare visible speed with the sender's speed, including the frame that gets a new POS.
        bool smooth = true;
        foreach (int fps in new[] { 60, 120, 144 })
        foreach (int sign in new[] { -1, 1 })
        {
            var history = new PositionHistory();
            double previous = 0, lastTime = 0, sum = 0, duration = 0, peak = 0;
            int slot = 0;
            for (int frame = 0; frame < 3 * fps; frame++)
            {
                double t = (frame + (frame % 3 - 1) * .1) * 1000 / fps;
                while (true)
                {
                    double source = slot * 1000.0 / 30;
                    double arrival = source + 20 + (slot * 7 % 11) * .25;
                    if (arrival > t) break;
                    Sample(history, arrival, source, sign * slot * 8, slot + 1);
                    slot++;
                }
                if (slot == 0) continue;
                history.Present(At(t), true, 0, 0, 0, null, out double x, out _, out _);
                if (t >= 500)
                {
                    double dt = t - lastTime;
                    double error = sign * (x - previous) * 1000 / dt - 240;
                    sum += error * error * dt;
                    duration += dt;
                    peak = Math.Max(peak, Math.Abs(.24 * (t - 20) - sign * x));
                }
                previous = x;
                lastTime = t;
            }
            double rms = Math.Sqrt(sum / duration);
            context.Note($"run {fps}Hz dir={sign} speedRms={rms:F2}px/s peakLag={peak:F2}px");
            smooth &= rms < 100 && peak < 4;
        }
        True(smooth, "steady run stalls between adjacent positions or jumps on receipt");
    }

    public static void TestSteadyRunPredictionLimits(TestContext context)
    {
        static double Ahead(double middle, int jitter, Func<int,int,bool>? wall = null)
        {
            var h = new PositionHistory();
            h.Add(Ms(0), 4, 0, 0, 1);
            h.Add(Ms(33 + jitter), middle, 0, 33, 2);
            h.Add(Ms(66), 20, 0, 66, 3);
            for (int t = 66; t < 94; t++) Draw(h, t);
            True(h.Read(Ms(94), out var x, out _, wall), "missing running pose");
            return x - 20;
        }
        True(Ahead(16, 0) < 3, "braking must not borrow steady travel");
        True(Ahead(12, 24) < 3, "a compressed batch must keep its ordinary reserve");
        True(Ahead(12, 0, (x, _) => x == 1) is > 3.99 and < 4, "clip the run at the wall");
        True(Ahead(12, 0) is > 5 and < 6, "advance through the slot without spending six pixels");
    }

    public static void TestPlayoutBusyHole(TestContext context)
    {
        var h = new PositionHistory();
        h.Add(Ms(0), 0, 0, 0, 1);
        h.Add(Ms(34), 8, 0, 34, 2);
        for (int t = 34; t < 105; t++) Draw(h, t);
        double before = Draw(h, 105);
        h.Add(Ms(105), 26, 0, 105, 5);
        True(Math.Abs(Draw(h, 105) - before) < .001, "two missing slots cannot jump the pivot");
        double last = before;
        for (int t = 110; t <= 160; t += 5)
        {
            double x = Draw(h, t);
            True(x >= last - .1 && x - last < 5, "continuous catch-up after hole");
            last = x;
        }
        True(last > 25, "fresh authoritative movement is reached");
    }

    public static void TestPlayoutIdleStartAndTurn(TestContext context)
    {
        var g = new PositionProducer();
        bool Send(int ms, double x)
        {
            long t = Ms(ms);
            if (!g.Offer(new(x, 0, 1, "A"), t, true, false)) return false;
            g.Finish(true, t);
            return true;
        }
        True(Send(0, 0) && Send(1, 0) && Send(2, 0) && Send(104, 0), "idle refresh admitted");
        True(Send(110, 1), "first moving frame after idle refresh gets a cadence slot");
        True(!Send(111, 2), "borrowed slot cannot burst");
        True(Send(201, 5) && Send(207, 4), "velocity reversal admitted on the reversing frame");
        int writes = 0;
        for (int t = 208; t < 2208; t++) if (Send(t, (t & 1) == 0 ? 3 : 4)) writes++;
        True(writes <= 61, "alternating edges cannot defeat the 30 Hz cap");
        g = new PositionProducer();
        True(Send(0, 0) && Send(34, 8), "moving writer primed");
        True(!Send(68, 8) && Send(101, 8) && !Send(135, 8) && Send(168, 8),
             "two paced trailing writes after ordinary motion");
        True(!Send(235, 8) && Send(268, 8), "after both repeats return to 100 ms idle");
    }

    public static void TestPlayoutSegmentClear(TestContext context)
    {
        var h = new PositionHistory();
        h.Add(Ms(10), 0, 0, 4080, 1);
        h.Add(Ms(44), 8, 0, 4114, 2);
        True(Draw(h, 42) < 8, "wrapped timestamp stays in the same segment");
        h.Add(Ms(50), 22, 0, 4416, 3);
        True(Draw(h, 50) == 22, "sender hiatus clears even when TCP arrivals bunch");
        h.Clear();
        True(!h.Read(Ms(51), out _, out _), "empty during discontinuity");
        h.Add(Ms(52), 30, 0, 3500, 1);
        True(Draw(h, 52) == 30 && h.Left == 1 && h.Right == 0, "new world drops clock, bias and endpoint IDs");
    }

    public static void TestStartAndReversalAcrossIdleRefresh(TestContext context)
    {
        // Tune 1 at 60 FPS. Include both sides of the 100 ms confirmation and
        // later refreshes, including a start that already borrowed the turn slot.
        foreach (var (start, expectedTurn) in new[] { (25, 26), (7, 8), (9, 12), (15, 18), (17, 18), (27, 30) })
        {
            var sender = new PositionProducer();
            var receiver = new PositionHistory();
            int first = -1, turn = -1, drawTurn = -1, seq = 0;
            double previous = 100;
            for (int frame = 0; frame <= start + 5; frame++)
            {
                long now = frame * Stopwatch.Frequency / 60;
                double x = frame < start ? 100 : 103 - 3 * (frame - start);
                var pose = new PositionPose(x, 200, frame <= start ? 1 : -1, "PrisonCourtyard");
                if (sender.Offer(pose, now, true, false))
                {
                    sender.Finish(true, now);
                    receiver.Add(now, x, pose.Y, PositionHistory.Stamp(now), ++seq);
                    if (frame >= start && first < 0) first = frame;
                    if (pose.Dir == -1 && turn < 0) turn = frame;
                }
                True(receiver.Read(now, out var draw, out _), "visible after the first POS");
                if (frame > start && draw < previous && drawTurn < 0) drawTurn = frame;
                previous = draw;
            }
            context.Note($"start={start} first POS={first} reversed POS={turn} first decreasing draw={drawTurn}");
            Equal(start, first, "first moving POS after idle");
            Equal(expectedTurn, turn, $"turn POS for start on frame {start}");
            if (start == 25) Equal(26, drawTurn, "the review's first decreasing receiver draw");
        }
    }

    public static void TestPlayoutCompressedArrivals(TestContext context)
    {
        var h = new PositionHistory();
        h.Add(Ms(20), 0, 0, 2000, 1);
        h.Add(Ms(54), 8, 0, 2034, 2);
        for (int t = 54; t < 124; t++) Draw(h, t);
        h.Add(Ms(124), 16, 0, 2067, 3);
        h.Add(Ms(124), 24, 0, 2100, 4);
        bool interior = false;
        for (int t = 124; t < 195; t++)
        {
            double x = Draw(h, t);
            if (h.Left == 3 && h.Right == 4 && h.Weight > 0 && h.Weight < 1 && x > 16 && x < 24)
                interior = true;
        }
        True(interior, "both equal-arrival samples retain their original sender-time interval");
    }

    public static void TestTitleAndNestedFrameOwnership(TestContext context)
    {
        var phase = new PresenceFrame();
        int inbox = 0, presents = 0;
        void Draw() { presents++; phase.Run(1, Drain, Draw); }
        void Drain() { inbox++; phase.Run(1, Drain, Draw); }
        phase.Run(1, Drain, null);
        phase.Run(1, Drain, Draw);
        phase.Run(1, Drain, Draw);
        Equal((1, 1), (inbox, presents), "menu first, nested inbox and draw, duplicate game entry");
        phase.Run(2, Drain, Draw);
        phase.Run(2, Drain, null);
        Equal((2, 2), (inbox, presents), "game first, same-frame menu");
        try { phase.Run(3, () => throw new Exception("fixture"), Draw); } catch (Exception) { }
        phase.Run(4, Drain, Draw);
        Equal((3, 3), (inbox, presents), "next frame recovers after exception");
    }

    private static readonly int[] RenderRates = { 30, 60, 144, 240 };
    private static long At(double ms) => (long)Math.Round(ms * Stopwatch.Frequency / 1000);

    private static void Sample(PositionHistory h, double arrival, double source, double x, int seq) =>
        h.Add(At(arrival), x, 0, PositionHistory.Stamp(At(source)), seq);

    private static double JitterMs(PositionHistory h) =>
        (double)typeof(PositionHistory).GetField("_jitter",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(h)!
        * 1000 / Stopwatch.Frequency;

    public static void TestRecoveryFourMissingPositions(TestContext context)
    {
        bool passed = true;
        foreach (int fps in RenderRates)
        {
            var h = new PositionHistory();
            int slot = 0;
            double previous = 0, first = 0, worst = 0;
            for (int frame = 0; frame <= fps; frame++)
            {
                double ms = frame * 1000.0 / fps;
                while (At(slot * 1000.0 / 30) <= At(ms))
                {
                    if (slot < 2 || slot >= 6) Sample(h, slot * 1000.0 / 30, slot * 1000.0 / 30, slot * 10, slot + 1);
                    slot++;
                }
                True(h.Read(At(ms), out var x, out _), "visible after the first sample");
                if (frame == (fps + 4) / 5) first = x - previous;
                if (ms >= 200) worst = Math.Max(worst, x - previous);
                previous = x;
            }
            // Above six pixels of ordinary travel there is no spare correction budget.
            double truthStep = 300.0 / fps;
            double correction = Math.Min(500.0 / fps, Math.Max(0, 5.95 - truthStep));
            context.Note($"{fps}fps first={first:F3}px maxRecovery={worst:F3}px truth={truthStep:F3}px");
            passed &= first <= truthStep + correction + .001 &&
                      worst <= Math.Max(6, truthStep) + .015 && previous > 255;
        }
        True(passed, "lost POS recovery exceeds the per-frame motion budget or fails to resume");
    }

    public static void TestPositionRetryAndIdleRefresh(TestContext context)
    {
        var sender = new PositionProducer();
        bool Attempt(int ms, int x, bool admitted = true)
        {
            long now = At(ms);
            if (!sender.Offer(new(x, 0, 1, "A"), now, true, false)) return false;
            sender.Finish(admitted, now);
            return true;
        }
        True(Attempt(0, 0) && Attempt(34, 1, false), "moving writer goes busy");
        True(!Attempt(51, 2) && !Attempt(66, 3), "busy writer waits for the next regular deadline");
        True(Attempt(67, 4, false) && !Attempt(85, 5), "continued outage stays paced");
        True(Attempt(101, 6) && !Attempt(102, 7), "newest pose resumes without a catch-up burst");

        sender = new PositionProducer();
        True(Attempt(0, 0) && Attempt(100, 1, false), "unused send slots before a busy spell");
        True(!Attempt(117, 1), "unchanged rejected pose never enters the mid-period formatter");
        True(Attempt(118, 2, false), "one spare attempt can send a newer pose");
        True(!Attempt(135, 3) && Attempt(152, 4, false) && !Attempt(170, 5),
            "a continuous outage gets only one intermediate attempt");
        True(Attempt(186, 6) && !Attempt(187, 7), "ordinary cadence resumes after the outage");

        sender = new PositionProducer();
        True(Attempt(0, 0) && Attempt(1, 0) && Attempt(2, 0), "initial stationary pose and repeats");
        True(Attempt(102, 0) && !Attempt(202, 0) && Attempt(222, 0), "100 ms confirmation then 120 ms idle refresh");
        True(Attempt(224, 1), "movement after an idle refresh starts immediately");
    }

    public static void TestPeriodicBusyPositionAttempts(TestContext context)
    {
        var sender = new PositionProducer();
        int attempts = 0, writes = 0;
        // The review's 60 FPS writer refuses frames 2 and 5 of every six.
        for (int frame = 0; frame < 7200; frame++)
        {
            long now = frame * Stopwatch.Frequency / 60;
            int k = frame % 1200;
            var pose = new PositionPose(100 + Math.Min(k, 1200 - k), 200, k < 600 ? 1 : -1, "PrisonCourtyard");
            if (!sender.Offer(pose, now, true, false)) continue;
            bool admitted = frame % 6 is not (2 or 5);
            sender.Finish(admitted, now);
            if (frame < 600) continue;
            attempts++;
            if (admitted) writes++;
        }
        context.Note($"110 s after warmup: {attempts} attempts, {writes} writes");
        Equal(3300, attempts, "continuous busy-writer attempts stay at tune-1 cadence");
        Equal(2211, writes, "busy writer delivers the tune-1 write count");
    }

    public static void TestClockSkewAndLongSession(TestContext context)
    {
        bool passed = true;
        foreach (int fps in RenderRates)
        foreach (double rate in new[] { .998, 1, 1.002 })
        {
            var h = new PositionHistory();
            int slot = 0, holds = 0;
            double last = 0;
            for (int frame = 0; frame <= 1800 * fps; frame++)
            {
                double t = frame * 1000.0 / fps;
                while (At(slot * 1000.0 / 30) <= At(t))
                {
                    double source = slot * 1000.0 / 30;
                    Sample(h, source + 100, source * rate + 4020, slot * 10, slot + 1);
                    slot++;
                }
                True(h.Read(At(t + 100), out var x, out _), "clock fixture has a visible pose");
                if (frame > 0 && x == last) holds++;
                last = x;
                if (frame == 360 * fps || frame == 1800 * fps)
                {
                    double jitter = JitterMs(h);
                    context.Note($"{fps}fps {rate:F3}x {frame / fps}s jitter={jitter:F2}ms holds={holds}/{fps}");
                    passed &= jitter <= 5 && holds == 0 && Math.Abs(x - .3 * t) < 14;
                }
                if (frame % fps == 0) holds = 0;
            }
        }
        True(passed, "constant-rate motion must keep advancing under sustained clock skew");
    }

    public static void TestClockDelaySteps(TestContext context)
    {
        bool passed = true;
        foreach (int fps in RenderRates)
        {
            var h = new PositionHistory();
            int slot = 0, holds = 0;
            double previous = 0, peakExtra = 0;
            for (int frame = 0; frame <= 18 * fps; frame++)
            {
                double now = frame * 1000.0 / fps;
                while (true)
                {
                    double source = slot * 1000.0 / 30;
                    // The ordered transport drains the in-flight queue when the path gets faster.
                    double arrival = source + (slot >= 60 && slot < 360 ? 220 : 20);
                    if (slot >= 360) arrival = Math.Max(arrival, 359 * 1000.0 / 30 + 220);
                    if (At(arrival) > At(now)) break;
                    Sample(h, arrival, source, slot * 10, slot + 1);
                    slot++;
                }
                if (!h.Read(At(now), out var x, out _)) continue;
                if (x == previous) holds++;
                if (now >= 2000) peakExtra = Math.Max(peakExtra, x - previous - 300.0 / fps);
                previous = x;
                if (frame == 5 * fps || frame == 12 * fps || frame == 15 * fps)
                {
                    double jitter = JitterMs(h);
                    double latestTruth = .30 * (now - (now <= 12000 ? 220 : 20));
                    context.Note($"{fps}fps t={frame / fps}s jitter={jitter:F2}ms holds={holds}/{fps} lag={latestTruth - x:F2}px");
                    passed &= jitter <= 5 && holds == 0 && Math.Abs(latestTruth - x) < 15;
                }
                if (frame % fps == 0) holds = 0;
            }
            context.Note($"{fps}fps maximum forward excess={peakExtra:F3}px");
            passed &= peakExtra < 6;
        }
        True(passed, "each delay plateau must resume steady motion within three seconds without a catch-up snap");
    }

    public static void TestClockCompressedLongGap(TestContext context)
    {
        bool passed = true;
        foreach (int fps in RenderRates)
        foreach (long gap in new[] { 50L, 251L, 4146L, (1L << 32) + 50 })
        {
            var h = new PositionHistory();
            Sample(h, 10000, 0, 0, 1);
            True(h.Read(At(10000), out _, out _), "first pose");
            for (int frame = 1; frame * 1000.0 / fps < 15; frame++)
                h.Read(At(10000 + frame * 1000.0 / fps), out _, out _);
            Sample(h, 10015, gap, 40, 2);
            // Inspect the exact admission instant as well as the next regularly scheduled draw.
            h.Read(At(10015), out var admitted, out _);
            h.Read(At(10000 + Math.Ceiling(.015 * fps) * 1000 / fps), out var next, out _);
            context.Note($"{fps}fps gap={gap}ms admission={admitted:F2}px next={next:F2}px");
            passed &= gap <= 250 ? admitted < 40 : admitted == 40 && next == 40 && h.Left == 2 && h.Right == 0;
        }
        True(passed, "compressed delivery must preserve short segments and land on the first frame after long sender gaps");
    }

    public static void TestDisplayCorrectionAfterSilence(TestContext context)
    {
        double largest = 0;
        foreach (bool stamped in new[] { true, false })
        for (int fps = 30; fps <= 240; fps++)
        {
            var history = new PositionHistory();
            history.Add(0, 0, 0, stamped ? 0 : -1, 1);
            long dt = Stopwatch.Frequency / fps;
            double x = 0, y = 0;
            for (int frame = 0; frame <= fps * 2; frame++)
            {
                long now = frame * dt;
                if (frame == fps / 2)
                    history.Add(now, -80, 60, stamped ? PositionHistory.Stamp(now) : -1, 8);
                double lastX = x, lastY = y;
                history.Present(now, true, -80, 60, 0, null, out x, out y, out var alpha);
                double step = Math.Sqrt((x-lastX)*(x-lastX) + (y-lastY)*(y-lastY));
                largest = Math.Max(largest, step);
                double frameBudget = 320.0 * dt / Stopwatch.Frequency;
                True(step <= frameBudget + .001, "post-gap vector correction exceeded 320 px/s");
                if (frame >= fps / 2)
                {
                    double paid = Math.Min(100.0, (frame - fps / 2 + 1) * frameBudget);
                    True(Math.Abs(x + .8 * paid) < .001 && Math.Abs(y - .6 * paid) < .001,
                        "the diagonal correction must spend its elapsed-time budget toward the accepted feet");
                    True(alpha == 1 && history.SoftTransition == 0, "ordinary packet loss must remain scored");
                }
                history.Present(now, true, -80, 60, 0, null, out var duplicate, out _, out _);
                Equal(x, duplicate, "a second placement at the same tick cannot spend another correction");
            }
            True(x == -80 && y == 60, "remaining error closes even with no further packets");
        }
        context.Note($"211 frame rates, stamped and unstamped, maximum correction {largest:F3} px");
    }

    public static void TestSoftLandingPresentation(TestContext context)
    {
        foreach (var fps in RenderRates)
        {
            var h = new PositionHistory();
            long dt = Stopwatch.Frequency / fps, now = 0, lastId = 0;
            h.Add(now, 0, 0, 0, 1);
            h.Present(now, true, 0, 0, 0, null, out _, out _, out _);
            foreach (var cause in new[] { "teleport", "level", "restart", "lift-on", "lift-off", "down", "revive", "unmarked teleport" })
            {
                now += Ms(200);
                double target = now / (double)Ms(1);
                if (cause != "unmarked teleport") h.Clear();
                if (cause == "lift-on") h.SetPin(true);
                bool owned = cause == "down" || cause == "lift-on";
                h.Add(now, target, -target, PositionHistory.Stamp(now), 2);
                True(h.Read(now, out var endpoint, out _) && endpoint == target, "landing is immediately available");
                h.Present(now, !owned, target, -target, 0, null, out var x, out var y, out var alpha, owned);
                True(x == target && y == -target && alpha == 0 && h.SoftTransition > lastId,
                    "the destination is invisible on its first frame and uses a new transition ID");
                lastId = h.SoftTransition;
                for (int f = 1; f * dt < Ms(100); f++)
                {
                    if (cause == "lift-on")
                        h.Present(now + f*dt, false, 999, 999, 0, null, out x, out y, out _);
                    h.Present(now + f*dt, !owned, target, -target, 0, null, out x, out y, out var next, owned);
                    True(x == target && y == -target && next > alpha && next < 1 && h.SoftTransition == lastId,
                        "every fading frame remains at the destination");
                    alpha = next;
                }
                h.Present(now + Ms(100), !owned, target, -target, 0, null, out x, out y, out alpha, owned);
                True(alpha == 1 && h.SoftTransition == 0 && x == target, "fully visible at 100 ms");
            }
        }
        context.Note("Eight landing paths at 30/60/144/240 FPS, transparent at relocation, fully visible at 100 ms.");
    }

    public static void TestDisplayRepaysTransverseCorrection(TestContext context)
    {
        double peak = 0;
        for (int fps = 30; fps <= 240; fps++)
        foreach (int speed in new[] { 0, 180 })
        {
            var history = new PositionHistory();
            int slot = 0;
            double previousY = 0;
            for (int f = 0; f <= 2 * fps; f++)
            {
                long now = (long)f * Stopwatch.Frequency / fps;
                while (At(slot * 1000.0 / 30) <= now)
                {
                    long sample = At(slot * 1000.0 / 30);
                    history.Add(sample, speed * slot / 30.0, slot >= 30 ? 80 : 0,
                        PositionHistory.Stamp(sample), slot + 1);
                    slot++;
                }
                history.Present(now, true, 0, 0, 0, null, out _, out var y, out var alpha);
                if (f >= fps)
                {
                    double correction = Math.Abs(y - previousY);
                    peak = Math.Max(peak, correction);
                    True(correction <= 320.0 / fps + .001 && alpha == 1,
                        "one displaced POS cannot turn sideways debt into native-speed travel");
                }
                previousY = y;
            }
            True(Math.Abs(previousY - 80) < .001, "sideways error closes even with more than 5.4 px/frame of normal travel");
        }
        context.Note($"211 frame rates, stationary and moving, 80 px ordinary correction, peak {peak:F3} px");
    }

    public static void TestBoundedDisplayTakesTheTurn(TestContext context)
    {
        foreach (var (fps, start, irregular, expected) in new[] {
            (60, 25, false, 26), (144, 7, false, 8), (240, 8, true, 10),
            (240, 11, false, 12), (240, 25, false, -1) })
        {
            var producer = new PositionProducer();
            var history = new PositionHistory();
            double previous = 100;
            int seq = 0, first = -1;
            for (int frame = 0; frame <= start + 10; frame++)
            {
                long now = frame * Stopwatch.Frequency / fps;
                if (irregular && frame % 3 == 2) now += Stopwatch.Frequency / (5 * fps);
                double raw = fps != 60 && frame < 4 ? 88 + 3 * frame : 100;
                if (frame >= start) raw = 103 - 3 * (frame - start);
                if (producer.Offer(new(raw, 200, frame <= start ? 1 : -1, "A"), now, true, false))
                {
                    producer.Finish(true, now);
                    history.Add(now, raw, 200, PositionHistory.Stamp(now), ++seq);
                }
                history.Present(now, true, raw, 200, 0, null, out var x, out _, out _);
                if (first < 0 && frame > start && x < previous) first = frame;
                previous = x;
            }
            Equal(expected, first, $"first decreasing sprite frame at {fps} FPS starting on {start}");
        }
    }

    public static void TestPredictionGravityAndSolids(TestContext context)
    {
        var h = new PositionHistory();
        h.Add(Ms(0), 2, 0, 0, 1);
        h.Add(Ms(30), 10, 0, 30, 2);
        h.Add(Ms(60), 18, 0, 60, 3);
        double free = 0, blocked = 0;
        for (int t = 60; t <= 160; t += 2)
        {
            h.Read(Ms(t), out free, out _);
            h.Read(Ms(t), out blocked, out _, (cx, cy) => cx == 1);
        }
        True(free > 24 && free < 30 && blocked < 24 && blocked > 23.99,
            "late corroborated velocity advances farther while a solid wall clips prediction");
        double held = free;
        h.Read(Ms(260), out free, out _);
        Equal(held, free, "prediction exhausts its horizon");
        var jump = new PositionHistory();
        jump.Add(Ms(0), 0, 28, 0, 1);
        jump.Add(Ms(30), 0, 23, 30, 2);
        jump.Add(Ms(60), 0, 20, 60, 3);
        jump.Read(Ms(60), out _, out _);
        jump.Read(Ms(120), out _, out var slowed);
        True(slowed > 18 && slowed < 20.1, "bounded downward gravity slows ascent near its apex");
        var fall = new PositionHistory();
        fall.Add(0, 23, 13, 0, 1);
        fall.Add(Ms(30), 23, 17, 30, 2);
        fall.Add(Ms(60), 23.8, 23, 60, 3);
        fall.Read(Ms(60), out _, out _);
        fall.Read(Ms(140), out var wall, out var floor, (cx, cy) => cx == 1 || cy == 1);
        True(wall < 24 && floor == 24, "diagonal prediction stops at the wall and floor");
        context.Note($"late free X={free:F3} solid X={blocked:F3} floor Y={floor:F3} capped ascent Y={slowed:F3}");
    }
}
