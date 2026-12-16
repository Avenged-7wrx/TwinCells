using TwinCells.Pairs;
using TwinCells.Story;
using static TwinCells.Tests.Offline.StoryDiskFixture;
using static TwinCells.Tests.Offline.TestContext;
namespace TwinCells.Tests.Offline;

public static partial class PairTests
{
    public static void TestPairStoryThinPeerStartsNewVisitAfterWindowEviction(TestContext ctx)
    {
        using var fixture=new Fixture(ctx);
        using var host=fixture.Store("host",A,B);
        using var peer=fixture.Store("peer",B,A);
        var files=FormatFiles(); files[PairStore.World]=StoryWorld;
        var basis=Codec.Inspect(StoryWorld);
        StoryFact Reserve(StoryPlayer p,int n,int visit)
        {
            var award=PairAward(p,n);
            return award with {Id=award.Id with {Kind=StoryKind.Permit,Visit=visit}, Revision=0,Effects=Empty};
        }
        var lanes=new[]{A,B}.Select(id=>{
            var lane=PairStoryLane.Empty(host.Identity,id);
            return lane with {Facts=Enumerable.Range(1,48).Select(n=>Reserve(lane.Player,n,1)).ToArray()};
        }).ToArray();
        files[PairStore.Story]=PairStoryData.Encode(host.Identity,Coop,basis,lanes);
        var original=host.Commit(Coop,true,Summary,files);
        files[PairStore.Story]=PairStoryData.Encode(host.Identity,Coop,basis,lanes.Select(l=>l.Compact()).ToArray());
        var tip=host.Commit(Coop,true,Summary,files);
        peer.KeepHeader(original.Hash,original.Header); Copy(peer,tip); peer.Reconcile(tip.Hash);
        var w=new PairStoryStore(peer,Coop,Codec);
        var cut=w.Checkpoint();
        Reject<IOException>(()=>w.Append(cut.Durable,Reserve(w.Player,1,1)));
        var full=new PairStoryStore(host,Coop,Codec);
        Equal(lanes[0].Cursor(1),full.Append(full.Read().Durable,Reserve(full.Player,1,1)),"archived match beyond the wire window");
        var next=Reserve(w.Player,1,2);
        var appended=w.Append(cut.Durable,next);
        Equal(49L,appended.Number,"new visit with the old revision and reused numeric action");
        Equal(appended,w.Append(appended,next),"exact retry in the new visit");
        full.Append(full.Read().Durable,Reserve(full.Player,1,2));
        var left=PairStoryStore.Status(host,out _);
        var right=PairStoryStore.Status(peer,out _);
        Equal(left.Agreement(),right.Agreement(),"both PCs can confirm the new visit");
        files[PairStore.Story]=PairStoryData.Encode(host.Identity,Coop,basis,left,right);
        var saved=host.Commit(Coop,true,Summary,files);
        Copy(peer,saved); peer.Reconcile(saved.Hash);
        Equal(49L,w.Checkpoint().Saved.Number,"cold-copy peer saved the next reservation");
    }

