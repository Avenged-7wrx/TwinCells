using System;
using System.Collections.Generic;
using System.Linq;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using dc.haxe.ds;
using dc.hl.types;
using dc.pr;
using Entity = dc.Entity;

// Only native HashLink endpoints are detached. Both directions use the DLL's production
// createTentacles hook, owner lookup, roster, factory selection and part binding.
public static partial class BossReplicaOwnerChecks
{
    private const int DefaultBossId = 45;
    private static readonly Type RosterType = Sync.GetNestedType("BossPartRoster", Any)!;
    private static readonly Hook_Beholder.hook_createTentacles WaveHook = Method(RosterType, "CreateTentacles").CreateDelegate<Hook_Beholder.hook_createTentacles>();
    private static object? Roster(string name, params object? [] values) => Method(RosterType, name).Invoke(null, values);
    private static int nextFixtureUid = 4000, factoryCalls;
    private static readonly List<(Beholder Owner, BeholderTtcl Part)> WaveActors = new();
    private static void AuthorizeBody(Mob body, int id = DefaultBossId)
    {
        Map("IdToMob")[id] = body;
        Map("MobToId")[body] = id;
    }

    private static NetNode.MobRegistryEntry HostEntry(int id, Type type, string signature, NetNode.MobSpawn key = default)
    {
        long owner = type == typeof(BeholderTtcl) || typeof(HandBase).IsAssignableFrom(type) || type == typeof(Eye) ? DefaultBossId : typeof(AmazonBase).IsAssignableFrom(type) || type == typeof(Dooku) || type == typeof(DookuBeast) ? -1 : 0;
        return new NetNode.MobRegistryEntry(id, Generation, signature, 96, 144, owner == 0 ? key : default)
        {
            BossOwner = owner,
            BossSlot = typeof(HandBase).IsAssignableFrom(type) ? 1 : 0
        };
    }

    // The proxy constructor allocates only the object. #6263 runs in the VM,
    // whereas ModCore.CreateDyn explicitly installs backing storage.
    private static ArrayObj NativeList(params Entity[] entries)
    {
        var array = Blank<ArrayObj>();
        Arrays[array] = entries;
        array.length = entries.Length;
        return array;
    }

    public static bool DynamicBatch(ref ArrayDyn __result)
    {
        __result = Blank<ArrayDyn>();
        __result.array = NativeList();
        return false;
    }

    public static bool SetBucket(int __0, object __1)
    {
        Buckets[__0] = (ArrayObj)__1;
        return false;
    }

    public static bool SetItem(ArrayObj __instance, int __0, object __1)
    {
        Arrays[__instance][__0] = (Entity)__1;
        return false;
    }

    public static bool PushItem(ArrayObj __instance, object __0, ref int __result)
    {
        if (!Arrays.TryGetValue(__instance, out var items))
        {
            // Materialize catches managed exceptions. Record the fatal #52:2
            // separately so even a successful retry cannot hide the violation.
            const string error = "ArrayObj.push #52:2 ArraySize on null VM backing";
            Check(false, error);
            throw new InvalidOperationException(error);
        }
        if (timedHeap)
        {
            __result = 1;
            return false;
        }

        if (items.Length == __instance.length)
            Array.Resize(ref items, Math.Max(4, items.Length * 2));
        items[__instance.length] = (Entity)__0;
        __instance.length++;
        Arrays[__instance] = items;
        __result = __instance.length;
        return false;
    }

    public static bool NativeWave(Beholder __instance, int __0, bool __1)
    {
        WaveHook(DetachedWave, __instance, __0, __1);
        return false;
    }

    // Mirrors hlboot function 7547: init occurs BEFORE assigning bldr, then the
    // factory applies hurtParent and enables sweep to every member of its class bucket.
    private static void DetachedWave(Beholder body, int count, bool sweep)
    {
        factoryCalls++;
        if (timedHeap)
        {
            // The native heap is detached in both benchmark versions. Allocate a
            // fresh wrapper per actor, as the legacy reflected constructor does.
            timedActor = new BeholderTtcl(body._level, body.cx, 6, 0, 0);
            timedActor._level = body._level;
            timedActor.init();
            timedActor.initDone = true;
            return;
        }

        for (int i = 0; i < count; i++)
        {
            var part = new BeholderTtcl(body._level, body.cx, 6, 0, 0);
            part.visible = part.isOnScreen = true;
            part.init();
            part.bldr = body;
            WaveActors.Add((body, part));
        }

        // #7547:61-65 reads the constant key after the last bldr write.
        var bucket = Buckets[31357];
        for (int i = 0; i < bucket.length; i++)
        {
            var part = (BeholderTtcl)bucket.getDyn(i);
            part.hurtParent = 0;
            if (sweep)
                part.enableSweep();
        }
    }

