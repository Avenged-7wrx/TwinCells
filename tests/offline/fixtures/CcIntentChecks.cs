// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using HarmonyLib;
using HaxeProxy.Runtime;
using dc.en;
using dc.en.active;
using dc.en.gr;
using dc.en.inter;
using dc.en.mob;
using dc.tool;
using dc.tool.atk;
using dc.tool.weap;
using CdInst = dc.tool._Cooldown.CdInst;
using InteractionSync = DeadCellsMultiplayerMod.Interaction.InteractionSync;
using Entity = dc.Entity;
using Hook_Entity = dc.Hook_Entity;
using IntMap = dc.haxe.ds.IntMap;

// The guest's stun, freeze, root and petrify from his item to the host's enemy and back. The two seats, their clocks and the
// delayed link come from HitImpulseChecks. This file adds the time of an affect (#888, #907), the items that set one and the
// attacks of an enemy. Affects count in frames of their own seat, the waiting time of a strike in real milliseconds. The rows
// compile against an older build too.
public static partial class PetDamageChecks
{
    const int Stun = 8, Freeze = 23, Root = 15, Stone = 46;
    static readonly int[] controls = { Stun, Freeze, Root, Stone };

    // ================= native affects =================
    // What is left of an affect, in frames. One that a row has put into AffectsOf by hand has no end.
    static Dictionary<int, double> Timers(Mob m)
    {
        var timers = Fields<Dictionary<int, double>>.Get(m, "timers");
        if (timers == null) Fields<Dictionary<int, double>>.Set(m, timers = new(), "timers");
        return timers;
    }
    static double Left(Mob m, int id) => AffectsOf(m).Contains(id) ? Timers(m).GetValueOrDefault(id, double.PositiveInfinity) : 0;
    // Mob.setElite (#1001) gives an elite 0.15 for all four. A row can make an enemy immune.
    static double ResistOf(Mob m, int id) => Fields<double>.Get(m, "resist" + id) is > 0 and var own ? own : m.elite && controls.Contains(id) ? .15 : 0;
    static bool AffectResist(Mob __instance, int? __0, ref double __result) { __result = ResistOf(__instance, __0 ?? 0); return false; }

    // Entity.setAffectS (#888).
    static void EntitySets(Mob m, int id, double seconds, bool? ignore)
    {
        if (m.life <= 0 || m.destroyed) return;
        double time = 60 * Math.Max(0, seconds) * (1 - (ignore == true ? 0 : ResistOf(m, id)));
        if (!(time > 0)) return;
        // Shock stuns by a call of its own, before it sets its own entry (ops 85 to 161).
        if (id == 93) Affect(m, Stun, 2.5);
        if (AffectsOf(m).Add(id))
        {
            Timers(m)[id] = time;
            Changed(m, id, true);
        }
        else if (Timers(m).TryGetValue(id, out var left) && time >= left) Timers(m)[id] = time;
    }
    // Mob.setAffectS (#1081). Petrify is shortened once more here, in front of the common part.
    static void MobSets(Mob m, int id, double seconds, bool? ignore)
    {
        if (id == Stone && ignore != true) seconds *= petrifies;
        marksHost ??= ms.GetMethod("Hook_Entity_setAffectS_MobSync", Any)!.CreateDelegate<Hook_Entity.hook_setAffectS>(receiver);
        marksHost((e, i, s, _, g) => EntitySets((Mob)e, i, s, g), m, id, seconds, Ref<double>.Null, ignore);
    }
    static Hook_Entity.hook_setAffectS? marksHost;
    static double petrifies = 1;
    // As the VM dispatches it: the class of the enemy first, then the hook of Mob.
    static void Affect(Mob m, int id, double seconds, bool? ignore = null)
    {
        void OfMob(Mob mob, int i, double s, bool? g)
        {
            Hook_Mob.orig_setAffectS body = (self, affect, sec, _, ignored) => MobSets(self, affect, sec, ignored);
            if (Route<Hook_Mob.hook_setAffectS>("Hook_Mob.setAffectS") is { } route) route(body, mob, i, s, Ref<double>.Null, g); else body(mob, i, s, Ref<double>.Null, g);
        }
        if (m is not Imp imp) { OfMob(m, id, seconds, ignore); return; }
        // Imp.setAffectS (#20340) leaves a part of all but petrify, and of the third one within 15 s nothing, whoever calls.
        Hook_Imp.orig_setAffectS shorter = (self, i, s, _, g) => OfMob(self, i, i is 133 or Stun or Root or Freeze ? s * .25 * Tires(self) : s, g);
        if (Route<Hook_Imp.hook_setAffectS>("Hook_Imp.setAffectS") is { } own) own(shorter, imp, id, seconds, Ref<double>.Null, ignore); else shorter(imp, id, seconds, Ref<double>.Null, ignore);
    }
    // Entity.getDiminishingFactor (#811) with 71, 2, 3 and 15 s.
    static double Tires(Mob m)
    {
        var (count, end) = Fields<(int, double)>.Get(m, "tired");
        if (m._level.ftime >= end) count = 0;
        if (++count >= 3) return 0;
        Fields<(int, double)>.Set(m, (count, m._level.ftime + 15 * 60), "tired");
        return 1;
    }
    // Entity.resetAllAffectToTime (#884).
    static void Reset(Mob m, int id, double seconds)
    {
        double time = 60 * Math.Max(0, seconds) * (1 - ResistOf(m, id));
        if (!double.IsNaN(time) && seconds > 0 && AffectsOf(m).Contains(id)) Timers(m)[id] = time;
    }
    // Mob.onAffectChange (#1080): a thawed enemy stumbles and is slow for a while.
    static void Changed(Mob m, int id, bool added)
    {
        Hook_Mob.orig_onAffectChange body = (self, affect, set) =>
        {
            if (set || affect != Freeze || self.life <= 0) return;
            Affect(self, 133, 1.2);
            Affect(self, Stun, .6);
        };
        if (Route<Hook_Mob.hook_onAffectChange>("Hook_Mob.onAffectChange") is { } route) route(body, m, id, added); else body(m, id, added);
    }
    // Entity.removeAllAffects and Entity.removeAffects tell the mod on both seats.
    static void Ended(Mob m, int id)
    {
        Timers(m).Remove(id);
        Ms("Hook_Entity_removeAllAffects_MobSync", (Hook_Entity.orig_removeAllAffects)((e, i) => Changed((Mob)e, i, false)), m, id);
    }
    // Entity.preUpdate (#907): every frame, by the time of that frame.
    static void Age(Peer peer, double time)
    {
        foreach (var m in Seats(peer).ToArray())
            foreach (int id in Timers(m).Keys.ToArray())
            {
                if (!Timers(m).TryGetValue(id, out var left)) continue;
                if (!AffectsOf(m).Contains(id)) { Timers(m).Remove(id); continue; }
                Timers(m)[id] = left - time;
                if (left - time > 0) continue;
                Ms("Hook_Entity_removeAffects_MobSync", (Hook_Entity.orig_removeAffects)((_, _) =>
                {
                    AffectsOf(m).Remove(id); Timers(m).Remove(id);
                    Changed(m, id, false);
                }), m, null);
            }
    }
    // What the mod gives the host's enemy for a strike.
    static readonly List<(int Id, double Seconds, bool? Ignore)> given = new();
    static void HostControls(Mob m, int id, double seconds, Ref<double> value, bool? ignore)
    {
        given.Add((id, seconds, ignore));
        if (refuses.Remove(id)) throw new InvalidOperationException("native");
        Affect(m, id, seconds, ignore);
    }
    static readonly HashSet<int> refuses = new();
    static IEnumerable<CodeInstruction> RouteControls(IEnumerable<CodeInstruction> code)
    {
        foreach (var i in code)
        {
            if (i.operand is MethodInfo { Name: "setAffectS" }) { i.opcode = System.Reflection.Emit.OpCodes.Call; i.operand = typeof(PetDamageChecks).GetMethod(nameof(HostControls), Static); }
            yield return i;
        }
    }

    // What the mod has held back in front of a strike, and nobody has struck. Its own call goes through the hook again.
    static void Woken(Mob m, int id, double seconds, Ref<double> value, bool? ignore)
    {
        if (id is 104 or 105) Throws(m, id, seconds, value.value); else Affect(m, id, seconds, ignore);
    }
    static IEnumerable<CodeInstruction> RouteWoken(IEnumerable<CodeInstruction> code)
    {
        foreach (var i in code)
        {
            if (i.operand is MethodInfo { Name: "setAffectS" }) { i.opcode = System.Reflection.Emit.OpCodes.Call; i.operand = typeof(PetDamageChecks).GetMethod(nameof(Woken), Static); }
            yield return i;
        }
    }

    // ================= items =================
    // BaseShield.onOwnerAttackResultReceived (#4895): the enemy's blow on the hero, the stun and the push (#4897), then the counter
    // attack (#4891). It strikes only an enemy that has struck by itself.
    static void Parry(Peer seat, Mob attacker, double stun = 1.5, double counter = 0, Action<Weapon>? shape = null, Action? blocked = null, Action? countered = null)
    {
        var shield = Blank<dc.tool.weap.sh.BumpShield>();
        shield.owner = seat.Hero; shield.item = Blank<InventItem>();
        shape?.Invoke(shield);
        HitHero(seat.Hero, () =>
        {
            var blow = CreateFromHero(attacker, 5);
            Hook_BaseShield.orig_applyStunAndBumpFromParry body = (_, a) =>
            {
                var m = (Mob)a.source;
                m.dx *= .5; m.dy *= .5;
                Bump(m, .05, 0);
                Affect(m, Stun, stun);
            };
            if (Route<Hook_BaseShield.hook_applyStunAndBumpFromParry>("Hook_BaseShield.applyStunAndBumpFromParry") is { } route) route(body, shield, blow); else body(shield, blow);
            blocked?.Invoke();
            if (counter > 0) Hit(Swing(counter, a => Tags(a, 13), seat.Hero), attacker);
            countered?.Invoke();
        });
    }
    static void Trigger(GrenadeSkill grenade, Action native)
    {
        switch (grenade)
        {
            case Ice ice when Route<Hook_Ice.hook_onTrigger>("Hook_Ice.onTrigger") is { } route: route(_ => native(), ice); break;
            case Stunning stunning when Route<Hook_Stunning.hook_onTrigger>("Hook_Stunning.onTrigger") is { } route: route(_ => native(), stunning); break;
            case RootBomb bomb when Route<Hook_RootBomb.hook_onTrigger>("Hook_RootBomb.onTrigger") is { } route: route(_ => native(), bomb); break;
            default: native(); break;
        }
    }
    static T Own<T>(Peer seat, Entity? parent = null) where T : GrenadeSkill => Device<T>(parent ?? seat.Hero, g => g.item = Blank<InventItem>());

