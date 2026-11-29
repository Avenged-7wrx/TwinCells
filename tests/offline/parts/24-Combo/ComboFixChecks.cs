using System;
using System.Collections.Generic;
using R=ComboFixRules;

// Managed checks of the pure CoopComboFix rules (source\ComboFixRules.cs). No game assemblies. Test-Managed.ps1 calls
// Run() and prints "ComboFixChecks: PASS" or the failed names; Test-Mutants.ps1 requires every mutant to fail here.
public static class ComboFixChecks
{
    static readonly List<string> Failed=new();
    static int _count;
    static void Check(string name,bool ok){_count++;if(!ok){Failed.Add(name);Console.WriteLine("  FAILED "+name);}}
    static bool Near(double a,double b)=>Math.Abs(a-b)<=1e-12*Math.Max(1,Math.Abs(b));
    public static int Run()
    {
        Failed.Clear();_count=0;
        Switches();PartA();PerStack();ClientHints();HostPerks();Wire();Link();Answers();Faults();Logging();
        Console.WriteLine("  ComboFixChecks ran "+_count+" checks");
        if(_count<120){Console.WriteLine("  FAILED too few checks ran: "+_count);return Math.Max(1,Failed.Count);}
        return Failed.Count;
    }

    static void Switches()
    {
        Check("switch-names",R.KillSwitch=="COOP_COMBO_DISABLE"&&R.PartBSwitch=="COOP_COMBO_PARTB_DISABLE");
        Check("switch-one-only",R.SwitchSet("1")&&!R.SwitchSet("0")&&!R.SwitchSet("")&&!R.SwitchSet(null)&&!R.SwitchSet("true")&&!R.SwitchSet(" 1"));
        Check("constants",R.ComboAffect==132&&R.NoPerkBonusTag==27&&R.MaxFactor==4.0&&R.MaxPerStack==1.0&&R.MaxStacks==1000);
    }

    static void PartA()
    {
        Check("direct-normal-hit-runs",R.DirectHitVerdict(0,0,false)==R.Skip.None);
        Check("direct-replay-skipped",R.DirectHitVerdict(1,0,false)==R.Skip.Replay);
        Check("direct-nested-replay-skipped",R.DirectHitVerdict(2,0,false)==R.Skip.Replay);
        Check("direct-boss-finish-skipped",R.DirectHitVerdict(0,1,false)==R.Skip.BossFinish);
        Check("direct-king-skipped",R.DirectHitVerdict(0,0,true)==R.Skip.King);
        Check("direct-replay-wins-over-boss",R.DirectHitVerdict(1,1,true)==R.Skip.Replay);
        Check("direct-boss-wins-over-king",R.DirectHitVerdict(0,1,true)==R.Skip.BossFinish);
        Check("direct-negative-depth-runs",R.DirectHitVerdict(-1,-1,false)==R.Skip.None);
    }

    static void PerStack()
    {
        // ComboCount.setValue(n, 1 + k*n): k = 0.02 + 0.001*tier.
        Check("k-from-hud",R.TryPerStack(1,1.021,out var k1)&&Near(k1,0.021));
        Check("k-from-hud-many",R.TryPerStack(10,1.21,out var k10)&&Near(k10,0.021));
        Check("k-zero-allowed",R.TryPerStack(3,1.0,out var k0)&&k0==0);
        Check("k-reset-call-ignored",!R.TryPerStack(0,1.0,out _));
        Check("k-negative-stacks-ignored",!R.TryPerStack(-1,1.5,out _));
        Check("k-mult-below-one-ignored",!R.TryPerStack(2,0.99,out _));
        Check("k-nan-ignored",!R.TryPerStack(2,double.NaN,out _));
        Check("k-inf-ignored",!R.TryPerStack(2,double.PositiveInfinity,out _));
        Check("k-too-large-ignored",!R.TryPerStack(1,2.5,out _));
        Check("k-max-allowed",R.TryPerStack(1,2.0,out var kmax)&&kmax==1.0);
        Check("k-too-many-stacks-ignored",!R.TryPerStack(1001,1.5,out _));
        Check("k-out-zero-on-refusal",!R.TryPerStack(0,1.5,out var kz)&&kz==0);
        Check("term-no-stacks-zero",R.Term(0,false,0)==0&&R.Term(-3,true,0.02)==0);
        Check("term-known",Near(R.Term(5,true,0.021),0.105));
        Check("term-unknown-nan",double.IsNaN(R.Term(5,false,0.021)));
        Check("term-bad-k-nan",double.IsNaN(R.Term(5,true,double.NaN))&&double.IsNaN(R.Term(5,true,-0.1))&&double.IsNaN(R.Term(5,true,1.5)));
        Check("term-too-many-nan",double.IsNaN(R.Term(1001,true,0.02)));
        Check("term-matches-hud",R.TryPerStack(7,1+0.023*7,out var k7)&&Near(1+R.Term(7,true,k7),1+0.023*7));
    }

