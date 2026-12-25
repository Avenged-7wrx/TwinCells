using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using dc.en;
using dc.tool.atk;
using dc.tool.skill;
using HaxeProxy.Runtime;
using Entity = dc.Entity;
using Hook_Entity = dc.Hook_Entity;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

// What the guest's own item does to a replica besides the damage: its bumps, the throw of a kick or a hook, and the control of
// GuestStrikes.Control.cs. All of it leaves with a strike, so a refused strike moves nobody (docs/design/combat-authority.md, B57).
// Game thread only.
internal static partial class GuestStrikes
{
    private struct Shove
    {
        // The sum of the native arguments, in cells per fixed step, and what the replica's resistance leaves of it.
        internal double Dx, Dy, KeptX, KeptY;
        // The item made the enemy loose for this bump. Only the Hand Hook does that without a strike of the same frame.
        internal bool Moved, Unresisted, Loose;
        internal CombatRecord.Throw Throw;
        internal Hold Hold;

        internal void Add(double dx, double dy, double kept, bool unresisted, bool loose)
        {
            if (!double.IsFinite(dx) || !double.IsFinite(dy)) return;
            Dx += dx;
            Dy += dy;
            KeptX += dx * kept;
            KeptY += dy * kept;
            Moved = true;
            Loose |= loose;
            Unresisted |= unresisted || loose;
        }

        internal readonly StrikeTerms Into(in StrikeTerms terms)
        {
            uint tags = terms.Tags;
            short kx = 0, ky = 0;
            // One bit covers the whole sum. If a part of it does not meet the full resistance, the guest has applied it to all.
            // The host's enemy has the same one, but it does not know affect 74, and an elite would hardly move without it.
            var (dx, dy) = Unresisted ? (KeptX, KeptY) : (Dx, Dy);
            // The game sets a slower bump to zero after its first step.
            if (Math.Abs(dx) >= .01 || Math.Abs(dy) >= .01) (kx, ky) = (Wire(dx), Wire(dy));
            if (Unresisted && (kx | ky) != 0) tags |= 1u << CombatRecord.Unresisted;
            if (Throw.Affect != 0) tags |= Throw.Pack();
            return terms with
            {
                Tags = tags, Kx = kx, Ky = ky, Stun = Hold.Stun, Freeze = Hold.Freeze, Root = Hold.Root, Stone = Hold.Stone
            };
        }

        private static short Wire(double speed) => (short)Math.Round(Math.Clamp(speed, -4, 4) * 1024, MidpointRounding.ToEven);
    }

    // Some items act before they hit, as the dive attack does (#10800). What they do to an enemy waits here for the next own
    // strike on it in the same native frame. Vx and Vy are what the replica's velocity really gained.
    private struct Slot
    {
        internal Shove Shove;
        internal double Vx, Vy;
        // Nothing of this frame may leave any more: a strike on this enemy was held back.
        internal bool Closed;
        // The replica follows it already. A throw leaves in any case, and the enemy takes its next step before that.
        internal bool Followed;
        // It came out of the guest's own action, so it leaves without a strike too.
        internal bool Proven;
        // The guest has struck this enemy in this frame, and it has blocked the strike. What the item does to it is his all the same.
        internal bool Struck;
        // A boss, one of its parts or a servant. Nothing of this has happened to the replica, see Waiting.
        internal bool Firm;
    }

    // What the game was about to do to a boss before a strike of the same frame could tell whose it is. Usually it is the item, which pushes
    // and stuns in front of its hit (GodAxeWeapon.recallDamage #21966, TickScythe.deathWave #35328, a dive attack). Without a strike it was the
    // boss itself, and the call runs at the end of the frame. Affect 0 is a bump by X and Y. Another one lasts X seconds and has the
    // value Y, or none.
    private readonly record struct Waiting(Mob Mob, Mob Owner, int Affect, double X, double Y, bool? IgnoreResist);
    private static readonly List<Waiting> s_waiting = new();
    [ThreadStatic] private static bool t_waking;

    private static ref Slot Await(in Waiting call)
    {
        ref var slot = ref SlotOf(call.Owner, MobsSynchronization.FrameOf(call.Mob));
        slot.Firm = s_sends = true;
        s_waiting.Add(call);
        return ref slot;
    }

