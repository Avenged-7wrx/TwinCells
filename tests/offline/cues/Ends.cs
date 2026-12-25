// What the host's brain counts or ends: the dashes and the ring of swords of the Time Keeper, and Kleio's spin.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;

public static partial class BossCueChecks
{
    const int Ring = 1761607680, Dashes = 3;

    static TimeKeeper Keeper(int level) => Enemy<TimeKeeper>("en.mob.boss.TimeKeeper.initSkills", level);
    static bool Flag(Mob mob, string field) => Vm.Of(mob).GetValueOrDefault(field) is true;
    static List<(double At, string Cue)> Sent(double from) => wire.Select(w => (w.At - from, w.Cue)).ToList();

    // Her dash ends in #7468 where the jump is over. #7452 then takes one off the count and begins the next one until it is 0.
    static void Dash()
    {
        List<(double At, string Cue)> cues = null!;
        Row("Time Keeper: three dashes of the host", () =>
        {
            Seat(NetRole.Host);
            var keeper = Keeper(2);
            Vm.Of(keeper)["nDashAttk"] = Dashes;
            double from = frame - 1;
            Vm.Run(7451, 0, int.MaxValue, keeper);
            Pass(900);
            Require(Times("dash") == Dashes && !Flag(keeper, "isDashing"), $"the host dashed {Times("dash")} times");
            cues = Sent(from);
            Require(string.Join(' ', cues.Select(c => c.Cue)) == string.Join(' ', Enumerable.Repeat("@oldprep:dash @oldexec:dash", Dashes)), "sent " + string.Join(' ', cues));
        });
        if (cues == null) return;
        void Guest(string name, IEnumerable<(double, string)> arriving, int shown, double trip, int rounds = 1) => Row("Time Keeper: " + name, () =>
        {
            Seat(NetRole.Client);
            var keeper = Keeper(2);
            Pass(4);
            for (int i = 0; i < rounds; i++) Deliver(keeper, arriving, trip, 1500);
            Require(Times("dash") == shown * rounds, $"{shown * rounds} dashes came, {Times("dash")} ran here");
            Require(!Flag(keeper, "isDashing") && Charged(keeper) == null, "she still dashes");
            Require(Locked(keeper) && thoughts.GetValueOrDefault(keeper) == 0, $"her brain was free for {thoughts.GetValueOrDefault(keeper)} steps");
        });
        foreach (double trip in new[] { 30d, 86, 250 }) Guest($"three dashes end here as well, {trip} ms", cues, Dashes, trip);
        Guest("two rounds of dashes", cues, Dashes, 86, 2);
        Guest("the first dash is lost", cues.Skip(2), Dashes - 1, 86);
        Guest("the last dash is lost", cues.Take(4), Dashes - 1, 86);
        Guest("each @oldexec comes first", cues.Chunk(2).SelectMany(p => new[] { (p[0].At, p[1].Cue), (p[0].At + 1, p[0].Cue) }), Dashes, 86);
    }

