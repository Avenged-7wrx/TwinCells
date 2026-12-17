using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TwinCells.Story;

namespace TwinCells.Pairs;

// Each lane is addressed independently of the current host and seat. The slot is
// reproducible on a cold PC, but changes when the same player opens another pair.
internal sealed record PairStoryLane(StoryPlayer Player, StoryFact[] Facts,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] PairStorySummary? Base = null)
{
    internal static StoryPlayer Owner(PairIdentity pair, PlayerId id) => new(id.Value,
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("TwinCells/story/v1/" + pair.Key + "/" + id.Value)).AsSpan(0,16)));
    internal static PairStoryLane Empty(PairIdentity pair, PlayerId id) => new(Owner(pair,id), []);
    internal long Offset => Base?.Cursor.Number ?? 0;
    internal long Count => checked(Offset+Facts.Length);
    internal StoryCursor Cursor(int count)
    {
        var cursor=Base?.Cursor ?? StoryCursor.Empty;
        foreach (var f in Facts.AsSpan(0,count)) cursor=PairStorySummary.Advance(cursor,f);
        return cursor;
    }
    internal StoryCursor Tip => Cursor(Facts.Length);
    internal long RewardRevision => Math.Max(Base?.RewardRevision ?? 0,
        Facts.Where(f => f.Id.Kind == StoryKind.Commit).Select(f => f.Revision).DefaultIfEmpty().Max());
    internal bool Retired(string? world) => Base is {Terminal:true} && Base.World==world ||
        Facts.Any(f => f.Terminal && f.Id.CoopId == world);

    private PairStoryLane Fold(int length,Action<string>? checkpoint=null) => length==0 ? this :
        new(Player,Facts[length..],PairStorySummary.Fold(Base,Facts.AsSpan(0,length),checkpoint));

    // Only call on a published generation. Keep the latest action intact for
    // DURABLE/SAVED and a Finished immediately preceding an in-flight Advance.
    // Each reducer runs one action at a time (at most six presentation steps).
    internal PairStoryLane Compact(Action<string>? checkpoint=null)
    {
        int cut=Facts.Length-4;
        if (cut<=0) return this;
        var first=Facts[cut].Id;
        while (cut>0)
        {
            var id=Facts[cut-1].Id;
            if (id.CoopId!=first.CoopId || id.Session!=first.Session || id.Run!=first.Run || id.Launch!=first.Launch ||
                id.Visit!=first.Visit || id.Source!=first.Source || id.Action!=first.Action) break;
            cut--;
        }
        return Fold(cut,checkpoint);
    }

    // Prove both the digest and the semantic state of the folded prefix.
    // A child cannot hide new decisions inside a summary beyond its parent tip.
    internal bool PrefixOf(PairStoryLane other)
    {
        if (Player!=other.Player || Count>other.Count || Count<other.Offset) return false;
        long offset=Math.Max(Offset,other.Offset);
        var a=Fold(checked((int)(offset-Offset)));
        var b=other.Fold(checked((int)(offset-other.Offset)));
        return (a.Base?.Same(b.Base) ?? b.Base==null) && b.Facts.AsSpan().StartsWith(a.Facts);
    }

    // The host and partner can have different outcomes and viewing witnesses.
    // They must attest the very same authoritative decisions at the draft cut.
    internal string Agreement() => Facts.Aggregate(Base?.Decisions ?? PairStorySummary.EmptyDecisions,PairStorySummary.Agree);

    internal void Validate(PairIdentity pair, PlayerId id)
    {
        Base?.Validate();
        if (Player != Owner(pair,id) || Facts == null || Facts.Length > 4096 || Offset>long.MaxValue-Facts.Length)
            throw new InvalidDataException("Invalid pair story owner or receipt count");
        var seen = new HashSet<StoryEventId>();
        foreach (var f in Facts)
        {
            if (f == null || !f.Valid() || f.Player != Player || !seen.Add(f.Id) ||
                !Guid.TryParseExact(f.Id.CoopId,"N",out var world) || world == Guid.Empty ||
                (f.Picker != pair.Local.Value && f.Picker != pair.Peer.Value))
                throw new InvalidDataException("Invalid pair story receipt");
            if (f.Id.Kind == StoryKind.Advance && !seen.Contains(f.Id with {Kind=StoryKind.Finished}))
                throw new InvalidDataException("Story advance lacks the participant's viewing receipt");
        }
    }

    internal StoryFields Project(StoryFields fields, string world)
    {
        if (Base!=null) fields=new(Base.Project(fields.Profile,world),
            fields.RunProfile==null ? null : Base.Project(fields.RunProfile,world));
        foreach (var f in Facts)
        {
            // Vanilla may reset counters on newGame. Only ownership crosses a
            // campaign cut. Presentation receipts never invoke a native callback.
            var e = f.Id.CoopId == world ? f.Effects : new StoryProgress(f.Effects.Items,f.Effects.BossCellHead);
            if (e == StoryProgress.Empty) continue;
            fields = new(StoryProjection.Merge(fields.Profile,f.Before,e),
                fields.RunProfile == null ? null : StoryProjection.Merge(fields.RunProfile,f.Before,e));
        }
        return fields;
    }
}