    static void ClientHints()
    {
        double f;
        Check("hint-scaled",R.ClientHint(true,true,true,10,true,false,5,true,0.02,out f)==R.HintVerdict.Scaled&&Near(f,1.1));
        Check("hint-part-off",R.ClientHint(false,true,true,10,true,false,5,true,0.02,out f)==R.HintVerdict.PartOff&&f==1);
        Check("hint-host-role",R.ClientHint(true,false,true,10,true,false,5,true,0.02,out f)==R.HintVerdict.NotClient&&f==1);
        Check("hint-unsupported",R.ClientHint(true,true,false,10,true,false,5,true,0.02,out f)==R.HintVerdict.Unsupported&&f==1);
        Check("hint-zero",R.ClientHint(true,true,true,0,true,false,5,true,0.02,out f)==R.HintVerdict.NoHint&&f==1);
        Check("hint-negative",R.ClientHint(true,true,true,-3,true,false,5,true,0.02,out f)==R.HintVerdict.NoHint);
        Check("hint-nan",R.ClientHint(true,true,true,double.NaN,true,false,5,true,0.02,out f)==R.HintVerdict.NoHint);
        Check("hint-inf",R.ClientHint(true,true,true,double.PositiveInfinity,true,false,5,true,0.02,out f)==R.HintVerdict.NoHint);
        Check("hint-not-own-hero",R.ClientHint(true,true,true,10,false,false,5,true,0.02,out f)==R.HintVerdict.NotOwnHero&&f==1);
        Check("hint-no-perk-tag",R.ClientHint(true,true,true,10,true,true,5,true,0.02,out f)==R.HintVerdict.NoPerkBonus&&f==1);
        Check("hint-no-stacks",R.ClientHint(true,true,true,10,true,false,0,true,0.02,out f)==R.HintVerdict.NoStacks&&f==1);
        Check("hint-k-unknown",R.ClientHint(true,true,true,10,true,false,5,false,0,out f)==R.HintVerdict.PerStackUnknown&&f==1);
        Check("hint-cap",R.ClientHint(true,true,true,10,true,false,1000,true,1.0,out f)==R.HintVerdict.Scaled&&f==R.MaxFactor);
        Check("hint-just-under-cap",R.ClientHint(true,true,true,10,true,false,100,true,0.02,out f)==R.HintVerdict.Scaled&&Near(f,3.0));
        Check("hint-k-zero-factor-one",R.ClientHint(true,true,true,10,true,false,5,true,0,out f)==R.HintVerdict.Scaled&&f==1);
        Check("hint-factor-never-below-one",R.ClientHint(true,true,true,10,true,false,3,true,0.0,out f)==R.HintVerdict.Scaled&&f>=1);
        // Each strike of a burst uses the stacks before it: 0, 1, 2, 3 -> factors 1, 1+k, 1+2k, 1+3k (= the HUD's multiplier
        // after the previous strike).
        double k=0.021;
        for(int n=1;n<=3;n++)
        {
            R.TryPerStack(n,1+k*n,out var seen);
            Check("burst-factor-"+n,R.ClientHint(true,true,true,3,true,false,n,true,seen,out f)==R.HintVerdict.Scaled&&Near(f,1+k*n)&&Near(3*f,3*(1+k*n)));
        }
        Check("burst-first-strike-unscaled",R.ClientHint(true,true,true,3,true,false,0,true,k,out f)==R.HintVerdict.NoStacks&&f==1);
        // Precedence: the cheapest refusal first, nothing scaled unless every condition holds.
        Check("hint-part-off-first",R.ClientHint(false,false,false,0,false,true,0,false,0,out f)==R.HintVerdict.PartOff);
        Check("hint-client-before-support",R.ClientHint(true,false,false,10,true,false,5,true,0.02,out f)==R.HintVerdict.NotClient);
        Check("hint-support-before-hint",R.ClientHint(true,true,false,0,true,false,5,true,0.02,out f)==R.HintVerdict.Unsupported);
    }

