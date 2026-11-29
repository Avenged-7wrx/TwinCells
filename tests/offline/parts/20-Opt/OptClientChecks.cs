using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using R=OptClientRules;

// Managed checks of part OptClient (Test-Managed.ps1 -Only OptClient). No game needed.
// The core check runs the REAL patch code (OptClientPath: prefix, probe, finalizer, with the real emitted orig stubs on a
// model delegate of the same shape as orig_preUpdate) under an emulation of HarmonyX's prefix / body / finalizer order,
// against a managed model of the release 0.5.1 client path of Hook_Mob_preUpdate transcribed from the IL (line numbers =
// release-il-full.txt), over every combination of the inputs that path reads (about half a million worlds), and asserts
// for every world that the patched hook = the release hook: same state when orig runs, same final state (including the
// effects the shadow snapshot cannot see: identity slow path + CSF salt cache, settings save, host calls), orig exactly
// once with self; a served hit skips the body and calls the mod's skill / cine / boss tests exactly as often; a sampled hit
// runs the literal body and its probe compares equal. Also: in EVERY client world any write the body makes before orig is
// visible to the snapshot; no game call while Sync is held, identity statics only under Sync (skeptic F4); the warm-up is
// judged before the first served call; the control flow (another prefix skipped the original, switched off, guard,
// faults, orig exceptions, bodies that differ from S, lost / inconclusive / in-flight probes).
// The emulation's HarmonyX facts (argument slot by ref, __runOriginal AND-ed, finalizer sees the replaced argument and
// rethrows) are checked on the real HarmonyX 2.16.1 by notes\client\bind-check.ps1.
public static class OptClientChecks
{
    static int _fail;
    static readonly Dictionary<string,int> Seen=new();
    static void Check(bool ok,string what,Func<string> detail=null)
    {
        if(ok)return;
        _fail++;
        Seen.TryGetValue(what,out int n);Seen[what]=n+1;
        if(n<3)Console.WriteLine("OptClientChecks FAIL: "+what+(detail==null?"":" ["+detail()+"]"));
    }

    public static int Run()
    {
        _fail=0;Seen.Clear();
        Spec();Sampling();WarmGates();Judge();DiffFields();Versions();Guard();Stats();Stubs();Roles();Patch();Warmup();Worlds();
        foreach(var kv in Seen)if(kv.Value>3)Console.WriteLine("OptClientChecks FAIL x"+kv.Value+": "+kv.Key);
        return _fail;
    }

    // ================= model of the release client path =================
    public sealed class FLevel{public readonly string Trace;public readonly int Token;public FLevel(string trace,int token){Trace=trace;Token=token;}public override string ToString()=>Trace+"#"+RuntimeHelpers.GetHashCode(this)%1000;}
    public sealed class FMob
    {
        public string Name;public bool Destroyed;public FLevel Level;public bool ByType=true,Hostile=true,Boss,QueuedOld,ChargingNew,Preserve;
        public int SyncId=-1,Life=1;public object ATarget,RepairTarget;public override string ToString()=>Name;
    }
    // Same shape as dc.en.Hook_Mob.orig_preUpdate: ctor(object, IntPtr), void Invoke(mob).
    public delegate void FakeOrig(FMob self);
    sealed class World
    {
        public bool IsHost,IsClient=true;public int Enable=1;public bool Csf,Ready,Cine,Pending;public int Token,Frame=100;public FLevel Current;
        public readonly object Sync=new();
        public readonly List<FMob> Tracked=new();public readonly Dictionary<FMob,int> Indices=new(),MobToId=new();public readonly Dictionary<int,FMob> IdToMob=new();
        public readonly HashSet<FMob> Locked=new(),Active=new(),Lease=new();public readonly Dictionary<FMob,double> Start=new();
        // effects outside the collections
        public int LockAi,UnlockAi,SetTarget,QueueInitial,Resets,Interrupts,SlowIdentity,SaltAdds,SettingsSaves,HostCalls;
        // entries into the release body; calls of the mod's pure tests (by the body or by the fast path)
        public int BodyRuns,OrigCine,OrigBoss,OrigSkill;
    }

    // Hook_Mob_preUpdate IL 133468-133541.
    static class Release
    {
        public static void Hook(World w,FakeOrig orig,FMob self)
        {
            w.BodyRuns++;
            bool isHost=w.IsHost,isClient=w.IsClient;                                // IsHost / IsClient IL 132459-132482
            if(!isHost&&!isClient)
            {
                lock(w.Sync){if(w.Tracked.Count>0||w.Current!=null)ResetLocked(w);}  // IL_001A-004B
                orig(self);return;
            }
            bool sync=IsSyncMob(w,self);
            if(sync)EnsureMobTracked(w,self);
            if(isClient&&sync)UpdateClient(w,self);
            if(isHost&&sync)w.HostCalls++;                                           // TryMaintainHostBossSurvivorTarget
            if(isHost&&sync)w.HostCalls++;                                           // TryApplyHostClientVisibilityInterest
            orig(self);
            if(isHost&&sync)w.HostCalls++;                                           // TryAssignHostAttackTarget
        }
        static void ResetLocked(World w)
        {
            w.Tracked.Clear();w.Indices.Clear();w.MobToId.Clear();w.IdToMob.Clear();w.Locked.Clear();w.Active.Clear();w.Lease.Clear();w.Start.Clear();
            w.Current=null;w.Ready=false;w.Resets++;
        }
        // get_EnableMobsSync IL 62077 + EnsureDataNormalizedUnsafe IL 62820: null data -> new data, Config.Value set, file saved.
        static bool Enabled(World w){if(w.Enable==2){w.Enable=1;w.SettingsSaves++;}return w.Enable==1;}
        // IsSyncMob IL 142564-142599 (hostile = _level != null && _team == level.teamMob, IL 119882)
        static bool IsSyncMob(World w,FMob m)
        {
            if(!Enabled(w))return false;
            if(m==null)return false;
            try{if(m.Destroyed||m.Level==null)return false;if(m.Hostile)return true;return m.ByType;}catch{return false;}
        }
        // EnsureMobTracked IL 142615-142663
        static void EnsureMobTracked(World w,FMob m)
        {
            if(!IsSyncMob(w,m))return;
            bool queue=false;
            lock(w.Sync)
            {
                var level=m.Level;
                if(!DoesLevelMatch(w,level))return;
                if(FindIndex(w,m)>=0)return;
                if(m!=null)queue=AddTracked(w,m)>=0;
            }
            if(queue&&m!=null)QueueInitial(w,m);
        }
        // QueueInitialMobSync IL 135123: client -> QueueClientMobDirty
        static void QueueInitial(World w,FMob m){if(m==null||!IsSyncMob(w,m))return;if(w.IsHost){w.HostCalls++;return;}if(w.IsClient)w.QueueInitial++;}
        // DoesLevelMatchCurrentIdentityLocked IL 140867-140914, with CoopSyncFixes' MatchTrackedNativeLevel prefix (Branches.cs:48-53)
        // when w.Csf; ComputeLevelIdentityToken has CSF's SaltBranchIdentity postfix (a cache add).
        static bool DoesLevelMatch(World w,FLevel level)
        {
            if(w.Csf){var cur=w.Current;if(level!=null&&cur!=null&&w.Ready)return ReferenceEquals(level,cur);}
            if(!w.Ready||level==null||w.Token<=0)return false;
            if(w.Current!=null&&ReferenceEquals(w.Current,level))return true;
            w.SlowIdentity++;
            string a=w.Current?.Trace,b=level.Trace;
            if(!string.IsNullOrEmpty(a)&&!string.IsNullOrEmpty(b)&&!string.Equals(a,b,StringComparison.Ordinal))return false;
            if(w.Csf)w.SaltAdds++;
            int t=level.Token;return t>0&&t==w.Token;
        }
        // FindTrackedMobIndexLocked IL 141482-141606 (AreLikelySameNativeMobProxy = same object, as CSF's NativeIdentity pointer test)
        static int FindIndex(World w,FMob m)
        {
            if(m==null||w.Tracked.Count==0)return -1;
            if(w.Indices.TryGetValue(m,out int i))
            {
                if(i>=0&&i<w.Tracked.Count&&ReferenceEquals(w.Tracked[i],m))return i;
                w.Indices.Remove(m);w.Pending=true;
            }
            int best=-1,bestId=int.MaxValue,candidates=0;bool withId=false;
            for(int j=0;j<w.Tracked.Count;j++)
            {
                var t=w.Tracked[j];
                if(!ReferenceEquals(t,m))continue;
                int id=0;bool hasId=t!=null&&w.MobToId.TryGetValue(t,out id)&&id>0;
                if(hasId){if(withId&&id>=bestId)continue;best=j;bestId=id;withId=true;}
                else{if(withId)continue;candidates++;if(best>=0)continue;best=j;}
            }
            if(best<0)return -1;
            if(!withId&&candidates>1)return -1;
            var found=w.Tracked[best];if(found!=null)w.Indices[found]=best;
            return best;
        }
        // AddTrackedMobLocked IL 140476-140578 (the alias branch for another tracked mob with the same sync id is not modelled:
        // no world has one). On the client a mob without a sync id is not added (IL_008E-00A9).
        static int AddTracked(World w,FMob m)
        {
            if(m==null)return -1;
            int idx=FindIndex(w,m);if(idx>=0)return idx;
            int id=m.SyncId;
            if(id<0&&!w.IsHost)return -1;
            w.Tracked.Add(m);int k=w.Tracked.Count-1;w.Indices[m]=k;
            if(id>=0){w.IdToMob[id]=m;w.MobToId[m]=id;}
            return k;
        }
        // UpdateClientMobAiAuthority IL 119256-119287
        static void UpdateClient(World w,FMob m)
        {
            if(Cine(w)&&Boss(w,m))return;
            if(m==null)return;
            Refresh(w,m);
            bool skill=Skill(w,m);
            bool active=IsActive(w,m);
            if(skill){TryUnlock(w,m);TryRepair(w,m);return;}
            TryLock(w,m);
            if(active)TryRepair(w,m);
        }
        // the mod's pure tests (ModEntry.IsLocalBossIntroCineActive, BossSyncHelpers.IsBossMob, HasLocalQueuedOrChargingSkill)
        public static bool Cine(World w){w.OrigCine++;return w.Cine;}
        public static bool Boss(World w,FMob m){w.OrigBoss++;return m!=null&&m.Boss;}
        public static bool Skill(World w,FMob m){w.OrigSkill++;return m!=null&&(m.QueuedOld||m.ChargingNew);}
        static bool IsActive(World w,FMob m){if(m==null)return false;lock(w.Sync)return w.Active.Contains(m);}   // IL 119001
        // RefreshClientNetworkAttackState IL 119135-119255
        static void Refresh(World w,FMob m)
        {
            if(m==null||!IsActive(w,m))return;
            bool skill=Skill(w,m),preserve=m.Preserve,boss=Boss(w,m);
            double age=0;
            lock(w.Sync){if(w.Start.TryGetValue(m,out double s))age=w.Frame-s;}
            if(skill&&(!boss||age<600))return;
            if(preserve&&(!boss||age<600))return;
            lock(w.Sync)
            {
                if(w.Start.TryGetValue(m,out double s2)&&w.Frame-s2<20)return;
                w.Active.Remove(m);w.Lease.Remove(m);w.Start.Remove(m);
            }
            if(boss&&!m.Destroyed&&m.Life>0)w.Interrupts++;
        }
        static void TryLock(World w,FMob m){if(m==null)return;lock(w.Sync){if(!w.Locked.Add(m))return;}w.LockAi++;}       // IL 119385
        static void TryUnlock(World w,FMob m){if(m==null)return;lock(w.Sync){if(!w.Locked.Remove(m))return;}w.UnlockAi++;}  // IL 119417
        // TryRepairClientMobAttackTarget IL 119298 (targets in the model are valid players; a current target ends it)
        static void TryRepair(World w,FMob m)
        {
            if(m==null||!(m.Hostile&&m.Level!=null))return;
            if(m.ATarget!=null)return;
            var t=m.RepairTarget;if(t==null)return;
            if(!ReferenceEquals(m.ATarget,t)){m.ATarget=t;w.SetTarget++;}
        }
    }

