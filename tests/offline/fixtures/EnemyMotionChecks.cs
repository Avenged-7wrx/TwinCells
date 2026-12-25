// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Linq;
using dc.en;
using dc.en.mob;
using Type = System.Type;

// NET13-GAMEFIXF 2 to 4. How the guest's screen shows an enemy that hops, leaps or dashes. The two seats, the native motion, the link and the
// clocks come from HitImpulseChecks. The numbers in the text are those of the recordings of the second in-game check.
public static partial class PetDamageChecks
{
    static readonly int[] Lines = { 30, 80, 120, 160, 250 };
    // The largest way up in a step of the guest, and the largest way to a side.
    static double Up(double from) => Worst(Moves(trackY, from).Select(d => -d));
    static double Side(double from) => Worst(Moves(trackX, from).Select(Math.Abs));

    // How high a leap with this speed goes in StepBody.
    static double Apex(double dy) { double y = 0; while (true) { double next = y - (dy + .065) * 24; if (next <= y) return y; (y, dy) = (next, Fade(dy + .065, .9)); } }

    // ================= the hop of an enemy that is hit =================
    static void Hops()
    {
        foreach (int rtt in Lines)
        {
            // A dive or a kick throws it higher, and the sword that hits it in its fall stops it there for a moment.
            foreach (var (first, second, from, to) in new[] { (-.33, -.2, 3, 9), (-.5, -.15, 17, 22), (-.6, -.15, 19, 24), (-.64, -.31, 30, 35) })
                Case("PartnerThrowsItTwice", () =>
                {
                    // The host's strikes throw his enemy up, the second one in the air. The guest's copy only gets the poses.
                    double up = 0, end = 0, high = 0;
                    int worst = 0;
                    for (int again = from; again <= to; again++)
                    {
                        Link(rtt);
                        HostHit(5); OnHost(() => { Hit(Swing(5, null, world.Host.Hero), enemy); Bump(enemy, .1, first); });
                        Run(again);
                        OnHost(() => { Hit(Swing(5, null, world.Host.Hero), enemy); Bump(enemy, .1, second); });
                        double top = Ground;
                        for (int i = 0; i < 90 + rtt * 60 / 2000; i++) { Run(1); top = Math.Min(top, Y(enemy)); }
                        if (Up(Ground) > up) (up, worst) = (Up(Ground), again);
                        end = Math.Max(end, Math.Max(Math.Abs(Off), Math.Abs(Y(replica) - Ground)));
                        high = Math.Max(high, Ground - top);
                    }
                    Expect("PartnerThrowsItTwice", high > 18 && up < 1 && end < 1,
                        $"rtt={rtt}, thrown by {first}, again by {second} after {from} to {to} frames: the host's enemy is up to {high:0} px high, the copy goes up by at most {up:0.#} px in a step (after {worst}), end {end:0.##}");
                });
            foreach (int again in new[] { 3, 5, 7, 9 })
            {
                Case("GuestStrikesItAgain", () =>
                {
                    // His second strike finds his own copy on the ground, or low, and the host's enemy still in the air (enemy 1144: host y 3101, guest 3120 to 3081).
                    Link(rtt);
                    OnGuest(() => { GuestHits(5); Bump(replica, .2, -.31); });
                    Run(2 * again + 4);
                    OnGuest(() => { GuestHits(5); Bump(replica, .1, -.31); });
                    // The partner strikes in between, on his own PC.
                    OnHost(() => { Hit(Swing(5, null, world.Host.Hero), enemy); Bump(enemy, 0, -.31); });
                    trackY.Clear(); trackX.Clear();
                    double from = Y(replica);
                    Run(120 + rtt * 60 / 1000);
                    // His own throw moves it by 7.4 px in its first step.
                    Expect("GuestStrikesItAgain", Up(from) < 9 && Math.Abs(Off) < 1 && Y(replica) == Ground && PushCount(replica) == 0,
                        $"rtt={rtt}, {again}: at most {Up(from):0.#} px up in a step, end {Off:0.##},{Y(replica) - Y(enemy):0.##}, open pushes={PushCount(replica)}");
                });
            }
            Case("FewPosesOfTheHop", () =>
            {
                // Three of four poses are lost, at each of the four beginnings.
                double up = 0, end = 0;
                for (int first = 0; first < 4; first++)
                {
                    Link(rtt);
                    int move = first;
                    delay = line => IsMove(line) && ++move % 4 != 0 ? 1e9 : 0;
                    for (int i = 0; i < 6; i++) { OnHost(() => Bump(enemy, 0, -.45)); Run(50 + i); }
                    delay = _ => 0; Run(60);
                    up = Math.Max(up, Up(Ground)); end = Math.Max(end, Math.Abs(Y(replica) - Y(enemy)));
                }
                Expect("FewPosesOfTheHop", up < 1 && end < 1, $"rtt={rtt}: the copy goes up by at most {up:0.#} px in a step");
            });
            Case("StillCaught", () =>
            {
                // The host's enemy stands on a platform, and the copy falls through a gap that is only there for a moment.
                Link(rtt);
                bool gap = true;
                storey = (_, y) => y <= Ground + .5 && (current!.Host || !gap) ? Ground : Ground + 96;
                onHostStep = () => { if (Y(replica) > Ground + 1) gap = false; };
                Run(90);
                Expect("StillCaught", !gap && trackY.Max() is > Ground + 1 and < Ground + 16 && Y(replica) == Ground, $"rtt={rtt}: the copy is never more than {trackY.Max() - Ground:0.#} px below the host's one and stands beside it");
            });
            foreach (var (what, height, slope) in new[] { ("falls on it", 14.0, false), ("has just passed the top", 1.0, false), ("falls on it, on a slope", 14.0, true), ("has just passed the top, on a slope", 1.0, true) })
                Case("StillBroughtUp", () =>
                {
                    // The host's enemy leaps to a platform and the copy stays below.
                    double speed = -.9, high;
                    do { speed -= .001; high = slope ? Math.Floor(Apex(speed) - height) - .3 : Math.Floor(Apex(speed) / 24) * 24; } while (!(Apex(speed) - high >= height && Apex(speed) - high < height + 1));
                    Link(rtt);
                    storey = (_, y) => current!.Host && y <= Ground - high + .5 ? Ground - high : Ground;
                    OnHost(() => enemy.dy = speed);
                    int landed = -1, up = -1;
                    for (int i = 0; i < 120; i++)
                    {
                        Run(1);
                        if (landed < 0 && i > 1 && Math.Abs(Y(enemy) - Ground + high) < .01 && enemy.dy == 0) landed = i;
                        if (landed >= 0 && up < 0 && Y(replica) < Ground - 16) up = i;
                    }
                    // One way of the line, the step and the pose. The base build did not wait for the landing: it lifted the copy at the top of the leap. On a slope the
                    // second pose at rest proves the landing, and an enemy that stands sends its next one up to 12 frames later.
                    int late = up - landed, most = rtt * 60 / 2000 + (slope ? 14 : 6);
                    Expect("StillBroughtUp", landed >= 0 && up >= 0 && late <= most, $"rtt={rtt}, {high:0.#} px higher, {what}: {late} frames after the host's one has landed it is brought up");
                });
            foreach (double speed in new[] { -.4, -.6 })
                Case("BossHops", () =>
                {
                    // The partner throws a boss up. A boss that has just been bound takes the height of the pose for a moment, so that has to be over.
                    Link(rtt, type: Behemoth);
                    onFrame = Updates; Run(90); onFrame = Age;
                    trackY.Clear();
                    double top = Ground;
                    OnHost(() => enemy.dy = speed);
                    for (int i = 0; i < 120 + rtt * 60 / 2000; i++) { Run(1); top = Math.Min(top, Y(enemy)); }
                    Expect("BossHops", top < Ground - 18 && Up(Ground) < 1 && Y(replica) == Ground, $"rtt={rtt}: the host's boss is up to {Ground - top:0} px high, the copy goes up by at most {Up(Ground):0.#} px in a step");
                });
        }
    }

