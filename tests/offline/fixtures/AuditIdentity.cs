using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using dc.en;
using dc.pr;

public static partial class PairNativeFixture
{
    public static void RunIdentityCase(string name, string directory)
    {
        root = Path.Combine(directory, "save-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Install();
        typeof(PairNativeFixture).GetMethod("Audit" + name, All).Invoke(null, null);
        Console.WriteLine("PASS instance identity " + name);
    }

    // Run transport field initializers, without opening a socket or starting a transport.
    static void IsolateNodes()
    {
        Stub(typeof(NetNode), "StartClient", nameof(Skip));
        Stub(typeof(NetNode), "StartHost", nameof(Skip));
    }

    static NetNode Node(bool host)
    {
        var ep = new IPEndPoint(IPAddress.Loopback, 0);
        var net = host ? NetNode.CreateHost(Serilog.Log.Logger, ep) : NetNode.CreateClient(Serilog.Log.Logger, ep);
        typeof(NetNode).GetField("_useSteamTransport", All).SetValue(net,true);
        typeof(NetNode).GetField("_cts", All).SetValue(net,new System.Threading.CancellationTokenSource());
        LobbySession.NetRef = net;
        return net;
    }

    static long Measure(string name, Action action, int count = 50000)
    {
        for (int i = 0; i < 3000; ++i) action();
        var times = new double[9];
        long bytes = 0;
        for (int trial = 0; trial < times.Length; ++trial)
        {
            long alloc = GC.GetAllocatedBytesForCurrentThread(), t = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; ++i) action();
            times[trial] = Stopwatch.GetElapsedTime(t).TotalNanoseconds / count;
            bytes += GC.GetAllocatedBytesForCurrentThread() - alloc;
        }
        Array.Sort(times);
        Console.WriteLine(FormattableString.Invariant($"COST {name} median={times[4]:F2} ns/op allocated={(double)bytes/(times.Length*count):F2} B/op n={count} trials={times.Length}"));
        return bytes;
    }

    static readonly List<long> exitSends = new();
    static int transitions;
    static dc.Entity exitTarget;
    public static bool ExitSent(long __0) { exitSends.Add(__0); return false; }
    public static bool FindExit(ref dc.Entity __result) { __result = exitTarget; return false; }
    public static bool CrossExit(dc.Entity __0) { if (__0 == exitTarget) transitions++; return false; }

    static void AuditC1()
    {
        IsolateNodes();
        var type = typeof(LevelExitSync);
        var sync = Blank<LevelExitSync>();
        type.GetField("_log", All).SetValue(sync, Serilog.Log.Logger);
        var begin = type.GetMethod("TryBeginCoordinatedTransition", All);
        var lease = typeof(CoopSyncFixes).GetMethod("WaitForJoiningPlayers", All);
        Stub(typeof(NetNode), "SendExitTransitionCommit", nameof(ExitSent));
        Stub(type, "FindExitTargetByCoordinates", nameof(FindExit));
        Stub(type, "TriggerExitTransition", nameof(CrossExit));
        Properties(typeof(dc.Entity), "cx cy");
        Hooks.Patch(begin, prefix: new HarmonyMethod(lease));
        var game = Player(1);
        exitTarget = LinkWorld(game);
        var level = game.curLevel;
        var consume = type.GetMethod("ConsumeExitTransitionCommits", All)
            .CreateDelegate<Action<NetNode,Hero,Level>>(sync);
        var host = Node(true);
        for (int i = 0; i < 3; i++)
            Check((bool)begin.Invoke(sync, new object[]{host,exitTarget,game.hero}), "host commits an exit");
        Console.WriteLine($"OBS host alive={host.IsAlive} role={host.IsHost} sends={string.Join(",",exitSends)}");
        Check(exitSends.SequenceEqual(new long[]{1,2,3}), "first host emits sequences 1..3");

        var client = Node(false);
        void Packet(long seq, string from = "PrisonCourtyard")
        {
            if (!client.HandleLine($"EXITCOMMIT|{seq}|1|2|{from}|", 1, out _))
                throw new Exception("EXITCOMMIT parser rejected fixture packet");
            consume(client,game.hero,level);
        }
        Measure("exit-empty-frame", () => consume(client,game.hero,level));
        Packet(1); Packet(1); Packet(4,"Castle"); Packet(2);
        Console.WriteLine($"OBS role swap transitions={transitions} expected=2");
        var afterSwap=transitions;
        Packet(20);
        Measure("exit-duplicate-packet",()=>{
            client.HandleLine("EXITCOMMIT|20|1|2|PrisonCourtyard|",1,out _);
            consume(client,game.hero,level);
        },10000);
        Check(transitions==afterSwap+1,"same connection suppresses every replay");
        Check(afterSwap == 2, "role swap accepts first commit once, rejects duplicate and foreign biome");
        client = Node(false);
        Packet(1); Packet(1);
        Check(transitions == afterSwap+2, "new host connection accepts seq 1 once again");
        host = Node(true);
        begin.Invoke(sync, new object[]{host,exitTarget,game.hero});
        Check(exitSends.Last() == 1, "new host session starts numbering at 1");
    }
}