    // ================= the patch over the model =================
    sealed class Rec
    {
        public int Settings,Cine,Boss,Skill,Captures,GuardChecks,TargetReads,ThrowTargetAt=-1,Faults,Consecutive;
        public bool GameCallUnderSync,StaticOutsideSync,ThrowTargetEven;public string Guard,ThrowIn;
        public readonly List<string> Log=new();
    }
    // The model's OptClientRules.IEnv (OptClient.Glue in the game). The mod's pure tests are the model's own functions, so
    // their call counts add up with the body's.
    struct ModelEnv:R.IEnv<FMob,FLevel>
    {
        public World W;public Rec Rec;
        void Game(){if(Monitor.IsEntered(W.Sync))Rec.GameCallUnderSync=true;}
        void Static(){if(!Monitor.IsEntered(W.Sync))Rec.StaticOutsideSync=true;}
        void Maybe(string read){if(Rec.ThrowIn==read)throw new InvalidOperationException("model read "+read+" throws");}
        public void Role(out bool host,out bool client){Game();Maybe("role");host=W.IsHost;client=W.IsClient;}
        public bool MobsSyncEnabled(){Game();Rec.Settings++;Maybe("settings");return W.Enable==1;}
        public bool Destroyed(FMob m){Game();Maybe("destroyed");return m.Destroyed;}
        public FLevel Level(FMob m){Game();return m.Level;}
        public bool SyncByType(FMob m){Game();return m.ByType;}
        public bool BossIntroCineActive(){Game();Rec.Cine++;return Release.Cine(W);}
        public bool IsBoss(FMob m){Game();Rec.Boss++;return Release.Boss(W,m);}
        public bool QueuedOrChargingSkill(FMob m){Game();Rec.Skill++;return Release.Skill(W,m);}
        public bool IdentityReady(){Static();return W.Ready;}
        public int IdentityToken(){Static();return W.Token;}
        public FLevel CurrentLevel(){Static();return W.Current;}
        public bool Pending(){Static();return W.Pending;}
        public object Target(FMob m)
        {
            Game();Rec.TargetReads++;
            if(Rec.TargetReads==Rec.ThrowTargetAt||(Rec.ThrowTargetEven&&Rec.TargetReads%2==0))throw new InvalidOperationException("aTarget read throws");
            return m.ATarget;
        }
        public OptClientState<FMob> Capture(){Rec.Captures++;return StateOf(W);}
        public string GuardViolation(){Rec.GuardChecks++;return Rec.Guard;}
        public string AllowedForeign()=>"none";
        public bool Fault(Exception e){Rec.Faults++;return ++Rec.Consecutive>=8||Rec.Faults>=64;}   // FaultGate's policy
        public void Ok(){Rec.Consecutive=0;}
        public void Info(string line)=>Rec.Log.Add("I "+line);
        public void Warn(string line)=>Rec.Log.Add("W "+line);
    }
    static OptClientPath<FMob,FLevel,ModelEnv> NewPath(World w,R.Sampler sampler,Rec rec=null)=>new(new ModelEnv{W=w,Rec=rec??new Rec()},typeof(FakeOrig),sampler);
    static R.Sampler Served()=>new(false,0,long.MaxValue,0);   // never samples; a warm-up of 0 counts as judged
    static R.Sampler AllCalls()=>new(true);
    static R.Reason ReasonOf(OptClientPathBase<FMob> p){R.Reason r=R.Reason.Count;for(int i=0;i<p.Rs.Length;i++)if(p.Rs[i]>0){if(r!=R.Reason.Count)return R.Reason.Count;r=(R.Reason)i;}return r;}

    // HarmonyX's replacement of a patched instance Hook(orig, self) with our prefix (an earlier prefix may already have
    // skipped the original) and our finalizer: the prefix gets the argument slot by ref (a replacement reaches the body and
    // the finalizer), __runOriginal is AND-ed over the prefixes, a false result skips the body, the finalizer runs after
    // everything and the exception is rethrown. lossyRef: a HarmonyX that would pass the argument through a temporary.
    delegate void Body(World w,FakeOrig orig,FMob self);
    static void Patched(OptClientPathBase<FMob> path,World w,FakeOrig orig,FMob self,Body body=null,bool otherSkips=false,bool lossyRef=false)
    {
        object slot=orig;bool run=!otherSkips;Exception ex=null;
        try
        {
            if(lossyRef){object tmp=slot;run=path.Before(ref tmp,self,run)&&run;}
            else run=path.Before(ref slot,self,run)&&run;
            if(run)(body??new Body(Release.Hook))(w,(FakeOrig)slot,self);
        }
        catch(Exception e){ex=e;}
        path.After(slot);
        if(ex!=null)ExceptionDispatchInfo.Capture(ex).Throw();
    }
    sealed class OrigBoom:Exception{public OrigBoom():base("orig throws"){}}
    // The real orig, recording: calls, the first call's mob, the state when it first runs.
    sealed class OrigRec
    {
        readonly World W;readonly FMob A;readonly OptClientState<FMob> S;
        public int Calls;public FMob Self;public St AtOrig;public OptClientSnapshot Snap;public bool Throw;public Action Inner;
        public OrigRec(World w,FMob a,OptClientState<FMob> s=null){W=w;A=a;S=s;}
        public void Run(FMob m)
        {
            Calls++;
            if(Calls==1){Self=m;AtOrig=Take(W,A);if(S!=null)SnapOf(W,S,A,ref Snap);}
            Inner?.Invoke();
            if(Throw)throw new OrigBoom();
        }
    }

    // Everything the body could change, canonical by name (worlds built separately compare equal). Covered = what the
    // shadow snapshot is meant to see (mod tracking state, the mob's target, the native calls that come with them);
    // Uncovered = effects the snapshot does not see, which the decision must exclude structurally.
    sealed class St{public string Covered,Uncovered;public override string ToString()=>Covered+" | "+Uncovered;}
    static string Lv(FLevel l)=>l==null?"-":l.Trace+"#"+RuntimeHelpers.GetHashCode(l);
    static string Tg(object t)=>t==null?"-":ReferenceEquals(t,Hero)?"hero":"obj"+RuntimeHelpers.GetHashCode(t);
    static void Names(StringBuilder sb,string tag,IEnumerable<FMob> ms){var a=ms.Select(m=>m?.Name??"null").ToArray();Array.Sort(a,StringComparer.Ordinal);sb.Append(tag).Append('[').Append(string.Join(",",a)).Append(']');}
    static void Pairs<T>(StringBuilder sb,string tag,IEnumerable<KeyValuePair<FMob,T>> kv){var a=kv.Select(k=>k.Key.Name+":"+k.Value).ToArray();Array.Sort(a,StringComparer.Ordinal);sb.Append(tag).Append('[').Append(string.Join(",",a)).Append(']');}
    static St Take(World w,FMob a)
    {
        var sb=new StringBuilder(256);
        sb.Append("T[").Append(string.Join(",",w.Tracked.Select(m=>m?.Name??"null"))).Append(']');
        Pairs(sb," I",w.Indices);Pairs(sb," M",w.MobToId);
        var ids=w.IdToMob.Select(k=>k.Key+":"+k.Value.Name).ToArray();Array.Sort(ids,StringComparer.Ordinal);sb.Append(" D[").Append(string.Join(",",ids)).Append(']');
        Names(sb," L",w.Locked);Names(sb," A",w.Active);Names(sb," E",w.Lease);Pairs(sb," S",w.Start);
        sb.Append(" pending=").Append(w.Pending).Append(" ready=").Append(w.Ready).Append(" token=").Append(w.Token).Append(" current=").Append(Lv(w.Current)).Append(" aTarget=").Append(Tg(a?.ATarget))
          .Append(" lockAi=").Append(w.LockAi).Append(" unlockAi=").Append(w.UnlockAi).Append(" setTarget=").Append(w.SetTarget).Append(" queue=").Append(w.QueueInitial)
          .Append(" resets=").Append(w.Resets).Append(" interrupts=").Append(w.Interrupts);
        return new St{Covered=sb.ToString(),Uncovered="slow="+w.SlowIdentity+" salt="+w.SaltAdds+" saves="+w.SettingsSaves+" enable="+w.Enable+" host="+w.HostCalls};
    }
    static bool CoveredSame(St x,St y)=>x!=null&&y!=null&&x.Covered==y.Covered;
    static bool UncoveredSame(St x,St y)=>x!=null&&y!=null&&x.Uncovered==y.Uncovered;
    static bool Same(St x,St y)=>CoveredSame(x,y)&&UncoveredSame(x,y);

