using System;
using System.Collections.Generic;
using System.Linq;
using R=OptHostRules;

// Managed checks of OptHostRules (Test-Managed.ps1 -Only OptHost). Each fast-path decision is compared, over every
// combination of its inputs, with a literal transcription of the release IL / HashLink bytecode it replaces:
// IsMobHostileToPlayers IL 119882, IsSyncMob IL 142564, TryActivateHostMobForRemotePlayer IL 144297,
// IsAcquirablePlayerCombatTargetForMob IL 120474 (+ IsPreservable* 120358/120384, IsHardInvalid 120635),
// IsEntityOnCurrentCombatIdentity IL 120327 with CoopSyncFixes MatchTrackedNativeLevel (Branches.cs:48-53),
// HL f@664 pr.Game.hasCinematic and f@2050 en.Hero.canBeHitBy. IL byte vectors are the generated proxy's real bodies.
public static class OptHostChecks
{
    static int _fail,_count;
    static void Check(bool ok,string what){_count++;if(!ok){_fail++;Console.WriteLine("OptHostChecks FAIL: "+what);}}

    public static int Run()
    {
        _fail=0;_count=0;
        Sampling();Lifecycle();Offsets();Hostile();SlotConfirmation();SyncMob();Activation();Acquirable();Identity();
        GameCinematic();HeroHit();Outcomes();Patches();HookEntry();IlShapes();CallSiteDecoding();Pins();Counters();
        Console.WriteLine("OptHostChecks: "+_count+" checks, "+_fail+" failed");
        return _fail;
    }

    // ---------------------------------------------------------------- sampling
    static void Sampling()
    {
        Check(R.WarmShadows==4096&&R.ShadowPeriod==256,"first 4096, then every 256th");
        Check(R.ShouldShadow(1,false),"call 1 is compared");
        Check(R.ShouldShadow(4096,false),"call 4096 is compared");
        Check(!R.ShouldShadow(4097,false),"call 4097 is not compared");
        Check(!R.ShouldShadow(4351,false)&&R.ShouldShadow(4352,false)&&!R.ShouldShadow(4353,false),"call 4352 = 17 x 256 is compared, its neighbours not");
        Check(R.ShouldShadow(256*1000,false)&&!R.ShouldShadow(256*1000+1,false),"later periods");
        Check(!R.ShouldShadow(0,false)&&!R.ShouldShadow(-256,false)&&!R.ShouldShadow(0,true),"0 and negative never");
        Check(R.ShouldShadow(4097,true)&&R.ShouldShadow(1234567,true),"all mode compares every call");
        long n=0;for(long i=1;i<=4096+256*10;i++)if(R.ShouldShadow(i,false))n++;
        Check(n==4096+10,"count of compared calls in the first 4096+2560");
        Check(R.ShadowAllMode("all")&&!R.ShadowAllMode("ALL")&&!R.ShadowAllMode("1")&&!R.ShadowAllMode(null),"COOP_OPT_SHADOW=all only");
        Check(R.SwitchSet("1")&&!R.SwitchSet("0")&&!R.SwitchSet("true")&&!R.SwitchSet(null)&&!R.SwitchSet(""),"switch value 1 only");
        Check(R.ItemSwitch("A1")=="COOP_OPT_HOST_A1_DISABLE"&&R.ItemSwitch("T3")=="COOP_OPT_HOST_T3_DISABLE","item switch names");
    }
    static void Lifecycle()
    {
        Check(R.ArmAttemptDue(1)&&!R.ArmAttemptDue(2)&&!R.ArmAttemptDue(511)&&R.ArmAttemptDue(512)&&R.ArmAttemptDue(1024)&&!R.ArmAttemptDue(513),"arm on the first call, then every 512th");
        Check(!R.ArmAttemptDue(0)&&!R.ArmAttemptDue(-512),"no arm attempt before a call");
        Check(R.StateName(R.StateOn)=="on"&&R.StateName(R.StateOff)=="off"&&R.StateName(R.StateWaiting)=="waiting","state names");
        Check(R.StateWaiting!=R.StateOn&&R.StateOn!=R.StateOff&&R.StateWaiting!=R.StateOff,"states distinct");
        Check(R.Due(5,5)&&R.Due(10,5)&&!R.Due(4,5)&&!R.Due(0,5)&&R.Due(2,2)&&!R.Due(3,2),"timer periods");
        Check(R.StatsPeriodSeconds==5&&R.VerifyPeriodSeconds==2&&R.QuietHintSeconds==180,"stats every 5 s, checks every 2 s, hint at 3 min");
    }

