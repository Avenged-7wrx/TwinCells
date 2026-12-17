// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Threading;

namespace TwinCells.Platform.Haptics;

internal enum HapticMode { Auto, Hd, Motors }
internal enum MotionCue { LeftStep, RightStep, Landing }
internal enum HdCue { Movement, Hit, Damage, Draw, Release, Life, Stock, Explosion, StopDraw, Catalogue }
internal enum MotionRoute { Opening, Hd, Motors, Closed }

internal readonly record struct MotionSettings(HapticMode Mode, bool Movement, bool Environment, int Percent)
{
    internal SoundSettings Sound { get; init; } = SoundSettings.Read();
    internal bool Warnings { get; init; } = System.Environment.GetEnvironmentVariable("TC_DUALSENSE_WARNINGS") == "1";
    internal bool Coop { get; init; } = System.Environment.GetEnvironmentVariable("TC_DUALSENSE_COOP") != "0";
    internal bool World { get; init; } = System.Environment.GetEnvironmentVariable("TC_DUALSENSE_WORLD") != "0";
    internal bool Combat { get; init; } = System.Environment.GetEnvironmentVariable("TC_DUALSENSE_COMBAT") != "0";
    internal bool States { get; init; } = System.Environment.GetEnvironmentVariable("TC_DUALSENSE_STATES") != "0";
    internal bool Allows(CatalogueCue cue) => cue switch
    {
        CatalogueCue.Warning => Warnings,
        CatalogueCue.Partner or CatalogueCue.Rescued => Coop,
        CatalogueCue.Parry or CatalogueCue.Stomp or CatalogueCue.Dive or CatalogueCue.DiveStart => Combat,
        CatalogueCue.Flask or CatalogueCue.HealRise or >= CatalogueCue.Fire and <= CatalogueCue.Curse or
            CatalogueCue.CurseKill or CatalogueCue.CurseEnd => States,
        CatalogueCue.Ready => Combat,
        CatalogueCue.EnemyBlock or CatalogueCue.Shield or CatalogueCue.Elite or CatalogueCue.BossFinish => Combat,
        CatalogueCue.Flame or CatalogueCue.Arc or CatalogueCue.Thunder or CatalogueCue.Chain or
            CatalogueCue.Whip or CatalogueCue.Charge => Combat,
        CatalogueCue.Fall or CatalogueCue.Climb or CatalogueCue.ClimbMetal or CatalogueCue.ClimbWood or
            CatalogueCue.Water or CatalogueCue.Wet or CatalogueCue.Wood => Movement,
        CatalogueCue.BreakFloor or CatalogueCue.Vine => World,
        CatalogueCue.BossReady or CatalogueCue.BossPhase or CatalogueCue.BossDeath => World,
        CatalogueCue.Thunderclap or CatalogueCue.ClockBell or CatalogueCue.BankStop => World,
        CatalogueCue.Invest or CatalogueCue.Forge or CatalogueCue.Purchase or CatalogueCue.Splat or CatalogueCue.Alive => World,
        CatalogueCue.Gold or CatalogueCue.Cell or CatalogueCue.Item or CatalogueCue.Scroll => World,
        >= CatalogueCue.DoorOpen => Environment,
        _ => Movement
    };
    internal static MotionSettings Read(int percent) => new(
        System.Environment.GetEnvironmentVariable("TC_DUALSENSE_HAPTICS")?.ToLowerInvariant() switch
        { "hd" => HapticMode.Hd, "motors" => HapticMode.Motors, _ => HapticMode.Auto },
        System.Environment.GetEnvironmentVariable("TC_DUALSENSE_MOVEMENT") != "0",
        System.Environment.GetEnvironmentVariable("TC_DUALSENSE_ENVIRONMENT") != "0", percent);
}

