using System;
using ModCore.Mods;
using Serilog;

// Alpha2 part CoopPartyHud (unit U16): the partner's party plate in the top-right HUD becomes one panel with two rows
// (full nickname in the partner's lobby colour + Brutality/Tactics/Survival levels; a wide HP bar with "current / max").
// See CoopPartyHudPatch.cs. Kill switch COOP_PARTY_HUD_DISABLE=1 (nothing patched: the base mod's plate).
public sealed class CoopPartyHud
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 28 creates it and ModuleHost calls Initialize.
    public void Initialize()
    {
        try
        {
            CoopPartyHudPatch.Install();
            Log.Information("[CoopPartyHud] Party HUD ready; disabled={Disabled} wire={Tag} symbolic={Symbolic}",
                CoopPartyHudPatch.Disabled,CoopPartyHudRules.Tag,"core");// M1 D-M1-12 (migration design 2.2 row 28): the symbolic GameProxy check is deleted; its ready-line field prints core
        }
        catch(Exception error)
        {
            Log.Error("[CoopPartyHud] Initialization failed: {Error}",error.GetBaseException().Message);
            throw;
        }
    }
}
