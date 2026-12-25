using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Serilog.Core;
using Serilog.Events;

public sealed class ReceiveProbeSink : ILogEventSink
{
    public readonly ConcurrentQueue<string> Lines = new();
    public bool Stop; // an audit logger passes this on to the caller, which ends there
    public void Emit(LogEvent line)
    {
        Lines.Enqueue(line.RenderMessage(CultureInfo.InvariantCulture));
        if (Stop) throw new OperationCanceledException();
    }

    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static int _gameThread;
    public static int Fast, MobFast, GameCalls, WrongThread;
    public static bool SlowGame;
    public static void Install(Type node)
    {
        var harmony = new Harmony("TwinCells.offline.receive-observer");
        foreach (var pair in new[] { ("TryHandleFastPathLine","OnFast"), ("TryHandleMobTrafficFastPath","OnMobFast"), ("HandleLine","OnGame") })
            harmony.Patch(node.GetMethod(pair.Item1, Instance)!, prefix:new HarmonyMethod(typeof(ReceiveProbeSink), pair.Item2));
    }
    public static void Reset()
    {
        _gameThread = Environment.CurrentManagedThreadId;
        Fast = MobFast = GameCalls = WrongThread = 0;
    }
    private static void OnFast() => Interlocked.Increment(ref Fast);
    private static void OnMobFast() => Interlocked.Increment(ref MobFast);
    private static void OnGame()
    {
        if (SlowGame) Thread.Sleep(5); // force precisely one callback per 1 ms frame
        Interlocked.Increment(ref GameCalls);
        if (Environment.CurrentManagedThreadId != _gameThread) Interlocked.Increment(ref WrongThread);
    }

    public static void Feed(object node, bool steam, string wire, object? peer, int id)
    {
        Task.Run(async () =>
        {
            if (Environment.CurrentManagedThreadId == _gameThread) throw new Exception("expected transport worker");
            var type = node.GetType();
            if (steam)
            {
                var reader = type.GetMethod("ProcessIncomingSteamPayloadAsync", Instance)!;
                await (Task)reader.Invoke(node, new object?[] { wire, id, peer, CancellationToken.None })!;
            }
            else
            {
                using var memory = new MemoryStream(Encoding.UTF8.GetBytes(wire));
                var reader = type.GetMethod("ReadIncomingLinesLoop", Instance)!;
                await (Task)reader.Invoke(node, new object?[] { memory, id, peer, CancellationToken.None })!;
            }
        }).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }
}
