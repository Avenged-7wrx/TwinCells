using System;
using dc.en;
using dc.tool;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Ghost;
using ModCore.Utilities;
using Entity = dc.Entity;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

// Whose strike is it, and how much HP did it really take? Both are decided around AttackUtils.hit, on the
// game thread. Native code recycles AttackData, so nothing here outlives the strike. Top-level like CombatRules.
// GuestStrikes.Ring.cs keeps what the guest has reported until the host answers.
internal static partial class GuestStrikes
{
    private const int BleedAffect = 89, FreezeAffect = 23, LightningAuraAffect = 114;

    // The AttackUtils.hit (or own bleed) that is running now. Attack is zero for a bleed. Mob is zero, and Own
    // true, while the local hero is being hit.
    internal readonly record struct Scope(nint Mob, nint Attack, bool Own)
    {
        internal AttackData? Data { get; init; }
    }

    // Entity.applyAttackResult writes life, then calls beforeTryToPreventDeath, tryToPreventDeath and onDamage.
    // Only the first callback knows the HP before the strike. After is the HP before a death can be prevented.
    // A filled capture has not been reported yet.
    internal readonly record struct Capture(nint Mob, nint Attack, int Before, int After, bool Avatar)
    {
        // The mod kept a lethally hit elite at one HP. The strike is still a kill.
        internal bool Pinned { get; init; }
    }

    [ThreadStatic] private static Scope t_scope;
    [ThreadStatic] private static Capture t_capture;
    [ThreadStatic] private static nint t_terrain;
    // The target's own share in the damage of the last strike. The host applies its own mob's share instead.
    [ThreadStatic] private static (nint Attack, double Share) t_reduce;

    internal static void Install()
    {
        Hook_Mob.onTouchWall += Hook_Mob_onTouchWall;
        Hook_Mob.onLand += Hook_Mob_onLand;
        Hook_Mob.onTouch += Hook_Mob_onTouch;
        Hook_AttackTargetImpl.computeReduceMul += Hook_AttackTargetImpl_computeReduceMul;
        Hook_AttackTargetImpl.applyHit += Hook_AttackTargetImpl_applyHit;
        HostStrikes.Install();
        CombatWire.Installed(CombatWire.Strikes);
        // GuestStrikes.Control.cs
        Hook_Mob.onAffectChange += Hook_Mob_onAffectChange;
        dc.en.mob.Hook_Imp.setAffectS += Hook_Imp_setAffectS;
        dc.en.mob.boss.death.Hook_Death.setAffectS += Hook_Death_setAffectS;
        dc.en.mob.boss.Hook_Dooku.setAffectS += Hook_Dooku_setAffectS;
        dc.en.mob.Hook_AmazonBrutal.setAffectS += Hook_AmazonBrutal_setAffectS;
        dc.en.mob.boss.Hook_Collector.fixedUpdate += MobsSynchronization.Hook_Collector_fixedUpdate;
        dc.en.mob.boss.Hook_KingsHand.fixedUpdate += MobsSynchronization.Hook_KingsHand_fixedUpdate;
        dc.tool.weap.Hook_BaseShield.applyStunAndBumpFromParry += Hook_BaseShield_applyStunAndBumpFromParry;
        dc.en.gr.Hook_Ice.onTrigger += Hook_Ice_onTrigger;
        dc.en.gr.Hook_Stunning.onTrigger += Hook_Stunning_onTrigger;
        dc.en.gr.Hook_RootBomb.onTrigger += Hook_RootBomb_onTrigger;
        dc.en.active.Hook_RootTrap.fixedUpdate += Hook_RootTrap_fixedUpdate;
        CombatWire.Installed(CombatWire.Controls);
        // Only the corrected number hangs on this one.
        try { dc.ui.Hook__PopDamage.create += Hook__PopDamage_create; }
        catch (Exception) { return; }
    }

