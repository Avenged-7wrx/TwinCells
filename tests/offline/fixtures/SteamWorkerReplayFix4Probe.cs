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
    sealed class Commands : StreamWriter
    {
        public Commands() : base(Stream.Null) { }
        internal readonly BlockingCollection<string> Lines = new();
        internal readonly ManualResetEventSlim Parked = new(), Release = new();
        internal bool Park;
        public override void WriteLine(string? line)
        {
            if (Park) { Parked.Set(); Check(Release.Wait(20000), "offline command pipe stalled"); }
            Lines.Add(line!);
        }
    }

    sealed class Events : StreamReader
    {
        internal Events() : base(Stream.Null) { }
        internal readonly Channel<string> Lines = Channel.CreateUnbounded<string>();
        internal int Reads;
        public override async Task<string?> ReadLineAsync()
        {
            Interlocked.Increment(ref Reads);
            return await Lines.Reader.WaitToReadAsync() ? await Lines.Reader.ReadAsync() : null;
        }
        internal void Deliver(string line)
        {
            int before = Volatile.Read(ref Reads);
            Check(Lines.Writer.TryWrite(line), "event channel closed");
            Check(SpinWait.SpinUntil(() => Volatile.Read(ref Reads) > before, 3000), "event was not processed");
        }
    }

    public static bool WorkerReplay4(object node, object peer, string scenario)
    {
        Install4(node);
        var bridge = EmptyBridge(node, "SteamP2PWorkerBridge");
        var assembly = node.GetType().Assembly;
        var commands = new Commands(); // The worker bridge owns and disposes its command writer.
        using var events = new Events();
        Set(bridge, "_commandWriter", commands);
        Set(bridge, "_commandSync", new object());
        Set(bridge, "_warnings", new ConcurrentQueue<string>());
        Set(bridge, "_eventReader", events);
        var packet = assembly.GetType("DeadCellsMultiplayerMod.SteamP2PWorkerPacket")!;
        var channel = typeof(Channel).GetMethods().Single(m => m.Name == "CreateUnbounded" && m.GetParameters().Length == 0);
        Set(bridge, "_packets", channel.MakeGenericMethod(packet).Invoke(null, null)!);
        Set(node, "_steamBridge", bridge);
        Register(node, peer);
        Set(node, "_cachedHostRunLaunchSequence", 1);
        var handler = node.GetType().GetMethod("OnReliableSteamWriteFailed", Instance)!;
        Call(bridge, "SetReliableFailureHandler", handler.CreateDelegate(typeof(Action<ulong>), node));
        var reader = (Task)Call(bridge, "EventReaderLoop", CancellationToken.None)!;
        var worker = assembly.GetType("DeadCellsMultiplayerMod.SteamP2PWorker")!;
        var ordered = worker.GetMethod("HandleOrderedCommand", Static);
        var handle = worker.GetMethod("HandleCommand", Static)!;
        var commandType = assembly.GetType("DeadCellsMultiplayerMod.WorkerCommand")!;
        var failed = new HashSet<ulong>();
        var accepted = new List<string>();
        int sdkCalls = 0, closes = 0;
        sdkSend = (_, text, _) =>
        {
            sdkCalls++;
            if (scenario == "reject" || (scenario == "accept" && sdkCalls == 1)) return false;
            accepted.Add(text);
            return true;
        };
        sdkClose = _ => { closes++; return false; };
        sessionPresent = false;
        bool Replayed() { lock (Get(node, "_hostCacheSync")) return ((HashSet<object>)Get(node, "_worldReplayed")).Contains(peer); }
        bool Ready()
        {
            Call(node, "DispatchTransportLine", "RESTART|ready|0|1", 2, peer);
            return (long)Get(peer, "ReadyGeneration") == 0;
        }
        void Publish(string line) => ((Task)Call(node, "PublishHostWorldLocked", line, true)!).GetAwaiter().GetResult();
        string Process(string expected, bool deliver = true)
        {
            Check(commands.Lines.TryTake(out var json, 3000), $"missing {expected} command");
            var cmd = JsonSerializer.Deserialize(json!, commandType)!;
            var kind = (string)commandType.GetProperty("Type")!.GetValue(cmd)!;
            Check(kind == expected, $"expected {expected}, got {kind}");
            using var bytes = new MemoryStream();
            using var output = new StreamWriter(bytes, new UTF8Encoding(false), leaveOpen: true);
            if (ordered != null) ordered.Invoke(null, new object[] {cmd, output, "host", 0UL, 0UL, true, failed});
            else handle.Invoke(null, new object[] {cmd, output, "host", 0UL, 0UL, true});
            output.Flush();
            string evt = Encoding.UTF8.GetString(bytes.ToArray()).Trim();
            if (evt.Length > 0 && deliver) events.Deliver(evt);
            return evt;
        }
        try
        {
            if (scenario.StartsWith("final", StringComparison.Ordinal))
            {
                PrepareShutdown(node);
                Call(node, "SendControlAndFlush", "KICK\n", 500);
                ((IDisposable)node).Dispose();
                Process("send");
                if (ordered == null)
                {
                    Process("stop", deliver: false);
                    Console.WriteLine("Worker stopped after command flush with no SDK receipt");
                    return false;
                }
                var finalAck = Process("confirmWrites", deliver: false);
                bool earlyStop = commands.Lines.Count != 0;
                if (scenario == "final accepted") events.Deliver(finalAck);
                long waiting = Stopwatch.GetTimestamp();
                Process("stop", deliver: false);
                double wait = Stopwatch.GetElapsedTime(waiting).TotalMilliseconds;
                Console.WriteLine(FormattableString.Invariant($"{scenario}: earlyStop={earlyStop} afterFence={wait:F1} ms sdkFinal={string.Join(",", accepted)}"));
                return !earlyStop && accepted.SequenceEqual(new[] {"KICK"}) &&
                    (scenario == "final accepted" || wait >= 500 && wait < 3000);
            }
            Check((bool)Call(node, "StartReplayLocked", peer, 0L, null)!, "replay not registered");
            Call(node, "DispatchTransportLine", "RESTART|ack|0", 2, peer);
            bool snapshot = scenario == "park snapshot";
            if (!snapshot) Publish("LGRAPH|first");
            commands.Park = snapshot || scenario == "park pipe";
            long start = Stopwatch.GetTimestamp();
            var finish = snapshot ? (Task)Call(node, "SendReplayLine", peer, 0L, "LGRAPH|first")! :
                (Task)Call(node, "FinishReplay", peer)!;
            if (commands.Park) Check(commands.Parked.Wait(3000), "pipe did not park");
            else Check(SpinWait.SpinUntil(() => finish.IsCompleted || commands.Lines.Count >= 2, 3000), "no last command");
            bool early = Replayed(), earlyReady = Ready();
            Console.WriteLine($"{scenario}: before first SDK call replayed={early} ready={earlyReady} sdkCalls={sdkCalls}");

            if (scenario.StartsWith("park", StringComparison.Ordinal))
            {
                bool ended = finish.Wait(9500);
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                bool retired = (bool)peer.GetType().GetProperty("Retired")!.GetValue(peer)!;
                Console.WriteLine(FormattableString.Invariant($"{scenario}: replay wait={elapsed:F1} ms completed={ended} retired={retired} replayed={Replayed()}"));
                commands.Park = false;
                commands.Release.Set();
                if (!ended || !retired || early || earlyReady || Replayed()) return false;
                if (snapshot) ((Task)Call(node, "FinishReplay", peer)!).GetAwaiter().GetResult();
                Process("send");
                if (scenario == "park receipt") Process("confirmWrites"); // stale ACK after retirement
                Process("closePeer");
                bool rejoin = SpinWait.SpinUntil(() => (bool)Call(node, "TryGetOrRegisterSteamClient", new CSteamID(202), null)!, 2000);
                Console.WriteLine($"{scenario}: close rejected, SDK session absent; same-account rejoin={rejoin}");
                return rejoin && closes == 1 && !Replayed();
            }

            Process("send");
            // The baseline flushed the command, accepted READY, and produced no success receipt.
            if (early || earlyReady || ordered == null) return false;
            if (scenario == "reject")
            {
                Process("confirmWrites");
                finish.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                Console.WriteLine($"SDK rejection: attempts={sdkCalls} retired={peer.GetType().GetProperty("Retired")!.GetValue(peer)} ready={Ready()}");
                return sdkCalls == 3 && accepted.Count == 0 && !Replayed() && !Ready() &&
                    (bool)peer.GetType().GetProperty("Retired")!.GetValue(peer)!;
            }

            var firstAck = Process("confirmWrites", deliver: false);
            using var ack = JsonDocument.Parse(firstAck);
            string id = ack.RootElement.GetProperty("Payload").GetString()!;
            foreach (var wrong in new[] { (Peer: 303UL, Id: id), (Peer: 202UL, Id: "obsolete") })
                events.Deliver(JsonSerializer.Serialize(new { Type = "writesConfirmed", SteamId = wrong.Peer, Payload = wrong.Id, Success = true }));
            Check(!Replayed() && !Ready(), "wrong SDK receipt admitted world-ready");
            Publish("LDESC|catch-up");
            events.Deliver(firstAck);
            Process("send");
            var lastAck = Process("confirmWrites", deliver: false);
            Check(!Replayed() && !Ready(), "catch-up marked before its ordered SDK receipt");
            events.Deliver(lastAck);
            finish.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            bool ready = Ready();
            Console.WriteLine($"SDK accepted={string.Join(",", accepted)} calls={sdkCalls} replayed={Replayed()} ready={ready}");
            return ready && Replayed() && sdkCalls == 3 && accepted.SequenceEqual(new[] {"LGRAPH|first", "LDESC|catch-up"});
        }
        finally
        {
            commands.Park = false;
            commands.Release.Set();
            ((IDisposable)bridge).Dispose();
            events.Lines.Writer.TryComplete();
            reader.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }
    }
}
