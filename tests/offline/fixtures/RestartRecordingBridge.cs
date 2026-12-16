using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Reflection;
using System.Text;

// Records the actual bridge destination and bytes without creating a Steam process or socket.
public class RestartRecordingBridge : DispatchProxy
{
    private readonly ConcurrentQueue<string> _lines = new();
    private readonly ConcurrentQueue<string> _delivered = new();
    private readonly ConcurrentQueue<ulong> _closed = new();
    private int _droppedIds;
    private int _droppedBaselines;
    private int _droppedPrefix;

    public string? LastPosition { get; private set; }
    public string[] Lines => _lines.ToArray();
    public string[] Delivered => _delivered.ToArray();
    public ulong? DropPrefixAccount { get; set; }
    public string? DropFirstPrefix { get; set; }
    public int DroppedPrefix => Volatile.Read(ref _droppedPrefix);
    public ulong[] Closed => _closed.ToArray();
    public bool DropFirstId { get; set; }
    public int DroppedIds => Volatile.Read(ref _droppedIds);
    public bool DropFirstBaseline { get; set; }
    public int DroppedBaselines => Volatile.Read(ref _droppedBaselines);
    protected override object? Invoke(MethodInfo? method, object?[]? arguments)
    {
        if (method?.Name == "TrySendPosition" && arguments != null)
        {
            LastPosition = Encoding.UTF8.GetString((byte[])arguments[2]!).TrimEnd();
            arguments[3] = System.Threading.Tasks.Task.FromResult(true);
            return true;
        }
        if (method?.Name == "SendTrackedAsync" && arguments != null)
        {
            object?[] send = [arguments[0], arguments[1], arguments[2], arguments[3], null];
            return System.Threading.Tasks.Task.FromResult((bool)Invoke(method.DeclaringType!.GetMethod("TrySend"), send)!);
        }
        if (method?.Name == "get_LocalSteamId") return 999UL;
        if (method?.Name == "ClosePeerAsync" && arguments != null)
        {
            _closed.Enqueue((ulong)arguments[0]!);
            return System.Threading.Tasks.Task.FromResult(true);
        }
        if (method?.Name == "TryClosePeer" && arguments != null)
        {
            _closed.Enqueue((ulong)arguments[0]!);
            return true;
        }
        if (method?.Name != "TrySend" || arguments == null)
            throw new InvalidOperationException($"unexpected bridge call {method?.Name}");
        var line = Encoding.UTF8.GetString((byte[])arguments[3]!).TrimEnd();
        _lines.Enqueue($"{arguments[0]} {line}");
        if ((!DropPrefixAccount.HasValue || DropPrefixAccount == (ulong)arguments[0]!) &&
            DropFirstPrefix is { Length: > 0 } prefix && line.StartsWith(prefix, StringComparison.Ordinal) &&
            Interlocked.CompareExchange(ref _droppedPrefix, 1, 0) == 0)
        {
            arguments[4] = "";
            return true; // transport accepted the write; the receiving side misses the packet.
        }
        if (DropFirstId && line.StartsWith("ID|", StringComparison.Ordinal) &&
            Interlocked.CompareExchange(ref _droppedIds, 1, 0) == 0)
        {
            arguments[4] = "";
            return true; // transport accepted the write; the receiving side misses the packet.
        }
        if (DropFirstBaseline && line.StartsWith("RESTART|baseline|", StringComparison.Ordinal) &&
            Interlocked.CompareExchange(ref _droppedBaselines, 1, 0) == 0)
        {
            arguments[4] = "";
            return true; // transport accepted the write; the receiving side misses the packet.
        }
        _delivered.Enqueue($"{arguments[0]} {line}");
        arguments[4] = "";
        return true;
    }
}
