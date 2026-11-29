// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Transpiler match counts (migration design D-M1-22, D-M1-24, 1.4 item 9; batch B2). Each transpiler install of parts/ has a
// row of build/transpilers.tsv (columns as build/lib/PartsPass.cs reads them: slot, part, transpiler, target, expected
// count, reported|selfAsserted, helpers, [note]); a "reported" transpiler calls HookHub.Matched(<slot>, n) before it
// returns (the parts pass inserts the slot). This file holds the pure half of that check, which HookHub (B3) wires:
//   * TranspilerExpect: the expected count of one slot. M1 counts are exact (D-M1-22; part 20's report is "found 2",
//     part 18's selfAsserted counts are exact too), so the expected column is one positive integer; 0 is never expected
//     (a transpiler that matched nothing fails closed).
//   * TranspilerRow: one row of build/transpilers.tsv, validated with the parts pass's rules (TryParse).
//   * TranspilerSlotState: the D-M1-22 rules for the reports of one slot. (1) Only the FIRST report made inside the
//     owner's own install transaction decides: ok, or MISMATCH (HookHub then fails the owner and rolls it back after the
//     outer Patch call returns, never from inside the report). (2) Every later report (another module's Patch re-runs the
//     transpiler, a rollback, a GameInit or late install, or the owner's own second Patch of that target) is compared and
//     logged only: one "rerun" line per change of the count, a rerunMismatch counter for the summary; never a decision.
//     A report before the decision but outside the owner's transaction decides nothing either (logged as "early").
// Line texts follow migration design section 3 (G-PATCH runtime half), after "[TwinCells.HookHub] ":
//   "<Part> transpiler <slot> on <target>: sites=<n>/<exp> ok|MISMATCH" and "... rerun sites=<n>/<exp>".
// Pure: tests/offline/platform/TranspilerExpectTests.cs.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace TwinCells.Platform
{
    /// <summary>The expected match count of one transpiler slot (exact, at least 1).</summary>
    public readonly struct TranspilerExpect
    {
        public TranspilerExpect(int slot, int sites)
        {
            if (slot < 1)
                throw new ArgumentOutOfRangeException(nameof(slot), slot, "slots start at 1");
            if (sites < 1)
                throw new ArgumentOutOfRangeException(nameof(sites), sites, "a transpiler is expected to match at least once");
            Slot = slot;
            Sites = sites;
        }

        public int Slot { get; }

        public int Sites { get; }

        /// <summary>False for default(TranspilerExpect): no expectation (HookHub treats a report on it as a failure).</summary>
        public bool IsSet => Slot >= 1;

        public bool Matches(int reported) => IsSet && reported == Sites;

        /// <summary>"sites=&lt;n&gt;/&lt;exp&gt;" plus " ok" or " MISMATCH".</summary>
        public string Verdict(int reported) => SitesText(reported) + (Matches(reported) ? " ok" : " MISMATCH");

        private string SitesText(int reported) =>
            "sites=" + reported.ToString(CultureInfo.InvariantCulture) + "/" + Sites.ToString(CultureInfo.InvariantCulture);

        internal string RerunText(int reported) => "rerun " + SitesText(reported);

        /// <summary>The expected-count column of build/transpilers.tsv: one positive decimal integer, nothing else.</summary>
        public static bool TryParseCount(string? text, out int sites)
        {
            sites = 0;
            return !string.IsNullOrEmpty(text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out sites) && sites >= 1;
        }
    }

    /// <summary>One row of build/transpilers.tsv.</summary>
    public sealed class TranspilerRow
    {
        private TranspilerRow(TranspilerExpect expect, string part, string transpiler, string target, bool selfAsserted, string[] helpers, string? note)
        {
            Expect = expect;
            Part = part;
            Transpiler = transpiler;
            Target = target;
            SelfAsserted = selfAsserted;
            Helpers = Array.AsReadOnly(helpers);
            Note = note;
        }

        public int Slot => Expect.Slot;

        public TranspilerExpect Expect { get; }

        /// <summary>The parts/ folder "NN-ModuleId".</summary>
        public string Part { get; }

        /// <summary>Type::Method of the transpiler.</summary>
        public string Transpiler { get; }

        /// <summary>The target key as in build/patch-targets.txt.</summary>
        public string Target { get; }

        /// <summary>Part 18's worker-made transpilers assert their own count (D-M1-24); every other one reports.</summary>
        public bool SelfAsserted { get; }

        public IReadOnlyList<string> Helpers { get; }

        public string? Note { get; }

        /// <summary>The part whose transpilers may be selfAsserted (D-M1-24), as build/lib/PartsPass.cs checks it.</summary>
        public const string SelfAssertedPart = "18-SteamInvite";

        /// <summary>Parses one data line (callers skip blank and '#' lines). Rules of PartsPass.ParseTranspilers: 7 or 8
        /// TAB-separated columns; positive slot; Type::Method transpiler; non-empty target; mode reported|selfAsserted,
        /// selfAsserted only for part 18; helpers '-' or comma-separated Type::Method. And the expected count is one
        /// positive integer (TranspilerExpect).</summary>
        public static bool TryParse(string? line, out TranspilerRow? row, out string error)
        {
            row = null;
            error = string.Empty;
            if (line == null)
            {
                error = "no line";
                return false;
            }

            var c = line.TrimEnd('\r').Split('\t');
            if (c.Length < 7 || c.Length > 8)
            {
                error = "7 columns (slot, part, transpiler, target, expected, reported|selfAsserted, helpers) and an optional note expected";
                return false;
            }

            if (!int.TryParse(c[0], NumberStyles.None, CultureInfo.InvariantCulture, out int slot) || slot < 1)
            {
                error = "slot must be a positive integer";
                return false;
            }

            if (c[1].Length == 0 || !c[2].Contains("::", StringComparison.Ordinal) || c[3].Length == 0)
            {
                error = "part, transpiler (Type::Method) and target are required";
                return false;
            }

            if (!TranspilerExpect.TryParseCount(c[4], out int sites))
            {
                error = "expected count '" + c[4] + "' is not a positive integer (M1 counts are exact)";
                return false;
            }

            bool selfAsserted;
            if (c[5] == "reported")
                selfAsserted = false;
            else if (c[5] == "selfAsserted")
                selfAsserted = true;
            else
            {
                error = "mode must be reported or selfAsserted";
                return false;
            }

            if (selfAsserted && c[1] != SelfAssertedPart)
            {
                error = "selfAsserted is part 18's mode only (D-M1-24)";
                return false;
            }

            var helpers = c[6] == "-" ? Array.Empty<string>() : c[6].Split(',');
            foreach (var h in helpers)
            {
                if (!h.Contains("::", StringComparison.Ordinal))
                {
                    error = "helper '" + h + "' is not Type::Method";
                    return false;
                }
            }

            row = new TranspilerRow(new TranspilerExpect(slot, sites), c[1], c[2], c[3], selfAsserted, helpers, c.Length == 8 ? c[7] : null);
            return true;
        }
    }

    public enum TranspilerReport
    {
        /// <summary>The first report in the owner's transaction, count as expected.</summary>
        DecidedOk,

        /// <summary>The first report in the owner's transaction, count different: the owner fails closed.</summary>
        DecidedMismatch,

        /// <summary>A later report with the same count as the previous report: nothing to log.</summary>
        RerunSame,

        /// <summary>A later report whose count changed: one rerun line.</summary>
        RerunChanged,

        /// <summary>A report before the decision, outside the owner's transaction: logged, decides nothing.</summary>
        Early,
    }

    /// <summary>The reports of one transpiler slot (D-M1-22). Thread-safe.</summary>
    public sealed class TranspilerSlotState
    {
        private readonly object _gate = new object();
        private readonly string _prefix;
        private bool _decided;
        private bool _ok;
        private int _last = -1;
        private int _rerunMismatch;

        /// <param name="expect">the slot's expectation</param>
        /// <param name="part">the part name for the lines (the Alpha2 part name)</param>
        /// <param name="target">the target key for the lines</param>
        public TranspilerSlotState(TranspilerExpect expect, string part, string target)
        {
            if (!expect.IsSet)
                throw new ArgumentException("no expectation", nameof(expect));
            Expect = expect;
            _prefix = part + " transpiler " + expect.Slot.ToString(CultureInfo.InvariantCulture) + " on " + target + ": ";
        }

        public TranspilerExpect Expect { get; }

        public bool Decided { get { lock (_gate) return _decided; } }

        /// <summary>The decision (meaningful once <see cref="Decided"/>).</summary>
        public bool Ok { get { lock (_gate) return _decided && _ok; } }

        /// <summary>Later reports whose count differed from the expected one (summary field rerunMismatch).</summary>
        public int RerunMismatch { get { lock (_gate) return _rerunMismatch; } }

        /// <summary>Records one report. <paramref name="line"/> is the log line to write (after "[TwinCells.HookHub] "), or
        /// null when nothing changed.</summary>
        public TranspilerReport Report(int sites, bool ownerTransaction, out string? line)
        {
            lock (_gate)
            {
                if (!_decided)
                {
                    if (!ownerTransaction)
                    {
                        line = _prefix + "early " + Expect.Verdict(sites) + " (outside its owner's install; not a decision)";
                        return TranspilerReport.Early;
                    }

                    _decided = true;
                    _ok = Expect.Matches(sites);
                    _last = sites;
                    line = _prefix + Expect.Verdict(sites);
                    return _ok ? TranspilerReport.DecidedOk : TranspilerReport.DecidedMismatch;
                }

                if (!Expect.Matches(sites))
                    _rerunMismatch++;
                if (sites == _last)
                {
                    line = null;
                    return TranspilerReport.RerunSame;
                }

                _last = sites;
                line = _prefix + Expect.RerunText(sites);
                return TranspilerReport.RerunChanged;
            }
        }
    }
}