internal readonly record struct MotionEvent(MotionCue Cue, float Weight, long Stamp, int Epoch, SoundClip? Clip = null,
    HdCue Kind = HdCue.Movement, float Pan = 0, MotorPulse Pulse = default, int Delay = 0, CatalogueCue Action = default,
    int Credits = 1, bool Echo = false, int Episode = 0)
{
    internal MotorPulse Motor(int percent)
    {
        if (Kind == HdCue.Catalogue) return CatalogueHaptics.Motor(Action, Weight, Echo).Scale(percent);
        var pulse = Cue == MotionCue.Landing
            ? new MotorPulse((ushort)(32000 + 26000 * Weight), (ushort)(23000 + 22000 * Weight), (uint)(65 + 35 * Weight))
            : Cue == MotionCue.LeftStep ? new MotorPulse(32000, 22000, 52) : new MotorPulse(22000, 32000, 52);
        return pulse.Scale(percent);
    }
}

// Each ring has exactly one game-thread writer and one permanent reader (audio or SDL).
// Reset is out of band. Neither producer nor lifecycle code changes a reader cursor.
internal sealed class MotionRing
{
    private readonly MotionEvent[] _events = new MotionEvent[256];
    private uint _write, _read;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal bool Put(MotionEvent item)
    {
        uint at = _write;
        if (unchecked(at - Volatile.Read(ref _read)) == 256) return false;
        _events[at & 255] = item;
        Volatile.Write(ref _write, unchecked(at + 1));
        return true;
    }
    // SDL will not poll again until the first pulse releases its motors.
    // Accept the rest of the same-frame bundle now, before the ring's TTL
    // expires, without skipping any intervening non-cell event.
    internal long AdjacentCells(int epoch, long stamp)
    {
        uint at = _read, end = Volatile.Read(ref _write);
        long total = 0;
        while (at != end)
        {
            ref var next = ref _events[at & 255];
            if (next.Action != CatalogueCue.Cell || next.Epoch != epoch || next.Stamp != stamp) break;
            total += next.Credits;
            next = default;
            at++;
        }
        if (total != 0) Volatile.Write(ref _read, at);
        return total;
    }
    internal bool Take(out MotionEvent item)
    {
        uint at = _read;
        if (at == Volatile.Read(ref _write)) { item = default; return false; }
        item = _events[at & 255];
        _events[at & 255] = default;
        Volatile.Write(ref _read, unchecked(at + 1));
        return true;
    }
}

internal interface IMotionSink : IDisposable
{
    // The device wait and the COM calls are owned solely by the background audio thread.
    int Available();
    void CancelWait() { }
    void ValidateRoute() { }
    void Pause() { }
    void Resume() { }
    void Write(float[] block, int frames, MotionSession owner, int epoch);
}

internal sealed class MotionSession
{
    internal const int Frames = 480;
    // Four measured 30 ms endpoint buffers (twelve 10 ms render blocks).
    internal const int MaxAgeMs = 120;
    private readonly MotionRing _pcm = new(), _motors = new(), _combat = new();
    private readonly MotionRing _catalogue = new();
    private readonly long[] _nextAction = new long[(int)CatalogueCue.Count];
    private readonly int[] _activeEpisodes = new int[(int)CatalogueCue.Count];
    private int _episodeId;
    private float _charge;

    internal void ChargeProgress(float progress) => Volatile.Write(ref _charge, Math.Clamp(progress, 0, 1));
    private int _iceEpoch = int.MinValue;
    private MotionEvent _heartbeat;

    internal void Ice(int epoch, bool on) => Volatile.Write(ref _iceEpoch, on ? epoch : int.MinValue);
    private readonly long[] _gold = new long[5];
    private int _goldIndex;
    private readonly long[] _blocks = new long[10];
    private int _blockIndex;
    private readonly long[] _traps = new long[4];
    private int _trapIndex;
    private MotionEvent _finisher;
    private MotionEvent _scrollEcho;
    private CellTrain _motorCells, _hdCells;

