using System;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        [ThreadStatic]
        private static int s_hapticBossFinishDepth;

        internal static bool IsHapticSkillReplay =>
            clientNetworkAttackReplayDepth != 0 || clientNetworkQueuedAttackDepth != 0;

        internal static bool IsHapticHitReplay =>
            suppressMobHitSendDepth != 0 || authoritativeClientMobDieDepth != 0 || s_hapticBossFinishDepth != 0;
    }
}
