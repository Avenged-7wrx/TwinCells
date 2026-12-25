using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;
using HarmonyLib;
using Serilog;
using dc.level;
using dc.pr;

// NET13-GAMEFIX D5. One clock for the run. The two seats of ChallengeSeedJoin count their own GameData.gameTimeS, as the game does
// (the numbers are function ids of the pinned hlboot.dat), and the lines travel through the real transports. The base build has no
// such line, so each seat keeps its own count there. Virtual time, one frame every 20 ms.
public static partial class ChallengeSeedJoin
{
    const double Frame20 = 0.02;
    static double clockNow = 1000;
    public static long ClockTicks() => (long)(clockNow * Stopwatch.Frequency);
    static readonly MethodInfo RealStamp = typeof(Stopwatch).GetMethod(nameof(Stopwatch.GetTimestamp))!;
    public static IEnumerable<CodeInstruction> UseClockTicks(IEnumerable<CodeInstruction> body)
    {
        foreach (var op in body)
        {
            if (op.Calls(RealStamp)) op.operand = typeof(ChallengeSeedJoin).GetMethod(nameof(ClockTicks));
            yield return op;
        }
    }

    sealed class ClockSeat
    {
        public Peer Peer = null!;
        public dc.tool.GameData Data = null!;
        public dc.hl.types.ArrayObj Rows = null!;
        public dc.tool.SpeedrunData Speedrun = null!;
        // This PC alone: its own shop, its own scene, its game standing still.
        public bool Shop, Scene, Frozen;
        public double Malaise, Own, StepBack, Worst, Most;
        public string Label = "";
    }
    static ClockSeat hostClock = null!, guestClock = null!;
    static ClockSeat SeatOf(object game) => ReferenceEquals(hostClock?.Peer.Game, game) ? hostClock! : guestClock;

    // Game.isGameTimeRunning #682: a scene, stopGameTime, or one of the rooms where the time stands.
    static bool NativeRuns(ClockSeat seat) => !(seat.Scene || seat.Shop || seat.Data.stopGameTime);
    static readonly MethodInfo? RunsHook = Entry.GetMethod("Hook_Game_isGameTimeRunning", Static);
    static readonly MethodInfo? HudHook = Entry.GetMethod("Hook_HUD_postUpdate", Static);
    static readonly MethodInfo? TickClock = Entry.GetMethod("TickRunClock", Static);
    static bool AskRuns(Game game)
    {
        Hook_Game.orig_isGameTimeRunning orig = g => NativeRuns(SeatOf(g));
        return RunsHook == null ? orig(game) : (bool)RunsHook.Invoke(null, new object[] { orig, game })!;
    }
    public static bool GameRuns(Game __instance, ref bool __result) { __result = AskRuns(__instance); return false; }
    // GameData.saveLevelGameTime #412.
    public static bool SaveLevelTime(dc.tool.GameData __instance, dc.String __0) { WriteRow(__instance, __0.ToString(), __instance.gameTimeS); return false; }
    static void WriteRow(dc.tool.GameData data, string id, double t)
    {
        var rows = data.gameTimePerLevel;
        for (int i = 0; i < rows.length; i++)
            if (rows.getDyn(i) is Hashlink.Virtuals.virtual_id_t_ old && old.id.ToString() == id) { old.t = t; return; }
        var row = Blank<Hashlink.Virtuals.virtual_id_t_>();
        row.id = Text(id); row.t = t;
        Set(rows, row, "item:" + rows.length);
        Set(rows, rows.length + 1, "length");
    }
    static string Table(ClockSeat seat) => string.Join(" ", Enumerable.Range(0, seat.Rows.length).Select(i => (Hashlink.Virtuals.virtual_id_t_)seat.Rows.getDyn(i))
        .Select(r => r.id + "=" + r.t.ToString("0.0", CultureInfo.InvariantCulture)));

