// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Breadcrumb record of parts 1, 2 and 14 (migration design 1.1 "src/Diagnostics/LastStep.cs", 2.2 rows 1, 2, 3 and 14; batch
// B2). The breadcrumb marks of those parts (B5) call Enter(step) / Exit(step) with a step id "p<part>.<place>.<what>"
// (the BREADCRUMB class of G-PARITY, build/gates/parity-rules.tsv rows breadcrumb-call, accepts exactly these two calls).
// The record keeps the LAST mark of the process: the step, whether it was an exit, a sequence number, the thread and the
// time. CoopDiag's STALL and "STALL ended" lines append Tail() (B5), so a frozen game thread shows the step it entered and
// never left. M2a replaces this one-record form by the ring buffer.
//
// The one-shot QA stall (decision D-M1-10): TC_QA_STALL=<step>:<ms> makes the first mark of that step sleep <ms> once,
// after the mark is recorded, so the STALL line names the step. It is armed by Arm(SwitchSnapshot) only when the snapshot
// says COOP_PROBE=1 (QA runs); players never reach it. Nothing arms it before ModuleHost exists (B3).
//
// Cost per mark (part 14 marks every hit of every entity): no allocation and no lock object. Writers take a sequence lock
// (one compare-exchange, the version is odd while a mark is written), readers retry until they read a stable version, so
// a reader never sees the step of one mark with the exit flag of another. Never throws.
// Pure: no game, DCCM or Harmony type. tests/offline/platform/LastStepTests.cs runs it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using TwinCells.Platform;

namespace TwinCells.Diagnostics
{
    /// <summary>One breadcrumb mark as read by <see cref="LastStep.Current"/>.</summary>
    public readonly struct Crumb
    {
        public Crumb(string? step, bool isExit, long seq, int threadId, long timestamp)
        {
            Step = step;
            IsExit = isExit;
            Seq = seq;
            ThreadId = threadId;
            Timestamp = timestamp;
        }

        /// <summary>The step id, or null when no mark was made yet (or the record could not be read stably).</summary>
        public string? Step { get; }

        /// <summary>True for a mark made by <see cref="LastStep.Exit"/>.</summary>
        public bool IsExit { get; }

        /// <summary>Number of marks made so far in this process (1 = the first mark); 0 when <see cref="Step"/> is null.</summary>
        public long Seq { get; }

        public int ThreadId { get; }

        /// <summary><see cref="Stopwatch.GetTimestamp"/> at the mark.</summary>
        public long Timestamp { get; }

        public bool IsEmpty => Step == null;
    }

    public static class LastStep
    {
        // The breadcrumb ids of migration design 2.2 (rows 1, 2, 14). TC_QA_STALL accepts only these. B5 places the marks and
        // may extend this list in the same commit.
        private static readonly string[] Known =
        {
            "p1.pin.target", "p1.after.enter", "p1.after.capture", "p1.after.write", "p1.after.exit",
            "p2.ensure.enter", "p2.ensure.exit", "p2.select.enter", "p2.select.resolve", "p2.select.exit",
            "p14.hit.enter", "p14.hit.forward", "p14.hit.exit",
        };

        /// <summary>Upper bound of a QA stall (TC_QA_STALL), in milliseconds.</summary>
        public const int MaxStallMilliseconds = 300000;

        // Sequence lock: even = stable, odd = a mark is being written. Completed marks = version / 2.
        private static long s_version;
        private static string? s_step;
        private static bool s_exit;
        private static int s_thread;
        private static long s_timestamp;

        // QA stall (armed only through Arm, only with COOP_PROBE=1).
        private static volatile string? s_stallStep;
        private static int s_stallMs;
        private static int s_stallFired;

        /// <summary>The breadcrumb ids TC_QA_STALL may name.</summary>
        public static IReadOnlyList<string> KnownSteps { get; } = Array.AsReadOnly(Known);

        public static bool IsKnownStep(string? step) => step != null && Array.IndexOf(Known, step) >= 0;

        /// <summary>Receives the two lines of a QA stall ("QA stall at ...: sleeping ...", "... ended"). ModuleHost (B3)
        /// points it at the TwinCells log; a sink that throws is ignored.</summary>
        public static Action<string>? Log { get; set; }

        /// <summary>Test seam for the stall's sleep (Thread.Sleep in the game).</summary>
        internal static Action<int> StallSleep = Thread.Sleep;

        /// <summary>Marks a step as entered (or an intermediate point of a step).</summary>
        public static void Enter(string step) => Mark(step, false);

        /// <summary>Marks a step as left (the exit mark sits in a finally).</summary>
        public static void Exit(string step) => Mark(step, true);