    // ================= a leap that blocks the strike =================
    // The leap of a Zombie: the velocity of its skill, which hardly fades in the air (recordings: 0.95, 0.92, 0.89 cells a step).
    static readonly HashSet<Mob> leaping = new(ReferenceEqualityComparer.Instance);
    static void Glides(Mob m)
    {
        if (!leaping.Contains(m)) return;
        if (Y(m) >= Ground && m.dy == 0) { leaping.Remove(m); return; }
        m.dx = m.dx / .3 * .97; // the friction of the ground is not there
    }
    static void Leaps(Mob m, int dir) { leaping.Add(m); m.dx = dir * .92; m.dy = -.4; }
    static (double Step, double Ahead, double Hang) LeapWith(int rtt, int dir, int at, bool blocks, bool strikes)
    {
        Link(rtt);
        leaping.Clear(); behind = Glides;
        foreach (var m in new[] { enemy, replica }) if (blocks) AffectsOf(m).Add(28);
        Run(10);
        trackX.Clear(); trackY.Clear();
        double from = X(replica);
        // The attack of the host arrives with its poses, and then the copy's own skill leaps.
        int way = rtt * 60 / 4000 + 2, step = 0;
        OnHost(() => Leaps(enemy, dir));
        onGuestStep = () =>
        {
            step++;
            if (step == way) { Ms("MarkClientNetworkAttackActive", replica); Leaps(replica, dir); }
            if (strikes && step == way + at) { GuestHits(20); Bump(replica, .2, 0); }
        };
        Run(50 + 4 * way);
        var ways = Moves(trackX, from).ToArray();
        Run(60 + rtt * 60 / 1000);
        int first = Array.FindIndex(ways, w => Math.Abs(w) > 12), last = Array.FindLastIndex(ways, w => Math.Abs(w) > 12);
        double hang = first < 0 ? 99 : ways[first..(last + 1)].Count(w => w * dir < 8);
        return (Worst(ways.Select(Math.Abs)), Worst(ways.Select(w => -w * dir)), hang);
    }
    static void LeapsGoOn()
    {
        foreach (int rtt in Lines)
            foreach (int dir in new[] { 1, -1 })
                Case("BlockedInTheLeap", () =>
                {
                    var alone = LeapWith(rtt, dir, 0, false, false);
                    string bad = "";
                    double step = 0, back = 0, hang = 0;
                    foreach (int at in new[] { -2, 0, 1, 2, 4, 6, 8 })
                    {
                        var got = LeapWith(rtt, dir, at, true, true);
                        (step, back, hang) = (Math.Max(step, got.Step), Math.Max(back, got.Ahead), Math.Max(hang, got.Hang));
                        // 4.8 px of a step are the player's push.
                        if (!(got.Step <= alone.Step + 12 && got.Hang <= alone.Hang + 2) || Math.Abs(Off) > 1 || Y(replica) != Ground || PushCount(replica) != 0 || enemy.life != 100_000)
                            bad += $" at {at}: step {got.Step:0} hang {got.Hang} off {Off:0.#} pushes {PushCount(replica)}";
                    }
                    Expect("BlockedInTheLeap", bad == "" && alone.Step > 15, $"rtt={rtt} dir={dir}: largest step {step:0} px (without a strike {alone.Step:0}), {hang} steps almost still ({alone.Hang}){bad}");
                });
        Case("BlockedOnTheGround", () =>
        {
            // The same push on an enemy that only stands behind its shield, as before.
            Link(80);
            foreach (var m in new[] { enemy, replica }) AffectsOf(m).Add(28);
            double from = X(replica);
            OnGuest(() => { GuestHits(20); Bump(replica, .5, 0); });
            Run(90);
            Expect("BlockedOnTheGround", X(replica) - from > 60 && Math.Abs(Off) < 1 && Worst(Moves(trackX, from).Select(d => -d)) < .5 && enemy.life == 100_000, $"pushed by {X(replica) - from:0} px, end {Off:0.##}");
        });
    }