    public static bool NativeSweep(BeholderTtcl __instance)
    {
        __instance.sweepEnable = true;
        __instance.initSkills();
        return false;
    }

    private static readonly HashSet<Mob> SweepSkills = new();
    public static bool TentacleSkills(BeholderTtcl __instance)
    {
        if (__instance.sweepEnable)
            SweepSkills.Add(__instance);
        return false;
    }

    // A frozen native heap for isolating managed factory/registry overhead. The
    // envelope benchmark below separately measures fresh, fully initialized proxy actors.
    private static bool timedHeap;
    private static BeholderTtcl timedActor = null !;
    private static Beholder timedBody = null !;
    public static bool OwnerInTimedHeap(ref Beholder __result)
    {
        if (!timedHeap)
            return true;
        __result = timedBody;
        return false;
    }

    public static bool WriteDamageInNativeHeap() => !timedHeap;
    private static void InstallPartFactory()
    {
        Fields(typeof(Entity), "visible", "isOnScreen", "isOutOfGame");
        Fields(typeof(BeholderTtcl), "hurtParent", "sweepEnable");
        Fields(typeof(ArrayDyn), "array");
        Patch(typeof(ArrayObj).GetConstructor(Type.EmptyTypes)!, nameof(Skip));
        Patch(typeof(ModCore.Utilities.ArrayUtils), "CreateDyn", nameof(DynamicBatch));
        Patch(typeof(IntMap), "set", nameof(SetBucket));
        Patch(typeof(ArrayObj), "push", nameof(PushItem));
        Patch(typeof(ArrayObj), "setDyn", nameof(SetItem));
        Patch(typeof(Beholder), "createTentacles", nameof(NativeWave));
        Patch(typeof(BeholderTtcl), "enableSweep", nameof(NativeSweep));
        Patch(typeof(BeholderTtcl), "initSkills", nameof(TentacleSkills));
    }

    public static bool LengthInTimedHeap(ref int __result)
    {
        if (!timedHeap)
            return true;
        __result = 1;
        return false;
    }

    private delegate bool ParseRegistry(string payload, out List<NetNode.MobRegistryEntry> rows);
    public static void MeasureHostParts()
    {
        const int rounds = 17, calls = 512;
        var spawn = Method(RosterType, "SpawnTentacle").CreateDelegate<Func<Beholder, NetNode.MobRegistryEntry, BeholderTtcl?>>();
        var consume = Method(Sync, "ConsumeIncomingMobRegistry").CreateDelegate<Action<NetNode>>();
        var mapped = Method(RosterType, "Find").CreateDelegate<Func<int, Mob?>>();
        var ns = new double[3, rounds];
        var bytes = new double[3, rounds];
        var samples = new List<double>();
        Patch(typeof(ArrayBase), "get_length", nameof(LengthInTimedHeap));
        Patch(typeof(BeholderTtcl), "get_bldr", nameof(OwnerInTimedHeap));
        Patch(typeof(BeholderTtcl), "set_hurtParent", nameof(WriteDamageInNativeHeap));
        for (int mode = 0; mode < 3; mode++)
            for (int round = -4; round < rounds; round++)
            {
                Reset();
                var body = Actor<Beholder>();
                Bucket(BeholderClass, body);
                Bucket(TentacleClass);
                timedBody = body;
                var rows = new NetNode.MobRegistryEntry[calls];
                var lists = new List<NetNode.MobRegistryEntry>[calls];
                for (int i = 0; i < calls; i++)
                {
                    rows[i] = HostEntry(12000 + i, typeof(BeholderTtcl), Tentacle);
                    lists[i] = new()
                    {
                        rows[i]
                    };
                }

                timedHeap = mode == 0;
                int built = 0;
                long allocated = GC.GetAllocatedBytesForCurrentThread(), start = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i < calls; i++)
                {
                    if (mode < 2)
                    {
                        if (spawn(body, rows[i]) != null)
                            built++;
                    }
                    else
                    {
                        publications = lists[i];
                        consume(net);
                        if (mapped(rows[i].NetId)is { visible: true, isOutOfGame: false })
                            built++;
                    }
                }

                double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalNanoseconds / calls;
                double size = (double)(GC.GetAllocatedBytesForCurrentThread() - allocated) / calls;
                timedHeap = false;
                if (built != calls || factoryCalls != calls)
                    throw new Exception("cost benchmark lost a host-authorized native");
                if (round >= 0)
                {
                    ns[mode, round] = elapsed;
                    bytes[mode, round] = size;
                }
            }

