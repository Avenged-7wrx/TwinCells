using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using HaxeProxy.Runtime;
using Serilog;
using dc.en;
using dc.level;
using dc.pr;
using dc.tool.atk;
using Mob = dc.en.Mob;
using RoomLink = Hashlink.Virtuals.virtual_contentClue_doorId_id_map_;
using Hook_Mob = dc.en.Hook_Mob;
using ArrayObj = dc.hl.types.ArrayObj;
using Skill = dc.tool.skill.OldMobSkill;
using TriggeredDoor = dc.en.inter.door.TriggeredDoor;

// NET13-XFIXB (audit X8, X9, X10). The two seats of SeparatedRooms stand on one floor whose rooms are full of enemies. World
// controls, registries, ids, manifests, bindings and the hooks around a native strike and death are the product's own. Only native
// bodies are stand-ins: a strike that takes HP, a death that drops loot, the lock of an enemy's brain, the constructor of a replica.
// New product members are read by reflection, so the rows also run against an older build and fail there.
public static partial class ChallengeSeedJoin
{
    // ---- one process per seat ----
    // ChallengeSeedJoin swaps the static fields of the registry. Its collections are created once, so their content is swapped here.
    static readonly FieldInfo[] RegistryTables = Mobs.GetFields(Static | BindingFlags.DeclaredOnly)
        .Where(f => f.IsInitOnly && f.FieldType.GetInterfaces().Any(IsCollection) && !f.FieldType.Name.StartsWith("Concurrent", StringComparison.Ordinal) && !f.FieldType.IsArray).ToArray();
    static readonly FieldInfo[] RoomState = new[] { "Rooms", "Turn", "RoomsNet", "NextRoomSweep" }.Select(n => Csf.GetField(n, Static)).Where(f => f != null).Select(f => f!).ToArray();
    static readonly Dictionary<Peer, (object[][] Tables, object?[] Rooms)> tablesOf = new();
    static object?[] roomInitial = null!;
    static Peer? tableOwner;
    static bool IsCollection(Type t) => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(ICollection<>);
    static object[] TakeAll<T>(ICollection<T> set) { var all = set.Select(x => (object)x!).ToArray(); set.Clear(); return all; }
    static void PutAll<T>(ICollection<T> set, object[] all) { foreach (var x in all) set.Add((T)x); }
    static object? OnTable(string how, FieldInfo f, params object[] more)
    {
        var kind = f.FieldType.GetInterfaces().First(IsCollection).GetGenericArguments()[0];
        return typeof(ChallengeSeedJoin).GetMethod(how, Static)!.MakeGenericMethod(kind).Invoke(null, new[] { f.GetValue(null)! }.Concat(more).ToArray());
    }
    static void SwapTables(Peer peer)
    {
        if (ReferenceEquals(tableOwner, peer)) return;
        var taken = RegistryTables.Select(f => (object[])OnTable(nameof(TakeAll), f)!).ToArray();
        if (tableOwner != null) tablesOf[tableOwner] = (taken, RoomState.Select(f => f.GetValue(null)).ToArray());
        tableOwner = peer;
        if (tablesOf.TryGetValue(peer, out var own))
        {
            for (int i = 0; i < RegistryTables.Length; i++) OnTable(nameof(PutAll), RegistryTables[i], (object)own.Tables[i]);
            for (int i = 0; i < RoomState.Length; i++) RoomState[i].SetValue(null, own.Rooms[i]);
        }
        else foreach (var f in RoomState) FreshState(f);
    }
    static void FreshState(FieldInfo f) => f.SetValue(null, f.FieldType.IsValueType || f.FieldType.Name.StartsWith("Dictionary", StringComparison.Ordinal) ? Activator.CreateInstance(f.FieldType) : null);

    // ---- native stand-ins ----
    static object mobHooks = null!;
    static readonly dc.tool.Team Enemies = Blank<dc.tool.Team>();
    static int uid = 1000, replicasBuilt;
    static readonly List<(bool Host, string Name)> drops = new();
    static readonly List<string> loose = new();
    static readonly HashSet<Mob> queued = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<Mob, int> thinks = new(ReferenceEqualityComparer.Instance);
    static string Name(object mob) => Get<string>(mob, "name") ?? mob.GetType().Name;

    static T NewEnemy<T>(Level level, string name, double x, double y, int life = 100, bool elite = false) where T : Mob => (T)NewEnemy(typeof(T), level, name, x, y, life, elite);
    static Mob NewEnemy(Type type, Level level, string name, double x, double y, int life = 100, bool elite = false)
    {
        var mob = (Mob)RuntimeHelpers.GetUninitializedObject(type);
        Set(mob, name, "name"); Set(mob, ++uid, "__uid");
        mob._level = level; mob._team = Enemies; mob.type = Text(type.Name); mob.elite = elite;
        mob.cx = (int)x; mob.cy = (int)y; mob.xr = x - (int)x; mob.yr = y - (int)y;
        mob.life = mob.maxLife = savedHealth != 0 ? savedHealth : life; mob.initDone = mob.visible = true; mob.isOnScreen = true;
        mob.loots = Items(new object(), new object());
        AddTo(level, "entities", mob); AddTo(level, "savedEntities", mob);
        // Mob.init (#978) of the host is hooked: his game scales each enemy that it builds. A guest has no such hook.
        if (difficulty != null && current!.Host) Difficulty.GetMethod("ScaleHealth", Static)!.Invoke(null, new object[] { mob, false });
        return mob;
    }
    static void AddTo(Level level, string list, object item)
    {
        var array = Get<ArrayObj>(level, list);
        if (array == null) Set(level, array = Items(), list);
        array.push(item);
    }
    static List<object> All(ArrayObj? array) => array == null ? new() : Enumerable.Range(0, array.length).Select(i => (object)array.getDyn(i)).ToList();
    static IEnumerable<Mob> Living(Level level) => All(level.entities).OfType<Mob>().Where(m => !m.destroyed && m.life > 0);
    static string Roll(Level level) => string.Join(",", Living(level).Select(Name).OrderBy(n => n, StringComparer.Ordinal));

    public static bool ArrayPush(ArrayObj __instance, object __0, ref int __result)
    {
        // A length write alone cannot install the VM array created by Items().
        if (!Get<bool>(__instance, "vmBacking"))
            throw new InvalidOperationException("ArrayObj has no VM backing (#52:2)");
        int n = __instance.length;
        Set(__instance, __0, "item:" + n);
        __result = __instance.length = n + 1;
        return false;
    }
    public static bool ArraySet(ArrayObj __instance, int __0, object? __1) { Set(__instance, __1, "item:" + __0); return false; }
    public static bool ArrayPop(ArrayObj __instance, ref object? __result)
    { int n = __instance.length - 1; __result = Get<object>(__instance, "item:" + n); __instance.length = n; return false; }
    public static bool ArrayRemove(ArrayObj __instance, object __0, ref bool __result)
    {
        int n = __instance.length, at = -1;
        for (int i = 0; i < n && at < 0; i++) if (ReferenceEquals(Get<object>(__instance, "item:" + i), __0)) at = i;
        if (__result = at >= 0)
        {
            for (int i = at; i < n - 1; i++) Set(__instance, Get<object>(__instance, "item:" + (i + 1)), "item:" + i);
            __instance.length = n - 1;
        }
        return false;
    }
    public static bool MobDies(Mob __instance) { Mobs.GetMethod("Hook_Mob_onDie", Static)!.Invoke(null, new object[] { (Hook_Mob.orig_onDie)NativeDeath, __instance }); return false; }
    static void NativeDeath(Mob mob)
    {
        if (mob.onDieDone) return;
        drops.Add((current!.Host, Name(mob)));
        mob.onDieDone = true;
        mob.destroy();
    }
    public static bool MobDestroyed(Mob __instance) { __instance.destroyed = true; return false; }
    public static bool LevelDrops(Level __instance, int __0, int __1, ArrayObj __2)
    { loose.Add((current!.Host ? "host " : "guest ") + __0 + ":" + __1 + " x" + __2.length); return false; }
    public static bool LockAi(Mob __instance, double __0) { Set(__instance, __0, "ailock"); return false; }
    public static bool UnlockAi(Mob __instance) { Set(__instance, 0.0, "ailock"); return false; }
    public static bool AiLock(Mob __instance, ref double __result) { __result = Get<double>(__instance, "ailock"); return false; }
    public static bool AiLocked(Mob __instance, ref bool __result) { __result = Get<double>(__instance, "ailock") > 0; return false; }
    public static bool Affected(object __instance, int __0, ref bool __result) { __result = Get<HashSet<int>>(__instance, "affects")?.Contains(__0) == true; return false; }
    public static bool AffectGone(object __instance, int __0) { Get<HashSet<int>>(__instance, "affects")?.Remove(__0); return false; }
    public static bool Placed(dc.Entity __instance, int __0, int __1, double? __2, double? __3)
    { __instance.cx = __0; __instance.cy = __1; __instance.xr = __2 ?? .5; __instance.yr = __3 ?? 1; return false; }
    // Fugitive.dropDown (#20204) also wakes the other one of the pair.
    public static bool DropsDown(dc.en.mob.Fugitive __instance) { __instance.hasGravity = true; dropped.Add(Name(__instance)); return false; }
    static readonly List<string> dropped = new();
    public static bool False(ref bool __result) { __result = false; return false; }
    public static bool Empty(ref string __result) { __result = ""; return false; }
    static readonly ConditionalWeakTable<LevelMap, Room> roomOf = new();
    public static bool OneRoom(LevelMap __instance, ref Room __result) { __result = roomOf.GetValue(__instance, _ => Blank<Room>()); return false; }
    public static bool MainClass(ref dc._Main __result) { __result = Blank<dc._Main>(); return false; }
    static int mobsLeft;
    public static bool MobsLeft(ref int __result) { __result = mobsLeft; return false; }
    public static bool OpenFast(object __instance) { Set(__instance, true, "opened"); return false; }
    static string? broken; // the constructor of this class fails
    // The product decides which class it can build from a row.
    public static bool Replica(string? __0, double __1, double __2, ref Mob? __result, ref bool __3)
    {
        __3 = false; __result = null;
        var kind = __0!.Split('|').Last();
        if (kind == broken || Mobs.GetMethod("ResolveMobRuntimeType", Static)!.Invoke(null, new object[] { kind }) is not Type type ||
            Mobs.GetMethod("ResolveMobReplicaConstructor", Static)!.Invoke(null, new object[] { type }) == null) return false;
        replicasBuilt++;
        __result = NewEnemy(type, current!.Hero._level, "replica of " + kind, __1 / 24, __2 / 24);
        return false;
    }

    // Entity.applyAttackResult (#852): life falls, the enemy may prevent its death, onDamage, and onDie at zero life.
    static void Strike(Peer seat, Mob mob, int damage, object? source = null)
    {
        Use(seat);
        if (mob.destroyed || mob.life <= 0) return;
        var attack = Blank<AttackData>();
        Set(attack, source ?? seat.Hero, "source"); attack.finalDmg = attack.inflictedDmg = damage; attack.rawFinalDmg = damage;
        void Native(AttackData a, dc.Entity target)
        {
            var m = (Mob)target;
            int before = m.life;
            m.life = before - damage;
            CallOn(mobHooks, "Hook_Mob_beforeTryToPreventDeath", (Hook_Mob.orig_beforeTryToPreventDeath)((_, _, _) => { }), m, a, (double)before);
            CallOn(mobHooks, "Hook_Mob_onDamage", (Hook_Mob.orig_onDamage)((_, _) => { }), m, a);
            if (m.life <= 0) m.onDie();
        }
        // Beta 1.2 has no such class. Its strikes go straight to the native body.
        if (Mod.GetType(Mobs.Namespace + ".GuestStrikes")?.GetMethod("Run", Static) is { } strikes)
            strikes.Invoke(null, new object[] { (dc.tool.atk.Hook__AttackUtils.orig_hit)Native, attack, mob, seat.Net });
        else Native(attack, mob);
    }
    static bool Attacks(Peer seat, Mob mob)
    {
        Use(seat); queued.Remove(mob);
        CallOn(mobHooks, "Hook_Mob_queueAttack", (Hook_Mob.orig_queueAttack)((m, _, _, _) => queued.Add(m)), mob, Blank<Skill>(), false, null);
        return queued.Contains(mob);
    }
    // OptClient (part 20) serves a locked, tracked enemy without the hook: items 5 to 7 of OptClientRules. Its brain stays locked then.
    static bool OptClientSkips(Level level, Mob mob)
    {
        bool Has(string table) => ((IEnumerable)StaticField(Mobs, table)!).Cast<object>().Any(x => ReferenceEquals(x is DictionaryEntry e ? e.Key : x, mob));
        return ReferenceEquals(StaticField(Mobs, "currentLevel"), level) && Has("trackedMobs") && Has("clientAiLockedMobs") && !Has("clientActiveNetworkAttackMobs");
    }
    // One native update of every enemy in the room this seat stands in, then the garbage collection of Level.update.
    static void LiveOn(Peer seat)
    {
        Use(seat);
        var level = seat.Hero._level;
        foreach (var mob in Living(level).ToArray())
            if (!seat.Host && !OptClientSkips(level, mob))
                CallOn(mobHooks, "Hook_Mob_preUpdate", (Hook_Mob.orig_preUpdate)(m => { if (Get<double>(m, "ailock") <= 0) thinks[m] = thinks.GetValueOrDefault(m) + 1; }), mob);
        foreach (var gone in All(level.entities).OfType<Mob>().Where(m => m.destroyed).ToArray())
        {
            Mobs.GetMethod("Hook_Level_unregisterEntity", Static)!.Invoke(null, new object[] { (Hook_Level.orig_unregisterEntity)((l, e) => { l.entities.remove(e); l.savedEntities.remove(e); }), level, gone });
        }
    }
    static void Play(int ms) { for (int t = 0; t < ms; t += 50) { Step(50); LiveOn(apartGuest); LiveOn(apartHost); } }
    static bool Thinks(Mob mob) { int before = thinks.GetValueOrDefault(mob); LiveOn(apartGuest); return thinks.GetValueOrDefault(mob) > before; }

    static void InstallEnemies()
    {
        Properties(typeof(dc.Entity), "xr yr dir maxLife onDieDone isOnScreen isOutOfGame lastOutOfGame onScreenRecent _team parent __uid hasGravity initDone dx dy bdx bdy cd oldLife lifeBar fallStartY");
        Properties(typeof(dc.tool.Cooldown), "fastCheck");
        Stub(typeof(dc.haxe.ds.IntMap).GetMethod("exists"), nameof(Marked));
        Stub(typeof(dc.Entity).GetMethod("_isOutOfGame"), nameof(FarAway));
        Stub(typeof(dc.Entity).GetMethod("_isOnScreen"), nameof(OnScreen));
        Properties(typeof(Mob), "elite loots type aTarget nemesisTarget queuedSkill queuedOldSkill");
        Properties(typeof(Level), "teamMob teamHero savedEntities boss newLoots __uid entitiesByClass");
        Properties(typeof(AttackData), "source carrier sourceWeapon sourceItem rawFinalDmg inflictedDmg hitResult finalDmg dmgBonusMul dmgScaledAdd dmgType breachBonus affixes");
        Properties(typeof(TriggeredDoor), "markerCustomId");
        Properties(typeof(dc.level.Mob), "kind cx cy elite inShrine disableEliteSkill loots __uid");
        Properties(typeof(Room), "mobs");
        foreach (var name in new[] { "hasTag", "hasAffix" }) Stub(typeof(AttackData).GetMethod(name), nameof(False));
        Stub(typeof(AttackUtils).GetProperty("Class", Static)!.GetMethod, nameof(Skip));
        Stub(typeof(dc.HitResult.Miss).GetConstructor(Type.EmptyTypes), nameof(Skip));
        Stub(typeof(ArrayObj).GetMethod("push", new[] { typeof(object) }), nameof(ArrayPush));
        Stub(typeof(ArrayObj).GetMethod("pop", Type.EmptyTypes), nameof(ArrayPop));
        Stub(typeof(ArrayObj).GetMethod("remove", new[] { typeof(object) }), nameof(ArrayRemove));
        Stub(typeof(Mob).GetMethod("onDie", Type.EmptyTypes), nameof(MobDies));
        Stub(typeof(Mob).GetMethod("destroy", Type.EmptyTypes), nameof(MobDestroyed));
        Stub(typeof(Mob).GetMethod("lockAiS"), nameof(LockAi));
        Stub(typeof(Mob).GetMethod("unlockAi"), nameof(UnlockAi));
        Stub(typeof(Mob).GetMethod("getAiLockS"), nameof(AiLock));
        Stub(typeof(Mob).GetMethod("aiLocked"), nameof(AiLocked));
        foreach (var name in new[] { "getChargingOldSkill", "getChargingNewSkill" }) Stub(typeof(Mob).GetMethod(name), nameof(Skip));
        Stub(typeof(dc.en.mob.Fugitive).GetMethod("dropDown"), nameof(DropsDown));
        Stub(typeof(dc.Entity).GetMethod("hasAffect"), nameof(Affected));
        Stub(typeof(dc.Entity).GetMethod("removeAllAffects"), nameof(AffectGone));
        Stub(typeof(dc.Entity).GetMethod("setPosCase", new[] { typeof(int), typeof(int), typeof(double?), typeof(double?) }), nameof(Placed));
        Stub(typeof(Hero).GetMethod("setPosCase", new[] { typeof(int), typeof(int), typeof(double?), typeof(double?) }), nameof(Placed));
        Stub(typeof(Level).GetMethod("dropMobLoots"), nameof(LevelDrops));
        Stub(typeof(Level).GetMethod("get_mobsLeftCount"), nameof(MobsLeft));
        Stub(typeof(Level).GetMethod("set_mobsLeftCount"), nameof(Skip));
        Stub(typeof(dc.en.inter.Door).GetMethod("openFast"), nameof(OpenFast));
        Stub(typeof(LevelMap).GetMethod("getRoomAt", new[] { typeof(int), typeof(int) }), nameof(OneRoom));
        Stub(Mobs.GetMethod("CreateClientMobReplica", Static), nameof(Replica));
        Stub(Mobs.GetMethod("BuildHostMobStatePayload", Static), nameof(Empty));
        Stub(Entry.GetMethod("IsLocalBossIntroCineActive", Static), nameof(False));
        Stub(typeof(dc.Main).GetProperty("Class", Static)!.GetMethod, nameof(MainClass));
        Stub(typeof(dc._Main).GetProperty("ME")!.GetMethod, nameof(Skip));
        Stub(Mobs.GetMethod("PrepareClientLevel", Static), nameof(Skip));
        gameModule = Blank<ModCore.Modules.Game>();
        typeof(ModCore.Module<ModCore.Modules.Game>).GetField("instance", Static)!.SetValue(null, gameModule);
        mobHooks = RuntimeHelpers.GetUninitializedObject(Mobs);

        // The rest of the production install around the registry and its manifests, in the order of CoopSyncFixes.Initialize.
        var hub = Mod.GetType("TwinCells.Platform.HookHub", true)!;
        var module = Enum.Parse(Mod.GetType("TwinCells.Platform.ModuleId", true)!, "SyncFixes");
        var harmony = new Harmony("local.deadcells.syncfixes.1");
        Call(hub, "Begin", module);
        Call(Csf, "InitializeLifecycleFence", harmony);
        Call(Csf, "InitializeManifests", harmony);
        if (Csf.GetMethod("InitializeRooms", Static) is { } rooms) rooms.Invoke(null, null);
        Call(hub, "Commit", module);
        registryInitial = RegistryState.Select(f => f.GetValue(null)).ToArray(); // with the callbacks that the install has just set
        Hooks.Patch(typeof(ChallengeSeedJoin).GetMethod(nameof(Use), Static), postfix: new HarmonyMethod(typeof(ChallengeSeedJoin), nameof(AfterUse)));
        Hooks.Patch(Mobs.GetMethod("ApplyIncomingHostMobStates", Static), prefix: new HarmonyMethod(typeof(ChallengeSeedJoin), nameof(SeeStates)));
    }
    static ModCore.Modules.Game gameModule = null!;
    public static void AfterUse(object __0)
    {
        SwapTables((Peer)__0);
        FieldOf(typeof(ModCore.Modules.Game), "<HeroInstance>k__BackingField").SetValue(gameModule, ((Peer)__0).Hero);
    }
    static int Trip => 200 + lagMs; // a line from one seat has reached the other

