using System.Diagnostics;
using TwinCells.Pairs;
using static TwinCells.Tests.Offline.StoryDiskFixture;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static partial class PairTests
{
    // At the normal 4,096-entry limit an ordinary transfer has several frames per manifest.
    private static void DrainDeep(Cable link)
    {
        for (int frames=0;link.Wire.Count>0;frames++)
        {
            True(frames<200000,"deep exchange did not quiesce");
            link.Step();
        }
    }

    public static void TestPairOrdinaryDeepVotedReturn(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var first=OldStoryPair(f);
        string source=A.Value[4..], high;
        using (var main=f.Store(source,A,B))
        using (var side=f.Store("side",B,A))
        using (var returning=f.Store("return",B,A))
        {
            foreach (var store in new[]{side,returning}) { Copy(store,first); store.Reconcile(first.Hash); }
            var files=new Dictionary<string,byte[]>(first.Files);
            files[PairStore.World]=Image("side",22,new(Items:2),new(Items:2));
            side.Commit(Coop,true,Summary,files);
            files[PairStore.World]=Image("return",33,new(Items:2),new(Items:2));
            for(int generation=2;generation<=4098;generation++)
            {
                if(generation==4098) files[PairStore.World]=Image("voted",99,new(Items:2),new(Items:2));
                var child=main.Commit(Coop,true,Summary,files);
                if(generation<=3){Copy(returning,child);returning.Reconcile(child.Hash);}
            }
            high=main.Head!.Hash;
        }
        foreach(var peer in new[]{"side","return"})
        {
            using var link=new Cable(f,A,B,null,peer,source);
            DrainDeep(link);
            True(link.Host.View.Status==PairCopy.Fork && link.Client.View.Status==PairCopy.Fork,
                $"both can vote at the real limit: {peer} {link.Host.View} / {link.Client.View} G{link.Left.Store.Head?.Manifest.Generation}/G{link.Right.Store.Head?.Manifest.Generation}");
            link.Host.Vote(high); link.Client.Vote(high); DrainDeep(link);
            link.Synced(); link.Host.Play(true); DrainDeep(link);
            True(link.Host.Playing && link.Client.Playing,"both continued the selected checkpoint");
            foreach(var end in new[]{link.Left,link.Right})
            {
                Equal(peer=="side"?4099L:4100L,end.Store.Head!.Manifest.Generation,"jointly published generation");
                end.BeginContinue();
                var native=Unheap(Chunks(end.Content(PairStore.World)!)[0]);
                True(native.Weapon=="voted" && native.Cells==99,"the selected native world and cells survived the return");
                bool restored=false;
                end.RestoreLocal(Summary.Seed,Summary.Run,(owner,hero)=>{
                    Equal(end.Players.Local,owner,"hero belongs to this PC");
                    Equal(owner==A?13:24,hero.Fields!.Cells,"personal cells after the vote"); restored=true;
                });
                True(restored,"native restore finished before this PC disconnected");
            }
            high=link.Left.Revision!;
        }
    }

    public static void TestPairPreviewDeepEqualAndReplacement(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var first=OldStoryPair(f);
        string source=A.Value[4..];
        long headerBytes=first.Header.Length;
        using (var main=f.Store(source,A,B))
        using (var other=f.Store("equal",B,A))
        {
            Copy(other,first); other.Reconcile(first.Hash);
            var files=new Dictionary<string,byte[]>(first.Files);
            var hero=Hero(A,7,27);
            var drops=new PairDrops();
            drops.Adopt(first,main.Identity);
            for (int generation=2;generation<=1525;generation++)
            {
                if(generation<=61)
                {
                    drops.NewWorld();
                    drops.Identify(hero with {Profile=new(1,0,0,null,null,null)});
                    var live=hero with {Profile=new(1,generation+10,generation+2,"QuickSword",null,null)};
                    int actor=0;
                    files[A.HeroFile]=drops.Deliver(A,B,live,"PrisonStart",_=>++actor).Encode();
                }
                var next=main.Commit(Coop,true,Summary,files,drops:drops.Snapshot());
                drops.Published(next,main.Identity);
                Copy(other,next); other.Reconcile(next.Hash);
                headerBytes+=next.Header.Length;
            }
            True(headerBytes>PairStore.HistoryBytesLimit && drops.Snapshot().Length==180,"genuine retained manifest bytes exceed the allowance");
        }
        using (var equal=new Cable(f,A,B,Codec,"equal",source))
        {
            equal.Synced(); equal.Host.Play(true); equal.Drain();
            True(equal.Host.Playing && equal.Client.Playing && equal.Host.ReceivedHistoryBytes+equal.Client.ReceivedHistoryBytes==0 &&
                !equal.Trace.Any(l=>l.StartsWith("PAIR_RANGE|")),"G1525 cold equal heads continued without an archive request");
            ctx.Note($"G1525 equal retainedManifestBytes={headerBytes} archiveRequests=0 receivedHeaderBytes=0");
        }
        // Keep the deep migration independent of the high-volume grant ledger.
        using var linear=new Fixture(ctx);
        DeviceHistory(linear,2000);
        foreach (bool cold in new[]{false,true})
        {
            var clock=Stopwatch.StartNew();
            using var link=new Cable(linear,A,B,Codec,"replacement",source);
            DrainDeep(link); link.Synced(); clock.Stop();
            int ranges=link.Trace.Count(l=>l.StartsWith("PAIR_RANGE|"));
            if(cold) Equal(0,ranges,"covered G2000 cold reconnect");
            else True(ranges is >0 and <=4,"G2000 replacement needs a bounded number of parent ranges");
            Equal(link.Right.Revision,link.Right.Store.VerifiedPrefix,"replacement can relay its verified history");
            link.Host.Play(true); link.Drain();
            True(link.Host.Playing && link.Client.Playing,"G2000 Continue on both PCs");
            ctx.Note($"G2000 cold={cold} parentRequests={ranges} elapsedMs={clock.Elapsed.TotalMilliseconds:F3}");
        }
    }
}
