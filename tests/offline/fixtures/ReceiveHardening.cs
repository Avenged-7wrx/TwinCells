using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Steamworks;

public static class ReceiveHardening
{
    const BindingFlags Inst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly MethodInfo Tcp = typeof(NetNode).GetMethod("ReadIncomingLinesLoop", Inst)!;
    static readonly MethodInfo Steam = typeof(NetNode).GetMethod("ProcessIncomingSteamPayloadAsync", Inst)!;
    static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    // One deterministic stream read boundary, then normal reads up to the requested segment size.
    sealed class Pieces(byte[] bytes, int first, int size) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, Position == 0 ? first : size)], token);
    }

    static void Read(NetNode node, Stream stream, object? peer = null, int sender = 1) =>
        ((Task)Tcp.Invoke(node, [stream, sender, peer, CancellationToken.None])!).GetAwaiter().GetResult();

    static void Feed(NetNode node, bool steam, string wire, object? peer = null, int sender = 1, int first = 4096)
    {
        if (steam)
            ((Task)Steam.Invoke(node, [wire, sender, peer, CancellationToken.None])!).GetAwaiter().GetResult();
        else
        {
            using var stream = new Pieces(Encoding.UTF8.GetBytes(wire), first, 4096);
            Read(node, stream, peer, sender);
        }
    }


    static object Field(object obj, string name) => obj.GetType().GetField(name, Inst)!.GetValue(obj)!;
    static void Set(object obj, string name, object value) => obj.GetType().GetField(name, Inst)!.SetValue(obj, value);
    static IDictionary Remotes(NetNode node) => (IDictionary)Field(node, "_remotes");
    static IDictionary Peers(NetNode node, bool steam) => (IDictionary)Field(node, steam ? "_steamClients" : "_clients");

    static object AddPeer(NetNode node, bool steam, int id)
    {
        Set(node, "_useSteamTransport", steam);
        Set(node, "ID", 1);
        object peer;
        if (steam)
        {
            ulong account = (ulong)(id * 101);
            var connection = new NetNode.SteamClientConnection(new CSteamID(account), id);
            connection.TryCompleteHandshake();
            ((IDictionary)Field(node, "_steamClientIdsBySteam")).Add(account, id);
            peer = connection;
        }
        else
        {
            var connection = (NetNode.ClientConnection)RuntimeHelpers.GetUninitializedObject(typeof(NetNode.ClientConnection));
            Set(connection, "<AssignedId>k__BackingField", id);
            Set(connection, "<Stream>k__BackingField", TcpFixtureStream.Create());
            Set(connection, "<SendLock>k__BackingField", new SemaphoreSlim(1,1));
            Set(connection, "Receive", new TwinCells.Network.ReceiveInbox());
            foreach (string field in new[] { "WorldWrites", "TcpWrites" })
                Set(connection, field, Activator.CreateInstance(typeof(NetNode.ClientConnection).GetField(field, Inst)!.FieldType, true)!);
            connection.TryCompleteHandshake();
            peer = connection;
        }
        ((HashSet<int>)Field(node, "_usedClientIds")).Add(id);
        Peers(node, steam).Add(id, peer);
        return peer;
    }

    public static void Framing(NetNode node, bool host)
    {
        int id = host ? 2 : 1;
        object? peer = host ? AddPeer(node, false, id) : null;
        string user = $"USER|{id}|Ёж 🦔";
        // A host drops a repeated strike, so each round has its own number of the same length.
        string Events(int round) => MobWireCodec.BuildMobEventsLine([new NetNode.MobEventUpdate(3, 10, 20, -1,
            [host ? $"hit2|{1000 + round}|42|0|0|0|-|0|0|0|0|0|0" : "attack|jump|0|0|0|0|2|-1"], "Враг", 7)]).TrimEnd();
        int dropped = 0, corrupted = 0, partitions = 0, bytes = Encoding.UTF8.GetByteCount(user + "\r\n\n" + Events(0) + "\n");
        foreach (bool reversed in new[] { false, true })
        {
            for (int split = 1; split <= bytes; ++split)
            {
                string events = Events(partitions), first = reversed ? events : user, last = reversed ? user : events;
                string wire = first + "\r\n\n" + last + "\n";
                Feed(node, false, wire, peer, id, split);
                var a = node.RunOneReceive(false);
                var b = node.RunOneReceive(false);
                Check(node.RunOneReceive(false) == null, "extra frame");
                if (a != first || b != last) corrupted++;
                bool attack = host
                    ? node.TryConsumeMobHits(out var hits) && hits.Count == 1 && hits[0].UserId == id && hits[0].DamageHint == 42 && hits[0].Type == "Враг"
                    : node.TryConsumeMobAttacks(out var attacks) && attacks.Count == 1 && attacks[0].SkillId == "jump" && attacks[0].Type == "Враг";
                if (!attack || node.TryConsumeMobDies(out _)) dropped++;
                partitions++;
            }
        }
        Console.WriteLine($"NET-02 host={host} partitions={partitions} corrupted={corrupted} incompleteEvents={dropped}");
        Check(corrupted == 0 && dropped == 0, "split UTF-8 / MOBEVENT lost");
        foreach (int length in new[] { 4095, 4096, 8191, 20000 })
        {
            string line = $"USER|{id}|" + new string('a', length - 7);
            Feed(node, false, user + "\n" + line + "\n" + user + "\r\n", peer, id,
                Encoding.UTF8.GetByteCount(user) + 1);
            Check(node.RunOneReceive(false) == user && node.RunOneReceive(false) == line &&
                node.RunOneReceive(false) == user, $"LF boundary {length}");
        }
        // Never join an unframed suffix, including a split scalar, to a replacement stream.
        using var incomplete = new MemoryStream(Encoding.UTF8.GetBytes("USER|1|prefix").Append((byte)0xc2).ToArray());
        Read(node, incomplete, peer, id);
        Feed(node, false, user + "\n", peer, id);
        Check(node.RunOneReceive(false) == user && node.RunOneReceive(false) == null, "decoder leaked across streams");
    }

    public static void Limits(NetNode node)
    {
        string limit = "USER|1|" + new string('x', 1_100_000 - 8);
        Feed(node, false, limit + "\nUSER|1|after\n");
        Check(node.RunOneReceive(false) == limit && node.RunOneReceive(false) == "USER|1|after", "shared final segment at cap");
        try { Feed(node, false, new string('a', 1_100_001)); }
        catch (InvalidDataException)
        {
            Console.WriteLine("HOST-01 cap=1100000 including LF, following line retained, 1100001 unterminated=InvalidDataException");
            return;
        }
        throw new Exception("missing InvalidDataException");
    }

    public class QueueBridge : RestartRecordingBridge
    {
        internal readonly Queue<SteamP2PWorkerPacket> Packets = new();
        internal readonly CancellationTokenSource Stop = new(TimeSpan.FromSeconds(5));
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case "TryReadPacket":
                    bool have = Packets.TryDequeue(out var packet);
                    args![0] = packet;
                    if (!have) Stop.Cancel();
                    return have;
                case "TryReadSessionFail": args![0] = 0UL; return false;
                case "TryReadWarning": args![0] = ""; return false;
                default: return base.Invoke(method, args);
            }
        }
    }

    static readonly string Fault = "USER|2|" + new string('F', 121) + "truncated-tail";
    static int trailing;
    static bool Inject(string __0, ref ValueTask __result)
    {
        if (__0 == "USER|2|cancel") throw new OperationCanceledException();
        if (__0 == "USER|2|tail") trailing++;
        if (__0 == Fault) throw new InvalidDataException("fixture");
        if (__0 != "USER|2|async") return true;
        __result = ValueTask.FromException(new InvalidDataException("fixture"));
        return false;
    }

    public static void InstallFault() => new Harmony("TwinCells.Offline.ReceiverFault").Patch(
        typeof(NetNode).GetMethod("DispatchReceivedLine", Inst)!, prefix: new HarmonyMethod(typeof(ReceiveHardening), nameof(Inject)));

    public static void Dispatch(NetNode node, bool host, bool steam, bool faultFirst)
    {
        var sink = new ReceiveProbeSink();
        using var logger = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        Set(node, "_log", logger);
        object? bad = host ? AddPeer(node, steam, 2) : null;
        int sender = host ? 2 : 1;
        try
        {
            Feed(node, steam, "USER|2|cancel\n", bad, sender);
            throw new Exception("swallowed cancellation");
        }
        catch (OperationCanceledException) { }
        Check(sink.Lines.IsEmpty && (!host || Peers(node, steam).Contains(2)), "cancel closed peer");
        trailing = 0;
        string broken = (faultFirst ? Fault : "USER|2|async") + "\nUSER|2|tail\n";
        const string healthy = "USER|3|after";
        if (!host)
        {
            Feed(node, steam, broken, null, 1);
            Check((int)Field(node, "_receiveClientClosed") == 1, "failed client retained");
        }
        else
        {
            object good = AddPeer(node, steam, 3);
            if (steam)
            {
                var bridge = DispatchProxy.Create<ISteamP2PBridge, QueueBridge>();
                Set(node, "_steamBridge", bridge);
                var queue = (QueueBridge)bridge;
                using var stop = queue.Stop;
                if (!faultFirst) queue.Packets.Enqueue(new(303, 0, "USER|3|before"));
                queue.Packets.Enqueue(new(202, 0, broken));
                queue.Packets.Enqueue(new(303, 0, healthy));
                ((Task)typeof(NetNode).GetMethod("SteamBridgeLoopCore", Inst)!.Invoke(node, [stop.Token])!)
                    .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Check(queue.Packets.Count == 0 && queue.Closed.SequenceEqual(new ulong[] { 202 }), "wrong Steam close");
            }
            else
            {
                if (!faultFirst) Feed(node, false, "USER|3|before\n", good, 3);
                Feed(node, false, broken, bad, 2);
                Feed(node, false, healthy + "\n", good, 3);
                Check(((NetNode.ClientConnection)bad!).Refused, "TCP instance not retired");
            }
            Check(!Peers(node, steam).Contains(2) && Peers(node, steam)[3] == good, "peer isolation");
            if (!faultFirst) Check(node.RunOneReceive(false) == "USER|3|before", "lost earlier line");
            Check(node.RunOneReceive(false) == healthy && (string)Field(Remotes(node)[3]!, "Username") == "after",
                "healthy peer stopped");
            object next = AddPeer(node, steam, 2);
            Feed(node, steam, "USER|2|old\n", bad, 2);
            Feed(node, steam, "USER|2|replacement\n", next, 2);
            Check(node.RunOneReceive(false) == "USER|2|replacement" && node.RunOneReceive(false) == null, "slot reuse");
        }
        string warning = sink.Lines.Single(x => x.Contains("Dispatch failed"));
        Check(trailing == 0 && warning.Contains("USER") && !warning.Contains("truncated-tail") &&
            warning.Contains(faultFirst ? Fault[..128] : "USER|2|async"), "dispatch preview / suffix");
        Console.WriteLine($"HOST-03 host={host} steam={steam} faultFirst={faultFirst} cancel=propagated trailing={trailing}");
    }

    // A real worker channel and receiver, without a Steam process or a pipe.
    public static void WorkerWake(NetNode node, bool host)
    {
        if (host) AddPeer(node, true, 2);
        else Set(node, "_steamHostId", new CSteamID(101));
        int id = host ? 2 : 1, lane = host ? 0 : 1;
        var loop = typeof(NetNode).GetMethod("SteamBridgeLoopCore", Inst)!;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var bridge = (SteamP2PWorkerBridge)RuntimeHelpers.GetUninitializedObject(typeof(SteamP2PWorkerBridge));
            var input = Channel.CreateBounded<SteamP2PWorkerPacket>(new BoundedChannelOptions(4096)
                { SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false });
            Set(bridge, "_packets", input);
            Set(bridge, "_warnings", new ConcurrentQueue<string>());
            Set(bridge, "_sessionFailSteamIds", new ConcurrentQueue<ulong>());
            Set(node, "_steamBridge", bridge);
            using var stop = new CancellationTokenSource();
            var task = (Task)loop.Invoke(node, [stop.Token])!;
            try
            {
                if (attempt == 0)
                {
                    stop.Cancel();
                    try { task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { }
                    Check(task.IsCompleted && !task.IsFaulted, "idle cancellation");
                    continue;
                }
                Thread.Sleep(225); // silence longer than two watchdog ticks
                Check(!task.IsCompleted, "silent worker retired");
                Check(input.Writer.TryWrite(new((ulong)id * 101, 1 - lane, "USER|2|wrong")), "sentinel");
                for (int i = 0; i < 300; i++)
                    Check(input.Writer.TryWrite(new((ulong)id * 101, lane, $"USER|{id}|P{i}")), "write");
                input.Writer.Complete();
                task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                for (int i = 0; i < 300; i++)
                    Check(node.RunOneReceive(false) == $"USER|{id}|P{i}", "packet loss or reordering");
                Check(node.RunOneReceive(false) == null, "wrong channel or duplicate");
                Console.WriteLine($"NET-14 host={host} idle cancel, replacement, silence, wrong lane, FIFO=300, drained EOF");
            }
            finally { stop.Cancel(); }
        }
    }

    static int stuckChannel, offers, discards;
    static uint badSize;
    static bool other;
    // The guard makes the old busy loop fail deterministically without hanging a test worker.
    static bool Available(ref uint __0, int __1, ref bool __result)
    {
        bool bad = __1 == stuckChannel;
        __0 = bad ? badSize : 1;
        __result = bad ? ++offers <= 8 : other;
        return false;
    }

    static bool ReadPacket(byte[] __0, ref uint __2, ref CSteamID __3, int __4, ref bool __result)
    {
        __2 = 0;
        __3 = new CSteamID(202);
        if (__4 == stuckChannel)
        {
            discards++;
            __result = false; // unreadable head stays available
        }
        else
        {
            __0[0] = (byte)'x';
            __2 = 1;
            other = false;
            __result = true;
        }
        return false;
    }

    static bool SkipAccept() => false;

    public static void Packets()
    {
        var harmony = new Harmony("TwinCells.Offline.PacketHeads");
        void Stub(string name, string stub) => harmony.Patch(typeof(SteamNetworking).GetMethod(name, Static)!,
            prefix: new HarmonyMethod(typeof(ReceiveHardening), stub));
        Stub("IsP2PPacketAvailable", nameof(Available));
        Stub("ReadP2PPacket", nameof(ReadPacket));
        Stub("AcceptP2PSessionWithUser", nameof(SkipAccept));

        var type = typeof(SteamP2PInProcessBridge);
        var bridge = (SteamP2PInProcessBridge)RuntimeHelpers.GetUninitializedObject(type);
        var warnings = new ConcurrentQueue<string>();
        Set(bridge, "_warnings", warnings);
        Set(bridge, "_acceptedPeers", new ConcurrentDictionary<ulong,byte>());
        Set(bridge, "_receiveBuffer", new byte[65536]);
        Set(bridge, "_role", NetRole.Host);
        var owner = type.GetField("s_sdkOwner", Static)!;
        var previous = owner.GetValue(null);
        var drain = typeof(SteamP2PWorker).GetMethod("DrainIncomingPackets", Static)!;
        using var output = new MemoryStream();
        using var writer = new StreamWriter(output);
        object[] args = [writer, new byte[65536], false];
        int maxOffers = 0, spun = 0, delivered = 0;
        owner.SetValue(null, bridge);
        try
        {
            discards = 0;
            foreach (int channel in new[] { 0, 1 })
            foreach (uint size in new[] { 0u, 16u * 1024 * 1024 + 1 })
            foreach (bool haveOther in new[] { true, false })
            {
                stuckChannel = channel;
                badSize = size;
                offers = 0;
                other = haveOther;
                bool work = (bool)drain.Invoke(null, args)!;
                maxOffers = Math.Max(maxOffers, offers);
                if (work != haveOther) spun++;
                if (haveOther && !other) delivered++;
                offers = 0;
                other = haveOther;
                Set(bridge, "_nextReadChannel", channel);
                bool read = bridge.TryReadPacket(out var packet);
                Check(read == haveOther, "in-process channel starvation");
                if (read && packet.Payload == "x" && packet.Channel != channel) delivered++;
            }
            int logged = Encoding.UTF8.GetString(output.ToArray()).Split("Rejected invalid").Length - 1;
            Console.WriteLine($"HOST-05 maxWorkerPolls={maxOffers} busyIdlePolls={spun} discardAttempts={discards} " +
                $"otherDelivered={delivered} warnings={logged}/{warnings.Count}");
            Check(maxOffers == 1 && spun == 0 && discards == 16 && delivered == 8 && logged == 1 && warnings.Count == 1,
                "worker/bridge invalid packet drain or warning limit");
        }
        finally { owner.SetValue(null, previous); }
    }

    public static void Ids(NetNode node, bool host, bool steam, bool invalidFirst)
    {
        int id = host ? 3 : 1;
        object? peer = host ? AddPeer(node, steam, id) : null;
        string[] invalid = ["USER|5|x", "SKIN|99|bad", "HEAD|6|bad", "HEADANIM|8|bad",
            "PDOWN|7|1|10|20|PrisonStart", "LEVEL|7|PrisonStart", "LEVELEPOCH|9|0|0|PrisonStart",
            "EXITREADY|10|11|12|1|1|0|1|PrisonStart", "READY|11|1", "COOPID|12|name|1",
            "ZROOM|13|PrisonStart|2", "INV|14|blade", "ATK|15|blade", "HP|16|1|2|3|4|5", "USER|-1|x", "USER|0|x"];
        string[] valid = [$"USER|{id}|valid", $"SKIN|{id}|skin", $"LEVEL|{id}|PrisonStart",
            $"EXITREADY|{id}|11|12|1|1|0|1|PrisonStart", $"PDOWN|{id}|1|10|20|PrisonStart"];
        int leaks = 0;
        foreach (bool bad in new[] { invalidFirst, !invalidFirst })
        {
            foreach (string line in bad ? invalid : valid)
            {
                Feed(node, steam, line + "\n", peer, id);
                Check(node.RunOneReceive(false) == line, $"missing input {line}");
                if (bad && Remotes(node).Count != (invalidFirst ? 0 : 1)) leaks++;
            }
            bool down = node.TryConsumePlayerDownStates(out var downs);
            bool exit = node.TryConsumeExitReadyStates(out var exits);
            if (bad)
            {
                if (down || exit) leaks++;
            }
            else
            {
                Check(down && downs.Count == 1 && downs[0].UserId == id &&
                    exit && exits.Count == 1 && exits[0].UserId == id, "valid down / ready");
                Check((string)Field(Remotes(node)[id]!, "Username") == "valid" &&
                    (string)Field(Remotes(node)[id]!, "Skin") == "skin", "valid name / skin");
            }
        }
        Console.WriteLine($"HOST-02 host={host} steam={steam} invalidFirst={invalidFirst} remotes={Remotes(node).Count} leaks={leaks}");
        Check(leaks == 0 && Remotes(node).Count == 1, "invalid actor changed state");
    }

    // Use real host forwarding, capture only at the bridge, then deliver that exact text to slot 2.
    public static string[] Relay(NetNode host, bool reverse)
    {
        var bridge = DispatchProxy.Create<ISteamP2PBridge, QueueBridge>();
        Set(host, "_steamBridge", bridge);
        var capture = (QueueBridge)bridge;
        using var stop = capture.Stop;
        AddPeer(host, true, 2);
        foreach (int id in reverse ? new[] { 4, 3 } : new[] { 3, 4 })
        {
            var peer = AddPeer(host, true, id);
            foreach (string line in new[] { $"USER|1|user{id}", $"SKIN|1|skin{id}" })
            {
                Feed(host, true, line, peer, id);
                Check(host.RunOneReceive(false) == line, "host relay input");
            }
        }
        string[] lines = capture.Lines.Where(l => l.StartsWith("202 ")).Select(l => l[4..]).ToArray();
        Check(lines.Length == 4 && Remotes(host).Count == 2, "relay size");
        return lines;
    }

    public static void Relayed(NetNode guest, string[] lines)
    {
        Feed(guest, true, "ID|2\nUSER|1|host\n" + string.Join('\n', lines));
        for (int i = 0; i < 6; ++i) Check(guest.RunOneReceive(false) != null, "guest relay input");
        var states = Remotes(guest);
        Check(guest.id == 2 && states.Count == 3 && states.Contains(1), "assigned id or host");
        foreach (int id in new[] { 3, 4 })
            Check((string)Field(states[id]!, "Username") == $"user{id}" && (string)Field(states[id]!, "Skin") == $"skin{id}",
                "sender not preserved");
        Console.WriteLine("HOST-02 relay " + string.Join(", ", lines));
        Feed(guest, true, "ID|5\n");
        Check(guest.RunOneReceive(false) == "ID|5" && guest.id == 2, "invalid slot assignment");
    }

    public static int Coordinates(NetNode node, bool host, bool steam)
    {
        int sender = host ? 2 : 1;
        object? peer = host ? AddPeer(node, steam, sender) : null;
        int valid = 0, rejected = 0, binary = 0;
        var leaked = new HashSet<string>();
        string[] invalid = ["NaN", "Infinity", "-Infinity", "1e300", "10000001", "-10000001"];
        bool Delivered(string wire, string target)
        {
            Feed(node, steam, wire + "\n", peer, sender);
            // MOBMOVE is a reader fast path. Other lines reach the game FIFO.
            node.RunOneReceive(false);
            if (target == "SpawnAnchor")
            {
                bool got = node.TryGetHostSpawnAnchor(out _);
                typeof(NetNode).GetField("_latestHostSpawnAnchor", Inst)!.SetValue(node, null);
                return got;
            }
            return (bool)typeof(NetNode).GetMethod("TryConsume" + target, Inst)!.Invoke(node, [null])!;
        }

        // Each # is an independently tested field. Exercise both sides of the
        // inclusive limit and verify that the next valid line still passes.
        void Cases(string pattern, string target)
        {
            string tag = pattern.Split('|')[0];
            string[] fields = pattern.Split('#');
            string Line(int at, string value) =>
                string.Join("10", fields[..at]) + value + string.Join("10", fields[at..]);
            for (int i = 1; i < fields.Length; i++)
            {
                foreach (string value in invalid)
                {
                    if (Delivered(Line(i, value), target)) leaked.Add(tag);
                    else rejected++;
                }
                foreach (string value in new[] { "-10000000", "10000000" })
                {
                    Check(Delivered(Line(i, value), target), $"valid {tag} field {i} {value}");
                    valid++;
                }
            }
        }

        if (host) Cases("MOBHIT|2|5|43|#|#|7|Bat", "MobHits");
        else
        {
            Cases("MOBDIE|1|5|#|#|7|Bat", "MobDies");
            Cases("MOBATK|5,jump,1,0,0,#,#,2,-1,7", "MobAttacks");
            Cases("BOSSHEROTELE|1|#|#|1", "BossHeroTeleportEvents");
            Cases("SPAWNANCHOR|#|#|PrisonStart", "SpawnAnchor");
            Cases("EXITCOMMIT|1|#|#|PrisonStart|Ossuary", "ExitTransitionCommits");
            // Version 1 lacks generation and versions 1-2 lack motion. All are archive-only.
            foreach (byte version in new byte[] { 1, 2, 3 })
            foreach (bool x in new[] { true, false })
            foreach (string value in invalid.Append("-10000000"))
            {
                double v = double.Parse(value, CultureInfo.InvariantCulture);
                using var buffer = new MemoryStream();
                using var writer = new BinaryWriter(buffer);
                writer.Write(version);
                writer.Write((ushort)1);
                writer.Write(5);
                if (version >= 2) writer.Write(7);
                writer.Write(x ? v : 1);
                writer.Write(x ? 1 : v);
                writer.Write(1);
                writer.Write(8);
                writer.Write(9);
                if (version == 3) { writer.Write(1d); writer.Write(0d); writer.Write(0d); }
                for (int j = 0; j < 3; j++) writer.Write((ushort)0);
                bool archive = MobWireBinary.TryParseMobStatesBinary(buffer.ToArray(), new());
                Check(archive == (value == "-10000000"), "archive binary validation");
                bool got = Delivered("MOBSTATE2|" + Convert.ToBase64String(buffer.ToArray()), "MobStates");
                if (value == "-10000000") { Check(!got, "archive not admitted live"); valid++; }
                else if (got) leaked.Add($"MOBSTATE2-v{version}");
                else binary++;
            }
        }
        foreach (bool badFirst in new[] { true, false })
        {
            string Pair(string a, string b) => badFirst ? a + ";" + b : b + ";" + a;
            if (!host)
            {
                Cases("MOBREG|7|" + Pair("5,Bat,#,#", "6,Bat,3,4"), "MobRegistry");
                Cases("MOBMOVE|" + Pair("5,#,#,1,7,idle,#,#,#", "6,3,4,1,7,idle"), "MobMoves");
                Cases("MOBSTATE|" + Pair("5,#,#,1,8,9,7,idle,Bat,,#,#,#", "6,3,4,1,8,9,7,idle,Bat,"), "MobStates");
                foreach (string value in invalid.Append("10000000"))
                for (int i = 0; i < 5; i++)
                {
                    // Both signs of out-of-range values and nonfinite source data
                    // must fail at production. Use each actual positive v4 bound.
                    double V(int index) => index != i ? 1 : value == "10000000" && i >= 3
                        ? int.MaxValue / 1024d : double.Parse(value, CultureInfo.InvariantCulture);
                    var changed = new NetNode.MobStateSnapshot(5, V(0), V(1), 1, 8, 9, "idle", "Bat", "", 7, V(2), V(3), V(4));
                    var control = new NetNode.MobStateSnapshot(6, 3, 4, 1, 8, 9, "", "", generation: 7);
                    bool encoded = MobWireBinary.TryBuildMobStatesBinary(badFirst ? [changed, control] : [control, changed], out var raw);
                    if (value != "10000000")
                    {
                        if (encoded) leaked.Add("MOBSTATE2-writer"); else binary++;
                        continue;
                    }
                    var parsed = new List<NetNode.MobStateSnapshot>();
                    Check(encoded && MobWireBinary.TryParseMobStatesBinary(raw, parsed) && parsed.Count == 2 &&
                        Delivered("MOBSTATE2|" + Convert.ToBase64String(raw!), "MobStates"), "valid binary");
                    valid++;
                    // Forge second-row failures as well as first-row failures. Any i32 velocity is legal.
                    if (i >= 3) continue;
                    int offset = 3 + (badFirst ? 0 : 47) + (i == 2 ? 25 : 8 + 4*i);
                    if (i == 2) BitConverter.GetBytes(10240000001UL).CopyTo(raw!, offset);
                    else BitConverter.GetBytes(160000001).CopyTo(raw!, offset);
                    if (MobWireBinary.TryParseMobStatesBinary(raw, parsed) || parsed.Count != 0 ||
                        Delivered("MOBSTATE2|" + Convert.ToBase64String(raw!), "MobStates")) leaked.Add("MOBSTATE2");
                    else binary++;
                }
            }
            Cases("MOBEVENT|" + Pair("5,#,#,1,7,Bat§hit|4", "6,3,4,1,7,Bat§hit|5"), "MobHits");
            if (!host) Cases("MOBEVENT|" + Pair("5,#,#,1,7,Bat§hitres|1|0|hit|1|0|9|0", "6,3,4,1,7,Bat§hitres|1|0|hit|1|0|9|0"), "MobHits");
        }
        Cases($"PDOWN|{sender}|1|#|#|PrisonStart|#|#|idle", "PlayerDownStates");
        Cases($"EXITREADY|{sender}|#|#|1|1|0|1|PrisonStart", "ExitReadyStates");
        Cases($"INTERDOOR|{sender}|#|#|open|0|PrisonStart", "InterDoorEvents");
        Cases($"INTERELEVSTATE|{sender}|#|#|1|#|#|1|PrisonStart", "InterElevatorStateEvents");
        foreach (string form in new[] { "#|#", $"{sender}|#|#|1|PrisonStart" })
        {
            Cases("INTERELEV|" + form, "InterElevatorEvents");
            Cases("INTERPLATE|" + form, "InterPressurePlateEvents");
        }
        Cases("INTERCHEST|#|#|PrisonStart", "InterTreasureChestEvents");
        Cases("INTERVINELADDER|#|#|PrisonStart", "InterVineLadderEvents");
        Cases("INTERTELEPORT|#|#|PrisonStart", "InterTeleportEvents");
        Cases("INTERBREAK|#|#|PrisonStart", "InterBreakableGroundEvents");
        Cases("INTERPORTAL|show|#|#|PrisonStart", "InterPortalEvents");
        Cases("BOSSRUNE_UPDATE_CELLS|#|#|1|PrisonStart", "BossRuneUpdateCells");

        var position = typeof(NetNode).GetMethod("TryParsePositionLine", Static)!;
        foreach (string shape in new[] { "#|4", "4|#", $"{sender}|#|4", $"{sender}|4|#",
            $"{sender}|#|4|1|PrisonStart|1", $"{sender}|4|#|1|PrisonStart|1" })
        foreach (string value in invalid.Append("-10000000"))
        {
            object?[] args = new object?[position.GetParameters().Length];
            args[0] = shape.Replace("#", value);
            args[1] = sender;
            bool parsed = (bool)position.Invoke(null, args)!;
            if (value == "-10000000") { Check(parsed, "valid position"); valid++; }
            else if (parsed) leaked.Add("pose");
            else rejected++;
        }
        Console.WriteLine($"HOST-04 host={host} steam={steam} valid={valid} rejectedText={rejected} " +
            $"rejectedBinary={binary} leaks={string.Join(',', leaked)}");
        return leaked.Count;
    }
    // Measure the real loop with the same stream and dispatch on both builds.
    // The UTF-8 input allocation and the subsequent game-thread drain are outside the timer.
    public static double[] Benchmark(NetNode node, int length, int size, int repeats)
    {
        const string pose = "1|23|45|1|PrisonStart|";
        string line = "USER|1|" + new string('a', length - 7);
        var times = new double[repeats];
        for (int i = 0; i < repeats; i++)
        {
            string next = pose + (i + 1);
            using var stream = new Pieces(Encoding.UTF8.GetBytes(line + "\n" + next + "\n"), size, size);
            long start = Stopwatch.GetTimestamp();
            Read(node, stream);
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Check(node.RunOneReceive(false) == line && node.RunOneReceive(false) == next &&
                node.RunOneReceive(false) == null, "large line / pose FIFO");
        }
        return times;
    }
}
