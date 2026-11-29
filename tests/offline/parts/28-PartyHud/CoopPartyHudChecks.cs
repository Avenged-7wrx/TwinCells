using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using R=CoopPartyHudRules;

// Managed checks of CoopPartyHudRules (unit U16). Compiled with source\CoopPartyHudRules.cs only (no game types) by
// Test-Managed.ps1, never into the part. Run(ref total) returns the names of the failed checks.
public static class CoopPartyHudChecks
{
    static List<string> failed;static int count;
    static void Check(string name,bool ok){count++;if(!ok)failed.Add(name);}
    static void Throws(string name,Action a){count++;try{a();failed.Add(name);}catch{}}

    // Text measuring model for the layout checks: px per glyph at scale 1.0 (the base mod's own CenterText fallback is
    // 10 px per character; the 82 px base name plate held 9 characters at scale 0.8).
    static double Glyph(char c)
    {
        if(c=='i'||c=='l'||c=='.'||c=='!'||c=='|'||c=='\'')return 4;
        if(c=='W'||c=='M'||c=='@'||c=='m'||c=='w')return 13;
        if(c>=0x2E80)return 18;                               // CJK / Hangul / full-width: double width
        return 9;
    }
    static Func<double,double> Model(string text,List<double> calls)=>scale=>{calls?.Add(scale);return text.Sum(Glyph)*scale;};
    static string Repeat(string unit,int n){var s="";while(s.Length<n)s+=unit;return s.Substring(0,n);}

    public static string[] Run(ref int total)
    {
        failed=new List<string>();count=0;
        Wire();Hp();Colours();Names();Layout();Slots();Gate();
        total=count;return failed.ToArray();
    }

