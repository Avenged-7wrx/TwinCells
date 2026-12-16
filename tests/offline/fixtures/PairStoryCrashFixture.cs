using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using TwinCells.Pairs;
using TwinCells.Story;
using static TwinCells.Tests.Offline.StoryDiskFixture;

public static class PairStoryCrashFixture
{
    private static readonly PlayerId A=PlayerId.Parse(Local), B=PlayerId.Parse(Other);
    private const string World="00000000000000000000000000007abc";
    private static readonly PairSummary Summary=new("",0,0,0,false,DateTimeOffset.UnixEpoch.ToString("O"));
    private static HeroRecord Hero(PlayerId id) => HeroRecord.Starter(id) with {Profile=new(id==A ? 7 : 8,0,id==A ? 17 : 28,null,null,null)};
    private static PairStore Open(string path) => new(path,new(A,B),"offline-story-crash");
    private static StoryFact Fact(StoryPlayer p,int n=1)
    {
        var f=Award(p,n);
        return f with {Id=f.Id with {CoopId=World}};
    }

    public static void Kill(string root,string point)
    {
        using var store=Open(root);
        var image=Image("between-runs",73,null);
        var files=new Dictionary<string,byte[]> {
            [PairStore.World]=image,[A.HeroFile]=Hero(A).Encode(),[B.HeroFile]=Hero(B).Encode() };
        int previous=point=="during-story-compaction" ? 6 : 0;
        if (previous>0)
        {
            var lanes=new[]{A,B}.Select(id=>PairStoryLane.Empty(store.Identity,id))
                .Select(l=>l with {Facts=Enumerable.Range(1,previous).Select(n=>Fact(l.Player,n)).ToArray()}).ToArray();
            files[PairStore.Story]=PairStoryData.Encode(store.Identity,World,Codec.Inspect(image),lanes);
        }
        var old=store.Commit(World,false,Summary,files);
        using var s=new PairSession(store,true,Codec);
        s.Reconcile(old.Hash); s.AcceptPlay(old.Hash,World,false);
        var rec=s.BindStory(s.StoryStorage(World,2)!)!;
        store.Checkpoint = p => {
            if (p!=point) return;
            File.WriteAllText(Path.Combine(root,"reached"),point);
            Process.GetCurrentProcess().Kill();
            throw new Exception("Process survived its kill point");
        };
        rec.Enqueue(Fact(rec.Player,previous+1)); rec.Flush();
        rec.Checkpoint();
        s.Save(image,Summary,null,Hero(A).Profile);
        s.Flush();
        var q=s.Confirmation()!;
        var peer=PairStoryData.From(old)?.Lane(B).Compact() ?? PairStoryLane.Empty(store.Identity,B);
        var answer=new PairPersonalAnswer(Hero(B),peer with {Facts=[..peer.Facts,Fact(peer.Player,previous+1)]});
        s.ConfirmPeer(B,World,0,0,q.Challenge,answer.Encode());
        s.Flush();
        throw new Exception("Missing process kill "+point);
    }

    public static void Cold(string root,string point)
    {
        Require(File.ReadAllText(Path.Combine(root,"reached"))==point,"wrong writer exit");
        using var s=new PairSession(Open(root),true,Codec);
        var local=new PairStoryStore(s.Store,World,Codec);
        var h=local.Checkpoint();
        bool exists=point!="before-story-receipt", published=point=="after-head";
        int previous=point=="during-story-compaction" ? 6 : 0;
        Require(h.Durable.Number==previous+(exists?1:0) && h.Saved.Number==previous+(published?1:0),"durable and published cursors");
        Require(s.Store.Head!.Manifest.Generation==(published?2:1),"wrong recovered HEAD");
        Require(s.HasPending==(point is "before-head" or "before-head-rename" or "during-story-compaction"),"incorrect waiting draft recovery");
        var bytes=s.Content(PairStore.World)!;
        Require(Codec.Inspect(bytes).Profile.Items==(exists?1:0) && bytes.SequenceEqual(s.Content(PairStore.World)!),"offline field recovery");
        var hero=HeroRecord.Read(s.Store.Head.Files[A.HeroFile],A);
        Require(hero.Profile!.DeathCells==17,"personal carryover lost");
    }
}
