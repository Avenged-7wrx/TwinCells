// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc.en;
using dc.en.mob;
using DeadCellsMultiplayerMod.Interaction;
using TwinCells.Platform.Haptics;

internal sealed partial class DualSenseFeedback
{
    private Boss? _encounter;
    private int _phase;
    private AmazonManager? _lighthouse;
    private bool _fighting, _lighthouseDone;
    private int _fallen;

    internal void ResetEncounter()
    {
        _encounter = null;
        _lighthouse = null;
        _fighting = _lighthouseDone = false;
        _phase = _fallen = 0;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private MotionSession? Witness(dc.Entity source, CatalogueCue cue, out float pan, out float gain)
    {
        pan = gain = 0;
        var hero = _hero;
        if (hero == null || !LocalFeedbackActor(hero) || InteractionSync.InRemoteHapticAction ||
            _movementOptions?.gamepadRumble != true || hero.life <= 0 ||
            !Same(source._level,_level) || !source.isOnScreen) return null;
        CheckMovementConnection();
        if (_output?.ActionSession(cue) is not { } m) return null;
        double ix = _invHalfWidth, iy = _invHalfHeight, x = _heroX, y = _heroY;
        if ((ix <= 0 || iy <= 0) && !ReadViewport(hero,out ix,out iy,out x,out y)) return null;
        double dx = ((source.cx+source.xr)*24-x)*ix;
        double dy = ((source.cy+source.yr)*24-y)*iy;
        double strength = 1 - Math.Sqrt(dx*dx+dy*dy);
        if (!(strength > 0)) return null;
        pan = (float)dx;
        gain = (float)(strength*strength);
        return m;
    }

    private bool ReadViewport(dc.en.Hero hero, out double ix, out double iy, out double x, out double y)
    {
        ix=iy=x=y=0;
        if (_level?.viewport is not { } view) return false;
        int w=view.wid, h=view.hei;
        if (w<=0 || h<=0) return false;
        ix = 2d / w;
        iy = 2d / h;
        x = (hero.cx + hero.xr)*24;
        y = (hero.cy + hero.yr)*24;
        return true;
    }

    internal void BossTransition(Boss boss, CatalogueCue cue, int level = 0)
    {
        if (Same(boss,_lastBoss) || Witness(boss,cue,out float pan,out float gain) is not { } m) return;
        switch (cue)
        {
            case CatalogueCue.BossReady:
                if (!boss.ready || Same(boss,_encounter)) return;
                _encounter = boss;
                _phase = boss.bossLevel;
                break;
            case CatalogueCue.BossPhase:
                if (!Same(boss,_encounter) || level <= _phase) return;
                _phase = level;
                break;
            default:
                // A local terminal notice (45) inside onDie already owns the long tail.
                if (boss.life > 0 || !Same(boss,_encounter)) return;
                _lastBoss = boss;
                break;
        }
        m.Action(cue,pan,gain);
    }

    internal void LighthouseStart(AmazonManager manager)
    {
        if (InteractionSync.InRemoteHapticAction || Same(manager,_lighthouse)) return;
        if (_hero != null && (!LocalFeedbackActor(_hero) || !Same(manager._level,_level))) return;
        _lighthouse = manager;
        _fighting = _lighthouseDone = false;
        _fallen = 0;
    }

    internal void LighthouseReset(AmazonManager manager)
    {
        if (!Same(manager,_lighthouse) || InteractionSync.InRemoteHapticAction) return;
        _lighthouse = null;
        _fighting = _lighthouseDone = false;
    }

    internal void LighthouseActive(AmazonManager manager)
    {
        if (_fighting || _lighthouseDone || !Same(manager,_lighthouse) || !manager.heroTriggeredBossRoom ||
            !Same(manager._level,_level)) return;
        AmazonBase? fighter = manager.amazonSurvival;
        if (fighter?.hasFight != true)
        {
            fighter = manager.amazonTactic;
            if (fighter?.hasFight != true)
            {
                fighter = manager.amazonBrutal;
                if (fighter?.hasFight != true) return;
            }
        }
        if (Witness(fighter,CatalogueCue.BossReady,out float pan,out float gain) is not { } m) return;
        _fighting = true;
        _fallen = manager.fightAmazonIndex;
        m.Action(CatalogueCue.BossReady,pan,gain);
    }

    internal void LighthouseDeath(AmazonManager manager, int previous)
    {
        if (!_fighting || _lighthouseDone || !Same(manager,_lighthouse) || manager.fightAmazonIndex <= previous ||
            manager.fightAmazonIndex <= _fallen || _hero == null || !Same(manager._level,_level) ||
            Candidate(_hero,CatalogueCue.BossPhase) is not { } m || !Current(m,m.Epoch,CatalogueCue.BossPhase)) return;
        _fallen = manager.fightAmazonIndex;
        _lighthouseDone = manager.get_allAmazonsDefeated();
        m.Action(_lighthouseDone ? CatalogueCue.BossDeath : CatalogueCue.BossPhase,0,1);
    }
}

internal static partial class DualSenseHooks
{
    private static void AroundBossReady(Hook_Boss.orig_setReady orig, Boss self)
    {
        bool ready = true;
        var f = Active;
        if (f != null)
            try { ready = self.ready; }
            catch (Exception e) { f.Fault(e); }
        orig(self);
        if (!ready && f != null)
            try { f.BossTransition(self,CatalogueCue.BossReady); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void AroundBossLevel(Hook_Boss.orig_bossLevelUp orig, Boss self)
    {
        int level = int.MaxValue;
        var f = Active;
        if (f != null)
            try { level = self.bossLevel; }
            catch (Exception e) { f.Fault(e); }
        orig(self);
        if (f != null)
            try
            {
                int next = self.bossLevel;
                if (next > level) f.BossTransition(self,CatalogueCue.BossPhase,next);
            }
            catch (Exception e) { f.Fault(e); }
    }

    private static void AfterBossDeath(Hook_Boss.orig_onDie orig, Boss self)
    {
        orig(self);
        if (Active is { } f)
            try { f.BossTransition(self,CatalogueCue.BossDeath); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void AfterLighthouseStart(Hook_AmazonManager.orig_onBossFightCinematicStarted orig, AmazonManager manager)
    {
        orig(manager);
        if (Active is { } f)
            try { f.LighthouseStart(manager); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void AfterLighthouseActivation(Hook_AmazonManager.orig_activateDeactivateAmazonsBossRoom orig, AmazonManager manager)
    {
        orig(manager);
        if (Active is { } f)
            try { f.LighthouseActive(manager); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void AroundLighthouseDeath(Hook_AmazonManager.orig_onAmazonDeath orig, AmazonManager manager)
    {
        int before = int.MaxValue;
        var f = Active;
        if (f != null)
            try { before = manager.fightAmazonIndex; }
            catch (Exception e) { f.Fault(e); }
        orig(manager);
        if (f != null)
            try { f.LighthouseDeath(manager,before); }
            catch (Exception e) { f.Fault(e); }
    }

    private static void AfterLighthouseReset(Hook_AmazonManager.orig_resetBossFightData orig, AmazonManager manager)
    {
        orig(manager);
        if (Active is { } f)
            try { f.LighthouseReset(manager); }
            catch (Exception e) { f.Fault(e); }
    }
}
