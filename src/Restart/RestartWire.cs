// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Globalization;

namespace TwinCells.Restart;

internal enum RestartKind { Begin, Baseline, Fail, Seed, Graph, SeedRequest, GraphRequest, BaselineAck, WorldReady, WorldReadyAck, PauseRequest }
internal enum RestartDecode { Ordinary, Invalid, Valid }

// Payload holds the original graph JSON (byte-identical retries) or the bounded failure code.
internal readonly record struct RestartPacket(RestartKind Kind, long Generation, int RunSeed = 0,
    long SeedFloor = 0, long GraphFloor = 0, long Sequence = 0, double Rng = 0, string Payload = "");

internal static class RestartWire
{
    internal const string Level = "PrisonStart";
    internal const int MaxGraphChars = 1_000_000;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static string Begin(long g, int runSeed, long sf, long gf) =>
        string.Create(Invariant, $"RESTART|begin|{g}|{runSeed}|{sf}|{gf}");
    internal static string Baseline(long g, long sf, long gf) =>
        string.Create(Invariant, $"RESTART|baseline|{g}|{sf}|{gf}");
    internal static string BaselineAck(long g) => string.Create(Invariant, $"RESTART|ack|{g}");
    internal static string WorldReady(long g, int sequence) => string.Create(Invariant, $"RESTART|ready|{g}|{sequence}");
    internal static string WorldReadyAck(long g, long sequence) => string.Create(Invariant, $"RESTART|readyack|{g}|{sequence}");
    internal static string PauseRequest(long g, int sequence) => string.Create(Invariant, $"RESTART|pause|{g}|{sequence}");
    internal static string Fail(long g, string code) => string.Create(Invariant, $"RESTART|fail|{g}|{code}");
    internal static string Seed(long g, long seq, double rng) =>
        string.Create(Invariant, $"LSEED|{Level}|{seq}|{rng:R}|{g}");
    internal static string Graph(long g, long seq, string json) => string.Create(Invariant, $"LGRAPH|R|{g}|{seq}|{json}");
    internal static string Request(long g, bool seed) =>
        string.Create(Invariant, $"{(seed ? "LSEEDREQ" : "LGRAPHREQ")}|{Level}|{g}");

    // Call after a single DTO deserialization on ingress. Never parse JSON from a frame callback.
    internal static bool ValidGraph(RestartPacket packet, long sequence, string? levelId, int nodes, double? postRand) =>
        packet.Kind == RestartKind.Graph && sequence == packet.Sequence && levelId == Level &&
        nodes is > 0 and <= 4096 && postRand.HasValue && double.IsFinite(postRand.Value);

    internal static RestartDecode Decode(string line, out RestartPacket packet)
    {
        packet = default;
        if (line.StartsWith("LGRAPH|R", StringComparison.Ordinal))
        {
            if (!line.StartsWith("LGRAPH|R|", StringComparison.Ordinal) || line.Length > MaxGraphChars + 52)
                return RestartDecode.Invalid;
            var fields = line.AsSpan(9);
            if (!Number(Take(ref fields), out var generation) || generation == 0 ||
                !Number(Take(ref fields), out var sequence) || sequence == 0 ||
                fields.IsEmpty || fields.Length > MaxGraphChars || fields.IndexOfAny('\r', '\n') >= 0)
                return RestartDecode.Invalid;
            packet = new(RestartKind.Graph, generation, Sequence: sequence, Payload: fields.ToString());
            return RestartDecode.Valid;
        }

        if (line.StartsWith("RESTART|", StringComparison.Ordinal))
        {
            if (line.Length > 160) return RestartDecode.Invalid;
            var fields = line.AsSpan(8);
            var kind = Take(ref fields);
            if (kind.SequenceEqual("ack") && Number(fields, out var ackGeneration))
            {
                packet = new(RestartKind.BaselineAck, ackGeneration);
                return RestartDecode.Valid;
            }
            if (!Number(Take(ref fields), out var generation)) return RestartDecode.Invalid;
            if (kind.SequenceEqual("baseline") && Number(Take(ref fields), out var sf) && Number(fields, out var gf))
                packet = new(RestartKind.Baseline, generation, SeedFloor: sf, GraphFloor: gf);
            else if (kind.SequenceEqual("pause") && Number(fields, out var playing) && playing is > 0 and <= int.MaxValue)
                packet = new(RestartKind.PauseRequest, generation, Sequence: playing);
            else if ((kind.SequenceEqual("ready") || kind.SequenceEqual("readyack")) &&
                Number(fields, out var seq) && seq is > 0 and <= int.MaxValue)
                packet = new(kind.SequenceEqual("ready") ? RestartKind.WorldReady : RestartKind.WorldReadyAck, generation, Sequence: seq);
            else if (generation > 0 && kind.SequenceEqual("begin") &&
                int.TryParse(Take(ref fields), NumberStyles.AllowLeadingSign, Invariant, out var runSeed) &&
                Number(Take(ref fields), out sf) && Number(fields, out gf))
                packet = new(RestartKind.Begin, generation, runSeed, sf, gf);
            else if (generation > 0 && kind.SequenceEqual("fail") && ValidReason(fields))
                packet = new(RestartKind.Fail, generation, Payload: fields.ToString());
            else
                return RestartDecode.Invalid;
            return RestartDecode.Valid;
        }

        if (line.StartsWith("LSEED|", StringComparison.Ordinal))
        {
            var fields = line.AsSpan(6);
            var levelId = Take(ref fields);
            var sequenceField = Take(ref fields);
            // Ordinary LSEED has two or three body fields.
            if (fields.IndexOf('|') < 0) return RestartDecode.Ordinary;
            if (line.Length > 160 || !levelId.SequenceEqual(Level) || !Number(sequenceField, out var seq) || seq == 0 ||
                !double.TryParse(Take(ref fields), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint |
                    NumberStyles.AllowExponent, Invariant, out var rng) || !double.IsFinite(rng) ||
                !Number(fields, out var generation) || generation == 0) return RestartDecode.Invalid;
            packet = new(RestartKind.Seed, generation, Sequence: seq, Rng: rng);
            return RestartDecode.Valid;
        }

        bool seedRequest = line.StartsWith("LSEEDREQ|", StringComparison.Ordinal);
        if (seedRequest || line.StartsWith("LGRAPHREQ|", StringComparison.Ordinal))
        {
            var fields = line.AsSpan(seedRequest ? 9 : 10);
            if (fields.IndexOf('|') < 0) return RestartDecode.Ordinary;
            if (line.Length > 64 || !Take(ref fields).SequenceEqual(Level) ||
                !Number(fields, out var generation) || generation == 0) return RestartDecode.Invalid;
            packet = new(seedRequest ? RestartKind.SeedRequest : RestartKind.GraphRequest, generation);
            return RestartDecode.Valid;
        }
        return RestartDecode.Ordinary;
    }

    private static bool Number(ReadOnlySpan<char> field, out long value) =>
        long.TryParse(field, NumberStyles.None, Invariant, out value);

    // Consumes one required delimiter. A missing delimiter must never consume the last field.
    private static ReadOnlySpan<char> Take(ref ReadOnlySpan<char> fields)
    {
        int split = fields.IndexOf('|');
        if (split < 0) return default;
        var value = fields[..split];
        fields = fields[(split + 1)..];
        return value;
    }

    private static bool ValidReason(ReadOnlySpan<char> reason)
    {
        if (reason.Length is < 1 or > 48) return false;
        foreach (char c in reason)
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_')) return false;
        return true;
    }
}
