using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeadCellsMultiplayerMod;

// The SDK exposes availability by polling. A process with a coarse timer tick can
// sleep for ~16 ms on even a 1 ms Delay. Arm one local, auto-reset timer per reader
// instead of raising the system clock rate or occupying a pool thread between polls.
internal sealed class SteamPollTimer : WaitHandle
{
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, nint callback, nint arg, bool resume);

    private long _activeUntil;

    internal SteamPollTimer()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134)) return;
        const uint highResolution = 2, synchronizeAndModify = 0x00100002;
        SafeWaitHandle = CreateWaitableTimerExW(0, 0, highResolution, synchronizeAndModify);
    }

    internal void Received() => _activeUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 16;
    internal void WaitForPoll(int idleMs)
    {
        int ms = Stopwatch.GetTimestamp() < _activeUntil ? 2 : idleMs;
        long due = -ms * TimeSpan.TicksPerMillisecond;
        if (!SafeWaitHandle.IsInvalid && SetWaitableTimer(SafeWaitHandle, ref due, 0, 0, 0, false))
            WaitOne();
        else Thread.Sleep(ms);
    }
}
