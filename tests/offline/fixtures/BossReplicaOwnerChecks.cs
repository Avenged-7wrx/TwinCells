using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using dc.haxe.ds;
using dc.hl.types;
using dc.pr;
using HarmonyLib;
using HaxeProxy.Runtime;
using Entity = dc.Entity;
using GameModule = ModCore.Modules.Game;

// Run the built MOBREG, constructor, tombstone and death paths with detached native endpoints.
public static partial class BossReplicaOwnerChecks
{
    private const BindingFlags Any = MobDrawNative.Any;
    private const int Generation = 952;
    // EntityHelper #38002 populates __eclids independently of the hxbit ordinal returned by #349.
    private const int BeholderClass = 63454, TentacleClass = 31357, LighthouseClass = 26020, DraculaClass = 23126;
    private static readonly Type Sync = MobDrawNative.Sync;
    private static readonly Harmony Hooks = new("TwinCells.Offline.BossReplicaOwners");
    private static readonly Dictionary<int, ArrayObj> Buckets = new();
    private static readonly Dictionary<ArrayObj, Entity[]> Arrays = new();
    private static readonly Dictionary<Type, (object Proxy, int Id)> Classes = new();
    private static readonly Func<string, double, double, Mob?> Create = Method(Sync, "TryCreateClientMobReplica")
        .CreateDelegate<Func<string, double, double, Mob?>>();
    private static readonly GameModule Game = Blank<GameModule>();
    private static readonly Hero Hero = Blank<Hero>();
    private static Level level = null!;
    private static NetNode net = null!;
    private static List<NetNode.MobRegistryEntry>? publications;
    private static Entity? ownerAtInit;
    private static Mob? initialized;
    private static int constructions, destroys, classReads, passed, failed;
    private static double frame;
    private static bool failInit;
    private static readonly List<(Type Type, long Time)> failedInits = new();
    private static bool missClass, failCtor;
    private static readonly List<Mob> levelActors = new();

    private static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static MethodInfo Method(Type type, string name) => type.GetMethod(name, Any) ?? throw new MissingMethodException(type.FullName, name);
    private static void Patch(MethodBase method, string prefix)
    {
        if (method is MethodInfo inherited && inherited.DeclaringType != inherited.ReflectedType)
            method = inherited.DeclaringType!.GetMethod(inherited.Name, Any, null,
                inherited.GetParameters().Select(parameter => parameter.ParameterType).ToArray(), null)!;
        Hooks.Patch(method, new HarmonyMethod(typeof(BossReplicaOwnerChecks), prefix));
    }
    private static void Patch(Type type, string method, string prefix) => Patch(Method(type, method), prefix);
    private static void Fields(Type type, params string[] names)
    {
        foreach (var name in names)
            foreach (var accessor in type.GetProperty(name, Any)!.GetAccessors(true))
                Hooks.Patch(accessor, transpiler: new HarmonyMethod(typeof(MobDrawNative), nameof(MobDrawNative.FieldBody)));
    }
    private static object? Call(string method, params object?[] args) => Method(Sync, method).Invoke(null, args);
    private static FieldInfo Field(Type type, string name) => type.GetField(name, Any) ?? throw new MissingFieldException(type.FullName, name);
    private static void Set(string name, object value) => Field(Sync, name).SetValue(null, value);
    private static IDictionary Map(string name) => (IDictionary)Field(Sync, name).GetValue(null)!;
    private static IDictionary Pending => Map("s_deferredOwnedReplicas");
    private static void Check(bool condition, string description)
    {
        Console.WriteLine((condition ? "PASS " : "FAIL ") + description);
        if (condition) passed++; else failed++;
    }

