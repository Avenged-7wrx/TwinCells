using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using dc.en;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Network;
using HarmonyLib;
using Steamworks;
using TwinCells.Network;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Move = NetNode.MobMoveSnapshot;
using State = NetNode.MobStateSnapshot;

// Codec, budget, dictionary, epoch gate and mailbox of MOBMOVE2 / MOBANIM2 (docs/protocol-113.md, B55). The nodes come
// from RestartFixture without a transport. The native actors behind the host queue are stubs.
public static class MobMove2Checks
{
    const string Header = "MOBEPOCH|0000000000000007|", Next = "MOBEPOCH|0000000000000008|", Gone = "MOBEPOCH|0000000000000009|";
    const string GoldenAnim = "MOBANIM2|1|0|1000|cnVu";
    const string GoldenMove = "MOBMOVE2|AQEAACgAAAAAAAACAEAGAADg////AQACAP8AAAEHAwA=";
    static readonly Type Csf = typeof(CoopSyncFixes);
    static readonly Harmony Hooks = new("TwinCells.Offline.MobMove2");
    static readonly string Run = new('a', 32), Nonce = new('b', 32);
    static long now = Stopwatch.GetTimestamp();
    static int passed, failed;

    static void Check(bool ok, string name)
    {
        if (ok) passed++; else failed++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
    }
    static object Get(object obj, string name) => AccessTools.Field(obj as Type ?? obj.GetType(), name).GetValue(obj is Type ? null : obj)!;
    static void Set(object obj, string name, object? value) => AccessTools.Field(obj as Type ?? obj.GetType(), name).SetValue(obj is Type ? null : obj, value);
    static object New(string name) => Activator.CreateInstance(AccessTools.Inner(Csf, name), true)!;
    static long Count(string name) => (long)Get(Csf, "Wire" + name);

    // ---- one live ticket ----
    static object Ticket(ulong index)
    {
        var ticket = Activator.CreateInstance(AccessTools.Inner(Csf, "WireTicket"), Run, (long)index, 3, 40, Nonce)!;
        Set(ticket, "Index", index);
        Set(ticket, "Transfer", (long)index);
        return ticket;
    }
    static object Authority(ulong index)
    {
        var auth = New("WireAuthority");
        Set(auth, "RunNonce", Run); Set(auth, "Generation", 3); Set(auth, "Floor", 40); Set(auth, "Epoch", (long)index);
        return auth;
    }
    static void Adopt(object state, ulong index)
    {
        Set(state, "Expected", Authority(index));
        Set(state, "ClientTicket", Ticket(index));
    }
    static object Admit(NetNode node)
    {
        var state = New("WireState");
        void Link(string side, object connection)
        {
            var store = Get(Csf, side);
            Set(store.GetType().GetMethod("GetOrCreateValue")!.Invoke(store, [connection])!, "Nonce", Nonce);
        }
        if (node.IsHost)
        {
            // The whole chain of LiveHostPeer. Without a live peer the gate refuses every line, whatever it is.
            var guest = Guest = new NetNode.SteamClientConnection(new CSteamID(102), 2);
            guest.TryCompleteHandshake();
            ((IDictionary)Get(node, "_steamClients")).Add(2, guest);
            Link("HostConnections", guest);
            Set(state, "Host", Authority(7));
            var peer = New("WirePeer");
            Set(peer, "Ticket", Ticket(7)); Set(peer, "Open", true); Set(peer, "Connection", guest);
            ((IDictionary)Get(state, "Peers")).Add(2, peer);
        }
        else
        {
            Link("ClientConnections", node);
            Adopt(state, 7);
            Set(state, "ClientOpen", true);
        }
        var table = Get(Csf, "WireStates");
        AccessTools.Method(table.GetType(), "Add").Invoke(table, [node, state]);
        node.MotionClock = static () => now;
        return state;
    }
    static NetNode.SteamClientConnection Guest = null!;
    static Func<string, bool> classifier = null!;
    static readonly MethodInfo Inner = AccessTools.Method(Csf, "ClassifyWireInner");
    static void Classify(ref string line)
    {
        var arguments = new object[Inner.GetParameters().Length]; // the hook hub adds a counter slot
        arguments[0] = line;
        for (int i = 1; i < arguments.Length; i++) arguments[i] = 0;
        Inner.Invoke(null, arguments);
        line = (string)arguments[0];
    }
    static void Install()
    {
        Hooks.Patch(AccessTools.Method(typeof(NetNode), "TryHandleMobTrafficFastPath"), prefix: new HarmonyMethod(Csf, "KeepWireEventOrdered"));
        Hooks.Patch(AccessTools.Method(typeof(NetNode), "TryHandleMobTrafficLineCore"),
            prefix: new HarmonyMethod(Csf, "ValidateWireReceive"), postfix: new HarmonyMethod(Csf, "PreserveWireRelay"),
            finalizer: new HarmonyMethod(Csf, "ReleaseWireReceive"));
        foreach (var name in new[] { "ResolveSteamSendType", "IsDroppableTcpRealtimeLine", "IsRealtimeSteamLine" })
            Hooks.Patch(AccessTools.Method(typeof(NetNode), name), prefix: new HarmonyMethod(typeof(MobMove2Checks), nameof(Classify)));
        classifier = AccessTools.Method(typeof(NetNode), "IsDroppableTcpRealtimeLine").CreateDelegate<Func<string, bool>>();
    }
    static void Feed(NetNode node, params string[] lines) =>
        ReceiveProbeSink.Feed(node, (bool)Get(node, "_useSteamTransport"), string.Join('\n', lines) + "\n", null, 1);
    static int Drain(NetNode node)
    {
        int taken = 0;
        while (node.RunOneReceive(false) != null) taken++;
        return taken;
    }
    static List<Move> Take(NetNode node) => node.TryConsumeMobMoves(out var rows) ? rows : [];
    static List<Move> Late(NetNode node)
    {
        var rows = new List<Move>();
        node.TryConsumeLateMobAnims(rows);
        return rows;
    }
    static Move Row(int id, double x = 1, double time = 10, int slot = 0, int flags = 0, int frame = 0, double y = -2, int dir = 1,
        double dx = 0.5, double dy = -0.25) => Move2Wire.Row(id, x, y, dir, time, dx, dy, slot, flags, frame, 3);
    static string Wire(params Move[] rows) => Header + Move2Wire.Line(40, rows);
    static bool Reads(string payload) => MobMoveBinary.TryReadMoves(payload, new());
    static bool Names(string line) => MobMoveBinary.TryReadAnim(line.AsSpan(MobMoveBinary.AnimTag.Length), out _);
    static byte[] Raw(params Move[] rows) => Convert.FromBase64String(Move2Wire.Line(40, rows)[MobMoveBinary.MoveTag.Length..]);

