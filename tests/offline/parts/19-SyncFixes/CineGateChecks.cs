using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using static CoopSyncFixes;

// Managed checks of the Alpha2 U2 cinematic gate (PLAN-ALPHA2.md issue 12 and issue 10 step 1), never shipped.
// Test-Managed.ps1 compiles this partial together with the COMPLETE CoopSyncFixes source set of one build, so the
// production members are exercised exactly as compiled:
//   1. the rule CineGateVerdict / CineGateHolds / CineGateReason / CineGateName: every input combination against an
//      independent copy of the plan's rule, plus the named cases of the plan and the playtest logs;
//   2. the monitor CineGateMonitor (episodes, verdict changes, long-cinematic marks, rate limit, fault latch);
//   3. the wiring, read from the compiled IL of WaitForManifestBindings, HoldConsumeForCinematic and InitializeManifests.
// No game runs, no hook is installed and no static field of CoopSyncFixes is touched (its type initializer needs the
// game); only nested-type statics are used.
// M1 B10a-cont (derived from Alpha2 tests/suite-files/CoopSyncFixes/CineGateChecks.cs, 5B69A1D4): the checks are no longer a
// partial of CoopSyncFixes compiled with the CoopSyncFixes sources. They are their own class that reaches the production
// members through using static CoopSyncFixes (CineGateVerdict, CineGateHolds, CineGateReason, CineGateName, the verdict
// constants and the nested CineGateMonitor are internal; typeof(CoopSyncFixes) for the wiring), so build/gates/G9.ps1
// compiles them into the bound suite bound.SyncFixes against the CoopSyncFixes inside TwinCells.dll (mode cine-gate: the
// shipped bytes, through TwinCells.dll's InternalsVisibleTo of TwinCells.Tests.Parts), and the suite's driver
// (tests/offline/parts/19-SyncFixes/SyncFixesBound.cs, mode cine-gate-mutants) compiles this same file together with the
// 38 parts/19-SyncFixes sources, where `CoopSyncFixes` names the source type (CS0436), for the 51 source mutants of
// Alpha2's CineGate-Test-Mutants.ps1. Two more changes: CineGateCheckList writes one named result line per check
// ("PASS <name>", or "FAIL " and Alpha2's failure text) into the list RunCineGateChecks is given, and RunCineGateChecks
// takes that list. The 435 checks, their order, values and names are Alpha2's.
public static class CoopSyncFixesCineGateChecks
{
    sealed class CineGateCheckList
    {
        public int Count;public readonly List<string> Failed=new();public List<string> Lines=new();
        void Line(int failedBefore,string name){Lines.Add(Failed.Count>failedBefore?"FAIL "+Failed[Failed.Count-1]:"PASS "+name);}   // M1 B10a-cont: one result line per check
        public void That(bool ok,string name,string detail=null){int f=Failed.Count;Count++;if(!ok)Failed.Add(name+(detail==null?"":" ["+detail+"]"));Line(f,name);}
        public void Equal<T>(T actual,T expected,string name){int f=Failed.Count;Count++;if(!EqualityComparer<T>.Default.Equals(actual,expected))Failed.Add(name+" [expected <"+expected+">, actual <"+actual+">]");Line(f,name);}
        public void Throws<TE>(Action a,string name) where TE:Exception{int f=Failed.Count;Count++;try{a();Failed.Add(name+" [no exception]");}catch(TE){}catch(Exception e){Failed.Add(name+" [wrong exception "+e.GetType().Name+"]");}Line(f,name);}
    }

    // The plan's rule, written independently of the production code (PLAN-ALPHA2.md issue 12 "Fix (U2)"): keep the early
    // return only for a level change in progress: client, curCine != null, and one of: curCine is a LevelTransition;
    // !s_levelIdentityReady; the hero, its _level or currentLevel is null; hero._level pointer != currentLevel pointer.
    // Reason priority (which reason a hold reports): transition, identity, no level, branch. COOP_SYNC_DISABLE_CINEGATE=1
    // or the fault latch: the Alpha1 rule (hold during every cinematic).
    static int CineGateSpec(bool cine,bool alpha1,bool transition,bool ready,bool heroLive,long hero,long tracked)
    {
        if(!cine)return 0;
        if(alpha1)return 6;
        if(transition)return 2;
        if(!ready)return 3;
        if(!heroLive || hero==0 || tracked==0)return 4;
        if(hero!=tracked)return 5;
        return 1;
    }

