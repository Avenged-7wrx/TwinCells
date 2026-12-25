using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;
using HarmonyLib;
using HaxeProxy.Runtime;
using Serilog;
using dc.level;
using dc.pr;
using RoomLink = Hashlink.Virtuals.virtual_contentClue_doorId_id_map_;

// NET13-HOT1 item 1 (audit A5, A15). The two seats of ChallengeSeedJoin stand on one floor with Z-door side rooms and walk
// through them separately. Every world control between them is the product's own line. The minutes apart pass on a fixture
// clock: only the tick reads of part 19's join, lease, notice and retry methods are redirected to it.
public static partial class ChallengeSeedJoin
{
    const string FloorId = "Castle", AtticId = "CastleAttic";
    const int FloorSeed = 23, AtticDoor = 42;

    // ---- the fixture clock ----
    // Only Step moves it, so a limit is exact on a slow machine.
    static readonly long clockBase = Environment.TickCount64;
    static long skewMs;
    public static long JoinTick() => clockBase + skewMs;
    static readonly MethodInfo RealTick = typeof(Environment).GetProperty(nameof(Environment.TickCount64))!.GetMethod!;
    public static IEnumerable<CodeInstruction> UseJoinTick(IEnumerable<CodeInstruction> body)
    {
        foreach (var op in body)
        {
            if (op.Calls(RealTick)) op.operand = typeof(ChallengeSeedJoin).GetMethod(nameof(JoinTick));
            yield return op;
        }
    }
    static readonly HashSet<string> TimedMethods = new() { "OnFrameUpdate", "EnsureClientActivation", "BeginClientActivation", "TickWireNotices",
        "ServeWorldControl", "ReuseWorldTransfer", "DeferWorldControl", "CurrentWorldRetry", "ThrottleWorldControl", "BeginHostJoinLease", "HoldHostJoinLease",
        "TickHostJoinLeases", "ReadWorldLine", "TickRoomTurn", "SweepRooms", "LeaveRoom", "BornLate", "SayRoom", "CarryRoomBindings" };
    static void MoveJoinClock()
    {
        int moved = 0;
        foreach (var type in Csf.GetNestedTypes(Any).Append(Csf))
            foreach (var method in type.GetMethods(Any | BindingFlags.DeclaredOnly))
            {
                if (!TimedMethods.Contains(method.Name) && !method.Name.StartsWith("<PendingWorld>", StringComparison.Ordinal)) continue;
                if (method.GetMethodBody() == null || !PatchProcessor.GetOriginalInstructions(method).Any(i => i.Calls(RealTick))) continue;
                Hooks.Patch(method, transpiler: new HarmonyMethod(typeof(ChallengeSeedJoin), nameof(UseJoinTick)));
                moved++;
            }
        Check(moved >= 11, $"fixture: {moved} timed join methods read the fixture clock");
    }

    // ---- one floor: a main map, its side rooms, linked as the native Z doors link them, and its Challenge rift ----
    // The Level constructor puts every room of the floor in Game.subLevels (#4539 ops 126-129), loadMainLevel starts a new
    // list (#656 ops 847-851). No generator edge is recorded here: a Continue restores the rooms without generating them.
    sealed class RoomSet { public Level Main = null!, Rift = null!; public readonly Dictionary<int, Level> Rooms = new(); }
    static dc.hl.types.ArrayObj Items(params object[] items)
    {
        var list = Blank<dc.hl.types.ArrayObj>();
        Set(list, true, "vmBacking");
        Set(list, items.Length, "length");
        for (int i = 0; i < items.Length; i++) Set(list, items[i], "item:" + i);
        return list;
    }
    static RoomLink Link(int door, LevelMap map) { var link = Blank<RoomLink>(); link.id = door; link.map = map; return link; }
    static LevelMap FloorMap(string id, int seed) { var map = Blank<LevelMap>(); map.id = Text(id); map.seed = seed; return map; }
    static RoomSet BuildRooms(Peer seat, int seed = FloorSeed, string id = FloorId, params int[] doors)
    {
        Use(seat);
        if (doors.Length == 0) doors = new[] { 40, 41, AtticDoor };
        var set = new RoomSet();
        var main = FloorMap(id, seed);
        var links = new List<object>();
        foreach (int door in doors)
        {
            // Same-id rooms are the ordinary case. The attic is a linked map with an id and a seed of its own.
            var map = door == AtticDoor ? FloorMap(AtticId, seed + 1) : FloorMap(id, seed);
            var child = Blank<Room>(); child.isZChild = true; child.zLinks = Items(Link(door, main));
            map.rooms = Items(child);
            links.Add(Link(door, map));
            var level = NewLevel(seat.Game, map, false); level.isSubLevel = true;
            set.Rooms[door] = level;
        }
        var hall = Blank<Room>(); hall.isZChild = false; hall.zLinks = Items(links.ToArray());
        main.rooms = Items(hall);
        set.Main = NewLevel(seat.Game, main, false);
        // Its seed counts the levels that each process has generated, so a guest who joined later has another one (Mismatch
        // case of ChallengeSeedJoin). Only a portal leads there.
        set.Rift = NewLevel(seat.Game, FloorMap(ChildLevel, seed + (seat.Host ? 3 : 2)), secret: true);
        seat.Game.subLevels = Items(set.Rooms.Values.Append(set.Rift).Prepend(set.Main).ToArray<object>());
        return set;
    }
    static Level entering = null!;
    static void EnterNative(Game self, LevelMap map, int? link, Ref<bool> save, Ref<bool> anim) => self.curLevel = self.hero._level = entering;
    // A Z door, or a portal without a link id: the route hook around the native activation, then the registry check of the
    // next mob frame.
    static void Walk(Peer seat, Level to, int? door) { Cross(seat, to, door); Arrive(seat); }
    static void Arrive(Peer seat) { Use(seat); Call(Csf, "ReconcileActiveBranch"); }
    static void Cross(Peer seat, Level to, int? door)
    {
        Use(seat);
        bool save = false, anim = false;
        entering = to;
        subHook(EnterNative, seat.Game, to.map, door, Ref<bool>.From(ref save), Ref<bool>.From(ref anim));
    }