internal sealed record PairStoryPart(PairStoryLane History, StoryFields Fields);
internal sealed record PairStoryData(int Format, string PairKey, long RewardRevision, StoryFields Basis, PairStoryPart[] Players)
{
    internal const int CurrentFormat = 4;
    // Omit absent native counters only in the stored component. The receipt
    // hash chain still uses the original canonical StoryFact representation.
    private static readonly JsonSerializerOptions Disk = new() {
        DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull
    };
    internal PairStoryLane Lane(PlayerId id) => Players.Single(p => p.History.Player.Id == id.Value).History;
    internal static byte[] Encode(PairIdentity pair, string world, StoryFields basis, params PairStoryLane[] lanes)
    {
        var parts = lanes.OrderBy(l => l.Player.Id,StringComparer.Ordinal)
            .Select(l => new PairStoryPart(l,l.Project(basis,world))).ToArray();
        return JsonSerializer.SerializeToUtf8Bytes(new PairStoryData(CurrentFormat,pair.Key,lanes.Max(l => l.RewardRevision),basis,parts),Disk);
    }

    internal static PairStoryData? From(PairRevision? r) =>
        r != null && r.Files.TryGetValue(PairStore.Story,out var bytes) ? PairFiles.Decode<PairStoryData>(bytes) : null;

    internal static byte[] ProjectChecked(byte[] image,StoryFields basis,StoryFields target,IStoryImageCodec codec)
    {
        if (target == basis) return image;
        var projected = codec.Project(image,target);
        if (projected.Length > PairStore.WorldLimit || codec.Inspect(projected) != target)
            throw new InvalidDataException("Pair story projection failed");
        return projected;
    }

    internal void VerifyNative(byte[] image, bool hasRun, PlayerId local, IStoryImageCodec codec)
    {
        if (codec.Inspect(image) != Basis || codec is V35StoryImage && V35StoryImage.ContainsRun(image) != hasRun)
            throw new InvalidDataException("Pair native story preimage differs from generation");
        ProjectChecked(image,Basis,Players.Single(p => p.History.Player.Id == local.Value).Fields,codec);
    }

    internal void Verify(PairIdentity pair, PairManifest m, Dictionary<string,byte[]> files)
    {
        if (Format != CurrentFormat || PairKey != pair.Key || Basis?.Profile?.Valid() != true ||
            Basis.RunProfile?.Valid() == false || (!m.HasRun && Basis.RunProfile != null) || Players == null ||
            Players.Length != (files.ContainsKey(pair.Local.HeroFile) && files.ContainsKey(pair.Peer.HeroFile) ? 2 : 1))
            throw new InvalidDataException("Invalid pair story generation");
        string? agreement = null;
        var owners = new HashSet<PlayerId>();
        foreach (var part in Players)
        {
            if (part?.History?.Player == null) throw new InvalidDataException("Missing pair story participant");
            var id = part.History.Player.Id == pair.Local.Value ? pair.Local : pair.Peer;
            var lane = part.History;
            lane.Validate(pair,id);
            if (!owners.Add(id) || !files.ContainsKey(id.HeroFile) || lane.RewardRevision != RewardRevision ||
                part.Fields != lane.Project(Basis,m.CoopId) || (m.HasRun && lane.Retired(m.CoopId)))
                throw new InvalidDataException("Pair story fields or checkpoint type disagree");
            var confirmed = lane.Agreement();
            if (agreement != null && agreement != confirmed) throw new InvalidDataException("Different pair story decisions");
            agreement = confirmed;
        }
    }
}

