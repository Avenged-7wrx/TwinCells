// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using dc.en;
using dc.tool.skill;
using Entity = dc.Entity;
using Level = dc.pr.Level;
using Type = System.Type;

// NET13-GAMEFIXE. Where the host's enemy stands on the guest's screen. The two seats, the native motion, the link and the clocks come from
// HitImpulseChecks. This file adds floors above each other, and the second wrapper that HaxeProxy can hand out for an enemy.
public static partial class PetDamageChecks
{
    // ================= two floors =================
    // In every step of the guest: how far his copy is from the nearest of the floors. The landing of a placed enemy is 18 px high.
    static double Astray(IEnumerable<double> ys, params double[] floors) => Worst(ys.Select(y => floors.Where(f => f >= y - .5).Select(f => f - y).DefaultIfEmpty(1000).Min()));
    static int Arrives(double x, double y) => Enumerable.Range(0, trackY.Count).FirstOrDefault(i => Enumerable.Range(i, trackY.Count - i).All(k => Math.Abs(trackY[k] - y) < 1 && Math.Abs(trackX[k] - x) < 1), -1);
    static long Warps() => (long)FieldOf(Ms("GetMobDrawCounters")!.GetType(), "Warps").GetValue(Ms("GetMobDrawCounters"))!;

    // The guest's line g=SNAP since the last look.
    static Dictionary<string, string> Snaps()
    {
        var lines = new List<string>();
        Use(world.Client);
        TwinCells.Diagnostics.PerfCounters.TryFlush(lines.Add, "Client", flush += 10 * System.Diagnostics.Stopwatch.Frequency);
        return lines.Where(l => l.Contains(" g=SNAP ")).SelectMany(l => l.Split(' ')).Where(w => w.Contains('=')).Select(w => w.Split('=')).GroupBy(w => w[0]).ToDictionary(g => g.Key, g => g.Last()[1]);
    }

    // The cells of a room, with a platform that holds from above in each of these rows. They begin in this column.
    static void Platforms(Level level, params int[] rows) => PlatformsFrom(level, 0, rows);
    static void PlatformsFrom(Level level, int column, params int[] rows)
    {
        const int Wide = 64, High = 32;
        var cells = Blank<dc.hl.types.ArrayBytes_Int>();
        cells.bytes = System.Runtime.InteropServices.Marshal.AllocHGlobal(Wide * High * 4); Fields<int>.Set(cells, Wide * High, "length");
        for (int i = 0; i < Wide * High; i++) System.Runtime.InteropServices.Marshal.WriteInt32(cells.bytes, i * 4, i % Wide >= column && rows.Contains(i / Wide) ? 512 : 0);
        level.map.collisions = cells; level.map.wid = Wide; level.map.hei = High;
    }