    static ClockSeat ClockOf(Peer peer, double seconds)
    {
        var seat = new ClockSeat { Peer = peer, Data = peer.Game.data, Rows = Items() };
        seat.Data.gameTimeS = seconds; seat.Data.gameTimePerLevel = seat.Rows; seat.Data.stopGameTime = false;
        seat.Speedrun = Blank<dc.tool.SpeedrunData>();
        var stats = Blank<dc.UserStats>(); stats.speedrunData = seat.Speedrun;
        peer.Game.user = Blank<dc.User>(); peer.Game.user.userStats = stats;
        peer.Hero.oldTime = seconds;
        return seat;
    }
    // Hero.updateInfection #2157 (Hero.fixedUpdate #2155 op 259 calls it without a question: a shop stops the malaise only because the
    // clock stands there), Main.update #5656 ops 28-40, the frame callback of the mod, then HUD.postUpdate #5344 ops 249-288.
    static void PlayFrame(ClockSeat seat)
    {
        if (seat.Frozen) return;
        Use(seat.Peer);
        var data = seat.Data;
        if (seat.Peer.Hero.oldTime > 0) seat.Malaise += data.gameTimeS - seat.Peer.Hero.oldTime;
        seat.Peer.Hero.oldTime = data.gameTimeS;
        double before = data.gameTimeS;
        if (AskRuns(seat.Peer.Game)) { data.gameTimeS += Frame20; seat.Own += Frame20; }
        TickClock?.Invoke(null, new object[] { seat.Peer.Net });
        seat.StepBack = Math.Max(seat.StepBack, before - data.gameTimeS);
        seat.Most = Math.Max(seat.Most, data.gameTimeS);
        dc.ui.Hook_HUD.orig_postUpdate draw = _ => seat.Label = (AskRuns(seat.Peer.Game) ? "" : "[Pause] ") + (int)data.gameTimeS;
        if (HudHook == null) draw(null!); else HudHook.Invoke(null, new object?[] { draw, null });
    }
    static int clockLag = 40, clockJitter, clockBeats;
    static string lastBeat = "";
    static readonly Random clockDice = new(5);
    static readonly Queue<(double Due, string Line)> clockRoad = new();
    static double lastDue;
    static bool linkUp = true;
    static void ClockFrame()
    {
        clockNow += Frame20;
        PlayFrame(hostClock);
        if (!apartHost.Steam) FlushTcp(apartHost);
        if ((apartHost.Steam ? apartHost.Bridge!.Delivered.Count() : apartHost.Wire!.Lines!.Count) != apartHost.Sent)
            foreach (var line in Drain(apartHost, "202").Where(l => l.StartsWith("RUNCLOCK|", StringComparison.Ordinal)))
            {
                clockBeats++; lastBeat = line;
                if (!linkUp) continue;
                // One ordered stream: a late line holds the next one back.
                lastDue = Math.Max(lastDue, clockNow + (clockLag + clockDice.Next(clockJitter + 1)) / 1000.0);
                clockRoad.Enqueue((lastDue, line));
            }
        if (!guestClock.Frozen)
        {
            var due = new List<string>();
            while (clockRoad.TryPeek(out var next) && next.Due <= clockNow) due.Add(clockRoad.Dequeue().Line);
            if (due.Count != 0) Receive(apartGuest, due.ToArray(), null, 1);
        }
        PlayFrame(guestClock);
        guestClock.Worst = Math.Max(guestClock.Worst, Off);
    }
    static void PlayFor(double seconds) { for (double end = clockNow + seconds; clockNow < end;) ClockFrame(); }
    static double Off => Math.Abs(hostClock.Data.gameTimeS - guestClock.Data.gameTimeS);
    static string Clocks => $"host {hostClock.Data.gameTimeS:0.00} guest {guestClock.Data.gameTimeS:0.00}";
    static void FreshCount() { foreach (var seat in new[] { hostClock, guestClock }) seat.Worst = seat.StepBack = seat.Malaise = seat.Own = seat.Most = 0; }
    // The malaise grows with the time that this PC plays, as offline.
    static void MalaiseIsOwn(string what)
    {
        foreach (var seat in new[] { hostClock, guestClock })
            Check(Math.Abs(seat.Malaise - seat.Own) <= 0.1, $"{what}: malaise time of the {seat.Peer.Name} {seat.Malaise:0.0} s, he played {seat.Own:0.0} s");
    }

    static void ClockAgree(bool agree)
    {
        if (Mod.GetType("TwinCells.Network.Extension113") is not { } all) return;
        object set = Enum.ToObject(all, agree ? 0x7FF : 0x1FF);
        SetField(apartGuest.Net, "_hostExtensions", set);
        SetField(apartHost.Connection!, "Extensions", set);
    }
    static void ClockWorld(bool steam, double host, double guest)
    {
        (apartHost, apartGuest, _) = StartCachedRun(steam);
        ClockAgree(true);
        hostRooms = BuildRooms(apartHost); guestRooms = BuildRooms(apartGuest);
        apartHost.Game.curLevel = apartHost.Hero._level = hostRooms.Main;
        apartGuest.Game.curLevel = apartGuest.Hero._level = guestRooms.Main;
        hostClock = ClockOf(apartHost, host); guestClock = ClockOf(apartGuest, guest);
        clockRoad.Clear(); linkUp = true; clockLag = 40; clockJitter = 0;
        FreshCount();
    }

