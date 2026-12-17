// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc.cine;
using dc.en.gr;
using dc.en.inter;
using dc.en.inter.elevator;
using dc.hxd.res;
using dc.level;
using dc.level.disp;
using TwinCells.Platform.Haptics;
using Event = dc.level._LevelAudio.Event;

internal sealed partial class DualSenseFeedback
{
    private struct Weather
    {
        internal MotionSession Owner;
        internal int Epoch;
        internal long Due;
    }
    private Weather _early, _late;
    // The active weather, clock and elevator may collide in the direct-mapped
    // C2 table. Keep their exact resource identities until the world changes.
    private Sound? _weatherSound, _clockSound, _bankSound;
    private long _weatherKey, _clockKey, _bankKey;

    private SoundFamily SceneFamily(Sound sound)
    {
        if (ReferenceEquals(sound,_weatherSound)) return SoundFamily.Weather;
        if (ReferenceEquals(sound,_clockSound)) return SoundFamily.Clock;
        if (ReferenceEquals(sound,_bankSound)) return SoundFamily.Bank;
        long key = SoundKey(sound,out var family);
        switch (family)
        {
            case SoundFamily.Weather: _weatherKey=key; _weatherSound=sound; break;
            case SoundFamily.Clock: _clockKey=key; _clockSound=sound; break;
            case SoundFamily.Bank: _bankKey=key; _bankSound=sound; break;
        }
        return family;
    }
    private SoundClip? SceneClip(MotionSession m, Sound sound, SoundFamily family)
    {
        if (!m.Sound.Enabled) return null;
        long key = ReferenceEquals(sound,_bankSound) ? _bankKey :
            ReferenceEquals(sound,_clockSound) ? _clockKey : ReferenceEquals(sound,_weatherSound) ? _weatherKey : 0;
        var clip = key == 0 ? null : m.Bank?.Find(key);
        return clip?.Family == family ? clip : null;
    }
    private GotoClockTower? _lastClock;
    internal bool PendingThunder => _early.Owner != null;
    private void ResetWeather()
    {
        _early = _late = default;
        _lastClock = null;
        _weatherSound = _clockSound = _bankSound = null;
    }
    internal void Forecast(LevelDisp source, int index, int gap)
    {
        if ((uint)index > 12 || SoundOwner is not { } m || !Same(source.level,_level) ||
            !Current(m,m.Epoch,CatalogueCue.Thunderclap)) return;
        long now = m.Now;
        var next = new Weather { Owner=m, Epoch=m.Epoch, Due=now+(index+1)*gap };
        Expire(now);
        if (!PendingThunder) _early = next;
        else if (next.Due < _early.Due) { _late = _early; _early = next; }
        else if (_late.Owner == null || next.Due < _late.Due) _late = next;
    }
    private void Expire(long now)
    {
        if (_early.Due + 145 >= now) return;
        _early = _late.Due + 145 >= now ? _late : default;
        _late = default;
    }
    internal void SceneSound(LevelAudio level, Sound sound, Event ev, GotoClockTower? clock)
    {
        if (SoundOwner is not { } m || !Same(_soundLevel ?? _level?.lAudio,level)) return;
        long now = m.Now;
        Expire(now);
        if (clock == null && (!PendingThunder || now + 42 < _early.Due)) return;
        var family = SceneFamily(sound);
        CatalogueCue cue;
        if (family == SoundFamily.Clock && clock != null && !Same(_lastClock,clock) &&
            Same(clock.hero,_hero) && Same(clock,_pickupGame?.curCine))
        {
            _lastClock = clock;
            cue = CatalogueCue.ClockBell;
        }
        else if (family == SoundFamily.Weather && PendingThunder && now + 42 >= _early.Due)
        {
            var forecast = _early;
            _early = _late;
            _late = default;
            if (m != forecast.Owner || m.Epoch != forecast.Epoch) return;
            cue = CatalogueCue.Thunderclap;
        }
        else return;
        if (!Current(m,m.Epoch,cue)) return;
        if (m.Sound.Enabled && CurrentSoundLevel(level)) QueueSound(ev,sound,m,SceneClip(m,sound,family),0,0,1,family,cue);
        else m.Action(cue,0,1);
    }
    internal void BankBell(int id, LevelAudio level, Sound sound)
    {
        if (_ride.Id != id || _ride.Owner != SoundOwner || !Same(_soundLevel ?? _level?.lAudio,level)) return;
        if (SceneFamily(sound) == SoundFamily.Bank) _ride.Bell = sound;
    }
    private void StopWithBell(ref Ride r, SoundClip? clip = null, long? stamp = null)
    {
        if (r.Bell != null && _output?.WorldEnabled == true)
        {
            var bell = SceneClip(r.Owner,r.Bell,SoundFamily.Bank);
            r.Owner.Action(CatalogueCue.BankStop,r.Pan,1,bell,stamp,r.Epoch);
        }
        else r.Owner.Action(CatalogueCue.LiftStop,r.Pan,1,clip,stamp,r.Epoch);
    }
}

internal static partial class DualSenseHooks
{
    [ThreadStatic] private static bool s_foreignBell;
    [ThreadStatic] private static GotoClockTower? s_clockScene;
    [ThreadStatic] private static int s_bankRide;

    private static void AroundWeather(Hook_Cliff.orig_thunder orig, Cliff self, int index, bool lowPitch)
    {
        try { Active?.Forecast(self,index,330); } catch (Exception ex) { Active?.Fault(ex); }
        orig(self,index,lowPitch);
    }
    private static void AroundArena(Hook_DookuArena.orig_thunderSoundDelay orig, DookuArena self, int depth)
    {
        try { Active?.Forecast(self,depth,600); } catch (Exception ex) { Active?.Fault(ex); }
        orig(self,depth);
    }
    private static void AroundRain(Hook_HolyRain.orig_init orig,HolyRain self)
    {
        bool before = s_foreignBell;
        s_foreignBell = true;
        try { orig(self); } finally { s_foreignBell = before; }
    }
    private static void AroundBigBell(Hook_BigBell.orig_ring orig,BigBell self,bool hit,double? volume)
    {
        bool before = s_foreignBell;
        s_foreignBell = true;
        try { orig(self,hit,volume); } finally { s_foreignBell = before; }
    }
    private static void AroundClock(Hook_GotoClockTower.orig_update orig,GotoClockTower self)
    {
        var before = s_clockScene;
        s_clockScene = self;
        try { orig(self); } finally { s_clockScene = before; }
    }
    private static void AroundBank(Hook_MultiFloorElevator.orig_onArrival orig,MultiFloorElevator self,int dir)
    {
        var f = Active;
        int id = f?.LiftId(self) ?? 0;
        int outer = s_bankRide;
        s_bankRide = id;
        try { orig(self,dir); }
        catch { if (id != 0) f!.CancelLift(id); throw; }
        finally { s_bankRide = outer; }
        if (id != 0)
            try { f!.LiftTick(id,true); } catch (Exception ex) { f!.CancelLift(id); f.Fault(ex); }
    }
}