    static void Floors()
    {
        const double Low = Ground + 144;
        foreach (int rtt in new[] { 30, 120, 250 })
            foreach (var (dx, dy) in new (double, double)[] { (-17, 144), (-165, 144), (5, 192), (71, 48), (49, 216), (0, 360), (-77, -144), (-10, -288), (70, -72) })
                Case("Warp", () =>
                {
                    // Runner.teleportTo #20824 and Mob.aggressiveTeleportAi #1115 put the enemy on another platform within one step. It has no velocity and the
                    // same clip as before, "idle". The places are those of the recordings of the test build.
                    Link(rtt);
                    double top = Math.Min(Ground, Ground + dy), bottom = Math.Max(Ground, Ground + dy);
                    storey = (_, y) => y <= top + .5 ? top : bottom;
                    if (dy < 0) foreach (var m in new[] { enemy, replica }) Place(m, X(m), Ground);
                    Run(20);
                    trackX.Clear(); trackY.Clear(); Snaps();
                    OnHost(() => Place(enemy, X(enemy) + dx, Ground + dy));
                    Run(rtt * 60 / 2000 + 90);
                    int there = Arrives(X(enemy), Y(enemy));
                    double astray = Astray(trackY, top, bottom), way = Math.Sqrt(dx * dx + dy * dy);
                    int jumps = Moves(trackX, trackX[0]).Zip(Moves(trackY, trackY[0])).Count(s => Math.Sqrt(s.First * s.First + s.Second * s.Second) > 24);
                    Expect("Warp", there >= 0 && there <= rtt * 30 / 2000 + 10 && astray <= 18.1 && jumps == 1 && Y(enemy) == Ground + dy,
                        $"rtt={rtt} by {dx:0},{dy:0}: the copy is there after {there} steps ({Off:0.##},{Y(replica) - Y(enemy):0.##} off at the end), at most {astray:0.#} px above a floor, {jumps} jump of {way:0} px");
                });
        foreach (int rtt in new[] { 30, 120, 250 })
        {
            foreach (var (dx, up, hops) in new (double, double, bool)[] { (160, 120, false), (-160, 120, false), (170, 96, false), (150, 96, true) })
                Case("WarpUpUnseen", () =>
                {
                    // MOBFIX. It goes up to a platform beside it and walks on there. The guest never sees the pose in which it stood there first: a newer one has
                    // overtaken it. It is too far beside the copy for the recovery from below, and no correction works across floors.
                    Link(rtt);
                    double high = Ground - up;
                    storey = (_, y) => y <= high + .5 ? high : Ground;
                    Run(20);
                    trackX.Clear(); trackY.Clear(); Snaps();
                    bool stalls = false, top = false; double hop = 0, first = X(enemy) + dx;
                    delay = line => X(enemy) == first && Y(enemy) == high && hop == 0 ? 1e9 : stalls ? 400 : 0;
                    // One hops on the platform. The link stalls when it is at the top, where it has no speed.
                    OnHost(() => { Place(enemy, first, high); OnHost(() => { if (hops) enemy.dy = -.63; else hostWalk = Math.Sign(dx) * .04; }); });
                    for (int i = 0; i < (hops ? 48 : 24); i++)
                    {
                        Run(1);
                        hop = Math.Max(hop, high - Y(enemy));
                        stalls |= top;
                        top |= hop > 0 && enemy.dy == 0 && Y(enemy) < high;
                    }
                    hostWalk = 0; stalls = false;
                    Run(rtt * 60 / 2000 + (hops ? 120 : 60));
                    int there = trackY.FindIndex(y => y <= high + 1), jumps = Moves(trackY, Ground).Count(d => Math.Abs(d) > 24);
                    var counters = Snaps();
                    Expect("WarpUpUnseen", there >= 0 && (hops || there <= rtt * 30 / 2000 + 16) && (!hops || hop > 24) && jumps == 1 && Astray(trackY, high, Ground) <= 18.1 && Math.Abs(Off) < 1 && Y(replica) == Y(enemy) && Count(counters, "floor down") == "floor=1 down=0",
                        $"rtt={rtt} by {dx:0},{-up:0}{(hops ? $" and a hop of {hop:0} px" : "")}: the copy is up there after {there} steps ({Off:0.##},{Y(replica) - Y(enemy):0.##} off at the end), {jumps} jump, at most {Astray(trackY, high, Ground):0.#} px above a floor, {Count(counters, "floor down")}");
                });
            foreach (var (type, fall, aside) in new (Type?, double, double)[] { (null, 48, 0), (null, 144, 0), (null, 288, 0), (null, 288, 100), (Behemoth, 144, 0), (Behemoth, 288, 0) })
                Case("FallsAsWell", () =>
                {
                    // MOBFIX. The ground gives way under it on both PCs. The poses of the fall are lost, and the next one shows the host's enemy at rest below.
                    // The copy has just begun to fall, and nobody puts it there before it lands. The host's one can have been thrown aside in its fall. The copy
                    // walks there on the ground, not at the height of its platform, where a wall can be.
                    Link(rtt, type: type);
                    double floor = Ground + fall; bool open = false, openHere = false;
                    Platforms(world.Client.Level, (int)floor / 24);
                    storey = (_, y) => y <= Ground + .5 && !(current!.Host ? open : openHere) ? Ground : floor;
                    if (type != null) { onFrame = Updates; Run(90); onFrame = Age; } else Run(10);
                    trackX.Clear(); trackY.Clear(); Snaps();
                    Use(world.Client); long before = Warps();
                    delay = line => !open ? 0 : Y(enemy) != floor ? 1e9 : 100;
                    double from = X(enemy);
                    OnHost(() => { open = true; hostWalk = aside != 0 ? .3 : 0; onHostStep = () => { if (X(enemy) >= from + aside) hostWalk = 0; }; });
                    for (int i = 0; i < 100 && Y(enemy) != floor; i++) Run(1);
                    Run(rtt * 60 / 2000 + 1);
                    openHere = true; // the pose of the landing comes a few steps later
                    Run(120);
                    double high = trackX.Zip(trackY).Where(p => p.Second < floor - 48).Select(p => Math.Abs(p.First - from)).DefaultIfEmpty(0).Max();
                    var fallen = Moves(trackY, Ground).ToArray();
                    int first = Array.FindIndex(fallen, d => d > .5), last = Array.FindLastIndex(fallen, d => d > .5);
                    var counters = Snaps();
                    Use(world.Client);
                    // Gravity ends at .65 cells in a step.
                    Expect("FallsAsWell", Y(enemy) == floor && Y(replica) == floor && Math.Abs(Off) < 1 && Worst(fallen) < 15.7 && fallen.All(d => d > -.5) && last - first >= 6 && high < 24 && Math.Abs(X(enemy) - from - aside) < 8 && Warps() == before && Count(counters, "floor down") == "floor=0 down=0",
                        $"rtt={rtt} {(type == null ? "an enemy" : "a boss")}, {fall:0} px{(aside != 0 ? $" and {X(enemy) - from:0} px aside" : "")}: the copy goes {high:0.#} px aside in the air, falls for {last - first + 1} steps, at most {Worst(fallen):0.#} px in one, {-fallen.Min():0.#} px back, warps={Warps() - before} {Count(counters, "floor down")}, end {Off:0.##},{Y(replica) - Y(enemy):0.##}");
                });
            Case("AmbushDrops", () =>
            {
                // MOBFIX. A pair of Fugitives hangs under the ceiling without gravity (#20191). The host's hero walks below it, and it drops (#20201). The guest
                // looks on from the side.
                Link(rtt, type: typeof(dc.en.mob.Fugitive));
                double ceiling = Ground - 144;
                foreach (var m in new[] { enemy, replica })
                {
                    m.hasGravity = false; m.dy = 0; Place(m, X(enemy), ceiling);
                    Run(rtt * 60 / 2000 + 30); // no pose of another place is on its way any more
                }
                bool hangs = !replica.hasGravity && Math.Abs(Y(replica) - ceiling) < 1;
                trackX.Clear(); trackY.Clear();
                OnHost(() => enemy.hasGravity = true);
                Run(rtt * 60 / 2000 + 90);
                Expect("AmbushDrops", hangs && replica.hasGravity && Y(replica) == Ground && Math.Abs(Off) < 1 && Worst(Moves(trackY, ceiling)) < 20 && Worst(Moves(trackY, ceiling).Select(d => -d)) < 7,
                    $"rtt={rtt}: it hung there={hangs}, and it stands on the ground {Y(replica) - Y(enemy):0.##} px off, with gravity={replica.hasGravity}, at most {Worst(Moves(trackY, ceiling)):0.#} px down and {Worst(Moves(trackY, ceiling).Select(d => -d)):0.#} px up in a step");
            });
            foreach (var (type, aside, down, what) in new (Type?, double, double, string)[] { (null, -155, 144, "too far"), (null, -40, 144, "a floor between"), (null, 100, 96, "a pit"), (Behemoth, 100, 144, "a boss") })
                Case("FallsElsewhere", () =>
                {
                    // The copy falls, but not to the place of the host's enemy, which has gone down to another platform in that moment: too far beside it, a floor
                    // lies between, or the platform ends before the copy's column. It is put there at once, as one that stands. So is a boss that is so far
                    // beside its host's one that it would jump sideways in the air.
                    Link(rtt, type: type);
                    bool openHere = false;
                    double low = Ground + down, edge = Math.Floor((X(enemy) + 60) / 24) * 24, between = what == "a floor between" ? Ground + 48 : low;
                    if (what == "a pit") PlatformsFrom(world.Client.Level, (int)edge / 24, (int)low / 24);
                    else Platforms(world.Client.Level, (int)between / 24, (int)low / 24);
                    double Below(double x, double y) => y <= between + .5 && what == "a floor between" ? between : what != "a pit" || x >= edge && y <= low + .5 ? low : Ground + 288;
                    storey = (x, y) => y <= Ground + .5 && (current!.Host || !openHere) ? Ground : current!.Host ? low : Below(x, y);
                    if (type != null) { onFrame = Updates; Run(90); onFrame = Age; } else Run(20);
                    trackX.Clear(); trackY.Clear();
                    OnHost(() => Place(enemy, X(enemy) + aside, low));
                    Run(rtt * 60 / 2000 - 2);
                    openHere = true;
                    Run(90);
                    int there = Arrives(X(enemy), Y(enemy));
                    Expect("FallsElsewhere", there >= 0 && there <= rtt * 30 / 2000 + 10, $"rtt={rtt} by {aside:0},{down:0}, {what}: the copy is there after {there} steps ({Off:0.##},{Y(replica) - Y(enemy):0.##} off)");
                });
        }
        foreach (int rtt in new[] { 30, 120 })
        {
            foreach (double floor in new[] { Low, Ground + 288 })
                Case("RowsOfTheFallLost", () =>
                {
                    // The host's enemy walks off a ledge. No pose of the fall arrives, only the keyframe behind it.
                    Link(rtt);
                    double edge = X(enemy) + 40;
                    storey = (x, y) => y <= Ground + .5 && (!current!.Host || x < edge) ? Ground : floor;
                    Run(10);
                    hostWalk = .3;
                    delay = line => IsMove(line) ? 1e9 : 0;
                    onHostStep = () => { if (Y(enemy) > Ground + 1) hostWalk = 0; };
                    int fallen = 0;
                    for (; fallen < 200 && Y(enemy) != floor; fallen++) { delay = line => IsMove(line) || Y(enemy) != floor ? 1e9 : 0; Run(1); }
                    delay = _ => 0;
                    trackX.Clear(); trackY.Clear();
                    Run(rtt * 60 / 2000 + 90);
                    int there = Arrives(X(enemy), Y(enemy));
                    Expect("RowsOfTheFallLost", Y(enemy) == floor && there >= 0 && there <= rtt * 30 / 2000 + 20 && Astray(trackY, Ground, floor) <= 18.1,
                        $"rtt={rtt}, {floor - Ground:0} px: the host's one has landed after {fallen} frames, the copy is beside it {there} steps later ({Off:0.##},{Y(replica) - Y(enemy):0.##} off)");
                });
            // From nine cells on every row of the host's enemy is a jump of its own (ShouldTreatMobMoveAsTeleport), and the copy goes there sideways only.
            foreach (var (type, floor) in new (Type?, double)[] { (null, Low), (null, Ground + 288), (Behemoth, Low) })
                Case("HeldByALedge", () =>
                {
                    // The host's enemy walks over the edge and stops on the floor below. The copy is some pixels behind and still stands on the ledge.
                    Link(rtt, type: type);
                    double edge = X(enemy) + 60;
                    storey = (x, y) => y <= Ground + .5 && x < edge + (current!.Host ? 0 : 200) ? Ground : floor;
                    // A boss that has just been bound may move by itself for a moment, and then it takes the height of the pose.
                    if (type != null) { onFrame = Updates; Run(90); onFrame = Age; }
                    hostWalk = .3;
                    onHostStep = () => { if (Y(enemy) > Ground + 1) hostWalk = 0; };
                    int fallen = 0;
                    for (; fallen < 200 && Y(enemy) != floor; fallen++) Run(1);
                    trackX.Clear(); trackY.Clear(); Snaps();
                    Run(rtt * 60 / 2000 + 90);
                    int there = Arrives(X(enemy), Y(enemy));
                    var counters = Snaps();
                    Expect("HeldByALedge", Y(enemy) == floor && there >= 0 && there <= rtt * 30 / 2000 + 16 && Astray(trackY, Ground, floor) <= 18.1 && Count(counters, "down") == "down=1",
                        $"rtt={rtt} {(type == null ? "an enemy" : "a boss")}, {floor - Ground:0} px: the copy is beside the host's one {there} steps after it has landed ({Off:0.##},{Y(replica) - Y(enemy):0.##} off), {Count(counters, "down")}");
                });
            foreach (var (way, late) in new[] { (0, false), (.5, false), (0, true) })
                Case("BossLeapIsItsOwn", () =>
                {
                    // An attack of the boss is a leap: on the spot, and off the ledge to the floor below. The copy leaps with it, or its own skill leaps when the
                    // host's boss stands again. Nobody puts it down.
                    Link(rtt, type: Behemoth);
                    double edge = X(enemy) + 60;
                    storey = (x, y) => y <= Ground + .5 && x < edge ? Ground : Low;
                    Run(10);
                    trackX.Clear(); trackY.Clear(); Snaps();
                    if (late) OnGuest(() => replica.dy = -.8); else OnHost(() => { enemy.dy = -.8; hostWalk = way; });
                    Use(world.Client); Ms("MarkClientNetworkAttackActive", replica);
                    for (int i = 0; i < 120; i++) { Run(1); if (i > 10 && enemy.dy == 0) hostWalk = 0; }
                    double top = trackY.Min();
                    var counters = Snaps();
                    Expect("BossLeapIsItsOwn", top < Ground - 60 && Y(enemy) == (way > 0 ? Low : Ground) && Y(replica) == Y(enemy) && Math.Abs(Off) < 1 && Count(counters, "down") == "down=0",
                        $"rtt={rtt}{(late ? ", alone" : "")}: the copy leaps {Ground - top:0} px high and lands {(way > 0 ? "a floor lower" : "where it stood")} ({Off:0.##},{Y(replica) - Y(enemy):0.##} off), {Count(counters, "down")}");
                });
            Case("FallsByItself", () =>
            {
                // The same ledge on both PCs. The copy walks over it and falls as the host's enemy does, and nobody touches it.
                Link(rtt);
                double edge = X(enemy) + 60;
                storey = (x, y) => y <= Ground + .5 && x < edge ? Ground : Low;
                Snaps();
                long before = Warps();
                hostWalk = .3;
                Run(120);
                hostWalk = 0;
                Run(60);
                var counters = Snaps();
                Use(world.Client);
                double up = Worst(Moves(trackY, Ground).Select(d => -d)), step = Worst(Moves(trackY, Ground));
                Expect("FallsByItself", Y(replica) == Low && Math.Abs(Off) < 1 && up < .5 && step < 40 && Warps() == before && Count(counters, "down floor") == "down=0 floor=0",
                    $"rtt={rtt}: at most {step:0.#} px down and {up:0.#} px up in a step, warps={Warps() - before} {Count(counters, "down floor")}");
            });
            Case("LeapIsNoWarp", () =>
            {
                // Of a leap on the spot only every fourth pose arrives. At its top the enemy has hardly any velocity.
                Link(rtt);
                storey = (_, y) => y <= Ground + .5 ? Ground : Low;
                Use(world.Client); long before = Warps();
                int move = 0;
                delay = line => IsMove(line) && ++move % 4 != 0 ? 1e9 : 0;
                for (int i = 0; i < 4; i++) { OnHost(() => enemy.dy = -.8); Run(60); }
                delay = _ => 0;
                Run(30);
                Use(world.Client);
                Expect("LeapIsNoWarp", Warps() == before && Y(replica) == Ground && Math.Abs(Off) < 1, $"rtt={rtt}: warps={Warps() - before}, end {Off:0.##},{Y(replica) - Y(enemy):0.##}");
            });
            Case("SlopeIsNoWarp", () =>
            {
                // It runs up a slope and down again, and of its poses only every fourth arrives.
                Link(rtt);
                double foot = X(enemy) + 40;
                terrain = x => Ground - Math.Max(0, 200 - Math.Abs(x - foot - 200)) * .6;
                Snaps(); long before = Warps();
                int move = 0;
                delay = line => IsMove(line) && ++move % 4 != 0 ? 1e9 : 0;
                hostWalk = .4;
                Run(120);
                hostWalk = 0; delay = _ => 0;
                Run(60);
                var counters = Snaps();
                double step = Worst(Moves(trackX, trackX[0]).Zip(Moves(trackY, trackY[0])).Select(s => Math.Sqrt(s.First * s.First + s.Second * s.Second)));
                Expect("SlopeIsNoWarp", X(enemy) > foot + 400 && Warps() == before && Count(counters, "down") == "down=0" && Math.Abs(Off) < 1 && Math.Abs(Y(replica) - Y(enemy)) < 1,
                    $"rtt={rtt}: it has run {X(enemy) - foot:0} px over the hill, warps={Warps() - before} {Count(counters, "down")}, at most {step:0.#} px in a step, end {Off:0.##},{Y(replica) - Y(enemy):0.##}");
            });
            Case("WarpWhilePushed", () =>
            {
                // The guest kicks the Runner in the moment in which it leaves.
                Link(rtt);
                storey = (_, y) => y <= Ground + .5 ? Ground : Low;
                Run(20);
                OnGuest(() => { GuestHits(20); Bump(replica, .5, -.25); });
                OnHost(() => Place(enemy, X(enemy) - 30, Low));
                Run(rtt * 60 / 1000 + 150);
                Expect("WarpWhilePushed", Math.Abs(Off) < 1 && Y(replica) == Low && PushCount(replica) == 0, $"rtt={rtt}: {Off:0.##},{Y(replica) - Y(enemy):0.##} off at the end, open pushes={PushCount(replica)}");
            });
            Case("WarpUnseen", () =>
            {
                // It warps while the copy sleeps out of view, and another row comes before the copy moves again.
                Link(rtt);
                storey = (_, y) => y <= Ground + .5 ? Ground : Low;
                Run(20);
                Use(world.Client);
                replica.isOnScreen = false; replica.isOutOfGame = true;
                OnHost(() => Place(enemy, X(enemy) - 30, Low));
                Run(rtt * 60 / 2000 + 8);
                hostWalk = .1; Run(10); hostWalk = 0; Run(10);
                Use(world.Client);
                replica.isOnScreen = true; replica.isOutOfGame = false;
                trackX.Clear(); trackY.Clear(); Snaps();
                Run(60);
                int there = Arrives(X(enemy), Y(enemy));
                var counters = Snaps();
                Expect("WarpUnseen", there >= 0 && there <= 8 && Count(counters, "down") == "down=0",
                    $"rtt={rtt}: beside the host's one {there} steps after it has woken up ({Off:0.##},{Y(replica) - Y(enemy):0.##} off), {Count(counters, "down")}");
            });
            foreach (int first in new[] { 0, 1 })
                Case("TwoPosesInOneStep", () =>
                {
                    // Every other pose is late. The one behind the warp is here before the copy has made a step, and in it the host's enemy walks on.
                    Link(rtt);
                    storey = (_, y) => y <= Ground + .5 ? Ground : Low;
                    Run(20);
                    int move = first;
                    delay = line => IsMove(line) && ++move % 2 == 0 ? 17 : 0;
                    trackX.Clear(); trackY.Clear(); Snaps();
                    OnHost(() => { Place(enemy, X(enemy) - 30, Low); OnHost(() => hostWalk = .1); });
                    Run(rtt * 60 / 2000 + 60);
                    hostWalk = 0;
                    Run(30);
                    int down = trackY.FindLastIndex(y => Math.Abs(y - Low) >= 1) + 1;
                    var counters = Snaps();
                    Expect("TwoPosesInOneStep", move > 10 && down <= rtt * 30 / 2000 + 9 && Math.Abs(Off) < 1 && Y(replica) == Low && Count(counters, "down") == "down=0",
                        $"rtt={rtt}, pair {first}: on the host's floor after {down} steps ({Off:0.##},{Y(replica) - Y(enemy):0.##} off at the end), {Count(counters, "down")}");
                });
            Case("BossOnAnotherFloor", () =>
            {
                Link(rtt, type: Behemoth);
                storey = (_, y) => y <= Ground + .5 ? Ground : Low;
                Run(20);
                OnHost(() => Place(enemy, X(enemy) - 50, Low));
                trackX.Clear(); trackY.Clear();
                Run(rtt * 60 / 2000 + 60);
                int there = Arrives(X(enemy), Y(enemy));
                Expect("BossOnAnotherFloor", there >= 0 && there <= rtt * 30 / 2000 + 10, $"rtt={rtt}: the boss is there after {there} steps ({Off:0.##},{Y(replica) - Y(enemy):0.##} off)");
            });
        }
    }

