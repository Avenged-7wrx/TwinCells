using System;
using System.Collections.Generic;
using System.Reflection;

// Managed checks of source\PadFixNativeAbi.cs: the emitted orig forwarders and hook handlers, run on model delegates of the
// three hook shapes the part uses (GameProxy's are the same shapes over game types; Test-Proxy.ps1 pins those shapes):
//   load          R Invoke(orig)            orig: R Invoke()
//   get_name      R Invoke(orig, A1)        orig: R Invoke(A1)
//   onPadEnabled  void Invoke(orig, A1)     orig: void Invoke(A1)
public delegate string PadFixModelOrigLoad();
public delegate string PadFixModelHookLoad(PadFixModelOrigLoad orig);
public delegate string PadFixModelOrigName(PadFixModelPad pad);
public delegate string PadFixModelHookName(PadFixModelOrigName orig,PadFixModelPad pad);
public delegate void PadFixModelOrigPad(PadFixModelPad controller);
public delegate void PadFixModelHookPad(PadFixModelOrigPad orig,PadFixModelPad controller);
public delegate int PadFixModelOrigOther(PadFixModelPad pad);
public delegate int PadFixModelHookOther(PadFixModelOrigOther orig,PadFixModelPad pad);
// A handler with one parameter too many (its orig has the expected shape) and a handler whose orig returns another type.
public delegate string PadFixModelHookExtra(PadFixModelOrigName orig,PadFixModelPad pad,int extra);
public delegate string PadFixModelHookMixed(PadFixModelOrigOther orig,PadFixModelPad pad);
// A handler that returns another type than its (correct) orig, and one whose own argument differs from its (correct) orig's.
public delegate int PadFixModelHookIntReturn(PadFixModelOrigName orig,PadFixModelPad pad);
public delegate string PadFixModelHookObjectArg(PadFixModelOrigName orig,object pad);
public sealed class PadFixModelPad{public string Name;public int Enabled;}
public static class PadFixModelHooks
{
    public static event PadFixModelHookLoad load;
    public static event PadFixModelHookName get_name;
    public static event PadFixModelHookPad onPadEnabled;
    public static event PadFixModelHookOther other;
    public static event PadFixModelHookExtra extra;
    public static event PadFixModelHookMixed mixed;
    public static event PadFixModelHookIntReturn intReturn;
    public static event PadFixModelHookObjectArg objectArg;
    public static string RaiseLoad(PadFixModelOrigLoad orig)=>load(orig);
    public static string RaiseName(PadFixModelOrigName orig,PadFixModelPad pad)=>get_name(orig,pad);
    public static void RaisePad(PadFixModelOrigPad orig,PadFixModelPad c)=>onPadEnabled(orig,c);
    public static int Count=>(load?.GetInvocationList().Length??0)+(get_name?.GetInvocationList().Length??0)+(onPadEnabled?.GetInvocationList().Length??0)+(other?.GetInvocationList().Length??0)
        +(extra?.GetInvocationList().Length??0)+(mixed?.GetInvocationList().Length??0)+(intReturn?.GetInvocationList().Length??0)+(objectArg?.GetInvocationList().Length??0);
}
public sealed class PadFixModelInstanceHooks{public event PadFixModelHookName get_name;public void Touch(){get_name?.Invoke(null,null);}}
// Boundaries of the same form as the part's (forward first, then add).
public sealed class PadFixModelLoadBoundary
{
    public Func<object,string> Orig;public int Calls;public object LastOrig;
    public string Invoke(object orig){Calls++;LastOrig=orig;return Orig(orig)+"+load";}
}
public sealed class PadFixModelNameBoundary
{
    public Func<object,PadFixModelPad,string> Orig;public int Calls;
    public string Invoke(object orig,PadFixModelPad pad){Calls++;var raw=Orig(orig,pad);return PadFixRules.MapPadName(raw)??raw;}
    public static string Static(object orig,PadFixModelPad pad)=>null;
    public int WrongReturn(object orig,PadFixModelPad pad)=>0;
    public string WrongFirst(string orig,PadFixModelPad pad)=>null;
}
public sealed class PadFixModelPadBoundary
{
    public Action<object,PadFixModelPad> Orig;public int Calls;
    public void Invoke(object orig,PadFixModelPad c){Orig(orig,c);Calls++;}
}

