// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace TwinCells.Platform.Haptics;

internal readonly record struct SoundSettings(bool Enabled, bool Steps, bool Land, bool Hits, bool Explosions, int OffsetMs)
{
    internal static SoundSettings Read()
    {
        static bool On(string name) => Environment.GetEnvironmentVariable(name)?.ToLowerInvariant() is not ("off" or "0");
        int offset = int.TryParse(Environment.GetEnvironmentVariable("TC_DUALSENSE_SOUND_OFFSET_MS"), out int ms)
            ? Math.Clamp(ms, -100, 100) : 0;
        return new(On("TC_DUALSENSE_SOUND_HAPTICS"), On("TC_DUALSENSE_SOUND_STEPS"), On("TC_DUALSENSE_SOUND_LAND"),
            On("TC_DUALSENSE_SOUND_HITS"), On("TC_DUALSENSE_SOUND_EXPLOSIONS"), offset);
    }

    internal bool Allows(SoundFamily family) => family switch
    {
        SoundFamily.Step => Steps, SoundFamily.Land => Land, SoundFamily.Hit => Hits,
        SoundFamily.Explosion => Explosions, SoundFamily.None => false, _ => Enabled
    };
}

internal static class SoundCatalog
{
    // Independent of the original C2 allowlist. Playback also requires the matching local catalogue action.
    internal static SoundFamily MatchAction(ReadOnlySpan<char> root, ReadOnlySpan<char> folder, ReadOnlySpan<char> file)
    {
        if (!root.SequenceEqual("sfx")) return SoundFamily.None;
        if (folder.SequenceEqual("cine"))
        {
            if (file is "intro_slime_penetration.wav") return SoundFamily.Splat;
            if (file is "intro_alive.wav") return SoundFamily.Alive;
        }
        if (folder.SequenceEqual("env") && file is "trap_spike.wav" or "trap_shot.wav") return SoundFamily.Trap;
        if (folder.SequenceEqual("env") && file is "cliff_thunder1.wav" or "cliff_thunder2.wav" or
            "cliff_thunder3.wav" or "cliff_thunder4.wav") return SoundFamily.Weather;
        if (folder.SequenceEqual("inter"))
        {
            if (file is "clock_bell2.wav") return SoundFamily.Clock;
            if (file is "bank_elevator_bell1.wav" or "bank_elevator_bell2.wav" or "bank_elevator_bell3.wav" or
                "bank_elevator_bell4.wav" or "bank_elevator_bell5.wav") return SoundFamily.Bank;
        }
        if (folder.SequenceEqual("hero")) return file switch
        {
            "jump.wav" or "xmas_jump.wav" or "xmas_jump2.wav" => SoundFamily.Jump,
            "roll.wav" or "xmas_roll.wav" => SoundFamily.Roll,
            "climb1.wav" or "climb2.wav" => SoundFamily.Ledge,
            "use_potion.wav" => SoundFamily.Flask, "stomp_floorbreak.wav" => SoundFamily.BreakFloor,
            "stomp_char1.wav" or "stomp_char2.wav" => SoundFamily.Dive,
            _ => ClimbMaterial(file) != 0 ? SoundFamily.Climb : SoundFamily.None
        };
        if (folder.SequenceEqual("inter")) return file switch
        {
            "door_open.wav" => SoundFamily.DoorKick,
            "door_iron1.wav" or "door_iron2.wav" or "door_gold.wav" => SoundFamily.DoorOpen,
            "door_break.wav" => SoundFamily.DoorBreak,
            "elevator.wav" => SoundFamily.LiftStart, "elevator_loop.wav" => SoundFamily.LiftChain,
            "elevator_stop.wav" => SoundFamily.LiftStop,
            "portal_use1.wav" => SoundFamily.Teleport, "chest_open1.wav" => SoundFamily.Chest,
            "gold_1.wav" => SoundFamily.Gold, "absorb.wav" => SoundFamily.Cell,
            "pick_weapon.wav" or "pick_active.wav" or "pick_talisman.wav" or "pick_book.wav" or
                "pick_food.wav" or "pick_precious.wav" or "pick_flask.wav" => SoundFamily.Item,
            "pick_power.wav" => SoundFamily.Scroll, "rune_grow.wav" => SoundFamily.Vine, _ => SoundFamily.None
        };
        if (folder.SequenceEqual("enm") && file.SequenceEqual("stomp_char2.wav")) return SoundFamily.Stomp;
        if (folder.SequenceEqual("weapon"))
        {
            var channel = file switch
            {
                "fire_spell2_loop.wav" => SoundFamily.Flame,
                "spell_thunder.wav" => SoundFamily.Lightning,
                "weapon_electricshield_loop.wav" => SoundFamily.Thunder,
                "weapon_electricwhip_release1.wav" or "weapon_electricwhip_release2.wav" => SoundFamily.Whip,
                "weapon_club_charge1.wav" or "weapon_club_charge2.wav" or "weapon_club_charge3.wav" or
                "weapon_katana_charge2.wav" or "weapon_finger_charge.wav" => SoundFamily.Charge,
                _ => SoundFamily.None
            };
            if (channel != SoundFamily.None) return channel;
        }
        if (folder.SequenceEqual("weapon") && file is "weapon_shield_block.wav" or "weapon_shield_block2.wav" or
            "weapon_shield_block3.wav" or "weapon_bumphield_block.wav" or "weapon_iceshield_hit.wav") return SoundFamily.Parry;
        if (folder.SequenceEqual("active")) return file switch
        {
            "active_feather_dash.wav" => SoundFamily.Roll,
            "active_etheral_door_open.wav" => SoundFamily.DoorOpen, _ => SoundFamily.None
        };
        return SoundFamily.None;
    }

