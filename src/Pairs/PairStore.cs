using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TwinCells.Pairs;

internal sealed record PairSummary(string Level, int Seed, int Run, int BossCells, bool CustomMode, string SavedUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int CoopDifficulty = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int CoopMode = 0)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Collections.Immutable.ImmutableDictionary<long,string>? LootOrigins { get; init; }
}
internal sealed record PairFile(string Name, int Size, string Sha256);
internal enum PairExtensionKind { SharedLoot = 1, Story = 2 }
internal sealed record PairExtension(PairExtensionKind Kind, int Revision);
internal sealed record PairSharedLoot([property: JsonPropertyName("mode")] int Mode,
    [property: JsonPropertyName("rev")] int Rev, [property: JsonPropertyName("bank")] long Bank);
internal sealed record PairManifest(int Format, int WorldProjection, string Game, string PairKey, string CoopId, long Generation,
    string? Parent, bool HasRun, PairSummary Summary, PairFile[] Files, string? ConfirmedDraft = null, WorldDrop[]? Drops = null,
    string? MergeParent = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PairExtension[]? Extensions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SelectedStoryParent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PairFile? CompactStory = null)
{
    // The retired previews used either a revision-1 file or CompactStory.
    // Their optional bytes are outside the current PAIR payload on both ends.
    internal IEnumerable<PairFile> Components => Files.Where(f => f.Name != PairStore.PreviewStory);
    internal PairFile? StoryFile => Files.FirstOrDefault(f => f.Name == PairStore.Story);
    internal bool HasStoryDescriptor => CompactStory != null || Extensions?.Any(e => e.Kind == PairExtensionKind.Story) == true;
}
// This receipt belongs to WAITING only. It never becomes a fourth field of the
// extension, a personal hero in the draft manifest, or a component of HEAD.
internal sealed record PairLootProof(Guid Cut, string PeerHash);
internal sealed record PairRevision(string Hash, PairManifest Manifest, byte[] Header, Dictionary<string, byte[]> Files)
{
    internal PairLootProof? Proof { get; init; }
}
internal enum PairChoice { Same, Local, Incoming, Conflict }

// One instance owns one operating-system lease. Only committed tickets participate in recovery.
// Incoming ancestors and losing forks may have valid objects, but can never become HEAD by directory order.
internal sealed partial class PairStore : IDisposable
{
    internal const string World = "user_0.dat", Custom = "customGameData_0.json", SharedLoot = "mode-sharedloot.json";
    internal const int WorldLimit = 32 * 1024 * 1024, CustomLimit = 256 * 1024, HeroLimit = 2 * 1024 * 1024;
    internal const int SharedLootLimit = 4 * 1024;
    internal const string Modded = "user_0.modded.json";
    internal const int ModdedLimit = 1024 * 1024;
    internal const string Story = "story-v2.json", PreviewStory = "story-v1.json";
    private const int StoryRevision = 2;
    internal const int StoryLaneLimit = 2 * 1024 * 1024, StoryLimit = 2 * StoryLaneLimit + 8192;
    internal readonly object StoryGate = new();
    internal bool Closed { get; private set; }
    internal volatile bool HasLocalStory;
    // Only the current lease can vouch that this on-disk carry covers its entire known spine.
    internal string? ResolvedStoryAnchor;
    internal (string? Head, PairStoryLane Lane, PairStoryLane Published, string? MissingHeader)? StorySnapshot;
    internal (string Head, TwinCells.Story.StoryCursor Cursor)? VerifiedStory;
    private volatile string? verifiedPayload;
    private const int SharedLootRevision = 1;
    internal const int HeaderLimit = 256 * 1024;
    private readonly FileStream lease;
    private readonly string objects, history, pending, rejected;
    private readonly string game;
    internal readonly PairIdentity Identity;
    internal bool StoryPreview { get; init; } = TwinCells.Story.StoryProtocol.Enabled;
    internal string Root { get; }
    // Local guide state. Never part of a generation, HEAD or pair exchange.
    internal const string GreetingMarkerName = "greeted";
    internal string GreetingMarkerPath => Path.Combine(Root, GreetingMarkerName);
    internal static void MarkGreeted(string path) => PairFiles.Atomic(path, new byte[] { 1 });

    // Local notice survives a return to title or a cold reopen, including when an
    // older waiting draft is confirmed after the failed attempt. Never part of HEAD.
    private long refusedUtcTicks;
    internal void RememberRefusal()
    {
        long ticks = DateTime.UtcNow.Ticks;
        Interlocked.Exchange(ref refusedUtcTicks,ticks);
        PairFiles.Atomic(Path.Combine(Root,"last-refusal"),BitConverter.GetBytes(ticks));
    }
    internal bool RefusedAfter(PairManifest? head) =>
        Interlocked.Read(ref refusedUtcTicks) > (head == null ? 0 :
            DateTimeOffset.ParseExact(head.Summary.SavedUtc,"O",CultureInfo.InvariantCulture).UtcTicks);
    internal PairRevision? Head { get; private set; }
    internal bool NeedsRepair => Head == null && (File.Exists(Path.Combine(Root,"HEAD")) ||
        Directory.EnumerateFiles(rejected).Any() || Directory.EnumerateFiles(history).Any(p=>!File.Exists(Path.Combine(pending,Path.GetFileName(p)))));
    private long serial;
    // Filesystem fault injection at actual transaction boundaries, unused by the game.
    internal Action<string>? Checkpoint { get; set; }
    static partial void DiskStep(string operation, string path);

