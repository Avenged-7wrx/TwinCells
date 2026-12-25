// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using dc.en;
using HarmonyLib;
using Entity = dc.Entity;

// PetDamage supplies the two registered peers, network queues, native damage and death.
// Stub the VM's target setters, sensors and skill state. Run the DLL's own selector,
// cooldown, threat comparison, wake pass, level reset and registry cleanup.
public static partial class PetDamageChecks
{
    static bool locked, charging, down, detect;
    static Entity? replayTarget;
    static void NativeTurn(Mob __0)
    {
        if (replayTarget != null) __0.aTarget = replayTarget;
    }
    static int writes, nativeThreat, underLock;
    static readonly List<Mob> visits = new();
    static object Value(string key) => FieldOf(ms, key).GetValue(null)!;
    static int Generation => (int)Value("s_levelIdentityToken");
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool Locked(ref bool __result) { __result = locked; return false; }
    static bool Down(ref bool __result) { __result = down; return false; }
    static bool Detect(ref bool __result) { __result = detect; return false; }
    static bool Charging(ref bool __result, ref string __1)
    {
        __result = charging;
        __1 = charging ? "shoot" : "";
        return false;
    }
    static bool SetTarget(Mob __instance, Entity __0)
    {
        writes++;
        __instance.aTarget = __0;
        return false;
    }
    static bool SetNemesis(Mob __instance, Entity __0) { __instance.nemesisTarget = __0; return false; }
    // The ref-like addThreat overload has no detourable managed body. Count attempts
    // at its call site, leaving all conditions in the compiled refresh intact.
    static void AddThreat(Mob m, Entity e, double amount, HaxeProxy.Runtime.Ref<double> max) => nativeThreat++;
    static void UpdateThreat(Mob m) => nativeThreat++;
    static IEnumerable<CodeInstruction> ObserveCalls(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var op in instructions)
        {
            if (op.operand is MethodInfo method && method.DeclaringType == typeof(Mob) &&
                method.Name is "addThreat" or "updateThreat")
            {
                op.opcode = System.Reflection.Emit.OpCodes.Call;
                op.operand = typeof(PetDamageChecks).GetMethod(method.Name == "addThreat" ? nameof(AddThreat) : nameof(UpdateThreat), Static)!;
            }
            yield return op;
        }
    }
    static bool IsBoss(Mob __0, ref bool __result) { __result = __0 is dc.en.mob.boss.Behemoth; return false; }
    static void Visit(Mob __0)
    {
        visits.Add(__0);
        if (Monitor.IsEntered(Value("Sync"))) underLock++;
    }
    static World Room()
    {
        locked = charging = down = detect = false;
        var w = NewWorld();
        Use(w.Host);
        w.Host.Partner.life = w.Host.Partner.maxLife = 100;
        w.Host.Partner._targetable = w.Host.Hero._targetable = true;
        w.Host.Partner.cx = EnemyCx + 10;
        w.Host.Partner.cy = EnemyCy;
        w.Host.Hero.cx = EnemyCx - 1;
        w.Host.Hero.cy = EnemyCy;
        writes = 0;
        visits.Clear();
        return w;
    }
    static void Scan(World w)
    {
        visits.Clear();
        Ms("RunHostRemotePlayerActivationPass", w.Host.Net);
    }
    static void Assign(Mob m) => Ms("TryAssignHostAttackTarget", m);
    static void Refresh(Mob m, int damage, int user = 2)
    {
        // Run the same scenarios against the unmodified five-argument baseline.
        const string method = "TryApplyHostMobHitCombatRefresh";
        if (ms.GetMethod(method, Static)!.GetParameters().Length == 5)
            Ms(method, m, user, m.life + damage, m.life, true);
        else
            Ms(method, m, user, m.life + damage, m.life, true, m.aTarget);
    }
    static void Batch(World w, params NetNode.MobHit[] rows) => Invoke(ms.GetMethods(Static).Single(x => x.Name == "ApplyIncomingMobHits" && x.GetParameters().Length == 4),
            null, rows, 0, rows.Length, false);
    static NetNode.MobHit Row(World w, int damage, int sender = 2, int? generation = null) =>
        new(sender, w.NetId, 100, 252, 168, "Zombie|Zombie", generation ?? Generation, damage);

    static void HostScore(World w, double score)
    {
        var threat = Blank<MobThreat>();
        threat.e = w.Host.Hero;
        threat.score = score;
        var list = Blank<dc.hl.types.ArrayObj>();
        Fields<List<object>>.Set(list, new(){threat}, "items");
        Fields<int>.Set(list, 1, "length");
        w.HostEnemy.threatList = list;
        w.HostEnemy.nemesisTarget = w.HostEnemy.aTarget = w.Host.Hero;
    }
    static long now = Stopwatch.GetTimestamp();
    static string Flush()
    {
        var lines = new List<string>();
        now += 6 * Stopwatch.Frequency;
        Mod.GetType("TwinCells.Diagnostics.PerfCounters", true)!.GetMethod("TryFlush", Static)!
            .Invoke(null, new object[]{(Action<string>)lines.Add, "host", now});
        var line = lines.FirstOrDefault(l => l.Contains("g=MOB_AGGRO ")) ?? "";
        Console.WriteLine(line);
        return line;
    }
    static void Ranged()
    {
        var w = Room();
        var m = w.HostEnemy;
        Scan(w);
        Check(visits.Contains(m) && m.aTarget == null, "outside cone and proximity", $"visits={visits.Count}");
        Use(w.Client);
        Hit(CreateFromHero(w.Client.Hero, 20), w.Replica);
        FlushStrikes(w.Client);
        var lines = Deliver(w.Client, w.Host);
        Frame(w.Host);
        Check(m.life == 80 && Plain(lines).SequenceEqual(new[] { "20" }) && m.aTarget == null,
            "accepted guest replay, no setter inside damage", $"hp={m.life} writes={writes}");
        Scan(w);
        Check(m.aTarget == w.Host.Partner && m.nemesisTarget == w.Host.Partner && writes == 1,
            "first host pass at +0F", $"writes={writes}");
        for (int i = 1; i <= 120; i++) { w.Host.Level.ftime++; Assign(m); }
        Check(writes == 1 && m.aTarget == w.Host.Partner, "two seconds without repeated assignment", $"writes={writes}");
        var log = Flush();
        Check(log.Contains("hitSwitches=1 ") && log.Contains("hitSwitchFMax=0") && log.Contains("flips=0"),
            "zero-frame acquisition is not a flip", log);
    }
    static void Challenge()
    {
        var w = Room();
        var m = w.HostEnemy;
        HostScore(w, 20);
        Batch(w, Row(w, 10), Row(w, 10));
        Scan(w);
        Check(m.life == 80 && m.aTarget == w.Host.Hero && writes == 0,
            "batch 100 -> 90 -> 80 scores 20, not 30", $"hp={m.life} writes={writes}");
        Refresh(m, 4);
        Assign(m);
        Check(m.aTarget == w.Host.Hero, "20 percent margin is strict", "24 vs 20");
        Refresh(m, 1);
        Assign(m);
        Check(m.aTarget == w.Host.Partner && writes == 1 && m.threatList.length == 1 &&
            ((MobThreat)m.threatList.getDyn(0)).score == 20, "larger challenge wins without native write", "25 vs 20");
        Flush();

        // The strike's own HP counts, not what it set off on the host (17 would win against 14).
        w = Room(); m = w.HostEnemy;
        HostScore(w, 14);
        insideBefore = x => { insideBefore = null; Hit(CreateFromHero(w.Host.Hero, 7), x); };
        Batch(w, Row(w, 10));
        insideBefore = null;
        Assign(m);
        Check(m.life == 83 && m.aTarget == w.Host.Hero && writes == 0, "a host strike inside the replay is not the guest's threat", $"hp={m.life} writes={writes}");
        Flush();

        // The game prevents the death that the guest's strike would have caused. His fight goes on.
        w = Room(); m = w.HostEnemy;
        HostScore(w, 70);
        Batch(w, Row(w, 40));
        preventDeath = x => { preventDeath = null; x.life = 60; };
        Batch(w, Row(w, 150));
        preventDeath = null;
        Assign(m);
        Check(m.life == 60 && m.aTarget == w.Host.Partner && writes == 1, "a prevented death keeps 40 and 60 against 70", $"hp={m.life} writes={writes}");
        Flush();

        w = Room(); m = w.HostEnemy;
        detect = true;
        Assign(m);
        Check(m.aTarget == w.Host.Hero, "nearer hero acquired", $"writes={writes} target={m.aTarget?.GetType().Name}");
        w.Host.Level.ftime++;
        Refresh(m, 40);
        for (int i = 1; i < 45; i++) { w.Host.Level.ftime = 100 + i; Assign(m); }
        Check(m.aTarget == w.Host.Hero && writes == 1, "no viable flip through +44F", $"writes={writes}");
        w.Host.Level.ftime++;
        Assign(m);
        Check(m.aTarget == w.Host.Partner && writes == 2, "one viable switch at +45F", $"writes={writes}");
        var log = Flush();
        Check(log.Contains("hitSwitchFMax=44") && log.Contains("flips=1"), "delay and flip measured", log);
    }
    static void Invalid()
    {
        var w = Room();
        var m = w.HostEnemy;
        detect = true;
        Assign(m);
        detect = false;
        w.Host.Hero.cx = 100;
        w.Host.Partner.cx = EnemyCx + 2;
        w.Host.Level.ftime++;
        Assign(m);
        Check(m.aTarget == w.Host.Hero, "range loss alone has no exemption", $"writes={writes}");
        m.aTarget = null!;
        Assign(m);
        Check(m.aTarget == null, "null is not hard invalid", $"writes={writes}");
        m.aTarget = w.Host.Hero;
        w.Host.Hero.destroyed = true;
        Assign(m);
        Check(m.aTarget == w.Host.Partner && writes == 2, "hard invalid immediate", $"writes={writes}");
        m.aTarget = w.Host.Hero; // native setter restores the stale reference
        w.Host.Level.ftime++;
        Assign(m);
        Check(writes == 2 && m.aTarget == w.Host.Hero, "exemption consumed once", $"writes={writes}");
        w.Host.Level.ftime = 146;
        Assign(m);
        Check(writes == 3 && m.aTarget == w.Host.Partner, "cooldown restarts on exemption", $"writes={writes}");
    }
    static void Reacquire()
    {
        var w = Room();
        var m = w.HostEnemy;
        m.nemesisTarget = w.Host.Partner;
        Refresh(m, 10);
        Scan(w);
        Check(m.aTarget == w.Host.Partner, "matching nemesis does not compete with itself", $"writes={writes}");

        w = Room(); m = w.HostEnemy;
        HostScore(w, 10);
        Refresh(m, 3);
        w.Host.Level.ftime += 119;
        charging = true;
        Refresh(m, 15);
        Scan(w);
        charging = false;
        w.Host.Level.ftime += 2;
        Scan(w);
        Check(m.aTarget == w.Host.Partner && writes == 1, "recent hit survives end of charge", $"writes={writes}");

        w = Room(); m = w.HostEnemy;
        Refresh(m, 10);
        w.Host.Level.ftime += 121;
        Scan(w);
        Check(m.aTarget == null, "stale hit expires", $"writes={writes}");
        Flush();

        w = Room(); m = w.HostEnemy;
        replayTarget = w.Host.Partner;
        Batch(w, Row(w, 10));
        replayTarget = null;
        Scan(w);
        Batch(w, Row(w, 10)); // already facing the hitter
        Scan(w);
        string log = Flush();
        Check(m.life == 80 && writes == 0 && m.aTarget == w.Host.Partner && log.Contains("hits=2 ") &&
            log.Contains("hitSwitches=1 ") && log.Contains("hitSwitchFMax=0"), "native acquisition counted once", log);
    }
    static void TwoGuests()
    {
        var w = Room();
        var m = w.HostEnemy;
        var second = Blank<DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing>();
        second._level = w.Host.Level;
        second._team = w.Host.TeamHero;
        second.life = 100;
        second._targetable = true;
        second.cx = EnemyCx + 50;
        second.cy = EnemyCy;
        DeadCellsMultiplayerMod.ModEntry.clients[1] = second;
        DeadCellsMultiplayerMod.ModEntry.clientIds[1] = 3;
        Refresh(m, 10);
        Refresh(m, 11, 3);
        Scan(w);
        Check(m.aTarget == w.Host.Partner, "out-of-range stronger attacker does not mask nearby guest", $"writes={writes}");
        second.cx = EnemyCx + 9;
        w.Host.Level.ftime += 45;
        Assign(m);
        Check(m.aTarget == w.Host.Partner, "guest score retained against another guest", "11 vs 10");
        Refresh(m, 2, 3);
        Assign(m);
        Check(m.aTarget == second && writes == 2, "independent guest scores", "13 vs 10");
    }
    static void Guards()
    {
        foreach (var guard in new[]{"queue","charging","lock","down","dead guest","off level","boss","part"})
        {
            var w = Room();
            var m = w.HostEnemy;
            if (guard is "boss" or "part")
            {
                m = NewMob(guard == "boss" ? typeof(dc.en.mob.boss.Behemoth) : typeof(dc.en.mob.boss.giant.Hand),
                    w.Host, w.Host.TeamMob, EnemyCx + 1);
                Ms("AddTrackedMobLocked", m);
            }
            m.nemesisTarget = m.aTarget = w.Host.Hero;
            if (guard == "queue") m.queuedSkill = Blank<Hashlink.Virtuals.virtual_a_data_reqTargetInArea_<dc.tool.skill.MobSkill>>();
            if (guard == "charging") charging = true;
            if (guard == "lock") locked = true;
            if (guard == "down") down = true;
            if (guard == "dead guest") w.Host.Partner.life = 0;
            if (guard == "off level") w.Host.Partner._level = null!;
            Refresh(m, 50);
            Assign(m);
            Check(NetIdOf(m) > 0 && m.aTarget == w.Host.Hero && m.nemesisTarget == w.Host.Hero && writes == 0,
                guard + " preserves both targets", $"writes={writes}");
            if (guard is "boss" or "part")
            {
                detect = true;
                Ms("TryBeginHostTargetSwitch", m);
                w.Host.Hero.destroyed = true;
                Assign(m);
                Check(m.aTarget == w.Host.Hero, guard + " keeps old cooldown", $"writes={writes}");
            }
        }
        var room = Room();
        Batch(room, Row(room, 20, sender: 99), Row(room, 20, generation: Generation + 1));
        Refresh(room.HostEnemy, 0);
        Scan(room);
        Check(room.HostEnemy.life == 100 && writes == 0, "unknown, stale, zero delta", $"writes={writes}");
        Refresh(room.HostEnemy, 20);
        down = true;
        Scan(room);
        Check(writes == 0, "downed after hit", $"writes={writes}");
    }
    static void Priority()
    {
        var w = Room();
        var mobs = (List<Mob>)Value("trackedMobs");
        for (int i = 1; i < 140; i++)
            Ms("AddTrackedMobLocked", NewMob(typeof(dc.en.mob.Zombie), w.Host, w.Host.TeamMob, EnemyCx + i * 3));
        void Draw(Mob m, bool close = false) => Ms("TryApplyHostDrawRequestLocked", m,
            new NetNode.MobDraw(2, NetIdOf(m), close, false, Generation));
        void Start() => FieldOf(ms, "s_hostRemoteActivationCursor").SetValue(null, 0);
        Start();
        if (mobs.Count != 140) throw new InvalidOperationException($"tracked count {mobs.Count}");
        var far = mobs[129];
        far.cx = EnemyCx + 10;
        Draw(far);
        Draw(far);
        Draw(mobs[2]);
        Scan(w);
        Check(visits.FirstOrDefault() == far && visits.Count == 97 && visits.Distinct().Count() == 97 &&
            visits.Contains(mobs[95]) && far.aTarget == w.Host.Partner,
            "interest before 96, duplicates processed once", $"visits={visits.Count}");
        Start();
        Draw(far);
        Scan(w);
        Check(visits.Count == 96 && visits[0] == mobs[0], "refresh is not a new edge", $"visits={visits.Count}");
        Start();
        Draw(far, true);
        Draw(far);
        Scan(w);
        Check(visits.FirstOrDefault() == far, "re-open promotes again", $"visits={visits.Count}");
        Start();
        for (int i = 100; i < 125; i++) Draw(mobs[i]);
        var hit = mobs[135];
        hit.cx = EnemyCx;
        Refresh(hit, 10);
        Scan(w);
        Check(visits.Count == 112 && visits.Take(16).Contains(hit) && visits.Skip(16).SequenceEqual(mobs.Take(96)) &&
            hit.aTarget == w.Host.Partner, "16 cap, hit survives saturated draw burst", $"visits={visits.Count}");
        Scan(w);
        Check(visits.Count == 96 && visits[0] == mobs[96] && underLock == 0,
            "drained, rotation advances, outside Sync", $"visits={visits.Count} locked={underLock}");
    }
    static void Lifetime(bool reset)
    {
        var w = Room();
        var m = w.HostEnemy;
        HostScore(w, 20);
        Refresh(m, 20);
        Assign(m);
        if (reset)
        {
            Ms("ResetMobTrackingStateLocked");
            Ms("ObserveMobRegistrationLocked", w.Host.Level, m);
            Ms("RebuildMobArray", w.Host.Level);
        }
        else
        {
            m.life = 0;
            Ms("Hook_Mob_onDie", NativeOnDie, m);
            Scan(w);
            Check(NetIdOf(m) < 0, "native death unregistered", $"id={NetIdOf(m)}");
            m.life = 100;
            m.onDieDone = false;
            Ms("AddTrackedMobLocked", m);
        }
        HostScore(w, 20);
        Refresh(m, 16);
        Assign(m);
        Check(NetIdOf(m) > 0 && m.aTarget == w.Host.Hero, reset ? "level clears history" : "death clears history",
            $"id={NetIdOf(m)} writes={writes}");
        Refresh(m, 10);
        Assign(m);
        Check(m.aTarget == w.Host.Partner, "fresh history accumulates", $"reset={reset} writes={writes}");
    }
    public static int GuestThreatTests()
    {
        static void Replace(MethodBase? method, string prefix)
        {
            try { PetDamageChecks.Replace(method, prefix); }
            catch (Exception e) { throw new InvalidOperationException($"Stub {method}", e); }
        }
        Install();
        FieldsOn(typeof(Entity), "_targetable");
        FieldsOn(typeof(Mob), "threatList");
        FieldsOn(typeof(MobThreat), "e score");
        Replace(typeof(Entity).GetMethod("isOpponent", Inst), nameof(Yes));
        Replace(typeof(Entity).GetMethod("canBeDetected", Inst), nameof(Yes));
        Replace(typeof(Entity).GetMethod("canBeHitBy", Inst), nameof(Yes));
        Replace(typeof(Hero).GetMethod("canBeHitBy", Inst), nameof(Yes));
        Replace(typeof(Mob).GetMethod("inDetectArea", Inst), nameof(Detect));
        Replace(typeof(Mob).GetMethod("aiLocked", Inst), nameof(Locked));
        Replace(typeof(Mob).GetMethod("setAttackTarget", Inst), nameof(SetTarget));
        Replace(typeof(Mob).GetMethod("setNemesisTarget", Inst), nameof(SetNemesis));
        patches.Patch(ms.GetMethod("TryApplyHostMobHitCombatRefresh", Static)!,
            transpiler: new HarmonyMethod(typeof(PetDamageChecks), nameof(ObserveCalls)));
        Replace(ms.GetMethod("TryGetChargingNewSkillId", Static), nameof(Charging));
        Replace(ms.GetMethod("TryActivateHostMobForRemotePlayer", Static), nameof(Visit));
        patches.Patch(ms.GetMethod("ApplyIncomingDamageIntent", Static)!,
            postfix: new HarmonyMethod(typeof(PetDamageChecks), nameof(NativeTurn)));
        Replace(entryType.GetMethod("HasAnyPlayerDownedForCombat", Static), nameof(Down));
        var boss = Mod.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers", true)!.GetMethod("IsBossMob", Static)!;
        patches.Unpatch(boss, HarmonyPatchType.Prefix, "TwinCells.Offline.PetDamage");
        Replace(boss, nameof(IsBoss));
        Ranged();
        Challenge();
        Invalid();
        Reacquire();
        TwoGuests();
        Guards();
        Priority();
        Lifetime(false);
        Lifetime(true);
        Check(nativeThreat == 0, "no native threat calls", $"calls={nativeThreat}");
        Console.WriteLine($"GuestThreat cases={passed+failed} failures={failed}");
        return failed;
    }
}
