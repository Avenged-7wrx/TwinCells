using System.Text;
using System.Text.Json;
using TwinCells.Pairs;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

// NET13 PAIRB: after any lost connection, crash, quit or refused load, a save that both players can confirm is still
// there to continue, and the newest such save comes first. Two stores, production codecs, only production lines on the wire.
public static partial class PairTests
{
    private static PairSummary Floor(string level) => Summary with { Level = level };

    private static void HostSaves(Duo link, byte world, PairSummary floor, bool answered = true)
    {
        link.Left.Save([world],floor,Hero(A,1,world));
        link.Host.Refresh();
        if (answered) link.Drain(); else link.Left.Flush();
    }

    private static void SaveAlone(Duo link, byte world, PairSummary floor)
    {
        link.Left.Save([world],floor,Hero(A,1,world)); link.Left.Flush();
    }

    // The lobby after a reconnect. Neither PC still has the old native world.
    private static Duo Meet(Fixture f)
    {
        var lobby = new Duo(f,A,B,capture:false);
        lobby.Drain(); lobby.Host.Refresh(); lobby.Client.Refresh(); lobby.Drain();
        return lobby;
    }

    private static byte WaitingWorld(PairSession s) => s.Store.Waiting() is { } w ? w.Files[PairStore.World][0] : (byte)0;
    private static byte HeadWorld(PairSession s) => s.Store.Head!.Files[PairStore.World][0];
    private static int GuestCells(PairSession s) => HeroRecord.Read(s.Store.Head!.Files[B.HeroFile],B).Fields!.Cells;

    private static void ReadyWith(Duo lobby, byte world, int guestCells, string what)
    {
        lobby.Synced();
        Equal(world,HeadWorld(lobby.Left),what+": the pair continues from this save");
        Equal(guestCells,GuestCells(lobby.Left),what+": with the guest's own record");
        True(!lobby.Left.HasPending && lobby.Left.CanContinue(out _) && lobby.Right.CanContinue(out _),what+": Continue is available");
    }

    // C11: the question for the newest save must not destroy the guest's answer for the one before it.
    public static void TestPairEarlierAnswerSurvivesNewerQuestion(TestContext ctx)
    {
        foreach (bool first in new[]{false,true})
        {
            using var f = new Fixture(ctx);
            if (!first) Seed(f,A,B,3);
            using (var link = new Duo(f,A,B))
            {
                link.Synced(); link.Host.Play(!first); link.Drain();
                HostSaves(link,11,Summary);
                link.Left.PeerDisconnected(); link.Right.PeerDisconnected();
                SaveAlone(link,12,Summary);
            }
            using var lobby = Meet(f);
            string what = first ? "first run" : "with HEAD";
            True(Unattested(lobby.Host.View) && WaitingWorld(lobby.Left) == 12,what+": the guest has no record for the newest save");
            KeepAside(lobby.Host); lobby.Drain();
            ReadyWith(lobby,11,28,what);
            Equal(1,KeptAside(lobby.Left.Store).Count,what+": only the newest save was kept aside");
            var folder = Path.Combine(lobby.Right.Store.Root,"quarantine");
            True(!Directory.Exists(folder) || !Directory.EnumerateFiles(folder,"local-confirmation-*").Any(),what+": no intact answer was quarantined");
        }
    }

    // The host plays on alone. His later floors were never seen by the partner and must not push the confirmable save out.
    public static void TestPairLoneSavesKeepTheConfirmableOne(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using (var link = new Duo(f,A,B))
        {
            link.Synced(); link.Host.Play(true); link.Drain();
            HostSaves(link,11,Floor("Sewers"));
            link.Left.PeerDisconnected(); link.Right.PeerDisconnected();
            SaveAlone(link,12,Floor("Sewers"));
            for (byte n = 13; n < 18; n++) SaveAlone(link,n,Floor("Floor"+n));
            True(Directory.GetDirectories(Path.Combine(link.Left.Store.Root,"drafts")).Length <= 3,"lone saves do not pile up");
        }
        using var lobby = Meet(f);
        Equal((byte)17,WaitingWorld(lobby.Left),"the newest save is asked for first");
        True(lobby.Host.View is { AsideStep: 1, AsideSteps: 3 } && lobby.Client.View.AsideSteps == 0,"the host's page counts the saves that he may be asked for");
        KeepAside(lobby.Host); lobby.Drain();
        Equal((byte)12,WaitingWorld(lobby.Left),"then the last one of the floor both stood on");
        True(lobby.Host.View is { AsideStep: 2, AsideSteps: 3 },"and it moves on with every press");
        KeepAside(lobby.Host); lobby.Drain();
        True(lobby.Host.View is { AsideStep: 0, AsideSteps: 0 },"until nothing is left to keep aside");
        ReadyWith(lobby,11,28,"then the one the guest has answered");
        True(!File.Exists(Path.Combine(lobby.Left.Store.Root,"PREVIOUS")) && !File.Exists(Path.Combine(lobby.Left.Store.Root,"ANSWERED")) &&
            Directory.GetDirectories(Path.Combine(lobby.Left.Store.Root,"drafts")).Length == 0,"nothing of the settled saves is left");
    }