    // ---- the relay ----
    static Peer apartHost = null!, apartGuest = null!;
    static RoomSet hostRooms = null!, guestRooms = null!;
    static Func<string, bool> toHost = _ => true, toGuest = _ => true;
    static int captures, evictions, requestsSent;
    public static void CountCapture() => captures++;
    public static bool CountEviction() { evictions++; return false; }
    static int Aborts => Lines.Matching("Aborting incomplete world join").Length;
    static void Settle(Peer from)
    {
        // World sends continue on the pool between their lines. The connection's send gate is free again after the last one.
        if (from.Host && from.Connection != null)
        {
            object?[] gate = { from.Connection, null };
            var gates = StaticField(Csf, "WorldSendGates")!;
            if ((bool)gates.GetType().GetMethod("TryGetValue")!.Invoke(gates, gate)! &&
                !SpinWait.SpinUntil(() => ((SemaphoreSlim)gate[1]!).CurrentCount == 1, 5000)) throw new TimeoutException("world send");
        }
        if (!from.Steam) FlushTcp(from);
    }
    static void Relay(Peer from, Peer to, Func<string, bool> pass)
    {
        Settle(from);
        var lines = Drain(from, from.Host ? "202" : "101").Where(l => l.StartsWith("CSF", StringComparison.Ordinal)).ToArray();
        if (!from.Host) requestsSent += lines.Count(l => l.StartsWith("CSFJ", StringComparison.Ordinal));
        Send(from, to, lines.Where(pass).ToArray());
    }
    // One way, in fixture milliseconds. Each direction keeps its order.
    static int lagMs;
    static readonly Dictionary<Peer, Queue<(long Due, string Line)>> onTheWay = new();
    static void Send(Peer from, Peer to, string[] lines)
    {
        if (!onTheWay.TryGetValue(from, out var road)) onTheWay[from] = road = new();
        foreach (var line in lines) road.Enqueue((skewMs + lagMs, line));
        var due = new List<string>();
        while (road.TryPeek(out var next) && next.Due <= skewMs) due.Add(road.Dequeue().Line);
        if (due.Count != 0) Receive(to, due.ToArray(), to.Host ? to.Connection : null, to.Host ? 2 : 1);
    }
    static void Tick(Peer seat) { Use(seat); ((CoopSyncFixes)frameHost).OnFrameUpdate(1.0 / 60); }
    static void Step(int ms)
    {
        skewMs += ms;
        Tick(apartHost); Relay(apartHost, apartGuest, toGuest);
        Tick(apartGuest); Relay(apartGuest, apartHost, toHost);
        Relay(apartHost, apartGuest, toGuest);
    }
    static bool Open() { Use(apartGuest); return (bool)Call(Csf, "WireConsumeReady", apartGuest.Net)!; }
    static object Join()
    {
        object?[] found = { apartGuest.Net, null };
        var joins = StaticField(Csf, "WorldJoins")!;
        joins.GetType().GetMethod("TryGetValue")!.Invoke(joins, found);
        return found[1]!;
    }
    // Returns the virtual milliseconds until the guest's activation is complete, or -1.
    static int Meet(int limitMs = 3000)
    {
        for (int ms = 0; ms <= limitMs; ms += 50) { if (Open() && (bool)GetField(Join(), "Complete")!) return ms; Step(50); }
        return -1;
    }
    static void Pass(int seconds) { for (int i = 0; i < seconds * 2; i++) Step(500); }

    // ---- lifts (NET13-LIFTA, audit C3) ----
    // The product's answer to the guest's own press on an ordinary lift of the map it stands in. True lets the native activation run.
    const string LiftTrack = "10:13:20:44:4";
    static int liftPresses;
    static bool LiftRuns()
    {
        Use(apartGuest);
        var lift = Blank<dc.en.inter.elevator.SimpleElevator>();
        lift._level = apartGuest.Hero._level;
        lift.xLeft = 10; lift.xRight = 13; lift.yTop = 20; lift.yBottom = 44; lift.cWid = 4;
        liftPresses++;
        return (bool)Call(Csf, "TryAllowElevatorActivation", lift, apartGuest.Hero)!;
    }
    static bool HostElsewhere() => Csf.GetMethod("HostElsewhere", Static)?.Invoke(null, new object[] { apartGuest.Net, apartGuest.Hero._level }) is true;
    // The guest's own lift frame. It has to notice the host without a press as well, because it takes back unanswered starts.
    static object? LiftFrame()
    {
        Use(apartGuest);
        var pump = Csf.GetMethod("TryPumpElevators", Static)!;
        pump.Invoke(null, new object?[pump.GetParameters().Length]);
        object?[] found = { apartGuest.Net, null };
        var sessions = StaticField(Csf, "ElevatorSessions")!;
        sessions.GetType().GetMethod("TryGetValue")!.Invoke(sessions, found);
        return found[1];
    }
    static bool SeesHostAway(object? session) => session?.GetType().GetField("HostAway", Inst)?.GetValue(session) is true;
    static void LiftsAreOwn(string what)
    {
        bool away = SeesHostAway(LiftFrame());
        Check(away && LiftRuns() && HostElsewhere(), what + ": the guest's press runs the lift itself");
    }
    static void LiftsFollowHost(string what)
    {
        var session = LiftFrame();
        bool away = SeesHostAway(session) || HostElsewhere();
        // The first STATE of the returned host takes an empty lift over. It is not part of this fixture.
        if (session?.GetType().GetField("Taken", Inst)?.GetValue(session) is HashSet<string> taken) taken.Add(LiftTrack);
        Check(!away && !LiftRuns(), what + ": the host decides about the lift");
    }

    static void Together(bool steam)
    {
        (apartHost, apartGuest, _) = StartCachedRun(steam);
        Use(apartHost);
        PublishLevel(apartHost.Net, FloorId, 1);
        PublishLevel(apartHost.Net, AtticId, 2);
        hostRooms = BuildRooms(apartHost); guestRooms = BuildRooms(apartGuest);
        StandOnFloor();
        LiftsFollowHost("before the first activation");
        Check(Meet() >= 0 && Aborts == 0, "both players on the main map: the guest's activation completes");
        LiftsFollowHost("both players on the main map");
    }
    static void StandOnFloor(Func<RoomSet, Level>? place = null)
    {
        foreach (var (seat, rooms) in new[] { (apartHost, hostRooms), (apartGuest, guestRooms) })
        {
            Use(seat);
            var level = place == null ? rooms.Main : place(rooms);
            seat.Game.curLevel = seat.Hero._level = level;
            Rebuild(seat, level);
        }
    }
    static void ApartFor(int seconds, string what)
    {
        int aborts = Aborts, before = captures, sent = requestsSent;
        Pass(seconds);
        Check(Aborts == aborts && !Open(), $"{what}: {seconds} s apart, aborted joins={Aborts - aborts}, mob wire closed");
        Check(captures == before, $"{what}: full captures the host built for {requestsSent - sent} unanswerable requests={captures - before}");
        Check(requestsSent - sent <= seconds + 2, $"{what}: at most one request a second ({requestsSent - sent})");
        LiftsAreOwn(what);
    }
    static void MeetAgain(string what)
    {
        int ms = Meet();
        Check(ms >= 0 && ms <= 500 && Aborts == 0, $"{what}: activation completed {ms} ms after meeting");
        LiftsFollowHost(what);
    }