    static OptClientState<FMob> StateOf(World w)=>new(w.Sync,w.Tracked,w.Indices,w.Locked,w.Active,w.Start,w.Lease,w.MobToId);
    static void SnapOf(World w,OptClientState<FMob> s,FMob a,ref OptClientSnapshot snap)
    {
        snap.Target=a?.ATarget;snap.TargetRead=true;
        lock(w.Sync)s.TakeLocked(a,w.Pending,w.Ready,w.Token,w.Current,ref snap);
    }

    static readonly object Hero=new();
    static readonly FLevel CL1=new("L1",1),CL2=new("L2",2),CL1b=new("L1",1);
    static readonly FLevel[] CLevels={null,CL1,CL2,CL1b};
    // A = the subject, B = another tracked, locked mob at index 0.
    // skill: 0 none, 1 queued old skill, 2 charging new skill. attack: 0 none, 1 young, 2 old (>= 20 frames), 3 young +
    // preserved motion, 4 old + preserved motion.
    static (World,FMob) Build(bool csf,bool destroyed,int lvl,int cur,bool ready,int token,int bt,bool cine,bool boss,int skill,int tracked,bool syncId,bool locked,int attack,FLevel[] levels)
    {
        var w=new World{Csf=csf,Ready=ready,Token=token,Cine=cine,Current=levels[cur]};
        var b=new FMob{Name="B",Level=levels[1],SyncId=5};
        bool active=attack!=0,old=attack==2||attack==4;
        var a=new FMob{Name="A",Destroyed=destroyed,Level=levels[lvl],ByType=bt==0,Hostile=bt!=2,Boss=boss,QueuedOld=skill==1,ChargingNew=skill==2,
            Preserve=attack>=3,SyncId=syncId?7:-1,RepairTarget=Hero};
        w.Tracked.Add(b);w.Indices[b]=0;w.MobToId[b]=5;w.IdToMob[5]=b;w.Locked.Add(b);
        switch(tracked)
        {
            case 1:w.Tracked.Add(a);w.Indices[a]=1;break;               // tracked at its index
            case 2:w.Tracked.Add(a);w.Indices[a]=0;break;               // stale index (points at B)
            case 3:w.Indices[a]=5;break;                                // index out of range, not in the list
            case 4:w.Tracked.Add(a);break;                              // in the list, index missing
        }
        if(tracked==1&&syncId){w.MobToId[a]=7;w.IdToMob[7]=a;}
        if(locked)w.Locked.Add(a);
        if(active){w.Active.Add(a);w.Lease.Add(a);w.Start[a]=w.Frame-(old?30:5);}
        return (w,a);
    }
    // The canonical S world: client, identity ready, A tracked at its index and locked, no attack, no skill, no cine.
    static (World,FMob) Canon()=>Build(false,false,1,1,true,1,0,false,false,0,1,true,true,0,CLevels);

    static void Worlds()
    {
        long worlds=0,hits=0,quietDeclines=0,sensitive=0;
        var reasons=new long[(int)R.Reason.Count+1];
        var levels=CLevels;
        // (destroyed, mob level): a destroyed mob or one without a level is not a sync mob (release body = orig only)
        foreach(bool csf in new[]{false,true})
        foreach(var (destroyed,lvl) in new[]{(false,1),(false,2),(false,3),(false,0),(true,1)})
        for(int cur=0;cur<4;cur++)
        foreach(bool ready in new[]{false,true})
        for(int token=0;token<=1;token++)
        for(int bt=0;bt<3;bt++)
        foreach(bool cine in new[]{false,true})
        foreach(bool boss in new[]{false,true})
        for(int skill=0;skill<3;skill++)
        for(int tracked=0;tracked<5;tracked++)
        foreach(bool syncId in new[]{false,true})
        foreach(bool locked in new[]{false,true})
        for(int attack=0;attack<5;attack++)
        {
            (World,FMob) Make()=>Build(csf,destroyed,lvl,cur,ready,token,bt,cine,boss,skill,tracked,syncId,locked,attack,levels);
            // 1 the release body alone, with the shadow snapshot taken before it and when it calls orig
            var (w0,a0)=Make();var s0=StateOf(w0);var before=default(OptClientSnapshot);SnapOf(w0,s0,a0,ref before);
            var st0=Take(w0,a0);var o0=new OrigRec(w0,a0,s0);
            Release.Hook(w0,o0.Run,a0);
            var end0=Take(w0,a0);
            string diff=o0.Calls==1?R.Diff(before,o0.Snap):"(orig not called once)";
            // 2 the patched hook with the fast path served (no sampling, warm-up counted as judged)
            var (w1,a1)=Make();var rec1=new Rec();var p1=NewPath(w1,Served(),rec1);var o1=new OrigRec(w1,a1);
            bool threw=false;try{Patched(p1,w1,o1.Run,a1);}catch{threw=true;}
            var reason=ReasonOf(p1);
            worlds++;reasons[(int)reason]++;
            string D()=>"csf="+csf+" destroyed="+destroyed+" level="+levels[lvl]+" current="+levels[cur]+" ready="+ready+" token="+token+" bt="+bt+" cine="+cine+" boss="+boss+" skill="+skill+" tracked="+tracked+" syncId="+syncId+" locked="+locked+" attack="+attack+" reason="+reason+" diff="+diff;
            Check(!threw&&reason!=R.Reason.Count&&p1.C[(int)R.Counter.Calls]==1&&p1.C[(int)R.Counter.Faults]==0&&!p1.Off,"one decision per call, no fault, the path stays on",D);
            Check(!rec1.GameCallUnderSync,"no game call while Sync is held (F4)",D);
            Check(!rec1.StaticOutsideSync,"identity statics are read under Sync (F4)",D);
            Check(rec1.Boss==(rec1.Cine>0&&cine?1:0),"IsBossMob only when the cine is active",D);
            Check(rec1.Settings==1,"settings read exactly once",D);
            Check(o0.Calls==1&&ReferenceEquals(o0.Self,a0),"model: the release body calls orig once with self (sanity)",D);
            Check(o1.Calls==1&&ReferenceEquals(o1.Self,a1),"patched: orig exactly once, with self",D);
            Check(Same(o1.AtOrig,o0.AtOrig),"patched = release: state when orig runs",()=>D()+" patched="+o1.AtOrig+" release="+o0.AtOrig);
            Check(Same(Take(w1,a1),end0),"patched = release: final state",()=>D()+" patched="+Take(w1,a1)+" release="+end0);
            bool covered=CoveredSame(st0,o0.AtOrig),uncovered=UncoveredSame(st0,o0.AtOrig);
            if(reason==R.Reason.Hit)
            {
                hits++;
                Check(w1.BodyRuns==0&&p1.C[(int)R.Counter.Hits]==1&&p1.C[(int)R.Counter.Samples]==0,"S: served without the body",D);
                Check(covered&&uncovered&&CoveredSame(o0.AtOrig,end0)&&UncoveredSame(o0.AtOrig,end0),"S: the release body is orig-only",D);
                Check(w1.OrigSkill==1&&w0.OrigSkill==1&&w1.OrigCine==w0.OrigCine&&w1.OrigBoss==w0.OrigBoss,"S: skill / cine / boss tests called as often as in the release",D);
                Check(diff==null,"S: the release state is unchanged at orig (no false mismatch)",D);
                // 3 the patched hook, sampled: the literal body runs with the probe, which compares equal
                var (w2,a2)=Make();var rec2=new Rec();var p2=NewPath(w2,AllCalls(),rec2);var o2=new OrigRec(w2,a2);
                Patched(p2,w2,o2.Run,a2);
                Check(ReasonOf(p2)==R.Reason.Hit&&p2.C[(int)R.Counter.Samples]==1&&p2.C[(int)R.Counter.SampleOk]==1&&p2.C[(int)R.Counter.Mismatches]==0&&p2.C[(int)R.Counter.Hits]==0&&!p2.Off,"S sampled: verdict Ok, the path stays on",D);
                Check(!rec2.GameCallUnderSync&&!rec2.StaticOutsideSync&&rec2.TargetReads==2,"S sampled: prefix and probe snapshots read statics under Sync, aTarget outside",D);
                Check(w2.BodyRuns==1&&o2.Calls==1&&ReferenceEquals(o2.Self,a2)&&Same(o2.AtOrig,o0.AtOrig)&&Same(Take(w2,a2),end0),"S sampled: the literal body ran, = release",D);
            }
            else
            {
                Check(w1.BodyRuns==1&&p1.C[(int)R.Counter.Hits]==0&&p1.C[(int)R.Counter.Samples]==0,"decline: the body runs, no probe",D);
                if(covered&&uncovered&&CoveredSame(o0.AtOrig,end0)&&UncoveredSame(o0.AtOrig,end0))quietDeclines++;
            }
            // sensitivity: whatever the decision, a covered write before orig must show in the snapshot
            if(!covered){sensitive++;Check(diff!=null,"shadow sees every covered write before orig",D);}
        }
        Check(hits>0,"some worlds are in S");
        foreach(var k in new[]{R.Reason.Destroyed,R.Reason.NoLevel,R.Reason.Type,R.Reason.Cine,R.Reason.Skill,R.Reason.Identity,R.Reason.Tracked,R.Reason.NotLocked,R.Reason.Attack})
            Check(reasons[(int)k]>0,"decline reached in the model worlds: "+R.ReasonNames[(int)k]);
        // exact counts of the enumeration (any change in the decision order or conditions moves them)
        Check(hits==36&&reasons[(int)R.Reason.Destroyed]==115200&&reasons[(int)R.Reason.NoLevel]==115200&&reasons[(int)R.Reason.Type]==230400&&reasons[(int)R.Reason.Cine]==28800&&
              reasons[(int)R.Reason.Skill]==57600&&reasons[(int)R.Reason.Identity]==27000&&reasons[(int)R.Reason.Tracked]==1440&&reasons[(int)R.Reason.NotLocked]==180&&reasons[(int)R.Reason.Attack]==144,
              "reason counts of the enumeration",()=>string.Join(",",reasons));
        Console.WriteLine("OptClientChecks: "+worlds+" model worlds through the patched hook, hits="+hits+", declines whose release body was also orig-only="+quietDeclines+", worlds with a write before orig (all seen by the shadow)="+sensitive);
        Console.WriteLine("OptClientChecks: reasons "+string.Join(",",Enumerable.Range(0,(int)R.Reason.Count).Select(i=>R.ReasonNames[i]+"="+reasons[i])));
    }