    private static double Hook_AttackTargetImpl_computeReduceMul(Hook_AttackTargetImpl.orig_computeReduceMul orig,
        AttackTargetImpl self, AttackData attack)
    {
        HostStrikes.ApplyType(attack);
        double share = orig(self, attack);
        if (attack != null && IsGuest) t_reduce = (attack.HashlinkPointer, share);
        return share;
    }

    internal static void Run(Hook__AttackUtils.orig_hit orig, AttackData attack, Mob mob, NetNode net)
    {
        bool own = false;
        if (!net.IsHost)
        {
            own = IsOwn(mob, attack);
            // The host simulates this strike and reports it. A second copy here would show its number twice
            // and let the bar fall and jump back.
            if (!own && !MobsSynchronization.GuestOwns(mob) && MobsSynchronization.IsSyncMob(mob) && MobsSynchronization.TryGetMobSyncId(mob, out int id) &&
                id > 0 && CombatRules.Shared(mob))
            {
                Skip(attack);
                CombatCounters.ForeignSkip.Add();
                return;
            }
        }

        // The game can have used the attack for something else when the strike is over.
        bool tick = own && attack.hasTag(29);
        // onHit and the extra-damage effects call AttackUtils.hit again before this one returns.
        var scope = t_scope;
        var capture = t_capture;
        var reduce = t_reduce;
        t_scope = new(mob.HashlinkPointer, attack.HashlinkPointer, own) { Data = attack };
        t_capture = default;
        try { orig(attack, mob); }
        finally
        {
            try
            {
                Finish(mob);
                if (own && !tick) Withstood(mob);
            }
            finally
            {
                t_scope = scope;
                t_capture = capture;
                t_reduce = reduce;
                ActionOver();
            }
        }
    }

    // A class can keep a strike away from Mob.onDamage, as a hidden Tick does. Report it at the latest when it dies
    // or when AttackUtils.hit returns.
    internal static void Finish(Mob? mob)
    {
        var open = t_capture;
        if (open.Attack == 0 || t_scope.Data is not { } attack || t_scope.Attack != open.Attack ||
            mob == null || mob.HashlinkPointer != open.Mob) return;
        t_capture = default;
        MobsSynchronization.ReportStrike(mob, attack, open);
    }

    // A strike on an enemy without a source, inside a hit on the local hero, answers that hit (Retaliation).
    internal static void RunOnHero(Hook__AttackUtils.orig_hit orig, AttackData attack, Entity target)
    {
        if (!IsGuest || !IsLocalHero(target))
        {
            orig(attack, target);
            return;
        }
        var outer = t_scope;
        t_scope = new(0, 0, true) { Data = attack };
        try { orig(attack, target); }
        finally
        {
            t_scope = outer;
            ActionOver();
        }
    }

    // The caller asks AttackData.isSuccess, which is false from now on. A bullet compares hitResult with the
    // game's own Miss object instead. This is another object, so a mirrored arrow still stops at the enemy.
    internal static void Skip(AttackData attack) => attack.hitResult = new dc.HitResult.Miss();

    internal static bool IsOwn(Mob mob, AttackData attack)
    {
        nint target = mob.HashlinkPointer;
        // The host's mob hits the same wall or floor and takes this damage itself. A strike that threw it has brought the
        // affect that the wall asks for.
        if (t_terrain != 0 && t_terrain == target) return false;
        if (MobsSynchronization.IsDamageFromLocalPlayer(attack)) return true;

        var source = attack.source;
        // Perks, marks and a bleed explosion add strikes without any source to the strike that caused them.
        if (source == null)
            return t_scope.Own && (t_scope.Mob == target || t_scope.Mob == 0) &&
                attack.carrier == null && attack.sourceWeapon == null;
        // The hero's LightningAoe affix names the enemy that it burns as the source.
        if (source is Mob)
            return source.HashlinkPointer == target && LocalHero?.hasAffect(LightningAuraAffect) == true;
        if (source is Hero or KingSkin) return false;

        // Traps, turrets, grenades and pets attack under their own name. The host does not simulate them.
        var item = SourceItem(source) ?? attack.sourceItem;
        if (KingWeaponHooks.IsAvatarItem(item)) return false;
        // A corpse explodes because the guest's DeathExplosion affix marked the enemy. The kill bomb of his
        // P_DeathBomb perk has the dead enemy as its parent. The host's enemy dies without either.
        if (source is BodyPart || source is Grenade { parent: Mob }) return true;
        if (source.parent is { } parent) return IsLocalHero(parent);
        // These never store their owner in Entity.parent. A partner's copy does not exist on this seat.
        return item != null || source is Homunculus || source is CaltropBase caltrop && IsLocalHero(caltrop.hero);
    }