    static void GuestLeaves()
    {
        foreach (int door in new[] { 40, AtticDoor })
        {
            Walk(apartGuest, guestRooms.Rooms[door], door);
            ApartFor(150, "guest alone behind door " + door);
            Walk(apartHost, hostRooms.Rooms[door], door);
            MeetAgain("host follows through door " + door);
            Walk(apartGuest, guestRooms.Main, door); Walk(apartHost, hostRooms.Main, door);
            MeetAgain("both back on the main map");
        }
        Walk(apartGuest, guestRooms.Rooms[40], 40);
        ApartFor(130, "guest alone again");
        Walk(apartGuest, guestRooms.Main, 40);
        MeetAgain("guest returns to the host");
    }

    static void HostLeaves()
    {
        foreach (int door in new[] { 40, AtticDoor })
        {
            Walk(apartHost, hostRooms.Rooms[door], door);
            LiftsFollowHost("host behind door " + door + ", not announced yet");
            Step(50);
            LiftsAreOwn("host announced behind door " + door);
            ApartFor(150, "host alone behind door " + door);
            Walk(apartHost, hostRooms.Main, door);
            MeetAgain("host returns from door " + door);
        }
        Walk(apartHost, hostRooms.Rooms[41], 41);
        ApartFor(130, "host alone again");
        Walk(apartGuest, guestRooms.Rooms[41], 41);
        MeetAgain("guest follows the host");
    }

    static void Rift()
    {
        Walk(apartHost, hostRooms.Rift, null);
        Step(50);
        ApartFor(150, "host alone in the rift");
        Walk(apartHost, hostRooms.Main, null);
        MeetAgain("host returns from the rift");
        Walk(apartGuest, guestRooms.Rift, null);
        ApartFor(150, "guest alone in the rift");
        Walk(apartHost, hostRooms.Rooms[40], 40);
        ApartFor(130, "guest in the rift, host behind a door");
        Walk(apartHost, hostRooms.Main, 40); Walk(apartGuest, guestRooms.Main, null);
        MeetAgain("guest returns from the rift");
        Walk(apartHost, hostRooms.Rift, null); Walk(apartGuest, guestRooms.Rift, null);
        Step(50);
        Expires("both in a rift with different seeds");
    }

    // Continue in the middle of a floor. Both seats read the same save, so every room is equal, and no level was generated:
    // the host has no graph for a snapshot. ChallengeSeedJoin's Checkpoint rows cover the main map alone.
    static readonly string Saved = new('c', 64);
    static bool sameSave = true;
    public static bool RestoredRoom(Level __0, ref string? __result)
    {
        var rooms = current!.Host ? hostRooms : guestRooms;
        bool restored = __0 != null && (ReferenceEquals(__0, rooms.Main) || ReferenceEquals(__0, rooms.Rift) || rooms.Rooms.ContainsValue(__0));
        __result = !restored ? null : current.Host || sameSave ? Saved : new string('d', 64);
        return false;
    }
    static void ForgetRoutes(params string[] tables)
    {
        foreach (string routes in tables)
        {
            var table = StaticField(Csf, routes)!;
            table.GetType().GetMethod("Remove", new[] { typeof(NetNode) })!.Invoke(table, new object[] { apartHost.Net });
        }
    }
    static void LoadSave(Func<RoomSet, Level>? place = null)
    {
        hostRooms = BuildRooms(apartHost); guestRooms = BuildRooms(apartGuest);
        guestRooms.Rift.map.seed = hostRooms.Rift.map.seed;
        Use(apartHost);
        foreach (string cache in new[] { "_cachedHostLevelGraphsByLevelId", "_cachedHostLevelSeedsByLevelId" })
            ((IDictionary)GetField(apartHost.Net, cache)!).Clear();
        ForgetRoutes("NativeRoutes", "NativeRouteGraphs");
        StandOnFloor(place);
    }
    static void Restored()
    {
        Stub(Mod.GetType("TwinCells.Pairs.PairNativeIO", true)!.GetMethod("RestoredCheckpoint", Static), nameof(RestoredRoom));
        LoadSave();
        MeetAgain("restored main map");
        var places = new (string Name, Level Host, Level Guest, int? Door)[]
        {
            ("room 40", hostRooms.Rooms[40], guestRooms.Rooms[40], 40),
            ("the attic", hostRooms.Rooms[AtticDoor], guestRooms.Rooms[AtticDoor], AtticDoor),
            ("the rift", hostRooms.Rift, guestRooms.Rift, null),
        };
        foreach (var place in places)
        {
            int before = captures;
            Walk(apartHost, place.Host, place.Door); Walk(apartGuest, place.Guest, place.Door);
            MeetAgain("both in " + place.Name + " after Continue");
            Check(captures - before == 1, $"{place.Name}: one snapshot serves the whole exchange ({captures - before})");
            int aborts = Aborts;
            Pass(130);
            Check(Aborts == aborts && Open(), place.Name + ": 130 s together, no abort and the mob wire stays open");
            Walk(apartHost, hostRooms.Main, place.Door); Walk(apartGuest, guestRooms.Main, place.Door);
            MeetAgain("both back from " + place.Name);
        }
        Walk(apartGuest, guestRooms.Rooms[41], 41);
        ApartFor(130, "guest alone in a restored room");
        Walk(apartHost, hostRooms.Rooms[41], 41);
        MeetAgain("host follows into the restored room");
        Walk(apartHost, hostRooms.Main, 41); Walk(apartGuest, guestRooms.Main, 41);
        MeetAgain("both back again");
        sameSave = false;
        Walk(apartHost, hostRooms.Rooms[40], 40); Walk(apartGuest, guestRooms.Rooms[40], 40);
        Step(50);
        Expires("both in a room of two different saves");
    }

    // Continue of a save that was made inside such a room. The process has not been on the main map yet, so the host's route
    // table has no root. The root is recovered from frozen graphs only, and a Continue has none.
    static int roomWalks;
    public static void CountRoomWalk() { if (current!.Host) roomWalks++; }
    static void RestoredInRoom()
    {
        foreach (string walk in new[] { "NativeMapFamily", "DescribeRouteMap" })
            Hooks.Patch(Csf.GetMethod(walk, Static), prefix: new HarmonyMethod(typeof(ChallengeSeedJoin), nameof(CountRoomWalk)));
        // A generated floor first: with its graphs the recovery still finds the way into the room.
        Walk(apartHost, hostRooms.Rooms[40], 40); Walk(apartGuest, guestRooms.Rooms[40], 40);
        MeetAgain("both in room 40 of a generated floor");
        ForgetRoutes("NativeRoutes");
        Step(50);
        object?[] table = { apartHost.Net, null };
        var routes = StaticField(Csf, "NativeRoutes")!;
        routes.GetType().GetMethod("TryGetValue")!.Invoke(routes, table);
        Check((bool)GetField(table[1]!, "Recovered")! && ReferenceEquals(GetField(table[1]!, "Root"), hostRooms.Main.map) &&
            ((ICollection)GetField(table[1]!, "Edges")!).Count == 1, "a lost route table is recovered from the frozen graphs");

        Stub(Mod.GetType("TwinCells.Pairs.PairNativeIO", true)!.GetMethod("RestoredCheckpoint", Static), nameof(RestoredRoom));
        foreach (var (name, door, place) in new (string, int?, Func<RoomSet, Level>)[]
            { ("room 40", 40, r => r.Rooms[40]), ("the attic", AtticDoor, r => r.Rooms[AtticDoor]), ("the rift", null, r => r.Rift) })
        {
            LoadSave(place);
            MeetAgain($"Continue inside {name}");
            int aborts = Aborts;
            roomWalks = 0;
            Pass(130);
            Check(Aborts == aborts && Open(), $"{name}: 130 s together after Continue, no abort and the mob wire stays open");
            Check(roomWalks == 0, $"{name}: the host walked the rooms of the floor {roomWalks} times in 260 frames");
            Walk(apartHost, hostRooms.Main, door); Walk(apartGuest, guestRooms.Main, door);
            MeetAgain("both leave " + name);
            Walk(apartHost, place(hostRooms), door); Walk(apartGuest, place(guestRooms), door);
            MeetAgain("both back in " + name);
        }
    }

