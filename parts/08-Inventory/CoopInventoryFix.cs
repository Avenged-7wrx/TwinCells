using System;
using ModCore.Mods;
using Serilog;

public sealed class CoopInventoryFix
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 8 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        try{InventorySlotPatch.Install();Log.Information("[CoopInventoryFix] Pending inventory slots ready; disabled={Disabled}",InventorySlotPatch.Disabled);}
        catch(Exception error){Log.Error("[CoopInventoryFix] Initialization failed: {Error}",error.Message);throw;}
    }
}
