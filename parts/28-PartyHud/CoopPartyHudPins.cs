using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

// Pins of CoopPartyHud (PLAN-ALPHA2.md section 4 rules 1-2). Base mod: release DLL 378BE6B0 and every patched, relied-on or
// invoked method by IL length + SHA-256 of its body (Get-BaseIlPins.ps1 of this folder; release IL dump line numbers in the
// comments). GameProxy: symbolic only (every GameProxy member the compiled part references, checked against the loaded
// proxy: native methods and class globals bind the named hlboot function / global index of A37869A3, constructors create
// the named type index, field accessors read or write the named Haxe field); never the raw GameProxy hash (issue 14).
// Test-Pins.ps1 proves offline that this list equals the set of GameProxy members the built DLL references and that it
// holds on both generated proxy images (audit 2A1803BA and fresh 928168A6).
public static class CoopPartyHudPins
{
    // M1 PIN (migration design 2.1 row 28): BasePin 378BE6B0 (the release DLL, TwinCells.dll now) and NativePin A37869A3 (hlboot,
    // checked once at start-up by src/Startup/EnvironmentPins.cs) are deleted with RequireExactBinaries.
    const BindingFlags S=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static;
    const BindingFlags I=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;

    // patched
    // M1 PIN (migration design 2.1 row 28, port review 3.3): the IL length and SHA-256 constants of the 18 pinned base methods
    // are deleted with Pin (GetILAsByteArray, which G6 forbids) and the length and SHA-256 parameters of Base and of
    // CoopPartyHudPatch.Getter; G6 forbids a 64-hex literal outside EnvironmentPins. The five patched bodies (initkingLife,
    // UpdateSlotLabel, UpdateLifeBar, NetNode.HandleLine, ModEntry.OnFrameUpdate) and the five invoked ones (TryGetClientIndex,
    // LobbySession.IsInActualRun, SendLineSafe, SendLineToClientSafe, SendLineToSteamClientSafe) are TwinCells.dll's own
    // legacy code now (G-IL pins them against the release).
    // relied on (not patched): plate geometry and call order
    // M1 PIN: the eight relied-on bodies (MultiplayerUI.DrawPartyChip, KingLifeUpdate and the six LifeSlot getters SlotIndex,
    // Container, LabelBox, ChipGraphics, LabelText, StatusText) are relied-on rows of build/legacy-pins.tsv (G-PATCH, build
    // time; migration design 2.4): a changed body fails the build where Alpha2 left the part off at run time.
    // These comment lines keep the SRC line numbers.
    //
    //
    //
    // invoked
    //
    //
    //
    //
    //
    // h2d.Text has TWO int get_textWidth() / get_textHeight(): the raw accessor of the never-written physical field and the
    // Haxe getter (f@3389 / f@3388); the measuring code binds the Haxe getter by this function index.
    public const int TextWidthFIndex=3389,TextHeightFIndex=3388;

