// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.IO;

namespace TwinCells.Platform.Haptics;

internal enum SoundFamily { None, Step, Land, DoorOpen, DoorKick, Elevator, Hit, Explosion, Gold,
    Jump, Roll, Ledge, DoorBreak, LiftStart, LiftChain, LiftStop, Teleport, Chest }

// Conversion runs on a worker. A and B have independent end trims and peak normalization.
internal static class SoundDsp
{
    internal const int Rate = 48000;
    private static int Ms(int ms) => ms * 48;

    internal static float[] Build(float[] pcm, int channels, SoundFamily family, bool ownerLevel, out int trim)
    {
        if (family == SoundFamily.None || (uint)family >= (uint)Profiles.Length)
            throw new InvalidDataException("Sound family has no conversion profile.");
        int onset = Onset(pcm, channels);
        trim = Math.Max(0, onset - Ms(1));
        float[] a = Variant(pcm, channels, onset, trim, family, true);
        float[] b = Variant(pcm, channels, onset, trim, family, false);
        var samples = Hybrid(a, b, Profiles[(int)family].Peak);
        if (ownerLevel) OwnerGain(samples);
        return samples;
    }

    // Soft-knee drive at the owner's 1.5x level. Remove the residual DC under
    // a signal-dependent window to preserve both silent ends and peak headroom.
    private static void OwnerGain(float[] data)
    {
        double sum = 0, square = 0;
        for (int i = 0; i < data.Length; i++)
        {
            double x = 1.5 * data[i], m = Math.Abs(x);
            const double knee = .80, room = .09999;
            if (m > knee) x = Math.CopySign(knee + room * Math.Tanh((m - knee) / room), x);
            data[i] = (float)x;
            sum += x;
            square += x * x;
        }
        if (square == 0) return;
        double peak = 0;
        for (int i = 0; i < data.Length; i++)
        {
            double x = data[i];
            data[i] = (float)(x - sum / square * x * x);
            peak = Math.Max(peak, Math.Abs(data[i]));
        }
        if (peak > .89999)
            for (int i = 0; i < data.Length; i++) data[i] *= (float)(.89999 / peak);
    }

