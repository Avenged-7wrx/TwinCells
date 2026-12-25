// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using HaxeProxy.Runtime;
using TwinCells.Diagnostics;
using dc.en;
using dc.tool.atk;
using dc.tool.atk.atkTargets;
using Entity = dc.Entity;
using Hook_Boot = dc.Hook_Boot;
using HSprite = dc.libs.heaps.slib.HSprite;
using InventItem = dc.tool.InventItem;
using Level = dc.pr.Level;
using LifeBar = dc.ui.LifeBar;
using PopDamage = dc.ui.PopDamage;
using Type = System.Type;

// One guest strike from the native hit to the host's verdict and back. PetDamageChecks has the two peers, the native order
// and the block rules, StrikeOwnershipChecks the hook routes. Every row sends real lines through the hit batch of an admitted
// ticket, the receive entry points, the host's native replay and the guest's frame. The rows compile against an older build too:
// they read new members by reflection, so a missing one is a failed row.
public static partial class PetDamageChecks
{
    static Mob enemy => mobs.Host;
    static Mob replica => mobs.Guest;
    static (Mob Host, Mob Guest) mobs;
    static NetNode guest => world.Client.Net;
    static NetNode server => world.Host.Net;
    static bool popup;                              // a popup on the host's screen
    static string[] toHost = null!, toGuest = null!; // what the last round carried
    static List<string> raw = new();                // the host's lines of the last round
    static ulong ticket;

