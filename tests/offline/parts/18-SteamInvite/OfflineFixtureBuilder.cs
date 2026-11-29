using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
public static class SteamInviteOfflineFixtureBuilder
{
    public static void Build(string original,string output)
    {
        using var a=AssemblyDefinition.ReadAssembly(original);var m=a.MainModule;
        var fixture=new TypeDefinition("Steamworks","OfflineFixture",TypeAttributes.Public|TypeAttributes.Abstract|TypeAttributes.Sealed,m.TypeSystem.Object);m.Types.Add(fixture);
        FieldDefinition Field(string name,TypeReference type){var f=new FieldDefinition(name,FieldAttributes.Public|FieldAttributes.Static,type);fixture.Fields.Add(f);return f;}
        var fail=Field("FailName",m.TypeSystem.String);var remain=Field("FailuresRemaining",m.TypeSystem.Int32);var thread=Field("LastThread",m.TypeSystem.Int32);
        var presence=Field("PresenceCalls",m.TypeSystem.Int32);var leaves=Field("LeaveCalls",m.TypeSystem.Int32);var invites=Field("InviteCalls",m.TypeSystem.Int32);
        var capacity=Field("Capacity",m.TypeSystem.Int32);var invited=Field("InvitedLobby",m.TypeSystem.UInt64);
        var connectInvites=Field("ConnectInviteCalls",m.TypeSystem.Int32);var invitedConnect=Field("InvitedConnect",m.TypeSystem.String);
        var overlayUnavailable=Field("OverlayUnavailable",m.TypeSystem.Int32);var overlayChecks=Field("OverlayChecks",m.TypeSystem.Int32);
        var inviteFault=Field("InviteFault",m.TypeSystem.Boolean);var afterOverlayCheck=Field("AfterOverlayCheck",m.ImportReference(typeof(Action)));
        var afterMembers=Field("AfterMembers",m.ImportReference(typeof(Action)));
        var appId=Field("AppId",m.TypeSystem.UInt32);
        var appCalls=Field("AppIdCalls",m.TypeSystem.Int32);var appThread=Field("AppIdThread",m.TypeSystem.Int32);
        var memberCount=Field("MemberCount",m.TypeSystem.Int32);var memberLimit=Field("MemberLimit",m.TypeSystem.Int32);var ownerId=Field("OwnerId",m.TypeSystem.UInt64);
        var accept=new MethodDefinition("Accept",MethodAttributes.Public|MethodAttributes.Static,m.TypeSystem.Boolean);accept.Parameters.Add(new ParameterDefinition(m.TypeSystem.String));fixture.Methods.Add(accept);var il=accept.Body.GetILProcessor();
        il.Emit(OpCodes.Call,m.ImportReference(typeof(Environment).GetProperty("CurrentManagedThreadId").GetMethod));il.Emit(OpCodes.Stsfld,thread);
        var yes=Instruction.Create(OpCodes.Ldc_I4_1);il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldsfld,fail);il.Emit(OpCodes.Call,m.ImportReference(typeof(string).GetMethod("op_Equality",new[]{typeof(string),typeof(string)})));il.Emit(OpCodes.Brfalse,yes);
        il.Emit(OpCodes.Ldsfld,remain);il.Emit(OpCodes.Ldc_I4_0);il.Emit(OpCodes.Ble,yes);il.Emit(OpCodes.Ldsfld,remain);il.Emit(OpCodes.Ldc_I4_1);il.Emit(OpCodes.Sub);il.Emit(OpCodes.Stsfld,remain);il.Emit(OpCodes.Ldc_I4_0);il.Emit(OpCodes.Ret);il.Append(yes);il.Emit(OpCodes.Ret);
        MethodDefinition Method(string type,string name)=>m.Types.Single(x=>x.FullName=="Steamworks."+type).Methods.Single(x=>x.Name==name);
        ILProcessor Reset(MethodDefinition x){x.Body=new MethodBody(x);return x.Body.GetILProcessor();}
        void Increment(ILProcessor p,FieldDefinition f){p.Emit(OpCodes.Ldsfld,f);p.Emit(OpCodes.Ldc_I4_1);p.Emit(OpCodes.Add);p.Emit(OpCodes.Stsfld,f);}
        void DialogFault(ILProcessor p){var next=Instruction.Create(OpCodes.Nop);p.Emit(OpCodes.Ldsfld,inviteFault);p.Emit(OpCodes.Brfalse,next);p.Emit(OpCodes.Ldstr,"offline synthetic invitation fault");p.Emit(OpCodes.Newobj,m.ImportReference(typeof(InvalidOperationException).GetConstructor(new[]{typeof(string)})));p.Emit(OpCodes.Throw);p.Append(next);}
        foreach(var name in new[]{"SetLobbyJoinable","SetLobbyType","SetLobbyData"}){
            var p=Reset(Method("SteamMatchmaking",name));if(name=="SetLobbyData"){p.Emit(OpCodes.Ldstr,"data:");p.Emit(OpCodes.Ldarg_1);p.Emit(OpCodes.Call,m.ImportReference(typeof(string).GetMethod("Concat",new[]{typeof(string),typeof(string)})));}else p.Emit(OpCodes.Ldstr,name);
            p.Emit(OpCodes.Call,accept);p.Emit(OpCodes.Ret);
        }
        {var p=Reset(Method("SteamFriends","SetRichPresence"));Increment(p,presence);p.Emit(OpCodes.Ldstr,"presence");p.Emit(OpCodes.Call,accept);p.Emit(OpCodes.Ret);}
        {var p=Reset(Method("SteamFriends","ClearRichPresence"));p.Emit(OpCodes.Ret);}
        {var p=Reset(Method("SteamMatchmaking","LeaveLobby"));Increment(p,leaves);p.Emit(OpCodes.Ret);}
        {var p=Reset(Method("SteamFriends","GetPersonaName"));p.Emit(OpCodes.Ldstr,"offline-fixture");p.Emit(OpCodes.Ret);}
        {var x=Method("SteamUtils","GetAppID");var p=Reset(x);Increment(p,appCalls);p.Emit(OpCodes.Call,m.ImportReference(typeof(Environment).GetProperty("CurrentManagedThreadId").GetMethod));p.Emit(OpCodes.Stsfld,appThread);x.Body.InitLocals=true;var v=new VariableDefinition(x.ReturnType);x.Body.Variables.Add(v);var field=m.Types.Single(t=>t.FullName=="Steamworks.AppId_t").Fields.Single(f=>f.Name=="m_AppId");p.Emit(OpCodes.Ldloca,v);p.Emit(OpCodes.Initobj,x.ReturnType);p.Emit(OpCodes.Ldloca,v);p.Emit(OpCodes.Ldsfld,appId);var nonzero=Instruction.Create(OpCodes.Ldsfld,appId);var store=Instruction.Create(OpCodes.Stfld,field);p.Emit(OpCodes.Brtrue,nonzero);p.Emit(OpCodes.Ldc_I4,588650);p.Emit(OpCodes.Br,store);p.Append(nonzero);p.Append(store);p.Emit(OpCodes.Ldloc,v);p.Emit(OpCodes.Ret);}
        var steamId=m.Types.Single(x=>x.FullName=="Steamworks.CSteamID");var steamIdValue=steamId.Fields.Single(x=>x.Name=="m_SteamID");
        {var x=Method("SteamUser","GetSteamID");var p=Reset(x);x.Body.InitLocals=true;var v=new VariableDefinition(x.ReturnType);x.Body.Variables.Add(v);p.Emit(OpCodes.Ldloca,v);p.Emit(OpCodes.Initobj,x.ReturnType);p.Emit(OpCodes.Ldloca,v);p.Emit(OpCodes.Ldc_I8,(0x0110000100000000L + 42000100L));p.Emit(OpCodes.Stfld,steamIdValue);p.Emit(OpCodes.Ldloc,v);p.Emit(OpCodes.Ret);}
        {var x=Method("SteamMatchmaking","GetLobbyOwner");var p=Reset(x);x.Body.InitLocals=true;var v=new VariableDefinition(x.ReturnType);x.Body.Variables.Add(v);p.Emit(OpCodes.Ldloca,v);p.Emit(OpCodes.Initobj,x.ReturnType);p.Emit(OpCodes.Ldloca,v);p.Emit(OpCodes.Ldsfld,ownerId);var nonzero=Instruction.Create(OpCodes.Ldsfld,ownerId);var store=Instruction.Create(OpCodes.Stfld,steamIdValue);p.Emit(OpCodes.Conv_U8);p.Emit(OpCodes.Brtrue,nonzero);p.Emit(OpCodes.Ldc_I8,(0x0110000100000000L + 42000100L));p.Emit(OpCodes.Br,store);p.Append(nonzero);p.Append(store);p.Emit(OpCodes.Ldloc,v);p.Emit(OpCodes.Ret);}
        foreach(var n in new[]{"GetNumLobbyMembers","GetLobbyMemberLimit"}){var p=Reset(Method("SteamMatchmaking",n));if(n=="GetNumLobbyMembers"){var next=Instruction.Create(OpCodes.Nop);p.Emit(OpCodes.Ldsfld,afterMembers);p.Emit(OpCodes.Brfalse,next);p.Emit(OpCodes.Ldsfld,afterMembers);p.Emit(OpCodes.Callvirt,m.ImportReference(typeof(Action).GetMethod("Invoke")));p.Append(next);}var f=n=="GetNumLobbyMembers"?memberCount:memberLimit;var nonzero=Instruction.Create(OpCodes.Ldsfld,f);p.Emit(OpCodes.Ldsfld,f);p.Emit(OpCodes.Brtrue,nonzero);p.Emit(OpCodes.Ldc_I4,n=="GetNumLobbyMembers"?1:4);p.Emit(OpCodes.Ret);p.Append(nonzero);p.Emit(OpCodes.Ret);}
        {var p=Reset(Method("SteamFriends","ActivateGameOverlayInviteDialog"));Increment(p,invites);DialogFault(p);p.Emit(OpCodes.Ldarga_S,(byte)0);p.Emit(OpCodes.Ldfld,steamIdValue);p.Emit(OpCodes.Stsfld,invited);p.Emit(OpCodes.Ret);}
        {var p=Reset(Method("SteamFriends","ActivateGameOverlayInviteDialogConnectString"));Increment(p,invites);Increment(p,connectInvites);DialogFault(p);p.Emit(OpCodes.Ldarg_0);p.Emit(OpCodes.Stsfld,invitedConnect);p.Emit(OpCodes.Ldarg_0);p.Emit(OpCodes.Ldc_I4,15);p.Emit(OpCodes.Callvirt,m.ImportReference(typeof(string).GetMethod("Substring",new[]{typeof(int)})));p.Emit(OpCodes.Call,m.ImportReference(typeof(System.Globalization.CultureInfo).GetProperty("InvariantCulture").GetMethod));p.Emit(OpCodes.Call,m.ImportReference(typeof(ulong).GetMethod("Parse",new[]{typeof(string),typeof(IFormatProvider)})));p.Emit(OpCodes.Stsfld,invited);p.Emit(OpCodes.Ret);}
        {var p=Reset(Method("SteamUtils","IsOverlayEnabled"));Increment(p,overlayChecks);var next=Instruction.Create(OpCodes.Ldsfld,overlayUnavailable);p.Emit(OpCodes.Ldsfld,afterOverlayCheck);p.Emit(OpCodes.Brfalse,next);p.Emit(OpCodes.Ldsfld,afterOverlayCheck);p.Emit(OpCodes.Callvirt,m.ImportReference(typeof(Action).GetMethod("Invoke")));p.Append(next);p.Emit(OpCodes.Ldc_I4_0);p.Emit(OpCodes.Ceq);p.Emit(OpCodes.Ret);}
        {var x=Method("SteamMatchmaking","CreateLobby");var p=Reset(x);p.Emit(OpCodes.Ldarg_1);p.Emit(OpCodes.Stsfld,capacity);x.Body.InitLocals=true;var v=new VariableDefinition(x.ReturnType);x.Body.Variables.Add(v);p.Emit(OpCodes.Ldloca,v);p.Emit(OpCodes.Initobj,x.ReturnType);p.Emit(OpCodes.Ldloc,v);p.Emit(OpCodes.Ret);}
        a.Write(output);
    }
}
