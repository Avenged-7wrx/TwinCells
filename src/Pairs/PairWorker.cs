using System.Collections.Concurrent;

namespace TwinCells.Pairs;

// One bounded mailbox per admitted transport, after the framed receive inbox applies a record.
// Neither a render tick nor a transport callback waits for disk, hashing or another peer.
internal sealed class PairWorker
{
    internal const int Capacity = 48;
    private readonly BlockingCollection<Action<PairExchange>> work = new(Capacity);
    private volatile bool stopping;
    private PairExchange? current;
    internal Task Finished { get; }
    internal PairExchange? Current => Volatile.Read(ref current);
    internal int PeakDepth { get; private set; }

    internal PairWorker(Func<PairExchange> open, Action<Exception> failed)
    {
        Finished = Task.Run(() =>
        {
            try
            {
                if (stopping) return;
                using var exchange = open();
                Volatile.Write(ref current, exchange);
                exchange.Post = callback => Post(_ => callback());
                exchange.Start();
                foreach (var action in work.GetConsumingEnumerable())
                {
                    if (stopping) break;
                    PeakDepth = Math.Max(PeakDepth, work.Count + 1);
                    action(exchange);
                }
            }
            catch (Exception ex) { if (!stopping) { Current?.Fail(ex.Message); failed(ex); } }
            finally { stopping = true; work.CompleteAdding(); }
        });
    }

    internal bool Post(Action<PairExchange> action)
    {
        try { return !stopping && work.TryAdd(action); }
        catch (InvalidOperationException) { return false; }
    }

    internal void Stop()
    {
        stopping = true;
        Current?.CloseBoundary();
        work.CompleteAdding();
    }
}

// The first reason a pair link stopped. A stopped worker makes every later line and command fail as well; those repeat
// the same failure, so only the first one is logged and shown to the player, and the lobby keeps the original reason.
internal sealed class PairProblem
{
    private string? reason;
    internal string? Reason => Volatile.Read(ref reason);
    internal bool Raise(string why) => Interlocked.CompareExchange(ref reason, why, null) == null;
    internal void Clear() => Volatile.Write(ref reason, null);
}
