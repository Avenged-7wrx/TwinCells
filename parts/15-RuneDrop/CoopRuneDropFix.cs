using System;
using ModCore.Mods;
using Serilog;

public sealed class CoopRuneDropFix
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 15 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        try{RuneDropPatch.Install();Log.Information("[CoopRuneDropFix] Existing remote LadderKey cleanup ready; disabled={Disabled}",RuneDropPatch.Disabled);}
        catch(Exception error){Log.Error("[CoopRuneDropFix] Initialization failed: {Error}",error.Message);throw;}
    }
}
