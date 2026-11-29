using System;
using System.Collections.Generic;
using System.Linq;
using R=CoopBranchVisibilityRules;

// Managed checks of CoopBranchVisibilityRules (no game assemblies). Run by Test-Managed.ps1, which also compiles mutants of
// the rules and requires every mutant to fail at least one check.
public static class CoopBranchVisibilityChecks
{
    public static List<string> Run(out int total)
    {
        var failed=new List<string>();int count=0;
        void Check(string name,bool ok){count++;if(!ok)failed.Add(name);}

        // ---- key ----
        Check("key-sub-sorted-dedup",R.Key("T_Courtyard",123,60,40,false,true,new[]{7,3,7})=="T_Courtyard|123|60x40|SUB:3,7");
        Check("key-sub-trimmed-id",R.Key(" T_Roof ",5,10,20,false,true,new[]{1})=="T_Roof|5|10x20|SUB:1");
        Check("key-sub-no-zchild-main",R.Key("PrisonStart",9,30,30,false,false,null)=="PrisonStart|9|30x30|MAIN");
        Check("key-secret-has-no-seed",R.Key("SecretX",77,12,8,true,false,null)=="SECRET|SecretX|12x8");
        Check("key-secret-seed-independent",R.Key("SecretX",77,12,8,true,true,new[]{2})==R.Key("SecretX",-4,12,8,true,false,null));
        Check("key-seed-matters-for-sub",R.Key("T_A",1,10,10,false,true,new[]{1})!=R.Key("T_A",2,10,10,false,true,new[]{1}));
        Check("key-links-matter",R.Key("T_A",1,10,10,false,true,new[]{1})!=R.Key("T_A",1,10,10,false,true,new[]{2}));
        Check("key-size-matters",R.Key("T_A",1,10,10,false,true,new[]{1})!=R.Key("T_A",1,10,11,false,true,new[]{1}));
        Check("key-null-level",R.Key(null,1,1,1,false,false,null)==null&&R.Key("  ",1,1,1,false,false,null)==null);
        Check("key-negative-seed-invariant",R.Key("T_A",-5,1,1,false,false,null)=="T_A|-5|1x1|MAIN");
        Check("complete-secret",R.KeyComplete(true,true,0));
        Check("complete-main-shape",R.KeyComplete(false,false,0));
        Check("incomplete-zchild-without-links",!R.KeyComplete(false,true,0));
        Check("complete-zchild-with-links",R.KeyComplete(false,true,2));

        // ---- token ----
        Check("token-fnv-vector-a",R.Token("a")==0x6A0C292C);            // FNV-1a("a")=0xE40C292C
        Check("token-fnv-vector-foobar",R.Token("foobar")==0x6A9CF968);  // FNV-1a("foobar")=0xBF9CF968
        Check("token-empty-zero",R.Token("")==0&&R.Token(null)==0);
        var keys=new[]{"T_A|1|10x10|SUB:1","T_A|1|10x10|SUB:2","T_A|2|10x10|SUB:1","SECRET|S|1x1","SECRET|S|1x2","PrisonStart|9|30x30|MAIN"};
        Check("token-distinct-keys",keys.Select(R.Token).Distinct().Count()==keys.Length);
        Check("token-deterministic",keys.All(k=>R.Token(k)==R.Token(new string(k.ToCharArray()))));
        Check("token-tagged-positive",keys.All(k=>R.Token(k)>0&&R.IsStable(R.Token(k))));
        Check("token-never-main",keys.All(k=>R.Token(k)!=0));
        Check("stable-zero-false",!R.IsStable(0));
        Check("stable-index-false",Enumerable.Range(1,4096).All(i=>!R.IsStable(i)));
        Check("stable-negative-false",!R.IsStable(-1)&&!R.IsStable(int.MinValue));
        Check("stable-other-tag-false",!R.IsStable(0x7A000001)&&!R.IsStable(0x6B000001)&&!R.IsStable(0x2A000001));
        Check("stable-tag-true",R.IsStable(0x6A000000)&&R.IsStable(0x6AFFFFFF));

        // ---- relation ----
        int a=R.Token("T_A|1|10x10|SUB:1"),b=R.Token("T_A|1|10x10|SUB:2");
        Check("rel-no-room-unknown",R.Relate(false,"T_A",a,"T_A",a,"T_A")==R.Relation.Unknown);
        Check("rel-null-token-unknown",R.Relate(true,"T_A",null,"T_A",a,"T_A")==R.Relation.Unknown);
        Check("rel-negative-remote-unknown",R.Relate(true,"T_A",-1,"T_A",0,"T_A")==R.Relation.Unknown);
        Check("rel-empty-room-level-unknown",R.Relate(true," ",0,"T_A",0,"T_A")==R.Relation.Unknown);
        Check("rel-unset-local-unknown",R.Relate(true,"T_A",a,"T_A",int.MinValue,"T_A")==R.Relation.Unknown);
        Check("rel-empty-local-level-unknown",R.Relate(true,"T_A",a,"T_A",0,"")==R.Relation.Unknown);
        Check("rel-empty-marker-level-unknown",R.Relate(true,"T_A",a,null,0,"T_A")==R.Relation.Unknown);
        Check("rel-remote-other-level-unknown",R.Relate(true,"T_B",a,"T_A",0,"T_A")==R.Relation.Unknown);
        Check("rel-stale-local-marker-unknown",R.Relate(true,"T_A",a,"T_B",0,"T_A")==R.Relation.Unknown);
        Check("rel-level-trimmed",R.Relate(true," T_A ",a,"T_A ",a,"T_A")==R.Relation.Same);
        Check("rel-level-case-sensitive",R.Relate(true,"t_a",a,"T_A",0,"T_A")==R.Relation.Unknown);
        Check("rel-both-main-same",R.Relate(true,"T_A",0,"T_A",0,"T_A")==R.Relation.Same);
        Check("rel-both-branch-same",R.Relate(true,"T_A",a,"T_A",a,"T_A")==R.Relation.Same);
        Check("rel-main-vs-branch-different",R.Relate(true,"T_A",a,"T_A",0,"T_A")==R.Relation.Different);
        Check("rel-branch-vs-main-different",R.Relate(true,"T_A",0,"T_A",a,"T_A")==R.Relation.Different);
        Check("rel-main-vs-legacy-index-different",R.Relate(true,"T_A",3,"T_A",0,"T_A")==R.Relation.Different);
        Check("rel-two-branches-different",R.Relate(true,"T_A",a,"T_A",b,"T_A")==R.Relation.Different);
        Check("rel-legacy-vs-branch-unknown",R.Relate(true,"T_A",3,"T_A",a,"T_A")==R.Relation.Unknown);
        Check("rel-legacy-vs-legacy-unknown",R.Relate(true,"T_A",3,"T_A",4,"T_A")==R.Relation.Unknown);
        Check("rel-legacy-equal-same",R.Relate(true,"T_A",3,"T_A",3,"T_A")==R.Relation.Same);

        // ---- hysteresis ----
        long f=1000,hold=R.HoldTicks(f);
        Check("hold-0.4s",hold==400);
        var t=new R.Track();bool changed,started;
        Check("step-first-different-not-hidden",!R.Step(t,R.Relation.Different,5000,hold,out changed,out started)&&!changed&&started);
        Check("step-before-hold-not-hidden",!R.Step(t,R.Relation.Different,5399,hold,out changed,out started)&&!changed&&!started);
        Check("step-at-hold-hidden",R.Step(t,R.Relation.Different,5400,hold,out changed,out started)&&changed&&!started);
        Check("step-stays-hidden",R.Step(t,R.Relation.Different,9000,hold,out changed,out started)&&!changed);
        Check("step-same-shows-at-once",!R.Step(t,R.Relation.Same,9001,hold,out changed,out started)&&changed&&t.DifferentSince==0);
        Check("step-changes-counted",t.Changes==2);
        R.Step(t,R.Relation.Different,10000,hold,out _,out _);R.Step(t,R.Relation.Different,10500,hold,out _,out _);
        Check("step-unknown-shows",!R.Step(t,R.Relation.Unknown,10600,hold,out changed,out _)&&changed);
        var u=new R.Track();R.Step(u,R.Relation.Different,100,hold,out _,out _);
        Check("step-flicker-restarts",!R.Step(u,R.Relation.Same,300,hold,out _,out _)&&!R.Step(u,R.Relation.Different,450,hold,out _,out started)&&started&&!R.Step(u,R.Relation.Different,849,hold,out _,out _)&&R.Step(u,R.Relation.Different,850,hold,out _,out _));
        var z=new R.Track();
        Check("step-zero-clock-safe",!R.Step(z,R.Relation.Different,0,hold,out _,out started)&&started&&z.DifferentSince==1);
        z.Reset();Check("reset",z.DifferentSince==0&&!z.Hidden&&z.Last==R.Relation.Unknown);

        // ---- scope rules ----
        Check("keep-only-turns-true-false",R.KeepVisible(true,false)&&!R.KeepVisible(true,true)&&!R.KeepVisible(false,false)&&!R.KeepVisible(false,true));
        Check("corpse-truth",R.CorpseInScope(true,false)&&!R.CorpseInScope(true,true)&&!R.CorpseInScope(false,false)&&!R.CorpseInScope(false,true));
        Check("head-restore-truth",R.RestoreHeadBatches(true,false,true)&&R.RestoreHeadBatches(true,true,false)&&!R.RestoreHeadBatches(true,true,true)&&!R.RestoreHeadBatches(false,false,false));
        Check("marker-truth",R.MarkerWanted(true,true,true,true)&&!R.MarkerWanted(false,true,true,true)&&!R.MarkerWanted(true,false,true,true)&&!R.MarkerWanted(true,true,false,true)&&!R.MarkerWanted(true,true,true,false));
        Check("dot-icon-visibility",R.DotVisible(false)&&!R.DotVisible(true)&&R.IconVisible(true)&&!R.IconVisible(false));
        Check("icon-scale",Math.Abs(R.IconScale(2.0)-0.25)<1e-12&&R.IconScale(0)==0.5&&R.IconScale(double.NaN)==0.5&&R.IconScale(-1)==0.5);
        Check("marker-alpha-steady",R.MarkerAlpha>0.3&&R.MarkerAlpha<1.0);

        // ---- fault gate (PartGate thresholds) ----
        var g=new R.Gate();for(int i=0;i<7;i++)g.Fail();
        Check("gate-7-consecutive-open",!g.Tripped);
        g.Ok();for(int i=0;i<7;i++)g.Fail();
        Check("gate-ok-resets-consecutive",!g.Tripped&&g.Faults==14);
        g.Fail();Check("gate-8th-consecutive-trips",g.Tripped);
        var g2=new R.Gate();for(int i=0;i<63;i++){g2.Fail();g2.Ok();}
        Check("gate-63-total-open",!g2.Tripped);g2.Fail();Check("gate-64-total-trips",g2.Tripped);

        // ---- log budget ----
        var lb=new R.LogBudget(3,100);
        Check("budget-first",lb.Allow("a",1000));Check("budget-cooldown",!lb.Allow("a",1050));Check("budget-after-cooldown",lb.Allow("a",1100));
        Check("budget-other-key",lb.Allow("b",1101));Check("budget-cap",!lb.Allow("c",5000)&&lb.Used==3);

        // ---- describe ----
        Check("describe",R.Describe(0)=="main"&&R.Describe(-1)=="none"&&R.Describe(3)=="index:3"&&R.Describe(0x6A0C292C)=="branch:0C292C");

        total=count;return failed;
    }
}
