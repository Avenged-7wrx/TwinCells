using System;
using System.Collections.Concurrent;
using System.IO;
using System.Diagnostics;
using System.Reflection;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Uninitialized allocation bypasses NetworkStream's socket constructor. No socket or network API is used.
public sealed class TcpFixtureStream : NetworkStream
{
    private TcpFixtureStream() : base(null!) { }
    public static TcpFixtureStream Create() =>
        (TcpFixtureStream)RuntimeHelpers.GetUninitializedObject(typeof(TcpFixtureStream));

    public bool Fail;
    public int DelayMs;
    public int Writes;
    public int Closed;
    public int WriterThread;
    public string? LastLine;
    public ConcurrentQueue<string>? Lines;
    public TaskCompletionSource? Park;
    public string? ParkLine;

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        WriterThread = Environment.CurrentManagedThreadId;
        Interlocked.Increment(ref Writes);
        LastLine = Encoding.UTF8.GetString(buffer.Span).TrimEnd();
        Lines?.Enqueue(LastLine);
        if (DelayMs > 0) Thread.Sleep(DelayMs);
        if (Fail) return ValueTask.FromException(new IOException("injected TCP write failure"));
        return new ValueTask(Park != null && (ParkLine == null || LastLine == ParkLine) ? Park.Task : Task.CompletedTask);
    }

    public double MeasureReliableSends(MethodInfo send, object node, object peer)
    {
        DelayMs = 80;
        double maximum = 0;
        try
        {
            for (int sample = 0; sample < 5; sample++)
            {
                var start = Stopwatch.GetTimestamp();
                var completion = (Task)send.Invoke(node, new[] { peer, "MOBDIE|timing" })!;
                maximum = Math.Max(maximum, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                completion.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            }
            return maximum;
        }
        finally { DelayMs = 0; }
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected override void Dispose(bool disposing)
    {
        Interlocked.Increment(ref Closed);
        Park?.TrySetResult();
    }
}
