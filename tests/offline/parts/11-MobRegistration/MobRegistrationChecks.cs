using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Entity = dc.Entity;
using dc.en;
using dc.pr;
using HarmonyLib;
using Type = System.Type;

// Executes original pinned registry methods. Native leaf reads/creation are
// explicitly simulated; no Hashlink VM, game process, socket or native mutation.
public static class MobRegistrationChecks
{
    const BindingFlags S=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic,I=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    static readonly Type M=typeof(NetNode).Assembly.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization",true);
    static readonly Dictionary<Mob,Data> DataByMob=new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<string,bool> Checks=new();
    static readonly Dictionary<string,string> Errors=new();
    static readonly HashSet<string> Repair=new();
    static readonly List<string> NativeSeams=new();
    static NetNode Node;
    static Level Level;
    static int NextPointer,Created;
    static bool IdentityReady=true,ForcedLookup,ForcedResult;
    static int ForcedId;
    sealed class Data {public int Pointer;public string Type;public double X,Y;public bool Dead=false;}
    static object Gate=>Field("Sync");
    static IDictionary Forward=>(IDictionary)Field("IdToMob");
    static IDictionary Reverse=>(IDictionary)Field("MobToId");
    static IDictionary Indices=>(IDictionary)Field("trackedMobIndices");
    static IList Tracked=>(IList)Field("trackedMobs");
    static object Field(string name)=>M.GetField(name,S).GetValue(null);
    static void Set(string name,object value)=>M.GetField(name,S).SetValue(null,value);
    static object Call(string name,params object[] args)=>M.GetMethod(name,S).Invoke(null,args);
    static void Need(bool value,string message){if(!value)throw new InvalidOperationException(message);}
    static void Check(string name,Action action,bool repair=false)
    {if(repair)Repair.Add(name);try{Reset();action();Checks[name]=true;}catch(Exception e){Checks[name]=false;Errors[name]=e.ToString();}}
    static void Leaf(Harmony h,MethodInfo target,string prefix)
    {if(target==null)throw new MissingMethodException(prefix);h.Patch(target,prefix:new HarmonyMethod(typeof(MobRegistrationChecks).GetMethod(prefix,S)));NativeSeams.Add(target.DeclaringType.FullName+"."+target.Name);}
    static void Leaf(Harmony h,string target,string prefix)=>Leaf(h,M.GetMethod(target,S),prefix);
    static bool SyncMob(Mob __0,ref bool __result){__result=__0!=null && DataByMob.ContainsKey(__0);return false;}
    static bool Same(Mob __0,Mob __1,ref bool __result){__result=__0!=null && __1!=null && DataByMob[__0].Pointer==DataByMob[__1].Pointer;return false;}
    static bool LevelGetter(ref Level __result){__result=Level;return false;}
    static bool Destroyed(Entity __instance,ref bool __result){__result=__instance is Mob m && DataByMob[m].Dead;return false;}
    static bool Ready(ref bool __result){__result=IdentityReady;return false;}
    static bool GetNet(ref NetNode __result){__result=Node;return false;}
    static bool X(Entity __0,ref double __result){__result=DataByMob[(Mob)__0].X;return false;}
    static bool Y(Entity __0,ref double __result){__result=DataByMob[(Mob)__0].Y;return false;}
    static bool Cells(Mob __0,ref int __1,ref int __2){__1=(int)Math.Floor(DataByMob[__0].X/24);__2=(int)Math.Floor(DataByMob[__0].Y/24);return false;}
    static bool Match(Mob __0,string __1,ref bool __result){__result=DataByMob[__0].Type==__1;return false;}
    static bool TypeName(Mob __0,ref string __result){__result=DataByMob[__0].Type;return false;}
    static bool NotAlias(ref bool __result){__result=false;return false;}
    static bool Noop()=>false;
    static bool NoAssert(ref bool __result){__result=false;return false;}
    static bool Create(string __0,double __1,double __2,ref Mob __result){Created++;__result=Mob(__0,__1,__2);return false;}
    static bool OverrideLookup(ref int __1,ref bool __result){if(!ForcedLookup)return true;__1=ForcedId;__result=ForcedResult;return false;}
    static void InstallNativeLeaves()
    {
        var h=new Harmony("Fixture.Registry.NativeLeaves");
        Leaf(h,"IsSyncMob",nameof(SyncMob));Leaf(h,"AreLikelySameNativeMobProxy",nameof(Same));
        Leaf(h,typeof(Entity).GetProperty("_level",I).GetMethod,nameof(LevelGetter));
        Leaf(h,typeof(Entity).GetProperty("destroyed",I).GetMethod,nameof(Destroyed));
        Leaf(h,"IsLevelIdentityReadyLocked",nameof(Ready));Leaf(h,"DoesLevelMatchCurrentIdentityLocked",nameof(Ready));
        Leaf(h,typeof(NetNode).Assembly.GetType("DeadCellsMultiplayerMod.LobbySession",true).GetProperty("NetRef",S).GetMethod,nameof(GetNet));
        Leaf(h,"GetWorldX",nameof(X));Leaf(h,"GetWorldY",nameof(Y));Leaf(h,"GetMobWorldCells",nameof(Cells));
        Leaf(h,"DoesMobMatchStateType",nameof(Match));Leaf(h,"BuildMobStateTypeSignature",nameof(TypeName));
        Leaf(h,"TryAttachAliasToMappedNativeProxyLocked",nameof(NotAlias));Leaf(h,"StampHostBossNetIdLocked",nameof(Noop));
        Leaf(h,"TryCreateClientMobReplica",nameof(Create));
        var trace=typeof(NetNode).Assembly.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncTrace",true);
        Leaf(h,trace.GetProperty("AssertEnabled",S).GetMethod,nameof(NoAssert));
        // Only dedicated adversarial checks enable this; normal reproduction uses
        // the original TryGetMobSyncId and real Dictionary.TryGetValue miss.
        h.Patch(M.GetMethod("TryGetMobSyncId",S),prefix:new HarmonyMethod(typeof(MobRegistrationChecks).GetMethod(nameof(OverrideLookup),S)));
    }
    static NetNode Receiver(NetRole role)
    {
        var n=(NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
        typeof(NetNode).GetField("_sync",I).SetValue(n,new object());
        typeof(NetNode).GetField("_role",I).SetValue(n,role);
        var pending=typeof(NetNode).GetField("_pendingMobRegistry",I);
        pending.SetValue(n,Activator.CreateInstance(pending.FieldType,I,null,new object[]{8192},null));return n;
    }
    static Mob Mob(string type="Archer",double x=1200,double y=792,int pointer=0)
    {var m=(Mob)RuntimeHelpers.GetUninitializedObject(typeof(Mob));DataByMob.Add(m,new Data{Pointer=pointer==0?++NextPointer:pointer,Type=type,X=x,Y=y});return m;}
    static void Reset()
    {
        lock(Gate)Call("ResetMobTrackingStateLocked");
        DataByMob.Clear();Created=0;IdentityReady=true;ForcedLookup=false;ForcedResult=false;ForcedId=0;
        Node=Receiver(NetRole.Client);Set("s_levelIdentityGeneration",4);Set("s_levelIdentityToken",990752799);Set("s_levelIdentityReady",true);Set("currentLevel",Level);
    }
    static int Add(Mob mob){lock(Gate)return (int)Call("AddTrackedMobLocked",mob);}
    static void Ensure(Mob mob)=>Call("EnsureMobTracked",mob);
    static bool Lookup(Mob mob,out int id){var args=new object[]{mob,-1};bool r=(bool)Call("TryGetMobSyncId",args);id=(int)args[1];return r;}
    static void Registry(string entries,int generation=990752799)
    {
        var args=new object[]{"MOBREG|"+generation+"|"+entries,(int?)1,false,null};
        Need((bool)typeof(NetNode).GetMethod("TryHandleMobTrafficLineCore",I).Invoke(Node,args),"Original MOBREG dispatcher did not handle packet");
        Call("ConsumeIncomingMobRegistry",Node);
    }
    static void Bound(Mob mob,int id){Need(Forward.Contains(id)&&ReferenceEquals(Forward[id],mob)&&Reverse.Contains(mob)&&(int)Reverse[mob]==id,"Host ID did not bind original native candidate");}
    public static Action<string>? Install;public static object Run(string mode)// M1 B6b (derived): Install = the bound driver's install
    {
        Level=(Level)RuntimeHelpers.GetUninitializedObject(typeof(Level));InstallNativeLeaves();
        Install?.Invoke(mode);// M1 B6b (derived): where Alpha2 called MobRegistrationPatch.Install() (modes fixed and disabled), the bound driver installs the module through ModuleHost.InstallForTest, or switches it off (baseline: TC_MOB_REGISTRATION_DISABLE, so nothing is installed, as Alpha2's baseline installed nothing)
        Check("exact-mode",()=>Need(mode=="baseline"?!MobRegistrationPatch.Ready:MobRegistrationPatch.Ready&&MobRegistrationPatch.Disabled==(mode=="disabled"),"Wrong patch mode"));
        Check("actual-failed-lookup-writes-zero",()=>{var m=Mob();Need(!Lookup(m,out var id)&&id==0,"Pinned original false/out0 changed");});
        Check("failed-lookup-retains-tracked-candidate",()=>{var m=Mob();Need(Add(m)==0&&Tracked.Count==1&&ReferenceEquals(Tracked[0],m)&&(int)Indices[m]==0,"Lost local native candidate");});
        Check("actual-preupdate-ensure-entry-keeps-unbound-candidate",()=>{var m=Mob();Ensure(m);Need(Tracked.Count==1&&ReferenceEquals(Tracked[0],m)&&!Forward.Contains(0)&&!Reverse.Contains(m),"Ensure entry created zero or lost candidate");},true);
        Check("failed-lookup-never-commits-id-zero",()=>{var m=Mob();Add(m);Need(!Forward.Contains(0)&&!Reverse.Contains(m),"False lookup committed reciprocal ID0");},true);
        Check("several-failed-lookups-never-overwrite-zero-or-orphan",()=>{var a=Mob("Archer",100,100);var b=Mob("Zombie",400,100);var c=Mob("Bat",700,100);Add(a);Add(b);Add(c);Need(Tracked.Count==3&&Forward.Count==0&&Reverse.Count==0,"Nonpositive shared mapping/orphan");},true);
        Check("actual-parser-consumer-binds-natural-candidate",()=>{var m=Mob();Add(m);Registry("143,Archer,1200,792");Bound(m,143);Need(Created==0&&Tracked.Count==1,"Created replica for existing candidate");},true);
        Check("two-runtime-births-bind-separate-native-candidates",()=>{var a=Mob("Archer",1200,792);var b=Mob("Zombie",2400,792);Add(a);Add(b);Registry("143,Archer,1200,792;144,Zombie,2400,792");Bound(a,143);Bound(b,144);Need(Created==0&&Forward.Count==2&&Reverse.Count==2,"Birth mapping not bijective");},true);
        Check("canonical-native-alias-keeps-one-tracked-entry",()=>{var a=Mob();var alias=Mob(pointer:DataByMob[a].Pointer);Add(a);Need(Add(alias)==0&&Tracked.Count==1&&!Reverse.Contains(alias),"Transient wrapper became extra tracked entry");});
        Check("bound-native-alias-keeps-positive-canonical",()=>{var a=Mob();Reverse[a]=91;Forward[91]=a;Add(a);var alias=Mob(pointer:DataByMob[a].Pointer);Need(Add(alias)==0&&Tracked.Count==1&&ReferenceEquals(Forward[91],a),"Alias displaced positive identity");});
        Check("host-runtime-allocation-remains-positive",()=>{Node=Receiver(NetRole.Host);Set("nextRuntimeSyncId",143);var m=Mob();Add(m);Bound(m,143);Need((int)Field("nextRuntimeSyncId")==144&&Tracked.Count==1,"Host allocator changed");});
        Check("host-nonpositive-counter-is-originally-clamped",()=>{Node=Receiver(NetRole.Host);Set("nextRuntimeSyncId",0);var m=Mob();Add(m);Bound(m,1);});
        Check("lookup-success-positive-commit-preserved",()=>{var m=Mob();Reverse[m]=151;Need(Add(m)==0,"Positive mapping failed to track");Bound(m,151);});
        Check("lookup-false-positive-out-cannot-commit",()=>{ForcedLookup=true;ForcedResult=false;ForcedId=81;var m=Mob();Add(m);Need(Tracked.Count==1&&!Forward.Contains(81)&&!Reverse.Contains(m),"Ignored false return");},true);
        Check("lookup-success-zero-cannot-create-new-commit",()=>{ForcedLookup=true;ForcedResult=true;ForcedId=0;var m=Mob();Add(m);Need(Tracked.Count==1&&!Forward.Contains(0)&&!Reverse.Contains(m),"Nonpositive ID committed");},true);
        Check("lookup-false-negative-original-rejection",()=>{ForcedLookup=true;ForcedResult=false;ForcedId=-1;var m=Mob();Need(Add(m)==-1&&Tracked.Count==0&&Forward.Count==0,"Changed negative admission behavior");});
        Check("null-original-rejection",()=>Need(Add(null)==-1&&Tracked.Count==0,"Null added"));
        Check("non-sync-mob-original-rejection",()=>{var m=(Mob)RuntimeHelpers.GetUninitializedObject(typeof(Mob));Need(Add(m)==-1&&Tracked.Count==0,"Non-sync mob added");});
        Check("ensure-defers-unready-level",()=>{IdentityReady=false;Ensure(Mob());Need(Tracked.Count==0&&Forward.Count==0,"Unready level admitted by Ensure");});
        Check("existing-positive-idempotent-add",()=>{var m=Mob();Reverse[m]=22;Forward[22]=m;Add(m);Add(m);Bound(m,22);Need(Tracked.Count==1,"Duplicate repeated tracked entry");});
        Check("consumer-rejects-nonpositive-network-ids",()=>{Registry("0,Archer,1200,792;-1,Archer,1200,792");Need(Forward.Count==0&&Created==0,"Invalid network ID accepted");});
        Check("consumer-rejects-wrong-generation",()=>{Registry("143,Archer,1200,792",990752798);Need(Forward.Count==0&&Created==0,"Stale generation accepted");});
        Check("malformed-registry-stays-empty",()=>{Registry("bad");Need(Forward.Count==0&&Tracked.Count==0,"Malformed entry created identity");});
        Check("repeated-host-registry-remains-idempotent",()=>{var m=Mob();Reverse[m]=143;Forward[143]=m;Add(m);Registry("143,Archer,1200,792");Registry("143,Archer,1200,792");Bound(m,143);Need(Created==0&&Tracked.Count==1,"Registry repeat duplicated candidate");});
        Check("wrong-type-cannot-steal-positive-candidate",()=>{var m=Mob("Zombie");Reverse[m]=77;Forward[77]=m;Add(m);Registry("143,Archer,1200,792");Bound(m,77);Need(Created==1&&!ReferenceEquals(Forward[143],m),"Type guard bypassed");});
        Check("same-type-cannot-steal-existing-positive-id",()=>{var m=Mob();Reverse[m]=77;Forward[77]=m;Add(m);Registry("143,Archer,1200,792");Bound(m,77);Need(!Forward.Contains(143),"Original duplicate guard stole an existing ID");});
        Check("reserved-candidate-is-not-claimed",()=>{var m=Mob();Add(m);var args=new object[]{143,"Archer",1200d,792d,new HashSet<Mob>(ReferenceEqualityComparer.Instance){m},null,false};var method=M.GetMethods(S).Single(v=>v.Name=="TryBindUnboundMobByTypeAndSpawnLocked"&&v.GetParameters().Length==7);bool bound;lock(Gate)bound=(bool)method.Invoke(null,args);Need(!bound&&!Forward.Contains(143),"Reservation bypassed");});
        Check("destroyed-native-candidate-is-not-rebound",()=>{var m=Mob();Add(m);DataByMob[m].Dead=true;Registry("143,Archer,1200,792");Need(!ReferenceEquals(Forward[143],m),"Destroyed native candidate rebound");});
        Check("cold-start-only-no-scrub-of-preexisting-zero",()=>{var m=Mob();Reverse[m]=0;Forward[0]=m;Tracked.Add(m);Indices[m]=0;Need(Add(m)==0&&ReferenceEquals(Forward[0],m)&&(int)Reverse[m]==0,"Unexpected live corruption migration");});
        Check("original-reset-clears-injected-old-zero-mappings",()=>{var m=Mob();Reverse[m]=0;Forward[0]=m;Tracked.Add(m);Indices[m]=0;lock(Gate)Call("ResetMobTrackingStateLocked");Need(Forward.Count==0&&Reverse.Count==0&&Tracked.Count==0&&Indices.Count==0,"Room reset leaked old zero state");});
        Check("fresh-generation-does-not-reuse-old-native-candidate",()=>{var old=Mob();Add(old);lock(Gate)Call("ResetMobTrackingStateLocked");Set("s_levelIdentityGeneration",5);Set("s_levelIdentityToken",990752800);Set("s_levelIdentityReady",true);Set("currentLevel",Level);var fresh=Mob();Add(fresh);Registry("143,Archer,1200,792",990752800);Bound(fresh,143);Need(!Tracked.Contains(old)&&!Reverse.Contains(old),"Stale incarnation reused");},true);
        Check("original-lock-serializes-many-local-births",()=>{var values=Enumerable.Range(0,24).Select(i=>Mob("Type"+i,i*1000,0)).ToArray();Parallel.ForEach(values,m=>Add(m));Need(Tracked.Count==24&&Indices.Count==24,"Lost original lock/index entries");});
        var failed=Checks.Where(p=>!p.Value).Select(p=>p.Key).ToArray();
        bool expectation=mode=="fixed"?failed.Length==0:failed.OrderBy(x=>x).SequenceEqual(Repair.OrderBy(x=>x));
        return new{mode,result=failed.Length==0?"PASS":"FAIL",controlExpectation=expectation?"PASS":"FAIL",checks=Checks,failed,errors=Errors,repairOracles=Repair,
            nativeLeaves=NativeSeams,actualOriginalMethods=new[]{"TryGetMobSyncId","AddTrackedMobLocked","EnsureMobTracked","FindTrackedMobIndexLocked","TryHandleMobTrafficLineCore","TryParseMobRegistryPayload","TryConsumeMobRegistry","ConsumeIncomingMobRegistry","TryBindUnboundMobByTypeAndSpawnLocked","TryRebindTrackedMobSyncIdLocked","ResetMobTrackingStateLocked"},
            suppressed=MobRegistrationPatch.SuppressedInvalidCommits,nativeExecuted=false};
    }
}