    // Two saves of one run: 3:20 and 3:48 in the report.
    static void Continues()
    {
        PlayFor(2.5);
        Check(Off <= 0.25, $"2.5 s after a Continue the two clocks agree ({Clocks})");
        FreshCount();
        clockLag = 30; clockJitter = 90;
        int contradictions = 0, looks = 0;
        for (int minute = 0; minute < 4; minute++)
            foreach (var act in new Action<bool>[] { on => hostClock.Shop = on, on => guestClock.Shop = on, on => hostClock.Scene = on, on => guestClock.Scene = on })
            {
                PlayFor(5); act(true);
                for (int i = 0; i < 10; i++)
                {
                    PlayFor(0.5); looks++;
                    if (hostClock.Label.StartsWith("[Pause]") != guestClock.Label.StartsWith("[Pause]")) contradictions++;
                }
                act(false); PlayFor(1);
            }
        Check(guestClock.Worst <= 0.35, $"3 minutes with shops and scenes on one side or the other, 30-120 ms away: at most {guestClock.Worst:0.00} s apart ({Clocks})");
        Check(guestClock.StepBack <= 0.15, $"the guest's clock never jumps back ({guestClock.StepBack:0.00} s)");
        Check(contradictions == 0, $"both HUDs show the pause at the same time ({contradictions} of {looks} looks differ)");
        MalaiseIsOwn("shops and scenes on one side or the other");
        FreshCount(); guestClock.Shop = true; PlayFor(60); guestClock.Shop = false;
        MalaiseIsOwn("60 s in the guest's shop");
        FreshCount(); hostClock.Scene = true; PlayFor(60); hostClock.Scene = false;
        MalaiseIsOwn("60 s in the host's scene");
    }
    static void JoinsLate()
    {
        foreach (var (id, t) in new[] { ("PrisonStart", 120.0), ("T_Courtyard", 131.5), ("PrisonCourtyard", 152.0) }) WriteRow(hostClock.Data, id, t);
        WriteRow(guestClock.Data, "PrisonStart", 0.4);
        PlayFor(2.5);
        Check(Off <= 0.25, $"a guest who joins at 2:35 has the host's clock ({Clocks})");
        Check(Table(guestClock) == Table(hostClock) && hostClock.Rows.length == 3, $"the speedrun table is the host's ({Table(guestClock)})");
        Check(guestClock.Malaise < 4, $"the malaise does not count the time before he came ({guestClock.Malaise:0.0} s)");
        MalaiseIsOwn("a late join");
        Check(Math.Abs(guestClock.Speedrun.previousLevelTime - 152) < 0.01, $"his time on this floor starts when the host's did ({guestClock.Speedrun.previousLevelTime:0.0})");
        // The next floor: loadMainLevel #656 op 767 writes the row on each PC when its own load starts.
        hostClock.Scene = guestClock.Scene = true; PlayFor(1);
        Use(apartHost); hostClock.Data.saveLevelGameTime(Text(FloorId)); PlayFor(0.6);
        Use(apartGuest); guestClock.Data.saveLevelGameTime(Text(FloorId));
        apartHost.Game.curLevel = hostRooms.Rooms[AtticDoor]; apartGuest.Game.curLevel = guestRooms.Rooms[AtticDoor];
        PlayFor(2); hostClock.Scene = guestClock.Scene = false; PlayFor(12);
        Check(Table(guestClock) == Table(hostClock) && hostClock.Rows.length == 4, $"after the next floor as well ({Table(guestClock)} / {Table(hostClock)})");
    }
    // en.inter.door.TimedDoor #25228: open for whoever stands there while limitS - gameTimeS is above zero.
    static void TimedDoor()
    {
        PlayFor(2.5);
        clockJitter = 60;
        const double limit = 480;
        int looks = 0;
        double hostShut = 0, guestShut = 0;
        while (looks++ < 5000 && (hostShut == 0 || guestShut == 0))
        {
            ClockFrame();
            if (hostShut == 0 && limit - hostClock.Data.gameTimeS <= 0) hostShut = clockNow;
            if (guestShut == 0 && limit - guestClock.Data.gameTimeS <= 0) guestShut = clockNow;
        }
        Check(hostShut > 0 && guestShut > 0 && Math.Abs(hostShut - guestShut) <= 0.2, $"the 8-minute door shuts for both within {Math.Abs(hostShut - guestShut) * 1000:0} ms");
    }
    // The death of the last boss sets stopGameTime on each PC (Queen.onDie #8779), the guest's a moment later. GameCinematic.showGameTime
    // #4379 prints the clock, with milliseconds if the player wants them.
    static void EndScreen()
    {
        clockJitter = 60;
        bool Same() => hostClock.Data.gameTimeS.ToString("0.000") == guestClock.Data.gameTimeS.ToString("0.000");
        PlayFor(20);
        hostClock.Data.stopGameTime = true; PlayFor(0.16);
        guestClock.Data.stopGameTime = true; PlayFor(1.5);
        Check(Same(), $"the end screens show the same time ({hostClock.Data.gameTimeS:0.000} / {guestClock.Data.gameTimeS:0.000})");
        PlayFor(60);
        Check(Same(), "and still a minute later");
    }
    static void Restarts()
    {
        PlayFor(5);
        SetField(apartHost.Net, "_restartPending", 1); SetField(apartGuest.Net, "_restartPending", 1);
        PlayFor(0.5);
        const long next = 7;
        SetField(apartHost.Net, "_pairedPositionGeneration", next);
        apartHost.Game.data = Blank<dc.tool.GameData>(); hostClock = ClockOf(apartHost, 0);
        SetField(apartHost.Net, "_restartPending", 0);
        // The guest's new game starts 3 s later. Until then his old world still runs.
        PlayFor(3);
        SetField(apartGuest.Net, "_pairedPositionGeneration", next);
        apartGuest.Game.data = Blank<dc.tool.GameData>(); guestClock = ClockOf(apartGuest, 0);
        SetField(apartGuest.Net, "_restartPending", 0);
        FreshCount();
        PlayFor(2.5);
        Check(Off <= 0.25 && hostClock.Data.gameTimeS < 7, $"after a restart both start again together ({Clocks})");
        PlayFor(30);
        Check(Off <= 0.25, $"and stay together ({Clocks})");
    }
    // Save and Quit, and the next run of the pair on the same link 15 s later. The restart generation is the same, the guest's PC loads faster.
    static void NewRuns()
    {
        PlayFor(5);
        NextRun(2, 0);
        Check(guestClock.Most < 5 && guestClock.StepBack <= 0.15, $"a new run on the same link never shows the time of the last one (at most {guestClock.Most:0.0} s, back {guestClock.StepBack:0.00} s)");
        Check(Off <= 0.25, $"and both start together ({Clocks})");
        MalaiseIsOwn("a new run");
        // They leave it without a shared save and continue an older run of the pair, whose clock stands much higher. The host's world
        // is gone at once and says no stop, and his first line comes while the guest's game still loads.
        PlayFor(5);
        NextRun(3, 2400, guestLoads: true);
        // The newest of the queued lines can be a second old, and the slowest of the last eight counts.
        Check(guestClock.StepBack <= 0.15 && Off <= 1.05, $"the older run shows its own time at once (back {guestClock.StepBack:0.00} s, {Clocks})");
    }
    static void NextRun(int sequence, double start, bool guestLoads = false)
    {
        foreach (var seat in new[] { apartHost, apartGuest }) { Use(seat); RunLaunchCoordinator.RetirePairLaunch(null); }
        if (guestLoads) { linkUp = false; clockRoad.Clear(); }
        hostClock.Frozen = guestClock.Frozen = true; PlayFor(15);
        linkUp = true;
        Use(apartHost);
        var descriptor = RunLaunchCoordinator.CreateOrReuseHostDescriptor(RunSeed + sequence - 1, sequence, RunLaunchDescriptor.NewGameKind, "PrisonStart", null, 0, 0, 0, 0, 2, 0);
        apartHost.Net.SendRunLaunchCommit(descriptor);
        apartHost.Net.SendRunLaunchExecute(RunLaunchCoordinator.MarkHostExecute(descriptor));
        Receive(apartGuest, ["RUNCOMMIT|" + GetField(apartHost.Net, "_cachedHostRunCommitPayload"), "RUNEXEC|" + GetField(apartHost.Net, "_cachedHostRunExecutePayload")], null, 1);
        Check(RunLaunchCoordinator.GetCurrentRemoteDescriptor() is { } next && next.Sequence == sequence && next.RunId == descriptor.RunId, "the guest reads the new run");
        apartGuest.Game.data = Blank<dc.tool.GameData>(); guestClock = ClockOf(apartGuest, start);
        if (guestLoads)
        {
            guestClock.Frozen = true;
            apartHost.Game.data = Blank<dc.tool.GameData>(); hostClock = ClockOf(apartHost, start);
            PlayFor(2.5); guestClock.Frozen = false; PlayFor(3);
            return;
        }
        PlayFor(1.5);
        apartHost.Game.data = Blank<dc.tool.GameData>(); hostClock = ClockOf(apartHost, start);
        PlayFor(2.5);
    }
    static void Stalls()
    {
        PlayFor(5); FreshCount();
        hostClock.Frozen = true; PlayFor(6); hostClock.Frozen = false; PlayFor(1);
        Check(guestClock.StepBack <= 0.15, $"the host's window is dragged for 6 s: the guest waits and does not jump back ({guestClock.StepBack:0.00} s)");
        PlayFor(10);
        Check(Off <= 0.25, $"and agrees again ({Clocks})");
        // The guest's game loads for 7 s. The host's beats of that time come out of the queue in one frame.
        guestClock.Frozen = true; PlayFor(7); guestClock.Frozen = false; PlayFor(1);
        Check(Off <= 0.25, $"a load of 7 s on the guest's PC: the clock is right a second later ({Clocks})");
        linkUp = false; clockRoad.Clear(); FreshCount(); PlayFor(45);
        double held = guestClock.Data.gameTimeS; PlayFor(5);
        Check(guestClock.Data.gameTimeS - held > 4.5 && guestClock.StepBack <= 0.001, $"a host whose clock says nothing for 45 s: the guest's own count goes on ({Clocks})");
    }
    static void OldHost()
    {
        ClockAgree(false);
        double own = guestClock.Data.gameTimeS; clockBeats = 0;
        PlayFor(5);
        Check(clockBeats == 0 && Math.Abs(guestClock.Data.gameTimeS - own - 5) < 0.05, $"without +runclock1 no line, and each clock counts for itself ({Clocks}, beats {clockBeats})");
    }
    // A broken line, one of another run, and one that a guest sends to the host.
    static void Garbage()
    {
        PlayFor(3);
        var f = lastBeat.Split('|');
        if (f.Length < 6) { Check(false, "no line of the host's clock"); return; }
        string Line(int field, string value) { var g = (string[])f.Clone(); g[field] = value; return string.Join("|", g); }
        var bad = new List<string> { "RUNCLOCK|", "RUNCLOCK|" + new string('|', 40), string.Join("|", f.Take(5)), lastBeat + "|a:1|b:2", lastBeat + "|", lastBeat + "|a", lastBeat + "|a:", lastBeat + "|:5",
            lastBeat + "|a b:5", lastBeat + "|" + new string('a', 65) + ":5", lastBeat + "|" + string.Join(",", Enumerable.Range(0, 65).Select(i => $"L{i}:1")), lastBeat + "|" + new string('x', 5000) + ":1" };
        foreach (int field in new[] { 1, 2, 3, 4, 5 })
            foreach (var value in new[] { "", "-1", "x", "1.5", " 1", "99999999999999999999", field == 5 ? "2" : "NaN" }) bad.Add(Line(field, value));
        long later = long.Parse(f[4]) + 90_000_000;
        foreach (var (field, why) in new[] { (1, "run"), (2, "launch"), (3, "restart") })
        {
            var g = Line(4, later.ToString()).Split('|'); g[field] = (long.Parse(g[field]) + 1).ToString();
            bad.Add(string.Join("|", g));
        }
        int faults = 0;
        foreach (var line in bad)
        {
            Receive(apartGuest, new[] { line }, null, 1);
            ClockFrame();
            if (Off > 0.25) faults++;
        }
        Check(faults == 0 && Off <= 0.25, $"{bad.Count} broken or foreign lines change nothing ({Clocks}, {faults} did)");
        double own = hostClock.Data.gameTimeS;
        Receive(apartHost, new[] { Line(4, later.ToString()) }, apartHost.Connection, 2);
        PlayFor(0.5);
        Check(Math.Abs(hostClock.Data.gameTimeS - own - 0.5) < 0.05, $"the host takes no clock from a guest ({Clocks})");
        // A running clock is judged by several lines. One that stands still is taken at its word.
        var stands = Line(4, later.ToString()).Split('|'); stands[5] = "0";
        Receive(apartGuest, new[] { string.Join("|", stands) }, null, 1);
        ClockFrame();
        Check(guestClock.Data.gameTimeS - hostClock.Data.gameTimeS > 80, $"a line in good order is taken ({Clocks})");
    }
    static void ClockCost()
    {
        PlayFor(5);
        Check(TickClock != null, "the build has a run clock");
        if (TickClock == null) return;
        clockBeats = 0; PlayFor(60);
        Check(clockBeats is >= 58 and <= 63, $"one line a second ({clockBeats} in 60 s)");
        var tick = TickClock.CreateDelegate<Action<NetNode>>();
        long Cost(ClockSeat seat, bool move)
        {
            Use(seat.Peer);
            long bytes = 0;
            for (int i = 0; i < 400; i++)
            {
                if (move) seat.Data.gameTimeS += 0.0001;
                long before = GC.GetAllocatedBytesForCurrentThread();
                tick(seat.Peer.Net);
                if (i >= 100) bytes += GC.GetAllocatedBytesForCurrentThread() - before;
            }
            return bytes / 300;
        }
        // The property tables of this fixture box a double on every write. A line or a table row would be far above that.
        long host = Cost(hostClock, true), guest = Cost(guestClock, false);
        Check(host <= 200 && guest <= 200, $"a frame between two beats: host {host} bytes, guest {guest} bytes with the boxes of this fixture");
    }