// The pair lease protects these files across processes. The store monitor also
// serialises receipt publication with generation HEAD changes in this process.
internal sealed class PairStoryStore(PairStore store, string world, IStoryImageCodec codec) : IStoryProgressStore
{
    private string? anchor = store.Head?.Hash;
    internal bool Active = true;
    internal string World => world;
    public StoryPlayer Player { get; } = PairStoryLane.Owner(store.Identity,store.Identity.Local);
    public string PairKey => store.Identity.Key;
    private sealed record Journal(string? Parent, string World, PairStoryLane? Lane);
    private sealed record Projection(string Head, StoryCursor Cursor, string Image);
    private static string DirectoryFor(PairStore s) => Path.Combine(s.Root,"story-receipts-v2",s.Identity.Local.HeroFile[..^5]);
    internal static bool HasLocal(PairStore s) => Directory.Exists(DirectoryFor(s));
    private static string ReceiptPath(string dir, string? parent) => Path.Combine(dir,(parent ?? "genesis") + ".receipt");

    private void Check()
    {
        if (!Active || store.Closed || !store.OnSelectedStoryBranch(anchor))
            throw new IOException("Stale pair story writer");
        anchor=store.Head?.Hash;
    }

    internal static PairStoryLane Local(PairStore s, PairRevision? head, out PairStoryLane published)
    {
        var lane=Local(s,head,out published,out var missing);
        RequireAncestry(missing);
        return lane;
    }

    private static PairStoryLane Local(PairStore s,PairRevision? head,out PairStoryLane published,out string? missing)
    {
        var raw=Published(s,head);
        published=raw.Compact();
        return ResolveReceipts(s,head,raw,published,skipTip:false,out missing);
    }

    // Check the actual receipt against the payload that would be published.
    // A verified carry at the direct parent already covers the older prefix.
    internal static string? MissingFor(PairStore s,string hash)
    {
        if (!s.HasLocalStory) return null;
        lock (s.StoryGate)
        {
            string? missing;
            if (s.Head?.Hash == hash) Status(s,out _,out missing);
            else
            {
                var header = s.ReadHeader(hash);
                if (header.MergeParent == null && s.ResolvedStoryAnchor is { } anchor && header.Parent == anchor)
                    return null;
                Local(s,s.Read(hash),out _,out missing);
            }
            return missing;
        }
    }

    private static PairStoryLane Published(PairStore s,PairRevision? head) =>
        PairStoryData.From(head)?.Lane(s.Identity.Local) ?? PairStoryLane.Empty(s.Identity,s.Identity.Local);

    private static PairStoryLane ResolveReceipts(PairStore s,PairRevision? head,PairStoryLane raw,
        PairStoryLane published,bool skipTip,out string? missing)
    {
        missing=null;
        var dir = DirectoryFor(s);
        if (!Directory.Exists(dir)) return published;
        var best = published;
        PairStoryLane? atTip = null;
        string? gap=null;
        long ceiling=0;
        var branch=s.SelectedStoryBranch(head?.Hash,followVotes:true,(hash,generation)=>{gap=hash; ceiling=generation;});
        foreach (var parent in skipTip ? branch.Skip(1) : branch)
        {
            s.Checkpoint?.Invoke("story-receipt-anchor");
            var path = ReceiptPath(dir,parent);
            if (!File.Exists(path)) continue;
            var candidate = ReadReceipt(s,path,parent,head,raw,published);
            if (candidate.Count > best.Count && (best == published || best.PrefixOf(candidate))) best = candidate;
            if (parent == head?.Hash) atTip = candidate;
            // Old seals and shorter compatible receipts are evidence about one
            // publication. Only a carry verified in this lease covers its ancestors.
            if (parent != null && parent == s.ResolvedStoryAnchor) break;
        }
        if (gap != null && CouldExtendBehindGap(s,dir,ceiling,best)) missing=gap;
        if (missing == null && head != null && head.Hash == s.Head?.Hash && atTip?.Count == best.Count)
            s.ResolvedStoryAnchor = head.Hash;
        return best;
    }