    internal PairStore(string saveRoot, PairIdentity identity, string gameCompatibility)
        : this(saveRoot,identity,gameCompatibility,PairHistoryLimits.Default) { }

    internal PairStore(string saveRoot, PairIdentity identity, string gameCompatibility, PairHistoryLimits limits)
    {
        if (!Path.IsPathFullyQualified(saveRoot) || string.IsNullOrWhiteSpace(gameCompatibility))
            throw new InvalidDataException("Missing pair save root or game compatibility");
        Limits = limits;
        Limits.Validate();
        Identity = identity;
        game = gameCompatibility;
        Root = Path.Combine(VersionedRoot(saveRoot), identity.Key);
        Directory.CreateDirectory(Root);
        lease = PairFiles.Lock(Path.Combine(Root, "pair.lock"));
        try
        {
            objects = Folder("generations"); history = Folder("history");
            pending = Folder("pending"); rejected = Folder("rejected");
            HasLocalStory = PairStoryStore.HasLocal(this);
            Head = Recover();
            var refusal = Path.Combine(Root,"last-refusal");
            if (File.Exists(refusal))
            {
                try { var bytes=PairFiles.Read(refusal,sizeof(long)); if (bytes.Length==sizeof(long)) refusedUtcTicks=BitConverter.ToInt64(bytes); }
                catch (IOException) { /* Optional display state. HEAD remains authoritative. */ }
                catch (InvalidDataException) { }
            }
            RecoverInterruptedLoad();
        }
        catch { lease.Dispose(); throw; }
    }

