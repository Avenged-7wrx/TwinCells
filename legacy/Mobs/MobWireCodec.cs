using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace DeadCellsMultiplayerMod;

/// <summary>Wire encoder for mob sync protocol lines (in-process only).</summary>
internal static class MobWireCodec
{
    private const char EntrySep = ';';
    private const char EventSep = '\u00A7';

    private static readonly ThreadLocal<StringBuilder> MobLineBuilder = new(() => new StringBuilder(4096));

    // A binary batch has one version byte and a UInt16 count. Round the entire payload
    // to Base64 quartets once, including padding. Both line tags below include the LF.
    internal static int FramedStateBytes(bool binary, int rowBytes, int envelopeBytes) =>
        envelopeBytes + (binary
            ? "MOBSTATE2|\n".Length + (3 + rowBytes + 2) / 3 * 4
            : "MOBSTATE|\n".Length + rowBytes);

    public static string BuildMobStatesLine(IReadOnlyList<NetNode.MobStateSnapshot> states)
    {
        var sb = MobLineBuilder.Value!;
        sb.Clear();
        sb.Append("MOBSTATE|");
        AppendJoinedStates(sb, states);
        sb.Append('\n');
        return sb.ToString();
    }


    public static string BuildMobAttackLine(NetNode.MobAttack attack)
    {
        string encodedSkill;
        try
        {
            encodedSkill = System.Uri.EscapeDataString(attack.SkillId ?? string.Empty);
        }
        catch
        {
            encodedSkill = attack.SkillId ?? string.Empty;
        }

        var hasData = attack.Data.HasValue ? "1" : "0";
        var data = attack.Data.HasValue
            ? attack.Data.Value.ToString(CultureInfo.InvariantCulture)
            : "0";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"MOBATTACK|{attack.Index},{encodedSkill},{(attack.RequiresTargetInArea ? 1 : 0)},{hasData},{data},{attack.X},{attack.Y},{attack.TargetUserId},{attack.Dir},{attack.Generation}\n");
    }


    public static string BuildMobEventsLine(IReadOnlyList<NetNode.MobEventUpdate> updates)
    {
        var sb = MobLineBuilder.Value!;
        sb.Clear();
        sb.Append("MOBEVENT|");
        if (updates != null)
        {
            for (int i = 0; i < updates.Count; i++)
            {
                if (i > 0)
                    sb.Append(EntrySep);

                var u = updates[i];
                AppendInvariant(sb, u.Index);
                sb.Append(',');
                AppendInvariant(sb, u.X);
                sb.Append(',');
                AppendInvariant(sb, u.Y);
                sb.Append(',');
                AppendInvariant(sb, u.Dir);
                sb.Append(',');
                AppendInvariant(sb, u.Generation);
                if (!string.IsNullOrWhiteSpace(u.Type))
                {
                    sb.Append(',');
                    sb.Append(u.Type);
                }

                if (u.Events is NetNode.HitEvent hit)
                {
                    sb.Append(EventSep);
                    hit.AppendTo(sb);
                }
                else if (u.Events != null && u.Events.Count > 0)
                {
                    for (int j = 0; j < u.Events.Count; j++)
                    {
                        sb.Append(EventSep);
                        sb.Append(u.Events[j] ?? string.Empty);
                    }
                }
            }
        }
        sb.Append('\n');
        return sb.ToString();
    }

    public static string BuildMobDrawLine(int userId, int mobIndex, bool isOutOfGame, bool isOnScreen, int generation = 0)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"MOBDRAW|{userId}|{mobIndex}|{(isOutOfGame ? 1 : 0)}|{(isOnScreen ? 1 : 0)}|{generation}\n");
    }

    public static string BuildMobDrawLine(IReadOnlyList<NetNode.MobDraw> draws)
    {
        var sb = MobLineBuilder.Value!;
        sb.Clear();
        sb.Append("MOBDRAW|");
        if (draws != null)
        {
            for (int i = 0; i < draws.Count; i++)
            {
                if (i > 0)
                    sb.Append(EntrySep);

                var d = draws[i];
                AppendInvariant(sb, d.UserId);
                sb.Append('|');
                AppendInvariant(sb, d.MobIndex);
                sb.Append('|');
                sb.Append(d.IsOutOfGame ? '1' : '0');
                sb.Append('|');
                sb.Append(d.IsOnScreen ? '1' : '0');
                sb.Append('|');
                AppendInvariant(sb, d.Generation);
            }
        }
        sb.Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// MOBREG|&lt;generation&gt;|&lt;netId&gt;,&lt;escapedType&gt;,&lt;x&gt;,&lt;y&gt;;...
    /// Type is Uri-escaped so commas/pipes in signatures cannot break the table.
    /// </summary>
    public static string BuildMobRegistryLine(int generation, IReadOnlyList<NetNode.MobRegistryEntry> entries)
    {
        var sb = MobLineBuilder.Value!;
        sb.Clear();
        sb.Append("MOBREG|");
        AppendInvariant(sb, generation);
        sb.Append('|');
        if (entries != null)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (i > 0)
                    sb.Append(EntrySep);

                var e = entries[i];
                AppendInvariant(sb, e.NetId);
                sb.Append(',');
                string encodedType;
                try
                {
                    encodedType = Uri.EscapeDataString(e.Type ?? string.Empty);
                }
                catch
                {
                    encodedType = e.Type ?? string.Empty;
                }

                sb.Append(encodedType);
                sb.Append(',');
                AppendInvariant(sb, e.X);
                sb.Append(',');
                AppendInvariant(sb, e.Y);
                var spawn = e.Spawn;
                if (e.BossOwner != 0)
                {
                    sb.Append(',').Append(e.BossOwner.ToString(CultureInfo.InvariantCulture));
                    if (e.BossSlot != 0 || e.HurtParent != 0) AppendInvariant(sb.Append(','), e.BossSlot);
                    if (e.HurtParent != 0) sb.Append(',').Append(e.HurtParent.ToString("R", CultureInfo.InvariantCulture));
                    // This trailer belongs to the preceding row in the same reliable message.
                    // Protocol 109 readers without activation support skip its nonnumeric ID.
                    if (e.Activation is { } state)
                    {
                        AppendInvariant(sb.Append(";A,"), state.AttackTier);
                        AppendInvariant(sb.Append(','), state.LifeTier);
                        sb.Append(state.Visible ? ",1" : ",0");
                    }
                }
                else if (spawn.Known || spawn.Flags == 32)
                {
                    AppendInvariant(sb.Append(','), spawn.Room);
                    AppendInvariant(sb.Append(','), spawn.X);
                    AppendInvariant(sb.Append(','), spawn.Y);
                    AppendInvariant(sb.Append(','), spawn.Flags);
                    sb.Append(',').Append(Uri.EscapeDataString(spawn.Kind ?? string.Empty));
                    sb.Append(',').Append(Uri.EscapeDataString(spawn.Rune ?? string.Empty));
                }
            }
        }
        sb.Append('\n');
        return sb.ToString();
    }

    public static string BuildMobDieLine(NetNode.MobDie die)
    {
        var encodedType = string.IsNullOrWhiteSpace(die.Type)
            ? string.Empty
            : Convert.ToBase64String(Encoding.UTF8.GetBytes(die.Type));
        var reward = die.StoryReward is 'T' or 'W' or 'C' or 'V' ? "|" + die.StoryReward : "";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"MOBDIE|{die.UserId}|{die.MobIndex}|{die.X}|{die.Y}|{die.Generation}|{encodedType}{reward}\n");
    }

    private static void AppendJoinedStates(StringBuilder sb, IReadOnlyList<NetNode.MobStateSnapshot>? states)
    {
        if (states == null)
            return;

        for (int i = 0; i < states.Count; i++)
        {
            if (i > 0)
                sb.Append(EntrySep);

            var s = states[i];
            AppendInvariant(sb, s.Index);
            sb.Append(',');
            AppendInvariant(sb, s.X);
            sb.Append(',');
            AppendInvariant(sb, s.Y);
            sb.Append(',');
            AppendInvariant(sb, s.Dir);
            sb.Append(',');
            AppendInvariant(sb, s.Life);
            sb.Append(',');
            AppendInvariant(sb, s.MaxLife);
            sb.Append(',');
            AppendInvariant(sb, s.Generation);
            sb.Append(',');
            sb.Append(s.AnimPayload ?? string.Empty);
            sb.Append(',');
            sb.Append(s.Type ?? string.Empty);
            sb.Append(',');
            sb.Append(s.StatePayload ?? string.Empty);
            sb.Append(',');
            AppendInvariant(sb, s.Time);
            sb.Append(',');
            AppendInvariant(sb, s.Dx);
            sb.Append(',');
            AppendInvariant(sb, s.Dy);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendInvariant(StringBuilder sb, int value)
    {
        Span<char> buffer = stackalloc char[16];
        if (value.TryFormat(buffer, out var written, provider: CultureInfo.InvariantCulture))
        {
            sb.Append(buffer[..written]);
            return;
        }

        sb.Append(value.ToString(CultureInfo.InvariantCulture));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendInvariant(StringBuilder sb, double value)
    {
        Span<char> buffer = stackalloc char[32];
        if (value.TryFormat(buffer, out var written, provider: CultureInfo.InvariantCulture))
        {
            sb.Append(buffer[..written]);
            return;
        }

        sb.Append(value.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>Protocol 113 binary states. Only raw archive reads accept versions 1–3.</summary>
internal static class MobWireBinary
{
    public const byte WireVersion = 4;
    public static bool UseBinaryWire { get; } = true;

    internal const int EnvelopeBytes = 9 + 16 + 1; // MOBEPOCH| + hex index + |
    internal const int RowOverhead = 41 + 3 * sizeof(ushort);
    private const int Framing = EnvelopeBytes + 11; // MOBSTATE2| + LF
    private const int MaxMobStateBase64Chars = (8192 - Framing) / 4 * 4;
    internal static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static int RawLimit(int count) => ((count == 1 ? 8192 : 4096) - Framing) / 4 * 3;

    // Zero maximum HP is reserved for host ghost despawns and the retired guest
    // affect report. The epoch gate validates direction before applying any row.
    internal static bool IsGuestAffect(in NetNode.MobStateSnapshot row) =>
        row.MaxLife == 0 && !string.IsNullOrEmpty(row.StatePayload);

    private static bool ValidShape(in NetNode.MobStateSnapshot row)
    {
        if (row.Index <= 0 || row.Generation <= 0 || row.Dir is < -1 or > 1 ||
            row.Life < 0 || row.Life > row.MaxLife)
            return false;
        if (row.MaxLife > 0) return true;
        if (row.Dir != 0 || row.Time != 0 || row.Dx != 0 || row.Dy != 0 ||
            !string.IsNullOrEmpty(row.AnimPayload))
            return false;
        if (!IsGuestAffect(row)) return true;
        if (row.X != 0 || row.Y != 0 || !string.IsNullOrEmpty(row.Type))
            return false;
        if (row.StatePayload == "~") return true;
        var ids = row.StatePayload.AsSpan();
        int last = -1;
        foreach (var range in ids.Split('.'))
        {
            var id = ids[range];
            if (id.IsEmpty || (id.Length > 1 && id[0] == '0') ||
                !int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value <= last)
                return false;
            last = value;
        }
        return true;
    }

    private static bool FitsVelocity(double value) => value * 1024 is >= int.MinValue and <= int.MaxValue;

    internal static int EncodeVelocity(double value)
    {
        int scaled = checked((int)Math.Round(value * 1024, MidpointRounding.ToEven));
        // Preserve the control branch of ToPredictionPixelsPerFrame on both signs.
        if (scaled == 1536 && value > 1.5) return 1537;
        if (scaled == -1536 && value < -1.5) return -1537;
        return scaled;
    }

    // Keep the unique raw entry point used by pre-JIT and binary callers. Those callers
    // own an exact array. The sender needs only the finished immutable protocol line.
    public static bool TryBuildMobStatesBinary(IReadOnlyList<NetNode.MobStateSnapshot> states, out byte[]? bytes) =>
        TryEncodeStates(states, false, out bytes, out _);

    internal static bool TryBuildMobStatesLine(IReadOnlyList<NetNode.MobStateSnapshot> states, out string? line) =>
        TryEncodeStates(states, true, out _, out line);

    private static bool TryEncodeStates(IReadOnlyList<NetNode.MobStateSnapshot> states, bool framed,
        out byte[]? bytes, out string? line)
    {
        bytes = null;
        line = null;
        if (states == null || states.Count is < 1 or > 8192) return false;

        byte[]? rented = null;
        try
        {
            int count = states.Count, limit = RawLimit(count);
            int length = 3 + count * RowOverhead;
            if (length > limit) return false;
            for (int i = 0; i < count; i++)
            {
                var s = states[i];
                if (!ValidShape(s) || !NetNode.IsWireCoord(s.X) || !NetNode.IsWireCoord(s.Y) ||
                    !(s.Time is >= 0 and <= 1e7) || !FitsVelocity(s.Dx) || !FitsVelocity(s.Dy))
                    return false;
                length = checked(length + SegmentSize(s.AnimPayload) + SegmentSize(s.Type) + SegmentSize(s.StatePayload));
                if (length > limit) return false;
            }

            var raw = framed ? rented = ArrayPool<byte>.Shared.Rent(length) : new byte[length];
            var dest = raw.AsSpan(0, length);
            dest[0] = WireVersion;
            BinaryPrimitives.WriteUInt16LittleEndian(dest[1..], (ushort)count);
            dest = dest[3..];
            for (int i = 0; i < count; i++)
            {
                var s = states[i];
                BinaryPrimitives.WriteInt32LittleEndian(dest, s.Index);
                BinaryPrimitives.WriteInt32LittleEndian(dest[4..], s.Generation);
                BinaryPrimitives.WriteInt32LittleEndian(dest[8..], checked((int)Math.Round(s.X * 16, MidpointRounding.ToEven)));
                BinaryPrimitives.WriteInt32LittleEndian(dest[12..], checked((int)Math.Round(s.Y * 16, MidpointRounding.ToEven)));
                dest[16] = s.Dir == -1 ? byte.MaxValue : checked((byte)s.Dir);
                BinaryPrimitives.WriteInt32LittleEndian(dest[17..], s.Life);
                BinaryPrimitives.WriteInt32LittleEndian(dest[21..], s.MaxLife);
                ulong time = s.Time == 0 ? 0 : checked((ulong)Math.Max(1, Math.Round(s.Time * 1024, MidpointRounding.ToEven)));
                BinaryPrimitives.WriteUInt64LittleEndian(dest[25..], time);
                BinaryPrimitives.WriteInt32LittleEndian(dest[33..], EncodeVelocity(s.Dx));
                BinaryPrimitives.WriteInt32LittleEndian(dest[37..], EncodeVelocity(s.Dy));
                dest = dest[41..];
                WriteUtf8(ref dest, s.AnimPayload);
                WriteUtf8(ref dest, s.Type);
                WriteUtf8(ref dest, s.StatePayload);
            }
            if (!dest.IsEmpty) return false; // Never include unused pool contents if a caller changed the batch.

            if (framed)
            {
                const string tag = "MOBSTATE2|";
                int chars = checked(tag.Length + (length + 2) / 3 * 4 + 1);
                line = string.Create(chars, raw.AsSpan(0, length), static (output, data) =>
                {
                    tag.CopyTo(output);
                    var payload = output[tag.Length..^1];
                    if (!Convert.TryToBase64Chars(data, payload, out var written) || written != payload.Length)
                        throw new InvalidOperationException("Incorrect MOBSTATE2 length.");
                    output[^1] = '\n';
                });
            }
            else bytes = raw;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static int SegmentSize(string? value) => checked((ushort)StrictUtf8.GetByteCount(value.AsSpan()));

    private static void WriteUtf8(ref Span<byte> dest, string? value)
    {
        var length = StrictUtf8.GetBytes(value.AsSpan(), dest[2..]);
        BinaryPrimitives.WriteUInt16LittleEndian(dest, checked((ushort)length));
        dest = dest[(2 + length)..];
    }

    public static bool TryParseMobStatesBase64(string base64Payload, List<NetNode.MobStateSnapshot> destination)
    {
        destination.Clear();
        if (string.IsNullOrEmpty(base64Payload) || base64Payload.Length > MaxMobStateBase64Chars)
            return false;
        var text = base64Payload.AsSpan();
        if (!IsCanonicalBase64(text)) return false;

        var raw = ArrayPool<byte>.Shared.Rent(text.Length / 4 * 3);
        try
        {
            return Convert.TryFromBase64Chars(text, raw, out var length) && length >= 3 && raw[0] == WireVersion &&
                TryParseMobStatesBinary(raw.AsSpan(0, length), destination);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw);
        }
    }

    // Convert accepts inline whitespace and arbitrary unused bits in a final
    // padded quartet. Neither is canonical. It still checks the alphabet.
    internal static bool IsCanonicalBase64(ReadOnlySpan<char> text) =>
        !text.IsEmpty && (text.Length & 3) == 0 && !text.ContainsAny(" \t\r\n") &&
        (text[^1] != '=' || (text[^2] == '='
            ? "AQgw".Contains(text[^3])
            : "AEIMQUYcgkosw048".Contains(text[^2])));

    public static bool TryParseMobStatesBinary(ReadOnlySpan<byte> raw, List<NetNode.MobStateSnapshot> destination)
    {
        destination.Clear();
        if (raw.Length < 3) return false;
        try
        {
            if (raw[0] == WireVersion ? ReadStates(raw, destination) : ReadArchive(raw, destination))
                return true;
        }
        catch (DecoderFallbackException) { }
        destination.Clear(); // No visible prefix on a malformed later row or trailing data.
        return false;
    }

    private static bool ReadStates(ReadOnlySpan<byte> raw, List<NetNode.MobStateSnapshot> destination)
    {
        int count = BinaryPrimitives.ReadUInt16LittleEndian(raw[1..]);
        if (count is < 1 or > 8192 || raw.Length > RawLimit(count) || raw.Length < 3 + count * RowOverhead)
            return false;
        int offset = 3;
        for (int i = 0; i < count; i++)
        {
            var row = raw[offset..];
            if (row.Length < RowOverhead) return false;
            int index = BinaryPrimitives.ReadInt32LittleEndian(row);
            int generation = BinaryPrimitives.ReadInt32LittleEndian(row[4..]);
            int x = BinaryPrimitives.ReadInt32LittleEndian(row[8..]);
            int y = BinaryPrimitives.ReadInt32LittleEndian(row[12..]);
            int dir = row[16] == byte.MaxValue ? -1 : row[16];
            int life = BinaryPrimitives.ReadInt32LittleEndian(row[17..]);
            int maxLife = BinaryPrimitives.ReadInt32LittleEndian(row[21..]);
            ulong time = BinaryPrimitives.ReadUInt64LittleEndian(row[25..]);
            int dx = BinaryPrimitives.ReadInt32LittleEndian(row[33..]);
            int dy = BinaryPrimitives.ReadInt32LittleEndian(row[37..]);
            offset += 41;
            if (x is < -160000000 or > 160000000 || y is < -160000000 or > 160000000 ||
                time > 10240000000UL ||
                !TryReadUtf8Segment(raw, ref offset, out var anim) ||
                !TryReadUtf8Segment(raw, ref offset, out var type) ||
                !TryReadUtf8Segment(raw, ref offset, out var state))
                return false;
            var parsed = new NetNode.MobStateSnapshot(index, x / 16d, y / 16d, dir, life, maxLife,
                anim, type, state, generation, time / 1024d, dx / 1024d, dy / 1024d);
            if (!ValidShape(parsed)) return false;
            destination.Add(parsed);
        }
        return offset == raw.Length;
    }

    private static bool ReadArchive(ReadOnlySpan<byte> raw, List<NetNode.MobStateSnapshot> destination)
    {
        var ver = raw[0];
        if (ver is < 1 or > 3) return false;

        var count = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(1, 2));
        var offset = 3;
        for (int i = 0; i < count; i++)
        {
            var fixedBytes = ver >= 3 ? 60 : ver >= 2 ? 36 : 32;
            if (offset + fixedBytes > raw.Length)
                return false;

            var index = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(offset, 4));
            offset += 4;
            var generation = 0;
            if (ver >= 2)
            {
                generation = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(offset, 4));
                offset += 4;
            }
            var x = BitConverter.ToDouble(raw.Slice(offset, 8));
            offset += 8;
            var y = BitConverter.ToDouble(raw.Slice(offset, 8));
            offset += 8;
            var dir = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(offset, 4));
            offset += 4;
            var life = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(offset, 4));
            offset += 4;
            var maxLife = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(offset, 4));
            offset += 4;

            double time = 0.0, dx = 0.0, dy = 0.0;
            if (ver >= 3)
            {
                time = BitConverter.ToDouble(raw.Slice(offset, 8));
                offset += 8;
                dx = BitConverter.ToDouble(raw.Slice(offset, 8));
                offset += 8;
                dy = BitConverter.ToDouble(raw.Slice(offset, 8));
                offset += 8;
            }

            if (!NetNode.IsWireCoord(x) || !NetNode.IsWireCoord(y) || !NetNode.IsWireCoord(time) ||
                !NetNode.IsWireCoord(dx) || !NetNode.IsWireCoord(dy))
            {
                destination.Clear();
                return false;
            }

            if (!TryReadUtf8Segment(raw, ref offset, out var anim) ||
                !TryReadUtf8Segment(raw, ref offset, out var type) ||
                !TryReadUtf8Segment(raw, ref offset, out var state))
                return false;

            destination.Add(new NetNode.MobStateSnapshot(index, x, y, dir, life, maxLife, anim, type, state, generation, time, dx, dy));
        }

        return destination.Count > 0;
    }

    private static bool TryReadUtf8Segment(ReadOnlySpan<byte> raw, ref int offset, out string text)
    {
        text = string.Empty;
        if (offset + 2 > raw.Length)
            return false;

        var len = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(offset, 2));
        offset += 2;
        if (offset + len > raw.Length)
            return false;

        text = len == 0 ? string.Empty : StrictUtf8.GetString(raw.Slice(offset, len));
        offset += len;
        return true;
    }
}
