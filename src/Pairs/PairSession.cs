using System.Text.Json.Serialization;
using TwinCells.Story;

namespace TwinCells.Pairs;

// One selected session survives role resets on disconnect. The lobby releases it only after
// leaving its world. All transport callbacks must keep their original session instance.
internal sealed record PairConfirmation(Guid Challenge, string Draft, string Author, string World, long Generation,
    bool HasRun, PairSummary Summary,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? StoryAgreement = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? StoryParent = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? LootCut { get; init; }
}

internal sealed partial class PairSession : IDisposable
{
    internal readonly PairStore Store;
    internal readonly bool Host;
    internal PairIdentity Players => Store.Identity;
    internal readonly string Prefix;
    private readonly object gate = new();
    private Task writer = Task.CompletedTask;
    // Refresh can consume a failure and reset writer before native writeSave returns.
    // Keep the exact ordinary write's failure until a later draft/publication.
    // Shared Loot instead revalidates the cut on disk, including recovered WAITING.
    private Task? failedWrite;
    internal Task ExitWriter { get { lock (gate) return LootRevision > 0 ? writer : failedWrite ?? writer; } }
    internal volatile bool ExitPending;
    internal long Captures { get; private set; } // incremented by the authoritative game-thread save
    private int queued;
    private bool closed;
    private PairRevision? committed;
    private string? coop, agreed;
    private Dictionary<string,byte[]> rules = new(StringComparer.Ordinal);
    private readonly PairDrops drops = new();
    private bool personalDrops;
    private string? openedProfile;
    private int? restartMoney;
    private bool placing;
    // Issued after capture and consumed exactly once, including across world/role changes.
    private Task<PairRevision>? pending;
    private Guid? challenge;
    private bool peerPresent = true, recovered, reopened;
    // The newest own save that the partner reported to hold his answer for (PAIR_HERO).
    private string? answeredDraft;
    internal void PartnerAnswered(string draft) { lock (gate) answeredDraft = draft; }
    // The floor of the last save he was connected for. A save made alone on a later floor is one he can never confirm:
    // it must not push the last confirmable save out of the store.
    private (string Level,int Seed,int Run)? partnerFloor;
    private static (string Level,int Seed,int Run) FloorOf(PairSummary s) => (s.Level,s.Seed,s.Run);
    private int previewThread;
    private bool preview => previewThread != 0;
    internal Action? RewardsChanged;
    internal Action<PersonalProfile,PersonalProfile>? GuestRewardsReduced;
    private (HeroRecord Hero, Action<PersonalProfile,PersonalProfile> Post)? guestCapture;
    internal Action? SavedWhileDisconnected;
    internal Action<Exception>? WriterFailed;
    internal Guid? PendingChallenge { get { lock(gate) return challenge; } }
    internal PairConfirmation? Confirmation()
    {
        Flush();
        lock (gate)
        {
            if (challenge is not { } nonce || pending is not { IsCompletedSuccessfully:true }) return null;
            var d=pending.Result;
            var author=d.Files.ContainsKey(Players.Local.HeroFile) ? Players.Local : Players.Peer;
            var story = PairStoryData.From(d);
            return new(nonce,d.Hash,author.Value,d.Manifest.CoopId,d.Manifest.Generation,d.Manifest.HasRun,
                d.Manifest.Summary.LootOrigins == null ? d.Manifest.Summary : d.Manifest.Summary with { LootOrigins = null },
                story?.Lane(author).Agreement(),story == null ? null : d.Manifest.Parent) { LootCut = d.Proof?.Cut };
        }
    }
    internal bool HasPending { get { lock(gate) return pending != null; } }
    // A queued capture is not evidence that a later save succeeded.
    internal PairManifest? SavedDraft { get { lock(gate) return pending is { IsCompletedSuccessfully:true } done ? done.Result.Manifest : null; } }
    internal const string WaitingEnglish = "Saved locally, waiting for the partner's confirmation.";
    internal static string WaitingText(bool russian) => russian
        ? "Сохранено локально, ожидается подтверждение напарника." : WaitingEnglish;
    private PairRevision? loading;
    internal WorldDrop[]? LoadingDrops { get { lock (gate) return loading?.Manifest.Drops; } }
    internal bool LoadExitQueued; // main thread, one title fade for the lifetime of a refused session
    internal volatile bool NativeLoadFailed; // game thread, blocks saves and world admission until this session is released
    private bool profileLaunch;
    private (Guid Cut, string World, int Seed, int Run, byte[] Bytes)? frozen;
    private Guid? answeredLootCut, publishedLootCut;
    internal Guid? AnsweredLootCut
    {
        get { lock (gate) return answeredLootCut; }
        set
        {
            lock (gate)
            {
                answeredLootCut = value;
                if (frozen?.Cut == value) frozen = null; // his answer is on the disk now
            }
        }
    }

