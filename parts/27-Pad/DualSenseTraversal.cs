// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc.en;
using dc.en.inter;
using dc.tool.mainSkills;
using DeadCellsMultiplayerMod.Interaction;
using HaxeProxy.Runtime;
using TwinCells.Platform.Haptics;

internal sealed partial class DualSenseFeedback
{
    private MotionSession? _fallSession, _diveSession, _ladderSession, _floorSession;
    private int _fallEpoch, _fallVoice, _diveEpoch, _ladderEpoch, _floorEpoch;
    private long _fallSince, _sampleThirds, _nextHand, _floorUntil;
    private bool _rightHand;
    private int _handCount;
    private readonly long[] _hands = new long[8];
    private DiveAttack? _diving;
    private DualSenseHooks.ContactScope _impact;

    internal void ResetTraversal()
    {
        StopFall();
        _floorSession = _ladderSession = _diveSession = null;
        _diving = null;
        _impact = default;
        _sampleThirds = _nextHand = 0;
        Array.Clear(_hands);
    }

    internal void StopFall()
    {
        if (_fallVoice != 0) _fallSession?.EndVoice(CatalogueCue.Fall,_fallVoice);
        _fallSession = null;
        _fallVoice = 0;
    }

    internal void MovedAway(Hero hero)
    {
        if (LocalFeedbackActor(hero) && !InteractionSync.InRemoteHapticAction) ResetTraversal();
    }

    // One post-update hook, one actor and at most thirty scalar samples per second.
    // Time is in thirds of a millisecond to avoid rounding up the 30 Hz cadence.
    internal void SampleHero(Hero hero)
    {
        if (!LocalFeedbackActor(hero) || InteractionSync.InRemoteHapticAction) return;
        var owner = _output?.MovementCandidate;
        var clock = owner ?? _heldOwner ?? SoundOwner;
        if (clock is not { Route: MotionRoute.Hd }) { StopHeld(); StopFall(); return; }
        long now = clock.Now;
        if (now * 3 < _sampleThirds) return;
        // Preserve the phase over missed frames. In particular a 167 ms
        // sample is followed by 200 ms, not 201 ms.
        _sampleThirds = now*3+100-(_sampleThirds == 0 ? 0 : (now*3-_sampleThirds)%100);
        if (_held != null) SampleHeld();
        ScanTraps(clock,now);
        if (owner == null) { StopFall(); return; }
        int epoch = owner.Epoch;
        if ((_diving != null && _diveSession == owner && _diveEpoch == epoch) ||
            !(hero.dy + hero.bdy > 0) || _movementOptions?.gamepadRumble != true || hero.life <= 0)
        {
            StopFall();
            return;
        }
        if (_fallSession != owner || _fallEpoch != epoch)
        {
            StopFall();
            _fallSession = owner;
            _fallEpoch = epoch;
            _fallSince = now;
            return;
        }
        if (_fallVoice != 0 || now - _fallSince < 180) return;
        // The catalogue threshold is in tiles. getCurFallHeight normalises
        // this pixel delta to six tiles and walks Cooldown, so don't call it.
        if ((hero.cy+hero.yr)*24-hero.fallStartY >= 1.7*24 && Current(owner,epoch,CatalogueCue.Fall))
            _fallVoice = owner.BeginVoice(CatalogueCue.Fall,epoch);
    }

    internal void StartedDive(DiveAttack skill)
    {
        var hero = skill.hero;
        if (hero == null || !LocalFeedbackActor(hero) || InteractionSync.InRemoteHapticAction) return;
        StopFall();
        if (Candidate(hero,CatalogueCue.Dive) is not { } m || !skill.isActive() ||
            (Math.Abs(hero.yr-1) <= .05 && Math.Abs(hero.dy+hero.bdy) <= .001)) return;
        int epoch = m.Epoch;
        if (!Current(m,epoch,CatalogueCue.Dive)) return;
        _diving = skill;
        _diveSession = m;
        _diveEpoch = epoch;
        if (m.Route == MotionRoute.Hd) m.Action(CatalogueCue.DiveStart,0,1,expectedEpoch:epoch);
    }

    internal void EndDive(DiveAttack skill)
    {
        if (_diving != null && Same(skill,_diving)) _diving = null;
    }

    internal MotionSession? DiveImpact(DiveAttack skill)
    {
        if (_diving == null || InteractionSync.InRemoteHapticAction || !Same(_diving,skill) || !Same(skill.hero,_hero) ||
            _diveSession is not { } m || _diveEpoch != m.Epoch || !skill.isActive()) return null;
        _diving = null;
        return m;
    }

