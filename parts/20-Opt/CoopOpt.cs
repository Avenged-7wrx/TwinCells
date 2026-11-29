using System;
using System.Reflection;
using ModCore.Mods;

// DCCM entry point of the optimization parts (host per-enemy path, client per-enemy path, minimap loop). Each part
// installs independently and rolls itself back on failure; parts are found by type name so a partial build
// (Build.ps1 -Parts) compiles without the missing ones. Same pattern as CoopLobby; these parts will join CoopPack.
public sealed class CoopOpt
{
    static readonly (string Type,string Switch,Action Install)[] Parts={("OptHost","HOST",OptHost.Install),("OptClient","CLIENT",OptClient.Install),("OptMinimap","MINIMAP",OptMinimap.Install)};// M1 (port review 8.1 "Own sub-parts by name"; checklist R1, R8; as CoopLobby in B8a): each row names its sub-part's Install typed
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 20 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        // M1 PIN (migration design 2.1 row 20, port review 7.1 and risk 2): the OptCore.CheckPins call and its
        // "Not installed: {Error}" catch are deleted with CheckPins.
        foreach(var (typeName,sw,install) in Parts)
        {
            // M1: no lookup of the sub-part's type by name (typeof(CoopOpt).Assembly.GetType); every listed sub-part is
            // compiled, so the partial-build skip (type==null) has no case.
            if(OptCore.Off(sw)){OptCore.Info("{Part} switched off by COOP_OPT_{Switch}_DISABLE",typeName,sw);continue;}
            try
            {
                // M1: the Install lookup by name (GetMethod("Install") ?? throw MissingMethodException) is the row's delegate
                install();// M1: a direct call where SRC invoked by reflection (install.Invoke(null,null))
                OptCore.Info("{Part} installed",typeName);
            }
            // M1: no reflective invoke, so no TargetInvocationException wrapper to unwrap: an exception of install() reaches the catch below with the message SRC's unwrap printed (e.InnerException.Message)
            catch(Exception e){OptCore.Warn("{Part} not installed: {Error}",typeName,e.Message);}
        }TwinCells.Platform.IlBytes.Clear();// M1 ILREAD (D-M1-07; gap G2-B11-3): the three sub-parts read IL only while installing (A1 cache-field discovery, the guard walks, the proxy shape checks), so the cached module images are dropped here
    }
}
