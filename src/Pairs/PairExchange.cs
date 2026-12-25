using System.Globalization;
using System.Text.Json;
using TwinCells.Difficulty;
using TwinCells.Modes.SharedLoot;

namespace TwinCells.Pairs;

internal enum PairCopy { Identity, Checking, Receiving, Sending, Waiting, Fork, Ready, Error }
// Pending is this PC's own unconfirmed save and PeerPending the partner's. Unattested: the partner holds no personal
// record for the waiting save, so only keeping it aside can unblock the pair. Aside counts saves kept aside.
// Earlier is the older save that the host can return to, once the shared one has failed to load twice.
internal sealed record PairView(PairCopy Status, string? Partner = null, PairManifest? Local = null, PairManifest? Other = null,
    string? LocalHash = null, string? OtherHash = null, bool Pending = false, string? Vote = null, string? Detail = null,
    bool PeerPending = false, bool Unattested = false, string? PartnerVote = null, int Aside = 0, PairManifest? AsideLatest = null,
    bool StoryPending = false, PairManifest? Earlier = null, int AsideStep = 0, int AsideSteps = 0);

// Exactly one worker drives this protocol per physical connection. It only ever opens the store
// returned for that connection's proven identities. Save payloads are pulled, one chunk at a time.
internal sealed partial class PairExchange : IDisposable
{
    private readonly PairProof proof;
    private readonly Func<PairIdentity,PairSession> bind;
    private readonly Action<string> send;
    private readonly bool host;
    private readonly Action<PairView> notify;
    private readonly Action<PairConfirmation, Action<HeroRecord?>> capture;
    private readonly Action<string,bool> launch;
    private readonly Action<PairSession> release;
    private PairSession? pair;
    private PairStore Store => pair!.Store;
    private string? remote, announced, acknowledged, sentAck;
    private bool peerPending, peerSafe, remoteHeadSeen, worldAdmitted;
    private volatile bool playPending;
    internal bool PlayPending => playPending;
    internal Func<DifficultyOptions?>? LaunchOptions;
    private string? playHeadRevision;
    private int playOptionsRevision;
    private bool playResume;
    internal bool PlaysSharedLoot { get; private set; }
    private volatile bool safe = true;
    private string boundary = "lobby", peerBoundary = "";
    private volatile bool playing;
    internal bool Playing => playing;
    internal volatile bool PartnerLeft; // his EXIT of this PLAY has arrived, and this PC can still be in the world
    internal Action? WorldChanged;
    internal Action? ExitRequested;
    internal Action? LoadRefused;
    internal Action<string>? PauseRestart;
    internal Action? ReleaseRestart;
    internal Action<string>? Observe;
    private string? restartBoundary;
    internal Func<string,bool>? BoundaryActive;
    private bool MayTransfer => safe && peerSafe && boundary == peerBoundary && (BoundaryActive?.Invoke(boundary) ?? true);
    private volatile PairView view = new(PairCopy.Identity);
    private string? playId, ownVote, remoteVote, forkTip;
    private volatile string? acceptedWorld;
    private PairManifest? forkManifest;
    private string? servingKind, servingRevision;
    private byte[]? serving;
    private bool requestedAddressOffers, peerRequestedAddressOffers;
    private readonly HashSet<string> allowedHeaders = new();
    private readonly HashSet<string> historySeen = new();
    private readonly Stack<string> history = new();
    private readonly List<PairManifest> expanded = new();
    private int historyBytes;
    private PairManifest? incomingManifest;
    private PairRevision? checkedIncoming;
    private bool parentLookup, rangeLookup, archiving, limitedArchive;
    private string? coveredLocal;
    private string? archivedTip, lookupChild;
    private readonly Dictionary<string,string> archiveChildren = new();
    private string? missingComparisonHeader;
    private string? pendingVote;
    private readonly HashSet<string> skippedHeaders = new();
    private string? unavailableHeader;
    private readonly HashSet<string> overCredit = new();
    private string? receivingKind, receivingRevision;
    private PairPartial? partial;
    private int total = -1;
    private PairConfirmation? requested, answering, receivingHero, unattested, refused;
    private byte[]? answer;
    private int aside, keptInRow; // keptInRow: since the window opened, for the step count of the lobby page
    private PairManifest? asideLatest;
    internal Action<Action> Post = action => action();
    internal Action<Action> OnStoryThread = action => action();
    private string? checkingStory;
    private readonly HashSet<string> checkedStory = new();
    internal PairView View => view;
    internal bool WorldAdmitted => Volatile.Read(ref worldAdmitted);
    // For the lobby page. The partner has closed his window, or has not opened it again since the run this PC has left.
    internal bool PartnerInWorld => pair != null && !playing && !peerSafe && peerBoundary.Length != 0;
    internal bool OwnsStoryWorld(string? key, string world) =>
        key != null && proof.Players?.Key == key && acceptedWorld == world;
    internal bool IsSafe => safe;
    internal long SentBytes { get; private set; }
    internal long ReceivedBytes { get; private set; }
    internal int ResumeOffset { get; private set; }
    private const string Empty = "-";

    internal PairExchange(bool host, PairProof proof, Func<PairIdentity,PairSession> bind, Action<string> send,
        Action<PairView> notify, Action<PairConfirmation,Action<HeroRecord?>> capture, Action<string,bool> launch,
        Action<PairSession>? release = null)
    {
        this.host = host; this.proof = proof; this.bind = bind; this.send = send;
        this.notify = notify; this.capture = capture; this.launch = launch;
        this.release = release ?? (session => session.Dispose());
    }

    // The view of a bound session that has no running exchange (partner gone, nothing connected yet).
    internal static PairView Idle(PairSession? session)
    {
        if (session == null) return new(PairCopy.Identity);
        var tip = session.Store.Head;
        var kept = session.Store.AsideDrafts();
        return new(PairCopy.Identity, Local: tip?.Manifest, LocalHash: tip?.Hash, Pending: session.HasPending,
            Aside: kept.Count, AsideLatest: kept.Count == 0 ? null : kept[0], StoryPending:session.StoryPending);
    }

    internal void Start() => send(proof.Id);
    internal void CloseBoundary() => safe = false;
    internal void Boundary(bool open, string name = "lobby")
    {
        var was = boundary;
        boundary = name; safe = open;
        // A barrier whose window closed without a release is abandoned; a later hold starts a new one.
        if (!open && was == restartBoundary) restartBoundary = null;
        // A new window gives a partner that could not attest the waiting save one more question.
        if (open) { unattested = null; keptInRow = 0; }
        Observe?.Invoke($"boundary={(open ? name : "closed")} tx={SentBytes} rx={ReceivedBytes}");
        if (pair == null) return;
        Emit("SAFE", pair.Revision, open ? boundary : "-");
        if (open) Refresh();
    }

