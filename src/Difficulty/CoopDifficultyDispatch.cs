// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Hashlink.Marshaling;
using Hashlink.Proxy.Clousre;
using Hashlink.Reflection.Members;
using Hashlink.Wrapper.Callbacks;
using ModCore.Modules;

namespace TwinCells.Difficulty;

// The pinned DCCM callback already marshals the native ABI to this managed signature.
// Bypass its object[] and rebuilt delegate chain when our event is the only handler.
internal sealed class CoopDifficultyDispatch<T> where T : Delegate
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly HlCallback _callback;
    private readonly List<Delegate> _handlers;
    private readonly Delegate _handler;
    private readonly Delegate _entry;
    private readonly T _fast;
    private readonly nint _originalPointer;

    internal readonly T Original;
    internal readonly T Fallback;

    private CoopDifficultyDispatch(HlCallback callback, List<Delegate> handlers, Delegate handler,
        Delegate entry, T fast, T fallback, T original, nint originalPointer)
    {
        _callback = callback;
        _handlers = handlers;
        _handler = handler;
        _entry = entry;
        _fast = fast;
        _originalPointer = originalPointer;
        Original = original;
        Fallback = fallback;
    }

    internal bool IsSoleHandler => _handlers.Count == 1 && ReferenceEquals(_handlers[0], _handler);
    internal static CoopDifficultyDispatch<T>? Bind(int functionIndex, Delegate handler, T fast)
    {
        var function = (HashlinkFunction)HashlinkMarshal.Module.GetFunctionByFIndex(functionIndex);
        var field = typeof(HashlinkHooks).GetField("managers", Instance)!;
        var managers = (IDictionary)field.GetValue(HashlinkHooks.Instance)!;
        var manager = managers[function.EntryPointer] ?? throw new InvalidOperationException("Difficulty hook manager is missing");
        return BindManager(manager, functionIndex, handler, fast);
    }

    internal static CoopDifficultyDispatch<T>? BindManager(object manager, int functionIndex, Delegate handler, T fast)
    {
        var type = manager.GetType();
        var callback = (HlCallback)type.GetField("callback", Instance)!.GetValue(manager)!;
        var entry = callback.Target;
        // Keep any foreign processor in control. Foreign event subscribers use the normal chain.
        if (entry == null || !ReferenceEquals(entry.Target, manager) || entry.Method.Name != $"hook_adapt_{functionIndex}")
            return null;

        var handlers = (List<Delegate>)type.GetField("hooks", Instance)!.GetValue(manager)!;
        var original = (HashlinkClosure)type.GetField("origClosure", Instance)!.GetValue(manager)!;
        var fallback = (T)entry.Method.CreateDelegate(typeof(T), manager);
        return new CoopDifficultyDispatch<T>(callback, handlers, handler, entry, fast,
            fallback, original.CreateDelegate<T>(), original.FunctionPtr);
    }

    internal void Activate()
    {
        if (ReferenceEquals(_callback.Target, _entry) && _callback.RedirectTarget == 0)
            _callback.Target = _fast;
    }

    internal void Restore()
    {
        if (ReferenceEquals(_callback.Target, _fast))
            _callback.Target = _entry;

        // DCCM's RemoveHook only removes the delegate. Its own native redirect skips all
        // managed dispatch once the last subscriber is gone. AddHook clears that redirect.
        if (_handlers.Count == 0 && ReferenceEquals(_callback.Target, _entry) && _callback.RedirectTarget == 0)
            _callback.RedirectTarget = _originalPointer;
    }
}
