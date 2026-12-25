// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Threading;
using DeadCellsMultiplayerMod;
using dc.en;
using dc.tool;
using dc.tool.skill;
using HarmonyLib;
using HaxeProxy.Runtime;
using Entity = dc.Entity;

// NET13-XFIX2A (audit Y8). What the runtime still has to compile when an enemy attacks for the first time and the first strike of a
// session falls, after the lobby has run its table (SessionPrejit). The two seats and their link are those of Test-CcIntent. A method
// that the fixture itself has patched shows up under a dynamic name and is not counted.
public static partial class PetDamageChecks
{
    // MethodLoadVerbose of the runtime, keyword JIT: one event for each method that has just been compiled.
    sealed class Compiled : EventListener
    {
        internal readonly HashSet<string> Names = new();
        internal volatile bool On;
        long last;
        protected override void OnEventSourceCreated(EventSource source)
        { if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x10); }
        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            Volatile.Write(ref last, Environment.TickCount64);
            if (!On || e.EventName?.StartsWith("MethodLoadVerbose", StringComparison.Ordinal) != true) return;
            if (((uint)e.Payload![5]! >> 7 & 7) > 3) return; // a later tier: compiled again in the background, because it is called often
            var type = (string)e.Payload[6]!;
            if (!type.StartsWith("DeadCellsMultiplayerMod", StringComparison.Ordinal) && !type.StartsWith("TwinCells", StringComparison.Ordinal) && !type.StartsWith("NetNode", StringComparison.Ordinal) && !type.StartsWith("CoopSyncFixes", StringComparison.Ordinal)) return;
            lock (Names) Names.Add(type + "::" + e.Payload![7]);
        }
        // Events come on a thread of their own, in batches.
        internal void Settle() { for (int i = 0; i < 50 && (i < 5 || Environment.TickCount64 - Volatile.Read(ref last) < 200); i++) Thread.Sleep(50); }
    }

    // ---- the enemy's attacks ----
    // The native bodies around the skills of an enemy. Each one goes through the mod's hook, as the game dispatches it.
    static readonly dc.String skillName = Blank<dc.String>();
    static readonly List<string> attacks = new();
    static bool SkillName(object __instance, ref string __result) { if (!ReferenceEquals(__instance, skillName)) return true; __result = "slash"; return false; }
    static bool Always(ref bool __result) { __result = true; return false; }
    static T NamedSkill<T>(Mob owner) where T : class
    {
        if (Fields<T>.Get(owner, "slash") is { } known) return known;
        var skill = SkillOf<T>(owner);
        typeof(T).GetProperty("id")!.SetValue(skill, skillName);
        Fields<T>.Set(owner, skill, "slash");
        return skill;
    }
    static bool OldOf(Mob __instance, ref OldSkill __result) { __result = NamedSkill<OldMobSkill>(__instance); return false; }
    static bool Charging(Mob __instance, ref OldSkill __result) { __result = Fields<OldSkill>.Get(__instance, "charging"); return false; }
    static bool NewOf(Mob __instance, ref Skill __result) { __result = NamedSkill<MobSkill>(__instance); return false; }
    static void Played(Entity mob, string what) => attacks.Add((ReferenceEquals(mob, replica) ? "guest " : "host ") + what);
    static bool Queues(Mob __instance, OldMobSkill __0, bool __1, int? __2) { Ms("Hook_Mob_queueAttack", (Hook_Mob.orig_queueAttack)((m, _, _, _) => Played(m, "queue")), __instance, __0, __1, __2); return false; }
    static bool Prepares(OldMobSkill __instance, bool? __0, int? __1, ref bool __result)
    { __result = (bool)Ms("Hook_OldMobSkill_prepareOnOwnerTarget", (Hook_OldMobSkill.orig_prepareOnOwnerTarget)((s, _, _) => { Played(s.owner, "prepare"); Fields<OldSkill>.Set(s.owner, s, "charging"); return true; }), __instance, __0, __1)!; return false; }
    static bool Executes(OldMobSkill __instance, double? __0) { Ms("Hook_OldMobSkill_execute", (Hook_OldMobSkill.orig_execute)((s, _) => { Fields<OldSkill>.Set(s.owner, null!, "charging"); Played(s.owner, "execute"); }), __instance, __0); return false; }
    static bool ExecutesNew(MobSkill __instance, double? __0) { Ms("Hook_MobSkill_execute", (Hook_MobSkill.orig_execute)((s, _) => Played(s.owner, "new")), __instance, __0); return false; }
    static bool Contacts(Mob __instance, Entity __0) { Ms("Hook_Mob_contactAttack", (Hook_Mob.orig_contactAttack)((m, _) => Played(m, "contact")), __instance, __0); return false; }

    static void InstallAttacks()
    {
        patches.Unpatch(ms.GetMethod("ProcessClientMobAttackIntent", Any), HarmonyPatchType.All, patches.Id); // Test-CcIntent stops there
        FieldsOn(typeof(OldSkill), "dynOnChargeComplete");
        var charging = AccessTools.Method(typeof(Mob), "getChargingOldSkill");
        patches.Unpatch(charging, HarmonyPatchType.All, patches.Id);
        Replace(charging, nameof(Charging));
        Replace(typeof(HaxeProxyBase).GetMethod("ToString", Type.EmptyTypes), nameof(SkillName));
        Replace(AccessTools.Method(typeof(Entity), "isOpponent"), nameof(Always));
        Replace(AccessTools.Method(typeof(Mob), "hasOldSkill"), nameof(Always));
        foreach (var name in new[] { "setAttackTarget", "setNemesisTarget", "lockAiS", "unlockAi" }) Replace(AccessTools.Method(typeof(Mob), name), nameof(Skip));
        Replace(AccessTools.Method(typeof(Mob), "getOldSkill"), nameof(OldOf));
        Replace(AccessTools.Method(typeof(Mob), "getSkill"), nameof(NewOf));
        Replace(AccessTools.Method(typeof(Mob), "queueAttack"), nameof(Queues));
        Replace(AccessTools.Method(typeof(Mob), "contactAttack"), nameof(Contacts));
        Replace(AccessTools.Method(typeof(OldMobSkill), "prepareOnOwnerTarget"), nameof(Prepares));
        Replace(AccessTools.Method(typeof(OldMobSkill), "execute"), nameof(Executes));
        Replace(AccessTools.Method(typeof(MobSkill), "prepare"), nameof(Always));
        Replace(AccessTools.Method(typeof(MobSkill), "execute"), nameof(ExecutesNew));
    }
    // The host's enemy goes for the guest: it queues a skill, winds up and strikes, then one of the newer skills, then a blow by touch.
    static void FirstAttack()
    {
        void OnHost(Action native) { Use(world.Host); native(); Round(); }
        OnHost(() => enemy.queueAttack(NamedSkill<OldMobSkill>(enemy), false, null));
        OnHost(() => NamedSkill<OldMobSkill>(enemy).prepareOnOwnerTarget(true, null));
        OnHost(() => NamedSkill<OldMobSkill>(enemy).execute(null));
        OnHost(() => NamedSkill<MobSkill>(enemy).execute(null));
        OnHost(() => enemy.contactAttack(world.Host.Partner));
    }
    static void FirstStrikes()
    {
        FirstAttack();
        // A strike that pushes and stuns, with an attack that the guest's stun stops. One of a partner, one that the host blocks, one
        // that kills.
        Strike(20); Bump(replica, .5, 0); Affect(replica, Stun, 1);
        HostAttacks(); ToGuest(); GuestFrame();
        Round(); Round();
        HostStrike(10); Round();
        AffectsOf(enemy).Add(28); Strike(20); Round(); AffectsOf(enemy).Remove(28); AffectsOf(replica).Remove(28);
        Strike(500); Round(); Round();
    }
    public static int FirstFight(string mode, string[] originals)
    {
        Install(); InstallOwnership(); InstallVerdicts(); InstallImpulse(); InstallControl(); InstallAttacks();
        popNumber = PopNumber;
        // Long before the first strike: both registries, the draws, the keyframes and frames without a fight.
        Begin(hp: 100);
        world.Host.Partner.life = 100; world.Host.Partner._targetable = world.Client.Hero._targetable = true;
        enemy.aTarget = world.Host.Partner;
        Round(); Round(); Round();
        var prejit = Mod.GetType("DeadCellsMultiplayerMod.SessionPrejit", true)!;
        if (mode != "cold")
        {
            FieldOf(entryType, "_net").SetValue(null, world.Client.Net);
            prejit.GetMethod("Prepare", Any)!.Invoke(null, new object[] { world.Client.Net });
        }
        using var listener = new Compiled();
        listener.Settle();
        listener.On = true;
        long methods = JitInfo.GetCompiledMethodCount(currentThread: true);
        var time = JitInfo.GetCompilationTime(currentThread: true);
        FirstStrikes();
        methods = JitInfo.GetCompiledMethodCount(currentThread: true) - methods;
        time = JitInfo.GetCompilationTime(currentThread: true) - time;
        listener.Settle();
        listener.On = false;
        string[] names;
        lock (listener.Names) names = listener.Names.OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Check(replica.onDieDone && enemy.onDieDone, "FirstFight", $"fixture: the fight ran to its end (host {enemy.life}, guest {replica.life})");
        Check(string.Join(", ", attacks) == "host queue, guest queue, host prepare, guest prepare, host execute, guest execute, host new, guest new, host contact, guest contact", "FirstFight", "fixture: both PCs play each attack once (" + string.Join(", ", attacks) + ")");
        // The table holds ordinary methods only: no constructor, nothing generic, no lambda of an unnamed class, no original that
        // Harmony replaces at start-up.
        var missing = names.Where(name => !name.EndsWith("ctor", StringComparison.Ordinal) && !name.Contains('`') && !name.Contains('<') && !originals.Contains(name) && !Generic(name)).ToArray();
        foreach (var name in missing) Console.WriteLine("  compiled in the fight: " + name);
        Console.WriteLine($"FirstFight mode={mode} own methods={names.Length}, with the fixture's {methods} in {time.TotalMilliseconds:0.0} ms");
        if (mode != "cold") Check(missing.Length == 0, "FirstFight", $"{missing.Length} methods of the first fight are missing in SessionPrejit.Plan");
        else Check(names.Length > 150, "FirstFight", $"control: without the lobby's table the first fight compiles {names.Length} methods");
        return failed;
    }
    static bool Generic(string name)
    {
        var parts = name.Split("::");
        var all = Mod.GetType(parts[0])?.GetMethods(Any | BindingFlags.DeclaredOnly).Where(m => m.Name == parts[1]).ToArray();
        return all is { Length: > 0 } && all.All(m => m.ContainsGenericParameters);
    }
}
