// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc.hxd.res;
using dc.tool;
using dc.tool.skill;
using dc.tool.weap;
using dc.tool.weap.sh;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Interaction;
using HaxeProxy.Runtime;
using TwinCells.Platform.Haptics;

internal sealed partial class DualSenseFeedback
{
    private Weapon? _held;
    private OldSkill? _heldSkill;
    private MotionSession? _heldOwner;
    private CatalogueCue _heldCue;
    private int _heldEpoch, _heldVoice;
    private long _lastChannelTick, _nextCharge;
    private double _maxCharge;

    internal void StopHeld()
    {
        if (_heldVoice != 0) _heldOwner?.EndVoice(_heldCue,_heldVoice);
        _held = null;
        _heldSkill = null;
        _heldOwner = null;
        _heldVoice = 0;
    }

    internal void StopHeld(Weapon weapon)
    {
        if (Same(_held,weapon) && !InteractionSync.InRemoteHapticAction) StopHeld();
    }

    internal void StopHeld(OldSkill skill)
    {
        if (Same(_heldSkill,skill) && !InteractionSync.InRemoteHapticAction) StopHeld();
    }

    private MotionSession? ChannelOwner(Weapon weapon, CatalogueCue cue)
    {
        if (_hero == null || !Same(weapon.owner,_hero) || KingWeaponSupport.IsKingWeapon(weapon) ||
            Candidate(_hero,cue) is not { Route: MotionRoute.Hd } owner ||
            owner.Sound.Enabled && !owner.Sound.Hits) return null;
        return owner;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private SoundClip? ChannelClip(MotionSession owner, Weapon weapon, Sound? sound, SoundFamily family, CatalogueCue cue)
    {
        if (sound == null || !owner.Sound.Enabled || weapon.disableSounds || weapon.customSoundManagement) return null;
        var clip = FindActionClip(owner,sound,family,cue);
        CountClip(clip,family);
        return clip;
    }

    internal void Prepared(WeaponSkill skill)
    {
        var weapon = skill.weapon;
        if (weapon is not (Club or Katana or BehemothHammer) || !skill.hasDynamicCharge) return;
        int stage = weapon._cycle;
        if (weapon is Club ? stage is not (0 or 2 or 4) : weapon is Katana ? stage != 3 : stage != 0) return;
        const CatalogueCue cue = CatalogueCue.Charge;
        if (Same(_heldSkill,skill) || !(skill.chargeF > 0) || weapon.owner is not dc.en.Hero hero ||
            CombatOwner(hero,cue,out int epoch) is not { Route: MotionRoute.Hd } m ||
            KingWeaponSupport.IsKingWeapon(weapon)) return;
        long now = m.Now;
        if (now < _nextCharge) return;
        double max = skill.chargeMaxF * skill.chargeMul;
        if (!(max > 0) || !double.IsFinite(max)) return;
        if (_heldOwner != null) StopHeld();
        var clip = m.Sound.Enabled ? ChannelClip(m,weapon,skill.sfxCharge,SoundFamily.Charge,cue) : null;
        m.ChargeProgress(0);
        _heldVoice = m.BeginVoice(cue,epoch,clip:clip,stamp:now);
        if (_heldVoice == 0) return;
        _nextCharge = now + 110;
        _held = weapon;
        _heldSkill = skill;
        _maxCharge = max;
        _heldCue = cue;
        _heldOwner = m;
        _heldEpoch = epoch;
    }

    // The pinned tick precedes the first release. Only a witnessed local tick
    // can arm this fallback. An arbitrary clip or a replicated release cannot.
    internal void ChannelTick(Weapon weapon, CatalogueCue cue)
    {
        if (ChannelOwner(weapon,cue) is not { } m) return;
        if (!Same(weapon,_held) || m != _heldOwner || _heldEpoch != m.Epoch || cue != _heldCue)
        {
            StopHeld();
            _held = weapon;
            _heldSkill = weapon.get_curSkill();
            _heldOwner = m;
            _heldEpoch = m.Epoch;
            _heldCue = cue;
        }
        _lastChannelTick = m.Now;
        if (cue == CatalogueCue.Chain && _heldVoice == 0 && ((WiggleWhip)weapon).shouldUpdateChain)
            StartChannel(weapon,null,SoundFamily.None);
    }

    internal void ChannelReleased(Weapon weapon, OldSkill? skill)
    {
        if (_heldVoice != 0 || !Same(_held,weapon) || !ChannelActive(weapon) ||
            skill != null && !Same(_heldSkill,skill)) return;
        StartChannel(weapon,_heldSkill?.sfxRelease,
            weapon is FlameThrower ? SoundFamily.Flame : SoundFamily.Lightning);
    }

    private void StartChannel(Weapon weapon, Sound? sound, SoundFamily family)
    {
        if (_heldOwner is not { } m || !Current(m,_heldEpoch,_heldCue)) return;
        PublishChannel(m,weapon,sound,family);
    }

    // Only after Current or CombatOwner. Do not query the foreground
    // window twice when an already checked 30 Hz sample starts the voice.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void PublishChannel(MotionSession m, Weapon weapon, Sound? sound, SoundFamily family)
    {
        var clip = ChannelClip(m,weapon,sound,family,_heldCue);
        _heldVoice = m.BeginVoice(_heldCue,_heldEpoch,clip:clip);
        if (_heldVoice == 0) StopHeld();
    }

    internal void ElectricalHold(ThunderShield shield, Sound? sound)
    {
        if (!shield.isHoldingAndLightning || Same(shield,_held) || shield.owner is not dc.en.Hero hero ||
            CombatOwner(hero,CatalogueCue.Thunder,out int epoch) is not { Route: MotionRoute.Hd } m ||
            KingWeaponSupport.IsKingWeapon(shield)) return;
        if (_heldOwner != null) StopHeld();
        _held = shield;
        _heldSkill = shield.get_curSkill();
        _heldOwner = m;
        _heldEpoch = epoch;
        _heldCue = CatalogueCue.Thunder;
        PublishChannel(m,shield,sound,SoundFamily.Thunder);
    }

    internal void WhipSwing(LightningWhip weapon, WeaponSkill? skill)
    {
        const CatalogueCue cue = CatalogueCue.Whip;
        if (weapon.owner is not dc.en.Hero hero || CombatOwner(hero,cue,out int epoch) is not { Route: MotionRoute.Hd } m ||
            KingWeaponSupport.IsKingWeapon(weapon)) return;
        var clip = m.Sound.Enabled ? ChannelClip(m,weapon,skill?.sfxRelease,SoundFamily.Whip,cue) : null;
        m.Action(cue,0,1,clip,expectedEpoch:epoch);
    }

    private static bool ChannelActive(Weapon w) => w switch
    {
        FlameThrower flame => flame.firing, Lightning lightning => lightning.active,
        WiggleWhip whip => whip.shouldUpdateChain, ThunderShield shield => shield.isHoldingAndLightning,
        _ => false
    };

    internal void SampleHeld()
    {
        var w = _held;
        if (w == null || _heldOwner is not { } m) return;
        if (w.destroyed || !Same(w.owner,_hero) || !Current(m,_heldEpoch,_heldCue) ||
            _heldSkill != null && !Same(_heldSkill,w.get_curSkill()))
        {
            StopHeld();
            return;
        }
        if (_heldCue == CatalogueCue.Charge)
        {
            double remaining = _heldSkill!.chargeF;
            if (!(remaining >= 0) || !double.IsFinite(remaining)) StopHeld();
            else m.ChargeProgress((float)(1 - remaining / _maxCharge));
            return;
        }
        if (!ChannelActive(w))
        {
            if (_heldVoice != 0 || m.Now - _lastChannelTick > 66) StopHeld();
            return;
        }
        if (_heldVoice == 0)
        {
            if (m.Now - _lastChannelTick > 66) StopHeld();
            else PublishChannel(m,w,null,SoundFamily.None);
        }
    }
}

internal static partial class DualSenseHooks
{
    [ThreadStatic] private static bool s_holding;
    [ThreadStatic] private static Sound? s_holdSound;

