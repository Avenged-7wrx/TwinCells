using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;

public static class SteamWriterProbe
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static long worstGameplayLock;
    private static int gameThread;
    [ThreadStatic] private static long entered;
    public static void Enter(object gate, ref bool acquired)
    {
        Monitor.Enter(gate, ref acquired);
        entered = Stopwatch.GetTimestamp();
    }
    public static void Exit(object gate)
    {
        long held = Stopwatch.GetTimestamp() - entered;
        Monitor.Exit(gate);
        if (Environment.CurrentManagedThreadId == gameThread)
            worstGameplayLock = Math.Max(worstGameplayLock, held);
    }
    public static IEnumerable<CodeInstruction> TimeLocks(IEnumerable<CodeInstruction> code)
    {
        foreach (var i in code)
        {
            if (i.opcode == OpCodes.Call && i.operand is MethodInfo m && m.DeclaringType == typeof(Monitor))
            {
                if (m.Name == "Enter" && m.GetParameters().Length == 2)
                    i.operand = typeof(SteamWriterProbe).GetMethod(nameof(Enter));
                if (m.Name == "Exit") i.operand = typeof(SteamWriterProbe).GetMethod(nameof(Exit));
            }
            yield return i;
        }
    }

    private sealed class PausingWriter() : StreamWriter(Stream.Null)
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public readonly ManualResetEventSlim Writing = new();
        public readonly ManualResetEventSlim StartDelay = new();
        public readonly ManualResetEventSlim Release = new();
        public int SlowFrameWrites;
        public volatile bool DelayPosition;
        public override void WriteLine(string? value)
        {
            using var json = JsonDocument.Parse(value!);
            var root = json.RootElement;
            var kind = root.GetProperty("Type").GetString()!;
            var line = kind == "send" ? Encoding.UTF8.GetString(root.GetProperty("Payload").GetBytesFromBase64()).Trim() : kind;
            if (line.StartsWith("GEN|stall", StringComparison.Ordinal))
            {
                Writing.Set();
                if (!StartDelay.Wait(4000)) throw new TimeoutException("game thread did not arrive");
                Thread.Sleep(80);
            }
            else if (line == "hold")
            {
                Writing.Set();
                if (!Release.Wait(4000)) throw new TimeoutException("full queue test timed out");
            }
            else if (DelayPosition && line.StartsWith("1|", StringComparison.Ordinal))
            {
                if (Environment.CurrentManagedThreadId == gameThread) SlowFrameWrites++;
                Thread.Sleep(80);
            }
            Lines.Enqueue(line);
        }
    }

    private static void Set(object target, string name, object value) =>
        target.GetType().GetField(name, Flags)!.SetValue(target, value);
    private static void WaitFor(Func<bool> test, string why)
    {
        if (!SpinWait.SpinUntil(test, 4000)) throw new Exception(why);
    }

    public static void Run(object server, object peer)
    {
        var node = server.GetType();
        var bridgeType = node.Assembly.GetType("DeadCellsMultiplayerMod.SteamP2PWorkerBridge", true)!;
        var queueType = node.Assembly.GetType("DeadCellsMultiplayerMod.SteamOutboundQueue");
        var bridge = RuntimeHelpers.GetUninitializedObject(bridgeType);
        using var writer = new PausingWriter();
        Set(bridge, "_commandWriter", writer);
        Set(bridge, "_commandSync", new object());
        Set(bridge, "_warnings", new ConcurrentQueue<string>());
        Set(server, "_steamBridge", bridge);
        Set(server, "ID", 1);
        Set(server, "MotionClock", (Func<long>)(() => 0L));
        var budget = node.GetField("_realtimePacketBudget", Flags)!;
        budget.SetValue(server, Activator.CreateInstance(budget.FieldType, Flags, null, new object[] { 96 * 1024, 16.0 }, null));
        ((IDictionary)node.GetField("_steamClients", Flags)!.GetValue(server)!)[2] = peer;

        var harmony = new Harmony("TwinCells.Offline.SteamCommandLock");
        var measured = queueType?.GetMethod("Admit", Flags) ?? queueType?.GetMethod("TryEnqueue", Flags)
            ?? bridgeType.GetMethod("TryWriteCommand", Flags)!;
        harmony.Patch(measured, transpiler: new HarmonyMethod(typeof(SteamWriterProbe), nameof(TimeLocks)));
        var tick = node.GetMethod("TickSend", Flags)!;
        var mob = node.GetMethod("SendMobWireLine", Flags)!;
        var send = node.GetMethod("SendLineToSteamClientSafe", Flags)!;
        void Position(int n) => tick.Invoke(server, new object[] { (double)n, 2.0, 1, "PrisonStart" });
        void Death(string line) => mob.Invoke(server, new object[] { line });
        void Replay(string line) => ((Task)send.Invoke(server, new object?[] { peer, line, null })!).GetAwaiter().GetResult();
        gameThread = Environment.CurrentManagedThreadId;
        Position(0);
        WaitFor(() => writer.Lines.Count == 1, "position warmup missing");
        Replay("GEN|warmup");
        WaitFor(() => writer.Lines.Count == 2, "replay warmup missing");
        Death("MOBDIE|warmup");
        WaitFor(() => writer.Lines.Count == 3, "reliable gameplay warmup missing");
        worstGameplayLock = 0;
        double worstTick = 0;
        double worstBehind = 0;
        double worstDeath = 0;
        var expected = new List<string>(writer.Lines);
        for (int i = 1; i <= 5; i++)
        {
            writer.Writing.Reset();
            writer.StartDelay.Reset();
            writer.DelayPosition = false;
            string marker = "GEN|stall" + i;
            var replay = Task.Run(() => Replay(marker));
            if (!writer.Writing.Wait(4000)) throw new Exception("replay did not reach command pipe");
            long start = Stopwatch.GetTimestamp();
            writer.StartDelay.Set();
            Position(2 * i - 1);
            worstBehind = Math.Max(worstBehind, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            string death = "MOBDIE|fixture-" + i;
            start = Stopwatch.GetTimestamp();
            Death(death);
            worstDeath = Math.Max(worstDeath, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            replay.GetAwaiter().GetResult();
            expected.Add(marker);
            expected.Add($"1|{2 * i - 1}|2|1|PrisonStart|{2 * i}|0|0|0|00|0");
            expected.Add(death);
            WaitFor(() => writer.Lines.Count == expected.Count, "first position not delivered");
            writer.DelayPosition = true;
            start = Stopwatch.GetTimestamp();
            Position(2 * i);
            worstTick = Math.Max(worstTick, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            expected.Add($"1|{2 * i}|2|1|PrisonStart|{2 * i + 1}|0|0|0|00|0");
            WaitFor(() => writer.Lines.Count == expected.Count, "slow position not delivered");
        }
        var ordered = expected.SequenceEqual(writer.Lines);
        var holdMs = 1000.0 * worstGameplayLock / Stopwatch.Frequency;
        Console.WriteLine(FormattableString.Invariant($"5 x 80 ms Steam writer pauses per case: gameplay command lock max={holdMs:F3} ms; TickSend behind replay max={worstBehind:F3} ms; TickSend own slow write max={worstTick:F3} ms; caller-thread slow writes={writer.SlowFrameWrites}; FIFO={ordered}"));
        Console.WriteLine(FormattableString.Invariant($"reliable SendMobWireLine behind replay max={worstDeath:F3} ms"));
        if (!ordered || writer.SlowFrameWrites != 0 || worstTick >= 70 || worstBehind >= 70 || worstDeath >= 70)
            throw new Exception("gameplay waited for command-pipe I/O or FIFO changed");

        // Park the consumer, saturate transient positions, then admit a reliable record and a
        // close. Check every accepted record is delivered in order after the consumer resumes.
        writer.DelayPosition = false;
        var trySend = bridgeType.GetMethod("TrySend", Flags)!;
        var mode = trySend.GetParameters()[1].ParameterType;
        bool Enqueue(string packet, string reliability) => (bool)trySend.Invoke(bridge, new object?[] {
            101UL, Enum.Parse(mode, reliability), 1, Encoding.UTF8.GetBytes(packet), null })!;
        // A full worker FIFO must reject a due producer write and admit the newest
        // sample after the queue drains. Observe the pipe receipt separately from admission.
        long count(string key) => (long)node.GetProperty(key, Flags)!.GetValue(server)!;
        var limit = node.GetField("LimitPositionOffers", BindingFlags.Static | BindingFlags.NonPublic)!;
        long now = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        long period = Stopwatch.Frequency / 30;
        Set(server, "MotionClock", (Func<long>)(() => now));
        limit.SetValue(null, true);
        writer.Writing.Reset();
        var pressure = Task.Run(() => Replay("hold"));
        if (!writer.Writing.Wait(4000)) throw new Exception("motion-pressure write did not park");
        expected.Add("hold");
        long admits = count("PositionAdmissions");
        WaitFor(() => count("PositionWrites") == admits, "prior position receipts did not complete");
        long replaced = count("PositionSupersessions");
        int fill = 0;
        try
        {
            while (fill < 4096 && Enqueue("motion-pressure" + fill, "k_EP2PSendUnreliable"))
                expected.Add("motion-pressure" + fill++);
            if (fill == 0 || fill >= 4096) throw new Exception("worker pressure did not fill the realtime lane");
            Position(810);
            now++;
            Position(811);
            if (count("PositionAdmissions") != admits || count("PositionWrites") != admits ||
                count("PositionSupersessions") != replaced + 1)
                throw new Exception("worker rejection lost the pending pose or counted a false write");
        }
        finally { writer.Release.Set(); }
        pressure.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
        WaitFor(() => writer.Lines.Count == expected.Count, "pressure records did not drain");
        now += period;
        Position(811);
        WaitFor(() => count("PositionWrites") == admits + 1, "worker pipe did not confirm newest retry");
        var latest = writer.Lines.Last();
        if (count("PositionAdmissions") != admits + 1 || !latest.StartsWith("1|811|2|1|PrisonStart|", StringComparison.Ordinal))
            throw new Exception("worker did not emit the newest pose with the real codec");
        expected.Add(latest);
        Console.WriteLine($"PASS position retry across {fill} realtime worker records, one supersession and one completed pipe write");
        limit.SetValue(null, false);

        writer.Release.Reset();
        writer.Writing.Reset();
        var heldReplay = Task.Run(() => Replay("hold"));
        if (!writer.Writing.Wait(4000)) throw new Exception("writer did not park");
        expected.Add("hold");
        int accepted = 0;
        try
        {
            while (accepted < 4096 && Enqueue("pos" + accepted, "k_EP2PSendUnreliable"))
                expected.Add("pos" + accepted++);
            if (accepted == 0 || accepted == 4096 || !Enqueue("reliable", "k_EP2PSendReliable"))
                throw new Exception("transient queue exceeded bound or exhausted reliable reserve");
            expected.Add("reliable");
            int reserve = 1;
            while (reserve < 4096 && Enqueue("control" + reserve, "k_EP2PSendReliable"))
                expected.Add("control" + reserve++);
            if (reserve == 4096) throw new Exception("reliable queue exceeded bound");
            if (!(bool)bridgeType.GetMethod("TryClosePeer", Flags)!.Invoke(bridge, new object[] { 101UL })!)
                throw new Exception("closePeer refused");
            expected.Add("closePeer");
        }
        finally { writer.Release.Set(); }
        heldReplay.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
        WaitFor(() => writer.Lines.Count == expected.Count, "accepted command lost");
        if (!expected.SequenceEqual(writer.Lines)) throw new Exception("mixed command order changed");
        Console.WriteLine($"PASS bounded FIFO: {accepted} transient records; reliable reserve filled; closePeer delivered last");

        // Mark a native send at its managed SDK boundary without allowing Steamworks to run.
        var sdk = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "Steamworks.NET")
            .GetType("Steamworks.SteamNetworking", true)!;
        harmony.Patch(sdk.GetMethod("SendP2PPacket")!, prefix: new HarmonyMethod(typeof(SteamWriterProbe), nameof(BlockSdkSend)));
        var native = node.Assembly.GetType("DeadCellsMultiplayerMod.SteamP2PInProcessBridge", true)!;
        var mod = node.Assembly.GetType("DeadCellsMultiplayerMod.ModEntry", true)!;
        var sdkLock = mod.GetField("s_steamCallbackPumpLock", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var writeType = node.Assembly.GetType("DeadCellsMultiplayerMod.SteamWrite", true)!;
        typeof(SteamWriterProbe).GetMethod(nameof(CheckNativeDisposal), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(writeType).Invoke(null, new object[] { native, queueType!, sdkLock });
    }

    static int sdkSends;
    public static bool BlockSdkSend(ref bool __result)
    {
        Interlocked.Increment(ref sdkSends);
        __result = true;
        return false;
    }

    static void CheckNativeDisposal<T>(Type bridgeType, Type queueType, object sdkLock)
    {
        var bridge = RuntimeHelpers.GetUninitializedObject(bridgeType);
        bridgeType.GetField("s_sdkOwner", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, bridge);
        using var writing = new ManualResetEventSlim();
        var dispatch = bridgeType.GetMethod("WritePacketOrClose", Flags)!.CreateDelegate<Action<T>>(bridge);
        Action<T> observeWrite = item => { writing.Set(); dispatch(item); };
        var warnings = new ConcurrentQueue<string>();
        var queue = Activator.CreateInstance(queueType, new object[] { observeWrite, (Action<string>)warnings.Enqueue })!;
        Set(bridge, "_outbound", queue);
        var send = bridgeType.GetMethod("TrySend", Flags)!;
        var reliable = Enum.Parse(send.GetParameters()[1].ParameterType, "k_EP2PSendReliable");
        var args = new object?[] { 101UL, reliable, 1, new byte[] { 1 }, null };
        var tracked = bridgeType.GetMethod("SendTrackedAsync", Flags);
        Task<bool>? receipt = null;
        var callback = Task.Run(() =>
        {
            lock (sdkLock)
            {
                if (tracked != null) receipt = (Task<bool>)tracked.Invoke(bridge, args[..4])!;
                else if (!(bool)send.Invoke(bridge, args)!) throw new Exception("in-process send refused");
                if (!writing.Wait(4000)) throw new Exception("in-process send did not reach writer");
                ((IDisposable)bridge).Dispose();
            }
        });
        callback.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        ((Task)queueType.GetMethod("WhenDrained")!.Invoke(queue, null)!).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        if (sdkSends != 0 || (bool)send.Invoke(bridge, args)!) throw new Exception("retired native bridge accepted or wrote stale data");
        if (receipt?.GetAwaiter().GetResult() == true) throw new Exception("skipped SDK write acknowledged as successful");
        if (warnings.Any(m => !m.Contains("disposed", StringComparison.OrdinalIgnoreCase)))
            throw new Exception(string.Join("; ", warnings));
        Console.WriteLine("PASS in-process SDK callback disposed in-flight writer; zero sends crossed SDK boundary");
    }
}