    // Null stands for all of them.
    private static void Wake(Mob? owner)
    {
        if (s_waiting.Count == 0 || t_waking) return;
        t_waking = true;
        try
        {
            for (int i = 0; i < s_waiting.Count; i++)
            {
                var call = s_waiting[i];
                if (owner != null && !ReferenceEquals(call.Owner, owner)) continue;
                s_waiting.RemoveAt(i--);
                try
                {
                    double value = call.Y;
                    if (call.Affect == 0) call.Mob.bump(call.X, call.Y, call.IgnoreResist);
                    else call.Mob.setAffectS(call.Affect, call.X, double.IsNaN(value) ? Ref<double>.Null : Ref<double>.From(ref value), call.IgnoreResist);
                }
                catch (Exception) { /* a retired proxy */ }
            }
        }
        finally { t_waking = false; }
    }

    // A strike has taken it to the host.
    private static void Sent(Mob owner)
    {
        for (int i = s_waiting.Count - 1; i >= 0; i--)
            if (ReferenceEquals(s_waiting[i].Owner, owner)) s_waiting.RemoveAt(i);
    }

    private static readonly Dictionary<Mob, Slot> s_slots = new(ReferenceEqualityComparer.Instance);
    private static double s_slotFrame = double.NaN;
    // A slot may have to leave as a strike of its own.
    private static bool s_sends;
    // The replica that flies into a wall or another enemy now. The game lets the thrown enemy bump itself and the others.
    [ThreadStatic] private static Mob? t_thrown;
    // The enemy whose own code answers a strike of the guest now.
    [ThreadStatic] private static nint t_struck;

    private static ref Slot SlotOf(Mob owner, double frame)
    {
        if (s_slotFrame != frame)
        {
            Wake(null);
            DropSlots();
            s_slotFrame = frame;
        }
        return ref CollectionsMarshal.GetValueRefOrAddDefault(s_slots, owner, out _);
    }

    private static void DropSlots()
    {
        foreach (var (mob, slot) in s_slots)
        {
            if (slot.Followed) MobsSynchronization.NamePush(mob, 0);
            slot.Shove.Hold.CountUnmatched();
        }
        s_sends = false;
        s_slots.Clear();
        s_waiting.Clear();
    }

    // A throw begins with the bump or with the affect, whichever comes second, and the push of a blocked strike with the bump.
    // Strike 0 is one without a number yet.
    private static void Follow(Mob owner, ref Slot slot, double vx, double vy)
    {
        // A new ticket cuts the pushes of the old one here, and not this one at the end of the frame.
        if (slot.Shove.Throw.Affect == 0 && !slot.Struck || !slot.Shove.Moved || LobbySession.NetRef is not { } net || !Ready(net)) return;
        MobsSynchronization.OpenPush(owner, 0, slot.Followed ? vx : slot.Vx, slot.Followed ? vy : slot.Vy, slot.Struck);
        slot.Followed = true;
    }

    // An enemy that the guest owns flies natively, and nobody has to hear of it.
    private static bool Follows(Mob mob) => IsGuest && MobsSynchronization.IsSyncMob(mob) && CombatRules.Shared(mob) &&
        !MobsSynchronization.GuestOwns(mob);

