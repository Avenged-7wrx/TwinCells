// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc;
using dc.en;
using dc.en.mob;
using dc.tool.atk;
using dc.tool.weap;
using DeadCellsMultiplayerMod.Ghost;
using TwinCells.Platform.Haptics;

internal sealed partial class DualSenseFeedback
{
    private AttackData? _blocked, _deflected;
    private Mob? _blockedMob;
    private Terminal _delayedBoss;
    private Boss? _lastBoss;
    private BaseShield? _shieldInstrument;
    private int _shieldCycle;
    private long _blockKey;
    internal struct Terminal
    {
        internal Mob? Target;
        internal AttackData? Attack;
        internal MotionSession? Owner;
        internal int Epoch;
    }

    private void ClearContacts()
    {
        _blocked = _deflected = _parried = null;
        _blockedMob = null;
        _shieldInstrument = null;
        _delayedBoss = default;
        _lastBoss = null;
    }

    internal StompContact EnemyGuard(Mob enemy, AttackData attack)
    {
        const CatalogueCue cue = CatalogueCue.EnemyBlock;
        if (_hero == null || attack.hitResult?.Index != HitResult.Indexes.Block ||
            Same(attack, _blocked) && Same(enemy, _blockedMob) || Candidate(_hero, cue) is not { } m ||
            !Same(enemy._level, _level) || !enemy.isOpponent(_hero) || DoorAttacker(attack) == null ||
            m is { Route: MotionRoute.Hd, Sound.Enabled: true, Sound.Hits: false }) return default;
        _blocked = attack;
        _blockedMob = enemy;
        double x = (enemy.cx + enemy.xr) * 24;
        return new() { Owner = m, Epoch = m.Epoch, X = x, Gain = 1,
            Pan = _invHalfWidth <= 0 ? 0 : (float)System.Math.Clamp((x - _heroX) * _invHalfWidth, -1, 1) };
    }

    internal void GuardDone(in StompContact p)
    {
        const CatalogueCue cue = CatalogueCue.EnemyBlock;
        if (p.Owner is not { } m) return;
        if (!p.Requested)
        {
            if (Current(m,p.Epoch,cue)) m.Action(cue,p.Pan,1,expectedEpoch:p.Epoch);
            return;
        }
        // The channel admission in CommitSound checks focus and option. Do
        // not call the foreground API here and then again on the same event.
        if (p.Event != null && m.Epoch == p.Epoch && _hero != null && LocalFeedbackActor(_hero) &&
            !DeadCellsMultiplayerMod.Interaction.InteractionSync.InRemoteHapticAction)
            QueueSound(p.Event,p.Sound!,m,null,0,p.Pan,1,SoundFamily.Parry,cue,p.Epoch);
    }

    // Shield and single-shot weapon signals run after the original. Unlike two-phase pickups
    // there is no intervening native call. Validate the current actor, focus,
    // settings and connection once and keep the epoch for the final enqueue.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private MotionSession? CombatOwner(Hero hero, CatalogueCue cue, out int epoch)
    {
        epoch = 0;
        if (Faulted || DeadCellsMultiplayerMod.Interaction.InteractionSync.InRemoteHapticAction ||
            !LocalFeedbackActor(hero) || _movementOptions?.gamepadRumble != true || hero.life <= 0 ||
            _output?.ActionSession(cue) is not { } m ||
            m is { Route: MotionRoute.Hd, Sound.Enabled: true, Sound.Hits: false }) return null;
        epoch = m.Epoch;
        CheckMovementConnection();
        return m.Epoch == epoch ? m : null;
    }

    internal void ShieldBlock(BaseShield shield, AttackData attack)
    {
        const CatalogueCue cue = CatalogueCue.Shield;
        // The native Partial path has already applied residual HP loss. Keep
        // the stronger damage command, and never layer another one over it.
        if (Same(_deflected,attack) || Same(_parried,attack) || attack.inflictedDmg > 0 ||
            attack.hitResult?.Index != HitResult.Indexes.Partial || shield.owner is not Hero hero ||
            CombatOwner(hero,cue,out int epoch) is not { } m || KingWeaponSupport.IsKingWeapon(shield)) return;
        var source = attack.carrier ?? attack.source;
        if (ForeignAttacker(source)) return;
        _deflected = attack;
        SoundClip? clip = null;
        if (m is { Route: MotionRoute.Hd, Sound.Enabled: true } && !shield.disableSounds &&
            !shield.customSoundManagement) clip = BlockSound(m,shield);
        if (m.Action(cue,SourcePan(source),1,clip,expectedEpoch:epoch)) CountClip(clip,SoundFamily.Parry);
    }

    internal void ForgetShieldSound() => _shieldInstrument = null;

    // f@1827 selects from the weapon's skill array by cycle. Reuse only
    // an admitted resource key for this exact shield and phase. A cache miss
    // always checks the current skill again. No ownership decision is cached.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private SoundClip? BlockSound(MotionSession m, BaseShield shield)
    {
        int cycle = shield._cycle;
        if (ReferenceEquals(_shieldInstrument,shield) && _shieldCycle == cycle &&
            m.Bank?.Find(_blockKey) is { Family: SoundFamily.Parry } hit) return hit;
        _shieldInstrument = null;
        if (shield.get_curSkill()?.sfxHit is not { } sound ||
            FindActionClip(m,sound,SoundFamily.Parry,CatalogueCue.Shield) is not { } clip) return null;
        _blockKey = clip.Key;
        _shieldCycle = cycle;
        _shieldInstrument = shield;
        return clip;
    }

