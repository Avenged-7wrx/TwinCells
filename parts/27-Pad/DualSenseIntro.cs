// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc.cine;
using dc.en;
using dc.hxd.res;
using dc.level;
using dc.pr;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Event = dc.level._LevelAudio.Event;

internal sealed partial class DualSenseFeedback
{
    private HomunculusAnal? _intro;
    private Game? _introGame;
    private Level? _introLevel;
    private int _introGeneration, _introEpoch;
    private MotionSession? _introOwner;
    private bool _splat, _spawn, _alive;

    internal void ArmIntro(HomunculusAnal scene, Level? level, UsableBody body)
    {
        if (level == null || _output?.WorldEnabled != true || InteractionSync.InRemoteHapticAction ||
            MobsSynchronization.IsHapticHitReplay || KingWeaponSupport.IsInKingContext || !Same(body._level,level)) return;
        var game=Game.Class.ME;
        if (game==null || game.hero?.life>0 || !Same(game.curLevel,level)) return;
        if (_hero != null) ClearWorld();
        EndIntro(_intro);
        _intro=scene;
        _introGame=game;
        _introLevel=level;
        _introGeneration++;
    }

    private bool SelectIntro(DualSenseOutput output,Game game,uint id,nint pointer)
    {
        if (!Same(game,_introGame) || !Same(game.curCine,_intro) || !Same(game.curLevel,_introLevel) ||
            _intro!.destroyed || _introLevel!.destroyed || _introLevel.map==null) return false;
        SelectScene(output,true);
        if (_selected != id || pointer != _windowPointer)
        {
            _selected=id;
            _windowPointer=pointer;
            output.Select(id,pointer);
        }
        _soundLevel=_introLevel.lAudio;
        return true;
    }

    internal void EndIntro(HomunculusAnal? scene)
    {
        if (scene==null || !Same(_intro,scene)) return;
        _intro=null;
        _introGame=null;
        _introLevel=null;
        _introOwner=null;
        _splat=_spawn=_alive=false;
        _introGeneration++;
    }

    internal void Spawned(HomunculusAnal scene)
    {
        if (Same(_intro,scene) && _splat && scene.hasSpawn && Same(scene.hero,_introGame?.hero))
            _spawn=true;
    }
    private bool IntroActive() =>
        _intro!=null && !_intro.destroyed && Same(_introGame?.curCine,_intro) &&
        Same(_introGame?.curLevel,_introLevel) && _output?.SceneOnly==true && _motorEnabled && !_downed &&
        _movementOptions?.gamepadRumble==true && !InteractionSync.InRemoteHapticAction &&
        !MobsSynchronization.IsHapticHitReplay && !KingWeaponSupport.IsInKingContext;

    internal void IntroSound(HomunculusAnal scene,LevelAudio level,Sound sound,Event ev)
    {
        if (_alive || !Same(scene,_intro) || !Same(level,_soundLevel) || !IntroActive()) return;
        SoundKey(sound,out var family);
        CatalogueCue cue;
        if (family==SoundFamily.Splat && !_splat && !scene.hasSpawn) cue=CatalogueCue.Splat;
        else if (family==SoundFamily.Alive && _spawn && Same(_introGame?.hero,scene.hero)) cue=CatalogueCue.Alive;
        else return;
        CheckMovementConnection();
        if (_output?.ActionSession(cue) is not { } m) return;
        if (cue==CatalogueCue.Splat)
        {
            _splat=true;
            _introOwner=m;
            _introEpoch=m.Epoch;
        }
        else
        {
            _alive=true;
            if (m!=_introOwner || m.Epoch!=_introEpoch) return;
        }
        if (m.Route==MotionRoute.Hd && m.Sound.Enabled)
            QueueSound(ev,sound,m,null,0,0,1,family,cue,_introEpoch,episode:_introGeneration);
        else m.Action(cue,0,1,expectedEpoch:_introEpoch);
    }
}

internal static partial class DualSenseHooks
{
    [ThreadStatic] private static Level? s_startLevel;
    [ThreadStatic] private static UsableBody? s_startBody;
    [ThreadStatic] private static HomunculusAnal? s_introTick;
    private static void AroundStartLevel(Hook_Level.orig_attachSpecialEquipments orig,Level self,Room room,
        dc.libs.Rand seed,LevelTransition transition)
    {
        var before=s_startLevel;
        s_startLevel=self;
        try { orig(self,room,seed,transition); } finally { s_startLevel=before; }
    }

    private static void AroundBody(Hook_UsableBody.orig_onActivateHomunculus orig,UsableBody self,Homunculus by)
    {
        var before=s_startBody;
        s_startBody=self;
        try { orig(self,by); } finally { s_startBody=before; }
    }
    private static void AfterIntro(Hook__HomunculusAnal.orig___constructor__ orig,HomunculusAnal self,Homunculus hom,
        UsableBody body,bool existing,dc.String skin)
    {
        orig(self,hom,body,existing,skin);
        if (Active is not { } f) return;
        try
        {
            if (existing ? DualSenseFeedback.Same(s_startBody,body) : s_startLevel!=null)
                f.ArmIntro(self,existing ? hom._level : s_startLevel,body);
        }
        catch(Exception e) { f.Fault(e); }
    }

    private static void AroundIntro(Hook_HomunculusAnal.orig_update orig,HomunculusAnal self)
    {
        var before=s_introTick;
        s_introTick=self;
        try { orig(self); } finally { s_introTick=before; }
        try { if (self.destroyed) Active?.EndIntro(self); } catch(Exception e) { Active?.Fault(e); }
    }
    private static void AfterSpawn(Hook_HomunculusAnal.orig_spawnHero orig,HomunculusAnal self)
    {
        orig(self);
        try { Active?.Spawned(self); } catch(Exception e) { Active?.Fault(e); }
    }
    private static void BeforeIntroDispose(Hook_HomunculusAnal.orig_onDispose orig,HomunculusAnal self)
    {
        try { Active?.EndIntro(self); } catch(Exception e) { Active?.Fault(e); }
        orig(self);
    }
}
