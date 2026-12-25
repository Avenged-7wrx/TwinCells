using System;
using System.Collections.Generic;
using dc.en;
using dc.en.active;
using dc.en.gr;
using dc.en.inter;
using dc.en.mob;
using dc.tool;
using dc.tool.atk;
using dc.tool.weap;
using DeadCellsMultiplayerMod.Ghost;
using HaxeProxy.Runtime;
using CdInst = dc.tool._Cooldown.CdInst;
using Entity = dc.Entity;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

// Stun, freeze, root and petrify that the guest's own item gives a replica. They leave with a strike, like a push. Until the host
// has answered, no keyframe takes the effect away and the enemy does not hit back (docs/design/combat-authority.md, B58). The same
// holds for a strike that has broken an attack. Game thread only.
internal static partial class GuestStrikes
{
    // The longest time of each effect in ms, as the game keeps the longest too. Zero is none.
    private struct Hold
    {
        internal ushort Stun, Freeze, Root, Stone;
        // The strike has broken a wind-up here. The host's game breaks it by itself, so nothing of it leaves with the strike.
        internal bool Broke;

        // One bit per effect, in the order of CombatRecord.Controls, and the broken attack.
        internal readonly int Ids => (Stun != 0 ? 1 : 0) | (Freeze != 0 ? 2 : 0) | (Root != 0 ? Rooted : 0) | (Stone != 0 ? 8 : 0) | (Broke ? Broken : 0);

        internal void Keep(int index, ushort ms)
        {
            switch (index)
            {
                case 0: Stun = Math.Max(Stun, ms); break;
                case 1: Freeze = Math.Max(Freeze, ms); break;
                case 2: Root = Math.Max(Root, ms); break;
                default: Stone = Math.Max(Stone, ms); break;
            }
        }

        // An own effect that neither a strike nor the guest's own action has claimed stays on his screen.
        internal readonly void CountUnmatched()
        {
            if (Stun != 0) CombatCounters.CcUnmatchedStun.Add();
            if (Freeze != 0) CombatCounters.CcUnmatchedFreeze.Add();
            if (Root != 0) CombatCounters.CcUnmatchedRoot.Add();
            if (Stone != 0) CombatCounters.CcUnmatchedStone.Add();
        }
    }

    // A rooted enemy may attack.
    private const int Rooted = 4, Broken = 16;
    // The enemy stuns itself when its attack is broken (#1077).
    private static int Effects(int ids) => (ids & Broken) != 0 ? ids | 1 : ids;
    // The newest strike with control. Most strikes have none, so the questions below end here.
    private static long s_lastHold;
    // The host has applied a control. Place is that of his answer in the reliable stream: what stands in front of it does not know
    // of the effect. Told: the first keyframe behind it has come. The attacks of the same guest frame follow it.
    private static readonly Dictionary<Mob, (long Place, int Ids, bool Told)> s_applied = new(ReferenceEqualityComparer.Instance);
    // The local player's shield, grenade or trap acts now, or the door that he has smashed. What it does counts without a strike too.
    [ThreadStatic] private static int t_trigger;
    [ThreadStatic] private static bool t_trap;
    // An effect of this enemy ends now. A thawed one stumbles (#1080), and the host's enemy does so by itself.
    [ThreadStatic] private static nint t_ending;
    // The time that the item has asked for, if the enemy's class shortens it before Mob.setAffectS.
    [ThreadStatic] private static (nint Mob, double Seconds) t_asked;

    private static void Mark(long number)
    {
        if (At(number).Shove.Hold.Ids != 0) s_lastHold = Math.Max(s_lastHold, number);
    }

    private static void Prove(ref Slot slot) => slot.Proven = s_sends = true;

    // The guest's own action is over. An effect that no strike has claimed leaves as one without damage.
    private static void ActionOver()
    {
        if (s_sends && t_trigger == 0 && !t_scope.Own) SendSlots(all: false);
    }

    // The game gives a dead enemy no effect, and this one is dead for the guest.
    internal static bool Withstands(Mob mob, int affect) =>
        CombatRecord.Controls.Contains(affect) && MobsSynchronization.HiddenByKill(mob);