    public static string[] RunCineGateChecks(List<string> lines)
    {
        var c=new CineGateCheckList{Lines=lines};
        CheckCineGateRule(c);
        CheckCineGateMonitor(c);
        CheckCineGateWiring(c);
        var report=new List<string>{"checks="+c.Count+" failed="+c.Failed.Count};
        report.AddRange(c.Failed.Select(f=>"FAILED: "+f));
        return report.ToArray();
    }

    // ------------------------------------------------------------------ 1. the rule
    static void CheckCineGateRule(CineGateCheckList c)
    {
        c.Equal(CineGateNone,0,"verdict none=0");c.Equal(CineGateOpen,1,"verdict open=1");c.Equal(CineGateHoldTransition,2,"verdict transition=2");
        c.Equal(CineGateHoldIdentity,3,"verdict identity=3");c.Equal(CineGateHoldNoLevel,4,"verdict no-level=4");c.Equal(CineGateHoldBranch,5,"verdict branch=5");
        c.Equal(CineGateHoldAlpha1,6,"verdict alpha1=6");c.Equal(CineGateVerdicts,7,"verdict count=7");
        var pointers=new (long Hero,long Tracked)[]{(0,0),(0,0x5000),(0x5000,0),(0x5000,0x5000),(0x5000,0x9000)};
        int cases=0;
        foreach(bool cine in new[]{false,true})foreach(bool alpha1 in new[]{false,true})foreach(bool transition in new[]{false,true})
        foreach(bool ready in new[]{false,true})foreach(bool heroLive in new[]{false,true})foreach(var p in pointers)
        {
            int expected=CineGateSpec(cine,alpha1,transition,ready,heroLive,p.Hero,p.Tracked);
            int actual=CineGateVerdict(cine,alpha1,transition,ready,heroLive,new IntPtr(p.Hero),new IntPtr(p.Tracked));
            string name="rule cine="+cine+" alpha1="+alpha1+" transition="+transition+" ready="+ready+" heroLive="+heroLive+" hero="+p.Hero.ToString("X")+" tracked="+p.Tracked.ToString("X");
            c.Equal(actual,expected,name);
            c.Equal(CineGateHolds(actual),expected>=2,name+" holds");
            cases++;
        }
        c.Equal(cases,160,"rule: every input combination enumerated");
        // Holds exactly for the five hold verdicts.
        for(int v=0;v<CineGateVerdicts;v++)c.Equal(CineGateHolds(v),v>=2,"holds("+v+")");
        c.That(!CineGateHolds(-1) && CineGateHolds(99),"holds outside the range: below none never, above alpha1 always");
        // Names: distinct, "held:" exactly for the holds, the documented reason words (used by the log lines).
        var names=Enumerable.Range(0,CineGateVerdicts).Select(CineGateName).ToArray();
        c.Equal(names.Distinct().Count(),CineGateVerdicts,"names distinct");
        c.Equal(string.Join(",",names),"none,open,held:level-transition,held:identity-not-ready,held:no-hero-level,held:branch-not-reconciled,held:alpha1-rule","names");
        c.Equal(CineGateReason(42),"unknown","reason of an unknown verdict");
        IntPtr main=new(0x0140ADF5),sub=new(0x026BBCFB),last=new(0x019ED395);
        // Named cases (PLAN-ALPHA2.md issue 12 / issue 10; client log of the 2026-11-12 playtest, audit run N5-bd-client-P).
        c.Equal(CineGateVerdict(true,false,false,true,true,main,main),CineGateOpen,"issue 12: a dialog / TierItemFound / chest scene in the hero's own, reconciled level keeps the consume open");
        c.Equal(CineGateVerdict(true,false,false,true,true,main,main),CineGateOpen,"issue 10 step 1: the Behemoth outro (a plain dc.GameCinematic on the boss level) keeps the consume open, so MOBDIE and the boss death watchdog run");
        c.Equal(CineGateVerdict(true,false,true,true,true,main,main),CineGateHoldTransition,"a normal door (LevelTransition) holds even with matching pointers and a ready identity");
        c.Equal(CineGateVerdict(true,false,true,false,false,IntPtr.Zero,IntPtr.Zero),CineGateHoldTransition,"a LevelTransition reports the transition reason first");
        c.Equal(CineGateVerdict(true,false,false,true,true,sub,main),CineGateHoldBranch,"Z-door: UseChallengeZDoor after activateSubLevel (hero in the sub-level, tracked parent) holds");
        c.Equal(CineGateVerdict(true,false,false,true,true,main,last),CineGateHoldBranch,"after a LevelTransition the tracked level is the last created sub-level until ReconcileActiveBranch: an arrival scene holds");
        c.Equal(CineGateVerdict(true,false,false,false,true,main,main),CineGateHoldIdentity,"rebuild_prepare (identity not ready) holds");
        c.Equal(CineGateVerdict(true,false,false,true,false,main,main),CineGateHoldNoLevel,"no live hero / destroyed level holds");
        c.Equal(CineGateVerdict(true,false,false,true,true,IntPtr.Zero,main),CineGateHoldNoLevel,"hero level null holds");
        c.Equal(CineGateVerdict(true,false,false,true,true,main,IntPtr.Zero),CineGateHoldNoLevel,"currentLevel null holds");
        c.Equal(CineGateVerdict(false,false,true,false,false,IntPtr.Zero,IntPtr.Zero),CineGateNone,"no cinematic: never held, whatever else is true");
        c.Equal(CineGateVerdict(false,true,false,true,true,main,main),CineGateNone,"no cinematic with the Alpha1 rule: not held (as Alpha1)");
        c.Equal(CineGateVerdict(true,true,false,true,true,main,main),CineGateHoldAlpha1,"Alpha1 rule: a dialog in the hero's own level is held (the Alpha1 behaviour)");
    }