    // Main-thread preflight: DepartureSaved also retires stale departures. Only
    // a structurally valid departure reaches HasSavedLootCut and can be pending.
    private (Guid Cut, bool Pending) checkedDeparture;
    internal Guid CheckDeparture(Func<PairSession, bool> validate)
    {
        checkedDeparture = default;
        return validate(this) || checkedDeparture.Pending ? checkedDeparture.Cut : Guid.Empty;
    }

    // Flush may already have reported a failed write to the exchange worker.
    // Require this exact draft on disk or its confirmed successor, even then.
    internal bool HasSavedLootCut(Guid cut)
    {
        lock (gate)
        {
            // Keep the accepted departure's identity even if its physical link
            // disappears while SaveDraft is still writing the proof.
            checkedDeparture = (cut, pending is { IsCompletedSuccessfully:false });
            return cut != Guid.Empty && (pending is { IsCompletedSuccessfully:true } draft
                ? draft.Result.Proof?.Cut == cut : publishedLootCut == cut);
        }
    }
    private volatile bool awaitingHero;
    internal bool AwaitingLootHero => awaitingHero;
    // A replacement physical connection can repeat the accepted PLAY without
    // starting the native loader. The live attempt already has a projected hero.
    internal void ResumeLiveHero(string world)
    {
        lock (gate)
            if (coop == world && loading == null && !profileLaunch) awaitingHero = false;
    }
    internal int LootRevision { get; private set; }

    // One immutable, addressed answer. Once ASK names a draft the normal worker
    // persists local-confirmation.json for that digest, including across a reconnect.
    // It stays here until that file is written: the write can fail.
    internal string FreezeHero(Guid cut, int seed, int run, HeroRecord record)
    {
        var bytes = record.Encode();
        HeroRecord.Read(bytes,Players.Local);
        lock (gate)
        {
            Open();
            if (Host || coop == null || cut == Guid.Empty || record.Fields == null || awaitingHero)
                throw new InvalidOperationException("No local loot save cut");
            frozen = (cut,coop,seed,run,bytes);
            return PairFiles.Hash(bytes);
        }
    }

    // The same answer while the question is not here yet.
    internal HeroRecord? FrozenHero(Guid cut, out string world, out int seed, out int run)
    {
        lock (gate)
        {
            (world,seed,run) = ("",0,0);
            if (frozen is not { } saved || saved.Cut != cut) return null;
            (world,seed,run) = (saved.World,saved.Seed,saved.Run);
            return HeroRecord.Read(saved.Bytes,Players.Local);
        }
    }

    internal HeroRecord? FrozenHero(PairConfirmation question)
    {
        lock (gate)
        {
            if (frozen is not { } saved || question.LootCut != saved.Cut || question.World != saved.World ||
                question.Summary.Seed != saved.Seed || question.Summary.Run != saved.Run ||
                question.Summary.CoopMode != 1 || !question.HasRun || question.Author != Players.Peer.Value) return null;
            return HeroRecord.Read(saved.Bytes,Players.Local);
        }
    }
    internal bool NeedsRestore { get { lock(gate) return loading != null && !profileLaunch; } }
    internal bool ProfileLaunch { get { lock(gate) return profileLaunch; } }
    internal bool ProfilePreview { get { lock(gate) return previewThread == Environment.CurrentManagedThreadId; } }
    internal bool SameWorld(string world) => Volatile.Read(ref coop) == world;
    internal string? CoopId { get { lock(gate) return coop; } }
    internal string? Revision { get { lock(gate) return committed?.Hash; } }
    private PairSummary? loadedLootFloor;
    internal void RememberLoadedLootFloor()
    {
        lock (gate) loadedLootFloor = !profileLaunch && !preview && loading?.Manifest.Summary is { CoopMode:1 } saved ? saved : null;
    }
    // A checkpoint can run after RestoreLocal but before CSF admits this decoded floor.
    // Its immutable origins still belong to the loaded pair world until the first scan.
    internal System.Collections.Immutable.ImmutableDictionary<long,string>? LoadedLootOrigins(string level)
    {
        lock (gate) return loadedLootFloor?.Level == level ? loadedLootFloor.LootOrigins : null;
    }
    internal System.Collections.Immutable.ImmutableDictionary<long,string>? TakeLoadedLootOrigins(string level)
    {
        lock (gate)
        {
            var saved = loadedLootFloor;
            loadedLootFloor = null;
            return saved?.Level == level ? saved.LootOrigins : null;
        }
    }
    internal bool IsCustom { get { lock(gate) return committed?.Manifest.Summary.CustomMode == true; } }

    internal PairSession(PairStore store, bool host) : this(store,host,null) {}
    internal PairSession(PairStore store, bool host, IStoryImageCodec? storyCodec)
    {
        Store = store;
        this.storyCodec = storyCodec;
        Host = host;
        Prefix = "TwinCells/Pairs/v1/" + Players.Key + "/active/";
        AdoptHead();
        if (Store.Waiting() is { } draft)
        {
            pending = Task.FromResult(draft);
            coop = draft.Manifest.CoopId;
            recovered = reopened = true;
        }
    }

