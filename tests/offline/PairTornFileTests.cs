using System.Text;
using System.Text.Json;
using TwinCells.Pairs;
using static TwinCells.Tests.Offline.StoryDiskFixture;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static partial class PairTests
{
    private static IEnumerable<byte[]> TornImages(byte[] wrong)
    {
        yield return new byte[wrong.Length];
        yield return [];
        var noise = new byte[wrong.Length];
        new Random(31976).NextBytes(noise);
        yield return noise;
        yield return wrong;
    }

    private static void Quarantined(string root,string pattern,byte[] before)
    {
        var path = Directory.GetFiles(Path.Combine(root,"quarantine"),pattern).Single();
        True(File.ReadAllBytes(path).SequenceEqual(before),"quarantine retained the original "+pattern);
    }

    public static void TestPairTornAnswer(TestContext ctx)
    {
        var wrong = JsonSerializer.SerializeToUtf8Bytes(new {Draft=new string('a',64),Hero=Hero(B,8,81)});
        foreach (var bytes in TornImages(wrong))
        {
            using var f = new Fixture(ctx);
            var parent = OldStoryPair(f);
            string root;
            using (var wire = new Cable(f,A,B,Codec))
            {
                StoryPlay(wire);
                wire.Left.Save(StoryWorld,Summary,Hero(A,7,27)); wire.Left.Flush();
                root = wire.Right.Store.Root;
            }
            File.WriteAllBytes(Path.Combine(root,"local-confirmation.json"),bytes);
            using var cold = new Cable(f,A,B,Codec);
            cold.Synced();
            True(cold.Trace.Any(line=>line.StartsWith("PAIR_HERO|")),"new answer sent");
            Equal(parent.Hash,cold.Left.Store.Head!.Manifest.Parent,"exactly one confirmation");
            Equal(28,HeroRecord.Read(cold.Left.Store.Head.Files[B.HeroFile],B).Fields!.Cells,"fresh personal record");
            // An intact answer for another save is no damage: the pair can still return to that save.
            if (bytes == wrong) True(File.ReadAllBytes(Path.Combine(root,"local-confirmation-1.json")).SequenceEqual(wrong) &&
                !Directory.Exists(Path.Combine(root,"quarantine")),"earlier answer kept beside the new one");
            else Quarantined(root,"local-confirmation-*.json",bytes);
        }
    }

    public static void TestPairTornResume(TestContext ctx)
    {
        var chunk = new byte[PairWire.Chunk];
        string hash = PairFiles.Hash(chunk);
        var wrong = JsonSerializer.SerializeToUtf8Bytes(new {Revision=new string('a',64),Offset=chunk.Length});
        foreach (string kind in new[]{"hero","save","header"})
        foreach (var bytes in TornImages(wrong))
        {
            using var f = new Fixture(ctx);
            var data = Path.Combine(f.Path,"receive",kind+".part");
            new PairPartial(f.Path,kind,hash).Append(0,chunk.Length+1,hash,chunk);
            File.WriteAllBytes(data+".json",bytes);
            var cold = new PairPartial(f.Path,kind,hash);
            Equal(0,cold.Offset,"lost receipt resets "+kind);
            Equal(0L,new FileInfo(data).Length,"unproven tail truncated");
            using var receipt = JsonDocument.Parse(File.ReadAllBytes(data+".json"));
            Equal(hash,receipt.RootElement.GetProperty("Revision").GetString(),"receipt rebound");
            Equal(0,receipt.RootElement.GetProperty("Offset").GetInt32(),"offset persisted");
        }
    }

    public static void TestPairTornLoading(TestContext ctx)
    {
        foreach (string marker in new[]{"loading","loading-v2"})
        foreach (var bytes in TornImages(Encoding.ASCII.GetBytes(new string('a',64))))
        {
            using var f = new Fixture(ctx);
            var head = OldStoryPair(f);
            using (var s = f.Store(A.Value[4..],A,B))
            {
                File.WriteAllBytes(Path.Combine(s.Root,marker),bytes);
            }
            using var cold = f.Store(A.Value[4..],A,B);
            Equal(head.Hash,cold.Head!.Hash,"stale marker did not retire the generation");
            True(!File.Exists(Path.Combine(cold.Root,marker)) && !File.Exists(Path.Combine(cold.Root,"load-retry")),
                "stale marker never counts as a failed load");
            Quarantined(cold.Root,marker+"-*",bytes);
        }
    }

    public static void TestPairLoadMigrationPowerLoss(TestContext ctx)
    {
        // A rollback can leave a matching retry from before Beta 1 armed its own
        // marker. No intermediate state may turn that into a second v2 failure.
        foreach (bool duplicate in new[]{false,true})
        foreach (bool priorRetry in new[]{false,true})
        {
            int steps=0;
            for (int cut=0; cut<=steps; cut++)
            {
                using var f=new Fixture(ctx);
                string root,tip,parent;
                using (var s=f.Store("a",A,B))
                {
                    root=s.Root;
                    parent=Commit(s,1).Hash;
                    tip=Commit(s,2).Hash;
                }
                string legacy=Path.Combine(root,"loading"), current=legacy+"-v2", retry=Path.Combine(root,"load-retry");
                File.WriteAllText(legacy,tip);
                if (duplicate) File.WriteAllText(current,tip);
                if (priorRetry) File.WriteAllText(retry,tip);
                int visited=0;
                try
                {
                    PairFiles.AfterIo.Value=(_,_)=>{ if (++visited==cut) throw new InterruptedWrite(); };
                    using var migrated=f.Store("a",A,B);
                    Equal(0,cut,"cut reached");
                    steps=visited;
                    True(steps>0,"observed migration I/O");
                }
                catch (InterruptedWrite) when (cut!=0) { }
                finally { PairFiles.AfterIo.Value=null; }
                using (var cold=f.Store("a",A,B))
                {
                    Equal(tip,cold.Head?.Hash,$"cut {cut} duplicate={duplicate} retry={priorRetry} kept HEAD");
                    True(!File.Exists(legacy) && !File.Exists(current) && File.ReadAllText(retry)==tip && cold.EarlierRun()==null,"one retry after migration");
                    cold.ArmLoad();
                }
                using var second=f.Store("a",A,B);
                Equal(tip,second.Head?.Hash,"nor does a rearmed failure retire the tip");
                Equal(parent,second.EarlierRun()?.Hash,"but only that one offers the save before it");
            }
            ctx.Note($"marker migration duplicate={duplicate} retry={priorRetry} cuts={steps}");
        }
    }

    public static void TestPairTornArchive(TestContext ctx)
    {
        foreach (bool preview in new[]{false,true})
        foreach (int index in preview ? new[]{0,1,2} : new[]{1,2})
        {
            using var seed = new Fixture(ctx);
            var wrong = DeviceHistory(seed,4)[3].Header;
            foreach (var bytes in TornImages(wrong))
            {
                using var f = new Fixture(ctx);
                var chain = DeviceHistory(f,3);
                var item = chain[index];
                using (var dest = f.Store(B.Value[4..],B,A))
                {
                    dest.KeepHeader(item.Hash,item.Header);
                    File.WriteAllBytes(Path.Combine(dest.Root,"headers",item.Hash),bytes);
                }
                using var wire = new Cable(f,A,B,preview ? Codec : null);
                wire.Synced();
                Equal(chain[^1].Hash,wire.Right.Revision,"cold reader adopted child");
                True(wire.DeliveredHeader(item.Hash),"actual header redelivery "+index);
                Quarantined(wire.Right.Store.Root,"header-"+item.Hash+"-*",bytes);
                True(item.Header.SequenceEqual(wire.Right.Store.HeaderBytes(item.Hash)),"exact revision restored");
            }
        }
    }

    public static void TestPairTornPublishedParent(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var parent = OldStoryPair(f);
        PairRevision child;
        using (var wire = new Cable(f,A,B,Codec))
        {
            var (a,b) = StoryPlay(wire);
            foreach (var r in new[]{a,b}) r.Enqueue(PairAward(r.Player));
            wire.Left.Save(StoryWorld,Summary,Hero(A,7,27)); wire.Left.Flush();
            OpenStoryWindow(wire);
            child = wire.Left.Store.Head!;
        }
        // A new PC holds only the tip payload and its direct parent's header.
        using (var thin = f.Store("thin",B,A))
        {
            thin.KeepHeader(parent.Hash,parent.Header);
            Copy(thin,child); thin.Reconcile(child.Hash);
            File.WriteAllBytes(Path.Combine(thin.Root,"headers",parent.Hash),[]);
        }
        using (var cold = f.Store("thin",B,A))
        {
            True(cold.HasObject(child.Hash) && cold.Head?.Hash==child.Hash,"parent hole cannot reject the published child");
            Quarantined(cold.Root,"header-"+parent.Hash+"-*",[]);
        }
        using var retry = new Cable(f,A,B,Codec,peerSaveDirectory:"thin");
        retry.Synced();
        True(retry.DeliveredHeader(parent.Hash),"equal tips still repair missing parent");
        Equal(child.Hash,retry.Right.Store.ReopenStoryHead()!.Hash,"revalidated local ticket");
    }

    public static void TestPairTornServe(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var chain = DeviceHistory(f,2);
        using var wire = new Cable(f,A,B,Codec);
        wire.Synced();
        var root = wire.Right.Store.Root;
        var parent = chain[0].Hash;
        var address = wire.Trace.First(l=>l.StartsWith("PAIR_HEAD|")).Split('|');
        File.WriteAllBytes(Path.Combine(root,"headers",parent),chain[1].Header);
        wire.Trace.Clear();
        wire.Client.Receive($"PAIR_WANT|{address[1]}|{address[2]}|{parent}|header|0");
        True(wire.Trace.Single().StartsWith("PAIR_NOHEADER|"),"serve never sent incorrect bytes");
        Quarantined(root,"header-"+parent+"-*",chain[1].Header);
    }

    // Two PCs for the same player leave competing suffixes under one address.
    // Republishing that child must archive the old carry before replacing it.
    private static void ArchiveCarry(Fixture f)
    {
        using var source = f.Store("source",A,B);
        var first = source.Commit(Coop,true,Summary,new() {
            [PairStore.World]=StoryWorld,[A.HeroFile]=Hero(A,3,13).Encode(),[B.HeroFile]=Hero(B,4,24).Encode() });
        var next = source.Commit(Coop,true,Summary,new(first.Files));
        using var target = f.Store("target",A,B);
        Copy(target,first); target.Reconcile(first.Hash);
        var writer = new PairStoryStore(target,Coop,Codec);
        writer.Append(writer.Read().Durable,PairAward(writer.Player));
        var other = new PairStoryStore(source,Coop,Codec);
        other.Append(other.Read().Durable,PairAward(other.Player,2));
        File.Copy(StoryReceipt(source,next.Hash),StoryReceipt(target,next.Hash));
        Copy(target,next); target.Reconcile(next.Hash);
    }

    public static void TestPairDurabilityOrder(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var events = new List<(string Op,string Path)>();
        var moves = new List<(string From,string To,int At)>();
        void Step(string op,string path) => events.Add((op,path));
        PairFiles.AfterIo.Value = Step;
        PairFiles.AfterMove.Value = (from,to)=>moves.Add((from,to,events.Count));
        try
        {
            ArchiveCarry(f);
            OldStoryPair(f);
            using var wire = new Cable(f,A,B,Codec);
            var (a,b) = StoryPlay(wire);
            foreach (var r in new[]{a,b}) { r.Enqueue(PairAward(r.Player)); r.Flush(); }
            wire.Left.Save(StoryWorld,Summary,Hero(A,7,27)); wire.Left.Flush();
            var parent = wire.Left.Revision;
            wire.Sending = (host,line) => {
                var store = (host ? wire.Left : wire.Right).Store;
                if (line.StartsWith("PAIR_ACK|") && !line.EndsWith(parent!)) Step("ACK",Path.Combine(store.Root,"HEAD"));
                if (line.StartsWith("PAIR_HERO|")) Step("HERO",Path.Combine(store.Root,"local-confirmation.json"));
            };
            OpenStoryWindow(wire);
            wire.Host.Refresh(); wire.Client.Refresh(); wire.Synced(); // repeated ACK path
        }
        finally { PairFiles.AfterIo.Value = null; PairFiles.AfterMove.Value = null; }

        void CheckWrite(string path,int end)
        {
            var ops = events.Take(end).Where(e=>e.Path==path).Select(e=>e.Op);
            True(ops.SequenceEqual(new[]{"create","write","flush"}),"write ahead "+Path.GetFileName(path));
        }
        int receipts=0, archive=0, tickets=0, shared=0;
        var paired=new HashSet<string>();
        int imports=0;
        foreach (var (from,to,at) in moves)
        {
            string name = Path.GetFileName(to);
            if (Path.GetFileName(Path.GetDirectoryName(to))=="generations" &&
                to.StartsWith(Path.Combine(f.Path,B.Value[4..])+Path.DirectorySeparatorChar,StringComparison.Ordinal))
            {
                CheckWrite(Path.Combine(from,"manifest.json"),at);
                imports++;
            }
            if (name.EndsWith(".receipt"))
            {
                receipts++;
                if (Path.GetFileName(Path.GetDirectoryName(to))=="archive") archive++;
            }
            else if (name is not ("identity.json" or "HEAD" or "WAITING" or "local-confirmation.json") &&
                !name.EndsWith(".spki")) continue;
            Equal(("rename",to),events[at],"rename trace");
            CheckWrite(from,at);
            if (name is "HEAD" or "WAITING")
                Equal(("flush",to),events[at+1],"installed pointer flushed");
            if (name=="HEAD")
            {
                var root = Path.GetDirectoryName(to)!;
                var ticket = Path.GetFileName(from);
                var history = Path.Combine(root,"history",ticket);
                True(events.IndexOf(("flush",from)) < events.IndexOf(("create",history)),"reservation before history");
                int submitted=events.IndexOf(("write-through",history));
                if (submitted<0) CheckWrite(history,at);
                else
                {
                    // Pending is already durable. Only the matching carry on
                    // this seat may replace the history barrier before HEAD.
                    var carry=moves.Single(m=>m.At>submitted && m.At<at &&
                        m.To.StartsWith(Path.Combine(root,"story-receipts-v2")+Path.DirectorySeparatorChar,StringComparison.Ordinal) &&
                        Path.GetFileName(m.To)==ticket[21..]+".receipt");
                    True(events.Where(e=>e.Path==history).Select(e=>e.Op).SequenceEqual(new[]{"create","write-through"}) &&
                        events.IndexOf(("flush",carry.From))>submitted,"history covered by local carry");
                    CheckWrite(carry.From,carry.At);
                    paired.Add(to);
                    shared++;
                }
                tickets++;
            }
        }
        True(archive==1 && receipts>=7 && tickets>=4,"archive, append, carry and ticket coverage");
        Equal(2,imports,"peer imports durable before directory rename");
        Equal(2,moves.Count(m=>m.To.EndsWith(".spki")),"both pins");
        Equal(2,moves.Count(m=>Path.GetFileName(m.To)=="identity.json"),"both identities");
        True(moves.Any(m=>Path.GetFileName(m.To)=="WAITING"),"waiting covered");
        var acks = new List<string>();
        int offers=0;
        for (int i=0;i<events.Count;i++)
        {
            var (op,path) = events[i];
            if (op is not ("ACK" or "HERO")) continue;
            var last = events.Take(i).Last(e=>e.Path==path && e.Op is "rename" or "flush");
            if (op=="ACK") { Equal("flush",last.Op,"HEAD rename barrier before ACK"); acks.Add(path); }
            else { Equal("rename",last.Op,"answer installed before HERO"); offers++; }
        }
        True(offers>0 && acks.Distinct().Count()==2 && acks.Count>2,"both ACKs and redelivery");
        if (OperatingSystem.IsWindows()) True(acks.All(paired.Contains),"both story publications share history and carry flushes");
        ctx.Note($"receipts={receipts} archived={archive} publications={tickets} ACK={acks.Count} HERO={offers} shared={shared}");
    }

    public static void TestPairHistoryBarrierOnRetry(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        using var store=f.Store("retry",A,B);
        var first=Commit(store,1);
        var writer=new PairStoryStore(store,Coop,Codec);
        writer.Append(writer.Read().Durable,PairAward(writer.Player));
        // The orphan carry from the denied rename covers exactly this
        // branch. Retry writes no new receipt to drain the second ticket.
        store.Checkpoint=point=>{ if (point=="before-head-rename") throw new InterruptedWrite(); };
        Reject<InterruptedWrite>(()=>store.Commit(Coop,true,Summary,new(first.Files)));
        store.Checkpoint=null;
        var events=new List<(string Op,string Path)>();
        PairFiles.AfterIo.Value=(op,path)=>events.Add((op,path));
        try { store.Commit(Coop,true,Summary,new(first.Files)); }
        finally { PairFiles.AfterIo.Value=null; }
        var pointer=Path.Combine(store.Root,"HEAD");
        var ticket=File.ReadAllText(pointer);
        var history=Path.Combine(store.Root,"history",ticket);
        var pending=Path.Combine(store.Root,"pending",ticket);
        int reserved=events.IndexOf(("flush",pending)), created=events.IndexOf(("create",history));
        int write=events.FindIndex(e=>e.Path==history && e.Op is "write" or "write-through");
        int flush=events.IndexOf(("flush",history)), publish=events.IndexOf(("rename",pointer));
        True(!events.Any(e=>e.Op=="rename" && e.Path.EndsWith(".receipt")),"identical carry reused");
        True(reserved>=0 && reserved<created && created<write && write<flush && flush<publish,
            "retry needs its own history flush before HEAD");
        Equal(ticket,File.ReadAllText(history),"complete retry ticket");
    }
}