        foreach (int mode in Enumerable.Range(0, 3))
        {
            var times = Enumerable.Range(0, rounds).Select(i => ns[mode, i]).Order().ToArray();
            var sizes = Enumerable.Range(0, rounds).Select(i => bytes[mode, i]).Order().ToArray();
            Console.WriteLine(FormattableString.Invariant($"COST {new[] { "managed-factory-native-stub", "factory-full-detached", "record-to-active-full-detached" }[mode]} medianNs={times[rounds / 2]:F1} medianBytes={sizes[rounds / 2]:F1} batches={rounds} callsPerBatch={calls}"));
        }

        foreach (bool withActivation in new[] { false, true })
        {
            samples.Clear();
            for (int i = 0; i < 257; i++)
            {
                Reset();
                var owner = Actor<Beholder>();
                Bucket(BeholderClass, owner);
                var row = HostEntry(777, typeof(BeholderTtcl), Tentacle);
                if (withActivation) row = row with { Activation = new(27,25,true) };
                publications = new() { row };
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                consume(net);
                double us = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                if (mapped(777)is not { visible: true, isOutOfGame: false } || frame != 0)
                    throw new Exception("ready part delayed past receipt");
                if (i > 0) samples.Add(us);
            }
            samples.Sort();
            string input = withActivation ? "published-tiers" : "ready";
            Console.WriteLine(FormattableString.Invariant($"DELAY {input} consume-to-visible frames=0 p50us={samples[127]:F2} p95us={samples[243]:F2} n=256"));
        }
        var encode = Method(Sync.Assembly.GetType("DeadCellsMultiplayerMod.MobWireCodec", true)!, "BuildMobRegistryLine").CreateDelegate<Func<int, IReadOnlyList<NetNode.MobRegistryEntry>, string>>();
        var decode = Method(typeof(NetNode), "TryParseMobRegistryPayload").CreateDelegate<ParseRegistry>();
        samples.Clear();
        for (int i = 0; i < 257; i++)
        {
            Reset();
            var owner = Actor<Beholder>();
            Bucket(BeholderClass, owner);
            var records = new[]
            {
                HostEntry(777, typeof(BeholderTtcl), Tentacle)
            };
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            var line = encode(Generation, records);
            if (!decode(line[(line.IndexOf('|') + 1)..].TrimEnd(), out publications))
                throw new Exception("cost registry decode");
            consume(net);
            double us = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            if (mapped(777)is not { visible: true, isOutOfGame: false })
                throw new Exception("published row never became visible");
            if (i > 0)
                samples.Add(us);
        }

        samples.Sort();
        Console.WriteLine(FormattableString.Invariant($"DELAY host-encode-to-active in-process p50us={samples[127]:F2} p95us={samples[243]:F2} n=256"));
        var retry = Method(Sync, "RetryDeferredOwnedReplicas").CreateDelegate<Action<NetNode>>();
        var initialized = Method(RosterType, "BeholderInitialized").CreateDelegate<Hook_Beholder.hook_init>();
        Hook_Beholder.orig_init nativeInit = owner => owner.initDone = true;
        var ready = Method(RosterType, "OwnerBindingsReady").CreateDelegate<Action>();
        samples.Clear();
        for (int i = 0; i < 257; i++)
        {
            Reset();
            var pending = Actor<Beholder>();
            pending.initDone = false;
            Bucket(BeholderClass, pending);
            Publish(778, typeof(BeholderTtcl));
            long time = System.Diagnostics.Stopwatch.GetTimestamp();
            initialized(nativeInit, pending);
            ready();
            retry(net);
            double us = System.Diagnostics.Stopwatch.GetElapsedTime(time).TotalMicroseconds;
            if (mapped(778)is not { visible: true, isOutOfGame: false } || Pending.Contains(778) || frame != 0)
                throw new Exception("owner init did not activate and drain the pending record in the first consume");
            if (i > 0)
                samples.Add(us);
        }

        samples.Sort();
        Console.WriteLine(FormattableString.Invariant($"DELAY native-owner-init first-consume-to-visible frames=0 p50us={samples[127]:F2} p95us={samples[243]:F2} n=256"));
        Reset();
        var late = Actor<Beholder>();
        late.initDone = false;
        Bucket(BeholderClass, late);
        Publish(778, typeof(BeholderTtcl));
        long startWait = System.Diagnostics.Stopwatch.GetTimestamp();
        late.initDone = true;
        while (mapped(778) == null && System.Diagnostics.Stopwatch.GetElapsedTime(startWait).TotalSeconds < 2)
        {
            retry(net);
            if (mapped(778) == null)
                System.Threading.Thread.Sleep(1);
        }

        if (mapped(778)is not { visible: true, isOutOfGame: false })
            throw new Exception("late-owner timer never materialized");
        Console.WriteLine(FormattableString.Invariant($"RECOVERY deliberately-omitted-init-event timerMs={System.Diagnostics.Stopwatch.GetElapsedTime(startWait).TotalMilliseconds:F2} nativeFramesSimulated=0"));
    }
}
