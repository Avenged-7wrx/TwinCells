using System.Text;
using System.Text.Json;
using TwinCells.Pairs;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static partial class PairTests
{
    private static readonly PlayerId A = PlayerId.Lan(Guid.Parse("00000000-0000-0000-0000-000000000001"));
    private static readonly PlayerId B = PlayerId.Lan(Guid.Parse("00000000-0000-0000-0000-000000000002"));
    private static readonly PlayerId C = PlayerId.Lan(Guid.Parse("00000000-0000-0000-0000-000000000003"));
    private static readonly string Coop = Guid.Empty.ToString("N")[..31] + "1";
    private static readonly PairSummary Summary = new("PrisonCourtyard",691127,4,2,false,DateTimeOffset.UnixEpoch.ToString("O"));
    private static readonly byte[] World = "{\"seed\":691127,\"itemMeta\":{\"investedCells\":8,\"unlocked\":true},\"bossRuneActivated\":2,\"userStats\":{\"runs\":4}}"u8.ToArray();
    private const string GamePin = "pinned-fixture";

    private sealed class Fixture : IDisposable
    {
        internal readonly string Path;
        internal Fixture(TestContext ctx)
        {
            Path = System.IO.Path.Combine(ctx.Need("TempDir"),"pair-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }
        internal PairStore Store(string pc, PlayerId local, PlayerId peer) =>
            new(System.IO.Path.Combine(Path,pc),new(local,peer),GamePin);
        public void Dispose() => Directory.Delete(Path,true);
    }
    private static void Reject<T>(Action operation) where T:Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new TestFailure("Expected " + typeof(T).Name);
    }

    private static HeroRecord Hero(PlayerId id, byte item, int cells) => new(1,id.Value,new(
        new(1,2,2,[item]), ["Blueprint"+item],cells,100*item,1,71,100,2,3,4,1,
        item/2d,item,new(1,3,4,5,6,7,8),new([item],[])));
    private static void Confirm(PairSession s, HeroRecord peer) =>
        s.ConfirmPeer(s.Players.Peer,Coop,Summary.Run,Summary.Seed,s.PendingChallenge!.Value,peer.Encode());
    private static PairRevision Commit(PairStore s, byte marker) =>
        s.Commit(Coop,true,Summary,new() {
            [PairStore.World] = [marker], [A.HeroFile] = Hero(A,1,11).Encode(), [B.HeroFile] = Hero(B,2,22).Encode()
        });
    private static void Copy(PairStore to, PairRevision from) => to.Import(from.Hash,from.Header,from.Files);

    private static Dictionary<string,byte[]> FormatFiles() => new() {
        [PairStore.World] = World, [A.HeroFile] = Hero(A,1,11).Encode(), [B.HeroFile] = Hero(B,2,22).Encode()
    };

    public static void TestPairFormatExtensionRoundTrip(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        using var host = f.Store("a", A, B);
        var loot = JsonSerializer.SerializeToUtf8Bytes(new PairSharedLoot(1, 7, 0));
        var padded = new byte[PairStore.SharedLootLimit];
        Array.Fill(padded, (byte)' ');
        loot.CopyTo(padded, 0);
        var options = new[] { Summary, Summary with { CoopDifficulty = 2 }, Summary with { CoopDifficulty = 3, CoopMode = 1 } };
        var hashes = new List<string>();
        using (var client = f.Store("b", B, A))
        {
            foreach (var summary in options)
            {
                var files = FormatFiles();
                if (summary.CoopMode == 1) files.Add(PairStore.SharedLoot, padded);
                var saved = host.Commit(Coop, true, summary, files);
                client.KeepHeader(saved.Hash, saved.Header);
                var imported = client.ImportPayload(saved.Hash, host.Payload(saved));
                Equal(PairChoice.Incoming, client.Reconcile(imported.Hash), "transferred generation published");
                hashes.Add(saved.Hash);
            }
        }

        using var reopened = f.Store("b", B, A);
        for (int i = 0; i < hashes.Count; i++)
        {
            var saved = reopened.Read(hashes[i]);
            Equal(options[i], saved.Manifest.Summary, "summary round trip");
            if (options[i].CoopMode == 0)
            {
                True(saved.Manifest.Extensions == null && !saved.Files.ContainsKey(PairStore.SharedLoot), "extension absent");
                continue;
            }
            Equal(new PairExtension(PairExtensionKind.SharedLoot, 1), saved.Manifest.Extensions!.Single(), "typed extension declaration");
            True(saved.Files[PairStore.SharedLoot].SequenceEqual(padded), "extension bytes survive transfer and reopen at size limit");
            Equal(new PairSharedLoot(1, 7, 0), PairFiles.Decode<PairSharedLoot>(saved.Files[PairStore.SharedLoot]), "typed payload including zero bank");
        }
        Equal(hashes[^1], reopened.Head!.Hash, "last generation recovered from disk");
    }

    public static void TestPairFormatRejectsInvalidExtension(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        using var store = f.Store("a", A, B);
        var files = FormatFiles();
        files[PairStore.SharedLoot] = "{\"mode\":1,\"rev\":0,\"bank\":0}"u8.ToArray();
        var manifest = store.Commit(Coop, true, Summary, files).Manifest;
        var extension = manifest.Extensions!.Single();
        var component = manifest.Files.Single(file => file.Name == PairStore.SharedLoot);

        void RejectHeader(PairManifest invalid)
        {
            var header = JsonSerializer.SerializeToUtf8Bytes(invalid);
            Reject<InvalidDataException>(() => store.ReadHeader(PairFiles.Hash(header), header));
        }

        RejectHeader(manifest with { Extensions = [extension with { Kind = (PairExtensionKind)2 }] });
        RejectHeader(manifest with { Extensions = [extension with { Revision = 2 }] });
        RejectHeader(manifest with { Extensions = [extension, extension] });
        RejectHeader(manifest with { Extensions = null });
        RejectHeader(manifest with { Files = manifest.Files.Where(file => file != component).ToArray() });
        RejectHeader(manifest with { Files = [.. manifest.Files, component] });
        RejectHeader(manifest with { Files = manifest.Files.Select(file => file == component ? file with { Size = PairStore.SharedLootLimit + 1 } : file).ToArray() });

        files[PairStore.SharedLoot] = new byte[PairStore.SharedLootLimit + 1];
        Reject<InvalidDataException>(() => store.Commit(Coop, true, Summary, files));
        files[PairStore.SharedLoot] = "{\"mode\":1,\"rev\":0}"u8.ToArray();
        Reject<JsonException>(() => store.Commit(Coop, true, Summary, files));
        files[PairStore.SharedLoot] = "{\"mode\":1,\"rev\":0,\"bank\":-1}"u8.ToArray();
        Reject<InvalidDataException>(() => store.Commit(Coop, true, Summary, files));
        files.Remove(PairStore.SharedLoot);
        files["mode-unknown.json"] = "{}"u8.ToArray();
        Reject<InvalidDataException>(() => store.Commit(Coop, true, Summary, files));
        Equal(manifest, store.Head!.Manifest, "invalid extensions do not publish");
    }

    public static void TestPairFormatRejectsInvalidSummary(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        using var store = f.Store("a", A, B);
        var files = FormatFiles();
        var saved = store.Commit(Coop, true, Summary, files);
        foreach (var invalid in new[] {
            Summary with { CoopDifficulty = -1 }, Summary with { CoopDifficulty = 4 },
            Summary with { CoopMode = -1 }, Summary with { CoopMode = 2 }
        })
        {
            var header = JsonSerializer.SerializeToUtf8Bytes(saved.Manifest with { Summary = invalid });
            Reject<InvalidDataException>(() => store.ReadHeader(PairFiles.Hash(header), header));
            Reject<InvalidDataException>(() => store.Commit(Coop, true, invalid, files));
        }
        Equal(saved.Hash, store.Head!.Hash, "invalid summaries do not publish");
    }

    private sealed record LegacyGeneration(string Hash, byte[] Header, Dictionary<string,byte[]> Files);

    public static void TestPairFormatLoads39243f0(TestContext ctx)
    {
        // The envelope preserves the original writer's manifest and component bytes.
        var fixture = PairFiles.Decode<LegacyGeneration>(File.ReadAllBytes(Path.Combine(ctx.Need("FixtureDir"), "pair-39243f0.json")));
        using var f = new Fixture(ctx);
        using (var writer = f.Store("a", A, B))
        {
            var current = writer.Commit(Coop, false, Summary, fixture.Files);
            Equal(fixture.Hash, current.Hash, "default format still generates the original manifest bytes");
        }
        using (var receiver = f.Store("b", B, A))
        {
            receiver.Import(fixture.Hash, fixture.Header, fixture.Files);
            Equal(PairChoice.Incoming, receiver.Reconcile(fixture.Hash), "old generation imports after host swap");
        }
        using var reopened = f.Store("b", B, A);
        var loaded = reopened.Head!;
        Equal(fixture.Hash, loaded.Hash, "old generation loads from disk");
        Equal(Summary, loaded.Manifest.Summary, "absent options default to zero");
        True(loaded.Manifest.Extensions == null && loaded.Header.SequenceEqual(fixture.Header), "old manifest retained byte for byte");
        True(loaded.Files[PairStore.World].SequenceEqual(fixture.Files[PairStore.World]), "old world bytes recovered");
    }

    public static void TestPairCanonicalKeyAndSeparation(TestContext ctx)
    {
        Equal(new PairIdentity(A,B).Key,new PairIdentity(B,A).Key,"symmetric key");
        True(new PairIdentity(A,B).Key != new PairIdentity(A,C).Key,"separate partner");
        Equal("a86a5b1b07a86b2c45d9633c484354179f7d48f55a2bd9640f37c25ce0971525",new PairIdentity(A,B).Key,"independent big-endian known vector");
        Reject<InvalidDataException>(()=>new PairIdentity(A,A));
        Reject<InvalidDataException>(()=>new PairIdentity(A,PlayerId.Steam(0x0110000100000000UL + 39734273UL)));
        Reject<InvalidDataException>(()=>PlayerId.Lan(Guid.Empty));
        Reject<InvalidDataException>(()=>PlayerId.Parse("lan:00000000-0000-0000-0000-000000000001"));
    }

    public static void TestPairSteamTransportOwner(TestContext ctx)
    {
        var a = PlayerId.FromPeer(0x0110000100000000UL + 39734273UL,0x0110000100000000UL + 39734273UL);
        Equal("steam:"+(0x0110000100000000UL + 39734273UL),a.Value,"packet identity");
        Reject<InvalidDataException>(()=>PlayerId.FromPeer(0x0110000100000000UL + 39734273UL,0x0110000100000000UL + 39734274UL));
        Reject<InvalidDataException>(()=>PlayerId.Steam(1));
    }

    public static void TestPairLanProofAndReconnect(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        string dir=Path.Combine(f.Path,"local"), trust=Path.Combine(f.Path,"trust");
        PlayerId original;
        byte[] key;
        using (var first=LanIdentity.Open(dir,A.Value[4..])) { original=first.Id; key=first.PublicKey; }
        using var a=LanIdentity.Open(dir,"renamed guest / changed endpoint");
        Equal(original,a.Id,"stable after config rename"); True(key.SequenceEqual(a.PublicKey),"persisted proof key");
        using var b=LanIdentity.Open(Path.Combine(f.Path,"peer"),B.Value[4..]);
        using var copy=LanIdentity.Open(Path.Combine(f.Path,"duplicate"),B.Value[4..]);
        var xa=new LanIdentity.Challenge(a,b.Id); var xb=new LanIdentity.Challenge(b,a.Id);
        var signature=xb.Sign(xa.LocalNonce);
        Equal(new PairIdentity(A,B).Key,xa.Accept(trust,b.PublicKey,xb.LocalNonce,signature).Key,"proven identity");
        Reject<InvalidDataException>(()=>xa.Accept(trust,b.PublicKey,xb.LocalNonce,signature));
        xa=new(a,b.Id);
        Reject<InvalidDataException>(()=>xa.Accept(trust,b.PublicKey,xb.LocalNonce,signature));
        xa=new(a,b.Id); xb=new(copy,a.Id);
        Reject<InvalidDataException>(()=>xa.Accept(trust,copy.PublicKey,xb.LocalNonce,xb.Sign(xa.LocalNonce)));
        Reject<InvalidDataException>(()=>new LanIdentity.Challenge(a,a.Id));
        using var fresh=LanIdentity.Open(Path.Combine(f.Path,"new"),null);
        True(fresh.Id != A && fresh.Id != B,"new local GUID");
    }

    public static void TestPairOnlyClientAndNewerClient(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        using var a=f.Store("a",A,B); using var b=f.Store("b",B,A); using var ac=f.Store("a",A,C);
        Equal(PairChoice.Same,a.Reconcile(null),"empty pair"); var first=Commit(b,1);
        Copy(a,first); Equal(PairChoice.Incoming,a.Reconcile(first.Hash),"only client has copy");
        Equal(PairChoice.Same,a.Reconcile(first.Hash),"repeat");
        var second=Commit(b,2); Copy(a,second);
        Equal(PairChoice.Incoming,a.Reconcile(second.Hash),"newer client");
        Equal(PairChoice.Local,b.Reconcile(first.Hash),"older peer does not roll back");
        Reject<InvalidDataException>(()=>Copy(ac,first));
        True(ac.Head==null,"AC untouched");
    }

    public static void TestPairEqualAndUnequalForks(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        using var a=f.Store("a",A,B); using var b=f.Store("b",B,A);
        var root=Commit(a,1); Copy(b,root); b.Reconcile(root.Hash);
        var local=Commit(a,2); var peer=Commit(b,3); Copy(a,peer);
        Equal(PairChoice.Conflict,a.Reconcile(peer.Hash),"equal fork");
        var ahead=Commit(b,4); Copy(a,ahead); Equal(PairChoice.Conflict,a.Reconcile(ahead.Hash),"unequal fork");
        Equal(local.Hash,a.Head!.Hash,"conflicts preserve head");
        Equal(2,Directory.GetFiles(Path.Combine(a.Root,"conflicts")).Length,"both forks recorded");
        Equal(peer.Hash,a.Read(peer.Hash).Hash,"competing bytes retained");
        Equal(PairChoice.Conflict,a.Reconcile(ahead.Hash),"conflict replay idempotent");
    }

    public static void TestPairCrashBeforeAndAfterHead(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        string old,updated;
        using (var s=f.Store("a",A,B))
        {
            old=Commit(s,1).Hash;
            Reject<IOException>(()=>f.Store("a",A,B));
            s.Checkpoint=at=>{if(at=="before-head")throw new IOException("injected crash");};
            Reject<IOException>(()=>Commit(s,2));
        }
        using (var s=f.Store("a",B,A))
        {
            Equal(old,s.Head!.Hash,"old revision after crash");
            File.WriteAllText(Path.Combine(s.Root,"HEAD"),"torn");
        }
        using (var s=f.Store("a",A,B))
        {
            Equal(old,s.Head!.Hash,"orphan not selected during fallback");
            s.Checkpoint=at=>{if(at=="after-head")throw new IOException("injected crash");};
            Reject<IOException>(()=>Commit(s,3)); updated=s.Head!.Hash;
        }
        using var restarted=f.Store("a",B,A); Equal(updated,restarted.Head!.Hash,"published revision after crash");
    }

    public static void TestPairCorruptionLimitsAndRecovery(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        string first, latest, root;
        using (var s=f.Store("a",A,B))
        {
            first=Commit(s,1).Hash; latest=Commit(s,2).Hash; root=s.Root;
            File.WriteAllText(Path.Combine(root,"HEAD"),"corrupt");
        }
        using (var s=f.Store("a",B,A)) Equal(latest,s.Head!.Hash,"latest committed ticket recovered");
        var damagedWorld=Path.Combine(root,"generations",latest,PairStore.World);
        using (var oversized=File.OpenWrite(damagedWorld)) oversized.SetLength(PairStore.WorldLimit+1L);
        using (var s=f.Store("a",A,B)) Equal(first,s.Head!.Hash,"oversized on-disk world falls back");
        True(!File.Exists(damagedWorld),"oversized copy quarantined");
        File.WriteAllText(Path.Combine(root,"HEAD"),new string('x',129));
        using (var s=f.Store("a",A,B))
        {
            Equal(first,s.Head!.Hash,"last intact world");
            var good=s.Head;
            var manifest=good.Manifest with { Files=good.Manifest.Files.Select(x=>x.Name==PairStore.World?x with {Size=PairStore.WorldLimit+1}:x).ToArray() };
            var header=JsonSerializer.SerializeToUtf8Bytes(manifest);
            Reject<InvalidDataException>(()=>s.Import(PairFiles.Hash(header),header,good.Files));
            Reject<InvalidDataException>(()=>s.Import(good.Hash,good.Header,new Dictionary<string,byte[]>(good.Files){[PairStore.World]=[9]}));
        }
        File.WriteAllBytes(Path.Combine(root,"generations",first,PairStore.World),[99]);
        using var repair=f.Store("a",A,B);
        True(repair.Head==null,"repair-only when no intact tip");
        Reject<InvalidOperationException>(()=>Commit(repair,8));
    }

    public static void TestPairBeta1StoreMigration(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        string root, tip, parent;
        using (var old = f.Store("a",A,B))
        {
            root = old.Root;
            parent = Commit(old,1).Hash;
            tip = Commit(old,2).Hash;
            File.WriteAllText(Path.Combine(root,"loading"),tip);
        }
        string legacy = Path.Combine(root,"loading"), current = Path.Combine(root,"loading-v2");
        using (var next = f.Store("a",A,B))
        {
            Equal(tip,next.Head!.Hash,"Beta 1 interruption preserved the latest v1 checkpoint");
            True(!File.Exists(legacy) && !File.Exists(current),"legacy marker migrated once");
            Equal(tip,File.ReadAllText(Path.Combine(root,"load-retry")),"retry belongs to that checkpoint");
            next.FinishLoad();
            next.ArmLoad();
            True(!File.Exists(legacy) && File.ReadAllText(current)==tip,"Beta 1 cannot quarantine this interrupted load");
        }
        File.WriteAllText(legacy,parent);
        Reject<InvalidDataException>(()=>f.Store("a",A,B).Dispose());
        True(File.ReadAllText(legacy)==parent && File.ReadAllText(current)==tip,"conflicting markers preserved");
        File.WriteAllText(legacy,tip);
        using var reopened = f.Store("a",A,B);
        Equal(tip,reopened.Head!.Hash,"same checkpoint gets one retry, not a double failure");
        True(reopened.HasObject(parent),"migration retains history");
    }

    public static void TestPairFullDiskAndFailedLoad(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        string old;
        using (var s=f.Store("a",A,B))
        {
            old=Commit(s,1).Hash;
            s.Checkpoint=at=>{if(at=="component")throw new IOException("injected disk full",unchecked((int)0x80070070));};
            Reject<IOException>(()=>Commit(s,2)); Equal(old,s.Head!.Hash,"disk failure preserves HEAD");
            s.Checkpoint=null; Commit(s,3); s.ArmLoad();
        }
        using (var retry=f.Store("a",A,B))
        {
            retry.RecoverInterruptedLoad();
            Equal((byte)3,retry.Head!.Files[PairStore.World][0],"first interruption allows a retry");
            retry.ArmLoad();
        }
        using var reopened=f.Store("a",A,B);
        Equal((byte)3,reopened.Head!.Files[PairStore.World][0],"a second interruption does not retire a verified save");
        Equal(0,Directory.GetFiles(Path.Combine(reopened.Root,"rejected")).Length,"and rejects nothing");
        Equal(old,reopened.EarlierRun()?.Hash,"the save before it is offered instead");
    }

    public static void TestPairAutosaveRetriesAfterDiskFailure(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        using var session=new PairSession(f.Store("a",A,B),true);
        session.SetWorld(Coop);
        var host=Hero(A,1,11);
        session.Save(World,Summary,host);
        Confirm(session,Hero(B,2,10));
        session.Flush();
        var old=session.Revision;
        session.Store.Checkpoint=point=>{
            if (point=="component") throw new IOException("injected full disk",unchecked((int)0x80070070));
        };
        session.Save(World,Summary,host);
        Confirm(session,Hero(B,2,10));
        // Observe the failed background task without acknowledging it through Flush.
        var job=(Task)typeof(PairSession).GetField("writer",System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance)!.GetValue(session)!;
        Reject<IOException>(()=>job.GetAwaiter().GetResult());
        Equal(old,session.Revision,"failed autosave kept previous revision");
        session.Store.Checkpoint=null;
        // Fix 1 checker finding: the next native save is kept (it no longer throws and drops its own bytes); the earlier
        // failure is still reported once, by the next Flush.
        session.Save(World,Summary,host);
        Reject<IOException>(()=>session.Flush());
        Confirm(session,Hero(B,2,10));
        session.Flush();
        Equal(old,session.Store.Head!.Manifest.Parent,"next autosave after reporting disk failure succeeds");
    }

    public static void TestSharedPairSupersededAndFailedDraft(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        using var s=new PairSession(f.Store("host",A,B),true);
        s.SetWorld(Coop);
        s.Save(World,Summary,Hero(A,1,1)); Confirm(s,Hero(B,2,2));s.Flush();
        var old=s.Revision;
        var shared=Summary with { CoopMode=1 };
        Reject<InvalidDataException>(()=>s.Save(World,shared,Hero(A,1,1)));
        void Capture(byte n) => s.Save([n],shared,Hero(A,n,n),loot:new(1,3,n),
            proof:new(Guid.NewGuid(),PairFiles.Hash(Hero(B,n,n+1).Encode())));
        using var begin=new ManualResetEventSlim();
        using var unblock=new ManualResetEventSlim();
        s.Store.Checkpoint=point=>{ if(point=="before-waiting"){begin.Set();unblock.Wait(TimeSpan.FromSeconds(10));} };
        Capture(3);
        True(begin.Wait(TimeSpan.FromSeconds(10)),"writer paused off main thread");
        var first=s.PendingChallenge!.Value;
        try { Capture(4); Equal(old,s.Revision,"superseding draft has not published"); }
        finally { unblock.Set(); }
        s.Flush(); s.Store.Checkpoint=null;
        Reject<InvalidDataException>(()=>s.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,first,Hero(B,3,4).Encode()));
        Reject<InvalidDataException>(()=>Confirm(s,Hero(B,3,4)));
        Confirm(s,Hero(B,4,5));s.Flush();
        var published=s.Store.Head!;
        Equal(4,(int)published.Files[PairStore.World][0],"superseding host");
        Equal(5,HeroRecord.Read(published.Files[B.HeroFile],B).Fields!.Cells,"superseding peer");
        True(PairStore.Playable(published,out var loot) && loot!.Bank==4,"consistent bank");
        s.Store.Checkpoint=point=>{if(point=="before-waiting")throw new IOException("injected");};
        Capture(5);Reject<IOException>(s.Flush);
        True(!s.HasPending && s.Revision==published.Hash,"failed draft retains HEAD");
        s.Store.Checkpoint=point=>{if(point=="before-head")throw new IOException("injected");};
        Capture(6);Confirm(s,Hero(B,6,7));Reject<IOException>(s.Flush);
        Equal(published.Hash,s.Revision,"failed publish retains HEAD");
        s.Store.Checkpoint=null;
        Reject<InvalidDataException>(()=>Confirm(s,Hero(B,7,8)));
        Confirm(s,Hero(B,6,7));s.Flush();
        True(PairStore.Playable(s.Store.Head,out loot) && loot!.Bank==6,"only frozen capture recovers");
    }

    public static void TestSharedEquipmentOriginsOnColdHostSwap(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var origins = System.Collections.Immutable.ImmutableDictionary<long,string>.Empty.Add(20,"C4.5Q0").Add(22,"C4.5Q1");
        using var a = new PairSession(f.Store("a",A,B),true);
        a.SetWorld(Coop);
        a.Save(World,Summary with { CoopMode=1, LootOrigins=origins },Hero(A,1,11),
            loot:new(1,7,70),proof:new(Guid.NewGuid(),PairFiles.Hash(Hero(B,2,22).Encode())));
        True(a.Confirmation()!.Summary.LootOrigins == null,"confirmation asks only for the personal record");
        Confirm(a,Hero(B,2,22)); a.Flush();
        var revision = a.Store.Head!;
        using (var b = f.Store("b",B,A)) { Copy(b,revision); b.Reconcile(revision.Hash); }
        using var swapped = new PairSession(f.Store("b",B,A),true);
        swapped.Reconcile(revision.Hash);
        swapped.BeginContinue();
        swapped.RememberLoadedLootFloor();
        var saved = swapped.TakeLoadedLootOrigins(Summary.Level);
        True(saved?.Count == 2 && saved[20] == "C4.5Q0" && saved[22] == "C4.5Q1","both source slots restored");
        True(swapped.TakeLoadedLootOrigins(Summary.Level) == null,"provenance belongs to one native load");
    }

    public static void TestPairHostSwapConfirmedHeroesAndSharedReward(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        using var a=new PairSession(f.Store("a",A,B),true);
        using var b=new PairSession(f.Store("b",B,A),true);
        a.SetWorld(Coop);
        var ah=Hero(A,1,11); var bh=Hero(B,2,22);
        var payload=bh.Encode();
        Reject<InvalidDataException>(()=>a.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,Guid.Empty,payload));
        a.SetRules("{\"preset\":2}"u8.ToArray());
        a.SetRules("{\"custom\":7}"u8.ToArray(),PairStore.Preset(7));
        a.Save(World,Summary,ah); var point=a.PendingChallenge!.Value;
        Reject<InvalidDataException>(()=>a.ConfirmPeer(A,Coop,Summary.Run,Summary.Seed,point,ah.Encode()));
        Reject<InvalidDataException>(()=>a.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,point,ah.Encode()));
        a.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,point,payload); payload[0]=0;
        Reject<InvalidDataException>(()=>a.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,point,bh.Encode()));
        a.Flush(); var gen=a.Store.Head!;
        True(gen.Files[B.HeroFile].SequenceEqual(bh.Encode()),"peer content is from peer");
        b.Import(gen); b.Reconcile(gen.Hash); b.Reconcile(gen.Hash); a.Reconcile(gen.Hash);
        void Restore(PairSession session, PlayerId owner, HeroRecord expected)
        {
            session.BeginContinue(); int count=0;
            void Apply(PlayerId id, HeroRecord r) { count++; Equal(owner,id,"runtime target"); True(expected.Encode().SequenceEqual(r.Encode()),"complete personal set"); }
            session.RestoreLocal(Summary.Seed,Summary.Run,Apply); session.RestoreLocal(Summary.Seed,Summary.Run,Apply);
            Equal(1,count,"restore once"); True(session.Content(PairStore.World)!.SequenceEqual(World),"shared reward bytes unchanged");
        }
        Restore(b,B,bh); Restore(a,A,ah);
        b.Save(World,Summary,bh); Confirm(b,ah); b.Flush();
        var next=b.Store.Head!; a.Import(next); a.Reconcile(next.Hash); a.Reconcile(next.Hash); Restore(a,A,ah);
        True(gen.Files[A.HeroFile].SequenceEqual(next.Files[A.HeroFile]) && gen.Files[B.HeroFile].SequenceEqual(next.Files[B.HeroFile]),"no role-swapped item duplication");
        True(gen.Files[PairStore.Preset(7)].SequenceEqual(next.Files[PairStore.Preset(7)]),"private preset round trip");
    }

    public static void TestPairRepairCorruptGenerationFromPeer(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        PairRevision first, second;
        using (var s=f.Store("a",A,B))
        {
            first=Commit(s,1); second=Commit(s,2);
            File.WriteAllBytes(Path.Combine(s.Root,"generations",second.Hash,PairStore.World),[99]);
        }
        using var recovered=f.Store("a",B,A);
        Equal(first.Hash,recovered.Head!.Hash,"fallback to generation one");
        Copy(recovered,second);
        Equal(PairChoice.Incoming,recovered.Reconcile(second.Hash),"verified partner repairs generation two");
        Equal((byte)2,recovered.Head!.Files[PairStore.World][0],"good bytes published");
        True(Directory.GetFiles(Path.Combine(recovered.Root,"quarantine"),PairStore.World,SearchOption.AllDirectories)
            .Any(p=>File.ReadAllBytes(p).SequenceEqual(new byte[]{99})),"damaged bytes preserved");
    }

    public static void TestPairBothInterruptedLoadsKeepTip(TestContext ctx)
    {
        foreach (bool resume in new[]{true,false})
        foreach (int generation in new[]{1,2})
        {
            using var f=new Fixture(ctx);
            string tip;
            using (var host=f.Store("a",A,B))
            using (var peer=f.Store("b",B,A))
            {
                for (byte i=1;i<=generation;i++)
                {
                    var revision=Commit(host,i);
                    Copy(peer,revision); peer.Reconcile(revision.Hash);
                }
                tip=host.Head!.Hash;
            }
            foreach (bool finish in new[]{false,true,false})
            {
                foreach (var (pc,local,remote) in new[]{("a",A,B),("b",B,A)})
                {
                    using var s=new PairSession(f.Store(pc,local,remote),local==A);
                    Equal(tip,s.Revision,"both interrupted PCs keep the same verified HEAD");
                    s.Reconcile(tip);
                    if (resume) s.BeginContinue(); else s.BeginNewGame();
                    if (!finish) continue;
                    if (resume) s.RestoreLocal(Summary.Seed,Summary.Run,(_,_)=>{}); else s.FinishProfile();
                }
                using var a=f.Store("a",A,B); using var b=f.Store("b",B,A);
                True(a.Head?.Hash==tip && b.Head?.Hash==tip && !a.NeedsRepair && !b.NeedsRepair,
                    $"interrupted resume={resume} G{generation} must survive on both PCs");
            }
        }
    }

    public static void TestPairRepairInterruptedOnlyGeneration(TestContext ctx)
    {
        using var f=new Fixture(ctx); PairRevision one;
        using(var peer=f.Store("b",B,A)) { one=Commit(peer,1); }
        string world;
        using(var s=f.Store("a",A,B)) { Copy(s,one); s.Reconcile(one.Hash); s.ArmLoad(); world=Path.Combine(s.Root,"generations",one.Hash,PairStore.World); }
        using(var retry=f.Store("a",A,B)) { Equal(one.Hash,retry.Head?.Hash,"one retry at G1"); retry.ArmLoad(); }
        using(var intact=new PairSession(f.Store("a",B,A),true))
        {
            intact.Reconcile(one.Hash);
            True(intact.CanContinue(out _),"the only save stays launchable after two interrupted loads");
        }
        File.WriteAllBytes(world,[99]);
        using(var disk=f.Store("a",B,A))
        using(var recovering=new PairSession(disk,true))
            True(!recovering.CanContinue(out _),"only a damaged copy is not launchable");
        using var restarted=new PairSession(f.Store("a",B,A),true);
        restarted.Import(one); restarted.Reconcile(one.Hash); restarted.Reconcile(one.Hash);
        True(restarted.CanContinue(out _),"explicit verified reimport recovered only generation");
    }

    public static void TestPairLoadCannotChangeGenerationBetweenReadAndRestore(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        using var peer=f.Store("b",A,B);
        var one=Commit(peer,1);
        using var s=new PairSession(f.Store("a",B,A),true);
        s.Import(one); s.Reconcile(one.Hash); s.Reconcile(one.Hash); s.BeginContinue();
        var two=peer.Commit(Coop,true,Summary,new() {
            [PairStore.World]=[2], [A.HeroFile]=Hero(A,1,11).Encode(), [B.HeroFile]=Hero(B,2,23).Encode() });
        s.Import(two);
        try { s.Reconcile(two.Hash); } catch (InvalidOperationException) {}
        Equal((byte)1,s.Content(PairStore.World)![0],"armed world bytes");
        s.RestoreLocal(Summary.Seed,Summary.Run,(_,record)=>Equal(22,record.Fields!.Cells,"armed hero"));
        True(!s.NeedsRestore,"cleared same generation marker");
    }

    public static void TestPairUnconfirmedSpendNeverPublished(TestContext ctx)
    {
        using var f=new Fixture(ctx); using var host=new PairSession(f.Store("a",A,B),true);
        host.SetWorld(Coop);
        var ah=Hero(A,1,11); var bh=Hero(B,2,10);
        // An older published checkpoint is shared by both peers. Its seed and run stay constant.
        var old=host.Store.Commit(Coop,true,Summary,new() {
            [PairStore.World]="{\"investedCells\":0}"u8.ToArray(),[A.HeroFile]=ah.Encode(),[B.HeroFile]=bh.Encode()});
        host.Reconcile(old.Hash);
        host.Save("{\"investedCells\":10}"u8.ToArray(),Summary,ah);
        host.Flush();
        Equal(old.Hash,host.Revision,"after partner spends ten cells hold old complete checkpoint");
        var stale=host.PendingChallenge!.Value;
        host.Save("{\"investedCells\":10}"u8.ToArray(),Summary,ah);
        Reject<InvalidDataException>(()=>host.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,stale,bh.Encode()));
        var spent=Hero(B,2,0);
        Confirm(host,spent); host.Flush(); var latest=host.Store.Head!;
        using var b=new PairSession(f.Store("b",B,A),true); b.Import(old); b.Import(latest);
        b.Reconcile(latest.Hash); b.Reconcile(latest.Hash); b.BeginContinue();
        Equal(10,JsonDocument.Parse(b.Content(PairStore.World)!).RootElement.GetProperty("investedCells").GetInt32(),"ten banked");
        b.RestoreLocal(Summary.Seed,Summary.Run,(_,record)=>Equal(0,record.Fields!.Cells,"B's pocket after BA"));
        using var ac=new PairSession(f.Store("a",A,C),true);
        Reject<InvalidDataException>(()=>ac.Import(latest));
        True(ac.Revision==null,"new AC cannot inherit AB rewards");
    }

    public static void TestPairMissingPeerAndStaleRun(TestContext ctx)
    {
        using var f=new Fixture(ctx); using var a=new PairSession(f.Store("a",A,B),true);
        a.SetWorld(Coop); var hero=Hero(A,5,45);
        a.Save(World,Summary,hero); a.Flush();
        Reject<InvalidDataException>(()=>a.ConfirmPeer(B,Coop,Summary.Run-1,Summary.Seed,a.PendingChallenge!.Value,Hero(B,2,14).Encode()));
        True(a.Store.Head==null,"missing peer never publishes an invented record");
        True(!a.CanContinue(out _),"matching CoopId alone insufficient");
        Confirm(a,Hero(B,2,14)); a.Flush();
        a.Reconcile(a.Revision); a.BeginContinue();
        Reject<InvalidDataException>(()=>a.RestoreLocal(Summary.Seed+1,Summary.Run,(_,_)=>{}));
    }

    public static void TestPairReturnFromAcKeepsBothCheckpoints(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        string Make(PlayerId peer,int reward,int pocket)
        {
            using var s=new PairSession(f.Store("a",A,peer),true);
            s.SetWorld(Coop);
            s.Save([(byte)reward],Summary,Hero(A,1,reward));
            Confirm(s,Hero(peer,2,pocket)); s.Flush();
            return s.Revision!;
        }
        var ab=Make(B,10,0); var ac=Make(C,3,7);
        True(ab!=ac,"distinct AB and AC tips");
        void Check(PlayerId peer,string tip,int reward,int pocket)
        {
            using var s=new PairSession(f.Store("a",peer,A),true);
            Equal(tip,s.Revision,"same checkpoint after changing partners");
            s.Reconcile(tip); s.BeginContinue();
            Equal((byte)reward,s.Content(PairStore.World)![0],"shared reward for this pair");
            s.RestoreLocal(Summary.Seed,Summary.Run,(id,h)=>{
                Equal(peer,id,"restoring returning partner"); Equal(pocket,h.Fields!.Cells,"separate pocket");
            });
        }
        Check(B,ab,10,0); Check(C,ac,3,7);
    }

    public static void TestPairProfileOnlyWaitsForPartnerCarryover(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        using var s=new PairSession(f.Store("a",A,B),true);
        s.SetWorld(Coop);
        var host=new PersonalProfile(1,8,2,"A",null,null);
        var peer=new PersonalProfile(2,31,9,"B",null,null);
        s.Save(World,Summary,null,host); s.Flush();
        True(s.Revision==null,"profile-only save must not erase the partner's carryover");
        var challenge=s.PendingChallenge!.Value;
        Reject<InvalidDataException>(()=>s.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,challenge,Hero(B,2,10).Encode()));
        s.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,challenge,(HeroRecord.Starter(B) with {Profile=peer}).Encode());
        s.Flush();var r=s.Store.Head!;
        True(!r.Manifest.HasRun,"profile has no active run");
        Equal(peer,HeroRecord.Read(r.Files[B.HeroFile],B).Profile,"B's confirmed post-run carryover");
    }

    public static void TestPairWaitingRunAndPostRunAfterReopen(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        foreach (bool run in new[]{true,false})
        {
            var pc=run ? "run" : "post";
            var p=new PersonalProfile(1,7,3,"Boss",null,null);
            PairRevision prior;
            Guid old;
            using (var host=new PairSession(f.Store(pc,A,B),true))
            {
                prior=Commit(host.Store,8); host.Reconcile(prior.Hash);
                host.Save([18],Summary,run ? Hero(A,1,18) : null,p); old=host.PendingChallenge!.Value;
                host.Flush(); Equal(prior.Hash,host.Revision,"pending never HEAD");
            }
            using var ac=new PairSession(f.Store(pc,A,C),true);
            True(ac.Revision==null && ac.PendingChallenge==null,"no AB candidate visible to AC");
            using var reopened=new PairSession(f.Store(pc,A,B),true);
            reopened.Reconcile(prior.Hash);
            True(!reopened.CanContinue(out _) && reopened.PendingChallenge.HasValue,"reopened checkpoint requires fresh confirmation");
            var peer=run ? Hero(B,2,0) : HeroRecord.Starter(B) with {Profile=p};
            Reject<InvalidDataException>(()=>reopened.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,old,peer.Encode()));
            Reject<InvalidDataException>(()=>reopened.ConfirmPeer(C,Coop,Summary.Run,Summary.Seed,reopened.PendingChallenge!.Value,peer.Encode()));
            Confirm(reopened,peer);reopened.Flush();
            Equal((byte)18,reopened.Store.Head!.Files[PairStore.World][0],"original pending bytes published");
            Equal(run,reopened.Store.Head.Manifest.HasRun,"run or post-run preserved");
            Equal(2L,reopened.Store.Head.Manifest.Generation,"exactly one publication");
        }
    }

    private static (PairRevision Parent, PairRevision Draft) StageWaitingProfile(Fixture f)
    {
        using var host = new PairSession(f.Store("a", A, B), true);
        var profile = new PersonalProfile(101, 0, 0, null, null, null);
        host.SetWorld(Coop);
        host.Save([8], Summary, null, profile);
        Confirm(host, HeroRecord.Starter(B) with { Profile = profile with { UserId = 102 } });
        host.Flush();
        var parent = host.Store.Head!;
        host.Reconcile(parent.Hash);
        host.Save([18], Summary, null, profile);
        host.PeerDisconnected();
        host.Flush();
        return (parent, host.Store.Waiting()!);
    }

    public static void TestPairCorruptWaitingBeforeFirstHead(TestContext ctx)
    {
        foreach (int previous in new[]{0,1,2})
        {
            using var f=new Fixture(ctx);
            string bad,good="";
            using (var s=new PairSession(f.Store("a",A,B),true))
            {
                s.SetWorld(Coop);
                if (previous!=0)
                {
                    s.Save([7],Summary,Hero(A,1,7)); s.Flush();
                    good=s.Store.Waiting()!.Hash;
                }
                s.Save([8],Summary,Hero(A,1,8)); s.Flush();
                bad=s.Store.Waiting()!.Hash;
                string FileOf(string hash)=>Path.Combine(s.Store.Root,"drafts",hash,PairStore.World);
                File.WriteAllBytes(FileOf(bad),[99]);
                if (previous==2) File.Delete(FileOf(good));
            }
            using (var store=f.Store("a",A,B))
            using (var s=new PairSession(store,true))
            {
                True(store.DraftRecovered && s.Revision==null && s.HasPending==(previous==1),"recover before G1");
                var evidence=Path.Combine(store.Root,"quarantine");
                Equal(bad,File.ReadAllText(Directory.GetFiles(evidence,"WAITING",SearchOption.AllDirectories).Single()),"bad pointer");
                Equal((byte)99,File.ReadAllBytes(Directory.GetFiles(evidence,PairStore.World,SearchOption.AllDirectories).Single()).Single(),"bad bytes");
            }
            using var reopened=new PairSession(f.Store("a",A,B),true);
            reopened.Reconcile(null);
            if (previous==1)
            {
                Equal(good,reopened.Store.Waiting()?.Hash,"PREVIOUS remains a draft after reopen");
                Confirm(reopened,Hero(B,2,9)); reopened.Flush();
                Equal((byte)7,reopened.Store.Head!.Files[PairStore.World].Single(),"fresh partner confirmation");
            }
            else { reopened.BeginNewGame(); reopened.FinishProfile(); }
        }
    }

    public static void TestPairCorruptWaitingOpensVerifiedHead(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var (parent, draft) = StageWaitingProfile(f);
        using var store = f.Store("a", A, B);
        var head = Path.Combine(store.Root, "HEAD");
        var ticket = File.ReadAllBytes(head);
        var waiting = Path.Combine(store.Root, "WAITING");
        var pointer = File.ReadAllBytes(waiting);
        File.WriteAllBytes(Path.Combine(store.Root, "drafts", draft.Hash, PairStore.World), [19]);

        using (var opened = new PairSession(store, true))
        {
            Equal(parent.Hash, opened.Revision, "opened verified parent");
            True(ticket.SequenceEqual(File.ReadAllBytes(head)), "original HEAD ticket");
            Equal((byte)8, opened.Content(PairStore.World)!.Single(), "verified world");
            True(!opened.HasPending && opened.Confirmation() == null && !File.Exists(waiting), "damaged draft retired");
            var evidence = Path.Combine(store.Root, "quarantine");
            string Evidence(string name) => Directory.GetFiles(evidence, name, SearchOption.AllDirectories).Single();
            True(pointer.SequenceEqual(File.ReadAllBytes(Evidence("WAITING"))), "original waiting pointer");
            True(draft.Header.SequenceEqual(File.ReadAllBytes(Evidence("manifest.json"))), "original draft manifest");
            Equal((byte)19, File.ReadAllBytes(Evidence(PairStore.World)).Single(), "damaged byte retained");
            True(draft.Files[A.HeroFile].SequenceEqual(File.ReadAllBytes(Evidence(A.HeroFile))), "author evidence retained");
            opened.Reconcile(parent.Hash);
            opened.BeginNewGame();
            opened.FinishProfile();
        }
        using var again = new PairSession(f.Store("a", A, B), false);
        Equal(parent.Hash, again.Revision, "both roles reopen the verified profile");
        True(!again.HasPending, "quarantined draft stays retired");
    }

    public static void TestPairFormerHostRetriesWaitingPublish(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        var (parent, draft) = StageWaitingProfile(f);
        var peer = HeroRecord.Starter(B) with { Profile = new(102, 0, 0, null, null, null) };
        using var client = new PairSession(f.Store("a", A, B), false);
        client.Reconcile(parent.Hash);
        var first = client.Confirmation()!;
        client.Store.Checkpoint = phase => {
            if (phase != "before-head") return;
            client.Store.Checkpoint = null;
            throw new IOException("one-off write failure before HEAD");
        };
        Confirm(client, peer);
        Reject<IOException>(client.Flush);
        Equal(parent.Hash, client.Revision, "old HEAD survives failed publication");
        Equal(draft.Hash, client.Store.Waiting()!.Hash, "same durable draft after failure");
        var retry = client.Confirmation()!;
        True(first.Challenge != retry.Challenge && retry == (first with { Challenge = retry.Challenge }), "fresh challenge for the same draft");
        void Reply(Guid nonce) => client.ConfirmPeer(B, Coop, Summary.Run, Summary.Seed, nonce, peer.Encode());
        Reject<InvalidDataException>(() => Reply(first.Challenge));
        Reply(retry.Challenge);
        client.Flush();
        var published = client.Store.Read(client.Revision!);
        Equal(parent.Hash, published.Manifest.Parent, "retry parent");
        Equal(parent.Manifest.Generation + 1, published.Manifest.Generation, "published exactly once");
        Equal(draft.Hash, published.Manifest.ConfirmedDraft, "verified original draft");
        Equal((byte)18, published.Files[PairStore.World].Single(), "retried original world");
        True(draft.Files[A.HeroFile].SequenceEqual(published.Files[A.HeroFile]), "retained former host record");
        Equal(peer.Profile, HeroRecord.Read(published.Files[B.HeroFile], B).Profile, "fresh partner record");
        True(!client.HasPending && client.Confirmation() == null && client.Store.Waiting() == null, "published draft cleared");
        Reject<InvalidDataException>(() => Reply(retry.Challenge));
    }

    public static void TestPairFailedDraftWriteRequiresFreshParentAgreement(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        using var host = new PairSession(f.Store("a", A, B), true);
        var hero = Hero(A, 1, 11);
        host.SetWorld(Coop);
        host.Save([8], Summary, hero);
        Confirm(host, Hero(B, 2, 22));
        host.Flush();
        var parent = host.Revision!;
        var head = Path.Combine(host.Store.Root, "HEAD");
        var ticket = File.ReadAllBytes(head);
        Equal(PairChoice.Same, host.Reconcile(parent), "initial parent agreement");
        True(host.CanContinue(out _), "confirmed active run can continue");

        var fault = new IOException("injected capture failure before WAITING");
        host.Store.Checkpoint = phase => {
            if (phase != "before-waiting") return;
            host.Store.Checkpoint = null;
            throw fault;
        };
        host.Save([18], Summary, hero);
        try { host.Flush(); throw new TestFailure("expected the draft write to fail"); }
        catch (IOException error) when (error == fault) { }

        Equal(parent, host.Revision, "failed capture retained the parent");
        True(ticket.SequenceEqual(File.ReadAllBytes(head)), "original HEAD ticket");
        Equal((byte)8, host.Content(PairStore.World)!.Single(), "original world");
        True(!File.Exists(Path.Combine(host.Store.Root, "WAITING")) && !host.HasPending && host.Confirmation() == null,
            "failed capture left no waiting draft or confirmation");
        Equal(false, host.CanContinue(out var reason), "Continue before fresh agreement");
        Equal("Pair revision awaiting agreement", reason, "reason Continue is blocked");
        Equal(PairChoice.Same, host.Reconcile(parent), "fresh agreement on original parent");
        True(host.CanContinue(out _), "Continue after fresh agreement");
    }

    public static void TestPairDisconnectInvalidatesInProcessAndReverseAuthor(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var host=Hero(A,1,13); var peer=Hero(B,2,0);
        PairRevision root;
        using(var ab=new PairSession(f.Store("a",A,B),true))
        {
            root=Commit(ab.Store,1);ab.Reconcile(root.Hash);ab.Save([2],Summary,host);
            var old=ab.PendingChallenge!.Value;ab.PeerDisconnected();ab.Flush();
            True(ab.HasPending && ab.Confirmation()==null,"durable disconnected checkpoint");
            Reject<InvalidDataException>(()=>ab.ConfirmPeer(B,Coop,Summary.Run,Summary.Seed,old,peer.Encode()));
            Reject<InvalidOperationException>(()=>ab.SetWorld(null));
            Reject<InvalidOperationException>(()=>ab.Reconcile(null));
            ab.Reconcile(root.Hash);
            True(ab.Confirmation()!.Challenge!=old,"same-process reconnect rotates challenge");
        }
        using var ba=new PairSession(f.Store("a",B,A),true);
        ba.Reconcile(root.Hash);
        var request=ba.Confirmation()!;
        Equal(A.Value,request.Author,"BA asks original owner to attest their staged record");
        Reject<InvalidDataException>(()=>ba.ConfirmPeer(A,Coop,Summary.Run,Summary.Seed,request.Challenge,Hero(A,1,99).Encode(),peer));
        ba.ConfirmPeer(A,Coop,Summary.Run,Summary.Seed,request.Challenge,host.Encode(),peer);ba.Flush();
        Equal(13,HeroRecord.Read(ba.Store.Head!.Files[A.HeroFile],A).Fields!.Cells,"captured A survived role change");
        Equal(0,HeroRecord.Read(ba.Store.Head.Files[B.HeroFile],B).Fields!.Cells,"new host supplied only its own pocket");
    }

    public static void TestPairOwnerGrantsMoveToSharedDropsOnce(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var empty=new PersonalProfile(1,0,0,null,"A",null);
        var grant=new PersonalProfile(2,31,9,"BossItem","B",null);
        var a=Hero(A,1,1) with {Profile=empty};
        var b=Hero(B,2,2) with {Profile=grant};
        var actors=new Dictionary<int,WorldDrop>();
        int created=0;
        int Spawn(WorldDrop d)
        {
            if (d.Actor!=0 && actors.ContainsKey(d.Actor)) return d.Actor;
            actors.Add(++created,d);
            return created;
        }
        PairRevision first,second;
        using(var ab=new PairSession(f.Store("a",A,B),true))
        {
            ab.SetWorld(Coop);ab.Save([1],Summary,a);Confirm(ab,b);ab.Flush();first=ab.Store.Head!;
            ab.PeerDisconnected(); ab.DeliverDrops(empty,"Prison",Spawn);
            Equal(0,created,"absent B cannot issue a grant");
            ab.Reconcile(first.Hash);
            Reject<IOException>(()=>ab.DeliverDrops(empty,"Prison",d=>d.Kind==DeathReward.Money ? throw new IOException("spawn") : Spawn(d)));
            ab.DeliverDrops(empty,"Prison",Spawn);ab.DeliverDrops(empty,"Prison",Spawn);
            Equal(3,created,"retry placed precisely one item, gold and cell drop");
            True(actors.Values.All(d=>d.Owner==B.Value) && actors[2].Amount==31 && actors[3].Amount==9,"ordinary drops hold B's values");
            ab.TookDrop("Prison",1); actors.Remove(1); // A picks B's item.
            ab.Save([2],Summary,a);Confirm(ab,b);ab.Flush();second=ab.Store.Head!;
            var owner=HeroRecord.Read(second.Files[B.HeroFile],B);
            True(owner.Profile==grant with {DeathItem=null,DeathMoney=0,DeathCells=0},"B debited at spawn even for unclaimed currencies");
            Equal(3,second.Manifest.Drops!.Length,"same generation includes the transferred drops");
        }
        using var ba=new PairSession(f.Store("b",B,A),true);
        ba.Import(first);ba.Import(second);ba.Reconcile(second.Hash);ba.Reconcile(second.Hash);
        var cleared=HeroRecord.Read(second.Files[B.HeroFile],B).Profile!;
        ba.DeliverDrops(cleared,"Prison",Spawn);
        Equal(3,created,"BA binds two outstanding actors, claimed boss item stays gone");
        actors.Clear(); // a native data-only reconstruction contains no actors
        ba.DeliverDrops(cleared,"Prison",Spawn);
        Equal(2,actors.Count,"only outstanding currency reconstructed in empty heap");
        ba.TookDrop("Prison",4);ba.TookDrop("Prison",5);actors.Clear();
        ba.DeliverDrops(cleared with {DeathItem="BossItem"},"Prison",Spawn);
        Equal(1,actors.Count,"a later identical boss award is a distinct grant");
        using var ac=new PairSession(f.Store("a",A,C),true);ac.SetWorld(Coop);
        ac.DeliverDrops(empty,"Prison",d=>throw new TestFailure("AB drop in AC world"));
    }

    public static void TestPairOldLegendaryCountersChooseSameWorldAfterRoleSwap(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        using var source=f.Store("source",A,B);
        var current=Commit(source,1);
        var files=new Dictionary<string,byte[]>(current.Files);
        void Old(PlayerId id,double mob,double altar)
        {
            var json=System.Text.Json.Nodes.JsonNode.Parse(files[id.HeroFile])!;
            var counters=json["Fields"]!["Counters"]!;
            counters["LegendaryMobBonus"]=mob;counters["LegendaryAltarBonus"]=altar;
            files[id.HeroFile]=JsonSerializer.SerializeToUtf8Bytes(json);
        }
        Old(A,0.25,0.5);Old(B,0.625,1.25);
        var entries=current.Manifest.Files.Select(e=>new PairFile(e.Name,files[e.Name].Length,PairFiles.Hash(files[e.Name]))).ToArray();
        var m=current.Manifest with {WorldProjection=1,Files=entries};
        var bytes=JsonSerializer.SerializeToUtf8Bytes(m);
        var old=new PairRevision(PairFiles.Hash(bytes),m,bytes,files);
        foreach(var reverse in new[]{false,true})
        {
            using var s=new PairSession(f.Store(reverse?"ba":"ab",reverse?B:A,reverse?A:B),true);
            s.Import(old);s.Reconcile(old.Hash);s.Reconcile(old.Hash);s.BeginContinue();
            Equal((0.25,0.5),s.LegacyLoot()!.Value,"both roles migrate old A and B records to the canonical shared values");
            s.RestoreLocal(Summary.Seed,Summary.Run,(_,_)=>{});
        }
    }
}
