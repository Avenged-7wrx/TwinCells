// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc;
using dc.en;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Interaction;
using HaxeProxy.Runtime;
using TwinCells.Platform.Haptics;

internal sealed partial class DualSenseFeedback
{
    private MotionSession? _states;
    private int _stateEpoch, _fire, _heart;
    private bool _burning, _poisoned, _ice, _shock, _electric, _cursed;
    private long _lastShock, _lastCurse;
    internal bool DeathScope, ShockContact;

    internal void ForgetStates(bool resetReady = true)
    {
        if (_states is { } owner)
        {
            owner.EndVoice(CatalogueCue.Fire, _fire);
            owner.EndVoice(CatalogueCue.Curse, _heart);
            if (_ice && owner.Epoch == _stateEpoch) owner.Ice(_stateEpoch, false);
        }
        _states = null;
        _dot = null;
        _fire = _heart = 0;
        _burning = _poisoned = _ice = _shock = _electric = _cursed = false;
        _lastShock = _lastCurse = long.MinValue;
        if (resetReady) ForgetReady();
    }

    private MotionSession? StateOwner(Hero hero)
    {
        if (!LocalFeedbackActor(hero) || InteractionSync.InRemoteHapticAction ||
            _movementOptions?.gamepadRumble != true || hero.life <= 0) return null;
        CheckMovementConnection();
        if (_output?.ActionSession(CatalogueCue.Fire) is not { } m) return null;
        int epoch = m.Epoch;
        if (_states != m || _stateEpoch != epoch)
        {
            ForgetStates(false);
            _states = m;
            _stateEpoch = epoch;
        }
        return m;
    }

    internal void Affect(Hero hero, int x, bool on)
    {
        if (x is not (23 or 88 or 90 or 91 or 93) || StateOwner(hero) is not { } owner) return;
        // The lifetime belongs to the whole stack, not to an individual source.
        if (!on && hero.countAffect(x) > 0) return;
        switch (x)
        {
            case 88:
                if (_burning == on) return;
                _burning = on;
                if (on) _fire = owner.BeginVoice(CatalogueCue.Fire, _stateEpoch);
                else owner.EndVoice(CatalogueCue.Fire, _fire);
                break;
            case 90:
                _poisoned = on;
                break;
            case 23:
                if (_ice == on) return;
                _ice = on;
                owner.Ice(_stateEpoch, on);
                if (!on && owner.Route == MotionRoute.Hd)
                    owner.Action(CatalogueCue.Thaw, 0, DamageEvent.Active ? .45f : 1, expectedEpoch: _stateEpoch);
                break;
            default:
                bool previous = _shock || _electric;
                if (x == 91) _shock = on;
                else _electric = on;
                if (!previous && on && owner.Route == MotionRoute.Hd)
                {
                    if (DamageEvent.Active && Same(DamageHero, hero)) ShockContact = true;
                    else Needle(owner, 0);
                }
                break;
        }
    }

    private void Needle(MotionSession owner, float pan)
    {
        long now = owner.Now;
        if (owner.Action(CatalogueCue.Shock, pan, 1, stamp: now, expectedEpoch: _stateEpoch)) _lastShock = now;
    }

    private AttackData? _dot;
    private DamageType.Indexes _dotKind;

    // Entity.fixedUpdate immediately passes this pooled result to hit. init
    // invalidates any abandoned ticket before the object can be used again.
    internal void DotCreated(Hero target, AttackData attack, DamageType type)
    {
        if (_states == null || _states.Epoch != _stateEpoch || !LocalFeedbackActor(target) ||
            InteractionSync.InRemoteHapticAction || type == null || attack == null) return;
        var kind = type.Index;
        if (kind == DamageType.Indexes.Poison ? !_poisoned :
            kind is not (DamageType.Indexes.Electricity or DamageType.Indexes.ElectricityOverflow) ||
            !(_shock || _electric) || _states.Route != MotionRoute.Hd) return;
        _dot = attack;
        _dotKind = kind;
    }

    internal bool TakeDot(Hero hero, AttackData attack, out DamageType.Indexes kind)
    {
        kind = _dotKind;
        if (_dot == null || !Same(_dot, attack) || !Same(hero, _hero)) return false;
        _dot = null;
        return true;
    }

    internal void EndDot(Hero hero, DamageType.Indexes kind, int before)
    {
        if (DamageEvent.Native || kind != DamageType.Indexes.Poison || !_poisoned || _states is not { } m ||
            !LocalFeedbackActor(hero) || InteractionSync.InRemoteHapticAction || _movementOptions?.gamepadRumble != true) return;
        int life = hero.life;
        if (life <= 0 || life >= before || hero.destroyed) return;
        CheckMovementConnection();
        if (m == _output?.ActionSession(CatalogueCue.Poison))
            m.Action(CatalogueCue.Poison, 0, 1, expectedEpoch: _stateEpoch);
    }

    internal bool StateDamage(Hero hero, AttackData? attack, int before)
    {
        if (!_shock && !_electric && !ShockContact || _states is not { Route: MotionRoute.Hd } owner ||
            owner.Epoch != _stateEpoch || attack == null || DamageEvent.Native || !LocalFeedbackActor(hero) ||
            InteractionSync.InRemoteHapticAction || ForeignAttacker(attack.carrier) || ForeignAttacker(attack.source))
            return false;
        if (!Current(owner, _stateEpoch, CatalogueCue.Shock)) return false;
        if (ShockContact)
        {
            Needle(owner, SourcePan(attack.carrier ?? attack.source));
            return true;
        }
        return hero.life < before && attack.dmgType?.Index is DamageType.Indexes.Electricity or
            DamageType.Indexes.ElectricityOverflow && owner.Now <= _lastShock + 45;
    }