    private static float[] Hybrid(float[] a, float[] b, double peak)
    {
        int aFrames = a.Length, bFrames = b.Length;
        int frames = Math.Max(aFrames, bFrames);
        double maxA = 0, maxB = 0;
        for (int i = 0; i < aFrames; i++) maxA = Math.Max(maxA, Math.Abs(a[i]));
        for (int i = 0; i < bFrames; i++) maxB = Math.Max(maxB, Math.Abs(b[i]));
        if (maxA <= 0 || maxB <= 0 || !(peak > 0 && peak <= 0.9)) throw new InvalidDataException("Empty source clip or bad peak.");

        var x = new double[frames];
        double max = 0;
        for (int i = 0; i < frames; i++)
        {
            double aa = i < aFrames ? a[i] / maxA : 0;
            double bb = i < bFrames ? b[i] / maxB : 0;
            x[i] = aa + 0.7 * bb;
            max = Math.Max(max, Math.Abs(x[i]));
        }
        if (!(max > 0) || !double.IsFinite(max)) throw new InvalidDataException("Invalid hybrid drive.");
        double norm = Math.Tanh(2.0);
        for (int i = 0; i < frames; i++) x[i] = Math.Tanh(2.0 * x[i] / max) / norm;

        int first = Array.FindIndex(x, v => v != 0);
        int last = Array.FindLastIndex(x, v => v != 0);
        if (first < 0 || last <= first) throw new InvalidDataException("No signal in the hybrid clip.");

        // Remove DC with a window that is zero at both ends, so the exact-zero lead-in and the tail stay clean.
        double sum = 0, weightSum = 0;
        for (int i = first; i <= last; i++)
        {
            double w = Math.Sin(Math.PI * (i - first) / (last - first));
            sum += x[i];
            weightSum += w * w;
        }
        for (int i = first; i <= last; i++)
        {
            double w = Math.Sin(Math.PI * (i - first) / (last - first));
            x[i] -= sum / weightSum * w * w;
        }

        // Short fade at the very end, then normalize to A's peak.
        int fade = Math.Min(Ms(5), frames - 1);
        for (int k = 0; k < fade; k++)
        {
            double f = (double)k / fade;
            x[frames - 1 - k] *= f * f;
        }
        max = 0;
        foreach (double v in x) max = Math.Max(max, Math.Abs(v));
        if (!(max > 0) || !double.IsFinite(max)) throw new InvalidDataException("Empty hybrid after fade.");
        var result = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            float s = (float)(x[i] / max * peak);
            result[i] = s;
        }
        return result;
    }

    // First trailing 0.75 ms RMS window to reach 6% of the loudest window (-24.4 dB).
    // The small absolute floor prevents reporting numerical noise as activity.
    internal static int Onset(float[] samples, int channels, int channelOffset = 0, int channelCount = 0)
    {
        int count = channelCount == 0 ? channels : channelCount;
        int frames = samples.Length / channels;
        const int window = 36;
        var rmsSquared = new double[frames];
        double running = 0;
        double peak = 0;
        for (int i = 0; i < frames; i++)
        {
            for (int ch = channelOffset; ch < channelOffset + count; ch++)
            {
                double sample = samples[i * channels + ch];
                running += sample * sample;
                if (i >= window)
                {
                    double past = samples[(i - window) * channels + ch];
                    running -= past * past;
                }
            }
            rmsSquared[i] = running / (window * count);
            peak = Math.Max(peak, rmsSquared[i]);
        }
        double threshold = Math.Max(0.0007 * 0.0007, peak * 0.06 * 0.06);
        int result = Array.FindIndex(rmsSquared, value => value >= threshold);
        if (result < 0) throw new InvalidDataException("No signal above the onset threshold.");
        return result;
    }

    private sealed record Profile(double Peak, double StartHz, double EndHz, int BurstMs, double BodyHz, int BodyMs, double ClickHz);
    private static readonly Profile[] Profiles =
    {
        new(0, 0, 0, 0, 0, 0, 0),
        new(0.55, 110, 110,  40, 70, 50, 205),
        new(0.85,  54,  46, 160, 120, 35, 185),
        new(0.60,  82,  96, 155,  60, 75, 195),
        new(0.75,  72,  56,  80, 110, 33, 217),
        new(0.45,  45,  45,  40,   0,  0, 230),
        new(0.70, 170, 170,  45,  60, 60, 235),
        new(0.85,  76,  45, 145, 110, 30, 195),
        new(0.40, 165, 230,  32,   0,  0, 230),
        new(.20,75,120,34,0,0,190), new(.18,95,55,62,0,0,165), new(.23,180,180,21,85,16,195),
        new(.48,55,55,57,85,50,205),
        new(.25,46,72,70,0,0,190), new(.11,145,145,19,205,15,205), new(.29,50,50,58,170,24,170),
        new(.21,90,200,65,0,0,200), new(.17,120,120,36,195,15,195),
    };

    private static float[] Variant(float[] samples, int channels, int onset, int trim, SoundFamily family, bool filtered)
    {
        Profile profile = Profiles[(int)family];
        bool loop = family == SoundFamily.Elevator;
        int frames = Math.Min(Ms(loop ? 2000 : family == SoundFamily.LiftChain ? 40 : family == SoundFamily.Teleport ? 65 : 600), samples.Length / channels - trim);
        if (loop && frames != Ms(2000)) throw new InvalidDataException("Source does not span the elevator excerpt.");
        var mono = new double[frames];
        var envelope = new double[frames];
        var novelty = new double[frames];
        var low1 = Biquad.LowPass(225, 0.5411961);
        var low2 = Biquad.LowPass(225, 1.306563);
        var dc = Biquad.HighPass(28);
        var high = Biquad.HighPass(800);
        double body = 0, fast = 0, slow = 0, maxEnvelope = 0, maxNovelty = 0;
        int first = onset - trim;
        for (int i = 0; i < frames; i++)
        {
            int offset = (trim + i) * channels;
            double a = samples[offset], b = samples[offset + channels - 1];
            double mid = (a + b) * 0.5;
            body = Follow(body, Math.Sqrt((a * a + b * b) * 0.5), 1.6, 28);
            envelope[i] = body;
            maxEnvelope = Math.Max(body, maxEnvelope);
            double edge = Math.Abs(high.Next(mid));
            fast = Follow(fast, edge, 0.55, 6);
            slow = Follow(slow, edge, 15, 42);
            novelty[i] = Math.Max(0, fast - 1.35 * slow);
            if (i >= first) maxNovelty = Math.Max(maxNovelty, novelty[i]);
            mono[i] = low2.Next(low1.Next(dc.Next(mid)));
        }
        if (maxEnvelope <= 0 || first >= frames) throw new InvalidDataException("No audio in the conversion window.");

        var wave = new double[frames];
        double lowPeak = 0;
        for (int i = first; i < frames; i++) lowPeak = Math.Max(lowPeak, Math.Abs(mono[i]));
        for (int i = first; i < frames; i++)
        {
            double level = Math.Sqrt(envelope[i] / maxEnvelope);
            if (filtered && lowPeak > 0.00001)
                wave[i] = mono[i] / lowPeak * level * Math.Min(1, (i - first) / 48.0) * 0.72;
            if (!filtered && loop)
                wave[i] = 0.27 * level * Math.Sin(2 * Math.PI * profile.StartHz * (i - first) / Rate);
        }

        // Both variants preserve the detected first edge, including when the low band rises slowly.
        Burst(wave, first, 218, 198, 10, filtered ? 0.29 : 0.22);
        if (!filtered && !loop)
        {
            Burst(wave, first, profile.StartHz, profile.EndHz, profile.BurstMs, 0.69, envelope, maxEnvelope);
            Burst(wave, first, profile.BodyHz, profile.BodyHz, profile.BodyMs, 0.34, envelope, maxEnvelope);
        }
        int next = first + Ms(loop ? 24 : 20);
        for (int i = next; i < frames; i++)
        {
            if (i < next || novelty[i] < Math.Max(0.0008, 0.19 * maxNovelty) || novelty[i] <= novelty[i - 1]) continue;
            double strength = Math.Sqrt(novelty[i] / maxNovelty);
            Burst(wave, i, profile.ClickHz, filtered ? profile.ClickHz : profile.ClickHz * 0.85,
                loop ? 14 : 9, strength * (filtered ? 0.35 : 0.46));
            next = i + Ms(loop ? 27 : 24);
        }

        if (!loop)
        {
            double max = 0;
            foreach (double value in wave) max = Math.Max(max, Math.Abs(value));
            double quiet = max * 0.012;
            int end = frames - 1;
            while (end > first && Math.Abs(wave[end]) < quiet) end--;
            frames = Math.Min(frames, end + Ms(7) + 1);
        }
        return Finish(wave, first, frames, profile.Peak);
    }

    private static double Follow(double current, double value, double attackMs, double releaseMs)
    {
        double time = value > current ? attackMs : releaseMs;
        return current + (value - current) / (time * (Rate / 1000));
    }

    private static void Burst(double[] wave, int start, double startHz, double endHz, int lengthMs, double amplitude,
        double[]? envelope = null, double maxEnvelope = 1)
    {
        int length = Ms(lengthMs);
        double phase = 0;
        for (int i = 0; i < length && start + i < wave.Length; i++)
        {
            double fraction = i / (double)length;
            double attack = Math.Min(1, i / 32.0);
            double release = (1 - fraction) * (1 - fraction);
            double level = envelope == null ? 1 : Math.Sqrt(envelope[start + i] / maxEnvelope);
            wave[start + i] += amplitude * attack * release * level * Math.Sin(phase);
            phase += 2 * Math.PI * (startHz + (endHz - startHz) * fraction) / Rate;
        }
    }

    private static float[] Finish(double[] wave, int first, int frames, double target)
    {
        double sum = 0, weightSum = 0;
        var weight = new double[frames];
        for (int i = first; i < frames; i++)
        {
            double fade = Math.Min(1, (frames - 1 - i) / (double)Ms(5));
            wave[i] *= fade * fade;
            sum += wave[i];
            weight[i] = fade * Math.Min(1, (i - first) / (double)Ms(2)) * Math.Min(1, Math.Abs(wave[i]) * 12);
            weightSum += weight[i];
        }
        if (weightSum <= 0) throw new InvalidDataException("Empty generated haptic waveform.");
        double mean = sum / weightSum;
        double peak = 0;
        for (int i = first; i < frames; i++)
        {
            wave[i] -= mean * weight[i];
            peak = Math.Max(peak, Math.Abs(wave[i]));
        }

        if (!(peak > 0) || !double.IsFinite(peak)) throw new InvalidDataException("Empty waveform after DC removal.");
        var result = new float[frames];
        double scale = target / peak;
        for (int i = first; i < frames; i++)
            result[i] = (float)(wave[i] * scale);
        return result;
    }

    private sealed class Biquad
    {
        private readonly double b0, b1, b2, a1, a2;
        private double z1, z2;

        private Biquad(double hz, double q, bool highPass)
        {
            double angle = 2 * Math.PI * hz / Rate;
            double cosine = Math.Cos(angle);
            double alpha = Math.Sin(angle) / (2 * q);
            double a0 = 1 + alpha;
            b0 = (1 + (highPass ? cosine : -cosine)) / (2 * a0);
            b1 = (highPass ? -2 : 2) * b0;
            b2 = b0;
            a1 = -2 * cosine / a0;
            a2 = (1 - alpha) / a0;
        }

        public static Biquad LowPass(double hz, double q) => new(hz, q, false);
        public static Biquad HighPass(double hz) => new(hz, 0.7071068, true);

        public double Next(double input)
        {
            double output = b0 * input + z1;
            z1 = b1 * input - a1 * output + z2;
            z2 = b2 * input - a2 * output;
            return output;
        }
    }

}
