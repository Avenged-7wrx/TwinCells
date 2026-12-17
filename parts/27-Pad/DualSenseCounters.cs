// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc.en;
using dc.hxd.res;
using dc.level;
using dc.tool.atk;
using dc.tool.weap;
using DeadCellsMultiplayerMod.Ghost;
using TwinCells.Platform.Haptics;
using Event = dc.level._LevelAudio.Event;
using King = dc.en.mob.boss.KingsHand;
using KingHook = dc.en.mob.boss.Hook_KingsHand;
using StompInfo = Hashlink.Virtuals.virtual_allowInAir_allowSameSkillNearby_breachResistance_charge_chargeAnim_chargeAnimSpd_coolDown_disableAnnounceFx_execAnim_execAnimSpd_fxId_hitFrame_id_ignoreGlobalCD_lockAiAfter_manual_power_props_radius_sfxCharge_sfxHit_sfxRelease_;

internal sealed partial class DualSenseFeedback
{
    private AttackData? _parried;

    // AttackData is pooled. A fresh init of the same object is a new contact.
    internal void RecycleAttack(AttackData attack)
    {
        if (_parried != null && Same(attack, _parried)) _parried = null;
        if (_dot != null && Same(attack, _dot)) _dot = null;
        if (_blocked != null && Same(attack, _blocked)) { _blocked = null; _blockedMob = null; }
        if (_deflected != null && Same(attack, _deflected)) _deflected = null;
        if (_delayedBoss.Attack != null && Same(attack, _delayedBoss.Attack)) _delayedBoss = default;
    }

    internal void Perfect(Hero hero, AttackData attack, BaseShield? shield)
    {
        const CatalogueCue cue = CatalogueCue.Parry;
        if (attack == null || Same(attack, _parried) ||
            CombatOwner(hero, cue, out int epoch) is not { } owner) return;
        _parried = attack;
        SoundClip? clip = null;
        if (owner is { Route: MotionRoute.Hd, Sound.Enabled: true })
        {
            // Hero's signal and the successful counter can be nested. Like C2
            // weapon hits, take only the active skill of the actual local shield.
            shield ??= hero.lastParryShield;
            if (shield != null && Same(shield.owner, hero) && !shield.disableSounds && !shield.customSoundManagement &&
                shield.get_curSkill()?.sfxHit is { } sound)
                clip = FindActionClip(owner, sound, SoundFamily.Parry, cue);
        }
        if (owner.Action(cue, 0, 1, clip, expectedEpoch: epoch)) CountClip(clip, SoundFamily.Parry);
    }

    internal struct StompContact
    {
        internal MotionSession? Owner;
        internal int Epoch;
        internal float Gain, Pan;
        internal double X;
        internal int Index;
        internal bool Requested;
        internal Sound? Sound;
        internal Event? Event;
    }

    internal StompContact StompAt(King boss, double x, int row)
    {
        var h = _hero;
        if (h == null || x < 0 || !double.IsFinite(x) || Candidate(h, CatalogueCue.Stomp) is not { } owner ||
            !Same(boss._level, _level) || !boss.isOnScreen || h.cy != row) return default;
        // The ground FX lies at (row + 1) * 24. Read feet before native knockback.
        // Never call distToGroundCase here: it walks the map down the column.
        double delta = (x - (h.cx + h.xr)) * 24;
        if (!(Math.Abs(delta) < 48 && Math.Abs(h.yr - 1) <= .05 && Math.Abs(h.dy + h.bdy) <= .001)) return default;
        return new() { Owner = owner, Epoch = owner.Epoch, X = x * 24, Pan = (float)(delta * _invHalfWidth),
            Gain = (float)(1 - Math.Abs(delta) / 48) };
    }

    internal void StompRequest(ref StompContact p, LevelAudio audio, Sound sound, Event? ev, double x, double? volume)
    {
        if (p.Requested || x != p.X || p.Owner is not { Route: MotionRoute.Hd, Sound.Enabled: true }) return;
        p.Requested = true;
        p.Sound = sound;
        if ((volume ?? 1) > 0 && CurrentSoundLevel(audio)) p.Event = ev;
    }

    internal void FinishStomp(in StompContact p)
    {
        const CatalogueCue cue = CatalogueCue.Stomp;
        if (p.Owner is not { } owner) return;
        if (!p.Requested)
        {
            if (Current(owner, p.Epoch, cue)) owner.Action(cue, p.Pan, p.Gain, expectedEpoch: p.Epoch);
        }
        else if (p.Event != null && owner.Epoch == p.Epoch && _hero != null && LocalFeedbackActor(_hero) &&
            !DeadCellsMultiplayerMod.Interaction.InteractionSync.InRemoteHapticAction)
            QueueSound(p.Event, p.Sound!, owner, null, 0, p.Pan, p.Gain, SoundFamily.Stomp, cue, p.Epoch);
    }
}

internal static partial class DualSenseHooks
{
    [ThreadStatic] private static DualSenseFeedback.StompContact s_stomp;

    private static AttackData AfterAttackInit(Hook_AttackData.orig_init orig, AttackData attack, dc.Entity source, object damage)
    {
        var result = orig(attack, source, damage);
        if (Active is { } f)
            try { f.RecycleAttack(attack); }
            catch (Exception ex) { f.Fault(ex); }
        return result;
    }

    private static void AfterParry(Hook_Hero.orig_onPerfectParry orig, Hero hero, AttackData attack)
    {
        orig(hero, attack);
        if (Active is { } f)
            try { f.Perfect(hero, attack, null); }
            catch (Exception ex) { f.Fault(ex); }
    }

    private static void AfterShieldCounter(Hook_BaseShield.orig_onShieldCounterSuccessful orig, BaseShield shield, AttackData attack, bool full)
    {
        orig(shield, attack, full);
        if (full && Active is { } f)
            try { if (shield.owner is Hero hero && !KingWeaponSupport.IsKingWeapon(shield)) f.Perfect(hero, attack, shield); }
            catch (Exception ex) { f.Fault(ex); }
    }

    private static void AroundStomp(KingHook.orig_stompHit orig, King boss, StompInfo info, double x, int row)
    {
        var outer = s_stomp;
        s_stomp = default;
        var f = Active;
        try
        {
            if (f != null)
                try { s_stomp = f.StompAt(boss, x, row); }
                catch (Exception ex) { f.Fault(ex); }
            orig(boss, info, x, row);
            if (s_stomp.Owner != null && f != null)
                try { f.FinishStomp(in s_stomp); }
                catch (Exception ex) { f.Fault(ex); }
        }
        finally { s_stomp = outer; }
    }
}