    private void AdoptHead()
    {
        bool changed = committed?.Hash != Store.Head?.Hash;
        // A new checkpoint of the live game is not a load. Its world receipts
        // describe the host's actors, never the guest's pending pickups.
        if (changed && (Host || !personalDrops)) drops.Adopt(Store.Head,Players);
        committed = Store.Head;
        coop = committed?.Manifest.CoopId;
        rules = committed?.Files.Where(f => PairStore.IsRules(f.Key)).ToDictionary() ?? new(StringComparer.Ordinal);
        agreed = null;

        if (!changed || guestCapture is not { } capture) return;
        guestCapture = null;
        if (committed?.Manifest is not { HasRun:true, Drops:{ Length:>0 } receipts }) return;
        // Only a receipt for the exact local ticket can debit this live capture. A different
        // HEAD (including a fork or a reconnect) is not itself proof of a reduction.
        var reduced = PairDrops.ClearIssued(capture.Hero,receipts);
        if (reduced.Profile == capture.Hero.Profile) return;
        var local = HeroRecord.Read(committed.Files[Players.Local.HeroFile],Players.Local);
        if (local.Tickets == reduced.Tickets && local.Profile == reduced.Profile)
            capture.Post(capture.Hero.Profile!,local.Profile!);
    }

    internal PairChoice Reconcile(string? remoteHash, PairRevision? verified = null)
    {
        Flush();
        // Read and hash a new incoming copy before taking the gate, so frame-thread pair calls never wait for it.
        // Equal heads read nothing. Only this worker publishes, so HEAD cannot move in between.
        var incoming = remoteHash == null || Store.Head?.Hash == remoteHash || !Store.HasObject(remoteHash) ? null :
            verified?.Hash == remoteHash ? verified : Store.Read(remoteHash);
        lock (gate)
        {
            Open();
            if (loading != null || profileLaunch || preview) throw new InvalidOperationException("Pair checkpoint busy");
            if (queued != 0) throw new IOException("Pair save in progress");
            if (pending != null)
            {
                if (!pending.IsCompletedSuccessfully) throw new IOException("Pair save in progress");
                var draft = pending.Result;
                if (draft.Manifest.Parent != remoteHash)
                {
                    challenge=null; peerPresent=false; recovered=true;
                    throw new InvalidOperationException("Waiting checkpoint has a different parent");
                }
                if ((!recovered && peerPresent) || Store.NeedsRepair && remoteHash == null)
                    throw new InvalidOperationException("Waiting checkpoint requires agreement on its parent");
                if (Store.Head?.Hash != remoteHash)
                {
                    Store.Reconcile(remoteHash, incoming);
                    if (Store.Head?.Hash != remoteHash) throw new InvalidOperationException("Waiting checkpoint parent unavailable");
                    AdoptHead();
                    coop=draft.Manifest.CoopId;
                }
                agreed = remoteHash;
                peerPresent = true;
                challenge ??= Guid.NewGuid();
                return PairChoice.Same;
            }
            var choice = Store.Reconcile(remoteHash, incoming);
            AdoptHead();
            if (choice == PairChoice.Same)
            {
                var rejoined = !peerPresent;
                agreed = remoteHash; peerPresent = true;
                if (rejoined) RewardsChanged?.Invoke();
            }
            return choice;
        }
    }

    internal void Import(PairRevision incoming)
    {
        lock (gate)
        {
            Open();
            if (queued != 0) throw new IOException("Pair save in progress");
            Store.Import(incoming.Hash,incoming.Header,incoming.Files);
        }
    }

    internal bool RepairRequired => Store.NeedsRepair;

    internal void AcceptPlay(string revision, string world, bool resume, int optionsRevision = 0)
    {
        lock (gate)
        {
            Open();
            if (NativeLoadFailed || (committed?.Hash ?? "-") != revision || committed?.Hash != agreed || pending != null || queued != 0 ||
                loading != null || preview || profileLaunch || Store.NeedsRepair ||
                !Guid.TryParseExact(world, "N", out var id) || id == Guid.Empty ||
                (resume && (committed?.Manifest.HasRun != true || committed.Manifest.CoopId != world)))
                throw new InvalidOperationException("Pair launch agreement changed");
            if (world != storyPlayWorld) RetireStory();
            if (RequiredStoryHeader is { } missing) throw new InvalidOperationException("Pair story receipts need checkpoint header "+missing);
            if (resume && PendingEnding(world)) throw new InvalidOperationException("Completed pair campaign");
            if (!resume && HasUnpublishedStory()) throw new InvalidOperationException("Pending pair story checkpoint");
            PairSharedLoot? saved = null;
            if (resume && (Store.Head?.Hash != revision || !PairStore.Playable(committed,out saved)))
                throw new InvalidOperationException("Pair checkpoint is not playable");
            LootRevision = saved?.Rev ?? optionsRevision;
            awaitingHero = saved != null;
            frozen = null;
            answeredLootCut = publishedLootCut = null;
            coop = storyPlayWorld = world;
            storyPlayParent = committed?.Hash;
            partnerLoading = true;
        }
    }