        private static void Mark(string step, bool exit)
        {
            long v;
            var spin = new SpinWait();
            while (true)
            {
                v = Volatile.Read(ref s_version);
                if ((v & 1) == 0 && Interlocked.CompareExchange(ref s_version, v + 1, v) == v)
                    break;
                spin.SpinOnce();
            }

            s_step = step;
            s_exit = exit;
            s_thread = Environment.CurrentManagedThreadId;
            s_timestamp = Stopwatch.GetTimestamp();
            Volatile.Write(ref s_version, v + 2);

            var stall = s_stallStep;
            if (stall != null && string.Equals(stall, step, StringComparison.Ordinal))
                FireStall(step);
        }

        private static void FireStall(string step)
        {
            if (Interlocked.Exchange(ref s_stallFired, 1) != 0)
                return;
            int ms = Volatile.Read(ref s_stallMs);
            Emit("QA stall at " + step + ": sleeping " + ms.ToString(CultureInfo.InvariantCulture) + " ms (TC_QA_STALL)");
            try
            {
                StallSleep(ms);
            }
            catch
            {
                // QA only; a breadcrumb never throws into the part
            }

            Emit("QA stall at " + step + " ended");
        }

        private static void Emit(string line)
        {
            try
            {
                Log?.Invoke(line);
            }
            catch
            {
                // a log sink never breaks a breadcrumb
            }
        }

        /// <summary>The last mark, read consistently (step, exit flag, sequence, thread and time of the same mark).</summary>
        public static Crumb Current
        {
            get
            {
                var spin = new SpinWait();
                for (int attempt = 0; attempt < 4096; attempt++)
                {
                    long v1 = Volatile.Read(ref s_version);
                    if ((v1 & 1) == 0)
                    {
                        var step = s_step;
                        var exit = s_exit;
                        var thread = s_thread;
                        var timestamp = s_timestamp;
                        Interlocked.MemoryBarrier();
                        if (Volatile.Read(ref s_version) == v1)
                            return step == null ? default : new Crumb(step, exit, v1 / 2, thread, timestamp);
                    }

                    spin.SpinOnce();
                }

                return default;
            }
        }

        /// <summary>The tail CoopDiag appends to its STALL lines (B5): "last step p2.select.enter (open) seq=17 thread=1
        /// age=4012 ms", "(closed)" after an exit mark, "last step none" before the first mark.</summary>
        public static string Tail() => Tail(Current, Stopwatch.GetTimestamp());

        internal static string Tail(Crumb c, long now)
        {
            if (c.IsEmpty)
                return "last step none";
            long ageMs = (now - c.Timestamp) * 1000 / Stopwatch.Frequency;
            if (ageMs < 0)
                ageMs = 0;
            return "last step " + c.Step + (c.IsExit ? " (closed)" : " (open)") +
                   " seq=" + c.Seq.ToString(CultureInfo.InvariantCulture) +
                   " thread=" + c.ThreadId.ToString(CultureInfo.InvariantCulture) +
                   " age=" + ageMs.ToString(CultureInfo.InvariantCulture) + " ms";
        }

        /// <summary>Arms the one-shot QA stall from the switch snapshot (ModuleHost, B3, once at install). Arms only when
        /// the snapshot says COOP_PROBE=1 and carries a valid TC_QA_STALL; otherwise disarms. Returns whether it is armed
        /// (the "QA armed" line is one of the snapshot's notes).</summary>
        internal static bool Arm(SwitchSnapshot? snapshot)
        {
            s_stallStep = null;
            var stall = snapshot?.Stall;
            if (snapshot == null || !snapshot.Probe || stall == null)
                return false;
            if (!IsKnownStep(stall.Step) || stall.Milliseconds < 1 || stall.Milliseconds > MaxStallMilliseconds)
                return false;
            Volatile.Write(ref s_stallMs, stall.Milliseconds);
            Volatile.Write(ref s_stallFired, 0);
            s_stallStep = stall.Step;
            return true;
        }

        /// <summary>True while a stall is armed and has not fired.</summary>
        public static bool StallPending => s_stallStep != null && Volatile.Read(ref s_stallFired) == 0;

        /// <summary>Clears the record and the stall (tests; ModuleHost.InstallForTest in B3). Not for concurrent use.</summary>
        internal static void Reset()
        {
            s_stallStep = null;
            Volatile.Write(ref s_stallFired, 0);
            Volatile.Write(ref s_stallMs, 0);
            s_step = null;
            s_exit = false;
            s_thread = 0;
            s_timestamp = 0;
            Volatile.Write(ref s_version, 0);
        }
    }
}