    // Entity.bump on an enemy. Every bumpAwayFrom ends here too (#835).
    internal static void Bump(Hook_Entity.orig_bump orig, Mob mob, double dx, double dy, bool? ignoreResist)
    {
        if (!Follows(mob))
        {
            if (FirmTaker(mob, out var firm) is var strike and >= 0)
            {
                bool full = ignoreResist == true, freed = !full && mob.hasAffect(CombatRecord.Loose);
                double left = full ? 1 : 1 - Math.Clamp(mob.getBumpResistanceFactor(), 0, 1);
                if (freed) mob.removeAllAffects(CombatRecord.Loose); // as the bump would do it
                if (strike > 0) At(strike).Shove.Add(dx, dy, left, full, freed);
                else Await(freed ? new(mob, firm, 0, dx * left, dy * left, true) : new(mob, firm, 0, dx, dy, ignoreResist)).Shove.Add(dx, dy, left, full, freed);
                return;
            }
            orig(mob, dx, dy, ignoreResist);
            return;
        }
        // The enemy is dead for this player, and the game does not bump a dead one either.
        if (MobsSynchronization.HiddenByKill(mob)) return;
        // Only the host's enemy was thrown. Its poses bring what happens at the wall.
        if (t_thrown is { } thrown && !MobsSynchronization.HasPush(thrown)) return;

        // The bump ends affect 74.
        bool unresisted = ignoreResist == true, loose = !unresisted && mob.hasAffect(CombatRecord.Loose);
        double kept = unresisted ? 1 : 1 - Math.Clamp(mob.getBumpResistanceFactor(), 0, 1);
        double bx = mob.bdx, by = mob.bdy;
        orig(mob, dx, dy, ignoreResist);
        var owner = MobsSynchronization.RegisteredReplica(mob);
        double vx = mob.bdx - bx, vy = mob.bdy - by;
        MobsSynchronization.HaltPushes(owner, bx, by);
        if (t_thrown != null)
        {
            // The host's enemy will do the same as soon as it has flown as far.
            MobsSynchronization.SpreadPush(t_thrown, owner, vx, vy);
            return;
        }

        double frame = MobsSynchronization.FrameOf(mob);
        long number;
        if (t_struck == mob.HashlinkPointer)
        {
            // The hop of a broken wind-up (#1077), or a Skull, Bomber, Demon or Enforcer that bumps itself. The host's enemy does
            // it too when the strike arrives. So the strike does not carry it, but the replica may keep it until then.
            number = StrikeOf(owner, frame);
            if (number != 0 && !At(number).Lethal) MobsSynchronization.OpenPush(owner, number, vx, vy);
            return;
        }
        number = TakerOf(mob, owner, frame);
        if (number < 0) return;
        if (number > 0)
        {
            At(number).Shove.Add(dx, dy, kept, unresisted, loose);
            MobsSynchronization.OpenPush(owner, number, vx, vy);
            return;
        }
        ref var slot = ref SlotOf(owner, frame);
        if (slot.Closed) return;
        slot.Shove.Add(dx, dy, kept, unresisted, loose);
        slot.Vx += vx;
        slot.Vy += vy;
        if (t_trigger != 0 || slot.Struck) Prove(ref slot);
        Follow(owner, ref slot, vx, vy);
    }

    // The item gives the enemy affect 104 or 105. The replica's own slam is not a strike of the guest, see IsOwn.
    internal static void TakeThrow(Mob mob, int affect, double seconds, double value)
    {
        if (!(value > 0) || !double.IsFinite(value) || !(seconds > 0) || t_thrown != null || !Follows(mob) ||
            MobsSynchronization.HiddenByKill(mob)) return;
        var owner = MobsSynchronization.RegisteredReplica(mob);
        double frame = MobsSynchronization.FrameOf(mob);
        long number = TakerOf(mob, owner, frame);
        if (number < 0) return;
        if (number > 0)
        {
            ref var shove = ref At(number).Shove;
            shove.Throw = new(affect, value, seconds, First: !shove.Moved);
            return;
        }
        ref var slot = ref SlotOf(owner, frame);
        if (slot.Closed) return;
        slot.Shove.Throw = new(affect, value, seconds, First: !slot.Shove.Moved);
        s_sends = true;
        slot.Proven |= slot.Struck;
        if (!slot.Followed) Follow(owner, ref slot, 0, 0);
    }

    // The strike that sends what the item does now. 0 stands for the slot and -1 for nobody.
    private static long TakerOf(Mob mob, Mob owner, double frame)
    {
        // An enemy's own action moves it natively on the host too. So does its terrain.
        if (!t_scope.Own && t_trigger == 0 &&
            (MobsSynchronization.InMobCode || t_terrain == mob.HashlinkPointer || InSkillCallback(mob))) return -1;
        long number = StrikeOf(owner, frame);
        if (number == 0) return 0;
        if (At(number).Lethal) return -1;
        // This one has left already, in front of another line of this frame.
        return number >= s_unsent ? number : RecordPush(owner, frame, follows: true) is var extra and not 0 ? extra : -1;
    }