    static void Swords()
    {
        List<(double At, string Cue)> cues = null!;
        Row("Time Keeper: the host's ring of swords begins and ends", () =>
        {
            Seat(NetRole.Host);
            var keeper = Keeper(1);
            Vm.Of(keeper)["bossLevel"] = 2; // her level is raised before #7454 begins the ring
            double from = frame - 1;
            Vm.Run(7454, 0, int.MaxValue, keeper);
            Pass(1200);
            Require(Times("levelUpRadius") == 1 && !Holds(keeper, Ring), "the ring of the host does not end");
            cues = Sent(from);
            Require(string.Join(' ', cues.Select(c => c.Cue)) == "@oldprep:levelUpRadius @oldexec:levelUpRadius", "sent " + string.Join(' ', cues));
        });
        if (cues == null) return;
        void Guest(string name, IEnumerable<(double, string)> arriving, double trip, int level = 1, int shown = 1) => Row("Time Keeper: " + name, () =>
        {
            Seat(NetRole.Client);
            var keeper = Keeper(level);
            Pass(4);
            bool ring = false;
            Deliver(keeper, arriving, trip, 1200, each: () => ring |= Holds(keeper, Ring));
            Require(ring == shown > 0 && Times("levelUpRadius") == shown, $"the ring was shown {Times("levelUpRadius")} times");
            Require(!Holds(keeper, Ring), "the ring of swords never ends");
            Require(shown == 0 || Convert.ToInt32(Vm.Of(keeper)["bossLevel"]) == 2, $"her level is {Vm.Of(keeper)["bossLevel"]}");
            Require(Locked(keeper) && thoughts.GetValueOrDefault(keeper) == 0, $"her brain was free for {thoughts.GetValueOrDefault(keeper)} steps");
        });
        foreach (double trip in new[] { 30d, 86, 250 }) Guest($"the ring ends where the level has not come yet, {trip} ms", cues, trip);
        Guest("the ring ends where the level came first", cues, 86, level: 2);
        Guest("the ring ends, @oldexec comes first", new[] { (cues[0].At, cues[1].Cue), (cues[0].At + 2, cues[0].Cue) }, 86);
        Guest("the ring ends, @oldexec is lost", cues.Take(1), 86);
        Guest("no ring, @oldprep is lost", cues.Skip(1), 86, shown: 0);
    }

    static void Pose(Mob mob, string clip, int life = 1000)
    {
        var state = typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization).GetNestedType("ClientMobState", Any)!;
        ((IDictionary)Static("clientMobTargets"))[mob] = Activator.CreateInstance(state, Any, null,
            new object[] { 492d, 264d, 1, life, 1000, clip + "~0~1", "", frame, 0d, 0d, frame, false, false }, null);
    }

    // Only the host's brain (#7198) begins a dash phase and looks for the wall. A copy without them never lands (#7210).
    static void Spin()
    {
        List<(double At, string Cue)> cues = null!;
        var kleio = new Attack("Kleio, dashAtk", () => Enemy<AmazonBrutal>("en.mob.AmazonBrutal.initSkills"), "dashAtk", 4959,
            mob =>
            {
                Vm.Of(mob)["dashPhase"] = true;
                var wall = Fill(mob, "targetWallPos");
                Vm.Of(wall)["x"] = 30d; Vm.Of(wall)["y"] = 10d;
            }, () => Times("dashAtk"), "@oldprep:dashAtk @oldcc:dashAtk");
        Row("Kleio: the host's dash sends its cues", () => cues = FromHost(kleio));
        if (cues == null) return;
        double blow = cues[^1].At;
        void Guest(string name, IEnumerable<(double, string)> arriving, double trip, bool spins = true, bool wall = false) => Row("Kleio: " + name, () =>
        {
            var mob = BossCueChecks.Guest(kleio);
            Pose(mob, "idle");
            double from = frame + trip / 2 * .06 + 5; // a pose comes up to five frames behind the event
            int spun = 0;
            bool ended = false;
            Deliver(mob, arriving, trip, 700, wall ? kleio.Brain : null, () =>
            {
                double host = frame - from;
                if (wall && host >= blow + 40) Vm.Of(mob)["cx"] = 30; // there
                Pose(mob, host < cues[0].At ? "idle" : host < blow ? "wallJump" : host < blow + 40 ? "spinAtk" : "idle");
                if (Flag(mob, "spinning")) spun++;
                ended |= host > blow + 44 && !Flag(mob, "spinning");
            });
            Require(spins ? spun >= 36 : spun == 0, $"she spun for {spun} frames");
            Require(ended && !Flag(mob, "spinning"), "she spins for good and hurts whom she touches");
        });
        foreach (double trip in new[] { 30d, 86, 250 })
        {
            Guest($"her spin ends with the host's, {trip} ms", cues, trip);
            Guest($"she lands by herself where she knows her wall, {trip} ms", cues, trip, wall: true);
        }
        Guest("the wind-up is lost", cues.Skip(1), 86);
        Guest("the blow is lost, and her own charge ends in it", cues.Take(1), 86);
    }
}