    // Called only after Match confirmed a shipped step variant.
    internal static CatalogueCue StepMaterial(ReadOnlySpan<char> file) => file[..^5] switch
    {
        "step_water" => CatalogueCue.Water,
        "step_wet" or "step_pipe_wet" or "step_wood_wet" => CatalogueCue.Wet,
        "step_wood" => CatalogueCue.Wood, _ => 0
    };

    internal static CatalogueCue ClimbMaterial(ReadOnlySpan<char> file)
    {
        if (file.Length < 15 || !file.EndsWith(".wav", StringComparison.Ordinal)) return 0;
        int n = file[^5] - '0';
        if (n is < 1 or > 4) return 0;
        return file[..^5] switch
        {
            "climb_plant" when n <= 3 => CatalogueCue.Climb,
            "climb_pipe" when n <= 3 => CatalogueCue.ClimbMetal,
            "climb_chain" => CatalogueCue.ClimbMetal,
            "climb_wood" when n <= 3 => CatalogueCue.ClimbWood,
            "climb_rope" or "climb_rope_wood" => CatalogueCue.ClimbWood,
            _ => 0
        };
    }

    internal static SoundFamily Match(ReadOnlySpan<char> root, ReadOnlySpan<char> folder, ReadOnlySpan<char> file)
    {
        if (!root.SequenceEqual("sfx") || !file.EndsWith(".wav", StringComparison.Ordinal)) return SoundFamily.None;
        var name = file[..^4];
        if (folder.SequenceEqual("hero"))
        {
            if (name.SequenceEqual("land")) return SoundFamily.Land;
            if (name.Length < 5) return SoundFamily.None;
            int n = name[^1] - '0';
            var material = name[..^1];
            int variants = material switch
            {
                "step" or "step_wet" or "step_pipe" or "step_pipe_wet" => 6,
                "step_wood" or "step_wood_wet" => 3, "step_water" => 2, _ => 0
            };
            return n >= 1 && n <= variants ? SoundFamily.Step : SoundFamily.None;
        }
        if (folder.SequenceEqual("weapon") && name.StartsWith("hit_", StringComparison.Ordinal)) return SoundFamily.Hit;
        if ((folder.SequenceEqual("env") || folder.SequenceEqual("active") || folder.SequenceEqual("weapon") || folder.SequenceEqual("enm"))
            && name.Contains("explo", StringComparison.Ordinal)) return SoundFamily.Explosion;
        return SoundFamily.None;
    }
}

internal sealed class SoundClip(long key, SoundFamily family, float[] samples, int trim)
{
    internal readonly long Key = key;
    internal readonly SoundFamily Family = family;
    internal readonly int Trim = trim;
    internal readonly MotionMixer.Wave Wave = new(samples);
}

// One in-flight upload, one worker and a fixed open-addressed index. Once full, keep the
// existing clips. Commands and active mixer voices can therefore borrow them without eviction races.
internal sealed class SoundBank
{
    internal const int SnapshotBytes = 64 * 1024, CacheBytes = 8 * 1024 * 1024;
    private readonly byte[] _bytes = new byte[SnapshotBytes];
    private readonly SoundClip?[] _clips = new SoundClip?[256];
    private int _busy, _stop, _used, _count;
    private long _key;
    private SoundFamily _family;
    private int _rate, _channels, _format, _size;
    private readonly Thread _worker;

    internal SoundBank()
    {
        // Fault in every snapshot page before enabling the upload hook.
        for (int i = 0; i < _bytes.Length; i += 4096) _bytes[i] = 1;
        _worker = new Thread(Work) { IsBackground = true, Name = "Twin Cells sound clips", Priority = ThreadPriority.BelowNormal };
        _worker.Start();
    }

    internal void Close()
    {
        Volatile.Write(ref _stop, 1);
        _worker.Join(); // Called by the retiring audio worker after disposing its private stream.
    }
    internal bool Available => Volatile.Read(ref _busy) == 0 && Volatile.Read(ref _stop) == 0 &&
        Volatile.Read(ref _used) < CacheBytes - 128 * 1024 && Volatile.Read(ref _count) < _clips.Length / 2;

