# Managed endpoints only. No sockets, Steam initialization, native hooks or game objects.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir,
    [ValidateSet('both','off','on')][string]$Mode = 'both')
if ($Mode -eq 'both') {
    # The switch is read once per process, so each setting runs in a process of its own.
    $bad = foreach ($setting in 'off','on') {
        & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Mode $setting | Out-Host
        if ($LASTEXITCODE) { $setting }
    }
    if ($bad) { throw "send coalescing regression with the switch $($bad -join ' and ')" }
    Write-Host 'SEND-COALESCE both settings passed'
    return
}
$env:TC_SEND_COALESCE = if ($Mode -eq 'on') { '1' } else { $null }
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$work = [IO.Directory]::CreateTempSubdirectory('tc-send-coalescer-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:DCCM_MOB_WIRE_TEXT = $env:DCCM_MOB_SYNC_TRACE = $null
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    $path
}
& "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$source = "$work/CoalescerChecks.cs"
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

using Peer = NetNode.ClientConnection;
using SteamPeer = NetNode.SteamClientConnection;

// All captures run below the real router. The fixture has no socket, SDK, native hook or game.
public static class CoalescerChecks
{
    static int checks, failures;
    static readonly bool On = Environment.GetEnvironmentVariable("TC_SEND_COALESCE") == "1";
    static readonly Type? Receiver = typeof(NetNode).GetNestedType("FrameSender", BindingFlags.NonPublic);
    static readonly List<string> Trace = new();
    static void Check(bool ok, string name)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
    }
    static void Set(object obj, string field, object value) => AccessTools.Field(obj.GetType(), field).SetValue(obj, value);
    static T Blank<T>() where T:class
    {
        var item = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(item);
        return item;
    }
    static void Frame()
    {
        if (Receiver == null) return;
        var pump = AccessTools.Field(Receiver, "Instance").GetValue(null);
        AccessTools.Method(Receiver, "OnFrameUpdate").Invoke(pump, [0.016]);
    }
    static void Wait(Task task) => task.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
    static bool Until(Func<bool> done) => SpinWait.SpinUntil(done, 4000);
    static readonly Func<NetNode,string,long,bool> Pose =
        AccessTools.Method(typeof(NetNode),"TryWritePosition").CreateDelegate<Func<NetNode,string,long,bool>>();
    const string Position = "1|11|22|1|Gate|5|0|0|0|1\n";
    static string PoseLine(int i) => $"1|{i}|22|1|Gate|{i}|0|0|0|1\n";
    const string State = "MOBEPOCH|ticket-2|MOBSTATE2|AwAA\n";
    const string Hits = "MOBEVENT|3,1,1,1,9,hit|3;5,2,2,1,9,hit|5";
    const string Loot = "LOOT_WALLET|world|6|20|1";
    const string Move = "MOBMOVE|2,4,5,1,17,run,0,0,0";
    const string Death = "MOBDIE|2|3|0|0|1|босс";
    sealed class Recorder
    {
        public readonly List<(ulong Peer,string Text,byte[] Bytes,bool Reliable)> Writes = new();
        public TaskCompletionSource<bool>? Pause;
        public bool Reject, Uneven;
        public int Positions, Overlap;
        private int _busy;
        public Task<bool> Write(ulong id, byte[] bytes, bool reliable)
        {
            lock (Writes) Writes.Add((id, Encoding.UTF8.GetString(bytes), bytes, reliable));
            return Uneven ? Slow(bytes.Length) : Pause?.Task ?? Task.FromResult(!Reject);
        }
        // Some writes finish inline and some on another thread. The gate must keep them apart.
        private async Task<bool> Slow(int seed)
        {
            if (Interlocked.Increment(ref _busy) != 1) Interlocked.Increment(ref Overlap);
            if (seed % 3 != 0) await Task.Yield();
            if (seed % 7 == 0) Thread.SpinWait(4000);
            Interlocked.Decrement(ref _busy);
            return true;
        }
        public string[] Packets { get { lock (Writes) return Writes.Select(w => w.Text).ToArray(); } }
        public string Text => string.Concat(Packets);
    }
    sealed class Sink : NetworkStream
    {
        Sink() : base(null!) {}
        public Recorder Output = null!;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            if (!await Output.Write(2, data.ToArray(), true)) throw new IOException("test write refused");
        }
        public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
        protected override void Dispose(bool disposing) {}
    }
    sealed class Bridge(Recorder output) : ISteamP2PBridge
    {
        public bool TrySend(ulong id, EP2PSend mode, int channel, byte[] payload, out string error)
        {
            error = "";
            _ = SendTrackedAsync(id, mode, channel, payload);
            return !output.Reject;
        }
        public Task<bool> SendTrackedAsync(ulong id, EP2PSend mode, int channel, byte[] payload) =>
            output.Write(id, payload, mode == EP2PSend.k_EP2PSendReliable);
        public bool TrySendPosition(ulong id, int channel, byte[] payload, out Task<bool> written)
        {
            output.Positions++;
            written = output.Write(id, payload, false);
            return true;
        }
        public bool IsRunning => true;
        public SteamConnect.HostLobbyResult? HostLobbyResult => null;
        public ulong LocalSteamId => 1;
        public void SetReliableFailureHandler(Action<ulong> handler) {}
        public void SealWrites() {}
        public bool TryClosePeer(ulong id) => true;
        public Task<bool> ClosePeerAsync(ulong id) => Task.FromResult(true);
        public bool TrySetRichPresence(string key, string value, out string error) => throw new NotSupportedException();
        public bool TryClearRichPresence(out string error) => throw new NotSupportedException();
        public bool TryReadPacket(out SteamP2PWorkerPacket packet) => throw new NotSupportedException();
        public bool TryReadWarning(out string warning) => throw new NotSupportedException();
        public bool TryReadSessionFail(out ulong id) => throw new NotSupportedException();
        public void Dispose() {}
    }
    sealed class Seat
    {
        public readonly Recorder Output = new();
        public readonly NetNode Host;
        public readonly Peer Tcp;
        public readonly SteamPeer Steam = new(new CSteamID(102), 2);
        public readonly Dictionary<int, SteamPeer> Peers = new();
        public readonly Dictionary<int, Peer> Clients = new();
        public readonly CancellationTokenSource Stop = new();
        public readonly bool P2P;
        public Seat(NetNode host, bool steam)
        {
            Host = host;
            P2P = steam;
            var stream = Blank<Sink>();
            stream.Output = Output;
            Tcp = Blank<Peer>();
            Set(Tcp, "TcpWrites", new NetNode.TcpWriteQueue());
            Set(Tcp, "<AssignedId>k__BackingField", 2);
            Set(Tcp, "<Stream>k__BackingField", stream);
            Set(Tcp, "<SendLock>k__BackingField", new SemaphoreSlim(1,1));
            Set(Tcp, "Receive", new TwinCells.Network.ReceiveInbox());
            Tcp.TryCompleteHandshake();
            Steam.TryCompleteHandshake();
            if (steam) Peers.Add(2, Steam);
            else Clients.Add(2, Tcp);
            Set(host, "_cts", Stop);
            Set(host, "_useSteamTransport", steam);
            Set(host, "_realtimePacketBudget", new NetPacketBudget(int.MaxValue, 16));
            Set(host, "_steamBridge", steam ? new Bridge(Output) : null!);
            Set(host, "_steamClients", Peers);
            Set(host, "_clients", Clients);
        }
        public Task Send(string line) => P2P ? Host.SendLineToSteamClientSafe(Steam,line) : Host.SendLineToClientSafe(Tcp,line);
        public Task Broadcast(string line) => Host.SendLineSafe(line);
        // PAIR loot enters below the router on TCP and as a tracked send on Steam.
        public Task Wallet(string line) => P2P
            ? Host.SendLineToSteamClientSafe(Steam,line,EP2PSend.k_EP2PSendReliable)
            : (Task)AccessTools.Method(typeof(NetNode),"QueueReliableTcpLine").Invoke(Host,[Tcp.Stream, Tcp.SendLock, line, Tcp, 0L, null])!;
        public TaskCompletionSource<bool> Hold() => Output.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Finish(params Task[] tasks) { Frame(); Wait(Task.WhenAll(tasks)); }
    }
    static void Sample(Seat seat)
    {
        var output = seat.Output;
        bool pose = Pose(seat.Host, Position, 5);
        var a = seat.Send(State);
        var b = seat.Broadcast(Hits);
        var c = seat.Broadcast(Loot);
        seat.Finish(a,b,c);
        var tag = seat.P2P ? "Steam" : "TCP";
        Check(pose && output.Text == Position + State + Hits + "\n" + Loot + "\n", tag + " frame bytes");
        Check(output.Writes.Count == (On ? 2 : 4), $"{tag} host model 60 fps, one LINK pose + STATE + HIT + loot = {output.Writes.Count * 60} writes/s");
        foreach (var w in output.Writes) Trace.Add($"{tag}/{w.Peer}/{w.Reliable}/{Convert.ToHexString(w.Bytes)}");
        output.Writes.Clear();
        foreach (var line in new[] {Death,Move,"PING","PAIR_EXIT|fixture","RESTART|ack|5","READY|1|1","USER|1|ёж\n"})
        {
            seat.Finish(seat.Send(line));
            var w = output.Writes[^1];
            Trace.Add($"{tag}/{w.Peer}/{w.Reliable}/{Convert.ToHexString(w.Bytes)}");
        }
        Check(output.Writes.Count == 7, tag + " direct trace");
    }
    // SendLootPacket uses a tracked reliable Steam offer and the TCP wallet
    // entry. Exercise those exact sinks separately from the broadcast trace.
    static void HostFrame(Seat seat)
    {
        var pose = Pose(seat.Host, Position, 5);
        var hit = seat.Send(Hits);
        var state = seat.Send(State);
        var loot = seat.Wallet(Loot);
        seat.Finish(hit,state,loot);
        Check(pose && seat.Output.Text==Position + Hits + "\n" + State + Loot + "\n", "model preserves all framed bytes");
        int count = seat.Output.Writes.Count;
        Check(count == (On ? seat.P2P ? 3 : 2 : 4),
            $"MODEL {(seat.P2P ? "Steam" : "TCP")} frames/s=60 peers=1 LINK+HIT+STATE+wallet packets/s={60*count}");
    }
    static void Boundaries(Seat seat, bool rt)
    {
        int limit = seat.P2P ? (rt ? 1100 : 16384) : 8192;
        var prefix = (rt ? "MOBMOVE|" : "MOBEVENT|") + "ёж";
        var first = prefix + new string('a', limit - 2*Encoding.UTF8.GetByteCount(prefix) - 2);
        var a = seat.Send(first);
        var b = seat.Send(prefix + "\n");
        Check(!a.IsCompleted && !b.IsCompleted && seat.Output.Writes.Count == 0, $"exact {limit} B includes LF and UTF8 rt={rt}");
        var c = seat.Send(prefix);
        Wait(a); Wait(b);
        Check(!c.IsCompleted && seat.Output.Writes.Single().Bytes.Length == limit, "cap sends old packet only");
        seat.Finish(c);
        Check(seat.Output.Text == first + "\n" + prefix + "\n" + prefix + "\n", "cap order and ownership");
    }

    // Without batching each of these lines is on the wire before the cut. A cut later in the
    // same frame must not cost the peer any of them: loot, HP and fences are never sent again,
    // and a death has to reach the guest before the loot it paid for.
    static readonly string[] Offered = [Move, Death, Hits, Loot, "HP|1|80|100|0.5|0|0", "ATK|1|Sword|0|7|attack",
        "LOOT_FENCE_ACK|world|3|2", State];
    static void Cut(Seat seat, string kind)
    {
        var host = seat.Host;
        var sent = Offered.Select(seat.Send).ToList();
        sent.Add(seat.Wallet("LOOT_GRANT|world|4"));
        switch (kind)
        {
            case "alias": host.ClearMobSyncQueues(); break;
            case "world": host.ClearRemoteRoomMarkers(); break;
            case "room": host.CutPositionHistory(); break;
            case "restart": Set(host, "_restartPending", 1); break;
        }
        sent.Add(seat.Send("ATK|1|Bow|1|8|attack"));
        seat.Finish([..sent]);
        var expected = string.Concat(Offered.Append("LOOT_GRANT|world|4").Append("ATK|1|Bow|1|8|attack")
            .Select(x => x.EndsWith('\n') ? x : x + "\n"));
        Check(seat.Output.Text == expected, $"{kind} cut between offer and frame tail loses and reorders nothing (loot, HP, ATK, fence, MOB)");
    }
    static void CutBehindGate(Seat seat)
    {
        var hold = seat.Hold();
        var held = seat.Send(Hits);
        Frame();
        if (!Until(() => seat.Output.Packets.Length == 1)) throw new TimeoutException("no held write");
        var next = seat.Send(Death);
        Frame();
        seat.Host.ClearMobSyncQueues();
        seat.Host.ClearRemoteRoomMarkers();
        hold.SetResult(true);
        Wait(Task.WhenAll(held, next));
        Check(seat.Output.Text == Hits + "\n" + Death + "\n", "cut while the FIFO waits on the gate keeps the queued death");
    }
    // Dropped lines complete normally, as the direct senders do. A caller may await them.
    static void Discard(Seat seat, string reason)
    {
        var a = seat.Send(Death);
        var b = seat.Send(Move);
        switch (reason)
        {
            case "pair": Set(seat.Host,"_pairAdmissionGeneration",1L); break;
            case "stop": seat.Stop.Cancel(); break;
            case "loss": seat.Clients.Clear(); seat.Peers.Clear(); break;
            case "replacement":
                if (seat.P2P) seat.Peers[2] = new SteamPeer(seat.Steam.SteamId, 2);
                else seat.Clients[2] = Blank<Peer>();
                break;
            case "BYE": (seat.P2P ? seat.Steam.Receive : seat.Tcp.Receive).Retire(); break;
        }
        if (reason != "stop") Frame();
        Check(Until(() => a.IsCompleted && b.IsCompleted) && a.IsCompletedSuccessfully &&
            b.IsCompletedSuccessfully && seat.Output.Writes.Count == 0, "discard " + reason);
        if (reason == "stop") return;
        var late = seat.Send(Death);
        Frame();
        Wait(late);
        Check(seat.Output.Text == (reason == "pair" ? Death + "\n" : ""), "only a new pair admission reopens the seat after " + reason);
    }
    // The accept loop awaits these three after the replay. A joiner can leave, or its
    // socket can fail, while they wait for the frame tail. Neither may throw there.
    static void Join(Seat seat, string how)
    {
        var remotes = AccessTools.Field(typeof(NetNode), "_remotes").GetValue(seat.Host)!;
        var state = Activator.CreateInstance(remotes.GetType().GetGenericArguments()[1],
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [3], null)!;
        AccessTools.Property(state.GetType(), "Username")?.SetValue(state, "Partner");
        AccessTools.Field(state.GetType(), "Username")?.SetValue(state, "Partner");
        remotes.GetType().GetMethod("Add")!.Invoke(remotes, [3, state]);
        if (how == "left before") seat.Clients.Clear();
        if (how == "write fails") seat.Output.Reject = true;
        var known = (Task)AccessTools.Method(typeof(NetNode), "SendKnownUsersToClientSafe").Invoke(seat.Host, [seat.Tcp])!;
        if (how != "write fails") Wait(known);
        var hp = seat.Send("HP|1|80|100|0.5|0|0\n");
        if (how == "left after") seat.Clients.Clear();
        if (how == "BYE") seat.Tcp.Receive.Retire();
        if (how == "epoch") seat.Host.ClearMobSyncQueues();
        Frame();
        string error = "";
        try { Wait(known); Wait(hp); }
        catch (Exception ex) { error = ex.GetType().Name; }
        Check(error == "", $"join-time sends complete normally, joiner {how} {error}");
        if (how == "epoch") Check(seat.Output.Text.Contains("USER|3|Partner\n") && seat.Output.Text.EndsWith("HP|1|80|100|0.5|0|0\n"),
            "join-time HP survives an epoch change");
    }
    static void Receipt(Seat seat, bool success, bool rt)
    {
        var output = seat.Output;
        var hold = seat.Hold();
        var first = seat.Send(rt ? Move : State);
        var second = seat.Send(rt ? Move : Hits);
        Frame();
        if (On) Check(!first.IsCompleted && !second.IsCompleted, "no early receipt");
        hold.SetResult(success);
        output.Reject = !success;
        string error = "";
        try { Wait(Task.WhenAll(first,second)); } catch (Exception ex) { error = ex.GetType().Name; }
        Check(error == "" && (!On || output.Writes.Count == 1), $"receipt completes normally success={success} realtime={rt} {error}");
    }
    static void CheckOrder(Seat seat)
    {
        var a = seat.Send(Move);
        var b = seat.Send(Death);
        var c = seat.Broadcast(Loot);
        seat.Finish(a,b,c);
        var w = seat.Output.Writes;
        Check(w.Count == 2 && seat.Output.Text == Move + "\n" + Death + "\n" + Loot + "\n" &&
            (!seat.P2P || (!w[0].Reliable && w[1].Reliable)), "MOVE precedes state class, death precedes loot");
        w.Clear();
        var d = seat.Broadcast(Hits);
        var e = seat.Send(Move);
        var f = seat.Send(State);
        seat.Finish(d,e,f);
        Check(seat.Output.Text == Hits + "\n" + Move + "\n" + State, "interleaved classes");
        w.Clear();
        foreach (var control in new[]{"HELLO|x","WELCOME|x","ID|2","PING","PAIR_ID|x","RESTART|begin|1","RUNACK|x","READY|1|1"})
        {
            var before = seat.Send(Death);
            var barrier = seat.Send(control);
            Wait(Task.WhenAll(before, barrier));
            Check(seat.Output.Text == Death + "\n" + control + "\n", "urgent " + control);
            w.Clear();
        }
    }
    // A held socket write stands for a congested link. Nothing below offers another line
    // after the release, so each sample has to leave on the wakeup of the held write.
    static void Busy(Seat seat)
    {
        var hold = seat.Hold();
        var a = seat.Send(Move);
        Frame();
        var b = seat.Send(Move + "2");
        Frame();
        var c = seat.Send(Move + "3");
        Frame();
        Check(seat.Output.Packets.Length == 1, "busy TCP holds later movement");
        hold.SetResult(true);
        Wait(Task.WhenAll(a,b,c));
        Check(Until(() => seat.Output.Text == Move + "\n" + Move + "2\n" + Move + "3\n"), "release writes held movement without another frame");
    }
    static void Alternating(Seat seat)
    {
        var hold = seat.Hold();
        var start = seat.Send(State);
        Frame();
        if (!Until(() => seat.Output.Packets.Length == 1)) throw new TimeoutException("no held write");
        var sent = new[] { Hits, Move, Death, Move + "2" }.Select(seat.Send).ToArray();
        Frame();
        hold.SetResult(true);
        Wait(Task.WhenAll([start, ..sent]));
        int At(string line) => seat.Output.Text.IndexOf(line + "\n", StringComparison.Ordinal);
        Check(Until(() => At(Move + "2") >= 0) && At(Hits) > 0 && At(Death) > At(Hits) && At(Move) >= 0 &&
            At(Move + "2") > At(Move), "a busy socket drops no movement across a reliable boundary");
    }
    static void Bypass(Seat seat)
    {
        var a = seat.Send(Death);
        Task b = seat.P2P
            ? seat.Host.SendLineToSteamClientSafe(seat.Steam, Hits, EP2PSend.k_EP2PSendReliable)
            : (Task)AccessTools.Method(typeof(NetNode),"SendQueuedTcpLine").Invoke(seat.Host,[seat.Tcp, Hits,0L])!;
        Wait(Task.WhenAll(a,b));
        Check(seat.Output.Writes.Count==2 && seat.Output.Text == Death + "\n" + Hits + "\n", "tracked prefix first");
        seat.Output.Writes.Clear();
        // One offer. The producer must not have to come back for a pose that only waited for
        // the packet flushed ahead of it.
        var c = seat.Send(Death);
        bool sent = Pose(seat.Host, Position, 7);
        Wait(c);
        bool both = Until(() => seat.Output.Text.Length == (Death + "\n" + Position).Length);
        Check(both && (!On || (sent && seat.Output.Text == Death + "\n" + Position)) && (!seat.P2P || seat.Output.Positions==1),
            $"one pose offer follows the reliable prefix (accepted={sent})");
    }
    // Hits land in every frame of a fight. The pose offered after them keeps its cadence.
    static void Combat(Seat seat)
    {
        int accepted = 0;
        bool ordered = true;
        var tasks = new List<Task>();
        for (int i = 1; i <= 10; i++)
        {
            tasks.Add(seat.Send(Hits + i));
            if (Pose(seat.Host, PoseLine(i), i)) accepted++;
            Frame();
            var line = PoseLine(i);
            if (!Until(() => seat.Output.Text.Contains(line))) { ordered = false; break; }
            var text = seat.Output.Text;
            if (On && text.IndexOf(line, StringComparison.Ordinal) < text.IndexOf(Hits + i + "\n", StringComparison.Ordinal)) ordered = false;
        }
        Wait(Task.WhenAll(tasks));
        int poses = seat.Output.Text.Split('\n').Count(x => x.StartsWith("1|"));
        Check(ordered && poses == 10 && (!On || accepted == 10), $"ten combat frames deliver ten poses, accepted={accepted} delivered={poses}");
    }
    static void Congested(Seat seat)
    {
        var hold = seat.Hold();
        var tasks = new List<Task> { seat.Send(Death) };
        Frame();
        if (!Until(() => seat.Output.Packets.Length == 1)) throw new TimeoutException("no held write");
        int accepted = 0;
        for (int i = 1; i <= 6; i++)
        {
            tasks.Add(seat.Send(Hits + i));
            if (Pose(seat.Host, PoseLine(i), i)) accepted++;
            Frame();
        }
        hold.SetResult(true);
        Wait(Task.WhenAll(tasks));
        Check(Until(() => seat.Output.Text.Contains(PoseLine(6))), "congested link delivers the newest pose with no further offer");
        var packets = seat.Output.Packets;
        var lines = seat.Output.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Check(accepted == 0 && lines.Count(x => x.StartsWith("1|")) == 1 && Array.IndexOf(packets, PoseLine(6)) is > 0 and <= 2 &&
            lines.Where(x => x.StartsWith("MOBEVENT")).SequenceEqual(Enumerable.Range(1,6).Select(i => Hits + i)),
            $"parked pose is superseded, does not wait for the whole FIFO and is refused to the producer, at={Array.IndexOf(packets, PoseLine(6))}");
    }
    // The game thread, a replay worker and the keep-alive loop all reach one socket.
    static void Stress(Seat seat)
    {
        const int frames = 2000;
        var output = seat.Output;
        output.Uneven = true;
        // Stay below the 512-line bound that retires a peer. The backlog still never empties for long.
        void Pace()
        {
            if (Volatile.Read(ref seat.Tcp.TcpWrites.Count) > 200 && !Until(() => Volatile.Read(ref seat.Tcp.TcpWrites.Count) < 100))
                throw new TimeoutException("writer stopped");
        }
        var tasks = new System.Collections.Concurrent.ConcurrentBag<Task>();
        var worker = Task.Run(() =>
        {
            for (int i = 1; i <= frames; i++)
            {
                Pace();
                tasks.Add(seat.Send("READY|2|" + i));
                if (i % 50 == 0) tasks.Add(seat.Send("PING"));
                Thread.SpinWait(i % 5 * 400);
            }
        });
        for (int i = 1; i <= frames; i++)
        {
            Pace();
            for (int n = 0; n <= i % 3; n++) tasks.Add(seat.Send($"ATK|1|{i}|{n}"));
            tasks.Add(seat.Send("MOBMOVE|" + i));
            if (i % 2 == 0) Pose(seat.Host, PoseLine(i), i);
            if (i % 4 == 0) tasks.Add(seat.Send($"HP|1|{i}"));
            Frame();
            Thread.SpinWait(i % 11 * 200);
        }
        Wait(worker);
        Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        bool drained = Until(() => output.Text.Contains(PoseLine(frames)) && output.Text.Contains($"MOBMOVE|{frames}\n"));
        var lines = output.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        int[] Ids(string tag) => lines.Where(x => x.StartsWith(tag)).Select(x => int.Parse(x.Split('|')[tag == "READY|2|" ? 2 : 1])).ToArray();
        bool Rising(int[] ids) => ids.Zip(ids.Skip(1)).All(p => p.First < p.Second);
        var game = Enumerable.Range(1, frames).SelectMany(i => Enumerable.Range(0, i % 3 + 1).Select(n => $"ATK|1|{i}|{n}")
            .Concat(i % 4 == 0 ? [$"HP|1|{i}"] : Array.Empty<string>()));
        Check(lines.Where(x => x[0] is 'A' or 'H').SequenceEqual(game), "every reliable game line arrives once and in order");
        Check(Ids("READY|2|").SequenceEqual(Enumerable.Range(1, frames)), "every worker line arrives once and in order");
        Check(drained && Rising(Ids("MOBMOVE|")) && Rising(Ids("1|")), $"movement and poses only move forward and the last ones arrive, moves={Ids("MOBMOVE|").Length} poses={Ids("1|").Length}");
        Check(output.Overlap == 0, "one writer owns the socket at a time");
    }
    static void Final(Seat seat)
    {
        var d = seat.Send(Death);
        seat.Host.SendControlAndFlush("KICK");
        Frame();
        Wait((Task)AccessTools.Field(typeof(NetNode),"_finalControlWrite").GetValue(seat.Host)!);
        Wait(d);
        if (On) { Wait(seat.Send(Death)); Frame(); }
        Check(seat.Output.Text == Death + "\nKICK\n", "final control follows the pending frame and stays last");
    }
    static void Close(Seat seat)
    {
        var a = seat.Send(Hits);
        var b = seat.Send("BYE");
        Wait(Task.WhenAll(a,b));
        var c = seat.Send(Death);
        Frame();
        Check(c.IsCompletedSuccessfully && seat.Output.Text == Hits + "\nBYE\n", "no offer after BYE");
    }
    // The lobby cap answers an account that has no connection object on the host.
    static void Refused(Seat seat)
    {
        const string full = "WELCOME|0|LOBBY FULL\n";
        var held = seat.Send(Death);
        Wait((Task)AccessTools.Method(typeof(NetNode), "SendLineToSteamBridgeSafe").Invoke(seat.Host, [999UL, full, EP2PSend.k_EP2PSendReliable, 1])!);
        Check(seat.Output.Writes.Any(w => w.Peer == 999 && w.Text == full && w.Reliable), "lobby-full reject reaches an unregistered account");
        seat.Finish(held);
    }
    // A blocking level load stops the frame pump. The transport's own loop is still running.
    static void Stall(Seat seat)
    {
        Frame();
        Set(seat.Host, "_lastSteamKeepAliveSentTicks", Stopwatch.GetTimestamp());
        var loop = (Task)AccessTools.Method(typeof(NetNode), "SteamKeepAliveLoop").Invoke(seat.Host, [seat.Stop.Token])!;
        var ack = seat.Send("LOOT_FENCE_ACK|world|3|2");
        Check(SpinWait.SpinUntil(() => ack.IsCompleted, 1500) && seat.Output.Text == "LOOT_FENCE_ACK|world|3|2\n",
            "a stalled frame pump cannot hold a fence receipt until the load ends");
        seat.Stop.Cancel();
        Wait(loop);
    }
    sealed class Log : Serilog.Core.ILogEventSink
    {
        public readonly List<string> Lines = new();
        public void Emit(Serilog.Events.LogEvent entry) => Lines.Add(entry.RenderMessage());
    }
    static void Counters()
    {
        var capture = new Log();
        using var log = new Serilog.LoggerConfiguration().WriteTo.Sink(capture).CreateLogger();
        // A pool thread writes a claimed window. Finish waits for it, as process exit does.
        var finish = AccessTools.Method(typeof(TwinCells.Diagnostics.PerfCounters), "Finish");
        NetTrafficDiagnostics.RecordSent("A\nB\n"u8);
        NetTrafficDiagnostics.TryFlush(log,"Host");
        finish?.Invoke(null, null);
        Check(capture.Lines.Any(x=>x.Contains("sentLines=2 sentPackets=1 sentBytes=4")), "packet and line counts");
        // One delta of the fallback worker next to one local write.
        var delta = new WorkerTraffic { SentLines = 3, SentBytes = 9 };
        AccessTools.Field(typeof(WorkerTraffic), "SentPackets")?.SetValue(delta, 2L);
        NetTrafficDiagnostics.RecordWorker(delta);
        NetTrafficDiagnostics.RecordSent("C\n"u8);
        AccessTools.Field(typeof(NetTrafficDiagnostics), "_lastFlushTicks").SetValue(null, 0L);
        capture.Lines.Clear();
        NetTrafficDiagnostics.TryFlush(log,"Host");
        finish?.Invoke(null, null);
        Check(capture.Lines.Any(x=>x.Contains("sentLines=4 sentPackets=3 sentBytes=11")), "fallback worker packets " + capture.Lines.FirstOrDefault());
        if (!On || Receiver==null) return;
        var reason = typeof(NetTrafficDiagnostics).GetNestedType("FlushReason",BindingFlags.NonPublic)!;
        var record = AccessTools.Method(typeof(NetTrafficDiagnostics), "RecordFlush");
        int[] counts = [3,1,2,1];
        foreach (var value in Enum.GetValues(reason)) record.Invoke(null,[value,counts[(int)value]]);
        TwinCells.Diagnostics.PerfCounters.TryFlush(capture.Lines.Add, "Client", Stopwatch.GetTimestamp()+6*Stopwatch.Frequency);
        Check(capture.Lines.Any(x=>x.Contains("g=SEND role=Client coalescedLines=7 coalescedPackets=4 linesPerPacket=1.75 frame=1 urgent=1 cap=1 bypass=1")), "mean and four flush reasons");
    }
    static void Guest(Seat seat)
    {
        var host = seat.Host;
        Set(host,"_role",NetRole.Client);
        Set(host,"_steamHostId",new CSteamID(102));
        Set(host,"_hasRemote",true);
        var send = AccessTools.Method(typeof(NetNode), "SendLineToSteamBridgeSafe");
        Task Offer(string line) => (Task)send.Invoke(host,[102UL,line,EP2PSend.k_EP2PSendReliable,0])!;
        var a=Offer(Hits);
        var b=Offer(Loot);
        seat.Finish(a,b);
        Check(seat.Output.Writes.Single().Text==Hits+"\n"+Loot+"\n","Steam client bridge");
        seat.Output.Writes.Clear();
        var c=Offer(Hits);
        bool sent=Pose(host,Position,9);
        Wait(c);
        Check(sent && seat.Output.Text==Hits+"\n"+Position && seat.Output.Positions==1,"guest pose follows its own pending hits");
    }
    static void Fanout(Seat seat)
    {
        var second = new SteamPeer(new CSteamID(103),3);
        second.TryCompleteHandshake();
        seat.Peers.Add(3,second);
        var a = seat.Send(State);
        var b = seat.Host.SendLineToSteamClientSafe(second, State.Replace("ticket-2","ticket-3"));
        var c = seat.Broadcast(Hits);
        seat.Finish(a,b,c);
        var w = seat.Output.Writes;
        Check(w.Count == 2 && w.Single(x=>x.Peer==102).Text == State + Hits + "\n" &&
            w.Single(x=>x.Peer==103).Text == State.Replace("ticket-2","ticket-3")+Hits+"\n","addressed peer isolation");
    }
    public static void Start()
    {
        if (Receiver != null) AccessTools.Method(Receiver,"Activate").Invoke(null, null);
        Check(Receiver!=null, "late receiver present");
        if (Receiver != null) Counters();
    }
    public static void Run(NetNode host, bool steam, string name)
    {
        // Batch shape and batch-only discards need the switch. Everything else is what the
        // peer may rely on, so both settings answer the same script.
        bool batchOnly = name is "reliable" or "realtime" or "order" or "guest" or "fanout" or "close" or
            "pair" or "stop" or "loss" or "replacement" or "BYE";
        if (batchOnly && (!On || Receiver==null)) return;
        var seat = new Seat(host,steam);
        try
        {
            switch(name)
            {
                case "model": Sample(seat); break;
                case "host": HostFrame(seat); break;
                case "reliable": Boundaries(seat,false); break;
                case "realtime": Boundaries(seat,true); break;
                case "order": CheckOrder(seat); break;
                case "alias" or "world" or "room" or "restart": Cut(seat,name); break;
                case "gate": if (!steam) CutBehindGate(seat); break;
                case "busy": if (!steam) Busy(seat); break;
                case "alternating": if (!steam) Alternating(seat); break;
                case "bypass": Bypass(seat); break;
                case "combat": Combat(seat); break;
                case "congested": if (!steam) Congested(seat); break;
                case "stress": if (!steam) Stress(seat); break;
                case "final": Final(seat); break;
                case "close": Close(seat); break;
                case "refused": if (steam) Refused(seat); break;
                case "stall": Stall(seat); break;
                case "guest": if (steam) Guest(seat); break;
                case "fanout": if (steam) Fanout(seat); break;
                case "delayed": Receipt(seat,true,false); break;
                case "reject": Receipt(seat,false,false); break;
                case "rtReject": Receipt(seat,false,true); break;
                case "pair" or "stop" or "loss" or "replacement" or "BYE": Discard(seat,name); break;
                default: if (!steam) Join(seat,name["join ".Length..]); break;
            }
        }
        catch(Exception ex) { Check(false, $"{(steam ? "Steam" : "TCP")}/{name} {ex.GetBaseException()}"); }
        finally { seat.Stop.Cancel(); }
    }
    public static void End()
    {
        string digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",Trace))));
        Console.WriteLine($"TRACE packets={Trace.Count} sha256={digest}");
        if (!On) Check(digest=="454762011B4B0AAC614B8B97AB6CE3F8F2F3EBEBCFB116DE485F2928EFCA5B8D","7a6832c9 trace including packet boundaries, modes, endpoints and exact bytes");
        Console.WriteLine($"SEND-COALESCE on={On} checks={checks} passed={checks-failures} failed={failures}");
        if (failures != 0) throw new Exception("send coalescing regression");
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
$fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $source -References ($refs + $assembly.Location + "$work/GameProxy.dll") -AsPartsFixture
$type = $fixture.GetType('CoalescerChecks',$true)
try {
    $type::Start()
    foreach ($steam in $false,$true) {
        foreach ($case in 'model','host','reliable','realtime','order','alias','world','room','restart','gate','busy','alternating',
                   'bypass','combat','congested','stress','guest','fanout','refused','delayed','reject','rtReject','pair','stop','loss',
                   'replacement','BYE','close','final','stall','join stays','join left before','join left after','join BYE',
                   'join epoch','join write fails') {
            $type::Run((New-TestServer), $steam, $case)
        }
    }
    $type::End()
} finally {
    $current.SetValue($null,$null)
}