    private string Line(string tag, string? revision, params string[] args)
    {
        var line = string.Join('|', new[] { "PAIR_" + tag, proof.Connection!, proof.Players!.Key, revision ?? Empty }.Concat(args));
        return line.Length > PairWire.MaxLine ? throw PairWire.Bad() : line;
    }
    private void Emit(string tag, string? revision, params string[] args) => send(Line(tag, revision, args));

    // EXIT of the PLAY that ends here. A world that this PC refused to load has nothing for the partner to save.
    private string ExitLine() => playResume && pair?.NativeLoadFailed == true && pair.CoopId is { } world
        ? Line("EXIT", announced, "load-refused", world) : Line("EXIT", announced);

    private void Status(PairCopy status, string? detail = null)
    {
        var tip = pair?.Store.Head;
        if (status == PairCopy.Fork) detail = missingComparisonHeader;
        var snapshot = new PairView(status, proof.Players?.Peer.Value, tip?.Manifest, forkManifest, tip?.Hash, forkTip,
            pair?.HasPending == true, ownVote, detail, peerPending, unattested != null || (refused != null && peerPending),
            remoteVote, aside, asideLatest, pair?.StoryPending == true, EarlierRun(tip),
            unattested == null ? 0 : keptInRow+1, unattested == null ? 0 : keptInRow+1+Store.WaitingBehind());
        // The lobby is rebuilt only when something it shows changed, not once per pulled header.
        if (snapshot == view) return;
        Observe?.Invoke($"state={status} generation={tip?.Manifest.Generation ?? 0} head={tip?.Hash[..12] ?? Empty} tx={SentBytes} rx={ReceivedBytes}");
        view = snapshot;
        notify(snapshot);
    }

    // Reading an older generation hashes its files, so look once per HEAD. A refusal is counted before the
    // connection that shows it exists.
    private (string? Head,PairManifest? Manifest) earlierRun;
    private PairManifest? EarlierRun(PairRevision? tip)
    {
        if (tip == null || playing) return null;
        if (earlierRun.Head != tip.Hash) earlierRun = (tip.Hash,Store.EarlierRun()?.Manifest);
        return earlierRun.Manifest;
    }

    // A running co-op world stays admitted: both players agreed on it before launch, and only the
    // save exchange stops. The host's later saves stay WAITING on disk until the pair meets again.
    internal void Fail(string why)
    {
        if (!playing) Volatile.Write(ref worldAdmitted, false);
        Status(PairCopy.Error, why);
    }

    // The worker is gone and its world has ended: nothing may keep the lobby open to world traffic.
    // Returns the EXIT that this exchange can no longer send itself.
    internal string? Abandon()
    {
        bool wasPlaying = playing;
        playing = false; Volatile.Write(ref worldAdmitted, false);
        return wasPlaying ? ExitLine() : null;
    }

    // The worker has stopped with the partner's EXIT unread. EXIT needs neither the store nor the worker's state, and
    // nothing else tells the world on this PC that he is at the title.
    internal void ReadLastExit(string line)
    {
        if (!playing || PartnerLeft) return;
        try { Receive(line); }
        catch (InvalidDataException ex) { Observe?.Invoke("late exit ignored: " + ex.Message); }
    }

    private void Advertise()
    {
        string tip = pair!.Revision ?? Empty;
        if (announced != tip)
        {
            announced = tip; acknowledged = sentAck = null; forkTip = ownVote = remoteVote = null; forkManifest = null;
            missingComparisonHeader = pendingVote = coveredLocal = null;
            serving = null; allowedHeaders.Clear();
            if (tip != Empty) allowedHeaders.Add(tip);
        }
        Emit("HEAD", tip, pair.HasPending ? "1" : "0", Store.NeedsRepair ? "1" : "0");
    }