    // An own strike has ended. If the enemy has blocked it, nobody has recorded it, and an item that asks for no success goes on:
    // BumpBoots push the enemy behind its shield too (#35281, ops 200 to 215), and both of them move as offline.
    private static void Withstood(Mob mob)
    {
        bool follows = Follows(mob);
        if (!follows && !IsFirm(mob) || MobsSynchronization.HiddenByKill(mob)) return;
        var owner = MobsSynchronization.RegisteredReplica(mob);
        double frame = MobsSynchronization.FrameOf(mob);
        if (StrikeOf(owner, frame) != 0) return;
        ref var slot = ref SlotOf(owner, frame);
        if (slot.Closed) return;
        slot.Struck = true;
        // A dive attack has pushed before it struck.
        if (slot.Shove.Moved || slot.Shove.Throw.Affect != 0 || slot.Shove.Hold.Ids != 0) Prove(ref slot);
        if (follows && !slot.Followed) Follow(owner, ref slot, 0, 0);
    }

    // A boss, one of its parts or a servant. Only the host's one is pushed or controlled, with the resistance of its own, and the
    // guest sees it in the poses and the keyframes.
    private static bool IsFirm(Mob mob) => IsGuest && !CombatRules.Shared(mob) && MobsSynchronization.IsSyncMob(mob) && !MobsSynchronization.GuestOwns(mob);

    // The strike that carries what the guest's item does to a boss now. 0: no strike has come yet, so nobody knows whose it is, and the call
    // has to wait. -1: it is not his item, or nothing can leave, and the replica's own code runs as before.
    private static long FirmTaker(Mob mob, out Mob owner)
    {
        owner = mob;
        nint pointer = mob.HashlinkPointer;
        if (t_waking || t_struck == pointer || t_ending == pointer || t_thrown != null || !IsFirm(mob)) return -1;
        owner = MobsSynchronization.RegisteredReplica(mob);
        double frame = MobsSynchronization.FrameOf(mob);
        long number = TakerOf(mob, owner, frame);
        if (number < 0) return -1;
        if (number == 0)
        {
            Slot slot = default;
            if (s_slotFrame == frame && s_slots.TryGetValue(owner, out slot) && slot.Closed) return -1;
            if (!t_scope.Own && t_trigger == 0 && !slot.Struck)
                return LobbySession.NetRef is { } net && MobsSynchronization.CanRecord(net, owner, out _, out _) ? 0 : -1;
            number = RecordPush(owner, frame, follows: false);
            if (number == 0) return -1;
        }
        At(number).Firm = true;
        return number;
    }

    // The newest strike on this enemy in this frame, or 0.
    private static long StrikeOf(Mob owner, double frame)
    {
        for (long number = s_next - 1; number >= s_first; number--)
        {
            ref var strike = ref At(number);
            if (strike.State == State.Closed) continue;
            if (strike.Frame != frame) break;
            // A tick of burning or poison comes on its own. It never belongs to the swing of this frame.
            if (ReferenceEquals(strike.Owner, owner) && !strike.Terms.Has(29)) return number;
        }
        return 0;
    }

    // Enemies lunge in two callbacks that OldSkill.update (#1527) runs outside execute, so no hook brackets them. Its fields
    // tell: a charge that has ended stays at or below zero until execute resets it to -1, and at the hit frame attackAnimDone
    // is set while fxAnimStartF still has the 999 of prepare.
    private static bool InSkillCallback(Mob mob)
    {
        try
        {
            var skills = mob.oldSkills;
            int count = skills?.length ?? 0;
            for (int i = 0; i < count; i++)
            {
                if (skills!.getDyn(i) is not OldSkill skill || skill.chargeF is var charge && charge == -1) continue;
                if (charge > 0 ? skill.attackAnimDone && skill.fxAnimStartF == 999 :
                    // This flag lets execute return without the reset.
                    skill is not OldMobSkill { interruptIfCannotUseAnymore: true }) return true;
            }
        }
        catch (Exception) { return false; }
        return false;
    }

    // A strike without damage. Like any other it has a number, an answer and an end. If it follows an earlier strike on the
    // enemy, the host refuses both or none.
    private static long RecordPush(Mob owner, double frame, bool follows)
    {
        long number = LobbySession.NetRef is { } net ? MobsSynchronization.RecordPush(net, owner,
            default(StrikeTerms) with { Tags = follows ? 1u << CombatRecord.Follows : 0 }) : 0;
        if (number != 0) At(number).Frame = frame;
        return number;
    }

