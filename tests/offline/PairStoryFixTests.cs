using System.Text.Json;
using TwinCells.Pairs;
using TwinCells.Story;
using static TwinCells.Tests.Offline.StoryDiskFixture;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static partial class PairTests
{
    private static string StoryReceipt(PairStore s,string hash) =>
        Path.Combine(s.Root,"story-receipts-v2",s.Identity.Local.HeroFile[..^5],hash+".receipt");

    private static void AnswerStory(PairSession s,PairStoryLane peer)
    {
        var q=s.Confirmation()!;
        s.ConfirmPeer(s.Players.Peer,q.World,q.Summary.Run,q.Summary.Seed,q.Challenge,
            new PairPersonalAnswer(Hero(s.Players.Peer,8,28),peer).Encode());
        s.Flush();
    }

    public static void TestPairStoryFirstReceiptOnArmedContinue(TestContext ctx)
    {
        static StoryFact[] Vine(StoryPlayer player)
        {
            var commit=PairAward(player);
            return [commit with {Id=commit.Id with {Kind=StoryKind.Permit},Revision=0,Effects=Empty},commit];
        }
        foreach (int mask in new[]{1,2,3})
        {
            using var f=new Fixture(ctx);
            OldStoryPair(f);
            string tip;
            using (var wire=new Cable(f,A,B,Codec))
            {
                wire.Synced(); wire.Host.Play(true); wire.Drain();
                wire.Left.Save(StoryWorld,Summary,Hero(A,7,27)); wire.Left.Flush(); OpenStoryWindow(wire);
                tip=wire.Left.Revision!;
                foreach (var s in new[]{wire.Left,wire.Right})
                {
                    s.BeginContinue();
                    Equal(tip,File.ReadAllText(Path.Combine(s.Store.Root,"loading-v2")),"ordinary Continue armed the actual G2 marker");
                    var writer=new PairStoryStore(s.Store,Coop,Codec);
                    var cursor=StoryCursor.Empty;
                    foreach (var fact in Vine(writer.Player)) cursor=writer.Append(cursor,fact);
                    if ((mask&(s.Host?1:2))==0) RestoreMatrixHero(s,s.Players.Local);
                }
            }
            foreach (var (id,other) in new[]{(A,B),(B,A)})
            {
                using var cold=new PairSession(f.Store(id.Value[4..],id,other),id==A,Codec);
                Equal(tip,cold.Revision,"cold recovery kept the marked receipt anchor before meeting the peer");
                var writer=new PairStoryStore(cold.Store,Coop,Codec);
                var cut=writer.Checkpoint();
                Equal(StoryCursor.Empty,cut.Saved,"ordinary G2");
                Equal(MatrixCursor(Vine(writer.Player)),cut.Durable,"both Vine facts still durable");
                Equal(3,Codec.Inspect(cold.Content(PairStore.World)!).Profile.Items,"cold Vine Rune");
                cold.Reconcile(tip); cold.AcceptPlay(tip,Coop,true); cold.BeginContinue(); RestoreMatrixHero(cold,id);
            }
            using var joined=new Cable(f,A,B,Codec);
            StoryPlay(joined);
            joined.Left.Save(StoryWorld,Summary,Hero(A,7,27)); joined.Left.Flush(); OpenStoryWindow(joined);
            foreach (var s in new[]{joined.Left,joined.Right})
            {
                Equal(tip,s.Store.Head!.Manifest.Parent,"first story child of G2");
                var writer=new PairStoryStore(s.Store,Coop,Codec);
                var cut=writer.Checkpoint();
                Equal(MatrixCursor(Vine(writer.Player)),cut.Saved,"both facts confirmed"); Equal(cut.Durable,cut.Saved,"no duplicate reward");
                Equal(3,Codec.Inspect(s.Content(PairStore.World)!).Profile.Items,"confirmed Vine Rune on both PCs");
            }
        }
    }

    public static void TestPairStoryLosingReceiptsDoNotProtectOrdinaryLoad(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var merged=MatrixSeed(f,StoryVote.Peer,true);
        using (var stale=f.Store(A.Value[4..],A,B))
        {
            // A load marker addresses the generation that began that load.
            File.WriteAllText(Path.Combine(stale.Root,"loading"),merged.Manifest.Parent!);
        }
        using (var losing=f.Store(A.Value[4..],A,B))
        {
            Equal(merged.Hash,losing.Head!.Hash,"stale marker kept the newer HEAD");
            True(losing.HasObject(merged.Manifest.Parent!),"stale marker preserved the fork anchoring the original receipts");
            True(losing.HasLocalStory && File.Exists(StoryReceipt(losing,merged.Hash)),"losing PC holds a sealed carry");
            losing.ArmLoad();
            Equal(merged.Hash,File.ReadAllText(Path.Combine(losing.Root,"loading-v2")),"empty carry retains ordinary PAIR load policy");
        }
        using (var retry=f.Store(A.Value[4..],A,B))
        {
            Equal(merged.Hash,retry.Head!.Hash,"ordinary interrupted load has one retry");
            retry.ArmLoad();
        }
        using var cold=f.Store(A.Value[4..],A,B);
        Equal(merged.Hash,cold.Head!.Hash,"a second interrupted load keeps the verified checkpoint");
        True(!File.Exists(Path.Combine(cold.Root,"loading-v2")),"the marker is used up");
        // The journal of this branch is empty. The merge repeats the bytes of the voted tip, so the way back leads behind it.
        var back=cold.EarlierRun()?.Manifest;
        True(back!=null && back.Generation<merged.Manifest.Generation-1,"an empty journal takes away the way back, offered "+back?.Generation);
        True(cold.StepBack() && cold.Head!.Manifest.Parent==merged.Hash && cold.Head.Files[PairStore.World].AsSpan().SequenceEqual(
            cold.Read(cold.SelectedStoryBranch(merged.Hash,followVotes:true).ElementAt(2)!).Files[PairStore.World]),"and it can be taken");
        True(File.Exists(StoryReceipt(cold,merged.Manifest.Parent!)),"original losing branch receipt retained at its own address");
    }

    public static void TestPairStoryIgnoresRetiredComponentsAndReceipts(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        foreach (bool hidden in new[]{false,true})
        {
            string pc=hidden ? "compact-descriptor" : "listed-file";
            string root,tip;
            using (var seed=f.Store(pc,A,B))
            {
                var files=FormatFiles(); files[PairStore.World]=StoryWorld;
                var ordinary=seed.Commit(Coop,true,Summary,files);
                var old=new PairFile(PairStore.PreviewStory,12,new string('a',64));
                var manifest=ordinary.Manifest with {Parent=ordinary.Hash,Generation=2,
                    Files=hidden ? ordinary.Manifest.Files : [..ordinary.Manifest.Files,old],
                    Extensions=hidden ? null : [new(PairExtensionKind.Story,1)],CompactStory=hidden ? old : null};
                var header=JsonSerializer.SerializeToUtf8Bytes(manifest);
                tip=PairFiles.Hash(header);
                seed.Import(tip,header,files); seed.Reconcile(tip);
                root=seed.Root;
                // An unreadable optional preview and old-format pending journal
                // must never veto the ordinary, independently authenticated save.
                File.WriteAllText(Path.Combine(root,"generations",tip,old.Name),"retired");
                var dir=Directory.CreateDirectory(Path.Combine(root,"story-receipts",A.HeroFile[..^5]));
                File.WriteAllText(Path.Combine(dir.FullName,tip+".receipt"),"retired journal");
            }
            string[] Tree()=>Directory.GetFiles(root,"*",SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                .Select(p=>Path.GetRelativePath(root,p)+" "+PairFiles.Hash(File.ReadAllBytes(p))).ToArray();
            var before=Tree();
            using (var ordinary=new PairSession(f.Store(pc,A,B),true,Codec))
            {
                Equal(tip,ordinary.Revision,"preview retained its ticket");
                True(!ordinary.Store.HasLocalStory && PairStoryData.From(ordinary.Store.Head)==null &&
                    ordinary.Content(PairStore.World)!.SequenceEqual(StoryWorld),"ordinary checkpoint");
                True(ordinary.StoryBarrier() && !ordinary.StoryPending,"old receipts have no effect");
            }
            True(before.SequenceEqual(Tree()),"cold open conserved every byte including HEAD");
            using var next=new PairSession(f.Store(pc,A,B),true,Codec);
            next.Reconcile(tip); next.AcceptPlay(tip,Coop,true);
            var rec=next.BindStory(next.StoryStorage(Coop,2)!)!;
            var first=PairAward(rec.Player);
            rec.Enqueue(first);
            next.Save(StoryWorld,Summary,Hero(A,7,27)); next.Flush();
            var other=PairStoryLane.Empty(next.Players,B);
            AnswerStory(next,other with {Facts=[PairAward(other.Player)]});
            True(next.Store.Head!.Manifest.Parent==tip && rec.Checkpoint().Saved.Number==1,
                "first r5 fact confirmed from the ordinary checkpoint");
        }
    }

    public static void TestPairStoryRetiredConfirmationCache(TestContext ctx)
    {
        foreach (bool withStory in new[]{false,true})
        {
            using var f=new Fixture(ctx);
            OldStoryPair(f);
            using var cable=new Cable(f,A,B,Codec);
            if (withStory)
            {
                var (a,b)=StoryPlay(cable);
                a.Enqueue(PairAward(a.Player)); b.Enqueue(PairAward(b.Player));
            }
            else { cable.Synced(); cable.Host.Play(true); cable.Drain(); }
            cable.Left.Save(StoryWorld,Summary,Hero(A,7,27)); cable.Left.Flush();
            var q=cable.Left.Confirmation()!;
            // The retired summary omitted Replay. On an ordinary waiting
            // draft the matching cached hero remains the only original witness.
            var draft=withStory ? new string('b',64) : q.Draft;
            var lane=PairStoryLane.Empty(cable.Right.Players,B);
            lane=lane with {Facts=Enumerable.Range(1,8).Select(i=>PairAward(lane.Player,i)).ToArray()};
            var json=JsonSerializer.SerializeToNode(lane.Compact())!;
            json["Base"]!.AsObject().Remove("Replay");
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new {Draft=draft,Hero=Hero(B,8,81),Story=json});
            File.WriteAllBytes(Path.Combine(cable.Right.Store.Root,"local-confirmation.json"),bytes);
            OpenStoryWindow(cable);
            var tip=cable.Left.Store.Head!;
            Equal(withStory ? 28 : 81,HeroRecord.Read(tip.Files[B.HeroFile],B).Fields!.Cells,"correct personal witness");
            Equal(withStory ? 1L : 0L,PairStoryData.From(tip)?.Lane(B).Count ?? 0L,"selected format");
        }
    }

    public static void TestPairStoryColdContinueWhileDiskStillFull(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var plain=OldStoryPair(f);
        PairRevision tip;
        using (var seed=f.Store(A.Value[4..],A,B))
        {
            var files=new Dictionary<string,byte[]>(plain.Files);
            var lanes=new[]{A,B}.Select(id=>PairStoryLane.Empty(seed.Identity,id))
                .Select(l=>l with {Facts=[PairAward(l.Player)]}).ToArray();
            files[PairStore.Story]=PairStoryData.Encode(seed.Identity,Coop,Codec.Inspect(StoryWorld),lanes);
            tip=seed.Commit(Coop,true,Summary,files);
        }
        foreach (var (id,other) in new[]{(A,B),(B,A)})
        {
            var pc="offline-"+id.Value[4..];
            using (var seed=f.Store(pc,id,other))
            {
                seed.KeepHeader(plain.Hash,plain.Header);
                Copy(seed,tip); seed.Reconcile(tip.Hash);
            }
            using var cold=new PairSession(f.Store(pc,id,other),id==A,Codec);
            cold.Reconcile(tip.Hash);
            int writes=0;
            cold.Store.Checkpoint=p=>{
                if (p=="before-story-replace") { writes++; throw new IOException("volume full",unchecked((int)0x80070070)); }
            };
            Equal(3,Codec.Inspect(cold.Content(PairStore.World)!).Profile.Items,"native profile while cache cannot be written");
            True(cold.StoryBarrier(),"all authoritative receipts are already durable");
            cold.AcceptPlay(tip.Hash,Coop,true); cold.BeginContinue();
            True(!File.Exists(Path.Combine(cold.Store.Root,"loading-v2")),"Continue on a confirmed story tip needs no writable marker");
            bool restored=false;
            cold.RestoreLocal(Summary.Seed,Summary.Run,(owner,hero)=>{
                Equal(id,owner,"offline restore owner"); Equal(id==A ? 13 : 24,hero.Fields!.Cells,"offline restore cells"); restored=true;
            });
            True(restored && writes>=1 && tip.Hash==cold.Revision,"full volume kept the confirmed world playable");
            var writer=new PairStoryStore(cold.Store,Coop,Codec);
            Reject<IOException>(()=>writer.Checkpoint());
            cold.Store.Checkpoint=null;
            var cut=writer.Checkpoint();
            True(cut.Durable==cut.Saved && cut.Saved.Number==1,"storage witness retries after space returns");
        }
    }

    public static void TestPairStoryRepublishAfterDeniedHeadRename(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var old=OldStoryPair(f);
        using var s=new PairSession(f.Store(A.Value[4..],A,B),true,Codec);
        s.Reconcile(old.Hash); s.AcceptPlay(old.Hash,Coop,true);
        var r=s.BindStory(s.StoryStorage(Coop,2)!)!;
        r.Enqueue(PairAward(r.Player));
        s.Save(StoryWorld,Summary,Hero(A,7,27)); s.Flush();
        var peer=PairStoryLane.Empty(s.Players,B);
        peer=peer with {Facts=[PairAward(peer.Player)]};
        r.Enqueue(PairAward(r.Player,2)); r.Flush();
        // Keep read sharing, withhold delete sharing: the real atomic HEAD rename fails after CarryPending.
        using (File.Open(Path.Combine(s.Store.Root,"HEAD"),FileMode.Open,FileAccess.Read,FileShare.Read))
            Reject<IOException>(()=>AnswerStory(s,peer));
        Equal(old.Hash,s.Revision,"failed rename left the draft parent selected");
        var dir=Path.GetDirectoryName(StoryReceipt(s.Store,old.Hash))!;
        var stale=Directory.GetFiles(dir,"*.receipt").Single(p=>Path.GetFileNameWithoutExtension(p)!=old.Hash);
        var attempted=Path.GetFileNameWithoutExtension(stale);
        var initial=File.ReadAllBytes(stale);
        r.Enqueue(PairAward(r.Player,3));
        s.PeerDisconnected(); // RetireStory drains fact 3 into the old anchor.
        s.Reconcile(old.Hash); AnswerStory(s,peer);
        Equal(attempted,s.Revision,"same draft, evidence and generation hash");
        True(!initial.SequenceEqual(File.ReadAllBytes(stale)),"republication refreshed the orphan carry");
        s.Reconcile(s.Revision); s.AcceptPlay(s.Revision!,Coop,true);
        var rebound=s.BindStory(s.StoryStorage(Coop,2)!)!;
        var h=rebound.Checkpoint();
        True(h.Saved.Number==1 && h.Durable.Number==3 && h.Facts[^1].Id.Source==3,"all late receipts survived");
        rebound.Enqueue(PairAward(rebound.Player,4));
        s.Save(StoryWorld,Summary,Hero(A,7,27)); s.Flush();
        AnswerStory(s,peer with {Facts=Enumerable.Range(1,4).Select(n=>PairAward(peer.Player,n)).ToArray()});
        True(s.StoryBarrier() && rebound.Checkpoint().Saved.Number==4,"next append and native save completed");
    }

    public static void TestPairStorySameSteamPlayerTwoPcs(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        var a=PlayerId.Steam(0x0110000100000000UL + 1UL);
        var b=PlayerId.Steam(0x0110000100000000UL + 2UL);
        using var second=f.Store("second-pc",a,b);
        var files=new Dictionary<string,byte[]> { [PairStore.World]=StoryWorld,
            [a.HeroFile]=Hero(a,7,27).Encode(),[b.HeroFile]=Hero(b,8,28).Encode() };
        var players=new[]{a,b}.Select(id=>PairStoryLane.Empty(second.Identity,id)).ToArray();
        StoryFact AwardOn(PairStoryLane l,int n) => PairAward(l.Player,n) with {Picker=a.Value};
        var lanes=players.Select(l=>l with {Facts=[AwardOn(l,1)]}).ToArray();
        var basis=Codec.Inspect(StoryWorld);
        files[PairStore.Story]=PairStoryData.Encode(second.Identity,Coop,basis,lanes);
        var old=second.Commit(Coop,true,Summary,files);
        var s1=f.Store("first-pc",a,b);
        Copy(s1,old); s1.Reconcile(old.Hash);
        var first=new PairStoryStore(s1,Coop,Codec);
        var step=AwardOn(lanes[0],2) with {Offer=new(StoryRoute.HandNote,StoryItem.None,"note",0), Effects=Empty,
            Phase=StoryPhase.Note, Id=AwardOn(lanes[0],2).Id with {Kind=StoryKind.Step}};
        var finish=step with {Id=step.Id with {Kind=StoryKind.Finished},Viewing=StoryReason.Watched};
        var cursor=first.Append(first.Read().Durable,step); first.Append(cursor,finish);
        var file=StoryReceipt(s1,old.Hash);
        var archived=File.ReadAllBytes(file);
        s1.Dispose();

        var next=lanes.Select(l=>l with {Facts=[..l.Facts,AwardOn(l,3)]}).ToArray();
        files[PairStore.Story]=PairStoryData.Encode(second.Identity,Coop,basis,next);
        var tip=second.Commit(Coop,true,Summary,files);
        using(var session=new PairSession(f.Store("first-pc",a,b),true,Codec))
        {
            session.Import(tip);
            var damaged=(byte[])archived.Clone();
            damaged[^1]^=1;
            File.WriteAllBytes(file,damaged);
            Reject<InvalidDataException>(()=>session.Reconcile(tip.Hash));
            Equal(old.Hash,session.Revision,"a damaged receipt still blocks publication");
            File.WriteAllBytes(file,archived);
            Equal(PairChoice.Incoming,session.Reconcile(tip.Hash),"PC1 adopted PC2's confirmed descendant");
            Equal(PairChoice.Same,session.Reconcile(tip.Hash),"repeat sync");
            True(!session.StoryPending && session.StoryBarrier(),"losing viewing is outside the selected history");
            True(archived.SequenceEqual(File.ReadAllBytes(file)) &&
                PairStoryStore.Local(session.Store,old,out _).Facts[^1]==finish,"original personal receipt preserved at its old tip");
        }
        using var cold=new PairSession(f.Store("first-pc",a,b),true,Codec);
        cold.Reconcile(tip.Hash); cold.AcceptPlay(tip.Hash,Coop,true);
        var r=cold.BindStory(cold.StoryStorage(Coop,2)!)!;
        var h=r.Checkpoint();
        True(h.Saved==h.Durable && h.Facts.SequenceEqual(next[0].Facts),"cold A on PC1 selected PC2's lane");
        r.Enqueue(AwardOn(next[0],4)); cold.Save(StoryWorld,Summary,Hero(a,7,27)); cold.Flush();
        AnswerStory(cold,next[1] with {Facts=[..next[1].Facts,AwardOn(next[1],4)]});
        Equal(3L,r.Checkpoint().Saved.Number,"first PC can keep playing and saving");
    }

    public static void TestPairStoryFoldKeepsWatchedSkippedCountersAwardsAndWitnesses(TestContext ctx)
    {
        using var f=new Fixture(ctx);
        using var s=f.Store("fold",A,B);
        string previous=Guid.NewGuid().ToString("N");
        var basis=new StoryFields(new(KickedBackByBerserk:1,SewerCreature:88),null);
        PairStoryLane Make(PlayerId id)
        {
            var lane=PairStoryLane.Empty(s.Identity,id);
            var facts=new List<StoryFact>();
            var orb=PairAward(lane.Player) with {Offer=new(StoryRoute.GiantOrb,StoryItem.BossRune5,"orb",0),
                Effects=id==A ? new(StoryProgress.Bit(StoryItem.BossRune5),true) : Empty};
            facts.Add(orb with {Id=orb.Id with {CoopId=previous}});
            var teleport=PairAward(lane.Player,2) with {Offer=new(StoryRoute.Teleport,StoryItem.TeleportKey,"key",0),
                Effects=new(StoryProgress.Bit(StoryItem.TeleportKey),SewerCreature:4)};
            facts.Add(teleport);
            void Scene(int n,StoryRoute route)
            {
                var scene=PairAward(lane.Player,n) with {Offer=new(route,StoryItem.None,"scene",0),Effects=Empty};
                facts.Add(scene);
                var steps=StoryRoutes.Steps(route);
                for(int i=0;i<steps.Length;i++)
                {
                    var step=scene with {Id=scene.Id with {Kind=StoryKind.Step,Step=i},Phase=steps[i]};
                    facts.Add(step);
                    facts.Add(step with {Id=step.Id with {Kind=StoryKind.Finished},
                        Viewing=steps[i]==StoryPhase.Credits && id==B ? StoryReason.NativeSkip : StoryReason.Watched});
                    var advance=step with {Id=step.Id with {Kind=StoryKind.Advance}};
                    if(steps[i]==StoryPhase.EnterTimeKeeperRoomFirst) advance=advance with {Effects=new(KickedBackByBerserk:1)};
                    if(steps[i]==StoryPhase.EndCollectorPostSmashKS) advance=advance with {
                        Before=new(KickedBackByBerserk:1),Effects=new(KickedBackByBerserk:0)};
                    facts.Add(advance);
                }
            }
            Scene(3,StoryRoute.TimeKeeperKickBack);
            Scene(4,StoryRoute.CollectorKing);
            facts.AddRange(Enumerable.Range(5,8).Select(i=>PairAward(lane.Player,i)));
            return lane with {Facts=facts.ToArray()};
        }
        var raw=new[]{Make(A),Make(B)};
        var compact=raw.Select(l=>l.Compact()).ToArray();
        for(int p=0;p<2;p++)
        {
            raw[p].Validate(s.Identity,p==0?A:B);
            var l=compact[p]; l.Validate(s.Identity,p==0?A:B);
            True(l.Facts.Length==4 && l.Retired(Coop) && l.RewardRevision==12,"terminal and reward state survive the fold");
            Equal(raw[p].Tip,l.Tip,"partition-independent durable cursor");
            Equal(raw[p].Agreement(),l.Agreement(),"unchanged authoritative decisions");
            var credits=l.Base!.Views.Single(v=>v.Route==StoryRoute.CollectorKing && StoryRoutes.Steps(v.Route)[v.Step]==StoryPhase.Credits);
            True(credits.Started==1 && credits.Watched==(p==0?1:0) && credits.Skipped==(p==1?1:0),"per-player watched vs native skip");
            var reward=l.Base.Rewards.Single(r=>r.Route==StoryRoute.GiantOrb);
            True(reward.Earned==(p==0?1:0) && reward.Owned==(p==1?1:0),"per-player earned vs already owned");
            foreach(var value in new int?[]{null,0,1,4,88,255})
            foreach(var world in new[]{Coop,"new-world"})
            {
                var local=new StoryProgress(KickedBackByBerserk:value is null or 0 or 1 ? value : 1,SewerCreature:value);
                var fields=new StoryFields(local,local with {Items=32,SewerCreature=0});
                Equal(raw[p].Project(fields,world),l.Project(fields,world),"absolute resets, divergent fields and inherited ownership");
            }
        }
        var files=new Dictionary<string,byte[]> { [PairStore.World]=Image("ended",0,null,basis.Profile),
            [A.HeroFile]=(HeroRecord.Starter(A) with {Profile=new(7,0,17,null,null,null)}).Encode(),
            [B.HeroFile]=(HeroRecord.Starter(B) with {Profile=new(8,0,28,null,null,null)}).Encode() };
        var between=Summary with {Seed=0,Run=0,Level=""};
        files[PairStore.Story]=PairStoryData.Encode(s.Identity,Coop,basis,raw);
        var original=s.Commit(Coop,false,between,files);
        var wrong=compact[0] with {Base=compact[0].Base! with {Items=0}};
        files[PairStore.Story]=PairStoryData.Encode(s.Identity,Coop,basis,wrong,compact[1]);
        Reject<InvalidDataException>(()=>s.Commit(Coop,false,between,files));
        files[PairStore.Story]=PairStoryData.Encode(s.Identity,Coop,basis,compact);
        var tip=s.Commit(Coop,false,between,files);
        var store=new PairStoryStore(s,Coop,Codec);
        var history=store.Checkpoint();
        True(history.Saved==raw[0].Tip && history.Retired(Coop),"folded terminal available to the disk witness");
        var oldViewing=raw[0].Facts.First(x=>x.Phase==StoryPhase.Credits && x.Viewing==StoryReason.Watched);
        var index=Array.IndexOf(raw[0].Facts,oldViewing);
        Equal(raw[0].Cursor(index+1),store.Append(history.Durable,oldViewing),"exact archived replay is idempotent");
        Reject<IOException>(()=>store.Append(history.Durable,oldViewing with {Viewing=StoryReason.NativeSkip}));
        True(PairStoryData.From(s.Read(original.Hash))!.Lane(A).Facts.Contains(oldViewing) && store.Read().Durable==history.Durable,
            "exact original viewing record retained without a second payout or viewing");
        using var fresh=f.Store("cold-peer",B,A);
        fresh.KeepHeader(original.Hash,original.Header);
        Copy(fresh,tip); fresh.Reconcile(tip.Hash);
        var cold=PairStoryStore.Local(fresh,fresh.Head,out _);
        True(cold.Base!.Same(compact[1].Base) && cold.Tip==raw[1].Tip && cold.Retired(Coop),
            "a peer with only the old header recovered its own viewing summary and rewards");
    }
}
