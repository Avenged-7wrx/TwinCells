using System;
using System.Collections.Generic;
using System.Threading;
using dc.hl.types;
using dc.level;
using ModCore.Utilities;
using Rand = dc.libs.Rand;
using Door = Hashlink.Virtuals.virtual_contentClue_dest_doorId_id_;

namespace DeadCellsMultiplayerMod
{
    internal partial class GameDataSync
    {
        internal static class GraphImport
        {
            internal const string Rejected = "host graph rejected: ";

            internal static bool MustExit(string level, string reason) =>
                reason.StartsWith(Rejected, StringComparison.Ordinal) || !HasPendingRemoteLevelGraph(level);

            // This boundary includes the part-19 postfix. The original root still points at
            // target, so restore its collections before returning it to the native generator.
            internal static bool TryApply(LevelStruct target, LevelGraphSync sync, Rand? rng,
                out RoomNode? root, out string reason)
            {
                root = null;
                reason = string.Empty;
                try
                {
                    var nodes = target.nodes;
                    var all = target.all;
                    int counter = target.zLinkId;
                    bool committed = false;
                    try
                    {
                        if (!ApplyLevelGraph(target, sync, out root, out reason) || root == null)
                            return false;
                        if (rng != null && sync.PostGraphRandSeed is double postRand)
                        {
                            double previous = rng.seed;
                            try
                            {
                                rng.seed = postRand;
                                if (rng.seed != postRand)
                                    throw new InvalidOperationException("post-graph RNG readback differs");
                            }
                            catch { rng.seed = previous; throw; }
                        }
                        committed = true;
                        return true;
                    }
                    finally
                    {
                        if (!committed)
                        {
                            root = null;
                            target.nodes = nodes;
                            target.all = all;
                            target.zLinkId = counter;
                        }
                    }
                }
                catch (Exception ex)
                {
                    root = null;
                    reason = Rejected + Short(ex.Message);
                    return false;
                }
            }

            internal static bool TryRestoreDoors(LevelStruct target, LevelGraphSync sync,
                RoomNode? root, out string reason)
            {
                var changes = new List<(RoomNode Room, ArrayObj? Original, ArrayObj Doors, LevelGraphNodeSync Source)>();
                LevelGraphNodeSync? source = null;
                LevelGraphZLinkSync? edge = null;
                RoomNode? room = null;
                int directions = 0;
                reason = string.Empty;
                try
                {
                    var rooms = new Dictionary<string, RoomNode>(sync.Nodes.Count, StringComparer.Ordinal);
                    var all = target.all;
                    var index = target.nodes;
                    if (all.length != sync.Nodes.Count || target.zLinkId != sync.ZLinkId || sync.ZLinkId < 0)
                        throw new InvalidOperationException("room count or Z-link counter differs");
                    for (int i = 0; i < sync.Nodes.Count; i++)
                    {
                        source = sync.Nodes[i];
                        room = all.getDyn(i) as RoomNode;
                        var uid = room?.uid;
                        if (room == null || string.IsNullOrWhiteSpace(source?.Uid) ||
                            uid?.ToString() != source.Uid || !rooms.TryAdd(source.Uid, room) ||
                            !SameRoom(index.get(uid) as RoomNode, room))
                            throw new InvalidOperationException("missing, duplicate or out-of-order room");
                    }
                    if (root == null || (sync.RootUid != null && !SameRoom(root, rooms[sync.RootUid])))
                        throw new InvalidOperationException("root differs");

                    // A host ID names exactly two opposite directions. Independent doors may
                    // share their destination UID; their IDs and per-end markers distinguish them.
                    var pairs = new Dictionary<int, (LevelGraphNodeSync From, LevelGraphZLinkSync Edge)>();
                    var closed = new HashSet<int>();
                    foreach (var src in sync.Nodes)
                    {
                        source = src;
                        room = rooms[src.Uid];
                        edge = null;
                        if (!SameRoom(room.parent, Resolve(src.ParentUid, rooms)) || room.isZRoot != src.IsZRoot ||
                            !SameRoom(room.subTeleportTo, Resolve(src.SubTeleportUid, rooms)) ||
                            !SameChildren(room.children, src.ChildrenUids, rooms) ||
                            !SameChildren(room.zChildren, src.ZChildrenUids, rooms))
                            throw new InvalidOperationException("parent, children, Z-root or sub-teleport differs");
                        if (src.ZLinks == null) continue;
                        foreach (var link in src.ZLinks)
                        {
                            edge = link;
                            if (link == null || string.IsNullOrWhiteSpace(link.DestUid) || !rooms.ContainsKey(link.DestUid) ||
                                link.DestUid == src.Uid || link.Id < 0 || link.Id >= sync.ZLinkId ||
                                (link.ContentClue is int clue && !Enum.IsDefined(typeof(ZDoorContentClue.Indexes), clue)))
                                throw new InvalidOperationException("invalid host door");
                            if (!pairs.TryAdd(link.Id, (src, link)))
                            {
                                var first = pairs[link.Id];
                                if (first.From.Uid != link.DestUid || first.Edge.DestUid != src.Uid || !closed.Add(link.Id))
                                    throw new InvalidOperationException("conflicting host door ID");
                            }
                            directions++;
                        }
                    }
                    if (pairs.Count != closed.Count)
                    {
                        foreach (var pair in pairs)
                            if (!closed.Contains(pair.Key))
                            {
                                source = pair.Value.From;
                                room = rooms[source.Uid];
                                edge = pair.Value.Edge;
                                throw new InvalidOperationException("missing reciprocal host door");
                            }
                    }

                    // Only replace arrays that differ. Build every changed array off the graph
                    // in host order, including both ends' independently nullable metadata.
                    foreach (var src in sync.Nodes)
                    {
                        source = src;
                        room = rooms[src.Uid];
                        edge = null;
                        var original = room.zLinks;
                        if (DoorsMatch(original, src, rooms, out edge)) continue;
                        var doors = (ArrayObj)ArrayUtils.CreateDyn().array;
                        if (src.ZLinks != null)
                            foreach (var link in src.ZLinks)
                            {
                                edge = link;
                                doors.pushDyn(new Door
                                {
                                    dest = rooms[link.DestUid],
                                    id = link.Id,
                                    doorId = link.DoorId?.AsHaxeString(),
                                    contentClue = link.ContentClue is int clue
                                        ? CreateZDoorContentClueFromIndex(clue) ?? throw new InvalidOperationException("unavailable content clue")
                                        : null
                                });
                            }
                        changes.Add((room, original, doors, src));
                    }

                    int attempted = 0;
                    try
                    {
                        foreach (var change in changes)
                        {
                            room = change.Room;
                            source = change.Source;
                            edge = source.ZLinks?.Count > 0 ? source.ZLinks[0] : null;
                            attempted++;
                            room.zLinks = change.Doors;
                            if (!DoorsMatch(room.zLinks, source, rooms, out edge))
                                throw new InvalidOperationException("door readback differs");
                        }
                    }
                    catch
                    {
                        // Include a setter that wrote before throwing. The enclosing transaction
                        // also discards the entire candidate graph if a proxy refuses rollback.
                        for (int i = attempted - 1; i >= 0; --i)
                            changes[i].Room.zLinks = changes[i].Original;
                        throw;
                    }
                }
                catch (Exception ex)
                {
                    reason = $"{Rejected}{Short(ex.Message)}; source={Short(source?.Uid)} dest={Short(edge?.DestUid)} " +
                        $"id={edge?.Id} actual={DescribeDoors(room)} directions={directions} changedRooms={changes.Count}";
                    LogDoors(sync, reason);
                    return false;
                }
                LogDoors(sync, $"{(changes.Count == 0 ? "already equal" : "repaired")} directions={directions} changedRooms={changes.Count}");
                return true;
            }

