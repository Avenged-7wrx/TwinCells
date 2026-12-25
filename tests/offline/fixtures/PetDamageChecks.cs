using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using HashlinkNET.Bytecode;
using HaxeProxy.Runtime;
using dc.en;
using AttackData = dc.tool.atk.AttackData;
using Entity = dc.Entity;
using GhostKing = DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing;
using InventItem = dc.tool.InventItem;
using Level = dc.pr.Level;
using LevelMap = dc.level.LevelMap;
using Team = dc.tool.Team;
using Type = System.Type;

// Crash fix 2 PETDMG (follow-up of crash fix 1 K1, engineering review "client pet damage"): since K1 the hero's own pets (dc.en.pet.PetMob:
// S_Cat, S_LilStaphy, S_ProtectorMushroom) and the Decoy are local actors on each peer. Their attacks name the actor itself as
// AttackData.source (AttackUtils.createFromHeroItem(actor, item, dmg), pinned below against hlboot.dat). On the client such a
// hit on a host-owned enemy replica must reach the host as the player's damage intent and the host must apply it exactly once;
// a hit by an actor the host already simulates (a host-owned replica, or an actor owned by the remote player's avatar) must not
// be reported. The host's own pet keeps the host-native path.
//
// Two peers run in one process, each in the game's order, through the built TwinCells.dll's own code:
// - both peers build their mob registry with the level-load rebuild (MobsSynchronization.RebuildMobArray): the host assigns the
//   NetId and publishes MOBREG with FlushHostMobRegistry (its per-frame flush); the client reads it through NetNode's receive
//   entry points (TryHandleFastPathLine, then HandleLine, as the transport reader and the main-thread drain do) and binds its
//   unbound local enemy in its frame consume (RunClientIncomingFrameConsume);
// - a hit is AttackUtils.hit(attack, target) ending in the target's native Mob.onDamage, which the game routes through the
//   installed hook (Hook_Mob_onDamage) and, at zero life, through Mob.onDie's hook (Hook_Mob_onDie);
// - the client's report goes out through NetNode.FlushMobHits -> SendLineSafe; the host reads it through the same receive
//   entry points and applies it in its frame consume (RunHostIncomingFrameConsume -> ApplyIncomingMobHits), whose native replay
//   is AttackUtils.createFromHero(sending avatar, damage, 1) -> hit -> the host mob's Mob.onDamage hook; the host's answer goes
//   back the same way.
// The fixture supplies only what needs the HashLink VM: proxy fields as managed tables, the native bodies of
// Entity.applyAttackResult (its write and callback order, pinned below), Mob.onDie, AttackUtils.createFromHeroItem /
// createFromHero / updateHitResult / updateDamages / hit (the field writes the bytecode makes), Level.entities' getDyn, the boss test, and the
// transport below SendLineSafe (the line is handed to the other peer's receive entry points). Both peers share the process, so
// the mob registry's static state (MobsSynchronization and TrackedMobAliasCache) and the session statics (LobbySession.NetRef,
// ModEntry.me, clients, clientIds) are kept per peer. Parts are not installed (the legacy code paths alone). No game or socket.
public static class PetDamageChecks
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    static readonly Harmony patches = new("TwinCells.Offline.PetDamage");
    static readonly Assembly Mod = typeof(NetNode).Assembly;
    static readonly Type ms = Mod.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization", true)!;
    static readonly Type session = Mod.GetType("DeadCellsMultiplayerMod.LobbySession", true)!;
    static readonly Type entryType = Mod.GetType("DeadCellsMultiplayerMod.ModEntry", true)!;
    static readonly Type roleType = Mod.GetType("NetRole", true)!;
    static readonly object receiver = RuntimeHelpers.GetUninitializedObject(ms);
    static readonly Type[] HeroItemActors =
        { typeof(dc.en.mob.S_ProtectorMushroom), typeof(dc.en.mob.S_Cat), typeof(dc.en.mob.S_LilStaphy), typeof(dc.en.mob.Decoy) };
    const int Seed = 4242;            // LevelMap.seed of the shared level: both peers compute the same identity token
    const int EnemyCx = 10, EnemyCy = 6;

    static int passed, failed;

    // ---- proxy fields as managed tables (the HeroPetChecks / MobDrawNative technique) ----
    static class Fields<T>
    {
        static readonly ConditionalWeakTable<object, Dictionary<string, T>> values = new();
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
    static void FieldsOn(Type type, string names)
    {
        var transpiler = new HarmonyMethod(typeof(PetDamageChecks), nameof(FieldBody));
        foreach (var name in names.Split(' '))
            foreach (var method in (type.GetProperty(name, Inst | BindingFlags.DeclaredOnly) ?? throw new MissingMemberException(type.Name, name)).GetAccessors(true))
                patches.Patch(method, transpiler: transpiler);
    }
    static void Replace(MethodBase? target, string prefix)
    {
        if (target == null) throw new MissingMethodException(prefix);
        try { patches.Patch(target, new HarmonyMethod(typeof(PetDamageChecks), prefix)); }
        catch (Exception error) { throw new InvalidOperationException(target.DeclaringType + "::" + target, error); }
    }
    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static object Blank(Type type) => RuntimeHelpers.GetUninitializedObject(type);
    static FieldInfo FieldOf(Type type, string name)
    {
        for (var t = type; t != null; t = t.BaseType)
            if (t.GetField(name, Any | BindingFlags.DeclaredOnly) is { } f) return f;
        throw new MissingFieldException(type.FullName, name);
    }
    static object? Invoke(MethodInfo method, object? target, params object?[] args)
    {
        try { return method.Invoke(target, args); }
        catch (TargetInvocationException error) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException!).Throw(); throw; }
    }
    static object? Ms(string name, params object?[] args) =>
        Invoke(ms.GetMethod(name, Any) ?? throw new MissingMethodException(ms.Name, name), receiver, args);
    static void Check(bool ok, string name, string detail)
    {
        if (ok) passed++; else failed++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + ": " + detail);
    }

    // ---- the native bodies ----
    sealed record NativeHit(Mob Target, Entity? Source, int Damage, int LifeAfter);
    static readonly List<NativeHit> nativeHits = new();
    static readonly List<(Entity Hero, double Damage, Entity Target)> replays = new();
    static readonly List<Mob> nativeDies = new();
    static readonly Hook_Mob.orig_onDie NativeOnDie = m => { nativeDies.Add(m); m.onDieDone = true; };
    static readonly Hook_Mob.orig_onDamage NativeOnDamage = (m, a) =>
    {
        nativeHits.Add(new NativeHit(m, a.source, a.inflictedDmg, m.life));
        popNumber?.Invoke(m, a);
        insideDamage?.Invoke(m);
    };
    static readonly Hook_Mob.orig_beforeTryToPreventDeath NativeBefore = (m, _, _) => insideBefore?.Invoke(m);
    // Stand-ins for a class that survives a killing blow (tryToPreventDeath) and for affect 125, a damage shield.
    static Action<Mob>? preventDeath = null;
    static int shield = 0;
    // What the game does inside Mob.beforeTryToPreventDeath (class overrides), inside Mob.onDamage and after the target
    // has taken the hit (AttackData.onHit, extra damage).
    static Action<Mob>? insideBefore = null, insideDamage = null, afterApply = null;
    // Entity.popDamage (#818), called by Entity.onDamage.
    static Action<Mob, AttackData>? popNumber = null;
    static readonly MethodInfo? HitHook = Mod.GetType("DeadCellsMultiplayerMod.Ghost.KingWeaponHooks", true)!.GetMethod("Hook__AttackUtils_hit", Any);
    // Popup or cinematic of the running seat (AttackTargetImpl.shouldMissEarly, #6802).
    static Func<bool>? cinematic = null;
    // The hooks of the target object, once a fixture routes them.
    static Func<AttackData, Mob, Func<bool>, bool>? facingHook = null;
    static Action<AttackData, Mob, double>? reduceHook = null;
    static Action<AttackData, Mob, Action>? applyHook = null;
    // DamageType of an attack, once a fixture has the native objects. What a hit sets off after it, and what breaks the ice does.
    static Func<AttackData, int>? kindOf = null;
    static Action<AttackData, Mob>? networkHook = null;
    static Action<Mob>? shatter = null;
    static Action<Mob>? iceBroken = null;
    // AttackUtils.hit (#6976), through the mod's hook if the build has one, as the VM dispatches it.
    static void Hit(AttackData attack, Mob target)
    {
        dc.tool.atk.Hook__AttackUtils.orig_hit native = (a, e) =>
        {
            var m = (Mob)e;
            a.lastHitTarget = m;
            if (cinematic?.Invoke() == true) { results.Add("missEarly"); return; }
            // MobAttackTarget.updateAffixes (#21275): electricity on a wet enemy (affect 137) is a critical.
            if (kindOf?.Invoke(a) == 6 && AffectsOf(m).Contains(137)) TagsOf(a).Add(2);
            Damages(a, m, HitResultOf(a, m));
            // MobAttackTarget.preHitResultUpdate (#21278) breaks the ice first. The Shatter aspect strikes from there.
            if (!TagsOf(a).Contains(13) && AffectsOf(m).Remove(23)) { iceBroken?.Invoke(m); shatter?.Invoke(m); }
            // AttackTargetImpl.applyHit (#6812) calls the applyAttackResult of the enemy's class, and AttackData.onHit runs after it.
            if (applyHook == null) ApplyAttackResult(a, m); else applyHook(a, m, () => ApplyAttackResult(a, m));
            // postHitResultUpdate (#21279)
            if (a.finalDmg > 0) networkHook?.Invoke(a, m);
            afterApply?.Invoke(m);
        };
        if (HitHook == null) native(attack, target); else Invoke(HitHook, null, native, attack, target);
    }

    // Tags, affixes and the attack's own damage factors, as the native fields hold them.
    static HashSet<int> TagsOf(AttackData a) => Fields<HashSet<int>>.Get(a, "tagSet") ?? NewSet(a, "tagSet");
    static HashSet<int> AffectsOf(object owner) => Fields<HashSet<int>>.Get(owner, "affectSet") ?? NewSet(owner, "affectSet");
    static HashSet<int> NewSet(object owner, string name) { var set = new HashSet<int>(); Fields<HashSet<int>>.Set(owner, set, name); return set; }
    public static bool HasTag(AttackData __instance, int __0, ref bool __result) { __result = TagsOf(__instance).Contains(__0); return false; }
    public static bool AddTag(AttackData __instance, int __0) { TagsOf(__instance).Add(__0); return false; }
    // Only the affix IgnoreGlobalShield is asked for.
    public static bool HasAffix(AttackData __instance, ref bool __result) { __result = __instance.affixes != null; return false; }
    // #1819: the carrier's place before the source's.
    public static bool GetFromX(AttackData __instance, ref double? __result)
    {
        var from = __instance.carrier ?? __instance.source;
        __result = from == null ? null : (from.cx + from.xr) * 24;
        return false;
    }

    // Protections of a target, by affect id as in AttackTargetImpl.updateHitResult (#6805): 96 blocks every facing strike, 100 one
    // without carrier, tag 14 and tag 29. 99 halves a facing strike with a carrier, 98 a facing one, 101 every one. 28 is the
    // global shield.
    static readonly List<string> results = new();
    static string HitResultOf(AttackData a, Mob m)
    {
        var tags = TagsOf(a);
        var affects = AffectsOf(m);
        string result = Fields<string>.Get(a, "roll") ?? "normal";
        bool Facing()
        {
            // #6817: a bullet is judged by its flight and at most 0.4 * PI from the horizontal, everything else by its place.
            // Compared with the target's direction. A strike without carrier and source never faces it.
            bool Native()
            {
                var from = a.carrier ?? a.source;
                if (from is Bullet { } shot)
                {
                    double off = Math.Atan2(Fields<double>.Get(shot, "dy") + Fields<double>.Get(shot, "bdy"),
                        Fields<double>.Get(shot, "dx") + Fields<double>.Get(shot, "bdx")) - (m.dir == 1 ? Math.PI : 0);
                    return Math.Abs(off < -Math.PI ? off + 2 * Math.PI : off) <= .4 * Math.PI;
                }
                return from != null && (from.cx + from.xr < m.cx + m.xr ? -1 : 1) == m.dir;
            }
            return facingHook != null ? facingHook(a, m, Native) : Native();
        }
        if (!tags.Contains(7))
        {
            if (affects.Contains(96) && Facing()) result = "block";
            else if (affects.Contains(100) && a.carrier == null && !tags.Contains(14) && !tags.Contains(29) && Facing()) result = "block";
            else if (affects.Contains(99) && a.carrier != null && Facing() || affects.Contains(98) && Facing() || affects.Contains(101)) result = "partial";
        }
        if (affects.Contains(28) && !tags.Contains(8) && a.affixes == null) result = "block";
        if (tags.Contains(2) && result == "normal") result = "critical";
        if (tags.Contains(3) && result is "miss" or "block") result = "normal";
        results.Add(result);
        return result;
    }
    // AttackUtils.updateDamages (#36019). The target's share (#6808) holds the partial block and what a test adds.
    static void Damages(AttackData a, Mob m, string result)
    {
        // The bonuses come before the target's share. Oil (affect 94) adds 12% to fire (#6806).
        double bonus = (a.dmgBonusMul > 0 ? a.dmgBonusMul : 1) + (kindOf?.Invoke(a) == 5 && AffectsOf(m).Contains(94) ? .12 : 0);
        double share = (result == "partial" ? .5 : 1) * (Fields<object>.Get(m, "share") is double own ? own : 1);
        reduceHook?.Invoke(a, m, share);
        double raw = Convert.ToDouble(a.baseDmg, System.Globalization.CultureInfo.InvariantCulture) * a.dmgMultiplier * share *
            bonus * (result == "critical" ? a.critMul : 1);
        if (raw > 0 && raw < 1) raw = 1;
        a.rawFinalDmg = raw;
        double cap = Fields<object>.Get(m, "cap") is double limit ? limit : -1;
        a.finalDmg = result is "miss" or "block" ? 0 : FinalDmg(a, raw, cap) - (Fields<object>.Get(m, "negation") is int less ? less : 0);
    }
    // AttackUtils.computeFinalDmg (#36023): Const.scaleHeroValueToTier, plus dmgScaledAdd, cut to an integer. Tier 1 is no scale.
    static int FinalDmg(AttackData a, double raw, double cap)
    {
        double value = raw * (a.sourceTier > 1 ? Math.Pow(1.15, a.sourceTier - 1) : 1) + a.dmgScaledAdd;
        return (int)(cap >= 0 ? Math.Min(value, cap) : value);
    }
    // Entity.applyAttackResult (#852): life is written first and can go below zero, then inflictedDmg, beforeTryToPreventDeath,
    // tryToPreventDeath at zero, onDamage, and onDie if the target is still at zero.
    static void ApplyAttackResult(AttackData a, Mob m)
    {
        int life = m.life, damage = a.finalDmg;
        if (life <= 0 || damage <= 0) return;
        // A boss takes less of a strong strike than the number says (dmgSoftCapMin, dmgSoftCapMax, #854).
        if (Fields<object>.Get(m, "softcap") is double kept) damage = (int)(damage * kept);
        int absorbed = Math.Min(shield, damage);
        shield -= absorbed;
        if (damage > absorbed) m.life = life - (damage - absorbed);
        a.inflictedDmg = absorbed + Math.Min(life, damage - absorbed);
        Invoke(ms.GetMethod("Hook_Mob_beforeTryToPreventDeath", Any)!, receiver, NativeBefore, m, a, (double)life);
        if (m.life <= 0) preventDeath?.Invoke(m);
        if (!skipsOnDamage) Invoke(ms.GetMethod("Hook_Mob_onDamage", Any)!, receiver, NativeOnDamage, m, a);
        if (m.life <= 0 && !m.onDieDone)
        {
            if (m is dc.en.mob.S_ZombieFly or dc.en.mob.FlyZombie) m.onDie(); // #852 dispatches the subclass before #1061
            else Invoke(ms.GetMethod("Hook_Mob_onDie", Any)!, null, NativeOnDie, m);
        }
    }
    // A class whose onDamage returns before the base method, as a hidden Tick does (#8859).
    static bool skipsOnDamage = false;
    // AttackUtils.createFromHero (#18523) -> AttackData._create (#4905) -> AttackData.init(source, dmg) (#1802): source is the
    // first argument; carrier, sourceWeapon and sourceItem are null; baseDmg is the damage.
    static AttackData CreateFromHero(Entity source, double damage)
    {
        var a = Blank<AttackData>();
        a.source = source; a.carrier = null!; a.sourceWeapon = null!; a.sourceItem = null!;
        a.baseDmg = a.rawFinalDmg = damage; a.dmgMultiplier = 1; a.critMul = 2; a.finalDmg = (int)Math.Round(damage);
        return a;
    }
    // AttackUtils.createFromHeroItem (#18437): createFromHero(actor, dmg), then sourceItem = item.
    static AttackData CreateFromHeroItem(Entity actor, InventItem item, double damage)
    {
        var a = CreateFromHero(actor, damage);
        a.sourceItem = item;
        return a;
    }
    public static bool AttackUtilsClass(ref dc.tool.atk._AttackUtils __result) { __result = Blank<dc.tool.atk._AttackUtils>(); return false; }
    // The tier of the infection that a replay must not add.
    static double infection = 1;
    public static bool CreateFromHeroStatic(ref HlFunc<AttackData, Entity, object, int?> __result)
    {
        __result = (hero, dmg, tier) =>
        {
            var a = CreateFromHero(hero, Convert.ToDouble(dmg, System.Globalization.CultureInfo.InvariantCulture));
            a.dmgMultiplier = infection;
            a.sourceTier = tier ?? 1;
            return a;
        };
        return false;
    }
    public static bool HitStatic(ref HlAction<AttackData, Entity> __result)
    {
        __result = (a, target) =>
        {
            replays.Add((a.source, Convert.ToDouble(a.baseDmg, System.Globalization.CultureInfo.InvariantCulture), target));
            replayed = a;
            Hit(a, (Mob)target);
        };
        return false;
    }
    static AttackData? replayed;
    public static bool ComputeFinalDmg(ref HlFunc<int, AttackData, double, double> __result) { __result = (a, raw, cap) => FinalDmg(a, raw, cap); return false; }
    // AttackUtils.createFromHeroAndHit (#18439): createFromHero(e, dmg, tier), then hit(attack, target).
    public static bool CreateFromHeroAndHit(ref HlFunc<AttackData, Entity, object, int?, Entity> __result)
    {
        __result = (hero, dmg, tier, target) =>
        {
            var damage = Convert.ToDouble(dmg, System.Globalization.CultureInfo.InvariantCulture);
            replays.Add((hero, damage, target));
            var a = CreateFromHero(hero, damage);
            Hit(a, (Mob)target);
            return a;
        };
        return false;
    }

    // ---- the wire records ----
    // The guest's strikes wait for the frame's flush. Reads any line of either build: "D" for a strike of D damage, "D>L" for
    // what the host answered or announced, "none" and "gone" for a refusal. A number of a sender other than 1 stands in front.
    static void FlushStrikes(Peer peer) { Use(peer); Invoke(typeof(NetNode).GetMethod("FlushMobHits", Inst)!, peer.Net); }
    static IEnumerable<string> Records(IEnumerable<string> lines) => lines.Select(l => l.Trim()).Where(l => l.StartsWith("MOBEVENT|", StringComparison.Ordinal))
        .SelectMany(l => l.Substring("MOBEVENT|".Length).Split(';')).Select(e => e.Substring(e.IndexOf('\u00A7') + 1)).Where(e => e.StartsWith("hit", StringComparison.Ordinal));
    static string Plain(string record)
    {
        var f = record.Split('|');
        if (f[0] == "hit2") return f[2];
        if (f[0] != "hitres") return record;
        return (f[1] == "1" ? "" : f[1] + ":") + (f[3] == "hit" ? f[4] + ">" + f[6] : f[3]);
    }
    static string[] Plain(IEnumerable<string> lines) => Records(lines).Select(Plain).ToArray();
    public static bool Pointer(object __instance, ref nint __result) { __result = RuntimeHelpers.GetHashCode(__instance); return false; }
    public static bool ReadRoom(ref dc.level.Room __result) { __result = Blank<dc.level.Room>(); __result.id = 1; return false; }
    public static bool EntityHasAffect(Entity __instance, int __0, ref bool __result) { __result = AffectsOf(__instance).Contains(__0); return false; }
    public static bool Kind(Mob __0, ref string __result) { __result = __0.type?.ToString() ?? __0.GetType().Name; return false; }
    public static bool Skip() => false;
    public static bool NotBoss(ref bool __result) { __result = false; return false; }
    public static bool Item(object __instance, int __0, ref object __result) { __result = Fields<List<object>>.Get(__instance, "items")?[__0]!; return false; }

    // ---- the transport below SendLineSafe ----
    static readonly Dictionary<NetNode, Peer> peersByNode = new(ReferenceEqualityComparer.Instance);
    public static bool Record(NetNode __instance, string __0, ref Task __result)
    {
        peersByNode[__instance].Sent.Add(__0);
        __result = Task.CompletedTask;
        return false;
    }

    sealed class Peer
    {
        public string Name = "";
        public bool Host;
        public NetNode Net = null!;
        public Hero Hero = null!;
        public GhostKing Partner = null!;       // the other player's avatar
        public Level Level = null!;
        public Team TeamMob = null!, TeamHero = null!;
        public readonly List<object> Entities = new();
        public readonly List<string> Sent = new();
        public int Delivered;
        public object?[]? Statics;
    }

    // ---- per-peer static state ----
    static ModCore.Modules.Game gameModule = null!;
    static FieldInfo[] state = null!;
    static object?[] initialState = null!;
    static Peer? current;
    static bool IsStateType(Type t) => t == ms || (t.DeclaringType != null && IsStateType(t.DeclaringType));
    static object? Capture(object? value, bool contents)
    {
        if (!contents || value == null) return value;
        switch (value)
        {
            case IDictionary d: { var entries = new List<DictionaryEntry>(); var walk = d.GetEnumerator(); while (walk.MoveNext()) entries.Add(walk.Entry); return entries; }
            case IList l: return l.Cast<object?>().ToList();
            case string: return value;
        }
        if (value is IEnumerable e && value.GetType().GetMethod("Clear", Type.EmptyTypes) != null) return e.Cast<object?>().ToList();
        // A plain holder (MobLifecycleLedger): its own collection fields.
        return value.GetType().GetFields(Inst).Where(f => typeof(IEnumerable).IsAssignableFrom(f.FieldType) && f.FieldType != typeof(string))
            .ToDictionary(f => f, f => Capture(f.GetValue(value), true));
    }
    static void Refill(object? target, object? saved)
    {
        if (target == null || saved == null) return;
        var type = target.GetType();
        switch (target)
        {
            case IDictionary d: d.Clear(); foreach (DictionaryEntry entry in (List<DictionaryEntry>)saved) d.Add(entry.Key, entry.Value); return;
            case IList { IsFixedSize: true } a: { var items = (List<object?>)saved; for (int i = 0; i < items.Count; i++) a[i] = items[i]; return; }
            case IList l: l.Clear(); foreach (var item in (List<object?>)saved) l.Add(item); return;
        }
        if (saved is Dictionary<FieldInfo, object?> holder) { foreach (var (f, v) in holder) Refill(f.GetValue(target), v); return; }
        type.GetMethod("Clear", Type.EmptyTypes)!.Invoke(target, null);
        var add = type.GetMethod("Add", Inst, null, type.GetGenericArguments(), null) ?? type.GetMethod("Enqueue") ?? type.GetMethod("AddOrUpdate");
        foreach (var item in (List<object?>)saved)
        {
            if (add!.GetParameters().Length == 2)
            {
                var kv = item!.GetType();
                add.Invoke(target, new[] { kv.GetProperty("Key")!.GetValue(item), kv.GetProperty("Value")!.GetValue(item) });
            }
            else add!.Invoke(target, new[] { item });
        }
    }
    static object?[] CaptureAll() => state.Select(f => Capture(f.GetValue(null), f.IsInitOnly)).ToArray();
    static void RestoreAll(object?[] saved)
    {
        for (int i = 0; i < state.Length; i++)
            if (state[i].IsInitOnly) Refill(state[i].GetValue(null), saved[i]);
            else state[i].SetValue(null, saved[i]);
    }
    static void Use(Peer peer)
    {
        if (!ReferenceEquals(current, peer))
        {
            if (current != null) current.Statics = CaptureAll();
            // The setter retires the alias world of the seat that is leaving. Bring back the one of this seat afterwards.
            session.GetProperty("NetRef", Any)!.SetValue(null, peer.Net);
            RestoreAll(peer.Statics ?? initialState);
            current = peer;
        }
        ModEntry.me = peer.Hero;
        FieldOf(typeof(ModCore.Modules.Game), "<HeroInstance>k__BackingField").SetValue(gameModule, peer.Hero); // the running game's hero
        FieldOf(entryType, "_net").SetValue(null, peer.Net);
        if (!ReferenceEquals(session.GetProperty("NetRef", Any)!.GetValue(null), peer.Net)) session.GetProperty("NetRef", Any)!.SetValue(null, peer.Net);
        Array.Clear(ModEntry.clients); Array.Clear(ModEntry.clientIds);
        ModEntry.clients[0] = peer.Partner;                   // TryGetClientIndex: the other peer's id maps to slot 0 on both sides
        ModEntry.clientIds[0] = peer.Host ? 2 : 1;
    }

    static NetNode NewNode(bool host)
    {
        var node = (NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
        foreach (var f in typeof(NetNode).GetFields(Inst))
            if (f.FieldType.Name.StartsWith("PendingQueue", StringComparison.Ordinal) || f.FieldType.Name.StartsWith("LatestValueQueue", StringComparison.Ordinal))
                f.SetValue(node, f.FieldType.GetConstructor(Inst, null, new[] { typeof(int) }, null)!.Invoke(new object[] { 128 }));
        FieldOf(typeof(NetNode), "_log").SetValue(node, Serilog.Log.Logger);
        FieldOf(typeof(NetNode), "_role").SetValue(node, Enum.Parse(roleType, host ? "Host" : "Client"));
        FieldOf(typeof(NetNode), "ID").SetValue(node, host ? 1 : 2);
        FieldOf(typeof(NetNode), "_useSteamTransport").SetValue(node, true);   // IsAlive without a socket or SDK
        FieldOf(typeof(NetNode), "_cts").SetValue(node, new CancellationTokenSource());
        FieldOf(typeof(NetNode), "_sync").SetValue(node, new object());
        FieldOf(typeof(NetNode), "_clientsLock").SetValue(node, new object());
        foreach (var name in new[] { "_remotes", "_clients", "_steamClients" })
        { var f = FieldOf(typeof(NetNode), name); f.SetValue(node, Activator.CreateInstance(f.FieldType, true)); }
        if (host)
        {
            // One admitted Steam guest with id 2 (HasAnyConnection reads the connection table).
            var steamClients = (IDictionary)FieldOf(typeof(NetNode), "_steamClients").GetValue(node)!;
            steamClients.Add(2, Blank(steamClients.GetType().GetGenericArguments()[1]));
            FieldOf(typeof(NetNode), "_connectedClientCount").SetValue(node, 1);
        }
        else
        {
            FieldOf(typeof(NetNode), "_hasRemote").SetValue(node, true);           // connected to its host
            FieldOf(typeof(NetNode), "_clientBaselineReceived").SetValue(node, 1); // a running session, past its join baseline
        }
        return node;
    }

    static Mob NewMob(Type type, Peer peer, Team team, int cx = EnemyCx, int cy = EnemyCy)
    {
        var mob = (Mob)Blank(type);
        mob._level = peer.Level; mob._team = team;
        mob.life = mob.maxLife = 100;
        mob.cx = cx; mob.cy = cy; mob.xr = .5; mob.yr = 1;
        mob.visible = mob.isOnScreen = mob.initDone = true; mob.hasGravity = true;
        return mob;
    }
    // A hero item actor as its constructor leaves it (PetMob #8219 and Decoy #27842 store the owner in Entity.parent).
    static Mob NewActor(Type type, Peer peer, Entity owner)
    {
        var actor = NewMob(type, peer, peer.TeamHero, EnemyCx - 2, EnemyCy);
        actor.parent = owner;
        return actor;
    }

    static int nextUid = 100;
    static Peer NewPeer(string name, bool host)
    {
        var peer = new Peer { Name = name, Host = host, Net = NewNode(host) };
        peersByNode[peer.Net] = peer;
        peer.Level = Blank<Level>();
        var map = Blank<LevelMap>(); map.seed = Seed; peer.Level.map = map;
        peer.TeamMob = Blank<Team>(); peer.TeamHero = Blank<Team>();
        peer.Level.teamMob = peer.TeamMob; peer.Level.teamHero = peer.TeamHero;
        peer.Level.ftime = 100;
        peer.Level.entities = Blank<dc.hl.types.ArrayObj>();
        peer.Hero = Blank<Hero>(); peer.Hero._level = peer.Level; peer.Hero._team = peer.TeamHero; peer.Hero.life = peer.Hero.maxLife = 100;
        Fields<int>.Set(peer.Hero, ++nextUid, "__uid");
        peer.Partner = Blank<GhostKing>(); peer.Partner._level = peer.Level; peer.Partner._team = peer.TeamHero; Fields<int>.Set(peer.Partner, ++nextUid, "__uid");
        return peer;
    }
    static void AddEntity(Peer peer, object entity)
    {
        peer.Entities.Add(entity);
        Fields<List<object>>.Set(peer.Level.entities, peer.Entities, "items");
        Fields<int>.Set(peer.Level.entities, peer.Entities.Count, "length");
    }

    // Lines one peer sent since the last delivery, read by the other peer's receive entry points (the transport reader's
    // fast path, then the main-thread drain's HandleLine). A host reads its guest as sender 2; a guest reads its host stream.
    static string[] Deliver(Peer from, Peer to)
    {
        var lines = from.Sent.Skip(from.Delivered).Select(l => l.Trim()).ToArray();   // the reader trims each framed line
        from.Delivered = from.Sent.Count;
        Use(to);
        int? sender = to.Host ? 2 : null;
        var fast = typeof(NetNode).GetMethod("TryHandleFastPathLine", Inst)!;
        var handle = typeof(NetNode).GetMethod("HandleLine", Inst)!;
        foreach (var line in lines)
            if (!(bool)Invoke(fast, to.Net, line, sender)!)
                Invoke(handle, to.Net, line, sender, null);
        return lines;
    }
    static void Frame(Peer peer)
    {
        Use(peer);
        if (peer.Host)
        {
            Ms("RunHostIncomingFrameConsume", peer.Net);
            Ms("FlushHostMobRegistry", peer.Net);
        }
        else Ms("RunClientIncomingFrameConsume", peer.Net);
    }
    static int NetIdOf(Mob mob) => ((IDictionary)FieldOf(ms, "MobToId").GetValue(null)!).Contains(mob)
        ? (int)((IDictionary)FieldOf(ms, "MobToId").GetValue(null)!)[mob]! : -1;
    static string[] HitEvents(IEnumerable<string> lines) => lines.Where(l => l.StartsWith("MOBEVENT|", StringComparison.Ordinal) && l.Contains("\u00A7hit", StringComparison.Ordinal)).ToArray();
    static string Show(IEnumerable<string> lines) => "[" + string.Join(" ; ", lines.Select(l => l.Trim()).Select(l => l.Length > 120 ? l.Substring(0, 120) + "..." : l)) + "]";

    // One shared level: the host's enemy and, on the guest, its unbound local copy of the same level entity, bound by MOBREG.
    sealed class World { public Peer Host = null!, Client = null!; public Mob HostEnemy = null!, Replica = null!; public int NetId; }
    static World NewWorld(Func<Peer, IEnumerable<object>>? clientExtras = null, Func<Peer, IEnumerable<object>>? hostExtras = null)
    {
        nativeHits.Clear(); replays.Clear(); nativeDies.Clear();
        var w = new World { Host = NewPeer("host", true), Client = NewPeer("client", false) };
        w.HostEnemy = NewMob(typeof(dc.en.mob.Zombie), w.Host, w.Host.TeamMob);
        AddEntity(w.Host, w.HostEnemy);
        foreach (var extra in hostExtras?.Invoke(w.Host) ?? Array.Empty<object>()) AddEntity(w.Host, extra);
        w.Replica = NewMob(typeof(dc.en.mob.Zombie), w.Client, w.Client.TeamMob);
        AddEntity(w.Client, w.Replica);
        foreach (var extra in clientExtras?.Invoke(w.Client) ?? Array.Empty<object>()) AddEntity(w.Client, extra);
        Use(w.Host);
        foreach (var mob in w.Host.Entities.OfType<Mob>()) Ms("ObserveMobRegistrationLocked", w.Host.Level, mob);
        if (!(bool)Ms("RebuildMobArray", w.Host.Level)!) throw new InvalidOperationException("host registry rebuild rejected");
        w.NetId = NetIdOf(w.HostEnemy);
        Frame(w.Host);                                          // FlushHostMobRegistry: MOBREG
        Use(w.Client);
        foreach (var mob in w.Client.Entities.OfType<Mob>()) Ms("ObserveMobRegistrationLocked", w.Client.Level, mob);
        if (!(bool)Ms("RebuildMobArray", w.Client.Level)!) throw new InvalidOperationException("client registry rebuild rejected");
        var registry = Deliver(w.Host, w.Client);
        Frame(w.Client);                                        // ConsumeIncomingMobRegistry binds the unbound local
        if (w.NetId <= 0 || NetIdOf(w.Replica) != w.NetId || !registry.Any(l => l.StartsWith("MOBREG|", StringComparison.Ordinal)))
            throw new InvalidOperationException($"replica not bound: host NetId={w.NetId} client NetId={NetIdOf(w.Replica)} lines={Show(registry)}");
        return w;
    }

    // A client hero item actor's non-lethal hit on a host-owned enemy: one report, applied once by the host.
    static void ClientActor(Type type)
    {
        Mob actor = null!;
        var item = Blank<InventItem>();
        var w = NewWorld(client => new object[] { actor = NewActor(type, client, client.Hero) });
        Use(w.Client);
        int sentBefore = w.Client.Sent.Count;
        Hit(CreateFromHeroItem(actor, item, 20), w.Replica);
        FlushStrikes(w.Client);
        var reports = HitEvents(w.Client.Sent.Skip(sentBefore));
        string expected = $"MOBEVENT|{w.NetId},";
        Check(reports.Length == 1 && reports[0].StartsWith(expected, StringComparison.Ordinal) && Plain(reports).SequenceEqual(new[] { "20" }),
            $"client {type.Name}: a non-lethal hit on the host's enemy is reported once",
            $"replica NetId={w.NetId} life={w.Replica.life} reports={reports.Length} {Show(reports)}");

        Deliver(w.Client, w.Host);
        int hostSentBefore = w.Host.Sent.Count;
        Frame(w.Host);
        var answers = HitEvents(w.Host.Sent.Skip(hostSentBefore));
        var hostHits = nativeHits.Where(h => ReferenceEquals(h.Target, w.HostEnemy)).ToArray();
        Check(w.HostEnemy.life == 80 && replays.Count == 1 && replays[0].Damage == 20 && ReferenceEquals(replays[0].Hero, w.Host.Partner) &&
              hostHits.Length == 1 && Plain(answers).SequenceEqual(new[] { "2:20>80" }),
            $"host, {type.Name} hit: the guest's damage is applied exactly once",
            $"host life={w.HostEnemy.life} native replays={replays.Count}{(replays.Count > 0 ? $" (damage {replays[0].Damage}, by sending avatar {ReferenceEquals(replays[0].Hero, w.Host.Partner)})" : "")} " +
            $"onDamage on host enemy={hostHits.Length} answers={answers.Length} {Show(answers)}");
    }

    // The full exchange for one pet: hit, host answer applied on the guest without an echo, a second hit, then a lethal hit.
    static void RoundTrip()
    {
        Mob pet = null!;
        var item = Blank<InventItem>();
        var w = NewWorld(client => new object[] { pet = NewActor(typeof(dc.en.mob.S_ProtectorMushroom), client, client.Hero) });
        Use(w.Client);
        Hit(CreateFromHeroItem(pet, item, 20), w.Replica);
        FlushStrikes(w.Client);
        Deliver(w.Client, w.Host); Frame(w.Host);
        int clientSent = w.Client.Sent.Count;
        var answer = Deliver(w.Host, w.Client); Frame(w.Client);
        Check(w.Replica.life == 80 && HitEvents(answer).Length == 1 && w.Client.Sent.Count == clientSent,
            "round trip: the host's answer sets the guest's replica and is not echoed",
            $"replica life={w.Replica.life} host answer={Show(HitEvents(answer))} guest lines after it={w.Client.Sent.Count - clientSent}");

        Use(w.Client);
        Hit(CreateFromHeroItem(pet, item, 20), w.Replica);
        FlushStrikes(w.Client);
        var second = HitEvents(w.Client.Sent.Skip(clientSent));
        Deliver(w.Client, w.Host); Frame(w.Host);
        Check(Plain(second).SequenceEqual(new[] { "20" }) && w.HostEnemy.life == 60 && replays.Count == 2,
            "round trip: a second pet hit is reported and applied once more",
            $"reports={Show(second)} host life={w.HostEnemy.life} native replays={replays.Count}");

        Deliver(w.Host, w.Client); Frame(w.Client);
        clientSent = w.Client.Sent.Count;
        Use(w.Client);
        Hit(CreateFromHeroItem(pet, item, 70), w.Replica);
        FlushStrikes(w.Client);
        var lethal = HitEvents(w.Client.Sent.Skip(clientSent));
        bool suppressed = nativeDies.Count(m => ReferenceEquals(m, w.Replica)) == 0 && w.Replica.life > 0;   // the guest never runs the death itself
        Deliver(w.Client, w.Host); Frame(w.Host);
        Check(Plain(lethal).SequenceEqual(new[] { "70" }) && suppressed && w.HostEnemy.life <= 0 && replays.Count == 3 &&
              nativeDies.Count(m => ReferenceEquals(m, w.HostEnemy)) == 1 && w.Host.Sent.Count(l => l.StartsWith("MOBDIE|", StringComparison.Ordinal)) == 1,
            "round trip: a lethal pet hit is reported once and the host kills its enemy once",
            $"reports={Show(lethal)} guest onDie suppressed={suppressed} host life={w.HostEnemy.life} native replays={replays.Count} " +
            $"host onDie={nativeDies.Count(m => ReferenceEquals(m, w.HostEnemy))} MOBDIE={w.Host.Sent.Count(l => l.StartsWith("MOBDIE|", StringComparison.Ordinal))}");
    }

    // Guards: the guest never reports a hit the host already simulates. Neither actor arises in today's game (since K1 no guest
    // builds a replica of a pet, and the partner's avatar uses no skills); they pin the rule's two conditions: an actor owned by
    // the host's avatar, and a host-owned replica (a pet type on the mob team, bound by MOBREG like any enemy) even with the local
    // hero as its parent.
    static void ClientNotOwn()
    {
        Mob remotePet = null!, hostileCat = null!;
        var item = Blank<InventItem>();
        var w = NewWorld(client => new object[] { remotePet = NewActor(typeof(dc.en.mob.S_Cat), client, client.Partner) });
        Use(w.Client);
        int sent = w.Client.Sent.Count;
        Hit(CreateFromHeroItem(remotePet, item, 20), w.Replica);
        FlushStrikes(w.Client);
        var reports = HitEvents(w.Client.Sent.Skip(sent));
        Check(reports.Length == 0 && w.Replica.life == 100, "client: an actor owned by the host's avatar neither damages the replica nor is reported",
            $"replica life={w.Replica.life} reports={Show(reports)}");

        Mob hostCat = null!;
        var w2 = NewWorld(client => new object[] { hostileCat = NewMob(typeof(dc.en.mob.S_Cat), client, client.TeamMob, EnemyCx + 8, EnemyCy) },
                          host => new object[] { hostCat = NewMob(typeof(dc.en.mob.S_Cat), host, host.TeamMob, EnemyCx + 8, EnemyCy) });
        Use(w2.Client);
        hostileCat.parent = w2.Client.Hero;   // even with the local hero as its parent, a host-owned replica is the host's
        bool bound = NetIdOf(hostileCat) > 0;
        sent = w2.Client.Sent.Count;
        Hit(CreateFromHeroItem(hostileCat, item, 20), w2.Replica);
        FlushStrikes(w2.Client);
        reports = HitEvents(w2.Client.Sent.Skip(sent));
        Check(bound && reports.Length == 0 && w2.Replica.life == 100, "client: a host-owned replica neither damages another nor is reported",
            $"S_Cat on the mob team NetId={NetIdOf(hostileCat)} replica life={w2.Replica.life} reports={Show(reports)}");
    }

    // The host's own pet: native damage once, one answer to the guest; no replay, and the guest applies it without a report.
    static void HostPet()
    {
        Mob pet = null!;
        var item = Blank<InventItem>();
        var w = NewWorld(hostExtras: host => new object[] { pet = NewActor(typeof(dc.en.mob.S_ProtectorMushroom), host, host.Hero) });
        Use(w.Host);
        int hostSent = w.Host.Sent.Count;
        Hit(CreateFromHeroItem(pet, item, 20), w.HostEnemy);
        var answers = HitEvents(w.Host.Sent.Skip(hostSent));
        int clientSent = w.Client.Sent.Count;
        Deliver(w.Host, w.Client); Frame(w.Client);
        Check(w.HostEnemy.life == 80 && replays.Count == 0 && Plain(answers).SequenceEqual(new[] { "20>80" }) &&
              NetIdOf(pet) < 0 && w.Replica.life == 80 && w.Client.Sent.Count == clientSent,
            "host pet: damage applied natively once, answered once, not echoed by the guest",
            $"host life={w.HostEnemy.life} replays={replays.Count} answers={Show(answers)} pet NetId={NetIdOf(pet)} replica life={w.Replica.life} " +
            $"guest lines={w.Client.Sent.Count - clientSent}");
    }

    // The client hero's own hit keeps its report (unchanged path).
    static void ClientHero()
    {
        var w = NewWorld();
        Use(w.Client);
        int sent = w.Client.Sent.Count;
        Hit(CreateFromHero(w.Client.Hero, 20), w.Replica);
        FlushStrikes(w.Client);
        var reports = HitEvents(w.Client.Sent.Skip(sent));
        Deliver(w.Client, w.Host); Frame(w.Host);
        Check(Plain(reports).SequenceEqual(new[] { "20" }) && w.HostEnemy.life == 80 && replays.Count == 1,
            "client hero: its own hit is reported and applied once (unchanged)",
            $"reports={Show(reports)} host life={w.HostEnemy.life} replays={replays.Count}");
    }

    static void Install()
    {
        FieldsOn(typeof(Entity), "cx cy xr yr dir life maxLife destroyed onDieDone visible isOnScreen isOutOfGame lastOutOfGame onScreenRecent _level _team spr parent __uid hasGravity initDone");
        FieldsOn(typeof(Mob), "elite loots hidden queuedSkill queuedOldSkill aTarget nemesisTarget type");
        FieldsOn(typeof(Level), "__uid teamMob teamHero entities map");
        FieldsOn(typeof(dc.level.Room), "id");
        Replace(typeof(HaxeProxy.Runtime.HaxeProxyBase).GetMethod("get_HashlinkPointer", Any), nameof(Pointer));
        Replace(typeof(LevelMap).GetMethod("getRoomAt", Any), nameof(ReadRoom));
        Replace(ms.GetMethod("GetMobTypeIdSafe", Any), nameof(Kind));
        FieldsOn(typeof(dc.libs.Process), "ftime");
        FieldsOn(typeof(LevelMap), "id seed");
        FieldsOn(typeof(dc.hl.types.ArrayBase), "length");
        FieldsOn(typeof(AttackData), "source carrier sourceWeapon sourceItem baseDmg rawFinalDmg inflictedDmg hitResult finalDmg " +
            "dmgMultiplier critMul dmgBonusMul dmgScaledAdd dmgType breachBonus sourceTier affixes lastHitTarget");
        Replace(typeof(AttackData).GetMethod("hasTag", Any), nameof(HasTag));
        Replace(typeof(AttackData).GetMethod("addTag", Any), nameof(AddTag));
        Replace(typeof(AttackData).GetMethod("hasAffix", Any), nameof(HasAffix));
        Replace(typeof(AttackData).GetMethod("getFromX", Any), nameof(GetFromX));
        Replace(typeof(Entity).GetMethod("hasAffect", Any), nameof(EntityHasAffect));
        Replace(typeof(dc.HitResult.Miss).GetConstructor(Type.EmptyTypes), nameof(Skip));
        Replace(typeof(dc.hl.types.ArrayObj).GetMethod("getDyn", new[] { typeof(int) }), nameof(Item));
        Replace(typeof(Mob).GetMethod("getChargingOldSkill", Any), nameof(Skip));
        Replace(typeof(Mob).GetMethod("getChargingNewSkill", Any), nameof(Skip));
        Replace(Mod.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers", true)!.GetMethod("IsBossMob", Any), nameof(NotBoss));
        Replace(typeof(dc.tool.atk.AttackUtils).GetProperty("Class", Static)!.GetMethod, nameof(AttackUtilsClass));
        Replace(typeof(dc.tool.atk._AttackUtils).GetProperty("createFromHeroAndHit", Inst)!.GetMethod, nameof(CreateFromHeroAndHit));
        Replace(typeof(dc.tool.atk._AttackUtils).GetProperty("createFromHero", Inst)!.GetMethod, nameof(CreateFromHeroStatic));
        Replace(typeof(dc.tool.atk._AttackUtils).GetProperty("hit", Inst)!.GetMethod, nameof(HitStatic));
        Replace(typeof(dc.tool.atk._AttackUtils).GetProperty("computeFinalDmg", Inst)!.GetMethod, nameof(ComputeFinalDmg));
        Replace(typeof(NetNode).GetMethod("SendLineSafe", Inst, null, new[] { typeof(string) }, null), nameof(Record));
        // ModCore's Game module, as DCCM installs it at start-up (Module<Game>.Instance; its HeroInstance follows the game).
        gameModule = Blank<ModCore.Modules.Game>();
        var instance = typeof(ModCore.Module<ModCore.Modules.Game>).GetField("instance", Static)!;
        if (instance.IsInitOnly) throw new InvalidOperationException("Module<Game>.instance is read-only");
        instance.SetValue(null, gameModule);
        var alias = Mod.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.TrackedMobAliasCache", true)!;
        state = Mod.GetTypes().Where(t => (IsStateType(t) || t == alias) && !t.ContainsGenericParameters)
            .SelectMany(t => t.GetFields(Static | BindingFlags.DeclaredOnly))
            .Where(f => !f.IsLiteral && !(f.IsInitOnly && f.FieldType == typeof(object)) && !f.FieldType.IsSubclassOf(typeof(Delegate)))
            .ToArray();
        initialState = CaptureAll();
    }

    public static int Run()
    {
        Install();
        if (!MultiplayerSettingsStorage.EnableMobsSync) throw new InvalidOperationException("mob sync setting is off in the private settings root");
        foreach (var type in HeroItemActors) ClientActor(type);
        RoundTrip();
        ClientNotOwn();
        HostPet();
        ClientHero();
        Console.WriteLine($"PET-DAMAGE pass={passed} fail={failed}");
        return failed;
    }

    // ---- the native facts the fixture's stand-ins follow, read from the pinned hlboot.dat ----
    static IEnumerable<HlObjField> AllFields(HlTypeWithObj type) =>
        (type.Obj.Super?.Value is HlTypeWithObj parent ? AllFields(parent) : Enumerable.Empty<HlObjField>()).Concat(type.Obj.Fields);
    public static int BytecodePin(string hlboot)
    {
        var binary = File.ReadAllBytes(hlboot);
        var sha = Convert.ToHexString(SHA256.HashData(binary));
        var pinned = (string)Mod.GetType("TwinCells.Startup.EnvironmentPins", true)!.GetField("HlbootSha256", Static)!.GetValue(null)!;
        Check(sha == pinned, "bytecode", "hlboot.dat is the pinned game code (" + sha.Substring(0, 16) + ")");
        var code = HlCode.FromBytes(binary);
        var types = code.Types.OfType<HlTypeWithObj>().GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.First());
        int Proto(string type, string method) => types[type].Obj.Protos.Single(p => p.Name == method).FIndex;
        int Bound(string type, string name)
        {
            var t = types[type]; var all = AllFields(t).ToList();
            var bound = t.Obj.Bindings.Where(b => all[b.FieldIndex].Name == name).Select(b => b.FunctionIndex)
                .Concat(t.Obj.Protos.Where(p => p.Name == name).Select(p => p.FIndex)).ToArray();
            return bound.Length == 1 ? bound[0] : throw new InvalidOperationException($"{type}.{name}: {bound.Length} functions");
        }
        int FieldIndex(string type, string name) => AllFields(types[type]).Select((f, i) => (f, i)).Single(x => x.f.Name == name).i;
        (HlOpcodeKind Kind, int[] P)[] Ops(int id) => code.GetFunctionById(id).Opcodes.Select(o => (o.Kind, o.Parameters.ToArray())).ToArray();
        string RegType(int fn, int reg) => code.GetFunctionById(fn).LocalVariables[reg].Value is HlTypeWithObj o ? o.Name : "?";

        int init = Proto("tool.atk.AttackData", "init");
        int source = FieldIndex("tool.atk.AttackData", "source"), carrier = FieldIndex("tool.atk.AttackData", "carrier"),
            weapon = FieldIndex("tool.atk.AttackData", "sourceWeapon"), sourceItem = FieldIndex("tool.atk.AttackData", "sourceItem"),
            parent = FieldIndex("Entity", "parent");
        var io = Ops(init);
        bool SetsNull(int field) => io.Select((o, i) => (o, i)).Any(x => x.o.Kind == HlOpcodeKind.SetThis && x.o.P[0] == field && x.i > 0 &&
            io[x.i - 1].Kind == HlOpcodeKind.Null && io[x.i - 1].P[0] == x.o.P[1]);
        Check(io[0].Kind == HlOpcodeKind.SetThis && io[0].P[0] == source && io[0].P[1] == 1 && SetsNull(carrier) && SetsNull(weapon) && SetsNull(sourceItem),
            "bytecode", "AttackData.init #" + init + " stores its first argument as source and clears carrier, sourceWeapon and sourceItem");

        int create = Bound("tool.atk.$AttackData", "_create"), fromHero = Bound("tool.atk.$AttackUtils", "createFromHero"),
            fromItem = Bound("tool.atk.$AttackUtils", "createFromHeroItem"), andHit = Bound("tool.atk.$AttackUtils", "createFromHeroAndHit"),
            hit = Bound("tool.atk.$AttackUtils", "hit");
        var co = Ops(create); var ho = Ops(fromHero); var it = Ops(fromItem); var ah = Ops(andHit);
        Check(co.Any(o => o.Kind == HlOpcodeKind.Call3 && o.P[1] == init && o.P[3] == 0) &&
              ho[0].Kind == HlOpcodeKind.Call3 && ho[0].P[1] == create && ho[0].P[2] == 0 &&
              it.Any(o => o.Kind == HlOpcodeKind.Call3 && o.P[1] == fromHero && o.P[2] == 0) &&
              it.Any(o => o.Kind == HlOpcodeKind.SetField && o.P[1] == sourceItem && o.P[2] == 1),
            "bytecode", "createFromHeroItem #" + fromItem + " -> createFromHero #" + fromHero + " -> _create #" + create + " -> init: the actor is the source, the item is sourceItem");
        Check(ah.Length == 3 && ah[0].Kind == HlOpcodeKind.Call3 && ah[0].P[1] == fromHero && ah[0].P[2] == 0 &&
              ah[1].Kind == HlOpcodeKind.Call2 && ah[1].P[1] == hit && ah[1].P[2] == ah[0].P[0] && ah[1].P[3] == 3,
            "bytecode", "createFromHeroAndHit #" + andHit + " is createFromHero(e, dmg, tier) then hit(attack, target)");

        // The order ApplyAttackResult above copies.
        int result = Proto("Entity", "applyAttackResult");
        var ro = Ops(result);
        int life = FieldIndex("Entity", "life"), inflicted = FieldIndex("tool.atk.AttackData", "inflictedDmg");
        int Slot(string name) => types["Entity"].Obj.Protos.Single(p => p.Name == name).PIndex;
        int Last(Func<(HlOpcodeKind Kind, int[] P), bool> match) => Array.FindLastIndex(ro, o => match(o));
        int lifeAt = Last(o => o.Kind == HlOpcodeKind.SetField && o.P[1] == life), inflictedAt = Last(o => o.Kind == HlOpcodeKind.SetField && o.P[1] == inflicted);
        int Called(string name) => Last(o => o.Kind == HlOpcodeKind.CallThis && o.P[1] == Slot(name));
        int[] order = { lifeAt, inflictedAt, Called("beforeTryToPreventDeath"), Called("tryToPreventDeath"), Called("onDamage"), Called("onDie") };
        Check(lifeAt > 0 && order.SequenceEqual(order.OrderBy(i => i)) && order.Distinct().Count() == order.Length,
            "bytecode", "Entity.applyAttackResult #" + result + " writes life, inflictedDmg, then calls beforeTryToPreventDeath, tryToPreventDeath, onDamage, onDie (ops " + string.Join(",", order) + ")");

        // Every createFromHeroItem call of each hero item actor passes the actor itself as the source.
        foreach (var actor in new[] { "en.mob.S_ProtectorMushroom", "en.mob.S_Cat", "en.mob.S_LilStaphy", "en.mob.Decoy" })
        {
            var sites = code.Functions.Where(f => f.Opcodes != null).SelectMany(f => f.Opcodes.Select((o, i) => (f, o, i)))
                .Where(x => x.o.Kind == HlOpcodeKind.Call3 && x.o.Parameters.ToArray() is var p && p[1] == fromItem)
                .Select(x => (Fn: x.f.FunctionIndex, Source: RegType(x.f.FunctionIndex, x.o.Parameters.ToArray()[2])))
                .Where(s => s.Source == actor).ToArray();
            Check(sites.Length > 0, "bytecode", $"{actor} builds {sites.Length} attack(s) with createFromHeroItem(itself, item, dmg) (functions {string.Join(",", sites.Select(s => s.Fn).Distinct())})");
        }
        int petCtor = Bound("en.pet.$PetMob", "__constructor__"), decoyCtor = Bound("en.mob.$Decoy", "__constructor__");
        var pc = Ops(petCtor); var dc_ = Ops(decoyCtor);
        Check(pc.Any(o => o.Kind == HlOpcodeKind.SetThis && o.P[0] == parent && RegType(petCtor, o.P[1]) == "Entity" && o.P[1] == 7) &&
              dc_.Any(o => o.Kind == HlOpcodeKind.SetThis && o.P[0] == parent && o.P[1] == 1),
            "bytecode", "PetMob #" + petCtor + " and Decoy #" + decoyCtor + " constructors store their owner argument in Entity.parent");
        Console.WriteLine("pet damage bytecode: " + passed + " passed, " + failed + " failed");
        return failed;
    }
}
