using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Newtonsoft.Json;
using Steamworks;
using CoopSteamPresenceProposal;

public static class HostInviteChecks
{
    const BindingFlags F=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
    const ulong Lobby=109212290963783681UL; // Synthetic Chat/lobby ID; never submitted to Steam.
    const string ConnectText="+connect_lobby 109212290963783681";
    const string GenericError="Could not open the Steam invite list. Check console logs.";
    static Assembly Original;static Type Connect,Ui,Fixture;static bool Fixed,ForceError;static string ForcedError,PopupTitle,PopupMessage;
    static int PopupCalls,Failures;static readonly List<object> Rows=new();static readonly List<CancellationTokenSource> Tokens=new();
    static MethodInfo M(Type t,string name)=>t.GetMethods(F).Single(x=>x.Name==name&&!x.IsGenericMethod);
    static object Read(object o,string n)=>o.GetType().GetField(n,F)?.GetValue(o)??o.GetType().GetProperty(n,F)?.GetValue(o);
    static void Set(object o,string n,object v){var f=o.GetType().GetField(n,F);if(f!=null)f.SetValue(o,v);else o.GetType().GetProperty(n,F).SetValue(o,v);}
    static void Fake(string n,object v)=>Fixture.GetField(n,F).SetValue(null,v);
    static int Count(string n)=>(int)Fixture.GetField(n,F).GetValue(null);
    static void Check(string name,bool observed,bool repair=false){bool expected=!repair||Fixed;Rows.Add(new{name,category=repair?"repair":"preservation",observedPass=observed,expectedPass=expected,pass=observed==expected});if(observed!=expected)Failures++;}
    static void Hook(Harmony h,MethodInfo target,string prefix)=>h.Patch(target,prefix:new HarmonyMethod(typeof(HostInviteChecks).GetMethod(prefix,F)){priority=Priority.First});
    static bool Available(ref bool __result){__result=true;return false;}
    static bool Created(object[] __args,ref bool __result){__args[1]=new LobbyCreated_t{m_eResult=EResult.k_EResultOK,m_ulSteamIDLobby=Lobby};__args[2]=false;__args[3]="";__result=true;return false;}
    static bool Localize(string __0,ref string __result){__result=__0;return false;}
    static bool Popup(object __0,string __1,string __2,Action __3){PopupCalls++;PopupTitle=__1;PopupMessage=__2;return false;}
    static bool ForceFailure(ref string error,ref bool __result){if(!ForceError)return true;error=ForcedError;__result=false;return false;}
    static (bool ok,string error) Invite(ulong id=Lobby){object[] a={id,null};return ((bool)M(Connect,"TryOpenInviteOverlay").Invoke(null,a),(string)a[1]);}
    static void Outer(){PopupCalls=0;PopupTitle=PopupMessage=null;M(Ui,"OpenSteamHostInviteOverlay").Invoke(null,new object[]{null});}
    static void Reset(){foreach(string n in new[]{"InviteCalls","ConnectInviteCalls","OverlayChecks"})Fake(n,0);Fake("InvitedLobby",0UL);Fake("InvitedConnect",null);}
    static bool SelectedCall()=>Count("InviteCalls")==1&&Count("ConnectInviteCalls")== (Fixed?1:0);
    static void TranspilerGuards()
    {
        var outer=M(Ui,"OpenSteamHostInviteOverlay");
        List<CodeInstruction> OriginalInstructions()=>PatchProcessor.GetOriginalInstructions(outer,(ILGenerator)null);
        bool Rejected(List<CodeInstruction> body,MethodBase method){try{((IEnumerable<CodeInstruction>)M(typeof(SteamInviteRuntime),"InviteErrorTranspiler").Invoke(null,new object[]{body,method})).ToArray();return false;}catch(Exception e){return e.GetBaseException() is InvalidOperationException;}}
        var missing=OriginalInstructions();missing.Single(i=>i.opcode==OpCodes.Ldstr&&Equals(i.operand,GenericError)).operand="unknown error text";
        Check("actual UI transpiler fails closed when pinned error site is missing",Rejected(missing,outer));
        var duplicate=OriginalInstructions();duplicate.Add(new CodeInstruction(OpCodes.Ldstr,GenericError));duplicate.Add(new CodeInstruction(OpCodes.Call,M(Ui,"Localize")));
        Check("actual UI transpiler fails closed on a duplicate pinned error site",Rejected(duplicate,outer));
        var wrongCall=OriginalInstructions();var at=wrongCall.FindIndex(i=>i.opcode==OpCodes.Ldstr&&Equals(i.operand,GenericError));wrongCall[at+1]=new CodeInstruction(OpCodes.Nop);
        Check("actual UI transpiler fails closed when original localization is changed",Rejected(wrongCall,outer));
        Check("actual UI transpiler rejects another target signature",Rejected(OriginalInstructions(),M(Connect,"TryOpenInviteOverlay")));
    }
    static CancellationTokenSource OwnNet(){var bt=Original.GetType("DeadCellsMultiplayerMod.SteamP2PInProcessBridge",true);var bridge=RuntimeHelpers.GetUninitializedObject(bt);var rt=Original.GetType("DeadCellsMultiplayerMod.SteamConnect+HostLobbyResult",true);var r=Activator.CreateInstance(rt);Set(r,"Success",true);Set(r,"LobbyId",Lobby);Set(bridge,"<HostLobbyResult>k__BackingField",r);Set(bridge,"_role",Enum.ToObject(bt.GetField("_role",F).FieldType,1));var nt=Original.GetType("NetNode",true);var net=RuntimeHelpers.GetUninitializedObject(nt);var cts=new CancellationTokenSource();Tokens.Add(cts);Set(net,"_useSteamTransport",true);Set(net,"_role",Enum.ToObject(nt.GetField("_role",F).FieldType,1));Set(net,"_cts",cts);Set(net,"_steamBridge",bridge);Original.GetType("DeadCellsMultiplayerMod.ModEntry",true).GetField("_net",F).SetValue(null,net);return cts;}
    public static int Main(string[] args)
    {
        // No native SDK is loaded: only a rewritten managed API-boundary fixture.
        string host=args[1],game=args[2],worker=args[3];Fixed=args[4]=="fixed";
        Environment.SetEnvironmentVariable("COOP_SYNC_DISABLE_STEAM_INVITE_CONNECT_STRING",args[4]=="disabled"?"1":null);
        AssemblyLoadContext.Default.Resolving+=(ctx,n)=>{foreach(var d in new[]{Path.GetDirectoryName(args[0]),host,Path.Combine(game,"coremod","cache"),Path.GetDirectoryName(worker)}){var p=Path.Combine(d,n.Name+".dll");if(File.Exists(p))return ctx.LoadFromAssemblyPath(Path.GetFullPath(p));}return null;};
        var steam=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[0]));AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(worker));
        return RunAndReport(args,steam);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunAndReport(string[] args,Assembly steam)
    {
        try{Run(args,steam);}catch(Exception e){Rows.Add(new{name="unexpected fixture exception",pass=false,error=e.GetBaseException().ToString()});Failures++;}
        finally{foreach(var c in Tokens)c.Dispose();}
        Console.WriteLine(JsonConvert.SerializeObject(new{result=Failures==0?"PASS":"FAIL",mode=args[4],checks=Rows.Count,failures=Failures,rows=Rows,scope="Actual pinned378 + actual shipped/candidate helper; synthetic SDK boundary and UI presenter/localizer only. No Steam receipt or native game UI claim.",gameLaunched=false,steamApiInitialized=false,accountCalls=false}));return Failures==0?0:2;
    }
    static void Run(string[] args,Assembly steam)
    {
        Original=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[3])),"TwinCells.dll"));Connect=Original.GetType("DeadCellsMultiplayerMod.SteamConnect",true);Ui=Original.GetType("DeadCellsMultiplayerMod.LobbySession",true);Fixture=steam.GetType("Steamworks.OfflineFixture",true);
        var h=new Harmony("offline.steaminvite.host.send");Hook(h,M(Original.GetType("DeadCellsMultiplayerMod.ModEntry",true),"EnsureSteamApiForNetworking"),nameof(Available));Hook(h,Connect.GetMethods(F).Single(x=>x.Name=="TryWaitForCallResult").MakeGenericMethod(typeof(LobbyCreated_t)),nameof(Created));Hook(h,M(Ui,"Localize"),nameof(Localize));Hook(h,M(Ui,"ShowConnectionErrorPopup"),nameof(Popup));
        SteamInviteRuntime.InitializeParent(Original);Check("actual parent hooks initialized",SteamInviteRuntime.ParentReady);
        var flag=typeof(SteamInviteRuntime).GetProperty("ConnectStringInviteDisabled",F);Check("baseline or same-binary control has expected immutable flag",args[4]=="baseline"?flag==null:flag!=null&&(bool)flag.GetValue(null)==(args[4]=="disabled"));
        if(flag!=null)TranspilerGuards();
        var create=M(Connect,"TryCreateLobbyForP2PHost");object[] ca={1234,"127.0.0.1",Enum.ToObject(create.GetParameters()[2].ParameterType,0),null};Check("actual host setup records configured synthetic lobby",(bool)create.Invoke(null,ca)&&(bool)Read(ca[3],"Success"));var cts=OwnNet();Ui.GetField("_steamLobbyId",F).SetValue(null,Lobby);
        Reset();var first=Invite();Check("valid ready owned host retains success",first.ok&&first.error==""&&SelectedCall());Check("explicit Rich Presence dialog receives invariant owned-lobby payload",Count("ConnectInviteCalls")==1&&(string)Fixture.GetField("InvitedConnect",F).GetValue(null)==ConnectText,true);
        var payload=(string)Fixture.GetField("InvitedConnect",F).GetValue(null);Check("actual original rich-presence parser accepts exact outgoing payload",payload!=null&&(ulong)M(Connect,"TryParseRichPresenceLobbyId").Invoke(null,new object[]{payload})==Lobby,true);
        Reset();Outer();Check("actual outer invite action retains success with no error presenter",SelectedCall()&&PopupCalls==0);
        var prior=CultureInfo.CurrentCulture;try{CultureInfo.CurrentCulture=CultureInfo.GetCultureInfo("ar-SA");Reset();var ci=Invite();Check("non-English culture preserves exact selected dispatch",ci.ok&&SelectedCall()&&(Fixed?(string)Fixture.GetField("InvitedConnect",F).GetValue(null)==ConnectText:(ulong)Fixture.GetField("InvitedLobby",F).GetValue(null)==Lobby));}finally{CultureInfo.CurrentCulture=prior;}
        Fake("OverlayUnavailable",1);Reset();var unavailable=Invite();Check("unavailable overlay cannot silently report success or submit dialog",!unavailable.ok&&Count("InviteCalls")==0,true);Check("unavailable overlay yields retryable caught error",!unavailable.ok&&unavailable.error!=null&&unavailable.error.Contains("Shift+Tab")&&unavailable.error.Contains("try inviting again"),true);
        Reset();Outer();Check("actual original outer failure path opens one error presenter",PopupCalls==1&&Count("InviteCalls")==0,true);Check("actual original outer presenter receives retry text and unchanged title",PopupCalls==1&&PopupTitle=="Steam invite failed"&&PopupMessage!=null&&PopupMessage.Contains("Shift+Tab"),true);
        Fake("OverlayUnavailable",0);Reset();var recovered=Invite();Check("later ready click recovers without restarting or reopening host",recovered.ok&&SelectedCall());
        Fake("InviteFault",true);Reset();var fault=Invite();Check("SDK exception is caught with exact original error",!fault.ok&&fault.error=="offline synthetic invitation fault"&&SelectedCall());Outer();Check("SDK exception still reaches actual outer presenter",PopupCalls==1&&PopupTitle=="Steam invite failed");Check("actual SDK error replaces generic UI message",PopupMessage=="offline synthetic invitation fault",true);Fake("InviteFault",false);
        Hook(h,M(Connect,"TryOpenInviteOverlay"),nameof(ForceFailure));ForceError=true;foreach(var e in new string[]{null,""," \t"}){ForcedError=e;Outer();Check("null/empty/whitespace error keeps original fallback: "+(e==null?"null":e.Length.ToString(CultureInfo.InvariantCulture)),PopupCalls==1&&PopupTitle=="Steam invite failed"&&PopupMessage==GenericError);}ForceError=false;
        Reset();Check("individual Steam user ID is rejected before any SDK dialog",!Invite((0x0110000100000000UL + 42000100UL)).ok&&Count("InviteCalls")==0&&Count("OverlayChecks")==0);Check("other lobby ID is rejected before any SDK dialog",!Invite(Lobby+1).ok&&Count("InviteCalls")==0&&Count("OverlayChecks")==0);
        Fake("AppId",480U);Reset();Check("wrong actual application rejects before overlay SDK query",!Invite().ok&&Count("InviteCalls")==0&&Count("OverlayChecks")==0);Fake("AppId",588650U);
        Fake("MemberCount",4);Reset();Check("full lobby rejects before overlay SDK query",!Invite().ok&&Count("InviteCalls")==0&&Count("OverlayChecks")==0);Fake("MemberCount",1);
        Fake("OwnerId",(0x0110000100000000UL + 42000101UL));Reset();Check("changed native lobby owner rejects before overlay SDK query",!Invite().ok&&Count("InviteCalls")==0&&Count("OverlayChecks")==0);Fake("OwnerId",0UL);
        Reset();var thread=Task.Run(()=>Invite()).GetAwaiter().GetResult();Check("off-frame caller is rejected without SDK dialog",!thread.ok&&Count("InviteCalls")==0&&Count("OverlayChecks")==0);
        Fake("AfterMembers",(Action)(()=>cts.Cancel()));Reset();Check("owner cancellation during SDK facts is revalidated before dispatch",!Invite().ok&&Count("InviteCalls")==0);Fake("AfterMembers",null);cts=OwnNet();
        if(Fixed){Fake("AfterOverlayCheck",(Action)(()=>cts.Cancel()));Reset();Check("owner cancellation during availability query is revalidated before dispatch",!Invite().ok&&Count("InviteCalls")==0&&Count("OverlayChecks")==1);Fake("AfterOverlayCheck",null);cts=OwnNet();}
        cts.Cancel();Reset();Check("cancelled network incarnation cannot open any invite dialog",!Invite().ok&&Count("InviteCalls")==0&&Count("OverlayChecks")==0);
        using var process=Process.GetCurrentProcess();Check("no actual Steam native SDK loaded",!process.Modules.Cast<ProcessModule>().Any(m=>m.ModuleName.Equals("steam_api64.dll",StringComparison.OrdinalIgnoreCase)));
    }
}
