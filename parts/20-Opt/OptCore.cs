using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using DeadCellsMultiplayerMod;

// Shared plumbing of the CoopOpt add-on (Alpha2 verification files); copy of LobbyCore, will merge into CoopPack.
// Pins, kill switches, reflection helpers with exact-signature checks, logging, and a per-part fault gate.
public static class OptCore
{
    // M1 PIN (migration design 2.1 row 20, port review 7.1): the base-release pin 378BE6B0 is deleted (TwinCells.dll is the base now).
    // M1 PIN: the hlboot pin A37869A3 is deleted (src/Startup/EnvironmentPins.cs checks hlboot once, at start-up).
    public const BindingFlags S=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.DeclaredOnly;
    public const BindingFlags I=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.DeclaredOnly;
    public static readonly Assembly Mod=typeof(ModEntry).Assembly;

    // M1 PIN (migration design 2.1 row 20, port review 7.1 and risk 2): CheckPins and its state _pinError and _pinsChecked
    // are deleted. CheckPins threw unless typeof(ModEntry).Assembly (TwinCells.dll now) was the release 0.5.1.0 with SHA-256
    // 378BE6B0 ("CoopOpt requires DeadCellsMultiplayerMod 0.5.1 (pinned release)") and hlboot.dat had the pin A37869A3
    // ("CoopOpt requires the pinned native game build"); in TwinCells.dll the first check refuses all of CoopOpt, and the
    // start-up gate checks hlboot once. Its four callers (CoopOpt.Initialize, OptHost.Install, OptClient.Install,
    // OptMinimap.Install) drop the call.
    //
    //
    //
    //
    //
    //
    //
    //
    // M1 PIN: the Hash helper (CoopPackRuntime.PackPins.Sha256) is deleted with the pins it served.

    // COOP_OPT_DISABLE=1 switches everything off; COOP_OPT_<PART>_DISABLE=1 one part (HOST, CLIENT, MINIMAP).
    public static bool Off(string part)=>Environment.GetEnvironmentVariable("COOP_OPT_DISABLE")=="1"||Environment.GetEnvironmentVariable("COOP_OPT_"+part+"_DISABLE")=="1";

    public static Type ModType(string fullName)=>Mod.GetType(fullName,true);
    public static FieldInfo Field(Type type,string name,Type fieldType,bool isStatic)
    {
        var f=type.GetField(name,isStatic?S:I);
        if(f==null||(fieldType!=null&&f.FieldType!=fieldType))throw new InvalidOperationException("Pinned field mismatch: "+type.Name+"."+name);
        return f;
    }
    // Exact signature: static-ness, return type, parameter types. Pass ret=null to skip the return check.
    public static MethodInfo Method(Type type,string name,bool isStatic,Type ret,params Type[] args)
    {
        var m=type.GetMethod(name,isStatic?S:I,null,args,null);
        if(m==null||m.IsStatic!=isStatic||(ret!=null&&m.ReturnType!=ret))throw new InvalidOperationException("Pinned method mismatch: "+type.Name+"."+name);
        return m;
    }
    public static T Delegate<T>(MethodInfo m) where T:Delegate=>(T)System.Delegate.CreateDelegate(typeof(T),m);

    public static void Info(string template,params object[] args){try{Serilog.Log.Information("[CoopOpt] "+template,args);}catch{}}
    public static void Warn(string template,params object[] args){try{Serilog.Log.Warning("[CoopOpt] "+template,args);}catch{}}
    public static readonly Action<string> GateSink=text=>Warn("{Text}",text);// M1 GATE (gaps G2-B11-1, G8-P-7: the reviewed Sink form of LobbyCore, parity-rules.tsv gate-sink): TwinCells.Platform.FaultGate.Fail(Exception) composes SRC's text "<name> fault[; part switched off for this session]: <message>" (the deleted OptFaultGate.Fail below) and logs the first fault and every fault once tripped; Warn adds the [CoopOpt] prefix as before
}
// M1 GATE (migration design 1.5, 2.2 row 20): the part's own global OptFaultGate class is deleted; its seven gates are TwinCells.Platform.FaultGate
// with FaultPolicies.Standard (8 consecutive or 64 in total) and the Sink OptCore.GateSink. The SRC class, one comment line per line:
// public sealed class OptFaultGate
// {
//     readonly string _name;int _consecutive;long _total;
//     public volatile bool Tripped;
//     public OptFaultGate(string name){_name=name;}
//     public long Faults=>Interlocked.Read(ref _total);
//     public void Ok(){_consecutive=0;}
//     public bool Fail(Exception e)
//     {
//         long n=Interlocked.Increment(ref _total);
//         if(++_consecutive>=8||n>=64)Tripped=true;
//         if(n==1||Tripped)OptCore.Warn("{Part} fault{Off}: {Error}",_name,Tripped?"; part switched off for this session":"",e.GetBaseException().Message);
//         return Tripped;
//     }
// }