    public static void TestPairStoryFoldedLostAckAndThinPeer(TestContext ctx)
    {
        using var fixture=new Fixture(ctx);
        OldStoryPair(fixture);
        using var cable=new Cable(fixture,A,B,Codec);
        var (a,b)=StoryPlay(cable);
        static StoryFact Reservation(StoryPlayer p,int n)
        {
            var award=PairAward(p,n);
            return award with {Revision=0,Effects=Empty,Id=award.Id with {Kind=StoryKind.Permit}};
        }
        foreach (var recorder in new[]{a,b})
            for (int n=1;n<=12;n++) recorder.Enqueue(Reservation(recorder.Player,n));
        cable.Left.Save(StoryWorld,Summary,Hero(A,1,1)); cable.Left.Flush();
        OpenStoryWindow(cable);
        var parent=cable.Left.Store.Head!;
        cable.Left.Save(StoryWorld,Summary,Hero(A,1,1)); cable.Left.Flush();
        cable.Host.Refresh();
        bool lost=false;
        while (cable.Wire.Count>0)
        {
            var (host,line)=cable.Wire.Peek();
            if (host && line.StartsWith("PAIR_ACK|") && line.EndsWith(cable.Left.Revision) && cable.Left.Revision!=parent.Hash)
            { cable.Wire.Dequeue(); lost=true; }
            else cable.Step();
        }
        True(lost && cable.Host.View.Status!=PairCopy.Ready,"lost ACK after the fold");
        long bytes=cable.Host.SentBytes+cable.Client.SentBytes;
        cable.Host.Refresh(); cable.Synced();
        Equal(bytes,cable.Host.SentBytes+cable.Client.SentBytes,"retry used the existing publication");
        var tip=cable.Left.Store.Head!;
        foreach (var id in new[]{A,B})
        {
            var other=id==A ? B : A;
            using var thin=fixture.Store("thin-"+id.Value[4..],id,other);
            thin.KeepHeader(parent.Hash,parent.Header);
            Copy(thin,tip); thin.Reconcile(tip.Hash);
            True(!thin.HasObject(parent.Hash),"only the parent header and the compact tip");
            var writer=new PairStoryStore(thin,Coop,Codec);
            var saved=writer.Checkpoint();
            var original=PairStoryData.From(parent)!.Lane(id);
            True(!thin.HasLocalStory,"a copied tip needs no local journal");
            for (int i=0;i<original.Facts.Length;i++)
            {
                var f=original.Facts[i];
                Equal(original.Cursor(i+1),writer.Append(saved.Durable,f),"personal replay proof returned its original cursor");
                Reject<IOException>(()=>writer.Append(saved.Durable,f with {Request=f.Request+1}));
            }
            True(saved.Saved==writer.Checkpoint().Durable && !File.Exists(StoryReceipt(thin,tip.Hash)),
                "retries did not write a receipt or change agreement");
            var reward=PairAward(writer.Player,13);
            Equal(13L,writer.Append(saved.Durable,reward).Number,"next reward");
        }
    }

