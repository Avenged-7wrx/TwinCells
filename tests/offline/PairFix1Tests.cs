using System.Diagnostics;
using System.Text.Json;
using TwinCells.Pairs;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

// PAIR part 2 fix 1 regressions. Two independent stores and leases, the production codecs, and only lines produced by
// the production encoder cross the queue. Boundaries are driven exactly as NetNode.PairBoundary drives them.
public static partial class PairTests
{
    private sealed class Duo : IDisposable
    {
        internal readonly Queue<(bool ToHost,string Line)> Wire = new();
        internal readonly List<string> Trace = new();
        internal readonly PairExchange Host, Client;
        internal PairSession Left = null!, Right = null!;
        internal int Launches, Exits, HostNotes, ClientNotes;
        internal Duo(Fixture f, PlayerId host, PlayerId client, bool capture = true)
        {
            PairExchange End(bool left, PlayerId id)
            {
                var pc = Path.Combine(f.Path, id.Value[4..]);
                var proof = new PairProof(left, LanIdentity.Open(Path.Combine(pc,"identity"), id.Value[4..]), Path.Combine(pc,"pins"));
                var end = new PairExchange(left, proof, p => {
                    var session = new PairSession(new(pc,p,GamePin),left);
                    if (left) Left = session; else Right = session;
                    return session;
                }, line => { Wire.Enqueue((!left,line)); Trace.Add(line); },
                _ => { if (left) HostNotes++; else ClientNotes++; },
                // PairNativeIO.CaptureConfirmation returns null at the title for a run save.
                (_, reply) => reply(capture ? Hero(id,(byte)(left ? 7 : 8), left ? 27 : 28) : null),
                (_,_) => Launches++);
                end.LaunchOptions = () => new TwinCells.Difficulty.DifficultyOptions(1, 0,
                    TwinCells.Difficulty.CoopDifficulty.Normal, 0, TwinCells.Difficulty.CoopDifficulty.Easy);
                end.ExitRequested = () => Exits++;
                return end;
            }
            Host = End(true,host); Client = End(false,client);
            Host.Start(); Client.Start();
        }
        internal long Payload => Host.SentBytes + Client.SentBytes;
        internal void Step() { var next = Wire.Dequeue(); (next.ToHost ? Host : Client).Receive(next.Line); }
        internal void Steps(int count) { for (int i = 0; i < count && Wire.Count > 0; i++) Step(); }
        internal void Drain()
        {
            for (int n = 0; Wire.Count > 0; n++)
            {
                if (n > 20000) throw new TestFailure("Pair protocol did not quiesce at "+Wire.Peek().Line[..12]);
                Step();
            }
        }
        internal void Until(Func<(bool ToHost,string Line),bool> stop)
        {
            for (int n = 0; Wire.Count == 0 || !stop(Wire.Peek()); n++)
            {
                if (Wire.Count == 0 || n > 20000) throw new TestFailure("expected pair record never arrived");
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
        internal void Open(string name) { Host.Boundary(true,name); Client.Boundary(true,name); }
        // NetNode.PairBoundary(null): the link boundary is cleared, the exchange closes at once, then the posted Boundary.
        internal static void Close(PairExchange x) { x.CloseBoundary(); x.Boundary(false,"-"); }
        internal void Close() { Close(Host); Close(Client); }
        public void Dispose() { Host.Dispose(); Client.Dispose(); }
    }

    private static byte[] Filled(byte value, int size = 100187) => Enumerable.Repeat(value,size).ToArray();

    // B1 (review C1, C4, C8): the host's next question reaches a client that is still pulling an earlier generation.
    public static void TestPairWireLaggingClientAnswersNextAsk(TestContext ctx)
    {
        foreach (var mode in new[]{"publish","midsave","inwindow"})
        {
            using var f = new Fixture(ctx);
            Seed(f,A,B,3);
            using var link = new Duo(f,A,B); link.Synced();
            link.Host.Play(true); link.Drain();
            link.Left.Save(Filled(91),Summary,Hero(A,1,7)); link.Host.Refresh(); link.Drain();
            var before = link.Left.Revision;
            link.Open("door-1");
            link.Until(_ => link.Left.Revision != before);
            if (mode != "publish") link.Until(l => l.Line.StartsWith("PAIR_CHUNK|") && l.Line.Contains("|save|36864|"));
            if (mode != "inwindow") { link.Close(); link.Drain(); }
            long hostGen = link.Left.Store.Head!.Manifest.Generation, clientGen = link.Right.Store.Head!.Manifest.Generation;
            True(clientGen < hostGen, mode+": client lags the published generation");
            link.Left.Save(Filled(92),Summary,Hero(A,1,8)); link.Host.Refresh();
            link.Drain();
            True(link.Host.View.Status != PairCopy.Error && link.Client.View.Status != PairCopy.Error, mode+": the lagging client kept its exchange");
            True(link.Host.WorldAdmitted && link.Client.WorldAdmitted, mode+": the co-op world stays admitted on both PCs");
            if (mode != "inwindow") { link.Open("door-2"); link.Drain(); }
            Equal(link.Left.Revision,link.Right.Revision,mode+": the client caught up in the next window");
            var head = link.Left.Store.Head!;
            True(!link.Left.HasPending && head.Files[PairStore.World][0]==92 &&
                HeroRecord.Read(head.Files[B.HeroFile],B).Fields!.Cells==28, mode+": the next save holds the client's own answer");
            ctx.Note($"{mode}: lag {hostGen - clientGen} -> generation {head.Manifest.Generation}");
        }
    }

    // B2 (review C2): a waiting save the partner cannot attest (nothing captured, nothing live at the title).
    public static void TestPairWireUnattestedDraftKeptAside(TestContext ctx)
    {
        foreach (var ownerHosts in new[]{true,false})
        {
            using var f = new Fixture(ctx);
            var seeded = Seed(f,A,B,3);
            using (var ab = new Duo(f,A,B)) { ab.Synced(); ab.Host.Play(true); ab.Drain(); }   // partner lost mid-run
            using (var s = new PairSession(f.Store(A.Value[4..],A,B),true))
            {
                s.Reconcile(s.Revision); s.SetWorld(Coop); s.PeerDisconnected();
                s.Save([77],Summary,Hero(A,1,9)); s.Flush();
                True(s.HasPending,"draft saved while the partner was absent");
            }
            using var lobby = ownerHosts ? new Duo(f,A,B,capture:false) : new Duo(f,B,A,capture:false);
            lobby.Drain(); lobby.Host.Refresh(); lobby.Client.Refresh(); lobby.Drain();
            var owner = ownerHosts ? lobby.Host : lobby.Client;
            var partner = ownerHosts ? lobby.Client : lobby.Host;
            var mine = ownerHosts ? lobby.Left : lobby.Right;
            string roles = ownerHosts ? "A hosts B" : "B hosts A";
            True(Unattested(owner.View) && owner.View.Pending, roles+": the owner learns that its partner cannot attest the save");
            True(Unattested(partner.View) && PeerPending(partner.View), roles+": the partner sees why the pair waits");
            lobby.Host.Play(true); lobby.Drain();
            Equal(0,lobby.Launches,roles+": no launch while the save waits");
            KeepAside(owner); lobby.Drain();
            Equal(PairCopy.Ready,lobby.Host.View.Status,roles+": host ready after keeping the save aside");
            Equal(PairCopy.Ready,lobby.Client.View.Status,roles+": client ready after keeping the save aside");
            Equal(seeded.Hash,mine.Revision,roles+": last confirmed HEAD unchanged");
            True(!mine.HasPending && mine.CanContinue(out _),roles+": Continue available");
            var kept = KeptAside(mine.Store);
            True(kept.Count==1 && kept[0].Generation==2 && kept[0].Parent==seeded.Hash,roles+": the kept save is listed");
            var bytes = Directory.GetFiles(Path.Combine(mine.Store.Root,"aside"),PairStore.World,SearchOption.AllDirectories);
            True(bytes.Length==1 && File.ReadAllBytes(bytes[0]).SequenceEqual(new byte[]{77}),roles+": the kept save's bytes are intact");
            lobby.Host.Play(true); lobby.Drain();
            Equal(1,lobby.Launches,roles+": Continue launches from the last shared save");
        }
    }

    private static string[] Chain(Fixture f, int count, params PairStore[] stores)
    {
        var key = new PairIdentity(A,B).Key;
        byte[] heroA = Hero(A,1,11).Encode(), heroB = Hero(B,2,22).Encode();
        var hashes = new string[count + 1];
        string? parent = null;
        var headers = stores.Select(s => Directory.CreateDirectory(Path.Combine(s.Root,"headers")).FullName).ToArray();
        for (int g = 1; g <= count; g++)
        {
            var files = new Dictionary<string,byte[]> { [PairStore.World] = BitConverter.GetBytes(g), [A.HeroFile] = heroA, [B.HeroFile] = heroB };
            var entries = files.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => new PairFile(k.Key,k.Value.Length,PairFiles.Hash(k.Value))).ToArray();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new PairManifest(1,2,GamePin,key,Coop,g,parent,true,Summary,entries));
            var hash = hashes[g] = PairFiles.Hash(bytes);
            // Older generations are header-only (all the history walk reads); the last one is a published object.
            if (g < count) foreach (var dir in headers) File.WriteAllBytes(Path.Combine(dir,hash),bytes);
            else foreach (var s in stores) { s.Import(hash,bytes,files); Equal(PairChoice.Incoming,s.Reconcile(hash),"shared tip published"); }
            parent = hash;
        }
        return hashes;
    }

