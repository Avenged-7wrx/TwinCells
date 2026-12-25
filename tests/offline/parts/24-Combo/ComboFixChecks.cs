using System;
using System.Collections.Generic;
using R=ComboFixRules;

// Managed checks of the pure CoopComboFix rules (source\ComboFixRules.cs). No game assemblies. Test-Managed.ps1 calls
// Run() and prints "ComboFixChecks: PASS" or the failed names. NET13 B56 deleted Part B and its checks.
public static class ComboFixChecks
{
    static readonly List<string> Failed=new();
    static int _count;
    static void Check(string name,bool ok){_count++;if(!ok){Failed.Add(name);Console.WriteLine("  FAILED "+name);}}
    public static int Run()
    {
        Failed.Clear();_count=0;
        Switches();PartA();Faults();Logging();
        Console.WriteLine("  ComboFixChecks ran "+_count+" checks");
        if(_count<20){Console.WriteLine("  FAILED too few checks ran: "+_count);return Math.Max(1,Failed.Count);}
        return Failed.Count;
    }

    static void Switches()
    {
        Check("switch-names",R.KillSwitch=="COOP_COMBO_DISABLE");
        Check("switch-one-only",R.SwitchSet("1")&&!R.SwitchSet("0")&&!R.SwitchSet("")&&!R.SwitchSet(null)&&!R.SwitchSet("true")&&!R.SwitchSet(" 1"));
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
    }
}