    internal bool LocalDeath(Mob mob) => _hero != null && LocalFeedbackActor(_hero) &&
        !InteractionSync.InRemoteHapticAction && Same(mob._level, _level);

    internal void CurseChange(Hero hero, int before, bool kill)
    {
        int value = hero.curseCounter;
        if (before == value || StateOwner(hero) is not { } owner) return;
        if (before <= 0 && value > 0 && !_cursed)
        {
            _cursed = true;
            _heart = owner.BeginVoice(CatalogueCue.Curse, _stateEpoch);
        }
        if (value <= 0) StopHeart(hero);
        if (!kill || value >= before || before <= 0) return;
        long now = owner.Now;
        if (now < _lastCurse + 110) return;
        if (owner.Action(value <= 0 ? CatalogueCue.CurseEnd : CatalogueCue.CurseKill, 0, 1,
            stamp: now, expectedEpoch: _stateEpoch)) _lastCurse = now;
    }

    internal void StopHeart(Hero hero)
    {
        if (!Same(hero, _hero) || !LocalFeedbackActor(hero) || InteractionSync.InRemoteHapticAction) return;
        _states?.EndVoice(CatalogueCue.Curse, _heart);
        _cursed = false;
        _heart = 0;
    }

    private int _cooling, _hudReady, _readyEpoch;
    private MotionSession? _readySession;
    private long _leftClick, _rightClick;

    private void ForgetReady()
    {
        _cooling = _hudReady = 0;
        _readySession = null;
        _leftClick = _rightClick = long.MinValue;
    }

    private void ReadyEdge(TriggerBindings keys, SkillSlot left, SkillSlot right)
    {
        int hud = _hudReady;
        _hudReady = 0;
        if (_hero == null || keys.Left == keys.Right || Candidate(_hero, CatalogueCue.Ready) is not { Route: MotionRoute.Hd } owner)
        {
            _cooling = 0;
            return;
        }
        int epoch = owner.Epoch;
        int pending = owner == _readySession && _readyEpoch == epoch ? _cooling & hud : 0;
        _readySession = owner;
        _readyEpoch = epoch;
        _cooling = (left.Equipped && left.Usable && !left.Ready ? 1 : 0) |
            (right.Equipped && right.Usable && !right.Ready ? 2 : 0);
        if (pending == 0) return;
        long now = owner.Now;
        bool l = (pending & 1) != 0 && left.IsReady(keys.Left) && now >= _leftClick;
        bool r = (pending & 2) != 0 && right.IsReady(keys.Right) && now >= _rightClick;
        if ((l || r) && Current(owner, epoch, CatalogueCue.Ready) &&
            owner.Action(CatalogueCue.Ready, l == r ? 0 : l ? -1 : 1, 1, stamp: now, expectedEpoch: epoch))
        {
            if (l) _leftClick = now + 140;
            if (r) _rightClick = now + 140;
        }
    }
}

internal static partial class DualSenseHooks
{
    private static AttackData AfterDot(Hook__AttackUtils.orig_createFromDot orig, Entity target, object baseDmg, DamageType type)
    {
        var attack = orig(target, baseDmg, type);
        if (target is Hero hero && Active is { } f)
            try { f.DotCreated(hero, attack, type); }
            catch (Exception e) { f.Fault(e); }
        return attack;
    }

    private static void AfterAffect(Hook_Hero.orig_onAffectChange orig, Hero self, int x, bool isActive)
    {
        orig(self, x, isActive);
        if (Active is not { } f) return;
        try { f.Affect(self, x, isActive); }
        catch (Exception e) { f.Fault(e); }
    }

    private static void AroundCurse(Hook_Hero.orig_curse orig, Hero self, int count, dc.String reason,
        Ref<bool> hidePopup, Ref<bool> useAltSound)
    {
        var f = Active;
        int before = -1;
        try { if (f != null && count > 0) before = self.curseCounter; }
        catch (Exception e) { f?.Fault(e); }
        orig(self, count, reason, hidePopup, useAltSound);
        if (f == null || before != 0) return;
        try { f.CurseChange(self, before, false); }
        catch (Exception e) { f.Fault(e); }
    }

    private static void AroundReduction(Hook_Hero.orig_reduceCurse orig, Hero self, int n)
    {
        var f = Active;
        int before = 0;
        try { if (f != null && n > 0 && f.DeathScope) before = self.curseCounter; }
        catch (Exception e) { f?.Fault(e); }
        orig(self, n);
        if (f == null || before <= 0) return;
        try { f.CurseChange(self, before, true); }
        catch (Exception e) { f.Fault(e); }
    }

    private static void AfterCurseEnd(Hook_Hero.orig_endCurse orig, Hero self)
    {
        orig(self);
        if (Active is not { } f) return;
        try { f.StopHeart(self); }
        catch (Exception e) { f.Fault(e); }
    }

    private static void AroundMobDeath(Hook_Mob.orig_onDie orig, Mob self)
    {
        if (Active is not { } f) { orig(self); return; }
        bool previous = f.DeathScope;
        try { f.DeathScope = f.LocalDeath(self); }
        catch (Exception e) { f.DeathScope = false; f.Fault(e); }
        try { orig(self); }
        finally { f.DeathScope = previous; }
    }
}
