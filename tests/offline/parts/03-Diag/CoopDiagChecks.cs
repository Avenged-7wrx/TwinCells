using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using R=CoopDiagRules;

// Managed checks of the pure CoopDiag rules (no game). Compiled with source\CoopDiagRules.cs by Test-Managed.ps1.
public static class CoopDiagChecks
{
    public static List<string> Run(out int total)
    {
        var failed=new List<string>();int count=0;
        void Check(string name,bool ok){count++;if(!ok)failed.Add(name);}

        // Heartbeat period parsing.
        Check("period-default",R.ParseHeartbeatSeconds(null)==5&&R.ParseHeartbeatSeconds("")==5&&R.ParseHeartbeatSeconds("  ")==5);
        Check("period-garbage-default",R.ParseHeartbeatSeconds("x")==5&&R.ParseHeartbeatSeconds("2.5")==5&&R.ParseHeartbeatSeconds("0x10")==5);
        Check("period-clamped-low",R.ParseHeartbeatSeconds("0")==1&&R.ParseHeartbeatSeconds("-9")==1);
        Check("period-clamped-high",R.ParseHeartbeatSeconds("61")==60&&R.ParseHeartbeatSeconds("100000")==60);
        Check("period-accepted",R.ParseHeartbeatSeconds("1")==1&&R.ParseHeartbeatSeconds(" 2 ")==2&&R.ParseHeartbeatSeconds("60")==60);
        Check("period-idle-minute",R.PeriodSeconds(false,5)==60&&R.PeriodSeconds(true,5)==5&&R.PeriodSeconds(false,60)==60&&R.PeriodSeconds(true,2)==2);
        Check("switch-exactly-1",R.IsOn("1")&&!R.IsOn("true")&&!R.IsOn("0")&&!R.IsOn(null)&&!R.IsOn(" 1"));
        Check("switch-names",R.DisableSwitch=="COOP_DIAG_DISABLE"&&R.TimingSwitch=="COOP_DIAG_TIMING_DISABLE"&&R.WatchdogSwitch=="COOP_DIAG_WATCHDOG_DISABLE"&&R.BossSwitch=="COOP_DIAG_BOSS_DISABLE");

        // Issue 13: the build-text number is tool.$DLC.installMask (bit i = DLCId index i).
        Check("dlc-names-order",string.Join(",",R.DlcNames)=="RiseOfTheGiant,BadSeed,FatalFalls,TheQueenAndTheSea,Purple");
        Check("dlc-steam-ids",string.Join(",",R.DlcSteamAppIds)=="1046440,1204130,1451460,1580050,2101430"&&R.DlcSteamAppIds.Distinct().Count()==5);
        Check("dlc-mask-0",R.DescribeDlcMask(0)=="0:none");
        Check("dlc-mask-3-owner",R.DescribeDlcMask(3)=="3:RiseOfTheGiant+BadSeed");
        Check("dlc-mask-31-friend",R.DescribeDlcMask(31)=="31:RiseOfTheGiant+BadSeed+FatalFalls+TheQueenAndTheSea+Purple");
        Check("dlc-mask-16-purple-only",R.DescribeDlcMask(16)=="16:Purple");
        Check("dlc-mask-unknown-bit",R.DescribeDlcMask(32)=="32:bit5"&&R.DescribeDlcMask(33)=="33:RiseOfTheGiant+bit5");
        Check("dlc-mask-negative",R.DescribeDlcMask(int.MinValue).EndsWith("bit31")&&R.DescribeDlcMask(-1).Contains("Purple"));
        Check("dlc-difference-3-vs-31",R.DlcDifference(3,31)=="28:FatalFalls+TheQueenAndTheSea+Purple"&&R.DlcDifference(31,3)=="28:FatalFalls+TheQueenAndTheSea+Purple");
        Check("dlc-difference-equal-empty",R.DlcDifference(3,3)==""&&R.DlcDifference(0,0)=="");

        // Log-safe tokens.
        Check("clean-null","-"==R.Clean(null)&&"-"==R.Clean(""));
        Check("clean-keeps-type-names",R.Clean("dc.cine.LevelTransition")=="dc.cine.LevelTransition"&&R.Clean("DeadCellsMultiplayerMod.DeadBase")=="DeadCellsMultiplayerMod.DeadBase");
        Check("clean-replaces-spaces-and-braces",R.Clean("DualSense Wireless Controller")=="DualSense_Wireless_Controller"&&R.Clean("{a}=b c")=="_a__b_c");
        Check("clean-no-newline",!R.Clean("a\nb\rc\td").Any(ch=>ch=='\n'||ch=='\r'||ch=='\t'||ch==' '));
        Check("clean-cap",R.Clean(new string('x',200),10).Length==10&&R.Clean("abc",0)=="a");
        Check("clean-unicode",R.Clean("Padé中")=="Pad__");
        Check("short-type",R.ShortType("dc.en.mob.boss.Behemoth")=="Behemoth"&&R.ShortType("Behemoth")=="Behemoth"&&R.ShortType("x.")=="x."&&R.ShortType(null)=="-");
        Check("ms-format",R.Ms(1.234)=="1.23"&&R.Ms(0)=="0.00"&&R.Ms(double.NaN)=="-"&&R.Ms(double.PositiveInfinity)=="-");
        Check("sec-format",R.Sec(5)=="5.0"&&R.Sec(-1)=="-"&&R.Sec(double.NaN)=="-");

        // Boss target owner (issue 9 trace).
        Check("owner-none",R.TargetOwner(true,false,false,null)=="none"&&R.TargetOwner(true,true,true,"x")=="none");
        Check("owner-host",R.TargetOwner(false,true,false,"dc.en.Hero")=="host");
        Check("owner-client",R.TargetOwner(false,false,true,"DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing")=="client");
        Check("owner-host-wins-over-avatar",R.TargetOwner(false,true,true,"x")=="host");
        Check("owner-other",R.TargetOwner(false,false,false,"dc.en.mob.Zombie")=="other:Zombie");
        Check("owner-other-clean",R.TargetOwner(false,false,false,"a.b c{d}")=="other:b_c_d_");

        // Boss trace decision.
        Check("boss-trace-host-downed-boss-level",R.ShouldTraceBoss(true,true,true,1.0,0));
        Check("boss-trace-not-client",!R.ShouldTraceBoss(false,true,true,5,0));
        Check("boss-trace-not-without-downed",!R.ShouldTraceBoss(true,false,true,5,0));
        Check("boss-trace-not-off-boss-level",!R.ShouldTraceBoss(true,true,false,5,0));
        Check("boss-trace-rate",!R.ShouldTraceBoss(true,true,true,0.99,0)&&R.ShouldTraceBoss(true,true,true,double.MaxValue,0));
        Check("boss-trace-episode-cap",R.ShouldTraceBoss(true,true,true,5,R.BossTraceMaxPerEpisode-1)&&!R.ShouldTraceBoss(true,true,true,5,R.BossTraceMaxPerEpisode));

        // HostFlush steps (OnFrameUpdateCore order) and the spike threshold of the base mod.
        Check("steps-order",string.Join(",",R.StepNames)=="dirty,bossScan,registry,priority,tombstone,activation"&&R.StepCount==R.StepNames.Length);
        Check("flush-total-five-steps",R.FlushTotal(new double[]{1,2,3,4,5,100})==15);
        Check("flush-spike-threshold",R.IsFlushSpike(6.0)&&!R.IsFlushSpike(5.999)&&R.FlushSpikeMs==6.0);

        // Heartbeat line: stable keys, one token per value, no line breaks.
        var b=new CoopDiagBeat{Seq=7,Role="client",UpSeconds=65.04,WindowSeconds=5.01,Frames=300,ReadyFrames=0,MaxGapMs=34.5,Level="Bridge",SubLevel=0,LevelToken="12",
            RoomLevel="Bridge",RoomToken=0,LevelEpoch=9,Cine="dc.GameCinematic",CineUid=4711,CineAgeSeconds=75.2,LocalDowned=0,RemoteDowned=0,RxAgeSeconds=0.05,RxCount=812,
            DlcMask=31,DlcDirty=false,Pad="DualSense Wireless Controller",Boss="Behemoth:1/4000:aim.client:nem.host",Faults=0};
        string line=R.FormatHeartbeat(b);
        Check("hb-prefix",line.StartsWith("[CoopDiag] HB #7 "));
        var keys=new[]{"role","up","win","fr","ready","gap","lvl","sub","tok","room","ep","cine","cuid","cage","down","rdown","rx","rxn","dlc","pad","boss","f"};
        var pairs=line.Substring("[CoopDiag] HB #7 ".Length).Split(' ');
        Check("hb-keys-in-order",pairs.Length==keys.Length&&pairs.Select(p=>p.Split('=')[0]).SequenceEqual(keys));
        Check("hb-each-value-one-token",pairs.All(p=>p.Count(c=>c=='=')==1&&p.Split('=')[1].Length>0));
        Check("hb-values",line.Contains(" role=client ")&&line.Contains(" fr=300 ")&&line.Contains(" ready=0 ")&&line.Contains(" cine=dc.GameCinematic ")&&line.Contains(" cuid=4711 ")
            &&line.Contains(" cage=75.2 ")&&line.Contains(" rx=0.05 ")&&line.Contains(" dlc=31 ")&&line.Contains(" pad=DualSense_Wireless_Controller ")&&line.EndsWith(" f=0"));
        Check("hb-no-line-break",!line.Contains('\n')&&!line.Contains('\r'));
        var empty=new CoopDiagBeat{Seq=1};string e=R.FormatHeartbeat(empty);
        Check("hb-unknowns-dashed",e.Contains(" lvl=- ")&&e.Contains(" sub=- ")&&e.Contains(" cine=- ")&&e.Contains(" cuid=- ")&&e.Contains(" cage=- ")&&e.Contains(" down=- ")
            &&e.Contains(" rx=- ")&&e.Contains(" dlc=- ")&&e.Contains(" pad=- ")&&e.Contains(" boss=- "));
        Check("hb-dirty-mask",R.FormatHeartbeat(new CoopDiagBeat{Seq=1,DlcMask=3,DlcDirty=true}).Contains(" dlc=3d "));
        // The runner's critical-line regex must never match a normal heartbeat or content line.
        var critical=new Regex("(?i)\\bFTL\\]|(?-i: ERR\\])|Null access|AccessViolationException|Unhandled exception|SEHException|\\[(CoopDiag)\\].*(Initialization failed|check failed|fell back|differs from a fresh|Frame skipped|failed to start|switched off)");
        Check("hb-not-critical",!critical.IsMatch(line)&&!critical.IsMatch(e));

        // Stat, limiter, fault gate.
        var st=new CoopDiagStat();st.Add(2);st.Add(4);st.Add(9);
        Check("stat",st.Count==3&&st.Max==9&&Math.Abs(st.Avg-5)<1e-9&&st.ToString()=="3/5.00/9.00");
        st.Reset();Check("stat-reset",st.Count==0&&st.Max==0&&st.ToString()=="0/0.00/0.00");
        var lim=new CoopDiagLimiter(2.0);
        Check("limiter-first",lim.Allow(100,out int s0)&&s0==0);
        Check("limiter-holds",!lim.Allow(100.5,out _)&&!lim.Allow(101.9,out _));
        Check("limiter-reports-held",lim.Allow(102.0,out int s1)&&s1==2);
        Check("limiter-held-reset",!lim.Allow(103,out _)&&lim.Allow(104.1,out int s2)&&s2==1);
        var g=new CoopDiagFaultGate("t");
        Check("gate-not-early",!g.Fault()&&!g.Fault()&&!g.Tripped);
        Check("gate-trips-third-in-row",g.Fault()&&g.Tripped);
        Check("gate-trips-once",!g.Fault()&&g.Total==4);
        var g2=new CoopDiagFaultGate("t2");bool trippedEarly=false;
        for(int i=0;i<R.MaxTotalFaults-1;i++){trippedEarly|=g2.Fault();g2.Ok();}
        Check("gate-ok-resets-consecutive",!trippedEarly&&!g2.Tripped);
        Check("gate-trips-on-total",g2.Fault()&&g2.Tripped);

        // Watchdog state machine (ticks: frequency 1000 => 1 tick = 1 ms).
        var w=new CoopDiagStallTracker(3.0,1000);
        Check("wd-threshold",w.ThresholdTicks==3000);
        Check("wd-no-report-before-first-frame",!w.Poll(10_000,out _));
        w.Frame(1000,out long gap0,out bool end0);Check("wd-first-frame",gap0==0&&!end0);
        w.Frame(1016,out long gap1,out bool end1);Check("wd-frame-gap",gap1==16&&!end1);
        Check("wd-no-report-at-2999",!w.Poll(1016+2999,out long sil)&&sil==2999);
        Check("wd-report-at-3000",w.Poll(1016+3000,out long sil2)&&sil2==3000);
        Check("wd-report-once",!w.Poll(1016+5000,out _)&&!w.Poll(1016+9000,out _));
        w.Frame(1016+4200,out long gap2,out bool end2);Check("wd-ended-with-gap",end2&&gap2==4200);
        Check("wd-rearmed",!w.Poll(1016+4200+100,out _)&&w.Poll(1016+4200+3100,out _));
        w.Frame(1016+4200+3200,out _,out bool end3);Check("wd-second-stall-ends",end3);
        // A claim racing with a frame: the poll read an old frame, a frame arrives, the claim is undone or the end is silent.
        var w2=new CoopDiagStallTracker(3.0,1000);w2.Frame(1,out _,out _);
        w2.Frame(2,out _,out bool endFast);Check("wd-fast-frame-no-end",!endFast);
        bool claimed=w2.Poll(4000,out _);w2.Frame(4001,out long g4,out bool end4);Check("wd-claim-then-frame",claimed&&end4&&g4==3999);
        // Threads: frames on one thread, polls on another; never more ends than reports.
        var w3=new CoopDiagStallTracker(0.001,1_000_000);long reports=0,ends=0;var stop=false;
        var poller=new Thread(()=>{while(!Volatile.Read(ref stop)){if(w3.Poll(DateTime.UtcNow.Ticks/10,out _))Interlocked.Increment(ref reports);}});
        poller.Start();
        for(int i=0;i<20000;i++){w3.Frame(DateTime.UtcNow.Ticks/10,out _,out bool en);if(en)ends++;if(i%2000==0)Thread.Sleep(3);}
        Volatile.Write(ref stop,true);poller.Join();w3.Frame(DateTime.UtcNow.Ticks/10+10_000,out _,out bool last);if(last)ends++;
        Check("wd-threads-ends-le-reports",ends<=Interlocked.Read(ref reports)&&Interlocked.Read(ref reports)>0);

        total=count;return failed;
    }
}