    // B3 (review C3, C6, minor M8): more than HistoryLimit shared generations; one new generation syncs in a bounded walk.
    public static void TestPairWireLongSharedHistory(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        int shared = PairStore.HistoryLimit + 4;
        var watch = Stopwatch.StartNew();
        string[] chain;
        PairStore a = f.Store(A.Value[4..],A,B), b = f.Store(B.Value[4..],B,A);
        try { chain = Chain(f,shared,a,b); }
        finally { a.Dispose(); b.Dispose(); }
        long built = watch.ElapsedMilliseconds;
        using (var s = f.Store(A.Value[4..],A,B)) Commit(s,250);
        watch.Restart();
        using (var link = new Duo(f,A,B))
        {
            link.Synced();
            int headerWants = link.Trace.Count(l => l.StartsWith("PAIR_WANT|") && l.Contains("|header|"));
            Equal((long)shared+1,link.Right.Store.Head!.Manifest.Generation,"client published the new generation");
            True(headerWants <= 2,"only the new header crossed the wire ("+headerWants+" requests)");
            ctx.Note($"generations={shared}+1 build_ms={built} sync_ms={watch.ElapsedMilliseconds} header_requests={headerWants}");
        }
        // A gap beyond the bound is unproven, never fatal: the stores report a fork and keep both copies.
        using var store = f.Store(A.Value[4..],A,B);
        Equal(PairChoice.Conflict,store.Compare(chain[1]),"an ancestor beyond the history bound is a fork, not an exchange failure");
    }

