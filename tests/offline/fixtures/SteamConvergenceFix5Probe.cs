using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Steamworks;

public static partial class SteamLifecycleProbe
{
    static bool Retired(object peer) => (bool)peer.GetType().GetProperty("Retired")!.GetValue(peer)!;
    static void Wait(Task task) => task.WaitAsync(TimeSpan.FromSeconds(35)).GetAwaiter().GetResult();
    static void DrainBridge(object bridge) => Wait((Task)Call(bridge, "WhenDrained")!);

    public static void CloseCollateral(object node, object leaving, object healthy)
    {
        PrepareShutdown(node);
        var bridge = Native4(node);
        Register(node, leaving);
        Register(node, healthy);
        var sent = new ConcurrentQueue<(ulong, string)>();
        var closes = new ConcurrentQueue<ulong>();
        bool allowClose = false;
        sdkSend = (peer, line, _) => { sent.Enqueue((peer, line)); return true; };
        sdkClose = peer => { closes.Enqueue(peer); return peer != 202 || Volatile.Read(ref allowClose); };
        sessionPresent = true;
        var handler = node.GetType().GetMethod("OnReliableSteamWriteFailed", Instance)!;
        Call(bridge, "SetReliableFailureHandler", handler.CreateDelegate(typeof(Action<ulong>), node));
        bool Rejoin() => (bool)Call(node, "TryGetOrRegisterSteamClient", new CSteamID(202), null)!;

        Wait((Task)Call(node, "BroadcastLineSafe", "MOBDIE|before-close")!);
        DrainBridge(bridge);
        Check(sent.Contains((303UL, "MOBDIE|before-close")) && !Retired(healthy), "expected a healthy peer");
        Call(node, "CleanupHostSteamClient", leaving);
        Check(SpinWait.SpinUntil(() => closes.Count(id => id == 202) >= 2, 2500), "close was not rejected");
        DrainBridge(bridge);
        bool reserved = !Rejoin();
        Wait((Task)Call(node, "BroadcastLineSafe", "MOBDIE|after-close")!);
        DrainBridge(bridge);
        bool delivered = sent.Contains((303UL, "MOBDIE|after-close"));
        bool running = (bool)bridge.GetType().GetProperty("IsRunning")!.GetValue(bridge)!;
        Console.WriteLine($"close-collateral: reserved202={reserved} healthy303Retired={Retired(healthy)} healthy303AcceptedAfter={delivered} bridgeRunning={running} closed303={closes.Contains(303UL)}");
        Check(reserved && running && !Retired(healthy) && delivered && !closes.Contains(303UL), "one failed close ejected a healthy peer");
        Volatile.Write(ref allowClose, true);
        Check(SpinWait.SpinUntil(Rejoin, 5000), "confirmed close never released same-account rejoin");
        var addresses = (IDictionary)Get(node, "_steamClientIdsBySteam");
        Check((int)addresses[202UL]! == 2 && (int)addresses[303UL]! == 3, "slot ownership changed");
        Console.WriteLine("confirmed close: 202 rejoined slot 2, 303 retained slot 3");
        ((IDisposable)bridge).Dispose();
    }

    // Park the old FIFO before it enters the SDK monitor, so the replacement factory
    // can run freely. Only the SDK and lobby are doubled; both owners use real bridge code.
    sealed class ParkBeforeSdk(object bridge)
    {
        internal readonly ManualResetEventSlim Entered = new(), Release = new();
        public void Write<T>(T item)
        {
            Entered.Set();
            Check(Release.Wait(5000), "parked old writer timed out");
            Call(bridge, "WritePacketOrClose", item);
        }
    }

    static readonly ManualResetEventSlim advertised = new();
    static object? testLobby;
    public static bool SteamAvailable(ref bool __result) { __result = true; return false; }
    public static bool SteamUserId(ref CSteamID __result) { __result = new CSteamID(404); return false; }
    public static bool CreateLobby(object[] __args, ref bool __result)
    {
        __args[3] = testLobby!;
        incomingPeer = 202; // first replacement packet is unread when the lobby becomes joinable
        advertised.Set();
        __result = true;
        return false;
    }

