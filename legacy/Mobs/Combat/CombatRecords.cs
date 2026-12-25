using System;
using System.Globalization;
using System.Text;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

// Legacy marks a row that is not a 113 combat record. Only offline replays still build those.
internal enum HitOutcome : byte { Legacy, Hit, None, Gone }

// What one guest strike did. The host repeats it from these scalars alone. The ring, held input, the wire and the
// replay share this shape. The bits of Tags are listed in docs/protocol-113.md, B56.
internal readonly record struct StrikeTerms(int Dmg, uint Tags, byte Kind, short Breach, sbyte Side, string? Source = null)
{
    // The push of B57, and the times of B58 in ms.
    internal short Kx { get; init; }
    internal short Ky { get; init; }
    internal ushort Stun { get; init; }
    internal ushort Freeze { get; init; }
    internal ushort Root { get; init; }
    internal ushort Stone { get; init; }

    internal bool HasControl => (Stun | Freeze | Root | Stone) != 0;
    internal bool HasEffect => HasControl || (Kx | Ky) != 0;
    // In the order of CombatRecord.Controls.
    internal ushort Control(int index) => index switch { 0 => Stun, 1 => Freeze, 2 => Root, _ => Stone };
    internal bool Has(int bit) => (Tags & 1u << bit) != 0;
}

// Ranges and spelling of the MOBEVENT records hit2 and hitres. The writer and both receive paths use this one copy.
internal static class CombatRecord
{
    internal const int MaxDamage = 100_000_000;
    internal const long MaxTime = 10_240_000_000;
    // A reliable line with its address and LF, one row, and the signature in it.
    internal const int LineBytes = 8192, EntryBytes = 512, TypeBytes = 256;
    // Bits with a meaning of their own. 2 and 31 belong to the push.
    internal const int Follows = 2, Carrier = 30, Unresisted = 31;

    // Native attack tags with the same number. Tag 2 is missing on purpose: it forces a critical, and the damage
    // already contains it.
    internal static ReadOnlySpan<byte> NativeTags => [3, 4, 5, 7, 8, 9, 12, 13, 14, 29];
    private const uint AllTags = 1u << 3 | 1u << 4 | 1u << 5 | 1u << 7 | 1u << 8 | 1u << 9 | 1u << 12 | 1u << 13 |
        1u << 14 | 1u << 29 | 1u << Carrier | 1u << Unresisted;
    // The bits that a throw uses besides its kind: 6, 10, 11 and 15 to 28.
    private const uint ThrowTags = 1u << 6 | 3u << 10 | 0x3FFFu << 15;

    // A throw (docs/protocol-113.md, B57). The item gives the enemy affect 104 or 105, and the enemy that it flies into, or
    // the wall, hits it with the value of that affect. The host's game does all of this, so it needs what the item has set.
    internal readonly record struct Throw(int Affect, double Value, double Seconds, bool First)
    {
        // Durations in the game are 0.5 and 0.66 s. A longer one of an item gets the next step.
        private static ReadOnlySpan<double> Steps => [.5, .66, 1, 2];

        internal uint Pack()
        {
            // Ten bits of value and four of a power of two. Up to 1023 it is exact, above that within 0.1%.
            int power = 0;
            double value = Math.Min(Value, 1023 << 15);
            while (value > 1023) { value /= 2; power++; }
            uint number = (uint)Math.Max(1, Math.Round(value, MidpointRounding.ToEven));
            uint step = 0;
            while (step < 3 && Seconds > Steps[(int)step] + .001) step++;
            return 1u << (Affect == Wall ? 0 : 1) | (First ? 1u << 6 : 0) | step << 10 | number << 15 | (uint)power << 25;
        }

        internal static Throw Read(uint tags) => (tags & 3) == 0 ? default :
            new((tags & 1) != 0 ? Wall : Crowd, (tags >> 15 & 1023) * (double)(1 << (int)(tags >> 25 & 15)),
                Steps[(int)(tags >> 10 & 3)], (tags & 1u << 6) != 0);
    }
    internal const int Wall = 104, Crowd = 105;
    // Affect 74 takes three quarters of the resistance away for the next bump (#834).
    internal const int Loose = 74;

    // The native affects of stun, freeze, root and petrify, in the order of hit2, and the longest time of one.
    internal static ReadOnlySpan<int> Controls => [8, 23, 15, 46];
    internal const int MaxControlMs = 10000;
    // What a keyframe installs on a replica lasts until another keyframe takes it away. Control has an end of its own in any case,
    // later than that of every strike, so no enemy can stay frozen because a line or a host is missing.
    internal const double ReplicaControlSeconds = 12;

    // Bit 2 needs a strike without damage. The bits of a throw need exactly one kind, and its value has one spelling.
    internal static bool ValidTags(uint tags, long damage) => (tags & 1u << Follows) != 0 ?
        damage == 0 && ValidTags(tags & ~(1u << Follows)) : ValidTags(tags);

    private static bool ValidTags(uint tags) => (tags & 3) switch
    {
        0 => (tags & ~AllTags) == 0,
        1 or 2 => (tags & ~(AllTags | ThrowTags | 3)) == 0 && (tags >> 15 & 1023) is var number and not 0 &&
            (number > 511 || (tags >> 25 & 15) == 0),
        _ => false
    };

    // The rounding of the B54 state clock.
    internal static ulong Time(double frame) => !double.IsFinite(frame) || frame <= 0 ? 0 :
        (ulong)Math.Clamp(Math.Round(frame * 1024, MidpointRounding.ToEven), 1, MaxTime);

    internal static bool ValidType(ReadOnlySpan<char> type, out int bytes)
    {
        bytes = 0;
        if (type.IsWhiteSpace() || type.Length > TypeBytes || type.IndexOfAny('\u00A7', ';') >= 0) return false;
        foreach (char c in type)
            if (char.IsControl(c)) return false;
        bytes = Encoding.UTF8.GetByteCount(type);
        return bytes <= TypeBytes;
    }

    // A decimal number exactly as the writer spells it: no plus, no leading zero, no minus zero.
    internal static bool Number(ReadOnlySpan<char> text, long min, long max, out long value)
    {
        value = 0;
        var digits = text.Length > 1 && text[0] == '-' ? text[1..] : text;
        if (digits.IsEmpty || digits.Length > 12 || digits.IndexOfAnyExceptInRange('0', '9') >= 0 ||
            digits[0] == '0' && text.Length != 1) return false;
        return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value) &&
            value >= min && value <= max;
    }

    // A place in the head of a combat row. NumberStyles.Float would also take blanks and a leading plus.
    internal static bool Coordinate(ReadOnlySpan<char> text, out double value) =>
        double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture, out value) && text[0] != '+' && NetNode.IsWireCoord(value);

    // The story hints of DescribeStorySource. A dash stands for none.
    internal static bool Source(ReadOnlySpan<char> text, out string? source)
    {
        source = null;
        if (text is "-") return true;
        if (text.Length is 0 or > 12) return false;
        if (text is not ("C" or "V" or "F") &&
            !(text[0] is 'T' or 'W' && Number(text[1..], int.MinValue, int.MaxValue, out _))) return false;
        source = text.ToString();
        return true;
    }
}