    public static bool GetGame(ref GameModule __result) { __result = Game; return false; }
    public static bool GetHero(ref Hero __result) { __result = Hero; return false; }
    public static bool Pointer(object __instance, ref nint __result) { __result = RuntimeHelpers.GetHashCode(__instance); return false; }
    public static bool ClassProxy(MethodBase __originalMethod, ref object __result)
    { __result = Classes[((MethodInfo)__originalMethod).ReturnType].Proxy; return false; }
    public static bool ClassId(object __instance, ref int __result) { __result = Classes[__instance.GetType()].Id; return false; }
    public static bool GetBucket(int __0, ref object __result)
    { classReads++; __result = Buckets.GetValueOrDefault(__0)!; return false; }
    public static bool At(ArrayObj __instance, int __0, ref object __result) { __result = timedHeap ? timedActor : Arrays[__instance][__0]; return false; }
    public static bool Spawn(Mob __instance, Level __0)
    {
        constructions++;
        if (!timedHeap)
        {
            // #19700 -> #5078 -> #963:53 -> #790:13. Registration precedes _level and init.
            if (__instance is BeholderTtcl || failCtor)
            {
                __instance.__uid = ++nextFixtureUid;
                Call("Hook_Level_registerEntity", (Hook_Level.orig_registerEntity)((_, _) =>
                {
                    levelActors.Add(__instance);
                    if (__instance is BeholderTtcl && !missClass && Buckets.TryGetValue(TentacleClass, out var bucket))
                        bucket.push(__instance);
                    foreach (int key in new[] { 32068, 38538 })
                        if (Buckets.TryGetValue(key, out var baseList)) baseList.push(__instance);
                }), __0, __instance);
            }
            __instance._level = __0;
            if (failCtor) throw new InvalidOperationException("after registration");
            if (__instance is AmazonBase or Dooku or DookuBeast) __instance.visible = true;
        }
        return false;
    }
    public static bool Init(Mob __instance)
    {
        if (timedHeap) return false;
        initialized = __instance;
        ownerAtInit = __instance switch
        {
            BeholderTtcl tentacle => tentacle.bldr,
            AmazonBase sister => sister.manager,
            Dooku dracula => dracula.manager,
            DookuBeast beast => beast.manager,
            _ => null
        };
        if (failInit)
        {
            failedInits.Add((__instance.GetType(), Environment.TickCount64));
            throw new InvalidOperationException("detached init failure");
        }
        __instance.initDone = true;
        __instance.life = __instance.maxLife = 100;
        return false;
    }
    public static bool SetLevel(Entity __instance, Level __0, ref Level __result)
    { if (!timedHeap) __instance._level = __0; __result = __0; return false; }
    // Entity.setPosPixel #860:0-23, before the sprite updates.
    public static bool PlacePart(Entity __instance, double __0, double __1)
    {
        __instance.cx = (int)(__0 / 24);
        __instance.cy = (int)(__1 / 24);
        __instance.xr = (__0 - __instance.cx * 24) / 24;
        __instance.yr = (__1 - __instance.cy * 24) / 24;
        return false;
    }
    public static bool Destroy(Mob __instance) { destroys++; __instance.destroyed = true; return false; }
    public static bool Skip() => false;
    public static bool SyncMob(ref bool __result) { __result = true; return false; }
    public static bool ReadFrame(ref double __result) { __result = frame; return false; }
    public static bool Registry(ref List<NetNode.MobRegistryEntry> __0, ref bool __result)
    { __0 = publications!; __result = publications != null; publications = null; return false; }
    public static bool Signature(Mob __0, ref string __result) { __result = SignatureOf(__0.GetType()); return false; }

    private static void ClassIndex(Type actor, int id)
    {
        var getter = actor.GetProperty("Class", Any)!.GetMethod!;
        var proxy = getter.ReturnType;
        Classes.Add(proxy, (RuntimeHelpers.GetUninitializedObject(proxy), id));
        Patch(getter, nameof(ClassProxy));
        Patch(proxy, "get___clid", nameof(ClassId));
    }

    private static void Bucket(int id, params Entity[] actors)
    {
        if (id == BeholderClass)
        {
            // #38002 has no Beholder list. Only a host identity can address the body.
            if (actors.Length == 1 && actors[0] is Beholder body) AuthorizeBody(body);
            return;
        }
        Buckets[id] = NativeList(actors);
    }