    static void PatchSteamFactories(Assembly mod)
    {
        var h = new HarmonyLib.Harmony("TwinCells.Offline.Fix5.Factory");
        void Patch(Type type, string name, string stub) => h.Patch(type.GetMethod(name, Static)!,
            prefix: new HarmonyLib.HarmonyMethod(typeof(SteamLifecycleProbe), stub));
        Patch(mod.GetType("DeadCellsMultiplayerMod.ModEntry")!, "EnsureSteamApiForNetworking", nameof(SteamAvailable));
        Patch(mod.GetType("DeadCellsMultiplayerMod.SteamConnect")!, "TryCreateLobbyForP2PHost", nameof(CreateLobby));
        Patch(typeof(SteamUser), "GetSteamID", nameof(SteamUserId));
        Patch(typeof(Callback<P2PSessionRequest_t>), "Create", nameof(Skip));
        Patch(typeof(Callback<P2PSessionConnectFail_t>), "Create", nameof(Skip));
    }

    public static void HandoffBeforeRead(object oldNode, object client, object peer)
    {
        PrepareShutdown(oldNode);
        PrepareShutdown(client);
        var old = Native4(oldNode);
        Register(oldNode, peer);
        var mod = old.GetType().Assembly;
        var lobbyType = old.GetType().GetProperty("HostLobbyResult")!.PropertyType;
        object Lobby(ulong id)
        {
            var lobby = Activator.CreateInstance(lobbyType)!;
            lobbyType.GetProperty("Success")!.SetValue(lobby, true);
            lobbyType.GetProperty("LobbyId")!.SetValue(lobby, id);
            return lobby;
        }
        Set(old, "<HostLobbyResult>k__BackingField", Lobby(481));
        ((ConcurrentDictionary<ulong, byte>)Get(old, "_acceptedPeers"))[202] = 0;
        var parked = new ParkBeforeSdk(old);
        var item = mod.GetType("DeadCellsMultiplayerMod.SteamWrite")!;
        var consume = parked.GetType().GetMethod("Write")!.MakeGenericMethod(item)
            .CreateDelegate(typeof(Action<>).MakeGenericType(item), parked);
        var queue = Get(old, "_outbound").GetType();
        Set(old, "_outbound", Activator.CreateInstance(queue, consume, (Action<string>)Console.WriteLine)!);
        PatchSteamFactories(mod);
        testLobby = Lobby(482);
        advertised.Reset(); incomingPeer = 0; leaves.Clear();
        var order = new ConcurrentQueue<string>();
        var stale = new ConcurrentQueue<string>();
        sdkSend = (id, line, _) =>
        {
            order.Enqueue(line);
            if (id == 202 && advertised.IsSet && line == "KICK") stale.Enqueue(line);
            return true;
        };
        sdkClose = id =>
        {
            order.Enqueue($"close-{id}");
            if (advertised.IsSet && incomingPeer == id) incomingPeer = 0;
            return true;
        };
        Call(oldNode, "SendControlAndFlush", "KICK", 500);
        Check(parked.Entered.Wait(2000), "old KICK did not enter the FIFO");
        ((IDisposable)oldNode).Dispose();
        var start = old.GetType().GetMethod("TryStartHost", Static)!;
        object?[] args = { 12345, "127.0.0.1", Enum.ToObject(start.GetParameters()[2].ParameterType, 0), null, null };
        using var entering = new ManualResetEventSlim();
        var nextStart = Task.Run(() => { entering.Set(); return (bool)start.Invoke(null, args)!; });
        Check(entering.Wait(2000), "replacement factory did not start");
        bool early = advertised.Wait(250);
        parked.Release.Set();
        Wait(nextStart);
        Check(nextStart.Result, $"managed replacement failed: {args[4]}");
        var next = args[3]!;
        Check(SpinWait.SpinUntil(() => leaves.Contains(481UL), 2500), "old lobby did not leave");
        var beforeRead = order.ToArray();
        bool read = (bool)Call(next, "TryReadPacket", (object?)null)!;

        // Feed any stale control to the replacement join's normal ingress action.
        Set(client, "_role", Enum.Parse(Get(client, "_role").GetType(), "Client"));
        Set(client, "_steamHostId", new CSteamID(404));
        Set(client, "_hasRemote", false);
        Set(client, "ID", 0);
        var joiningBridge = Get(client, "_steamBridge");
        mod.GetType("DeadCellsMultiplayerMod.LobbySession")!.GetProperty("NetRef", Static)!.SetValue(null, client);
        foreach (var kick in stale)
        {
            Wait((Task)Call(client, "ProcessIncomingSteamPayloadAsync", kick, 1, null, CancellationToken.None)!);
            Check(Call(client, "RunOneReceive", false) is string, "KICK did not reach ingress");
        }
        var closed = (ulong[])joiningBridge.GetType().GetProperty("Closed")!.GetValue(joiningBridge)!;
        Console.WriteLine($"handoff: advertisedBeforeDrain={early} oldOperations={string.Join(",", beforeRead)} staleKicks={stale.Count} firstPacketRead={read} replacementCloseRequests={closed.Length}");
        Check(!early && beforeRead.SequenceEqual(new[] { "KICK", "close-202" }) && stale.IsEmpty && read && closed.Length == 0,
            "replacement joined before the old drain and SDK close finished");
        ((IDisposable)next).Dispose();
    }

