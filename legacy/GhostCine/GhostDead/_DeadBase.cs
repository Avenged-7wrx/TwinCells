using dc.en;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
 
namespace DeadCellsMultiplayerMod
{
    public static class _DeadBase
    {
        public static void EnterGhostDead(DeadBase @base, Hero hero, GhostKing? king)
        {
            @base.disableShowHUD = false;
            @base.cancellable = false;
        }
    }
}
