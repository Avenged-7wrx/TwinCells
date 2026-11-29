using System;
using System.Collections.Generic;
using System.Linq;
using R=DeathSoundRules;
using V=DeathSoundRules.Verdict;

// Managed checks of the pure rules of CoopDeathSoundFix (no game needed). Test-Managed.ps1 compiles this file with
// source\DeathSoundRules.cs, calls Run() and then repeats it against every mutant in checks\DeathSoundMutants.json.
public static class DeathSoundChecks
{
    // A fact source whose answers are set per test and which counts how often each fact was asked for.
    public struct FakeFacts:R.IFacts
    {
        public bool Client;public int Depth;public bool IsDestroyed,DieDone;public int LifeValue;public bool Boss,OutOfGameFlag,OnScreenFlag;
        public int Snapshot;public bool Recent,Shrine,Ledger;
        public Dictionary<string,int> Asked;
        void Ask(string n){if(Asked!=null)Asked[n]=Asked.TryGetValue(n,out var c)?c+1:1;}
        public bool IsClient(){Ask("client");return Client;}
        public int AuthoritativeDepth(){Ask("depth");return Depth;}
        public bool Destroyed(){Ask("destroyed");return IsDestroyed;}
        public bool OnDieDone(){Ask("onDieDone");return DieDone;}
        public int Life(){Ask("life");return LifeValue;}
        public bool IsBoss(){Ask("boss");return Boss;}
        public bool OutOfGame(){Ask("outOfGame");return OutOfGameFlag;}
        public bool OnScreen(){Ask("onScreen");return OnScreenFlag;}
        public int SnapshotDepth(){Ask("snapshot");return Snapshot;}
        public bool RecentSound(){Ask("recent");return Recent;}
        public bool ShrineReceipt(){Ask("shrine");return Shrine;}
        public bool LedgerDead(){Ask("ledger");return Ledger;}
    }
    // A network-applied death that must be heard: client, authoritative depth 1, life 0, awake, not a boss, no snapshot.
    public static FakeFacts Audible()=>new FakeFacts{Client=true,Depth=1,LifeValue=0,OutOfGameFlag=false,OnScreenFlag=true,Asked=new Dictionary<string,int>()};