    internal Terminal StartTerminal(Mob mob, AttackData attack)
    {
        if (mob is not Boss && !mob.elite) return default;
        if (Same(_delayedBoss.Target,mob)) _delayedBoss = default;
        if (_hero == null || Candidate(_hero,CatalogueCue.Elite) is not { } owner ||
            !Same(mob._level,_level) || DoorAttacker(attack) == null) return default;
        return new() { Target = mob, Attack = attack, Owner = owner, Epoch = owner.Epoch };
    }

    internal void EndTerminal(in Terminal p)
    {
        // Only a terminal hit which is still attached to this boss can
        // survive a delayed death animation. An intervening attack replaces it.
        if (p.Target is Boss boss && !Same(_lastBoss,boss) && p.Attack != null && !boss.destroyed &&
            boss.life <= 0 && p.Attack.inflictedDmg > 0 && Same(p.Attack,boss.lastAtkData))
            _delayedBoss = p;
    }

    internal void DeathNotice(Hero hero, Mob mob, ref Terminal current)
    {
        if (!DeathScope || !Same(hero,_hero)) return;
        ref var p = ref (Same(mob,current.Target) ? ref current : ref _delayedBoss);
        if (p.Owner == null || !Same(p.Target,mob)) return;
        var m = p.Owner;
        int epoch = p.Epoch;
        var attack = p.Attack;
        p = default;
        if (attack == null || mob.life > 0 || !Same(mob.lastAtkData,attack) || attack.inflictedDmg <= 0 ||
            !Current(m,epoch,CatalogueCue.Elite)) return;
        var cue = CatalogueCue.Elite;
        if (mob is Boss boss)
        {
            if (Same(_lastBoss,boss)) return;
            _lastBoss = boss;
            cue = CatalogueCue.BossFinish;
        }
        m.Action(cue,SourcePan(mob),1,expectedEpoch:epoch);
    }
}

internal static partial class DualSenseHooks
{
    [ThreadStatic] private static DualSenseFeedback.StompContact s_guard;
    [ThreadStatic] private static BaseShield? s_shield;
    [ThreadStatic] private static AttackData? s_received;
    [ThreadStatic] private static DualSenseFeedback.Terminal s_terminal;

    private static void OpenGuard(Mob enemy, AttackData attack, out DualSenseFeedback.StompContact guard)
    {
        guard = default;
        if (Active is { } f)
            try { guard = f.EnemyGuard(enemy,attack); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void CloseGuard(in DualSenseFeedback.StompContact guard)
    {
        if (guard.Owner != null && Active is { } f)
            try { f.GuardDone(in guard); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void AroundBackGuard(Hook_BackShield.orig_applyAttackResult orig, BackShield self, AttackData a)
    {
        ref var value = ref s_guard;
        var outer = value;
        OpenGuard(self,a,out value);
        try { orig(self,a); CloseGuard(in value); }
        finally { value = outer; }
    }

    private static void AroundEarthGuard(Hook_Earthquaker.orig_applyAttackResult orig, Earthquaker self, AttackData a)
    {
        ref var value = ref s_guard;
        var outer = value;
        OpenGuard(self,a,out value);
        try { orig(self,a); CloseGuard(in value); }
        finally { value = outer; }
    }

    private static void AroundShieldResult(Hook_BaseShield.orig_onOwnerAttackResultReceived orig, BaseShield self, AttackData a)
    {
        ref var shield = ref s_shield;
        ref var received = ref s_received;
        var previous = shield;
        var contact = received;
        shield = self;
        received = a;
        try { orig(self,a); }
        finally { shield = previous; received = contact; }
    }

    private static void AfterShieldBlock(Hook_BaseShield.orig_onShieldBlock orig, BaseShield self, AttackData sourceAtk, bool fullParry)
    {
        orig(self,sourceAtk,fullParry);
        if (fullParry || s_shield is not { } shield || Active is not { } f) return;
        try
        {
            if (DualSenseFeedback.Same(self,shield) && DualSenseFeedback.Same(sourceAtk,s_received))
                f.ShieldBlock(self,sourceAtk);
        }
        catch (Exception e) { f.Fault(e); }
    }

    private static void AroundTerminal(Hook_Mob.orig_applyAttackResult orig, Mob self, AttackData a)
    {
        var previous = s_terminal;
        s_terminal = default;
        var f = Active;
        try
        {
            if (f != null)
                try { s_terminal = f.StartTerminal(self,a); }
                catch (Exception e) { f.Fault(e); }
            orig(self,a);
            if (s_terminal.Target is Boss && f != null)
                try { f.EndTerminal(in s_terminal); }
                catch (Exception e) { f.Fault(e); }
        }
        finally { s_terminal = previous; }
    }

    private static void AfterDeathNotice(Hook_Hero.orig_onMobDeath orig, Hero self, Mob mob)
    {
        orig(self,mob);
        if (Active is { } f)
            try { f.DeathNotice(self,mob,ref s_terminal); }
            catch (Exception e) { f.Fault(e); }
    }
}