    // Role / settings / null mob: the decision declines before anything else is read, and the release body runs.
    static void Roles()
    {
        foreach(bool host in new[]{false,true})
        foreach(bool client in new[]{false,true})
        foreach(int enable in new[]{0,1,2})
        foreach(bool nullMob in new[]{false,true})
        {
            (World,FMob) Make(){var (w,a)=Canon();w.IsHost=host;w.IsClient=client;w.Enable=enable;return (w,nullMob?null:a);}
            var (w0,a0)=Make();var o0=new OrigRec(w0,a0);Release.Hook(w0,o0.Run,a0);var end0=Take(w0,a0);
            var (w1,a1)=Make();var rec=new Rec();var p=NewPath(w1,Served(),rec);var o1=new OrigRec(w1,a1);Patched(p,w1,o1.Run,a1);
            var expect=!client||host?R.Reason.NotClient:enable!=1?R.Reason.Settings:nullMob?R.Reason.NoMob:R.Reason.Hit;
            string D()=>"host="+host+" client="+client+" enable="+enable+" nullMob="+nullMob+" reason="+ReasonOf(p);
            Check(ReasonOf(p)==expect,"role/settings/null-mob reason",D);
            Check(o0.Calls==1&&o1.Calls==1&&Same(o1.AtOrig,o0.AtOrig)&&Same(Take(w1,a1),end0),"role/settings/null-mob: patched = release",()=>D()+" "+Take(w1,a1)+" vs "+end0);
            Check(rec.Skill==0||expect==R.Reason.Hit,"nothing past the role/settings/null-mob decline is read",D);
            Check(rec.Settings==(client&&!host?1:0),"settings read once, after the role, also for a null mob",D);
            if(host)Check(w0.HostCalls>0==(enable!=0&&!nullMob),"model: the host body makes host calls for a sync mob (sanity)",D);
            if(enable==2&&(host||client))Check(w0.SettingsSaves==1,"model: null settings data is created and saved (sanity)",D);
        }
    }

    // The control flow of the patch on the canonical S world.
    static void Patch()
    {
        {   // another prefix already skipped the original: no orig from us, nothing decided
            var (w,a)=Canon();var p=NewPath(w,Served());var o=new OrigRec(w,a);
            Patched(p,w,o.Run,a,otherSkips:true);
            Check(o.Calls==0&&w.BodyRuns==0&&p.C[(int)R.Counter.OtherPrefixSkipped]==1&&p.C[(int)R.Counter.Calls]==0,"another prefix skipped the original: never a second orig");
        }
        {   // switched off (also: a failed install whose rollback failed): the original body serves the call, nothing decided
            var (w,a)=Canon();var rec=new Rec();var p=NewPath(w,Served(),rec);p.SwitchOff("install failed: test");var o=new OrigRec(w,a);
            Patched(p,w,o.Run,a);
            Check(p.Off&&o.Calls==1&&w.BodyRuns==1&&p.C[(int)R.Counter.Calls]==0&&rec.Captures==0,"off: the original body serves the call, nothing decided");
            p.SwitchOff("second");
            Check(p.OffReason=="install failed: test"&&rec.Log.Count(l=>l.StartsWith("W ",StringComparison.Ordinal))==1,"off: the first reason is kept and logged once");
        }
        {   // the guard refuses at the first S-call: switched off, that call runs the original
            var (w,a)=Canon();var rec=new Rec{Guard="MobsSynchronization.IsSyncMob: Postfix x"};var p=NewPath(w,Served(),rec);var o=new OrigRec(w,a);
            Patched(p,w,o.Run,a);
            Check(p.Off&&p.OffReason.Contains("patched by another module")&&o.Calls==1&&w.BodyRuns==1&&p.C[(int)R.Counter.Hits]==0,"guard: foreign patch at the first S-call -> off, the original runs");
        }
        {   // the guard is read at the first S-call and again on each level-identity change only
            var (w,a)=Canon();var rec=new Rec();var p=NewPath(w,Served(),rec);
            for(int i=0;i<3;i++)Patched(p,w,new OrigRec(w,a).Run,a);
            Check(rec.GuardChecks==1&&p.C[(int)R.Counter.Hits]==3&&rec.Log.Any(l=>l.Contains("guard OK")),"guard: read once while the identity holds");
            rec.Guard="late foreign patch";
            Patched(p,w,new OrigRec(w,a).Run,a);
            Check(!p.Off&&rec.GuardChecks==1&&p.C[(int)R.Counter.Hits]==4,"guard: not re-read without an identity change");
            w.Token=2;var o=new OrigRec(w,a);Patched(p,w,o.Run,a);
            Check(p.Off&&rec.GuardChecks==2&&o.Calls==1&&w.BodyRuns==1,"guard: re-read on an identity change; foreign patch -> off, the original runs");
        }
        {   // the state is captured once
            var (w,a)=Canon();var rec=new Rec();var p=NewPath(w,Served(),rec);
            for(int i=0;i<5;i++)Patched(p,w,new OrigRec(w,a).Run,a);
            Check(rec.Captures==1&&p.C[(int)R.Counter.Hits]==5,"state captured once");
        }
        {   // a read that throws is a fault and the original body serves the call; 8 in a row switch off
            var (w,a)=Canon();var rec=new Rec{ThrowIn="destroyed"};var p=NewPath(w,Served(),rec);
            for(int i=1;i<=8;i++)
            {
                var (w0,a0)=Canon();var o0=new OrigRec(w0,a0);Release.Hook(w0,o0.Run,a0);
                var o=new OrigRec(w,a);bool threw=false;try{Patched(p,w,o.Run,a);}catch{threw=true;}
                Check(!threw&&o.Calls==1&&w.BodyRuns==i&&Same(Take(w,a),Take(w0,a0)),"fault: the original body serves the call");
            }
            Check(p.C[(int)R.Counter.Faults]==8&&p.Off&&p.OffReason.StartsWith("faults",StringComparison.Ordinal),"fault: 8 consecutive faults switch off");
            var (w2,a2)=Canon();var rec2=new Rec{ThrowIn="settings"};var p2=NewPath(w2,Served(),rec2);
            for(int i=0;i<7;i++)Patched(p2,w2,new OrigRec(w2,a2).Run,a2);
            rec2.ThrowIn=null;Patched(p2,w2,new OrigRec(w2,a2).Run,a2);
            Check(!p2.Off&&p2.C[(int)R.Counter.Hits]==1&&rec2.Consecutive==0&&p2.C[(int)R.Counter.Faults]==7,"fault: a good call resets the consecutive count");
        }
        {   // served: an exception of orig propagates unchanged, nothing else runs, no fault
            var (w,a)=Canon();var p=NewPath(w,Served());var o=new OrigRec(w,a){Throw=true};
            Exception seen=null;try{Patched(p,w,o.Run,a);}catch(Exception e){seen=e;}
            Check(seen is OrigBoom&&o.Calls==1&&w.BodyRuns==0&&p.C[(int)R.Counter.Faults]==0&&p.C[(int)R.Counter.Hits]==1&&!p.Off,"served: orig's exception propagates, no fault");
        }
        {   // sampled: orig's exception propagates through the body; the sample is still judged
            var (w,a)=Canon();var p=NewPath(w,AllCalls());var o=new OrigRec(w,a){Throw=true};
            Exception seen=null;try{Patched(p,w,o.Run,a);}catch(Exception e){seen=e;}
            Check(seen is OrigBoom&&o.Calls==1&&w.BodyRuns==1&&p.C[(int)R.Counter.SampleOk]==1&&!p.Off,"sampled: orig's exception propagates, the sample is judged");
        }
        // bodies that differ from S: the sampled call runs them literally, and the probe reports the difference
        Variant("writes before orig",(w,orig,self)=>{w.Tracked.Add(new FMob{Name="C"});Release.Hook(w,orig,self);},"changed before orig: trackedMobs",1);
        Variant("changes the lock set before orig",(w,orig,self)=>{w.Locked.Remove(w.Tracked[0]);Release.Hook(w,orig,self);},"clientAiLockedMobs",1);
        Variant("changes aTarget before orig",(w,orig,self)=>{self.ATarget=Hero;Release.Hook(w,orig,self);},"changed before orig: aTarget",1);
        Variant("skips orig",(w,orig,self)=>{w.BodyRuns++;},"called orig 0 times",0);
        Variant("calls orig twice",(w,orig,self)=>{Release.Hook(w,orig,self);orig(self);},"called orig 2 times",2);
        Variant("calls orig with another mob",(w,orig,self)=>{w.BodyRuns++;orig(w.Tracked[0]);},"with another mob",1,origMob:"B");
        Variant("throws before orig",(w,orig,self)=>{w.BodyRuns++;throw new OrigBoom();},"called orig 0 times",0,true);
        {   // the snapshot at orig cannot be read: inconclusive, not a mismatch
            var (w,a)=Canon();var rec=new Rec{ThrowTargetAt=2};var p=NewPath(w,AllCalls(),rec);var o=new OrigRec(w,a);
            Patched(p,w,o.Run,a);
            Check(o.Calls==1&&w.BodyRuns==1&&p.C[(int)R.Counter.Inconclusive]==1&&p.C[(int)R.Counter.Mismatches]==0&&p.C[(int)R.Counter.SampleOk]==0&&!p.Off&&rec.Log.Any(l=>l.Contains("inconclusive")),"unreadable snapshot at orig: inconclusive, not a mismatch");
        }
        {   // the finalizer ignores what is not a probe; a probe is judged once, on the path that made it
            var (w,a)=Canon();var p=NewPath(w,AllCalls());var q=NewPath(w,AllCalls());
            object plain=(FakeOrig)new OrigRec(w,a).Run;
            p.After(null);p.After("x");p.After(plain);
            Check(p.C.All(x=>x==0)&&!p.Off,"finalizer: other objects and plain orig delegates are ignored");
            object qs=plain;bool qr=q.Before(ref qs,a,true);
            q.After(qs);q.After(qs);p.After(qs);
            Check(qr&&!ReferenceEquals(qs,plain)&&q.C[(int)R.Counter.Mismatches]==1&&q.Off&&q.OffReason.Contains("0 times")&&p.C.All(x=>x==0)&&!p.Off,"finalizer: a probe is judged once, on its own path (orig never called -> mismatch)");
        }
        {   // timing counters (stats only): every 256th call on the served path
            var (w,a)=Canon();var p=NewPath(w,Served());
            for(int i=0;i<512;i++)Patched(p,w,new OrigRec(w,a).Run,a);
            Check(p.C[(int)R.Counter.FastTimed]==2&&p.C[(int)R.Counter.Hits]==512&&p.C[(int)R.Counter.DeclineTimed]==0,"timing: 1 in 256 served calls");
        }
    }
    static void Variant(string name,Body body,string why,int origCalls,bool throws=false,string origMob="A")
    {
        var (w,a)=Canon();var p=NewPath(w,AllCalls());var o=new OrigRec(w,a);
        bool threw=false;try{Patched(p,w,o.Run,a,body);}catch(OrigBoom){threw=true;}
        Check(threw==throws&&o.Calls==origCalls&&w.BodyRuns==1&&(origCalls==0||o.Self?.Name==origMob),"sampled body that "+name+": the literal body ran, orig got the body's argument",()=>"threw="+threw+" orig="+o.Calls+" body="+w.BodyRuns+" self="+o.Self);
        Check(p.Off&&p.OffReason!=null&&p.OffReason.Contains(why)&&p.C[(int)R.Counter.Mismatches]==1&&p.C[(int)R.Counter.SampleOk]==0,"sampled body that "+name+": mismatch, switched off",()=>p.OffReason);
        var o2=new OrigRec(w,a);Patched(p,w,o2.Run,a);
        Check(o2.Calls==1&&w.BodyRuns==2&&p.C[(int)R.Counter.Calls]==1,"after a mismatch the original body serves every call ("+name+")");
    }

