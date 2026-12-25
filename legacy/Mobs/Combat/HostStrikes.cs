using System;
using System.Collections.Generic;
using dc.en;
using dc.tool.atk;
using dc.tool.atk.atkTargets;
using Hashlink.Proxy;
using HaxeProxy.Runtime;
using Entity = dc.Entity;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

// The host repeats a guest's strike through the native hit path and answers it with what the enemy really took
// (docs/protocol-113.md, B56). Game thread only. Top-level like CombatRules.
internal static class HostStrikes
{
    // The replay that is running now. The attack is known once it has been built. Damage from any other attack in
    // between belongs to the host.
    internal struct Replay
    {
        internal nint Mob, Attack;
        internal int Actor, Side;
        internal uint Seq;
        internal bool Shared, Tick;
        internal dc.DamageType? Type;
        internal Result Result;
    }

    // Removed is the HP that the strike itself took, without what it set off elsewhere.
    internal readonly record struct Result(bool Answered, int Removed);

    [ThreadStatic] private static Replay t_replay;

    // A popup or a cinematic on the host must not refuse the guest's strikes on ordinary mobs and elites. Bosses and
    // encounter parts keep the native refusal, because their own scripts start such scenes.
    internal static bool ReplayingShared => t_replay.Shared;

    internal static void Install()
    {
        Hook_AttackTargetImpl.isFacingAttack += Hook_AttackTargetImpl_isFacingAttack;
        Hook_MobAttackTarget.applyNetworkingPerk += Hook_MobAttackTarget_applyNetworkingPerk;
    }

    // A replay without a number comes from an offline recording and stays native.
    private static bool Replays(AttackData? attack) =>
        attack != null && t_replay.Seq != 0 && t_replay.Attack != 0 && attack.HashlinkPointer == t_replay.Attack;

    // The avatar can stand somewhere else than the arrow or the trap. The front and the back block (#6815, #6816) and
    // updateHitResult (#6805) all ask this one question. A strike without a side faces nobody.
    private static bool Hook_AttackTargetImpl_isFacingAttack(Hook_AttackTargetImpl.orig_isFacingAttack orig,
        AttackTargetImpl self, AttackData attack) =>
        Replays(attack) && self.parent is { } mob ? t_replay.Side != 0 && t_replay.Side == mob.dir : orig(self, attack);

    // Networking shares a hit with every other marked enemy, whoever has the perk (#21281). The guest's game has the same marks
    // from the keyframe, and the guest sends its shares as strikes of their own.
    private static void Hook_MobAttackTarget_applyNetworkingPerk(Hook_MobAttackTarget.orig_applyNetworkingPerk orig,
        MobAttackTarget self, AttackData attack)
    {
        if (!Replays(attack)) orig(self, attack);
    }

    // Called when the game asks for the target's own share of the damage (#6808). Two bonuses look at the type before that:
    // water makes electricity a critical (#21275) and oil adds 12% to fire (#6806). The guest's number contains both.
    internal static void ApplyType(AttackData? attack)
    {
        if (t_replay.Type is { } type && Replays(attack)) attack!.dmgType = type;
    }

    // Brackets the replay of one admitted strike. The caller refuses it if nothing has been captured until the end.
    internal static Replay Begin(Mob mob, int actor, uint seq, int side)
    {
        var outer = t_replay;
        t_replay = new() { Mob = mob.HashlinkPointer, Actor = actor, Seq = seq, Side = side, Shared = CombatRules.Shared(mob) };
        return outer;
    }

    internal static Result Outcome => t_replay.Result;

    internal static void End(in Replay outer) => t_replay = outer;

    internal static AttackData? Prepare(Entity? source, double damage, in StrikeTerms terms)
    {
        // Tier 1 leaves the number alone. The guest has already scaled it.
        var attack = AttackUtils.Class?.createFromHero?.Invoke(source!, damage, 1);
        if (attack == null) return null;
        // An infection of the host's run raises the multiplier of every hero attack.
        attack.dmgMultiplier = 1;
        attack.breachBonus = terms.Breach / 1000.0;
        t_replay.Type = terms.Kind == 0 ? null : DamageTypeOf(terms.Kind);
        t_replay.Tick = terms.Has(29);
        foreach (byte tag in CombatRecord.NativeTags)
            if (terms.Has(tag)) attack.addTag(tag);
        if (terms.Has(CombatRecord.Carrier)) attack.carrier = source!;
        t_replay.Attack = attack.HashlinkPointer;
        return attack;
    }

    // The enemies on which the last strike of a seat was refused. A tick of burning or poison comes on its own and does not count.
    private static readonly HashSet<(int Actor, int Mob)> s_refused = new();

