using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;

// No socket is opened. The production TCP encoder and semaphore write to these two overrides.
public sealed class RecordingNetworkStream : NetworkStream
{
    private RecordingNetworkStream(Socket socket) : base(socket) { }
    public ConcurrentQueue<string> Lines = null!;
    public string? DropFirstPrefix;
    public int DroppedPrefix;
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancel = default)
    {
        var line = Encoding.UTF8.GetString(bytes.Span).TrimEnd();
        if (DropFirstPrefix != null && line.StartsWith(DropFirstPrefix, StringComparison.Ordinal) &&
            Interlocked.CompareExchange(ref DroppedPrefix, 1, 0) == 0)
            return ValueTask.CompletedTask; // Accepted on the stream; the remote reader misses this protocol record.
        Lines.Enqueue(line);
        return ValueTask.CompletedTask;
    }
    public override Task FlushAsync(CancellationToken cancel) => Task.CompletedTask;
}

public class MeasuredRestartBridge : DispatchProxy
{
    public readonly ConcurrentQueue<string> Lines = new();
    public object ClientsLock = null!, CacheLock = null!;
    public readonly ManualResetEventSlim Entered = new();
    public readonly ManualResetEventSlim Contender = new();
    public double PeerOverlapMs, CacheOverlapMs;
    public int DelayMs;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name is not ("TrySend" or "SendTrackedAsync") || args == null) throw new Exception("unexpected bridge call");
        Lines.Enqueue(Encoding.UTF8.GetString((byte[])args[3]!).TrimEnd());
        if (DelayMs > 0)
        {
            var holdsPeer = Monitor.IsEntered(ClientsLock);
            var holdsCache = Monitor.IsEntered(CacheLock);
            var started = Stopwatch.GetTimestamp();
            Entered.Set();
            if (!Contender.Wait(3000)) throw new TimeoutException("measurement contender");
            Thread.Sleep(DelayMs);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (holdsPeer) PeerOverlapMs = Math.Max(PeerOverlapMs, elapsed);
            if (holdsCache) CacheOverlapMs = Math.Max(CacheOverlapMs, elapsed);
        }
        if (method.Name == "SendTrackedAsync") return Task.FromResult(true);
        args[4] = "";
        return true;
    }
}

public static class RestartSendProbe
{
    private static object? peerMonitor, cacheMonitor;
    [ThreadStatic] private static long peerStart;
    [ThreadStatic] private static long cacheStart;
    private static long maxPeerTicks, maxCacheTicks;