    internal void Receive(string line)
    {
        var f = PairWire.Fields(line);
        if (f[0] == "PAIR_ID") { send(proof.Identify(f)); return; }
        if (f[0] == "PAIR_PROOF" && pair == null)
        {
            proof.Accept(f);
            pair = bind(proof.Players!);
            CountAside();
            Status(PairCopy.Checking);
            // Older peers ignore BEGIN for a kind they are not receiving.
            if (Store.StoryPreview)
            {
                Emit("BEGIN",null,"parents","0","0");
                Emit("BEGIN",null,"header-range","0","0");
            }
            Emit("SAFE", pair.Revision, safe ? boundary : "-"); Advertise(); return;
        }
        if (pair == null || f[1] != proof.Connection || f[2] != pair.Players.Key) return;
        string rev = f[3] == Empty ? Empty : PairWire.Hash(f[3]);
        // His game runs and has told how his load ended, whatever this PC does with the line.
        if (f[0] == "PAIR_EXIT") pair.PartnerLoadEnded();
        switch (f[0])
        {
            case "PAIR_HEAD" when f.Length == 6:
                bool pending = Flag(f[4]), repair = Flag(f[5]);
                // A repeated advertisement redelivers a lost ACK without sending
                // the generation again. An ACK itself never solicits another ACK.
                if (rev != Empty && remoteHeadSeen && remote == rev && sentAck == rev && announced == rev &&
                    pair.Revision == rev && MayTransfer && Store.Head is { } head)
                {
                    bool story=head.Files.ContainsKey(PairStore.Story);
                    if (story) Store.ReopenStoryHead();
                    // The peer can own the only receipt on an ordinary voted
                    // tip. Its lost merge ACK also needs to be repeatable.
                    if (story || head.Manifest.MergeParent != null) Emit("ACK",rev);
                }
                if (!remoteHeadSeen || remote != rev)
                {
                    ClearIncoming(); historySeen.Clear(); history.Clear(); expanded.Clear(); historyBytes = 0;
                    unavailableHeader = pendingVote = lookupChild = null; incomingManifest = null; checkedIncoming = null; archiving = false;
                    archiveChildren.Clear(); CancelRange(); archivedTip = coveredLocal = null; limitedArchive = false;
                    missingComparisonHeader = null; skippedHeaders.Clear();
                    if (rev != Empty && rev != pair.Revision) history.Push(rev);
                    forkTip = ownVote = remoteVote = null; forkManifest = null;
                    remote = rev; sentAck = null;
                }
                remoteHeadSeen = true; peerPending = pending;
                if (!pending) refused = null;
                if (rev == Empty && pair.Revision == null && (repair || Store.NeedsRepair))
                { Status(PairCopy.Error, "Both peers lack a recoverable generation"); return; }
                Advance(); return;
            case "PAIR_SAFE" when f.Length == 5:
                if (f[4].Length > 80) throw PairWire.Bad();
                peerBoundary = f[4]; peerSafe = peerBoundary != "-";
                ResumeTransfer();
                return;
            case "PAIR_WANT" when f.Length == 6:
                if (MayTransfer) Serve(rev, f[4], PairWire.Number(f[5], TransferLimit(f[4])));
                return;
            case "PAIR_BEGIN" when f.Length == 7 && rev == Empty && f[4] == "address-header" && f[5] == "0" && f[6] == "0":
                peerRequestedAddressOffers = !Store.StoryPreview; return;
            case "PAIR_BEGIN" when f.Length == 7 && f[4] == "address-header" && !Store.StoryPreview:
                if (f[5] == remote && f[6] == "0" && MayTransfer && Expected(rev,"header"))
                    Emit("ADDRESS",rev,remote!,Decimal(partial!.Offset));
                return;
            case "PAIR_ADDRESS" when f.Length == 6 && !Store.StoryPreview:
                if (MayTransfer && f[4] == announced) Serve(rev,"header",PairWire.Number(f[5],Store.Limits.ManifestBytes),addressed:true);
                return;
            case "PAIR_BEGIN" when f.Length == 7 && rev == Empty && f[4] == "header-range" && f[5] == "0" && f[6] == "0":
                rangeLookup = Store.StoryPreview; return;
            case "PAIR_RANGE" when f.Length == 10 && rangeLookup:
                if (MayTransfer && rev == announced) ServeRange(f);
                return;
            case "PAIR_RANGE_DATA" when f.Length == 7 && rangeLookup:
                if (MayTransfer && RangeMatches(rev,f[4])) ReceiveRangeData(f);
                return;
            case "PAIR_RANGE_END" when f.Length == 6 && rangeLookup:
                if (MayTransfer && RangeMatches(rev,f[4])) FinishRange(f[5]);
                return;
            case "PAIR_PARENTS" when f.Length == 5 && Store.StoryPreview:
                if (!MayTransfer || rev != announced) return;
                var child = PairWire.Hash(f[4]);
                if (!Store.HasHeader(child)) Emit("PARENT",rev,child,"?");
                else
                {
                    var m = Store.ReadHeader(child);
                    Emit("PARENT",rev,child,OfferParent(m.Parent),OfferParent(m.MergeParent));
                }
                return;
            case "PAIR_PARENT" when f.Length is 6 or 7 && Store.StoryPreview:
                if (!MayTransfer || rev != remote || f[4] != lookupChild || !history.TryPeek(out var wanted)) return;
                var offered = Store.ReadHeader(lookupChild!);
                lookupChild = null;
                if (f.Length == 6)
                {
                    if (f[5] != "?") throw PairWire.Bad();
                    // This PC bridges an edge the supplier lacks. Ask by digest:
                    // the supplier can still have the parent in its pair store.
                    BeginPull("header",wanted); return;
                }
                KeepOfferedParent(offered.Parent,f[5]);
                KeepOfferedParent(offered.MergeParent,f[6]);
                if (!skippedHeaders.Contains(wanted) && !Store.HasHeader(wanted)) { BeginPull("header",wanted); return; }
                Advance(); return;
            case "PAIR_BEGIN" when f.Length == 7 && rev == Empty && f[4] == "parents" && f[5] == "0" && f[6] == "0":
                parentLookup = Store.StoryPreview; return;
            // A 102 reader ignores an unsolicited BEGIN of an unknown kind.
            // A current reader consumes only a refusal for its outstanding hash and tip.
            case "PAIR_BEGIN" when f.Length == 7 && f[4] == "missing-header" && f[6] == "0":
            case "PAIR_NOHEADER" when f.Length == 5:
                if (!Expected(rev,"header") || (f.Length == 5 ? f[4] : f[5]) != remote) return;
                partial!.Clear(); ClearIncoming();
                if (OptionalHeader(rev))
                {
                    skippedHeaders.Add(rev);
                    if (!archiving) history.Pop(); // Only a peer's explicit refusal retires this optional request.
                    Advance(); return;
                }
                unavailableHeader = rev;
                Fail($"Partner cannot supply checkpoint header {rev}. Reconnect with a copy that has this history.");
                return;
            case "PAIR_BEGIN" when f.Length == 7:
                if (!Expected(rev, f[4])) return;
                int size = PairWire.Number(f[5], TransferLimit(f[4]));
                if (size == 0 || (f[4] == "save" && size != Store.ReadHeader(rev).Components.Sum(e => e.Size)) ||
                    (total != -1 && total != size)) throw PairWire.Bad();
                if (PairWire.Number(f[6], size) == partial!.Offset)
                {
                    if (Store.StoryPreview && f[4] == "header" && partial.Offset < size &&
                        (ReceivedHeaders >= Store.Limits.ReceivedEntries || size-partial.Offset > Store.Limits.HistoryBytes-ReceivedHistoryBytes))
                    {
                        overCredit.Add(rev);
                        ClearIncoming();
                        if (archiving) { limitedArchive = true; skippedHeaders.Add(rev); Advance(); }
                        else { unavailableHeader = rev; Fail("Pair header allowance exhausted. Reconnect to resume verified headers."); }
                        return;
                    }
                    total = size;
                }
                return;
            case "PAIR_CHUNK" when f.Length == 8:
                if (!Expected(rev, f[4]) || !MayTransfer) return;
                var pos = PairWire.Number(f[5], TransferLimit(f[4]));
                if (pos < partial!.Offset) return;
                var data = PairWire.Bytes(f[7], PairWire.Chunk);
                if (Store.StoryPreview && f[4] == "header") ReceiveAllowance(data.Length,pos + data.Length == total ? 1 : 0);
                partial.Append(pos, total, PairWire.Hash(f[6]), data, receivingKind is "header" or "save" ? StageIncoming : null);
                ReceivedBytes += data.Length;
                Pull(); return;
            case "PAIR_END" when f.Length == 6:
                if (!Expected(rev, f[4]) || !MayTransfer) return;
                if (total != PairWire.Number(f[5], TransferLimit(f[4]))) throw PairWire.Bad();
                Complete(rev, f[4]); return;
            case "PAIR_ACK" when f.Length == 4:
                if (rev == announced && rev == (pair.Revision ?? Empty))
                { acknowledged = rev; Ready(); }
                return;
            case "PAIR_CONFLICT" when f.Length == 6:
                if (rev != announced || f[4] != remote || (f[5] != rev && f[5] != remote)) return;
                remoteVote = f[5]; Status(view.Status); TryMerge(); return;
            case "PAIR_ASK" when f.Length == 5:
                var question = PairFiles.Decode<PairConfirmation>(PairWire.Bytes(f[4], 2048));
                if (question.Draft != rev || question.Challenge == Guid.Empty || !Guid.TryParseExact(question.World, "N", out _) ||
                    (question.StoryAgreement == null ? question.StoryParent != null : !PairFiles.IsHash(question.StoryAgreement) ||
                        (question.Generation == 1 ? question.StoryParent != null : !PairFiles.IsHash(question.StoryParent))) ||
                    question.Generation < 1 || question.Summary == null ||
                    (question.Author != pair.Players.Peer.Value && question.Author != pair.Players.Local.Value)) throw PairWire.Bad();
                // A host answers a partner's reopened save only in the lobby. A copy this PC already holds is stale.
                // A receiver still pulling earlier generations answers at once: the personal record belongs to the
                // moment of the partner's save, and its delivery waits for a transfer window.
                if ((host && (!peerPending || playing)) || question.Generation <= (Store.Head?.Manifest.Generation ?? 0)) return;
                Answer(question); return;
            case "PAIR_NOHERO" when f.Length == 5:
                if (requested is { } asked && asked.Draft == rev && f[4] == asked.Challenge.ToString("N"))
                {
                    unattested = asked;
                    // Keep both possible drafts (entry and follow-to-title) intact. Never
                    // graft a body with world references from the previous floor onto either.
                    if (!playing && PartnerLeft && arrival is { } a && asked.World == a.World &&
                        asked.Author == pair.Players.Local.Value && asked.HasRun && asked.Summary.CoopMode == 0 &&
                        asked.Summary.Level == a.Level) SetAside();
                    Status(view.Status);
                }
                return;
            case "PAIR_HERO" when f.Length == 6:
                // Outside a transfer window this only tells that the partner has stored his answer for that save.
                pair.PartnerAnswered(rev);
                if (requested?.Draft != rev || f[4] != requested.Challenge.ToString("N") || partial != null) return;
                if (MayTransfer) { receivingHero = requested; BeginPull("hero", PairWire.Hash(f[5])); }
                return;
            case "PAIR_HOLD" when f.Length == 5:
                if (!Guid.TryParseExact(f[4], "N", out _)) throw PairWire.Bad();
                // A hold that arrives after this PC left the run, or for another copy, is late: ignore it.
                if (host || !playing || (rev != announced && rev != remote)) return;
                // A newer hold replaces a barrier that timed out without a release.
                restartBoundary = "restart-" + f[4]; PauseRestart?.Invoke(restartBoundary); return;
            case "PAIR_RELEASE" when f.Length == 5:
                if (host || !playing || f[4] != restartBoundary) return;
                if (rev != announced || rev != remote || pair.HasPending || acknowledged != rev) throw PairWire.Bad();
                restartBoundary = null; safe = peerSafe = false; ReleaseRestart?.Invoke(); return;
            case "PAIR_EXIT" when f.Length == 6 && f[4] == "load-refused":
                if (playing && playResume && f[5] == pair.CoopId && (rev == announced || rev == remote))
                { if (!PartnerLeft) arrival = null; PartnerLeft = true; LoadRefused?.Invoke(); }
                return;
            case "PAIR_EXIT" when f.Length == 4:
                // EXIT names the sender's HEAD, which a PC that still lags it has seen advertised. It is the only way a
                // client leaves a pair world at save and quit, so a lagging copy follows too (its pull resumes at the title).
                if (playing && (rev == announced || rev == remote))
                {
                    if (!PartnerLeft && arrival is { } door && Environment.TickCount64 > door.Until) arrival = null;
                    PartnerLeft = true;
                    ExitRequested?.Invoke();
                }
                return;
            case "PAIR_PLAY" when f.Length == 7:
                if (host) return;
                bool resume = Flag(f[5]);
                // A copy that is no longer ready refuses the launch, so the host returns to the lobby state.
                if (playing || view.Status != PairCopy.Ready || rev != announced || peerPending || pair.HasPending ||
                    LaunchOptions?.Invoke() is not { } accepted || !MatchesOptionsRevision(f[6], accepted.Revision, accepted.ModeFor(resume)) ||
                    !AllowsLaunch(resume, accepted) || !AcceptPlay(rev, f[4], resume, accepted.ModeFor(resume) == 1 ? accepted.Revision : 0))
                { Emit("PLAY_NO", rev, f[4]); return; }
                PlaysSharedLoot = accepted.ModeFor(resume) == 1;
                playHeadRevision = rev;
                playResume = resume;
                playOptionsRevision = accepted.Revision;
                PartnerLeft = false;
                playing = true; safe = peerSafe = false;
                Emit("PLAY_ACK", rev, f[4], f[5], f[6]); return;
            case "PAIR_PLAY_NO" when f.Length == 5:
                if (host && playPending && rev == playHeadRevision && f[4] == playId)
                {
                    Observe?.Invoke("launch refused by partner");
                    SetPlayPending(false);
                }
                return;
            case "PAIR_PLAY_ACK" when f.Length == 7:
                if (!host || !playPending || f[4] != playId || rev != playHeadRevision) return;
                bool continuing = Flag(f[5]);
                // A receipt cannot switch the requested action or authorize a different options revision.
                if (rev != announced || continuing != playResume || LaunchOptions?.Invoke() is not { } current ||
                    current.Revision != playOptionsRevision || !MatchesOptionsRevision(f[6], playOptionsRevision, current.ModeFor(continuing)) ||
                    !AllowsLaunch(continuing, current) || !AcceptPlay(rev, f[4], continuing, current.ModeFor(continuing) == 1 ? current.Revision : 0))
                {
                    SetPlayPending(false);
                    Emit("EXIT", announced);
                    return;
                }
                PlaysSharedLoot = current.ModeFor(continuing) == 1;
                arrival = null;
                PartnerLeft = false;
                playing = true; safe = peerSafe = false;
                SetPlayPending(false);
                launch(f[4], continuing); return;
            default: throw PairWire.Bad();
        }
    }

