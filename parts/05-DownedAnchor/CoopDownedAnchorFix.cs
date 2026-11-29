using System;
using ModCore.Mods;
using Serilog;

public sealed class CoopDownedAnchorFix
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 5 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        try
        {
            DownedAnchorPatch.Install();
            Log.Information("[CoopDownedAnchorFix] Supported downed anchor check ready; disabled={Disabled}",DownedAnchorPatch.Disabled);
        }
        catch(Exception error)
        {
            Log.Error("[CoopDownedAnchorFix] Initialization failed: {Error}",error.Message);
            throw;
        }
    }
}
