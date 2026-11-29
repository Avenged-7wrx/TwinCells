// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// One fault gate for every Alpha2 copy (migration design 1.5; infra.md 1.5, 3.2; batch B2): the pack's PartGate (ModuleHost's
// module forwarding gate, B3) and the gates of the parts (B5-B11), each with the policy of its old copy (FaultPolicies).
// Counting is shared; the members keep the return shapes the old copies had, so a converted call site maps member to member
// (G-PARITY class GATE, member map written in B2c):
//   Fail()                        counts, returns Tripped                 (PartyHud, TransitionGate, BranchVisibility,
//                                                                           DeathSound gates)
//   FaultEdge()                   counts, true exactly once: the trip     (CoopDiagFaultGate.Fault, PadFixGate.Fail,
//                                                                           CoopBossTargetFaultGate.Fail)
//   FailReport()                  counts, (first fault, tripped now)      (BossOutroFaultGate.Fail)
//   Fail(out first, out trip)     counts, the same two flags              (NameplateFaultGate.Fail)
//   Fail(error)                   counts, logs through Sink, returns Tripped (LobbyCore.FaultGate.Fail, OptFaultGate.Fail)
//   Fail(what, error)             counts, logs through Sink, returns Tripped (PartGate.Fail; the module gate)
// "first" is the gate's first fault ever, "trip" / "tripped now" is true for exactly one fault: the one that tripped it
// (an atomic compare-exchange decides, so two threads never both see it). A tripped gate stays tripped; Ok() resets only
// the consecutive count. All counters are Interlocked (infra 3.2.1: behaviour neutral for game-thread users).
// Fail(error) writes the text of the LobbyCore/Opt copies (SRC LobbyCore.FaultGate.Fail, OptCore.cs:66-72: "{Part} fault{Off}:
// {Error}" for the first fault and for every fault once tripped): "<Owner> fault: <message>" or "<Owner> fault; part
// switched off for this session: <message>", message = GetBaseException().Message. Fail(what, error) writes the PartGate
// lines in the infra 3.1.5 grammar: "<Owner> <what> fault: <message>" for the first fault and "<Owner> <what> switched off
// for this session after <n> faults" at the trip, message = the innermost one (PackHost.Innermost).
// The two per-instance options of migration design 1.5 are members instead: ReportTripOnce is FaultEdge (infra 3.2.1's name),
// LogEveryFaultAfterTrip is Fail(error); so a converted call site changes one member, never adds an option constant.
// QA (D-M1-10, infra 3.2.3): TC_QA_FAULT=<Part>@gate:<gate> makes Ok() of the gate whose Owner is <gate> throw, so the
// part's own catch -> Fail path trips it with no edit to the part. Armed only by ArmQa with a COOP_PROBE=1 snapshot (B3).
// M1 B3b (gap G2-B3-2): the fault arms only the gate of that part. A gate belongs to the module whose code constructed it:
// ModuleHost runs every call into a module (Create, Initialize, OnFrameUpdate, OnGameInit, AfterRollback) inside
// EnterModule(<row>), and the constructor records that row (Module); ForModule gives the module forwarding gate its row.
// Ok() throws only when both the owner and the module match the armed fault, so another part's gate with the same owner
// name ("load", "ready", "boss") never throws. A gate constructed outside every module call (Module = 0) is never armed
// (each part batch checks that its gates are constructed during Initialize, as their static fields are today, infra
// 3.2.3 "each use site is checked when ported"). M1 B3 fixes round 1 (VERIFIED limit, G10 qa-gate-unattributed): when
// the fault is armed and a gate with the armed owner is constructed outside every module call (a static holder whose type
// initializer first runs in a patch callback or on another thread), QaNote gets one line per arming,
// "TC_QA_FAULT=<Part>@gate:<gate>: gate <gate> was built outside every module call and is not armed", so a QA run shows
// that the fault will not fire. A gate constructed before Install (before ArmQa) is never noted: nothing is armed yet
// (M1 B3 fixes round 2; no part code runs before Install). M1 B3 fixes round 2 (G10 qa-gate-cross-module): a gate with the
// armed owner constructed during another module's call (a cross-part static holder that another part touches first) gets
// one line per arming too, "TC_QA_FAULT=<Part>@gate:<gate>: gate <gate> was built during <Part2>'s call and is not
// armed" (it may also be <Part2>'s own gate of that name, which is correctly not armed). ForModule's gates carry their row
// from the start (never noted). Each part batch checks that its static gate holders are first touched inside its own
// module's calls.
// The class is not sealed: a part whose probe reads its gate by type name keeps a subclass with the old name (PadFixGate,
// migration design 1.5). B2 review round 1: the C-side pad probe (alpha2-pad probe CoopPadFixProbe.cs:132-135) reads a
// public bool FIELD named Tripped of every PadFixStatus value whose type is named PadFixGate (and the Faults property), so
// "one line" is not enough: the subclass declares `public new volatile bool Tripped;` and sets it in OnTripped(), the
// protected hook this class calls once, at the trip edge (tests/offline/platform/FaultGateTests.cs runs the probe's read).
// B7 writes it as:
//   public sealed class PadFixGate : FaultGate { public new volatile bool Tripped;
//     public PadFixGate(string name) : base(name, FaultPolicies.Standard) { } protected override void OnTripped() => Tripped = true; }
// Pure: tests/offline/platform/FaultGateTests.cs.
using System;
using System.Globalization;
using System.Reflection;
using System.Threading;

