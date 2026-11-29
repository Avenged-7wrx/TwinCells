using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.pr;
using dc.level;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using HarmonyLib;
using HaxeProxy.Runtime;
using Type=System.Type;

// Actual378 EnsureViewportTracksHero and preferred selector execute. Only native
// scalar getters/track are inert; no VM, sockets, game, account or save access.
public static class DeadCameraChecks
{
    const BindingFlags S=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic,I=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    static readonly Type P=typeof(DeadCameraPatch),D=typeof(DeadBase),M=typeof(ModEntry);
    static readonly Dictionary<object,Dictionary<string,object>> Values=new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<object,IntPtr> Pointers=new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<string,string> Names=new();
    static readonly Dictionary<string,bool> Checks=new();static readonly Dictionary<string,string> Errors=new();
    static readonly HashSet<string> Repair=new();static readonly List<string> Seams=new();
    static ModEntry Mod;static Hero Hero;static GhostKing Remote;static DeadBase Cine;static Level Level;static LevelMap Map;static Viewport View;static NetNode Net;
    static int Next,TrackCalls,ResolverCalls,DestroyCalls,DisposeCalls;static bool? LastImmediate;
    static bool DisposeSawClearedCine;
    static bool TrackFault,TrackAfterFault,TrackedReadFault,HeroReadFault,ResolverFault,ReviveDuringResolve,NetChangeDuringResolve;
    static T Obj<T>()where T:class{var o=(T)RuntimeHelpers.GetUninitializedObject(typeof(T));Values[o]=new();Pointers[o]=new IntPtr(++Next);return o;}
    static void V(object obj,string name,object value)=>Values[obj][name]=value;
    static T V<T>(object obj,string name)=>Values.TryGetValue(obj,out var d)&&d.TryGetValue(name,out var v)?(T)v:default;
    static void Need(bool value,string message){if(!value)throw new InvalidOperationException(message);}
    static dc.String Text(string s){var t=Obj<dc.String>();V(t,"text",s);return t;}
    static void F(object obj,string name,object value)=>obj.GetType().GetField(name,I).SetValue(obj,value);
    static bool Get<T>(object __instance,MethodBase __originalMethod,ref T __result)
    {
        string key=Names[__originalMethod.DeclaringType.FullName+"."+__originalMethod.Name];
        if(key=="tracked"&&TrackedReadFault)throw new InvalidOperationException("fixture tracked read");
        if(key=="destroyed"&&ReferenceEquals(__instance,Hero)&&HeroReadFault)throw new InvalidOperationException("fixture original hero read");
        __result=V<T>(__instance,key);return false;
    }
    static bool StringValue(object __instance,ref string __result){__result=V<string>(__instance,"text");return false;}
    static bool Ptr(HaxeProxyBase __0,ref IntPtr __result){__result=__0!=null&&Pointers.TryGetValue(__0,out var p)?p:IntPtr.Zero;return false;}
    static bool Track(Viewport __instance,Entity __0,bool? __1)
    {
        TrackCalls++;LastImmediate=__1;if(TrackFault)throw new InvalidOperationException("fixture original track before commit");
        V(__instance,"tracked",__0);if(TrackAfterFault)throw new InvalidOperationException("fixture original track after commit");return false;
    }
    static void BeforeResolve()
    {
        ResolverCalls++;if(ResolverFault)throw new InvalidOperationException("fixture resolver failure");
        if(ReviveDuringResolve)F(Mod,"_localFakeDead",false);
        if(NetChangeDuringResolve)ModEntry._net=Node(true);
    }
    static bool Destroy(dc.libs.Process __instance){DestroyCalls++;return false;}
    static bool Dispose(dc.libs.Process __instance)
    {
        DisposeCalls++;DisposeSawClearedCine=M.GetField("_localDeadCine",I).GetValue(Mod)==null;
        // Native disposal callback boundary only: invoke the unchanged managed
        // camera endpoint that actual DeadBase.onDispose reaches last. The VM's
        // other disposal/visibility/physics work is outside this managed test.
        D.GetMethod("EnsureViewportTracksHero",I).Invoke(__instance,new object[]{true});return false;
    }
    static void Leaf(Harmony h,MethodInfo method,string name)
    {Need(method!=null,"Missing leaf "+name);method=method.DeclaringType.GetMethod(method.Name,(method.IsStatic?S:I)|BindingFlags.DeclaredOnly,null,method.GetParameters().Select(p=>p.ParameterType).ToArray(),null);h.Patch(method,prefix:new HarmonyMethod(typeof(DeadCameraChecks).GetMethod(name,S)));Seams.Add(method.DeclaringType.FullName+"."+method.Name);}
    static void Property(Harmony h,Type type,string name)
    {
        var p=type.GetProperty(name,I)??throw new MissingMemberException(type.FullName,name);var reflected=p.GetMethod;
        var m=reflected.DeclaringType.GetMethod(reflected.Name,I|BindingFlags.DeclaredOnly,null,Type.EmptyTypes,null);string k=m.DeclaringType.FullName+"."+m.Name;
        if(Names.ContainsKey(k))return;Names[k]=name;h.Patch(m,prefix:new HarmonyMethod(typeof(DeadCameraChecks).GetMethod(nameof(Get),S).MakeGenericMethod(p.PropertyType)));Seams.Add(k);
    }
    static void Leaves()
    {
        var h=new Harmony("Fixture.DeadCamera.NativeLeaves");
        foreach(string n in new[]{"destroyed","_level"})Property(h,typeof(Entity),n);
        Property(h,typeof(DeadBase),"destroyed");Property(h,typeof(Level),"destroyed");Property(h,typeof(Level),"viewport");Property(h,typeof(Level),"map");Property(h,typeof(LevelMap),"id");Property(h,typeof(Viewport),"tracked");
        Leaf(h,typeof(dc.String).GetMethod("ToString",I,null,Type.EmptyTypes,null),nameof(StringValue));
        Leaf(h,typeof(Viewport).GetMethod("track",I,null,new[]{typeof(Entity),typeof(bool?)},null),nameof(Track));
        Leaf(h,P.GetMethod("Pointer",S),nameof(Ptr));
        Leaf(h,typeof(dc.libs.Process).GetMethod("destroy",I,null,Type.EmptyTypes,null),nameof(Destroy));
        Leaf(h,typeof(dc.libs.Process).GetMethod("disposeImmediately",I,null,Type.EmptyTypes,null),nameof(Dispose));
        Property(h,typeof(ModEntry),"Logger");
        h.Patch(M.GetMethod("ResolvePreferredCameraTarget",S),prefix:new HarmonyMethod(typeof(DeadCameraChecks).GetMethod(nameof(BeforeResolve),S)));
        Seams.Add("original resolver entry observer; original body retained except explicit fault/race controls");
    }
    static NetNode Node(bool host)
    {
        var n=(NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));F(n,"_role",host?NetRole.Host:NetRole.Client);F(n,"ID",host?1:2);
        F(n,host?"_listener":"_client",RuntimeHelpers.GetUninitializedObject(host?typeof(TcpListener):typeof(TcpClient)));
        F(n,"_sync",new object());F(n,"_clientsLock",new object());F(n,"_hasRemote",true);
        var field=typeof(NetNode).GetField("_clients",I);var clients=(IDictionary)Activator.CreateInstance(field.FieldType);clients.Add(2,null);field.SetValue(n,clients);return n;
    }
    static void Reset()
    {
        Values.Clear();Pointers.Clear();TrackCalls=ResolverCalls=DestroyCalls=DisposeCalls=0;DisposeSawClearedCine=false;LastImmediate=null;
        TrackFault=TrackAfterFault=TrackedReadFault=HeroReadFault=ResolverFault=ReviveDuringResolve=NetChangeDuringResolve=false;
        foreach(string n in new[]{"Selections","ReadFaults"})P.GetField(n,S).SetValue(null,0L);
        Mod=Obj<ModEntry>();Hero=Obj<Hero>();Remote=Obj<GhostKing>();Cine=Obj<DeadBase>();Level=Obj<Level>();Map=Obj<LevelMap>();View=Obj<Viewport>();Net=Node(true);
        M.GetField("<Instance>k__BackingField",S).SetValue(null,Mod);ModEntry.me=Hero;ModEntry._net=Net;ModEntry.clients=new[]{Remote,null,null};ModEntry.clientIds=new[]{2,0,0};
        F(Mod,"_localFakeDead",true);F(Mod,"_localDeadCine",Cine);F(Mod,"_spectatedRemoteCameraId",2);F(Mod,"_spectatedCameraOrderIndex",1);F(Cine,"_hero",Hero);F(Mod,"levelId","PrisonStart");
        F(Mod,"_netRole",NetRole.Host);V(Mod,"Logger",Serilog.Log.Logger);
        foreach(string name in new[]{"_remoteDowned","_pendingClientDisposeTicks"}){var field=M.GetField(name,I);field.SetValue(Mod,Activator.CreateInstance(field.FieldType));}
        V(Hero,"destroyed",false);V(Remote,"destroyed",false);V(Cine,"destroyed",false);V(Level,"destroyed",false);
        V(Hero,"_level",Level);V(Remote,"_level",Level);V(Level,"map",Map);V(Map,"id",Text("PrisonStart"));V(Level,"viewport",View);V(View,"tracked",Hero);
    }
    static void Original(bool immediate=false)=>D.GetMethod("EnsureViewportTracksHero",I).Invoke(Cine,new object[]{immediate});
    static void Check(string name,Action action,bool repair=false){if(repair)Repair.Add(name);try{Reset();action();Checks[name]=true;}catch(Exception e){Checks[name]=false;Errors[name]=e.GetBaseException().ToString();}}
    static void LocalPreserved(){V(View,"tracked",null);Original();Need(ReferenceEquals(V<Entity>(View,"tracked"),Hero)&&TrackCalls==1,"Original local fallback lost");}
    static void TranspilerShape(string mutant)
    {
        var method=D.GetMethod("EnsureViewportTracksHero",I);var dm=new DynamicMethod("camera_shape",typeof(void),new[]{typeof(DeadBase),typeof(bool)},typeof(DeadCameraChecks).Module,true);var il=dm.GetILGenerator();
        var code=PatchProcessor.GetOriginalInstructions(method,il);var field=D.GetField("_hero",I);var track=typeof(Viewport).GetMethod("track",I,null,new[]{typeof(Entity),typeof(bool?)},null);
        if(mutant=="missing-hero")code.First(i=>i.LoadsField(field)).opcode=OpCodes.Nop;
        if(mutant=="missing-track")code.First(i=>i.Calls(track)).opcode=OpCodes.Nop;
        if(mutant=="wrong-branch")code.First(i=>i.opcode==OpCodes.Beq||i.opcode==OpCodes.Beq_S).opcode=OpCodes.Bne_Un;
        int originalCount=code.Count,labels=code.Sum(i=>i.labels.Count),blocks=code.Sum(i=>i.blocks.Count);bool rejected=false;
        try
        {
            var updated=((IEnumerable<CodeInstruction>)P.GetMethod("ReplaceTarget",S).Invoke(null,new object[]{code,il})).ToList();
            Need(mutant==null,"Unknown original shape accepted");
            Need(updated.Count==originalCount+5&&updated.Sum(i=>i.labels.Count)==labels&&updated.Sum(i=>i.blocks.Count)==blocks,"Original labels/EH boundaries changed");
            Need(updated.Count(i=>i.Calls(track))==1&&updated.Count(i=>i.LoadsField(field))==4,"Track call duplicated or first3 hero reads lost");
        }
        catch(TargetInvocationException e){if(e.InnerException is InvalidOperationException)rejected=true;else throw;}
        Need(mutant==null?!rejected:rejected,"Transpiler fail-closed result changed");
    }
    public static Action<string>? Install;public static object Run(string mode)// M1 B5a (derived): Install = the bound driver's install
    {
        Leaves();Install?.Invoke(mode);// M1 B5a (derived): where Alpha2 called DeadCameraPatch.Install() (after the leaves: Harmony compiles the patched target at install, so the leaves must be in place first), the bound driver installs the module through ModuleHost.InstallForTest (fixed) or switches it off (baseline: TC_DEAD_CAMERA_DISABLE, disabled: the alias COOP_SYNC_DISABLE_DEAD_CAMERA)
        Check("actual-original-camera-prefers-selected-remote",()=>{Original();Need(ReferenceEquals(V<Entity>(View,"tracked"),Remote)&&TrackCalls==1&&LastImmediate==false,"Local dead hero still wins");Need(ResolverCalls==1,"Preferred selector must run exactly once");},true);
        Check("already-remote-no-local-bounce-or-second-track",()=>{V(View,"tracked",Remote);Original();Need(ReferenceEquals(V<Entity>(View,"tracked"),Remote)&&TrackCalls==0,"Original rewrote selected remote to corpse");},true);
        Check("immediate-flag-forwarded-to-original-native-track",()=>{Original(true);Need(ReferenceEquals(V<Entity>(View,"tracked"),Remote)&&TrackCalls==1&&LastImmediate==true,"Immediate remote target changed");},true);
        Check("client-local-death-same-target-policy",()=>{ModEntry._net=Node(false);F(Mod,"_spectatedRemoteCameraId",1);ModEntry.clientIds[0]=1;Original();Need(ReferenceEquals(V<Entity>(View,"tracked"),Remote)&&TrackCalls==1,"Client local death target lost");},true);
        Check("repeated-original-call-does-not-track-again",()=>{Original();Original();Need(ReferenceEquals(V<Entity>(View,"tracked"),Remote)&&TrackCalls==1,"Repeated bounce or redundant track");},true);
        Check("alive-local-original-pass-through",()=>{F(Mod,"_localFakeDead",false);LocalPreserved();Need(ResolverCalls==0,"Alive path resolved remote");});
        Check("revived-local-original-pass-through",()=>{F(Mod,"_localFakeDead",false);F(Mod,"_localDeadCine",null);LocalPreserved();});
        Check("actual-stop-clears-cine-before-native-disposal-camera",()=>{V(View,"tracked",Remote);M.GetMethod("StopLocalDeadCine",I).Invoke(Mod,null);Need(DestroyCalls==1&&DisposeCalls==1&&DisposeSawClearedCine,"Original stop disposal ordering lost");Need((bool)M.GetField("_localFakeDead",I).GetValue(Mod)&&ReferenceEquals(V<Entity>(View,"tracked"),Hero)&&TrackCalls==1&&ResolverCalls==0,"Disposal with old fake-dead flag refollowed remote");});
        Check("actual-auto-spectate-end-restores-local-after-revive",()=>{F(Mod,"_localFakeDead",false);F(Mod,"_automaticDownedSpectateActive",true);V(View,"tracked",Remote);M.GetMethod("MaintainAutomaticDownedSpectate",I).Invoke(Mod,null);Need((int)M.GetField("_spectatedRemoteCameraId",I).GetValue(Mod)==0&&!(bool)M.GetField("_automaticDownedSpectateActive",I).GetValue(Mod)&&ReferenceEquals(V<Entity>(View,"tracked"),Hero)&&TrackCalls==1&&LastImmediate==true,"Original automatic-end local refollow changed");});
        Check("disconnected-local-original-pass-through",()=>{F(Net,"_listener",null);LocalPreserved();});
        Check("no-peer-local-original-pass-through",()=>{((IDictionary)typeof(NetNode).GetField("_clients",I).GetValue(Net)).Clear();LocalPreserved();});
        Check("invalid-selection-original-reset-and-local-fallback",()=>{F(Mod,"_spectatedRemoteCameraId",4);LocalPreserved();if(mode=="fixed")Need((int)M.GetField("_spectatedRemoteCameraId",I).GetValue(Mod)==0,"Original invalid selection was not reset");});
        Check("local-selected-original-fallback",()=>{F(Mod,"_spectatedRemoteCameraId",0);LocalPreserved();});
        Check("remote-down-original-selector-excludes-peer",()=>{var field=M.GetField("_remoteDowned",I);var map=(IDictionary)field.GetValue(Mod);var state=RuntimeHelpers.GetUninitializedObject(field.FieldType.GetGenericArguments()[1]);F(state,"LevelId","PrisonStart");map.Add(2,state);LocalPreserved();});
        Check("pending-disposal-original-selector-excludes-peer",()=>{((IDictionary)M.GetField("_pendingClientDisposeTicks",I).GetValue(Mod)).Add(0,1L);LocalPreserved();});
        Check("destroyed-remote-original-selector-excludes-peer",()=>{V(Remote,"destroyed",true);LocalPreserved();});
        Check("same-text-level-but-other-native-map-rejected",()=>{var other=Obj<Level>();V(other,"destroyed",false);V(other,"map",Map);V(Remote,"_level",other);LocalPreserved();});
        Check("different-level-name-original-selector-rejected",()=>{var other=Obj<Level>();var map=Obj<LevelMap>();V(map,"id",Text("SewerShort"));V(other,"map",map);V(Remote,"_level",other);LocalPreserved();});
        foreach(string name in new[]{"different-cine","different-current-hero","cine-destroyed","level-destroyed","zero-cine","zero-hero","zero-level","zero-remote"})Check("scope-"+name,()=>{
            switch(name){case "different-cine":F(Mod,"_localDeadCine",Obj<DeadBase>());break;case "different-current-hero":ModEntry.me=Obj<Hero>();break;case "cine-destroyed":V(Cine,"destroyed",true);break;case "level-destroyed":V(Level,"destroyed",true);break;default:object o=name=="zero-cine"?Cine:name=="zero-hero"?Hero:name=="zero-level"?Level:Remote;Pointers[o]=IntPtr.Zero;break;}LocalPreserved();});
        Check("missing-viewport-does-not-resolve-or-track",()=>{V(Level,"viewport",null);Original();Need(TrackCalls==0&&ResolverCalls==0,"Null viewport executed replacement");});
        Check("original-hero-guard-exception-still-propagates",()=>{HeroReadFault=true;bool failed=false;try{Original();}catch(TargetInvocationException e){failed=e.InnerException.Message=="fixture original hero read";}Need(failed&&TrackCalls==0&&ResolverCalls==0,"Original outside-try exception changed");});
        Check("original-tracked-read-exception-stays-caught",()=>{TrackedReadFault=true;Original();Need(TrackCalls==0,"Original try/catch lost");});
        Check("original-track-before-write-exception-stays-caught",()=>{V(View,"tracked",null);TrackFault=true;Original();Need(TrackCalls==1&&V<Entity>(View,"tracked")==null,"Original track catch or count changed");});
        Check("original-track-after-write-exception-no-second-call",()=>{V(View,"tracked",null);TrackAfterFault=true;Original();Need(TrackCalls==1,"Fallback caused duplicate track");Need(ReferenceEquals(V<Entity>(View,"tracked"),mode=="fixed"?(Entity)Remote:Hero),"Postcommit target changed");});
        Check("resolver-exception-falls-back-to-original-local",()=>{ResolverFault=true;LocalPreserved();if(mode=="fixed")Need(DeadCameraPatch.InspectionErrors==1,"Inspection error missing");});
        Check("revive-during-resolution-revalidates-local",()=>{ReviveDuringResolve=true;LocalPreserved();});
        Check("net-incarnation-change-during-resolution-revalidates-local",()=>{NetChangeDuringResolve=true;LocalPreserved();});
        // M1 B5a (derived): both switches act at install time now (migration design 1.6), so baseline and disabled leave nothing installed
        Check("install-idempotent-exact-one-transpiler",()=>{if(mode=="fixed"){DeadCameraPatch.Install();Need(Harmony.GetPatchInfo(D.GetMethod("EnsureViewportTracksHero",I)).Transpilers.Count(p=>p.owner==DeadCameraPatch.Owner)==1,"Duplicate patch");Need(DeadCameraPatch.Ready&&!DeadCameraPatch.Disabled,"Wrong init state");}else{var p=Harmony.GetPatchInfo(D.GetMethod("EnsureViewportTracksHero",I));Need(p==null||p.Transpilers.All(x=>x.owner!=DeadCameraPatch.Owner),"A switched-off module installed its transpiler");Need(!DeadCameraPatch.Ready&&!DeadCameraPatch.Disabled,"Wrong init state");}});
        Check("actual-transpiler-preserves-labels-exceptions-single-track",()=>TranspilerShape(null));
        foreach(string mutant in new[]{"missing-hero","missing-track","wrong-branch"})Check("transpiler-rejects-"+mutant,()=>TranspilerShape(mutant));
        var failed=Checks.Where(x=>!x.Value).Select(x=>x.Key).ToArray();bool expected=mode=="fixed"?failed.Length==0:failed.OrderBy(x=>x).SequenceEqual(Repair.OrderBy(x=>x));
        return new{mode,result=failed.Length==0?"PASS":"FAIL",controlExpectation=expected?"PASS":"FAIL",checks=Checks,failed,errors=Errors,repairOracles=Repair,nativeLeaves=Seams,nativeExecuted=false};
    }
}
