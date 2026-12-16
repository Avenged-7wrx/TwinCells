using TwinCells.Pairs;
using static TwinCells.Tests.Offline.StoryDiskFixture;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static partial class PairTests
{
    public static void TestPairOrdinaryExplicitAddress(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var chain=DeviceHistory(f,6);
        using (var source=f.Store("sparse-source",A,B))
        using (var dest=f.Store("bridge",B,A))
        {
            foreach(int i in new[]{0,1,4}) source.KeepHeader(chain[i].Hash,chain[i].Header);
            Copy(source,chain[5]); source.Reconcile(chain[5].Hash);
            Copy(dest,chain[0]); dest.Reconcile(chain[0].Hash);
            foreach(int i in new[]{2,3}) dest.KeepHeader(chain[i].Hash,chain[i].Header);
            True(!source.IsPublishedAncestor(chain[1].Hash),"G2 lies outside int6's supply permission");
        }
        using var link=new Cable(f,A,B,null,"bridge","sparse-source");
        link.Synced();
        True(link.Trace.Count(l=>l.EndsWith("|-|address-header|0|0")) is 1 or 2,"active readers explicitly requested extension replies once per direction");
        int offer=link.Trace.FindIndex(l=>l.Contains("|"+chain[1].Hash+"|address-header|"));
        int request=link.Trace.FindIndex(l=>l.StartsWith("PAIR_ADDRESS|") && l.Contains("|"+chain[1].Hash+"|"));
        int supply=link.Trace.FindIndex(l=>l.StartsWith("PAIR_CHUNK|") && l.Contains("|"+chain[1].Hash+"|header|"));
        True(offer>=0 && offer<request && request<supply,"extra header served only after the explicit address request");
        link.Host.Play(true); link.Drain();
        True(link.Host.Playing && link.Client.Playing && link.Right.Revision==chain[5].Hash,"bridge continued G6");
    }

    public static void TestPairPreviewDurableVerifiedPrefix(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var chain=DeviceHistory(f,8);
        string full=A.Value[4..], root;
        using (var first=new Cable(f,A,B,Codec,"relay",full))
        {
            first.Synced(); root=first.Right.Store.Root;
            Equal(chain[7].Hash,first.Right.Store.VerifiedPrefix,"complete archive certified");
        }
        using (var source=f.Store(full,A,B))
            chain.Add(source.Commit(Coop,true,Summary,chain[^1].Files));
        using (var older=f.Store("older",A,B))
            foreach(var r in chain.Take(7)) { Copy(older,r); older.Reconcile(r.Hash); }
        // A rescan of the already verified G4 would now fail, including a
        // local rescan that never emitted a wire frame or charged a counter.
        using var locked=new FileStream(Path.Combine(root,"headers",chain[3].Hash),FileMode.Open,FileAccess.Read,FileShare.None);
        foreach (var source in new[]{full,"older"})
        {
            using var cold=new Cable(f,A,B,Codec,"relay",source);
            cold.Synced();
            Equal(chain[8].Hash,cold.Right.Store.VerifiedPrefix,"cold child or older remote retained the verified G9");
            Equal(chain[8].Hash,cold.Left.Revision,"both published G9");
            True(!cold.Trace.Any(l=>l.StartsWith("PAIR_RANGE|")),"covered remote needed no range");
        }
    }

    public static void TestPairPreviewEqualSparseThenChild(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var chain=DeviceHistory(f,6);
        using (var sparse=f.Store("sparse-equal",B,A))
        {
            sparse.KeepHeader(chain[4].Hash,chain[4].Header);
            Copy(sparse,chain[5]); sparse.Reconcile(chain[5].Hash);
        }
        using var link=new Cable(f,A,B,Codec,"sparse-equal",A.Value[4..]);
        link.Synced();
        True(link.Right.Store.VerifiedPrefix==null && !link.Trace.Any(l=>l.StartsWith("PAIR_RANGE|")),
            "matching sparse heads neither scanned nor certified unknown ancestry");
        var child=link.Left.Store.Commit(Coop,true,Summary,chain[^1].Files);
        link.Left.Reconcile(child.Hash); link.Host.Refresh(); link.Synced();
        True(chain.All(r=>link.Right.Store.HasHeader(r.Hash)) && link.DeliveredHeader(chain[3].Hash),
            "an equal advertisement could not hide the sparse G4 after the child arrived");
        Equal(child.Hash,link.Right.Store.VerifiedPrefix,"all child ancestors now verified");
    }

    // Enumerate G8 meetings on real stores. The oracle is the union of the two
    // header sets and the known, selected world. An insufficient physical-link
    // quota must leave a durable prefix that a fresh connection can extend.
    public static void TestPairPreviewSmallWireLimits(TestContext ctx)
    {
        using var seed = new Fixture(ctx);
        var chain = DeviceHistory(seed,8);
        PairRevision side, vote;
        using (var branch=seed.Store("branch",B,A))
        using (var main=seed.Store("main",A,B))
        {
            Copy(branch,chain[0]); branch.Reconcile(chain[0].Hash);
            side=Commit(branch,54);
            foreach (var r in chain.Take(7)) { Copy(main,r); main.Reconcile(r.Hash); }
            Copy(main,side);
            vote=main.Merge(side.Hash,chain[6].Hash);
        }
        int cases=0, meetings=0, sameLink=0, resumed=0, batchHits=0, entryHits=0, byteStops=0, singles=0, wireStops=0;
        foreach (bool voted in new[]{false,true})
        {
            var graph=voted ? chain.Take(7).Concat([side,vote]).ToArray() : chain.ToArray();
            var tip=graph[^1];
            int manifest=graph.Max(r=>r.Header.Length);
            var profiles=new[]{
                new PairHistoryLimits(1,1,16,16*manifest,manifest,2,2*manifest),
                new PairHistoryLimits(2,2,2,16*manifest,manifest,1,manifest),
                new PairHistoryLimits(1,3,16,manifest,manifest,3,3*manifest),
                new PairHistoryLimits(3,1,16,16*manifest,manifest,2,1),
                new PairHistoryLimits(3,2,16,16*manifest,manifest,4,4*manifest,32)
            };
            foreach (var limits in profiles)
            foreach (int age in new[]{0,1,3,7,8})
            foreach (bool split in new[]{false,true})
            foreach (bool swapped in new[]{false,true})
            {
                using var f=new Fixture(ctx);
                var previous=age==0 ? null : age==8 ? tip : chain[age-1];
                using (var source=f.Store("source",A,B))
                using (var dest=f.Store("dest",B,A))
                {
                    for (int i=0;i<graph.Length;i++)
                    {
                        var r=graph[i];
                        // Complementary stores can each bridge the other's gap.
                        if (!split || i%3!=1 || PairStore.Parents(tip.Manifest).Contains(r.Hash))
                            source.KeepHeader(r.Hash,r.Header);
                        if (split && i%3==1 || previous!=null && PairStore.Parents(previous.Manifest).Contains(r.Hash))
                            dest.KeepHeader(r.Hash,r.Header);
                    }
                    Copy(source,tip); source.Reconcile(tip.Hash);
                    if (previous!=null) { Copy(dest,previous); dest.Reconcile(previous.Hash); }
                    True(graph.All(r=>source.HasHeader(r.Hash)||dest.HasHeader(r.Hash)),"union covers every required header");
                }
                // A receipt on the returning main branch must follow the actual vote.
                if (split) RestoreDeviceReceipt(f,"dest",B,A,chain,1);
                int lastHeld=-1;
                for (int attempt=0;;attempt++)
                {
                    using var link=swapped ? new Cable(f,B,A,Codec,"source","dest",limits) :
                        new Cable(f,A,B,Codec,"dest","source",limits);
                    var target=swapped?link.Host:link.Client;
                    while (link.Wire.TryPeek(out var frame))
                    {
                        var end=frame.ToHost?link.Host:link.Client;
                        int before=end.ReceivedHeaders;
                        try { link.Step(); }
                        catch (Exception ex)
                        {
                            throw new TestFailure($"vote={voted} age={age} split={split} swap={swapped} attempt={attempt} limits={limits} " +
                                $"frame={frame.Line.Split('|')[0]} rx={end.ReceivedHistoryBytes}/{end.ReceivedHeaders} error={ex}");
                        }
                        if (frame.Line.StartsWith("PAIR_RANGE_DATA|"))
                        {
                            var data=frame.Line.Split('|');
                            True(int.Parse(data[5])+Convert.FromBase64String(data[6]).Length<=limits.BatchWireBytes,
                                "compressed range exceeded its negotiated transport allowance");
                        }
                        if (frame.Line.StartsWith("PAIR_RANGE_END|"))
                        {
                            int entries=end.ReceivedHeaders-before;
                            True(entries<=limits.BatchEntries,"batch exceeded its entry credit");
                            if (entries==limits.BatchEntries) batchHits++;
                            if (frame.Line.EndsWith("|single")) { singles++; if(limits.BatchWireBytes==32) wireStops++; }
                        }
                    }
                    foreach(var end in new[]{link.Host,link.Client})
                        True(end.ReceivedHistoryBytes<=limits.HistoryBytes && end.ReceivedHeaders<=limits.ReceivedEntries,
                            "physical connection exceeded its wire allowance");
                    if (target.ReceivedHeaders==limits.ReceivedEntries) entryHits++;
                    meetings++;
                    var dest=swapped?link.Left:link.Right;
                    if (link.Host.View.Status==PairCopy.Ready && link.Client.View.Status==PairCopy.Ready)
                    {
                        if (age==8 && !split) Equal(0,target.ReceivedHeaders,"equal HEAD charged an existing header");
                        if (age==8) True(!link.Trace.Any(l=>l.StartsWith("PAIR_RANGE|")),"equal HEAD walked the archive");
                        Equal(tip.Hash,dest.Revision,"independent selected tip");
                        link.Host.Play(true); link.Drain();
                        True(link.Host.Playing && link.Client.Playing,"Continue on both PCs");
                        dest.BeginContinue();
                        var native=Chunks(dest.Content(PairStore.World)!);
                        foreach(int field in new[]{0,2})
                        {
                            var actual=Unheap(native[field]);
                            Equal(voted?"ordinary-7":"ordinary-8",actual.Weapon,"selected world");
                            Equal(split?3:2,actual.Story.Items,"returning owner's receipt");
                        }
                        if (attempt==0) sameLink++; else resumed++;
                        break;
                    }
                    True(target.View.Status==PairCopy.Error &&
                        target.View.Detail?.Contains("Reconnect",StringComparison.Ordinal)==true,
                        $"missing actionable quota outcome age={age} split={split} vote={voted} limits={limits} state={link.Host.View}/{link.Client.View}");
                    Equal(previous?.Hash,dest.Revision,"both checkpoints survive an incomplete proof");
                    int held=graph.Count(r=>dest.Store.HasHeader(r.Hash));
                    True(held>lastHeld && attempt<graph.Length,"cold retry made no durable progress");
                    lastHeld=held;
                    if (limits.HistoryBytes==manifest) byteStops++;
                }
                cases++;
            }
            // A real header exactly at this model's manifest bound is valid.
            // A one-byte smaller bound must refuse the same immutable bytes.
            var largest=graph.First(r=>r.Header.Length==manifest);
            using var tight=new PairStore(Path.Combine(seed.Path,"tight-"+voted),new(A,B),GamePin,
                PairHistoryLimits.Default with {ManifestBytes=manifest-1});
            Reject<InvalidDataException>(()=>tight.KeepHeader(largest.Hash,largest.Header));
            True(!tight.HasHeader(largest.Hash),"oversized header reached disk");
        }
        True(batchHits>0 && entryHits>0 && byteStops>0 && singles>0 && wireStops>0 && resumed>0,"an injected bound was unreachable");
        string result=$"previewDiskGraphs=2 maxGeneration=8 cases={cases} physicalMeetings={meetings} "+
            $"sameLinkReady={sameLink} coldResumeReady={resumed} unionReady={cases} batchEntryHits={batchHits} "+
            $"receiveEntryHits={entryHits} byteCreditStops={byteStops} singleFallbacks={singles} compressedBatchStops={wireStops} manifestRejections=2 oracleFailures=0";
        ctx.Note(result);
        File.WriteAllText(Path.Combine(ctx.Need("TempDir"),"pair-preview-small-model.txt"),result+Environment.NewLine);
    }
}