    // ---- native effects that only a player sees ----
    static readonly List<string> effects = new();
    static readonly List<(int Shown, string Now)> numbers = new();
    static readonly Dictionary<object, int> numberOf = new(ReferenceEqualityComparer.Instance);
    static bool noNumbers;
    static readonly dc.String word = (dc.String)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(dc.String));
    static string lastWord = "";
    static bool Haxe(string __0, ref dc.String __result) { lastWord = __0; __result = word; return false; }
    static bool SetText(object __instance) { int i = numberOf[__instance]; numbers[i] = (numbers[i].Shown, lastWord); return false; }
    static bool Flash() { effects.Add("flash"); return false; }
    static bool Number(int __1) { effects.Add("number " + lastWord + " #" + __1.ToString("X6")); return false; }
    static bool Sound(AttackData __0) { effects.Add("sound " + __0.finalDmg); return false; }
    static bool Blood(AttackData __0, Entity __1) { effects.Add("blood" + (ReferenceEquals(__0.lastHitTarget, __1) ? "" : " without a target")); return false; }
    static bool SplatterClass(ref dc._Splatter __result) { __result = Blank<dc._Splatter>(); return false; }
    static bool Heavy(ref HlAction<Entity> __result) { __result = _ => effects.Add("burst"); return false; }

    // ---- damage types and affects ----
    static readonly dc.DamageType[] kinds = Enumerable.Range(0, 12).Select(_ => (dc.DamageType)Blank<dc.DamageType.Poison>()).ToArray();
    static bool TypeOfKind(byte __0, ref dc.DamageType __result) { __result = kinds[__0]; return false; }
    static int KindOf(AttackData a) => a.dmgType == null ? 0 : Array.FindIndex(kinds, k => ReferenceEquals(k, a.dmgType));
    static bool ReadKind(AttackData __0, ref byte __result) { __result = (byte)KindOf(__0); return false; }
    static bool AllAffects(Entity __instance, ref dc.hl.types.ArrayObj __result)
    {
        var all = AffectsOf(__instance);
        var list = Blank<dc.hl.types.ArrayObj>();
        Fields<int>.Set(list, 140, "length");
        Fields<List<object>>.Set(list, Enumerable.Range(0, 140).Select(id =>
        {
            var stacks = Blank<dc.hl.types.ArrayObj>();
            Fields<int>.Set(stacks, all.Contains(id) ? 1 : 0, "length");
            return (object)stacks;
        }).ToList(), "items");
        __result = list;
        return false;
    }
    static bool RemoveAll(Entity __instance, int __0)
    {
        bool worn = AffectsOf(__instance).Remove(__0);
        effects.Add("remove " + __0);
        if (worn) affectEnds?.Invoke((Mob)__instance, __0);
        return false;
    }
    // Once a fixture gives the affects their native times.
    static Action<Mob, int>? affectEnds = null;
    static Action<Mob, int, double, bool?>? timedSet = null;
    static Action<Mob, int, double>? timeReset = null;
    static bool ResetTime(Entity __instance, int __0, double __1) { timeReset?.Invoke((Mob)__instance, __0, __1); return false; }
    // The mod's own call reaches the hook as well. The hook is a detour of the native function.
    static void ModSets(Mob m, int id, double seconds, Ref<double> value, bool? ignoreResist)
    {
        if (timedSet != null) timedSet(m, id, seconds, ignoreResist); else SetAffect(m, id, () => AffectsOf(m).Add(id));
    }
    static IEnumerable<CodeInstruction> RouteSets(IEnumerable<CodeInstruction> code)
    {
        foreach (var i in code)
        {
            if (i.operand is MethodInfo { Name: "setAffectS" }) { i.opcode = System.Reflection.Emit.OpCodes.Call; i.operand = typeof(PetDamageChecks).GetMethod(nameof(ModSets), Static); }
            yield return i;
        }
    }
    static void GuestSets(int affect) => SetAffect(replica, affect, () => AffectsOf(replica).Add(affect));

    static bool CinematicOnHost()
    {
        if (!ReferenceEquals(current, world.Host)) return false;
        dc.pr.Hook_Game.orig_hasCinematic native = _ => popup;
        return (bool)Invoke(entryType.GetMethod("Hook_Game_hasCinematic", Inst)!, System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(entryType), native, null)!;
    }

    // MOBDIE lets the guest's enemy die through the native call.
    static bool Die(Mob __instance) { Invoke(ms.GetMethod("Hook_Mob_onDie", Any)!, null, NativeOnDie, __instance); return false; }

    static void InstallVerdicts()
    {
        Replace(typeof(Mob).GetMethod("onDie", Any), nameof(Die));
        FieldsOn(typeof(AttackTargetImpl), "parent");
        AttackTargetImpl Target(Mob m) { var t = Blank<AttackTargetImpl>(); t.parent = m; return t; }
        facingHook = (a, m, native) => Route<Hook_AttackTargetImpl.hook_isFacingAttack>("Hook_AttackTargetImpl.isFacingAttack") is { } route
            ? route((_, _) => native(), Target(m), a) : native();
        reduceHook = (a, m, share) => Route<Hook_AttackTargetImpl.hook_computeReduceMul>("Hook_AttackTargetImpl.computeReduceMul")?.Invoke((_, _) => share, Target(m), a);
        cinematic = CinematicOnHost;
        kindOf = KindOf;
        networkHook = (a, m) =>
        {
            var target = Blank<MobAttackTarget>();
            target.parent = m;
            if (Route<Hook_MobAttackTarget.hook_applyNetworkingPerk>("Hook_MobAttackTarget.applyNetworkingPerk") is { } route) route((_, attack) => Network(attack, m), target, a);
            else Network(a, m);
        };

        FieldsOn(typeof(Entity), "_targetable lifeBar oldLife");
        FieldsOn(typeof(LifeBar), "visible bg bar lastMax outline lines");
        FieldsOn(typeof(dc.h2d.Object), "x y");
        FieldsOn(typeof(dc.h2d.BatchElement), "visible");
        FieldsOn(typeof(PopDamage), "text");
        FieldsOn(typeof(dc.libs.Process), "destroyed");
        FieldsOn(typeof(Level), "fx");
        patches.Patch(typeof(dc.h2d.Object).GetProperty("visible")!.GetMethod, transpiler: new HarmonyMethod(typeof(PetDamageChecks), nameof(FieldBody)));
        Replace(typeof(dc.h2d.Object).GetMethods().Single(m => m.Name == "set_visible" && m.ReturnType == typeof(bool)), nameof(SetVisible));
        foreach (var name in new[] { "contactAttack", "onTouch", "destroy" }) Wire(typeof(Hook_Mob), name);
        foreach (var name in new[] { "canBeHitBy", "onDamage" }) Wire(typeof(Hook_Hero), name);
        Wire(typeof(dc.pr.Hook_Level), "onDispose");
        Wire(typeof(Hook_Boot), "update");
        Replace(typeof(ModCore.Utilities.StringUtils).GetMethod("AsHaxeString", new[] { typeof(string) }), nameof(Haxe));
        Replace(typeof(dc.ui.Text).GetMethod("set_text", Inst | BindingFlags.DeclaredOnly), nameof(SetText));
        Replace(typeof(Entity).GetMethod("colorBlink"), nameof(Flash));
        Replace(typeof(Entity).GetMethod("popText"), nameof(Number));
        Replace(typeof(Mob).GetMethod("playDamageSounds"), nameof(Sound));
        Replace(typeof(dc.Fx).GetMethod("bloodHit"), nameof(Blood));
        Replace(typeof(dc.Splatter).GetProperty("Class", Static)!.GetMethod, nameof(SplatterClass));
        Replace(typeof(dc._Splatter).GetProperty("singleHeavy")!.GetMethod, nameof(Heavy));
        Replace(typeof(Entity).GetMethod("getAllAffects"), nameof(AllAffects));
        Replace(typeof(Entity).GetMethod("removeAllAffects"), nameof(RemoveAll));
        Replace(typeof(Entity).GetMethod("resetAllAffectToTime"), nameof(ResetTime));
        foreach (string name in new[] { "ApplySyncedAffectPresence", "InstallControl", "MirrorShield" })
            if (ms.GetMethod(name, Any) is { } sets) patches.Patch(sets, transpiler: new HarmonyMethod(typeof(PetDamageChecks), nameof(RouteSets)));
        Replace(ms.GetMethod("TryWakeMobForForcedSimulation", Any), nameof(Skip));
        if (Mod.GetType(ms.Namespace + ".HostStrikes")?.GetMethod("DamageTypeOf", Any) is { } types) Replace(types, nameof(TypeOfKind));
        if (Mod.GetType(ms.Namespace + ".GuestStrikes")?.GetMethod("Kind", Any) is { } kind) Replace(kind, nameof(ReadKind));
    }
    // MobAttackTarget.applyNetworkingPerk (#21281): every other enemy with affect 87 gets a share of a hit on one of them. The
    // share has tag 20 and is not shared again. The local hero is its source, whoever has the perk.
    static void Network(AttackData a, Mob m)
    {
        if (!AffectsOf(m).Contains(87) || TagsOf(a).Contains(20)) return;
        foreach (var other in current!.Entities.OfType<Mob>().Where(e => !ReferenceEquals(e, m) && AffectsOf(e).Contains(87)).ToArray())
        {
            var share = CreateFromHero(current.Hero, a.finalDmg * .5);
            Tags(share, 20, 14, 7);
            Hit(share, other);
        }
    }
    static bool SetVisible(object __instance, bool __0, ref bool __result) { Fields<bool>.Set(__instance, __0, "visible"); __result = __0; return false; }
    static bool Unsubscribe(MethodBase __originalMethod) { Routes.Remove(__originalMethod.DeclaringType!.Name + "." + __originalMethod.Name.Substring(7)); return false; }
    static void Wire(Type hook, string name)
    {
        Replace(hook.GetEvent(name, Static)!.AddMethod, nameof(Subscribe));
        Replace(hook.GetEvent(name, Static)!.RemoveMethod, nameof(Unsubscribe));
    }

    // ---- an admitted world on both seats ----
    static object Nested(string name, params object[] args) => Activator.CreateInstance(typeof(CoopSyncFixes).GetNestedType(name, Any)!, Inst | BindingFlags.CreateInstance, null, args, null)!;
    static object Row(string table, NetNode net)
    {
        var rows = FieldOf(typeof(CoopSyncFixes), table).GetValue(null)!;
        return Invoke(rows.GetType().GetMethod("GetOrCreateValue")!, rows, net)!;
    }
    static void Put(object target, string name, object? value) => FieldOf(target.GetType(), name).SetValue(target, value);
    static void Admit(Peer peer, ulong index)
    {
        int generation = Generation;
        var state = Row("WireStates", peer.Net);
        var authority = Nested("WireAuthority");
        Put(authority, "RunNonce", new string('a', 32)); Put(authority, "Generation", generation); Put(authority, "Epoch", (long)index);
        Put(authority, "Floor", 1); Put(authority, "Level", "PrisonCourtyard"); Put(authority, "Seed", 123.0);
        if (peer.Host) { Put(state, "Host", authority); return; }
        var live = Nested("WireTicket", new string('a', 32), (long)index, generation, 1, new string('b', 32));
        Put(live, "Index", index); Put(live, "Transfer", (long)index);
        Put(state, "Expected", authority); Put(state, "ClientTicket", live); Put(state, "ClientOpen", true);
        Put(Row("ClientConnections", peer.Net), "Nonce", new string('b', 32));
        ticket = index;
    }
    static void Close() => Put(Row("WireStates", guest), "ClientOpen", false);
    static int Generation => (int)FieldOf(ms, "s_levelIdentityToken").GetValue(null)!;

    // A second enemy on both seats, two cells further.
    static (Mob Host, Mob Guest) twins;
    static void Begin(Type? type = null, bool elite = false, int hp = 100, bool twin = false)
    {
        cues.Clear(); effects.Clear(); numbers.Clear(); numberOf.Clear(); results.Clear();
        insideBefore = insideDamage = afterApply = preventDeath = shatter = null;
        popup = skipsOnDamage = noNumbers = false; shield = 0; infection = 1; replayed = null;
        foreach (var name in new[] { "Hook_Mob.contactAttack", "Hook_Mob.onTouch", "Hook_Mob.destroy", "Hook_Hero.canBeHitBy", "Hook_Hero.onDamage",
            "Hook_Level.onDispose", "Hook_Boot.update" }) Routes.Remove(name); // the registry statics change with the peer
        IEnumerable<object> Twin(Peer peer)
        {
            if (!twin) return Array.Empty<object>();
            var m = NewMob(typeof(dc.en.mob.Archer), peer, peer.TeamMob, EnemyCx + 2);
            m.dir = -1; m._targetable = true;
            if (!peer.Host) { m.spr = Blank<HSprite>(); Fields<bool>.Set(m.spr, true, "visible"); }
            return new object[] { m };
        }
        world = NewWorld(Twin, Twin);
        twins = (world.Host.Entities.OfType<Mob>().Last(), world.Client.Entities.OfType<Mob>().Last());
        Mob Seat(Peer peer, Mob start)
        {
            Use(peer);
            var m = start;
            if (type != null)
            {
                m = NewMob(type, peer, peer.TeamMob);
                if (!peer.Host) ((IDictionary)FieldOf(ms, "s_birthById").GetValue(null)!).Remove(world.NetId);
                Ms("TryRebindTrackedMobSyncIdLocked", m, world.NetId);
            }
            m.elite = elite; m.life = m.maxLife = hp; m.dir = -1; m._targetable = true;
            if (!peer.Host) { m.spr = Blank<HSprite>(); Fields<bool>.Set(m.spr, true, "visible"); }
            peer.Level.fx = Blank<dc.Fx>();
            return m;
        }
        mobs = (Seat(world.Host, world.HostEnemy), Seat(world.Client, world.Replica));
        side = world.Client; mob = replica;
        Use(world.Host); Admit(world.Host, 1);
        Use(world.Client); Admit(world.Client, 1);
        ms.GetField("ClientHitWireAdmission", Any)!.SetValue(null, typeof(CoopSyncFixes).GetMethod("ClientHitMaySend", Any)!.CreateDelegate(typeof(Func<NetNode, bool>)));
        ms.GetField("ClientWireIndex", Any)?.SetValue(null, typeof(CoopSyncFixes).GetMethod("ClientWireIndex", Any)!.CreateDelegate(typeof(Func<NetNode, ulong>)));
        FieldOf(ms, "s_hooksInstalled").SetValue(null, true);
        Rtt(null);
        // The first DRAW, and the typed baseline behind it.
        Ms("QueueInitialMobSync", replica);
        if (twin) Ms("QueueInitialMobSync", twins.Guest);
        Ms("FlushClientDirtyMobQueue", guest);
        Carry(world.Client, world.Host);
        Ms("ConsumeIncomingMobDraws", server);
        Ms("QueueInitialMobSync", enemy);
        if (twin) Ms("QueueInitialMobSync", twins.Host);
        Ms("FlushHostDirtyMobQueue", server);
        Carry(world.Host, world.Client);
        GuestFrame();
        world.Client.Delivered = world.Client.Sent.Count;
        Flush();
        Counters();
    }
    static void Rtt(int? sample)
    {
        Func<NetNode, double?>? read = sample is { } value ? _ => value : null;
        (Mod.GetType(ms.Namespace + ".GuestStrikes")?.GetField("RttMilliseconds", Any) ??
            ms.GetNestedType("KillPending", Any)!.GetField("RttMilliseconds", Any))!.SetValue(null, read);
    }

    // ---- frames and the link ----
    static readonly MethodInfo Traffic = typeof(NetNode).GetMethod("ApplyMobTraffic", Inst)!;
    static readonly bool outside = Environment.GetEnvironmentVariable("TC_RX_DECODE_OUTSIDE_LOCK") == "1";
    // The epoch gate checks a combat line in one of two places and hands its rows on with the index of its ticket.
    static void Combat(Peer to, string line)
    {
        int? sender = to.Host ? 2 : null;
        var live = Nested("WireTicket", new string('a', 32), (long)ticket, Generation, 1, new string('b', 32));
        Put(live, "Index", ticket);
        var scope = Nested("WireReceiveScope");
        bool fits;
        if (outside)
        {
            var type = typeof(CoopSyncFixes).GetNestedType("WireDecoded", Any)!;
            var decoded = Activator.CreateInstance(type)!;
            Put(decoded, "Inner", line); Put(decoded, "Ticket", live);
            Invoke(type.GetMethod("Decode", Inst)!, decoded, sender, to.Host, null);
            int kind = (int)Invoke(type.GetMethod("HandOff", Inst)!, decoded, scope, null)!;
            fits = kind != 0 && (bool)Invoke(type.GetMethod("Fits", Static)!, null, kind, line, live, scope)!;
        }
        else fits = (bool)Invoke(typeof(CoopSyncFixes).GetMethod("ValidateWirePayload", Any)!, null, line, live, sender, to.Host, scope)!;
        if (!fits) throw new InvalidOperationException("refused " + line);
        var payload = FieldOf(scope.GetType(), "Payload").GetValue(scope)!;
        Put(payload, "Wire", ticket);
        if (!(bool)Invoke(Traffic, to.Net, line, sender, to.Host, null, payload)!) throw new InvalidOperationException(line);
    }
    delegate bool CombatParser(ReadOnlySpan<char> payload, bool host, int seat, out List<NetNode.MobHit>? hits, out List<NetNode.MobAttack>? attacks);
    static List<NetNode.MobHit> ReadVerdicts(string line)
    {
        typeof(NetNode).GetMethod("TryParseCombatEvents", Any)!.CreateDelegate<CombatParser>()(line.AsSpan("MOBEVENT|".Length), false, 1, out var hits, out _);
        return hits!;
    }
    static string[] Carry(Peer from, Peer to, Func<string, bool>? keep = null)
    {
        var lines = from.Sent.Skip(from.Delivered).Select(l => l.Trim()).ToArray();
        from.Delivered = from.Sent.Count;
        Use(to);
        foreach (var line in lines.Where(l => keep == null || keep(l)))
            if (line.StartsWith("MOBEVENT|", StringComparison.Ordinal)) Combat(to, line);
            else if (!(bool)Invoke(typeof(NetNode).GetMethod("TryHandleFastPathLine", Inst)!, to.Net, line, to.Host ? 2 : null)!)
                Invoke(typeof(NetNode).GetMethod("HandleLine", Inst)!, to.Net, line, to.Host ? 2 : null, null);
        return lines;
    }
    static void GuestFrame()
    {
        Use(world.Client);
        Ms("RunClientIncomingFrameConsume", guest);
        Ms("FlushClientDirtyMobQueue", guest);
        // The fixed step writes the HP again on every tick.
        if (!replica.onDieDone && NetIdOf(replica) > 0) Fixed();
    }
    static void Fixed()
    {
        bool was = replica.isOnScreen;
        replica.isOnScreen = false; replica.isOutOfGame = true; // no movement, no renderer
        try { Ms("ApplyInterpolatedState", replica); }
        finally { replica.isOnScreen = was; replica.isOutOfGame = false; }
    }
    static void HostFrame()
    {
        Use(world.Host);
        Ms("RunHostIncomingFrameConsume", server);
        Ms("FlushHostDirtyMobQueue", server);
    }
    static void ToHost(Func<string, bool>? keep = null) { Use(world.Client); FlushStrikes(world.Client); toHost = Plain(Carry(world.Client, world.Host, keep)); }
    static void ToGuest(Func<string, bool>? keep = null)
    {
        FlushStrikes(world.Host);
        raw = Carry(world.Host, world.Client, keep).ToList();
        toGuest = Plain(raw);
    }
    // The guest's prediction and its clock belong to the guest's statics.
    static string Left() { Use(world.Client); return Open(); }
    static void SweepAt(long now) { Use(world.Client); Ms("SweepClientStrikes", now); }
    // One round trip: strikes out, the host's frame, verdicts and keyframe back.
    static void Round() { ToHost(); HostFrame(); ToGuest(); GuestFrame(); }
    static bool Sent(params string[] rows) => toHost.SequenceEqual(rows);
    static bool Answered(params string[] rows) => toGuest.SequenceEqual(rows);
    static int[] Seqs(IEnumerable<string> lines) => Records(lines).Select(r => r.Split('|')).Where(f => f[0] == "hit2").Select(f => int.Parse(f[1])).ToArray();

    static AttackData Swing(double damage, Action<AttackData>? shape = null, Entity? source = null)
    {
        var attack = CreateFromHero(source ?? world.Client.Hero, damage);
        shape?.Invoke(attack);
        return attack;
    }
    static AttackData Strike(double damage, Action<AttackData>? shape = null)
    {
        var attack = Swing(damage, shape);
        Use(world.Client);
        Hit(attack, replica);
        return attack;
    }
    static AttackData HostStrike(double damage, Action<AttackData>? shape = null)
    {
        var attack = Swing(damage, shape, world.Host.Hero);
        Use(world.Host);
        Hit(attack, enemy);
        return attack;
    }
    static void Tags(AttackData a, params int[] tags) { foreach (int tag in tags) TagsOf(a).Add(tag); }
    // AttackUtils.createFromDot (#6975).
    static void Dot(AttackData a, int kind) { Tags(a, 5, 7, 8, 9, 12, 29); a.breachBonus = -1; a.dmgType = kinds[kind]; }

    // Entity.popDamage inside the native onDamage. The number is a new object of its own (#818, #6849).
    static void PopNumber(Mob m, AttackData a)
    {
        if (noNumbers || !ReferenceEquals(current, world.Client)) return;
        if (Route<dc.ui.Hook__PopDamage.hook_create>("Hook__PopDamage.create") is not { } route) return;
        route((_, attack, _, _, _) =>
        {
            var pop = Blank<PopDamage>();
            pop.text = Blank<dc.ui.Text>();
            numberOf[pop.text] = numbers.Count;
            numbers.Add((attack.finalDmg, attack.finalDmg.ToString()));
            return pop;
        }, m, a, 0, Ref<bool>.Null, null!);
    }
    static string Numbers => string.Join(",", numbers.TakeLast(9).Select(n => n.Shown.ToString() == n.Now ? n.Now : n.Shown + "=" + n.Now));

    static readonly List<string> cues = new();
    static Dictionary<string, string> Counters()
    {
        var lines = new List<string>();
        PerfCounters.TryFlush(lines.Add, "Client", flush += 10 * Stopwatch.Frequency);
        return lines.Where(l => l.Contains(" g=COMBAT ") || l.Contains(" g=MOB_KILL ")).SelectMany(l => Regex.Matches(l, @"(\w+)=([\d.]+)"))
            .GroupBy(m => m.Groups[1].Value).ToDictionary(g => g.Key, g => g.Last().Groups[2].Value);
    }
    static string Count(Dictionary<string, string> counters, string names) =>
        string.Join(" ", names.Split(' ').Select(n => n + "=" + (counters.TryGetValue(n, out var v) ? v : "0")));

    static string Now => $"host={enemy.life} guest={replica.life} out=[{string.Join(",", toHost ?? Array.Empty<string>())}] back=[{string.Join(",", toGuest ?? Array.Empty<string>())}] numbers=[{Numbers}]";
    static void Case(string name, Action body)
    {
        try { body(); }
        catch (Exception error)
        {
            if (error is TargetInvocationException { InnerException: { } inner }) error = inner;
            var at = (error.StackTrace ?? "").Split('\n').Select(l => Regex.Replace(l.Trim(), @"\(.*", "")).Where(l => l.StartsWith("at ", StringComparison.Ordinal));
            Check(false, name, error.GetType().Name + ": " + error.Message.Split('\n')[0].Trim() + " " + string.Join(" < ", at.Take(5)));
        }
    }
    static void Expect(string name, bool ok, string detail = "") => Check(ok, name, detail + (detail == "" ? "" : " ") + Now);
    static bool Bar(int host, int guest) => enemy.life == host && replica.life == guest;
    static readonly bool mask = Environment.GetEnvironmentVariable("TC_MOB_KILL_PENDING") != "0";
    static bool Masked => !mask || !replica._targetable;

    // ================= damage =================
    static void Damage()
    {
        Case("NativeOrder", () =>
        {
            Begin();
            Strike(20);
            string open = Left();
            Round();
            Expect("NativeOrder", Bar(80, 80) && open == "20/1" && Left() == "0/0" && Sent("20") && Answered("2:20>80") && replays.Count == 1 && Numbers == "20", "open=" + open);
        });
        void Formula(string what, double damage, int sent, int taken, Action<AttackData>? shape = null, Action? setup = null, string? number = null) => Case("DamageFormula", () =>
        {
            Begin();
            setup?.Invoke();
            Strike(damage, shape);
            insideBefore = null;
            Round();
            Expect("DamageFormula", Sent(sent.ToString()) && Answered($"2:{taken}>{100 - taken}") && Bar(100 - taken, 100 - taken) && Numbers == (number ?? taken.ToString()), what);
        });
        Formula("the guest's enemy takes half", 20, 20, 20, setup: () => Fields<object>.Set(replica, .5, "share"), number: "10=20");
        Formula("0.7 of 20 is 14, and 14 / 0.7 is 20 again", 20, 20, 20, setup: () => Fields<object>.Set(replica, .7, "share"), number: "14=20");
        Formula("a share of 0 leaves the flat bonus", 20, 5, 5, a => a.dmgScaledAdd = 5, () => Fields<object>.Set(replica, 0.0, "share"), "5");
        Formula("cap and negation of the guest's enemy", 20, 20, 20, setup: () => { Fields<object>.Set(replica, 10.0, "cap"); Fields<object>.Set(replica, 3, "negation"); }, number: "7=20");
        Formula("the host's enemy takes half", 20, 20, 10, setup: () => Fields<object>.Set(enemy, .5, "share"), number: "20=10");
        Formula("item level 3", 20, 26, 26, a => a.sourceTier = 3);
        Formula("flat bonus", 20, 27, 27, a => a.dmgScaledAdd = 7);
        Formula("bonus factor, printed with a plus", 20, 30, 30, a => a.dmgBonusMul = 1.5);
        Formula("a final damage that something raised later", 20, 50, 50, a => insideBefore = _ => { insideBefore = null; a.finalDmg = 50; }, number: "50");
        Formula("an infection of the host's run", 20, 20, 20, setup: () => infection = 1.8);
        // XFIX4. Offline the number stays in front of the cap, and so does it on both seats.
        void SoftCap(double guest, double host) { Fields<object>.Set(replica, guest, "softcap"); Fields<object>.Set(enemy, host, "softcap"); Counters(); }
        Formula("the soft cap of a boss, the number stays", 20, 20, 19, setup: () => SoftCap(.95, .95), number: "20");
        Case("SoftCap", () => { var counted = Counters(); Expect("SoftCap", Count(counted, "hits mismatch") == "hits=1 mismatch=0", Count(counted, "hits mismatch")); });
        Formula("the host's enemy takes less than the guest's", 20, 20, 15, setup: () => SoftCap(.95, .75), number: "20=15");
        Case("SoftCap", () => { var counted = Counters(); Expect("SoftCap", Count(counted, "hits mismatch") == "hits=1 mismatch=1", Count(counted, "hits mismatch")); });

        Case("Tags", () =>
        {
            Begin();
            Strike(20, a => { Tags(a, 2, 3, 4, 5, 6, 7, 8, 9, 12, 13, 14, 18, 29); a.breachBonus = 1.25; a.dmgType = kinds[5]; });
            Round();
            var tags = TagsOf(replayed!).OrderBy(t => t).ToArray();
            Expect("Tags", tags.SequenceEqual(new[] { 3, 4, 5, 7, 8, 9, 12, 13, 14, 29 }) && replayed!.breachBonus == 1.25 && KindOf(replayed) == 5 && replayed.carrier == null,
                $"tags={string.Join(",", tags)} breach={replayed!.breachBonus} kind={KindOf(replayed)}");
            Begin();
            Strike(20, a => a.affixes = Blank<dc.hl.types.ArrayObj>());
            Round();
            Expect("Tags", TagsOf(replayed!).SetEquals(new[] { 8 }), "IgnoreGlobalShield travels as tag 8, tags=" + string.Join(",", TagsOf(replayed!)));
        });
        Case("NoForcedCritical", () =>
        {
            Begin();
            Strike(20, a => Tags(a, 2));
            results.Clear();
            Round();
            Expect("NoForcedCritical", Sent("40") && Bar(60, 60) && results.SequenceEqual(new[] { "normal" }) && Numbers == "40", "host result " + string.Join(",", results));
        });
        // Water and oil lie under the enemy on both seats. The guest's number already contains what they add.
        foreach (var (name, affect, kind, sent, result) in new[] { ("WetElectric", 137, 6, 400, "critical"), ("OiledFire", 94, 5, 224, "normal") })
            foreach (bool both in new[] { true, false })
                Case(name, () =>
                {
                    Begin(hp: 1000);
                    AffectsOf(enemy).Add(affect);
                    if (both) AffectsOf(replica).Add(affect);
                    results.Clear();
                    Strike(200, a => a.dmgType = kinds[kind]);
                    int damage = both ? sent : 200;
                    bool asked = results.SequenceEqual(new[] { both ? result : "normal" });
                    results.Clear();
                    Round();
                    Expect(name, asked && Sent(damage.ToString()) && Answered($"2:{damage}>{1000 - damage}") && Bar(1000 - damage, 1000 - damage) && Numbers == damage.ToString() &&
                        KindOf(replayed!) == kind && results.SequenceEqual(new[] { "normal" }), $"the guest's enemy too={both}, host result {string.Join(",", results)}");
                });
        Case("Networking", () =>
        {
            // The host's perk has marked both enemies, and the next keyframe has marked their replicas.
            Begin(twin: true);
            foreach (var m in new[] { enemy, replica, twins.Host, twins.Guest }) AffectsOf(m).Add(87);
            Strike(20);
            Round();
            Expect("Networking", Sent("20", "10") && Answered("2:20>80", "2:10>90") && Bar(80, 80) && twins.Host.life == 90 && twins.Guest.life == 90 && Left() == "0/0",
                $"a shared hit counts once, second enemy host={twins.Host.life} guest={twins.Guest.life}");
            HostStrike(20); HostFrame(); ToGuest(); GuestFrame();
            Expect("Networking", Answered("10>80", "20>60") || Answered("20>60", "10>80"), "the host's own hit is still shared by the host");
            Expect("Networking", Bar(60, 60) && twins.Host.life == 80 && twins.Guest.life == 80, $"second enemy host={twins.Host.life} guest={twins.Guest.life}");
        });
        Case("DotTick", () =>
        {
            Begin();
            Strike(4, a => Dot(a, 3));
            ToHost();
            string line = Records(world.Client.Sent).Last();
            HostFrame(); ToGuest(); GuestFrame();
            // Mob.onDamage (#1072) takes the hit animation, the squash, the blood and the stagger from these alone.
            Expect("DotTick", line == "hit2|1|4|536884128|3|-1000|-|0|0|0|0|0|0" && KindOf(replayed!) == 3 && replayed!.breachBonus == -1 &&
                TagsOf(replayed).SetEquals(new[] { 5, 7, 8, 9, 12, 13, 29 }) && Bar(96, 96), line);
        });
        Case("KeepsIce", () =>
        {
            foreach (bool keeps in new[] { true, false })
            {
                Begin();
                AffectsOf(enemy).Add(23); AffectsOf(replica).Add(23);
                Strike(20, a => { if (keeps) Tags(a, 13); });
                Round();
                Expect("KeepsIce", AffectsOf(enemy).Contains(23) == keeps && AffectsOf(replica).Contains(23) == keeps && Bar(80, 80),
                    $"a strike that keeps={keeps} the ice, host frozen={AffectsOf(enemy).Contains(23)}");
            }
        });

        // The enemy looks left. The guest's hero stands on its left and the avatar on the host on its right, or the other way round.
        void Guard(string name, string what, int[] affects, bool heroInFront, string[] sent, string[] back, Action<AttackData>? shape = null, Func<Entity>? carrier = null) => Case(name, () =>
        {
            Begin();
            foreach (int affect in affects) { AffectsOf(enemy).Add(affect); AffectsOf(replica).Add(affect); }
            world.Client.Hero.cx = heroInFront ? 2 : 20;
            world.Host.Partner.cx = heroInFront ? 20 : 2;
            Strike(20, a => { shape?.Invoke(a); if (carrier != null) a.carrier = carrier(); });
            Round();
            Expect(name, Sent(sent) && Answered(back) && enemy.life == replica.life, what);
        });
        Bullet Arrow(double dx, double dy = 0) { var b = Blank<Bullet>(); b.cx = 9; b.dx = dx; b.dy = dy; return b; }
        Guard("ArrowVsMeleeGuard", "a melee guard does not stop an arrow", new[] { 100 }, true, new[] { "20" }, new[] { "2:20>80" }, a => Tags(a, 14), () => Arrow(1));
        Guard("ArrowVsProjectileGuard", "a projectile guard halves an arrow from the front on both seats", new[] { 99 }, true, new[] { "20" }, new[] { "2:10>90" }, null, () => Arrow(1));
        Guard("ArrowVsProjectileGuard", "and does nothing to one from behind", new[] { 99 }, false, new[] { "20" }, new[] { "2:20>80" }, null, () => Arrow(-1));
        // A flight steeper than 72 degrees faces nobody, from whichever side it comes.
        foreach (int affect in new[] { 96, 99 })
            foreach (bool front in new[] { true, false })
                Guard("SteepArrow", $"an arrow that falls on a guard {affect}, hero in front={front}", new[] { affect }, front, new[] { "20" }, new[] { "2:20>80" }, null, () => Arrow(front ? .3 : -.3, 1));
        Guard("SteepArrow", "65 degrees is still from the front", new[] { 99 }, true, new[] { "20" }, new[] { "2:10>90" }, null, () => Arrow(.45, 1));
        // Marks, torn arrows and Retaliation strike without a source. The game never lets a guard stop them.
        foreach (int affect in new[] { 96, 98, 100 })
            foreach (bool front in new[] { true, false })
                Case("NoSourceVsGuard", () =>
                {
                    Begin();
                    AffectsOf(enemy).Add(affect); AffectsOf(replica).Add(affect);
                    world.Client.Hero.cx = 20; world.Host.Partner.cx = front ? 2 : 20;
                    Use(world.Client);
                    HitHero(world.Client.Hero, () => Hit(CreateFromHero(null!, 20), replica));
                    Round();
                    bool alone = Sent("20") && Answered("2:20>80") && Bar(80, 80);
                    afterApply = m => { afterApply = null; Hit(CreateFromHero(null!, 7), m); };
                    Strike(20);
                    Round();
                    Expect("NoSourceVsGuard", alone && Sent("20", "7") && Answered("2:20>60", "2:7>53") && Bar(53, 53), $"guard {affect}, avatar in front={front}, retaliation={alone}");
                });
        Guard("MeleeVsGuard", "a front strike is blocked on the guest and never sent", new[] { 100 }, true, Array.Empty<string>(), Array.Empty<string>());
        Guard("MeleeVsGuard", "a strike from behind counts, wherever the avatar stands", new[] { 100 }, false, new[] { "20" }, new[] { "2:20>80" });
        Guard("UnblockableVsGuard", "tag 7 ignores the guard", new[] { 100 }, true, new[] { "20" }, new[] { "2:20>80" }, a => Tags(a, 7));
        Guard("TrapBehindShield", "a trap behind the enemy counts while its owner stands in front", new[] { 100 }, true, new[] { "20" }, new[] { "2:20>80" },
            a => a.source = Device<dc.en.active.GroundSaw>(world.Client.Hero, s => { s.item = Blank<InventItem>(); s.cx = 12; }));
        // The LightningAoe affix names the burning enemy as the source. The game compares two equal places then: the right side.
        Case("StrikeFromTheEnemyItself", () =>
        {
            Begin();
            var side = typeof(NetNode).Assembly.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.GuestStrikes", true)!.GetMethod("Side", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var tick = Blank<AttackData>(); tick.source = replica;
            int wrong = 0;
            for (int cell = 1; cell < 60; cell++)
                for (int part = 0; part < 24; part++)
                {
                    replica.cx = cell; replica.xr = part / 24.0;
                    if ((sbyte)side.Invoke(null, new object[] { replica, tick })! != 1) wrong++;
                }
            Expect("StrikeFromTheEnemyItself", wrong == 0, $"wrong sides={wrong} of 1416");
        });
        Guard("GlobalShield", "tag 8 ignores the global shield", new[] { 28 }, true, new[] { "20" }, new[] { "2:20>80" }, a => Tags(a, 8));
    }

    // ================= order on the wire =================
    static void Wire()
    {
        Case("SeqPerTicket", () =>
        {
            Begin();
            Strike(1); Strike(2); ToHost();
            var first = Seqs(world.Client.Sent);
            HostFrame(); ToGuest(); GuestFrame();
            int from = world.Client.Sent.Count;
            Use(world.Client); Admit(world.Client, 2);
            Strike(4); ToHost();
            var second = Seqs(world.Client.Sent.Skip(from));
            HostFrame(); ToGuest(); GuestFrame();
            Expect("SeqPerTicket", first.SequenceEqual(new[] { 1, 2 }) && second.SequenceEqual(new[] { 1 }) && Bar(93, 93), $"first={string.Join(",", first)} second={string.Join(",", second)}");
        });
        Case("SeqSurvivesQueueClear", () =>
        {
            Begin();
            Strike(1); Round();
            Use(world.Client); guest.ClearMobSyncQueues();
            Strike(2); Strike(4); ToHost();
            var seqs = Seqs(world.Client.Sent);
            HostFrame(); ToGuest(); GuestFrame();
            Expect("SeqSurvivesQueueClear", seqs.SequenceEqual(new[] { 1, 2, 3 }) && Bar(93, 93) && Left() == "0/0", "seqs=" + string.Join(",", seqs));
        });
        Case("Gap", () =>
        {
            Begin();
            Strike(1); ToHost(_ => false);
            Strike(2); Round();
            var c = Counters();
            Expect("Gap", Bar(98, 98) && Left() == "0/0" && Count(c, "strikes hits lost seqGap seqDup") == "strikes=2 hits=1 lost=1 seqGap=1 seqDup=0", Count(c, "strikes hits lost seqGap seqDup"));
        });
        Case("Duplicate", () =>
        {
            Begin();
            Strike(5); ToHost();
            Combat(world.Host, world.Client.Sent.Last(l => l.StartsWith("MOBEVENT|")).Trim());
            HostFrame(); ToGuest(); GuestFrame();
            Expect("Duplicate", Bar(95, 95) && Answered("2:5>95") && Count(Counters(), "seqDup") == "seqDup=1");
        });
        Case("CumulativeClose", () =>
        {
            Begin();
            Strike(1); ToHost(_ => false);
            Strike(2); ToHost(_ => false);
            string open = Left();
            Strike(4); Round();
            Expect("CumulativeClose", open == "3/2" && Left() == "0/0" && Bar(96, 96) && Count(Counters(), "lost hits") == "lost=2 hits=1", "open before=" + open);
        });
        Case("Refused", () =>
        {
            Begin();
            AffectsOf(enemy).Add(28);
            Strike(20);
            int predicted = replica.life;
            Round();
            Expect("Refused", predicted == 80 && Bar(100, 100) && Answered("2:none") && Numbers == "20=0" && Count(Counters(), "none hits") == "none=1 hits=0");
        });
        Case("Quiesced", () =>
        {
            Begin();
            Strike(20); ToHost();
            Use(world.Host);
            FieldOf(ms, "s_syncQuiescedUntilTicks").SetValue(null, Stopwatch.GetTimestamp() + 60 * Stopwatch.Frequency);
            Ms("ConsumeIncomingMobHits", server);
            FieldOf(ms, "s_syncQuiescedUntilTicks").SetValue(null, 0L);
            ToGuest(); GuestFrame();
            Expect("Quiesced", Bar(100, 100) && Answered("2:none") && replays.Count == 0);
            Begin();
            Strike(20); ToHost(); HostFrame(); ToGuest();
            Use(world.Client);
            FieldOf(ms, "s_syncQuiescedUntilTicks").SetValue(null, Stopwatch.GetTimestamp() + 60 * Stopwatch.Frequency);
            Ms("RunClientIncomingFrameConsume", guest);
            FieldOf(ms, "s_syncQuiescedUntilTicks").SetValue(null, 0L);
            Expect("Quiesced", Left() == "0/0", "the guest settles while it is quiesced, open=" + Left());
        });
        foreach (var (name, type, elite) in new (string, Type?, bool)[] { ("HostPopup", null, false), ("HostPopupElite", null, true), ("HostPopupBoss", typeof(dc.en.mob.boss.Behemoth), false) })
            Case(name, () =>
            {
                Begin(type, elite);
                popup = true;
                Strike(20);
                Round();
                HostStrike(7); // the popup still protects the host's own fight
                Expect(name, type == null ? Bar(80, 80) && Answered("2:20>80") : Bar(100, 100) && Answered("2:none"));
            });
        Case("BossGuard", () =>
        {
            Begin(typeof(dc.en.mob.boss.Behemoth), hp: 1000);
            Strike(20); Strike(30);
            insideDamage = m => { if (ReferenceEquals(m, enemy)) typeof(Mob).GetProperty("queuedSkill")!.SetValue(m, Blank(typeof(Mob).GetProperty("queuedSkill")!.PropertyType)); }; // the first strike starts a phase
            Round();
            insideDamage = null;
            Expect("BossGuard", Answered("2:20>980", "2:none") && Bar(980, 980));
        });
        Case("Tombstone", () =>
        {
            Begin();
            Use(world.Host);
            // Another living enemy of the same kind stands where the dead one stood.
            var twin = NewMob(typeof(dc.en.mob.Zombie), world.Host, world.Host.TeamMob);
            AddEntity(world.Host, twin);
            Ms("AddTrackedMobLocked", twin);
            Ms("TryRebindTrackedMobSyncIdLocked", twin, world.NetId + 40);
            HostStrike(150);
            Strike(20); ToHost(); HostFrame();
            Expect("Tombstone", twin.life == 100, "twin=" + twin.life);
            ToGuest(); GuestFrame();
            Expect("Tombstone", Answered("100>0", "2:gone") && nativeDies.Count(m => ReferenceEquals(m, enemy)) == 1 && nativeDies.Count(m => ReferenceEquals(m, replica)) == 1 &&
                Count(Counters(), "gone") == "gone=1");
        });
        Case("StaleType", () =>
        {
            Begin();
            Strike(20); ToHost();
            // The host's enemy has changed its class under the same id.
            Use(world.Host);
            var changed = NewMob(typeof(dc.en.mob.Archer), world.Host, world.Host.TeamMob);
            Ms("TryRebindTrackedMobSyncIdLocked", changed, world.NetId);
            mobs = (changed, replica);
            HostFrame(); ToGuest(); GuestFrame();
            Expect("StaleType", Bar(80, 80) && Answered("2:20>80") && raw.Any(l => l.StartsWith("MOBSTATE", StringComparison.Ordinal)), "typed state follows");
        });
        Case("PositionMismatch", () =>
        {
            Begin();
            Strike(20); ToHost();
            enemy.cx = 90; enemy.cy = 80;
            HostFrame(); ToGuest(); GuestFrame();
            Expect("PositionMismatch", Bar(100, 100) && Answered("2:none") && raw.Any(l => l.StartsWith("MOBSTATE", StringComparison.Ordinal)), "forced state follows");
        });
        Case("NestedShatter", () =>
        {
            // The host hero's Shatter answers the ice that the replayed strike breaks with a strike of his own.
            foreach (var (own, kill) in new[] { (20, false), (20, true), (150, true) })
            {
                Begin();
                AffectsOf(enemy).Add(23);
                Strike(own); ToHost();
                shatter = m => { shatter = null; Hit(CreateFromHero(world.Host.Hero, kill ? 150 : 7), m); };
                HostFrame();
                shatter = null;
                Use(world.Client); Counters();
                ToGuest(); GuestFrame();
                var c = Counters();
                Expect("NestedShatter", kill ? Answered("100>0", "2:gone") && replica.onDieDone && Numbers == own.ToString() && Count(c, "gone none refused") == "gone=1 none=0 refused=0"
                    : Answered("7>93", "2:20>73") && Bar(73, 73), $"own={own} the nested strike kills={kill} {Count(c, "gone none refused")}");
            }
        });
        Case("VerdictBeforeDie", () =>
        {
            Begin();
            Strike(150); Round();
            int verdict = raw.FindIndex(l => l.StartsWith("MOBEVENT|", StringComparison.Ordinal)), die = raw.FindIndex(l => l.StartsWith("MOBDIE|", StringComparison.Ordinal));
            Expect("VerdictBeforeDie", verdict >= 0 && die > verdict && Answered("2:100>0") && nativeDies.Count(m => ReferenceEquals(m, replica)) == 1, $"verdict={verdict} die={die}");
        });
        Case("OverrideWithoutBase", () =>
        {
            foreach (int damage in new[] { 20, 150 })
            {
                Begin();
                skipsOnDamage = true;
                Strike(damage);
                Round();
                int verdict = raw.FindIndex(l => l.StartsWith("MOBEVENT|", StringComparison.Ordinal)), die = raw.FindIndex(l => l.StartsWith("MOBDIE|", StringComparison.Ordinal));
                Expect("OverrideWithoutBase", Sent(damage.ToString()) && Answered(damage == 20 ? "2:20>80" : "2:100>0") && (damage == 20 ? die < 0 && Bar(80, 80) : die > verdict) && Left() == "0/0",
                    $"both seats skip Mob.onDamage, verdict={verdict} die={die}");
            }
        });
    }

    // ================= HP and kills =================
    static void Health()
    {
        Case("Overkill", () =>
        {
            Begin();
            Strike(150);
            bool held = replica.life == 1 && nativeDies.Count == 0 && Masked;
            Round();
            Expect("Overkill", held && Sent("150") && Answered("2:100>0") && replica.onDieDone && nativeDies.Count == 2 && Numbers == "150", "held=" + held);
        });
        Case("Shielded", () =>
        {
            Begin();
            Strike(20); ToHost();
            shield = 15; // affect 125 on the host's enemy
            HostFrame(); ToGuest(); GuestFrame();
            Expect("Shielded", Bar(95, 95) && Answered("2:20>95") && Numbers == "20");
        });
        Case("OrdinaryDeathPrevented", () =>
        {
            Begin();
            Strike(150); ToHost();
            preventDeath = m => { preventDeath = null; m.life = 60; };
            HostFrame(); ToGuest(); GuestFrame();
            Expect("OrdinaryDeathPrevented", Bar(60, 60) && Answered("2:100>60") && replica._targetable && !replica.onDieDone);
        });
        Case("PhaseRefill", () =>
        {
            Begin(typeof(dc.en.mob.boss.Behemoth), hp: 100);
            Strike(150); ToHost();
            preventDeath = m => { preventDeath = null; m.life = 100; };
            HostFrame(); ToGuest(); GuestFrame();
            Expect("PhaseRefill", Bar(100, 100) && Answered("2:100>100"));
        });
        Case("BossLifeOne", () =>
        {
            Begin(typeof(dc.en.mob.boss.Behemoth), hp: 100);
            Strike(150);
            bool kept = replica.life == 100 && Left() == "0/0" && nativeDies.Count == 0 && replica._targetable;
            Round();
            Expect("BossLifeOne", kept && Sent("150") && Answered("2:100>0"), "the boss keeps the host's HP until the host has decided, kept=" + kept);
        });
        Case("CollectorRestore", () =>
        {
            Begin(typeof(dc.en.mob.boss.Collector), hp: 400);
            // His native onDamage refills his life at a threshold. The host decides that.
            insideDamage = m => { insideDamage = null; m.life = 333; };
            Strike(50);
            int shown = replica.life;
            Round();
            Expect("CollectorRestore", shown == 400 && Bar(350, 350) && Answered("2:50>350"), "shown=" + shown);
        });
        Case("BehemothNested", () =>
        {
            Begin(typeof(dc.en.mob.boss.Behemoth), hp: 1000);
            int left = 2;
            insideDamage = m => { if (left-- > 0) Hit(CreateFromHero(world.Client.Hero, 40), m); };
            Strike(100);
            insideDamage = null;
            Round();
            Expect("BehemothNested", Sent("100", "40", "40") && Bar(820, 820) && !effects.Any(e => e.StartsWith("number", StringComparison.Ordinal)),
                "own strikes never show as the partner's, effects=" + string.Join(",", effects));
        });
        Case("TwoAttackers", () =>
        {
            Begin();
            Strike(10);
            HostStrike(20); HostFrame(); ToGuest(); GuestFrame();
            Expect("TwoAttackers", enemy.life == 80 && replica.life == 70, "the partner's 20 and the own 10 that is still under way");
            Round();
            Expect("TwoAttackers", Bar(70, 70) && Left() == "0/0");
        });
        Case("EliteBarMonotone", () =>
        {
            Begin(elite: true);
            var bar = new List<int> { replica.life };
            void Read() => bar.Add(replica.life);
            Strike(10); Read(); ToHost();
            Strike(10); Read(); GuestFrame(); Read();
            HostFrame(); ToGuest(); // the first answer and the state with it
            Strike(10); Read(); GuestFrame(); Read(); Fixed(); Read();
            Round(); Read(); Round(); Read();
            Expect("EliteBarMonotone", bar.SequenceEqual(new[] { 100, 90, 80, 80, 70, 70, 70, 70, 70 }) && Bar(70, 70), "bar=" + string.Join(",", bar));
        });
        Case("EliteKillHoldsOne", () =>
        {
            Begin(elite: true);
            Strike(150);
            Use(world.Host); Ms("QueueInitialMobSync", enemy); Ms("FlushHostDirtyMobQueue", server); ToGuest(); // a state from before the kill
            GuestFrame();
            bool held = replica.life == 1 && replica._targetable && replica.spr.visible && nativeDies.Count == 0;
            Round();
            Expect("EliteKillHoldsOne", held && replica.onDieDone && Answered("2:100>0"), "an elite waits at 1 HP with its body, held=" + held);
        });
        Case("EliteDenied", () =>
        {
            Begin(elite: true);
            AffectsOf(enemy).Add(28); // the elite has just become invulnerable on the host
            Strike(150);
            int held = replica.life;
            Round();
            Expect("EliteDenied", held == 1 && Bar(100, 100) && Answered("2:none") && Numbers == "150=0", "held=" + held);
        });
        Case("OldKeyframeAfterKill", () =>
        {
            Begin();
            Use(world.Host); Ms("QueueInitialMobSync", enemy); Ms("FlushHostDirtyMobQueue", server);
            Strike(150);
            ToGuest(); GuestFrame();
            Expect("OldKeyframeAfterKill", replica.life == 1 && Masked && nativeDies.Count == 0, "a state that does not know the kill changes nothing " + string.Join(" ", Counters()));
        });
        Case("OwnSurvival", () =>
        {
            Begin();
            Use(world.Host); enemy.life = 130; enemy.maxLife = 130; // healed since the last state
            Strike(100);
            bool held = replica.life == 1 && Masked;
            Round();
            Expect("OwnSurvival", held && Bar(30, 30) && replica._targetable && replica.spr.visible, "held=" + held);
        });
        Case("SurvivorWithPoison", () =>
        {
            Begin();
            Use(world.Host); enemy.life = enemy.maxLife = 500;
            Rtt(250);
            Strike(120); ToHost(); HostFrame();
            Strike(5, a => Dot(a, 3)); // the next tick, 200 ms later
            bool held = replica.life == 1 && Masked;
            ToGuest(); GuestFrame();
            Expect("SurvivorWithPoison", held && enemy.life == 380 && replica.life == 375 && replica._targetable, "the first verdict ends the mask, held=" + held);
        });
        Case("LostKill", () =>
        {
            Begin();
            Strike(150); ToHost(_ => false);
            bool held = replica.life == 1 && Masked;
            Strike(5); Round();
            Expect("LostKill", held && Bar(95, 95) && replica._targetable && Answered("2:5>95"), "the next answer proves the loss, held=" + held);
        });
        if (mask)
        {
            Case("MaskHidesBody", () =>
            {
                Begin();
                bool shown = replica.spr.visible;
                Strike(150);
                Strike(5); // a burn tick on the place where it stood
                bool hidden = !replica.spr.visible && !replica._targetable && replica.visible;
                Fields<bool>.Set(replica.spr, true, "visible"); // the native postUpdate of the next frame
                Ms("ApplyClientAnimationStateBeforeUpdate", replica);
                Expect("MaskHidesBody", shown && hidden && !replica.spr.visible && effects.Count(e => e == "burst") == 1 && Numbers == "150",
                    $"hidden={hidden} effects={string.Join(",", effects)}");
                Round();
                Expect("MaskHidesBody", replica.spr.visible && replica.onDieDone && Sent("150", "5") && Answered("2:100>0", "2:gone"), "the native death gets its body back");
            });
            Case("MaskFreezesPose", () =>
            {
                Begin();
                Strike(150);
                replica.dx = 3; replica.dy = -2; replica.bdx = 1; replica.bdy = 1;
                Fixed();
                Expect("MaskFreezesPose", replica.dx == 0 && replica.dy == 0 && replica.bdx == 0 && replica.bdy == 0 && replica.life == 1);
            });
            Case("RollbackShowsBodyAtHostPose", () =>
            {
                Begin();
                Use(world.Host); enemy.life = 130; enemy.maxLife = 130;
                Strike(100);
                Fixed();
                bool stood = replica.cx == EnemyCx;
                enemy.cx = EnemyCx + 4; // the host's enemy walked on meanwhile
                ToHost(); HostFrame(); ToGuest();
                Use(world.Client); Ms("RunClientIncomingFrameConsume", guest);
                Ms("ApplyInterpolatedState", replica);
                Expect("RollbackShowsBodyAtHostPose", stood && replica.spr.visible && replica._targetable && replica.spr.x == (EnemyCx + 4.5) * 24 && Bar(30, 30), $"stood={stood} drawn at x={replica.spr.x}");
            });
            Case("MaskBlocksContact", () =>
            {
                foreach (bool elite in new[] { false, true })
                {
                    Begin(elite: elite);
                    Strike(150);
                    bool touched = false, attacked = false;
                    Route<Hook_Mob.hook_onTouch>("Hook_Mob.onTouch")!((_, _) => touched = true, replica, world.Client.Hero);
                    Route<Hook_Mob.hook_contactAttack>("Hook_Mob.contactAttack")!((_, _) => attacked = true, replica, world.Client.Hero);
                    bool hurt = Route<Hook_Hero.hook_canBeHitBy>("Hook_Hero.canBeHitBy")!((_, _) => true, world.Client.Hero, replica);
                    Expect("MaskBlocksContact", !touched && !attacked && !hurt, $"elite={elite} touch={touched} contact={attacked} hit={hurt}");
                }
            });
        }
        foreach (var (sample, expected) in new (int?, int)[] { (null, 1000), (500, 1500), (4000, 3000), (20, 1000) })
            Case("Timeout", () =>
            {
                Begin();
                Rtt(sample);
                long before = Stopwatch.GetTimestamp();
                Strike(150);
                long after = Stopwatch.GetTimestamp();
                SweepAt(before + (expected - 1L) * Stopwatch.Frequency / 1000);
                Fixed();
                bool held = replica.life == 1 && Masked && Left() == "150/1";
                SweepAt(after + expected * (long)Stopwatch.Frequency / 1000);
                Fixed();
                Expect("Timeout", held && replica.life == 100 && replica._targetable && Left() == "0/0" && Count(Counters(), "strikeExpired") == "strikeExpired=1", $"RTT {sample} gives {expected} ms, held={held}");
            });
        Case("LateVerdict", () =>
        {
            Begin();
            Fields<object>.Set(enemy, .5, "share");
            Strike(20); ToHost();
            SweepAt(Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency);
            Fixed();
            int given = replica.life;
            HostFrame(); ToGuest(); GuestFrame();
            Expect("LateVerdict", given == 100 && Bar(90, 90) && Numbers == "20=10", "the number is still corrected, after the timeout the bar showed " + given);
        });
        Case("Rebind", () =>
        {
            Begin();
            Strike(150);
            Ms("TryRebindTrackedMobSyncIdLocked", replica, world.NetId);
            GuestFrame();
            Expect("Rebind", replica.life == 100 && replica._targetable && replica.spr.visible && Left() == "0/0", "a new binding ends mask and prediction");
            Round();
            Expect("Rebind", Answered("2:100>0") && Left() == "0/0", "its strike still counts on the host");
        });
        Case("RetiredReplica", () =>
        {
            // The game could not destroy the body of a replaced replica. A strike on it goes nowhere.
            Begin();
            var body = NewMob(typeof(dc.en.mob.Zombie), world.Client, world.Client.TeamMob);
            var retired = (IDictionary)FieldOf(ms, "s_failedRetirements").GetValue(null)!;
            foreach (var m in new[] { replica, body }) retired.Add((IntPtr)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(m), m);
            int held = 0;
            try { Hit(Swing(20), replica); Hit(Swing(20), body); held = (int)FieldOf(ms, "s_heldClientHitCount").GetValue(null)!; }
            finally { retired.Clear(); }
            ToHost();
            Expect("RetiredReplica", held == 0 && Sent() && Left() == "0/0", $"held={held}");
        });
        Case("Reconnect", () =>
        {
            Begin();
            Strike(150); ToHost(_ => false);
            Use(world.Client); Admit(world.Client, 2);
            GuestFrame();
            Expect("Reconnect", replica.life == 100 && replica._targetable && Left() == "0/0", "a new ticket cuts everything");
            Strike(20); Round();
            Expect("Reconnect", Bar(80, 80) && Seqs(world.Client.Sent).Last() == 1);
        });
        Case("RingFull", () =>
        {
            Begin(hp: 1000);
            Use(world.Client);
            for (int i = 0; i < 300; i++) { Strike(1); ToHost(_ => false); }
            string open = Left();
            var c = Counters();
            Strike(1); Round();
            Expect("RingFull", open == "256/256" && Count(c, "strikes strikeExpired") == "strikes=300 strikeExpired=44" && Left() == "0/0" && Bar(999, 999), $"open={open} {Count(c, "strikes strikeExpired")}");
        });
        Case("HeldHit", () =>
        {
            Begin();
            Close();
            Strike(150);
            bool held = replica.life == 100 && Left() == "0/0" && replica._targetable && (int)FieldOf(ms, "s_heldClientHitCount").GetValue(null)! == 1;
            Use(world.Client); Admit(world.Client, 1);
            GuestFrame(); Round();
            Expect("HeldHit", held && Sent("150") && Answered("2:100>0") && replica.onDieDone, "a strike during a restart waits, held=" + held);
        });
    }

    // ================= feedback and damage over time =================
    static void Feedback()
    {
        Case("PartnerKillNumber", () =>
        {
            Begin();
            HostStrike(150); HostFrame(); ToGuest(); GuestFrame();
            Expect("PartnerKillNumber", Answered("100>0") && effects.Any(e => e.StartsWith("number 100 ", StringComparison.Ordinal)) && replica.onDieDone, "effects=" + string.Join(",", effects));
        });
        Case("PartnerHitSound", () =>
        {
            Begin();
            replica.dx = .5; replica.dy = -.25;
            HostStrike(20); FlushStrikes(world.Host); // the verdict alone, without the state
            ToGuest();
            Use(world.Client); Ms("RunClientIncomingFrameConsume", guest);
            Expect("PartnerHitSound", effects.SequenceEqual(new[] { "flash", "number 20 #" + effects.First(e => e.StartsWith("number", StringComparison.Ordinal)).Split('#')[1], "sound 20", "blood" }) &&
                replica.dx == .5 && replica.dy == -.25 && AffectsOf(replica).Count == 0 && replica.life == 80 && !nativeHits.Any(h => ReferenceEquals(h.Target, replica)),
                "effects=" + string.Join(",", effects));
        });
        Case("PartnerDotSilent", () =>
        {
            Begin();
            HostStrike(4, a => Dot(a, 3)); HostFrame(); ToGuest(); GuestFrame();
            Expect("PartnerDotSilent", effects.Count == 2 && effects[0] == "flash" && effects[1].StartsWith("number 4 ", StringComparison.Ordinal), "effects=" + string.Join(",", effects));
        });
        Case("PartnerEveryHit", () =>
        {
            // Two hits in one frame are two numbers, as in his game. GuestEnemies has the budget of the screen.
            Begin();
            HostStrike(3); HostStrike(4); HostFrame(); ToGuest(); GuestFrame();
            Expect("PartnerEveryHit", Answered("3>97", "4>93") && Bar(93, 93) && effects.Count(e => e == "flash") == 2 && effects.Count(e => e.StartsWith("sound", StringComparison.Ordinal)) == 2,
                "effects=" + string.Join(",", effects));
        });
        Case("PartnerDuringMask", () =>
        {
            Begin();
            Strike(150);
            HostStrike(20); HostFrame(); ToGuest(); GuestFrame();
            Expect("PartnerDuringMask", replica.life == 1 && Masked && effects.Any(e => e.StartsWith("number 20 ", StringComparison.Ordinal)), "his number shows, the mask stays, effects=" + string.Join(",", effects));
        });
        Case("NumberMissing", () =>
        {
            Begin();
            noNumbers = true;
            Fields<object>.Set(enemy, .5, "share");
            Strike(20); Round();
            Expect("NumberMissing", Bar(90, 90) && Count(Counters(), "mismatch numberSkipped") == "mismatch=1 numberSkipped=1", "a missing text never blocks combat");
        });

        void Keyframe(string payload) { Use(world.Client); Ms("ApplyAuthoritativeAffectState", world.NetId, replica, payload); }
        foreach (var (name, affect) in new[] { ("PoisonSurvivesKeyframe", 88), ("ShockSurvivesKeyframe", 93), ("RootDotSurvivesKeyframe", 130) })
            Case(name, () =>
            {
                Begin();
                GuestSets(affect); GuestSets(12);
                Keyframe("7"); Keyframe("7,12");
                Keyframe("~");
                Expect(name, AffectsOf(replica).SetEquals(new[] { affect }), "own " + affect + " stays, 7 and 12 follow the host, left=" + string.Join(",", AffectsOf(replica)));
            });
        Case("HostPoisonEndsOwnStays", () =>
        {
            Begin();
            GuestSets(90);
            Keyframe("88");
            bool both = AffectsOf(replica).SetEquals(new[] { 88, 90 });
            Keyframe("~");
            Expect("HostPoisonEndsOwnStays", both && AffectsOf(replica).SetEquals(new[] { 90 }), $"both={both} left={string.Join(",", AffectsOf(replica))}");
        });
        Case("OwnPoisonAfterHostPoison", () =>
        {
            Begin();
            Keyframe("88");
            effects.Clear();
            GuestSets(88);
            bool replaced = effects.SequenceEqual(new[] { "remove 88" });
            Keyframe("~");
            Expect("OwnPoisonAfterHostPoison", replaced && AffectsOf(replica).SetEquals(new[] { 88 }), $"the installed entry goes first, then the own one stays, replaced={replaced}");
        });
    }

    // A fight in steady state: strikes are recorded, numbered and written, the answers come in order with one missing, and the
    // fixed step reads the HP. Only the line that goes to the transport and the parsed answers belong to the link.
    delegate long Recorder<T>(Mob owner, int id, int generation, double x, double y, string type, in T terms, int removed, AttackData? attack);
    static Action Recording<T>(MethodInfo record, MethodInfo terms) where T : struct
    {
        var write = record.CreateDelegate<Recorder<T>>();
        T row = terms.CreateDelegate<Func<Mob, AttackData, string?, T>>()(replica, Swing(1), null);
        var (owner, id, generation) = (replica, world.NetId, Generation);
        return () => { for (int i = 0; i < 8; i++) write(owner, id, generation, 252, 168, "Zombie|Zombie", row, 3, null); };
    }
    static void NoAllocations() => Case("NoAllocations", () =>
    {
        const int Warm = 256, Frames = 1024;
        Begin(hp: 1_000_000);
        var strikes = Mod.GetType(ms.Namespace + ".GuestStrikes")!;
        Strike(1); Round();
        var terms = strikes.GetMethod("Terms", Any)!;
        var record = strikes.GetMethods(Any).Single(m => m.Name == "Record" && m.GetParameters().Length == 9);
        var fight = (Action)typeof(PetDamageChecks).GetMethod(nameof(Recording), Static)!.MakeGenericMethod(terms.ReturnType).Invoke(null, new object[] { record, terms })!;
        // The first strike of each frame gets no answer and the last one took less than it showed.
        var answers = Enumerable.Range(0, Warm + Frames).Select(frame => ReadVerdicts("MOBEVENT|" + string.Join(";", Enumerable.Range(2, 7).Select(n =>
            $"{world.NetId},252,168,1,{Generation},Zombie|Zombie\u00A7hitres|2|{1 + frame * 8 + n}|hit|{(n == 8 ? 2 : 1)}|0|999999|1")))).ToArray();
        var life = ms.GetMethod("ClientLifeForWrite", Any)!.CreateDelegate<Func<Mob, int, int>>();
        var settle = strikes.GetMethod("Settle", Any)!.CreateDelegate<Action<NetNode, List<NetNode.MobHit>>>();
        var sweep = strikes.GetMethod("Sweep", Any)!.CreateDelegate<Action<long>>();
        var drain = strikes.GetMethod("Drain", Any)!.CreateDelegate<Action<NetNode>>();
        var batch = FieldOf(typeof(NetNode), "_mobHits").GetValue(guest)!;
        var rows = FieldOf(batch.GetType(), "Count");
        var clear = batch.GetType().GetMethod("Clear", Inst)!.CreateDelegate<Action>(batch);
        long sum = 0;
        int next = 0;
        void Frame()
        {
            fight();
            sum += life(replica, 1000);
            drain(guest);
            clear();
            sweep(Stopwatch.GetTimestamp());
            sum += life(replica, 1000);
            settle(guest, answers[next++]);
            sum += life(replica, 1000);
        }
        Use(world.Client);
        Counters();
        fight(); drain(guest);
        int written = (int)rows.GetValue(batch)!;
        clear();
        settle(guest, answers[next++]);
        for (int i = 1; i < Warm; i++) Frame();
        sum = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Frames; i++) Frame();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        const string names = "strikes hits lost mismatch strikeExpired";
        string count = Count(Counters(), names);
        Expect("NoAllocations", bytes == 0 && written == 8 && sum == Frames * (976L + 976 + 1000) && Left() == "0/0" &&
            count == $"strikes={8 * next} hits={7 * next} lost={next} mismatch={next} strikeExpired=0", $"bytes={bytes} rows per frame={written} sum={sum} {count}");
    });

    public static int HitVerdictTests()
    {
        Install();
        InstallOwnership();
        InstallVerdicts();
        popNumber = PopNumber;
        Damage();
        Wire();
        Health();
        Feedback();
        NoAllocations();
        Console.WriteLine($"HitVerdict mask={(mask ? "on" : "off")} cases={passed + failed} failures={failed}");
        return failed;
    }
}
