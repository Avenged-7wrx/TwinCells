using System.Security.Cryptography;
using System.Text.Json;
using TwinCells.Pairs;
using TwinCells.Story;
using static TwinCells.Tests.Offline.StoryDiskFixture;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static partial class PairTests
{
    private enum StoryCut { None, BeforeReceipt, AfterReceipt, FullReceipt, FullProjection,
        FullComponent, DuringFold, BeforeCarry, BeforeRename, AfterRename }
    private enum StoryVote { Linear, Host, Peer }

    // Independent oracle over the complete ordered, participant-addressed facts.
    // It never reads a production summary, journal, replay window or archive.
    private static StoryCursor MatrixCursor(IEnumerable<StoryFact> facts)
    {
        byte[] digest=[];
        long count=0;
        foreach (var fact in facts)
        {
            digest=SHA256.HashData([..digest,..JsonSerializer.SerializeToUtf8Bytes(fact)]);
            count++;
        }
        return new(count,Convert.ToHexStringLower(digest));
    }

    private static StoryFact[] MatrixPrefix(StoryPlayer player,bool orb)
    {
        var facts=Enumerable.Range(1,9).Select(n=>PairAward(player,n)).ToArray();
        if (orb) facts[^1]=facts[^1] with {Offer=new(StoryRoute.GiantOrb,StoryItem.BossRune5,"orb",0),
            Effects=new(StoryProgress.Bit(StoryItem.BossRune5),true)};
        return facts;
    }

    private static void AppendMatrixPrefix(PairStoryStore writer,bool orb)
    {
        var cursor=StoryCursor.Empty;
        foreach (var fact in MatrixPrefix(writer.Player,orb)) cursor=writer.Append(cursor,fact);
    }

    private static (PairRevision Host,PairRevision? Peer) MatrixBranches(Fixture fixture,StoryVote vote,bool ordinary)
    {
        var plain=OldStoryPair(fixture);
        PairRevision Branch(PlayerId local,PlayerId peer,bool root,bool orb)
        {
            using var store=fixture.Store(local.Value[4..],local,peer);
            var files=new Dictionary<string,byte[]>(plain.Files);
            if (ordinary)
            {
                files[PairStore.World]=Image(orb?"branch-right":"branch-left",orb?57:45,new(Items:2),new(Items:2));
                files[A.HeroFile]=Hero(A,7,27).Encode(); files[B.HeroFile]=Hero(B,8,28).Encode();
                var tip=store.Commit(Coop,true,Summary,files);
                AppendMatrixPrefix(new(store,Coop,Codec),orb);
                return tip;
            }
            var lanes=new[]{A,B}.Select(id=>{
                var lane=PairStoryLane.Empty(store.Identity,id);
                var all=MatrixPrefix(lane.Player,orb);
                var prefix=lane with {Facts=all[..8]};
                if (root) return prefix;
                var compact=prefix.Compact();
                return compact with {Facts=[..compact.Facts,all[^1]]};
            }).ToArray();
            files[PairStore.Story]=PairStoryData.Encode(store.Identity,Coop,Codec.Inspect(StoryWorld),lanes);
            return store.Commit(Coop,true,Summary,files);
        }
        if (!ordinary) Branch(A,B,true,false);
        using (var common=new Cable(fixture,A,B,Codec)) common.Synced();
        var host=Branch(A,B,false,false);
        PairRevision? peerTip=vote==StoryVote.Linear ? null : Branch(B,A,false,true);
        return (host,peerTip);
    }

    private static PairRevision MatrixSeed(Fixture fixture,StoryVote vote,bool ordinary)
    {
        var (host,peerTip)=MatrixBranches(fixture,vote,ordinary);
        using var cable=new Cable(fixture,A,B,Codec);
        if (peerTip!=null)
        {
            cable.Drain();
            Equal(PairCopy.Fork,cable.Host.View.Status,"two incomparable publications");
            string winner=vote==StoryVote.Host ? host.Hash : peerTip.Hash;
            cable.Host.Vote(host.Hash); cable.Client.Vote(peerTip.Hash); cable.Drain();
            Equal(host.Hash,cable.Left.Revision,"split vote kept host");
            Equal(peerTip.Hash,cable.Right.Revision,"split vote kept peer");
            cable.Host.Vote(winner); cable.Client.Vote(winner); cable.Synced();
            Equal(winner,cable.Left.Store.Head!.Manifest.SelectedStoryParent,"voted payload");
        }
        else
        {
            cable.Synced();
            if (ordinary) AppendMatrixPrefix(new(cable.Right.Store,Coop,Codec),false);
        }
        if (ordinary)
        {
            foreach (var pc in new[]{cable.Left,cable.Right})
            {
                var writer=new PairStoryStore(pc.Store,Coop,Codec);
                var cut=writer.Checkpoint();
                bool selected=vote==StoryVote.Linear || pc.Host==(vote==StoryVote.Host);
                Equal(StoryCursor.Empty,cut.Saved,"ordinary selected tip has no published facts");
                Equal(MatrixCursor(selected ? MatrixPrefix(writer.Player,vote==StoryVote.Peer) : []),
                    cut.Durable,"only the voted fork supplies this PC's receipts");
            }
        }
        return cable.Left.Store.Head!;
    }

    // Cut the vote publication itself, with both PCs holding an unpublished
    // receipt on their own fork. The first table cuts the following checkpoint.
    public static void TestPairStoryForkPublicationMatrix(TestContext ctx)
    {
        using var table=new StreamWriter(Path.Combine(ctx.Need("TempDir"),"pair-story-fork-cuts.tsv"));
        table.WriteLine("ordinaryHead\tvote\tfaultPc\tcut\tcutStage\tmergeHash\tconfirmedHash\tresult");
        int rows=0;
        foreach (bool ordinary in new[]{false,true})
        foreach (var vote in new[]{StoryVote.Host,StoryVote.Peer})
        foreach (bool hostCut in new[]{true,false})
        foreach (string cut in new[]{"component","during-story-compaction","before-head","before-head-rename","after-head"})
        {
            using var fixture=new Fixture(ctx);
            var (host,peer)=MatrixBranches(fixture,vote,ordinary);
            var winner=vote==StoryVote.Host ? host : peer!;
            Equal(!ordinary,winner.Manifest.HasStoryDescriptor,"fork parent format");
            // An ordinary merge copies no story component and has nothing to
            // fold. Cut its carry before rename, then cut the first real fold
            // on this PC when the following checkpoint publishes the receipts.
            bool firstFold=ordinary && cut=="during-story-compaction";
            string voteCut=firstFold ? "before-head-rename" : cut;
            var reached=new Dictionary<PlayerId,long>();
            using (var wire=new Cable(fixture,A,B,Codec))
            {
                wire.Drain(); Equal(PairCopy.Fork,wire.Host.View.Status,"incomparable fork tips");
                foreach (var session in new[]{wire.Left,wire.Right})
                {
                    var writer=new PairStoryStore(session.Store,Coop,Codec);
                    writer.Append(writer.Read().Durable,PairAward(writer.Player,10));
                }
                var target=hostCut ? wire.Left.Store : wire.Right.Store;
                int hits=0;
                target.Checkpoint=p=>{
                    if(p==voteCut) { hits++; throw new IOException("vote "+voteCut,unchecked((int)0x80070070)); }
                };
                try { wire.Host.Vote(winner.Hash); wire.Client.Vote(winner.Hash); wire.Drain(); }
                catch(IOException ex) when(ex.Message=="vote "+voteCut) { }
                finally { target.Checkpoint=null; }
                Equal(1,hits,"cut in the voted publication "+cut);
                foreach(var session in new[]{wire.Left,wire.Right}) reached[session.Players.Local]=session.Store.Head!.Manifest.Generation;
            }
            foreach(var (id,other,original) in new[]{(A,B,host),(B,A,peer!)})
            {
                using var cold=new PairSession(fixture.Store(id.Value[4..],id,other),id==A,Codec);
                Equal(reached[id],cold.Store.Head!.Manifest.Generation,"first offline open preserved its latest publication");
                var selected=cold.Store.Head.Manifest.SelectedStoryParent ?? cold.Revision;
                True(selected==winner.Hash || cold.Revision==original.Hash,"only the prior local or the voted payload");
                var local=new PairStoryStore(cold.Store,Coop,Codec);
                var prior=MatrixPrefix(local.Player,selected==peer!.Hash);
                var at=local.Checkpoint();
                var published=ordinary ? [] : prior;
                Equal(MatrixCursor(published),at.Saved,"exact confirmed branch before re-vote");
                Equal(MatrixCursor(selected==original.Hash ? [..prior,PairAward(local.Player,10)] : published),at.Durable,"eligible pending branch");
                var image=cold.Content(PairStore.World)!;
                Equal(selected==peer.Hash && (!ordinary || selected==original.Hash),Codec.Inspect(image).Profile.BossCellHead,"cold native fork profile");
                if (ordinary) Equal(selected==peer.Hash?"branch-right":"branch-left",Unheap(Chunks(image)[0]).Weapon,"voted native world");
            }
            string merged,confirmed;
            using (var retry=new Cable(fixture,A,B,Codec))
            {
                bool lost=false;
                void Drain()
                {
                    for(int i=0;retry.Wire.TryPeek(out var frame);i++)
                    {
                        True(i<5000,"vote reconciliation quiesces");
                        if(!lost && frame.ToHost && frame.Line.StartsWith("PAIR_ACK|") &&
                            retry.Left.Store.Head is { } tip && tip.Manifest.SelectedStoryParent==winner.Hash && frame.Line.EndsWith(tip.Hash))
                        { retry.Wire.Dequeue(); lost=true; }
                        else retry.Step();
                    }
                }
                Drain();
                if(retry.Host.View.Status==PairCopy.Fork) { retry.Host.Vote(winner.Hash); retry.Client.Vote(winner.Hash); Drain(); }
                True(lost,"dropped the actual merge ACK");
                long sent=retry.Host.SentBytes+retry.Client.SentBytes;
                retry.Host.Refresh(); retry.Synced();
                Equal(sent,retry.Host.SentBytes+retry.Client.SentBytes,"merge ACK retry sent no payload");
                merged=retry.Left.Revision!;
                foreach(var (session,original) in new[]{(retry.Left,host),(retry.Right,peer!)})
                {
                    var s=session.Store;
                    Equal(winner.Hash,s.Head!.Manifest.SelectedStoryParent,"same selected fork after retry");
                    Equal(winner.Manifest.Generation+1,s.Head.Manifest.Generation,"merge published exactly once");
                    var local=PairStoryStore.Local(s,s.Read(original.Hash),out _);
                    Equal(MatrixCursor([..MatrixPrefix(local.Player,original.Hash==peer!.Hash),PairAward(local.Player,10)]),
                        local.Tip,"original personal receipt still at its immutable fork");
                }
                var (a,b)=StoryPlay(retry);
                foreach(var (recorder,original) in new[]{(a,host),(b,peer!)})
                {
                    if (ordinary)
                    {
                        var prefix=MatrixPrefix(recorder.Player,vote==StoryVote.Peer);
                        var history=recorder.Checkpoint();
                        Equal(StoryCursor.Empty,history.Saved,"ordinary merge cannot attest a receipt");
                        Equal(MatrixCursor(original==winner ? [..prefix,PairAward(recorder.Player,10)] : []),
                            history.Durable,"winning receipts survived before any replay");
                        if (original!=winner) foreach (var fact in prefix) recorder.Enqueue(fact);
                    }
                    recorder.Enqueue(PairAward(recorder.Player,10));
                }
                retry.Left.Save(StoryWorld,Summary,Hero(A,7,27)); retry.Left.Flush();
                var target=hostCut ? retry.Left.Store : retry.Right.Store;
                int folds=0;
                if (firstFold) target.Checkpoint=p=>{
                    if (p==cut) { folds++; throw new IOException("first fold",unchecked((int)0x80070070)); }
                };
                try { OpenStoryWindow(retry); }
                catch (IOException ex) when (firstFold && ex.Message=="first fold") { }
                finally { target.Checkpoint=null; }
                Equal(firstFold?1:0,folds,"first reachable fold fired");
            }
            using (var settled=new Cable(fixture,A,B,Codec))
            {
                settled.Synced();
                confirmed=settled.Left.Revision!;
                Equal(merged,settled.Left.Store.Head!.Manifest.Parent,"both confirmed the immediate child of the merge");
                foreach(var session in new[]{settled.Left,settled.Right}) session.BeginContinue();
            }
            foreach(var (id,other) in new[]{(A,B),(B,A)})
            {
                using var cold=new PairSession(fixture.Store(id.Value[4..],id,other),id==A,Codec);
                Equal(confirmed,cold.Revision,"confirmed child survives interrupted Continue");
                var writer=new PairStoryStore(cold.Store,Coop,Codec);
                var saved=writer.Checkpoint();
                Equal(MatrixCursor([..MatrixPrefix(writer.Player,vote==StoryVote.Peer),PairAward(writer.Player,10)]),saved.Saved,"ten selected facts");
                Equal(saved.Saved,saved.Durable,"no doubled pending receipt");
                cold.Reconcile(confirmed); cold.AcceptPlay(confirmed,Coop,true); cold.BeginContinue();
                bool applied=false; cold.RestoreLocal(Summary.Seed,Summary.Run,(owner,hero)=>{
                    Equal(id,owner,"native owner"); Equal(id==A?27:28,hero.Fields!.Cells,"native cells"); applied=true;
                });
                True(applied && Codec.Inspect(cold.Content(PairStore.World)!).Profile.BossCellHead==(vote==StoryVote.Peer),"offline native restore");
            }
            table.WriteLine($"{ordinary}\t{vote}\t{(hostCut?"host":"peer")}\t{cut}\t{(firstFold?"merge-before-rename+first-story-child":"merge")}\t{merged}\t{confirmed}\tPASS"); rows++;
        }
        Equal(40,rows,"fork publication fault matrix"); ctx.Note($"{rows} fork publication sequences");
    }

    private static readonly StorySource MatrixNote=new(StoryRoute.HandNote,StoryItem.None,"new-note",0);
    private static StoryFact MatrixVisit(StoryPlayer player,StoryProgress profile) =>
        new(player,new(Coop,Session,1,1,2,1,1,StoryKind.EpisodePrepare,0),9,MatrixNote,A.Value,1,0,0,profile,Empty);

    // Rebind after the connection dies mid-visit. Reconstruct the addressed
    // EpisodePrepare through the wire codec and both production reducers.
    private static void ReplayMatrixVisit(Cable cable,StoryRecorder hr,StoryRecorder pr)
    {
        var store=cable.Left.StoryStorage(Coop,2)!;
        var binding=new StoryBinding(store,new(Session,1,1,Summary.Seed,0,"PrisonCourtyard",2,"0",
            new(new Guid("00000000-0000-0000-0000-000000000221"),1,1,1,new Guid("00000000-0000-0000-0000-000000000222"))));
        var host=new StoryMachine(binding,true); var peer=new StoryMachine(binding,false);
        var hostVisit=new StoryRecordingVisit(binding,true,hr); var peerVisit=new StoryRecordingVisit(binding,false,pr);
        void Send(StoryKind kind,int seat,StoryBody body,bool forward=true)
        {
            var sender=seat==1 ? host : peer;
            var f=new StoryFrame(kind,binding,seat,sender.Next(kind,seat),body);
            True(StoryWire.TryDecode(StoryWire.Encode(f),out var wire) && wire==f,"wire roundtrip");
            void Deliver(StoryMachine m,StoryRecordingVisit v)
            {
                var result=m.Receive(wire,seat,seat==m.LocalSeat);
                Equal(StoryStatus.Accepted,result.Status,"new visit reducer "+kind);
                v.Accept(wire,result);
            }
            if (seat==1 || forward) Deliver(host,hostVisit);
            if (seat==2 || forward) Deliver(peer,peerVisit);
        }
        var a=Codec.Inspect(cable.Left.Content(PairStore.World)!).Profile;
        var b=Codec.Inspect(cable.Right.Content(PairStore.World)!).Profile;
        Send(StoryKind.Baseline,1,new(Revision:9,Snapshot:new(a,b,0,0)));
        Send(StoryKind.Applied,1,new(Revision:9),false); Send(StoryKind.Applied,2,new(Revision:9));
        Send(StoryKind.SourceOpen,1,new(Source:1,Revision:9,Offer:MatrixNote));
        Send(StoryKind.Intent,1,new(Source:1,Request:1,Revision:9),false);
        Send(StoryKind.EpisodePrepare,1,new(Source:1,Action:1,Request:1,Picker:1,Revision:9));
        hr.Flush(); pr.Flush();
    }

    private static void MatrixRow(TestContext ctx,StoryVote vote,bool fresh,bool hostCut,StoryCut cut,bool loseAck,bool ordinary,TextWriter table)
    {
        using var fixture=new Fixture(ctx);
        var floor=MatrixSeed(fixture,vote,ordinary);
        Equal(!ordinary,floor.Manifest.HasStoryDescriptor,"checkpoint parent format");
        string hostPc=A.Value[4..],peerPc=fresh ? "fresh-peer" : B.Value[4..];
        Cable Connect()=>new(fixture,A,B,Codec,peerPc);
        var expected=new Dictionary<PlayerId,StoryFact[]>();
        var profiles=new Dictionary<PlayerId,StoryFields>();
        int hits=0;
        bool lost=false;
        const int DiskFull=unchecked((int)0x80070070);
        var point=cut switch {
            StoryCut.BeforeReceipt or StoryCut.FullReceipt=>"before-story-receipt",
            StoryCut.AfterReceipt=>"after-story-receipt",StoryCut.FullProjection=>"before-story-replace",
            StoryCut.FullComponent=>"component",StoryCut.DuringFold=>"during-story-compaction",
            StoryCut.BeforeCarry=>"before-head",StoryCut.BeforeRename=>"before-head-rename",
            StoryCut.AfterRename=>"after-head",_=>null
        };
        bool full=cut is StoryCut.FullReceipt or StoryCut.FullProjection or StoryCut.FullComponent;
        bool receipt=cut is StoryCut.BeforeReceipt or StoryCut.AfterReceipt or StoryCut.FullReceipt;
        void Inject(string where)
        {
            if (where!=point) return;
            hits++;
            throw new IOException("matrix "+where,full ? DiskFull : unchecked((int)0x80004004));
        }
        bool Injected(Exception error) => error.GetBaseException() is IOException io && io.Message=="matrix "+point &&
            (!full || io.HResult==DiskFull);
        bool Target(PlayerId id)=>hostCut ? id==A : id==B;
        void CheckPc(PairSession session,bool durableNew,bool publishedNew)
        {
            var id=session.Players.Local;
            var head=session.Store.Head!;
            Equal(floor.Manifest.Generation+(publishedNew?1:0),head.Manifest.Generation,"HEAD floor");
            Equal(floor.Hash,publishedNew ? head.Manifest.Parent : head.Hash,"selected lineage");
            var all=expected[id];
            var history=new PairStoryStore(session.Store,Coop,Codec).Checkpoint();
            Equal(MatrixCursor(publishedNew ? all : ordinary ? [] : all[..^1]),history.Saved,"exact confirmed facts");
            Equal(MatrixCursor(durableNew ? all : all[..^1]),history.Durable,"exact durable facts");
            Equal(profiles[id],Codec.Inspect(session.Content(PairStore.World)!),"offline native fields");
        }
        using (var first=Connect())
        {
            StoryPlay(first);
            if (fresh) True(!first.Right.Store.HasObject(floor.Manifest.Parent!), "fresh peer received only the tip payload");
            foreach (var session in new[]{first.Left,first.Right})
            {
                var id=session.Players.Local;
                var writer=new PairStoryStore(session.Store,Coop,Codec);
                var prefix=MatrixPrefix(writer.Player,vote==StoryVote.Peer);
                var basis=Codec.Inspect(StoryWorld);
                var effect=new StoryProgress(Items:basis.Profile.Items|StoryProgress.Bit(StoryItem.LadderKey)|
                    (vote==StoryVote.Peer ? StoryProgress.Bit(StoryItem.BossRune5) : 0),BossCellHead:vote==StoryVote.Peer);
                profiles[id]=new(effect,effect);
                var fact=MatrixVisit(writer.Player,effect);
                expected[id]=[..prefix,fact];
                if (ordinary)
                {
                    // A fresh device and the losing fork have no personal copy
                    // of the chosen receipts. Check that boundary before replay.
                    bool hasCopy=id==A ? vote!=StoryVote.Peer : !fresh && vote!=StoryVote.Host;
                    Equal(MatrixCursor(hasCopy ? prefix : []),writer.Read().Durable,"original receipts on this device");
                    if (!hasCopy) AppendMatrixPrefix(writer,vote==StoryVote.Peer);
                }
                CheckPc(session,false,false);
                var parent=MatrixCursor(prefix);
                Equal(MatrixCursor(prefix[..1]),writer.Append(parent,prefix[0]),"first occurrence replay");
                if (Target(id)) session.Store.Checkpoint=Inject;
                try
                {
                    writer.Append(parent,fact);
                    if (cut==StoryCut.FullProjection) writer.Checkpoint();
                }
                catch (Exception ex) when (Injected(ex)) { }
                finally { session.Store.Checkpoint=null; }
                bool landed=!Target(id) || cut is not (StoryCut.BeforeReceipt or StoryCut.FullReceipt);
                CheckPc(session,landed,false);
            }
        }
        // Check each disk before the network can repair or confirm anything.
        foreach (var (pc,id,other) in new[]{(hostPc,A,B),(peerPc,B,A)})
        {
            using var off=new PairSession(fixture.Store(pc,id,other),id==A,Codec);
            CheckPc(off,!Target(id) || cut is not (StoryCut.BeforeReceipt or StoryCut.FullReceipt),false);
        }
        if (ordinary)
        {
            foreach (int mask in new[]{0,1,2,3})
            {
                foreach (var (pc,id,other,bit) in new[]{(hostPc,A,B,1),(peerPc,B,A,2)})
                {
                    using var load=new PairSession(fixture.Store(pc,id,other),id==A,Codec);
                    load.Reconcile(floor.Hash); load.AcceptPlay(floor.Hash,Coop,true); load.BeginContinue();
                    True(!File.Exists(Path.Combine(load.Store.Root,"loading-v2")),"durable first receipt protects Continue before publication");
                    if ((mask&bit)==0) RestoreMatrixHero(load,id);
                }
                foreach (var (pc,id,other) in new[]{(hostPc,A,B),(peerPc,B,A)})
                {
                    using var cold=new PairSession(fixture.Store(pc,id,other),id==A,Codec);
                    CheckPc(cold,!Target(id) || cut is not (StoryCut.BeforeReceipt or StoryCut.FullReceipt),false);
                    cold.Reconcile(floor.Hash); cold.AcceptPlay(floor.Hash,Coop,true); cold.BeginContinue(); RestoreMatrixHero(cold,id);
                }
            }
        }
        var observed=new Dictionary<PlayerId,long>{{A,floor.Manifest.Generation},{B,floor.Manifest.Generation}};
        void Drain(Cable wire)
        {
            int steps=0;
            while (wire.Wire.TryPeek(out var frame))
            {
                True(++steps<5000,"bounded PAIR exchange");
                if (loseAck && !lost && frame.ToHost && frame.Line.StartsWith("PAIR_ACK|") &&
                    wire.Left?.Revision is { } tip && tip!=floor.Hash && frame.Line.EndsWith(tip,StringComparison.Ordinal))
                { wire.Wire.Dequeue(); lost=true; }
                else wire.Step();
                foreach (var session in new[]{wire.Left,wire.Right})
                {
                    if (session?.Store.Head is not { } head) continue;
                    var id=session.Players.Local;
                    True(head.Manifest.Generation>=observed[id],"HEAD regressed during PAIR exchange");
                    observed[id]=head.Manifest.Generation;
                }
            }
        }
        using (var play=Connect())
        {
            var (hr,pr)=StoryPlay(play);
            ReplayMatrixVisit(play,hr,pr);
            foreach (var session in new[]{play.Left,play.Right}) CheckPc(session,true,false);
            play.Left.Save(StoryWorld,Summary,Hero(A,7,27)); play.Left.Flush();
            var target=hostCut ? play.Left.Store : play.Right.Store;
            if (!receipt && cut!=StoryCut.FullProjection) target.Checkpoint=Inject;
            try { play.Host.Boundary(true,"door"); play.Client.Boundary(true,"door"); Drain(play); }
            catch (Exception ex) when (Injected(ex)) { }
            finally { target.Checkpoint=null; }
            // Reopen the exact disk state reached by the exception, including
            // HEAD already renamed on a writer whose in-memory result was lost.
            foreach (var session in new[]{play.Left,play.Right})
            {
                var id=session.Players.Local;
                var generation=session.Store.Head!.Manifest.Generation;
                True(generation>=observed[id],"failed writer went behind its observed HEAD");
                observed[id]=generation;
            }
        }
        Equal(cut==StoryCut.None ? 0 : 1,hits,"requested boundary actually fired");
        foreach (var (pc,id,other) in new[]{(hostPc,A,B),(peerPc,B,A)})
        {
            using var off=new PairSession(fixture.Store(pc,id,other),id==A,Codec);
            bool after=observed[id]>floor.Manifest.Generation;
            CheckPc(off,true,after);
        }
        string confirmed;
        using (var retry=Connect())
        {
            Drain(retry);
            if (loseAck) { True(lost,"lost the actual ACK for the child"); retry.Host.Refresh(); Drain(retry); }
            retry.Synced();
            foreach (var session in new[]{retry.Left,retry.Right}) CheckPc(session,true,true);
            confirmed=retry.Left.Revision!;
        }
        // Independent, idempotent Continue cases on the same immutable tip.
        foreach (int mask in new[]{0,1,2,3})
        {
            foreach (var (pc,id,other,bit) in new[]{(hostPc,A,B,1),(peerPc,B,A,2)})
            {
                using var first=new PairSession(fixture.Store(pc,id,other),id==A,Codec);
                first.Reconcile(confirmed); first.AcceptPlay(confirmed,Coop,true);
                if ((mask&bit)!=0) first.BeginContinue();
            }
            foreach (var (pc,id,other) in new[]{(hostPc,A,B),(peerPc,B,A)})
            {
                using var cold=new PairSession(fixture.Store(pc,id,other),id==A,Codec);
                Equal(confirmed,cold.Revision,"offline interrupted Continue kept both published hashes");
                CheckPc(cold,true,true);
                if (full && Target(id))
                {
                    // A fresh cache read must work even before space becomes
                    // available for the next write. Evict only this generated cache.
                    File.Delete(Path.Combine(cold.Store.Root,"story-"+id.HeroFile[..^5]+".dat"));
                    cold.Store.Checkpoint=p=>{ if(p=="before-story-replace") throw new IOException("volume full",DiskFull); };
                    Equal(profiles[id],Codec.Inspect(cold.Content(PairStore.World)!),"offline read on the still-full volume");
                    True(cold.StoryBarrier(),"durable profile opens with an unwritable cache");
                }
                cold.Reconcile(confirmed); cold.AcceptPlay(confirmed,Coop,true); cold.BeginContinue();
                RestoreMatrixHero(cold,id);
            }
            var faultPc=cut==StoryCut.None ? "none" : hostCut ? "host" : "peer";
            table.WriteLine($"{ordinary}\t{vote}\t{fresh}\t{faultPc}\t{cut}\t{loseAck}\t{mask}\t{floor.Manifest.Generation}\t{confirmed}\tPASS");
        }
    }

    private static void RestoreMatrixHero(PairSession session,PlayerId id)
    {
        bool applied=false;
        session.RestoreLocal(Summary.Seed,Summary.Run,(owner,hero)=>{
            Equal(id,owner,"native restore owner"); Equal(id==A ? 27 : 28,hero.Fields!.Cells,"restored pocket");
            applied=true;
        });
        True(applied,"native restore callback");
    }

    public static void TestPairStoryFaultMatrix(TestContext ctx)
    {
        int rows=0;
        using var table=new StreamWriter(Path.Combine(ctx.Need("TempDir"),"pair-story-matrix.tsv"));
        table.WriteLine("ordinaryHead\tvote\tfreshPeer\tfaultPc\tcut\tlostAck\tcontinueMask\tpriorGeneration\tconfirmedHash\tresult");
        foreach (bool ordinary in new[]{false,true})
        foreach (var vote in Enum.GetValues<StoryVote>())
        foreach (bool fresh in new[]{false,true})
        foreach (bool hostCut in new[]{false,true})
        foreach (var cut in Enum.GetValues<StoryCut>())
        foreach (bool lost in new[]{false,true})
        {
            if (cut==StoryCut.None && hostCut) continue; // the control has no failing PC
            try { MatrixRow(ctx,vote,fresh,hostCut,cut,lost,ordinary,table); rows+=4; }
            catch (Exception ex) { throw new TestFailure($"ordinary={ordinary} vote={vote} fresh={fresh} hostCut={hostCut} cut={cut} lostAck={lost}: {ex}"); }
        }
        Equal(1824,rows,"complete fault matrix");
        ctx.Note($"{rows} cold outcomes across {rows/4} transactions");
    }
}