    private static void Install()
    {
        var instance = typeof(GameModule).GetProperty("Instance", Any | BindingFlags.FlattenHierarchy)!.GetMethod!;
        // Tiered callers can inline these two managed getters while waiting for the real
        // two-second deadline. Give both the inlined and detoured paths the same fixture.
        Field(instance.DeclaringType!, "instance").SetValue(null, Game);
        Field(typeof(GameModule), "<HeroInstance>k__BackingField").SetValue(Game, Hero);
        Patch(instance, nameof(GetGame));
        Patch(typeof(GameModule), "get_HeroInstance", nameof(GetHero));
        Fields(typeof(Entity), "_level", "life", "maxLife", "destroyed", "initDone", "onDieDone", "__uid");
        Fields(typeof(Entity), "spr");
        Fields(typeof(Level), "entitiesByClass", "__uid");
        Fields(typeof(Level), "boss", "map");
        Fields(typeof(dc.level.LevelMap), "mobDmgTier", "mobLifeTier");
        Fields(typeof(Entity), "brutalityTier", "survivalTier", "tacticTier");
        Fields(typeof(Mob), "trueLifeTier");
        Fields(typeof(Entity), "dir", "cx", "cy", "xr", "yr");
        Fields(typeof(ArrayBase), "length");
        Fields(typeof(Beholder), "isDying");
        Fields(typeof(BeholderTtcl), "bldr");
        Fields(typeof(AmazonBase), "manager", "inFirstBossFight", "inSecondBossFight", "inThirdBossFight", "didTriggerDoor");
        Fields(typeof(AmazonSurvival), "chainLeft", "chainRight", "chainHookLeft", "chainHookRight");
        Fields(typeof(AmazonManager), "amazonSurvival", "amazonBrutal", "amazonTactic", "openedDoors");
        Fields(typeof(DookuManager), "dookuBeast");
        Fields(typeof(Dooku), "manager");
        Fields(typeof(DookuBeast), "manager");
        ClassIndex(typeof(Beholder), 567);
        ClassIndex(typeof(BeholderTtcl), 568);
        ClassIndex(typeof(AmazonManager), 16);
        ClassIndex(typeof(DookuManager), 33);
        Patch(typeof(IntMap).GetMethod("get", Any, null, new[] { typeof(int) }, null)!, nameof(GetBucket));
        Patch(typeof(ArrayObj), "getDyn", nameof(At));
        Patch(typeof(Entity), "setPosPixel", nameof(PlacePart));
        Patch(typeof(Queen), "setPosPixel", nameof(Skip));
        Patch(typeof(Entity), "set_level", nameof(SetLevel));
        Patch(typeof(Mob), "destroy", nameof(Destroy));
        Patch(typeof(HaxeProxyBase), "get_HashlinkPointer", nameof(Pointer));
        Patch(Sync, "TryLockClientMobAiAuthority", nameof(Skip));
        Patch(Sync, "IsSyncMob", nameof(SyncMob));
        Patch(Sync, "BuildMobStateTypeSignature", nameof(Signature));
        Patch(Sync, "GetCurrentFrame", nameof(ReadFrame));
        Patch(typeof(NetNode), "TryConsumeMobRegistry", nameof(Registry));

        InstallPartFactory();
        Type[] types = { typeof(Archer), typeof(BeholderTtcl), typeof(AmazonBrutal), typeof(AmazonSurvival),
            typeof(AmazonTactic), typeof(Dooku), typeof(DookuBeast), typeof(MamaTick), typeof(Queen) };
        foreach (var type in types)
            Patch(type.GetConstructors(Any).Single(c => c.GetParameters()[0].ParameterType == typeof(Level)), nameof(Spawn));
        foreach (var init in types.Select(type => Method(type, "init")).Distinct()) Patch(init, nameof(Init));
    }

    private static NetNode Client()
    {
        var client = Blank<NetNode>();
        Field(typeof(NetNode), "ID").SetValue(client, 2);
        Field(typeof(NetNode), "_role").SetValue(client, NetRole.Client);
        Field(typeof(NetNode), "_useSteamTransport").SetValue(client, true);
        Field(typeof(NetNode), "_cts").SetValue(client, new CancellationTokenSource());
        Field(typeof(NetNode), "_sync").SetValue(client, new object());
        return client;
    }

    private static void Reset()
    {
        Call("ResetMobTrackingStateLocked");
        Buckets.Clear();
        Arrays.Clear();
        levelActors.Clear();
        Bucket(TentacleClass);
        Bucket(32068);
        Bucket(38538);
        level = Blank<Level>();
        level.map = Blank<dc.level.LevelMap>();
        level.map.mobDmgTier = 27;
        level.map.mobLifeTier = 25;
        level.entitiesByClass = Blank<IntMap>();
        Hero._level = level;
        Set("currentLevel", level);
        Set("s_levelIdentityReady", true);
        Set("s_levelIdentityToken", Generation);
        net = Client();
        typeof(NetNode).Assembly.GetType("DeadCellsMultiplayerMod.LobbySession")!.GetProperty("NetRef", Any)!.SetValue(null, net);
        constructions = destroys = classReads = factoryCalls = 0;
        WaveActors.Clear(); SweepSkills.Clear();
        frame = 0;
    }

