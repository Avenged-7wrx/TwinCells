using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Affect = Hashlink.Virtuals.virtual_a_t_uniqId_val_;

public static class DownedAffectExpiry
{
    const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly Dictionary<Affect, double> Time = new(ReferenceEqualityComparer.Instance);
    static T Blank<T>() where T : class
    {
        var value = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(value);
        return value;
    }

    // Only the native properties and the final removal are stand-ins.
    static bool ReadTime(Affect __instance, ref double __result)
    {
        __result = Time[__instance];
        return false;
    }
    static bool ReadKind(ref int __result) { __result = 8; return false; } // HANG1 dump: affects[8] a=8, the stun
    static bool ReadValue(ref double __result) { __result = 0; return false; }

    public static void Run()
    {
        var mod = typeof(ModEntry);
        var hooks = mod.Assembly.GetType("DeadCellsMultiplayerMod.Ghost.KingWeaponHooks", true)!;
        var depth = mod.Assembly.GetType("DeadCellsMultiplayerMod.Ghost.KingWeaponSupport", true)!.GetField("_contextDepth", Static)!;
        var down = mod.GetField("_localFakeDead", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var remove = hooks.GetMethod("Hook_Entity_removeAffects", Static)!.CreateDelegate<Action<Hook_Entity.orig_removeAffects, Entity, Affect>>();
        var owner = Blank<ModEntry>();
        var hero = Blank<Hero>();
        mod.GetProperty("Instance", Static)!.SetValue(null, owner);
        mod.GetField("me", Static)!.SetValue(null, hero);
        var harmony = new Harmony("tc.offline.downed.expiry");
        harmony.Patch(typeof(Affect).GetProperty("t")!.GetMethod!, prefix: new HarmonyMethod(typeof(DownedAffectExpiry), nameof(ReadTime)));
        harmony.Patch(typeof(Affect).GetProperty("a")!.GetMethod!, prefix: new HarmonyMethod(typeof(DownedAffectExpiry), nameof(ReadKind)));
        harmony.Patch(typeof(Affect).GetProperty("val")!.GetMethod!, prefix: new HarmonyMethod(typeof(DownedAffectExpiry), nameof(ReadValue)));
        int checks = 0, failures = 0;
        void Check(string name, bool ok)
        {
            checks++;
            if (!ok) failures++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
        }

        var stun = Blank<Affect>();
        var next = Blank<Affect>();
        down.SetValue(owner, true);
        foreach (var initial in new[] { -3979758.3306598663, 0.5 })
        {
            // Entity.preUpdate, f@907 ops 23..99. On expiry the index stays
            // put because removal should shift the next item into this slot.
            Time[stun] = initial;
            Time[next] = 3;
            var bucket = new List<Affect> { stun, next };
            int visits = 0, removed = 0, refreshes = 0, index = 0;
            while (index < bucket.Count && visits < 8)
            {
                visits++;
                var item = bucket[index];
                if ((Time[item] -= 0.5) <= 0)
                {
                    remove((self, arg) => {
                        if (!ReferenceEquals(self, hero) || !ReferenceEquals(arg, item) || !bucket.Remove(arg))
                            throw new Exception("wrong removal");
                        removed++;
                    }, hero, item);
                    refreshes++;
                }
                else index++;
            }
            Check($"expiry t0={initial} visits={visits} removed={removed} refresh={refreshes} left={bucket.Count}",
                visits == 2 && removed == 1 && refreshes == 1 && index == 1 && bucket.Count == 1 &&
                ReferenceEquals(bucket[0], next) && Time[next] == 2.5);
        }

        void Single(string name, Entity self, bool downed, int context, double time, int expected)
        {
            down.SetValue(owner, downed);
            depth.SetValue(null, context);
            Time[stun] = time;
            int calls = 0;
            remove((e, a) => { if (ReferenceEquals(e, self) && ReferenceEquals(a, stun)) calls++; }, self, stun);
            Check($"{name} orig={calls}", calls == expected);
        }
        Single("downed live", hero, true, 0, 0.01, 0);
        Single("downed King expired", hero, true, 1, -1, 0);
        Single("standing King expired", hero, false, 1, -1, 0);
        Single("standing live", hero, false, 0, 1, 1);
        Single("standing expired", hero, false, 0, 0, 1);
        Single("mob while downed", Blank<Mob>(), true, 0, 2, 1);
        Console.WriteLine($"downed expiry {checks - failures}/{checks}");
        if (failures != 0) throw new Exception("affect expiry regression");
    }
}