    private static InventItem? SourceItem(Entity source) => source switch
    {
        Active active => active.item,
        Pet pet => pet.item,
        dc.en.gr.GrenadeSkill grenade => grenade.item,
        dc.en.gr.RepeledGrenade grenade => grenade.item,
        _ => null
    };

    private static Hero? LocalHero => ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;

    private static bool IsLocalHero(Entity? entity) =>
        MobsSynchronization.IsSameEntityForDamage(entity, ModEntry.me) ||
        MobsSynchronization.IsSameEntityForDamage(entity, ModCore.Modules.Game.Instance?.HeroInstance);

    // Decided once, before the strike ran. Its AttackData may have been recycled since.
    internal static bool Owns(Mob mob, AttackData attack) =>
        Running(mob.HashlinkPointer, attack.HashlinkPointer) ? t_scope.Own : IsOwn(mob, attack);

    // The bleed stack that reaches the limit explodes inside Mob.setAffectS. The host never gets the guest's
    // stacks. Presence that a keyframe installs is not the guest's.
    internal static bool IsOwnBleed(int affect) => affect == BleedAffect && SetsOwnAffect;

    // The guest's game sets an affect. The mod is not installing the presence that a keyframe asks for.
    internal static bool SetsOwnAffect => IsGuest && MobsSynchronization.suppressClientAffectDirtyDepth == 0;

    internal static Scope EnterBleed(Mob mob)
    {
        var outer = t_scope;
        t_scope = new(mob.HashlinkPointer, 0, true);
        return outer;
    }

    internal static void Leave(Scope outer) => t_scope = outer;

    internal static void Record(Mob mob, AttackData attack, double previousLife)
    {
        nint target = mob.HashlinkPointer, strike = attack.HashlinkPointer;
        t_capture = new(target, strike, (int)previousLife, mob.life, LeakedAvatar(mob, attack, target, strike));
    }

    internal static void Pin() => t_capture = t_capture with { Pinned = true };

    // Life is already reduced when onDamage runs.
    internal static Capture Take(Mob mob, AttackData attack)
    {
        nint target = mob.HashlinkPointer, strike = attack.HashlinkPointer;
        var capture = t_capture;
        if (capture.Mob == target && capture.Attack == strike)
        {
            t_capture = default;
            return capture;
        }
        int after = mob.life;
        return new(target, strike, Math.Max(after, 0) + Math.Max(attack.inflictedDmg, 0), after,
            LeakedAvatar(mob, attack, target, strike));
    }

    // What the host needs to repeat this strike. Read before Mob.onDamage runs.
    internal static StrikeTerms Terms(Mob mob, AttackData attack, string? source)
    {
        uint tags = 0;
        foreach (byte tag in CombatRecord.NativeTags)
            if (attack.hasTag(tag)) tags |= 1u << tag;
        if ((tags & 1u << 8) == 0 && attack.affixes != null &&
            attack.hasAffix(s_ignoreShield ??= "IgnoreGlobalShield".AsHaxeString())) tags |= 1u << 8;
        // The host's enemy keeps its ice if the guest's has kept it.
        if ((tags & 1u << 29) != 0 || mob.hasAffect(FreezeAffect)) tags |= 1u << 13;
        if (attack.carrier != null) tags |= 1u << CombatRecord.Carrier;
        double breach = Math.Round(attack.breachBonus * 1000);
        return new(Damage(attack), tags, Kind(attack),
            double.IsFinite(breach) ? (short)Math.Clamp(breach, short.MinValue, short.MaxValue) : (short)0, Side(mob, attack), source);
    }
    private static dc.String? s_ignoreShield;

