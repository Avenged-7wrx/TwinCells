using System;
using System.Collections.Generic;
using System.Linq;

// Managed checks of LobbyRefreshRules (alpha2-lobby\source\LobbyRefreshRules.cs; Alpha2 unit U12, PLAN-ALPHA2.md
// issue 17). Pure: no game. Test-U12.ps1 compiles the rules file with this file, calls Run(), then repeats it against
// every mutant of checks\LobbyRefreshMutants.json (each must make Run() fail).
// Besides the truth tables, a discrete model of the base mod's timing (release IL): CoopAdvancedHardening.OnFrameUpdate
// calls RefreshRoomStatusMenuIfVisible every 0.5 s (IL 163843-163855); the original enqueues a rebuild only when its
// own _lastRoomStatusAutoRefresh is >= 1 s old (IL 81523-81533); the coalesced rebuild runs on the main thread in the
// same frame (MainThreadPump), and the rebuild postfix records the signature at that moment.
public static class LobbyRefreshChecks
{
    static int _fail,_count;
    static void Check(bool ok,string what){_count++;if(!ok){_fail++;Console.WriteLine("  FAIL "+what);}}
    static readonly LobbyRefreshRules.Verdict
        Original=LobbyRefreshRules.Verdict.Original,SkipRun=LobbyRefreshRules.Verdict.SkipRun,SkipLobby=LobbyRefreshRules.Verdict.SkipLobby,
        PassFirst=LobbyRefreshRules.Verdict.PassFirst,PassChanged=LobbyRefreshRules.Verdict.PassChanged,PassFallback=LobbyRefreshRules.Verdict.PassFallback,
        PassLaunch=LobbyRefreshRules.Verdict.PassLaunchStale;
    static LobbyRefreshRules.Verdict D(bool inMenu,bool inRun,bool auto,bool baseline,bool same,double since,bool stale,double sinceBackstop)
        =>LobbyRefreshRules.Decide(inMenu,inRun,auto,baseline,same,since,stale,sinceBackstop);

    public static int Run()
    {
        _fail=0;_count=0;
        Constants();Decide();Helpers();Signature();Model();
        Console.WriteLine("LobbyRefreshChecks: "+_count+" checks, "+_fail+" failed");
        return _fail;
    }

    static void Constants()
    {
        Check(LobbyRefreshRules.FallbackSeconds==10,"fallback is the plan's 10 s");
        Check(LobbyRefreshRules.BackstopSeconds==2,"Launch backstop at most every 2 s");
        Check(LobbyRefreshRules.SummarySeconds>=60,"counters line at most once a minute");
    }

