using System;
using System.Collections.Generic;
using System.Diagnostics;
using TwinCells.Presence;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static class PartnerMotionTests
{
    private static readonly long Hz = Stopwatch.Frequency;
    private static readonly int[] Rates = { 30, 60, 144, 240 };

    // The dive uses the reviewed 30 Hz fixed-step model, 24 px cells, and the initial bump.
    // Interpolate the synthetic sender's feet between physics updates. The receiver only gets POS.
    private static (Func<double,double> Truth, double End) Dive(int cells)
    {
        var feet = new List<double> { 0 };
        double gravity = 0, bump = 1, height = cells * 24;
        while (feet[^1] < height)
        {
            gravity = .90 * gravity + .065 * 1.5;
            feet.Add(Math.Min(height, feet[^1] + 24 * (gravity + bump)));
            bump *= .94;
        }
        double Truth(double time)
        {
            double phase = Math.Clamp((time - 1) * 30, 0, feet.Count - 1);
            int i = (int)phase;
            return i == feet.Count - 1 ? height : feet[i] + (phase-i) * (feet[i+1]-feet[i]);
        }
        return (Truth, 1 + (feet.Count - 1) / 30.0);
    }

    private static (double Peak, double Over24, double Settled, double TargetPeak, double Overshoot) Move(
        Func<double,double> truth, double end, bool vertical, int fps, int delayMs, Func<int,int,bool>? solid,
        bool edges = false, int dropMoving = 0, int phaseMs = 0, bool loseStop = false)
    {
        var producer = new PositionProducer();
        var velocity = new HorizontalMotionEdges();
        var history = new PositionHistory();
        var target = new PositionHistory();
        int sendFrame = 0, seq = 0, moving = 0;
        double peak = 0, over = 0, settled = -1, targetPeak = 0, raw = 0, overshoot = 0;
        long endTick = (long)Math.Floor(end * Hz);
        long delay = Hz * delayMs / 1000;
        // Keep enough post-landing draws to measure even the original 30 Hz catch-up.
        for (int frame = 0; frame <= 4 * fps; frame++)
        {
            long now = frame * Hz / fps + phaseMs * Hz / 1000;
            while (sendFrame * Hz / 60 + delay <= now)
            {
                long t = sendFrame++ * Hz / 60;
                double pos = truth(t / (double)Hz);
                var pose = new PositionPose(vertical ? 0 : pos, vertical ? pos : 0, 1, "A");
                bool sent = producer.Offer(pose, t, true, false);
                if (sent)
                {
                    producer.Finish(true, t);
                    seq++;
                    if (pos == 0 || ++moving != dropMoving)
                    {
                        raw = pos;
                        long stamp = PositionHistory.Stamp(producer.TimeSinceStart(t));
                        history.Add(t + delay, pose.X, pose.Y, stamp, seq);
                        target.Add(t + delay, pose.X, pose.Y, stamp, seq);
                    }
                }
                if (edges && velocity.Observe(t, pose, 0, 0, out long onset, out int speed, sent))
                {
                    if (velocity.LegacyOnset >= 0)
                        history.ChangeHorizontalVelocity(PositionHistory.Stamp(producer.TimeSinceStart(velocity.LegacyOnset)), speed);
                    if (!loseStop || speed != 0)
                        history.ChangeHorizontalVelocity(PositionHistory.Stamp(producer.TimeSinceStart(onset)), speed, speed == 0 ? null : pose.X);
                }
            }
            if (seq == 0) continue;
            history.Present(now, true, vertical ? 0 : raw, vertical ? raw : 0, 0, solid,
                out var x, out var y, out var alpha);
            target.Read(now, out var tx, out var ty, solid);
            double shown = vertical ? y : x, time = now / (double)Hz;
            double error = Math.Abs(shown - truth(time));
            overshoot = Math.Max(overshoot, (shown - truth(end)) * Math.Sign(truth(end) - truth(0)));
            peak = Math.Max(peak, error);
            targetPeak = Math.Max(targetPeak, Math.Abs(shown - (vertical ? ty : tx)));
            if (error > 24) over += 1000.0 / fps;
            // First frame permanently within one pixel of the landing, including later overshoot.
            if (now >= endTick)
            {
                if (error > 1) settled = -1;
                else if (settled < 0) settled = time;
            }
            if (time >= 1) True(alpha == 1, "ordinary fast motion must stay visible");
        }
        True(settled >= 0, "move did not settle by the last draw");
        return (peak, over, Math.Max(0, 1000 * (settled-end)), targetPeak, overshoot);
    }

    private static void CheckMove(TestContext context, string name, Func<double,double> truth,
        double end, bool vertical, Func<int,int,bool>? solid)
    {
        bool passed = true;
        foreach (int fps in Rates)
        foreach (int delay in new[] { 0, 40 })
        {
            var m = Move(truth, end, vertical, fps, delay, solid);
            context.Note(FormattableString.Invariant(
                $"{name} fps={fps} delayMs={delay} truePeakPx={m.Peak:F3} over24Ms={m.Over24:F3} settledMs={m.Settled:F3} vsTargetPx={m.TargetPeak:F3}"));
            if (delay == 0) passed &= m.Peak <= 24 && m.Over24 == 0 && m.Settled <= 100.001;
            else passed &= m.TargetPeak <= 24 && m.Settled <= delay + 100.001;
        }
        True(passed, name + " exceeds the fast-move lag or settling bound");
    }

    private static void CheckDive(TestContext context, int cells)
    {
        var path = Dive(cells);
        CheckMove(context, "dive" + cells, path.Truth, path.End, true, (_, y) => y >= cells);
    }

    public static void TestDiveTenCells(TestContext context) => CheckDive(context, 10);
    public static void TestDiveTwentyCells(TestContext context) => CheckDive(context, 20);

    public static void TestDash(TestContext context) => CheckMove(context, "dash",
        t => 960 * Math.Clamp(t-1, 0, .15), 1.15, false, null);

    public static void TestFastLunge(TestContext context) => CheckMove(context, "lunge",
        t => 1200 * Math.Clamp(t-1, 0, .15), 1.15, false, null);

    public static void TestRoll(TestContext context) => CheckMove(context, "roll",
        t => 530 * Math.Clamp(t-1, 0, .4), 1.4, false, null);

    public static void TestLungeFromRunning(TestContext context)
    {
        static double RunThenLunge(double t) =>
            280 * Math.Clamp(t - .5, 0, 1) + 1200 * Math.Clamp(t - 1.5, 0, .25);
        bool passed = true;
        foreach (int fps in Rates)
        foreach (int delay in new[] { 0, 40 })
        {
            var m = Move(RunThenLunge, 1.75, false, fps, delay, null);
            context.Note(FormattableString.Invariant(
                $"POS-only running lunge fps={fps} delayMs={delay} truePeakPx={m.Peak:F3} over24Ms={m.Over24:F3} settledMs={m.Settled:F3} vsTargetPx={m.TargetPeak:F3}"));
            passed &= m.TargetPeak <= 24 && m.Settled <= 100.001 + delay;
        }
        True(passed, "running lunge exceeded one cell from the received trajectory or missed its landing");
    }

    public static void TestRunningLungeTruth(TestContext context)
    {
        double peak = 0, over = 0;
        foreach (int fps in Rates)
        for (int phase = 0; phase <= 32; phase += 2)
        foreach (int sign in new[] { -1, 1 })
        {
            double Path(double t) => sign * (280 * Math.Clamp(t-.5, 0, 1) + 1200 * Math.Clamp(t-1.5, 0, .25));
            var m = Move(Path, 1.75, false, fps, 0, null, edges:true, phaseMs:phase);
            peak = Math.Max(peak,m.Peak); over = Math.Max(over,m.Over24);
        }
        context.Note(FormattableString.Invariant($"running lunge, both directions, 17 phases, truePeakPx={peak:F3} maxOver24Ms={over:F3}"));
        True(peak <= 24, "running lunge exceeds one cell from sender truth");
    }

    public static void TestDashWithLostLaunch(TestContext context)
    {
        double worst = 0;
        foreach (int drop in new[] { 1, 2 })
        {
            double peak = 0, over = 0;
            foreach (int fps in Rates)
            for (int phase = 0; phase <= 32; phase += 2)
            foreach (int speed in new[] { -1200, -960, 960, 1200 })
            {
                var m = Move(t => speed * Math.Clamp(t-1, 0, .3), 1.3, false, fps, 0, null,
                    edges:true, dropMoving:drop, phaseMs:phase);
                peak = Math.Max(peak,m.Peak); over = Math.Max(over,m.Over24);
            }
            context.Note(FormattableString.Invariant($"dash missing moving POS {drop}, both directions, 17 phases, truePeakPx={peak:F3} maxOver24Ms={over:F3}"));
            worst = Math.Max(worst, peak);
        }
        True(worst <= 24, "dash with one missing POS exceeds one cell from sender truth");
    }

    public static void TestIdleHeartbeatsDuringRunningLunge(TestContext context)
    {
        var sender=new PositionProducer();
        var receiver=new PositionHistory();
        double peak=0;
        int send=0, seq=0, measured=0;
        long latest=0;
        double Path(double t) => 280*Math.Clamp(t-.5,0,1)+1200*Math.Clamp(t-1.5,0,.25);
        for (int i=0; i<250; i++)
        {
            long now=i*Hz/144 + 18*Hz/1000;
            while (send*Hz/60 <= now)
            {
                long tick=send++*Hz/60;
                var pose=new PositionPose(Path(tick/(double)Hz),0,1,"A");
                if (!sender.Offer(pose,tick,true,false)) continue;
                sender.Finish(true,tick);
                receiver.Add(tick,pose.X,0,PositionHistory.Stamp(tick),++seq);
                latest=tick;
            }
            receiver.Read(now,out var x,out _);
            if (now >= 1.64*Hz && now <= 1.74*Hz && now-latest < .006*Hz)
            {
                measured++;
                peak=Math.Max(peak,Math.Abs(x-Path(now/(double)Hz)));
            }
        }
        context.Note(FormattableString.Invariant($"POS only, fresh lunge packets after idle, draws={measured} truePeakPx={peak:F3}"));
        True(measured>=2 && peak<=24,"fresh lunge packets carried more than one cell of idle loss deficit");
    }

    public static void TestVelocityLossFallback(TestContext context)
    {
        var h=new PositionHistory();
        for(int i=0;i<5;i++) h.Add(i*Hz/30,12,24,PositionHistory.Stamp(i*Hz/30),i+1);
        long start=Hz/5;
        True(h.ChangeHorizontalVelocity(200,1200), "accept an in-world launch");
        Func<int,int,bool> wall=(cx,cy)=>cx==1;
        for(int i=0;i<=15;i++)
        {
            long now=start+i*Hz/240;
            h.Present(now,true,12,24,0,wall,out var x,out _,out _);
            True(x<24,"velocity cue crossed a whole blocking cell during loss");
        }
        // The stop cue is lost. Two accepted stationary feet override the launch.
        h.Add(start+Hz/15,22,24,266,6);
        h.Add(start+Hz/10,22,24,300,7);
        True(!h.ChangeHorizontalVelocity(220,1200),"a late launch contradicts the stationary POS");
        double peak=0;
        for(int i=0;i<=24;i++)
        {
            long now=start+Hz/10+i*Hz/240;
            h.Present(now,true,22,24,0,null,out var x,out _,out _);
            if(i>=12) peak=Math.Max(peak,Math.Abs(x-22));
        }
        context.Note(FormattableString.Invariant($"lost velocity stop, stationary endpoint error={peak:F3} px"));
        True(peak<.01,"a lost stop kept predicting beyond later stationary POS");

        var limits = new PositionHistory();
        limits.Add(0, 100, 0, 1000, 1);
        True(!limits.ChangeHorizontalVelocity(1033, 1200, double.NaN) &&
            !limits.ChangeHorizontalVelocity(1033, 1200, double.PositiveInfinity) &&
            !limits.ChangeHorizontalVelocity(1002, 1200, 130) &&
            !limits.ChangeHorizontalVelocity(1100, 1200, 197) &&
            !limits.ChangeHorizontalVelocity(1201, 1200, 110) &&
            !limits.ChangeHorizontalVelocity(1033, 0, 110), "impossible or unbound observed X was accepted");
        True(limits.ChangeHorizontalVelocity(1033, 1200, 139.5) &&
            !limits.ChangeHorizontalVelocity(1033, 1200, 140), "rejected cues spent a valid stamp or a duplicate was accepted");
    }

    public static void TestUnannouncedHorizontalStop(TestContext context)
    {
        double worst = 0;
        var durations = new List<double> { .2, .4 };
        for (int i = 0; i < 24; i++) durations.Add(.150 + .004 * i);
        foreach (int speed in new[] { 530, 720, 960, 1200 })
        {
            double peak = 0;
            foreach (int fps in Rates)
            for (int phase = 0; phase <= 32; phase += 2)
            foreach (int delay in new[] { 0, 40 })
            foreach (double duration in durations)
            {
                var m = Move(t => speed * Math.Clamp(t-1, 0, duration), 1 + duration, false, fps, delay, null,
                    edges:true, phaseMs:phase);
                peak = Math.Max(peak, m.Overshoot);
            }
            context.Note(FormattableString.Invariant($"hard stop speed={speed} maxOvershootPx={peak:F3}"));
            worst = Math.Max(worst,peak);
        }
        True(worst <= 3, "hard stop slides back more than three pixels");
    }

    public static void TestLostStopAgainstPositionOnly(TestContext context)
    {
        int failures = 0;
        foreach (int speed in new[] { 520, 720, 960, 1200 })
        {
            double worstEdge = 0, worstPos = 0, worstExcess = 0;
            foreach (int fps in Rates)
            foreach (int delay in new[] { 0, 40 })
            for (int phase = 0; phase <= 32; phase += 4)
            for (int i = -8; i < 24; i++)
            {
                // Include one- to four-tick launches. A missing early POS on a
                // longer dash can look exactly like a short dash with a lost stop.
                double duration = i < 0 ? (9 + i) / 120.0 : .150 + .004 * i;
                int lostPos = i < 0 ? Math.Abs(i) % 3 : 0;
                double sign = (i % 2 == 0) ? 1 : -1;
                double Path(double t) => sign * speed * Math.Clamp(t - 1, 0, duration);
                var pos = Move(Path, 1 + duration, false, fps, delay, null, dropMoving: lostPos, phaseMs: phase);
                var edge = Move(Path, 1 + duration, false, fps, delay, null, edges: true, dropMoving: lostPos, phaseMs: phase, loseStop: true);
                worstEdge = Math.Max(worstEdge, edge.Overshoot);
                worstPos = Math.Max(worstPos, pos.Overshoot);
                worstExcess = Math.Max(worstExcess, edge.Overshoot - pos.Overshoot);
                if (edge.Overshoot > pos.Overshoot + .00001) failures++;
            }
            context.Note(FormattableString.Invariant($"lost stop speed={speed} maxLostPx={worstEdge:F3} maxPosOnlyPx={worstPos:F3} maxPairedExcessPx={worstExcess:F3}"));
        }
        Equal(0, failures, "lost stop exceeded POS-only on the same duration, cadence and phase");
        foreach (int velocity in new[] { -1200, -520, 520, 1200 })
        {
            var sender = new HorizontalMotionEdges();
            long last = 0;
            for (int tick = 0; tick <= 8; tick++)
            {
                last = tick * Hz / 60;
                sender.Observe(last, new PositionPose(velocity * last / (double)Hz, 0, 1, "A"),
                    0, 0, out _, out _);
            }
            long resumed = last + 60 * Hz / 1000;
            var pose = new PositionPose(velocity * resumed / (double)Hz, 0, 1, "A");
            True(sender.Observe(resumed, pose, 0, 0, out _, out int moving) && moving == velocity,
                "a 60 ms sender hitch must preserve measured horizontal travel");
            True(sender.Observe(resumed + Hz / 60, pose, 0, 0, out _, out int stopped) && stopped == 0,
                "an actual stop after a sender hitch must still end the cue");
        }
    }

    public static void TestStationaryCorrectionAfterReset(TestContext context)
    {
        bool passed = true;
        foreach (int displacement in new[] { 24, 60 })
        foreach (int fps in Rates)
        {
            var h = new PositionHistory();
            int seq = 0;
            double shown = 0, maxRate = 0, minRate = double.PositiveInfinity;
            for (int f = 0; f <= 2 * fps; f++)
            {
                long now = f * Hz / fps;
                if (f == 0 || f == fps / 2 || f == fps || f == fps + fps / 4)
                    h.Add(now, f >= fps ? displacement : 0, 0, PositionHistory.Stamp(now), ++seq);
                double previous = shown;
                h.Present(now, true, f >= fps ? displacement : 0, 0, 0, null, out shown, out _, out var alpha);
                if (f >= fps && shown < displacement)
                {
                    minRate = Math.Min(minRate, (shown - previous) * fps);
                    maxRate = Math.Max(maxRate, (shown - previous) * fps);
                    True(alpha == 1, "an unobstructed correction should remain visible");
                }
            }
            context.Note(FormattableString.Invariant($"{displacement} px after POS reset fps={fps} minRate={minRate:F3} maxRate={maxRate:F3} endX={shown:F3}"));
            passed &= Math.Abs(minRate - 320) < .02 && Math.Abs(maxRate - 320) < .02 && shown == displacement;
        }
        True(passed, "the first accepted POS after the gap must get the full material correction rate");
    }

    public static void TestForwardCorrectionWhileRunning(TestContext context)
    {
        double largestFirst = 0, largestLater = 0;
        foreach (int fps in Rates)
        foreach (int offset in new[] { 20, 32 })
        {
            var history = new PositionHistory();
            int sample = 0;
            double previous = 0;
            for (int f = 0; f <= 2 * fps; f++)
            {
                long now = f * Hz / fps;
                while (sample * Hz / 30 <= now)
                {
                    long tick = sample * Hz / 30;
                    double point = 280 * sample / 30.0 + (sample >= 30 ? offset : 0);
                    history.Add(tick, point, 0, PositionHistory.Stamp(tick), ++sample);
                }
                history.Present(now, true, 0, 0, 0, null, out var x, out _, out var opacity);
                if (f >= fps)
                {
                    double extra = x - previous - 280.0 / fps;
                    if (f == fps) largestFirst = Math.Max(largestFirst, extra);
                    else largestLater = Math.Max(largestLater, extra);
                    True(opacity == 1, "an isolated forward correction must stay visible");
                }
                previous = x;
            }
        }
        context.Note(FormattableString.Invariant(
            $"running +20/+32 px correction above native travel first={largestFirst:F3} maxLater={largestLater:F3}"));
        True(largestFirst <= 8.001 && largestLater <= 12.001, "one forward correction was displayed as a lunge");
    }

    public static void TestResidualRate(TestContext context)
    {
        // Keep a steady longitudinal source velocity across a single transverse 80 px correction.
        // Compare equal wall-clock instants, independent of packet sampling and render quantization.
        foreach (int speed in new[] { 0, 400 })
        {
            double min = double.PositiveInfinity, max = 0;
            foreach (int fps in Rates)
            {
                var history = new PositionHistory();
                int slot = 0;
                for (int f = 0; f <= fps; f++)
                {
                    long now = f * Hz / fps;
                    while (slot * Hz / 30 <= now)
                    {
                        long tick = slot * Hz / 30;
                        history.Add(tick, speed * slot / 30.0, slot >= 15 ? 80 : 0, PositionHistory.Stamp(tick), ++slot);
                    }
                    // First render after the event spends precisely its elapsed frame time.
                    bool changed = f > fps / 2;
                    history.Present(now, false, speed * f / (double)fps, changed ? 80 : 0, 0, null,
                        out _, out var y, out _);
                    if (f * 6 == 4 * fps)
                    {
                        min = Math.Min(min, y);
                        max = Math.Max(max, y);
                        context.Note(FormattableString.Invariant($"correction speed={speed} fps={fps} repaidAt166ms={y:F3}"));
                    }
                }
            }
            True(max-min < .05 && min >= 50, "large confirmed correction must repay at least 50 px in 1/6 s at every cadence");
        }
    }

    public static void TestPostGapRelocation(TestContext context)
    {
        foreach (long stamp in new long[] { -1, 0 })
        {
            var h = new PositionHistory();
            h.Add(0, 0, 0, stamp, 1);
            h.Present(0, true, 0, 0, 0, null, out _, out _, out _);
            long now = Hz / 2;
            h.Present(now-1, true, 0, 0, 0, null, out _, out _, out _);
            h.Add(now, 1200, 48, stamp < 0 ? -1 : 500, 7);
            h.Present(now, true, 1200, 48, 0, null, out var x, out var y, out var a);
            context.Note(FormattableString.Invariant($"gap=500ms stamp={stamp} x={x:F3} y={y:F3} alpha={a:F3}"));
            True(x == 1200 && y == 48 && a == 0, "large post-gap relocation must place behind a reveal");
            h.Present(now + Hz / 10, true, 1200, 48, 0, null, out x, out y, out a);
            True(x == 1200 && y == 48 && a == 1, "reveal finishes at the accepted destination");
        }
    }

    public static void TestLiftReleaseAfterPinnedMotion(TestContext context)
    {
        bool passed = true;
        foreach (int fps in Rates)
        {
            var history = new PositionHistory();
            var producer = new PositionProducer();
            int send = 0, seq = 0, blinks = 0, dimFrames = 0;
            bool dim = false;
            double peak = 0;
            for (int f = 0; f <= Math.Ceiling(1.9 * fps); f++)
            {
                long now = f * Hz / fps;
                while (send * Hz / 60 <= now)
                {
                    long tick = send * Hz / 60;
                    var pose = new PositionPose(Math.Clamp((send-72)*14, 0, 168),
                        Math.Clamp((send-20)*2, 0, 48), 1, "B");
                    send++;
                    if (!producer.Offer(pose, tick, true, false)) continue;
                    producer.Finish(true, tick);
                    history.Add(tick, pose.X, pose.Y, PositionHistory.Stamp(tick), ++seq);
                }
                double phase = now * 60.0 / Hz;
                double x = Math.Clamp((phase-72)*14, 0, 168), y = Math.Clamp((phase-20)*2, 0, 48);
                history.Present(now, true, x, y, 0, null, out var shown, out _, out var opacity);
                if (phase is >= 18 and < 50 or >= 56 and < 62)
                {
                    history.SetPin(true);
                    history.Present(now, false, x, y-.2, 0, null, out shown, out _, out opacity, true);
                }
                else history.SetPin(false);
                if (phase >= 12)
                {
                    if (opacity < 1) { dimFrames++; if (!dim) blinks++; }
                    dim = opacity < 1;
                }
                if (phase >= 72) peak = Math.Max(peak, Math.Abs(shown-x));
            }
            context.Note(FormattableString.Invariant(
                $"producer lift fps={fps} blinks={blinks} dimFrames={dimFrames} unpinnedDashPeakPx={peak:F3}"));
            passed &= dimFrames == 0 && peak <= 24;
        }
        True(passed, "a held lift replayed old motion or lost the unpinned dash");
    }

    public static void TestStreamedCorrection(TestContext context)
    {
        double fastest = double.PositiveInfinity, slowest = 0;
        foreach (int fps in Rates)
        {
            var history = new PositionHistory();
            int slot = 0;
            double settled = 0;
            for (int f = 0; f <= 2 * fps; f++)
            {
                long now = f * Hz / fps;
                while (slot * Hz / 30 <= now)
                {
                    long sample = slot * Hz / 30;
                    history.Add(sample, slot * 400 / 30.0, slot >= 30 ? 80 : 0,
                        PositionHistory.Stamp(sample), slot + 1);
                    slot++;
                }
                history.Present(now, true, 0, 0, 0, null, out _, out var y, out _);
                if (f >= fps && y < 79) settled = (f + 1.0) / fps - 1;
            }
            fastest = Math.Min(fastest, settled);
            slowest = Math.Max(slowest, settled);
            context.Note(FormattableString.Invariant($"400 px/s streamed transverse correction fps={fps} settleMs={1000*settled:F3}"));
        }
        True(slowest - fastest <= 1.0/30 + .00001, "streamed correction duration differs by more than one 30 Hz draw");
    }

    public static void TestIsolatedBurstFromRest(TestContext context)
    {
        double firstMax = 0, laterMax = 0;
        foreach (int fps in Rates)
        foreach (int gap in new[] { 17, 33, 83 })
        foreach (var (ax, ay) in new[] { (20, 0), (0, 40), (48, 0), (24, 32) })
        {
            var h = new PositionHistory();
            int seq = 0;
            long arrival = Hz + gap * Hz / 1000;
            double x = 0, y = 0;
            bool received = false, first = true;
            for (int f = 0; f <= 2 * fps; f++)
            {
                long now = f * Hz / fps;
                while (seq <= 30 && seq * Hz / 30 <= now)
                {
                    long sample = seq * Hz / 30;
                    h.Add(sample, 0, 0, PositionHistory.Stamp(sample), ++seq);
                }
                if (!received && now >= arrival)
                {
                    h.Add(arrival, ax, ay, PositionHistory.Stamp(arrival), ++seq);
                    received = true;
                }
                if (seq == 32 && now >= arrival + Hz / 15)
                    h.Add(arrival + Hz / 15, ax, ay, PositionHistory.Stamp(arrival + Hz / 15), ++seq);
                double oldX = x, oldY = y;
                h.Present(now, true, received ? ax : 0, received ? ay : 0, 0, null, out x, out y, out var alpha);
                if (!received) continue;
                double step = Math.Sqrt((x-oldX)*(x-oldX) + (y-oldY)*(y-oldY));
                if (first) firstMax = Math.Max(firstMax, step);
                else laterMax = Math.Max(laterMax, step);
                first = false;
                True(alpha == 1, "an ambiguous launch is ordinary visible motion");
            }
            True(x == ax && y == ay, "an isolated correction settles at the accepted POS");
        }
        context.Note(FormattableString.Invariant($"isolated 20..48 px axial/diagonal POS first={firstMax:F3} maxLater={laterMax:F3}"));
        True(firstMax <= 6.001 && laterMax <= 12.001, "one displaced POS was granted confirmed travel");
    }

    public static void TestConfirmedTravelAfterMissedDraw(TestContext context)
    {
        var h = new PositionHistory();
        double x = 0;
        for (int frame = 0; frame <= 66; frame++)
        {
            long now = frame * Hz / 120;
            if (frame % 4 == 0) h.Add(now, frame * 7.5, 0, PositionHistory.Stamp(now), frame / 4 + 1);
            if (frame > 60 && frame < 66) continue;
            h.Present(now, false, frame * 7.5, 0, 0, null, out x, out _, out _);
        }
        context.Note(FormattableString.Invariant($"900 px/s, 50 ms missed draw, true=495 drawn={x:F3}"));
        True(Math.Abs(x-495) < .02, "an uneven frame must pass all confirmed travel");
    }

    public static void TestCorrectionAcrossSolid(TestContext context)
    {
        var h = new PositionHistory();
        Func<int,int,bool> wall = (cx,cy) => cx == 1;
        bool inside = false, landed = false;
        for (int frame = 0; frame <= 180; frame++)
        {
            long now = frame * Hz / 60;
            if (frame == 0 || frame == 30)
                h.Add(now, frame == 0 ? 12 : 84, 36, PositionHistory.Stamp(now), frame + 1);
            h.Present(now, true, frame < 30 ? 12 : 84, 36, 0, wall, out var x, out _, out var a);
            inside |= a > 0 && x >= 24 && x < 48;
            landed |= frame >= 30 && a == 0 && x == 84;
        }
        context.Note($"72 px post-gap correction across a solid: visibleInside={inside} hiddenLanding={landed}");
        True(!inside && landed, "visible correction crossed a known solid");
    }

    public static void TestLiftPinFailureAndGap(TestContext context)
    {
        int failures = 0, gapDims = 0, releaseDims = 0;
        foreach (int fps in Rates)
        {
            var history = new PositionHistory();
            double previous = 0;
            int seq = 0;
            for (int frame = 0; frame <= 4*fps; frame++)
            {
                long now = frame * Hz / fps;
                double feet = 480 - 120.0 * frame / fps;
                if (frame < fps || frame >= 2*fps)
                    history.Add(now, 0, feet+16, PositionHistory.Stamp(now), ++seq);
                history.Present(now,true,0,feet+16,0,null,out _,out var y,out var a);
                if (frame == 3*fps)
                    history.SetPin(false); // one failed postfix; normal placement resumes next frame
                else
                {
                    if (frame == 3*fps+1 && (a < 1 || Math.Abs(y-previous) > 12)) failures++;
                    if (frame <= 3*fps+1)
                    {
                        history.SetPin(true);
                        history.Present(now,false,0,feet,0,null,out _,out y,out a,true);
                    }
                    else history.SetPin(false);
                }
                if (a < 1 && frame >= fps && frame < 3*fps) gapDims++;
                if (a < 1 && frame >= 3*fps) releaseDims++;
                previous = y;
            }
        }
        context.Note($"four cadences, pinned 120 px POS gap dimFrames={gapDims}, failed pin or discontinuous release={failures}, release dimFrames={releaseDims}");
        True(gapDims == 0 && releaseDims == 0 && failures == 0, "ordinary pin handoffs and a carried gap must stay visible");
    }

    public static void TestCornerAndPlatformReveal(TestContext context)
    {
        int total = 0;
        foreach (bool platform in new[] { false, true })
        {
            int blinks = 0;
            foreach (int fps in Rates)
            for (int phase = 0; phase <= 32; phase += 2)
            {
                var producer = new PositionProducer();
                var h = new PositionHistory();
                var queue = new Queue<(long Arrival,long Stamp,int Seq,PositionPose Pose)>();
                var rand = new Random(7);
                var fall = Dive(10);
                double edge = .5 + 240.0/280;
                long lastArrival = 0;
                int seq = 0;
                for (int i=0; i<=180; i++)
                {
                    long tick = i*Hz/60;
                    double t = tick/(double)Hz;
                    double x = 280*Math.Clamp(t-.5,0,edge-.5), y = fall.Truth(1+t-edge);
                    if (platform)
                    {
                        x = -60 + 120*Math.Max(t-.5,0);
                        double s = Math.Max(0,t-1);
                        y = s >= (600+Math.Sqrt(72000))/2000 ? -72 : -600*s+1000*s*s;
                    }
                    var p = new PositionPose(x,y,1,"A");
                    if (!producer.Offer(p,tick,true,false)) continue;
                    producer.Finish(true,tick);
                    long transit = platform ? (long)((40+30*rand.NextDouble())*Hz/1000) : 0;
                    lastArrival = Math.Max(lastArrival,tick+transit);
                    queue.Enqueue((lastArrival,PositionHistory.Stamp(tick),++seq,p));
                }
                Func<int,int,bool> solid = platform ? (x,y)=>y>=0 || y==-3 && x>=-5 && x<=5 :
                    (x,y)=>x<10 && y>=0 || y>=10;
                double rawX=0,rawY=0,lastAlpha=0;
                for (int i=0; i<=3*fps; i++)
                {
                    long now = i*Hz/fps + phase*Hz/1000;
                    while (queue.TryPeek(out var p) && p.Arrival<=now)
                    {
                        queue.Dequeue();
                        rawX=p.Pose.X; rawY=p.Pose.Y;
                        h.Add(p.Arrival,rawX,rawY,p.Stamp,p.Seq);
                    }
                    h.Present(now,true,rawX,rawY-.2,-.2,solid,out _,out _,out var a);
                    if (now>Hz/2 && a<1 && lastAlpha==1) blinks++;
                    lastAlpha=a;
                }
            }
            context.Note($"terrain={(platform ? "one-way platform" : "ledge corner")} 68 runs, blinks={blinks}");
            total += blinks;
        }
        True(total==0,"normal movement triggered a hidden landing");
    }

    public static void TestMotionFrameAllocations(TestContext context)
    {
        static long Run(int frames)
        {
            var producer = new PositionProducer();
            var history = new PositionHistory();
            var velocity = new HorizontalMotionEdges();
            Func<int,int,bool> solid = (x,y) => y > 12;
            int seq = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i=0; i<frames; i++)
            {
                long now = i * Hz / 180;
                double raw = 4.5 * (i / 300 % 2 == 0 ? i % 300 : 300-i%300);
                var pose = new PositionPose(raw, 0, 1, "A");
                bool sent = producer.Offer(pose, now, true, false);
                if (sent)
                {
                    producer.Finish(true, now);
                    history.Add(now, raw, 0, PositionHistory.Stamp(now), ++seq);
                }
                if (velocity.Observe(now,pose,0,0,out var onset,out var speed,sent))
                    history.ChangeHorizontalVelocity(PositionHistory.Stamp(onset),speed,speed == 0 ? null : pose.X);
                if (i%2000==0) history.Clear();
                history.Present(now, true, raw, 0, 0, solid, out _, out _, out _);
            }
            return GC.GetAllocatedBytesForCurrentThread()-before;
        }
        Run(3000);
        long bytes=Run(120000);
        context.Note($"120000 warmed managed motion frames allocatedBytes={bytes}");
        Equal(0L, bytes, "per-frame managed allocation");
    }
}