    private static void AfterFlameTick(Hook_FlameThrower.orig_tick orig, FlameThrower self)
    {
        orig(self);
        if (Active is { } f)
            try { f.ChannelTick(self,CatalogueCue.Flame); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void AfterLightningTick(Hook_Lightning.orig_tick orig, Lightning self)
    {
        orig(self);
        if (Active is { } f)
            try { f.ChannelTick(self,CatalogueCue.Arc); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void AfterChainTick(Hook_WiggleWhip.orig_tick orig, WiggleWhip self, double r)
    {
        orig(self,r);
        if (Active is { } f)
            try { f.ChannelTick(self,CatalogueCue.Chain); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void AfterReleaseSfx(Hook_Weapon.orig_playReleaseSfx orig, Weapon self, double? volume,
        HlFunc<bool> hold, Ref<bool> loop, double? fade, double? pitch)
    {
        orig(self,volume,hold,loop,fade,pitch);
        if (self is FlameThrower && Active is { } f)
            try { f.ChannelReleased(self,null); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void AfterSkillReleaseSfx(Hook_OldSkill.orig_playReleaseSfx orig, OldSkill self, double? volume,
        HlFunc<bool> hold, Ref<bool> loop, Ref<double> fade, double? pitch)
    {
        orig(self,volume,hold,loop,fade,pitch);
        if (self is WeaponSkill skill && Active is { } f)
            try { if (skill.weapon is Lightning w) f.ChannelReleased(w,skill); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void AroundElectricalHold(Hook_ThunderShield.orig_onShieldHolding orig, ThunderShield self, double ratio)
    {
        ref var tone = ref s_holdSound;
        ref var holding = ref s_holding;
        var previous = tone;
        bool outer = holding;
        holding = true;
        tone = null;
        try
        {
            orig(self,ratio);
            if (Active is { } f)
                try { f.ElectricalHold(self,tone); }
                catch (Exception e) { f.Fault(e); }
        }
        finally { holding = outer; tone = previous; }
    }

    private static void AfterElectricalHold(Hook_ThunderShield.orig_onShieldReleased orig, ThunderShield self)
    {
        orig(self);
        if (Active is { } f)
            try { f.StopHeld(self); }
            catch (Exception e) { f.Fault(e); }
    }

    private static bool AroundWhipSwing(Hook_LightningWhip.orig_onExecute orig, LightningWhip self)
    {
        var f = Active;
        WeaponSkill? skill = null;
        if (f != null)
            try { skill = self.get_curSkill(); }
            catch (Exception e) { f.Fault(e); }
        bool success = orig(self);
        if (success && f != null)
            try { f.WhipSwing(self,skill); }
            catch (Exception e) { f.Fault(e); }
        return success;
    }

    private static bool AfterChargePrepare(Hook_OldSkill.orig_prepare orig, OldSkill self, int? data)
    {
        bool ok = orig(self,data);
        if (ok && self is WeaponSkill skill && Active is { } f)
            try { f.Prepared(skill); }
            catch (Exception e) { f.Fault(e); }
        return ok;
    }

    private static void BeforeChargeExecute(Hook_OldSkill.orig_execute orig, OldSkill self, double? ratio)
    {
        if (Active is { } f)
            try { f.StopHeld(self); }
            catch (Exception e) { f.Fault(e); }
        orig(self,ratio);
    }

    private static void AfterChargeReset(Hook_OldSkill.orig_resetCharge orig, OldSkill self)
    {
        orig(self);
        if (Active is { } f)
            try { f.StopHeld(self); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void BeforeChargeDispose(Hook_OldSkill.orig_onDispose orig, OldSkill self)
    {
        if (Active is { } f)
            try { f.StopHeld(self); }
            catch (Exception e) { f.Fault(e); }
        orig(self);
    }

    private static void AfterWeaponInterrupt(Hook_Weapon.orig_interrupt orig, Weapon self)
    {
        orig(self);
        if (Active is { } f)
            try { f.StopHeld(self); }
            catch (Exception e) { f.Fault(e); }
    }
}
