using System.Text.Json;
using TwinCells.Story;

namespace TwinCells.Pairs;

internal sealed partial class PairStore
{
    internal PairHistoryLimits Limits { get; }
    private bool prefixLoaded;
    private string? verifiedPrefix;
    private string PrefixPath => Path.Combine(Root, "verified-header-prefix");

    // A verified, content-addressed closure under this store's exclusive lease.
    // A legacy or sparse equal HEAD is never a certificate of its ancestry.
    internal string? VerifiedPrefix
    {
        get
        {
            if (!prefixLoaded)
            {
                try
                {
                    if (File.Exists(PrefixPath))
                    {
                        var value = System.Text.Encoding.ASCII.GetString(PairFiles.Read(PrefixPath,64));
                        if (PairFiles.IsHash(value) && HasHeader(value)) verifiedPrefix = value;
                    }
                }
                catch (InvalidDataException) { verifiedPrefix = null; } // A malformed cache is a miss.
                prefixLoaded = true;
            }
            return verifiedPrefix;
        }
    }

    internal void CoverPrefix(string hash)
    {
        if (VerifiedPrefix == hash) return;
        PairFiles.Atomic(PrefixPath,System.Text.Encoding.ASCII.GetBytes(hash));
        verifiedPrefix = hash;
    }

    internal const int HistoryLimit = 4096;
    internal const int HistoryBytesLimit = WorldLimit + 32 * CustomLimit + 2 * HeroLimit;
    internal const int PayloadLimit = HistoryBytesLimit + SharedLootLimit + StoryLimit + ModdedLimit;
    private string HeaderPath(string hash)
    {
        if (!PairFiles.IsHash(hash)) throw new InvalidDataException("Invalid pair history address");
        return Path.Combine(Root, "headers", hash);
    }

    // Only the loose archive is replaceable. A damaged object manifest goes
    // through normal generation verification, never into header quarantine.
    private byte[]? ArchivedHeader(string hash, string path)
    {
        lock (StoryGate)
        {
            if (!File.Exists(path)) return null;
            try
            {
                var bytes = PairFiles.Read(path,Limits.ManifestBytes);
                if (PairFiles.Hash(bytes) == hash) return bytes;
            }
            catch (Exception ex) when (PairFiles.Torn(ex)) { }
            // A certificate which depended on this edge no longer covers it.
            File.Delete(PrefixPath);
            verifiedPrefix = null;
            PairFiles.QuarantineFile(Root,path,"header-"+hash);
            return null;
        }
    }

    internal byte[]? FindHeaderBytes(string hash)
    {
        string header = HeaderPath(hash);
        string published = Path.Combine(objects, hash, "manifest.json");
        return File.Exists(published) ? PairFiles.Read(published,Limits.ManifestBytes) : ArchivedHeader(hash,header);
    }

    internal byte[] HeaderBytes(string hash) => FindHeaderBytes(hash) ??
        throw new FileNotFoundException("Missing pair header",HeaderPath(hash));

    internal bool HasHeader(string hash)
    {
        var path = HeaderPath(hash);
        return File.Exists(Path.Combine(objects,hash,"manifest.json")) || ArchivedHeader(hash,path) != null;
    }
    internal bool HasObject(string hash) => PairFiles.IsHash(hash) && Directory.Exists(Path.Combine(objects, hash));

    internal PairManifest KeepHeader(string hash, byte[] bytes)
    {
        var manifest = Header(hash, bytes);
        string path = HeaderPath(hash);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        DiskStep("mkdir",Path.GetDirectoryName(path)!);
        lock (StoryGate)
        {
            PairFiles.Atomic(path, bytes);
            HeaderAvailable(hash);
        }
        return manifest;
    }

    // Headers are content-addressed. Adding a child, a sibling, or a duplicate
    // cannot change the selected prefix already covered by a verified carry.
    private void HeaderAvailable(string hash)
    {
        if (StorySnapshot?.MissingHeader == hash) StorySnapshot = null;
    }