    public static void Codec()
    {
        var gold = Row(42, 100, slot: 1, flags: MobMoveBinary.Loop | MobMoveBinary.Frame, frame: 3);
        Check(Move2Wire.Line(40, gold) == GoldenMove && Move2Wire.Anim(1, "run~0~1") == GoldenAnim &&
            Encoding.UTF8.GetByteCount(Header + GoldenMove + "\n") == 80 && MobMoveBinary.FramedBytes(1, 1) == 80, "golden 80 B move and definition");
        var row = Move2Wire.Read(GoldenMove, 40, 3).Single();
        Check(row is { Index: 42, Generation: 3, X: 100, Y: -2, Dir: 1, Time: 10, Dx: 0.5, Dy: -0.25, AnimSlot: 1, AnimFlags: 7, AnimFrame: 3, AnimTime: 10 } &&
            MobMoveBinary.TryReadAnim("1|0|1000|cnVu", out var run) && run is { Slot: 1, Group: "run", Payload: "run~0~1" }, "golden decode");

        // Offsets, positions, the i16 velocities with the preserved 1.5 branch, ties to even and the clock span.
        Move[] wide =
        [
            Row(40, 1e7, 1e7 - 60, y: -1e7, dir: -1, dx: 32767 / 1024d, dy: -32),
            Row(40 + 65535, 0.03125, 1e7 - 60 + 65535 / 1024d - 5, y: -0.09375, dir: 0, dx: 1.50001, dy: -1.50001, slot: 255, flags: 0),
            Row(41, 0.0625, 1e7 - 60 + 1 / 2048d, slot: 2, flags: 4, frame: 65535, dx: 1.5, dy: -1.5)
        ];
        var read = Move2Wire.Read(Move2Wire.Line(40, wide), 40, 3);
        Check(read.Count == 3 && read[0] is { X: 1e7, Y: -1e7, Dir: -1, Dx: 32767 / 1024d, Dy: -32, AnimSlot: 0 } &&
            read[1] is { Index: 65575, X: 0, Y: -0.125, Dir: 0, Dx: 1537 / 1024d, Dy: -1537 / 1024d, AnimSlot: 255, AnimFlags: 1 } &&
            read[2] is { X: 0.0625, Dx: 1.5, Dy: -1.5, AnimFlags: 5, AnimFrame: 65535 } && read[2].Time == read[0].Time &&
            Math.Abs(read[1].Time - wide[1].Time) <= 1 / 2048d, "round trip at every bound");
        Check(Move2Wire.Read(Move2Wire.Line(40, Row(41, time: 0), Row(42, time: 0)), 40, 3).All(x => x.Time == 0) &&
            Move2Wire.Read(Move2Wire.Line(40, Row(41, time: 1e-9)), 40, 3).Single().Time == 1 / 1024d, "untimed batch, positive time stays positive");

        bool Refuses(int floor, params Move[] rows) => !MobMoveBinary.TryBuildMovesLine(rows, floor, out var line) && line == null;
        var ok = Row(42);
        Check(Refuses(0, ok) && Refuses(40) && Refuses(43, ok) && Refuses(40, ok, Row(40 + 65536)) && Refuses(40, ok, Row(43, double.NaN)) &&
            Refuses(40, ok, Row(43, 10000000.1)) && Refuses(40, ok, Row(43, time: -1)) && Refuses(40, ok, Row(43, time: 1e7 + 1)) &&
            Refuses(40, ok, Row(43, dx: 32)) && Refuses(40, ok, Row(43, dy: double.NaN)) && Refuses(40, ok, Row(43, dir: 2)) &&
            Refuses(40, ok, Move2Wire.Row(43, time: 10, generation: 4)) && Refuses(40, ok, new Move(43, 1, 2, 1, "run~0~1", 3, 10)),
            "encoder refuses floor, id, position, clock, velocity, direction, generation and an unnamed animation");
        Check(Refuses(40, ok, Row(43, time: 0)) && Refuses(40, Row(42, time: 1), Row(43, time: 65.001)) &&
            !Refuses(40, Row(42, time: 1), Row(43, time: 1 + 65535 / 1024d)), "encoder refuses mixed clocks and a span over 65535 ticks");

        // Every hostile payload is refused whole. Mutate the bytes before Base64.
        string Forge(byte[] bytes, params (int At, byte Value)[] edits)
        {
            bytes = (byte[])bytes.Clone();
            foreach (var (at, value) in edits) bytes[at] = value;
            return Convert.ToBase64String(bytes);
        }
        var one = Raw(gold); var two = Raw(Row(42), Row(43)); var untimed = Raw(Row(42, time: 0));
        var hostile = new Dictionary<string, string>
        {
            ["last frame byte"] = Convert.ToBase64String(one[..^1]), ["trailing byte"] = Convert.ToBase64String([.. one, 0]),
            ["second half-row"] = Convert.ToBase64String(two[..^8]), ["version"] = Forge(one, (0, 2)), ["count 0"] = Forge(one, (1, 0)),
            ["count 2 of 1"] = Forge(one, (1, 2)), ["count 8193"] = Forge(one, (1, 1), (2, 32)), ["count 65535"] = Forge(one, (1, 255), (2, 255)),
            ["explicit slot 0"] = Forge(one, (28, 0)), ["flag 128"] = Forge(one, (29, 135)), ["flag 8"] = Forge(one, (29, 15)),
            ["slot without flag"] = Forge(two, (28, 1)), ["loop without explicit"] = Forge(two, (29, 2)), ["direction 2"] = Forge(one, (21, 2)),
            ["x out of range"] = Forge(one, (13, 1), (14, 104), (15, 137), (16, 9)), ["base out of range"] = Forge(one, (8, 1)),
            ["delta without base"] = Forge(untimed, (26, 1)), ["no zero delta"] = Forge(one, (26, 1)), ["empty"] = "", ["whitespace"] = GoldenMove[9..] + " ",
            ["cut quartet"] = GoldenMove[9..^1], ["pad bits"] = GoldenMove[9..^2] + "B=", ["alphabet"] = "%%%%"
        };
        foreach (var (name, payload) in hostile) Check(!Reads(payload), "hostile move: " + name);
        Check(Reads(GoldenMove[9..]) && !MobMoveBinary.Bind([Row(5)], int.MaxValue - 4, 3), "floor plus offset overflow, golden still reads");

        foreach (var bad in new[] { "0|0|1000|cnVu", "256|0|1000|cnVu", "01|0|1000|cnVu", "+1|0|1000|cnVu", "1|2|1000|cnVu", "1|0|9|cnVu", "1|0|10001|cnVu",
            "1|0|1000|", "1|0|1000|cnV", "1|0|1000|cnVu|", "1|0|1000", " 1|0|1000|cnVu", "1|0|1000|/w==", "1|0|1000|CQ==",
            "1|0|1000|" + Convert.ToBase64String(new byte[257].Select(_ => (byte)'x').ToArray()) })
            Check(!Names(MobMoveBinary.AnimTag + bad), "hostile definition: " + bad[..Math.Min(18, bad.Length)]);
        string widest = Move2Wire.Anim(255, Uri.EscapeDataString(new string('ж', 128)) + "~1~10");
        Check(Names(widest) && Encoding.UTF8.GetByteCount(Header + widest + "\n") == 392 &&
            !MobMoveBinary.TryBuildAnimLine(new string('x', 257) + "~0~1", 1, out _) && !MobMoveBinary.TryBuildAnimLine("%0A~0~1", 1, out _) &&
            !MobMoveBinary.TryBuildAnimLine("run~0~0.001", 1, out _) && !MobMoveBinary.TryBuildAnimLine("7~run~0~1", 1, out _), "widest definition 392 B, unencodable groups");
    }