    // B4 (review C5): a pull interrupted by a closed window resumes when the receiver is the second PC to reopen.
    public static void TestPairWireReceiverReopensSecond(TestContext ctx)
    {
        foreach (var reopen in new[]{"door","restart","title"})
        {
            using var f = new Fixture(ctx);
            Seed(f,A,B,3);
            using var link = new Duo(f,A,B); link.Synced();
            link.Host.Play(true); link.Drain();
            link.Left.Save(Filled(91,100_000),Summary,Hero(A,1,7)); link.Host.Refresh(); link.Drain();
            link.Open("door-1");
            link.Until(l => l.Line.StartsWith("PAIR_CHUNK|") && l.Line.Contains("|save|24576|"));
            link.Close(); link.Drain();
            Equal(PairCopy.Receiving,link.Client.View.Status,reopen+": the pull stopped with a durable partial");
            int mark = link.Trace.Count, releases = 0;
            if (reopen == "door")
            {
                link.Host.Boundary(true,"door-2"); link.Drain();       // the sender opens first
                link.Client.Boundary(true,"door-2"); link.Drain();     // the receiver second
            }
            else if (reopen == "restart")
            {
                string? clientWindow = null;
                link.Host.PauseRestart = name => link.Host.Boundary(true,name);   // host main thread pauses at once
                link.Client.PauseRestart = name => clientWindow = name;           // client main thread later
                link.Host.ReleaseRestart = link.Client.ReleaseRestart = () => releases++;
                link.Host.HoldRestart(); link.Drain();
                link.Client.Boundary(true,clientWindow!); link.Drain();
                Equal(2,releases,"restart: both release the frozen world");
            }
            else
            {
                link.Host.AtTitle(); link.Drain();                     // save and quit: the host reaches the title first
                Equal(1,link.Exits,"title: the lagging receiver is asked to leave the run");
                link.Client.AtTitle(); link.Drain();                   // ExitRequested -> PairReturnToTitle -> title -> PairAtTitle
            }
            True(link.Trace.Skip(mark).Any(l => l.StartsWith("PAIR_WANT|") && l.Contains("|save|")),reopen+": the receiver resumed its pull");
            Equal(link.Left.Revision,link.Right.Revision,reopen+": copies equal after the window");
            True(!link.Trace.Skip(mark).Any(l => l.StartsWith("PAIR_CHUNK|") && l.Contains("|save|0|")),reopen+": resumed from the durable offset");
        }
    }

