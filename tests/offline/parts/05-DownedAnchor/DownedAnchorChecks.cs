using System;
using System.Collections.Generic;
using R=DownedAnchorRules;

// Managed checks of the pure rules on synthetic grids. No game needed.
// Each check has a name; Run returns the list of failed names (empty = all passed).
public static class DownedAnchorChecks
{
    sealed class Map
    {
        public readonly int W,H;readonly int[] flags;readonly double[] ground;public bool Unreadable;
        public Map(int w,int h){W=w;H=h;flags=new int[w*h];ground=new double[w*h];}
        public void Floor(int x0,int x1,int row,int value=3){for(int x=x0;x<=x1;x++){flags[x+row*W]=value;if(row>0)ground[x+(row-1)*W]=1.0;}}
        public void Clear(int x0,int x1,int row){for(int x=x0;x<=x1;x++){flags[x+row*W]=0;if(row>0)ground[x+(row-1)*W]=0.0;}}
        public void Lift(int x0,int x1,int standRow,double yr){for(int x=x0;x<=x1;x++){flags[x+(standRow+1)*W]=291;ground[x+standRow*W]=yr;}}
        public bool Read(int cx,int cy,out int f,out double g)
        {
            f=0;g=double.NaN;if(Unreadable||cx<0||cy<0||cx>=W||cy>=H)return false;
            f=flags[cx+cy*W];g=ground[cx+cy*W];return true;
        }
    }
    static double Px(double cell)=>cell*24.0;