    // One credit per unit, including a single SL5 bundle. Pace on the owning
    // consumer, never spin the producer or replay old units after a route change.
    private struct CellTrain
    {
        private MotionEvent _pulse;
        private long _next;
        private long _count;
        internal bool Take(int epoch, long now, out MotionEvent item)
        {
            item = default;
            if (_count == 0) return false;
            if (_pulse.Epoch != epoch || now > _next + MaxAgeMs) { _count = 0; return false; }
            if (now < _next) return false;
            _count--;
            _next = now + 200;
            item = _pulse with { Stamp = now };
            return true;
        }
        // The render thread can have four non-catalogue voices. A refused
        // start is still owed. Do not steal a hit, duplicate a successfully
        // started pulse, or retry again inside the same render block.
        internal void Defer(long now)
        {
            _count++;
            _next = now + 1;
        }
        internal bool Begin(ref MotionEvent item, long now, long extra = 0)
        {
            if (_pulse.Epoch != item.Epoch || now > _next + MaxAgeMs) { _count = 0; _next = now; }
            _count += item.Credits + extra;
            _pulse = item with { Credits = 1, Delay = 0 };
            if (now < _next) return false;
            _count--;
            _next = now + 200;
            item = item with { Credits = 1 };
            return true;
        }
    }
    private int _actionEpoch = -1;
    private readonly Func<long> _clock;
    private readonly int _percent;
    private Func<bool>? _focused;
    private IMotionSink? _sink;
    internal Thread? Worker { get; private set; }
    private int _epoch, _producerEpoch = -1, _route;
    private long _duckUntil;
    private bool _right;
    internal readonly SoundSettings Sound;
    internal SoundBank? Bank { get; private set; }
    internal readonly uint PadId;
    internal int Epoch => Volatile.Read(ref _epoch);
    internal MotionRoute Route => (MotionRoute)Volatile.Read(ref _route);
    internal bool BlockCurrent(int epoch) => Route == MotionRoute.Hd && _focused?.Invoke() == true && Epoch == epoch;
    internal void Reset() => Interlocked.Increment(ref _epoch);
    internal void Duck(long until) => Volatile.Write(ref _duckUntil, until);

    internal MotionSession(uint id, int percent, Func<long> clock, SoundSettings? sound = null)
    { PadId = id; _percent = percent; _clock = clock; Sound = sound ?? SoundSettings.Read(); }

    internal void Open(string? path, Func<string, IMotionSink?>? open, Func<bool> focused, Action<string> log, bool forcedMotors = false)
    {
        if (string.IsNullOrEmpty(path) || open == null)
        {
            if (Interlocked.CompareExchange(ref _route, (int)MotionRoute.Motors, (int)MotionRoute.Opening) == (int)MotionRoute.Opening)
                log($"id={PadId} movement=motors reason={(forcedMotors ? "motors selected" : string.IsNullOrEmpty(path) ? "no USB HID path" : "no HD opener")}");
            return;
        }
        _focused = focused;
        Worker = new Thread(() =>
        {
            string reason = "HD opener returned no sink";
            try
            {
                if (Route != MotionRoute.Opening) return;
                var mixer = new MotionMixer();
                var block = new float[Frames * 4];
                using var sink = open(path);
                if (sink == null) return;
                Volatile.Write(ref _sink, sink);
                if (Sound.Enabled) Bank = new SoundBank();
                if (Interlocked.CompareExchange(ref _route, (int)MotionRoute.Hd, (int)MotionRoute.Opening) != (int)MotionRoute.Opening)
                    return;
                log($"id={PadId} movement=hd shared 48000Hz FL=0 FR=0");
                bool running = false;
                while (Route == MotionRoute.Hd)
                {
                    if (!focused())
                    {
                        if (running) { Reset(); sink.Pause(); running = false; }
                        sink.ValidateRoute();
                        Thread.Sleep(20);
                        continue;
                    }
                    if (!running) { sink.Resume(); running = true; }
                    int frames = sink.Available();
                    if (frames < 0) throw new InvalidOperationException("render sink unavailable");
                    while (frames > 0 && Route == MotionRoute.Hd)
                    {
                        bool allowed = focused();
                        if (!allowed) Reset();
                        int count = Math.Min(Frames, frames);
                        int epoch = Epoch;
                        Render(mixer, block, count, epoch, allowed);
                        sink.Write(block, count, this, epoch);
                        frames -= count;
                    }
                }
            }
            catch (Exception error) { reason = error.Message; }
            finally
            {
                Volatile.Write(ref _sink, null);
                Bank?.Close();
                // Release/Stop the private stream before publishing motor ownership. Never replay a PCM event.
                Reset();
                if (Interlocked.CompareExchange(ref _route, (int)MotionRoute.Motors, (int)MotionRoute.Hd) == (int)MotionRoute.Hd ||
                    Interlocked.CompareExchange(ref _route, (int)MotionRoute.Motors, (int)MotionRoute.Opening) == (int)MotionRoute.Opening)
                    log($"id={PadId} movement=motors reason={reason}");
            }
        }) { IsBackground = true, Name = "Twin Cells USB haptics" };
        Worker.Start();
    }

