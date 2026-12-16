using System;
using System.Collections.Generic;
using dc.level;
using Rand = dc.libs.Rand;

namespace DeadCellsMultiplayerMod;

internal partial class GameDataSync
{
    // Called after native generateGraph returns and before any host node or RNG is applied.
    internal static void TraceClaimedLevelGraph(string levelId, LevelStruct graph, RoomNode? root, Rand rng)
    {
        LevelGraphSync? host;
        lock (_levelGraphLock)
            host = _claimedLevelGraphs.GetValueOrDefault(ClaimKey(levelId));
        if (host == null) return;

        try
        {
            var local = CaptureLevelGraph(levelId, graph);
            if (local == null)
                throw new InvalidOperationException("Local graph capture returned null");
            local.RootUid = root?.uid?.ToString();
            local.PostGraphRandSeed = rng.seed;
            var difference = FirstLevelGraphDifference(host, local);
            _log?.Information("[NetMod][LoadSyncGraph] level={Level} seq={Seq} result={Result} uid={Uid} field={Field}",
                levelId, host.Seq, difference.HasValue ? "different" : "match", difference?.Uid, difference?.Field);
        }
        catch (Exception ex)
        {
            try { _log?.Warning(ex, "[NetMod][LoadSyncGraph] level={Level} seq={Seq} result=capture-error", levelId, host.Seq); }
            catch { }
        }
    }

    internal static (string? Uid, string Field)? FirstLevelGraphDifference(LevelGraphSync host, LevelGraphSync local)
    {
        if (host.RootUid != local.RootUid) return (host.RootUid ?? local.RootUid, nameof(host.RootUid));

        // The importer preserves the host's ordered nodes, children, NPCs and Z-links.
        for (int i = 0; i < Math.Min(host.Nodes.Count, local.Nodes.Count); i++)
        {
            var expected = host.Nodes[i];
            var actual = local.Nodes[i];
            if (expected == null || actual == null)
            {
                if (expected != actual) return (expected?.Uid ?? actual?.Uid, $"Nodes[{i}]");
                continue;
            }
            var field = FirstLevelGraphNodeDifference(expected, actual);
            if (field != null) return (expected.Uid, field);
        }
        if (host.Nodes.Count > local.Nodes.Count) return (host.Nodes[local.Nodes.Count]?.Uid, "Nodes.Missing");
        if (local.Nodes.Count > host.Nodes.Count) return (local.Nodes[host.Nodes.Count]?.Uid, "Nodes.Extra");
        if (host.ZLinkId != local.ZLinkId) return (host.RootUid, nameof(host.ZLinkId));
        if (!host.PostGraphRandSeed.Equals(local.PostGraphRandSeed)) return (host.RootUid, nameof(host.PostGraphRandSeed));
        return null;
    }

    private static string? FirstLevelGraphNodeDifference(LevelGraphNodeSync a, LevelGraphNodeSync b)
    {
        if (a.Uid != b.Uid) return nameof(a.Uid);
        if (a.ParentUid != b.ParentUid) return nameof(a.ParentUid);
        if (a.SubTeleportUid != b.SubTeleportUid) return nameof(a.SubTeleportUid);
        if (a.IsZRoot != b.IsZRoot) return nameof(a.IsZRoot);
        if (a.RType != b.RType) return nameof(a.RType);
        if (a.Group != b.Group) return nameof(a.Group);
        if (a.Id != b.Id) return nameof(a.Id);
        if (a.Flags != b.Flags) return nameof(a.Flags);
        if (a.ForcedTemplateId != b.ForcedTemplateId) return nameof(a.ForcedTemplateId);
        if (a.ExitLevel != b.ExitLevel) return nameof(a.ExitLevel);
        if (a.ExitName != b.ExitName) return nameof(a.ExitName);
        if (a.ExitColor != b.ExitColor) return nameof(a.ExitColor);
        if (a.ChildPriority != b.ChildPriority) return nameof(a.ChildPriority);
        if (a.X != b.X) return nameof(a.X);
        if (a.Y != b.Y) return nameof(a.Y);
        if (a.SpawnDistance != b.SpawnDistance) return nameof(a.SpawnDistance);
        if (!a.FillerWeight.Equals(b.FillerWeight)) return nameof(a.FillerWeight);
        if (a.ParentLinkConstraint != b.ParentLinkConstraint) return nameof(a.ParentLinkConstraint);

        return FirstListDifference(a.ChildrenUids, b.ChildrenUids, nameof(a.ChildrenUids))
            ?? FirstListDifference(a.ZChildrenUids, b.ZChildrenUids, nameof(a.ZChildrenUids))
            ?? FirstListDifference(a.Npcs, b.Npcs, nameof(a.Npcs))
            ?? FirstLinkDifference(a.ZLinks, b.ZLinks)
            ?? FindGenDataDifference(a.GenData, b.GenData);
    }

    private static string? FirstListDifference<T>(List<T>? a, List<T>? b, string field)
    {
        if (a == null || b == null) return a == b ? null : field;
        for (int i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            if (!EqualityComparer<T>.Default.Equals(a[i], b[i])) return $"{field}[{i}]";
        }
        return a.Count == b.Count ? null : field + ".Count";
    }

    private static string? FirstLinkDifference(List<LevelGraphZLinkSync>? a, List<LevelGraphZLinkSync>? b)
    {
        if (a == null || b == null) return a == b ? null : "ZLinks";
        for (int i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            var x = a[i];
            var y = b[i];
            if (x == null || y == null)
            {
                if (x != y) return $"ZLinks[{i}]";
                continue;
            }
            if (x.Id != y.Id) return $"ZLinks[{i}].{nameof(x.Id)}";
            if (x.DestUid != y.DestUid) return $"ZLinks[{i}].{nameof(x.DestUid)}";
            if (x.DoorId != y.DoorId) return $"ZLinks[{i}].{nameof(x.DoorId)}";
            if (x.ContentClue != y.ContentClue) return $"ZLinks[{i}].{nameof(x.ContentClue)}";
        }
        return a.Count == b.Count ? null : "ZLinks.Count";
    }
}
