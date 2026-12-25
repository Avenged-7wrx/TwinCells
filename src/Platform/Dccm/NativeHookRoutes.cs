// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Threading;
using HarmonyLib;
using ModCore.Modules;

namespace TwinCells.Platform;

public static partial class HookHub
{
    static partial void GuardPadEvent() => NativeHookRoutes.Prepare();
}

// DCCM owns the native entry and its trampoline for the session, and a caller that already entered can still use that trampoline.
// Handlers that come and go during play change DCCM's handler list. These locks serialize the changes, never the calls themselves.
//
// Never set RedirectTarget on a live entry. DCCM's entry stub records every call on a 1024-slot return-pointer stack, and only its
// CallbackCleanup takes that record off. The redirect skips the cleanup: the stack loses its order and slides below its pinned array,
// the array's own header is overwritten and the next GC ends the process (0xC0000005 in coreclr). An entry without handlers calls the
// original once by itself. DCCM sets the redirect when it creates an entry, and only AddHook and AddProcessor clear it. So a removal
// must never be the first thing that happens to a function: RemoveHook would create such an entry and leave the redirect on.
internal static class NativeHookRoutes
{
    // Each successful Harmony patch is permanent. A transient failure must leave the
    // remaining steps retryable without registering a second lock or finalizer.
    private static readonly object s_installGate = new();
    private static int s_installed;

    // The mob routes name their handler before they add it, and null afterwards. Only the locks matter.
    internal static void Track(Delegate? handler)
    {
        if (handler != null) Prepare();
    }

    // Before every subscription that is made during play. The general HookHub.AddEvent path of a start stays as it is.
    internal static void Prepare()
    {
        lock (s_installGate)
        {
            if (s_installed == 3) return;
            var manager = typeof(HashlinkHooks).Assembly.GetType("ModCore.Hooks.HashlinkHookManager", throwOnError: true)!;
            var harmony = new Harmony("TwinCells.DualSense.NativeRoutes");
            foreach (string change in new[] { "AddHook", "AddProcessor", "RemoveHook" }[s_installed..])
            {
                harmony.Patch(AccessTools.DeclaredMethod(manager, change), prefix: Hook(nameof(Lock)), finalizer: Hook(nameof(Unlock)));
                s_installed++;
            }
        }
    }

    private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(NativeHookRoutes), name));

    private static void Lock(object __instance, out bool __state)
    {
        __state = false;
        Monitor.Enter(__instance, ref __state);
    }

    private static void Unlock(object __instance, bool __state)
    {
        if (__state)
            Monitor.Exit(__instance);
    }
}