    const int TrapHold = 132120576;
    static Dictionary<int, object> Cells(IntMap map)
    {
        var cells = Fields<Dictionary<int, object>>.Get(map, "cells");
        if (cells == null) Fields<Dictionary<int, object>>.Set(map, cells = new(), "cells");
        return cells;
    }
    static bool MapExists(IntMap __instance, int __0, ref bool __result) { __result = Cells(__instance).ContainsKey(__0); return false; }
    static bool MapGet(IntMap __instance, int __0, ref object __result) { __result = Cells(__instance).GetValueOrDefault(__0)!; return false; }
    static RootTrap Trap(Entity parent, InventItem? item = null)
    {
        var trap = Device<RootTrap>(parent, t => t.item = item ?? Blank<InventItem>());
        trap.cd = Blank<Cooldown>();
        trap.cd.baseFps = 60; trap.cd.fastCheck = Blank<IntMap>();
        return trap;
    }
    // RootTrap.fixedUpdate (#18400). It strikes its victim once for 1, holds it until the cooldown ends and removes itself then.
    // While it holds, the root of 0.4 s is renewed in every step.
    static void TrapStep(RootTrap trap, Mob near, double duration, double damage = 1)
    {
        if (trap.destroyed) return;
        Hook_RootTrap.orig_fixedUpdate body = self =>
        {
            var cells = Cells(self.cd.fastCheck);
            if (cells.TryGetValue(TrapHold, out var cell) && ((CdInst)cell).frames is var left && (((CdInst)cell).frames = left - 2) <= 0) cells.Remove(TrapHold);
            if (self.victim is { } held)
            {
                if (held.life <= 0 || held.destroyed || ResistOf(held, Root) >= 1 || !cells.ContainsKey(TrapHold)) { self.destroyed = true; return; }
            }
            else
            {
                self.victim = near;
                near.dx *= .5; near.dy *= .5;
                var hold = Blank<CdInst>();
                hold.frames = duration * (1 - ResistOf(near, Root)) * 60;
                cells[TrapHold] = hold;
                Hit(CreateFromHero(self, damage), near);
            }
            Affect(self.victim, Root, .4);
            self.victim.bdx *= .4;
        };
        if (Route<Hook_RootTrap.hook_fixedUpdate>("Hook_RootTrap.fixedUpdate") is { } route) route(body, trap); else body(trap);
    }

    // ---- doors ----
    static readonly Dictionary<Peer, InteractionSync> fixtures = new();
    static InteractionSync Fixtures(Peer seat) => fixtures.TryGetValue(seat, out var sync) ? sync : fixtures[seat] = NewSync();
    static InteractionSync NewSync()
    {
        var sync = new InteractionSync(Blank<ModEntry>());
        FieldOf(typeof(InteractionSync), "_log").SetValue(sync, Serilog.Log.Logger);
        return sync;
    }
    static Door NewDoor(Peer seat, int cx)
    {
        var door = Blank<Door>();
        door._level = seat.Level; door.cx = cx; door.cy = EnemyCy; door.xr = .5; door.yr = 1;
        door._closed = true; door.life = 1;
        door.lastHitDir = 1; // the constructor (#6900). Door.onDamage (#6934) writes the direction of the blow.
        return door;
    }
    // Door.onDie (#6938): what stands behind the door, seen from the blow, up to 7 cells away and 2 cells higher or lower.
    static void DoorBreaks(Door door)
    {
        door.broken = true; door._closed = false;
        foreach (var m in Seats(current!).ToArray())
        {
            double dx = X(door) / 24 - X(m) / 24, dy = Y(door) / 24 - Y(m) / 24;
            if ((X(m) < X(door) ? -1 : 1) != door.lastHitDir || dx * dx + dy * dy > 49 || Math.Abs(door.cy - m.cy) > 2) continue;
            Bump(m, door.lastHitDir * .4, 0);
            Affect(m, Stun, 3);
        }
    }
    static bool DoorDies(Door __instance)
    {
        typeof(InteractionSync).GetMethod("Hook_Door_onDie", Any)!.CreateDelegate<Hook_Door.hook_onDie>(Fixtures(current!))(DoorBreaks, __instance);
        return false;
    }
    // Door.fixedUpdate (#6940) strikes the door for a hero who rolls into it.
    static void Smash(Door door, int dir, Hero hero)
    {
        dc.tool.atk.Hook__AttackUtils.orig_hit body = (_, _) => { door.lastHitDir = dir; door.life = 0; door.onDie(); };
        Invoke(HitHook!, null, body, CreateFromHero(hero, 1), door);
    }
    // The partner's line about the door.
    static void ReplayDoor(Peer seat, Door door)
    {
        Use(seat);
        var applying = FieldOf(typeof(InteractionSync), "_applyingRemoteDoorEvents");
        applying.SetValue(Fixtures(seat), true);
        try { Invoke(typeof(InteractionSync).GetMethod("ApplyDoorDie", Any)!, Fixtures(seat), door); }
        finally { applying.SetValue(Fixtures(seat), false); }
    }

    // ================= the enemy's attacks =================
    static readonly List<string> played = new();
    static bool copies;
    static void Fences(ref IReadOnlyList<NetNode.MobAttack> attacks) { if (copies) attacks = attacks.ToArray(); }
    static readonly List<string> anims = new();
    static bool Animates(Mob __0, string? __1, ref bool __result) { if (ReferenceEquals(__0, replica)) anims.Add(__1 ?? ""); __result = true; return false; }
    static bool Plays(Mob __0, object __1) { played.Add((string)__1.GetType().GetProperty("SkillId", Inst)?.GetValue(__1)! ?? (string)FieldOf(__1.GetType(), "SkillId").GetValue(__1)!); return false; }
    // The host's enemy attacks the guest. The cue goes out as a real line.
    static void HostAttacks(string skill = "slash") { Use(world.Host); Ms("TrySendHostMobAttack", enemy, skill, false, null, world.Host.Partner); }
    // What the replica could do to the local hero at this moment: by contact, by touch and by a blow or an arrow of its own.
    static string Threat()
    {
        Use(world.Client);
        bool contact = false, touch = false;
        Hook_Mob.orig_contactAttack strikes = (_, _) => contact = true;
        Hook_Mob.orig_onTouch touches = (_, _) => touch = true;
        if (Route<Hook_Mob.hook_contactAttack>("Hook_Mob.contactAttack") is { } c) c(strikes, replica, world.Client.Hero); else strikes(replica, world.Client.Hero);
        if (Route<Hook_Mob.hook_onTouch>("Hook_Mob.onTouch") is { } t) t(touches, replica, world.Client.Hero); else touches(replica, world.Client.Hero);
        string Blow(Entity? carrier)
        {
            bool hurt = false;
            var attack = CreateFromHero(replica, 5);
            attack.carrier = carrier!;
            AttackHero(attack, () =>
            {
                Hook_Hero.orig_canBeHitBy native = (_, _) => true;
                hurt = Route<Hook_Hero.hook_canBeHitBy>("Hook_Hero.canBeHitBy") is { } can ? can(native, world.Client.Hero, attack.source) : native(world.Client.Hero, attack.source);
            });
            return hurt ? "+" : "-";
        }
        return $"contact={(contact ? "+" : "-")} touch={(touch ? "+" : "-")} blow={Blow(null)} arrow={Blow(Blank<Bullet>())}";
    }
    static void AttackHero(AttackData attack, Action native)
    {
        dc.tool.atk.Hook__AttackUtils.orig_hit body = (_, _) => native();
        if (HitHook == null) native(); else Invoke(HitHook, null, body, attack, world.Client.Hero);
    }
    // The guest waits for an answer or for the keyframe behind it.
    static bool AnyHold { get { Use(world.Client); return (bool?)Mod.GetType(ms.Namespace + ".GuestStrikes")!.GetProperty("AnyHold", Static)?.GetValue(null) ?? true; } }
    const string Danger = "contact=+ touch=+ blow=+ arrow=+", Tame = "contact=- touch=- blow=- arrow=+";

    // ================= rows =================
    // dmg:kx,ky:stun,freeze,root,stone
    static string Full(string row) { var f = row.Split('|'); return f[2] + ":" + f[7] + "," + f[8] + ":" + string.Join(",", f.Skip(9)); }
    static string[] SentFrom(int from) => GuestRows.Skip(from).Select(Full).ToArray();
    static string Worn(Mob m) => string.Join(" ", controls.Where(AffectsOf(m).Contains).Select(id => id + "=" + (Left(m, id) is var t && double.IsInfinity(t) ? "ever" : (t / 60).ToString("0.##"))));
    static string[] Outcomes(int from = 0) => Rows(world.Host.Sent, "hitres").Where(r => r.StartsWith("hitres|2|", StringComparison.Ordinal)).Skip(from).Select(r => r.Split('|')[3]).ToArray();
    static string Seat => $"host [{Worn(enemy)}] guest [{Worn(replica)}]";
    static bool Near(double a, double b, double by = 2.5) => Math.Abs(a - b) <= by;

