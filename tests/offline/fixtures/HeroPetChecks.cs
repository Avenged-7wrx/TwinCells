using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using dc.en;
using Entity = dc.Entity;
using Level = dc.pr.Level;
using Team = dc.tool.Team;
using Type = System.Type;

// K1 (crash-risk engineering review): the hero's own pets (S_Cat, S_LilStaphy, S_ProtectorMushroom, all
// dc.en.pet.PetMob) and the other hero item actor of the same kind (Decoy) are never host-owned sync mobs, on
// either peer. The fixture supplies only proxy fields (managed tables), the native Mob.lockAiS / unlockAi /
// aiLocked calls, the boss test and the two NetNode sends it records. Everything it checks runs in the built
// TwinCells.dll: IsSyncMob with its by-type cache, Hook_Mob_preUpdate, Hook_Mob_queueAttack, Hook_Mob_onDie,
// Hook_Level_registerEntity with the host HP scaling, the host registry builder and the replica constructor
// resolver. A test process has no HashLink heap, socket or game loop.
public static class HeroPetChecks
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static readonly Harmony patches = new("TwinCells.Offline.HeroPets");
    private static readonly Type ms = typeof(NetNode).Assembly.GetType(
        "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization", true)!;
    private static readonly Type session = typeof(NetNode).Assembly.GetType("DeadCellsMultiplayerMod.LobbySession", true)!;
    private static readonly object receiver = RuntimeHelpers.GetUninitializedObject(ms);
    private static readonly Type[] HeroItemActors =
        { typeof(dc.en.mob.S_Cat), typeof(dc.en.mob.S_LilStaphy), typeof(dc.en.mob.S_ProtectorMushroom), typeof(dc.en.mob.Decoy) };
    private static readonly Type Enemy = typeof(dc.en.mob.Zombie);

    private static int passed, failed;
    private static Level level = null!;
    private static Team teamMob = null!, teamHero = null!;
    private static NetNode net = null!;
    private static readonly Dictionary<Mob, int> lockCalls = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<Mob> aiLocked = new(ReferenceEqualityComparer.Instance);
    private static readonly List<int> sentDies = new();
    private static double lastLockSeconds;

    // ---- proxy fields as managed tables (the MobDrawNative technique) ----
    private static class Fields<T>
    {
        private static readonly ConditionalWeakTable<object, Dictionary<string, T>> values = new();
        public static T Get(object owner, string name) =>
            values.TryGetValue(owner, out var row) && row.TryGetValue(name, out var value) ? value : default!;
        public static void Set(object owner, T value, string name) => values.GetOrCreateValue(owner)[name] = value;
    }

    public static IEnumerable<CodeInstruction> FieldBody(MethodBase __originalMethod)
    {
        var method = (MethodInfo)__originalMethod;
        bool get = method.Name.StartsWith("get_", StringComparison.Ordinal);
        var value = get ? method.ReturnType : method.GetParameters()[0].ParameterType;
        var storage = typeof(Fields<>).MakeGenericType(value);
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        if (!get) yield return new CodeInstruction(OpCodes.Ldarg_1);
        yield return new CodeInstruction(OpCodes.Ldstr, method.Name.Substring(4));
        yield return new CodeInstruction(OpCodes.Call, storage.GetMethod(get ? "Get" : "Set")!);
        yield return new CodeInstruction(OpCodes.Ret);
    }

    private static void FieldsOn(Type type, string names)
    {
        var transpiler = new HarmonyMethod(typeof(HeroPetChecks), nameof(FieldBody));
        foreach (var name in names.Split(' '))
            foreach (var method in (type.GetProperty(name) ?? throw new MissingMemberException(type.Name, name)).GetAccessors(true))
                patches.Patch(method, transpiler: transpiler);
    }

    private static void Replace(Type type, string method, string prefix, Type[]? args = null)
    {
        var target = args == null ? type.GetMethod(method, Any) : type.GetMethod(method, Any, null, args, null);
        if (target == null) throw new MissingMethodException(type.Name, method);
        patches.Patch(target, new HarmonyMethod(typeof(HeroPetChecks), prefix));
    }

    public static bool LockAi(Mob __instance, double __0)
    {
        lockCalls[__instance] = lockCalls.GetValueOrDefault(__instance) + 1;
        lastLockSeconds = __0;
        aiLocked.Add(__instance);
        return false;
    }
    public static bool UnlockAi(Mob __instance) { aiLocked.Remove(__instance); return false; }
    public static bool AiLocked(Mob __instance, ref bool __result) { __result = aiLocked.Contains(__instance); return false; }
    public static bool ReadRoom(ref dc.level.Room __result) { __result = Blank<dc.level.Room>(); __result.id = 1; return false; }
    public static bool Pointer(object __instance, ref nint __result) { __result = RuntimeHelpers.GetHashCode(__instance); return false; }
    public static bool Skip() => false;
    public static bool NotBoss(ref bool __result) { __result = false; return false; }
    public static bool Signature(Mob __0, ref string __result) { __result = "0|" + __0.GetType().Name; return false; }
    public static bool RecordDie(int __0) { sentDies.Add(__0); return false; }

    private static void Install()
    {
        FieldsOn(typeof(Entity), "__uid cx cy xr yr dir life maxLife destroyed onDieDone initDone visible isOnScreen isOutOfGame lastOutOfGame onScreenRecent _level _team spr");
        Replace(typeof(HaxeProxy.Runtime.HaxeProxyBase), "get_HashlinkPointer", nameof(Pointer));
        FieldsOn(typeof(Mob), "elite type loots hidden queuedSkill queuedOldSkill aTarget nemesisTarget");
        FieldsOn(typeof(Level), "__uid map teamMob teamHero");
        FieldsOn(typeof(dc.level.Room), "id");
        Replace(typeof(dc.level.LevelMap), "getRoomAt", nameof(ReadRoom));
        FieldsOn(typeof(dc.tool.skill.OldSkill), "owner id");
        Replace(typeof(Mob), "lockAiS", nameof(LockAi));
        Replace(typeof(Mob), "unlockAi", nameof(UnlockAi));
        Replace(typeof(Mob), "aiLocked", nameof(AiLocked));
        Replace(typeof(Mob), "getChargingOldSkill", nameof(Skip));
        Replace(typeof(Mob), "getChargingNewSkill", nameof(Skip));
        Replace(typeof(Entity), "initLife", nameof(Skip));
        Replace(ms.Assembly.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers", true)!, "IsBossMob", nameof(NotBoss));
        Replace(ms, "BuildMobStateTypeSignature", nameof(Signature));
        Replace(typeof(NetNode), "SendMobDie", nameof(RecordDie));
        // M2 BETA1 B1: m2-sl5 hands BossHpScaling.ScaleForMultiplayer to the co-op difficulty scaler unless
        // TC_DIFFICULTY_DISABLE=1, and that scaler needs a difficulty run and native life writes this process does not
        // have (its own replay is the difficulty runtime suite of Run-OfflineTests.ps1). The fixture reads the switch
        // table with that switch on, as the shipped SwitchTable.Read does, so registerEntity keeps the legacy scaling the
        // host checks below pin: x1.5 for the enemy with one client, none for the hero's pets.
        var moduleRun = ms.Assembly.GetType("TwinCells.Platform.ModuleHost", true)!.GetField("s_run", Any)!;
        var run = RuntimeHelpers.GetUninitializedObject(moduleRun.FieldType);
        var read = ms.Assembly.GetType("TwinCells.Platform.SwitchTable", true)!.GetMethods(Any)
            .Single(m => m.Name == "Read" && m.GetParameters().Length == 1);
        moduleRun.FieldType.GetField("Switches", Any)!.SetValue(run,
            read.Invoke(null, new object[] { (Func<string, string?>)(key => key == "TC_DIFFICULTY_DISABLE" ? "1" : null) }));
        moduleRun.SetValue(null, run);
    }

    private static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static FieldInfo Field(string name) => ms.GetField(name, Any) ?? throw new MissingFieldException(ms.Name, name);
    private static object? Static(string name) => Field(name).GetValue(null);
    private static object? Call(string name, params object?[] args) =>
        (ms.GetMethod(name, Any) ?? throw new MissingMethodException(ms.Name, name)).Invoke(receiver, args);

    private static void Setup(string role, int connectedClients = 0)
    {
        foreach (var name in new[] { "IdToMob", "MobToId", "trackedMobIndices", "clientMobTargets" })
            ((IDictionary)Static(name)!).Clear();
        ((IList)Static("trackedMobs")!).Clear();
        foreach (var name in new[] { "clientAiLockedMobs", "clientActiveNetworkAttackMobs", "clientPendingSuppressedMobDies" })
            Static(name)!.GetType().GetMethod("Clear")!.Invoke(Static(name), null);
        lockCalls.Clear(); aiLocked.Clear(); sentDies.Clear(); lastLockSeconds = 0;
        level = Blank<Level>();
        teamMob = Blank<Team>(); teamHero = Blank<Team>();
        level.teamMob = teamMob; level.teamHero = teamHero;
        Field("currentLevel").SetValue(null, level);
        Field("s_levelIdentityToken").SetValue(null, 7);
        Field("s_levelIdentityReady").SetValue(null, true);
        net = Blank<NetNode>();
        var node = typeof(NetNode);
        node.GetField("ID", Any)!.SetValue(net, role == "Host" ? 1 : 2);
        node.GetField("_role", Any)!.SetValue(net, Enum.Parse(node.Assembly.GetType("NetRole", true)!, role));
        node.GetField("_useSteamTransport", Any)!.SetValue(net, true); // IsAlive without a socket or SDK
        node.GetField("_cts", Any)!.SetValue(net, new CancellationTokenSource());
        node.GetField("_sync", Any)!.SetValue(net, new object());
        node.GetField("_connectedClientCount", Any)!.SetValue(net, connectedClients);
        session.GetProperty("NetRef", Any)!.SetValue(null, net);
    }

    private static Mob NewMob(Type type, Team team)
    {
        var mob = (Mob)RuntimeHelpers.GetUninitializedObject(type);
        mob._level = level;
        mob._team = team;
        mob.life = mob.maxLife = 100;
        mob.cx = 4; mob.cy = 6; mob.xr = .5; mob.yr = 1;
        mob.visible = mob.isOnScreen = true;
        return mob;
    }

    private static bool IsSync(Mob mob) => (bool)Call("IsSyncMob", mob)!;
    private static bool ByType(Mob mob) => (bool)Call("IsSyncMobByType", mob)!;
    private static bool Tracked(Mob mob) => ((IList)Static("trackedMobs")!).Cast<object>().Any(m => ReferenceEquals(m, mob));
    private static bool HasNetId(Mob mob) => ((IDictionary)Static("MobToId")!).Keys.Cast<object>().Any(m => ReferenceEquals(m, mob));
    private static bool InSet(string name, Mob mob) => (bool)Static(name)!.GetType().GetMethod("Contains")!.Invoke(Static(name), new object[] { mob })!;

    private static int PreUpdate(Mob mob)
    {
        int calls = 0;
        Hook_Mob.orig_preUpdate orig = m => { if (ReferenceEquals(m, mob)) calls++; };
        Call("Hook_Mob_preUpdate", orig, mob);
        return calls;
    }
    private static int QueueAttack(Mob mob)
    {
        int calls = 0;
        var skill = Blank<dc.tool.skill.OldMobSkill>();
        Hook_Mob.orig_queueAttack orig = (m, a, r, d) => { if (ReferenceEquals(m, mob)) calls++; };
        Call("Hook_Mob_queueAttack", orig, mob, skill, false, null);
        return calls;
    }
    private static int OnDie(Mob mob)
    {
        int calls = 0;
        Hook_Mob.orig_onDie orig = m => { if (ReferenceEquals(m, mob)) calls++; };
        Call("Hook_Mob_onDie", orig, mob);
        return calls;
    }
    private static int RegisterEntity(Mob mob)
    {
        int calls = 0;
        dc.pr.Hook_Level.orig_registerEntity orig = (l, e) => { if (ReferenceEquals(e, mob)) calls++; };
        Call("Hook_Level_registerEntity", orig, level, mob);
        return calls;
    }
    private static int RegistryEntries()
    {
        var entries = new List<NetNode.MobRegistryEntry>();
        lock (Static("Sync")!) Call("BuildHostMobRegistryEntriesLocked", 7, entries);
        return entries.Count;
    }

    private static void Check(string name, bool ok, string detail)
    {
        if (ok) { passed++; Console.WriteLine($"PASS {name}: {detail}"); }
        else { failed++; Console.WriteLine($"FAIL {name}: {detail}"); }
    }

    // OptClient binds this compiler-made closure by name (parts/20-Opt/OptClient.cs:192) and OptHost's A1 replica calls
    // IsSyncMobByType for every non-hostile mob: the rule must live in that closure, and its name must not move.
    private static void ClosureName()
    {
        var c = ms.GetNestedType("<>c", BindingFlags.NonPublic);
        var lambda = c?.GetMethod("<IsSyncMobByType>b__660_0", Any);
        Check("by-type closure keeps its pinned name", lambda != null && lambda.ReturnType == typeof(bool) &&
            lambda.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(Type) }),
            lambda == null ? "MobsSynchronization+<>c::<IsSyncMobByType>b__660_0 missing" : "MobsSynchronization+<>c::<IsSyncMobByType>b__660_0 Boolean(Type)");
    }

    // Every concrete GameProxy Mob type through the built by-type cache: only the hero item actors change.
    private static void TypeTable()
    {
        Setup("Client");
        var excluded = new List<string>();
        int matched = 0, total = 0;
        foreach (var t in typeof(Mob).Assembly.GetTypes().Where(t => !t.IsAbstract && typeof(Mob).IsAssignableFrom(t)).OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            total++;
            var name = t.FullName ?? t.Name;
            bool byName = name.Contains("dc.en.boss.", StringComparison.OrdinalIgnoreCase) || name.Contains(".boss.", StringComparison.OrdinalIgnoreCase) ||
                          name.Contains("dc.en.mob.", StringComparison.Ordinal) || name.Contains(".Mob", StringComparison.Ordinal) || name.Contains(".mob.", StringComparison.Ordinal);
            bool verdict = ByType(NewMob(t, teamHero));
            if (verdict) matched++;
            if (byName && !verdict) excluded.Add(t.Name);
            if (!byName && verdict) excluded.Add("+" + t.Name);
        }
        var expected = HeroItemActors.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
        excluded.Sort(StringComparer.Ordinal);
        Check("by-type verdict changes only for hero item actors", excluded.SequenceEqual(expected),
            $"types={total} syncByType={matched} excluded=[{string.Join(",", excluded)}] expected=[{string.Join(",", expected)}]");
        var pets = typeof(Mob).Assembly.GetTypes().Where(t => !t.IsAbstract && typeof(dc.en.pet.PetMob).IsAssignableFrom(t) && t != typeof(dc.en.pet.PetMob))
            .Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Check("every concrete PetMob is a hero item actor", pets.Count == 3 && pets.All(expected.Contains), $"PetMob subclasses=[{string.Join(",", pets)}]");
    }

    // Host pets today: the client cannot build a replica of any hero item actor (its constructor needs the owner and
    // the item), so the host's registration of them never reaches the second player.
    private static void ReplicaConstructors()
    {
        var resolve = ms.GetMethod("ResolveMobReplicaConstructor", Any)!;
        var rows = HeroItemActors.Select(t => t.Name + "=" + (resolve.Invoke(null, new object[] { t }) == null ? "none" : "ctor")).ToList();
        var enemy = resolve.Invoke(null, new object[] { Enemy }) != null;
        Check("client has no replica constructor for host pets", rows.All(r => r.EndsWith("=none", StringComparison.Ordinal)) && enemy,
            string.Join(" ", rows) + $" {Enemy.Name}={(enemy ? "ctor" : "none")}");

        // Every class that no row can show on the guest's PC. The actors of a hero stay his. The giant's parts come from the roster of the encounter. The
        // game bears a FlyingCrow and a ShopMimic for the hero of its own PC. Nothing in the pinned bytecode constructs a CastleFly or an EliteSideKick
        // (#27720 and #6825 have no caller, and Mob.create #5077 refuses the second). Any other name here is an enemy that the guest cannot see.
        var unbuildable = typeof(Mob).Assembly.GetTypes().Where(t => !t.IsAbstract && typeof(Mob).IsAssignableFrom(t) && resolve.Invoke(null, new object[] { t }) == null)
            .Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        string[] known = { "AdeleScytheGhost", "CastleFly", "Decoy", "EliteSideKick", "Eye", "FlyingCrow", "Hand", "HandBase", "PetMob", "S_Cat", "S_LilStaphy",
            "S_ProtectorMushroom", "SecondaryHand", "ShopMimic" };
        Check("every other enemy can be built from a row", unbuildable.SequenceEqual(known), $"[{string.Join(",", unbuildable)}]");
    }

    private static void ClientPet(Type type)
    {
        Setup("Client");
        var pet = NewMob(type, teamHero);
        bool sync = IsSync(pet);
        // OptHost A1's fast verdict: destroyed/level/hostile from slots, then the real IsSyncMobByType.
        var verdict = OptHostRules.SyncMob(false, 1, false);
        bool fast = verdict == OptHostRules.SyncVerdict.ByType ? ByType(pet) : OptHostRules.SyncValue(verdict);
        Check($"client {type.Name}: not a sync mob, A1 replica agrees", !sync && fast == sync, $"IsSyncMob={sync} A1fast={fast}");

        int pre = PreUpdate(pet);
        Check($"client {type.Name}: preUpdate leaves the AI to the client", pre == 1 && lockCalls.GetValueOrDefault(pet) == 0 &&
            !InSet("clientAiLockedMobs", pet) && !Tracked(pet),
            $"orig={pre} lockAiS={lockCalls.GetValueOrDefault(pet)} seconds={lastLockSeconds} locked={InSet("clientAiLockedMobs", pet)} tracked={Tracked(pet)}");

        int queued = QueueAttack(pet);
        Check($"client {type.Name}: queueAttack reaches the game", queued == 1, $"orig={queued}");

        pet.life = 0;
        int died = OnDie(pet);
        Check($"client {type.Name}: onDie runs", died == 1 && pet.life == 0 && !InSet("clientPendingSuppressedMobDies", pet),
            $"orig={died} life={pet.life} suppressed={InSet("clientPendingSuppressedMobDies", pet)}");
    }

    // Check both 109 registry paths. Only a syncable local can be a candidate, even
    // if a host supplies the exact spawn identity of the client's own pet.
    private static void ClientPetRegistry(Type type, bool enemy = false, bool legacy = false)
    {
        Setup("Client");
        typeof(NetNode).GetField("LegacyMobRegistry", Any)!.SetValue(net, legacy);
        level.map = Blank<dc.level.LevelMap>();
        var pet = NewMob(type, enemy ? teamMob : teamHero);
        int id = enemy ? 41 : 42;
        string signature = (legacy ? "" : type.Name) + "|" + type.Name;
        lock (Static("Sync")!)
        {
            if (IsSync(pet))
            {
                ((IList)Static("trackedMobs")!).Add(pet);
                ((IDictionary)Static("trackedMobIndices")!)[pet] = 0;
            }
        }
        if (!legacy)
        {
            lock (Static("Sync")!)
            {
                Call("ObserveMobRegistrationLocked", level, pet);
                Call("IndexPublishedSpawnLocked", id, signature, new NetNode.MobSpawn(1,pet.cx,pet.cy,1,type.Name,null));
            }
        }
        object?[] args = { id, signature, (pet.cx + pet.xr) * 24, (pet.cy + pet.yr) * 24, null, null, null };
        bool bound;
        lock (Static("Sync")!)
            bound = (bool)ms.GetMethod("TryBindUnboundMobByTypeAndSpawnLocked", Any, null,
                new[] { typeof(int), typeof(string), typeof(double), typeof(double), typeof(HashSet<Mob>), typeof(Mob).MakeByRefType(), typeof(bool).MakeByRefType() }, null)!
                .Invoke(null, args)!;
        if (enemy)
            Check($"client {type.Name} legacy={legacy}: MOBREG still binds an unbound enemy", bound && ReferenceEquals(args[5], pet) && HasNetId(pet),
                $"bound={bound} toLocal={ReferenceEquals(args[5], pet)} netId={HasNetId(pet)}");
        else
            Check($"client {type.Name} legacy={legacy}: a host MOBREG cannot take over the client's own pet", !bound && !HasNetId(pet),
                $"bound={bound} toOwnPet={ReferenceEquals(args[5], pet)} netId={HasNetId(pet)}");
    }

    // Unchanged: an enemy, and a PetMob on the mob team, stay host-owned replicas on the client.
    private static void ClientEnemy(Type type, string label)
    {
        Setup("Client");
        var mob = NewMob(type, teamMob);
        bool sync = IsSync(mob);
        int pre = PreUpdate(mob);
        int queued = QueueAttack(mob);
        mob.life = 0;
        int died = OnDie(mob);
        Check($"client {label}: still a locked host replica", sync && pre == 1 && lockCalls.GetValueOrDefault(mob) == 1 && lastLockSeconds >= 99999 &&
            queued == 0 && died == 0 && mob.life >= 1,
            $"IsSyncMob={sync} orig={pre} lockAiS={lockCalls.GetValueOrDefault(mob)}({lastLockSeconds}) queueAttack={queued} onDie={died} life={mob.life}");
    }

    private static void HostPet(Type type)
    {
        Setup("Host", connectedClients: 1);
        var pet = NewMob(type, teamHero);
        int registered = RegisterEntity(pet);
        int pre = PreUpdate(pet);
        int entries = RegistryEntries();
        Check($"host {type.Name}: not registered, scaled or advertised", registered == 1 && pre == 1 && pet.maxLife == 100 && !Tracked(pet) &&
            !HasNetId(pet) && entries == 0 && lockCalls.GetValueOrDefault(pet) == 0,
            $"orig={registered}/{pre} maxLife={pet.maxLife} tracked={Tracked(pet)} netId={HasNetId(pet)} MOBREG entries={entries} lockAiS={lockCalls.GetValueOrDefault(pet)}");
        pet.life = 0;
        int died = OnDie(pet);
        Check($"host {type.Name}: dies locally without MOBDIE", died == 1 && sentDies.Count == 0, $"orig={died} MOBDIE={sentDies.Count}");
    }

    private static void HostEnemy()
    {
        Setup("Host", connectedClients: 1);
        var mob = NewMob(Enemy, teamMob);
        // (Its preUpdate is not driven here: the host target pass after orig needs the running game's hero.)
        int registered = RegisterEntity(mob);
        mob.initDone = true; // Entity.init #783 op 26, after registration and before publication.
        int entries = RegistryEntries();
        bool tracked = Tracked(mob), id = HasNetId(mob);
        int maxLife = mob.maxLife;
        mob.life = 0;
        int died = OnDie(mob);
        Check($"host {Enemy.Name}: still registered, scaled, advertised and announced", registered == 1 && tracked && id &&
            maxLife == 150 && entries == 1 && died == 1 && sentDies.Count == 1,
            $"orig={registered}/{died} tracked={tracked} netId={id} maxLife={maxLife} MOBREG entries={entries} MOBDIE={sentDies.Count}");
    }

    public static int Run()
    {
        Install();
        if (!MultiplayerSettingsStorage.EnableMobsSync) throw new InvalidOperationException("mob sync setting is off in the private settings root");
        ClosureName();
        TypeTable();
        ReplicaConstructors();
        foreach (var type in HeroItemActors) ClientPet(type);
        ClientPetRegistry(typeof(dc.en.mob.S_ProtectorMushroom));
        ClientPetRegistry(Enemy, enemy: true);
        ClientPetRegistry(typeof(dc.en.mob.S_ProtectorMushroom), legacy: true);
        ClientPetRegistry(Enemy, enemy: true, legacy: true);
        ClientEnemy(Enemy, Enemy.Name);
        ClientEnemy(typeof(dc.en.mob.S_Cat), "S_Cat on the mob team");
        foreach (var type in HeroItemActors) HostPet(type);
        HostEnemy();
        Console.WriteLine($"HERO-PETS pass={passed} fail={failed}");
        return failed;
    }
}
