using System;
using System.Reflection;
using ModCore.Mods;

// DCCM entry point. Installs each part independently (UI layer, two-player cap, player colour): a part that
// fails to install is rolled back by itself and the other parts still run. Parts are found by type name so a
// partial build (Build.ps1 -Parts) compiles without the missing parts.
public sealed class CoopLobby
{
    // VERSION (Alpha2 integration, LobbyVersion.cs): the Twin Cells Alpha2 handshake token and its refusal message.
    static readonly (string Type,string Switch,Action Install)[] Parts={("LobbyUi","UI",LobbyUi.Install),("LobbyCap","CAP",InstallCap),("LobbyColor","COLOR",LobbyColor.Install)};// M1 (D-M1-13): the VERSION row is gone (LobbyVersion.cs is not compiled); M1 (port review 1.5; checklist R1, R8): each row names its sub-part's Install typed
    static void InstallCap(){LobbyRefresh.Boot();LobbyCap.Install();}// M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor. M1 REFRESH step (2.2 row 10): LobbyRefresh.Boot, the static constructor of the deleted LobbyCapRefresh.cs, runs right before CAP installs, only when CAP is not switched off
    public void Initialize()
    {
        // M1 PIN (migration design 2.1 row 10, port review 1.12 risk 1): the LobbyCore.CheckPins call and its
        // "Not installed: {Error}" catch are deleted with CheckPins.
        foreach(var (typeName,sw,install) in Parts)
        {
            // M1: no lookup of the sub-part's type by name (typeof(CoopLobby).Assembly.GetType); every listed sub-part is
            // compiled, so the partial-build skip (type==null) has no case.
            if(LobbyCore.Off(sw)){LobbyCore.Info("{Part} switched off by COOP_LOBBY_{Switch}_DISABLE",typeName,sw);continue;}
            try
            {
                // M1: the Install lookup by name (GetMethod("Install") ?? throw MissingMethodException) is the row's delegate
                install();// M1: a direct call where SRC invoked by reflection (install.Invoke(null,null))
                LobbyCore.Info("{Part} installed",typeName);
            }
            // M1: no reflective invoke, so no TargetInvocationException wrapper to unwrap: an exception of install() reaches the catch below with the message SRC's unwrap printed (e.InnerException.Message)
            catch(Exception e){LobbyCore.Warn("{Part} not installed: {Error}",typeName,e.Message);}
        }
    }
}