    // ------------------------------------------------------------------ 2. the monitor
    static void CheckCineGateMonitor(CineGateCheckList c)
    {
        c.Equal(CineGateMonitor.FaultLimit,3,"fault limit 3");c.Equal(CineGateMonitor.LogBurst,12,"log burst 12 lines");c.Equal(CineGateMonitor.LogWindowMs,60000L,"log window 60 s");
        c.Equal(string.Join(",",CineGateMonitor.LongMarksMs),"20000,60000,180000","long-cinematic marks 20 s, 60 s, 180 s");
        IntPtr a=new(0xA0),b=new(0xB0),z=new(0xC0);
        // A dialog: 100 open frames over 9.2 s, then no cinematic.
        var m=new CineGateMonitor();
        c.That(!m.UseAlpha1 && !m.Latched && m.Faults==0 && m.Cine==IntPtr.Zero && m.Episodes==0,"fresh monitor");
        c.Equal(m.Observe(IntPtr.Zero,null,CineGateNone,0),null,"no cinematic and no episode: no line");
        c.Equal(m.Episodes,0L,"no cinematic: no episode");
        string first=m.Observe(a,"dc.GameCinematic",CineGateOpen,1000);
        c.Equal(first,null,"an episode starts without a line");
        c.That(m.Cine==a && m.Type=="dc.GameCinematic" && m.Verdict==CineGateOpen && m.Episodes==1,"episode opened with its first verdict");
        string any=null;for(int i=1;i<100;i++)any??=m.Observe(a,null,CineGateOpen,1000+i*92);
        c.Equal(any,null,"open frames of the same verdict: no line");
        c.Equal(m.Frames[CineGateOpen],100L,"dialog: 100 open frames");
        c.Equal(m.Observe(IntPtr.Zero,null,CineGateNone,10200),"Cinematic gate: dc.GameCinematic ended after 9.2 s; gate open on 100 frames, held on 0 frames","dialog end line");
        c.That(m.Cine==IntPtr.Zero && m.Type==null && m.Verdict==CineGateNone,"episode closed");
        c.Equal(m.Totals[CineGateOpen],100L,"totals keep the open frames");
        c.Equal(m.Observe(IntPtr.Zero,null,CineGateNone,10300),null,"after the end: no second end line");
        // A LevelTransition: held all along.
        string line=null;for(int i=0;i<50;i++)line??=m.Observe(b,"dc.cine.LevelTransition",CineGateHoldTransition,20000+i*40);
        c.Equal(line,null,"transition frames: no line");
        c.Equal(m.Observe(IntPtr.Zero,null,CineGateNone,22000),"Cinematic gate: dc.cine.LevelTransition ended after 2.0 s; gate open on 0 frames, held on 50 frames (level-transition 50)","transition end line");
        c.Equal(m.Frames[CineGateHoldTransition],50L,"frames of the closed episode stay readable until the next one");
        c.Equal(m.Episodes,2L,"two episodes");
        // A Z-door: open, then the hero changes level inside the scene.
        for(int i=0;i<10;i++)m.Observe(z,"dc.cine.UseChallengeZDoor",CineGateOpen,30000+i*50);
        c.Equal(m.Frames[CineGateHoldTransition],0L,"a new episode clears the frame counts");
        c.Equal(m.Observe(z,null,CineGateHoldBranch,30500),"Cinematic gate: dc.cine.UseChallengeZDoor now held:branch-not-reconciled after 0.5 s (was open)","verdict change line");
        c.Equal(m.Verdict,CineGateHoldBranch,"current verdict follows the change");
        for(int i=0;i<5;i++)c.Equal(m.Observe(z,null,CineGateHoldBranch,30600+i*50),null,"same verdict again: no line "+i);
        // Switching to another cinematic without a frame in between closes the first.
        c.Equal(m.Observe(a,"dc.cine.AfterZDoor",CineGateHoldBranch,31000),"Cinematic gate: dc.cine.UseChallengeZDoor ended after 1.0 s; gate open on 10 frames, held on 6 frames (branch-not-reconciled 6)","switch closes the previous cinematic");
        c.That(m.Cine==a && m.Type=="dc.cine.AfterZDoor" && m.Episodes==4 && m.Frames[CineGateHoldBranch]==1 && m.Frames[CineGateOpen]==0,"switch opens the next cinematic");
        c.Equal(m.Totals[CineGateOpen],110L,"totals: open frames of all episodes");
        c.Equal(m.Totals[CineGateHoldBranch],7L,"totals: branch frames of all episodes");
        c.Equal(m.Observe(a,null,CineGateHoldIdentity,31100),"Cinematic gate: dc.cine.AfterZDoor now held:identity-not-ready after 0.1 s (was held:branch-not-reconciled)","held to held change line");
        c.Equal(m.Observe(IntPtr.Zero,null,CineGateNone,31200),"Cinematic gate: dc.cine.AfterZDoor ended after 0.2 s; gate open on 0 frames, held on 2 frames (identity-not-ready 1, branch-not-reconciled 1)","end line lists every reason");
        // Bad verdicts are refused and change nothing.
        long episodes=m.Episodes;
        c.Throws<ArgumentOutOfRangeException>(()=>m.Observe(a,"x",CineGateVerdicts,40000),"verdict above the range refused");
        c.Throws<ArgumentOutOfRangeException>(()=>m.Observe(a,"x",-1,40000),"verdict below the range refused");
        c.That(m.Episodes==episodes && m.Cine==IntPtr.Zero,"a refused verdict opens nothing");
        // A cinematic that never ends (the Behemoth outro of issue 10): one line at 20 s, 60 s and 180 s, then none.
        var lg=new CineGateMonitor();var longLines=new List<string>();
        for(long t=0;t<=400000;t+=1000){var l=lg.Observe(a,"dc.GameCinematic",CineGateOpen,t);if(l!=null)longLines.Add(l);}
        c.Equal(longLines.Count,3,"long cinematic: three lines in 400 s");
        c.Equal(longLines.ElementAtOrDefault(0),"Cinematic gate: dc.GameCinematic running for 20.0 s; gate open on 21 frames, held on 0 frames","long cinematic: the 20 s line");
        c.That(longLines.ElementAtOrDefault(1)?.StartsWith("Cinematic gate: dc.GameCinematic running for 60.0 s;")==true,"long cinematic: the 60 s line",longLines.ElementAtOrDefault(1));
        c.That(longLines.ElementAtOrDefault(2)?.StartsWith("Cinematic gate: dc.GameCinematic running for 180.0 s;")==true,"long cinematic: the 180 s line",longLines.ElementAtOrDefault(2));
        // Rate limit: 12 lines per 60 s window; the next written line reports the suppressed count.
        var rl=new CineGateMonitor();var written=0;string thirteenth="unset";
        for(int i=0;i<13;i++)
        {
            rl.Observe(new IntPtr(0x100+i),"dc.GameCinematic",CineGateOpen,1000+i*1000);
            var l=rl.Observe(IntPtr.Zero,null,CineGateNone,1500+i*1000);
            if(l!=null)written++;if(i==12)thirteenth=l;
        }
        c.Equal(written,12,"rate limit: 12 lines in the window");c.Equal(thirteenth,null,"rate limit: the 13th line is suppressed");
        c.Equal(rl.LinesSuppressed,1L,"rate limit: one suppressed line counted");c.Equal(rl.LinesWritten,12L,"rate limit: 12 lines counted");
        rl.Observe(new IntPtr(0x200),"dc.GameCinematic",CineGateOpen,61000);
        c.Equal(rl.Observe(IntPtr.Zero,null,CineGateNone,61500),"Cinematic gate: dc.GameCinematic ended after 0.5 s; gate open on 1 frames, held on 0 frames (+1 gate lines suppressed)","rate limit: the next window reports the suppressed line");
        rl.Observe(new IntPtr(0x201),"dc.GameCinematic",CineGateOpen,62000);
        c.Equal(rl.Observe(IntPtr.Zero,null,CineGateNone,62500),"Cinematic gate: dc.GameCinematic ended after 0.5 s; gate open on 1 frames, held on 0 frames","rate limit: reported once");
        var back=new CineGateMonitor();int backLines=0;
        for(int i=0;i<12;i++){back.Observe(new IntPtr(0x300+i),"T",CineGateOpen,100000+i*100);if(back.Observe(IntPtr.Zero,null,CineGateNone,100050+i*100)!=null)backLines++;}
        c.Equal(backLines,12,"rate limit: a full window");
        back.Observe(b,"T",CineGateOpen,5000);   // the clock went backwards (TickCount64 never does; defensive)
        c.That(back.Observe(IntPtr.Zero,null,CineGateNone,5100)!=null,"rate limit: a clock that goes backwards opens a new window");
        // Faults: two held frames with a limited line each, the third latches the Alpha1 rule (logged once), then no
        // more latch lines.
        var f=new CineGateMonitor();
        c.Equal(f.Fault(new InvalidOperationException("boom"),1000),"Cinematic gate: fault 1 (InvalidOperationException: boom); this frame held","first fault line");
        c.That(!f.Latched && !f.UseAlpha1,"one fault does not latch");
        c.Equal(f.Fault(new NullReferenceException("x"),2000),"Cinematic gate: fault 2 (NullReferenceException: x); this frame held","second fault line");
        c.That(!f.Latched,"two faults do not latch");
        c.Equal(f.Fault(new InvalidCastException("y"),3000),"Cinematic gate: fault 3 (InvalidCastException: y); fell back to the Alpha1 hold rule until the game restarts","third fault latches");
        c.That(f.Latched && f.UseAlpha1 && f.Faults==3,"latched: the Alpha1 rule from now on");
        c.Equal(f.Fault(null,4000),"Cinematic gate: fault 4 (unknown); this frame held","later faults never repeat the latch line");
        c.That(f.Faults==4 && f.LastFault=="unknown","fault count and last fault kept");
        var many=new CineGateMonitor();int faultLines=0;for(int i=0;i<40;i++)if(many.Fault(new Exception("e"),1000+i)!=null)faultLines++;
        c.Equal(faultLines,13,"40 faults in one window: the latch line plus 12 limited lines");
        var off=new CineGateMonitor{Alpha1Rule=true};
        c.That(off.UseAlpha1 && !off.Latched,"COOP_SYNC_DISABLE_CINEGATE=1: the Alpha1 rule without a latch");
        c.Equal(off.Observe(a,"dc.GameCinematic",CineGateHoldAlpha1,0),null,"Alpha1 episode starts quietly");
        c.Equal(off.Observe(IntPtr.Zero,null,CineGateNone,9000),"Cinematic gate: dc.GameCinematic ended after 9.0 s; gate open on 0 frames, held on 1 frames (alpha1-rule 1)","Alpha1 episode end line");
    }

