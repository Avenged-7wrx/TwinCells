using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;

// Leave lobby decisions, metadata IO and wire publication in the built mod. Supply
// managed originals and stand-ins only where the launch would enter the game.
public static class DifficultyLaunchProbe
{
    private const BindingFlags Methods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static readonly Harmony Patches = new("twincells.offline.difficulty-launch");
    private static string saveRoot = "";
    private static object session = null!;
    public static bool Russian;
    public static int NativeCalls;
    public static int ClientNewGames;
    public static int SaveSlot;

    public static void Isolate(Type lobby, Type user, Type hooks, Type language, string root)
    {
        saveRoot = root;
        session = hooks.GetField("Session", Methods)!.GetValue(null)!;
        Patch(user, "GetSaveRootPath", nameof(SaveRoot));
        Patch(user, "ResolveSaveSlotNumber", nameof(Slot));
        Patch(lobby, "ResolveSaveSlotNumber", nameof(Slot));
        Patch(lobby, "HasLocalContinueSaveState", nameof(HasSave));
        Patch(lobby, "TryLaunchContinue", nameof(Continue));
        Patch(language, "IsRussian", nameof(Language));
        Patch(hooks, "BeginHostRun", nameof(BindRun));
        foreach (var name in new[] {"StartHostServerOnly", "TrySendContinueLaunchPrerequisites",
            "SendCustomGameDataToRemote", "NotifyRunLaunchPhaseForSaveGuard", "StartHostRunLaunchBeacon", "ReadBossCellsForLaunch"})
            Patch(lobby, name, nameof(Skip));
    }

    public static void InvokeTitleHook(Type lobby, string hookName, bool custom)
    {
        var hook = lobby.GetMethod(hookName, Methods)!;
        var originalType = hook.GetParameters()[0].ParameterType;
        var args = originalType.GetMethod("Invoke")!.GetParameters().Select(p => Expression.Parameter(p.ParameterType));
        var original = Expression.Lambda(originalType,
            Expression.Call(typeof(DifficultyLaunchProbe).GetMethod(nameof(CountNative), Methods)!), args).Compile();
        hook.Invoke(null, new object?[] { original, null, custom });
    }

    public static void IsolateMenus(Type lobby, Type connectionUi)
    {
        Patch(lobby, "EnsureCustomModeScreenUser", nameof(Prepared));
        foreach (var name in new[] {"ShowHostStatusMenu", "SendLocalCosmeticsToRemote"})
            Patch(lobby, name, nameof(Skip));
        Patch(connectionUi, "RefreshLocalHeroCosmeticsForSaveSlot", nameof(Skip));
        Patch(connectionUi, "ShouldAutoHideConnectionUI", nameof(Skip));
    }

    public static void IsolateClientLaunch(Type lobby, Type hooks)
    {
        Patch(lobby, "TryLaunchNewGame", nameof(NewGame));
        Patch(hooks, "BeginClientRun", nameof(Skip));
    }

    public static void IsolatePairPanel(Type lobby) => Patch(lobby, "UiCommit", nameof(Skip));

    // A refused commit can deliver EXIT while the menu still owns the screen (FIX1.1).
    private static object titleClass = null!;
    private static bool GameClass(ref object __result) { __result = titleClass; return false; }
    public static void IsolateTitle(Type game)
    {
        var type = game.GetProperty("Class", Methods)!.PropertyType;
        titleClass = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        GC.SuppressFinalize(titleClass);
        Patch(game, "get_Class", nameof(GameClass));
        Patch(type, "get_ME", nameof(Skip));
    }

    // The disconnect toast reads the native translation table; keep the source text.
    public static void IsolateToasts(Type lobby) => Patch(lobby, "Localize", nameof(SourceText));

    public static long MeasureOrdinaryModeGuards(Func<bool> previewEnabled, Func<int, bool> canStart)
    {
        Check(20_000);
        long start = GC.GetAllocatedBytesForCurrentThread();
        Check(100_000);
        return GC.GetAllocatedBytesForCurrentThread() - start;

        void Check(int iterations)
        {
            for (int i = 0; i < iterations; i++)
                if (previewEnabled() || !canStart(0))
                    throw new InvalidOperationException("Ordinary mode guards returned unexpected values.");
        }
    }

    private static void Patch(Type type, string target, string prefix) =>
        Patches.Patch(type.GetMethod(target, Methods)!, prefix: new HarmonyMethod(typeof(DifficultyLaunchProbe), prefix));

    private static bool Slot(ref int __result) { __result = SaveSlot; return false; }
    private static bool Prepared(ref bool __result) { __result = true; return false; }
    private static bool SaveRoot(ref string __result) { __result = saveRoot; return false; }
    private static bool HasSave(ref bool __result, ref string __0) { __result = true; __0 = ""; return false; }
    private static bool Language(ref bool __result) { __result = Russian; return false; }
    private static bool Continue(ref bool __result) { CountNative(); __result = true; return false; }
    private static bool NewGame(ref bool __result) { ClientNewGames++; __result = true; return false; }
    private static bool Skip() => false;
    private static bool SourceText(string __0, ref string __result) { __result = __0; return false; }
    private static void CountNative() => NativeCalls++;

    private static bool BindRun(object[] __args)
    {
        session.GetType().GetMethod("BeginRun", Methods)!.Invoke(session, __args.Skip(1).ToArray());
        return false;
    }
}
