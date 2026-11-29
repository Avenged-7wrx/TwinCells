using System;
using ModCore.Mods;
using Serilog;

public sealed class CoopDialogPresenceFix
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 4 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        try
        {
            DialogPresencePatch.Install();
            Log.Information("[CoopDialogPresenceFix] Live partner during dialogs ready; disabled={Disabled}",DialogPresencePatch.Disabled);
        }
        catch(Exception error)
        {
            Log.Error("[CoopDialogPresenceFix] Initialization failed: {Error}",error.Message);
            throw;
        }
    }
}
