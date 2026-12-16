using System.Text.Json;
using System.Text.Json.Serialization;
using TwinCells.Story;

namespace TwinCells.Pairs;

internal sealed partial class PairSession
{
    private readonly IStoryImageCodec? storyCodec;
    private PairStoryStore? storyWriter;
    private StoryRecorder? storyRecorder;
    private string? storyPlayWorld, storyPlayParent;

    internal StoryStorage? StoryStorage(string world,int partnerSeat)
    {
        lock (gate)
        {
            if (closed || storyCodec == null || world != coop || world != storyPlayWorld) return null;
            lock (Store.StoryGate)
            {
                if (!Store.OnSelectedStoryBranch(storyPlayParent)) return null;
                var a = PairStoryLane.Owner(Players,Players.Local);
                var b = PairStoryLane.Owner(Players,Players.Peer);
                return new(world,Players.Key,PairStoryData.From(committed)?.RewardRevision ?? 0,Host ? a : b,Host ? b : a,partnerSeat);
            }
        }
    }

    internal StoryRecorder? BindStory(StoryStorage binding)
    {
        lock (gate)
        {
            if (binding != StoryStorage(binding.CoopId,binding.PartnerSeat)) return null;
            if (storyWriter?.World == binding.CoopId) return storyRecorder;
            RetireStory();
            storyWriter = new(Store,binding.CoopId,storyCodec!);
            return storyRecorder = new(storyWriter);
        }
    }

    private void RetireStory()
    {
        if (storyWriter == null) return;
        storyRecorder!.Flush();
        lock (Store.StoryGate) storyWriter.Active = false;
        storyRecorder = null;
        storyWriter = null;
    }

    private bool HasStory(PairRevision? r) => storyWriter != null || r?.Files.ContainsKey(PairStore.Story) == true ||
        Store.HasLocalStory;

    internal bool HasUnpublishedStory()
    {
        lock (gate)
        {
            if (!HasStory(committed)) return false;
            storyRecorder?.Flush();
            return StoryPending;
        }
    }
    internal bool StoryPending => Store.HasLocalStory &&
        (PairStoryStore.Status(Store,out var published,out var missing).Count != published.Count || missing!=null);

    internal string? RequiredStoryHeader
    {
        get
        {
            if (!Store.HasLocalStory) return null;
            PairStoryStore.Status(Store,out _,out var missing);
            return missing;
        }
    }

    // Called at the native save/read or exit boundary. Native chunk codecs only
    // run on that caller. Exchange workers transport and validate managed data.
    internal bool StoryBarrier()
    {
        lock (gate)
        {
            if (!HasStory(committed)) return true;
            storyRecorder?.Flush();
            lock (Store.StoryGate)
            {
                var head = Store.ReopenStoryHead();
                var lane = PairStoryStore.Local(Store,head,out _);
                if (head != null) PairStoryStore.Materialize(Store,head,lane,RequireStoryCodec(),requireCacheReadback:false);
                // Quit can leave a durable pending receipt for an absent partner.
                // World selection and STORY.SAVED separately require publication.
                return true;
            }
        }
    }

    private IStoryImageCodec RequireStoryCodec() => storyCodec ?? throw new InvalidOperationException("Pair story codec unavailable");
    internal void VerifyNativeStory(PairRevision reopened) => PairStoryData.From(reopened)?.VerifyNative(
        reopened.Files[PairStore.World],reopened.Manifest.HasRun,Players.Local,RequireStoryCodec());

    private byte[]? StoryWorldImage(PairRevision? r)
    {
        if (r == null || !HasStory(r)) return r?.Files[PairStore.World];
        storyRecorder?.Flush();
        lock (Store.StoryGate)
        {
            var head = Store.ReopenStoryHead();
            if (head?.Hash != r.Hash) throw new IOException("Pair story read crossed HEAD selection");
            var lane = PairStoryStore.Local(Store,head,out _);
            return PairStoryStore.Materialize(Store,r,lane,RequireStoryCodec(),requireCacheReadback:false);
        }
    }

    private bool PendingEnding(string? world)
    {
        if (!HasStory(committed)) return false;
        storyRecorder?.Flush();
        return PairStoryStore.Status(Store,out _).Retired(world);
    }

    private (StoryFields Basis,PairStoryLane Lane)? CaptureStoryDraft(byte[] image, string world, bool hasRun)
    {
        if (!HasStory(committed)) return null;
        storyRecorder?.Flush();
        var lane = PairStoryStore.Status(Store,out _);
        if (hasRun && lane.Retired(world)) throw new IOException("Ending awaits a native between-runs save");
        var codec = RequireStoryCodec();
        var basis = codec.Inspect(image);
        if (codec is V35StoryImage && V35StoryImage.ContainsRun(image) != hasRun)
            throw new InvalidDataException("Pair checkpoint disagrees with native V35 run chunks");
        PairStoryData.ProjectChecked(image,basis,lane.Project(basis,world),codec);
        return (basis,lane);
    }

    internal PairStoryLane? AttestStory(PairConfirmation q)
    {
        if (q.StoryAgreement == null)
        {
            if (HasUnpublishedStory()) throw new IOException("Personal story receipts await a story checkpoint");
            return null;
        }
        lock (gate)
        {
            Open();
            storyRecorder?.Flush();
            lock (Store.StoryGate)
            {
                if (q.StoryParent != Store.Head?.Hash || q.Generation != (Store.Head?.Manifest.Generation ?? 0)+1)
                    throw new IOException("Pair story parent awaiting reconciliation");
                var lane = PairStoryStore.Local(Store,Store.Head,out _);
                if (lane.Agreement() != q.StoryAgreement) throw new IOException("Partner story decisions awaiting confirmation");
                return lane;
            }
        }
    }
}

internal sealed record PairPersonalAnswer(HeroRecord Hero,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] PairStoryLane? Story = null)
{
    internal byte[] Encode() => Story == null ? Hero.Encode() : JsonSerializer.SerializeToUtf8Bytes(this);
    internal static PairPersonalAnswer Read(byte[] bytes,PlayerId id,bool story)
    {
        if (!story) return new(HeroRecord.Read(bytes,id));
        if (bytes.Length > PairWire.AnswerLimit) throw new InvalidDataException("Oversized pair story answer");
        var a = PairFiles.Decode<PairPersonalAnswer>(bytes);
        if (a.Hero == null || a.Story?.Player?.Id != id.Value) throw new InvalidDataException("Missing personal story confirmation");
        HeroRecord.Read(a.Hero.Encode(),id);
        return a;
    }
}