    // ---------------------------------------------------------------- A1
    static void Offsets()
    {
        Check(R.OffsetUsable(true,8,true,8)&&R.OffsetUsable(true,200,true,8)&&R.OffsetUsable(true,R.MaxFieldOffset-8,true,8),"plausible object offsets");
        Check(!R.OffsetUsable(false,200,true,8),"cache not filled");
        Check(!R.OffsetUsable(true,200,false,8),"not an object pointer field");
        Check(!R.OffsetUsable(true,0,true,8),"offset 0 = the framework's by-name path");
        Check(!R.OffsetUsable(true,4,true,8)&&!R.OffsetUsable(true,-8,true,8),"inside the type pointer / negative");
        Check(!R.OffsetUsable(true,204,true,8)&&R.OffsetUsable(true,204,true,4),"pointer alignment");
        Check(!R.OffsetUsable(true,R.MaxFieldOffset,true,8)&&!R.OffsetUsable(true,1L<<40,true,8),"implausibly large");
        Check(!R.OffsetUsable(true,8,true,0),"unknown pointer size");
    }
    // Simulated HL objects: identity = pointer (one proxy per object).
    sealed class Obj{public Obj Level,Team,TeamMob;public readonly long Ptr;static long _next=0x1000;public Obj(){Ptr=(_next+=0x40);}}
    static long P(Obj o)=>o==null?0:o.Ptr;
    // IsMobHostileToPlayers, IL 119882 (proxy reads, reference compare at IL_0025)
    static bool RefHostile(Obj m)
    {
        if(m==null)return false;
        try{var level=m.Level;var team=m.Team;if(level==null||team==null)return false;return ReferenceEquals(team,level.TeamMob);}
        catch{return false;}
    }
    static bool FastHostile(Obj m)
    {
        long lp=P(m.Level),tp=P(m.Team);
        return R.NeedsTeamMob(lp,tp)&&R.Hostile(lp,tp,P(m.Level.TeamMob));
    }
    static IEnumerable<Obj> Mobs()
    {
        var t1=new Obj();var t2=new Obj();
        foreach(var levelTeam in new[]{null,t1,t2})
            foreach(bool hasLevel in new[]{false,true})
                foreach(var team in new[]{null,t1,t2})
                {
                    var level=hasLevel?new Obj{TeamMob=levelTeam}:null;
                    yield return new Obj{Level=level,Team=team};
                }
    }
    static void Hostile()
    {
        int n=0;
        foreach(var m in Mobs()){n++;Check(FastHostile(m)==RefHostile(m),"hostile level="+P(m.Level)+" team="+P(m.Team)+" teamMob="+P(m.Level?.TeamMob));}
        Check(n==18,"hostile domain size");
        Check(!R.Hostile(0,0,0),"null level and null team (0 == 0 must not count)");
        Check(!R.Hostile(0x10,0,0),"null team equals null teamMob: not hostile");
        Check(!R.Hostile(0,0x20,0x20),"null level");
        Check(R.Hostile(0x10,0x20,0x20)&&!R.Hostile(0x10,0x20,0x30),"pointer compare");
        Check(R.NeedsTeamMob(1,1)&&!R.NeedsTeamMob(0,1)&&!R.NeedsTeamMob(1,0)&&!R.NeedsTeamMob(0,0),"teamMob slot read only with both pointers");
    }
    // A slot is confirmed only by a real pointer that equals the getter's (OptHost.CheckSlots, all three slots).
    static void SlotConfirmation()
    {
        Check(!R.SlotConfirms(0,0),"a null slot next to a null getter confirms nothing");
        Check(R.SlotConfirms(0x1040,0x1040),"equal non-null pointers confirm");
        Check(!R.SlotConfirms(0x1040,0x1080)&&!R.SlotConfirms(0x1040,0)&&!R.SlotConfirms(0,0x1040),"different pointers never confirm");
        // over the simulated object graphs: confirmation implies the getter object exists and has that pointer
        foreach(var m in Mobs())
        {
            long lp=P(m.Level),tp=P(m.Team);
            Check(R.SlotConfirms(lp,P(m.Level))==(m.Level!=null),"_level slot confirmation level="+lp);
            Check(R.SlotConfirms(tp,P(m.Team))==(m.Team!=null),"_team slot confirmation team="+tp);
            if(R.NeedsTeamMob(lp,tp))Check(R.SlotConfirms(P(m.Level.TeamMob),P(m.Level.TeamMob))==(m.Level.TeamMob!=null),"teamMob slot confirmation");
        }
    }
    // IsSyncMob, IL 142564: EnableMobsSync first (outside try), null check, then inside try: destroyed || _level==null -> false;
    // IsMobHostileToPlayers -> true; else IsSyncMobByType.
    static bool RefSyncMob(bool enable,Obj m,bool destroyed,bool byType,bool throwInTry)
    {
        if(!enable)return false;
        if(m==null)return false;
        try
        {
            if(throwInTry)throw new InvalidOperationException();
            if(destroyed||m.Level==null)return false;
            if(RefHostile(m))return true;
            return byType;
        }
        catch{return false;}
    }
    static bool FastSyncMob(bool enable,Obj m,bool destroyed,bool byType,bool throwInTry)
    {
        if(!enable)return false;
        if(m==null)return false;   // OptHost runs the original for a null mob; same value
        try
        {
            if(throwInTry)throw new InvalidOperationException();
            long lp=destroyed?0:P(m.Level);
            bool hostile=false;
            if(!destroyed&&lp!=0){long tp=P(m.Team);hostile=R.NeedsTeamMob(lp,tp)&&R.Hostile(lp,tp,P(m.Level.TeamMob));}
            var verdict=R.SyncMob(destroyed,lp,hostile);
            return verdict==R.SyncVerdict.ByType?byType:R.SyncValue(verdict);       // as OptHost.FastSyncMob
        }
        catch{return false;}
    }
    static void SyncMob()
    {
        int n=0;
        foreach(bool enable in new[]{false,true})foreach(bool destroyed in new[]{false,true})foreach(bool byType in new[]{false,true})foreach(bool thr in new[]{false,true})
        {
            Check(FastSyncMob(enable,null,destroyed,byType,thr)==RefSyncMob(enable,null,destroyed,byType,thr),"sync null mob");
            foreach(var m in Mobs()){n++;Check(FastSyncMob(enable,m,destroyed,byType,thr)==RefSyncMob(enable,m,destroyed,byType,thr),"sync enable="+enable+" destroyed="+destroyed+" byType="+byType+" level="+P(m.Level)+" team="+P(m.Team));}
        }
        Check(n==16*18,"sync domain size");
        Check(R.SyncMob(true,0x10,true)==R.SyncVerdict.False&&R.SyncMob(false,0,true)==R.SyncVerdict.False,"destroyed or no level: false even if hostile");
        Check(R.SyncMob(false,0x10,true)==R.SyncVerdict.True&&R.SyncMob(false,0x10,false)==R.SyncVerdict.ByType,"hostile true, else by type");
        Check(R.SyncValue(R.SyncVerdict.True)&&!R.SyncValue(R.SyncVerdict.False),"verdict values");
        Check(!R.SyncValue(R.SyncVerdict.ByType),"ByType has no decided value of its own (never true)");
    }

