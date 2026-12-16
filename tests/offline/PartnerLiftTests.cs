using System;
using System.Collections.Generic;
using System.Diagnostics;
using TwinCells.Presence;

namespace TwinCells.Tests.Offline;

public static class PartnerLiftTests
{
    private static readonly long Hz = Stopwatch.Frequency;
    private static long Ticks(double seconds) => (long)Math.Round(seconds * Hz);

    private enum Kind { Position, RideOn, RideOff }
    private readonly record struct Message(Kind Kind, long Arrival, double X = 0, double Y = 0, long Stamp = 0, long Seq = 0);
    private readonly record struct Scenario(string Name, double Speed, double Hop, bool FailPin, double From, double To);

    // The host lift stops at 2.6 s. The client's lift is 50 ms behind and all messages take 40 ms.
    private static double HostFeet(double seconds) => 480 - 120 * Math.Clamp(seconds - 1, 0, 1.6);

    private static List<Message> Send(Scenario scenario, double start)
    {
        var producer = new PositionProducer();
        var messages = new List<Message>();
        bool riding = false;
        double lastRide = -1;
        long sequence = 0;
        for (int frame = 0; frame <= 360; frame++)
        {
            long now = frame * Hz / 60;
            long arrival = now + Ticks(.040);
            double time = now / (double)Hz;
            double x = 100 + scenario.Speed * Math.Max(0, time - start);
            double jump = Math.Clamp((time - start) / .4, 0, 1);
            double arc = 4 * scenario.Hop * jump * (1 - jump);
            bool rising = scenario.Hop > 0 && time >= start && time < start + .2;
            bool on = time >= .3 && x < 148 && !rising && arc <= .5;
            if (on && (!riding || time - lastRide >= .1))
            {
                messages.Add(new(Kind.RideOn, arrival));
                lastRide = time;
            }
            if (!on && riding) messages.Add(new(Kind.RideOff, arrival));
            riding = on;
            var pose = new PositionPose(x, HostFeet(time - .05) - arc, 1, "A");
            if (!producer.Offer(pose, now, true, false)) continue;
            producer.Finish(true, now);
            messages.Add(new(Kind.Position, arrival, pose.X, pose.Y,
                PositionHistory.Stamp(producer.TimeSinceStart(now)), ++sequence));
        }
        return messages;
    }

    private static int CountBlinks(List<Message> messages, int fps, double phase, double margin,
        bool heroFirst, bool failPin, double start)
    {
        var history = new PositionHistory();
        var rideQueue = new Queue<Message>();
        int next = 0, blinks = 0;
        bool ride = false, presenting = false, first = true, injected = false;
        long rideAt = 0, lastMoving = 0;
        double rawX = 0, rawY = 0, previousAlpha = 1;
        void Release()
        {
            if (presenting) history.SetPin(false);
            presenting = false;
        }
        void HeroUpdate()
        {
            while (rideQueue.TryDequeue(out var message))
            {
                ride = message.Kind == Kind.RideOn;
                if (ride) rideAt = message.Arrival;
                else Release();
            }
        }
        for (int frame = 0; frame <= 5.5 * fps; frame++)
        {
            long now = frame * Hz / fps + Ticks(phase / 1000);
            double time = now / (double)Hz;
            if (heroFirst) HeroUpdate();
            while (next < messages.Count && messages[next].Arrival <= now)
            {
                var message = messages[next++];
                if (message.Kind != Kind.Position) { rideQueue.Enqueue(message); continue; }
                rawX = message.X;
                rawY = message.Y;
                history.Add(message.Arrival, rawX, rawY, message.Stamp, message.Seq);
            }
            if (next == 0) continue;
            if (first) history.Reveal();
            first = false;
            history.Present(now, true, rawX, rawY - .2, -.2, null, out _, out _, out var alpha);
            if (!ride || now - rideAt > Ticks(1.5)) Release();
            else
            {
                if (!presenting) { presenting = true; lastMoving = 0; }
                double feet = HostFeet(time);
                bool moving = time > 1 && time <= 2.6 + 1e-9;
                if (moving) lastMoving = now;
                bool settled = Math.Abs(rawY - feet) <= 2;
                bool pin = rawX < 148 + margin &&
                    (moving || lastMoving > 0 && now - lastMoving <= Ticks(settled ? .6 : 1.5));
                if (pin && failPin && !injected && time >= start) { pin = false; injected = true; }
                history.SetPin(pin);
                if (pin) history.Present(now, false, rawX, feet - .2, 0, null,
                    out _, out _, out alpha, owned: true);
            }
            if (!heroFirst) HeroUpdate();
            if (time > .2 && previousAlpha >= 1 && alpha < 1) blinks++;
            previousAlpha = alpha;
        }
        TestContext.True(!failPin || injected, "failed pin was never injected");
        return blinks;
    }