    // B5 (review C7): the door window follows the native order and closes at the hero's first update in the next level.
    public static void TestPairDoorWindowNativeOrders(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using var link = new Duo(f,A,B); link.Synced();
        link.Host.Play(true); link.Drain();
        var hostDoor = new PairDoorWindow(); var clientDoor = new PairDoorWindow();
        var levels = Enumerable.Range(0,4).Select(_ => new object()).ToArray();
        void Opened(PairExchange x, string? name) { if (name != null) x.Boundary(true,name); }
        void Closed(PairExchange x, string? name) { if (name != null) Duo.Close(x); }
        void Combat(int level)
        {
            long bytes = link.Payload;
            link.Left.Save(Filled((byte)(90+level)),Summary,Hero(A,1,level+1)); link.Host.Refresh(); link.Drain();
            Equal(bytes,link.Payload,"zero save or personal-record bytes during combat in level "+level);
        }
        Combat(0);
        // Door 1: the departing level is disposed under the hero, then the hero updates in the next level.
        hostDoor.Commit(1,levels[0]); clientDoor.Commit(1,levels[0]);
        True(hostDoor.Update(levels[0]) == null && clientDoor.Update(levels[0]) == null,"transition frames in the departing level");
        Opened(link.Host,hostDoor.Disposed(levels[0],levels[0])); Opened(link.Client,clientDoor.Disposed(levels[0],levels[0]));
        link.Drain();
        True(link.Left.Revision == link.Right.Revision && !link.Left.HasPending,"door 1 confirmed and delivered the level 0 save");
        Closed(link.Host,hostDoor.Update(levels[1])); Closed(link.Client,clientDoor.Update(levels[1])); link.Drain();
        Combat(1);
        // Door 2: the departing level is disposed only after the hero moved on. No window opens.
        hostDoor.Commit(2,levels[1]); clientDoor.Commit(2,levels[1]);
        True(hostDoor.Update(levels[2]) == null && clientDoor.Update(levels[2]) == null,"no window before the dispose");
        True(hostDoor.Disposed(levels[1],levels[2]) == null && clientDoor.Disposed(levels[1],levels[2]) == null,"a late dispose opens nothing");
        Combat(2);
        // Door 3 in the first order again, then save and quit.
        hostDoor.Commit(3,levels[2]); clientDoor.Commit(3,levels[2]);
        Opened(link.Host,hostDoor.Disposed(levels[2],levels[2])); Opened(link.Client,clientDoor.Disposed(levels[2],levels[2]));
        link.Drain();
        Closed(link.Host,hostDoor.Update(levels[3])); Closed(link.Client,clientDoor.Update(levels[3])); link.Drain();
        Combat(3);
        link.Host.AtTitle(); link.Client.AtTitle(); link.Synced();
        True(!link.Left.HasPending && link.Left.Store.Head!.Files[PairStore.World][0]==93,"save and quit confirmed the last save");
    }

    // AB run with several doors and a slow client: each window moves only a few records (about one chunk).
    public static void TestPairWireSlowClientRunNeverFails(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using var link = new Duo(f,A,B); link.Synced();
        link.Host.Play(true); link.Drain();
        var hostDoor = new PairDoorWindow(); var clientDoor = new PairDoorWindow();
        var levels = Enumerable.Range(0,9).Select(_ => new object()).ToArray();
        int[] window = {6, 14, 9, 24, 12, 40, 7, 18};   // records each slow window carries before the next level starts
        int windows = 0; long lag = 0;
        for (int level = 0; level < 8; level++)
        {
            long bytes = link.Payload;
            link.Left.Save(Filled((byte)(100+level)),Summary,Hero(A,1,level+1)); link.Host.Refresh(); link.Drain();
            Equal(bytes,link.Payload,"no payload during combat in level "+level);
            hostDoor.Commit(level+1,levels[level]); clientDoor.Commit(level+1,levels[level]);
            bool disposeFirst = level % 3 != 2;   // every third door follows the late-dispose order and opens nothing
            if (disposeFirst)
            {
                link.Host.Boundary(true,hostDoor.Disposed(levels[level],levels[level])!);
                link.Client.Boundary(true,clientDoor.Disposed(levels[level],levels[level])!);
                link.Steps(window[level]);
                windows++;
            }
            if (hostDoor.Update(levels[level+1]) != null) Duo.Close(link.Host);
            if (clientDoor.Update(levels[level+1]) != null) Duo.Close(link.Client);
            if (!disposeFirst) True(hostDoor.Disposed(levels[level],levels[level+1]) == null,"late dispose opens nothing");
            link.Drain();
            lag = Math.Max(lag,link.Left.Store.Head!.Manifest.Generation - link.Right.Store.Head!.Manifest.Generation);
            True(link.Host.View.Status != PairCopy.Error && link.Client.View.Status != PairCopy.Error,"door "+(level+1)+" kept the exchange");
            True(link.Host.WorldAdmitted && link.Client.WorldAdmitted,"door "+(level+1)+" kept the co-op world admitted");
        }
        long inRun = link.Left.Store.Head!.Manifest.Generation;
        link.Left.Save(Filled(200),Summary,Hero(A,1,9)); link.Host.Refresh(); link.Drain();
        link.Host.AtTitle(); link.Drain();
        Equal(1,link.Exits,"the client is asked to leave the run at save and quit");
        link.Client.AtTitle(); link.Synced();
        var head = link.Right.Store.Head!;
        True(!link.Left.HasPending && head.Files[PairStore.World][0]==200 &&
            HeroRecord.Read(head.Files[B.HeroFile],B).Fields!.Cells==28,"save and quit converged with both personal records");
        True(inRun > 1 && lag > 0,"in-run windows confirmed saves while the client lagged behind ("+inRun+", lag "+lag+")");
        ctx.Note($"windows={windows} host_generation_in_run={inRun} max_lag={lag} final={head.Manifest.Generation} client_rx={link.Client.ReceivedBytes}");
    }