    // ---------------------------------------------------------------- A3
    // TryActivateHostMobForRemotePlayer, IL 144297. Returns the result and whether it reached the activation branch
    // (PromoteMobToSyncVisibleState / QueueHostMobDirty / TryAssignHostAttackTarget).
    static (bool Result,bool Effects,bool NearTested) RefActivate(bool mobNull,bool sync,bool hostile,bool destroyed,int life,bool outOfGame,bool onScreen,bool throwInTry,bool near)
    {
        if(mobNull||!sync||!hostile)return (false,false,false);
        bool visible;
        try
        {
            if(throwInTry)throw new InvalidOperationException();
            if(destroyed||life<=0)return (false,false,false);
            visible=!(outOfGame||!onScreen);
        }
        catch{return (false,false,false);}
        if(!near)return (false,false,true);
        return (visible,true,true);
    }
    static void Activation()
    {
        int skipped=0,all=0;
        foreach(bool mobNull in new[]{false,true})foreach(bool sync in new[]{false,true})foreach(bool hostile in new[]{false,true})
        foreach(bool destroyed in new[]{false,true})foreach(int life in new[]{-1,0,1})foreach(bool oog in new[]{false,true})
        foreach(bool onScreen in new[]{false,true})foreach(bool thr in new[]{false,true})foreach(bool near in new[]{false,true})
        {
            all++;
            var r=RefActivate(mobNull,sync,hostile,destroyed,life,oog,onScreen,thr,near);
            // OptHost runs the original for a null mob; it skips exactly when the near test (evaluated first) is false.
            if(!mobNull&&R.SkipActivation(near))
            {
                skipped++;
                Check(!r.Result&&!r.Effects,"skipped activation must be false without effects");
                // what the shadow sees when the original runs this call
                int seen=r.NearTested?R.NearSeen(near):R.NearUnseen;
                Check(R.ActivationShadowAgrees(r.Result,seen),"shadow agrees on a correct skip");
            }
            if(r.Effects)Check(near,"effects only after a true near test");
        }
        Check(all==2*2*2*2*3*2*2*2*2&&skipped==all/4,"activation domain");
        Check(!R.SkipActivation(true)&&R.SkipActivation(false),"skip only when not near");
        Check(R.NearSeen(true)==R.NearTrue&&R.NearSeen(false)==R.NearFalse&&R.NearUnseen!=R.NearFalse&&R.NearUnseen!=R.NearTrue,"near observations");
        Check(!R.ActivationShadowAgrees(true,R.NearFalse)&&!R.ActivationShadowAgrees(false,R.NearTrue)&&!R.ActivationShadowAgrees(true,R.NearUnseen),"shadow disagrees on true or a near mob");
        Check(R.ActivationShadowAgrees(false,R.NearUnseen)&&R.ActivationShadowAgrees(false,R.NearFalse),"shadow agrees on false");
        Check(R.ActivationUnverifiable(4096,0)&&!R.ActivationUnverifiable(4095,0)&&!R.ActivationUnverifiable(100000,1),"unverifiable after 4096 unobserved shadows");
    }

