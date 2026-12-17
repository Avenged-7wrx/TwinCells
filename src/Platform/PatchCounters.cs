// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Per-patch counters (migration design D-M1-03, 1.4 item 10; batch B2). The parts pass (build/lib/PartsPass.cs) inserts
//   global::TwinCells.Platform.PatchCounters.Hit(<slot>);                     every counted method with one use
//   global::TwinCells.Platform.PatchCounters.Hit(<slot>, __tcCounterSub);   a Harmony patch method used on several targets
// as the first statement of every counted part method (prefix, postfix, finalizer, native-hook probe, transpiler helper)
// and writes build/patch-methods.tsv, one line per counter key: slot, sub, part, kind, method, target. Slot = line order
// (1, 2, ...). Sub '-' = a method with one use. A multi-target method has a line "0 direct -" for ordinary C# calls
// and one line per target (subs 1..n, in ordinal order of the target key). HookHub picks a generated entry at install
// time, and the entry forwards its constant sub-slot. An invalid sub-slot counts in "unmatched", and an unknown slot
// counts in "unconfigured".
// Concurrent hits use a padded atomic cell. Single-use hits on the first frame thread have a separate single-writer
// cell in the same State. Readers sum both. TC_PATCH_COUNTERS_DISABLE=1 still skips both paths. Keys are
// "<Part>/<kind>/<target>/<method>" with the Alpha2 part name of the folder (SwitchTable). ModuleHost (B3) logs
// a summary every 5 s (with COOP_PROBE=1, DeltaLines instead, at most 20 keys per line) and, with COOP_PROBE=1,
// writes TableLines to coremod/logs/twincells-counters.tsv.
// M1 B3a (gap G2-B3-1 item 4): HookHub finds the key of each install (PatchCounterLayout.Find) and marks its cell installed
// (SetInstalled; cleared at a rollback or an uninstall), so the harness can tell an installed owner key from one that was
// never installed (InstalledKeys, IsInstalled; HookHub.InstallLines writes the per-run install list with the keys).
// TableLines is unchanged (the B2 text).
// Pure: tests/offline/platform/PatchCountersTests.cs (also against the real parts pass output and rewritten code).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;

namespace TwinCells.Platform
{
    /// <summary>One counter key (one line of build/patch-methods.tsv, or a slot's unmatched cell).</summary>
    public sealed class PatchCounterKey
    {
        internal PatchCounterKey(int slot, int sub, string part, string kind, string method, string target, int cell)
        {
            Slot = slot;
            Sub = sub;
            Part = part;
            Kind = kind;
            Method = method;
            Target = target;
            Cell = cell;
            var row = SwitchTable.RowOfFolder(part);
            Key = (row?.Part ?? (part == SwitchTable.DifficultyFolder ? nameof(ModuleId.Difficulty) : part)) +
                "/" + kind + "/" + target + "/" + method;
        }

        public int Slot { get; }

        /// <summary><see cref="PatchCounters.Single"/>, 0 (direct), 1..n (target), or <see cref="PatchCounters.Unmatched"/>.</summary>
        public int Sub { get; }

        /// <summary>The parts/ folder "NN-ModuleId".</summary>
        public string Part { get; }

        /// <summary>prefix, postfix, finalizer, probe, helper, direct or unmatched.</summary>
        public string Kind { get; }

        /// <summary>Type::Method of the counted method.</summary>
        public string Method { get; }

        /// <summary>The target key ('-' for direct, '?' for unmatched).</summary>
        public string Target { get; }

        /// <summary>"&lt;Part&gt;/&lt;kind&gt;/&lt;target&gt;/&lt;method&gt;".</summary>
        public string Key { get; }

        internal int Cell { get; }
    }

    /// <summary>The counter layout of one build: the parsed lines of build/patch-methods.tsv.</summary>
    public sealed class PatchCounterLayout
    {
        private static readonly string[] SingleKinds = { "prefix", "postfix", "finalizer", "probe", "helper" };
        private static readonly string[] TargetKinds = { "prefix", "postfix", "finalizer" };

        private readonly PatchCounterKey[] _keys;

