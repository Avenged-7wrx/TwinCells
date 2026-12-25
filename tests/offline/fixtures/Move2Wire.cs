using System;
using System.Collections.Generic;
using System.Linq;
using DeadCellsMultiplayerMod;

// MOBMOVE2 for managed replays. Lines come from the shipped encoder. A guest without the epoch gate gets the same two
// steps the gate does: decode, then bind to a ticket. Compile with -AsPartsFixture.
public static class Move2Wire
{
    public const string Named = "?"; // Any payload. The encoder only checks that a named row has one.

    public static NetNode.MobMoveSnapshot Row(int id, double x = 1, double y = 2, int dir = 1, double time = 1, double dx = 0,
        double dy = 0, int slot = 0, int flags = 0, int frame = 0, int generation = 7) =>
        new(id, x, y, dir, slot == 0 ? "" : Named, generation, time, dx, dy)
            { AnimSlot = (byte)slot, AnimFlags = (byte)flags, AnimFrame = (ushort)frame };

    public static string Line(int floor, params NetNode.MobMoveSnapshot[] rows) =>
        MobMoveBinary.TryBuildMovesLine(rows, floor, out var line) ? line!.TrimEnd() : throw new Exception("MOBMOVE2 encoder refused the rows");

    public static string Anim(int slot, string payload) =>
        MobMoveBinary.TryBuildAnimLine(payload, (byte)slot, out var line) ? line!.TrimEnd() : throw new Exception("MOBANIM2 encoder refused " + payload);

    /// <summary>Rows of a line as the guest sees them on a ticket with this floor and generation, or none.</summary>
    public static List<NetNode.MobMoveSnapshot> Read(string line, int floor = 1, int generation = 7)
    {
        var rows = new List<NetNode.MobMoveSnapshot>();
        if (!line.StartsWith(MobMoveBinary.MoveTag) ||
            !MobMoveBinary.TryReadMoves(line.AsSpan(MobMoveBinary.MoveTag.Length).TrimEnd('\n'), rows) ||
            !MobMoveBinary.Bind(rows, floor, generation)) rows.Clear();
        return rows;
    }

    /// <summary>True when the line was one of the two and has been handed to the guest.</summary>
    public static bool Deliver(NetNode guest, string line, int floor, int generation, ulong wire = 7)
    {
        line = line.TrimEnd('\n');
        var decoded = new NetNode.DecodedMobTraffic { Wire = wire };
        if (line.StartsWith(MobMoveBinary.MoveTag))
        {
            decoded.Moves = Read(line, floor, generation);
            if (decoded.Moves.Count == 0) throw new Exception("bad MOBMOVE2 " + line);
        }
        else if (!line.StartsWith(MobMoveBinary.AnimTag)) return false;
        else if (!MobMoveBinary.TryReadAnim(line.AsSpan(MobMoveBinary.AnimTag.Length), out decoded.Anim)) throw new Exception("bad MOBANIM2 " + line);
        guest.ApplyMobTraffic(line, 1, false, out _, decoded);
        return true;
    }

    // Harmony prefix for NetNode.TryHandleMobTrafficLineCore on peers without part 19.
    public static int Floor = 1, Generation = 7;
    public static bool Gate(NetNode __instance, string line, ref bool __result) =>
        __instance.IsHost || !(__result = Deliver(__instance, line, Floor, Generation));
    public static void OpenGate(int floor, int generation)
    {
        (Floor, Generation) = (floor, generation);
        NetNode.WireMobFloor = static (_, _) => Floor;
        var hooks = new HarmonyLib.Harmony("TwinCells.Offline.Move2Gate");
        if (hooks.GetPatchedMethods().Any()) return;
        hooks.Patch(HarmonyLib.AccessTools.Method(typeof(NetNode), "TryHandleMobTrafficLineCore"),
            prefix: new HarmonyLib.HarmonyMethod(typeof(Move2Wire), nameof(Gate)));
    }
}