    static void Wire()
    {
        // round trip
        int[] tiers={0,1,3,4,7,9,10,42,99,100,998,999};
        foreach(var sender in new[]{1,2,3,4,64})foreach(var b in tiers)foreach(var t in new[]{0,4,999})foreach(var s in new[]{0,3,999})
        {
            var line=R.Encode(sender,new R.Stats(b,t,s));
            bool ok=R.TryParse(line,out var m);
            Check($"wire:roundtrip:{sender}:{b}:{t}:{s}",ok&&m.Sender==sender&&m.Stats.Equals(new R.Stats(b,t,s))&&line.Length<=R.MaxLineLength&&line.EndsWith("\n")&&line.StartsWith(R.Tag));
        }
        Check("wire:format-example",R.Encode(2,new R.Stats(7,4,3))=="CPHUD1|S|2|7|4|3\n");
        Check("wire:tag",R.Tag=="CPHUD1|");
        // clamps on encode
        Check("wire:encode-clamps-negative",R.Encode(1,new R.Stats(-5,-1,0))=="CPHUD1|S|1|0|0|0\n");
        Check("wire:encode-clamps-high",R.Encode(1,new R.Stats(1000,5000,int.MaxValue))=="CPHUD1|S|1|999|999|999\n");
        Check("wire:clamp",R.Clamp(-3,1500,7).Equals(new R.Stats(0,999,7)));
        // line endings
        foreach(var tail in new[]{"","\n","\r\n"})Check("wire:ending:"+tail.Length,R.TryParse("CPHUD1|S|2|7|4|3"+tail,out var e)&&e.Stats.Equals(new R.Stats(7,4,3))&&e.Sender==2);
        // malformed
        string[] bad={null,"","CPHUD1|","CPHUD1|S","CPHUD1|S|2|7|4","CPHUD1|S|2|7|4|3|1","CPHUD2|S|2|7|4|3","cphud1|S|2|7|4|3","CPHUD1|X|2|7|4|3","CPHUD1|s|2|7|4|3",
            "CPHUD1|S|0|7|4|3","CPHUD1|S|-1|7|4|3","CPHUD1|S|+2|7|4|3","CPHUD1|S|02|7|4|3","CPHUD1|S|65|7|4|3","CPHUD1|S||7|4|3","CPHUD1|S|2|1000|4|3","CPHUD1|S|2|-1|4|3",
            "CPHUD1|S|2|07|4|3","CPHUD1|S|2| 7|4|3","CPHUD1|S|2|7 |4|3","CPHUD1|S|2||4|3","CPHUD1|S|2|1e3|4|3","CPHUD1|S|2|٣|4|3","CPHUD1|S|2|7.0|4|3","CPHUD1|S|2|7|4|3x",
            "CPHUD1|S|2|2147483648|4|3"," CPHUD1|S|2|7|4|3","CPHUD1|S|2|7|4|3\n\n","CPHUD1|S|2|7|4|"+new string('1',60),"X|CPHUD1|S|2|7|4|3","CPHUD1|S|2|７|4|3"};
        for(int i=0;i<bad.Length;i++)Check("wire:reject:"+i,!R.TryParse(bad[i],out _));
        Check("wire:reject-too-long",!R.TryParse("CPHUD1|S|2|7|4|3"+new string(' ',60),out _));
        // capability window
        Check("cap:never-seen",!R.Capable(0,5000));
        Check("cap:just-seen",R.Capable(1000,1000));
        Check("cap:at-ttl",R.Capable(1000,1000+R.CapabilityTtlMs));
        Check("cap:after-ttl",!R.Capable(1000,1001+R.CapabilityTtlMs));
        Check("cap:clock-back",!R.Capable(5000,4000));
        Check("cap:ttl-10s",R.CapabilityTtlMs==10000&&R.HeartbeatMs==2000&&R.HeartbeatMs*3<R.CapabilityTtlMs);
        // send schedule: on change at most every 250 ms, heartbeat every 2 s
        Check("send:first",R.ShouldSend(true,0,123));
        Check("send:change-too-soon",!R.ShouldSend(true,1000,1000+R.MinSendMs-1));
        Check("send:change-after-min",R.ShouldSend(true,1000,1000+R.MinSendMs));
        Check("send:unchanged-before-heartbeat",!R.ShouldSend(false,1000,1000+R.HeartbeatMs-1));
        Check("send:heartbeat",R.ShouldSend(false,1000,1000+R.HeartbeatMs));
        Check("send:clock-back",R.ShouldSend(false,5000,4000));
        Check("send:min-250",R.MinSendMs==250);
        // stats shown only with the token (capability) and known values
        Check("show:token-absent-hidden",!R.ShowStats(true,false,true));
        Check("show:unknown-hidden",!R.ShowStats(true,true,false));
        Check("show:disabled-hidden",!R.ShowStats(false,true,true));
        Check("show:all",R.ShowStats(true,true,true));
        Check("show:token-expired-hidden",!R.ShowStats(true,R.Capable(1000,1000+R.CapabilityTtlMs+1),true));
        // per panel: resolved partner id + known + capable
        Check("slotstats:shown",R.SlotShowsStats(2,true,1000,1500));
        Check("slotstats:no-remote",!R.SlotShowsStats(0,true,1000,1500));
        Check("slotstats:unknown",!R.SlotShowsStats(2,false,1000,1500));
        Check("slotstats:never-seen",!R.SlotShowsStats(2,true,0,1500));
        Check("slotstats:expired",!R.SlotShowsStats(2,true,1000,1001+R.CapabilityTtlMs));
        Check("slotstats:at-ttl",R.SlotShowsStats(2,true,1000,1000+R.CapabilityTtlMs));
        // per frame: send gate
        Check("sendnow:first",R.SendNow(false,true,2,true,0,500));
        Check("sendnow:send-off",!R.SendNow(true,true,2,true,0,500));
        Check("sendnow:no-remote",!R.SendNow(false,false,2,true,0,500));
        Check("sendnow:no-id",!R.SendNow(false,true,0,true,0,500)&&!R.SendNow(false,true,-1,true,0,500));
        Check("sendnow:schedule-change",!R.SendNow(false,true,1,true,1000,1000+R.MinSendMs-1)&&R.SendNow(false,true,1,true,1000,1000+R.MinSendMs));
        Check("sendnow:schedule-heartbeat",!R.SendNow(false,true,1,false,1000,1000+R.HeartbeatMs-1)&&R.SendNow(false,true,1,false,1000,1000+R.HeartbeatMs));
        // receive gate
        Check("accept:host-ok",R.AcceptLine(true,1,2,2,true));
        Check("accept:host-no-transport-id",!R.AcceptLine(true,1,null,2,true));
        Check("accept:host-spoofed-sender",!R.AcceptLine(true,1,3,2,true));
        Check("accept:host-own-id",!R.AcceptLine(true,1,1,1,true));
        Check("accept:host-incomplete",!R.AcceptLine(true,1,2,2,false));
        Check("accept:client-ok",R.AcceptLine(false,2,null,1,false)&&R.AcceptLine(false,2,1,1,false));
        Check("accept:client-own-line",!R.AcceptLine(false,2,null,2,false));
        Check("accept:client-no-id",!R.AcceptLine(false,0,null,1,false));
    }