    // Review finding 1: the first hit is served only after the warm-up was judged.
    static void Warmup()
    {
        {   // the real thresholds; declined calls of another mob in between do not advance the sampler
            var (w,a)=Canon();var rec=new Rec();var p=NewPath(w,new R.Sampler(false),rec);
            var b=w.Tracked[0];w.Active.Add(b);w.Lease.Add(b);w.Start[b]=w.Frame-5;   // B: young network attack, declined in the lock section
            for(int i=0;i<4096;i++){Patched(p,w,new OrigRec(w,a).Run,a);Patched(p,w,new OrigRec(w,b).Run,b);}
            Check(p.C[(int)R.Counter.Samples]==4096&&p.C[(int)R.Counter.SampleOk]==4096&&p.C[(int)R.Counter.Hits]==0&&p.Sampler.Calls==4096&&p.Rs[(int)R.Reason.Attack]==4096&&w.BodyRuns==8192,
                "warm-up: 4096 S-calls compared, none served, declines not counted",()=>"samples="+p.C[(int)R.Counter.Samples]+" ok="+p.C[(int)R.Counter.SampleOk]+" hits="+p.C[(int)R.Counter.Hits]+" sampler="+p.Sampler.Calls+" body="+w.BodyRuns);
            var o=new OrigRec(w,a);Patched(p,w,o.Run,a);
            Check(p.C[(int)R.Counter.Hits]==1&&o.Calls==1&&w.BodyRuns==8192&&rec.Log.Any(l=>l.Contains("first fast-path call served after 4096 samples (4096 compared equal")),"warm-up judged: S-call 4097 is served");
            for(int i=4098;i<=4352;i++)Patched(p,w,new OrigRec(w,a).Run,a);
            Check(p.C[(int)R.Counter.Samples]==4097&&p.C[(int)R.Counter.SampleOk]==4097&&p.C[(int)R.Counter.Hits]==255&&!p.Off,"after the warm-up every 256th S-call is compared");
            Check(rec.Log.Count(l=>l.Contains("first fast-path call served"))==1&&rec.Log.Count(l=>l.Contains("guard OK"))==1,"the first-served and guard lines are logged once");
        }
        {   // a HarmonyX that passed the argument through a temporary: the probe reaches neither the body nor the finalizer,
            // nothing is judged, and S-call 4097 switches the fast path off instead of serving it
            var (w,a)=Canon();var p=NewPath(w,new R.Sampler(false));
            for(int i=0;i<4096;i++)Patched(p,w,new OrigRec(w,a).Run,a,lossyRef:true);
            Check(p.C[(int)R.Counter.Samples]==4096&&p.C[(int)R.Counter.SampleOk]==0&&w.BodyRuns==4096&&!p.Off,"lost probes: 4096 samples, none judged");
            var o=new OrigRec(w,a);Patched(p,w,o.Run,a,lossyRef:true);
            Check(p.Off&&p.OffReason.Contains("warm-up not judged")&&p.C[(int)R.Counter.Hits]==0&&o.Calls==1&&w.BodyRuns==4097,"lost probes: nothing served, switched off at S-call 4097");
        }
        {   // every snapshot at orig unreadable: all inconclusive, switched off at S-call 4097
            var (w,a)=Canon();var p=NewPath(w,new R.Sampler(false),new Rec{ThrowTargetEven=true});
            for(int i=0;i<4096;i++)Patched(p,w,new OrigRec(w,a).Run,a);
            Check(p.C[(int)R.Counter.Inconclusive]==4096&&!p.Off,"inconclusive warm-up: all 4096 inconclusive");
            var o=new OrigRec(w,a);Patched(p,w,o.Run,a);
            Check(p.Off&&p.OffReason.Contains("warm-up not judged")&&p.C[(int)R.Counter.Hits]==0&&o.Calls==1,"inconclusive warm-up: nothing served, switched off");
        }
        {   // a call that re-enters the hook while the last warm-up sample is in flight waits (runs the original)
            var (w,a)=Canon();var p=NewPath(w,new R.Sampler(false));
            for(int i=0;i<4095;i++)Patched(p,w,new OrigRec(w,a).Run,a);
            OrigRec inner=null;var outer=new OrigRec(w,a);
            outer.Inner=()=>{inner=new OrigRec(w,a);Patched(p,w,inner.Run,a);};
            Patched(p,w,outer.Run,a);
            Check(inner!=null&&inner.Calls==1&&p.C[(int)R.Counter.WarmWait]==1&&p.C[(int)R.Counter.Hits]==0&&p.C[(int)R.Counter.SampleOk]==4096&&!p.Off&&w.BodyRuns==4097,"in flight: the nested S-call waits");
            var o=new OrigRec(w,a);Patched(p,w,o.Run,a);
            Check(p.C[(int)R.Counter.Hits]==1&&o.Calls==1&&w.BodyRuns==4097,"in flight: the next S-call is served");
        }
    }