    private static T Actor<T>() where T : Entity
    {
        var actor = Blank<T>();
        actor._level = level;
        actor.life = actor.maxLife = 100;
        actor.initDone = true;
        return actor;
    }
    private static string SignatureOf(Type type) => type.Name + "|" + type.Name;
    private static Mob? SpawnType(Type type)
    {
        if (type == typeof(Archer) || type == typeof(MamaTick) || type == typeof(Queen))
            return Create(SignatureOf(type), 96, 144);
        var row = HostEntry(++spawnId, type, SignatureOf(type));
        Roster("Receive", net, row);
        return (Mob?)Roster("Find", spawnId);
    }
    private static int spawnId = 10000;
    private static void Publish(int id, Type type)
    {
        publications = new() { HostEntry(id, type, SignatureOf(type)) };
        Call("ConsumeIncomingMobRegistry", net);
    }
    private static void Retry(long after = 101) => Call("RetryDeferredOwnedReplicasLocked", net, Environment.TickCount64 + after);
    private static void ConfirmedDeath(Mob actor, Action native)
    {
        Call("RunWithAuthoritativeClientMobDie", actor, (Action)(() => Call("RunStoryDeath", actor, native)));
    }

    private static void BeholderChecks()
    {
        Reset();
        var body = Actor<Beholder>();
        var other = Actor<Beholder>();
        Check(SpawnType(typeof(BeholderTtcl)) == null && constructions == 0, "missing Beholder yields no tentacle constructor or init");
        Bucket(BeholderClass, body, other);
        Check(SpawnType(typeof(BeholderTtcl)) == null && constructions == 0, "two possible Beholders defer instead of picking an owner");
        Bucket(BeholderClass, body);
        body._level = Blank<Level>();
        Check(SpawnType(typeof(BeholderTtcl)) == null && constructions == 0, "foreign-level Beholder rejected before construction");
        body._level = level;
        body.initDone = false;
        Check(SpawnType(typeof(BeholderTtcl)) == null && constructions == 0, "owner must finish initialization");
        body.initDone = true;
        body.isDying = true;
        Check(SpawnType(typeof(BeholderTtcl)) == null && constructions == 0, "dying Beholder cannot receive a new replica");
        body.isDying = false;
        body.onDieDone = true;
        Check(SpawnType(typeof(BeholderTtcl)) == null && constructions == 0, "completed Beholder cannot receive a new replica");
        body.onDieDone = false;
        var tentacle = (BeholderTtcl?)SpawnType(typeof(BeholderTtcl));
        Check(tentacle != null && ReferenceEquals(tentacle.bldr, body) && ownerAtInit == null && factoryCalls == 1,
            "native factory initializes then links its tentacle to the addressed Beholder");

        failInit = true;
        Check(SpawnType(typeof(BeholderTtcl)) == null && initialized is BeholderTtcl { destroyed: true, bldr: null },
            "failed owned init discards the partially constructed tentacle");
        failInit = false;
        if (tentacle == null) throw new Exception("No bound tentacle for the owner death checks");

        var dead = Actor<BeholderTtcl>(); dead.bldr = body;
        bool nativeSawOwner = false;
        ConfirmedDeath(dead, () => { nativeSawOwner = ReferenceEquals(dead.bldr, body); dead.onDieDone = true; dead.life = 0; });
        Check(nativeSawOwner && dead.bldr == null, "individual native onDie can notify Beholder before bldr is cleared");
        var native = Actor<BeholderTtcl>(); native.bldr = body;
        var unrelated = Actor<BeholderTtcl>(); unrelated.bldr = other;
        Bucket(TentacleClass, tentacle, native, unrelated);
        Call("RunStoryDeath", body, (Action)(() => throw new Exception("unconfirmed death reached native")));
        Check(!tentacle.destroyed && ReferenceEquals(tentacle.bldr, body), "unconfirmed body death preserves linked tentacles");
        ConfirmedDeath(body, () => { body.onDieDone = true; native.destroyed = true; });
        Check(tentacle.destroyed && tentacle.bldr == null && native.bldr == null && !unrelated.destroyed && unrelated.bldr == other,
            "confirmed body death retires matching replicas and clears already-destroyed links");

        var removalOwner = Actor<Beholder>();
        var removed = Actor<BeholderTtcl>(); removed.bldr = removalOwner;
        Bucket(TentacleClass, removed);
        Call("Hook_Level_unregisterEntity", (Hook_Level.orig_unregisterEntity)((_, _) => { }), level, removalOwner);
        Check(removed.destroyed && removed.bldr == null, "level removal retires linked tentacles before unregister returns");
        var destroyedOwner = Actor<Beholder>();
        var survivor = Actor<BeholderTtcl>(); survivor.bldr = destroyedOwner;
        Bucket(TentacleClass, survivor);
        Call("Hook_Mob_destroy", (Hook_Mob.orig_destroy)(mob => mob.destroyed = true), destroyedOwner);
        Check(survivor.destroyed && survivor.bldr == null, "direct owner destruction retires linked tentacles before native GC");
    }