    internal void Close()
    {
        Interlocked.Exchange(ref _route, (int)MotionRoute.Closed);
        Reset();
        Volatile.Read(ref _sink)?.CancelWait();
    }

    // Both entry points run on the game thread.
    internal long Now => _clock();
    private long _nextSurface;
    internal void Step(SoundClip? clip = null, long? stamp = null, CatalogueCue material = 0) =>
        Post(false, 0, clip, stamp, material);
    internal void Land(double height, SoundClip? clip = null, long? stamp = null)
    {
        if (height > 0 && double.IsFinite(height)) Post(true, (float)Math.Min(height / 1.5, 1), clip, stamp);
    }

    private void Post(bool landing, float weight, SoundClip? clip, long? stamp, CatalogueCue material = 0)
    {
        MotionRoute route = Route;
        if (route != MotionRoute.Hd && route != MotionRoute.Motors) return;
        if (route == MotionRoute.Hd && Sound.Enabled && !(landing ? Sound.Land : Sound.Steps)) return;
        int epoch = Epoch;
        if (_producerEpoch != epoch)
        {
            _producerEpoch = epoch;
            _nextSurface = long.MinValue;
            _right = false;
        }
        // Hero.playStepSound already represents one animation contact. Equal stamps are valid.
        long now = stamp ?? _clock();
        var cue = landing ? MotionCue.Landing : _right ? MotionCue.RightStep : MotionCue.LeftStep;
        if (material != 0 && now < _nextSurface) return;
        if (route != MotionRoute.Hd || !Sound.Enabled) clip = null;
        if (!(route == MotionRoute.Hd ? _pcm : _motors).Put(new(cue, weight, now, epoch, clip,
            Pan: landing ? 0 : _right ? 1 : -1, Delay: Delay(clip), Action: material))) return;
        if (material != 0) _nextSurface = now+125;
        _right = !landing && !_right;
    }

    private int Delay(SoundClip? clip) => clip == null ? 0 : Math.Max(0, clip.Trim + Sound.OffsetMs * 48);

    // A stop is a scalar publication, independent of free slots in the
    // producer queue. A superseded episode cannot cancel its replacement.
    internal int BeginVoice(CatalogueCue cue, int epoch, int delayMs = 0, SoundClip? clip = null, float pan = 0, int credits = 1, long? stamp = null)
    {
        if (Route != MotionRoute.Hd || Epoch != epoch) return 0;
        int id = unchecked(++_episodeId);
        if (id == 0) id = ++_episodeId;
        ref int active = ref _activeEpisodes[(int)cue];
        Volatile.Write(ref active, id);
        if (_catalogue.Put(new(default, 1, stamp ?? Now, epoch, clip, HdCue.Catalogue, Action: cue,
            Pan: pan, Credits: credits, Delay: delayMs * 48 + Delay(clip), Episode: id))) return id;
        Volatile.Write(ref active, 0);
        return 0;
    }

