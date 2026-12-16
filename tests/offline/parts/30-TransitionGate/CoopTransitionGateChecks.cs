using System;
using System.Collections.Generic;
using System.Linq;
using R=CoopTransitionGateRules;

// Managed checks of CoopTransitionGateRules (no game assemblies). Run by Test-Managed.ps1, which also compiles mutants of the
// rules and requires every mutant to fail at least one check.
public static class CoopTransitionGateChecks
{
    public static List<string> Run(out int total)
    {
        var failed=new List<string>();int count=0;
        void Check(string name,bool ok){count++;if(!ok)failed.Add(name);}
        R.GateKey K(string level,string branch,string npc,int cx,int cy){if(!R.TryKey(level,branch,npc,cx,cy,out var k))throw new InvalidOperationException("bad test key");return k;}

        // ---- names, branch ----
        Check("npc-names",R.NpcName(R.KindPerk)=="PerkMaster"&&R.NpcName(R.KindCollector)=="Collector"&&R.NpcName(0)==null);
        Check("branch-part-main",R.Branch(true,0,false,false)=="0");
        Check("branch-part-token",R.Branch(true,0x6A123456,true,false)==0x6A123456.ToString());
        Check("branch-part-unknown-main-rule",R.Branch(true,-1,false,false)=="0");
        Check("branch-no-part-main",R.Branch(false,-1,false,false)=="0");
        Check("branch-no-part-sub-unknown",R.Branch(false,-1,true,false)=="-");
        Check("branch-no-part-secret-unknown",R.Branch(false,-1,false,true)=="-");

        // ---- key ----
        Check("level-valid",R.ValidLevel("T_Courtyard")&&R.ValidLevel("PrisonCourtyard")&&R.ValidLevel("a.b-c/d"));
        Check("level-invalid",!R.ValidLevel(null)&&!R.ValidLevel("")&&!R.ValidLevel("a|b")&&!R.ValidLevel("a b")&&!R.ValidLevel(new string('x',65)));
        Check("branch-valid",R.ValidBranch("-")&&R.ValidBranch("0")&&R.ValidBranch("1778384896"));
        Check("branch-invalid",!R.ValidBranch("-1")&&!R.ValidBranch("01")&&!R.ValidBranch(" 1")&&!R.ValidBranch("abc")&&!R.ValidBranch("")&&!R.ValidBranch(null));
        Check("key-format",K("T_Courtyard","0","PerkMaster",12,34).ToString()=="T_Courtyard|0|PerkMaster|12:34");
        Check("key-rejects-npc",!R.TryKey("T_A","0","Bob",1,1,out _));
        Check("key-rejects-cell",!R.TryKey("T_A","0","PerkMaster",-1,1,out _)&&!R.TryKey("T_A","0","PerkMaster",1,R.MaxCell+1,out _));
        var a=K("T_A","0","PerkMaster",10,20);
        Check("same-gate-equal",R.SameGate(a,K("T_A","0","PerkMaster",10,20)));
        Check("same-gate-wildcard-left",R.SameGate(K("T_A","-","PerkMaster",10,20),a));
        Check("same-gate-wildcard-right",R.SameGate(a,K("T_A","-","PerkMaster",10,20)));
        Check("same-gate-other-branch",!R.SameGate(a,K("T_A","1778384896","PerkMaster",10,20)));
        Check("same-gate-other-npc",!R.SameGate(a,K("T_A","0","Collector",10,20)));
        Check("same-gate-cell-jitter",R.SameGate(a,K("T_A","0","PerkMaster",10,19))&&R.SameGate(a,K("T_A","0","PerkMaster",11,20))&&R.SameGate(a,K("T_A","0","PerkMaster",9,21)));
        Check("same-gate-cell-jitter-2",R.SameGate(a,K("T_A","0","PerkMaster",12,20))&&R.SameGate(a,K("T_A","0","PerkMaster",10,18))&&R.SameGate(K("T_A","0","PerkMaster",8,22),a));
        Check("same-gate-other-cell",!R.SameGate(a,K("T_A","0","PerkMaster",13,20))&&!R.SameGate(a,K("T_A","0","PerkMaster",10,23))&&
            !R.SameGate(a,K("T_A","0","PerkMaster",7,20))&&!R.SameGate(a,K("T_A","0","PerkMaster",10,17)));
        Check("same-gate-jitter-needs-npc-level-branch",!R.SameGate(a,K("T_A","0","Collector",10,21))&&!R.SameGate(a,K("T_B","0","PerkMaster",10,21))&&
            !R.SameGate(a,K("T_A","1778384896","PerkMaster",10,21)));
        Check("same-cell",R.SameCell(5,5,5,5)&&R.SameCell(5,5,7,3)&&!R.SameCell(5,5,8,5)&&!R.SameCell(5,5,5,2)&&!R.SameCell(0,0,R.MaxCell,R.MaxCell)&&
            R.SameCell(int.MaxValue,0,int.MaxValue-2,0)&&!R.SameCell(int.MinValue,0,int.MaxValue,0));
        Check("same-gate-other-level",!R.SameGate(a,K("T_B","0","PerkMaster",10,20)));

        // ---- wire ----
        Check("wire-capability",R.Capability(2)=="CPTG1|C|2\n");
        Check("wire-done",R.Done(1,K("T_Courtyard","0","PerkMaster",12,34))=="CPTG1|D|1|T_Courtyard|0|PerkMaster|12:34|1\n");
        Check("parse-capability",R.TryParse("CPTG1|C|2\n",out var m1)&&m1.Kind==R.Kind.Capability&&m1.Sender==2);
        Check("parse-done-roundtrip",R.TryParse(R.Done(7,a),out var m2)&&m2.Kind==R.Kind.Done&&m2.Sender==7&&m2.Key.ToString()==a.ToString());
        Check("parse-crlf",R.TryParse("CPTG1|D|1|T_A|-|Collector|1:2|1\r\n",out var m3)&&m3.Key.Branch=="-"&&m3.Key.Npc=="Collector");
        foreach(var bad in new[]{"CPTG2|C|2","CPTG1|C|0","CPTG1|C|02","CPTG1|C|2|x","CPTG1|X|2","CPTG1|D|1|T_A|0|PerkMaster|1:2","CPTG1|D|1|T_A|0|PerkMaster|1:2|0",
            "CPTG1|D|1|T_A|0|PerkMaster|1:2|1|x","CPTG1|D|0|T_A|0|PerkMaster|1:2|1","CPTG1|D|1|T_A|0|Bob|1:2|1","CPTG1|D|1|T_A|x|PerkMaster|1:2|1",
            "CPTG1|D|1|T A|0|PerkMaster|1:2|1","CPTG1|D|1|T_A|0|PerkMaster|-1:2|1","CPTG1|D|1|T_A|0|PerkMaster|1:2:3|1","CPTG1|D|1|T_A|0|PerkMaster|1|1","cptg1|C|2",null,""})
            Check("parse-rejects:"+(bad??"null"),!R.TryParse(bad,out _));
        Check("parse-rejects-long",!R.TryParse("CPTG1|D|1|"+new string('a',300)+"|0|PerkMaster|1:2|1",out _));

        // ---- decision ----
        R.Inputs Ok()=>new R.Inputs{WantOpen=true,Enabled=true,Session=true,Connected=true,SinglePartner=true,PartnerCapable=true};
        R.Verdict V(R.Inputs i,out string why)=>R.Decide(i,out why);
        var i0=Ok();i0.WantOpen=false;i0.PartnerDone=false;
        Check("closing-passes-unchanged",V(i0,out var w0)==R.Verdict.Pass&&w0=="closing");
        var i0b=Ok();i0b.WantOpen=false;i0b.Released=true;i0b.Connected=false;
        Check("closing-passes-always",V(i0b,out _)==R.Verdict.Pass);
        var i1=Ok();i1.Enabled=false;Check("disabled-passes",V(i1,out var w1)==R.Verdict.Pass&&w1=="off");
        var i2=Ok();i2.Session=false;i2.Connected=false;Check("solo-passes",V(i2,out var w2)==R.Verdict.Pass&&w2=="solo");
        var i3=Ok();i3.Released=true;i3.Connected=false;Check("released-passes-before-anything",V(i3,out var w3)==R.Verdict.Pass&&w3=="released");
        var i4=Ok();i4.Connected=false;i4.PartnerCapable=false;Check("disconnected-releases",V(i4,out var w4)==R.Verdict.Release&&w4=="partner-disconnected");
        var i5=Ok();i5.SinglePartner=false;Check("three-players-releases",V(i5,out var w5)==R.Verdict.Release&&w5=="more-than-two-players");
        var i6=Ok();i6.PartnerCapable=false;Check("no-capability-releases",V(i6,out var w6)==R.Verdict.Release&&w6=="partner-without-gate");
        var i7=Ok();i7.PartnerDowned=true;Check("downed-releases",V(i7,out var w7)==R.Verdict.Release&&w7=="partner-downed");
        var i8=Ok();i8.PartnerLeftLevel=true;Check("left-level-releases",V(i8,out var w8)==R.Verdict.Release&&w8=="partner-left-level");
        var i9=Ok();i9.PartnerDone=true;Check("partner-done-releases",V(i9,out var w9)==R.Verdict.Release&&w9=="partner-done");
        Check("otherwise-holds",V(Ok(),out var w10)==R.Verdict.Hold&&w10=="waiting");
        var i11=Ok();i11.PartnerDowned=true;i11.PartnerDone=true;Check("downed-before-done",V(i11,out var w11)==R.Verdict.Release&&w11=="partner-downed");
        Check("hold-only-when-all-hold",Enumerable.Range(0,512).All(bits=>{
            var x=new R.Inputs{WantOpen=(bits&1)!=0,Enabled=(bits&2)!=0,Session=(bits&4)!=0,Connected=(bits&8)!=0,SinglePartner=(bits&16)!=0,PartnerCapable=(bits&32)!=0,
                PartnerDowned=(bits&64)!=0,PartnerLeftLevel=(bits&128)!=0,PartnerDone=(bits&256)!=0,Released=false};
            bool hold=x.WantOpen&&x.Enabled&&x.Session&&x.Connected&&x.SinglePartner&&x.PartnerCapable&&!x.PartnerDowned&&!x.PartnerLeftLevel&&!x.PartnerDone;
            return (R.Decide(x,out _)==R.Verdict.Hold)==hold;}));
        Check("never-hold-when-released",Enumerable.Range(0,512).All(bits=>{
            var x=new R.Inputs{WantOpen=(bits&1)!=0,Enabled=(bits&2)!=0,Session=(bits&4)!=0,Connected=(bits&8)!=0,SinglePartner=(bits&16)!=0,PartnerCapable=(bits&32)!=0,
                PartnerDowned=(bits&64)!=0,PartnerLeftLevel=(bits&128)!=0,PartnerDone=(bits&256)!=0,Released=true};
            return R.Decide(x,out _)!=R.Verdict.Hold;}));

        // ---- partner left the level ----
        var left=new R.LeftLevel();
        Check("left-unknown",!left.Step(false,false,1000));
        Check("left-same",!left.Step(true,true,1000));
        Check("left-starts",!left.Step(true,false,1000));
        Check("left-before-3s",!left.Step(true,false,3999));
        Check("left-at-3s",left.Step(true,false,4000)&&left.Latched);
        Check("left-latched-while-unknown",left.Step(false,false,4500)&&left.Latched);
        Check("left-clears-on-confirmed-return",!left.Step(true,true,5000)&&!left.Latched);
        left.Reset();Check("left-reset",!left.Latched&&!left.Step(true,true,6000));
        var left2=new R.LeftLevel();left2.Step(true,false,1000);left2.Step(true,true,2000);
        Check("left-flicker-restarts",!left2.Step(true,false,2500)&&!left2.Step(true,false,5499)&&left2.Step(true,false,5500));

        // ---- timing helpers ----
        Check("capable-none",!R.Capable(0,5000));
        Check("capable-fresh",R.Capable(1000,1000+R.CapabilityTtlMs));
        Check("capable-stale",!R.Capable(1000,1001+R.CapabilityTtlMs));
        Check("capable-clock-back",!R.Capable(5000,4000));
        Check("due",R.Due(0,10,500)&&!R.Due(100,599,500)&&R.Due(100,600,500)&&R.Due(1000,10,500));
        Check("near",R.Near(10,10,34,-14)&&!R.Near(10,10,35,10)&&!R.Near(10,10,10,-15));
        Check("show-wait",R.ShowWait(true,false,true,0,100)&&!R.ShowWait(false,false,true,0,100)&&!R.ShowWait(true,true,true,0,100)&&
            !R.ShowWait(true,false,false,0,100)&&!R.ShowWait(true,false,true,100,100+R.WaitMessageMs-1)&&R.ShowWait(true,false,true,100,100+R.WaitMessageMs));
        Check("open-now",R.OpenNow(true,false,true,R.Verdict.Release)&&!R.OpenNow(false,false,true,R.Verdict.Release)&&!R.OpenNow(true,true,true,R.Verdict.Release)&&
            !R.OpenNow(true,false,false,R.Verdict.Release)&&!R.OpenNow(true,false,true,R.Verdict.Hold)&&!R.OpenNow(true,false,true,R.Verdict.Pass));
        Check("note-release",R.NoteRelease(true,"partner-downed")&&R.NoteRelease(true,"partner-left-level")&&R.NoteRelease(true,"partner-disconnected")&&
            !R.NoteRelease(true,"partner-done")&&!R.NoteRelease(true,"partner-without-gate")&&!R.NoteRelease(false,"partner-downed"));

        // ---- texts ----
        var texts=new List<string>();
        foreach(var key in new[]{"waiting","partner-downed","partner-left-level","partner-disconnected"})
            foreach(var ru in new[]{false,true})foreach(var name in new[]{"Bob",null," "}){var t=R.Text(key,ru,name);if(t!=null)texts.Add(t);}
        Check("texts-all-present",texts.Count==24);
        Check("texts-glyph-safe",texts.All(t=>t.IndexOfAny(new[]{'…','—','–',' ','•'})<0));
        Check("text-waiting-names",R.Text("waiting",false,"Bob").Contains("Bob")&&R.Text("waiting",true,"Bob").Contains("Bob"));
        Check("text-waiting-default",R.Text("waiting",false,null).Contains("your partner"));
        Check("text-unknown-null",R.Text("partner-done",false,"Bob")==null);

        // ---- fault gate ----
        var g=new R.Gate();for(int n=0;n<7;n++)g.Fail();
        Check("gate-7-open",!g.Tripped);g.Ok();for(int n=0;n<7;n++)g.Fail();Check("gate-ok-resets",!g.Tripped);g.Fail();Check("gate-8-trips",g.Tripped);
        var g2=new R.Gate();for(int n=0;n<63;n++){g2.Fail();g2.Ok();}Check("gate-63-open",!g2.Tripped);g2.Fail();Check("gate-64-trips",g2.Tripped);

        total=count;return failed;
    }
}
