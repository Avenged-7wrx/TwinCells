// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace TwinCells.Platform;

// SDL dispatches Win32 messages on the game thread. Arm the timer only while waiting for an output reset.
internal static class DualSenseExitPump
{
    private const uint CloseMessage = 0x0010, NcDestroyMessage = 0x0082;
    private const int CloseTag = 0x54434453;
    private static nuint s_timer, s_nextClose;
    private static int s_ownerThread;
    private static TimerProc? s_procedure;
    private static WindowProc? s_closeProcedure;
    private static Action? s_tick;
    private static CloseRequest? s_pendingClose;

    private sealed record CloseRequest(nuint Token, Func<bool> IsActive);

    internal static bool Start(Action tick)
    {
        s_procedure ??= OnTimer;
        Volatile.Write(ref s_ownerThread, Environment.CurrentManagedThreadId);
        s_timer = SetTimer(0, 0, 16, s_procedure);
        Volatile.Write(ref s_tick, s_timer != 0 ? tick : null);
        return s_timer != 0;
    }

    internal static bool PostClose(nint sdlWindow, Func<bool> isActive)
    {
        StopPolling();
        if (!isActive())
            return false;
        if (Volatile.Read(ref s_pendingClose) != null)
            return true;

        nint window = DualSenseSdl.FindGameWindowOnCurrentThread(sdlWindow);
        if (window == 0)
            return false;

        s_closeProcedure ??= OnWindowMessage;
        var request = new CloseRequest(++s_nextClose, isActive);
        if (SetWindowSubclass(window, s_closeProcedure, request.Token, 0) == 0)
            return false;
        Volatile.Write(ref s_pendingClose, request);
        if (isActive() && PostMessageW(window, CloseMessage, request.Token, CloseTag) != 0)
            return true;

        Interlocked.CompareExchange(ref s_pendingClose, null, request);
        RemoveWindowSubclass(window, s_closeProcedure, request.Token);
        return false;
    }

    internal static void Stop()
    {
        Interlocked.Exchange(ref s_pendingClose, null);
        StopPolling();
    }

    private static void StopPolling()
    {
        Volatile.Write(ref s_tick, null);
        if (Environment.CurrentManagedThreadId == Volatile.Read(ref s_ownerThread))
            StopOnOwnerThread();
    }

    private static void StopOnOwnerThread()
    {
        if (s_timer == 0)
            return;
        nuint timer = s_timer;
        s_timer = 0;
        KillTimer(0, timer);
    }

    private static void OnTimer(nint window, uint message, nuint timer, uint time)
    {
        if (timer != s_timer)
            return;
        var tick = Volatile.Read(ref s_tick);
        if (tick == null)
            StopOnOwnerThread();
        else
            tick();
    }

    private static nint OnWindowMessage(nint window, uint message, nuint wParam, nint lParam, nuint id, nint data)
    {
        if (message == CloseMessage && lParam == CloseTag && wParam == id)
        {
            var request = Volatile.Read(ref s_pendingClose);
            // A foreign-thread shutdown can cancel the request without touching this window.
            // Leave the subclass installed until delivery so a cancelled WM_CLOSE is swallowed.
            RemoveWindowSubclass(window, s_closeProcedure!, id);
            if (request?.Token != id || Interlocked.CompareExchange(ref s_pendingClose, null, request) != request ||
                !request.IsActive())
                return 0;

            return DefSubclassProc(window, CloseMessage, 0, 0);
        }

        if (message == NcDestroyMessage)
        {
            var request = Volatile.Read(ref s_pendingClose);
            if (request?.Token == id)
                Interlocked.CompareExchange(ref s_pendingClose, null, request);
            RemoveWindowSubclass(window, s_closeProcedure!, id);
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void TimerProc(nint window, uint message, nuint timer, uint time);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nint data);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nuint SetTimer(nint window, nuint timer, uint milliseconds, TimerProc procedure);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int KillTimer(nint window, nuint timer);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int PostMessageW(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern int SetWindowSubclass(nint window, WindowProc procedure, nuint id, nint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern int RemoveWindowSubclass(nint window, WindowProc procedure, nuint id);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
}