    static void Hp()
    {
        Check("hp:example",R.HpText(245,310)=="245 / 310");
        Check("hp:zero",R.HpText(0,310)=="0 / 310");
        Check("hp:full",R.HpText(310,310)=="310 / 310");
        Check("hp:over-max-clamp",R.HpText(400,310)=="310 / 310");
        Check("hp:negative-clamp",R.HpText(-5,310)=="0 / 310");
        Check("hp:zero-max",R.HpText(0,0)=="0 / 0");
        Check("hp:negative-max",R.HpText(5,-1)=="0 / 0");
        Check("hp:big-invariant",R.HpText(12345,20000)=="12345 / 20000");
        var old=CultureInfo.CurrentCulture;
        try{CultureInfo.CurrentCulture=new CultureInfo("ru-RU");Check("hp:culture-ru",R.HpText(1234,5678)=="1234 / 5678");}finally{CultureInfo.CurrentCulture=old;}
        bool noPercent=true;foreach(var l in new[]{-10,0,1,24,25,26,50,51,99,100,150})foreach(var m in new[]{-1,0,1,100,310})noPercent&=!R.HpText(l,m).Contains("%")&&R.HpText(l,m).Contains(" / ");
        Check("hp:never-percent",noPercent);
        Check("hp:percent-base-rounding",R.Percent(1,3)==33&&R.Percent(2,3)==67&&R.Percent(5,0)==0&&R.Percent(400,310)==100&&R.Percent(-1,310)==0);
        Check("hp:fill-thresholds",R.FillColor(25)==0xC94040&&R.FillColor(26)==0xD89036&&R.FillColor(50)==0xD89036&&R.FillColor(51)==0x4CBB5E&&R.FillColor(0)==0xC94040&&R.FillColor(100)==0x4CBB5E);
        Check("hp:fill-bands",R.FillHighlight(10)==0xE87B6E&&R.FillHighlight(40)==0xF0BC6E&&R.FillHighlight(90)==0x7FDD82&&R.FillShade(10)==0x8C2A2A&&R.FillShade(40)==0x9C6420&&R.FillShade(90)==0x2E8F45);
        Check("hp:text-colour",R.HpTextColor(25)==0xFF9B8A&&R.HpTextColor(50)==0xFFE0A6&&R.HpTextColor(51)==0xF4F8FF);
        Check("hp:fill-width",R.FillWidth(276,155,310)==138&&R.FillWidth(276,400,310)==276&&R.FillWidth(276,-3,310)==0&&R.FillWidth(276,5,0)==0);
        Check("hp:segments",R.BarSegments==6);
    }