    // ================= unit rules =================
    static void Spec()
    {
        object l1=new object(),l2=new object();
        Check(R.IdentityMatches(true,1,l1,l1),"identity: ready, token, same object");
        Check(!R.IdentityMatches(false,1,l1,l1),"identity: not ready");
        Check(!R.IdentityMatches(true,0,l1,l1)&&!R.IdentityMatches(true,-3,l1,l1),"identity: token must be > 0 (IL_000A-0010)");
        Check(!R.IdentityMatches(true,1,null,l1),"identity: no current level");
        Check(!R.IdentityMatches<object>(true,1,l1,null)&&!R.IdentityMatches<object>(true,1,null,null),"identity: no mob level");
        Check(!R.IdentityMatches(true,1,l1,l2),"identity: other object (reference compare, IL_0021 bne.un)");
        Check(!R.IdentityMatches(true,1,new string('x',2),new string('x',2)),"identity: equal but different objects do not match");
        object a=new object(),b=new object();
        var list=new List<object>{b,a};var idx=new Dictionary<object,int>{{b,0},{a,1}};
        Check(R.TrackedAt(a,list,idx),"tracked: hit at its index");
        Check(!R.TrackedAt<object>(null,list,idx),"tracked: null mob");
        Check(!R.TrackedAt(a,new List<object>(),new Dictionary<object,int>{{a,0}}),"tracked: empty list");
        Check(!R.TrackedAt(a,list,new Dictionary<object,int>{{b,0}}),"tracked: no index");
        Check(!R.TrackedAt(a,list,new Dictionary<object,int>{{a,0}}),"tracked: stale index");
        Check(!R.TrackedAt(a,list,new Dictionary<object,int>{{a,2}}),"tracked: index == Count (no throw)");
        Check(!R.TrackedAt(a,list,new Dictionary<object,int>{{a,-1}}),"tracked: negative index (no throw)");
        Check(!R.TrackedAt(a,list,new Dictionary<object,int>{{a,99}}),"tracked: index far out of range (no throw)");
        var eqA=new string('q',3);var eqB=new string('q',3);
        Check(!R.TrackedAt(eqB,new List<object>{eqA},new Dictionary<object,int>(ReferenceEqualityComparer.Instance){{eqB,0}}),"tracked: equal but different object at the index");
        Check(R.ReasonNames.Length==(int)R.Reason.Count,"one name per reason");
    }

    static void Sampling()
    {
        Check(R.WarmSamples==4096&&R.SamplePeriod==256&&R.IdentityWarmSamples==64,"sampling constants (task: 4096, every 256th; F7: 64 after identity change)");
        Check(R.ShouldSample(1,1000,false)&&R.ShouldSample(2049,1000,false)&&R.ShouldSample(4095,1000,false)&&R.ShouldSample(4096,1000,false),"first 4096 sampled");
        Check(!R.ShouldSample(4097,1000,false)&&!R.ShouldSample(4096+256*3+1,1000,false),"after warm-up only the period");
        Check(R.ShouldSample(4096+256,1000,false)&&R.ShouldSample(256*100,1000,false),"every 256th");
        Check(!R.ShouldSample(256*100+1,1000,false)&&!R.ShouldSample(256*100-1,1000,false),"not around the period");
        Check(R.ShouldSample(10001,1,false)&&R.ShouldSample(10001,64,false)&&!R.ShouldSample(10001,65,false),"first 64 after an identity change");
        Check(!R.ShouldSample(10001,0,false),"sinceIdentity 0 does not count");
        Check(R.ShouldSample(10001,1000,true)&&R.ShouldSample(5,1000,true),"all mode samples every call");
        Check(!R.ShouldSample(0,1,true)&&!R.ShouldSample(-256,1,false),"call 0 / negative never sampled");
        Check(R.ShouldTime(256,false)&&!R.ShouldTime(255,false)&&R.ShouldTime(7,true)&&!R.ShouldTime(0,true),"timing period");
        var s=new R.Sampler(false);int n=0;bool changed;
        Check(!s.All&&s.Warm==4096&&s.Period==256&&s.IdentityWarm==64,"sampler: the game's thresholds are the constants");
        for(int i=0;i<4096;i++)if(s.Next(11,3,out _))n++;
        Check(n==4096&&s.Calls==4096,"sampler: warm-up all sampled");
        Check(!s.Next(11,3,out changed)&&!changed,"sampler: 4097th not sampled, same identity");
        int m=0;for(int i=0;i<2048;i++)if(s.Next(11,3,out _))m++;
        Check(m==8,"sampler: 8 of the next 2048 sampled");
        Check(s.Next(12,3,out changed)&&changed,"sampler: new level object -> identity change, sampled");
        int k=1;for(int i=0;i<63;i++)if(s.Next(12,3,out changed)&&!changed)k++;
        Check(k==64,"sampler: 64 sampled after the change");
        bool x=s.Next(12,3,out changed);
        Check(!changed&&(x==((s.Calls%256)==0)),"sampler: 65th after the change only on the period");
        Check(s.Next(12,4,out changed)&&changed,"sampler: token change is an identity change");
        var first=new R.Sampler(false);Check(first.Next(0,0,out changed)&&changed,"sampler: first call is an identity change");
        var all=new R.Sampler(true);for(int i=0;i<5000;i++)all.Next(1,1,out _);Check(all.Next(1,1,out _),"sampler: all mode");
        var none=new R.Sampler(false,0,long.MaxValue,0);bool any=false;for(int i=0;i<1000;i++)any|=none.Next(i%3,1,out _);Check(!any,"sampler: custom thresholds (checks only)");
        bool threw=false;try{new R.Sampler(false,1,0,1);}catch(ArgumentOutOfRangeException){threw=true;}Check(threw,"sampler: period 0 refused");
    }

    static void WarmGates()
    {
        Check(R.WarmupGate(4096,4096,0,0,4096)==R.WarmGate.Serve&&R.WarmupGate(5000,4200,0,3,4096)==R.WarmGate.Serve,"gate: a judged warm-up serves");
        Check(R.WarmupGate(4096,4095,0,0,4096)==R.WarmGate.Wait&&R.WarmupGate(4096,4088,0,0,4096)==R.WarmGate.Wait,"gate: up to 8 samples in flight wait");
        Check(R.WarmupGate(4096,4087,0,0,4096)==R.WarmGate.Off,"gate: 9 unjudged samples are lost: off");
        Check(R.WarmupGate(4096,0,0,0,4096)==R.WarmGate.Off,"gate: nothing judged: off");
        Check(R.WarmupGate(4096,4000,0,96,4096)==R.WarmGate.Off&&R.WarmupGate(4096,0,0,4096,4096)==R.WarmGate.Off,"gate: inconclusive samples are not judged equal");
        Check(R.WarmupGate(4096,4090,0,6,4096)==R.WarmGate.Off&&R.WarmupGate(4096,4089,0,6,4096)==R.WarmGate.Wait,"gate: inconclusive samples are judged (not in flight)");
        Check(R.WarmupGate(4097,4096,1,0,4096)==R.WarmGate.Off&&R.WarmupGate(4096,4090,1,0,4096)==R.WarmGate.Off,"gate: a mismatch never serves");
        Check(R.WarmupGate(0,0,0,0,0)==R.WarmGate.Serve,"gate: no warm-up configured (checks only)");
        Check(R.MaxProbesInFlight==8,"gate: in-flight bound");
    }

    static void Judge()
    {
        Check(R.Judge(1,true,false,null,out var why)==R.Verdict.Ok&&why==null,"judge: ok");
        Check(R.Judge(0,true,false,null,out _)==R.Verdict.Mismatch,"judge: orig not called is a mismatch");
        Check(R.Judge(2,true,false,null,out _)==R.Verdict.Mismatch,"judge: orig called twice is a mismatch");
        Check(R.Judge(1,false,false,null,out _)==R.Verdict.Mismatch,"judge: orig called with another mob");
        Check(R.Judge(1,true,false,"trackedMobs",out why)==R.Verdict.Mismatch&&why.Contains("trackedMobs"),"judge: diff is a mismatch, named");
        Check(R.Judge(1,true,true,null,out _)==R.Verdict.Inconclusive,"judge: unreadable snapshot is inconclusive");
        Check(R.Judge(0,true,true,null,out _)==R.Verdict.Mismatch,"judge: count beats unreadable");
    }

    // Every snapshot field is compared, and named.
    static void DiffFields()
    {
        var o1=new object();
        OptClientSnapshot Base()=>new OptClientSnapshot{TrackedCount=3,TrackedVersion=4,IndicesCount=3,IndicesVersion=5,LockedCount=2,LockedVersion=6,ActiveCount=0,ActiveVersion=7,
            StartCount=0,StartVersion=8,LeaseCount=0,LeaseVersion=9,MobToIdCount=3,MobToIdVersion=10,Token=1,SelfIndex=1,Pending=false,Ready=true,SelfLocked=true,SelfActive=false,
            TargetRead=true,Current=o1,SelfAt=o1,Target=null};
        var b=Base();Check(R.Diff(b,Base())==null,"diff: equal snapshots");
        void One(string name,Action<OptClientSnapshot[]> change){var x=new[]{Base()};change(x);var d=R.Diff(Base(),x[0]);Check(d!=null&&d.Split(',').Contains(name)&&d.Split(',').Length==1,"diff names exactly "+name,()=>d??"null");}
        One("trackedMobs",x=>x[0].TrackedCount++);One("trackedMobs",x=>x[0].TrackedVersion++);
        One("trackedMobIndices",x=>x[0].IndicesCount--);One("trackedMobIndices",x=>x[0].IndicesVersion++);
        One("clientAiLockedMobs",x=>x[0].LockedCount++);One("clientAiLockedMobs",x=>x[0].LockedVersion++);
        One("clientActiveNetworkAttackMobs",x=>x[0].ActiveCount++);One("clientActiveNetworkAttackMobs",x=>x[0].ActiveVersion++);
        One("clientNetworkAttackStartFrame",x=>x[0].StartCount++);One("clientNetworkAttackStartFrame",x=>x[0].StartVersion++);
        One("clientBossSkillCallbackLeaseMobs",x=>x[0].LeaseCount++);One("clientBossSkillCallbackLeaseMobs",x=>x[0].LeaseVersion++);
        One("MobToId",x=>x[0].MobToIdCount++);One("MobToId",x=>x[0].MobToIdVersion++);
        One("s_trackedMobValidationPending",x=>x[0].Pending=true);
        One("levelIdentity",x=>x[0].Ready=false);One("levelIdentity",x=>x[0].Token=2);
        One("currentLevel",x=>x[0].Current=new object());One("currentLevel",x=>x[0].Current=null);
        One("selfIndex",x=>x[0].SelfIndex=0);One("selfIndex",x=>x[0].SelfAt=new object());
        One("selfLocked",x=>x[0].SelfLocked=false);One("selfActive",x=>x[0].SelfActive=true);
        One("aTarget",x=>x[0].Target=new object());One("aTarget",x=>x[0].TargetRead=false);
        var two=Base();two.TrackedCount++;two.Target=o1;var d2=R.Diff(Base(),two);
        Check(d2=="trackedMobs,aTarget","diff lists several fields in order",()=>d2);
    }

