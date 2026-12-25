// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DeadCellsMultiplayerMod;

/// <summary>
/// Mob movement of protocol 113 (docs/protocol-113.md, B55). MOBANIM2 names one animation reliably, MOBMOVE2 carries
/// binary rows that point at the name. Both go from the host to a guest and decode whole or not at all.
/// </summary>
internal static class MobMoveBinary
{
    internal const string MoveTag = "MOBMOVE2|", AnimTag = "MOBANIM2|";
    internal const byte Explicit = 1, Loop = 2, Frame = 4; // row flags, the other five bits stay zero

    private const byte WireVersion = 1;
    private const int HeaderBytes = 11, RowBytes = 19, MaxRows = 8192;
    private const int MaxGroupBytes = 256, MaxAnimBytes = 400;
    private const int MaxPosition = 160_000_000;
    private const ulong MaxTicks = 10_240_000_000;

    /// <summary>The addressed line with its LF.</summary>
    internal static int FramedBytes(int rows, int frames) => MobWireBinary.EnvelopeBytes + MoveTag.Length + 1 +
        (HeaderBytes + rows * RowBytes + frames * sizeof(ushort) + 2) / 3 * 4;

    internal static bool FitsFrame(string inner, bool steam) =>
        MobWireBinary.EnvelopeBytes + inner.Length + (inner.EndsWith('\n') ? 0 : 1) <= Limit(steam);

    internal static int Limit(bool steam) => steam ? Mobs.MobsSynchronization.MobPacketLimits.SteamMoveDraw : 4096;

    /// <summary>What the rows of one packet leave room for. A single row always fits.</summary>
    internal struct Batch
    {
        private int _rows, _frames;
        private ulong _first, _last;

        /// <summary>False when the row belongs into the next packet: bytes, clock span, or timed beside untimed.</summary>
        internal bool TryAdd(in NetNode.MobMoveSnapshot row, int limit)
        {
            ulong ticks = Ticks(row.Time);
            int frames = _frames + ((row.AnimFlags & Frame) != 0 ? 1 : 0);
            ulong first = _rows == 0 ? ticks : Math.Min(_first, ticks), last = _rows == 0 ? ticks : Math.Max(_last, ticks);
            if (_rows != 0 && (_rows == MaxRows || FramedBytes(_rows + 1, frames) > limit || !SharesClock(first, last)))
                return false;
            (_rows, _frames, _first, _last) = (_rows + 1, frames, first, last);
            return true;
        }
    }

    private static bool SharesClock(ulong first, ulong last) => first == 0 ? last == 0 : last - first <= ushort.MaxValue;

    private static ulong Ticks(double time) =>
        time == 0 ? 0 : (ulong)Math.Max(1, Math.Round(time * 1024, MidpointRounding.ToEven));

    /// <summary>Can the row travel as motion? The caller sends the mob as a full reliable state otherwise.</summary>
    internal static bool Fits(in NetNode.MobMoveSnapshot row, int floor) =>
        row.Index >= floor && row.Index - (long)floor <= ushort.MaxValue && row.Generation > 0 && row.Dir is >= -1 and <= 1 &&
        NetNode.IsWireCoord(row.X) && NetNode.IsWireCoord(row.Y) && row.Time is >= 0 and <= 1e7 &&
        FitsVelocity(row.Dx) && FitsVelocity(row.Dy);

    private static bool FitsVelocity(double value) =>
        Math.Round(value * 1024, MidpointRounding.ToEven) is >= short.MinValue and <= short.MaxValue;