    internal void EndVoice(CatalogueCue cue, int episode)
    {
        ref int current = ref _activeEpisodes[(int)cue];
        if (episode != 0 && current == episode) Volatile.Write(ref current, 0);
    }

    internal bool Action(CatalogueCue cue, float pan, float gain, SoundClip? clip = null, long? stamp = null, int? expectedEpoch = null, int credits = 1)
    {
        MotionRoute route = Route;
        if (route is not (MotionRoute.Hd or MotionRoute.Motors) || cue == CatalogueCue.None ||
            !(gain > 0) || !float.IsFinite(gain) || !float.IsFinite(pan)) return false;
        int epoch = Epoch;
        if (expectedEpoch.HasValue && expectedEpoch.Value != epoch) return false;
        if (_actionEpoch != epoch)
        {
            Array.Fill(_nextAction, long.MinValue);
            Array.Fill(_gold, long.MinValue);
            Array.Fill(_blocks, long.MinValue);
            Array.Fill(_traps, long.MinValue);
            _actionEpoch = epoch;
        }
        long now = stamp ?? Now;
        ref long next = ref _nextAction[(int)cue];
        if (now < next || credits <= 0 || cue == CatalogueCue.Gold && now < _gold[_goldIndex]) return false;
        if (cue == CatalogueCue.EnemyBlock && now < _blocks[_blockIndex]) return false;
        if (cue == CatalogueCue.Trap && now < _traps[_trapIndex]) return false;
        if (route != MotionRoute.Hd || !Sound.Enabled) clip = null;
        var item = new MotionEvent(default, Math.Min(1, gain), now, epoch, clip, HdCue.Catalogue,
            Math.Clamp(pan, -1, 1), Delay: Delay(clip), Action: cue, Credits: credits);
        if (!(route == MotionRoute.Hd ? _catalogue : _motors).Put(item)) return false;
        if (cue == CatalogueCue.Gold)
        {
            _gold[_goldIndex] = now + 1000;
            if (++_goldIndex == _gold.Length) _goldIndex = 0;
        }
        next = now + CatalogueHaptics.Interval(cue);
        if (cue == CatalogueCue.Trap)
        {
            _traps[_trapIndex] = now + 1000;
            if (++_trapIndex == _traps.Length) _trapIndex = 0;
        }
        if (cue == CatalogueCue.EnemyBlock)
        {
            _blocks[_blockIndex] = now + 1000;
            if (++_blockIndex == _blocks.Length) _blockIndex = 0;
        }
        return true;
    }

    // Warnings have a per-mob limit and a single HD route. Witness
    // supplies finite, distance-weighted coordinates in the unit circle.
    // No motor conversion, sound lookup or second cooldown applies.
    internal void Windup(float pan, float gain, long now)
    {
        if (Route == MotionRoute.Hd && gain > 0 && gain <= 1 && pan >= -1 && pan <= 1)
            _catalogue.Put(new(default,gain,now,Epoch,null,HdCue.Catalogue,pan,Action:CatalogueCue.Warning));
    }

    // All producers share the game thread. The active route owns this action even
    // when the bounded PCM queue is full or a category is disabled.
    internal void Combat(HdCue cue, MotorPulse pulse, float pan, SoundClip? clip = null)
    {
        if (Route != MotionRoute.Hd || !float.IsFinite(pan) ||
            (cue is HdCue.Hit or HdCue.Damage && Sound.Enabled && !Sound.Hits)) return;
        if (!Sound.Enabled) clip = null;
        _combat.Put(new(default, 1, _clock(), Epoch, clip, cue, Math.Clamp(pan, -1, 1), pulse, Delay(clip)));
    }

    internal void Explosion(SoundClip clip, float pan, float gain, long? stamp = null)
    {
        if (Route == MotionRoute.Hd && Sound.Enabled && Sound.Explosions && gain > 0 &&
            float.IsFinite(gain) && float.IsFinite(pan) && clip.Family == SoundFamily.Explosion)
            _combat.Put(new(default, Math.Min(1, gain), stamp ?? _clock(), Epoch, clip, HdCue.Explosion,
                Math.Clamp(pan, -1, 1), Delay: Delay(clip)));
    }

