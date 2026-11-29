using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

// Pins of CoopTransitionGate (PLAN-ALPHA2.md section 4 rules 1-2). Base mod: release DLL 378BE6B0 and every patched or
// invoked method by IL length + SHA-256 of its body (Get-BaseIlPins.ps1 of this folder). GameProxy: symbolic only (generated
// shape against the loaded proxy: hook add_ / native method bind the named native function index of hlboot A37869A3, field
// getters read the named Haxe field); never the raw GameProxy hash (issue 14).
public static class CoopTransitionGatePins
{
    // M1 PIN (migration design 2.1 row 30): BasePin 378BE6B0 (the release DLL, TwinCells.dll now) and NativePin A37869A3 (hlboot,
    // checked once at start-up by src/Startup/EnvironmentPins.cs) are deleted with RequireExactBinaries.
    const BindingFlags S=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static;
    const BindingFlags I=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;

    // patched
    // M1 PIN (migration design 2.1 row 30, port review 4.3): the IL length and SHA-256 constants of the 12 pinned base methods
    // are deleted with Base's IL body check (GetILAsByteArray, which G6 forbids) and its length and SHA-256 parameters.
    // invoked
    // The two patched bodies (NetNode.HandleLine, ModEntry.OnFrameUpdate) and the eight invoked ones (ModEntry.IsRemotePlayerDowned,
    // TryGetClientIndex, GetClientLabel, NetNode.SendLineSafe, SendLineToClientSafe, SendLineToSteamClientSafe,
    // LobbySession.IsInActualRun, MultiplayerUI.PushSystemMessage) are TwinCells.dll's own legacy code now (G-IL pins them
    // against the release). NetNode.TryGetRemote and TryGetRemotePosition, looked up only to be pinned (the part calls them
    // typed), are relied-on rows of build/legacy-pins.tsv (G-PATCH, build time; handover G7-P-3 of offline verification).
    // These comment lines keep the SRC line numbers.
    //
    //
    //
    //

    public static readonly (Type Owner,string Member,char Kind,string Expected)[] Symbolic=
    {
        (typeof(dc.en.inter.npc.Hook_PerkMaster),"add_setDoor",'N',"26022"),(typeof(dc.en.inter.npc.Hook_PerkMaster),"remove_setDoor",'N',"26022"),
        (typeof(dc.en.inter.npc.Hook_CollectorPanelNpc),"add_setDoor",'N',"14449"),(typeof(dc.en.inter.npc.Hook_CollectorPanelNpc),"remove_setDoor",'N',"14449"),
        (typeof(dc.en.inter.npc.PerkMaster),"setDoor",'N',"26022"),(typeof(dc.en.inter.npc.CollectorPanelNpc),"setDoor",'N',"14449"),
        (typeof(dc.level.LevelMap),"getRoomAt",'N',"3179"),(typeof(dc.level.LevelMap),"get_id",'F',"id"),
        (typeof(dc.pr.Level),"get_map",'F',"map"),(typeof(dc.pr.Level),"get_isSubLevel",'F',"isSubLevel"),(typeof(dc.pr.Level),"get_isSecret",'F',"isSecret"),
        (typeof(dc.pr.Level),"get_entities",'F',"entities"),
        (typeof(dc.Entity),"get_cx",'F',"cx"),(typeof(dc.Entity),"get_cy",'F',"cy"),(typeof(dc.Entity),"get__level",'F',"_level"),(typeof(dc.Entity),"get_destroyed",'F',"destroyed"),
        (typeof(dc.en.inter.Door),"get__closed",'F',"_closed"),(typeof(dc.en.inter.Door),"get_broken",'F',"broken"),
    };
    public static string SymbolicPin=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Symbolic.Select(s=>s.Owner.FullName+"::"+s.Member+"|"+s.Kind+"|"+s.Expected).OrderBy(x=>x,StringComparer.Ordinal)))));

    // M1 PIN: the Hash helper (CoopPackRuntime.PackPins.Sha256) is deleted with the pins it served.
    // M1 PIN (migration design 2.1 row 30): RequireExactBinaries (version 0.5.1.0 and SHA-256 378BE6B0 of its assembly parameter,
    // typeof(ModEntry).Assembly, which is TwinCells.dll now; hlboot.dat A37869A3 beside its proxy parameter, checked once at
    // start-up by src/Startup/EnvironmentPins.cs; the throw "CoopTransitionGate requires exact community0.5.1/native35.13.5")
    // is deleted whole with its call in CoopTransitionGatePatch.Install (a pin-member row of build/gates/parity-rules.tsv).
    //
    //
    public static MethodInfo Base(Type owner,string name,bool isStatic,Type[] args,Type ret)
    {
        var m=owner.GetMethod(name,(isStatic?S:I)|BindingFlags.DeclaredOnly,null,args,null);
        if(m==null||(ret!=null&&m.ReturnType!=ret))throw new InvalidOperationException("Pinned base method missing: "+owner.Name+"."+name);
        // M1 PIN: the IL body check (GetILAsByteArray, which G6 forbids: IL length and SHA-256, "Pinned base body changed:
        // <owner>.<name>") is deleted with the length and SHA-256 parameters; the lookup and the return-type check stay.
        return m;
    }
    const byte OpLdArg0=0x02,OpLdStr=0x72,OpLdcI4=0x20,OpLdSFldA=0x7F,OpCall=0x28,OpRet=0x2A;
    static int Int32At(byte[] il,int at)=>il[at]|(il[at+1]<<8)|(il[at+2]<<16)|(il[at+3]<<24);
    // M1 PROXYV (migration design 1.7, 2.1 row 30, D-M1-12): VerifySymbolic, the per-part GameProxy check (each Symbolic member's
    // generated shape read by GetILAsByteArray: a field getter of the named Haxe field, a native function index of hlboot
    // A37869A3), is deleted with its call in CoopTransitionGatePatch.Install; one GameProxy verifier for TwinCells (G8: every
    // GameProxy member TwinCells.dll references is listed and checked; ModuleHost fails a module whose member is missing). The
    // Symbolic table and SymbolicPin stay (migration design 1.2; build/partspass-rules.tsv install-type-table row); the ready line
    // and the probe print core in their place (D-M1-12). These comment lines keep the SRC line numbers.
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