    // ---------------------------------------------------------------- T2
    // IsAcquirablePlayerCombatTargetForMob IL 120474 with its callees, the candidate's predicates as inputs. The hard-invalid
    // predicate is a pure function of the candidate (same value at both calls); secondHard is what IL_0016 returns.
    struct Cand{public bool MobNull,CandNull,Corpse,Known,Hard,Opponent,OpponentThrows,Shell,Detected,HitBy,HitThrows,RequireDetect,InDetect,InDetectThrows,Proximity;}
    static bool RefAcquirable(Cand c,Func<bool> secondHard)
    {
        // IsPreservablePlayerCombatTargetForMob (IL 120384)
        bool preservable;
        if(c.MobNull||c.CandNull)preservable=false;
        else
        {
            // IsPreservablePlayerCombatTargetEntity (IL 120358): corpse -> false; !known -> false; IsHardInvalid -> false
            bool entity=!c.Corpse&&c.Known&&!c.Hard;
            if(!entity)preservable=false;
            else{try{if(c.OpponentThrows)throw new InvalidOperationException();preservable=c.Opponent;}catch{preservable=false;}}
        }
        if(!preservable)return false;                                            // IL_0007
        bool shell=c.Shell;                                                      // IL_000C
        if(shell){if(secondHard())return false;}                                 // IL_0016, IL_001B
        else
        {
            try
            {
                if(!c.Detected)return false;                                     // IL_002D
                if(c.HitThrows)throw new InvalidOperationException();
                if(!c.HitBy)return false;                                        // IL_0046
            }
            catch{return false;}
        }
        if(!c.RequireDetect)return true;                                         // IL_0064
        try{if(c.InDetectThrows)throw new InvalidOperationException();if(c.InDetect)return true;}catch{return false;}
        if(shell&&c.Proximity)return true;                                       // IL_007E
        return false;
    }
    static void Acquirable()
    {
        int n=0,reached=0;
        for(int bits=0;bits<(1<<15);bits++)
        {
            bool B(int i)=>(bits>>i&1)!=0;
            var c=new Cand{MobNull=B(0),CandNull=B(1),Corpse=B(2),Known=B(3),Hard=B(4),Opponent=B(5),OpponentThrows=B(6),Shell=B(7),
                Detected=B(8),HitBy=B(9),HitThrows=B(10),RequireDetect=B(11),InDetect=B(12),InDetectThrows=B(13),Proximity=B(14)};
            bool atIl16=false;
            bool original=RefAcquirable(c,()=>{atIl16=true;return c.Hard;});
            bool t2=RefAcquirable(c,()=>false);                                  // ShellRecheck when it skips
            n++;if(atIl16){reached++;Check(R.ShellRecheckAgrees(c.Hard),"IL_0016 is reached only after the same predicate returned false");}
            Check(original==t2,"T2 changes IsAcquirable for input "+bits);
        }
        Check(n==1<<15&&reached>0,"T2 domain");
        Check(R.ShellRecheckAgrees(false)&&!R.ShellRecheckAgrees(true),"a true re-check is a mismatch");
    }

    // ---------------------------------------------------------------- T1
    // IsEntityOnCurrentCombatIdentity (IL 120327) with the owner prefix on DoesLevelMatchCurrentIdentityLocked.
    // Returns (decided by the owner prefix, result). When the owner falls through, the release body decides (not modelled).
    static (bool Owner,bool Result) RefIdentity(long level,long current,bool ready)
    {
        // MatchTrackedNativeLevel: current = currentLevel; level==null || current==null || !ready -> run original
        if(level==0||current==0||!ready)return (false,false);
        return (true,level==current);
    }
    static void Identity()
    {
        long[] ptrs={0,0x100,0x200};
        foreach(long l in ptrs)foreach(long c in ptrs)foreach(bool ready in new[]{false,true})
        {
            var o=RefIdentity(l,c,ready);
            bool decided=R.IdentityDecided(l!=0,c!=0,ready);
            Check(decided==o.Owner,"T1 decides exactly the owner's region l="+l+" c="+c+" ready="+ready);
            if(decided)Check(R.IdentityMatch(l,c)==o.Result,"T1 result equals the owner's l="+l+" c="+c);
        }
        Check(R.IdentityMatch(5,5)&&!R.IdentityMatch(5,6),"pointer equality");
    }