    // Use real reducer-issued reservations, the real sender replay window and receiver recorder.
    // Aborting before COMMIT deliberately keeps the storage binding's reward revision unchanged.
    public static void TestPairStoryFoldedReservationsReconnectAndColdConfirm(TestContext ctx)
    {
        using var fixture=new Fixture(ctx);
        using var a=fixture.Store("host",A,B); using var b=fixture.Store("peer",B,A);
        var files=FormatFiles(); files[PairStore.World]=StoryWorld;
        var plain=a.Commit(Coop,true,Summary,files); Copy(b,plain); b.Reconcile(plain.Hash);
        using var h=new PairSession(a,true,Codec); using var p=new PairSession(b,false,Codec);
        h.Reconcile(plain.Hash); p.Reconcile(plain.Hash);
        h.AcceptPlay(plain.Hash,Coop,true); p.AcceptPlay(plain.Hash,Coop,true);
        var storage=h.StoryStorage(Coop,2)!;
        True(p.StoryStorage(Coop,2)==storage,"shared binding");
        var binding=new StoryBinding(storage,new(Session,1,1,17,0,"PrisonStart",1,"0",
            new(new Guid("00000000-0000-0000-0000-000000000221"),1,1,1,new Guid("00000000-0000-0000-0000-000000000222"))));
        var hr=h.BindStory(storage)!; var pr=p.BindStory(storage)!;
        var hm=new StoryMachine(binding,true);
        var cm=new StoryMachine(binding,false);
        var hv=new StoryRecordingVisit(binding,true,hr);
        var cv=new StoryRecordingVisit(binding,false,pr);
        static void Take(StoryMachine m,StoryRecordingVisit v,StoryFrame f)
        {
            True(StoryWire.TryDecode(StoryWire.Encode(f),out var wire) && wire==f,"valid replayed wire frame");
            var receipt=m.Receive(wire,f.Sender,f.Sender==m.LocalSeat);
            True(receipt.Status==StoryStatus.Accepted,$"{f.Kind}@{m.LocalSeat}: {receipt.Status}");
            v.Accept(wire,receipt);
        }
        void Host(StoryKind k,StoryBody body,bool forward)
        {
            var f=new StoryFrame(k,binding,1,hm.Next(k,1),body);
            Take(hm,hv,f);
            if(forward) Take(cm,cv,f);
        }
        void PeerReadyBaseline(StoryMachine m,StoryRecordingVisit v,bool sendHost)
        {
            var f=new StoryFrame(StoryKind.Applied,binding,2,m.Next(StoryKind.Applied,2),new());
            Take(m,v,f); if(sendHost) Take(hm,hv,f);
        }
        Host(StoryKind.Baseline,new(Snapshot:new(Empty,Empty,0,0)),true);
        Host(StoryKind.Applied,new(),false); PeerReadyBaseline(cm,cv,true);
        for(int i=1;i<=6;i++)
        {
            bool award=i%2==1;
            var offer=award ? new StorySource(StoryRoute.Vine,StoryItem.LadderKey,"vine"+i,0)
                : new StorySource(StoryRoute.HandNote,StoryItem.None,"note"+i,0);
            Host(StoryKind.SourceOpen,new(Source:i,Offer:offer),true);
            Host(StoryKind.Intent,new(Source:i,Request:i),false);
            Host(award?StoryKind.Permit:StoryKind.EpisodePrepare,new(Source:i,Action:i,Request:i,Picker:1),true);
            Host(StoryKind.Abort,new(Source:i,Action:i,Reason:StoryReason.MissingActor),true);
        }
        h.Save(StoryWorld,Summary,Hero(A,1,1)); h.Flush();
        var q=h.Confirmation()!;
        h.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,q.Challenge,new PairPersonalAnswer(Hero(B,2,2),p.AttestStory(q)).Encode()); h.Flush();
        p.Import(a.Head!); p.Reconcile(a.Head!.Hash);
        // A second save puts the folded base in the immutable checkpoint itself.
        h.Reconcile(a.Head.Hash); h.Save(StoryWorld,Summary,Hero(A,1,1)); h.Flush();
        q=h.Confirmation()!;
        h.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,q.Challenge,new PairPersonalAnswer(Hero(B,2,2),p.AttestStory(q)).Encode()); h.Flush();
        p.Import(a.Head!); p.Reconcile(a.Head!.Hash);
        p.PeerDisconnected(); p.Reconcile(a.Head.Hash); p.AcceptPlay(a.Head.Hash,Coop,true);
        pr=p.BindStory(p.StoryStorage(Coop,2)!)!;
        var c=pr.Checkpoint();
        True(c.Durable==c.Saved && c.Saved.Number==6 && p.StoryStorage(Coop,2)==storage,"six published reservations, identical storage binding");
        // Fresh client visit while the authority still holds its bounded verbatim frames.
        var rebound=new StoryMachine(binding,false);
        var rv=new StoryRecordingVisit(binding,false,pr);
        var replay=hm.ReplayFrom(new(binding,2,rebound.Next(StoryKind.Baseline,1)))!.ToArray();
        foreach(var f in replay) {
            Take(rebound,rv,f);
            if(f.Kind==StoryKind.Baseline) PeerReadyBaseline(rebound,rv,false);
        }
        True(replay.Length==19 && c.Facts.Count==4,"original two reservations were folded");
        var result=pr.Checkpoint();
        h.Save(StoryWorld,Summary,Hero(A,1,1)); h.Flush(); var again=h.Confirmation()!;
        var answer=p.AttestStory(again);
        h.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,again.Challenge,new PairPersonalAnswer(Hero(B,2,2),answer).Encode());
        h.Flush();
        True(result.Durable==c.Saved && !p.StoryPending && hr.Checkpoint().Saved.Number==6,"six reservations and next checkpoint confirmed");
        p.Dispose();
        using var cold=new PairSession(fixture.Store("peer",B,A),false,Codec);
        True(cold.AttestStory(again)!.Tip==c.Saved,"same answer after cold reopen");
        cold.Import(a.Head!); cold.Reconcile(a.Head!.Hash);
        True(!cold.StoryPending && cold.Revision==h.Revision,"cold peer published and acknowledged the confirmed checkpoint");
    }
}
