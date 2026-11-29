using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using R=CoopReviveCostRules;
using D=CoopReviveCostDecision;

// Managed checks of part CoopReviveCostFix's pure rules (source\CoopReviveCostRules.cs). No game needed.
// Test-Managed.ps1 sets BaseDll (the pinned base mod 378BE6B0 of the audit host copy, read only) before Run().
public static class CoopReviveCostChecks
{
    public static string BaseDll;
    static int _count;static List<string> _failed;
    static void Check(string name,bool ok){_count++;if(!ok)_failed.Add(name);}
    public static int Total=>_count;

    public static int Run()
    {
        _count=0;_failed=new List<string>();
        Decisions();Payments();Hints();Texts();Breaker();Ledger();LogGate();Model();IlPins();
        foreach(var f in _failed)Console.WriteLine("  FAILED: "+f);
        Console.WriteLine("  CoopReviveCostChecks: "+_count+" checks, "+_failed.Count+" failed");
        return _failed.Count;
    }

    static D Dec(bool run=true,int target=7,bool known=true,bool connected=true,int netId=1,string local="PrisonStart",string other="PrisonStart",bool latched=false)=>
        R.Decide(run,target,known,connected,netId,local,other,latched);

    static void Decisions()
    {
        Check("decide:unpaid-episode-runs-base",Dec()==D.Original);
        Check("decide:paid-episode-free-resend",Dec(latched:true)==D.FreeResend);
        Check("decide:other-prefix-skipped-is-not-ours",Dec(run:false)==D.NotOurs&&Dec(run:false,latched:true)==D.NotOurs&&Dec(run:false,connected:false)==D.NotOurs);
        Check("decide:no-target-runs-base",Dec(target:0)==D.Original&&Dec(target:-3)==D.Original);
        Check("decide:no-target-never-free-or-refused",Dec(target:0,latched:true)==D.Original&&Dec(target:0,connected:false)==D.Original&&Dec(target:-1,other:"SewerShort")==D.Original);
        Check("decide:unknown-target-runs-base",Dec(known:false)==D.Original&&Dec(known:false,latched:true)==D.Original&&Dec(known:false,connected:false)==D.Original);
        Check("decide:no-connection-no-request",Dec(connected:false)==D.NoRequestNoConnection);
        Check("decide:no-own-id-no-request",Dec(netId:0)==D.NoRequestNoConnection&&Dec(netId:-1)==D.NoRequestNoConnection);
        Check("decide:no-connection-wins-over-latch",Dec(connected:false,latched:true)==D.NoRequestNoConnection);
        Check("decide:other-level-no-request",Dec(other:"SewerShort")==D.NoRequestOtherLevel);
        Check("decide:other-level-wins-over-latch",Dec(other:"SewerShort",latched:true)==D.NoRequestOtherLevel);
        Check("decide:level-case-only-is-same",Dec(other:"prisonstart")==D.Original);
        Check("decide:level-whitespace-is-same",Dec(other:" PrisonStart ")==D.Original);
        Check("decide:unknown-local-level-not-certain",Dec(local:"")==D.Original&&Dec(local:null)==D.Original&&Dec(local:"  ")==D.Original);
        Check("decide:unknown-partner-level-not-certain",Dec(other:"")==D.Original&&Dec(other:null)==D.Original);
        Check("levels-differ:both-known-different",R.LevelsDiffer("A","B")&&!R.LevelsDiffer("A","a")&&!R.LevelsDiffer("A"," A")&&!R.LevelsDiffer(null,"B")&&!R.LevelsDiffer("A",""));
        Check("skips:only-the-three-own-decisions",R.SkipsOriginal(D.FreeResend)&&R.SkipsOriginal(D.NoRequestNoConnection)&&R.SkipsOriginal(D.NoRequestOtherLevel)&&!R.SkipsOriginal(D.Original)&&!R.SkipsOriginal(D.NotOurs));
        Check("skips:result-true-only-for-free-resend",R.ResultWhenSkipped(D.FreeResend)&&!R.ResultWhenSkipped(D.NoRequestNoConnection)&&!R.ResultWhenSkipped(D.NoRequestOtherLevel));
    }
    static void Payments()
    {
        Check("payment:one-charge",R.IsPayment(true,true,1,true,0));
        Check("payment:three-to-two",R.IsPayment(true,true,3,true,2));
        Check("payment:more-than-one-still-a-payment",R.IsPayment(true,true,3,true,1));
        Check("payment:no-decrease-is-not",!R.IsPayment(true,true,1,true,1)&&!R.IsPayment(true,true,1,true,2));
        Check("payment:false-result-is-not",!R.IsPayment(false,true,1,true,0));
        Check("payment:unknown-counts-are-not",!R.IsPayment(true,false,1,true,0)&&!R.IsPayment(true,true,1,false,0));
        Check("payment:zero-before-is-not",!R.IsPayment(true,true,0,true,0)&&!R.IsPayment(true,true,0,true,-1));
        Check("payment:negative-after-is-not",!R.IsPayment(true,true,1,true,-1));
        Check("refusal:no-charge",R.IsNoChargeRefusal(false,true,0)&&R.IsNoChargeRefusal(false,true,-2));
        Check("refusal:not-with-a-charge",!R.IsNoChargeRefusal(false,true,1));
        Check("refusal:not-when-true",!R.IsNoChargeRefusal(true,true,0));
        Check("refusal:not-when-unknown",!R.IsNoChargeRefusal(false,false,0));
    }
    static void Hints()
    {
        Check("hint:no-charge-unpaid",R.ChooseHint(true,0,false)==CoopReviveCostHint.NeedCharge);
        Check("hint:negative-count-unpaid",R.ChooseHint(true,-1,false)==CoopReviveCostHint.NeedCharge);
        Check("hint:no-charge-paid-episode-keeps-base-text",R.ChooseHint(true,0,true)==CoopReviveCostHint.Original);
        Check("hint:with-a-charge-base-text",R.ChooseHint(true,1,false)==CoopReviveCostHint.Original&&R.ChooseHint(true,4,true)==CoopReviveCostHint.Original);
        Check("hint:unknown-count-base-text",R.ChooseHint(false,0,false)==CoopReviveCostHint.Original);
    }
    static void Texts()
    {
        Check("lang:normalize",R.NormalizeLang(" RU ")=="ru"&&R.NormalizeLang("ru:3070")=="ru"&&R.NormalizeLang("zh-tw")=="zh-tw"&&R.NormalizeLang(null)=="en"&&R.NormalizeLang("")=="en");
        Check("lang:russian-only-ru",R.IsRussian("ru")&&R.IsRussian("RU")&&R.IsRussian("ru:1")&&!R.IsRussian("en")&&!R.IsRussian("fr")&&!R.IsRussian("rus")&&!R.IsRussian(null));
        Check("text:hint-en",R.HintText("en")=="A flask charge is needed."&&R.HintText("de")==R.HintText("en")&&R.HintText(null)==R.HintText("en"));
        Check("text:hint-ru",R.HintText("ru")=="Нужен заряд фляги."&&R.HintText("ru:1")==R.HintText("ru"));
        Check("text:paid-en",R.PaidText("en")=="Revive: 1 flask charge used."&&R.PaidText("ja")==R.PaidText("en"));
        Check("text:paid-ru",R.PaidText("ru")=="Воскрешение: потрачен 1 заряд фляги.");
        foreach(var s in new[]{R.HintText("en"),R.HintText("ru"),R.PaidText("en"),R.PaidText("ru")})
            Check("text:game-font-glyphs:"+s,s.All(c=>char.IsLetterOrDigit(c)||c==' '||c=='.'||c==':'||c==',')&&!s.Contains(' ')&&!s.Contains('—')&&!s.Contains('…'));
        Check("text:differs-from-base-label",R.HintText("en")!="Hold to revive.");
    }
    static void Breaker()
    {
        Check("breaker:not-early",!R.ShouldTrip(0,0)&&!R.ShouldTrip(R.MaxConsecutiveFaults-1,R.MaxConsecutiveFaults-1)&&!R.ShouldTrip(1,R.MaxTotalFaults-1));
        Check("breaker:consecutive",R.ShouldTrip(R.MaxConsecutiveFaults,R.MaxConsecutiveFaults));
        Check("breaker:total",R.ShouldTrip(0,R.MaxTotalFaults)&&R.ShouldTrip(1,R.MaxTotalFaults+3));
        Check("breaker:limits",R.MaxConsecutiveFaults==3&&R.MaxTotalFaults==16);
        Check("names:part-prefixed",R.PartName=="CoopReviveCostFix"&&R.LogPrefix=="[CoopReviveCostFix]"&&R.Switch=="COOP_REVIVE_COST_DISABLE"&&R.HarmonyId.StartsWith("CoopReviveCostFix.",StringComparison.Ordinal));
    }
    static void Ledger()
    {
        var l=new CoopReviveCostLedger();object ep1=new object(),ep2=new object(),ep3=new object(),epOther=new object();
        Check("ledger:empty",l.Count==0&&!l.IsLatched(5,ep1)&&l.Payments==0);
        var e=l.Pay(5,ep1,100,1,0,"PrisonStart",out var replaced);
        Check("ledger:pay",e!=null&&e.Number==1&&replaced==null&&l.Count==1&&l.Payments==1&&e.ChargesBefore==1&&e.ChargesAfter==0&&e.Level=="PrisonStart");
        Check("ledger:latched-same-episode-only",l.IsLatched(5,ep1)&&!l.IsLatched(5,ep2)&&!l.IsLatched(6,ep1)&&!l.IsLatched(5,null)&&!l.IsLatched(0,ep1));
        Check("ledger:no-second-payment-same-episode",l.Pay(5,ep1,200,1,0,"",out var r2)==null&&r2==null&&l.Payments==1&&l.Count==1);
        var a=l.Resend(5,ep1);var b=l.Resend(5,ep1);
        Check("ledger:resends-counted",a!=null&&b!=null&&ReferenceEquals(a,b)&&b.FreeResends==2);
        Check("ledger:resend-needs-the-paid-episode",l.Resend(5,ep2)==null&&l.Resend(6,ep1)==null&&l.Get(5).FreeResends==2);
        Check("ledger:sweep-keeps-live-episode",l.Sweep(t=>t==5?ep1:null).Count==0&&l.Count==1);
        var closed=l.Sweep(t=>null);
        Check("ledger:sweep-closes-gone-episode",closed.Count==1&&closed[0].Target==5&&closed[0].FreeResends==2&&l.Count==0&&!l.IsLatched(5,ep1));
        var e2=l.Pay(5,ep2,300,1,0,"",out _);
        Check("ledger:next-episode-pays-again",e2!=null&&e2.Number==2&&l.Payments==2&&l.IsLatched(5,ep2));
        var closedNew=l.Sweep(t=>ep3);
        Check("ledger:downed-again-same-batch-new-object-closes",closedNew.Count==1&&closedNew[0].Number==2&&l.Count==0);
        l.Pay(5,ep2,400,1,0,"",out _);var e4=l.Pay(5,ep3,500,1,0,"",out var rep);
        Check("ledger:pay-replaces-stale-entry",e4!=null&&rep!=null&&ReferenceEquals(rep.Episode,ep2)&&l.Count==1&&l.IsLatched(5,ep3)&&!l.IsLatched(5,ep2));
        Check("ledger:no-entry-without-target-or-episode",l.Pay(0,ep1,1,1,0,"",out _)==null&&l.Pay(-1,ep1,1,1,0,"",out _)==null&&l.Pay(9,null,1,1,0,"",out _)==null&&l.Count==1);
        l.Pay(8,epOther,600,2,1,"",out _);
        var mixed=l.Sweep(t=>t==8?epOther:null);
        Check("ledger:targets-independent",mixed.Count==1&&mixed[0].Target==5&&l.Count==1&&l.IsLatched(8,epOther));
        var throwing=l.Sweep(t=>throw new InvalidOperationException("boom"));
        Check("ledger:throwing-reader-closes",throwing.Count==1&&l.Count==0);
    }
    static void LogGate()
    {
        var g=new CoopReviveCostLogGate();long held;
        Check("loggate:first",g.Allow("k",1000,100,out held)&&held==0);
        Check("loggate:held-in-interval",!g.Allow("k",1050,100,out held)&&!g.Allow("k",1099,100,out held));
        Check("loggate:after-interval-reports-held",g.Allow("k",1100,100,out held)&&held==2);
        Check("loggate:keys-independent",g.Allow("other",1101,100,out held)&&held==0);
        g.Forget("k");
        Check("loggate:forget",g.Allow("k",1102,100,out held)&&held==0);
    }