    internal void Merge(string remote, string chosen)
    {
        lock (gate)
        {
            Open();
            if (!Host || pending != null || queued != 0 || loading != null || preview || profileLaunch)
                throw new InvalidOperationException("Pair fork is busy");
            RetireStory();
            storyPlayWorld = null;
            Store.Merge(remote, chosen);
            AdoptHead();
        }
    }

    // One interrupted Continue can report its refusal from several native callbacks. Count it once per session.
    private bool refusalCounted;
    internal void CountLoadRefusal()
    {
        partnerLoading = false;
        if (refusalCounted) return;
        refusalCounted = true;
        CountLoad(interrupted:false);
    }
    private void CountLoad(bool interrupted)
    {
        try { Store.RememberLoadRefusal(1,interrupted); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // From PLAY until the partner stands in the world or has left it by himself. A game that crashes or is closed in its
    // loader cannot say so, only its connection ends. Its own store counts that load (RecoverInterruptedLoad), and this one
    // has to as well: the way back is offered to the host, whichever of the two he is.
    private volatile bool partnerLoading;
    internal bool PartnerLoading => partnerLoading;
    internal void PartnerLoadEnded() => partnerLoading = false;

    // Host only, in the lobby: a confirmed save that both PCs keep refusing gives way to the one before it.
    internal bool StepBack()
    {
        Flush();
        lock (gate)
        {
            Open();
            if (!Host || NativeLoadFailed || pending != null || queued != 0 || loading != null || preview || profileLaunch)
                throw new InvalidOperationException("Pair checkpoint busy");
            if (!Store.StepBack()) return false;
            storyPlayWorld = null;
            AdoptHead();
            return true;
        }
    }

    internal void SetWorld(string? id)
    {
        lock (gate)
        {
            Open();
            if (id != null && (!Guid.TryParseExact(id,"N",out var guid) || guid == Guid.Empty))
                throw new InvalidDataException("Invalid pair world identity");
            if (id == coop) return;
            if (loading != null || profileLaunch || preview || pending != null || queued != 0) throw new InvalidOperationException("Pair checkpoint busy");
            if (id != null && HasUnpublishedStory()) throw new InvalidOperationException("Pending pair story checkpoint");
            RetireStory();
            storyPlayWorld = null;
            coop = id; agreed = null; loadedLootFloor = null;
        }
    }

    internal bool CanContinue(out string reason)
    {
        lock (gate)
        {
            Open();
            if (NativeLoadFailed) { reason = "Pair load failed; reconnect before trying again"; return false; }
            if (pending != null || queued != 0) { reason = WaitingEnglish; return false; }
            if (committed?.Manifest.HasRun != true || committed.Manifest.CoopId != coop) { reason = "No saved pair run"; return false; }
            if (committed.Hash != agreed) { reason = "Pair revision awaiting agreement"; return false; }
            if (RequiredStoryHeader is { } missing) { reason="Pair story receipts need checkpoint header "+missing; return false; }
            if (PendingEnding(coop)) { reason = "Completed pair campaign"; return false; }
            if (Store.Head?.Hash != committed.Hash || !PairStore.Playable(committed,out _))
            { reason = "Saved mode unavailable for Continue"; return false; }
            reason = "OK"; return true;
        }
    }

    internal void BeginContinue()
    {
        Flush();
        lock (gate)
        {
            if (queued != 0 || loading != null || profileLaunch || preview) throw new InvalidOperationException("Pair checkpoint busy");
            if (!CanContinue(out var reason)) throw new InvalidOperationException(reason);
            if (Store.Head?.Hash != committed!.Hash) throw new InvalidOperationException("Pair revision changed");
            restartMoney = null;
            drops.Adopt(committed,Players);
            Store.ArmLoad();
            loadedLootFloor = null;
            loading = committed;
            awaitingHero = committed.Manifest.Summary.CoopMode == 1;
        }
    }

    internal void BeginNewGame(int? keptMoney = null)
    {
        Flush();
        lock (gate)
        {
            Open();
            if (queued != 0 || pending != null || loading != null || profileLaunch || preview ||
                committed?.Hash != agreed || Store.NeedsRepair || HasUnpublishedStory())
                throw new InvalidOperationException("Pair profile unavailable for new game");
            // A guest follows both a pause/death restart and the first launch after
            // credits through RESTART. A newly confirmed ending takes precedence.
            var reserve = personalDrops && (committed?.Manifest.HasRun != false || committed.Hash == openedProfile)
                ? keptMoney : null;
            if (reserve == null) drops.Adopt(committed,Players);
            drops.NewWorld(reserve != null);
            awaitingHero = false;
            loadedLootFloor = null;
            if (committed != null) Store.ArmLoad();
            restartMoney = reserve;
            loading=committed;
            profileLaunch=true;
        }
    }

    // Called by the native factory on both PCs, before an entry checkpoint or Ready.
    internal int? BindRewardOwner()
    {
        lock (gate)
        {
            personalDrops = true;
            openedProfile = loading?.Hash;
            if (!Host && restartMoney == null) drops.GuestWorld();
            int? money = restartMoney;
            restartMoney = null;
            return money;
        }
    }

    internal void BeginProfilePreview()
    {
        Flush();
        lock (gate)
        {
            Open();
            if (loading != null || profileLaunch || preview || pending != null || queued != 0 ||
                committed?.Hash != agreed || Store.NeedsRepair) throw new InvalidOperationException("Pair profile unavailable for preview");
            previewThread = Environment.CurrentManagedThreadId;
        }
    }

    internal void EndProfilePreview()
    {
        lock (gate)
        {
            if (!ProfilePreview) throw new InvalidOperationException("Pair profile preview is not owned by this thread");
            previewThread=0;
        }
    }

    internal HeroRecord TagLocal(HeroRecord record)
    {
        lock (gate)
        {
            if (record.Player != Players.Local.Value) return record;
            var tagged = drops.Identify(record);
            if (!Host && personalDrops) return drops.Pending(tagged);
            // Retain the reward identity and the binding at capture, never the inventory/body.
            if (!Host) guestCapture = tagged.Tickets != null && GuestRewardsReduced is { } post
                ? (tagged with { Fields=null },post) : null;
            return tagged;
        }
    }

    internal PersonalProfile DeliverDrops(PersonalProfile profile, string level, Func<WorldDrop,int> materialize)
    {
        lock (gate)
        {
            Open();
            if (!Host && !personalDrops || placing || preview || profileLaunch || loading != null || recovered || coop == null) return profile;
            placing = true;
            try
            {
                var live = HeroRecord.Starter(Players.Local) with {Profile=profile};
                var result = drops.Deliver(Players.Local,!personalDrops && peerPresent ? Players.Peer : null,live,level,materialize);
                drops.Identify(result);
                return result.Profile!;
            }
            finally { placing = false; }
        }
    }

    internal void TookDrop(string level, int actor, bool exchanged = false) { lock (gate) drops.Take(level,actor,exchanged); }
    internal int? SharedStreak(int run)
    {
        lock (gate) return committed?.Manifest.CoopId==coop && committed?.Manifest.Summary.Run==run ? drops.SharedStreak : null;
    }

    internal (double Mob,double Altar)? LegacyLoot()
    {
        lock (gate)
        {
            if (loading?.Manifest is not { WorldProjection:1, HasRun:true }) return null;
            var file = new[]{Players.Local.HeroFile,Players.Peer.HeroFile}.Min(StringComparer.Ordinal)!;
            using var json = System.Text.Json.JsonDocument.Parse(loading.Files[file]);
            var c = json.RootElement.GetProperty("Fields").GetProperty("Counters");
            return (c.GetProperty("LegendaryMobBonus").GetDouble(),c.GetProperty("LegendaryAltarBonus").GetDouble());
        }
    }

    internal void PeerDisconnected()
    {
        lock (gate)
        {
            RetireStory();
            storyPlayWorld = null;
            peerPresent = false;
            agreed = null;
            challenge = null;
            if (pending != null) recovered = true;
            if (!partnerLoading || closed) return;
            partnerLoading = false;
            CountLoad(interrupted:true);
        }
    }

    // A refused factory or a return to the title can bypass FinishProfile.
    internal void DiscardRestartMoney() { lock (gate) restartMoney = null; }

    internal void FinishProfile()
    {
        lock (gate)
        {
            if (!profileLaunch) throw new InvalidOperationException("No pair profile launch");
            restartMoney = null;
            if (loading != null) Store.FinishLoad();
            loading=null; profileLaunch=false;
        }
    }

    internal void CheckLoadedRun(int seed,int run,string? level)
    {
        lock (gate)
        {
            var saved = loading?.Manifest.Summary;
            if (saved == null || saved.Seed != seed || saved.Run != run || saved.Level != level)
                throw new InvalidDataException("Native load returned a different pair run or level");
        }
    }

    internal void RestoreLocal(int seed, int run, Action<PlayerId,HeroRecord> apply, Action<int>? project = null)
    {
        lock (gate)
        {
            Open();
            if (loading == null) return;
            if (loading.Manifest.Summary.Seed != seed || loading.Manifest.Summary.Run != run)
                throw new InvalidDataException("Native load returned a different pair run");
            var id = Players.Local;
            if (!PairStore.Playable(loading,out var saved)) throw new InvalidDataException("Invalid loading revision");
            apply(id, HeroRecord.Read(loading.Files[id.HeroFile], id));
            if (saved != null)
            {
                if (project == null) throw new InvalidOperationException("Missing shared wallet projection");
                project(checked((int)saved.Bank));
                LootRevision = saved.Rev;
            }
            Store.FinishLoad();
            partnerFloor = FloorOf(loading.Manifest.Summary);
            loading = null;
            awaitingHero = false;
        }
    }

    internal void ConfirmPeer(PlayerId sender, string world, int run, int seed, Guid challenge, byte[] bytes,
        HeroRecord? localOnRoleSwap = null, PairStoryLane? localStoryOnRoleSwap = null)
    {
        Task<PairRevision> capture;
        lock (gate)
        {
            Open();
            if (sender != Players.Peer || !peerPresent || pending == null || challenge != this.challenge)
                throw new InvalidDataException("Stale or misaddressed partner state");
            capture = pending;
        }
        var draft = capture.GetAwaiter().GetResult();
        lock (gate)
        {
            Open();
            var save = draft.Manifest;
            if (capture != pending || challenge != this.challenge || !peerPresent || (!Host && !recovered) ||
                world != save.CoopId ||
                run != save.Summary.Run || seed != save.Summary.Seed || save.Parent != Store.Head?.Hash ||
                save.Generation != (committed?.Manifest.Generation ?? 0) + 1)
                throw new InvalidDataException("Stale or misaddressed partner state");
            var story = PairStoryData.From(draft);
            var response = PairPersonalAnswer.Read(bytes,sender,story != null);
            var record = response.Hero;
            var lane = response.Story;
            lane?.Validate(Players,sender);
            if (save.HasRun != (record.Fields != null) || (!save.HasRun && record.Profile == null))
                throw new InvalidDataException("Partner confirmation does not match checkpoint type");
            var files = new Dictionary<string,byte[]>(draft.Files);
            if (files.TryGetValue(sender.HeroFile,out var captured))
            {
                // The old host owns the captured half. Its fresh response attests those exact
                // bytes. Only this machine can supply its own missing half after a role swap.
                var attested = story == null ? bytes : record.Encode();
                if (!reopened || !attested.AsSpan().SequenceEqual(captured) || localOnRoleSwap == null ||
                    (story != null && (story.Lane(sender).Count!=lane!.Count || !story.Lane(sender).PrefixOf(lane))))
                    throw new InvalidDataException("Waiting checkpoint requires the original author's attestation and local state");
                record = HeroRecord.Read(localOnRoleSwap.Encode(),Players.Local);
                lane = localStoryOnRoleSwap;
                if (save.HasRun != (record.Fields != null) || (!save.HasRun && record.Profile == null))
                    throw new InvalidDataException("Local state does not match checkpoint type");
            }
            else if (localOnRoleSwap != null) throw new InvalidDataException("Unexpected local state");
            if (save.Summary.CoopMode == 1 && (draft.Proof == null ||
                PairFiles.Hash(story == null && localOnRoleSwap == null ? bytes : record.Encode()) != draft.Proof.PeerHash))
                throw new InvalidDataException("Partner record differs from settled loot cut");
            record = PairDrops.ClearIssued(drops.Identify(record),save.Drops ?? []);
            files[PlayerId.Parse(record.Player).HeroFile] = record.Encode();
            if (story != null)
            {
                if (lane == null) throw new InvalidDataException("Missing confirmed pair story lane");
                if (localOnRoleSwap!=null) lane.Validate(Players,Players.Local);
                var original = story.Players.Single().History;
                if (lane.Agreement() != original.Agreement()) throw new InvalidDataException("Pair story confirmation crossed draft");
                files[PairStore.Story] = PairStoryData.Encode(Players,world,story.Basis,original,lane);
            }
            this.challenge = null;
            Publish(draft,files,capture);
        }
    }

    // Keeps the waiting save aside when the partner holds no personal record for it (B2). HEAD, its agreement
    // and both players' confirmed records stay as they are; the kept draft is never deleted.
    internal void SetAside(string draft)
    {
        Flush();
        lock (gate)
        {
            Open();
            if (queued != 0 || loading != null || profileLaunch || preview ||
                pending is not { IsCompletedSuccessfully: true } waiting || waiting.Result.Hash != draft)
                throw new InvalidOperationException("Waiting checkpoint changed");
            var earlier=Store.SetAside(draft);
            pending = earlier==null ? null : Task.FromResult(earlier);
            challenge = earlier!=null && peerPresent && agreed==earlier.Manifest.Parent ? Guid.NewGuid() : null;
            recovered = reopened = earlier!=null;
            coop = earlier?.Manifest.CoopId ?? committed?.Manifest.CoopId;
        }
    }

    internal void SetRules(byte[] bytes, string name = PairStore.Custom)
    {
        if (!PairStore.IsRules(name)) throw new InvalidDataException("Invalid pair rules path");
        if (bytes.Length is < 1 or > PairStore.CustomLimit) throw new InvalidDataException("Invalid custom rules size");
        using var doc = System.Text.Json.JsonDocument.Parse(bytes);
        if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) throw new InvalidDataException("Invalid custom rules");
        lock (gate)
        {
            Open();
            if (preview) throw new InvalidOperationException("Pair profile preview is read only");
            if (!rules.ContainsKey(name) && rules.Count >= 32) throw new InvalidDataException("Too many Custom Mode presets");
            rules[name] = bytes.ToArray();
        }
    }

    internal byte[]? Content(string name)
    {
        Flush();
        lock (gate)
        {
            Open();
            return PairStore.IsRules(name) ? rules.GetValueOrDefault(name) : name == PairStore.World ? StoryWorldImage(loading ?? committed)
                : name == PairStore.Modded ? (loading ?? committed)?.Files.GetValueOrDefault(name)
                : throw new InvalidDataException("Unknown virtual pair file");
        }
    }

    internal void Save(byte[] world, PairSummary summary, HeroRecord? local,PersonalProfile? profile=null, byte[]? modded=null,
        PairSharedLoot? loot=null, PairLootProof? proof=null)
    {
        lock (gate)
        {
            Open();
            if (!Host || coop == null || placing || loading != null || profileLaunch || preview || (reopened && pending != null))
                throw new InvalidOperationException("Pair world is not writable");
            if (world.Length is < 1 or > PairStore.WorldLimit) throw new InvalidDataException("Invalid world size");
            // A confirmed publication may still be committing on the writer. The new draft is chained after it
            // (its parent is that new HEAD), and the publication never clears this newer draft.
            var host = Players.Local;
            var hasRun = local != null;
            if (hasRun && local!.Fields == null) throw new InvalidDataException("Missing local hero");
            if (!hasRun && profile == null) throw new InvalidDataException("Missing local profile");
            var receipts = drops.Snapshot();
            if (!hasRun) receipts = receipts.Select(d=>d with { Level="", Actor=0 }).ToArray();
            var own = PairDrops.ClearIssued(drops.Identify(local ?? (HeroRecord.Starter(host) with {Profile=profile})),receipts).Encode();
            HeroRecord.Read(own, host);
            var files = new Dictionary<string,byte[]>(rules) { [PairStore.World] = world.ToArray(), [host.HeroFile] = own };
            if (modded != null) files.Add(PairStore.Modded,modded.ToArray());
            if (summary.CoopMode == 1)
            {
                if (!hasRun || !PairStore.ValidLoot(loot) || proof == null || proof.Cut == Guid.Empty ||
                    !PairFiles.IsHash(proof.PeerHash) || LootRevision > 0 && loot!.Rev != LootRevision)
                    throw new InvalidDataException("Missing settled loot cut");
                files.Add(PairStore.SharedLoot,System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(loot));
            }
            else if (loot != null || proof != null) throw new InvalidDataException("Unexpected loot component");
            var story = CaptureStoryDraft(files[PairStore.World],coop,hasRun);
            var before = writer;
            var worldId = coop;
            bool alone = !peerPresent && partnerFloor is { } last && last != FloorOf(summary);
            if (peerPresent) partnerFloor = FloorOf(summary);
            pending = Task.Run(async () => {
                // The draft follows the earlier write on completion, not on success: a failed publication or draft write
                // never drops this newer save. It builds on whatever HEAD that failure left, and the failure is still
                // reported once afterwards (Flush then recovers WAITING, which holds this draft).
                Exception? earlier = null;
                try { await before.ConfigureAwait(false); }
                catch (Exception ex) { earlier = ex; }
                PairRevision draft;
                try
                {
                    if (story is { } cut) files.Add(PairStore.Story,PairStoryData.Encode(Players,worldId,cut.Basis,cut.Lane));
                    string? answered;
                    lock (gate) answered = answeredDraft;
                    draft=Store.SaveDraft(worldId,hasRun,summary,files,receipts,proof,answered,alone);
                }
                catch(Exception ex) { WriterFailed?.Invoke(ex); throw; }
                lock (gate) { if (!peerPresent && !closed) SavedWhileDisconnected?.Invoke(); }
                if (earlier != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(earlier).Throw();
                return draft;
            });
            failedWrite = null;
            writer = pending;
            Captures++;
            recovered = !peerPresent;
            challenge = peerPresent ? Guid.NewGuid() : null;
        }
    }

    private void Publish(PairRevision draft, Dictionary<string,byte[]> files, Task<PairRevision> confirmed)
    {
        queued++;
        failedWrite = null;
        writer = Task.Run(() => {
            try
            {
                var m = draft.Manifest;
                var next = Store.Commit(m.CoopId,m.HasRun,m.Summary,files,draft.Hash,m.Drops);
                lock (gate)
                {
                    committed = next; drops.Published(next,Players); agreed = null;
                    publishedLootCut = draft.Proof?.Cut;
                    // A native save during this commit already queued a newer draft; it stays pending.
                    if (pending == confirmed) { pending = null; recovered = reopened = false; }
                    if (m.HasRun && !closed) RewardsChanged?.Invoke();
                }
                Store.FinishDraft(draft.Hash);
            }
            catch(Exception ex) { WriterFailed?.Invoke(ex); throw; }
            finally { lock (gate) queued--; }
        });
    }

    internal HeroRecord LoadingHero()
    {
        lock (gate)
        {
            var revision = (ProfilePreview ? committed : loading) ?? throw new InvalidOperationException("Pair load was not armed");
            return HeroRecord.Read(revision.Files[Players.Local.HeroFile],Players.Local);
        }
    }
    private void Open()
    {
        if (closed) throw new ObjectDisposedException(nameof(PairSession));
    }

    // The failed-write recovery reads WAITING, so even an already faulted
    // task must resume on the pool, never inline on the game thread.
    internal async Task WaitForExitWriter(Task latest)
    {
        try { await latest.ConfigureAwait(ConfigureAwaitOptions.ForceYielding); }
        catch { RecoverWriter(latest); throw; }
    }

    internal void Flush()
    {
        Task latest;
        lock (gate) latest = writer;
        try { latest.GetAwaiter().GetResult(); }
        catch { RecoverWriter(latest); throw; }
    }

    private void RecoverWriter(Task latest)
    {
        lock (gate)
        {
            if (latest != writer) return;
            // A failed publish keeps the verified draft, its role and its parent agreement.
            // Consult WAITING for a failed capture or if HEAD already records the publication.
            if (pending is not { IsCompletedSuccessfully: true } || Store.Head?.Manifest.ConfirmedDraft == pending.Result.Hash)
            {
                var disk = Store.Waiting();
                if (committed?.Hash != Store.Head?.Hash) AdoptHead();
                pending = disk == null ? null : Task.FromResult(disk);
                if (disk != null) coop = disk.Manifest.CoopId;
                else
                {
                    agreed = null;
                    recovered = reopened = false;
                }
            }
            challenge = pending != null && peerPresent ? Guid.NewGuid() : null;
            failedWrite = latest;
            writer = Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        try { lock (gate) { closed = true; restartMoney = null; RetireStory(); } Flush(); }
        // Leaving never throws: a failed draft write or publication has already left HEAD and WAITING consistent.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException) { }
        finally { Store.Dispose(); }
    }
}

// Explicit lobby selection is the mode flag. Requested-but-unbound blocks slot I/O.
// Manual play never initializes a store.
internal static class PairMode
{
    private static volatile bool requested;
    private static PairSession? current;
    private static readonly object chain = new();
    private static Task retiring = Task.CompletedTask;
    internal static bool Enabled => requested;

    // A stopped worker may still be inside one store action. Every later bind waits for this chain, and a session
    // retired with its worker is disposed (its lease released) only after that worker returned. Reading it never
    // waits for a session being disposed.
    internal static Task Retiring => Volatile.Read(ref retiring);

    // Reserves a retirement at once, while the caller still holds its link lock, so a bind that starts after that lock
    // waits for the stopped worker and for the returned disconnect. The caller runs the disconnect outside its lock
    // (PeerDisconnected may wait for the session gate). A session released here is disposed only after both.
    internal static Action Retire(Task worker, PairSession? session, bool release)
    {
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (chain)
            Volatile.Write(ref retiring, Task.WhenAll(new[] { retiring, worker, disconnected.Task }).ContinueWith(
                _ => { if (release && session != null) Release(session); },
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default));
        return () => { try { session?.PeerDisconnected(); } finally { disconnected.TrySetResult(); } };
    }
    internal static PairSession? Bound => Volatile.Read(ref current);
    internal static PairSession Current => Volatile.Read(ref current) ?? throw new InvalidOperationException("Pair identity is not bound");
    internal static bool CanContinue(out string reason)
    {
        if (Bound is { } pair) return pair.CanContinue(out reason);
        reason = "Waiting for pair identity";
        return false;
    }
    internal static void Request() => requested = true;

    internal static PairSession Bind(string saveRoot, PairIdentity players, bool host, IStoryImageCodec? storyCodec = null)
    {
        lock (typeof(PairMode))
        {
            if (!requested || current != null) throw new InvalidOperationException("Invalid pair selection");
            var store = new PairStore(saveRoot,players,Startup.EnvironmentPins.HlbootSha256);
            try { return current = new PairSession(store,host,storyCodec); }
            catch { store.Dispose(); throw; }
        }
    }

    internal static void Release(PairSession session)
    {
        lock (typeof(PairMode))
        {
            if (!ReferenceEquals(current, session)) return;
            try { session.Dispose(); }
            finally { current = null; }
        }
    }

    // Pair mode is off at once (nothing reads the session any more); its disposal waits for a retiring worker.
    internal static void Leave()
    {
        lock (typeof(PairMode))
        {
            var session = current;
            current = null; requested = false;
            if (session == null) return;
            lock (chain)
            {
                if (!retiring.IsCompleted || session.ExitPending)
                {
                    Volatile.Write(ref retiring, retiring.ContinueWith(_ => session.Dispose(),
                        CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default));
                    return;
                }
            }
            session.Dispose();
        }
    }
}