    static void RoomChanges()
    {
        int captured = captures;
        void Part(string what) { int aborts = Aborts; Pass(70); Check(Aborts == aborts && !Open(), what + ": 70 s, no abort"); }
        Walk(apartGuest, guestRooms.Rooms[40], 40); Part("guest 40, host main");
        Walk(apartHost, hostRooms.Rooms[41], 41); Part("guest 40, host 41");
        Walk(apartHost, hostRooms.Main, 41); Part("guest 40, host main again");
        Walk(apartHost, hostRooms.Rooms[41], 41); Part("guest 40, host 41 again");
        Walk(apartGuest, guestRooms.Main, 40); Part("guest main, host 41");
        Walk(apartGuest, guestRooms.Rooms[AtticDoor], AtticDoor); Part("guest attic, host 41");
        ApartFor(125, "guest attic, host 41, one more unbroken wait");
        Check(captures == captured, $"no capture over the room changes ({captures - captured})");
        Walk(apartGuest, guestRooms.Main, AtticDoor); Walk(apartGuest, guestRooms.Rooms[41], 41);
        MeetAgain("the players meet in room 41");
    }

    // The host is gone after its snapshot was sent. part = the last control of the exchange the host still answers.
    static void HostLeavesMidway(string part)
    {
        Walk(apartGuest, guestRooms.Rooms[40], 40);
        Pass(1);
        toHost = part == "ACCEPT" ? l => !l.StartsWith("CSFJDONE|", StringComparison.Ordinal) : l => !l.StartsWith("CSFJREADY|", StringComparison.Ordinal);
        Walk(apartHost, hostRooms.Rooms[40], 40);
        string field = part == "ACCEPT" ? "Accepted" : "ManifestApplied";
        for (int i = 0; i < 40 && !(bool)GetField(Join(), field)!; i++) Step(50);
        object started = Join();
        Use(apartHost);
        Check((bool)GetField(started, field)! && !Open() && (bool)Call(Csf, "HostJoinLeasePending", apartHost.Net)! == (part == "ACCEPT"),
            $"{part}: the snapshot arrived and the exchange is not finished");
        toHost = _ => true;
        Walk(apartHost, hostRooms.Main, 40);
        Step(50);
        ApartFor(150, part + ": host left before FINISH");
        Check(evictions == 0, $"{part}: the host's join lease evicted the guest {evictions} times");
        Use(apartHost);
        Check(!(bool)Call(Csf, "HostJoinLeasePending", apartHost.Net)!, part + ": no join lease holds the host's doors");
        Use(apartGuest);
        Check(!(bool)Call(Csf, "HoldJoiningTransition", Blank<dc.cine.LevelTransition>())!, part + ": no unfinished join holds the guest's doors");
        Walk(apartHost, hostRooms.Rooms[40], 40);
        MeetAgain(part + ": host comes back");
    }

    // Nothing may hide a join that really failed. Each of these ends at the old 120 s limit.
    static void Expires(string what, bool late = false)
    {
        int aborts = Aborts;
        Pass(late ? 118 : 119);
        bool early = Aborts != aborts;
        LiftsFollowHost(what);
        Pass(4);
        Check(!early && Aborts == aborts + 1, $"{what}: the 120 s limit still ends the join (early={early}, aborts={Aborts - aborts})");
    }
    static void SilentHost()
    {
        toHost = _ => false;
        Walk(apartGuest, guestRooms.Rooms[40], 40); Walk(apartHost, hostRooms.Rooms[40], 40);
        Step(50);
        Expires("host announced in the same room and silent");
    }
    static void Mismatch(string kind)
    {
        // The host's floor is another world: another seed, another level, or a room this guest's floor does not have.
        hostRooms = kind == "seed" ? BuildRooms(apartHost, FloorSeed + 7) : kind == "level" ? BuildRooms(apartHost, id: "OtherCastle") :
            BuildRooms(apartHost, doors: new[] { 40, 77 });
        Use(apartHost);
        PublishLevel(apartHost.Net, hostRooms.Main.map.id.ToString(), 3);
        apartHost.Game.curLevel = apartHost.Hero._level = hostRooms.Main;
        Rebuild(apartHost, hostRooms.Main);
        if (kind == "room") Walk(apartHost, hostRooms.Rooms[77], 77);
        Step(50);
        Expires(kind + " mismatch, guest on the main map");
        if (kind == "room") return;
        Walk(apartGuest, guestRooms.Rooms[40], 40);
        Step(50);
        Expires(kind + " mismatch, guest in a side room");
    }
    static void LateJoin(bool steam)
    {
        StartLateJoin(steam, 40);
        toHost = _ => false; // the transfer never starts
        Step(50);
        Check(!(bool)GetField(Join(), "ActivationOnly")!, "a late join is pending while the host is in a side room");
        Expires("late join that never completes", late: true);
    }
    // The host plays alone, in a side room or on the main map. The guest connects and stands in the lobby.
    static void StartLateJoin(bool steam, int? door = null)
    {
        apartHost = NewPeer("host", true, steam, 0);
        var descriptor = Commit(apartHost, resume: false);
        RunLaunchCoordinator.MarkLocalLoading(1, "host_load");
        RunLaunchCoordinator.MarkLocalPlaying("PrisonStart");
        LobbySession._inActualRun = true;
        PublishLevel(apartHost.Net, FloorId, 1);
        hostRooms = BuildRooms(apartHost);
        apartHost.Game.curLevel = apartHost.Hero._level = hostRooms.Main;
        Rebuild(apartHost, hostRooms.Main);
        if (door is { } side) Walk(apartHost, hostRooms.Rooms[side], side);
        apartGuest = NewPeer("guest", false, steam, 0);
        guestRooms = BuildRooms(apartGuest);
        apartGuest.Game.curLevel = apartGuest.Hero._level = guestRooms.Main;
        Connect(apartHost, apartGuest);
        Receive(apartGuest, ["RUNCOMMIT|" + GetField(apartHost.Net, "_cachedHostRunCommitPayload"),
                             "RUNEXEC|" + GetField(apartHost.Net, "_cachedHostRunExecutePayload")], null, 1);
        RunLaunchCoordinator.MarkLocalLoading(1, "guest_load");
        RunLaunchCoordinator.MarkLocalPlaying("PrisonStart");
        Check(descriptor.Sequence == 1, "the guest reads the host's run");
        BothHaveTokens();
    }
    // The handshake lines of this fixture have no extension tail. A build without these tokens ignores the bits.
    static void BothHaveTokens()
    {
        object all = Enum.ToObject(Mod.GetType("TwinCells.Network.Extension113", true)!, 0x7FF);
        SetField(apartGuest.Net, "_hostExtensions", all);
        SetField(apartHost.Connection!, "Extensions", all);
    }

