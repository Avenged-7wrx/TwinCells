// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;

namespace TwinCells.Platform.Haptics;

internal sealed class MotionMixer
{
    private const int Rate = 48000, Fade = 96;
    internal const float Limit = .9f;
    private static readonly float[] Sine = MakeSine();
    private static readonly Wave Step = Burst(110, 135, .55, 71, 70, 110, .25, 57, .825);
    private static readonly Wave Cross = Burst(110, 135, .15, 71, 0, 110, 0, 57, .19);
    private static readonly Wave Landing = Burst(50, 240, .85, 180, 120, 90, .40, 42, 1.275);
    private static readonly Wave Impact = Burst(50, 180, .85, 60, 120, 40, .40, 12);
    internal sealed class Wave(float[] samples)
    {
        internal readonly float[] Samples = samples;
        // A conservative remaining peak for each millisecond. Computed once, outside render.
        internal readonly float[] Peaks = RemainingPeaks(samples);
        private static float[] RemainingPeaks(float[] data)
        {
            var peaks = new float[(data.Length + 47) / 48];
            float peak = 0;
            for (int i = data.Length - 1; i >= 0; --i) peaks[i / 48] = peak = Math.Max(peak, Math.Abs(data[i]));
            return peaks;
        }
    }
    private static readonly Wave Sword = Burst(170, 45, .70, 15, 60, 60, .50, 25);
    private static readonly Wave Draw = Burst(65, 60, .48, 150, 100, 60, .20, 100);
    private static readonly Wave?[] Actions = CatalogueHaptics.MakeWaves();
    private struct Voice
    {
        internal Wave L, R;
        internal int At, Delay, Duration, Priority, Episode, Release, ReleaseFrames;
        internal CatalogueCue Action;
        internal float Lgain, Rgain, Peak, Phase, Ramp;
        internal HdCue Kind;
        internal float Duck;
        internal bool Sweep;
    }
    private readonly Voice[] _voices = new Voice[4];
    private float _charge;
    private int _epoch, _fade, _next;
    private float _lastL, _lastR, _tailL, _tailR, _duck = 1;
    // Force the tables to be built before asking the driver for the first block.
    static MotionMixer() { }

    private static float[] MakeSine()
    {
        var table = new float[4096];
        for (int i = 0; i < table.Length; i++) table[i] = (float)Math.Sin(2 * Math.PI * i / table.Length);
        return table;
    }