    // Minor M1/M6: the level-entry autosave lands while a hero-confirmed publication is still committing.
    public static void TestPairSaveDuringConfirmedPublish(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        using var s = new PairSession(f.Store("a",A,B),true);
        s.SetWorld(Coop);
        s.Save([1],Summary,Hero(A,1,7));
        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        s.Store.Checkpoint = point => { if (point == "before-head") { entered.Set(); proceed.Wait(10000); } };
        Confirm(s,Hero(B,2,10));
        True(entered.Wait(10000),"publication is committing on the writer");
        try { s.Save([2],Summary,Hero(A,1,8)); }
        finally { proceed.Set(); }
        s.Flush(); s.Store.Checkpoint = null;
        Equal(1L,s.Store.Head!.Manifest.Generation,"confirmed save published");
        True(s.HasPending,"the newer save stays waiting");
        var next = s.Store.Waiting()!;
        True(next.Manifest.Parent == s.Store.Head.Hash && next.Manifest.Generation == 2 && next.Files[PairStore.World][0] == 2,
            "the newer draft builds on the published generation");
    }

    // Minor M2: a restart barrier that timed out does not break the next restart on the same connection.
    public static void TestPairWireRestartBarrierAfterTimeout(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using var link = new Duo(f,A,B); link.Synced();
        link.Host.Play(true); link.Drain();
        link.Host.PauseRestart = name => link.Host.Boundary(true,name);
        link.Host.HoldRestart(); link.Drain();                                      // the client never opens its window
        Duo.Close(link.Host); link.Drain();                                        // CheckPairRestart: ClearPairRestart
        link.Host.AtTitle(); link.Drain(); link.Client.AtTitle(); link.Synced();   // HandleWorldExit, both at the title
        link.Host.Play(true); link.Drain();
        True(link.Host.Playing && link.Client.Playing,"the same connection plays again");
        int releases = 0;
        link.Client.PauseRestart = name => link.Client.Boundary(true,name);
        link.Host.ReleaseRestart = link.Client.ReleaseRestart = () => releases++;
        link.Host.HoldRestart(); link.Drain();
        Equal(2,releases,"the next restart completes its barrier");
    }

    // Minor M3: a hold that arrives after the client left the run is late, not fatal.
    public static void TestPairWireLateHoldIgnored(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using var link = new Duo(f,A,B); link.Synced();
        link.Host.Play(true); link.Drain();
        link.Client.AtTitle();
        link.Host.HoldRestart(); link.Drain();
        True(link.Client.View.Status != PairCopy.Error,"late hold ignored");
        link.Host.AtTitle(); link.Synced();
    }

    // Minor M5: a stopped save exchange never partitions the running co-op world, and a failed draft write is survived.
    public static void TestPairFailureKeepsRunWorldAdmitted(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using var link = new Duo(f,A,B); link.Synced();
        link.Host.Play(true); link.Drain();
        link.Client.Fail("injected worker failure");
        True(link.Client.WorldAdmitted,"world traffic stays admitted for the running world");
        link.Left.Store.Checkpoint = point => { if (point == "draft-component") throw new IOException("injected antivirus lock"); };
        link.Left.Save([5],Summary,Hero(A,1,7));
        try { link.Host.Refresh(); } finally { link.Left.Store.Checkpoint = null; }
        True(link.Host.View.Status != PairCopy.Error && link.Host.WorldAdmitted,"a failed local draft write keeps the exchange");
    }

    // Minor M7: equal heads reconcile without reading or hashing a component.
    public static void TestPairReconcileSameReadsNothing(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var head = Seed(f,A,B,3);
        using var store = f.Store(A.Value[4..],A,B);
        using var held = new FileStream(Path.Combine(store.Root,"generations",head.Hash,PairStore.World),FileMode.Open,FileAccess.Read,FileShare.None);
        Equal(PairChoice.Same,store.Reconcile(head.Hash),"equal heads read no component");
    }

    // Minor M9: without a running exchange the panel shows the bound HEAD and the waiting save.
    public static void TestPairIdleViewShowsBoundSession(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var seeded = Seed(f,A,B,3);
        using var s = new PairSession(f.Store(A.Value[4..],A,B),true);
        s.Reconcile(s.Revision); s.SetWorld(Coop); s.PeerDisconnected();
        s.Save([7],Summary,Hero(A,1,7)); s.Flush();
        var v = IdleView(s);
        True(v.Local?.Generation == seeded.Manifest.Generation,"bound HEAD summary instead of a new pair");
        True(v.Pending,"waiting notice after the partner dropped");
    }

