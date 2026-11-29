using System;
using ModCore.Mods;
using Serilog;

public sealed class CoopMobRegistrationFix
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 11 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        try { MobRegistrationPatch.Install(); Log.Information("[CoopMobRegistrationFix] Positive host identity commit ready; disabled={Disabled}", MobRegistrationPatch.Disabled); }
        catch (Exception e) { Log.Error("[CoopMobRegistrationFix] Initialization failed: {Error}", e.Message); throw; }
    }
}
