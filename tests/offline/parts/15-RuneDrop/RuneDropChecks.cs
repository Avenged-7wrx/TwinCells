using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Net.Sockets;
using dc.en;
using dc.en.inter;
using dc.pr;
using dc.tool;
using dc.hl.types;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using HaxeProxy.Runtime;
using Type=System.Type;

// Actual pinned ReceiveRuneProgress -> pending set -> original Apply loop.
// Only native globals/fields/native API leaves and UI are inert seams. No VM,
// socket connection, gameplay process, real save or native file mutation.
public static class RuneDropChecks
{
    const BindingFlags S=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic,I=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    static readonly Type A=typeof(ModEntry).Assembly.GetType("DeadCellsMultiplayerMod.AdvancedCoop.CoopAdvancedHardening",true),P=typeof(RuneDropPatch);
    static readonly Dictionary<object,Dictionary<string,object>> Values=new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<object,IntPtr> Pointers=new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<string,string> GetterNames=new();static readonly List<string> Seams=new();
    static readonly Dictionary<string,bool> Checks=new();static readonly Dictionary<string,string> Errors=new();static readonly HashSet<string> Repair=new();
    static readonly HashSet<string> Permanent=new(StringComparer.Ordinal);static int PointerNext,AddCalls,DestroyCalls,Queued;
    static Game Game;static dc.Main Main;static Hero Hero;static Level Level;static dc.User User;static ItemMetaManager Meta;static ItemDrop Drop,Emerald,Sword;static NetNode Net;
    static bool NoUser,FalseAdd,ThrowAdd,ThrowAddAfter,ThrowDestroy,ThrowDestroyAfter,ThrowArray;static Action AfterAdd;
    static void Need(bool value,string message){if(!value)throw new InvalidOperationException(message);}
    static T Obj<T>()where T:class{var o=(T)RuntimeHelpers.GetUninitializedObject(typeof(T));Values[o]=new();Pointers[o]=new IntPtr(++PointerNext);return o;}
    static void V(object obj,string key,object value)=>Values[obj][key]=value;
    static T V<T>(object obj,string key)=>Values.TryGetValue(obj,out var d)&&d.TryGetValue(key,out var v)?(T)v:default;
    static dc.String Text(string value){var t=Obj<dc.String>();V(t,"text",value);return t;}
    static ArrayObj Array(params object[] items){var a=Obj<ArrayObj>();V(a,"items",items.ToList());return a;}
    static List<object> Entities=>V<List<object>>(V<ArrayObj>(Level,"entities"),"items");
    static InventItem Item(string id,bool weapon=false)
    {
        var item=Obj<InventItem>();object kind;
        if(weapon){kind=Obj<InventItemKind.Weapon>();V(kind,"Param0",Text(id));}else{kind=Obj<InventItemKind.Meta>();V(kind,"Param0",Text(id));}
        V(item,"kind",kind);return item;
    }
    static ItemDrop NewDrop(string id="LadderKey",bool weapon=false)
    {
        var d=Obj<ItemDrop>();V(d,"_level",Level);V(d,"destroyed",false);V(d,"initDone",true);V(d,"life",1);V(d,"visible",true);V(d,"pickLocked",false);V(d,"icon",Obj<dc.ui.icon.Icon>());V(d,"item",Item(id,weapon));return d;
    }
    static NetNode Node(bool host=false)
    {
        var n=(NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));typeof(NetNode).GetField("_role",I).SetValue(n,host?NetRole.Host:NetRole.Client);
        if(!host)typeof(NetNode).GetField("_client",I).SetValue(n,RuntimeHelpers.GetUninitializedObject(typeof(TcpClient)));
        else typeof(NetNode).GetField("_listener",I).SetValue(n,RuntimeHelpers.GetUninitializedObject(typeof(TcpListener)));
        return n;
    }
    static bool Getter<T>(object __instance,MethodBase __originalMethod,ref T __result)
    {
        string key=GetterNames[__originalMethod.DeclaringType.FullName+"."+__originalMethod.Name];
        if(__instance is ArrayObj&&key=="length")__result=(T)(object)(Values[__instance].ContainsKey("size")?V<int>(__instance,"size"):V<List<object>>(__instance,"items").Count);
        else __result=V<T>(__instance,key);return false;
    }
    static bool SetMeta(dc.User __instance,ItemMetaManager __0){V(__instance,"itemMeta",__0);return false;}
    static bool StringValue(object __instance,ref string __result){__result=V<string>(__instance,"text");return false;}
    static bool AsHaxe(string __0,ref dc.String __result){__result=Text(__0);return false;}
    static bool ArrayGet(ArrayObj __instance,int __0,ref object __result){if(ThrowArray)throw new InvalidOperationException("fixture native entity read fault");__result=V<List<object>>(__instance,"items")[__0];return false;}
    static bool Ptr(HaxeProxyBase __0,ref IntPtr __result){__result=__0!=null&&Pointers.TryGetValue(__0,out var p)?p:IntPtr.Zero;return false;}
    static bool GetGame(ref Game __result){__result=Game;return false;}
    static bool GetMain(ref dc.Main __result){__result=Main;return false;}
    static bool GetUser(ref dc.User __result){__result=NoUser?null:User;return false;}
    static bool HasCine(Game __instance,ref bool __result){__result=V<bool>(__instance,"hasCine");return false;}
    static bool Has(ItemMetaManager __instance,dc.String __0,ref bool __result){__result=Permanent.Contains(V<string>(__0,"text"));return false;}
    static bool Add(ItemMetaManager __instance,dc.String __0,ref bool __result)
    {
        AddCalls++;Need(ReferenceEquals(__instance,Meta),"Native award receiver changed");if(ThrowAdd)throw new InvalidOperationException("fixture original native award fault");
        __result=!FalseAdd&&Permanent.Add(V<string>(__0,"text"));AfterAdd?.Invoke();if(ThrowAddAfter)throw new InvalidOperationException("fixture original native award fault after append");return false;
    }
    static bool Destroy(dc.Entity __instance)
    {DestroyCalls++;Need(__instance is ItemDrop,"Non-drop destruction");if(ThrowDestroy)throw new InvalidOperationException("fixture native destroy fault");V(__instance,"destroyed",true);if(ThrowDestroyAfter)throw new InvalidOperationException("fixture native destroy fault after commit");return false;}
    static bool Enqueue(NetNode __0,string __1,Action __2)
    {
        Need(ReferenceEquals(__0,ModEntry._net) && __0!=null,"Rune progress queued for the wrong session");
        Need(__1=="coop:apply-host-progress" && __2.Method==A.GetMethod("ApplyPendingPermanentProgress",S),"Original queue/action changed");
        Queued++;
        return false;
    }
    static bool Localize(string __0,ref string __result){__result=__0;return false;}
    static bool Noop()=>false;
    static void Leaf(Harmony h,MethodInfo method,string name)
    {if(method==null)throw new MissingMethodException(name);method=method.DeclaringType.GetMethod(method.Name,(method.IsStatic?S:I)|BindingFlags.DeclaredOnly,null,method.GetParameters().Select(p=>p.ParameterType).ToArray(),null);h.Patch(method,prefix:new HarmonyMethod(typeof(RuneDropChecks).GetMethod(name,S)));Seams.Add(method.DeclaringType.FullName+"."+method.Name);}
    static void NativeGet(Harmony h,Type type,params string[] names)
    {
        foreach(string name in names){var g=type.GetProperty(name,I)?.GetMethod??throw new MissingMemberException(type.FullName,name);g=g.DeclaringType.GetMethod(g.Name,I|BindingFlags.DeclaredOnly);string k=g.DeclaringType.FullName+"."+g.Name;if(GetterNames.ContainsKey(k))continue;GetterNames[k]=name;
            h.Patch(g,prefix:new HarmonyMethod(typeof(RuneDropChecks).GetMethod(nameof(Getter),S).MakeGenericMethod(g.ReturnType)));Seams.Add(k);}
    }
    static void Leaves()
    {
        var h=new Harmony("Fixture.RuneDrop.NativeLeaves");
        NativeGet(h,typeof(dc.Entity),"_level","destroyed","initDone","life","visible");NativeGet(h,typeof(ItemDrop),"item","pickLocked","icon");
        NativeGet(h,typeof(Game),"destroyed","paused","curCine","hero","curLevel","user");NativeGet(h,typeof(dc.Main),"destroyed","user");
        NativeGet(h,typeof(Level),"destroyed","map","entities","entitiesGC","game");NativeGet(h,typeof(dc.User),"itemMeta");
        NativeGet(h,typeof(ItemMetaManager),"itemProgress","permanentItems");NativeGet(h,typeof(InventItem),"kind");NativeGet(h,typeof(InventItemKind.Meta),"Param0");NativeGet(h,typeof(ArrayObj),"length");
        Leaf(h,typeof(dc.User).GetProperty("itemMeta",I).SetMethod,nameof(SetMeta));Leaf(h,typeof(dc.String).GetMethod("ToString",I,null,Type.EmptyTypes,null),nameof(StringValue));
        Leaf(h,typeof(ModCore.Utilities.StringUtils).GetMethod("AsHaxeString",S,null,new[]{typeof(string)},null),nameof(AsHaxe));
        Leaf(h,typeof(ArrayObj).GetMethod("getDyn",I),nameof(ArrayGet));Leaf(h,typeof(Game).GetMethod("hasCinematic",I),nameof(HasCine));
        Leaf(h,typeof(ItemMetaManager).GetMethod("hasPermanentItem",I),nameof(Has));Leaf(h,typeof(ItemMetaManager).GetMethod("addPermanentItem",I),nameof(Add));
        Leaf(h,typeof(dc.Entity).GetMethod("destroy",I),nameof(Destroy));
        Leaf(h,P.GetMethod("CurrentGame",S),nameof(GetGame));Leaf(h,P.GetMethod("CurrentMain",S),nameof(GetMain));Leaf(h,P.GetMethod("Pointer",S),nameof(Ptr));
        Leaf(h,A.GetMethod("GetUser",S),nameof(GetUser));
        var pump=typeof(ModEntry).Assembly.GetType("DeadCellsMultiplayerMod.MainThreadPump",true);Leaf(h,pump.GetMethod("EnqueueClientApplication",S),nameof(Enqueue));
        Leaf(h,typeof(ModEntry).Assembly.GetType("DeadCellsMultiplayerMod.LobbySession",true).GetMethod("Localize",S,null,new[]{typeof(string)},null),nameof(Localize));
        var ui=typeof(ModEntry).Assembly.GetType("DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI",true);Leaf(h,ui.GetMethod("PushSystemMessage",S),nameof(Noop));
    }
    static void Call(string name,params object[] args)=>A.GetMethod(name,S).Invoke(null,args);
    static HashSet<string> Pending=>(HashSet<string>)A.GetField("PendingPermanentItems",S).GetValue(null);
    static void Reset()
    {
        Values.Clear();Pointers.Clear();Permanent.Clear();Pending.Clear();AddCalls=DestroyCalls=Queued=0;NoUser=FalseAdd=ThrowAdd=ThrowAddAfter=ThrowDestroy=ThrowDestroyAfter=ThrowArray=false;AfterAdd=null;
        A.GetField("_lastAppliedProgress",S).SetValue(null,string.Empty);
        foreach(var name in new[]{"Captured","Retired","Rejected","ReadErrors","DestroyErrors"})P.GetField(name,S).SetValue(null,0L);
        Net=Node();ModEntry._net=Net;Game=Obj<Game>();Main=Obj<dc.Main>();Hero=Obj<Hero>();Level=Obj<Level>();User=Obj<dc.User>();Meta=Obj<ItemMetaManager>();ModEntry.me=Hero;
        V(Game,"destroyed",false);V(Game,"paused",false);V(Game,"curCine",null);V(Game,"hero",Hero);V(Game,"curLevel",Level);V(Game,"user",User);V(Main,"destroyed",false);V(Main,"user",User);
        V(Hero,"destroyed",false);V(Hero,"life",100);V(Hero,"_level",Level);V(Level,"destroyed",false);V(Level,"map",Obj<dc.level.LevelMap>());V(Level,"game",Game);V(Level,"entitiesGC",Array());V(User,"itemMeta",Meta);V(Meta,"itemProgress",Array());V(Meta,"permanentItems",Array());
        Drop=NewDrop();Emerald=NewDrop("EmeraldKey");Sword=NewDrop("StartSword",true);V(Level,"entities",Array(Drop,Emerald,Sword));
    }
    static void Apply(string payload="LadderKey")
    {
        LobbySession.NetRef=ModEntry._net;
        Call("ReceiveRuneProgress",payload);
        Call("ApplyPendingPermanentProgress");
    }
    static void OriginalAward(){Need(AddCalls==1&&Permanent.Contains("LadderKey")&&Pending.Count==0&&Queued==1,"Original native award/queue changed");}
    static void Untouched(){Need(DestroyCalls==0&&!V<bool>(Drop,"destroyed")&&!V<bool>(Emerald,"destroyed")&&!V<bool>(Sword,"destroyed"),"Unrelated or refused drop mutated");}
    static void Check(string name,Action action,bool repair=false){if(repair)Repair.Add(name);try{Reset();action();Checks[name]=true;}catch(Exception e){Checks[name]=false;Errors[name]=e.GetBaseException().ToString();}}
    public static Action<string>? Install;public static object Run(string mode)// M1 B6b (derived): Install = the bound driver's install
    {
        Leaves();Install?.Invoke(mode);// M1 B6b (derived): where Alpha2 called RuneDropPatch.Install() (modes fixed and disabled), the bound driver installs the module through ModuleHost.InstallForTest, or switches it off (baseline: TC_RUNE_DROP_DISABLE, so nothing is installed, as Alpha2's baseline installed nothing)
        Check("actual-original-parser-award-retires-only-existing-LadderKey",()=>{Apply();OriginalAward();Need(DestroyCalls==1&&V<bool>(Drop,"destroyed")&&!V<bool>(Emerald,"destroyed")&&!V<bool>(Sword,"destroyed"),"Existing LadderKey persists or other item removed");},true);
        Check("duplicate-progress-never-retires-twice",()=>{Apply();Apply();Need(AddCalls==1&&DestroyCalls==1&&V<bool>(Drop,"destroyed"),"Duplicate award/destruction or no first retirement");},true);
        Check("original-award-retry-still-works",()=>{ThrowAdd=true;Apply();Need(AddCalls==1&&Pending.Contains("LadderKey")&&DestroyCalls==0&&!Permanent.Contains("LadderKey"),"Original throw/requeue changed");ThrowAdd=false;Call("ApplyPendingPermanentProgress");Need(AddCalls==2&&Pending.Count==0&&Permanent.Contains("LadderKey")&&DestroyCalls==1,"Original retry lost or existing drop persists");},true);
        Check("offscreen-native-icon-culling-does-not-block-cleanup",()=>{V(Drop,"isOutOfGame",true);V(V<dc.ui.icon.Icon>(Drop,"icon"),"visible",false);Apply();OriginalAward();Need(DestroyCalls==1&&V<bool>(Drop,"destroyed"),"Offscreen existing rune persisted");},true);
        Check("original-award-preserved-even-without-drop",()=>{Entities.Remove(Drop);Apply();OriginalAward();Need(DestroyCalls==0,"Absent pre-award drop searched later");});
        Check("other-meta-award-does-not-retire-LadderKey",()=>{Apply("TeleportKey");Need(AddCalls==1&&Permanent.Contains("TeleportKey"),"Other award changed");Untouched();});
        Check("weapon-kind-with-LadderKey-name-is-untouched",()=>{V(Drop,"item",Item("LadderKey",true));Apply();OriginalAward();Untouched();});
        Check("already-permanent-rune-keeps-original-skip",()=>{Permanent.Add("LadderKey");Apply();Need(AddCalls==0&&Pending.Count==0,"Already owned was reawarded");Untouched();});
        Check("native-false-return-preserves-drop",()=>{FalseAdd=true;Apply();Need(AddCalls==1&&!Permanent.Contains("LadderKey")&&Pending.Count==0,"Native false result changed");Untouched();});
        Check("native-exception-after-append-keeps-original-retry",()=>{ThrowAddAfter=true;Apply();Need(AddCalls==1&&Permanent.Contains("LadderKey")&&Pending.Contains("LadderKey"),"Original partial-commit exception changed");Untouched();ThrowAddAfter=false;Call("ApplyPendingPermanentProgress");Need(AddCalls==1&&Pending.Count==0,"Original permanent dedup retry changed");Untouched();});
        Check("host-award-does-not-retire-local-pickup",()=>{Net=Node(true);ModEntry._net=Net;Apply();OriginalAward();Untouched();});
        Check("disconnected-client-is-untouched",()=>{typeof(NetNode).GetField("_client",I).SetValue(Net,null);Apply();OriginalAward();Untouched();});
        Check("missing-user-preserves-pending",()=>{NoUser=true;Apply();Need(Pending.Contains("LadderKey")&&AddCalls==0,"Missing user consumed award");Untouched();});
        Check("ambiguous-two-runes-are-untouched",()=>{Entities.Add(NewDrop());Apply();OriginalAward();Untouched();});
        Check("duplicate-native-entry-is-ambiguous",()=>{Entities.Add(Drop);Apply();OriginalAward();Untouched();});
        foreach(var field in new[]{"pickLocked","destroyed"})Check("preexisting-"+field+"-drop-refused",()=>{V(Drop,field,true);Apply();OriginalAward();Need(DestroyCalls==0,"Unavailable drop destroyed");});
        foreach(var field in new[]{"initDone","visible"})Check("preexisting-false-"+field+"-refused",()=>{V(Drop,field,false);Apply();OriginalAward();Untouched();});
        Check("missing-icon-refused",()=>{V(Drop,"icon",null);Apply();OriginalAward();Untouched();});
        Check("zero-life-drop-refused",()=>{V(Drop,"life",0);Apply();OriginalAward();Untouched();});
        Check("different-level-drop-refused",()=>{V(Drop,"_level",Obj<Level>());Apply();OriginalAward();Untouched();});
        Check("native-cinematic-refused",()=>{V(Game,"hasCine",true);Apply();OriginalAward();Untouched();});
        Check("paused-world-refused",()=>{V(Game,"paused",true);Apply();OriginalAward();Untouched();});
        Check("dead-hero-refused",()=>{V(Hero,"life",0);Apply();OriginalAward();Untouched();});
        Check("mismatched-current-level-refused",()=>{V(Game,"curLevel",Obj<Level>());Apply();OriginalAward();Untouched();});
        Check("mismatched-Main-user-refused",()=>{V(Main,"user",Obj<dc.User>());Apply();OriginalAward();Untouched();});
        Check("bounded-native-array-refuses-overflow",()=>{V(V<ArrayObj>(Level,"entities"),"size",32769);Apply();OriginalAward();Untouched();});
        Check("no-late-drop-search-after-award",()=>{Entities.Remove(Drop);AfterAdd=()=>Entities.Add(Drop);Apply();OriginalAward();Untouched();});
        Check("replacement-item-pointer-after-award-refused",()=>{AfterAdd=()=>V(Drop,"item",Item("LadderKey"));Apply();OriginalAward();Untouched();});
        Check("replacement-drop-pointer-after-award-refused",()=>{AfterAdd=()=>{Entities.Remove(Drop);Entities.Add(NewDrop());};Apply();OriginalAward();Untouched();});
        Check("new-ambiguous-drop-after-award-refused",()=>{AfterAdd=()=>Entities.Add(NewDrop());Apply();OriginalAward();Untouched();});
        Check("already-destroyed-by-original-callback-no-second-destroy",()=>{AfterAdd=()=>V(Drop,"destroyed",true);Apply();OriginalAward();Need(DestroyCalls==0,"Double native destroy");});
        Check("connection-incarnation-change-after-award-refused",()=>{AfterAdd=()=>ModEntry._net=Node();Apply();OriginalAward();Untouched();});
        Check("game-incarnation-change-after-award-refused",()=>{AfterAdd=()=>Game=Obj<Game>();Apply();OriginalAward();Untouched();});
        Check("Main-incarnation-change-after-award-refused",()=>{AfterAdd=()=>Main=Obj<dc.Main>();Apply();OriginalAward();Untouched();});
        Check("hero-incarnation-change-after-award-refused",()=>{AfterAdd=()=>ModEntry.me=Obj<Hero>();Apply();OriginalAward();Untouched();});
        Check("map-change-after-award-refused",()=>{AfterAdd=()=>V(Level,"map",Obj<dc.level.LevelMap>());Apply();OriginalAward();Untouched();});
        Check("entity-array-change-after-award-refused",()=>{AfterAdd=()=>V(Level,"entities",Array(Drop,Emerald,Sword));Apply();OriginalAward();Untouched();});
        Check("user-change-after-award-refused",()=>{AfterAdd=()=>V(Game,"user",Obj<dc.User>());Apply();OriginalAward();Untouched();});
        Check("meta-change-after-award-refused",()=>{AfterAdd=()=>V(User,"itemMeta",Obj<ItemMetaManager>());Apply();Need(AddCalls==1&&Permanent.Contains("LadderKey"),"Award lost");Untouched();});
        Check("capture-native-read-fault-preserves-award",()=>{ThrowArray=true;Apply();OriginalAward();Untouched();if(mode=="fixed")Need(RuneDropPatch.InspectionErrors==1,"Capture fault not reported");});
        Check("cleanup-native-fault-preserves-award",()=>{ThrowDestroy=true;Apply();OriginalAward();Need(!V<bool>(Drop,"destroyed"),"Failed native cleanup silently marked");if(mode=="fixed")Need(DestroyCalls==1&&RuneDropPatch.CleanupErrors==1,"Cleanup fault unreported");});
        Check("cleanup-post-commit-fault-never-retries-destroy",()=>{ThrowDestroyAfter=true;Apply();Apply();Need(AddCalls==1,"Native award replayed");if(mode=="fixed")Need(DestroyCalls==1&&V<bool>(Drop,"destroyed")&&RuneDropPatch.CleanupErrors==1,"Partial cleanup not preserved once");});
        Check("malformed-unrelated-packet-preserves-original-empty",()=>{Apply(" ,\r\n,NothingRelevant,");Need(AddCalls==0&&Pending.Count==0,"Original sanitize/filter changed");Untouched();});
        var failed=Checks.Where(x=>!x.Value).Select(x=>x.Key).ToArray();bool expected=mode=="fixed"?failed.Length==0:failed.OrderBy(x=>x).SequenceEqual(Repair.OrderBy(x=>x));
        return new{mode,result=failed.Length==0?"PASS":"FAIL",controlExpectation=expected?"PASS":"FAIL",checks=Checks,failed,errors=Errors,repairOracles=Repair,nativeLeaves=Seams,nativeExecuted=false};
    }
}
