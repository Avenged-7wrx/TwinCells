// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Hashlink.Reflection.Members;
using Hashlink.Wrapper.Callbacks;
using ModCore.Modules;

namespace TwinCells.Platform;

public static partial class HookHub
{
    static partial void TrackPadEvent(Delegate? handler) => NativeHookRoutes.Track(handler);
}

internal static class NativeHookRoutes
{
    // DCCM owns the native entry and trampoline for the session. Park only its callback redirect
    // when the last subscriber leaves an exclusive route. A caller that already entered can
    // still use the same trampoline. Serialize subscription changes, never the calls themselves.
    private static readonly ConditionalWeakTable<object, Route> s_routes = new();
    private static readonly Lazy<bool> s_prepared = new(Install);
    [ThreadStatic] private static Delegate? t_handler;

    internal static void Prepare() => _ = s_prepared.Value;
    internal static void Track(Delegate? handler) => t_handler = handler;

    private static bool Install()
    {
        var manager = typeof(HashlinkHooks).Assembly.GetType("ModCore.Hooks.HashlinkHookManager", throwOnError: true)!;
        var harmony = new Harmony("TwinCells.DualSense.NativeRoutes");
        var unlock = Hook(nameof(Unlock));
        harmony.Patch(AccessTools.DeclaredMethod(manager, "AddHook"), prefix: Hook(nameof(BeforeAdd)), finalizer: unlock);
        harmony.Patch(AccessTools.DeclaredMethod(manager, "AddProcessor"), prefix: Hook(nameof(BeforeProcessor)), finalizer: unlock);
        harmony.Patch(AccessTools.DeclaredMethod(manager, "RemoveHook"), prefix: Hook(nameof(Lock)),
            postfix: Hook(nameof(AfterRemove)), finalizer: unlock);
        return true;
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

    private static void BeforeAdd(object __instance, Delegate __0, out bool __state)
    {
        Lock(__instance, out __state);
        // DCCM's own AddHook clears the redirect when it adds the handler.
        if (t_handler == __0 && !s_routes.TryGetValue(__instance, out _) && Route.TryCapture(__instance) is { } created)
            s_routes.Add(__instance, created);
    }

    private static void BeforeProcessor(object __instance, out bool __state)
    {
        Lock(__instance, out __state);
        // A processor keeps this route, even when its event list is empty.
        s_routes.Remove(__instance);
    }

    private static void AfterRemove(object __instance)
    {
        if (s_routes.TryGetValue(__instance, out var route))
            route.Release();
    }

    private sealed class Route
    {
        private static readonly Type s_manager = typeof(HashlinkHooks).Assembly.GetType("ModCore.Hooks.HashlinkHookManager", true)!;
        private static readonly FieldInfo s_hooks = AccessTools.DeclaredField(s_manager, "hooks");
        private static readonly FieldInfo s_callback = AccessTools.DeclaredField(s_manager, "callback");
        private static readonly FieldInfo s_function = AccessTools.DeclaredField(s_manager, "function");
        private static readonly FieldInfo s_native = AccessTools.DeclaredField(s_manager, "hook");
        private readonly List<Delegate> _handlers;
        private readonly HlCallback _entry;
        private readonly Delegate _adapter;
        private readonly nint _original;

        private Route(List<Delegate> handlers, HlCallback entry, Delegate adapter, nint original)
        {
            _handlers = handlers;
            _entry = entry;
            _adapter = adapter;
            _original = original;
        }

        internal static Route? TryCapture(object manager)
        {
            if (s_hooks.GetValue(manager) is not List<Delegate> { Count: 0 } handlers ||
                s_callback.GetValue(manager) is not HlCallback entry || entry.Target is not Delegate target ||
                !ReferenceEquals(target.Target, manager) ||
                s_function.GetValue(manager) is not HashlinkFunction body ||
                target.Method.Name != $"hook_adapt_{body.FunctionIndex}" ||
                s_native.GetValue(manager) is not NativeHooks.HookHandle native || native.Original == 0 ||
                entry.RedirectTarget != native.Original)
                return null;
            return new Route(handlers, entry, target, native.Original);
        }

        internal void Release()
        {
            if (_handlers.Count == 0 && _entry.RedirectTarget == 0 && ReferenceEquals(_entry.Target, _adapter))
                _entry.RedirectTarget = _original;
        }
    }
}