            private static bool DoorsMatch(ArrayObj? actual, LevelGraphNodeSync src,
                Dictionary<string, RoomNode> rooms, out LevelGraphZLinkSync? edge)
            {
                edge = null;
                try
                {
                    int count = src.ZLinks?.Count ?? 0;
                    if (actual == null || actual.length != count) return false;
                    for (int i = 0; i < count; i++)
                    {
                        edge = src.ZLinks![i];
                        if (actual.getDyn(i) is not Door door || !SameRoom(door.dest, rooms[edge.DestUid]) ||
                            door.id != edge.Id || door.doorId?.ToString() != edge.DoorId ||
                            door.contentClue?.RawIndex != edge.ContentClue) return false;
                    }
                    return true;
                }
                catch (Exception) { return false; } // A complete host record can replace an unreadable native entry.
            }

            private static RoomNode? Resolve(string? uid, Dictionary<string, RoomNode> rooms) =>
                string.IsNullOrEmpty(uid) ? null : rooms[uid];

            private static bool SameRoom(RoomNode? actual, RoomNode? expected) =>
                ReferenceEquals(actual, expected) || (actual != null && expected != null &&
                actual.HashlinkPointer != IntPtr.Zero && actual.HashlinkPointer == expected.HashlinkPointer);

            private static bool SameChildren(ArrayObj? actual, List<string>? uids, Dictionary<string, RoomNode> rooms)
            {
                int count = uids?.Count ?? 0;
                if ((actual?.length ?? 0) != count) return false;
                for (int i = 0; i < count; i++)
                    if (!SameRoom(actual!.getDyn(i) as RoomNode, rooms[uids![i]])) return false;
                return true;
            }

            private static string Short(string? text) =>
                text == null ? "?" : text.Length > 96 ? text.Substring(0, 96) : text;

            private static string DescribeDoors(RoomNode? room)
            {
                try
                {
                    var doors = room?.zLinks;
                    if (doors == null) return "null";
                    var sample = new List<string>();
                    for (int i = 0; i < Math.Min(4, doors.length); i++)
                        sample.Add(Short((doors.getDyn(i) as Door)?.dest?.uid?.ToString()));
                    return $"[{string.Join(",", sample)}]/{doors.length}";
                }
                catch (Exception) { return "unreadable"; }
            }

            private static void LogDoors(LevelGraphSync sync, string outcome)
            {
                if (Interlocked.Exchange(ref sync.DoorDiagnosticLogged, 1) != 0) return;
                try { _log?.Information("[NetMod][LevelSync] Z-links level={Level} seq={Seq} {Outcome}", Short(sync.LevelId), sync.Seq, outcome); }
                catch (Exception) { }
            }
        }
    }
}