    // Instrument only the real replay producer and (on the fixed build) its per-peer worker.
    // The isolated fixture measures elapsed time from monitor acquisition to release.
    public static void Enter(object gate, ref bool acquired)
    {
        Monitor.Enter(gate, ref acquired);
        var t = Stopwatch.GetTimestamp();
        if (ReferenceEquals(gate, peerMonitor)) peerStart = t;
        if (ReferenceEquals(gate, cacheMonitor)) cacheStart = t;
    }
    public static void Exit(object gate)
    {
        var t = Stopwatch.GetTimestamp();
        Monitor.Exit(gate);
        if (ReferenceEquals(gate, peerMonitor)) Maximum(ref maxPeerTicks, t - peerStart);
        if (ReferenceEquals(gate, cacheMonitor)) Maximum(ref maxCacheTicks, t - cacheStart);
    }
    private static void Maximum(ref long maximum, long sample)
    {
        long old;
        do
        {
            old = Interlocked.Read(ref maximum);
            if (old >= sample) return;
        } while (Interlocked.CompareExchange(ref maximum, sample, old) != old);
    }
    public static IEnumerable<CodeInstruction> TimeMonitors(IEnumerable<CodeInstruction> code)
    {
        foreach (var instruction in code)
        {
            if (instruction.opcode == OpCodes.Call && instruction.operand is MethodInfo method &&
                method.DeclaringType == typeof(Monitor))
            {
                if (method.Name == "Enter" && method.GetParameters().Length == 2)
                    instruction.operand = typeof(RestartSendProbe).GetMethod(nameof(Enter));
                if (method.Name == "Exit") instruction.operand = typeof(RestartSendProbe).GetMethod(nameof(Exit));
            }
            yield return instruction;
        }
    }
    const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    static FieldInfo Field(object obj, string name) => obj.GetType().GetField(name, Flags)!;
    static object? Call(object obj, string name, params object?[] args) =>
        obj.GetType().GetMethod(name, Flags)!.Invoke(obj, args);
    static void Wait(Task task) => task.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
    static void Drain(object peer)
    {
        var writes = peer.GetType().GetField("WorldWrites", Flags)?.GetValue(peer);
        if (writes != null) Wait((Task)Field(writes, "Tail").GetValue(writes)!);
    }
    static object?[] Start(object server, object peer)
    {
        object?[] args = [peer, 0L, null];
        if (!(bool)Call(server, "StartReplayLocked", args)!) throw new Exception("failed to open snapshot");
        return args;
    }
    public static string Ordering(object server, object steamPeer, MeasuredRestartBridge bridge, bool steam)
    {
        object peer;
        ConcurrentQueue<string> lines;
        if (steam)
        {
            peer = steamPeer;
            lines = bridge.Lines;
        }
        else
        {
            Field(server, "_useSteamTransport").SetValue(server, false);
            var type = server.GetType().GetNestedType("ClientConnection", BindingFlags.NonPublic)!;
            peer = RuntimeHelpers.GetUninitializedObject(type);
            var stream = (RecordingNetworkStream)RuntimeHelpers.GetUninitializedObject(typeof(RecordingNetworkStream));
            lines = stream.Lines = new();
            Field(peer, "<Stream>k__BackingField").SetValue(peer, stream);
            Field(peer, "<SendLock>k__BackingField").SetValue(peer, new SemaphoreSlim(1, 1));
            Field(peer, "<AssignedId>k__BackingField").SetValue(peer, 2);
            foreach (var fieldName in new[] { "WorldWrites", "TcpWrites" })
            {
                var writes = type.GetField(fieldName, Flags);
                writes?.SetValue(peer, Activator.CreateInstance(writes.FieldType, true));
            }
        }
        ((System.Collections.IDictionary)Field(server, steam ? "_steamClients" : "_clients").GetValue(server)!)[2] = peer;
        var clients = Field(server, "_clientsLock").GetValue(server)!;
        var cache = Field(server, "_hostCacheSync").GetValue(server)!;
        Task old;
        string snapshot;
        lock (clients)
        {
            old = Task.Run(() => Call(server, "SendLevelDesc", "PrisonStart"));
            var desc = Field(server, "_cachedHostLevelDescPayload");
            if (!SpinWait.SpinUntil(() => { lock (cache) return (string?)desc.GetValue(server) == "PrisonStart"; }, 3000))
                throw new TimeoutException("old cache publication");
            lock (cache)
            {
                Start(server, peer);
                snapshot = (string)desc.GetValue(server)!;
            }
            Call(server, "SendLevelDesc", "Promenade");
        }
        Wait(old);
        Wait((Task)Call(server, "SendReplayLine", peer, 0L, "LDESC|" + snapshot + "\n")!);
        Wait((Task)Call(server, "FinishReplay", peer)!);
        Drain(peer);
        return string.Join(" -> ", lines);
    }
    public static string[] LockHold(object server, object peer, MeasuredRestartBridge bridge)
    {
        ((System.Collections.IDictionary)Field(server, "_steamClients").GetValue(server)!)[2] = peer;
        bridge.ClientsLock = Field(server, "_clientsLock").GetValue(server)!;
        bridge.CacheLock = Field(server, "_hostCacheSync").GetValue(server)!;
        lock (bridge.CacheLock) Start(server, peer);
        var hasPeer = server.GetType().GetMethod("HasAnyConnection", Flags)!;
        var worstWait = 0.0;
        // Warm up the same production path before timing repeated contention.
        Wait((Task)Call(server, "SendReplayLine", peer, 0L, "GEN|warmup\n")!);
        hasPeer.Invoke(server, null);
        bridge.DelayMs = 80;
        peerMonitor = bridge.ClientsLock;
        cacheMonitor = bridge.CacheLock;
        var harmony = new Harmony("TwinCells.Offline.RestartSendTiming");
        var timer = new HarmonyMethod(typeof(RestartSendProbe), nameof(TimeMonitors));
        harmony.Patch(server.GetType().GetMethod("SendReplayLine", Flags)!, transpiler: timer);
        foreach (var t in server.GetType().Assembly.DefinedTypes.Where(t =>
                     t.FullName!.StartsWith("NetNode+", StringComparison.Ordinal) &&
                     t.Name.Contains("QueuePeerWriteLocked", StringComparison.Ordinal)))
            if (t.GetMethod("MoveNext", Flags) is MethodInfo worker)
                harmony.Patch(worker, transpiler: timer);
        // Warm the instrumentation; reset the maxima before the fault-injected samples.
        bridge.DelayMs = 0;
        Wait((Task)Call(server, "SendReplayLine", peer, 0L, "GEN|timed-warmup\n")!);
        maxPeerTicks = maxCacheTicks = 0;
        bridge.DelayMs = 80;
        for (var i = 0; i < 9; i++)
        {
            bridge.Entered.Reset();
            bridge.Contender.Reset();
            var send = Task.Run(async () =>
                await (Task)Call(server, "SendReplayLine", peer, 0L, "GEN|stall\n")!);
            if (!bridge.Entered.Wait(3000)) throw new TimeoutException("bridge not entered");
            bridge.Contender.Set();
            var start = Stopwatch.GetTimestamp();
            if (!(bool)hasPeer.Invoke(server, null)!) throw new Exception("host peer unavailable");
            worstWait = Math.Max(worstWait, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            Wait(send);
        }
        var peerMs = 1000.0 * maxPeerTicks / Stopwatch.Frequency;
        var cacheMs = 1000.0 * maxCacheTicks / Stopwatch.Frequency;
        return [FormattableString.Invariant($"9 x 80 ms synchronous Steam replay writes: worst lock hold clients={peerMs:F3} ms cache={cacheMs:F3} ms; write overlap clients={bridge.PeerOverlapMs:F3} ms cache={bridge.CacheOverlapMs:F3} ms; worst HasAnyConnection call={worstWait:F3} ms"),
            bridge.PeerOverlapMs == 0 && bridge.CacheOverlapMs == 0 ? "PASS" : "FAIL"];
    }
}