    // The facts about BCL _version the snapshot relies on, on this runtime (.NET of pwsh 7; the game runs .NET 10 too).
    static void Versions()
    {
        var oa=new object();var ob=new object();
        var gl=R.VersionGetter<List<object>>();var l=new List<object>();int v0=gl(l);
        l.Add(oa);Check(gl(l)!=v0,"List.Add bumps _version");v0=gl(l);
        _=l.Contains(oa);_=l[0];_=l.Count;Check(gl(l)==v0,"List reads keep _version");
        l[0]=ob;Check(gl(l)!=v0,"List indexer set bumps _version");
        var gd=R.VersionGetter<Dictionary<object,int>>();var d=new Dictionary<object,int>(ReferenceEqualityComparer.Instance);v0=gd(d);
        d[oa]=1;Check(gd(d)!=v0,"Dictionary insert bumps _version");v0=gd(d);
        _=d.TryGetValue(oa,out _);_=d.ContainsKey(ob);Check(gd(d)==v0,"Dictionary reads keep _version");
        d[oa]=2;bool overwrite=gd(d)!=v0;v0=gd(d);
        d.Remove(oa);bool dictRemove=gd(d)!=v0;Check(d.Count==0,"Dictionary.Remove changes Count");
        d.Remove(oa);d[oa]=3;v0=gd(d);d.Remove(oa);d[oa]=4;Check(d.Count==1&&gd(d)!=v0,"Dictionary remove + re-insert (same Count) bumps _version");
        var gh=R.VersionGetter<HashSet<object>>();var h=new HashSet<object>(ReferenceEqualityComparer.Instance);v0=gh(h);
        h.Add(oa);Check(gh(h)!=v0,"HashSet.Add of a new element bumps _version");v0=gh(h);
        Check(!h.Add(oa)&&gh(h)==v0,"HashSet.Add of a present element keeps _version (TryLock in S)");
        _=h.Contains(oa);_=h.Contains(ob);Check(gh(h)==v0,"HashSet.Contains keeps _version");
        Check(!h.Remove(ob)&&gh(h)==v0,"HashSet.Remove of an absent element keeps _version");
        h.Remove(oa);bool setRemove=gh(h)!=v0;Check(h.Count==0,"HashSet.Remove changes Count");
        h.Add(ob);v0=gh(h);h.Remove(ob);h.Add(oa);Check(h.Count==1&&gh(h)!=v0,"HashSet remove + add (same Count) bumps _version");
        var gs=R.VersionGetter<Dictionary<object,double>>();var sd=new Dictionary<object,double>();v0=gs(sd);sd[oa]=1;Check(gs(sd)!=v0,"Dictionary<,double> getter works");
        bool threw=false;try{R.VersionGetter<string>();}catch(InvalidOperationException){threw=true;}
        Check(threw,"a type without _version is refused (fail closed)");
        Console.WriteLine("OptClientChecks: runtime "+Environment.Version+": Dictionary overwrite bumps _version="+overwrite+", Dictionary.Remove bumps="+dictRemove+", HashSet.Remove bumps="+setRemove+" (Count covers removals)");
        // churn with unchanged Count in ONE collection (another mob, so the self fields stay equal) is named exactly
        var b=new FMob{Name="B"};var c=new FMob{Name="C"};var a=new FMob{Name="A"};
        World Fresh(){var w0=new World();w0.Tracked.Add(b);w0.Tracked.Add(a);w0.Indices[b]=0;w0.Indices[a]=1;w0.Locked.Add(b);w0.Active.Add(b);w0.Lease.Add(b);w0.Start[b]=1;w0.MobToId[b]=1;return w0;}
        void Churn(string name,Action<World> change)
        {
            var w0=Fresh();var s0=StateOf(w0);OptClientSnapshot x0=default,y0=default;
            lock(w0.Sync)s0.TakeLocked(a,false,true,1,null,ref x0);change(w0);lock(w0.Sync)s0.TakeLocked(a,false,true,1,null,ref y0);
            var d0=R.Diff(x0,y0);Check(d0==name,"same-count churn is seen in exactly "+name,()=>d0??"null");
        }
        Churn("trackedMobs",w0=>w0.Tracked[0]=c);
        Churn("trackedMobIndices",w0=>{w0.Indices.Remove(b);w0.Indices[c]=0;});
        Churn("clientAiLockedMobs",w0=>{w0.Locked.Remove(b);w0.Locked.Add(c);});
        Churn("clientActiveNetworkAttackMobs",w0=>{w0.Active.Remove(b);w0.Active.Add(c);});
        Churn("clientNetworkAttackStartFrame",w0=>{w0.Start.Remove(b);w0.Start[c]=1;});
        Churn("clientBossSkillCallbackLeaseMobs",w0=>{w0.Lease.Remove(b);w0.Lease.Add(c);});
        Churn("MobToId",w0=>{w0.MobToId.Remove(b);w0.MobToId[c]=1;});
        var w=Fresh();var s=StateOf(w);OptClientSnapshot x=default,y=default;
        lock(w.Sync)s.TakeLocked(a,false,true,1,null,ref x);
        w.Locked.Add(a);w.Active.Add(a);
        lock(w.Sync)s.TakeLocked(a,true,false,7,b,ref y);
        Check(x.SelfIndex==1&&ReferenceEquals(x.SelfAt,a),"self index and the mob at it read from the snapshot");
        Check(y.SelfLocked&&!x.SelfLocked&&y.SelfActive&&!x.SelfActive,"self membership read from the snapshot");
        Check(y.Pending&&!x.Pending&&!y.Ready&&x.Ready&&y.Token==7&&x.Token==1&&ReferenceEquals(y.Current,b)&&x.Current==null,"pending / identity / current copied into the snapshot");
        Check(x.TrackedCount==2&&x.IndicesCount==2&&x.LockedCount==1&&x.ActiveCount==1&&x.LeaseCount==1&&x.StartCount==1&&x.MobToIdCount==1&&y.LockedCount==2&&y.ActiveCount==2,"counts copied into the snapshot");
        OptClientSnapshot z=default;lock(w.Sync)s.TakeLocked(c,false,true,1,null,ref z);
        Check(z.SelfIndex==int.MinValue&&z.SelfAt==null&&!z.SelfLocked,"untracked mob: no index");
        w.Indices[c]=9;lock(w.Sync)s.TakeLocked(c,false,true,1,null,ref z);
        Check(z.SelfIndex==9&&z.SelfAt==null,"out-of-range index: index kept, no mob");
        bool nullThrew=false;try{new OptClientState<FMob>(w.Sync,null,w.Indices,w.Locked,w.Active,w.Start,w.Lease,w.MobToId);}catch(ArgumentNullException){nullThrew=true;}
        Check(nullThrew,"state refuses a missing collection");
    }