namespace TwinCells.Platform
{
    public class FaultGate
    {
        private static volatile string? s_qaGate;
        private static volatile int s_qaModule;
        private static volatile string? s_qaPart;
        private static volatile Action<string>? s_qaNote;
        private static int s_qaNoted;
        private static int s_qaNotedOther;

        [ThreadStatic]
        private static int t_module;

        private int _consecutive;
        private long _total;
        private int _tripped;

        public FaultGate(string owner, FaultPolicy policy)
            : this(owner, policy, t_module)
        {
            // the QA notes (ForModule's gates, made by the private constructor, are never noted)
            if (Module == 0)
                NoteUnattributed(owner);
            else if (Module != s_qaModule)
                NoteOtherModule(owner, Module);
        }

        private FaultGate(string owner, FaultPolicy policy, int module)
        {
            if (string.IsNullOrEmpty(owner))
                throw new ArgumentException("a fault gate has an owner", nameof(owner));
            if (!policy.IsValid)
                throw new ArgumentException("not a fault policy (use FaultPolicies)", nameof(policy));
            Owner = owner;
            Policy = policy;
            Module = module;
        }

        /// <summary>The gate's name in log lines and in TC_QA_FAULT=&lt;Part&gt;@gate:&lt;Owner&gt;.</summary>
        public string Owner { get; }

        /// <summary>M1 B3b: the module row (1..30) whose code constructed this gate (ModuleHost's module scope), or 0.</summary>
        internal int Module { get; private set; }

        public FaultPolicy Policy { get; }

        /// <summary>Receives the lines of <see cref="Fail(Exception)"/> and <see cref="Fail(string, Exception)"/>; a sink that
        /// throws is ignored.</summary>
        public Action<string>? Sink { get; set; }

        public bool Tripped => Volatile.Read(ref _tripped) != 0;

        /// <summary>Faults counted so far (the old gates' Faults / Total).</summary>
        public long Faults => Interlocked.Read(ref _total);

        public int Consecutive => Volatile.Read(ref _consecutive);

        /// <summary>A success: resets the consecutive count (not the total, not a trip). The QA gate fault throws here.</summary>
        public void Ok()
        {
            var qa = s_qaGate;
            if (qa != null && Module != 0 && Module == s_qaModule && string.Equals(qa, Owner, StringComparison.Ordinal))
                throw new InvalidOperationException("QA fault injection: TC_QA_FAULT gate " + Owner);
            Volatile.Write(ref _consecutive, 0);
        }

        /// <summary>Counts one fault; returns <see cref="Tripped"/> after counting.</summary>
        public bool Fail()
        {
            Count(out _, out _);
            return Tripped;
        }

        /// <summary>Counts one fault; true exactly once, for the fault that trips the gate.</summary>
        public bool FaultEdge()
        {
            Count(out _, out bool now);
            return now;
        }

        /// <summary>Counts one fault; First = the gate's first fault, TrippedNow = this fault tripped it.</summary>
        public (bool First, bool TrippedNow) FailReport()
        {
            Count(out long n, out bool now);
            return (n == 1, now);
        }

        /// <summary>Counts one fault; first = the gate's first fault, trip = this fault tripped it.</summary>
        public void Fail(out bool first, out bool trip)
        {
            Count(out long n, out trip);
            first = n == 1;
        }

        /// <summary>The LobbyCore / Opt form: counts one fault, writes "&lt;Owner&gt; fault: &lt;message&gt;" for the first fault
        /// and "&lt;Owner&gt; fault; part switched off for this session: &lt;message&gt;" for every fault once tripped (through
        /// <see cref="Sink"/>), returns <see cref="Tripped"/>.</summary>
        public bool Fail(Exception error)
        {
            Count(out long n, out _);
            bool tripped = Tripped;
            if (n == 1 || tripped)
                Emit(Owner + " fault" + (tripped ? "; part switched off for this session" : string.Empty) + ": " + (error?.GetBaseException().Message ?? string.Empty));
            return tripped;
        }

        /// <summary>The module gate form (PartGate): counts one fault of <paramref name="what"/> (for example "frame"),
        /// writes the first-fault and trip lines through <see cref="Sink"/>, returns <see cref="Tripped"/>.</summary>
        public bool Fail(string what, Exception error)
        {
            Count(out long n, out bool now);
            if (n == 1)
                Emit(Owner + " " + what + " fault: " + Innermost(error));
            if (now)
                Emit(Owner + " " + what + " switched off for this session after " + n.ToString(CultureInfo.InvariantCulture) + " faults");
            return Tripped;
        }

