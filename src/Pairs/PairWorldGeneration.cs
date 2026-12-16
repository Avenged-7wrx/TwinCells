namespace TwinCells.Pairs;

internal static class PairWorldGeneration
{
    internal static void Install()
    {
        dc.tool.bossRush.Hook_BossRushMode.shouldHaveLegMultiTreasure += BossTreasure;
        dc.level.Hook_BiomeDisp.initFlasks += (orig,disp,room) => {
            if (!PairMode.Enabled) { orig(disp,room); return; }
            using var seed=new DisplaySeed(disp.level.game.user);
            orig(disp,room);
        };
        dc.level.Hook_BiomeDisp.initBossParts += (orig,disp,room,parts,flag) => {
            if (!PairMode.Enabled) { orig(disp,room,parts,flag); return; }
            using var seed=new DisplaySeed(disp.level.game.user);
            orig(disp,room,parts,flag);
        };
        dc.en.inter.Hook_Mirror.onActivate += (orig,mirror,hero,longPress) => {
            if (!PairMode.Enabled) { orig(mirror,hero,longPress); return; }
            using var seed=new DisplaySeed(mirror._level.game.user);
            orig(mirror,hero,longPress);
        };
    }

    // These three pinned consumers use User.userId as a random seed for objects in the
    // level. Mirror stores its chosen mobId. Each owner's native ID remains personal.
    internal readonly struct DisplaySeed : IDisposable
    {
        private readonly dc.User user;
        private readonly int personal;
        internal DisplaySeed(dc.User user)
        {
            this.user=user;
            personal=user.userId;
            var seed=Convert.ToInt32(PairMode.Current.Players.Key[..8],16) & int.MaxValue;
            user.userId=Math.Max(1,seed);
        }
        public void Dispose() => user.userId=personal;
    }

    internal static bool BossTreasure(dc.tool.bossRush.Hook_BossRushMode.orig_shouldHaveLegMultiTreasure orig,dc.tool.bossRush.BossRushMode mode)
    {
        if (PairMode.Bound is not { } pair) return orig(mode);
        var data = mode.game.data;
        if (pair.SharedStreak(data.curRunId) is not { } streak) return orig(mode);
        var personal = data.maxKillCount;
        try { data.maxKillCount=streak; return orig(mode); }
        finally { data.maxKillCount=personal; }
    }

}