    static void HostPerks()
    {
        double r;
        Check("host-removed",R.HostPerks(true,true,false,true,true,1.5,10,true,0.02,out r)==R.HostVerdict.Removed&&Near(r,1.3));
        Check("host-removed-to-one",R.HostPerks(true,true,false,true,true,1.2,10,true,0.02,out r)==R.HostVerdict.Removed&&Near(r,1.0));
        Check("host-never-negative",R.HostPerks(true,true,false,true,true,0.1,10,true,0.02,out r)==R.HostVerdict.Removed&&r==0);
        Check("host-part-off",R.HostPerks(false,true,false,true,true,1.5,10,true,0.02,out r)==R.HostVerdict.PartOff&&r==1.5);
        Check("host-not-replay",R.HostPerks(true,false,false,true,true,1.5,10,true,0.02,out r)==R.HostVerdict.NotReplay&&r==1.5);
        Check("host-frame-done",R.HostPerks(true,true,true,true,true,1.5,10,true,0.02,out r)==R.HostVerdict.FrameDone&&r==1.5);
        Check("host-other-target",R.HostPerks(true,true,false,false,true,1.5,10,true,0.02,out r)==R.HostVerdict.OtherTarget&&r==1.5);
        Check("host-not-local-hero",R.HostPerks(true,true,false,true,false,1.5,10,true,0.02,out r)==R.HostVerdict.NotLocalHero&&r==1.5);
        Check("host-no-stacks",R.HostPerks(true,true,false,true,true,1.5,0,true,0.02,out r)==R.HostVerdict.NoStacks&&r==1.5);
        Check("host-k-unknown",R.HostPerks(true,true,false,true,true,1.5,10,false,0,out r)==R.HostVerdict.PerStackUnknown&&r==1.5);
        Check("host-bad-value",R.HostPerks(true,true,false,true,true,double.NaN,10,true,0.02,out r)==R.HostVerdict.BadValue&&double.IsNaN(r));
        Check("host-inf-value",R.HostPerks(true,true,false,true,true,double.PositiveInfinity,10,true,0.02,out r)==R.HostVerdict.BadValue);
        // Only the first relevant computation of a frame is consumed.
        Check("frame-consumed-removed",R.ConsumesFrame(R.HostVerdict.Removed));
        Check("frame-consumed-no-stacks",R.ConsumesFrame(R.HostVerdict.NoStacks));
        Check("frame-consumed-k-unknown",R.ConsumesFrame(R.HostVerdict.PerStackUnknown));
        Check("frame-consumed-bad",R.ConsumesFrame(R.HostVerdict.BadValue));
        Check("frame-kept-part-off",!R.ConsumesFrame(R.HostVerdict.PartOff));
        Check("frame-kept-not-replay",!R.ConsumesFrame(R.HostVerdict.NotReplay));
        Check("frame-kept-done",!R.ConsumesFrame(R.HostVerdict.FrameDone));
        Check("frame-kept-other-target",!R.ConsumesFrame(R.HostVerdict.OtherTarget));
        Check("frame-kept-not-local",!R.ConsumesFrame(R.HostVerdict.NotLocalHero));
        // End to end: the host's damage multiplier of a replayed client hit no longer depends on the host's stacks:
        // perks(host, n stacks) = 1 + o + k*n; after removal 1 + o for every n.
        double o=0.15,k=0.023;
        double a0,a5,a20;
        R.HostPerks(true,true,false,true,true,1+o,0,true,k,out a0);
        R.HostPerks(true,true,false,true,true,1+o+k*5,5,true,k,out a5);
        R.HostPerks(true,true,false,true,true,1+o+k*20,20,true,k,out a20);
        Check("host-independent-of-host-stacks",Near(a0,1+o)&&Near(a5,1+o)&&Near(a20,1+o));
        // ... and the client's own combo comes with the hint: hint*(1+k_c*m) * (1+o).
        R.ClientHint(true,true,true,3,true,false,4,true,k,out var fc);
        Check("client-combo-reaches-host",Near(3*fc*a20,3*(1+k*4)*(1+o)));
        Check("precedence-part-off-first",R.HostPerks(false,false,true,false,false,1,0,false,0,out r)==R.HostVerdict.PartOff);
        Check("precedence-replay-before-done",R.HostPerks(true,false,true,false,false,1,0,false,0,out r)==R.HostVerdict.NotReplay);
        Check("precedence-done-before-target",R.HostPerks(true,true,true,false,false,1,0,false,0,out r)==R.HostVerdict.FrameDone);
        Check("precedence-target-before-hero",R.HostPerks(true,true,false,false,false,1,0,false,0,out r)==R.HostVerdict.OtherTarget);
    }