    // ------------------------------------------------------------------ 3. the wiring (compiled IL)
    // In a nested type: a static field of CoopSyncFixes itself would run its type initializer, which needs the game.
    static class CineGateOpTable
    {
        internal static readonly Dictionary<short,OpCode> Ops=typeof(OpCodes).GetFields(BindingFlags.Public|BindingFlags.Static)
            .Where(x=>x.FieldType==typeof(OpCode)).Select(x=>(OpCode)x.GetValue(null)).GroupBy(o=>o.Value).ToDictionary(g=>g.Key,g=>g.First());
    }
    sealed class CineGateIl {public readonly List<string> Calls=new(),Types=new(),Strings=new(),Fields=new(),Stores=new(),Unresolved=new();public int Catches;}
    static CineGateIl ReadCineGateIl(MethodInfo m)
    {
        var r=new CineGateIl();var body=m.GetMethodBody();var il=body.GetILAsByteArray();int i=0;
        r.Catches=body.ExceptionHandlingClauses.Count(x=>x.Flags==ExceptionHandlingClauseOptions.Clause && x.CatchType==typeof(Exception));
        while(i<il.Length)
        {
            short v=il[i++];if(v==0xFE)v=(short)(0xFE00|il[i++]);
            var op=CineGateOpTable.Ops[v];int token=0;
            switch(op.OperandType)
            {
                case OperandType.InlineNone:break;
                case OperandType.ShortInlineBrTarget:case OperandType.ShortInlineI:case OperandType.ShortInlineVar:i+=1;break;
                case OperandType.InlineVar:i+=2;break;
                case OperandType.InlineI8:case OperandType.InlineR:i+=8;break;
                case OperandType.InlineSwitch:i+=4+4*BitConverter.ToInt32(il,i);break;
                default:token=BitConverter.ToInt32(il,i);i+=4;break;
            }
            try
            {
                if(op.OperandType==OperandType.InlineMethod)r.Calls.Add(Describe(m.Module.ResolveMethod(token)));
                else if(op==OpCodes.Isinst || op==OpCodes.Castclass)r.Types.Add(m.Module.ResolveType(token).FullName);
                else if(op==OpCodes.Ldstr)r.Strings.Add(m.Module.ResolveString(token));
                else if(op.OperandType==OperandType.InlineField)
                {
                    var fi=m.Module.ResolveField(token);var name=fi.DeclaringType?.Name+"."+fi.Name;
                    (op==OpCodes.Stfld || op==OpCodes.Stsfld?r.Stores:r.Fields).Add(name);
                }
            }
            catch(Exception e){r.Unresolved.Add(op.Name+" 0x"+token.ToString("X8")+": "+e.GetType().Name);}
        }
        return r;
    }
    static string Describe(MethodBase m)=>m.DeclaringType?.Name+"."+m.Name;
    static void CheckCineGateWiring(CineGateCheckList c)
    {
        const BindingFlags S=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
        var t=typeof(CoopSyncFixes);
        var wait=t.GetMethod("WaitForManifestBindings",S);var hold=t.GetMethod("HoldConsumeForCinematic",S);var init=t.GetMethod("InitializeManifests",S);
        c.That(wait!=null && hold!=null && init!=null,"wiring: WaitForManifestBindings, HoldConsumeForCinematic and InitializeManifests exist");
        if(wait==null || hold==null || init==null)return;
        c.That(hold.ReturnType==typeof(bool) && hold.GetParameters().Length==0,"wiring: HoldConsumeForCinematic is bool()");
        var w=ReadCineGateIl(wait);var h=ReadCineGateIl(hold);var n=ReadCineGateIl(init);
        c.Equal(w.Unresolved.Count+h.Unresolved.Count+n.Unresolved.Count,0,"wiring: every IL operand resolves ("+string.Join("; ",w.Unresolved.Concat(h.Unresolved).Concat(n.Unresolved))+")");
        // WaitForManifestBindings: the switch, the role and the new rule; the Alpha1 curCine read is gone; the tail is unchanged.
        c.That(w.Strings.Contains("ACTIVATION") && w.Calls.Contains("CoopSyncFixes.Disabled"),"wiring: the hold still honours COOP_SYNC_DISABLE_ACTIVATION",string.Join(",",w.Strings));
        c.That(w.Calls.Contains("NetNode.get_IsHost"),"wiring: the hold is client only (IsHost read)");
        c.That(w.Calls.Contains("CoopSyncFixes.HoldConsumeForCinematic"),"wiring: WaitForManifestBindings asks HoldConsumeForCinematic",string.Join(",",w.Calls));
        c.That(!w.Calls.Contains("Game.get_curCine"),"wiring: WaitForManifestBindings no longer holds on any curCine (the Alpha1 rule)");
        c.That(w.Calls.Contains("CoopSyncFixes.EnsureClientActivation") && w.Calls.Contains("CoopSyncFixes.WireConsumeReady") && w.Calls.Contains("CoopSyncFixes.PendingWorld"),"wiring: the tail (activation, wire, pending world) is unchanged");
        c.That(w.Calls.IndexOf("CoopSyncFixes.HoldConsumeForCinematic")<w.Calls.IndexOf("CoopSyncFixes.EnsureClientActivation"),"wiring: the cinematic hold comes before the tail");
        // HoldConsumeForCinematic: the reads the plan names, the rule, the monitor and a catch.
        c.That(h.Calls.Contains("Game.get_curCine") && h.Calls.Contains("Game.get_hero") && h.Calls.Contains("Entity.get__level"),"wiring: reads curCine, hero and hero._level",string.Join(",",h.Calls));
        c.That(h.Types.Contains("dc.cine.LevelTransition"),"wiring: tests curCine is dc.cine.LevelTransition",string.Join(",",h.Types));
        c.That(h.Strings.Contains("currentLevel") && h.Strings.Contains("s_levelIdentityReady"),"wiring: reads the base mod's currentLevel and s_levelIdentityReady",string.Join(",",h.Strings));
        c.That(h.Calls.Contains("Process.get_destroyed") || h.Calls.Contains("Entity.get_destroyed") || h.Calls.Count(x=>x.EndsWith(".get_destroyed"))>=2,"wiring: a destroyed hero or level is not live");
        c.That(h.Calls.Count(x=>x.EndsWith(".get_HashlinkPointer"))>=3,"wiring: compares native pointers (hero level, tracked level, cinematic)");
        c.That(h.Calls.Contains("CoopSyncFixes.CineGateVerdict") && h.Calls.Contains("CoopSyncFixes.CineGateHolds"),"wiring: decides with CineGateVerdict / CineGateHolds");
        c.That(h.Calls.Contains("CineGateMonitor.get_UseAlpha1"),"wiring: honours the Alpha1 switch and the fault latch");
        c.That(h.Calls.Count(x=>x=="CineGateMonitor.Observe")==2 && h.Calls.Count(x=>x=="CineGateMonitor.Fault")==2,"wiring: observes every frame (open and close) and reports faults on both paths");
        c.That(h.Catches>=2,"wiring: both paths catch every exception","catch clauses "+h.Catches);
        c.That(h.Calls.Contains("CoopSyncFixes.LogCineGate"),"wiring: logs through LogCineGate");
        // InitializeManifests: the patch target, the switch and the mode line.
        c.That(n.Strings.Contains("RunClientIncomingFrameConsume") && n.Strings.Contains("WaitForManifestBindings"),"wiring: RunClientIncomingFrameConsume still gets the WaitForManifestBindings prefix");
        c.That(n.Strings.Contains("CINEGATE") && n.Stores.Contains("CineGateMonitor.Alpha1Rule"),"wiring: COOP_SYNC_DISABLE_CINEGATE sets the Alpha1 rule",string.Join(",",n.Stores));
        c.That(n.Strings.Any(x=>x.StartsWith("[CoopSyncFixes] Cinematic gate: ")) && n.Strings.Contains("incoming mob sync held during a cinematic only while a level change is in progress"),"wiring: the mode line");
    }
}
