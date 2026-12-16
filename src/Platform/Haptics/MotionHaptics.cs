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
    internal static MotionSettings Read(int percent) => new(
        System.Environment.GetEnvironmentVariable("TC_DUALSENSE_HAPTICS")?.ToLowerInvariant() switch
        { "hd" => HapticMode.Hd, "motors" => HapticMode.Motors, _ => HapticMode.Auto },
        System.Environment.GetEnvironmentVariable("TC_DUALSENSE_MOVEMENT") != "0",
        System.Environment.GetEnvironmentVariable("TC_DUALSENSE_ENVIRONMENT") != "0", percent);
}

internal readonly record struct MotionEvent(MotionCue Cue, float Weight, long Stamp, int Epoch, SoundClip? Clip = null,
    HdCue Kind = HdCue.Movement, float Pan = 0, MotorPulse Pulse = default, int Delay = 0, CatalogueCue Action = default)
{
    internal MotorPulse Motor(int percent)
    {
        if (Kind == HdCue.Catalogue) return CatalogueHaptics.Motor(Action, Weight).Scale(percent);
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
    internal bool Put(MotionEvent item)
    {
        uint at = _write;
        if (unchecked(at - Volatile.Read(ref _read)) == 256) return false;
        _events[at & 255] = item;
        Volatile.Write(ref _write, unchecked(at + 1));
        return true;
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
    private readonly long[] _nextAction = new long[(int)CatalogueCue.Chest + 1];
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
    internal void Step(SoundClip? clip = null, long? stamp = null) => Post(false, 0, clip, stamp);
    internal void Land(double height, SoundClip? clip = null, long? stamp = null)
    {
        if (height > 0 && double.IsFinite(height)) Post(true, (float)Math.Min(height / 1.5, 1), clip, stamp);
    }

    private void Post(bool landing, float weight, SoundClip? clip, long? stamp)
    {
        MotionRoute route = Route;
        if (route != MotionRoute.Hd && route != MotionRoute.Motors) return;
        if (route == MotionRoute.Hd && Sound.Enabled && !(landing ? Sound.Land : Sound.Steps)) return;
        int epoch = Epoch;
        if (_producerEpoch != epoch)
        {
            _producerEpoch = epoch;
            _right = false;
        }
        // Hero.playStepSound already represents one animation contact. Equal stamps are valid.
        long now = stamp ?? _clock();
        var cue = landing ? MotionCue.Landing : _right ? MotionCue.RightStep : MotionCue.LeftStep;
        if (route != MotionRoute.Hd || !Sound.Enabled) clip = null;
        if (!(route == MotionRoute.Hd ? _pcm : _motors).Put(new(cue, weight, now, epoch, clip,
            Pan: landing ? 0 : _right ? 1 : -1, Delay: Delay(clip)))) return;
        _right = !landing && !_right;
    }

    private int Delay(SoundClip? clip) => clip == null ? 0 : Math.Max(0, clip.Trim + Sound.OffsetMs * 48);

    internal bool Action(CatalogueCue cue, float pan, float gain, SoundClip? clip = null, long? stamp = null, int? expectedEpoch = null)
    {
        MotionRoute route = Route;
        if (route is not (MotionRoute.Hd or MotionRoute.Motors) || cue == CatalogueCue.None ||
            !(gain > 0) || !float.IsFinite(gain) || !float.IsFinite(pan)) return false;
        int epoch = Epoch;
        if (expectedEpoch.HasValue && expectedEpoch.Value != epoch) return false;
        if (_actionEpoch != epoch) { Array.Fill(_nextAction, long.MinValue); _actionEpoch = epoch; }
        long now = stamp ?? Now;
        ref long next = ref _nextAction[(int)cue];
        if (now < next) return false;
        if (route != MotionRoute.Hd || !Sound.Enabled) clip = null;
        var item = new MotionEvent(default, Math.Min(1, gain), now, epoch, clip, HdCue.Catalogue,
            Math.Clamp(pan, -1, 1), Delay: Delay(clip), Action: cue);
        if (!(route == MotionRoute.Hd ? _catalogue : _motors).Put(item)) return false;
        next = now + CatalogueHaptics.Interval(cue);
        return true;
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
        if (Route == MotionRoute.Motors) return TakeFresh(_motors, Epoch, _clock(), out item);
        item = default;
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
        while (TakeFresh(_catalogue, epoch, now, out item)) if (allowed) Start(item);
        mixer.Fill(block.AsSpan(0, frames * 4), now < Volatile.Read(ref _duckUntil));
        void Start(MotionEvent cue) => mixer.Start(cue with {
            Delay = Math.Max(0, cue.Delay - (int)Math.Max(0, now - cue.Stamp) * 48) }, _percent);
    }
}
