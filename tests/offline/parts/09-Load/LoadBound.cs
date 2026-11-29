// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.Load (M1 B6 fixes round 1; finding "part 9's DCCM file-pin checks have offline tests only for the
// matching path"; tests-matrix 1.2 row 9 has the rules suite only, this suite is added on top of it). Part 9 keeps SRC's
// two DCCM framework file checks at their sites (D-M1-08; ChainCache.cs: Loaded("HashlinkSharp","HashlinkSharp.dll") and the
// direct 0Harmony.dll check, both through TwinCells.Startup.EnvironmentPins.FileMatches; ModCore.dll is pinned by the
// start-up gate, B6a-5). G-PARITY explains those sites only through hash-pinned MANUAL rows, and G10's file-pin-mismatch
// scenario stubs row 9, so this suite runs the real row 9 of TwinCells.dll under ModuleHost.InstallForTest with the
// FileMatches test seam (TestOverrides.FileMatches) and pins, per mode, which DCCM file each check site asks for and in
// which order, the reaction (a mismatch throws SRC's text, patches nothing, and CoopLoadFix.Initialize catches it, so the
// module line says installed ... harmony=0, as in Alpha2), the HookEntry prefix (Priority.Last) on a match, and the rollback.
// The checks were first written by the B6 behaviour verifier (verify-b6-behaviour-r1, tools/FlintBound.adv.cs, modes
// adv-load-match, -hls, -harmony); ported here as a suite of its own.
// Modes: match = every pinned file matches (HashlinkSharp.dll, then 0Harmony.dll asked; the prefix installs); hls =
// HashlinkSharp.dll does not match (the first site throws; 0Harmony.dll is never asked); harmony = 0Harmony.dll does not
// match (both asked, the second throws); disabled = the part's inner switch COOP_LOAD_CHAIN_DISABLE=1 (read from the process
// environment at install, so this driver sets it; nothing is checked or patched, the part is ready and disabled). match
// patches with HarmonyX and runs in the default context (G9.ps1 $DefaultContext); the other modes patch nothing.
// Pinned (suites.json): 6/6 in every mode.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class LoadBound
    {
        private const string Owner = "CoopLoadFix.ChainCache.20261110";
        private const string InnerSwitch = "COOP_LOAD_CHAIN_DISABLE";

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            var asked = new List<string>();
            Func<string, bool> fileMatches = mode switch
            {
                "match" or "disabled" => n => { asked.Add(n); return true; },
                "hls" => n => { asked.Add(n); return n != "HashlinkSharp.dll"; },
                "harmony" => n => { asked.Add(n); return n != "0Harmony.dll"; },
                _ => throw new ArgumentException("unknown mode " + mode),
            };
            bool patches = mode == "match";
            // RefDir's ModCore.dll in the suite's context, as DCCM has it loaded in the game (Loaded("ModCore") finds it)
            var modCore = typeof(ModCore.Mods.ModBase).Assembly;
            var entry = modCore.GetType("ModCore.Hooks.HashlinkHookManager", true)!.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Single(m => m.Name == "HookEntry");
            string? saved = Environment.GetEnvironmentVariable(InnerSwitch);
            try
            {
                Environment.SetEnvironmentVariable(InnerSwitch, mode == "disabled" ? "1" : null);
                BoundKit.BuildData(out var rows, out var layout);
                var o = new TestOverrides { Environment = n => null, Transpilers = rows, Layout = layout, Dll = "g9", Build = "g9", FileMatches = fileMatches };
                ModuleHost.InstallForTest(ModuleTable.Rows, new[] { ModuleId.Load }, run.Sink, o);

                // CoopLoadFix.Initialize catches a ChainCache failure (SRC), so the module installs in every mode; it patches on a match only
                run.One("load-module-line", "^CoopLoadFix \\S+ installed in \\d+ ms: harmony=" + (patches ? "1" : "0") + " transpilers=0 hooks=0 adopted=0$");
                string want = mode switch { "hls" => "HashlinkSharp.dll", "disabled" => "", _ => "HashlinkSharp.dll,0Harmony.dll" };
                run.Check("load-files-asked", string.Join(",", asked) == want, "asked [" + string.Join(",", asked) + "], expected [" + want + "]");
                string error = global::ChainCache.InitializationError ?? "";
                string wantError = mode switch
                {
                    "hls" => "CoopLoadFix hook chain cache requires the exact HashlinkSharp of DCCM 35.13.5",
                    "harmony" => "CoopLoadFix hook chain cache requires the exact Harmony of DCCM 35.13.5",
                    _ => "",
                };
                bool ready = mode == "match" || mode == "disabled";
                run.Check("load-state", global::ChainCache.Ready == ready && global::ChainCache.SwitchedOff == !ready && global::ChainCache.Disabled == (mode == "disabled") && error == wantError,
                          "Ready=" + global::ChainCache.Ready + " SwitchedOff=" + global::ChainCache.SwitchedOff + " Disabled=" + global::ChainCache.Disabled + " error=[" + error + "], expected [" + wantError + "]");
                var owners = BoundKit.Owners(entry, "prefix");
                run.Check("load-patch", patches ? owners.SequenceEqual(new[] { Owner }) && Harmony.GetPatchInfo(entry)!.Prefixes.Single().priority == Priority.Last : !BoundKit.Patched(entry),
                          HookHub.TargetKey(entry) + " prefix [" + string.Join(",", owners) + "]");
            }
            finally
            {
                Environment.SetEnvironmentVariable(InnerSwitch, saved);
                var rb = HookHub.Rollback(ModuleId.Load);
                run.Check("load-rollback", patches ? rb.Complete && rb.Steps == 1 && rb.Done == 1 : rb.Complete && rb.Steps == 0, rb.Text);
                run.Check("load-nothing-left", !BoundKit.Patched(entry), "patches left on " + HookHub.TargetKey(entry));
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }
    }
}
