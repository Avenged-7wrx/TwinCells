using System;
using System.Collections.Generic;
using System.Linq;
using R=CoopBossTargetRules;

// Managed checks of CoopBossTargetRules (pure; compiled with the rules only). Run() returns the number of failed checks
// and prints each failure; Total is the number of checks that ran.
public static class CoopBossTargetChecks
{
    public static int Total;
    static int _failed;
    static readonly List<string> Failed=new();
    static void Check(string name,bool ok){Total++;if(!ok){_failed++;Failed.Add(name);Console.WriteLine("  FAIL "+name);}}

    // A living boss whose nemesis is the downed host, a survivor exists, no skill: the base case of issue 9.
    static R.View Downed()=>new R.View{IsHost=true,Allowlisted=true,MobAlive=true,NemesisIsPlayer=true,NemesisInvalid=true,NemesisGone=false,
        SkillBusy=false,HasSurvivor=true,SurvivorIsNemesis=false,HasRecord=false,AnyDowned=true};
    // A boss we handed to the client; the host has been revived and is back.
    static R.View Revived()=>new R.View{IsHost=true,Allowlisted=true,MobAlive=true,NemesisIsPlayer=true,NemesisInvalid=false,NemesisGone=false,
        HasRecord=true,NemesisIsHandedTo=true,AnyDowned=false,OriginalAlive=true,OriginalDowned=false,OriginalSameLevel=true};
    // A boss we handed to the client; the client's avatar is gone while the host is still downed.
    static R.View ClientGone()=>new R.View{IsHost=true,Allowlisted=true,MobAlive=true,NemesisIsPlayer=true,NemesisInvalid=true,NemesisGone=true,
        SkillBusy=false,HasSurvivor=false,HasRecord=true,NemesisIsHandedTo=true,AnyDowned=true,OriginalAlive=true,OriginalDowned=true,OriginalSameLevel=true};
    static R.View With(R.View v,Func<R.View,R.View> f)=>f(v);