    // Kinds: F field getter (ldarg.0; ldstr <field>; ...), S field setter (ldarg.0; ldarg.1; ldstr <field>; ...),
    // N native method or class global (ldc.i4 <function/global index> first), C constructor (ldarg.0; ldc.i4 <type index>).
    public static readonly (Type Owner,string Member,char Kind,string Expected)[] Symbolic=
    {
        // HUD text: Assets.makeText (bound by shape, CoopPartyHudPatch.BindMakeText), ui.Text scale/resize/text, h2d.Text colour/size
        (typeof(dc.Assets),"get_Class",'N',"475"),(typeof(dc._Assets),"get_makeText",'F',"makeText"),
        (typeof(dc.ui.Text),"get_customScale",'F',"customScale"),(typeof(dc.ui.Text),"set_customScale",'S',"customScale"),(typeof(dc.ui.Text),"onResize",'N',"3413"),
        (typeof(dc.h2d.Text),"set_text",'N',"3383"),(typeof(dc.ui.Text),"set_text",'N',"3411"),   // the virtual call dispatches to the ui.Text override f@3411
        (typeof(dc.h2d.Text),"set_textColor",'N',"3392"),(typeof(dc.h2d.HtmlText),"set_textColor",'N',"3403"),   // ui.Text : HtmlText : h2d.Text, HtmlText overrides
        (typeof(dc.h2d.Text),"get_textWidth",'N',"3389"),(typeof(dc.h2d.Text),"get_textHeight",'N',"3388"),
        // scene objects and drawing
        (typeof(dc.h2d.Object),".ctor",'C',"125"),(typeof(dc.h2d.Object),"remove",'N',"1386"),(typeof(dc.h2d.Object),"set_visible",'N',"1377"),
        (typeof(dc.h2d.Object),"get_x",'F',"x"),(typeof(dc.h2d.Object),"get_y",'F',"y"),(typeof(dc.h2d.Object),"set_x",'S',"x"),(typeof(dc.h2d.Object),"set_y",'S',"y"),
        (typeof(dc.h2d.Object),"set_posChanged",'S',"posChanged"),(typeof(dc.h2d.Object),"get_scaleX",'F',"scaleX"),(typeof(dc.h2d.Object),"get_scaleY",'F',"scaleY"),
        (typeof(dc.h2d.Flow),"set_needReflow",'N',"3470"),
        (typeof(dc.h2d.Graphics),".ctor",'C',"298"),(typeof(dc.h2d.Graphics),"clear",'N',"3036"),(typeof(dc.h2d.Graphics),"beginFill",'N',"3042"),
        (typeof(dc.h2d.Graphics),"drawRect",'N',"3045"),(typeof(dc.h2d.Graphics),"endFill",'N',"3044"),
        // local hero stat levels, game stat colours
        (typeof(dc.pr.Game),"get_Class",'N',"429"),(typeof(dc.pr._Game),"get_ME",'F',"ME"),(typeof(dc.pr.Game),"get_hero",'F',"hero"),
        (typeof(dc.Entity),"get_brutalityTier",'F',"brutalityTier"),(typeof(dc.Entity),"get_tacticTier",'F',"tacticTier"),(typeof(dc.Entity),"get_survivalTier",'F',"survivalTier"),
        (typeof(dc.Main),"get_Class",'N',"458"),(typeof(dc._Main),"get_ME",'F',"ME"),(typeof(dc.Main),"get_options",'F',"options"),(typeof(dc.Options),"getTierColor",'N',"5791"),
    };
    public static string SymbolicPin=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Symbolic.Select(s=>s.Owner.FullName+"::"+s.Member+"|"+s.Kind+"|"+s.Expected).OrderBy(x=>x,StringComparer.Ordinal)))));

    // M1 PIN: the Hash helper (CoopPackRuntime.PackPins.Sha256) is deleted with the pins it served.
    // M1 PIN (migration design 2.1 row 28; gap G-B8-1): RequireExactBinaries (version 0.5.1.0 and SHA-256 378BE6B0 of its assembly
    // parameter, typeof(ModEntry).Assembly, which is TwinCells.dll now; hlboot.dat A37869A3 beside its proxy parameter, checked
    // once at start-up by src/Startup/EnvironmentPins.cs; the throw "CoopPartyHud requires exact community0.5.1/native35.13.5")
    // is deleted whole with its call in CoopPartyHudPatch.Install (a pin-member row of build/gates/parity-rules.tsv).
    //
    //
    // M1 PIN (migration design 2.1 row 28): Pin, the IL body check (GetILAsByteArray, which G6 forbids: IL length and SHA-256,
    // "Pinned base body changed: <type>.<method>"), is deleted with its callers' length and SHA-256 arguments.
    //
    //
    //
    public static MethodInfo Base(Type owner,string name,bool isStatic,Type[] args,Type ret)
    {
        var m=owner.GetMethod(name,(isStatic?S:I)|BindingFlags.DeclaredOnly,null,args,null);
        if(m==null||(ret!=null&&m.ReturnType!=ret))throw new InvalidOperationException("Pinned base method missing: "+owner.Name+"."+name);
        // M1 PIN: the IL body check Pin(m, length, sha) is deleted with the length and SHA-256 parameters; the lookup and the return-type check stay.
        return m;
    }
    public static int FIndex(MethodInfo m)
    {
        foreach(var a in m.CustomAttributes)
            if(a.AttributeType.Name=="HashlinkFIndexAttribute"&&a.ConstructorArguments.Count==1)return System.Convert.ToInt32(a.ConstructorArguments[0].Value);
        return -1;
    }
    const byte OpLdArg0=0x02,OpLdArg1=0x03,OpLdStr=0x72,OpLdcI4=0x20,OpLdSFldA=0x7F,OpCall=0x28,OpRet=0x2A;
    static int Int32At(byte[] il,int at)=>il[at]|(il[at+1]<<8)|(il[at+2]<<16)|(il[at+3]<<24);
    // M1 PROXYV (migration design 1.7, 2.1 row 28, D-M1-12): Matches and VerifySymbolic, the per-part GameProxy check (each
    // Symbolic member's generated shape read by GetILAsByteArray: a field getter or setter of the named Haxe field, a native
    // function or class-global index of hlboot A37869A3, a constructor's native type index), are deleted with VerifySymbolic's
    // call in CoopPartyHudPatch.Install; one GameProxy verifier for TwinCells (G8: every GameProxy member TwinCells.dll
    // references is listed and checked; ModuleHost fails a module whose member is missing). The Symbolic table and SymbolicPin
    // stay (migration design 1.2); the ready line and the probe print core in their place (D-M1-12).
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
}
