using System;
using ModCore.Mods;
using Serilog;

public sealed class CoopDeadCameraFix
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 2 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        try { DeadCameraPatch.Install();Log.Information("[CoopDeadCameraFix] Current downed camera target ready; disabled={Disabled}",DeadCameraPatch.Disabled); }
        catch(Exception error){Log.Error("[CoopDeadCameraFix] Initialization failed: {Error}",error.Message);throw;}
    }
}