    static void Colours()
    {
        Check("colour:tier-ids",R.TierIds.Length==3&&R.TierIds[0]=="Brutality"&&R.TierIds[1]=="Tactic"&&R.TierIds[2]=="Survival");
        Check("colour:fallback-values",R.StatColor(0,false,0)==0xF26C6C&&R.StatColor(1,false,0)==0xB886F7&&R.StatColor(2,false,0)==0x36F087);
        int Rr(int c)=>(c>>16)&255;int Gg(int c)=>(c>>8)&255;int Bb(int c)=>c&255;
        int br=R.StatFallback(0),ta=R.StatFallback(1),su=R.StatFallback(2);
        Check("colour:brutality-red",Rr(br)>Gg(br)+60&&Rr(br)>Bb(br)+60);
        Check("colour:tactic-purple",Rr(ta)>Gg(ta)+30&&Bb(ta)>Gg(ta)+30);
        Check("colour:survival-green",Gg(su)>Rr(su)+60&&Gg(su)>Bb(su)+60);
        Check("colour:game-wins",R.StatColor(0,true,0x123456)==0x123456&&R.StatColor(2,true,unchecked((int)0xFF00FF00))==0x00FF00);
        Check("colour:game-black-falls-back",R.StatColor(1,true,0)==0xB886F7);
        Throws("colour:index-range",()=>R.StatColor(3,false,0));
        Check("colour:name-lobby",R.NameColor(true,1,6,0x61E0FF)==0x61E0FF);
        Check("colour:name-gold-unknown",R.NameColor(false,1,6,0x61E0FF)==0xF2D98C);
        Check("colour:name-gold-bad-index",R.NameColor(true,-1,6,0x61E0FF)==0xF2D98C&&R.NameColor(true,6,6,0x61E0FF)==0xF2D98C);
        Check("colour:name-gold-black",R.NameColor(true,0,6,0)==0xF2D98C);
        Check("colour:gold",R.NameGold==0xF2D98C);
    }

    static void Names()
    {
        Check("name:null",R.Name(null)=="Guest");
        Check("name:blank",R.Name("   ")=="Guest");
        Check("name:trim",R.Name("  Bob ")=="Bob");
        Check("name:control",R.Name("A\nB\tC\r")=="A B C");
        Check("name:control-only",R.Name("\n\t")=="Guest");
        foreach(var n in new[]{1,8,9,10,16,24,31,32,40,64})
        {
            var s=Repeat("Abcdefgh",n);
            Check("name:full-"+n,R.Name(s)==s&&!R.Name(s).Contains("…"));
        }
        var wide=Repeat("勇者한글",32);
        Check("name:wide-kept",R.Name(wide)==wide);
        Check("name:not-base-trim",R.Name("Abcdefghijklmnop")!="Abcdefgh…");
        // ui.Text.set_text escapes [<>&] itself (f@3411): the part passes the plain name, never pre-escaped entities.
        Check("uitext:plain",R.UiText("Bob")=="Bob");
        Check("uitext:not-pre-escaped",R.UiText("<3 A&B>")=="<3 A&B>");
        Check("uitext:entity-kept",R.UiText("&lt;")=="&lt;");
        Check("uitext:null-empty",R.UiText(null)==null&&R.UiText("")=="");
    }

