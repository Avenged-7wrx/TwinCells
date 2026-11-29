using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

public static class QueuePatchChecks
{
    const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    sealed class Queue
    {
        readonly object Value;
        readonly MethodInfo PutMethod, ClearMethod;
        readonly FieldInfo Items, Slots;
        readonly PropertyInfo Dropped;
        internal Queue(int limit)
        {
            var type = typeof(NetNode).Assembly.GetType("NetNode+LatestValueQueue`2", true)
                .MakeGenericType(typeof(ValueTuple<int, int>), typeof(NetNode.MobMoveSnapshot));
            Value = Activator.CreateInstance(type, Instance, null, new object[] { limit }, null);
            PutMethod = type.GetMethod("Upsert", Instance);
            ClearMethod = type.GetMethod("Clear", Instance);
            Items = type.GetField("_items", Instance);
            Slots = type.GetField("_slots", Instance);
            Dropped = type.GetProperty("DroppedCount", Instance);
        }
        internal int Count => ((IList)Items.GetValue(Value)).Count;
        internal long DropCount => (long)Dropped.GetValue(Value);
        internal void Put(int generation, int id, double time, double x)
        {
            PutMethod.Invoke(Value, new object[] { (generation, id), new NetNode.MobMoveSnapshot(id, x, 100, 1, "idle", generation, time, 0.1, 0) });
        }
        internal NetNode.MobMoveSnapshot Get(int generation, int id)
        {
            int slot = (int)((IDictionary)Slots.GetValue(Value))[(generation, id)];
            return (NetNode.MobMoveSnapshot)((IList)Items.GetValue(Value))[slot];
        }
        internal void Clear() => ClearMethod.Invoke(Value, null);
    }

    public static Action<string>? Install;public static object Run(string mode)// M1 B6b (derived): Install = the bound driver's install
    {
        var checks = new Dictionary<string, bool>();
        bool installed = mode != "baseline";
        Install?.Invoke(mode);// M1 B6b (derived): where Alpha2 called MobMoveQueuePatch.Install() (modes fixed and disabled), the bound driver installs the module through ModuleHost.InstallForTest, or switches it off (baseline: TC_NETWORK_DISABLE, so nothing is installed, as Alpha2's baseline installed nothing)
        checks["patchMode"] = installed ? MobMoveQueuePatch.Ready && MobMoveQueuePatch.Disabled == (mode == "disabled") : !MobMoveQueuePatch.Ready;
        var samples = new List<object>();

        var q = new Queue(4);
        q.Put(7, 1, 101, 1010);
        q.Put(7, 1, 100, 1000);
        checks["newestPendingSurvivesReordering"] = q.Get(7, 1).Time == 101 && q.Get(7, 1).X == 1010 && q.Count == 1;
        samples.Add(new { arrivals = "101,100", retainedTime = q.Get(7, 1).Time, retainedX = q.Get(7, 1).X });

        q = new Queue(4);
        q.Put(7, 1, 100, 1000); q.Put(7, 1, 101, 1010);
        checks["inOrderAdvances"] = q.Get(7, 1).Time == 101 && q.Get(7, 1).X == 1010;
        q.Put(7, 1, 101, 1011);
        checks["equalTimestampUsesLatestArrival"] = q.Get(7, 1).X == 1011;

        q = new Queue(4);
        q.Put(7, 1, 101, 1010); q.Put(8, 1, 50, 500); q.Put(7, 2, 40, 400);
        checks["differentGenerationsAndIdsStayIndependent"] = q.Count == 3 && q.Get(8, 1).Time == 50 && q.Get(7, 2).Time == 40;
        q.Clear(); q.Put(7, 1, 1, 10);
        checks["clearStartsNewClockWindow"] = q.Count == 1 && q.Get(7, 1).Time == 1;
        var other = new Queue(4); other.Put(7, 1, 0.5, 5);
        checks["differentQueueInstancesDoNotShareClock"] = other.Get(7, 1).Time == 0.5 && q.Get(7, 1).Time == 1;

        q = new Queue(2); q.Put(7, 1, 101, 1010); q.Put(7, 2, 100, 1000); q.Put(7, 3, 99, 990);
        checks["originalCapacityResetAndDropAccounting"] = q.Count == 1 && q.DropCount == 2 && q.Get(7, 3).Time == 99;
        q = new Queue(2); q.Put(7, 1, 101, 1010); q.Put(7, 2, 100, 1000); q.Put(7, 1, 102, 1020);
        checks["existingKeyDoesNotEvictAtCapacity"] = q.Count == 2 && q.DropCount == 0 && q.Get(7, 1).Time == 102;

        foreach (var legacy in new[] { 0.0, -1.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            string name = double.IsNaN(legacy) ? "NaN" : legacy.ToString(System.Globalization.CultureInfo.InvariantCulture);
            q = new Queue(2); q.Put(7, 1, 101, 1); q.Put(7, 1, legacy, 2);
            checks["legacyIncomingPreserved_" + name] = q.Get(7, 1).X == 2;
            q = new Queue(2); q.Put(7, 1, legacy, 1); q.Put(7, 1, 100, 2);
            checks["legacyPendingPreserved_" + name] = q.Get(7, 1).Time == 100 && q.Get(7, 1).X == 2;
        }

        q = new Queue(16);
        for (int time = 200; time > 0; time--) q.Put(7, 1, time, time);
        checks["burstKeepsNewestPending"] = q.Count == 1 && q.Get(7, 1).Time == 200 && q.Get(7, 1).X == 200;
        checks["counterMatchesActualRejection"] = MobMoveQueuePatch.ReorderedUpdatesRejected == (mode == "fixed" ? 200 : 0);

        var failed = checks.Where(pair => !pair.Value).Select(pair => pair.Key).ToArray();
        var expectedFailures = new[] { "newestPendingSurvivesReordering", "burstKeepsNewestPending" };
        bool accepted = mode == "fixed" ? failed.Length == 0 : failed.OrderBy(x => x).SequenceEqual(expectedFailures.OrderBy(x => x));
        return new {
            mode, result = failed.Length == 0 ? "PASS" : "FAIL", controlExpectation = accepted ? "PASS" : "FAIL",
            checks, failed, samples, rejected = MobMoveQueuePatch.ReorderedUpdatesRejected,
            nativeExecuted = false, netNodeConstructed = false, gameGlobalsSubstituted = false, steamApiCalled = false,
            scope = "Actual pinned queue constructors/Upsert/Clear with installed production Harmony prefix. TryConsume and NetNode/game initialization deliberately not invoked."
        };
    }
}
