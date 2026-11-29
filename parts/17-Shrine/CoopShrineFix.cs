using System;
using ModCore.Mods;
using Serilog;

public sealed class CoopShrineFix
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 17 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        try { ShrineReplicaPatch.Install(); Log.Information("[CoopShrineFix] Exact native shrine pairing ready; disabled={Disabled}", ShrineReplicaPatch.Disabled); }
        catch (Exception e) { Log.Error("[CoopShrineFix] Initialization failed: {Error}", e.Message); throw; }
    }
}
