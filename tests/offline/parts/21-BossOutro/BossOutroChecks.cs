using System;
using System.Collections.Generic;
using System.Linq;
using R=BossOutroRules;

// Managed checks of the pure rules of CoopBossOutroFix (source\BossOutroRules.cs). No game needed.
// Each decision is checked against an oracle table; every table is then run against deliberately broken copies of the
// decision (mutants) and each mutant must be caught by at least one row (a mutant that survives is a failure: the table
// would not notice that bug).
public static class BossOutroChecks
{
    sealed class Row<TIn>{public string Name;public TIn In;public object Want;}
    public static int Run()
    {
        var failed=new List<string>();int count=0;
        void Check(string name,bool ok){count++;if(!ok)failed.Add(name);}
        int mutants=0,killed=0;
        void Mutants<TIn>(string table,List<Row<TIn>> rows,params (string Name,Func<TIn,object> Impl)[] variants)
        {
            foreach(var (name,impl) in variants)
            {
                mutants++;
                bool caught=rows.Any(r=>{try{return !Equals(impl(r.In),r.Want);}catch{return true;}});
                if(caught)killed++;else failed.Add("mutant-survived:"+table+":"+name);
            }
        }
        void Table<TIn>(string table,List<Row<TIn>> rows,Func<TIn,object> real){foreach(var r in rows)Check(table+":"+r.Name,Equals(real(r.In),r.Want));}

        // ---- constants that the log regexes and the plan rely on ----
        Check("plain-scene-type",R.PlainSceneType=="dc.GameCinematic");
        Check("stuck-after-20s",R.StuckSeconds==20.0);
        Check("recheck-half-second",R.RecheckSeconds==0.5);
        Check("describe-authoritative",R.Describe(R.Release.AuthoritativeDeath)=="authoritative-death");
        Check("describe-destroyed",R.Describe(R.Release.BossDestroyed)=="boss-destroyed");
        Check("describe-stuck",R.Describe(R.Release.Stuck)=="stuck");
        Check("describe-none",R.Describe(R.Release.None)=="none");

        // ---- exact plain-scene type ----
        Check("plain-exact",R.IsPlainScene("dc.GameCinematic"));
        Check("plain-case-sensitive",!R.IsPlainScene("dc.gamecinematic"));
        Check("plain-no-prefix",!R.IsPlainScene("dc.GameCinematicX"));
        Check("plain-no-suffix",!R.IsPlainScene("x.dc.GameCinematic"));
        Check("plain-not-typed-boss-scene",!R.IsPlainScene("dc.cine.BeholderDeath"));
        Check("plain-not-transition",!R.IsPlainScene("dc.cine.LevelTransition"));
        Check("plain-null",!R.IsPlainScene(null));
        Check("plain-empty",!R.IsPlainScene(""));

        // ---- scene identity ----
        Check("same-scene",R.SameScene(0x1000,7,0x1000,7));
        Check("same-scene-other-ptr",!R.SameScene(0x1000,7,0x2000,7));
        Check("same-scene-reused-address",!R.SameScene(0x1000,8,0x1000,7));
        Check("same-scene-zero-ptr",!R.SameScene(0,0,0,0));

        // ---- step 1: record ----
        const string P="dc.GameCinematic";
        var record=new List<Row<(bool C,bool Res,long Bp,int Bu,long Ap,int Au,bool Ad,string At)>>
        {
            new(){Name="client-new-plain-scene-from-none",In=(true,true,0,0,0x1000,5,false,P),Want=true},
            new(){Name="client-new-plain-scene-replaces-dialog",In=(true,true,0x2000,3,0x1000,5,false,P),Want=true},
            new(){Name="client-new-scene-reused-address",In=(true,true,0x1000,4,0x1000,5,false,P),Want=true},
            new(){Name="host-never",In=(false,true,0,0,0x1000,5,false,P),Want=false},
            new(){Name="returned-false",In=(true,false,0,0,0x1000,5,false,P),Want=false},
            new(){Name="no-scene-after",In=(true,true,0,0,0,0,false,""),Want=false},
            new(){Name="same-scene-as-before",In=(true,true,0x1000,5,0x1000,5,false,P),Want=false},
            new(){Name="scene-destroyed",In=(true,true,0,0,0x1000,5,true,P),Want=false},
            new(){Name="typed-scene",In=(true,true,0,0,0x1000,5,false,"dc.cine.BeholderDeath"),Want=false},
            new(){Name="subclass-scene",In=(true,true,0,0,0x1000,5,false,"dc.cine.MajorItemFound"),Want=false},
        };
        Table("record",record,i=>R.ShouldRecord(i.C,i.Res,i.Bp,i.Bu,i.Ap,i.Au,i.Ad,i.At));
        Mutants("record",record,
            ("ignores-role",i=>i.Res&&i.Ap!=0&&!i.Ad&&R.IsPlainScene(i.At)&&!R.SameScene(i.Ap,i.Au,i.Bp,i.Bu)),
            ("ignores-result",i=>i.C&&i.Ap!=0&&!i.Ad&&R.IsPlainScene(i.At)&&!R.SameScene(i.Ap,i.Au,i.Bp,i.Bu)),
            ("ignores-newness",i=>i.C&&i.Res&&i.Ap!=0&&!i.Ad&&R.IsPlainScene(i.At)),
            ("pointer-only-newness",i=>i.C&&i.Res&&i.Ap!=0&&!i.Ad&&R.IsPlainScene(i.At)&&i.Ap!=i.Bp),
            ("ignores-destroyed",i=>i.C&&i.Res&&i.Ap!=0&&R.IsPlainScene(i.At)&&!R.SameScene(i.Ap,i.Au,i.Bp,i.Bu)),
            ("any-scene-type",i=>i.C&&i.Res&&i.Ap!=0&&!i.Ad&&!R.SameScene(i.Ap,i.Au,i.Bp,i.Bu)),
            ("prefix-type-match",i=>i.C&&i.Res&&i.Ap!=0&&!i.Ad&&(i.At??"").StartsWith("dc.",StringComparison.Ordinal)&&!R.SameScene(i.Ap,i.Au,i.Bp,i.Bu)));

        // ---- step 2: guard ----
        var guard=new List<Row<(bool Armed,long Boss,long Mob,bool Current)>>
        {
            new(){Name="recorded-boss-current-scene",In=(true,0x10,0x10,true),Want=true},
            new(){Name="not-armed",In=(false,0x10,0x10,true),Want=false},
            new(){Name="other-mob",In=(true,0x10,0x20,true),Want=false},
            new(){Name="scene-not-current",In=(true,0x10,0x10,false),Want=false},
            new(){Name="no-boss-recorded",In=(true,0,0,true),Want=false},
        };
        Table("guard",guard,i=>R.GuardApplies(i.Armed,i.Boss,i.Mob,i.Current));
        Mutants("guard",guard,
            ("ignores-armed",i=>i.Boss!=0&&i.Mob==i.Boss&&i.Current),
            ("every-mob",i=>i.Armed&&i.Boss!=0&&i.Current),
            ("ignores-scene",i=>i.Armed&&i.Boss!=0&&i.Mob==i.Boss),
            ("zero-boss-matches",i=>i.Armed&&i.Mob==i.Boss&&i.Current));

        // ---- steps 3 and 4: recorded outro ----
        var recorded=new List<Row<(bool Cur,bool Death,bool Destroyed,double Age)>>
        {
            new(){Name="fresh-scene-waits",In=(true,false,false,1.0),Want=R.Release.None},
            new(){Name="native-outro-length-waits",In=(true,false,false,4.5),Want=R.Release.None},
            new(){Name="just-below-stuck",In=(true,false,false,19.99),Want=R.Release.None},
            new(){Name="stuck-at-20s",In=(true,false,false,20.0),Want=R.Release.Stuck},
            new(){Name="authoritative-death-at-once",In=(true,true,false,0.5),Want=R.Release.AuthoritativeDeath},
            new(){Name="authoritative-death-wins-over-destroyed",In=(true,true,true,0.5),Want=R.Release.AuthoritativeDeath},
            new(){Name="authoritative-death-wins-over-stuck",In=(true,true,false,25.0),Want=R.Release.AuthoritativeDeath},
            new(){Name="boss-destroyed-at-once",In=(true,false,true,0.5),Want=R.Release.BossDestroyed},
            new(){Name="destroyed-wins-over-stuck",In=(true,false,true,30.0),Want=R.Release.BossDestroyed},
            new(){Name="ended-scene-never",In=(false,true,true,30.0),Want=R.Release.None},
        };
        Table("recorded",recorded,i=>R.DecideRecorded(i.Cur,i.Death,i.Destroyed,i.Age));
        Mutants("recorded",recorded,
            ("ignores-current",i=>i.Death?R.Release.AuthoritativeDeath:i.Destroyed?R.Release.BossDestroyed:i.Age>=R.StuckSeconds?R.Release.Stuck:R.Release.None),
            ("ignores-death",i=>!i.Cur?R.Release.None:i.Destroyed?R.Release.BossDestroyed:i.Age>=R.StuckSeconds?R.Release.Stuck:R.Release.None),
            ("ignores-destroyed",i=>!i.Cur?R.Release.None:i.Death?R.Release.AuthoritativeDeath:i.Age>=R.StuckSeconds?R.Release.Stuck:R.Release.None),
            ("no-stuck-release",i=>!i.Cur?R.Release.None:i.Death?R.Release.AuthoritativeDeath:i.Destroyed?R.Release.BossDestroyed:R.Release.None),
            ("stuck-too-early-8s",i=>!i.Cur?R.Release.None:i.Death?R.Release.AuthoritativeDeath:i.Destroyed?R.Release.BossDestroyed:i.Age>=8?R.Release.Stuck:R.Release.None),
            ("stuck-strictly-after",i=>!i.Cur?R.Release.None:i.Death?R.Release.AuthoritativeDeath:i.Destroyed?R.Release.BossDestroyed:i.Age>R.StuckSeconds?R.Release.Stuck:R.Release.None),
            ("destroyed-before-death",i=>!i.Cur?R.Release.None:i.Destroyed?R.Release.BossDestroyed:i.Death?R.Release.AuthoritativeDeath:i.Age>=R.StuckSeconds?R.Release.Stuck:R.Release.None));

        // ---- one boss of an unrecorded scene ----
        var lethal=new List<Row<(bool Tracked,bool Death,bool Destroyed,int Life)>>
        {
            new(){Name="alive-healthy",In=(true,false,false,5000),Want=false},
            new(){Name="alive-two-hp",In=(true,false,false,2),Want=false},
            new(){Name="prevented-death-life-1",In=(true,false,false,1),Want=true},
            new(){Name="zero-life",In=(true,false,false,0),Want=true},
            new(){Name="destroyed",In=(true,false,true,5000),Want=true},
            new(){Name="left-tracking",In=(false,false,false,5000),Want=true},
            new(){Name="authoritative-death",In=(true,true,false,5000),Want=true},
        };
        Table("lethal",lethal,i=>R.BossLethalOrGone(i.Tracked,i.Death,i.Destroyed,i.Life));
        Mutants("lethal",lethal,
            ("life-zero-only",i=>i.Death||!i.Tracked||i.Destroyed||i.Life<=0),
            ("life-two",i=>i.Death||!i.Tracked||i.Destroyed||i.Life<=2),
            ("ignores-tracking",i=>i.Death||i.Destroyed||i.Life<=1),
            ("ignores-death",i=>!i.Tracked||i.Destroyed||i.Life<=1),
            ("ignores-destroyed",i=>i.Death||!i.Tracked||i.Life<=1));

        // ---- step 4: unrecorded plain scene (another boss) ----
        var full=(C:true,Run:true,BossLevel:true,Type:P,Destroyed:false,Age:20.0,Bosses:1,Lethal:true);
        var unrec=new List<Row<(bool C,bool Run,bool BossLevel,string Type,bool Destroyed,double Age,int Bosses,bool Lethal)>>
        {
            new(){Name="all-conditions",In=full,Want=R.Release.Stuck},
            new(){Name="older",In=full with{Age=60},Want=R.Release.Stuck},
            new(){Name="host",In=full with{C=false},Want=R.Release.None},
            new(){Name="not-in-run",In=full with{Run=false},Want=R.Release.None},
            new(){Name="not-boss-level",In=full with{BossLevel=false},Want=R.Release.None},
            new(){Name="typed-scene",In=full with{Type="dc.cine.KillKingCinem"},Want=R.Release.None},
            new(){Name="item-menu",In=full with{Type="dc.cine.TierItemFound"},Want=R.Release.None},
            new(){Name="scene-destroyed",In=full with{Destroyed=true},Want=R.Release.None},
            new(){Name="too-young",In=full with{Age=19.9},Want=R.Release.None},
            new(){Name="dialog-after-the-fight",In=full with{Bosses=0},Want=R.Release.None},
            new(){Name="boss-healthy",In=full with{Lethal=false},Want=R.Release.None},
        };
        Table("unrecorded",unrec,i=>R.DecideUnrecorded(i.C,i.Run,i.BossLevel,i.Type,i.Destroyed,i.Age,i.Bosses,i.Lethal));
        R.Release U(bool ok)=>ok?R.Release.Stuck:R.Release.None;
        Mutants("unrecorded",unrec,
            ("ignores-role",i=>U(i.Run&&i.BossLevel&&R.IsPlainScene(i.Type)&&!i.Destroyed&&i.Age>=20&&i.Bosses>0&&i.Lethal)),
            ("ignores-run",i=>U(i.C&&i.BossLevel&&R.IsPlainScene(i.Type)&&!i.Destroyed&&i.Age>=20&&i.Bosses>0&&i.Lethal)),
            ("ignores-boss-level",i=>U(i.C&&i.Run&&R.IsPlainScene(i.Type)&&!i.Destroyed&&i.Age>=20&&i.Bosses>0&&i.Lethal)),
            ("any-scene-type",i=>U(i.C&&i.Run&&i.BossLevel&&!i.Destroyed&&i.Age>=20&&i.Bosses>0&&i.Lethal)),
            ("ignores-destroyed",i=>U(i.C&&i.Run&&i.BossLevel&&R.IsPlainScene(i.Type)&&i.Age>=20&&i.Bosses>0&&i.Lethal)),
            ("no-age",i=>U(i.C&&i.Run&&i.BossLevel&&R.IsPlainScene(i.Type)&&!i.Destroyed&&i.Bosses>0&&i.Lethal)),
            ("ignores-bosses-at-start",i=>U(i.C&&i.Run&&i.BossLevel&&R.IsPlainScene(i.Type)&&!i.Destroyed&&i.Age>=20&&i.Lethal)),
            ("ignores-lethal",i=>U(i.C&&i.Run&&i.BossLevel&&R.IsPlainScene(i.Type)&&!i.Destroyed&&i.Age>=20&&i.Bosses>0)));

        // ---- fallback after the base routines ----
        Check("fallback-when-still-current",R.NeedsFallback(true,true));
        Check("fallback-when-not-marked",R.NeedsFallback(false,false));
        Check("fallback-when-both",R.NeedsFallback(true,false));
        Check("no-fallback-when-gone-and-marked",!R.NeedsFallback(false,true));

        // ---- hook accessor shape: Hook_Behemoth.add_tryToPreventDeath of GameProxy 2A1803BA (20 6A2D0000 02 28 9E00000A 2A) ----
        byte[] add={0x20,0x6A,0x2D,0x00,0x00,0x02,0x28,0x9E,0x00,0x00,0x0A,0x2A};
        Check("hook-shape-f11626",BossOutroHookShape.StartsWithFunction(add,11626));
        Check("hook-shape-other-function",!BossOutroHookShape.StartsWithFunction(add,11627));
        Check("hook-shape-boss-f4451",!BossOutroHookShape.StartsWithFunction(add,4451));
        Check("hook-shape-short-form",!BossOutroHookShape.StartsWithFunction(new byte[]{0x1F,0x6A,0x02,0x28,0,0,0,0,0x2A},11626));
        Check("hook-shape-truncated",!BossOutroHookShape.StartsWithFunction(new byte[]{0x20,0x6A,0x2D},11626));
        Check("hook-shape-null",!BossOutroHookShape.StartsWithFunction(null,11626));

        // ---- fault gate: 8 consecutive or 64 total ----
        {
            var g=new BossOutroFaultGate();
            var first=g.Fail();Check("gate-first-fault-reported",first.First&&!first.TrippedNow&&!g.Tripped);
            for(int i=2;i<=7;i++){var f=g.Fail();Check("gate-no-flag-at-"+i,!f.First&&!f.TrippedNow);}
            Check("gate-not-tripped-at-7",!g.Tripped);
            var eighth=g.Fail();Check("gate-trips-at-8-consecutive",g.Tripped&&eighth.TrippedNow&&!eighth.First);
            var ninth=g.Fail();Check("gate-trip-reported-once",!ninth.TrippedNow&&g.Tripped);
            var t=new BossOutroFaultGate();
            for(int i=1;i<=63;i++){t.Fail();t.Ok();}
            Check("gate-not-tripped-at-63-spread",!t.Tripped&&t.Faults==63);
            var last=t.Fail();Check("gate-trips-at-64-total",t.Tripped&&last.TrippedNow);
            var o=new BossOutroFaultGate();for(int i=0;i<7;i++)o.Fail();o.Ok();for(int i=0;i<7;i++)o.Fail();
            Check("gate-ok-resets-consecutive",!o.Tripped&&o.Faults==14);
        }
        // ---- log budget ----
        {
            var b=new BossOutroLogBudget(3);
            var s=new[]{b.Take(),b.Take(),b.Take(),b.Take(),b.Take()};
            Check("budget-sequence",s[0]==BossOutroLogBudget.Grant.Log&&s[1]==BossOutroLogBudget.Grant.Log&&s[2]==BossOutroLogBudget.Grant.LogLast&&
                s[3]==BossOutroLogBudget.Grant.Silent&&s[4]==BossOutroLogBudget.Grant.Silent&&b.Suppressed==2);
            var one=new BossOutroLogBudget(0);
            Check("budget-minimum-one",one.Take()==BossOutroLogBudget.Grant.LogLast&&one.Take()==BossOutroLogBudget.Grant.Silent);
        }

        Console.WriteLine("BossOutroChecks: "+count+" checks, "+(count-failed.Count(f=>!f.StartsWith("mutant-survived:",StringComparison.Ordinal)))+" passed; mutants killed "+killed+"/"+mutants);
        foreach(var f in failed)Console.WriteLine("  FAILED "+f);
        if(mutants<30)failed.Add("too-few-mutants");
        return failed.Count;
    }
}
