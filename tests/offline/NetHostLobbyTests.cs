using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;

namespace TwinCells.Tests.Offline;

// The transport constructors open sockets. Run only the shipped classifiers in a private load context.
public static class NetHostLobbyTests
{
    private sealed class Routing(TestContext context) : AssemblyLoadContext(isCollectible: true), IDisposable
    {
        private readonly string refs = context.Need("RefDir");
        private Type? node;
        protected override Assembly? Load(AssemblyName name)
        {
            string path = Path.Combine(refs, name.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
        public string Read(string method, string line)
        {
            node ??= LoadFromAssemblyPath(Path.Combine(context.Need("Build"), "mod", "TwinCells", "TwinCells.dll"))
                .GetType("NetNode", true)!;
            return node.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [line])!.ToString()!;
        }
        public void Dispose() => Unload();
    }

    public static void TestHealthAndPoseRouting(TestContext context)
    {
        using var route = new Routing(context);
        foreach (var id in new[] { 1, 2 })
        {
            string pose = $"{id}|10|20|1|ClockTower\n";
            TestContext.Equal("k_EP2PSendUnreliable", route.Read("ResolveSteamSendType", pose), "Steam pose");
            TestContext.Equal("True", route.Read("IsDroppableTcpRealtimeLine", pose), "TCP pose");
            foreach (int life in new[] { 20, 90 })
            {
                string hp = $"HP|{id}|{life}|100|0|0|0\n";
                TestContext.Equal("False", route.Read("IsDroppableTcpRealtimeLine", hp), "TCP health");
                TestContext.Equal("k_EP2PSendReliable", route.Read("ResolveSteamSendType", hp), $"NET-06 HP seat {id}");
                TestContext.Equal("False", route.Read("IsRealtimeSteamLine", hp), "Steam health");
            }
        }
    }

    public static void TestPairLobbyControlBoundaries(TestContext context)
    {
        using var route = new Routing(context);
        foreach (var tag in new[] { "CPCOL10", "CCMB10", "HP", "MOBREG", "LOOT_READY", "CGDATA", "LSEED" })
            TestContext.Equal("False", route.Read("PairLobbyControl", tag + "|x\n"), "world closed " + tag);
        foreach (var tag in new[] { "READY", "COPTS", "COPTACK", "CPCOL1", "CCMB1" })
            TestContext.Equal("True", route.Read("PairLobbyControl", tag + "|x\n"), "NET-05 lobby " + tag);
    }
}