    // ---- the floor ----
    // Zombies, an Archer and an elite on the main map, three in room 40, one in room 41. Both seats build the same ones.
    static readonly Dictionary<(bool Host, string Name), Mob> cast = new();
    static Mob On(Peer seat, string name) => cast[(seat.Host, name)];
    static Mob H(string name) => On(apartHost, name);
    static Mob G(string name) => On(apartGuest, name);
    // Level.attachMob names the plan entry that an enemy was built from. The registry keeps these names for the level that was built last.
    static void Attach(Level level, Mob mob, int? planX = null, int? planY = null)
    {
        var plan = Blank<dc.level.Mob>();
        plan.kind = mob.type; plan.cx = planX ?? mob.cx; plan.cy = planY ?? mob.cy; plan.elite = mob.elite; Set(plan, ++uid, "__uid");
        var room = level.map.getRoomAt(mob.cx, mob.cy);
        if (Get<ArrayObj>(room, "mobs") == null) room.mobs = Items();
        room.mobs.push(plan);
        Call(Mobs, "AttachPublishedNative", level, plan, mob);
    }
    static Func<Peer, Level, Mob>? alsoOnMain;
    static (string Name, double X)[]? crowd; // Zombies in place of the usual enemies of room 40
    static Func<Peer, double>? inRift;       // where each seat's rift has its only enemy
    // More enemies of room 40, whose init takes them to another cell than the one of the plan.
    static (Type Type, string Name, int PlanX, Func<bool, (double X, double Y)> At)[] movers = Array.Empty<(Type, string, int, Func<bool, (double, double)>)>();
    // built: a new floor. After a Continue the rooms come from the save. Then no generator and no entitiesPostCreate runs.
    static void Populate(Peer seat, RoomSet rooms, bool built = true)
    {
        Use(seat);
        var standing = seat.Hero._level; seat.Hero._level = null!; // the hero comes after the rooms
        void Room(Level level, params Func<Mob>[] build)
        {
            level.teamMob = Enemies; level.entities = Items(); level.savedEntities = Items(); Set(level, ++uid, "__uid");
            foreach (var make in build)
            {
                var mob = make(); cast[(seat.Host, Name(mob))] = mob;
                if (!built) continue;
                // Entity's constructor (f963, f859) puts it somewhere between 0.3 and 0.7 of its cell. Each PC rolls that for itself.
                mob.xr = .3 + .4 * (seat.Host ? .15 : .8); Attach(level, mob);
            }
            if (level == rooms.Rooms[40])
                foreach (var (type, name, planX, at) in movers)
                {
                    var (x, y) = at(seat.Host);
                    var mob = NewEnemy(type, level, name, x, y); cast[(seat.Host, name)] = mob; Attach(level, mob, planX, 10);
                }
            if (level == rooms.Main && alsoOnMain?.Invoke(seat, level) is { } more) { cast[(seat.Host, Name(more))] = more; Attach(level, more); }
            if (built) Mobs.GetMethod("Hook_Level_entitiesPostCreate", Static)!.Invoke(null, new object[] { (Hook_Level.orig_entitiesPostCreate)(_ => { }), level });
        }
        if (crowd != null) Room(rooms.Rooms[40], crowd.Select(c => (Func<Mob>)(() => NewEnemy<dc.en.mob.Zombie>(rooms.Rooms[40], c.Name, c.X, 10))).ToArray());
        else Room(rooms.Rooms[40], () => NewEnemy<dc.en.mob.Zombie>(rooms.Rooms[40], "E", 10.5, 10), () => NewEnemy<dc.en.mob.Zombie>(rooms.Rooms[40], "F", 13.5, 10),
            () => NewEnemy<dc.en.mob.Archer>(rooms.Rooms[40], "P", 25.5, 10));
        Room(rooms.Rooms[41], () => NewEnemy<dc.en.mob.Zombie>(rooms.Rooms[41], "Q", 8.5, 8));
        Room(rooms.Rooms[AtticDoor]);
        if (inRift != null)
        {
            // genSecretLevel has tied the rift to this floor (SecretFamilies). Without that the host forgets it when he leaves it.
            ((Room)rooms.Main.map.rooms.getDyn(0)).zLinks.push(Link(99, rooms.Rift.map));
            Room(rooms.Rift, () => NewEnemy<dc.en.mob.Zombie>(rooms.Rift, "R", inRift(seat), 10));
        }
        else Room(rooms.Rift);
        Room(rooms.Main, () => NewEnemy<dc.en.mob.Zombie>(rooms.Main, "A", 10.5, 20), () => NewEnemy<dc.en.mob.Zombie>(rooms.Main, "B", 13.5, 20),
            () => NewEnemy<dc.en.mob.Archer>(rooms.Main, "C", 30.5, 12), () => NewEnemy<dc.en.mob.Zombie>(rooms.Main, "Elite", 50.5, 20, 400, elite: true));
        seat.Hero._level = standing;
    }
    static void Agree()
    {
        // The product keeps the agreed set of the handshake. This fixture has no handshake line with a tail.
        if (Mod.GetType("TwinCells.Network.Extension113") is not { } all) return; // Beta 1.2
        object set = Enum.ToObject(all, 0xFFF);
        SetField(apartGuest.Net, "_hostExtensions", set);
        SetField(apartHost.Connection!, "Extensions", set);
    }
    static void Floor(bool steam, Func<RoomSet, Level>? host = null)
    {
        (apartHost, apartGuest, _) = StartCachedRun(steam);
        Agree();
        Use(apartHost); PublishLevel(apartHost.Net, FloorId, 1); PublishLevel(apartHost.Net, AtticId, 2);
        hostRooms = BuildRooms(apartHost); guestRooms = BuildRooms(apartGuest);
        Populate(apartHost, hostRooms); Populate(apartGuest, guestRooms);
        foreach (var (seat, rooms) in new[] { (apartHost, hostRooms), (apartGuest, guestRooms) })
        {
            Use(seat);
            seat.Game.curLevel = seat.Hero._level = seat.Host && host != null ? host(rooms) : rooms.Main;
            Arrive(seat);
        }
    }
    static void Joined(string what) { int ms = Meet(); Check(ms >= 0 && Aborts == 0, what + $": the activation completes ({ms} ms)"); LiveOn(apartGuest); LiveOn(apartHost); }
    static void Shift(Mob mob, double px) { double x = mob.cx + mob.xr + px / 24; mob.cx = (int)x; mob.xr = x - (int)x; }
    static double PxOf(Mob mob) => (mob.cx + mob.xr) * 24;
    // Continue: both seats load one save. beforeEntry is what happens in the first room until the registries stand.
    static void LoadSaved(Func<RoomSet, Level> place, Action? beforeEntry = null)
    {
        Stub(Mod.GetType("TwinCells.Pairs.PairNativeIO", true)!.GetMethod("RestoredCheckpoint", Static), nameof(RestoredRoom));
        hostRooms = BuildRooms(apartHost); guestRooms = BuildRooms(apartGuest);
        guestRooms.Rift.map.seed = hostRooms.Rift.map.seed;
        Use(apartHost);
        foreach (string cache in new[] { "_cachedHostLevelGraphsByLevelId", "_cachedHostLevelSeedsByLevelId" }) ((IDictionary)GetField(apartHost.Net, cache)!).Clear();
        ForgetRoutes("NativeRoutes", "NativeRouteGraphs");
        Populate(apartHost, hostRooms, built: false); Populate(apartGuest, guestRooms, built: false);
        beforeEntry?.Invoke();
        foreach (var (seat, rooms) in new[] { (apartHost, hostRooms), (apartGuest, guestRooms) })
        { Use(seat); seat.Game.curLevel = seat.Hero._level = place(rooms); Arrive(seat); }
    }
    // An enemy that the host's game builds while both are here, and the registry line that tells the guest.
    static Mob HostSummons(string name, double x, double y, Type? type = null)
    {
        Use(apartHost);
        var mob = NewEnemy(type ?? typeof(dc.en.mob.Zombie), apartHost.Hero._level, name, x, y); cast[(true, name)] = mob;
        HostNames(name);
        return mob;
    }
    static void HostNames(string name)
    {
        Use(apartHost);
        object?[] id = { H(name), 0 };
        Check((bool)Mobs.GetMethod("TryGetMobSyncId", Static)!.Invoke(null, id)! && (int)id[1]! > 0, "fixture: the host's summon " + name + " has an id");
    }
    static void HostRegisters(string name)
    {
        Use(apartHost);
        int token = (int)StaticField(Mobs, "s_levelIdentityToken")!;
        var rows = new List<NetNode.MobRegistryEntry>();
        Call(Mobs, "BuildHostMobRegistryEntriesLocked", token, rows);
        apartHost.Net.SendMobRegistry(token, rows);
        Settle(apartHost);
        Receive(apartGuest, Drain(apartHost, "202").Where(l => l.StartsWith("MOBEPOCH|", StringComparison.Ordinal)).ToArray(), null, 1);
        Use(apartGuest);
        Call(Mobs, "ConsumeIncomingMobRegistry", apartGuest.Net);
        int id = IdOf(apartHost, H(name)); Use(apartGuest);
        cast[(false, name)] = (Mob)((IDictionary)StaticField(Mobs, "IdToMob")!)[id]!;
    }

    static int IdOf(Peer seat, Mob mob) { Use(seat); return ((IDictionary)StaticField(Mobs, "MobToId")!)[mob] as int? ?? 0; }
    static bool SameIds(params string[] names) => names.All(n => IdOf(apartHost, H(n)) is > 0 and var id && IdOf(apartGuest, G(n)) == id);
    static int Drops(bool host, string name) => drops.Count(d => d == (host, name));
    static void Rolls(string what, string expected, Func<RoomSet, Level> room)
    {
        string onHost = Roll(room(hostRooms)), onGuest = Roll(room(guestRooms));
        Check(onHost == expected && onGuest == expected, $"{what}: both PCs show [{expected}] (host [{onHost}], guest [{onGuest}])");
    }
    static void Owned(string what, params string[] names)
    {
        foreach (var name in names)
        {
            var mob = G(name);
            bool thinks = Thinks(mob), attacks = Attacks(apartGuest, mob);
            int before = mob.life; Strike(apartGuest, mob, 10);
            Check(thinks && attacks && mob.life == before - 10, $"{what}: {name} acts={thinks}, attacks={attacks}, a strike of 10 takes {before - mob.life} HP");
        }
    }
    static void Shared(string what, params string[] names)
    {
        foreach (var name in names)
        {
            bool thinks = Thinks(G(name)), attacks = Attacks(apartGuest, G(name));
            Check(!thinks && !attacks, $"{what}: the host decides what {name} does (acts={thinks}, attacks={attacks})");
        }
    }

    static Level Room40(RoomSet r) => r.Rooms[40];
    static Level Room41(RoomSet r) => r.Rooms[41];
    static Level MainMap(RoomSet r) => r.Main;

    // ---- the rows ----
    // The guest goes behind a door alone. The host has never been there.
    static void GuestGoesFirst(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Shared("both on the main map", "A", "Elite");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Owned("guest alone in room 40", "E", "F", "P");
        Strike(apartGuest, G("E"), 500);
        Check(G("E").onDieDone && Drops(false, "E") == 1, "a killing blow kills E and drops its loot once");
        Play(Trip);
        Check(H("E").destroyed && !All(hostRooms.Rooms[40].savedEntities).Contains(H("E")), "the host's copy is gone at once, also from a save he makes now");
        Check(loose.Count(l => l == "host 10:10 x2") == 1, "its loot for the host lies where it stood (" + string.Join(" ", loose) + ")");
        Strike(apartGuest, G("F"), 30);
        Walk(apartHost, hostRooms.Rooms[40], 40); Joined("the host follows");
        Rolls("after the reunion", "F,P", Room40);
        Check(replicasBuilt == 0 && SameIds("F", "P"), $"each enemy has one actor and one id ({replicasBuilt} replicas)");
        Check(H("F").life == 60 && G("F").life == 60, $"F keeps its wounds on both PCs (host {H("F").life}, guest {G("F").life})");
        Shared("both in room 40", "F", "P");
        Check(Drops(false, "E") == 1 && Drops(true, "E") == 0 && loose.Count == 1, "nothing dropped twice");
    }

    // The host goes away and comes back. The guest never leaves the main map.
    static void HostGoesAndReturns(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        int first = IdOf(apartHost, H("A"));
        Walk(apartHost, hostRooms.Rooms[40], 40);
        for (int i = 0; i < 20; i++) Step(50); // no update of an enemy in between
        Use(apartGuest);
        int locked = ((IEnumerable)StaticField(Mobs, "clientAiLockedMobs")!).Cast<object>().Count();
        Check(locked == 0 && new[] { "A", "Elite" }.All(n => Get<double>(G(n), "ailock") == 0), $"the brains are free before the next update, because OptClient skips the hook of a locked one ({locked})");
        Owned("host behind a door", "A", "Elite");
        var trap = Blank<dc.en.inter.Door>(); int hp = G("C").life; Strike(apartGuest, G("C"), 10, trap);
        Check(G("C").life == hp - 10, "a strike of the room itself counts as well");
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns");
        Rolls("after the first return", "A,B,C,Elite", MainMap);
        Check(IdOf(apartHost, H("A")) > first && replicasBuilt == 0 && SameIds("A", "B", "C", "Elite"), $"the guest's enemies move to the host's new ids ({replicasBuilt} replicas)");
        Shared("both on the main map again", "A", "B", "C", "Elite");
        Walk(apartHost, hostRooms.Rooms[41], 41); Play(1000);
        Strike(apartGuest, G("Elite"), 390); Strike(apartGuest, G("B"), 500); Play(200);
        Check(G("Elite").onDieDone && Drops(false, "Elite") == 1, "the guest kills the elite alone");
        Walk(apartHost, hostRooms.Main, 41); Joined("the host returns again");
        Rolls("after the second return", "A,C", MainMap);
        Check(replicasBuilt == 0 && SameIds("A", "C") && H("A").life == 90, "the rest is still one actor each, and A keeps its wound");
    }

    static void TenTrips(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        for (int trip = 1; trip <= 10; trip++)
        {
            bool host = trip % 2 == 1; var seat = host ? apartHost : apartGuest; var rooms = host ? hostRooms : guestRooms; int door = trip % 3 == 0 ? 41 : 40;
            Walk(seat, rooms.Rooms[door], door); Play(800);
            if (trip == 4) { Strike(apartGuest, G("F"), 500); Play(100); }
            if (trip == 7) { Strike(apartGuest, G("B"), 500); Play(100); }
            Walk(seat, rooms.Main, door);
            int ms = Meet(); LiveOn(apartGuest); LiveOn(apartHost);
            string left = trip >= 7 ? "A,C,Elite" : "A,B,C,Elite";
            if (ms < 0 || Aborts != 0 || replicasBuilt != 0 || Roll(hostRooms.Main) != left || Roll(guestRooms.Main) != left || !SameIds(left.Split(',')))
                Check(false, $"trip {trip}: meet={ms} aborts={Aborts} replicas={replicasBuilt} host=[{Roll(hostRooms.Main)}] guest=[{Roll(guestRooms.Main)}]");
        }
        Rolls("after ten trips", "A,C,Elite", MainMap);
        Check(replicasBuilt == 0 && Aborts == 0, $"ten trips built {replicasBuilt} replicas");
        Rolls("room 40", "E,P", Room40);
        Shared("after ten trips", "A", "C", "Elite");
    }

    // XFIX4. A sewer tentacle: its init (f20930) takes it to a cell of its platform that each PC rolls for itself (f20954). The plan names it.
    static void RolledCell(bool steam)
    {
        var kind = typeof(dc.en.mob.SewerTtcl);
        movers = new (Type, string, int, Func<bool, (double, double)>)[] { (kind, "T", 40, host => (host ? 38.5 : 44.5, 10)), (kind, "U", 60, host => (host ? 63.5 : 57.5, 10)),
            (kind, "V", 80, host => (host ? 84.5 : 79.5, 10)) };
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Health("the guest is first in room 40", apartGuest, ("T", "150/150"), ("U", "150/150"), ("V", "150/150"));
        Strike(apartGuest, G("T"), 500); Strike(apartGuest, G("U"), 30); Play(Trip);
        Check(H("T").destroyed, $"the host's copy of the dead one is gone at once ({Body(H("T"))})");
        Walk(apartGuest, guestRooms.Main, 40); Joined("the guest goes back to the host");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        Health("the host goes there alone", apartHost, ("U", "120/150"), ("V", "150/150"));
        Strike(apartHost, H("V"), 500); LiveOn(apartHost);
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Check(Roll(guestRooms.Rooms[40]) == "E,F,P,U", $"the guest finds what is left ([{Roll(guestRooms.Rooms[40])}])");
        Walk(apartHost, hostRooms.Rooms[40], 40); Joined("the host follows");
        Rolls("after the reunion", "E,F,P,U", Room40);
        Check(replicasBuilt == 0 && SameIds("E", "F", "P", "U") && H("U").life == 120 && G("U").life == 120, $"one actor each ({replicasBuilt} replicas)");
    }