    // ---- waits that are allowed (NET13-GAMEFIX D1) ----
    static void Waits(int seconds, string what, bool asks = true)
    {
        int aborts = Aborts, sent = requestsSent;
        Pass(seconds);
        Check(Aborts == aborts, $"{what}: {seconds} s, thrown out={Aborts - aborts}");
        Check(asks ? requestsSent - sent <= seconds + 2 : requestsSent == sent, $"{what}: requests={requestsSent - sent}");
    }
    // The host answers every request as long as he cannot take the guest in. He joins as soon as the host can.
    static void HostBusy(bool steam)
    {
        StartLateJoin(steam);
        var scene = Blank<dc.GameCinematic>();
        apartHost.Game.curCine = scene;
        Step(50);
        Waits(200, "late join, the host watches a scene");
        apartHost.Game.curCine = null!; apartHost.Hero.life = 0;
        Waits(200, "late join, the host lies downed");
        apartHost.Hero.life = 100;
        Use(apartGuest);
        Check(Mod.GetType("CoopSyncFixes")?.GetMethod("WaitsForHostWorld", Any)?.Invoke(null, new object[] { apartGuest.Net }) is true, "the guest's lobby knows that the host is in a run");
        var level = apartHost.Hero._level;
        apartHost.Hero._level = null!;
        Waits(200, "late join, the host's game loads a level");
        var game = apartHost.Game; apartHost.Game = null!;
        Waits(200, "late join, the host is at the title");
        apartHost.Game = game; apartHost.Hero._level = level;
        // This PC stands still for two minutes, in its own level load or because the window is dragged.
        skewMs += 130000;
        Waits(5, "late join, the guest's own game stood still for 130 s");
        Check(GetField(Join(), "Header") != null, "the host is free again and his world arrives");
        LiftsFollowHost("late join");
    }
    // The same for a guest who stands in the world. His enemies come when the scene is over.
    static void HostScene()
    {
        BothHaveTokens();
        Walk(apartHost, hostRooms.Rooms[40], 40); Walk(apartGuest, guestRooms.Rooms[40], 40);
        apartHost.Game.curCine = Blank<dc.GameCinematic>();
        Step(50);
        Waits(200, "both in room 40, the host watches a scene");
        Check(!Open(), "the enemies are not shared during the scene");
        apartHost.Game.curCine = null!;
        MeetAgain("after the scene");
    }
    // The host has approved the join, and is busy before the guest's last word reaches him. His own 30 s for that word wait as well.
    static bool Leased() { Use(apartHost); return (bool)Call(Csf, "HostJoinLeasePending", apartHost.Net)!; }
    static void Accept()
    {
        Walk(apartHost, hostRooms.Main, 40); Walk(apartGuest, guestRooms.Rooms[40], 40);
        Pass(1);
        toHost = l => !l.StartsWith("CSFJDONE|", StringComparison.Ordinal);
        Walk(apartHost, hostRooms.Rooms[40], 40);
        for (int i = 0; i < 40 && !(bool)GetField(Join(), "Accepted")!; i++) Step(50);
        toHost = _ => true;
        Check(Leased() && !Open(), "the host has approved the join and waits for the guest");
    }
    static void AcceptThenBusy()
    {
        BothHaveTokens();
        Accept();
        apartHost.Game.curCine = Blank<dc.GameCinematic>();
        Waits(60, "approved, then the host watches a scene");
        apartHost.Game.curCine = null!; apartHost.Hero.life = 0;
        Waits(60, "approved, then the host lies downed");
        apartHost.Hero.life = 100;
        Check(evictions == 0, $"the host has not closed the guest's connection ({evictions})");
        int ms = Meet();
        Check(ms is >= 0 and <= 500 && !Leased(), $"the join is finished {ms} ms after the scene");

        Accept();
        apartHost.Game.curCine = Blank<dc.GameCinematic>();
        Pass(20);
        toHost = _ => false;
        Pass(28); int early = evictions;
        Pass(4);
        Check(early == 0 && evictions == 1 && !Leased(), $"a guest who falls silent during the scene still loses his place after 30 s (early={early}, closed={evictions})");
    }
    // The host's own way out waits until this join is over. He goes down in it, so he cannot finish the join either.
    static void AcceptThenLoad()
    {
        BothHaveTokens();
        Accept();
        apartHost.Game.curCine = Blank<dc.cine.LevelTransition>(); apartHost.Hero.life = 0;
        Pass(28); int early = evictions;
        Pass(4);
        Check(early == 0 && evictions == 1 && !Leased(), $"a level load of the host waits for a join for 30 s at most (early={early}, closed={evictions})");
    }
    // A scene of the guest himself: he meets his partner in it, and it begins between the host's approval and his own last word.
    static void GuestScene()
    {
        BothHaveTokens();
        foreach (bool approved in new[] { false, true })
        {
            string when = approved ? "a scene that begins after the approval" : "a scene on arrival";
            Walk(apartHost, hostRooms.Main, 40); Walk(apartGuest, guestRooms.Rooms[40], 40);
            Pass(1);
            if (approved) toHost = l => !l.StartsWith("CSFJDONE|", StringComparison.Ordinal);
            else apartGuest.Game.curCine = Blank<dc.GameCinematic>();
            Walk(apartHost, hostRooms.Rooms[40], 40);
            for (int i = 0; approved && i < 40 && !(bool)GetField(Join(), "Accepted")!; i++) Step(50);
            apartGuest.Game.curCine = Blank<dc.GameCinematic>();
            toHost = _ => true;
            Waits(200, "both in room 40, " + when + " of the guest");
            Check(evictions == 0 && !Leased(), $"{when}: the host neither closes the connection ({evictions}) nor keeps his doors shut");
            apartGuest.Game.curCine = null!;
            MeetAgain("after " + when);
        }
        // The level transition of an arrival is no such scene, and the approval comes while it still runs.
        Walk(apartHost, hostRooms.Main, 40); Walk(apartGuest, guestRooms.Main, 40);
        MeetAgain("both back on the main map");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Pass(1);
        apartGuest.Game.curCine = Blank<dc.cine.LevelTransition>();
        Walk(apartHost, hostRooms.Rooms[40], 40);
        MeetAgain("the guest's arrival fades in");
        apartGuest.Game.curCine = null!;
    }
    // The world is here, and only the guest's own save slots hold the start (TryClaimClientAutoStartLocked). He asks for nothing then.
    static void SaveSlots()
    {
        StartLateJoin(false);
        apartHost.Game.curCine = Blank<dc.GameCinematic>();
        apartGuest.Game.curLevel = apartGuest.Hero._level = null!;
        LobbySession._multiplayerSaveMenuKind = LobbySession.MultiplayerSaveMenuKind.MultiplayerSlots;
        Waits(150, "late join, the host watches a scene and the guest looks at his save slots");
        apartHost.Game.curCine = null!;
        for (int i = 0; i < 40 && GetField(Join(), "Manifest") == null; i++) Step(50);
        Check(GetField(Join(), "Header") != null && GetField(Join(), "Graph") != null && GetField(Join(), "Manifest") != null, "the host's world is here");
        Waits(300, "the guest stays with his save slots", asks: false);
        LobbySession._multiplayerSaveMenuKind = LobbySession.MultiplayerSaveMenuKind.None;
        int aborts = Aborts;
        Pass(118); bool early = Aborts != aborts;
        Pass(4);
        Check(!early && Aborts == aborts + 1, $"he has closed them and the start fails: the 120 s limit still ends the join (early={early}, aborts={Aborts - aborts})");
        apartGuest.Game.curLevel = apartGuest.Hero._level = guestRooms.Main;
        LiftRuns();
    }
    // The state line of the guest's lobby. The offer of the host's options keeps its revision during a run, and the return to the lobby makes a new one.
    static void LobbySays(string key, string what)
    {
        Use(apartGuest);
        // The base build has this one line for every guest.
        var said = Mod.GetType("LobbyUiView", true)!.GetMethod("WaitKey", Any)?.Invoke(null, null) as string ?? "waitHost";
        Check(said == key, $"{what}: the guest's lobby says {said}");
    }
    static void HostOffers(int revision) =>
        Receive(apartGuest, [TwinCells.Difficulty.CoopDifficultyRules.EncodeOptions(new(revision, 0, TwinCells.Difficulty.CoopDifficulty.Normal, 0, TwinCells.Difficulty.CoopDifficulty.Unset))], null, 1);
    // The product's own word to a guest who connects during the run (LobbySession.NotifyRemoteConnected): the offer, and before it the
    // launch mode, if the host has no pair progress. It comes through the guest's reader, whose door is closed while he has pair progress on.
    static void HostGreets(bool hostPair, PendingLaunchAction action = PendingLaunchAction.NewGame)
    {
        bool guestPair = pairSelected;
        pairSelected = hostPair;
        Use(apartHost);
        SetField(TwinCells.Difficulty.CoopDifficultyHooks.Session, "_revision", 5);
        SetField(TwinCells.Difficulty.CoopDifficultyHooks.Session, "_run", TwinCells.Difficulty.CoopDifficulty.Normal);
        RunLaunchCoordinator.SetPendingLaunchIntent(action, false, false);
        Drain(apartHost, "202");
        Call(Lobby, "PublishLobbyDifficulty", true);
        Settle(apartHost);
        var lines = Drain(apartHost, "202").SelectMany(l => l.Split('\n')).ToArray();
        string said = string.Join(",", lines.Select(l => l.Split('|')[0]));
        Check(said == (hostPair ? "COPTS" : "LAUNCHMODE,COPTS"), $"the host's word to a guest who connects during {(hostPair ? "a pair run" : "an ordinary run, " + action)}: {said}");
        pairSelected = guestPair;
        Receive(apartGuest, lines, null, 1);
    }
    public static bool NoCoopId(ref string? __result) { __result = null; return false; }
    public static bool NoSave(ref bool __result, ref string __0) { __result = false; __0 = ""; return false; }
    static bool pairSelected;
    public static bool PairSelected(ref bool __result) { __result = pairSelected; return false; }
    // A pair run takes nobody in after its start. The guest's own exchange says so on this PC, without a word of the host.
    static void PairLobby(bool steam)
    {
        Stub(typeof(TwinCells.Pairs.PairMode).GetProperty("Enabled", Any)!.GetMethod, nameof(PairSelected));
        Stub(typeof(MUser).GetMethod("GetCurrentCoopId", Any), nameof(NoCoopId));
        Stub(Lobby.GetMethod("HasLocalContinueSaveState", Any), nameof(NoSave));
        FieldOf(Lobby, "_hostDifficultyLoaded").SetValue(null, true); // no settings file here
        StartLateJoin(steam);
        SetField(apartGuest.Net, "_remoteDifficulty", new TwinCells.Difficulty.CoopDifficultySession());
        HostOffers(5);
        LobbySays("hostJoin", "an ordinary run");
        // His game has started again, so pair progress is off until he turns it on.
        var link = Activator.CreateInstance(typeof(NetNode).GetNestedType("PairLink", Any)!, Inst, null, new object?[] { null }, null);
        SetField(apartGuest.Net, "_pairLink", link);
        LobbySays("hostPlays", "a pair run, and the guest has not turned pair progress on yet");
        pairSelected = true; LobbySays("hostPlays", "and now he has"); pairSelected = false;
        SetField(apartGuest.Net, "_pairLink", null); SetField(apartGuest.Net, "_declinedPairNonce", "nonce");
        LobbySays("hostPlays", "the guest has declined the pair");
        SetField(apartGuest.Net, "_declinedPairNonce", null); pairSelected = true;
        // The guest's own worker, which StartPair makes, waits for a pair offer that a host in an ordinary slot never sends.
        using (var held = new ManualResetEventSlim())
        {
            var alone = Activator.CreateInstance(typeof(NetNode).GetNestedType("PairLink", Any)!, Inst, null, new object?[] { null }, null)!;
            SetField(alone, "Worker", new TwinCells.Pairs.PairWorker(() => { held.Wait(); throw new OperationCanceledException(); }, _ => { }));
            void Again()
            {
                SetField(apartGuest.Net, "_pairLink", alone); SetField(apartGuest.Net, "_remoteLobbyLaunchMode", null);
                SetField(apartGuest.Net, "_remoteDifficulty", new TwinCells.Difficulty.CoopDifficultySession());
            }
            // He came back into a pair run. The first words of the host wait until his game has loaded its level.
            Again(); LobbySays("hostPlays", "pair progress is on, and the host has not said a word yet");
            HostGreets(hostPair: true); LobbySays("hostPlays", "a pair run, and the host's pair offer is still on its way");
            Again(); HostGreets(hostPair: false); LobbySays("hostSlot", "pair progress is on, and the host has started an ordinary run");
            Waits(900, "guest with pair progress on, the host plays an ordinary run", asks: false);
            HostGreets(hostPair: false); LobbySays("hostSlot", "after a quarter of an hour of it");
            // Nobody can join this one, with or without pair progress (LobbySession.HostContinuesAloneLocked).
            Again(); HostGreets(hostPair: false, PendingLaunchAction.LoadSave); LobbySays("hostSave", "pair progress is on, and the host continues the save of his slot");
            HostOffers(6); LobbySays("waitHost", "the host has left his save and is back in his lobby");
            Again(); HostOffers(5);
            held.Set();
        }
        pairSelected = false; SetField(apartGuest.Net, "_pairLink", link);
        Waits(900, "guest in the lobby of a running pair run", asks: false);
        HostOffers(5); LobbySays("hostPlays", "after a quarter of an hour");
        HostOffers(6); LobbySays("waitHost", "the host is back in his lobby");
        // The host is back in the lobby. Nobody has started anything yet.
        var game = apartHost.Game; apartHost.Game = null!;
        Waits(300, "both back in the lobby", asks: false);
        apartHost.Game = game;
        // He keeps his own slots. The host's run still takes nobody in.
        SetField(apartGuest.Net, "_pairLink", null); SetField(apartGuest.Net, "_declinedPairNonce", "nonce");
        Waits(300, "guest who declined the pair", asks: false);
        SetField(apartGuest.Net, "_declinedPairNonce", null);
        toHost = _ => false;
        Step(50);
        Expires("an ordinary run again, and a host who never answers", late: true);
    }