    internal static string VersionedRoot(string saveRoot) => Path.Combine(saveRoot, "TwinCells", "Pairs", "v1");

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(Root, name)).FullName;

    // DCCM v35 bypasses tool.File for this one file. Only the lease owner prepares
    // the working copy. A previous write (including a torn one) is never a load source.
    internal string StageModded(byte[]? checkpoint)
    {
        var path = Path.Combine(Folder("active"), Modded);
        if (checkpoint == null) File.Delete(path);
        else PairFiles.Atomic(path,checkpoint);
        return path;
    }
    public void Dispose() { lock (StoryGate) { Closed = true; lease.Dispose(); } }

    internal static bool IsRules(string name) => name == Custom || (name.StartsWith("customGameData_0_customPreset_",StringComparison.Ordinal) &&
        name.EndsWith(".json",StringComparison.Ordinal) && int.TryParse(name.AsSpan(30,name.Length-35),
            NumberStyles.None,CultureInfo.InvariantCulture,out var preset) && name == Preset(preset));

    internal static string Preset(int number) => "customGameData_0_customPreset_" + number.ToString(CultureInfo.InvariantCulture) + ".json";

    private int Limit(string name) => name switch {
        World => WorldLimit, Modded => ModdedLimit, SharedLoot => SharedLootLimit, Story or PreviewStory => StoryLimit, _ when IsRules(name) => CustomLimit,
        _ when name == Identity.Local.HeroFile || name == Identity.Peer.HeroFile => HeroLimit,
        _ => throw new InvalidDataException("Unexpected pair component")
    };

    private PairManifest Header(string hash, byte[] header, bool draft = false)
    {
        if (!PairFiles.IsHash(hash) || header.Length > Limits.ManifestBytes || PairFiles.Hash(header) != hash)
            throw new InvalidDataException("Pair manifest digest mismatch");
        if (!draft && Head is { } current && current.Hash == hash) return current.Manifest;
        var m = PairFiles.Decode<PairManifest>(header);
        var extensions = m.Extensions ?? [];
        if (extensions.Length > 2 || extensions.Any(e => e is not
            ({ Kind: PairExtensionKind.SharedLoot, Revision: SharedLootRevision } or { Kind: PairExtensionKind.Story, Revision: 1 or StoryRevision })) ||
            extensions.DistinctBy(e => e.Kind).Count() != extensions.Length ||
            (m.SelectedStoryParent != null && (m.MergeParent == null || m.SelectedStoryParent != m.Parent && m.SelectedStoryParent != m.MergeParent)))
            throw new InvalidDataException("Invalid pair extension descriptor");
        if (m.Format != 1 || m.WorldProjection is not (1 or 2) || m.Game != game || m.PairKey != Identity.Key ||
            (m.ConfirmedDraft != null && (draft || !PairFiles.IsHash(m.ConfirmedDraft))) ||
            !Guid.TryParseExact(m.CoopId, "N", out var id) || id == Guid.Empty || m.Generation < 1 ||
            (m.Generation == 1 ? m.Parent != null : !PairFiles.IsHash(m.Parent)) ||
            (m.MergeParent != null && (m.Generation < 2 || !PairFiles.IsHash(m.MergeParent) || m.MergeParent == m.Parent || draft)) ||
            m.Summary == null || m.Summary.Level == null || m.Summary.Level.Length > 256 ||
            m.Summary.BossCells is < 0 or > 5 ||
            m.Summary.CoopDifficulty is < 0 or > 3 || m.Summary.CoopMode is < 0 or > 1 ||
            !DateTimeOffset.TryParseExact(m.Summary.SavedUtc, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            m.Files == null || m.Files.Length < (draft ? 2 : 3) ||
            m.Files.Length > 35 + extensions.Length + (m.Files.Any(f => f?.Name == Modded) ? 1 : 0))
            throw new InvalidDataException("Invalid pair manifest");
        if (m.Summary.LootOrigins is { } origins && (m.Summary.CoopMode != 1 || origins.Count > 4096 ||
            origins.Values.Any(p => !TwinCells.Modes.SharedLoot.LootSpawn.ValidProducer(p))))
            throw new InvalidDataException("Invalid equipment provenance");
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (m.CompactStory != null && (m.CompactStory.Name != PreviewStory || extensions.Any(e => e.Kind == PairExtensionKind.Story)))
            throw new InvalidDataException("Invalid compact story descriptor");
        foreach (var f in m.Files)
            if (f == null || string.IsNullOrEmpty(f.Name) || !names.Add(f.Name) || f.Size < 1 || f.Size > Limit(f.Name) || !PairFiles.IsHash(f.Sha256))
                throw new InvalidDataException("Invalid pair component descriptor");
        if (names.Contains(SharedLoot) != extensions.Any(e => e.Kind == PairExtensionKind.SharedLoot) ||
            names.Contains(PreviewStory) != extensions.Contains(new PairExtension(PairExtensionKind.Story,1)) ||
            names.Contains(Story) != extensions.Contains(new PairExtension(PairExtensionKind.Story,StoryRevision)))
            throw new InvalidDataException("Pair extension declaration disagrees with files");
        var heroes = (names.Contains(Identity.Local.HeroFile) ? 1 : 0) + (names.Contains(Identity.Peer.HeroFile) ? 1 : 0);
        if (!names.Contains(World) || heroes != (draft ? 1 : 2))
            throw new InvalidDataException("Incomplete pair generation");
        var tickets = new HashSet<(string,DeathReward,Guid)>();
        foreach (var d in m.Drops ?? [])
            if (d == null || (d.Owner != Identity.Local.Value && d.Owner != Identity.Peer.Value) ||
                !Enum.IsDefined(d.Kind) || d.Ticket == Guid.Empty || !tickets.Add((d.Owner,d.Kind,d.Ticket)) ||
                d.Level == null || d.Level.Length > 256 || d.Amount <= 0 ||
                (d.Kind == DeathReward.Item ? string.IsNullOrEmpty(d.Item) || d.Item.Length > 256 || d.Amount != 1 : d.Item != null))
                throw new InvalidDataException("Invalid pair drop receipt");
        return m;
    }

    private PairRevision Verify(string hash, byte[] header, Func<PairFile,byte[]> read, bool draft = false)
    {
        var m = Header(hash, header, draft);
        // Durability witnesses still reopen and hash every component. An
        // identical digest has the same hero, rules and story interpretation.
        bool known = !draft && (hash == verifiedPayload || hash == Head?.Hash);
        var files = new Dictionary<string,byte[]>(StringComparer.Ordinal);
        foreach (var f in m.Components)
        {
            var bytes = read(f);
            if (bytes.Length != f.Size || PairFiles.Hash(bytes) != f.Sha256) throw new InvalidDataException("Pair component digest mismatch");
            files.Add(f.Name, bytes);
            if (known) continue;
            if (f.Name == Modded) {
                using var json = JsonDocument.Parse(bytes);
                if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid DCCM modded save");
            }
            if (IsRules(f.Name)) { using var json = JsonDocument.Parse(bytes);
                if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid Custom Mode rules"); }
            if (f.Name == SharedLoot)
            {
                var loot = PairFiles.Decode<PairSharedLoot>(bytes);
                if (loot.Mode != (int)PairExtensionKind.SharedLoot || loot.Rev < 0 || loot.Bank < 0)
                    throw new InvalidDataException("Invalid shared loot extension");
            }
            if (f.Name == Identity.Local.HeroFile || f.Name == Identity.Peer.HeroFile)
            {
                var hero=HeroRecord.Read(bytes, f.Name == Identity.Local.HeroFile ? Identity.Local : Identity.Peer);
                if (m.HasRun != (hero.Fields != null) || (!m.HasRun && m.StoryFile != null && hero.Profile == null))
                    throw new InvalidDataException("Hero confirmation disagrees with saved run");
            }
        }
        if (!known && files.TryGetValue(Story,out var data)) PairFiles.Decode<PairStoryData>(data).Verify(Identity,m,files);
        if (!draft) verifiedPayload = hash;
        return new(hash, m, header, files);
    }

    // Import remains backwards compatible with the QA history. Play is stricter.
    internal static bool Playable(PairRevision? head, out PairSharedLoot? loot)
    {
        loot = null;
        if (head?.Manifest is not { HasRun:true } m) return false;
        // Story has its own optional descriptor. Check only the loot extension here.
        var descriptors = m.Extensions ?? [];
        if (descriptors.Any(e => e is not ({ Kind:PairExtensionKind.SharedLoot, Revision:SharedLootRevision } or
            { Kind:PairExtensionKind.Story, Revision:1 or StoryRevision })) ||
            descriptors.Count(e => e.Kind == PairExtensionKind.Story) > 1) return false;
        int lootCount = descriptors.Count(e => e.Kind == PairExtensionKind.SharedLoot);
        bool present = head.Files.TryGetValue(SharedLoot,out var bytes);
        if (m.Summary.CoopMode == 0)
            return !present && lootCount == 0 && !m.Files.Any(f => f.Name == SharedLoot);
        if (m.Summary.CoopMode != 1 || !present || bytes is not { Length: > 0 and <= SharedLootLimit } ||
            lootCount != 1 ||
            m.Files.Count(f => f.Name == SharedLoot) != 1) return false;
        var file = m.Files.First(f => f.Name == SharedLoot);
        if (bytes.Length != file.Size || PairFiles.Hash(bytes) != file.Sha256) return false;
        try
        {
            // Required constructor arguments reject omissions. Reject duplicate and
            // unknown properties too, including a second spelling via JSON escaping.
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.EnumerateObject().Count() != 3) return false;
            var saved = PairFiles.Decode<PairSharedLoot>(bytes);
            if (!ValidLoot(saved)) return false;
            loot = saved;
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static bool ValidLoot(PairSharedLoot? value) => value is
        { Mode:1, Rev:>0, Bank:>=0 and <= TwinCells.Modes.SharedLoot.LootLedger.MaxMoney };

    internal PairRevision Read(string hash)
    {
        if (!PairFiles.IsHash(hash)) throw new InvalidDataException("Invalid revision address");
        var dir = Path.Combine(objects, hash);
        return Verify(hash, PairFiles.Read(Path.Combine(dir,"manifest.json"), Limits.ManifestBytes),
            f => PairFiles.Read(Path.Combine(dir, f.Name), f.Size));
    }

    private static bool Ticket(string name, out long number, out string hash)
    {
        number = 0; hash = "";
        if (name.Length != 85 || name[20] != '-' ||
            !long.TryParse(name.AsSpan(0,20), NumberStyles.None, CultureInfo.InvariantCulture, out number) || number < 1)
            return false;
        hash = name[21..];
        return PairFiles.IsHash(hash);
    }

    // An intact story ticket can depend on a loose parent header on a
    // newly paired PC. Hold its ancestry check open until the peer repairs
    // that cache. ReopenStoryHead still requires the actual parent bytes.
    private PairRevision? deferredAncestry;
    internal string? RequiredParent()
    {
        if (deferredAncestry is not { } r || r.Hash != Head?.Hash) return null;
        foreach (var parent in Parents(r.Manifest)) if (!HasHeader(parent)) return parent;
        ValidateParents(r.Manifest);
        CheckStoryParent(r);
        deferredAncestry = null;
        return null;
    }

    private PairRevision? Committed(string ticket)
    {
        if (!Ticket(ticket, out _, out var hash) || !File.Exists(Path.Combine(history, ticket)) ||
            File.Exists(Path.Combine(pending, ticket)) || File.Exists(Path.Combine(rejected, ticket)) ||
            File.Exists(Path.Combine(rejected, hash))) return null;
        try
        {
            var r = Read(hash);
            if (r.Files.ContainsKey(Story) || r.Manifest.Parent is { } parent && HasHeader(parent) && ReadHeader(parent).StoryFile != null)
            {
                foreach (var ancestor in Parents(r.Manifest))
                    if (!HasHeader(ancestor)) { deferredAncestry = r; return r; }
                ValidateParents(r.Manifest);
                CheckStoryParent(r);
            }
            return r;
        }
        catch (Exception ex) when (CorruptObject(ex)) { Quarantine(hash); return null; }
    }

    private static bool CorruptObject(Exception ex) => ex is InvalidDataException or JsonException or
        FormatException or FileNotFoundException or DirectoryNotFoundException or EndOfStreamException;
    private void Quarantine(string hash)
    {
        // Retiring an object can open a hole anywhere under a certified tip.
        if (File.Exists(PrefixPath)) File.Delete(PrefixPath);
        verifiedPrefix = null;
        // Retire old publication tickets before moving the object. Re-importing the same
        // address cannot make an old HEAD or a fallback ticket publish the replacement.
        foreach (var path in Directory.EnumerateFiles(history,"*-" + hash))
            PairFiles.Atomic(Path.Combine(rejected,Path.GetFileName(path)), Encoding.ASCII.GetBytes(hash));
        var source = Path.Combine(objects,hash);
        if (Directory.Exists(source))
            PairFiles.Move(source,Path.Combine(Folder("quarantine"),hash + "-" + Guid.NewGuid().ToString("N")));
    }

    private static bool Damaged(Exception ex) => ex is IOException or InvalidDataException or JsonException or FormatException;

    private PairRevision? Recover()
    {
        var tickets = Directory.GetFiles(history).Select(Path.GetFileName).OfType<string>()
            .OrderDescending(StringComparer.Ordinal).ToArray();
        foreach (var t in tickets) if (Ticket(t, out var n, out _)) { serial = n; break; }
        // A process can die after reserving a ticket but before creating its history entry.
        // Skip that serial on retry, even when re-publishing the same imported manifest hash.
        foreach (var path in Directory.EnumerateFiles(pending))
            if (Ticket(Path.GetFileName(path), out var reserved, out _)) serial = Math.Max(serial, reserved);
        var pointer = Path.Combine(Root,"HEAD");
        try { var current = Committed(Encoding.ASCII.GetString(PairFiles.Read(pointer, 128))); if (current != null) return current; }
        catch (Exception ex) when (Damaged(ex)) { }
        foreach (var t in tickets)
        {
            PairRevision? candidate;
            try { candidate = Committed(t); }
            catch (Exception ex) when (Damaged(ex)) { continue; }
            if (candidate == null) continue;
            PairFiles.Atomic(pointer, Encoding.ASCII.GetBytes(t),durable:true);
            PairFiles.Barrier(pointer);
            return candidate;
        }
        // No loadable tip. Keep the evidence and lease so the peer can repair it.
        return null;
    }

    private PairRevision MakeRevision(string coopId, bool hasRun, PairSummary summary, Dictionary<string,byte[]> files,
        bool draft, string? confirmedDraft, WorldDrop[]? drops)
    {
        if (NeedsRepair)
            throw new InvalidOperationException("Pair history needs a verified peer copy");
        var entries = files.OrderBy(k => k.Key, StringComparer.Ordinal)
            .Select(k => new PairFile(k.Key,k.Value.Length,PairFiles.Hash(k.Value))).ToArray();
        var extensions = new List<PairExtension>();
        if (files.ContainsKey(SharedLoot)) extensions.Add(new(PairExtensionKind.SharedLoot,SharedLootRevision));
        if (files.ContainsKey(Story))
        {
            extensions.Add(new(PairExtensionKind.Story,StoryRevision));
            if (Head != null) ReopenStoryHead();
        }
        if (Head?.Files.ContainsKey(Story) == true && !files.ContainsKey(Story))
            throw new InvalidDataException("Pair checkpoint would discard story progress");
        var manifest = new PairManifest(1, 2, game, Identity.Key, coopId, checked((Head?.Manifest.Generation ?? 0)+1),
            Head?.Hash, hasRun, summary, entries, confirmedDraft, drops,
            Extensions: extensions.Count == 0 ? null : extensions.ToArray());
        var header = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var result = Verify(PairFiles.Hash(header), header, f => files[f.Name], draft);
        if (files.ContainsKey(Story)) CheckStoryParent(result);
        return result;
    }

    internal PairRevision Commit(string coopId, bool hasRun, PairSummary summary, Dictionary<string,byte[]> files, string? confirmedDraft = null, WorldDrop[]? drops = null)
    {
        var revision = MakeRevision(coopId, hasRun, summary, files, false, confirmedDraft,drops);
        Stage(revision);
        Publish(revision);
        return revision;
    }

    private string DraftPointer => Path.Combine(Root,"WAITING");
    private void PublishDraft(string hash)
    {
        PairFiles.Atomic(DraftPointer,Encoding.ASCII.GetBytes(hash),durable:true);
        PairFiles.Barrier(DraftPointer);
    }
    private string EarlierPointer => Path.Combine(Root,"PREVIOUS");
    private string? EarlierHash() => File.Exists(EarlierPointer) ? Encoding.ASCII.GetString(PairFiles.Read(EarlierPointer,64)) : null;
    private int draftRecoveryNotice;
    // Stays set while this store is open, so every lobby rebuild keeps the recovery notice visible.
    internal bool DraftRecovered => Volatile.Read(ref draftRecoveryNotice) != 0;

    private PairRevision ReadDraft(string hash)
    {
        if (!PairFiles.IsHash(hash)) throw new InvalidDataException("Invalid waiting generation address");
        var dir = Path.Combine(Root,"drafts",hash);
        var draft = Verify(hash, PairFiles.Read(Path.Combine(dir,"manifest.json"),Limits.ManifestBytes),
            f => PairFiles.Read(Path.Combine(dir,f.Name), f.Size), true);
        if (!draft.Files.ContainsKey(SharedLoot)) return draft;
        var proof = PairFiles.Decode<PairLootProof>(PairFiles.Read(Path.Combine(dir,"loot-cut.json"),256));
        if (proof.Cut == Guid.Empty || !PairFiles.IsHash(proof.PeerHash)) throw new InvalidDataException("Invalid loot save receipt");
        return draft with { Proof = proof };
    }

    internal PairRevision? Waiting()
    {
        string? hash = null;
        try
        {
            hash = Encoding.ASCII.GetString(PairFiles.Read(DraftPointer,64));
            if (Head?.Manifest.ConfirmedDraft != hash)
            {
                // A keep-aside interrupted between its two renames already holds this draft: finish it, pointer last.
                if (InterruptedAside(hash) is { } kept) return FinishAside(hash,kept);
                return ReadDraft(hash);
            }
        }
        catch (FileNotFoundException) when (hash == null) { return null; }
        catch (Exception ex) when (CorruptObject(ex))
        {
            var evidence = Directory.CreateDirectory(Path.Combine(Folder("quarantine"), "waiting-" + Guid.NewGuid().ToString("N")));
            if (PairFiles.IsHash(hash))
            {
                try { PairFiles.Move(Path.Combine(Root, "drafts", hash!), Path.Combine(evidence.FullName, hash!)); }
                catch (DirectoryNotFoundException) { } // The pointer is still evidence if its draft is missing.
                catch (FileNotFoundException) { }
            }
            // Before G1 a verified earlier draft can still be challenged. Never publish it here.
            PairRevision? candidate = null;
            if (Head == null && !NeedsRepair)
            {
                try
                {
                    var earlier = EarlierHash();
                    if (earlier != hash && PairFiles.IsHash(earlier))
                    {
                        var previous = ReadDraft(earlier!);
                        if (previous.Manifest.Parent == null) candidate = previous;
                    }
                }
                catch (Exception damaged) when (CorruptObject(damaged)) { candidate = null; }
            }
            // Retire the pointer last. An interruption leaves recovery repeatable.
            var pointer = Path.Combine(evidence.FullName, "WAITING");
            if (candidate == null) PairFiles.Move(DraftPointer, pointer);
            else
            {
                File.Copy(DraftPointer, pointer);
                PublishDraft(candidate.Hash);
            }
            if (File.Exists(EarlierPointer)) PairFiles.Move(EarlierPointer, Path.Combine(evidence.FullName, "PREVIOUS"));
            Interlocked.Exchange(ref draftRecoveryNotice, 1);
            return candidate;
        }
        FinishDraft(hash);
        return null;
    }

    internal PairRevision SaveDraft(string world, bool hasRun, PairSummary summary, Dictionary<string,byte[]> files, WorldDrop[] drops, PairLootProof? proof = null)
    {
        var revision = MakeRevision(world,hasRun,summary,files,true,null,drops);
        var previous = File.Exists(DraftPointer) ? Encoding.ASCII.GetString(PairFiles.Read(DraftPointer,64)) : null;
        Stage(revision,true);
        if (proof != null)
        {
            PairFiles.Atomic(Path.Combine(Root,"drafts",revision.Hash,"loot-cut.json"),JsonSerializer.SerializeToUtf8Bytes(proof));
            revision = revision with { Proof = proof };
        }
        Checkpoint?.Invoke("before-waiting");
        var oldEarlier=EarlierHash();
        if (previous!=revision.Hash && PairFiles.IsHash(previous))
            PairFiles.Atomic(EarlierPointer,Encoding.ASCII.GetBytes(previous!));
        PublishDraft(revision.Hash);
        Checkpoint?.Invoke("after-waiting");
        if (previous!=revision.Hash && oldEarlier!=previous && oldEarlier!=revision.Hash) RemoveDraftObject(oldEarlier);
        return revision;
    }

    private void RemoveDraftObject(string? hash)
    {
        if (!PairFiles.IsHash(hash)) return;
        var dir = Path.Combine(Root,"drafts",hash!);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir,true);
            DiskStep("remove-draft",dir);
        }
    }

    internal void FinishDraft(string hash)
    {
        if (!File.Exists(DraftPointer) || Encoding.ASCII.GetString(PairFiles.Read(DraftPointer,64)) != hash) return;
        File.Delete(DraftPointer);
        DiskStep("delete",DraftPointer);
        RemoveDraftObject(hash);
        var earlier=EarlierHash();
        File.Delete(EarlierPointer);
        DiskStep("delete",EarlierPointer);
        if (earlier!=hash) RemoveDraftObject(earlier);
    }

    private string AsideRoot => Path.Combine(Root,"aside");

    // A waiting save that the partner cannot attest moves, whole, to aside/<utc>-<hash>/ and HEAD stays the last
    // confirmed generation. The draft moves first and the pointer last. An interruption between the two (a crash, or
    // a failed second rename) leaves the draft listed here; a retry, or Waiting() at the next open (with or without a
    // HEAD), finishes it by moving the pointer. Nothing is deleted.
    internal PairRevision? SetAside(string hash)
    {
        if (!PairFiles.IsHash(hash) || !File.Exists(DraftPointer) || Encoding.ASCII.GetString(PairFiles.Read(DraftPointer,64)) != hash)
            throw new InvalidOperationException("Waiting checkpoint changed");
        var kept = InterruptedAside(hash);
        if (kept == null)
        {
            ReadDraft(hash);
            kept = Directory.CreateDirectory(Path.Combine(AsideRoot,
                DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'",CultureInfo.InvariantCulture) + "-" + hash)).FullName;
            PairFiles.Move(Path.Combine(Root,"drafts",hash), Path.Combine(kept,"draft"));
            Checkpoint?.Invoke("aside-before-pointer");
        }
        return FinishAside(hash,kept);
    }

    // Called only for a draft the owner explicitly kept aside (including an
    // interrupted rename). A preceding draft still needs its own fresh challenge.
    private PairRevision? FinishAside(string hash,string kept)
    {
        var earlier=EarlierHash();
        PairRevision? candidate=null;
        if (earlier!=hash && PairFiles.IsHash(earlier))
        {
            try
            {
                var previous=ReadDraft(earlier!);
                var current=Header(hash,PairFiles.Read(Path.Combine(kept,"draft","manifest.json"),Limits.ManifestBytes),true);
                var m=previous.Manifest;
                if (m.Parent==Head?.Hash && current.Parent==m.Parent && m.Generation==current.Generation &&
                    m.CoopId==current.CoopId && m.HasRun==current.HasRun && m.Summary.Run==current.Summary.Run &&
                    m.Summary.Seed==current.Summary.Seed) candidate=previous;
            }
            catch(Exception ex) when (CorruptObject(ex)) { }
        }
        if (candidate==null) PairFiles.Move(DraftPointer,Path.Combine(kept,"WAITING"),true);
        else
        {
            PairFiles.Atomic(Path.Combine(kept,"WAITING"),Encoding.ASCII.GetBytes(hash),durable:true);
            PublishDraft(candidate.Hash);
        }
        File.Delete(EarlierPointer);
        return candidate;
    }

    // The kept folder of a keep-aside that moved this draft but not yet its pointer (its own draft folder is gone).
    private string? InterruptedAside(string? hash)
    {
        if (!PairFiles.IsHash(hash) || Directory.Exists(Path.Combine(Root,"drafts",hash!)) || !Directory.Exists(AsideRoot)) return null;
        foreach (var dir in Directory.EnumerateDirectories(AsideRoot, "*-" + hash))
            if (Directory.Exists(Path.Combine(dir,"draft"))) return dir;
        return null;
    }

    // Saves kept aside, newest first (header data only).
    internal IReadOnlyList<PairManifest> AsideDrafts()
    {
        if (!Directory.Exists(AsideRoot)) return [];
        var kept = new List<(string Name, PairManifest Manifest)>();
        foreach (var dir in Directory.EnumerateDirectories(AsideRoot))
        {
            var name = Path.GetFileName(dir);
            var hash = name.Length > 65 ? name[^64..] : "";
            try { kept.Add((name, Header(hash, PairFiles.Read(Path.Combine(dir,"draft","manifest.json"), Limits.ManifestBytes), true))); }
            catch (Exception ex) when (CorruptObject(ex) || ex is IOException) { }
        }
        return kept.OrderByDescending(k => k.Name, StringComparer.Ordinal).Select(k => k.Manifest).ToArray();
    }

    private void Stage(PairRevision revision, bool draft = false, bool incoming = false)
    {
        var destination = Path.Combine(draft ? Folder("drafts") : objects, revision.Hash);
        if (Directory.Exists(destination))
        {
            if (draft) { ReadDraft(revision.Hash); return; }
            try { Read(revision.Hash); return; }
            catch (Exception ex) when (CorruptObject(ex)) { Quarantine(revision.Hash); }
        }
        var dir = Folder("stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            DiskStep("mkdir",dir);
            foreach (var entry in revision.Files) { Checkpoint?.Invoke(draft ? "draft-component" : "component"); PairFiles.WriteNew(Path.Combine(dir,entry.Key),entry.Value); }
            // A received object can be reused on reconnect before it has any
            // ticket. Drain its components before the directory becomes visible:
            // the object manifest takes precedence over the loose header.
            PairFiles.WriteNew(Path.Combine(dir,"manifest.json"),revision.Header,durable:incoming);
            PairFiles.Move(dir,destination);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir,true); }
    }

    private void Publish(PairRevision revision)
    {
        if (File.Exists(Path.Combine(rejected, revision.Hash))) throw new InvalidDataException("Quarantined generation");
        var ticket = checked(++serial).ToString("D20",CultureInfo.InvariantCulture) + "-" + revision.Hash;
        var name = Path.Combine(pending,ticket);
        var bytes = Encoding.ASCII.GetBytes(ticket);
        PairFiles.WriteNew(name,bytes,durable:true);
        Checkpoint?.Invoke("after-reservation");
        // Pending already excludes this ticket from recovery. On Windows
        // submit history underneath that guard, then drain the same device
        // with the carry's explicit flush before either rename. A retry can
        // reuse a complete carry and must then drain history itself.
        var entry = Path.Combine(history,ticket);
        bool share = HasLocalStory && OperatingSystem.IsWindows();
        PairFiles.WriteNew(entry,bytes,durable:!share);
        Checkpoint?.Invoke("before-head");
        lock (StoryGate)
        {
            bool carried = PairStoryStore.CarryPending(this,revision);
            if (share && !carried) PairFiles.Barrier(entry);
            Checkpoint?.Invoke("before-head-rename");
            var pointer = Path.Combine(Root,"HEAD");
            PairFiles.Move(name,pointer,true);
            PairFiles.Barrier(pointer);
            Head = revision;
            ResolvedStoryAnchor = HasLocalStory ? revision.Hash : null;
        }
        // An existing preview archive advances through locally published story checkpoints too.
        // A legacy genesis is the one ancestor whose closure can be verified in a single read.
        if ((StoryPreview || revision.Files.ContainsKey(Story) && File.Exists(PrefixPath)) && revision.Manifest.MergeParent == null)
        {
            var parent = revision.Manifest.Parent;
            if (parent == VerifiedPrefix || revision.Manifest.Generation == 2 && parent != null &&
                HasHeader(parent) && ReadHeader(parent).Generation == 1) CoverPrefix(revision.Hash);
        }
        Checkpoint?.Invoke("after-head");
    }

    private bool DescendsFrom(PairRevision newer, PairRevision older)
    {
        return Descends(newer.Hash, older.Hash, older.Manifest.Generation);
    }

    internal PairRevision? ReopenStoryHead()
    {
        if (Head == null && !NeedsRepair) return null;
        var ticket = Encoding.ASCII.GetString(PairFiles.Read(Path.Combine(Root,"HEAD"),128));
        if (!Ticket(ticket,out _,out var hash) || hash != Head?.Hash || !File.Exists(Path.Combine(history,ticket)) ||
            File.Exists(Path.Combine(pending,ticket)) || File.Exists(Path.Combine(rejected,ticket)))
            throw new InvalidDataException("Unpublished pair story generation");
        var r = Read(hash);
        ValidateParents(r.Manifest);
        return r;
    }

    // Merge ancestry proves descent for HEAD selection. Only the voted payload's
    // spine can additionally supply unpublished personal receipts.
    internal IEnumerable<string?> SelectedStoryBranch(string? hash,bool followVotes=false,Action<string,long>? missing=null)
    {
        long? childGeneration = null;
        while (true)
        {
            yield return hash;
            if (hash == null) yield break;
            if (!HasHeader(hash)) { missing?.Invoke(hash,childGeneration ?? long.MaxValue); yield break; }
            var m = ReadHeader(hash);
            if (m.Generation >= childGeneration) throw new InvalidDataException("Invalid pair story ancestry");
            childGeneration = m.Generation;
            if (m.MergeParent != null)
            {
                // A live writer must rebind after any vote. Personal receipts follow
                // the chosen world across as many earlier votes as it contains.
                if (!followVotes || VotedParent(m,missing) is not { } voted) yield break;
                hash = voted;
            }
            else hash = m.Parent;
        }
    }
    internal bool OnSelectedStoryBranch(string? hash) => Head?.Hash == hash || SelectedStoryBranch(Head?.Hash).Contains(hash);

    internal PairManifest ReadHeader(string hash) => Header(hash, HeaderBytes(hash));

    // Part 2 can stage fully received objects oldest first, then reconcile the peer's advertised tip once.
    internal PairRevision Import(string hash, byte[] header, IReadOnlyDictionary<string,byte[]> files)
    {
        var r = Verify(hash,header,f => files.TryGetValue(f.Name,out var bytes) ? bytes : throw new InvalidDataException("Missing incoming component"));
        if (files.Count != r.Files.Count) throw new InvalidDataException("Extra incoming component");
        ValidateParents(r.Manifest);
        CheckStoryParent(r);
        Stage(r,incoming:true);
        // Imports and header-only repairs satisfy the same outstanding proof.
        lock (StoryGate) HeaderAvailable(hash);
        // An older store may have left a hash-wide native-load rejection. Preserve it
        // as evidence and retire its tickets before explicitly admitting these bytes.
        var oldRejection = Path.Combine(rejected,hash);
        if (File.Exists(oldRejection))
        {
            foreach (var path in Directory.EnumerateFiles(history,"*-" + hash))
                PairFiles.Atomic(Path.Combine(rejected,Path.GetFileName(path)), Encoding.ASCII.GetBytes(hash));
            PairFiles.Move(oldRejection,Path.Combine(Folder("quarantine"),hash + "-marker-" + Guid.NewGuid().ToString("N")));
        }
        return r;
    }

    // Equal heads return before any component is read or hashed. The caller may pass a copy it verified already.
    internal PairChoice Reconcile(string? remoteHash, PairRevision? verified = null)
    {
        var local = Head;
        if (remoteHash == null) return local == null ? PairChoice.Same : PairChoice.Local;
        if (local?.Hash == remoteHash) return PairChoice.Same;
        var incoming = verified?.Hash == remoteHash ? verified : Read(remoteHash);
        if (local == null || DescendsFrom(incoming, local)) { Publish(incoming); return PairChoice.Incoming; }
        if (DescendsFrom(local, incoming)) return PairChoice.Local;
        var tips = new[]{local.Hash, incoming.Hash}.Order(StringComparer.Ordinal).ToArray();
        var file = Path.Combine(Folder("conflicts"),string.Join("-",tips)+".json");
        if (!File.Exists(file)) PairFiles.Atomic(file,JsonSerializer.SerializeToUtf8Bytes(tips),false);
        return PairChoice.Conflict;
    }

    // The first earned receipt can precede the first story-bearing manifest.
    // An empty seal or a receipt on a losing branch does not protect this HEAD.
    private bool KeepInterruptedLoad(PairRevision head)
    {
        if (head.Manifest.HasStoryDescriptor || !HasLocalStory) return head.Manifest.HasStoryDescriptor;
        var lane=PairStoryStore.Status(this,out _,out var missing);
        return lane.Count > 0 || missing != null;
    }

    // The v1 checkpoint is shared. Only Beta 1 owns "loading": on rollback it
    // would reject a checkpoint on the very first interrupted Continue.
    internal void ArmLoad()
    {
        var head = Head ?? throw new InvalidDataException("Pair has no checkpoint");
        if (!KeepInterruptedLoad(head))
            PairFiles.Atomic(Path.Combine(Root,"loading-v2"),Encoding.ASCII.GetBytes(head.Hash),durable:true);
    }
    internal void FinishLoad()
    {
        File.Delete(Path.Combine(Root,"loading-v2"));
        File.Delete(Path.Combine(Root,"load-retry"));
    }

    private string? ReadLoadMarker(string path)
    {
        if (!File.Exists(path)) return null;
        string? hash;
        try { hash = Encoding.ASCII.GetString(PairFiles.Read(path,64)); }
        catch (Exception ex) when (PairFiles.Torn(ex)) { hash = null; }
        if (PairFiles.IsHash(hash)) return hash;
        PairFiles.QuarantineFile(Root,path,Path.GetFileName(path));
        return null;
    }

    internal void RecoverInterruptedLoad()
    {
        string legacy = Path.Combine(Root,"loading"), marker = Path.Combine(Root,"loading-v2");
        string? old = ReadLoadMarker(legacy), current = ReadLoadMarker(marker);
        if (old != null && current != null && old != current)
            throw new InvalidDataException("Conflicting pair load markers");
        if ((old ?? current) is not { } hash) return;
        if (Head is not { } head || hash != head.Hash)
        {
            if (current != null) PairFiles.QuarantineFile(Root,marker,"loading-v2");
            if (old != null) PairFiles.QuarantineFile(Root,legacy,"loading");
            return;
        }
        // A marker can predate the first receipt, or survive from an earlier
        // writer. Decide against the recovered generation and its own journal.
        if (!KeepInterruptedLoad(head))
        {
            string retry = Path.Combine(Root,"load-retry");
            if (old != null)
            {
                // Never promote a legacy marker to an armed v2 load. A crash there
                // could pair it with an earlier retry and reject a good HEAD.
                // Drain a duplicate first, while legacy still forces migration.
                if (current != null)
                {
                    PairFiles.Move(marker,retry,true);
                    PairFiles.Barrier(retry);
                }
                PairFiles.Move(legacy,retry,true);
                PairFiles.Barrier(retry);
                return;
            }
            // Only a second armed load of this HEAD can retire it.
            if (ReadLoadMarker(retry) != hash)
            {
                PairFiles.Move(marker,retry,true);
                return;
            }
            Quarantine(hash);
            Head = Recover();
        }
        if (old != null) File.Delete(legacy);
        FinishLoad();
    }
}