    // Minor M10: the damaged-draft recovery notice stays for every lobby rebuild.
    public static void TestPairDraftRecoveryNoticeStays(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,8);
        using (var s = new PairSession(f.Store(A.Value[4..],A,B),true))
        { s.Reconcile(s.Revision); s.SetWorld(Coop); s.PeerDisconnected(); s.Save([18],Summary,Hero(A,1,7)); s.Flush(); }
        using (var store = f.Store(A.Value[4..],A,B))
            File.WriteAllBytes(Path.Combine(Directory.GetDirectories(Path.Combine(store.Root,"drafts")).Single(),PairStore.World),[19]);
        using var reopened = new PairSession(f.Store(A.Value[4..],A,B),true);
        True(!reopened.HasPending,"damaged draft quarantined");
        True(RecoveryNotice(reopened.Store) && RecoveryNotice(reopened.Store),"the notice stays for every lobby rebuild");
    }

    // Minor M13: a launch request that crosses a change of the copy is refused, not fatal, and Continue works again.
    public static void TestPairRefusedContinueNamesTheReasonOnPeer(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        Seed(f,A,B,3);
        using var link=new Duo(f,A,B);link.Synced();
        int notices=0;
        link.Client.LoadRefused=()=>notices++;
        link.Host.Play(true);link.Drain();
        var head=link.Left.Revision;
        link.Left.NativeLoadFailed=true;link.Host.AtTitle();link.Drain();
        Equal(1,notices,"peer receives the scoped load refusal");
        Equal(head,link.Left.Revision,"load refusal preserved HEAD");
        Equal(0,link.Exits,"ordinary exit did not replace the load refusal");
    }

    public static void TestPairWirePlayRefusedReturnsToLobby(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using var link = new Duo(f,A,B); link.Synced();
        link.Host.Play(true);
        var play = link.Wire.Dequeue();
        True(play.Line.StartsWith("PAIR_PLAY|") && !play.ToHost,"launch request in flight");
        link.Left.Save([3],Summary,Hero(A,1,7)); link.Host.Refresh(); link.Drain();
        link.Client.Receive(play.Line); link.Drain();
        True(!link.Client.Playing && link.Client.View.Status != PairCopy.Error,"the client refused the stale launch and kept its exchange");
        link.Synced();
        link.Host.Play(true); link.Drain();
        Equal(1,link.Launches,"the next Continue launches");
        // NetNode: LaunchPair could not start after both agreed (a player un-readied), so the host returns to the title.
        link.Host.AtTitle(); link.Drain();
        Equal(1,link.Exits,"the client is asked to leave the launch");
        link.Client.AtTitle(); link.Synced();
        True(!link.Host.Playing && !link.Client.Playing,"both back in the lobby state");
        link.Host.Play(false); link.Drain();
        Equal(2,link.Launches,"New run launches again");
    }

    // Minor M17 (and note N5): leaving pair mode never disposes a session under a retiring worker, and never throws.
    public static void TestPairModeLeaveWaitsForRetiredWorker(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var root = Path.Combine(f.Path,"mode");
        var worker = new TaskCompletionSource();
        PairMode.Request();
        try
        {
            PairMode.Bind(root,new(A,B),true);
            RetireWorker(worker.Task);
            PairMode.Leave();
            True(!PairMode.Enabled && PairMode.Bound == null,"pair mode is off at once");
            Reject<IOException>(() => new PairStore(root,new(A,B),GamePin).Dispose());
            worker.SetResult();
            True(Retiring.Wait(10000),"the retired worker returned");
            using (new PairStore(root,new(A,B),GamePin)) { }
            PairMode.Request();
            var s = PairMode.Bind(root,new(A,B),true);
            s.SetWorld(Coop);
            s.Store.Checkpoint = point => { if (point == "draft-component") throw new IOException("injected"); };
            s.Save([1],Summary,Hero(A,1,7));
            PairMode.Leave();
        }
        finally { worker.TrySetResult(); PairMode.Leave(); Retiring.Wait(10000); }
    }

    // Note N6: the lobby is rebuilt only when the view changes, not once per pulled header.
    public static void TestPairStatusNotifiesOnChangeOnly(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        PairRevision first;
        using (var a = f.Store(A.Value[4..],A,B)) first = Commit(a,1);
        using (var b = f.Store(B.Value[4..],B,A)) { Copy(b,first); b.Reconcile(first.Hash); }
        using (var a = f.Store(A.Value[4..],A,B)) for (int i = 2; i <= 41; i++) Commit(a,(byte)i);
        using var link = new Duo(f,A,B); link.Synced();
        int headers = link.Trace.Count(l => l.StartsWith("PAIR_END|") && l.Contains("|header|"));
        True(headers >= 40,"the client pulled the 40 new headers ("+headers+")");
        True(link.ClientNotes <= 8,$"lobby rebuilt on visible changes only ({link.ClientNotes} for {headers} headers)");
    }

    // Checker finding (B1/B4 at save and quit): PAIR_EXIT is the client's only way out of a pair world. A client that
    // still lags the generation published at the last door is asked to leave too, and converges at the title.
    public static void TestPairWireLaggingClientFollowsExit(TestContext ctx)
    {
        foreach (var lag in new[]{"published","midpull"})
        {
            using var f = new Fixture(ctx);
            Seed(f,A,B,3);
            using var link = new Duo(f,A,B); link.Synced();
            link.Host.Play(true); link.Drain();
            link.Left.Save(Filled(91),Summary,Hero(A,1,7)); link.Host.Refresh(); link.Drain();
            var before = link.Left.Revision;
            link.Open("door-1");
            link.Until(_ => link.Left.Revision != before);                      // the host published at the door
            if (lag == "midpull") link.Until(l => l.Line.StartsWith("PAIR_CHUNK|") && l.Line.Contains("|save|36864|"));
            link.Close(); link.Drain();
            True(link.Right.Store.Head!.Manifest.Generation < link.Left.Store.Head!.Manifest.Generation,lag+": the client lags the published generation");
            link.Left.Save(Filled(92),Summary,Hero(A,1,8)); link.Host.Refresh(); link.Drain();   // the save-and-quit save
            link.Host.AtTitle(); link.Drain();                                  // TitleMenuHooks: PairAtTitle on the host
            Equal(1,link.Exits,lag+": the lagging client is asked to leave the run");
            True(link.Client.Playing,lag+": the client leaves through its own title hook");
            link.Client.AtTitle(); link.Synced();                               // ExitRequested -> PairReturnToTitle -> PairAtTitle
            var head = link.Right.Store.Head!;
            True(!link.Left.HasPending && head.Files[PairStore.World][0]==92 &&
                HeroRecord.Read(head.Files[B.HeroFile],B).Fields!.Cells==28,lag+": save and quit converged with both personal records");
        }
    }

    // Checker finding (B2): a keep-aside interrupted between its two renames (a crash, or a failed second rename) is
    // finished by a retry in the same process or at the next open, also on a pair that has no confirmed HEAD yet.
    public static void TestPairKeepAsideInterrupted(TestContext ctx)
    {
        foreach (var withHead in new[]{false,true})
        foreach (var resume in new[]{"retry","reopen"})
        {
            string label = (withHead ? "with HEAD" : "no HEAD") + ", " + resume;
            using var f = new Fixture(ctx);
            var seeded = withHead ? Seed(f,A,B,3) : null;
            using (var ab = new Duo(f,A,B)) { ab.Drain(); ab.Host.Play(withHead); ab.Drain(); }   // partner lost mid-run
            using (var s = new PairSession(f.Store(A.Value[4..],A,B),true))
            {
                s.Reconcile(s.Revision); s.SetWorld(Coop); s.PeerDisconnected();
                s.Save([77],Summary,Hero(A,1,9)); s.Flush();
            }
            using (var lobby = new Duo(f,A,B,capture:false))
            {
                lobby.Drain(); lobby.Host.Refresh(); lobby.Client.Refresh(); lobby.Drain();
                True(Unattested(lobby.Host.View) && lobby.Host.View.Pending,label+": Keep aside is offered");
                lobby.Left.Store.Checkpoint = point => { if (point == "aside-before-pointer") throw new IOException("injected: lost between the two renames"); };
                KeepAside(lobby.Host);
                True(lobby.Left.HasPending,label+": the interrupted keep-aside left the save waiting");
                if (resume == "retry")
                {
                    KeepAside(lobby.Host); lobby.Drain();
                    True(!lobby.Left.HasPending,label+": the retry finished the keep-aside");
                    True(lobby.Host.View.Status == PairCopy.Ready && lobby.Client.View.Status == PairCopy.Ready,label+": both PCs ready");
                }
            }                                                                   // reopen: the process is gone
            if (resume == "reopen")
                using (var again = new Duo(f,A,B,capture:false))
                {
                    again.Synced();
                    True(!again.Left.HasPending,label+": the next open finished the keep-aside");
                }
            using var reopened = new PairSession(f.Store(A.Value[4..],A,B),true);
            Equal(seeded?.Hash,reopened.Revision,label+": last confirmed HEAD unchanged");
            True(!reopened.HasPending && !File.Exists(Path.Combine(reopened.Store.Root,"WAITING")),label+": nothing waits");
            var kept = KeptAside(reopened.Store);
            True(kept.Count==1 && kept[0].Generation==(withHead ? 2 : 1),label+": the kept save is listed once");
            var bytes = Directory.GetFiles(Path.Combine(reopened.Store.Root,"aside"),PairStore.World,SearchOption.AllDirectories);
            True(bytes.Length==1 && File.ReadAllBytes(bytes[0]).SequenceEqual(new byte[]{77}),label+": the kept save's bytes are intact");
        }
    }

    // Checker finding (M1 chaining): a native save that lands while a confirmed publication commits, or after that
    // publication failed, is written on top of whatever HEAD the failure left; the failure is still reported once.
    public static void TestPairSaveSurvivesFailedPublish(TestContext ctx)
    {
        foreach (var point in new[]{"before-head","after-head"})
        foreach (var timing in new[]{"during","after"})
        {
            string label = point + ", save " + timing + " the failure";
            using var f = new Fixture(ctx);
            using var s = new PairSession(f.Store("a",A,B),true);
            s.SetWorld(Coop);
            s.Save([1],Summary,Hero(A,1,7)); s.Flush();
            using var entered = new ManualResetEventSlim();
            using var proceed = new ManualResetEventSlim();
            s.Store.Checkpoint = p => {
                if (p != point) return;
                entered.Set();
                if (timing == "during") proceed.Wait(10000);
                throw new IOException("injected publication failure at " + p);
            };
            Confirm(s,Hero(B,2,10));
            True(entered.Wait(10000),label+": the publication reached the fault");
            // "after": the faulted writer usually completed already; either way the save must survive.
            if (timing == "after") Thread.Sleep(50);
            string save = "returned";
            try { s.Save([2],Summary,Hero(A,1,8)); }
            catch (Exception e) { save = "threw " + e.GetType().Name; }
            finally { proceed.Set(); }
            Equal("returned",save,label+": the native save is accepted");
            Reject<IOException>(() => s.Flush());
            s.Flush();
            s.Store.Checkpoint = null;
            var waiting = s.Store.Waiting();
            True(s.HasPending && waiting?.Files[PairStore.World][0] == 2,label+": the newer save waits on disk");
            if (point == "after-head")
                True(s.Store.Head?.Manifest.Generation == 1 && s.Revision == s.Store.Head.Hash && waiting!.Manifest.Parent == s.Store.Head.Hash &&
                    waiting.Manifest.Generation == 2,label+": it builds on the generation the failed publication left");
            else True(s.Store.Head == null && waiting!.Manifest.Generation == 1,label+": it builds on the unchanged HEAD");
        }
    }

    // Checker finding (M17): NetNode.RetirePair reserves the retirement inside its link lock. A bind that starts right
    // after that lock waits for the stopped worker and for the disconnect RetirePair runs outside the lock; the retired
    // session is released only after both.
    public static void TestPairRetireReservesChainBeforeDisconnect(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var root = Path.Combine(f.Path,"mode");
        var worker = new TaskCompletionSource();
        Action? disconnect = null;
        PairMode.Request();
        try
        {
            var bound = PairMode.Bind(root,new(A,B),true);
            disconnect = RetireSession(worker.Task,bound,true);   // RetirePair, inside the link lock
            var drained = Retiring;                               // a StartPair right after that lock binds after this
            worker.SetResult();                                   // the stopped worker returned
            True(!drained.Wait(300),"a new bind waits for the retiring disconnect");
            True(PairMode.Bound == bound,"the session is not released before its disconnect");
            disconnect();                                         // RetirePair, outside the link lock
            True(drained.Wait(10000),"the bind proceeds after the disconnect");
            True(PairMode.Bound == null,"the retired session is released after the worker and the disconnect");
            using (new PairStore(root,new(A,B),GamePin)) { }
        }
        finally { worker.TrySetResult(); disconnect?.Invoke(); PairMode.Leave(); Retiring.Wait(10000); }
    }

    // Checker finding (M5): after a worker failure every later line and command of the stopped worker fails as well.
    // NetNode.PairFailure logs and shows only the first one, and the lobby keeps its reason until a new worker starts.
    public static void TestPairFailureReportedOnce(TestContext ctx)
    {
        var problem = new PairProblem();
        int shown = 0;
        foreach (var why in new[]{"injected worker failure","Pair worker unavailable","Pair receive queue closed","Pair worker unavailable"})
            if (problem.Raise(why)) shown++;
        Equal(1,shown,"the in-run notice and the warning are shown once per failure");
        Equal("injected worker failure",problem.Reason,"the lobby keeps the original reason");
        problem.Clear();                                          // StartPair: a new worker
        True(problem.Raise("next failure") && problem.Reason == "next failure","a new worker's failure is reported again");
    }
}
