using System;
using System.Collections.Generic;
using static CoopSyncFixes;

// M1 B10a-cont (derived from Alpha2 tests/suite-files/CoopSyncFixes/PaletteChecks.cs, 01EBBC21): the same 20 checks against
// the CoopSyncFixes inside TwinCells.dll (the shipped bytes: PlayerPaletteId, TwoPlayerColors and TintDraws are internal,
// parts/19-SyncFixes/CoopSyncFixes.Colors.cs, reached through TwinCells.dll's InternalsVisibleTo of TwinCells.Tests.Parts),
// not a main-class stand-in compiled with a copy of Colors.cs. So the class is no longer a partial of CoopSyncFixes, the
// stand-in members Flags and Disabled go (Colors.cs is not compiled here), and each check writes its named result line
// ("PASS <name>" / "FAIL <name>: ...") instead of throwing at the first failure; the checks, their order, values and names
// are Alpha2's (the profile check, unnamed in Alpha2, is named after its message). Compiled by build/gates/G9.ps1 into the
// bound suite bound.SyncFixes (modes palette and palette-pair, tests/offline/parts/19-SyncFixes/SyncFixesBound.cs).
// No hook initialization, sprite getter, or native state is executed by Run.
public static class CoopSyncFixesPaletteChecks
{
    public static int RunPaletteChecks(bool expectedProfile,List<string> lines)
    {
        int checks=0;
        void Equal(int actual,int expected,string name)
        {lines.Add(actual==expected?"PASS "+name:"FAIL "+name+": expected "+expected+", actual "+actual);checks++;}
        for(int id=1;id<=4;id++)
        {
            Equal(PlayerPaletteId(id,false),id,"legacy id "+id);
            Equal(PlayerPaletteId(id,true),id==1?1:2,"pair id "+id);
        }
        foreach(int invalid in new[]{int.MinValue,-1,0,5,int.MaxValue})
        {
            Equal(PlayerPaletteId(invalid,false),0,"legacy invalid "+invalid);
            Equal(PlayerPaletteId(invalid,true),0,"pair invalid "+invalid);
        }
        lines.Add(TwoPlayerColors==expectedProfile?"PASS launch profile environment captured":"FAIL launch profile environment captured: Launch profile environment was not captured correctly (TwoPlayerColors="+TwoPlayerColors+", expected "+expectedProfile+")");
        checks++;
        Equal(TintDraws.Length,5,"draw counters remain indexed by original id");
        return checks;
    }
}
