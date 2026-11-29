using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

// Pins of CoopBranchVisibilityFix (PLAN-ALPHA2.md section 4 rules 1-2).
// Base mod: the release DLL 378BE6B0 by file hash, and every patched or invoked method by IL length + SHA-256 of its body
// (Get-BaseIlPins.ps1 reproduces the values from the audit copy's DLL; the lengths equal the release IL dump headers).
// GameProxy: symbolic only, never the raw file hash (issue 14): each proxy member this part reads or calls is checked by its
// generated shape against the loaded proxy: a field getter must read the named Haxe field, a method must bind the named
// native function index (f@N of hlboot A37869A3), a constructor the named native type index. The list itself is hashed
// into SymbolicPin so a changed list is visible in the log and the manifest.
public static class CoopBranchVisibilityPins
{
    // M1 PIN (migration design 2.1 row 23): BasePin 378BE6B0 (the release DLL, TwinCells.dll now) and NativePin A37869A3 (hlboot,
    // checked once at start-up by src/Startup/EnvironmentPins.cs) are deleted with RequireExactBinaries.
    const BindingFlags S=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static;
    const BindingFlags I=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;

    // Patched (postfix / transpiler) and invoked base-mod methods. Release IL dump line of each in the comment.
    // M1 PIN (migration design 2.1 row 23, 1.2 "pin files ... edited": Base resolution and the symbolic table stay, hashes and IL
    // reads go): the IL length and SHA-256 constants of the eight patched or invoked base methods (ComputeLevelBranchToken,
    // ShouldKeepRemoteKingVisibleInRoom, ApplyRemoteDownedGhostPositions, FindNearestReviveTarget, Kinghead.
    // UpdateHeadFxWithKingContext, OnFrameUpdate, QueueClientDisposeWithTransition, TryGetClientIndex) are deleted; G6 forbids
    // a 64-hex literal outside EnvironmentPins and GetILAsByteArray. Those bodies are TwinCells.dll's own legacy code now
    // (G-IL pins them against the release). These comment lines keep the SRC line numbers.
    //
    //

    // name -> (kind, expected): F = field getter of that Haxe field, N = native function index, T = native type index (ctor).
    public static readonly (Type Owner,string Member,char Kind,string Expected)[] Symbolic=
    {
        (typeof(dc.pr.Level),"get_isSubLevel",'F',"isSubLevel"),(typeof(dc.pr.Level),"get_isSecret",'F',"isSecret"),
        (typeof(dc.pr.Level),"get_map",'F',"map"),(typeof(dc.pr.Level),"get___uid",'F',"__uid"),
        (typeof(dc.level.LevelMap),"get_id",'F',"id"),(typeof(dc.level.LevelMap),"get_seed",'F',"seed"),
        (typeof(dc.level.LevelMap),"get_wid",'F',"wid"),(typeof(dc.level.LevelMap),"get_hei",'F',"hei"),
        (typeof(dc.level.LevelMap),"get_rooms",'F',"rooms"),
        (typeof(dc.level.Room),"get_isZChild",'F',"isZChild"),(typeof(dc.level.Room),"get_zLinks",'F',"zLinks"),
        (typeof(dc.ui.hud.MiniMap),"get_trackers",'F',"trackers"),(typeof(dc.ui.hud.MiniMap),"get_isFullscreen",'F',"isFullscreen"),
        (typeof(dc.ui.hud.MiniMap),"get_baseScale",'F',"baseScale"),
        (typeof(dc.ui.hud.MMTracker),"get_e",'F',"e"),(typeof(dc.ui.hud.MMTracker),"get_dot",'F',"dot"),(typeof(dc.ui.hud.MMTracker),"get_icons",'F',"icons"),
        (typeof(dc.h2d.BatchElement),"get_t",'F',"t"),(typeof(dc.h2d.BatchElement),"get_batch",'F',"batch"),
        (typeof(dc.h2d.BatchElement),"remove",'N',"1162"),(typeof(dc.h2d.BatchElement),".ctor",'T',"308"),
        (typeof(dc.h2d.SpriteBatch),"add",'N',"1412"),
        (typeof(dc.tool.HeroHead),"get_headNormalSb",'F',"headNormalSb"),(typeof(dc.tool.HeroHead),"get_headAddSb",'F',"headAddSb"),
        (typeof(dc.Entity),"get_cx",'F',"cx"),(typeof(dc.Entity),"get_cy",'F',"cy"),(typeof(dc.Entity),"get_visible",'F',"visible"),
        (typeof(dc.Entity),"get_destroyed",'F',"destroyed"),(typeof(dc.Entity),"get__level",'F',"_level"),
    };
    public static string SymbolicPin=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Symbolic.Select(s=>s.Owner.FullName+"::"+s.Member+"|"+s.Kind+"|"+s.Expected).OrderBy(x=>x,StringComparer.Ordinal)))));

    // M1 PIN: the Hash helper (CoopPackRuntime.PackPins.Sha256) is deleted with the pins it served.
    // M1 PIN (migration design 2.1 row 23): RequireExactBinaries (version 0.5.1.0 and SHA-256 378BE6B0 of the base mod, which
    // is TwinCells.dll now; hlboot.dat A37869A3, checked once at start-up by src/Startup/EnvironmentPins.cs; the throw
    // "CoopBranchVisibilityFix requires exact community0.5.1/native35.13.5") is deleted with its call in Install.
    //
    //
    //
    public static MethodInfo Base(Type owner,string name,bool isStatic,Type[] args,Type ret)
    {
        var m=owner.GetMethod(name,(isStatic?S:I)|BindingFlags.DeclaredOnly,null,args,null);
        if(m==null||m.ReturnType!=ret)throw new InvalidOperationException("Pinned base method missing: "+owner.Name+"."+name);
        // M1 PIN: the IL body check (GetILAsByteArray, which G6 forbids: IL length and SHA-256, "Pinned base body changed:
        // <owner>.<name>") is deleted with the length and SHA-256 parameters; the lookup and the return-type check stay.
        return m;
    }
    public static FieldInfo BaseField(Type owner,string name,Type type,bool isStatic)
    {
        var f=owner.GetField(name,(isStatic?S:I)|BindingFlags.DeclaredOnly);
        if(f==null||(type!=null&&f.FieldType!=type))throw new InvalidOperationException("Pinned base field mismatch: "+owner.Name+"."+name);
        return f;
    }

    // ---- generated proxy shapes (HaxeProxy generator of GameProxy 2A1803BA; any regenerated proxy of the same game) ----
    const byte OpLdArg0=0x02,OpLdStr=0x72,OpLdcI4=0x20,OpLdSFldA=0x7F,OpCall=0x28,OpRet=0x2A;
    static int Int32At(byte[] il,int at)=>il[at]|(il[at+1]<<8)|(il[at+2]<<16)|(il[at+3]<<24);
    // M1 PROXYV (migration design 1.7, 2.1 row 23, D-M1-12): VerifySymbolic, the per-part GameProxy check (each Symbolic member's
    // generated shape read by GetILAsByteArray: a field getter of the named Haxe field, a native function or type index of
    // hlboot A37869A3), is deleted with its call in Install; one GameProxy verifier for TwinCells (G8: every GameProxy member
    // TwinCells.dll references is listed and checked; ModuleHost fails a module whose member is missing). The Symbolic table
    // and SymbolicPin stay (migration design 1.2); the ready line and the probe print core in their place (D-M1-12).
    // These comment lines keep the SRC line numbers.
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
}