    // The guest's game has just given an enemy an effect. Seconds is the argument, before any resistance: the host's enemy has
    // its own.
    internal static void TakeControl(Mob mob, int affect, double seconds)
    {
        int index = CombatRecord.Controls.IndexOf(affect);
        nint pointer = mob.HashlinkPointer;
        if (index < 0 || t_struck == pointer || t_ending == pointer) return;
        // The trap renews its short root in every step. The whole hold has been sent when it began.
        if (t_trap && t_scope.Attack == 0) return;
        if (t_asked.Mob == pointer) seconds = t_asked.Seconds;
        if (!(seconds > 0) || !double.IsFinite(seconds) || !mob.hasAffect(affect)) return;
        bool proven = t_scope.Own || t_trigger != 0;
        if (!Follows(mob))
        {
            // LeavesToHost has not known this one as the guest's item. It stays on his screen.
            if (IsGuest && !MobsSynchronization.GuestOwns(mob) && MobsSynchronization.IsSyncMob(mob) && proven) CombatCounters.CcExcluded.Add();
            return;
        }

        ushort ms = Milliseconds(seconds);
        var owner = MobsSynchronization.RegisteredReplica(mob);
        double frame = MobsSynchronization.FrameOf(mob);
        long number = TakerOf(mob, owner, frame);
        if (number < 0) return;
        if (number > 0)
        {
            At(number).Shove.Hold.Keep(index, ms);
            Mark(number);
            return;
        }
        ref var slot = ref SlotOf(owner, frame);
        if (slot.Closed) return;
        slot.Shove.Hold.Keep(index, ms);
        if (proven || slot.Struck) Prove(ref slot);
    }

    private static ushort Milliseconds(double seconds) => (ushort)Math.Min(Math.Ceiling(seconds * 1000), CombatRecord.MaxControlMs);

    // Called instead of the game's own Mob.setAffectS on a boss. True: the guest's item gives the effect, and the host's boss gets
    // it. Offline a boss resists a part of it (#11654 a quarter, #7710 70%), or all of it, and its answer can end a phase of its
    // attack (#7650). So the time leaves in front of any resistance, and nothing happens to the replica before the host's keyframe.
    internal static bool LeavesToHost(Mob mob, int affect, double seconds, Ref<double> value, bool? ignoreResist)
    {
        int index = CombatRecord.Controls.IndexOf(affect);
        bool thrown = affect is CombatRecord.Wall or CombatRecord.Crowd;
        if (index < 0 && !thrown || !IsGuest || CombatRules.Shared(mob)) return false;
        if (!(seconds > 0) || !double.IsFinite(seconds) || thrown && (value.IsNull || !(value.value > 0) || !double.IsFinite(value.value))) return false;
        // The trap renews its short root in every step. The whole hold is sent once, by the hook of the trap.
        if (t_trap && t_scope.Attack == 0 && t_trigger == 0) return MobsSynchronization.IsSyncMob(mob) && !MobsSynchronization.GuestOwns(mob);
        long number = FirmTaker(mob, out var owner);
        if (number < 0) return false;
        ref var shove = ref number > 0 ? ref At(number).Shove :
            ref Await(new(mob, owner, affect, seconds, value.IsNull ? double.NaN : value.value, ignoreResist)).Shove;
        if (thrown) shove.Throw = new(affect, value.value, seconds, First: !shove.Moved);
        else shove.Hold.Keep(index, Milliseconds(seconds));
        return true;
    }

    // ---- until the host has answered ----

    internal static bool AnyHold => s_lastHold >= s_first || s_applied.Count != 0;

    private static int OpenHolds(Mob owner)
    {
        int ids = 0;
        for (long number = s_first; number <= s_lastHold; number++)
        {
            ref var strike = ref At(number);
            if (ReferenceEquals(strike.Owner, owner)) ids |= strike.Held;
        }
        return ids;
    }

    // A stunned, frozen or petrified enemy does not hit back. The stream is ordered, so the host has decided a cue in front of his
    // answer without knowing of the effect. Cue is its place in the stream. 0 is unknown: an enemy that he has just stunned sends no
    // cue in the same guest frame, so it stands in front.
    internal static bool Controls(Mob mob, long cue = long.MaxValue)
    {
        if (!AnyHold) return false;
        mob = MobsSynchronization.RegisteredReplica(mob);
        return (OpenHolds(mob) & ~Rooted) != 0 ||
            s_applied.TryGetValue(mob, out var applied) && cue < applied.Place && (applied.Ids & ~Rooted) != 0;
    }

    // The guest has broken the attack of this enemy, and the host has not answered yet. If he refuses the strike, his enemy has struck
    // after all.
    internal static bool Undecided(Mob mob, long cue)
    {
        mob = MobsSynchronization.RegisteredReplica(mob);
        return (OpenHolds(mob) & Broken) != 0 &&
            !(s_applied.TryGetValue(mob, out var applied) && cue < applied.Place && (applied.Ids & ~Rooted) != 0);
    }

