# Managed endpoints only. No sockets, Steam initialization, native hooks or game objects.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$work = [IO.Directory]::CreateTempSubdirectory('tc-send-allocs-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:DCCM_MOB_WIRE_TEXT = $env:DCCM_MOB_SYNC_TRACE = $null
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    $path
}
& "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$source = "$work/SendChecks.cs"
@'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Network;
using HarmonyLib;
using Steamworks;
using State = NetNode.MobStateSnapshot;
using Peer = NetNode.ClientConnection;
using SteamPeer = NetNode.SteamClientConnection;

public static class SendChecks
{
    static int checks, failures;
    static readonly MemoryStream Replay = new();
    static void Check(bool ok, string name)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
    }
    static void Set(object obj, string name, object value) => AccessTools.Field(obj.GetType(), name).SetValue(obj, value);
    static T Blank<T>() where T : class
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    static void Wait(Task task) => task.WaitAsync(Timeout).GetAwaiter().GetResult();

    sealed class Capture : NetworkStream
    {
        Capture() : base(null!) {}
        public int Writes;
        public ReadOnlyMemory<byte> Last;
        public TaskCompletionSource? Hold;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            Last = data;
            Interlocked.Increment(ref Writes);
            return new(Hold?.Task ?? Task.CompletedTask);
        }
        public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
        protected override void Dispose(bool disposing) {}
    }
    sealed class Bridge : ISteamP2PBridge
    {
        public int Writes;
        public byte[]? Last;
        public ulong LastPeer;
        public EP2PSend LastMode;
        public TaskCompletionSource<bool>? Hold;
        public bool TrySend(ulong id, EP2PSend mode, int channel, byte[] payload, out string error)
        {
            ++Writes; Last = payload; LastPeer = id; LastMode = mode; error = ""; return true;
        }
        public Task<bool> SendTrackedAsync(ulong id, EP2PSend mode, int channel, byte[] payload)
        {
            TrySend(id, mode, channel, payload, out _);
            return Hold?.Task ?? Task.FromResult(true);
        }
        public bool TrySendPosition(ulong id, int channel, byte[] payload, out Task<bool> written)
        {
            written = SendTrackedAsync(id, EP2PSend.k_EP2PSendUnreliable, channel, payload);
            return true;
        }
        public bool IsRunning => true;
        public SteamConnect.HostLobbyResult? HostLobbyResult => null;
        public ulong LocalSteamId => 1;
        public void SetReliableFailureHandler(Action<ulong> handler) {}
        public void SealWrites() {}
        public bool TryClosePeer(ulong id) => throw new NotSupportedException();
        public Task<bool> ClosePeerAsync(ulong id) => throw new NotSupportedException();
        public bool TrySetRichPresence(string key, string value, out string error) => throw new NotSupportedException();
        public bool TryClearRichPresence(out string error) => throw new NotSupportedException();
        public bool TryReadPacket(out SteamP2PWorkerPacket packet) => throw new NotSupportedException();
        public bool TryReadWarning(out string warning) => throw new NotSupportedException();
        public bool TryReadSessionFail(out ulong id) => throw new NotSupportedException();
        public void Dispose() {}
    }

    static Peer TcpPeer(int id, Capture stream)
    {
        var peer = Blank<Peer>();
        Set(peer, "TcpWrites", new NetNode.TcpWriteQueue());
        Set(peer, "<AssignedId>k__BackingField", id);
        Set(peer, "<Stream>k__BackingField", stream);
        Set(peer, "<SendLock>k__BackingField", new SemaphoreSlim(1,1));
        peer.TryCompleteHandshake();
        return peer;
    }

    // Independent v4 writer for the exactly representable samples below.
    static byte[] BaseStateBytes(IReadOnlyList<State> rows)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        int count = rows.Count;
        writer.Write((byte)4);
        writer.Write((ushort)count);
        for (int i = 0; i < count; ++i)
        {
            var r = rows[i];
            writer.Write(r.Index); writer.Write(r.Generation);
            writer.Write((int)(r.X * 16)); writer.Write((int)(r.Y * 16));
            writer.Write((sbyte)r.Dir); writer.Write(r.Life); writer.Write(r.MaxLife);
            writer.Write((ulong)(r.Time * 1024)); writer.Write((int)(r.Dx * 1024)); writer.Write((int)(r.Dy * 1024));
            foreach (string field in new[] { r.AnimPayload, r.Type, r.StatePayload })
            {
                var bytes = Encoding.UTF8.GetBytes(field ?? "");
                writer.Write(checked((ushort)bytes.Length));
                writer.Write(bytes);
            }
        }
        return buffer.ToArray();
    }

    delegate bool BuildRaw(IReadOnlyList<State> rows, out byte[] bytes);
    delegate bool BuildLine(IReadOnlyList<State> rows, out string line);
    public static void Codec()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var type = typeof(NetNode).Assembly.GetType("DeadCellsMultiplayerMod.MobWireBinary", true)!;
        var binary = type.GetMethod("TryBuildMobStatesBinary", flags)!.CreateDelegate<BuildRaw>();
        var parse = type.GetMethod("TryParseMobStatesBase64", flags)!.CreateDelegate<Func<string,List<State>,bool>>();
        // Exercise the original send expression when measuring the unmodified DLL.
        bool OriginalLine(IReadOnlyList<State> rows, out string line)
        {
            bool ok = binary(rows, out var bytes);
            line = ok ? "MOBSTATE2|" + Convert.ToBase64String(bytes) + "\n" : "";
            return ok;
        }
        BuildLine build = type.GetMethod("TryBuildMobStatesLine", flags)?.CreateDelegate<BuildLine>() ?? OriginalLine;
        var decoded = new List<State>(16);
        State Row(string anim) => new(42, -0.0, -21.25, -1, 23, 101, anim, "босс", "冰🔥|~", 9, 1.625, -2.0, 0.125);
        string longest = new string('界', (6114 - BaseStateBytes([Row("")]).Length) / 3);
        State[] normal = [Row("a"), new(43, 0, 0, 0, 0, 0, null!, null!, null!, 9), Row("walk~0~1")];
        State[] empty = Enumerable.Repeat(normal[1], 12).ToArray();
        void Compare(State[] rows, string label)
        {
            var expected = BaseStateBytes(rows);
            string payload = Convert.ToBase64String(expected);
            Check(build(rows, out string line) && line == "MOBSTATE2|" + payload + "\n" &&
                binary(rows, out var bytes) && expected.AsSpan().SequenceEqual(bytes), "v4 bytes " + label);
            Check(!parse(" \t" + payload.Insert(4, "\r\n") + "\u2003", decoded) && parse(payload, decoded) &&
                BaseStateBytes(decoded).AsSpan().SequenceEqual(expected), "v4 round trip " + label);
        }
        Compare(normal, "UTF-8, signed zero, null fields and mixed rows");
        Compare([Row("")], "empty animation");
        Check(!build([Row("\ud800")], out _) && !binary([Row("\ud800")], out _), "reject unpaired surrogate");
        Compare([Row(longest)], "longest whole UTF-8 triples in one v4 frame");
        Compare(empty, "zero fields after large payload");
        Check(!build([Row(longest + "界")], out _) && !binary([Row(longest + "界")], out _) &&
            !build(Array.Empty<State>(), out _), "reject oversized UTF-8 segment and empty batch");
        string encoded = Convert.ToBase64String(BaseStateBytes(empty));
        Check(!parse("!!!", decoded) && decoded.Count == 0 &&
            !parse(encoded.PadRight(512 * 1024 + 1), decoded), "invalid and over-limit Base64");
        Check(parse(encoded, decoded) && !parse(encoded[..^4], decoded),
            "truncated batch cannot use bytes left by previous decode");

        // Warm delegates, pools and destination capacity. Empty fields decode to string.Empty.
        const int n = 2048;
        string expectedLine = "MOBSTATE2|" + Convert.ToBase64String(BaseStateBytes(normal)) + "\n";
        for (int i = 0; i < 256; i++)
        {
            build(normal, out _);
            parse(encoded, decoded);
        }
        long begin = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < n; i++)
            GC.KeepAlive(new string('x', expectedLine.Length));
        long output = GC.GetAllocatedBytesForCurrentThread() - begin;
        begin = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < n; i++)
            if (!build(normal, out string text) || text != expectedLine) throw new Exception("state encode mismatch");
        long sent = GC.GetAllocatedBytesForCurrentThread() - begin;
        begin = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < n; i++)
            if (!parse(encoded, decoded) || decoded.Count != empty.Length) throw new Exception("state decode mismatch");
        long read = GC.GetAllocatedBytesForCurrentThread() - begin;
        Check(sent <= output + n, $"v4 encode B/line={sent/(double)n:F2} including result={output/n}");
        Check(read <= n, $"v4 decode empty fields B/line={read/(double)n:F2}");
    }
    static readonly Func<NetNode,string,Task> Epoch = AccessTools.Method(
        typeof(NetNode).Assembly.GetType("CoopSyncFixes"), "SendWireFanout").CreateDelegate<Func<NetNode,string,Task>>();
    static readonly Func<NetNode,string,long,bool> Pose = AccessTools.Method(
        typeof(NetNode), "TryWritePosition").CreateDelegate<Func<NetNode,string,long,bool>>();
    const string Position = "1|11|22|1|Gate|5|0|0|0|1\n";
    const string Move = "MOBMOVE|2,4,5,1,17,run,0,0,0\n";
    const string Reliable = "MOBDIE|2|3|0|0|1|босс";
    static readonly State[] Rows = [new(1, 4, 5, 1, 30, 30, "run", "босс", "", 17)];
    static readonly string StateLine = "MOBSTATE2|" + Convert.ToBase64String(BaseStateBytes(Rows)) + "\n";

    // Match unavoidable ownership costs with the same runtime, outside the send loop.
    // A physical Steam packet or POS is retained. Each reliable TCP write has a distinct
    // completion and two pending peers also need a joint fence. No snapshot or Task[].
    static long Ownership(int bytes, int fences)
    {
        long start = GC.GetAllocatedBytesForCurrentThread();
        if (bytes != 0) GC.KeepAlive(new byte[bytes]);
        if (fences != 0)
        {
            var a = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (fences == 2)
            {
                var b = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                GC.KeepAlive(Task.WhenAll((ReadOnlySpan<Task>)[a.Task,b.Task]));
            }
            GC.KeepAlive(a);
        }
        return GC.GetAllocatedBytesForCurrentThread() - start;
    }

    // Same nullable third argument as the Harmony-aware Steam invocation. Measure the
    // reflection binder separately from payload and fan-out bookkeeping.
    static Task Probe(object peer, string line, EP2PSend? mode) => Task.CompletedTask;
    static long InvokeCost()
    {
        var probe = AccessTools.Method(typeof(SendChecks), nameof(Probe));
        object?[] args = [new object(), Move, null];
        for (int i = 0; i < 128; i++) probe.Invoke(null, args);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1024; i++) probe.Invoke(null, args);
        long cost = (GC.GetAllocatedBytesForCurrentThread() - start) / 1024;
        Check(cost <= 24, $"nullable Steam reflection B/invocation={cost}");
        return cost;
    }

    static void Measure(NetNode host, Capture[] streams, Bridge? steam, int peers, string line, string tag, bool epoch)
    {
        bool pose = tag == "POS", reliable = tag is "MOBSTATE2" or "reliable";
        Task Send()
        {
            if (!pose) return epoch ? Epoch(host, line) : host.SendLineSafe(line);
            if (!Pose(host, line, 5)) throw new Exception("pose rejected");
            return Task.CompletedTask;
        }
        var expected = Encoding.UTF8.GetBytes(line.EndsWith('\n') ? line : line + "\n");
        for (int i = 0; i < 128; i++) Wait(Send());
        long Owned() => Ownership(steam != null || pose ? expected.Length : 0, steam == null && reliable ? peers : 0);
        Owned();
        long owned = Owned() * (epoch && steam != null ? peers : 1);
        int before = steam?.Writes ?? streams.Sum(x => x.Writes);
        // Keep the 5 s aggregate reporting window out of this per-send sample.
        SetFlushTime();
        const int n = 2048;
        long allocated = 0;
        var pending = new Task[64];
        for (int batch = 0; batch < n / pending.Length; batch++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int j = 0; j < pending.Length; j++) pending[j] = Send();
            allocated += GC.GetAllocatedBytesForCurrentThread() - start;
            foreach (var task in pending) Wait(task); // join outside the measurement and stay below the FIFO bound
        }
        int after = steam?.Writes ?? streams.Sum(x => x.Writes);
        string label = $"{(steam == null ? "TCP" : "Steam")} peers={peers} {tag}" + (epoch ? " addressed" : "");
        Check(after - before == n * peers && (steam != null
            ? steam.Last.AsSpan().SequenceEqual(expected) && steam.LastPeer == (ulong)(peers + 1) &&
              steam.LastMode == (reliable ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliable)
            : streams.All(x => x.Last.Span.SequenceEqual(expected))), label + " delivered bytes and count");
        // Save the last actual framed packet of each fixture for base vs candidate comparison.
        if (steam != null) Replay.Write(steam.Last!);
        else foreach (var stream in streams) Replay.Write(stream.Last.Span);
        // Position.cs retains its own enum formatting. Allow one boxed enum there.
        long other = pose ? 24 : epoch && steam != null ? peers * InvokeCost() : 0;
        Check(allocated <= n * (owned + other + 1),
            $"{label} B/line={allocated/(double)n:F2} owned<={owned} extra={Math.Max(0, allocated/(double)n-owned):F2}");
    }
    static void SetFlushTime() =>
        AccessTools.Field(typeof(NetTrafficDiagnostics), "_lastFlushTicks").SetValue(null, Stopwatch.GetTimestamp());

    static void Pending(NetNode host, Capture[] streams, Bridge? steam)
    {
        // Keep the original ReadOnlyMemory/byte[] alive, not a copy captured at WriteAsync entry.
        if (steam != null) steam.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        else foreach (var stream in streams) stream.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SendMobStates(Rows);
        if (steam == null && !SpinWait.SpinUntil(() => streams.All(x => Volatile.Read(ref x.Writes) > 0), Timeout))
            throw new Exception("missing write");
        var retained = steam == null ? streams.Select(s => s.Last).ToArray() : new ReadOnlyMemory<byte>[] { steam.Last! };
        var task = Epoch(host, StateLine);
        byte[]? tracked = steam?.Last;
        Check(!task.IsCompleted, "pending addressed send returns outstanding fence");
        if (steam == null && streams.Length == 1)
        {
            var table = (Dictionary<int,Peer>)AccessTools.Field(typeof(NetNode), "_clients").GetValue(host)!;
            Check(ReferenceEquals(task, table[2].TcpWrites.Tail), "one addressed TCP peer returns its own task");
        }
        var expected = Encoding.UTF8.GetBytes(StateLine);
        // Drive the real producer repeatedly with different contents while the first write is parked.
        // Also warm FIFO capacity above the 64-write measurement burst.
        for (int i = 0; i < 96; i++) host.SendMobStates([new State(i + 1, 8, 2, -1, 7, 9, "run", "тест", "", 5)]);
        if (steam == null && streams.Length == 1)
        {
            var table = (Dictionary<int,Peer>)AccessTools.Field(typeof(NetNode), "_clients").GetValue(host)!;
            var broadcast = host.SendLineSafe(Reliable);
            Check(ReferenceEquals(broadcast, table[2].TcpWrites.Tail), "one TCP broadcast returns its own task");
        }
        Check(retained.All(m => m.Span.SequenceEqual(expected)) &&
            (tracked == null || tracked.AsSpan().SequenceEqual(expected)), "pending bytes survive subsequent state encodes");
        if (steam != null) steam.Hold!.SetResult(true);
        else
        {
            streams[0].Hold!.SetResult();
            if (streams.Length == 2)
            {
                Check(!task.IsCompleted, "second peer still owns joint fence");
                streams[1].Hold!.SetResult();
            }
        }
        Wait(task);
        Wait(host.SendLineSafe(Reliable));
    }

    static void Exercise(NetNode host, bool steam, int peers)
    {
        Set(host, "_useSteamTransport", steam);
        Set(host, "_realtimePacketBudget", new NetPacketBudget(int.MaxValue, 16));
        var bridge = steam ? new Bridge() : null;
        var streams = new Capture[peers];
        var tcp = new Dictionary<int,Peer>();
        var p2p = new Dictionary<int,SteamPeer>();
        for (int i = 0; i < peers; i++)
        {
            int id = i + 2;
            if (steam)
            {
                p2p.Add(id, new SteamPeer(new CSteamID((ulong)id), id));
                p2p[id].TryCompleteHandshake();
            }
            else tcp.Add(id, TcpPeer(id, streams[i] = Blank<Capture>()));
        }
        Set(host, "_steamBridge", bridge!);
        Set(host, "_steamClients", p2p);
        Set(host, "_clients", tcp);
        Pending(host, streams, bridge);
        Measure(host, streams, bridge, peers, StateLine, "MOBSTATE2", true);
        Measure(host, streams, bridge, peers, StateLine, "MOBSTATE2", false);
        Measure(host, streams, bridge, peers, Move, "MOBMOVE", true);
        Measure(host, streams, bridge, peers, Move, "MOBMOVE", false);
        Measure(host, streams, bridge, peers, Position, "POS", false);
        Measure(host, streams, bridge, peers, Reliable, "reliable", false);
        if (steam) p2p[2] = new SteamPeer(new CSteamID(101), 2);
        else tcp[2] = TcpPeer(2, streams[0] = Blank<Capture>());
        int count = bridge?.Writes ?? 0;
        Wait(host.SendLineSafe(Reliable));
        Check(bridge != null ? bridge.Writes - count == peers : streams[0].Writes == 1, "same-count replacement");
    }

    static readonly List<(string Line,long Arrival)> Seen = new();
    static bool Receive(string line, long arrival, ref ValueTask __result)
    {
        Seen.Add((line,arrival));
        __result = default;
        return false;
    }
    static void SteamLines(NetNode host)
    {
        var hooks = new Harmony("TwinCells.Offline.SendAllocs");
        hooks.Patch(AccessTools.Method(typeof(NetNode), "DispatchReceivedLine"),
            new HarmonyMethod(typeof(SendChecks), nameof(Receive)));
        var receive = AccessTools.Method(typeof(NetNode), "ProcessIncomingSteamPayloadAsync")
            .CreateDelegate<Func<string,int,SteamPeer?,CancellationToken,Task>>(host);
        const string input = "\n \t\r\n \u2003A|零 \r\nB\n\n C\t";
        Wait(receive(input, 2, null, default));
        Check(Seen.Select(x => x.Line).SequenceEqual(["A|零", "B", "C"]) &&
            Seen.All(x => x.Arrival == Seen[0].Arrival), "one arrival, Unicode trim, blanks and unterminated tail");
        Seen.Clear();
        Wait(receive(input, 2, null, new CancellationToken(true)));
        Check(Seen.Count == 0, "cancel before first nonempty Steam line");
        // No separator or trim: even the original line can be reused.
        for (int i = 0; i < 128; i++) { Seen.Clear(); Wait(receive(Reliable, 2, null, default)); }
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1024; i++) { Seen.Clear(); receive(Reliable, 2, null, default).GetAwaiter().GetResult(); }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(bytes <= 1024 && Seen.Count == 1, $"single Steam input B/line={bytes/1024.0:F2}");
    }
    public static void Run(NetNode host)
    {
        Codec();
        foreach (bool steam in new[] { false, true })
            foreach (int peers in new[] { 1, 2 })
                Exercise(host, steam, peers);
        SteamLines(host);
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Replay.ToArray()));
        Console.WriteLine($"SEND-REPLAY bytes={Replay.Length} sha256={digest}");
        Console.WriteLine($"SEND-ALLOCS checks={checks} passed={checks-failures} failed={failures}");
        if (failures != 0) throw new Exception("send allocation or wire regression");
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
$fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $source -References ($refs + $assembly.Location + "$work/GameProxy.dll") -AsPartsFixture
try {
    $fixture.GetType('SendChecks',$true)::Run((New-TestServer))
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    throw
} finally {
    $current.SetValue($null, $null)
}
