using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using TwinCells.Pairs;

public static class RewardFix
{
    [DllImport("RewardReturn", ExactSpelling=true), SuppressGCTransition]
    internal static extern int RewardReturn(int actor);

    static void Check(bool ok, string row)
    {
        if (!ok) throw new Exception("FAIL " + row);
        Console.WriteLine("PASS " + row);
    }

    static readonly PlayerId A=PlayerId.Lan(Guid.NewGuid()), B=PlayerId.Lan(Guid.NewGuid());
    static readonly PersonalProfile award=new(1,37,40,"BossBlade",null,null);
    static readonly PersonalProfile empty=new(1,0,0,null,null,null);
    static readonly Guid ticket=new("926f97b1-4c29-4b38-b90d-3f2464442238");
    const string Level="PrisonStart";

    public static void Load(string work)
    {
        var native=NativeLibrary.Load(Path.Combine(work,"RewardReturn.dll"));
        NativeLibrary.SetDllImportResolver(typeof(RewardFix).Assembly,(name,_,_)=>name=="RewardReturn"?native:IntPtr.Zero);
    }

    public static void Run(string work)
    {
        Load(work);
        var live=HeroRecord.Starter(A) with {Profile=empty with {DeathCells=40},Tickets=new(Guid.Empty,Guid.Empty,ticket)};
        var drops=new PairDrops();
        var pair=new PairIdentity(A,B);
        var summary=new PairSummary("",0,0,0,false,DateTimeOffset.UnixEpoch.ToString("O"));
        var revision=new PairRevision("base",new(1,1,"offline",pair.Key,"world",31,null,false,summary,[]),[],
            new() { [A.HeroFile]=live.Encode(), [B.HeroFile]=HeroRecord.Starter(B).Encode() });
        drops.Adopt(revision,pair);
        int minted=0;
        int Materialize(WorldDrop d) => RewardReturn(d.Actor!=0 ? d.Actor : ++minted);
        try { drops.Deliver(A,B,live,Level,Materialize); drops.Deliver(A,B,live,Level,Materialize); }
        catch (ArgumentException e) { throw new Exception($"after {minted} mints for {ticket}: {e.Message}",e); }
        Check(minted==1 && drops.Snapshot().Single() is {Actor:1,Amount:40} d && d.Ticket==ticket,
            "full ticket on repeated Ready after native return");
        drops.NewWorld();
        try { drops.Deliver(A,B,live,Level,_=>throw new IOException("rebind")); throw new Exception("missing rebind failure"); }
        catch(IOException e) when(e.Message=="rebind") { }
        Check(drops.Snapshot().Single() is {Actor:0} pending && pending.Ticket==ticket,"failed rebind keeps the outstanding ticket");
        drops.Deliver(A,B,live,Level,Materialize);
        drops.Deliver(A,B,live,Level,Materialize);
        Check(minted==2 && drops.Snapshot().Single().Actor==2,"rebind updated the original receipt");
        Retry(work);
    }

    static void Retry(string work)
    {
        using var session=new PairSession(new PairStore(work,new(A,B),"offline"),true);
        session.SetWorld(Guid.NewGuid().ToString("N"));
        var actors=new HashSet<Guid>();
        bool fail=true;
        int Materialize(WorldDrop d)
        {
            if(d.Actor!=0) return RewardReturn(d.Actor);
            if(session.DeliverDrops(award,Level,_=>throw new Exception("nested payout"))!=award)
                throw new Exception("nested debit");
            if(fail && d.Kind==DeathReward.Money) { fail=false; throw new IOException("init"); }
            if(!actors.Add(d.Ticket)) throw new Exception("double payment");
            return RewardReturn(actors.Count);
        }
        try { session.DeliverDrops(award,Level,Materialize); throw new Exception("missing init failure"); }
        catch(IOException e) when(e.Message=="init") { }
        Check(actors.Count==1 && session.DeliverDrops(award,Level,Materialize)==empty && actors.Count==3,
            "retry after init failure keeps the placed item and pays only missing grants");
    }
}