    // ================= the second wrapper =================
    // DCCM keeps the wrapper of a native object in the last eight bytes of that object (HashlinkObjManager.GetObjWrapperPtr). A stale entry for an
    // object that lay at the same address before clears them at the next collection of the game (ObjHandle.Free). From then on every callback of the
    // game brings a new wrapper, and the mod still holds the old one. Both speak for the same enemy.
    static readonly ConditionalWeakTable<object, object> firstWrapper = new();
    static void SamePointer(object __instance, ref nint __result) { if (firstWrapper.TryGetValue(__instance, out var first)) __result = RuntimeHelpers.GetHashCode(first); }
    static Mob Rewrap(Peer peer, Mob first)
    {
        var second = (Mob)Blank(first.GetType());
        var types = new HashSet<Type> { typeof(HashSet<int>), typeof(List<object>), typeof(List<(int, double, double)>), typeof(object), typeof(string) };
        for (var t = first.GetType(); t != null && typeof(HaxeProxy.Runtime.HaxeProxyBase).IsAssignableFrom(t); t = t.BaseType)
            foreach (var p in t.GetProperties(Inst | BindingFlags.DeclaredOnly)) if (!p.PropertyType.IsByRefLike && p.GetIndexParameters().Length == 0) types.Add(p.PropertyType);
        foreach (var type in types)
        {
            var table = typeof(Fields<>).MakeGenericType(type).GetField("values", Static)!.GetValue(null)!;
            var row = table.GetType().GetMethod("GetOrCreateValue")!.Invoke(table, new object[] { first });
            table.GetType().GetMethod("Add")!.Invoke(table, new[] { second, row });
        }
        firstWrapper.Add(second, first);
        peer.Entities[peer.Entities.IndexOf(first)] = second;
        return second;
    }
    // Mob.lockAiS and unlockAi: the brain of the native enemy, whoever asks.
    static readonly Dictionary<nint, bool> locked = new();
    static void Locks(Mob __instance) => locked[__instance.HashlinkPointer] = true;
    static void Unlocks(Mob __instance) => locked[__instance.HashlinkPointer] = false;
    // Entity.preUpdate and postUpdate around the fixed steps of a frame.
    static void Updates(Peer peer, double time)
    {
        Age(peer, time);
        if (peer.Host) return;
        foreach (var m in Seats(peer).ToArray())
        {
            Ms("Hook_Mob_preUpdate", (Hook_Mob.orig_preUpdate)(_ => { }), m);
            Ms("Hook_Mob_postUpdate", (Hook_Mob.orig_postUpdate)(_ => { }), m);
        }
    }