    // An own strike has run through the enemy's code, and the attack that it was winding up is gone.
    private static void Break(Mob mob)
    {
        long number = StrikeOf(MobsSynchronization.RegisteredReplica(mob), MobsSynchronization.FrameOf(mob));
        if (number == 0 || At(number).Lethal) return;
        At(number).Shove.Hold.Broke = true;
        Mark(number);
        CombatCounters.Broke.Add();
    }

    // The arrow that hits the hero now has left the enemy before the effect.
    internal static bool InFlight => t_scope is { Mob: 0, Own: true, Data.carrier: not null };

    // The effects that a keyframe from this place in the stream must leave alone. Behind: the next one has to be applied in full.
    internal static int KeptControls(Mob owner, long place, out bool behind)
    {
        behind = false;
        if (!AnyHold) return 0;
        int ids = Effects(OpenHolds(owner));
        if (!s_applied.TryGetValue(owner, out var applied) || applied.Told) return ids;
        behind = place != 0 && place < applied.Place;
        if (behind) return ids | Effects(applied.Ids);
        s_applied[owner] = applied with { Told = true };
        return ids;
    }

    // The places in the stream begin again, which also happens in the middle of a ticket. The next keyframe decides.
    internal static void ForgetPlaces() => s_applied.Clear();

    private static void DropTold()
    {
        foreach (var (mob, applied) in s_applied)
            if (applied.Told) s_applied.Remove(mob);
    }

    // The effects that the host has applied and no keyframe has named yet.
    private static int Untold(Mob owner) => s_applied.TryGetValue(owner, out var applied) && !applied.Told ? applied.Ids : 0;

    // The player has stopped this enemy, and no keyframe has said so yet.
    internal static bool Rests(Mob mob)
    {
        if (!AnyHold) return false;
        mob = MobsSynchronization.RegisteredReplica(mob);
        return OpenHolds(mob) != 0 || Untold(mob) != 0;
    }

    // The strike has its answer, or will never get one.
    private static void EndHold(Mob owner, int id, int ids, bool applied, long place)
    {
        if (applied)
        {
            if ((ids & Broken) != 0 && owner is Fly) MobsSynchronization.FinishBrokenBite(owner);
            if (place != 0) s_applied[owner] = (place, ids | Untold(owner), Told: false);
            // The host's enemy can have withstood it. Then the next keyframe looks like the last one.
            MobsSynchronization.ForgetAppliedAffects(id);
            return;
        }
        ids = Effects(ids) & ~Effects(OpenHolds(owner) | Untold(owner));
        if (ids != 0) MobsSynchronization.DropControl(owner, id, ids);
    }

    // ---- the guest's own actions ----

    private static bool IsOwnDevice(Entity device, InventItem? item) =>
        IsGuest && IsLocalHero(device.parent) && !KingWeaponHooks.IsAvatarItem(item);

    // A parry runs inside the hit on the hero. Its effects do not wait for the end of that hit: the host can refuse the counter
    // attack that follows, and offline the parry stuns all the same.
    private static void EndTrigger()
    {
        if (--t_trigger == 0 && s_sends) SendSlots(all: false);
    }

    // The stun and the push of a parry (#4897). The wrappers of KingWeaponHooks keep a mirrored shield away from every enemy.
    private static void Hook_BaseShield_applyStunAndBumpFromParry(Hook_BaseShield.orig_applyStunAndBumpFromParry orig, BaseShield self,
        AttackData attack)
    {
        if (!IsGuest || KingWeaponSupport.IsKingWeapon(self) || !IsLocalHero(self.owner))
        {
            orig(self, attack);
            return;
        }
        t_trigger++;
        try { orig(self, attack); }
        finally { EndTrigger(); }
    }

    private static void Hook_Ice_onTrigger(Hook_Ice.orig_onTrigger orig, Ice self)
    {
        if (!IsOwnDevice(self, self.item))
        {
            orig(self);
            return;
        }
        t_trigger++;
        try { orig(self); }
        finally { EndTrigger(); }
    }

    private static void Hook_Stunning_onTrigger(Hook_Stunning.orig_onTrigger orig, Stunning self)
    {
        if (!IsOwnDevice(self, self.item))
        {
            orig(self);
            return;
        }
        t_trigger++;
        try { orig(self); }
        finally { EndTrigger(); }
    }