    // Still connected, but the guest is gone before he could answer the last two questions.
    public static void TestPairUnansweredSavesKeepTheAnsweredOne(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using (var link = new Duo(f,A,B))
        {
            link.Synced(); link.Host.Play(true); link.Drain();
            HostSaves(link,11,Floor("Sewers"));
            HostSaves(link,12,Floor("Ossuary"),answered:false);
            HostSaves(link,13,Floor("Ossuary"),answered:false);
        }
        using var lobby = Meet(f);
        foreach (byte n in new byte[]{13,12})
        {
            Equal(n,WaitingWorld(lobby.Left),"unanswered save asked for");
            KeepAside(lobby.Host); lobby.Drain();
        }
        ReadyWith(lobby,11,28,"the answered save outlived two unanswered ones");
    }

    // The guest answers three saves in a row, the host then goes back past two of them.
    public static void TestPairKeepsAnAnswerPerWaitingSave(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        string root;
        using (var link = new Duo(f,A,B))
        {
            link.Synced(); link.Host.Play(true); link.Drain();
            for (byte n = 11; n < 16; n++) HostSaves(link,n,Floor("Floor"+n));
            root = link.Right.Store.Root;
            Equal(3,Directory.GetFiles(root,"local-confirmation*.json").Length,"one answer for each save the host can still hold");
        }
        // Beta 1.2 reads exactly this file and this shape.
        using (var latest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root,"local-confirmation.json"))))
            True(PairFiles.IsHash(latest.RootElement.GetProperty("Draft").GetString()) &&
                latest.RootElement.GetProperty("Hero").GetProperty("Fields").GetProperty("Cells").GetInt32() == 28,"the newest answer keeps the shipped name and shape");
        using var lobby = Meet(f);
        ReadyWith(lobby,15,28,"the newest save is confirmed from the stored answer");
    }

    // A restart hold waits for the answer to be stored. The answer to a published save is replaced without extra renames.
    public static void TestPairPublishedAnswerIsReplaced(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using var link = new Duo(f,A,B);
        link.Synced();
        for (byte n = 11; n < 15; n++)
        {
            HostSaves(link,n,Summary);
            Equal(n,HeadWorld(link.Right),"published on both PCs");
            Equal(1,Directory.GetFiles(link.Right.Store.Root,"local-confirmation*.json").Length,"answers kept after publication");
        }
    }

    // C13: the connection broke, the host saved the floor later. The guest's hero from the drop confirms it.
    public static void TestPairDepartureAnswersTheLastFloor(TestContext ctx)
    {
        foreach (bool playedOn in new[]{false,true})
        {
            using var f = new Fixture(ctx);
            Seed(f,A,B,3);
            using (var link = new Duo(f,A,B))
            {
                link.Synced(); link.Host.Play(true); link.Drain(); EnterWorld(link.Right);
                HostSaves(link,11,Floor("Sewers"));
                LeaveFloor(link.Right,Floor("Sewers"),Hero(B,9,99));
                link.Left.PeerDisconnected(); link.Right.PeerDisconnected();
                SaveAlone(link,12,Floor("Sewers"));
                if (playedOn) for (byte n = 13; n < 16; n++) SaveAlone(link,n,Floor("Floor"+n));
            }
            using var lobby = Meet(f);
            if (playedOn)
            {
                True(Unattested(lobby.Host.View) && WaitingWorld(lobby.Left) == 15,"a floor the guest never saw stays unconfirmed");
                KeepAside(lobby.Host); lobby.Drain();
            }
            ReadyWith(lobby,12,99,playedOn ? "after the host's later floors" : "host Save and Quit after the drop");
        }
    }

    public static void TestPairDepartureAnswersOnlyItsOwnFloor(TestContext ctx)
    {
        foreach (var other in new[]{"level","seed","run","mode","torn","world started"})
        {
            using var f = new Fixture(ctx);
            Seed(f,A,B,3);
            string root;
            var saved = Floor("Sewers");
            using (var link = new Duo(f,A,B))
            {
                link.Synced(); link.Host.Play(true); link.Drain();
                LeaveFloor(link.Right,other switch {
                    "level" => saved with { Level = "Ossuary" }, "seed" => saved with { Seed = 1 }, "run" => saved with { Run = 99 }, _ => saved },
                    Hero(B,9,99));
                if (other == "world started") EnterWorld(link.Right);
                root = link.Right.Store.Root;
                link.Left.PeerDisconnected(); link.Right.PeerDisconnected();
                if (other != "mode") SaveAlone(link,12,saved);
                else { link.Left.Save([12],saved with { CoopMode = 1 },Hero(A,1,12),loot:new(1,3,12),proof:new(Guid.NewGuid(),PairFiles.Hash(Hero(B,9,99).Encode()))); link.Left.Flush(); }
            }
            var path = Path.Combine(root,"local-departure.json");
            if (other == "torn") File.WriteAllBytes(path,new byte[new FileInfo(path).Length]);
            using var lobby = Meet(f);
            True(Unattested(lobby.Host.View) && lobby.Left.HasPending && lobby.Client.View.Status != PairCopy.Error,other+": the record does not match");
            Equal(other == "torn" ? 1 : 0,Directory.Exists(Path.Combine(root,"quarantine"))
                ? Directory.GetFiles(Path.Combine(root,"quarantine"),"local-departure-*").Length : 0,other+": only a torn record is quarantined");
            KeepAside(lobby.Host); lobby.Synced();
            Equal((byte)3,HeadWorld(lobby.Left),other+": the last confirmed save stays available");
        }
    }

    // NET13 SAVES2. A Shared Loot guest has read SAVED and leaves, and the line ends before ASK. The hero of that cut waits on
    // his disk for the question, and for no other one.
    public static void TestPairDepartureAnswersItsOwnLootCut(TestContext ctx)
    {
        foreach (string answer in new[]{ "same", "another cut", "another run" })
        {
            using var f = new Fixture(ctx);
            Seed(f,A,B,3);
            var cut = Guid.NewGuid(); var hero = Hero(B,9,99); var floor = Floor("Sewers");
            using (var link = new Duo(f,A,B))
            {
                link.Synced(); link.Host.Play(true); link.Drain(); EnterWorld(link.Right);
                LeaveCut(link.Right,answer == "another cut" ? Guid.NewGuid() : cut,answer == "another run" ? floor with { Run = 99 } : floor,hero);
                link.Left.PeerDisconnected(); link.Right.PeerDisconnected();
                link.Left.Save([12],floor with { CoopMode = 1 },Hero(A,1,12),loot:new(1,3,12),proof:new(cut,PairFiles.Hash(hero.Encode())));
                link.Left.Flush();
            }

            using var lobby = Meet(f);
            if (answer == "same") { ReadyWith(lobby,12,99,"the save of the cut"); continue; }
            True(Unattested(lobby.Host.View) && lobby.Left.HasPending,answer+": the record does not match");
        }
    }

    // A hero who plays on is no departure. His partner's later save needs what he has done since, and his game crashed
    // with it: the last save that both have stays the one to continue.
    public static void TestPairPlayedOnHeroIsNoDeparture(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using (var link = new Duo(f,A,B))
        {
            link.Synced(); link.Host.Play(true); link.Drain(); EnterWorld(link.Right);
            LeaveFloor(link.Right,Floor("Sewers"),Hero(B,9,99));
            HostSaves(link,12,Floor("Sewers"));
            link.Left.PeerDisconnected(); link.Right.PeerDisconnected();
            SaveAlone(link,17,Floor("Sewers"));
        }
        using var lobby = Meet(f);
        True(Unattested(lobby.Host.View) && WaitingWorld(lobby.Left) == 17,"an older hero must not confirm the newest save");
        KeepAside(lobby.Host); lobby.Drain();
        ReadyWith(lobby,12,28,"the last save both have");
    }

    // The first save on a floor the partner never saw fails once. The last save of the shared floor must survive the retry.
    public static void TestPairFailedLoneSaveKeepsTheSharedFloor(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        using (var link = new Duo(f,A,B))
        {
            link.Synced(); link.Host.Play(true); link.Drain(); EnterWorld(link.Right);
            HostSaves(link,11,Floor("Sewers"));
            LeaveFloor(link.Right,Floor("Sewers"),Hero(B,9,99));
            link.Left.PeerDisconnected(); link.Right.PeerDisconnected();
            SaveAlone(link,12,Floor("Sewers"));
            int refused = 0;
            PairFiles.AfterIo.Value = (_,path) => { if (path.Contains("stage-",StringComparison.Ordinal)) { refused++; throw new IOException("injected"); } };
            try { Reject<IOException>(() => SaveAlone(link,13,Floor("Ossuary"))); }
            finally { PairFiles.AfterIo.Value = null; }
            True(refused > 0,"the first lone save failed");
            for (byte n = 14; n < 17; n++) SaveAlone(link,n,Floor("Ossuary"));
        }
        using var lobby = Meet(f);
        Equal((byte)16,WaitingWorld(lobby.Left),"the newest save is asked for first");
        KeepAside(lobby.Host); lobby.Drain();
        ReadyWith(lobby,12,99,"the last save of the shared floor");
    }

    // PREVIOUS and ANSWERED are not written ahead: a power loss can leave them empty or blank. They only offer an older
    // save, so neither the next save, a confirmation nor keeping a save aside may stop there.
    public static void TestPairTornEarlierPointers(TestContext ctx)
    {
        foreach (var bytes in new[]{ new byte[0], new byte[64] })
        foreach (var next in new[]{ "save", "confirmation", "aside" })
        {
            string what = next+" after "+bytes.Length+" bytes";
            using var f = new Fixture(ctx);
            Seed(f,A,B,3);
            using (var link = new Duo(f,A,B))
            {
                link.Synced(); link.Host.Play(true); link.Drain();
                HostSaves(link,11,Summary); HostSaves(link,12,Summary);
                if (next == "aside") { link.Left.PeerDisconnected(); link.Right.PeerDisconnected(); SaveAlone(link,13,Summary); }
                foreach (var name in new[]{ "PREVIOUS", "ANSWERED" })
                {
                    var path = Path.Combine(link.Left.Store.Root,name);
                    True(File.Exists(path),name+" was in use");
                    File.WriteAllBytes(path,bytes);
                }
                if (next == "save") { HostSaves(link,14,Summary); HostSaves(link,15,Summary,answered:false); }
            }
            using var lobby = Meet(f);
            if (next != "confirmation") { KeepAside(lobby.Host); lobby.Drain(); }
            if (next == "aside") { lobby.Synced(); Equal((byte)3,HeadWorld(lobby.Left),what+": HEAD"); }
            else ReadyWith(lobby,next == "save" ? (byte)14 : (byte)12,28,what);
            lobby.Host.Play(true); lobby.Drain();
            HostSaves(lobby,21,Summary); HostSaves(lobby,22,Summary);
            Equal((byte)22,WaitingWorld(lobby.Left),what+": later saves are written");
        }
    }

    // The two PCs' clocks can differ by hours. A refused save counts until the next confirmed one, not until the host's
    // clock has passed the guest's.
    public static void TestPairRefusalEndsWithTheNextSave(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        PairSummary At(int day) => Summary with { SavedUtc = DateTimeOffset.UnixEpoch.AddDays(day).ToString("O") };
        using (var link = new Duo(f,A,B))
        {
            link.Synced(); link.Right.Store.RememberRefusal();
            link.Host.Play(true); link.Drain(); EnterWorld(link.Right);
            True(link.Right.Store.RefusedAfter(link.Right.Store.Head!.Manifest),"nothing has been saved since the refusal");
            HostSaves(link,11,At(1)); link.Open("restart-1"); link.Drain(); link.Close();
            Equal((byte)11,HeadWorld(link.Right),"a later save is confirmed");
            True(!link.Right.Store.RefusedAfter(link.Right.Store.Head!.Manifest),"it makes up for the refused one");
        }
        using var cold = f.Store(B.Value[4..],B,A);
        True(!cold.RefusedAfter(cold.Head!.Manifest),"also after a restart of the game");
    }

    // A damaged newest draft on the disk does not hide the confirmable one before it, with or without a HEAD.
    public static void TestPairDamagedNewestSaveOffersTheAnsweredOne(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        Seed(f,A,B,3);
        string drafts;
        using (var link = new Duo(f,A,B))
        {
            link.Synced(); link.Host.Play(true); link.Drain();
            HostSaves(link,11,Summary);
            link.Left.PeerDisconnected(); link.Right.PeerDisconnected();
            SaveAlone(link,12,Summary);
            drafts = Path.Combine(link.Left.Store.Root,"drafts",link.Left.Store.Waiting()!.Hash,PairStore.World);
        }
        File.WriteAllBytes(drafts,[99]);
        using var lobby = Meet(f);
        ReadyWith(lobby,11,28,"damaged newest save");
    }

    // C12 safety net: both PCs hold an intact HEAD that one of them can never load.
    public static void TestPairRefusedHeadOffersEarlierSave(TestContext ctx)
    {
        using var f = new Fixture(ctx);
        void Generation(byte n, string world = "", int run = 4)
        {
            using var a = f.Store(A.Value[4..],A,B); using var b = f.Store(B.Value[4..],B,A);
            var made = a.Commit(world == "" ? Coop : world,true,Summary with { Run = run, SavedUtc = DateTimeOffset.UnixEpoch.AddDays(n).ToString("O") },new() {
                [PairStore.World] = [n], [A.HeroFile] = Hero(A,n,n).Encode(), [B.HeroFile] = Hero(B,n,n+100).Encode() });
            Copy(b,made); b.Reconcile(made.Hash);
        }
        void Refused(byte head, bool offered)
        {
            using var link = new Duo(f,A,B); link.Synced();
            Equal(head,HeadWorld(link.Left),"HEAD before this Continue");
            Equal(offered,EarlierOffer(link.Host.View) != null,"earlier save offered before this Continue");
            link.Host.Play(true); link.Drain();
            RefuseLoad(link.Right); RefuseLoad(link.Left);
        }
        Generation(1,new string('9',32)); Generation(2,run:3); Generation(3); Generation(4); Generation(5);
        Refused(5,false); Refused(5,false);
        using (var link = new Duo(f,A,B))
        {
            link.Synced();
            var offer = EarlierOffer(link.Host.View);
            True(offer?.Generation == 4 && EarlierOffer(link.Client.View)?.Generation == 4,"after two refusals both panels name the save before it");
            var refused = link.Left.Revision;
            StepBack(link.Client); link.Synced(); Equal(refused,link.Left.Revision,"only the host goes back");
            StepBack(link.Host); link.Synced();
            Equal((byte)4,HeadWorld(link.Right),"both PCs hold the earlier save again");
            Equal(104,GuestCells(link.Right),"with both personal records");
            True(link.Right.Store.Head!.Manifest.Parent == refused && link.Right.Store.HasObject(refused!),"the refused save stays in the history");
            True(EarlierOffer(link.Host.View) == null && link.Left.CanContinue(out _) && link.Right.CanContinue(out _),"Continue is available");
            link.Host.Play(true); link.Drain(); Equal(1,link.Launches,"and launches");
            PartnerArrives(link.Left); PartnerArrives(link.Right);
        }
        Refused(4,false); Refused(4,false);
        using (var link = new Duo(f,A,B))
        {
            link.Synced(); Equal(3L,EarlierOffer(link.Host.View)?.Generation,"the refused saves are skipped");
            StepBack(link.Host); link.Synced(); Equal((byte)3,HeadWorld(link.Right),"one more step");
        }
        Refused(3,false); Refused(3,false);
        using (var link = new Duo(f,A,B))
        {
            link.Synced();
            True(EarlierOffer(link.Host.View) == null,"an earlier run of the pair is never offered");
            StepBack(link.Host); link.Drain(); Equal((byte)3,HeadWorld(link.Left),"nothing to go back to");
        }
    }

    // NET13 SAVES2. Both players close a game that hangs in the loader, twice. The save is intact on both PCs: it stays, and
    // the host can go back to the one before it, as after two refusals.
    public static void TestPairTwiceInterruptedLoadKeepsTheSave(TestContext ctx)
    {
        foreach (bool resume in new[]{true,false})
        foreach (byte generations in new byte[]{1,2})
        {
            string what = (resume ? "Continue" : "New Game")+" G"+generations;
            using var f = new Fixture(ctx);
            string tip = "";
            using (var a = f.Store(A.Value[4..],A,B)) using (var b = f.Store(B.Value[4..],B,A))
                for (byte n = 1; n <= generations; n++)
                {
                    var made = a.Commit(Coop,true,Summary with { SavedUtc = DateTimeOffset.UnixEpoch.AddDays(n).ToString("O") },new() {
                        [PairStore.World] = [n], [A.HeroFile] = Hero(A,n,n).Encode(), [B.HeroFile] = Hero(B,n,n+100).Encode() });
                    Copy(b,made); b.Reconcile(made.Hash);
                    tip = made.Hash;
                }
            void Interrupted(bool offered)
            {
                using var link = new Duo(f,A,B); link.Synced();
                Equal(tip,link.Left.Revision,what+": the host keeps the verified save");
                Equal(tip,link.Right.Revision,what+": and so does the guest");
                Equal(offered,EarlierOffer(link.Host.View) != null,what+": earlier save offered");
                foreach (var s in new[]{ link.Left, link.Right }) if (resume) s.BeginContinue(); else s.BeginNewGame();
            }
            Interrupted(false); Interrupted(false);
            Interrupted(generations == 2); Interrupted(generations == 2);
            using var lobby = new Duo(f,A,B);
            ReadyWith(lobby,generations,generations+100,what);
            foreach (var s in new[]{ lobby.Left, lobby.Right })
                True(!Directory.EnumerateFiles(Path.Combine(s.Store.Root,"rejected")).Any(),what+": nothing was rejected");
            if (generations == 2)
            {
                StepBack(lobby.Host); lobby.Synced();
                Equal((byte)1,HeadWorld(lobby.Right),what+": both go back together");
                True(lobby.Left.Store.HasObject(tip) && lobby.Right.Store.HasObject(tip),what+": and the save stays in the history");
            }
            lobby.Host.Play(true); lobby.Drain();
            Equal(1,lobby.Launches,what+": the pair can play");
        }
    }

    // Both games load. One of them crashes or is closed in its loader and runs no more code. The other one gets into the
    // world, and all that he learns is the end of the connection.
    private static void LoseOneInTheLoader(Fixture f, bool guest, bool resume, Action<Duo>? before = null)
    {
        using var link = new Duo(f,A,B); link.Synced();
        link.Host.LoadRefused = () => RefuseLoad(link.Left);
        link.Host.Play(resume); link.Drain();
        Equal(1,link.Launches,"both start");
        var (lost,stays) = guest ? (link.Right,link.Left) : (link.Left,link.Right);
        foreach (var s in new[]{ lost, stays }) if (resume) s.BeginContinue(); else s.BeginNewGame();
        if (resume) stays.RestoreLocal(Summary.Seed,stays.Store.Head!.Manifest.Summary.Run,(_,_) => { }); else stays.FinishProfile();
        before?.Invoke(link);
        link.Drain();
        lost.Dispose();
        stays.PeerDisconnected();
    }

    // NET13 SAVES2. Only one of the two games never finishes the load. The offer must stand where it can be taken: with the
    // host, whoever hosts next.
    public static void TestPairOneInterruptedSeatOffersTheWayBack(TestContext ctx)
    {
        foreach (bool guest in new[]{true,false})
        foreach (bool resume in new[]{true,false})
        foreach (bool swapped in new[]{false,true})
        {
            string what = (guest ? "guest" : "host")+" lost in "+(resume ? "Continue" : "New Game")+(swapped ? ", then the other one hosts" : "");
            using var f = new Fixture(ctx);
            string tip = "";
            using (var a = f.Store(A.Value[4..],A,B)) using (var b = f.Store(B.Value[4..],B,A))
                foreach (byte n in new byte[]{1,2}) { var made = Commit(a,n); Copy(b,made); b.Reconcile(made.Hash); tip = made.Hash; }
            LoseOneInTheLoader(f,guest,resume);
            using (var once = new Duo(f,A,B)) { once.Synced(); True(EarlierOffer(once.Host.View) == null && EarlierOffer(once.Client.View) == null,what+": offered after one crash"); }
            LoseOneInTheLoader(f,guest,resume);
            using var lobby = swapped ? new Duo(f,B,A) : new Duo(f,A,B);
            lobby.Synced();
            Equal(tip,lobby.Left.Revision,what+": the verified save stays");
            True(EarlierOffer(lobby.Client.View)?.Generation == 1,what+": the guest reads that the host can go back");
            True(EarlierOffer(lobby.Host.View)?.Generation == 1,what+": but the host has no such button");
            StepBack(lobby.Host); lobby.Synced();
            Equal((byte)1,HeadWorld(lobby.Right),what+": both go back together");
            lobby.Host.Play(true); lobby.Drain();
            Equal(1,lobby.Launches,what+": the pair can play");
        }
    }

    // A connection that ends after the load, a player who has left by himself and a refusal that was told say nothing new
    // about the save.
    public static void TestPairLostLinkAfterTheLoadIsNoInterruption(TestContext ctx)
    {
        foreach (string way in new[]{ "in the world", "left for the title", "the host left first" })
        {
            using var f = new Fixture(ctx);
            using (var a = f.Store(A.Value[4..],A,B)) using (var b = f.Store(B.Value[4..],B,A))
                foreach (byte n in new byte[]{1,2}) { var made = Commit(a,n); Copy(b,made); b.Reconcile(made.Hash); }
            for (int i = 0; i < 3; i++) LoseOneInTheLoader(f,true,true,link => {
                if (way == "in the world") PartnerArrives(link.Left);
                else if (way == "left for the title") link.Client.AtTitle();
                else { link.Host.AtTitle(); link.Drain(); link.Client.AtTitle(); }
                link.Drain(); link.Right.Store.FinishLoad();
            });
            using var lobby = new Duo(f,A,B); lobby.Synced();
            True(EarlierOffer(lobby.Host.View) == null && EarlierOffer(lobby.Client.View) == null,way+": a load that ended was counted");
        }
        // The guest's game refuses the save, says so and is closed: one failed load, not two.
        using var g = new Fixture(ctx);
        using (var a = g.Store(A.Value[4..],A,B)) using (var b = g.Store(B.Value[4..],B,A))
            foreach (byte n in new byte[]{1,2}) { var made = Commit(a,n); Copy(b,made); b.Reconcile(made.Hash); }
        void Refused() => LoseOneInTheLoader(g,true,true,link => { RefuseLoad(link.Right); link.Right.Store.FinishLoad(); link.Client.AtTitle(); });
        Refused();
        using (var once = new Duo(g,A,B)) { once.Synced(); True(EarlierOffer(once.Host.View) == null,"one refusal was counted twice"); }
        Refused();
        using var last = new Duo(g,A,B); last.Synced();
        True(EarlierOffer(last.Host.View) != null && EarlierOffer(last.Client.View) != null,"two refusals are offered as before");
    }

    // NET13 SAVES2. A loader that crashes on this file crashes for a new run too, because New Game reads the same file. So a
    // save without an earlier one of its own run has a way back as well.
    public static void TestPairInterruptedLoadLeadsOutOfTheRun(TestContext ctx)
    {
        foreach (string head in new[]{ "first save of the run", "first save after another run", "no run" })
        {
            using var f = new Fixture(ctx);
            using (var a = f.Store(A.Value[4..],A,B)) using (var b = f.Store(B.Value[4..],B,A))
            {
                void Generation(byte n, bool hasRun, int run)
                {
                    byte[] Own(PlayerId id) => hasRun ? Hero(id,n,n).Encode() : (HeroRecord.Starter(id) with { Profile = new(n,0,0,null,"PrisonerDefault","BaseFlame") }).Encode();
                    var made = a.Commit(Coop,hasRun,Summary with { Run = run, Level = hasRun ? Summary.Level : "" },new() {
                        [PairStore.World] = [n], [A.HeroFile] = Own(A), [B.HeroFile] = Own(B) });
                    Copy(b,made); b.Reconcile(made.Hash);
                }
                Generation(1,head != "first save of the run",3); Generation(2,head != "no run",4);
            }
            bool resume = head != "no run";
            for (int i = 0; i < 2; i++) LoseOneInTheLoader(f,true,resume);
            using (var lobby = new Duo(f,A,B))
            {
                lobby.Synced(); Equal((byte)2,HeadWorld(lobby.Left),head+": the verified save stays");
                True(EarlierOffer(lobby.Host.View)?.Generation == 1,head+": and there is no way out of the crash");
                StepBack(lobby.Host); lobby.Synced();
                True(HeadWorld(lobby.Right) == 1 && lobby.Right.Store.Head!.Manifest.HasRun == (head != "first save of the run"),head+": both hold the save before it");
                lobby.Host.Play(false); lobby.Drain();
                Equal(1,lobby.Launches,head+": and can play from there");
            }
            for (int i = 0; i < 2; i++) LoseOneInTheLoader(f,true,false);
            using var end = new Duo(f,A,B); end.Synced();
            True(EarlierOffer(end.Host.View) == null,head+": the save that crashed before is not offered again");
        }
    }

    // NET13 SAVES2. The question has come, but the answer cannot be written. The hero of the cut must not go with it.
    public static void TestPairFailedAnswerKeepsTheFrozenHero(TestContext ctx)
    {
        foreach (bool late in new[]{ false, true }) // he has left before the question came, but is not at the title yet
        {
            using var f = new Fixture(ctx);
            Seed(f,A,B,3);
            var cut = Guid.NewGuid(); var floor = Floor("Sewers") with { CoopMode = 1 };
            using (var link = new Duo(f,A,B))
            {
                link.Synced(); link.Host.Play(true); link.Drain(); EnterWorld(link.Right);
                void HostSavesCut(byte world, Guid id, HeroRecord hero) => link.Left.Save([world],floor,Hero(A,1,world),loot:new(1,3,world),
                    proof:new(id,link.Right.FreezeHero(id,floor.Seed,floor.Run,hero)));
                HostSavesCut(11,Guid.NewGuid(),Hero(B,8,88)); link.Host.Refresh(); link.Drain();
                HostSavesCut(12,cut,Hero(B,9,99));
                if (late) True(LeaveFrozen(link.Right,cut),"no hero to store");
                // A backup reads his last answer in this moment, so nothing can take the place of that file.
                using (new FileStream(Path.Combine(link.Right.Store.Root,"local-confirmation.json"),FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    link.Host.Refresh();
                    Reject<IOException>(link.Drain);
                }
                True(link.Right.AnsweredLootCut != cut,"an answer that is on no disk passes for one");
                True(late || LeaveFrozen(link.Right,cut),"the hero of the cut is on no disk and in no memory");
            }
            using var lobby = Meet(f);
            ReadyWith(lobby,12,99,"the next start of the game answers, left before the question="+late);
        }
    }

    // NET13 SAVES2. The power fails while a damaged save is being retired: its ticket is rejected, its folder still in place.
    // The partner holds the good copy, and this PC must ask him for it.
    public static void TestPairInterruptedQuarantineTakesThePartnersCopy(TestContext ctx)
    {
        foreach (string part in new[]{ PairStore.World, "manifest.json" })
        foreach (bool only in new[]{ true, false })
        {
            string what = part+(only ? ", the only save" : ", with an earlier save");
            using var f = new Fixture(ctx);
            PairRevision last;
            using (var a = f.Store(A.Value[4..],A,B)) using (var b = f.Store(B.Value[4..],B,A))
            {
                if (!only) { var first = Commit(a,1); Copy(b,first); b.Reconcile(first.Hash); }
                last = Commit(a,2); Copy(b,last); b.Reconcile(last.Hash);
                File.WriteAllBytes(Path.Combine(b.Root,"generations",last.Hash,part),[99]);
            }
            PairFiles.AfterMove.Value = (_,to) => { if (Path.GetFileName(Path.GetDirectoryName(to)) == "rejected") throw new InterruptedWrite(); };
            try { f.Store(B.Value[4..],B,A).Dispose(); throw new TestFailure(what+": the retirement was not interrupted"); }
            catch (InterruptedWrite) { }
            finally { PairFiles.AfterMove.Value = null; }
            using var link = new Duo(f,A,B);
            ReadyWith(link,2,22,what);
            True(link.Right.Revision == last.Hash && Directory.GetDirectories(Path.Combine(link.Right.Store.Root,"quarantine"),last.Hash+"-*").Length == 1,
                what+": the partner's copy is used and the damaged one kept aside");
            link.Host.Play(true); link.Drain();
            Equal(1,link.Launches,what+": the pair can play");
        }
    }

    // The way back only helps. An older generation that cannot be read may shorten it, never stop the exchange.
    public static void TestPairUnreadableAncestorKeepsTheExchange(TestContext ctx)
    {
        foreach (int damaged in new[]{ 3, 2 })
        foreach (var bytes in new[]{ new byte[0], new byte[300] })
        {
            using var f = new Fixture(ctx);
            var chain = new List<PairRevision>();
            using (var a = f.Store(A.Value[4..],A,B)) using (var b = f.Store(B.Value[4..],B,A))
            {
                for (byte n = 1; n < 6; n++)
                {
                    chain.Add(a.Commit(Coop,true,Summary with { SavedUtc = DateTimeOffset.UnixEpoch.AddDays(n).ToString("O") },new() {
                        [PairStore.World] = [n], [A.HeroFile] = Hero(A,n,n).Encode(), [B.HeroFile] = Hero(B,n,n+100).Encode() }));
                    Copy(b,chain[^1]); b.Reconcile(chain[^1].Hash);
                }
                foreach (var s in new[]{ a, b })
                {
                    s.RememberLoadRefusal(); s.RememberLoadRefusal();
                    File.WriteAllBytes(Path.Combine(s.Root,"generations",chain[damaged-1].Hash,"manifest.json"),bytes);
                }
            }
            string what = "generation "+damaged+" damaged";
            using var link = new Duo(f,A,B);
            ReadyWith(link,5,105,what);
            Equal(4L,EarlierOffer(link.Host.View)?.Generation,what+": the readable save before HEAD is still offered");
            link.Host.Play(true); link.Drain();
            Equal(1,link.Launches,what+": and the pair can play");
        }
    }

    // A crash at any disk step of the next lone save: the pointers still lead to the answered save.
    public static void TestPairInterruptedSaveKeepsTheAnsweredOne(TestContext ctx)
    {
        int steps = 0;
        for (int cut = 0; cut <= steps; cut++)
        {
            using var f = new Fixture(ctx);
            Seed(f,A,B,3);
            var hash = new Dictionary<byte,string>();
            string Save(PairStore s, byte n, string? answered, bool alone) => hash[n] = s.SaveDraft(Coop,true,Floor("Floor"+n),
                new() { [PairStore.World] = [n], [A.HeroFile] = Hero(A,1,n).Encode() },[],null,answered,alone).Hash;
            using (var s = f.Store(A.Value[4..],A,B))
            {
                Save(s,11,null,false); Save(s,12,hash[11],false); Save(s,13,hash[11],true);
                int visited = 0;
                PairFiles.AfterIo.Value = (_,_) => { if (++visited == cut) throw new InterruptedWrite(); };
                try { Save(s,14,hash[11],true); Equal(0,cut,"cut reached"); steps = visited; }
                catch (InterruptedWrite) when (cut != 0) { }
                finally { PairFiles.AfterIo.Value = null; }
            }
            using var cold = f.Store(A.Value[4..],A,B);
            var offered = new List<byte>();
            for (var draft = cold.Waiting(); draft != null; draft = cold.SetAside(draft.Hash)) offered.Add(draft.Files[PairStore.World][0]);
            True(offered[0] is 13 or 14 && offered.Contains(12) && offered[^1] == 11,$"cut {cut}: offered {string.Join(",",offered)}");
        }
        ctx.Note("cuts="+steps);
    }

    // A crash at any disk step of the next answer: the answers for the saves before it stay readable.
    public static void TestPairInterruptedAnswerKeepsEarlierOnes(TestContext ctx)
    {
        int steps = 0;
        for (int cut = 0; cut <= steps; cut++)
        {
            using var f = new Fixture(ctx);
            Seed(f,A,B,3);
            string root; var drafts = new List<string>();
            using (var link = new Duo(f,A,B))
            {
                link.Synced(); link.Host.Play(true); link.Drain(); root = link.Right.Store.Root;
                for (byte n = 11; n < 15; n++)
                {
                    int visited = 0;
                    if (n == 14) PairFiles.AfterIo.Value = (_,path) => {
                        if (path.Contains("local-confirmation",StringComparison.Ordinal) && ++visited == cut) throw new InterruptedWrite(); };
                    try { HostSaves(link,n,Floor("Floor"+n)); if (n == 14) { Equal(0,cut,"cut reached"); steps = visited; } }
                    catch (InterruptedWrite) when (n == 14 && cut != 0) { }
                    finally { PairFiles.AfterIo.Value = null; }
                    drafts.Add(link.Left.Store.Waiting()!.Hash);
                }
            }
            var kept = Directory.GetFiles(root,"local-confirmation*.json").Select(path => {
                using var json = JsonDocument.Parse(File.ReadAllBytes(path));
                return json.RootElement.GetProperty("Draft").GetString()!;
            }).ToArray();
            True(kept.Contains(drafts[2]) && kept.Contains(drafts[1]),$"cut {cut}: the two answers before the interrupted one");
        }
        ctx.Note("cuts="+steps);
    }
}
