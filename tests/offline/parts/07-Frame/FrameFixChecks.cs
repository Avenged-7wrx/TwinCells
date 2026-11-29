using System;
using System.Collections.Generic;
using R=FrameFixRules;

// Managed checks of the pure rules of CoopFrameFix. No game needed.
public static class FrameFixChecks
{
    public static List<string> Run(out int total)
    {
        var failed=new List<string>();int count=0;
        void Check(string name,bool ok){count++;if(!ok)failed.Add(name);}
        const long refresh=1000;

        // ---- same position ----
        Check("same-identical",R.SamePosition(1,2,1,"A",1,2,1,"A"));
        Check("same-x-differs",!R.SamePosition(1.0000001,2,1,"A",1,2,1,"A"));
        Check("same-y-differs",!R.SamePosition(1,2.0000001,1,"A",1,2,1,"A"));
        Check("same-smallest-x-step-differs",!R.SamePosition(BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(1.0)+1),2,1,"A",1,2,1,"A"));
        Check("same-dir-differs",!R.SamePosition(1,2,-1,"A",1,2,1,"A"));
        Check("same-level-differs",!R.SamePosition(1,2,1,"B",1,2,1,"A"));
        Check("same-level-case-differs",!R.SamePosition(1,2,1,"a",1,2,1,"A"));
        Check("same-level-null-vs-text-differs",!R.SamePosition(1,2,1,null,1,2,1,"A"));
        Check("same-level-both-null",R.SamePosition(1,2,1,null,1,2,1,null));
        Check("same-nan-never-equal",!R.SamePosition(double.NaN,2,1,"A",double.NaN,2,1,"A"));
        Check("same-negative-zero-equals-zero",R.SamePosition(-0.0,2,1,"A",0.0,2,1,"A"));

        // ---- position decision ----
        Check("pos-first",R.DecidePosition(false,false,true,0,10,5,refresh)==R.Position.First);
        Check("pos-first-beats-force",R.DecidePosition(false,true,true,0,10,5,refresh)==R.Position.First);
        Check("pos-forced-even-if-same",R.DecidePosition(true,true,true,0,10,5,refresh)==R.Position.Forced);
        Check("pos-changed",R.DecidePosition(true,false,false,0,10,5,refresh)==R.Position.Changed);
        Check("pos-trailing-while-counter",R.DecidePosition(true,false,true,2,10,5,refresh)==R.Position.Trailing&&R.DecidePosition(true,false,true,1,10,5,refresh)==R.Position.Trailing);
        Check("pos-same-recent-skipped",R.DecidePosition(true,false,true,0,10,5,refresh)==R.Position.Skip);
        Check("pos-same-just-before-refresh-skipped",R.DecidePosition(true,false,true,0,1004,5,refresh)==R.Position.Skip);
        Check("pos-same-at-refresh-sent",R.DecidePosition(true,false,true,0,1005,5,refresh)==R.Position.Refresh);
        Check("pos-same-long-after-sent",R.DecidePosition(true,false,true,0,999999,5,refresh)==R.Position.Refresh);
        Check("pos-clock-backwards-sent",R.DecidePosition(true,false,true,0,3,5,refresh)==R.Position.Refresh);
        Check("pos-zero-refresh-always-sent",R.DecidePosition(true,false,true,0,5,5,0)==R.Position.Refresh);
        Check("pos-negative-trailing-is-none",R.DecidePosition(true,false,true,-1,10,5,refresh)==R.Position.Skip);
        // trailing counter
        Check("trail-reset-on-first",R.NextTrailing(R.Position.First,0)==R.TrailingRepeats);
        Check("trail-reset-on-forced",R.NextTrailing(R.Position.Forced,0)==R.TrailingRepeats);
        Check("trail-reset-on-changed",R.NextTrailing(R.Position.Changed,1)==R.TrailingRepeats);
        Check("trail-counts-down",R.NextTrailing(R.Position.Trailing,2)==1&&R.NextTrailing(R.Position.Trailing,1)==0&&R.NextTrailing(R.Position.Trailing,0)==0);
        Check("trail-kept-on-refresh-and-skip",R.NextTrailing(R.Position.Refresh,0)==0&&R.NextTrailing(R.Position.Skip,0)==0);
        Check("trail-repeats-positive",R.TrailingRepeats>=1&&R.TrailingRepeats<=5);
        Check("refresh-fits-three-times-into-a-revive-hold",R.PositionRefreshSeconds>0&&R.PositionRefreshSeconds<=0.7/3);