public static class PadFixAbiChecks
{
    static int _fail,_count;
    static void Is(bool ok,string what){_count++;if(!ok){_fail++;Console.WriteLine("  FAIL "+what);}}
    static void Eq<T>(T actual,T expected,string what){_count++;if(!EqualityComparer<T>.Default.Equals(actual,expected)){_fail++;Console.WriteLine("  FAIL "+what+": got <"+actual+"> want <"+expected+">");}}
    static bool Throws(Action a){try{a();return false;}catch{return true;}}
    const BindingFlags S=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static;
    static EventInfo Ev(string name)=>typeof(PadFixModelHooks).GetEvent(name,S);

    public static int Run()
    {
        _fail=0;_count=0;
        Shapes();Load();Name();Pad();
        Console.WriteLine("  PadFixAbiChecks: "+_count+" checks, "+_fail+" failed");
        return _fail;
    }

    static void Shapes()
    {
        var s=PadFixNativeAbi.Validate(Ev("get_name"),typeof(string),typeof(PadFixModelPad));
        Eq(s.Handler,typeof(PadFixModelHookName),"handler type");Eq(s.Original,typeof(PadFixModelOrigName),"original type");Eq(s.Return,typeof(string),"return");
        Eq(s.Args.Length,1,"args");Eq(s.OriginalInvoke,typeof(PadFixModelOrigName).GetMethod("Invoke"),"original invoke");
        Is(Throws(()=>PadFixNativeAbi.Validate(Ev("get_name"),typeof(object),typeof(PadFixModelPad))),"wrong return refused");
        Is(Throws(()=>PadFixNativeAbi.Validate(Ev("get_name"),typeof(string))),"missing arg refused");
        Is(Throws(()=>PadFixNativeAbi.Validate(Ev("get_name"),typeof(string),typeof(object))),"wrong arg type refused");
        Is(Throws(()=>PadFixNativeAbi.Validate(Ev("get_name"),typeof(string),typeof(PadFixModelPad),typeof(int))),"extra arg refused");
        Is(Throws(()=>PadFixNativeAbi.Validate(Ev("other"),typeof(string),typeof(PadFixModelPad))),"other return refused");
        Is(Throws(()=>PadFixNativeAbi.Validate(Ev("extra"),typeof(string),typeof(PadFixModelPad))),"handler with an extra parameter refused");
        Is(Throws(()=>PadFixNativeAbi.Validate(Ev("mixed"),typeof(string),typeof(PadFixModelPad))),"orig of another return type refused");
        Is(Throws(()=>PadFixNativeAbi.Validate(Ev("intReturn"),typeof(string),typeof(PadFixModelPad))),"handler of another return type refused");
        Is(Throws(()=>PadFixNativeAbi.Validate(Ev("objectArg"),typeof(string),typeof(PadFixModelPad))),"handler of another argument type refused");
        Is(Throws(()=>PadFixNativeAbi.Validate(null,typeof(string))),"null event refused");
        Is(Throws(()=>PadFixNativeAbi.Validate(typeof(PadFixModelInstanceHooks).GetEvent("get_name"),typeof(string),typeof(PadFixModelPad))),"instance event refused");
        var l=PadFixNativeAbi.Validate(Ev("load"),typeof(string));Eq(l.Args.Length,0,"load args");Eq(l.Original,typeof(PadFixModelOrigLoad),"load original");
        var p=PadFixNativeAbi.Validate(Ev("onPadEnabled"),typeof(void),typeof(PadFixModelPad));Eq(p.Original,typeof(PadFixModelOrigPad),"pad original");
        Is(Throws(()=>PadFixNativeAbi.Validate(Ev("onPadEnabled"),typeof(string),typeof(PadFixModelPad))),"void refused as string");
        // Validate copies the argument list.
        var args=new[]{typeof(PadFixModelPad)};var c=PadFixNativeAbi.Validate(Ev("get_name"),typeof(string),args);args[0]=typeof(int);Eq(c.Args[0],typeof(PadFixModelPad),"args copied");
    }