    private static bool Flag(string flag) => flag switch { "1" => true, "0" => false, _ => throw PairWire.Bad() };

    // Only mode 1 negotiates the SL4 floor grammar. Earlier peers reject the suffix
    // through their existing revision check and reply PLAY_NO before entering the run.
    private const string LootGrammar = ".loot6";
    private static bool MatchesOptionsRevision(string field, int revision, int mode)
    {
        var number = field.AsSpan();
        if (mode == 1)
        {
            if (!number.EndsWith(LootGrammar, StringComparison.Ordinal)) return false;
            number = number[..^LootGrammar.Length];
        }
        return revision > 0 && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int received) && revision == received;
    }

    // PLAY already carries the revision. The acknowledged profile is immutable for that revision.
    internal bool MatchesPlay(bool resume, int revision) =>
        playing && resume == playResume && revision == playOptionsRevision &&
        (!resume || playHeadRevision == announced && playHeadRevision == Store.Head?.Hash && PairStore.Playable(Store.Head,out _));

    internal bool MatchesLaunchOptions(bool resume, int mode, int difficulty) =>
        LaunchOptions?.Invoke() is { } options && MatchesPlay(resume, options.Revision) && mode == options.ModeFor(resume) &&
        difficulty == (int)(resume ? options.ContinueLevel : options.Level);

    internal Func<int,bool>? CanStartLoot;

    private bool AllowsLaunch(bool resume, DifficultyOptions options) =>
        (options.ModeFor(resume) == 0 || CanStartLoot?.Invoke(options.ModeFor(resume)) == true) &&
        (!resume || (Store.Head is { Manifest:var manifest } head && head.Hash == announced &&
            PairStore.Playable(head,out _) &&
            manifest.Summary.CoopMode == options.ContinueMode &&
            CoopDifficultyRules.ResolveLevel(DifficultySource.ContinuePair, (CoopDifficulty)manifest.Summary.CoopDifficulty) ==
            options.ContinueLevel));

    private bool AcceptPlay(string revision, string world, bool resume, int optionsRevision)
    {
        try { pair!.AcceptPlay(revision, world, resume, optionsRevision); }
        catch (InvalidOperationException ex) { Observe?.Invoke("launch agreement changed: " + ex.Message); return false; }

        if (acceptedWorld != world)
        {
            WorldChanged?.Invoke();
            acceptedWorld = world;
        }
        return true;
    }

    private void Ready()
    {
        if (sentAck != announced || acknowledged != announced || remote != announced || !remoteHeadSeen) return;
        if (pair!.HasPending || peerPending) { Status(PairCopy.Waiting); Challenge(); return; }
        Volatile.Write(ref worldAdmitted, true);
        Status(PairCopy.Ready);
        if (host && restartBoundary != null && boundary == restartBoundary && MayTransfer)
        {
            Emit("RELEASE", announced, restartBoundary);
            restartBoundary = null; safe = peerSafe = false;
            ReleaseRestart?.Invoke();
        }
    }

    internal void HoldRestart()
    {
        if (!host || !playing) throw PairWire.Bad();
        string id = Guid.NewGuid().ToString("N");
        // Replaces a barrier that timed out without a release.
        restartBoundary = "restart-" + id;
        Emit("HOLD", announced, id);
        PauseRestart?.Invoke(restartBoundary);
    }

    // Read the immutable staged bytes on the worker. Only detached native
    // field access goes to the game thread. Resume selection on the same worker.
    private bool VerifiedStory(string hash,PairManifest manifest)
    {
        if (manifest.StoryFile == null || checkedStory.Contains(hash)) return true;
        if (checkingStory == hash) return false;
        var disk = Store.Read(hash);
        Store.ValidateParents(manifest);
        checkingStory = hash;
        OnStoryThread(() => {
            Exception? failure = null;
            try { pair!.VerifyNativeStory(disk); }
            catch (Exception ex) { failure = ex; }
            Post(() => {
                if (checkingStory != hash) return;
                checkingStory = null;
                if (hash != remote && hash != announced) return;
                if (failure != null) throw new InvalidDataException("Pair story native readback failed",failure);
                if (checkedStory.Count >= 4) checkedStory.Clear();
                checkedStory.Add(hash);
                if (hash == remote && hash != announced) checkedIncoming = disk;
                Advance();
            });
        });
        return false;
    }

    // A targeted receipt proof is never optional, even when an earlier
    // archive or comparison walk reached the same address.
    private bool OptionalHeader(string hash) => history.TryPeek(out var top) && top == hash && (archiving ||
        incomingManifest is { } m && hash != remote && hash != m.Parent && hash != m.MergeParent);

    // Keep the 600674f walk, including the point at which the entry limit is
    // tested and the order in which the two parents are pushed.
    internal static string? NextInt6Header(Stack<string> work, HashSet<string> seen, string tip, long floor,
        PairHistoryLimits limits, Func<string,PairManifest?> read, Action<PairManifest> expand)
    {
        while (work.TryPeek(out var h))
        {
            if (seen.Count >= limits.WalkEntries) { work.Clear(); break; }
            if (seen.Contains(h)) { work.Pop(); continue; }
            if (read(h) is not { } manifest) return h;
            work.Pop(); seen.Add(h);
            if (h != tip && manifest.Generation <= floor) continue;
            expand(manifest);
            foreach (var parent in PairStore.Parents(manifest)) work.Push(parent);
        }
        return null;
    }

    // Only the archive walker stops at a certified prefix. Local reads consume
    // no network allowance, including when a peer bridges a hole in the store.
    internal static string? NextArchiveHeader(Stack<string> work, HashSet<string> seen, HashSet<string> refused,
        Func<string,bool> covered, Func<string,PairManifest?> read)
    {
        while (work.TryPeek(out var h))
        {
            if (covered(h) || seen.Contains(h) || refused.Contains(h)) { work.Pop(); continue; }
            if (read(h) is not { } manifest) return h;
            work.Pop(); seen.Add(h);
            foreach (var parent in PairStore.Parents(manifest)) work.Push(parent);
        }
        return null;
    }

    private PairManifest? ReadDelta(string hash)
    {
        if (Store.FindHeaderBytes(hash) is not { } bytes) return null;
        if (!Store.StoryPreview)
        {
            historyBytes = checked(historyBytes + bytes.Length);
            if (historyBytes > Store.Limits.HistoryBytes) throw PairWire.Bad();
        }
        var manifest = Store.ReadHeader(hash,bytes);
        if (hash == remote) incomingManifest = manifest;
        return manifest;
    }

    private bool WalkDelta()
    {
        // Preview needs the tip and direct parents for import. Its range walk
        // obtains the rest before comparison, even on a deep nonempty receiver.
        long floor = Store.Head?.Manifest.Generation ?? long.MaxValue;
        var missing = Store.StoryPreview
            ? NextDirectHeader(history,remote!,ReadDelta,expanded.Add)
            : NextInt6Header(history,historySeen,remote!,floor,Store.Limits,ReadDelta,expanded.Add);
        if (missing != null) { BeginPull("header",missing); return false; }
        foreach (var m in expanded)
            if (PairStore.Parents(m).All(Store.HasHeader)) Store.ValidateParents(m);
        expanded.Clear(); historySeen.Clear(); historyBytes = 0;
        return true;
    }

    internal static string? NextDirectHeader(Stack<string> work,string tip,Func<string,PairManifest?> read,Action<PairManifest> expand)
    {
        while (work.TryPeek(out var hash))
        {
            if (read(hash) is not { } manifest) return hash;
            work.Pop();
            if (hash != tip) continue;
            expand(manifest);
            foreach (var parent in PairStore.Parents(manifest)) work.Push(parent);
        }
        return null;
    }

    private PairManifest? ReadArchive(string hash)
    {
        if (Store.FindHeaderBytes(hash) is not { } bytes) return null;
        var manifest = Store.ReadHeader(hash,bytes);
        if (!rangeLookup && parentLookup)
        {
            archiveChildren.Remove(hash);
            foreach (var parent in PairStore.Parents(manifest)) archiveChildren[parent] = hash;
        }
        return manifest;
    }

    private bool CollectRelayHistory()
    {
        if (!Store.StoryPreview || remote == Empty || archivedTip == remote) return true;
        if (!archiving)
        {
            // A proven ancestor of our certified local HEAD is already covered.
            // Compare is needed for selection anyway. Reuse its result below.
            // After a local commit the peer can still advertise our formerly
            // equal HEAD. There was no delta to populate incomingManifest.
            if (Store.Head is { } head && head.Hash == Store.VerifiedPrefix &&
                (head.Manifest.Parent == remote || incomingManifest is { } older && older.Generation < head.Manifest.Generation) &&
                Store.Compare(remote!) == PairChoice.Local)
            { coveredLocal = remote; archivedTip = remote; return true; }
            archiving = true;
            history.Push(remote!);
        }
        var missing = NextArchiveHeader(history,historySeen,skippedHeaders,h => h == Store.VerifiedPrefix,ReadArchive);
        if (missing != null)
        {
            if (ReceivedHeaders >= Store.Limits.ReceivedEntries || ReceivedHistoryBytes >= Store.Limits.HistoryBytes)
            {
                limitedArchive = true;
                history.Clear();
            }
            else if (rangeLookup) { RequestRange(missing); return false; }
            else
            {
                if (parentLookup && archiveChildren.TryGetValue(missing,out lookupChild)) Emit("PARENTS",remote,lookupChild);
                else BeginPull("header",missing);
                return false;
            }
        }
        if (!limitedArchive && skippedHeaders.Count == 0)
        {
            // Older stores may have fallen behind. A completed walk of the sole
            // parent also covers our published child, just as in Publish.
            var local = Store.Head;
            Store.CoverPrefix(local != null && local.Manifest.MergeParent == null && local.Manifest.Parent == remote
                ? local.Hash : remote!);
        }
        archivedTip = remote; archiving = false;
        historySeen.Clear(); archiveChildren.Clear();
        return true;
    }

    private void Advance()
    {
        if (pair == null || !remoteHeadSeen || partial != null || lookupChild != null || rangeStart != null || !MayTransfer || unavailableHeader != null) return;
        if ((pair.Revision ?? Empty) != announced) Advertise();
        if (Store.RequiredParent() is { } parent) { BeginPull("header",parent); return; }
        if (archiving && !CollectRelayHistory()) return;
        if (remote == announced)
        {
            if (pair.RequiredStoryHeader is { } missing) { BeginPull("header",missing); return; }
            if (sentAck != announced)
            {
                if (Store.Head is { } current && !VerifiedStory(current.Hash,current.Manifest)) return;
                if (!pair.HasPending || pair.PendingChallenge == null) pair.Reconcile(remote == Empty ? null : remote);
                if (Store.Head?.Files.ContainsKey(PairStore.Story) == true) Store.ReopenStoryHead();
                sentAck = announced;
                Emit("ACK", announced);
            }
            Ready(); Challenge(); return;
        }
        if (remote == Empty) { Status(PairCopy.Sending); return; }
        if (!WalkDelta() || !CollectRelayHistory()) return;
        var choice = coveredLocal == remote ? PairChoice.Local : Store.Compare(remote!);
        if (choice == PairChoice.Local) { Status(PairCopy.Sending); return; }
        if (choice == PairChoice.Conflict && limitedArchive)
        {
            unavailableHeader = remote;
            Fail("Pair history comparison needs more headers. Reconnect to resume verified headers.");
            return;
        }
        if (!Store.HasObject(remote!)) { BeginPull("save", remote!); return; }
        if (!VerifiedStory(remote!,incomingManifest ?? Store.ReadHeader(remote!))) return;
        if (choice == PairChoice.Incoming && PairStoryStore.MissingFor(Store,remote!) is { } needed)
        { BeginPull("header",needed); return; }
        var result = pair.Reconcile(remote,checkedIncoming);
        checkedIncoming = null;
        if (result == PairChoice.Conflict)
        {
            forkTip = remote; forkManifest = Store.ReadHeader(remote!); Status(PairCopy.Fork);
            if (pendingVote is { } choiceToRetry) Vote(choiceToRetry); else TryMerge();
            return;
        }
        Advertise(); Advance();
    }

    private void BeginPull(string kind, string revision)
    {
        if (Store.StoryPreview && kind == "header" && (overCredit.Contains(revision) ||
            ReceivedHeaders >= Store.Limits.ReceivedEntries || ReceivedHistoryBytes >= Store.Limits.HistoryBytes))
        {
            unavailableHeader = revision;
            Fail("Pair header allowance exhausted. Reconnect to resume verified headers.");
            return;
        }
        receivingKind = kind; receivingRevision = revision;
        partial = new(Store.Root, kind, revision);
        ResumeOffset = Math.Max(ResumeOffset, partial.Offset);
        total = -1; Status(PairCopy.Receiving); Pull();
    }
    private void Pull()
    {
        if (!MayTransfer) return;
        if (!Store.StoryPreview && receivingKind == "header" && !requestedAddressOffers)
        {
            requestedAddressOffers = true;
            Emit("BEGIN",null,"address-header","0","0");
        }
        Emit("WANT", receivingRevision, receivingKind!, partial!.Offset.ToString(CultureInfo.InvariantCulture));
    }
    private void ResumeTransfer()
    {
        if (!MayTransfer) return;
        if (rangeStart != null) RequestRange(rangeStart); // A new ID invalidates a delayed response.
        else if (lookupChild != null) Emit("PARENTS",remote,lookupChild);
        else if (partial != null) Pull();
        else Advance();
    }
    private bool Expected(string revision, string kind) => partial != null && receivingKind == kind && receivingRevision == revision;
    private void ClearIncoming() { partial = null; total = -1; receivingKind = receivingRevision = null; }

    // Two inline manifests together fit a single bounded wire record. Larger
    // headers use the normal hash-checked, resumable transfer.
    private string OfferParent(string? hash)
    {
        if (hash == null || Store.FindHeaderBytes(hash) is not { } bytes || PairFiles.Hash(bytes) != hash) return "-";
        return bytes.Length <= PairWire.Chunk/2 ? Convert.ToBase64String(bytes) : "+";
    }

    private void KeepOfferedParent(string? hash,string value)
    {
        if (hash == null) return;
        if (value == "-") { if (!Store.HasHeader(hash)) skippedHeaders.Add(hash); }
        else if (value != "+")
        {
            var bytes = PairWire.Bytes(value,Math.Min(Store.Limits.ManifestBytes,PairWire.Chunk/2));
            ReceiveAllowance(bytes.Length,1);
            if (!Store.HasHeader(hash)) Store.KeepHeader(hash,bytes);
        }
    }

    private void ReportMissingHeader(string rev)
    {
        Emit("BEGIN",rev,"missing-header",announced ?? Empty,"0");
        missingComparisonHeader = rev;
        if (view.Status == PairCopy.Fork) Status(PairCopy.Fork);
    }

    private void Serve(string rev, string kind, int offset, bool addressed = false)
    {
        if (serving == null || servingRevision != rev || servingKind != kind)
        {
            switch (kind)
            {
                case "header" when !Store.StoryPreview && (allowedHeaders.Contains(rev) || Store.IsPublishedAncestor(rev)):
                    var ordinary = Store.FindHeaderBytes(rev);
                    if (ordinary == null || PairFiles.Hash(ordinary) != rev)
                    {
                        if (peerRequestedAddressOffers) ReportMissingHeader(rev);
                        return;
                    }
                    foreach (var parent in PairStore.Parents(Store.ReadHeader(rev,ordinary))) allowedHeaders.Add(parent);
                    serving = ordinary;
                    break;
                // An int6 reader never requests offers and falls through to its original default.
                case "header" when Store.StoryPreview || addressed || peerRequestedAddressOffers:
                    var bytes = Store.FindHeaderBytes(rev);
                    if (bytes == null || PairFiles.Hash(bytes) != rev)
                    {
                        if (Store.StoryPreview) Emit("NOHEADER",rev,announced ?? Empty);
                        else ReportMissingHeader(rev);
                        return;
                    }
                    if (!Store.StoryPreview && !addressed)
                    {
                        Emit("BEGIN",rev,"address-header",announced ?? Empty,"0");
                        return;
                    }
                    serving = bytes;
                    break;
                case "save" when rev == announced && Store.Head?.Hash == rev:
                    if (offset > 0 && offset == Store.Head.Manifest.Components.Sum(part=>part.Size))
                    {
                        string end = offset.ToString(CultureInfo.InvariantCulture);
                        Emit("BEGIN",rev,kind,end,end);
                        if (MayTransfer) Emit("END",rev,kind,end);
                        return;
                    }
                    serving = Store.Payload(Store.Head); break;
                case "hero" when answer != null && rev == answerHash:
                    serving = answer; break;
                default: return;
            }
            servingRevision = rev; servingKind = kind;
        }
        int size = serving.Length;
        if (offset > size || (offset != size && offset % PairWire.Chunk != 0)) throw PairWire.Bad();
        string length = size.ToString(CultureInfo.InvariantCulture), pos = offset.ToString(CultureInfo.InvariantCulture);
        Emit("BEGIN", rev, kind, length, pos);
        if (!MayTransfer) return;
        if (offset == size) { Emit("END", rev, kind, length); serving = null; return; }
        var chunk = serving.AsSpan(offset, Math.Min(size-offset, PairWire.Chunk)).ToArray();
        Emit("CHUNK", rev, kind, pos, PairFiles.Hash(chunk), Convert.ToBase64String(chunk));
        SentBytes += chunk.Length;
    }

    private void StageIncoming(byte[] bytes)
    {
        if (receivingKind == "header") Store.KeepHeader(receivingRevision!,bytes);
        else Store.ImportPayload(receivingRevision!,bytes);
    }

    private void Complete(string rev, string kind)
    {
        var file = partial!;
        try
        {
            if (kind != "hero")
            {
                if (!file.Staged) StageIncoming(file.Read(total));
            }
            else
            {
                var bytes = file.Read(total);
                if (receivingHero is not { } q || HeroAddress(q, bytes) != rev) throw PairWire.Bad();
                if (q == requested && pair!.Confirmation() == q && Confirm(q, bytes))
                {
                    pair.Flush(); requested = unattested = null; Advertise();
                }
            }
        }
        finally { file.Clear(); ClearIncoming(); }
        Advance();
    }

    private bool Confirm(PairConfirmation q, byte[] bytes)
    {
        var mine = q.Author == pair!.Players.Peer.Value ? Evidence(q) : null;
        try { pair.ConfirmPeer(pair.Players.Peer, q.World, q.Summary.Run, q.Summary.Seed, q.Challenge, bytes, mine?.Hero,mine?.Story); return true; }
        catch (InvalidDataException)
        {
            // A native save replaced the draft between the check and the commit: the next question asks for the new one.
            if (pair.Confirmation() == q) throw;
            requested = null; Observe?.Invoke("partner reply superseded by a newer save");
            return false;
        }
    }

    internal void Vote(string hash)
    {
        if (view.Status != PairCopy.Fork || (hash != announced && hash != forkTip)) return;
        if (PairStoryStore.MissingFor(Store,hash) is { } missing)
        { pendingVote = hash; BeginPull("header",missing); return; }
        pendingVote = null;
        ownVote = hash; Emit("CONFLICT", forkTip, announced!, hash);
        Status(PairCopy.Fork); TryMerge();
    }

    private void TryMerge()
    {
        if (!host || forkTip == null || ownVote == null || ownVote != remoteVote) return;
        if (!VerifiedStory(ownVote,Store.ReadHeader(ownVote))) return;
        pair!.Merge(forkTip, ownVote); Advertise(); Advance();
    }

    // Keeps a waiting save that the partner cannot attest in the pair's aside folder and returns both PCs to the
    // last confirmed HEAD. Nothing is deleted; the kept save stays listed in the lobby.
    internal void SetAside()
    {
        if (pair == null || playing || unattested is not { } q) return;
        try
        {
            if (pair.Confirmation() != q) return;
            pair.SetAside(q.Draft);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        { Observe?.Invoke("keep aside refused: " + ex.Message); return; }
        unattested = requested = null;
        keptInRow++;
        CountAside();
        Observe?.Invoke("waiting save kept aside draft=" + q.Draft[..12]);
        Advertise(); Advance(); Status(view.Status);
    }

    // The host returns both PCs to an earlier save: the shared one failed to load twice although it is intact.
    internal void StepBack()
    {
        if (!host || pair == null || playing || playPending || view.Status != PairCopy.Ready) return;
        try { if (!pair.StepBack()) return; }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        { Observe?.Invoke("step back refused: " + ex.Message); return; }
        Observe?.Invoke("returned to an earlier save of the run");
        Advertise(); Advance(); Status(view.Status);
    }

    private void CountAside()
    {
        var kept = Store.AsideDrafts();
        aside = kept.Count; asideLatest = kept.Count == 0 ? null : kept[0];
    }

    // The guest can quit on the stairs before he has a body on the destination
    // floor. Only correlate an EXIT on this PLAY and link, close to the commit.
    private (string World,string Level,long Until)? arrival;
    internal void BeginArrival(string level)
    {
        if (host && playing && !PartnerLeft && !PlaysSharedLoot && pair?.CoopId is { } world && level.Length > 0)
            arrival = (world,level,Environment.TickCount64 + 2000);
    }

    internal void AtTitle()
    {
        bool wasPlaying = playing;
        playing = false; playPending = false; restartBoundary = null;
        Boundary(true);
        if (wasPlaying) send(ExitLine());
    }

    internal void Play(bool resume)
    {
        if (!host || view.Status != PairCopy.Ready || playPending || !MayTransfer ||
            LaunchOptions?.Invoke() is not { Revision: > 0 } options || !AllowsLaunch(resume, options)) return;
        playId = resume ? Store.Head?.Manifest.CoopId : Guid.NewGuid().ToString("N");
        if (playId == null) return;
        playHeadRevision = announced;
        playOptionsRevision = options.Revision;
        playResume = resume;
        SetPlayPending(true);
        Emit("PLAY", announced, playId, resume ? "1" : "0", options.Revision.ToString(CultureInfo.InvariantCulture) +
            (options.ModeFor(resume) == 1 ? LootGrammar : ""));
    }

    private void SetPlayPending(bool pending)
    {
        playPending = pending;
        notify(view);
    }

    private static string HeroAddress(PairConfirmation q, byte[] bytes) =>
        PairFiles.Hash([..Convert.FromHexString(q.Draft), ..q.Challenge.ToByteArray(), ..System.Security.Cryptography.SHA256.HashData(bytes)]);
    private string? answerHash;
    // The host can still ask for his newest save, the one before it and the last one he saw an answer for. Keep as many
    // own answers, newest first. Every earlier build reads and writes the first file.
    private const int KeptAnswers = 3;
    private string EvidencePath(int age) => Path.Combine(Store.Root,
        age == 0 ? "local-confirmation.json" : "local-confirmation-" + age.ToString(CultureInfo.InvariantCulture) + ".json");
    private sealed record LocalEvidence<T>(string Draft, HeroRecord Hero,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        T Story = default!);
    private PairPersonalAnswer? Evidence(PairConfirmation q)
    {
        for (int age = 0; age < KeptAnswers; age++)
        {
            string path = EvidencePath(age);
            if (!File.Exists(path)) continue;
            // The cached answer can belong to a retired preview draft. Its hero
            // is ordinary PAIR data. Interpret a lane only for the addressed r5 draft.
            try
            {
                var saved = PairFiles.Decode<LocalEvidence<JsonElement?>>(PairFiles.Read(path, PairWire.AnswerLimit + 4096));
                if (!PairFiles.IsHash(saved.Draft)) throw new InvalidDataException("Unaddressed pair answer");
                // An intact answer for another save stays: the pair can still return to that save.
                if (saved.Draft != q.Draft) continue;
                var lane = q.StoryAgreement != null && saved.Story is { } data ? PairFiles.Decode<PairStoryLane>(data) : null;
                lane?.Validate(pair!.Players,pair.Players.Local);
                if (lane?.Agreement() != q.StoryAgreement) return null;
                if (saved.Hero == null) throw new InvalidDataException("Missing pair hero");
                return new(HeroRecord.Read(saved.Hero.Encode(), pair!.Players.Local),lane);
            }
            catch (Exception ex) when (PairFiles.Torn(ex))
            {
                PairFiles.QuarantineFile(Store.Root,path,"local-confirmation",".json");
            }
        }
        return null;
    }
    // HEAD already holds the save of the newest answer, so nobody asks for it again and the next one may replace it.
    // Each step of a rotation is a flushed rename, and a restart hold waits for this answer.
    private bool AnswerPublished()
    {
        if (Store.Head?.Manifest.ConfirmedDraft is not { } published || !File.Exists(EvidencePath(0))) return false;
        try { return PairFiles.Decode<LocalEvidence<JsonElement?>>(PairFiles.Read(EvidencePath(0), PairWire.AnswerLimit + 4096)).Draft == published; }
        catch (Exception ex) when (PairFiles.Torn(ex)) { return false; }
    }
    private void Answer(PairConfirmation q)
    {
        if (answering == q && answer != null) { OfferAnswer(); return; }
        answering = q; answer = null; answerHash = null;
        if (Evidence(q) is { } saved) { refused = null; RecordAnswer(q, saved, stored:true); return; }
        // Mode saves must never substitute the live hero at ASK time.
        if (q.Summary.CoopMode == 1 || q.LootCut != null) Complete(pair!.FrozenHero(q));
        else capture(q, hero => Post(() => Complete(hero)));

        void Complete(HeroRecord? hero)
        {
            if (answering != q) return;
            // A live hero is newer than any departure. Without one: if this PC left that very floor without a common
            // save, the hero from then belongs to it. The hero of a loot cut stays: his answer can still fail to be written.
            if (hero != null && playing && q.LootCut == null) Store.ForgetDeparture();
            hero ??= Store.Departure(q);
            if (hero != null)
            {
                PairStoryLane? story;
                try { story = pair!.AttestStory(q); }
                catch (IOException) { Emit("NOHERO",q.Draft,q.Challenge.ToString("N")); return; }
                refused = null; RecordAnswer(q,new(hero,story)); return;
            }
            // No captured or live personal record for that save on this PC: tell the owner, who can keep it aside.
            refused = q;
            Emit("NOHERO", q.Draft, q.Challenge.ToString("N"));
            Status(view.Status);
        }
    }
    private void RecordAnswer(PairConfirmation q, PairPersonalAnswer record, bool stored = false)
    {
        var hero = record.Hero;
        var bytes = record.Encode();
        PairPersonalAnswer.Read(bytes,pair!.Players.Local,q.StoryAgreement != null);
        if ((hero.Fields != null) != q.HasRun || (!q.HasRun && hero.Profile == null)) throw PairWire.Bad();
        if (!stored)
        {
            if (!AnswerPublished())
                for (int age = KeptAnswers-1; age > 0; age--)
                    if (File.Exists(EvidencePath(age-1))) PairFiles.Move(EvidencePath(age-1),EvidencePath(age),true);
            PairFiles.Atomic(EvidencePath(0), JsonSerializer.SerializeToUtf8Bytes(new LocalEvidence<PairStoryLane?>(q.Draft,hero,record.Story)),durable:true);
        }
        if (q.LootCut != null) pair!.AnsweredLootCut = q.LootCut;
        answer = bytes; answerHash = HeroAddress(q, bytes);
        OfferAnswer();
    }
    // The owner pulls the record only inside a transfer window and asks again when one opens. Before that the same line
    // is a receipt: he learns which of his saves this PC can confirm.
    private void OfferAnswer()
    {
        if (answering is { } q && answer != null)
            Emit("HERO", q.Draft, q.Challenge.ToString("N"), answerHash!);
    }

    private void Challenge()
    {
        if (pair?.HasPending != true || pair.Confirmation() is not { } q) return;
        if (receivingKind == "hero" && receivingHero != q) ClearIncoming();
        // The first question for a save goes out at once (a small control record). Repeats need an open window,
        // and a question the partner reported it cannot attest is repeated only in the next window.
        if (requested == q && (!MayTransfer || unattested == q)) return;
        requested = q;
        Emit("ASK", q.Draft, Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(q)));
    }
    internal void Refresh()
    {
        if (pair == null) return;
        try { pair.Flush(); }
        // A failed local draft write has already settled WAITING and HEAD on disk; the exchange continues.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        { Observe?.Invoke("local pair save failed: " + ex.Message); }
        Advertise(); Challenge(); OfferAnswer();
        // A pull interrupted by a closed window resumes from its durable offset when this PC reopens second.
        ResumeTransfer();
    }
    public void Dispose()
    {
        try { if (pair != null) { pair.PeerDisconnected(); release(pair); } }
        finally { proof.Dispose(); }
    }
}