    // The host has been in room 40 alone. The guest goes there when the host has left it.
    static void HostWasThere(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(500);
        Strike(apartHost, H("E"), 500); Strike(apartHost, H("F"), 50); LiveOn(apartHost);
        Check(Drops(true, "E") == 1, "the host kills E alone");
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Check(Roll(guestRooms.Rooms[40]) == "F,P" && loose.Count(l => l.StartsWith("guest 10:10", StringComparison.Ordinal)) == 1 && Drops(false, "E") == 0,
            $"the guest finds E gone and its loot on the floor ([{Roll(guestRooms.Rooms[40])}] {string.Join(" ", loose)})");
        Check(G("F").life == 50, $"F has the wounds from the host ({G("F").life})");
        Owned("guest alone in the host's old room", "F", "P");
        Strike(apartGuest, G("F"), 500); Play(Trip);
        Check(H("F").destroyed, "the host's copy of F is gone as well");
        Walk(apartHost, hostRooms.Rooms[40], 40); Joined("both in room 40");
        Rolls("after the reunion", "P", Room40);
        Check(replicasBuilt == 0 && SameIds("P") && H("P").life == 90, "one enemy is left, with one id and its wound");
    }

    // Each player in a room of his own, then the rooms change.
    static void BothApart(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Walk(apartHost, hostRooms.Rooms[41], 41); Play(1000);
        Owned("guest 40, host 41", "E", "F");
        Strike(apartGuest, G("E"), 500);
        Strike(apartHost, H("Q"), 500); LiveOn(apartHost); Play(200);
        Walk(apartGuest, guestRooms.Main, 40); Play(1000);
        Owned("guest main, host 41", "A");
        Strike(apartGuest, G("A"), 500); Play(200);
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        Check(Roll(hostRooms.Rooms[40]) == "F,P" && H("F").life == 90, $"the host finds room 40 as the guest left it ([{Roll(hostRooms.Rooms[40])}] F {H("F").life})");
        Strike(apartHost, H("P"), 500); LiveOn(apartHost);
        Walk(apartGuest, guestRooms.Rooms[41], 41); Play(1000);
        Check(Roll(guestRooms.Rooms[41]) == "", "the guest finds room 41 as the host left it");
        Walk(apartGuest, guestRooms.Main, 41); Walk(apartHost, hostRooms.Main, 40); Joined("both on the main map again");
        Rolls("main map", "B,C,Elite", MainMap);
        Walk(apartGuest, guestRooms.Rooms[40], 40); Walk(apartHost, hostRooms.Rooms[40], 40); Joined("both in room 40");
        Rolls("room 40", "F", Room40);
        Check(replicasBuilt == 0 && SameIds("F"), $"{replicasBuilt} replicas");
    }

    // The host comes back while the guest fights. His marker comes with the switch of the map, his registry 0.35 s later.
    static void MidFight(bool steam)
    {
        Entry.GetProperty("Instance")!.GetSetMethod(true)!.Invoke(null, new[] { entry });
        Floor(steam); Mark(apartGuest); Mark(apartHost); Joined("both on the main map");
        Cross(apartHost, hostRooms.Rooms[40], 40); Mark(apartHost); Play(350); Arrive(apartHost); Play(1000);
        Owned("host behind a door", "A");
        G("A").cx = 40; Strike(apartGuest, G("A"), 20);
        Cross(apartHost, hostRooms.Main, 40); Mark(apartHost); Play(100);
        Check(H("A").cx == 40 && H("A").life == 70, $"before the host's door scene ends, his copy of A stands where the guest fights it (cell {H("A").cx}, {H("A").life} HP)");
        Strike(apartGuest, G("B"), 500); Strike(apartGuest, G("A"), 5); Play(200);
        Arrive(apartHost); Joined("the host is back");
        Rolls("after the return", "A,C,Elite", MainMap);
        Check(G("A").cx == 40 && H("A").life == 65 && G("A").life == 65 && replicasBuilt == 0, $"the fight goes on where it was (cell {G("A").cx}, {H("A").life}/{G("A").life} HP)");
    }