    internal static bool TryBuildMovesLine(IReadOnlyList<NetNode.MobMoveSnapshot> moves, int floor, out string? line)
    {
        line = null;
        if (floor <= 0 || moves == null || moves.Count is < 1 or > MaxRows) return false;
        int frames = 0, generation = moves[0].Generation;
        ulong first = ulong.MaxValue, last = 0;
        for (int i = 0; i < moves.Count; i++)
        {
            var row = moves[i];
            // An animation without a name must never turn into a silent plain row.
            if (row.Generation != generation || !Fits(row, floor) || (row.AnimSlot == 0) != string.IsNullOrEmpty(row.AnimPayload))
                return false;
            ulong ticks = Ticks(row.Time);
            first = Math.Min(first, ticks);
            last = Math.Max(last, ticks);
            if (row.AnimSlot != 0 && (row.AnimFlags & Frame) != 0) frames++;
        }
        if (!SharesClock(first, last) || FramedBytes(moves.Count, frames) > Limit(steam: false)) return false;

        int length = HeaderBytes + moves.Count * RowBytes + frames * sizeof(ushort);
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var raw = rented.AsSpan(0, length);
            raw[0] = WireVersion;
            BinaryPrimitives.WriteUInt16LittleEndian(raw[1..], (ushort)moves.Count);
            BinaryPrimitives.WriteUInt64LittleEndian(raw[3..], first);
            var dest = raw[HeaderBytes..];
            for (int i = 0; i < moves.Count; i++)
            {
                var row = moves[i];
                byte flags = row.AnimSlot == 0 ? (byte)0 : (byte)(row.AnimFlags | Explicit);
                BinaryPrimitives.WriteUInt16LittleEndian(dest, (ushort)(row.Index - floor));
                BinaryPrimitives.WriteInt32LittleEndian(dest[2..], (int)Math.Round(row.X * 16, MidpointRounding.ToEven));
                BinaryPrimitives.WriteInt32LittleEndian(dest[6..], (int)Math.Round(row.Y * 16, MidpointRounding.ToEven));
                dest[10] = (byte)(sbyte)row.Dir;
                BinaryPrimitives.WriteInt16LittleEndian(dest[11..], (short)MobWireBinary.EncodeVelocity(row.Dx));
                BinaryPrimitives.WriteInt16LittleEndian(dest[13..], (short)MobWireBinary.EncodeVelocity(row.Dy));
                BinaryPrimitives.WriteUInt16LittleEndian(dest[15..], (ushort)(Ticks(row.Time) - first));
                dest[17] = row.AnimSlot;
                dest[18] = flags;
                dest = dest[RowBytes..];
                if ((flags & Frame) == 0) continue;
                BinaryPrimitives.WriteUInt16LittleEndian(dest, row.AnimFrame);
                dest = dest[sizeof(ushort)..];
            }

            line = string.Create(MoveTag.Length + (length + 2) / 3 * 4 + 1, (ReadOnlySpan<byte>)raw, static (output, data) =>
            {
                MoveTag.CopyTo(output);
                if (!Convert.TryToBase64Chars(data, output[MoveTag.Length..^1], out _))
                    throw new InvalidOperationException("Incorrect MOBMOVE2 length.");
                output[^1] = '\n';
            });
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    /// <summary>Rows with the id offset in Index and no generation. Only <see cref="Bind"/> makes them addressable.</summary>
    internal static bool TryReadMoves(ReadOnlySpan<char> base64, List<NetNode.MobMoveSnapshot> rows)
    {
        rows.Clear();
        if (base64.Length > Limit(steam: false) || !MobWireBinary.IsCanonicalBase64(base64)) return false;
        var raw = ArrayPool<byte>.Shared.Rent(base64.Length / 4 * 3);
        try
        {
            if (Convert.TryFromBase64Chars(base64, raw, out int length) && ReadMoves(raw.AsSpan(0, length), rows)) return true;
        }
        finally { ArrayPool<byte>.Shared.Return(raw); }
        rows.Clear(); // no visible prefix of a line with a bad later row
        return false;
    }

    private static bool ReadMoves(ReadOnlySpan<byte> raw, List<NetNode.MobMoveSnapshot> rows)
    {
        if (raw.Length < HeaderBytes || raw[0] != WireVersion) return false;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(raw[1..]);
        ulong origin = BinaryPrimitives.ReadUInt64LittleEndian(raw[3..]);
        if (count is < 1 or > MaxRows || origin > MaxTicks || raw.Length < HeaderBytes + count * RowBytes) return false;
        raw = raw[HeaderBytes..];
        bool anchored = false;
        for (int i = 0; i < count; i++)
        {
            if (raw.Length < RowBytes) return false;
            int offset = BinaryPrimitives.ReadUInt16LittleEndian(raw);
            int x = BinaryPrimitives.ReadInt32LittleEndian(raw[2..]), y = BinaryPrimitives.ReadInt32LittleEndian(raw[6..]);
            int dir = (sbyte)raw[10];
            short dx = BinaryPrimitives.ReadInt16LittleEndian(raw[11..]), dy = BinaryPrimitives.ReadInt16LittleEndian(raw[13..]);
            ushort delta = BinaryPrimitives.ReadUInt16LittleEndian(raw[15..]), frame = 0;
            byte slot = raw[17], flags = raw[18];
            raw = raw[RowBytes..];
            if (flags > (Explicit | Loop | Frame) || ((flags & Explicit) == 0 ? (slot | flags) != 0 : slot == 0) ||
                dir is < -1 or > 1 || x is < -MaxPosition or > MaxPosition || y is < -MaxPosition or > MaxPosition ||
                origin + delta > MaxTicks || (origin == 0 && delta != 0))
                return false;
            if ((flags & Frame) != 0)
            {
                if (raw.Length < sizeof(ushort)) return false;
                frame = BinaryPrimitives.ReadUInt16LittleEndian(raw);
                raw = raw[sizeof(ushort)..];
            }
            anchored |= delta == 0;
            rows.Add(new NetNode.MobMoveSnapshot(offset, x / 16d, y / 16d, dir, string.Empty, 0,
                (origin + delta) / 1024d, dx / 1024d, dy / 1024d) { AnimSlot = slot, AnimFlags = flags, AnimFrame = frame });
        }
        return anchored && raw.IsEmpty;
    }

    /// <summary>Turns the offsets into ids of the live ticket. The caller read that ticket under the receive lock.</summary>
    internal static bool Bind(List<NetNode.MobMoveSnapshot> rows, int floor, int generation)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Index > int.MaxValue - floor) return false;
            rows[i] = row.Bind(floor + row.Index, generation);
        }
        return rows.Count > 0;
    }

    /// <summary>One immutable dictionary row. Payload is the same three-part text that a reliable state carries.</summary>
    internal sealed record Anim(byte Slot, bool Reverse, int Speed, string Group)
    {
        internal readonly string Payload = string.Create(CultureInfo.InvariantCulture,
            $"{Uri.EscapeDataString(Group)}~{(Reverse ? 1 : 0)}~{Speed / 1000.0:R}");
    }

    /// <summary>The definition line, or false for an animation the wire cannot name.</summary>
    internal static bool TryBuildAnimLine(string payload, byte slot, out string? line)
    {
        line = null;
        var parts = payload.Split('~');
        if (slot == 0 || parts.Length != 3 || parts[1] is not ("0" or "1") ||
            !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double speed))
            return false;
        speed = Math.Round(speed * 1000, MidpointRounding.ToEven);
        var group = Uri.UnescapeDataString(parts[0]);
        if (!(speed is >= 10 and <= 10000) || !ValidGroup(group)) return false;
        line = string.Create(CultureInfo.InvariantCulture,
            $"{AnimTag}{slot}|{parts[1]}|{(int)speed}|{Convert.ToBase64String(Encoding.UTF8.GetBytes(group))}\n");
        return true;
    }

    internal static bool TryReadAnim(ReadOnlySpan<char> payload, out Anim? anim)
    {
        anim = null;
        Span<Range> fields = stackalloc Range[5];
        if (payload.Length > MaxAnimBytes - MobWireBinary.EnvelopeBytes - AnimTag.Length - 1 || payload.Split(fields, '|') != 4)
            return false;
        var reverse = payload[fields[1]];
        var group64 = payload[fields[3]];
        if (reverse is not ("0" or "1") || !TryReadNumber(payload[fields[0]], 1, byte.MaxValue, out int slot) ||
            !TryReadNumber(payload[fields[2]], 10, 10000, out int speed) || !MobWireBinary.IsCanonicalBase64(group64))
            return false;
        Span<byte> bytes = stackalloc byte[MaxAnimBytes];
        if (!Convert.TryFromBase64Chars(group64, bytes, out int length)) return false;
        string group;
        try { group = MobWireBinary.StrictUtf8.GetString(bytes[..length]); }
        catch (DecoderFallbackException) { return false; }
        if (!ValidGroup(group)) return false;
        anim = new Anim((byte)slot, reverse is "1", speed, group);
        return true;
    }

    private static bool TryReadNumber(ReadOnlySpan<char> digits, int least, int most, out int value)
    {
        value = 0;
        return !digits.IsEmpty && digits[0] is >= '1' and <= '9' &&
            int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= least && value <= most;
    }

    private static bool ValidGroup(string group)
    {
        foreach (char c in group)
            if (char.IsControl(c)) return false;
        try { return MobWireBinary.StrictUtf8.GetByteCount(group) is >= 1 and <= MaxGroupBytes; }
        catch (EncoderFallbackException) { return false; }
    }
}
