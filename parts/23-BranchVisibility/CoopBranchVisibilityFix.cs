using System;
using ModCore.Mods;
using Serilog;

// Alpha2 part CoopBranchVisibilityFix (unit U9): hides the partner while he is in another room/sub-level of the same map,
// keeps a minimap marker where he left, keeps a downed partner in another room hidden and not revivable from here, and
// shows his head flames again once his avatar is visible (issue 6 R3). See CoopBranchVisibilityPatch.cs.
public sealed class CoopBranchVisibilityFix
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 23 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        try
        {
            CoopBranchVisibilityPatch.Install();
            Log.Information("[CoopBranchVisibilityFix] Branch visibility ready; disabled={Disabled} marker={Marker} head={Head} corpse={Corpse} symbolic={Symbolic}",
                CoopBranchVisibilityPatch.Disabled,!CoopBranchVisibilityPatch.MarkerDisabled,!CoopBranchVisibilityPatch.HeadDisabled,!CoopBranchVisibilityPatch.CorpseDisabled,
                "core");// M1 D-M1-12 (migration design 2.2 row 23): the symbolic GameProxy check is deleted; its ready-line field prints core
        }
        catch(Exception error)
        {
            Log.Error("[CoopBranchVisibilityFix] Initialization failed: {Error}",error.Message);
            throw;
        }
    }
}
