using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading.Tasks;

// Receive-path cost of the periodic PDOWN and ATK lines on one managed thread: transport framing
// (DispatchReceivedLine), the main-thread drain (RunOneReceive -> HandleLine) and, for an active
// consumer, the decoded-queue snapshot. Bound to the built DLL by reflection only, so the same
// source measures a control and a candidate build.
public static class CinematicBacklogCost
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // node.TryConsume<name>(out var list) ? release(list) and return its count : 0
    private static Func<object, int> Consumer(Type node, string name)
    {
        var method = node.GetMethod(name, Any) ?? throw new MissingMethodException(node.FullName, name);
        var listType = method.GetParameters()[0].ParameterType.GetElementType()!;
        var release = node.GetMethod("ReleaseConsumedList", Any)!.MakeGenericMethod(listType.GetGenericArguments()[0]);
        var target = Expression.Parameter(typeof(object), "node");
        var list = Expression.Variable(listType, "list");
        var count = Expression.Variable(typeof(int), "count");
        var body = Expression.Block(typeof(int), new[] { list, count },
            Expression.IfThen(
                Expression.Call(Expression.Convert(target, node), method, list),
                Expression.Block(
                    Expression.Assign(count, Expression.Property(list, "Count")),
                    Expression.Call(release, list))),
            count);
        return Expression.Lambda<Func<object, int>>(body, target).Compile();
    }

    // mode: ordinary = the consumer takes its snapshot after every line (the game frame outside a cinematic);
    // stalled = no consumer while the line is timed (a cinematic); the backlog is taken untimed every window lines.
    public static string Measure(object node, string kind, string mode, string[] lines, int batches, int batchSize, int window)
    {
        var type = node.GetType();
        var dispatch = (Func<string, long, int?, object?, ValueTask>)type.GetMethod("DispatchReceivedLine", Any)!
            .CreateDelegate(typeof(Func<string, long, int?, object?, ValueTask>), node);
        var drain = (Func<bool, string?>)type.GetMethod("RunOneReceive", Any)!.CreateDelegate(typeof(Func<bool, string?>), node);
        var consume = Consumer(type, kind == "atk" ? "TryConsumeRemoteAttacks" : "TryConsumePlayerDownStates");
        bool ordinary = mode == "ordinary";
        int next = 0, sinceTake = 0;
        long consumed = 0;

        long RunBatch(out long bytes)
        {
            long elapsed = 0;
            bytes = 0;
            for (int i = 0; i < batchSize; i++)
            {
                var line = lines[next];
                next = (next + 1) % lines.Length;
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                dispatch(line, start, 1, null).GetAwaiter().GetResult();
                int applied = 0;
                while (drain(false) != null) applied++;
                if (ordinary) consumed += consume(node);
                elapsed += Stopwatch.GetTimestamp() - start;
                bytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
                if (applied != 1) throw new InvalidOperationException($"line was applied {applied} times: {line}");
                if (!ordinary && ++sinceTake >= window)
                {
                    consumed += consume(node);
                    sinceTake = 0;
                }
            }
            return elapsed;
        }

        RunBatch(out _); // JIT and pool warm-up
        consumed = 0;
        var nanos = new double[batches];
        long totalBytes = 0;
        for (int b = 0; b < batches; b++)
        {
            nanos[b] = RunBatch(out long bytes) * 1e9 / Stopwatch.Frequency / batchSize;
            totalBytes += bytes;
        }
        consumed += consume(node);
        Array.Sort(nanos);
        double median = batches % 2 == 1 ? nanos[batches / 2] : (nanos[batches / 2 - 1] + nanos[batches / 2]) / 2;
        long ops = (long)batches * batchSize;
        return string.Format(CultureInfo.InvariantCulture,
            "COST kind={0} mode={1} ops={2} batches={3} median_ns={4:F1} min_ns={5:F1} max_ns={6:F1} bytes_per_op={7:F1} consumed={8}",
            kind, mode, ops, batches, median, nanos[0], nanos[batches - 1], (double)totalBytes / ops, consumed);
    }
}
