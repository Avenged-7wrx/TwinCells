[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')

# Both real bridge entry points, with a parked managed writer. No worker process or Steam SDK.
$refs = @('0Harmony.dll','Steamworks.NET.dll','Serilog.dll','ModCore.dll','ModCore.Common.dll') |
    ForEach-Object { Join-Path $RefDir $_ }
$refs += Join-Path $Build 'mod/TwinCells/TwinCells.dll'
$source = @'
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Steamworks;
using TwinCells.Diagnostics;
using Native = DeadCellsMultiplayerMod.SteamP2PInProcessBridge;
using Worker = DeadCellsMultiplayerMod.SteamP2PWorkerBridge;

public static class SteamPoseProbe
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    const EP2PSend U = EP2PSend.k_EP2PSendUnreliable, R = EP2PSend.k_EP2PSendReliable;
    static readonly bool latest = Environment.GetEnvironmentVariable("TC_STEAM_POSE_LATEST_WINS") == "1";
    static readonly TimeSpan timeout = TimeSpan.FromSeconds(8);
    static int checks, failures;
    static void Check(bool ok, string name)
    {
        checks++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
        if (!ok) failures++;
    }
    static void Set(object obj, string name, object value) => obj.GetType().GetField(name, Any)!.SetValue(obj, value);
    static T Bare<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static readonly Func<int, double, double, int, string, long, long, long, long?, long, string> Encode =
        typeof(NetNode).GetMethod("BuildPosLine", Any)!
            .CreateDelegate<Func<int, double, double, int, string, long, long, long, long?, long, string>>();
    static byte[] Pose(int seq, int actor = 1, long segment = 7, long slot = 0, long world = 8, string level = "Bank") =>
        Encoding.UTF8.GetBytes(Encode(actor, seq, 2, 1, level, seq, segment, slot, world, 0));
    static bool Superseded(Task<bool> task) => task.IsCompletedSuccessfully && !task.Result &&
        task.AsyncState?.GetType().GetField("Superseded", Any)?.GetValue(task.AsyncState) is true;
    static Task<bool> Offer(ISteamP2PBridge bridge, byte[] bytes, ulong peer = 101, int channel = 1)
    {
        if (!bridge.TrySendPosition(peer, channel, bytes, out var receipt)) throw new Exception("pose rejected");
        return receipt;
    }
    static void QueueCase(ISteamP2PBridge bridge, NetNode node)
    {
        Console.WriteLine(bridge.GetType().Name);
        using var parked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var seen = new List<SteamWrite>();
        var queue = new SteamOutboundQueue(item => {
            if (seen.Count == 0) { parked.Set(); if (!release.Wait(timeout)) throw new TimeoutException(); }
            seen.Add(item);
        }, Console.WriteLine) { Measured = true };
        Set(bridge, "_outbound", queue);
        var first = Pose(1);
        var flight = Offer(bridge, first);
        if (!parked.Wait(timeout)) throw new TimeoutException("no in-flight pose");
        var expected = new List<byte[]?> { first };
        var accepted = new List<Task<bool>> { flight };
        Task<bool> Add(byte[] bytes, ulong peer = 101, int channel = 1)
        {
            expected.Add(bytes);
            var receipt = Offer(bridge, bytes, peer, channel);
            accepted.Add(receipt);
            return receipt;
        }
        try
        {
            var old = Add(Pose(2));
            Add(Pose(3, actor: 2));
            Add(Pose(4, segment: 9));
            Add(Pose(5), channel: 0);
            Add(Pose(6), peer: 202);
            Add(Pose(7, slot: 1));
            Add(Pose(8, world: 1));
            Add(Pose(9, level: "Other"));
            Thread.Sleep(25); // Age actor 2 behind the head while the writer is parked.
            var fresh = Pose(100);
            if (latest)
            {
                expected[1] = fresh;
                accepted.Remove(old);
                accepted.Add(Offer(bridge, fresh));
            }
            else Add(fresh);
            Check(latest ? Superseded(old) : !old.IsCompleted, "old receipt before drain");
            Check(accepted.All(t => !t.IsCompleted), "in-flight and distinct keys pending");
            var reliable = "KICK\n"u8.ToArray();
            expected.Add(reliable);
            accepted.Add(bridge.SendTrackedAsync(101, R, 1, reliable));
            long age = (long)typeof(PerfCounters.Gauge).GetField("_pair", Any)!.GetValue(SteamTelemetry.Oldest)! >> 32;
            Check(age >= 15, "older second pose still contributes to FIFO age");
            Add(Pose(101));
            var generic = Pose(102);
            expected.Add(generic);
            accepted.Add(bridge.SendTrackedAsync(101, U, 1, generic));
            Add(Pose(103));
            var edge = "MOTIONEDGE|1|7\n"u8.ToArray();
            expected.Add(edge);
            if (!bridge.TrySend(101, U, 1, edge, out _)) throw new Exception("edge rejected");
            Add(Pose(104));
            void Close(ulong id)
            {
                if (!queue.TryEnqueueTracked(new(id, default, 0, null, null), out var receipt, out _))
                    throw new Exception("close rejected");
                expected.Add(null);
                accepted.Add(receipt);
            }
            Close(202);
            Add(Pose(105));
            Close(101);
            Check(!bridge.TrySendPosition(101, 1, Pose(106), out var rejected) && !rejected.Result,
                "same peer fenced after close");
            Check(accepted.All(t => !t.IsCompleted), "reliable, tracked, edge and other-peer close barriers");
            release.Set();
            queue.WhenDrained().WaitAsync(timeout).GetAwaiter().GetResult();
            Check(seen.Select(x => x.Packet).SequenceEqual(expected) && seen[^1].ClosePeer && seen[^1].Peer == 101 &&
                seen[^3].ClosePeer && seen[^3].Peer == 202, "exact FIFO payloads and close order");
            Check(accepted.All(t => t.IsCompletedSuccessfully && t.Result) && flight.Result,
                "all retained receipts succeeded, including in-flight");
            var complete = typeof(NetNode).GetMethod("CompleteSteamPosition", Any)!.CreateDelegate<Func<Task<bool>, long, Task>>(node);
            long writes = node.PositionWrites;
            long Failed() => (long)typeof(NetNode).GetField("_failedPositionWrite", Any)!.GetValue(node)!;
            complete(old, 2).WaitAsync(timeout).GetAwaiter().GetResult();
            Check(Failed() == 0 && node.PositionWrites == writes + (latest ? 0 : 1), "no retry or false write for supersession");
            complete(Task.FromResult(false), 3).GetAwaiter().GetResult();
            Check(Failed() == 3, "real failure still requests retry");
        }
        finally { release.Set(); }
    }

    static void Pressure()
    {
        var bridge = Bare<Native>();
        using var parked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var queue = new SteamOutboundQueue(_ => { parked.Set(); release.Wait(timeout); }, Console.WriteLine);
        Set(bridge, "_outbound", queue);
        var flight = Offer(bridge, Pose(1));
        if (!parked.Wait(timeout)) throw new TimeoutException("no pressure writer");
        try
        {
            var last = Pose(2);
            int bytes = 4 * 1024 * 1024 - last.Length;
            for (int i = 0; i < 383; i++)
            {
                int n = bytes / (383 - i);
                if (!bridge.TrySend(101, U, 1, new byte[n], out _)) throw new Exception("fill refused");
                bytes -= n;
            }
            var old = Offer(bridge, last);
            Check(!bridge.TrySendPosition(101, 1, Pose(300), out var tooBig) && !tooBig.Result && !old.IsCompleted,
                "byte delta overflow preserves old pose");
            bool replaced = bridge.TrySendPosition(101, 1, Pose(4), out var next);
            Check(replaced == latest && (latest ? Superseded(old) : !old.IsCompleted), "equal size at 384 slots / 4 MiB");
            queue.SealWrites();
            Check(!bridge.TrySendPosition(101, 1, Pose(5), out _), "seal prevents replacement");
            queue.Cancel();
            var retained = latest ? next : old;
            Check(retained.IsCompletedSuccessfully && !retained.Result && !Superseded(retained), "cancel is a failure");
        }
        finally { release.Set(); queue.WhenDrained().WaitAsync(timeout).GetAwaiter().GetResult(); }
        Check(!flight.Result && !Superseded(flight), "cancelled in-flight receipt");
    }

    // Every offered pose spends a sequence. Read back what the parked writer sent the way
    // the peer does, so LINK lost can be reconciled with this seat's own counters.
    static void Reconcile()
    {
        var bridge = Bare<Native>();
        using var parked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var peer = new TwinCells.Presence.PositionHistory();
        int sent = 0;
        var queue = new SteamOutboundQueue(item => {
            if (sent++ == 0) { parked.Set(); if (!release.Wait(timeout)) throw new TimeoutException(); }
            long seq = long.Parse(Encoding.UTF8.GetString(item.Packet!).Split('|')[5]);
            peer.Add(seq * Stopwatch.Frequency / 30, seq, 2, 0, seq);
        }, Console.WriteLine) { Measured = true };
        Set(bridge, "_outbound", queue);
        try
        {
            Offer(bridge, Pose(1));
            if (!parked.Wait(timeout)) throw new TimeoutException("no reconcile writer");
            for (int seq = 2; seq <= 20; seq++) Offer(bridge, Pose(seq));
        }
        finally { release.Set(); queue.WhenDrained().WaitAsync(timeout).GetAwaiter().GetResult(); }
        Check(sent == (latest ? 2 : 20) && peer.LatestSampleTime != 0, "peer reads only the poses that left");
    }

    static readonly object monitor = typeof(ModEntry).GetField("s_steamCallbackPumpLock", Any)!.GetValue(null)!;
    static int outside, polls, sends, reads;
    static uint size;
    static bool Available(ref uint __0, ref bool __result)
    {
        if (!Monitor.IsEntered(monitor)) outside++;
        polls++;
        __0 = size;
        __result = size > 0;
        return false;
    }
    static bool Read(byte[] __0, ref uint __2, ref CSteamID __3, ref bool __result)
    {
        if (!Monitor.IsEntered(monitor)) outside++;
        reads++;
        __0[0] = 65;
        __2 = 1;
        __3 = new CSteamID(101);
        __result = __0.Length >= size;
        return false;
    }
    static bool Send(ref bool __result)
    {
        if (!Monitor.IsEntered(monitor)) outside++;
        sends++;
        __result = true;
        return false;
    }
    static long PollCount() =>
        ((long[])typeof(PerfCounters.Histogram).GetField("_bins", Any)!.GetValue(SteamTelemetry.Poll)!).Sum(x => x >> 32);
    static void Helpers()
    {
        var hooks = new Harmony("TwinCells.Offline.SteamPose");
        var owner = typeof(Native).GetField("s_sdkOwner", Any)!;
        var native = Bare<Native>();
        Set(native, "_receiveBuffer", new byte[65536]);
        Set(native, "_warnings", new ConcurrentQueue<string>());
        Set(native, "_role", NetRole.Client);
        Set(native, "_hostSteamId", 101UL);
        var write = typeof(Native).GetMethod("WritePacketOrClose", Any)!.CreateDelegate<Action<SteamWrite>>(native);
        var item = new SteamWrite(101, U, 1, Pose(1), null);
        void Stub(string name, string prefix) => hooks.Patch(typeof(SteamNetworking).GetMethod(name, Any)!,
            prefix: new HarmonyMethod(typeof(SteamPoseProbe), prefix));
        try
        {
            Stub("IsP2PPacketAvailable", nameof(Available));
            Stub("ReadP2PPacket", nameof(Read));
            Stub("SendP2PPacket", nameof(Send));
            owner.SetValue(null, native);
            for (int i = 0; i < 2048; i++) { native.TryReadPacket(out _); write(item); }
            const int n = 8192;
            polls = sends = 0;
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < n; i++) native.TryReadPacket(out _);
            long poll = GC.GetAllocatedBytesForCurrentThread() - start;
            start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < n; i++) write(item);
            long send = GC.GetAllocatedBytesForCurrentThread() - start;
            Check(polls == n * 2 && poll == 0, $"two-channel empty polls {poll} B / {n}");
            Check(sends == n && send == 0, $"existing-peer sends {send} B / {n}");
            void Contend(PerfCounters.Counter busy, Action action)
            {
                var value = typeof(PerfCounters.Counter).GetField("_value", Any)!;
                long baseline = (long)value.GetValue(busy)!;
                Task t;
                lock (monitor)
                {
                    t = Task.Run(action);
                    if (!SpinWait.SpinUntil(() => (long)value.GetValue(busy)! > baseline, timeout))
                        throw new TimeoutException("no SDK contender");
                }
                t.WaitAsync(timeout).GetAwaiter().GetResult();
            }
            Contend(SteamTelemetry.PollBusy, () => native.TryReadPacket(out _));
            Contend(SteamTelemetry.SendBusy, () => write(item));
            size = 1;
            long before = PollCount();
            Check(native.TryReadPacket(out var a) && a.Payload == "A" && PollCount() == before + 1,
                "availability and read share one monitor entry");
            size = 65537;
            Check(native.TryReadPacket(out var b) && b.Channel != a.Channel && b.Payload == "A" &&
                PollCount() == before + 2, "channel rotation and receive buffer growth");
            owner.SetValue(null, null);
            Check(!native.TryReadPacket(out _) && reads == 2 && outside == 0, "SDK ownership and monitor");
        }
        finally { owner.SetValue(null, null); hooks.UnpatchSelf(); }
    }

    public static int Run(NetNode host, NetNode client)
    {
        Console.WriteLine($"TC_STEAM_POSE_LATEST_WINS={(latest ? "on" : "off")}");
        QueueCase(Bare<Native>(), host);
        QueueCase(Bare<Worker>(), client);
        Pressure();
        Reconcile();
        Helpers();
        var rows = new List<string>();
        PerfCounters.TryFlush(rows.Add, "Host", Stopwatch.GetTimestamp());
        var steam = rows.Single(x => x.Contains(" g=STEAM "));
        Console.WriteLine(steam);
        int skipped = latest ? 18 : 0;
        Check(steam.Contains($" superseded={(latest ? 2 + skipped : 0)} ") && steam.Contains(" fifoAgeMsP95=") &&
            steam.Contains(" poseFailed=2 "), "STEAM counters");
        var link = rows.Single(x => x.Contains(" g=LINK "));
        Console.WriteLine(link);
        Check(link.Contains($" poses={20 - skipped} lost={skipped} ") && link.Contains(" txRefused=0 "),
            "each replaced pose is one lost sequence at the peer and no refusal here");
        Check(steam.Contains(" pollWaitMsP95=") && !steam.Contains(" pollWaitMsMax=0 ") &&
            steam.Contains(" sendWaitMsP95=") && !steam.Contains(" sendWaitMsMax=0 "), "contended waits by site");
        Console.WriteLine($"B49 pass={checks-failures} fail={failures} total={checks}");
        return failures;
    }
}
'@
$file = Join-Path ([IO.Path]::GetTempPath()) "tc-steam-pose-$PID.cs"
try {
    [IO.File]::WriteAllText($file, $source)
    $cases = & "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -Sources $file -References $refs
    $failed = $cases.GetType('SteamPoseProbe', $true)::Run((New-TestServer), (New-Client $true))
} finally {
    Remove-Item -LiteralPath $file -ErrorAction SilentlyContinue
}

$probe = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/SteamWriterProbe.cs') -References (Join-Path $RefDir '0Harmony.dll')
$server = New-TestServer
$peer = New-TestPeer 101 2
$probe.GetType('SteamWriterProbe', $true)::Run($server, $peer)
if ($null -eq $env:TC_STEAM_POSE_LATEST_WINS) {
    # The switch is read once per process. Cover pose replacement in a second one.
    $env:TC_STEAM_POSE_LATEST_WINS = '1'
    try {
        & "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir
        if ($LASTEXITCODE) { $failed++ }
    } finally { $env:TC_STEAM_POSE_LATEST_WINS = $null }
}
if ($failed) { throw "$failed B49 checks failed" }