    sealed class SlowReplayPipe : StreamWriter
    {
        internal readonly Channel<string> Lines = Channel.CreateUnbounded<string>();
        internal int SimulatedDelayMs;
        public SlowReplayPipe() : base(Stream.Null) { }
        public override void WriteLine(string? line)
        {
            var delay = SimulatedDelayMs;
            if (delay > 0) Thread.Sleep(delay);
            Check(Lines.Writer.TryWrite(line!), "closed command pipe fixture");
        }
    }

    static Task WorkerWithEvents(object node, SlowReplayPipe pipe, Events events, out object bridge)
    {
        bridge = EmptyBridge(node, "SteamP2PWorkerBridge");
        Set(bridge, "_commandWriter", pipe);
        Set(bridge, "_commandSync", new object());
        Set(bridge, "_warnings", new ConcurrentQueue<string>());
        Set(bridge, "_eventReader", events);
        var assembly = node.GetType().Assembly;
        var packet = assembly.GetType("DeadCellsMultiplayerMod.SteamP2PWorkerPacket")!;
        var channel = typeof(Channel).GetMethods().Single(m => m.Name == "CreateUnbounded" && m.GetParameters().Length == 0);
        Set(bridge, "_packets", channel.MakeGenericMethod(packet).Invoke(null, null)!);
        Set(node, "_steamBridge", bridge);
        return (Task)Call(bridge, "EventReaderLoop", CancellationToken.None)!;
    }

    public static void WorkerCloseReceipt(object node, object leaving, object healthy)
    {
        var pipe = new SlowReplayPipe();
        using var events = new Events();
        var reader = WorkerWithEvents(node, pipe, events, out var bridge);
        Register(node, leaving);
        Register(node, healthy);
        bool Rejoin() => (bool)Call(node, "TryGetOrRegisterSteamClient", new CSteamID(202), null)!;
        void Ack(bool success) => events.Deliver(JsonSerializer.Serialize(new { Type = "peerClosed", SteamId = 202UL, Success = success }));
        void Read(string kind, ulong peer, string? payload = null)
        {
            string line = pipe.Lines.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(line);
            Check(doc.RootElement.GetProperty("Type").GetString() == kind && doc.RootElement.GetProperty("SteamId").GetUInt64() == peer,
                $"unexpected command while 202 quarantined: {line}");
            if (payload != null) Check(Encoding.UTF8.GetString(doc.RootElement.GetProperty("Payload").GetBytesFromBase64()).TrimEnd() == payload,
                "healthy peer payload changed");
        }
        try
        {
            Call(node, "CleanupHostSteamClient", leaving);
            Read("closePeer", 202);
            Ack(false);
            Check(!Rejoin(), "negative worker close receipt released 202");
            Read("closePeer", 202);
            Thread.Sleep(8150); // A late SDK receipt still belongs to this single pending close.
            Check(!Rejoin() && !Retired(healthy) && !pipe.Lines.Reader.TryPeek(out _), "pending close expired or was duplicated");
            Wait((Task)Call(node, "BroadcastLineSafe", "MOBDIE|while-quarantined")!);
            Read("send", 303, "MOBDIE|while-quarantined");
            Ack(true);
            Check(SpinWait.SpinUntil(Rejoin, 2000), "late positive worker close did not release 202");
            Console.WriteLine("worker close: rejection retried once, 202 reserved through 8150 ms pending ACK, 303 received MOBDIE, confirmed 202 rejoined");
        }
        finally
        {
            ((IDisposable)bridge).Dispose();
            events.Lines.Writer.TryComplete();
            Wait(reader);
        }
    }