    public static int Run()
    {
        Total=0;_failed=0;Failed.Clear();
        // ---- identity and switches ----
        Check("part-name",R.PartName=="CoopBossTargetFix");
        Check("log-prefix",R.LogPrefix=="[CoopBossTargetFix] ");
        Check("kill-switch-scheme",R.KillSwitch=="COOP_BOSS_TARGET_DISABLE");
        Check("no-pack-namespace-literal",typeof(R).GetFields(System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)
            .Where(f=>f.IsLiteral&&f.FieldType==typeof(string)).All(f=>!((string)f.GetRawConstantValue()).StartsWith("COOP_PACK_",StringComparison.Ordinal)));
        Check("harmony-id-part-prefixed",R.HarmonyId.StartsWith("CoopBossTargetFix.",StringComparison.Ordinal));
        Check("switch-1-on",R.SwitchSet("1"));
        Check("switch-0-off",!R.SwitchSet("0"));
        Check("switch-null-off",!R.SwitchSet(null));
        Check("switch-empty-off",!R.SwitchSet(""));
        Check("switch-true-off",!R.SwitchSet("true"));
        Check("switch-1space-off",!R.SwitchSet("1 "));
        // ---- allowlist: Behemoth only, exact type name ----
        Check("allow-behemoth",R.IsAllowlisted("dc.en.mob.boss.Behemoth"));
        Check("allow-only-one",R.AllowedBossTypes.Length==1);
        Check("allow-not-null",!R.IsAllowlisted(null));
        Check("allow-not-empty",!R.IsAllowlisted(""));
        Check("allow-case-exact",!R.IsAllowlisted("dc.en.mob.boss.behemoth"));
        Check("allow-not-short-name",!R.IsAllowlisted("Behemoth"));
        Check("allow-not-suffix",!R.IsAllowlisted("dc.en.mob.boss.BehemothClone"));
        Check("allow-not-prefix",!R.IsAllowlisted("x.dc.en.mob.boss.Behemoth"));
        foreach(var other in new[]{"dc.en.mob.boss.Giant","dc.en.mob.boss.Queen","dc.en.mob.boss.TimeKeeper","dc.en.mob.boss.Collector","dc.en.mob.boss.KingsHand","dc.en.mob.boss.giant.HandBase","dc.en.mob.Boss","dc.en.Mob","dc.en.mob.boss.Beholder"})
            Check("allow-not-"+other,!R.IsAllowlisted(other));
        Check("survivor-range-2304",R.SurvivorRangePx==2304.0);
        Check("max-records-8",R.MaxRecords==8);
        // ---- pins ----
        // M1 B7a (derived): checks base-pin-text, native-pin-text, pin-text-lowercase-refused and pin-text-short-refused read
        // CoopBossTargetRules.BasePin / NativePin, which M1 deletes with the file pins (class PIN; G-PATCH and G8 replace them)
        //
        //
        Check("pin-text-null-refused",!R.IsPinText(null));
        Check("pin-text-nonhex-refused",!R.IsPinText(new string('G',64)));
        // M1 B7a (derived): the eight il-pins-* checks (count, text, unique, roles, patched-4, patched-set, called-9,
        // types-known) read CoopBossTargetRules.IlPins, which M1 deletes with the IL pins (class PIN; the G-PATCH relied-on
        // rows of build/legacy-pins.tsv pin the legacy bodies part 22 relies on instead)
        //
        //
        //
        //
        //
        //
        var il=new byte[]{0x02,0x2A};var sha=R.Sha256(il);
        Check("pin-match",R.PinMatches(il,2,sha));
        Check("pin-length-mismatch",!R.PinMatches(il,3,sha));
        Check("pin-sha-mismatch",!R.PinMatches(il,2,R.Sha256(new byte[]{0x2A})));
        Check("pin-null-il",!R.PinMatches(null,0,sha));
        Check("pin-case-exact",!R.PinMatches(il,2,sha.ToLowerInvariant()));
        Check("sha-upper-hex",R.IsPinText(sha));
        // ---- decisions: the issue-9 path ----
        Check("handover-downed-nemesis",R.Decide(Downed())==R.Act.HandOver);
        Check("none-on-client",R.Decide(With(Downed(),v=>{v.IsHost=false;return v;}))==R.Act.None);
        Check("none-not-allowlisted",R.Decide(With(Downed(),v=>{v.Allowlisted=false;return v;}))==R.Act.None);
        Check("none-dead-boss",R.Decide(With(Downed(),v=>{v.MobAlive=false;return v;}))==R.Act.None);
        Check("forget-dead-boss-record",R.Decide(With(Revived(),v=>{v.MobAlive=false;return v;}))==R.Act.Forget);
        Check("none-client-host-record",R.Decide(With(Revived(),v=>{v.IsHost=false;return v;}))==R.Act.None);
        Check("defer-skill-busy",R.Decide(With(Downed(),v=>{v.SkillBusy=true;return v;}))==R.Act.Defer);
        Check("defer-skill-busy-even-without-survivor",R.Decide(With(Downed(),v=>{v.SkillBusy=true;v.HasSurvivor=false;return v;}))==R.Act.Defer);
        Check("none-no-survivor",R.Decide(With(Downed(),v=>{v.HasSurvivor=false;return v;}))==R.Act.None);
        Check("none-survivor-is-nemesis",R.Decide(With(Downed(),v=>{v.SurvivorIsNemesis=true;return v;}))==R.Act.None);
        Check("none-valid-nemesis",R.Decide(With(Downed(),v=>{v.NemesisInvalid=false;return v;}))==R.Act.None);
        Check("none-nemesis-not-player",R.Decide(With(Downed(),v=>{v.NemesisIsPlayer=false;return v;}))==R.Act.None);
        Check("none-nemesis-null",R.Decide(With(Downed(),v=>{v.NemesisIsPlayer=false;v.NemesisInvalid=false;return v;}))==R.Act.None);
        Check("handover-destroyed-nemesis-no-record",R.Decide(With(Downed(),v=>{v.NemesisGone=true;return v;}))==R.Act.HandOver);
        Check("handover-not-dependent-on-anydowned",R.Decide(With(Downed(),v=>{v.AnyDowned=false;return v;}))==R.Act.HandOver);
        // ---- decisions: give it back on revive ----
        Check("restore-revived",R.Decide(Revived())==R.Act.Restore);
        Check("none-still-downed",R.Decide(With(Revived(),v=>{v.AnyDowned=true;return v;}))==R.Act.None);
        Check("none-original-downed",R.Decide(With(Revived(),v=>{v.OriginalDowned=true;return v;}))==R.Act.None);
        Check("none-original-dead",R.Decide(With(Revived(),v=>{v.OriginalAlive=false;return v;}))==R.Act.None);
        Check("none-original-other-level",R.Decide(With(Revived(),v=>{v.OriginalSameLevel=false;return v;}))==R.Act.None);
        Check("forget-nemesis-changed-elsewhere",R.Decide(With(Revived(),v=>{v.NemesisIsHandedTo=false;return v;}))==R.Act.Forget);
        Check("forget-changed-even-while-downed",R.Decide(With(Revived(),v=>{v.NemesisIsHandedTo=false;v.AnyDowned=true;return v;}))==R.Act.Forget);
        Check("restore-not-needed-without-record",R.Decide(With(Revived(),v=>{v.HasRecord=false;return v;}))==R.Act.None);
        // ---- decisions: the survivor's avatar goes away ----
        Check("restore-client-gone",R.Decide(ClientGone())==R.Act.Restore);
        Check("restore-client-gone-even-if-skill",R.Decide(With(ClientGone(),v=>{v.SkillBusy=true;return v;}))==R.Act.Restore);
        Check("none-client-gone-original-dead",R.Decide(With(ClientGone(),v=>{v.OriginalAlive=false;return v;}))==R.Act.None);
        Check("none-client-gone-original-other-level",R.Decide(With(ClientGone(),v=>{v.OriginalSameLevel=false;return v;}))==R.Act.None);
        Check("handover-client-downed-to-survivor",R.Decide(With(ClientGone(),v=>{v.NemesisGone=false;v.HasSurvivor=true;return v;}))==R.Act.HandOver);
        Check("none-client-downed-no-survivor",R.Decide(With(ClientGone(),v=>{v.NemesisGone=false;return v;}))==R.Act.None);
        Check("handover-gone-not-handed-to",R.Decide(With(ClientGone(),v=>{v.NemesisIsHandedTo=false;v.HasSurvivor=true;return v;}))==R.Act.HandOver);
        Check("none-gone-not-handed-to-no-survivor",R.Decide(With(ClientGone(),v=>{v.NemesisIsHandedTo=false;return v;}))==R.Act.None);
        // ---- the frame tick never hands over ----
        Check("tick-handover-none",R.TickAct(R.Act.HandOver)==R.Act.None);
        Check("tick-defer-none",R.TickAct(R.Act.Defer)==R.Act.None);
        Check("tick-restore",R.TickAct(R.Act.Restore)==R.Act.Restore);
        Check("tick-forget",R.TickAct(R.Act.Forget)==R.Act.Forget);
        Check("tick-none",R.TickAct(R.Act.None)==R.Act.None);
        // ---- record bookkeeping after a hand-over ----
        Check("record-create",R.AfterHandOver(false,false)==R.RecordOp.Create);
        Check("record-create-ignores-original",R.AfterHandOver(false,true)==R.RecordOp.Create);
        Check("record-update",R.AfterHandOver(true,false)==R.RecordOp.Update);
        Check("record-drop-back-to-original",R.AfterHandOver(true,true)==R.RecordOp.Drop);
        // ---- avatar disposal ----
        Check("dispose-restore",R.DisposeAct(true,true,true,true)==R.Act.Restore);
        Check("dispose-not-ours",R.DisposeAct(false,true,true,true)==R.Act.None);
        Check("dispose-boss-dead-forget",R.DisposeAct(true,false,true,true)==R.Act.Forget);
        Check("dispose-nemesis-moved-forget",R.DisposeAct(true,true,false,true)==R.Act.Forget);
        Check("dispose-original-unusable-forget",R.DisposeAct(true,true,true,false)==R.Act.Forget);
        // ---- exhaustive: the decision is total, and every non-None act has its guard ----
        int combos=0;bool sound=true;
        for(int bits=0;bits<(1<<15);bits++)
        {
            bool B(int i)=>(bits&(1<<i))!=0;
            var v=new R.View{IsHost=B(0),Allowlisted=B(1),MobAlive=B(2),NemesisIsPlayer=B(3),NemesisInvalid=B(4),NemesisGone=B(5),SkillBusy=B(6),HasSurvivor=B(7),
                SurvivorIsNemesis=B(8),HasRecord=B(9),NemesisIsHandedTo=B(10),AnyDowned=B(11),OriginalAlive=B(12),OriginalDowned=B(13),OriginalSameLevel=B(14)};
            var a=R.Decide(v);combos++;
            if(a!=R.Act.None&&(!v.IsHost||!v.Allowlisted))sound=false;
            if(a==R.Act.HandOver&&(!v.MobAlive||!v.NemesisIsPlayer||!v.NemesisInvalid||v.SkillBusy||!v.HasSurvivor||v.SurvivorIsNemesis))sound=false;
            if(a==R.Act.Restore&&(!v.MobAlive||!v.HasRecord||!v.NemesisIsHandedTo||!v.OriginalAlive||!v.OriginalSameLevel))sound=false;
            if(a==R.Act.Restore&&!v.NemesisGone&&(v.AnyDowned||v.OriginalDowned))sound=false;
            if(a==R.Act.Forget&&!v.HasRecord)sound=false;
            if(a==R.Act.Defer&&(!v.SkillBusy||!v.NemesisInvalid))sound=false;
        }
        Check("exhaustive-32768",combos==32768);
        Check("exhaustive-guards",sound);
        // ---- fault gate ----
        var g=new CoopBossTargetFaultGate();bool trippedAt7=false;int trips=0;
        for(int i=1;i<=8;i++){if(g.Fail())trips++;if(i==7)trippedAt7=g.Tripped;}
        Check("gate-not-tripped-at-7",!trippedAt7);
        Check("gate-tripped-at-8",g.Tripped);
        Check("gate-trip-reported-once",trips==1);
        Check("gate-counts",g.Faults==8);
        var g2=new CoopBossTargetFaultGate();
        for(int i=0;i<63;i++){g2.Fail();g2.Ok();}
        Check("gate-ok-resets-consecutive",!g2.Tripped);
        Check("gate-total-64",g2.Fail()&&g2.Tripped&&g2.Faults==64);
        Check("gate-no-second-trip-report",!g2.Fail());
        Check("gate-limits",CoopBossTargetFaultGate.ConsecutiveLimit==8&&CoopBossTargetFaultGate.TotalLimit==64);
        // ---- log limiter ----
        var lim=new CoopBossTargetLogLimiter(100);
        Check("limiter-first",lim.Allow(1000,out long s0)&&s0==0);
        Check("limiter-held",!lim.Allow(1050,out _));
        Check("limiter-held-2",!lim.Allow(1099,out _));
        Check("limiter-next",lim.Allow(1100,out long s1)&&s1==2);
        Check("limiter-held-again",!lim.Allow(1150,out _));
        Check("limiter-reset-count",lim.Allow(1300,out long s2)&&s2==1);
        Check("limiter-first-at-zero",new CoopBossTargetLogLimiter(100).Allow(0,out _));
        if(_failed>0)Console.WriteLine("  failed: "+string.Join(", ",Failed));
        return _failed;
    }
}