    private int Slot(long key)
    {
        int i = (int)((ulong)key ^ ((ulong)key >> 32)) & 255;
        while (Volatile.Read(ref _clips[i]) is { } clip && clip.Key != key) i = (i + 1) & 255;
        return i;
    }

    internal SoundClip? Find(long key)
    {
        if (key == 0) return null;
        // The worker can fill a vacant slot between the probe and this read.
        var clip = Volatile.Read(ref _clips[Slot(key)]);
        return clip?.Key == key ? clip : null;
    }

    // Leave room inside the 100 us callback budget for the last page, native getters and return.
    private static readonly long CopyTicks = Math.Max(1, Stopwatch.Frequency * 32 / 1_000_000);
    internal static long CopyDeadline() => Stopwatch.GetTimestamp() + CopyTicks;

    // The pinned proxy may take a read lock before returning Buffer.sound. Keep the existing
    // 32 us allowance for classification and copying after a quick read, with a 40 us total cap.
    internal static long RemainingUploadDeadline(long firstReadDeadline)
    {
        long now = Stopwatch.GetTimestamp();
        return now >= firstReadDeadline ? 0 : Math.Min(now + CopyTicks, firstReadDeadline + CopyTicks / 4);
    }

    internal bool Capture(long key, SoundFamily family, nint address, int size, int capacity, int format, int channels, int rate, long deadline = 0)
    {
        if (deadline == 0) deadline = CopyDeadline();
        if (!Available || key == 0 || address == 0 || size <= 0 || size > capacity || channels is < 1 or > 2 ||
            rate is < 8000 or > 96000 || format is < 0 or > 2 || family == SoundFamily.None || Find(key) != null) return false;
        int stride = channels * (1 << format);
        if (size % stride != 0) return false;
        int frames = Math.Min(Math.Min(size / stride, rate * 65 / 100), SnapshotBytes / stride);
        int count = frames * stride;
        if (frames < 36 || Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return false;
        try
        {
            for (int offset = 0; offset < count; offset += 4096)
            {
                if (Stopwatch.GetTimestamp() >= deadline)
                {
                    Volatile.Write(ref _busy, 0);
                    return false;
                }
                Marshal.Copy(address + offset, _bytes, offset, Math.Min(4096, count - offset));
            }
            // Preemption or a page fault in the final chunk can cross the deadline too.
            if (Stopwatch.GetTimestamp() >= deadline)
            {
                Volatile.Write(ref _busy, 0);
                return false;
            }
            _key = key; _family = family; _size = count; _format = format; _channels = channels; _rate = rate;
            Volatile.Write(ref _busy, 2);
            return true;
        }
        catch { Volatile.Write(ref _busy, 0); throw; }
    }

    private void Work()
    {
        var scratch = new SoundDsp.Workspace();
        while (Volatile.Read(ref _stop) == 0)
        {
            if (Volatile.Read(ref _busy) != 2) { Thread.Sleep(8); continue; }
            try
            {
                var pcm = Resample(_bytes.AsSpan(0, _size), _format, _channels, _rate);
                var samples = SoundDsp.Build(pcm, _channels, _family, true, out int trim, scratch);
                var clip = new SoundClip(_key, _family, samples, trim);
                int bytes = (samples.Length + clip.Wave.Peaks.Length) * sizeof(float);
                if (bytes <= CacheBytes - _used)
                {
                    Volatile.Write(ref _clips[Slot(_key)], clip);
                    Volatile.Write(ref _used, _used + bytes);
                    Volatile.Write(ref _count, _count + 1);
                }
            }
            catch (InvalidDataException) { } // Silence, bad format or an empty excerpt.
            finally { Volatile.Write(ref _busy, 0); }
        }
    }

    internal static float[] Resample(ReadOnlySpan<byte> data, int format, int channels, int rate)
    {
        var i16 = MemoryMarshal.Cast<byte, short>(data);
        var f32 = MemoryMarshal.Cast<byte, float>(data);
        int count = data.Length / (1 << format);
        var input = new float[count];
        for (int i = 0; i < count; i++)
        {
            input[i] = format switch { 0 => (data[i] - 128) / 128f, 1 => i16[i] / 32768f, _ => f32[i] };
            if (!float.IsFinite(input[i])) throw new InvalidDataException("Non-finite upload");
        }
        if (rate == SoundDsp.Rate) return input;
        int frames = count / channels;
        var output = new float[(int)((long)frames * SoundDsp.Rate / rate) * channels];
        for (int i = 0; i < output.Length / channels; i++)
        {
            long phase = (long)i * rate;
            int a = (int)(phase / SoundDsp.Rate), b = Math.Min(frames - 1, a + 1);
            float fraction = (phase % SoundDsp.Rate) / (float)SoundDsp.Rate;
            for (int ch = 0; ch < channels; ch++)
                output[i * channels + ch] = input[a * channels + ch] + fraction * (input[b * channels + ch] - input[a * channels + ch]);
        }
        return output;
    }
}