    // Older copies can have a complete tip and an incomplete header archive.
    // Only search the local journals when a hole could hide another eligible
    // suffix. A receipt on the tip of a fresh, thin PC needs no older headers.
    private static bool CouldExtendBehindGap(PairStore s,string dir,long ceiling,PairStoryLane best)
    {
        foreach (var path in Directory.EnumerateFiles(dir,"*.receipt"))
        {
            string name=Path.GetFileNameWithoutExtension(path);
            string? parent=name=="genesis" ? null : name;
            if (parent!=null && (!PairFiles.IsHash(parent) || s.HasHeader(parent) && s.ReadHeader(parent).Generation>=ceiling)) continue;
            if (ReadJournal(s,path,parent) is { } lane && lane.Count>best.Count && best.PrefixOf(lane)) return true;
        }
        return false;
    }

    private static void RequireAncestry(string? missing)
    {
        if (missing!=null) throw new IOException("Pair story receipts need checkpoint header "+missing);
    }

    private static PairStoryLane? ReadJournal(PairStore s,string path,string? parent)
    {
        byte[] data = PairFiles.Read(path,PairStore.StoryLimit);
        if (data.Length <= 32 || !SHA256.HashData(data.AsSpan(32)).AsSpan().SequenceEqual(data.AsSpan(0,32)))
            throw new InvalidDataException("Corrupt pending pair story receipt");
        var j = PairFiles.Decode<Journal>(data[32..]);
        if (j.Parent != parent) throw new InvalidDataException("Wrong pair receipt anchor");
        if (j.Lane == null && j.World == "") return null;
        if (j.Lane?.Facts is not {Length: > 0} || j.Lane.Facts[^1]?.Id?.CoopId != j.World)
            throw new InvalidDataException("Wrong pair receipt anchor");
        j.Lane.Validate(s.Identity,s.Identity.Local);
        return j.Lane;
    }

    private static PairStoryLane ReadReceipt(PairStore s,string path,string? parent,PairRevision? head,
        PairStoryLane raw,PairStoryLane published)
    {
        var lane=ReadJournal(s,path,parent);
        if (lane==null || lane.Count < raw.Offset || lane.PrefixOf(raw)) return published;
        if (raw.PrefixOf(lane))
        {
            var suffix = lane.Facts.AsSpan(checked((int)(raw.Count-lane.Offset)));
            return published with {Facts=[..published.Facts,..suffix]};
        }
        // A different device can publish a competing personal history. Verify
        // the receipt against its original anchor before excluding that history.
        if (parent==head?.Hash || !Published(s,parent==null ? null : s.Read(parent)).PrefixOf(lane))
            throw new InvalidDataException("Divergent pair story receipts at their own anchor");
        return published;
    }