    static void Restart()
    {
        Walk(apartGuest, guestRooms.Rooms[40], 40);
        ApartFor(100, "guest alone before a restart");
        SetField(apartGuest.Net, "_restartPending", 1); SetField(apartHost.Net, "_restartPending", 1);
        int aborts = Aborts;
        Pass(40);
        Check(Aborts == aborts, "a restart that begins while apart: no abort");
        SetField(apartGuest.Net, "_restartPending", 0); SetField(apartHost.Net, "_restartPending", 0);
        hostRooms = BuildRooms(apartHost); guestRooms = BuildRooms(apartGuest);
        StandOnFloor();
        MeetAgain("the restarted floor");
        Walk(apartHost, hostRooms.Rooms[41], 41);
        ApartFor(130, "host alone after the restart");
    }
    // The transport decides that a host is gone (Steam after 30 s without data, TCP when its socket fails). While the players
    // are apart the join limit does not do it, as it does not while they are together.
    static void SilentApart()
    {
        Walk(apartHost, hostRooms.Rooms[40], 40);
        Step(50);
        toGuest = toHost = _ => false;
        Pass(200);
        Check(Aborts == 0 && !Open(), "200 s without a line from a connected host in another room: no join limit");
        toGuest = toHost = _ => true;
        Walk(apartHost, hostRooms.Main, 40);
        MeetAgain("the host is heard again on the main map");
    }
    static void Disconnect()
    {
        Walk(apartHost, hostRooms.Rooms[40], 40);
        Step(50);
        Pass(60);
        ((IDictionary)GetField(apartHost.Net, apartHost.Steam ? "_steamClients" : "_clients")!).Remove(2);
        Use(apartGuest);
        CallOn(apartGuest.Net, "CleanupClient"); // the end of both guest readers when the host is gone
        Drain(apartGuest, "101");
        for (int i = 0; i < 150; i++) { skewMs += 1000; Tick(apartHost); Tick(apartGuest); }
        var queue = (IDictionary)StaticField(Pump, "_criticalCoalescedActions")!;
        Check(queue.Contains("net:remote-disconnected") && !queue.Contains(AbortKey) && Aborts == 0,
            "the link is lost while apart: the disconnect ends the session, not the join limit (" + string.Join(",", queue.Keys.Cast<string>()) + ")");
        Check(!Drain(apartGuest, "101").Any(l => l.StartsWith("CSFJ", StringComparison.Ordinal)), "no world request after the disconnect");
        object?[] kept = { apartHost.Net, null };
        var retries = StaticField(Csf, "WorldRetries")!;
        Check(!(bool)retries.GetType().GetMethod("TryGetValue")!.Invoke(retries, kept)! || ((IList)kept[1]!).Count == 0,
            "the host forgot the declined request of the lost connection");
    }

