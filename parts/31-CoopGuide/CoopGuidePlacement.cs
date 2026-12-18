// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using dc.en;
using dc.hl.types;
using dc.level;
using dc.pr;
using Hashlink;
using ModCore.Utilities;

namespace TwinCells.CoopGuide;

internal static class CoopGuidePlacement
{
    internal static bool TryFind(Level level, Room room, int bodyX, int bodyY,
        out int x, out int y, out string anchor)
    {
        var map = level.map;
        Func<int, int, int, int, bool> isClear = (left, top, width, height) =>
            map.checkCollRect(left, top, width, height, false);
        var blockers = ReadBlockers(level, room);
        (int X, int Y)? close = null;
        (int X, int Y)? cliff = null;
        bool firstVariant = room.rTemplate?.ToString() == "PrisonTube1";
        if (firstVariant)
        {
            close = MarkerCell(room, "Npc", "close");
            cliff = MarkerCell(room, "Npc", "cliff");
        }

        int groundY = 0;
        bool Accept(int x, int fromY)
        {
            if (x < 1 || x >= map.wid - 1 || fromY < 2 || fromY >= map.hei - 1)
                return false;

            int floor = map.getGroundY(x, fromY - 2);
            if (floor < 2 || floor >= map.hei - 1 || Math.Abs(floor - fromY) > 2 ||
                !CoopGuidePart.Same(map.getRoomAt(x, floor), room) ||
                map.getGroundY(x, floor - 2) != floor ||
                !CoopGuideRules.HasClearFootprint(x, floor, map.wid, isClear))
                return false;

            // Keep Knight, spawn and interaction cells clear. A larger margin is used
            // for exit/portal/door prompts and level traps. This is a spawn-time check.
            if (Near(x, floor, bodyX, bodyY, 1) ||
                (close is { } nearKnight && Near(x, floor, nearKnight.X, nearKnight.Y, 2)) ||
                (cliff is { } farKnight && Near(x, floor, farKnight.X, farKnight.Y, 2)))
                return false;
            foreach (var blocker in blockers)
                if (Near(x, floor, blocker.X, blocker.Y, blocker.Distance))
                    return false;

            groundY = floor;
            return true;
        }

        if (close is { } preferred && CoopGuideRules.TryFindPlacement(preferred.X, preferred.Y, Accept, out x, out _))
        {
            y = groundY;
            anchor = "close";
            return true;
        }

        var main = MarkerCell(room, "UsableBody", "main");
        if (main is { } body && CoopGuideRules.TryFindPlacement(body.X, body.Y, Accept, out x, out _))
        {
            y = groundY;
            anchor = "main";
            return true;
        }

        anchor = "intro-body";
        if (!CoopGuideRules.TryFindPlacement(bodyX, bodyY, Accept, out x, out _))
        {
            y = 0;
            return false;
        }

        y = groundY;
        return true;
    }

    private static (int X, int Y)? MarkerCell(Room room, string kind, string id)
    {
        // Room.getMarker returns room-relative coordinates. Convert as Npc.autoPlace does.
        bool required = false;
        var marker = room.getMarker(kind.AsHaxeString(), id.AsHaxeString(), ref required);
        return marker != null ? (room.x + marker.cx, room.y + marker.cy) : null;
    }

    private static bool Near(int x, int y, int otherX, int otherY, int distance) =>
        Math.Abs(x - otherX) <= distance && Math.Abs(y - otherY) <= 2;

    private static List<(int X, int Y, int Distance)> ReadBlockers(Level level, Room room)
    {
        var blockers = new List<(int, int, int)>();
        var entities = level.entities;
        var map = level.map;
        int count = entities.length;
        for (int i = 0; i < count; i++)
        {
            if (entities.getDyn(i) is not dc.Entity actor || actor is not (Interactive or LevelTrap) ||
                actor.destroyed || !CoopGuidePart.Same(map.getRoomAt(actor.cx, actor.cy), room))
                continue;

            int distance = actor is LevelTrap or dc.en.inter.Exit or dc.en.inter.Portal or
                dc.en.inter.Door or dc.en.inter.ZDoor or dc.en.inter.EntranceTeleporter ? 3 : 1;
            blockers.Add((actor.cx, actor.cy, distance));
        }
        return blockers;
    }

    internal static bool Contains(ArrayObj entities, CoopGuide guide)
    {
        var pointer = guide.HashlinkPointer;
        if (pointer == IntPtr.Zero)
            throw new InvalidOperationException("guide has no native pointer");

        int count = entities.length;
        for (int i = 0; i < count; i++)
            if (entities.getDyn(i) is IHashlinkPointer actor && actor.HashlinkPointer == pointer)
                return true;
        return false;
    }
}
