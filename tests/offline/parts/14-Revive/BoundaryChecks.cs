using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Newtonsoft.Json;
using Entity=dc.Entity;
using dc.tool.atk;

public static class CoopReviveBoundaryChecks
{
    static int Calls;
    static Exception OriginalError;
    static readonly List<object> Rows=new List<object>();
    static int Failures;
    static void Check(string name,bool pass){Rows.Add(new{name,pass});if(!pass)Failures++;}
    static void Original(Entity target,AttackData attack)
    {Calls++;if(target!=null || attack!=null)throw new InvalidOperationException("Typed null arguments were changed");if(OriginalError!=null)throw OriginalError;}
    static Exception Root(Exception error){while(error is TargetInvocationException x && x.InnerException!=null)error=x.InnerException;return error;}
    static void Invoke(Delegate handler,Delegate original)=>handler.DynamicInvoke(original,null,null);
    static Delegate MakeOriginal(Type type)
    {
        var dm=new DynamicMethod("ManagedOnly_ActualNativeOriginalABI",typeof(void),new[]{typeof(Entity),typeof(AttackData)},typeof(CoopReviveBoundaryChecks),true);var il=dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Call,typeof(CoopReviveBoundaryChecks).GetMethod("Original",BindingFlags.Static|BindingFlags.NonPublic));il.Emit(OpCodes.Ret);return dm.CreateDelegate(type);
    }
    static ReviveIdentity Valid()=>new ReviveIdentity{Downed=true,ActiveNet=true,ActiveRole=true,HeroValid=true,StableOwner=true,Target=11,Hero=11,GameHero=11,TargetLevel=22,HeroLevel=22,CurrentLevel=22,HeroGame=33,CurrentGame=33};
    public static string Run()
    {
        Rows.Clear();Failures=0;
        var shape=ReviveNativeAbi.Validate(typeof(Entity).Assembly.GetType("dc.Hook_Entity",true).GetEvent("applyAttackResult"));
        Check("Actual pinned handler and original delegate ABI",shape.Handler!=null && shape.Original!=null);
        var nativeOriginal=MakeOriginal(shape.Original);var forward=ReviveNativeAbi.MakeForwarder(shape.Original);
        Calls=0;OriginalError=null;var handler=ReviveNativeAbi.MakeHandler(shape.Handler,new ReviveDamageBoundary(_=>false,forward,null,null));Invoke(handler,nativeOriginal);Check("Actual native delegate types forward original exactly once",Calls==1);
        Calls=0;handler=ReviveNativeAbi.MakeHandler(shape.Handler,new ReviveDamageBoundary(_=>true,forward,null,null));Invoke(handler,nativeOriginal);Check("Verified downed classification suppresses original",Calls==0);
        Calls=0;int predicateErrors=0;handler=ReviveNativeAbi.MakeHandler(shape.Handler,new ReviveDamageBoundary(_=>throw new Exception("classification"),forward,null,_=>predicateErrors++));Invoke(handler,nativeOriginal);Check("Predicate exception fails open once",Calls==1 && predicateErrors==1);
        Calls=0;handler=ReviveNativeAbi.MakeHandler(shape.Handler,new ReviveDamageBoundary(_=>false,forward,_=>throw new Exception("observer"),null));Invoke(handler,nativeOriginal);Check("Observer exception leaves forwarding intact",Calls==1);
        Calls=0;var sentinel=new InvalidOperationException("original identity sentinel");OriginalError=sentinel;Exception caught=null;
        try{Invoke(handler,nativeOriginal);}catch(Exception ex){caught=Root(ex);}Check("Original exception object preserved through actual delegate types",Calls==1 && ReferenceEquals(caught,sentinel));
        Calls=0;caught=null;handler=ReviveNativeAbi.MakeHandler(shape.Handler,new ReviveDamageBoundary(_=>throw new Exception("classification"),forward,_=>throw new Exception("observer"),_=>throw new Exception("error observer")));
        try{Invoke(handler,nativeOriginal);}catch(Exception ex){caught=Root(ex);}Check("Predicate and observer failures never replace original exception",Calls==1 && ReferenceEquals(caught,sentinel));OriginalError=null;
        var s=Valid();Check("Exact current native fake-dead identity",ReviveIdentity.ShouldSuppress(s));
        s=Valid();s.Downed=false;Check("Living hero forwards",!ReviveIdentity.ShouldSuppress(s));
        s=Valid();s.ActiveNet=false;Check("Offline forwards",!ReviveIdentity.ShouldSuppress(s));
        s=Valid();s.ActiveRole=false;Check("Inactive role forwards",!ReviveIdentity.ShouldSuppress(s));
        s=Valid();s.HeroValid=false;Check("Destroyed/invalid hero forwards",!ReviveIdentity.ShouldSuppress(s));
        s=Valid();s.StableOwner=false;Check("Replaced owner or network forwards",!ReviveIdentity.ShouldSuppress(s));
        s=Valid();s.Target=99;Check("Other entity forwards",!ReviveIdentity.ShouldSuppress(s));
        s=Valid();s.Target=0;Check("Null native pointer forwards",!ReviveIdentity.ShouldSuppress(s));
        s=Valid();s.GameHero=99;Check("Replaced current game hero forwards",!ReviveIdentity.ShouldSuppress(s));
        s=Valid();s.CurrentLevel=99;Check("Old native level forwards",!ReviveIdentity.ShouldSuppress(s));
        s=Valid();s.TargetLevel=99;Check("Foreign target level forwards",!ReviveIdentity.ShouldSuppress(s));
        s=Valid();s.CurrentGame=99;Check("Old native game forwards",!ReviveIdentity.ShouldSuppress(s));
        // M1 B5a (derived): the part's own base/proxy/hlboot pin check VerifyPinnedFiles is deleted (M1 PIN/PROXYV; the start-up gate's EnvironmentPins and G8's member list replace it), so the check asserts it is gone
        Check("Actual original/proxy/native file pins",typeof(CoopReviveFix).GetMethod("VerifyPinnedFiles",BindingFlags.Static|BindingFlags.NonPublic)==null && typeof(CoopReviveFix).GetMethod("Hash",BindingFlags.Static|BindingFlags.NonPublic)==null);
        Check("No registration or game initialization performed",!CoopReviveFix.Ready && !CoopReviveFix.Disabled);
        return JsonConvert.SerializeObject(new{result=Failures==0?"PASS":"FAIL",failures=Failures,checks=Rows,handlerType=shape.Handler.FullName,originalType=shape.Original.FullName,gameLaunched=false,nativeHookRegistered=false,nativeDamageInvoked=false,
            limit="Managed actual delegate ABI uses null native arguments; scalar classification cases. Actual native object translation and health behavior require root-owned game A/B."},Formatting.Indented);
    }
}