        // Simulation helper: feeds a sequence of x positions at fixed time steps, returns the sent sample indices.
        List<int> Simulate(double[] xs,long step)
        {
            var sent=new List<int>();bool has=false;double lx=0;int trailing=0;long last=0;
            for(int i=0;i<xs.Length;i++)
            {
                long now=i*step;bool same=has&&R.SamePosition(xs[i],2,1,"A",lx,2,1,"A");
                var d=R.DecidePosition(has,false,same,trailing,now,last,refresh);
                if(d==R.Position.Skip)continue;
                trailing=R.NextTrailing(d,trailing);has=true;lx=xs[i];last=now;sent.Add(i);
            }
            return sent;
        }
        // A standing player: first line + trailing repeats, then one line per refresh period, never fewer.
        {
            var xs=new double[1430];for(int i=0;i<xs.Length;i++)xs[i]=1;      // 1430 samples x 7 ticks = 10 refresh periods
            var sent=Simulate(xs,7);
            Check("sim-standing-starts-with-tail",sent.Count>=3&&sent[0]==0&&sent[1]==1&&sent[2]==2);
            Check("sim-standing-refresh-count",sent.Count>=1+R.TrailingRepeats+9&&sent.Count<=1+R.TrailingRepeats+11);
            bool gapOk=true;for(int i=1;i<sent.Count;i++)if((sent[i]-sent[i-1])*7>refresh+7)gapOk=false;
            Check("sim-standing-gap-never-above-refresh",gapOk);
        }
        // A moving player: every call is sent.
        {
            var xs=new double[500];for(int i=0;i<xs.Length;i++)xs[i]=i*0.25;
            Check("sim-moving-all-sent",Simulate(xs,1).Count==500);
        }
        // Walk then stop: the resting value is sent on the stop frame and repeated TrailingRepeats times at once.
        {
            var xs=new double[60];for(int i=0;i<xs.Length;i++)xs[i]=i<20?i:19;
            var sent=Simulate(xs,1);
            Check("sim-stop-value-sent-three-times",sent.Contains(19)&&sent.Contains(20)&&sent.Contains(21)&&!sent.Contains(22));
        }

        // ---- palette: the owner's PlayerPaletteId ----
        Check("palette-four-colours",R.PaletteId(1,false)==1&&R.PaletteId(2,false)==2&&R.PaletteId(3,false)==3&&R.PaletteId(4,false)==4);
        Check("palette-pair-host-orange",R.PaletteId(1,true)==1);
        Check("palette-pair-others-cyan",R.PaletteId(2,true)==2&&R.PaletteId(3,true)==2&&R.PaletteId(4,true)==2);
        Check("palette-invalid-ids-none",R.PaletteId(0,false)==0&&R.PaletteId(5,false)==0&&R.PaletteId(-1,true)==0&&R.PaletteId(0,true)==0&&R.PaletteId(5,true)==0);
        void Tint(int palette,double er,double eg,double eb){R.TintMultipliers(palette,out double r,out double g,out double b);Check("tint-palette-"+palette,r==er&&g==eg&&b==eb);}
        Tint(1,1,.68,.42);Tint(2,.38,.88,1);Tint(3,.84,.48,1);Tint(4,.48,1,.48);
        Tint(0,1,1,1);Tint(5,1,1,1);Tint(-1,1,1,1);

        // ---- render nesting ----
        {
            int depth=0;
            Check("render-outer-enters",R.EnterRender(ref depth)&&depth==1);
            Check("render-nested-does-not-enter",!R.EnterRender(ref depth)&&depth==2);
            Check("render-nested-leave-keeps-colours",!R.LeaveRender(ref depth)&&depth==1);
            Check("render-outer-leave-restores",R.LeaveRender(ref depth)&&depth==0);
            Check("render-unbalanced-leave-restores",R.LeaveRender(ref depth)&&depth==0);
            Check("render-enters-again-after-unbalanced",R.EnterRender(ref depth)&&depth==1);
            depth=-3;
            Check("render-negative-depth-recovers",R.LeaveRender(ref depth)&&depth==0);
        }
        total=count;return failed;
    }
}