    private static void DeferredChecks()
    {
        Reset();
        Publish(30, typeof(BeholderTtcl));
        Publish(30, typeof(BeholderTtcl));
        Check(constructions == 0 && Pending.Count == 1 && Map("IdToMob")[30] == null,
            "early and duplicate MOBREG leave one pending ID and no replica");
        var body = Actor<Beholder>();
        Bucket(BeholderClass, body);
        Set("s_nextOwnedReplicaRetry", Environment.TickCount64 + 1000);
        int previousReads = classReads;
        Call("RetryDeferredOwnedReplicas", net);
        Check(classReads == previousReads && constructions == 0, "frame before retry performs no owner lookup");
        Retry();
        Check(Pending.Count == 0 && Map("IdToMob")[30] is BeholderTtcl t && t.bldr == body && constructions == 1,
            "one deferred MOBREG binds its original ID once when the owner arrives");

        Reset();
        Publish(31, typeof(BeholderTtcl));
        Call("AcceptClientDeathLocked", 31);
        Bucket(BeholderClass, Actor<Beholder>());
        Retry();
        Check(Pending.Count == 0 && constructions == 0, "accepted death cancels a queued replica in the active generation");
        Publish(31, typeof(BeholderTtcl));
        Check(constructions == 0, "a late registry cannot revive an accepted death");
        Reset();
        Publish(32, typeof(BeholderTtcl));
        Set("s_levelIdentityToken", Generation + 1);
        Bucket(BeholderClass, Actor<Beholder>());
        Retry();
        Check(Pending.Count == 0 && constructions == 0, "deferred IDs cannot cross a level generation");

        Reset();
        Publish(33, typeof(BeholderTtcl));
        net = Client();
        Bucket(BeholderClass, Actor<Beholder>());
        Retry();
        Check(Pending.Count == 0 && constructions == 0, "queued MOBREG cannot cross sessions");
        Reset();
        for (var id = 100; id < 140; id++) Publish(id, typeof(BeholderTtcl));
        Check(Pending.Count == 40 && constructions == 0, "all 40 authoritative records survive their owner wait");
        Bucket(BeholderClass, Actor<Beholder>());
        Retry(2100);
        Check(Pending.Count == 0 && constructions == 40, "a late owner materializes all 40 authorized IDs exactly once");
        Buckets.Clear();
        Publish(35, typeof(BeholderTtcl));
        Call("ResetMobTrackingStateLocked");
        Check(Pending.Count == 0, "tracking reset drops pending owner work");
    }