    public static void Budget()
    {
        int Plain(int n) => MobMoveBinary.FramedBytes(n, 0);
        int Full(int n) => MobMoveBinary.FramedBytes(n, n);
        Check(Plain(41) == 1092 && Plain(42) == 1116 && Full(37) <= 1100 && Full(38) > 1100 && Plain(159) <= 4096 && Plain(160) > 4096 &&
            Full(144) <= 4096 && Full(145) > 4096, "framed formula, 41/37 rows on Steam and 159/144 on TCP");
        Move[] Rows(int n, bool frames) => Mixed(n, frames ? n : 0);
        foreach (var (n, frames) in new[] { (1, false), (1, true), (2, false), (3, true), (41, false), (37, true), (159, false), (144, true) })
            Check(Encoding.UTF8.GetByteCount(Wire(Rows(n, frames)) + "\n") == MobMoveBinary.FramedBytes(n, frames ? n : 0), $"formula equals encoder rows={n} frames={frames}");

        // The host queue splits before a row. No row is lost, reordered or sent twice.
        foreach (var (steam, frames, expect) in new[] { (true, false, new[] { 41, 41, 28 }), (true, true, new[] { 37, 37, 36 }), (false, false, new[] { 110 }) })
        {
            input = Named(Rows(110, frames));
            Flush(steam);
            var sent = Lines.Where(x => x.StartsWith("MOBMOVE2|")).Select(x => Move2Wire.Read(x, 40, 3)).ToArray();
            Check(sent.Select(x => x.Count).SequenceEqual(expect) && sent.SelectMany(x => x).Select(x => x.Index).SequenceEqual(input.Select(x => x.Index)) &&
                Lines.All(x => Encoding.UTF8.GetByteCount(Header + x) <= (steam ? 1100 : 4096)), $"queue split steam={steam} frames={frames} rows={string.Join(",", sent.Select(x => x.Count))}");
        }
        // 41 rows and four frames are 1,100 B to the byte. One frame more is 1,104 B.
        foreach (var (frames, expect, first) in new[] { (4, new[] { 41 }, 1100), (5, new[] { 40, 1 }, 1080) })
        {
            input = Named(Mixed(41, frames));
            Flush(true);
            var sent = Lines.Where(x => x.StartsWith("MOBMOVE2|")).ToArray();
            Check(sent.Select(x => Move2Wire.Read(x, 40, 3).Count).SequenceEqual(expect) && Encoding.UTF8.GetByteCount(Header + sent[0]) == first,
                $"exact fill with {frames} frames: rows={string.Join(",", expect)} first={first} B");
        }
        input = [Row(41, time: 0), Row(42, time: 5), Row(43, time: 80), Row(44, time: 81)];
        Flush(true);
        Check(Lines.Select(x => Move2Wire.Read(x, 40, 3).Count).SequenceEqual([1, 1, 2]), "queue splits untimed rows and a clock span");
    }

    // The first rows carry a frame, the others no animation.
    static Move[] Mixed(int n, int frames) => Enumerable.Range(1, n)
        .Select(i => i <= frames ? Row(40 + i, i, slot: 1, flags: 6, frame: 9) : Row(40 + i, i)).ToArray();
    static Move[] Named(Move[] rows) => rows.Select(x => x.AnimSlot == 0 ? x : new Move(x.Index, x.X, x.Y, 1, "run~0~1", 3, 10)).ToArray();