    internal void HeavyContact(in DualSenseHooks.ContactScope contact)
    {
        if (InLanding) _impact = contact;
        else if (!BrokeHere(contact.Owner!)) PlayContact(in contact,CatalogueCue.Dive,0);
    }

    private bool BrokeHere(MotionSession m) =>
        _floorSession == m && _floorEpoch == m.Epoch && m.Now < _floorUntil;

    internal void ClearImpact() => _impact = default;

    internal bool ReplaceLanding(Hero hero)
    {
        var hit = _impact;
        _impact = default;
        if (!LocalFeedbackActor(hero)) return false;
        StopFall();
        if (_floorSession != null && BrokeHere(_floorSession)) return true;
        if (hit.Owner == null) return false;
        PlayContact(in hit,CatalogueCue.Dive,0);
        return true;
    }

    internal void ExitLadder(Hero hero)
    {
        if (LocalFeedbackActor(hero) && !InteractionSync.InRemoteHapticAction) _ladderSession = null;
    }

    internal void Hand(Hero hero, in DualSenseHooks.ContactScope contact)
    {
        if (Candidate(hero,CatalogueCue.Climb) is not { Route: MotionRoute.Hd } owner) return;
        StopFall();
        long now = owner.Now;
        int epoch = owner.Epoch;
        if (_ladderSession != owner || _ladderEpoch != epoch)
        {
            _ladderSession = owner;
            _ladderEpoch = epoch;
            _rightHand = false;
        }
        float pan = _rightHand ? 1 : -1;
        _rightHand = !_rightHand;
        if (now < _nextHand || now < _hands[_handCount]) return;
        _nextHand = now+105;
        _hands[_handCount] = now+1000;
        _handCount = (_handCount+1)&7;
        var c = contact;
        c.Owner = owner;
        c.Epoch = epoch;
        PlayContact(in c,CatalogueCue.Climb,pan);
    }

    internal void FloorImpact(in DualSenseHooks.ContactScope c)
    {
        if (c.Owner is not { } owner || !Current(owner,c.Epoch,CatalogueCue.BreakFloor)) return;
        _floorSession = owner;
        _floorEpoch = c.Epoch;
        _floorUntil = owner.Now+130;
        StopFall();
        PlayContact(in c,CatalogueCue.BreakFloor,0,true);
    }

    internal bool LocalTile(BreakableGround ground) => ground.isOnScreen && Same(ground._level,_level);

    internal MotionSession? VineSource(VineLadder ladder, Hero hero) =>
        Candidate(hero,CatalogueCue.Vine) is { Route: MotionRoute.Hd } m &&
        Same(_level,ladder._level) && !ladder.used ? m : null;

    internal void PlayContact(in DualSenseHooks.ContactScope c, CatalogueCue cue, float pan, bool validated = false)
    {
        if (c.Owner is not { } owner || !validated && !Current(owner,c.Epoch,cue)) return;
        if (owner is { Route: MotionRoute.Hd, Sound.Enabled: true } && c.Event != null)
        {
            if (CurrentSoundLevel(c.Level))
                QueueSound(c.Event,c.Sound!,owner,null,0,pan,1,c.Family,cue,c.Epoch);
            return;
        }
        owner.Action(cue,pan,1,expectedEpoch:c.Epoch);
    }

    internal MotionSession? FloorCandidate(Hero hero) => Candidate(hero,CatalogueCue.BreakFloor);
}

internal static partial class DualSenseHooks
{
    private static void AfterLocalSample(Hook_Hero.orig_postUpdate orig, Hero hero)
    {
        orig(hero);
        if (Active is { } f)
            try { f.SampleHero(hero); }
            catch (Exception ex) { f.Fault(ex); }
    }

    private static void BeforeFatalFall(Hook_Hero.orig_onFatalFallStart orig, Hero hero, Ref<double> delay)
    {
        if (Active is { } f)
            try { f.MovedAway(hero); }
            catch (Exception ex) { f.Fault(ex); }
        orig(hero,delay);
    }

    private static void BeforeRelocation(Hook_Hero.orig_onTeleportation orig, Hero hero)
    {
        if (Active is { } f)
            try { f.MovedAway(hero); }
            catch (Exception ex) { f.Fault(ex); }
        orig(hero);
    }

    private static void AfterDiveStart(Hook_DiveAttack.orig_onStart orig, DiveAttack skill)
    {
        orig(skill);
        if (Active is { } f)
            try { f.StartedDive(skill); }
            catch (Exception ex) { f.Fault(ex); }
    }