    static void Layout()
    {
        var scales=R.NameScales();
        Check("layout:scales",scales.Length==4&&scales[0]==0.8&&scales[3]==0.65&&scales.Zip(scales.Skip(1),(a,b)=>a>b).All(x=>x));
        Check("layout:base-default-scale",R.NameScale==0.8);
        // "a slightly smaller font": the floor is at most 20% below the base scale
        Check("layout:floor-slightly-smaller",R.NameScaleFloor<R.NameScale&&R.NameScaleFloor>=R.NameScale*0.8-1e-9);
        // the panel covers the base plate (DrawPartyChip: shadow to x 303, name plate to y 45) and keeps the rows apart
        Check("layout:covers-base-width",R.BaseWidth+R.Shadow>=303);
        Check("layout:covers-base-height",R.PanelHeight+R.Shadow>=45);
        Check("layout:rows-apart",R.RowBottom<R.BarY-R.BarShell&&R.BarY+R.BarH+R.BarShell<=R.PanelHeight-8&&R.RowTop>=8);
        Check("layout:max-width",R.MaxWidth>R.BaseWidth&&R.MaxWidth<=480);
        string[] sets={"Abcdefghij","iiiiillll","WWWWWMMMMM","勇者한글勇","Ab勇Wi.","0123456789"};
        double[] stats={R.StatsWidth(6.3,6.3,6.3,true),R.StatsWidth(12.6,12.6,12.6,true),R.StatsWidth(18.9,18.9,18.9,true),R.StatsWidth(0,0,0,false)};
        bool allFit=true,widenOnlyAtFloor=true,withinMax=true,firstFit=true,short08=true,noOverflow=true,fullName=true;
        bool dropOnlyWhenNeeded=true,dropWhenNeeded=true,dropMinimal=true,roomConsistent=true,fewDigitStatsKept=true;int drops=0;
        for(int k=0;k<stats.Length;k++)foreach(var set in sets)for(int n=1;n<=32;n++)
        {
            double st=stats[k];
            var name=Repeat(set,n);var calls=new List<double>();
            var f=R.FitName(Model(name,calls),st);
            double w=name.Sum(Glyph)*f.Scale,atFloor=name.Sum(Glyph)*R.NameScaleFloor;
            fullName&=R.Name(name).Length==n;
            if(f.Overflow)noOverflow=false;
            allFit&=f.Overflow||(w<=f.Room+1e-9&&Math.Abs(f.NameWidth-w)<1e-9);
            widenOnlyAtFloor&=!f.Widened||f.Scale==R.NameScaleFloor;
            withinMax&=f.Width>=R.BaseWidth&&f.Width<=R.MaxWidth&&f.Scale>=R.NameScaleFloor&&f.Scale<=R.NameScale;
            // no larger scale would have fitted the base width
            foreach(var s in scales)if(s>f.Scale+1e-9)firstFit&=name.Sum(Glyph)*s>R.NameRoom(R.BaseWidth,st);
            if(f.Widened)firstFit&=atFloor>R.NameRoom(R.BaseWidth,st);
            if(n<=9&&set=="Abcdefghij")short08&=f.Scale==0.8&&f.Width==R.BaseWidth&&f.Tries==1;
            // last resort: stats dropped exactly when even the widest panel at the floor cannot hold the name next to them
            bool needed=st>0&&atFloor>R.NameRoom(R.MaxWidth,st);
            if(f.StatsDropped){drops++;dropOnlyWhenNeeded&=needed;dropMinimal&=f.Width==Math.Min(R.MaxWidth,R.WidthFor(atFloor,0))&&f.Scale==R.NameScaleFloor;}
            dropWhenNeeded&=!needed||f.StatsDropped;
            roomConsistent&=Math.Abs(f.Room-R.NameRoom(f.Width,f.StatsDropped?0:st))<1e-9;
            if(k<=1)fewDigitStatsKept&=!f.StatsDropped;     // one- and two-digit stats are never dropped for a Steam-length name
            Check($"layout:tries:{set.Length}:{st}:{n}",f.Tries==calls.Count&&calls.SequenceEqual(scales.Take(calls.Count)));
        }
        Check("layout:name-fits-1-32",allFit);
        Check("layout:no-overflow-1-32",noOverflow);
        Check("layout:widen-only-at-floor",widenOnlyAtFloor);
        Check("layout:within-limits",withinMax);
        Check("layout:first-fitting-scale",firstFit);
        Check("layout:short-name-keeps-0.8",short08);
        Check("layout:never-trimmed",fullName);
        Check("layout:drop-only-when-needed",dropOnlyWhenNeeded);
        Check("layout:drop-when-needed",dropWhenNeeded);
        Check("layout:drop-minimal-width",dropMinimal);
        Check("layout:room-matches-shown-stats",roomConsistent);
        Check("layout:one-two-digit-stats-kept-1-32",fewDigitStatsKept);
        Check("layout:drop-case-exercised",drops>0);
        // examples
        var f32=R.FitName(Model(Repeat("Abcdefghij",32),null),stats[1]);
        Check("layout:32-latin-shrinks",f32.Scale<0.8&&f32.Width==R.BaseWidth&&!f32.Widened&&!f32.StatsDropped);
        var w32=R.FitName(Model(Repeat("W",32),null),stats[1]);
        Check("layout:32-W-widens-keeps-stats",w32.Widened&&w32.Scale==R.NameScaleFloor&&w32.Width<R.MaxWidth&&!w32.StatsDropped&&!w32.Overflow);
        var fw=R.FitName(Model(Repeat("勇者",32),null),stats[1]);
        Check("layout:32-wide-widens",fw.Widened&&fw.Scale==R.NameScaleFloor&&fw.Width>R.BaseWidth&&fw.Width<=R.MaxWidth&&!fw.Overflow&&!fw.StatsDropped&&fw.NameWidth<=fw.Room);
        var fd=R.FitName(Model(Repeat("勇者",32),null),stats[2]);
        Check("layout:32-wide-3digit-drops-stats",fd.StatsDropped&&!fd.Overflow&&fd.Width<R.MaxWidth&&fd.Room==R.NameRoom(fd.Width,0)&&fd.NameWidth<=fd.Room);
        var huge=R.FitName(Model(Repeat("勇",80),null),stats[1]);
        Check("layout:huge-capped",huge.Overflow&&huge.Width==R.MaxWidth&&huge.Scale==R.NameScaleFloor&&huge.StatsDropped);
        var hugeNoStats=R.FitName(Model(Repeat("勇",80),null),0);
        Check("layout:huge-no-stats-capped",hugeNoStats.Overflow&&hugeNoStats.Width==R.MaxWidth&&!hugeNoStats.StatsDropped);
        Check("layout:width-for",R.WidthFor(10,0)==R.BaseWidth&&R.WidthFor(R.NameRoom(R.BaseWidth,0)+10.2,0)==R.BaseWidth+11&&R.WidthFor(300,50)==Math.Ceiling(R.BaseWidth+300-R.NameRoom(R.BaseWidth,50)));
        Check("layout:stats-visible",R.StatsVisible(true,false)&&!R.StatsVisible(true,true)&&!R.StatsVisible(false,false)&&!R.StatsVisible(false,true));
        // relayout on outside metric changes
        var m0=new double[]{0.8,0.8,120,16,0.6,0.6,40,12,0.7,0.7,7,14,0.7,0.7,7,14,0.7,0.7,7,14};
        Check("metrics:same",!R.MetricsChanged(m0,(double[])m0.Clone()));
        var m1=(double[])m0.Clone();m1[0]=1.6;Check("metrics:scale-changed",R.MetricsChanged(m0,m1));
        var m2=(double[])m0.Clone();m2[2]=121;Check("metrics:width-changed",R.MetricsChanged(m0,m2));
        var m3=(double[])m0.Clone();m3[19]=15;Check("metrics:last-entry",R.MetricsChanged(m0,m3));
        var m4=(double[])m0.Clone();m4[5]+=1e-9;Check("metrics:tolerance",!R.MetricsChanged(m0,m4));
        var n0=(double[])m0.Clone();n0[3]=double.NaN;var n1=(double[])n0.Clone();Check("metrics:nan-both",!R.MetricsChanged(n0,n1));
        Check("metrics:nan-one",R.MetricsChanged(m0,n0)&&R.MetricsChanged(n0,m0));
        Check("metrics:null-or-length",R.MetricsChanged(null,m0)&&R.MetricsChanged(m0,null)&&R.MetricsChanged(m0,new double[3]));
        Check("layout:stats-hidden-more-room",R.NameRoom(R.BaseWidth,0)>R.NameRoom(R.BaseWidth,stats[0])&&R.NameRoom(R.BaseWidth,0)==R.BaseWidth-2*R.Pad);
        Check("layout:negative-measure",R.FitName(_=>-5,0).Scale==0.8);
        // stat positions: right-aligned, in order Brutality, Tactics, Survival, gaps of StatGap; the name ends before them
        double W=320,w0=7,w1=14,w2=21;
        double x0=R.StatX(0,W,w0,w1,w2),x1=R.StatX(1,W,w0,w1,w2),x2=R.StatX(2,W,w0,w1,w2);
        Check("layout:stat-right",Math.Abs(x2+w2-(W-R.Pad))<1e-9);
        Check("layout:stat-order",x0<x1&&x1<x2&&Math.Abs(x0+w0+R.StatGap-x1)<1e-9&&Math.Abs(x1+w1+R.StatGap-x2)<1e-9);
        double sw=R.StatsWidth(w0,w1,w2,true);
        Check("layout:stats-width",Math.Abs(sw-(w0+w1+w2+2*R.StatGap))<1e-9&&R.StatsWidth(w0,w1,w2,false)==0);
        Check("layout:name-before-stats",Math.Abs(R.Pad+R.NameRoom(W,sw)+R.NameGap-x0)<1e-9);
        // HP text centred in the bar
        Check("layout:hp-centred",Math.Abs(R.HpX(300,60)+30-(R.BarX+R.BarWidth(300)/2))<1e-9&&R.HpX(300,1000)==R.BarX);
        Check("layout:bar-width",R.BarWidth(300)==276);
        Check("layout:centre-y",R.CenterY(8,29,15,9)==Math.Round(8+3.0)&&R.CenterY(8,29,0,9)==9&&R.CenterY(8,29,-1,7)==7);
    }