    // A model of the base hold loop (ProcessReviveHold IL:25063-25101 + TryConsumeOneFlask IL:25264-25338 + the downed side
    // ConsumeReviveRequests IL:23765-23827 + the "up" report ConsumeRemoteDownedStates IL:23519-23564) with the part's rules
    // in between, to check the composition: charges spent and requests sent per downed episode.
    sealed class World
    {
        public bool Fixed=true;public int Charges;public object Episode=new object();public bool Downed=true;public bool Connected=true;
        public string Local="PrisonStart",PartnerLevel="PrisonStart";public int Requests,Payments,Refused;
        public readonly CoopReviveCostLedger Ledger=new();
        public void NewEpisode(){Episode=new object();Downed=true;Ledger.Sweep(_=>Episode);}
        public void PartnerUp(){Downed=false;Episode=null;Ledger.Sweep(_=>Episode);}
        // One 0.7 s hold that reaches the payment step. deliver: the request reaches the partner; accept: it passes the
        // downed side's checks. Returns whether a request was sent.
        public bool Attempt(bool deliver=true,bool accept=true)
        {
            var d=Fixed?R.Decide(true,7,Episode!=null,Connected,1,Local,PartnerLevel,Ledger.IsLatched(7,Episode)):D.Original;
            int before=Charges;bool result;
            if(R.SkipsOriginal(d))result=R.ResultWhenSkipped(d);
            else{if(Charges>0){Charges--;result=true;}else result=false;}
            if(Fixed&&d==D.Original&&R.IsPayment(result,true,before,true,Charges)){Ledger.Pay(7,Episode,0,before,Charges,Local,out _);Payments++;}
            if(Fixed&&d==D.FreeResend)Ledger.Resend(7,Episode);
            if(!result){Refused++;return false;}
            // SendPlayerReviveRequest drops it silently without a connection (IL:16758-16769).
            if(!Connected)return false;
            Requests++;
            if(deliver&&accept&&Downed)PartnerUp();
            return true;
        }
    }
    static void Model()
    {
        // (a) one charge, accepted at once.
        var w=new World{Charges=1};w.Attempt();
        Check("model:a-one-charge-one-revive",w.Charges==0&&!w.Downed&&w.Requests==1&&w.Payments==1&&w.Ledger.Count==0);
        // (b) 0 charges: impossible, nothing sent, nothing paid.
        w=new World{Charges=0};for(int i=0;i<5;i++)w.Attempt();
        Check("model:b-no-charge-no-request",w.Charges==0&&w.Downed&&w.Requests==0&&w.Payments==0&&w.Refused==5);
        // (c) the downed side rejects 3 times, then accepts: exactly one charge, four requests.
        w=new World{Charges=1};for(int i=0;i<3;i++)w.Attempt(accept:false);
        Check("model:c-rejections-cost-one-charge",w.Charges==0&&w.Downed&&w.Requests==3&&w.Payments==1&&w.Ledger.Get(7)?.FreeResends==2);
        w.Attempt();
        Check("model:c-accept-after-rejections-is-free",w.Charges==0&&!w.Downed&&w.Requests==4&&w.Payments==1&&w.Ledger.Count==0);
        // (c) baseline without the part: the same sequence costs a charge per attempt.
        var b=new World{Fixed=false,Charges=4};for(int i=0;i<3;i++)b.Attempt(accept:false);b.Attempt();
        Check("model:c-baseline-pays-every-attempt",b.Charges==0&&!b.Downed&&b.Requests==4);
        // lost packets: two lost requests, then delivered: one charge.
        w=new World{Charges=2};w.Attempt(deliver:false);w.Attempt(deliver:false);w.Attempt();
        Check("model:lost-requests-cost-one-charge",w.Charges==1&&!w.Downed&&w.Requests==3&&w.Payments==1);
        // (d) a second downing is a new episode and charges again.
        w=new World{Charges=2};w.Attempt();w.NewEpisode();w.Attempt();
        Check("model:d-second-downing-charges-again",w.Charges==0&&!w.Downed&&w.Payments==2&&w.Requests==2);
        // a paid episode with 0 charges left is still revivable (free resend), once.
        w=new World{Charges=1};w.Attempt(accept:false);bool sent=w.Attempt();
        Check("model:paid-episode-revivable-at-zero",sent&&w.Charges==0&&!w.Downed&&w.Payments==1);
        // ...but the next episode with 0 charges is impossible.
        w.NewEpisode();w.Attempt();
        Check("model:next-episode-at-zero-impossible",w.Downed&&w.Payments==1&&w.Charges==0);
        // no connection: no charge, no request; after reconnecting: one charge.
        w=new World{Charges=1,Connected=false};for(int i=0;i<3;i++)w.Attempt();
        Check("model:no-connection-free-of-charge",w.Charges==1&&w.Requests==0&&w.Payments==0&&w.Downed);
        w.Connected=true;w.Attempt();
        Check("model:after-reconnect-one-charge",w.Charges==0&&!w.Downed&&w.Payments==1);
        // partner record on another level: no charge, no request.
        w=new World{Charges=1,PartnerLevel="SewerShort"};w.Attempt();w.Attempt();
        Check("model:other-level-free-of-charge",w.Charges==1&&w.Requests==0&&w.Downed);
        // paid, then the episode ends without our revive (reset / partner up through another path): latch gone, the
        // charge is not refunded (documented residual), and the next episode pays again.
        w=new World{Charges=2};w.Attempt(accept:false);w.PartnerUp();w.NewEpisode();w.Attempt();
        Check("model:episode-ended-elsewhere-next-pays",w.Charges==0&&w.Payments==2&&!w.Downed);
        // downed again inside one batch (up + downed): the new object is a new episode.
        w=new World{Charges=2};w.Attempt(accept:false);var old=w.Episode;w.Episode=new object();w.Ledger.Sweep(_=>w.Episode);w.Attempt();
        Check("model:same-batch-redown-is-new-episode",!ReferenceEquals(old,w.Episode)&&w.Payments==2&&w.Charges==0);
    }
    static void IlPins()
    {
        // M1 B7b (derived): the 18 checks that read CoopReviveCostRules.IlPins (pins:count, pins:patched-first, pins:unique,
        // pins:base-dll-is-378BE6B0 and the 14 pins:body:* recomputed from the release DLL -BaseDll) are comment lines: M1 deletes
        // the table with its run-time IL check (class PIN; GetILAsByteArray and the 64-hex and DeadCellsMultiplayerMod literals
        // are forbidden by G6). The 11 relied-on bodies are relied-on rows of build/legacy-pins.tsv (G-PATCH pins them at build
        // time), the 3 patched bodies are TwinCells.dll's own legacy code (G-IL pins them against the release). BaseDll stays
        // (Test-Managed.ps1 still sets it) and is read by no check now. Every other check is unchanged (102 -> 84).
        //
        //
        //
        //
        //
        //
        //
        //
        //
        //
        //
        //
        //
    }
}
