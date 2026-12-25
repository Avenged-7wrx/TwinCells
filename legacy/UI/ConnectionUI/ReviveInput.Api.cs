using dc.en;

namespace DeadCellsMultiplayerMod;

/// <summary>Revive-input API surface (implementation lives in LobbySession ReviveInput partial).</summary>
internal static class ReviveInput
{
    internal static bool IsReviveHoldInputDown(Hero? hero)
        => LobbySession.IsReviveHoldInputDown(hero);

    internal static void KeepInteractHoldForRevive(Hero? hero)
        => LobbySession.KeepInteractHoldForRevive(hero);

    internal static void ReleaseInteractAfterRevive(Hero? hero)
        => LobbySession.ReleaseInteractAfterRevive(hero);
}