    static void Guard()
    {
        R.PatchFact P(R.PatchKind k,string owner,string method,string type,bool own,int prio=400)=>new(k,owner,method,type,own,prio);
        const R.PatchKind Pre=R.PatchKind.Prefix,Post=R.PatchKind.Postfix,Tr=R.PatchKind.Transpiler,Fin=R.PatchKind.Finalizer,ILm=R.PatchKind.ILManipulator;
        const string Me=R.ClientOwner,HostId=R.HostOwner;
        const string Hook="MobsSynchronization.Hook_Mob_preUpdate",Sync="MobsSynchronization.IsSyncMob",Hostile="MobsSynchronization.IsMobHostileToPlayers",
            Lock="MobsSynchronization.TryLockClientMobAiAuthority",LevelM="MobsSynchronization.DoesLevelMatchCurrentIdentityLocked",Hp="MultiplayerSettingsData.get_MobsHpMultiplier";
        var ownPre=P(Pre,Me,"BeforePreUpdate","OptClient",true,0);
        var ownFin=P(Fin,Me,"AfterPreUpdate","OptClient",true);
        string G(R.GuardTarget t,string m,bool expectOwn,params R.PatchFact[] ps)=>R.GuardViolation(t,m,ps,expectOwn);
        const R.GuardTarget H=R.GuardTarget.Hook,Mi=R.GuardTarget.Mirrored,Lm=R.GuardTarget.LevelMatch;
        // the hook
        Check(G(H,Hook,true,ownPre,ownFin)==null,"guard: hook with only ours");
        Check(G(H,Hook,false)==null,"guard: before install, nothing on the hook");
        Check(G(H,Hook,false,ownPre)!=null,"guard: before install, ours already there");
        Check(G(H,Hook,true,ownPre)!=null&&G(H,Hook,true,ownFin)!=null,"guard: hook missing our prefix or finalizer");
        Check(G(H,Hook,true,ownPre,ownPre,ownFin)!=null,"guard: our prefix twice");
        Check(G(H,Hook,true,ownPre,ownFin,P(Post,Me,"X","OptClient",true))!=null,"guard: unexpected own postfix");
        Check(G(H,Hook,true,ownPre,ownFin,P(Pre,"other.owner","BeforePreUpdate","OptClient",true,800))!=null,"guard: an OptClient method under another owner is foreign");
        Check(G(H,Hook,true,P(Pre,Me,"BeforePreUpdate","OptClient",false,0),ownFin)!=null,"guard: an 'OptClient' type from another assembly is foreign");
        Check(G(H,Hook,true,P(Pre,"test.other","BeforePreUpdate","OptClient",true,0),P(Fin,"test.other","AfterPreUpdate","OptClient",true))!=null,"guard: our methods patched under another owner are not ours");
        foreach(var k in new[]{Pre,Post,Tr,Fin,ILm})Check(G(H,Hook,true,ownPre,ownFin,P(k,"other","X","Other",false,800))!=null,"guard: foreign "+k+" on the hook");
        Check(G(H,Hook,true,ownPre,ownFin,P(Pre,HostId,"BeforeSyncMob","OptHost",true,800))!=null&&G(H,Hook,true,ownPre,ownFin,P(Post,HostId,"AfterX","OptHost",true))!=null,"guard: host part on the hook is foreign");
        // the host part on skipped methods: exactly A1's two prefixes on their own targets (review finding 3)
        var hostSync=P(Pre,HostId,"BeforeSyncMob","OptHost",true,0);var hostHostile=P(Pre,HostId,"BeforeHostile","OptHost",true,0);
        Check(G(Mi,Sync,true,hostSync)==null&&G(Mi,Hostile,true,hostHostile)==null,"guard: host A1 prefixes allowed on their targets");
        Check(G(Mi,Sync,true,hostHostile)!=null&&G(Mi,Hostile,true,hostSync)!=null&&G(Mi,Lock,true,hostSync)!=null,"guard: host A1 prefix on another target refused");
        foreach(var k in new[]{Post,Tr,Fin,ILm})Check(G(Mi,Sync,true,P(k,HostId,"BeforeSyncMob","OptHost",true))!=null,"guard: host "+k+" on a skipped method refused");
        Check(G(Mi,Lock,true,P(Post,HostId,"AfterLock","OptHost",true))!=null&&G(Mi,Lock,true,P(Tr,HostId,"TranspileLock","OptHost",true))!=null,"guard: host postfix / transpiler with writes on a skipped method refused");
        Check(G(Mi,Sync,true,P(Pre,HostId,"OtherPrefix","OptHost",true))!=null,"guard: another host prefix refused");
        Check(G(Mi,Sync,true,P(Pre,"other.owner","BeforeSyncMob","OptHost",true))!=null,"guard: host prefix under another owner refused");
        Check(G(Mi,Sync,true,P(Pre,HostId,"BeforeSyncMob","OptHost",false))!=null,"guard: 'OptHost' from another assembly refused");
        Check(G(Mi,Sync,true,P(Pre,HostId,"BeforeSyncMob","OptHostMobs",true))!=null,"guard: another own type name refused");
        Check(G(Mi,Sync,true,hostSync,hostSync)!=null,"guard: host prefix twice refused");
        Check(R.HostAllowed.Length==2,"guard: exactly two allowed host patches");
        // other patches on skipped methods
        Check(G(Mi,Sync,true)==null&&G(Mi,Hp,true)==null,"guard: skipped method unpatched");
        Check(G(Mi,Hp,true,P(Post,"later.balance","ScaleHp","Balance",false))!=null,"guard: a postfix on a settings helper refused (review finding 2)");
        Check(G(Mi,Lock,true,P(Post,"x","Y","Z",false))!=null,"guard: foreign postfix on a skipped method");
        Check(G(Mi,Lock,true,ownPre)!=null,"guard: own client patch on a skipped method");
        Check(G(Mi,Sync,true,P(Pre,R.CsfOwner,R.CsfLevelPrefix,"CoopSyncFixes",false))!=null,"guard: CSF identity prefix only allowed on DoesLevelMatch");
        // DoesLevelMatchCurrentIdentityLocked
        var csf=P(Pre,R.CsfOwner,R.CsfLevelPrefix,"CoopSyncFixes",false);
        Check(G(Lm,LevelM,true,csf)==null,"guard: CSF MatchTrackedNativeLevel allowed on DoesLevelMatch");
        Check(G(Lm,LevelM,true,csf,csf)!=null,"guard: two CSF identity prefixes");
        Check(G(Lm,LevelM,true,P(Post,R.CsfOwner,R.CsfLevelPrefix,"CoopSyncFixes",false))!=null,"guard: CSF postfix of that name");
        Check(G(Lm,LevelM,true,P(Pre,R.CsfOwner,"Other","CoopSyncFixes",false))!=null,"guard: other CSF prefix on DoesLevelMatch");
        Check(G(Lm,LevelM,true,P(Pre,"other.owner",R.CsfLevelPrefix,"CoopSyncFixes",false))!=null,"guard: other owner with CSF's method name");
        Check(G(Lm,LevelM,true,P(Pre,R.CsfOwner,R.CsfLevelPrefix+"(unpinned body)","CoopSyncFixes",false))!=null,"guard: CSF's name with another body");
        Check(G(Lm,LevelM,true,csf,P(Pre,HostId,"BeforeSyncMob","OptHost",true))!=null,"guard: host patch on DoesLevelMatch refused");
    }

    static void Stats()
    {
        int nc=(int)R.Counter.Count,nr=(int)R.Reason.Count;
        var c=new long[nc];var prev=new long[nc];var r=new long[nr];var rp=new long[nr];
        c[(int)R.Counter.Calls]=1000;prev[(int)R.Counter.Calls]=400;c[(int)R.Counter.Hits]=500;prev[(int)R.Counter.Hits]=100;
        c[(int)R.Counter.FastTimed]=4;c[(int)R.Counter.FastTicks]=8000;c[(int)R.Counter.FastBytes]=40;c[(int)R.Counter.WarmWait]=3;
        c[(int)R.Counter.Mismatches]=0;c[(int)R.Counter.Samples]=77;r[(int)R.Reason.Skill]=9;rp[(int)R.Reason.Skill]=2;
        var line=R.StatsLine(5.0,c,prev,r,rp,10_000_000,true,null);
        Check(line.StartsWith("client window=5.0s calls=600 hits=400 samples=77 declines=notClient:0,settings:0",StringComparison.Ordinal),"stats: window counts",()=>line);
        Check(line.Contains("skill:7")&&line.Contains("attack:0"),"stats: decline reasons per window",()=>line);
        Check(line.Contains("fastUs=200.00")&&line.Contains("fastB=10"),"stats: timing average (ticks at 10 MHz)",()=>line);
        Check(line.Contains("origModUs=-")&&line.Contains("declineUs=-"),"stats: no samples -> '-'",()=>line);
        Check(line.Contains("| total calls=1000 hits=500 samples=77 ok=0 mismatches=0")&&line.Contains("warmWait=3")&&line.EndsWith("fastPath=on",StringComparison.Ordinal),"stats: totals and state",()=>line);
        var off=R.StatsLine(5,c,null,r,null,10_000_000,false,"shadow mismatch");
        Check(off.Contains("calls=1000 hits=500")&&off.EndsWith("fastPath=off(shadow mismatch)",StringComparison.Ordinal),"stats: first window and off state",()=>off);
        Check(!line.Contains("{")&&!line.Contains("}"),"stats: no template braces");
    }

    // The emitted orig stubs (the game runs them on dc.en.Hook_Mob.orig_preUpdate, bind-check.ps1 checks that type).
    sealed class StubTarget{public int N;public FMob Last;public void Run(FMob m){N++;Last=m;}public void Wrong(string s){}public static void Static(FMob m){}public int Ret(FMob m)=>0;}
    static void Stubs()
    {
        var inv=R.Invoker<FMob>(typeof(FakeOrig));
        var t=new StubTarget();FakeOrig d=t.Run;var m=new FMob{Name="m"};
        inv(d,m);Check(t.N==1&&ReferenceEquals(t.Last,m),"invoker: orig.Invoke(mob) once");
        bool cast=false;try{inv(new Action<FMob>(t.Run),m);}catch(InvalidCastException){cast=true;}
        Check(cast&&t.N==1,"invoker: another delegate type is refused (castclass)");
        var bind=R.Binder<StubTarget,FMob>(typeof(FakeOrig),typeof(StubTarget).GetMethod("Run"));
        var bound=bind(t);
        Check(bound is FakeOrig f&&ReferenceEquals(f.Target,t),"binder: an orig-typed delegate bound to the target");
        ((FakeOrig)bound)(m);Check(t.N==2,"binder: invoking it runs target.Run");
        bool Throws(Action x){try{x();return false;}catch(InvalidOperationException){return true;}}
        Check(Throws(()=>R.Invoker<FMob>(typeof(Action<string>)))&&Throws(()=>R.Invoker<FMob>(typeof(string)))&&Throws(()=>R.Invoker<FMob>(null))&&Throws(()=>R.Invoker<FMob>(typeof(Func<FMob,bool>)))&&Throws(()=>R.Invoker<FMob>(typeof(Action<FMob,FMob>))),
            "invoker: wrong orig types refused");
        Check(Throws(()=>R.Binder<StubTarget,FMob>(typeof(FakeOrig),typeof(StubTarget).GetMethod("Wrong")))&&Throws(()=>R.Binder<StubTarget,FMob>(typeof(FakeOrig),typeof(StubTarget).GetMethod("Static")))&&
              Throws(()=>R.Binder<StubTarget,FMob>(typeof(FakeOrig),typeof(StubTarget).GetMethod("Ret")))&&Throws(()=>R.Binder<StubTarget,FMob>(typeof(FakeOrig),null))&&
              Throws(()=>R.Binder<StubTarget,FMob>(typeof(FakeOrig),typeof(OrigRec).GetMethod("Run"))),"binder: wrong probe methods refused");
    }
}