    public static int RunClockSeats(bool steam, string scenario)
    {
        log = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(Lines).CreateLogger();
        try
        {
            Install(log);
            Properties(typeof(Room), "isZChild zLinks");
            Properties(typeof(Hashlink.Virtuals.virtual_contentClue_doorId_id_map_), "id map");
            Properties(typeof(Hashlink.Virtuals.virtual_id_t_), "id t");
            Properties(typeof(Game), "subLevels");
            Properties(typeof(dc.tool.GameData), "gameTimeS gameTimePerLevel stopGameTime");
            Properties(typeof(dc.en.Hero), "oldTime");
            Properties(typeof(dc.User), "userStats");
            Properties(typeof(dc.UserStats), "speedrunData");
            Properties(typeof(dc.tool.SpeedrunData), "previousLevelTime");
            Stub(typeof(Game).GetMethod("isGameTimeRunning", Type.EmptyTypes), nameof(GameRuns));
            Stub(typeof(dc.tool.GameData).GetMethod("saveLevelGameTime", new[] { typeof(dc.String) }), nameof(SaveLevelTime));
            foreach (var (type, name) in new[] { (Entry, "TellRunClock"), (Entry, "FollowRunClock"), (typeof(NetNode), "ReceiveRunClock") })
                if (type.GetMethod(name, Any) is { } timed) Hooks.Patch(timed, transpiler: new HarmonyMethod(typeof(ChallengeSeedJoin), nameof(UseClockTicks)));
            Reset();
            Call(Coordinator, "Initialize", log);
            foreach (var (name, host, guest, play) in new (string, double, double, Action)[]
            {
                ("Continue", 200, 228, Continues), ("LateJoin", 155, 0, JoinsLate), ("TimedDoor", 455, 431, TimedDoor), ("EndScreen", 3000, 2990, EndScreen),
                ("Restart", 100, 100, Restarts), ("NewRun", 600, 600, NewRuns), ("Stalls", 50, 50, Stalls), ("OldHost", 50, 80, OldHost), ("Garbage", 50, 50, Garbage),
                ("Cost", 50, 50, ClockCost)
            })
                if (name == scenario) { ClockWorld(steam, host, guest); play(); }
            Check(!Lines.Has("[NetMod][Clock] The guest no longer"), "no clock fault " + string.Join(" / ", Lines.Matching("no longer follows")));
        }
        catch (Exception error)
        {
            Check(false, "fixture error " + error);
            foreach (var line in Lines.Lines.TakeLast(20)) Console.WriteLine("    log " + line);
        }
        Console.WriteLine($"run clock {(steam ? "Steam" : "TCP")} {scenario} passed={passed} failed={failed}");
        return failed;
    }
}
