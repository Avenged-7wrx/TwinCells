using System;
using System.IO;
using System.Collections.Generic;
using TwinCells.Pairs;

// Executed against one private save directory by independent pwsh processes.
public static class PairProcessFixture
{
    static readonly PlayerId A=PlayerId.Lan(new Guid("00000000-0000-0000-0000-000000000001"));
    static readonly PlayerId B=PlayerId.Lan(new Guid("00000000-0000-0000-0000-000000000002"));
    static PairStore Open(string path) => new(path,new PairIdentity(A,B),"offline-process-fixture");
    static void Write(PairStore store,byte marker)
    {
        store.Commit("00000000000000000000000000000001",false,
            new PairSummary("",0,0,0,false,DateTimeOffset.UnixEpoch.ToString("O")),
            new Dictionary<string,byte[]> {
                [PairStore.World]=new[]{marker}, [A.HeroFile]=HeroRecord.Starter(A).Encode(), [B.HeroFile]=HeroRecord.Starter(B).Encode()
            });
    }
    public static IDisposable Start(string path)
    {
        var store=Open(path);
        try { Write(store,1); return store; }
        catch { store.Dispose(); throw; }
    }
    public static void CheckHead(string path,byte expected)
    {
        using var store=Open(path);
        if (store.Head?.Files[PairStore.World][0]!=expected) throw new Exception("Recovered wrong process checkpoint");
    }
    // Both crash points start with an empty destination and exactly one generation at
    // the sender. The parent must reopen the destination and accept the very same bytes.
    private static void ImportOnlyGeneration(string path,string boundary,bool interrupt)
    {
        string folder=Path.Combine(path,boundary);
        using var source=Open(Path.Combine(folder,"sender"));
        if (interrupt) Write(source,7);
        var saved=source.Head ?? throw new Exception("Missing sender checkpoint");
        string destination=Path.Combine(folder,"receiver");
        using (var receiver=Open(destination))
        {
            if (receiver.Head!=null) throw new Exception("Interrupted first import published a checkpoint");
            if (interrupt)
            {
                int component=0;
                receiver.Checkpoint=point=>{
                    if (boundary=="import-component" && point=="component" && ++component==2 ||
                        boundary=="import-before-head" && point=="before-head") Environment.Exit(74);
                };
            }
            receiver.Import(saved.Hash,saved.Header,saved.Files);
            receiver.Reconcile(saved.Hash);
        }
        using var reopened=Open(destination);
        if (reopened.Head?.Hash!=saved.Hash || reopened.Head.Files[PairStore.World][0]!=7)
            throw new Exception("Reimported partner checkpoint did not survive reopen");
    }

    public static void CheckImportRetry(string path,string boundary) => ImportOnlyGeneration(path,boundary,false);

    static readonly PairSummary Result=new("",0,0,0,false,DateTimeOffset.UnixEpoch.ToString("O"));
    const string World="00000000000000000000000000000001";
    static readonly PersonalProfile Profile=new(1,0,0,null,null,null);

    static void InterruptDraft(string path,string boundary)
    {
        using var s=new PairSession(Open(Path.Combine(path,boundary)),true);
        Write(s.Store,1);s.Reconcile(s.Store.Head.Hash);
        s.Save(new byte[]{18},Result,null,Profile);s.Flush();
        File.WriteAllText(Path.Combine(s.Store.Root,"test-old-challenge"),s.PendingChallenge.Value.ToString());
        var target=boundary=="waiting-committed" ? "after-head" : boundary;
        s.Store.Checkpoint=point=>{if(point==target) Environment.Exit(74);};
        if (boundary=="waiting-committed")
            s.ConfirmPeer(B,World,0,0,s.PendingChallenge.Value,(HeroRecord.Starter(B) with {Profile=Profile}).Encode());
        else s.Save(new byte[]{19},Result,null,Profile);
        s.Flush();
    }

    public static void CheckDraftCrash(string path,string boundary)
    {
        using var s=new PairSession(Open(Path.Combine(path,boundary)),true);
        var old=Guid.Parse(File.ReadAllText(Path.Combine(s.Store.Root,"test-old-challenge")));
        var peer=(HeroRecord.Starter(B) with {Profile=Profile}).Encode();
        s.Reconcile(s.Store.Head.Hash);
        try { s.ConfirmPeer(B,World,0,0,old,peer);throw new Exception("old process confirmation accepted"); }
        catch(InvalidDataException){}
        var head=s.Store.Head;
        if(boundary=="waiting-committed")
        {
            if(head.Manifest.Generation!=2 || head.Files[PairStore.World][0]!=18 || s.PendingChallenge!=null)
                throw new Exception("published waiting generation offered for publication twice");
            return;
        }
        if(head.Manifest.Generation!=1 || !s.PendingChallenge.HasValue)throw new Exception("waiting generation lost or published");
        s.ConfirmPeer(B,World,0,0,s.PendingChallenge.Value,peer);s.Flush();
        if(s.Store.Head.Manifest.Generation!=2 || s.Store.Head.Files[PairStore.World][0]!=(boundary=="after-waiting"?19:18))
            throw new Exception("incorrect pending replacement recovered after process kill");
    }

    public static int Child(string path,string boundary)
    {
        if (boundary=="draft-component" || boundary=="before-waiting" || boundary=="after-waiting" || boundary=="waiting-committed")
        {
            InterruptDraft(path,boundary);
            return 2;
        }
        if (boundary=="lock")
        {
            try { using var other=Open(path); }
            catch (IOException ex) when ((ex.HResult & 0xffff)==32) { return 73; }
            return 1;
        }
        if (boundary=="import-component" || boundary=="import-before-head")
        {
            ImportOnlyGeneration(path,boundary,true);
            return 2;
        }
        if (boundary!="after-reservation" && boundary!="before-head" && boundary!="after-head")
            throw new ArgumentOutOfRangeException(nameof(boundary));
        using var writer=Open(path);
        writer.Checkpoint=point=>{ if (point==boundary) Environment.Exit(74); };
        Write(writer,2);
        return 2;
    }
}