    static void Slots()
    {
        bool round=true;
        for(int local=1;local<=4;local++)for(int remote=1;remote<=5;remote++)
        {
            if(R.SlotOf(local,remote,out var slot)){round&=R.RemoteIdForSlot(local,slot)==remote&&slot>=0;}
            else round&=remote==local;
        }
        Check("slot:roundtrip",round);
        Check("slot:host-client",R.SlotOf(1,2,out var a)&&a==0&&R.RemoteIdForSlot(1,0)==2);
        Check("slot:client-host",R.SlotOf(2,1,out var b)&&b==0&&R.RemoteIdForSlot(2,0)==1);
        Check("slot:client-other",R.SlotOf(2,3,out var c)&&c==1&&R.RemoteIdForSlot(2,1)==3);
        Check("slot:invalid",!R.SlotOf(0,2,out _)&&!R.SlotOf(2,0,out _)&&!R.SlotOf(2,2,out _)&&R.RemoteIdForSlot(0,0)==0&&R.RemoteIdForSlot(2,-1)==0);
    }

    static void Gate()
    {
        var g=new R.Gate();
        Check("gate:fresh",!g.Tripped&&g.Faults==0);
        g.Ok();
        Check("gate:trips-on-first-fault",g.Fail()&&g.Tripped&&g.Faults==1);
        g.Ok();
        Check("gate:stays-tripped",g.Tripped);
        Check("log:first",R.LogAllowed(false,0,100,60000,0));
        Check("log:cooldown",!R.LogAllowed(true,100,200,60000,1));
        Check("log:after-cooldown",R.LogAllowed(true,100,60100,60000,1));
        Check("log:cap",!R.LogAllowed(false,0,100,60000,R.MaxLogLines));
    }
}