    static void Wrappers()
    {
        onFrame = Updates;
        foreach (int rtt in new[] { 30, 120 })
            foreach (var type in new[] { Behemoth, null })
            {
                string who = type == null ? "an enemy" : "a boss";
                Case("FollowsUnderASecondWrapper", () =>
                {
                    Link(rtt, type: type);
                    hostWalk = .1; Run(20);
                    double calm = Off;
                    Use(world.Client);
                    Rewrap(world.Client, replica);
                    trackX.Clear();
                    hostWalk = -.1; Run(120);
                    double way = X(replica) - trackX[0], off = Off;
                    hostWalk = 0; Run(60);
                    Expect("FollowsUnderASecondWrapper", way < -100 && Math.Abs(off) <= Math.Abs(calm) + 1 && Math.Abs(Off) < 1,
                        $"rtt={rtt} {who}: it goes on for {-way:0} px with the host's one, {off:0.#} px behind it (before: {calm:0.#}), end {Off:0.##}");
                });
                Case("BrainStaysLocked", () =>
                {
                    Link(rtt, type: type);
                    Run(10);
                    Use(world.Client);
                    nint body = replica.HashlinkPointer;
                    bool before = locked.GetValueOrDefault(body);
                    Rewrap(world.Client, replica);
                    Run(10);
                    Use(world.Client);
                    // An attack of the host's enemy opens the brain for as long as it lasts. It is told to the wrapper that the registry knows.
                    Ms("MarkClientNetworkAttackActive", replica);
                    bool open = !locked[body];
                    Run(90);
                    Use(world.Client);
                    Expect("BrainStaysLocked", before && open && locked[body] && !(bool)Ms("IsClientNetworkAttackActive", replica)!,
                        $"rtt={rtt} {who}: locked before={before}, open for the attack={open}, locked again={locked[body]}");
                });
            }
        Case("AttackUnderASecondWrapper", () =>
        {
            Link(30, type: Behemoth);
            Run(10);
            Use(world.Client);
            var second = Rewrap(world.Client, replica);
            int queued = 0;
            var skill = SkillOf<OldMobSkill>(replica);
            Ms("WithClientNetworkQueuedAttackContext", replica, (Action)(() => Ms("Hook_Mob_queueAttack", (Hook_Mob.orig_queueAttack)((_, _, _, _) => queued++), second, skill, false, null)));
            int own = queued;
            Ms("Hook_Mob_queueAttack", (Hook_Mob.orig_queueAttack)((_, _, _, _) => queued++), second, skill, false, null);
            bool closed = (bool)Ms("ShouldBlockAutonomousClientBossSkill", guest, second)!;
            Ms("MarkClientBossSkillCallbackLease", replica);
            bool open = !(bool)Ms("ShouldBlockAutonomousClientBossSkill", guest, second)!;
            Expect("AttackUnderASecondWrapper", own == 1 && queued == 1 && closed && open, $"the host's attack is queued {own} times, one of the copy's own {queued - own} times, its skills are blocked={closed}, open with the host's cue={open}");
        });
        Case("StrikeUnderASecondWrapper", () =>
        {
            Link(30);
            Run(10);
            Use(world.Client);
            var second = Rewrap(world.Client, replica);
            OnGuest(() => { Hit(Swing(20), second); Bump(second, .5, 0); });
            Run(60);
            Expect("StrikeUnderASecondWrapper", enemy.life == 99_980 && replica.life == 99_980 && Math.Abs(Off) < 1.5 && X(enemy) - trackX[0] > 20, $"the strike and its push reach the host's enemy: it has gone {X(enemy) - trackX[0]:0} px, end {Off:0.##}");
        });
        Case("DeathUnderASecondWrapper", () =>
        {
            // One blow of the guest, and one death on each PC, whichever wrapper the calls bring.
            Link(60, hp: 100);
            Run(10);
            Use(world.Client);
            var second = Rewrap(world.Client, replica);
            OnGuest(() => Hit(Swing(150), second));
            Run(60);
            Use(world.Client);
            int deaths = nativeDies.Count(m => m.HashlinkPointer == replica.HashlinkPointer);
            Expect("DeathUnderASecondWrapper", enemy.life <= 0 && enemy.onDieDone && replica.life <= 0 && replica.onDieDone && deaths == 1, $"dead on the host={enemy.onDieDone}, on the guest={replica.onDieDone}, {deaths} native death");
        });
        onFrame = Age;
    }

    static bool DropsDown(dc.en.mob.Fugitive __instance) { __instance.hasGravity = true; return false; }

    static void InstallPlaces()
    {
        patches.Patch(typeof(HaxeProxy.Runtime.HaxeProxyBase).GetMethod("get_HashlinkPointer", Any), postfix: new HarmonyMethod(typeof(PetDamageChecks), nameof(SamePointer)));
        void Watch(string name, string prefix) => patches.Patch(typeof(Mob).GetMethod(name), new HarmonyMethod(typeof(PetDamageChecks), prefix) { priority = Priority.First });
        Watch("lockAiS", nameof(Locks));
        Watch("unlockAi", nameof(Unlocks));
        Replace(typeof(dc.en.mob.Fugitive).GetMethod("dropDown"), nameof(DropsDown));
    }

    public static int EnemyPlaceTests()
    {
        Install();
        InstallOwnership();
        InstallVerdicts();
        InstallImpulse();
        InstallGuestEnemies();
        InstallControl();
        InstallPlaces();
        popNumber = PopNumber;
        Floors();
        Wrappers();
        Console.WriteLine($"EnemyPlaces cases={passed + failed} failures={failed}");
        return failed;
    }
}
