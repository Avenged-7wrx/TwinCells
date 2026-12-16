using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;

public static partial class SteamLifecycleProbe
{
    const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    static object Get(object target, string field) => target.GetType().GetField(field, Instance)!.GetValue(target)!;
    static void Set(object target, string field, object? value) => target.GetType().GetField(field, Instance)!.SetValue(target, value);
    static object? Call(object target, string method, params object?[] args) => target.GetType().GetMethod(method, Instance)!.Invoke(target, args);
    static object EmptyBridge(object node, string name) => RuntimeHelpers.GetUninitializedObject(node.GetType().Assembly.GetType("DeadCellsMultiplayerMod." + name, true)!);
    static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }
    static bool Send(object bridge, ulong peer, string text)
    {
        var mode = bridge.GetType().GetMethod("TrySend", Instance)!.GetParameters()[1].ParameterType;
        return (bool)Call(bridge, "TrySend", peer, Enum.Parse(mode, "k_EP2PSendReliable"), 1, Encoding.UTF8.GetBytes(text), null)!;
    }
    sealed class Pipe() : StreamWriter(Stream.Null)
    {
        public readonly ManualResetEventSlim Parked = new();
        public readonly ManualResetEventSlim Release = new();
        public readonly ConcurrentQueue<ulong> Closes = new();
        public override void WriteLine(string? json)
        {
            using var doc = JsonDocument.Parse(json!);
            var command = doc.RootElement;
            var kind = command.GetProperty("Type").GetString();
            if (kind == "closePeer") Closes.Enqueue(command.GetProperty("SteamId").GetUInt64());
            if (kind == "send" && Encoding.UTF8.GetString(command.GetProperty("Payload").GetBytesFromBase64()) == "hold")
            {
                Parked.Set();
                Check(Release.Wait(5000), "worker fixture timeout");
            }
        }
    }
    static object Worker(object node, Pipe writer)
    {
        var bridge = EmptyBridge(node, "SteamP2PWorkerBridge");
        Set(bridge, "_commandWriter", writer);
        Set(bridge, "_commandSync", new object());
        Set(bridge, "_warnings", new ConcurrentQueue<string>());
        Set(node, "_steamBridge", bridge);
        return bridge;
    }

    public static void Close(object node, object peer)
    {
        using var writer = new Pipe();
        var bridge = Worker(node, writer);
        var active = (IDictionary)Get(node, "_steamClients");
        var addresses = (IDictionary)Get(node, "_steamClientIdsBySteam");
        var slots = (System.Collections.Generic.HashSet<int>)Get(node, "_usedClientIds");
        active.Add(2, peer);
        addresses.Add(202UL, 2);
        slots.Add(2);
        var remote = peer.GetType().GetProperty("SteamId")!.GetValue(peer);
        bool Rejoin() => (bool)Call(node, "TryGetOrRegisterSteamClient", remote, null)!;
        bool reserved, third, fastRejoin;
        try
        {
            Check(Send(bridge, 101, "hold") && writer.Parked.Wait(3000), "worker not parked");
            for (int i = 0; i < 512; ++i) Check(Send(bridge, 101, "fill"), "backlog setup failed");
            Check((bool)Call(bridge, "TryClosePeer", 101UL)! && (bool)Call(bridge, "TryClosePeer", 101UL)!, "duplicate close rejected");
            Call(node, "CleanupHostSteamClient", peer);
            reserved = addresses.Contains(202UL) && slots.Contains(2);
            fastRejoin = Rejoin();
            third = (bool)Call(bridge, "TryClosePeer", 303UL)!;
        }
        finally { writer.Release.Set(); }
        var queue = bridge.GetType().GetProperty("Outbound", Instance)!.GetValue(bridge)!;
        ((Task)Call(queue, "WhenDrained")!).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        var writes = writer.Closes.ToArray();
        Console.WriteLine($"close: reserved={reserved}, premature same-account rejoin={fastRejoin}, third accepted={third}, writes={string.Join(",", writes)}");
        Check(reserved && !fastRejoin && third && writes.SequenceEqual(new ulong[] {101,202,303}), "reserved close or address lifetime regression");

        // Pipe drain alone cannot release a slot. Route the real worker's result through its event reader.
        Check(!Rejoin() && (bool)Call(bridge, "TryClosePeer", 202UL)! && writer.Closes.Count == 3, "peer reused after pipe flush before SDK close");
        var assembly = node.GetType().Assembly;
        var sdk = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "Steamworks.NET");
        var harmony = new Harmony("TwinCells.Offline.Lifecycle.CloseAck");
        harmony.Patch(sdk.GetType("Steamworks.SteamNetworking")!.GetMethod("CloseP2PSessionWithUser")!, prefix: new HarmonyMethod(typeof(SteamLifecycleProbe), nameof(CloseStub)));
        harmony.Patch(sdk.GetType("Steamworks.SteamAPI")!.GetMethod("RunCallbacks")!, prefix: new HarmonyMethod(typeof(SteamLifecycleProbe), nameof(Skip)));
        harmony.Patch(node.GetType().GetMethod("SendInitialStateToSteamClient", Instance)!, prefix: new HarmonyMethod(typeof(SteamLifecycleProbe), nameof(SkipReplay)));
        var commandType = assembly.GetType("DeadCellsMultiplayerMod.WorkerCommand", true)!;
        var close = Activator.CreateInstance(commandType)!;
        commandType.GetProperty("Type")!.SetValue(close, "closePeer");
        commandType.GetProperty("SteamId")!.SetValue(close, 202UL);
        using var stream = new MemoryStream();
        using var output = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true);
        var worker = assembly.GetType("DeadCellsMultiplayerMod.SteamP2PWorker", true)!;
        worker.GetMethod("HandleCommand", Static)!.Invoke(null, new object?[] {close, output, "host", 0UL, 0UL, true});
        stream.Position = 0;
        using var messages = new StreamReader(stream);
        using var reader = new AckReader(messages.ReadLine()!);
        Set(bridge, "_eventReader", reader);
        var packetType = assembly.GetType("DeadCellsMultiplayerMod.SteamP2PWorkerPacket", true)!;
        var channel = typeof(System.Threading.Channels.Channel).GetMethods().Single(m => m.Name == "CreateUnbounded" && m.GetParameters().Length == 0);
        Set(bridge, "_packets", channel.MakeGenericMethod(packetType).Invoke(null, null));
        var events = (Task)Call(bridge, "EventReaderLoop", CancellationToken.None)!;
        Check(SpinWait.SpinUntil(() => { lock (Get(node, "_clientsLock")) return !addresses.Contains(202UL); }, 3000), "SDK receipt did not release address");
        var rejoiners = Enumerable.Range(0, 8).Select(_ => Task.Run(Rejoin)).ToArray();
        Task.WaitAll(rejoiners);
        Check(rejoiners.All(t => t.Result) && active.Count == 1 && slots.Count == 1 &&
              (int)addresses[202UL]! == 2 && !ReferenceEquals(active[2], peer), "concurrent rejoin reused or duplicated old slot");
        Console.WriteLine("PASS same account held through worker SDK ACK and rejoined slot 2");
        ((IDisposable)bridge).Dispose();
        reader.Eof.TrySetResult(null);
        events.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
    }
    sealed class AckReader(string ack) : StreamReader(Stream.Null)
    {
        public readonly TaskCompletionSource<string?> Eof = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int count;
        public override Task<string?> ReadLineAsync() => ++count == 1 ? Task.FromResult<string?>(ack) : Eof.Task;
    }
    public static bool SkipReplay(ref Task __result) { __result = Task.CompletedTask; return false; }

    static ManualResetEventSlim first = new(), tail = new(), releaseFirst = new(), releaseTail = new();
    static long controlAt;
    static volatile bool parkControl;
    static bool installed;
    static object Native(object node)
    {
        var bridge = EmptyBridge(node, "SteamP2PInProcessBridge");
        var assembly = node.GetType().Assembly;
        var queueType = assembly.GetType("DeadCellsMultiplayerMod.SteamOutboundQueue", true)!;
        var write = assembly.GetType("DeadCellsMultiplayerMod.SteamWrite", true)!;
        var consumer = bridge.GetType().GetMethod("WritePacketOrClose", Instance)!.CreateDelegate(typeof(Action<>).MakeGenericType(write), bridge);
        Set(bridge, "_outbound", Activator.CreateInstance(queueType, consumer, (Action<string>)Console.WriteLine));
        bridge.GetType().GetField("s_sdkOwner", Static)!.SetValue(null, bridge);
        Set(bridge, "_acceptedPeers", new ConcurrentDictionary<ulong,byte>());
        Set(bridge, "_warnings", new ConcurrentQueue<string>());
        Set(node, "_steamBridge", bridge);
        if (!installed)
        {
            var sdk = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "Steamworks.NET");
            var patch = new Harmony("TwinCells.Offline.Lifecycle");
            patch.Patch(sdk.GetType("Steamworks.SteamNetworking")!.GetMethod("SendP2PPacket")!, prefix: new HarmonyMethod(typeof(SteamLifecycleProbe), nameof(SendStub)));
            patch.Patch(sdk.GetType("Steamworks.SteamNetworking")!.GetMethod("CloseP2PSessionWithUser")!, prefix: new HarmonyMethod(typeof(SteamLifecycleProbe), nameof(CloseStub)));
            patch.Patch(sdk.GetType("Steamworks.SteamFriends")!.GetMethod("ClearRichPresence")!, prefix: new HarmonyMethod(typeof(SteamLifecycleProbe), nameof(Skip)));
            installed = true;
        }
        return bridge;
    }
    public static bool Skip() => false;
    public static bool CloseStub(ref bool __result) { __result = true; return false; }
    public static bool SendStub(byte[] __1, ref bool __result)
    {
        var line = Encoding.UTF8.GetString(__1).TrimEnd();
        if (line == "hold-before") { first.Set(); Check(releaseFirst.Wait(5000), "head timeout"); }
        if (line == "hold-after") { tail.Set(); Check(releaseTail.Wait(5000), "tail timeout"); }
        if (line is "KICK" or "BYE")
        {
            if (parkControl) { first.Set(); Check(releaseFirst.Wait(3000), "specific control timeout"); }
            Interlocked.Exchange(ref controlAt, Stopwatch.GetTimestamp());
        }
        __result = true;
        return false;
    }

    static void PrepareShutdown(object node)
    {
        var fields = node.GetType().GetFields(Instance);
        foreach (var f in fields.Where(f => f.Name.StartsWith("_pending") && f.FieldType.Name.Contains("Queue") && f.GetValue(node) == null))
            f.SetValue(node, Activator.CreateInstance(f.FieldType, Instance, null, new object[] { 16 }, null));
        var lifecycle = fields.Single(f => f.Name == "_lifecycle");
        lifecycle.SetValue(node, Activator.CreateInstance(lifecycle.FieldType, Instance, null, new object[] { "offline" }, null));
    }
    public static double FinalControl(object node, object peer, string line)
    {
        var bridge = Native(node);
        PrepareShutdown(node);
        first.Reset(); tail.Reset(); releaseFirst.Reset(); releaseTail.Reset();
        Interlocked.Exchange(ref controlAt, 0);
        if (line == "KICK") ((IDictionary)Get(node, "_steamClients"))[2] = peer;
        else
        {
            Set(node, "_role", Enum.Parse(Get(node, "_role").GetType(), "Client"));
            Set(node, "_hasRemote", true);
            Set(node, "_steamHostId", peer.GetType().GetProperty("SteamId")!.GetValue(peer));
        }
        var queue = Get(bridge, "_outbound");
        var pending = (ICollection)Get(queue, "_pending");
        Check(Send(bridge, 202, "hold-before") && first.Wait(3000), "native stub not parked");
        try
        {
            var menu = Task.Run(() =>
            {
                var clock = Stopwatch.StartNew();
                Call(node, "SendControlAndFlush", line, 500);
                return clock.Elapsed.TotalMilliseconds;
            });
            Check(SpinWait.SpinUntil(() => { lock (pending) return pending.Count == 1; }, 3000), "control was not enqueued");
            Check(Send(bridge, 202, "hold-after"), "could not enqueue tail");
            releaseFirst.Set();
            Check(tail.Wait(3000) && Interlocked.Read(ref controlAt) != 0, "control not delivered");
            double elapsed = menu.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            var afterWrite = Stopwatch.GetElapsedTime(controlAt).TotalMilliseconds;
            Console.WriteLine(FormattableString.Invariant($"menu {line}, unrelated SDK tail still parked: caller={elapsed:F3} ms, observed after final write={afterWrite:F3} ms"));
            return elapsed;
        }
        finally
        {
            releaseFirst.Set(); releaseTail.Set();
            ((Task)Call(queue, "WhenDrained")!).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            ((IDisposable)node).Dispose();
        }
    }
    public static double SlowFinalControl(object node, object peer)
    {
        var bridge = Native(node);
        ((IDictionary)Get(node, "_steamClients"))[2] = peer;
        first.Reset(); releaseFirst.Reset(); parkControl = true;
        Interlocked.Exchange(ref controlAt, 0);
        try
        {
            var clock = Stopwatch.StartNew();
            Call(node, "SendControlAndFlush", "KICK", 500);
            double elapsed = clock.Elapsed.TotalMilliseconds;
            Check(first.Wait(3000) && Interlocked.Read(ref controlAt) == 0, "control completed before injected SDK release");
            Console.WriteLine(FormattableString.Invariant($"menu KICK, final SDK write itself held: caller={elapsed:F3} ms"));
            return elapsed;
        }
        finally
        {
            releaseFirst.Set(); parkControl = false;
            ((Task)Call(Get(bridge, "_outbound"), "WhenDrained")!).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            ((IDisposable)bridge).Dispose();
        }
    }
    public static double BlockedMenu(object node, object[] peers)
    {
        var bridge = Native(node);
        PrepareShutdown(node);
        foreach (var peer in peers)
        {
            int id = (int)peer.GetType().GetProperty("AssignedId")!.GetValue(peer)!;
            ((IDictionary)Get(node, "_steamClients"))[id] = peer;
        }
        first.Reset(); releaseFirst.Reset();
        Check(Send(bridge, 202, "hold-before") && first.Wait(3000), "deadline writer not parked");
        using var startHold = new ManualResetEventSlim();
        var holder = Task.Run(() => { startHold.Wait(); Thread.Sleep(650); releaseFirst.Set(); });
        try
        {
            var clock = Stopwatch.StartNew();
            startHold.Set();
            Call(node, "SendControlAndFlush", "KICK", 500);
            ((IDisposable)node).Dispose();
            var elapsed = clock.Elapsed.TotalMilliseconds;
            Console.WriteLine(FormattableString.Invariant($"menu KICK + shutdown, 3 clients behind 650 ms parked SDK write: caller={elapsed:F3} ms"));
            return elapsed;
        }
        finally
        {
            startHold.Set();
            releaseFirst.Set();
            holder.GetAwaiter().GetResult();
            var queue = Get(bridge, "_outbound");
            ((Task)Call(queue, "WhenDrained")!).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }
    }
    public static double Shutdown(object node, bool worker)
    {
        PrepareShutdown(node);
        using var writer = new Pipe();
        object bridge = worker ? Worker(node, writer) : Native(node);
        string kind = worker ? "worker" : "in-process";
        var sdkGate = node.GetType().Assembly.GetType("DeadCellsMultiplayerMod.ModEntry")!.GetField("s_steamCallbackPumpLock", Static)!.GetValue(null)!;
        using var entered = new ManualResetEventSlim();
        using var startHold = new ManualResetEventSlim();
        Task holder = Task.CompletedTask;
        if (worker) Check(Send(bridge, 202, "hold") && writer.Parked.Wait(3000), "shutdown pipe not parked");
        else
        {
            holder = Task.Run(() => { lock (sdkGate) { entered.Set(); startHold.Wait(); Thread.Sleep(180); } });
            Check(entered.Wait(3000), "SDK monitor holder missing");
        }
        // NetNode and bridge teardown are both on the real menu/world-exit dispatch chain.
        try
        {
            var clock = Stopwatch.StartNew();
            startHold.Set();
            ((IDisposable)node).Dispose();
            double elapsed = clock.Elapsed.TotalMilliseconds;
            Check(!Send(bridge, 202, "stale"), "disposed bridge accepted stale traffic");
            Console.WriteLine(FormattableString.Invariant($"shutdown NetNode + {kind}, {(worker ? "parked pipe" : "180 ms held SDK monitor")}: caller={elapsed:F3} ms"));
            return elapsed;
        }
        finally { writer.Release.Set(); startHold.Set(); holder.GetAwaiter().GetResult(); }
    }
}