    // With "Sync mobs" off the guest's registry does not follow it through a door, so there is no lift session in the side room.
    public static bool MobsOff(ref bool __result) { __result = false; return false; }
    static void NoMobSync()
    {
        Walk(apartGuest, guestRooms.Rooms[40], 40);
        for (int i = 0; i < 5; i++) Step(50);
        Check(LiftRuns() && HostElsewhere(), "guest behind a door, mob sync off: the guest's press runs the lift itself");
        Walk(apartHost, hostRooms.Rooms[40], 40);
        for (int i = 0; i < 5; i++) Step(50);
        Check(!LiftRuns() && !HostElsewhere(), "the host is there as well: he decides");
    }

    // ---- the host's room marker ----
    // ModEntry sends ZROOM when the native level changes. The mob registry, and with it the announcement, waits for the end of the door's
    // cinematic. Both seats share one ModEntry here, so the guest's own marker is put back after the host has sent his.
    static (object? Level, object? Token) guestMarker;
    static void Mark(Peer seat)
    {
        Use(seat);
        CallOn(entry, "SendCurrentRoomTarget", true);
        if (seat.Host) { SetField(entry, "_localLastDoorMarkerLevelId", guestMarker.Level); SetField(entry, "_localLastDoorMarkerToken", guestMarker.Token); }
        else guestMarker = (GetField(entry, "_localLastDoorMarkerLevelId"), GetField(entry, "_localLastDoorMarkerToken"));
        Settle(seat);
        var lines = Drain(seat, seat.Host ? "202" : "101").Where(l => l.StartsWith("ZROOM|", StringComparison.Ordinal) || l.StartsWith("CSF", StringComparison.Ordinal)).ToArray();
        if (lines.Count(l => l[0] == 'Z') != 1) throw new Exception("room markers: " + string.Join(" ", lines.Where(l => l[0] == 'Z')));
        Send(seat, seat.Host ? apartGuest : apartHost, lines);
    }
    static void RoomMarker()
    {
        Entry.GetProperty("Instance")!.GetSetMethod(true)!.Invoke(null, new[] { entry });
        Mark(apartGuest);
        LiftsFollowHost("no marker of the host yet");
        Mark(apartHost);
        LiftsFollowHost("both markers name the main map");
        foreach (int door in new[] { 40, 41 })
        {
            Cross(apartHost, hostRooms.Rooms[door], door); Mark(apartHost);
            LiftsAreOwn("only the host's marker names room " + door);
            var probe = Csf.GetMethod("HostElsewhere", Static)?.CreateDelegate<Func<NetNode, Level, bool>>();
            Use(apartGuest);
            long bytes = !HostElsewhere() ? -1 : MeasureApart(probe!, apartGuest.Net, apartGuest.Hero._level);
            Check(bytes == 0, $"the marker's test allocates {bytes} bytes in 2000 frames");
            Arrive(apartHost); Pass(2);
            LiftsAreOwn("announced in room " + door + " as well");
            Cross(apartHost, hostRooms.Main, door); Mark(apartHost);
            LiftsAreOwn("his marker is back, his lifts are not");
            Arrive(apartHost);
            MeetAgain("host returns from door " + door);
        }
        // The guest leaves. Its own registry is not there yet either.
        Cross(apartGuest, guestRooms.Rooms[40], 40); Mark(apartGuest);
        Check(HostElsewhere() && LiftRuns(), "guest behind a door, before its own registry: the guest's press runs the lift itself");
        Cross(apartHost, hostRooms.Rooms[40], 40); Mark(apartHost);
        Check(!HostElsewhere(), "both markers name room 40");
        Arrive(apartGuest); Pass(2); Arrive(apartHost);
        MeetAgain("both in room 40");
        // What the marker does not decide.
        Cross(apartHost, hostRooms.Rooms[AtticDoor], null); Mark(apartHost);
        Check(!HostElsewhere(), "a marker with another level id waits for the announcement");
        Use(apartGuest); apartGuest.Net.ClearRemoteRoomMarkers();
        LiftsFollowHost("no marker any more");
        Cross(apartHost, hostRooms.Rooms[41], null); Mark(apartHost);
        Check(!HostElsewhere(), "two side rooms without stable tokens cannot be compared");
    }