        private PatchCounterLayout(PatchCounterKey[] keys, int slots, bool[] multi, int[] singleCell, int[] directCell, int[] firstTargetCell, int[] targets, int cells)
        {
            _keys = keys;
            SlotCount = slots;
            Multi = multi;
            SingleCell = singleCell;
            DirectCell = directCell;
            FirstTargetCell = firstTargetCell;
            Targets = targets;
            CellCount = cells;
            Keys = Array.AsReadOnly(keys);
        }

        /// <summary>No slots: every hit is "unconfigured".</summary>
        public static PatchCounterLayout Empty { get; } = new PatchCounterLayout(Array.Empty<PatchCounterKey>(), 0, new bool[1], new int[1], new int[1], new int[1], new int[1], 1);

        public int SlotCount { get; }

        /// <summary>Every counter cell in layout order (slot, then sub as in the file, the unmatched cell last per slot).</summary>
        public IReadOnlyList<PatchCounterKey> Keys { get; }

        // per slot (index = slot number, index 0 unused): multi-target, the cell Hit(slot) uses (the single cell, or the
        // slot's unmatched cell for a multi-target slot), the direct cell, the first target cell, the target count
        internal bool[] Multi { get; }

        internal int[] SingleCell { get; }

        internal int[] DirectCell { get; }

        internal int[] FirstTargetCell { get; }

        internal int[] Targets { get; }

        /// <summary>Cells including cell 0 ("unconfigured").</summary>
        internal int CellCount { get; }

        public bool IsMultiTarget(int slot) => slot >= 1 && slot <= SlotCount && Multi[slot];

        /// <summary>The number of targets of a multi-target slot (0 for a single-use slot).</summary>
        public int TargetCount(int slot) => slot >= 1 && slot <= SlotCount ? Targets[slot] : 0;

        /// <summary>The sub-slot of <paramref name="target"/> (a target key of patch-methods.tsv) in a multi-target slot, or
        /// <see cref="PatchCounters.Unmatched"/>.</summary>
        public int SubOf(int slot, string target)
        {
            foreach (var k in _keys)
                if (k.Slot == slot && k.Sub >= 1 && string.Equals(k.Target, target, StringComparison.Ordinal))
                    return k.Sub;
            return PatchCounters.Unmatched;
        }

        /// <summary>M1 B3a (HookHub): the counter key of one install, or null: the key of part folder
        /// <paramref name="part"/>, kind (prefix, postfix, finalizer, probe, helper), counted method "Type::Name" and target
        /// key. A transpiler helper that serves several transpilers of its part has one key whose target lists their targets
        /// joined by '|' (PartsPass, gap G-B3-7); it is found by any one of them. The direct and unmatched cells are never
        /// returned.</summary>
        public PatchCounterKey? Find(string part, string kind, string method, string target)
        {
            foreach (var k in _keys)
            {
                if (k.Sub == 0 || k.Sub == PatchCounters.Unmatched || !string.Equals(k.Part, part, StringComparison.Ordinal) ||
                    !string.Equals(k.Kind, kind, StringComparison.Ordinal) || !string.Equals(k.Method, method, StringComparison.Ordinal))
                    continue;
                if (string.Equals(k.Target, target, StringComparison.Ordinal))
                    return k;
                if (kind == "helper" && Array.IndexOf(k.Target.Split('|'), target) >= 0)
                    return k;
            }

            return null;
        }

        /// <summary>Parses the lines of build/patch-methods.tsv ('#' and blank lines skipped). Accepts exactly the form the
        /// parts pass writes; throws FormatException naming the line otherwise.</summary>
        public static PatchCounterLayout Parse(IEnumerable<string> lines)
        {
            if (lines == null)
                throw new ArgumentNullException(nameof(lines));
            var rows = new List<(int Line, string[] C)>();
            int n = 0;
            foreach (var raw in lines)
            {
                n++;
                if (raw == null)
                    continue;
                var l = raw.TrimEnd('\r');
                if (l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal))
                    continue;
                var c = l.Split('\t');
                if (c.Length != 6)
                    throw Bad(n, "6 columns (slot, sub, part, kind, method, target) expected");
                rows.Add((n, c));
            }