    internal static IEnumerable<string> Parents(PairManifest m)
    {
        if (m.Parent != null) yield return m.Parent;
        if (m.MergeParent != null) yield return m.MergeParent;
    }

    internal void ValidateParents(PairManifest m)
    {
        if (m.Parent == null) return;
        long first = ReadHeader(m.Parent).Generation;
        long second = m.MergeParent == null ? 0 : ReadHeader(m.MergeParent).Generation;
        if (Math.Max(first, second) != m.Generation - 1)
            throw new InvalidDataException("Invalid incoming ancestry");
    }

    private static bool SamePayload(PairManifest a, PairManifest b) =>
        a.CoopId == b.CoopId && a.HasRun == b.HasRun && a.WorldProjection == b.WorldProjection &&
        SameSummary(a.Summary, b.Summary) && (a.Drops ?? []).SequenceEqual(b.Drops ?? []) &&
        a.Components.OrderBy(f=>f.Name,StringComparer.Ordinal).SequenceEqual(b.Components.OrderBy(f=>f.Name,StringComparer.Ordinal));

    private static bool SameSummary(PairSummary a, PairSummary b)
    {
        if (a == b) return true;
        if (a.LootOrigins is not { } left || b.LootOrigins is not { } right ||
            left.Count != right.Count || (a with { LootOrigins = right }) != b) return false;
        foreach (var entry in left)
            if (!right.TryGetValue(entry.Key, out var value) || entry.Value != value) return false;
        return true;
    }

    // Older ordinary headers do not record a vote. The payload identifies a
    // unique winner in the usual case. If both match, only their common
    // selected ancestry is certain, even when it contains further such votes.
    private string? VotedParent(PairManifest merge,Action<string,long>? missing)
    {
        if (merge.SelectedStoryParent is { } selected) return selected;
        var alternatives = new Dictionary<string,PairManifest>();
        bool AddParents(PairManifest m)
        {
            if (m.MergeParent != null && m.SelectedStoryParent == null)
            {
                bool matched = false;
                foreach (var hash in Parents(m))
                {
                    if (!HasHeader(hash)) { missing?.Invoke(hash,m.Generation); return false; }
                    var parent = ReadHeader(hash);
                    if (parent.Generation >= m.Generation) throw new InvalidDataException("Invalid pair story ancestry");
                    if (SamePayload(m,parent)) { alternatives[hash] = parent; matched = true; }
                }
                return matched;
            }
            if ((m.SelectedStoryParent ?? m.Parent) is not { } previous) return false;
            if (!HasHeader(previous)) { missing?.Invoke(previous,m.Generation); return false; }
            var manifest = ReadHeader(previous);
            if (manifest.Generation >= m.Generation) throw new InvalidDataException("Invalid pair story ancestry");
            alternatives[previous] = manifest;
            return true;
        }
        if (!AddParents(merge)) return null;
        while (alternatives.Count > 1)
        {
            var latest = alternatives.MaxBy(entry=>entry.Value.Generation);
            alternatives.Remove(latest.Key);
            if (!AddParents(latest.Value)) return null;
        }
        return alternatives.Keys.Single();
    }

    private void CheckStoryParent(PairRevision child)
    {
        var m = child.Manifest;
        if (m.Parent == null) { CheckFirstStory(child); return; }
        var selected = m.SelectedStoryParent ?? m.Parent;
        var parent = ReadHeader(selected);
        var prior = parent.StoryFile;
        var part = m.StoryFile;
        if (m.MergeParent != null)
        {
            if (m.SelectedStoryParent == null && (prior != null || part != null || ReadHeader(m.MergeParent).StoryFile != null) ||
                m.SelectedStoryParent != null && !SamePayload(m,parent))
                throw new InvalidDataException("Pair story fork does not name its voted payload");
            return;
        }
        if (prior == null) { CheckFirstStory(child); return; }
        if (part == null) throw new InvalidDataException("Descendant discarded pair story component");
        if (part == prior || !HasObject(selected)) return;
        var from = ReadArchivedStory(selected,prior);
        var to = PairStoryData.From(child)!;
        foreach (var owner in new[]{Identity.Local,Identity.Peer})
            if (child.Files.ContainsKey(owner.HeroFile) && !from.Lane(owner).PrefixOf(to.Lane(owner)))
                throw new InvalidDataException("Descendant rewrote confirmed pair story receipts");
    }