    static void Decide()
    {
        // no lobby flag: the original returns at once by itself
        foreach(bool run in new[]{false,true})foreach(bool auto in new[]{false,true})foreach(bool b in new[]{false,true})foreach(bool same in new[]{false,true})
            Check(D(false,run,auto,b,same,99,true,99)==Original,"no flag -> Original (run="+run+" auto="+auto+")");
        // run / launch fired: never, whatever else holds
        foreach(bool b in new[]{false,true})foreach(bool same in new[]{false,true})foreach(double since in new[]{0.0,5,10,1e9,double.NaN})foreach(bool stale in new[]{false,true})
        {
            Check(D(true,true,false,b,same,since,stale,99)==SkipRun,"in run -> SkipRun");
            Check(D(true,false,true,b,same,since,stale,99)==SkipRun,"auto start -> SkipRun");
            Check(D(true,true,true,b,same,since,stale,99)==SkipRun,"run + auto -> SkipRun");
        }
        // lobby
        Check(D(true,false,false,false,true,0,false,0)==PassFirst,"no baseline -> PassFirst");
        Check(D(true,false,false,false,false,0,true,0)==PassFirst,"no baseline wins over the rest");
        Check(D(true,false,false,true,false,0,false,0)==PassChanged,"signature changed -> PassChanged at once");
        Check(D(true,false,false,true,false,0.1,true,0)==PassChanged,"changed wins over a stale Launch");
        Check(D(true,false,false,true,true,0,false,99)==SkipLobby,"same, just built -> SkipLobby");
        Check(D(true,false,false,true,true,9.999,false,99)==SkipLobby,"same, 9.999 s -> SkipLobby");
        Check(D(true,false,false,true,true,10,false,99)==PassFallback,"same, 10 s -> PassFallback (inclusive)");
        Check(D(true,false,false,true,true,10.5,false,99)==PassFallback,"same, 10.5 s -> PassFallback");
        Check(D(true,false,false,true,true,double.NaN,false,99)==PassFallback,"NaN age -> PassFallback");
        Check(D(true,false,false,true,true,double.PositiveInfinity,false,99)==PassFallback,"infinite age -> PassFallback");
        Check(D(true,false,false,true,true,-1,false,99)==PassFallback,"negative age (clock) -> PassFallback");
        Check(D(true,false,false,true,true,3,true,2)==PassLaunch,"stale Launch, backstop 2 s ago -> PassLaunchStale");
        Check(D(true,false,false,true,true,3,true,1.999)==SkipLobby,"stale Launch, backstop 1.999 s ago -> SkipLobby");
        Check(D(true,false,false,true,true,3,true,double.NaN)==PassLaunch,"stale Launch, never backstopped -> PassLaunchStale");
        Check(D(true,false,false,true,true,3,true,-5)==PassLaunch,"stale Launch, backwards clock -> PassLaunchStale");
        Check(D(true,false,false,true,true,3,false,double.NaN)==SkipLobby,"not stale -> no backstop");
        Check(D(true,false,false,true,true,12,true,0)==PassFallback,"fallback before backstop");
        // Runs
        Check(!LobbyRefreshRules.Runs(SkipRun)&&!LobbyRefreshRules.Runs(SkipLobby),"skips do not run the original");
        foreach(var v in new[]{Original,PassFirst,PassChanged,PassFallback,PassLaunch})Check(LobbyRefreshRules.Runs(v),"runs: "+v);
        Check(Enum.GetValues(typeof(LobbyRefreshRules.Verdict)).Length==7,"seven verdicts");
    }

    static void Helpers()
    {
        Check(LobbyRefreshRules.AllReady(true,new bool[0]),"host alone and ready -> all ready (AllPlayersReady)");
        Check(!LobbyRefreshRules.AllReady(false,new bool[0]),"host alone not ready");
        Check(LobbyRefreshRules.AllReady(true,new[]{true}),"both ready");
        Check(!LobbyRefreshRules.AllReady(true,new[]{false}),"client not ready");
        Check(!LobbyRefreshRules.AllReady(false,new[]{true}),"host not ready");
        Check(!LobbyRefreshRules.AllReady(true,new[]{true,false}),"one of two remotes not ready");
        Check(LobbyRefreshRules.AllReady(true,null),"null remotes = none");
        Check(LobbyRefreshRules.LaunchStale(true,0,true),"host menu, Launch built disabled, all ready -> stale");
        Check(!LobbyRefreshRules.LaunchStale(true,1,true),"Launch already enabled");
        Check(!LobbyRefreshRules.LaunchStale(true,-1,true),"unknown Launch state -> not stale");
        Check(!LobbyRefreshRules.LaunchStale(true,0,false),"not all ready -> not stale");
        Check(!LobbyRefreshRules.LaunchStale(false,0,true),"client menu has no Launch");
        var host7=new[]{"Continue (Normal Mode)","Normal Mode","Custom Mode","Ready: On","Save: Slot 1","Invite Steam friends","Back"};
        var host6=new[]{"Continue (Normal Mode)","Normal Mode","Custom Mode","Ready: Off","Save: Slot 2","Back"};
        Check(LobbyRefreshRules.StartIndex(host7,"Normal Mode")==1,"Start index, Steam host menu");
        Check(LobbyRefreshRules.StartIndex(host6,"Normal Mode")==1,"Start index, LAN host menu");
        Check(LobbyRefreshRules.StartIndex(new[]{"Ready: Off","Save: Slot 1","Disconnect"},"Normal Mode")==-1,"client menu has no Start");
        Check(LobbyRefreshRules.StartIndex(new[]{"Normal Mode","Normal Mode"},"Normal Mode")==-1,"ambiguous -> unknown");
        Check(LobbyRefreshRules.StartIndex(host7,null)==-1&&LobbyRefreshRules.StartIndex(null,"Normal Mode")==-1,"null inputs -> unknown");
        Check(LobbyRefreshRules.StartIndex(new[]{"normal mode"},"Normal Mode")==-1,"ordinal match");
        Check(LobbyRefreshRules.LaunchState(host7,new[]{false,true,true,true,true,true,true},"Normal Mode")==1,"Launch enabled read");
        Check(LobbyRefreshRules.LaunchState(host7,new[]{true,false,true,true,true,true,true},"Normal Mode")==0,"Launch disabled read (index 1, not 0)");
        Check(LobbyRefreshRules.LaunchState(host7,new[]{true,false},"Normal Mode")==-1,"count mismatch -> unknown");
        Check(LobbyRefreshRules.LaunchState(host7,null,"Normal Mode")==-1,"no enabled list -> unknown");
        Check(LobbyRefreshRules.SummaryDue(300,true)&&LobbyRefreshRules.SummaryDue(double.NaN,true),"summary due after the period");
        Check(!LobbyRefreshRules.SummaryDue(59,true)&&!LobbyRefreshRules.SummaryDue(1000,false),"summary not due early or unchanged");
    }

