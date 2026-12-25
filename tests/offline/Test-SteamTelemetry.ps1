[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
# Fresh pwsh only. Replace both factories, IP discovery, network loops and all SDK boundaries.
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$refs = @('0Harmony.dll','Steamworks.NET.dll','Serilog.dll','ModCore.dll','ModCore.Common.dll') |
    ForEach-Object { Join-Path $RefDir $_ }
$refs += Join-Path $Build 'mod/TwinCells/TwinCells.dll'
$source = @'
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Network;
using HarmonyLib;
using Steamworks;
using TwinCells.Diagnostics;
using Native = DeadCellsMultiplayerMod.SteamP2PInProcessBridge;
using Worker = DeadCellsMultiplayerMod.SteamP2PWorkerBridge;

public static class SteamTelemetryProbe
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    const EP2PSend U = EP2PSend.k_EP2PSendUnreliable, R = EP2PSend.k_EP2PSendReliable;
    static long now;
    static int stateCalls, pollThread, wrongThread, sends, callbacks;
    static readonly object monitor = typeof(ModEntry).GetField("s_steamCallbackPumpLock", Any)!.GetValue(null)!;
    static void Set(object obj, string key, object value) => obj.GetType().GetField(key, Any)!.SetValue(obj, value);
    static void Check(bool ok, string why) { if (!ok) throw new Exception(why); }
    static int failures;
    static void Case(string name, Action test)
    {
        try { test(); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { failures++; Console.WriteLine($"FAIL {name}: {ex.GetBaseException().Message}"); }
    }
    sealed class Sink : Serilog.Core.ILogEventSink
    {
        internal readonly List<string> Lines = new();
        public void Emit(Serilog.Events.LogEvent e) => Lines.Add(e.RenderMessage(CultureInfo.InvariantCulture));
    }

    static Dictionary<string, double> Flush(string role, params (string key, double value)[] expected)
    {
        int before = stateCalls;
        var lines = new List<string>();
        PerfCounters.TryFlush(lines.Add, role, now += 5 * Stopwatch.Frequency);
        Check(stateCalls == before, "flush called the SDK");
        return Window(lines, role, expected);
    }

    static Dictionary<string, double> Window(List<string> lines, string role, params (string key, double value)[] expected)
    {
        var line = lines.SingleOrDefault(x => x.StartsWith($"[TwinCells.Perf] g=STEAM role={role} "));
        Check(line != null, "missing STEAM window");
        Console.WriteLine(line);
        var data = line!.Split(' ').Skip(3).Select(x => x.Split('='))
            .ToDictionary(x => x[0], x => double.Parse(x[1], CultureInfo.InvariantCulture));
        foreach (var (key, value) in expected) Check(data[key] == value, $"expected {key}={value}, got {data[key]}");
        return data;
    }

    static void Warmup()
    {
        // Same private writer and tracked KICK as MenuExitPreparation. Wait for both gauge writes.
        var queue = new SteamOutboundQueue(static _ => {}, static _ => {});
        Check(queue.TryEnqueueTracked(new(1, R, 1, "KICK\n"u8.ToArray(), null), out var done, out _), "warm-up admission");
        queue.SealWrites();
        Check(done.WaitAsync(TimeSpan.FromSeconds(5)).Result, "warm-up receipt");
        queue.WhenDrained().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        var lines = new List<string>();
        PerfCounters.TryFlush(lines.Add, "Host", now += 5 * Stopwatch.Frequency);
        Check(!lines.Any(x => x.Contains(" g=STEAM ")), "warm-up leaked into LAN: " + string.Join(" ", lines));
    }

    static void Queue()
    {
        using var parked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var seen = new List<int>();
        var fifo = new SteamOutboundQueue(item => {
            parked.Set();
            Check(release.Wait(10000), "writer timeout");
            seen.Add(item.Bytes);
        }, _ => {}) { Measured = true };
        void Offer(SteamWrite write, string reason = "")
        {
            bool ok = fifo.TryEnqueue(write, out string error);
            Check(ok == (reason == "") && reason == error, $"admission '{error}', expected '{reason}'");
        }
        int[] sizes = [1,256,257,512,513,768,769,1024,1025,1100,1101,1200,1201,1400,1401];
        try
        {
            Offer(new(1, R, 1, new byte[7], null));
            Check(parked.Wait(4000), "writer did not park");
            foreach (int n in sizes) Offer(new(1, U, 1, new byte[n], null));
            Thread.Sleep(20);
            Offer(new(1, R, 1, new byte[1401], null));
            var d = Flush("Host", ("fifo",16), ("fifoMax",16), ("u256",2), ("u512",2), ("u768",2),
                ("u1024",2), ("u1100",2), ("u1200",2), ("u1400",2), ("uLarger",1), ("uOver1100",5));
            Check(d["oldestMsMax"] >= 10, "oldest queued packet age missing while blocked");
            for (int i = 16; i < 384; i++) Offer(new(1, R, 1, [1], null));
            Flush("Host", ("fifo",384), ("fifoMax",384));
            Offer(new(1, U, 1, [1], null), "Steam writer queue is full");
            Offer(new(2, U, 1, new byte[4194305], null), "Steam writer queue is full");
            // A whole window can consist of rejected offers while the same head is stalled.
            var full = Flush("Host", ("fifo",384), ("fifoMax",384), ("rejectSlots",1), ("rejectBytes",1));
            Check(full["oldestMsMax"] >= d["oldestMsMax"], "head age regressed during saturation");
            Offer(new(1, default, 0, null, null));
            Offer(new(1, default, 0, null, null));
            Offer(new(1, U, 1, [1], null), "Steam peer is closing");
            fifo.FailReliable(3, "Steam send failed to 3 (k_EP2PSendReliable, ch=1)");
            Offer(new(3, U, 1, [1], null), "Steam peer write failed");
            fifo.SealWrites();
            Offer(new(4, U, 1, [1], null), "Steam writer is closed");
        }
        finally { release.Set(); fifo.WhenDrained().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
        Check(seen.Count == 386 && seen.Skip(1).Take(sizes.Length).SequenceEqual(sizes) && seen[^1] == 0, "FIFO order");
        Flush("Host", ("fifo",0), ("fifoMax",385), ("rejectSlots",0), ("rejectBytes",0), ("rejectClosing",1),
            ("rejectFailed",1), ("rejectClosed",1), ("rejectSdkR",1), ("u256",0), ("uOver1100",0));
    }

    static Native native = null!;
    static int attempts;
    static bool fallback;
    static bool Factory(ref ISteamP2PBridge? bridge, ref string error, ref bool __result)
    {
        bridge = fallback ? null : native;
        error = fallback ? "SteamAPI is unavailable in the game process" : "";
        __result = !fallback;
        return false;
    }
    static bool Retry(ref Worker? bridge, ref string error, ref bool __result)
    {
        __result = ++attempts == 2;
        error = __result ? "" : "retry";
        bridge = __result ? (Worker)RuntimeHelpers.GetUninitializedObject(typeof(Worker)) : null;
        if (bridge != null)
        {
            Set(bridge, "_commandSync", new object());
            Set(bridge, "_warnings", new ConcurrentQueue<string>());
            Set(bridge, "<HostLobbyResult>k__BackingField", new SteamConnect.HostLobbyResult { Success = true });
        }
        return false;
    }
    static bool Local(ref string __result) { __result = "127.0.0.1"; return false; }
    static bool StopLoop(ref Task __result) { __result = Task.CompletedTask; return false; }
    static void Start(NetNode node, NetRole role, bool retry)
    {
        attempts = 0;
        fallback = retry;
        var sink = new Sink();
        using var log = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        Set(node, "_log", log);
        typeof(NetNode).GetMethod("StartSteam" + role, Any)!.Invoke(node, null);
        Set(node, "_log", Serilog.Log.Logger);
        Check(attempts == (retry ? 2 : 0), "worker attempts");
        // No peer, no HELLO, no traffic flush. Retry and publication are distinct events.
        var starts = sink.Lines.Where(x => x.StartsWith($"[NetNode][Steam] {role} started with Steam P2P transport")).ToArray();
        foreach (var line in starts) Console.WriteLine(line);
        string fields = retry ? "path=worker reason=workerApi" : "path=bridge reason=none";
        bool immediate = starts.Length == 1 && starts[0].EndsWith(fields, StringComparison.Ordinal);
        Flush(role.ToString(), ("bridge",retry ? 0 : 1), ("worker",retry ? 1 : 0), ("workerApi",retry ? 1 : 0));
        Check(immediate, "expected one start before flush: " + fields);
    }

    static void Invalid()
    {
        void Refuse(ISteamP2PBridge bridge, bool isWorker)
        {
            void All(byte[] bytes)
            {
                Check(!bridge.TrySend(101, U, 1, bytes, out var error) &&
                    error == (isWorker ? "Steam P2P worker is not available" : "Steam P2P fallback is not available"), "send refusal");
                Check(!bridge.TrySendPosition(101, 1, bytes, out var written) && !written.Result, "position refusal");
                Check(!bridge.SendTrackedAsync(101, R, 1, bytes).Result, "tracked refusal");
            }
            All([]);
            Check(!bridge.TrySendPosition(0, 1, [1], out var zero) && !zero.Result &&
                !bridge.SendTrackedAsync(0, R, 1, [1]).Result, "zero peer");
            if (isWorker) Set(bridge, "_disposed", true);
            else Set(bridge, "_disposeState", 1);
            All([1]);
        }
        Refuse((Native)RuntimeHelpers.GetUninitializedObject(typeof(Native)), false);
        Refuse((Worker)RuntimeHelpers.GetUninitializedObject(typeof(Worker)), true);
        Flush("Client", ("rejectInvalid",16), ("rejectPeer",0), ("rejectClosed",0));
    }

    static int workerSends = -1;
    static void WorkerFailures(NetNode host)
    {
        var worker = (Worker)RuntimeHelpers.GetUninitializedObject(typeof(Worker));
        var warnings = new ConcurrentQueue<string>();
        var packets = Channel.CreateUnbounded<SteamP2PWorkerPacket>();
        packets.Writer.Complete(); // Stop the real reader after its first pass.
        Set(worker, "_commandSync", new object());
        Set(worker, "_warnings", warnings);
        Set(worker, "_sessionFailSteamIds", new ConcurrentQueue<ulong>());
        Set(worker, "_packets", packets);
        void Read()
        {
            var read = typeof(NetNode).GetMethod("ReadSteamPackets", Any)!;
            var task = (Task)read.Invoke(host, [worker, CancellationToken.None])!;
            task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Check(warnings.IsEmpty, "worker warnings not drained");
        }

        // Use the producer's actual warning text so a future IPC rename cannot silently break counting.
        var handle = typeof(SteamP2PWorker).GetMethod("HandleCommand", Any)!;
        workerSends = 0;
        foreach (ulong peer in new ulong[]{101,101,202})
        {
            var command = new WorkerCommand { Type = WorkerCommandTypes.Send, SteamId = peer,
                SendType = U.ToString(), Channel = 1, Payload = "AQ==" };
            using var buffer = new MemoryStream();
            using var writer = new StreamWriter(buffer);
            Check((bool)handle.Invoke(null, [command, writer, "client", 101UL, 0UL, true])!, "worker terminated");
            var evt = JsonSerializer.Deserialize<WorkerEvent>(buffer.ToArray())!;
            Check(evt.Type == WorkerEventTypes.Warning, "expected warning");
            warnings.Enqueue(evt.Error);
        }
        warnings.Enqueue("Steam reliable write failed to 101: Steam send failed to 101");
        Read();
        Check(workerSends == 2, "wrong worker retry count");
        Flush("Host", ("rejectSdkU",1), ("rejectSdkError",1), ("rejectPeer",1), ("rejectSdkR",0),
            ("rejectWrite",0), ("rejectInvalid",0));

        // The queue counts the refusal. Reading its admission warning must not count it again.
        Check(!worker.TrySend(101, R, 1, new byte[8 * 1024 * 1024 + 1], out var error) &&
            error == "Steam writer queue is full" && warnings.Count == 1, "worker admission");
        Read();
        Flush("Host", ("rejectBytes",1), ("rejectSlots",0), ("rejectInvalid",0), ("rejectWrite",0),
            ("rejectSdkU",0), ("rejectSdkR",0), ("rejectSdkError",0), ("rejectPeer",0));

        // A closed in-memory stream fails both real command writes without opening a pipe.
        var closed = new StreamWriter(new MemoryStream());
        closed.Dispose();
        Set(worker, "_commandWriter", closed);
        foreach (var mode in new[]{U,R})
            Check(!worker.SendTrackedAsync(101, mode, 1, [1]).WaitAsync(TimeSpan.FromSeconds(5)).Result, "pipe accepted");
        Check(warnings.Count == 2, "pipe warnings");
        Read();
        Flush("Host", ("rejectWrite",2), ("rejectSdkU",0), ("rejectSdkR",0), ("rejectSdkError",0),
            ("rejectPeer",0), ("rejectInvalid",0), ("rejectFailed",0), ("fifoMax",1), ("u256",1));
    }

    static void VerifyPoll()
    {
        if (pollThread != Environment.CurrentManagedThreadId || !Monitor.IsEntered(monitor)) wrongThread++;
    }
    static readonly CancellationTokenSource stopPoll = new();
    static object? hostSlots;
    static bool SkipTimer() => false;
    static bool Available(ref bool __result) { VerifyPoll(); stopPoll.Cancel(); __result = false; return false; }
    static bool State(CSteamID __0, ref P2PSessionState_t __1, ref bool __result)
    {
        VerifyPoll();
        if (hostSlots != null && Monitor.IsEntered(hostSlots)) wrongThread++;
        if (__0.m_SteamID != 101 && !(hostSlots != null && __0.m_SteamID == 202)) wrongThread++;
        if (++stateCalls == 2) throw new InvalidOperationException("fake SDK failure");
        if (__0.m_SteamID == 202) { __result = false; return false; }
        __1 = stateCalls switch
        {
            5 => new() { m_bConnecting = 1, m_nBytesQueuedForSend = 8888 },
            6 => new() { m_eP2PSessionError = 1, m_nBytesQueuedForSend = 9999 },
            7 => new() { m_nBytesQueuedForSend = 7777 },
            _ => new() { m_bConnectionActive = 1, m_bUsingRelay = 1, m_nBytesQueuedForSend = 5678 }
        };
        __result = true;
        return false;
    }
    static bool Send(ref bool __result)
    {
        if (workerSends >= 0)
        {
            __result = false;
            if (++workerSends == 2) throw new IOException("worker SDK exception");
            return false;
        }
        if (!Monitor.IsEntered(monitor)) wrongThread++;
        __result = false;
        if (++sends == 2) throw new InvalidOperationException("fake SDK failure");
        return false;
    }
    static bool Pump() { if (!Monitor.IsEntered(monitor)) wrongThread++; callbacks++; return false; }
    static void Measure(NetNode client)
    {
        var sample = typeof(NetNode).GetMethod("SampleSteamState", Any)!;
        var type = typeof(NetNode).Assembly.GetType("DeadCellsMultiplayerMod.SteamTelemetry", true)!;
        var observer = type.GetMethod("ObserveCallbacks", Any)!.CreateDelegate<Action<long>>();
        // Release the monitor only once the contender reports a miss. No scheduling assumptions.
        T Block<T>(string field, Func<T> start) where T : Task
        {
            object busy = type.GetField(field, Any)!.GetValue(null)!;
            var count = busy.GetType().GetField("_value", Any)!;
            lock (monitor)
            {
                var task = start();
                Check(SpinWait.SpinUntil(() => (long)count.GetValue(busy)! > 0, 5000), field);
                return task;
            }
        }
        bool Callbacks() => (bool)typeof(ModEntry).GetMethod("TryRunSteamCallbacksSerialized", Any)!.Invoke(null, [observer])!;
        lock (monitor) Check(!Task.Run(Callbacks).WaitAsync(TimeSpan.FromSeconds(4)).Result, "busy callbacks ran");
        Check(Callbacks() && callbacks == 1, "callback skipped");
        Block("PollBusy", () => Task.Run(() => {
            pollThread = Environment.CurrentManagedThreadId;
            Set(client, "_nextSteamStateTicks", 1L);
            var read = typeof(NetNode).GetMethod("ReadSteamPackets", Any)!;
            var task = (Task)read.Invoke(client, [native, stopPoll.Token])!;
            try { task.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (stopPoll.IsCancellationRequested) { }
            Check(stopPoll.IsCancellationRequested && stateCalls == 1, "reader did not sample on idle poll");
            sample.Invoke(client, [native]);
            Check(stateCalls == 1, "state sampling interval");
            Set(client, "_nextSteamStateTicks", 1L);
            sample.Invoke(client, [native]);
            sample.Invoke(client, [native]);
            pollThread = 0;
        })).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Check(!native.TrySend(102, U, 1, [1], out _) && !native.TrySend(0, U, 1, [1], out _), "invalid peer");
        Task<bool> SendOne() => native.SendTrackedAsync(101, U, 1, [1]);
        Check(!Block("SendBusy", SendOne).WaitAsync(TimeSpan.FromSeconds(5)).Result, "SDK rejection");
        Check(!SendOne().WaitAsync(TimeSpan.FromSeconds(5)).Result, "SDK exception");
        // The last window goes through the built player sink. No extra send errors or second row inside 5 s.
        var sink = new Sink();
        using var log = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        NetTrafficDiagnostics.TryFlush(log, "Client");
        NetTrafficDiagnostics.TryFlush(log, "Client");
        AccessTools.Method(typeof(PerfCounters), "Finish")?.Invoke(null, null); // a pool thread writes the window
        var traffic = sink.Lines.Single(x => x.StartsWith("[NetTraffic] PERF"));
        Console.WriteLine(traffic);
        Check(traffic.Contains(" sendErrors=0 "), "send error accounting changed");
        var data = Window(sink.Lines, "Client", ("bridge",0), ("worker",0), ("workerApi",0), ("relay",1), ("queuedBytes",5678),
            ("stateSamples",1), ("stateMiss",1), ("callbacksBusy",1), ("rejectPeer",1), ("rejectInvalid",1),
            ("rejectSdkU",1), ("rejectSdkError",1), ("pollBusy",1), ("sendBusy",1));
        foreach (var key in new[]{"pollMsP95","sendMsP95","callbacksMsP95"}) Check(data[key] > 0, key);
        Check(wrongThread == 0 && stateCalls == 2 && sends == 2, "SDK thread, monitor, rate limit or reliability");
    }

    static void CheckAllocation()
    {
        var type = typeof(NetNode).Assembly.GetType("DeadCellsMultiplayerMod.SteamTelemetry", true)!;
        var size = type.GetMethod("Unreliable", Any)!.CreateDelegate<Action<int>>();
        size(1101);
        long baseline = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20000; i++) size(1101);
        Check(GC.GetAllocatedBytesForCurrentThread() == baseline, "unreliable counter allocated");
    }

    static void HostState(NetNode host)
    {
        hostSlots = typeof(NetNode).GetField("_clientsLock", Any)!.GetValue(host)!;
        var sample = typeof(NetNode).GetMethod("SampleSteamState", Any)!;
        var owner = (Native)RuntimeHelpers.GetUninitializedObject(typeof(Native));
        Set(owner, "_role", NetRole.Host);
        typeof(Native).GetField("s_sdkOwner", Any)!.SetValue(null, owner);
        Task.Run(() => {
            pollThread = Environment.CurrentManagedThreadId;
            Set(host, "_nextSteamStateTicks", 1L);
            sample.Invoke(host, [owner]);
            Set(owner, "_retiring", true);
            Set(host, "_nextSteamStateTicks", 1L);
            sample.Invoke(host, [owner]);
            pollThread = 0;
        }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Check(stateCalls == 4 && wrongThread == 0, "host state query, slot lock or retiring owner");
        now = Stopwatch.GetTimestamp();
        Flush("Host", ("stateSamples",1), ("stateMiss",1), ("relay",1), ("queuedBytes",5678));
    }

    static void Inactive()
    {
        typeof(Native).GetField("s_sdkOwner", Any)!.SetValue(null, native);
        pollThread = Environment.CurrentManagedThreadId;
        for (int i = 0; i < 4; i++) native.SampleSessionState(101);
        pollThread = 0;
        Check(stateCalls == 8 && wrongThread == 0, "inactive sample thread");
        Flush("Client", ("stateSamples",1), ("stateMiss",3), ("relay",1), ("queuedBytes",5678), ("queuedBytesMax",5678));
    }

    public static void Run(NetNode host, NetNode client, NetNode fallbackClient)
    {
        Case("R1.2 warm-up", Warmup);
        Queue();
        var hooks = new Harmony("TwinCells.Offline.SteamTelemetry");
        void Stub(Type type, string name, string fake) =>
            hooks.Patch(type.GetMethod(name, Any)!, prefix: new HarmonyMethod(typeof(SteamTelemetryProbe), fake));
        hooks.Patch(typeof(SteamPollTimer).GetConstructor(Any, null, Type.EmptyTypes, null)!,
            prefix: new HarmonyMethod(typeof(SteamTelemetryProbe), nameof(SkipTimer)));
        Stub(typeof(SteamPollTimer), "WaitForPoll", nameof(SkipTimer));
        Stub(typeof(SteamConnect), "ResolveBestHostIp", nameof(Local));
        Stub(typeof(Native), "TryStartHost", nameof(Factory));
        Stub(typeof(Native), "TryStartClient", nameof(Factory));
        Stub(typeof(Worker), "TryStart", nameof(Retry));
        foreach (var name in new[]{"SteamBridgeLoop","SteamKeepAliveLoop","ConnectWithRetrySteamBridgeAsync"})
            Stub(typeof(NetNode), name, nameof(StopLoop));
        Stub(typeof(SteamAPI), "RunCallbacks", nameof(Pump));
        Stub(typeof(SteamNetworking), "IsP2PPacketAvailable", nameof(Available));
        Stub(typeof(SteamNetworking), "ReadP2PPacket", nameof(Available));
        Stub(typeof(SteamNetworking), "GetP2PSessionState", nameof(State));
        Stub(typeof(SteamNetworking), "SendP2PPacket", nameof(Send));
        native = (Native)RuntimeHelpers.GetUninitializedObject(typeof(Native));
        var write = typeof(Native).GetMethod("WritePacketOrClose", Any)!.CreateDelegate<Action<SteamWrite>>(native);
        Set(native, "_outbound", new SteamOutboundQueue(write, _ => {}));
        Set(native, "_warnings", new ConcurrentQueue<string>());
        Set(native, "_sessionFails", new ConcurrentQueue<ulong>());
        Set(native, "_role", NetRole.Client);
        Set(native, "_hostSteamId", 101UL);
        Set(client, "_steamHostId", new CSteamID(101));
        Case("R1.1 worker retry", () => Start(host, NetRole.Host, true));
        Set(fallbackClient, "_steamHostId", new CSteamID(101));
        Case("R1.1 worker before HELLO", () => Start(fallbackClient, NetRole.Client, true));
        typeof(Native).GetField("s_sdkOwner", Any)!.SetValue(null, native);
        Case("R1.1 bridge", () => Start(client, NetRole.Client, false));
        Measure(client);
        HostState(host);
        Case("R1.3 worker refusals", Invalid);
        Case("R1.4 inactive", Inactive);
        Case("R1.5 worker warnings and pipe", () => WorkerFailures(host));
        CheckAllocation();
        Check(failures == 0, $"{failures} Steam telemetry cases failed");
        Console.WriteLine("PASS Steam telemetry, FIFO, fallback, SDK thread and monitor");
    }
}
'@
$file = Join-Path ([IO.Path]::GetTempPath()) "tc-steam-telemetry-$PID.cs"
try {
    [IO.File]::WriteAllText($file, $source)
    $probe = & "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -Sources $file -References $refs
    $server = New-TestServer
    $peers = $nodeType.GetField('_steamClients',$instance).GetValue($server)
    $peers.Add(2,(New-TestPeer 101 2))
    $peers.Add(3,(New-TestPeer 202 3))
    $probe.GetType('SteamTelemetryProbe', $true)::Run($server, (New-Client $true), (New-Client $true))
} finally {
    Remove-Item -LiteralPath $file -ErrorAction SilentlyContinue
}
