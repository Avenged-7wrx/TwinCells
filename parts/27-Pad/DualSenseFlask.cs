// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc;
using dc.en;
using dc.hxd.res;
using dc.level;
using dc.tool.mainSkills;
using TwinCells.Platform.Haptics;
using Cure = dc.pow.Heal;
using Event = dc.level._LevelAudio.Event;

internal sealed partial class DualSenseFeedback
{
    // One active local attempt. The game has already decided success by the
    // time we compare the balance after onEnd. No inventory traversal or poll.
    private Heal? _flask;
    private MotionSession? _flaskSession, _riseSession;
    private Cure? _candidateCure, _healing;
    private int _flaskEpoch, _flaskBalance, _rise, _flaskSerial;
    private bool _drinking, _missingLife;

    internal void FlaskAttempt(Heal skill)
    {
        if (skill.hero is not { } hero || Candidate(hero,CatalogueCue.Flask) is not { } owner) return;
        _flask = skill;
        _flaskSession = owner;
        _flaskEpoch = owner.Epoch;
    }

    internal void CancelFlask(Heal skill)
    {
        if (!Same(skill, _flask)) return;
        _flask = null;
        _flaskSession = null;
        _drinking = false;
        _candidateCure = null;
    }

    // v35 HealFlask decrements HealBlackBoard.healings. CollectorFlask
    // removes SpecialFlask from inventory instead, before creating its cure.
    private static int Balance(Heal skill, Hero hero) => skill is CollectorFlask
        ? hero.inventory.items.length : skill.blackboard.healings;

    internal bool BeforeDrink(Heal skill)
    {
        if (_drinking || _flask == null || !Same(skill,_flask) || _flaskSession is not { } owner ||
            owner.Epoch != _flaskEpoch || _hero is not { } h || !Same(skill.hero,h) || !LocalFeedbackActor(h)) return false;
        _flaskBalance = Balance(skill,h);
        _missingLife = h.life < h.maxLife;
        _candidateCure = null;
        _drinking = true;
        return true;
    }

    internal void CureCreated(Cure cure, Entity patient, int amount)
    {
        if (_drinking && _missingLife && amount > 0 && Same(patient,_hero))
            _candidateCure = cure;
    }

    internal void CureEnded(Cure cure)
    {
        if (_candidateCure != null && Same(cure,_candidateCure)) _candidateCure = null;
        if (_healing == null || !Same(cure,_healing)) return;
        _riseSession?.EndVoice(CatalogueCue.HealRise,_rise);
        _riseSession = null;
        _healing = null;
        _rise = 0;
    }

    internal void ResetFlask()
    {
        _flask = null;
        _flaskSession = _riseSession = null;
        _healing = _candidateCure = null;
        _drinking = false;
        _rise = 0;
    }

    internal void AfterDrink(Heal skill, bool completed, LevelAudio? audio, Event? ev, Sound? sound)
    {
        const CatalogueCue cue = CatalogueCue.Flask;
        if (!_drinking) return;
        _drinking = false;
        var owner = _flaskSession;
        var cure = _candidateCure;
        _flaskSession = null;
        _flask = null;
        _candidateCure = null;
        if (!completed || owner == null || _flaskBalance <= 0 || _hero == null ||
            Balance(skill,_hero) >= _flaskBalance || !Current(owner,_flaskEpoch,cue)) return;
        if (_rise != 0) _riseSession?.EndVoice(CatalogueCue.HealRise,_rise);
        _rise = 0;
        _riseSession = owner;
        _healing = cure;
        int serial = unchecked(++_flaskSerial);
        if (ev != null && sound != null && owner is { Route: MotionRoute.Hd, Sound.Enabled: true })
        {
            if (CurrentSoundLevel(audio))
                QueueSound(ev,sound,owner,null,0,0,1,SoundFamily.Flask,cue,_flaskEpoch,episode:serial);
            return;
        }
        Drink(owner,_flaskEpoch,serial,owner.Now,null);
    }

    private void Drink(MotionSession owner, int epoch, int serial, long stamp, SoundClip? clip)
    {
        if (serial != _flaskSerial || !owner.Action(CatalogueCue.Flask,0,1,clip,stamp,epoch) || _healing == null) return;
        _rise = owner.BeginVoice(CatalogueCue.HealRise,epoch,110);
    }
}

internal static partial class DualSenseHooks
{
    private static void AfterFlaskStart(Hook_HealFlask.orig_onStart orig, HealFlask skill)
    {
        orig(skill);
        TryFlask(skill);
    }

    private static void AfterCollectorStart(Hook_CollectorFlask.orig_onStart orig, CollectorFlask skill)
    {
        orig(skill);
        TryFlask(skill);
    }

    private static void TryFlask(Heal skill)
    {
        if (Active is { } f)
            try { f.FlaskAttempt(skill); }
            catch (Exception ex) { f.Fault(ex); }
    }

    private static void BeforeFlaskCancel(Hook_HealFlask.orig_onCancel orig, HealFlask skill)
    {
        CancelDrink(skill);
        orig(skill);
    }

    private static void BeforeCollectorCancel(Hook_CollectorFlask.orig_onCancel orig, CollectorFlask skill)
    {
        CancelDrink(skill);
        orig(skill);
    }

    private static void CancelDrink(Heal skill)
    {
        if (Active is { } f)
            try { f.CancelFlask(skill); }
            catch (Exception ex) { f.Fault(ex); }
    }

    private static DualSenseFeedback? OpenDrink(Heal skill)
    {
        if (Active is { } f)
            try { if (f.BeforeDrink(skill)) return f; }
            catch (Exception ex) { f.Fault(ex); }
        return null;
    }

    private static void FinishDrink(DualSenseFeedback f, Heal skill, bool completed, in ContactScope outer)
    {
        var c = s_contact;
        s_contact = outer;
        try { f.AfterDrink(skill,completed,c.Level,c.Event,c.Sound); }
        catch (Exception ex) { f.Fault(ex); }
    }

    private static void AroundFlaskEnd(Hook_HealFlask.orig_onEnd orig, HealFlask skill)
    {
        if (OpenDrink(skill) is not { } f) { orig(skill); return; }
        var outer = s_contact;
        s_contact = new() { Family = SoundFamily.Flask };
        bool completed = false;
        try { orig(skill); completed = true; }
        finally { FinishDrink(f,skill,completed,in outer); }
    }

    private static void AroundCollectorEnd(Hook_CollectorFlask.orig_onEnd orig, CollectorFlask skill)
    {
        if (OpenDrink(skill) is not { } f) { orig(skill); return; }
        var outer = s_contact;
        s_contact = new() { Family = SoundFamily.Flask };
        bool completed = false;
        try { orig(skill); completed = true; }
        finally { FinishDrink(f,skill,completed,in outer); }
    }

    private static void AfterHealCreated(dc.pow.Hook__Heal.orig___constructor__ orig, Cure cure, Entity patient,
        int amount, double? duration, double? tick)
    {
        orig(cure,patient,amount,duration,tick);
        if (Active is { } f)
            try { f.CureCreated(cure,patient,amount); }
            catch (Exception ex) { f.Fault(ex); }
    }

    private static void BeforeHealEnd(dc.pow.Hook_Heal.orig_onEnd orig, Cure cure)
    {
        if (Active is { } f)
            try { f.CureEnded(cure); }
            catch (Exception ex) { f.Fault(ex); }
        orig(cure);
    }
}