    private static Wave Burst(int hz, int ms, double amplitude, int decay, int hz2, int ms2, double amplitude2, int decay2, double target = 0)
    {
        var result = new float[Math.Max(ms, ms2) * 48];
        double sum = 0, windows = 0;
        double Sample(int i, int freq, int length, double level, int tau) =>
            i >= length ? 0 : level * Math.Exp(-i / (48.0 * tau)) * Sine[(long)i * freq * Sine.Length / Rate % Sine.Length]
                * Math.Min(1, Math.Min(i, length - 1 - i) / (double)Fade);
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = (float)(Sample(i, hz, ms * 48, amplitude, decay) + Sample(i, hz2, ms2 * 48, amplitude2, decay2));
            sum += result[i];
            windows += Math.Min(1, Math.Min(i, result.Length - 1 - i) / (double)Fade);
        }
        // Remove the finite burst's DC component under its edge envelope, keeping both endpoints exactly zero.
        for (int i = 0; i < result.Length; i++)
            result[i] -= (float)(sum / windows * Math.Min(1, Math.Min(i, result.Length - 1 - i) / (double)Fade));
        if (target <= 0) return new Wave(result);
        // Normalize the dry wave, then compress only the top of the owner-level transient.
        // These tables are built once. Render uses linear gains and never clips a sample.
        double peak = 0;
        foreach (float sample in result) peak = Math.Max(peak, Math.Abs(sample));
        static double Knee(double x) => x <= .825 ? x : .825 + .075 * (1 - Math.Exp(-((x - .825) / .075)));
        sum = 0;
        for (int i = 0; i < result.Length; i++)
        {
            double sample = result[i] * target / peak;
            result[i] = (float)Math.CopySign(Knee(Math.Abs(sample)), sample);
            sum += result[i];
        }
        peak = 0;
        for (int i = 0; i < result.Length; i++)
        {
            result[i] -= (float)(sum / windows * Math.Min(1, Math.Min(i, result.Length - 1 - i) / (double)Fade));
            peak = Math.Max(peak, Math.Abs(result[i]));
        }
        float scale = (float)(Knee(target) / peak);
        for (int i = 0; i < result.Length; i++) result[i] *= scale;
        return new Wave(result);
    }

    internal void Generation(int epoch)
    {
        if (epoch == _epoch) return;
        _epoch = epoch;
        Array.Clear(_voices);
        _tailL = _lastL; _tailR = _lastR; _fade = Fade;
    }

    internal bool Start(MotionEvent item, int percent)
    {
        if (item.Kind == HdCue.StopDraw)
        {
            for (int i = 0; i < _voices.Length; i++)
                if (_voices[i].L != null && _voices[i].Kind == HdCue.Draw) Retire(i);
            return true;
        }
        bool contact = item.Kind is HdCue.Hit or HdCue.Damage or HdCue.Stock or HdCue.Explosion;
        if (contact || item.Action == CatalogueCue.Warning)
        {
            for (int i = 0; i < _voices.Length; i++)
            {
                ref var voice = ref _voices[i];
                if (voice.L == null) continue;
                if (contact && voice.Action == CatalogueCue.Warning) voice = default;
                if (!contact && voice.Kind is HdCue.Hit or HdCue.Damage or HdCue.Stock or HdCue.Explosion) return false;
            }
        }
        bool motion = item.Kind == HdCue.Movement;
        bool action = item.Kind == HdCue.Catalogue;
        bool land = motion && item.Cue == MotionCue.Landing;
        int priority = item.Kind switch
        {
            HdCue.Movement => land ? 2 : 1, HdCue.Draw => 1, HdCue.Release => 3,
            HdCue.Catalogue when item.Action == CatalogueCue.Partner => 2,
            HdCue.Catalogue when item.Action is CatalogueCue.Cell or CatalogueCue.Flask or CatalogueCue.HealRise or CatalogueCue.Vine => 1,
            HdCue.Catalogue when item.Action == CatalogueCue.Rescued => 3,
            HdCue.Catalogue when item.Action is CatalogueCue.EnemyBlock or CatalogueCue.Shield or CatalogueCue.Elite => 3,
            HdCue.Catalogue when item.Action is CatalogueCue.BossFinish or CatalogueCue.BossDeath => 4,
            HdCue.Catalogue when item.Action is CatalogueCue.Invest or CatalogueCue.Forge or CatalogueCue.Purchase
                or CatalogueCue.Splat or CatalogueCue.Alive => 1,
            HdCue.Catalogue when item.Action is CatalogueCue.BossReady or CatalogueCue.BossPhase => 1,
            HdCue.Catalogue when Sustained(item.Action) || item.Action == CatalogueCue.Whip => 1,
            HdCue.Catalogue when item.Action is CatalogueCue.Poison or CatalogueCue.Thaw or CatalogueCue.Shock
                or CatalogueCue.CurseKill or CatalogueCue.CurseEnd or CatalogueCue.Ready => 1,
            HdCue.Catalogue => item.Action is CatalogueCue.Parry or CatalogueCue.Stomp or CatalogueCue.Dive or CatalogueCue.BreakFloor ? 3 : 0,
            HdCue.Explosion or HdCue.Hit => 4, HdCue.Damage or HdCue.Stock => 5, _ => 6
        };
        int slot = -1;
        for (int n = 0; n < _voices.Length; n++)
        {
            int i = (_next + n) & 3;
            ref var v = ref _voices[i];
            if (v.L == null) { slot = i; break; }
            if (action && v.Kind != HdCue.Catalogue) continue;
            if (v.Priority <= priority && (slot < 0 || v.Priority < _voices[slot].Priority ||
                (v.Priority == _voices[slot].Priority && v.At > _voices[slot].At))) slot = i;
        }
        if (slot < 0) return false;
        bool left = item.Cue == MotionCue.LeftStep;
        Wave l, r;
        float gain, pan = item.Pan;
        int duration;
        if (action)
        {
            l = r = item.Clip?.Wave ?? Actions[(int)item.Action]!;
            gain = percent * .01f * item.Weight;
            if (item.Clip != null && item.Action is CatalogueCue.EnemyBlock or CatalogueCue.Shield)
                gain *= (item.Action == CatalogueCue.EnemyBlock ? .36f : .49f) / .44f;
            duration = l.Samples.Length;
            if (item.Action == CatalogueCue.Invest && item.Credits < 3)
                duration = Math.Min(duration, (item.Credits == 1 ? 30 : 95) * 48);
        }
        else if (motion && item.Clip == null && item.Action is CatalogueCue.Water or CatalogueCue.Wet or CatalogueCue.Wood)
        {
            l = r = Actions[(int)item.Action]!;
            gain = percent * .01f;
            duration = l.Samples.Length;
        }
        else if (motion && item.Clip == null)
        {
            l = land ? Landing : left ? Step : Cross;
            r = land ? Landing : left ? Cross : Step;
            pan = 0; // C1 wave has its own opposite-grip carrier.
            gain = percent * .01f * (land ? .55f + .45f * item.Weight : 1f);
            float peakL = l.Peaks[0] * gain, peakR = r.Peaks[0] * gain;
            for (int i = 0; i < _voices.Length; i++)
            {
                ref var v = ref _voices[i];
                if (i == slot || v.L == null || v.Kind == HdCue.Catalogue) continue;
                int at = (int)((long)v.At * v.L.Samples.Length / v.Duration) / 48;
                peakL += v.L.Peaks[at] * v.Lgain;
                peakR += v.R.Peaks[at] * v.Rgain;
            }
            float peak = Math.Max(peakL, peakR);
            if (peak > Limit - .00001f)
            {
                // A loud fallback landing leaves room for the following foot without ducking combat.
                float scale = (Limit - .00001f) / peak;
                gain *= scale;
                for (int i = 0; i < _voices.Length; i++)
                    if (_voices[i].Kind == HdCue.Movement) { _voices[i].Lgain *= scale; _voices[i].Rgain *= scale; }
            }
            duration = l.Samples.Length;
        }
        else
        {
            l = r = item.Clip?.Wave ?? item.Kind switch
            {
                HdCue.Damage or HdCue.Life or HdCue.Stock => Impact, HdCue.Draw => Draw, _ => Sword
            };
            // Stage A has already applied the owner's intensity to a combat pulse.
            gain = motion ? percent * .01f * (land ? .55f + .45f * item.Weight : 1f) :
                item.Kind == HdCue.Explosion ? percent * .01f * item.Weight :
                item.Pulse.Strength / 64000f;
            duration = item.Clip != null ? l.Samples.Length : 48 * (int)Math.Clamp(item.Pulse.DurationMs, 1u, 1000u);
        }
        if (_voices[slot].L != null && _voices[slot].Kind != HdCue.Catalogue) Retire(slot);
        _voices[slot] = new Voice { L = l, R = r, Duration = duration, Delay = item.Delay, Priority = priority, Kind = item.Kind,
            Duck = 1, Sweep = item.Action == CatalogueCue.Teleport, Episode = item.Episode, Action = item.Action, Peak = gain,
            Lgain = gain * (1 - .9f * Math.Max(0, pan)), Rgain = gain * (1 + .9f * Math.Min(0, pan)) };
        _next = (slot + 1) & 3;
        return true;
    }

    private static bool Sustained(CatalogueCue action) => action is CatalogueCue.Charge or CatalogueCue.Flame
        or CatalogueCue.Arc or CatalogueCue.Thunder or CatalogueCue.Chain;

    internal void ReleaseEnded(int[] active, bool frozen = false, float charge = 0)
    {
        _charge = float.IsFinite(charge) ? charge : 0;
        foreach (ref var v in _voices.AsSpan())
        {
            if (frozen && v.L != null && (v.Kind is HdCue.Draw or HdCue.Movement ||
                v.Action is CatalogueCue.Fall or CatalogueCue.Fire || Sustained(v.Action)))
            {
                _tailL = _lastL; _tailR = _lastR; _fade = Fade; v = default;
                continue;
            }
            if (v.Episode == 0 || v.Release != 0 || System.Threading.Volatile.Read(ref active[(int)v.Action]) == v.Episode) continue;
            if (v.At == 0) { v = default; continue; }
            v.Release = v.ReleaseFrames = 48 * (v.Action switch
            {
                CatalogueCue.HealRise => 45, CatalogueCue.Fire => 25, CatalogueCue.Flame => 42,
                CatalogueCue.Arc or CatalogueCue.Thunder => 33, CatalogueCue.Chain => 38, CatalogueCue.Charge => 30, _ => 20
            });
            v.Duration = Math.Min(v.Duration, v.At + v.Release);
        }
    }

    private void Retire(int slot)
    {
        _tailL = _lastL; _tailR = _lastR; _fade = Fade;
        _voices[slot] = default;
    }

    internal void Fill(Span<float> pcm, bool duck)
    {
        pcm.Clear();
        int frames = pcm.Length / 4;
        bool underHit = false;
        foreach (ref var v in _voices.AsSpan())
            underHit |= v.L != null && v.Kind is HdCue.Hit or HdCue.Damage or HdCue.Explosion or HdCue.Stock;
        for (int n = 0; n < _voices.Length; n++)
        {
            ref var v = ref _voices[n];
            if (v.L == null) continue;
            float[] left = v.L.Samples, right = v.R.Samples;
            int skip = Math.Min(frames, v.Delay);
            v.Delay -= skip;
            int count = Math.Min(frames - skip, v.Duration - v.At);
            int p = skip * 4 + 2;
            // For a fixed-pan catalogue voice, choose the envelope once per
            // block. Keep the same gain order and 4/35 ms slew sample for sample.
            if (v.Kind == HdCue.Catalogue && !v.Sweep && v.Release == 0 &&
                v.Action is not (CatalogueCue.Charge or CatalogueCue.Elite or CatalogueCue.BossFinish))
            {
                float scale = v.Duck, lg = v.Lgain, rg = v.Rgain;
                bool reduce = underHit && v.Priority <= 1;
                float target = reduce ? .15f : 1f;
                int at = v.At, end = at + count;
                for (; at < end && scale != target; at++, p += 4)
                {
                    scale = reduce ? Math.Max(.15f, scale - .85f / 192) : Math.Min(1, scale + .85f / 1680);
                    pcm[p] += left[at] * lg * scale;
                    pcm[p+1] += right[at] * rg * scale;
                }
                v.Duck = scale;
                for (; at < end; at++, p += 4)
                {
                    pcm[p] += left[at] * lg * scale;
                    pcm[p+1] += right[at] * rg * scale;
                }
            }
            else if (v.Kind == HdCue.Catalogue)
            {
                for (int f = 0; f < count; f++, p += 4)
                {
                    v.Duck = underHit && v.Priority <= 1 ? Math.Max(.15f, v.Duck - .85f / 192) : Math.Min(1, v.Duck + .85f / 1680);
                    int at = v.At + f;
                    if (v.Action == CatalogueCue.Charge && ReferenceEquals(v.L, Actions[(int)CatalogueCue.Charge]))
                    {
                        // The producer only publishes normalized charge at 30 Hz.
                        // Slew both frequency and amplitude, retaining phase between blocks.
                        v.Ramp += (_charge - v.Ramp) * .002f;
                        v.Phase += (72 + 61 * v.Ramp) * Sine.Length / Rate;
                        if (v.Phase >= Sine.Length) v.Phase -= Sine.Length;
                        float amp = Math.Min(1, at / 240f) * (.06f + .24f * v.Ramp);
                        if (v.Release > 0) amp *= (float)--v.Release / v.ReleaseFrames;
                        float sample = Sine[(int)v.Phase] * amp * v.Duck;
                        pcm[p] += sample * v.Lgain;
                        pcm[p+1] += sample * v.Rgain;
                        continue;
                    }
                    if (v.Action is CatalogueCue.Elite or CatalogueCue.BossFinish)
                    {
                        float progress = (float)at / v.Duration;
                        float sample = left[at] * v.Duck;
                        pcm[p] += sample * (v.Lgain + (v.Peak - v.Lgain) * progress);
                        pcm[p+1] += sample * (v.Rgain + (v.Peak - v.Rgain) * progress);
                        continue;
                    }
                    if (v.Release > 0)
                    {
                        float gain = (float)--v.Release / v.ReleaseFrames * v.Duck;
                        pcm[p] += left[at] * v.Lgain * gain;
                        pcm[p + 1] += right[at] * v.Rgain * gain;
                        continue;
                    }
                    if (v.Sweep)
                    {
                        float pan = 2f * at / Math.Max(1, v.Duration - 1) - 1;
                        pcm[p] += left[at] * v.Lgain * v.Duck * (1 - .9f * Math.Max(0, pan));
                        pcm[p + 1] += right[at] * v.Rgain * v.Duck * (1 + .9f * Math.Min(0, pan));
                        continue;
                    }
                    pcm[p] += left[at] * v.Lgain * v.Duck;
                    pcm[p + 1] += right[at] * v.Rgain * v.Duck;
                }
            }
            else if (v.Duration == left.Length)
            {
                for (int f = 0; f < count; f++, p += 4)
                {
                    pcm[p] += left[v.At + f] * v.Lgain;
                    pcm[p + 1] += right[v.At + f] * v.Rgain;
                }
            }
            else
            {
                for (int f = 0; f < count; f++, p += 4)
                {
                    int at = (int)((long)(v.At + f) * (left.Length - 1) / Math.Max(1, v.Duration - 1));
                    pcm[p] += left[at] * v.Lgain;
                    pcm[p + 1] += right[at] * v.Rgain;
                }
            }
            v.At += count;
            if (v.At == v.Duration && v.Episode != 0 && v.ReleaseFrames == 0 &&
                (v.Action == CatalogueCue.Fire || Sustained(v.Action)))
            {
                // A cached attack is a one-shot. Its continuation is always
                // the held texture, independent of the source buffer lifetime.
                v.L = v.R = Actions[(int)v.Action]!;
                v.At = 0;
                v.Duration = v.L.Samples.Length;
            }
            else if (v.At == v.Duration) v = default;
            // Keep the 58 Hz plateau phase-continuous on unusually long
            // descents. The table has a full spare second past the wrap.
            else if (v.Action == CatalogueCue.Fall && v.At >= 96000 && v.Release == 0) v.At -= 48000;
        }
        for (int p = 2; p < pcm.Length; p += 4)
        {
            _duck = duck ? Math.Max(.25f, _duck - .75f / 192) : Math.Min(1, _duck + .75f / 1680);
            float tail = _fade > 0 ? --_fade / (float)Fade : 0;
            _lastL = pcm[p] = Bounded(pcm[p]) * (_duck * (1 - tail)) + _tailL * tail;
            _lastR = pcm[p + 1] = Bounded(pcm[p + 1]) * (_duck * (1 - tail)) + _tailR * tail;
        }
    }

    // Act only on overlapping/overdriven crests. Individual pre-compressed clips retain their PCM.
    private static float Bounded(float sample)
    {
        float magnitude = Math.Abs(sample);
        if (magnitude <= .89999f) return sample;
        float excess = magnitude - .89999f;
        return MathF.CopySign(.89999f + .000009f * excess / (.000009f + excess), sample);
    }
}