            var keys = new List<PatchCounterKey>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var multi = new List<bool> { false };
            var single = new List<int> { 0 };
            var direct = new List<int> { 0 };
            var first = new List<int> { 0 };
            var targets = new List<int> { 0 };
            int cell = 1, i = 0, slot = 0;
            while (i < rows.Count)
            {
                var (line, c) = rows[i];
                slot++;
                if (!int.TryParse(c[0], NumberStyles.None, CultureInfo.InvariantCulture, out int s) || s != slot)
                    throw Bad(line, "slot " + c[0] + " where slot " + slot + " is expected (slots are 1, 2, ... in line order)");
                string part = c[2], method = c[4];
                if (part != SwitchTable.DifficultyFolder && SwitchTable.RowOfFolder(part) == null)
                    throw Bad(line, "part " + part + " is not a parts/ folder NN-ModuleId of the module table");
                if (!method.Contains("::", StringComparison.Ordinal))
                    throw Bad(line, "method " + method + " is not Type::Method");
                int j = i;
                while (j < rows.Count && rows[j].C[0] == c[0])
                    j++;
                if (c[1] == "-")
                {
                    if (j - i != 1)
                        throw Bad(line, "a single-use slot has exactly one line");
                    if (Array.IndexOf(SingleKinds, c[3]) < 0 || c[5].Length == 0 || c[5] == "-")
                        throw Bad(line, "kind " + c[3] + " / target " + c[5] + " is not a counted single use");
                    var k = new PatchCounterKey(slot, PatchCounters.Single, part, c[3], method, c[5], cell);
                    Add(k, line);
                    multi.Add(false); single.Add(cell); direct.Add(cell); first.Add(0); targets.Add(0);
                    cell++;
                }
                else
                {
                    if (c[1] != "0" || c[3] != "direct" || c[5] != "-")
                        throw Bad(line, "a multi-target slot starts with its line '0 direct -'");
                    int count = j - i - 1;
                    if (count < 2)
                        throw Bad(line, "a multi-target slot has at least two target lines");
                    int directCell = cell++;
                    Add(new PatchCounterKey(slot, 0, part, "direct", method, "-", directCell), line);
                    int firstCell = cell;
                    string? previous = null;
                    for (int t = 1; t <= count; t++)
                    {
                        var (tl, tc) = rows[i + t];
                        if (tc[1] != t.ToString(CultureInfo.InvariantCulture))
                            throw Bad(tl, "sub " + tc[1] + " where sub " + t + " is expected");
                        if (tc[2] != part || tc[4] != method)
                            throw Bad(tl, "the lines of one slot name one part and one method");
                        if (Array.IndexOf(TargetKinds, tc[3]) < 0 || tc[5].Length == 0 || tc[5] == "-")
                            throw Bad(tl, "kind " + tc[3] + " / target " + tc[5] + " is not a Harmony use on a target");
                        if (previous != null && string.CompareOrdinal(previous, tc[5]) >= 0)
                            throw Bad(tl, "targets of a slot are distinct and in ordinal order");
                        previous = tc[5];
                        Add(new PatchCounterKey(slot, t, part, tc[3], method, tc[5], cell++), tl);
                    }

                    int unmatched = cell++;
                    Add(new PatchCounterKey(slot, PatchCounters.Unmatched, part, "unmatched", method, "?", unmatched), line);
                    multi.Add(true); single.Add(unmatched); direct.Add(directCell); first.Add(firstCell); targets.Add(count);
                }

                i = j;
            }

            return new PatchCounterLayout(keys.ToArray(), slot, multi.ToArray(), single.ToArray(), direct.ToArray(), first.ToArray(), targets.ToArray(), cell);

            void Add(PatchCounterKey k, int line)
            {
                if (!seen.Add(k.Key))
                    throw Bad(line, "duplicate counter key " + k.Key);
                keys.Add(k);
            }
        }