    static void Wire()
    {
        string nonce="0123456789abcdef0123456789abcdef";
        Check("tag",R.Tag=="CCMB1|"&&R.Version=="1");
        Check("nonce-valid",R.ValidNonce(nonce)&&R.ValidNonce(Guid.NewGuid().ToString("N")));
        Check("nonce-upper-refused",!R.ValidNonce(nonce.ToUpperInvariant().Replace("0","A")));
        Check("nonce-short-refused",!R.ValidNonce(nonce.Substring(1)));
        Check("nonce-long-refused",!R.ValidNonce(nonce+"0"));
        Check("nonce-null-refused",!R.ValidNonce(null));
        Check("nonce-nonhex-refused",!R.ValidNonce("g123456789abcdef0123456789abcdef"));
        Check("hi-format",R.Hi(nonce)=="CCMB1|HI|1|"+nonce+"\n");
        Check("answer-on-format",R.Answer(nonce,true)=="CCMB1|OK|1|"+nonce+"|on\n");
        Check("answer-off-format",R.Answer(nonce,false)=="CCMB1|OK|1|"+nonce+"|off\n");
        bool threw=false;try{R.Hi("bad");}catch(ArgumentException){threw=true;}
        Check("hi-bad-nonce-throws",threw);
        threw=false;try{R.Answer("bad",true);}catch(ArgumentException){threw=true;}
        Check("answer-bad-nonce-throws",threw);
        Check("lines-short",R.Hi(nonce).Length<=R.MaxLine+2&&R.Answer(nonce,false).Length<=R.MaxLine+2);
        Check("parse-hi",R.TryParse(R.Hi(nonce),out var k1,out var n1,out var on1)&&k1==R.Kind.Hi&&n1==nonce&&!on1);
        Check("parse-on",R.TryParse(R.Answer(nonce,true),out var k2,out var n2,out var on2)&&k2==R.Kind.Answer&&n2==nonce&&on2);
        Check("parse-off",R.TryParse(R.Answer(nonce,false),out var k3,out _,out var on3)&&k3==R.Kind.Answer&&!on3);
        Check("parse-crlf",R.TryParse("CCMB1|HI|1|"+nonce+"\r\n",out var k4,out _,out _)&&k4==R.Kind.Hi);
        Check("parse-no-newline",R.TryParse("CCMB1|OK|1|"+nonce+"|on",out var k5,out _,out var on5)&&k5==R.Kind.Answer&&on5);
        Check("parse-null",!R.TryParse(null,out var k6,out var n6,out _)&&k6==R.Kind.None&&n6==null);
        Check("parse-other-tag",!R.TryParse("CPCOL1|HI|1|"+nonce,out _,out _,out _));
        Check("parse-lowercase-tag",!R.TryParse("ccmb1|HI|1|"+nonce,out _,out _,out _));
        Check("parse-wrong-version",!R.TryParse("CCMB1|HI|2|"+nonce,out _,out _,out _));
        Check("parse-hi-extra-field",!R.TryParse("CCMB1|HI|1|"+nonce+"|on",out _,out _,out _));
        Check("parse-ok-missing-state",!R.TryParse("CCMB1|OK|1|"+nonce,out _,out _,out _));
        Check("parse-ok-bad-state",!R.TryParse("CCMB1|OK|1|"+nonce+"|yes",out _,out _,out _));
        Check("parse-ok-upper-state",!R.TryParse("CCMB1|OK|1|"+nonce+"|ON",out _,out _,out _));
        Check("parse-unknown-kind",!R.TryParse("CCMB1|NO|1|"+nonce,out _,out _,out _));
        Check("parse-bad-nonce",!R.TryParse("CCMB1|HI|1|xyz",out _,out _,out _));
        Check("parse-embedded-newline",!R.TryParse("CCMB1|HI|1|"+nonce+"\nCCMB1|HI|1|"+nonce,out _,out _,out _));
        Check("parse-too-long",!R.TryParse("CCMB1|HI|1|"+nonce+new string(' ',40),out _,out _,out _));
        Check("parse-empty",!R.TryParse("",out _,out _,out _));
        Check("parse-tag-only",!R.TryParse("CCMB1|",out _,out _,out _));
        // No tag of the base mod's NetNode.HandleLine (release IL 9853-14209), CSF ("MOB*") or CoopLobby ("CPCOL1|") is a
        // prefix of ours, case-insensitively (the base compares several tags with OrdinalIgnoreCase).
        foreach(var tag in new[]{"ANIM|","ATK|","BOSSCINE|","BOSSHEROTELE|","BOSSRUNE|","BOSSRUNE_UPDATE_CELLS|","BYE","CGDATA|","COOPID|","DIED","EXITCOMMIT|",
            "EXITREADY|","GEN|","HEAD","HEAD|","HEADANIM|","HELLO","HP|","HPMULT|","HXSYNC|","ID|","INTERBREAK|","INTERCHEST|","INTERDOOR|","INTERELEV|",
            "INTERELEVSTATE|","INTERPLATE|","INTERPORTAL|","INTERTELEPORT|","INTERVINELADDER|","INV","INV|","KICK","LAUNCHMODE|","LDESC|","LEVEL|","LGRAPH|",
            "LOBBYSTATE|","LSEED|","PDOWN|","PING","PREVIVE|","READY|","RESTART|","RUNACK","RUNACK|","RUNCANCEL","RUNCANCEL|","RUNCOMMIT","RUNCOMMIT|",
            "RUNEPROG|","RUNEXEC","RUNEXEC|","RUNQUEUED","RUNQUEUED|","RUNREADY","RUNREADY|","SEED|","SKIN","SKIN|","SPAWNANCHOR|","USER","USER|","WELCOME","ZROOM|",
            "MOB","CSFJOIN1","CSFJ","CSFEPOCH|","MOBEPOCH|","CSFEL1|","CSFCINEANIM1|","CPCOL1|"})
            Check("no-collision:"+tag,!("CCMB1|HI|1|"+nonce).StartsWith(tag,StringComparison.OrdinalIgnoreCase)&&!tag.StartsWith(R.Tag,StringComparison.OrdinalIgnoreCase));
        Check("not-a-position-line",!int.TryParse(R.Tag.TrimEnd('|'),out _));
    }

