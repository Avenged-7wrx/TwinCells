# Managed TCP stream and recording Steam bridge only. No transport constructors or native hooks.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$work = [IO.Directory]::CreateTempSubdirectory('tc-tcprt-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:DCCM_MOB_WIRE_TEXT = $env:DCCM_MOB_SYNC_TRACE = $null
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    $path
}
& "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$source = "$work/TcpRealtimeChecks.cs"
@'
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using dc.en;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Steamworks;
using TwinCells.Diagnostics;
using TwinCells.Presence;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Peer = NetNode.ClientConnection;

public static class TcpRealtimeChecks
{
    static int checks, failures;
    static readonly Harmony Hooks = new("TwinCells.Offline.TcpRealtime");
    static readonly List<string> Wire = new();
    static readonly Mob Actor = Blank<Mob>();
    static long now = Stopwatch.GetTimestamp() + 60 * Stopwatch.Frequency;
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    static T Blank<T>() where T : class
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }
    static void Check(bool ok, string name)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
    }
    static void Set(object obj, string name, object value) => AccessTools.Field(obj.GetType(), name).SetValue(obj, value);
    static void Wait(Task write) => write.WaitAsync(Timeout).GetAwaiter().GetResult();
    static string Window() => Window(out _);
    static string Window(out string link)
    {
        var lines = new List<string>();
        PerfCounters.TryFlush(lines.Add, "Host", now += 5 * Stopwatch.Frequency);
        link = lines.SingleOrDefault(x => x.Contains(" g=LINK ")) ?? "";
        return lines.SingleOrDefault(x => x.Contains(" g=TCPRT ")) ?? "";
    }
    static Peer MakePeer(int id, out TcpFixtureStream stream)
    {
        var peer = Blank<Peer>();
        stream = TcpFixtureStream.Create();
        stream.Lines = new();
        Set(peer, "TcpWrites", new NetNode.TcpWriteQueue());
        Set(peer, "<AssignedId>k__BackingField", id);
        Set(peer, "<Stream>k__BackingField", stream);
        Set(peer, "<SendLock>k__BackingField", new SemaphoreSlim(1,1));
        peer.TryCompleteHandshake();
        return peer;
    }

    // Publish the exact completion for each write before letting the next frame run.
    // A single mutable Park shared by consecutive async writes would race the test.
    sealed class SteppedStream : NetworkStream
    {
        private SteppedStream() : base(null!) {}
        public BlockingCollection<(string Line,TaskCompletionSource Done)> Steps = null!;
        public bool AutoComplete;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (AutoComplete) done.SetResult();
            Steps.Add((Encoding.UTF8.GetString(buffer.Span).TrimEnd('\n'), done));
            return new(done.Task);
        }
        public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
        public (string Line,TaskCompletionSource Done) Next() =>
            Steps.TryTake(out var step, TcpRealtimeChecks.Timeout) ? step : throw new TimeoutException("no next TCP write");
    }

    static void Saturated(NetNode node, Func<string,long,bool> pose, bool moveFirst)
    {
        var peer = MakePeer(2, out _);
        var stream = Blank<SteppedStream>();
        stream.Steps = new();
        Set(peer, "<Stream>k__BackingField", stream);
        Set(node, "_clients", new Dictionary<int,Peer> { [2] = peer });
        void Move(int i) => Wait(node.SendLineToClientSafe(peer, "MOBMOVE|" + i));
        Window();
        long admitted = node.PositionAdmissions, written = node.PositionWrites;
        var start = node.SendLineToClientSafe(peer, "MOBMOVE|start");
        var parked = stream.Next();
        var lines = new List<string>();
        // N=2 physical completions: release the current writer, then its pending prefix.
        // Feed another frame even when the parked write itself is a pose.
        for (int frame = 1; frame <= 8; frame++)
        {
            if (moveFirst) Move(frame);
            pose($"1|{frame}\n", 10 + frame);
            if (!moveFirst) Move(frame);
            parked.Done.SetResult();
            parked = stream.Next();
            lines.Add(parked.Line);
        }
        parked.Done.SetResult();
        Wait(start);
        // Drain the final frame with no further offers.
        var clock = Stopwatch.StartNew();
        while (true)
        {
            // A waiter on the semaphore could steal the handoff from Release.
            lock (peer.TcpWrites.Realtime)
                if (peer.SendLock.CurrentCount != 0) break;
            if (stream.Steps.TryTake(out var tail, 10)) { lines.Add(tail.Line); tail.Done.SetResult(); }
            if (clock.Elapsed > Timeout || lines.Count > 12) throw new Exception("unbounded TCP tail");
        }
        int count = lines.Count(x => x.StartsWith("1|"));
        string order = moveFirst ? "move then pose" : "pose then move";
        Console.WriteLine(order + " " + string.Join(" / ", lines.Select(x => x.Replace('\n', ','))));
        Check(lines[0] == "MOBMOVE|1" && Enumerable.Range(0,4).All(i => lines[2*i+1].StartsWith("1|")),
            order + " delivers a pose within two write completions throughout saturation");
        Check(lines.SelectMany(line => line.Split('\n')).Where(x => x.StartsWith("MOBMOVE|"))
            .SequenceEqual(Enumerable.Range(1,8).Select(i => "MOBMOVE|" + i)) && lines.Last() == "1|8",
            order + " preserves realtime order and drains the final pose");
        var row = Window(out var link);
        Console.WriteLine(row);
        Console.WriteLine(link);
        Check(count > 0 && node.PositionAdmissions == admitted + count && node.PositionWrites == written + count &&
            row.Contains("poseSkipped=8") && row.Contains($"poseFlushed={count}") && link.Contains("txRefused=8 "),
            order + " slot and immediate LINK admission accounting");
    }

    enum Handoff { Fifo, Waiter, Dequeued }
    static readonly ManualResetEventSlim HeadDequeued = new();
    static Task? parkedPing;
    static void HoldDequeuedHead(string line)
    {
        if (line != "ANIM|dequeued") return;
        // DrainReliableTcp has left the queue lock. Hold the head before encoding
        // and WaitAsync until the realtime writer has run its release check.
        HeadDequeued.Set();
        Wait(parkedPing!);
    }

    static void ReliableHandoff(NetNode node, Handoff handoff)
    {
        var peer = MakePeer(2, out var stream);
        Set(node, "_clients", new Dictionary<int,Peer> { [2] = peer });
        Set(node, "_positionProducer", new PositionProducer());
        long tick = 0;
        node.MotionClock = () => tick;
        stream.Park = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool fifo = handoff == Handoff.Fifo;
        stream.ParkLine = fifo ? "ANIM|held" : "PING";
        Task Send(string line) => node.SendLineToClientSafe(peer, line);
        var first = Send(stream.ParkLine);
        if (!SpinWait.SpinUntil(() => stream.Lines!.Count == 1, Timeout)) throw new TimeoutException("no parked write");
        Task next;
        string head = handoff == Handoff.Dequeued ? "ANIM|dequeued" : "ANIM|next";
        if (handoff == Handoff.Dequeued)
        {
            parkedPing = first;
            next = Send(head);
            if (!HeadDequeued.Wait(Timeout)) throw new TimeoutException("head not dequeued");
        }
        else if (handoff == Handoff.Waiter)
        {
            // Invoke the reliable head synchronously up to its WaitAsync. No FIFO entry
            // or thread-pool scheduling assumption can mask a lost semaphore handoff.
            var admission = AccessTools.Field(typeof(NetNode), "_pairAdmissionGeneration").GetValue(node);
            next = (Task)AccessTools.Method(typeof(NetNode), "WriteTcpLine").Invoke(node,
                [stream, peer.SendLock, head, peer, admission, false, peer.TcpWrites, null])!;
        }
        else next = Task.WhenAll(Send(head), Send("HEADANIM|tail"));
        lock (peer.TcpWrites)
            if (first.IsCompleted || next.IsCompleted || peer.TcpWrites.Pending.Count != (fifo ? 2 : 0) ||
                (handoff == Handoff.Dequeued && peer.TcpWrites.Count != 1))
                throw new Exception("expected parked writer and reliable handoff");

        // Vertical movement only. Two due offers replace the slot, then the next
        // sample changes the dirty pose before its deadline without offering it.
        node.TickSend(1, 10, 1, "A");
        tick = PositionProducer.Period;
        node.TickSend(1, 20, 1, "A");
        long previous = node.PositionSupersessions;
        tick++;
        node.TickSend(1, 30, 1, "A");
        if (node.PositionSupersessions != previous + 1) throw new Exception("pose not superseded");
        stream.Park.SetResult();
        Wait(Task.WhenAll(first, next));
        tick = 2 * PositionProducer.Period;
        node.TickSend(1, 30, 1, "A");
        Wait(Send("PING")); // Drain any residue after the newer direct write.
        var lines = stream.Lines!.ToArray();
        string path = fifo ? "reliable FIFO" : handoff == Handoff.Waiter ? "async waiter" : "dequeued before WaitAsync";
        Console.WriteLine(path + " " + string.Join(" / ", lines));
        int direct = fifo ? 4 : 3;
        Check(lines.Length == direct + 2 && lines[0] == stream.ParkLine &&
            lines[1].StartsWith("1|1|20|1|A|") && lines[2] == head &&
            (!fifo || lines[3] == "HEADANIM|tail") && lines[direct].StartsWith("1|1|30|1|A|") &&
            lines[^1] == "PING", path + " writes newest due pose within two completions, no stale replay after retry");
    }

    enum Cut { Admission, World, Stream }
    static void CutDuringPrefix(NetNode node, Func<string,long,bool> pose, Cut cut)
    {
        var peer = MakePeer(2, out var replacement);
        Set(node, "_clients", new Dictionary<int,Peer> { [2] = peer });
        if (cut == Cut.World)
        {
            Set(node, "_positionProducer", new PositionProducer());
            Set(node, "_failedPositionWrite", 0L);
            Set(node, "_lastPositionAttempt", 0L);
            Set(node, "_forcePosition", 0);
            node.MotionClock = () => 0;
            // Spend the initial send and both unpaced repeats before testing the cut.
            for (int i = 0; i < 3; i++) node.TickSend(1, 40, 1, "A");
            if (replacement.Writes != 3) throw new Exception("missing initial pose or repeats");
            node.TickSend(1, 40, 1, "A");
            Check(replacement.Writes == 3, "unforced same-tick refresh refused after both repeats");
        }
        var stream = Blank<SteppedStream>();
        stream.Steps = new();
        Set(peer, "<Stream>k__BackingField", stream);
        var first = node.SendLineToClientSafe(peer, "MOBMOVE|held");
        var held = stream.Next();
        pose("1|stale\n", 25);
        Wait(node.SendLineToClientSafe(peer, "MOBMOVE|prefix"));
        held.Done.SetResult();
        var prefix = stream.Next();
        Set(node, "_forcePosition", 0);
        if (cut == Cut.Admission) AccessTools.Method(typeof(NetNode), "AdvancePairAdmission").Invoke(node, null);
        if (cut == Cut.World) node.CutPositionHistory();
        if (cut == Cut.Stream) Set(peer, "<Stream>k__BackingField", replacement);
        stream.AutoComplete = true; // Record a stale write without hanging on it.
        prefix.Done.SetResult();
        Wait(first);
        if (!peer.SendLock.Wait(Timeout)) throw new TimeoutException("prefix failed to drain");
        peer.SendLock.Release();
        bool clean = prefix.Line == "MOBMOVE|prefix" && stream.Steps.Count == 0;
        bool forced = (int)AccessTools.Field(typeof(NetNode), "_forcePosition").GetValue(node)! == 1;
        if (cut == Cut.Stream)
            Check(clean && replacement.Writes == 0, "stream swap during prefix writes stale pose to neither stream");
        else if (cut == Cut.World)
        {
            node.TickSend(1, 40, 1, "A");
            Check(clean && forced && stream.Steps.Count == 1 && stream.Next().Line.StartsWith("1|1|40|1|A|"),
                "world cut during prefix suppresses stale pose and forces immediate same-tick refresh");
        }
        else Check(clean && forced, "cut during prefix suppresses stale pose and preserves forced refresh");
    }

    static void Tcp(NetNode node, NetNode client)
    {
        var peer = MakePeer(2, out var stream);
        var other = MakePeer(3, out var separate);
        Set(node, "_useSteamTransport", false);
        Set(node, "_clients", new Dictionary<int,Peer> { [2] = peer });
        var budget = AccessTools.Field(typeof(NetNode), "_realtimePacketBudget");
        budget.SetValue(node, AccessTools.Constructor(budget.FieldType, [typeof(int),typeof(double)]).Invoke([98304,16.0]));
        var pose = AccessTools.Method(typeof(NetNode), "TryWritePosition").CreateDelegate<Func<string,long,bool>>(node);
        var gate = peer.SendLock;
        Task Send(string line) => node.SendLineToClientSafe(peer, line);
        bool Seen(params string[] lines) => stream.Lines!.ToArray().SequenceEqual(lines);
        void Hold(params string[] lines)
        {
            stream.Lines!.Clear();
            if (!gate.Wait(Timeout)) throw new TimeoutException("TCP gate not released");
            try
            {
                foreach (var line in lines)
                    if (!Send(line).IsCompletedSuccessfully) throw new Exception("producer waited on the busy gate");
            }
            finally { gate.Release(); }
        }

        const string wrapped = "MOBEPOCH|0000000000000007|MOBMOVE|b";
        Window();
        Hold("MOTIONEDGE|old", "MOBMOVE|a\n", wrapped, "INTERELEVSTATE|c", "MOTIONEDGE|d", "PING");
        Wait(node.SendLineToClientSafe(other, "MOBMOVE|peer"));
        Check(stream.Writes == 0 && separate.LastLine == "MOBMOVE|peer", "no wait, no cross-peer drain");
        Wait(Send("MOBSTATE2|after"));
        Check(Seen("MOBMOVE|a\n" + wrapped + "\nINTERELEVSTATE|c\nMOTIONEDGE|d", "MOBSTATE2|after"),
            "four newest lines in one write before reliable, including both MOBMOVE batches");
        var row = Window();
        Console.WriteLine(row);
        Check(row.Contains("moveBuffered=2 ") && row.Contains("edgeBuffered=2 ") &&
            row.Contains("liftBuffered=1 ") && row.Contains("edgeDropped=1 ") &&
            row.Contains("pingSkipped=1") && Window() == "", "per-tag counters and five-second reset");

        // Exactly 8192 UTF-8 bytes each, with and without a pre-existing LF.
        string wide = "MOBMOVE|" + new string('Ж', 4091);
        Hold(wide + "a\n", wide + "b");
        Wait(Send("MOTIONEDGE|next"));
        Check(Seen(wide + "a\n" + wide + "b", "MOTIONEDGE|next"), "16 KiB inclusive before realtime");
        Hold(wide + "a", wide + "b", "INTERELEVSTATE|tiny");
        Wait(Send("PING"));
        Check(Seen(wide + "b\nINTERELEVSTATE|tiny", "PING") && Window().Contains("moveDropped=1 "),
            "byte overflow evicts oldest even below four lines");
        Hold("MOBMOVE|good", "INTERELEVSTATE|" + new string('x', 16384));
        Wait(Send("PING"));
        Check(Seen("MOBMOVE|good", "PING") && Window().Contains("liftDropped=1 "),
            "oversize singleton rejected without displacing useful data");

        Hold("MOTIONEDGE|old-world");
        AccessTools.Method(typeof(NetNode), "AdvancePairAdmission").Invoke(node, null);
        Wait(Send("PING"));
        Check(Seen("PING") && Window().Contains("edgeSkipped=1 "), "no write across pair admission cut");

        Hold("MOTIONEDGE|ahead");
        gate.Wait();
        try { Check(!pose("1|miss\n", 1), "busy pose refused for producer retry"); }
        finally { gate.Release(); }
        Check(pose("1|retry\n", 2) && Seen("MOTIONEDGE|ahead", "1|retry") && Window().Contains("poseSkipped=1"),
            "drain before pose, no stale pose in buffer");

        foreach (bool position in new[] { false, true })
        {
            stream.Lines!.Clear();
            stream.Park = new(TaskCreationOptions.RunContinuationsAsynchronously);
            stream.ParkLine = position ? "1|park" : "MOBMOVE|park";
            Task first = position ? (pose("1|park\n", 3) ? Task.CompletedTask : throw new Exception("pose rejected"))
                                  : Send(stream.ParkLine);
            try { Wait(Send("MOTIONEDGE|tail")); }
            finally { stream.Park.TrySetResult(); }
            Wait(first);
            Check(SpinWait.SpinUntil(() => Seen(stream.ParkLine, "MOTIONEDGE|tail"), Timeout),
                "release drains tail without another offer after " + (position ? "pose" : "realtime"));
            stream.Park = null;
        }

        foreach (bool cut in new[]{ false, true })
        {
            stream.Lines!.Clear();
            stream.ParkLine = "MOBMOVE|held";
            stream.Park = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = Send(stream.ParkLine);
            pose("1|old\n", 4);
            for (int i = 0; i < 6; i++) Wait(Send("MOBMOVE|" + i));
            pose("1|latest\n", 5);
            if (cut) AccessTools.Method(typeof(NetNode), "AdvancePairAdmission").Invoke(node, null);
            stream.Park.SetResult();
            Wait(first);
            if (!gate.Wait(Timeout)) throw new TimeoutException("slot not drained");
            gate.Release();
            stream.Park = null;
            if (cut) Check(Seen("MOBMOVE|held"), "admission change drops pending pose and prefix");
            else Check(Seen("MOBMOVE|held", "MOBMOVE|3\nMOBMOVE|4\nMOBMOVE|5", "1|latest"),
                "newest pose survives eviction within four framed lines");
        }

        stream.Lines!.Clear();
        stream.Park = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = Send("MOBMOVE|held");
        pose("1|fits\n", 6);
        Wait(Send("MOBMOVE|" + new string('x', 16375))); // 16 KiB alone, too large with the slot.
        stream.Park.SetResult();
        Wait(held);
        Check(Seen("MOBMOVE|held", "1|fits"), "byte pressure never displaces a pending pose");

        Window();
        long prior = node.PositionWrites;
        stream.Park = new(TaskCreationOptions.RunContinuationsAsynchronously);
        held = Send("MOBMOVE|held");
        pose("1|fail\n", 7);
        stream.Fail = true;
        stream.Park.SetResult();
        Wait(held);
        stream.Fail = false;
        stream.Park = null;
        Check(node.PositionWrites == prior && (long)AccessTools.Field(typeof(NetNode), "_failedPositionWrite")
            .GetValue(node)! == 7 && Window().Contains("poseFlushed=0"),
            "failed slot requests retry for its sequence without counting a write");

        var clientStream = TcpFixtureStream.Create();
        clientStream.Lines = new();
        Set(client, "_stream", clientStream);
        var sendClient = AccessTools.Method(typeof(NetNode), "SendLineToStreamSafe");
        Task Guest(string line) => (Task)sendClient.Invoke(client, [clientStream, gate, line, null, null])!;
        gate.Wait();
        try { Wait(Guest("INTERELEVSTATE|guest")); }
        finally { gate.Release(); }
        Wait(Guest("PING"));
        Check(clientStream.Lines.ToArray().SequenceEqual(["INTERELEVSTATE|guest","PING"]), "client-side queue");

        gate.Wait();
        try
        {
            for (int i = 0; i < 128; i++) Wait(Send("MOTIONEDGE|warm"));
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 4096; i++) Send("MOTIONEDGE|hot").GetAwaiter().GetResult();
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Check(bytes == 0, $"busy producer allocated {bytes} B in 4096 offers");
        }
        finally { gate.Release(); }
        Wait(Send("PING"));
        // Isolate slot admission from the position producer's existing wire formatting.
        var write = AccessTools.GetDeclaredMethods(typeof(NetNode)).Where(m => m.Name == "TryWriteTcpPosition")
            .OrderByDescending(m => m.GetParameters()[0].ParameterType == typeof(NetworkStream)).First()
            .CreateDelegate<Func<NetworkStream,SemaphoreSlim,byte[],long,Peer,bool>>(node);
        var encoded = "1|reused\n"u8.ToArray();
        gate.Wait();
        try
        {
            for (int i = 0; i < 128; i++) write(stream, gate, encoded, 6, peer);
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 4096; i++) write(stream, gate, encoded, 7, peer);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Check(bytes == 0, $"busy slot allocated {bytes} B in 4096 encoded offers");
        }
        finally { gate.Release(); }
        Wait(Send("PING"));
        Saturated(node, pose, true);
        Saturated(node, pose, false);
        Set(node, "ID", 1);
        NetNode.LimitPositionOffers = true;
        Hooks.Patch(AccessTools.Method(typeof(NetNode), "WriteTcpLine"),
            new HarmonyMethod(typeof(TcpRealtimeChecks), nameof(HoldDequeuedHead)));
        foreach (var handoff in Enum.GetValues<Handoff>()) ReliableHandoff(node, handoff);
        foreach (var cut in Enum.GetValues<Cut>()) CutDuringPrefix(node, pose, cut);
    }

    static bool Resolve(ref Mob __result) { __result = Actor; return false; }
    static bool Snapshot(int syncId, ref bool sendStateSnapshot, ref NetNode.MobStateSnapshot stateSnapshot,
        ref NetNode.MobMoveSnapshot moveSnapshot, ref bool __result)
    {
        sendStateSnapshot = syncId % 2 == 1;
        if (sendStateSnapshot)
            stateSnapshot = new(syncId, 4, 5, 1, 25, 50, new string('Ж', 1000), "Zombie", "~", 17, 20);
        else moveSnapshot = new(syncId, 4, 5, 1, "run~0~1", 17);
        __result = true;
        return false;
    }
    static bool Capture(string line, ref Task __result)
    {
        Wire.Add(line);
        __result = Task.CompletedTask;
        return false;
    }
    static void Dirty(NetNode host)
    {
        // Only replace the native actor lookup and sampling. Exercise the real split, codecs and dispatch.
        Set(host, "_cts", new CancellationTokenSource());
        void Prefix(Type type, string method, string prefix) =>
            Hooks.Patch(AccessTools.Method(type, method), new HarmonyMethod(typeof(TcpRealtimeChecks), prefix));
        Prefix(typeof(MS), "ResolveMobBySyncIdLocked", nameof(Resolve));
        Prefix(typeof(MS), "TryBuildHostDirtySnapshotForQueue", nameof(Snapshot));
        Prefix(typeof(NetNode), "SendLineSafe", nameof(Capture));
        NetNode.WireMobFloor = static (_, _) => 1;
        var enqueue = AccessTools.Method(typeof(MS), "EnqueueHostMobDirtyLocked");
        for (int id = 1; id <= 4; id++)
            enqueue.Invoke(null, [id, Enum.Parse(enqueue.GetParameters()[1].ParameterType, id % 2 == 1 ? "State" : "Move")]);
        MS.FlushHostDirtyMobQueue(host);
        Console.WriteLine("dirty " + string.Join(" ", Wire.Select(x => x.Split('|')[0])));
        static bool Row(string line, int id)
        {
            var rows = new List<NetNode.MobMoveSnapshot>();
            return line.StartsWith(MobMoveBinary.MoveTag) && MobMoveBinary.TryReadMoves(line.AsSpan(MobMoveBinary.MoveTag.Length).TrimEnd('\n'), rows) &&
                MobMoveBinary.Bind(rows, 1, 17) && rows.Count == 1 && rows[0] is { X: 4, Y: 5, Dir: 1, Time: 0, AnimSlot: 1 } && rows[0].Index == id;
        }
        Check(Wire.Count >= 3 && Wire[0] == "MOBANIM2|1|0|1000|cnVu\n" && Row(Wire[1], 2) && Wire[2].StartsWith("MOBSTATE2|"),
            "definition and move before mid-loop state split");
        Check(Wire.Count == 5 && Row(Wire[3], 4) && Wire[4].StartsWith("MOBSTATE2|"),
            "move before final state, unchanged row");
    }

    public static void Run(NetNode node, NetNode client, NetNode steam, object remote, object bridge)
    {
        // The production window is written on a pool thread. Keep it out of the windows read here.
        AccessTools.Field(typeof(DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics), "_lastFlushTicks").SetValue(null, long.MaxValue / 2);
        // Use the production envelope-aware classifier. Payloads keep their outer tickets.
        var wire = typeof(NetNode).Assembly.GetType("CoopSyncFixes");
        int sub = 0;
        foreach (var method in new[] { "IsDroppableTcpRealtimeLine", "IsRealtimeSteamLine", "ResolveSteamSendType" })
            Hooks.Patch(AccessTools.Method(typeof(NetNode), method),
                new HarmonyMethod(AccessTools.Method(wire, "__tcCounter_ClassifyWireInner_" + ++sub)));
        Tcp(node, client);
        Window();
        string[] lines = ["MOBMOVE|one", "MOTIONEDGE|two", "INTERELEVSTATE|three"];
        foreach (var line in lines) Wait(steam.SendLineToSteamClientSafe((NetNode.SteamClientConnection)remote, line));
        var delivered = (string[])AccessTools.Property(bridge.GetType(), "Delivered").GetValue(bridge)!;
        Check(lines.All(x => NetNode.ResolveSteamSendType(x) == EP2PSend.k_EP2PSendUnreliable) &&
            delivered.SequenceEqual(lines.Select(x => "404 " + x)) && Window() == "", "Steam bytes, modes and no TCPRT");
        Dirty(steam);
        Console.WriteLine($"TCPRT checks={checks} failed={failures}");
        if (failures != 0) throw new Exception("TCP realtime regression");
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
$fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources @($source, "$PSScriptRoot/fixtures/TcpFixtureStream.cs") -References ($refs + $assembly.Location + "$work/GameProxy.dll") -AsPartsFixture
try {
    $tcp = New-TestServer
    $guest = New-Client $false
    $steam = New-TestServer
    $remote = New-TestPeer 404 2
    $nodeType.GetField('_steamClients',$instance).GetValue($steam)[2] = $remote
    $bridge = $nodeType.GetField('_steamBridge',$instance).GetValue($steam)
    $fixture.GetType('TcpRealtimeChecks',$true)::Run($tcp, $guest, $steam, $remote, $bridge)
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    throw
} finally {
    $current.SetValue($null, $null)
}