        private static FormatException Bad(int line, string what) => new FormatException("patch-methods line " + line + ": " + what);
    }

    /// <summary>One counter value of <see cref="PatchCounters.Snapshot"/>.</summary>
    public readonly struct CounterReading
    {
        internal CounterReading(string key, int slot, int sub, long hits) { Key = key; Slot = slot; Sub = sub; Hits = hits; }

        public string Key { get; }

        public int Slot { get; }

        public int Sub { get; }

        public long Hits { get; }
    }

    public static class PatchCounters
    {
        /// <summary>Sub of a single-use slot ('-' in patch-methods.tsv).</summary>
        public const int Single = -1;

        /// <summary>Sub of a multi-target slot's cell for hits whose original matches no bound target.</summary>
        public const int Unmatched = -2;

        /// <summary>The key of the cell that counts hits on slots the layout does not have.</summary>
        public const string UnconfiguredKey = "unconfigured";

        /// <summary>Longs per cell: one 64-byte cache line.</summary>
        internal const int Stride = 8;

        private sealed class State
        {
            public State(PatchCounterLayout layout, bool disabled)
            {
                Layout = layout;
                Disabled = disabled;
                Cells = new long[layout.CellCount * Stride];
                FrameCells = new long[layout.CellCount];
                Reported = new long[layout.CellCount];
                Installed = new int[layout.CellCount];
                Bound = new MethodBase?[layout.SlotCount + 1][];
                for (int s = 1; s <= layout.SlotCount; s++)
                    Bound[s] = new MethodBase?[layout.TargetCount(s)];
            }

            public readonly PatchCounterLayout Layout;
            public readonly bool Disabled;
            public readonly long[] Cells;
            public readonly long[] FrameCells;
            public Thread? FrameWriter;
            public long Total(int cell) =>
                Volatile.Read(ref Cells[cell * Stride]) + Volatile.Read(ref FrameCells[cell]);
            public readonly long[] Reported;
            // Both display modes consume the same baseline under lock (this).
            public long TakeDelta(int cell)
            {
                long now = Total(cell);
                long delta = now - Reported[cell];
                if (delta != 0) Reported[cell] = now;
                return delta;
            }
            public readonly MethodBase?[][] Bound;

            // M1 B3a: per cell, the number of HookHub installs that use it now (gap G2-B3-1 item 4: which keys are installed)
            public readonly int[] Installed;
        }

        private static volatile State s_state = new State(PatchCounterLayout.Empty, false);

        // Bind once per layout. Even if frames migrate, a different Thread can only use the atomic cells.
        internal static void BindFrameWriter()
        {
            var s = s_state;
            if (Volatile.Read(ref s.FrameWriter) == null)
                Interlocked.CompareExchange(ref s.FrameWriter, Thread.CurrentThread, null);
        }

        /// <summary>A counted method with one use (inserted by the parts pass). Never throws.</summary>
        public static void Hit(int slot)
        {
            var s = s_state;
            if (s.Disabled)
                return;
            var single = s.Layout.SingleCell;
            int cell = (uint)slot < (uint)single.Length ? single[slot] : 0;
            if (cell != 0 && !s.Layout.Multi[slot] && Volatile.Read(ref s.FrameWriter) == Thread.CurrentThread)
            {
                ref long hits = ref s.FrameCells[cell];
                Volatile.Write(ref hits, hits + 1);
                return;
            }
            Interlocked.Increment(ref s.Cells[cell * Stride]);
        }

        /// <summary>A generated entry passes its target's numeric sub-slot. A direct C# call passes zero.</summary>
        public static void Hit(int slot, int sub)
        {
            var s = s_state;
            if (s.Disabled)
                return;
            var layout = s.Layout;
            int cell = 0;
            if ((uint)slot < (uint)layout.SingleCell.Length)
            {
                cell = layout.SingleCell[slot];
                // Layout stores the direct cell followed by all target cells in sub-slot order.
                if (layout.Multi[slot] && (uint)sub <= (uint)layout.Targets[slot])
                    cell = layout.DirectCell[slot] + sub;
            }
            Interlocked.Increment(ref s.Cells[cell * Stride]);
        }

        /// <summary>The MethodBase-based counter used by earlier builds and standalone callers.</summary>
        public static void Hit(int slot, MethodBase? original)
        {
            var s = s_state;
            if (s.Disabled)
                return;
            var layout = s.Layout;
            int cell;
            if (slot < 1 || slot > layout.SlotCount)
                cell = 0;
            else if (!layout.Multi[slot])
                cell = layout.SingleCell[slot];
            else if (original is null)
                cell = layout.DirectCell[slot];
            else
                cell = Find(s.Bound[slot], original, layout.FirstTargetCell[slot], layout.SingleCell[slot]);
            Interlocked.Increment(ref s.Cells[cell * Stride]);
        }

        private static int Find(MethodBase?[] bound, MethodBase original, int firstCell, int unmatchedCell)
        {
            for (int i = 0; i < bound.Length; i++)
            {
                var t = Volatile.Read(ref bound[i]);
                if (t != null && Same(t, original))
                    return firstCell + i;
            }

            return unmatchedCell;
        }

        private static bool Same(MethodBase a, MethodBase b)
        {
            if (ReferenceEquals(a, b))
                return true;
            try
            {
                return a.MethodHandle.Equals(b.MethodHandle) && a.DeclaringType == b.DeclaringType;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>TC_PATCH_COUNTERS_DISABLE=1: Hit does nothing.</summary>
        public static bool Disabled => s_state.Disabled;

        public static PatchCounterLayout Layout => s_state.Layout;

        /// <summary>Installs a layout with zeroed cells (ModuleHost at install, B3; tests). The previous cells are dropped.</summary>
        internal static void Configure(PatchCounterLayout layout, bool disabled)
        {
            s_state = new State(layout ?? throw new ArgumentNullException(nameof(layout)), disabled);
        }

        /// <summary>Binds sub-slot <paramref name="sub"/> (1..n) of a multi-target slot to the method HookHub patched (B3).
        /// Returns false for a slot or sub the layout does not have.</summary>
        internal static bool BindTarget(int slot, int sub, MethodBase target)
        {
            if (target == null)
                throw new ArgumentNullException(nameof(target));
            var s = s_state;
            if (!s.Layout.IsMultiTarget(slot) || sub < 1 || sub > s.Layout.TargetCount(slot))
                return false;
            Volatile.Write(ref s.Bound[slot][sub - 1], target);
            return true;
        }

        /// <summary>M1 B3a (gap G2-B3-1 item 4): HookHub marks the counter cell of an install installed when the install
        /// lands and not installed when it is rolled back or uninstalled; a cell several installs use (a shared transpiler
        /// helper) stays installed while one of them does. A key of another layout is ignored.</summary>
        internal static void SetInstalled(PatchCounterKey key, bool installed)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            var s = s_state;
            if (key.Cell <= 0 || key.Cell >= s.Installed.Length || FindKey(s, key) == null)
                return;
            if (installed)
                Interlocked.Increment(ref s.Installed[key.Cell]);
            else if (Interlocked.Decrement(ref s.Installed[key.Cell]) < 0)
                Interlocked.Exchange(ref s.Installed[key.Cell], 0);
        }

        private static PatchCounterKey? FindKey(State s, PatchCounterKey key)
        {
            foreach (var k in s.Layout.Keys)
                if (ReferenceEquals(k, key))
                    return k;
            return null;
        }

        /// <summary>True while a HookHub install uses the cell of slot/sub (sub <see cref="Single"/> for a single-use slot,
        /// 1..n for a target of a multi-target slot).</summary>
        public static bool IsInstalled(int slot, int sub)
        {
            var s = s_state;
            foreach (var k in s.Layout.Keys)
                if (k.Slot == slot && k.Sub == sub)
                    return Volatile.Read(ref s.Installed[k.Cell]) > 0;
            return false;
        }

        /// <summary>The keys of the cells HookHub installed in this process, in layout order (the harness reads them with
        /// the counter table: "0 installed patches for that owner", tests-matrix.md:408).</summary>
        public static IReadOnlyList<string> InstalledKeys()
        {
            var s = s_state;
            var list = new List<string>();
            foreach (var k in s.Layout.Keys)
                if (Volatile.Read(ref s.Installed[k.Cell]) > 0)
                    list.Add(k.Key);
            return list;
        }

        /// <summary>All hits of a slot (every cell of it).</summary>
        public static long Read(int slot)
        {
            var s = s_state;
            if (slot < 1 || slot > s.Layout.SlotCount)
                throw new ArgumentOutOfRangeException(nameof(slot), slot, "no such slot");
            long sum = 0;
            foreach (var k in s.Layout.Keys)
                if (k.Slot == slot)
                    sum += s.Total(k.Cell);
            return sum;
        }

        /// <summary>The hits of one cell: sub <see cref="Single"/>, 0 (direct), 1..n or <see cref="Unmatched"/>.</summary>
        public static long Read(int slot, int sub)
        {
            var s = s_state;
            foreach (var k in s.Layout.Keys)
                if (k.Slot == slot && k.Sub == sub)
                    return s.Total(k.Cell);
            throw new ArgumentOutOfRangeException(nameof(sub), sub, "no counter cell " + slot + "/" + sub);
        }

        /// <summary>Hits on slots the layout does not have.</summary>
        public static long Unconfigured => Interlocked.Read(ref s_state.Cells[0]);

        /// <summary>Every cell in layout order, then the unconfigured cell.</summary>
        public static IReadOnlyList<CounterReading> Snapshot()
        {
            var s = s_state;
            var list = new List<CounterReading>(s.Layout.Keys.Count + 1);
            foreach (var k in s.Layout.Keys)
                list.Add(new CounterReading(k.Key, k.Slot, k.Sub, s.Total(k.Cell)));
            list.Add(new CounterReading(UnconfiguredKey, 0, Single, Interlocked.Read(ref s.Cells[0])));
            return list;
        }

        internal static string? DeltaSummary()
        {
            var s = s_state;
            int changed = 0;
            long total = 0;
            lock (s)
            {
                for (int cell = 0; cell < s.Reported.Length; cell++)
                {
                    long delta = s.TakeDelta(cell);
                    if (delta == 0) continue;
                    changed++;
                    total += delta;
                }
            }
            return changed == 0 ? null : string.Create(CultureInfo.InvariantCulture, $"hits changed={changed} total={total}");
        }

        /// <summary>The cells that changed since the previous call, as "hits &lt;key&gt;=+&lt;n&gt; ..." lines of at most
        /// <paramref name="maxKeysPerLine"/> keys (ModuleHost logs them after "[TwinCells.HookHub] " every 5 s).</summary>
        public static IReadOnlyList<string> DeltaLines(int maxKeysPerLine = 20)
        {
            if (maxKeysPerLine < 1)
                throw new ArgumentOutOfRangeException(nameof(maxKeysPerLine));
            var s = s_state;
            var lines = new List<string>();
            lock (s)
            {
                var sb = new StringBuilder();
                int inLine = 0;
                void Take(string key, int cell)
                {
                    long delta = s.TakeDelta(cell);
                    if (delta == 0)
                        return;
                    if (inLine == maxKeysPerLine)
                    {
                        lines.Add(sb.ToString());
                        sb.Clear();
                        inLine = 0;
                    }

                    sb.Append(inLine == 0 ? "hits " : " ").Append(key).Append("=+").Append(delta.ToString(CultureInfo.InvariantCulture));
                    inLine++;
                }

                foreach (var k in s.Layout.Keys)
                    Take(k.Key, k.Cell);
                Take(UnconfiguredKey, 0);
                if (inLine > 0)
                    lines.Add(sb.ToString());
            }

            return lines;
        }

        /// <summary>The full table (twincells-counters.tsv): a header, then "key, slot, sub, hits" per cell.</summary>
        public static IReadOnlyList<string> TableLines() => TableLines(null);

        internal static IReadOnlyList<string> TableLines(string? capability)
        {
            var lines = new List<string> { "# key\tslot\tsub\thits" };
            foreach (var r in Snapshot())
            {
                string sub = r.Sub == Single ? "-" : r.Sub == Unmatched ? "unmatched" : r.Sub.ToString(CultureInfo.InvariantCulture);
                lines.Add(r.Key + "\t" + r.Slot.ToString(CultureInfo.InvariantCulture) + "\t" + sub + "\t" + r.Hits.ToString(CultureInfo.InvariantCulture));
            }
            if (capability != null)
                lines.Add(capability);

            return lines;
        }
    }
}