    // ---- host queue with stubbed actors ----
    static readonly List<string> Lines = new();
    static readonly Mob Actor = (Mob)RuntimeHelpers.GetUninitializedObject(typeof(dc.en.mob.Zombie));
    static NetNode host = null!;
    static Move[] input = [];
    static int unpublished;
    static bool Connected(ref bool __result) { __result = true; return false; }
    static bool Resolve(ref Mob __result) { __result = Actor; return false; }
    static bool Capture(string line, ref Task __result) { Lines.Add(line); __result = Task.CompletedTask; return false; }
    static bool Cue(ref Move move)
    {
        if (move.AnimPayload.Length != 0) move = move with { AnimFlags = MobMoveBinary.Loop | MobMoveBinary.Frame, AnimFrame = 9 };
        return false;
    }
    static bool Snapshot(int syncId, object flags, ref bool sendStateSnapshot, ref State stateSnapshot, ref Move moveSnapshot, ref bool __result)
    {
        moveSnapshot = input[syncId - 1];
        sendStateSnapshot = flags.ToString() != "Move";
        var m = moveSnapshot;
        if (sendStateSnapshot) stateSnapshot = new(m.Index, m.X, m.Y, m.Dir, 25, 50, m.AnimPayload, "Zombie", "~", m.Generation, m.Time);
        __result = true;
        return false;
    }
    public static void InstallHost()
    {
        host = (NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
        GC.SuppressFinalize(host);
        Set(host, "_role", NetRole.Host);
        Set(host, "_sync", new object());
        Set(host, "ID", 1);
        Set(host, "_cts", new System.Threading.CancellationTokenSource());
        Set(host, "_listener", RuntimeHelpers.GetUninitializedObject(typeof(System.Net.Sockets.TcpListener)));
        void Stub(Type type, string method, string prefix) => Hooks.Patch(AccessTools.Method(type, method), new HarmonyMethod(typeof(MobMove2Checks), prefix));
        Stub(typeof(NetNode), "HasAnyConnection", nameof(Connected));
        Stub(typeof(NetNode), "SendLineSafe", nameof(Capture));
        Stub(typeof(MS), "ResolveMobBySyncIdLocked", nameof(Resolve));
        Stub(typeof(MS), "TryBuildHostDirtySnapshotForQueue", nameof(Snapshot));
        Stub(typeof(MS), "ReadHostMoveCue", nameof(Cue));
        NetNode.WireMobFloor = static (_, generation) => generation == unpublished ? 0 : 40;
    }
    static void Flush(bool steam)
    {
        Lines.Clear();
        Set(host, "_useSteamTransport", steam);
        var enqueue = AccessTools.Method(typeof(MS), "EnqueueHostMobDirtyLocked");
        for (int id = 1; id <= input.Length; id++)
            enqueue.Invoke(null, [id, Enum.Parse(enqueue.GetParameters()[1].ParameterType, "Move")]);
        MS.FlushHostDirtyMobQueue(host);
    }

    public static void Names()
    {
        // The definition leaves before the first row that uses it, once per generation.
        input = [new Move(41, 1, 2, 1, "walk~0~1", 3, 10), new Move(42, 1, 2, 1, "walk~0~1", 3, 10), new Move(43, 1, 2, 1, "hit~1~0.988", 3, 10)];
        Set(host, "_mobAnimNames", null);
        Flush(true);
        var rows = Move2Wire.Read(Lines[^1], 40, 3);
        Check(Lines.Count == 3 && Lines[0] == "MOBANIM2|1|0|1000|d2Fsaw==\n" && Lines[1] == "MOBANIM2|2|1|988|aGl0\n" &&
            rows.Select(x => (int)x.AnimSlot).SequenceEqual([1, 1, 2]), "definition ahead of first use");
        Flush(true);
        Check(Lines.Count == 1, "a known name is not sent again");
        Check(host.MobAnimDefinitions(3).SequenceEqual(["MOBANIM2|1|0|1000|d2Fsaw==\n", "MOBANIM2|2|1|988|aGl0\n"]) && host.MobAnimDefinitions(4).Length == 0,
            "a new ticket gets every active name of its generation");

        // 255 names, then new ones go out as a full state in place. No slot is reused.
        input = Enumerable.Range(0, 253).Select(i => new Move(41 + i, i, 2, 1, $"group{i}~0~1", 3, 10)).ToArray();
        Flush(false);
        Check(host.MobAnimDefinitions(3).Length == 255 && Lines.Count(x => x.StartsWith("MOBSTATE2|")) == 0, "255 names fit");
        input = [Row(41), new Move(42, 1, 2, 1, "extra~0~1", 3, 10), new Move(43, 1, 2, 1, "walk~0~1", 3, 10)];
        Flush(false);
        var state = new List<State>();
        Check(Lines.Count == 3 && Lines[0].StartsWith("MOBMOVE2|") && Lines[1].StartsWith("MOBSTATE2|") && Lines[2].StartsWith("MOBMOVE2|") &&
            MobWireBinary.TryParseMobStatesBase64(Lines[1][10..^1], state) && state.Single() is { Index: 42, AnimPayload: "extra~0~1", Type: "Zombie" } &&
            Move2Wire.Read(Lines[2], 40, 3).Single().AnimSlot == 1 && host.MobAnimDefinitions(3).Length == 255, "full table: reliable full state in place, old names keep working");
        input = [new Move(41, 1, 2, 1, "extra~0~1", 4, 10)];
        Flush(false);
        Check(Lines[0] == "MOBANIM2|1|0|1000|ZXh0cmE=\n" && host.MobAnimDefinitions(3).Length == 0 && host.MobAnimDefinitions(4).Length == 1, "a new generation starts an empty table");

        // The level has changed but its world is not published yet. The rows name no generation, so they must not go
        // out on a ticket of the old one. The names wait for the new ticket.
        unpublished = 5;
        input = [new Move(41, 1, 2, 1, "fresh~0~1", 5, 10), new Move(42, 1, 2, 1, "", 5, 10)];
        Flush(false);
        Check(Lines.Count == 0 && host.MobAnimDefinitions(5).Length == 1, "rows of an unpublished world stay home, their names go to the next ticket");
        unpublished = 0;

        foreach (var (why, move) in new (string, Move)[] { ("velocity", Row(42, dx: 33)), ("id", Row(40 + 65536)),
            ("group", new Move(42, 1, 2, 1, new string('x', 300) + "~0~1", 3, 10)) })
        {
            input = [Row(41), move, Row(44)];
            Flush(true);
            Check(Lines.Select(x => x[..9]).SequenceEqual(["MOBMOVE2|", "MOBSTATE2", "MOBMOVE2|"]), $"{why} that cannot travel becomes a full state in place");
        }
    }

    // ---- the gate ----
    public static void Gate(NetNode node, bool steam)
    {
        var state = Admit(node);
        var inbox = (ReceiveInbox)Get(node, "_clientReceive");
        string anim = Header + GoldenAnim, move = Header + GoldenMove;
        long accepted = Count("Accepted"), rejected = Count("Rejected");
        Feed(node, anim);
        Check(inbox.Count == 1 && inbox.OrderedMobCount == 1, "the definition is ordered");
        Check(Drain(node) == 1 && Count("Accepted") == accepted + 1, "the definition installs");
        Feed(node, move);
        Check(inbox.Count == 0 && Take(node) is [{ Index: 42, X: 100, AnimPayload: "run~0~1", AnimFlags: 7, AnimFrame: 3 }] && Count("Accepted") == accepted + 2,
            "the move takes no FIFO slot and finds its name");

        // A bad index or payload never buys a slot either. Nothing of a refused line shows.
        var forged = Raw(Row(42), Row(43));
        forged[48] = 128;
        foreach (var line in new[] { Gone + GoldenMove, Header + "MOBMOVE2|%%%%", Header + "MOBMOVE2|" + Convert.ToBase64String(forged),
            Header + "MOBMOVE|42,100,-2,1,3,,10,0.5,-0.25", "MOBEPOCH|bad|" + GoldenMove, "MOBEPOCH|bad|MOBMOVE|x", GoldenMove })
        {
            Feed(node, line);
            Check(inbox.Count == 0 && Take(node).Count == 0, "refused outside the FIFO: " + line[..Math.Min(52, line.Length)]);
        }
        foreach (var (rows, frames, size) in new[] { (41, 0, 1092), (41, 4, 1100), (41, 5, 1104), (42, 0, 1116) })
        {
            var line = Wire(Mixed(rows, frames));
            Feed(node, line);
            Check(line.Length + 1 == size && Take(node).Count == (size <= 1100 || !steam ? rows : 0), $"{size} B on steam={steam}");
        }
        Check(classifier(move) && classifier(GoldenMove) && classifier(Header + "MOBMOVE|x") && !classifier(anim) &&
            NetNode.ResolveSteamSendType(move) == Steamworks.EP2PSend.k_EP2PSendUnreliable && NetNode.IsRealtimeSteamLine(move) &&
            NetNode.ResolveSteamSendType(anim) == Steamworks.EP2PSend.k_EP2PSendReliable, "move unreliable and droppable, definition reliable");

        // One name per slot and ticket. A repeat is harmless, another tuple is not taken.
        Feed(node, anim, Header + Move2Wire.Anim(1, "walk~0~1"), Header + "MOBANIM2|0|0|1000|cnVu", Header + "MOBANIM2|2|0|1000|cnV", Gone + Move2Wire.Anim(3, "walk~0~1"));
        Check(Drain(node) == 5, "definitions stay ordered");
        Feed(node, Wire(Row(42, slot: 1), Row(43, slot: 2), Row(44, slot: 3)));
        Check(Take(node).Select(x => x.AnimPayload).SequenceEqual(["run~0~1", "", ""]), "first definition of a slot stays, hostile ones install nothing");
        now += Stopwatch.Frequency;
        Late(node);

        // Motion first. The pose is applied, the animation waits at most 250 ms.
        Feed(node, Wire(Row(42, 5, 11, slot: 9, flags: 2), Row(43, 6, 11)), Wire(Row(42, 7, 12)));
        Check(Take(node) is [{ Index: 42, X: 7, Time: 12, AnimPayload: "", AnimSlot: 0 }, { X: 6 }] && Late(node).Count == 0, "unknown slot keeps the pose");
        now += Stopwatch.Frequency / 5;
        Feed(node, Header + Move2Wire.Anim(9, "hit~0~1"));
        Drain(node);
        Check(Late(node) is [{ Index: 42, AnimPayload: "hit~0~1", AnimTime: 11, AnimFlags: 3 }] && Late(node).Count == 0, "late definition delivers the edge once, with the time of the change");
        Feed(node, Wire(Row(42, 5, 13, slot: 10)));
        Take(node);
        Feed(node, Wire(Row(42, 5, 14, slot: 11)));
        Take(node);
        Feed(node, Header + Move2Wire.Anim(10, "a~0~1"));
        Drain(node);
        Check(Late(node).Count == 0, "only the latest edge of a mob waits");
        now += Stopwatch.Frequency * 251 / 1000;
        Feed(node, Header + Move2Wire.Anim(11, "b~0~1"));
        Drain(node);
        Check(Late(node).Count == 0, "the edge expires after 250 ms");
        Feed(node, Wire(Row(42, 5, 15, slot: 12)));
        Take(node);
        Feed(node, Wire(Row(42, 5, 16, slot: 9)));
        Check(Take(node).Single().AnimPayload == "hit~0~1", "a named edge resolves at once");
        Feed(node, Header + Move2Wire.Anim(12, "c~0~1"));
        Drain(node);
        Check(Late(node).Count == 0, "a newer edge retires the waiting one");

        // Reset between motion and definition. The names of the old ticket are gone with it.
        Feed(node, Wire(Row(42, 5, 17, slot: 13)));
        Take(node);
        lock (Get(node, "_sync")) { node.ClearMobSyncQueues(); Adopt(state, 8); }
        Feed(node, Header + Move2Wire.Anim(13, "d~0~1"), Next + Move2Wire.Anim(13, "e~0~1"));
        Drain(node);
        Check(Late(node).Count == 0, "a cut retires the waiting edge");
        Feed(node, move, (Next + Move2Wire.Line(40, Row(42, slot: 9), Row(43, slot: 13))));
        Check(Take(node).Select(x => x.AnimPayload).SequenceEqual(["", "e~0~1"]), "a new ticket starts without names, the old index stays closed");
        now += Stopwatch.Frequency;
        Late(node);

        // A queue clear in the middle of a ticket is no cut.
        node.ClearMobSyncQueues();
        Feed(node, Next + Move2Wire.Line(40, Row(43, slot: 13)));
        Check(Take(node).Single().AnimPayload == "e~0~1", "a queue clear keeps the names of the live ticket");
        lock (Get(node, "_sync")) Adopt(state, 7);
    }

    public static void HostGate(NetNode node)
    {
        Admit(node);
        long accepted = Count("Accepted"), rejected = Count("Rejected");
        node.TryHandleMobTrafficLineCore(Header + "MOBDRAW|2|42|0|1|3", 2, true, out _);
        Check(Count("Accepted") == accepted + 1 && node.TryConsumeMobDraws(out var draws) && draws.Single() is { UserId: 2, MobIndex: 42 },
            "the host takes a guest line on this ticket");
        foreach (var line in new[] { Header + GoldenMove, Header + GoldenAnim })
        {
            node.TryHandleMobTrafficLineCore(line, 2, true, out var relay);
            Check(relay == null && !node.TryConsumeMobMoves(out _), "a host never takes " + line[26..34]);
        }
        Check(Count("Rejected") == rejected + 2 && Count("Accepted") == accepted + 1, "wrong direction is a refusal");
    }

    // ---- the send path below the queue: stamping, fan-out and addressing of part 19, frame batches, Steam packets ----
    public class PacketBridge : DispatchProxy
    {
        public static readonly List<(bool Reliable, byte[] Bytes)> Packets = new();
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name is not ("TrySend" or "SendTrackedAsync")) throw new NotSupportedException(method.Name);
            Packets.Add(((EP2PSend)args![1]! == EP2PSend.k_EP2PSendReliable, (byte[])args[3]!));
            if (method.Name == "SendTrackedAsync") return Task.FromResult(true);
            args[4] = "";
            return true;
        }
    }
    static readonly MethodInfo Address = AccessTools.Method(Csf, "AddressWireToPeer");
    static bool ToPeer(NetNode __instance, object client, ref string line, ref Task __result)
    {
        var arguments = new object?[Address.GetParameters().Length];
        (arguments[0], arguments[1], arguments[2], arguments[3]) = (__instance, client, line, __result);
        for (int i = 4; i < arguments.Length; i++) arguments[i] = 0;
        bool original = (bool)Address.Invoke(null, arguments)!;
        (line, __result) = ((string)arguments[2]!, (Task)arguments[3]!);
        return original;
    }
    public static void Link(NetNode server, NetNode guest, bool frames)
    {
        var send = new Harmony("TwinCells.Offline.MobMove2Send");
        send.Patch(AccessTools.Method(typeof(NetNode), "SendLineSafe"), prefix: new HarmonyMethod(Csf, "StampProducedMobLine"));
        send.Patch(AccessTools.Method(typeof(NetNode), "BroadcastLineSafe"), prefix: new HarmonyMethod(Csf, "FanoutWireBroadcast"));
        send.Patch(AccessTools.Method(typeof(NetNode), "SendLineToSteamClientSafe"), prefix: new HarmonyMethod(typeof(MobMove2Checks), nameof(ToPeer)));
        NetNode.WireMobFloor = static (_, generation) => generation == 3 ? 40 : 0;
        Set(server, "_steamBridge", DispatchProxy.Create(typeof(ISteamP2PBridge), typeof(PacketBridge)));
        Set(server, "_realtimePacketBudget", new NetPacketBudget(int.MaxValue, 16));
        Admit(server);
        Admit(guest);
        // One process holds both ends. The property setter would retire the one that leaves.
        var session = AccessTools.Field(typeof(LobbySession), "<NetRef>k__BackingField");
        var flush = AccessTools.Method(typeof(NetNode), "FlushFrame");
        var reason = Enum.Parse(flush.GetParameters()[0].ParameterType, "Frame");
        double time = 10;
        void Produce(string clip)
        {
            session.SetValue(null, server);
            var row = new Move(42, 5, 5, 1, clip, 3, ++time);
            if (!server.TryPrepareMobMove(ref row, 40)) throw new Exception("not named " + clip);
            server.SendMobMoves([row]);
        }
        (bool Reliable, string Text)[] Frame()
        {
            session.SetValue(null, server);
            flush.Invoke(server, [reason]);
            var sent = PacketBridge.Packets.Select(x => (x.Reliable, Encoding.UTF8.GetString(x.Bytes))).ToArray();
            PacketBridge.Packets.Clear();
            return sent;
        }
        string Kinds((bool Reliable, string Text)[] sent) => string.Join(",", string.Concat(sent.Select(x => x.Text)).Split('\n')[..^1].Select(x => x[26..34]));
        string Shown((bool Reliable, string Text)[] sent)
        {
            session.SetValue(null, guest);
            foreach (var packet in sent) ReceiveProbeSink.Feed(guest, true, packet.Text, null, 1);
            Drain(guest);
            return Take(guest).Single().AnimPayload;
        }
        Set(typeof(NetNode), "_batchSends", frames);
        try
        {
            PacketBridge.Packets.Clear();
            Produce("swing~0~1");
            var sent = Frame();
            Check(Kinds(sent) == "MOBANIM2,MOBMOVE2" && sent.Length == 2 && sent[0].Reliable && !sent[1].Reliable && Shown(sent) == "swing~0~1",
                $"first use crosses the link behind its definition, two packets, frames={frames}");

            // The path renegotiates and Steam drops what it holds. The ticket survives the grace, so nothing else names the slot.
            Produce("stun~0~1");
            Check(Kinds(Frame()) == "MOBANIM2,MOBMOVE2", "definition and move are lost with the path");
            Produce("stun~0~1");
            Check(Shown(Frame()) == "", "without its definition the slot stays unknown");
            AccessTools.Method(typeof(NetNode), "RequestDrawResync").Invoke(server, null);
            Produce("stun~0~1");
            sent = Frame();
            Check(Kinds(sent) == "MOBANIM2,MOBMOVE2" && Shown(sent) == "stun~0~1", "Steam recovery names the slot again on its next use");
            Produce("stun~0~1");
            Check(Kinds(Frame()) == "MOBMOVE2", "once per recovery");

            // A contained exception of the mob frame clears the queues. Lines that already wait for the frame tail still go out.
            Produce("hit~0~1");
            server.ClearMobSyncQueues();
            Check(Kinds(Frame()) == "MOBANIM2,MOBMOVE2", $"the clear keeps what was already sent, frames={frames}");
            Produce("hit~0~1");
            sent = Frame();
            Check(Kinds(sent) == "MOBANIM2,MOBMOVE2" && Shown(sent) == "hit~0~1", "a cleared queue names the slot again on its next use");
            Produce("hit~0~1");
            Check(Kinds(Frame()) == "MOBMOVE2", "once per clear");
            if (!frames) return;

            // Two moves share a packet up to 1,100 B. The definition in front has its own class and stays out of it.
            string definition = Header + Move2Wire.Anim(200, "x~0~1"), a = Wire(Mixed(20, 0)), b = Wire(Mixed(39, 22)[20..]);
            foreach (int total in new[] { 1100, 1101 })
            {
                session.SetValue(null, server);
                foreach (var line in new[] { definition, a, total == 1100 ? b : b + "A" }) _ = server.SendLineToSteamClientSafe(Guest, line);
                int early = PacketBridge.Packets.Count;
                sent = Frame();
                bool one = total == 1100;
                Check(a.Length + b.Length + 2 == 1100 && early == (one ? 0 : 2) && sent.Length == (one ? 2 : 3) &&
                    sent[0] == (true, definition + "\n") && sent[1..].All(x => !x.Reliable) && sent[1].Text == (one ? a + "\n" + b + "\n" : a + "\n"),
                    $"{total} B of moves are {(one ? "one packet" : "two packets")}, sizes={string.Join(",", sent.Select(x => x.Text.Length))}");
                if (!one) continue;
                session.SetValue(null, guest);
                ReceiveProbeSink.Feed(guest, true, sent[1].Text, null, 1);
                Check(Take(guest).Count == 39, "the guest takes both lines of a full packet");
            }
        }
        finally
        {
            Set(typeof(NetNode), "_batchSends", false);
            send.UnpatchSelf();
        }
    }

    // Pose and animation fold separately, with part 12 in place.
    public static void Mailbox(NetNode node, bool ordering)
    {
        Admit(node);
        foreach (int i in Enumerable.Range(1, 9)) Feed(node, Header + Move2Wire.Anim(i, $"g{i}~0~1"));
        Drain(node);
        Move Fold(params Move[] rows)
        {
            Feed(node, rows.Select(x => Wire(x)).ToArray());
            return Take(node).Single();
        }
        Check(Fold(Row(42, 1, 20, slot: 1), Row(42, 2, 21), Row(42, 3, 22)) is { X: 3, Time: 22, AnimPayload: "g1~0~1", AnimTime: 20 }, "an edge survives empty rows and keeps its time");
        Check(Fold(Row(42, 1, 30, slot: 1), Row(42, 2, 30, slot: 2)) is { X: 2, AnimPayload: "g2~0~1" }, "last admitted wins an exact tie");
        Check(Fold(Row(42, 1, 30, slot: 1), Row(42, 2, 30)) is { X: 2, AnimPayload: "g1~0~1" }, "an empty tie keeps the edge");
        Check(Fold(Row(42, 1, 0, slot: 3), Row(42, 2, 0)) is { X: 2, Time: 0, AnimPayload: "g3~0~1" }, "untimed rows fold in arrival order");
        if (!ordering) return;
        Check(Fold(Row(42, 4, 44), Row(42, 3, 43, slot: 4)) is { X: 4, Time: 44, AnimPayload: "g4~0~1", AnimTime: 43 }, "an older row still brings its edge under the newer pose");
        Check(Fold(Row(42, 1, 50, slot: 5), Row(42, 4, 54), Row(42, 3, 49, slot: 6)) is { X: 4, Time: 54, AnimPayload: "g5~0~1", AnimTime: 50 }, "an older edge never replaces a newer one");
        Check(Fold(Row(42, 1, 60, slot: 7), Row(42, 3, 62, slot: 8), Row(42, 2, 61, slot: 7)) is { X: 3, AnimPayload: "g8~0~1", AnimTime: 62 }, "a late repeat of the old clip does nothing");
    }

    // ---- traffic and cost ----
    // The row of the B54 sender, field by field. Test-MobMove2 pins it against a line recorded from the base build.
    public static string TextRow(Move m) => string.Create(CultureInfo.InvariantCulture,
        $"{m.Index},{m.X},{m.Y},{m.Dir},{m.Generation},{m.AnimPayload},{m.Time},{m.Dx},{m.Dy}");
    // A dense fight at 60 level frames per second: four of five mobs walk on a floor, the rest fly.
    public static Move[] Fight(int mobs, int frame, int generation = 1874919424)
    {
        var rows = new Move[mobs];
        double time = 4321.123456789 + frame * 1.0000312451;
        for (int i = 0; i < mobs; i++)
        {
            double phase = frame * 0.0173 + i * 0.731, dx = Math.Sin(phase) * 0.0843, dy = i % 5 == 4 ? Math.Cos(phase) * 0.0531 : 0;
            double x = (80 + i % 37 + 3 * Math.Sin(phase * 0.5)) * 24, y = dy != 0 ? (31 + Math.Cos(phase)) * 24 : 32 * 24;
            // One change per third of a second and mob, each with the two repeats of B18.
            int step = (frame + i * 7) % 20;
            string anim = step < 3 ? $"{new[] { "walk", "idle", "atkPrepare", "hit" }[((frame + i * 7) / 20 + i) % 4]}~0~{(i % 3 == 0 ? "1" : "0.8")}" : "";
            rows[i] = new Move(1200 + i, x, y, dx < 0 ? -1 : 1, anim, generation, time, dx, dy);
        }
        return rows;
    }
    static (int Bytes, int Packets) TextBytes(Move[] rows, int limit)
    {
        int bytes = 0, packets = 0, used = 0;
        foreach (var row in rows)
        {
            int size = Encoding.UTF8.GetByteCount(TextRow(row));
            if (used == 0 || used + 1 + size > limit) { bytes += used; packets++; used = 26 + 9 + size; }
            else used += 1 + size;
        }
        return (bytes + used, packets);
    }
    public static void Traffic()
    {
        const int frames = 300; // five seconds
        Console.WriteLine("TABLE mobs changes transport | text B/s packets/s | MOBMOVE2 B/s packets/s definitions B | saved");
        foreach (int mobs in new[] { 10, 50, 96 })
        foreach (bool changes in new[] { false, true })
        foreach (bool steam in new[] { true, false })
        {
            Set(host, "_mobAnimNames", null);
            long text = 0, textPackets = 0, binary = 0, packets = 0, names = 0;
            for (int f = 0; f < frames; f++)
            {
                input = Fight(mobs, f, 3).Select(m => changes ? m : m.WithAnim(default)).ToArray();
                var old = TextBytes(Fight(mobs, f).Select(m => changes ? m : m.WithAnim(default)).ToArray(), steam ? 1100 : 4096);
                text += old.Bytes; textPackets += old.Packets;
                Flush(steam);
                foreach (var line in Lines)
                {
                    int size = Encoding.UTF8.GetByteCount(Header + line);
                    if (line.StartsWith("MOBANIM2|")) names += size;
                    else if (line.StartsWith("MOBMOVE2|")) { binary += size; packets++; }
                    else throw new Exception("unexpected " + line[..9]);
                }
            }
            double saved = 100.0 * (text - binary - names) / text;
            Console.WriteLine(FormattableString.Invariant($"TABLE {mobs,4} {(changes ? "yes" : "no "),7} {(steam ? "Steam" : "TCP"),9} | {text / 5,8} {textPackets / 5,9} | {binary / 5,12} {packets / 5,9} {names,13} | {saved:F1}%"));
            Check(saved >= 40, $"at least 40% less than text mobs={mobs} changes={changes} steam={steam}");
        }
    }

    public static void Cost(NetNode node)
    {
        Admit(node);
        const int rows = 41, n = 2048;
        var batch = Fight(rows, 1, 3).Select(m => m.WithAnim(default)).Select((m, i) => m.Bind(1200 + i, 3)).ToArray();
        if (!MobMoveBinary.TryBuildMovesLine(batch, 40, out var built)) throw new Exception("batch");
        string line = Header + built!.TrimEnd(), text = string.Join(";", batch.Select(TextRow));
        // A reader makes a new string for every line. The gate remembers the last two by object, so one line would never
        // show what it costs.
        var framed = Enumerable.Range(0, 8).Select(_ => new string(line)).ToArray();
        int next = 0;
        var parse = AccessTools.Method(typeof(NetNode), "ParseMobMovesPayload").CreateDelegate<Func<string, List<Move>>>();
        var reused = new List<Move>();
        (double Ns, double Bytes) Measure(Action action)
        {
            for (int i = 0; i < 512; i++) action();
            var samples = new double[7];
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int s = 0; s < samples.Length; s++)
            {
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < n; i++) action();
                samples[s] = (Stopwatch.GetTimestamp() - start) * 1e9 / Stopwatch.Frequency / n / rows;
            }
            double bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)(samples.Length * n);
            Array.Sort(samples);
            return (samples[3], bytes);
        }
        var decode = Measure(() => { if (!MobMoveBinary.TryReadMoves(line.AsSpan(35), reused)) throw new Exception("decode"); });
        var old = Measure(() => { if (parse(text).Count != rows) throw new Exception("text"); });
        var full = Measure(() =>
        {
            if (!node.TryHandleMobTrafficLineCore(framed[next++ & 7], 1, false, out _) || !node.TryConsumeMobMoves(out var taken) || taken.Count != rows) throw new Exception("receive");
            NetNode.ReleaseConsumedList(taken);
        });
        var encode = Measure(() => { if (!MobMoveBinary.TryBuildMovesLine(batch, 40, out _)) throw new Exception("encode"); });
        Console.WriteLine(FormattableString.Invariant($"COST rows={rows} ns/row decode={decode.Ns:F1} text={old.Ns:F1} gate+mailbox={full.Ns:F1} encode={encode.Ns:F1} bytes/line decode={decode.Bytes:F1} text={old.Bytes:F0} gate+mailbox={full.Bytes:F1} encode={encode.Bytes:F0}"));
        static long Text(int chars) => (22 + 2L * chars + 7) / 8 * 8;
        Check(decode.Bytes < 1 && full.Bytes < Text(line.Length - Header.Length) + 1, "behind the framing a line costs the gate's copy of its inner text and nothing else");
        Check(encode.Bytes < Text(built.Length) + 1, "the sender allocates only the finished line");
        Check(decode.Ns < old.Ns, "decoding a row costs less than its text");
    }

    public static int Finish()
    {
        Console.WriteLine($"MOB-MOVE2 checks={passed + failed} passed={passed} failed={failed}");
        return failed;
    }
    public static void Prepare() => Install();
}