    internal bool TakeMotor(out MotionEvent item)
    {
        item = default;
        if (Route != MotionRoute.Motors) return false;
        int epoch = Epoch;
        long now = _clock();
        if (_scrollEcho.Echo && now >= _scrollEcho.Stamp)
        {
            var echo = _scrollEcho;
            _scrollEcho = default;
            if (echo.Epoch == epoch && now - echo.Stamp <= MaxAgeMs) { item = echo; return true; }
        }
        if (_finisher.Action != 0 && now >= _finisher.Stamp)
        {
            var pulse = _finisher;
            _finisher = default;
            if (pulse.Epoch == epoch && now - pulse.Stamp <= MaxAgeMs) { item = pulse; return true; }
        }
        if (_motorCells.Take(epoch, now, out item)) return true;
        while (TakeFresh(_motors, epoch, now, out item))
        {
            if (item.Action == CatalogueCue.Cell && !_motorCells.Begin(ref item, now, _motors.AdjacentCells(epoch, item.Stamp))) continue;
            if (item.Action == CatalogueCue.Scroll) _scrollEcho = item with { Stamp = now + 45, Echo = true };
            if (item.Action is CatalogueCue.Elite or CatalogueCue.BossFinish)
            {
                _finisher = item with { Stamp = now + (item.Action == CatalogueCue.Elite ? 60 : 85) };
                continue;
            }
            return true;
        }
        return false;
    }

    private static bool TakeFresh(MotionRing ring, int epoch, long now, out MotionEvent item)
    {
        while (ring.Take(out item))
            if (item.Epoch == epoch && now - item.Stamp <= MaxAgeMs) return true;
        item = default;
        return false;
    }

    internal void Render(MotionMixer mixer, float[] block, int frames, int epoch, bool allowed)
    {
        mixer.Generation(epoch);
        long now = _clock();
        // Distinct rear onsets for two contacts in one tick. Combat never waits for a foot.
        if (TakeFresh(_pcm, epoch, now, out var item) && allowed) Start(item);
        while (TakeFresh(_combat, epoch, now, out item)) if (allowed) Start(item);
        if (_hdCells.Take(epoch, now, out item) && allowed) Start(item);
        while (TakeFresh(_catalogue, epoch, now, out item))
            if (allowed && (item.Action != CatalogueCue.Cell || _hdCells.Begin(ref item, now))) Start(item);
        if (_heartbeat.Episode != 0)
        {
            if (!allowed || _heartbeat.Epoch != epoch ||
                Volatile.Read(ref _activeEpisodes[(int)CatalogueCue.Curse]) != _heartbeat.Episode) _heartbeat = default;
            else if (now - _heartbeat.Stamp >= 2800)
            {
                _heartbeat = _heartbeat with { Stamp = now };
                mixer.Start(_heartbeat, _percent);
            }
        }
        bool frozen = Volatile.Read(ref _iceEpoch) == epoch;
        mixer.ReleaseEnded(_activeEpisodes, frozen, Volatile.Read(ref _charge));
        mixer.Fill(block.AsSpan(0, frames * 4), now < Volatile.Read(ref _duckUntil));
        void Start(MotionEvent cue)
        {
            if (cue.Episode != 0 && Volatile.Read(ref _activeEpisodes[(int)cue.Action]) != cue.Episode) return;
            if (cue.Action == CatalogueCue.Curse) { _heartbeat = cue; return; }
            int delay = Math.Max(0, cue.Delay - (int)Math.Max(0, now - cue.Stamp) * 48);
            if (!mixer.Start(cue with { Delay = delay }, _percent) && cue.Action == CatalogueCue.Cell)
                _hdCells.Defer(now);
        }
    }
}