    private static void CheckFirstStory(PairRevision child)
    {
        if (PairStoryData.From(child)?.Players.Any(p=>p.History.Base!=null)==true)
            throw new InvalidDataException("Unconfirmed pair story summary");
    }

    private PairStoryData ReadArchivedStory(string hash,PairFile file)
    {
        var bytes=PairFiles.Read(Path.Combine(objects,hash,Story),StoryLimit);
        if (PairFiles.Hash(bytes)!=file.Sha256) throw new InvalidDataException("Corrupt parent story component");
        return PairFiles.Decode<PairStoryData>(bytes);
    }

    // A replay of an already folded event is exceptional. Its exact bytes and
    // original cursor are in the generation which first confirmed it. Ordinary
    // appends and checkpoints never enumerate this archive.
    internal StoryCursor? ArchivedStoryCursor(StoryFact fact) => ArchivedStoryCursor(fact,out _);
    internal StoryCursor? ArchivedStoryCursor(StoryFact fact,out bool complete)
    {
        complete=true;
        var hash=Head?.Hash;
        while (hash!=null)
        {
            if (!HasHeader(hash)) { complete=false; break; }
            var m=ReadHeader(hash);
            var file=m.StoryFile;
            if (file==null) break;
            if (HasObject(hash))
            {
                var lane=ReadArchivedStory(hash,file).Lane(Identity.Local);
                int index=Array.FindIndex(lane.Facts,f=>f.Id==fact.Id);
                if (index>=0) return lane.Facts[index]==fact ? lane.Cursor(index+1) :
                    throw new IOException("Conflicting archived pair story event");
                if (lane.Base?.Replay?.Find(lane.Base.Cursor,fact) is { } replay) return replay;
                if (lane.Base==null) break;
            }
            else complete=false;
            hash=m.SelectedStoryParent ?? m.Parent;
        }
        return null;
    }

    // Walks only the generations above the floor. Beyond the history bound, or across a header this copy does not
    // hold, descent stays unproven: callers then keep both copies as a fork instead of failing the pair.
    private bool Int6Descends(string tip, string ancestor, long floor)
    {
        var todo = new Stack<string>();
        var seen = new HashSet<string>();
        todo.Push(tip);
        while (todo.TryPop(out var hash))
        {
            if (hash == ancestor) return true;
            if (!seen.Add(hash)) continue;
            if (seen.Count > Limits.HistoryEntries || !HasHeader(hash)) return false;
            var m = ReadHeader(hash);
            if (m.Generation <= floor) continue;
            foreach (var parent in Parents(m)) if (!HasHeader(parent)) return false;
            ValidateParents(m);
            foreach (var parent in Parents(m)) todo.Push(parent);
        }
        return false;
    }

    private bool Descends(string tip, string ancestor, long floor)
    {
        if (!StoryPreview) return Int6Descends(tip,ancestor,floor);
        var todo = new Stack<string>();
        var seen = new HashSet<string>();
        todo.Push(tip);
        while (todo.TryPop(out var hash))
        {
            if (hash == ancestor) return true;
            if (!seen.Add(hash)) continue;
            if (!HasHeader(hash)) continue;
            var m = ReadHeader(hash);
            if (m.Generation <= floor) continue;
            if (m.MergeParent == null && m.Parent == ancestor && m.Generation - 1 == floor) return true;
            long newest = 0;
            bool missing = false;
            foreach (var parent in Parents(m))
            {
                if (!HasHeader(parent)) { missing = true; continue; }
                long generation = ReadHeader(parent).Generation;
                if (generation >= m.Generation) throw new InvalidDataException("Invalid incoming ancestry");
                newest = Math.Max(newest,generation);
                if (generation >= floor) todo.Push(parent);
            }
            if (!missing && newest != m.Generation-1) throw new InvalidDataException("Invalid incoming ancestry");
        }
        return false;
    }