    private static void TombstoneChecks()
    {
        Reset();
        var body = Actor<Beholder>();
        Bucket(BeholderClass, body);
        Publish(40, typeof(BeholderTtcl));
        var old = (BeholderTtcl)Map("IdToMob")[40]!;
        old.destroyed = true;
        Map("IdToMob").Remove(40);
        body.initDone = false;
        constructions = 0;
        Map("MobToId")[old] = 40;
        Call("TryCreateClientMobTombstoneLocked", old, 40, "fixture");
        Map("MobToId").Remove(old);
        var args = new object?[] { 40, SignatureOf(typeof(BeholderTtcl)), 96d, 144d, null };
        for (int attempt = 0; attempt < 5; attempt++)
        {
            frame += 11;
            Method(Sync, "TryRecoverTombstonedSyncIdLocked").Invoke(null, args);
        }
        Check(constructions == 0 && Map("s_clientMobTombstonesBySyncId").Contains(40),
            "missing owner defers tombstone recovery without spending constructor failure budget");
        body.initDone = true; Bucket(BeholderClass, body);
        frame += 11;
        var recovered = (bool)Method(Sync, "TryRecoverTombstonedSyncIdLocked").Invoke(null, args)!;
        Check(recovered && args[4] is BeholderTtcl t && t.bldr == body && ownerAtInit == null && constructions == 1,
            "tombstone recovers to the original ID with the native factory link");

        Publish(41, typeof(BeholderTtcl));
        old = (BeholderTtcl)Map("IdToMob")[41]!;
        old.destroyed = true;
        Map("IdToMob").Remove(41);
        body.initDone = false;
        Map("MobToId")[old] = 41;
        Call("TryCreateClientMobTombstoneLocked", old, 41, "fixture");
        Map("MobToId").Remove(old);
        Buckets.Clear();
        args[0] = 41;
        Method(Sync, "TryRecoverTombstonedSyncIdLocked").Invoke(null, args);
        var expired = Map("s_clientMobTombstonesBySyncId")[41]!;
        Field(expired.GetType(), "OwnerWaitDeadline").SetValue(expired, Environment.TickCount64 - 1);
        body.initDone = true; Bucket(BeholderClass, body);
        frame += 11;
        recovered = (bool)Method(Sync, "TryRecoverTombstonedSyncIdLocked").Invoke(null, args)!;
        Check(recovered && constructions == 3 && args[4] is BeholderTtcl late && late.bldr == body &&
            !Map("s_clientMobTombstonesBySyncId").Contains(41),
            "first packet after the tombstone owner deadline recovers the tentacle");
    }

    private static void ManagerChecks()
    {
        foreach (var (type, managerClass) in new[] { (typeof(AmazonBrutal), LighthouseClass), (typeof(AmazonSurvival), LighthouseClass),
            (typeof(AmazonTactic), LighthouseClass), (typeof(Dooku), DraculaClass), (typeof(DookuBeast), DraculaClass) })
        {
            Reset();
            Check(SpawnType(type) == null && constructions == 0, type.Name + " refuses ownerless construction");
            Entity manager = managerClass == LighthouseClass ? Actor<AmazonManager>() : Actor<DookuManager>();
            Bucket(managerClass, manager);
            var spawned = SpawnType(type);
            Check(spawned != null && ownerAtInit == manager && constructions == 1, type.Name + " has its live manager before init");
            if (manager is AmazonManager lighthouse)
            {
                if (spawned is AmazonBrutal brutal) lighthouse.amazonBrutal = brutal;
                if (spawned is AmazonSurvival survival) lighthouse.amazonSurvival = survival;
                if (spawned is AmazonTactic tactic) lighthouse.amazonTactic = tactic;
                Roster("Receive", net, HostEntry(spawnId, type, SignatureOf(type)));
                Check(ReferenceEquals(Roster("Find", spawnId), spawned) && constructions == 1, type.Name + " resend retains the same sister");
            }
            manager.destroyed = true;
            Check(SpawnType(type) == null && constructions == 1, type.Name + " refuses a destroyed manager");
        }
        Reset();
        foreach (var type in new[] { typeof(HandBase), typeof(Hand), typeof(SecondaryHand), typeof(Eye) })
            Check(SpawnType(type) == null && constructions == 0, type.Name + " stays on its Giant-taking constructor path");
        int beforeOrdinary = classReads;
        var tick = SpawnType(typeof(MamaTick)); var queen = SpawnType(typeof(Queen));
        Check(tick is MamaTick && queen is Queen && classReads == beforeOrdinary,
            $"Mama Tick and Queen bodies retain ordinary creation with no owner lookup tick={tick != null} queen={queen != null} attempts={constructions} destroys={destroys} init={initialized?.GetType().Name} reads={classReads-beforeOrdinary}");
    }

    public static void Run(bool benchmark)
    {
        Install();
        if (benchmark)
        {
            MeasureHostParts();
            return;
        }
        BeholderChecks(); DeferredChecks(); TombstoneChecks(); ManagerChecks(); DeliveryChecks();
        Console.WriteLine($"BOSS REPLICA OWNERS {(failed == 0 ? "PASS" : "FAIL")} {passed}/{passed+failed}");
        if (failed != 0) throw new Exception($"{failed} boss replica checks failed");
    }
}