        private void Count(out long total, out bool trippedNow)
        {
            total = Interlocked.Increment(ref _total);
            int consecutive = Interlocked.Increment(ref _consecutive);
            trippedNow = Policy.ShouldTrip(consecutive, total) && Interlocked.CompareExchange(ref _tripped, 1, 0) == 0;
            if (trippedNow)
                OnTripped();
        }

        /// <summary>Called exactly once per gate, by the fault that trips it (after the compare-exchange decided the trip), on
        /// that fault's thread and before the member that counted it returns. A subclass that keeps the trip in a member of its
        /// own sets it here (PadFixGate's public field Tripped, which the pad probe reads by reflection). It must not throw.</summary>
        protected virtual void OnTripped()
        {
        }

        private void Emit(string line)
        {
            try
            {
                Sink?.Invoke(line);
            }
            catch
            {
                // a log sink never turns a counted fault into a second one
            }
        }

        /// <summary>The innermost message (TargetInvocationException / TypeInitializationException unwrapped), as the pack's
        /// PackHost.Innermost.</summary>
        public static string Innermost(Exception? error)
        {
            if (error == null)
                return string.Empty;
            while ((error is TargetInvocationException || error is TypeInitializationException) && error.InnerException != null)
                error = error.InnerException;
            return error.Message;
        }

        /// <summary>Arms the QA gate fault from the switch snapshot (ModuleHost, B3): only with COOP_PROBE=1 and a
        /// TC_QA_FAULT of kind gate; otherwise disarms. Returns whether it is armed.</summary>
        internal static bool ArmQa(SwitchSnapshot? snapshot)
        {
            var fault = snapshot?.Fault;
            Volatile.Write(ref s_qaNoted, 0);
            Volatile.Write(ref s_qaNotedOther, 0);
            if (snapshot == null || !snapshot.Probe || fault == null || fault.Kind != QaFaultKind.Gate || string.IsNullOrEmpty(fault.Gate))
            {
                s_qaGate = null;
                s_qaModule = 0;
                s_qaPart = null;
                return false;
            }

            s_qaModule = fault.Row;
            s_qaPart = fault.Part;
            s_qaGate = fault.Gate;
            return true;
        }

        /// <summary>M1 B3 fixes round 1 (ModuleHost): receives the one note per arming about a gate with the armed owner
        /// that was constructed outside every module call (it is not armed); null = no note.</summary>
        internal static Action<string>? QaNote
        {
            get => s_qaNote;
            set => s_qaNote = value;
        }

        // a gate of no module whose owner is the armed one: the fault cannot reach it (once per arming)
        private static void NoteUnattributed(string owner)
        {
            var qa = s_qaGate;
            if (qa == null || !string.Equals(qa, owner, StringComparison.Ordinal) || Interlocked.Exchange(ref s_qaNoted, 1) != 0)
                return;
            try
            {
                s_qaNote?.Invoke(SwitchTable.QaFaultName + "=" + s_qaPart + "@gate:" + owner + ": gate " + owner + " was built outside every module call and is not armed");
            }
            catch
            {
                // a note never breaks a constructor
            }
        }

        // M1 B3 fixes round 2: a gate of another module whose owner is the armed one (once per arming)
        private static void NoteOtherModule(string owner, int module)
        {
            var qa = s_qaGate;
            if (qa == null || !string.Equals(qa, owner, StringComparison.Ordinal) || Interlocked.Exchange(ref s_qaNotedOther, 1) != 0)
                return;
            try
            {
                var part = ModuleTable.IsDefined((ModuleId)module) ? ModuleTable.Row((ModuleId)module).Name : module.ToString(CultureInfo.InvariantCulture);
                s_qaNote?.Invoke(SwitchTable.QaFaultName + "=" + s_qaPart + "@gate:" + owner + ": gate " + owner + " was built during " + part + "'s call and is not armed");
            }
            catch
            {
                // a note never breaks a constructor
            }
        }

        /// <summary>The owner whose Ok() throws (QA), or null.</summary>
        internal static string? QaGate => s_qaGate;

        /// <summary>M1 B3b: the module row of the armed gate fault (0 when none is armed).</summary>
        internal static int QaModule => s_qaModule;

        /// <summary>M1 B3b (ModuleHost): the module forwarding gate of a row (owner = the Alpha2 part name, Standard policy
        /// 8/64 as the pack's PartGate), attributed to that row.</summary>
        internal static FaultGate ForModule(ModuleRow row)
        {
            if (row == null)
                throw new ArgumentNullException(nameof(row));
            return new FaultGate(row.Name, FaultPolicies.Standard, row.Number);
        }

        /// <summary>M1 B3b (ModuleHost): from now on, on this thread, gates constructed belong to module row
        /// <paramref name="module"/>. Returns the previous row for <see cref="ExitModule"/> (calls nest).</summary>
        internal static int EnterModule(int module)
        {
            int previous = t_module;
            t_module = module;
            return previous;
        }

        /// <summary>M1 B3b: restores the module scope <see cref="EnterModule"/> returned.</summary>
        internal static void ExitModule(int previous) => t_module = previous;
    }
}