    // ================= the dash of a bat =================
    static void Dashes()
    {
        foreach (var type in new[] { typeof(BatDasher), typeof(Harpy) })
            foreach (int rtt in Lines)
                foreach (var (angle, own) in new (double, double)[] { (Math.PI, 0), (-.3, Math.PI), (2.9, -.2), (.1, .1) })
                    Case("Dash", () =>
                    {
                        // The host's bat has aimed at the end of its wind-up. The copy has missed that part and still has the angle of its last dash, or none
                        // (enemy 891: +0.90 against -0.90, and two jumps of 104 and 110 px).
                        (double Step, double Behind) Fly(double mine)
                        {
                            Link(rtt, flyer: true, type: type);
                            Fields<double>.Set(enemy, angle, "chargeAng"); Fields<double>.Set(replica, mine, "chargeAng");
                            ofItsClass = m =>
                            {
                                if (!Fields<bool>.Get(m, "charging")) return;
                                double a = Fields<double>.Get(m, "chargeAng");
                                (m.dx, m.dy) = (Math.Cos(a) * .9, Math.Sin(a) * .9);
                            };
                            Run(10);
                            trackX.Clear(); trackY.Clear();
                            double x = X(replica), y = Y(replica), sum = 0;
                            int way = rtt * 60 / 2000 + 2, frames = 0;
                            for (int i = 0; i < 60 + way; i++)
                            {
                                if (i is 0 or 22) { bool on = i == 0; OnHost(() => { Fields<bool>.Set(enemy, on, "charging"); if (!on) enemy.dx = enemy.dy = 0; }); }
                                if (i == way) { Use(world.Client); Ms("MarkClientNetworkAttackActive", replica); }
                                if (i == way || i == way + 22) { bool on = i == way; OnGuest(() => { Fields<bool>.Set(replica, on, "charging"); if (!on) replica.dx = replica.dy = 0; }); }
                                Run(1);
                                if (i >= way && i < way + 26) { sum += Math.Sqrt(Off * Off + Math.Pow(Y(replica) - Y(enemy), 2)); frames++; }
                            }
                            Run(30);
                            double step = Worst(Moves(trackX, x).Zip(Moves(trackY, y)).Select(s => Math.Sqrt(s.First * s.First + s.Second * s.Second)));
                            return (step, sum / frames);
                        }
                        var right = Fly(angle); var got = Fly(own);
                        Expect("Dash", got.Step <= right.Step + 14 && got.Behind <= right.Behind + 14 && Math.Abs(Off) < 1.5,
                            $"{type.Name} rtt={rtt}, the host's angle {angle:0.0}, the copy's {own:0.0}: largest step {got.Step:0} px, {got.Behind:0} px from the host's one in the mean (with the right angle {right.Step:0} and {right.Behind:0}), end {Off:0.##}");
                    });
    }

    public static int EnemyMotionTests()
    {
        Install();
        InstallOwnership();
        InstallVerdicts();
        InstallImpulse();
        InstallGuestEnemies();
        InstallControl();
        InstallPlaces();
        FieldsOn(typeof(BatDasher), "chargeAng charging");
        FieldsOn(typeof(Harpy), "chargeAng charging");
        popNumber = PopNumber;
        Hops();
        LeapsGoOn();
        Dashes();
        Console.WriteLine($"EnemyMotion cases={passed + failed} failures={failed}");
        return failed;
    }
}