    static void Link()
    {
        string nonce="fedcba9876543210fedcba9876543210";
        var l=new R.ClientLink(nonce);
        Check("link-first-hi-at-once",l.HiDue(0)&&l.HiDue(123456));
        l.SentHi(1000);
        Check("link-no-retry-before-2s",!l.HiDue(2999));
        Check("link-retry-at-2s",l.HiDue(3000));
        Check("link-unanswered-counted",l.Unanswered==1&&!l.Answered&&!l.Supported(3000));
        Check("link-clock-back-no-hi",!l.HiDue(500));
        Check("link-wrong-nonce-refused",!l.Accept("00000000000000000000000000000000",true,3100)&&!l.Answered);
        Check("link-answer-on",l.Accept(nonce,true,3200)&&l.Answered&&l.On&&l.Unanswered==0&&l.Supported(3200));
        Check("link-support-fresh-30s",l.Supported(3200+R.SupportFreshMs)&&!l.Supported(3200+R.SupportFreshMs+1));
        Check("link-support-clock-back",!l.Supported(3199));
        Check("link-keepalive-10s",!l.HiDue(1000+R.HiKeepAliveMs-1)&&l.HiDue(1000+R.HiKeepAliveMs));
        l.SentHi(20000);
        Check("link-keepalive-not-unanswered",l.Unanswered==0);
        Check("link-answer-off",l.Accept(nonce,false,20100)&&!l.On&&!l.Supported(20100));
        Check("link-answer-on-again",l.Accept(nonce,true,20200)&&l.Supported(20200));
        var g=new R.ClientLink(nonce);long t=0;int sent=0;
        for(int i=0;i<200;i++,t+=R.HiRetryMs){if(g.HiDue(t)){g.SentHi(t);sent++;}}
        Check("link-gives-up-after-30",sent==R.HiMaxUnanswered&&g.GaveUp&&!g.HiDue(t+100000));
        Check("link-answer-after-give-up",g.Accept(nonce,true,t)&&!g.GaveUp&&g.Supported(t));
        bool threw=false;try{new R.ClientLink("bad");}catch(ArgumentException){threw=true;}
        Check("link-bad-nonce-throws",threw);
        Check("link-timing-constants",R.HiRetryMs==2000&&R.HiKeepAliveMs==10000&&R.SupportFreshMs==30000&&R.HiMaxUnanswered==30);
        Check("link-fresh-covers-two-keepalives",R.SupportFreshMs>=2*R.HiKeepAliveMs);
    }