    // ---------------------------------------------------------------- T3 stand-ins
    // HL f@664 pr.Game.hasCinematic, op by op.
    static bool RefHasCinematic(bool cinePresent,bool cineDestroyed,bool modalPresent)
    {
        int pc=0;bool r2=false;
        while(true)
            switch(pc)
            {
                case 0:pc=1;break;                                   // GetThis r1 curCine
                case 1:pc=cinePresent?2:6;break;                     // JNull r1 ->6
                case 2:pc=3;break;                                   // GetThis r1 curCine
                case 3:pc=4;break;                                   // NullCheck r1
                case 4:r2=cineDestroyed;pc=5;break;                  // Field r2 r1 destroyed
                case 5:pc=r2?6:14;break;                             // JFalse r2 ->14
                case 6:pc=7;break;                                   // GetGlobal r4 ui.$ModalPopUp
                case 7:pc=8;break;                                   // Field r3 r4 ME
                case 8:pc=9;break;                                   // Null r5
                case 9:pc=modalPresent?12:10;break;                  // JNotEq r3 r5 ->12
                case 10:r2=false;pc=11;break;
                case 11:pc=13;break;
                case 12:r2=true;pc=13;break;
                case 13:return r2;
                case 14:return true;
                default:throw new InvalidOperationException();
            }
    }
    // HL f@2050 en.Hero.canBeHitBy, op by op (hasCinematic = the hooked call's result).
    static bool RefHeroCanBeHitBy(bool canBeHit,bool hasCinematic,bool paused)
    {
        int pc=0;bool r2=false;
        while(true)
            switch(pc)
            {
                case 0:r2=canBeHit;pc=1;break;                       // Call2 f@921 (= CallThis canBeHit)
                case 1:pc=r2?2:15;break;                             // JFalse r2 ->15
                case 2:case 3:case 4:case 5:pc++;break;              // _level, NullCheck, game, NullCheck
                case 6:r2=hasCinematic;pc=7;break;                   // Call1 f@664
                case 7:pc=r2?15:8;break;                             // JTrue r2 ->15
                case 8:case 9:case 10:case 11:pc++;break;            // _level, NullCheck, game, NullCheck
                case 12:r2=paused;pc=13;break;                       // Field paused
                case 13:r2=!r2;pc=14;break;                          // Not
                case 14:return r2;
                case 15:return false;
                default:throw new InvalidOperationException();
            }
    }
    static void GameCinematic()
    {
        foreach(bool p in new[]{false,true})foreach(bool d in new[]{false,true})foreach(bool m in new[]{false,true})
            Check(R.GameHasCinematic(p,p&&d,m)==RefHasCinematic(p,d,m),"f@664 cine="+p+" destroyed="+d+" modal="+m);
        // OptHost's early exit for a live cine returns R.GameHasCinematic(true,false,false)
        Check(R.GameHasCinematic(true,false,false),"live cine is a cinematic without reading ModalPopUp");
    }
    static void HeroHit()
    {
        foreach(bool h in new[]{false,true})foreach(bool c in new[]{false,true})foreach(bool p in new[]{false,true})
            Check(R.HeroCanBeHit(h,c,p)==RefHeroCanBeHitBy(h,c,p),"f@2050 canBeHit="+h+" cine="+c+" paused="+p);
        // the early exits OptHost takes
        Check(!R.HeroCanBeHit(false,false,false)&&!R.HeroCanBeHit(true,true,false),"early false exits");
        Check(R.ReceiverEligible(true,true)&&!R.ReceiverEligible(true,false)&&!R.ReceiverEligible(false,true),"receiver: exact hero type and the local hero");
        Check(R.HandlerChainIntact(1,true,true,0),"one registered handler, own entry, no direct route");
        Check(!R.HandlerChainIntact(2,true,true,0)&&!R.HandlerChainIntact(0,false,true,0),"handler count");
        Check(!R.HandlerChainIntact(1,false,true,0),"another handler object");
        Check(!R.HandlerChainIntact(1,true,false,0),"a processor replaced the entry delegate");
        Check(!R.HandlerChainIntact(1,true,true,0x7FF0),"routed around the handlers");
        Check(R.AdaptName(2050)=="hook_adapt_2050"&&R.AdaptName(664)=="hook_adapt_664","framework adapt method names");
    }
    static void Outcomes()
    {
        Check(R.OutcomesAgree(false,true,false,true)&&R.OutcomesAgree(false,false,false,false),"same value");
        Check(!R.OutcomesAgree(false,true,false,false)&&!R.OutcomesAgree(false,false,false,true),"different value");
        Check(R.OutcomesAgree(true,false,true,false)&&R.OutcomesAgree(true,true,true,false),"both threw");
        Check(!R.OutcomesAgree(true,false,false,false)&&!R.OutcomesAgree(false,false,true,false),"only one threw");
    }

