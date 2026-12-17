using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using dc.cine;
using dc.level;
using dc.libs.heaps.slib;
using dc.pr;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using ModCore.Utilities;
using Rand = dc.libs.Rand;
using LevelInfo = Hashlink.Virtuals.virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_;

public static partial class CastleGraphFixture
{
    static int animationReads, dynamicArrays;
    static readonly List<string> requests = new();

    static bool SeedRequest(string __0) { requests.Add("seed " + __0); return false; }
    static bool GraphRequest(string __0) { requests.Add("graph " + __0); return false; }
    static int seedBudget, pairBudget, importBudget;
    static void InspectSeed(ref int __2, ref int __3)
    { seedBudget = __2; pairBudget = __3; __2 = __3 = 0; }
    static void InspectImport(ref int __1) { importBudget = __1; __1 = 0; }

    static void RunTransitionCases(NetNode client)
    {
        using var lifetime = new CancellationTokenSource();
        typeof(NetNode).GetField("_cts", All).SetValue(client, lifetime);
        Stub(typeof(NetNode), "RequestLevelSeed", nameof(SeedRequest));
        Stub(typeof(NetNode), "RequestLevelGraph", nameof(GraphRequest));
        Properties(typeof(dc.libs.Process), "destroyed parent");
        Properties(typeof(Game), "curLevel curCine");
        Properties(typeof(LevelTransition), "mainId map");

        var csf = typeof(CoopSyncFixes);
        var defer = csf.GetMethod("DeferNativeTransitionLoad", All).CreateDelegate<Func<Delegate, LevelTransition, bool>>();
        var tick = csf.GetMethod("TickNativeTransitionGates", All).CreateDelegate<Action>();
        var gates = (IList)csf.GetField("NativeTransitionGates", All).GetValue(null);
        var game = Blank<Game>();
        var cine = Blank<LevelTransition>();
        var previous = Blank<Level>();
        int loads = 0;
        Action<LevelTransition> original = c => {
            Check(c == cine && gates.Count == 0, "wrong or still queued callback");
            loads++;
        };
        bool Begin(string id)
        {
            gates.Clear(); requests.Clear(); queuedExit = null; loads = 0;
            Set(cine, "parent", game); Set(cine, "mainId", id.AsHaxeString());
            Set(cine, "destroyed", false); Set(cine, "map", null);
            Set(game, "curLevel", previous); Set(game, "curCine", cine);
            return defer(original, cine);
        }
        object Waiter()
        {
            Check(gates.Count == 1, "missing held transition");
            return gates[0].GetType().GetField("Pair", All).GetValue(gates[0]);
        }
        void DropWaiter()
        {
            gates.Clear(); queuedExit = null;
            typeof(NetNode).GetField("_restartPending", All).SetValue(client, 0);
            ModEntry._net = client;
        }

        Case("missing pair yields, requests once per second and resumes once on the embedded pair", () =>
        {
            Check(Begin("Slow"), "entered the native load before the host pair");
            long before = Environment.TickCount64;
            Check(defer(original, cine), "repeated callback escaped");
            for (int i = 0; i < 32; ++i) tick();
            var waiter = Waiter();
            Check(requests.Count == 2 && requests[0] == "seed Slow" && requests[1] == "graph Slow" && loads == 0,
                "missed or repeated first request");
            var due = waiter.GetType().GetField("NextRequest", All);
            Check((long)due.GetValue(waiter) - before is > 0 and <= 1000, "wrong retry interval");
            due.SetValue(waiter, 0L);
            tick();
            Check(requests.Count == 4 && requests[2] == "seed Slow" && requests[3] == "graph Slow", "retry");
            GameDataSync.ReceiveLevelGraph(client, "{\"LevelId\":\"Slow\",\"Seq\":77,\"GenerationSeed\":{\"Seq\":1,\"Seed\":13},\"Nodes\":[{\"Uid\":\"A\"}]}");
            tick(); tick();
            Check(loads == 1 && requests.Count == 4 && GameDataSync.HasPendingRemoteLevelGraph("Slow"),
                "resume count or pair removed before generator");
            Check(!defer(original, cine), "ready path queued instead of going inline");
            using var load = new GameDataSync.LevelGraphLoad("Slow");
            var rng = Blank<Rand>();
            Check(GameDataSync.TryWaitApplyRemoteLevelPair("Slow", rng, 0, 0) && rng.seed == 13, "resume lost seed");
        });
        foreach (bool staged in new[] { false, true })
            Case($"pair timeout staged={staged}, no unverified load and ordinary exit queued", () =>
            {
                string level = staged ? "OnlySeed" : "NoSeed";
                long start = Environment.TickCount64;
                Check(Begin(level), "missing pair entered native load");
                var waiter = Waiter();
                var deadline = waiter.GetType().GetField("Deadline", All);
                long initial = (long)deadline.GetValue(waiter);
                Check(initial >= start + 15000 && initial <= Environment.TickCount64 + 15000, "seed deadline");
                if (staged)
                {
                    long seedTick = Environment.TickCount64;
                    GameDataSync.ReceiveLevelSeed(client, level + "|101|23");
                    tick();
                    long until = (long)deadline.GetValue(waiter);
                    Check(until >= seedTick + 25000 && until <= Environment.TickCount64 + 25000, "graph deadline");
                    deadline.SetValue(waiter, until - 1234);
                    GameDataSync.ReceiveLevelSeed(client, level + "|102|24");
                    tick();
                    Check((long)deadline.GetValue(waiter) == until - 1234, "new staged seed extended the budget");
                }
                Check(queuedExit == null && loads == 0, "premature abort or native load");
                deadline.SetValue(waiter, Environment.TickCount64 - 1);
                tick(); tick();
                Check(queuedExit != null && loads == 0 && gates.Count == 0, "missing ordinary exit");
                queuedExit = null;
            });
        foreach (string cancel in new[] { "destroy", "disconnect", "restart", "supersede", "retarget" })
            Case("cancel held load on " + cancel, () =>
            {
                try
                {
                    Check(Begin("Cancel"), "not held");
                    if (cancel == "destroy") Set(cine, "destroyed", true);
                    if (cancel == "disconnect") ModEntry._net = null;
                    if (cancel == "restart") typeof(NetNode).GetField("_restartPending", All).SetValue(client, 1);
                    if (cancel == "supersede") Set(game, "curCine", Blank<LevelTransition>());
                    if (cancel == "retarget") Set(cine, "mainId", "Changed".AsHaxeString());
                    tick(); tick();
                    Check(gates.Count == 0 && loads == 0 && queuedExit == null, "stale transition executed");
                }
                finally { DropWaiter(); }
            });
        Case("Z door, first inline load and cached pair keep the immediate path", () =>
        {
            var graph = Make("Ready");
            NodeAt(graph, "A"); Pin(graph);
            Check(!Begin("Ready"), "cached pair deferred");
            Set(cine, "mainId", null); Set(cine, "map", Blank<LevelMap>());
            Check(!defer(original, cine), "map-only Z door deferred");
            Set(cine, "mainId", "Initial".AsHaxeString()); Set(cine, "map", null);
            Set(game, "curLevel", null);
            Check(!defer(original, cine) && gates.Count == 0 && requests.Count == 0, "first inline load deferred");
        });
        Case("first level after lobby grace polls by launch and preserves the deadline", () =>
        {
            var method = typeof(LobbySession).GetMethod("InitialLevelPairReady", All);
            Check(method != null, "no initial pair gate before native launch");
            var ready = method.CreateDelegate<Func<NetNode, string, long, long, bool>>();
            requests.Clear(); queuedExit = null;
            Check(!ready(client, "Initial", 7, 1000) && requests.Count == 2, "launch before pair");
            Check(!ready(client, "Initial", 7, 1999) && requests.Count == 2, "early retry");
            Check(!ready(client, "Initial", 8, 15999) && requests.Count == 4, "new launch kept old request");
            Check(!ready(client, "Initial", 8, 16000) && queuedExit == null, "old launch timeout");
            var graph = Make("Initial"); NodeAt(graph, "A"); Pin(graph);
            Check(ready(client, "Initial", 8, 16001), "initial graph not released");
            Check(!ready(client, "Missing", 9, 17000) && !ready(client, "Missing", 9, 32000) && queuedExit != null,
                "no exit after lobby seed timeout");
            queuedExit = null;
        });
        Case("no native pointer reads for an empty cinematic manager snapshot", () =>
        {
            var update = csf.GetMethod("CineVisualShouldUpdate", All).CreateDelegate<Func<AnimManager, bool>>();
            var complete = csf.GetMethod("CineVisualUpdateCompleted", All).CreateDelegate<Action<AnimManager>>();
            var manager = Blank<AnimManager>();
            animationReads = 0;
            Check(update(manager), "unowned animation skipped"); complete(manager);
            Check(animationReads == 0, "empty snapshot still crossed the native proxy");
            var snapshot = csf.GetField("CineVisualManagerSnapshot", All);
            var prior = snapshot.GetValue(null);
            try
            {
                snapshot.SetValue(null, new HashSet<IntPtr>{manager.HashlinkPointer});
                Check(!update(manager), "shadow forwarded on a foreign thread");
            }
            finally { snapshot.SetValue(null, prior); }
        });
        Case("graph import keeps fresh empty arrays and the authoritative non-empty children", () =>
        {
            var graph = Make("Sparse"); NodeAt(graph, "A"); NodeAt(graph, "B", "A");
            var target = Local(out _);
            dynamicArrays = 0;
            Check(Bind(graph, target, Blank<Rand>(), out var root, out var reason), reason);
            Check(dynamicArrays <= 4, $"rebuilt empty child arrays ({dynamicArrays} allocations)");
            EqualLayout(graph, target, root);
        });
        Case("native generator hooks never enter a timed network wait", () =>
        {
            var seed = typeof(GameDataSync).GetMethod("TryWaitApplyRemoteLevelPair", All);
            var import = typeof(GameDataSync).GetMethod("TryWaitGetRemoteLevelGraph", All);
            var seedProbe = typeof(CastleGraphFixture).GetMethod(nameof(InspectSeed), All);
            var importProbe = typeof(CastleGraphFixture).GetMethod(nameof(InspectImport), All);
            Hooks.Patch(seed, new HarmonyMethod(seedProbe));
            Hooks.Patch(import, new HarmonyMethod(importProbe));
            try
            {
                var mod = Blank<ModEntry>();
                typeof(ModEntry).GetField("_netRole", All).SetValue(mod, NetRole.Client);
                var info = Blank<LevelInfo>(); info.id = "HookCheck".AsHaxeString();
                var model = Make("HookCheck"); NodeAt(model, "A"); Pin(model);
                var target = Local(out var local); var rng = Blank<Rand>();
                Hook__LevelStruct.orig_get original = (_, _, _) => target;
                Hook_LevelGen.orig_generateGraph generate = (_, _, _, _) => {
                    typeof(ModEntry).GetMethod("Hook__LevelStruct_get", All).Invoke(mod, new object[] {original, null, info, rng});
                    return local;
                };
                var result = typeof(ModEntry).GetMethod("Hook_LevelGen_generateGraph", All)
                    .Invoke(mod, new object[] {generate, null, null, info, rng});
                Check(result != local && rng.seed == model.PostGraphRandSeed, "lost imported root or RNG");
                Check(seedBudget == 0 && pairBudget == 0 && importBudget == 0,
                    $"blocking budgets in generator {seedBudget}/{pairBudget}/{importBudget}");
            }
            finally { Hooks.Unpatch(seed, seedProbe); Hooks.Unpatch(import, importProbe); }
        });
        foreach (var delivery in new[] { "inline", "later", "seed mismatch", "graph mismatch", "RNG mismatch", "timeout", "restart" })
            Case("nested Challenge delivery " + delivery, () =>
            {
                var seed = typeof(GameDataSync).GetMethod("TryWaitApplyRemoteLevelPair", All);
                var import = typeof(GameDataSync).GetMethod("TryWaitGetRemoteLevelGraph", All);
                var seedProbe = typeof(CastleGraphFixture).GetMethod(nameof(InspectSeed), All);
                var importProbe = typeof(CastleGraphFixture).GetMethod(nameof(InspectImport), All);
                var clear = typeof(GameDataSync).GetMethod("ClearRemoteRoomAuthority", All);
                Hooks.Patch(seed, new HarmonyMethod(seedProbe));
                Hooks.Patch(import, new HarmonyMethod(importProbe));
                try
                {
                    clear.Invoke(null, new object[] {client});
                    requests.Clear(); queuedExit = null; loads = 0;
                    var mod = Blank<ModEntry>();
                    typeof(ModEntry).GetField("_netRole", All).SetValue(mod, NetRole.Client);
                    var info = Blank<LevelInfo>(); info.id = "Challenge".AsHaxeString();
                    var target = Local(out var local); Set(local, "rType", "Room".AsHaxeString());
                    var graph = (GameDataSync.LevelGraphSync)typeof(GameDataSync).GetMethod("CaptureLevelGraph", All)
                        .Invoke(null, new object[] {"Challenge", target});
                    graph.Seq = ++sequence; graph.RootUid = "local"; graph.PostGraphRandSeed = 81;
                    Check(graph.Nodes.Count == 1, "bad fixture");
                    var rng = Blank<Rand>(); rng.seed = 13;
                    Hook__LevelStruct.orig_get originalGet = (_, _, _) => target;
                    Hook_LevelGen.orig_generateGraph generate = (_, _, _, _) => {
                        typeof(ModEntry).GetMethod("Hook__LevelStruct_get", All).Invoke(mod, new object[] {originalGet, null, info, rng});
                        if (delivery == "inline") Pin(graph);
                        rng.seed = 81;
                        return local;
                    };
                    var result = typeof(ModEntry).GetMethod("Hook_LevelGen_generateGraph", All)
                        .Invoke(mod, new object[] {generate, null, null, info, rng});
                    Check(queuedExit == null && seedBudget == 0 && pairBudget == 0, "nested load aborted early or waited");
                    if (delivery == "inline")
                    {
                        Check(result != local && Ack("Challenge") == graph.Seq, "did not import in-flight graph");
                        return;
                    }
                    Check(result == local && requests.Count == 2, "lost map or initial request");
                    Set(cine, "mainId", null); Set(cine, "map", Blank<LevelMap>());
                    Set(game, "curLevel", previous); Set(game, "curCine", cine);
                    Check(defer(original, cine), "unconfirmed sub-level entered");
                    tick(); Check(loads == 0 && queuedExit == null, "opened early");
                    if (delivery == "restart")
                        typeof(NetNode).GetField("_restartPending", All).SetValue(client, 1);
                    else if (delivery == "timeout")
                    {
                        var wait = Waiter();
                        wait.GetType().GetField("Deadline", All).SetValue(wait, Environment.TickCount64 - 1);
                    }
                    else
                    {
                        if (delivery == "seed mismatch") graph.GenerationSeed = new GameDataSync.RemoteLevelSeedSync { Seq = graph.Seq, Seed = 14 };
                        if (delivery == "graph mismatch") graph.Nodes[0].ExitLevel = "Other";
                        if (delivery == "RNG mismatch") graph.PostGraphRandSeed++;
                        Pin(graph);
                    }
                    tick(); tick();
                    bool match = delivery == "later";
                    Check(loads == (match ? 1 : 0) && gates.Count == 0, "stale or duplicate entry");
                    Check((queuedExit != null) == (!match && delivery != "restart"), "wrong exit");
                    Check((Ack("Challenge") == graph.Seq) == match, "wrong graph acknowledgement");
                    if (match) Check(!GameDataSync.HasPendingRemoteLevelGraph("Challenge"), "graph not consumed");
                }
                finally
                {
                    Hooks.Unpatch(seed, seedProbe); Hooks.Unpatch(import, importProbe);
                    clear.Invoke(null, new object[] {client});
                    DropWaiter();
                }
            });
        DropWaiter();
    }
}
