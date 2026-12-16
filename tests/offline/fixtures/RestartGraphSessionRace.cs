using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

public static class RestartGraphSessionRace
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    // Wait until the old reader has passed its entry check and is blocked on the cache
    // monitor. Running reset on the monitor owner makes that interleaving deterministic.
    public static void CrossReset(object oldNode, object graphLock, Action replace, string adapter, string? line = null)
    {
        var started = new ManualResetEventSlim();
        Exception? error = null;
        var reader = new Thread(() =>
        {
            try
            {
                started.Set();
                if (line == null) Receive(oldNode, adapter, 50);
                else ReceiveLine(oldNode, adapter, line);
            }
            catch (Exception ex) { error = ex; }
        }) { IsBackground = true };
        lock (graphLock)
        {
            reader.Start();
            if (!started.Wait(5000) || !SpinWait.SpinUntil(
                () => (reader.ThreadState & ThreadState.WaitSleepJoin) != 0, 5000))
                throw new InvalidOperationException("old reader did not block inside ingress");
            replace();
        }
        if (!reader.Join(5000)) throw new TimeoutException("old reader did not finish");
        if (error != null) throw new InvalidOperationException("old ingress failed", error);
        started.Dispose();
    }

    public static void Receive(object node, string adapter, int seq)
    {
        var line = "LGRAPH|{\"LevelId\":\"PrisonStart\",\"Seq\":" + seq +
            ",\"Nodes\":[{\"Uid\":\"root\",\"RType\":\"start\"}]}";
        ReceiveLine(node, adapter, line);
    }

    private static void ReceiveLine(object node, string adapter, string line)
    {
        var type = node.GetType();
        if (adapter == "parent-common")
        {
            var handled = type.GetMethod("TryHandleFastPathLine", Instance)!.Invoke(node, new object?[] { line, 1 });
            if (!Equals(handled, true)) throw new InvalidOperationException("common reader declined graph");
            return;
        }
        using var deadline = new CancellationTokenSource(5000);
        if (adapter == "steam")
        {
            var task = (Task)type.GetMethod("ProcessIncomingSteamPayloadAsync", Instance)!
                .Invoke(node, new object?[] { line, 1, null, deadline.Token })!;
            task.GetAwaiter().GetResult();
        }
        else
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(line + "\n"));
            var reader = type.GetMethod("ReadIncomingLinesLoop", Instance)!;
            ((Task)reader.Invoke(node, new object?[] { stream, 1, null, deadline.Token })!).GetAwaiter().GetResult();
            var inbox = type.GetProperty("ClientReceive", Instance)!.GetValue(node)!;
            if ((int)inbox.GetType().GetProperty("Count", Instance)!.GetValue(inbox)! != 0)
                throw new InvalidOperationException("graph reached game queue");
        }
    }
}
