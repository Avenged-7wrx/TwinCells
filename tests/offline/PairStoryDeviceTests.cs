using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TwinCells.Pairs;
using TwinCells.Story;
using static TwinCells.Tests.Offline.StoryDiskFixture;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static partial class PairTests
{
    private static List<PairRevision> DeviceHistory(Fixture f,int count)
    {
        var chain=new List<PairRevision>{OldStoryPair(f)};
        using var store=f.Store(A.Value[4..],A,B);
        for (int n=2;n<=count;n++)
        {
            var files=new Dictionary<string,byte[]>(chain[^1].Files) {
                [PairStore.World]=Image("ordinary-"+n,n*11,new(Items:2),new(Items:2)),
                [A.HeroFile]=Hero(A,7,27).Encode(), [B.HeroFile]=Hero(B,8,28).Encode()
            };
            chain.Add(store.Commit(Coop,true,Summary,files));
        }
        return chain;
    }

    // Restore only the addressed personal journal from a closed temporary PC
    // belonging to this player. The replacement can still have an empty HEAD.
    private static void RestoreDeviceReceipt(Fixture f,string destination,PlayerId local,PlayerId peer,
        IReadOnlyList<PairRevision> chain,int generation)
    {
        using var original=f.Store("backup-"+destination,local,peer);
        foreach (var r in chain.Take(generation)) { Copy(original,r); original.Reconcile(r.Hash); }
        var writer=new PairStoryStore(original,Coop,Codec);
        var cursor=StoryCursor.Empty;
        foreach (var fact in RuneHistory(writer.Player,1)) cursor=writer.Append(cursor,fact);
        string address=original.Head?.Hash ?? "genesis";
        using var target=f.Store(destination,local,peer);
        string path=StoryReceipt(target,address);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(StoryReceipt(original,address),path);
    }

    private static void CheckDevicePlay(Cable wire,int generation,int receipts)
    {
        wire.Synced(); wire.Host.Play(true); wire.Drain();
        True(wire.Host.Playing && wire.Client.Playing,"both entered Continue");
        foreach (var (session,bit) in new[]{(wire.Left,1),(wire.Right,2)})
        {
            session.BeginContinue();
            var cut=new PairStoryStore(session.Store,Coop,Codec).Read();
            Equal((receipts&bit)!=0 ? 2L : 0L,cut.Durable.Number,"personal receipt count");
            var chunks=Chunks(session.Content(PairStore.World)!);
            foreach (int i in new[]{0,2})
            {
                var native=Unheap(chunks[i]);
                Equal("ordinary-"+generation,native.Weapon,"selected world on native restore");
                Equal(generation*11,native.Cells,"selected cell count");
                Equal((receipts&bit)!=0 ? 3 : 2,native.Story.Items,"addressed profile and run");
            }
            RestoreMatrixHero(session,session.Players.Local);
        }
    }

    public static void TestPairStoryDeviceChangeMatrix(TestContext ctx)
    {
        using var table=new StreamWriter(Path.Combine(ctx.Need("TempDir"),"pair-story-devices.tsv"));
        table.WriteLine("replacedMask\treceiptMask\tsource\tpreview\treceiverEmpty\tg1Requests\thead\tresult");
        for (int replaced=1;replaced<=3;replaced++)
        for (int receipts=0;receipts<=3;receipts++)
        foreach (bool hostSource in new[]{false,true})
        foreach (bool preview in receipts==0 ? new[]{false,true} : new[]{true})
        {
            using var f=new Fixture(ctx);
            var chain=DeviceHistory(f,3);
            string a=A.Value[4..], b=B.Value[4..];
            using (var original=f.Store(b,B,A))
                foreach (var r in chain) { Copy(original,r); original.Reconcile(r.Hash); }
            string host=(replaced&1)!=0 ? "replacement-A" : a;
            string peer=(replaced&2)!=0 ? "replacement-B" : b;
            if ((replaced&(hostSource?1:2))!=0)
            {
                using var migrate=new Cable(f,A,B,null,hostSource?b:peer,hostSource?host:a);
                migrate.Synced();
                var thin=(hostSource?migrate.Left:migrate.Right).Store;
                True(thin.HasHeader(chain[1].Hash) && !thin.HasHeader(chain[0].Hash),"ordinary transfer made the thin source");
            }
            if ((receipts&1)!=0) RestoreDeviceReceipt(f,host,A,B,chain,2);
            if ((receipts&2)!=0) RestoreDeviceReceipt(f,peer,B,A,chain,2);
            bool empty;
            using (var receiver=f.Store(hostSource?peer:host,hostSource?B:A,hostSource?A:B)) empty=receiver.Head==null;
            using var link=new Cable(f,A,B,preview?Codec:null,peer,host);
            CheckDevicePlay(link,3,receipts);
            int requests=link.Trace.Count(l=>l.StartsWith("PAIR_WANT|") && l.Contains("|"+chain[0].Hash+"|header|"));
            Equal(0,requests,"G2 already identifies the receipt, G1 is immaterial");
            table.WriteLine($"{replaced}\t{receipts}\t{(hostSource?"host":"peer")}\t{preview}\t{empty}\t{requests}\t{link.Left.Revision}\tPASS");
        }
    }

    public static void TestPairStoryDeviceGapDistances(TestContext ctx)
    {
        using var table=new StreamWriter(Path.Combine(ctx.Need("TempDir"),"pair-story-device-gaps.tsv"));
        table.WriteLine("distance\treceipt\treceiver\tmissingHeader\trequests\trefused\trepaired\tresult");
        for (int distance=1;distance<=6;distance++)
        foreach (string receipt in new[]{"none","seal","tip","genesis"})
        foreach (bool hostReceives in new[]{false,true})
        {
            using var f=new Fixture(ctx);
            var chain=DeviceHistory(f,7);
            var tip=chain[^1];
            var missing=chain[6-distance];
            PlayerId source=hostReceives?B:A, target=hostReceives?A:B;
            using (var thin=f.Store("thin",source,target))
            {
                foreach (var r in chain.SkipLast(1)) thin.KeepHeader(r.Hash,r.Header);
                Copy(thin,tip); thin.Reconcile(tip.Hash);
                File.Delete(Path.Combine(thin.Root,"headers",missing.Hash));
            }
            using (var full=f.Store("full",source,target))
                foreach (var r in chain) {Copy(full,r); full.Reconcile(r.Hash);}
            if (receipt is "genesis" or "tip") RestoreDeviceReceipt(f,"join",target,source,chain,receipt=="tip"?7:0);
            if (receipt=="seal")
            {
                using var s=f.Store("join",target,source);
                var path=StoryReceipt(s,"genesis");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var data=JsonSerializer.SerializeToUtf8Bytes(new {Parent=(string?)null,World="",Lane=(object?)null});
                File.WriteAllBytes(path,[..SHA256.HashData(data),..data]);
            }
            Cable Link(string pc)=>new(f,A,B,Codec,hostReceives?pc:"join",hostReceives?"join":pc);
            bool required=distance==1 || receipt=="genesis";
            int factsMask=receipt is "genesis" or "tip" ? (hostReceives?1:2) : 0;
            int requests;
            using (var first=Link("thin"))
            {
                first.Drain();
                int Count()=>first.Trace.Count(l=>l.StartsWith("PAIR_WANT|") && l.Contains("|"+missing.Hash+"|header|"));
                requests=Count();
                Equal(required?1:0,requests,"only a direct parent or an eligible receipt needs the missing header");
                if (!required) CheckDevicePlay(first,7,factsMask);
                else
                {
                    var end=hostReceives?first.Host:first.Client;
                    True(end.View.Status==PairCopy.Error && end.View.Detail!.Contains(missing.Hash),"explicit addressed refusal");
                    True((hostReceives?first.Left:first.Right).Revision==null,"refusal kept the previous HEAD");
                    for(int i=0;i<4;i++){first.Host.Refresh();first.Client.Refresh();first.Drain();}
                    Equal(requests,Count(),"no repeat requests for the unavailable proof");
                }
            }
            if (required)
            {
                using var heal=Link("full"); CheckDevicePlay(heal,7,factsMask);
                True(heal.DeliveredHeader(missing.Hash),"full PC actually supplied the missing header");
            }
            table.WriteLine($"{distance}\t{receipt}\t{(hostReceives?"host":"peer")}\t{missing.Hash}\t{requests}\t{required}\t{required}\tPASS");
        }
    }

    public static void TestPairStoryRestartCostAtDepth(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        OldStoryPair(f);
        using (var start=new Cable(f,A,B,Codec))
        {
            var (a,b)=StoryPlay(start);
            foreach(var recorder in new[]{a,b}) foreach(var fact in RuneHistory(recorder.Player,1)) recorder.Enqueue(fact);
            start.Left.Save(StoryWorld,Summary,Hero(A,7,27)); start.Left.Flush(); OpenStoryWindow(start);
        }
        using var table=new StreamWriter(Path.Combine(ctx.Need("TempDir"),"pair-story-restart-cost.tsv"));
        table.WriteLine("priorCheckpoints\tmedianHoldMs\tmedianPeerHeaderEndMs\tmedianPeerHeaderMs\tmaxReceiptVisits\tsamples\tresult");
        using var samples=new StreamWriter(Path.Combine(ctx.Need("TempDir"),"pair-story-restart-samples.tsv"));
        samples.WriteLine("depth\ttrial\tholdMs\theaderEndMs\theaderMs\tvisits\treleases\tchild");
        bool withinBudget=true;
        foreach(int depth in new[]{384,2000})
        {
            // Both closed histories have a real object, ticket and empty carry
            // per checkpoint. Reopen normally before timing the restart exchange.
            using (var a=f.Store(A.Value[4..],A,B))
            using (var b=f.Store(B.Value[4..],B,A))
            {
                while(a.Head!.Manifest.Generation<depth)
                {
                    var next=a.Commit(Coop,true,Summary,a.Head.Files);
                    Copy(b,next); b.Reconcile(next.Hash);
                }
                Equal(a.Head.Hash,b.Head!.Hash,"same cold seed on both disks");
            }
            using var link=new Cable(f,A,B,Codec);
            link.Synced(); link.Host.Play(true); link.Drain();
            var bytes=link.Left.Content(PairStore.World)!;
            link.Host.PauseRestart=name=>link.Host.Boundary(true,name);
            link.Client.PauseRestart=name=>link.Client.Boundary(true,name);
            var hold=new Stopwatch();
            int releases=0,visits=0;
            link.Host.ReleaseRestart=link.Client.ReleaseRestart=()=>{if(++releases==2)hold.Stop();};
            link.Left.Store.Checkpoint=link.Right.Store.Checkpoint=p=>{if(p=="story-receipt-anchor")Interlocked.Increment(ref visits);};
            var holds=new List<double>(); var headers=new List<double>(); var headerEnds=new List<double>(); int maxVisits=0;
            for(int trial=0;trial<=7;trial++)
            {
                link.Left.Save(bytes,Summary,Hero(A,7,27)); link.Left.Flush();
                releases=visits=0;
                hold.Restart(); link.Host.HoldRestart();
                double headerMs=0,headerEndMs=0; int ends=0;
                while(link.Wire.TryPeek(out var frame))
                {
                    if(!frame.ToHost && frame.Line.Contains("|header|"))
                    {
                        long tick=Stopwatch.GetTimestamp(); link.Step();
                        double elapsed=Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                        headerMs+=elapsed;
                        if(frame.Line.StartsWith("PAIR_END|")){headerEndMs+=elapsed; ends++;}
                    }
                    else link.Step();
                }
                True(releases==2 && !hold.IsRunning && ends==1,"one child header and two restart releases");
                True(!link.Trace.Any(l=>l.StartsWith("PAIR_RANGE|") || l.StartsWith("PAIR_PARENTS|") || l.StartsWith("PAIR_PARENT|")),
                    "the covered checkpoint needs no archive lookup during restart");
                Equal(PairCopy.Ready,link.Host.View.Status,"host released"); Equal(PairCopy.Ready,link.Client.View.Status,"peer released");
                Equal(link.Left.Revision,link.Right.Revision,"same released checkpoint");
                foreach(var end in new[]{link.Left,link.Right})
                {
                    var data=PairStoryData.From(end.Store.Head)!;
                    True(data.Lane(A).Count==2 && data.Lane(B).Count==2 && !end.StoryPending,"two confirmed facts on each device");
                }
                double ms=hold.Elapsed.TotalMilliseconds;
                samples.WriteLine(FormattableString.Invariant($"{depth}\t{trial}\t{ms:F3}\t{headerEndMs:F3}\t{headerMs:F3}\t{visits}\t{releases}\t{link.Left.Revision}"));
                if(trial!=0){holds.Add(ms);headers.Add(headerMs);headerEnds.Add(headerEndMs);maxVisits=Math.Max(maxVisits,visits);}
                link.Trace.Clear();
            }
            double median=holds.Order().ElementAt(3), header=headers.Order().ElementAt(3);
            bool pass=median<=120 && maxVisits is >0 and <=32;
            withinBudget &= pass;
            table.WriteLine(FormattableString.Invariant($"{depth}\t{median:F3}\t{headerEnds.Order().ElementAt(3):F3}\t{header:F3}\t{maxVisits}\t7\t{(pass?"PASS":"FAIL")}"));
            table.Flush(); samples.Flush();
            ctx.Note(FormattableString.Invariant($"depth {depth}, restart {median:F2} ms, header {header:F2} ms, visits {maxVisits}"));
        }
        True(withinBudget,"restart median exceeds 120 ms or anchor count is outside 1..32; see pair-story-restart-cost.tsv");
    }

    public static void TestPairOrdinaryRelayVotes102(TestContext ctx)
    {
        using var table=new StreamWriter(Path.Combine(ctx.Need("TempDir"),"pair-story-relay.tsv"));
        table.WriteLine("thinSource\twinner\tconnection\tmissingHeader\tselectedHash\tresult");
        foreach (bool hostSource in new[]{false,true})
        foreach (bool keepNew in new[]{false,true})
        {
            using var f=new Fixture(ctx);
            var chain=DeviceHistory(f,6);
            PlayerId source=hostSource?A:B,target=hostSource?B:A;
            using(var full=f.Store("full",target,source))
                foreach(var r in chain){Copy(full,r);full.Reconcile(r.Hash);}
            Cable Link(string other)=>new(f,A,B,null,hostSource?other:"thin",hostSource?"thin":other);
            using(var migrate=Link("full"))
            {
                migrate.Synced();
                var relay=(hostSource?migrate.Left:migrate.Right).Store;
                True(relay.HasHeader(chain[4].Hash) && !relay.HasHeader(chain[3].Hash),"ordinary fresh G6 with G5 and no G4");
            }
            PairRevision older;
            using(var peer=f.Store("divergent",target,source))
            {
                Copy(peer,chain[0]);peer.Reconcile(chain[0].Hash);
                var files=new Dictionary<string,byte[]>(chain[1].Files){[PairStore.World]=Image("other-G2",22,Empty,Empty)};
                older=peer.Commit(Coop,true,Summary,files);
            }
            var winner=keepNew?chain[^1]:older;
            for(int connection=1;connection<=2;connection++)
            {
                using var wire=Link("divergent"); wire.Drain();
                for(int i=0;i<4;i++){wire.Host.Refresh();wire.Client.Refresh();wire.Drain();}
                Equal(PairCopy.Fork,wire.Host.View.Status,"host has both choices"); Equal(PairCopy.Fork,wire.Client.View.Status,"peer has both choices");
                True(!wire.Trace.Any(l=>l.StartsWith("PAIR_NOHEADER|")),"only int6 records on wire 102");
                True(wire.Trace.Any(l=>l.StartsWith("PAIR_WANT|") && l.Contains("|"+chain[3].Hash+"|header|")),"ordinary delta really reached missing G4");
                if(connection==2)
                {
                    wire.Host.Vote(winner.Hash); wire.Client.Vote(winner.Hash); wire.Synced(); wire.Host.Play(true); wire.Drain();
                    True(wire.Host.Playing && wire.Client.Playing,"joint vote continued");
                    foreach(var end in new[]{wire.Left,wire.Right})
                    {
                        True(end.Store.HasObject(older.Hash) && end.Store.HasObject(chain[^1].Hash),"both original payloads retained");
                        end.BeginContinue();
                        True(end.Content(PairStore.World)!.SequenceEqual(winner.Files[PairStore.World]),"exact selected checkpoint on Continue");
                        RestoreMatrixHero(end,end.Players.Local);
                    }
                }
                table.WriteLine($"{(hostSource?"host":"peer")}\t{(keepNew?"G6":"G2")}\t{connection}\t{chain[3].Hash}\t{winner.Hash}\tPASS");
            }
        }
    }

    public static void TestPairWholeObjectDisconnectBeforeEnd(TestContext ctx)
    {
        foreach(string kind in new[]{"header","save"})
        {
            using var f=new Fixture(ctx);
            var saved=OldStoryPair(f);
            using(var interrupted=new Cable(f,A,B))
            {
                while(!interrupted.Wire.Peek().Line.StartsWith("PAIR_END|") || !interrupted.Wire.Peek().Line.Contains("|"+kind+"|"))
                    interrupted.Step();
                var store=interrupted.Right.Store;
                True(store.HasHeader(saved.Hash) && (kind=="header" || store.HasObject(saved.Hash)),"complete verified object survived before END");
                True(store.Head==null && !interrupted.Trace.Any(l=>l.StartsWith("PAIR_ACK|") && l.EndsWith(saved.Hash)),"no premature publication or ACK");
            }
            using var resume=new Cable(f,A,B); resume.Synced();
            Equal(saved.Hash,resume.Right.Revision,"cold receiver published the verified copy");
            True(!resume.Trace.Any(l=>l.StartsWith("PAIR_CHUNK|") && l.Contains("|"+kind+"|")),"no retransmission of verified bytes");
        }
    }

    public static void TestPairPreviewArchiveAcrossDisjointStores(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var seed=DeviceHistory(f,2);
        var chain=new List<PairRevision>{seed[0]};
        using (var full=f.Store("full",A,B))
        {
            Copy(full,seed[0]); full.Reconcile(seed[0].Hash);
            // JSON whitespace is part of the content address. This is a valid
            // manifest larger than a wire chunk, with the original payload.
            byte[] padded=[..seed[1].Header,..Enumerable.Repeat((byte)' ',PairWire.Chunk)];
            chain.Add(full.Import(PairFiles.Hash(padded),padded,seed[1].Files));
            full.Reconcile(chain[1].Hash);
            for(int i=3;i<=6;i++) chain.Add(full.Commit(Coop,true,Summary,chain[^1].Files));
        }
        using (var sparse=f.Store("sparse",A,B))
        {
            foreach(int i in new[]{0,1,4}) sparse.KeepHeader(chain[i].Hash,chain[i].Header);
            Copy(sparse,chain[5]); sparse.Reconcile(chain[5].Hash);
            True(!sparse.IsPublishedAncestor(chain[1].Hash),"the supplier lacks the path to its G2");
        }
        using (var bridge=f.Store("bridge",B,A))
            foreach(int i in new[]{2,3}) bridge.KeepHeader(chain[i].Hash,chain[i].Header);

        foreach (bool disconnected in new[]{false,true})
        {
            using var wire=new Cable(f,A,B,Codec,disconnected?"bridge":"empty",disconnected?"sparse":"full",
                PairHistoryLimits.Default with {BatchBytes=PairWire.Chunk});
            while (!wire.Wire.Peek().Line.StartsWith("PAIR_RANGE_END|")) wire.Step();
            wire.Client.CloseBoundary();
            wire.Step(); // Ignore an archive offer delivered after the local window closed.
            wire.Client.Boundary(true);
            wire.Synced();
            True(chain.All(r=>wire.Right.Store.HasHeader(r.Hash)),"relay acquired every header from the two stores");
            True(wire.Trace.Any(l=>l.StartsWith("PAIR_RANGE_END|") && l.EndsWith("|single")),
                "large parent handed to the resumable pull");
            True(wire.Trace.Any(l=>l.StartsWith("PAIR_CHUNK|") && l.Contains("|"+chain[1].Hash+"|header|12288|")),
                "large header actually resumed at the next chunk");
            True(wire.Right.Store.HeaderBytes(chain[1].Hash).SequenceEqual(chain[1].Header),"unchanged addressed bytes");
            wire.Host.Play(true); wire.Drain();
            True(wire.Host.Playing && wire.Client.Playing,"continued the G6 payload");
        }
        using var batched=new Cable(f,A,B,Codec,"large-batch","full");
        batched.Synced();
        True(batched.DeliveredHeader(chain[1].Hash) &&
            !batched.Trace.Any(l=>l.StartsWith("PAIR_WANT|") && l.Contains("|"+chain[1].Hash+"|header|")),
            "a manifest larger than a transport frame fit the negotiated range");
        True(batched.Right.Store.HeaderBytes(chain[1].Hash).SequenceEqual(chain[1].Header),"complete large range manifest");
        batched.Host.Play(true); batched.Drain();
        True(batched.Host.Playing && batched.Client.Playing,"continued the batched G6 payload");
    }
}
