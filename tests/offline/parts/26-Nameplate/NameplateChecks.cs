using System;
using System.Globalization;

// Managed checks of NameplateRules, NameplateFaultGate and NameplateLogLimiter (Test-Managed.ps1). Returns the number
// of failures; every failed check prints one "  FAIL: ..." line. No game types.
public static class NameplateChecks
{
    static int _failures,_checks;
    static void Check(bool ok,string what){_checks++;if(!ok){_failures++;Console.WriteLine("  FAIL: "+what);}}
    static bool Near(double a,double b,double eps=1e-12)=>Math.Abs(a-b)<=eps;
    public static int Count=>_checks;

    public static int Run()
    {
        _failures=0;_checks=0;
        Constants();Switches();Factors();Nickname();Box();Placement();Centred();BottomKept();Refusals();Gate();Limiter();
        return _failures;
    }

    // The numbers the owner decided (OD6) and the base mod's constants the layout mirrors (release IL).
    static void Constants()
    {
        Check(NameplateRules.DefaultScale==0.5,"default scale 0.5 (about half size)");
        Check(NameplateRules.DefaultAlpha==0.65,"default alpha 0.65 (base 0.8)");
        Check(NameplateRules.MinFactor==0.2&&NameplateRules.MaxFactor==1.0,"override range 0.2..1");
        Check(NameplateRules.BaseY==-80,"base y -80 (UpdateLabels IL_008F)");
        Check(NameplateRules.DisableSwitch=="COOP_NAMEPLATE_DISABLE","kill switch name COOP_<PART>_DISABLE scheme");
        Check(NameplateRules.ScaleSwitch=="COOP_NAMEPLATE_SCALE"&&NameplateRules.AlphaSwitch=="COOP_NAMEPLATE_ALPHA","override switch names");
    }
    static void Switches()
    {
        Check(NameplateRules.Disabled("1"),"switch 1 disables");
        foreach(var v in new[]{null,"","0","true","yes"," 1","1 ","2"})Check(!NameplateRules.Disabled(v),"switch '"+(v??"null")+"' does not disable");
    }
    static void Factors()
    {
        string note;
        Check(NameplateRules.Factor(null,0.5,out note)==0.5&&note==null,"unset -> default, no note");
        Check(NameplateRules.Factor("",0.65,out note)==0.65&&note==null,"empty -> default, no note");
        Check(NameplateRules.Factor("   ",0.65,out note)==0.65&&note==null,"blank -> default, no note");
        Check(NameplateRules.Factor("0.6",0.5,out note)==0.6&&note==null,"0.6 accepted");
        Check(NameplateRules.Factor(" 0.75 ",0.5,out note)==0.75&&note==null,"trimmed value accepted");
        Check(NameplateRules.Factor("1",0.5,out note)==1.0&&note==null,"upper bound 1 accepted");
        Check(NameplateRules.Factor("0.2",0.5,out note)==0.2&&note==null,"lower bound 0.2 accepted");
        Check(NameplateRules.Factor("2",0.5,out note)==1.0&&note!=null&&note.Contains("clamped"),"2 clamped to 1 with a note");
        Check(NameplateRules.Factor("0.1",0.5,out note)==0.2&&note!=null&&note.Contains("clamped"),"0.1 clamped to 0.2 with a note");
        Check(NameplateRules.Factor("-1",0.5,out note)==0.2&&note!=null,"-1 clamped to 0.2");
        foreach(var bad in new[]{"abc","0,6","NaN","Infinity","-Infinity","1e400","0x1","0.5.1","1e-1"})
            Check(NameplateRules.Factor(bad,0.5,out note)==0.5&&note!=null&&note.Contains("ignored"),"'"+bad+"' ignored with a note");
        // invariant culture regardless of the thread culture (a comma-decimal locale must not change the result)
        var saved=CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture=new CultureInfo("de-DE");
            Check(NameplateRules.Factor("0.6",0.5,out note)==0.6&&note==null,"0.6 accepted under de-DE");
            Check(NameplateRules.Factor("0,6",0.5,out note)==0.5&&note!=null,"0,6 ignored under de-DE");
        }
        finally{CultureInfo.CurrentCulture=saved;}
        // never throws
        bool threw=false;try{NameplateRules.Factor(new string('9',5000),0.5,out note);}catch{threw=true;}
        Check(!threw,"huge input does not throw");
    }
    static void Nickname()
    {
        Check(Near(NameplateRules.Nickname(0.5,0.5),0.25),"fullscreen 0.5 -> 0.25");
        Check(Near(NameplateRules.Nickname(0.8,0.5),0.4),"windowed 0.8 -> 0.4");
        Check(Near(NameplateRules.Nickname(0.8,1.0),0.8),"k=1 keeps the base value");
        Check(Near(NameplateRules.Nickname(0.5,0.2),0.1),"k=0.2");
        Check(double.IsNaN(NameplateRules.Nickname(double.NaN,0.5)),"NaN base kept");
        Check(NameplateRules.Nickname(0,0.5)==0,"zero base kept");
        Check(NameplateRules.Nickname(-0.5,0.5)==-0.5,"negative base kept");
        Check(double.IsPositiveInfinity(NameplateRules.Nickname(double.PositiveInfinity,0.5)),"infinite base kept");
        Check(NameplateRules.Nickname(0.8,0)==0.8,"k=0 refused (base kept)");
        Check(NameplateRules.Nickname(0.8,1.5)==0.8,"k>1 refused (base kept)");
        Check(NameplateRules.Nickname(0.8,double.NaN)==0.8,"k NaN refused (base kept)");
        Check(NameplateRules.Nickname(0.8,-0.5)==0.8,"k<0 refused (base kept)");
        // applied once per call: the base caches the unscaled value, so two calls give the same result
        Check(NameplateRules.Nickname(0.8,0.5)==NameplateRules.Nickname(0.8,0.5),"pure (no compounding)");
    }
    static void Box()
    {
        NameplateRules.Box(3,56,-1,out var x,out var w);
        Check(x==3&&w==56,"no max width: calcXMin and calcWidth");
        NameplateRules.Box(3,56,0,out x,out w);
        Check(x==0&&w==0,"realMaxWidth 0 (>=0): xMin 0, width realMaxWidth");
        NameplateRules.Box(-2,40,120.5,out x,out w);
        Check(x==0&&w==120.5,"realMaxWidth set: xMin 0, width realMaxWidth");
        NameplateRules.Box(-2,40,-0.5,out x,out w);
        Check(x==-2&&w==40,"negative realMaxWidth: calc values");
    }
    static void Placement()
    {
        // dir >= 0: x = -s*(xMin + w/2); dir < 0: +s*(xMin + w/2); |scaleX| used (the base negates it for dir<0)
        var a=NameplateRules.Place(0,56,14,0.5,0.5,1,0.5);
        Check(a.Ok&&Near(a.X,-14)&&Near(a.Y,-80+7),"dir 1: x -14, y -73");
        var b=NameplateRules.Place(0,56,14,-0.5,0.5,-1,0.5);
        Check(b.Ok&&Near(b.X,14)&&Near(b.Y,-73),"dir -1 (scaleX negated): x +14, same y");
        var c=NameplateRules.Place(0,56,14,0.5,0.5,0,0.5);
        Check(c.Ok&&Near(c.X,-14),"dir 0 treated as the base treats it (not < 0)");
        var d=NameplateRules.Place(4,56,14,0.5,0.5,1,0.5);
        Check(d.Ok&&Near(d.X,-16),"calcXMin shifts the box: x = -s*(xMin+w/2)");
        var e=NameplateRules.Place(0,56,14,0.5,0.5,1,1.0);
        Check(e.Ok&&Near(e.Y,-80),"k=1: y stays -80");
        var f=NameplateRules.Place(0,56,14,1.0,2.0,1,0.5);
        Check(f.Ok&&Near(f.X,-28)&&Near(f.Y,-80+28),"x uses scaleX, y uses scaleY");
        var g=NameplateRules.Place(0,0,14,0.5,0.5,1,0.5);
        Check(g.Ok&&g.X==0,"empty width: x 0");
        var h=NameplateRules.Place(0,56,14,0.5,-0.5,1,0.5);
        Check(h.Ok&&Near(h.X,-14)&&Near(h.Y,-73),"|scaleY| used");
    }
    // For any box and scale, the parent-space box (as h2d draws it: getBoundsRec, then the label transform with scaleX
    // negated for dir<0) is centred on the sprite origin.
    static void Centred()
    {
        var rng=new Random(20261112);
        for(int i=0;i<2000;i++)
        {
            double xMin=rng.Next(-8,9),w=rng.Next(0,400),bottom=rng.Next(1,64),s=0.05+rng.NextDouble()*8;int dir=rng.Next(2)==0?-1:1;double k=0.2+rng.NextDouble()*0.8;
            double labelScaleX=dir<0?-s:s;
            var p=NameplateRules.Place(xMin,w,bottom,labelScaleX,s,dir,k);
            double left=p.X+labelScaleX*xMin,right=p.X+labelScaleX*(xMin+w);
            Check(p.Ok&&Math.Abs((left+right)/2)<=1e-9*(1+Math.Abs(s*w)),"centred: xMin "+xMin+" w "+w+" s "+s+" dir "+dir);
            if(_failures>20)return;
        }
    }
    // The bottom edge of the scaled box stays where the base mod's full-size box ended.
    static void BottomKept()
    {
        var rng=new Random(8);
        for(int i=0;i<2000;i++)
        {
            double bottom=rng.Next(0,64),sy=0.05+rng.NextDouble()*8,k=0.2+rng.NextDouble()*0.8;
            var p=NameplateRules.Place(0,10,bottom,sy,sy,1,k);
            double baseBottom=NameplateRules.BaseY+(sy/k)*bottom,newBottom=p.Y+sy*bottom;
            Check(p.Ok&&Math.Abs(baseBottom-newBottom)<=1e-9*(1+Math.Abs(baseBottom)),"bottom kept: bottom "+bottom+" sy "+sy+" k "+k);
            Check(p.Y>=NameplateRules.BaseY-1e-9,"never above the base top: k "+k);
            if(_failures>20)return;
        }
    }
    static void Refusals()
    {
        Check(!NameplateRules.Place(0,56,14,0,0.5,1,0.5).Ok,"scaleX 0 refused");
        Check(!NameplateRules.Place(0,56,14,0.5,0,1,0.5).Ok,"scaleY 0 refused");
        Check(!NameplateRules.Place(0,56,14,double.NaN,0.5,1,0.5).Ok,"scaleX NaN refused");
        Check(!NameplateRules.Place(0,56,14,0.5,double.PositiveInfinity,1,0.5).Ok,"scaleY infinite refused");
        Check(!NameplateRules.Place(0,-1,14,0.5,0.5,1,0.5).Ok,"negative width refused");
        Check(!NameplateRules.Place(0,56,-1,0.5,0.5,1,0.5).Ok,"negative bottom refused");
        Check(!NameplateRules.Place(double.NaN,56,14,0.5,0.5,1,0.5).Ok,"xMin NaN refused");
        Check(!NameplateRules.Place(0,double.NaN,14,0.5,0.5,1,0.5).Ok,"width NaN refused");
        Check(!NameplateRules.Place(0,56,double.NaN,0.5,0.5,1,0.5).Ok,"bottom NaN refused");
        Check(!NameplateRules.Place(0,56,14,0.5,0.5,1,0).Ok,"k 0 refused");
        Check(!NameplateRules.Place(0,56,14,0.5,0.5,1,1.01).Ok,"k above 1 refused");
        Check(!NameplateRules.Place(0,56,14,0.5,0.5,1,double.NaN).Ok,"k NaN refused");
        Check(!NameplateRules.Place(0,70000,14,0.5,0.5,1,0.5).Ok,"absurd width refused");
        Check(!NameplateRules.Place(0,56,70000,0.5,0.5,1,0.5).Ok,"absurd bottom refused");
        Check(!NameplateRules.Place(70000,56,14,0.5,0.5,1,0.5).Ok,"absurd xMin refused");
        Check(!NameplateRules.Place(-70000,56,14,0.5,0.5,1,0.5).Ok,"absurd negative xMin refused");
        Check(NameplateRules.Place(0,65536,14,0.5,0.5,1,0.5).Ok,"width at the limit accepted");
    }
    static void Gate()
    {
        var g=new NameplateFaultGate();bool first,trip;
        g.Fail(out first,out trip);Check(first&&!trip&&!g.Tripped&&g.Faults==1,"first fault logged, not tripped");
        for(int i=0;i<6;i++){g.Fail(out first,out trip);Check(!first&&!trip,"faults 2..7 quiet");}
        Check(!g.Tripped,"7 consecutive: not tripped");
        g.Fail(out first,out trip);Check(trip&&g.Tripped,"8th consecutive trips (logged once)");
        g.Fail(out first,out trip);Check(!trip&&g.Tripped,"trip logged once only");
        var h=new NameplateFaultGate();
        for(int i=0;i<63;i++){h.Fail(out first,out trip);h.Ok();}
        Check(!h.Tripped&&h.Faults==63,"63 isolated faults: not tripped");
        h.Fail(out first,out trip);Check(h.Tripped&&trip,"64th total trips");
        var k=new NameplateFaultGate();
        for(int i=0;i<7;i++)k.Fail(out first,out trip);
        k.Ok();k.Fail(out first,out trip);Check(!k.Tripped,"Ok resets the consecutive count");
        Check(NameplateFaultGate.ConsecutiveLimit==8&&NameplateFaultGate.TotalLimit==64,"pack thresholds 8 / 64");
    }
    static void Limiter()
    {
        var l=new NameplateLogLimiter(5000);long held;
        Check(l.Allow(0,out held)&&held==0,"first line allowed");
        Check(!l.Allow(1,out held),"within the interval: held back");
        Check(!l.Allow(4999,out held),"still within the interval");
        Check(l.Allow(5000,out held)&&held==2,"after the interval: allowed, 2 held back reported");
        Check(!l.Allow(9999,out held)&&l.Allow(10000,out held)&&held==1,"next window counts again");
        var m=new NameplateLogLimiter(5000);
        Check(m.Allow(-100000,out held)&&held==0,"negative clock start allowed");
    }
}