    static void Answers()
    {
        long start=long.MinValue;int n=0;
        int allowed=0;for(int i=0;i<10;i++)if(R.AnswerAllowed(5000,ref start,ref n))allowed++;
        Check("answers-per-second",allowed==R.MaxAnswersPerSecond);
        Check("answers-same-window-refused",!R.AnswerAllowed(5999,ref start,ref n));
        Check("answers-next-window",R.AnswerAllowed(6000,ref start,ref n)&&n==1);
        Check("answers-clock-back-resets",R.AnswerAllowed(100,ref start,ref n)&&start==100&&n==1);
    }

    static void Faults()
    {
        Check("trip-not-early",!R.ShouldTrip(R.MaxConsecutiveFaults-1,R.MaxTotalFaults-1));
        Check("trip-consecutive",R.ShouldTrip(R.MaxConsecutiveFaults,1));
        Check("trip-total",R.ShouldTrip(0,R.MaxTotalFaults));
        Check("trip-thresholds",R.MaxConsecutiveFaults==8&&R.MaxTotalFaults==64);
    }

    static void Logging()
    {
        Check("log-1",R.LogOccurrence(1));
        Check("log-10",R.LogOccurrence(10)&&R.LogOccurrence(100)&&R.LogOccurrence(1000)&&R.LogOccurrence(1000000));
        Check("log-not-2",!R.LogOccurrence(2)&&!R.LogOccurrence(11)&&!R.LogOccurrence(20)&&!R.LogOccurrence(99)&&!R.LogOccurrence(110));
        Check("log-not-zero",!R.LogOccurrence(0)&&!R.LogOccurrence(-10));
        int lines=0;for(long i=1;i<=1000000;i++)if(R.LogOccurrence(i))lines++;
        Check("log-bounded",lines==7);
        Check("stats-first",R.StatsDue(5,long.MinValue,true));
        Check("stats-unchanged-silent",!R.StatsDue(100000,5,false));
        Check("stats-too-soon",!R.StatsDue(5+R.StatsPeriodMs-1,5,true));
        Check("stats-period",R.StatsDue(5+R.StatsPeriodMs,5,true));
        Check("stats-clock-back",R.StatsDue(1,5,true));
        Check("num-invariant",R.Num(1.5)=="1.5"&&R.Num(0.021)=="0.021"&&R.Num(2)=="2");
    }
}