    static string Sig(bool host=true,string snap="S",int transport=0,bool steam=false,int slot=0,bool custom=false,IEnumerable<LobbyRefreshRules.Remote> r=null,IEnumerable<LobbyRefreshRules.CoopState> c=null)
        =>LobbyRefreshRules.Compose(host,snap,transport,steam,slot,custom,r,c);
    static LobbyRefreshRules.Remote R(int id,string name,bool ready)=>new LobbyRefreshRules.Remote{Id=id,Name=name,Ready=ready};
    static LobbyRefreshRules.CoopState K(int id,bool has,string coop)=>new LobbyRefreshRules.CoopState{Id=id,HasContinueSave=has,CoopId=coop};
    static void Signature()
    {
        string a=Sig(true,"Role = Host, LocalReady = False",0,false,0,false,new[]{R(2,"QAClient",false)},new[]{K(2,true,"w1")});
        Check(a==Sig(true,"Role = Host, LocalReady = False",0,false,0,false,new[]{R(2,"QAClient",false)},new[]{K(2,true,"w1")}),"deterministic");
        var variants=new Dictionary<string,string>
        {
            ["menu"]=Sig(false,"Role = Host, LocalReady = False",0,false,0,false,new[]{R(2,"QAClient",false)},new[]{K(2,true,"w1")}),
            ["snapshot"]=Sig(true,"Role = Host, LocalReady = True",0,false,0,false,new[]{R(2,"QAClient",false)},new[]{K(2,true,"w1")}),
            ["transport"]=Sig(true,"Role = Host, LocalReady = False",1,false,0,false,new[]{R(2,"QAClient",false)},new[]{K(2,true,"w1")}),
            ["steamLobby"]=Sig(true,"Role = Host, LocalReady = False",0,true,0,false,new[]{R(2,"QAClient",false)},new[]{K(2,true,"w1")}),
            ["slot"]=Sig(true,"Role = Host, LocalReady = False",0,false,1,false,new[]{R(2,"QAClient",false)},new[]{K(2,true,"w1")}),
            ["custom"]=Sig(true,"Role = Host, LocalReady = False",0,false,0,true,new[]{R(2,"QAClient",false)},new[]{K(2,true,"w1")}),
            ["remoteReady"]=Sig(true,"Role = Host, LocalReady = False",0,false,0,false,new[]{R(2,"QAClient",true)},new[]{K(2,true,"w1")}),
            ["remoteName"]=Sig(true,"Role = Host, LocalReady = False",0,false,0,false,new[]{R(2,"QAClient2",false)},new[]{K(2,true,"w1")}),
            ["remoteGone"]=Sig(true,"Role = Host, LocalReady = False",0,false,0,false,new LobbyRefreshRules.Remote[0],new[]{K(2,true,"w1")}),
            ["remoteId"]=Sig(true,"Role = Host, LocalReady = False",0,false,0,false,new[]{R(3,"QAClient",false)},new[]{K(2,true,"w1")}),
            ["coopHas"]=Sig(true,"Role = Host, LocalReady = False",0,false,0,false,new[]{R(2,"QAClient",false)},new[]{K(2,false,"w1")}),
            ["coopId"]=Sig(true,"Role = Host, LocalReady = False",0,false,0,false,new[]{R(2,"QAClient",false)},new[]{K(2,true,"w2")}),
            ["coopGone"]=Sig(true,"Role = Host, LocalReady = False",0,false,0,false,new[]{R(2,"QAClient",false)},new LobbyRefreshRules.CoopState[0]),
            ["coopNull"]=Sig(true,"Role = Host, LocalReady = False",0,false,0,false,new[]{R(2,"QAClient",false)},new[]{K(2,true,null)}),
            ["remoteNullName"]=Sig(true,"Role = Host, LocalReady = False",0,false,0,false,new[]{R(2,null,false)},new[]{K(2,true,"w1")}),
        };
        foreach(var v in variants)Check(v.Value!=a,"signature changes with "+v.Key);
        Check(variants.Values.Distinct().Count()==variants.Count,"every variant distinct");
        // order of remotes / coop states does not matter (sorted by id)
        Check(Sig(true,"s",0,false,0,false,new[]{R(3,"b",true),R(2,"a",false)},new[]{K(3,true,"y"),K(2,false,"x")})==Sig(true,"s",0,false,0,false,new[]{R(2,"a",false),R(3,"b",true)},new[]{K(2,false,"x"),K(3,true,"y")}),"order-free");
        // separators inside names cannot fake a different list (length-prefixed)
        Check(Sig(true,"s",0,false,0,false,new[]{R(2,"a:R;3:b",false)})!=Sig(true,"s",0,false,0,false,new[]{R(2,"a",true),R(3,"b",false)}),"names cannot forge entries");
        Check(Sig(true,"s",0,false,0,false,new[]{R(2,"",false)})!=Sig(true,"s",0,false,0,false,new[]{R(2,null,false)}),"empty and null names differ");
        Check(Sig(true,null,0,false,0,false,null,null)==Sig(true,"",0,false,0,false,new LobbyRefreshRules.Remote[0],new LobbyRefreshRules.CoopState[0]),"null lists = empty");
    }

