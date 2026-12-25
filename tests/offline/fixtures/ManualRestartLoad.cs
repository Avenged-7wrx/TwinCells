using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using dc.cine;
using dc.libs;
using dc.pr;

// Stand-ins for the native process tree and level loader. The subscription adapter,
// host lease, deferred queue and replay all come from the product assembly.
public static class ManualRestartLoad
{
    public static readonly Game World = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
    public static readonly LevelTransition Cine = (LevelTransition)RuntimeHelpers.GetUninitializedObject(typeof(LevelTransition));
    public static readonly Level Level = (Level)RuntimeHelpers.GetUninitializedObject(typeof(Level));
    public static Level Current;
    public static Delegate Handler;
    public static int Loads;
    public static bool Destroyed;

    public static bool SkipPatch() => false;
    public static bool CaptureEvent(EventInfo __1, Delegate __2)
    {
        if (__1.Name != "loadNewLevel" || Handler != null)
            throw new InvalidOperationException("Unexpected native subscription");
        Handler = __2;
        return false;
    }

    public static bool Parent(ref Process __result) { __result = World; return false; }
    public static bool Live(ref bool __result) { __result = Destroyed; return false; }
    public static bool CurLevel(ref Level __result) { __result = Current; return false; }
    public static bool NativePointer(object __instance, ref IntPtr __result)
    {
        __result = ReferenceEquals(__instance, World) ? (IntPtr)1 : (IntPtr)2;
        return false;
    }

    public static void Load(LevelTransition cine)
    {
        if (!ReferenceEquals(cine, Cine)) throw new InvalidOperationException("Wrong cinematic");
        Loads++;
        Current = Level;
    }

    public static void FirstGameUpdate()
    {
        if (Current == null)
            throw new InvalidOperationException("Game.update at Game.hx:2326 reached with null curLevel");
    }
}