    public static List<string> Run(out int total)
    {
        var failed=new List<string>();int count=0;
        void Check(string name,bool ok){count++;if(!ok)failed.Add(name);}

        // --- feet cell ---
        Check("feet-standing-boundary",R.TryFeetCell(Px(10.5),Px(20),out int cx,out int cy,out double yr)&&cx==10&&cy==19&&Math.Abs(yr-1)<1e-9);
        Check("feet-mid-cell",R.TryFeetCell(Px(10.5),Px(19.4),out cx,out cy,out yr)&&cx==10&&cy==19&&Math.Abs(yr-0.4)<1e-9);
        Check("feet-nan",!R.TryFeetCell(double.NaN,0,out _,out _,out _));
        Check("feet-huge",!R.TryFeetCell(1e12,0,out _,out _,out _));

        // --- classify on a static floor at row 20 (stand in row 19) ---
        var m=new Map(60,40);m.Floor(0,59,20);
        Check("static-floor-supported",R.Classify(Px(10.5),Px(20),m.W,m.H,m.Read)==R.Support.Supported);
        Check("recode-yr0-supported",R.Classify(Px(10.5),Px(20)+1e-9,m.W,m.H,m.Read)==R.Support.Supported);
        Check("one-cell-above-unsupported",R.Classify(Px(10.5),Px(19),m.W,m.H,m.Read)==R.Support.Unsupported);
        Check("slightly-above-supported",R.Classify(Px(10.5),Px(19.8),m.W,m.H,m.Read)==R.Support.Supported);
        Check("half-cell-above-unsupported",R.Classify(Px(10.5),Px(19.5),m.W,m.H,m.Read)==R.Support.Unsupported);
        Check("high-in-air-unsupported",R.Classify(Px(10.5),Px(8),m.W,m.H,m.Read)==R.Support.Unsupported);
        Check("inside-solid-supported",R.Classify(Px(10.5),Px(20.5),m.W,m.H,m.Read)==R.Support.Supported);
        Check("outside-left-unknown",R.Classify(Px(-2),Px(20),m.W,m.H,m.Read)==R.Support.Unknown);
        Check("outside-right-unknown",R.Classify(Px(70),Px(20),m.W,m.H,m.Read)==R.Support.Unknown);
        Check("above-map-unknown",R.Classify(Px(10.5),Px(-3),m.W,m.H,m.Read)==R.Support.Unknown);
        Check("below-last-row-unsupported",R.Classify(Px(10.5),Px(40),m.W,m.H,m.Read)==R.Support.Unsupported);
        Check("no-reader-unknown",R.Classify(Px(10.5),Px(20),m.W,m.H,null)==R.Support.Unknown);
        var broken=new Map(60,40){Unreadable=true};
        Check("unreadable-unknown",R.Classify(Px(10.5),Px(20),broken.W,broken.H,broken.Read)==R.Support.Unknown);

        // --- lift: stationary at stop A (stand row 10, yr 1), then gone ---
        var lift=new Map(60,60);lift.Floor(0,19,31);lift.Floor(30,59,31);   // static floors left and right at the lower level
        lift.Lift(20,29,10,1.0);                                           // lift platform up at stop A
        double ax=Px(24.5),ay=Px(11);                                      // feet on the lift at A
        Check("lift-present-supported",R.Classify(ax,ay,lift.W,lift.H,lift.Read)==R.Support.Supported);
        lift.Clear(20,29,11);                                              // lift left: 291 -> 0
        Check("lift-gone-unsupported",R.Classify(ax,ay,lift.W,lift.H,lift.Read)==R.Support.Unsupported);
        // lift mid-cell support (yr 0.4)
        var mid=new Map(60,60);mid.Lift(20,29,15,0.4);
        Check("lift-midcell-supported",R.Classify(Px(24.5),Px(15.4),mid.W,mid.H,mid.Read)==R.Support.Supported);
        Check("lift-midcell-too-high",R.Classify(Px(24.5),Px(15.02),mid.W,mid.H,mid.Read)==R.Support.Unsupported);

        // --- drop ---
        Check("drop-finds-floor",R.TryDrop(Px(10.5),Px(8),m.W,m.H,m.Read,out double dx,out double dy)&&Math.Abs(dx-Px(10.5))<1e-9&&Math.Abs(dy-Px(20))<1e-9);
        var pit=new Map(60,40);
        Check("drop-pit-none",!R.TryDrop(Px(10.5),Px(8),pit.W,pit.H,pit.Read,out _,out _));
        var deep=new Map(10,200);deep.Floor(0,9,150);
        Check("drop-too-deep-none",!R.TryDrop(Px(5.5),Px(10),deep.W,deep.H,deep.Read,out _,out _));
        Check("drop-from-wall-none",!R.TryDrop(Px(10.5),Px(20.5),m.W,m.H,m.Read,out _,out _));

        // --- choose ---
        Func<double,double,R.Support> onLift=(x,y)=>R.Classify(x,y,lift.W,lift.H,lift.Read);
        double bx=Px(40.5),by=Px(31);                                      // static floor at B (right side, lower level)
        // newest first: B samples (recent), then stale A samples (on the lift that left)
        var history=new List<R.Sample>{new R.Sample(bx,by,0.3,true),new R.Sample(bx,by,1.5,true),new R.Sample(bx-24,by,3.0,true),
            new R.Sample(ax,ay,8.0,true),new R.Sample(ax,ay,10.0,true)};
        int pick=R.Choose(history,bx,by,onLift);
        Check("choose-skips-stale-lift",pick==2);                         // oldest supported, never the A samples
        Check("choose-prefers-far-supported",R.Choose(new List<R.Sample>{new R.Sample(bx,by,0.3,true),new R.Sample(Px(5.5),Px(31),4.0,true),new R.Sample(ax,ay,9.0,true)},bx,by,onLift)==1);
        Check("choose-ignores-other-level",R.Choose(new List<R.Sample>{new R.Sample(bx,by,2.0,false)},bx,by,onLift)==-1);
        Check("choose-ignores-too-old",R.Choose(new List<R.Sample>{new R.Sample(bx,by,12.5,true)},bx,by,onLift)==-1);
        Check("choose-ignores-negative-age",R.Choose(new List<R.Sample>{new R.Sample(bx,by,-1,true)},bx,by,onLift)==-1);
        Check("choose-empty",R.Choose(new List<R.Sample>(),bx,by,onLift)==-1);

        // --- decide ---
        // 1. The native-11 case: original picked stale A; body must end on a supported point.
        var d=R.Decide(ax,ay,bx,by,false,history,false,0,0,lift.W,lift.H,lift.Read);
        Check("decide-stale-lift-history",d.Action==R.Action.History&&d.Original==R.Support.Unsupported&&onLift(d.X,d.Y)==R.Support.Supported&&Math.Abs(d.Y-by)<1e-9);
        // 2. A good original anchor is never touched.
        d=R.Decide(bx,by,bx+200,by,false,history,true,ax,ay,lift.W,lift.H,lift.Read);
        Check("decide-supported-kept",d.Action==R.Action.Keep&&d.X==bx&&d.Y==by&&d.Original==R.Support.Supported);
        // 3. Unknown grid keeps the original.
        d=R.Decide(ax,ay,bx,by,false,history,false,0,0,broken.W,broken.H,broken.Read);
        Check("decide-unknown-kept",d.Action==R.Action.Keep&&d.Original==R.Support.Unknown);
        // 3b. Original point outside the grid (Unknown) is kept even when good history exists.
        d=R.Decide(Px(-3),by,bx,by,false,history,true,bx,by,lift.W,lift.H,lift.Read);
        Check("decide-unknown-outside-kept",d.Action==R.Action.Keep&&d.Original==R.Support.Unknown&&d.X==Px(-3));
        // 4. No usable history: stay where the player stood (ordinary death).
        var stale=new List<R.Sample>{new R.Sample(ax,ay,8.0,true)};
        d=R.Decide(ax,ay,bx,by,false,stale,false,0,0,lift.W,lift.H,lift.Read);
        Check("decide-death-position",d.Action==R.Action.DeathPosition&&d.X==bx&&d.Y==by);
        // 5. Hazard death with no usable history: not the death point; standing teammate.
        d=R.Decide(ax,ay,bx,by,true,stale,true,Px(45.5),Px(31),lift.W,lift.H,lift.Read);
        Check("decide-hazard-teammate",d.Action==R.Action.Teammate&&Math.Abs(d.X-Px(45.5))<1e-9);
        // 6. Teammate in the air: the floor under the teammate.
        d=R.Decide(ax,ay,bx,by,true,stale,true,Px(45.5),Px(25),lift.W,lift.H,lift.Read);
        Check("decide-hazard-teammate-drop",d.Action==R.Action.TeammateDrop&&Math.Abs(d.Y-Px(31))<1e-9);
        // 7. Ordinary death in the air, no history, no teammate: the floor straight below.
        d=R.Decide(ax,ay,Px(40.5),Px(22),false,stale,false,0,0,lift.W,lift.H,lift.Read);
        Check("decide-death-drop",d.Action==R.Action.DeathDrop&&Math.Abs(d.Y-Px(31))<1e-9);
        // 8. Hazard death, nothing usable at all: original kept (no invented point).
        d=R.Decide(ax,ay,bx,by,true,stale,false,0,0,lift.W,lift.H,lift.Read);
        Check("decide-hazard-nothing-kept",d.Action==R.Action.Keep&&d.X==ax&&d.Y==ay&&d.Original==R.Support.Unsupported);
        // 9. Death over a pit, no history, no teammate: original kept.
        d=R.Decide(Px(10.5),Px(8),Px(10.5),Px(8),false,new List<R.Sample>(),false,0,0,pit.W,pit.H,pit.Read);
        Check("decide-pit-kept",d.Action==R.Action.Keep);
        // 10. Ladder sample (mid-air, nothing below) is rejected like a stale lift.
        d=R.Decide(Px(10.5),Px(8),Px(30.5),Px(20),false,new List<R.Sample>{new R.Sample(Px(30.5),Px(20),0.5,true),new R.Sample(Px(10.5),Px(8),5.0,true)},false,0,0,m.W,m.H,m.Read);
        Check("decide-ladder-sample-replaced",d.Action==R.Action.History&&Math.Abs(d.Y-Px(20))<1e-9);

        total=count;return failed;
    }
}