    public static int Run()
    {
        var failed=new List<string>();int count=0;
        void Check(string name,bool ok){count++;if(!ok)failed.Add(name);}
        V D(FakeFacts f,bool runOriginal=true,bool top=true)=>R.Decide(ref f,runOriginal,top);

        // ---- the decision ----
        Check("audible-death-plays",D(Audible())==V.Play);
        {var f=Audible();f.LifeValue=-5;Check("negative-life-plays",D(f)==V.Play);}
        Check("skipped-original-is-silent",D(Audible(),runOriginal:false)==V.OriginalSkipped);
        Check("not-stack-top-is-silent",D(Audible(),top:false)==V.NotStackTop);
        {var f=Audible();f.Client=false;Check("host-is-silent",D(f)==V.NotClient);}
        {var f=Audible();f.Depth=0;Check("depth-0-is-silent",D(f)==V.NotAuthoritative);}
        {var f=Audible();f.Depth=-1;Check("negative-depth-is-silent",D(f)==V.NotAuthoritative);}
        {var f=Audible();f.Depth=3;Check("nested-depth-plays",D(f)==V.Play);}
        {var f=Audible();f.IsDestroyed=true;Check("destroyed-is-silent",D(f)==V.Destroyed);}
        {var f=Audible();f.DieDone=true;Check("onDieDone-is-silent",D(f)==V.AlreadyDone);}
        {var f=Audible();f.LifeValue=1;Check("life-1-is-silent",D(f)==V.NotDying);}
        {var f=Audible();f.LifeValue=int.MaxValue;Check("full-life-is-silent",D(f)==V.NotDying);}
        {var f=Audible();f.Boss=true;Check("boss-is-silent",D(f)==V.Boss);}
        {var f=Audible();f.OutOfGameFlag=true;f.OnScreenFlag=false;Check("culled-is-silent",D(f)==V.Culled);}
        {var f=Audible();f.OutOfGameFlag=true;f.OnScreenFlag=true;Check("out-of-game-but-on-screen-plays",D(f)==V.Play);}
        {var f=Audible();f.OutOfGameFlag=false;f.OnScreenFlag=false;Check("in-game-off-screen-plays",D(f)==V.Play);}
        {var f=Audible();f.Snapshot=1;Check("snapshot-is-silent",D(f)==V.Snapshot);}
        {var f=Audible();f.Snapshot=2;Check("nested-snapshot-is-silent",D(f)==V.Snapshot);}
        {var f=Audible();f.Recent=true;Check("recent-sound-is-not-repeated",D(f)==V.RecentlyPlayed);}
        {var f=Audible();f.Shrine=true;Check("shrine-retirement-is-silent",D(f)==V.ShrineRetirement);}
        {var f=Audible();f.Ledger=true;Check("ledger-dead-is-silent",D(f)==V.LedgerDead);}

        // ---- precedence and laziness: a later fact is never asked once an earlier test decided ----
        {var f=Audible();f.Boss=true;f.Snapshot=1;f.Ledger=true;var v=D(f);Check("boss-before-snapshot",v==V.Boss);}
        {var f=Audible();var v=R.Decide(ref f,false,true);Check("skipped-original-asks-nothing",v==V.OriginalSkipped&&f.Asked.Count==0);}
        {var f=Audible();var v=R.Decide(ref f,true,false);Check("not-top-asks-nothing",v==V.NotStackTop&&f.Asked.Count==0);}
        {var f=Audible();f.Client=false;var v=R.Decide(ref f,true,true);Check("host-asks-only-role",v==V.NotClient&&f.Asked.Count==1&&f.Asked["client"]==1);}
        {var f=Audible();f.Depth=0;R.Decide(ref f,true,true);Check("unauthoritative-asks-no-mob-field",!f.Asked.ContainsKey("destroyed")&&!f.Asked.ContainsKey("life"));}
        {var f=Audible();f.Snapshot=1;R.Decide(ref f,true,true);Check("snapshot-asks-no-lock",!f.Asked.ContainsKey("shrine")&&!f.Asked.ContainsKey("ledger")&&!f.Asked.ContainsKey("recent"));}
        {var f=Audible();f.Recent=true;R.Decide(ref f,true,true);Check("recent-asks-no-lock",!f.Asked.ContainsKey("shrine")&&!f.Asked.ContainsKey("ledger"));}
        {var f=Audible();f.Shrine=true;R.Decide(ref f,true,true);Check("shrine-asks-no-ledger",!f.Asked.ContainsKey("ledger"));}
        {var f=Audible();R.Decide(ref f,true,true);Check("play-asks-every-fact-once",f.Asked.Count==12&&f.Asked.Values.All(c=>c==1));}
        {var f=Audible();f.LifeValue=7;R.Decide(ref f,true,true);Check("living-asks-no-boss",!f.Asked.ContainsKey("boss"));}
        {var f=Audible();f.Boss=true;R.Decide(ref f,true,true);Check("boss-asks-no-culling",!f.Asked.ContainsKey("outOfGame"));}

        // Every single silent reason, exhaustively: exactly one fact differs from an audible death.
        var silent=new (string Name,Func<FakeFacts,FakeFacts> Change,V Expected)[]
        {
            ("client",f=>{f.Client=false;return f;},V.NotClient),("depth",f=>{f.Depth=0;return f;},V.NotAuthoritative),
            ("destroyed",f=>{f.IsDestroyed=true;return f;},V.Destroyed),("done",f=>{f.DieDone=true;return f;},V.AlreadyDone),
            ("life",f=>{f.LifeValue=10;return f;},V.NotDying),("boss",f=>{f.Boss=true;return f;},V.Boss),
            ("culled",f=>{f.OutOfGameFlag=true;f.OnScreenFlag=false;return f;},V.Culled),("snapshot",f=>{f.Snapshot=1;return f;},V.Snapshot),
            ("recent",f=>{f.Recent=true;return f;},V.RecentlyPlayed),("shrine",f=>{f.Shrine=true;return f;},V.ShrineRetirement),
            ("ledger",f=>{f.Ledger=true;return f;},V.LedgerDead),
        };
        foreach(var s in silent)Check("single-reason:"+s.Name,D(s.Change(Audible()))==s.Expected);
        Check("verdict-count",Enum.GetValues(typeof(V)).Length==R.VerdictCount);
        Check("verdict-values-dense",Enum.GetValues(typeof(V)).Cast<int>().OrderBy(x=>x).SequenceEqual(Enumerable.Range(0,R.VerdictCount)));
        Check("counted-play",R.Counted(V.Play));
        foreach(var v in new[]{V.OriginalSkipped,V.NotStackTop,V.NotClient,V.NotAuthoritative})Check("not-counted:"+v,!R.Counted(v));
        foreach(var v in new[]{V.Destroyed,V.AlreadyDone,V.NotDying,V.Boss,V.Culled,V.Snapshot,V.RecentlyPlayed,V.ShrineRetirement,V.LedgerDead})Check("counted:"+v,R.Counted(v));

        // ---- culling, switch ----
        Check("culled-truth-table",R.Culled(true,false)&&!R.Culled(true,true)&&!R.Culled(false,false)&&!R.Culled(false,true));
        Check("switch-1-on",R.SwitchOn("1"));
        foreach(var v in new[]{null,"","0","true","TRUE"," 1","1 ","yes"})Check("switch-off:"+(v??"null"),!R.SwitchOn(v));
        Check("switch-names",R.KillSwitch=="COOP_DEATH_SOUND_DISABLE");

        // ---- recent sounds (the client's own lethal hit already played the sound) ----
        IntPtr a=new IntPtr(0x1000),b=new IntPtr(0x2000);
        {var r=new R.RecentSounds();r.Remember(a,7,100);
            Check("recent-same-time",r.Recent(a,7,100));Check("recent-1.9s",r.Recent(a,7,101.9));
            Check("not-recent-at-window",!r.Recent(a,7,100+R.RecentWindowSeconds));Check("not-recent-2.5s",!r.Recent(a,7,102.5));
            Check("other-pointer-not-recent",!r.Recent(b,7,100.5));Check("other-token-not-recent",!r.Recent(a,8,100.5));
            Check("unknown-current-token-matches",r.Recent(a,0,100.5));Check("zero-pointer-never-recent",!r.Recent(IntPtr.Zero,7,100.5));
            Check("clock-going-back-not-recent",!r.Recent(a,7,99));Check("nan-clock-not-recent",!r.Recent(a,7,double.NaN));}
        {var r=new R.RecentSounds();r.Remember(a,0,100);Check("unknown-stored-token-matches",r.Recent(a,9,101));}
        {var r=new R.RecentSounds();r.Remember(IntPtr.Zero,1,100);Check("zero-pointer-not-stored",r.Count==0);r.Remember(a,1,double.NaN);Check("nan-not-stored",r.Count==0);}
        {var r=new R.RecentSounds();r.Remember(a,7,100);r.Remember(a,7,101.5);Check("refresh-extends-window",r.Recent(a,7,103.0)&&r.Count==1);}
        {var r=new R.RecentSounds();r.Remember(a,7,100);r.Remember(b,7,103);Check("expired-pruned-on-remember",r.Count==1&&!r.Recent(a,7,103));}
        {var r=new R.RecentSounds();for(int i=1;i<=R.RecentCapacity+40;i++)r.Remember(new IntPtr(i),1,100);
            Check("capacity-bounded",r.Count==R.RecentCapacity);Check("oldest-dropped",!r.Recent(new IntPtr(1),1,100)&&r.Recent(new IntPtr(R.RecentCapacity+40),1,100));}
        {var r=new R.RecentSounds();r.Remember(a,7,100);r.Clear();Check("clear",r.Count==0&&!r.Recent(a,7,100));}
        {var r=new R.RecentSounds();r.Remember(a,7,100);r.Remember(b,7,50);Check("future-entry-pruned",r.Count==1&&r.Recent(b,7,50.5));}

        // ---- scope stack (RunWithAuthoritativeClientMobDie nesting) ----
        {var s=new R.ScopeStack();Check("empty-not-top",!s.IsTop(a)&&s.Depth==0);
            s.Push(a);Check("pushed-is-top",s.IsTop(a)&&!s.IsTop(b));
            s.Push(b);Check("inner-is-top",s.IsTop(b)&&!s.IsTop(a));
            s.Pop();Check("outer-top-again",s.IsTop(a)&&s.Depth==1);
            s.Pop();Check("empty-again",!s.IsTop(a)&&s.Depth==0);
            s.Pop();Check("pop-empty-stays-0",s.Depth==0);
            s.Push(IntPtr.Zero);Check("zero-never-top",!s.IsTop(IntPtr.Zero)&&s.Depth==1);s.Pop();}
        {var s=new R.ScopeStack();for(int i=1;i<=R.StackCapacity;i++)s.Push(new IntPtr(i));
            Check("full-stack-top",s.IsTop(new IntPtr(R.StackCapacity)));
            s.Push(b);Check("overflow-not-top",!s.IsTop(b)&&!s.IsTop(new IntPtr(R.StackCapacity))&&s.Depth==R.StackCapacity+1);
            s.Pop();Check("overflow-popped-top-back",s.IsTop(new IntPtr(R.StackCapacity)));
            for(int i=0;i<R.StackCapacity;i++)s.Pop();Check("balanced-after-overflow",s.Depth==0);}

        // ---- fault gate ----
        {var g=new R.FaultGate();for(int i=0;i<R.ConsecutiveFaultLimit-1;i++)g.Fail();Check("gate-not-early",!g.Tripped);g.Fail();Check("gate-consecutive-trips",g.Tripped);}
        {var g=new R.FaultGate();for(int i=0;i<R.TotalFaultLimit-1;i++){g.Fail();if(i%2==0)g.Ok();}
            Check("gate-total-not-early",!g.Tripped&&g.Total==R.TotalFaultLimit-1);g.Fail();Check("gate-total-trips",g.Tripped);}
        {var g=new R.FaultGate();for(int i=0;i<R.ConsecutiveFaultLimit-1;i++)g.Fail();g.Ok();g.Fail();Check("gate-ok-resets-consecutive",!g.Tripped);}
        {var g=new R.FaultGate();for(int i=0;i<R.ConsecutiveFaultLimit;i++)g.Fail();g.Ok();Check("gate-trip-is-sticky",g.Tripped);}
        Check("gate-limits-as-PartGate",R.ConsecutiveFaultLimit==8&&R.TotalFaultLimit==64);

        // ---- log limiter ----
        {var l=new R.LogLimiter();int n=0;for(int i=0;i<10;i++)if(l.Detail())n++;Check("detail-lines-limited",n==R.DetailLines);}
        {var l=new R.LogLimiter();Check("first-summary",l.Summary(5,1));Check("unchanged-summary-silent",!l.Summary(500,1));
            Check("changed-summary-waits-interval",!l.Summary(5+R.SummaryIntervalSeconds-1,2));Check("changed-summary-after-interval",l.Summary(5+R.SummaryIntervalSeconds,2));}

        // ---- constants of the plan (PLAN-ALPHA2.md issue 1: "no sound was recorded for that pointer in the last 2 s") ----
        Check("window-2s",R.RecentWindowSeconds==2.0);
        Check("part-name",R.PartName=="CoopDeathSoundFix");

        foreach(var f in failed)Console.WriteLine("  FAILED: "+f);
        Console.WriteLine("  DeathSoundChecks ran "+count+" checks, "+failed.Count+" failed");
        return failed.Count;
    }
}
