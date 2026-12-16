using System;
using System.Runtime.CompilerServices;
using dc.en;
using dc.pr;

// Only the game-owned observations and operations are substituted. The test calls
// the built launch adapter, remote slot factory path and host restart coordinator.
public static class ManualRestartWorld
{
    public static readonly Game Old = Fake<Game>();
    public static readonly Game Replacement = Fake<Game>();
    public static readonly Hero Hero = Fake<Hero>();
    public static readonly Level Level = Fake<Level>();
    public static Game BoundWorld = Old;
    public static bool Confirmed, BossRush, Ready;
    public static int Preparations, Creations, BootstrapReads;

    public static T Fake<T>() where T : class =>
        (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    public static bool OldLive(ref bool __result) { __result = BoundWorld == Old; return false; }
    public static bool Pause(ref bool __result) { __result = Confirmed; return false; }
    public static bool Boss(ref bool __result) { __result = BossRush; return false; }
    public static bool Prepare(Game __0)
    {
        if (!ReferenceEquals(__0, Old)) throw new InvalidOperationException("Prepared a different world");
        Preparations++;
        return false;
    }
    public static bool GetLevel(ref Level __result) { __result = Level; return false; }
    public static bool GetWorld(ref Game __result) { __result = BoundWorld; return false; }
    public static bool Bootstrap(out Game? __0, out Hero? __1, ref bool __result)
    {
        BootstrapReads++;
        __0 = null;
        __1 = null;
        __result = false;
        return false;
    }
    public static bool ReadyHero(Game __0, out Hero? __1, ref bool __result)
    {
        if (!ReferenceEquals(__0, Old)) throw new InvalidOperationException("Lost departing world identity");
        __result = Ready && !ReferenceEquals(BoundWorld, __0);
        __1 = __result ? Hero : null;
        return false;
    }
    public static bool Create()
    {
        Creations++;
        throw new InvalidOperationException("Offline avatar factory reached");
    }
}