    // ---------------------------------------------------------------- patches
    static void Patches()
    {
        const string own="CoopOpt.Host.20261111";
        Check(R.OnlyOwner(new string[0],own)&&R.OnlyOwner(null,own)&&R.OnlyOwner(new[]{own,own},own),"no patch or only ours");
        Check(!R.OnlyOwner(new[]{own,"x"},own)&&!R.OnlyOwner(new[]{"x"},own)&&!R.OnlyOwner(new[]{"x",own},own),"any foreign owner");
        Check(R.OwnerPrefixExact(1,"local.deadcells.syncfixes.1","MatchTrackedNativeLevel","CoopSyncFixes",0),"the pinned owner prefix");
        Check(!R.OwnerPrefixExact(2,"local.deadcells.syncfixes.1","MatchTrackedNativeLevel","CoopSyncFixes",0),"a second prefix");
        Check(!R.OwnerPrefixExact(1,"local.deadcells.syncfixes.2","MatchTrackedNativeLevel","CoopSyncFixes",0),"another owner id");
        Check(!R.OwnerPrefixExact(1,"local.deadcells.syncfixes.1","Other","CoopSyncFixes",0),"another method");
        Check(!R.OwnerPrefixExact(1,"local.deadcells.syncfixes.1","MatchTrackedNativeLevel","Other",0),"another type");
        Check(!R.OwnerPrefixExact(1,"local.deadcells.syncfixes.1","MatchTrackedNativeLevel","CoopSyncFixes",1),"any other patch on the target");
        Check(!R.OwnerPrefixExact(0,"local.deadcells.syncfixes.1","MatchTrackedNativeLevel","CoopSyncFixes",0),"no prefix");
        Check(!R.OwnerPrefixExact(1,"local.deadcells.syncfixes.1","SaltBranchIdentity","CoopSyncFixes",0),"the owner's other patch is not its prefix");
        Check(R.OwnerPostfixExact(1,"local.deadcells.syncfixes.1","SaltBranchIdentity","CoopSyncFixes",0),"the pinned owner postfix");
        Check(!R.OwnerPostfixExact(2,"local.deadcells.syncfixes.1","SaltBranchIdentity","CoopSyncFixes",0)&&!R.OwnerPostfixExact(0,"local.deadcells.syncfixes.1","SaltBranchIdentity","CoopSyncFixes",0),"postfix count");
        Check(!R.OwnerPostfixExact(1,"other","SaltBranchIdentity","CoopSyncFixes",0),"postfix of another owner");
        Check(!R.OwnerPostfixExact(1,"local.deadcells.syncfixes.1","MatchTrackedNativeLevel","CoopSyncFixes",0),"another owner method as postfix");
        Check(!R.OwnerPostfixExact(1,"local.deadcells.syncfixes.1","SaltBranchIdentity","Other",0),"postfix in another type");
        Check(!R.OwnerPostfixExact(1,"local.deadcells.syncfixes.1","SaltBranchIdentity","CoopSyncFixes",1),"any other patch next to the owner postfix");
        Check(R.SingleIndex(new[]{false,true,false})==1&&R.SingleIndex(new[]{true})==0&&R.SingleIndex(new[]{false,false,true})==2,"single match");
        Check(R.SingleIndex(new[]{true,true})==-1&&R.SingleIndex(new[]{false,false})==-1&&R.SingleIndex(new bool[0])==-1,"zero or several matches");
    }
    // Patches on HashlinkHookManager.HookEntry that T3 accepts: CoopLoadFix ChainCache's prefix and CoopNetMeter's pair, nothing else.
    static void HookEntry()
    {
        const string lf="CoopLoadFix.ChainCache.20261110",nm="CoopNetMeter.QA";
        Check(R.HookEntryPatchAllowed(true,false,lf,"ChainCache","BeforeHookEntry"),"chain cache prefix");
        Check(R.HookEntryPatchAllowed(true,false,nm,"CoopNetMeter","BeforeHookEntry")&&R.HookEntryPatchAllowed(false,true,nm,"CoopNetMeter","AfterHookEntry"),"net meter prefix and postfix");
        Check(!R.HookEntryPatchAllowed(false,true,lf,"ChainCache","BeforeHookEntry")&&!R.HookEntryPatchAllowed(false,false,lf,"ChainCache","BeforeHookEntry"),"chain cache method only as a prefix");
        Check(!R.HookEntryPatchAllowed(false,true,nm,"CoopNetMeter","BeforeHookEntry")&&!R.HookEntryPatchAllowed(true,false,nm,"CoopNetMeter","AfterHookEntry"),"meter methods only in their own role");
        Check(!R.HookEntryPatchAllowed(false,false,nm,"CoopNetMeter","AfterHookEntry"),"a transpiler or finalizer is never allowed");
        Check(!R.HookEntryPatchAllowed(true,false,"someone.else","ChainCache","BeforeHookEntry")&&!R.HookEntryPatchAllowed(true,false,nm,"ChainCache","BeforeHookEntry")&&!R.HookEntryPatchAllowed(true,false,lf,"CoopNetMeter","BeforeHookEntry"),"owner and type must match");
        Check(!R.HookEntryPatchAllowed(true,false,lf,"ChainCache","Other")&&!R.HookEntryPatchAllowed(false,true,nm,"CoopNetMeter","Other")&&!R.HookEntryPatchAllowed(true,false,lf,"Other","BeforeHookEntry"),"method and type must match");
        Check(!R.HookEntryPatchAllowed(true,false,null,null,null),"unknown patch");
        Check(R.MaxGuarded>=1024,"guard closure bound");
    }
    // IL decoding for the guard closures, on real release bodies (DeadCellsMultiplayerMod 0.5.1) and synthetic edge cases.
    static void CallSiteDecoding()
    {
        string Sites(string hex)
        {
            var s=R.CallSites(Convert.FromHexString(hex));
            return s==null?"null":string.Join(" ",s.Select(x=>x.Offset.ToString("X2")+":"+x.Token.ToString("X8")));
        }
        // IsHardInvalidPlayerTargetEntity (IL 120635): IsCorpseLike, IsKnownPlayer, IsEntityDownedForCombat, IsEntityOnCurrentCombatIdentity, destroyed, life, _targetable
        Check(Sites("020A062D02162A0628650900062C02172A0628660900062D02162A0628B70200062C02172A06285A0900062D02172A00066F9D01000A2D14066F9E01000A16310B066F4402000A16FE012B01170BDE0526170BDE00072A")==
            "08:06000965 12:06000966 1C:060002B7 26:0600095A 31:0A00019D 39:0A00019E 42:0A000244","IsHardInvalidPlayerTargetEntity call sites");
        // IsSyncMobByType (IL 142600): GetType, ldftn of the factory lambda, its delegate ctor, GetOrAdd
        Check(Sites("7E32060004026F9A01000A7E470C0004252D17267E460C0004FE06D80F000673CD0A000A2580470C00046FCE0A000A2A")==
            "06:0A00019A 19:06000FD8 1F:0A000ACD 2A:0A000ACE","IsSyncMobByType call sites (ldftn included)");
        // IsMobHostileToPlayers (IL 119882)
        Check(Sites("022D02162A00026F9F01000A0A026F7F09000A0B062C03072D04160CDE1107066F8009000AFE010CDE0526160CDE00082A")==
            "07:0A00019F 0E:0A00097F 20:0A000980","IsMobHostileToPlayers call sites");
        // ComputeLevelIdentityToken (IL 133006): ldc.r8 (8-byte operand), initobj and constrained-free two-byte opcodes
        Check(Sites("022D02162A20C59D1C810A1200026F2E02000A252D0426142B11282F02000A252D0426142B056F3E00000A28250A0006DE0326DE0000026F2E02000A252D0D261205FE154000001B11052B0A28560A000A73BA00000A13041204288200000A2D0B2300000000000000002B08120428E800000A6C0C0828570A000A0D0609156E5F6D610A0620930100015A0A06091F2063156E5F6D610A0620930100015A0ADE0326DE000620FFFFFF7F5F0B072C02072A172A")==
            "0E:0A00022E 1A:0A00022F 26:0A00003E 2B:06000A25 37:0A00022E 4C:0A000A56 51:0A0000BA 5A:0A000082 6E:0A0000E8 76:0A000A57","ComputeLevelIdentityToken call sites");
        // TryActivateHostMobForRemotePlayer (IL 144297): the calls before the near test (IL_0047) and after it
        var act=R.CallSites(Convert.FromHexString("022C100228AF0A00062C080228540900062D02162A00026F9D01000A2D09026F9E01000A163004160BDE43026FA101000A2D0B026F8503000A16FE012B01170ADE0526160BDE27027E5106000428C20A00062D02162A062C0D02286D0A0006021C283E0A0006022848090006062A072A"));
        Check(act!=null&&string.Join(" ",act.Where(x=>x.Offset<R.ActivationNearTestAt).Select(x=>x.Offset.ToString("X2")))=="04 0C 17 1F 2C 34","TryActivate: six calls before the near test");
        Check(act!=null&&string.Join(" ",act.Where(x=>x.Offset>=R.ActivationNearTestAt).Select(x=>x.Offset.ToString("X2")))=="4D 5A 61 67","TryActivate: near test, promote, dirty, target after it");
        Check(act!=null&&act.Single(x=>x.Offset==0x4D).Token==0x06000AC2,"TryActivate: the near test is IsMobNearAnyRemotePlayer's token");
        // IsMobNearAnyRemotePlayer (IL 144150): two ldc.r8 operands between the list read and IsWithinRangeBox
        Check(Sites("160A2B270203066F5E05000A230000000000008840230000000000007B4028610900062C02172A0617580A06036F5D05000A32D0162A")==
            "07:0A00055E 1E:06000961 2D:0A00055D","IsMobNearAnyRemotePlayer call sites");
        // synthetic: switch with two targets then a call; ldvirtftn, jmp, newobj; calli is not a call site; ldc.i8
        Check(Sites("4502000000010000000200000028010000062A")=="0D:06000001","switch operand (count + targets) is skipped");
        Check(Sites("FE070200000627030000067304000006290500001121080706050403020100002A")=="00:06000002 06:06000003 0B:06000004","ldvirtftn, jmp, newobj; calli and ldc.i8 skipped");
        Check(Sites("FE0C0100FE0E0200FE1200FE160700000228090000062A")=="11:06000009","two-byte opcodes with 2-, 1- and 4-byte operands");
        Check(Sites("1F05280A0000062A")=="02:0600000A","ldc.i4.s (1-byte operand) then a call");
        Check(Sites("")=="","empty body");
        Check(Sites("28010000")=="null"&&Sites("FE")=="null"&&Sites("1F")=="null","truncated operand");
        Check(Sites("A6")=="null"&&Sites("FE24")=="null","unknown opcode");
        Check(Sites("450100000002")=="null"&&Sites("45FFFFFFFF")=="null","truncated or huge switch");
        Check(R.CallSites(null)==null,"no body");
        Check(R.OperandSize(System.Reflection.Emit.OperandType.InlineNone)==0&&R.OperandSize(System.Reflection.Emit.OperandType.ShortInlineBrTarget)==1&&R.OperandSize(System.Reflection.Emit.OperandType.InlineVar)==2&&
              R.OperandSize(System.Reflection.Emit.OperandType.InlineR)==8&&R.OperandSize(System.Reflection.Emit.OperandType.InlineI8)==8&&R.OperandSize(System.Reflection.Emit.OperandType.InlineMethod)==4&&R.OperandSize(System.Reflection.Emit.OperandType.ShortInlineR)==4,"operand sizes");
        Check(R.IsCallSite(0x28)&&R.IsCallSite(0x6F)&&R.IsCallSite(0x73)&&R.IsCallSite(0x27)&&R.IsCallSite(unchecked((short)0xFE06))&&R.IsCallSite(unchecked((short)0xFE07)),"call site opcodes");
        Check(!R.IsCallSite(0x29)&&!R.IsCallSite(0x7E)&&!R.IsCallSite(0x72)&&!R.IsCallSite(unchecked((short)0xFE15)),"calli, ldsfld, ldstr, initobj are not call sites");
    }
    static byte[] Hex(string s)=>s.Split(' ').Select(x=>Convert.ToByte(x,16)).ToArray();
    static void IlShapes()
    {
        // GameProxy 2A1803BA...: dc.Entity.get__level, dc.libs.Process.get_paused, dc.ui.ModalPopUp.get_Class,
        // dc.Entity.canBeHit, dc.en.Hero.canBeHitBy (first bytes)
        var level=Hex("02 72 F1 51 02 70 7F 7F 7B 00 04 28 66 00 00 2B 2A");
        var paused=Hex("02 72 73 C2 01 70 7F BD BA 00 04 28 07 00 00 2B 2A");
        var popup=Hex("20 18 08 00 00 7F 0B 6C 00 04 28 03 00 00 0A 2A");
        var canBeHit=Hex("20 98 03 00 00 7F 96 7C 00 04 28 09 00 00 0A FE 0E 00 00 FE 0C 00 00 7B 0A 00 00 0A 02 FE 0C 00 00 7B 0B 00 00 0A 29 EB 26 00 11 2A");
        var heroHit=Hex("20 02 08 00 00 7F 37 B2 00 04 28 09 00 00 0A");
        Check(R.FieldGetterShape(level)&&R.FieldGetterShape(paused),"real getters have the getter shape");
        Check(R.Int32At(level,R.GetterStringAt)==0x700251F1&&R.Int32At(level,R.GetterFieldAt)==0x04007B7F&&R.Int32At(level,R.GetterHelperAt)==0x2B000066,"getter token positions");
        Check(!R.FieldGetterShape(popup)&&!R.FieldGetterShape(canBeHit)&&!R.FieldGetterShape(null)&&!R.FieldGetterShape(new byte[17]),"other bodies are not getters");
        var longer=level.Concat(new byte[]{0}).ToArray();Check(!R.FieldGetterShape(longer),"getter length");
        var noRet=(byte[])level.Clone();noRet[16]=0x00;Check(!R.FieldGetterShape(noRet),"getter ends in ret");
        var noCall=(byte[])level.Clone();noCall[11]=0x6F;Check(!R.FieldGetterShape(noCall),"getter calls the helper with call");
        Check(R.GlobalGetterShape(popup,2072)&&!R.GlobalGetterShape(popup,2071)&&!R.GlobalGetterShape(level,2072),"ModalPopUp.Class reads g@2072");
        Check(R.CallsFunction(canBeHit,920)&&!R.CallsFunction(canBeHit,921)&&R.CallsFunction(heroHit,2050)&&!R.CallsFunction(level,920)&&!R.CallsFunction(new byte[3],0),"proxy method function index");
        Check(!R.CallsFunction(new byte[]{0x21,0x98,0x03,0x00,0x00},920),"function index only after ldc.i4");
        Check(R.Int32At(new byte[]{0x01,0x02,0x03,0x84},0)==unchecked((int)0x84030201),"little-endian int32");
    }
    static void Pins()
    {
        Check(R.Sha256(System.Text.Encoding.ASCII.GetBytes("abc"))=="BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD","SHA-256 known vector");
        var il=new byte[]{1,2,3};var sha=R.Sha256(il);
        Check(R.PinMatches(il,3,sha)&&!R.PinMatches(il,4,sha)&&!R.PinMatches(new byte[]{1,2,4},3,sha)&&!R.PinMatches(null,3,sha)&&!R.PinMatches(il,3,sha.ToLowerInvariant()),"pin match");
        // M1 B11-pre (derived copy): the checks of the deleted pin tables ModPins, EntryPins, OwnerPins and OwnerModulePin (24 checks: table format, unique names, pin text of OwnerModulePin, the 17 pinned names, the release IL lengths) are removed with the tables (parts/20-Opt/OptHostRules.cs; their bodies are replica rows of build/legacy-pins.tsv); Sha256, PinMatches and IsPinText keep their checks above.
    }
    static void Counters()
    {
        var c=new R.CounterSet("a","b");
        Check(c.Deltas()=="a=0 b=0","initial line");
        c.V[0]+=3;c.V[1]++;
        Check(c.Deltas()=="a=3 b=1","first window");
        c.V[0]+=2;
        Check(c.Deltas()=="a=2 b=0","second window shows the change only");
        Check(c.Total(0)==5&&c.Total(1)==1,"totals kept");
        Check(Math.Abs(R.PerCall(300,3,1)-100)<1e-9&&R.PerCall(5,0,1)==0&&Math.Abs(R.PerCall(10,4,0.5)-1.25)<1e-9,"per-call average");
    }
}
