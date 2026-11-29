using System;
using ModCore.Mods;
using Serilog;

public sealed class CoopPerfFix
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 13 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        try
        {
            PerfPatches.Install();
            Log.Information("[CoopPerfFix] Boss query memo ready; disabled={Disabled}",PerfPatches.Disabled);
        }
        catch(Exception error)
        {
            Log.Error("[CoopPerfFix] Initialization failed: {Error}",error.Message);
            throw;
        }
    }
}