    static void Captures()
    {
        void Row(string name, string what, Action act, params string[] sent) => RowOn(name, what, null, act, sent);
        void RowOn(string name, string what, Action? setup, Action act, params string[] sent) => Case(name, () =>
        {
            Link(30, twin: true);
            setup?.Invoke();
            int from = GuestRows.Length;
            OnGuest(act);
            Run(4);
            var rows = SentFrom(from);
            Expect(name, rows.SequenceEqual(sent), what + " sent=" + string.Join(" ", rows));
        });

        Row("StunAfterHit", "a club", () => { GuestHits(20); Affect(replica, Stun, 1.2); }, "20:0,0:1200,0,0,0");
        // AttackData.onHit, the affixes of the item and the random stun of a blow (#21279) run inside AttackUtils.hit, behind the enemy's own code.
        Row("StunInsideOnHit", "a frost bow", () => { afterApply = m => { afterApply = null; Affect(m, Freeze, 2.2); }; GuestHits(20); }, "20:0,0:0,2200,0,0");
        Row("StunInsideOnHit", "a hit without damage", () => { afterApply = m => { afterApply = null; Affect(m, Stun, 1); }; GuestHits(0); }, "0:0,0:1000,0,0,0");
        Row("StunInsideOnHit", "its ice reaches the next enemy too (#36387)", () => { afterApply = m => { afterApply = null; Affect(m, Freeze, 2); Affect(twins.Guest, Freeze, 1); }; GuestHits(20); }, "20:0,0:0,2000,0,0", "0:0,0:0,1000,0,0");
        Row("StunPlusPush", "the bleed axe (#36229)", () => { GuestHits(20); Bump(replica, .5, 0); Affect(replica, Stun, .7); SetAffect(replica, 89, () => AffectsOf(replica).Add(89)); }, "20:512,0:700,0,0,0");
        Row("DiveAttackStun", "#10800", () => { SetAffect(replica, 16, () => { }); Bump(replica, .5, -.5); GuestHits(30); Affect(replica, Stun, .8); }, "30:512,-512:800,0,0,0");
        Row("FreezeKeepsLongest", "a longer and a shorter one", () => { GuestHits(20); Affect(replica, Freeze, 2); Affect(replica, Freeze, 1); Affect(replica, Stun, .3); }, "20:0,0:300,2000,0,0");
        Row("StunBeforeHit", "the God Axe on its way back (#21966)", () => { Bump(replica, .3, 0); Affect(replica, Stun, .9); GuestHits(20); }, "20:307,0:900,0,0,0");
        Row("ForcedFlushBeforeStun", "another line has taken the strike away", () => { GuestHits(20); FlushStrikes(world.Client); Affect(replica, Stun, 1); }, "20:0,0:0,0,0,0", "0:0,0:1000,0,0,0");
        Case("ForcedFlushBeforeStun", () => Expect("ForcedFlushBeforeStun", GuestRows.Last().Split('|')[3] == "4", "it shares the fate of its strike, row=" + GuestRows.Last()));

        Row("RootBeforeHit", "RootBomb (#23057)", () => Trigger(Own<RootBomb>(world.Client), () => { Affect(replica, Root, 3); SetAffect(replica, 102, () => { }); GuestHits(12); }), "12:0,0:0,0,3000,0");
        Row("IceGrenadeNoDamage", "every enemy in its reach", () => Trigger(Own<Ice>(world.Client), () => { foreach (var m in new[] { replica, twins.Guest }) { Hit(Swing(0), m); Affect(m, Freeze, 4); } }), "0:0,0:0,4000,0,0", "0:0,0:0,4000,0,0");
        Row("StunGrenade", "with damage and a push", () => Trigger(Own<Stunning>(world.Client), () => { GuestHits(9); Affect(replica, Stun, 2); Bump(replica, .2, 0); }), "9:205,0:2000,0,0,0");
        foreach (var (what, make) in new (string, Func<Ice>)[] { ("the partner threw it", () => Own<Ice>(world.Client, world.Client.Partner)), ("by its item", () => Device<Ice>(world.Client.Hero, g => g.item = Avatar(world.Client).item)) })
            Row("PartnerWeaponIgnored", "a grenade, " + what, () => Trigger(make(), () => Affect(replica, Freeze, 4)));

        // The stun and the push leave together, and the counter attack is a strike of its own: the host can refuse it.
        Row("ParryStunAndPush", "a blow", () => Parry(world.Client, replica), "0:51,0:1500,0,0,0");
        Row("ParryStunAndPush", "with a counter attack", () => Parry(world.Client, replica, counter: 7), "0:51,0:1500,0,0,0", "7:0,0:0,0,0,0");
        Row("ParryStunAndPush", "the Bump Shield throws behind its counter attack (#35283)", () => Parry(world.Client, replica, counter: 7, countered: () => { Throws(replica, 104, .66, 50); Bump(replica, .8, 0); }), "0:51,0:1500,0,0,0", "7:819,0:0,0,0,0");
        Row("ParryStunAndPush", "the Ice Shield freezes the next enemy too (#35511)", () => Parry(world.Client, replica, blocked: () => { Affect(replica, Freeze, 2); Affect(twins.Guest, Freeze, 2); }), "0:51,0:1500,2000,0,0", "0:0,0:0,2000,0,0");
        Row("ParryStunAndPush", "inside the enemy's own step", () => Ms("Hook_Mob_fixedupdate", (Hook_Mob.orig_fixedUpdate)(m => Parry(world.Client, m)), replica), "0:51,0:1500,0,0,0");
        Row("ParryStunAndPush", "the enemy's blow cannot be stunned (tag 22)", () => Parry(world.Client, replica, stun: 0), "0:51,0:0,0,0,0");
        Row("ParryKingShieldIgnored", "a mirrored shield", () =>
        {
            var weapon = Avatar(world.Client);
            KingWeaponSupport.WithKingContext(weapon, () => Parry(world.Client, replica, shape: s => KingWeaponSupport.Bind(s, world.Client.Partner)));
        });
        Row("ParryPartnerIgnored", "the shield of somebody else", () => { var blow = CreateFromHero(replica, 5); var shield = Blank<dc.tool.weap.sh.BumpShield>(); shield.owner = null!; Route<Hook_BaseShield.hook_applyStunAndBumpFromParry>("Hook_BaseShield.applyStunAndBumpFromParry")?.Invoke((_, a) => Affect((Mob)a.source, Stun, 1), shield, blow); });
        Row("PartnerWeaponIgnored", "a mirrored club", () => { GuestHits(20); KingWeaponSupport.WithKingContext(Avatar(world.Client), () => Affect(replica, Stun, 1)); }, "20:0,0:0,0,0,0");

        foreach (bool elite in new[] { false, true })
            Case("RootTrapOnce", () =>
            {
                Link(30, elite);
                int from = GuestRows.Length, step = 0;
                var trap = Trap(world.Client.Hero);
                onGuestStep = () => { if (step++ < 90) TrapStep(trap, replica, 2.4); };
                Run(60);
                var rows = SentFrom(from);
                double host = Left(enemy, Root), here = Left(replica, Root);
                Run(150);
                onGuestStep = null;
                Expect("RootTrapOnce", rows.SequenceEqual(new[] { "1:0,0:0,0,2400,0" }) && SentFrom(from).Length == 1 && host > 60 && here > 0 && trap.destroyed && Worn(enemy) == "" && Worn(replica) == "",
                    $"elite={elite} rows={string.Join(" ", SentFrom(from))} after 1 s host={host / 60:0.##} s guest={here / 60:0.##} s, after its end {Seat}");
            });
        Case("RootTrapSecondVictim", () =>
        {
            Link(30, twin: true);
            int from = GuestRows.Length, step = 0;
            RootTrap first = Trap(world.Client.Hero), second = Trap(world.Client.Hero);
            onGuestStep = () => { if (step++ < 30) { TrapStep(first, replica, 2); TrapStep(second, twins.Guest, 3, damage: 0); } };
            Run(70);
            onGuestStep = null;
            Expect("RootTrapSecondVictim", SentFrom(from).SequenceEqual(new[] { "1:0,0:0,0,2000,0", "0:0,0:0,0,3000,0" }) && Left(twins.Host, Root) > Left(enemy, Root), $"rows={string.Join(" ", SentFrom(from))} the other enemy [{Worn(twins.Host)}]");
        });
        foreach (var (what, make) in new (string, Func<RootTrap>)[] { ("his parent", () => Trap(world.Client.Partner)), ("its item", () => Trap(world.Client.Hero, Avatar(world.Client).item)) })
            Row("RootTrapPartnerIgnored", "the partner's trap by " + what, () => { var trap = make(); TrapStep(trap, replica, 2, damage: 0); TrapStep(trap, replica, 2); });

        Row("KeyframeWriteIgnored", "the host's stun lands in the frame of the strike", () => { GuestHits(20); Ms("ApplyAuthoritativeAffectState", world.NetId, replica, "8"); }, "20:0,0:0,0,0,0");
        Row("FallStunIgnored", "the enemy lands hard", () => { Land(replica, () => Affect(replica, Stun, 1)); GuestHits(20); Land(replica, () => Affect(replica, Stun, 1)); }, "20:0,0:0,0,0,0");
        Row("OwnReactionIgnored", "a broken wind-up stuns the enemy on both seats (#1077)", () => { insideDamage = m => Affect(m, Stun, .8); GuestHits(20); insideDamage = null; }, "20:0,0:0,0,0,0");
        RowOn("OwnReactionIgnored", "a strike breaks the ice, and the enemy stumbles (#1080)", () => { AffectsOf(replica).Add(Freeze); AffectsOf(enemy).Add(Freeze); }, () => GuestHits(20), "20:0,0:0,0,0,0");
        Row("OwnReactionIgnored", "the enemy's own skill", () => { GuestHits(20); Execute(replica, () => Affect(replica, Stun, .4)); }, "20:0,0:0,0,0,0");
        Row("DotTickNeverClaims", "poison between the stun and the strike", () => { Affect(replica, Stun, 1); GuestHits(4, a => Dot(a, 3)); GuestHits(20); }, "4:0,0:0,0,0,0", "20:0,0:1000,0,0,0");
        Row("DotTickNeverClaims", "poison between the strike and the stun", () => { GuestHits(20); GuestHits(4, a => Dot(a, 3)); Affect(replica, Stun, 1); }, "20:0,0:1000,0,0,0", "4:0,0:0,0,0,0");
        Row("ShockStuns", "affect 93 brings a stun (#888), and the host never gets the shock itself", () => { GuestHits(20); Affect(replica, 93, 3); }, "20:0,0:2500,0,0,0");
        RowOn("WithstoodIsNone", "an immune enemy", () => { foreach (var m in new[] { replica, enemy }) Fields<double>.Set(m, 1, "resist8"); }, () => { GuestHits(20); Affect(replica, Stun, 1); }, "20:0,0:0,0,0,0");
        foreach (double bad in new[] { double.NaN, double.PositiveInfinity, 0, -1 })
            Row("NonFinite", bad + " s", () => { GuestHits(20); Affect(replica, Stun, bad); }, "20:0,0:0,0,0,0");
        Row("CapTenSeconds", "a minute", () => { GuestHits(20); Affect(replica, Stun, 60); }, "20:0,0:10000,0,0,0");
        Row("LethalNoControl", "the enemy dies on the guest's screen", () => { replica.elite = true; replica.life = 10; Affect(replica, Stun, 1); GuestHits(150); Affect(replica, Freeze, 1); }, "150:0,0:0,0,0,0");
        Case("PetrifyRawTime", () =>
        {
            // Mob.setAffectS shortens a petrify by itself. The host's game does it once more, so the strike carries the time in front of that.
            petrifies = .5;
            try
            {
                Link(30);
                int from = GuestRows.Length;
                OnGuest(() => { GuestHits(20); Affect(replica, Stone, 4); });
                Run(6);
                Expect("PetrifyRawTime", SentFrom(from).SequenceEqual(new[] { "20:0,0:0,0,0,4000" }) && Near(Left(enemy, Stone), 120, 6), "rows=" + string.Join(" ", SentFrom(from)) + " " + Seat);
            }
            finally { petrifies = 1; }
        });
        Case("ImpRawTime", () =>
        {
            Begin(typeof(Imp), hp: 1000);
            Use(world.Client);
            Hit(Swing(20), replica); Affect(replica, Stun, 2);
            ToHost(); HostFrame();
            Expect("ImpRawTime", Full(GuestRows.Last()) == "20:0,0:2000,0,0,0" && Near(Left(enemy, Stun), 30, .01), "the class of the Imp shortens it on both seats, row=" + GuestRows.Last() + " " + Seat);
        });
        Case("ImpStunnedTwice", () =>
        {
            // The Imp counts every call. The keyframes in between must not use up what is left for the guest.
            Link(30, type: typeof(Imp));
            int from = GuestRows.Length;
            void Stuns() => OnGuest(() => { GuestHits(20); Affect(replica, Stun, 6); });
            Stuns();
            Run(150);
            bool first = Worn(enemy) == "" && Worn(replica) == "";
            Stuns();
            Run(12);
            Expect("ImpStunnedTwice", first && SentFrom(from).SequenceEqual(new[] { "20:0,0:6000,0,0,0", "20:0,0:6000,0,0,0" }) && Near(Left(enemy, Stun), 90, 14) && AffectsOf(replica).Contains(Stun), $"first over={first} rows={string.Join(" ", SentFrom(from))} {Seat}");
        });
        Case("Unmatched", () =>
        {
            // Ground effects and most powers have neither a strike nor an action that proves them. They stay here, and the count tells.
            Link(30);
            int from = GuestRows.Length;
            OnGuest(() => { Affect(replica, Root, .4); Affect(replica, Freeze, 1); });
            Run(2);
            OnGuest(() => { GuestHits(20); Affect(replica, Stun, 1); });
            Run(4);
            string count = Count(Counters(), "cc ccUnmatchedStun ccUnmatchedFreeze ccUnmatchedRoot ccUnmatchedStone");
            Expect("Unmatched", SentFrom(from).SequenceEqual(new[] { "20:0,0:1000,0,0,0" }) && count == "cc=1 ccUnmatchedStun=0 ccUnmatchedFreeze=1 ccUnmatchedRoot=1 ccUnmatchedStone=0",
                $"the next frame's strike does not take them, {count} rows=" + string.Join(" ", SentFrom(from)));
        });
        if (mask)
            Case("MaskedMobIgnored", () =>
            {
                Link(120, hp: 100);
                int from = GuestRows.Length;
                OnGuest(() => { GuestHits(150); Affect(replica, Freeze, 2); Trigger(Own<Ice>(world.Client), () => Affect(replica, Freeze, 2)); });
                Run(3);
                Expect("MaskedMobIgnored", SentFrom(from).SequenceEqual(new[] { "150:0,0:0,0,0,0" }) && Worn(replica) == "", "the enemy is dead for the guest, rows=" + string.Join(" ", SentFrom(from)) + " " + Seat);
            });
        Case("HeldStrikeNoControl", () =>
        {
            Link(30);
            int from = GuestRows.Length;
            Close();
            OnGuest(() => { Affect(replica, Stun, 1); GuestHits(20); Affect(replica, Freeze, 1); Trigger(Own<Ice>(world.Client), () => Affect(replica, Freeze, 2)); });
            Run(2);
            Use(world.Client); Admit(world.Client, 1);
            Run(6);
            Expect("HeldStrikeNoControl", SentFrom(from).SequenceEqual(new[] { "20:0,0:0,0,0,0" }) && Worn(enemy) == "", "rows=" + string.Join(" ", SentFrom(from)) + " " + Seat);
        });
    }