    internal static byte Kind(AttackData attack) => (byte)Math.Clamp(attack.dmgType?.RawIndex ?? 0, 0, 11);

    // AttackUtils.updateDamages multiplies the target's share into rawFinalDmg, and then takes off cap and negation.
    // Undo all three. The host's mob has its own.
    private static int Damage(AttackData attack)
    {
        double damage = attack.finalDmg;
        if (AttackUtils.Class?.computeFinalDmg is { } final)
        {
            double raw = attack.rawFinalDmg, share = t_reduce.Attack == attack.HashlinkPointer ? t_reduce.Share : 1;
            // The native result is cut to an integer, so 20 * 0.7 / 0.7 must be 20 again.
            if (share > 0 && share != 1) raw = Math.Round(raw / share, 6);
            damage = Math.Max(damage, final(attack, raw, -1.0));
        }
        return (int)Math.Clamp(damage, 1, CombatRecord.MaxDamage);
    }

    // -1 for a strike from the left of the enemy, 1 from the right, 0 for one that never faces it. The same rule as
    // AttackTargetImpl.isFacingAttack (#6817), which judges a projectile by its flight, up to 72 degrees from the
    // horizontal, and everything else by its place. Nothing guards against a strike without a source or against a steep shot.
    private static sbyte Side(Mob mob, AttackData attack)
    {
        const double Cone = .4 * Math.PI;
        var from = attack.carrier ?? attack.source;
        if (from == null) return 0;
        if (from is Bullet)
        {
            double angle = Math.Abs(Math.Atan2(from.dy + from.bdy, from.dx + from.bdx));
            return angle <= Cone ? (sbyte)-1 : Math.PI - angle <= Cone ? (sbyte)1 : (sbyte)0;
        }
        // Compared as the game does it. A difference of the four parts is not zero for a strike whose source is the enemy itself.
        double place = from.cx + from.xr, own = mob.cx + mob.xr;
        return !double.IsFinite(place - own) ? (sbyte)0 : place < own ? (sbyte)-1 : (sbyte)1;
    }

    private static bool Running(nint mob, nint attack) => t_scope.Mob == mob && t_scope.Attack == attack && attack != 0;

    // The hit handler skips the avatars' strikes. One that still arrives took a path around it.
    private static bool LeakedAvatar(Mob mob, AttackData attack, nint target, nint strike)
    {
        if (Running(target, strike) || LobbySession.NetRef is not { IsAlive: true } ||
            !KingWeaponHooks.ShouldSuppressDamageFromKingWeapon(mob, attack)) return false;
        CombatCounters.AvatarLeak.Add();
        return true;
    }

    private static bool IsGuest => LobbySession.NetRef is { IsAlive: true, IsHost: false };

    private static void Hook_Mob_onTouchWall(Hook_Mob.orig_onTouchWall orig, Mob self, int dir)
    {
        if (!IsGuest)
        {
            orig(self, dir);
            return;
        }
        var outer = t_terrain;
        var thrown = t_thrown;
        t_terrain = self.HashlinkPointer;
        t_thrown = self.hasAffect(CombatRecord.Wall) ? self : null;
        try { orig(self, dir); }
        finally
        {
            t_terrain = outer;
            t_thrown = thrown;
        }
    }

    private static void Hook_Mob_onLand(Hook_Mob.orig_onLand orig, Mob self, double height)
    {
        if (!IsGuest)
        {
            orig(self, height);
            return;
        }
        var outer = t_terrain;
        t_terrain = self.HashlinkPointer;
        try { orig(self, height); }
        finally { t_terrain = outer; }
    }
}
