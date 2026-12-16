// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace TwinCells.Story;

// Owned by the storage coordinator, independent of the current level or connection.
// Only small immutable facts enter the writer. Native codecs run at caller-owned safe points.
internal sealed class StoryRecorder(IStoryProgressStore store)
{
    private readonly object gate=new();
    private readonly Queue<StoryFact> pending=new();
    private StoryCursor cursor=store.Read().Durable;
    private Task writer=Task.CompletedTask;
    private Exception? failure;
    internal StoryPlayer Player => store.Player;
    internal string? PairKey => store.PairKey;
    internal void Enqueue(StoryFact fact)
    {
        lock (gate)
        {
            // These facts have already been accepted by the reducer. Keep them through
            // an I/O stall so a later checkpoint can retry every acknowledged occurrence.
            pending.Enqueue(fact);
            if (!running) Start();
        }
    }

    private bool running;
    private void Start()
    {
        if (running) return;
        running=true;
        writer=Task.Run(Drain);
    }

    private void Drain()
    {
        while (true)
        {
            StoryFact fact;
            lock (gate)
            {
                if (!pending.TryPeek(out fact!)) { running=false; return; }
            }
            try
            {
                var committed=store.Append(cursor,fact);
                if (committed.Number>cursor.Number) cursor=committed;
                lock (gate) { pending.Dequeue(); failure=null; }
            }
            catch (Exception ex) { lock(gate) { failure=ex; running=false; } return; }
        }
    }

    internal void Flush()
    {
        Task work;
        lock(gate) { if (pending.Count!=0 && !running) Start(); work=writer; }
        work.GetAwaiter().GetResult();
        lock(gate) if (failure!=null || pending.Count!=0) throw new IOException("Story receipts pending",failure);
    }
    internal StoryHistory Checkpoint() { Flush(); return store.Checkpoint(); }

    internal bool Witness(StoryFrame f)
    {
        if (f.Kind is not (StoryKind.Durable or StoryKind.Saved or StoryKind.SuccessorReady or StoryKind.SuccessorCommit)) return true;
        Flush();
        var history=f.Kind==StoryKind.Durable ? store.Read() : store.Checkpoint();
        bool Match(StoryFact e) => e.Id.CoopId==f.Binding.Store.CoopId && e.Id.Session==f.Binding.World.Session &&
            e.Id.Run==f.Binding.World.Run && e.Id.Launch==f.Binding.World.Launch && e.Id.Visit==f.Binding.World.Entry &&
            e.Id.Source==f.Body.Source && e.Id.Action==f.Body.Action && e.Revision==f.Body.Revision;
        var commit=history.Facts.FirstOrDefault(e=>Match(e) && e.Id.Kind==StoryKind.Commit);
        if (commit==null) return false;
        if (f.Kind==StoryKind.Durable) return true;
        if (history.Saved!=history.Durable) return false;
        if (StoryRoutes.Award(commit.Offer.Route)) return true;
        int last=StoryRoutes.Steps(commit.Offer.Route).Length-1;
        return history.Saved==history.Durable && history.Facts.Any(e=>Match(e) && e.Id.Kind==StoryKind.Advance && e.Id.Step==last);
    }
}

// One per reducer binding. Only accepted decisions and this player's actual
// viewing witness are journalled. Baseline replay itself never earns an effect.
internal sealed class StoryRecordingVisit(StoryBinding binding,bool host,StoryRecorder recorder)
{
    private StoryProgress campaign=StoryProgress.Empty;
    private readonly Dictionary<long,StorySource> offers=new();
    private readonly Dictionary<long,(string Picker,long Request)> reservations=new();
    private readonly Dictionary<StoryEventId,StoryFact> recorded=new();
    internal void Accept(StoryFrame f,StoryReceipt receipt)
    {
        if (!receipt.Success || f.Binding!=binding) return;
        var b=f.Body;
        if (f.Kind==StoryKind.Baseline)
        {
            if (receipt.Status==StoryStatus.Accepted) campaign=host ? b.Snapshot!.Host : b.Snapshot!.Partner;
            return;
        }
        if (f.Kind==StoryKind.SourceOpen) { offers[b.Source]=b.Offer!; return; }
        if (f.Kind is not (StoryKind.Permit or StoryKind.EpisodePrepare or StoryKind.Commit or StoryKind.Step or StoryKind.Finished or StoryKind.Advance) ||
            (f.Kind==StoryKind.Advance && b.Reason==StoryReason.NativeSkip) ||
            (f.Kind is StoryKind.Step or StoryKind.Finished && f.Sender!=(host ? 1 : binding.Store.PartnerSeat))) return;
        if (f.Kind is StoryKind.Permit or StoryKind.EpisodePrepare)
            reservations[b.Action]=(b.Picker==1 ? binding.Store.Host.Id : binding.Store.Partner.Id,b.Request);
        var choice=reservations[b.Action];
        var world=binding.World;
        var id=new StoryEventId(binding.Store.CoopId,world.Session,world.Run,world.Launch,world.Entry,
            b.Source,b.Action,f.Kind,b.Index);
        if (recorded.ContainsKey(id)) return;
        StoryProgress effects=(host ? b.Results?.Host : b.Results?.Partner)?.Effects ?? StoryProgress.Empty;
        var fact=new StoryFact(recorder.Player,id,b.Revision,offers[b.Source],choice.Picker,choice.Request,b.Phase,
            f.Kind==StoryKind.Finished ? b.Reason : StoryReason.None,campaign,effects);
        if (!fact.Valid()) throw new InvalidDataException("Invalid accepted story storage event");
        recorder.Enqueue(fact);
        recorded.Add(id,fact);
        campaign=StoryProjection.Merge(campaign,campaign,effects);
    }
}