    // ================= the host =================
    static void HostControl()
    {
        void Applied(string name, string what, bool elite, Action act, Func<bool> ok, Action? setup = null, int run = 6) => Case(name, () =>
        {
            Link(30, elite);
            given.Clear();
            setup?.Invoke();
            OnGuest(act);
            Run(run);
            Expect(name, ok(), $"{what}: given={string.Join(" ", given.Select(g => g.Id + "/" + g.Seconds))} {Seat}");
        });
        Applied("HostAppliesNative", "all four, in the order of the record", false, () => { GuestHits(20); foreach (int id in new[] { Stone, Root, Freeze, Stun }) Affect(replica, id, 1 + id / 100.0); },
            () => given.Select(g => g.Id).SequenceEqual(controls) && given.All(g => g.Ignore == null) && Near(Left(enemy, Stone), 87.6, 6) && enemy.life == 100_000 - 20);
        Applied("HostAppliesNative", "one call fails", false, () => { GuestHits(20); foreach (int id in controls) Affect(replica, id, 1); }, () => given.Count == 4 && AffectsOf(enemy).SetEquals(new[] { Stun, Root, Stone }), () => refuses.Add(Freeze));
        Applied("CapTenSeconds", "a minute is 10 s on the host", false, () => { GuestHits(20); Affect(replica, Stun, 60); }, () => Near(Left(enemy, Stun), 600, 6));
        Applied("EliteResist", "an elite takes 0.15 off, once", true, () => { GuestHits(20); Affect(replica, Stun, 2); }, () => given.SequenceEqual(new (int, double, bool?)[] { (Stun, 2, null) }) && Near(Left(enemy, Stun), 102, 6) && AffectsOf(replica).Contains(Stun));
        // The game breaks the wind-up inside its own affect code. The mod asks nothing.
        Applied("ChargingMobAccepted", "an enemy that winds up", false, () => { GuestHits(20); Affect(replica, Stun, 1); }, () => AffectsOf(enemy).Contains(Stun) && Outcomes().Last() == "hit",
            () => { Use(world.Host); var skill = SkillOf<dc.tool.skill.OldMobSkill>(enemy); skill.chargeF = 20; Skills(enemy, skill); });
        Applied("RefusedStrikeNoControl", "an immune enemy", false, () => { GuestHits(20); Affect(replica, Stun, 1); }, () => Outcomes().Last() == "none" && given.Count == 0 && Worn(enemy) == "" && Worn(replica) == "", () => AffectsOf(enemy).Add(28));
        Applied("RefusedStrikeNoControl", "the stun follows its strike", false, () => { GuestHits(20); FlushStrikes(world.Client); Affect(replica, Stun, 1); }, () => Outcomes().TakeLast(2).SequenceEqual(new[] { "none", "none" }) && given.Count == 0 && Worn(replica) == "", () => AffectsOf(enemy).Add(28));
        Applied("RefusedStrikeNoControl", "a parry stuns although the counter attack is refused", false, () => Parry(world.Client, replica, counter: 7), () => Outcomes().TakeLast(2).SequenceEqual(new[] { "hit", "none" }) && AffectsOf(enemy).Contains(Stun), () => AffectsOf(enemy).Add(28));
        Applied("LethalNoControl", "the host's enemy dies of the strike", false, () => { GuestHits(20); Affect(replica, Stun, 1); }, () => given.Count == 0 && enemy.onDieDone && replica.onDieDone, () => enemy.life = 15);
        foreach (var (what, own, his) in new[] { ("the host's stun is longer", 1.0, 2.0), ("the guest's stun is longer", 2.0, .5) })
            Applied("TwoAttackers", what, false, () => { GuestHits(20); Affect(replica, Stun, own); }, () => given.SequenceEqual(new (int, double, bool?)[] { (Stun, own, null) }) && Near(Left(enemy, Stun), 120, 14) && AffectsOf(replica).Contains(Stun),
                () => OnHost(() => { Hit(Swing(7, null, world.Host.Hero), enemy); Affect(enemy, Stun, his); }));
        // A burn tick has tag 13, so the ice stays. A strike breaks it, and its own ice comes after that (#21278).
        Applied("DotTickKeepsIce", "a burn tick on a frozen enemy", false, () => GuestHits(4, a => Dot(a, 2)), () => AffectsOf(enemy).Contains(Freeze) && AffectsOf(replica).Contains(Freeze), () => { AffectsOf(enemy).Add(Freeze); AffectsOf(replica).Add(Freeze); });
        Applied("IceOnIce", "the strike breaks the ice and brings new one", false, () => { GuestHits(20); Affect(replica, Freeze, 2); }, () => Near(Left(enemy, Freeze), 120, 8) && AffectsOf(replica).Contains(Freeze), () => { foreach (var m in new[] { enemy, replica }) { AffectsOf(m).Add(Freeze); Timers(m)[Freeze] = 30; } });
        Case("BossStrike", () =>
        {
            // The effect of a strike goes to the host's boss with the whole time that the item asks for. GuestEnemies has the rest.
            Begin(typeof(dc.en.mob.boss.Behemoth), hp: 1000);
            foreach (var m in new[] { enemy, replica }) Fields<double>.Set(m, .25, "resist" + Stun);
            given.Clear();
            Use(world.Client); Counters();
            Hit(Swing(20), replica); Affect(replica, Stun, 1);
            afterApply = m => { afterApply = null; Affect(m, Stun, 1); }; Hit(Swing(5), replica);
            string before = Worn(replica);
            Round();
            bool plain = GuestRows.TakeLast(2).Select(Full).SequenceEqual(new[] { "20:0,0:1000,0,0,0", "5:0,0:1000,0,0,0" });
            string guestCount = Count(Counters(), "cc ccExcluded ccApplied");
            Send("hit2|3|15|0|0|0|-|0|0|1000|0|0|0"); Send("hit2|4|0|0|0|0|-|0|0|0|1000|0|0");
            HostFrame(); ToGuest();
            Expect("BossStrike", plain && before == "" && Answered("2:15>960", "2:0>960") && given.SequenceEqual(new (int, double, bool?)[] { (Stun, 1, null), (Stun, 1, null), (Stun, 1, null), (Freeze, 1, null) }) &&
                Near(Left(enemy, Stun), 45) && guestCount == "cc=2 ccExcluded=0 ccApplied=2",
                $"rows={string.Join(" ", GuestRows.TakeLast(2).Select(Full))} on his own screen first [{before}], {guestCount}, given {string.Join(" ", given)}, {Seat}, answers=" + string.Join(" ", toGuest));
        });
        Case("Duplicate", () =>
        {
            Begin(); given.Clear();
            Use(world.Client);
            Hit(Swing(5), replica); Affect(replica, Stun, 1);
            ToHost();
            Combat(world.Host, world.Client.Sent.Last(l => l.StartsWith("MOBEVENT|")).Trim());
            HostFrame();
            Expect("Duplicate", given.Count == 1 && enemy.life == 95 && Count(Counters(), "seqDup ccApplied") == "seqDup=1 ccApplied=1", $"given={given.Count}");
        });
        Case("ControlAndSlam", () =>
        {
            // The Kick (#35281) throws, stuns and bumps in one hit. The host's enemy flies, slams once and stays stunned.
            Link(60);
            given.Clear();
            double from = X(replica);
            walls[enemy] = walls[replica] = from + 40;
            OnGuest(() => { GuestHits(20); Throws(replica, 104, .66, 75); Affect(replica, Stun, 1.1); Bump(replica, 1, 0); });
            Run(40);
            bool stunned = AffectsOf(enemy).Contains(Stun) && AffectsOf(replica).Contains(Stun);
            Run(60);
            Expect("ControlAndSlam", stunned && given.Count == 1 && slams.Count == 1 && slams[0].Damage == 75 && enemy.life == 100_000 - 95 && replica.life == enemy.life && gifts.Count == 1 && Math.Abs(Off) < 1 && Worn(enemy) == "" && Worn(replica) == "",
                $"stunned={stunned} slams={slams.Count} off={Off:0.##} {Seat}");
        });
        Case("ControlAndCrowdSlam", () =>
        {
            // A stun with affect 105, the throw into another enemy. No item does both in one hit: the Nunchuck Pan (#35647) stuns
            // in two of its cycles and throws in the last one. The strike could carry it all the same.
            Link(60, twin: true);
            given.Clear();
            OnGuest(() => { GuestHits(20); Affect(replica, Stun, 1.5); Throws(replica, 105, .66, 50); Bump(replica, 1, 0); });
            for (int i = 0; i < 60; i++)
            {
                foreach (var (seat, a, b) in new[] { (world.Host, enemy, twins.Host), (world.Client, replica, twins.Guest) })
                {
                    Use(seat);
                    if (Math.Abs(X(a) - X(b)) < 20) { Touch(a, b); Touch(b, a); }
                }
                Run(1);
            }
            bool stunned = AffectsOf(enemy).Contains(Stun) && AffectsOf(replica).Contains(Stun);
            Run(60);
            Expect("ControlAndCrowdSlam", stunned && given.Count == 1 && gifts.Count == 1 && slams.Count == 2 && slams.All(s => s.Damage == 50 && (ReferenceEquals(s.Mob, enemy) || ReferenceEquals(s.Mob, twins.Host))) && enemy.life == 100_000 - 70 && replica.life == enemy.life && Math.Abs(Off) < 1 && Worn(enemy) == "" && Worn(replica) == "",
                $"stunned={stunned} slams={slams.Count} off={Off:0.##} {Seat}");
        });
        foreach (int rtt in Trips)
            Case("ParryMovesBoth", () =>
            {
                Link(rtt);
                double from = X(replica);
                OnGuest(() => Parry(world.Client, replica));
                Run(80);
                double back = Worst(Moves(trackX, from).Select(d => -d));
                Expect("ParryMovesBoth", bumps.Count(b => ReferenceEquals(b.Mob, enemy)) == 1 && Math.Abs(X(enemy) - from - Whole(.05)) < .2 && Math.Abs(Off) < .5 && back < .5 && Count(Counters(), "push pushApplied cc ccApplied") == "push=1 pushApplied=1 cc=1 ccApplied=1",
                    $"rtt={rtt} moved {X(enemy) - from:0.##} px, end off={Off:0.##} back={back:0.##} {Seat}");
            });
        Case("BumpShieldSlamsOnce", () =>
        {
            Link(60);
            given.Clear();
            walls[enemy] = walls[replica] = X(replica) + 40;
            OnGuest(() => Parry(world.Client, replica, counter: 7, countered: () => { Throws(replica, 104, .66, 50); Bump(replica, .8, 0); }));
            Run(50);
            bool stunned = AffectsOf(enemy).Contains(Stun) && AffectsOf(replica).Contains(Stun);
            Run(100);
            Expect("BumpShieldSlamsOnce", stunned && given.Count == 1 && gifts.Count == 1 && slams.Count == 1 && enemy.life == 100_000 - 57 && replica.life == enemy.life && Math.Abs(Off) < 1 && Worn(enemy) == "" && Worn(replica) == "",
                $"stunned={stunned} slams={slams.Count} off={Off:0.##} {Seat}");
        });
        Case("HookStunsAndPulls", () =>
        {
            // HandHook.fixedUpdate (#35459) stuns and pulls in a frame without a strike. The throw proves it, and one row carries all of it.
            Link(60);
            OnGuest(() => GuestHits(20));
            Run(12);
            int from = GuestRows.Length;
            OnGuest(() => { Loosen(replica); Throws(replica, 104, .66, 50); Affect(replica, Stun, .8); Bump(replica, 1.2, -.4); });
            Run(8);
            Expect("HookStunsAndPulls", SentFrom(from).SequenceEqual(new[] { "0:1229,-410:800,0,0,0" }) && AffectsOf(enemy).Contains(Stun), "rows=" + string.Join(" ", SentFrom(from)) + " " + Seat);
        });
        Case("RootedEnemyIsPushed", () =>
        {
            // The crossbow (#36380) bumps and then roots, and a rooted enemy moves by a tenth. The bump of the strike comes first on both seats.
            Link(60);
            given.Clear();
            OnGuest(() => { GuestHits(20); Bump(replica, .5, 0); Affect(replica, Root, 1); });
            Run(12);
            bool rooted = AffectsOf(enemy).Contains(Root) && AffectsOf(replica).Contains(Root);
            Run(48);
            Expect("RootedEnemyIsPushed", rooted && given.Count == 1 && Math.Abs(X(enemy) - 252 - Whole(.5)) < 1 && Math.Abs(Off) < 1, $"rooted={rooted} moved {X(enemy) - 252:0.#} px");
        });
        foreach (int dir in new[] { 1, -1 })
            Case("DoorStunsBehind", () =>
            {
                // The guest rolls through a door from either side. Both enemies behind it fly and are stunned on the host too, once each.
                Link(120, twin: true);
                given.Clear();
                var (door, his) = (NewDoor(world.Client, dir > 0 ? 8 : 14), NewDoor(world.Host, dir > 0 ? 8 : 14));
                double from = X(replica);
                int rows = GuestRows.Length;
                OnGuest(() => Smash(door, dir, world.Client.Hero));
                Run(3);
                string held = Threat();
                Run(3);
                // His line about the door stands behind the strikes.
                ReplayDoor(world.Host, his);
                Run(12);
                bool both = Near(Left(enemy, Stun), 165, 14) && Near(Left(twins.Host, Stun), 165, 14) && AffectsOf(replica).Contains(Stun) && AffectsOf(twins.Guest).Contains(Stun);
                Run(200);
                string row = $"0:{dir * 410},0:3000,0,0,0";
                Expect("DoorStunsBehind", SentFrom(rows).SequenceEqual(new[] { row, row }) && held == Tame && both && given.Count == 2 && bumps.Count(b => ReferenceEquals(b.Mob, enemy)) == 1 && bumps.Count(b => ReferenceEquals(b.Mob, twins.Host)) == 1 &&
                    Math.Abs(X(enemy) - from - dir * Whole(.4)) < .5 && Math.Abs(Off) < .5 && his.broken && Worn(enemy) == "" && Worn(replica) == "" && Threat() == Danger,
                    $"dir={dir} rows={string.Join(" ", SentFrom(rows))} {held} both={both} moved {X(enemy) - from:0.#} px, off={Off:0.##} {Seat}");
            });
        Case("DoorOfThePartner", () =>
        {
            // The host smashes it from the right. The guest's door does not know that, and its enemies are none of its business.
            Link(60, twin: true);
            var (door, his) = (NewDoor(world.Client, 11), NewDoor(world.Host, 11));
            int rows = GuestRows.Length;
            double from = X(enemy);
            OnHost(() => Smash(his, -1, world.Host.Hero));
            Run(4);
            ReplayDoor(world.Client, door);
            Run(8);
            bool told = AffectsOf(enemy).Contains(Stun) && AffectsOf(replica).Contains(Stun), other = Worn(twins.Host) == "" && Worn(twins.Guest) == "";
            Run(200);
            Expect("DoorOfThePartner", told && other && door.broken && GuestRows.Length == rows && !bumps.Any(b => ReferenceEquals(b.Mob, replica) || ReferenceEquals(b.Mob, twins.Guest)) && Math.Abs(X(enemy) - from + Whole(.4)) < .5 && Math.Abs(Off) < .5 && Worn(enemy) == "" && Worn(replica) == "",
                $"told={told} other={other} moved {X(enemy) - from:0.#} px, off={Off:0.##} {Seat}");
        });
        foreach (int rtt in Trips)
            Case("FrozenWhileItWalks", () =>
            {
                // The host's enemy walks or lunges on until the ice arrives. The replica stays where the player has stopped it. In the ice
                // the two come closer by half a pixel in a step at most, and the rest of the way is a run when it moves again.
                foreach (double walk in new[] { .08, .4 })
                {
                    Link(rtt);
                    hostWalk = walk;
                    Run(60);
                    trackX.Clear();
                    double from = X(replica);
                    OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 2); });
                    Run(90);
                    double apart = X(enemy) - from, way = X(replica) - from;
                    var ice = Moves(trackX, from).ToArray();
                    bool frozen = AffectsOf(enemy).Contains(Freeze) && AffectsOf(replica).Contains(Freeze);
                    trackX.Clear(); from = X(replica);
                    hostWalk = 0;
                    Run(150);
                    var free = Moves(trackX, from).ToArray();
                    double run = Worst(free.Select(Math.Abs));
                    // It slides out of its own walk, as offline.
                    Expect("FrozenWhileItWalks", frozen && Worst(ice.Skip(3).Select(Math.Abs)) <= .6 && way <= apart + .5 && run < 8 && Worst(free.Select(d => -d)) < 1 && Math.Abs(Off) < 1,
                        $"rtt={rtt} speed={walk}: the host's one is {apart:0.#} px further, the replica moves by {way:0.#} px in 1.5 s of ice ({Worst(ice.Skip(3).Select(Math.Abs)):0.##} in a step), afterwards {run:0.##} px in a step, end off={Off:0.##}");
                }
            });
        foreach (int rtt in Trips)
        {
            Case("FrozenInFlight", () =>
            {
                Link(rtt, flyer: true);
                hostWalk = .3;
                Action climb = () => { if (!Stands(enemy)) enemy.dy = -.1; };
                onHostStep = climb;
                Run(60);
                trackX.Clear(); trackY.Clear();
                double fromX = X(replica), fromY = Y(replica);
                OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 2); });
                Run(90);
                double Far(double x, double y) => Math.Sqrt(x * x + y * y);
                var ice = Moves(trackX, fromX).Zip(Moves(trackY, fromY), Far).ToArray();
                bool frozen = AffectsOf(enemy).Contains(Freeze) && AffectsOf(replica).Contains(Freeze);
                double apart = Far(X(enemy) - fromX, Y(enemy) - fromY);
                fromX = X(replica); fromY = Y(replica); trackX.Clear(); trackY.Clear();
                hostWalk = 0; onHostStep = null;
                Run(150);
                double run = Worst(Moves(trackX, fromX).Zip(Moves(trackY, fromY), Far)), off = Far(Off, Y(replica) - Y(enemy));
                Expect("FrozenInFlight", frozen && apart > 5 && Worst(ice.Skip(4)) <= .6 && run < 8 && off < 1, $"rtt={rtt}: the host's one is {apart:0.#} px further, the replica moves by {Worst(ice.Skip(4)):0.##} px in a step of ice, afterwards {run:0.##}, end off={off:0.##}");
            });
            foreach (var (pose, clip, setting) in Poses.Take(2)) // with the vertical sync on, the replica is not that high yet
            Case("FrozenInALeap", () =>
            {
                Link(rtt);
                using var shown = Pose(clip, setting);
                hostWalk = .3;
                Run(30);
                OnHost(() => enemy.dy = -.7);
                Run(rtt * 60 / 2000);
                OnGuest(() => replica.dy = -.7); // its own copy of the skill leaps too
                Run(16);
                bool air = Y(replica) < Ground - 20;
                trackX.Clear(); trackY.Clear();
                double fromX = X(replica), fromY = Y(replica);
                OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 2); });
                Run(100);
                double down = Worst(trackY.Select(y => y - Ground)), side = Worst(Moves(trackX, fromX).Skip(3).Select(Math.Abs)), lift = Worst(Moves(trackY, fromY).Skip(14).Select(d => -d));
                int landed = trackY.FindIndex(y => Math.Abs(y - Ground) < .1);
                hostWalk = 0;
                Run(150);
                Expect("FrozenInALeap", air && AffectsOf(enemy).Count == 0 && landed is > 0 and < 45 && down < .1 && lift < .1 && side <= .6 && Math.Abs(Off) < 1 && Math.Abs(Y(replica) - Y(enemy)) < .1,
                    $"rtt={rtt}{pose} air={air}: it falls to the ground in {landed} steps, {down:0.##} px into it, lifted by {lift:0.##}, {side:0.##} px to the side in a step, end off={Off:0.##}");
            });
            foreach (var (what, walk, jump, ground) in new (string, double, double, Func<double, double, double>)[]
            {
                ("a leap onto a platform", .3, -1.15, (x, from) => x > from + 24 ? Ground - 48 : Ground),
                ("a lunge up a slope", .4, 0, (x, from) => Ground - Math.Clamp((x - from) * .7, 0, 72)),
                ("a lunge off a ledge", .4, 0, (x, from) => x > from + 24 ? Ground + 60 : Ground),
            })
                foreach (var (pose, clip, setting) in Poses)
                Case("FrozenOnOtherGround", () =>
                {
                    // The host's enemy comes to rest higher or lower than the place where the player has stopped it. The two cannot meet there, so the
                    // replica makes up for the rest of the way as soon as the host's one lies still. Once, without falling back.
                    Link(rtt);
                    using var shown = Pose(clip, setting);
                    hostWalk = walk;
                    Run(30);
                    if (jump != 0) { OnHost(() => enemy.dy = jump); Run(rtt * 60 / 2000 + 16); }
                    trackX.Clear(); trackY.Clear();
                    double fromX = X(replica), fromY = Y(replica);
                    terrain = x => ground(x, fromX);
                    OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 2); });
                    Run(100);
                    bool ice = AffectsOf(enemy).Contains(Freeze) && AffectsOf(replica).Contains(Freeze);
                    double apart = X(enemy) - fromX, climb = Ground - Y(enemy), off = Math.Max(Math.Abs(Off), Math.Abs(Y(replica) - Y(enemy)));
                    var steps = Moves(trackX, fromX).Zip(Moves(trackY, fromY)).ToArray();
                    int top = jump == 0 ? 0 : Math.Max(0, Array.FindIndex(steps, s => s.Second > .5)); // it can still be on its way up when the player stops it
                    int up = Array.FindIndex(steps, top, s => s.Second < -3), turns = 0;
                    // Behind the first way up it must not fall any more, and it must not go up behind the first fall off the ledge.
                    if (climb > 0) turns = up < 0 ? 0 : steps.Skip(up).Count(s => s.Second > .5);
                    else turns = steps.Count(s => s.Second < -.5);
                    double far = Worst(steps.Skip(3).Select(s => Math.Sqrt(s.First * s.First + s.Second * s.Second)).Where((_, i) => steps[i + 3].Second <= 0 || climb < 0));
                    hostWalk = 0;
                    Run(150);
                    double end = Math.Max(Math.Abs(Off), Math.Abs(Y(replica) - Y(enemy)));
                    Expect("FrozenOnOtherGround", ice && apart > 20 && Math.Abs(climb) > 16 && off < 1 && turns == 0 && far < 24 && end < 1,
                        $"rtt={rtt} {what}{pose}: the host's one lies {apart:0} px further and {climb:0} px higher, in the ice the two are {off:0.##} px apart, {turns} steps back, at most {far:0.#} px in a step, end off={end:0.##}");
                });
            Case("FrozenAndAsleep", () =>
            {
                // It leaves the screen in its ice. When the player comes back, it stands where the host's one stands, and stays there.
                Link(rtt);
                hostWalk = .4;
                Run(60);
                OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 2); });
                Run(rtt * 60 / 1000 + 20);
                double apart = Math.Abs(Off);
                replica.isOnScreen = false; replica.isOutOfGame = true; world.Client.Entities.Remove(replica);
                var place = typeof(CoopSyncFixes).GetMethod("PlaceSleepingReplica", Any)!;
                Use(world.Client); Invoke(place, null, replica, X(enemy), Y(enemy));
                Run(20);
                Use(world.Client); Invoke(place, null, replica, X(enemy), Y(enemy));
                replica.isOnScreen = true; replica.isOutOfGame = false; world.Client.Entities.Insert(0, replica);
                bool ice = AffectsOf(enemy).Contains(Freeze);
                trackX.Clear();
                double at = X(enemy);
                Run(40);
                double slide = Worst(trackX.Select(x => Math.Abs(x - at)));
                hostWalk = 0;
                Expect("FrozenAndAsleep", ice && apart > 5 && slide < 1, $"rtt={rtt}: {apart:0.#} px apart when it falls asleep, and it moves by {slide:0.##} px when it wakes");
            });
            Case("WithstoodWhileItWalks", () =>
            {
                // The host's enemy has a resistance that the guest's one does not know. It has walked on.
                Link(rtt);
                Fields<double>.Set(enemy, 1, "resist" + Freeze);
                hostWalk = .1;
                Run(60);
                trackX.Clear();
                double from = X(replica);
                OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 3); });
                Run(120);
                double step = Worst(Moves(trackX, from).Select(Math.Abs)), back = Worst(Moves(trackX, from).Select(d => -d));
                hostWalk = 0;
                Run(60);
                Expect("WithstoodWhileItWalks", Worn(enemy) == "" && !AffectsOf(replica).Contains(Freeze) && step < 8 && back < .5 && Math.Abs(Off) < 1, $"rtt={rtt}: at most {step:0.##} px in a step, back={back:0.##}, end off={Off:0.##} {Seat}");
            });
        }
        foreach (var (what, rtt, act) in new (string, int, Action)[] {
            ("the longest stun and freeze", 120, () => { GuestHits(20); Affect(replica, Stun, 30); Affect(replica, Freeze, 30); }),
            ("a parry", 30, () => Parry(world.Client, replica, stun: 30)),
            ("root and petrify without damage", 250, () => Trigger(Own<RootBomb>(world.Client), () => { Affect(replica, Root, 30); Affect(replica, Stone, 30); })) })
            Case("NeverPermanent", () =>
            {
                Link(rtt);
                OnGuest(act);
                Run(60);
                bool both = Worn(enemy) != "" && Worn(replica) != "";
                Run(600);
                Expect("NeverPermanent", both && Worn(enemy) == "" && Worn(replica) == "" && !clientPayload.Split('.').Any(p => controls.Select(c => c.ToString()).Contains(p)), $"{what}, rtt={rtt}: after 11 s {Seat}, keyframe [{clientPayload}]");
            });
    }

    // ================= no hit back =================
    static void NoHitBack()
    {
        foreach (int id in new[] { Stun, Freeze, Stone })
            Case("AttackCueBeforeVerdictDropped", () =>
            {
                // The host's enemy decides to strike before it can know of the effect.
                Link(120);
                played.Clear();
                OnGuest(() => { GuestHits(20); Affect(replica, id, 2); });
                Run(1);
                HostAttacks("@oldprep:slash");
                Run(5);
                bool under = Left() != "0/0";
                Run(12);
                Expect("AttackCueBeforeVerdictDropped", under && played.Count == 0 && Count(Counters(), "ccAttackDropped") == "ccAttackDropped=1", $"affect {id}: played={string.Join(",", played)} {Seat}");
            });
        Case("AttackCueBeforeVerdictDropped", () =>
        {
            // The cue and the answer share a guest frame. Their order in the stream decides. A fence that has taken a dead enemy
            // out of the batch leaves a copy without places.
            foreach (var (before, fenced) in new[] { (true, false), (false, false), (true, true) })
            {
                Begin(); played.Clear();
                Use(world.Client);
                Hit(Swing(20), replica); Affect(replica, Stun, 2);
                ToHost();
                if (before) HostAttacks();
                HostFrame();
                if (!before) HostAttacks();
                ToGuest();
                copies = fenced;
                GuestFrame();
                copies = false;
                Expect("AttackCueBeforeVerdictDropped", played.Count == (before ? 0 : 1) && Answered("2:20>80"), $"cue in front of the answer={before} fenced={fenced} played={string.Join(",", played)}");
            }
        });
        Case("DroppedCueIsRemembered", () =>
        {
            // The replica's own queue keeps an attack for up to a second (#1130). The dropped cue has already played or broken it. And
            // a run that came before its cues must not hide the next attack.
            var step = Mod.GetType(ms.Namespace + ".OldSkillRun")!.GetNestedType("Step", Any)!;
            bool Step(string name) { Use(world.Client); return (bool)Ms("TrackClientOldSkill", replica, "slash", Enum.Parse(step, name))!; }
            foreach (bool early in new[] { false, true })
            {
                Begin(); played.Clear();
                Step("Queue");
                if (early) Step("Execute");
                Hit(Swing(20), replica); Affect(replica, Stun, .45);
                ToHost();
                HostAttacks("@oldprep:slash");
                if (early) HostAttacks("@oldcc:slash");
                HostFrame(); ToGuest(); GuestFrame();
                bool covered = Step(early ? "Queue" : "Dequeue");
                Expect("DroppedCueIsRemembered", played.Count == 0 && covered == !early && Answered("2:20>80"), $"{(early ? "the next attack is hidden" : "the old one stays in the queue unplayed")}={covered}");
            }
        });
        Case("PlacesBeginAgain", () =>
        {
            // A contained frame error clears the queues in the middle of a ticket, and the rows count from 1 again. What the host sends
            // from now on stands behind his answer.
            Begin(); played.Clear();
            for (int i = 0; i < 12; i++) { HostStrike(1); HostFrame(); ToGuest(); GuestFrame(); }
            Use(world.Client);
            Hit(Swing(20), replica); Affect(replica, Stun, 8);
            ToHost(); HostFrame();
            ToGuest(l => l.Contains("hitres"));
            GuestFrame();
            bool shown = AffectsOf(replica).Contains(Stun);
            guest.ClearMobSyncQueues();
            Use(world.Host); AffectsOf(enemy).Remove(Stun); Ended(enemy, Stun);
            HostAttacks();
            HostFrame(); ToGuest(); GuestFrame();
            Expect("PlacesBeginAgain", shown && played.Count == 1 && Worn(replica) == "" && Threat() == Danger, $"shown={shown} played={played.Count} {Seat}");
        });
        Case("PlacesBeginAgain", () =>
        {
            // The ticket ends when nothing waits any more, only the keyframe behind the answer is missing.
            Begin();
            Use(world.Client);
            Hit(Swing(20), replica); Affect(replica, Stun, 3);
            ToHost(); HostFrame();
            ToGuest(l => l.Contains("hitres"));
            GuestFrame();
            bool waits = AnyHold;
            Use(world.Client); Admit(world.Client, 2);
            SweepAt(Stopwatch.GetTimestamp());
            Expect("PlacesBeginAgain", waits && !AnyHold, $"waits={waits} and in the next ticket={AnyHold}");
        });
        Case("AttackCueAfterVerdictPlayed", () =>
        {
            Link(30);
            played.Clear();
            OnGuest(() => { GuestHits(20); Affect(replica, Stun, .2); });
            Run(20);
            HostAttacks("@oldexec:slash");
            Run(4);
            Expect("AttackCueAfterVerdictPlayed", played.SequenceEqual(new[] { "@oldexec:slash" }) && Threat() == Danger, "played=" + string.Join(",", played) + " " + Threat());
        });
        foreach (int id in new[] { Stun, Freeze, Stone })
            Case("ContactWhileFrozen", () =>
            {
                Link(120);
                string calm = Threat();
                OnGuest(() => { GuestHits(20); Affect(replica, id, 1); });
                Run(3);
                string held = Threat();
                Run(120);
                Expect("ContactWhileFrozen", calm == Danger && held == Tame && Threat() == Danger, $"affect {id}: {held}, 2 s later {Threat()}");
            });
        Case("ParriedEnemyIsTame", () =>
        {
            Link(120);
            played.Clear();
            OnGuest(() => Parry(world.Client, replica));
            Run(2);
            HostAttacks();
            Run(3);
            string held = Threat();
            Run(12);
            Expect("ParriedEnemyIsTame", held == Tame && played.Count == 0 && AffectsOf(enemy).Contains(Stun), $"{held} played={string.Join(",", played)} {Seat}");
        });
        Case("AttackAnimWaits", () =>
        {
            // The host's enemy begins its blow before the stun reaches it. The stunned replica does not show that.
            foreach (int id in new[] { Stun, Root })
            {
                Link(120);
                anims.Clear();
                OnGuest(() => { GuestHits(20); Affect(replica, id, 2); });
                Run(3);
                Anim(world.Client, "slash~0~1");
                Ms("ApplyClientAnimationStateBeforeUpdate", replica);
                int shown = anims.Count;
                Run(12);
                Anim(world.Client, "stun~0~1");
                Ms("ApplyClientAnimationStateBeforeUpdate", replica);
                Expect("AttackAnimWaits", anims.SequenceEqual(id == Stun ? new[] { "stun~0~1" } : new[] { "slash~0~1", "stun~0~1" }) && shown == (id == Stun ? 0 : 1), $"affect {id}: {string.Join(" ", anims)}");
            }
        });
        Case("RootedMobStillAttacks", () =>
        {
            Link(120);
            played.Clear();
            OnGuest(() => { GuestHits(20); Affect(replica, Root, 2); });
            Run(1);
            HostAttacks();
            Run(6);
            Expect("RootedMobStillAttacks", played.Count == 1 && Threat() == Danger, $"played={played.Count} {Threat()}");
        });
        Case("DeniedControlRestoresAttacks", () =>
        {
            Link(60);
            played.Clear();
            AffectsOf(enemy).Add(28);
            OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 3); });
            Run(2);
            string held = Threat();
            Run(12);
            HostAttacks();
            Run(4);
            Expect("DeniedControlRestoresAttacks", held == Tame && Threat() == Danger && played.Count == 1 && Worn(replica) == "", $"{held}, then {Threat()} played={played.Count} {Seat}");
        });
        Case("LostControlRestoresAttacks", () =>
        {
            // The line never arrives. The waiting time is real time, and the affect counts in frames.
            Link(30);
            lose = true;
            OnGuest(() => { GuestHits(20); Affect(replica, Stun, 8); });
            Run(4);
            lose = false;
            string held = Threat();
            SweepAt(Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency);
            Expect("LostControlRestoresAttacks", held == Tame && Threat() == Danger && Worn(replica) == "" && Worn(enemy) == "", $"{held}, then {Threat()} {Seat}");
        });
    }

    // ================= presentation =================
    // The guest is back in the cached room: a new ticket, the registry again, and the host tells everything once more.
    static void ComeBack()
    {
        Use(world.Client);
        foreach (var m in Seats(world.Client).ToArray()) Ms("ObserveMobRegistrationLocked", world.Client.Level, m);
        if (!(bool)Ms("RebuildMobArray", world.Client.Level)!) throw new InvalidOperationException("client registry rebuild rejected");
        Admit(world.Client, 2);
        foreach (var line in world.Host.Sent.Select(l => l.Trim()).Where(l => l.StartsWith("MOBREG|", StringComparison.Ordinal)).ToArray()) Hand(world.Client, line);
        Ms("RunClientIncomingFrameConsume", guest);
        Use(world.Host); Admit(world.Host, 2);
        Ms("QueueInitialMobSync", enemy);
    }
    static void Presentation()
    {
        void Keyframe(string payload) { Use(world.Client); Ms("ApplyAuthoritativeAffectState", world.NetId, replica, payload); }
        Case("OldKeyframeBeforeVerdict", () =>
        {
            // The host's enemy changes while the strike is on its way: the keyframe names only what the host knows.
            Link(120);
            OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 3); });
            Run(1);
            Use(world.Host); Affect(enemy, 12, 5);
            Run(5);
            bool told = AffectsOf(replica).Contains(12), kept = AffectsOf(replica).Contains(Freeze), open = Left() != "0/0";
            Run(20);
            Expect("OldKeyframeBeforeVerdict", told && kept && open && AffectsOf(replica).Contains(Freeze) && clientPayload == "12.23", $"told={told} kept={kept} open={open} keyframe=[{clientPayload}] {Seat}");
        });
        Case("OldKeyframeBesideVerdict", () =>
        {
            // The old keyframe and the answer come in one guest frame, and the new keyframe comes later.
            Link(60);
            OnGuest(() => { GuestHits(20); Affect(replica, Stun, 3); });
            Run(1);
            var strikes = world.Client.Sent.Skip(clientTaken).Concat(toServer.Select(l => l.Line)).ToArray();
            toServer.Clear();
            int from = world.Host.Sent.Count;
            Use(world.Host); Affect(enemy, 12, 5); HostFrame();
            foreach (var line in strikes) if (line.Contains("hit2")) Hand(world.Host, line);
            HostFrame();
            var lines = world.Host.Sent.Skip(from).Select(l => l.Trim()).Where(l => !IsMove(l)).ToList();
            int answer = lines.FindIndex(l => l.Contains("hitres|2|"));
            Use(world.Client);
            foreach (var line in lines.Take(answer + 1)) Hand(world.Client, line);
            Ms("RunClientIncomingFrameConsume", guest);
            bool first = AffectsOf(replica).IsSupersetOf(new[] { 12, Stun });
            foreach (var line in lines.Skip(answer + 1)) Hand(world.Client, line);
            Ms("RunClientIncomingFrameConsume", guest);
            serverTaken = world.Host.Sent.Count;
            bool then = AffectsOf(replica).IsSupersetOf(new[] { 12, Stun }) && clientPayload == "8.12";
            Run(200);
            Expect("OldKeyframeBesideVerdict", answer > 0 && first && then && Worn(replica) == "" && Worn(enemy) == "", $"lines={lines.Count} answer at {answer} beside={first} then={then}, at the end {Seat}");
        });
        Case("KeyframeAfterVerdict", () =>
        {
            // Only the host's enemy withstands the effect. Its keyframe reads like the last one, and still takes the guest's away.
            Link(60);
            Fields<double>.Set(enemy, 1, "resist8");
            OnGuest(() => { GuestHits(20); Affect(replica, Stun, 5); });
            Run(3);
            bool shown = AffectsOf(replica).Contains(Stun);
            Run(12);
            Expect("KeyframeAfterVerdict", shown && Outcomes().Last() == "hit" && Worn(replica) == "", $"shown={shown} {Seat}");
        });
        Case("DeniedRemoved", () =>
        {
            Link(60);
            AffectsOf(enemy).Add(28);
            OnGuest(() => { GuestHits(20); foreach (int id in controls) Affect(replica, id, 5); });
            Run(12);
            // The enemy was never frozen, so it does not stumble like a thawed one either.
            Expect("DeniedRemoved", Outcomes().Last() == "none" && Worn(replica) == "" && !AffectsOf(replica).Contains(133), Seat + " " + string.Join(",", AffectsOf(replica)));
        });
        Case("DeniedButHostHasIt", () =>
        {
            Link(60);
            Use(world.Host); Affect(enemy, Stun, 2);
            Run(8);
            bool told = AffectsOf(replica).Contains(Stun);
            AffectsOf(enemy).Add(28);
            OnGuest(() => { GuestHits(20); Affect(replica, Stun, 5); Affect(replica, Freeze, 5); });
            Run(12);
            Expect("DeniedButHostHasIt", told && Outcomes().Last() == "none" && AffectsOf(replica).Contains(Stun) && !AffectsOf(replica).Contains(Freeze), $"told={told} {Seat}");
            Run(120);
            Expect("DeniedButHostHasIt", Worn(replica) == "" && Worn(enemy) == "", "the host's stun ends on both seats, " + Seat);
        });
        Case("DeniedWhileNextIsOpen", () =>
        {
            // The first stun is refused while a second one still waits for its answer.
            Begin();
            void Stuns() { Use(world.Client); Hit(Swing(20), replica); Affect(replica, Stun, 3); }
            Stuns();
            ToHost();
            AffectsOf(enemy).Add(28); HostFrame(); AffectsOf(enemy).Remove(28);
            Stuns();
            ToGuest(l => l.Contains("hitres")); GuestFrame();
            bool refused = Answered("2:none"), kept = AffectsOf(replica).Contains(Stun), tame = Threat() == Tame;
            Round();
            Expect("DeniedWhileNextIsOpen", refused && kept && tame && Answered("2:20>80") && Worn(enemy) == "8=3" && AffectsOf(replica).Contains(Stun) && Threat() == Danger, $"refused={refused} kept={kept} tame={tame} {Seat}");
        });
        Case("Expired", () =>
        {
            Link(30);
            lose = true;
            OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 9); });
            Run(4);
            lose = false;
            Use(world.Client);
            SweepAt(Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2);
            bool early = AffectsOf(replica).Contains(Freeze);
            SweepAt(Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency);
            Expect("Expired", early && !AffectsOf(replica).Contains(Freeze), $"waiting={early} {Seat}");
        });
        Case("LateStrikeControls", () =>
        {
            // The line arrives after the guest has given up. The host's enemy is stunned then, and his keyframe shows it.
            Link(30);
            guestDelay = 1500;
            OnGuest(() => { GuestHits(20); Affect(replica, Stun, 2); });
            Run(60);
            SweepAt(Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency);
            bool gone = Worn(replica) == "";
            Run(45);
            bool back = AffectsOf(replica).Contains(Stun) && AffectsOf(enemy).Contains(Stun);
            Run(150);
            Expect("LateStrikeControls", gone && back && Worn(replica) == "" && Worn(enemy) == "", $"gone={gone} back={back}, at the end {Seat}");
        });
        foreach (int id in controls)
            Case("EndsTogether", () =>
            {
                // The guest's enemy is free when the host's is, half a round trip later. Without the frame of the strike and of the keyframe.
                Link(120);
                OnGuest(() => { GuestHits(20); Affect(replica, id, 1.5); });
                double host = 0, client = 0;
                Run(20);
                Run(160, () => { if (AffectsOf(enemy).Contains(id)) host = simNow; if (AffectsOf(replica).Contains(id)) client = simNow; });
                Expect("EndsTogether", host > 0 && client - host is >= 40 and <= 140 && Worn(replica) == "" && Worn(enemy) == "", $"affect {id}: the guest's ends {client - host:0} ms after the host's, {Seat}");
            });
        Case("HostExpiryClearsGuest", () =>
        {
            Link(120);
            OnHost(() => Affect(enemy, Freeze, 2));
            Run(30);
            bool shown = AffectsOf(replica).Contains(Freeze);
            Run(130);
            Expect("HostExpiryClearsGuest", shown && !AffectsOf(replica).Contains(Freeze) && !AffectsOf(enemy).Contains(Freeze), $"shown={shown} {Seat}");
        });
        Case("InstalledControlEnds", () =>
        {
            // The keyframe that would take the host's effect away never comes: the host is gone, or he plays in another room.
            foreach (int id in controls)
            {
                Link(30);
                OnHost(() => Affect(enemy, id, 3));
                Run(10);
                bool shown = AffectsOf(replica).Contains(id);
                Use(world.Client);
                for (int i = 0; i < 721; i++) Age(world.Client, 1);
                Expect("InstalledControlEnds", shown && !AffectsOf(replica).Contains(id), $"affect {id} shown={shown}, after 12 s without the host guest [{Worn(replica)}]");
            }
        });
        Case("TheLongerOneShows", () =>
        {
            // The guest stuns for half a second and the host for three, or the other way round.
            foreach (var (own, his) in new[] { (.5, 3.0), (3.0, .5) })
            {
                Link(30);
                OnGuest(() => { GuestHits(20); Affect(replica, Stun, own); });
                OnHost(() => Affect(enemy, Stun, his));
                Run(1);
                bool always = true;
                Run(150, () => always &= AffectsOf(replica).Contains(Stun));
                bool host = AffectsOf(enemy).Contains(Stun);
                Run(60);
                Expect("TheLongerOneShows", always && host && Worn(replica) == "" && Worn(enemy) == "", $"guest {own} s, host {his} s: without a gap={always} host after 2.5 s={host} {Seat}");
            }
        });
        Case("LongerThanTheLease", () =>
        {
            // The game or a script holds the host's enemy for longer than the guest trusts one keyframe.
            foreach (int id in controls)
            {
                Link(30);
                OnHost(() => Affect(enemy, id, 20));
                Run(12);
                bool always = true;
                Run(1100, () => always &= AffectsOf(replica).Contains(id));
                Run(180);
                Expect("LongerThanTheLease", always && Worn(replica) == "" && Worn(enemy) == "", $"affect {id} without a gap={always} {Seat}");
            }
        });
        Case("BrokenIceStaysBroken", () =>
        {
            // A freeze and a quick blow behind it. The keyframe of the freeze arrives when the guest has already broken the ice.
            foreach (bool own in new[] { true, false })
            {
                Link(120);
                if (own) OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 4); });
                else { OnHost(() => Affect(enemy, Freeze, 4)); Run(20); }
                Run(4);
                bool frozen = AffectsOf(replica).Contains(Freeze);
                OnGuest(() => GuestHits(20));
                if (!own) OnHost(() => Affect(enemy, 12, 3));
                Run(1);
                bool again = false;
                Run(60, () => again |= AffectsOf(replica).Contains(Freeze));
                Expect("BrokenIceStaysBroken", frozen && !again && !AffectsOf(enemy).Contains(Freeze), $"his own={own} frozen={frozen} again={again} {Seat}");
            }
        });
        Case("LostBlowKeepsTheIce", () =>
        {
            // The guest has broken the host's ice, but his blow never arrives. When he gives it up, the next keyframe shows the ice again.
            Link(30);
            OnHost(() => Affect(enemy, Freeze, 6));
            Run(12);
            lose = true;
            OnGuest(() => GuestHits(20));
            Run(4);
            lose = false;
            bool broken = !AffectsOf(replica).Contains(Freeze);
            Run(70);
            bool waits = !AffectsOf(replica).Contains(Freeze);
            SweepAt(Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency);
            Run(70);
            Expect("LostBlowKeepsTheIce", broken && waits && AffectsOf(replica).Contains(Freeze) && AffectsOf(enemy).Contains(Freeze), $"broken={broken} waits={waits} {Seat}");
        });
        Case("Rebind", () =>
        {
            Begin();
            Use(world.Client);
            Hit(Swing(20), replica); Affect(replica, Freeze, 3);
            string held = Threat();
            Ms("TryRebindTrackedMobSyncIdLocked", replica, world.NetId);
            string after = Threat();
            Round();
            bool host = AffectsOf(enemy).Contains(Freeze);
            Round();
            Expect("Rebind", held == Tame && after == Danger && host && AffectsOf(replica).Contains(Freeze), $"{held}, then {after}, the strike still counts, {Seat}");
        });
        Case("Reconnect", () =>
        {
            Begin();
            Use(world.Client);
            Hit(Swing(20), replica); Affect(replica, Freeze, 3);
            string held = Threat();
            ToHost(_ => false);
            Use(world.Client); Admit(world.Client, 2);
            GuestFrame();
            string after = Threat();
            // The first full keyframe of the new ticket reads like the last one of the old.
            Use(world.Host); Admit(world.Host, 2); Ms("QueueInitialMobSync", enemy); Ms("FlushHostDirtyMobQueue", server);
            ToGuest(); GuestFrame();
            Expect("Reconnect", held == Tame && after == Danger && !AffectsOf(replica).Contains(Freeze) && Left(replica, Stun) <= 36 && Worn(enemy) == "", $"{held}, then {after}, {Seat}");
        });
        // Before the next ticket the strikes keep their places in the ring for their numbers. A cut forgets them too.
        foreach (var (what, cut) in new (string, Action)[] {
            ("a restart, and no new ticket yet", () => { Close(); SweepAt(Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency); }),
            ("the level is gone", () => Ms("Hook_Level_onDispose", (dc.pr.Hook_Level.orig_onDispose)(_ => { }), world.Client.Level)),
            ("the connection is gone", () =>
            {
                session.GetProperty("NetRef", Any)!.SetValue(null, null);
                Route<dc.Hook_Boot.hook_update>("Hook_Boot.update")!((_, _) => { }, null!, 1);
            }) })
            Case("CutEndsGuard", () =>
            {
                Link(120);
                OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 3); });
                Run(1);
                string held = Threat();
                Use(world.Client); cut();
                string after = Threat();
                bool waits = AnyHold;
                for (int i = 0; i < 240; i++) Age(world.Client, 1);
                Expect("CutEndsGuard", held == Tame && after == Danger && waits == what.StartsWith("a restart", StringComparison.Ordinal) && Worn(replica) == "", $"{what}: {held}, then {after} waits={waits}, after 4 s without the host guest [{Worn(replica)}]");
            });
        foreach (bool arrived in new[] { true, false })
            Case("GuestLeavesTheRoom", () =>
            {
                // He takes a door into a side room and comes back. The cached room keeps its actors, and the registry is built again
                // (CoopSyncFixes.ReconcileActiveBranch). His strike has arrived in front of that, or it is lost with the ticket.
                Link(60);
                OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 4); });
                Run(arrived ? 12 : 1);
                bool frozen = AffectsOf(enemy).Contains(Freeze);
                string held = Threat();
                Use(world.Client); Ms("ClearTrackingForLevelChange");
                string away = Threat();
                bool waits = AnyHold;
                toServer.Clear(); toClient.Clear();
                for (int i = 0; i < 30; i++) { Age(world.Host, 1); Age(world.Client, 1); }
                ComeBack();
                Run(12);
                bool told = AffectsOf(replica).Contains(Freeze);
                string back = Threat();
                Run(240);
                Expect("GuestLeavesTheRoom", frozen == arrived && held == (arrived ? Danger : Tame) && away == Danger && !waits && told == arrived && back == Danger && NetIdOf(replica) > 0 && Worn(replica) == "" && Worn(enemy) == "",
                    $"arrived={arrived} {held}, away {away} waits={waits}, back {back} frozen={told}, id={NetIdOf(replica)}, at the end {Seat}");
            });
        foreach (bool arrived in new[] { true, false })
            Case("HostLeavesTheRoom", () =>
            {
                // His registry of this room is gone and its enemies stand still. No keyframe comes any more, and what is under way
                // belongs to a ticket that has ended.
                Link(60);
                OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 9); });
                Run(arrived ? 12 : 1);
                string held = Threat();
                bool shown = AffectsOf(replica).Contains(Freeze);
                Use(world.Host); Ms("ClearTrackingForLevelChange");
                hostAway = lose = true;
                toServer.Clear();
                Run(12);
                SweepAt(Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency);
                string after = Threat();
                Run(720);
                bool ice = AffectsOf(replica).Contains(Freeze);
                Run(48); // the thawed one stumbles
                lose = false;
                Expect("HostLeavesTheRoom", shown && held == (arrived ? Danger : Tame) && after == Danger && !ice && Worn(replica) == "", $"arrived={arrived} {held}, then {after}, ice after 12 s={ice}, then guest [{Worn(replica)}] answers={string.Join(" ", Outcomes())}");
            });
        Case("DeathClears", () =>
        {
            Link(60);
            OnGuest(() => { GuestHits(20); Affect(replica, Stun, 3); });
            Run(1);
            Use(world.Host); Hit(Swing(200_000, null, world.Host.Hero), enemy);
            Run(12);
            Use(world.Client);
            bool any = AnyHold;
            Expect("DeathClears", replica.onDieDone && !any && Outcomes().Last() == "gone", $"anything left={any}");
        });
        Case("DownedGuest", () =>
        {
            // The guest dies right after his strike. The effect runs out on both seats by its own time.
            Link(120);
            OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 2); });
            Run(1);
            world.Client.Hero.life = 0; world.Host.Partner.life = 0;
            Run(20);
            bool applied = AffectsOf(enemy).Contains(Freeze) || Outcomes().Last() != "hit";
            Run(240);
            Expect("DownedGuest", applied && Worn(enemy) == "" && Worn(replica) == "", $"answers={string.Join(" ", Outcomes())} {Seat}");
        });
        Case("HostPaused", () =>
        {
            // His level stands still, and so does the effect on his enemy. It ends a little after he has come back.
            Link(30);
            OnGuest(() => { GuestHits(20); Affect(replica, Stun, 1); });
            Run(6);
            double left = Left(enemy, Stun);
            hostTime = _ => 0;
            for (int i = 0; i < 240; i++) { Use(world.Client); GuestTick(1); }
            double stopped = Left(enemy, Stun);
            hostTime = _ => 1; hostAt = guestAt = runEnd;
            Run(90);
            Expect("HostPaused", left > 30 && stopped == left && Worn(enemy) == "" && Worn(replica) == "", $"left={left:0} stopped={stopped:0} {Seat}");
        });
    }

    // A fight in which every second strike stuns. The strikes, the answers, the questions of the enemy's touch and the check of a
    // keyframe cost nothing.
    static void ControlAllocations() => Case("CcNoAllocations", () =>
    {
        const int Warm = 256, Frames = 1024;
        Begin(hp: 1_000_000);
        var strikes = Mod.GetType(ms.Namespace + ".GuestStrikes")!;
        Strike(1); Round();
        var terms = strikes.GetMethod("Terms", Any)!;
        var record = strikes.GetMethods(Any).Single(m => m.Name == "Record" && m.GetParameters().Length == 9);
        var fight = (Action)typeof(PetDamageChecks).GetMethod(nameof(Recording), Static)!.MakeGenericMethod(terms.ReturnType).Invoke(null, new object[] { record, terms })!;
        var answers = Enumerable.Range(0, Warm + Frames).Select(frame => ReadVerdicts("MOBEVENT|" + string.Join(";", Enumerable.Range(1, 8).Select(n =>
            $"{world.NetId},252,168,1,{Generation},Zombie|Zombie\u00A7hitres|2|{1 + frame * 8 + n}|hit|1|0|999999|1")))).ToArray();
        var claim = strikes.GetMethod("Claim", Any)!.CreateDelegate<Action<long, Mob, bool>>();
        var take = strikes.GetMethod("TakeControl", Any)!.CreateDelegate<Action<Mob, int, double>>();
        var settle = strikes.GetMethod("Settle", Any)!.CreateDelegate<Action<NetNode, List<NetNode.MobHit>>>();
        var drain = strikes.GetMethod("Drain", Any)!.CreateDelegate<Action<NetNode>>();
        var held = strikes.GetMethod("Controls", Any)!.CreateDelegate<Func<Mob, long, bool>>();
        var batch = FieldOf(typeof(NetNode), "_mobHits").GetValue(guest)!;
        var clear = batch.GetType().GetMethod("Clear", Inst)!.CreateDelegate<Action>(batch);
        Use(world.Client);
        AffectsOf(replica).Add(Stun);
        int frame = 0, tame = 0;
        long first = (long)strikes.GetField("s_next", Any)!.GetValue(null)!;
        void Frame()
        {
            fight();
            for (int i = 0; i < 8; i++) claim(first + frame * 8 + i, replica, false);
            take(replica, Stun, 1.5);
            if (held(replica, long.MaxValue)) tame++;
            drain(guest);
            clear();
            if (held(replica, long.MaxValue)) tame++;
            settle(guest, answers[frame++]);
            if (!held(replica, long.MaxValue)) tame++;
            // The effect stays on the actor, so that nothing native has to run.
            AffectsOf(replica).Add(Stun);
        }
        for (int i = 0; i < Warm; i++) Frame();
        tame = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Frames; i++) Frame();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Expect("CcNoAllocations", bytes == 0 && tame == 3 * Frames, $"bytes={bytes} guard answers={tame} of {3 * Frames}");
    });

    static void InstallControl()
    {
        FieldsOn(typeof(Entity), "cd");
        FieldsOn(typeof(RootTrap), "victim");
        FieldsOn(typeof(Cooldown), "fastCheck baseFps");
        FieldsOn(typeof(CdInst), "frames");
        FieldsOn(typeof(Door), "broken _closed lastHitDir");
        Replace(typeof(Door).GetMethod("onDie", Inst | BindingFlags.DeclaredOnly), nameof(DoorDies));
        Replace(typeof(IntMap).GetMethod("exists", new[] { typeof(int) }), nameof(MapExists));
        Replace(typeof(IntMap).GetMethod("get", new[] { typeof(int) }), nameof(MapGet));
        Replace(typeof(Entity).GetMethod("getAffectResist"), nameof(AffectResist));
        Replace(ms.GetMethod("ProcessClientMobAttackIntent", Any), nameof(Plays));
        Replace(ms.GetMethod("ApplyAnimPayload", Any), nameof(Animates));
        patches.Patch(ms.GetMethod("ApplyIncomingHostMobAttacks", Any), new HarmonyMethod(typeof(PetDamageChecks), nameof(Fences)));
        if (Mod.GetType(ms.Namespace + ".HostStrikes")?.GetMethod("Control", Any) is { } control)
            patches.Patch(control, transpiler: new HarmonyMethod(typeof(PetDamageChecks), nameof(RouteControls)));
        if (Mod.GetType(ms.Namespace + ".GuestStrikes")?.GetMethod("Wake", Any) is { } wake)
            patches.Patch(wake, transpiler: new HarmonyMethod(typeof(PetDamageChecks), nameof(RouteWoken)));
        timedSet = Affect;
        timeReset = Reset;
        affectEnds = Ended;
        iceBroken = m => Ended(m, Freeze);
        onFrame = Age;
    }

    // A frozen enemy keeps the clip of its leap (onAffectChange #1080 changes none), and the player can have the vertical sync on.
    static readonly (string, bool, bool)[] Poses = { ("", false, false), (" with the clip of a leap", true, false), (" with vertical sync", false, true) };
    static bool leapClip;
    static bool LeapClip(ref bool __result) { __result = leapClip; return !leapClip; }
    static IDisposable Pose(bool clip, bool setting) { leapClip = clip; MultiplayerSettingsStorage.SyncVerticalPosition = setting; return new PoseEnd(); }
    sealed class PoseEnd : IDisposable { public void Dispose() { leapClip = false; MultiplayerSettingsStorage.SyncVerticalPosition = false; } }

    public static int CcIntentTests()
    {
        Install();
        InstallOwnership();
        InstallVerdicts();
        InstallImpulse();
        InstallControl();
        Replace(ms.GetMethod("IsJumpLikeAnimPayload", Any), nameof(LeapClip));
        popNumber = PopNumber;
        Captures();
        HostControl();
        NoHitBack();
        Presentation();
        ControlAllocations();
        Console.WriteLine($"CcIntent mask={(mask ? "on" : "off")} cases={passed + failed} failures={failed}");
        return failed;
    }
}