    public static void ProgressingReplay(object node, object peer, int updates, int delay, int sdkDelay)
    {
        Install4(node);
        var pipe = new SlowReplayPipe(); // Disposed by the worker bridge.
        using var events = new Events();
        var reader = WorkerWithEvents(node, pipe, events, out var bridge);
        var assembly = node.GetType().Assembly;
        Set(node, "_cachedHostRunLaunchSequence", 1);
        Register(node, peer);
        var command = assembly.GetType("DeadCellsMultiplayerMod.WorkerCommand")!;
        var ordered = assembly.GetType("DeadCellsMultiplayerMod.SteamP2PWorker")!.GetMethod("HandleOrderedCommand", Static)!;
        var failed = new HashSet<ulong>();
        var timestamp = new ConcurrentQueue<long>();
        int sdkCalls = 0, rejections = 0, receipts = 0, progress = 0;
        var records = new ConcurrentQueue<string>();
        sdkSend = (_, line, _) =>
        {
            if (sdkDelay != 0) Thread.Sleep(sdkDelay);
            records.Enqueue(line);
            Interlocked.Increment(ref sdkCalls);
            timestamp.Enqueue(Stopwatch.GetTimestamp());
            return true;
        };
        sdkClose = _ => true;
        using var done = new CancellationTokenSource();
        var sdk = Task.Run(async () =>
        {
            try
            {
                await foreach (var json in pipe.Lines.Reader.ReadAllAsync(done.Token))
                {
                    using var buffer = new MemoryStream();
                    using var output = new StreamWriter(buffer, new UTF8Encoding(false), leaveOpen: true);
                    var cmd = JsonSerializer.Deserialize(json, command)!;
                    ordered.Invoke(null, new object[] {cmd, output, "host", 0UL, 0UL, true, failed});
                    output.Flush();
                    var response = Encoding.UTF8.GetString(buffer.ToArray()).Trim();
                    if (response.Length > 0)
                    {
                        if (response.Contains("reliableWriteFailed", StringComparison.Ordinal))
                            Interlocked.Increment(ref rejections);
                        if (response.Contains("writesConfirmed", StringComparison.Ordinal)) Interlocked.Increment(ref receipts);
                        if (response.Contains("replayProgress", StringComparison.Ordinal)) Interlocked.Increment(ref progress);
                        events.Deliver(response);
                    }
                }
            }
            catch (OperationCanceledException) when (done.IsCancellationRequested) { }
        });
        try
        {
            Check((bool)Call(node, "StartReplayLocked", peer, 0L, null)!, "replay was not registered");
            long start = Stopwatch.GetTimestamp();
            Call(node, "DispatchTransportLine", "RESTART|ack|0", 2, peer);
            for (int i = 0; i < updates; i++)
                Wait((Task)Call(node, "PublishHostWorldLocked", $"LGRAPH|progress-{i:D3}", true)!);
            pipe.SimulatedDelayMs = delay;
            Wait((Task)Call(node, "FinishReplay", peer)!);
            double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var accepted = timestamp.Where(t => Stopwatch.GetElapsedTime(start, t).TotalMilliseconds <= elapsedMs).ToArray();
            var maxGap = accepted.Zip(accepted.Skip(1), (a, b) => Stopwatch.GetElapsedTime(a, b).TotalMilliseconds).DefaultIfEmpty().Max();
            bool replayed = ((HashSet<object>)Get(node, "_worldReplayed")).Contains(peer);
            Call(node, "DispatchTransportLine", "RESTART|ready|0|1", 2, peer);
            bool ready = (int)Get(peer, "ReadyRunSequence") == 1;
            bool retired = Retired(peer);
            Console.WriteLine(FormattableString.Invariant($"progressing-replay: queued={updates} pipeDelayMs={delay} sdkDelayMs={sdkDelay} elapsedMs={elapsedMs:F1} accepted={accepted.Length} batchReceipts={receipts} progressReceipts={progress} sdkRejections={rejections} maxAcceptanceGapMs={maxGap:F1} retired={retired} replayed={replayed} ready={ready}"));
            Check(!retired && replayed && ready && accepted.Length == updates && progress == updates && receipts > 0 && receipts < updates &&
                  records.SequenceEqual(Enumerable.Range(0, updates).Select(i => $"LGRAPH|progress-{i:D3}")),
                "progressing peer failed to finish ordered replay and READY");
            Check(rejections == 0, "a rejection invalidated the progress test");
        }
        finally
        {
            done.Cancel();
            Wait(sdk);
            ((IDisposable)bridge).Dispose();
            events.Lines.Writer.TryComplete();
            Wait(reader);
        }
    }
}