    internal static void Answered(int actor, int mob, bool refused)
    {
        if (refused) s_refused.Add((actor, mob));
        else s_refused.Remove((actor, mob));
    }

    // What the item did right after a strike goes the way of that strike.
    internal static bool RefusesWithLast(in NetNode.MobHit row) =>
        row.Terms.Has(CombatRecord.Follows) && s_refused.Contains((row.UserId, row.MobIndex));

    // The ids belong to one level.
    internal static void Forget() => s_refused.Clear();

    // The bump and the throw of a strike, after its damage and only if that has left the enemy alive. They are native calls, so
    // the resistance of the host's enemy decides how far it flies, and the host's game deals what the wall does to it.
    internal static void Push(Mob mob, in StrikeTerms terms)
    {
        var thrown = CombatRecord.Throw.Read(terms.Tags);
        try
        {
            // Affect 104 lowers the resistance to a bump (#1107), so the order of the two counts.
            if (thrown.First) Give(mob, thrown);
            if ((terms.Kx | terms.Ky) != 0)
            {
                mob.bump(terms.Kx / 1024.0, terms.Ky / 1024.0, terms.Has(CombatRecord.Unresisted) ? true : null);
                CombatCounters.PushApplied.Add();
            }
            if (thrown is { Affect: not 0, First: false }) Give(mob, thrown);
        }
        catch (Exception ex)
        {
            // The strike keeps its answer, and the rest of the batch still counts.
            Serilog.Log.Warning(ex, "[MobsSync] Push replay failed");
        }
    }

    private static void Give(Mob mob, in CombatRecord.Throw thrown)
    {
        double value = thrown.Value;
        mob.setAffectS(thrown.Affect, thrown.Seconds, Ref<double>.From(ref value), null);
    }

    // AttackTargetImpl.shouldMissEarly (#6802) refuses a strike while the game shows a scene. A boss starts most of them itself.
    internal static bool InScene(Mob mob)
    {
        try { return mob._level?.game?.hasCinematic() == true; }
        catch (Exception) { return false; }
    }

    // Stun, freeze, root and petrify of a strike, after its damage and its bump: a rooted enemy hardly moves by a bump. The native
    // call resists, keeps the longer time, breaks a wind-up and lets the effect run out, as for the host's own item.
    internal static void Control(Mob mob, in StrikeTerms terms)
    {
        bool applied = false;
        for (int i = 0; i < CombatRecord.Controls.Length; i++)
        {
            ushort ms = terms.Control(i);
            if (ms == 0) continue;
            try
            {
                mob.setAffectS(CombatRecord.Controls[i], ms / 1000.0, Ref<double>.Null, null);
                applied = true;
            }
            catch (Exception ex) { Serilog.Log.Warning(ex, "[MobsSync] Control replay failed"); }
        }
        if (applied) CombatCounters.CcApplied.Add();
    }

    // Native code compares damage types with its own objects, so a new object of the same kind would not match.
    // Type.initEnum keeps those objects in the enum's value list.
    private static readonly dc.DamageType?[] s_types = new dc.DamageType?[12];
    private static bool s_noTypes;
    private static dc.DamageType? DamageTypeOf(byte kind)
    {
        if (s_types[kind] != null || s_noTypes) return s_types[kind];
        try { return s_types[kind] = HaxeProxyUtils.AsHaxe<dc.DamageType>((HashlinkObj)dc.DamageType.Class.__evalues__[kind]!); }
        catch (Exception ex)
        {
            // The strike still counts, as physical damage.
            s_noTypes = true;
            Serilog.Log.Warning(ex, "[MobsSync] Damage types unavailable");
            return null;
        }
    }

    // The verdict of one strike, written while its onDamage starts. The enemy is alive here if the game has just
    // prevented its death. MOBDIE and the next keyframe follow.
    internal static void Answer(NetNode net, Mob mob, AttackData attack, in GuestStrikes.Capture strike)
    {
        int actor = 1;
        uint seq = 0;
        int life = Math.Max(0, mob.life);
        if (t_replay.Attack != 0 && t_replay.Attack == strike.Attack && t_replay.Mob == strike.Mob && !t_replay.Result.Answered)
        {
            actor = t_replay.Actor;
            seq = t_replay.Seq;
            t_replay.Result = new(true, Math.Max(0, strike.Before - Math.Max(0, strike.After)));
            // A replay without a number comes from an offline recording. It counts as the host's own damage.
            if (seq == 0) actor = 1;
        }
        MobsSynchronization.SendVerdict(net, mob, actor, seq, Math.Max(0, attack.inflictedDmg),
            GuestStrikes.Kind(attack), life, t_replay.Tick);
    }
}