    static void ApartCost()
    {
        Walk(apartHost, hostRooms.Rooms[40], 40);
        for (int i = 0; i < 10; i++) Step(500);
        Use(apartGuest);
        var apart = Csf.GetMethod("HostInOtherRoom", Static);
        var probe = apart?.CreateDelegate(System.Linq.Expressions.Expression.GetFuncType(typeof(NetNode), Join().GetType(), typeof(bool)));
        long bytes = -1;
        if (probe != null)
        {
            var measure = typeof(ChallengeSeedJoin).GetMethod(nameof(MeasureApart), Static)!.MakeGenericMethod(Join().GetType());
            bytes = (long)measure.Invoke(null, new object[] { probe, apartGuest.Net, Join() })!;
        }
        Check(bytes == 0, $"the guest's per-frame test allocates {bytes} bytes in 2000 frames");
        var lifts = Csf.GetMethod("HostElsewhere", Static)?.CreateDelegate<Func<NetNode, Level, bool>>();
        bytes = lifts == null ? -1 : MeasureApart(lifts, apartGuest.Net, apartGuest.Hero._level);
        Check(bytes == 0, $"the lift's test allocates {bytes} bytes in 2000 frames");
    }
    static long MeasureApart<T>(Func<NetNode, T, bool> probe, NetNode net, T join)
    {
        for (int i = 0; i < 200; i++) if (!probe(net, join)) throw new Exception("not apart");
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++) probe(net, join);
        return GC.GetAllocatedBytesForCurrentThread() - bytes;
    }

    public static int RunSeparated(bool steam, string scenario)
    {
        log = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(Lines).CreateLogger();
        try
        {
            Install(log);
            Properties(typeof(Room), "isZChild zLinks");
            Properties(typeof(RoomLink), "id map");
            Properties(typeof(Game), "subLevels");
            Properties(typeof(dc.libs.Process), "children");
            Properties(typeof(dc.en.inter.Elevator), "xLeft xRight yTop yBottom cWid");
            // After the proxy accessors: a body compiled earlier could have inlined their native readers.
            MoveJoinClock();
            Hooks.Patch(Mobs.GetMethod("ComputeLevelIdentityToken", Static), postfix: new HarmonyMethod(Csf, "SaltBranchIdentity"));
            Hooks.Patch(Mobs.GetMethod("DoesLevelMatchCurrentIdentityLocked", Static), prefix: new HarmonyMethod(Csf, "MatchTrackedNativeLevel"));
            Hooks.Patch(Mobs.GetMethod("RebuildMobArray", Static), prefix: new HarmonyMethod(Csf, "RejectInactiveRebuild"));
            Hooks.Patch(Csf.GetMethod("CaptureWorld", Static), prefix: new HarmonyMethod(typeof(ChallengeSeedJoin), nameof(CountCapture)));
            Stub(typeof(NetNode).GetMethod(steam ? "CleanupHostSteamClient" : "CleanupHostClient", Inst), nameof(CountEviction));
            if (scenario == "NoMobSync") Stub(typeof(MultiplayerSettingsStorage).GetProperty("EnableMobsSync")!.GetMethod, nameof(MobsOff));
            FieldOf(Csf, "ElevatorModuleInitialized").SetValue(null, true);
            Reset();
            Call(Coordinator, "Initialize", log);
            if (scenario == "LateJoin") LateJoin(steam);
            else if (scenario == "HostBusy") HostBusy(steam);
            else if (scenario == "SaveSlots") SaveSlots();
            else if (scenario == "PairLobby") PairLobby(steam);
            else
            {
                Together(steam);
                switch (scenario)
                {
                    case "GuestLeaves": GuestLeaves(); break;
                    case "HostLeaves": HostLeaves(); break;
                    case "Rift": Rift(); break;
                    case "Restored": Restored(); break;
                    case "RestoredInRoom": RestoredInRoom(); break;
                    case "RoomChanges": RoomChanges(); break;
                    case "HeaderThenGone": HostLeavesMidway("READY"); break;
                    case "AcceptThenGone": HostLeavesMidway("ACCEPT"); break;
                    case "SilentHost": SilentHost(); break;
                    case "SeedMismatch": Mismatch("seed"); break;
                    case "LevelMismatch": Mismatch("level"); break;
                    case "RoomMismatch": Mismatch("room"); break;
                    case "Restart": Restart(); break;
                    case "SilentApart": SilentApart(); break;
                    case "Disconnect": Disconnect(); break;
                    case "HostScene": HostScene(); break;
                    case "GuestScene": GuestScene(); break;
                    case "AcceptThenBusy": AcceptThenBusy(); break;
                    case "AcceptThenLoad": AcceptThenLoad(); break;
                    case "NoMobSync": NoMobSync(); break;
                    case "RoomMarker": RoomMarker(); break;
                    case "Cost": ApartCost(); break;
                    default: throw new ArgumentException(scenario);
                }
            }
            Check(!Lines.Has("Rejecting world join"), "no world control was rejected");
            Check(liftPresses > 0 && !Lines.Has("elevator callback failed"), $"{liftPresses} lift presses without an error");
        }
        catch (Exception error)
        {
            Check(false, "fixture error " + error);
            foreach (var line in Lines.Lines.Where(l => !l.Contains("[MobSync", StringComparison.Ordinal)).TakeLast(30)) Console.WriteLine("    log " + line);
        }
        Console.WriteLine($"separated rooms {(steam ? "Steam" : "TCP")} {scenario} passed={passed} failed={failed}");
        return failed;
    }
}