    private static void Hook_RootBomb_onTrigger(Hook_RootBomb.orig_onTrigger orig, RootBomb self)
    {
        if (!IsOwnDevice(self, self.item))
        {
            orig(self);
            return;
        }
        t_trigger++;
        try { orig(self); }
        finally { EndTrigger(); }
    }

    // A smashed door pushes and stuns the enemies behind it (#6938), and nothing strikes them. A door is on the enemies' side, so only
    // a player smashes it. The Portable Door (#6964) strikes each of them, so it needs no scope.
    internal static void SmashDoor(Hook_Door.orig_onDie orig, Door door)
    {
        if (!IsGuest)
        {
            orig(door);
            return;
        }
        t_trigger++;
        try { orig(door); }
        finally { EndTrigger(); }
    }

    // The cooldown of the trap that lasts as long as it holds its victim.
    private const int TrapHold = 132120576;

    // The trap catches one enemy, holds it until the cooldown ends and is gone then (#18400).
    private static void Hook_RootTrap_fixedUpdate(Hook_RootTrap.orig_fixedUpdate orig, RootTrap self)
    {
        if (!IsGuest)
        {
            orig(self);
            return;
        }
        bool free = self.victim == null, outer = t_trap;
        t_trap = true;
        try { orig(self); }
        finally { t_trap = outer; }
        if (!free || self.victim is not { } victim || !IsOwnDevice(self, self.item)) return;

        if (self.cd is not { fastCheck: { } map } cooldown || !map.exists(TrapHold) || map.get(TrapHold) is not CdInst hold) return;
        // The trap has already taken the enemy's resistance off. The host's game does that itself.
        double seconds = hold.frames / cooldown.baseFps / (1 - victim.getAffectResist(CombatRecord.Controls[2]));
        t_trigger++;
        try
        {
            if (!LeavesToHost(victim, CombatRecord.Controls[2], seconds, Ref<double>.Null, null)) TakeControl(victim, CombatRecord.Controls[2], seconds);
        }
        finally { EndTrigger(); }
    }

    private static void Hook_Mob_onAffectChange(Hook_Mob.orig_onAffectChange orig, Mob self, int affect, bool added)
    {
        if (added || !IsGuest)
        {
            orig(self, affect, added);
            return;
        }
        nint outer = t_ending;
        t_ending = self.HashlinkPointer;
        try { orig(self, affect, added); }
        finally { t_ending = outer; }
    }

    // The Imp shortens every control (#20340). The host's Imp does it again, so it needs the time in front of that.
    private static void Hook_Imp_setAffectS(Hook_Imp.orig_setAffectS orig, Imp self, int affect, double seconds, Ref<double> value,
        bool? ignoreResist)
    {
        var outer = t_asked;
        t_asked = CombatRecord.Controls.Contains(affect) ? (self.HashlinkPointer, seconds) : default;
        try { orig(self, affect, seconds, value, ignoreResist); }
        finally { t_asked = outer; }
    }

    // Three bosses do more than their base class: Death (#10741) and Dooku (#10960) shorten every further control, and a stun stops
    // the spin of AmazonBrutal (#7204). None of that may happen on the guest's screen before the host's keyframe, and never because of
    // the partner's mirrored weapon, whose effects end in front of Mob.setAffectS.
    private static bool Leaves(Mob boss, int affect, double seconds, Ref<double> value, bool? ignoreResist) =>
        KingWeaponHooks.IsAvatarActing || SetsOwnAffect && LeavesToHost(boss, affect, seconds, value, ignoreResist);

    private static void Hook_Death_setAffectS(dc.en.mob.boss.death.Hook_Death.orig_setAffectS orig, dc.en.mob.boss.death.Death self, int affect,
        double seconds, Ref<double> value, bool? ignoreResist)
    {
        if (!Leaves(self, affect, seconds, value, ignoreResist)) orig(self, affect, seconds, value, ignoreResist);
    }

    private static void Hook_Dooku_setAffectS(dc.en.mob.boss.Hook_Dooku.orig_setAffectS orig, dc.en.mob.boss.Dooku self, int affect,
        double seconds, Ref<double> value, bool? ignoreResist)
    {
        if (!Leaves(self, affect, seconds, value, ignoreResist)) orig(self, affect, seconds, value, ignoreResist);
    }

    private static void Hook_AmazonBrutal_setAffectS(Hook_AmazonBrutal.orig_setAffectS orig, AmazonBrutal self, int affect, double seconds,
        Ref<double> value, bool? ignoreResist)
    {
        if (!Leaves(self, affect, seconds, value, ignoreResist)) orig(self, affect, seconds, value, ignoreResist);
    }
}