    private static void BeforeDiveEnd(Hook_DiveAttack.orig_onEnd orig, DiveAttack skill)
    {
        CancelDive(skill);
        orig(skill);
    }

    private static void BeforeDiveCancel(Hook_DiveAttack.orig_onCancel orig, DiveAttack skill)
    {
        CancelDive(skill);
        orig(skill);
    }

    private static void CancelDive(DiveAttack skill)
    {
        if (Active is { } f)
            try { f.EndDive(skill); }
            catch (Exception ex) { f.Fault(ex); }
    }

    private static void AroundDiveImpact(Hook_DiveAttack.orig_onOwnerLand orig, DiveAttack skill, double height)
    {
        var f = Active;
        MotionSession? m = null;
        try { m = f?.DiveImpact(skill); }
        catch (Exception ex) { f?.Fault(ex); }
        if (m == null) { orig(skill,height); return; }
        var outer = s_contact;
        s_contact = new() { Owner=m, Epoch=m.Epoch, Family=SoundFamily.Dive };
        try
        {
            orig(skill,height);
            try { f!.HeavyContact(in s_contact); }
            catch (Exception ex) { f!.Fault(ex); }
        }
        finally { s_contact = outer; }
    }

    private static void AroundHandContact(Hook_Hero.orig_playClimbSfx orig, Hero hero)
    {
        var f = Active;
        if (f == null) { orig(hero); return; }
        var outer = s_contact;
        s_contact = new() { Family=SoundFamily.Climb };
        try
        {
            orig(hero);
            try { f.Hand(hero,in s_contact); }
            catch (Exception ex) { f.Fault(ex); }
        }
        finally { s_contact = outer; }
    }

    private static void AfterHandStop(Hook_Hero.orig_stopClimbing orig, Hero hero)
    {
        orig(hero);
        if (Active is { } f)
            try { f.ExitLadder(hero); }
            catch (Exception ex) { f.Fault(ex); }
    }

    private static void AroundFloor(Hook_Hero.orig_breakBreakableGround orig, Hero hero, int x, int y)
    {
        var f = Active;
        var outer = s_contact;
        MotionSession? m = null;
        try { m = f?.FloorCandidate(hero); }
        catch (Exception ex) { f?.Fault(ex); }
        s_contact = new() { Owner=m, Epoch=m?.Epoch ?? 0, Family=SoundFamily.BreakFloor };
        try
        {
            orig(hero,x,y);
            if (m != null && s_contact.Before != 0)
                try { f!.FloorImpact(in s_contact); }
                catch (Exception ex) { f!.Fault(ex); }
        }
        finally { s_contact = outer; }
    }

    private static void AfterFloorDeath(Hook_BreakableGround.orig_onDie orig, BreakableGround tile)
    {
        orig(tile);
        if (s_contact is { Owner: not null, Family: SoundFamily.BreakFloor } && Active is { } f)
            try { if (f.LocalTile(tile)) s_contact.Before = 1; }
            catch (Exception ex) { f.Fault(ex); }
    }

    [ThreadStatic] private static VineLadder? s_vine;
    private static void AroundVineUse(Hook_VineLadder.orig_onActivate orig, VineLadder vine, Hero hero, bool lp)
    {
        var f = Active;
        MotionSession? m = null;
        try { m = f?.VineSource(vine,hero); }
        catch (Exception ex) { f?.Fault(ex); }
        var previous = s_vine;
        var outer = s_contact;
        s_vine = m == null ? null : vine;
        s_contact = new() { Owner=m, Epoch=m?.Epoch ?? 0, Family=SoundFamily.Vine };
        try
        {
            orig(vine,hero,lp);
            if (m != null && s_contact.Before != 0)
                try { f!.PlayContact(in s_contact,CatalogueCue.Vine,f.SourcePan(vine)); }
                catch (Exception ex) { f!.Fault(ex); }
        }
        finally { s_contact = outer; s_vine = previous; }
    }

    private static void AroundVineGrowth(Hook_VineLadder.orig_activate orig, VineLadder vine)
    {
        bool ready = false;
        try { ready = s_vine != null && DualSenseFeedback.Same(s_vine,vine) && !vine.used; }
        catch (Exception ex) { Active?.Fault(ex); }
        orig(vine);
        if (ready)
            try { if (vine.used) s_contact.Before = 1; }
            catch (Exception ex) { Active?.Fault(ex); }
    }
}