    // ---- the timing model ---------------------------------------------------------------------------------------
    sealed class World{public string State="s0";public bool InRun,Auto,AllReady,LaunchBuiltEnabled;public bool Host=true;}
    sealed class Sim
    {
        public readonly World W=new();
        public readonly bool Part;                       // false: Alpha1 (no prefix)
        public int Rebuilds,Passes;public readonly List<double> RebuildTimes=new();
        double _lastAuto=double.NegativeInfinity;                     // the original's _lastRoomStatusAutoRefresh
        bool _haveBuilt;string _builtSig;double _builtAt;int _builtLaunch=-1;double _lastBackstop=double.NaN;
        public Sim(bool part){Part=part;}
        // ShowHostStatusMenu at time t (from the periodic path or an event): the postfix records what is shown.
        public void Rebuild(double t)
        {
            Rebuilds++;RebuildTimes.Add(t);
            W.LaunchBuiltEnabled=W.AllReady;
            _haveBuilt=true;_builtSig=W.State+(W.AllReady?"R":"-");_builtAt=t;_builtLaunch=W.Host?(W.AllReady?1:0):-1;
        }
        // One periodic call at time t.
        public void Tick(double t,bool staleOverride=false)
        {
            if(Part)
            {
                LobbyRefreshRules.Verdict v;
                if(W.InRun||W.Auto)v=LobbyRefreshRules.Decide(true,W.InRun,W.Auto,false,false,0,false,0);
                else
                {
                    bool stale=staleOverride||LobbyRefreshRules.LaunchStale(W.Host,_builtLaunch,W.AllReady);
                    v=LobbyRefreshRules.Decide(true,false,false,_haveBuilt,_builtSig==W.State+(W.AllReady?"R":"-"),t-_builtAt,stale,t-_lastBackstop);
                    if(v==LobbyRefreshRules.Verdict.PassLaunchStale)_lastBackstop=t;
                }
                if(!LobbyRefreshRules.Runs(v))return;
                Passes++;
            }
            if(t-_lastAuto<1)return;           // the original's own 1 s gate (IL 81523-81531)
            _lastAuto=t;Rebuild(t);              // enqueued and run in the same frame
        }
    }
    static void Run(Sim s,double from,double to){for(double t=from;t<to-1e-9;t+=0.5)s.Tick(Math.Round(t,3));}
    static void Model()
    {
        // idle lobby 60 s: Alpha1 rebuilds every second, the part every 10 s
        var a1=new Sim(false);a1.Rebuild(0);Run(a1,0.5,60.5);
        var p=new Sim(true);p.Rebuild(0);Run(p,0.5,60.5);
        Check(a1.Rebuilds>=60,"Alpha1 model: about one rebuild per second idle ("+a1.Rebuilds+")");
        Check(p.Rebuilds>=6&&p.Rebuilds<=7,"part: one rebuild per 10 s idle (got "+p.Rebuilds+" in 60 s)");
        bool spaced=true;for(int i=1;i<p.RebuildTimes.Count;i++)if(p.RebuildTimes[i]-p.RebuildTimes[i-1]<10-1e-9)spaced=false;
        Check(spaced,"part: idle rebuilds at least 10 s apart");
        // in the run: nothing, even with changes
        var r=new Sim(true);r.Rebuild(0);r.W.InRun=true;Run(r,0.5,30);r.W.State="s1";Run(r,30,120);
        Check(r.Rebuilds==1,"part: no periodic rebuild in the run ("+(r.Rebuilds-1)+")");
        var r1=new Sim(false);r1.Rebuild(0);r1.W.InRun=true;Run(r1,0.5,120);
        Check(r1.Rebuilds>=110,"Alpha1 model: rebuilds through the run ("+r1.Rebuilds+")");
        var au=new Sim(true);au.Rebuild(0);au.W.Auto=true;Run(au,0.5,30);
        Check(au.Rebuilds==1,"part: no rebuild after the launch fired");
        // a state change with no event refresh: rebuilt within 1 s
        var c=new Sim(true);c.Rebuild(0);Run(c,0.5,23.5);int before=c.Rebuilds;c.W.State="s1";Run(c,23.5,25);
        Check(c.Rebuilds==before+1&&c.RebuildTimes.Last()-23.5<=1.0+1e-9,"part: a change is shown within 1 s ("+(c.RebuildTimes.Last()-23.5)+" s)");
        // a change right after a rebuild (original's 1 s gate closed): still shown within 1.5 s, once
        var g=new Sim(true);g.Rebuild(0);Run(g,0.5,10.5);double last=g.RebuildTimes.Last();g.W.State="s2";int b2=g.Rebuilds;Run(g,10.5,13);
        Check(g.Rebuilds==b2+1&&g.RebuildTimes.Last()-last>=1-1e-9&&g.RebuildTimes.Last()-10.5<=1.5,"part: change behind the 1 s gate shown once within 1.5 s");
        // an event rebuild shows the change: no periodic rebuild follows it
        var e=new Sim(true);e.Rebuild(0);Run(e,0.5,5);e.W.State="s3";e.Rebuild(5.1);int b3=e.Rebuilds;Run(e,5.5,15.0);
        Check(e.Rebuilds==b3,"part: no periodic rebuild after an event rebuild showed the change (got "+(e.Rebuilds-b3)+")");
        // the stale Launch backstop: menu built disabled, everyone ready, signature equal (forced): passes every 2 s
        var l=new Sim(true);l.Rebuild(0);Run(l,0.5,3);
        int bl=l.Rebuilds;for(double t=3;t<9;t+=0.5)l.Tick(t,true);
        Check(l.Rebuilds-bl>=2&&l.Rebuilds-bl<=3,"part: stale Launch backstop rebuilds every 2 s ("+(l.Rebuilds-bl)+" in 6 s)");
        // ready flips: shown within 1 s both ways (the signature carries the ready flags)
        var f=new Sim(true);f.Rebuild(0);Run(f,0.5,4);f.W.AllReady=true;Run(f,4,5.5);
        Check(f.W.LaunchBuiltEnabled,"part: Launch enabled within 1.5 s of everyone ready");
        f.W.AllReady=false;Run(f,5.5,7);
        Check(!f.W.LaunchBuiltEnabled,"part: Launch disabled within 1.5 s of an unready");
        // back to the lobby after a run: the rule set applies again (a change is shown)
        var bk=new Sim(true);bk.Rebuild(0);bk.W.InRun=true;Run(bk,0.5,20);bk.W.InRun=false;bk.W.State="lobby2";int b4=bk.Rebuilds;Run(bk,20,22);
        Check(bk.Rebuilds==b4+1,"part: after the run the lobby menu refreshes again");
    }
}
