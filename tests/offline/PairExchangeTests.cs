using System.Diagnostics;
using TwinCells.Difficulty;
using TwinCells.Pairs;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static partial class PairTests
{
    // Independent leases, persistent LAN identities and immutable files on each "PC".
    // Only strings produced by the production encoder cross this queue.
    private sealed class Cable : IDisposable
    {
        internal readonly Queue<(bool ToHost,string Line)> Wire = new();
        internal readonly List<string> Trace = new();
        internal Action<bool,string>? Sending;
        internal readonly PairExchange Host, Client;
        internal PairSession Left = null!, Right = null!;
        internal bool Launched;
        internal DifficultyOptions? HostOptions = new DifficultyOptions(17, 0, CoopDifficulty.Hard, 0, CoopDifficulty.Easy);
        internal DifficultyOptions? ClientOptions = new DifficultyOptions(17, 0, CoopDifficulty.Hard, 0, CoopDifficulty.Easy);
        internal Cable(Fixture f, PlayerId host, PlayerId client, TwinCells.Story.IStoryImageCodec? story = null,
            string? peerSaveDirectory = null,string? hostSaveDirectory = null,PairHistoryLimits? limits = null)
        {
            PairExchange End(bool left, PlayerId id)
            {
                var pc = Path.Combine(f.Path, id.Value[4..]);
                var proof = new PairProof(left, LanIdentity.Open(Path.Combine(pc,"identity"), id.Value[4..]), Path.Combine(pc,"pins"));
                return new(left, proof, p => {
                    Equal(id, p.Local, "identity bound to its own PC");
                    var directory = left ? hostSaveDirectory : peerSaveDirectory;
                    var save = directory == null ? pc : Path.Combine(f.Path,directory);
                    var session = new PairSession(new PairStore(save,p,GamePin,limits ?? PairHistoryLimits.Default) {StoryPreview = story != null},left,story);
                    if (left) Left = session; else Right = session;
                    return session;
                }, line => { Sending?.Invoke(left,line); Wire.Enqueue((!left,line)); Trace.Add(line); }, _ => {},
                (q, reply) => reply(story != null && !q.HasRun ? HeroRecord.Starter(id) with {
                    Profile = new(left ? 71 : 82,0,left ? 17 : 28,null,null,null) } :
                    Hero(id,(byte)(left ? 7 : 8), left ? 27 : 28)), (_,_) => Launched = true);
            }
            Host = End(true,host); Client = End(false,client);
            Host.LaunchOptions = () => HostOptions;
            Client.LaunchOptions = () => ClientOptions;
            Host.Start(); Client.Start();
        }
        internal void Step()
        {
            var next = Wire.Dequeue();
            (next.ToHost ? Host : Client).Receive(next.Line);
        }
        internal void Drain()
        {
            for (int n=0; Wire.Count>0; n++)
            {
                if (n > 5000) throw new TestFailure("Pair protocol did not quiesce at "+Wire.Peek().Line[..9]);
                Step();
            }
        }
        internal void Synced()
        {
            Drain();
            Equal(PairCopy.Ready,Host.View.Status,"host ready");
            Equal(PairCopy.Ready,Client.View.Status,"client ready");
            Equal(Left.Revision,Right.Revision,"both heads");
        }
        // Independently decode completed range replies. A request by itself
        // doesn't prove that a particular ancestor crossed the wire.
        internal bool DeliveredHeader(string wanted)
        {
            if (Trace.Any(l=>l.StartsWith("PAIR_END|") && l.Contains("|"+wanted+"|header|"))) return true;
            var requests=new Dictionary<(string Tip,string Id),(string First,MemoryStream Data)>();
            foreach (var line in Trace)
            {
                if (!line.StartsWith("PAIR_RANGE")) continue;
                var f=line.Split('|');
                var key=(f[3],f[4]);
                if (f[0]=="PAIR_RANGE") { requests[key]=(f[5],new()); continue; }
                if (!requests.TryGetValue(key,out var range)) continue;
                if (f[0]=="PAIR_RANGE_DATA")
                {
                    Equal(range.Data.Length,long.Parse(f[5]),"contiguous range bytes");
                    range.Data.Write(Convert.FromBase64String(f[6]));
                }
                else if (f[0]=="PAIR_RANGE_END" && f[5]=="next")
                {
                    range.Data.Position=0;
                    using var zip=new System.IO.Compression.DeflateStream(range.Data,System.IO.Compression.CompressionMode.Decompress,true);
                    using var plain=new MemoryStream(); zip.CopyTo(plain); plain.Position=0;
                    using var reader=new BinaryReader(plain);
                    string? expected=range.First;
                    while (plain.Position<plain.Length)
                    {
                        int size=reader.ReadInt32();
                        True(size>0 && size<=plain.Length-plain.Position,"bounded complete range manifest");
                        var header=reader.ReadBytes(size);
                        var hash=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(header));
                        Equal(expected,hash,"range follows the requested parent addresses");
                        if (hash==wanted) return true;
                        using var json=System.Text.Json.JsonDocument.Parse(header);
                        expected=json.RootElement.GetProperty("Parent").GetString();
                    }
                    requests.Remove(key);
                }
            }
            return false;
        }
        public void Dispose() { Host.Dispose(); Client.Dispose(); }
    }

    private static PairRevision Seed(Fixture f, PlayerId local, PlayerId peer, byte marker, int size = 52007)
    {
        using var s = f.Store(local.Value[4..],local,peer);
        return s.Commit(Coop,true,Summary,new() {
            [PairStore.World] = Enumerable.Repeat(marker,size).ToArray(),
            [local.HeroFile] = Hero(local,marker,11).Encode(), [peer.HeroFile] = Hero(peer,2,22).Encode()
        });
    }

    public static void TestPairWireAB_BA_AC(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var saved = Seed(f,A,B,1);
        using (var ab = new Cable(f,A,B)) { ab.Synced(); Equal(saved.Hash,ab.Right.Revision,"host-only AB"); }
        using (var ac = new Cable(f,A,C)) { ac.Synced(); True(ac.Left.Revision == null && ac.Right.Revision == null,"AC empty"); }
        using (var ba = new Cable(f,B,A))
        {
            ba.Synced(); Equal(saved.Hash,ba.Left.Revision,"role reversal");
            Equal(0L,ba.Host.SentBytes + ba.Client.SentBytes,"equal heads exchange no payload");
            Equal(0, saved.Manifest.Summary.CoopDifficulty, "legacy HEAD has no recorded difficulty");
            ba.Host.Play(true); ba.Drain(); True(ba.Launched,"client receipt starts host launch");
            foreach (var endpoint in new[] { ba.Host, ba.Client })
            {
                True(endpoint.MatchesLaunchOptions(true, 0, (int)CoopDifficulty.Easy), "both peers admit legacy Easy");
                True(!endpoint.MatchesLaunchOptions(true, 0, (int)CoopDifficulty.Normal), "new-run default cannot replace Easy");
            }
        }
    }

    // The live link hash binds a proof to the protocol. Both nonces travel in PAIR_ID, so the
    // hash of a peer on another protocol can be rebuilt from the wire alone.
    private static string LiveLink(int protocol, PlayerId a, PlayerId b, string hostId, string clientId) => PairFiles.Hash([
        ..System.Text.Encoding.ASCII.GetBytes("TwinCells/pair/"+protocol), ..Convert.FromHexString(new PairIdentity(a,b).Key),
        ..Convert.FromBase64String(hostId.Split('|')[3]), ..Convert.FromBase64String(clientId.Split('|')[3])]);

    public static void TestPairLiveDomainFollowsProtocol(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        PairProof Open(bool host, PlayerId id) => new(host,LanIdentity.Open(Path.Combine(f.Path,id.Value[4..],"identity"),id.Value[4..]),
            Path.Combine(f.Path,id.Value[4..],"pins"));
        foreach (int protocol in new[] { 112, TwinCells.Identity.Product.Protocol })
        {
            using var host = Open(true,A);
            using var client = Open(false,B);
            string hostId = host.Id, clientId = client.Id;
            var fromHost = host.Identify(clientId.Split('|'));
            var fromClient = client.Identify(hostId.Split('|'));
            string link = LiveLink(protocol,A,B,hostId,clientId);
            Action accept = () => {
                foreach (var (side,line) in new[] { (host,fromClient), (client,fromHost) })
                {
                    var fields = line.Split('|');
                    fields[1] = link; // the only field of the proof that names the protocol
                    side.Accept(fields);
                }
            };
            if (protocol == 112)
            {
                Reject<InvalidDataException>(accept);
                Reject<InvalidDataException>(() => client.Accept([..fromHost.Split('|')[..1],link,..fromHost.Split('|')[2..]]));
                True(host.Connection != link && client.Connection != link,"112 link differs");
            }
            else accept();
        }
    }

    public static void TestPairMixedProtocolOpensNoStore(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var saved = Seed(f,A,B,1);
        using var mixed = new Cable(f,A,B);
        string hostId = mixed.Trace[0], clientId = mixed.Trace[1];
        True(hostId.StartsWith("PAIR_ID|host|") && clientId.StartsWith("PAIR_ID|client|"),"offers");
        // Deliver both offers, then answer the host as a 112 build with the same identity would.
        mixed.Step(); mixed.Step();
        var old = mixed.Wire.Single(x => x.ToHost && x.Line.StartsWith("PAIR_PROOF|")).Line.Split('|');
        old[1] = LiveLink(112,A,B,hostId,clientId);
        Reject<InvalidDataException>(() => mixed.Host.Receive(string.Join('|',old)));
        True(mixed.Left == null && mixed.Host.View.Status != PairCopy.Ready,"refused before a store is bound");
        using (var same = f.Store(A.Value[4..],A,B)) Equal(saved.Hash,same.Head!.Hash,"HEAD untouched");
    }

    // The pair key and everything on disk outlive a protocol change. No live link may leak into them.
    public static void TestPairStoreHasNoLiveDomain(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,B,A,3);
        string link, key;
        using (var ab = new Cable(f,A,B))
        {
            ab.Synced();
            var proof = ab.Trace.First(x => x.StartsWith("PAIR_PROOF|")).Split('|');
            (link,key) = (proof[1],proof[2]);
        }
        Equal("a86a5b1b07a86b2c45d9633c484354179f7d48f55a2bd9640f37c25ce0971525",key,"persistent key");
        var files = Directory.GetFiles(f.Path,"*",SearchOption.AllDirectories);
        True(files.Length > 4,"both stores written");
        foreach (var file in files)
        {
            var text = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(file));
            True(!file.Contains(link) && !text.Contains(link) && !text.Contains("TwinCells/pair/11"),"live link stored in "+Path.GetFileName(file));
        }
    }

    public static void TestPairWireOnlyAndNewerClient(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,B,A,3);
        using (var ab = new Cable(f,A,B)) ab.Synced();
        Seed(f,B,A,4); var newest = Seed(f,B,A,5);
        using var again = new Cable(f,A,B); again.Synced();
        Equal(newest.Hash,again.Left.Revision,"two-generation descendant on client wins");
        True(again.Left.Store.Head!.Files[PairStore.World][0]==5,"selected native world");
    }

    public static void TestPairWireOptionsRevision(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f, A, B, 1);
        using var cable = new Cable(f, A, B);
        cable.Synced();

        cable.HostOptions = null;
        cable.Host.Play(false);
        Equal(0, cable.Wire.Count, "host does not request play before acceptance");
        cable.HostOptions = new(17, 0, CoopDifficulty.Hard, 0, CoopDifficulty.Easy);
        cable.ClientOptions = cable.HostOptions.Value with { Revision = 16 };
        cable.Host.Play(true);
        var play = cable.Wire.Peek();
        var fields = play.Line.Split('|');
        True(!play.ToHost && fields[0] == "PAIR_PLAY", "host offers launch");
        Equal(7, fields.Length, "PLAY field count");
        Equal("17", fields[6], "PLAY carries accepted lobby revision");
        True(cable.Host.PlayPending, "selector can see the in-flight launch");
        cable.Step();
        True(cable.Wire.Peek().Line.StartsWith("PAIR_PLAY_NO|", StringComparison.Ordinal), "stale options refused");
        cable.Drain();
        True(!cable.Host.PlayPending && !cable.Launched && !cable.Client.Playing, "refusal leaves both in lobby");

        cable.ClientOptions = cable.HostOptions.Value with { ContinueLevel = CoopDifficulty.Normal };
        cable.Host.Play(true);
        cable.Step();
        True(cable.Wire.Peek().Line.StartsWith("PAIR_PLAY_NO|", StringComparison.Ordinal), "HEAD difficulty mismatch refused");
        cable.Drain();
        True(!cable.Launched, "HEAD mismatch cannot launch");

        cable.ClientOptions = cable.HostOptions;
        cable.Host.Play(true);
        cable.Step();
        var ack = cable.Wire.Dequeue();
        fields = ack.Line.Split('|');
        True(ack.ToHost && fields[0] == "PAIR_PLAY_ACK", "accepted PLAY gets a receipt");
        Equal(7, fields.Length, "PLAY_ACK field count");
        Equal("17", fields[6], "PLAY_ACK echoes the accepted revision");
        fields[6] = "16";
        cable.Host.Receive(string.Join('|', fields));
        True(!cable.Launched && !cable.Host.Playing && !cable.Host.PlayPending, "stale receipt cannot launch host");
        True(cable.Wire.Peek().Line.StartsWith("PAIR_EXIT|", StringComparison.Ordinal), "stale receipt releases client");
    }

    private static void Fork(TestContext ctx, bool uneven)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,1); using (var shared = new Cable(f,A,B)) shared.Synced();
        var a = Seed(f,A,B,4); if (uneven) Seed(f,B,A,8);
        var b = Seed(f,B,A,6);
        using var both = new Cable(f,A,B); both.Drain();
        Equal(PairCopy.Fork,both.Client.View.Status,"both heads visible");
        Equal(b.Hash,both.Host.View.OtherHash,"actual partner summary");
        both.Host.Vote(a.Hash); both.Client.Vote(b.Hash); both.Drain();
        Equal(a.Hash,both.Left.Revision,"different choices do not publish");
        both.Host.Vote(b.Hash); both.Synced();
        var m = both.Left.Store.Head!;
        Equal(Math.Max(a.Manifest.Generation,b.Manifest.Generation)+1,m.Manifest.Generation,"max+1");
        True(new[]{m.Manifest.Parent,m.Manifest.MergeParent}.ToHashSet().SetEquals([a.Hash,b.Hash]),"both parent links");
        foreach (var s in new[]{both.Left.Store,both.Right.Store})
        {
            True(s.Read(a.Hash).Files[PairStore.World][0]==4 && s.Read(b.Hash).Files[PairStore.World][0]==6,"both branches retained");
            True(s.Head!.Files[PairStore.World][0]==6 && s.Compare(a.Hash)==PairChoice.Local && s.Compare(b.Hash)==PairChoice.Local,
                "selected world and proven ancestry on both PCs");
        }
    }
    public static void TestPairWireForkEqual(TestContext ctx) => Fork(ctx,false);
    public static void TestPairWireForkDifferent(TestContext ctx) => Fork(ctx,true);

    public static void TestPairWireResumeAndSwitch(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var saved = Seed(f,A,B,5);
        string stale;
        using (var old = new Cable(f,A,B))
        {
            while (!old.Wire.Peek().Line.Contains("|save|12288|") || !old.Wire.Peek().Line.StartsWith("PAIR_CHUNK|")) old.Step();
            stale = old.Wire.Peek().Line;
            True(old.Right.Revision == null && old.Client.ReceivedBytes >= PairWire.Chunk,"partial never published");
        }
        using (var ac = new Cable(f,A,C))
        {
            ac.Synced(); ac.Host.Receive(stale); ac.Synced();
            True(ac.Left.Revision==null && ac.Host.ReceivedBytes==0,"AB packet ignored after AC selection");
        }
        using var resume = new Cable(f,A,B); resume.Synced();
        Equal(PairWire.Chunk,resume.Client.ResumeOffset,"durable cursor on new connection");
        Equal(saved.Hash,resume.Right.Revision,"resumed bytes");
        True(!resume.Trace.Any(l=>l.StartsWith("PAIR_CHUNK|") && l.Contains("|save|0|")),"first chunk was not retransmitted");
    }

    public static void TestPairWireDamageAndLimits(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using var cable = new Cable(f,A,B);
        while (!cable.Wire.Peek().Line.StartsWith("PAIR_CHUNK|")) cable.Step();
        var record = cable.Wire.Dequeue().Line.Split('|');
        Reject<InvalidDataException>(()=>cable.Client.Receive(new string('X',PairWire.MaxLine+1)));
        record[6] = new string('0',64);
        Reject<InvalidDataException>(()=>cable.Client.Receive(string.Join('|',record)));
        record[0]="PAIR_BEGIN"; record[5]=(PairStore.HeaderLimit+1).ToString(); record[6]="0";
        Reject<InvalidDataException>(()=>cable.Client.Receive(string.Join('|',record[..7])));
        True(cable.Right.Revision==null && !cable.Trace.Any(l=>l.StartsWith("PAIR_ACK|") && !l.EndsWith("|-")),
            "damaged and oversized transfers leave HEAD and ACK untouched");
    }

    public static void TestPairWirePublishFailureBeforeAck(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using (var cable = new Cable(f,A,B))
        {
            while (cable.Right == null) cable.Step();
            cable.Right.Store.Checkpoint = point => { if (point=="before-head") throw new IOException("injected full disk"); };
            Reject<IOException>(()=>cable.Drain());
            True(cable.Right.Revision==null && cable.Client.View.Status!=PairCopy.Ready,"not ready before durable publish");
        }
        using var retry = new Cable(f,A,B); retry.Synced();
    }

    public static void TestSharedPairFreshCutAndColdContinue(TestContext ctx)
    {
        foreach (int balance in new[]{70,0})
        {
            using var f=new Fixture(ctx);
            var first=Hero(A,1,7);
            var second=Hero(B,2,23);
            first=first with { Fields=first.Fields! with { Money=7 } };
            second=second with { Fields=second.Fields! with { Money=211 } };
            var summary=Summary with { CoopMode=1, CoopDifficulty=2 };
            string draft;
            using (var link=new Cable(f,A,B))
            {
                link.Synced();
                link.Host.CanStartLoot=link.Client.CanStartLoot=_=>true;
                link.HostOptions=link.ClientOptions=new(17,1,CoopDifficulty.Normal,0,CoopDifficulty.Normal);
                link.Host.Play(false); link.Drain();
                True(link.Launched && link.Left.LootRevision==17,"mode New accepted");
                var id=Guid.NewGuid();
                var hash=link.Right.FreezeHero(id,summary.Seed,summary.Run,second);
                link.Left.Save(World,summary,first,loot:new(1,17,balance),proof:new(id,hash));
                second.Fields!.Inventory.Hxbit[0]=42; // freeze must own its bytes
                draft=link.Left.Confirmation()!.Draft;
                link.Host.Refresh();link.Drain();
                True(link.Left.HasPending && link.Left.Revision==null,"cannot commit without a transfer window");
            }
            // Lost the link after ASK reached the worker. Fresh challenge,
            // same addressed record, never the fixture's live fallback (28 cells).
            using (var recover=new Cable(f,A,B))
            {
                recover.Synced();
                var published=recover.Left.Store.Head!;
                Equal(draft,published.Manifest.ConfirmedDraft,"original WAITING digest");
                Equal("{\"mode\":1,\"rev\":17,\"bank\":"+balance+"}",System.Text.Encoding.UTF8.GetString(
                    published.Files[PairStore.SharedLoot]),"three explicit fields");
                Equal(23,HeroRecord.Read(published.Files[B.HeroFile],B).Fields!.Cells,"captured peer");
            }
            using var cold=new Cable(f,A,B);
            cold.Synced();
            cold.Host.CanStartLoot=cold.Client.CanStartLoot=_=>true;
            cold.HostOptions=new(912,0,CoopDifficulty.Hard,1,CoopDifficulty.Normal);
            cold.ClientOptions=cold.HostOptions.Value with { Revision=17 };
            cold.Host.Play(true);cold.Drain();
            True(!cold.Launched && !cold.Client.Playing,"saved revision is not lobby consent");
            cold.ClientOptions=cold.HostOptions;
            cold.Host.Play(true); cold.Drain();
            True(cold.Launched && cold.Left.AwaitingLootHero && cold.Right.AwaitingLootHero,"saved mode agreed");
            foreach(var seat in new[]{cold.Left,cold.Right})
            {
                seat.BeginContinue();
                int wallet=-1;
                seat.RestoreLocal(summary.Seed,summary.Run,(id,r)=>{
                    wallet=r.Fields!.Money;
                    Equal(id==A?7:211,wallet,"personal money before overlay");
                    Equal(id==A?7:23,r.Fields.Cells,"personal cells");
                    Equal(id==A?1:2,(int)r.Fields.Inventory.Hxbit[0],"own inventory");
                },value=>{
                    True(wallet>=0 && seat.NeedsRestore,"projection after hero, before disarm");
                    wallet=value;
                });
                Equal(balance,wallet,"applied bank");
                True(!seat.AwaitingLootHero && !seat.NeedsRestore && seat.LootRevision==17,"fresh WALLET can now start");
            }
        }
    }

    public static void TestSharedPairHistoryRefusedBeforePlay(TestContext ctx)
    {
        foreach(var (mode,json) in new (int,string?)[] {
            (1,null), (0,"{\"mode\":1,\"rev\":1,\"bank\":9}"),
            (1,"{\"mode\":1,\"rev\":0,\"bank\":9}"), (1,"{\"mode\":1,\"rev\":1,\"bank\":100000000}"),
            (1,"{\"mode\":1,\"rev\":1,\"bank\":7,\"bank\":9}") })
        {
            using var f=new Fixture(ctx);
            var files=FormatFiles();
            if(json!=null) files[PairStore.SharedLoot]=System.Text.Encoding.UTF8.GetBytes(json);
            string hash;
            using(var store=f.Store(A.Value[4..],A,B))
                hash=store.Commit(Coop,true,Summary with { CoopMode=mode,CoopDifficulty=2 },files).Hash;
            using var link=new Cable(f,A,B);
            link.Synced();
            link.HostOptions=link.ClientOptions=new(88,0,CoopDifficulty.Normal,mode,CoopDifficulty.Normal);
            link.Host.CanStartLoot=link.Client.CanStartLoot=_=>true;
            link.Host.Play(true);
            True(link.Wire.Count==0 && !link.Host.PlayPending,"host refused before PLAY");
            foreach(var session in new[]{link.Left,link.Right})
            {
                Equal(hash,session.Revision,"history preserved");
                True(!session.CanContinue(out _),"old QA generation cannot resume");
                Reject<InvalidOperationException>(session.BeginContinue);
            }
            link.Host.Play(false);
            var fields=link.Wire.Dequeue().Line.Split('|');
            fields[4]=Coop; fields[5]="1";fields[6]=mode==1?"88.loot5":"88";
            link.Client.Receive(string.Join('|',fields));
            True(link.Wire.Dequeue().Line.StartsWith("PAIR_PLAY_NO|") && !link.Client.Playing,"client refuses injected Continue");
            True(fields[0]=="PAIR_PLAY","New remains available");
        }
    }

    public static void TestPairWireHeroAndCombat(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using var link = new Cable(f,A,B); link.Synced();
        link.Host.Play(true); link.Drain();
        long bytes = link.Host.SentBytes + link.Client.SentBytes;
        link.Left.Save([91], Summary,Hero(A,1,7));
        link.Host.Refresh(); link.Drain();
        True(link.Left.HasPending,"save waits for fresh partner record");
        link.Host.Boundary(true,"door-17"); link.Client.Boundary(true,"door-16"); link.Drain();
        Equal(bytes,link.Host.SentBytes+link.Client.SentBytes,"zero save and hero bytes in combat or at different doors");
        link.Client.Boundary(true,"door-17"); link.Synced();
        Equal(28,HeroRecord.Read(link.Left.Store.Head!.Files[B.HeroFile],B).Fields!.Cells,"same-save partner pocket");
        True(link.Right.Store.Head!.Files[PairStore.World][0]==91,"corresponding world transferred");
    }

    public static void TestPairWireWaitingDraftAfterRoleSwap(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,1);
        string previousChallenge;
        using (var ab = new Cable(f,A,B))
        {
            ab.Synced(); ab.Host.Play(true); ab.Drain();
            ab.Left.Save([46],Summary,Hero(A,1,7)); ab.Host.Refresh(); ab.Drain();
            previousChallenge=ab.Left.Confirmation()!.Challenge.ToString("N");
            True(ab.Left.HasPending,"quit before content delivery keeps draft");
        }
        using var ba=new Cable(f,B,A); ba.Synced();
        var ask=ba.Trace.Last(line=>line.StartsWith("PAIR_ASK|")).Split('|');
        var fresh=PairFiles.Decode<PairConfirmation>(Convert.FromBase64String(ask[4]));
        True(fresh.Challenge.ToString("N")!=previousChallenge,"reopened WAITING requires new challenge");
        var save=ba.Left.Store.Head!;
        Equal(fresh.Draft,save.Manifest.ConfirmedDraft,"acknowledged exact draft");
        Equal(7,HeroRecord.Read(save.Files[A.HeroFile],A).Fields!.Cells,"former host personal record");
        Equal(28,HeroRecord.Read(save.Files[B.HeroFile],B).Fields!.Cells,"partner attested original capture");
    }

    public static void TestPairWireRestartCheckpoint(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,1);
        using var cable = new Cable(f,A,B); cable.Synced();
        cable.Host.Play(true); cable.Drain();
        cable.Left.Save([52],Summary,Hero(A,1,7));
        cable.Host.Refresh(); cable.Drain();
        int releases=0;
        cable.Host.PauseRestart = name => cable.Host.Boundary(true,name);
        cable.Client.PauseRestart = name => cable.Client.Boundary(true,name);
        cable.Host.ReleaseRestart = cable.Client.ReleaseRestart = () => releases++;
        cable.Host.HoldRestart(); cable.Drain();
        Equal(2,releases,"both release the frozen world");
        Equal(cable.Left.Revision,cable.Right.Revision,"same durable checkpoint before native restart");
        True(!cable.Left.HasPending && cable.Left.Store.Head!.Files[PairStore.World][0]==52,"outgoing checkpoint");
        cable.Left.BeginNewGame(); cable.Right.BeginNewGame();
        True(cable.Left.ProfileLaunch && cable.Right.ProfileLaunch,"both profile launches armed");
    }

    public static void TestPairWorkerDuringTransfer(TestContext ctx) => ObserveTransfer(ctx);
    public static void TestPairWorkerLateObserver(TestContext ctx) => ObserveTransfer(ctx, lateObserver:true);
    public static void TestPairWorkerSlowTransfer(TestContext ctx) => ObserveTransfer(ctx, holdChunk:true);

    private static void ObserveTransfer(TestContext ctx, bool lateObserver=false, bool holdChunk=false)
    {
        using var f = new Fixture(ctx);
        var expected = Seed(f,A,B,6,2*1024*1024);
        using var start = new ManualResetEventSlim();
        using var done = new CountdownEvent(2);
        using var releaseChunk = new ManualResetEventSlim(!holdChunk);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        PairWorker[] workers = new PairWorker[2];
        for (int i=0;i<2;i++)
        {
            int side = i;
            workers[i] = new PairWorker(() => {
                if (!start.Wait(10000)) throw new TimeoutException("worker pair was not started");
                var id = side==0 ? A : B;
                var pc = Path.Combine(f.Path,id.Value[4..]);
                bool signalled=false;
                return new PairExchange(side==0,new(side==0,LanIdentity.Open(Path.Combine(pc,"id"),id.Value[4..]),pc),
                    players => new(new(pc,players,GamePin),side==0),
                    line => {
                        if(holdChunk && line.StartsWith("PAIR_CHUNK|",StringComparison.Ordinal)) releaseChunk.Wait();
                        if (!workers[1-side].Post(x=>x.Receive(line))) throw new IOException("worker stopped");
                    },
                    v => { if(!signalled && v.Status==PairCopy.Ready) { Equal(expected.Hash,v.LocalHash,"real worker head"); signalled=true; done.Signal(); } },
                    (_,_)=>{},(_,_)=>{});
            },errors.Enqueue);
        }
        try
        {
            start.Set();
            var samples=new List<double>();
            var watch=Stopwatch.StartNew();
            void AwaitDurability()
            {
                while (!done.IsSet && errors.IsEmpty && watch.Elapsed < TimeSpan.FromSeconds(90)) done.Wait(25);
                if(errors.TryDequeue(out var error)) throw error;
                True(done.IsSet,$"durability deadline after {watch.ElapsedMilliseconds} ms; host={workers[0].Current?.View.Status} client={workers[1].Current?.View.Status} samples={samples.Count}");
            }
            if(lateObserver) AwaitDurability();
            int observationMs=holdChunk ? 100 : 20000;
            while (!done.IsSet && watch.ElapsedMilliseconds<observationMs && errors.IsEmpty)
            {
                long t=Stopwatch.GetTimestamp();
                var host=workers[0].Current?.View;
                var client=workers[1].Current?.View;
                double elapsed=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                if(host!=null && client!=null) samples.Add(elapsed);
                Thread.Sleep(1);
            }
            bool finishedInWindow=done.IsSet;
            releaseChunk.Set();
            AwaitDurability(); // Both Ready callbacks independently checked the expected durable hash.
            if(holdChunk) True(!finishedInWindow,"blocked content completed before release");
            if(lateObserver) Equal(0,samples.Count,"observer joined after completion");
            string observation=samples.Count==0 ? "no-active-sample" : "sampled";
            Console.WriteLine($"PAIR durable hashes=2 observation={observation} completedInWindow={finishedInWindow} elapsed_ms={watch.ElapsedMilliseconds} frame_samples={samples.Count}");
            if(samples.Count==0) return;
            samples.Sort();
            double P(double p)=>samples[(int)((samples.Count-1)*p)];
            long payload=workers.Sum(w=>w.Current!.SentBytes);
            Console.WriteLine(FormattableString.Invariant($"PAIR active worker payload_bytes={payload} elapsed_ms={watch.Elapsed.TotalMilliseconds:F3} frame_samples={samples.Count} poll2_p50_ms={P(.50):F6} p95_ms={P(.95):F6} p99_ms={P(.99):F6} max_ms={samples[^1]:F6} peak_queue={workers.Max(w=>w.PeakDepth)}"));
        }
        finally {releaseChunk.Set(); foreach(var worker in workers) worker.Stop();Task.WaitAll(workers.Select(w=>w.Finished).ToArray());}
    }

    public static void TestPairWorkerFrameDispatchCost(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        using var slow = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var worker = new PairWorker(() => new PairExchange(true,new PairProof(true,LanIdentity.Open(f.Path,A.Value[4..]),f.Path),
            _=>throw new TestFailure("unexpected bind"), _=>{}, _=>{}, (_,_)=>{}, (_,_)=>{}), ex=>throw new TestFailure(ex.Message));
        try
        {
            True(worker.Post(_=>{started.Set(); slow.Wait();}),"worker accepted delayed I/O");
            True(started.Wait(10000),"worker started off-thread");
            int accepted=0; var samples = new double[4096];
            for(int i=0;i<samples.Length;i++)
            {
                long t=Stopwatch.GetTimestamp();
                if(worker.Post(_=>{})) accepted++;
                samples[i]=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            }
            Equal(PairWorker.Capacity,accepted,"queue bounded while disk is stalled");
            Array.Sort(samples);
            Console.WriteLine(FormattableString.Invariant($"PAIR frame enqueue samples={samples.Length} capacity={accepted} p50_ms={samples[2048]:F6} p95_ms={samples[3891]:F6} p99_ms={samples[4055]:F6} max_ms={samples[^1]:F6}"));
        }
        finally {slow.Set();worker.Stop();worker.Finished.GetAwaiter().GetResult();}
    }
}