    internal PairManifest ReadHeader(string hash, byte[] header) => Header(hash, header);

    internal bool IsPublishedAncestor(string hash)
    {
        if (Head == null || !HasHeader(hash)) return false;
        if (!StoryPreview) return Int6Descends(Head.Hash,hash,ReadHeader(hash).Generation);
        // A peer may already hold every intermediate header it would normally
        // request first. An absent sibling cannot invalidate a proven path.
        var floor = ReadHeader(hash).Generation;
        var todo = new Stack<string>();
        var seen = new HashSet<string>();
        todo.Push(Head.Hash);
        while (todo.TryPop(out var current))
        {
            if (current == hash) return true;
            if (!seen.Add(current) || !HasHeader(current)) continue;
            var m = ReadHeader(current);
            if (m.Generation > floor) foreach (var parent in Parents(m)) todo.Push(parent);
        }
        return false;
    }

    internal PairChoice Compare(string remote)
    {
        if (Head == null) return PairChoice.Incoming;
        if (Head.Hash == remote) return PairChoice.Same;
        var m = ReadHeader(remote);
        if (Descends(remote, Head.Hash, Head.Manifest.Generation)) return PairChoice.Incoming;
        return Descends(Head.Hash, remote, m.Generation) ? PairChoice.Local : PairChoice.Conflict;
    }

    internal PairRevision Merge(string other, string selected)
    {
        var local = Head ?? throw new InvalidOperationException("No local fork");
        var remote = Read(other);
        if (Compare(other) != PairChoice.Conflict || (selected != local.Hash && selected != other))
            throw new InvalidDataException("Fork changed");
        var chosen = selected == local.Hash ? local : remote;
        var extensions = chosen.Manifest.Extensions?.Where(e => e != new PairExtension(PairExtensionKind.Story,1)).ToArray();
        var manifest = chosen.Manifest with {
            Generation = checked(Math.Max(local.Manifest.Generation, remote.Manifest.Generation) + 1),
            Parent = local.Hash, MergeParent = other, ConfirmedDraft = null,
            Files = chosen.Manifest.Components.ToArray(), CompactStory = null,
            Extensions = extensions is {Length: > 0} ? extensions : null,
            // Either PC can hold a first receipt at an ordinary tip. Only the
            // vote identifies which tip may supply that PC's unpublished facts.
            SelectedStoryParent = StoryPreview || HasLocalStory || local.Manifest.HasStoryDescriptor ||
                remote.Manifest.HasStoryDescriptor || SamePayload(local.Manifest,remote.Manifest) ? selected : null
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var revision = Import(PairFiles.Hash(bytes), bytes, chosen.Files);
        Publish(revision);
        return revision;
    }

    internal byte[] Payload(PairRevision revision)
    {
        int size = revision.Manifest.Components.Sum(f => f.Size);
        if (size > PayloadLimit) throw new InvalidDataException("Pair payload limit");
        var bytes = new byte[size];
        int offset = 0;
        foreach (var file in revision.Manifest.Components)
        {
            revision.Files[file.Name].CopyTo(bytes, offset);
            offset += file.Size;
        }
        return bytes;
    }

    internal PairRevision ImportPayload(string hash, byte[] bytes)
    {
        var header = HeaderBytes(hash);
        var m = Header(hash, header);
        if (m.Components.Sum(f => f.Size) != bytes.Length) throw new InvalidDataException("Pair payload length");
        var files = new Dictionary<string, byte[]>();
        int offset = 0;
        foreach (var file in m.Components)
        {
            files.Add(file.Name, bytes.AsSpan(offset, file.Size).ToArray());
            offset += file.Size;
        }
        return Import(hash, header, files);
    }
}