    private static byte[] Receipt(string? parent,PairStoryLane? lane)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new Journal(parent,lane?.Facts[^1].Id.CoopId ?? "",lane));
        if (data.Length+32 > PairStore.StoryLaneLimit) throw new IOException("Pair story journal full");
        return [..SHA256.HashData(data),..data];
    }

    // Called with StoryGate held after staging and before the HEAD rename. A
    // receipt can race the draft cut. Give its suffix a durable address on the
    // incoming tip before that tip can ever be selected in a subsequent vote.
    // True only when this call flushed a new carry before installing it.
    internal static bool CarryPending(PairStore s,PairRevision next)
    {
        if (!s.HasLocalStory) return false;
        var raw=Published(s,next);
        var published=raw.Compact(s.Checkpoint);
        var lane=ResolveReceipts(s,next,raw,published,skipTip:true,out var missing);
        var path = ReceiptPath(DirectoryFor(s),next.Hash);
        if (File.Exists(path))
        {
            var existing=ReadReceipt(s,path,next.Hash,next,raw,published);
            if (lane.PrefixOf(existing))
            {
                if (missing!=null) existing=Local(s,next,out _);
                s.StorySnapshot=(next.Hash,existing,published,null);
                return false;
            }
            RequireAncestry(missing);
            if (!existing.PrefixOf(lane))
            {
                var bytes=PairFiles.Read(path,PairStore.StoryLimit);
                var archive=Directory.CreateDirectory(Path.Combine(DirectoryFor(s),"archive"));
                PairFiles.Atomic(Path.Combine(archive.FullName,next.Hash+"-"+PairFiles.Hash(bytes)+".receipt"),bytes,durable:true);
            }
        }
        RequireAncestry(missing);
        PairFiles.Atomic(path,Receipt(next.Hash,lane.Count==published.Count ? null : lane),durable:true);
        s.StorySnapshot=(next.Hash,lane,published,null);
        return true;
    }

    // Lobby and Continue queries share this snapshot. Only an append or HEAD
    // change invalidates it. Durability witnesses still reopen the files.
    internal static PairStoryLane Status(PairStore s,out PairStoryLane published)
    {
        var lane=Status(s,out published,out var missing);
        RequireAncestry(missing);
        return lane;
    }

    internal static PairStoryLane Status(PairStore s,out PairStoryLane published,out string? missing)
    {
        lock (s.StoryGate)
        {
            if (s.StorySnapshot is { } known && known.Head == s.Head?.Hash)
            { published = known.Published; missing=known.MissingHeader; return known.Lane; }
            var lane = Local(s,s.Head,out published,out missing);
            s.StorySnapshot = (s.Head?.Hash,lane,published,missing);
            return lane;
        }
    }

    public StoryCursor Append(StoryCursor parent, StoryFact fact)
    {
        lock (store.StoryGate)
        {
            Check();
            if (fact?.Player != Player || fact.Id?.CoopId != world) throw new InvalidDataException("Misaddressed pair story event");
            var lane = Status(store,out var published);
            int prior = Array.FindIndex(lane.Facts,f => f.Id == fact.Id);
            if (prior >= 0) return lane.Facts[prior] == fact ? lane.Cursor(prior+1) : throw new IOException("Conflicting pair story event");
            if (lane.Base is { } folded)
            {
                if (folded.Replay.Find(folded.Cursor,fact) is { } replay) return replay;
                bool reservation=fact.Id.Kind is StoryKind.Permit or StoryKind.EpisodePrepare;
                bool oldParent=parent.Number<lane.Offset;
                bool covered=folded.Replay.Links.Length/PairStoryReplay.Width==lane.Offset;
                var boundary=lane.Facts.FirstOrDefault()?.Id;
                bool laterAction=boundary!=null && boundary.CoopId==fact.Id.CoopId && boundary.Session==fact.Id.Session &&
                    boundary.Run==fact.Id.Run && boundary.Launch==fact.Id.Launch && boundary.Visit==fact.Id.Visit &&
                    fact.Id.Action>boundary.Action;
                bool possible=reservation ? !laterAction && folded.Replay.MayHaveReservation(fact) :
                    fact.Revision<=folded.RewardRevision;
                if (oldParent || possible)
                {
                    bool complete=covered;
                    if (!covered && store.ArchivedStoryCursor(fact,out complete) is { } original) return original;
                    if (oldParent || !reservation || !complete) throw new IOException("Pair story event precedes the retained confirmation");
                }
            }
            if (lane.Tip != parent) throw new IOException("Divergent pair story cursor");
            var next = lane with { Facts = [..lane.Facts,fact] };
            next.Validate(store.Identity,store.Identity.Local);
            var baseHash = store.Head?.Hash;
            var data = Receipt(baseHash,next);
            var path = ReceiptPath(Directory.CreateDirectory(DirectoryFor(store)).FullName,baseHash);
            store.Checkpoint?.Invoke("before-story-receipt");
        PairFiles.Atomic(path,data,durable:true);
            store.HasLocalStory = true;
            store.ResolvedStoryAnchor = baseHash;
            store.StorySnapshot = (baseHash,next,published,null);
            store.Checkpoint?.Invoke("after-story-receipt");
            return next.Tip;
        }
    }

    public StoryHistory Read()
    {
        lock (store.StoryGate)
        {
            Check();
            var lane = Local(store,store.Head,out _);
            var saved = store.VerifiedStory is { } v && v.Head == store.Head?.Hash ? v.Cursor : StoryCursor.Empty;
            return new(lane.Tip,saved,lane.Facts,lane.Base is {Terminal:true} b ? b.World : null);
        }
    }

    public StoryHistory Checkpoint()
    {
        lock (store.StoryGate)
        {
            Check();
            var head = store.ReopenStoryHead();
            var lane = Local(store,head,out var published);
            if (head != null)
            {
                Materialize(store,head,lane,codec);
                store.VerifiedStory = (head.Hash,published.Tip);
            }
            return new(lane.Tip,published.Tip,lane.Facts,lane.Base is {Terminal:true} b ? b.World : null);
        }
    }

    // The virtual file has the same factoring as a PAIR hero: one shared native
    // base plus an addressed projection. Only this local cache can be replaced
    // offline. It cannot publish a world, confirm a peer or advance HEAD.
    internal static byte[] Materialize(PairStore s, PairRevision head, PairStoryLane lane, IStoryImageCodec codec,
        bool requireCacheReadback=true)
    {
        var image = head.Files[PairStore.World];
        var saved = PairStoryData.From(head);
        if (lane.Facts.Length == 0 && saved == null) return image;
        var basis = codec.Inspect(image);
        if (saved != null && (saved.Basis != basis || codec is V35StoryImage && V35StoryImage.ContainsRun(image) != head.Manifest.HasRun))
            throw new InvalidDataException("Pair native story preimage differs from generation");
        var target = lane.Project(basis,head.Manifest.CoopId);
        var path = Path.Combine(s.Root,"story-" + s.Identity.Local.HeroFile[..^5] + ".dat");
        var marker = path + ".json";
        var cursor = lane.Tip;
        if (File.Exists(marker) && File.Exists(path))
        {
            try
            {
                var previous = PairFiles.Decode<Projection>(PairFiles.Read(marker,1024));
                if (previous.Head == head.Hash && previous.Cursor == cursor)
                {
                    var verified = PairFiles.Read(path,PairStore.WorldLimit);
                    if (PairFiles.Hash(verified) == previous.Image && codec.Inspect(verified) == target) return verified;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or EndOfStreamException) { }
        }
        var projected = PairStoryData.ProjectChecked(image,basis,target,codec);
        try
        {
            s.Checkpoint?.Invoke("before-story-replace");
            PairFiles.Atomic(path,projected);
            s.Checkpoint?.Invoke("after-story-replace");
            var reopened = PairFiles.Read(path,PairStore.WorldLimit);
            if (!reopened.AsSpan().SequenceEqual(projected) || codec.Inspect(reopened) != target)
                throw new InvalidDataException("Pair story fields failed cold readback");
            PairFiles.Atomic(marker,JsonSerializer.SerializeToUtf8Bytes(new Projection(head.Hash,cursor,PairFiles.Hash(reopened))));
            return reopened;
        }
        catch (IOException ex) when (!requireCacheReadback &&
            ex.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027))
        {
            // ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL. The world and receipts
            // were reopened from disk. Native reads can use their checked
            // projection in memory. A SAVED witness still requires readback.
            return projected;
        }
    }
}