    public static void TestLiftDeparturesInHeroUpdateOrder(TestContext context)
    {
        var scenarios = new Scenario[] {
            new("walk 280 during hold", 280, 0, false, 2.70, 3.00),
            new("walk 200 during hold", 200, 0, false, 2.70, 2.95),
            new("walk after hold", 280, 0, false, 3.30, 3.60),
            new("40 px jump in place", 0, 40, false, 2.70, 3.10),
            new("80 px jump in place", 0, 80, false, 2.70, 3.10),
            new("jump after hold", 0, 80, false, 3.30, 3.60),
            new("hop on moving lift", 0, 40, false, 1.20, 2.00),
            new("one failed pin", 0, 0, true, 1.20, 2.00),
            new("jump off during unsettled window", 280, 80, false, 3.30, 3.60),
            new("standing ride", 0, 0, false, 0, 0),
        };
        int total = 0;
        foreach (var scenario in scenarios)
        {
            int starts = 0, blinks = 0;
            for (double start = scenario.From; start <= scenario.To + 1e-9; start += 1.0 / 60)
            {
                var messages = Send(scenario, start);
                foreach (bool heroFirst in new[] { true, false })
                foreach (double margin in new[] { 8.4, -3.6 })
                foreach (int fps in new[] { 30, 60, 144, 240 })
                foreach (double phase in new[] { 0.0, 3.0, 7.0, 11.0 })
                {
                    blinks += CountBlinks(messages, fps, phase, margin, heroFirst, scenario.FailPin, start);
                    starts++;
                }
            }
            context.Note($"{scenario.Name}: starts={starts} blinks={blinks}");
            total += blinks;
        }
        TestContext.True(total == 0, "ordinary lift handoffs restarted the reveal");
    }

    public static void TestMovingLiftRepin(TestContext context)
    {
        bool passed = true;
        foreach (int speed in new[] { -240, -120, 120, 240 })
        foreach (int fps in new[] { 30, 60, 144, 240 })
        foreach (bool failedFrame in new[] { false, true })
        {
            var h = new PositionHistory();
            int repin = failedFrame ? fps + 1 : fps * 3 / 2;
            double last = 0, maxExcess = 0, engageStep = 0;
            for (int f = 0; f <= 2 * fps; f++)
            {
                long now = f * Hz / fps;
                double foot = 480 + speed * f / (double)fps;
                double raw = foot - speed * .14;
                h.Add(now, 100, raw, PositionHistory.Stamp(now), f + 1);
                h.Present(now, true, 100, raw - .2, -.2, null, out _, out double y, out double alpha);
                bool pinned = f < fps || f >= repin;
                h.SetPin(pinned);
                if (pinned)
                    h.Present(now, false, 100, foot - .2, 0, null, out _, out y, out alpha, owned: true);
                if (f >= repin)
                {
                    double step = Math.Abs(y - last);
                    if (f == repin) engageStep = step;
                    maxExcess = Math.Max(maxExcess, step - Math.Abs(speed) / (double)fps);
                    passed &= alpha == 1;
                    if (f >= repin + fps / 3) passed &= Math.Abs(y - (foot - .2)) < .00001;
                }
                last = y;
            }
            context.Note(FormattableString.Invariant($"moving lift speed={speed} fps={fps} failedFrame={failedFrame} engageStepPx={engageStep:F3} maxExcessPx={maxExcess:F3}"));
            passed &= maxExcess <= 320.0 / fps + .001;
            if (failedFrame) passed &= engageStep <= Math.Abs(speed) / (double)fps + .001;
        }
        TestContext.True(passed, "re-pin exceeded lift travel plus bounded repayment, blinked or did not settle");
    }
}
