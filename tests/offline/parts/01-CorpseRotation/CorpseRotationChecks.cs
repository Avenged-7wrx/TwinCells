using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using dc.en;
using dc.pr;
using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using HaxeProxy.Runtime;
using Type=System.Type;

// Original378 timeout -> original pose/pin body. Native fields and animation
// leaves are inert; no VM/game process/socket/save access occurs in this fixture.
public static class CorpseRotationChecks
{
    const BindingFlags S=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic,I=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    static readonly Type P=typeof(CorpseRotationPatch),D=typeof(DeadBase);
    static readonly Dictionary<object,Dictionary<string,object>> Values=new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<object,IntPtr> Pointers=new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<string,string> Names=new();
    static readonly Dictionary<string,bool> Checks=new();static readonly Dictionary<string,string> Errors=new();
    static readonly HashSet<string> Repair=new();static readonly List<string> Seams=new();
    static ModEntry Mod;static Hero Hero;static HeroDeadCorpse Corpse;static DeadBase Cine;static HSprite Sprite;static AnimManager Anim;static Level Level;static NetNode Net;
    static int Next,PositionCalls,PlayCalls,StopCalls,RotationWrites,DirtyWrites;static bool ReadRotationFault,WriteRotationFault,WriteRotationAfterFault,DirtyFault,OriginalFault;
    static T Obj<T>()where T:class{var o=(T)RuntimeHelpers.GetUninitializedObject(typeof(T));Values[o]=new();Pointers[o]=new IntPtr(++Next);return o;}
    static void V(object obj,string name,object value)=>Values[obj][name]=value;
    static T V<T>(object obj,string name)=>Values.TryGetValue(obj,out var d)&&d.TryGetValue(name,out var v)?(T)v:default;
    static void Need(bool value,string message){if(!value)throw new InvalidOperationException(message);}
    static dc.String Text(string s){var t=Obj<dc.String>();V(t,"text",s);return t;}
    static void F(object obj,string name,object value)=>obj.GetType().GetField(name,I).SetValue(obj,value);
    static bool Get<T>(object __instance,MethodBase __originalMethod,ref T __result)
    {
        string key=Names[__originalMethod.DeclaringType.FullName+"."+__originalMethod.Name];
        if(key=="rotation"&&ReadRotationFault)throw new InvalidOperationException("fixture rotation read");
        if(key=="destroyed"&&ReferenceEquals(__instance,Corpse)&&OriginalFault)throw new InvalidOperationException("fixture original pin entry");
        __result=V<T>(__instance,key);return false;
    }
    static bool Set<T>(object __instance,T __0,MethodBase __originalMethod)
    {
        string key=Names[__originalMethod.DeclaringType.FullName+"."+__originalMethod.Name];
        if(key=="rotation"){RotationWrites++;if(WriteRotationFault)throw new InvalidOperationException("fixture rotation write");}
        if(key=="posChanged"){DirtyWrites++;if(DirtyFault)throw new InvalidOperationException("fixture dirty write");}
        V(__instance,key,__0);
        if(key=="rotation"&&WriteRotationAfterFault)throw new InvalidOperationException("fixture post-commit rotation write");
        return false;
    }
    static bool StringValue(object __instance,ref string __result){__result=V<string>(__instance,"text");return false;}
    static bool AsHaxe(string __0,ref dc.String __result){__result=Text(__0);return false;}
    static bool Ptr(HaxeProxyBase __0,ref IntPtr __result){__result=__0!=null&&Pointers.TryGetValue(__0,out var p)?p:IntPtr.Zero;return false;}
    static bool Position(dc.Entity __instance,double __0,double __1)
    {PositionCalls++;V(__instance,"cx",(int)Math.Floor(__0/24));V(__instance,"xr",__0/24-Math.Floor(__0/24));V(__instance,"cy",(int)Math.Floor(__1/24));V(__instance,"yr",__1/24-Math.Floor(__1/24));return false;}
    static bool Cancel(dc.Entity __instance){foreach(string n in new[]{"dx","dy","bdx","bdy"})V(__instance,n,0.0);return false;}
    static bool Play(AnimManager __instance,dc.String __0,ref AnimManager __result){PlayCalls++;V(V<HSprite>(__instance,"sprite"),"groupName",__0);__result=__instance;return false;}
    static AnimManager StopCall(AnimManager anim,Ref<bool> ignored){StopCalls++;return anim;}
    static IEnumerable<CodeInstruction> StopLeafCall(IEnumerable<CodeInstruction> input)
    {
        var native=typeof(AnimManager).GetMethod("stopOnLastFrame",I,null,new[]{typeof(Ref<bool>)},null);
        int count=0;foreach(var instruction in input){if(instruction.Calls(native)){count++;instruction.opcode=OpCodes.Call;instruction.operand=typeof(CorpseRotationChecks).GetMethod(nameof(StopCall),S);}yield return instruction;}
        Need(count==1,"Expected exactly one native stop leaf callsite");
    }
    static void Leaf(Harmony h,MethodInfo m,string name)
    {Need(m!=null,"Missing native leaf "+name);m=m.DeclaringType.GetMethod(m.Name,(m.IsStatic?S:I)|BindingFlags.DeclaredOnly,null,m.GetParameters().Select(x=>x.ParameterType).ToArray(),null);try{h.Patch(m,prefix:new HarmonyMethod(typeof(CorpseRotationChecks).GetMethod(name,S)));}catch(Exception e){throw new InvalidOperationException("Native fixture leaf "+m.DeclaringType.FullName+"."+m.Name+" -> "+name,e);}Seams.Add(m.DeclaringType.FullName+"."+m.Name);}
    static void Property(Harmony h,Type type,string name,bool write=false)
    {
        var p=type.GetProperty(name,I)??throw new MissingMemberException(type.FullName,name);
        foreach(var reflected in new[]{p.GetMethod,write?p.SetMethod:null})if(reflected!=null){var m=reflected.DeclaringType.GetMethod(reflected.Name,I|BindingFlags.DeclaredOnly,null,reflected.GetParameters().Select(x=>x.ParameterType).ToArray(),null);string k=m.DeclaringType.FullName+"."+m.Name;if(Names.ContainsKey(k))continue;Names[k]=name;
            h.Patch(m,prefix:new HarmonyMethod(typeof(CorpseRotationChecks).GetMethod(m.Name.StartsWith("get_")?nameof(Get):nameof(Set),S).MakeGenericMethod(p.PropertyType)));Seams.Add(k);}
    }
    static void Leaves()
    {
        var h=new Harmony("Fixture.CorpseRotation.NativeLeaves");
        foreach(string n in new[]{"destroyed","_level","spr","cx","cy","xr","yr","hasGravity","dx","dy","bdx","bdy"})Property(h,typeof(dc.Entity),n,true);
        Property(h,typeof(DeadBase),"destroyed");Property(h,typeof(Level),"destroyed");
        Property(h,typeof(HSprite),"groupName");Property(h,typeof(HSprite),"_animManager");Property(h,typeof(HSprite),"rotation",true);Property(h,typeof(HSprite),"posChanged",true);Property(h,typeof(HSprite),"x",true);
        Leaf(h,typeof(dc.String).GetMethod("ToString",I,null,Type.EmptyTypes,null),nameof(StringValue));
        Leaf(h,typeof(ModCore.Utilities.StringUtils).GetMethod("AsHaxeString",S,null,new[]{typeof(string)},null),nameof(AsHaxe));
        Leaf(h,typeof(dc.Entity).GetMethod("setPosPixel",I),nameof(Position));Leaf(h,typeof(dc.Entity).GetMethod("cancelVelocities",I),nameof(Cancel));
        Leaf(h,typeof(AnimManager).GetMethod("play",I),nameof(Play));
        // The generated calli Ref<bool> wrapper cannot be detoured by Harmony.
        // Replace exactly its two caller leaf instructions, retaining every
        // original branch/field/try-catch of the actual378 landing methods.
        foreach(string name in new[]{"TryApplyAnchoredGroundedPose","TryStopCorpseAnimationOnLastFrame"})
            h.Patch(D.GetMethod(name,S),transpiler:new HarmonyMethod(typeof(CorpseRotationChecks).GetMethod(nameof(StopLeafCall),S)));
        Seams.Add("original378 exact two AnimManager.stopOnLastFrame native leaf callsites");
        Leaf(h,P.GetMethod("Pointer",S),nameof(Ptr));
    }
    static NetNode Node(bool host)
    {
        var n=(NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));typeof(NetNode).GetField("_role",I).SetValue(n,host?NetRole.Host:NetRole.Client);
        typeof(NetNode).GetField(host?"_listener":"_client",I).SetValue(n,RuntimeHelpers.GetUninitializedObject(host?typeof(TcpListener):typeof(TcpClient)));return n;
    }
    static void Reset()
    {
        Values.Clear();Pointers.Clear();PositionCalls=PlayCalls=StopCalls=RotationWrites=DirtyWrites=0;ReadRotationFault=WriteRotationFault=WriteRotationAfterFault=DirtyFault=OriginalFault=false;
        foreach(string n in new[]{"Checks","Changes","ReadFaults","WriteFaults"})P.GetField(n,S).SetValue(null,0L);
        Mod=Obj<ModEntry>();Hero=Obj<Hero>();Corpse=Obj<HeroDeadCorpse>();Cine=Obj<DeadBase>();Sprite=Obj<HSprite>();Anim=Obj<AnimManager>();Level=Obj<Level>();Net=Node(true);
        typeof(ModEntry).GetField("<Instance>k__BackingField",S).SetValue(null,Mod);ModEntry.me=Hero;ModEntry._net=Net;
        F(Mod,"_localFakeDead",true);F(Mod,"_localDeadCine",Cine);F(Cine,"_hero",Hero);F(Cine,"_corpse",Corpse);F(Cine,"_anchoredGroundedPoseApplied",true);F(Cine,"_lethalFallStarted",true);F(Cine,"_lethalFallStartedTicks",Stopwatch.GetTimestamp()-2*Stopwatch.Frequency);
        foreach(var e in new dc.Entity[]{Hero,Corpse}){V(e,"destroyed",false);V(e,"_level",Level);V(e,"cx",11);V(e,"cy",14);V(e,"xr",0.5);V(e,"yr",1.0);foreach(string n in new[]{"dx","dy","bdx","bdy"})V(e,n,0.0);}
        V(Cine,"destroyed",false);V(Level,"destroyed",false);V(Corpse,"spr",Sprite);V(Corpse,"hasGravity",false);V(Sprite,"rotation",1.2);V(Sprite,"x",276.0);V(Sprite,"groupName",Text("lethalSlam"));V(Sprite,"_animManager",Anim);V(Anim,"sprite",Sprite);
    }
    static void Pin()=>D.GetMethod("PinAnchoredGroundedCorpse",I).Invoke(Cine,new object[]{Corpse});
    static void Timeout(){F(Cine,"_anchoredGroundedPoseApplied",false);V(Sprite,"groupName",Text("lethalFall"));V(Corpse,"hasGravity",true);D.GetMethod("MaintainAnchoredCorpseLanding",I).Invoke(Cine,new object[]{Corpse});}
    static void Post()=>P.GetMethod("AfterPin",S).Invoke(null,new object[]{Cine,Corpse});
    static void OriginalLanding(){Need(PositionCalls==1&&StopCalls>0&&!V<bool>(Corpse,"hasGravity"),"Original pin/animation/physics lost");Need((V<int>(Corpse,"cx")+V<double>(Corpse,"xr"))*24==276.0&&(V<int>(Corpse,"cy")+V<double>(Corpse,"yr"))*24==360.0,"Original logical anchor changed");}
    static void Check(string name,Action action,bool repair=false){if(repair)Repair.Add(name);try{Reset();action();Checks[name]=true;}catch(Exception e){Checks[name]=false;Errors[name]=e.GetBaseException().ToString();}}
    public static Action<string>? Install;public static object Run(string mode)// M1 B5a (derived): Install = the bound driver's install
    {
        Leaves();Install?.Invoke(mode);// M1 B5a (derived): where Alpha2 called CorpseRotationPatch.Install() (after the leaves: Harmony compiles the patched target at install, so the leaves must be in place first), the bound driver installs the module through ModuleHost.InstallForTest (fixed) or switches it off (baseline: TC_CORPSE_ROTATION_DISABLE, disabled: the alias COOP_CORPSE_ROTATION_DISABLE)
        Check("actual-original-timeout-clears-retained-positive-fall-angle",()=>{Timeout();OriginalLanding();Need(PlayCalls==1&&V<double>(Sprite,"rotation")==0&&RotationWrites==1&&DirtyWrites==1&&V<bool>(Sprite,"posChanged"),"Original timeout retains diagonal angle or stale transform");},true);
        Check("actual-original-timeout-clears-negative-fall-angle",()=>{V(Sprite,"rotation",-1.2);Timeout();OriginalLanding();Need(V<double>(Sprite,"rotation")==0,"Negative angle persists");},true);
        Check("client-local-corpse-uses-same-narrow-path",()=>{ModEntry._net=Node(false);Pin();OriginalLanding();Need(V<double>(Sprite,"rotation")==0,"Client local angle persists");},true);
        Check("repeated-original-pin-does-not-rewrite-zero",()=>{Pin();Pin();Need(PositionCalls==2&&RotationWrites==1&&DirtyWrites==1&&V<double>(Sprite,"rotation")==0,"Missing correction or repeated write");},true);
        Check("already-horizontal-original-pin-preserved",()=>{V(Sprite,"rotation",0.0);Pin();OriginalLanding();Need(RotationWrites==0&&DirtyWrites==0,"Zero angle rewritten");});
        Check("alive-session-original-body-pass-through",()=>{F(Mod,"_localFakeDead",false);Pin();OriginalLanding();Need(V<double>(Sprite,"rotation")==1.2&&RotationWrites==0,"Alive path changed");});
        Check("disconnected-original-body-pass-through",()=>{typeof(NetNode).GetField("_listener",I).SetValue(Net,null);Pin();OriginalLanding();Need(RotationWrites==0,"Disconnected path changed");});
        Check("nonfinite-angle-is-never-written",()=>{V(Sprite,"rotation",double.NaN);Pin();OriginalLanding();Need(RotationWrites==0&&double.IsNaN(V<double>(Sprite,"rotation")),"Nonfinite angle changed");});
        Check("original-entry-exception-remains-exception-no-postfix",()=>{OriginalFault=true;bool threw=false;try{Pin();}catch(TargetInvocationException e){threw=e.InnerException.Message=="fixture original pin entry";}Need(threw&&RotationWrites==0&&CorpseRotationPatch.Corrections==0,"Original fault swallowed or postfix ran");});
        // Scope guard negatives exercise the candidate postfix without pretending
        // that the original method creates these intentionally invalid states.
        foreach(string name in new[]{"different-cine","different-hero","different-corpse","not-landed","cine-destroyed","hero-destroyed","corpse-destroyed","level-destroyed","different-level","gravity-active","no-sprite","not-slam","zero-cine","zero-hero","zero-corpse","zero-level","zero-sprite"})
            Check("scope-"+name,()=>{switch(name){
                case "different-cine":F(Mod,"_localDeadCine",Obj<DeadBase>());break;
                case "different-hero":ModEntry.me=Obj<Hero>();break;
                case "different-corpse":F(Cine,"_corpse",Obj<HeroDeadCorpse>());break;
                case "not-landed":F(Cine,"_anchoredGroundedPoseApplied",false);break;
                case "cine-destroyed":V(Cine,"destroyed",true);break;case "hero-destroyed":V(Hero,"destroyed",true);break;case "corpse-destroyed":V(Corpse,"destroyed",true);break;
                case "level-destroyed":V(Level,"destroyed",true);break;case "different-level":V(Corpse,"_level",Obj<Level>());break;case "gravity-active":V(Corpse,"hasGravity",true);break;
                case "no-sprite":V(Corpse,"spr",null);break;case "not-slam":V(Sprite,"groupName",Text("lethalFall"));break;
                default:object o=name=="zero-cine"?Cine:name=="zero-hero"?Hero:name=="zero-corpse"?Corpse:name=="zero-level"?Level:Sprite;Pointers[o]=IntPtr.Zero;break;}
                if(mode!="baseline")Post();Need(RotationWrites==0&&DirtyWrites==0,"Out-of-scope sprite written");});
        Check("dirty-flag-fault-preserves-angle-and-original",()=>{DirtyFault=true;Pin();OriginalLanding();Need(RotationWrites==0&&V<double>(Sprite,"rotation")==1.2,"Angle changed after invalidation failed");if(mode=="fixed")Need(DirtyWrites==1&&CorpseRotationPatch.RotationErrors==1,"Dirty setter error missing");});
        Check("inspection-fault-preserves-completed-original",()=>{ReadRotationFault=true;Pin();OriginalLanding();Need(RotationWrites==0,"Read failure wrote angle");if(mode=="fixed")Need(CorpseRotationPatch.InspectionErrors==1,"Read failure missing");});
        Check("setter-fault-preserves-completed-original",()=>{WriteRotationFault=true;Pin();OriginalLanding();Need(V<double>(Sprite,"rotation")==1.2,"Failed setter fabricated success");if(mode=="fixed")Need(RotationWrites==1&&CorpseRotationPatch.RotationErrors==1,"Setter error missing");});
        Check("setter-after-commit-fault-no-second-write",()=>{WriteRotationAfterFault=true;Pin();Pin();Need(PositionCalls==2,"Original pin interrupted");if(mode=="fixed")Need(RotationWrites==1&&CorpseRotationPatch.RotationErrors==1&&V<double>(Sprite,"rotation")==0,"Post-commit repeated");});
        // M1 B5a (derived): both switches act at install time now (migration design 1.6), so baseline and disabled leave nothing installed
        Check("install-idempotent-exact-one-postfix",()=>{var p=Harmony.GetPatchInfo(D.GetMethod("PinAnchoredGroundedCorpse",I));if(mode=="fixed"){CorpseRotationPatch.Install();p=Harmony.GetPatchInfo(D.GetMethod("PinAnchoredGroundedCorpse",I));Need(p.Postfixes.Count(x=>x.owner==CorpseRotationPatch.Owner)==1,"Duplicate postfix");Need(CorpseRotationPatch.Ready&&!CorpseRotationPatch.Disabled,"Wrong initialization mode");}else{Need(p==null||p.Postfixes.All(x=>x.owner!=CorpseRotationPatch.Owner),"A switched-off module installed its postfix");Need(!CorpseRotationPatch.Ready&&!CorpseRotationPatch.Disabled,"Wrong initialization mode");}});
        var failed=Checks.Where(x=>!x.Value).Select(x=>x.Key).ToArray();bool expected=mode=="fixed"?failed.Length==0:failed.OrderBy(x=>x).SequenceEqual(Repair.OrderBy(x=>x));
        return new{mode,result=failed.Length==0?"PASS":"FAIL",controlExpectation=expected?"PASS":"FAIL",checks=Checks,failed,errors=Errors,repairOracles=Repair,nativeLeaves=Seams,nativeExecuted=false};
    }
}
