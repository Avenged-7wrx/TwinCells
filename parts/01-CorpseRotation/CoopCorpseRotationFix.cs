using System;
using ModCore.Mods;
using Serilog;

public sealed class CoopCorpseRotationFix
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 1 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        try
        {
            CorpseRotationPatch.Install();
            Log.Information("[CoopCorpseRotationFix] Local landed corpse rotation ready; disabled={Disabled}",CorpseRotationPatch.Disabled);
        }
        catch(Exception error)
        {
            Log.Error("[CoopCorpseRotationFix] Initialization failed: {Error}",error.Message);
            throw;
        }
    }
}
