using System;
using ModCore.Mods;
using Serilog;

// Optional sidecar: the community DLL and its on-disk bytes stay unchanged.
public sealed class CoopNetworkFixes
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 12 creates it and ModuleHost calls Initialize.

    public void Initialize()
    {
        try
        {
            MobMoveQueuePatch.Install();
            Log.Information("[CoopNetworkFixes] Ready: pending movement ordering; disabled={Disabled}", MobMoveQueuePatch.Disabled);
        }
        catch (Exception ex)
        {
            Log.Error("[CoopNetworkFixes] Initialization failed: {Error}", ex.Message);
            throw;
        }
    }
}
