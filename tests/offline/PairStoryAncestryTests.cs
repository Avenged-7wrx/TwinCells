using System.Security.Cryptography;
using System.Text.Json;
using TwinCells.Pairs;
using TwinCells.Story;
using static TwinCells.Tests.Offline.StoryDiskFixture;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static partial class PairTests
{
    private static StoryFact[] RuneHistory(StoryPlayer player, int awards)
    {
        StorySource[] runes = [new(StoryRoute.Vine,StoryItem.LadderKey,"vine",0),
            new(StoryRoute.Ram,StoryItem.BreakableGroundKey,"ram",0), new(StoryRoute.Spider,StoryItem.WallJumpKey,"spider",0),
            new(StoryRoute.Explorer,StoryItem.ExploKey,"explorer",0)];
        var facts = new List<StoryFact>();
        for (int i=0; i<awards; i++)
        {
            var commit = PairAward(player,i+1) with {Offer=runes[i],Effects=new(StoryProgress.Bit(runes[i].Item))};
            facts.Add(commit with {Id=commit.Id with {Kind=StoryKind.Permit},Revision=i,Effects=Empty});
            facts.Add(commit);
        }
        return facts.ToArray();
    }

    private static void HistoryShape(TestContext ctx,bool fold,int skipped,string votes,TextWriter table)
    {
        using var f = new Fixture(ctx);
        Cable Link(string host,string peer) => new(f,A,B,Codec,peer,host);
        var root = OldStoryPair(f);
        string originalA=A.Value[4..], originalB=B.Value[4..];
        using (var common=Link(originalA,originalB)) common.Synced();
        int publishedAwards=fold ? 3 : 0;
        using (var earn=f.Store(originalA,A,B))
        {
            var files = new Dictionary<string,byte[]>(root.Files);
            files[PairStore.World]=Image("kept",45,new(Items:2),new(Items:2));
            files[A.HeroFile]=Hero(A,7,27).Encode(); files[B.HeroFile]=Hero(B,8,28).Encode();
            if (fold)
            {
                var lanes = new[]{A,B}.Select(id=>{
                    var lane=PairStoryLane.Empty(earn.Identity,id);
                    return lane with {Facts=RuneHistory(lane.Player,publishedAwards)};
                }).ToArray();
                files[PairStore.Story]=PairStoryData.Encode(earn.Identity,Coop,Codec.Inspect(files[PairStore.World]),lanes);
            }
            earn.Commit(Coop,true,Summary,files);
        }
        string left="alternateA", right="alternateB";
        using (var alternate=Link(originalA,right)) alternate.Synced();
        using (var alternate=Link(left,right)) alternate.Synced();
        PairRevision anchor;
        var originals=new Dictionary<PlayerId,string>();
        using (var earn=Link(originalA,originalB))
        {
            earn.Synced(); anchor=earn.Left.Store.Head!;
            Equal(0L,PairStoryData.From(anchor)?.Lane(A).Offset ?? 0L,"receipt predates the first fold");
            foreach (var s in new[]{earn.Left,earn.Right})
            {
                var w=new PairStoryStore(s.Store,Coop,Codec);
                var cursor=w.Checkpoint().Saved;
                var facts=RuneHistory(w.Player,publishedAwards+1);
                foreach (var fact in facts.TakeLast(2)) cursor=w.Append(cursor,fact);
                Equal(MatrixCursor(facts),w.Checkpoint().Durable,"earned before either alternate advanced");
                originals[s.Players.Local]=PairFiles.Hash(File.ReadAllBytes(StoryReceipt(s.Store,anchor.Hash)));
            }
        }
        var spine=new List<string>{anchor.Hash};
        // The extra linear child is the HEAD for a linear control. For a vote,
        // exactly 'skipped' ordinary children separate the receipt from its voted parent.
        int children=skipped+(votes.Length==0?1:0)+(fold?1:0);
        string keptWorld="kept";
        using (var alternate=f.Store(left,A,B))
        {
            for (int i=0;i<children;i++)
            {
                var previous=alternate.Head!;
                var files=new Dictionary<string,byte[]>(previous.Files);
                keptWorld="kept-"+i;
                files[PairStore.World]=Image(keptWorld,52+i,new(Items:2),new(Items:2));
                if (fold)
                {
                    var lanes=PairStoryData.From(previous)!.Players.Select(p=>p.History.Compact()).ToArray();
                    True(lanes.All(l=>l.Offset>0),"a real fold between the receipt and HEAD");
                    files[PairStore.Story]=PairStoryData.Encode(alternate.Identity,Coop,Codec.Inspect(files[PairStore.World]),lanes);
                }
                var next=alternate.Commit(Coop,true,Summary,files);
                Equal(fold,next.Manifest.StoryFile!=null,"foreign device checkpoint format");
                spine.Add(next.Hash);
            }
        }
        using (var alternate=Link(left,right)) alternate.Synced();
        foreach (char winner in votes)
        {
            bool hostWins=winner=='H';
            string outsider="fork-"+spine.Count;
            using (var other=f.Store(outsider,hostWins?B:A,hostWins?A:B))
            {
                Copy(other,root); other.Reconcile(root.Hash);
                var files=new Dictionary<string,byte[]>(root.Files);
                files[PairStore.World]=Image(outsider,71,Empty,Empty);
                other.Commit(Coop,true,Summary,files);
            }
            if (hostWins) right=outsider; else left=outsider;
            using var vote=Link(left,right); vote.Drain();
            Equal(PairCopy.Fork,vote.Host.View.Status,"host offered both worlds");
            Equal(PairCopy.Fork,vote.Client.View.Status,"peer offered both worlds");
            vote.Host.Vote(spine[^1]); vote.Client.Vote(spine[^1]); vote.Synced();
            Equal(spine[^1],vote.Left.Store.Head!.Manifest.SelectedStoryParent,"kept world won the vote");
            spine.Add(vote.Left.Revision!);
        }
        string head=spine[^1];
        void Relay(string a,string b,bool newHost)
        {
            // These relays must later serve the entire selected delta to the
            // returning owners. Start the ordinary comparison at the common G1.
            using (var relay=f.Store(newHost?a:b,newHost?A:B,newHost?B:A))
            { Copy(relay,root); relay.Reconcile(root.Hash); }
            using var transfer=Link(a,b);
            transfer.Synced();
            var fresh=(newHost?transfer.Left:transfer.Right).Store;
            foreach (string h in spine)
            {
                True(fresh.HasHeader(h) && (h==head || !fresh.HasObject(h)),"fresh copy holds ancestor headers and only the tip payload");
                True(transfer.DeliveredHeader(h),"header supplied at each distance");
            }
        }
        Relay("relayA",right,true); Relay(left,"relayB",false);
        foreach (var seats in new[]{("relayA",originalB),(originalA,"relayB")})
        {
            using var transfer=Link(seats.Item1,seats.Item2); transfer.Synced();
            foreach (var h in spine.Skip(1))
                True(transfer.DeliveredHeader(h),
                    "a fresh relay actually supplied the skipped header to the returning owner");
        }
        void Check(PairSession s,bool confirmed)
        {
            var writer=new PairStoryStore(s.Store,Coop,Codec);
            var expected=RuneHistory(writer.Player,publishedAwards+1);
            var cut=writer.Checkpoint();
            Equal(MatrixCursor(expected),cut.Durable,"all addressed facts on the kept branch");
            Equal(MatrixCursor(confirmed?expected:expected[..^2]),cut.Saved,"exact confirmed cut");
            int items=fold?31:3;
            var chunks=Chunks(s.Content(PairStore.World)!);
            foreach (int i in new[]{0,2}) Equal(items,Unheap(chunks[i]).Story.Items,"runes on native profile and run");
            Equal(keptWorld,Unheap(chunks[0]).Weapon,"voted world on cold read");
            Equal(originals[s.Players.Local],PairFiles.Hash(File.ReadAllBytes(StoryReceipt(s.Store,anchor.Hash))),"original receipt bytes");
        }
        foreach (var (pc,id,peer) in new[]{(originalA,A,B),(originalB,B,A)})
        {
            using var store=f.Store(pc,id,peer);
            using var returned=new PairSession(store,id==A,Codec);
            Equal(head,returned.Revision,"fresh relay delivered the chosen HEAD"); Check(returned,false);
            // Recreate the digest-valid empty carry written by fix 4 on the missed vote.
            byte[] seal=JsonSerializer.SerializeToUtf8Bytes(new {Parent=head,World="",Lane=(object?)null});
            File.WriteAllBytes(StoryReceipt(store,head),[..SHA256.HashData(seal),..seal]);
        }
        for (int mask=0;mask<=3;mask++)
        {
            foreach (var (pc,id,peer,bit) in new[]{(originalA,A,B,1),(originalB,B,A,2)})
            {
                if (mask==2)
                {
                    // A more recent, valid permit still cannot hide the older commit.
                    using var disk=f.Store(pc,id,peer);
                    var lane=PairStoryData.From(disk.Head)?.Lane(id).Compact() ?? PairStoryLane.Empty(disk.Identity,id);
                    var shortLane=lane with {Facts=[..lane.Facts,RuneHistory(lane.Player,publishedAwards+1)[^2]]};
                    byte[] data=JsonSerializer.SerializeToUtf8Bytes(new {Parent=head,World=Coop,Lane=shortLane});
                    File.WriteAllBytes(StoryReceipt(disk,head),[..SHA256.HashData(data),..data]);
                }
                using var start=new PairSession(f.Store(pc,id,peer),id==A,Codec);
                start.Reconcile(head); start.AcceptPlay(head,Coop,true); start.BeginContinue();
                var marker=Path.Combine(start.Store.Root,"loading-v2");
                True(!File.Exists(marker),"eligible ancestor protects the first Continue");
                if ((mask&bit)==0) RestoreMatrixHero(start,id);
                else File.WriteAllText(marker,head); // An earlier binary could already have armed this marker.
            }
            foreach (var (pc,id,peer) in new[]{(originalA,A,B),(originalB,B,A)})
            {
                using var cold=new PairSession(f.Store(pc,id,peer),id==A,Codec);
                Equal(head,cold.Revision,"interrupted Continue cold-opened the exact kept HEAD without a partner");
                True(!File.Exists(Path.Combine(cold.Store.Root,"loading-v2")),"cold recovery retired the marker");
                Check(cold,false);
            }
        }
        string child;
        using (var confirm=Link(originalA,originalB))
        {
            StoryPlay(confirm);
            confirm.Left.Save(confirm.Left.Content(PairStore.World)!,Summary,Hero(A,7,27)); confirm.Left.Flush(); OpenStoryWindow(confirm);
            child=confirm.Left.Revision!;
            Equal(head,confirm.Left.Store.Head!.Manifest.Parent,"next checkpoint attested the kept world");
        }
        foreach (var (pc,id,peer) in new[]{(originalA,A,B),(originalB,B,A)})
        {
            using var cold=new PairSession(f.Store(pc,id,peer),id==A,Codec);
            Equal(child,cold.Revision,"both published the same child"); Check(cold,true);
        }
        for (int mask=0;mask<=3;mask++)
            table.WriteLine($"{fold}\t{skipped}\t{(votes==""?"linear":votes)}\t{mask}\t{spine.Count-1}\t{head}\t{child}\tPASS");
    }

    public static void TestPairStoryAncestryMatrix(TestContext ctx)
    {
        using var table=new StreamWriter(Path.Combine(ctx.Need("TempDir"),"pair-story-ancestry.tsv"));
        table.WriteLine("foldBetween\tskipped\tvotes\tcontinueMask\theaderDistance\tkeptHash\tconfirmedHash\tresult");
        foreach (bool fold in new[]{false,true})
        foreach (int skipped in Enumerable.Range(0,4))
        foreach (string votes in new[]{"","H","P","HP","PH"})
        {
            try { HistoryShape(ctx,fold,skipped,votes,table); }
            catch (Exception ex) { throw new TestFailure($"fold={fold} skipped={skipped} votes={votes}: {ex}"); }
        }
        ctx.Note("160 ancestry sequences across 40 foreign-device histories and four Continue masks");
    }

    public static void TestPairStoryUnavailableAncestorAnswersOnce(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var root=OldStoryPair(f);
        var chain=new List<PairRevision>{root};
        using (var source=f.Store("full",A,B))
        {
            Copy(source,root); source.Reconcile(root.Hash);
            for (int i=2;i<=6;i++) chain.Add(Commit(source,(byte)i));
        }
        using (var thin=f.Store("thin",A,B))
        {
            thin.KeepHeader(chain[^2].Hash,chain[^2].Header);
            Copy(thin,chain[^1]); thin.Reconcile(chain[^1].Hash);
        }
        string old;
        using (var other=f.Store("other",B,A))
        {
            Copy(other,root); other.Reconcile(root.Hash);
            var writer=new PairStoryStore(other,Coop,Codec);
            writer.Append(StoryCursor.Empty,PairAward(writer.Player));
            old=Commit(other,19).Hash;
        }
        for (int round=0;round<2;round++)
        {
            using var wire=new Cable(f,A,B,Codec,"other","thin"); wire.Drain();
            var g4=chain[3].Hash;
            Equal(PairCopy.Fork,wire.Client.View.Status,"unproved descent keeps both candidates selectable");
            wire.Client.Vote(chain[^1].Hash); wire.Drain();
            Equal(PairCopy.Error,wire.Client.View.Status,"unavailable G4 left Receiving");
            True(wire.Client.View.Detail!.Contains(g4) && wire.Trace.Any(l=>l.EndsWith("|"+g4+"|"+chain[^1].Hash) &&
                l.StartsWith("PAIR_NOHEADER|")),"explicit refusal names requested G4 and advertised G6");
            Equal(old,wire.Right.Revision,"refused proof preserved the G2 save");
            Equal(chain[^1].Hash,wire.Left.Revision,"serving worker kept its own G6");
            int requests=wire.Trace.Count(l=>l.StartsWith("PAIR_WANT|") && l.Contains("|"+g4+"|"));
            True(requests>0,"peer actually asked for G4");
            for (int i=0;i<4;i++) { wire.Host.Refresh(); wire.Client.Refresh(); wire.Drain(); }
            Equal(requests,wire.Trace.Count(l=>l.StartsWith("PAIR_WANT|") && l.Contains("|"+g4+"|")),"refresh did not repeat the refused pull");
            Equal(PairCopy.Error,wire.Client.View.Status,"refusal remains visible");
        }
        using var recovered=new Cable(f,A,B,Codec,"other","full"); recovered.Drain();
        Equal(PairCopy.Fork,recovered.Client.View.Status,"next physical connection can resolve the fork");
        recovered.Host.Vote(chain[^1].Hash); recovered.Client.Vote(chain[^1].Hash); recovered.Synced();
        recovered.Host.Play(true); recovered.Drain();
        True(recovered.Host.Playing && recovered.Client.Playing,"both continued with the full-history copy");
    }

    public static void TestPairStoryLegacyVoteAndSparseHeaderProof(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var root=OldStoryPair(f);
        using var left=f.Store("left",A,B); using var right=f.Store("right",B,A);
        Copy(left,root); left.Reconcile(root.Hash); Copy(right,root); right.Reconcile(root.Hash);
        var leftParent=Commit(left,2); var rightParent=Commit(right,3);
        var a=Commit(left,4); var b=Commit(right,4); // Distinct ancestry, identical saved payload.
        left.KeepHeader(rightParent.Hash,rightParent.Header); Copy(left,b);
        var explicitVote=left.Merge(b.Hash,b.Hash);
        Equal(b.Hash,explicitVote.Manifest.SelectedStoryParent,"even an ordinary tied payload records the actual choice");
        var oldHeader=JsonSerializer.SerializeToUtf8Bytes(explicitVote.Manifest with {SelectedStoryParent=null});
        var oldHash=PairFiles.Hash(oldHeader);
        using (var owner=f.Store(A.Value[4..],A,B))
        {
            var writer=new PairStoryStore(owner,Coop,Codec);
            var facts=RuneHistory(writer.Player,2);
            var cursor=StoryCursor.Empty;
            foreach (var fact in facts[..2]) cursor=writer.Append(cursor,fact);
            Copy(owner,leftParent); owner.Reconcile(leftParent.Hash);
            foreach (var fact in facts[2..]) cursor=writer.Append(cursor,fact);
            foreach (var r in new[]{a,b,rightParent}) owner.KeepHeader(r.Hash,r.Header);
            owner.Import(oldHash,oldHeader,explicitVote.Files); owner.Reconcile(oldHash);
            Equal(MatrixCursor(facts[..2]),new PairStoryStore(owner,Coop,Codec).Read().Durable,
                "unmarked int6 vote keeps the common G1 receipts and excludes the uncertain fork");
        }
        // A prior transfer can leave a sibling absent while the other arm is
        // fully proven. Only the requested arm needs to exist to serve its bytes.
        var unrelated=Commit(right,9);
        foreach (bool preview in new[]{false,true})
        {
            using var sparse=new PairStore(Path.Combine(f.Path,"sparse-"+preview),new(A,B),GamePin){StoryPreview=preview};
            foreach (var r in new[]{root,leftParent,a,b}) sparse.KeepHeader(r.Hash,r.Header);
            Copy(sparse,explicitVote); sparse.Reconcile(explicitVote.Hash);
            True(!sparse.HasHeader(rightParent.Hash),"sibling is absent");
            Equal(preview,sparse.IsPublishedAncestor(leftParent.Hash),"preview path proof and int6 all-parent permission");
            sparse.KeepHeader(unrelated.Hash,unrelated.Header);
            True(!sparse.IsPublishedAncestor(unrelated.Hash),"a cached unrelated header is outside the advertised DAG");
        }
    }

    public static void TestPairStoryReceiptBeyondOrdinaryComparisonLimit(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var first=OldStoryPair(f);
        using var s=new PairStore(Path.Combine(f.Path,A.Value[4..]),new(A,B),GamePin){StoryPreview=true};
        var writer=new PairStoryStore(s,Coop,Codec);
        var facts=RuneHistory(writer.Player,1);
        var earned=StoryCursor.Empty;
        foreach (var fact in facts) earned=writer.Append(earned,fact);
        var headerDir=Directory.CreateDirectory(Path.Combine(s.Root,"headers"));
        string previous=first.Hash;
        for (int i=1;i<=PairStore.HistoryLimit+1;i++)
        {
            var m=first.Manifest with {Generation=i+1,Parent=previous};
            var header=JsonSerializer.SerializeToUtf8Bytes(m);
            previous=PairFiles.Hash(header);
            if (i<=PairStore.HistoryLimit) File.WriteAllBytes(Path.Combine(headerDir.FullName,previous),header);
            else s.Import(previous,header,first.Files);
        }
        Equal(PairChoice.Incoming,s.Reconcile(previous),"proved the distant descendant with a local receipt");
        Equal(earned,new PairStoryStore(s,Coop,Codec).Checkpoint().Durable,"distant carry has the exact permit and commit");
        True(s.IsPublishedAncestor(first.Hash),"direct request for the distant header is provable");
        s.ArmLoad();
        True(!File.Exists(Path.Combine(s.Root,"loading-v2")),"distant receipt protects Continue");
    }

    public static void TestPairStoryInterruptedThinHeadRepairsBeforeAgreement(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        Cable Link(string a,string b)=>new(f,A,B,Codec,b,a);
        var root=OldStoryPair(f);
        string host=A.Value[4..], peer=B.Value[4..];
        using (var normal=Link(host,peer)) normal.Synced();
        using (var s=f.Store(host,A,B)) s.Commit(Coop,true,Summary,root.Files);
        using (var normal=Link(host,peer))
        {
            normal.Synced();
            foreach (var s in new[]{normal.Left,normal.Right})
            {
                var w=new PairStoryStore(s.Store,Coop,Codec);
                var cursor=StoryCursor.Empty;
                foreach (var fact in RuneHistory(w.Player,1)) cursor=w.Append(cursor,fact);
            }
        }
        using (var relay=Link(host,"fullB")) relay.Synced();
        string missing,head;
        using (var full=f.Store("fullB",B,A))
        {
            missing=full.Commit(Coop,true,Summary,root.Files).Hash;
            for (int i=4;i<=6;i++) full.Commit(Coop,true,Summary,root.Files);
            head=full.Head!.Hash;
        }
        using (var full=f.Store("fullA",A,B)) { Copy(full,root); full.Reconcile(root.Hash); }
        using (var relay=Link("fullA","fullB")) relay.Synced();
        using (var join=Link(host,"fullB")) join.Synced();
        using (var join=Link("fullA",peer)) join.Synced();
        using var table=new StreamWriter(Path.Combine(ctx.Need("TempDir"),"pair-story-ancestry-gaps.tsv"));
        table.WriteLine("continueMask\thead\tmissingHeader\tdurableFacts\tresult");
        for (int mask=0;mask<=3;mask++)
        {
            foreach (var (pc,id,other,bit) in new[]{(host,A,B,1),(peer,B,A,2)})
            {
                // Recreate an older thin disk with a verified G2 receipt, the
                // stale G6 seal and its direct parents. Only the G3 header is absent.
                using (var s=f.Store(pc,id,other))
                {
                    File.Delete(Path.Combine(s.Root,"headers",missing));
                    True(!s.HasHeader(missing),"removed only the fixture's G3 header");
                    byte[] data=JsonSerializer.SerializeToUtf8Bytes(new {Parent=head,World="",Lane=(object?)null});
                    File.WriteAllBytes(StoryReceipt(s,head),[..SHA256.HashData(data),..data]);
                    if ((mask&bit)!=0) File.WriteAllText(Path.Combine(s.Root,"loading"),head);
                }
                using var cold=new PairSession(f.Store(pc,id,other),id==A,Codec);
                Equal(head,cold.Revision,"cold marker kept the voted world during incomplete proof");
                Equal(missing,cold.RequiredStoryHeader,"exact missing link for the earned receipt");
                cold.Reconcile(head);
                True(!cold.CanContinue(out string reason) && reason.Contains(missing),"explicit offline proof requirement");
                Reject<IOException>(()=>cold.Content(PairStore.World));
                Reject<IOException>(()=>cold.Store.Commit(Coop,true,Summary,root.Files));
                Equal(head,cold.Revision,"unproved carry could not publish an empty child");
            }
            using (var thin=Link(host,peer))
            {
                thin.Drain();
                foreach (var end in new[]{thin.Host,thin.Client})
                    True(end.View.Status==PairCopy.Error && end.View.Detail!.Contains(missing),"both thin peers explicitly refused the gap");
            }
            foreach (var (a,b,local) in new[]{(host,"fullB",true),("fullA",peer,false)})
            {
                using var heal=Link(a,b); heal.Synced();
                var mine=local?heal.Left:heal.Right;
                Equal(head,mine.Revision,"same HEAD healed");
                True(heal.DeliveredHeader(missing) &&
                    !heal.Trace.Any(l=>l.StartsWith("PAIR_CHUNK|") && l.Contains("|save|")),"only the missing proof crossed the wire");
                var w=new PairStoryStore(mine.Store,Coop,Codec);
                Equal(MatrixCursor(RuneHistory(w.Player,1)),w.Checkpoint().Durable,"original earned facts before play");
                True(mine.CanContinue(out _) && Codec.Inspect(mine.Content(PairStore.World)!).Profile.Items==3,"restored native Vine Rune");
            }
            table.WriteLine($"{mask}\t{head}\t{missing}\t2\tPASS");
        }
    }
}