    static void Load()
    {
        var s=PadFixNativeAbi.Validate(Ev("load"),typeof(string));
        var fwd=PadFixNativeAbi.Forwarder<Func<object,string>>(s);
        int origCalls=0;PadFixModelOrigLoad orig=()=>{origCalls++;return "options";};
        Eq(fwd(orig),"options","load forwarder calls orig");Eq(origCalls,1,"orig once");
        Is(Throws(()=>fwd(new object())),"load forwarder refuses a foreign orig (castclass)");
        Is(Throws(()=>PadFixNativeAbi.Forwarder<Func<object,object>>(s)),"forwarder return shape refused");
        Is(Throws(()=>PadFixNativeAbi.Forwarder<Func<string,string>>(s)),"forwarder first param refused");
        Is(Throws(()=>PadFixNativeAbi.Forwarder<Func<object,int,string>>(s)),"forwarder arity refused");
        var b=new PadFixModelLoadBoundary{Orig=fwd};
        var h=PadFixNativeAbi.Handler(s,b,typeof(PadFixModelLoadBoundary).GetMethod("Invoke"));
        Eq(h.GetType(),typeof(PadFixModelHookLoad),"load handler type");Eq(h.Target,(object)b,"handler closed over the boundary");
        s.Event.AddEventHandler(null,h);
        try
        {
            Eq(PadFixModelHooks.RaiseLoad(orig),"options+load","raised load through the boundary");Eq(b.Calls,1,"boundary called once");Eq(origCalls,2,"orig called by the boundary");
            Eq(b.LastOrig,(object)orig,"the orig object reaches the boundary unchanged");
        }
        finally{s.Event.RemoveEventHandler(null,h);}
        Eq(PadFixModelHooks.Count,0,"handler removed");
    }

    static void Name()
    {
        var s=PadFixNativeAbi.Validate(Ev("get_name"),typeof(string),typeof(PadFixModelPad));
        var fwd=PadFixNativeAbi.Forwarder<Func<object,PadFixModelPad,string>>(s);
        PadFixModelOrigName orig=pad=>pad?.Name;
        var pad=new PadFixModelPad{Name="DualSense Wireless Controller"};
        Eq(fwd(orig,pad),"DualSense Wireless Controller","name forwarder passes the pad");
        Is(Throws(()=>PadFixNativeAbi.Forwarder<Func<object,object,string>>(s)),"forwarder arg type refused");
        var b=new PadFixModelNameBoundary{Orig=fwd};
        var invoke=typeof(PadFixModelNameBoundary).GetMethod("Invoke");
        var h=PadFixNativeAbi.Handler(s,b,invoke);Eq(h.GetType(),typeof(PadFixModelHookName),"name handler type");
        s.Event.AddEventHandler(null,h);
        try
        {
            Eq(PadFixModelHooks.RaiseName(orig,pad),"PS5 DualSense Wireless Controller","DualSense renamed through the hook");
            Eq(PadFixModelHooks.RaiseName(orig,new PadFixModelPad{Name="Xbox Series X Controller"}),"Xbox Series X Controller","Xbox kept through the hook");
            Eq(PadFixModelHooks.RaiseName(orig,null),null,"null pad passes");
            Eq(b.Calls,3,"three calls");
        }
        finally{s.Event.RemoveEventHandler(null,h);}
        Is(Throws(()=>PadFixNativeAbi.Handler(s,b,typeof(PadFixModelNameBoundary).GetMethod("Static"))),"static target refused");
        Is(Throws(()=>PadFixNativeAbi.Handler(s,b,typeof(PadFixModelNameBoundary).GetMethod("WrongReturn"))),"wrong return target refused");
        Is(Throws(()=>PadFixNativeAbi.Handler(s,b,typeof(PadFixModelNameBoundary).GetMethod("WrongFirst"))),"non-object orig target refused");
        Is(Throws(()=>PadFixNativeAbi.Handler(s,new PadFixModelLoadBoundary(),invoke)),"target of another type refused");
        Is(Throws(()=>PadFixNativeAbi.Handler(s,null,invoke)),"null target refused");
        Is(Throws(()=>PadFixNativeAbi.Handler(s,b,typeof(PadFixModelLoadBoundary).GetMethod("Invoke"))),"invoke of another shape refused");
    }

    static void Pad()
    {
        var s=PadFixNativeAbi.Validate(Ev("onPadEnabled"),typeof(void),typeof(PadFixModelPad));
        var fwd=PadFixNativeAbi.Forwarder<Action<object,PadFixModelPad>>(s);
        PadFixModelOrigPad orig=c=>{if(c!=null)c.Enabled++;};
        var pad=new PadFixModelPad();fwd(orig,pad);Eq(pad.Enabled,1,"void forwarder calls orig");
        var b=new PadFixModelPadBoundary{Orig=fwd};
        var h=PadFixNativeAbi.Handler(s,b,typeof(PadFixModelPadBoundary).GetMethod("Invoke"));Eq(h.GetType(),typeof(PadFixModelHookPad),"pad handler type");
        s.Event.AddEventHandler(null,h);
        try{PadFixModelHooks.RaisePad(orig,pad);Eq(pad.Enabled,2,"orig through the hook");Eq(b.Calls,1,"boundary after orig");}
        finally{s.Event.RemoveEventHandler(null,h);}
        Eq(PadFixModelHooks.Count,0,"pad handler removed");
    }
}
