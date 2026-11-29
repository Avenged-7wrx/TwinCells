using ModCore.Mods;
using ModCore.Events.Interfaces.Game;
using DeadCellsMultiplayerMod;
using CoopSteamPresenceProposal;

public sealed class CoopSteamInviteFix : IOnFrameUpdate
{
    // M1 ENTRY (migration design 1.3): no ModBase and no (ModInfo) constructor; ModuleTable row 18 creates it and ModuleHost calls Initialize and OnFrameUpdate.
    public void Initialize()=>SteamInviteRuntime.InitializeParent(typeof(ModEntry).Assembly);
    public void OnFrameUpdate(double dt)=>SteamInviteRuntime.Tick();
}
