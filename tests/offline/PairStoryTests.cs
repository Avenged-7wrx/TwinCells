using System.Text.Json;
using TwinCells.Pairs;
using TwinCells.Story;
using static TwinCells.Tests.Offline.StoryDiskFixture;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static partial class PairTests
{
    private static readonly byte[] StoryWorld = Image("shared",0,new(Items:2),new(Items:2));
    private static PairRevision OldStoryPair(Fixture f)
    {
        using var s = f.Store(A.Value[4..],A,B);
        return s.Commit(Coop,true,Summary,new() { [PairStore.World]=StoryWorld, [A.HeroFile]=Hero(A,3,13).Encode(),
            [B.HeroFile]=Hero(B,4,24).Encode(), [PairStore.Custom]="{\"rule\":73}"u8.ToArray() });
    }

    // Protocol 110 refuses an Ordinary header with a loot file. Exercise both
    // real extensions together using a mode-1 save and two fresh hero proofs.
    public static void TestPairStoryAndLootCut(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var summary = Summary with { CoopMode=1, CoopDifficulty=2 };
        using (var seed = f.Store(A.Value[4..],A,B))
            seed.Commit(Coop,true,summary,new() { [PairStore.World]=StoryWorld, [A.HeroFile]=Hero(A,3,13).Encode(),
                [B.HeroFile]=Hero(B,4,24).Encode(), [PairStore.SharedLoot]=JsonSerializer.SerializeToUtf8Bytes(new PairSharedLoot(1,2,73)) });
        using var wire = new Cable(f,A,B,Codec);
        wire.Host.CanStartLoot=wire.Client.CanStartLoot=_=>true;
        wire.HostOptions=wire.ClientOptions=new(17,0,TwinCells.Difficulty.CoopDifficulty.Normal,1,TwinCells.Difficulty.CoopDifficulty.Normal);
        var (a,b) = StoryPlay(wire);
        foreach (var seat in new[]{wire.Left,wire.Right})
        {
            seat.BeginContinue();
            seat.RestoreLocal(summary.Seed,summary.Run,(_,_)=>{},v=>Equal(73,v,"shared bank restored"));
        }
        a.Enqueue(PairAward(a.Player));
        b.Enqueue(PairAward(b.Player));
        var cut = Guid.NewGuid();
        var digest = wire.Right.FreezeHero(cut,summary.Seed,summary.Run,Hero(B,4,28));
        wire.Left.Save(StoryWorld,summary,Hero(A,3,17),loot:new(1,2,75),proof:new(cut,digest));
        wire.Left.Flush();
        OpenStoryWindow(wire);
        var head = wire.Right.Store.Head!;
        True(PairStore.Playable(head,out var loot) && loot == new PairSharedLoot(1,2,75) &&
             PairStoryData.From(head)?.Lane(B).Facts.Single().Picker == B.Value &&
             HeroRecord.Read(head.Files[B.HeroFile],B).Fields!.Cells==28,"addressed story, hero and bank confirmed together");
    }

    private static StoryFact PairAward(StoryPlayer p,int n=1) => Award(p,n) with {
        Id = new(Coop,Session,1,1,1,n,n,StoryKind.Commit,0), Picker = B.Value };
    private static (StoryRecorder A, StoryRecorder B) StoryPlay(Cable wire)
    {
        wire.Synced(); wire.Host.Play(true); wire.Drain();
        var binding = wire.Left.StoryStorage(Coop,2)!;
        Equal(binding,wire.Right.StoryStorage(Coop,2),"both selected the same parent and owner slots");
        True(wire.Left.BindStory(binding with {BaseRevision=44}) == null,"refuse stale reward revision");
        True(wire.Right.BindStory(binding with {PairKey=new string('a',64)}) == null,"refuse wrong pair key");
        return (wire.Left.BindStory(binding)!,wire.Right.BindStory(binding)!);
    }

    private static void OpenStoryWindow(Cable cable)
    {
        cable.Host.Boundary(true,"door-17"); cable.Client.Boundary(true,"door-17"); cable.Synced();
    }

    public static void TestPairStoryRoleReversalColdProfilesAndIsolation(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var old = OldStoryPair(f);
        var solo = Path.Combine(f.Path,"user_0.dat");
        var manual = Live(Dir(f.Path));
        File.WriteAllBytes(solo,Image("solo",701,Empty)); File.WriteAllBytes(manual,Image("manual",903,Empty));
        var controls = new[]{solo,manual}.Select(p => Hash(File.ReadAllBytes(p))).ToArray();
        string tip;
        StoryPlayer local;
        using (var ab = new Cable(f,A,B,Codec))
        {
            var (a,b) = StoryPlay(ab); local = a.Player;
            a.Enqueue(PairAward(a.Player)); b.Enqueue(PairAward(b.Player));
            var pending = b.Checkpoint();
            True(pending.Saved != pending.Durable && pending.Durable.Number == 1,"peer proof pending despite materialised local field");
            Equal(old.Hash,ab.Right.Revision,"partner did not publish a world");
            ab.Left.Save(StoryWorld,Summary,Hero(A,7,27)); ab.Left.Flush();
            ab.Host.Refresh(); ab.Drain();
            Equal(old.Hash,ab.Left.Revision,"closed combat boundary retained old HEAD");
            ab.Host.Boundary(true,"story"); ab.Client.Boundary(true,"story");
            bool lost = false;
            while (ab.Wire.Count != 0)
            {
                var (toHost,line) = ab.Wire.Peek();
                if (toHost && line.StartsWith("PAIR_ACK|") && line.EndsWith(ab.Left.Revision) && ab.Left.Revision != old.Hash)
                { ab.Wire.Dequeue(); lost=true; }
                else ab.Step();
            }
            True(lost && ab.Host.View.Status != PairCopy.Ready,"lost ACK kept sender waiting");
            long payload = ab.Host.SentBytes+ab.Client.SentBytes;
            ab.Host.Refresh(); ab.Synced();
            Equal(payload,ab.Host.SentBytes+ab.Client.SentBytes,"ACK retry sent no payload");
            tip = ab.Left.Revision!;
            var live = ab.Right.Store.Read(tip);
            var ext = PairStoryData.From(live)!;
            True(ext.Players.Length==2 && ext.RewardRevision==1 && ext.Lane(A).Facts.Single().Picker==B.Value,"typed source, picker and revision");
            True(live.Files[PairStore.Custom].SequenceEqual(old.Files[PairStore.Custom]) && !live.Files.ContainsKey(PairStore.SharedLoot),"ordinary rules preserved without a foreign bank");
            True(live.Files[PairStore.World].SequenceEqual(StoryWorld),"immutable shared native image");
            foreach (var r in new[]{a,b}) { var h=r.Checkpoint(); Equal(h.Durable,h.Saved,"reopened personal SAVED"); }
        }
        foreach (var (id,peer) in new[]{(A,B),(B,A)})
        {
            using var offline = new PairSession(f.Store(id.Value[4..],id,peer),true,Codec);
            var first = offline.Content(PairStore.World)!;
            var before=Chunks(StoryWorld); var after=Chunks(first);
            foreach (var i in before.Keys)
                if (i is 0 or 2) Equal(Unheap(before[i]) with {Story=new(3)},Unheap(after[i]),"only the earned native item changed");
                else True(before[i].SequenceEqual(after[i]),"unreviewed native chunk "+i);
            True(first.SequenceEqual(offline.Content(PairStore.World)!),"offline repeated read bytes stable");
        }
        using (var ba = new Cable(f,B,A,Codec))
        {
            StoryPlay(ba);
            foreach (var (s,id,weapon,cells) in new[]{(ba.Left,B,8,28),(ba.Right,A,7,27)})
            {
                s.BeginContinue(); s.RestoreLocal(Summary.Seed,Summary.Run,(actual,h) => {
                    Equal(id,actual,"stable owner"); var fields=h.Fields!;
                    Equal((byte)weapon,fields.Inventory.Hxbit[0],"own weapon"); Equal("Blueprint"+weapon,fields.Blueprints.Single(),"own blueprint");
                    Equal(cells,fields.Cells,"own pocket cells");
                });
            }
            Equal(tip,ba.Left.Revision,"role swap selected exact story HEAD");
        }
        using (var ac = new Cable(f,A,C,Codec))
        {
            ac.Synced(); True(ac.Left.Revision==null && ac.Left.Content(PairStore.World)==null,"AC cold and empty");
            True(local!=PairStoryLane.Owner(ac.Left.Players,A),"separate pair slot for same player");
        }
        True(controls.SequenceEqual(new[]{solo,manual}.Select(p=>Hash(File.ReadAllBytes(p)))),"manual and solo SHA-256 unchanged");
    }

    public static void TestPairStoryTerminalAndBothPersonalCarryovers(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var old = OldStoryPair(f);
        using var ab = new Cable(f,A,B,Codec);
        var (a,b) = StoryPlay(ab);
        var route = new StorySource(StoryRoute.FountainCredits,StoryItem.None,"fountain",0);
        foreach (var r in new[]{a,b})
        {
            var action = PairAward(r.Player) with {Offer=route,Effects=Empty};
            r.Enqueue(action);
            var steps = StoryRoutes.Steps(route.Route);
            for (int i=0;i<steps.Length;i++)
            {
                var step = action with {Id=action.Id with {Kind=StoryKind.Step,Step=i},Phase=steps[i]};
                r.Enqueue(step);
                r.Enqueue(step with {Id=step.Id with {Kind=StoryKind.Finished},Viewing=r==b && steps[i]==StoryPhase.Credits ? StoryReason.NativeSkip : StoryReason.Watched});
                r.Enqueue(step with {Id=step.Id with {Kind=StoryKind.Advance}});
            }
        }
        Reject<IOException>(()=>ab.Left.Save(StoryWorld,Summary,Hero(A,1,1)));
        Equal(old.Hash,ab.Left.Revision,"terminal cannot publish a continuing run");
        var image=Image("between",0,null,new(Items:2));
        ab.Left.Save(image,Summary with {Run=0,Seed=0,Level=""},null,new(71,5,17,"host carry",null,null));
        ab.Left.Flush(); OpenStoryWindow(ab);
        var tip=ab.Left.Store.Head!;
        True(!tip.Manifest.HasRun && tip.Hash==ab.Right.Revision,"confirmed between-runs generation");
        foreach (var (r,own,count) in new[]{(a,A,17),(b,B,28)})
        {
            var h=r.Checkpoint();
            True(h.Saved==h.Durable && h.Retired(Coop),"disk terminal and source tombstone survived");
            Equal(own==A ? StoryReason.Watched : StoryReason.NativeSkip,h.Facts.Single(x=>x.Phase==StoryPhase.Credits && x.Id.Kind==StoryKind.Finished).Viewing,"personal viewing");
            var hero=HeroRecord.Read(tip.Files[own.HeroFile],own);
            True(hero.Fields==null && hero.Profile!.DeathCells==count,"vanilla starter and personal carryover");
        }
        True(!ab.Left.CanContinue(out _),"completed campaign cannot Continue");
    }

    public static void TestPairStoryReceiptFaultsAndStaleWriter(TestContext ctx)
    {
        using var f = new Fixture(ctx); var old=OldStoryPair(f);
        var store=f.Store(A.Value[4..],A,B);
        var active=new PairStoryStore(store,Coop,Codec); var fact=PairAward(active.Player);
        foreach (var point in new[]{"before-story-receipt","after-story-receipt","before-story-replace","after-story-replace"})
        {
            store.Checkpoint = p=>{ if(p==point) throw new IOException("injected disk full"); };
            if (point.EndsWith("receipt")) Reject<IOException>(()=>active.Append(StoryCursor.Empty,fact));
            else Reject<IOException>(()=>active.Checkpoint());
            Equal(old.Hash,store.Head!.Hash,"old HEAD after "+point);
        }
        store.Checkpoint=null;
        var c=active.Append(StoryCursor.Empty,fact);
        Equal(c,active.Read().Durable,"same receipt after lost completion");
        Reject<IOException>(()=>active.Append(StoryCursor.Empty,PairAward(active.Player,2)));
        Reject<IOException>(()=>active.Append(c,fact with {Request=9}));
        Reject<InvalidDataException>(()=>active.Append(c,fact with {Player=PairStoryLane.Owner(store.Identity,B)}));
        store.Dispose();
        using var ac=f.Store(A.Value[4..],A,C);
        Reject<IOException>(()=>active.Append(c,PairAward(active.Player,2)));
        True(ac.Head==null && !ac.HasLocalStory,"retired AB writer cannot alter AC");
        using var reopened=new PairSession(f.Store(A.Value[4..],A,B),false,Codec);
        Equal(3,Codec.Inspect(reopened.Content(PairStore.World)!).Profile.Items,"offline pending projection recovered");
        Equal(old.Hash,reopened.Revision,"unconfirmed effect stayed pending");
    }

    public static void TestPairStoryForkSelectsOnlyVotedHistory(TestContext ctx)
    {
        using var f=new Fixture(ctx); var old=OldStoryPair(f);
        using(var setup=new Cable(f,A,B,Codec)) setup.Synced();
        PairRevision Branch(PlayerId local,PlayerId peer,int n)
        {
            using var s=f.Store(local.Value[4..],local,peer);
            var files=new Dictionary<string,byte[]>(old.Files);
            var lanes=new[]{local,peer}.Select(id=>{
                var lane=PairStoryLane.Empty(s.Identity,id);
                return lane with {Facts=[PairAward(lane.Player,n)]};
            }).ToArray();
            files[PairStore.Story]=PairStoryData.Encode(s.Identity,Coop,Codec.Inspect(StoryWorld),lanes);
            return s.Commit(Coop,true,Summary,files);
        }
        var left=Branch(A,B,1); var right=Branch(B,A,2);
        using (var ab=new Cable(f,A,B,Codec))
        {
            ab.Drain(); Equal(PairCopy.Fork,ab.Host.View.Status,"divergence visible");
            var stale=new PairStoryStore(ab.Left.Store,Coop,Codec);
            var log=stale.Read(); stale.Append(log.Durable,PairAward(stale.Player,3));
            var winning=new PairStoryStore(ab.Right.Store,Coop,Codec);
            winning.Append(winning.Read().Durable,PairAward(winning.Player,4));
            ab.Host.Vote(right.Hash); ab.Client.Vote(right.Hash); ab.Synced();
            var m=ab.Left.Store.Head!;
            Equal(right.Hash,m.Manifest.SelectedStoryParent,"explicit payload selection");
            True(new[]{m.Manifest.Parent,m.Manifest.MergeParent}.ToHashSet().SetEquals([left.Hash,right.Hash]),"both parent links");
            Reject<IOException>(()=>stale.Read());
            foreach (var s in new[]{ab.Left.Store,ab.Right.Store})
            {
                var picked=PairStoryStore.Local(s,s.Head,out _);
                var ids=picked.Facts.Select(f=>f.Id.Source).ToArray();
                True(ids.SequenceEqual(s==ab.Left.Store ? new long[]{2} : new long[]{2,4}),"only the voted tip keeps its pending suffix");
                True(s.HasObject(left.Hash) && s.HasObject(right.Hash),"both original forks retained");
            }
        }
        var root=Path.Combine(f.Path,A.Value[4..],"TwinCells","Pairs","v1",new PairIdentity(A,B).Key);
        File.WriteAllText(Path.Combine(root,"HEAD"),"torn");
        using var cold=f.Store(A.Value[4..],A,B);
        Equal(right.Hash,cold.ReopenStoryHead()!.Manifest.SelectedStoryParent,"corrupt HEAD recovered last published fork decision");
        using var coldWinner=new PairSession(f.Store(B.Value[4..],B,A),false,Codec);
        True(coldWinner.StoryPending && PairStoryStore.Local(coldWinner.Store,coldWinner.Store.Head,out var published).Facts.Length==2 &&
            published.Facts.Length==1,"winning suffix still pending on offline reopen");
    }

    public static void TestPairStoryReceiptAfterDraftSurvivesForkVote(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var old=OldStoryPair(f);
        string tip;
        using (var ab=new Cable(f,A,B,Codec))
        {
            var (a,b)=StoryPlay(ab);
            foreach (var r in new[]{a,b}) r.Enqueue(PairAward(r.Player));
            ab.Left.Save(StoryWorld,Summary,Hero(A,7,27)); ab.Left.Flush();
            a.Enqueue(PairAward(a.Player,2)); a.Flush();
            OpenStoryWindow(ab);
            tip=ab.Left.Revision!;
            var h=a.Checkpoint();
            True(tip!=old.Hash && h.Saved.Number==1 && h.Durable.Number==2,"post-draft receipt remains pending after publication");
        }
        using (var other=f.Store("alternative",B,A))
        using (var host=f.Store(A.Value[4..],A,B))
        {
            Copy(other,old); other.Reconcile(old.Hash);
            var fork=other.Commit(Coop,true,Summary with {Level="alternative"},new(old.Files));
            Copy(host,fork);
            Equal(PairChoice.Conflict,host.Compare(fork.Hash),"independent branch");
            Equal(tip,host.Merge(fork.Hash,tip).Manifest.SelectedStoryParent,"voted for confirmed draft");
        }
        using var cold=f.Store(A.Value[4..],A,B);
        var durable=PairStoryStore.Local(cold,cold.ReopenStoryHead(),out var published);
        True(published.Facts.Length==1 && durable.Facts.Select(x=>x.Id.Source).SequenceEqual(new long[]{1,2}),
            "receipt written after the draft is still durable after a vote and offline reopen");
    }

    public static void TestPairStoryNativeReadbackPrecedesIncomingHeadAndAck(TestContext ctx)
    {
        using var f=new Fixture(ctx); var old=OldStoryPair(f);
        using (var setup=new Cable(f,A,B,Codec)) setup.Synced();
        string changed;
        using (var a=f.Store(A.Value[4..],A,B))
        {
            var files=new Dictionary<string,byte[]>(old.Files);
            var impossible=new StoryFields(new(8),new(8));
            files[PairStore.Story]=PairStoryData.Encode(a.Identity,Coop,impossible,PairStoryLane.Empty(a.Identity,A),PairStoryLane.Empty(a.Identity,B));
            changed=a.Commit(Coop,true,Summary,files).Hash;
        }
        using var ab=new Cable(f,A,B,Codec);
        Action? gameThread=null;
        ab.Client.OnStoryThread=callback=>gameThread=callback;
        ab.Drain();
        True(gameThread!=null && ab.Right.Revision==old.Hash,"receiver staged and waited for field verification");
        Reject<InvalidDataException>(()=>gameThread!());
        True(ab.Right.Revision==old.Hash && !ab.Trace.Any(s=>s.StartsWith("PAIR_ACK|") && s.EndsWith(changed)),"field mismatch cannot publish or ACK");
    }

    public static void TestPairStoryBetweenRunsColdRejoinAndNewWorld(TestContext ctx)
    {
        using var f=new Fixture(ctx); OldStoryPair(f);
        string ended;
        using (var ab=new Cable(f,A,B,Codec))
        {
            var (a,b)=StoryPlay(ab);
            foreach(var r in new[]{a,b}) r.Enqueue(PairAward(r.Player));
            ab.Left.Save(Image("ending",0,null),Summary with {Seed=0,Run=0,Level=""},null,new(71,5,17,"host carry",null,null));
            ab.Left.Flush(); OpenStoryWindow(ab); ended=ab.Left.Revision!;
        }
        using (var off=new PairSession(f.Store(B.Value[4..],B,A),true,Codec))
        {
            True(!off.CanContinue(out _) && off.Revision==ended,"offline between-runs head");
            Equal(1,Codec.Inspect(off.Content(PairStore.World)!).Profile.Items,"offline between-runs profile");
        }
        using var ba=new Cable(f,B,A,Codec); ba.Synced();
        ba.Host.Play(false); ba.Drain();
        True(ba.Left.CoopId!=Coop && ba.Left.CoopId==ba.Right.CoopId,"new world in the same pair");
        foreach (var s in new[]{ba.Left,ba.Right})
        {
            s.BeginNewGame();
            var own=s.LoadingHero();
            True(own.Fields==null && own.Profile!.DeathCells==(s==ba.Left?28:17),"fresh-run own carryover from original role");
            s.FinishProfile();
        }
        var binding=ba.Left.StoryStorage(ba.Left.CoopId!,2)!;
        Equal(1L,binding.BaseRevision,"confirmed reward revision across fresh run");
        var recorder=ba.Left.BindStory(binding)!;
        var h=recorder.Checkpoint();
        True(h.Saved==h.Durable && h.Facts.Single().Id.CoopId==Coop,"retained source addressed to departed world");
    }
}