    // An own strike has been recorded. It takes what the item did to this enemy before.
    internal static void Claim(long number, Mob mob, bool lethal)
    {
        double frame = MobsSynchronization.FrameOf(mob);
        ref var strike = ref At(number);
        strike.Frame = frame;
        strike.Lethal = lethal;
        if (s_slots.Count == 0) return;
        if (s_slotFrame != frame)
        {
            Wake(null);
            DropSlots();
        }
        if (strike.Terms.Has(29) || !s_slots.Remove(strike.Owner, out var slot)) return;
        if (slot.Followed) MobsSynchronization.NamePush(strike.Owner, lethal ? 0 : number);
        if (slot.Closed || lethal) return;
        strike.Shove = slot.Shove;
        Mark(number);
        if (slot.Firm)
        {
            strike.Firm = true;
            Sent(strike.Owner);
        }
        else if (!slot.Followed) MobsSynchronization.OpenPush(strike.Owner, number, slot.Vx, slot.Vy);
    }

    // The strike waits for the wire. It will arrive too late for a push.
    internal static void DropPush(Mob mob)
    {
        var owner = MobsSynchronization.RegisteredReplica(mob);
        Wake(owner);
        ref var slot = ref SlotOf(owner, MobsSynchronization.FrameOf(mob));
        if (slot.Followed) MobsSynchronization.NamePush(owner, 0);
        slot = new() { Closed = true };
    }

    // The Hand Hook pulls (#35459) and the Bump Shield bashes without a strike. The affect proves that it was the guest's item.
    // Everything else has to be proven by the guest's own action, and only that leaves before the end of the frame.
    private static void SendSlots(bool all)
    {
        s_sends = false;
        foreach (var mob in s_slots.Keys)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(s_slots, mob);
            if (slot.Closed) continue;
            if (!slot.Proven && (!all || slot.Shove.Throw.Affect == 0 || !slot.Shove.Moved))
            {
                // It was the boss itself.
                if (all && slot.Firm) slot = new() { Closed = true };
                // A throw is complete with its bump.
                else s_sends |= slot.Shove.Throw.Affect != 0 || slot.Firm;
                continue;
            }
            // The hook holds only an enemy that it has hit before.
            long number = RecordPush(mob, s_slotFrame, follows: slot.Shove.Loose && !slot.Struck);
            if (number != 0)
            {
                At(number).Shove = slot.Shove;
                Mark(number);
                if (slot.Firm)
                {
                    At(number).Firm = true;
                    Sent(mob);
                }
                else if (!slot.Followed) MobsSynchronization.OpenPush(mob, number, slot.Vx, slot.Vy, slot.Struck);
            }
            if (slot.Followed) MobsSynchronization.NamePush(mob, number);
            slot = new() { Closed = true };
        }
        if (all) Wake(null);
    }

    // Everything between here and the end of the class's applyAttackResult is the enemy's own code (#6812). The item bumps
    // before AttackUtils.hit, in AttackData.onHit or after it.
    private static void Hook_AttackTargetImpl_applyHit(Hook_AttackTargetImpl.orig_applyHit orig, AttackTargetImpl self, AttackData attack)
    {
        if (!t_scope.Own || !IsGuest || self.parent is not Mob mob)
        {
            orig(self, attack);
            return;
        }
        nint outer = t_struck;
        t_struck = mob.HashlinkPointer;
        // Mob.onBreach (#1077), an Enforcer (#20087) and a Spiked Satyr (#21070) end their attack here.
        var windUp = Follows(mob) ? MobsSynchronization.WindUp(mob) : "";
        try { orig(self, attack); }
        finally { t_struck = outer; }
        if (windUp.Length != 0 && MobsSynchronization.WindUp(mob) != windUp) Break(mob);
    }

    private static void Hook_Mob_onTouch(Hook_Mob.orig_onTouch orig, Mob self, Entity other)
    {
        // #1078 asks for this speed first.
        if (!IsGuest || !(Math.Abs(self.bdx) > .1) || !self.hasAffect(CombatRecord.Wall) && !self.hasAffect(CombatRecord.Crowd))
        {
            orig(self, other);
            return;
        }
        var outer = t_thrown;
        t_thrown = self;
        try { orig(self, other); }
        finally { t_thrown = outer; }
    }
}
