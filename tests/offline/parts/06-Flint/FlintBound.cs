// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.Flint (M1 batch B6a; tests-matrix 1.2 row 6, 1.3 "bound kind"; the later row Flint.managed moved in).
// It replaces the Alpha2 route-E drivers Test-Managed.ps1 and Invoke-Managed.ps1 of flint-guard-20261108 (they loaded the
// base release 378BE6B0 and the candidate DLL from the audit host and checked the actual policy once per mode, in an
// isolated pwsh). Invoke-Managed.ps1 held its checks itself; they are ported here line for line (its lines 13-27): the 18
// kinds, each judged before and after the install through both overloads of KingWeaponSupport.RequiresVisualOnlyRemoteReplay
// with a null runtime weapon, called by reflection as Alpha2 did ($three.Invoke / $one.Invoke); a BehemothHammer kind (the
// trimmed id, ignoring case) must change from false to true with the reason kind-behemoth-hammer-v35 in mode fixed, every
// other kind and every kind in the other modes must keep its verdict, reason and one-argument verdict; then
// ready-mode-and-counter. As in Alpha2, CoopFlintFix.Install() is called once more after the install (idempotence). Each
// mode is one G9 child process with TwinCells.dll and the pinned DCCM host files of RefDir; the module is installed (or
// switched off) through ModuleHost.InstallForTest.
// Modes (tests-matrix 1.3): baseline = switched off by the canonical switch TC_FLINT_DISABLE (new in M1: nothing installed,
// so every kind keeps its verdict and the part's Initialize never runs: ready-mode-and-counter expects Ready, Disabled and
// the error unset and no decision); fixed = installed; disabled = installed with the part's inner switch
// COOP_FLINT_GUARD_DISABLE=1 (call time in Alpha2 and in M1: the prefix stays and returns true; read from the process
// environment at install, so this driver sets it as Invoke-Managed.ps1 did). Then the M1 lines: the module's terminal line,
// the prefix on the three-parameter overload only, and after the run the rollback leaves nothing. fixed and disabled patch
// with HarmonyX and run in the default context (G9.ps1 $DefaultContext); baseline patches nothing and runs collectible.
// Pinned (suites.json): 23/23 in every mode (19 Alpha2 checks, 4 M1 lines).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class FlintBound
    {
        private const string Owner = "CoopFlintFix.BehemothHammer.20261108";
        private const string InnerSwitch = "COOP_FLINT_GUARD_DISABLE";
        // Invoke-Managed.ps1:13, in its order
        private static readonly string?[] Kinds = { null, "", "StartSword", "StartBow", "BehemothHammer", "behemothhammer", " BehemothHammer ", "BehemothHammer2", "MiniBehemothHammer", "Hammer", "Flint", "PoweredMelee", "PowerfulMelee", "IceBow", "HeavyCrossBow", "Shovel", "Rapier", "AssaultShield" };

        private sealed class Verdict
        {
            public bool Value, One;
            public string? Reason;
            public override string ToString() => "value=" + Value + " reason=" + (Reason ?? "null") + " one=" + One;
        }

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            if (mode == "baseline")
                env["TC_FLINT_DISABLE"] = "1";
            else if (mode != "fixed" && mode != "disabled")
                throw new ArgumentException("unknown mode " + mode);
            bool on = mode != "baseline";
            // Invoke-Managed.ps1:10-12: the policy type and its one- and three-parameter overloads
            const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            var policy = typeof(ModuleHost).Assembly.GetType("DeadCellsMultiplayerMod.Ghost.KingWeaponSupport", true)!;
            var one = policy.GetMethods(S).Single(m => m.Name == "RequiresVisualOnlyRemoteReplay" && m.GetParameters().Length == 1);
            var three = policy.GetMethods(S).Single(m => m.Name == "RequiresVisualOnlyRemoteReplay" && m.GetParameters().Length == 3);
            // Invoke-Managed.ps1:12 Verdict: the three-parameter call (null runtime weapon, the out reason) and the one-parameter call
            Verdict Judge(string? kind)
            {
                var args = new object?[] { kind, null, null };
                bool value = (bool)three.Invoke(null, args)!;
                return new Verdict { Value = value, Reason = (string?)args[2], One = (bool)one.Invoke(null, new object?[] { kind })! };
            }

            var before = Kinds.Select(Judge).ToList();
            string? saved = Environment.GetEnvironmentVariable(InnerSwitch);
            try
            {
                // Invoke-Managed.ps1:16-17: the inner switch for mode disabled, cleared otherwise; Install twice (the second is
                // a no-op: Ready). In M1 the first install is the module's, through ModuleHost; a switched-off module never
                // installs, so baseline makes no direct call (it would install outside HookHub)
                Environment.SetEnvironmentVariable(InnerSwitch, mode == "disabled" ? "1" : null);
                BoundKit.Install(run, env, ModuleId.Flint);
                if (on)
                    CoopFlintFix.Install();
                // Invoke-Managed.ps1:19-25: one check per kind
                for (int i = 0; i < Kinds.Length; i++)
                {
                    var after = Judge(Kinds[i]);
                    bool native = string.Equals((Kinds[i] ?? "").Trim(), "BehemothHammer", StringComparison.OrdinalIgnoreCase);
                    bool changed = native && mode == "fixed";
                    bool pass = changed
                        ? !before[i].Value && after.Value && after.One && string.Equals(after.Reason, "kind-behemoth-hammer-v35", StringComparison.Ordinal)
                        : after.Value == before[i].Value && after.One == before[i].One && string.Equals(after.Reason, before[i].Reason, StringComparison.Ordinal);
                    run.Check("kind-" + i.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + "-" + (Kinds[i] == null ? "null" : "'" + Kinds[i] + "'"), pass, "before " + before[i] + "; after " + after);
                }

                // Invoke-Managed.ps1:26 (baseline is new in M1: the module is off, Initialize never ran)
                long decisions = CoopFlintFix.GuardedDecisions;
                bool ready = on
                    ? CoopFlintFix.Ready && CoopFlintFix.Disabled == (mode == "disabled") && string.IsNullOrEmpty(CoopFlintFix.InitializationError) && decisions == (mode == "fixed" ? 6 : 0)
                    : !CoopFlintFix.Ready && !CoopFlintFix.Disabled && string.IsNullOrEmpty(CoopFlintFix.InitializationError) && decisions == 0;
                run.Check("ready-mode-and-counter", ready, "Ready=" + CoopFlintFix.Ready + " Disabled=" + CoopFlintFix.Disabled + " error=" + (CoopFlintFix.InitializationError ?? "null") + " decisions=" + decisions);

                string expected = on
                    ? "^CoopFlintFix 0\\.1\\.0-candidate installed in \\d+ ms: harmony=1 transpilers=0 hooks=0 adopted=0$"
                    : "^CoopFlintFix switched off by TC_FLINT_DISABLE$";
                run.One("m1-module-line", expected);
                var pre = BoundKit.Owners(three, "prefix");
                run.Check("m1-patches-on-target", on ? pre.SequenceEqual(new[] { Owner }) && BoundKit.Owners(three, "postfix").Count == 0 && !BoundKit.Patched(one) : !BoundKit.Patched(three) && !BoundKit.Patched(one),
                          "three-parameter prefix [" + string.Join(",", pre) + "], one-parameter patched=" + BoundKit.Patched(one));
            }
            finally
            {
                Environment.SetEnvironmentVariable(InnerSwitch, saved);
                if (on)
                {
                    var rb = HookHub.Rollback(ModuleId.Flint);
                    run.Check("m1-rollback", rb.Complete && rb.Steps == 1 && rb.Done == 1, rb.Text);
                }
                else
                    run.Check("m1-rollback", true);
                run.Check("m1-nothing-left", !BoundKit.Patched(three) && !BoundKit.Patched(one), "patches left on " + HookHub.TargetKey(three));
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }
    }
}