    // The last blow falls while the host's registry stands already and the guest does not know it yet.
    static void LastBlow(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        toGuest = _ => false;
        Walk(apartHost, hostRooms.Main, 40); Play(100);
        Strike(apartGuest, G("A"), 500);
        toHost = l => !l.StartsWith("CSFROOM|", StringComparison.Ordinal); // it is still under way when the host captures his snapshot
        toGuest = _ => true;
        Joined("the host is back");
        toHost = _ => true;
        Check(Roll(guestRooms.Main) == "B,C,Elite" && replicasBuilt == 0, $"the guest's enemy does not rise again ([{Roll(guestRooms.Main)}], {replicasBuilt} replicas)");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000); Walk(apartHost, hostRooms.Main, 40); Joined("one trip later");
        Play(200);
        Rolls("the host has heard of it", "B,C,Elite", MainMap);
        Check(Drops(false, "A") == 1 && replicasBuilt == 0, "one death, one drop");
    }

    // The host is back and kills before the guest's snapshot is there. The guest has never heard of the new ids.
    static void HostKillsFirst(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        Walk(apartHost, hostRooms.Main, 40);
        Strike(apartHost, H("A"), 500); LiveOn(apartHost);
        Joined("the host is back");
        Play(200);
        Rolls("main map", "B,C,Elite", MainMap);
        Check(replicasBuilt == 0 && Drops(false, "A") == 1 && SameIds("B", "C", "Elite"), $"A dies on the guest's PC as well ({replicasBuilt} replicas, {Drops(false, "A")} drops)");
    }

    // Health decides nothing. A host who lies down in another room is still there, and so is a guest who lies down in his.
    static void DownedPlayers(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(300);
        apartHost.Hero.life = 0; Play(1000);
        Owned("the host is down in room 40", "A", "B");
        apartGuest.Hero.life = 0; Play(1000);
        Check(OwnedRoom() != IntPtr.Zero, "the guest is down as well: the room stays his");
        apartGuest.Hero.life = 100; Play(200);
        Owned("the guest is up again", "A", "B");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(500);
        Check(OwnedRoom() == IntPtr.Zero, "in the room of the downed host the enemies are the host's");
        Shared("the guest comes to help", "E", "F");
        Check(H("A").life == 80 && H("B").life == 80, $"what he did on the main map has arrived ({H("A").life}, {H("B").life})");
        apartHost.Hero.life = 100; Joined("both up in room 40");
        Rolls("room 40", "E,F,P", Room40);
    }

    // The guest arrives on a floor that the host has already cleared in part, as after a slow load. LateJoiner starts later still.
    static void LateArrival(bool steam)
    {
        Floor(steam, r => r.Main);
        Strike(apartHost, H("A"), 500); Strike(apartHost, H("Elite"), 100); LiveOn(apartHost);
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1500);
        Check(Roll(guestRooms.Main) == "B,C,Elite" && G("Elite").life == 300, $"the guest starts with the host's floor ([{Roll(guestRooms.Main)}], elite {G("Elite").life})");
        Owned("the first room of the guest", "B", "Elite");
        Strike(apartGuest, G("C"), 500); Play(200);
        Walk(apartHost, hostRooms.Main, 40); Joined("the first meeting on this floor");
        Rolls("main map", "B,Elite", MainMap);
        Check(replicasBuilt == 0 && SameIds("B", "Elite"), $"{replicasBuilt} replicas");
    }

    // In Shared Loot the guest's drops are the shared ones. What each player finds for himself still lies in the host's room.
    static void SharedLootDrops(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Properties(typeof(dc.LootType.InvItem), "Param0"); Properties(typeof(dc.tool.InventItem), "kind overridedMoneyValue");
        Stub(typeof(dc.tool.InventItem).GetMethods().First(m => m.Name == "hasAffix"), nameof(False));
        object Item<K>() where K : dc.tool.InventItemKind { var i = Blank<dc.tool.InventItem>(); i.kind = Blank<K>(); var l = Blank<dc.LootType.InvItem>(); l.Param0 = i; return l; }
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        object key = Item<dc.tool.InventItemKind.Meta>(), plan = Blank<dc.LootType.Blueprint>();
        var pack = Items(Blank<dc.LootType.MoneyGold>(), key, Blank<dc.LootType.GenericCell>(), Item<dc.tool.InventItemKind.Weapon>(), Item<dc.tool.InventItemKind.PreciousLoot>(), plan, Blank<dc.LootType.MoneyGemCombo>());
        H("E").loots = pack;
        Strike(apartGuest, G("E"), 500);
        var run = Mod.GetType("TwinCells.Modes.SharedLoot.SharedLootRun", true)!;
        FieldOf(run, "current").SetValue(null, RuntimeHelpers.GetUninitializedObject(run));
        try { Play(100); }
        finally { FieldOf(run, "current").SetValue(null, null); }
        Check(H("E").destroyed && loose.SequenceEqual(new[] { "host 10:10 x2" }) && All(pack).SequenceEqual(new[] { key, plan }),
            $"only the key and the blueprint of seven drops stay ({string.Join(" ", loose)}, {string.Join(",", All(pack).Select(x => x.GetType().Name))})");
    }

    // The guest leaves the floor, or the run, in the middle of his turn. His enemies go with his level, and that is no news.
    static void FloorGone(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Check(OwnedRoom() != IntPtr.Zero, "the guest owns room 40");
        Use(apartGuest);
        foreach (var level in guestRooms.Rooms.Values.Append(guestRooms.Main))
        {
            level.destroyed = true;
            foreach (var mob in All(level.entities).OfType<Mob>()) mob.destroyed = true;
        }
        Mobs.GetMethod("ResetMobTrackingLocked", Static)!.Invoke(null, new object[] { "level_dispose_before_orig" });
        for (int i = 0; i < 10; i++) Step(50);
        Check(OwnedRoom() == IntPtr.Zero && Roll(hostRooms.Rooms[40]) == "E,F,P" && Roll(hostRooms.Main) == "A,B,C,Elite", $"the host keeps every enemy ([{Roll(hostRooms.Rooms[40])}])");
    }

    // The guest's game starts over, for example after a lost connection. He builds the floor fresh, with every enemy in it.
    static void FreshGuest(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Strike(apartGuest, G("E"), 500); Play(200);
        Walk(apartHost, hostRooms.Rooms[41], 41); Play(500);
        Strike(apartHost, H("Q"), 500); LiveOn(apartHost); Play(200);
        void StartOver(Func<RoomSet, Level> place)
        {
            guestRooms = BuildRooms(apartGuest);
            Use(apartGuest); foreach (var f in RoomState) FreshState(f);
            var births = StaticField(Csf, "ClientBirths")!; births.GetType().GetMethod("Remove", new[] { typeof(NetNode) })!.Invoke(births, new object[] { apartGuest.Net });
            Populate(apartGuest, guestRooms);
            Use(apartGuest); apartGuest.Game.curLevel = apartGuest.Hero._level = place(guestRooms); Arrive(apartGuest);
        }
        StartOver(Room40); Play(1500);
        Check(Roll(guestRooms.Rooms[40]) == "F,P", $"alone in a room that the host has never seen: his earlier kill is not there ([{Roll(guestRooms.Rooms[40])}])");
        Walk(apartHost, hostRooms.Main, 41); Walk(apartGuest, guestRooms.Rooms[41], 41); Play(1500);
        Check(Roll(guestRooms.Rooms[41]) == "", "alone in a room that the host has cleared: nothing is there");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(500);
        StartOver(Room40); Joined("both in room 40, the host for the first time");
        Rolls("room 40", "F,P", Room40);
        Check(replicasBuilt == 0 && SameIds("F", "P"), $"{replicasBuilt} replicas");
    }

    // A new world has the same rooms and the same places. Nothing of the old one may reach it.
    static void RestartApart(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Strike(apartGuest, G("E"), 500); Use(apartGuest);
        var late = Drain(apartGuest, "101").Where(l => l.StartsWith("CSFROOM|", StringComparison.Ordinal)).ToArray();
        SetField(apartGuest.Net, "_restartPending", 1); SetField(apartHost.Net, "_restartPending", 1);
        for (int i = 0; i < 20; i++) Step(50);
        Check(OwnedRoom() == IntPtr.Zero, "a restart ends the guest's turn");
        foreach (var seat in new[] { apartGuest, apartHost })
        {
            SetField(seat.Net, "_pairedPositionGeneration", (long)GetField(seat.Net, "_pairedPositionGeneration")! + 1); // the world that both have accepted
            SetField(seat.Net, "_restartPending", 0);
        }
        hostRooms = BuildRooms(apartHost); guestRooms = BuildRooms(apartGuest);
        Populate(apartHost, hostRooms); Populate(apartGuest, guestRooms);
        foreach (var (seat, rooms) in new[] { (apartHost, hostRooms), (apartGuest, guestRooms) })
        { Use(seat); seat.Game.curLevel = seat.Hero._level = rooms.Main; Arrive(seat); }
        if (late.Length != 0) Receive(apartHost, late, apartHost.Connection, 2); // word for word as the guest has sent them
        Check(Roll(hostRooms.Rooms[40]) == "E,F,P", $"a kill of the old world that arrives now changes nothing ([{Roll(hostRooms.Rooms[40])}])");
        Joined("the restarted floor");
        Rolls("room 40 of the new world", "E,F,P", Room40);
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Owned("the guest alone after the restart", "E", "F");
        Check(late.Length > 0, "fixture: a kill of the old world was still under way");
    }

    // What never changes hands, and what exists on the guest's PC only.
    static void SpecialEnemies(bool steam)
    {
        var doors = new Dictionary<bool, TriggeredDoor>();
        alsoOnMain = (seat, level) =>
        {
            var door = Blank<TriggeredDoor>(); door._level = level; door.cx = 55; door.cy = 20; door.markerCustomId = Text("elite");
            AddTo(level, "entities", door); doors[seat.Host] = door;
            return NewEnemy<dc.en.mob.boss.Behemoth>(level, "Boss", 70.5, 20, 1000);
        };
        Floor(steam);
        Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        Shared("a boss", "Boss");
        int life = G("Boss").life; Strike(apartGuest, G("Boss"), 2000);
        Check(G("Boss").life > 0 && !G("Boss").onDieDone, "the guest cannot kill a boss without the host");
        Use(apartGuest);
        var summon = NewEnemy<dc.en.mob.Archer>(guestRooms.Main, "Summon", 11.5, 20); cast[(false, "Summon")] = summon;
        Owned("a summon", "Summon");
        Strike(apartGuest, G("Elite"), 5000); Play(200);
        Check(G("Elite").onDieDone && H("Elite").destroyed && Get<bool>(doors[true], "opened"), "the elite's death opens its trap door on the host's map too");
        Walk(apartHost, hostRooms.Main, 40);
        Joined("the host returns");
        Owned("the summon after the return", "Summon");
        Strike(apartGuest, summon, 500);
        Check(summon.onDieDone && Drops(false, "Summon") == 1, "the guest ends his fight with it");
        Play(200);
        Check(Roll(hostRooms.Main) == "A,B,Boss,C" && Roll(guestRooms.Main) == "A,B,Boss,C" && replicasBuilt == 0, $"nothing else is left over (host [{Roll(hostRooms.Main)}], guest [{Roll(guestRooms.Main)}])");
    }

    // The guest walks out and back in while he is alone. The registry of his second visit tracks his summon as well, so OptClient
    // looks at it. For a few frames between his turn and the join it is locked like every other enemy.
    static void SummonSeenTwice(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        Use(apartGuest);
        var summon = NewEnemy<dc.en.mob.Archer>(guestRooms.Main, "Summon", 11.5, 20); cast[(false, "Summon")] = summon;
        Play(200);
        Walk(apartGuest, guestRooms.Rooms[41], 41); Play(800);
        Walk(apartGuest, guestRooms.Main, 41); Play(800);
        Owned("the summon on the second visit", "Summon");
        Walk(apartHost, hostRooms.Main, 40);
        for (int i = 0; i < 20 && OwnedRoom() != IntPtr.Zero; i++) Step(50);
        LiveOn(apartGuest); Use(apartGuest);
        Check(OptClientSkips(guestRooms.Main, G("A")), "fixture: an enemy of the floor is tracked and locked between the guest's turn and the join");
        Owned("the summon in that moment", "Summon");
        Joined("the host returns");
        Owned("the summon after the return", "Summon");
        Strike(apartGuest, summon, 500);
        Check(summon.onDieDone && Drops(false, "Summon") == 1 && replicasBuilt == 0, "the guest ends his fight with it");
        Shared("the others", "A", "Elite");
    }

    static IntPtr OwnedRoom() { Use(apartGuest); return Mobs.GetField("s_ownedRoom", Static)?.GetValue(null) is IntPtr p ? p : IntPtr.Zero; }
    // Silence never changes an owner. A positive word does, even if the host's answer is late.
    static void Silence(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        toGuest = toHost = _ => false;
        Play(5000);
        Check(OwnedRoom() == IntPtr.Zero && Aborts == 0, "5 s without a line from a host in the same room: he still owns the enemies");
        Shared("the host is silent", "A");
        toGuest = _ => true;
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(100);
        Check(OwnedRoom() == IntPtr.Zero, "announced elsewhere, the question has no answer yet");
        Play(1000);
        Owned("the host says where he is, but his answer does not come", "A");
        toHost = _ => true; Play(1500);
        Strike(apartGuest, G("B"), 500); Play(200);
        Check(H("B").destroyed, "the line is open again and the kill arrives");
        // Without the token the host cannot take the kills, so the old rule stays.
        Use(apartGuest);
        SetField(apartGuest.Net, "_hostExtensions", Enum.ToObject(Mod.GetType("TwinCells.Network.Extension113", true)!, 0xFF));
        Play(100);
        Check(OwnedRoom() == IntPtr.Zero, "a host without +rooms1 keeps the enemies");
    }

    static void Hostile(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Strike(apartGuest, G("E"), 1); Settle(apartGuest);
        Use(apartGuest);
        Walk(apartGuest, guestRooms.Main, 40);
        var line = Drain(apartGuest, "101").LastOrDefault(l => l.StartsWith("CSFROOM|", StringComparison.Ordinal) && l.Contains(",Zombie|Zombie", StringComparison.Ordinal))?.Trim();
        Check(line != null, "fixture: the guest's report " + line);
        if (line == null) return;
        var head = line[..(line.LastIndexOf("|+|", StringComparison.Ordinal) + 3)];
        string Kill(string row) => head + row;
        foreach (var (what, bad) in new[]
        {
            ("a foreign connection", Regex.Replace(Kill("0,0,1,252,240,1,252,240,Zombie|Zombie"), @"^CSFROOM\|\w", "CSFROOM|x")),
            ("an old restart", Regex.Replace(Kill("0,0,1,252,240,1,252,240,Zombie|Zombie"), @"^(CSFROOM\|[^|]*\|[^|]*\|)\d+", "${1}9")),
            ("a room that this floor does not have", Regex.Replace(Kill("0,0,1,252,240,1,252,240,Zombie|Zombie"), @"\|\d+\|\+\|", "|12345|+|")),
            ("a short row", Kill("0,0,1,252,240,1,252,Zombie|Zombie")),
            ("a negative life", Kill("0,-5,1,252,240,1,252,240,Zombie|Zombie")),
            ("more life than its maximum", Kill("0,5,1,252,240,1,252,240,Zombie|Zombie")),
            ("a place that is no number", Kill("0,0,1,NaN,240,1,252,240,Zombie|Zombie")),
            ("no type", Kill("0,0,1,252,240,1,252,240,")),
            ("one good and one bad row", Kill("0,0,1,252,240,1,252,240,Zombie|Zombie;0,0,0,252,240,1,252,240,Zombie|Zombie")),
            ("another kind of enemy", Kill("0,0,1,252,240,1,252,240,Archer|Archer")),
            ("a place where nothing was built", Kill("0,0,1,2520,240,1,252,240,Zombie|Zombie")),
            ("the cell next to the enemy", Kill("0,0,1,266,240,1,252,240,Zombie|Zombie")),
            ("the cell below the enemy", Kill("0,0,1,252,264,1,252,240,Zombie|Zombie")),
            ("a second one where there is only one", Kill("0,0,1,252,240,2,252,240,Zombie|Zombie")),
            ("an enemy without a name", Kill("0,0,1,252,240,0,252,240,Zombie|Zombie")),
            ("an unknown birth id without a place", Kill("999999,0,1,252,240,0,252,240,Zombie|Zombie")),
            ("a number below the range", Kill("0,0,1,252,240,-2,252,240,Zombie|Zombie")),
        })
        {
            Receive(apartHost, new[] { bad }, apartHost.Connection, 2);
            Check(Roll(hostRooms.Rooms[40]) == "E,F,P" && !Lines.Has("Rejecting world join"), what + " changes nothing");
        }
        Receive(apartHost, new[] { Kill("0,0,1,252,240,1,252,240,Zombie|Zombie") }, apartHost.Connection, 2);
        Check(Roll(hostRooms.Rooms[40]) == "F,P", "control: the same row in good order kills E");
        int before = loose.Count;
        Receive(apartHost, new[] { Kill("0,0,1,252,240,1,252,240,Zombie|Zombie") }, apartHost.Connection, 2);
        Check(Roll(hostRooms.Rooms[40]) == "F,P" && loose.Count == before, "a repeated row changes nothing and takes no neighbour");
        Use(apartHost);
        Receive(apartGuest, new[] { head.Replace("|+|", "|.|") + "0,0,1,324,480,1,324,480,Zombie|Zombie" }, null, 1);
        Check(Roll(guestRooms.Main) == "A,B,C,Elite", "an answer that nobody asked for changes nothing");
    }

    static void OwnerCost(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        long PerFrame(string method)
        {
            if (Csf.GetMethod(method, Static)?.CreateDelegate<Action<NetNode>>() is not { } tick) return -1;
            for (int i = 0; i < 200; i++) tick(apartGuest.Net);
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 2000; i++) tick(apartGuest.Net);
            return GC.GetAllocatedBytesForCurrentThread() - bytes;
        }
        Use(apartGuest);
        long together = PerFrame("TickRooms");
        Check(together == 0, $"together: {together} bytes in 2000 frames");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1500);
        Use(apartGuest);
        long alone = PerFrame("TickRooms");
        Check(alone == 0 && OwnedRoom() != IntPtr.Zero, $"guest alone: {alone} bytes in 2000 frames");
        long owns = -1;
        if (Mobs.GetMethod("GuestOwns", Static)?.CreateDelegate<Func<Mob, bool>>() is { } asks)
        {
            var mob = G("A"); for (int i = 0; i < 200; i++) asks(mob);
            owns = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 2000; i++) if (!asks(mob)) throw new Exception("not the owner");
            owns = GC.GetAllocatedBytesForCurrentThread() - owns;
        }
        Check(owns == 0, $"the owner test of one enemy: {owns} bytes in 2000 calls");
        // One grenade. The host's game must not walk every entity of a hidden level for each enemy that it hits.
        Hooks.Patch(Csf.GetMethod("EnrollRoom", Static) ?? throw new MissingMethodException("EnrollRoom"), prefix: new HarmonyMethod(typeof(ChallengeSeedJoin), nameof(CountWalk)));
        entityWalks = 0;
        foreach (var name in new[] { "A", "B", "C", "Elite" }) Strike(apartGuest, G(name), 5000);
        Step(50);
        Check(Roll(hostRooms.Main) == "" && entityWalks == 0, $"four kills in one frame: the host walked his hidden level {entityWalks} times");
    }
    static int entityWalks;
    public static void CountWalk() { if (current!.Host) entityWalks++; }

    // ---- after a Continue ----
    static readonly (string, double)[] CloseCrowd = { ("D", 13.0), ("E", 10.5), ("F", 11.75) }; // 30 px from one to the next
    static void RestoredFloor(bool steam) => RestoredWith(steam, CloseCrowd);
    // XFIX4. F and E stand in one cell, and D less than a pixel from F in the next one.
    static void RestoredCellEdge(bool steam) => RestoredWith(steam, new[] { ("D", 9.98), ("F", 10.01), ("E", 10.6) });
    static void RestoredWith(bool steam, (string, double)[] saved)
    {
        crowd = saved;
        Floor(steam); Joined("both on the main map");
        LoadSaved(MainMap); Joined("Continue");
        // The door scene takes 0.35 s. The enemies move before the guest's registry stands.
        void GoIn() { Cross(apartGuest, guestRooms.Rooms[40], 40); foreach (var mob in Living(guestRooms.Rooms[40]).ToArray()) Shift(mob, 9); Arrive(apartGuest); Play(1000); }
        GoIn();
        Owned("guest alone in a restored room", "D", "E", "F");
        RestoredTrips(GoIn);
    }
    static void RestoredTrips(Action goIn)
    {
        Strike(apartGuest, G("E"), 500); Play(200);
        Check(Roll(hostRooms.Rooms[40]) == "D,F" && H("E").destroyed, $"the kill reaches the right copy ([{Roll(hostRooms.Rooms[40])}])");
        for (int trip = 1; trip <= 2; trip++)
        {
            Walk(apartGuest, guestRooms.Main, 40); Joined("the guest goes back to the host");
            goIn();
            Check(Roll(hostRooms.Rooms[40]) == "D,F" && Roll(guestRooms.Rooms[40]) == "D,F" && loose.Count == 1,
                $"trip {trip}: the repeated word takes no neighbour (host [{Roll(hostRooms.Rooms[40])}], guest [{Roll(guestRooms.Rooms[40])}], {string.Join(" ", loose)})");
        }
        Walk(apartHost, hostRooms.Rooms[40], 40); Joined("the host follows");
        Rolls("after the reunion", "D,F", Room40);
        Check(replicasBuilt == 0 && SameIds("D", "F") && H("F").life == 90 && G("F").life == 90, $"one actor each, and the wounds of the right one ({replicasBuilt} replicas, F {H("F").life}/{G("F").life})");
    }
    // The save was made in the side room itself, so both PCs see its enemies for the first time when the room runs already.
    static void RestoredInside(bool steam) => RestoredHere(steam, CloseCrowd);
    // XFIX4. Two of them stand in one cell. What the partner calls each of them is an exact place, and he repeats it.
    static void RestoredOneCell(bool steam) => RestoredHere(steam, new[] { ("D", 13.0), ("E", 10.05), ("F", 10.95) });
    static void RestoredHere(bool steam, (string, double)[] saved)
    {
        crowd = saved;
        Floor(steam); Joined("both on the main map");
        LoadSaved(Room40, () => { foreach (var mob in Living(guestRooms.Rooms[40])) Shift(mob, 8); foreach (var mob in Living(hostRooms.Rooms[40])) Shift(mob, -3); });
        Walk(apartHost, hostRooms.Main, 40); Play(1000);
        Owned("guest alone where the Continue began", "D", "E", "F");
        RestoredTrips(() => { Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000); });
    }

    // ---- which one of them ----
    // Two of a kind are built in one cell.
    static void Twins(bool steam)
    {
        crowd = new[] { ("E", 10.5), ("E2", 10.5), ("F", 13.5) };
        Floor(steam); Joined("both on the main map");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Strike(apartGuest, G("E2"), 500); Strike(apartGuest, G("E"), 30); Play(200);
        Check(H("E2").destroyed && Roll(hostRooms.Rooms[40]) == "E,F", $"the kill of the second one reaches the second one ([{Roll(hostRooms.Rooms[40])}])");
        for (int trip = 1; trip <= 2; trip++)
        {
            Walk(apartGuest, guestRooms.Main, 40); Joined("the guest goes back to the host");
            Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
            Check(Roll(hostRooms.Rooms[40]) == "E,F" && Roll(guestRooms.Rooms[40]) == "E,F" && H("E").life == 70, $"trip {trip}: its twin lives on (host [{Roll(hostRooms.Rooms[40])}], E {H("E").life})");
        }
        Walk(apartHost, hostRooms.Rooms[40], 40); Joined("the host follows");
        Rolls("after the reunion", "E,F", Room40);
        Check(replicasBuilt == 0 && SameIds("E", "F"), $"one actor each ({replicasBuilt} replicas)");
    }
    // MOBFIX (ROOMFIX item 1). The guest is the first one in a room, kills one of two that were built in one cell and wounds the other one. The host
    // follows while he is still there and fights on.
    static void FollowedInside(bool steam)
    {
        crowd = new[] { ("E", 10.5), ("E2", 10.5), ("F", 13.5), ("Z", 20.5) };
        Entry.GetProperty("Instance")!.GetSetMethod(true)!.Invoke(null, new[] { entry });
        Chosen("Normal"); Floor(steam); Announced(); Mark(apartGuest); Mark(apartHost); Joined("both on the main map");
        Cross(apartGuest, guestRooms.Rooms[40], 40); Mark(apartGuest); Play(350); Arrive(apartGuest); Play(1000 + 2 * lagMs);
        Health("the guest is first in room 40", apartGuest, ("E", "150/150"), ("E2", "150/150"), ("F", "150/150"));
        Strike(apartGuest, G("E2"), 500); Strike(apartGuest, G("E"), 40); Shift(G("E"), 60); Play(100);
        Cross(apartHost, hostRooms.Rooms[40], 40); Mark(apartHost); Play(200);
        Strike(apartGuest, G("F"), 60); Strike(apartGuest, G("Z"), 500); Play(150);
        Arrive(apartHost); Joined("the host follows"); Play(300 + 2 * lagMs);
        Rolls("both in room 40", "E,F", Room40);
        Both("both in room 40", ("E", "110/150"), ("F", "90/150"));
        Check(replicasBuilt == 0 && SameIds("E", "F"), $"one actor each ({replicasBuilt} replicas)");
        Check(H("E2").destroyed && H("Z").destroyed && Drops(false, "E2") == 1 && Drops(false, "Z") == 1 && Drops(true, "E2") + Drops(true, "Z") <= 1 && loose.Count + Drops(true, "E2") + Drops(true, "Z") == 2,
            $"each dead one has left its loot once on each PC (host: {string.Join(" ", loose)}, {Drops(true, "Z")} died beside him)");
        Shared("both in room 40", "E", "F");
    }
    // GetMapHistory drops the host's birth history when he comes from a map that it cannot link to the old ones, for example from the
    // rift after a Continue. All his enemies then get new birth ids.
    static void HostForgets(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        Strike(apartGuest, G("A"), 30); Strike(apartGuest, G("B"), 500); Play(200);
        ForgetHistory();
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns");
        Rolls("main map", "A,C,Elite", MainMap);
        Check(replicasBuilt == 0 && SameIds("A", "C", "Elite") && H("A").life == 70 && Drops(false, "C") == 0, $"nobody is built again ({replicasBuilt} replicas)");
        Shared("both on the main map", "A", "C", "Elite");
    }
    static void ForgetHistory()
    {
        Use(apartHost);
        object?[] found = { apartHost.Net, null }; var stores = StaticField(Csf, "HostManifests")!;
        stores.GetType().GetMethod("TryGetValue")!.Invoke(stores, found);
        ((IDictionary)GetField(found[1]!, "Maps")!).Clear();
    }
    // The host's game has built this one while both were here. No manifest has named it yet when he leaves.
    static void SummonTogether(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        HostSummons("S", 20.5, 20); HostRegisters("S");
        var puppet = G("S");
        Check(replicasBuilt == 1 && SameIds("S"), $"the guest has a copy of the host's summon ({replicasBuilt} built)");
        // Too short for the guest to take the room over, then long enough for it.
        foreach (int ms in new[] { 200, 1000 })
        {
            Walk(apartHost, hostRooms.Rooms[40], 40); Play(ms);
            if (ms > 500) { cast[(false, "S")] = puppet; Owned("host away", "S"); }
            Walk(apartHost, hostRooms.Main, 40); Joined($"the host returns after {ms} ms");
            Check(replicasBuilt == 1 && !puppet.destroyed && SameIds("S", "A", "Elite"), $"away for {ms} ms: it is still the same copy ({replicasBuilt} built, destroyed={puppet.destroyed})");
        }
        Check(H("S").life == 90 && puppet.life == 90, $"and it keeps its wound ({H("S").life}/{puppet.life})");
    }
    // The host's game has built one more Zombie 48 px from F while he was there alone, and he has killed that one only.
    static void HostSummonDied(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(300);
        HostSummons("W", 15.5, 10);
        Strike(apartHost, H("W"), 500); LiveOn(apartHost);
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Check(Roll(guestRooms.Rooms[40]) == "E,F,P" && !loose.Any(l => l.StartsWith("guest", StringComparison.Ordinal)), $"the guest finds the others alive ([{Roll(guestRooms.Rooms[40])}] {string.Join(" ", loose)})");
        Walk(apartHost, hostRooms.Rooms[40], 40); Joined("the host follows");
        Rolls("after the reunion", "E,F,P", Room40);
        Check(replicasBuilt == 0 && SameIds("E", "F", "P"), $"one actor each ({replicasBuilt} replicas)");
    }
    // The rift's seed counts the levels that one process has generated. After a late join the guest's rift is another one.
    static void OtherRift(bool steam)
    {
        inRift = seat => seat.Host ? 10.5 : 11.5; // the same kind of enemy, one cell further
        Floor(steam); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rift, null); Play(300);
        Strike(apartHost, H("R"), 500); LiveOn(apartHost); Check(H("R").onDieDone, "the host clears his rift");
        Walk(apartHost, hostRooms.Main, null); Joined("the host returns from his rift");
        Walk(apartGuest, guestRooms.Rift, null); Play(1500);
        Check(Roll(guestRooms.Rift) == "R" && loose.Count == 0, $"what the host has killed in another rift is not here ([{Roll(guestRooms.Rift)}] {string.Join(" ", loose)})");
        Owned("guest alone in his rift", "R");
    }
    // The guest's strikes were on their way when the host's registry closed. He never applies them. The enemy then stands still.
    static void UnheardStrikes(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Strike(apartGuest, G("B"), 30);
        Check(G("B").life == 70 && H("B").life == 100, "fixture: the host has not heard the strike");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1500);
        Check(G("B").life == 70, "the damage on the bar is final");
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns");
        Check(H("B").life == 70 && G("B").life == 70, $"it counts on both PCs ({H("B").life}/{G("B").life})");
    }
    // The guest sets off a trap, or fights a summoner. Its next enemy is born when his turn is over.
    static void LateBirths(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Mob Born(string name, double x, bool elite = false)
        { Use(apartGuest); var mob = NewEnemy<dc.en.mob.Zombie>(guestRooms.Main, name, x, 20, 200, elite); cast[(false, name)] = mob; return mob; }
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        Walk(apartHost, hostRooms.Main, 40);
        for (int i = 0; i < 20 && OwnedRoom() != IntPtr.Zero; i++) Step(50);
        Check(OwnedRoom() == IntPtr.Zero, "the guest's turn is over");
        Born("Statue", 60.5, elite: true);
        Owned("built before the join", "Statue");
        Joined("the host is back");
        Born("Second", 62.5);
        Owned("built after the join", "Statue", "Second");
        Strike(apartGuest, G("Second"), 500); Play(6000);
        Born("Helper", 58.5);
        Owned("called by the one that only he has, later", "Statue", "Helper");
        Shared("the enemies of the floor", "A", "B", "Elite");
        Strike(apartGuest, G("Statue"), 5000); Strike(apartGuest, G("Helper"), 5000); Play(200);
        Check(G("Statue").onDieDone && G("Helper").onDieDone && Drops(false, "Statue") == 1, "he ends his fight with them");
        Born("Stray", 40.5);
        Shared("nothing is left of his fight, so a new enemy waits for the host's word", "Stray");
        Check(replicasBuilt == 0 && Roll(hostRooms.Main) == "A,B,C,Elite", $"the host has none of them ([{Roll(hostRooms.Main)}])");
    }
    // A trap that he has set off while the host walked out breaks open before the room is his.
    static void BornAtTheDoor(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Cross(apartHost, hostRooms.Rooms[40], 40); Arrive(apartHost);
        for (int i = 0; i < 40 && StaticField(Csf, "Turn") == null; i++) { Step(50); Use(apartGuest); }
        Check(OwnedRoom() == IntPtr.Zero && StaticField(Csf, "Turn") != null, "the guest knows that the host has left, and the room is not his yet");
        Use(apartGuest);
        cast[(false, "Statue")] = NewEnemy<dc.en.mob.Zombie>(guestRooms.Main, "Statue", 60.5, 20, 200, elite: true);
        Play(1000);
        Owned("guest alone", "Statue", "A");
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns");
        Check(!G("Statue").destroyed && Drops(false, "Statue") == 0, "his fight goes on");
        Owned("both on the main map", "Statue");
        Shared("the enemies of the floor", "A", "Elite");
        Strike(apartGuest, G("Statue"), 5000);
        Check(G("Statue").onDieDone && Drops(false, "Statue") == 1 && replicasBuilt == 0, "and he ends it");
    }
    // The consumer of the frame settles a birth of the guest's own game beside the host. Part 19 closes it while the guest is alone.
    static void InstallBirths()
    {
        // The part of the strikes' install that names the ticket.
        FieldOf(Mobs, "ClientWireIndex").SetValue(null, Csf.GetMethod("ClientWireIndex", Static)!.CreateDelegate(typeof(Func<NetNode, ulong>)));
        registryInitial = RegistryState.Select(f => f.GetValue(null)).ToArray();
        Properties(typeof(dc.Entity), "spr");
        Stub(typeof(ArrayObj).GetMethod("setDyn"), nameof(ArraySet));
        foreach (var kind in new[] { typeof(dc.en.mob.ShopMimic), typeof(dc.en.mob.FlyingCrow) }) Stub(kind.GetMethod("onDie", Type.EmptyTypes), nameof(MobDies));
    }
    // plan: a statue, an elite shrine or an egg builds it with Level.attachMob.
    static Mob Bears(Peer seat, Type type, string name, double x, int life = 200, bool plan = false, Level? room = null)
    {
        Use(seat);
        var main = room ?? (seat.Host ? hostRooms.Main : guestRooms.Main);
        var mob = NewEnemy(type, main, name, x, 20, life, elite: plan); cast[(seat.Host, name)] = mob;
        mob._level = null!; // Entity's constructor registers it before it knows its level
        Mobs.GetMethod("Hook_Level_registerEntity", Static)!.Invoke(null, new object[] { (Hook_Level.orig_registerEntity)((_, _) => { }), main, mob });
        mob._level = main;
        if (plan) Attach(main, mob);
        return mob;
    }
    static void Frames(int ms) { for (int t = 0; t < ms; t += 50) { Play(50); Use(apartGuest); Call(Mobs, "RunClientIncomingFrameConsume", apartGuest.Net); } }
    // GAMEFIXB. The guest's own game bears an enemy beside the host: one that waits for the host's row, and the mimic of a shop, which no
    // row can show. Then the host walks out.
    static void HeldBirth(bool steam) => Held(steam, playedBefore: false);
    // XFIX3A. The guest has had this room alone once, so its roster takes note of every later birth.
    static void HeldPlayed(bool steam) => Held(steam, playedBefore: true);
    static void PlayedOnce()
    {
        Walk(apartHost, hostRooms.Rooms[40], 40); Frames(1000);
        Check(OwnedRoom() != IntPtr.Zero, "fixture: the guest has had the main map alone once");
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns for the first time");
        Frames(6000);
    }
    static void Held(bool steam, bool playedBefore)
    {
        InstallBirths();
        if (playedBefore) Chosen("Normal");
        Floor(steam); if (playedBefore) Announced(); Joined("both on the main map");
        if (playedBefore) PlayedOnce();
        int full = playedBefore ? 300 : 200;
        var mimic = Bears(apartGuest, typeof(dc.en.mob.ShopMimic), "Mimic", 20.5);
        Frames(100);
        Check(mimic.maxLife == full, $"the mimic has {Hp(mimic)} HP, expected {full}");
        Owned("woken by the guest's purchase beside the host", "Mimic");
        var summon = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Summon", 25.5);
        Frames(100);
        bool Waits(Mob mob) => !mob.visible && mob.life <= 0 && !All(guestRooms.Main.entities).Contains(mob);
        bool held = Waits(summon);
        Walk(apartHost, hostRooms.Rooms[40], 40); Frames(1000);
        Check(held && OwnedRoom() != IntPtr.Zero && summon.visible && !summon.destroyed && summon.life == full, $"it was out of sight beside the host ({held}) and comes back with the room (shown={summon.visible}, {summon.life} HP)");
        Owned("the host is away", "Summon", "Mimic", "A");
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns");
        Frames(200);
        Owned("the host is back", "Summon", "Mimic");
        Shared("the enemies of the floor", "A", "Elite");
        Check(replicasBuilt == 0 && Roll(hostRooms.Main) == "A,B,C,Elite", $"the host has none of them ([{Roll(hostRooms.Main)}], {replicasBuilt} replicas)");
        if (playedBefore)
        {
            // What is his makes no later birth his: that one still waits for the host's row.
            Frames(6000);
            var next = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Next", 28.5);
            Frames(100);
            Check(Waits(next), $"a later summon waits out of sight ({Body(next)})");
        }
        Strike(apartGuest, mimic, 5000); Strike(apartGuest, summon, 5000); Play(200);
        Check(mimic.onDieDone && Drops(false, "Mimic") == 1, "he kills the mimic and gets its loot once");
        Check(summon.onDieDone && Drops(false, "Summon") == 1, "and the summon");
    }
    // The guest walks out and back while the host stays. The mimic that he has paid for is still there.
    static void MimicGuestWalks(bool steam)
    {
        InstallBirths();
        Floor(steam); Joined("both on the main map"); PlayedOnce();
        var mimic = Bears(apartGuest, typeof(dc.en.mob.ShopMimic), "Mimic", 20.5);
        Frames(100); Owned("beside the host", "Mimic");
        Walk(apartGuest, guestRooms.Rooms[41], 41); Frames(1000);
        Walk(apartGuest, guestRooms.Main, 41); Joined("the guest is back with the host"); Frames(300);
        Check(!mimic.destroyed && mimic.life == 190, $"the mimic waits for him ({Body(mimic)})");
        Owned("beside the host again", "Mimic");
        Strike(apartGuest, mimic, 5000); Play(200);
        Check(mimic.onDieDone && Drops(false, "Mimic") == 1, "and he gets its loot once");
    }
    // XFIX3A. The guest sets off an elite of the level plan beside the host. His summon is born just before the host walks out, so it is not
    // hidden yet. The fight with both begins when the room is his, and goes on when the host is back.
    static void PlannedBeside(bool steam)
    {
        InstallBirths();
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        var statue = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Statue", 60.5, 400, plan: true);
        Frames(7000);
        Check(!statue.destroyed && statue.visible && statue.life == 400, $"it stands there and waits for the host's row ({Body(statue)})");
        Shared("beside the host", "Statue");
        var late = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Late", 40.5);
        Walk(apartHost, hostRooms.Rooms[40], 40); Frames(1000);
        Check(OwnedRoom() != IntPtr.Zero, "the room is the guest's");
        Health("the host is away", apartGuest, ("Elite", "600/600"), ("Statue", "600/600"), ("Late", "300/300"));
        Owned("the host is away", "Statue", "Late");
        Strike(apartGuest, statue, 100);
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns"); Frames(300);
        Check(!statue.destroyed && !late.destroyed, $"his fight goes on ({Body(statue)}, {Body(late)}, loose [{string.Join(" ", loose)}])");
        Health("the host is back", apartGuest, ("Statue", "490/600"), ("Late", "290/300"));
        Owned("the host is back", "Statue", "Late");
        Shared("the enemies of the floor", "A", "Elite");
        // Now the host sets off his own one. It is the same elite, and the guest's one becomes the host's.
        Bears(apartHost, typeof(dc.en.mob.Zombie), "Statue", 60.5, 400, plan: true); HostNames("Statue"); Play(200);
        HostRegisters("Statue"); Frames(300); cast[(false, "Statue")] = statue;
        Check(replicasBuilt == 0 && SameIds("Statue"), $"the host's own one takes it over ({replicasBuilt} replicas)");
        Shared("the host's elite", "Statue");
        KilledByHost("Statue");
        Check(statue.onDieDone && Drops(false, "Statue") == 1, $"it dies with its loot ({Body(statue)})");
    }
    // The guest has set off the elite alone and killed it. The host's own one is a replica on his screen then. It must not stand there with
    // 0 HP for the rest of the floor when the host has killed it, also if the guest has left the room and come back before that.
    static void PlannedAlone(bool steam)
    {
        InstallBirths();
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Frames(1000);
        var statue = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Statue", 60.5, 400, plan: true); Frames(300);
        Health("set off alone", apartGuest, ("Statue", "600/600"));
        Strike(apartGuest, statue, 5000); Frames(300);
        Check(statue.onDieDone && Drops(false, "Statue") == 1, "the guest kills it and gets its loot");
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns"); Frames(300);
        Walk(apartGuest, guestRooms.Rooms[41], 41); Frames(1000);
        Walk(apartGuest, guestRooms.Main, 41); Joined("the guest is back with the host"); Frames(300);
        Bears(apartHost, typeof(dc.en.mob.Zombie), "Statue", 60.5, 400, plan: true); HostNames("Statue"); Play(200);
        HostRegisters("Statue"); Frames(300);
        var copy = G("Statue");
        Check(replicasBuilt == 1 && !ReferenceEquals(copy, statue) && copy.life > 0, $"the guest sees the host's own one ({Body(copy)}, {replicasBuilt} replicas)");
        KilledByHost("Statue");
        Check(copy.onDieDone && copy.destroyed && Roll(guestRooms.Main) == "A,B,C,Elite", $"it dies on both PCs ({Body(copy)}, guest [{Roll(guestRooms.Main)}])");
        Check(Drops(false, "Statue") == 1, "the guest's loot stays as it was");
    }
    // XFIX4. The guest goes through another room, in which his game bears an enemy.
    static void ThroughAnotherRoom()
    {
        Walk(apartGuest, guestRooms.Rooms[41], 41); Frames(600);
        Bears(apartGuest, typeof(dc.en.mob.Archer), "Elsewhere", 20.5, room: guestRooms.Rooms[41]); Frames(300);
        Walk(apartGuest, guestRooms.Main, 41);
    }
    // XFIX4. He fights an elite of the plan alone and goes through another room in the middle of it. The host sets off his own one
    // when the guest has ended the fight (killed) or has left the enemy alive.
    static void PlannedElsewhere(bool steam)
    {
        InstallBirths();
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Frames(1000);
        var killed = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Statue", 60.5, 400, plan: true);
        var alive = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Other", 70.5, 400, plan: true); Frames(300);
        Strike(apartGuest, killed, 100); Strike(apartGuest, alive, 100);
        ThroughAnotherRoom(); Frames(1000);
        Owned("back in the room", "Statue", "Other");
        Strike(apartGuest, killed, 5000); Frames(300);
        Check(killed.onDieDone && Drops(false, "Statue") == 1, "the guest kills one of them and gets its loot");
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns"); Frames(300);
        Owned("beside the host", "Other");
        foreach (var name in new[] { "Statue", "Other" })
        { Bears(apartHost, typeof(dc.en.mob.Zombie), name, name == "Statue" ? 60.5 : 70.5, 400, plan: true); HostNames(name); Play(200); HostRegisters(name); Frames(300); }
        var copy = G("Statue");
        Check(copy != null && !ReferenceEquals(copy, killed) && copy.life > 0, $"the guest sees the host's own one ({(copy == null ? "nothing" : Body(copy))})");
        Check(ReferenceEquals(G("Other"), alive) && replicasBuilt == 1 && Living(guestRooms.Main).Count() == 6,
            $"the one that lives is taken over, and there is no second one ({replicasBuilt} replicas, guest [{Roll(guestRooms.Main)}])");
        KilledByHost("Statue");
        Check(copy != null && copy.onDieDone && copy.destroyed, $"the host's one dies on both PCs ({(copy == null ? "nothing" : Body(copy))})");
        Check(Drops(false, "Statue") == 1, "the guest's loot stays as it was");
    }
    // XFIX4. He sets it off beside the host and walks out and back before the fight. It waits for the host's one, and it is the guest's
    // fight when the host leaves.
    static void PlannedGuestWalks(bool steam) => PlannedWalk(steam, playedBefore: true, elsewhere: false);
    static void PlannedGuestWalksFirst(bool steam) => PlannedWalk(steam, playedBefore: false, elsewhere: true);
    static void PlannedWalk(bool steam, bool playedBefore, bool elsewhere)
    {
        InstallBirths();
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        if (playedBefore) PlayedOnce();
        var statue = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Statue", 60.5, 400, plan: true); Frames(300);
        if (elsewhere) ThroughAnotherRoom(); else { Walk(apartGuest, guestRooms.Rooms[41], 41); Frames(1000); Walk(apartGuest, guestRooms.Main, 41); }
        Joined("the guest is back with the host"); Frames(300);
        Check(!statue.destroyed && statue.life == 400, $"it waits for the host's one ({Body(statue)})");
        Shared("beside the host", "Statue");
        Walk(apartHost, hostRooms.Rooms[40], 40); Frames(1000);
        Health("the host is away", apartGuest, ("Statue", "600/600"));
        Owned("the host is away", "Statue");
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns"); Frames(300);
        Check(!statue.destroyed, $"his fight goes on ({Body(statue)})");
        Bears(apartHost, typeof(dc.en.mob.Zombie), "Statue", 60.5, 400, plan: true); HostNames("Statue"); Play(200);
        HostRegisters("Statue"); Frames(300);
        Check(replicasBuilt == 0 && ReferenceEquals(G("Statue"), statue) && SameIds("Statue"), $"the host's own one takes it over ({replicasBuilt} replicas)");
        // It is the host's now, also when the guest walks out and back once more. So it does not outlive the host's one.
        Walk(apartGuest, guestRooms.Rooms[41], 41); Frames(1000);
        Strike(apartHost, H("Statue"), 5000); LiveOn(apartHost); Play(300);
        Walk(apartGuest, guestRooms.Main, 41); Joined("the guest is back once more"); Frames(300);
        Check(statue.destroyed && Living(guestRooms.Main).Count() == 4, $"the host has killed it while the guest was away ({Body(statue)})");
    }
    // XFIX4. The host's one of an elite has taken the guest's one over, and he kills it while the guest is in another room. Then he loses his history, so
    // no row names it any more. It must not wait for a second one.
    static void PlannedForgotten(bool steam)
    {
        InstallBirths();
        Floor(steam); Joined("both on the main map"); PlayedOnce();
        var statue = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Statue", 60.5, 400, plan: true); Frames(300);
        Bears(apartHost, typeof(dc.en.mob.Zombie), "Statue", 60.5, 400, plan: true); HostNames("Statue"); Play(200); HostRegisters("Statue"); Frames(300);
        Check(replicasBuilt == 0 && SameIds("Statue"), "the host's own one takes it over");
        Walk(apartGuest, guestRooms.Rooms[41], 41); Frames(1000);
        Strike(apartHost, H("Statue"), 5000); LiveOn(apartHost);
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(500); ForgetHistory(); Walk(apartHost, hostRooms.Main, 40); Play(500);
        Walk(apartGuest, guestRooms.Main, 41); Joined("the guest is back"); Frames(300);
        Check(statue.destroyed && Roll(guestRooms.Main) == "A,B,C,Elite" && replicasBuilt == 0, $"it is gone ({Body(statue)}, guest [{Roll(guestRooms.Main)}], {replicasBuilt} replicas)");
    }
    // XFIX4. The host's one has taken over what the guest has fought alone, by a line of the registry. The guest walks out, the host leaves too, and
    // the guest comes back alone. What he does then is news for the host.
    static void PlannedReturnsAlone(bool steam)
    {
        InstallBirths();
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Frames(1000);
        foreach (var (name, x) in new[] { ("Statue", 60.5), ("Other", 70.5) }) Bears(apartGuest, typeof(dc.en.mob.Zombie), name, x, 400, plan: true);
        Bears(apartGuest, typeof(dc.en.mob.Zombie), "Summon", 26.5); Frames(300);
        var own = new[] { "Statue", "Other", "Summon" }.ToDictionary(n => n, G);
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns"); Frames(300);
        foreach (var (name, x, plan) in new[] { ("Statue", 60.5, true), ("Other", 70.5, true), ("Summon", 26.5, false) })
        { Bears(apartHost, typeof(dc.en.mob.Zombie), name, x, plan ? 400 : 200, plan); HostNames(name); Play(200); HostRegisters(name); Frames(300); }
        Check(replicasBuilt == 0 && own.All(o => ReferenceEquals(G(o.Key), o.Value)) && SameIds("Statue", "Other", "Summon"), $"the host's own ones take them over ({replicasBuilt} replicas)");
        Walk(apartGuest, guestRooms.Rooms[41], 41); Frames(1000);
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(500);
        Walk(apartGuest, guestRooms.Main, 41); Frames(1000);
        Owned("the guest is alone there again", "Statue", "Other", "Summon");
        Strike(apartGuest, own["Statue"], 5000); Strike(apartGuest, own["Summon"], 5000); Frames(300);
        Check(own["Statue"].onDieDone && Drops(false, "Statue") == 1, "he kills the elite and gets its loot");
        Check(H("Statue").destroyed && H("Summon").destroyed, $"the host's ones are gone at once ({Body(H("Statue"))}, {Body(H("Summon"))})");
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns again"); Frames(300);
        Check(Roll(hostRooms.Main) == "A,B,C,Elite,Other" && Roll(guestRooms.Main) == "A,B,C,Elite,Other" && replicasBuilt == 0 && SameIds("Other"),
            $"nobody has risen again (host [{Roll(hostRooms.Main)}], guest [{Roll(guestRooms.Main)}], {replicasBuilt} replicas)");
        Check(H("Other").life == own["Other"].life && own["Other"].life == own["Other"].maxLife - 10, $"the wound of the other elite counts on both PCs ({Hp(H("Other"))}, {Hp(own["Other"])})");
        Shared("both on the main map", "Other", "A");
    }
    // XFIX4. The host's one of an elite has taken the guest's one over. A later summon of the guest's game waits for a row like any other.
    static void PlannedThenSummon(bool steam)
    {
        InstallBirths();
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Frames(1000);
        var statue = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Statue", 60.5, 400, plan: true); Frames(300);
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns"); Frames(300);
        Owned("beside the host", "Statue");
        Bears(apartHost, typeof(dc.en.mob.Zombie), "Statue", 60.5, 400, plan: true); HostNames("Statue"); Play(200);
        HostRegisters("Statue"); Frames(300);
        Check(ReferenceEquals(G("Statue"), statue) && SameIds("Statue"), "the host's own one takes it over");
        Frames(6000);
        // One attack of the host's enemy bears a summon on both PCs, not in the same cell.
        Bears(apartHost, typeof(dc.en.mob.Zombie), "Summon", 28.5); HostNames("Summon"); Play(100);
        var own = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Own", 29.5); Frames(100);
        Check(!own.visible && own.life <= 0, $"the guest's one waits out of sight ({Body(own)}, visible={own.visible})");
        HostRegisters("Summon"); Frames(1000);
        Check(!own.visible && own.life <= 0 && Living(guestRooms.Main).Count() == 6 && Living(hostRooms.Main).Count() == 6, $"one summon on each PC (host [{Roll(hostRooms.Main)}], guest [{Roll(guestRooms.Main)}])");
        Shared("the host's enemies", "Statue", "Summon");
    }
    // XFIX4. The host's row has shown his summon already. The guest's game bears the same one a cell further, and in that moment the host
    // walks out. What the level plan has, and a summon at another place, stays his.
    static void TwinAtTheDoor(bool steam)
    {
        InstallBirths();
        Floor(steam); Joined("both on the main map");
        Bears(apartHost, typeof(dc.en.mob.Zombie), "Summon", 28.5, 100); HostNames("Summon"); Play(100);
        HostRegisters("Summon"); Frames(100);
        var copy = G("Summon");
        Check(replicasBuilt == 1 && copy.life == 100, "the guest sees the host's summon");
        Walk(apartHost, hostRooms.Rooms[40], 40);
        for (int i = 0; i < 40 && StaticField(Csf, "Turn") == null; i++) { Step(50); Use(apartGuest); }
        Check(OwnedRoom() == IntPtr.Zero, "the host has left, and the room is not the guest's yet");
        var twin = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Twin", 29.5, 100);
        var far = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Far", 38.5, 100);
        var statue = Bears(apartGuest, typeof(dc.en.mob.Zombie), "Statue", 27.5, 100, plan: true);
        Frames(1000);
        Check(OwnedRoom() != IntPtr.Zero && twin.destroyed && Drops(false, "Twin") == 0 && loose.Count == 0, $"the second copy goes without loot ({Body(twin)})");
        Check(!copy.destroyed && !far.destroyed && far.visible && !statue.destroyed, $"the other ones stay ({Body(copy)}, {Body(far)}, {Body(statue)})");
        Owned("the host is away", "Summon", "Far", "Statue");
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns"); Frames(300);
        Check(Roll(hostRooms.Main) == "A,B,C,Elite,Summon" && Living(guestRooms.Main).Count() == 7 && SameIds("Summon"), $"one summon on each PC (host [{Roll(hostRooms.Main)}], guest [{Roll(guestRooms.Main)}])");
        Owned("the host is back", "Far", "Statue");
    }
    // XFIX4. The host buys the item of a shop, and its mimic wakes on his PC only. He kills it. The guest buys the same item later, and his own
    // mimic wakes in the same cell. The old death must not reach it. The same holds for a crow.
    static void OldDeathMimic(bool steam) => OldDeath(steam, typeof(dc.en.mob.ShopMimic));
    static void OldDeathCrow(bool steam) => OldDeath(steam, typeof(dc.en.mob.FlyingCrow));
    static void OldDeath(bool steam, Type type)
    {
        InstallBirths();
        Floor(steam); Joined("both on the main map");
        Bears(apartHost, type, "X", 20.5); HostNames("X"); Play(100);
        HostRegisters("X"); Frames(300);
        Check(replicasBuilt == 0 && G("X") == null, "the guest cannot see the host's one");
        KilledByHost("X");
        var own = Bears(apartGuest, type, "X", 20.5); Frames(500);
        Check(!own.onDieDone && !own.destroyed && own.life == 200, $"the guest's own one lives ({Body(own)})");
        if (own.destroyed) return;
        Owned("beside the host", "X");
        Walk(apartHost, hostRooms.Rooms[40], 40); Frames(1000);
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns"); Frames(300);
        Check(!own.onDieDone && !own.destroyed && own.life == 190, $"and after the next meeting, which names the dead one again ({Body(own)})");
        if (own.destroyed) return;
        Strike(apartGuest, own, 5000); Play(200);
        Check(own.onDieDone && Drops(false, "X") == 1, "he kills it and gets its loot once");
    }
    // XFIX4. Native feet: a standing enemy has the lower edge of its cell as its place. The host puts his own enemies where the guest says that
    // they stand. In the cell below, which is the floor, they would fall through it (f949) and pay for the fall (f1094).
    static void Feet(Mob mob, int floor, double x) { mob.cx = (int)x; mob.xr = x - (int)x; mob.cy = floor - 1; mob.yr = 1; mob.dy = 0; mob.hasGravity = true; }
    static bool Stands(Mob mob, int floor) => mob.cy == floor - 1 && mob.yr is > .7 and <= 1 && mob.dy == 0 && mob.bdy == 0;
    static string Place(Mob mob) => $"cell {mob.cx},{mob.cy} yr={mob.yr:0.###} dy={mob.dy:0.##}";
    static void FeetOnTheGround(bool steam)
    {
        Entry.GetProperty("Instance")!.GetSetMethod(true)!.Invoke(null, new[] { entry });
        Floor(steam); Mark(apartGuest); Mark(apartHost); Joined("both on the main map");
        foreach (var name in new[] { "A", "B", "C", "Elite" }) { Feet(H(name), 20, H(name).cx + .5); Feet(G(name), 20, G(name).cx + .5); }
        H("B").dy = .4; H("B").bdy = .1; // the host leaves while this one falls
        H("C").hasGravity = false; // and while this one leaps (TeleJump f7136)
        Cross(apartHost, hostRooms.Rooms[40], 40); Mark(apartHost); Play(350); Arrive(apartHost); Play(1500);
        Feet(G("A"), 20, 40.5); Feet(G("B"), 26, 16.5); Feet(G("C"), 14, 36.5); Feet(G("Elite"), 14, 50.5); Strike(apartGuest, G("A"), 20);
        Cross(apartHost, hostRooms.Main, 40); Mark(apartHost); Play(Math.Max(200, 2 * lagMs + 50)); // his marker, and the guest's word about it
        Check(H("A").life == 80 && H("A").cx == 40 && Stands(H("A"), 20), $"before his door scene ends, A stands where the guest fights it ({Place(H("A"))})");
        Check(H("B").cx == 16 && Stands(H("B"), 26) && Math.Abs(H("B").fallStartY - 26 * 24) < 1, $"six cells lower, B stands, does not fall on and pays for no fall ({Place(H("B"))} from {H("B").fallStartY:0.##})");
        Check(Stands(H("Elite"), 14), $"the elite stands on the upper floor ({Place(H("Elite"))})");
        Check(H("C").cx == 36 && Stands(H("C"), 14), $"so does the one that was leaping ({Place(H("C"))})");
        Feet(G("A"), 20, 45.5); Play(150); Arrive(apartHost); Joined("the host is back");
        Check(Stands(H("A"), 20) && Math.Abs(H("A").cx - 45) <= 1, $"the last word of the guest puts it on the ground as well ({Place(H("A"))})");
        Rolls("after the return", "A,B,C,Elite", MainMap);
        Check(replicasBuilt == 0 && SameIds("A", "B", "C", "Elite"), $"one actor each ({replicasBuilt} replicas)");
        // One that flies has any place in its cell.
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        G("C").hasGravity = H("C").hasGravity = false; G("C").cx = 35; G("C").cy = 9; G("C").yr = .4;
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns again");
        Check(H("C").cx == 35 && H("C").cy == 9 && Math.Abs(H("C").yr - .4) < .01, $"a flying one hangs where it was ({Place(H("C"))})");
    }
    // XFIX4. Two Fugitives hang under the ceiling without gravity until a hero comes below them (f20191, f20201). The guest walks in alone, and they
    // drop on him. In the host's hidden room they still hang there.
    static void AmbushHasFallen(bool steam)
    {
        var kind = typeof(dc.en.mob.Fugitive);
        movers = new (Type, string, int, Func<bool, (double, double)>)[] { (kind, "Left", 40, _ => (38.5, 3)), (kind, "Right", 40, _ => (43.5, 3)), (kind, "Far", 60, _ => (60.5, 3)) };
        Floor(steam); Joined("both on the main map");
        foreach (var name in new[] { "Left", "Right", "Far" }) { Feet(H(name), 4, H(name).cx + .5); Feet(G(name), 4, G(name).cx + .5); H(name).hasGravity = G(name).hasGravity = false; }
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Feet(G("Left"), 11, 37.5); Feet(G("Right"), 11, 41.5); Strike(apartGuest, G("Left"), 20);
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(200);
        Check(new[] { "Left", "Right" }.All(n => Stands(H(n), 11) && H(n).hasGravity) && H("Left").cx == 37 && H("Right").cx == 41,
            $"the pair stands where the guest fights it, with gravity ({Place(H("Left"))}, {Place(H("Right"))}, dropped [{string.Join(",", dropped)}])");
        Check(H("Far").cy == 3 && !H("Far").hasGravity && !dropped.Contains("Far"), $"one that nobody has come near still hangs there ({Place(H("Far"))})");
        Joined("the host follows");
        Check(replicasBuilt == 0 && SameIds("Left", "Right", "Far") && H("Left").life == 80 && G("Left").life == 80, $"one actor each ({replicasBuilt} replicas)");
    }
    // MOBFIX. The pair has dropped on the host while he was there alone. The guest walks in at the other end of the room, where his copies sleep.
    static void AmbushFellFarAway(bool steam)
    {
        var kind = typeof(dc.en.mob.Fugitive);
        movers = new (Type, string, int, Func<bool, (double, double)>)[] { (kind, "Left", 40, _ => (38.5, 4)), (kind, "Right", 40, _ => (43.5, 4)), (kind, "Far", 60, _ => (60.5, 4)) };
        Floor(steam); Joined("both on the main map");
        foreach (var name in new[] { "Left", "Right", "Far" }) { Feet(H(name), 4, H(name).cx + .5); Feet(G(name), 4, G(name).cx + .5); H(name).hasGravity = G(name).hasGravity = false; Cull(G(name), true); }
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(500);
        foreach (var (name, x) in new[] { ("Left", 37.5), ("Right", 41.5) }) { Feet(H(name), 11, x); H(name).hasGravity = true; }
        Walk(apartGuest, guestRooms.Rooms[40], 40); Joined("the guest follows");
        Check(new[] { "Left", "Right" }.All(n => Stands(G(n), 11) && G(n).hasGravity) && G("Left").cx == 37 && G("Right").cx == 41,
            $"his copies stand on the ground, with gravity ({Place(G("Left"))} gravity={G("Left").hasGravity}, {Place(G("Right"))} gravity={G("Right").hasGravity})");
        Check(G("Far").cy == 3 && !G("Far").hasGravity && !dropped.Contains("Far"), $"one that nobody has come near still hangs there ({Place(G("Far"))})");
        Check(replicasBuilt == 0 && SameIds("Left", "Right", "Far"), $"one actor each ({replicasBuilt} replicas)");
    }
    // The host kills an enemy beside the guest, and the guest hears it.
    static void KilledByHost(string name)
    {
        int id = IdOf(apartHost, H(name)), token = (int)StaticField(Mobs, "s_levelIdentityToken")!;
        var die = new NetNode.MobDie(1, id, PxOf(H(name)), H(name).cy * 24, token, (string)Mobs.GetMethod("BuildMobStateTypeSignature", Static)!.Invoke(null, new object[] { H(name) })!);
        Strike(apartHost, H(name), 5000); LiveOn(apartHost);
        Use(apartGuest);
        Mobs.GetMethod("ApplyIncomingMobDies", Static)!.Invoke(null, new object[] { new List<NetNode.MobDie> { die } });
        Frames(1000);
    }
    // A summon of the host that the guest knows by its registry line only. He walks out first and comes back when the host has left, so the
    // enemy stands there without an id. It is still the host's: one that has walked away from its birth place must not be there twice.
    static void OldSummon(bool steam)
    {
        InstallBirths();
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        HostSummons("S", 20.5, 20); HostRegisters("S");
        var puppet = G("S");
        Check(puppet != null && replicasBuilt == 1, "the guest has a copy of the host's summon");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Frames(1000);
        Walk(apartHost, hostRooms.Rooms[41], 41); Play(500);
        Walk(apartGuest, guestRooms.Main, 40); Frames(1000);
        Check(OwnedRoom() != IntPtr.Zero && IdOf(apartGuest, puppet!) == 0, "the guest has the room alone, and the copy has no id");
        Shift(puppet!, 20 * 24); LiveOn(apartGuest); cast[(false, "S")] = puppet!;
        Owned("the guest alone", "S");
        Walk(apartHost, hostRooms.Main, 41); Joined("the host returns"); Frames(300);
        Check(Living(hostRooms.Main).Count() == 5 && Living(guestRooms.Main).Count() == 5, $"both see the same enemies (host [{Roll(hostRooms.Main)}], guest [{Roll(guestRooms.Main)}])");
        Check(replicasBuilt == 1 && !puppet!.destroyed && SameIds("S") && Math.Abs(PxOf(H("S")) - PxOf(puppet)) <= 24 && H("S").life == puppet.life && puppet.life == puppet.maxLife - 10,
            $"it is still the same copy, with its wound and at its place ({replicasBuilt} replicas, host {Hp(H("S"))} {PxOf(H("S")):0}, guest {Hp(puppet!)} {PxOf(puppet!):0})");
    }
    // GAMEFIXE. The worm of a WormZombie is built from its row. The guest knows it from the manifest of the first meeting, and at every later one it is
    // the same enemy: once on each PC, under the host's number.
    static void MeetWorm(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        HostSummons("Worm", 20.5, 20, typeof(dc.en.mob.S_Worm));
        void Together(string what)
        {
            Joined(what);
            var his = Living(hostRooms.Main).OfType<dc.en.mob.S_Worm>().ToArray(); var own = Living(guestRooms.Main).OfType<dc.en.mob.S_Worm>().ToArray();
            bool one = his.Length == 1 && own.Length == 1;
            if (one) cast[(false, "Worm")] = own[0];
            Check(one && Living(hostRooms.Main).Count() == 5 && Living(guestRooms.Main).Count() == 5 && replicasBuilt == 1 && SameIds("A", "B", "C", "Elite", "Worm"),
                $"{what}: one worm on each PC, under one number (host [{Roll(hostRooms.Main)}], guest [{Roll(guestRooms.Main)}], {replicasBuilt} replicas)");
            Shared(what, one ? new[] { "A", "Elite", "Worm" } : new[] { "A", "Elite" });
        }
        for (int trip = 1; trip <= 2; trip++)
        {
            Walk(apartHost, hostRooms.Rooms[41], 41); Play(1000);
            Owned("the host is away", trip == 1 ? new[] { "A" } : new[] { "A", "Worm" });
            Walk(apartHost, hostRooms.Main, 41); Together("the host returns " + trip);
        }
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Walk(apartGuest, guestRooms.Main, 40); Together("the guest returns");
        Check(!Lines.Has("no-native-or-replica"), "no row is left without its enemy");
        LiveOn(apartHost);
    }
    // XFIX3A. A crow and the mimic of a shop have no constructor that the mod can call, so no row brings the host's one to the guest.
    // The two meet all the same: the host goes and returns, then the guest does.
    static void MeetCrow(bool steam) => MeetUnbuildable(steam, typeof(dc.en.mob.FlyingCrow));
    static void MeetMimic(bool steam) => MeetUnbuildable(steam, typeof(dc.en.mob.ShopMimic));
    static void MeetUnbuildable(bool steam, Type type)
    {
        Floor(steam); Joined("both on the main map");
        HostSummons("X", 20.5, 20, type);
        void Together(string what)
        {
            Joined(what);
            Check(Roll(hostRooms.Main) == "A,B,C,Elite,X" && Roll(guestRooms.Main) == "A,B,C,Elite" && replicasBuilt == 0 && SameIds("A", "B", "C", "Elite"),
                $"{what}: only the {type.Name} is missing (host [{Roll(hostRooms.Main)}], guest [{Roll(guestRooms.Main)}], {replicasBuilt} replicas)");
            Use(apartGuest);
            Check(((IDictionary)StaticField(Mobs, "IdToMob")!).Count == 4 && !lastStates.ContainsKey(IdOf(apartHost, H("X"))), what + ": nothing is stored for it");
            Shared(what, "A", "Elite");
        }
        for (int trip = 1; trip <= 2; trip++)
        {
            Walk(apartHost, hostRooms.Rooms[41], 41); Play(1000);
            Owned("the host is away", "A");
            Walk(apartHost, hostRooms.Main, 41); Together("the host returns " + trip);
        }
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Walk(apartGuest, guestRooms.Main, 40); Together("the guest returns");
        Check(Lines.Has("no-native-or-replica"), "the log names it");
        LiveOn(apartHost);
    }
    // A boss is another thing: without him the guest cannot play the fight, so the join still ends.
    static void MeetBoss(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        HostSummons("Boss", 20.5, 20, typeof(dc.en.mob.boss.KingsHand)); broken = "KingsHand";
        Walk(apartHost, hostRooms.Rooms[41], 41); Play(1000);
        Walk(apartHost, hostRooms.Main, 41);
        int ms = Meet();
        Check(ms < 0 && Aborts > 0 && Lines.Has("Cannot create live snapshot replica KingsHand"), $"a boss that cannot be built ends the join ({ms} ms, {Aborts} aborts)");
    }
    // MOBFIX. An enemy of the host falls out of the map, or its script takes it away: Entity.onLeaveMap (f941) and others call destroy without onDie. The
    // level clocks run, because a manifest names its time and a guest takes no older row.
    static void Clocks() { foreach (var rooms in new[] { hostRooms, guestRooms }) foreach (var level in rooms.Rooms.Values.Append(rooms.Main).Append(rooms.Rift)) level.ftime = 5000; }
    static void Departs(string name) { Use(apartHost); H(name).destroy(); LiveOn(apartHost); }
    // The host's flush of a frame, its lines to the guest, and his consumer.
    static void Rows(int ms)
    {
        for (int t = 0; t < ms; t += 50)
        {
            Play(50);
            Use(apartHost); apartHost.Hero._level.ftime += 3;
            Call(Mobs, "FlushHostDeathTombstoneResends", apartHost.Net);
            SendRows();
            Use(apartGuest); Call(Mobs, "RunClientIncomingFrameConsume", apartGuest.Net);
        }
    }
    static void SendRows()
    {
        Settle(apartHost);
        Send(apartHost, apartGuest, Drain(apartHost, "202").Where(l => l.StartsWith("MOBEPOCH|", StringComparison.Ordinal) || l.StartsWith("CSF", StringComparison.Ordinal)).ToArray());
    }
    static void Departed(string what, string left, params string[] names)
    {
        foreach (var name in names)
            Check(G(name).destroyed && !All(guestRooms.Main.savedEntities).Contains(G(name)), $"{what}: it is gone on the guest's PC too ({Body(G(name))})");
        Rolls(what, left, MainMap);
        Check(!names.Any(n => G(n).onDieDone || Drops(true, n) + Drops(false, n) != 0) && loose.Count == 0 && replicasBuilt == 0, $"{what}: without a death and without loot ({string.Join(" ", loose)}, {replicasBuilt} replicas)");
    }
    static void LeftTheWorld(bool steam)
    {
        Floor(steam); Clocks(); Joined("both on the main map");
        Rows(200);
        Departs("A"); Rows(500 + 2 * lagMs);
        Departed("beside the guest", "B,C,Elite", "A");
        Shared("the others", "B", "Elite");
        // The host goes and comes back. His enemies have new ids, and then one falls.
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        Walk(apartHost, hostRooms.Main, 40); Joined("the host is back");
        Departs("Elite"); Rows(500 + 2 * lagMs);
        Departed("behind a door", "B,C", "A", "Elite");
        Check(SameIds("B", "C"), "the others keep their ids");
        Strike(apartHost, H("B"), 500); LiveOn(apartHost); Rows(3000);
        Check(Drops(true, "B") == 1, "one that dies still dies on the host's PC");
    }
    // It has left while the guest was in another room.
    static void LeftWhileAway(bool steam)
    {
        Floor(steam); Clocks(); Joined("both on the main map");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Departs("A"); Play(3000);
        Walk(apartGuest, guestRooms.Main, 40); Joined("the guest is back with the host");
        Departed("the guest is back", "B,C,Elite", "A");
        Rows(500); Shared("the others", "B", "Elite");
    }
    // The host's game has built these while both were there, so no cell of the level names them, only their ids. They walk away from there. While the guest is
    // in another room, one leaves, one dies and one lives on.
    static void LeftBornWhileAway(bool steam)
    {
        Floor(steam); Clocks(); Joined("both on the main map");
        foreach (var (name, x) in new[] { ("S", 20.5), ("T", 24.5), ("U", 35.5) }) { HostSummons(name, x, 20); HostRegisters(name); }
        var copies = new[] { "S", "T", "U" }.ToDictionary(n => n, G);
        Check(replicasBuilt == 3 && SameIds("S", "T", "U"), $"the guest has a copy of each ({replicasBuilt} built)");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        foreach (var name in copies.Keys) { Shift(copies[name], 20 * 24); Shift(H(name), 20 * 24); }
        Departs("S"); Strike(apartHost, H("T"), 500); LiveOn(apartHost); Play(3000);
        Walk(apartGuest, guestRooms.Main, 40); Joined("the guest is back with the host"); Rows(300);
        Check(copies["S"].destroyed && !copies["S"].onDieDone && !loose.Any(l => l.StartsWith("guest 40:", StringComparison.Ordinal)), $"the one that has left is gone here too, without a death and without loot ({Body(copies["S"])}, [{string.Join(" ", loose)}])");
        Check(copies["T"].destroyed && loose.Count(l => l.StartsWith("guest 44:", StringComparison.Ordinal)) + Drops(false, Name(copies["T"])) == 1, $"the dead one is gone and has left its loot once ({Body(copies["T"])}, [{string.Join(" ", loose)}])");
        Check(!copies["U"].destroyed && SameIds("U") && replicasBuilt == 3 && Living(guestRooms.Main).Count() == 5 && Living(hostRooms.Main).Count() == 5,
            $"the third one lives on, once on each PC ({Body(copies["U"])}, host [{Roll(hostRooms.Main)}], guest [{Roll(guestRooms.Main)}], {replicasBuilt} built)");
        // Now a snapshot has named it as well.
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Departs("U"); Play(3000);
        Walk(apartGuest, guestRooms.Main, 40); Joined("the guest is back once more"); Rows(300);
        Check(copies["U"].destroyed && !copies["U"].onDieDone, $"it goes as well ({Body(copies["U"])})");
        Rolls("in the end", "A,B,C,Elite", MainMap);
        Shared("the others", "B", "Elite");
    }
    // It has left before the guest has ever stood in this room with the host.
    static void LeftBeforeHeCame(bool steam)
    {
        Floor(steam, r => r.Main); Clocks();
        Departs("A"); Play(200);
        Joined("the first meeting on this floor");
        Departed("the first meeting", "B,C,Elite", "A");
        Rows(500); Shared("the others", "B", "Elite");
    }
    // It leaves while he is on his way. The snapshot in which it lives is lost, and he asks again when the host has stopped repeating the word.
    static void LeftDuringTheJoin(bool steam)
    {
        Floor(steam); Clocks(); Joined("both on the main map");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        toGuest = l => !l.StartsWith("CSFJMOBPART|", StringComparison.Ordinal);
        Walk(apartGuest, guestRooms.Main, 40); Play(600);
        Check(!Open(), "fixture: the snapshot has not reached him");
        Departs("A");
        for (int i = 0; i < 24; i++) { Use(apartHost); hostRooms.Main.ftime += 60; Call(Mobs, "FlushHostDeathTombstoneResends", apartHost.Net); Settle(apartHost); Drain(apartHost, "202"); }
        toGuest = _ => true;
        Joined("the snapshot arrives"); Rows(300);
        Departed("behind the join", "B,C,Elite", "A");
    }
    // The host has a living one of this kind, and the row has found no enemy on the guest's PC. The one that stands there may be the same, so it stays.
    static void LeftNotSure(bool steam)
    {
        alsoOnMain = (seat, level) => NewEnemy<dc.en.mob.FlyingCrow>(level, "X", seat.Host ? 40.5 : 60.5, 20);
        Floor(steam, r => r.Main); Clocks();
        Joined("the first meeting on this floor");
        Check(Lines.Has("no-native-or-replica") && IdOf(apartGuest, G("X")) == 0, "fixture: the host's crow has found no enemy here");
        Check(!G("X").destroyed && G("X").life == 100, $"the guest's one stays ({Body(G("X"))})");
        Rolls("main map", "A,B,C,Elite,X", MainMap);
    }
    // The guest's strikes reach the host, who takes them in his next frame. Returns what he sends then.
    static string HostHears()
    {
        Use(apartGuest); CallOn(apartGuest.Net, "FlushMobHits"); Settle(apartGuest);
        Receive(apartHost, Drain(apartGuest, "101"), apartHost.Connection, 2);
        Use(apartHost); ModEntry.clientIds[0] = 2;
        Call(Mobs, "RunHostIncomingFrameConsume", apartHost.Net); CallOn(apartHost.Net, "FlushMobHits"); Settle(apartHost);
        var lines = Drain(apartHost, "202"); Send(apartHost, apartGuest, lines);
        return string.Join("\n", lines);
    }
    // The word has not reached him, and he strikes the copy. After three strikes over two seconds that find nobody the host sends the row of a ghost despawn.
    // No such row comes for one that has died there, and for one that lives and has lost its number.
    static void StruckGhost(bool steam)
    {
        InstallBirths();
        Floor(steam); Clocks(); Joined("both on the main map");
        Departs("A");
        Strike(apartHost, H("B"), 500); LiveOn(apartHost);
        Use(apartHost); int lost = IdOf(apartHost, H("Elite"));
        ((IDictionary)StaticField(Mobs, "IdToMob")!).Remove(lost); ((IDictionary)StaticField(Mobs, "MobToId")!).Remove(H("Elite"));
        ((IDictionary)StaticField(Mobs, "s_hostDeathTombstonesBySyncId")!).Clear();
        Settle(apartHost); Drain(apartHost, "202"); // no word about any of them arrives
        for (int strike = 0; strike < 4; strike++)
        {
            if (strike != 0) System.Threading.Thread.Sleep(strike == 3 ? 1400 : 400); // the host counts by the clock of his PC
            foreach (var name in new[] { "A", "B", "Elite" }) Strike(apartGuest, G(name), 10);
            int refused = HostHears().Split("|gone|").Length - 1;
            Check(refused == 3, $"fixture: strike {strike + 1} finds none of them ({refused} answers)");
            Rows(100);
            if (strike < 3) Check(!G("A").destroyed, $"{(strike + 1)} within two seconds are not enough");
        }
        Check(G("A").destroyed && !G("A").onDieDone && Drops(false, "A") + Drops(true, "A") == 0 && !loose.Any(l => l.StartsWith("guest", StringComparison.Ordinal)), $"the copy of the one that has left goes, without a death and without loot ({Body(G("A"))}, [{string.Join(" ", loose)}])");
        Check(!G("B").destroyed && !G("Elite").destroyed, $"no other copy goes ({Body(G("B"))}, {Body(G("Elite"))})");
    }
    // The game takes a living enemy out of the lists of its level for a moment, and it comes back.
    static void OutForAMoment(bool steam)
    {
        Floor(steam); Clocks(); Joined("both on the main map");
        Use(apartHost);
        Mobs.GetMethod("Hook_Level_unregisterEntity", Static)!.Invoke(null, new object[] { (Hook_Level.orig_unregisterEntity)((_, _) => { }), hostRooms.Main, H("B") });
        Rows(1500);
        Rolls("it lives", "A,B,C,Elite", MainMap);
        Check(SameIds("A", "B", "C", "Elite") && !G("B").destroyed, "and it is the same enemy on both PCs");
        Shared("still the host's", "B");
    }
    // The host's crow goes the same way after its attack (f18608). No row shows it to the guest, and his own crow that comes later in the same cell is another one.
    static void CrowHasLeft(bool steam)
    {
        InstallBirths();
        Floor(steam); Clocks(); Joined("both on the main map");
        Bears(apartHost, typeof(dc.en.mob.FlyingCrow), "X", 20.5); HostNames("X"); Play(100);
        HostRegisters("X"); Rows(300);
        Departs("X"); Rows(3000);
        var own = Bears(apartGuest, typeof(dc.en.mob.FlyingCrow), "X", 20.5); Rows(500);
        Check(!own.onDieDone && !own.destroyed && own.life == 200, $"the guest's own one lives ({Body(own)})");
        Owned("beside the host", "X");
        Strike(apartGuest, own, 5000); Play(200);
        Check(own.onDieDone && Drops(false, "X") == 1, "he kills it and gets its loot once");
    }

    // The guest leaves a room that he has played alone. The host fights there afterwards, and the enemies follow him.
    static void OldPlaces(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Shift(G("F"), 5 * 24); Strike(apartGuest, G("F"), 20);
        Walk(apartGuest, guestRooms.Main, 40); Joined("together on the main map");
        Check(Math.Abs(PxOf(H("F")) - PxOf(G("F"))) <= 24 && H("F").life == 80, $"the host knows where the guest has left F ({PxOf(H("F")):0}/{PxOf(G("F")):0}, {H("F").life} HP)");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        Shift(H("F"), 20 * 24); Strike(apartHost, H("F"), 10); LiveOn(apartHost);
        Walk(apartGuest, guestRooms.Rooms[40], 40); Joined("the guest follows"); Play(200);
        double target = lastStates.TryGetValue(IdOf(apartGuest, G("F")), out var x) ? x : 0;
        Check(Math.Abs(target - PxOf(H("F"))) <= 24 && G("F").life == 70, $"F stands where the host fights it ({PxOf(H("F")):0}, on the guest {target:0}, {G("F").life} HP)");
        Check(replicasBuilt == 0 && SameIds("E", "F", "P"), $"one actor each ({replicasBuilt} replicas)");
    }

    // ---- a death that waits ----
    // An enemy that the host kills outside the guest's screen dies on the guest's PC when he comes near it.
    public static bool FarAway(dc.Entity __instance, ref bool __result) { __result = __instance.isOutOfGame; return false; }
    public static bool OnScreen(dc.Entity __instance, ref bool __result) { __result = __instance.isOnScreen; return false; }
    static void Cull(Mob mob, bool far) { mob.isOnScreen = !far; mob.isOutOfGame = mob.lastOutOfGame = far; }
    static string Body(Mob mob) => $"{Name(mob)} life={mob.life} died={mob.onDieDone} gone={mob.destroyed}";
    // Level.update (#2386) visits an enemy with zero life as well.
    static void ComeNear(params string[] names)
    {
        foreach (var name in names) Cull(G(name), false);
        for (int i = 0; i < 5; i++)
        {
            Step(50); Use(apartGuest);
            Call(Mobs, "FlushPendingClientAuthoritativeDeaths");
            foreach (var mob in names.Select(G).Where(m => !m.destroyed && ReferenceEquals(m._level, apartGuest.Hero._level)))
                foreach (var hook in new (string Name, Delegate Native)[] { ("Hook_Mob_preUpdate", (Hook_Mob.orig_preUpdate)(_ => { })), ("Hook_Mob_postUpdate", (Hook_Mob.orig_postUpdate)(_ => { })) })
                    CallOn(mobHooks, hook.Name, hook.Native, mob);
        }
    }
    // The host kills them while the guest is in room 40. The guest comes back to the host and they are far from him. They are elites, which
    // play a death of their own. The body of an ordinary enemy is gone by then (SleepingCorpse).
    static void KilledFarAway(params string[] names)
    {
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(800);
        foreach (var name in names) { H(name).elite = G(name).elite = true; Strike(apartHost, H(name), 5000); }
        LiveOn(apartHost);
        foreach (var name in names) Cull(G(name), true);
        Walk(apartGuest, guestRooms.Main, 40); Joined("the guest is back with the host");
        Check(names.All(n => G(n).life == 0 && !G(n).onDieDone && !G(n).destroyed), "fixture: these deaths wait for the guest (" + string.Join(", ", names.Select(n => Body(G(n)))) + ")");
    }
    static void DeathWaitsForGuest(bool steam)
    {
        TriggeredDoor? door = null;
        alsoOnMain = (seat, level) =>
        {
            var trap = Blank<TriggeredDoor>(); trap._level = level; trap.cx = 55; trap.cy = 20; trap.markerCustomId = Text("elite");
            AddTo(level, "entities", trap); if (!seat.Host) door = trap;
            return NewEnemy<dc.en.mob.Zombie>(level, "D", 16.5, 20);
        };
        Floor(steam); Joined("both on the main map");
        KilledFarAway("A", "Elite", "D");
        // He stays, and the host leaves: the death that waits is still his to see.
        Walk(apartHost, hostRooms.Rooms[41], 41); Play(1200);
        Check(OwnedRoom() != IntPtr.Zero, "the guest owns the main map");
        ComeNear("D");
        Check(G("D").onDieDone && Drops(false, "D") == 1, "the guest walks to D and sees it die (" + Body(G("D")) + ")");
        // He leaves without having been near the other two, and comes back alone.
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(800);
        int before = loose.Count;
        Walk(apartGuest, guestRooms.Main, 40); Play(1500);
        Check(OwnedRoom() != IntPtr.Zero && Roll(guestRooms.Main) == "B,C", $"the guest owns the main map again ([{Roll(guestRooms.Main)}])");
        ComeNear("A", "Elite");
        Check(G("A").destroyed && G("Elite").destroyed, $"nobody stands there with 0 HP ({Body(G("A"))}, {Body(G("Elite"))})");
        Check(loose.Count == before + 2 && loose.Skip(before).All(l => l.StartsWith("guest ", StringComparison.Ordinal)), "their loot lies where they stood (" + string.Join(" ", loose.Skip(before)) + ")");
        Check(Get<bool>(door!, "opened"), "the trap door of the elite is open");
        Check(Drops(false, "A") == 0 && Drops(false, "Elite") == 0, "without a second native death");
        Strike(apartGuest, G("B"), 500); Play(200);
        Walk(apartHost, hostRooms.Main, 41); Joined("the host returns");
        Rolls("after the return", "C", MainMap);
        Check(replicasBuilt == 0 && loose.Count(l => l.StartsWith("guest ", StringComparison.Ordinal)) == before + 2, $"nothing dies or drops twice ({replicasBuilt} replicas, {string.Join(" ", loose)})");
    }
    // In Shared Loot the host's drops were the shared ones, so only what each player finds for himself is left.
    static void DeathWaitsSharedLoot(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Properties(typeof(dc.LootType.InvItem), "Param0"); Properties(typeof(dc.tool.InventItem), "kind overridedMoneyValue");
        Stub(typeof(dc.tool.InventItem).GetMethods().First(m => m.Name == "hasAffix"), nameof(False));
        KilledFarAway("A");
        var plan = Blank<dc.LootType.Blueprint>(); var pack = Items(Blank<dc.LootType.MoneyGold>(), plan, Blank<dc.LootType.GenericCell>());
        G("A").loots = pack;
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(800);
        Walk(apartHost, hostRooms.Rooms[41], 41); Play(500);
        var run = Mod.GetType("TwinCells.Modes.SharedLoot.SharedLootRun", true)!;
        FieldOf(run, "current").SetValue(null, RuntimeHelpers.GetUninitializedObject(run));
        try { Walk(apartGuest, guestRooms.Main, 40); Play(1500); }
        finally { FieldOf(run, "current").SetValue(null, null); }
        Check(G("A").destroyed && All(pack).SequenceEqual(new object[] { plan }), $"only the blueprint is left ({Body(G("A"))}, {string.Join(",", All(pack).Select(x => x.GetType().Name))})");
    }

    // The guest's strike has killed it on his screen (the kill mask), and he walks out before the host's MOBDIE comes. Hidden and without
    // an answer it must not wait for him in the room.
    static void MaskedKillLeft(bool steam)
    {
        Properties(typeof(dc.Entity), "_targetable");
        Floor(steam); Joined("both on the main map");
        Use(apartGuest);
        FieldOf(Mobs.GetNestedType("KillPending", BindingFlags.NonPublic)!, "ready").SetValue(null, true);
        foreach (var name in new[] { "A", "B" }) { G(name)._targetable = true; Strike(apartGuest, G(name), 500); }
        Check(new[] { "A", "B" }.All(n => G(n).life == 1 && !G(n)._targetable && !G(n).onDieDone), $"fixture: the guest has killed both on his screen ({Body(G("A"))}, {Body(G("B"))})");
        Walk(apartGuest, guestRooms.Rooms[40], 40);
        Strike(apartHost, H("A"), 500); LiveOn(apartHost); Play(500); // the host never hears of B
        Walk(apartHost, hostRooms.Rooms[41], 41); Play(500);
        int before = loose.Count;
        Walk(apartGuest, guestRooms.Main, 40); Play(1500);
        Check(G("A").destroyed && loose.Count == before + 1, $"A is gone and its loot lies there ({Body(G("A"))}, {string.Join(" ", loose.Skip(before))})");
        Check(G("B")._targetable && G("B").life > 0 && H("B").life > 0, $"B lives on both PCs, and he can strike it ({Body(G("B"))}, host {H("B").life})");
        Strike(apartGuest, G("B"), 5000); Play(200);
        Check(G("B").onDieDone && Drops(false, "B") == 1 && H("B").destroyed, "his next strike kills it for good");
    }

    // ---- the health of the chosen difficulty ----
    // The product scales the host's enemies here, as in the hook of Mob.init. Every PC reads its own native health: 100, an elite 400.
    static readonly Type Difficulty = Mod.GetType("TwinCells.Difficulty.CoopDifficultyHooks", true)!;
    static string? difficulty;
    static readonly HashSet<Mob> clones = new(ReferenceEqualityComparer.Instance);
    public static bool Marked(object __instance, int __0, ref bool __result) { __result = __0 == 104857600 && clones.Any(m => ReferenceEquals(m.cd?.fastCheck, __instance)); return false; }
    static void Chosen(string level, bool mobSync = true)
    {
        difficulty = level;
        var type = Mod.GetType("TwinCells.Difficulty.CoopDifficulty", true)!;
        var session = StaticField(Difficulty, "Session")!;
        FieldOf(session.GetType(), "_run").SetValue(session, Enum.Parse(type, level));
        FieldOf(Difficulty, "s_hostMobSync").SetValue(null, mobSync);
        hostSyncs = mobSync;
    }
    static bool hostSyncs;
    static void Announced() => SetField(apartGuest.Net, "_remoteDifficultyMobSync", hostSyncs); // the host's word at the start of the run
    static string Hp(Mob mob) => mob.life + "/" + mob.maxLife;
    static void Health(string what, Peer seat, params (string Name, string Hp)[] expected)
    {
        var got = expected.Select(e => (e.Name, Hp: Hp(On(seat, e.Name)))).ToArray();
        Check(got.SequenceEqual(expected), $"{what}, {(seat.Host ? "host" : "guest")}: {string.Join(" ", got.Select(g => g.Name + "=" + g.Hp))}, expected {string.Join(" ", expected.Select(g => g.Name + "=" + g.Hp))}");
    }
    static void Both(string what, params (string Name, string Hp)[] expected) { Health(what, apartHost, expected); Health(what, apartGuest, expected); }
    static Mob Summon(string name, double x, bool elite = false)
    { Use(apartGuest); var mob = NewEnemy<dc.en.mob.Zombie>(apartGuest.Hero._level, name, x, 10, elite ? 400 : 100, elite); cast[(false, name)] = mob; return mob; }

    static void HealthGuestFirst(bool steam)
    {
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        Both("both on the main map", ("A", "150/150"), ("Elite", "600/600"));
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Both("the guest is first in room 40", ("E", "150/150"), ("F", "150/150"), ("P", "150/150"));
        Strike(apartGuest, G("E"), 100);
        Check(!G("E").onDieDone && G("E").life == 50, "a strike of 100 does not kill an enemy of 150 HP (" + Hp(G("E")) + ")");
        Strike(apartGuest, G("F"), 30);
        // Born in his fight: a summon, an elite of a statue, and the half that an elite splits off with a share of its own health.
        Summon("S", 15.5); Summon("Statue", 18.5, elite: true); Play(200);
        Health("born in his own fight", apartGuest, ("S", "150/150"), ("Statue", "600/600"));
        var half = Summon("Half", 19.5); half.life = half.maxLife = 300; G("Statue").life = G("Statue").maxLife = 300;
        half.cd = Blank<dc.tool.Cooldown>(); half.cd.fastCheck = Blank<dc.haxe.ds.IntMap>(); clones.Add(half);
        Play(200);
        Health("an elite splits", apartGuest, ("Statue", "300/300"), ("Half", "300/300"));
        Strike(apartGuest, G("S"), 60);
        Walk(apartHost, hostRooms.Rooms[40], 40); Joined("the host follows"); Play(500);
        Both("both in room 40", ("E", "50/150"), ("F", "120/150"), ("P", "150/150"));
        Health("his own ones", apartGuest, ("S", "90/150"), ("Statue", "300/300"), ("Half", "300/300"));
        // One more turn in the same room.
        Walk(apartHost, hostRooms.Main, 40); Play(1500);
        Strike(apartGuest, G("P"), 10); Strike(apartGuest, G("S"), 10); Play(200);
        Health("alone there again", apartGuest, ("E", "50/150"), ("F", "120/150"), ("P", "140/150"), ("S", "80/150"), ("Statue", "300/300"), ("Half", "300/300"));
        Walk(apartHost, hostRooms.Rooms[40], 40); Joined("the host follows again"); Play(500);
        Both("both in room 40 again", ("E", "50/150"), ("F", "120/150"), ("P", "140/150"));
    }
    static void HealthHostWasThere(bool steam)
    {
        Chosen("Hard"); Floor(steam); Announced(); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        Strike(apartHost, H("F"), 30); Strike(apartHost, H("E"), 500); LiveOn(apartHost);
        Walk(apartHost, hostRooms.Rooms[41], 41); Play(500);
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Both("the guest comes when the host has left", ("F", "120/150"), ("P", "150/150"));
        Check(G("E").destroyed, "E is gone");
        // They have met on the main map. What the guest knows from there does not grow when he owns it.
        Walk(apartGuest, guestRooms.Main, 40); Play(1000);
        Strike(apartGuest, G("A"), 50); Play(200);
        Health("alone on the main map", apartGuest, ("A", "100/150"), ("B", "150/150"), ("Elite", "600/600"));
        Walk(apartHost, hostRooms.Main, 41); Joined("the host returns"); Play(300);
        Both("both on the main map", ("A", "100/150"), ("B", "150/150"), ("Elite", "600/600"));
    }
    // He comes back to a room that he has played alone, and the host's answer names the same enemies once more. What his own fight has
    // made of their health stays: an elite that has split (f21342), and a Screamer that has made itself an elite (f28710).
    static void HealthSecondVisit(bool steam)
    {
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[41], 41); Play(1000);
        Health("alone on the main map", apartGuest, ("Elite", "600/600"));
        var half = Summon("Half", 51.5); half.life = half.maxLife = 300; G("Elite").life = G("Elite").maxLife = 300;
        half.cd = Blank<dc.tool.Cooldown>(); half.cd.fastCheck = Blank<dc.haxe.ds.IntMap>(); clones.Add(half);
        Play(200);
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Health("the guest is first in room 40", apartGuest, ("F", "150/150"), ("P", "150/150"));
        G("F").life = G("F").maxLife = 600; Strike(apartGuest, G("P"), 30); Play(200);
        Walk(apartGuest, guestRooms.Main, 40); Play(1000);
        Health("the elite has split and is not wounded, second visit", apartGuest, ("Elite", "300/300"), ("Half", "300/300"));
        Strike(apartGuest, G("Elite"), 100); Play(200);
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Health("F has become an elite, second visit", apartGuest, ("F", "600/600"), ("P", "120/150"));
        Walk(apartGuest, guestRooms.Main, 40); Play(1000);
        Health("third visit, the elite is wounded", apartGuest, ("Elite", "200/300"), ("Half", "300/300"));
        Health("his report", apartHost, ("Elite", "400/600"), ("F", "150/150"), ("P", "120/150"));
        // A new maximum in the host's world is news, also for an enemy whose old one the guest has taken.
        Walk(apartHost, hostRooms.Main, 41); Walk(apartHost, hostRooms.Rooms[40], 40); Play(500);
        H("P").life = 480; H("P").maxLife = 600;
        Walk(apartHost, hostRooms.Main, 40); Play(500);
        Joined("both on the main map again"); Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Health("the host's game has made P an elite", apartGuest, ("F", "600/600"), ("P", "480/600"));
        // The two meet: the host's health counts.
        Walk(apartHost, hostRooms.Rooms[40], 40); Joined("the host follows"); Play(500);
        Both("both in room 40", ("F", "150/150"), ("P", "480/600"));
    }
    // A Continue gives both PCs the same rooms, with the host's maxima in them.
    static void HealthRestored(bool steam)
    {
        crowd = CloseCrowd; Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        difficulty = null; savedHealth = 150;
        try { LoadSaved(MainMap); } finally { difficulty = "Normal"; savedHealth = 0; }
        Joined("Continue");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Both("a restored room is not scaled a second time", ("D", "150/150"), ("E", "150/150"), ("F", "150/150"));
        Strike(apartGuest, G("E"), 60); Play(200);
        Walk(apartHost, hostRooms.Rooms[40], 40); Joined("the host follows"); Play(300);
        Both("both in it", ("D", "150/150"), ("E", "90/150"), ("F", "150/150"));
    }
    static int savedHealth;
    // The host's answer comes when the guest has begun to fight. He keeps the share of health that he has left the enemy.
    static void HealthLateAnswer(bool steam)
    {
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        toHost = l => !l.StartsWith("CSFROOM|", StringComparison.Ordinal);
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Check(OwnedRoom() != IntPtr.Zero, "no answer: the guest owns the room after half a second");
        Strike(apartGuest, G("E"), 50); Play(100);
        toHost = _ => true; Play(2500);
        Health("the answer", apartGuest, ("E", "75/150"), ("F", "150/150"));
        Play(2500);
        Walk(apartHost, hostRooms.Rooms[40], 40); Joined("the host follows"); Play(300);
        Both("both in room 40", ("E", "75/150"), ("F", "150/150"));
    }
    // More enemies than one answer can name (2,048). He can do without the health of some, not without the word that one is dead.
    static void HealthLongAnswer(bool steam)
    {
        crowd = Enumerable.Range(0, 2100).Select(i => ("Z" + i, 2.5 + i)).ToArray();
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(300);
        foreach (int i in new[] { 0, 1000, 2099 }) Strike(apartHost, H("Z" + i), 500);
        LiveOn(apartHost);
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(800);
        int raised = Living(guestRooms.Rooms[40]).Count(m => m.maxLife == 150);
        Check(new[] { 0, 1000, 2099 }.All(i => G("Z" + i).destroyed) && Living(guestRooms.Rooms[40]).Count() == 2097 && raised == 2045,
            $"three are dead on the guest's PC as well, {raised} of the {Living(guestRooms.Rooms[40]).Count()} others have the host's maximum");
    }
    // After a late join the guest's rift is another one, so no row of the host fits. His game has built it without the difficulty.
    static void HealthOtherRift(bool steam)
    {
        inRift = seat => seat.Host ? 10.5 : 11.5;
        Chosen("Normal"); Floor(steam); Announced(); Joined("both on the main map");
        Walk(apartGuest, guestRooms.Rift, null); Play(1500);
        Health("the guest alone in his rift", apartGuest, ("R", "150/150"));
        Walk(apartGuest, guestRooms.Main, null); Joined("back with the host");
        Walk(apartGuest, guestRooms.Rift, null); Play(1500);
        Health("his second visit", apartGuest, ("R", "150/150"));
    }
    // Nothing changes without the scaling: the level Easy, and a host whose mob sync is off for the difficulty.
    static void HealthUnscaled(bool steam)
    {
        Chosen("Normal", mobSync: false); Floor(steam); Announced(); Joined("both on the main map");
        Walk(apartGuest, guestRooms.Rooms[40], 40); Play(1000);
        Summon("S", 15.5); Play(200);
        Health("the host does not scale", apartGuest, ("E", "100/100"), ("S", "100/100"));
        Chosen("Easy"); Announced();
        Summon("T", 16.5); Play(200);
        Health("Easy", apartGuest, ("E", "100/100"), ("T", "100/100"));
    }

    // ---- the link ----
    // The host comes back while the guest fights an enemy 30 cells from where the host has left it. On a slow link his marker, the
    // guest's report and the announcement all arrive later than the end of his door scene.
    static void SlowReturn(bool steam)
    {
        Entry.GetProperty("Instance")!.GetSetMethod(true)!.Invoke(null, new[] { entry });
        Floor(steam); Mark(apartGuest); Mark(apartHost); Joined("both on the main map");
        Cross(apartHost, hostRooms.Rooms[40], 40); Mark(apartHost); Play(350); Arrive(apartHost); Play(1500);
        Shift(G("A"), 30 * 24); Strike(apartGuest, G("A"), 20);
        Cross(apartHost, hostRooms.Main, 40); Mark(apartHost);
        void Fight(int ms) { for (int t = 0; t < ms; t += 50) { Shift(G("A"), 12); Play(50); } }
        Fight(350); Arrive(apartHost);
        Strike(apartGuest, G("B"), 500);
        for (int i = 0; i < 40 && OwnedRoom() != IntPtr.Zero; i++) Fight(50);
        double place = PxOf(G("A")); int life = G("A").life;
        Joined("the host is back"); Play(200);
        double target = lastStates.TryGetValue(IdOf(apartGuest, G("A")), out var x) ? x : 0;
        Rolls("after the return", "A,C,Elite", MainMap);
        Check(Math.Abs(PxOf(H("A")) - place) <= 24 && Math.Abs(target - place) <= 24, $"one way {lagMs} ms: A stays where the guest fights it ({place:0}, host {PxOf(H("A")):0}, next goal {target:0})");
        Check(H("A").life == life && G("A").life == life && replicasBuilt == 0 && Drops(false, "B") == 1 && Drops(true, "B") <= 1, $"one actor each, one death ({H("A").life}/{G("A").life} HP, {replicasBuilt} replicas)");
    }
    // Where the join's manifest puts each enemy on the guest's screen.
    static readonly Dictionary<int, double> lastStates = new();
    public static void SeeStates(IReadOnlyList<NetNode.MobStateSnapshot> __0) { foreach (var row in __0) lastStates[row.Index] = row.X; }

    static Action? lateFloor;
    // What the host has killed before the guest joined lies far away from him. It must not stand there until he comes near.
    static void SleepingCorpse(bool steam)
    {
        lateFloor = () => { G("A").isOnScreen = false; G("A").isOutOfGame = true; };
        LateJoiner(steam);
        var corpse = G("A");
        Use(apartGuest);
        Check(corpse.destroyed && !All(guestRooms.Main.savedEntities).Contains(corpse) && !corpse.onDieDone, $"the enemy that was dead before he joined is gone (destroyed={corpse.destroyed})");
        Check(loose.Count(l => l.StartsWith("guest", StringComparison.Ordinal)) == 1 && loose.Contains("guest 10:20 x2") && Drops(false, "A") == 0, "its loot for him lies where it stood, once (" + string.Join(" ", loose) + ")");
        corpse.isOnScreen = true; corpse.isOutOfGame = false;
        Play(1000);
        Check(loose.Count(l => l.StartsWith("guest", StringComparison.Ordinal)) == 1 && Drops(false, "A") == 0, "and nothing more comes when he gets there");
    }
    // The guest joins a run that is already on this floor: RUNCOMMIT, RUNEXEC, the whole world transfer. The host leaves afterwards.
    static void LateJoiner(bool steam)
    {
        Entry.GetProperty("Instance")!.GetSetMethod(true)!.Invoke(null, new[] { entry });
        apartHost = NewPeer("host", true, steam, 0);
        Commit(apartHost, resume: false);
        RunLaunchCoordinator.MarkLocalLoading(1, "host_load"); RunLaunchCoordinator.MarkLocalPlaying("PrisonStart");
        LobbySession._inActualRun = true;
        PublishLevel(apartHost.Net, FloorId, 1); PublishLevel(apartHost.Net, AtticId, 2);
        hostRooms = BuildRooms(apartHost); Populate(apartHost, hostRooms);
        Use(apartHost); apartHost.Game.curLevel = apartHost.Hero._level = hostRooms.Main; Arrive(apartHost);
        Strike(apartHost, H("A"), 500); Strike(apartHost, H("Elite"), 100); LiveOn(apartHost);
        apartGuest = NewPeer("guest", false, steam, 0);
        Connect(apartHost, apartGuest); Agree();
        Receive(apartGuest, ["RUNCOMMIT|" + GetField(apartHost.Net, "_cachedHostRunCommitPayload"),
                             "RUNEXEC|" + GetField(apartHost.Net, "_cachedHostRunExecutePayload")], null, 1);
        RunLaunchCoordinator.MarkLocalLoading(1, "guest_load"); RunLaunchCoordinator.MarkLocalPlaying("PrisonStart");
        guestRooms = BuildRooms(apartGuest); Populate(apartGuest, guestRooms); // the floor that his transition builds from the host's graph
        lateFloor?.Invoke();
        Use(apartGuest); apartGuest.Game.curLevel = apartGuest.Hero._level = guestRooms.Main; Arrive(apartGuest);
        Step(50);
        Check(!(bool)GetField(Join(), "ActivationOnly")!, "the guest joins late");
        for (int i = 0; i < 20 && GetField(Join(), "Header") == null; i++) Step(50);
        SetField(Join(), "GraphApplied", true); // LevelGen has taken the host's graph
        Joined("the late join");
        Check(!(bool)GetField(Join(), "ActivationOnly")!, "it was the whole exchange, not an ordinary activation");
        Rolls("after the join", "B,C,Elite", MainMap);
        Shared("both on the main map", "B", "Elite");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        Owned("the host has left the late guest alone", "B", "Elite");
        Strike(apartGuest, G("C"), 500); Play(200);
        Walk(apartHost, hostRooms.Main, 40); Joined("the host returns");
        Rolls("after the return", "B,Elite", MainMap);
        Check(replicasBuilt == 0 && SameIds("B", "Elite") && H("Elite").life == 290, $"{replicasBuilt} replicas, elite {H("Elite").life}");
    }

    // The rosters hold native enemies. A session or a game that is over must let them go.
    static void SessionOver(bool steam)
    {
        Floor(steam); Joined("both on the main map");
        Walk(apartHost, hostRooms.Rooms[40], 40); Play(1000);
        int Held() => ((ICollection)StaticField(Csf, "Rooms")!).Count;
        Use(apartGuest);
        Check(Held() > 0 && OwnedRoom() != IntPtr.Zero, $"fixture: the guest holds {Held()} rooms");
        FieldOf(Entry, "_net").SetValue(null, null);
        ((CoopSyncFixes)frameHost).OnFrameUpdate(1.0 / 60);
        Check(Held() == 0, $"the session is over: {Held()} rooms are held");
        Use(apartHost);
        Check(Held() > 0, $"fixture: the host holds {Held()} rooms");
        var game = apartHost.Game; apartHost.Game = null!; skewMs += 2000;
        try { Call(Csf, "TickRooms", apartHost.Net); Check(Held() == 0, $"the host is at the title with an open lobby: {Held()} rooms are held"); }
        finally { apartHost.Game = game; }
    }

    public static int RunRoomOwners(bool steam, string scenario, int oneWayMs)
    {
        lagMs = oneWayMs;
        log = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(Lines).CreateLogger();
        try
        {
            Install(log);
            Properties(typeof(Room), "isZChild zLinks");
            Properties(typeof(RoomLink), "id map");
            Properties(typeof(Game), "subLevels");
            InstallEnemies();
            MoveJoinClock();
            Hooks.Patch(Mobs.GetMethod("ComputeLevelIdentityToken", Static), postfix: new HarmonyMethod(Csf, "SaltBranchIdentity"));
            Hooks.Patch(Mobs.GetMethod("DoesLevelMatchCurrentIdentityLocked", Static), prefix: new HarmonyMethod(Csf, "MatchTrackedNativeLevel"));
            Hooks.Patch(Mobs.GetMethod("RebuildMobArray", Static), prefix: new HarmonyMethod(Csf, "RejectInactiveRebuild"));
            Stub(typeof(NetNode).GetMethod(steam ? "CleanupHostSteamClient" : "CleanupHostClient", Inst), nameof(CountEviction));
            FieldOf(Csf, "ElevatorModuleInitialized").SetValue(null, true);
            Reset();
            Call(Coordinator, "Initialize", log);
            typeof(ChallengeSeedJoin).GetMethod(scenario, Static)!.Invoke(null, new object[] { steam });
            Check(!Lines.Has("Rejecting world join") && (broken != null || !Lines.Has("Cannot create live snapshot replica")), "no world control was rejected");
        }
        catch (Exception error)
        {
            Check(false, "fixture error " + error.GetBaseException());
            foreach (var line in Lines.Lines.Where(l => !l.Contains("[MobSync", StringComparison.Ordinal)).TakeLast(12)) Console.WriteLine("    log " + line);
        }
        if (failed != 0) foreach (var line in Lines.Lines.Where(l => l.Contains("Exception", StringComparison.Ordinal) || l.Contains("[CoopSyncFixes]", StringComparison.Ordinal)).TakeLast(14)) Console.WriteLine("    log " + (line.Length > 700 ? line[..700] : line));
        Console.WriteLine($"room owners {(steam ? "Steam" : "TCP")} {scenario} one way {lagMs} ms passed={passed} failed={failed}");
        return failed;
    }
}
